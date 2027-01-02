// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.History;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Serialization.Json;
using Nethermind.State;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using NJsonSchema.Validation;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules.Eth;

public partial class EthRpcModuleTests
{
    private static readonly ResourceAvailability Available = new(Disabled: false, OldestBlock: 0UL);
    private static readonly ResourceAvailability Disabled = new(Disabled: true, OldestBlock: null);

    private static EthCapabilities GetCaps(
        ulong? retentionWindow = null,
        ulong headNumber = 1000,
        ulong? oldestStateBlock = null,
        SyncConfig? syncConfig = null,
        ulong? lowestInsertedBody = null,
        ulong? lowestInsertedReceipt = null,
        IHistoryConfig? historyConfig = null,
        IHistoryPruner? historyPruner = null,
        IReceiptConfig? receiptConfig = null,
        ulong? bestSuggestedNumber = null,
        ulong lowestIndexedTxBlock = 0)
    {
        Block head = Build.A.Block.WithNumber(headNumber).TestObject;
        IReadOnlyBlockTree blockTree = Substitute.For<IReadOnlyBlockTree>();
        blockTree.Head.Returns(head);
        blockTree.BestSuggestedHeader.Returns(bestSuggestedNumber is { } best ? Build.A.BlockHeader.WithNumber(best).TestObject : head.Header);

        IStateBoundary boundary = Substitute.For<IStateBoundary>();
        boundary.OldestStateBlock.Returns(oldestStateBlock);
        boundary.RetentionWindowBlocks.Returns(retentionWindow);

        ISyncPointers syncPointers = Substitute.For<ISyncPointers>();
        syncPointers.LowestInsertedBodyNumber.Returns(lowestInsertedBody);
        syncPointers.LowestInsertedReceiptBlockNumber.Returns(lowestInsertedReceipt);

        IReceiptStorage receiptStorage = Substitute.For<IReceiptStorage>();
        receiptStorage.LowestIndexedTxBlockNumber.Returns(lowestIndexedTxBlock);

        return new EthCapabilitiesProvider(
            blockTree,
            boundary,
            syncConfig ?? new SyncConfig(),
            receiptConfig ?? new ReceiptConfig { TxLookupLimit = 0 },
            receiptStorage,
            syncPointers,
            historyConfig ?? Substitute.For<IHistoryConfig>(),
            historyPruner ?? Substitute.For<IHistoryPruner>()).GetCapabilities();
    }

    private static IHistoryPruner MockHistoryPruner(ulong oldestBlockNumber, ulong retentionEpochs = 0)
    {
        IHistoryPruner pruner = Substitute.For<IHistoryPruner>();
        pruner.OldestBlockHeader.Returns(Build.A.BlockHeader.WithNumber(oldestBlockNumber).TestObject);
        pruner.RetentionEpochs.Returns(retentionEpochs);
        pruner.GetRetentionBlocks(Arg.Any<ulong>()).Returns(call => (ulong)call[0] * 32UL);
        return pruner;
    }

    public sealed record CapabilitiesScenario(
        string Name,
        ResourceAvailability ExpectedState,
        ResourceAvailability ExpectedStateproofs,
        ResourceAvailability ExpectedReceipts,
        ResourceAvailability ExpectedBlocks)
    {
        public ulong? RetentionWindow { get; init; }
        public ulong HeadNumber { get; init; } = 1000;
        public ulong? OldestStateBlock { get; init; }
        public ulong? LowestInsertedBody { get; init; }
        public ulong? LowestInsertedReceipt { get; init; }
        public SyncConfig? SyncConfig { get; init; }
        public IHistoryConfig? HistoryConfig { get; init; }
        public IHistoryPruner? HistoryPruner { get; init; }
        public override string ToString() => Name;
    }

