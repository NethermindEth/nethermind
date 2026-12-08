// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using Timer = System.Timers.Timer;

[assembly: InternalsVisibleTo("Nethermind.Blockchain.Test")]

namespace Nethermind.Synchronization.Peers
{
    /// <summary>
    ///     Eth sync peer pool is capable of returning a sync peer allocation that is best suited for the requesting
    ///     sync process. It also manages all allocations allowing to replace peers with better peers whenever they connect.
    /// </summary>
    public class SyncPeerPool : ISyncPeerPool, IPeerDifficultyRefreshPool
    {
        public const int DefaultUpgradeIntervalInMs = 1000;
        public const int MaxAllocationSlots = byte.MaxValue;

        private readonly IBlockTree _blockTree;
        private readonly IBlockInfoSkipList _blockInfoSkipList;
        private readonly ILogger _logger;
        private readonly Channel<RefreshTotalDiffTask> _peerRefreshQueue = Channel.CreateUnbounded<RefreshTotalDiffTask>();

        private readonly ConcurrentDictionary<PublicKey, PeerInfo> _peers = new();
        private readonly AllocationAllowances _allocationAllowances;

        private readonly ConcurrentDictionary<PublicKey, CancellationTokenSource> _refreshCancelTokens = new();

        private readonly INodeStatsManager _stats;
        private readonly IBetterPeerStrategy _betterPeerStrategy;
        private readonly int _allocationsUpgradeIntervalInMs;

        private bool _isStarted;
        private readonly Lock _isAllocatedChecks = new();

        private DateTime _lastUselessPeersDropTime = DateTime.UtcNow;

        private readonly CancellationTokenSource _refreshLoopCancellation = new();
        private Task? _refreshLoopTask;

        private volatile TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action _signalPeersChanged;
        private readonly TimeSpan _timeBeforeWakingShallowSleepingPeerUp = TimeSpan.FromMilliseconds(DefaultUpgradeIntervalInMs);
        private Timer? _upgradeTimer;

        public SyncPeerPool(IBlockTree blockTree,
            IBlockInfoSkipList blockInfoSkipList,
            INodeStatsManager nodeStatsManager,
            IBetterPeerStrategy betterPeerStrategy,
            INetworkConfig networkConfig,
            ISyncConfig syncConfig,
            ILogManager logManager)
        : this(blockTree, blockInfoSkipList, nodeStatsManager, betterPeerStrategy, logManager, networkConfig.MaxActivePeers, networkConfig.PriorityPeersMaxCount, syncConfig.AllocationSlots)
        {

        }

        // Internal so Autofac auto-wire only sees the public ctor above. The int defaults here would otherwise
        // win Autofac's "greediest resolvable constructor" race over the INetworkConfig/ISyncConfig overload.
        // Tests reach this via [assembly: InternalsVisibleTo("Nethermind.Synchronization.Test")].
        internal SyncPeerPool(IBlockTree blockTree,
            IBlockInfoSkipList blockInfoSkipList,
            INodeStatsManager nodeStatsManager,
            IBetterPeerStrategy betterPeerStrategy,
            ILogManager logManager,
            int peersMaxCount = 100,
            int priorityPeerMaxCount = 0,
            int allocationSlots = 1,
            int allocationsUpgradeIntervalInMsInMs = DefaultUpgradeIntervalInMs)
        {
            _blockTree = blockTree ?? throw new ArgumentNullException(nameof(blockTree));
            _blockInfoSkipList = blockInfoSkipList;
            _stats = nodeStatsManager ?? throw new ArgumentNullException(nameof(nodeStatsManager));
            _betterPeerStrategy = betterPeerStrategy ?? throw new ArgumentNullException(nameof(betterPeerStrategy));
            PeerMaxCount = peersMaxCount;
            PriorityPeerMaxCount = priorityPeerMaxCount;
            _allocationsUpgradeIntervalInMs = allocationsUpgradeIntervalInMsInMs;
            _logger = logManager.GetClassLogger<SyncPeerPool>();
            _signalPeersChanged = SignalPeersChanged;

            // The packed AllocationAllowances representation reserves 1 byte (8 bits) per context but only honours
            // values up to MaxAllocationSlots; anything higher is clamped at registration time.
            byte slots = (byte)Math.Clamp(allocationSlots, 1, MaxAllocationSlots);
            // Headers reliably hang when given a high allowance, so they remain pinned at 1
            _allocationAllowances = new AllocationAllowances(headers: 1, bodies: slots, receipts: slots, state: slots, snap: slots, forwardHeader: slots, blockAccessLists: slots);

            if (_logger.IsDebug) _logger.Debug($"PeerMaxCount: {PeerMaxCount}, PriorityPeerMaxCount: {PriorityPeerMaxCount}, AllocationSlots: {slots}");
        }

