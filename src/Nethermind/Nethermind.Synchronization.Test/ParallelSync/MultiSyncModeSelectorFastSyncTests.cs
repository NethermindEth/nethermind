// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.ParallelSync
{
    [Parallelizable(ParallelScope.All)]
    [TestFixture(false)]
    [TestFixture(true)]
    public class MultiSyncModeSelectorFastSyncTests(bool needToWaitForHeaders) : MultiSyncModeSelectorTestsBase(needToWaitForHeaders)
    {
        [Test]
        public async Task Initial_fast_sync_uses_only_eligible_forward_height(
            [Values(100UL, 101UL)] ulong shortHead, [Values(100UL, 490UL, 500UL)] ulong knownHeight)
        {
            ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
            progress.SyncPivot.Returns((100UL, Keccak.Zero));
            progress.FindBestHeader().Returns(100UL);
            progress.ChainDifficulty.Returns(new UInt256(100));
            progress.BestHeaderDifficulty.Returns(new UInt256(175));
            progress.IsFastBlocksHeadersFinished().Returns(true);
            ISyncPeer shorter = Substitute.For<ISyncPeer>();
            shorter.HeadNumber.Returns(shortHead);
            shorter.TotalDifficulty.Returns(new UInt256(200));
            ISyncPeer forward = Substitute.For<ISyncPeer>();
            forward.HeadNumber.Returns(500UL);
            forward.TotalDifficulty.Returns(new UInt256(150));
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.BestKnownNumber.Returns(knownHeight);
            ISyncPeerPool pool = Substitute.For<ISyncPeerPool>();
            pool.InitializedPeers.Returns([new PeerInfo(shorter), new PeerInfo(forward, null, TimeProvider.System, blockTree)]);
            using MultiSyncModeSelector selector = new(progress, pool, new TestSyncConfig { FastSync = true, StateMinDistanceFromHead = 32 },
                No.BeaconSync, new TotalDifficultyBetterPeerStrategy(LimboLogs.Instance), LimboLogs.Instance);
            await selector.StopAsync();

            selector.Update();

            Assert.That(selector.Current.HasFlag(SyncMode.Full), Is.EqualTo(knownHeight == 100));
        }

        [Test]
        public async Task State_sync_uses_a_peer_at_the_frozen_pivot_with_equal_difficulty()
        {
            ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
            progress.SyncPivot.Returns((100UL, Keccak.Zero));
            progress.FindBestHeader().Returns(100UL);
            progress.ChainDifficulty.Returns(new UInt256(100));
            progress.BestHeaderDifficulty.Returns(new UInt256(100));
            progress.IsFastBlocksHeadersFinished().Returns(true);
            ISyncPeer atPivot = Substitute.For<ISyncPeer>();
            atPivot.HeadNumber.Returns(100UL);
            atPivot.TotalDifficulty.Returns(new UInt256(100));
            ISyncPeerPool pool = Substitute.For<ISyncPeerPool>();
            pool.InitializedPeers.Returns([new PeerInfo(atPivot)]);
            using MultiSyncModeSelector selector = new(progress, pool, new TestSyncConfig { FastSync = true, StaticSnapPivot = true },
                No.BeaconSync, new TotalDifficultyBetterPeerStrategy(LimboLogs.Instance), LimboLogs.Instance);
            await selector.StopAsync();

            selector.Update();

            Assert.That(selector.Current.HasFlag(SyncMode.StateNodes), Is.True);
        }

        [Test]
        public async Task Archive_sync_keeps_either_desired_peer_in_both_orders([Values] bool forwardFirst, [Values] bool heavierFork)
        {
            ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
            progress.FindBestHeader().Returns(heavierFork ? 100UL : 5UL);
            progress.ChainDifficulty.Returns(new UInt256(100));
            ISyncPeer shorter = Substitute.For<ISyncPeer>();
            shorter.HeadNumber.Returns(heavierFork ? 90UL : 2UL);
            shorter.TotalDifficulty.Returns(new UInt256(heavierFork ? 110UL : 50UL));
            ISyncPeer forward = Substitute.For<ISyncPeer>();
            forward.HeadNumber.Returns(heavierFork ? 95UL : 10UL);
            forward.TotalDifficulty.Returns((UInt256?)null);
            PeerInfo[] peers = forwardFirst
                ? [new PeerInfo(forward), new PeerInfo(shorter)]
                : [new PeerInfo(shorter), new PeerInfo(forward)];
            ISyncPeerPool pool = Substitute.For<ISyncPeerPool>();
            pool.InitializedPeers.Returns(peers);
            using MultiSyncModeSelector selector = new(progress, pool, new TestSyncConfig { FastSync = false },
                No.BeaconSync, new TotalDifficultyBetterPeerStrategy(LimboLogs.Instance), LimboLogs.Instance);
            await selector.StopAsync();

            selector.Update();

            Assert.That(selector.Current, Is.EqualTo(SyncMode.Full));
        }

        [Test]
        public async Task Archive_sync_uses_a_forward_peer_when_a_heavier_peer_reports_genesis()
        {
            ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
            ISyncPeer genesis = Substitute.For<ISyncPeer>();
            genesis.TotalDifficulty.Returns(new UInt256(200));
            ISyncPeer forward = Substitute.For<ISyncPeer>();
            forward.HeadNumber.Returns(10UL);
            forward.TotalDifficulty.Returns(new UInt256(100));
            ISyncPeerPool pool = Substitute.For<ISyncPeerPool>();
            pool.InitializedPeers.Returns([new PeerInfo(genesis), new PeerInfo(forward)]);
            using MultiSyncModeSelector selector = new(progress, pool, new TestSyncConfig { FastSync = false },
                No.BeaconSync, new TotalDifficultyBetterPeerStrategy(LimboLogs.Instance), LimboLogs.Instance);
            await selector.StopAsync();

            selector.Update();

            Assert.That(selector.Current, Is.EqualTo(SyncMode.Full));
        }

        [Test]
        public async Task Unproductive_claim_does_not_keep_a_synced_node_in_full_sync([Values] bool noProgress, [Values] bool honestFailed)
        {
            ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
            progress.FindBestHeader().Returns(100UL);
            progress.FindBestFullBlock().Returns(100UL);
            progress.FindBestFullState().Returns(100UL);
            progress.FindBestProcessedBlock().Returns(100UL);
            progress.ChainDifficulty.Returns(new UInt256(100));
            ISyncPeer honest = Substitute.For<ISyncPeer>();
            honest.HeadNumber.Returns(100UL);
            honest.TotalDifficulty.Returns(new UInt256(100));
            ISyncPeer liar = Substitute.For<ISyncPeer>();
            liar.HeadNumber.Returns(100000UL);
            liar.TotalDifficulty.Returns(UInt256.MaxValue);
            PeerInfo liarInfo = new(liar);
            if (noProgress) liarInfo.RecordNoProgress(AllocationContexts.ForwardHeader);
            PeerInfo honestInfo = new(honest);
            if (honestFailed) honestInfo.RecordNoProgress(AllocationContexts.ForwardHeader);
            ISyncPeerPool pool = Substitute.For<ISyncPeerPool>();
            pool.InitializedPeers.Returns([honestInfo, liarInfo]);
            using MultiSyncModeSelector selector = new(progress, pool, new TestSyncConfig { FastSync = false },
                No.BeaconSync, new TotalDifficultyBetterPeerStrategy(LimboLogs.Instance), LimboLogs.Instance);
            await selector.StopAsync();

            selector.Update();

            Assert.That(selector.Current, Is.EqualTo(noProgress && !honestFailed ? SyncMode.WaitingForBlock : SyncMode.Full));

            liarInfo.RecordProgress(AllocationContexts.ForwardHeader);
            selector.Update();
            Assert.That(selector.Current, Is.EqualTo(SyncMode.Full));
        }

        [Test]
        public void Genesis_network() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeHasNeverSyncedBefore()
                .AndAPeerWithGenesisOnlyIsKnown()
                .ThenInAnySyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.Disconnected);

        [Test]
        public void Network_with_malicious_genesis() =>
            // we will ignore the other node because its block is at height 0 (we never sync genesis only)
            Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeHasNeverSyncedBefore()
                .AndAPeerWithHighDiffGenesisOnlyIsKnown()
                .ThenInAnySyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.Disconnected);

        [Test]
        public void Empty_peers_or_no_connection() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .WhateverTheSyncProgressIs()
                .AndNoPeersAreKnown()
                .ThenInAnySyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.Disconnected);

        [Test]
        public void Disabled_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .WhateverTheSyncProgressIs()
                .WhateverThePeerPoolLooks()
                .WhenSynchronizationIsDisabled()
                .ThenInAnySyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.Disconnected);

        [Test]
        public void Simple_archive() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeHasNeverSyncedBefore()
                .AndGoodPeersAreKnown()
                .WhenFullArchiveSyncIsConfigured()
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void State_ahead_of_headers_after_unclean_shutdown_does_not_throw_and_continues_full_sync() =>
            Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeRecoveredWithStateAheadOfHeaders()
                .AndGoodPeersAreKnown()
                .WhenFullArchiveSyncIsConfigured()
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void Heavier_shorter_branch_becoming_best_mid_snapshot_does_not_recalculate_progress() =>
            Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfAHeavierShorterBranchBecomesBestDuringTheSnapshot()
                .PeersFromDesirableBranchAreKnown()
                .WhenFullArchiveSyncIsConfigured()
                .TheSyncModeShouldBe(SyncMode.WaitingForBlock);

        [Test]
        public void Simple_fast_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsInTheMiddleOfFastSyncAndFastBlocks(FastBlocksState.FinishedHeaders)
                .AndGoodPeersAreKnown()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(SyncMode.Full | SyncMode.StateNodes);

        [Test]
        public void Simple_snap_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsInTheMiddleOfFastSyncAndFastBlocks(FastBlocksState.FinishedHeaders)
                .AndGoodPeersAreKnown()
                .WhenSnapSyncIsConfigured()
                .TheSyncModeShouldBe(SyncMode.Full | SyncMode.StateNodes);

        [Test]
        public void If_SnapSyncDisabled_RangesNotFinished_StateNodes() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsInTheMiddleOfFastSyncAndFastBlocks(FastBlocksState.FinishedHeaders)
                .AndGoodPeersAreKnown()
                .WhenSnapSyncIsConfigured()
                .TheSyncModeShouldBe(SyncMode.Full | SyncMode.StateNodes);

        [Test]
        public void Simple_fast_sync_with_fast_blocks() =>
            // note that before we download at least one header we cannot start fast sync
            Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeHasNeverSyncedBefore()
                .AndGoodPeersAreKnown()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(SyncMode.None);

        [Test]
        public void Simple_snap_sync_with_fast_blocks() =>
            // note that before we download at least one header we cannot start fast sync
            Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeHasNeverSyncedBefore()
                .AndGoodPeersAreKnown()
                .WhenSnapSyncIsConfigured()
                .TheSyncModeShouldBe(SyncMode.None);

        [Test]
        public void In_the_middle_of_fast_sync_with_fast_blocks() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsInTheMiddleOfFastSyncAndFastBlocks()
                .AndGoodPeersAreKnown()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(GetExpectationsIfNeedToWaitForHeaders(SyncMode.Full | SyncMode.StateNodes, FastBlocksState.None));

        [Test]
        public void In_the_middle_of_fast_sync_with_fast_blocks_with_lesser_peers() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsInTheMiddleOfFastSyncAndFastBlocks()
                .AndPeersAreOnlyUsefulForFastBlocks()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(SyncMode.None);

        [Test]
        public void In_the_middle_of_fast_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsInTheMiddleOfFastSyncAndFastBlocks(FastBlocksState.FinishedHeaders)
                .AndGoodPeersAreKnown()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(SyncMode.Full | SyncMode.StateNodes);

        [Test]
        public void In_the_middle_of_fast_sync_and_lesser_peers_are_known() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsInTheMiddleOfFastSyncAndFastBlocks(FastBlocksState.FinishedHeaders)
                .AndPeersAreOnlyUsefulForFastBlocks()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(SyncMode.None);

        [Test]
        public void Finished_fast_sync_but_not_state_sync_and_lesser_peers_are_known() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync()
                .AndPeersAreOnlyUsefulForFastBlocks()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(SyncMode.None);

        [TestCase(FastBlocksState.None)]
        [TestCase(FastBlocksState.FinishedHeaders)]
        public void Finished_fast_sync_but_not_state_sync_and_lesser_peers_are_known_in_fast_blocks(FastBlocksState fastBlocksState) => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync(fastBlocksState)
                .AndPeersAreOnlyUsefulForFastBlocks()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(SyncMode.None);

        [Test]
        public void Finished_fast_sync_but_not_state_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync()
                .AndGoodPeersAreKnown()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(SyncMode.StateNodes);

        [Test]
        public void Finished_fast_sync_with_state_below_the_pivot() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeHasSyncedStateBelowThePivot()
                .AndGoodPeersAreKnown()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(SyncMode.StateNodes);

        [Test]
        public void Finished_fast_sync_but_not_snap_ranges() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync()
                .AndGoodPeersAreKnown()
                .WhenSnapSyncIsConfigured()
                .TheSyncModeShouldBe(SyncMode.StateNodes);

        [Test]
        public void StaticSnapPivot_peer_at_pivot_enters_state_nodes() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync()
                .AndAPeerExactlyAtThePivotIsKnown()
                .WhenStaticSnapPivotIsConfigured()
                .TheSyncModeShouldBe(SyncMode.StateNodes);

        [Test]
        public void Without_StaticSnapPivot_peer_at_pivot_does_not_enter_state_nodes() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync()
                .AndAPeerExactlyAtThePivotIsKnown()
                .WhenSnapSyncIsConfigured()
                .TheSyncModeShouldBe(SyncMode.None);

        [Test]
        public void StaticSnapPivot_peer_at_pivot_behind_pivot_enters_fast_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsBehindThePivotInFastSync()
                .AndAPeerExactlyAtThePivotIsKnown()
                .WhenStaticSnapPivotIsConfigured()
                .TheSyncModeShouldBe(GetExpectationsIfNeedToWaitForHeaders(SyncMode.Full | SyncMode.StateNodes, FastBlocksState.None));

        [Test]
        public void StaticSnapPivot_peer_at_pivot_state_downloaded_idles() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync(stateFinished: true)
                .AndAPeerExactlyAtThePivotIsKnown()
                .WhenStaticSnapPivotIsConfigured()
                .TheSyncModeShouldBe(SyncMode.None);

        [Test]
        public void Finished_fast_sync_but_not_snap_ranges_IsFarFromHead() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync(bestHeader: Scenario.ChainHead.Number - 1000UL)
                .AndGoodPeersAreKnown()
                .WhenSnapSyncIsConfigured()
                .WhenHeaderIsFarFromHead()
                .TheSyncModeShouldBe(SyncMode.Full | SyncMode.StateNodes);

        [Test]
        public void Finished_fast_sync_and_snap_ranges() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync()
                .AndGoodPeersAreKnown()
                .WhenSnapSyncIsConfigured()
                .TheSyncModeShouldBe(SyncMode.StateNodes);

        [Test]
        public void Finished_fast_sync_via_fast_sync_lag_but_not_state_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .WhenBeaconProcessDestinationWithinFastSyncLag()
                .AndGoodPeersAreKnown()
                .WhenFastSyncIsConfigured()
                .TheSyncModeShouldBe(SyncMode.StateNodes);

        [Test]
        public void Finished_fast_sync_but_not_state_sync_and_fast_blocks_in_progress() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .ThisNodeFinishedFastSyncButNotFastBlocks()
                .AndGoodPeersAreKnown()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(GetExpectationsIfNeedToWaitForHeaders(SyncMode.StateNodes, FastBlocksState.None));

        [Test]
        public void Finished_fast_sync_but_not_snap_sync_and_fast_blocks_in_progress() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .ThisNodeFinishedFastSyncButNotFastBlocks()
                .AndGoodPeersAreKnown()
                .WhenSnapSyncIsConfigured()
                .TheSyncModeShouldBe(GetExpectationsIfNeedToWaitForHeaders(SyncMode.StateNodes, FastBlocksState.None));

        [Test]
        public void Finished_state_node_but_not_fast_blocks() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .ThisNodeFinishedFastSyncButNotFastBlocks()
                .When_FastSync_NoSnapSync_Configured()
                .AndGoodPeersAreKnown()
                .TheSyncModeShouldBe(GetExpectationsIfNeedToWaitForHeaders(SyncMode.StateNodes, FastBlocksState.None));

        [Test]
        public void Finished_snap_node_but_not_fast_blocks() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .ThisNodeFinishedFastSyncButNotFastBlocks()
                .WhenSnapSyncIsConfigured()
                .AndGoodPeersAreKnown()
                .TheSyncModeShouldBe(GetExpectationsIfNeedToWaitForHeaders(SyncMode.StateNodes, FastBlocksState.None));

        [Test]
        public void Finished_any_sync_far_time_ago() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeHasBeenOfflineForLongTime()
                .WhenSnapSyncIsConfigured()
                .AndGoodPeersAreKnown()
                .TheSyncModeShouldBe(SyncMode.Full);

        [TestCase(FastBlocksState.FinishedHeaders)]
        [TestCase(FastBlocksState.FinishedBodies)]
        [TestCase(FastBlocksState.FinishedReceipts)]
        [TestCase(FastBlocksState.FinishedBlockAccessLists)]
        public void Just_after_finishing_state_sync_and_fast_blocks(FastBlocksState fastBlocksState) => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedStateSyncAndFastBlocks(fastBlocksState)
                .When_FastSync_NoSnapSync_Configured()
                .AndGoodPeersAreKnown()
                .TheSyncModeShouldBe(SyncMode.Full);

        [TestCase(FastBlocksState.None)]
        [TestCase(FastBlocksState.FinishedHeaders)]
        [TestCase(FastBlocksState.FinishedBodies)]
        [TestCase(FastBlocksState.FinishedReceipts)]
        public void Just_after_finishing_state_sync_but_not_fast_blocks(FastBlocksState fastBlocksState) => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeFinishedStateSyncButNotFastBlocks(fastBlocksState)
                .When_FastSync_NoSnapSync_Configured()
                .AndGoodPeersAreKnown()
                .TheSyncModeShouldBe(GetExpectationsIfNeedToWaitForHeaders(SyncMode.Full, fastBlocksState));

        [Test]
        public void When_finished_fast_sync_and_pre_pivot_block_appears() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsFullySynced()
                .When_FastSync_NoSnapSync_Configured()
                .AndDesirablePrePivotPeerIsKnown()
                .TheSyncModeShouldBe(SyncMode.None);

        [Test]
        public void When_fast_syncing_and_pre_pivot_block_appears() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeFinishedFastBlocksButNotFastSync()
                .AndDesirablePrePivotPeerIsKnown()
                .ThenInAnyFastSyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.None);

        [Test]
        public void When_just_started_full_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustStartedFullSyncProcessing()
                .AndGoodPeersAreKnown()
                .ThenInAnyFastSyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.Full);

        [TestCase(FastBlocksState.None)]
        [TestCase(FastBlocksState.FinishedHeaders)]
        [TestCase(FastBlocksState.FinishedBodies)]
        [TestCase(FastBlocksState.FinishedReceipts)]
        [TestCase(FastBlocksState.FinishedBlockAccessLists)]
        public void When_just_started_full_sync_with_fast_blocks(FastBlocksState fastBlocksState) => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustStartedFullSyncProcessing(fastBlocksState)
                .AndGoodPeersAreKnown()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(GetExpectationsIfNeedToWaitForHeaders(SyncMode.Full, fastBlocksState));

        [Test]
        public void When_just_started_full_sync_and_peers_moved_forward() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustStartedFullSyncProcessing()
                .AndPeersMovedForward()
                .ThenInAnyFastSyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.Full);

        [Description("Fixes this scenario: // 2020-04-23 19:46:46.0143|INFO|180|Changing state to Full at processed:0|state:9930654|block:0|header:9930654|peer block:9930686 // 2020-04-23 19:46:47.0361|INFO|68|Changing state to StateNodes at processed:0|state:9930654|block:9930686|header:9930686|peer block:9930686")]
        [Test]
        public void When_just_started_full_sync_and_peers_moved_slightly_forward() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustStartedFullSyncProcessing()
                .AndPeersMovedSlightlyForward()
                .ThenInAnyFastSyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void When_recently_started_full_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeRecentlyStartedFullSyncProcessing()
                .AndGoodPeersAreKnown()
                .ThenInAnyFastSyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void When_recently_started_full_sync_on_empty_chain_without_block_rewards() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeRecentlyStartedFullSyncProcessingOnEmptyChainWithoutBlockRewards()
                .AndGoodPeersAreKnown()
                .ThenInAnyFastSyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void When_progress_is_corrupted() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfTheSyncProgressIsCorrupted()
                .When_FastSync_NoSnapSync_Configured()
                .AndGoodPeersAreKnown()
                .TheSyncModeShouldBe(SyncMode.WaitingForBlock);

        [Test]
        public void Waiting_for_processor() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsProcessingAlreadyDownloadedBlocksInFullSync()
                .When_FastSync_NoSnapSync_Configured()
                .AndGoodPeersAreKnown()
                .TheSyncModeShouldBe(SyncMode.WaitingForBlock);

        [Test]
        public void Can_switch_to_a_better_branch_while_processing() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsProcessingAlreadyDownloadedBlocksInFullSync()
                .When_FastSync_NoSnapSync_Configured()
                .PeersFromDesirableBranchAreKnown()
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void Can_switch_to_a_better_branch_while_full_synced() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsFullySynced()
                .PeersFromDesirableBranchAreKnown()
                .ThenInAnyFastSyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void Should_not_sync_when_synced_and_peer_reports_wrong_higher_total_difficulty() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsFullySynced()
                .PeersWithWrongDifficultyAreKnown()
                .ThenInAnyFastSyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.WaitingForBlock);

        [Test]
        public void State_far_in_the_past() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeHasStateThatIsFarInThePast()
                .When_FastSync_NoSnapSync_Configured()
                .AndGoodPeersAreKnown()
                .TheSyncModeShouldBe(SyncMode.StateNodes);

        [Test]
        public void When_peers_move_slightly_forward_when_state_syncing() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync(FastBlocksState.FinishedHeaders)
                .When_FastSync_NoSnapSync_Configured()
                .AndPeersMovedSlightlyForward()
                .TheSyncModeShouldBe(SyncMode.Full | SyncMode.StateNodes);

        [TestCase(FastBlocksState.None)]
        [TestCase(FastBlocksState.FinishedHeaders)]
        public void When_peers_move_slightly_forward_when_state_syncing(FastBlocksState fastBlocksState) => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync(fastBlocksState)
                .AndPeersMovedSlightlyForward()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(GetExpectationsIfNeedToWaitForHeaders(SyncMode.Full | SyncMode.StateNodes, fastBlocksState));

        /// <summary>
        /// we DO NOT want the thing like below to happen (incorrectly go back to StateNodes from Full)
        /// 2020-04-25 19:58:32.1466|INFO|254|Changing state to Full at processed:0|state:9943624|block:0|header:9943624|peer block:9943656
        /// 2020-04-25 19:58:32.1466|INFO|254|Sync mode changed from StateNodes to Full
        /// 2020-04-25 19:58:33.1652|INFO|266|Changing state to StateNodes at processed:0|state:9943624|block:9943656|header:9943656|peer block:9943656
        /// </summary>
        [Test]
        public void When_state_sync_just_caught_up() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedStateSyncCatchUp()
                .AndGoodPeersAreKnown()
                .ThenInAnyFastSyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void When_node_has_been_offline_for_long_time_stays_in_full_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeHasBeenOfflineForLongTime()
                .When_FastSync_NoSnapSync_Configured()
                .AndGoodPeersAreKnown()
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void When_node_has_been_offline_for_long_time_and_the_pivot_moves_up_to_its_state_stays_in_full_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeHasBeenOfflineForLongTime()
                .AndPeersMovedForward()
                .When_FastSync_NoSnapSync_Configured()
                .WhenSnapSyncIsConfigured()
                .AndThenThePivotMovesTo(Scenario.ChainHead.Number - Scenario.LargeDistanceBehindHead, SyncMode.Full)
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void When_fully_synced_and_the_pivot_moves_to_the_head_stays_in_full_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsFullySynced()
                .AndPeersMovedForward()
                .ThenInAnyFastSyncConfiguration()
                .AndThenThePivotMovesTo(Scenario.ChainHead.Number, SyncMode.Full)
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void When_state_sync_just_finished_and_the_pivot_moves_up_to_the_state_stays_in_full_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedStateSyncAndFastBlocks()
                .AndGoodPeersAreKnown()
                .ThenInAnyFastSyncConfiguration()
                .AndThenThePivotMovesTo(Scenario.ChainHead.Number - Scenario.FastSyncLag, SyncMode.Full)
                .TheSyncModeShouldBe(SyncMode.Full);

        [Test]
        public void When_state_syncing_and_the_pivot_moves_up_to_the_best_header_stays_in_state_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeJustFinishedFastBlocksAndFastSync()
                .AndGoodPeersAreKnown()
                .WhenSnapSyncIsConfigured()
                .AndThenThePivotMovesTo(Scenario.ChainHead.Number - Scenario.FastSyncLag, SyncMode.StateNodes)
                .TheSyncModeShouldBe(SyncMode.StateNodes);

        [Test]
        public void When_fast_syncing_and_the_pivot_moves_ahead_of_the_best_header_stays_in_fast_sync() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfThisNodeIsInTheMiddleOfFastSyncAndFastBlocks(FastBlocksState.FinishedHeaders)
                .AndGoodPeersAreKnown()
                .WhenSnapSyncIsConfigured()
                .AndThenThePivotMovesTo(Scenario.Pivot.Number * 2, SyncMode.Full | SyncMode.StateNodes)
                .TheSyncModeShouldBe(SyncMode.Full | SyncMode.StateNodes);

        [Test]
        public void Does_not_move_back_to_state_sync_mistakenly_when_in_full_sync_because_of_thinking_that_it_needs_to_catch_up() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfPeersMovedForwardBeforeThisNodeProcessedFirstFullBlock()
                .AndPeersMovedSlightlyForwardWithFastSyncLag()
                .When_FastSync_NoSnapSync_Configured()
                .TheSyncModeShouldBe(GetExpectationsIfNeedToWaitForHeaders(SyncMode.Full, FastBlocksState.None));

        [Test]
        public void When_state_sync_does_not_finished_then_sync_mode_should_not_be_full() => Scenario.GoesLikeThis(_needToWaitForHeaders)
                .IfTheNodeDoesNotFinishStateSync()
                .AndPeersMovedSlightlyForward()
                .ThenInAnyFastSyncConfiguration()
                .TheSyncModeShouldBe(SyncMode.StateNodes);

        /// <summary>
        /// A snapshot that stays invalid after the recalculation fails the update and leaves the mode alone;
        /// the loop in StartAsync logs the failure and tries again on the next tick.
        /// </summary>
        [Test]
        public void Misaligned_snapshot_fails_the_update_and_keeps_the_mode([Values] bool fastSync)
        {
            ISyncProgressResolver resolver = Substitute.For<ISyncProgressResolver>();
            ISyncPeer peer = Substitute.For<ISyncPeer>();
            peer.HeadHash.Returns(Scenario.ChainHead.Hash);
            peer.HeadNumber.Returns(Scenario.ChainHead.Number);
            peer.TotalDifficulty.Returns(Scenario.TotalDifficultyOf(Scenario.ChainHead));
            peer.IsInitialized.Returns(true);
            ISyncPeerPool pool = Substitute.For<ISyncPeerPool>();
            pool.InitializedPeers.Returns([new PeerInfo(peer)]);
            TestSyncConfig config = new() { FastSync = fastSync, NeedToWaitForHeader = _needToWaitForHeaders };
            MultiSyncModeSelector selector = new(resolver, pool, config, No.BeaconSync, new TotalDifficultyBetterPeerStrategy(LimboLogs.Instance), LimboLogs.Instance);
            selector.Update();
            SyncMode before = selector.Current;
            int changed = 0;
            selector.Changed += (_, _) => changed++;

            // The best full block above the best header is a misaligned snapshot.
            resolver.FindBestFullBlock().Returns(1UL);

            Assert.That(before, Is.Not.EqualTo(SyncMode.Disconnected), "guard: the misalignment must not be mistaken for a switch to Disconnected");
            Assert.That(() => selector.Update(), Throws.TypeOf<System.ComponentModel.InvalidAsynchronousStateException>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(selector.Current, Is.EqualTo(before));
                Assert.That(changed, Is.Zero);
            }
            resolver.Received(1).RecalculateProgressPointers();
        }

        [Test]
        public void Set_mode_and_update_replace_only_their_own_flags_and_always_raise_the_change()
        {
            MultiSyncModeSelector selector = new(Substitute.For<ISyncProgressResolver>(), Substitute.For<ISyncPeerPool>(), new TestSyncConfig { SynchronizationEnabled = false },
                No.BeaconSync, new TotalDifficultyBetterPeerStrategy(LimboLogs.Instance), LimboLogs.Instance);
            List<(SyncMode Previous, SyncMode Current)> changes = [];
            selector.Changed += (_, args) => changes.Add((args.Previous, args.Current));
            selector.Changed += static (_, _) => throw new InvalidOperationException("subscriber failed");

            selector.SetMode(SyncMode.FastBodies, SyncMode.FastBodies);
            selector.SetMode(SyncMode.FastReceipts, SyncMode.FastReceipts);
            selector.SetMode(SyncMode.Disconnected | SyncMode.Full, SyncMode.Full);
            selector.Update();
            selector.SetMode(SyncMode.FastReceipts, SyncMode.None);
            selector.SetMode(SyncMode.FastReceipts, SyncMode.None);

            const SyncMode downloads = SyncMode.FastBodies | SyncMode.FastReceipts;
            const SyncMode disconnectedWithBodies = SyncMode.Disconnected | SyncMode.FastBodies;
            Assert.That(changes, Is.EqualTo(new[]
            {
                (SyncMode.Disconnected, disconnectedWithBodies),
                (disconnectedWithBodies, SyncMode.Disconnected | downloads),
                (SyncMode.Disconnected | downloads, SyncMode.Full | downloads),
                (SyncMode.Full | downloads, SyncMode.Disconnected | downloads),
                (SyncMode.Disconnected | downloads, disconnectedWithBodies),
                (disconnectedWithBodies, disconnectedWithBodies)
            }));
        }

        [Test]
        public async Task Update_rechecks_mode_waiters_when_the_mode_stays_the_same()
        {
            MultiSyncModeSelector selector = new(Substitute.For<ISyncProgressResolver>(), Substitute.For<ISyncPeerPool>(), new TestSyncConfig { SynchronizationEnabled = false },
                No.BeaconSync, new TotalDifficultyBetterPeerStrategy(LimboLogs.Instance), LimboLogs.Instance);
            selector.Update();
            SyncMode before = selector.Current;
            bool conditionMet = false;
            Task wait = ((ISyncModeSelector)selector).WaitUntilMode(_ => conditionMet, CancellationToken.None);

            conditionMet = true;
            selector.Update();

            await wait.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(selector.Current, Is.EqualTo(before));
        }
    }
}
