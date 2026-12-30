// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using FastEnumUtility;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Synchronization.Reporting;

namespace Nethermind.Synchronization.Test.ParallelSync
{
    public partial class MultiSyncModeSelectorTestsBase
    {
        public static class Scenario
        {
            public const ulong FastSyncLag = 32;
            public const ulong LargeDistanceBehindHead = 1024;

            private static readonly ConcurrentDictionary<BlockHeader, UInt256> _totalDifficulties = new(ReferenceEqualityComparer.Instance);

            private static BlockHeader WithTotalDifficulty(BlockHeader header, UInt256 totalDifficulty)
            {
                _totalDifficulties[header] = totalDifficulty;
                return header;
            }

            public static UInt256 TotalDifficultyOf(BlockHeader header) => _totalDifficulties.GetValueOrDefault(header);

            public static BlockHeader Pivot { get; } = WithTotalDifficulty(Build.A.Block
                .WithDifficulty(1)
                .WithNumber(1024)
                .TestObject.Header, 1024);

            public static BlockHeader MidWayToPivot { get; } = WithTotalDifficulty(Build.A.Block
                .WithDifficulty(1)
                .WithNumber(512)
                .TestObject.Header, 512);

            public static BlockHeader ChainHead { get; } = WithTotalDifficulty(Build.A.Block
                .WithDifficulty(1)
                .WithNumber(Pivot.Number + 2048)
                .TestObject.Header, 3072);

            public static BlockHeader ChainHeadWrongDifficulty
            {
                get
                {
                    BlockHeader header = Build.A.Block
                        .WithDifficulty(1)
                        .WithNumber(Pivot.Number + 2048)
                        .TestObject.Header;
                    header.Hash = ChainHead.Hash;
                    return WithTotalDifficulty(header, 3200);
                }
            }

            public static BlockHeader ChainHeadParentWrongDifficulty
            {
                get
                {
                    BlockHeader header = Build.A.Block.WithDifficulty(1).WithNumber(Pivot.Number + 2048).TestObject.Header;
                    header.Hash = ChainHead.ParentHash;
                    return WithTotalDifficulty(header, 3200);
                }
            }

            public static BlockHeader FutureHead { get; } = WithTotalDifficulty(Build.A.Block
                .WithDifficulty(1)
                .WithNumber(Pivot.Number + 2048 + 128)
                .TestObject.Header, 3200);

            public static BlockHeader SlightlyFutureHead { get; } = WithTotalDifficulty(Build.A.Block
                .WithDifficulty(1)
                .WithNumber(Pivot.Number + 2048 + 4)
                .TestObject.Header, 3076);

            public static BlockHeader SlightlyFutureHeadWithFastSyncLag { get; } = WithTotalDifficulty(Build.A.Block
                .WithDifficulty(1)
                .WithNumber(ChainHead.Number + FastSyncLag + 1)
                .TestObject.Header, 3076);

            public static BlockHeader MaliciousPrePivot { get; } = WithTotalDifficulty(Build.A.Block
                .WithDifficulty(1)
                .WithNumber(512)
                .TestObject.Header, 1000000);

            public static BlockHeader NewBetterBranchWithLowerNumber { get; } = WithTotalDifficulty(Build.A.Block
                .WithDifficulty(1)
                .WithNumber(ChainHead.Number - 16)
                .TestObject.Header, 1000000);

            public static BlockHeader ValidGenesis { get; } = WithTotalDifficulty(Build.A.Block
                .WithDifficulty(1)
                .Genesis
                .TestObject.Header, 1);

            public static BlockHeader InvalidGenesis { get; } = WithTotalDifficulty(Build.A.Block
                .WithDifficulty(1)
                .Genesis
                .TestObject.Header, 1);

            public static BlockHeader InvalidGenesisWithHighTotalDifficulty { get; } = WithTotalDifficulty(Build.A.Block
                .Genesis
                .WithDifficulty((UInt256)1000000)
                .TestObject.Header, 1000000);

