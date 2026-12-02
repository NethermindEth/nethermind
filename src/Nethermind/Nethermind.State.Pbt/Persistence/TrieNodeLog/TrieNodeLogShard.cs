// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat;

namespace Nethermind.State.Pbt.Persistence.TrieNodeLog;

/// <summary>
/// One shard of the <see cref="TrieNodeLog"/>: a sequence of generation files in <c>basePath</c> with their own
/// index, version counter and merge worker. See the type's remarks for the consistency protocol shared with
/// <see cref="TrieNodeLogView"/> and <see cref="TrieNodeLogWriteBatch"/>.
/// </summary>
/// <remarks>
/// <para>Every log-backed batch gets a version <c>V</c> and stores it in the PBT metadata column inside the
/// same RocksDB batch as the state pointer, so a RocksDB snapshot pins the log version a reader must see; the
/// view serves only records with <c>version &lt;= V</c>, following a record's <c>prev</c> link within its
/// generation and the older generations' indexes beyond it. A metadata marker <c>N</c> records the newest generation whose latest record per
/// key is in RocksDB; a view does not pin generations at or below the <c>N</c> of its snapshot.</para>
/// <para>Recovery keeps, per surviving file, the prefix up to the last commit record whose version the metadata
/// column confirms; records of a batch whose RocksDB write did not happen are discarded, files at or below
/// <c>N</c> are deleted.</para>
/// </remarks>
public sealed class TrieNodeLogShard : IAsyncDisposable
{
    private const string FilePrefix = "gen-";
    private const string FileExtension = ".log";
    private const int ScanBufferSize = 4 * 1024 * 1024;

    private void OnDeleteFailed(string path, Exception e)
    {
        if (_logger.IsWarn) _logger.Warn($"Could not delete merged trie node log file {path}: {e.Message}");
    }

    private static readonly int ColumnCount = Enum.GetValues<PbtColumns>().Length;

    private static long _listCountTotal;

    private readonly string _basePath;
    private readonly IColumnsDb<PbtColumns> _db;
    private readonly ILogger _logger;
    private readonly long _generationBytes;
    private readonly int _indexCapacity;
    private readonly int _mergeLag;
    private readonly int _maxBacklog;
    private readonly SemaphoreSlim _mergeLimiter;
    private readonly ManualResetEventSlim _merged = new();
    private readonly TrieNodeLogShard? _secondLevel;

    private readonly Lock _lock = new();
    private readonly List<TrieNodeLogGeneration> _generations = []; // oldest first; every generation still in memory
    // Held shared by a reader from pinning the live generations to binding to its snapshot, exclusively while a
    // merged generation leaves the list: a generation committed before that snapshot and merged right after it
    // is otherwise in neither the snapshot nor the reader's pins.
    private readonly ReaderWriterLockSlim _retention = new(LockRecursionPolicy.NoRecursion);
    private TrieNodeLogGeneration? _active;
    private ulong _nextGeneration;
    private ulong _version;
    private int _openBatch;
    private int _poisoned;
    private int _disposed;

    // One batch is open per shard at a time; its pending-key map is kept across batches so its entry arrays
    // (which grow past the LOH threshold) are not reallocated every batch.
    private Dictionary<ulong, TrieNodeLogWriteBatch.Pending>? _pendingPool;

    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private readonly SemaphoreSlim _flushSignal = new(0);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _flushWorker;

    // The gauges are shared by every shard, so each shard contributes the change since its last report.
    private int _reportedActive;
    private int _reportedSealed;
    private int _reportedListCount;
    private long _reportedBytes;

