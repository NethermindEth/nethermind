// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.FlatFiles;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.Facade.Filters;
using Nethermind.Facade.Filters.Topics;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.State.Repositories;
using Nethermind.Synchronization;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Reporting;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.History.Test;

public class HistoryPrunerTests
{
    private const long SecondsPerSlot = 1;
    private const ulong BeaconGenesisBlockNumber = 50;
    private static readonly IBlocksConfig BlocksConfig = new BlocksConfig()
    {
        SecondsPerSlot = SecondsPerSlot
    };

    private static readonly ISyncConfig SyncConfig = new SyncConfig()
    {
        AncientBodiesBarrier = BeaconGenesisBlockNumber,
        AncientReceiptsBarrier = BeaconGenesisBlockNumber,
        PivotNumber = 100,
        SnapSync = true
    };

    private static ISyncConfig CreateFullSyncConfig() => new SyncConfig()
    {
        AncientBodiesBarrier = BeaconGenesisBlockNumber,
        AncientReceiptsBarrier = BeaconGenesisBlockNumber,
        PivotNumber = 100,
        FastSync = false,
        SnapSync = false
    };

    private static IEnumerable<TestCaseData> PruningCasesWithFlatFiles()
    {
        foreach (TestCaseData testCase in PruningCases())
        {
            yield return new TestCaseData([.. testCase.Arguments, false]).SetName(testCase.TestName);
            yield return new TestCaseData([.. testCase.Arguments, true]).SetName($"{testCase.TestName}_with_flat_files");
        }
    }

    private static IEnumerable<TestCaseData> PruningCases()
    {
        const uint blocks = 100;

        yield return new TestCaseData(
            new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 },
            /*syncPivot:*/ blocks,
            /*primeWithOldestRead:*/ true,
            /*expectedPruneBelow:*/ 36UL,
            /*finalCutoff:*/ 36UL
        ).SetName("Can_prune_blocks_older_than_specified_epochs");

