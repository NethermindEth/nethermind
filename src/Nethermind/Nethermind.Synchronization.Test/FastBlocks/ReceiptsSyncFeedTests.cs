// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Test.Threading;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Historical;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Db;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Logging;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using Nethermind.Synchronization.Reporting;
using Nethermind.Synchronization.Test.ParallelSync;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;
using Nethermind.Stats.SyncLimits;
using Nethermind.History;

namespace Nethermind.Synchronization.Test.FastBlocks;

public class ReceiptsSyncFeedTests
{
    private class Scenario
    {
        public Scenario(ISpecProvider specProvider, int nonEmptyBlocks, int txPerBlock, int emptyBlocks = 0)
        {
            int pivot = checked((int)ScenarioPivotNumber);
            Blocks = new Block[pivot + 1];
            Blocks[0] = Build.A.Block.Genesis.TestObject;

            Block parent = Blocks[0]!;
            for (int blockNumber = 1; blockNumber <= pivot; blockNumber++)
            {
                Block block = Build.A.Block
                    .WithParent(parent)
                    .WithTransactions(blockNumber > pivot - nonEmptyBlocks ? txPerBlock : 0, specProvider).TestObject;

                if (blockNumber > pivot - nonEmptyBlocks - emptyBlocks)
                    Blocks[blockNumber] = block;

                if (blockNumber == pivot - nonEmptyBlocks - emptyBlocks + 1)
                    LowestInsertedBody = block;

                parent = block;
            }

            BlocksByHash = Blocks
                .Where(static b => b is not null)
                .ToDictionary(static b => b!.Hash!, static b => b!);
        }

        public Dictionary<Hash256, Block> BlocksByHash { get; }
        public Block?[] Blocks { get; }
        public Block? LowestInsertedBody { get; }
    }

    private static readonly ISpecProvider _specProvider;
    private IReceiptStorage _receiptStorage;
    private IReceiptsInsertBatch _insertBatch;
    private ISyncPointers _syncPointers;
    private ISyncPeerPool _syncPeerPool;
    private ReceiptsSyncFeed _feed;
    private ISyncConfig _syncConfig;
    private ISyncReport _syncReport;
    private IBlockTree _blockTree;
    private IBlockStore _blockStore;
    private static readonly BlockDecoder BlockDecoder = new();
    private IDb _metadataDb;
    private IHistoryPruner _historyPruner;

    private const ulong ScenarioPivotNumber = 1024;
    // Per test: NUnit reuses the fixture instance, and a test may raise it.
    private ulong _pivotNumber;

    private static readonly Scenario _1024BodiesWithOneTxEach;
    private static readonly Scenario _256BodiesWithOneTxEach;
    private static readonly Scenario _64BodiesWithOneTxEach;
    private static readonly Scenario _64BodiesWithOneTxEachFollowedByEmpty;

    private ProgressLogger _progressLogger = null!;

    static ReceiptsSyncFeedTests()
    {
        _specProvider = new TestSingleReleaseSpecProvider(Istanbul.Instance);
        _1024BodiesWithOneTxEach = new Scenario(_specProvider, 1024, 1);
        _256BodiesWithOneTxEach = new Scenario(_specProvider, 256, 1);
        _64BodiesWithOneTxEach = new Scenario(_specProvider, 64, 1);
        _64BodiesWithOneTxEachFollowedByEmpty = new Scenario(_specProvider, 64, 1, 1024 - 64);
    }

    [SetUp]
    public void Setup()
    {
        _pivotNumber = ScenarioPivotNumber;
        _receiptStorage = Substitute.For<IReceiptStorage>();
        _insertBatch = Substitute.For<IReceiptsInsertBatch>();
        _receiptStorage.StartInsertBatch().Returns(_insertBatch);
        _syncPointers = new MemorySyncPointers();
        _blockTree = Substitute.For<IBlockTree>();
        _blockStore = Substitute.For<IBlockStore>();
        _historyPruner = Substitute.For<IHistoryPruner>();
        _metadataDb = new TestMemDb();

        _syncConfig = new TestSyncConfig
        {
            FastSync = true,
            PivotNumber = _pivotNumber,
            PivotHash = Keccak.Zero.ToString()
        };
        _blockTree.SyncPivot.Returns((_pivotNumber, Keccak.Zero));

        _syncPeerPool = Substitute.For<ISyncPeerPool>();
        _syncReport = Substitute.For<ISyncReport>();

        _progressLogger = new ProgressLogger("Receipts", LimboLogs.Instance);
        _syncReport.FastBlocksReceipts.Returns(_progressLogger);

        _feed = CreateFeed();
    }

    [TearDown]
    public void TearDown()
    {
        _insertBatch?.Dispose();
        _feed?.Dispose();
        _syncPeerPool?.DisposeAsync();
        _syncReport?.Dispose();
        _metadataDb?.Dispose();
    }

    private ReceiptsSyncFeed CreateFeed(IReceiptsRootCalculator? receiptsRootCalculator = null) =>
        new(
            _specProvider,
            _blockTree,
            _blockStore,
            _receiptStorage,
            receiptsRootCalculator ?? ReceiptsRootCalculator.Instance,
            _syncPointers,
            _syncPeerPool,
            _syncConfig,
            _syncReport,
            _historyPruner,
            _metadataDb,
            LimboLogs.Instance);

    [Test]
    public void Should_throw_when_fast_block_not_enabled()
    {
        _syncConfig = new TestSyncConfig { FastSync = false };
        Assert.Throws<InvalidOperationException>(
            () => _feed = new ReceiptsSyncFeed(
                _specProvider,
                _blockTree,
                _blockStore,
                _receiptStorage,
                ReceiptsRootCalculator.Instance,
                _syncPointers,
                _syncPeerPool,
                _syncConfig,
                _syncReport,
                _historyPruner,
                _metadataDb,
                LimboLogs.Instance));
    }