        public void ReportNoSyncProgress(PeerInfo peerInfo, AllocationContexts allocationContexts) => ReportWeakPeer(peerInfo, allocationContexts);

        public void ReportBreachOfProtocol(PeerInfo? peerInfo, DisconnectReason disconnectReason, string details)
        {
            /* since the allocations can have the peers dynamically changed
             * it may be hard for the external classes to ensure that the peerInfo is not null at the time when they report
             * so we decide to check for null here and not consider the scenario to be exceptional
             */
            if (peerInfo is not null)
            {
                _stats.ReportSyncEvent(peerInfo.SyncPeer.Node, NodeStatsEventType.SyncFailed);
                peerInfo.SyncPeer.Disconnect(disconnectReason, details);
            }
        }

        public void ReportWeakPeer(PeerInfo? weakPeer, AllocationContexts allocationContexts)
        {
            if (weakPeer is null)
            {
                /* it may have just got disconnected and in such case the allocation would be nullified
                 * in such case there is no need to talk about whether the peer is good or bad
                 */
                return;
            }

            AllocationContexts sleeps = weakPeer.IncreaseWeakness(allocationContexts);
            if (sleeps != AllocationContexts.None)
            {
                weakPeer.PutToSleep(sleeps, DateTime.UtcNow);
            }
        }

        public async Task<int?> EstimateRequestLimit(RequestType requestType, IPeerAllocationStrategy allocationStrategy, AllocationContexts context, CancellationToken token)
        {
            // So, to know which peer is next, we just try to allocate it, and then dispose it.
            using SyncPeerAllocation syncPeerAllocation = await Allocate(allocationStrategy, context, 1000, token);
            if (!syncPeerAllocation.HasPeer) return null;

            return _stats.GetOrAdd(syncPeerAllocation.Current!.SyncPeer.Node).GetCurrentRequestLimit(requestType);
        }

        public void Start()
        {
            _refreshLoopTask = Task.Factory.StartNew(
                    RunRefreshPeerLoop,
                    _refreshLoopCancellation.Token,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default).Unwrap()
                .ContinueWith(t =>
                {
                    if (t.IsFaulted)
                    {
                        if (_logger.IsError) _logger.Error("Init peer loop encountered an exception.", t.Exception);
                    }
                    else if (t.IsCanceled)
                    {
                        if (_logger.IsDebug) _logger.Debug("Init peer loop stopped.");
                    }
                    else if (t.IsCompleted)
                    {
                        if (_logger.IsError) _logger.Error("Peer loop completed unexpectedly.");
                    }
                });

            _isStarted = true;
            StartUpgradeTimer();
        }

        public PeerInfo? GetPeer(Node node) => _peers.GetValueOrDefault(node.Id);
        public event EventHandler<PeerBlockNotificationEventArgs>? NotifyPeerBlock;
        public event EventHandler<PeerHeadRefreshedEventArgs>? PeerRefreshed;

        public void WakeUpAll()
        {
            foreach (KeyValuePair<PublicKey, PeerInfo> peer in _peers)
            {
                peer.Value.TryToWakeUp(DateTime.UtcNow, TimeSpan.Zero);
            }
        }

        public IEnumerable<PeerInfo> AllPeers
        {
            get
            {
                foreach ((_, PeerInfo peerInfo) in _peers) yield return peerInfo;
            }
        }