            public static IEnumerable<BlockHeader> ScenarioHeaders
            {
                get
                {
                    yield return Pivot;
                    yield return MidWayToPivot;
                    yield return ChainHead;
                    yield return ChainHeadWrongDifficulty;
                    yield return ChainHeadParentWrongDifficulty;
                    yield return FutureHead;
                    yield return SlightlyFutureHead;
                    yield return MaliciousPrePivot;
                    yield return NewBetterBranchWithLowerNumber;
                    yield return ValidGenesis;
                    yield return InvalidGenesis;
                    yield return InvalidGenesisWithHighTotalDifficulty;
                }
            }

            public class ScenarioBuilder
            {
                private readonly List<Func<string>> _configActions = [];

                private readonly List<Func<string>> _peeringSetups = [];

                private readonly List<Func<string>> _syncProgressSetups = [];

                private readonly List<Action> _overwrites = [];

                private readonly List<ISyncPeer> _peers = [];

                private readonly List<(ulong PivotNumber, SyncMode SyncMode)> _pivotMoves = [];

                public ISyncPeerPool SyncPeerPool { get; set; } = null!;

                public ISyncProgressResolver SyncProgressResolver { get; set; } = null!;

                public ISyncConfig SyncConfig { get; } = new TestSyncConfig();

                public IBeaconSyncStrategy BeaconSyncStrategy { get; set; } = No.BeaconSync;

                private void SetDefaults()
                {
                    SyncPeerPool = Substitute.For<ISyncPeerPool>();
                    SyncPeerPool.InitializedPeers.Returns(_peers.Select(static p => new PeerInfo(p)));
                    SyncPeerPool.AllPeers.Returns(_peers.Select(static p => new PeerInfo(p)));

                    SyncProgressResolver = Substitute.For<ISyncProgressResolver>();
                    SyncProgressResolver.ChainDifficulty.Returns(TotalDifficultyOf(ValidGenesis));
                    SyncProgressResolver.FindBestHeader().Returns(0UL);
                    SyncProgressResolver.FindBestFullBlock().Returns(0UL);
                    SyncProgressResolver.FindBestFullState().Returns(0UL);
                    SyncProgressResolver.IsLoadingBlocksFromDb().Returns(false);
                    SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.None);

                    SyncConfig.FastSync = false;
                    SyncConfig.PivotNumber = Pivot.Number;
                    SyncConfig.PivotHash = Keccak.Zero.ToString();
                    SyncConfig.SynchronizationEnabled = true;
                    SyncConfig.NetworkingEnabled = true;
                    SyncConfig.DownloadBodiesInFastSync = true;
                    SyncConfig.DownloadReceiptsInFastSync = true;
                }

                private void SetSyncPivot(ulong pivotNumber) => SyncProgressResolver.SyncPivot.Returns((pivotNumber, Keccak.Zero));

                private void AddPeeringSetup(string name, params ISyncPeer[] peers) =>
                    _peeringSetups.Add(() =>
                    {
                        foreach (ISyncPeer syncPeer in peers)
                        {
                            _peers.Add(syncPeer);
                        }

                        return name;
                    });

                private ISyncPeer AddPeer(BlockHeader header, bool isInitialized = true, string clientType = "Nethermind")
                {
                    ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
                    syncPeer.HeadHash.Returns(header.Hash);
                    syncPeer.HeadNumber.Returns(header.Number);
                    syncPeer.TotalDifficulty.Returns(TotalDifficultyOf(header));
                    syncPeer.IsInitialized.Returns(isInitialized);
                    syncPeer.ClientId.Returns(clientType);
                    return syncPeer;
                }

                public ScenarioBuilder IfThisNodeHasNeverSyncedBefore()
                {
                    _syncProgressSetups.Add(static () => "fresh start");
                    return this;
                }