    /// <param name="versionName">
    /// Name of the shard whose version key confirms the records: this shard's own name, or for a second-level shard the
    /// name of the first-level shard it copies from, whose records keep their versions there.
    /// </param>
    /// <param name="mergeLimiter">Caps concurrent merges across every shard of the log.</param>
    /// <param name="backlogMargin">Sealed generations allowed beyond <paramref name="mergeLag"/> before a roll waits for a merge.</param>
    /// <param name="secondLevel">Shard a merged generation is copied into instead of RocksDB; null merges into RocksDB.</param>
    public TrieNodeLogShard(string name, string versionName, PbtColumns[] columns, string basePath, IColumnsDb<PbtColumns> db, long generationBytes, int indexRatio, int mergeLag, int backlogMargin, SemaphoreSlim mergeLimiter, TrieNodeLogShard? secondLevel, ILogManager logManager)
    {
        Name = name;
        IsSecondLevel = versionName != name;
        Columns = columns;
        ColumnLabel = TrieNodeLog.ColumnLabel(columns[0]);
        VersionKey = Keccak.Compute($"TrieNodeLogVersion:{versionName}").BytesToArray();
        FlushedGenerationKey = Keccak.Compute($"TrieNodeLogFlushedGeneration:{name}").BytesToArray();
        GenerationKey = Keccak.Compute($"TrieNodeLogGeneration:{name}").BytesToArray();
        _basePath = basePath;
        _db = db;
        _logger = logManager.GetClassLogger<TrieNodeLogShard>();
        _generationBytes = generationBytes;
        _indexCapacity = TrieNodeLogGeneration.CapacityFor(generationBytes, indexRatio);
        _mergeLag = mergeLag;
        _maxBacklog = mergeLag + backlogMargin;
        _mergeLimiter = mergeLimiter;
        _secondLevel = secondLevel;

        Directory.CreateDirectory(basePath);
        Recover();
        _flushWorker = Task.Run(FlushWorker);
    }

    public string Name { get; }

    /// <summary>Whether this shard holds generations copied from a first-level shard rather than persistence batches.</summary>
    public bool IsSecondLevel { get; }

    /// <summary>The node-group columns this shard holds records of; a record's column follows from its key.</summary>
    public PbtColumns[] Columns { get; }

    /// <summary>Column label of this shard's byte metrics.</summary>
    public string ColumnLabel { get; }

    public byte[] VersionKey { get; }

    public byte[] FlushedGenerationKey { get; }

    /// <summary>Metadata key of the newest generation a committed batch wrote to; its file must exist until merged.</summary>
    public byte[] GenerationKey { get; }

    /// <summary>Pins every live generation for a new reader; the reader must then <see cref="TrieNodeLogView.Bind"/> or dispose the view on this same thread.</summary>
    public TrieNodeLogView PinLiveGenerations()
    {
        _retention.EnterReadLock();
        try
        {
            using Lock.Scope _ = _lock.EnterScope();
            return new TrieNodeLogView(this, PinAllNoLock());
        }
        catch
        {
            _retention.ExitReadLock();
            throw;
        }
    }

    public void EndOpening() => _retention.ExitReadLock();

    public TrieNodeLogWriteBatch StartWriteBatch() => StartWriteBatch(version: null);

    /// <param name="version">Version of the batch's commit records; null takes this shard's next version.</param>
    private TrieNodeLogWriteBatch StartWriteBatch(ulong? version)
    {
        EnterExclusive();
        try
        {
            Dictionary<ulong, TrieNodeLogWriteBatch.Pending> pending = Interlocked.Exchange(ref _pendingPool, null) ?? [];
            using Lock.Scope _ = _lock.EnterScope();
            return new TrieNodeLogWriteBatch(this, version ?? ++_version, [with(2)], pending);
        }
        catch
        {
            ExitExclusive();
            throw;
        }
    }

    /// <summary>
    /// Takes the batch gate: held by an open log-backed batch, and by <see cref="DrainExclusive"/> so it neither
    /// runs under an open batch nor has a batch open under it.
    /// </summary>
    public void EnterExclusive()
    {
        if (Volatile.Read(ref _poisoned) != 0)
            throw new InvalidOperationException($"Trie node log shard {Name} holds records RocksDB never confirmed; restart the node to recover");
        if (Interlocked.CompareExchange(ref _openBatch, 1, 0) != 0)
            throw new InvalidOperationException($"A trie node log write batch is open on shard {Name}");
    }

    public void ExitExclusive() => Volatile.Write(ref _openBatch, 0);