        /// <summary>
        /// Peers eligible for worst-peer eviction. Static and trusted peers are excluded: they are
        /// operator-configured must-keep peers (static is actively redialed by the peer manager, trusted
        /// bypasses the peer limit), so evicting them here only causes disconnect/redial churn.
        /// </summary>
        public IEnumerable<PeerInfo> DroppablePeers
        {
            get
            {
                foreach ((_, PeerInfo peerInfo) in _peers)
                {
                    if (!peerInfo.SyncPeer.Node.IsStatic && !peerInfo.SyncPeer.Node.IsTrusted)
                    {
                        yield return peerInfo;
                    }
                }
            }
        }

        public IEnumerable<PeerInfo> InitializedPeers
        {
            get
            {
                foreach ((_, PeerInfo peerInfo) in _peers)
                {
                    if (!peerInfo.SyncPeer.IsInitialized)
                    {
                        continue;
                    }

                    yield return peerInfo;
                }
            }
        }

        public int PeerCount => _peers.Count;
        private readonly ConcurrentDictionary<PeerInfo, byte> _priorityPeers = new();
        private int _priorityPeerCount;
        internal int PriorityPeerCount => Volatile.Read(ref _priorityPeerCount);
        public int InitializedPeersCount => InitializedPeers.Count();
        public int PeerMaxCount { get; }
        private int PriorityPeerMaxCount { get; }

        public void RefreshTotalDifficulty(ISyncPeer syncPeer, Hash256 blockHash)
        {
            RefreshTotalDiffTask task = new(blockHash, syncPeer);
            _peerRefreshQueue.Writer.TryWrite(task);
        }

