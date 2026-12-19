// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence;

namespace Nethermind.State.Flat.Sync.Snap;

/// <summary>
/// Routes the flat accounts and storage slots, and optionally the <see cref="FlatDbColumns.StateNodes"/> and
/// <see cref="FlatDbColumns.StorageNodes"/> trie nodes, that snap sync writes during the state ranges into sorted SST
/// files, ingested into the flat DB, instead of RocksDB write batches.
/// </summary>
/// <remarks>
/// <para>
/// Writes are buffered per column in <see cref="BucketCount"/> buckets by the first nibble of the key, so the buckets
/// follow the account range partitions, which each move left to right. A bucket holding <see cref="BucketBytes"/> is
/// swapped out to its column's ingest worker, which sorts it, writes it to one SST file and ingests it. Its keys then
/// cover a narrow range that later files of the bucket mostly do not overlap, so RocksDB places most files in the bottom
/// level, past the memtable, the write queue and the compactions of the upper levels.
/// </para>
/// <para>
/// Ordering: a key always maps to the same bucket, and a column's worker ingests the batches of a bucket one at a time in
/// the order they were swapped out, each file with a sequence number above everything written before, so a later write
/// of a key always wins. While active, these columns are written only through here; the snap sync writes nothing else to
/// them, and every other writer (a checkpoint discard, trie reassembly, healing) runs before <see cref="Begin"/> or after
/// <see cref="End"/>.
/// </para>
/// <para>
/// Visibility: buffered leaves are not readable until their bucket is ingested. The only range-phase reads of the leaf
/// columns are the boundary checks that rebuild an elided trie leaf from flat; one that misses leaves the boundary node
/// unwritten, which trie reassembly rebuilds after the ranges. Trie node batches keep a key index instead, and reads of
/// the node columns look in the buckets and the batches being ingested before the live column, so a node read sees every
/// node written before it, as the write batches it replaces would.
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

    // The per-entry index the SST batch keeps next to the bytes; an indexed batch also has a hash slot or two per entry.
    private const int EntryOverhead = 32;
    private const int IndexedEntryOverhead = 40;
    // Batches a column swaps out ahead of its worker before the write that fills a bucket waits.
    private const int QueuedBatchesPerColumn = 2;
    private const int LevelCount = 7;

    private readonly IngestedColumn?[] _byColumn = new IngestedColumn?[Enum.GetValues<FlatDbColumns>().Length];
    private readonly IngestedColumn[] _columns;
    private readonly long _bucketBytes;
    private readonly bool _splitByAccount;
    private readonly bool _compress;
    private readonly ILogger _logger;
    private volatile bool _isActive;
    private volatile Exception? _failure;

    public SnapLeafIngestion(IColumnsDb<FlatDbColumns> db, IFlatDbConfig config, ILogManager logManager)
        : this(db, config.SnapIngestLeaves, config.SnapIngestTrieNodes, BucketBytes, logManager, config.SnapIngestSplitByAccount, !config.SnapIngestUncompressed)
    {
    }

    /// <param name="splitByAccount">Whether storage and storage trie node batches are split into files at account boundaries.</param>
    /// <param name="compress">Whether the files use the column's compression.</param>
    internal SnapLeafIngestion(IColumnsDb<FlatDbColumns> db, bool ingestLeaves, bool ingestTrieNodes, long bucketBytes, ILogManager logManager,
        bool splitByAccount = false, bool compress = true)
    {
        _logger = logManager.GetClassLogger<SnapLeafIngestion>();
        _bucketBytes = bucketBytes;
        _splitByAccount = splitByAccount;
        _compress = compress;
        List<IngestedColumn> columns = [];
        if (ingestLeaves) AddColumns(db, columns, indexed: false, FlatDbColumns.Account, FlatDbColumns.Storage);
        if (ingestTrieNodes) AddColumns(db, columns, indexed: true, FlatDbColumns.StateNodes, FlatDbColumns.StorageNodes);
        _columns = [.. columns];
        foreach (IngestedColumn column in _columns) _byColumn[(int)column.Column] = column;
    }

    private void AddColumns(IColumnsDb<FlatDbColumns> db, List<IngestedColumn> columns, bool indexed, params ReadOnlySpan<FlatDbColumns> group)
    {
        foreach (FlatDbColumns column in group)
        {
            if (db.GetColumnDb(column) is not ISstIngestible) return;
        }

        foreach (FlatDbColumns column in group)
        {
            IDb columnDb = db.GetColumnDb(column);
            columns.Add(new IngestedColumn(this, column, (ISstIngestible)columnDb, columnDb, indexed));
        }
    }

    /// <summary>Whether snap writes to the ingested columns go through here.</summary>
    public bool IsActive => _isActive;

    /// <summary>The number of SST files ingested so far.</summary>
    internal long IngestedFiles => _columns.Sum(static c => Interlocked.Read(ref c.Stats.Files));

    /// <summary>The writer of <paramref name="column"/> while active, or <c>null</c> when the column is not ingested.</summary>
    internal IWriteBatch? WriterOf(FlatDbColumns column) => _byColumn[(int)column]?.Writer;

    /// <summary>
    /// Point reads of <paramref name="column"/> that see its buffered writes, or <c>null</c> when the column is not
    /// ingested or keeps no index; range reads throw, as they would miss buffered writes.
    /// </summary>
    internal ISortedKeyValueStore? BufferedReadsOf(FlatDbColumns column) => _byColumn[(int)column]?.Reads;

    /// <summary>Starts routing snap writes here, when enabled and the store supports ingestion.</summary>
    public void Begin()
    {
        if (_columns.Length == 0 || _isActive) return;

        foreach (string dir in _columns.Select(static c => c.Target.IngestStagingDir).Distinct()) SweepStagingDir(dir);
        _failure = null;
        foreach (IngestedColumn column in _columns) column.StartWorker();
        _isActive = true;
        if (_logger.IsInfo) _logger.Info($"Snap sync ingests {string.Join(", ", _columns.Select(static c => c.Column))} as SST files ({BucketCount} buckets per column of {_bucketBytes / (1024 * 1024)} MiB for leaves, half that for trie nodes{(_splitByAccount ? "; storage files split by account" : "")}{(_compress ? "" : "; uncompressed")}).");
    }

    /// <summary>Ingests every buffered write, waiting for ingests in flight.</summary>
    /// <exception cref="InvalidOperationException">An earlier ingest failed, so some written entries are lost.</exception>
    public void Drain()
    {
        long[] targets = new long[_columns.Length * BucketCount];
        for (int c = 0; c < _columns.Length; c++)
        {
            for (int b = 0; b < BucketCount; b++) targets[c * BucketCount + b] = _columns[c].Buckets[b].SwapOut();
        }

        for (int c = 0; c < _columns.Length; c++)
        {
            for (int b = 0; b < BucketCount; b++) _columns[c].Buckets[b].WaitIngested(targets[c * BucketCount + b]);
        }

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
            foreach (IngestedColumn column in _columns) column.StopWorker();
        }

        if (_logger.IsInfo)
        {
            IngestStats total = new();
            foreach (IngestedColumn column in _columns) total.Add(column.Stats);
            _logger.Info($"Snap leaf ingestion: {total}");
            foreach (IngestedColumn column in _columns) _logger.Info($"Snap leaf ingestion of {column.Column}: {column.Stats}");
        }
    }

    private void ThrowIfFailed()
    {
        if (_failure is { } failure)
            throw new InvalidOperationException("Snap leaf ingestion failed earlier; the entries it buffered are lost and the state ranges must be synced again.", failure);
    }

    private void Fail(Exception e)
    {
        _failure ??= e;
        if (_logger.IsError) _logger.Error("Snap leaf ingestion failed; the snap sync fails when it next writes or drains.", e);
        foreach (IngestedColumn column in _columns)
        {
            foreach (Bucket bucket in column.Buckets) bucket.Pulse();
        }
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

    /// <summary>One ingested column: its buckets, writer, reads and ingest worker.</summary>
    private sealed class IngestedColumn
    {
        public readonly SnapLeafIngestion Owner;
        public readonly FlatDbColumns Column;
        public readonly ISstIngestible Target;
        public readonly IReadOnlyKeyValueStore Live;
        public readonly bool IsIndexed;
        // Storage and storage trie node keys start with the account prefix.
        public readonly int SplitPrefixLength;
        public readonly int EntryOverhead;
        public readonly long BucketBytes;
        public readonly Bucket[] Buckets = new Bucket[BucketCount];
        public readonly IWriteBatch Writer;
        public readonly ISortedKeyValueStore? Reads;
        public readonly IngestStats Stats = new();
        private BlockingCollection<Bucket>? _queue;
        private Thread? _worker;

        public IngestedColumn(SnapLeafIngestion owner, FlatDbColumns column, ISstIngestible target, IReadOnlyKeyValueStore live, bool indexed)
        {
            Owner = owner;
            Column = column;
            Target = target;
            Live = live;
            IsIndexed = indexed;
            SplitPrefixLength = owner._splitByAccount && column is FlatDbColumns.Storage or FlatDbColumns.StorageNodes ? BasePersistence.StoragePrefixPortion : 0;
            EntryOverhead = indexed ? IndexedEntryOverhead : SnapLeafIngestion.EntryOverhead;
            // Trie node buckets are half the size, which keeps the buffers of all four columns within about 3 GiB.
            BucketBytes = indexed ? owner._bucketBytes / 2 : owner._bucketBytes;
            for (int i = 0; i < Buckets.Length; i++) Buckets[i] = new Bucket(this);
            Writer = new ColumnWriter(this);
            Reads = indexed ? new BufferedReads(this) : null;
        }

        public Bucket BucketOf(ReadOnlySpan<byte> key) => Buckets[key[0] >> 4];

        public void Write(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool isDelete)
        {
            Owner.ThrowIfFailed();
            if (!Owner._isActive) throw new InvalidOperationException($"Snap leaf ingestion of {Column} is not active");

            BucketOf(key).Put(key, value, isDelete);
        }

        public void StartWorker()
        {
            BlockingCollection<Bucket> queue = [with(QueuedBatchesPerColumn)];
            _queue = queue;
            _worker = new Thread(() =>
            {
                foreach (Bucket bucket in queue.GetConsumingEnumerable()) bucket.IngestOldest();
            })
            {
                IsBackground = true,
                Name = $"Snap SST {Column}",
            };
            _worker.Start();
        }

        public void StopWorker()
        {
            _queue?.CompleteAdding();
            _worker?.Join();
            _queue?.Dispose();
            _queue = null;
            _worker = null;
        }

        /// <summary>Hands a swapped-out batch of <paramref name="bucket"/> to the worker, waiting while it is <see cref="QueuedBatchesPerColumn"/> behind.</summary>
        public void Enqueue(Bucket bucket)
        {
            try
            {
                (_queue ?? throw new InvalidOperationException($"The ingest worker of {Column} is not running")).Add(bucket);
            }
            catch (InvalidOperationException e)
            {
                Owner.Fail(e);
                throw;
            }
        }

        public void Ingest(ISstIngestWriteBatch batch)
        {
            batch.SealToStagedFiles();
            SstSealStats seal = batch.SealStats;
            long start = Stopwatch.GetTimestamp();
            IReadOnlyList<int> levels = batch.IngestStagedFiles();
            Stats.OnIngested(seal, Stopwatch.GetTimestamp() - start, levels);
        }
    }

    /// <summary>The writes of one key range of a column, swapped out in batches that are ingested in the order they were swapped out.</summary>
    /// <remarks>
    /// A batch stays in <see cref="_pending"/> until its ingest completes, so the reads of an indexed column find a key in
    /// the bucket's batches, or else in the live column, without a gap between the two.
    /// </remarks>
    private sealed class Bucket(IngestedColumn column)
    {
        // A monitor, so drains can wait on it.
        private readonly object _lock = new();
        // Swapped out, oldest first, until ingested.
        private readonly List<ISstIngestWriteBatch> _pending = [];
        private ISstIngestWriteBatch? _batch;
        private long _bytes;
        private long _swapped;
        private long _ingested;

        public void Put(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool isDelete)
        {
            bool full;
            lock (_lock) full = AppendLocked(key, value, isDelete);
            if (full) column.Enqueue(this);
        }

        /// <returns>Whether the batch filled and was swapped out, to be handed to the worker outside the lock.</returns>
        private bool AppendLocked(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool isDelete)
        {
            _batch ??= column.Target.StartSstIngestBatch(column.IsIndexed, column.SplitPrefixLength, column.Owner._compress);
            if (isDelete) _batch.Remove(key);
            else _batch.PutSpan(key, value);
            _bytes += key.Length + value.Length + column.EntryOverhead;
            if (_bytes < column.BucketBytes) return false;

            SwapLocked();
            return true;
        }

        private void SwapLocked()
        {
            _pending.Add(_batch!);
            _batch = null;
            _bytes = 0;
            _swapped++;
        }

        private bool TryGetBufferedLocked(ReadOnlySpan<byte> key, out bool isDelete, out ReadOnlySpan<byte> value)
        {
            if (_batch is not null && _batch.TryGetBuffered(key, out isDelete, out value)) return true;
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                if (_pending[i].TryGetBuffered(key, out isDelete, out value)) return true;
            }

            isDelete = false;
            value = default;
            return false;
        }

        /// <returns>Whether the key is buffered as written, as deleted, or <c>null</c> when it is not buffered.</returns>
        public bool? TryGetBuffered<TArg>(ReadOnlySpan<byte> key, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
        {
            lock (_lock)
            {
                if (!TryGetBufferedLocked(key, out bool isDelete, out ReadOnlySpan<byte> value)) return null;
                if (isDelete) return false;

                action(value, arg);
                return true;
            }
        }

        /// <summary>Swaps out the buffered writes for ingestion.</summary>
        /// <returns>The number of batches swapped out so far, which <see cref="WaitIngested"/> waits for.</returns>
        public long SwapOut()
        {
            bool swapped;
            long target;
            lock (_lock)
            {
                swapped = _batch is not null;
                if (swapped) SwapLocked();
                target = _swapped;
            }

            if (swapped) column.Enqueue(this);
            return target;
        }

        public void WaitIngested(long target)
        {
            lock (_lock)
            {
                while (_ingested < target && column.Owner._failure is null) Monitor.Wait(_lock);
            }
        }

        public void Pulse()
        {
            lock (_lock) Monitor.PulseAll(_lock);
        }

        /// <summary>Seals and ingests the oldest swapped-out batch; run by the column's worker, one batch at a time.</summary>
        public void IngestOldest()
        {
            ISstIngestWriteBatch batch;
            lock (_lock) batch = _pending[0];

            try
            {
                if (column.Owner._failure is null) column.Ingest(batch);
            }
            catch (Exception e)
            {
                batch.DeleteStagedFiles();
                column.Owner.Fail(e);
            }
            finally
            {
                lock (_lock)
                {
                    _pending.RemoveAt(0);
                    _ingested++;
                    Monitor.PulseAll(_lock);
                }

                batch.Dispose();
            }
        }
    }

    private sealed class ColumnWriter(IngestedColumn column) : IWriteBatch
    {
        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) =>
            column.Write(key, value, isDelete: value is null);

        // A null span deletes, as in a RocksDB write batch.
        public void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
            column.Write(key, value, isDelete: value.IsNull());

        public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
            throw new NotSupportedException("Snap leaf ingestion does not support merge writes");

        /// <exception cref="NotSupportedException">Always: what was written is already buffered for ingestion.</exception>
        public void Clear() => throw new NotSupportedException("Snap leaf ingestion cannot take back buffered writes");

        public void Dispose() { }
    }

    /// <summary>Point reads that see the buffered writes of an indexed column before its live data.</summary>
    /// <remarks>
    /// The live column, not a snapshot, backs the reads: a batch leaves its bucket only once ingested, and a snapshot
    /// older than that ingest would miss it.
    /// </remarks>
    private sealed class BufferedReads(IngestedColumn column) : ISortedKeyValueStore
    {
        private const string RangeReadMessage = "A range read of a column being ingested would miss its buffered writes";

        public byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            byte[]? value = null;
            return TryGet(key, flags, static (span, result) => result[0] = span.ToArray(), new Span<byte[]?>(ref value)) ? value : null;
        }

        public bool TryGet<TArg>(scoped ReadOnlySpan<byte> key, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct =>
            column.BucketOf(key).TryGetBuffered(key, action, arg) ?? column.Live.TryGet(key, flags, action, arg);

        public byte[]? FirstKey => throw new InvalidOperationException(RangeReadMessage);

        public byte[]? LastKey => throw new InvalidOperationException(RangeReadMessage);

        public ISortedView GetViewBetween(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive, ReadFlags flags = ReadFlags.None) =>
            throw new InvalidOperationException(RangeReadMessage);
    }

    /// <summary>What a column ingested; updated by its worker only, read once it stopped.</summary>
    private sealed class IngestStats
    {
        public long Files;
        public long Entries;
        public long PresortedFiles;
        public long FileBytes;
        public long SortTicks;
        public long WriteTicks;
        public long IngestTicks;
        public long Deletes;
        // The last counts files whose level was not found.
        public readonly long[] FilesPerLevel = new long[LevelCount + 1];

        public void OnIngested(in SstSealStats seal, long ingestTicks, IReadOnlyList<int> levels)
        {
            if (seal.Entries == 0) return;

            Interlocked.Add(ref Files, seal.Files);
            Entries += seal.Entries;
            Deletes += seal.Deletes;
            FileBytes += seal.FileBytes;
            if (seal.WasPresorted) PresortedFiles += seal.Files;
            SortTicks += seal.SortTicks;
            WriteTicks += seal.WriteTicks;
            IngestTicks += ingestTicks;
            foreach (int level in levels) FilesPerLevel[level is >= 0 and < LevelCount ? level : LevelCount]++;
        }

        public void Add(IngestStats other)
        {
            Files += other.Files;
            Entries += other.Entries;
            PresortedFiles += other.PresortedFiles;
            FileBytes += other.FileBytes;
            SortTicks += other.SortTicks;
            WriteTicks += other.WriteTicks;
            IngestTicks += other.IngestTicks;
            Deletes += other.Deletes;
            for (int i = 0; i < FilesPerLevel.Length; i++) FilesPerLevel[i] += other.FilesPerLevel[i];
        }

        public override string ToString() =>
            $"{Entries:N0} entries ({Deletes:N0} deletes) in {Files:N0} SST files ({PresortedFiles:N0} presorted), {FileBytes / (1024.0 * 1024 * 1024):N1} GiB; " +
            $"files per level L0-L6 {string.Join('/', FilesPerLevel[..LevelCount])}, {FilesPerLevel[LevelCount]} not found; " +
            $"sort {Seconds(SortTicks):N1}s, write {Seconds(WriteTicks):N1}s, ingest {Seconds(IngestTicks):N1}s.";

        private static double Seconds(long ticks) => (double)ticks / Stopwatch.Frequency;
    }
}