    /// <summary>Refuses every further batch and drain until a restart; see <see cref="ITrieNodeLog.IWriteBatch.Confirm"/>.</summary>
    public void Poison()
    {
        Volatile.Write(ref _poisoned, 1);
        if (_logger.IsError) _logger.Error($"Trie node log shard {Name} holds records RocksDB never confirmed; it takes no more writes until the node is restarted");
    }

    public void ReturnPending(Dictionary<ulong, TrieNodeLogWriteBatch.Pending> pending)
    {
        pending.Clear();
        Volatile.Write(ref _pendingPool, pending);
    }

    /// <summary>Merges every generation into RocksDB synchronously.</summary>
    public void Drain()
    {
        EnterExclusive();
        try
        {
            DrainExclusive();
        }
        finally
        {
            ExitExclusive();
        }
    }

    public bool HasGenerations
    {
        get
        {
            using (_lock.EnterScope())
            {
                if (_generations.Count > 0) return true;
            }
            return _secondLevel?.HasGenerations == true;
        }
    }

    /// <summary><see cref="Drain"/> for a caller holding the gate through <see cref="EnterExclusive"/>.</summary>
    public void DrainExclusive()
    {
        SealActive();
        FlushSealedGenerations(mergeLag: 0);
        _secondLevel?.Drain();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _cancellation.CancelAsync();
        try { await _flushWorker; }
        catch (OperationCanceledException) { }
        using (_lock.EnterScope())
        {
            foreach (TrieNodeLogGeneration generation in _generations)
            {
                if (!generation.IsFlushed) generation.PreserveOnDispose();
                generation.Dispose();
            }
            _generations.Clear();
            _active = null;
        }
        _cancellation.Dispose();
        _merged.Dispose();
        _retention.Dispose();
    }

    private ArrayPoolList<TrieNodeLogGeneration> PinAllNoLock()
    {
        ArrayPoolList<TrieNodeLogGeneration> pinned = [with(_generations.Count)];
        foreach (TrieNodeLogGeneration generation in _generations)
        {
            if (generation.TryAcquire()) pinned.Add(generation);
        }
        return pinned;
    }

    /// <summary>Pins generations added since <paramref name="alreadyPinned"/> was taken (a roll that raced the RocksDB snapshot).</summary>
    public void PinNewer(ArrayPoolList<TrieNodeLogGeneration> alreadyPinned)
    {
        ulong newest = alreadyPinned.Count == 0 ? 0 : alreadyPinned[^1].Number;
        using Lock.Scope _ = _lock.EnterScope();
        foreach (TrieNodeLogGeneration generation in _generations)
        {
            if (generation.Number > newest && generation.TryAcquire()) alreadyPinned.Add(generation);
        }
    }

    public TrieNodeLogGeneration? Active => _active;

    /// <summary>
    /// Starts a new active generation. The previous one is not sealed here: the open batch may still hold
    /// unpublished records for it, so it is sealed by <see cref="OnBatchCommitted"/>.
    /// </summary>
    public TrieNodeLogGeneration Roll()
    {
        WaitForBacklog();
        using Lock.Scope _ = _lock.EnterScope();
        TrieNodeLogGeneration generation = new(_nextGeneration, System.IO.Path.Combine(_basePath, $"{FilePrefix}{_nextGeneration:D8}{FileExtension}"), _indexCapacity, OnDeleteFailed);
        generation.WriteFileHeader();
        _nextGeneration++;
        _generations.Add(generation);
        _active = generation;
        RefreshGaugesNoLock();
        return generation;
    }