        public void AddPeer(ISyncPeer syncPeer)
        {
            if (_logger.IsTrace) TraceAddingPeer(syncPeer);
            if (!_isStarted)
            {
                if (_logger.IsDebug) _logger.Debug($"Sync peer pool not started yet - adding peer is blocked: {syncPeer.Node.ToString("s"):hide}");
                return;
            }

            if (_peers.ContainsKey(syncPeer.Node.Id))
            {
                if (_logger.IsDebug) _logger.Debug($"Sync peer {syncPeer.Node?.ToString("c"):hide} already in peers collection.");
                return;
            }

            PeerInfo peerInfo = new(syncPeer, _allocationAllowances);
            if (!_peers.TryAdd(syncPeer.Node.Id, peerInfo)) return;
            if (syncPeer.IsPriority) TrackPriorityPeer(syncPeer.Node.Id, peerInfo);

            UpdatePeerCountMetric(peerInfo.PeerClientType, 1);
            if (_logger.IsTrace) TracePeerCount();

            BlockHeader? header = _blockTree.FindHeader(syncPeer.HeadHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
            if (header is not null)
            {
                syncPeer.HeadNumber = header.Number;
                UpdateSyncPeerHeadIfHeaderIsBetter(syncPeer, header);
            }
            else
            {
                if (_logger.IsTrace) TraceAddingToRefreshQueue(syncPeer);
                if (NetworkDiagTracer.IsEnabled) NetworkDiagTracer.ReportInterestingEvent(syncPeer.Node.Address, "adding node to refresh queue");
                _peerRefreshQueue.Writer.TryWrite(new RefreshTotalDiffTask(syncPeer));
            }
        }

        public void RemovePeer(ISyncPeer syncPeer)
        {
            if (_logger.IsTrace) TraceRemovingPeer(syncPeer);

            if (!_isStarted)
            {
                if (_logger.IsDebug) _logger.Debug($"Sync peer pool not started yet - removing {syncPeer.Node?.ToString("c"):hide} is blocked.");
                return;
            }

            PublicKey id = syncPeer.Node.Id;
            if (id is null)
            {
                if (_logger.IsDebug) _logger.Debug("Peer ID was null when removing peer");
                return;
            }

            // Overlapping sessions can advertise the same node ID. Only the registered session owns the entry.
            if (!_peers.TryGetValue(id, out PeerInfo peerInfo)
                || !ReferenceEquals(peerInfo.SyncPeer, syncPeer)
                || !_peers.TryRemove(KeyValuePair.Create(id, peerInfo)))
            {
                return;
            }

            UntrackPriorityPeer(peerInfo);
            UpdatePeerCountMetric(syncPeer.ClientType, -1);
            if (_logger.IsTrace) TracePeerCount();

            if (_refreshCancelTokens.TryGetValue(id, out CancellationTokenSource? initCancelTokenSource))
            {
                try
                {
                    initCancelTokenSource?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The refresh continuation disposed the source between the lookup and the cancel.
                    if (_logger.IsTrace) _logger.Trace($"Refresh of {syncPeer.Node?.ToString("c"):hide} completed while the peer was being removed.");
                }
            }
        }

        // Replaces only the dictionary target; the refresh continuation retains ownership of the
        // original source and disposes it. Used to reproduce the cancel-versus-dispose race.
        internal bool TryReplaceRefreshCancellation(PublicKey id, CancellationTokenSource replacement)
        {
            if (!_refreshCancelTokens.TryGetValue(id, out CancellationTokenSource? current)) return false;
            return _refreshCancelTokens.TryUpdate(id, replacement, current);
        }

        internal bool RefreshCancellationIs(PublicKey id, CancellationTokenSource expected) =>
            _refreshCancelTokens.TryGetValue(id, out CancellationTokenSource? current) && ReferenceEquals(current, expected);

        public void SetPeerPriority(PublicKey id)
        {
            if (!_peers.TryGetValue(id, out PeerInfo peerInfo)) return;
            peerInfo.SyncPeer.IsPriority = true;
            TrackPriorityPeer(id, peerInfo);
        }

        private void TrackPriorityPeer(PublicKey id, PeerInfo peerInfo)
        {
            if (!_priorityPeers.TryAdd(peerInfo, 0)) return;
            Metrics.PriorityPeers = Interlocked.Increment(ref _priorityPeerCount);

            // A concurrent RemovePeer can untrack before the add above, so re-check membership after it.
            if (!_peers.TryGetValue(id, out PeerInfo? current) || !ReferenceEquals(current, peerInfo)) UntrackPriorityPeer(peerInfo);
        }

        private void UntrackPriorityPeer(PeerInfo peerInfo)
        {
            if (_priorityPeers.TryRemove(peerInfo, out _)) Metrics.PriorityPeers = Interlocked.Decrement(ref _priorityPeerCount);
        }

        // Cap for the allocation retry backoff. A shallow-sleep wake-up is time-based and never fires
        // _signal, so this retry delay is the only path that notices it, and AllocateAndRun passes an
        // unbounded budget that would otherwise let the backoff grow without limit.
        private const int MaxAllocationWaitTimeMs = 1000;

        internal static int GetAllocationWaitTime(int tryCount) => (int)Math.Min(10L * tryCount, MaxAllocationWaitTimeMs);

        public async Task<SyncPeerAllocation> Allocate(
            IPeerAllocationStrategy peerAllocationStrategy,
            AllocationContexts allocationContexts = AllocationContexts.All,
            int timeoutMilliseconds = 0,
            CancellationToken cancellationToken = default)
        {
            SyncPeerAllocation allocation = new(allocationContexts, _isAllocatedChecks, _signalPeersChanged);
            if (cancellationToken.IsCancellationRequested)
            {
                return allocation;
            }

            int tryCount = 1;
            long timeStamp = Stopwatch.GetTimestamp();

            CancellationToken refreshLoopToken = _refreshLoopCancellation.Token;
            // Most allocations succeed on the first try, so the linked source is created only when a wait is needed.
            CancellationTokenSource? cts = null;
            try
            {
                while (true)
                {
                    // Snapshot the signal task before attempting allocation so that any
                    // signal fired during or after TryAllocateOnce is already on this task.
                    Task signal = _signal.Task;

                    if (TryAllocateOnce(peerAllocationStrategy, allocationContexts, allocation))
                    {
                        return allocation;
                    }

                    long elapsedMilliseconds = (long)Stopwatch.GetElapsedTime(timeStamp).TotalMilliseconds;
                    bool timeoutReached = timeoutMilliseconds == 0
                                          || elapsedMilliseconds < 0
                                          || elapsedMilliseconds > timeoutMilliseconds;
                    if (timeoutReached) return allocation;

                    int waitTime = GetAllocationWaitTime(tryCount++);
                    waitTime = Math.Min(waitTime, timeoutMilliseconds - (int)elapsedMilliseconds);

                    if (waitTime > 0)
                    {
                        cts ??= CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, refreshLoopToken);
                        await Task.WhenAny(signal, Task.Delay(waitTime, cts.Token));
                        if (cts.IsCancellationRequested)
                        {
                            return allocation;
                        }
                    }
                }
            }
            finally
            {
                cts?.Dispose();
            }
        }

