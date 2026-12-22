// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Diagnostics;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;

namespace Nethermind.State.Flat.Sync.Snap;

/// <summary>
/// Routes the flat accounts and storage slots, and the <see cref="FlatDbColumns.StateNodes"/> and
/// <see cref="FlatDbColumns.StorageNodes"/> trie nodes, that snap sync writes during the state ranges into sorted SST
/// files ingested into the flat DB, instead of RocksDB write batches. Each group is enabled by its own config flag.
/// </summary>
/// <remarks>
/// <para>
/// Writes are buffered per column in <see cref="BucketCount"/> buckets by the first nibble of the key, so the buckets
/// follow the account range partitions, which each move left to right. The write that fills a bucket swaps its batch
/// out, sorts it, writes it to one SST file and ingests it, so most keys skip the memtable, the write queue and the
/// compactions of the upper levels.
/// </para>
/// <para>
/// Ordering: a key always maps to the same bucket, and a bucket ingests its batches one at a time in the order they
/// were swapped out, each file with a sequence number above everything written before, so a later write of a key
/// always wins. While active, these columns are written only through here; the snap sync writes nothing else to them,
/// and every other writer (a checkpoint discard, trie reassembly, healing) runs before <see cref="Begin"/> or after
/// <see cref="End"/>.
/// </para>
/// <para>
/// Visibility: a swapped-out batch stays in its bucket until its ingest completes, so a key written before a read is
/// either buffered or in the live column. Snap sync readers (<see cref="Persistence.ReaderFlags.Sync"/>) read the trie
/// node columns through a key index of the buffered batches and then the live column, so a node read sees every node
/// written before it, as with write batches. Leaf batches keep no index; a leaf read whose key or range may hold a
/// buffered write sees nothing there. The only such reads are the boundary checks that rebuild an elided trie leaf from
/// flat, and for them a missing leaf is the safe answer: the boundary node is left unwritten for healing to fetch,
/// never stored over a leaf value that a newer buffered write replaces.
/// </para>
/// <para>
/// Durability matches the write batches it replaces: snap writes skip the WAL and are durable only once a checkpoint
/// flushes them, and a resumed sync discards whatever was written after the checkpoint. <see cref="Drain"/> runs
/// ahead of each checkpoint flush. Files are staged in a directory of their own, and those staged but not ingested at a
/// crash are deleted on the next <see cref="Begin"/>, also when ingestion is off by then.
/// A failed ingest loses the entries of its file, so it stops the node before a checkpoint can claim them; the next
/// run syncs them again.
/// </para>
/// </remarks>
public sealed class SnapSstIngestion
{
    internal const int BucketCount = 16;
    internal const long BucketBytes = 64L * 1024 * 1024;

    // The per-entry index the SST batch keeps next to the bytes; an indexed batch also has a hash slot or two per entry.
    private const int EntryOverhead = 32;
    private const int IndexedEntryOverhead = 40;
    // 256 account ranges: on mainnet a batch writes about two of them, so splitting adds about one file per batch.
    private const int AccountRangeBits = 8;

    private readonly IngestedColumn?[] _byColumn = new IngestedColumn?[Enum.GetValues<FlatDbColumns>().Length];
    private readonly IngestedColumn[] _columns;
    private readonly string[] _stagingDirs;
    private readonly long _bucketBytes;
    private readonly int _accountRangeBits;
    private readonly ILogger _logger;
    private readonly IProcessExitSource _processExitSource;
    private volatile bool _isActive;
    private volatile Exception? _failure;

    /// <summary>An instance that never ingests, for a persistence that snap sync does not write.</summary>
    public static SnapSstIngestion Disabled { get; } = new(new MemColumnsDb<FlatDbColumns>(), ingestLeaves: false, ingestTrieNodes: false, BucketBytes, new ProcessExitSource(CancellationToken.None), LimboLogs.Instance);