    /// <summary>
    /// Blocks the appending worker while the shard holds more sealed, unmerged generations than the merge lag plus
    /// the configured margin, so a persistence that outruns the merges backs up instead of growing the log unbounded.
    /// </summary>
    private void WaitForBacklog()
    {
        long sw = 0;
        while (true)
        {
            _merged.Reset();
            int backlog = 0;
            using (_lock.EnterScope())
            {
                foreach (TrieNodeLogGeneration generation in _generations)
                {
                    if (generation.IsSealed && !generation.IsFlushed) backlog++;
                }
            }
            if (backlog < _maxBacklog) break;

            if (sw == 0)
            {
                sw = Stopwatch.GetTimestamp();
                if (_logger.IsWarn) _logger.Warn($"Trie node log {Name} has {backlog} unmerged generations (limit {_maxBacklog}); persistence is waiting for a merge");
            }
            _flushSignal.Release(); // a merge that failed is retried rather than leaving persistence stuck
            if (!_merged.Wait(TimeSpan.FromSeconds(10)) && _logger.IsWarn)
                _logger.Warn($"Trie node log {Name} still has {backlog} unmerged generations after {Stopwatch.GetElapsedTime(sw).TotalSeconds:F0} s; persistence is still waiting");
        }

        if (sw != 0)
        {
            Metrics.PbtTrieNodeLogBackpressureTime.Observe(Stopwatch.GetTimestamp() - sw);
            if (_logger.IsInfo) _logger.Info($"Trie node log {Name} merge caught up; persistence waited {Stopwatch.GetElapsedTime(sw).TotalMilliseconds:F0} ms");
        }
    }

    public bool IsFull(TrieNodeLogGeneration generation, int pendingInserts, long pendingBytes) =>
        generation.WriteFrontier + pendingBytes >= _generationBytes || generation.Occupied + pendingInserts >= generation.Capacity / 4 * 3;

    /// <summary>
    /// Called by a write batch after the RocksDB batch that carries its version has been committed: seals every
    /// generation except a still-open active one, so a sealed generation only ever holds records whose version
    /// RocksDB has confirmed, and no generation older than a merged one can remain unsealed.
    /// </summary>
    public void OnBatchCommitted()
    {
        using (_lock.EnterScope())
        {
            foreach (TrieNodeLogGeneration generation in _generations)
            {
                if (generation != _active) generation.IsSealed = true;
            }

            if (_active is not null && IsFull(_active, 0, 0))
            {
                _active.IsSealed = true;
                _active = null;
            }
            RefreshGaugesNoLock();
        }
        Volatile.Write(ref _openBatch, 0);
        _flushSignal.Release();
    }

    private void SealActive()
    {
        using Lock.Scope _ = _lock.EnterScope();
        if (_active is null) return;
        _active.IsSealed = true;
        _active = null;
    }

    private async Task FlushWorker()
    {
        while (true)
        {
            await _flushSignal.WaitAsync(_cancellation.Token);
            try
            {
                FlushSealedGenerations(_mergeLag);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (_logger.IsError) _logger.Error($"Trie node log {Name} merge failed", e);
            }
        }
    }

    /// <summary>
    /// Merges sealed generations oldest-first, each only once <paramref name="mergeLag"/> newer sealed generations
    /// exist, so keys rewritten within that window are merged from the newest generation only.
    /// </summary>
    private void FlushSealedGenerations(int mergeLag)
    {
        using SemaphoreSlimExtensions.Scope _ = _flushLock.EnterScope();
        while (true)
        {
            TrieNodeLogGeneration? generation = null;
            List<TrieNodeLogGeneration> newer = []; // every later generation, the active one included
            int newerSealed = 0;
            using (_lock.EnterScope())
            {
                foreach (TrieNodeLogGeneration candidate in _generations)
                {
                    if (generation is null)
                    {
                        if (candidate.IsSealed && !candidate.IsFlushed) generation = candidate;
                        continue;
                    }

                    newer.Add(candidate);
                    if (candidate.IsSealed) newerSealed++;
                }
            }

            if (generation is null || newerSealed < mergeLag) return;
            if (!generation.TryAcquire()) throw new InvalidOperationException($"Trie node log generation {generation.Number} was released before being merged");
            try
            {
                using SemaphoreSlimExtensions.Scope __ = _mergeLimiter.EnterScope();
                FlushGeneration(generation, newer);
            }
            finally
            {
                generation.Dispose();
                _merged.Set();
            }
        }
    }