        private bool TryAllocateOnce(IPeerAllocationStrategy peerAllocationStrategy, AllocationContexts allocationContexts, SyncPeerAllocation allocation)
        {
            lock (_isAllocatedChecks)
            {
                PeerInfo? selected = peerAllocationStrategy
                    .Allocate(allocation.Current, GetAllocatablePeers(allocationContexts),
                    _stats,
                    _blockTree);

                allocation.AllocatePeer(selected);
                return allocation.HasPeer;
            }
        }

        private IEnumerable<PeerInfo> GetAllocatablePeers(AllocationContexts allocationContexts)
        {
            foreach ((_, PeerInfo peerInfo) in _peers)
            {
                if (peerInfo.SyncPeer.IsInitialized && peerInfo.CanBeAllocated(allocationContexts))
                {
                    yield return peerInfo;
                }
            }
        }

        private async Task RunRefreshPeerLoop()
        {
            await foreach (RefreshTotalDiffTask refreshTask in _peerRefreshQueue.Reader.ReadAllAsync(_refreshLoopCancellation.Token))
            {
                ISyncPeer syncPeer = refreshTask.SyncPeer;
                if (_logger.IsTrace) _logger.Trace($"Refreshing info for {syncPeer:hide}.");
                CancellationTokenSource initCancelSource = _refreshCancelTokens[syncPeer.Node.Id] = new CancellationTokenSource();
                CancellationTokenSource linkedSource = CancellationTokenSource.CreateLinkedTokenSource(initCancelSource.Token, _refreshLoopCancellation.Token);

#pragma warning disable 4014
                ExecuteRefreshTask(refreshTask, linkedSource.Token).ContinueWith(t =>
#pragma warning restore 4014
                {
                    // A newer refresh of the same peer may have replaced this entry; remove it only if it is still ours.
                    _refreshCancelTokens.TryRemove(KeyValuePair.Create(syncPeer.Node.Id, initCancelSource));
                    if (t.IsFaulted)
                    {
                        if (t.HasTimeoutException())
                        {
                            if (_logger.IsTrace) _logger.Trace($"Refreshing info for {syncPeer:hide} failed due to timeout: {t.Exception.Message:hide}");
                        }
                        else if (_logger.IsDebug)
                        {
                            _logger.Debug($"Refreshing info for {syncPeer:hide} failed {t.Exception:hide}");
                        }
                    }
                    else if (t.IsCanceled)
                    {
                        if (_logger.IsTrace) _logger.Trace($"Refresh peer info canceled: {syncPeer.Node.ToString("s"):hide}");
                    }
                    else
                    {
                        UpgradeAllocations();
                        // cases when we want other nodes to resolve the impasse (check Goerli discussion on 5 out of 9 validators)
                        if (NotifyPeerBlock is { } notifyPeerBlock && syncPeer.TotalDifficulty is { } syncPeerTD &&
                            _blockTree.BestSuggestedHeader is { } best && syncPeerTD == _blockInfoSkipList.GetTotalDifficulty(best) && syncPeer.HeadHash != best.Hash)
                        {
                            Block block = _blockTree.FindBlock(best.Hash!, BlockTreeLookupOptions.None);
                            if (block is not null) // can be null if fast syncing headers only
                            {
                                if (_logger.IsDebug) _logger.Debug($"Sending my best block {block} to {syncPeer:hide}");
                                notifyPeerBlock(this, new PeerBlockNotificationEventArgs(syncPeer, block, syncPeerTD));
                            }
                        }
                    }

                    if (_logger.IsTrace) TraceRefreshedPeerInfo(syncPeer);

                    initCancelSource.Dispose();
                    linkedSource.Dispose();
                });
            }

            if (_logger.IsInfo) _logger.Info("Exiting sync peer refresh loop");
        }