                public ScenarioBuilder IfThisNodeIsFullySynced()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullState().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(ChainHead.Number);
                            SyncProgressResolver.GetTotalDifficulty(Arg.Any<Hash256>()).Returns(info =>
                            {
                                Hash256 hash = info.Arg<Hash256>();

                                foreach (BlockHeader scenarioHeader in ScenarioHeaders)
                                {
                                    if (scenarioHeader.Hash == hash)
                                    {
                                        return TotalDifficultyOf(scenarioHeader);
                                    }
                                    else if (scenarioHeader.ParentHash == hash)
                                    {
                                        return TotalDifficultyOf(scenarioHeader) - scenarioHeader.Difficulty;
                                    }
                                }

                                return null;
                            });
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns(TotalDifficultyOf(ChainHead));
                            return "fully synced node";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeRecoveredWithStateAheadOfHeaders()
                {
                    // Unclean shutdown lost the last block tree writes while the flat state WAL
                    // survived: the block tree is consistent within itself but behind the state.
                    _syncProgressSetups.Add(
                        () =>
                        {
                            ulong bestHeader = ChainHead.Number - 2;
                            SyncProgressResolver.FindBestHeader().Returns(bestHeader);
                            SyncProgressResolver.FindBestFullBlock().Returns(bestHeader);
                            SyncProgressResolver.FindBestFullState().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(bestHeader);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns(bestHeader);
                            return "recovered with state ahead of headers";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfAHeavierShorterBranchBecomesBestDuringTheSnapshot()
                {
                    // The best full block is read on the longer branch, the best header right after on the heavier one.
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(NewBetterBranchWithLowerNumber.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(ChainHead.Number, NewBetterBranchWithLowerNumber.Number);
                            SyncProgressResolver.FindBestFullState().Returns(NewBetterBranchWithLowerNumber.Number);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(NewBetterBranchWithLowerNumber.Number);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns(TotalDifficultyOf(NewBetterBranchWithLowerNumber));
                            SyncProgressResolver.When(static r => r.RecalculateProgressPointers())
                                .Do(static _ => throw new AssertionException("Progress pointers recalculated"));
                            return "heavier shorter branch became best during the snapshot";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeIsProcessingAlreadyDownloadedBlocksInFullSync()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullState().Returns(ChainHead.Number - (ulong)LargeDistanceBehindHead);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(ChainHead.Number - LargeDistanceBehindHead);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns(TotalDifficultyOf(ChainHead));
                            return "fully syncing";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfTheNodeDoesNotFinishStateSync()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(0UL);
                            SyncProgressResolver.FindBestFullState().Returns(0UL);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns(TotalDifficultyOf(ChainHead));
                            return "fully syncing";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfPeersMovedForwardBeforeThisNodeProcessedFirstFullBlock()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullState().Returns(ChainHead.Number - 2UL);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.None);
                            SyncProgressResolver.ChainDifficulty.Returns(TotalDifficultyOf(ChainHead) + (UInt256)2);
                            return "fully syncing";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeIsInTheMiddleOfFastSyncAndFastBlocks(FastBlocksState fastBlocksState = FastBlocksState.None)
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(Pivot.Number + 16);
                            SyncProgressResolver.FindBestFullBlock().Returns(0UL);
                            SyncProgressResolver.FindBestFullState().Returns(0UL);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(fastBlocksState);
                            SyncProgressResolver.ChainDifficulty.Returns(UInt256.Zero);
                            return "mid fast sync and fast blocks";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeIsBehindThePivotInFastSync()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(MidWayToPivot.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(0UL);
                            SyncProgressResolver.FindBestFullState().Returns(0UL);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.None);
                            SyncProgressResolver.ChainDifficulty.Returns(UInt256.Zero);
                            return "behind the pivot in fast sync";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeFinishedFastBlocksButNotFastSync()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(Pivot.Number + 16);
                            SyncProgressResolver.FindBestFullBlock().Returns(0UL);
                            SyncProgressResolver.FindBestFullState().Returns(0UL);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns(UInt256.Zero);
                            return "mid fast sync";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeHasBeenOfflineForLongTime()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullState().Returns(ChainHead.Number - (ulong)LargeDistanceBehindHead);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(ChainHead.Number - LargeDistanceBehindHead);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns(UInt256.Zero);
                            return "node has been offline for a long time";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder ThisNodeFinishedFastSyncButNotFastBlocks()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number - FastSyncLag);
                            SyncProgressResolver.FindBestFullBlock().Returns(0UL);
                            SyncProgressResolver.FindBestFullState().Returns(0UL);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.None);
                            SyncProgressResolver.ChainDifficulty.Returns(UInt256.Zero);
                            return "mid fast blocks but fast sync finished";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeFinishedStateSyncButNotFastBlocks(FastBlocksState fastBlocksState = FastBlocksState.None)
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number - FastSyncLag);
                            SyncProgressResolver.FindBestFullBlock().Returns(0UL);
                            SyncProgressResolver.FindBestFullState().Returns(ChainHead.Number - (ulong)FastSyncLag);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(fastBlocksState);
                            SyncProgressResolver.ChainDifficulty.Returns(UInt256.Zero);
                            return "just finished state sync but not fast blocks";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeJustFinishedStateSyncAndFastBlocks(FastBlocksState fastBlocksState = FastBlocksState.FinishedBlockAccessLists)
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number - FastSyncLag);
                            SyncProgressResolver.FindBestFullBlock().Returns(0UL);
                            SyncProgressResolver.FindBestFullState().Returns(ChainHead.Number - (ulong)FastSyncLag);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(fastBlocksState);
                            SyncProgressResolver.ChainDifficulty.Returns(UInt256.Zero);
                            return "just finished state sync and fast blocks";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeJustFinishedStateSyncCatchUp()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullState().Returns(ChainHead.Number - (ulong)FastSyncLag);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns(UInt256.Zero);
                            return "just finished state sync catch up";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeJustFinishedFastBlocksAndFastSync(FastBlocksState fastBlocksState = FastBlocksState.FinishedBlockAccessLists, bool stateFinished = false, ulong? bestHeader = null)
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            bestHeader ??= (ChainHead.Number - (ulong)FastSyncLag);
                            SyncProgressResolver.FindBestHeader().Returns(bestHeader.Value);