    /// <remarks>Only the <see cref="FlatLayout.Flat"/> layout writes through here, so on any other layout nothing is ingested.</remarks>
    public SnapSstIngestion(IColumnsDb<FlatDbColumns> db, IFlatDbConfig config, IProcessExitSource processExitSource, ILogManager logManager)
        : this(db, IsFlat(config) && config.SnapIngestLeaves, IsFlat(config) && config.SnapIngestTrieNodes, BucketBytes, processExitSource, logManager,
            config.SnapIngestSplitFiles ? AccountRangeBits : 0)
    {
        if (!IsFlat(config) && (config.SnapIngestLeaves || config.SnapIngestTrieNodes) && _logger.IsInfo)
            _logger.Info($"Snap sync ingests no SST files on the {config.Layout} layout, only on {FlatLayout.Flat}.");
    }

    private static bool IsFlat(IFlatDbConfig config) => config.Layout == FlatLayout.Flat;

    /// <param name="accountRangeBits">
    /// When above 0, files are split: <see cref="FlatDbColumns.Storage"/> and <see cref="FlatDbColumns.StorageNodes"/>
    /// batches get one file per range of this many leading account hash bits, and every file is cut at the highest key
    /// its bucket ingested before.
    /// </param>
    /// <remarks>
    /// The account ranges keep a batch's storage of accounts far apart in separate files, so later batches overlap only
    /// the ranges they write. The cut at the ingested keys puts keys written behind earlier files, such as trie node
    /// parents written after their children, in a file of their own, so the rest of the batch overlaps nothing.
    /// </remarks>
    internal SnapSstIngestion(IColumnsDb<FlatDbColumns> db, bool ingestLeaves, bool ingestTrieNodes, long bucketBytes, IProcessExitSource processExitSource, ILogManager logManager,
        int accountRangeBits = 0)
    {
        _logger = logManager.GetClassLogger<SnapSstIngestion>();
        _processExitSource = processExitSource;
        _bucketBytes = bucketBytes;
        _accountRangeBits = accountRangeBits;
        _stagingDirs = [.. Enum.GetValues<FlatDbColumns>().Select(c => db.GetColumnDb(c)).OfType<ISstIngestible>().Select(StagingDirOf).Distinct()];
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
            if (db.GetColumnDb(column) is not (ISstIngestible and ISortedKeyValueStore)) return;
        }