        private void StartUpgradeTimer()
        {
            if (_logger.IsDebug) _logger.Debug("Starting eth sync peer upgrade timer");
            Timer upgradeTimer = _upgradeTimer = new Timer(_allocationsUpgradeIntervalInMs);
            bool disposed = false;
            upgradeTimer.Elapsed += (_, _) =>
            {
                try
                {
                    upgradeTimer.Enabled = false;
                    UpgradeAllocations();
                }
                catch (Exception exception)
                {
                    _logger.DebugError("Allocations upgrade failure", exception);
                }
                finally
                {
                    if (!disposed)
                        upgradeTimer.Enabled = true;
                }
            };
            upgradeTimer.Disposed += (_, _) => { disposed = true; };
            upgradeTimer.Start();
        }

        internal void DropUselessPeers(bool force = false)
        {
            if (!force && DateTime.UtcNow - _lastUselessPeersDropTime < TimeSpan.FromSeconds(30))
                return;

            if (_logger.IsTrace) _logger.Trace($"Reviewing {PeerCount} peer usefulness");

            int peersDropped = 0;
            _lastUselessPeersDropTime = DateTime.UtcNow;

            if (PeerCount >= PeerMaxCount)
            {
                peersDropped += DropWorstPeer();
            }

            if (peersDropped > 0 && _logger.IsTrace) TraceDroppedUselessPeers(peersDropped);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceAddingPeer(ISyncPeer syncPeer) =>
            _logger.Trace($"Adding sync peer {syncPeer.Node?.ToString("c"):hide}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceRemovingPeer(ISyncPeer syncPeer) =>
            _logger.Trace($"Removing sync peer {syncPeer.Node?.ToString("c"):hide}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TracePeerCount() =>
            _logger.Trace($"PeerCount: {PeerCount}, PriorityPeerCount: {PriorityPeerCount}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceAddingToRefreshQueue(ISyncPeer syncPeer) =>
            _logger.Trace($"Adding {syncPeer.Node?.ToString("c"):hide} to refresh queue");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceRefreshedPeerInfo(ISyncPeer syncPeer) =>
            _logger.Trace($"Refreshed peer info for {syncPeer:hide}.");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceDroppedUselessPeers(int peersDropped) =>
            _logger.Trace($"Dropped {peersDropped} useless peers");

        private int DropWorstPeer()
        {
            string? IsPeerWorstWithReason(PeerInfo currentPeer, PeerInfo toCompare)
            {
                if (toCompare.HeadNumber < currentPeer.HeadNumber)
                {
                    return "LOWEST NUMBER";
                }

                if (toCompare.TotalDifficulty is not null &&
                    currentPeer.TotalDifficulty is not null &&
                    toCompare.TotalDifficulty < currentPeer.TotalDifficulty)
                {
                    return "LOWEST DIFFICULTY";
                }

                if ((_stats.GetOrAdd(toCompare.SyncPeer.Node).GetAverageTransferSpeed(TransferSpeedType.Latency) ?? long.MaxValue) >
                    (_stats.GetOrAdd(currentPeer.SyncPeer.Node).GetAverageTransferSpeed(TransferSpeedType.Latency) ?? long.MaxValue))
                {
                    return "HIGHEST PING";
                }

                return null;
            }

            bool canDropPriorityPeer = PriorityPeerCount >= PriorityPeerMaxCount;

            PeerInfo? worstPeer = null;
            string? worstReason = "DEFAULT";

            foreach (PeerInfo peerInfo in DroppablePeers)
            {
                if (peerInfo.SyncPeer.IsPriority && !canDropPriorityPeer)
                {
                    continue;
                }

                worstPeer ??= peerInfo;

                string? peerWorstReason = IsPeerWorstWithReason(worstPeer, peerInfo);
                if (peerWorstReason is not null)
                {
                    worstPeer = peerInfo;
                    worstReason = peerWorstReason;
                }
            }

            if (worstPeer is null)
            {
                return 0;
            }

            worstPeer.SyncPeer.Disconnect(DisconnectReason.DropWorstPeer, $"PEER REVIEW / {worstReason}");
            return 1;
        }

        public void SignalPeersChanged() => Interlocked.Exchange(ref _signal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .TrySetResult();

        private async Task ExecuteRefreshTask(RefreshTotalDiffTask refreshTotalDiffTask, CancellationToken token)
        {
            ISyncPeer syncPeer = refreshTotalDiffTask.SyncPeer;
            if (_logger.IsTrace) _logger.Trace($"Requesting head block info from {syncPeer.Node.ToString("s"):hide}");

            Task<BlockHeader?> getHeadHeaderTask = syncPeer.GetHeadBlockHeader(refreshTotalDiffTask.BlockHash ?? syncPeer.HeadHash, token);
            using CancellationTokenSource delaySource = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task delayTask = Task.Delay(Timeouts.Eth, delaySource.Token);
            Task firstToComplete = await Task.WhenAny(getHeadHeaderTask, delayTask);
            delaySource.Cancel();
            token.ThrowIfCancellationRequested();

            if (firstToComplete == delayTask)
            {
                ReportRefreshFailed(syncPeer, "timeout", new TimeoutException());
            }
            else if (firstToComplete.IsFaulted)
            {
                ReportRefreshFailed(syncPeer, "faulted", firstToComplete.Exception);
            }
            else if (firstToComplete.IsCanceled)
            {
                _stats.ReportSyncEvent(syncPeer.Node, syncPeer.IsInitialized ? NodeStatsEventType.SyncCancelled : NodeStatsEventType.SyncInitCancelled);
                token.ThrowIfCancellationRequested();
            }
            else
            {
                BlockHeader? header = getHeadHeaderTask.Result;
                if (header is null)
                {
                    ReportRefreshFailed(syncPeer, "null response");
                    return;
                }

                if (!HeaderValidator.ValidateHash(header))
                {
                    ReportRefreshFailed(syncPeer, "invalid header hash");
                    return;
                }

                if (_logger.IsTrace) _logger.Trace($"Received head block info from {syncPeer.Node?.ToString("c"):hide} with head block {header.ToString(BlockHeader.Format.Short)}");
                if (!syncPeer.IsInitialized) _stats.ReportSyncEvent(syncPeer.Node, NodeStatsEventType.SyncInitCompleted);

                if (_logger.IsTrace) _logger.Trace($"REFRESH Updating header of {syncPeer:hide} from {syncPeer.HeadNumber} to {header.Number}");

                UpdateSyncPeerHeadIfHeaderIsBetter(syncPeer, header);

                SignalPeersChanged();
            }
        }

        /// <summary>
        ///     This is an important operation for long lasting allocations.
        ///     For example the full sync tends to allocate the same peer for many minutes and we use this method to ensure that
        ///     a newly arriving better peer can replace a currently selected one.
        ///     Consider that there are some external changes (e.g. node stats values change based on the sync transfer rates)
        ///     which may not be controlled from inside here, hence we decide to monitor the potential upgrades in a loop.
        /// </summary>
        /// <exception cref="InvalidOperationException">Thrown if an irreplaceable allocation is being replaced by this method (internal implementation error).</exception>
        private void UpgradeAllocations()
        {
            DropUselessPeers();
            WakeUpPeerThatSleptEnough();
        }

        private void WakeUpPeerThatSleptEnough()
        {
            foreach (PeerInfo info in AllPeers)
            {
                info.TryToWakeUp(DateTime.UtcNow, _timeBeforeWakingShallowSleepingPeerUp);
            }
        }

        public void UpdateSyncPeerHeadIfHeaderIsBetter(ISyncPeer syncPeer, BlockHeader header)
        {
            if (_logger.IsTrace) _logger.Trace($"REFRESH Updating header of {syncPeer:hide} from {syncPeer.HeadNumber} to {header.Number}");
            BlockHeader? parent = _blockTree.FindParentHeader(header, BlockTreeLookupOptions.None);
            if (parent is not null && _blockInfoSkipList.GetTotalDifficulty(parent) is { IsZero: false } parentTotalDifficulty)
            {
                UInt256 newTotalDifficulty = parentTotalDifficulty + header.Difficulty;
                // For the peer's own head, the total difficulty derived from the locally known parent replaces the claimed one.
                bool shouldUpdatePeer = header.Hash == syncPeer.HeadHash
                    || _betterPeerStrategy.Compare((newTotalDifficulty, header.Number), syncPeer) >= 0;
                if (_logger.IsTrace) _logger.Trace($"REFRESH Updating header of {syncPeer:hide} from {syncPeer.HeadNumber} to {header.Number} based on totalDifficulty, shouldUpdatePeer {shouldUpdatePeer}, newTotalDifficulty: {newTotalDifficulty}, header.Difficulty: {header.Difficulty}, Parent total difficulty: {parentTotalDifficulty}");
                if (shouldUpdatePeer)
                {
                    syncPeer.TotalDifficulty = newTotalDifficulty;
                    syncPeer.HeadNumber = header.Number;
                    syncPeer.HeadHash = header.Hash!;
                    PeerRefreshed?.Invoke(this, new PeerHeadRefreshedEventArgs(syncPeer, header));
                }
            }
            else if (header.Hash == _blockTree.Genesis?.Hash && header.Hash == syncPeer.HeadHash)
            {
                syncPeer.TotalDifficulty = header.Difficulty;
                PeerRefreshed?.Invoke(this, new PeerHeadRefreshedEventArgs(syncPeer, header));
            }
            else if (header.Number > syncPeer.HeadNumber)
            {
                if (_logger.IsTrace) _logger.Trace($"REFRESH Updating header of {syncPeer:hide} from {syncPeer.HeadNumber} to {header.Number} based on headNumber");
                syncPeer.HeadNumber = header.Number;
                syncPeer.HeadHash = header.Hash!;
            }
            syncPeer.IsInitialized = true;
        }

        public void ReportRefreshFailed(ISyncPeer syncPeer, string reason, Exception? exception = null)
        {
            if (_logger.IsTrace) _logger.Trace($"Refresh failed reported: {syncPeer.Node?.ToString("c"):hide}, {reason:hide}, {exception:hide}");
            _stats.ReportSyncEvent(syncPeer.Node, syncPeer.IsInitialized ? NodeStatsEventType.SyncFailed : NodeStatsEventType.SyncInitFailed);

            // A faulted task hands over its failure wrapped in an AggregateException, so classify what it wraps.
            Exception? cause = exception is AggregateException aggregate ? aggregate.GetBaseException() : exception;
            if (cause is OperationCanceledException or TimeoutException)
            {
                // We don't want to disconnect on timeout. It could be that we are downloading from the peer, or we have some connection issue.
                if (_peers.TryGetValue(syncPeer.Node.Id, out PeerInfo? existing))
                {
                    ReportWeakPeer(existing, AllocationContexts.All);
                }
            }
            else
            {
                syncPeer.Disconnect(DisconnectReason.PeerRefreshFailed, $"refresh peer info fault - {reason}");
            }
        }

        private void UpdatePeerCountMetric(NodeClientType clientType, int delta) => Metrics.SyncPeers.AddOrUpdate(clientType, Math.Max(0, delta), (_, l) => l + delta);

        private class RefreshTotalDiffTask
        {
            public RefreshTotalDiffTask(ISyncPeer syncPeer) => SyncPeer = syncPeer;

            public RefreshTotalDiffTask(Hash256 blockHash, ISyncPeer syncPeer)
            {
                BlockHash = blockHash;
                SyncPeer = syncPeer;
            }

            public Hash256? BlockHash { get; }

            public ISyncPeer SyncPeer { get; }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_isStarted) return;
            _isStarted = false;
            _refreshLoopCancellation.Cancel();
            await (_refreshLoopTask ?? Task.CompletedTask);
            Parallel.ForEach(_peers, static p => { p.Value.SyncPeer.Disconnect(DisconnectReason.AppClosing, "App Close"); });

            _peerRefreshQueue.Writer.TryComplete();
            _refreshLoopCancellation.Dispose();
            _refreshLoopTask?.Dispose();
            _upgradeTimer?.Dispose();
        }
    }
}
