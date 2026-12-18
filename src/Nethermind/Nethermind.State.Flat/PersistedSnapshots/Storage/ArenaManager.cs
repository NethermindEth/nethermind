// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Nethermind.Db;
using Nethermind.Logging;

namespace Nethermind.State.Flat.PersistedSnapshots.Storage;

/// <summary>
/// Manages multiple arena files for snapshot storage. Handles allocation,
/// reading, and dead space tracking. Writes go through <see cref="ArenaWriter"/>
/// backed by FileStream; reads use mmap.
/// </summary>
public sealed class ArenaManager : IArenaManager
{
    private const string ArenaFilePrefix = "arena_";
    private const string SmallArenaFilePrefix = "small_arena_";
    private const string DedicatedArenaFilePrefix = "dedicated_";
    private const string ArenaFileExtension = ".bin";

    private readonly string _basePath;
    private readonly long _maxArenaSize;
    private readonly long _dedicatedArenaThreshold;
    private readonly bool _punchHoleOnReclaim;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<int, ArenaFile> _arenas = new();
    // Shared (non-dedicated) arenas with headroom AND not currently held by a writer. A writer
    // reserves a file by removing it from this set; its Complete / Cancel re-adds it if room
    // remains. Same pattern as BlobArenaManager.
    private readonly HashSet<int> _mutableArenas = [];
    // Same pool, but for sub-CompactSize (Small) arenas. Keeping the two tiers in disjoint files
    // segregates the cold, write-heavy small snapshots from the hot, long-lived large ones.
    private readonly HashSet<int> _mutableSmallArenas = [];
    private readonly Lock _lock = new();
    private readonly PageResidencyTracker _pageTracker;
    private readonly PageResidencyAdvisor? _pageAdvisor;
    private int _nextArenaId;
    private bool _disposed;
    // 1 while fallocate(PUNCH_HOLE) is usable on the arena filesystem; latched to 0 the
    // first time the kernel reports it permanently unsupported.
    private int _punchHoleSupported = 1;

    internal long EvictionsQueued => _pageAdvisor?.Queued ?? 0;
    internal long EvictionsInlineFallback => _pageAdvisor?.InlineFallback ?? 0;
    internal long EvictionsSkippedRetouched => _pageAdvisor?.SkippedRetouched ?? 0;
    internal long EvictionsDispatched => _pageAdvisor?.Dispatched ?? 0;
    internal long PagesRefreshed => _pageAdvisor?.Refreshed ?? 0;

    public PageResidencyTracker PageTracker => _pageTracker;

    internal bool ContainsLocation(in SnapshotLocation location)
    {
        using Lock.Scope scope = _lock.EnterScope();
        return location.ArenaId >= 0 && location.Offset >= 0 && location.Size > 0
            && _arenas.TryGetValue(location.ArenaId, out ArenaFile? file)
            && location.Offset <= file.MappedSize && location.Size <= file.MappedSize - location.Offset;
    }

    internal void PreserveFilesOnFailure()
    {
        using Lock.Scope scope = _lock.EnterScope();
        foreach (KeyValuePair<int, ArenaFile> entry in _arenas) entry.Value.PersistOnShutdown();
    }

