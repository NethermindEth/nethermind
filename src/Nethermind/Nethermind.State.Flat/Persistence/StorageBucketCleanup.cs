// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Deletes, off the block persistence path and some persists later, the bucket nodes that block persistence stored, and the
/// nodes it stored without knowing their slot counts when their subtrees turn out to be buckets.
/// </summary>
/// <remarks>
/// An entry is a node a committed batch stored at a path. A low-priority thread takes an entry once <see cref="DelayPersists"/>
/// more batches have committed, so a node the next blocks read again is still stored for them. A node of unknown count is
/// rebuilt from the flat slots under its path, with one range read, and kept unless those slots are a bucket that rebuilds to
/// it. The node is deleted only when, under the commit lock the block batches also take, it is still the one stored at the
/// path. Any change under the path rewrites or removes the node there, so a stale entry is left as it is. A full queue drops
/// entries, which only leaves nodes stored.
/// </remarks>
internal sealed class StorageBucketCleanup(
    IColumnsDb<FlatDbColumns> db,
    Func<IPersistence.IPersistenceReader> createReader,
    Lock commitLock,
    int bucketSlots,
    ILogger logger) : IDisposable
{
    internal const int Capacity = 1 << 20;
    internal const int DelayPersists = 2;
    private const int ChunkSize = 64;

    /// <param name="IsBucket">The node's subtree is known to be a bucket, so no read is needed to delete it.</param>
    internal readonly record struct Entry(ValueHash256 Address, TreePath Path, byte[] Rlp, bool IsBucket);

    private readonly ConcurrentQueue<(long Persist, Entry Entry)> _queue = new();
    private readonly SemaphoreSlim _persisted = new(0);
    private readonly CancellationTokenSource _cancellation = new();
    private int _count;
    private long _persists;
    private Thread? _worker;

    /// <summary>When set before the first entry, no thread is started, and <see cref="Drain"/> processes the entries.</summary>
    internal bool Manual { get; set; }

    /// <summary>Queues the nodes a batch stored, once it has committed.</summary>
    internal void Enqueue(List<Entry> entries)
    {
        long persist = Interlocked.Increment(ref _persists);
        foreach (Entry entry in entries)
        {
            if (Interlocked.Increment(ref _count) > Capacity)
            {
                Interlocked.Decrement(ref _count);
                Metrics.RecordFlatBucketCleanupDropped();
                continue;
            }

            _queue.Enqueue((persist, entry));
            Metrics.RecordFlatBucketCleanupQueued();
        }

        if (Manual) return;
        if (_worker is null) StartWorker();
        _persisted.Release();
    }

    private void StartWorker()
    {
        lock (_queue)
        {
            if (_worker is not null) return;
            _worker = new Thread(Run) { IsBackground = true, Name = "Flat bucket cleanup", Priority = ThreadPriority.Lowest };
            _worker.Start();
        }
    }

    private void Run()
    {
        try
        {
            List<Entry> chunk = [];
            while (true)
            {
                long due = Volatile.Read(ref _persists) - DelayPersists;
                while (chunk.Count < ChunkSize && _queue.TryPeek(out (long Persist, Entry Entry) head) && head.Persist <= due && _queue.TryDequeue(out head))
                    chunk.Add(head.Entry);

                if (chunk.Count == 0)
                {
                    _persisted.Wait(_cancellation.Token);
                    continue;
                }

                Interlocked.Add(ref _count, -chunk.Count);
                Process(chunk);
                chunk.Clear();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            if (logger.IsWarn) logger.Warn($"Storage bucket cleanup stopped, the nodes it did not get to stay stored: {e}");
        }
    }

    /// <summary>Processes every queued entry on the calling thread, however recent.</summary>
    /// <returns>The nodes deleted.</returns>
    internal int Drain()
    {
        List<Entry> chunk = [];
        while (_queue.TryDequeue(out (long Persist, Entry Entry) item)) chunk.Add(item.Entry);
        Interlocked.Add(ref _count, -chunk.Count);
        return Process(chunk);
    }

    private int Process(List<Entry> chunk)
    {
        List<Entry> buckets = [];
        IPersistence.IPersistenceReader? reader = null;
        try
        {
            long readerId = 0;
            foreach (Entry entry in chunk)
            {
                if (entry.IsBucket)
                {
                    buckets.Add(entry);
                    continue;
                }

                if (reader is null)
                {
                    reader = createReader();
                    readerId = StorageTrieBuckets.NextReaderId();
                }

                if (StorageTrieBuckets.TryRebuild(reader, readerId, entry.Address, entry.Path, bucketSlots, ValueKeccak.Compute(entry.Rlp),
                        null, static (_, _) => { }, 0)) buckets.Add(entry);
            }
        }
        finally
        {
            reader?.Dispose();
        }

        int deleted = 0;
        if (buckets.Count > 0)
        {
            Span<byte> buffer = stackalloc byte[BaseTriePersistence.FullStorageNodesKeyLength];
            lock (commitLock)
            {
                // Committed before the lock is released, so no block batch commits between the check and the delete.
                using IColumnsWriteBatch<FlatDbColumns> batch = db.StartWriteBatch();
                foreach (Entry entry in buckets)
                {
                    ReadOnlySpan<byte> key = BaseTriePersistence.EncodeStorageNodeKey(buffer, entry.Address, entry.Path, out FlatDbColumns column);
                    if (!db.GetColumnDb(column).Get(key).AsSpan().SequenceEqual(entry.Rlp)) continue;
                    batch.GetColumnBatch(column).Remove(key);
                    deleted++;
                }
            }
        }

        Metrics.RecordFlatBucketCleanupProcessed(chunk.Count, deleted);
        return deleted;
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _worker?.Join();
        _persisted.Dispose();
        _cancellation.Dispose();
    }
}