    [Test]
    public async Task Should_finish_on_start_when_receipts_not_stored()
    {
        _syncPointers.LowestInsertedReceiptBlockNumber = 0;
        _feed = new ReceiptsSyncFeed(
            _specProvider,
            _blockTree,
            _blockStore,
            NullReceiptStorage.Instance,
            ReceiptsRootCalculator.Instance,
            _syncPointers,
            _syncPeerPool,
            _syncConfig,
            _syncReport,
            _historyPruner,
            _metadataDb,
            LimboLogs.Instance);
        _feed.InitializeFeed();

        using ReceiptsSyncBatch? request = await _feed.PrepareRequest();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request, Is.Null);
            Assert.That(_feed.CurrentState, Is.EqualTo(SyncFeedState.Finished));
        }
    }

    [Test]
    public void Contexts_are_correct() =>
        Assert.That(_feed.Contexts, Is.EqualTo(AllocationContexts.Receipts));

    [Test]
    public void Should_be_multifeed() =>
        Assert.That(_feed.IsMultiFeed, Is.True);

    [Test]
    public void Should_start_dormant() =>
        Assert.That(_feed.CurrentState, Is.EqualTo(SyncFeedState.Dormant));

    [Test]
    public void When_activating_should_emit_an_event()
    {
        SyncFeedState state = SyncFeedState.Dormant;
        _feed.StateChanged += (_, e) => state = e.NewState;
        _feed.Activate();
        Assert.That(state, Is.EqualTo(SyncFeedState.Active));
    }

    [Test]
    public void When_no_bodies_downloaded_then_request_will_be_empty()
    {
        _feed.InitializeFeed();
        Assert.That(_feed.PrepareRequest().Result, Is.Null);
    }

    [Test]
    public async Task Returns_same_batch_until_filled()
    {
        LoadScenario(_256BodiesWithOneTxEach);
        using ReceiptsSyncBatch? request = await _feed.PrepareRequest();
        _feed.HandleResponse(request);
        using ReceiptsSyncBatch? request2 = await _feed.PrepareRequest();
        Assert.That(request2?.MinNumber, Is.EqualTo(request?.MinNumber));
    }

    [Test]
    public async Task Can_create_a_final_batch()
    {
        LoadScenario(_64BodiesWithOneTxEachFollowedByEmpty);
        using ReceiptsSyncBatch? request = await _feed.PrepareRequest();
        Assert.That(request, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request!.MinNumber, Is.EqualTo(1024));
            Assert.That(request.Prioritized, Is.EqualTo(true));
        }
    }

    [Test]
    public async Task When_configured_to_skip_receipts_then_finishes_immediately()
    {
        LoadScenario(_256BodiesWithOneTxEach);
        _syncConfig.DownloadReceiptsInFastSync = false;

        using ReceiptsSyncBatch? request = await _feed.PrepareRequest();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request, Is.Null);
            Assert.That(_feed.CurrentState, Is.EqualTo(SyncFeedState.Finished));
            Assert.That(_progressLogger.HasEnded, Is.True);
        }
    }

    [TestCase(1UL, 1024UL, false, null, false)]
    [TestCase(1UL, 1024UL, true, null, false)]
    [TestCase(1UL, 1024UL, false, 0UL, false)]
    public void When_finished_sync_with_old_default_barrier_then_finishes_immediately(
        ulong AncientBarrierInConfig,
        ulong? lowestInsertedReceiptBlockNumber,
        bool JustStarted,
        ulong? previousBarrierInDb,
        bool shouldFinish)
    {
        _syncPointers = Substitute.For<ISyncPointers>();
        _syncConfig.AncientBodiesBarrier = AncientBarrierInConfig;
        _syncConfig.AncientReceiptsBarrier = AncientBarrierInConfig;
        _pivotNumber = AncientBarrierInConfig + 1_000_000;
        _receiptStorage.HasBlock(Arg.Is(_pivotNumber), Arg.Any<Hash256>()).Returns(!JustStarted);
        if (previousBarrierInDb is not null)
            _metadataDb.Set(MetadataDbKeys.ReceiptsBarrierWhenStarted, previousBarrierInDb.Value.ToBigEndianByteArrayWithoutLeadingZeros());
        LoadScenario(_256BodiesWithOneTxEach);
        _syncPointers.LowestInsertedReceiptBlockNumber.Returns(lowestInsertedReceiptBlockNumber);
        Assert.That(_feed.IsFinished, Is.EqualTo(shouldFinish));
    }

    [Test]
    public async Task When_AncientReceiptsBarrier_exceeds_SyncPivot_then_finishes_immediately()
    {
        // Reproduces the Hoodi case: config PivotNumber unset (0), barrier above chain length,
        // real pivot supplied via _blockTree.SyncPivot.
        Scenario scenario = _256BodiesWithOneTxEach;
        _syncConfig = new TestSyncConfig
        {
            FastSync = true,
            PivotNumber = 0,
            AncientBodiesBarrier = 4_367_322,
            AncientReceiptsBarrier = 4_367_322,
            DownloadReceiptsInFastSync = true,
        };
        _blockTree.SyncPivot.Returns((_pivotNumber, scenario.Blocks.Last()!.Hash!));
        _blockStore.GetOwnedRlp(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(_ => null);
        _blockTree.FindCanonicalBlockInfo(Arg.Any<ulong>()).Returns(
            ci =>
            {
                Block? block = scenario.Blocks[(int)ci.Arg<ulong>()];
                return block is null
                    ? null
                    : new BlockInfo(block.Hash!, 0) { BlockNumber = ci.Arg<ulong>() };
            });
        _receiptStorage.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(false);
        _syncPointers = new MemorySyncPointers();

        _feed = new ReceiptsSyncFeed(
            _specProvider,
            _blockTree,
            _blockStore,
            _receiptStorage,
            ReceiptsRootCalculator.Instance,
            _syncPointers,
            _syncPeerPool,
            _syncConfig,
            _syncReport,
            _historyPruner,
            _metadataDb,
            LimboLogs.Instance);

        _feed.InitializeFeed();
        using ReceiptsSyncBatch? _ = await _feed.PrepareRequest();

        Assert.That(_feed.IsFinished, Is.True);
    }

    // Regression for #9002: decreasing AncientReceiptsBarrier after a partial sync must not leave the feed stuck.
    [Test]
    public void When_AncientReceiptsBarrier_decreased_after_partial_sync_feed_is_not_finished()
    {
        // Previous run reached block 768; restart with a lower barrier of 256.
        _syncConfig.AncientBodiesBarrier = 256;
        _syncConfig.AncientReceiptsBarrier = 256;
        _receiptStorage.HasBlock(Arg.Is(_pivotNumber), Arg.Any<Hash256>()).Returns(true);
        _syncPointers.LowestInsertedReceiptBlockNumber = 768;

        _feed = CreateFeed();
        _feed.InitializeFeed();

        // Receipts 256..767 are still missing — feed must stay active.
        Assert.That(_feed.IsFinished, Is.False);
    }

    private void LoadScenario(Scenario scenario) =>
        LoadScenario(scenario, _syncConfig);

    private void LoadScenario(Scenario scenario, ISyncConfig syncConfig, ISpecProvider? specProvider = null)
    {
        _syncConfig = syncConfig;
        _syncConfig.PivotNumber = _pivotNumber;
        _syncConfig.PivotHash = scenario.Blocks.Last()?.Hash?.ToString();
        _blockTree.SyncPivot.Returns((_pivotNumber, scenario.Blocks.Last()?.Hash!));
        _syncPointers = Substitute.For<ISyncPointers>();

        _feed = new ReceiptsSyncFeed(
            specProvider ?? _specProvider,
            _blockTree,
            _blockStore,
            _receiptStorage,
            ReceiptsRootCalculator.Instance,
            _syncPointers,
            _syncPeerPool,
            _syncConfig,
            _syncReport,
            _historyPruner,
            _metadataDb,
            LimboLogs.Instance,
            flushDbInterval: 0);
        _feed.InitializeFeed();

        _blockTree.Genesis.Returns(scenario.Blocks[0]!.Header);
        _blockTree.FindCanonicalBlockInfo(Arg.Any<ulong>()).Returns(
            ci =>
            {
                Block? block = scenario.Blocks[(int)ci.Arg<ulong>()];
                if (block is null)
                    return null;

                BlockInfo blockInfo = new(block.Hash!, 0)
                {
                    BlockNumber = ci.Arg<ulong>(),
                };
                return blockInfo;
            });

        _blockTree.FindBlock(Keccak.Zero, BlockTreeLookupOptions.None)
            .ReturnsForAnyArgs(ci =>
                scenario.BlocksByHash.TryGetValue(ci.Arg<Hash256>(), out Block? value) ? value : null);

        _blockStore.GetOwnedRlp(default, Keccak.Zero)
            .ReturnsForAnyArgs(ci =>
                scenario.BlocksByHash.TryGetValue(ci.Arg<Hash256>(), out Block? value) ? new ArrayMemoryManager(BlockDecoder.Encode(value)) : null);

        _blockTree.FindHeader(Keccak.Zero, BlockTreeLookupOptions.None)
            .ReturnsForAnyArgs(ci =>
                scenario.BlocksByHash.TryGetValue(ci.Arg<Hash256>(), out Block? value) ? value.Header
                    : null);

        _syncPointers.LowestInsertedReceiptBlockNumber.Returns((ulong?)null);
    }

    [Test]
    public async Task Progress_reaches_exactly_the_total_when_finished([Values(1UL, 512UL)] ulong barrier)
    {
        _syncConfig.AncientBodiesBarrier = barrier;
        _syncConfig.AncientReceiptsBarrier = barrier;
        LoadScenario(_1024BodiesWithOneTxEach);
        _syncPointers.LowestInsertedReceiptBlockNumber.Returns(barrier);

        using ReceiptsSyncBatch? _ = await _feed.PrepareRequest();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_feed.CurrentState, Is.EqualTo(SyncFeedState.Finished));
            Assert.That(_progressLogger.TargetValue, Is.EqualTo(_pivotNumber - barrier));
            Assert.That(_progressLogger.CurrentValue, Is.EqualTo(_progressLogger.TargetValue));
        }
    }

    [Test]
    public async Task Can_create_receipts_batches_for_all_bodies_inserted_and_then_generate_null_batches_for_other_peers()
    {
        LoadScenario(_256BodiesWithOneTxEach);

        /* we have only 256 receipts altogether but we start with many peers
           so most of our requests will be empty */

        List<ReceiptsSyncBatch?> batches = [];
        for (int i = 0; i < 100; i++)
        {
            batches.Add(await _feed.PrepareRequest());
        }

        // Expected batches based on actual MaxReceiptFetch
        int expectedBatches = (int)Math.Ceiling(256.0 / GethSyncLimits.MaxReceiptFetch);

        for (int i = 0; i < expectedBatches; i++)
        {
            Assert.That(batches[i], Is.Not.Null);
            Assert.That(batches[i]!.ToString(), Is.Not.Null);
        }

        for (int i = expectedBatches; i < 100; i++)
        {
            Assert.That(batches[i], Is.Null);
        }
    }

    [Test]
    public async Task If_receipts_root_comes_invalid_then_reports_breach_of_protocol()
    {
        LoadScenario(_1024BodiesWithOneTxEach);
        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();
        ArrayPoolList<TxReceipt[]?> response = new(batch!.Infos.Length, batch!.Infos.Length)
        {
            // default receipts that we use when constructing receipt root for tests have stats code 0
            // so by using 1 here we create a different tx root
            [0] = new[] { Build.A.Receipt.WithStatusCode(1).TestObject }
        };

        batch!.Response = response!;

        PeerInfo peerInfo = new(Substitute.For<ISyncPeer>());
        batch.ResponseSourcePeer = peerInfo;

        SyncResponseHandlingResult handlingResult = _feed.HandleResponse(batch);
        Assert.That(handlingResult, Is.EqualTo(SyncResponseHandlingResult.NoProgress));

        _syncPeerPool.Received().ReportBreachOfProtocol(peerInfo, DisconnectReason.InvalidReceiptRoot, Arg.Any<string>());
    }

    [Test]
    public async Task Validates_receipts_root_with_timestamp_activated_eip7668()
    {
        // A number-only lookup misses a timestamp fork, so it would expect 256-byte blooms in the root.
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(static ci => ci.Arg<ForkActivation>().Timestamp is null
            ? Bogota.Instance
            : new OverridableReleaseSpec(Bogota.Instance) { IsEip7668Enabled = true });
        LoadScenario(new Scenario(specProvider, 1024, 1), _syncConfig, specProvider);

        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();
        FillBatchResponses(batch!);
        PeerInfo peerInfo = new(Substitute.For<ISyncPeer>());
        batch!.ResponseSourcePeer = peerInfo;
        int requested = batch.Infos.Length;

        SyncResponseHandlingResult handlingResult = _feed.HandleResponse(batch);

        Assert.That(handlingResult, Is.EqualTo(SyncResponseHandlingResult.OK));
        _syncPeerPool.DidNotReceiveWithAnyArgs().ReportBreachOfProtocol(default!, default, default!);
        _insertBatch.Received(requested).Insert(Arg.Any<Block>(), Arg.Any<TxReceipt[]>());
    }

    private static void FillBatchResponses(ReceiptsSyncBatch batch)
    {
        ArrayPoolList<TxReceipt[]?> response = new(batch.Infos.Length, batch.Infos.Length);
        for (int i = 0; i < response.Count; i++)
        {
            response[i] = new[] { Build.A.Receipt.TestObject };
        }

        batch.Response = response;
    }

    /// <summary>Gives each block of the batch its own receipts, which its header's receipts root matches.</summary>
    private void FillBatchResponsesThatDifferByBlock(ReceiptsSyncBatch batch, Scenario scenario)
    {
        _blockTree.FindHeader(Keccak.Zero, BlockTreeLookupOptions.None).ReturnsForAnyArgs(ci =>
        {
            BlockHeader header = scenario.BlocksByHash[ci.Arg<Hash256>()].Header.Clone();
            header.ReceiptsRoot = ReceiptsRootCalculator.Instance.GetReceiptsRoot(ReceiptsOf(header.Number), _specProvider.GenesisSpec, null);
            return header;
        });

        ArrayPoolList<TxReceipt[]?> response = new(batch.Infos.Length, batch.Infos.Length);
        for (int i = 0; i < response.Count; i++)
        {
            response[i] = ReceiptsOf(batch.Infos[i]!.BlockNumber);
        }

        batch.Response = response;
    }

    private static TxReceipt[] ReceiptsOf(ulong blockNumber) => [Build.A.Receipt.WithGasUsedTotal(blockNumber).TestObject];

    [Test]
    public async Task Stores_receipts_kept_encoded_as_received([Values] bool storeTakesEncoded)
    {
        LoadScenario(_1024BodiesWithOneTxEach);
        List<(ulong BlockNumber, ulong GasUsedTotal)> stored = [];
        _insertBatch.TryInsertNetworkReceipts(default!, default, default).ReturnsForAnyArgs(ci =>
        {
            if (storeTakesEncoded)
            {
                RlpReader receipts = new RlpReader(ci.Arg<ReadOnlyMemory<byte>>().Span).EnterSequence(out _);
                NetworkReceipt.TryRead(ref receipts, withBloom: true, out NetworkReceipt receipt);
                stored.Add((ci.Arg<Block>().Number, receipt.GasUsedTotal));
            }

            return storeTakesEncoded;
        });
        _insertBatch.When(static b => b.Insert(Arg.Any<Block>(), Arg.Any<TxReceipt[]>()))
            .Do(ci => stored.Add((ci.Arg<Block>().Number, ci.Arg<TxReceipt[]>()[0].GasUsedTotal)));

        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();
        FillBatchResponsesThatDifferByBlock(batch!, _1024BodiesWithOneTxEach);
        using (IOwnedReadOnlyList<TxReceipt[]?> decoded = batch!.Response!)
        {
            batch.Response = Encode(decoded)!;
        }

        int requested = batch.Infos.Length;
        // A store that does not take encoded receipts is asked once only.
        int encodedInserts = storeTakesEncoded ? requested : 1;
        _blockStore.ClearReceivedCalls();

        SyncResponseHandlingResult handlingResult = _feed.HandleResponse(batch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handlingResult, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(stored, Is.EqualTo(batch.Infos.Select(static info => (info!.BlockNumber, info.BlockNumber))));
        }

        _insertBatch.ReceivedWithAnyArgs(encodedInserts).TryInsertNetworkReceipts(default!, default, default);
        _blockStore.ReceivedWithAnyArgs(encodedInserts).GetOwnedRlp(default, default!);
    }

    [Test]
    public async Task Decodes_receipts_whose_root_the_calculator_does_not_compute_encoded()
    {
        LoadScenario(_1024BodiesWithOneTxEach);
        // A calculator for receipts in another form, as a plugin registers it.
        IReceiptsRootCalculator calculator = Substitute.For<IReceiptsRootCalculator>();
        calculator.GetReceiptsRoot(Arg.Any<TxReceipt[]>(), Arg.Any<IReceiptSpec>(), Arg.Any<Hash256?>())
            .Returns(ci => ReceiptsRootCalculator.Instance.GetReceiptsRoot(ci.ArgAt<TxReceipt[]>(0), ci.ArgAt<IReceiptSpec>(1), ci.ArgAt<Hash256?>(2)));
        _feed.Dispose();
        _feed = CreateFeed(calculator);
        _feed.InitializeFeed();

        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();
        FillBatchResponses(batch!);
        using (IOwnedReadOnlyList<TxReceipt[]?> decoded = batch!.Response!)
        {
            batch.Response = Encode(decoded)!;
        }

        SyncResponseHandlingResult handlingResult = _feed.HandleResponse(batch);

        Assert.That(handlingResult, Is.EqualTo(SyncResponseHandlingResult.OK));
        _insertBatch.DidNotReceiveWithAnyArgs().TryInsertNetworkReceipts(default!, default, default);
        _insertBatch.Received(batch.Infos.Length).Insert(Arg.Any<Block>(), Arg.Any<TxReceipt[]>());
    }

    [Test]
    public async Task Stores_decoded_receipts_with_the_bloom_of_their_logs_when_the_store_takes_no_encoded_ones()
    {
        LoadScenario(_1024BodiesWithOneTxEach);
        static TxReceipt WithLogs() => Build.A.Receipt.WithStatusCode(StatusCode.Success).WithLogs(Build.A.LogEntry.TestObject).TestObject;
        TxReceipt withBloom = WithLogs();
        withBloom.Bloom = new Bloom(withBloom.Logs);
        Hash256 receiptsRoot = ReceiptsRootCalculator.Instance.GetReceiptsRoot([withBloom], _specProvider.GenesisSpec, null);
        _blockTree.FindHeader(Keccak.Zero, BlockTreeLookupOptions.None).ReturnsForAnyArgs(ci =>
        {
            BlockHeader header = _1024BodiesWithOneTxEach.BlocksByHash[ci.Arg<Hash256>()].Header.Clone();
            header.ReceiptsRoot = receiptsRoot;
            return header;
        });

        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();
        using (ArrayPoolList<TxReceipt[]?> zeroBlooms = new(batch!.Infos.Length, batch.Infos.Length))
        {
            // The peer sends the receipts with an all-zero bloom.
            for (int i = 0; i < zeroBlooms.Count; i++) zeroBlooms[i] = [Build.A.Receipt.WithStatusCode(StatusCode.Success).WithLogs(Build.A.LogEntry.TestObject).WithBloom(Bloom.Empty).TestObject];
            batch.Response = Encode(zeroBlooms)!;
        }

        SyncResponseHandlingResult handlingResult = _feed.HandleResponse(batch);

        Assert.That(handlingResult, Is.EqualTo(SyncResponseHandlingResult.OK));
        _insertBatch.Received(batch.Infos.Length).Insert(Arg.Any<Block>(), Arg.Is<TxReceipt[]>(r => r[0].Bloom == withBloom.Bloom));
    }

    [Test]
    public async Task Reports_a_breach_when_receipts_kept_encoded_do_not_decode()
    {
        LoadScenario(_1024BodiesWithOneTxEach);

        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();
        FillBatchResponses(batch!);
        using (IOwnedReadOnlyList<TxReceipt[]?> decoded = batch!.Response!)
        {
            batch.Response = Encode(decoded, static (ref RlpReader _) => throw new RlpReaderException("malformed"))!;
        }

        // A root the encoded receipts do not give, so the feed decodes them.
        _blockTree.FindHeader(Keccak.Zero, BlockTreeLookupOptions.None).ReturnsForAnyArgs(ci =>
        {
            BlockHeader header = _1024BodiesWithOneTxEach.BlocksByHash[ci.Arg<Hash256>()].Header.Clone();
            header.ReceiptsRoot = TestItem.KeccakA;
            return header;
        });
        batch.ResponseSourcePeer = new PeerInfo(Substitute.For<ISyncPeer>());

        _feed.HandleResponse(batch);

        _syncPeerPool.Received().ReportBreachOfProtocol(Arg.Any<PeerInfo>(), DisconnectReason.InvalidReceiptRoot, Arg.Any<string>());
    }

    private static NetworkBlockReceipts Encode(IOwnedReadOnlyList<TxReceipt[]?> blocks, RefRlpReaderFunc<TxReceipt[]>? decodeBlock = null)
    {
        ReceiptMessageDecoder decoder = new();
        ArrayPoolList<byte> buffer = [with(blocks.Count * 256)];
        Range[] ranges = new Range[blocks.Count];
        for (int i = 0; i < ranges.Length; i++)
        {
            int start = buffer.Count;
            buffer.AddRange(RlpTestHelper.EncodeSequence([.. blocks[i]!.Select(receipt => decoder.Encode(receipt, RlpBehaviors.Eip658Receipts))]));
            ranges[i] = new Range(start, buffer.Count);
        }

        return NetworkBlockReceipts.FromBuffer(buffer, ranges, withBloom: true,
            decodeBlock ?? ((ref RlpReader reader) => reader.DecodeNonNullArray((ref RlpReader item) => decoder.Decode(ref item))!));
    }

    [Test]
    public async Task Prepares_the_same_receipt_batch_after_a_transient_body_read_failure()
    {
        LoadScenario(_1024BodiesWithOneTxEach);
        int reads = 0;
        _blockStore.GetOwnedRlp(Arg.Any<ulong>(), Arg.Any<Hash256>())
            .Returns(call =>
            {
                Hash256 hash = call.Arg<Hash256>();
                if (Interlocked.Increment(ref reads) == 1) throw new InvalidOperationException("Body read failed");

                return _1024BodiesWithOneTxEach.BlocksByHash.TryGetValue(hash, out Block? block)
                    ? new ArrayMemoryManager(BlockDecoder.Encode(block))
                    : null;
            });

        using (ReceiptsSyncBatch? failed = await _feed.PrepareRequest())
        {
            Assert.That(failed, Is.Null);
        }

        using ReceiptsSyncBatch? retry = await _feed.PrepareRequest();
        Assert.That(retry, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retry!.Infos[0]?.BlockHash, Is.EqualTo(_1024BodiesWithOneTxEach.Blocks[^1]!.Hash));
            Assert.That(retry.ExpectedReceiptCounts.ToArray(), Is.All.EqualTo(1));
        }
        _blockTree.DidNotReceiveWithAnyArgs().FindBlock(default!, default, default);
    }

    [Test]
    public async Task Expects_the_receipt_count_of_each_block()
    {
        LoadScenario(_64BodiesWithOneTxEach);
        _blockStore.GetOwnedRlp(Arg.Any<ulong>(), Arg.Any<Hash256>())
            .Returns(static call => new ArrayMemoryManager(BlockDecoder.Encode(
                Build.A.Block.WithTransactions(TxCount(call.Arg<ulong>()), _specProvider).TestObject)));

        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();

        int[] expected = [.. batch!.Infos.Where(static info => info is not null).Select(static info => TxCount(info!.BlockNumber))];
        Assert.That(batch.ExpectedReceiptCounts.ToArray(), Is.EqualTo(expected));

        static int TxCount(ulong blockNumber) => (int)(blockNumber % 5);
    }

    [Test]
    public async Task Reads_the_bodies_of_a_receipt_batch_concurrently()
    {
        int concurrent = Math.Min(Environment.ProcessorCount + 1, ReceiptsSyncFeed.BodyReadConcurrency);
        LoadScenario(_1024BodiesWithOneTxEach);
        using CountdownEvent allReading = new(concurrent);
        int reads = 0, overlapped = 0;
        _blockStore.GetOwnedRlp(Arg.Any<ulong>(), Arg.Any<Hash256>())
            .Returns(call =>
            {
                if (Interlocked.Increment(ref reads) <= concurrent) allReading.Signal();
                if (allReading.Wait(TimeSpan.FromSeconds(10))) Interlocked.Increment(ref overlapped);
                return new ArrayMemoryManager(BlockDecoder.Encode(_1024BodiesWithOneTxEach.BlocksByHash[call.Arg<Hash256>()]));
            });

        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();

        Assert.That(overlapped, Is.EqualTo(batch!.Infos.Length));
    }

    [Test]
    public async Task Stops_reading_bodies_on_cancellation_and_prepares_the_same_batch_again()
    {
        LoadScenario(_1024BodiesWithOneTxEach);
        using CancellationTokenSource cancellation = new();
        int reads = 0;
        _blockStore.GetOwnedRlp(Arg.Any<ulong>(), Arg.Any<Hash256>())
            .Returns(call =>
            {
                Hash256 hash = call.Arg<Hash256>();
                Interlocked.Increment(ref reads);
                cancellation.Cancel();
                return _1024BodiesWithOneTxEach.BlocksByHash.TryGetValue(hash, out Block? block)
                    ? new ArrayMemoryManager(BlockDecoder.Encode(block))
                    : null;
            });

        Assert.That(async () => await _feed.PrepareRequest(cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(reads, Is.LessThanOrEqualTo(ReceiptsSyncFeed.BodyReadConcurrency));

        using ReceiptsSyncBatch? retry = await _feed.PrepareRequest();
        Assert.That(retry, Is.Not.Null);
        Assert.That(retry!.Infos[0]?.BlockHash, Is.EqualTo(_1024BodiesWithOneTxEach.Blocks[^1]!.Hash));
    }

    [Test]
    public async Task Inserts_receipts_when_the_block_number_index_has_no_entry()
    {
        LoadScenario(_1024BodiesWithOneTxEach);

        // Given no block number, the block tree resolves one from the block number index first, so a body whose
        // index entry is missing is only reachable when the number the feed already knows is passed along.
        _blockTree.FindBlock(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>())
            .Returns(ci => ci.ArgAt<ulong?>(2) is null
                ? null
                : _1024BodiesWithOneTxEach.BlocksByHash.GetValueOrDefault(ci.ArgAt<Hash256>(0)));

        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();
        FillBatchResponses(batch!);
        int requested = batch!.Infos.Length;

        SyncResponseHandlingResult handlingResult = _feed.HandleResponse(batch);

        Assert.That(handlingResult, Is.EqualTo(SyncResponseHandlingResult.OK));
        _insertBatch.Received(requested).Insert(Arg.Any<Block>(), Arg.Any<TxReceipt[]>());
    }

    [Test]
    public async Task Keeps_receipts_progress_when_flushing_receipts_fails()
    {
        LoadScenario(_1024BodiesWithOneTxEach);
        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();
        FillBatchResponses(batch!);
        ulong? pointerBefore = _syncPointers.LowestInsertedReceiptBlockNumber;
        _feed.HandleResponse(batch!);
        _receiptStorage.When(static storage => storage.Flush()).Throw(new IOException("Flush failed"));

        Assert.That(() => _feed.PrepareRequest(), Throws.InstanceOf<IOException>());
        Assert.That(_syncPointers.LowestInsertedReceiptBlockNumber, Is.EqualTo(pointerBefore));
    }

    [Test]
    public async Task Moves_the_receipts_pointer_only_after_the_insert_batch_is_stored()
    {
        LoadScenario(_1024BodiesWithOneTxEach);
        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();
        FillBatchResponses(batch!);
        ulong? pointerBefore = _syncPointers.LowestInsertedReceiptBlockNumber;
        ulong? pointerDuringWrite = null;
        _insertBatch.When(static b => b.Dispose()).Do(_ =>
        {
            using ReceiptsSyncBatch? concurrent = _feed.PrepareRequest().GetAwaiter().GetResult();
            pointerDuringWrite = _syncPointers.LowestInsertedReceiptBlockNumber;
        });

        SyncResponseHandlingResult handlingResult = _feed.HandleResponse(batch!);
        using ReceiptsSyncBatch? next = await _feed.PrepareRequest();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handlingResult, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(pointerDuringWrite, Is.EqualTo(pointerBefore));
            Assert.That(_syncPointers.LowestInsertedReceiptBlockNumber, Is.LessThan(pointerBefore!.Value));
            _insertBatch.Received(1).Dispose();
        }
    }

    [Test]
    public async Task If_header_is_missing_locally_then_does_not_report_breach_of_protocol_or_drop_the_rest_of_the_batch()
    {
        LoadScenario(_1024BodiesWithOneTxEach);

        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();
        FillBatchResponses(batch!);
        Hash256 missingHeaderHash = batch!.Infos[0]!.BlockHash;
        _blockTree.FindHeader(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>())
            .Returns(ci => ci.ArgAt<Hash256>(0) == missingHeaderHash
                ? null
                : _1024BodiesWithOneTxEach.BlocksByHash.GetValueOrDefault(ci.ArgAt<Hash256>(0))?.Header);

        PeerInfo peerInfo = new(Substitute.For<ISyncPeer>());
        batch.ResponseSourcePeer = peerInfo;

        SyncResponseHandlingResult handlingResult = _feed.HandleResponse(batch);

        Assert.That(handlingResult, Is.EqualTo(SyncResponseHandlingResult.OK));
        _syncPeerPool.DidNotReceiveWithAnyArgs().ReportBreachOfProtocol(default!, default, default!);
        _insertBatch.Received(batch.Infos.Length - 1).Insert(Arg.Any<Block>(), Arg.Any<TxReceipt[]>());
    }

    [Test]
    public async Task Can_sync_final_batch()
    {
        LoadScenario(_64BodiesWithOneTxEach);
        using ReceiptsSyncBatch? batch = await _feed.PrepareRequest();

        FillBatchResponses(batch!);
        _feed.HandleResponse(batch);
        _syncPointers.LowestInsertedReceiptBlockNumber.Returns(1UL);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_feed.PrepareRequest().Result, Is.EqualTo(null));

            Assert.That(_feed.CurrentState, Is.EqualTo(SyncFeedState.Finished));
        }
    }

    [Test]
    public void Is_fast_block_receipts_finished_returns_false_when_receipts_not_downloaded()
    {
        _blockTree = Substitute.For<IBlockTree>();
        _syncConfig = new TestSyncConfig()
        {
            FastSync = true,
            DownloadBodiesInFastSync = true,
            DownloadReceiptsInFastSync = true,
            PivotNumber = 1,
        };

        _blockTree.LowestInsertedHeader.Returns(Build.A.BlockHeader.WithNumber(1).WithStateRoot(TestItem.KeccakA).TestObject);

        _syncPointers = Substitute.For<ISyncPointers>();
        _syncPointers.LowestInsertedReceiptBlockNumber.Returns(2UL);

        ReceiptsSyncFeed feed = CreateFeed();
        Assert.That(feed.IsFinished, Is.False);
    }

    [Test]
    public void Is_fast_block_bodies_finished_returns_true_when_bodies_not_downloaded_and_we_do_not_want_to_download_bodies()
    {
        _blockTree = Substitute.For<IBlockTree>();
        _syncConfig = new TestSyncConfig()
        {
            FastSync = true,
            DownloadBodiesInFastSync = false,
            DownloadReceiptsInFastSync = true,
            PivotNumber = 1,
        };

        _blockTree.LowestInsertedHeader.Returns(Build.A.BlockHeader.WithNumber(1).WithStateRoot(TestItem.KeccakA).TestObject);
        _syncPointers = Substitute.For<ISyncPointers>();
        _syncPointers.LowestInsertedReceiptBlockNumber.Returns(1UL);

        ReceiptsSyncFeed feed = CreateFeed();
        feed.InitializeFeed();
        Assert.That(feed.IsFinished, Is.True);
    }

    [TestCase(true, true, true, TestName = "NormalizeZeroBlooms recomputes when logs present and bloom empty")]
    [TestCase(false, true, false, TestName = "NormalizeZeroBlooms leaves legitimately empty receipts alone")]
    [TestCase(true, false, false, TestName = "NormalizeZeroBlooms does not overwrite a non-empty bloom")]
    public void NormalizeZeroBlooms(bool hasLogs, bool startBloomEmpty, bool expectRecompute)
    {
        LogEntry[] logs = hasLogs
            ? [Build.A.LogEntry.WithAddress(TestItem.AddressA).TestObject]
            : [];
        TxReceipt receipt = Build.A.Receipt.WithLogs(logs).TestObject;
        Bloom initialBloom = startBloomEmpty
            ? Bloom.Empty
            : new Bloom([Build.A.LogEntry.WithAddress(TestItem.AddressB).TestObject]);
        receipt.Bloom = initialBloom;
        Bloom expectedBloom = expectRecompute ? new Bloom(receipt.Logs) : initialBloom;

        ReceiptsSyncFeed.NormalizeZeroBlooms([receipt]);

        Assert.That(receipt.Bloom, Is.EqualTo(expectedBloom));
    }
    [Test, CancelAfter(30000)]
    public async Task Local_request_limit_refusal_retries_without_peer_fault([Values] bool timeout, CancellationToken token)
    {
        LoadScenario(_1024BodiesWithOneTxEach);
        using IContainer node = SyncPeerPoolTests.CreateNode();
        SyncPeerPool pool = node.Resolve<SyncPeerPool>();
        using ReceiptsSyncBatch request = (await _feed.PrepareRequest(token))!;
        BlockHeader header = _1024BodiesWithOneTxEach.Blocks[(int)request.Infos[0]!.BlockNumber]!.Header;
        node.Resolve<IBlockTree>().Insert(header, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        ISyncPeer remote = Substitute.For<ISyncPeer>();
        remote.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));
        remote.HeadHash = header.Hash!;
        remote.HeadNumber = header.Number;
        remote.IsInitialized.Returns(true);
        remote.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IOwnedReadOnlyList<TxReceipt[]?>>(timeout ? new TimeoutException()
                : new ConcurrencyLimitReachedException("Outstanding local request limit")));
        pool.Start();
        pool.AddPeer(remote);
        PeerInfo peer = pool.GetPeer(remote.Node)!;
        await SyncDispatcherTests.DispatchOnce(request, new ReceiptsSyncDispatcher(LimboLogs.Instance), pool,
            AllocationContexts.Receipts, token, _feed);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.HasWeakness(AllocationContexts.Receipts), Is.EqualTo(timeout));
            Assert.That(peer.HasNoProgress(AllocationContexts.Receipts), Is.False);
            Assert.That(peer.HasTimeoutEvidence, Is.EqualTo(timeout));
            Assert.That(peer.HistoryFloor(AllocationContexts.Receipts), Is.Zero);
        }
        using ReceiptsSyncBatch retry = (await _feed.PrepareRequest(token))!;
        Hash256 firstHash = retry.Infos[0]!.BlockHash;
        remote.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IOwnedReadOnlyList<TxReceipt[]?>>(new ArrayPoolList<TxReceipt[]?>([[Build.A.Receipt.TestObject]])));
        await SyncDispatcherTests.DispatchOnce(retry, new ReceiptsSyncDispatcher(LimboLogs.Instance), pool,
            AllocationContexts.Receipts, token, _feed);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.HasWeakness(AllocationContexts.Receipts), Is.False);
            Assert.That(peer.HasNoProgress(AllocationContexts.Receipts), Is.False);
            Assert.That(peer.HistoryFloor(AllocationContexts.Receipts), Is.Zero);
        }
        _insertBatch.Received(1).Insert(Arg.Is<Block>(block => block.Hash == firstHash), Arg.Any<TxReceipt[]>());
        await remote.Received(2).GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>());
    }

    [Test, CancelAfter(30000)]
    public async Task Outstanding_receipts_timeouts_form_one_cohort_through_the_real_feed(CancellationToken token)
    {
        LoadScenario(_1024BodiesWithOneTxEach);
        ISyncPeer remote = Substitute.For<ISyncPeer>();
        PeerInfo peer = new(remote);
        using ReceiptsSyncBatch first = (await _feed.PrepareRequest(token))!;
        await SyncPeerPoolTests.AssertTimeoutCohort<IOwnedReadOnlyList<TxReceipt[]?>, ReceiptsSyncBatch>(peer,
            replies => remote.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
                .Returns(_ => replies()),
            () => new ReceiptsSyncBatch(first.Infos.ToArray()) { ExpectedReceiptCounts = first.ExpectedReceiptCounts },
            new ReceiptsSyncDispatcher(LimboLogs.Instance), AllocationContexts.Receipts, token, _feed);
        Assert.That(peer.HistoryFloor(AllocationContexts.Receipts), Is.Zero, "transport silence is not a history availability claim");
    }

    [Test]
    public async Task Unknown_history_empties_are_bounded_and_useful_receipts_restore_availability([Values] bool usefulBetweenEmpties)
    {
        LoadScenario(_1024BodiesWithOneTxEach);
        ISyncPeer remote = Substitute.For<ISyncPeer>();
        remote.ProtocolVersion.Returns((byte)68);
        ManualTimeProvider clock = new();
        PeerInfo peer = new(remote, null, clock);
        ulong lastUsefulNumber = 0;

        await SyncPeerPoolTests.AssertBoundedEmptyHistory(async useful =>
        {
            ReceiptsSyncBatch request = (await _feed.PrepareRequest())!;
            Assert.That(request, Is.Not.Null);
            if (useful) lastUsefulNumber = request.Infos[0]!.BlockNumber;
            request.MarkSent(peer);
            request.ResponseSourcePeer = peer;
            request.Response = useful ? (ArrayPoolList<TxReceipt[]?>)[with(1), [Build.A.Receipt.TestObject]]
                : ArrayPoolList<TxReceipt[]?>.Empty();
            return _feed.HandleResponse(request, peer);
        }, usefulBetweenEmpties);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.HistoryFloor(AllocationContexts.Receipts), Is.EqualTo(usefulBetweenEmpties ? lastUsefulNumber : 0UL));
            Assert.That(peer.HistoryFloor(AllocationContexts.Bodies), Is.Zero);
        }
        if (usefulBetweenEmpties)
        {
            SyncPeerPoolTests.AssertInferredHistoryAllocation(peer, AllocationContexts.Receipts, _blockTree, lastUsefulNumber);
            using ReceiptsSyncBatch lower = (await _feed.PrepareRequest())!;
            ulong lowerNumber = lower.Infos[0]!.BlockNumber;
            Assert.That(lowerNumber, Is.LessThan(lastUsefulNumber));
            lower.MarkSent(peer);
            lower.ResponseSourcePeer = peer;
            lower.Response = new ArrayPoolList<TxReceipt[]?>([[Build.A.Receipt.TestObject]]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_feed.HandleResponse(lower, peer), Is.EqualTo(SyncResponseHandlingResult.OK));
                Assert.That(peer.HistoryFloor(AllocationContexts.Receipts), Is.EqualTo(lowerNumber), "validated lower backfill must reopen availability");
            }
        }
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.That(peer.HistoryFloor(AllocationContexts.Receipts), Is.Zero, "inferred availability must permit a bounded reprobe");
        _syncPeerPool.DidNotReceiveWithAnyArgs().ReportBreachOfProtocol(default!, default, default!);
    }

    [Test]
    public async Task Request_size_estimate_admits_a_peer_without_genesis_history()
    {
        IPeerAllocationStrategy? estimate = null;
        _syncPeerPool.EstimateRequestLimit(Arg.Any<Nethermind.Stats.RequestType>(), Arg.Do<IPeerAllocationStrategy>(strategy => estimate = strategy),
            Arg.Any<AllocationContexts>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<int?>(null));
        LoadScenario(_1024BodiesWithOneTxEach);
        using ReceiptsSyncBatch request = (await _feed.PrepareRequest())!;
        PeerInfo servesBatch = CreateHistoryPeer(1);
        PeerInfo prunedAboveBatch = CreateHistoryPeer(request.MinNumber!.Value + 1);
        Nethermind.Stats.INodeStatsManager stats = Substitute.For<Nethermind.Stats.INodeStatsManager>();
        IPeerAllocationStrategy batchStrategy = new FastBlocksPeerAllocationStrategyFactory().Create(request);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(estimate?.Allocate(null, [servesBatch], stats, _blockTree), Is.SameAs(servesBatch),
                "an eth/69 earliest block above genesis must not exclude the peer from sizing the next request");
            Assert.That(batchStrategy.Allocate(null, [servesBatch], stats, _blockTree), Is.SameAs(servesBatch));
            Assert.That(batchStrategy.Allocate(null, [prunedAboveBatch], stats, _blockTree), Is.Null,
                "the request itself still goes only to a peer whose advertised history covers it");
        }

        PeerInfo CreateHistoryPeer(ulong earliest) => ReceiptsSyncFeedTests.CreateHistoryPeer(earliest, _pivotNumber);
    }

    [Test]
    public async Task Request_size_estimate_skips_a_peer_pruned_above_the_backfill_frontier()
    {
        IPeerAllocationStrategy? estimate = null;
        _syncPeerPool.EstimateRequestLimit(Arg.Any<Nethermind.Stats.RequestType>(), Arg.Do<IPeerAllocationStrategy>(strategy => estimate = strategy),
            Arg.Any<AllocationContexts>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<int?>(null));
        LoadScenario(_1024BodiesWithOneTxEach);
        // Still out, so the next request starts below it while the frontier stays at or above it.
        using ReceiptsSyncBatch outstanding = (await _feed.PrepareRequest())!;
        PeerInfo archive = CreateHistoryPeer(0, _pivotNumber + 64);
        PeerInfo prunedAboveFrontier = CreateHistoryPeer(_pivotNumber + 1, _pivotNumber + 64);
        PeerInfo servesFrontier = CreateHistoryPeer(outstanding.MinNumber!.Value, _pivotNumber + 64);
        PeerInfo headBelowFrontier = CreateHistoryPeer(0, outstanding.MinNumber!.Value - 1);
        // No peer has a speed sample, so the first admitted candidate is taken to measure it.
        Nethermind.Stats.INodeStatsManager stats = Substitute.For<Nethermind.Stats.INodeStatsManager>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(estimate?.Allocate(null, [prunedAboveFrontier, archive], stats, _blockTree), Is.SameAs(archive),
                "a peer that cannot serve any pending block must not size the request with its own limit");
            Assert.That(estimate?.Allocate(null, [prunedAboveFrontier], stats, _blockTree), Is.Null);
            Assert.That(estimate?.Allocate(prunedAboveFrontier, [], stats, _blockTree), Is.Null);
            Assert.That(estimate?.Allocate(null, [servesFrontier], stats, _blockTree), Is.SameAs(servesFrontier));
            Assert.That(estimate?.Allocate(null, [headBelowFrontier], stats, _blockTree), Is.SameAs(headBelowFrontier),
                "the next request starts below the frontier, so a head below the frontier must not cost the estimate");
        }
    }

    [Test]
    public async Task Request_size_estimate_follows_the_backfill_frontier()
    {
        IPeerAllocationStrategy? estimate = null;
        _syncPeerPool.EstimateRequestLimit(Arg.Any<Nethermind.Stats.RequestType>(), Arg.Do<IPeerAllocationStrategy>(strategy => estimate = strategy),
            Arg.Any<AllocationContexts>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<int?>(null));
        LoadScenario(_1024BodiesWithOneTxEach);
        using ReceiptsSyncBatch first = (await _feed.PrepareRequest())!;
        ulong firstNumber = first.MinNumber!.Value;
        PeerInfo servesFirstOnly = CreateHistoryPeer(firstNumber, _pivotNumber + 64);
        Nethermind.Stats.INodeStatsManager stats = Substitute.For<Nethermind.Stats.INodeStatsManager>();
        Assert.That(estimate?.Allocate(null, [servesFirstOnly], stats, _blockTree), Is.SameAs(servesFirstOnly));

        FillBatchResponses(first);
        SyncResponseHandlingResult handlingResult = _feed.HandleResponse(first);
        using ReceiptsSyncBatch second = (await _feed.PrepareRequest())!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handlingResult, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(second.MinNumber, Is.LessThan(firstNumber));
            Assert.That(estimate?.Allocate(null, [servesFirstOnly], stats, _blockTree), Is.Null,
                "blocks already inserted no longer make a peer eligible to size the next request");
        }
    }

    private static PeerInfo CreateHistoryPeer(ulong earliest, ulong head)
    {
        ISyncPeer remote = Substitute.For<ISyncPeer>();
        remote.IsInitialized.Returns(true);
        remote.HeadNumber = head;
        remote.EarliestBlockNumber.Returns(earliest);
        return new PeerInfo(remote);
    }

    [Test]
    public async Task Syncs_eth69_encoded_batch_into_persistent_storage_and_stops_at_first_breach(
        [Values(-1, 0, 5)] int invalidBlockIndex,
        [Values] bool decorateStorage,
        [Values] bool compactStorage)
    {
        using MemColumnsDb<ReceiptsColumns> receiptsDb = new();
        EthereumEcdsa ecdsa = new(_specProvider.ChainId);
        PersistentReceiptStorage persistentStorage = new(
            receiptsDb,
            TestTieredBlockDataStore.DatabaseOnly(receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)),
            _specProvider,
            new ReceiptsRecovery(ecdsa, _specProvider),
            _blockTree,
            _blockStore,
            new ReceiptConfig(),
            new ReceiptArrayStorageDecoder(compactEncoding: compactStorage));
        _receiptStorage = decorateStorage ? new DelegatingReceiptStorage(persistentStorage) : persistentStorage;

        Scenario scenario = new(_specProvider, nonEmptyBlocks: 16, txPerBlock: 0);
        Block parent = Build.A.Block.WithNumber((long)ScenarioPivotNumber - 16).TestObject;
        Dictionary<ulong, TxReceipt> expectedByBlockNumber = [with(16)];
        for (int b = (int)ScenarioPivotNumber - 15; b <= (int)ScenarioPivotNumber; b++)
        {
            LogEntry[] logs = (b & 1) == 0
                ? []
                : [Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA, TestItem.KeccakB).WithData([1, 2, 3, 4]).TestObject];
            TxReceipt validReceipt = Build.A.Receipt.WithStatusCode(StatusCode.Success).WithGasUsedTotal(21_000 + (ulong)b).WithLogs(logs).TestObject;
            validReceipt.Bloom = new Bloom(logs);
            expectedByBlockNumber[(ulong)b] = validReceipt;
            Hash256 receiptsRoot = ReceiptsRootCalculator.Instance.GetReceiptsRoot([validReceipt], _specProvider.GenesisSpec, null);

            Transaction signedTx = Build.A.Transaction.WithNonce((ulong)b).SignedAndResolved(ecdsa, TestItem.PrivateKeyA).TestObject;
            Block updated = Build.A.Block
                .WithParent(parent)
                .WithTransactions(signedTx)
                .WithReceiptsRoot(receiptsRoot)
                .TestObject;
            scenario.Blocks[b] = updated;
            scenario.BlocksByHash[updated.Hash!] = updated;
            parent = updated;
        }

        LoadScenario(scenario);
        _blockTree.FindBlockHash(Arg.Any<ulong>())
            .Returns(ci => scenario.Blocks[(int)ci.Arg<ulong>()]?.Hash);

        using ReceiptsSyncBatch batch = (await _feed.PrepareRequest())!;
        int count = batch.Infos.Count(static info => info is not null);
        ReceiptMessageDecoder69 decoder69 = new();
        ArrayPoolList<byte> buffer = [with(count * 128)];
        Range[] ranges = new Range[count];

        for (int i = 0; i < count; i++)
        {
            ulong blockNumber = batch.Infos[i]!.BlockNumber;
            TxReceipt validReceipt = expectedByBlockNumber[blockNumber];
            TxReceipt wireReceipt = i == invalidBlockIndex
                ? Build.A.Receipt.WithStatusCode(StatusCode.Failure).WithGasUsedTotal(999_999).WithLogs(validReceipt.Logs!).TestObject
                : validReceipt;
            int start = buffer.Count;
            buffer.AddRange(RlpTestHelper.EncodeSequence([decoder69.Encode(wireReceipt, RlpBehaviors.Eip658Receipts)]));
            ranges[i] = new Range(start, buffer.Count);
        }

        int decodeCalls = 0;
        batch.Response = (IOwnedReadOnlyList<TxReceipt[]?>)(object)NetworkBlockReceipts.FromBuffer(
            buffer,
            ranges,
            withBloom: false,
            (ref RlpReader reader) =>
            {
                Interlocked.Increment(ref decodeCalls);
                return reader.DecodeNonNullArray((ref RlpReader item) => decoder69.Decode(ref item, RlpBehaviors.Eip658Receipts))!;
            });
        PeerInfo peerInfo = new(Substitute.For<ISyncPeer>());
        batch.ResponseSourcePeer = peerInfo;

        SyncResponseHandlingResult result = _feed.HandleResponse(batch);

        int expectedStoredPrefix = invalidBlockIndex < 0 ? count : invalidBlockIndex;
        SyncResponseHandlingResult expectedResult = expectedStoredPrefix == 0 ? SyncResponseHandlingResult.NoProgress : SyncResponseHandlingResult.OK;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(expectedResult));
            if (compactStorage)
            {
                Assert.That(decodeCalls, Is.EqualTo(invalidBlockIndex < 0 ? 0 : 1), "encoded path must decode only the invalid block");
            }
            else
            {
                Assert.That(
                    decodeCalls,
                    invalidBlockIndex < 0 ? Is.EqualTo(count) : Is.InRange(invalidBlockIndex + 1, count),
                    "non-compact storage must fall back to decoded preparation");
            }
            for (int i = 0; i < expectedStoredPrefix; i++)
            {
                Block block = scenario.BlocksByHash[batch.Infos[i]!.BlockHash];
                TxReceipt expected = expectedByBlockNumber[block.Number];
                Assert.That(persistentStorage.HasBlock(block.Number, block.Hash!), Is.True, $"block index {i} should be stored");
                Assert.That(persistentStorage.FindBlockHash(block.Transactions[0].Hash!), Is.EqualTo(block.Hash), $"tx index at {i}");
                TxReceipt[] stored = persistentStorage.Get(block);
                Assert.That(stored, Has.Length.EqualTo(1));
                Assert.That(stored[0].GasUsedTotal, Is.EqualTo(expected.GasUsedTotal));
                Assert.That(stored[0].Logs!.Length, Is.EqualTo(expected.Logs!.Length));
            }

            for (int i = expectedStoredPrefix; i < count; i++)
            {
                BlockInfo info = batch.Infos[i]!;
                Assert.That(persistentStorage.HasBlock(info.BlockNumber, info.BlockHash), Is.False, $"block index {i} after breach must not be stored");
            }
        }

        if (invalidBlockIndex < 0)
        {
            _syncPeerPool.DidNotReceiveWithAnyArgs().ReportBreachOfProtocol(default!, default, default!);
        }
        else
        {
            _syncPeerPool.Received(1).ReportBreachOfProtocol(peerInfo, DisconnectReason.InvalidReceiptRoot, Arg.Any<string>());
            using ReceiptsSyncBatch retry = (await _feed.PrepareRequest())!;
            Assert.That(retry.Infos[0]!.BlockNumber, Is.EqualTo(batch.Infos[invalidBlockIndex]!.BlockNumber));
        }
    }

    private sealed class DelegatingReceiptStorage(IReceiptStorage inner) : IReceiptStorage
    {
        public event EventHandler<BlockReplacementEventArgs>? NewCanonicalReceipts
        {
            add => inner.NewCanonicalReceipts += value;
            remove => inner.NewCanonicalReceipts -= value;
        }

        public event EventHandler<ReceiptsEventArgs>? ReceiptsInserted
        {
            add => inner.ReceiptsInserted += value;
            remove => inner.ReceiptsInserted -= value;
        }

        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true) => inner.Get(block, recover, recoverSender);
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => inner.Get(blockHash, recover);
        public Hash256? FindBlockHash(Hash256 txHash) => inner.FindBlockHash(txHash);
        public bool CanGetReceiptsByHash(ulong blockNumber) => inner.CanGetReceiptsByHash(blockNumber);
        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator) =>
            inner.TryGetReceiptsIterator(blockNumber, blockHash, out iterator);
        public void Insert(Block block, TxReceipt[]? txReceipts, bool ensureCanonical, WriteFlags writeFlags = WriteFlags.None, ulong? lastBlockNumber = null) =>
            inner.Insert(block, txReceipts, ensureCanonical, writeFlags, lastBlockNumber);
        public void Insert(Block block, TxReceipt[]? txReceipts, IReleaseSpec spec, bool ensureCanonical, WriteFlags writeFlags = WriteFlags.None, ulong? lastBlockNumber = null) =>
            inner.Insert(block, txReceipts, spec, ensureCanonical, writeFlags, lastBlockNumber);
        public IReceiptsInsertBatch StartInsertBatch() => inner.StartInsertBatch();
        public bool TryInsertNetworkReceipts(Block block, ReadOnlyMemory<byte> blockReceipts, bool withBloom, bool ensureCanonical) =>
            inner.TryInsertNetworkReceipts(block, blockReceipts, withBloom, ensureCanonical);
        public bool HasBlock(ulong blockNumber, Hash256 hash) => inner.HasBlock(blockNumber, hash);
        public void RemoveReceipts(Block block) => inner.RemoveReceipts(block);
        public void Flush() => inner.Flush();
    }
}