    private void FlushGeneration(TrieNodeLogGeneration generation, List<TrieNodeLogGeneration> newer)
    {
        long sw = Stopwatch.GetTimestamp();
        int records = 0;
        long written = 0;
        IReadOnlyKeyValueStore metadata = _db.GetColumnDb(PbtColumns.Metadata);
        // A key with a newer record in a later generation is skipped, but only if that record's batch has reached
        // RocksDB: the index is published before the RocksDB commit, and a crash in between drops the record.
        ulong committedVersion = ReadUInt64(metadata, VersionKey);
        Span<byte> probeBuffer = stackalloc byte[TrieNodeLogRecord.HeaderLength + TrieNodeLogRecord.MaxKeyLength];

        // A second-level copy keeps each record's version, so readers filter it by their snapshot's version as they
        // do here; its commit records carry the confirmed version, which covers every record of a sealed generation.
        using (TrieNodeLogWriteBatch? secondLevelBatch = _secondLevel?.StartWriteBatch(committedVersion))
        using (IColumnsWriteBatch<PbtColumns>? batch = _secondLevel is null ? _db.StartWriteBatch() : null)
        {
            Core.IWriteBatch?[] columnBatches = new Core.IWriteBatch?[ColumnCount];
            Scanner scanner = new(generation.Handle, generation.Frontier);
            try
            {
                while (scanner.MoveNext())
                {
                    TrieNodeLogRecord header = scanner.Header;
                    if (header.IsCommit) continue;
                    ulong hash = TrieNodeLogRecord.Hash(scanner.Key);
                    if (!generation.IsLatest(hash, scanner.Offset)) continue;
                    if (HasCommittedNewerRecord(newer, hash, scanner.Key, probeBuffer, committedVersion)) continue;

                    if (secondLevelBatch is not null)
                    {
                        secondLevelBatch.Append(scanner.Key, scanner.Value, header.Type == TrieNodeLogRecord.Delete, header.Version);
                    }
                    else
                    {
                        int columnIndex = (int)PbtRocksDbPersistence.NodeGroupColumn(PbtNodeGroupKey.Decode(scanner.Key));
                        Core.IWriteBatch column = columnBatches[columnIndex] ??= batch!.GetColumnBatch((PbtColumns)columnIndex);
                        if (header.Type == TrieNodeLogRecord.Delete) column.Set(scanner.Key, null, WriteFlags.DisableWAL);
                        else column.PutSpan(scanner.Key, scanner.Value, WriteFlags.DisableWAL);
                    }
                    written += header.KeyLength + header.ValueLength;
                    records++;
                }
            }
            finally
            {
                scanner.Dispose();
            }

            if (secondLevelBatch is not null)
            {
                // Durable and visible before the marker below lets readers skip this generation.
                secondLevelBatch.MakeDurable();
                secondLevelBatch.Publish();
            }
        }

        // The log file is the WAL of this merge: the data goes in without one, the column family is flushed
        // (throwing, so a failure never reaches the marker), and only then is the marker written and flushed.
        // Marker durable therefore implies data durable; a crash before that replays the file.
        if (_secondLevel is null)
        {
            foreach (PbtColumns column in Columns) _db.GetColumnDb(column).FlushOrThrow();
        }

        using (IColumnsWriteBatch<PbtColumns> batch = _db.StartWriteBatch())
        {
            Span<byte> marker = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(marker, generation.Number);
            batch.GetColumnBatch(PbtColumns.Metadata).PutSpan(FlushedGenerationKey, marker, WriteFlags.DisableWAL);
        }
        _db.GetColumnDb(PbtColumns.Metadata).FlushOrThrow();
        if (written != 0 && _secondLevel is null) Metrics.PbtTrieNodeLogFlushedBytes.AddBy(ColumnLabel, written);
        Metrics.PbtTrieNodeLogFlushedGeneration[Name] = (long)generation.Number;

        _retention.EnterWriteLock();
        try
        {
            using Lock.Scope _ = _lock.EnterScope();
            generation.IsFlushed = true;
            _generations.Remove(generation);
            RefreshGaugesNoLock();
        }
        finally
        {
            _retention.ExitWriteLock();
        }
        generation.Dispose(); // the log's own lease
        Metrics.PbtTrieNodeLogMergeTime.Observe(Stopwatch.GetTimestamp() - sw);

        if (_logger.IsDebug) _logger.Debug($"Merged trie node log {Name} generation {generation.Number}: {records} records, {written / (double)MemorySizes.MiB:F1} MiB of {generation.Frontier / (double)MemorySizes.MiB:F1} MiB in {Stopwatch.GetElapsedTime(sw).TotalMilliseconds:F0} ms");
    }

