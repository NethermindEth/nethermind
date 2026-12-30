// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Reporting;
using Nethermind.Synchronization.SnapSync;

namespace Nethermind.Synchronization.FastSync;

public class StateSyncRunner(
    ISnapSyncRunner snapSyncRunner,
    ISnapTrieFactory snapTrieFactory,
    IBalHealing balHealing,
    StateHealingStrategy healingStrategy,
    BalFetcher balFetcher,
    IStateSyncPivot stateSyncPivot,
    IBlockTree blockTree,
    TreeSync treeSync,
    SimpleDispatcher<StateSyncBatch> stateSyncDispatcher,
    ISyncConfig syncConfig,
    ISyncModeSelector syncModeSelector,
    ISyncProgressResolver syncProgressResolver,
    IFullStateFinder fullStateFinder,
    IBeaconSyncStrategy beaconSyncStrategy,
    ISyncPeerPool syncPeerPool,
    ITimestamper timestamper,
    [KeyFilter(DbNames.State)] ITunableDb? stateDb,
    [KeyFilter(DbNames.Code)] ITunableDb? codeDb,
    ISyncReport syncReport,
    ILogManager logManager) : IStateSyncRunner
{
    public StateSyncRunner(
        ISnapSyncRunner snapSyncRunner,
        ISnapTrieFactory snapTrieFactory,
        IBalHealing balHealing,
        StateHealingStrategy healingStrategy,
        BalFetcher balFetcher,
        IStateSyncPivot stateSyncPivot,
        IBlockTree blockTree,
        TreeSync treeSync,
        SimpleDispatcher<StateSyncBatch> stateSyncDispatcher,
        ISyncConfig syncConfig,
        ISyncModeSelector syncModeSelector,
        ISyncProgressResolver syncProgressResolver,
        IFullStateFinder fullStateFinder,
        IBeaconSyncStrategy beaconSyncStrategy,
        ISyncPeerPool syncPeerPool,
        ITimestamper timestamper,
        [KeyFilter(DbNames.State)] ITunableDb? stateDb,
        [KeyFilter(DbNames.Code)] ITunableDb? codeDb,
        ISyncReport syncReport,
        ILogManager logManager,
        IVerifyTrieStarter? verifyTrieStarter = null)
        : this(
            snapSyncRunner,
            snapTrieFactory,
            balHealing,
            healingStrategy,
            balFetcher,
            stateSyncPivot,
            blockTree,
            treeSync,
            stateSyncDispatcher,
            syncConfig,
            syncModeSelector,
            syncProgressResolver,
            fullStateFinder,
            beaconSyncStrategy,
            syncPeerPool,
            timestamper,
            stateDb,
            codeDb,
            syncReport,
            logManager) => _ = verifyTrieStarter;

    /// <summary>The oldest checkpoint anchor a snap sync resumes from; an older checkpoint is discarded and the sync starts over.</summary>
    /// <remarks>
    /// The ranges a resumed sync keeps are as old as its anchor, so the longer a node was offline, the more healing has
    /// to repair, while resuming saves at most one range phase. A day also stays well inside the minimum BAL retention
    /// (about 63 days on mainnet), past which peers need not serve the block access lists BAL healing replays from the anchor.
    /// </remarks>
    private static readonly TimeSpan MaxResumedAnchorAge = TimeSpan.FromDays(1);

    /// <summary>How many more blocks the headers can fall behind before state sync waits for them.</summary>
    private const ulong StickyStateNodesDelta = 32;

    private readonly ILogger _logger = logManager.GetClassLogger<StateSyncRunner>();
    internal TimeProvider PrecursorTimeProvider { get; set; } = TimeProvider.System;

    public async Task Run(CancellationToken token)
    {
        try
        {
            if (syncProgressResolver.FindBestFullState() != 0)
            {
                if (_logger.IsInfo) _logger.Info("State sync unnecessary - already have state.");
                return;
            }

            await StateSyncPrecursorWait(token);
            TuneStateDb(syncConfig.TuneDbMode);

            try
            {
                if (syncConfig.SnapSync)
                {
                    BlockHeader firstPivot = GetResumedAnchor() ?? await WaitForStateSyncPivot(token);
                    healingStrategy.SetPivot(firstPivot);

                    if (healingStrategy.CanBalHeal)
                    {
                        await RunSnapSyncWithBalHealing(firstPivot, token);
                    }
                    else
                    {
                        await RunSnapSync(token);
                        DeleteCheckpointBeforeHealing(token);
                    }
                }

                if (!healingStrategy.CanBalHeal)
                    await RunStateSyncRounds(token);

                if (syncConfig.StaticSnapPivot && _logger.IsInfo)
                    _logger.Info($"StaticSnapPivot: state sync complete at block {syncConfig.PivotNumber} - node is idle (no further sync without a consensus client). Set Sync.ExitOnSynced=true to exit on completion.");
            }
            finally
            {
                // Skip on shutdown so we don't touch DBs that may already be disposed.
                if (!token.IsCancellationRequested) TuneStateDb(ITunableDb.TuneType.Default);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Clean shutdown — swallow so Synchronizer doesn't log "State sync failed".
        }
        finally
        {
            SetPhase(SyncStatus.None);
        }
    }

    private void SetPhase(SyncStatus phase) => syncReport.SetSyncStatus(SyncStatus.StateSync, phase);

    private async Task<BlockHeader> WaitForStateSyncPivot(CancellationToken token)
    {
        SetPhase(SyncStatus.StateWaiting);
        BlockHeader? pivot = stateSyncPivot.GetPivotHeader();
        while (pivot is null)
        {
            ThrowIfPivotInvalid();
            await Task.Delay(1000, token);
            pivot = stateSyncPivot.GetPivotHeader();
        }

        ThrowIfPivotInvalid();
        return pivot;
    }

    /// <summary>Returns the pivot the downloaded state of a resumed snap sync starts from, or <c>null</c> when there is none to resume.</summary>
    /// <remarks>
    /// Healing with block access lists replays from the first pivot, and a resumed sync keeps ranges downloaded at the
    /// pivots of the earlier run, so it has to replay from where those started. A checkpoint whose anchor is no longer
    /// canonical, is not a pivot the sync pivot allows any more, or is older than <see cref="MaxResumedAnchorAge"/>, is
    /// deleted so that the snap sync starts over.
    /// </remarks>
    internal BlockHeader? GetResumedAnchor()
    {
        if (!syncConfig.SnapResume || snapTrieFactory.LoadCheckpoint() is not { } checkpoint) return null;

        BlockHeader? anchor = blockTree.FindHeader(checkpoint.AnchorHash, BlockTreeLookupOptions.None, checkpoint.AnchorNumber);
        ulong syncPivot = blockTree.SyncPivot.BlockNumber;
        bool allowedBySyncPivot = syncConfig.StaticSnapPivot
            ? anchor?.Number == syncPivot
            : anchor is not null && (anchor.Number > syncPivot || anchor.Number == syncPivot && stateSyncPivot.CanResumeAtSyncPivot(anchor));
        if (anchor is not null && allowedBySyncPivot && blockTree.IsMainChain(anchor))
        {
            TimeSpan age = TimeSpan.FromSeconds(timestamper.UnixTime.Seconds.SaturatingSub(anchor.Timestamp));
            if (syncConfig.StaticSnapPivot || age <= MaxResumedAnchorAge)
            {
                if (RangePivotsAreCanonical(checkpoint)) return anchor;
            }
            else if (_logger.IsWarn)
            {
                _logger.Warn($"Not resuming the snap sync: its checkpoint starts from block {anchor.Number} ({anchor.Hash}), {age.TotalHours:N0} hours ago, past the {MaxResumedAnchorAge.TotalHours:N0} hours a resumed sync may start from.");
            }
        }
        else if (_logger.IsWarn)
        {
            _logger.Warn($"Not resuming the snap sync: its checkpoint starts from block {checkpoint.AnchorNumber} ({checkpoint.AnchorHash}), which is no longer a usable pivot.");
        }

        snapTrieFactory.SaveCheckpoint(null);
        return null;
    }

    private bool RangePivotsAreCanonical(SnapCheckpoint checkpoint)
    {
        foreach ((ulong number, Hash256 hash) in checkpoint.RangePivots)
        {
            if (hash == checkpoint.AnchorHash) continue;
            BlockHeader? pivot = blockTree.FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, number);
            if (pivot is not null && blockTree.IsMainChain(pivot)) continue;

            if (_logger.IsWarn) _logger.Warn($"Not resuming the snap sync: block {number} ({hash}) supplied ranges and is no longer canonical.");
            return false;
        }

        return true;
    }

    private async Task RunSnapSync(CancellationToken token)
    {
        await WaitForSnapSyncDispatch(token);
        token.ThrowIfCancellationRequested();
        ThrowIfPivotInvalid();
        if (_logger.IsInfo) _logger.Info("Starting snap sync.");
        SetPhase(SyncStatus.SnapRanges);
        await snapSyncRunner.Run(token);
        ThrowIfPivotInvalid();
        if (_logger.IsInfo) _logger.Info("Snap sync completed.");
    }

    private async Task WaitForSnapSyncDispatch(CancellationToken token)
    {
        // Static pivots intentionally keep the existing dispatch behavior and do not require a live StateNodes mode.
        if (syncConfig.StaticSnapPivot)
        {
            token.ThrowIfCancellationRequested();
            return;
        }

        // The mode can drop after the lag window was satisfied, and StateNodes alone does not say that the headers are
        // close to the head, so both are checked again before handing control to the snap runner, including on
        // BAL-healing retries that enter here directly.
        do
        {
            await StateSyncPrecursorWait(token);
            token.ThrowIfCancellationRequested();
        } while ((syncModeSelector.Current & SyncMode.StateNodes) == 0);
    }

    /// <remarks>
    /// A deep reorg orphans the synced state, so it is discarded and synced again from a canonical pivot. So is state that
    /// healing fails on, but only once: a sync started over that fails again throws rather than downloading the state
    /// for ever.
    /// <para>
    /// Healing writes are not durable until they are flushed, so the checkpoint of the finished state ranges is deleted
    /// before healing starts, and a crash during healing starts the sync over. A graceful shutdown flushes them and saves
    /// the checkpoint again, so that the restarted sync heals again from its anchor.
    /// </para>
    /// </remarks>
    public async Task RunSnapSyncWithBalHealing(BlockHeader pivot, CancellationToken token)
    {
        bool startedOver = false;
        while (true)
        {
            await RunSnapSync(token);
            SnapCheckpoint? checkpoint = DeleteCheckpointBeforeHealing(token);

            try
            {
                await RunBalHealing(pivot, token);
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && checkpoint is not null)
            {
                SaveCheckpointAtShutdown(checkpoint);
                throw;
            }
            catch (PivotReorgedException e)
            {
                if (_logger.IsWarn) _logger.Warn($"{e.Message} Discarding the synced state and starting over.");
            }
            catch (InvalidHealingStateException e) when (!startedOver && !token.IsCancellationRequested)
            {
                if (_logger.IsWarn) _logger.Warn($"BAL healing failed. Discarding the synced state and starting over: {e}");
            }

            startedOver = true;
            pivot = await WaitForStateSyncPivot(token);
            while (!blockTree.IsMainChain(pivot))
            {
                await Task.Delay(1000, token);
                pivot = await WaitForStateSyncPivot(token);
            }
        }
    }

    /// <summary>Deletes the checkpoint of the finished state ranges, so that a crash during healing starts the sync over.</summary>
    /// <returns>The deleted checkpoint, or <c>null</c> when there was none.</returns>
    /// <remarks>
    /// Healing writes are not crash-durable, and trie-node healing skips a node already present by hash, so a node
    /// left without its flat entries would never be written again. A shutdown during the ranges returns from the snap
    /// sync with the checkpoint of the partial ranges saved, so that one is left as it is.
    /// </remarks>
    private SnapCheckpoint? DeleteCheckpointBeforeHealing(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SnapCheckpoint? checkpoint = syncConfig.SnapResume ? snapTrieFactory.LoadCheckpoint() : null;
        if (checkpoint is not null) snapTrieFactory.SaveCheckpoint(null);
        return checkpoint;
    }

    /// <remarks>
    /// Kept short, as the shutdown waits for state sync only so long. A failure is logged rather than thrown, so that it
    /// does not read as a failed sync: the restarted sync then starts over.
    /// </remarks>
    private void SaveCheckpointAtShutdown(SnapCheckpoint checkpoint)
    {
        try
        {
            snapTrieFactory.SaveCheckpoint(checkpoint);
            if (_logger.IsInfo) _logger.Info($"Saved the snap sync checkpoint at shutdown; BAL healing resumes from block {checkpoint.AnchorNumber} on restart.");
        }
        catch (Exception e)
        {
            if (_logger.IsWarn) _logger.Warn($"Could not save the snap sync checkpoint at shutdown, so the sync starts over on restart: {e}");
        }
    }

    public async Task RunBalHealing(BlockHeader firstPivot, CancellationToken token)
    {
        if (_logger.IsInfo) _logger.Info($"Starting BAL healing from block {firstPivot.Number}.");
        SetPhase(SyncStatus.StateHealing);

        Hash256 root = balHealing.Reassemble(stateSyncPivot.UpdatedStorages, token)
            ?? throw new InvalidHealingStateException("BAL healing failed - trie reassembly produced no base state root.");

        BlockHeader currentPivot = firstPivot;
        BlockHeader? finalPivot = null;

        while (!token.IsCancellationRequested)
        {
            await StateSyncPrecursorWait(token);
            SetPhase(SyncStatus.StateHealing);

            if (!blockTree.IsMainChain(currentPivot)) throw new PivotReorgedException(currentPivot);

            stateSyncPivot.UpdateHeaderForcefully();
            BlockHeader roundPivot = stateSyncPivot.GetPivotHeader() ?? throw new InvalidOperationException("BAL healing failed - no new pivot available.");
            ThrowIfPivotInvalid();

            // Healed up to the latest pivot — wait for it to move on, unless it is final and healing is done.
            // The pivot can also move back below it, which leaves nothing to apply; a reorg behind that is caught
            // by the main chain check above once the block tree settles.
            if (roundPivot.Number <= currentPivot.Number)
            {
                if (currentPivot.Hash == roundPivot.Hash && stateSyncPivot.CanFinalize(currentPivot))
                {
                    finalPivot = currentPivot;
                    break;
                }

                await Task.Delay(1000, token);
                continue;
            }

            if (!await balFetcher.EnsureRange(currentPivot, roundPivot, token))
            {
                if (_logger.IsDebug) _logger.Debug($"BAL healing stalled - no BALs for blocks {currentPivot.Number + 1}..{roundPivot.Number} yet, retrying.");
                await Task.Delay(1000, token);
                continue;
            }

            (bool baseRootIntact, Hash256? newRoot) = balHealing.ApplyRange(root, currentPivot, roundPivot, token);

            // The round is collected by block number, so a reorg under either end of it invalidates the result.
            if (!blockTree.IsMainChain(currentPivot)) throw new PivotReorgedException(currentPivot);
            if (!blockTree.IsMainChain(roundPivot)) throw new PivotReorgedException(roundPivot);

            if (newRoot is null)
            {
                if (!baseRootIntact)
                    throw new InvalidHealingStateException($"BAL healing failed - could not apply BALs for blocks {currentPivot.Number + 1}..{roundPivot.Number}.");

                if (_logger.IsDebug) _logger.Debug($"BAL healing stalled - BALs for blocks {currentPivot.Number + 1}..{roundPivot.Number} went missing, retrying.");
                await Task.Delay(1000, token);
                continue;
            }

            root = newRoot;
            currentPivot = roundPivot;
        }

        // A shutdown between rounds has to throw as one during a round does, so that the checkpoint is saved again.
        token.ThrowIfCancellationRequested();
        if (finalPivot is null) return;

        while (!await balHealing.TryRecoverMissingCode(token))
        {
            await Task.Delay(1000, token);
        }

        if (!blockTree.IsMainChain(finalPivot)) throw new PivotReorgedException(finalPivot);

        if (root != finalPivot.StateRoot)
        {
            throw new InvalidHealingStateException($"BAL healing failed - produced root {root} does not match pivot state root {finalPivot.StateRoot}.");
        }

        if (_logger.IsInfo) _logger.Info($"BAL healing finished at block {finalPivot.Number}");

        await VerifyBeforeFinalizing(finalPivot, token);
        token.ThrowIfCancellationRequested();
        // Verification can take long enough for the pivot to be reorged out; the orphaned state would still verify.
        // Check the beacon branch metadata first: execution canonicality can lag a consensus-layer forkchoice change.
        if (syncConfig.VerifyTrieOnStateSyncFinished && !IsOnActiveBeaconBranch(finalPivot))
            throw new PivotReorgedException(finalPivot);
        if (syncConfig.VerifyTrieOnStateSyncFinished && !blockTree.IsMainChain(finalPivot))
            throw new PivotReorgedException(finalPivot);
        balHealing.FinalizeSync(finalPivot);
        fullStateFinder.OnStateSynced(finalPivot.Number);
    }

    public async Task RunStateSyncRounds(CancellationToken token)
    {
        if (_logger.IsInfo) _logger.Info("Starting state sync.");

        while (!token.IsCancellationRequested)
        {
            // Yield between rounds when the mode selector has moved away from StateNodes
            // (e.g. beacon control, UpdatingPivot) or when we've drifted
            // away from head, so those phases can claim peers. Returns immediately if already
            // in StateNodes mode and close to head.
            await StateSyncPrecursorWait(token);

            BlockHeader? roundPivot = treeSync.ResetStateRootToBestSuggested();
            ThrowIfPivotInvalid();
            if (roundPivot is null)
            {
                // Pivot not known yet — wait and retry. StateSyncPrecursorWait can return
                // immediately, so without this we'd spin tightly.
                await Task.Delay(1000, token);
                continue;
            }

            // The mode may have changed while polling the pivot. Static pivots deliberately keep the historical
            // behavior and do not require a live StateNodes mode here.
            if (!syncConfig.StaticSnapPivot && (syncModeSelector.Current & SyncMode.StateNodes) == 0)
                continue;

            SetPhase(SyncStatus.StateHealing);
            await stateSyncDispatcher.Run(token);
            ThrowIfPivotInvalid();

            // If sync completed in this round, the pivot it committed against is roundPivot.
            // Capturing here avoids re-reading GetPivotHeader() (mutating) for FinalizeSync.
            if (!treeSync.CanFinalize(roundPivot))
            {
                if (!treeSync.IsRootComplete) continue;

                treeSync.VerifyPostSyncCleanUp();
                bool stagedRoot = treeSync.HasStagedRoot(roundPivot);
                await VerifyBeforeFinalizing(roundPivot, token, force: stagedRoot);
                token.ThrowIfCancellationRequested();
                ThrowIfPivotInvalid();
                if (!IsOnActiveBeaconBranch(roundPivot) || !blockTree.IsMainChain(roundPivot))
                {
                    if (_logger.IsWarn) _logger.Warn($"Intermediate state sync pivot {roundPivot.Number} ({roundPivot.Hash}) was reorged out. Continuing state sync.");
                    continue;
                }
                try
                {
                    if (stagedRoot) treeSync.PublishVerifiedRoot(roundPivot);
                    stateSyncPivot.OnStateSynced(roundPivot);
                }
                finally
                {
                    if (stagedRoot) treeSync.ReleaseVerifiedRoot();
                }
                continue;
            }

            if (_logger.IsInfo) _logger.Info($"STATE SYNC FINISHED:{Metrics.StateSyncRequests}, {Metrics.SyncedStateTrieNodes}");

            treeSync.VerifyPostSyncCleanUp();
            await VerifyBeforeFinalizing(roundPivot, token);
            token.ThrowIfCancellationRequested();
            ThrowIfPivotInvalid();

            // Verification can take long enough for the pivot to be reorged out; the orphaned state would still
            // verify. The next round heals the synced state towards a new pivot. Check beacon metadata before the
            // execution canonicality, which can lag a consensus-layer forkchoice change.
            if (syncConfig.VerifyTrieOnStateSyncFinished && !IsOnActiveBeaconBranch(roundPivot))
            {
                if (_logger.IsWarn) _logger.Warn($"State sync pivot {roundPivot.Number} ({roundPivot.Hash}) was reorged out of the active beacon branch during verification. Continuing state sync towards a new pivot.");
                continue;
            }
            if (syncConfig.VerifyTrieOnStateSyncFinished && !blockTree.IsMainChain(roundPivot))
            {
                if (_logger.IsWarn) _logger.Warn($"State sync pivot {roundPivot.Number} ({roundPivot.Hash}) was reorged out during verification. Continuing state sync towards a new pivot.");
                continue;
            }

            treeSync.FinalizeSync(roundPivot);
            fullStateFinder.OnStateSynced(roundPivot.Number);
            return;
        }
    }

    /// <summary>
    /// With <see cref="ISyncConfig.VerifyTrieOnStateSyncFinished"/>, verifies the synced state before it is finalized.
    /// </summary>
    /// <remarks>
    /// Finalizing makes the state the node's best full state, so block processing starts on it; a state that fails
    /// verification is therefore never finalized. Once finalized, a flat state cannot be healed further, and healing
    /// rounds resume from the root, which a verified-incomplete state already holds, so they cannot repair it either.
    /// </remarks>
    private async Task VerifyBeforeFinalizing(BlockHeader pivot, CancellationToken token, bool force = false)
    {
        if (!force && !syncConfig.VerifyTrieOnStateSyncFinished) return;

        SetPhase(SyncStatus.StateVerifying);
        bool verified;
        try
        {
            verified = await Task.Factory.StartNew(
                () => treeSync.VerifyState(pivot, token),
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception e) when (token.IsCancellationRequested && IsCancellation(e))
        {
            throw new OperationCanceledException(token);
        }

        if (!verified)
        {
            throw new InvalidOperationException(
                $"State sync failed - the synced state at block {pivot.Number} (state root {pivot.StateRoot}) did not pass verification. " +
                "It is not finalized, so block processing will not start on it; the state has to be synced again.");
        }
    }

    private static bool IsCancellation(Exception exception)
    {
        if (exception is OperationCanceledException) return true;
        if (exception is not AggregateException aggregate) return false;

        bool any = false;
        foreach (Exception leaf in aggregate.Flatten().InnerExceptions)
        {
            any = true;
            if (leaf is not OperationCanceledException) return false;
        }

        return any;
    }

    private bool IsOnActiveBeaconBranch(BlockHeader pivot)
    {
        Hash256? beaconHead = beaconSyncStrategy.GetHeadBlockHash();
        if (beaconHead is null || beaconHead == Keccak.Zero)
            return true;

        Hash256 pivotHash = pivot.GetOrCalculateHash();
        (BlockInfo? blockInfo, ChainLevelInfo? level) = blockTree.GetInfo(pivot.Number, pivotHash);
        BlockInfo? activeBeaconBlock = level?.BeaconMainChainBlock;
        if (activeBeaconBlock is { IsBeaconMainChain: true } && activeBeaconBlock.BlockHash != pivotHash)
            return false;

        return blockInfo is not { IsBeaconInfo: true, IsBeaconMainChain: false };
    }

    private void TuneStateDb(ITunableDb.TuneType tuneType)
    {
        stateDb?.Tune(tuneType);
        codeDb?.Tune(tuneType);
    }

    private sealed class InvalidHealingStateException(string message) : InvalidOperationException(message);

    private sealed class PivotReorgedException(BlockHeader pivot)
        : Exception($"State sync pivot {pivot.Number} ({pivot.Hash}) was reorged out.");

    private void ThrowIfPivotInvalid()
    {
        if (stateSyncPivot.CheckForInvalidTarget() is { } invalidTarget)
        {
            throw new InvalidOperationException($"State sync target {invalidTarget.Number} ({invalidTarget.Hash}) is no longer usable. Restart with a canonical sync pivot.");
        }
    }

    private async Task StateSyncPrecursorWait(CancellationToken token)
    {
        SetPhase(SyncStatus.StateWaiting);
        ThrowIfPivotInvalid();
        await syncModeSelector.WaitUntilMode(m => (m & SyncMode.StateNodes) != 0, token);
        ThrowIfPivotInvalid();

        if (syncConfig.StaticSnapPivot) return;

        // The header download pauses `StateMinDistanceFromHead` behind the target and resumes once the target moves
        // on, so with fast blocks the header is rarely that close; accept the union of the header-distance and sticky
        // windows.
        ulong headerStateWindow = syncConfig.StateMinDistanceFromHead.SaturatingAdd(syncConfig.HeaderStateDistance);
        ulong stickyStateWindow = syncConfig.StateMinDistanceFromHead.SaturatingAdd(StickyStateNodesDelta);

        while (!token.IsCancellationRequested)
        {
            ThrowIfPivotInvalid();
            ulong header = syncProgressResolver.FindBestHeader();
            ulong peerBlock = 0;
            foreach (PeerInfo p in syncPeerPool.InitializedPeers)
            {
                ulong peerHeadNumber = p.ServedHeadNumber;
                if (peerHeadNumber > peerBlock) peerBlock = peerHeadNumber;
            }
            ulong targetBlock = beaconSyncStrategy.GetTargetBlockHeight() ?? peerBlock;

            // A target at or below the header is not ahead of it.
            if (targetBlock <= header)
                return;

            ulong lag = targetBlock - header;
            if (lag <= headerStateWindow || lag < stickyStateWindow)
                return;

            await Task.Delay(TimeSpan.FromSeconds(1), PrecursorTimeProvider, token);
        }
    }
}
