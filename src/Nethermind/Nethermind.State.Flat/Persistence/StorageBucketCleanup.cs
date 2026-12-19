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
/// Deletes, off the block persistence path, the storage nodes that block persistence stored without knowing their slot counts,
/// when their subtrees turn out to be buckets.
/// </summary>
/// <remarks>
/// An entry is a node a committed batch stored at a path. A low-priority thread rebuilds it from the flat slots under the path,
/// with one range read, and deletes it only when those slots are a bucket that rebuilds to the node and, under the commit lock
/// the block batches also take, the node is still the one stored at the path. Any change under the path rewrites or removes the
/// node there, so a stale entry is left as it is. A full queue drops entries, which only leaves nodes stored.
/// </remarks>
internal sealed class StorageBucketCleanup(
    IColumnsDb<FlatDbColumns> db,
    Func<IPersistence.IPersistenceReader> createReader,
    Lock commitLock,
    int bucketSlots,
    ILogger logger) : IDisposable
{
    internal const int Capacity = 1 << 16;
    private const int ChunkSize = 64;

    // Longest wait for a block to finish, so a scope left open by mistake only slows the cleanup.
    private const int PauseTimeoutMs = 2000;

    private static int _blockProcessingScopes;
    private static readonly ManualResetEventSlim _noBlockProcessing = new(true);

    /// <summary>Pauses every cleanup while a block is processed, so its reads do not compete with the block's.</summary>
    internal static void OnBlockProcessingStarted()
    {
        if (Interlocked.Increment(ref _blockProcessingScopes) == 1) _noBlockProcessing.Reset();
    }

    internal static void OnBlockProcessingEnded()
    {
        if (Interlocked.Decrement(ref _blockProcessingScopes) == 0) _noBlockProcessing.Set();
    }

    internal readonly record struct Entry(ValueHash256 Address, TreePath Path, byte[] Rlp);

    private readonly BlockingCollection<Entry> _queue = new(new ConcurrentQueue<Entry>(), Capacity);
    private readonly CancellationTokenSource _cancellation = new();
    private Thread? _worker;

    /// <summary>When set before the first entry, no thread is started, and <see cref="Drain"/> processes the entries.</summary>
    internal bool Manual { get; set; }

    internal void Enqueue(in Entry entry)
    {
        if (!_queue.TryAdd(entry))
        {
            Metrics.RecordFlatBucketCleanupDropped();
            return;
        }

        Metrics.RecordFlatBucketCleanupQueued();
        if (!Manual && _worker is null) StartWorker();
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
            foreach (Entry entry in _queue.GetConsumingEnumerable(_cancellation.Token))
            {
                chunk.Add(entry);
                while (chunk.Count < ChunkSize && _queue.TryTake(out Entry next)) chunk.Add(next);
                WaitForNoBlockProcessing();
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

    private void WaitForNoBlockProcessing()
    {
        if (_noBlockProcessing.IsSet) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        _noBlockProcessing.Wait(PauseTimeoutMs, _cancellation.Token);
        Metrics.RecordFlatBucketCleanupPaused(System.Diagnostics.Stopwatch.GetElapsedTime(start));
    }

    /// <summary>Processes the queued entries on the calling thread.</summary>
    /// <returns>The nodes deleted.</returns>
    internal int Drain()
    {
        List<Entry> chunk = [];
        while (_queue.TryTake(out Entry entry)) chunk.Add(entry);
        return Process(chunk);
    }

    private int Process(List<Entry> chunk)
    {
        List<Entry> buckets = [];
        using (IPersistence.IPersistenceReader reader = createReader())
        {
            long readerId = StorageTrieBuckets.NextReaderId();
            foreach (Entry entry in chunk)
            {
                if (StorageTrieBuckets.TryRebuild(reader, readerId, entry.Address, entry.Path, bucketSlots, ValueKeccak.Compute(entry.Rlp),
                        null, static (_, _) => { }, 0)) buckets.Add(entry);
            }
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
        _queue.Dispose();
        _cancellation.Dispose();
    }
}
