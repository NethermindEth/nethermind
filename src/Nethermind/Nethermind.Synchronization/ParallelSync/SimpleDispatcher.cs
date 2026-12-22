// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Attributes;
using Nethermind.Logging;
using Nethermind.Network.P2P.Subprotocols;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.Peers;

namespace Nethermind.Synchronization.ParallelSync;

/// <summary>
/// A lightweight dispatcher bound to a single <see cref="ISimpleSyncFeed{T}"/>. Drives
/// the feed to completion: repeatedly calls <see cref="ISimpleSyncFeed{T}.PrepareRequest"/>,
/// dispatches each batch through the supplied downloader on a peer allocated from the pool,
/// and hands the response back to the feed. Returns when the feed signals completion by
/// returning null. Replaces <c>SyncDispatcher</c> for headers, snap, state and old blocks sync
/// where the feeds are driven by their runners.
/// </summary>
/// <remarks>
/// Concurrency model: <see cref="ISimpleSyncFeed{T}.PrepareRequest"/> is called only from the
/// single <see cref="Run"/> loop and is never concurrent with itself. The number of in-flight
/// dispatches is bounded by <see cref="InFlightLimit"/> and by peer availability
/// (<see cref="ISyncPeerPool.Allocate"/>); response processing
/// (<see cref="ISimpleSyncFeed{T}.HandleResponse"/>) is bounded by
/// <see cref="ISyncConfig.MaxProcessingThreads"/> plus one — a failed allocation is handled on
/// the loop thread without taking a slot. A dispatch frees its peer once the download finishes
/// but holds its in-flight slot until its response is handled, so transient response memory is
/// capped at roughly the in-flight limit × max response size, and that limit stops growing once
/// responses have to wait for a processing slot.
/// <see cref="Run"/> returns only after every
/// in-flight dispatch has completed — including when cancelled — because callers treat that
/// return as the sole barrier before resetting or finalizing feed state.
/// </remarks>
public class SimpleDispatcher<T>(
    ISimpleSyncFeed<T> feed,
    ISyncDownloader<T> downloader,
    IPeerAllocationStrategyFactory<T> strategyFactory,
    AllocationContexts contexts,
    ISyncPeerPool peerPool,
    ISyncConfig syncConfig,
    ILogManager logManager) where T : class
{
    /// <summary>Lowest <see cref="InFlightLimit"/>, as a multiple of <see cref="ISyncConfig.MaxProcessingThreads"/>.</summary>
    /// <remarks>
    /// The latency-targeting request sizer aims for seconds-long round trips, so saturating every
    /// available peer inflates observed latency and shrinks ranges, raising per-byte overhead. A
    /// small multiple of processing capacity keeps ranges large while still overlapping network
    /// waits with response processing.
    /// </remarks>
    private const int InFlightRequestsPerProcessingThread = 2;

    private readonly ILogger _logger = logManager.GetClassLogger<SimpleDispatcher<T>>();
    private readonly int _allocateTimeoutMs = syncConfig.SyncDispatcherAllocateTimeoutMs;
    private readonly string _feedName = feed.GetType().Name;

    public async Task Run(CancellationToken token)
    {
        int maxThreads = syncConfig.MaxProcessingThreads == 0
            ? Environment.ProcessorCount
            : syncConfig.MaxProcessingThreads;
        using InFlightLimit inFlightLimit = new(maxThreads);

        // Counts the Run loop itself plus every in-flight DoDispatch; the loop releases its
        // slot once it stops producing so the drain cannot complete while dispatches remain.
        int inFlight = 1;
        TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void SignalDispatchCompleted()
        {
            if (Interlocked.Decrement(ref inFlight) == 0) drained.TrySetResult();
        }

        try
        {
            while (!token.IsCancellationRequested)
            {
                long prepareTime = Stopwatch.GetTimestamp();
                T? request = await feed.PrepareRequest(token);
                Metrics.SyncDispatcherPrepareRequestTimeMicros.Observe(
                    Stopwatch.GetElapsedTime(prepareTime).TotalMicroseconds, new StringLabel(_feedName));

                if (request is null)
                    break;

                (request as IDispatchTerminal)?.PrepareDispatch(peerPool);
                try
                {
                    await inFlightLimit.WaitForInFlightSlot(token);
                }
                catch (OperationCanceledException)
                {
                    // Mirror a cancelled Allocate: hand the request back to the feed as a
                    // null-peer response instead of dropping it.
                    try { HandleResponse(request, null); }
                    finally { (request as IDispatchTerminal)?.CompleteDispatch(); }
                    continue;
                }

                bool inFlightSlotTransferred = false;
                try
                {
                    SyncPeerAllocation allocation = await peerPool.Allocate(
                        strategyFactory.Create(request), contexts, _allocateTimeoutMs, token);
                    PeerInfo? peer = allocation.Current;

                    if (peer is null)
                    {
                        allocation.Dispose();
                        HandleResponse(request, null);
                        continue;
                    }

                    Interlocked.Increment(ref inFlight);
                    try
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await DoDispatch(request, peer, allocation, inFlightLimit, token);
                            }
                            finally
                            {
                                inFlightLimit.ReleaseInFlightSlot();
                                SignalDispatchCompleted();
                            }
                        }, CancellationToken.None);
                        inFlightSlotTransferred = true;
                    }
                    catch
                    {
                        // If Task.Run itself fails the dispatch never runs: undo its in-flight count
                        // (or the drain below wedges forever) and free the peer it would have freed.
                        SignalDispatchCompleted();
                        allocation.Dispose();
                        throw;
                    }
                }
                finally
                {
                    // The in-flight slot follows the in-flight counter: a started dispatch returns
                    // it in its own finally; every path that never starts one returns it here.
                    if (!inFlightSlotTransferred)
                    {
                        try { (request as IDispatchTerminal)?.CompleteDispatch(); }
                        finally { inFlightLimit.ReleaseInFlightSlot(); }
                    }
                }
            }
        }
        finally
        {
            // Wait for in-flight tasks to complete without observing the caller token so that
            // peer allocations are always freed in DoDispatch even when the caller cancels.
            SignalDispatchCompleted();
            await drained.Task;
        }
    }

    private async Task DoDispatch(
        T request,
        PeerInfo peer,
        SyncPeerAllocation allocation,
        InFlightLimit inFlightLimit,
        CancellationToken token)
    {
        try { await DoDispatchCore(request, peer, allocation, inFlightLimit, token); }
        finally { (request as IDispatchTerminal)?.CompleteDispatch(); }
    }

    private async Task DoDispatchCore(
        T request,
        PeerInfo peer,
        SyncPeerAllocation allocation,
        InFlightLimit inFlightLimit,
        CancellationToken token)
    {
        long dispatchTime = Stopwatch.GetTimestamp();
        bool locallyRefused = false;
        using (allocation)
        {
            Metrics.SyncDispatcherDownloadingRequests.AddOrUpdate(_feedName, 1, static (_, count) => count + 1);
            try
            {
                await downloader.Dispatch(peer, request, token);
            }
            catch (ConcurrencyLimitReachedException)
            {
                // Refused locally before reaching the peer, so the response is handled as unassigned.
                locallyRefused = true;
                if (request is FastBlocksBatch refused) refused.ResponseSourcePeer = null;
                if (_logger.IsDebug) _logger.Debug($"{request} - concurrency limit reached. Peer: {peer:hide}");
            }
            catch (TimeoutException)
            {
                if (!token.IsCancellationRequested && request is FastBlocksBatch { TimeoutRequestOrdinal: not null } timedOut)
                    timedOut.RequestTimedOut = true;
                if (_logger.IsDebug) _logger.Debug($"{request} - timed out. Peer: {peer:hide}");
            }
            catch (OperationCanceledException)
            {
                if (!token.IsCancellationRequested && request is FastBlocksBatch { TimeoutRequestOrdinal: not null } timedOut)
                    timedOut.RequestTimedOut = true;
                if (_logger.IsTrace) _logger.Trace($"{request} - cancelled");
            }
            catch (SubprotocolException e)
            {
                // A peer fault, not a node fault: the feed handles the missing response below and re-requests the data.
                if (_logger.IsDebug) _logger.Debug($"{request} - invalid response: {e.Message:hide}. Peer: {peer:hide}");
            }
            catch (Exception e)
            {
                if (_logger.IsWarn) _logger.Warn($"Failure when executing request ({e.GetType().Name}) {e:hide}");
            }
            finally
            {
                Metrics.SyncDispatcherDownloadingRequests.AddOrUpdate(_feedName, 0, static (_, count) => count - 1);
            }
            Metrics.SyncDispatcherDispatchTimeMicros.Observe(
                Stopwatch.GetElapsedTime(dispatchTime).TotalMicroseconds, new StringLabel(_feedName));
        }

        if (token.IsCancellationRequested) return;

        if (request is FastBlocksBatch { RequestTimedOut: true, TimeoutRequestOrdinal: { } ordinal })
            peer.RecordAllocatedTimeout(contexts, ordinal);

        long waitTime = Stopwatch.GetTimestamp();
        bool processingWasIdleAtLimit = await inFlightLimit.WaitForProcessingSlot();
        Metrics.SyncDispatcherProcessingWaitTimeMicros.Observe(
            Stopwatch.GetElapsedTime(waitTime).TotalMicroseconds, new StringLabel(_feedName));
        try
        {
            if (!token.IsCancellationRequested
                && HandleResponse(request, locallyRefused ? null : peer) == SyncResponseHandlingResult.OK
                && processingWasIdleAtLimit)
            {
                inFlightLimit.Grow();
            }
        }
        finally
        {
            inFlightLimit.ReleaseProcessingSlot();
        }
    }

    private SyncResponseHandlingResult HandleResponse(T request, PeerInfo? peer)
    {
        long handleTime = Stopwatch.GetTimestamp();
        try
        {
            SyncResponseHandlingResult result = feed.HandleResponse(request, peer);
            ReactToHandlingResult(result, peer);
            return result;
        }
        catch (ObjectDisposedException)
        {
            if (_logger.IsInfo) _logger.Info("Ignoring sync response as the DB has already closed.");
            return SyncResponseHandlingResult.Ignored;
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error("Error when handling response", e);
            return SyncResponseHandlingResult.InternalError;
        }
        finally
        {
            Metrics.SyncDispatcherHandleTimeMicros.Observe(
                Stopwatch.GetElapsedTime(handleTime).TotalMicroseconds, new StringLabel(_feedName));
        }
    }

    private void ReactToHandlingResult(SyncResponseHandlingResult result, PeerInfo? peer)
    {
        if (peer is null) return;

        switch (result)
        {
            case SyncResponseHandlingResult.OK:
                peer.RecordProgress(contexts);
                break;
            case SyncResponseHandlingResult.LesserQuality:
                peerPool.ReportWeakPeer(peer, contexts);
                break;
            case SyncResponseHandlingResult.NoProgress:
                peerPool.ReportNoSyncProgress(peer, contexts);
                break;
            case SyncResponseHandlingResult.InternalError:
                if (_logger.IsError) _logger.Error($"Feed has reported an internal error when handling request");
                break;
        }
    }

    /// <summary>
    /// Limits in-flight dispatches by how well processing keeps up with the downloads.
    /// </summary>
    /// <remarks>
    /// Starts at <see cref="InFlightRequestsPerProcessingThread"/> per processing thread. It grows by one after a
    /// useful response that found a processing slot idle while the limit held requests back; a timeout or bad
    /// response must not add load. It shrinks by one, never below its start, when a dispatch ends with more
    /// responses waiting than there are processing threads.
    /// </remarks>
    private sealed class InFlightLimit(int processingThreads) : IDisposable
    {
        private readonly SemaphoreSlim _inFlightSlots = new(InFlightRequestsPerProcessingThread * processingThreads);
        private readonly SemaphoreSlim _processingSlots = new(processingThreads, processingThreads);
        private int _waitingResponses;
        private int _addedInFlightSlots;

        public Task WaitForInFlightSlot(CancellationToken token) => _inFlightSlots.WaitAsync(token);

        /// <returns>Whether a processing slot was idle while every in-flight slot was taken.</returns>
        public async Task<bool> WaitForProcessingSlot()
        {
            if (_processingSlots.Wait(0)) return _inFlightSlots.CurrentCount == 0;

            Interlocked.Increment(ref _waitingResponses);
            await _processingSlots.WaitAsync();
            Interlocked.Decrement(ref _waitingResponses);
            return false;
        }

        public void Grow()
        {
            Interlocked.Increment(ref _addedInFlightSlots);
            _inFlightSlots.Release();
        }

        public void ReleaseProcessingSlot() => _processingSlots.Release();

        public void ReleaseInFlightSlot()
        {
            if (Volatile.Read(ref _waitingResponses) > processingThreads)
            {
                if (Interlocked.Decrement(ref _addedInFlightSlots) >= 0) return;
                Interlocked.Increment(ref _addedInFlightSlots);
            }
            _inFlightSlots.Release();
        }

        public void Dispose()
        {
            _inFlightSlots.Dispose();
            _processingSlots.Dispose();
        }
    }
}