        yield return new TestCaseData(
            new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 },
            /*syncPivot:*/ blocks,
            /*primeWithOldestRead:*/ false, // regression: pruner must self-bootstrap without external OldestBlockHeader call
            /*expectedPruneBelow:*/ 36UL,
            /*finalCutoff:*/ 36UL
        ).SetName("Can_prune_without_prior_oldest_block_read");

        yield return new TestCaseData(
            new HistoryConfig { Pruning = PruningModes.UseAncientBarriers, RetentionEpochs = 100 /* no effect in UseAncientBarriers mode */, PruningInterval = 0 },
            /*syncPivot:*/ blocks,
            /*primeWithOldestRead:*/ true,
            /*expectedPruneBelow:*/ BeaconGenesisBlockNumber,
            /*finalCutoff:*/ BeaconGenesisBlockNumber
        ).SetName("Can_prune_to_ancient_barriers");

        yield return new TestCaseData(
            new HistoryConfig { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0 },
            /*syncPivot:*/ 20UL, // below BeaconGenesisBlockNumber — sync pivot caps the prune boundary
            /*primeWithOldestRead:*/ true,
            /*expectedPruneBelow:*/ 20UL,
            /*finalCutoff:*/ 20UL
        ).SetName("Prunes_up_to_sync_pivot");

        // 5 epochs × 32 slots = 160 blocks of retention > chain length (100) — CalculateRollingCutoff
        // Retention window (5 × 32 = 160 blocks) exceeds chain length (100), so the cutoff is clamped to 0 and no pruning occurs.
        yield return new TestCaseData(
            new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 5, PruningInterval = 0 },
            /*syncPivot:*/ blocks,
            /*primeWithOldestRead:*/ false,
            /*expectedPruneBelow:*/ 1UL,
            /*finalCutoff:*/ 0UL
        ).SetName("Rolling_mode_with_retention_larger_than_chain_age_does_not_prune");
    }

    private static IEnumerable<TestCaseData> BalPruningCases()
    {
        // head=100, SlotsPerEpoch=32 → block cutoff = 100 - (retentionEpochs + 1)*32, BAL cutoff = 100 - (balRetentionEpochs + 1)*32 (clamped at 0)
        yield return new TestCaseData(
            new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, BalRetentionEpochs = 0, PruningInterval = 0 },
            /*expectedBlocksPointer:*/ 36UL,
            /*expectedBalsPointer:*/ 68UL
        ).SetName("Bals_pruned_past_block_cutoff_when_bal_retention_is_shorter");

        yield return new TestCaseData(
            new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, BalRetentionEpochs = 1, PruningInterval = 0 },
            /*expectedBlocksPointer:*/ 36UL,
            /*expectedBalsPointer:*/ 36UL
        ).SetName("Bals_pruned_alongside_blocks_when_cutoffs_equal");

        yield return new TestCaseData(
            new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 0, BalRetentionEpochs = 1, PruningInterval = 0 },
            /*expectedBlocksPointer:*/ 68UL,
            /*expectedBalsPointer:*/ 68UL
        ).SetName("Bals_forced_forward_when_block_retention_is_shorter");

        yield return new TestCaseData(
            new HistoryConfig { Pruning = PruningModes.UseAncientBarriers, BalRetentionEpochs = 0, PruningInterval = 0 },
            /*expectedBlocksPointer:*/ BeaconGenesisBlockNumber,
            /*expectedBalsPointer:*/ 68UL
        ).SetName("Bals_use_separate_rolling_cutoff_in_ancient_barriers_mode");
    }

    [TestCaseSource(nameof(BalPruningCases))]
    public async Task Bal_pruning_uses_separate_cutoff(
        IHistoryConfig historyConfig,
        ulong expectedBlocksPointer,
        ulong expectedBalsPointer)
    {
        const int blocks = 100;

        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(historyPruner.OldestBlockHeader, Is.Not.Null, "OldestBlockHeader should not be null");
            Assert.That(historyPruner.OldestBlockHeader?.Number, Is.EqualTo(expectedBlocksPointer));
            Assert.That(historyPruner.BalsDeletePointer, Is.EqualTo(expectedBalsPointer));
            Assert.That(historyPruner.BalCutoffBlockNumber, Is.GreaterThanOrEqualTo(expectedBalsPointer));
        }
    }

    private const ulong BalOnlyHead = 500_000;

    // Head 500_000, plus one epoch of slack: the 14299-epoch chain floor keeps 457_600 blocks, a one-epoch retention keeps 64.
    [TestCase(null, PruningMode.Hybrid, true, 42_400UL)]
    [TestCase(1u, PruningMode.Hybrid, true, 499_936UL)]
    [TestCase(uint.MaxValue, PruningMode.Hybrid, true, 0UL)] // keeps them all
    [TestCase(null, PruningMode.None, true, null)] // archive keeps them by default
    [TestCase(1u, PruningMode.None, true, 499_936UL)]
    [TestCase(uint.MaxValue, PruningMode.None, true, 0UL)]
    [TestCase(null, PruningMode.Hybrid, false, null)]
    [TestCase(null, PruningMode.None, false, null)]
    public void Bals_are_pruned_when_history_pruning_is_disabled(uint? balRetentionEpochs, PruningMode stateMode, bool chainHasAccessLists, ulong? expectedCutoff)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IReceiptPruner receiptPruner = Substitute.For<IReceiptPruner>();
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        using IContainer container = CreateBalOnlyContainer(blockTree, receiptPruner, balStore, balRetentionEpochs, stateMode, chainHasAccessLists);
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();
        IDb metadataDb = container.Resolve<IDbProvider>().MetadataDb;

        pruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pruner.BalCutoffBlockNumber, Is.EqualTo(expectedCutoff));
            Assert.That(pruner.CutoffBlockNumber, Is.Null);
            if (expectedCutoff is > 1 and { } cutoff)
            {
                balStore.Received(1).DeleteRange(1, cutoff);
                Assert.That(pruner.BalsDeletePointer, Is.EqualTo(cutoff));
                Assert.That(RlpCodec.Read(metadataDb.Get(MetadataDbKeys.BlockAccessListPruningDeletePointer)!, static (ref RlpReader r) => r.DecodeULong()), Is.EqualTo(cutoff));
            }
            else
            {
                balStore.DidNotReceive().DeleteRange(Arg.Any<ulong>(), Arg.Any<ulong>());
            }

            receiptPruner.DidNotReceive().RemoveReceiptsRange(Arg.Any<ulong>(), Arg.Any<ulong>());
            blockTree.DidNotReceive().DeleteOldBlockRange(Arg.Any<ulong>(), Arg.Any<ulong>());
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningDeletePointer), Is.False);
        }
    }

    [Test]
    public void Bal_only_pruning_resumes_from_persisted_pointer()
    {
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        using IContainer container = CreateBalOnlyContainer(Substitute.For<IBlockTree>(), Substitute.For<IReceiptPruner>(), balStore);
        container.Resolve<IDbProvider>().MetadataDb.Set(MetadataDbKeys.BlockAccessListPruningDeletePointer, Rlp.Encode(30_000UL));
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();

        pruner.TryPruneHistory(CancellationToken.None);

        balStore.Received(1).DeleteRange(30_000, 42_400);
        balStore.DidNotReceive().DeleteRange(Arg.Is<ulong>(static from => from < 30_000), Arg.Any<ulong>());
    }

    [TestCase(false, 400_000UL)]
    [TestCase(true, 499_936UL)]
    public void Bal_only_pruning_uses_the_expected_upper_bound(bool fullSync, ulong expectedUpperBound)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        using IContainer container = CreateBalOnlyContainer(blockTree, Substitute.For<IReceiptPruner>(), balStore, balRetentionEpochs: 1, fullSync: fullSync);
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();

        blockTree.SyncPivot.Returns((400_000UL, Keccak.Zero));

        pruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            balStore.Received(1).DeleteRange(1, expectedUpperBound);
            Assert.That(pruner.BalsDeletePointer, Is.EqualTo(expectedUpperBound));
        }
    }

    [Test]
    public void Bal_admission_floor_survives_rewind_before_pruning_pointer_is_saved()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        using IContainer container = CreateBalOnlyContainer(blockTree, Substitute.For<IReceiptPruner>(), balStore);
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();
        balStore.When(static store => store.DeleteRange(1, 42_400)).Do(_ =>
        {
            blockTree.Head.Returns(Build.A.Block.WithNumber(BalOnlyHead - 1).TestObject);
            Assert.That(pruner.BalCutoffBlockNumber, Is.EqualTo(42_400UL));
        });

        pruner.TryPruneHistory(CancellationToken.None);

        Assert.That(pruner.BalCutoffBlockNumber, Is.EqualTo(42_400UL));
    }

    [Test]
    public void Delayed_bal_response_after_pruning_and_head_rewind_is_skipped()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        balStore.WriteLock.Returns(new Lock());
        using IContainer container = CreateBalOnlyContainer(blockTree, Substitute.For<IReceiptPruner>(), balStore, balRetentionEpochs: 0);
        blockTree.Head.Returns(Build.A.Block.WithNumber(32).TestObject);
        blockTree.SyncPivot.Returns((3UL, TestItem.KeccakA));
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();
        byte[] encodedBal = [0xc0];
        BlockHeader header = Build.A.BlockHeader.WithNumber(2).WithBlockAccessListHash(Keccak.Compute(encodedBal)).TestObject;
        blockTree.FindHeader(header.Hash!, blockNumber: 2).Returns(header);
        SyncConfig syncConfig = new() { FastSync = true, PivotNumber = 3 };
        using ILifetimeScope scope = container.BeginLifetimeScope(builder => builder
            .AddModule(new SynchronizerModule(syncConfig))
            .AddSingleton<ISyncConfig>(syncConfig)
            .AddSingleton(Substitute.For<ISyncPointers>())
            .AddSingleton(Substitute.For<ISyncPeerPool>())
            .AddSingleton<ISyncReport>(new NullSyncReport()));
        BlockAccessListsSyncFeed feed = (BlockAccessListsSyncFeed)scope.Resolve<IBarrierSyncFeed<BlockAccessListsSyncBatch>>();
        feed.InitializeFeed();
        using BlockAccessListsSyncBatch batch = new([new BlockInfo(header.Hash!, 0) { BlockNumber = 2 }])
        {
            Response = new ArrayPoolList<byte[]?>([encodedBal])
        };

        blockTree.Head.Returns(Build.A.Block.WithNumber(35).TestObject);
        pruner.TryPruneHistory(CancellationToken.None);
        blockTree.Head.Returns(Build.A.Block.WithNumber(34).TestObject);
        feed.HandleResponse(batch);

        using (Assert.EnterMultipleScope())
        {
            balStore.Received(1).DeleteRange(1, 3);
            balStore.DidNotReceive().Insert(2UL, header.Hash!, Arg.Any<byte[]>());
        }
    }

    [Test]
    public void Persisted_bal_admission_floor_respects_chain_support_before_first_pruning_pass([Values] bool chainHasAccessLists)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        using IContainer container = CreateBalOnlyContainer(blockTree, Substitute.For<IReceiptPruner>(), balStore, chainHasAccessLists: chainHasAccessLists);
        container.Resolve<IDbProvider>().MetadataDb.Set(MetadataDbKeys.BlockAccessListPruningDeletePointer, Rlp.Encode(42_400UL));
        blockTree.Head.Returns(Build.A.Block.WithNumber(BalOnlyHead - 1).TestObject);

        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pruner.BalCutoffBlockNumber, Is.EqualTo(chainHasAccessLists ? 42_400UL : (ulong?)null));
            balStore.DidNotReceive().DeleteRange(Arg.Any<ulong>(), Arg.Any<ulong>());
        }
    }

    [Test]
    public void Bal_only_pruning_stops_at_the_sync_pivot()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        using IContainer container = CreateBalOnlyContainer(blockTree, Substitute.For<IReceiptPruner>(), balStore, balRetentionEpochs: 1);
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();
        blockTree.SyncPivot.Returns((400_000UL, Keccak.Zero));

        pruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            balStore.Received(1).DeleteRange(1, 400_000);
            Assert.That(pruner.BalsDeletePointer, Is.EqualTo(400_000UL));
        }
    }

    [Test]
    public void Bal_only_full_sync_honors_interval_after_the_first_pass()
    {
        ulong head = BalOnlyHead;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        using IContainer container = CreateBalOnlyContainer(
            blockTree,
            Substitute.For<IReceiptPruner>(),
            balStore,
            balRetentionEpochs: 1,
            pruningInterval: 1,
            fullSync: true);
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();
        blockTree.Head.Returns(_ => Build.A.Block.WithNumber(head).TestObject);
        blockTree.SyncPivot.Returns((BalOnlyHead + 100, Keccak.Zero));

        pruner.TryPruneHistory(CancellationToken.None);
        head++;
        pruner.TryPruneHistory(CancellationToken.None);

        balStore.Received(1).DeleteRange(1, 499_936);
        Assert.That(pruner.BalsDeletePointer, Is.EqualTo(499_936UL));
    }

    [Test]
    public async Task Scheduled_pass_prunes_bals_when_history_pruning_is_disabled()
    {
        TaskCompletionSource deleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        balStore.When(static s => s.DeleteRange(Arg.Any<ulong>(), Arg.Any<ulong>())).Do(_ => deleted.TrySetResult());
        await using BackgroundTaskScheduler scheduler = new(Substitute.For<IBranchProcessor>(), Substitute.For<IChainHeadInfoProvider>(), 1, 8192, LimboLogs.Instance);
        using IContainer container = CreateBalOnlyContainer(Substitute.For<IBlockTree>(), Substitute.For<IReceiptPruner>(), balStore, scheduler: scheduler);
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();

        pruner.SchedulePruneHistory();

        await deleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        balStore.Received(1).DeleteRange(1, 42_400);
    }

    // The cutoff is 42_400; heights below the fork never held access lists, so they are skipped rather than swept with range deletes.
    [TestCase(450_000UL, false)]
    [TestCase(42_400UL, false)]
    [TestCase(42_399UL, true)]
    public void Bal_pruning_moves_past_heights_before_the_fork_without_deleting(ulong forkBlock, bool deletes)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        using IContainer container = CreateBalOnlyContainer(blockTree, Substitute.For<IReceiptPruner>(), balStore);
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();
        IDb metadataDb = container.Resolve<IDbProvider>().MetadataDb;
        blockTree.FindHeader(Arg.Any<ulong>(), BlockTreeLookupOptions.RequireCanonical).Returns(call =>
        {
            ulong number = call.Arg<ulong>();
            BlockHeaderBuilder header = Build.A.BlockHeader.WithNumber(number);
            return (number >= forkBlock ? header.WithBlockAccessListHash(Keccak.OfAnEmptySequenceRlp) : header).TestObject;
        });

        pruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            balStore.Received(deletes ? 1 : 0).DeleteRange(Arg.Any<ulong>(), Arg.Any<ulong>());
            if (deletes) balStore.Received(1).DeleteRange(1, 42_400);
            Assert.That(pruner.BalsDeletePointer, Is.EqualTo(42_400UL));
            Assert.That(RlpCodec.Read(metadataDb.Get(MetadataDbKeys.BlockAccessListPruningDeletePointer)!, static (ref RlpReader r) => r.DecodeULong()), Is.EqualTo(42_400UL));
        }
    }

    [Test]
    public async Task Scheduled_bal_only_pass_waits_for_a_head_with_an_access_list()
    {
        const ulong postForkHead = BalOnlyHead + 100_000;
        const ulong postForkCutoff = 142_400;
        TaskCompletionSource deleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource anyDelete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        balStore.When(static s => s.DeleteRange(Arg.Any<ulong>(), Arg.Any<ulong>())).Do(_ => anyDelete.TrySetResult());
        balStore.When(static s => s.DeleteRange(Arg.Any<ulong>(), postForkCutoff)).Do(_ => deleted.TrySetResult());
        await using BackgroundTaskScheduler scheduler = new(Substitute.For<IBranchProcessor>(), Substitute.For<IChainHeadInfoProvider>(), 1, 8192, LimboLogs.Instance);
        using IContainer container = CreateBalOnlyContainer(blockTree, Substitute.For<IReceiptPruner>(), balStore, scheduler: scheduler);
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();
        blockTree.SyncPivot.Returns((postForkHead, Keccak.Zero));

        // Before the fork the head has no access list, so nothing is scheduled.
        blockTree.Head.Returns(Build.A.Block.WithNumber(BalOnlyHead).TestObject);
        pruner.SchedulePruneHistory();
        // Gives a wrongly scheduled pass time to land before the head moves; the guarded path never schedules one.
        Assert.That(await Task.WhenAny(anyDelete.Task, Task.Delay(TimeSpan.FromMilliseconds(500))), Is.Not.SameAs(anyDelete.Task));

        blockTree.Head.Returns(Build.A.Block.WithNumber(postForkHead).WithBlockAccessListHash(Keccak.OfAnEmptySequenceRlp).TestObject);
        pruner.SchedulePruneHistory();

        await deleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            balStore.Received(1).DeleteRange(1, postForkCutoff);
            balStore.DidNotReceive().DeleteRange(Arg.Any<ulong>(), 42_400);
        }
    }

    [TestCase(HistoryRetentionConstants.HistoryPruneEpochs, 42_400UL)]
    [TestCase(15_000UL, 19_968UL)]
    public void Default_bal_retention_is_the_chain_floor(ulong minBalRetentionEpochs, ulong expectedCutoff)
    {
        using IContainer container = CreateBalOnlyContainer(Substitute.For<IBlockTree>(), Substitute.For<IReceiptPruner>(), Substitute.For<IBlockAccessListStore>(), minBalRetentionEpochs: minBalRetentionEpochs);
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();

        Assert.That(pruner.BalCutoffBlockNumber, Is.EqualTo(expectedCutoff));
    }

    // With no cutoff, so that the files also hold what the test prunes.
    private static void MoveEverythingToFiles(BasicTestBlockchain testBlockchain, List<Hash256> blockHashes)
    {
        // Only what is in the database moves.
        testBlockchain.Container.Resolve<IDeferredBlockDataWriter>().Drain();
        foreach (string name in new[] { DbNames.Blocks, DbNames.Receipts, DbNames.BlockAccessLists })
        {
            testBlockchain.Container.ResolveKeyed<TieredBlockDataStore>(name).MoveToPivot(CancellationToken.None);
        }

        ulong syncPivot = testBlockchain.BlockTree.SyncPivot.BlockNumber;
        using (Assert.EnterMultipleScope())
        {
            foreach (string name in new[] { DbNames.Blocks, DbNames.Receipts })
            {
                IFlatFileStore files = testBlockchain.Container.ResolveKeyed<IFlatFileStore>(name);
                for (ulong number = 1; number <= syncPivot; number++) Assert.That(files.Contains(number, blockHashes[(int)number]), Is.True, $"{name} {number}");
            }
        }
    }

    private static IContainer CreateBalOnlyContainer(
        IBlockTree blockTree,
        IReceiptPruner receiptPruner,
        IBlockAccessListStore balStore,
        uint? balRetentionEpochs = null,
        PruningMode stateMode = PruningMode.Hybrid,
        bool chainHasAccessLists = true,
        IBackgroundTaskScheduler? scheduler = null,
        ulong minBalRetentionEpochs = HistoryRetentionConstants.HistoryPruneEpochs,
        ulong pruningInterval = 0,
        bool fullSync = false)
    {
        blockTree.SyncPivot.Returns((BalOnlyHead, Keccak.Zero));
        blockTree.Head.Returns(Build.A.Block.WithNumber(BalOnlyHead).WithBlockAccessListHash(Keccak.OfAnEmptySequenceRlp).TestObject);
        // Lowered to an explicit retention so short windows pass the floor check.
        minBalRetentionEpochs = ulong.Min(minBalRetentionEpochs, balRetentionEpochs ?? ulong.MaxValue);
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new TestNethermindModule(
                new HistoryConfig { Pruning = PruningModes.Disabled, BalRetentionEpochs = balRetentionEpochs, PruningInterval = pruningInterval },
                new PruningConfig { Mode = stateMode },
                BlocksConfig,
                fullSync ? CreateFullSyncConfig() : SyncConfig))
            .AddSingleton<ISpecProvider>(new TestSpecProvider(new ReleaseSpec { IsEip7928Enabled = chainHasAccessLists, MinBalRetentionEpochs = minBalRetentionEpochs }))
            .AddSingleton(blockTree)
            .AddSingleton(receiptPruner)
            .AddSingleton(balStore)
            .AddSingleton(scheduler ?? Substitute.For<IBackgroundTaskScheduler>())
            .AddSingleton(Substitute.For<IBlockProcessingQueue>())
            .AddSingleton<IPrunedReceiptRetention>(NullPrunedReceiptRetention.Instance);
        // Full sync prunes up to the durable state checkpoint, which a mocked tree never advances.
        if (fullSync)
            builder.AddSingleton<IStateBoundary>(new TestStateBoundary { BestPersistedState = BalOnlyHead });
        return builder.Build();
    }

    [TestCase(100UL, 1u, 36UL)]
    [TestCase(100UL, 4u, 0UL)] // negative pre-clamp
    [TestCase(100UL, 0u, 68UL)] // the extra epoch of slack
    public async Task Bal_cutoff_block_number_uses_separate_retention(ulong head, uint balRetentionEpochs, ulong expectedCutoff)
    {
        IHistoryConfig historyConfig = new HistoryConfig
        {
            Pruning = PruningModes.Rolling,
            RetentionEpochs = 1, // intentionally differs from balRetentionEpochs
            BalRetentionEpochs = balRetentionEpochs,
            PruningInterval = 0
        };

        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, (int)head, syncPivot: head);
        IHistoryPruner historyPruner = testBlockchain.Container.Resolve<IHistoryPruner>();

        Assert.That(historyPruner.BalCutoffBlockNumber, Is.EqualTo(expectedCutoff));
    }

    [Test]
    public async Task Pruning_a_processed_side_block_reports_unavailable_receipts()
    {
        IHistoryConfig historyConfig = new HistoryConfig
        {
            Pruning = PruningModes.Rolling,
            RetentionEpochs = 1,
            PruningInterval = 0
        };
        // Register the side branch while its height is inside the retained history window.
        using BasicTestBlockchain chain = await CreateBlockchainWithBlocks(historyConfig, blocks: 20);

        IBlockTree tree = chain.BlockTree;
        Block sideBlock = HistoryTestHelpers.CreateProcessedOrphan(chain, 19, TestItem.AddressE);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.WasProcessed(sideBlock.Number, sideBlock.Hash!), Is.True);
            Assert.That(tree.IsMainChain(sideBlock.Header), Is.False);
            Assert.That(chain.ReceiptStorage.HasBlock(sideBlock.Number, sideBlock.Hash!), Is.True);
        }

        // Move the head beyond the rolling-retention cutoff, then run the production pruner.
        for (int i = 0; i < 80; i++) await chain.AddBlock();
        tree.SyncPivot = (100UL, Hash256.Zero);

        // The production pruner reclaims the orphan receipts and body together, while preserving
        // the side-block header and WasProcessed metadata for block-hash lookups.
        HistoryPruner pruner = (HistoryPruner)chain.Container.Resolve<IHistoryPruner>();
        pruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.ReceiptStorage.HasBlock(sideBlock.Number, sideBlock.Hash!), Is.False);
            Assert.That(tree.FindBlock(sideBlock.Hash!, BlockTreeLookupOptions.None), Is.Null);
            Assert.That(tree.FindHeader(sideBlock.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(tree.GetInfo(sideBlock.Number, sideBlock.Hash!).Info?.WasProcessed, Is.True);
        }

        BlockParameter hash = new(sideBlock.Hash!);
        LogFilter filter = new(0, hash, hash, AddressFilter.AnyAddress, new SequenceTopicsFilter());
        Assert.That(() => chain.LogFinder.FindLogs(filter),
            Throws.TypeOf<ResourceNotFoundException>()
                .With.Message.Contains("Receipt not available"));
    }

    [TestCaseSource(nameof(PruningCasesWithFlatFiles))]
    public async Task Prunes_history(
        IHistoryConfig historyConfig,
        ulong syncPivot,
        bool primeWithOldestRead,
        ulong expectedPruneBelow,
        ulong finalCutoff,
        bool flatFiles)
    {
        const int blocks = 100;

        List<Hash256> blockHashes = [];
        using TempPath filesDirectory = TempPath.GetTempDirectory();
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: syncPivot, blockHashes: blockHashes,
            flatFilesDirectory: flatFiles ? filesDirectory.Path : null);
        if (flatFiles) MoveEverythingToFiles(testBlockchain, blockHashes);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();

        if (primeWithOldestRead)
            CheckOldestAndCutoff(1, finalCutoff, historyPruner);

        historyPruner.TryPruneHistory(CancellationToken.None);

        CheckGenesisPreserved(testBlockchain, blockHashes[0]);
        for (uint i = 1; i <= blocks; i++)
        {
            if (i < expectedPruneBelow)
                CheckBlockPruned(testBlockchain, blockHashes, i);
            else
                CheckBlockPreserved(testBlockchain, blockHashes, i);
        }

        CheckHeadPreserved(testBlockchain, blocks);
        CheckOldestAndCutoff(expectedPruneBelow, finalCutoff, historyPruner);
    }

    [Test]
    public async Task Blob_compaction_runs_once_when_enabled_and_a_pass_reclaimed([Values] bool compactBlocksOnPrune)
    {
        const int blocks = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = compactBlocksOnPrune };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        HistoryPruner pruner = CreatePrunerWithSpyBlocksDb(testBlockchain, historyConfig, out IDb blocksDb);
        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;

        blocksDb.Received(compactBlocksOnPrune ? 1 : 0).CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Blob_compaction_is_not_armed_until_a_reclaim_has_happened()
    {
        const int blocks = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        // Sync pivot clamps the first pass below the oldest stored block, so it reclaims nothing.
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: 1);

        // A half-finished sweep makes the pass enter and reach the block path even though nothing is reclaimed there,
        // which is exactly the pass that must not arm the one-shot before any blocks have been reclaimed.
        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Set(MetadataDbKeys.HistoryPruningTxIndexSweepCursor, [1, 2, 3]);

        HistoryPruner pruner = CreatePrunerWithSpyBlocksDb(testBlockchain, historyConfig, out IDb blocksDb);
        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;

        using (Assert.EnterMultipleScope())
        {
            blocksDb.DidNotReceive().CompactReclaimingBlobFiles();
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningBlobCompactionDone), Is.False,
                "no reclaim has happened, so the one-shot must be neither run nor marked done");
        }

        // Raising the pivot past the barrier lets the next pass actually reclaim; only then is the one-shot armed.
        testBlockchain.BlockTree.SyncPivot = (blocks, Hash256.Zero);
        blocksDb.CompactReclaimingBlobFiles().Returns(true);
        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;

        blocksDb.Received(1).CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Blob_compaction_waits_for_the_configured_barrier_while_the_sync_pivot_clamps_the_reclaim()
    {
        const int blocks = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        // The pivot sits below the configured barrier, so the first pass reclaims part of the way and stops there.
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: BeaconGenesisBlockNumber / 2);

        HistoryPruner pruner = CreatePrunerWithSpyBlocksDb(testBlockchain, historyConfig, out IDb blocksDb);
        blocksDb.CompactReclaimingBlobFiles().Returns(true);
        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;

        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        using (Assert.EnterMultipleScope())
        {
            blocksDb.DidNotReceive().CompactReclaimingBlobFiles();
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningBlobCompactionDone), Is.False,
                "the reclaim has not reached the configured barrier, so a later reclaim would re-pin blob files after a one-shot spent now");
        }

        // The one-shot marker is permanent, so it must still be available once the pivot lets the reclaim finish.
        testBlockchain.BlockTree.SyncPivot = (blocks, Hash256.Zero);
        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;

        blocksDb.Received(1).CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Blob_compaction_owed_after_a_reclaim_is_retried_on_a_restart_with_the_marker_unset()
    {
        const int blocks = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.UseAncientBarriers, BalRetentionEpochs = 100, PruningInterval = 0, CompactBlocksOnPrune = true };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        // A node that already reclaimed to the barrier (boundary published, cursor caught up) but whose one-shot a
        // process exit aborted before completion, so its marker is absent. Nothing else is owed - retention is
        // unchanged - so only the owed-compaction term can re-enter pruning after the restart.
        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode(BeaconGenesisBlockNumber));
        metadataDb.Set(MetadataDbKeys.HistoryPruningReclaimCursor, Rlp.Encode(BeaconGenesisBlockNumber));
        metadataDb.Set(MetadataDbKeys.HistoryPruningBlobCompactionOwed, [1]);

        HistoryPruner restarted = CreatePrunerWithSpyBlocksDb(testBlockchain, historyConfig, out IDb blocksDb, NullPrunedReceiptRetention.Instance);
        blocksDb.CompactReclaimingBlobFiles().Returns(true);
        restarted.TryPruneHistory(CancellationToken.None);
        await restarted.BlobCompactionTask;

        blocksDb.Received(1).CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Blob_compaction_is_disabled_under_rolling_pruning()
    {
        const int blocks = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0, CompactBlocksOnPrune = true };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        HistoryPruner pruner = CreatePrunerWithSpyBlocksDb(testBlockchain, historyConfig, out IDb blocksDb);
        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;

        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        using (Assert.EnterMultipleScope())
        {
            blocksDb.DidNotReceive().CompactReclaimingBlobFiles();
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningBlobCompactionDone), Is.False,
                "Rolling re-pins fresh blob files as the cutoff advances, so the one-shot is disabled and never marked done");
        }
    }

    [Test]
    public async Task Blob_compaction_does_not_repeat_once_its_marker_is_persisted()
    {
        const int blocks = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        // The first pass reclaims exactly to the configured barrier, which is when the one-shot becomes owed.
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: BeaconGenesisBlockNumber);

        HistoryPruner pruner = CreatePrunerWithSpyBlocksDb(testBlockchain, historyConfig, out IDb blocksDb);
        // A completed compaction (returns true) is what persists the marker.
        blocksDb.CompactReclaimingBlobFiles().Returns(true);
        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;

        // A later pass with a raised pivot re-enters the reclaim; the one-shot marker must still block it.
        testBlockchain.BlockTree.SyncPivot = (blocks, Hash256.Zero);
        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;

        blocksDb.Received(1).CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Blob_compaction_does_not_rerun_for_a_fresh_instance_that_reloaded_a_persisted_marker()
    {
        const int blocks = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        // The first pass reclaims exactly to the configured barrier, which is when the one-shot becomes owed.
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: BeaconGenesisBlockNumber);

        // First instance completes the compaction and persists the marker to the shared metadata store.
        HistoryPruner first = CreatePrunerWithSpyBlocksDb(testBlockchain, historyConfig, out IDb firstBlocksDb);
        firstBlocksDb.CompactReclaimingBlobFiles().Returns(true);
        first.TryPruneHistory(CancellationToken.None);
        await first.BlobCompactionTask;
        firstBlocksDb.Received(1).CompactReclaimingBlobFiles();

        // A fresh instance has its reclaim cursor at the barrier and reloads the persisted marker on its first pass,
        // so it must not repeat the one-shot. This exercises the KeyExists reload path a reused instance never does.
        testBlockchain.BlockTree.SyncPivot = (blocks, Hash256.Zero);
        HistoryPruner restarted = CreatePrunerWithSpyBlocksDb(testBlockchain, historyConfig, out IDb restartedBlocksDb);
        restarted.TryPruneHistory(CancellationToken.None);
        await restarted.BlobCompactionTask;

        restartedBlocksDb.DidNotReceive().CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Blob_compaction_runs_after_a_completed_reclaim_even_when_the_pass_token_is_already_spent()
    {
        // The one-shot is governed by process exit, not the per-pass cancellation token. A pass that arrives with its
        // budget already spent still reclaims the remaining heights in one chunk, so the compaction must still run.
        const int blocks = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        HistoryPruner pruner = CreatePrunerWithSpyBlocksDb(testBlockchain, historyConfig, out IDb blocksDb);
        blocksDb.CompactReclaimingBlobFiles().Returns(true);
        pruner.TryPruneHistory(new CancellationToken(canceled: true));
        await pruner.BlobCompactionTask;

        blocksDb.Received(1).CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Blob_compaction_records_the_database_result_during_process_exit([Values] bool completed)
    {
        const int blocks = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: BeaconGenesisBlockNumber);

        // Shutdown can coincide with either an interrupted rewrite or a successfully completed one.
        ProcessExitSource processExit = new(default);
        HistoryPruner interrupted = CreatePrunerWithSpyBlocksDb(testBlockchain, historyConfig, out IDb interruptedBlocksDb, processExitSource: processExit);
        interruptedBlocksDb.CompactReclaimingBlobFiles().Returns(_ =>
        {
            processExit.Exit(ExitCodes.Ok);
            return completed;
        });
        interrupted.TryPruneHistory(CancellationToken.None);
        await interrupted.BlobCompactionTask;

        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        using (Assert.EnterMultipleScope())
        {
            interruptedBlocksDb.Received(1).CompactReclaimingBlobFiles();
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningBlobCompactionDone), Is.EqualTo(completed));
        }

        // The restart gets a live exit source, so the owed rewrite must run again.
        testBlockchain.BlockTree.SyncPivot = (blocks, Hash256.Zero);
        HistoryPruner restarted = CreatePrunerWithSpyBlocksDb(testBlockchain, historyConfig, out IDb restartedBlocksDb, processExitSource: new ProcessExitSource(default));
        restartedBlocksDb.CompactReclaimingBlobFiles().Returns(true);
        restarted.TryPruneHistory(CancellationToken.None);
        await restarted.BlobCompactionTask;

        restartedBlocksDb.Received(completed ? 0 : 1).CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Blob_compaction_waits_for_actual_reclaim_on_a_barrier_synced_database()
    {
        HistoryConfig config = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        using BasicTestBlockchain chain = await CreateBlockchainWithBlocks(config, 100, syncPivot: 100);
        chain.BlockTree.DeleteOldBlockRange(1, BeaconGenesisBlockNumber);
        SyncConfig syncConfig = new() { AncientBodiesBarrier = BeaconGenesisBlockNumber, AncientReceiptsBarrier = BeaconGenesisBlockNumber, PivotNumber = 100, SnapSync = true };

        HistoryPruner first = CreatePrunerWithSpyBlocksDb(chain, config, out IDb firstBlocksDb, syncConfig: syncConfig);
        first.TryPruneHistory(CancellationToken.None);
        await first.BlobCompactionTask;
        firstBlocksDb.DidNotReceive().CompactReclaimingBlobFiles();

        HistoryPruner restarted = CreatePrunerWithSpyBlocksDb(chain, config, out IDb restartedBlocksDb, syncConfig: syncConfig);
        restartedBlocksDb.CompactReclaimingBlobFiles().Returns(true);
        restarted.TryPruneHistory(CancellationToken.None);
        await restarted.BlobCompactionTask;
        restartedBlocksDb.DidNotReceive().CompactReclaimingBlobFiles();

        syncConfig.AncientBodiesBarrier = BeaconGenesisBlockNumber + 10;
        restarted.TryPruneHistory(CancellationToken.None);
        await restarted.BlobCompactionTask;
        restartedBlocksDb.Received(1).CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Blob_compaction_runs_again_only_after_a_raised_barrier_reclaims_more_history([Values] bool raised)
    {
        HistoryConfig config = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        using BasicTestBlockchain chain = await CreateBlockchainWithBlocks(config, 100, syncPivot: 100);
        SyncConfig syncConfig = new() { AncientBodiesBarrier = BeaconGenesisBlockNumber, AncientReceiptsBarrier = BeaconGenesisBlockNumber, PivotNumber = 100, SnapSync = true };

        HistoryPruner first = CreatePrunerWithSpyBlocksDb(chain, config, out IDb firstBlocksDb, syncConfig: syncConfig);
        firstBlocksDb.CompactReclaimingBlobFiles().Returns(true);
        first.TryPruneHistory(CancellationToken.None);
        await first.BlobCompactionTask;
        firstBlocksDb.Received(1).CompactReclaimingBlobFiles();

        if (raised) syncConfig.AncientBodiesBarrier = BeaconGenesisBlockNumber + 10;
        HistoryPruner restarted = CreatePrunerWithSpyBlocksDb(chain, config, out IDb restartedBlocksDb, syncConfig: syncConfig);
        restartedBlocksDb.CompactReclaimingBlobFiles().Returns(true);
        restarted.TryPruneHistory(CancellationToken.None);
        await restarted.BlobCompactionTask;
        restartedBlocksDb.Received(raised ? 1 : 0).CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Blob_compaction_requires_actual_reclaim_with_legacy_pruning_metadata(
        [Values(0UL, 1UL, BeaconGenesisBlockNumber)] ulong reclaimCursor)
    {
        HistoryConfig config = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        using BasicTestBlockchain chain = await CreateBlockchainWithBlocks(config, 100, syncPivot: 100);
        IDb metadata = chain.Container.Resolve<IDbProvider>().MetadataDb;
        metadata.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode(BeaconGenesisBlockNumber));
        if (reclaimCursor != 0) metadata.Set(MetadataDbKeys.HistoryPruningReclaimCursor, Rlp.Encode(reclaimCursor));

        HistoryPruner pruner = CreatePrunerWithSpyBlocksDb(chain, config, out IDb blocksDb);
        blocksDb.CompactReclaimingBlobFiles().Returns(true);
        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;

        blocksDb.Received(reclaimCursor is > 0 and < BeaconGenesisBlockNumber ? 1 : 0).CompactReclaimingBlobFiles();

        HistoryPruner restarted = CreatePrunerWithSpyBlocksDb(chain, config, out IDb restartedBlocksDb);
        restarted.TryPruneHistory(CancellationToken.None);
        await restarted.BlobCompactionTask;
        restartedBlocksDb.DidNotReceive().CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Blob_compaction_waits_for_expired_slice_cleanup([Values(20UL, 100_002UL)] ulong expiredUpperBound)
    {
        HistoryConfig config = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        using BasicTestBlockchain chain = await CreateBlockchainWithBlocks(config, 100, syncPivot: 100);
        const ulong reclaimedThrough = 200_000;
        chain.BlockTree.SyncPivot = (reclaimedThrough, Hash256.Zero);
        IDb metadata = chain.Container.Resolve<IDbProvider>().MetadataDb;
        metadata.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode(reclaimedThrough));
        metadata.Set(MetadataDbKeys.HistoryPruningReclaimCursor, Rlp.Encode(reclaimedThrough));
        metadata.Set(MetadataDbKeys.HistoryPruningBlobCompactionOwed, [1]);
        MutableRetention retention = new() { ExpiredUpperBound = expiredUpperBound };
        HistoryPruner pruner = CreatePrunerWithSpyBlocksDb(chain, config, out IDb blocksDb, retention);
        blocksDb.CompactReclaimingBlobFiles().Returns(_ =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.BlockTree.FindBlock(10UL, BlockTreeLookupOptions.None), Is.Null);
                Assert.That(RlpCodec.Read(metadata.Get(MetadataDbKeys.HistoryPruningSliceCleanupCursor)!, static (ref RlpReader r) => r.DecodeULong()), Is.EqualTo(expiredUpperBound));
            }
            return true;
        });

        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;
        if (expiredUpperBound > 100_001)
        {
            blocksDb.DidNotReceive().CompactReclaimingBlobFiles();
            Assert.That(metadata.KeyExists(MetadataDbKeys.HistoryPruningBlobCompactionDone), Is.False);
            pruner.TryPruneHistory(CancellationToken.None);
            await pruner.BlobCompactionTask;
        }

        blocksDb.Received(1).CompactReclaimingBlobFiles();
        Assert.That(metadata.KeyExists(MetadataDbKeys.HistoryPruningBlobCompactionDone), Is.True);
    }

    [Test]
    public async Task Blob_compaction_failure_is_retried_only_after_restart([Values] bool throws)
    {
        HistoryConfig config = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        using BasicTestBlockchain chain = await CreateBlockchainWithBlocks(config, 100, syncPivot: 100);
        HistoryPruner pruner = CreatePrunerWithSpyBlocksDb(chain, config, out IDb blocksDb);
        blocksDb.CompactReclaimingBlobFiles().Returns(_ => throws ? throw new InvalidOperationException("compaction failed") : false);
        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;
        IDb metadata = chain.Container.Resolve<IDbProvider>().MetadataDb;
        Assert.That(metadata.KeyExists(MetadataDbKeys.HistoryPruningBlobCompactionDone), Is.False);

        pruner.TryPruneHistory(CancellationToken.None);
        await pruner.BlobCompactionTask;

        using (Assert.EnterMultipleScope())
        {
            blocksDb.Received(1).CompactReclaimingBlobFiles();
            Assert.That(metadata.KeyExists(MetadataDbKeys.HistoryPruningBlobCompactionDone), Is.False);
        }

        HistoryPruner restarted = CreatePrunerWithSpyBlocksDb(chain, config, out IDb restartedBlocksDb);
        restartedBlocksDb.CompactReclaimingBlobFiles().Returns(true);
        restarted.TryPruneHistory(CancellationToken.None);
        await restarted.BlobCompactionTask;
        Assert.That(metadata.KeyExists(MetadataDbKeys.HistoryPruningBlobCompactionDone), Is.True);
    }

    [Test]
    public async Task Blob_compaction_allows_pruning_and_is_joined_on_disposal()
    {
        HistoryConfig config = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, CompactBlocksOnPrune = true };
        using BasicTestBlockchain chain = await CreateBlockchainWithBlocks(config, 100, syncPivot: 100);
        MutableRetention retention = new();
        retention.Retained.Add(10);
        HistoryPruner pruner = CreatePrunerWithSpyBlocksDb(chain, config, out IDb blocksDb, retention);
        TaskCompletionSource<bool> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource interrupted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim finish = new();
        blocksDb.CompactReclaimingBlobFiles().Returns(_ =>
        {
            started.TrySetResult(Thread.CurrentThread.IsThreadPoolThread);
            if (!finish.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return false;
        });
        blocksDb.When(db => db.InterruptCompactions()).Do(_ => interrupted.TrySetResult());

        try
        {
            await Task.Run(() => pruner.TryPruneHistory(CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(await started.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.False,
                "the synchronous rewrite must use a dedicated thread");

            retention.Retained.Clear();
            retention.ExpiredUpperBound = 20;
            pruner.TryPruneHistory(CancellationToken.None);
            Assert.That(chain.BlockTree.FindBlock(10UL, BlockTreeLookupOptions.None), Is.Null,
                "a pending rewrite must not hold the pruning lock");
            blocksDb.Received(1).CompactReclaimingBlobFiles();

            Task disposal = pruner.DisposeAsync().AsTask();
            await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(await Task.WhenAny(disposal, Task.Delay(500)), Is.Not.SameAs(disposal), "disposal must join the interrupted native operation");
        }
        finally
        {
            finish.Set();
            await pruner.DisposeAsync();
        }

        IDb metadata = chain.Container.Resolve<IDbProvider>().MetadataDb;
        Assert.That(metadata.KeyExists(MetadataDbKeys.HistoryPruningBlobCompactionDone), Is.False);
        pruner.TryPruneHistory(CancellationToken.None);
        blocksDb.Received(1).CompactReclaimingBlobFiles();
    }

    [Test]
    public async Task Pruning_stops_after_disposal([Values] bool disposed)
    {
        HistoryConfig config = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0 };
        using BasicTestBlockchain chain = await CreateBlockchainWithBlocks(config, 100, syncPivot: 100);
        HistoryPruner pruner = CreatePrunerWithSpyBlocksDb(chain, config, out _);
        if (disposed) await pruner.DisposeAsync();

        pruner.TryPruneHistory(CancellationToken.None);

        Assert.That(chain.BlockTree.FindBlock(10UL, BlockTreeLookupOptions.None), disposed ? Is.Not.Null : Is.Null);
    }

    private static HistoryPruner CreatePrunerWithSpyBlocksDb(BasicTestBlockchain testBlockchain, IHistoryConfig historyConfig, out IDb blocksDb, IPrunedReceiptRetention? retention = null, IProcessExitSource? processExitSource = null, ISyncConfig? syncConfig = null)
    {
        // Reuses the blockchain's real stores so a pass actually reclaims, but swaps the pruner's blocks DB for a
        // substitute. The pruner deletes blocks through the block tree, not this handle, so the reclaim is unaffected
        // while the one-shot compaction call becomes observable.
        IDb spy = Substitute.For<IDb>();
        blocksDb = spy;

        ILifetimeScope scope = testBlockchain.Container.BeginLifetimeScope(builder =>
        {
            builder
                .AddDecorator<IDbProvider>((_, inner) =>
                {
                    IDbProvider decorated = Substitute.For<IDbProvider>();
                    decorated.BlocksDb.Returns(spy);
                    decorated.MetadataDb.Returns(inner.MetadataDb);
                    decorated.ReceiptsDb.Returns(inner.ReceiptsDb);
                    return decorated;
                })
                .AddSingleton<IHistoryConfig>(historyConfig)
                .AddSingleton<IHistoryPruner, HistoryPruner>();
            if (retention is not null) builder.AddSingleton<IPrunedReceiptRetention>(retention);
            if (processExitSource is not null) builder.AddSingleton<IProcessExitSource>(processExitSource);
            if (syncConfig is not null) builder.AddSingleton<ISyncConfig>(syncConfig);
        });

        // Ends with the blockchain's container at the end of the test, not here, which would dispose the pruner's own dependencies.
        testBlockchain.Container.Disposer.AddInstanceForDisposal(scope);

        return (HistoryPruner)scope.Resolve<IHistoryPruner>();
    }

    [TestCase(0UL, 0UL)]
    [TestCase(1UL, 32UL)]
    [TestCase(33024UL, 1_056_768UL)]
    [TestCase(82125UL, 2_628_000UL)]
    public async Task GetRetentionBlocks_converts_epochs_to_blocks(ulong retentionEpochs, ulong expected)
    {
        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Disabled, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks: 0);
        IHistoryPruner historyPruner = testBlockchain.Container.Resolve<IHistoryPruner>();

        Assert.That(historyPruner.GetRetentionBlocks(retentionEpochs), Is.EqualTo(expected));
    }

    [Test]
    public async Task Can_find_oldest_block()
    {
        const int blocks = 100;
        const int cutoff = 36;

        IHistoryConfig historyConfig = new HistoryConfig
        {
            Pruning = PruningModes.Rolling,
            RetentionEpochs = 1,
            PruningInterval = 0
        };

        List<Hash256> blockHashes = [];
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks, blockHashes: blockHashes);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();

        CheckOldestAndCutoff(1, cutoff, historyPruner);

        historyPruner.TryPruneHistory(CancellationToken.None);
        historyPruner.SetDeletePointerToOldestBlock(); // recalculate oldest block with binary search

        CheckOldestAndCutoff(cutoff, cutoff, historyPruner);
    }

    [Test]
    public async Task First_load_keeps_the_discovered_oldest_block_off_disk([Values] bool pruneFirst, [Values] bool restartWithPruning)
    {
        const int blocks = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);
        if (pruneFirst) ((HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>()).TryPruneHistory(CancellationToken.None);

        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Delete(MetadataDbKeys.HistoryPruningDeletePointer);
        HistoryPruner restarted = CreatePrunerWithSpyBlocksDb(testBlockchain, restartWithPruning ? historyConfig : new HistoryConfig { Pruning = PruningModes.Disabled }, out _);
        ulong expectedOldest = pruneFirst ? 36UL : 1UL;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(restarted.OldestBlockHeader?.Number, Is.EqualTo(expectedOldest));
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningDeletePointer), Is.False);
            if (!pruneFirst && !restartWithPruning) Assert.That(metadataDb.KeyExists(MetadataDbKeys.BlockAccessListPruningDeletePointer), Is.False);
        }
    }

    [TestCase(false, 100u, 1UL)]
    [TestCase(true, 100u, 1UL)]
    [TestCase(true, 1u, 136UL)] // BAL pruning advances independently to head - two epochs.
    public async Task A_lowered_barrier_backfill_moves_the_oldest_block_down_after_restart(bool firstPassPrunes, uint balRetentionEpochs, ulong expectedBalPointer)
    {
        HistoryConfig historyConfig = new() { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0, BalRetentionEpochs = balRetentionEpochs };
        IBlockAccessListStore accessLists = Substitute.For<IBlockAccessListStore>();
        using BasicTestBlockchain chain = await CreateBlockchainWithBlocks(historyConfig, 200, syncPivot: 200,
            blockAccessListStore: accessLists, enableBlockAccessLists: true);
        List<Block> backfill = [];
        for (ulong n = 40; n < 60; n++) backfill.Add(chain.BlockTree.FindBlock(n, BlockTreeLookupOptions.None)!);
        chain.BlockTree.DeleteOldBlockRange(1, 60);
        IDb metadataDb = chain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Set(MetadataDbKeys.AncientBodiesDownloadComplete, [1]);
        SyncConfig syncConfig = new() { AncientBodiesBarrier = 60, AncientReceiptsBarrier = 60, PivotNumber = 200, SnapSync = true };

        HistoryPruner first = CreatePrunerWithSpyBlocksDb(chain, historyConfig, out _, new MutableRetention { ExpiredUpperBound = 30 }, syncConfig: syncConfig);
        if (firstPassPrunes) first.TryPruneHistory(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.OldestBlockHeader?.Number, Is.EqualTo(60UL));
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningDeletePointer), Is.False);
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningReclaimCursor), Is.False);
        }

        IBlockStore blockStore = chain.Container.Resolve<IBlockStore>();
        foreach (Block block in backfill) blockStore.Insert(block);
        syncConfig.AncientBodiesBarrier = 40;
        HistoryPruner restarted = CreatePrunerWithSpyBlocksDb(chain, historyConfig, out _, syncConfig: syncConfig);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(restarted.OldestBlockHeader?.Number, Is.EqualTo(40UL));
            Assert.That(restarted.BalsDeletePointer, Is.EqualTo(expectedBalPointer));
        }

        if (expectedBalPointer == 1)
        {
            syncConfig.AncientBodiesBarrier = 80;
            syncConfig.AncientReceiptsBarrier = 80;
            HistoryPruner raised = CreatePrunerWithSpyBlocksDb(chain, historyConfig, out _, syncConfig: syncConfig);
            raised.TryPruneHistory(CancellationToken.None);
            accessLists.DidNotReceive().DeleteRange(Arg.Any<ulong>(), Arg.Is<ulong>(static to => to > 0));

            HistoryPruner restored = CreatePrunerWithSpyBlocksDb(chain, historyConfig, out _, syncConfig: syncConfig);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(restored.OldestBlockHeader?.Number, Is.EqualTo(80UL));
                Assert.That(restored.BalsDeletePointer, Is.EqualTo(1UL));
                Assert.That(restored.BalCutoffBlockNumber, Is.LessThanOrEqualTo(1UL));
            }

            historyConfig.BalRetentionEpochs = 1;
            HistoryPruner expired = CreatePrunerWithSpyBlocksDb(chain, historyConfig, out _, syncConfig: syncConfig);
            expired.TryPruneHistory(CancellationToken.None);
            accessLists.Received(1).DeleteRange(1, 136);
        }
    }

    [Test]
    public async Task Bal_only_pass_after_the_oldest_block_lookup_persists_only_the_bal_pointer()
    {
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Disabled, BalRetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, 100, syncPivot: 100,
            blockAccessListStore: Substitute.For<IBlockAccessListStore>(), enableBlockAccessLists: true);
        HistoryPruner pruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;

        Assert.That(pruner.OldestBlockHeader?.Number, Is.EqualTo(1UL));
        ulong balsBefore = pruner.BalsDeletePointer;
        pruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pruner.BalsDeletePointer, Is.GreaterThan(balsBefore));
            Assert.That(RlpCodec.Read(metadataDb.Get(MetadataDbKeys.BlockAccessListPruningDeletePointer)!, static (ref RlpReader r) => r.DecodeULong()), Is.EqualTo(pruner.BalsDeletePointer));
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningDeletePointer), Is.False);
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningReclaimCursor), Is.False);
        }
    }

    [TestCase(PruningModes.Disabled, 100UL)]
    [TestCase(PruningModes.Rolling, 0UL)]
    public async Task Does_not_prune_when_pruning_is_disabled_or_sync_pivot_is_missing(PruningModes pruning, ulong syncPivot)
    {
        const int blocks = 100;

        IHistoryConfig historyConfig = new HistoryConfig
        {
            Pruning = pruning,
            RetentionEpochs = 2
        };
        List<Hash256> blockHashes = [];
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: syncPivot, blockHashes: blockHashes);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        CheckGenesisPreserved(testBlockchain, blockHashes[0]);

        for (uint i = 1; i <= blocks; i++)
        {
            CheckBlockPreserved(testBlockchain, blockHashes, i);
        }

        CheckHeadPreserved(testBlockchain, blocks);
    }

    [Test]
    public async Task Full_sync_prunes_with_zero_sync_pivot()
    {
        const int blocks = 132;

        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 2, BalRetentionEpochs = 2, PruningInterval = 0 };
        List<Hash256> blockHashes = [];
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            blocks,
            syncPivot: 0,
            blockHashes: blockHashes,
            fullSync: true);

        IBlockAccessListStore blockAccessListStore = testBlockchain.Container.Resolve<IBlockAccessListStore>();
        blockAccessListStore.Insert(10, blockHashes[10], Build.A.BlockAccessList.WithPrecompileChanges(Keccak.Zero, 10).TestObject);
        blockAccessListStore.Insert(80, blockHashes[80], Build.A.BlockAccessList.WithPrecompileChanges(Keccak.Zero, 80).TestObject);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        Assert.That(historyPruner.CutoffBlockNumber, Is.Not.Null);
        ulong expectedBoundary = historyPruner.CutoffBlockNumber!.Value;
        historyPruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            CheckGenesisPreserved(testBlockchain, blockHashes[0]);
            CheckBlockPruned(testBlockchain, blockHashes, expectedBoundary - 1);
            CheckBlockPreserved(testBlockchain, blockHashes, expectedBoundary);
            CheckHeadPreserved(testBlockchain, blocks);
            Assert.That(historyPruner.OldestBlockHeader?.Number, Is.EqualTo(expectedBoundary));
            Assert.That(historyPruner.BalsDeletePointer, Is.EqualTo(expectedBoundary));
            Assert.That(blockAccessListStore.Exists(10, blockHashes[10]), Is.False);
            Assert.That(blockAccessListStore.Exists(80, blockHashes[80]), Is.True);
        }
    }

    [Test]
    public async Task Full_sync_uses_processed_head_when_sync_pivot_is_stale()
    {
        const int blocks = 132;

        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 2, BalRetentionEpochs = 2, PruningInterval = 0 };
        List<Hash256> blockHashes = [];
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            blocks,
            syncPivot: 20,
            blockHashes: blockHashes,
            fullSync: true);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        Assert.That(historyPruner.CutoffBlockNumber, Is.Not.Null);
        ulong expectedBoundary = historyPruner.CutoffBlockNumber!.Value;
        Assert.That(expectedBoundary, Is.GreaterThan(20UL));
        historyPruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            CheckBlockPruned(testBlockchain, blockHashes, expectedBoundary - 1);
            CheckBlockPreserved(testBlockchain, blockHashes, expectedBoundary);
            Assert.That(historyPruner.OldestBlockHeader?.Number, Is.EqualTo(expectedBoundary));
            Assert.That(historyPruner.BalsDeletePointer, Is.EqualTo(expectedBoundary));
        }
    }

    [Test]
    public async Task Full_sync_caps_pruning_at_canonical_finality_when_persisted_state_is_ahead()
    {
        const int blocks = 200;
        const ulong finalizedBlock = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        TestStateBoundary stateBoundary = new() { BestPersistedState = blocks };
        List<Hash256> blockHashes = [];

        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            blocks,
            syncPivot: 20,
            blockHashes: blockHashes,
            fullSync: true,
            stateBoundary: stateBoundary);

        testBlockchain.BlockTree.ForkChoiceUpdated(blockHashes[(int)finalizedBlock], blockHashes[(int)finalizedBlock]);
        testBlockchain.BlockTree.SyncPivot = (20, Hash256.Zero);
        Block sideBranch = Build.A.Block
            .WithNumber(120)
            .WithDifficulty(1)
            .WithParent(testBlockchain.BlockTree.FindBlock(119)!)
            .WithExtraData([1])
            .TestObject;
        Assert.That(testBlockchain.BlockTree.SuggestBlock(sideBranch, BlockTreeSuggestOptions.ForceDontSetAsMain), Is.EqualTo(AddBlockResult.Added));

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            CheckBlockPruned(testBlockchain, blockHashes, finalizedBlock - 1);
            CheckBlockPreserved(testBlockchain, blockHashes, finalizedBlock);
            CheckBlockPreserved(testBlockchain, blockHashes, 120);
            Assert.That(testBlockchain.BlockTree.FindBlock(sideBranch.Hash!, BlockTreeLookupOptions.None), Is.Not.Null,
                "a non-canonical body beyond finality must remain available");
        }
    }

    [Test]
    public async Task Full_sync_pauses_pruning_while_the_finalized_block_is_not_canonical()
    {
        const int blocks = 200;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsDebug.Returns(true);
        List<Hash256> blockHashes = [];

        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            blocks,
            syncPivot: 20,
            blockHashes: blockHashes,
            fullSync: true,
            logManager: new OneLoggerLogManager(new(logger)));

        Block sideBranch = Build.A.Block
            .WithNumber(120)
            .WithDifficulty(1)
            .WithParent(testBlockchain.BlockTree.FindBlock(119)!)
            .WithExtraData([1])
            .TestObject;
        Assert.That(testBlockchain.BlockTree.SuggestBlock(sideBranch, BlockTreeSuggestOptions.ForceDontSetAsMain), Is.EqualTo(AddBlockResult.Added));
        testBlockchain.BlockTree.ForkChoiceUpdated(sideBranch.Hash!, sideBranch.Hash!);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            CheckBlockPreserved(testBlockchain, blockHashes, 1);
            logger.Received().Debug(Arg.Is<string>(static message => message.Contains("not on the canonical chain")));
        }
    }

    [Test]
    public async Task Full_sync_without_finality_and_durable_state_does_not_prune([Values(null, 0UL)] ulong? durableState)
    {
        const int blocks = 200;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        List<Hash256> blockHashes = [];

        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            blocks,
            syncPivot: 20,
            blockHashes: blockHashes,
            fullSync: true,
            stateBoundary: new TestStateBoundary { BestPersistedState = durableState });

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        CheckBlockPreserved(testBlockchain, blockHashes, 1);
        CheckBlockPreserved(testBlockchain, blockHashes, 136);
    }

    [Test]
    public async Task Full_sync_without_finality_keeps_the_reorganization_depth()
    {
        const int blocks = 200;
        // Zero retention puts the cutoff 32 blocks below the head, inside the reorganization depth.
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 0, PruningInterval = 0 };
        List<Hash256> blockHashes = [];

        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            blocks,
            syncPivot: 0,
            blockHashes: blockHashes,
            fullSync: true);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        ulong boundary = blocks - Reorganization.MaxDepth;
        CheckBlockPruned(testBlockchain, blockHashes, boundary - 1);
        CheckBlockPreserved(testBlockchain, blockHashes, boundary);
    }

    [Test]
    public async Task Full_sync_honors_interval_after_the_first_pass()
    {
        const int initialBlocks = 200;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 1 };
        IBackgroundTaskScheduler scheduler = Substitute.For<IBackgroundTaskScheduler>();
        List<Hash256> blockHashes = [];

        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            initialBlocks,
            syncPivot: 0,
            blockHashes: blockHashes,
            scheduler: scheduler,
            fullSync: true);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        await testBlockchain.AddBlock();
        historyPruner.TryPruneHistory(CancellationToken.None);

        Assert.That(testBlockchain.BlockTree.FindBlock(136UL, BlockTreeLookupOptions.None), Is.Not.Null,
            "a head in the same interval must not advance the full-sync reclaim cursor");
    }

    [Test]
    public void Bal_only_full_sync_uses_processed_head_when_sync_pivot_is_zero_and_state_is_persisted()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        using IContainer container = CreateBalOnlyContainer(
            blockTree,
            Substitute.For<IReceiptPruner>(),
            balStore,
            balRetentionEpochs: 1,
            fullSync: true);
        HistoryPruner pruner = (HistoryPruner)container.Resolve<IHistoryPruner>();
        blockTree.SyncPivot.Returns((0UL, Hash256.Zero));

        pruner.TryPruneHistory(CancellationToken.None);

        balStore.Received(1).DeleteRange(1, 499_936);
    }

    [Test]
    public async Task Full_sync_does_not_prune_a_body_ahead_of_processed_head()
    {
        const int blocks = 100;

        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 2, PruningInterval = 0 };
        List<Hash256> blockHashes = [];
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            blocks,
            syncPivot: 0,
            blockHashes: blockHashes,
            fullSync: true);

        Block pending = Build.A.Block.WithNumber((ulong)blocks + 1).WithParent(testBlockchain.BlockTree.Head!).TestObject;
        AddBlockResult insertResult = testBlockchain.BlockTree.Insert(pending, BlockTreeInsertBlockOptions.SaveHeader);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(insertResult, Is.EqualTo(AddBlockResult.Added));
            Assert.That(testBlockchain.BlockTree.Head?.Number, Is.EqualTo((ulong)blocks));
            Assert.That(testBlockchain.BlockTree.BestSuggestedHeader?.Number, Is.EqualTo((ulong)blocks + 1));
        }

        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode((ulong)blocks + 100));
        metadataDb.Set(MetadataDbKeys.HistoryPruningReclaimCursor, Rlp.Encode(1UL));

        HistoryPruner historyPruner = NewPrunerOver(testBlockchain);
        historyPruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(testBlockchain.BlockTree.FindBlock((ulong)blocks, BlockTreeLookupOptions.None), Is.Not.Null,
                "a stale persisted boundary must not reclaim the processed head");
            Assert.That(testBlockchain.BlockTree.FindBlock((ulong)blocks + 1, BlockTreeLookupOptions.None), Is.Not.Null,
                "an unprocessed body beyond the head must remain available");
        }
    }

    [Test]
    public async Task Full_sync_head_trigger_prunes_when_processing_queue_stays_nonempty()
    {
        const int initialBlocks = 40;
        const int additionalBlocks = 56;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 1, BalRetentionEpochs = 1, PruningInterval = 0 };
        ImmediateBackgroundTaskScheduler scheduler = new();
        List<Hash256> blockHashes = [];
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            initialBlocks,
            blockHashes: blockHashes,
            scheduler: scheduler,
            fullSync: true);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);
        int initialCompletedCalls = scheduler.CompletedCalls;
        scheduler.Hold();
        for (int i = 0; i < additionalBlocks; i++)
        {
            await testBlockchain.AddBlock();
        }
        Assert.That(testBlockchain.BlockTree.Head?.Number, Is.EqualTo((ulong)(initialBlocks + additionalBlocks)));
        await scheduler.WaitForPending();
        scheduler.Release();
        await scheduler.WaitForCompletedCalls(initialCompletedCalls + 1);
        Assert.That(historyPruner.CutoffBlockNumber, Is.Not.Null);
        ulong boundary = historyPruner.CutoffBlockNumber!.Value;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scheduler.CompletedCalls, Is.GreaterThan(initialCompletedCalls));
            Assert.That(historyPruner.OldestBlockHeader?.Number, Is.EqualTo(boundary));
            Assert.That(testBlockchain.BlockTree.FindBlock(boundary, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(testBlockchain.BlockTree.FindBlock(boundary - 1, BlockTreeLookupOptions.None), Is.Null);
        }
    }

    [Test]
    public async Task Bal_only_full_sync_head_trigger_prunes_when_processing_queue_stays_nonempty()
    {
        const int initialBlocks = 40;
        const int firstHeldHead = 95;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Disabled, BalRetentionEpochs = 1, PruningInterval = 0 };
        ImmediateBackgroundTaskScheduler scheduler = new();
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            initialBlocks,
            syncPivot: 0,
            scheduler: scheduler,
            fullSync: true,
            blockAccessListStore: balStore,
            enableBlockAccessLists: true);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);
        int initialCompletedCalls = scheduler.CompletedCalls;
        scheduler.Hold();

        historyPruner.SchedulePruneHistory();
        await scheduler.WaitForPending();
        while (testBlockchain.BlockTree.Head!.Number < firstHeldHead)
        {
            await testBlockchain.AddBlock();
        }
        await testBlockchain.AddBlock();

        scheduler.Release();
        await scheduler.WaitForCompletedCalls(initialCompletedCalls + 1);
        await testBlockchain.AddBlock();
        await scheduler.WaitForCompletedCalls(initialCompletedCalls + 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(historyPruner.BalsDeletePointer, Is.EqualTo(33UL));
            balStore.Received(1).DeleteRange(1, 32);
            balStore.Received(1).DeleteRange(32, 33);
        }
    }

    [Test]
    public async Task Bal_only_full_sync_head_trigger_retries_same_bucket_after_queue_rejection()
    {
        const int initialBlocks = 40;
        const int firstTriggeredHead = 96;
        RejectOnceBackgroundTaskScheduler scheduler = new();
        TestStateBoundary stateBoundary = new() { BestPersistedState = ulong.MaxValue };
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Disabled, BalRetentionEpochs = 1, PruningInterval = 3 };
        TaskCompletionSource<bool> rejectionLogged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsDebug.Returns(true);
        logger.When(l => l.Debug(Arg.Is<string>(message => message.Contains("queue full"))))
            .Do(_ => rejectionLogged.TrySetResult(true));
        ILogManager logManager = new OneLoggerLogManager(new(logger));
        IBlockAccessListStore balStore = Substitute.For<IBlockAccessListStore>();
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            initialBlocks,
            scheduler: scheduler,
            fullSync: true,
            stateBoundary: stateBoundary,
            logManager: logManager,
            blockAccessListStore: balStore,
            enableBlockAccessLists: true);
        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        int baselineCalls = scheduler.Calls;

        scheduler.RejectNext = true;
        while (testBlockchain.BlockTree.Head!.Number < firstTriggeredHead)
        {
            await testBlockchain.AddBlock();
        }
        await scheduler.Rejected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rejectionLogged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await testBlockchain.AddBlock();
        await scheduler.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scheduler.Calls, Is.EqualTo(baselineCalls + 2));
            Assert.That(historyPruner.BalsDeletePointer, Is.EqualTo(33UL));
            balStore.Received(1).DeleteRange(1, 33);
        }
    }

    private sealed class RejectOnceBackgroundTaskScheduler : IBackgroundTaskScheduler
    {
        private int _calls;
        private int _rejectNext;

        public TaskCompletionSource<bool> Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Rejected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool RejectNext
        {
            get => Volatile.Read(ref _rejectNext) != 0;
            set => Volatile.Write(ref _rejectNext, value ? 1 : 0);
        }

        public int Calls => Volatile.Read(ref _calls);

        public bool TryScheduleTask<TReq>(TReq request, Func<TReq, CancellationToken, Task> fulfillFunc, TimeSpan? timeout = null)
            where TReq : notnull, IBackgroundTaskRequest<TReq>
        {
            Interlocked.Increment(ref _calls);
            if (Interlocked.Exchange(ref _rejectNext, 0) != 0)
            {
                Rejected.TrySetResult(true);
                return false;
            }

            fulfillFunc(request, CancellationToken.None).GetAwaiter().GetResult();
            Accepted.TrySetResult(true);
            return true;
        }
    }

    [Test]
    public async Task Full_sync_head_trigger_crosses_a_nonzero_interval_after_a_head_jump()
    {
        const int initialBlocks = 40;
        const int additionalBlocks = 100;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 2 };
        ImmediateBackgroundTaskScheduler scheduler = new();
        List<Hash256> blockHashes = [];
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            initialBlocks,
            blockHashes: blockHashes,
            scheduler: scheduler,
            fullSync: true);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);
        int initialCompletedCalls = scheduler.CompletedCalls;
        scheduler.Hold();
        for (int i = 0; i < additionalBlocks; i++)
        {
            await testBlockchain.AddBlock();
        }
        Assert.That(testBlockchain.BlockTree.Head?.Number, Is.EqualTo((ulong)(initialBlocks + additionalBlocks)));
        await scheduler.WaitForPending();
        scheduler.Release();
        await scheduler.WaitForCompletedCalls(initialCompletedCalls + 1);
        Assert.That(historyPruner.CutoffBlockNumber, Is.Not.Null);
        ulong boundary = historyPruner.CutoffBlockNumber!.Value;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scheduler.CompletedCalls, Is.GreaterThan(initialCompletedCalls));
            Assert.That(historyPruner.OldestBlockHeader?.Number, Is.EqualTo(boundary));
            Assert.That(testBlockchain.BlockTree.FindBlock(boundary, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(testBlockchain.BlockTree.FindBlock(boundary - 1, BlockTreeLookupOptions.None), Is.Null);
        }
    }

    [Test]
    public async Task Full_sync_pruning_resumes_persisted_reclaim_after_restart_with_zero_pivot()
    {
        const int blocks = 100;
        const ulong boundary = 36;

        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 2, PruningInterval = 0 };
        List<Hash256> blockHashes = [];
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            blocks,
            syncPivot: 0,
            blockHashes: blockHashes,
            fullSync: true);

        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode(boundary));
        metadataDb.Set(MetadataDbKeys.HistoryPruningReclaimCursor, Rlp.Encode(1UL));

        NewPrunerOver(testBlockchain).TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            CheckGenesisPreserved(testBlockchain, blockHashes[0]);
            for (ulong number = 1; number < boundary; number++)
            {
                Assert.That(testBlockchain.BlockTree.FindBlock(number, BlockTreeLookupOptions.None), Is.Null,
                    $"block {number} should be reclaimed after the persisted cursor is loaded");
            }

            Assert.That(testBlockchain.BlockTree.FindBlock(boundary, BlockTreeLookupOptions.None), Is.Not.Null);
        }
    }

    [Test]
    public async Task Full_sync_preserves_durable_checkpoint_and_restart()
    {
        const int blocks = 200;
        const ulong durableCheckpoint = 42;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        TestStateBoundary stateBoundary = new() { BestPersistedState = durableCheckpoint };
        List<Hash256> blockHashes = [];

        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            blocks,
            syncPivot: 0,
            blockHashes: blockHashes,
            fullSync: true,
            stateBoundary: stateBoundary);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        CheckBlockPruned(testBlockchain, blockHashes, durableCheckpoint - 1);
        CheckBlockPreserved(testBlockchain, blockHashes, durableCheckpoint);

        IDbProvider dbProvider = testBlockchain.Container.Resolve<IDbProvider>();
        BlockTree restartedTree = Build.A.BlockTree(testBlockchain.Container.Resolve<ISpecProvider>())
            .WithSyncConfig(testBlockchain.Container.Resolve<ISyncConfig>())
            .WithBlocksDb(dbProvider.BlocksDb)
            .WithHeadersDb(dbProvider.HeadersDb)
            .WithBlocksNumberDb(dbProvider.BlockNumbersDb)
            .WithBlockInfoDb(dbProvider.BlockInfosDb)
            .WithMetadataDb(dbProvider.MetadataDb)
            .WithBestPersistedState(durableCheckpoint)
            .BlockTree;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(restartedTree.Head?.Number, Is.EqualTo(durableCheckpoint),
                "restart must load the durable checkpoint when its body is retained");
            Assert.That(restartedTree.FindBlock(durableCheckpoint, BlockTreeLookupOptions.None), Is.Not.Null);
        }
    }

    [Test]
    public async Task Full_sync_without_durable_checkpoint_preserves_replay_bodies()
    {
        const int blocks = 200;
        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        List<Hash256> blockHashes = [];

        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(
            historyConfig,
            blocks,
            syncPivot: 0,
            blockHashes: blockHashes,
            fullSync: true,
            stateBoundary: NullStateBoundary.Instance);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        CheckBlockPreserved(testBlockchain, blockHashes, 42);
    }

    [Test]
    public async Task Initial_pruning_pass_remains_pending_after_missing_sync_pivot()
    {
        const int blocks = 100;

        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 2 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: 0);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        testBlockchain.BlockTree.SyncPivot = (blocks, Hash256.Zero);
        historyPruner.TryPruneHistory(CancellationToken.None);

        Assert.That(testBlockchain.BlockTree.FindBlock(1UL, BlockTreeLookupOptions.None), Is.Null,
            "a missing sync pivot must not consume the initial pass's interval bypass");
    }

    [Test]
    public async Task Initial_pruning_pass_bypasses_interval_once()
    {
        const int blocks = 100;
        const ulong initialCutoff = 36;
        const ulong laterCutoff = 68;

        HistoryConfig historyConfig = new() { Pruning = PruningModes.Rolling, RetentionEpochs = 1 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(historyPruner.OldestBlockHeader?.Number, Is.EqualTo(initialCutoff));
            Assert.That(testBlockchain.BlockTree.FindBlock(initialCutoff - 1, BlockTreeLookupOptions.None), Is.Null);
        }

        historyConfig.RetentionEpochs = 0;
        historyPruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(historyPruner.CutoffBlockNumber, Is.EqualTo(laterCutoff));
            Assert.That(historyPruner.OldestBlockHeader?.Number, Is.EqualTo(initialCutoff));
            Assert.That(testBlockchain.BlockTree.FindBlock(50UL, BlockTreeLookupOptions.None), Is.Not.Null,
                "a same-head pass remains interval-throttled after the initial pass");
        }
    }

    // Cutoff = head - (retention + 1) * 32: one epoch of slack below the CL's serving window.
    [TestCase(33024UL, null, 2_000_000UL, 33024UL, 943_200UL)] // the chain floor
    [TestCase(15000UL, null, 2_000_000UL, 15000UL, 1_519_968UL)] // another floor
    [TestCase(33024UL, 40000u, 2_000_000UL, 40000UL, 719_968UL)]
    [TestCase(33024UL, null, 2_000_031UL, 33024UL, 943_231UL)] // last slot of an epoch
    public void Rolling_retention_defaults_to_the_chain_floor(ulong floor, uint? retentionEpochs, ulong head, ulong expectedEpochs, ulong expectedCutoff)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.WithNumber(head).TestObject);

        HistoryPruner pruner = CreatePruner(
            blockTree,
            new TestSpecProvider(new ReleaseSpec { MinHistoryRetentionEpochs = floor }),
            new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = retentionEpochs });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pruner.RetentionEpochs, Is.EqualTo(expectedEpochs));
            Assert.That(pruner.CutoffBlockNumber, Is.EqualTo(expectedCutoff));
            // The CL serves from the start of epoch (head epoch - N).
            Assert.That(pruner.CutoffBlockNumber, Is.LessThanOrEqualTo((head / 32 - expectedEpochs) * 32));
        }
    }

    [TestCase(0UL, true, BeaconGenesisBlockNumber)]
    [TestCase(100UL, true, BeaconGenesisBlockNumber)]
    [TestCase(0UL, false, 1UL)]
    [TestCase(100UL, false, 1UL)]
    public void Ancient_barriers_cutoff_follows_the_tree_pivot(ulong configPivotNumber, bool fastSync, ulong expectedCutoff)
    {
        // A pivot supplied by the consensus layer reaches only the block tree, after the pruner is built, and never the config.
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.SyncPivot.Returns((configPivotNumber, TestItem.KeccakA));
        blockTree.Head.Returns(Build.A.Block.WithNumber(200).TestObject);
        SyncConfig syncConfig = new()
        {
            FastSync = fastSync,
            SnapSync = fastSync,
            PivotNumber = configPivotNumber,
            AncientBodiesBarrier = BeaconGenesisBlockNumber,
            AncientReceiptsBarrier = BeaconGenesisBlockNumber + 30,
        };

        HistoryPruner pruner = CreatePruner(
            blockTree,
            new TestSpecProvider(new ReleaseSpec()),
            new HistoryConfig { Pruning = PruningModes.UseAncientBarriers, PruningInterval = 0 },
            syncConfig: syncConfig);
        blockTree.SyncPivot.Returns((100UL, TestItem.KeccakA));

        // The bodies feed stops at max(1, min(tree pivot, bodies barrier)), so blocks below it are the ones to prune.
        // Without fast sync no feed runs and the config pivot reads 0, so nothing is pruned.
        Assert.That(pruner.CutoffBlockNumber, Is.EqualTo(expectedCutoff));
    }

    [Test]
    public void Geth_retention_upper_bound_preserves_history([Values("4294967295", "\"0xffffffff\"")] string retentionEpochs)
    {
        using MemoryStream genesis = new(Encoding.UTF8.GetBytes($$"""
            { "config": { "chainId": 1, "minHistoryRetentionEpochs": {{retentionEpochs}} }, "difficulty": "0x1", "gasLimit": "0x8000000", "alloc": {} }
            """));
        ChainSpecBasedSpecProvider specProvider = new(new GethGenesisLoader(new EthereumJsonSerializer()).Load(genesis));
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.WithNumber(2_000_000).TestObject);

        HistoryPruner pruner = CreatePruner(blockTree, specProvider, new HistoryConfig { Pruning = PruningModes.Rolling });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pruner.RetentionEpochs, Is.EqualTo((ulong)uint.MaxValue));
            Assert.That(pruner.GetRetentionBlocks(pruner.RetentionEpochs), Is.EqualTo(137_438_953_440UL));
            Assert.That(pruner.CutoffBlockNumber, Is.Zero);
        }
    }

    [TestCase(0UL, 100000u, 0UL, 3533u, false)]
    [TestCase(100UL, 10u, 0UL, 3533u, true)]      // block retention below min
    [TestCase(0UL, 100000u, 3533UL, 3000u, true)] // BAL retention below min
    [TestCase(0UL, 100000u, 3533UL, 3533u, false)] // BAL retention exactly at min
    [TestCase(0UL, 100000u, 14299UL, null, false)] // unset BAL retention defaults to the chain floor
    [TestCase(0UL, 100000u, 20000UL, null, false)]
    [TestCase(14299UL, null, 0UL, 3533u, false)] // unset block retention defaults to the floor
    [TestCase(14299UL, 14298u, 0UL, 3533u, true)]
    public void Validates_config(ulong minHistoryRetentionEpochs, uint? retentionEpochs, ulong minBalRetentionEpochs, uint? balRetentionEpochs, bool shouldThrow)
    {
        IHistoryConfig historyConfig = new HistoryConfig
        {
            Pruning = PruningModes.Rolling,
            RetentionEpochs = retentionEpochs,
            BalRetentionEpochs = balRetentionEpochs,
        };
        ISpecProvider specProvider = new TestSpecProvider(new ReleaseSpec
        {
            MinHistoryRetentionEpochs = minHistoryRetentionEpochs,
            MinBalRetentionEpochs = minBalRetentionEpochs,
        });
        Action action = () => CreatePruner(Substitute.For<IBlockTree>(), specProvider, historyConfig);

        if (shouldThrow)
            Assert.Throws<HistoryPruner.HistoryPrunerException>(action);
        else
            Assert.DoesNotThrow(action);
    }

    private static HistoryPruner CreatePruner(IBlockTree blockTree, ISpecProvider specProvider, IHistoryConfig historyConfig, ILogManager? logManager = null, ISyncConfig? syncConfig = null, IChainLevelInfoRepository? chainLevels = null)
    {
        IDbProvider dbProvider = Substitute.For<IDbProvider>();
        dbProvider.MetadataDb.Returns(new TestMemDb());

        return new HistoryPruner(
            blockTree,
            Substitute.For<IReceiptPruner>(),
            Substitute.For<IBlockAccessListStore>(),
            specProvider,
            chainLevels ?? Substitute.For<IChainLevelInfoRepository>(),
            Substitute.For<IHeaderStore>(),
            dbProvider,
            historyConfig,
            new PruningConfig(),
            Substitute.For<IStateBoundary>(),
            BlocksConfig,
            syncConfig ?? SyncConfig,
            new ProcessExitSource(new()),
            Substitute.For<IBackgroundTaskScheduler>(),
            Substitute.For<IBlockProcessingQueue>(),
            NullPrunedReceiptRetention.Instance,
            logManager ?? LimboLogs.Instance);
    }

    [TestCase(null, true, true)]
    [TestCase(100u, true, false)]
    [TestCase(uint.MaxValue, true, false)]
    [TestCase(null, false, false)]
    public void Bal_only_default_retention_is_logged_before_pruning(uint? retentionEpochs, bool chainHasAccessLists, bool logs)
    {
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsInfo.Returns(true);
        ILogger wrappedLogger = new(logger);
        ILogManager logManager = Substitute.For<ILogManager>();
        logManager.GetClassLogger<HistoryPruner>().Returns(wrappedLogger);

        CreatePruner(
            Substitute.For<IBlockTree>(),
            new TestSpecProvider(new ReleaseSpec { IsEip7928Enabled = chainHasAccessLists, MinBalRetentionEpochs = 100 }),
            new HistoryConfig { Pruning = PruningModes.Disabled, BalRetentionEpochs = retentionEpochs },
            logManager);

        logger.Received(logs ? 1 : 0).Info("Pruning block access lists older than 100 epochs. Set History.BalRetentionEpochs to 4294967295 to keep all of them.");
    }

    // No pointer is persisted until the first pass, so a node switching to Rolling falls back to the oldest stored block.
    [TestCase(3_000_000UL, 0UL, true, TestName = "Rolling_default_warns_about_a_backlog_when_no_pointer_is_persisted")]
    [TestCase(2_000_000UL, 0UL, false, TestName = "Rolling_default_does_not_warn_about_less_than_a_window")]
    [TestCase(3_000_000UL, 1_000_000UL, false, TestName = "Rolling_default_does_not_warn_below_the_lowest_stored_block")]
    public void Rolling_default_warns_about_a_backlog_when_no_pointer_is_persisted(ulong head, ulong lowestBlock, bool warns)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.WithNumber(head).TestObject);
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        ILogger wrappedLogger = new(logger);
        ILogManager logManager = Substitute.For<ILogManager>();
        logManager.GetClassLogger<HistoryPruner>().Returns(wrappedLogger);

        blockTree.SyncPivot.Returns((head, Keccak.Zero));
        blockTree.GetLowestBlock().Returns(0UL);
        Block oldest = Build.A.Block.WithNumber(ulong.Max(1, lowestBlock)).TestObject;
        blockTree.FindBlock(Arg.Any<Hash256>(), Arg.Any<ulong?>()).Returns(oldest);
        IChainLevelInfoRepository levels = Substitute.For<IChainLevelInfoRepository>();
        levels.LoadLevel(Arg.Is<ulong>(n => n >= lowestBlock)).Returns(new ChainLevelInfo(true, new BlockInfo(oldest.Hash!, 0)));
        HistoryPruner pruner = CreatePruner(
            blockTree,
            new TestSpecProvider(new ReleaseSpec { MinHistoryRetentionEpochs = 33024 }),
            new HistoryConfig { Pruning = PruningModes.Rolling },
            logManager, new SyncConfig { FastSync = true, PivotNumber = head, DownloadBodiesInFastSync = false }, levels);

        logger.DidNotReceive().Warn(Arg.Is<string>(m => m.Contains("History.RetentionEpochs is not set")));
        _ = pruner.OldestBlockHeader;

        logger.Received(warns ? 1 : 0).Warn(Arg.Is<string>(m => m.Contains("History.RetentionEpochs is not set")));
    }

    [TestCase(null, false, TestName = "SetDeletePointerToOldestBlock_never_searches_while_no_body_was_inserted")]
    [TestCase(7000UL, false, TestName = "SetDeletePointerToOldestBlock_holds_above_the_static_barrier")]
    [TestCase(1UL, true, TestName = "SetDeletePointerToOldestBlock_releases_at_the_static_barrier")]
    public void SetDeletePointerToOldestBlock_holds_while_the_ancient_bodies_feed_is_descending(ulong? bodyPointer, bool searches)
    {
        TestMemDb metadataDb = new();
        if (bodyPointer is not null)
            metadataDb.Set(MetadataDbKeys.LowestInsertedBodyNumber, Rlp.Encode(bodyPointer.Value));
        IDbProvider dbProvider = Substitute.For<IDbProvider>();
        dbProvider.MetadataDb.Returns(metadataDb);
        dbProvider.BlocksDb.Returns(new TestMemDb());
        IChainLevelInfoRepository chainLevels = Substitute.For<IChainLevelInfoRepository>();

        HistoryPruner pruner = CreateDetachedPruner(dbProvider, chainLevels);

        for (int i = 0; i < 3; i++)
        {
            pruner.SetDeletePointerToOldestBlock();
        }

        if (searches)
            chainLevels.Received().LoadLevel(Arg.Any<ulong>());
        else
            chainLevels.DidNotReceive().LoadLevel(Arg.Any<ulong>());
    }

    [Test]
    public void SetDeletePointerToOldestBlock_releases_when_the_feed_marked_its_backfill_complete()
    {
        TestMemDb metadataDb = new();
        metadataDb.Set(MetadataDbKeys.LowestInsertedBodyNumber, Rlp.Encode(7000UL));
        metadataDb.Set(MetadataDbKeys.AncientBodiesDownloadComplete, [1]);
        IDbProvider dbProvider = Substitute.For<IDbProvider>();
        dbProvider.MetadataDb.Returns(metadataDb);
        dbProvider.BlocksDb.Returns(new TestMemDb());
        IChainLevelInfoRepository chainLevels = Substitute.For<IChainLevelInfoRepository>();

        HistoryPruner pruner = CreateDetachedPruner(dbProvider, chainLevels);

        pruner.SetDeletePointerToOldestBlock();
        chainLevels.Received().LoadLevel(Arg.Any<ulong>());
    }

    [Test]
    public void SetDeletePointerToOldestBlock_releases_a_pointer_parked_at_the_barrier_the_feed_last_started_with()
    {
        TestMemDb metadataDb = new();
        metadataDb.Set(MetadataDbKeys.LowestInsertedBodyNumber, Rlp.Encode(5000UL));
        metadataDb.Set(MetadataDbKeys.BodiesBarrierWhenStarted, ((long)5000).ToBigEndianByteArrayWithoutLeadingZeros());
        IDbProvider dbProvider = Substitute.For<IDbProvider>();
        dbProvider.MetadataDb.Returns(metadataDb);
        dbProvider.BlocksDb.Returns(new TestMemDb());
        IChainLevelInfoRepository chainLevels = Substitute.For<IChainLevelInfoRepository>();

        HistoryPruner pruner = CreateDetachedPruner(dbProvider, chainLevels);

        pruner.SetDeletePointerToOldestBlock();
        chainLevels.Received().LoadLevel(Arg.Any<ulong>());
    }

    [Test]
    public void OldestUnreclaimedBlockNumber_reads_the_persisted_boundary_before_the_pointers_load()
    {
        TestMemDb metadataDb = new();
        metadataDb.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode(5_000_000UL));
        metadataDb.Set(MetadataDbKeys.HistoryPruningReclaimCursor, Rlp.Encode(4_000_000UL));
        IDbProvider dbProvider = Substitute.For<IDbProvider>();
        dbProvider.MetadataDb.Returns(metadataDb);
        dbProvider.BlocksDb.Returns(new TestMemDb());
        IChainLevelInfoRepository chainLevels = Substitute.For<IChainLevelInfoRepository>();

        HistoryPruner pruner = CreateDetachedPruner(dbProvider, chainLevels);

        Assert.That(pruner.OldestUnreclaimedBlockNumber, Is.EqualTo(4_000_000UL),
            "before the pointers load, the persisted cursors are the truth, not the config barrier");
    }

    [Test]
    public void OldestUnreclaimedBlockNumber_floors_at_the_configured_barrier_before_the_pointers_load()
    {
        TestMemDb metadataDb = new();
        metadataDb.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode(5_000UL));
        metadataDb.Set(MetadataDbKeys.HistoryPruningReclaimCursor, Rlp.Encode(4_000UL));
        IDbProvider dbProvider = Substitute.For<IDbProvider>();
        dbProvider.MetadataDb.Returns(metadataDb);
        dbProvider.BlocksDb.Returns(new TestMemDb());
        IChainLevelInfoRepository chainLevels = Substitute.For<IChainLevelInfoRepository>();

        HistoryPruner pruner = CreateDetachedPruner(dbProvider, chainLevels, lowestBlock: 9_000UL);

        Assert.That(pruner.OldestUnreclaimedBlockNumber, Is.EqualTo(9_000UL),
            "a barrier raised above the persisted cursors refuses more than necessary, transiently");
    }

    [Test]
    public void OldestUnreclaimedBlockNumber_is_the_configured_barrier_when_nothing_was_persisted()
    {
        TestMemDb metadataDb = new();
        IDbProvider dbProvider = Substitute.For<IDbProvider>();
        dbProvider.MetadataDb.Returns(metadataDb);
        dbProvider.BlocksDb.Returns(new TestMemDb());
        IChainLevelInfoRepository chainLevels = Substitute.For<IChainLevelInfoRepository>();

        HistoryPruner pruner = CreateDetachedPruner(dbProvider, chainLevels, lowestBlock: 9_000UL);

        Assert.That(pruner.OldestUnreclaimedBlockNumber, Is.EqualTo(9_000UL),
            "with no persisted state the barrier is the whole answer, matching a never-pruned node");
    }

    [Test]
    public void SetDeletePointerToOldestBlock_holds_when_the_barrier_dropped_below_the_one_the_feed_last_started_with()
    {
        TestMemDb metadataDb = new();
        metadataDb.Set(MetadataDbKeys.LowestInsertedBodyNumber, Rlp.Encode(7000UL));
        metadataDb.Set(MetadataDbKeys.BodiesBarrierWhenStarted, ((long)7000).ToBigEndianByteArrayWithoutLeadingZeros());
        IDbProvider dbProvider = Substitute.For<IDbProvider>();
        dbProvider.MetadataDb.Returns(metadataDb);
        dbProvider.BlocksDb.Returns(new TestMemDb());
        IChainLevelInfoRepository chainLevels = Substitute.For<IChainLevelInfoRepository>();

        HistoryPruner pruner = CreateDetachedPruner(dbProvider, chainLevels);

        Assert.That(pruner.SetDeletePointerToOldestBlock(), Is.False,
            "a recorded barrier above the current one describes a finished descent the config since reopened");
        chainLevels.DidNotReceive().LoadLevel(Arg.Any<ulong>());
    }

    [Test]
    public void SetDeletePointerToOldestBlock_never_releases_a_written_pointer_above_the_barrier_without_the_marker()
    {
        TestMemDb metadataDb = new();
        IDbProvider dbProvider = Substitute.For<IDbProvider>();
        dbProvider.MetadataDb.Returns(metadataDb);
        dbProvider.BlocksDb.Returns(new TestMemDb());
        IChainLevelInfoRepository chainLevels = Substitute.For<IChainLevelInfoRepository>();

        HistoryPruner pruner = CreateDetachedPruner(dbProvider, chainLevels);

        for (ulong frontier = 9000; frontier > 8995; frontier--)
        {
            metadataDb.Set(MetadataDbKeys.LowestInsertedBodyNumber, Rlp.Encode(frontier));
            Assert.That(pruner.SetDeletePointerToOldestBlock(), Is.False);
            Assert.That(pruner.SetDeletePointerToOldestBlock(), Is.False,
                "a written pointer above the static barrier must hold until the completion marker releases it");
        }

        chainLevels.DidNotReceive().LoadLevel(Arg.Any<ulong>());
    }

    [Test]
    public void SetDeletePointerToOldestBlock_releases_a_written_pointer_when_synchronization_is_disabled()
    {
        TestMemDb metadataDb = new();
        metadataDb.Set(MetadataDbKeys.LowestInsertedBodyNumber, Rlp.Encode(9000UL));
        IDbProvider dbProvider = Substitute.For<IDbProvider>();
        dbProvider.MetadataDb.Returns(metadataDb);
        dbProvider.BlocksDb.Returns(new TestMemDb());
        IChainLevelInfoRepository chainLevels = Substitute.For<IChainLevelInfoRepository>();

        HistoryPruner pruner = CreateDetachedPruner(dbProvider, chainLevels, synchronizationEnabled: false);

        pruner.SetDeletePointerToOldestBlock();

        chainLevels.Received().LoadLevel(Arg.Any<ulong>());
    }

    [Test]
    public void A_frontier_frozen_by_disabled_synchronization_is_not_persisted_by_a_pruning_pass()
    {
        (HistoryPruner pruner, TestMemDb metadataDb, IPrunedReceiptRetention retention) = CreateFrontierFixture(synchronizationEnabled: false);

        Assert.That(pruner.OldestBlockHeader?.Number, Is.EqualTo(9_000UL));
        pruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningDeletePointer), Is.False,
                "a frozen frontier must not reach disk through a pruning-path save");
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningReclaimCursor), Is.False,
                "the frontier-seeded reclaim cursor must not reach disk either");
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningSliceCleanupCursor), Is.False,
                "the first-save sentinel of the cleanup cursor is pinned on the frozen path too");
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.BlockAccessListPruningDeletePointer), Is.True,
                "the pass itself persists normally");
        }
        retention.DidNotReceive().OnPruningPassStarting(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<ulong>());
    }

    [Test]
    public void Initial_pruning_pass_remains_pending_while_ancient_backfill_is_held()
    {
        (HistoryPruner pruner, TestMemDb metadataDb, IPrunedReceiptRetention retention) = CreateFrontierFixture(
            synchronizationEnabled: true,
            pruningInterval: 256);

        pruner.TryPruneHistory(CancellationToken.None);
        retention.DidNotReceive().OnPruningPassStarting(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<ulong>());
        Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningDeletePointer), Is.False,
            "the ancient backfill hold must leave the pruning state unloaded");

        metadataDb.Set(MetadataDbKeys.AncientBodiesDownloadComplete, [1]);
        metadataDb.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode(1UL));
        ulong cutoff = pruner.CutoffBlockNumber!.Value;
        retention.RetainedHeights(Arg.Any<ulong>(), Arg.Any<ulong>(), out Arg.Any<ulong>(), out Arg.Any<ulong>())
            .Returns(callInfo =>
            {
                callInfo[2] = callInfo.ArgAt<ulong>(0);
                callInfo[3] = callInfo.ArgAt<ulong>(1);
                return new HashSet<ulong>();
            });
        pruner.TryPruneHistory(CancellationToken.None);

        Assert.That(RlpCodec.Read(metadataDb.Get(MetadataDbKeys.HistoryPruningDeletePointer)!, static (ref RlpReader r) => r.DecodeULong()),
            Is.EqualTo(cutoff));
        retention.Received().OnPruningPassStarting(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<ulong>());
    }

    [Test]
    public void A_pruning_pass_without_progress_does_not_persist_a_discovered_boundary()
    {
        (HistoryPruner pruner, TestMemDb metadataDb, IPrunedReceiptRetention retention) = CreateFrontierFixture(synchronizationEnabled: true, markerPresent: true);

        Assert.That(pruner.OldestBlockHeader?.Number, Is.EqualTo(9_000UL));
        pruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningDeletePointer), Is.False);
            Assert.That(metadataDb.KeyExists(MetadataDbKeys.HistoryPruningReclaimCursor), Is.False);
        }
        retention.Received().OnPruningPassStarting(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<ulong>());
    }

    private static (HistoryPruner Pruner, TestMemDb MetadataDb, IPrunedReceiptRetention Retention) CreateFrontierFixture(bool synchronizationEnabled, bool markerPresent = false, ulong pruningInterval = 0)
    {
        TestMemDb metadataDb = new();
        metadataDb.Set(MetadataDbKeys.LowestInsertedBodyNumber, Rlp.Encode(9000UL));
        if (markerPresent)
        {
            metadataDb.Set(MetadataDbKeys.AncientBodiesDownloadComplete, [1]);
        }
        IDbProvider dbProvider = Substitute.For<IDbProvider>();
        dbProvider.MetadataDb.Returns(metadataDb);
        dbProvider.BlocksDb.Returns(new TestMemDb());
        dbProvider.ReceiptsDb.GetColumnDb(Arg.Any<ReceiptsColumns>()).Returns(new TestMemDb());
        IChainLevelInfoRepository chainLevels = Substitute.For<IChainLevelInfoRepository>();
        Block oldest = Build.A.Block.WithNumber(9_000UL).TestObject;
        chainLevels.LoadLevel(Arg.Is<ulong>(static n => n >= 9_000)).Returns(new ChainLevelInfo(true, new BlockInfo(oldest.Hash!, 0)));
        IPrunedReceiptRetention retention = Substitute.For<IPrunedReceiptRetention>();

        HistoryPruner pruner = CreateDetachedPruner(dbProvider, chainLevels, synchronizationEnabled: synchronizationEnabled, oldestBlock: oldest, balRetentionEpochs: 1, retention: retention, pruningInterval: pruningInterval);
        return (pruner, metadataDb, retention);
    }

    private static HistoryPruner CreateDetachedPruner(IDbProvider dbProvider, IChainLevelInfoRepository chainLevels, bool synchronizationEnabled = true, Block? oldestBlock = null, uint balRetentionEpochs = 3533, IPrunedReceiptRetention? retention = null, ulong lowestBlock = 0, ulong pruningInterval = 0)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.SyncPivot.Returns((10_000UL, Keccak.Zero));
        blockTree.Head.Returns(Build.A.Block.WithNumber(10_000UL).TestObject);
        blockTree.GetLowestBlock().Returns(lowestBlock);
        if (oldestBlock is not null)
        {
            blockTree.FindBlock(Arg.Any<Hash256>(), Arg.Any<ulong?>()).Returns(oldestBlock);
            blockTree.FindHeader(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>()).Returns(oldestBlock.Header);
        }

        return new HistoryPruner(
            blockTree,
            Substitute.For<IReceiptPruner>(),
            Substitute.For<IBlockAccessListStore>(),
            new TestSpecProvider(new ReleaseSpec()),
            chainLevels,
            Substitute.For<IHeaderStore>(),
            dbProvider,
            new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 100, PruningInterval = pruningInterval, BalRetentionEpochs = balRetentionEpochs },
            new PruningConfig(),
            Substitute.For<IStateBoundary>(),
            BlocksConfig,
            new SyncConfig { FastSync = true, PivotNumber = 10_000, DownloadBodiesInFastSync = true, SynchronizationEnabled = synchronizationEnabled },
            new ProcessExitSource(new()),
            Substitute.For<IBackgroundTaskScheduler>(),
            Substitute.For<IBlockProcessingQueue>(),
            retention ?? NullPrunedReceiptRetention.Instance,
            LimboLogs.Instance);
    }

    // Runs through the real scheduler, which replaces a missing timeout with its own 2 s default. The observation
    // window outlasts that default, so a disabled timeout must still leave the pass uncancelled at its end.
    [TestCase(1u, true)]
    [TestCase(0u, false)]
    public async Task SchedulePruneHistory_cancels_the_pass_only_when_the_configured_timeout_elapses(uint pruningTimeoutSeconds, bool expectCancelled)
    {
        IHistoryConfig historyConfig = new HistoryConfig
        {
            Pruning = PruningModes.Rolling,
            RetentionEpochs = 100000,
            PruningTimeoutSeconds = pruningTimeoutSeconds,
            PruningInterval = 0
        };

        await using BackgroundTaskScheduler realScheduler = new(Substitute.For<IBranchProcessor>(), Substitute.For<IChainHeadInfoProvider>(), 1, 16, LimboLogs.Instance);
        DeadlineObservingScheduler scheduler = new(realScheduler, TimeSpan.FromSeconds(3));
        using BasicTestBlockchain testBlockchain = await BasicTestBlockchain.Create(BuildContainer(historyConfig, scheduler));

        IHistoryPruner historyPruner = testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.SchedulePruneHistory();

        bool cancelled = await scheduler.CancelledWithinWindow.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(cancelled, Is.EqualTo(expectCancelled));
    }

    // Pointer = max(genesis block number, persisted DB value) — persisted value wins when above genesis
    [Test]
    public async Task Delete_pointer_is_not_reset_on_restart()
    {
        const int blocks = 100;
        const ulong storedPointer = 50;

        IHistoryConfig historyConfig = new HistoryConfig
        {
            Pruning = PruningModes.Rolling,
            RetentionEpochs = 2,
            PruningInterval = 0
        };

        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode(storedPointer));

        IHistoryPruner historyPruner = testBlockchain.Container.Resolve<IHistoryPruner>();

        Assert.That(historyPruner.OldestBlockHeader?.Number, Is.EqualTo(storedPointer));
    }

    [Test]
    public async Task Reclaim_stops_exactly_at_the_published_boundary()
    {
        const int blocks = 100;
        const ulong expectedBoundary = 36;

        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        List<Hash256> blockHashes = [];
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks, blockHashes: blockHashes);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(historyPruner.OldestBlockHeader?.Number, Is.EqualTo(expectedBoundary));
            Assert.That(testBlockchain.BlockTree.FindBlock(expectedBoundary - 1, BlockTreeLookupOptions.None), Is.Null,
                "the block below the boundary must be gone");
            Assert.That(testBlockchain.BlockTree.FindBlock(expectedBoundary, BlockTreeLookupOptions.None), Is.Not.Null,
                "the block AT the boundary is the oldest the node still announces and must survive the reclaim");
            Assert.That(testBlockchain.ReceiptStorage.HasBlock(expectedBoundary, blockHashes[(int)expectedBoundary]), Is.True,
                "its receipts go with it");
        }
    }

    [Test]
    public async Task Sweep_makes_progress_even_when_the_budget_is_already_spent()
    {
        const int blocks = 100;

        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Set(MetadataDbKeys.HistoryPruningTxIndexSweepCursor, [1, 2, 3]);

        // The sweep runs last, so it is the pass most likely to find the budget already gone.
        using CancellationTokenSource spent = new();
        spent.Cancel();

        ((HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>()).TryPruneHistory(spent.Token);

        Assert.That(metadataDb.Get(MetadataDbKeys.HistoryPruningTxIndexSweepCursor), Is.Not.EqualTo(new byte[] { 1, 2, 3 }),
            "the seeded cursor was never revisited, so the walk did not start");
    }

    [Test]
    public async Task Reclaim_makes_progress_even_when_the_budget_is_already_spent()
    {
        const int blocks = 100;

        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        // What the scheduler hands a pass that waited behind others, the deadline being stamped at enqueue.
        using CancellationTokenSource spent = new();
        spent.Cancel();

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(spent.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(historyPruner.OldestBlockHeader?.Number, Is.EqualTo(36UL), "the boundary still publishes");
            Assert.That(testBlockchain.BlockTree.FindBlock(1UL, BlockTreeLookupOptions.None), Is.Null,
                "and at least one chunk is reclaimed behind it, or the disk never comes back on a busy node");
        }
    }

    [Test]
    public async Task Reclaim_backlog_survives_a_restart()
    {
        const int blocks = 100;

        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        const ulong boundary = 36;

        // What a crash between the two metadata writes leaves. Seeded rather than produced by interrupting a pass,
        // because a chunk spans more heights than a test chain has, so an interrupted pass leaves nothing to resume.
        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode(boundary));
        metadataDb.Set(MetadataDbKeys.HistoryPruningReclaimCursor, Rlp.Encode(1UL));

        NewPrunerOver(testBlockchain).TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            for (ulong number = 1; number < boundary; number++)
            {
                Assert.That(testBlockchain.BlockTree.FindBlock(number, BlockTreeLookupOptions.None), Is.Null,
                    $"block {number} sits below a published boundary with the cursor still behind it - a restart that does not read the cursor back leaves it on disk forever");
            }

            Assert.That(testBlockchain.BlockTree.FindBlock(boundary, BlockTreeLookupOptions.None), Is.Not.Null);
        }
    }

    [Test]
    public async Task Sweep_resumes_after_restart_with_nothing_else_left_to_prune()
    {
        const int blocks = 100;

        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        // Blocks and access lists caught up, a sweep left half-finished. The sweep is then the only work owed, so a
        // pass has to be scheduled on the strength of its cursor alone rather than on some other pass being due.
        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode(36UL));
        metadataDb.Set(MetadataDbKeys.HistoryPruningReclaimCursor, Rlp.Encode(36UL));
        metadataDb.Set(MetadataDbKeys.HistoryPruningTxIndexSweepCursor, [1, 2, 3]);

        NewPrunerOver(testBlockchain).TryPruneHistory(CancellationToken.None);

        Assert.That(metadataDb.Get(MetadataDbKeys.HistoryPruningTxIndexSweepCursor), Is.Not.EqualTo(new byte[] { 1, 2, 3 }),
            "the pass never ran, so the half-finished sweep is stranded for the life of the process");
    }

    [Test]
    public async Task Reclaim_cursor_is_persisted_so_a_restart_can_read_it()
    {
        const int blocks = 100;

        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        ((HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>()).TryPruneHistory(CancellationToken.None);

        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        byte[]? cursor = metadataDb.Get(MetadataDbKeys.HistoryPruningReclaimCursor);

#pragma warning disable NUnit2045 // The cursor must exist before it is decoded.
        Assert.That(cursor, Is.Not.Null, "without this write the boundary is durable and the reclaim behind it is not");
#pragma warning restore NUnit2045
        Assert.That(RlpCodec.Read(cursor, static (ref RlpReader r) => r.DecodeULong()), Is.EqualTo(36UL));
    }

    [Test]
    public async Task Reclaim_on_a_database_with_no_cursor_starts_level_with_the_published_boundary()
    {
        const int blocks = 100;
        const ulong storedBoundary = 50;

        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        // A database pruned by the per-block code has a boundary and no cursor, and everything below it is gone.
        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Set(MetadataDbKeys.HistoryPruningDeletePointer, Rlp.Encode(storedBoundary));

        NewPrunerOver(testBlockchain).TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(testBlockchain.BlockTree.FindBlock(1UL, BlockTreeLookupOptions.None), Is.Not.Null,
                "the cursor defaulted below the boundary and reclaimed ground the boundary never covered");
            Assert.That(testBlockchain.BlockTree.FindBlock(storedBoundary - 1, BlockTreeLookupOptions.None), Is.Not.Null);
        }
    }

    [Test]
    public async Task Sweep_cursor_completing_a_cycle_reads_back_like_a_missing_key()
    {
        const int blocks = 100;

        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
        metadataDb.Set(MetadataDbKeys.HistoryPruningTxIndexSweepCursor, [1, 2, 3]);

        ((HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>()).TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            // Reaching the end stores an empty value rather than removing the key; both have to mean "start over".
            Assert.That(metadataDb.Get(MetadataDbKeys.HistoryPruningTxIndexSweepCursor), Is.Not.Null.And.Empty);
            Assert.That(() => NewPrunerOver(testBlockchain).TryPruneHistory(CancellationToken.None), Throws.Nothing);
        }
    }

    [Test]
    public async Task Cleanup_reclaims_a_height_a_bounded_slice_retained_once_its_window_has_moved_past_it()
    {
        const int blocks = 100;
        const ulong retainedHeight = 10;

        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        MutableRetention retention = new();
        retention.Retained.Add(retainedHeight);
        HistoryPruner pruner = NewPrunerOver(testBlockchain, retention);

        pruner.TryPruneHistory(CancellationToken.None);
        Assert.That(testBlockchain.BlockTree.FindBlock(retainedHeight, BlockTreeLookupOptions.None), Is.Not.Null,
            "while inside the slice window the height keeps its body");

        retention.Retained.Clear();
        retention.ExpiredUpperBound = 20;
        pruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(testBlockchain.BlockTree.FindBlock(retainedHeight, BlockTreeLookupOptions.None), Is.Null,
                "once the slice window has moved past it, the cleanup cursor reclaims what the main cursor never revisits");
            IDb metadataDb = testBlockchain.Container.Resolve<IDbProvider>().MetadataDb;
            Assert.That(metadataDb.Get(MetadataDbKeys.HistoryPruningSliceCleanupCursor), Is.Not.Null,
                "the cleanup cursor survives a restart or it re-tombstones the same ground forever");
        }
    }

    [Test]
    public async Task Sweep_lookup_falls_back_to_the_header_bloom_where_the_retention_cannot_answer()
    {
        const int blocks = 20;
        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: blocks);

        NeverAnsweringRetention retention = new(retainedHeight: 5);
        HistoryPruner pruner = NewPrunerOver(testBlockchain, retention);
        pruner.TryPruneHistory(CancellationToken.None);
        Func<ulong, bool> lookup = pruner.SweepRetentionLookup();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lookup(5), Is.True, "an unanswered height falls back to the header check instead of being retained wholesale");
            Assert.That(lookup(6), Is.False, "an unanswered height the header check declines is swept, not kept forever");
        }
    }

    private sealed class NeverAnsweringRetention(ulong retainedHeight) : IPrunedReceiptRetention
    {
        public bool ShouldRetainReceipts(BlockHeader header) => header.Number == retainedHeight;

        public IReadOnlySet<ulong> RetainedHeights(ulong fromInclusive, ulong toExclusive, out ulong answeredFrom, out ulong answeredTo)
        {
            answeredFrom = fromInclusive;
            answeredTo = fromInclusive;
            return new HashSet<ulong>();
        }
    }

    [Test]
    public async Task Pruning_hands_the_retention_the_receipts_frontier_not_the_bodies_one()
    {
        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, 100, syncPivot: 100);

        IDb receiptsDefault = testBlockchain.Container.Resolve<IDbProvider>().ReceiptsDb.GetColumnDb(ReceiptsColumns.Default);
        receiptsDefault.Set(Keccak.Zero, Rlp.Encode(60UL));

        FrontierCapturingRetention retention = new();
        HistoryPruner pruner = NewPrunerOver(testBlockchain, retention);
        pruner.TryPruneHistory(CancellationToken.None);

        Assert.That(retention.OldestStoredReceipts, Is.EqualTo(60UL),
            "the stamp floor must follow the receipt backfill's own pointer, not the bodies frontier the delete pointer measures");
    }

    [Test]
    public async Task Stamps_are_validated_on_the_first_call_after_startup_not_the_first_interval_boundary()
    {
        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 1000 };
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, 100, syncPivot: 100);

        IDb receiptsDefault = testBlockchain.Container.Resolve<IDbProvider>().ReceiptsDb.GetColumnDb(ReceiptsColumns.Default);
        receiptsDefault.Set(Keccak.Zero, Rlp.Encode(60UL));

        FrontierCapturingRetention retention = new();
        HistoryPruner pruner = NewPrunerOver(testBlockchain, retention);
        _ = pruner.OldestBlockHeader;
        pruner.TryPruneHistory(CancellationToken.None);

        Assert.That(retention.OldestStoredReceipts, Is.EqualTo(60UL),
            "the read side refuses every sliced address until the stamps are validated, so this must run on the first tick even when another caller loaded the pointers first and no interval boundary has work");
    }

    private sealed class FrontierCapturingRetention : IPrunedReceiptRetention
    {
        public ulong OldestStoredReceipts;

        public bool ShouldRetainReceipts(BlockHeader header) => false;

        public IReadOnlySet<ulong> RetainedHeights(ulong fromInclusive, ulong toExclusive, out ulong answeredFrom, out ulong answeredTo)
        {
            answeredFrom = fromInclusive;
            answeredTo = toExclusive;
            return new HashSet<ulong>();
        }

        public void OnPruningPassStarting(ulong oldestStoredReceipts, ulong reclaimedThrough, ulong sliceCleanupThrough)
            => OldestStoredReceipts = oldestStoredReceipts;
    }

    private sealed class MutableRetention : IPrunedReceiptRetention
    {
        public readonly HashSet<ulong> Retained = [];
        public ulong ExpiredUpperBound;

        public bool ShouldRetainReceipts(BlockHeader header) => Retained.Contains(header.Number);

        public IReadOnlySet<ulong> RetainedHeights(ulong fromInclusive, ulong toExclusive, out ulong answeredFrom, out ulong answeredTo)
        {
            answeredFrom = fromInclusive;
            answeredTo = toExclusive;
            HashSet<ulong> answer = [];
            foreach (ulong height in Retained)
            {
                if (height >= fromInclusive && height < toExclusive) answer.Add(height);
            }

            return answer;
        }

        public ulong ExpiredRetentionUpperBound() => ExpiredUpperBound;
    }

    private static HistoryPruner NewPrunerOver(BasicTestBlockchain testBlockchain, IPrunedReceiptRetention? retention = null)
    {
        HistoryPruner pruner = new(
            testBlockchain.Container.Resolve<IBlockTree>(),
            testBlockchain.Container.Resolve<IReceiptPruner>(),
            testBlockchain.Container.Resolve<IBlockAccessListStore>(),
            testBlockchain.Container.Resolve<ISpecProvider>(),
            testBlockchain.Container.Resolve<IChainLevelInfoRepository>(),
            testBlockchain.Container.Resolve<IHeaderStore>(),
            testBlockchain.Container.Resolve<IDbProvider>(),
            testBlockchain.Container.Resolve<IHistoryConfig>(),
            testBlockchain.Container.Resolve<IPruningConfig>(),
            testBlockchain.Container.Resolve<IStateBoundary>(),
            testBlockchain.Container.Resolve<IBlocksConfig>(),
            testBlockchain.Container.Resolve<ISyncConfig>(),
            testBlockchain.Container.Resolve<IProcessExitSource>(),
            testBlockchain.Container.Resolve<IBackgroundTaskScheduler>(),
            testBlockchain.Container.Resolve<IBlockProcessingQueue>(),
            retention ?? testBlockchain.Container.Resolve<IPrunedReceiptRetention>(),
            LimboLogs.Instance);
        testBlockchain.Container.Disposer.AddInstanceForAsyncDisposal(pruner);
        return pruner;
    }

    [Test]
    public async Task Reclaim_never_touches_genesis_or_the_sync_pivot()
    {
        const int blocks = 100;
        const ulong syncPivot = 20;

        // Retention low enough that the cutoff lands above the pivot, so only the pivot clamp holds it back.
        IHistoryConfig historyConfig = new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 1, PruningInterval = 0 };
        List<Hash256> blockHashes = [];
        using BasicTestBlockchain testBlockchain = await CreateBlockchainWithBlocks(historyConfig, blocks, syncPivot: syncPivot, blockHashes: blockHashes);

        HistoryPruner historyPruner = (HistoryPruner)testBlockchain.Container.Resolve<IHistoryPruner>();
        historyPruner.TryPruneHistory(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            CheckGenesisPreserved(testBlockchain, blockHashes[0]);
            Assert.That(testBlockchain.BlockTree.FindBlock(syncPivot, BlockTreeLookupOptions.None), Is.Not.Null,
                "the sync pivot is the floor of what re-execution can start from and must never be reclaimed");
            Assert.That(historyPruner.OldestBlockHeader?.Number, Is.LessThanOrEqualTo(syncPivot));
        }
    }

    private static void CheckGenesisPreserved(BasicTestBlockchain testBlockchain, Hash256 genesisHash)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(testBlockchain.BlockTree.FindBlock(0UL, BlockTreeLookupOptions.None), Is.Not.Null, "Genesis block should still exist");
            Assert.That(testBlockchain.BlockTree.FindHeader(0UL, BlockTreeLookupOptions.None), Is.Not.Null, "Genesis block header should still exist");
            Assert.That(testBlockchain.BlockTree.FindCanonicalBlockInfo(0UL), Is.Not.Null, "Genesis block info should still exist");
            Assert.That(testBlockchain.ReceiptStorage.HasBlock(0UL, genesisHash), Is.True, "Genesis block receipt should still exist");
        }
    }

    private static void CheckHeadPreserved(BasicTestBlockchain testBlockchain, ulong headNumber)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(testBlockchain.BlockTree.BestKnownNumber, Is.EqualTo(headNumber), "BestKnownNumber should be maintained");
            Assert.That(testBlockchain.BlockTree.Head?.Number, Is.EqualTo(headNumber), "Head should be maintained");
        }
    }

    private static void CheckBlockPreserved(BasicTestBlockchain testBlockchain, List<Hash256> blockHashes, ulong blockNumber)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(testBlockchain.BlockTree.FindBlock(blockNumber, BlockTreeLookupOptions.None), Is.Not.Null, $"Block {blockNumber} should still exist");
            Assert.That(testBlockchain.BlockTree.FindHeader(blockNumber, BlockTreeLookupOptions.None), Is.Not.Null, $"Header {blockNumber} should still exist");
            Assert.That(testBlockchain.BlockTree.FindCanonicalBlockInfo(blockNumber), Is.Not.Null, $"Block info {blockNumber} should still exist");
            Assert.That(testBlockchain.ReceiptStorage.HasBlock(blockNumber, blockHashes[(int)blockNumber]), Is.True, $"Receipt for block {blockNumber} should still exist");
        }
    }

    private static void CheckBlockPruned(BasicTestBlockchain testBlockchain, List<Hash256> blockHashes, ulong blockNumber)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(testBlockchain.BlockTree.FindBlock(blockNumber, BlockTreeLookupOptions.None), Is.Null, $"Block {blockNumber} should be pruned");
            Assert.That(testBlockchain.ReceiptStorage.HasBlock(blockNumber, blockHashes[(int)blockNumber]), Is.False, $"Receipt for block {blockNumber} should be pruned");

            // should still be preserved
            Assert.That(testBlockchain.BlockTree.FindHeader(blockNumber, BlockTreeLookupOptions.None), Is.Not.Null, $"Header {blockNumber} should still exist");
            Assert.That(testBlockchain.BlockTree.FindCanonicalBlockInfo(blockNumber), Is.Not.Null, $"Block info {blockNumber} should still exist");
        }
    }

    private static void CheckOldestAndCutoff(ulong oldest, ulong cutoff, IHistoryPruner historyPruner)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(historyPruner.CutoffBlockNumber, Is.EqualTo(cutoff));
            Assert.That(historyPruner.OldestBlockHeader, Is.Not.Null, "OldestBlockHeader should not be null");
            Assert.That(historyPruner.OldestBlockHeader?.Number, Is.EqualTo(oldest));
        }
    }

    private static async Task<BasicTestBlockchain> CreateBlockchainWithBlocks(
        IHistoryConfig historyConfig,
        int blocks,
        ulong? syncPivot = null,
        List<Hash256>? blockHashes = null,
        IBackgroundTaskScheduler? scheduler = null,
        bool fullSync = false,
        IStateBoundary? stateBoundary = null,
        ILogManager? logManager = null,
        IBlockAccessListStore? blockAccessListStore = null,
        bool enableBlockAccessLists = false,
        string? flatFilesDirectory = null)
    {
        IStateBoundary? effectiveStateBoundary = stateBoundary;
        if (effectiveStateBoundary is null && fullSync)
            effectiveStateBoundary = new TestStateBoundary();

        BasicTestBlockchain bc = await BasicTestBlockchain.Create(BuildContainer(
            historyConfig,
            scheduler,
            fullSync,
            effectiveStateBoundary,
            logManager,
            blockAccessListStore,
            enableBlockAccessLists,
            flatFilesDirectory));
        bc.Container.Resolve<IDbProvider>().MetadataDb.Set(MetadataDbKeys.LowestInsertedBodyNumber, Rlp.Encode(1UL));
        blockHashes?.Add(bc.BlockTree.Head!.Hash!);
        for (int i = 0; i < blocks; i++)
        {
            await bc.AddBlock();
            blockHashes?.Add(bc.BlockTree.Head!.Hash!);
        }
        if (stateBoundary is null && effectiveStateBoundary is TestStateBoundary testStateBoundary)
            testStateBoundary.BestPersistedState = ulong.MaxValue;

        if (syncPivot is { } pivot)
            bc.BlockTree.SyncPivot = (pivot, Hash256.Zero);
        return bc;
    }

    private sealed class DeadlineObservingScheduler(IBackgroundTaskScheduler inner, TimeSpan window) : IBackgroundTaskScheduler
    {
        public TaskCompletionSource<bool> CancelledWithinWindow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryScheduleTask<TReq>(TReq request, Func<TReq, CancellationToken, Task> fulfillFunc, TimeSpan? timeout = null)
            where TReq : notnull, IBackgroundTaskRequest<TReq>
            => inner.TryScheduleTask(request, (req, token) =>
            {
                CancelledWithinWindow.TrySetResult(token.WaitHandle.WaitOne(window));
                return fulfillFunc(req, token);
            }, timeout);
    }

    private sealed class ImmediateBackgroundTaskScheduler : IBackgroundTaskScheduler
    {
        private readonly object _gate = new();
        private readonly List<Action> _pending = [];
        private int _completedCalls;
        private bool _hold;
        private TaskCompletionSource _completionChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _pendingAdded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CompletedCalls => Volatile.Read(ref _completedCalls);

        public void Hold()
        {
            lock (_gate)
            {
                _hold = true;
            }
        }

        public bool TryScheduleTask<TReq>(TReq request, Func<TReq, CancellationToken, Task> fulfillFunc, TimeSpan? timeout = null)
            where TReq : notnull, IBackgroundTaskRequest<TReq>
        {
            Action execute = () =>
            {
                try
                {
                    fulfillFunc(request, CancellationToken.None).GetAwaiter().GetResult();
                }
                finally
                {
                    TaskCompletionSource changed;
                    lock (_gate)
                    {
                        Interlocked.Increment(ref _completedCalls);
                        changed = _completionChanged;
                        _completionChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    changed.TrySetResult();
                }
            };

            lock (_gate)
            {
                if (_hold)
                {
                    _pending.Add(execute);
                    _pendingAdded.TrySetResult();
                    return true;
                }
            }

            execute();
            return true;
        }

        public Task WaitForPending() => _pendingAdded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void Release()
        {
            Action[] pending;
            lock (_gate)
            {
                _hold = false;
                pending = _pending.ToArray();
                _pending.Clear();
            }

            foreach (Action execute in pending)
                execute();
        }

        /// <summary>Waits until at least <paramref name="expected"/> scheduled pruning passes have completed.</summary>
        public async Task WaitForCompletedCalls(int expected)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    if (CompletedCalls >= expected) return;
                    changed = _completionChanged.Task;
                }

                await changed.WaitAsync(timeout.Token);
            }
        }
    }

    private static Action<ContainerBuilder> BuildContainer(
        IHistoryConfig historyConfig,
        IBackgroundTaskScheduler? scheduler = null,
        bool fullSync = false,
        IStateBoundary? stateBoundary = null,
        ILogManager? logManager = null,
        IBlockAccessListStore? blockAccessListStore = null,
        bool enableBlockAccessLists = false,
        string? flatFilesDirectory = null)
    {
        // n.b. in prod MinHistoryRetentionEpochs should be 33024, however not feasible to test this
        ReleaseSpec releaseSpec = enableBlockAccessLists
            ? new ReleaseSpec { IsEip7928Enabled = true, MinBalRetentionEpochs = 1, MinHistoryRetentionEpochs = 0 }
            : new ReleaseSpec { MinHistoryRetentionEpochs = 0 };
        ISpecProvider specProvider = new TestSpecProvider(releaseSpec);

        // prevent pruner being triggered by empty queue
        IBlockProcessingQueue blockProcessingQueue = Substitute.For<IBlockProcessingQueue>();

        ISyncConfig syncConfig = fullSync ? CreateFullSyncConfig() : SyncConfig;

        return containerBuilder =>
        {
            containerBuilder
            .AddSingleton(specProvider)
            .AddSingleton(blockProcessingQueue)
            .AddSingleton(historyConfig)
            .AddSingleton(BlocksConfig)
            .AddSingleton(syncConfig);

            if (stateBoundary is not null)
                containerBuilder.AddSingleton(stateBoundary);

            if (scheduler is not null)
                containerBuilder.AddSingleton(scheduler);

            if (logManager is not null)
                containerBuilder.AddSingleton(logManager);

            if (blockAccessListStore is not null)
                containerBuilder.AddSingleton(blockAccessListStore);

            if (flatFilesDirectory is not null)
            {
                IHistoryCutoff noCutoff = Substitute.For<IHistoryCutoff>();
                noCutoff.CutoffBlockNumber.Returns((ulong?)null);
                foreach (string name in new[] { DbNames.Blocks, DbNames.Receipts, DbNames.BlockAccessLists })
                {
                    containerBuilder.AddKeyedSingleton<IFlatFileStore>(name, _ =>
                        new FlatFileStore(Path.Combine(flatFilesDirectory, name), FlatFileCodec.None, FlatFileStore.MaxOpenFiles, FileAccess.ReadWrite));
                    containerBuilder.AddKeyedSingleton(name, noCutoff);
                }

                // The mover needs databases with sorted views.
                containerBuilder.AddKeyedSingleton<IDb>(DbNames.Blocks, _ => new TestMemDb());
                containerBuilder.AddKeyedSingleton<IDb>(DbNames.BlockAccessLists, _ => new TestMemDb());
            }
        };
    }
}
