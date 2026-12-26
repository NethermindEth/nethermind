using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Extensions;
using Nethermind.Core.ServiceStopper;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Synchronization.Blocks;
using Nethermind.Synchronization.Peers;

namespace Nethermind.Synchronization.ParallelSync
{
    /// <summary>
    /// Chooses <see cref="Current"/> sync mode.
    /// </summary>
    /// <remarks>
    /// Does an update of <see cref="Current"/> sync mode every 1s. Announcing <see cref="Changed"/> that anyone can  subscribe too.
    /// Mostly <see cref="SyncFeed{T}"/> are listening to that update.
    ///
    /// New Beacon rules:
    /// * <see cref="SyncMode.BeaconHeaders"/> and Beacon Mode (<see cref="SyncMode.WaitingForBlock"/> from beacon node) are exclusive:
    ///     - Beacon modes have higher priority than conflicting modes.
    ///     - Their are enabled based on <see cref="IBeaconSyncStrategy.ShouldBeInBeaconHeaders"/> and <see cref="IBeaconSyncStrategy.ShouldBeInBeaconModeControl"/>.
    /// * When <see cref="ISyncConfig.FastSync"/> is enabled:
    ///     - Beacon modes are exclusive with <see cref="SyncMode.Full"/> and <see cref="SyncMode.StateNodes"/>.
    ///     - Beacon modes can run parallel with syncing old state (<see cref="SyncMode.FastHeaders"/>, <see cref="SyncMode.FastBlocks"/> (the default and always on) and <see cref="SyncMode.FastReceipts"/>).
    /// * When <see cref="ISyncConfig.FastSync"/> is disabled:
    ///     - Beacon modes are allied directly.
    ///     - If no Beacon mode is applied and we have good peers on the network we apply <see cref="SyncMode.Full"/>,.
    /// </remarks>
    public class MultiSyncModeSelector(
        ISyncProgressResolver syncProgressResolver,
        ISyncPeerPool syncPeerPool,
        ISyncConfig syncConfig,
        IBeaconSyncStrategy beaconSyncStrategy,
        IBetterPeerStrategy betterPeerStrategy,
        ILogManager logManager) : ISyncModeSelector
    {
        private readonly ISyncProgressResolver _syncProgressResolver = syncProgressResolver;
        private readonly ISyncPeerPool _syncPeerPool = syncPeerPool;
        private readonly ISyncConfig _syncConfig = syncConfig;
        private readonly IBeaconSyncStrategy _beaconSyncStrategy = beaconSyncStrategy;
        private readonly IBetterPeerStrategy _betterPeerStrategy = betterPeerStrategy;
        private readonly bool _needToWaitForHeaders = syncConfig.NeedToWaitForHeader;
        private readonly ILogger _logger = logManager.GetClassLogger<MultiSyncModeSelector>();
        private readonly Lock _modeLock = new();

        private volatile SyncMode _current = SyncMode.Disconnected;
        private EventHandler<SyncModeChangedEventArgs>? _changed;

        private bool FastSyncEnabled => _syncConfig.FastSync;
        private bool FastBodiesEnabled => FastSyncEnabled && _syncConfig.DownloadBodiesInFastSync;
        private bool FastReceiptsEnabled => FastSyncEnabled && _syncConfig.DownloadReceiptsInFastSync;
        private bool FastBlockAccessListsEnabled => FastSyncEnabled && _syncConfig.DownloadBlockAccessListsInFastSync;
        private bool FastBlocksHeadersFinished => !FastSyncEnabled || _syncProgressResolver.IsFastBlocksHeadersFinished();
        private bool FastBlocksBodiesFinished => !FastBodiesEnabled || _syncProgressResolver.IsFastBlocksBodiesFinished();
        private bool FastBlocksReceiptsFinished => !FastReceiptsEnabled || _syncProgressResolver.IsFastBlocksReceiptsFinished();
        private bool FastBlockAccessListsFinished => !FastBlockAccessListsEnabled || _syncProgressResolver.IsFastBlockAccessListsFinished();
        private bool NotNeedToWaitForHeaders => !_needToWaitForHeaders || FastBlocksHeadersFinished;
        private ulong TotalSyncLag => _syncConfig.StateMinDistanceFromHead + _syncConfig.HeaderStateDistance;

        private CancellationTokenSource? _cancellation = new();

        public event EventHandler<SyncModeChangedEventArgs>? Changed
        {
            add { lock (_modeLock) _changed += value; }
            remove { lock (_modeLock) _changed -= value; }
        }

        public SyncMode Current => _current;

        public async Task StartAsync()
        {
            CancellationToken cancellationToken = _cancellation?.Token ?? CancellationToken.None;
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(_syncConfig.MultiSyncModeSelectorLoopTimerMs));
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken))
                {
                    try
                    {
                        Update();
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        if (_logger.IsError) _logger.Error("Sync mode update failed", exception);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (_logger.IsInfo) _logger.Info("Sync mode selector stopped");
            }
        }

        public Task StopAsync() => _cancellation?.CancelAsync() ?? Task.CompletedTask;

        string IStoppableService.Description => "sync mode selector";

        public void Update()
        {
            SyncMode newModes;
            string reason = string.Empty;
            if (!_syncConfig.SynchronizationEnabled)
            {
                newModes = SyncMode.Disconnected;
                reason = "Synchronization Disabled";
            }
            else
            {
                bool inBeaconControl = _beaconSyncStrategy.ShouldBeInBeaconModeControl();
                bool useForwardPeerHead = FastSyncEnabled && !inBeaconControl && !_beaconSyncStrategy.MergeTransitionFinished;
                PeerHeads peers = ReloadDataFromPeers(useForwardPeerHead);
                // if there are no peers that we could use then we cannot sync
                if (peers.Number == 0 && peers.HighestWithoutDifficulty == 0)
                {
                    newModes = inBeaconControl ? SyncMode.WaitingForBlock : SyncMode.Disconnected;
                    reason = "No Useful Peers";
                }
                // to avoid expensive checks we make this simple check at the beginning
                else
                {
                    // Throws when the progress pointers stay misaligned. The loop in StartAsync logs it and keeps the current mode.
                    Snapshot best = EnsureSnapshot(peers, inBeaconControl);
                    best.IsInBeaconHeaders = ShouldBeInBeaconHeaders();

                    if (!FastSyncEnabled)
                    {
                        best.IsInWaitingForBlock = ShouldBeInWaitingForBlockMode(best);

                        if (best.IsInWaitingForBlock)
                        {
                            newModes = SyncMode.WaitingForBlock;
                        }
                        else if (best.IsInBeaconHeaders)
                        {
                            newModes = SyncMode.BeaconHeaders;
                        }
                        else
                        {
                            if (ShouldBeInFullSyncModeInArchiveMode(best))
                            {
                                newModes = SyncMode.Full;
                            }
                            else
                            {
                                newModes = SyncMode.Disconnected;
                                reason = "No Useful Peers";
                            }
                        }
                    }
                    else
                    {
                        best.IsInStateSync = ShouldBeInStateSyncMode(best);
                        best.IsInFastHeaders = ShouldBeInFastHeadersMode(best);
                        best.IsInFastBodies = ShouldBeInFastBodiesMode(best);
                        best.IsInFastReceipts = ShouldBeInFastReceiptsMode(best);
                        best.IsInFastBlockAccessLists = ShouldBeInFastBlockAccessListsMode(best);
                        best.IsInFullSync = ShouldBeInFullSyncMode(best);
                        best.IsInDisconnected = ShouldBeInDisconnectedMode(best);
                        best.IsInWaitingForBlock = ShouldBeInWaitingForBlockMode(best);
                        if (_logger.IsTrace) _logger.Trace($"Snapshot: {BuildStateStringDebug(best)}");

                        newModes = SyncMode.None;
                        CheckAddFlag(best.IsInBeaconHeaders, SyncMode.BeaconHeaders, ref newModes);
                        CheckAddFlag(best.IsInFastHeaders, SyncMode.FastHeaders, ref newModes);
                        CheckAddFlag(best.IsInFastBodies, SyncMode.FastBodies, ref newModes);
                        CheckAddFlag(best.IsInFastReceipts, SyncMode.FastReceipts, ref newModes);
                        CheckAddFlag(best.IsInFastBlockAccessLists, SyncMode.FastBlockAccessLists, ref newModes);
                        CheckAddFlag(best.IsInFullSync, SyncMode.Full, ref newModes);
                        CheckAddFlag(best.IsInStateSync, SyncMode.StateNodes, ref newModes);
                        CheckAddFlag(best.IsInDisconnected, SyncMode.Disconnected, ref newModes);
                        CheckAddFlag(best.IsInWaitingForBlock, SyncMode.WaitingForBlock, ref newModes);
                        SyncMode current = Current;
                        if (IsTheModeSwitchWorthMentioning(current, newModes))
                        {
                            if (_logger.IsInfo)
                                _logger.Info($"Changing sync {current.ToFlagsString()} to {newModes.ToFlagsString()} at {BuildStateString(best)}");
                        }
                    }

                }
            }

            UpdateSyncModes(newModes, reason);
        }

        private static void CheckAddFlag(in bool flag, SyncMode mode, ref SyncMode resultMode)
        {
            if (flag)
            {
                resultMode |= mode;
            }
        }

        private bool IsTheModeSwitchWorthMentioning(SyncMode current, SyncMode newModes) => newModes != current &&
                   (_logger.IsDebug ||
                   (newModes != SyncMode.WaitingForBlock || current != SyncMode.Full) &&
                   (newModes != SyncMode.Full || current != SyncMode.WaitingForBlock));

        private void UpdateSyncModes(SyncMode newModes, string? reason = null)
        {
            if (_logger.IsTrace)
            {
                _logger.Trace($"Changing state to {newModes.ToFlagsString()} | {reason}");
            }

            SyncMode previous = Current;

            SyncModeChangedEventArgs args = new(previous, newModes);

            EventHandler<SyncModeChangedEventArgs>? changed;
            lock (_modeLock)
            {
                _current = newModes;
                changed = _changed;
            }

            changed?.Invoke(this, args);
        }

        /// <summary>
        /// We display the state in the most likely ascending order
        /// </summary>
        /// <param name="best">Snapshot of the best known states</param>
        /// <returns>A string describing the state of sync</returns>
        private static string BuildStateString(Snapshot best) =>
            $"pivot: {best.PivotNumber} | header: {best.Header} | target: {best.TargetBlock} | peer: {best.Peer.Block} | state: {best.State}";

        private static string BuildStateStringDebug(Snapshot best) =>
            $"processed: {best.Processed} | state: {best.State} | block: {best.Block} | header: {best.Header} | chain difficulty: {best.ChainDifficulty} | target block: {best.TargetBlock} | peer block: {best.Peer.Block} | peer total difficulty: {best.Peer.TotalDifficulty}";

        private bool ShouldBeInWaitingForBlockMode(Snapshot best)
        {
            bool inBeaconControl = best.IsInBeaconControl;
            bool notInBeaconHeaders = !best.IsInBeaconHeaders;
            bool noDesiredPeerKnown = !AnyDesiredPeerKnown(best);
            bool postPivotPeerAvailable = best.AnyPostPivotPeerKnown;
            bool hasFastSyncBeenActive = best.Header >= best.PivotNumber;
            bool notInStateSync = !best.IsInStateSync;

            bool result = inBeaconControl ||
                          (notInBeaconHeaders &&
                           noDesiredPeerKnown &&
                           postPivotPeerAvailable &&
                           hasFastSyncBeenActive &&
                           notInStateSync);

            if (_logger.IsTrace)
            {
                LogDetailedSyncModeChecks("WAITING FOR BLOCK",
                    (nameof(inBeaconControl), inBeaconControl),
                    (nameof(notInBeaconHeaders), notInBeaconHeaders),
                    (nameof(noDesiredPeerKnown), noDesiredPeerKnown),
                    (nameof(postPivotPeerAvailable), postPivotPeerAvailable),
                    (nameof(hasFastSyncBeenActive), hasFastSyncBeenActive),
                    (nameof(notInStateSync), notInStateSync));
            }

            return result;
        }

        private bool ShouldBeInBeaconHeaders()
        {
            bool shouldBeInBeaconHeaders = _beaconSyncStrategy.ShouldBeInBeaconHeaders();

            if (_logger.IsTrace)
            {
                LogDetailedSyncModeChecks("BEACON HEADERS",
                    (nameof(shouldBeInBeaconHeaders), shouldBeInBeaconHeaders));
            }

            return shouldBeInBeaconHeaders;
        }

        private bool ShouldBeInFullSyncMode(Snapshot best) =>
            best.IsInStateSync ? ShouldInsertBlocks(best) : ShouldProcessBlocks(best);

        private bool ShouldInsertBlocks(Snapshot best)
        {
            // We stop `FastSyncLag` block before the highest known block in case the highest known block is non-canon
            // and we need to sync away from it.
            // Note: its ok if target block height is not accurate as long as full sync downloader does not stop
            //  earlier than this condition below which would cause a hang.
            bool notReachedFullSyncTransition = best.TargetBlock > best.Header && best.TargetBlock - best.Header > TotalSyncLag;

            if (_logger.IsTrace)
            {
                LogDetailedSyncModeChecks("FULL (INSERT)",
                    (nameof(notReachedFullSyncTransition), notReachedFullSyncTransition));
            }

            return notReachedFullSyncTransition;
        }

        private bool ShouldProcessBlocks(Snapshot best)
        {
            bool notInBeaconModes = !best.IsInAnyBeaconMode;
            bool postPivotPeerAvailable = best.AnyPostPivotPeerKnown;

            // Shared with full sync archive
            bool desiredPeerKnown = AnyDesiredPeerKnown(best);

            // Full sync specific
            bool hasFastSyncBeenActive = best.Header >= best.PivotNumber;
            bool stateDownloaded = best.StateDownloaded;
            bool notNeedToWaitForHeaders = NotNeedToWaitForHeaders;

            bool result = notInBeaconModes &&
                          desiredPeerKnown &&
                          postPivotPeerAvailable &&
                          hasFastSyncBeenActive &&
                          stateDownloaded &&
                          notNeedToWaitForHeaders;

            if (_logger.IsTrace)
            {
                LogDetailedSyncModeChecks("FULL",
                    (nameof(notInBeaconModes), notInBeaconModes),
                    (nameof(desiredPeerKnown), desiredPeerKnown),
                    (nameof(postPivotPeerAvailable), postPivotPeerAvailable),
                    (nameof(hasFastSyncBeenActive), hasFastSyncBeenActive),
                    (nameof(stateDownloaded), stateDownloaded),
                    (nameof(notNeedToWaitForHeaders), notNeedToWaitForHeaders));
            }

            return result;
        }

        private bool ShouldBeInFullSyncModeInArchiveMode(Snapshot best)
        {
            bool notInBeaconModes = !best.IsInAnyBeaconMode;
            bool desiredPeerKnown = AnyDesiredPeerKnown(best);

            bool result = notInBeaconModes &&
                          desiredPeerKnown;

            if (_logger.IsTrace)
            {
                LogDetailedSyncModeChecks("FULL",
                    (nameof(notInBeaconModes), notInBeaconModes),
                    (nameof(desiredPeerKnown), desiredPeerKnown));
            }

            return result;
        }

        // ReSharper disable once UnusedParameter.Local
        private bool ShouldBeInFastHeadersMode(Snapshot best)
        {
            bool fastBlocksHeadersNotFinished = !FastBlocksHeadersFinished;

            if (_logger.IsTrace)
            {
                LogDetailedSyncModeChecks("HEADERS",
                    (nameof(fastBlocksHeadersNotFinished), fastBlocksHeadersNotFinished));
            }

            // this is really the only condition - fast blocks headers can always run if there are peers until it is done
            // also fast blocks headers can run in parallel with all other sync modes
            return fastBlocksHeadersNotFinished;
        }

        private bool ShouldBeInFastBodiesMode(Snapshot best)
        {
            bool fastBodiesNotFinished = !FastBlocksBodiesFinished;
            bool fastHeadersFinished = FastBlocksHeadersFinished;
            bool notInStateSync = !best.IsInStateSync;
            bool stateSyncFinished = best.StateDownloaded;

            // fast blocks bodies can run if there are peers until it is done
            // fast blocks bodies can run in parallel with full sync when headers are finished
            bool result = fastBodiesNotFinished && fastHeadersFinished && notInStateSync && stateSyncFinished;

            if (_logger.IsTrace)
            {
                LogDetailedSyncModeChecks("BODIES",
                    (nameof(fastBodiesNotFinished), fastBodiesNotFinished),
                    (nameof(fastHeadersFinished), fastHeadersFinished),
                    (nameof(notInStateSync), notInStateSync),
                    (nameof(stateSyncFinished), stateSyncFinished));
            }

            return result;
        }

        private bool ShouldBeInFastReceiptsMode(Snapshot best)
        {
            bool fastReceiptsNotFinished = !FastBlocksReceiptsFinished;
            bool fastBodiesFinished = FastBlocksBodiesFinished;
            bool notInStateSync = !best.IsInStateSync;
            bool stateSyncFinished = best.StateDownloaded;

            // fast blocks receipts can run if there are peers until it is done
            // fast blocks receipts can run in parallel with full sync when bodies are finished
            bool result = fastReceiptsNotFinished && fastBodiesFinished && notInStateSync && stateSyncFinished;

            if (_logger.IsTrace)
            {
                LogDetailedSyncModeChecks("RECEIPTS",
                    (nameof(fastReceiptsNotFinished), fastReceiptsNotFinished),
                    (nameof(fastBodiesFinished), fastBodiesFinished),
                    (nameof(notInStateSync), notInStateSync),
                    (nameof(stateSyncFinished), stateSyncFinished));
            }

            // fast blocks receipts can run if there are peers until it is done
            // fast blocks receipts can run in parallel with full sync when bodies are finished
            return result;
        }

        private bool ShouldBeInFastBlockAccessListsMode(Snapshot best)
        {
            bool fastBlockAccessListsNotFinished = !FastBlockAccessListsFinished;
            bool fastHeadersFinished = FastBlocksHeadersFinished;
            bool notInStateSync = !best.IsInStateSync;
            bool stateSyncFinished = best.StateDownloaded;

            // fast blocks access lists can run if there are peers until it is done
            // fast blocks access lists can run in parallel with full sync when headers and state are finished
            bool result = fastBlockAccessListsNotFinished && fastHeadersFinished && notInStateSync && stateSyncFinished;

            if (_logger.IsTrace)
            {
                LogDetailedSyncModeChecks("BLOCK_ACCESS_LISTS",
                    (nameof(fastBlockAccessListsNotFinished), fastBlockAccessListsNotFinished),
                    (nameof(fastHeadersFinished), fastHeadersFinished),
                    (nameof(notInStateSync), notInStateSync),
                    (nameof(stateSyncFinished), stateSyncFinished));
            }

            return result;
        }

        private static bool ShouldBeInDisconnectedMode(Snapshot best) =>
                !best.IsInFastBodies &&
                !best.IsInFastHeaders &&
                !best.IsInFastReceipts &&
                !best.IsInFastBlockAccessLists &&
                !best.IsInFullSync &&
                !best.IsInStateSync &&
                // maybe some more sophisticated heuristic?
                (best.Peer.TotalDifficulty ?? UInt256.Zero).IsZero &&
                best.Peer.Block == 0;

        private bool ShouldBeInStateSyncMode(Snapshot best)
        {
            bool fastSyncEnabled = FastSyncEnabled;
            bool notInBeaconModes = !best.IsInAnyBeaconMode;
            // do not start until at least one header is downloaded or blocks would be downloaded from zero
            // we are fine to start from zero if we do not use fast blocks
            bool hasHeaderToStartFrom = best.PivotNumber == 0 || best.Header != 0;
            ulong pivotNumber = best.PivotNumber;
            bool hasAnyPostPivotPeer = best.AnyPostPivotPeerKnown || (_syncConfig.StaticSnapPivot &&
                best.HighestInitializedPeerHead != 0 && best.HighestInitializedPeerHead >= pivotNumber);
            bool notNeedToWaitForHeaders = NotNeedToWaitForHeaders;

            // Long range catch-up (switching back to fast/state sync when far behind) was removed.
            // Replaying blocks in full sync is faster and doesn't depend on snap endpoints.
            // State sync now only activates during initial sync when state was never downloaded.
            bool stateNotDownloadedYet = !best.StateDownloaded;

            bool result = fastSyncEnabled &&
                          notInBeaconModes &&
                          hasHeaderToStartFrom &&
                          hasAnyPostPivotPeer &&
                          stateNotDownloadedYet &&
                          notNeedToWaitForHeaders;

            if (_logger.IsTrace)
            {
                LogDetailedSyncModeChecks("STATE",
                    (nameof(fastSyncEnabled), fastSyncEnabled),
                    (nameof(notInBeaconModes), notInBeaconModes),
                    (nameof(hasHeaderToStartFrom), hasHeaderToStartFrom),
                    (nameof(hasAnyPostPivotPeer), hasAnyPostPivotPeer),
                    (nameof(stateNotDownloadedYet), stateNotDownloadedYet),
                    (nameof(notNeedToWaitForHeaders), notNeedToWaitForHeaders));
            }

            return result;
        }

        private bool AnyDesiredPeerKnown(Snapshot best)
        {
            if (_betterPeerStrategy.IsDesiredPeer((best.Peer.TotalDifficulty, best.Peer.Block), (best.ChainDifficulty, best.Header)))
                return true;
            if (best.IsInAnyBeaconMode || _beaconSyncStrategy.MergeTransitionFinished
                || !_betterPeerStrategy.IsLowerThanTerminalTotalDifficulty(best.ChainDifficulty)) return false;
            foreach (PeerInfo peer in _syncPeerPool.InitializedPeers)
            {
                if (peer.TotalDifficulty is not null && peer.KnownHeadNumber is { } known && peer.HeadNumber > known
                    && !peer.HasNoProgress(AllocationContexts.ForwardHeader)) return true;
            }
            return false;
        }

        private readonly record struct PeerHeads(UInt256? Difficulty, ulong Number, ulong HighestWithoutDifficulty,
            ulong? ForwardHead, ulong HighestInitializedHead);

        private PeerHeads ReloadDataFromPeers(bool useForwardPeerHead)
        {
            UInt256? maxPeerDifficulty = null;
            ulong number = 0;
            ulong highestWithoutDifficulty = 0;
            ulong highestForwardHead = 0;
            ulong highestInitializedHead = 0;
            UInt256? localHeaderDifficulty = useForwardPeerHead ? _syncProgressResolver.BestHeaderDifficulty : null;
            IEnumerable<PeerInfo> peers = _syncPeerPool.InitializedPeers;
            bool hasResponsivePeer = peers.Any(static peer => peer.HeadNumber != 0 && !peer.HasNoProgress(AllocationContexts.ForwardHeader));

            foreach (PeerInfo peer in peers)
            {
                ulong peerHead = peer.HeadNumber;
                highestInitializedHead = Math.Max(highestInitializedHead, peerHead);
                if (hasResponsivePeer && peer.HasNoProgress(AllocationContexts.ForwardHeader)) continue;
                if (peerHead == 0) continue;
                if (useForwardPeerHead && PowForwardHeaderProvider.IsForwardPeerEligible(peer, localHeaderDifficulty, _syncConfig.StateMinDistanceFromHead))
                    highestForwardHead = Math.Max(highestForwardHead, peerHead);
                if (peer.TotalDifficulty is not { } peerTD)
                {
                    highestWithoutDifficulty = Math.Max(highestWithoutDifficulty, peerHead);
                    continue;
                }

                UInt256 currentMax = maxPeerDifficulty ?? UInt256.Zero;
                if (_betterPeerStrategy.Compare((currentMax, number), (peerTD, peerHead)) >= 0) continue;

                // we don't trust parity TotalDifficulty, so we are checking if we know the hash and get our total difficulty
                UInt256? knownTotalDifficulty = peer.HeadHash is { } headHash ? _syncProgressResolver.GetTotalDifficulty(headHash) : null;
                UInt256 realTotalDifficulty = knownTotalDifficulty ?? peerTD;

                // during the beacon header sync our realTotalDifficulty could be 0. We're using peer.TotalDifficulty in this case
                realTotalDifficulty = realTotalDifficulty == 0 ? peerTD : realTotalDifficulty;

                bool isRealPeerBetterThanCurrentMax = _betterPeerStrategy.Compare((currentMax, number), (realTotalDifficulty, peerHead)) < 0;

                if (isRealPeerBetterThanCurrentMax)
                {
                    maxPeerDifficulty = realTotalDifficulty;
                    number = peerHead;
                }
            }

            return new PeerHeads(maxPeerDifficulty, number, highestWithoutDifficulty,
                useForwardPeerHead ? highestForwardHead : null, highestInitializedHead);
        }

        public void Dispose() => CancellationTokenExtensions.CancelDisposeAndClear(ref _cancellation);

        private Snapshot EnsureSnapshot(in PeerHeads peers, bool inBeaconControl)
        {
            // need to find them in the reversed order otherwise we may fall behind the processing
            // and think that we have an invalid snapshot
            Snapshot best = TakeSnapshot(peers, inBeaconControl);

            // A pre-merge reorg to a shorter, heavier branch lowers the best header between the reads.
            // Recalculating then would reset the pointers by number, back onto the lighter branch.
            if (IsSnapshotInvalid(best))
            {
                best = TakeSnapshot(peers, inBeaconControl);
            }

            if (IsSnapshotInvalid(best))
            {
                string stateString = BuildStateStringDebug(best);
                if (_logger.IsWarn) _logger.Warn($"Invalid snapshot calculation: {stateString}. Recalculating progress pointers...");
                _syncProgressResolver.RecalculateProgressPointers();
                best = TakeSnapshot(peers, inBeaconControl);
                if (IsSnapshotInvalid(best))
                {
                    string recalculatedSnapshot = BuildStateStringDebug(best);
                    string errorMessage = $"Cannot recalculate snapshot progress. Invalid snapshot calculation: {recalculatedSnapshot}";
                    if (_logger.IsError) _logger.Error(errorMessage);
                    throw new InvalidAsynchronousStateException(errorMessage);
                }
            }

            return best;
        }

        private Snapshot TakeSnapshot(in PeerHeads peers, bool inBeaconControl)
        {
            // need to find them in the reversed order otherwise we may fall behind the processing
            // and think that we have an invalid snapshot
            ulong processed = _syncProgressResolver.FindBestProcessedBlock();
            ulong state = _syncProgressResolver.FindBestFullState();
            ulong block = _syncProgressResolver.FindBestFullBlock();
            ulong header = _syncProgressResolver.FindBestHeader();
            UInt256 chainDifficulty = _syncProgressResolver.ChainDifficulty;
            ulong pivotNumber = _syncProgressResolver.SyncPivot.BlockNumber;
            if (state > header)
            {
                if (_logger.IsDebug) _logger.Debug($"Best full state {state} is ahead of best header {header}; clamping for sync mode selection.");
                state = header;
            }

            UInt256? peerDifficulty = peers.Difficulty;
            ulong peerBlock = peers.Number;
            if (peers.HighestWithoutDifficulty > 0)
            {
                (UInt256? TotalDifficulty, ulong Number) unknown = (null, peers.HighestWithoutDifficulty);
                (UInt256? TotalDifficulty, ulong Number) known = (peerDifficulty, peerBlock);
                bool preferUnknown = peerBlock == 0;
                if (!preferUnknown)
                {
                    bool knownDesired = _betterPeerStrategy.IsDesiredPeer(known, (chainDifficulty, header));
                    bool unknownDesired = _betterPeerStrategy.IsDesiredPeer(unknown, (chainDifficulty, header));
                    preferUnknown = knownDesired == unknownDesired ? _betterPeerStrategy.Compare(known, unknown) < 0 : unknownDesired;
                }

                if (preferUnknown)
                {
                    peerDifficulty = null;
                    peerBlock = peers.HighestWithoutDifficulty;
                }
            }

            // During the initial pre-merge download, use available height for the mode decision.
            // The downloader still selects and validates competing branches by total difficulty.
            ulong availablePeerHead = state < pivotNumber ? peers.ForwardHead ?? peerBlock : peerBlock;
            ulong targetBlock = _beaconSyncStrategy.GetTargetBlockHeight() ?? availablePeerHead;
            return new Snapshot(processed, state, block, header, chainDifficulty, peerBlock, peerDifficulty, inBeaconControl,
                targetBlock, pivotNumber, availablePeerHead, peers.HighestInitializedHead);
        }

        private static bool IsSnapshotInvalid(Snapshot best) =>
            // ulong.MaxValue is FindBestProcessedBlock's "no Head yet" sentinel.
            best.Processed == ulong.MaxValue
            // best header is at least equal to the best full block
            || best.Block > best.Header
            // we cannot download state for an unknown header
            || best.State > best.Header
            // we can only process blocks for which we have full body
            || best.Processed > best.Block;

        private void LogDetailedSyncModeChecks(string syncType, params (string Name, bool IsSatisfied)[] checks)
        {
            List<string> matched = [];
            List<string> failed = [];

            foreach ((string name, bool isSatisfied) in checks)
            {
                if (isSatisfied)
                {
                    matched.Add(name);
                }
                else
                {
                    failed.Add(name);
                }
            }

            bool result = checks.All(static c => c.IsSatisfied);
            string text = $"{(result ? " * " : "   ")}{syncType,-20}: yes({string.Join(", ", matched)}), no({string.Join(", ", failed)})";
            _logger.Trace(text);
        }

        private ref struct Snapshot
        {
            public Snapshot(
                ulong processed,
                ulong state,
                ulong block,
                ulong header,
                UInt256 chainDifficulty,
                ulong peerBlock,
                scoped in UInt256? peerDifficulty,
                bool isInBeaconControl,
                ulong targetBlock,
                ulong pivotNumber,
                ulong availablePeerHead,
                ulong highestInitializedPeerHead
            )
            {
                Processed = processed;
                State = state;
                Block = block;
                Header = header;
                ChainDifficulty = chainDifficulty;
                Peer = (peerDifficulty, peerBlock);
                IsInBeaconControl = isInBeaconControl;
                TargetBlock = targetBlock;
                PivotNumber = pivotNumber;
                AvailablePeerHead = availablePeerHead;
                HighestInitializedPeerHead = highestInitializedPeerHead;

                IsInWaitingForBlock = IsInDisconnected = IsInFastReceipts = IsInFastBlockAccessLists = IsInFastBodies = IsInFastHeaders
                    = IsInFullSync = IsInStateSync = IsInBeaconHeaders = false;
            }

            public bool IsInFastHeaders { get; set; }
            public bool IsInFastBodies { get; set; }
            public bool IsInFastReceipts { get; set; }
            public bool IsInFastBlockAccessLists { get; set; }
            public bool IsInStateSync { get; set; }
            public bool IsInFullSync { get; set; }
            public bool IsInDisconnected { get; set; }
            public bool IsInWaitingForBlock { get; set; }
            public bool IsInBeaconHeaders { get; set; }
            public bool IsInBeaconControl { get; }
            public readonly bool IsInAnyBeaconMode => IsInBeaconHeaders || IsInBeaconControl;
            public readonly bool StateDownloaded => State >= PivotNumber;
            public readonly bool AnyPostPivotPeerKnown => AvailablePeerHead > PivotNumber;
            public ulong AvailablePeerHead { get; }
            public ulong HighestInitializedPeerHead { get; }

            /// <summary>
            /// Best block that has been processed
            /// </summary>
            public ulong Processed { get; }

            /// <summary>
            /// Best full block state in the state trie (may not be processed if we just finished state trie download)
            /// </summary>
            public ulong State { get; }

            /// <summary>
            /// Best block body
            /// </summary>
            public ulong Block { get; }

            /// <summary>
            /// Best block header - may be missing body if we just insert headers
            /// </summary>
            public ulong Header { get; }

            /// <summary>
            /// The available peer height for pre-merge sync, or the consensus layer target for post-merge sync.
            /// </summary>
            public ulong TargetBlock { get; }

            /// <summary>
            /// Current difficulty of the chain
            /// </summary>
            public UInt256 ChainDifficulty { get; }

            /// <summary>
            /// Best peer block - this is what other peers are advertising - it may be lower than our best block if we get disconnected from best peers
            /// </summary>
            public (UInt256? TotalDifficulty, ulong Block) Peer { get; }

            public ulong PivotNumber { get; }

        }
    }
}