    private static IEnumerable<CapabilitiesScenario> CapabilitiesScenarios()
    {
        SyncConfig fullSync = new() { DownloadReceiptsInFastSync = true, PivotNumber = 0 };

        yield return new CapabilitiesScenario(
            Name: "archive_full_availability",
            ExpectedState: Available, ExpectedStateproofs: Available,
            ExpectedReceipts: Available, ExpectedBlocks: Available)
        { SyncConfig = fullSync };

        // Fast-synced node (state finalised) with default barriers (= 0): receipts present from genesis.
        yield return new CapabilitiesScenario(
            Name: "fast_sync_default_barriers_reports_genesis_receipts",
            ExpectedState: Available, ExpectedStateproofs: Available,
            ExpectedReceipts: Available, ExpectedBlocks: Available)
        {
            HeadNumber = 18_001_000,
            OldestStateBlock = 0,
            LowestInsertedBody = 0,
            LowestInsertedReceipt = 0,
            SyncConfig = new SyncConfig { FastSync = true, PivotNumber = 18_000_000, DownloadReceiptsInFastSync = true },
        };

        const ulong bodiesBarrier = 5_000_000;
        ResourceAvailability barrierBound = new(Disabled: false, OldestBlock: bodiesBarrier);
        yield return new CapabilitiesScenario(
            Name: "fast_sync_with_ancient_bodies_barrier_caps_blocks_and_receipts",
            ExpectedState: Available, ExpectedStateproofs: Available,
            ExpectedReceipts: barrierBound, ExpectedBlocks: barrierBound)
        {
            HeadNumber = 18_001_000,
            OldestStateBlock = 0,
            LowestInsertedBody = bodiesBarrier,
            LowestInsertedReceipt = bodiesBarrier,
            SyncConfig = new SyncConfig { FastSync = true, PivotNumber = 18_000_000, DownloadReceiptsInFastSync = true, AncientBodiesBarrier = bodiesBarrier },
        };

        yield return new CapabilitiesScenario(
            Name: "fast_sync_bodies_disabled_disables_blocks_and_receipts",
            ExpectedState: Available, ExpectedStateproofs: Available,
            ExpectedReceipts: Disabled, ExpectedBlocks: Disabled)
        { HeadNumber = 18_001_000, OldestStateBlock = 0, SyncConfig = new SyncConfig { FastSync = true, PivotNumber = 18_000_000, DownloadBodiesInFastSync = false } };

        const ulong bodiesBarrierLow = 3_000_000;
        const ulong receiptsBarrierHigh = 6_000_000;
        ResourceAvailability blocksAtBodiesBarrier = new(Disabled: false, OldestBlock: bodiesBarrierLow);
        ResourceAvailability receiptsAtReceiptsBarrier = new(Disabled: false, OldestBlock: receiptsBarrierHigh);
        yield return new CapabilitiesScenario(
            Name: "fast_sync_receipts_barrier_above_bodies_barrier",
            ExpectedState: Available, ExpectedStateproofs: Available,
            ExpectedReceipts: receiptsAtReceiptsBarrier, ExpectedBlocks: blocksAtBodiesBarrier)
        {
            HeadNumber = 18_001_000,
            OldestStateBlock = 0,
            LowestInsertedBody = bodiesBarrierLow,
            LowestInsertedReceipt = receiptsBarrierHigh,
            SyncConfig = new SyncConfig { FastSync = true, PivotNumber = 18_000_000, DownloadReceiptsInFastSync = true, AncientBodiesBarrier = bodiesBarrierLow, AncientReceiptsBarrier = receiptsBarrierHigh },
        };

        yield return new CapabilitiesScenario(
            Name: "full_sync_with_irrelevant_bodies_flag_keeps_blocks_and_receipts",
            ExpectedState: Available, ExpectedStateproofs: Available,
            ExpectedReceipts: Available, ExpectedBlocks: Available)
        { SyncConfig = new SyncConfig { DownloadBodiesInFastSync = false } };

        // Mid-sync: bodies/receipts caught up to block 12M from pivot 18M; blocks/receipts oldest
        // tracks the actual progress, not the eventual barrier. State sync is finished
        // (OldestStateBlock = pivot) but historical block sync continues.
        const ulong midSyncBody = 12_000_000;
        const ulong midSyncReceipt = 12_500_000;
        const ulong midSyncStateFloor = 18_000_000UL;
        ResourceAvailability midSyncBlocks = new(Disabled: false, OldestBlock: midSyncBody);
        ResourceAvailability midSyncReceipts = new(Disabled: false, OldestBlock: midSyncReceipt);
        ResourceAvailability midSyncState = new(Disabled: false, OldestBlock: (long)midSyncStateFloor);
        yield return new CapabilitiesScenario(
            Name: "fast_sync_mid_progress_reports_actual_lowest_inserted",
            ExpectedState: midSyncState, ExpectedStateproofs: midSyncState,
            ExpectedReceipts: midSyncReceipts, ExpectedBlocks: midSyncBlocks)
        {
            HeadNumber = 18_001_000,
            OldestStateBlock = midSyncStateFloor,
            LowestInsertedBody = midSyncBody,
            LowestInsertedReceipt = midSyncReceipt,
            SyncConfig = new SyncConfig { FastSync = true, PivotNumber = 18_000_000, DownloadReceiptsInFastSync = true },
        };

        // Pre-state-sync: fast-sync configured but OldestStateBlock not yet written → State disabled.
        yield return new CapabilitiesScenario(
            Name: "fast_sync_before_state_finalised_disables_state",
            ExpectedState: Disabled, ExpectedStateproofs: Disabled,
            ExpectedReceipts: Available, ExpectedBlocks: Available)
        {
            HeadNumber = 18_001_000,
            LowestInsertedBody = 0,
            LowestInsertedReceipt = 0,
            SyncConfig = new SyncConfig { FastSync = true, PivotNumber = 18_000_000, DownloadReceiptsInFastSync = true },
        };

        // Early fast sync: barriers configured but descending pointers null — must be Disabled.
        yield return new CapabilitiesScenario(
            Name: "fast_sync_before_first_batch_disables_blocks_and_receipts",
            ExpectedState: Disabled, ExpectedStateproofs: Disabled,
            ExpectedReceipts: Disabled, ExpectedBlocks: Disabled)
        {
            HeadNumber = 18_001_000,
            SyncConfig = new SyncConfig { FastSync = true, PivotNumber = 18_000_000, DownloadReceiptsInFastSync = true, AncientBodiesBarrier = 5_000_000 },
        };

        const ulong fastSyncFloor = 18_000_000UL;
        ResourceAvailability fastSyncedState = new(Disabled: false, OldestBlock: (long)fastSyncFloor);
        yield return new CapabilitiesScenario(
            Name: "archive_after_fast_sync_reports_pivot_floor",
            ExpectedState: fastSyncedState, ExpectedStateproofs: fastSyncedState,
            ExpectedReceipts: Available, ExpectedBlocks: Available)
        { HeadNumber = 18_001_000, OldestStateBlock = fastSyncFloor, SyncConfig = fullSync };

        yield return new CapabilitiesScenario(
            Name: "full_pruning_before_first_run_looks_archive",
            ExpectedState: Available, ExpectedStateproofs: Available,
            ExpectedReceipts: Available, ExpectedBlocks: Available)
        { SyncConfig = fullSync };

        const ulong fullPruneFloor = 500UL;
        ResourceAvailability fullPruned = new(Disabled: false, OldestBlock: (long)fullPruneFloor);
        yield return new CapabilitiesScenario(
            Name: "full_pruning_after_run_reports_copied_state_floor",
            ExpectedState: fullPruned, ExpectedStateproofs: fullPruned,
            ExpectedReceipts: Available, ExpectedBlocks: Available)
        { OldestStateBlock = fullPruneFloor, SyncConfig = fullSync };

        const ulong retention = 128;
        const ulong memoryHead = 1000;
        ResourceAvailability memoryPruned = new(
            Disabled: false,
            OldestBlock: memoryHead - retention,
            DeleteStrategy: new DeleteStrategy("window", retention));
        yield return new CapabilitiesScenario(
            Name: "memory_pruning_window_dominates_old_floor",
            ExpectedState: memoryPruned, ExpectedStateproofs: memoryPruned,
            ExpectedReceipts: Available, ExpectedBlocks: Available)
        { RetentionWindow = retention, HeadNumber = memoryHead, OldestStateBlock = 0, SyncConfig = fullSync };

        // Floor dominates window — DeleteStrategy is suppressed so oldestBlock and head-retentionBlocks stay consistent.
        const ulong recentPivot = 950UL;
        ResourceAvailability postSyncMemory = new(Disabled: false, OldestBlock: (long)recentPivot);
        yield return new CapabilitiesScenario(
            Name: "memory_pruning_floor_dominates_window",
            ExpectedState: postSyncMemory, ExpectedStateproofs: postSyncMemory,
            ExpectedReceipts: Available, ExpectedBlocks: Available)
        { RetentionWindow = retention, HeadNumber = memoryHead, OldestStateBlock = recentPivot, SyncConfig = fullSync };

        yield return new CapabilitiesScenario(
            Name: "fast_sync_no_receipts_disables_tx_logs_receipts",
            ExpectedState: Available, ExpectedStateproofs: Available,
            ExpectedReceipts: Disabled, ExpectedBlocks: Available)
        {
            HeadNumber = 18_001_000,
            OldestStateBlock = 0,
            LowestInsertedBody = 0,
            SyncConfig = new SyncConfig { FastSync = true, PivotNumber = 18_000_000, DownloadReceiptsInFastSync = false },
        };

        yield return new CapabilitiesScenario(
            Name: "full_sync_with_irrelevant_receipts_flag_keeps_receipts",
            ExpectedState: Available, ExpectedStateproofs: Available,
            ExpectedReceipts: Available, ExpectedBlocks: Available)
        { SyncConfig = new SyncConfig { DownloadReceiptsInFastSync = false } };

        const ulong rollingFloor = 1000;
        const uint retentionEpochs = 200;
        ResourceAvailability rollingPruned = new(
            Disabled: false,
            OldestBlock: rollingFloor,
            DeleteStrategy: new DeleteStrategy("window", retentionEpochs * 32));
        yield return new CapabilitiesScenario(
            Name: "rolling_history_pruning_window_and_floor",
            ExpectedState: Available, ExpectedStateproofs: Available,
            ExpectedReceipts: rollingPruned, ExpectedBlocks: rollingPruned)
        {
            SyncConfig = fullSync,
            HistoryConfig = new HistoryConfig { Pruning = PruningModes.Rolling },
            HistoryPruner = MockHistoryPruner(rollingFloor, retentionEpochs),
        };

        const ulong ancientFloor = 500;
        ResourceAvailability ancientPruned = new(Disabled: false, OldestBlock: ancientFloor);
        yield return new CapabilitiesScenario(
            Name: "ancient_barriers_history_pruning_advances_floor",
            ExpectedState: Available, ExpectedStateproofs: Available,
            ExpectedReceipts: ancientPruned, ExpectedBlocks: ancientPruned)
        {
            SyncConfig = fullSync,
            HistoryConfig = new HistoryConfig { Pruning = PruningModes.UseAncientBarriers },
            HistoryPruner = MockHistoryPruner(ancientFloor),
        };
    }