        foreach (FlatDbColumns column in group)
        {
            IDb columnDb = db.GetColumnDb(column);
            columns.Add(new IngestedColumn(this, column, (ISstIngestible)columnDb, (ISortedKeyValueStore)columnDb, indexed));
        }
    }

    /// <summary>The directory snap sync stages its files in, which no other consumer of <paramref name="target"/> uses.</summary>
    internal static string StagingDirOf(ISstIngestible target) => Path.Combine(target.IngestStagingDir, "snap");

    /// <summary>Whether snap writes to the ingested columns go through here.</summary>
    public bool IsActive => _isActive;

    /// <summary>The number of SST files ingested so far.</summary>
    internal long IngestedFiles => _columns.Sum(static c => Interlocked.Read(ref c.Stats.Files));

    /// <summary>The number of SST files of <paramref name="column"/> ingested so far.</summary>
    internal long IngestedFilesOf(FlatDbColumns column) => _byColumn[(int)column] is { } ingested ? Interlocked.Read(ref ingested.Stats.Files) : 0;

    /// <summary>The writer of <paramref name="column"/>, or <c>null</c> when the column is not ingested.</summary>
    internal IWriteBatch? WriterOf(FlatDbColumns column) => _byColumn[(int)column]?.Writer;

    /// <summary>
    /// Reads of <paramref name="column"/> that take its buffered writes into account, or <c>null</c> when the column is
    /// not ingested; see the remarks of <see cref="SnapSstIngestion"/>.
    /// </summary>
    /// <param name="column">The column to read.</param>
    /// <param name="forWriteBatch">
    /// Whether the reads back the range deletes of a write batch, which throw on a range that may hold buffered writes,
    /// as deleting only the ingested keys of the range would be wrong. No range-phase write batch deletes a range.
    /// </param>
    internal ISortedKeyValueStore? ReadsOf(FlatDbColumns column, bool forWriteBatch = false) =>
        _byColumn[(int)column] is { } ingested ? forWriteBatch ? ingested.WriteBatchReads : ingested.Reads : null;

    /// <summary>
    /// Deletes the files an earlier run staged but never ingested, and starts routing snap writes here, when enabled and
    /// the store supports ingestion.
    /// </summary>
    public void Begin()
    {
        if (_isActive) return;

        foreach (string dir in _stagingDirs) SweepStagingDir(dir);
        if (_columns.Length == 0) return;

        foreach (IngestedColumn column in _columns)
        {
            column.Stats = new IngestStats();
            if (!column.SplitsFiles) continue;

            foreach (Bucket bucket in column.Buckets) bucket.ResetHighWaterMark();
        }

        _failure = null;
        _isActive = true;
    }

    /// <summary>Ingests every buffered write.</summary>
    /// <exception cref="InvalidOperationException">An ingest failed, so some written entries are lost.</exception>
    public void Drain()
    {
        try
        {
            Parallel.ForEach(_columns.SelectMany(static c => c.Buckets), static bucket => bucket.Drain());
        }
        catch (AggregateException) when (_failure is not null)
        {
            ThrowIfFailed();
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
        }

        if (_logger.IsInfo) _logger.Info($"Snap sync ingested {string.Join("; ", _columns.Select(static c => $"{c.Column}: {c.Stats}"))}");
    }

    private void ThrowIfFailed()
    {
        if (_failure is { } failure)
            throw new InvalidOperationException("Snap SST ingestion failed earlier; the entries it buffered are lost and the state ranges must be synced again.", failure);
    }

    // The snap sync dispatcher logs a failed response and requests the range again, so without the exit the sync
    // would download and drop ranges until a restart.
    private void Fail(Exception e)
    {
        if (Interlocked.CompareExchange(ref _failure, e, null) is not null) return;

        if (_logger.IsError) _logger.Error("Snap SST ingestion failed, so the entries it buffered are lost. The node stops; the next run syncs the lost state ranges again.", e);
        _processExitSource.Exit(ExitCodes.GeneralError);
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

    /// <summary>One ingested column: its buckets, writer and reads.</summary>
    private sealed class IngestedColumn
    {
        public readonly SnapSstIngestion Owner;
        public readonly FlatDbColumns Column;
        public readonly ISstIngestible Target;
        public readonly ISortedKeyValueStore Live;
        public readonly bool IsIndexed;
        public readonly int SplitPrefixBits;
        public readonly bool SplitsFiles;
        // Whether batches keep their key range, which leaf reads check.
        public readonly bool TracksRange;
        public readonly int EntryOverhead;
        public readonly long BucketBytes;
        public readonly Bucket[] Buckets = new Bucket[BucketCount];
        public readonly IWriteBatch Writer;
        public readonly ISortedKeyValueStore Reads;
        public readonly ISortedKeyValueStore WriteBatchReads;
        public readonly string StagingDir;
        public IngestStats Stats = new();

        public IngestedColumn(SnapSstIngestion owner, FlatDbColumns column, ISstIngestible target, ISortedKeyValueStore live, bool indexed)
        {
            Owner = owner;
            Column = column;
            Target = target;
            StagingDir = StagingDirOf(target);
            Live = live;
            IsIndexed = indexed;
            // Storage and storage trie node keys start with the account prefix.
            SplitsFiles = owner._accountRangeBits > 0;
            SplitPrefixBits = column is FlatDbColumns.Storage or FlatDbColumns.StorageNodes ? owner._accountRangeBits : 0;
            TracksRange = !indexed;
            EntryOverhead = indexed ? IndexedEntryOverhead : SnapSstIngestion.EntryOverhead;
            // Trie node buckets are half the size, which keeps the buffers of all four columns within about 3 GiB.
            BucketBytes = indexed ? owner._bucketBytes / 2 : owner._bucketBytes;
            for (int i = 0; i < Buckets.Length; i++) Buckets[i] = new Bucket(this, i);
            Writer = new ColumnWriter(this);
            Reads = indexed ? new NodeReads(this) : new LeafReads(this, throwOnBuffered: false);
            WriteBatchReads = indexed ? Reads : new LeafReads(this, throwOnBuffered: true);
        }

        public Bucket BucketOf(ReadOnlySpan<byte> key) => Buckets[key[0] >> 4];

        /// <summary>Whether a key in [<paramref name="first"/>, <paramref name="last"/>] may be buffered.</summary>
        public bool MayBuffer(ReadOnlySpan<byte> first, ReadOnlySpan<byte> last, bool isLastInclusive)
        {
            int lastBucket = last.IsEmpty ? BucketCount - 1 : last[0] >> 4;
            for (int i = first.IsEmpty ? 0 : first[0] >> 4; i <= lastBucket; i++)
            {
                if (Buckets[i].MayBuffer(first, last, isLastInclusive)) return true;
            }

            return false;
        }

        public void Write(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool isDelete)
        {
            Owner.ThrowIfFailed();
            if (!Owner._isActive) throw new InvalidOperationException($"Snap SST ingestion of {Column} is not active");

            BucketOf(key).Put(key, value, isDelete);
        }

        public SstSealStats Ingest(ISstIngestWriteBatch batch, ReadOnlySpan<byte> splitAfter)
        {
            long start = Stopwatch.GetTimestamp();
            SstSealStats seal = batch.Seal(splitAfter);
            long sealedAt = Stopwatch.GetTimestamp();
            batch.Ingest();
            Stats.OnIngested(seal, sealedAt - start, Stopwatch.GetTimestamp() - sealedAt);
            return seal;
        }
    }

    /// <summary>A batch of one bucket, with the range of its keys for a leaf column.</summary>
    private sealed class BufferedBatch(ISstIngestWriteBatch writes)
    {
        public readonly ISstIngestWriteBatch Writes = writes;
        public long Bytes;
        private byte[] _min = [];
        private byte[] _max = [];
        private int _minLength = -1;
        private int _maxLength;

        private ReadOnlySpan<byte> Min => _min.AsSpan(0, _minLength);

        /// <summary>The highest key written, empty when none was.</summary>
        public ReadOnlySpan<byte> Max => _max.AsSpan(0, _maxLength);

        public void AddToRange(ReadOnlySpan<byte> key)
        {
            if (_minLength < 0 || key.SequenceCompareTo(Min) < 0) _minLength = CopyTo(ref _min, key);
            if (key.SequenceCompareTo(Max) > 0) _maxLength = CopyTo(ref _max, key);
        }

        public bool Overlaps(ReadOnlySpan<byte> first, ReadOnlySpan<byte> last, bool isLastInclusive)
        {
            if (_minLength < 0 || first.SequenceCompareTo(Max) > 0) return false;
            int lastToMin = last.IsEmpty ? 1 : last.SequenceCompareTo(Min);
            return isLastInclusive ? lastToMin >= 0 : lastToMin > 0;
        }

        private static int CopyTo(ref byte[] buffer, ReadOnlySpan<byte> key)
        {
            if (buffer.Length < key.Length) buffer = new byte[Math.Max(key.Length, 64)];
            key.CopyTo(buffer);
            return key.Length;
        }
    }

    /// <summary>The writes of one key range of a column, swapped out in batches that are ingested in the order they were swapped out.</summary>
    /// <remarks>
    /// A batch stays in <see cref="_pending"/> until its ingest completes, so a read finds a key written before it in
    /// the bucket's batches or else in the live column, without a gap between the two.
    /// </remarks>
    private sealed class Bucket(IngestedColumn column, int index)
    {
        // Guards the batches; held only to append, swap out and look up, never while a file is written.
        private readonly Lock _lock = new();
        // Held while ingesting, so the batches of the bucket are ingested one at a time in swap order.
        private readonly Lock _ingestLock = new();
        // Swapped out, oldest first, until ingested.
        private readonly List<BufferedBatch> _pending = [];
        private BufferedBatch? _live;
        private long _swapped;
        private long _ingested;
        // The highest key of the batches ingested so far, kept under _ingestLock when files are split.
        private byte[] _highWaterMark = [];

        /// <summary>
        /// Sets the mark to the highest key of this bucket in the live column, so the first batches of a resumed sync are
        /// cut over what an earlier run ingested, and a rerun after a wipe starts as a fresh one.
        /// </summary>
        public void ResetHighWaterMark()
        {
            if (index == BucketCount - 1)
            {
                _highWaterMark = column.Live.LastKey is { Length: > 0 } last && last[0] >> 4 == index ? last : [];
                return;
            }

            byte[] end = [(byte)((index + 1) << 4)];
            using ISortedView view = column.Live.GetViewBetween([(byte)(index << 4)], end);
            _highWaterMark = view is IBackwardSeekableSortedView seekable && seekable.SeekBefore(end) ? view.CurrentKey.ToArray() : [];
        }

        public void Put(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool isDelete)
        {
            long swapped;
            lock (_lock)
            {
                BufferedBatch batch = _live ??= new BufferedBatch(column.Target.StartSstIngestBatch(column.StagingDir, column.IsIndexed, column.SplitPrefixBits));
                if (isDelete) batch.Writes.Remove(key);
                else batch.Writes.PutSpan(key, value);
                if (column.TracksRange) batch.AddToRange(key);
                batch.Bytes += key.Length + value.Length + column.EntryOverhead;
                if (batch.Bytes < column.BucketBytes) return;

                swapped = SwapLocked();
            }

            IngestUpTo(swapped);
        }

        /// <summary>Swaps out the buffered writes and ingests every batch swapped out so far.</summary>
        public void Drain()
        {
            long swapped;
            lock (_lock) swapped = _live is null ? _swapped : SwapLocked();
            IngestUpTo(swapped);
        }

        private long SwapLocked()
        {
            _pending.Add(_live!);
            _live = null;
            return ++_swapped;
        }

        private void IngestUpTo(long swapped)
        {
            lock (_ingestLock)
            {
                while (_ingested < swapped)
                {
                    column.Owner.ThrowIfFailed();
                    BufferedBatch oldest;
                    lock (_lock) oldest = _pending[0];
                    try
                    {
                        if (column.SplitsFiles)
                        {
                            SstSealStats seal = column.Ingest(oldest.Writes, _highWaterMark);
                            if (seal.HighestKey is { } highest && highest.AsSpan().SequenceCompareTo(_highWaterMark) > 0) _highWaterMark = highest;
                        }
                        else column.Ingest(oldest.Writes, default);
                    }
                    catch (Exception e)
                    {
                        oldest.Writes.DeleteStagedFiles();
                        column.Owner.Fail(e);
                        throw;
                    }
                    finally
                    {
                        lock (_lock) _pending.RemoveAt(0);
                        _ingested++;
                        oldest.Writes.Dispose();
                    }
                }
            }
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

        private bool TryGetBufferedLocked(ReadOnlySpan<byte> key, out bool isDelete, out ReadOnlySpan<byte> value)
        {
            if (_live is not null && _live.Writes.TryGetBuffered(key, out isDelete, out value)) return true;
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                if (_pending[i].Writes.TryGetBuffered(key, out isDelete, out value)) return true;
            }

            isDelete = false;
            value = default;
            return false;
        }

        public bool MayBuffer(ReadOnlySpan<byte> first, ReadOnlySpan<byte> last, bool isLastInclusive)
        {
            lock (_lock)
            {
                if (_live is not null && _live.Overlaps(first, last, isLastInclusive)) return true;
                foreach (BufferedBatch batch in _pending)
                {
                    if (batch.Overlaps(first, last, isLastInclusive)) return true;
                }

                return false;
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
            throw new NotSupportedException("Snap SST ingestion does not support merge writes");

        /// <exception cref="NotSupportedException">Always: what was written is already buffered for ingestion.</exception>
        public void Clear() => throw new NotSupportedException("Snap SST ingestion cannot take back buffered writes");

        public void Dispose() { }
    }

    /// <summary>Point reads of a trie node column that see its buffered writes before its live data; range reads throw.</summary>
    /// <remarks>
    /// The live column, not a snapshot, backs the reads: a batch leaves its bucket only once ingested, and a snapshot
    /// older than that ingest would miss it.
    /// </remarks>
    private sealed class NodeReads(IngestedColumn column) : ISortedKeyValueStore
    {
        public byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            byte[]? value = null;
            return TryGet(key, flags, static (span, result) => result[0] = span.ToArray(), new Span<byte[]?>(ref value)) ? value : null;
        }

        public bool TryGet<TArg>(scoped ReadOnlySpan<byte> key, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct =>
            column.BucketOf(key).TryGetBuffered(key, action, arg) ?? column.Live.TryGet(key, flags, action, arg);

        public byte[]? FirstKey => throw RangeReadException();

        public byte[]? LastKey => throw RangeReadException();

        public ISortedView GetViewBetween(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive, ReadFlags flags = ReadFlags.None) =>
            throw RangeReadException();
    }

    /// <summary>Reads of a leaf column that see nothing at a key or in a range that may hold a buffered write.</summary>
    /// <param name="throwOnBuffered">Whether a range read that may hold a buffered write throws instead.</param>
    /// <remarks>
    /// The live column, not a snapshot, backs the reads, as for <see cref="NodeReads"/>: a read that finds no buffered
    /// batch over its keys finds every earlier write of them ingested.
    /// </remarks>
    private sealed class LeafReads(IngestedColumn column, bool throwOnBuffered) : ISortedKeyValueStore
    {
        public byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) =>
            column.MayBuffer(key, key, isLastInclusive: true) ? null : column.Live.Get(key, flags);

        public bool TryGet<TArg>(scoped ReadOnlySpan<byte> key, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct =>
            !column.MayBuffer(key, key, isLastInclusive: true) && column.Live.TryGet(key, flags, action, arg);

        public byte[]? FirstKey => throw RangeReadException();

        public byte[]? LastKey => throw RangeReadException();

        public ISortedView GetViewBetween(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive, ReadFlags flags = ReadFlags.None)
        {
            if (!column.MayBuffer(firstKeyInclusive, lastKeyExclusive, isLastInclusive: false))
                return column.Live.GetViewBetween(firstKeyInclusive, lastKeyExclusive, flags);

            return throwOnBuffered ? throw RangeReadException() : EmptyView.Instance;
        }
    }

    private static InvalidOperationException RangeReadException() =>
        new("A range read of a column being ingested would miss its buffered writes");

    private sealed class EmptyView : ISortedView
    {
        public static readonly EmptyView Instance = new();

        public bool StartBefore(ReadOnlySpan<byte> value) => false;

        public bool MoveNext() => false;

        public ReadOnlySpan<byte> CurrentKey => throw new InvalidOperationException("The view is empty");

        public ReadOnlySpan<byte> CurrentValue => throw new InvalidOperationException("The view is empty");

        public void Dispose() { }
    }

    /// <summary>What a column ingested.</summary>
    private sealed class IngestStats
    {
        public long Files;
        private long _batches;
        private long _entries;
        private long _deletes;
        private long _fileBytes;
        private long _sealTicks;
        private long _ingestTicks;

        public void OnIngested(in SstSealStats seal, long sealTicks, long ingestTicks)
        {
            if (seal.Entries == 0) return;

            Interlocked.Increment(ref _batches);
            Interlocked.Add(ref Files, seal.Files);
            Interlocked.Add(ref _entries, seal.Entries);
            Interlocked.Add(ref _deletes, seal.Deletes);
            Interlocked.Add(ref _fileBytes, seal.FileBytes);
            Interlocked.Add(ref _sealTicks, sealTicks);
            Interlocked.Add(ref _ingestTicks, ingestTicks);
        }

        public override string ToString() =>
            $"{_entries:N0} entries ({_deletes:N0} deletes) in {Files:N0} SST files of {_batches:N0} batches, {_fileBytes / (1024.0 * 1024 * 1024):N1} GiB, " +
            $"seal {Seconds(_sealTicks):N0} s, ingest {Seconds(_ingestTicks):N0} s";

        private static double Seconds(long ticks) => (double)ticks / Stopwatch.Frequency;
    }
}