    private static bool HasCommittedNewerRecord(List<TrieNodeLogGeneration> newer, ulong hash, ReadOnlySpan<byte> key, Span<byte> probeBuffer, ulong committedVersion)
    {
        foreach (TrieNodeLogGeneration generation in newer)
        {
            if (generation.TryLocate(hash, key, probeBuffer, out TrieNodeLogRecord header, out _, out _, out _))
                return header.Version <= committedVersion;
        }
        return false;
    }

    private void RefreshGaugesNoLock()
    {
        long bytes = 0;
        foreach (TrieNodeLogGeneration generation in _generations) bytes += generation.WriteFrontier;
        int active = _active is null ? 0 : 1;
        int sealedCount = _generations.Count - active;

        Metrics.PbtTrieNodeLogGenerationCount.AddBy(TrieNodeLog.ActiveLabel, active - _reportedActive);
        Metrics.PbtTrieNodeLogGenerationCount.AddBy(TrieNodeLog.SealedLabel, sealedCount - _reportedSealed);
        Metrics.AddPbtTrieNodeLogBytes(bytes - _reportedBytes);
        long listCountTotal = Interlocked.Add(ref _listCountTotal, _generations.Count - _reportedListCount);
        _reportedActive = active;
        _reportedSealed = sealedCount;
        _reportedBytes = bytes;
        _reportedListCount = _generations.Count;

        Metrics.PbtTrieNodeLogGenerationCount[TrieNodeLog.MergedPinnedLabel] = TrieNodeLogGeneration.AliveCount - listCountTotal;
        Metrics.PbtTrieNodeLogIndexBytes = TrieNodeLogGeneration.AliveIndexBytes;
    }

    private void Recover()
    {
        IReadOnlyKeyValueStore metadata = _db.GetColumnDb(PbtColumns.Metadata);
        ulong committedVersion = ReadUInt64(metadata, VersionKey);
        ulong flushedGeneration = ReadUInt64(metadata, FlushedGenerationKey);
        ulong committedGeneration = ReadUInt64(metadata, GenerationKey);
        _version = committedVersion;
        _nextGeneration = flushedGeneration + 1;

        List<(ulong Number, string Path)> files = [];
        foreach (string path in Directory.GetFiles(_basePath, $"{FilePrefix}*{FileExtension}"))
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(path);
            if (ulong.TryParse(name.AsSpan(FilePrefix.Length), out ulong number)) files.Add((number, path));
        }
        files.Sort();

        // The database holds nodes only up to the merged marker; the generations it confirmed beyond it live in
        // this directory alone, so a database restored without it must not start with those nodes silently gone.
        for (ulong number = flushedGeneration + 1; number <= committedGeneration; number++)
        {
            if (!files.Exists(file => file.Number == number))
                throw new InvalidDataException($"Trie node log shard {Name}: the database confirms generation {number} but its file is missing from {_basePath}; the trie node log directory must be kept or restored together with the database");
        }

        foreach ((ulong number, string path) in files)
        {
            // A file without a complete header is one whose creation was cut short before anything in it was
            // confirmed.
            if (number <= flushedGeneration || !TrieNodeLogGeneration.HasFileHeader(path))
            {
                File.Delete(path);
                continue;
            }

            TrieNodeLogGeneration generation = RecoverGeneration(number, path, committedVersion);
            generation.IsSealed = true;
            _generations.Add(generation);
            _nextGeneration = Math.Max(_nextGeneration, number + 1);
        }