                            SyncProgressResolver.FindBestFullBlock().Returns(0UL);
                            SyncProgressResolver.FindBestFullState().Returns(stateFinished ? (ulong)bestHeader.Value : 0UL);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(fastBlocksState);
                            SyncProgressResolver.ChainDifficulty.Returns(UInt256.Zero);
                            return "just after fast blocks and fast sync";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeHasSyncedStateBelowThePivot()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number - (ulong)FastSyncLag);
                            SyncProgressResolver.FindBestFullBlock().Returns(0UL);
                            SyncProgressResolver.FindBestFullState().Returns(MidWayToPivot.Number);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns(UInt256.Zero);
                            return "synced state below the pivot";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeJustStartedFullSyncProcessing(FastBlocksState fastBlocksState = FastBlocksState.FinishedBlockAccessLists)
                {
                    ulong currentBlock = ChainHead.Number - FastSyncLag + 1;
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(currentBlock);
                            SyncProgressResolver.FindBestFullBlock().Returns(currentBlock);
                            SyncProgressResolver.FindBestFullState().Returns((ulong)currentBlock);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(fastBlocksState);
                            SyncProgressResolver.ChainDifficulty.Returns((UInt256)currentBlock);
                            return "just started full sync";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeJustFinishedStateSyncButBehindHeader(FastBlocksState fastBlocksState = FastBlocksState.FinishedBlockAccessLists)
                {
                    ulong currentBlock = ChainHead.Number - FastSyncLag;
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(currentBlock);
                            SyncProgressResolver.FindBestFullBlock().Returns(0UL); //no full blocks available
                            SyncProgressResolver.FindBestFullState().Returns((ulong)(currentBlock - 4)); //pivot is set to header, but then header follows the head of the chain
                            SyncProgressResolver.FindBestProcessedBlock().Returns(0UL);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(fastBlocksState);
                            SyncProgressResolver.ChainDifficulty.Returns((UInt256)currentBlock);
                            return "just started full sync";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeRecentlyStartedFullSyncProcessing(FastBlocksState fastBlocksState = FastBlocksState.FinishedBlockAccessLists)
                {
                    ulong currentBlock = ChainHead.Number - FastSyncLag / 2;
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullState().Returns((ulong)currentBlock);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(currentBlock);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(fastBlocksState);
                            SyncProgressResolver.ChainDifficulty.Returns((UInt256)currentBlock);
                            return "recently started full sync";
                        }
                    );
                    return this;
                }

