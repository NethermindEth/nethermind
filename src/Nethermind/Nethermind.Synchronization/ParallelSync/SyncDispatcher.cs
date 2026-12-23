// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Attributes;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Network.P2P.Subprotocols;
using Nethermind.Synchronization.Blocks;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.Peers;

namespace Nethermind.Synchronization.ParallelSync
{
    public class SyncDispatcher<T> : IAsyncDisposable
    {
        private readonly Lock _feedStateManipulation = new();
        private SyncFeedState _currentFeedState = SyncFeedState.Dormant;
        private static readonly TimeSpan _activeTaskDisposeTimeout = TimeSpan.FromSeconds(10);

        private IPeerAllocationStrategyFactory<T> PeerAllocationStrategyFactory { get; }
        private ILogger Logger { get; }
        private ISyncFeed<T> Feed { get; }
        private ISyncDownloader<T> Downloader { get; }
        private readonly string _feedName;
        private ISyncPeerPool SyncPeerPool { get; }

        private readonly CountdownEvent _activeTasks = new(1);
        private readonly CancellationTokenSource _cancellationTokenSource = new();
        private readonly SemaphoreSlim _concurrentProcessingSemaphore;
        private readonly TimeSpan _emptyRequestDelay;
        private readonly int _allocateTimeoutMs;

        private bool _disposed;

        public SyncDispatcher(
            ISyncConfig syncConfig,
            ISyncFeed<T>? syncFeed,
            ISyncDownloader<T>? downloader,
            ISyncPeerPool? syncPeerPool,
            IPeerAllocationStrategyFactory<T>? peerAllocationStrategy,
            ILogManager? logManager)
        {
            Logger = logManager?.GetClassLogger<SyncDispatcher<T>>() ?? throw new ArgumentNullException(nameof(logManager));
            Feed = syncFeed ?? throw new ArgumentNullException(nameof(syncFeed));
            Downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
            SyncPeerPool = syncPeerPool ?? throw new ArgumentNullException(nameof(syncPeerPool));
            PeerAllocationStrategyFactory = peerAllocationStrategy ?? throw new ArgumentNullException(nameof(peerAllocationStrategy));

            _feedName = Feed.FeedName;

            int maxNumberOfProcessingThread = syncConfig.MaxProcessingThreads;
            _concurrentProcessingSemaphore = maxNumberOfProcessingThread == 0
                ? new SemaphoreSlim(Environment.ProcessorCount, Environment.ProcessorCount)
                : new SemaphoreSlim(maxNumberOfProcessingThread, maxNumberOfProcessingThread);

            _emptyRequestDelay = TimeSpan.FromMilliseconds(syncConfig.SyncDispatcherEmptyRequestDelayMs);
            _allocateTimeoutMs = syncConfig.SyncDispatcherAllocateTimeoutMs;

            syncFeed.StateChanged += SyncFeedOnStateChanged;
        }

        private TaskCompletionSource<object?>? _dormantStateTask = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task Start(CancellationToken cancellationToken)
        {
            UpdateState(Feed.CurrentState);

            using CancellationTokenSource linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellationTokenSource.Token);
            try
            {
                _activeTasks.AddCount(1);
                await DispatchLoop(linkedSource.Token);
            }
            finally
            {
                try
                {
                    // Cancel first: in-flight dispatches then skip response handling, so they cannot
                    // race the feed teardown that Finish triggers (ActivatedSyncFeed disposes on Finished).
                    await linkedSource.CancelAsync();
                }
                finally
                {
                    try
                    {
                        // Shutdown waits on Feed.FeedTask, which only completes once the feed is finished,
                        // and this loop is the feed's only consumer. The loop's own cancellation handler
                        // misses every exit that is not a cancelled await - cancellation observed by the
                        // `while` condition, an exhausted _activeTasks count, or a non-cancellation fault -
                        // so finish the feed here.
                        Feed.Finish();
                    }
                    finally
                    {
                        // The signal must not depend on the cancellation callbacks or feed subscribers:
                        // a throw above would otherwise leave DisposeAsync waiting out its full timeout.
                        SignalActiveTask();
                    }
                }
            }
        }

