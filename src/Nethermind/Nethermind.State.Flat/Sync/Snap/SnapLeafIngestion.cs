// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Logging;

namespace Nethermind.State.Flat.Sync.Snap;

/// <summary>
/// Routes the flat accounts and storage slots that snap sync writes during the state ranges into sorted SST files,
/// ingested into the flat DB, instead of RocksDB write batches.
/// </summary>
/// <remarks>
/// <para>
/// Writes are buffered per column in <see cref="BucketCount"/> buckets by the first nibble of the key, so the buckets
/// follow the account range partitions, which each move left to right. A bucket holding <see cref="BucketBytes"/> is
/// sorted, written to one SST file and ingested. Its keys then cover a narrow range that later files of the bucket
/// mostly do not overlap, so RocksDB places most files in the bottom level, past the memtable, the write queue and
/// the compactions of the upper levels.
/// </para>
/// <para>
/// Ordering: a key always maps to the same bucket, and a bucket ingests its files one at a time in the order they
/// filled, each with a sequence number above everything written before, so a later write of a key always wins.
/// While active, these two columns are written only through here; the snap sync writes nothing else to them, and
/// every other writer (a checkpoint discard, trie reassembly, healing) runs before <see cref="Begin"/> or after
/// <see cref="End"/>.
/// </para>
/// <para>
/// Visibility: buffered writes are not readable until their bucket is ingested. The only range-phase reads of these
/// columns are the boundary checks that rebuild an elided trie leaf from flat; one that misses leaves the boundary
/// node unwritten, which trie reassembly rebuilds after the ranges, so the miss costs time but not correctness.
/// </para>
/// <para>
/// Durability matches the write batches it replaces: snap writes skip the WAL and are durable only once a checkpoint
/// flushes them, and a resumed sync discards whatever was written after the checkpoint. <see cref="Drain"/> runs
/// ahead of each checkpoint flush; files staged but not ingested at a crash are deleted on the next <see cref="Begin"/>.
/// </para>
/// </remarks>
public sealed class SnapLeafIngestion
{
    internal const int BucketCount = 16;
    internal const long BucketBytes = 64L * 1024 * 1024;

    // The per-entry index the SST batch keeps next to the bytes.
    private const int EntryOverhead = 32;

    private readonly ISstIngestible? _accountColumn;
    private readonly ISstIngestible? _storageColumn;
    private readonly Bucket[] _accounts;
    private readonly Bucket[] _storage;
    private readonly long _bucketBytes;
    private readonly ILogger _logger;
    private volatile bool _isActive;
    private volatile Exception? _failure;
    private long _files;
    private long _entries;
    private long _ingestTicks;

    public SnapLeafIngestion(IColumnsDb<FlatDbColumns> db, IFlatDbConfig config, ILogManager logManager)
        : this(db, config.SnapIngestLeaves, BucketBytes, logManager)
    {
    }

    internal SnapLeafIngestion(IColumnsDb<FlatDbColumns> db, bool enabled, long bucketBytes, ILogManager logManager)
    {
        _logger = logManager.GetClassLogger<SnapLeafIngestion>();
        _bucketBytes = bucketBytes;
        if (enabled && db.GetColumnDb(FlatDbColumns.Account) is ISstIngestible account && db.GetColumnDb(FlatDbColumns.Storage) is ISstIngestible storage)
        {
            _accountColumn = account;
            _storageColumn = storage;
        }

        _accounts = CreateBuckets(_accountColumn);
        _storage = CreateBuckets(_storageColumn);
        AccountWriter = new ColumnWriter(this, _accounts);
        StorageWriter = new ColumnWriter(this, _storage);
    }

    private Bucket[] CreateBuckets(ISstIngestible? column)
    {
        if (column is null) return [];
        Bucket[] buckets = new Bucket[BucketCount];
        for (int i = 0; i < buckets.Length; i++) buckets[i] = new Bucket(this, column);
        return buckets;
    }

    /// <summary>Whether snap writes to the account and storage columns go through here.</summary>
    public bool IsActive => _isActive;

    /// <summary>The number of SST files ingested so far.</summary>
    internal long IngestedFiles => Interlocked.Read(ref _files);

    internal IWriteBatch AccountWriter { get; }

    internal IWriteBatch StorageWriter { get; }

    /// <summary>Starts routing snap leaf writes here, when enabled and the store supports ingestion.</summary>
    public void Begin()
    {
        if (_accountColumn is null || _isActive) return;

        SweepStagingDir(_accountColumn.IngestStagingDir);
        SweepStagingDir(_storageColumn!.IngestStagingDir);
        _failure = null;
        _isActive = true;
        if (_logger.IsInfo) _logger.Info($"Snap sync ingests flat accounts and slots as SST files ({BucketCount} buckets of {_bucketBytes / (1024 * 1024)} MiB per column).");
    }

