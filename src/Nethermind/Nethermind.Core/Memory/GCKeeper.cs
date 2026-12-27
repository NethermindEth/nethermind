// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Logging;

namespace Nethermind.Core.Memory;

using Nethermind.Core.Extensions;

public class GCKeeper : IDisposable
{
    private const int DecommitIdleDelayMs = 3_000;
    private const int MinMsBetweenCollections = 3_000;
    private long _payloadsSinceDecommit;
    private readonly Lock _lock = new();
    private readonly IGCStrategy _gcStrategy;
    private readonly IGcRegionRuntime _runtime;
    private readonly Action<IThreadPoolWorkItem> _queue;
    private readonly Func<int, CancellationToken, Task<bool>> _delay;
    private readonly Func<long> _tickCount;
    private NoGCRegion? _region;
    private readonly int _postBlockDelayMs;
    private readonly ILogger _logger;
    // The runtime splits totalSize as soh = total - loh; when lohSize is omitted it budgets the
    // full totalSize for LOH as well, committing that much LOH inside the per-call EE suspension.
    private static readonly long _lohSize = 64.MB;
    private static readonly long _defaultSize = 512.MB + _lohSize;
    private Task _gcScheduleTask = Task.CompletedTask;
    private CancellationTokenSource? _pendingGcCts;
    private bool _disposed;
    private int _pendingEntries;
    private TaskCompletionSource? _entriesDrained;
    // Held across a payload's region entry, and across the re-commit's entry and end, so the two never overlap.
    private readonly Lock _runtimeLock = new();

    public GCKeeper(IGCStrategy gcStrategy, ILogManager logManager)
        : this(gcStrategy, logManager, GcRegionRuntime.Instance) { }

    internal GCKeeper(IGCStrategy gcStrategy, ILogManager logManager, IGcRegionRuntime runtime,
        Action<IThreadPoolWorkItem>? queue = null, Func<int, CancellationToken, Task<bool>>? delay = null, Func<long>? tickCount = null)
    {
        _gcStrategy = gcStrategy;
        _postBlockDelayMs = gcStrategy.PostBlockDelayMs;
        _logger = logManager.GetClassLogger<GCKeeper>();
        _runtime = runtime;
        _delay = delay ?? TaskExtensions.DelaySafe;
        _tickCount = tickCount ?? (static () => Environment.TickCount64);
        // One outstanding entry bounds pool usage without a dedicated thread for each keeper.
        _queue = queue ?? (static item => ThreadPool.UnsafeQueueUserWorkItem(item, preferLocal: false));
    }

    public void Dispose()
    {
        NoGCRegion? region;
        lock (_lock)
        {
            _disposed = true;
            _pendingGcCts?.Cancel();
            region = _region;
        }
        region?.ForceRelease();
    }

