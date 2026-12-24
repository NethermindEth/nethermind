// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence;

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
/// Range deletes: the boundary cleanup of each range commit deletes the keys of a range, which it finds by a range read.
/// A write batch's range read first ingests the buckets that may buffer a key of the range, so it finds those keys too,
/// and its deletes go through the same buckets after them. Each batch tracks the keys it buffers by their first eight
/// bytes, or for storage the address prefix and the first four slot or path bytes, so only a range that may really hold
/// a buffered key makes its bucket ingest early. A probe that only asks whether a range holds a key does not ingest:
/// it treats a range that may hold a buffered write as not empty; see <see cref="Persistence.IBufferedRangeProbe"/>.
/// </para>
/// <para>
/// Atomic batches: the writes an atomic batch makes to these columns are held in the batch and reach the buckets only
/// when it commits, so a batch disposed without a commit leaves nothing; see <see cref="Transaction"/>.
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
    /// Whether the reads back the range deletes and probes of a write batch: a range read then first ingests the buffered
    /// writes it covers, as deleting only the ingested keys of the range would be wrong.
    /// </param>
    internal ISortedKeyValueStore? ReadsOf(FlatDbColumns column, bool forWriteBatch = false) =>
        _byColumn[(int)column] is { } ingested ? forWriteBatch ? ingested.WriteBatchReads : ingested.Reads : null;

    /// <summary>Starts holding the writes of an atomic batch to the ingested columns until it commits.</summary>
    internal Transaction StartTransaction() => new(this);

    /// <summary>
    /// Deletes the files an earlier run staged but never ingested, and starts routing snap writes here, when enabled and
    /// the store supports ingestion.
    /// </summary>
    /// <param name="fullAddressStorageKeys">Whether storage keys lead with the whole address; see <see cref="FlatTrieLayout.FullAddressStorageKeys"/>.</param>
    public void Begin(bool fullAddressStorageKeys = false)
    {
        if (_isActive) return;

        foreach (string dir in _stagingDirs) SweepStagingDir(dir);
        if (_columns.Length == 0) return;

        foreach (IngestedColumn column in _columns)
        {
            column.SetKeyShape(fullAddressStorageKeys);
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
        public readonly int EntryOverhead;
        public readonly long BucketBytes;
        public readonly Bucket[] Buckets = new Bucket[BucketCount];
        public readonly IWriteBatch Writer;
        public readonly ISortedKeyValueStore Reads;
        public readonly ISortedKeyValueStore WriteBatchReads;
        public readonly string StagingDir;
        public IngestStats Stats = new();

        // A key is tracked by its first four bytes and the four at _positionOffset. Storage keys hold the rest of the
        // address at _addressOffset, so a range whose bounds differ there spans addresses and is tracked by the prefix only.
        private int _positionOffset = sizeof(uint);
        private int _addressOffset = -1;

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
            EntryOverhead = indexed ? IndexedEntryOverhead : SnapSstIngestion.EntryOverhead;
            // Trie node buckets are half the size, which keeps the buffers of all four columns within about 3 GiB.
            BucketBytes = indexed ? owner._bucketBytes / 2 : owner._bucketBytes;
            for (int i = 0; i < Buckets.Length; i++) Buckets[i] = new Bucket(this, i);
            Writer = new ColumnWriter(this);
            Reads = indexed ? new NodeReads(this) : new LeafReads(this);
            WriteBatchReads = new WriteBatchRangeReads(this);
        }

        /// <summary>Sets where a key of the column holds what its batches track; see <see cref="Begin"/>.</summary>
        public void SetKeyShape(bool fullAddressStorageKeys)
        {
            const int prefix = BasePersistence.StoragePrefixPortion;
            (int Position, int Address) offsets = Column switch
            {
                // <address 20><slot 32>
                FlatDbColumns.Storage when fullAddressStorageKeys => (BaseFlatPersistence.AccountKeyLength, prefix),
                // <address prefix 4><slot 32><rest of the address 16>
                FlatDbColumns.Storage => (prefix, prefix + ValueHash256.MemorySize),
                // <address prefix 4><path 8><rest of the address 16>
                FlatDbColumns.StorageNodes => (prefix, prefix + BaseTriePersistence.ShortenedPathLength),
                _ => (sizeof(uint), -1),
            };
            (_positionOffset, _addressOffset) = offsets;
        }

        public Bucket BucketOf(ReadOnlySpan<byte> key) => Buckets[key[0] >> 4];

        public ulong GranuleOf(ReadOnlySpan<byte> key) => ((ulong)Word(key, 0, 0x00) << 32) | Word(key, _positionOffset, 0x00);

        /// <summary>The granules of every key in [<paramref name="first"/>, <paramref name="last"/>]; an empty bound is open.</summary>
        private (ulong First, ulong Last) GranulesOf(ReadOnlySpan<byte> first, ReadOnlySpan<byte> last)
        {
            uint firstHead = Word(first, 0, 0x00);
            uint lastHead = Word(last, 0, 0xff);
            bool oneAddress = _addressOffset < 0 || (firstHead == lastHead && Word(first, _addressOffset, 0x00) == Word(last, _addressOffset, 0xff));
            return oneAddress
                ? (((ulong)firstHead << 32) | Word(first, _positionOffset, 0x00), ((ulong)lastHead << 32) | Word(last, _positionOffset, 0xff))
                : ((ulong)firstHead << 32, ((ulong)lastHead << 32) | uint.MaxValue);
        }

        /// <summary>The four bytes of <paramref name="key"/> at <paramref name="offset"/>, padded with <paramref name="padding"/> past its end.</summary>
        private static uint Word(ReadOnlySpan<byte> key, int offset, byte padding)
        {
            if (key.Length >= offset + sizeof(uint)) return BinaryPrimitives.ReadUInt32BigEndian(key[offset..]);

            Span<byte> word = stackalloc byte[sizeof(uint)];
            word.Fill(padding);
            if (key.Length > offset) key[offset..].CopyTo(word);
            return BinaryPrimitives.ReadUInt32BigEndian(word);
        }

        /// <summary>Whether a key in [<paramref name="first"/>, <paramref name="last"/>] may be buffered; an empty bound is open.</summary>
        public bool MayBuffer(ReadOnlySpan<byte> first, ReadOnlySpan<byte> last) => FirstBufferingBucket(first, last) >= 0;

        /// <summary>Ingests every bucket that may buffer a key in [<paramref name="first"/>, <paramref name="last"/>].</summary>
        public void DrainOverlapping(ReadOnlySpan<byte> first, ReadOnlySpan<byte> last)
        {
            for (int i = FirstBufferingBucket(first, last); i >= 0; i = FirstBufferingBucket(first, last, i + 1))
                Buckets[i].Drain();
        }

        private int FirstBufferingBucket(ReadOnlySpan<byte> first, ReadOnlySpan<byte> last, int from = 0)
        {
            (ulong firstGranule, ulong lastGranule) = GranulesOf(first, last);
            int lastBucket = last.IsEmpty ? BucketCount - 1 : last[0] >> 4;
            for (int i = Math.Max(from, first.IsEmpty ? 0 : first[0] >> 4); i <= lastBucket; i++)
            {
                if (Buckets[i].MayBuffer(firstGranule, lastGranule)) return i;
            }

            return -1;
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

    /// <summary>A batch of one bucket, with the granules of its keys; see <see cref="IngestedColumn.GranuleOf"/>.</summary>
    private sealed class BufferedBatch(ISstIngestWriteBatch writes) : IDisposable
    {
        public readonly ISstIngestWriteBatch Writes = writes;
        public readonly GranuleSet Granules = new();
        public long Bytes;

        public void Dispose()
        {
            Writes.Dispose();
            Granules.Dispose();
        }
    }

    /// <summary>A set of granules that answers whether any lies in a range.</summary>
    /// <remarks>
    /// New granules go to a small unsorted tail, merged into the sorted array when the tail fills, so an add costs a
    /// share of one merge and a lookup scans the tail and searches the array.
    /// </remarks>
    private sealed class GranuleSet : IDisposable
    {
        private const int TailSize = 16 * 1024;

        private ulong[] _sorted = [];
        private int _sortedCount;
        private ulong[] _tail = ArrayPool<ulong>.Shared.Rent(TailSize);
        private int _tailCount;

        public void Add(ulong granule)
        {
            // Snap writes come in key order, so most granules repeat the previous one.
            if (_tailCount > 0 && _tail[_tailCount - 1] == granule) return;

            _tail[_tailCount++] = granule;
            if (_tailCount == TailSize) Merge();
        }

        public bool Overlaps(ulong first, ulong last)
        {
            foreach (ulong granule in _tail.AsSpan(0, _tailCount))
            {
                if (granule >= first && granule <= last) return true;
            }

            ReadOnlySpan<ulong> sorted = _sorted.AsSpan(0, _sortedCount);
            int index = sorted.BinarySearch(first);
            if (index < 0) index = ~index;
            return index < sorted.Length && sorted[index] <= last;
        }

        private void Merge()
        {
            Span<ulong> tail = _tail.AsSpan(0, _tailCount);
            tail.Sort();
            ulong[] merged = ArrayPool<ulong>.Shared.Rent(_sortedCount + _tailCount);
            int count = 0, i = 0, j = 0;
            while (i < _sortedCount || j < tail.Length)
            {
                ulong next = j == tail.Length || (i < _sortedCount && _sorted[i] <= tail[j]) ? _sorted[i++] : tail[j++];
                if (count == 0 || merged[count - 1] != next) merged[count++] = next;
            }

            if (_sorted.Length > 0) ArrayPool<ulong>.Shared.Return(_sorted);
            _sorted = merged;
            _sortedCount = count;
            _tailCount = 0;
        }

        public void Dispose()
        {
            if (_sorted.Length > 0) ArrayPool<ulong>.Shared.Return(_sorted);
            ArrayPool<ulong>.Shared.Return(_tail);
            _sorted = [];
            _tail = [];
            _sortedCount = _tailCount = 0;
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
                batch.Granules.Add(column.GranuleOf(key));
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
                        oldest.Dispose();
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

        /// <summary>Whether a batch of the bucket holds a key of a granule in [<paramref name="first"/>, <paramref name="last"/>].</summary>
        public bool MayBuffer(ulong first, ulong last)
        {
            lock (_lock)
            {
                if (_live is not null && _live.Granules.Overlaps(first, last)) return true;
                foreach (BufferedBatch batch in _pending)
                {
                    if (batch.Granules.Overlaps(first, last)) return true;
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
    /// <remarks>
    /// The live column, not a snapshot, backs the reads, as for <see cref="NodeReads"/>: a read that finds no buffered
    /// batch over its keys finds every earlier write of them ingested.
    /// </remarks>
    private sealed class LeafReads(IngestedColumn column) : ISortedKeyValueStore
    {
        public byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) =>
            column.MayBuffer(key, key) ? null : column.Live.Get(key, flags);

        public bool TryGet<TArg>(scoped ReadOnlySpan<byte> key, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct =>
            !column.MayBuffer(key, key) && column.Live.TryGet(key, flags, action, arg);

        public byte[]? FirstKey => throw RangeReadException();

        public byte[]? LastKey => throw RangeReadException();

        public ISortedView GetViewBetween(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive, ReadFlags flags = ReadFlags.None) =>
            column.MayBuffer(firstKeyInclusive, lastKeyExclusive) ? EmptyView.Instance : column.Live.GetViewBetween(firstKeyInclusive, lastKeyExclusive, flags);
    }

    /// <summary>The reads that back the range deletes and probes of a snap write batch.</summary>
    /// <remarks>
    /// A range read first ingests the buckets that may buffer a key of its range, so it sees every key written before it,
    /// and the deletes it leads to go through the buckets after those writes. A probe asks <see cref="MayBuffer"/>
    /// instead, so it ingests nothing. Point reads are those of a snap sync reader.
    /// </remarks>
    private sealed class WriteBatchRangeReads(IngestedColumn column) : ISortedKeyValueStore, IBufferedRangeProbe
    {
        public byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => column.Reads.Get(key, flags);

        public bool TryGet<TArg>(scoped ReadOnlySpan<byte> key, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct =>
            column.Reads.TryGet(key, flags, action, arg);

        public byte[]? FirstKey
        {
            get
            {
                column.DrainOverlapping([], []);
                return column.Live.FirstKey;
            }
        }

        public byte[]? LastKey
        {
            get
            {
                column.DrainOverlapping([], []);
                return column.Live.LastKey;
            }
        }

        public ISortedView GetViewBetween(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive, ReadFlags flags = ReadFlags.None)
        {
            column.DrainOverlapping(firstKeyInclusive, lastKeyExclusive);
            return column.Live.GetViewBetween(firstKeyInclusive, lastKeyExclusive, flags);
        }

        public bool MayBuffer(ReadOnlySpan<byte> firstKey, ReadOnlySpan<byte> lastKey) => column.MayBuffer(firstKey, lastKey);
    }

    /// <summary>
    /// Holds the writes an atomic batch makes to the ingested columns, and hands them to the buckets, in the order made,
    /// only on <see cref="Commit"/>; disposed without a commit, it drops them.
    /// </summary>
    internal sealed class Transaction(SnapSstIngestion owner) : IDisposable
    {
        private readonly RecordedWrites?[] _byColumn = new RecordedWrites?[owner._byColumn.Length];

        /// <summary>The writer of <paramref name="column"/> for this transaction, or <c>null</c> when the column is not ingested.</summary>
        public IWriteBatch? WriterOf(FlatDbColumns column) =>
            owner._byColumn[(int)column] is null ? null : _byColumn[(int)column] ??= new RecordedWrites();

        /// <summary>Hands the held writes to the buckets.</summary>
        public void Commit()
        {
            try
            {
                for (int i = 0; i < _byColumn.Length; i++) _byColumn[i]?.ReplayTo(owner._byColumn[i]!.Writer);
            }
            finally
            {
                Dispose();
            }
        }

        public void Dispose()
        {
            for (int i = 0; i < _byColumn.Length; i++)
            {
                _byColumn[i]?.Dispose();
                _byColumn[i] = null;
            }
        }
    }

    /// <summary>Writes kept in a pooled buffer as key length, value length (-1 for a delete), key and value.</summary>
    private sealed class RecordedWrites : IWriteBatch
    {
        private const int HeaderSize = 2 * sizeof(int);

        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(4096);
        private int _length;

        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) => Record(key, value, value is null);

        // A null span deletes, as in a RocksDB write batch.
        public void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => Record(key, value, value.IsNull());

        public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
            throw new NotSupportedException("Snap SST ingestion does not support merge writes");

        public void Clear() => _length = 0;

        private void Record(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool isDelete)
        {
            int valueLength = isDelete ? 0 : value.Length;
            int needed = _length + HeaderSize + key.Length + valueLength;
            if (needed > _buffer.Length)
            {
                byte[] grown = ArrayPool<byte>.Shared.Rent(Math.Max(needed, 2 * _buffer.Length));
                _buffer.AsSpan(0, _length).CopyTo(grown);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = grown;
            }

            Span<byte> record = _buffer.AsSpan(_length, needed - _length);
            BinaryPrimitives.WriteInt32LittleEndian(record, key.Length);
            BinaryPrimitives.WriteInt32LittleEndian(record[sizeof(int)..], isDelete ? -1 : valueLength);
            key.CopyTo(record[HeaderSize..]);
            if (!isDelete) value.CopyTo(record[(HeaderSize + key.Length)..]);
            _length = needed;
        }

        public void ReplayTo(IWriteBatch writer)
        {
            for (int position = 0; position < _length;)
            {
                ReadOnlySpan<byte> record = _buffer.AsSpan(position, _length - position);
                int keyLength = BinaryPrimitives.ReadInt32LittleEndian(record);
                int valueLength = BinaryPrimitives.ReadInt32LittleEndian(record[sizeof(int)..]);
                ReadOnlySpan<byte> key = record.Slice(HeaderSize, keyLength);
                if (valueLength < 0) writer.Set(key, null);
                else writer.PutSpan(key, record.Slice(HeaderSize + keyLength, valueLength));
                position += HeaderSize + keyLength + Math.Max(valueLength, 0);
            }
        }

        public void Dispose()
        {
            if (_buffer.Length == 0) return;
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
            _length = 0;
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