        private async Task DispatchLoop(CancellationToken cancellationToken)
        {
            bool wasCancelTriggered = false;
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    SyncFeedState currentStateLocal;
                    TaskCompletionSource<object?>? dormantTaskLocal;
                    lock (_feedStateManipulation)
                    {
                        currentStateLocal = _currentFeedState;
                        dormantTaskLocal = _dormantStateTask;
                    }

                    if (currentStateLocal == SyncFeedState.Dormant)
                    {
                        if (Logger.IsDebug) Logger.Debug($"{GetType().NameWithGenerics()} is going to sleep.");
                        if (dormantTaskLocal is null)
                        {
                            if (Logger.IsWarn) Logger.Warn("Dormant task is NULL when trying to await it");
                        }

                        await (dormantTaskLocal?.Task ?? Task.CompletedTask).WaitAsync(cancellationToken);
                        if (Logger.IsDebug) Logger.Debug($"{GetType().NameWithGenerics()} got activated.");
                    }
                    else if (currentStateLocal == SyncFeedState.Active)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        long prepareRequestTime = Stopwatch.GetTimestamp();
                        T request = await (Feed.PrepareRequest(cancellationToken) ?? Task.FromResult<T>(default!)); // just to avoid null refs
                        Metrics.SyncDispatcherPrepareRequestTimeMicros.Observe(Stopwatch.GetElapsedTime(prepareRequestTime).TotalMicroseconds, new StringLabel(_feedName));
                        if (request is null)
                        {
                            if (!Feed.IsMultiFeed)
                            {
                                if (Logger.IsTrace) Logger.Trace($"{Feed.GetType().NameWithGenerics()} enqueued a null request.");
                            }

                            await Task.Delay(_emptyRequestDelay, cancellationToken);
                            continue;
                        }

                        SyncPeerAllocation allocation = await Allocate(request, cancellationToken);
                        PeerInfo? allocatedPeer = allocation.Current;
                        if (Logger.IsTrace) Logger.Trace($"Allocated peer: {allocatedPeer:hide}");
                        if (allocatedPeer is not null)
                        {
                            if (Logger.IsTrace) Logger.Trace($"SyncDispatcher request: {request}, AllocatedPeer {allocation.Current:hide}");

                            // Use Task.Run to make sure it queues it instead of running part of it synchronously.
                            try
                            {
                                if (!_activeTasks.TryAddCount())
                                {
                                    allocation.Dispose();
                                    break;
                                }
                            }
                            catch (ObjectDisposedException)
                            {
                                allocation.Dispose();
                                break;
                            }

                            // The lambda must be async so the finally runs after DoDispatch's Task fully completes;
                            // a non-async `() => DoDispatch(...)` would call SignalActiveTask the moment DoDispatch
                            // yields (e.g. on the IsMultiFeed semaphore await), dropping the _activeTasks count
                            // while the dispatch was still in flight. That race is what the flaky
                            // When_ConcurrentHandleResponseIsRunning_Then_BlockDispose test was catching.
                            Task task = Task.Run(
                                async () =>
                                {
                                    try
                                    {
                                        await DoDispatch(cancellationToken, allocatedPeer, request, allocation);
                                    }
                                    finally
                                    {
                                        SignalActiveTask();
                                    }
                                }, CancellationToken.None);

                            if (!Feed.IsMultiFeed)
                            {
                                if (Logger.IsDebug) Logger.Debug($"Awaiting single dispatch from {Feed.GetType().NameWithGenerics()} with allocated {allocatedPeer:hide}");
                                await task;
                                if (Logger.IsDebug) Logger.Debug($"Single dispatch from {Feed.GetType().NameWithGenerics()} with allocated {allocatedPeer:hide} has been processed");
                            }
                        }
                        else
                        {
                            allocation.Dispose();
                            Logger.Debug($"DISPATCHER - {GetType().NameWithGenerics()}: peer NOT allocated");
                            DoHandleResponse(request);
                        }
                    }
                    else if (currentStateLocal == SyncFeedState.Finished)
                    {
                        if (Logger.IsInfo) Logger.Info($"{GetType().NameWithGenerics()} has finished work.");
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    if (wasCancelTriggered) throw new InvalidOperationException($"{Feed} did not switch to finished after `Feed.Finish` on cancel");
                    wasCancelTriggered = true;
                    Feed.Finish();
                }
            }
        }

        private async Task DoDispatch(CancellationToken cancellationToken, PeerInfo allocatedPeer, T request,
            SyncPeerAllocation allocation)
        {
            long dispatchTimeStart = Stopwatch.GetTimestamp();
            bool locallyRefused = false;
            using (allocation)
            {
                Metrics.SyncDispatcherDownloadingRequests.AddOrUpdate(_feedName, 1, static (_, count) => count + 1);
                try
                {
                    await Downloader.Dispatch(allocatedPeer, request, cancellationToken);
                }
                catch (ConcurrencyLimitReachedException)
                {
                    locallyRefused = true;
                    if (request is FastBlocksBatch refused) refused.ResponseSourcePeer = null;
                    if (Logger.IsDebug) Logger.Debug($"{request} - concurrency limit reached. Peer: {allocatedPeer:hide}");
                }
                catch (TimeoutException)
                {
                    if (!cancellationToken.IsCancellationRequested && request is FastBlocksBatch { TimeoutRequestOrdinal: not null } timedOut)
                        timedOut.RequestTimedOut = true;
                    if (Logger.IsDebug) Logger.Debug($"{request} - timed out. Peer: {allocatedPeer:hide}");
                }
                catch (OperationCanceledException)
                {
                    if (!cancellationToken.IsCancellationRequested && request is FastBlocksBatch { TimeoutRequestOrdinal: not null } timedOut)
                        timedOut.RequestTimedOut = true;
                    if (Logger.IsTrace) Logger.Trace($"{request} - Operation was canceled");
                }
                catch (SubprotocolException e)
                {
                    // A peer fault, not a node fault: the feed handles the missing response below and re-requests the data.
                    if (Logger.IsDebug) Logger.Debug($"{request} - invalid response: {e.Message:hide}. Peer: {allocatedPeer:hide}");
                }
                catch (Exception e)
                {
                    if (Logger.IsWarn) Logger.Warn($"Failure when executing request ({e.GetType().Name}) {e:hide}");
                }
                finally
                {
                    Metrics.SyncDispatcherDownloadingRequests.AddOrUpdate(_feedName, 0, static (_, count) => count - 1);
                }
                Metrics.SyncDispatcherDispatchTimeMicros.Observe(Stopwatch.GetElapsedTime(dispatchTimeStart).TotalMicroseconds, new StringLabel(_feedName));

                try
                {
                    if (Feed.IsMultiFeed)
                    {
                        long waitTime = Stopwatch.GetTimestamp();
                        // Holding the allocation across this wait provides backpressure while responses queue for processing.
                        await _concurrentProcessingSemaphore.WaitAsync(cancellationToken);
                        Metrics.SyncDispatcherProcessingWaitTimeMicros.Observe(Stopwatch.GetElapsedTime(waitTime).TotalMicroseconds, new StringLabel(_feedName));
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    // Teardown raced this dispatch; stop rather than fault the un-awaited task.
                    if (Logger.IsDebug) Logger.Debug($"{_feedName} dispatch abandoned during shutdown.");
                    return;
                }
            }

            dispatchTimeStart = Stopwatch.GetTimestamp();
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    if (Logger.IsDebug) Logger.Debug("Ignoring sync response as shutdown is requested.");
                    return;
                }

                if (allocatedPeer is not null && request is FastBlocksBatch { RequestTimedOut: true, TimeoutRequestOrdinal: { } ordinal })
                    allocatedPeer.RecordAllocatedTimeout(Feed.Contexts, ordinal);
                DoHandleResponse(request, locallyRefused ? null : allocatedPeer);
            }
            finally
            {
                Metrics.SyncDispatcherHandleTimeMicros.Observe(Stopwatch.GetElapsedTime(dispatchTimeStart).TotalMicroseconds, new StringLabel(_feedName));
                if (Feed.IsMultiFeed)
                {
                    _concurrentProcessingSemaphore.Release();
                }
            }
        }

        private void DoHandleResponse(T request, PeerInfo? allocatedPeer = null)
        {
            try
            {
                AllocationContexts negativeContexts = Feed.Contexts;
                if (request is BlocksRequest blocks)
                {
                    negativeContexts = AllocationContexts.None;
                    if (blocks.BodiesRequests.Count > 0) negativeContexts |= AllocationContexts.Bodies;
                    if (blocks.ReceiptsRequests.Count > 0) negativeContexts |= AllocationContexts.Receipts;
                    if (blocks.BlockAccessListsRequests.Count > 0) negativeContexts |= AllocationContexts.BlockAccessLists;
                }
                SyncResponseHandlingResult result = Feed.HandleResponse(request, allocatedPeer);
                ReactToHandlingResult(request, result, allocatedPeer, negativeContexts);
            }
            catch (ObjectDisposedException)
            {
                if (Logger.IsInfo) Logger.Info("Ignoring sync response as the DB has already closed.");
            }
            catch (Exception e)
            {
                // possibly clear the response and handle empty response batch here (to avoid missing parts)
                // this practically corrupts sync
                if (Logger.IsError) Logger.Error("Error when handling response", e);
            }
        }

        protected async Task<SyncPeerAllocation> Allocate(T request, CancellationToken cancellationToken) =>
            await SyncPeerPool.Allocate(PeerAllocationStrategyFactory.Create(request), Feed.Contexts, _allocateTimeoutMs, cancellationToken);

        private void ReactToHandlingResult(T request, SyncResponseHandlingResult result, PeerInfo? peer, AllocationContexts negativeContexts)
        {
            if (peer is not null)
            {
                void ReportNegative(bool weak)
                {
                    if (request is not BlocksRequest)
                    {
                        if (weak) SyncPeerPool.ReportWeakPeer(peer, negativeContexts);
                        else SyncPeerPool.ReportNoSyncProgress(peer, negativeContexts);
                        return;
                    }
                    for (uint bits = (uint)negativeContexts; bits != 0; bits &= bits - 1)
                    {
                        AllocationContexts context = (AllocationContexts)(1u << BitOperations.TrailingZeroCount(bits));
                        if (weak) SyncPeerPool.ReportWeakPeer(peer, context);
                        else SyncPeerPool.ReportNoSyncProgress(peer, context);
                    }
                }
                switch (result)
                {
                    case SyncResponseHandlingResult.Emptish:
                        break;
                    case SyncResponseHandlingResult.Ignored:
                        break;
                    case SyncResponseHandlingResult.LesserQuality:
                        ReportNegative(weak: true);
                        break;
                    case SyncResponseHandlingResult.NoProgress:
                        ReportNegative(weak: false);
                        break;
                    case SyncResponseHandlingResult.NotAssigned:
                        break;
                    case SyncResponseHandlingResult.InternalError:
                        Logger.Error($"Feed {Feed} has reported an internal error when handling {request}");
                        break;
                    case SyncResponseHandlingResult.OK:
                        AllocationContexts usefulContexts = request is BlocksRequest blocks ? blocks.VerifiedProgressContexts : Feed.Contexts;
                        if (usefulContexts != AllocationContexts.None) peer.RecordProgress(usefulContexts);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(result), result, null);
                }
            }
        }

        private void SyncFeedOnStateChanged(object? sender, SyncFeedStateEventArgs e)
        {
            SyncFeedState state = e.NewState;
            UpdateState(state);
        }

        private void UpdateState(SyncFeedState state)
        {
            lock (_feedStateManipulation)
            {
                if (_currentFeedState != state)
                {
                    if (Logger.IsDebug) Logger.Debug($"{Feed.GetType().Name} state changed to {state}");

                    _currentFeedState = state;
                    TaskCompletionSource<object?>? newDormantStateTask = null;
                    if (state == SyncFeedState.Dormant)
                    {
                        newDormantStateTask = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    }

                    TaskCompletionSource<object?>? previous = Interlocked.Exchange(ref _dormantStateTask, newDormantStateTask);
                    previous?.TrySetResult(null);
                }
            }
        }

        private void SignalActiveTask()
        {
            try { _activeTasks.Signal(); }
            catch (ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref _disposed, true, false))
            {
                return;
            }

            Feed.StateChanged -= SyncFeedOnStateChanged;
            await _cancellationTokenSource.CancelAsync();
            SignalActiveTask();
            if (!_activeTasks.Wait(_activeTaskDisposeTimeout))
            {
                if (Logger.IsWarn) Logger.Warn($"Timeout on waiting for active tasks for feed {Feed.GetType().Name} {_activeTasks.CurrentCount}");
            }
            _activeTasks.Dispose();
            _cancellationTokenSource.Dispose();
            _concurrentProcessingSemaphore.Dispose();
        }
    }
}