    public ArenaManager(string basePath, IFlatDbConfig config, ILogManager logManager)
    {
        _basePath = basePath;
        _maxArenaSize = config.ArenaFileSizeBytes;
        _dedicatedArenaThreshold = config.PersistedSnapshotDedicatedArenaThresholdBytes;
        _punchHoleOnReclaim = config.PersistedSnapshotPunchHoleOnReclaim;
        _logger = logManager.GetClassLogger<ArenaManager>();
        Directory.CreateDirectory(basePath);
        _pageTracker = PageResidencyTracker.FromByteBudget(config.PersistedSnapshotArenaPageCacheBytes);
        Metrics.PageTrackerMetadataBytes = _pageTracker.MetadataBytes;

        if (_pageTracker.MaxCapacity > 0)
        {
            // Eviction queue sized at ~1% of the tracker's slot capacity, floored at 128 cache lines
            // (1024 8-byte entries) and rounded up to the next power of two.
            const int minRingEntries = 128 * (CacheLineBytes / sizeof(long));
            int ringCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(minRingEntries, _pageTracker.MaxCapacity / 100));
            _pageAdvisor = new PageResidencyAdvisor(this, ringCapacity);
        }
    }

    private const int CacheLineBytes = 64;

    /// <summary>
    /// Initialize from existing arena files and catalog entries.
    /// Computes allocation frontiers and dead bytes per arena, and returns the ids of
    /// arenas referenced by the catalog for which no on-disk file exists.
    /// </summary>
    public IReadOnlySet<int> Initialize(IReadOnlyList<CatalogEntry> entries)
    {
        using Lock.Scope scope = _lock.EnterScope();
        // Open existing arena files. Defer the per-file metric push until after frontier
        // computation so the initial ArenaAllocatedBytes delta reflects the
        // catalog-derived high-water mark, not 0.
        foreach (string file in Directory.GetFiles(_basePath, $"*{ArenaFileExtension}"))
        {
            string fileName = Path.GetFileName(file);
            // Order matters: "small_arena_" does not start with "arena_", but check the longer/more
            // specific prefixes first to keep the classification unambiguous.
            string? prefix =
                fileName.StartsWith(DedicatedArenaFilePrefix, StringComparison.Ordinal) ? DedicatedArenaFilePrefix
                : fileName.StartsWith(SmallArenaFilePrefix, StringComparison.Ordinal) ? SmallArenaFilePrefix
                : fileName.StartsWith(ArenaFilePrefix, StringComparison.Ordinal) ? ArenaFilePrefix
                : null;
            if (prefix is null) continue;

            int arenaId = ParseArenaId(file, prefix);
            if (arenaId < 0) continue;

            long fileLength = new FileInfo(file).Length;
            long mappedSize = fileLength > 0 ? fileLength : _maxArenaSize;

            ArenaFile arena = new(arenaId, file, mappedSize, small: prefix == SmallArenaFilePrefix);
            _arenas[arenaId] = arena;
            _nextArenaId = Math.Max(_nextArenaId, arenaId + 1);
        }

        // Compute frontiers (max end-offset of any slice referencing the arena) and live
        // sizes from the catalog. Entries pointing at arena ids we didn't load on disk are
        // dropped — the catalog is the slower-moving authority but the on-disk file set is
        // what we can actually serve. The drop signals catalog/disk drift, so warn once per
        // missing arena id (not per entry).
        Dictionary<int, long> liveSizes = [];
        HashSet<int> missingArenas = [];
        foreach (CatalogEntry entry in entries)
        {
            int aid = entry.Location.ArenaId;
            // The catalog is not rewritten by this recovery path, so reserve every id with a
            // representable successor; reusing one would make stale entries appear serviceable.
            if (aid >= _nextArenaId && aid < int.MaxValue)
                _nextArenaId = aid + 1;
            if (!_arenas.TryGetValue(aid, out ArenaFile? arena))
            {
                if (missingArenas.Add(aid) && _logger.IsWarn)
                    _logger.Warn($"Persisted-snapshot catalog references arena {aid} with no on-disk file; dropping its entries.");
                continue;
            }
            long end = entry.Location.Offset + entry.Location.Size;
            if (end > arena.Frontier) arena.Frontier = end;

            liveSizes.TryGetValue(aid, out long live);
            liveSizes[aid] = live + entry.Location.Size;
        }

        // Now that frontiers reflect the catalog's high-water mark, push the per-file count + bytes
        // gauges in one go (seeds ReportedFrontier).
        foreach (KeyValuePair<int, ArenaFile> kv in _arenas)
        {
            liveSizes.TryGetValue(kv.Key, out long live);
            kv.Value.DeadBytes = kv.Value.Frontier - live;
            kv.Value.ReportAdded();
        }

        return missingArenas;
    }

    /// <summary>
    /// Create an <see cref="ArenaWriter"/> for buffered writes. The arena is marked as
    /// reserved until the writer's <see cref="ArenaWriter.Complete"/> or
    /// <see cref="ArenaWriter.Dispose"/> fires. The writer owns the file ref for the
    /// duration of the write and signals back via <see cref="OnWriteCompleted"/> /
    /// <see cref="OnWriteCancelledShared"/> / <see cref="OnWriteCancelledDedicated"/>.
    /// </summary>
    public ArenaWriter CreateWriter(long estimatedSize, bool small = false)
    {
        bool dedicated = estimatedSize >= _dedicatedArenaThreshold;
        ArenaFile file;
        long offset;
        using (_lock.EnterScope())
        {
            file = dedicated
                ? CreateArenaFile(estimatedSize, dedicated: true, small: small)
                : GetOrCreateArena(estimatedSize, small);
            offset = file.Frontier;
            // Reserve: remove from the mutable pool so no concurrent CreateWriter picks the same
            // file. OnWriteCompleted / OnWriteCancelledShared re-adds the id if room remains.
            // Dedicated files never enter the mutable pool. Route off file.Small (not the small
            // arg) so the remove always targets the same pool the file was scanned from.
            if (!dedicated)
            {
                PoolFor(file).Remove(file.Id);
                file.WriterActive = true;
            }
        }

        // The file is reserved for this writer, so opening its stream and allocating the write
        // buffer need not hold up the other writers on the manager lock.
        FileStream stream = file.CreateWriteStream(offset);
        return new ArenaWriter(this, file, dedicated, offset, stream, estimatedSize);
    }

    // The mutable pool a shared arena belongs to, chosen by its tier.
    private HashSet<int> PoolFor(ArenaFile file) => file.Small ? _mutableSmallArenas : _mutableArenas;

    /// <summary>
    /// Bookkeeping after <see cref="ArenaWriter.Complete"/>. Publishes the post-write
    /// <see cref="ArenaFile.Frontier"/> (<paramref name="newFrontier"/>) under the manager lock — folding
    /// the write in here rather than doing it off-lock in the writer serializes it against
    /// <see cref="MarkDead(ArenaFile, long)"/>'s <c>DeadBytes</c>-vs-<c>Frontier</c> survival read, which
    /// runs under the same lock. The writer has already done any dedicated <see cref="ArenaFile.Truncate"/>.
    /// <paramref name="hasHeadroom"/> is true for shared writes whose post-frontier still leaves room for
    /// further packing.
    /// </summary>
    internal void OnWriteCompleted(ArenaFile file, long newFrontier, bool hasHeadroom)
    {
        using Lock.Scope scope = _lock.EnterScope();
        file.WriterActive = false;
        file.Frontier = newFrontier;
        if (hasHeadroom) PoolFor(file).Add(file.Id);
        // Ratchet ArenaAllocatedBytes up to file.Frontier (post-write high-water): push the
        // delta since the last report and bring file.ReportedFrontier in sync.
        long delta = file.Frontier - file.ReportedFrontier;
        if (delta != 0)
        {
            file.ReportedFrontier = file.Frontier;
            Interlocked.Add(ref Metrics._arenaAllocatedBytes, delta);
        }
    }

    /// <summary>
    /// Bookkeeping after a cancelled write on a shared (non-dedicated) arena: return the id
    /// to the mutable pool (the writer didn't advance the frontier, so by construction it
    /// still has the same headroom it had when picked).
    /// </summary>
    internal void OnWriteCancelledShared(ArenaFile file)
    {
        using Lock.Scope scope = _lock.EnterScope();
        file.WriterActive = false;
        if (!_disposed && file.Frontier > 0 && file.DeadBytes >= file.Frontier)
        {
            RemoveFullyDeadArena(file);
            return;
        }
        PoolFor(file).Add(file.Id);
    }

    /// <summary>
    /// Bookkeeping after a cancelled write on a dedicated arena. The writer has already
    /// dropped the file's manager-ref (triggering <see cref="ArenaFile.CleanUp"/> →
    /// close + delete on disk); the manager just clears its dict / state and updates
    /// the byte metric. <paramref name="file"/> is readable post-dispose (Id /
    /// ReportedFrontier are plain fields).
    /// </summary>
    internal void OnWriteCancelledDedicated(ArenaFile file)
    {
        using Lock.Scope scope = _lock.EnterScope();
        _arenas.TryRemove(file.Id, out _);
        file.ReportRemoved();
    }

    /// <summary>
    /// Open an existing snapshot location as an <see cref="ArenaReservation"/> for zero-copy reads.
    /// Lookup is lock-free against the <see cref="ConcurrentDictionary{TKey,TValue}"/>; the race
    /// with a concurrent <see cref="MarkDead(ArenaFile, long)"/> tearing the file down is resolved
    /// by <see cref="ArenaFile.TryAcquireLease"/> inside the reservation's ctor — if the file has
    /// already started its CleanUp, the ctor surfaces an <see cref="InvalidOperationException"/>.
    /// </summary>
    public ArenaReservation Open(in SnapshotLocation location)
    {
        if (!_arenas.TryGetValue(location.ArenaId, out ArenaFile? arenaFile))
            throw new InvalidOperationException($"Arena {location.ArenaId} is not registered with this manager.");
        if (_logger.IsDebug) _logger.Debug($"Reserved arena {location.ArenaId} [{location.Offset}, {location.Offset + location.Size}) ({location.Size} bytes)");
        return new ArenaReservation(this, arenaFile, location.ArenaId, location.Offset, location.Size);
    }

    /// <summary>
    /// Mark <paramref name="deadSize"/> bytes of <paramref name="file"/> as dead and, if the
    /// file's dead-byte total has caught up with its frontier, drop the manager's dict ref so
    /// the file self-cleans once its last reservation releases its lease. The caller (typically
    /// <see cref="ArenaReservation.CleanUp"/>) already holds the file ref and handles file-side
    /// ops (<c>madvise</c> / <c>posix_fadvise</c>) and tracker-forget itself — this method's
    /// sole job is the atomic set/dict/metric mutation that needs the manager lock.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the file survives in the manager; <c>false</c> if this call removed it
    /// (all bytes dead) or the manager is disposed.
    /// </returns>
    public bool MarkDead(ArenaFile file, long deadSize)
    {
        using Lock.Scope scope = _lock.EnterScope();
        // After Dispose, on-disk files must be preserved for the next session — skip
        // dead-byte accounting and file deletion entirely. Reporting "not surviving"
        // also makes ArenaReservation.CleanUp skip the hole punch, so a file the next
        // session rehydrates is never zeroed.
        if (_disposed) return false;
        // Sole caller is ArenaReservation.CleanUp, so one call == one reservation released.
        if (_logger.IsDebug) _logger.Debug($"Released arena reservation on arena {file.Id} ({deadSize} bytes)");
        file.DeadBytes += deadSize;
        if (file.DeadBytes < file.Frontier || file.WriterActive) return true;
        RemoveFullyDeadArena(file);
        return false;
    }

    private void RemoveFullyDeadArena(ArenaFile file)
    {
        PoolFor(file).Remove(file.Id);
        if (_arenas.TryRemove(file.Id, out _))
        {
            if (_logger.IsDebug) _logger.Debug($"Released arena file {file.Id} (all {file.Frontier} bytes dead)");
            file.ReportRemoved();
            file.Dispose();
        }
    }

    /// <inheritdoc/>
    public bool TryPunchHole(ArenaFile file, long offset, long size)
    {
        if (!_punchHoleOnReclaim || Volatile.Read(ref _punchHoleSupported) == 0) return false;
        PosixReclaim.PunchHoleOutcome outcome = file.PunchHole(offset, size);
        if (outcome == PosixReclaim.PunchHoleOutcome.Unsupported)
        {
            // First permanent "unsupported" from the kernel — stop trying on every later cleanup.
            Volatile.Write(ref _punchHoleSupported, 0);
        }
        return outcome == PosixReclaim.PunchHoleOutcome.Done;
    }

    /// <summary>
    /// Whether the adaptive punch-hole support flag is still set — i.e. no
    /// filesystem-unsupported error has been seen. Independent of the operator config flag.
    /// </summary>
    internal bool PunchHoleSupported => Volatile.Read(ref _punchHoleSupported) == 1;

    // Drop tracker entries for every fully-covered OS page in [byteOffset, byteOffset+byteSize).
    // Mirrors ArenaFile.AdviseDontNeed's page-rounding (offset rounded up, end rounded down).
    // Runs outside the manager lock — the tracker is independent of arena lifecycle.
    public void ForgetTrackerRange(int arenaId, long byteOffset, long byteSize)
    {
        if (_pageTracker.MaxCapacity == 0 || byteSize <= 0) return;
        int pageSize = Environment.SystemPageSize;
        long startPage = (byteOffset + pageSize - 1) / pageSize;
        long endPageExclusive = (byteOffset + byteSize) / pageSize;
        long pageCount = endPageExclusive - startPage;
        if (pageCount <= 0) return;
        // The tracker keys pages by uint, capping a single arena at uint.MaxValue pages (~16 TiB at a
        // 4 KiB page). ArenaFileSizeBytes is far below that, so the (uint)p narrowing below is safe.
        Debug.Assert(endPageExclusive <= uint.MaxValue, "Arena page index exceeded the uint page-key range (~16 TiB per arena).");
        long forgotten = 0;
        for (long p = startPage; p < endPageExclusive; p++)
            if (_pageTracker.Forget(arenaId, (uint)p)) forgotten++;
        // The kernel just dropped the resident pages in this range (whole-range MADV_DONTNEED at the call
        // sites) — refresh proportionally so its LRU doesn't bleed into our working set. Scale to the pages
        // we actually un-tracked, not the full range (which may be largely cold), so this matches the
        // single-page dispatch path's 1:2 drop-to-warm ratio rather than over-warming on big sparse ranges.
        if (forgotten > 0)
            _pageAdvisor?.TouchWarmPages((int)Math.Min(int.MaxValue, forgotten * 2));
    }

    public void QueueEviction(int arenaId, uint pageIdx) => _pageAdvisor?.Queue(arenaId, pageIdx);

    private ArenaFile GetOrCreateArena(long requiredSize, bool small)
    {
        // Scan the matching mutable pool (none currently held by a writer). Files that can't fit
        // are pruned (they become permanently read-only from the manager's POV).
        HashSet<int> pool = small ? _mutableSmallArenas : _mutableArenas;
        List<int>? toRemove = null;
        ArenaFile? result = null;
        foreach (int id in pool)
        {
            ArenaFile candidate = _arenas[id];
            if (candidate.Frontier + requiredSize <= candidate.MappedSize)
            {
                result = candidate;
                break;
            }

            (toRemove ??= []).Add(id);
        }

        if (toRemove is not null)
        {
            foreach (int id in toRemove)
                pool.Remove(id);
        }

        return result ?? CreateArenaFile(small: small);
    }

    private ArenaFile CreateArenaFile(long mappedSize = 0, bool dedicated = false, bool small = false)
    {
        if (mappedSize == 0) mappedSize = _maxArenaSize;
        int id = _nextArenaId++;
        string prefix = dedicated ? DedicatedArenaFilePrefix : small ? SmallArenaFilePrefix : ArenaFilePrefix;
        string path = Path.Combine(_basePath, $"{prefix}{id:D4}{ArenaFileExtension}");
        ArenaFile arena = new(id, path, mappedSize, small);
        _arenas[id] = arena;
        if (_logger.IsDebug) _logger.Debug($"Created arena file {path} (mapped {mappedSize} bytes{(dedicated ? ", dedicated" : "")}{(small ? ", small" : "")})");
        // Fresh shared file isn't added to _mutableArenas — the writer that just took it
        // is its "owner". The writer's Complete / Cancel adds it (if room remains).
        arena.ReportAdded();
        return arena;
    }

    private static int ParseArenaId(string filePath, string prefix)
    {
        string fileName = Path.GetFileNameWithoutExtension(filePath);
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal)) return -1;
        return int.TryParse(fileName.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? id : -1;
    }

    public void Dispose()
    {
        // Idempotent — owners higher up may also Dispose us through their own teardown.
        using (_lock.EnterScope())
        {
            if (_disposed) return;
            _disposed = true;
        }

        // Stop the residency-metric timer + drain task and flush leftover evictions before the arenas
        // below are torn down (the drain dispatches against them).
        _pageAdvisor?.Dispose();

        using (_lock.EnterScope())
        {
            foreach (KeyValuePair<int, ArenaFile> kv in _arenas)
            {
                kv.Value.ReportRemoved();
                kv.Value.Dispose();
            }
            _arenas.Clear();
        }
        _pageTracker.Dispose();
        // Zero the gauges so teardown doesn't leave stale values (matters in tests that build
        // multiple managers).
        Metrics.PageTrackerResidentBytes = 0L;
        Metrics.PageTrackerMetadataBytes = 0L;
    }

    /// <summary>
    /// Advises the kernel about arena page residency. Producers call <see cref="Queue"/> to enqueue
    /// <c>(arenaId, pageIdx)</c> evictions onto a bounded MPSC ring; a background worker drains it and runs
    /// the <c>madvise(MADV_DONTNEED)</c> syscall off the producer
    /// thread, re-checking residency and warming siblings (<see cref="TouchWarmPages"/>) so the kernel LRU
    /// doesn't bleed into our working set. Also owns the 1s timer that publishes the resident-bytes gauge.
    /// </summary>
    private sealed class PageResidencyAdvisor : IDisposable
    {
        private readonly ArenaManager _manager;
        private readonly MpmcRingBuffer<long> _ring;
        private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
        private readonly CancellationTokenSource _drainCts = new();
        private readonly Task _drainTask;
        private readonly Timer _metricsTimer;
        private volatile bool _disposed;
        // 0 = drain may sleep, 1 = at least one item is queued. Producers flip 0→1 and Release; the
        // drain resets it to 0 before draining and re-checks after to close the lost-wakeup race.
        private int _signal;
        // Lightweight observability — also used by tests. Never decremented.
        private long _queued;
        private long _inlineFallback;
        private long _skippedRetouched;
        private long _dispatched;
        private long _refreshed;

        public PageResidencyAdvisor(ArenaManager manager, int ringCapacity)
        {
            _manager = manager;
            _ring = new MpmcRingBuffer<long>(ringCapacity);
            _drainTask = Task.Run(() => DrainAsync(_drainCts.Token));
            // Publish the resident-bytes gauge and the pages-refreshed counter once a second rather than
            // writing them inline on every touch — keeps the hot/warm paths lighter; the values lag by at
            // most ~1s. Seed resident bytes to 0 so it appears immediately.
            Metrics.PageTrackerResidentBytes = 0L;
            _metricsTimer = new Timer(PublishTrackerMetrics, null,
                dueTime: TimeSpan.FromSeconds(1), period: TimeSpan.FromSeconds(1));
        }

        // Refresh up to <paramref name="targetTouches"/> resident pages' kernel-side LRU position so
        // MADV_DONTNEED on a sibling doesn't pull them out of the page cache under memory pressure. Called
        // from the single-page dispatch path (drain + ring-full inline fallback) and from the bulk
        // ForgetTrackerRange path, scaled to the number of pages just dropped. Exits early if the tracker
        // has nothing to pick.
        public void TouchWarmPages(int targetTouches)
        {
            for (int i = 0; i < targetTouches; i++)
            {
                if (!_manager._pageTracker.TryPickResidentPage(out int warmArenaId, out uint warmPageIdx)) return;
                if (!_manager._arenas.TryGetValue(warmArenaId, out ArenaFile? warmArena)) continue;
                long warmOffset = (long)warmPageIdx * Environment.SystemPageSize;
                if (warmOffset >= warmArena.MappedSize) continue;
                // Userspace load on a torn-down mapping would SIGSEGV (madvise tolerates a bad pointer; a
                // raw load does not) — pin the file for the duration of the read.
                if (!warmArena.TryAcquireLease()) continue;
                try
                {
                    warmArena.TouchByte(warmOffset);
                    Interlocked.Increment(ref _refreshed);
                }
                finally { warmArena.Dispose(); }
            }
        }

        // Publishes the page-tracker gauges off the hot/warm paths: the resident-bytes gauge and the
        // cumulative pages-refreshed counter (mirrored from the per-advisor _refreshed). Lags by ≤ 1s.
        private void PublishTrackerMetrics(object? _)
        {
            if (_disposed) return;
            Metrics.PageTrackerResidentBytes = _manager._pageTracker.ResidentBytes;
            Metrics.PageTrackerPagesRefreshed = Refreshed;
        }

        public long Queued => Volatile.Read(ref _queued);
        public long InlineFallback => Volatile.Read(ref _inlineFallback);
        public long SkippedRetouched => Volatile.Read(ref _skippedRetouched);
        public long Dispatched => Volatile.Read(ref _dispatched);
        public long Refreshed => Volatile.Read(ref _refreshed);

        public void Queue(int arenaId, uint pageIdx)
        {
            long packed = ((long)(uint)arenaId << 32) | pageIdx;
            if (_ring.TryEnqueue(packed))
            {
                Interlocked.Increment(ref _queued);
                // Wake the drain only on the empty→non-empty edge.
                if (Interlocked.Exchange(ref _signal, 1) == 0)
                    _wake.Release();
                return;
            }

            // Ring full — fall back to inline dispatch so the eviction is not lost. Bursts large
            // enough to fill 10% of the residency cap should be rare; if seen in practice, raise
            // the ring fraction or the per-arena budget.
            Interlocked.Increment(ref _inlineFallback);
            Interlocked.Increment(ref Metrics._pageTrackerEvictionsInlineFallback);
            DispatchInline(arenaId, pageIdx);
        }

        private async Task DrainAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // Reset the signal *before* draining; if a producer enqueues mid-drain it will
                    // flip the flag back to 1 and the post-drain check picks it up.
                    Volatile.Write(ref _signal, 0);
                    while (_ring.TryDequeue(out long packed))
                        DispatchOne(packed);

                    if (Volatile.Read(ref _signal) != 0) continue;
                    await _wake.WaitAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown — drain leftovers happens in Dispose.
            }
        }

        private void DispatchOne(long packed)
        {
            int arenaId = (int)(packed >> 32);
            uint pageIdx = (uint)packed;
            // Re-check residency: if the page returned to the working set between enqueue and
            // drain, skip the syscall — punishing it would just force a re-fault on the next read.
            if (_manager._pageTracker.ContainsPage(arenaId, pageIdx))
            {
                Interlocked.Increment(ref _skippedRetouched);
                return;
            }
            Interlocked.Increment(ref _dispatched);
            Interlocked.Increment(ref Metrics._pageTrackerEvictionsDispatched);
            DispatchInline(arenaId, pageIdx);
        }

        private void DispatchInline(int arenaId, uint pageIdx)
        {
            if (!_manager._arenas.TryGetValue(arenaId, out ArenaFile? arena)) return;
            int pageSize = Environment.SystemPageSize;
            long offset = (long)pageIdx * pageSize;
            arena.AdviseDontNeed(offset, pageSize);

            // 1:2 drop-to-warm ratio (one dropped page → two refreshed pages).
            TouchWarmPages(2);
        }

        public void Dispose()
        {
            // Stop the residency-metric timer first; the flag makes any in-flight tick a no-op.
            _disposed = true;
            _metricsTimer.Dispose();

            // Stop the drain task next so it doesn't race with the manager's arena disposal.
            _drainCts.Cancel();
            try { _wake.Release(); } catch (ObjectDisposedException) { /* concurrent dispose */ }
            try { _drainTask.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { /* expected on shutdown */ }

            // Drain any leftovers synchronously; the syscalls are cheap enough that we'd rather
            // pay the cost than leave kernel pages cached for a process about to exit.
            while (_ring.TryDequeue(out long packed))
                DispatchOne(packed);

            // Timer is stopped, so publish the final cumulative refresh count it would have on its next tick.
            Metrics.PageTrackerPagesRefreshed = Refreshed;

            _wake.Dispose();
            _drainCts.Dispose();
        }
    }
}