                /// <summary>
                /// Chains without a block reward (and without withdrawals) do not update the state root on empty blocks
                /// </summary>
                /// <returns></returns>
                public ScenarioBuilder IfThisNodeRecentlyStartedFullSyncProcessingOnEmptyChainWithoutBlockRewards()
                {
                    // so the state root check can think that state root is after processed
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullState().Returns(ChainHead.Number - (ulong)FastSyncLag + 1UL);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(ChainHead.Number - FastSyncLag);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns((UInt256)ChainHead.Number - FastSyncLag);
                            return "recently started full sync on empty chain without block rewards";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfThisNodeHasStateThatIsFarInThePast()
                {
                    // this is a scenario when we actually have state but the lookup depth is limiting
                    // our ability to find out at what level the state is
                    ulong currentBlock = ChainHead.Number - LargeDistanceBehindHead;
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullState().Returns(0UL);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(currentBlock);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns((UInt256)currentBlock);
                            return "state far in the past";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder IfTheSyncProgressIsCorrupted()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestFullBlock().Returns(ChainHead.Number);

                            SyncProgressResolver.FindBestFullState().Returns(ChainHead.Number - 1UL);
                            SyncProgressResolver.FindBestProcessedBlock().Returns(ChainHead.Number);
                            SyncProgressResolver.IsFastBlocksFinished().Returns(FastBlocksState.FinishedBlockAccessLists);
                            SyncProgressResolver.ChainDifficulty.Returns((UInt256)ChainHead.Number);
                            return "corrupted progress";
                        }
                    );

                    return this;
                }