    /// <summary>Stops the keeper and waits for queued region entry and collection to finish.</summary>
    internal async Task StopAsync()
    {
        Dispose();
        Task entries;
        Task collection;
        lock (_lock)
        {
            entries = _pendingEntries == 0 && _region is null ? Task.CompletedTask
                : (_entriesDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            collection = _gcScheduleTask;
        }
        await Task.WhenAll(entries, collection).ConfigureAwait(false);
    }

    private void CompleteEntry()
    {
        lock (_lock)
        {
            if (--_pendingEntries == 0 && _region is null) _entriesDrained?.TrySetResult();
        }
    }

    /// <summary>Cancels the delayed collection if it has not yet been claimed for execution.</summary>
    public void CancelPendingGC()
    {
        lock (_lock)
        {
            _pendingGcCts?.Cancel();
        }
    }

    /// <summary>Queues no-GC-region entry without waiting for the runtime; disposing the lease ends its protection.</summary>
    public IDisposable TryStartNoGCRegion()
    {
        bool eligible = _gcStrategy.CanStartNoGCRegion();
        NoGCRegion region = new(this, GCScheduler.MarkGCPaused(), eligible);
        lock (_lock)
        {
            if (_disposed) return region;
            if (!eligible)
            {
                if (_logger.IsDebug) _logger.Debug("No-GC region entry disallowed by strategy.");
                return region;
            }
            Interlocked.Increment(ref _payloadsSinceDecommit);
            if (_region is not null)
            {
                // A payload that starts while the previous one is still inside its region shares that region rather
                // than running unprotected: it then ends when the last payload leaves, not when the first returns.
                // The newcomer keeps a lease of its own so its scheduler pause and its collection stay its own.
                if (_region.TryAddLease()) return new SharedRegionLease(_region, region);
                if (_logger.IsDebug) _logger.Debug("No-GC region entry skipped: previous entry or region is still active.");
                return region;
            }
            _region = region;
            _pendingEntries++;
        }

        try
        {
            _queue(region);
        }
        catch
        {
            region.Dispose();
            CompleteEntry();
            throw;
        }
        return region;
    }

    private void ReleaseRegion(NoGCRegion region)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_region, region)) _region = null;
            if (_pendingEntries == 0 && _region is null) _entriesDrained?.TrySetResult();
        }
    }

    private sealed class NoGCRegion(GCKeeper keeper, bool pausedGCScheduler, bool scheduleGC) : IDisposable, IThreadPoolWorkItem
    {
        private readonly Lock _stateLock = new();
        private bool _released;
        private bool _starting;
        private const int MaxLeases = 2;
        private bool _active;
        private int _leases = 1;
        private bool _ownerReleased;

        /// <summary>Takes a lease for a payload that starts while the payload that admitted this region is inside it.</summary>
        /// <remarks>
        /// Refused once that payload has let go, which bounds the chain at two: the budget is entered once and sized
        /// for one payload, so a chain that kept renewing itself would spread it over arbitrarily many blocks until
        /// the runtime ended the region itself mid-block, and would hold the keeper's slot so no region could ever be
        /// admitted again. A third overlapping payload takes the skipped path instead, as it did before leases.
        /// </remarks>
        /// <returns><c>false</c> when the region is on its way out, or its admitting payload has already released.</returns>
        public bool TryAddLease()
        {
            lock (_stateLock)
            {
                // Counted, not just gated on the owner: the owner's release is deferred past the answer, so it can
                // still be outstanding when a third payload arrives, and the budget is entered once for one payload.
                if (_released || _ownerReleased || _leases >= MaxLeases) return false;
                _leases++;
                return true;
            }
        }

        public void Execute()
        {
            try
            {
                ExecuteEntry();
            }
            finally
            {
                keeper.CompleteEntry();
            }
        }

        private void ExecuteEntry()
        {
            lock (_stateLock)
            {
                if (_released) return;
                _starting = true;
            }

            bool started = false;
            try
            {
                // Waits for a re-commit after decommit to end its region (see RecommitAfterDecommit).
                lock (keeper._runtimeLock)
                {
                    started = keeper._runtime.TryStart(_defaultSize, _lohSize);
                }
                if (!started && keeper._logger.IsDebug) keeper._logger.Debug("Runtime declined no-GC region entry.");
            }
            catch (Exception e) when (e is ArgumentOutOfRangeException or InvalidOperationException)
            {
                if (keeper._logger.IsDebug) keeper._logger.Debug($"No-GC region entry failed: {e.Message}");
            }
            catch (Exception e)
            {
                if (keeper._logger.IsError) keeper._logger.Error("No-GC region entry failed.", e);
            }

            lock (_stateLock)
            {
                _starting = false;
                if (started && !_released)
                {
                    _active = true;
                    return;
                }
            }

            if (started) EndRegion();
            else keeper.ReleaseRegion(this);
        }

        /// <summary>Released by the payload that admitted the region, after which it takes no new leases.</summary>
        public void Dispose() => Release(owner: true);

        /// <summary>Ends the region whatever is still leased, for the keeper's own shutdown.</summary>
        public void ForceRelease() => Release(force: true);

        public void Release(bool owner = false, bool force = false)
        {
            bool end;
            bool release;
            lock (_stateLock)
            {
                if (_released) return;
                if (owner) _ownerReleased = true;
                if (force) _leases = 0; else _leases--;
                // Still covering another payload: the region is not this lease's to end.
                if (_leases > 0) return;
                _released = true;
                end = _active;
                _active = false;
                release = !_starting;
            }

            if (pausedGCScheduler) GCScheduler.MarkGCResumed();
            if (end) EndRegion();
            else if (release) keeper.ReleaseRegion(this);
            if (scheduleGC) keeper.ScheduleGC();
        }

        private void EndRegion()
        {
            try
            {
                if (keeper._runtime.IsActive)
                {
                    keeper._runtime.End();
                }
            }
            catch (InvalidOperationException e)
            {
                if (keeper._logger.IsDebug) keeper._logger.Debug($"No-GC region already ended: {e.Message}");
            }
            catch (Exception e)
            {
                if (keeper._logger.IsError) keeper._logger.Error("No-GC region cleanup failed.", e);
            }
            finally
            {
                keeper.ReleaseRegion(this);
            }
        }
    }

    /// <summary>One overlapping payload's hold on a region another payload admitted.</summary>
    /// <param name="shared">The region covering this payload, released when the last payload in it is done.</param>
    /// <param name="own">This payload's own region, never admitted, carrying its scheduler pause and its collection.</param>
    private sealed class SharedRegionLease(NoGCRegion shared, NoGCRegion own) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            shared.Release();
            own.Dispose();
        }
    }

    private long? _lastGcTimeMs;
    private bool _decommitOverdue;

    private int RemainingThrottleMs(long now) =>
        _lastGcTimeMs is long last ? (int)Math.Max(0, MinMsBetweenCollections + 1 - (now - last)) : 0;

    private bool TryClaimCollection(CancellationTokenSource pendingGcCts, bool throttle, bool keepCancellable, bool bypassThrottle = false)
    {
        lock (_lock)
        {
            if (pendingGcCts.IsCancellationRequested || _runtime.IsActive) return false;
            if (throttle)
            {
                long timeStamp = _tickCount();
                if (!bypassThrottle && RemainingThrottleMs(timeStamp) > 0) return false;

                _lastGcTimeMs = timeStamp;
            }

            if (!keepCancellable && ReferenceEquals(_pendingGcCts, pendingGcCts)) _pendingGcCts = null;
        }

        return true;
    }

    /// <summary>
    /// Enters and at once ends a no-GC region right after a decommit, so the next payload's entry finds its budget
    /// committed rather than committing it inside its own suspension.
    /// </summary>
    /// <remarks>
    /// <para>The aggressive collection decommits every free region, so the entry after it commits the whole budget
    /// while every thread is suspended, on the payload's path. Ending a region leaves the regions it linked committed
    /// until the next collection (dotnet/runtime v10.0.0, gc.cpp: extend_soh_for_no_gc commits without touching the
    /// pages, and decommit only takes regions a collection released), so the next entry reuses them and RSS does not
    /// grow until they are allocated in. The decommit still returns everything else.</para>
    /// <para>Skipped once the next payload has cancelled the pending collection, while a region is pending or active,
    /// when the strategy disallows regions, and on shutdown. A payload admitted meanwhile queues its entry, which waits
    /// on <see cref="_runtimeLock"/> until the throwaway region has ended.</para>
    /// </remarks>
    private void RecommitAfterDecommit(CancellationTokenSource pendingGcCts)
    {
        bool allowed = _gcStrategy.CanStartNoGCRegion();
        lock (_lock)
        {
            if (ReferenceEquals(_pendingGcCts, pendingGcCts)) _pendingGcCts = null;
            if (!allowed || pendingGcCts.IsCancellationRequested || _disposed || _region is not null || _runtime.IsActive) return;
            // Taken under the keeper's lock, so no entry can be between its admission and its runtime call here.
            _runtimeLock.Enter();
        }

        try
        {
            if (_runtime.TryStart(_defaultSize, _lohSize) && _runtime.IsActive) _runtime.End();
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or InvalidOperationException)
        {
            if (_logger.IsDebug) _logger.Debug($"No-GC region re-commit failed: {e.Message}");
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error("No-GC region re-commit failed.", e);
        }
        finally
        {
            _runtimeLock.Exit();
        }
    }

    private enum DecommitDecision { None, Skip, Pressure, SafetyNet, LoadUnknown }

    /// <summary>A decision on a due decommit and the inputs it was made from, kept for its log line.</summary>
    private readonly record struct DecommitCheck(DecommitDecision Decision, GcMemoryLoad Load, int LoadPercent, int Unconditional, long Payloads);

    private DecommitDecision _lastLoggedDecommitDecision;

    /// <summary>Decides whether a due decommit runs: under memory pressure, or once the unconditional count is reached.</summary>
    /// <remarks>
    /// A skipped decommit stays due, so the load is checked again after every later payload; the count is not reset.
    /// Without a threshold (0 or less) every due decommit runs, the memory load is not read and nothing is logged.
    /// A skip is logged here; a decommit only once its collection has run (<see cref="LogDecommitDecision"/>).
    /// </remarks>
    private DecommitCheck CheckDecommit(long payloadsSinceDecommit)
    {
        int loadPercent = _gcStrategy.DecommitMemoryLoadPercent;
        if (loadPercent <= 0) return default;

        GcMemoryLoad load = _runtime.GetMemoryLoad();
        int unconditional = _gcStrategy.CollectionsPerUnconditionalDecommit;
        DecommitDecision decision =
            load.TotalMemoryBytes <= 0 ? DecommitDecision.LoadUnknown
            // The derived total can be a byte short of the runtime's; one part in 10^4 covers that and keeps "at or above".
            : load.MemoryLoadBytes * 100 + load.TotalMemoryBytes / 10_000 >= load.TotalMemoryBytes * loadPercent ? DecommitDecision.Pressure
            : unconditional >= 0 && payloadsSinceDecommit >= unconditional ? DecommitDecision.SafetyNet
            : DecommitDecision.Skip;

        DecommitCheck check = new(decision, load, loadPercent, unconditional, payloadsSinceDecommit);
        if (decision == DecommitDecision.Skip) LogDecommitDecision(check);
        return check;
    }

    /// <summary>Logs a decision when it differs from the last one logged, rather than at every payload: a skip repeats after each one until it ends.</summary>
    private void LogDecommitDecision(in DecommitCheck check)
    {
        if (check.Decision == DecommitDecision.None || check.Decision == _lastLoggedDecommitDecision) return;
        _lastLoggedDecommitDecision = check.Decision;
        if (_logger.IsInfo) _logger.Info(DescribeDecommitDecision(check.Decision, check.Load, check.LoadPercent, check.Unconditional, check.Payloads));
    }

    private static string DescribeDecommitDecision(DecommitDecision decision, GcMemoryLoad load, int loadPercent, int unconditional, long payloads)
    {
        string memory = load.TotalMemoryBytes > 0
            ? $"memory load {load.MemoryLoadBytes * 100.0 / load.TotalMemoryBytes:F0}% of {load.TotalMemoryBytes / (1024.0 * 1024 * 1024):F1} GiB"
            : "memory load unknown";
        return decision switch
        {
            DecommitDecision.Pressure => $"GC decommit: {memory} is at or above {loadPercent}%, releasing memory after {payloads} payloads.",
            DecommitDecision.SafetyNet => $"GC decommit: {memory} is below {loadPercent}%, releasing memory anyway after {payloads} payloads (unconditional after {unconditional}).",
            DecommitDecision.LoadUnknown => $"GC decommit: {memory}, releasing memory after {payloads} payloads.",
            _ => unconditional >= 0
                ? $"GC decommit deferred: {memory} is below {loadPercent}%; releasing memory once it is reached or after {unconditional} payloads."
                : $"GC decommit deferred: {memory} is below {loadPercent}%; releasing memory once it is reached.",
        };
    }

    private void ScheduleGC()
    {
        if (_gcScheduleTask.IsCompleted)
        {
            lock (_lock)
            {
                if (_disposed) return;
                if (_gcScheduleTask.IsCompleted)
                {
                    _gcScheduleTask = ScheduleGCInternal(throttle: true);
                }
            }
        }
    }

    internal async Task ScheduleGCInternal(bool throttle)
    {
        (GcLevel generation, GcCompaction compacting) = _gcStrategy.GetForcedGCParams();
        if (generation > GcLevel.NoGC)
        {
            CancellationTokenSource pendingGcCts;
            lock (_lock)
            {
                if (_disposed) return;
                _pendingGcCts = pendingGcCts = new();
            }

            try
            {
                // Leave time for the Engine API response before attempting ordinary collection.
                int postBlockDelayMs = _postBlockDelayMs;
                if (postBlockDelayMs <= 0)
                {
                    // Always async
                    await Task.Yield();
                }
                else
                {
                    // A completed delay must not run collection under ScheduleGC's lock.
                    if (!await _delay(postBlockDelayMs, pendingGcCts.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding)) return;
                }

                if (pendingGcCts.IsCancellationRequested) return;
                if (!_runtime.IsActive)
                {
                    long payloadsSinceDecommit = Interlocked.Read(ref _payloadsSinceDecommit);
                    int collectionsPerDecommit = _gcStrategy.CollectionsPerDecommit;

                    GCCollectionMode mode = GCCollectionMode.Forced;
                    DecommitCheck decommitCheck = default;
                    bool decommit = false;
                    if (collectionsPerDecommit >= 0 && payloadsSinceDecommit >= collectionsPerDecommit)
                    {
                        decommitCheck = CheckDecommit(payloadsSinceDecommit);
                        decommit = decommitCheck.Decision != DecommitDecision.Skip;
                    }
                    bool claimedBeforeIdleWait = false;
                    if (decommit)
                    {
                        int remainingIdleMs = DecommitIdleDelayMs - Math.Max(0, postBlockDelayMs);
                        bool urgent = _decommitOverdue && decommitCheck.Decision == DecommitDecision.Pressure;
                        if (urgent)
                        {
                            // Wait only for the throttle. The last payload in a burst may be the last chance to decommit.
                            lock (_lock)
                            {
                                remainingIdleMs = throttle ? RemainingThrottleMs(_tickCount()) : 0;
                            }
                        }

                        if (remainingIdleMs > 0)
                        {
                            if (_decommitOverdue && !urgent && TryClaimCollection(pendingGcCts, throttle, keepCancellable: true))
                            {
                                if (_logger.IsDebug) _logger.Debug($"Forcing GC collection of gen {generation}, compacting {compacting}");
                                _runtime.Collect(generation, mode, compacting);
                                claimedBeforeIdleWait = true;
                            }

                            if (!await _delay(remainingIdleMs, pendingGcCts.Token))
                            {
                                _decommitOverdue = true;
                                return;
                            }
                        }

                        // Also decommit memory back to O/S
                        mode = GCCollectionMode.Aggressive;
                        generation = GcLevel.Gen2;
                        compacting = GcCompaction.Full;
                    }

                    // Claim only after all cancellable waits; never hold the gate during runtime collection.
                    // A decommit stays cancellable through its collection: the next payload still calls off the re-commit.
                    if (!TryClaimCollection(pendingGcCts, throttle, keepCancellable: decommit, bypassThrottle: claimedBeforeIdleWait)) return;

                    if (_logger.IsDebug) _logger.Debug($"Forcing GC collection of gen {generation}, compacting {compacting}");
                    bool collected = _runtime.Collect(generation, mode, compacting);
                    if (collected && decommit)
                    {
                        _decommitOverdue = false;
                        Interlocked.Add(ref _payloadsSinceDecommit, -payloadsSinceDecommit);
                        RecommitAfterDecommit(pendingGcCts);
                        // Only now: a payload can cancel the idle wait above, and the retry may run under another decision.
                        LogDecommitDecision(decommitCheck);
                    }
                }
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_pendingGcCts, pendingGcCts)) _pendingGcCts = null;
                    pendingGcCts.Dispose();
                }
            }
        }
    }
}