    /// <summary>Ingests every buffered write, waiting for ingests in flight.</summary>
    /// <exception cref="InvalidOperationException">An earlier ingest failed, so some written leaves are lost.</exception>
    public void Drain()
    {
        foreach (Bucket bucket in _accounts) bucket.Flush();
        foreach (Bucket bucket in _storage) bucket.Flush();
        ThrowIfFailed();
    }

    /// <summary>Ingests every buffered write and stops routing writes here.</summary>
    public void End()
    {
        if (!_isActive) return;

        try
        {
            Drain();
        }
        finally
        {
            _isActive = false;
        }

        if (_logger.IsInfo) _logger.Info($"Snap leaf ingestion: {Interlocked.Read(ref _entries):N0} entries in {Interlocked.Read(ref _files):N0} SST files, {Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _ingestTicks)).TotalSeconds:N1}s sorting, writing and ingesting.");
    }

    private void ThrowIfFailed()
    {
        if (_failure is { } failure)
            throw new InvalidOperationException("Snap leaf ingestion failed earlier; the leaves it buffered are lost and the state ranges must be synced again.", failure);
    }

    private void SweepStagingDir(string dir)
    {
        if (!Directory.Exists(dir)) return;

        int deleted = 0;
        foreach (string file in Directory.GetFiles(dir))
        {
            File.Delete(file);
            deleted++;
        }

        if (deleted > 0 && _logger.IsInfo) _logger.Info($"Deleted {deleted} SST file(s) a previous run staged but never ingested.");
    }

    private void Put(Bucket[] buckets, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool isDelete)
    {
        ThrowIfFailed();
        buckets[key[0] >> 4].Put(key, value, isDelete);
    }

    private sealed class ColumnWriter(SnapLeafIngestion owner, Bucket[] buckets) : IWriteBatch
    {
        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) =>
            owner.Put(buckets, key, value, isDelete: value is null);

        public void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
            owner.Put(buckets, key, value, isDelete: false);

        public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
            throw new NotSupportedException("Snap leaf ingestion does not support merge writes");

        /// <exception cref="NotSupportedException">Always: what was written is already buffered for ingestion.</exception>
        public void Clear() => throw new NotSupportedException("Snap leaf ingestion cannot take back buffered writes");

        public void Dispose() { }
    }

    /// <summary>The writes of one key range of a column, ingested one batch at a time in the order the batches filled.</summary>
    private sealed class Bucket(SnapLeafIngestion owner, ISstIngestible column)
    {
        private readonly Lock _lock = new();
        // Taken under _lock when a batch is swapped out, so the swapped batches ingest in the order they were swapped.
        private readonly Lock _ingestLock = new();
        private ISstIngestWriteBatch? _batch;
        private long _bytes;
        private int _entries;

        public void Put(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool isDelete)
        {
            ISstIngestWriteBatch? full = null;
            int entries = 0;
            lock (_lock)
            {
                _batch ??= column.StartSstIngestBatch();
                if (isDelete) _batch.Remove(key);
                else _batch.PutSpan(key, value);
                _entries++;
                _bytes += key.Length + value.Length + EntryOverhead;
                if (_bytes >= owner._bucketBytes)
                {
                    (full, entries) = Swap();
                }
            }

            if (full is not null) IngestAndRelease(full, entries);
        }

        public void Flush()
        {
            ISstIngestWriteBatch? batch;
            int entries;
            lock (_lock)
            {
                (batch, entries) = Swap();
            }

            IngestAndRelease(batch, entries);
        }

        private (ISstIngestWriteBatch? Batch, int Entries) Swap()
        {
            _ingestLock.Enter();
            (ISstIngestWriteBatch? Batch, int Entries) swapped = (_batch, _entries);
            _batch = null;
            _bytes = 0;
            _entries = 0;
            return swapped;
        }

        private void IngestAndRelease(ISstIngestWriteBatch? batch, int entries)
        {
            try
            {
                if (batch is null) return;

                long start = Stopwatch.GetTimestamp();
                try
                {
                    owner.ThrowIfFailed();
                    batch.SealToStagedFiles();
                    batch.IngestStagedFiles();
                }
                catch (Exception e)
                {
                    owner._failure ??= e;
                    batch.DeleteStagedFiles();
                    throw;
                }
                finally
                {
                    batch.Dispose();
                }

                Interlocked.Add(ref owner._ingestTicks, Stopwatch.GetTimestamp() - start);
                Interlocked.Add(ref owner._entries, entries);
                Interlocked.Increment(ref owner._files);
            }
            finally
            {
                _ingestLock.Exit();
            }
        }
    }
}