                public ScenarioBuilder WhenHeaderIsFarFromHead()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number - 1000UL);
                            return "header is far from the HEAD";
                        }
                    );
                    return this;
                }

                public ScenarioBuilder AndAPeerWithGenesisOnlyIsKnown()
                {
                    AddPeeringSetup("genesis network", AddPeer(ValidGenesis));
                    return this;
                }

                public ScenarioBuilder AndAPeerWithHighDiffGenesisOnlyIsKnown()
                {
                    AddPeeringSetup("malicious genesis network", AddPeer(InvalidGenesisWithHighTotalDifficulty));
                    return this;
                }

                public ScenarioBuilder AndGoodPeersAreKnown()
                {
                    AddPeeringSetup("good network", AddPeer(ChainHead));
                    return this;
                }

                public ScenarioBuilder AndPeersMovedForward()
                {
                    AddPeeringSetup("peers moved forward", AddPeer(FutureHead));
                    return this;
                }

                public ScenarioBuilder AndPeersMovedSlightlyForward()
                {
                    AddPeeringSetup("peers moved slightly forward", AddPeer(SlightlyFutureHead));
                    return this;
                }

                public ScenarioBuilder AndPeersMovedSlightlyForwardWithFastSyncLag()
                {
                    AddPeeringSetup("peers moved slightly forward", AddPeer(SlightlyFutureHeadWithFastSyncLag));
                    return this;
                }

                public ScenarioBuilder PeersFromDesirableBranchAreKnown()
                {
                    AddPeeringSetup("better branch", AddPeer(NewBetterBranchWithLowerNumber));
                    return this;
                }

                public ScenarioBuilder PeersWithWrongDifficultyAreKnown()
                {
                    AddPeeringSetup("wrong difficulty", AddPeer(ChainHeadWrongDifficulty), AddPeer(ChainHeadParentWrongDifficulty));
                    return this;
                }

                public ScenarioBuilder AndDesirablePrePivotPeerIsKnown()
                {
                    AddPeeringSetup("good network", AddPeer(MaliciousPrePivot));
                    return this;
                }

                public ScenarioBuilder AndPeersAreOnlyUsefulForFastBlocks()
                {
                    AddPeeringSetup("network for fast blocks only", AddPeer(MidWayToPivot));
                    return this;
                }

                public ScenarioBuilder AndNoPeersAreKnown()
                {
                    AddPeeringSetup("empty network");
                    return this;
                }

                public ScenarioBuilder AndAPeerExactlyAtThePivotIsKnown()
                {
                    AddPeeringSetup("peer at pivot", AddPeer(Pivot));
                    return this;
                }

                public ScenarioBuilder WhenStaticSnapPivotIsConfigured()
                {
                    _configActions.Add(() =>
                    {
                        SyncConfig.FastSync = true;
                        SyncConfig.SnapSync = true;
                        SyncConfig.StaticSnapPivot = true;
                        return "static snap pivot";
                    });

                    return this;
                }

                /// <summary>
                /// After the initial mode is checked, moves the sync pivot to <paramref name="pivotNumber"/>,
                /// updates the same selector again and expects <paramref name="syncMode"/>.
                /// </summary>
                public ScenarioBuilder AndThenThePivotMovesTo(ulong pivotNumber, SyncMode syncMode)
                {
                    _pivotMoves.Add((pivotNumber, syncMode));
                    return this;
                }

                public ScenarioBuilder WhenSynchronizationIsDisabled()
                {
                    _overwrites.Add(() => SyncConfig.SynchronizationEnabled = false);
                    return this;
                }

                public ScenarioBuilder WhenStateAndBestHeaderCanBeBeDifferent(int maxBlockDiff)
                {
                    _overwrites.Add(() => SyncConfig.HeaderStateDistance = (ulong)maxBlockDiff);
                    return this;
                }

                public ScenarioBuilder ThenInAnySyncConfiguration()
                {
                    WhenFullArchiveSyncIsConfigured();
                    When_FastSync_NoSnapSync_Configured();
                    return this;
                }

                public ScenarioBuilder ThenInAnyFastSyncConfiguration()
                {
                    When_FastSync_NoSnapSync_Configured();
                    return this;
                }

                public ScenarioBuilder WhateverThePeerPoolLooks()
                {
                    AndNoPeersAreKnown();
                    AndGoodPeersAreKnown();
                    AndPeersMovedForward();
                    AndPeersMovedSlightlyForward();
                    AndDesirablePrePivotPeerIsKnown();
                    AndAPeerWithHighDiffGenesisOnlyIsKnown();
                    AndAPeerWithGenesisOnlyIsKnown();
                    AndPeersAreOnlyUsefulForFastBlocks();
                    PeersFromDesirableBranchAreKnown();
                    return this;
                }

                public ScenarioBuilder WhateverTheSyncProgressIs()
                {
                    IReadOnlyList<FastBlocksState> fastBlocksStates = FastEnum.GetValues<FastBlocksState>();
                    IfThisNodeHasBeenOfflineForLongTime();
                    IfThisNodeHasNeverSyncedBefore();
                    IfThisNodeIsFullySynced();
                    IfThisNodeIsProcessingAlreadyDownloadedBlocksInFullSync();
                    IfThisNodeIsInTheMiddleOfFastSyncAndFastBlocks();
                    IfThisNodeFinishedFastBlocksButNotFastSync();
                    fastBlocksStates.ForEach(s => IfThisNodeJustFinishedFastBlocksAndFastSync(s));
                    IfThisNodeFinishedStateSyncButNotFastBlocks();
                    fastBlocksStates.ForEach(s => IfThisNodeJustFinishedStateSyncAndFastBlocks(s));
                    fastBlocksStates.ForEach(s => IfThisNodeJustStartedFullSyncProcessing(s));
                    fastBlocksStates.ForEach(s => IfThisNodeRecentlyStartedFullSyncProcessing(s));
                    IfTheSyncProgressIsCorrupted();
                    IfThisNodeJustFinishedStateSyncCatchUp();
                    IfThisNodeHasStateThatIsFarInThePast();
                    IfThisNodeRecentlyStartedFullSyncProcessingOnEmptyChainWithoutBlockRewards();
                    return this;
                }

                public ScenarioBuilder When_FastSync_NoSnapSync_Configured()
                {
                    _configActions.Add(() =>
                    {
                        SyncConfig.FastSync = true;
                        SyncConfig.SnapSync = false;
                        return "fast sync with fast blocks";
                    });

                    return this;
                }

                public ScenarioBuilder WhenSnapSyncIsConfigured()
                {
                    _configActions.Add(() =>
                    {
                        SyncConfig.FastSync = true;
                        SyncConfig.SnapSync = true;
                        return "snap sync with fast blocks";
                    });

                    return this;
                }

                public ScenarioBuilder WhenFastSyncIsConfigured()
                {
                    _configActions.Add(() =>
                    {
                        SyncConfig.FastSync = true;
                        return "fast sync with fast blocks";
                    });

                    return this;
                }

                public ScenarioBuilder WhenFullArchiveSyncIsConfigured()
                {
                    _configActions.Add(() =>
                    {
                        SyncConfig.FastSync = false;
                        return "full archive";
                    });

                    return this;
                }

                public ScenarioBuilder WhenInBeaconSyncMode(BeaconSync mode = BeaconSync.None)
                {
                    BeaconSyncStrategy = Substitute.For<IBeaconSyncStrategy>();
                    if (mode == BeaconSync.Headers)
                    {
                        BeaconSyncStrategy.ShouldBeInBeaconHeaders().Returns(true);
                    }
                    else if (mode == BeaconSync.ControlMode)
                    {
                        BeaconSyncStrategy.ShouldBeInBeaconModeControl().Returns(true);
                    }

                    return this;
                }

                public ScenarioBuilder WhenBeaconProcessDestinationWithinFastSyncLag()
                {
                    _syncProgressSetups.Add(
                        () =>
                        {
                            BeaconSyncStrategy = Substitute.For<IBeaconSyncStrategy>();
                            BeaconSyncStrategy.GetTargetBlockHeight().Returns(ChainHead.Number);
                            SyncProgressResolver.FindBestHeader().Returns(ChainHead.Number - FastSyncLag);
                            SyncProgressResolver.IsFastBlocksHeadersFinished().Returns(true);
                            return "beacon process destination with fast sync lag";
                        }
                    );

                    return this;
                }

                public void TheSyncModeShouldBe(SyncMode syncMode)
                {
                    void Test()
                    {
                        SetSyncPivot(Pivot.Number);
                        foreach (Action overwrite in _overwrites)
                        {
                            overwrite.Invoke();
                        }

                        TotalDifficultyBetterPeerStrategy bestPeerStrategy = new(LimboLogs.Instance);
                        SyncStatus syncStatus = SyncStatus.None;
                        ISyncReport syncReport = Substitute.For<ISyncReport>();
                        syncReport.When(static r => r.SetSyncStatus(SyncStatus.Selected, Arg.Any<SyncStatus>())).Do(call => syncStatus = call.ArgAt<SyncStatus>(1));
                        MultiSyncModeSelector selector = new(SyncProgressResolver, SyncPeerPool, SyncConfig, BeaconSyncStrategy, bestPeerStrategy, syncReport, LimboLogs.Instance);
                        selector.StopAsync().Wait();
                        selector.Update();
                        Assert.That((selector.Current, syncStatus), Is.EqualTo((syncMode, (SyncStatus)syncMode)), "the status mirrors the mode");

                        foreach ((ulong pivotNumber, SyncMode syncModeAfterMove) in _pivotMoves)
                        {
                            SetSyncPivot(pivotNumber);
                            selector.Update();
                            Assert.That(selector.Current, Is.EqualTo(syncModeAfterMove), $"after the pivot moved to {pivotNumber}");
                        }
                    }

                    SetDefaults();

                    if (_syncProgressSetups.Count == 0 || _peeringSetups.Count == 0 || _configActions.Count == 0)
                        throw new ArgumentException($"Invalid test configuration. _syncProgressSetups.Count {_syncProgressSetups.Count}, _peeringSetups.Count {_peeringSetups.Count}, _configActions.Count {_configActions.Count}");
                    foreach (Func<string> syncProgressSetup in _syncProgressSetups)
                    {
                        foreach (Func<string> peeringSetup in _peeringSetups)
                        {
                            foreach (Func<string> configSetups in _configActions)
                            {
                                syncProgressSetup.Invoke();
                                peeringSetup.Invoke();
                                configSetups.Invoke();

                                Test();
                            }
                        }
                    }
                }

                public ScenarioBuilder WhenConsensusRequiresToWaitForHeaders(bool needToWaitForHeaders)
                {
                    SyncConfig.NeedToWaitForHeader = needToWaitForHeaders;
                    return this;
                }

            }

            public static ScenarioBuilder GoesLikeThis(bool needToWaitForHeaders) =>
                new ScenarioBuilder().WhenConsensusRequiresToWaitForHeaders(needToWaitForHeaders);
        }

        public enum BeaconSync
        {
            None,
            Headers,
            ControlMode
        }
    }
}