        Metrics.PbtTrieNodeLogVersion[Name] = (long)committedVersion;
        Metrics.PbtTrieNodeLogFlushedGeneration[Name] = (long)flushedGeneration;
        RefreshGaugesNoLock();
        if (_generations.Count > 0)
        {
            if (_logger.IsInfo) _logger.Info($"Recovered {_generations.Count} trie node log generation(s) of shard {Name} up to version {committedVersion}");
            _flushSignal.Release();
        }
    }

    private TrieNodeLogGeneration RecoverGeneration(ulong number, string path, ulong committedVersion)
    {
        long fileLength = new FileInfo(path).Length;

        // First pass: the frontier is the end of the last commit record the metadata column confirms. The index is
        // sized by the record count rather than the configured ratio, so a file written under another ratio fits.
        long frontier = TrieNodeLogGeneration.FileHeaderLength;
        int records = 0;
        using (SafeFileHandle handle = File.OpenHandle(path))
        using (Scanner scanner = new(handle, fileLength))
        {
            while (scanner.MoveNext() && scanner.Header.Version <= committedVersion)
            {
                if (scanner.Header.IsCommit) frontier = scanner.Offset + scanner.Header.Length;
                else records++;
            }
        }

        TrieNodeLogGeneration generation = new(number, path, TrieNodeLogGeneration.CapacityForRecords(records), OnDeleteFailed);
        generation.Truncate(frontier);

        // Second pass: index the surviving records; a later record of the same key replaces the earlier slot.
        Span<byte> buffer = stackalloc byte[TrieNodeLogRecord.HeaderLength + TrieNodeLogRecord.MaxKeyLength];
        using (Scanner scanner = new(generation.Handle, frontier))
        {
            while (scanner.MoveNext())
            {
                if (scanner.Header.IsCommit) continue;
                ulong hash = TrieNodeLogRecord.Hash(scanner.Key);
                generation.TryLocate(hash, scanner.Key, buffer, out _, out int index, out _, out _);
                generation.Publish(index, hash, scanner.Offset);
            }
        }

        return generation;
    }

    public static ulong ReadUInt64(IReadOnlyKeyValueStore metadata, byte[] key)
    {
        ulong value = 0;
        metadata.TryGet(key, ReadFlags.None, static (bytes, value) => value.Value = bytes.Length == sizeof(ulong) ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : 0,
            new PbtReadResult<ulong>(ref value));
        return value;
    }

    /// <summary>Sequential record reader over <c>[0, end)</c> of a generation file; stops at the first implausible header.</summary>
    private sealed class Scanner(SafeFileHandle handle, long end) : IDisposable
    {
        private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(ScanBufferSize);
        private long _bufferOffset; // file offset of _buffer[0]
        private int _buffered;
        private long _next = TrieNodeLogGeneration.FileHeaderLength; // file offset of the next record
        private int _recordStart;

        public long Offset { get; private set; }
        public TrieNodeLogRecord Header { get; private set; }
        public ReadOnlySpan<byte> Key => _buffer.AsSpan(_recordStart + TrieNodeLogRecord.HeaderLength, Header.KeyLength);
        public ReadOnlySpan<byte> Value => _buffer.AsSpan(_recordStart + TrieNodeLogRecord.HeaderLength + Header.KeyLength, Header.ValueLength);

        public bool MoveNext()
        {
            if (_next + TrieNodeLogRecord.HeaderLength > end) return false;
            if (!Ensure(TrieNodeLogRecord.HeaderLength)) return false;
            TrieNodeLogRecord header = TrieNodeLogRecord.Read(_buffer.AsSpan(_recordStart));
            if (!header.IsPlausible || _next + header.Length > end || !Ensure(header.Length)) return false;
            Offset = _next;
            Header = header;
            _next += header.Length;
            return true;
        }

        /// <summary>Makes <paramref name="length"/> bytes from <see cref="_next"/> available at <see cref="_recordStart"/>.</summary>
        private bool Ensure(int length)
        {
            if (_next >= _bufferOffset && _next + length <= _bufferOffset + _buffered)
            {
                _recordStart = (int)(_next - _bufferOffset);
                return true;
            }

            _bufferOffset = _next;
            _buffered = TrieNodeLogGeneration.ReadAt(handle, _next, _buffer.AsSpan(0, (int)Math.Min(_buffer.Length, end - _next)));
            _recordStart = 0;
            return _buffered >= length;
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer);
    }
}