    [Test]
    public void Eth_capabilities_no_head_disables_all_resources()
    {
        IReadOnlyBlockTree blockTree = Substitute.For<IReadOnlyBlockTree>();
        blockTree.Head.Returns((Block?)null);

        EthCapabilities caps = new EthCapabilitiesProvider(
            blockTree,
            Substitute.For<IStateBoundary>(),
            new SyncConfig(),
            new ReceiptConfig(),
            Substitute.For<IReceiptStorage>(),
            Substitute.For<ISyncPointers>(),
            Substitute.For<IHistoryConfig>(),
            Substitute.For<IHistoryPruner>()).GetCapabilities();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(caps.Head, Is.EqualTo(new ChainHead(0, Hash256.Zero)));
            Assert.That(caps.State, Is.EqualTo(Disabled));
            Assert.That(caps.Stateproofs, Is.EqualTo(Disabled));
            Assert.That(caps.Receipts, Is.EqualTo(Disabled));
            Assert.That(caps.Blocks, Is.EqualTo(Disabled));
            Assert.That(caps.Tx, Is.EqualTo(Disabled));
            Assert.That(caps.Logs, Is.EqualTo(Disabled));
        }
    }

    // tx and receipts promise lookups by hash, which end at the transaction index and not at the oldest stored receipt.
    [Test]
    public async Task Eth_capabilities_tx_and_receipts_start_at_the_oldest_block_found_by_hash()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithReceiptConfig(new ReceiptConfig { TxLookupLimit = 1 })
            .Build();
        Block head = chain.BlockTree.Head!;
        Block parent = chain.BlockTree.FindBlock(head.ParentHash!)!;
        string headNumber = $"0x{head.Number:x}";
        // The parent leaves the index on the background writer, when the head is written.
        chain.Container.Resolve<IDeferredBlockDataWriter>().Drain();

        JToken indexed = JToken.Parse(await chain.TestEthRpc("eth_getTransactionByHash", head.Transactions[0].Hash!.ToString()))["result"]!;
        JToken unindexed = JToken.Parse(await chain.TestEthRpc("eth_getTransactionByHash", parent.Transactions[0].Hash!.ToString()))["result"]!;
        JToken storedReceipts = JToken.Parse(await chain.TestEthRpc("eth_getBlockReceipts", $"0x{parent.Number:x}"))["result"]!;
        JToken capabilities = JToken.Parse(await chain.TestEthRpc("eth_capabilities"))["result"]!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(indexed.Type, Is.EqualTo(JTokenType.Object), "the head transaction is found by hash");
            Assert.That(unindexed.Type, Is.EqualTo(JTokenType.Null), "the parent's transaction has left the index");
            Assert.That(storedReceipts.Type, Is.EqualTo(JTokenType.Array), "the parent's receipts are still stored");
            Assert.That((string?)capabilities["tx"]!["oldestBlock"], Is.EqualTo(headNumber));
            Assert.That((string?)capabilities["receipts"]!["oldestBlock"], Is.EqualTo(headNumber));
            Assert.That((string?)capabilities["logs"]!["oldestBlock"], Is.EqualTo("0x0"));
        }
    }

    // Entries removed under a limit are not written again when the limit is raised or lifted. The limit is changed in
    // place, which is what a restart with another value does to a database indexed under the earlier one.
    [TestCase(0ul, TestName = "Eth_capabilities_tx_and_receipts_keep_the_index_floor_after_the_limit_is_lifted")]
    [TestCase(1000ul, TestName = "Eth_capabilities_tx_and_receipts_keep_the_index_floor_after_the_limit_is_raised")]
    public async Task Eth_capabilities_tx_and_receipts_start_where_an_earlier_limit_left_the_index(ulong laterLimit)
    {
        ReceiptConfig receiptConfig = new() { TxLookupLimit = 1 };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithReceiptConfig(receiptConfig)
            .Build();
        Block indexedFrom = chain.BlockTree.Head!;
        Block parent = chain.BlockTree.FindBlock(indexedFrom.ParentHash!)!;
        string indexFloor = $"0x{indexedFrom.Number:x}";
        chain.Container.Resolve<IDeferredBlockDataWriter>().Drain();

        receiptConfig.TxLookupLimit = laterLimit;
        Block head = await chain.AddBlock(TestRpcBlockchain.BuildSimpleTransaction.WithNonce(3).TestObject);
        chain.Container.Resolve<IDeferredBlockDataWriter>().Drain();

        JToken newest = JToken.Parse(await chain.TestEthRpc("eth_getTransactionByHash", head.Transactions[0].Hash!.ToString()))["result"]!;
        JToken kept = JToken.Parse(await chain.TestEthRpc("eth_getTransactionByHash", indexedFrom.Transactions[0].Hash!.ToString()))["result"]!;
        JToken removed = JToken.Parse(await chain.TestEthRpc("eth_getTransactionByHash", parent.Transactions[0].Hash!.ToString()))["result"]!;
        JToken capabilities = JToken.Parse(await chain.TestEthRpc("eth_capabilities"))["result"]!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(newest.Type, Is.EqualTo(JTokenType.Object), "the new head's transaction is found by hash");
            Assert.That(kept.Type, Is.EqualTo(JTokenType.Object), "the later limit keeps the block the earlier one had indexed");
            Assert.That(removed.Type, Is.EqualTo(JTokenType.Null), "the entry removed under the earlier limit is not restored");
            Assert.That((string?)capabilities["tx"]!["oldestBlock"], Is.EqualTo(indexFloor));
            Assert.That((string?)capabilities["receipts"]!["oldestBlock"], Is.EqualTo(indexFloor));
            Assert.That((string?)capabilities["logs"]!["oldestBlock"], Is.EqualTo("0x0"));
        }
    }

    // The index follows the best known block, so with a limit of 1 a head processed two blocks behind it is not indexed.
    [Test]
    public async Task Eth_capabilities_disables_tx_and_receipts_while_the_head_trails_the_best_known_block_by_the_index_limit()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithReceiptConfig(new ReceiptConfig { TxLookupLimit = 1 })
            .Build();
        Block previous = chain.BlockTree.Head!;
        BlockHeader bestKnown = Build.A.BlockHeader.WithNumber(previous.Number + 2).TestObject;
        chain.BlockTree.Insert(bestKnown, chain.BlockTree.GetTotalDifficulty(previous.Header)!.Value + 1_000_000_000ul);
        Block head = await chain.AddBlock(TestRpcBlockchain.BuildSimpleTransaction.WithNonce(3).SignedAndResolved(TestItem.PrivateKeyA).TestObject);
        chain.Container.Resolve<IDeferredBlockDataWriter>().Drain();

        JToken unindexed = JToken.Parse(await chain.TestEthRpc("eth_getTransactionByHash", head.Transactions[0].Hash!.ToString()))["result"]!;
        JToken capabilities = JToken.Parse(await chain.TestEthRpc("eth_capabilities"))["result"]!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(head.Number + 1), "the head trails the best known block");
            Assert.That((string?)capabilities["head"]!["number"], Is.EqualTo($"0x{head.Number:x}"));
            Assert.That(unindexed.Type, Is.EqualTo(JTokenType.Null), "the head transaction was not indexed");
            Assert.That((bool)capabilities["tx"]!["disabled"]!, Is.True, "tx");
            Assert.That((bool)capabilities["receipts"]!["disabled"]!, Is.True, "receipts");
            Assert.That((string?)capabilities["logs"]!["oldestBlock"], Is.EqualTo("0x0"));
        }
    }

    // The limit is 1000. A null expectedOldest stands for a disabled resource.
    [TestCase(10_000ul, 12_000ul, null, TestName = "Eth_capabilities_tx_index_head_trailing_the_best_block_by_twice_the_limit_is_not_indexed")]
    [TestCase(11_000ul, 12_000ul, null, TestName = "Eth_capabilities_tx_index_head_trailing_the_best_block_by_the_limit_is_not_indexed")]
    [TestCase(11_001ul, 12_000ul, 11_001ul, TestName = "Eth_capabilities_tx_index_head_trailing_the_best_block_by_less_than_the_limit_is_indexed")]
    [TestCase(11_500ul, 12_000ul, 11_001ul, TestName = "Eth_capabilities_tx_index_starts_where_blocks_were_indexed_against_the_best_block")]
    [TestCase(12_000ul, 11_000ul, 11_001ul, TestName = "Eth_capabilities_tx_index_is_measured_from_the_head_when_it_is_the_best_block")]
    public void Eth_capabilities_measures_the_transaction_index_from_the_best_known_block(ulong headNumber, ulong bestSuggestedNumber, ulong? expectedOldest)
    {
        EthCapabilities caps = GetCaps(headNumber: headNumber, bestSuggestedNumber: bestSuggestedNumber, receiptConfig: new ReceiptConfig { TxLookupLimit = 1000 });

        ResourceAvailability indexed = expectedOldest is null
            ? Disabled
            : new ResourceAvailability(Disabled: false, expectedOldest, new DeleteStrategy("window", 1000));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(caps.Tx, Is.EqualTo(indexed), nameof(caps.Tx));
            Assert.That(caps.Receipts, Is.EqualTo(indexed), nameof(caps.Receipts));
            Assert.That(caps.Logs, Is.EqualTo(Available), nameof(caps.Logs));
        }
    }

    // Head is 24,000,000 with rolling history pruning and an index limit of 2,350,000. Lookups by hash need both.
    [TestCase(33_024u, 0ul, 21_650_001ul, 1_056_768ul, TestName = "Eth_capabilities_tx_index_with_a_shorter_history_window_reports_the_history_window")]
    [TestCase(81_250u, 23_000_000ul, 23_000_000ul, 2_350_000ul, TestName = "Eth_capabilities_tx_index_with_a_longer_history_window_reports_the_index_window")]
    public void Eth_capabilities_tx_and_receipts_report_the_shorter_of_the_history_and_index_windows(uint retentionEpochs, ulong historyFloor, ulong expectedOldest, ulong expectedRetention)
    {
        EthCapabilities caps = GetCaps(
            headNumber: 24_000_000,
            historyConfig: new HistoryConfig { Pruning = PruningModes.Rolling },
            historyPruner: MockHistoryPruner(historyFloor, retentionEpochs),
            receiptConfig: new ReceiptConfig { TxLookupLimit = 2_350_000 });

        ResourceAvailability indexed = new(Disabled: false, expectedOldest, new DeleteStrategy("window", expectedRetention));
        ResourceAvailability stored = new(Disabled: false, historyFloor, new DeleteStrategy("window", retentionEpochs * 32UL));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(caps.Tx, Is.EqualTo(indexed), nameof(caps.Tx));
            Assert.That(caps.Receipts, Is.EqualTo(indexed), nameof(caps.Receipts));
            Assert.That(caps.Logs, Is.EqualTo(stored), nameof(caps.Logs));
        }
    }

    // Head is 1000. A null expectedOldest stands for a disabled resource. A limit is reported as a window even while
    // it removes nothing yet, since it will once the head has passed it.
    [TestCase(null, 0ul, 0ul, null, TestName = "Eth_capabilities_tx_index_unset_limit_indexes_everything")]
    [TestCase(0ul, 0ul, 0ul, null, TestName = "Eth_capabilities_tx_index_zero_limit_indexes_everything")]
    [TestCase(2_350_000ul, 0ul, 0ul, 2_350_000ul, TestName = "Eth_capabilities_tx_index_head_below_limit_reports_the_window")]
    [TestCase(1001ul, 0ul, 0ul, 1001ul, TestName = "Eth_capabilities_tx_index_limit_reaching_genesis_reports_the_window")]
    [TestCase(1000ul, 0ul, 1ul, 1000ul, TestName = "Eth_capabilities_tx_index_limit_of_head_drops_genesis")]
    [TestCase(100ul, 0ul, 901ul, 100ul, TestName = "Eth_capabilities_tx_index_limit_keeps_the_newest_blocks")]
    [TestCase(1ul, 0ul, 1000ul, 1ul, TestName = "Eth_capabilities_tx_index_limit_of_one_keeps_only_head")]
    [TestCase(100ul, 950ul, 950ul, 100ul, TestName = "Eth_capabilities_tx_index_stored_receipts_starting_above_the_index_stay_the_floor")]
    [TestCase(ulong.MaxValue, 0ul, null, null, TestName = "Eth_capabilities_tx_index_never_written_disables_lookups_by_hash")]
    public void Eth_capabilities_limits_tx_and_receipts_to_the_transaction_index(ulong? txLookupLimit, ulong oldestStoredReceipt, ulong? expectedOldest, ulong? expectedRetention)
    {
        EthCapabilities caps = GetCaps(lowestInsertedReceipt: oldestStoredReceipt, receiptConfig: new ReceiptConfig { TxLookupLimit = txLookupLimit });

        ResourceAvailability indexed = expectedOldest is null
            ? Disabled
            : new ResourceAvailability(Disabled: false, expectedOldest, expectedRetention is { } retention ? new DeleteStrategy("window", retention) : null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(caps.Tx, Is.EqualTo(indexed), nameof(caps.Tx));
            Assert.That(caps.Receipts, Is.EqualTo(indexed), nameof(caps.Receipts));
            Assert.That(caps.Logs, Is.EqualTo(new ResourceAvailability(Disabled: false, OldestBlock: oldestStoredReceipt)), nameof(caps.Logs));
        }
    }

    [Test]
    public void Eth_capabilities_tx_index_disables_hash_lookups_when_stored_receipts_start_above_head([Values(0ul, 500ul)] ulong limit)
    {
        EthCapabilities caps = GetCaps(
            headNumber: 1000,
            lowestInsertedReceipt: 1001,
            receiptConfig: new ReceiptConfig { TxLookupLimit = limit },
            lowestIndexedTxBlock: 900);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(caps.Tx, Is.EqualTo(Disabled));
            Assert.That(caps.Receipts, Is.EqualTo(Disabled));
        }
    }

    // Head is 1000 and the storage recorded that the index starts at 600. A null expectedOldest stands for a disabled resource.
    [TestCase(null, 600ul, 600ul, null, TestName = "Eth_capabilities_tx_index_recorded_floor_holds_with_an_unset_limit")]
    [TestCase(0ul, 600ul, 600ul, null, TestName = "Eth_capabilities_tx_index_recorded_floor_holds_with_a_zero_limit")]
    [TestCase(500ul, 600ul, 600ul, 500ul, TestName = "Eth_capabilities_tx_index_recorded_floor_holds_above_a_raised_limit")]
    [TestCase(100ul, 600ul, 901ul, 100ul, TestName = "Eth_capabilities_tx_index_lowered_limit_holds_above_the_recorded_floor")]
    [TestCase(0ul, 1001ul, null, null, TestName = "Eth_capabilities_tx_index_recorded_floor_above_the_head_disables_lookups_by_hash")]
    [TestCase(ulong.MaxValue, 600ul, null, null, TestName = "Eth_capabilities_tx_index_never_written_disables_lookups_by_hash_whatever_was_recorded")]
    public void Eth_capabilities_tx_and_receipts_start_at_the_recorded_index_floor(ulong? txLookupLimit, ulong lowestIndexedTxBlock, ulong? expectedOldest, ulong? expectedRetention)
    {
        EthCapabilities caps = GetCaps(receiptConfig: new ReceiptConfig { TxLookupLimit = txLookupLimit }, lowestIndexedTxBlock: lowestIndexedTxBlock);

        ResourceAvailability indexed = expectedOldest is null
            ? Disabled
            : new ResourceAvailability(Disabled: false, expectedOldest, expectedRetention is { } retention ? new DeleteStrategy("window", retention) : null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(caps.Tx, Is.EqualTo(indexed), nameof(caps.Tx));
            Assert.That(caps.Receipts, Is.EqualTo(indexed), nameof(caps.Receipts));
            Assert.That(caps.Logs, Is.EqualTo(Available), nameof(caps.Logs));
        }
    }

    // Stored receipts start at 23,000,000 under a rolling history window; the index was cut at 23,500,000 before its limit was lifted.
    [Test]
    public void Eth_capabilities_recorded_index_floor_keeps_the_history_window_without_a_limit()
    {
        EthCapabilities caps = GetCaps(
            headNumber: 24_000_000,
            historyConfig: new HistoryConfig { Pruning = PruningModes.Rolling },
            historyPruner: MockHistoryPruner(23_000_000, 81_250),
            receiptConfig: new ReceiptConfig { TxLookupLimit = 0 },
            lowestIndexedTxBlock: 23_500_000);

        DeleteStrategy historyWindow = new("window", 2_600_000);
        ResourceAvailability indexed = new(Disabled: false, 23_500_000, historyWindow);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(caps.Tx, Is.EqualTo(indexed), nameof(caps.Tx));
            Assert.That(caps.Receipts, Is.EqualTo(indexed), nameof(caps.Receipts));
            Assert.That(caps.Logs, Is.EqualTo(new ResourceAvailability(Disabled: false, 23_000_000, historyWindow)), nameof(caps.Logs));
        }
    }

    [Test]
    public void Eth_capabilities_without_stored_receipts_disables_tx_logs_receipts()
    {
        EthCapabilities caps = GetCaps(receiptConfig: new ReceiptConfig { StoreReceipts = false });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(caps.Tx, Is.EqualTo(Disabled), nameof(caps.Tx));
            Assert.That(caps.Logs, Is.EqualTo(Disabled), nameof(caps.Logs));
            Assert.That(caps.Receipts, Is.EqualTo(Disabled), nameof(caps.Receipts));
            Assert.That(caps.Blocks, Is.EqualTo(Available), nameof(caps.Blocks));
        }
    }

    [TestCaseSource(nameof(CapabilitiesScenarios))]
    public void Eth_capabilities_returns_expected_availability_for(CapabilitiesScenario s)
    {
        EthCapabilities caps = GetCaps(s.RetentionWindow, s.HeadNumber, s.OldestStateBlock, s.SyncConfig,
            s.LowestInsertedBody, s.LowestInsertedReceipt, s.HistoryConfig, s.HistoryPruner);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(caps.Head.Number, Is.EqualTo(s.HeadNumber));
            Assert.That(caps.Head.Hash, Is.Not.EqualTo(Hash256.Zero));
            Assert.That(caps.State, Is.EqualTo(s.ExpectedState), nameof(caps.State));
            Assert.That(caps.Stateproofs, Is.EqualTo(s.ExpectedStateproofs), nameof(caps.Stateproofs));
            Assert.That(caps.Tx, Is.EqualTo(s.ExpectedReceipts), nameof(caps.Tx));
            Assert.That(caps.Logs, Is.EqualTo(s.ExpectedReceipts), nameof(caps.Logs));
            Assert.That(caps.Receipts, Is.EqualTo(s.ExpectedReceipts), nameof(caps.Receipts));
            Assert.That(caps.Blocks, Is.EqualTo(s.ExpectedBlocks), nameof(caps.Blocks));
        }
    }

    /// <summary>
    /// JSON schema mirroring ethereum/execution-apis#755 — guards against naming-policy regressions
    /// (e.g. accidental return to <c>blockNumber</c>/<c>blockHash</c>) and missing required fields.
    /// </summary>
    private const string EthCapabilitiesSchema = """
        {
          "$schema": "http://json-schema.org/draft-07/schema#",
          "type": "object",
          "additionalProperties": false,
          "required": ["head", "state", "tx", "logs", "receipts", "blocks", "stateproofs"],
          "properties": {
            "head": {
              "type": "object",
              "additionalProperties": false,
              "required": ["number", "hash"],
              "properties": {
                "number": { "type": "string", "pattern": "^0x[0-9a-fA-F]+$" },
                "hash": { "type": "string", "pattern": "^0x[0-9a-fA-F]{64}$" }
              }
            },
            "state": { "$ref": "#/definitions/resource" },
            "tx": { "$ref": "#/definitions/resource" },
            "logs": { "$ref": "#/definitions/resource" },
            "receipts": { "$ref": "#/definitions/resource" },
            "blocks": { "$ref": "#/definitions/resource" },
            "stateproofs": { "$ref": "#/definitions/resource" }
          },
          "definitions": {
            "resource": {
              "type": "object",
              "additionalProperties": false,
              "required": ["disabled"],
              "properties": {
                "disabled": { "type": "boolean" },
                "oldestBlock": { "type": "string", "pattern": "^0x[0-9a-fA-F]+$" },
                "deleteStrategy": {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["type", "retentionBlocks"],
                  "properties": {
                    "type": { "type": "string", "enum": ["window"] },
                    "retentionBlocks": { "type": "string", "pattern": "^0x[0-9a-fA-F]+$" }
                  }
                }
              }
            }
          }
        }
        """;

    [Test]
    public async Task Eth_capabilities_json_matches_spec_schema()
    {
        EthCapabilities caps = GetCaps(
            retentionWindow: 64,
            headNumber: 1000,
            syncConfig: new SyncConfig { DownloadReceiptsInFastSync = true, PivotNumber = 0 });

        string json = new EthereumJsonSerializer().Serialize(caps);
        JsonSchema schema = await JsonSchema.FromJsonAsync(EthCapabilitiesSchema);
        ICollection<ValidationError> errors = schema.Validate(json);

        Assert.That(errors, Is.Empty, () => string.Join("\n", errors));
    }
}
