// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.History;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Stats;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using Nethermind.Synchronization.Reporting;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Core.Test;

namespace Nethermind.Synchronization.Test;

public class ReceiptSyncFeedTests
{
    private IBlockTree _syncingFromBlockTree;
    private IBlockTree _syncingToBlockTree;
    private BlockStore _syncingToBlockStore;
    private ReceiptsSyncFeed _feed;
    private ISyncConfig _syncConfig;
    private Block _pivotBlock;
    private PersistentReceiptStorage _syncingFromReceiptStore;
    private IReceiptStorage _receiptStorage;
    private ISyncPeerPool _syncPeerPool;
    private IHistoryPruner _historyPruner;

    [SetUp]
    public void Setup()
    {
        _syncingFromReceiptStore = TestPersistentReceiptStorage.Create();
        _syncingFromBlockTree = Build.A.BlockTree()
            .WithTransactions(_syncingFromReceiptStore)
            .OfChainLength(100)
            .TestObject;

        _receiptStorage = Substitute.For<IReceiptStorage>();
        _syncingToBlockStore = TestTieredBlockDataStore.BlockStoreOver(new MemDb());
        _syncingToBlockTree = Build.A.BlockTree()
            .WithBlockStore(_syncingToBlockStore)
            .TestObject;

        for (ulong i = 1; i < 100; i++)
        {
            Block block = _syncingFromBlockTree.FindBlock(i, BlockTreeLookupOptions.None)!;
            _syncingToBlockTree.Insert(block.Header, _syncingFromBlockTree.GetTotalDifficulty(block.Header));
            _syncingToBlockTree.Insert(block);
        }

        _pivotBlock = _syncingFromBlockTree.FindBlock(99, BlockTreeLookupOptions.None)!;

        _syncConfig = new TestSyncConfig()
        {
            FastSync = true,
            PivotHash = _pivotBlock.Hash!.ToString(),
            PivotNumber = _pivotBlock.Number,
            AncientBodiesBarrier = 0,
            DownloadBodiesInFastSync = true,
        };
        _syncingToBlockTree.SyncPivot = (_pivotBlock.Number, _pivotBlock.Hash);

        _syncPeerPool = Substitute.For<ISyncPeerPool>();
        _historyPruner = Substitute.For<IHistoryPruner>();
        _feed = new ReceiptsSyncFeed(
            MainnetSpecProvider.Instance,
            _syncingToBlockTree,
            _syncingToBlockStore,
            _receiptStorage,
            ReceiptsRootCalculator.Instance,
            new MemorySyncPointers(),
            _syncPeerPool,
            _syncConfig,
            new NullSyncReport(),
            _historyPruner,
            new MemDb(),
            LimboLogs.Instance
        );
    }

    [TearDown]
    public void TearDown() => _syncPeerPool.DisposeAsync();

    [Test]
    public async Task ShouldRecoverOnInsertFailure()
    {
        _feed.InitializeFeed();

        using ReceiptsSyncBatch req = (await _feed.PrepareRequest())!;
        req.Response = req.Infos.Take(8).Select(info => _syncingFromReceiptStore.Get(_syncingFromBlockTree.FindBlock(info!.BlockHash, BlockTreeLookupOptions.None)!)).ToPooledList(8)!;

        IReceiptsInsertBatch insertBatch = Substitute.For<IReceiptsInsertBatch>();
        _receiptStorage.StartInsertBatch().Returns(insertBatch);
        insertBatch
            .When((it) => it.Insert(Arg.Any<Block>(), Arg.Any<TxReceipt[]?>()))
            .Do((callInfo) =>
            {
                Block block = (Block)callInfo[0];
                if (block.Number == 95) throw new Exception("test exception");
            });

        Func<SyncResponseHandlingResult> act = () => _feed.HandleResponse(req);
        Assert.That(act, Throws.TypeOf<Exception>());
        using ReceiptsSyncBatch req2 = (await _feed.PrepareRequest())!;
        Assert.That(req2.Infos[0]!.BlockNumber, Is.EqualTo(95));
        insertBatch.Received(1).Dispose();
    }

    [Test]
    public async Task ShouldKeepInsertFailureWhenStoringFails()
    {
        _feed.InitializeFeed();

        using ReceiptsSyncBatch req = (await _feed.PrepareRequest())!;
        req.Response = req.Infos.Take(8).Select(info => _syncingFromReceiptStore.Get(_syncingFromBlockTree.FindBlock(info!.BlockHash, BlockTreeLookupOptions.None)!)).ToPooledList(8)!;

        IReceiptsInsertBatch insertBatch = Substitute.For<IReceiptsInsertBatch>();
        _receiptStorage.StartInsertBatch().Returns(insertBatch);
        insertBatch
            .When((it) => it.Insert(Arg.Any<Block>(), Arg.Any<TxReceipt[]?>()))
            .Do((callInfo) =>
            {
                Block block = (Block)callInfo[0];
                if (block.Number == 95) throw new InvalidOperationException("insert failed");
            });
        insertBatch.When(static (it) => it.Dispose()).Do(static (_) => throw new IOException("store failed"));

        Func<SyncResponseHandlingResult> act = () => _feed.HandleResponse(req);
        Assert.That(act, Throws.InvalidOperationException.With.Message.EqualTo("insert failed"));
        using ReceiptsSyncBatch req2 = (await _feed.PrepareRequest())!;
        Assert.That(req2.Infos[0]!.BlockNumber, Is.EqualTo(_pivotBlock.Number));
    }

    [Test]
    public async Task ShouldRequestAgainWhenStoringFails()
    {
        _feed.InitializeFeed();

        using ReceiptsSyncBatch req = (await _feed.PrepareRequest())!;
        req.Response = req.Infos.Take(8).Select(info => _syncingFromReceiptStore.Get(_syncingFromBlockTree.FindBlock(info!.BlockHash, BlockTreeLookupOptions.None)!)).ToPooledList(8)!;

        IReceiptsInsertBatch insertBatch = Substitute.For<IReceiptsInsertBatch>();
        _receiptStorage.StartInsertBatch().Returns(insertBatch);
        insertBatch.When(static (it) => it.Dispose()).Do(static (_) => throw new IOException("store failed"));

        Func<SyncResponseHandlingResult> act = () => _feed.HandleResponse(req);
        Assert.That(act, Throws.TypeOf<IOException>());
        using ReceiptsSyncBatch req2 = (await _feed.PrepareRequest())!;
        Assert.That(req2.Infos[0]!.BlockNumber, Is.EqualTo(_pivotBlock.Number));
    }

    [Test]
    public async Task ShouldNotRedownloadExistingReceipts()
    {
        _feed.InitializeFeed();
        _receiptStorage.HasBlock(Arg.Is(_pivotBlock.Number - 2), Arg.Any<Hash256>()).Returns(true);
        _receiptStorage.HasBlock(Arg.Is(_pivotBlock.Number - 4), Arg.Any<Hash256>()).Returns(true);

        using ReceiptsSyncBatch req = (await _feed.PrepareRequest())!;

        Assert.That(req.Infos
            .Where(static (bi) => bi is not null)
            .Select(static (bi) => bi!.BlockNumber)
            .Take(4), Is.EqualTo([
                _pivotBlock.Number,
                _pivotBlock.Number - 1,
                // Skipped
                _pivotBlock.Number - 3,
                // Skipped
                _pivotBlock.Number - 5]));
    }

    [Test]
    public async Task Dispatch_passes_the_transaction_counts_of_stored_bodies()
    {
        _feed.InitializeFeed();
        _syncPeerPool.EstimateRequestLimit(RequestType.Receipts, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Receipts, default)
            .Returns(Task.FromResult<int?>(3));
        using ReceiptsSyncBatch request = (await _feed.PrepareRequest())!;
        ISyncPeer peer = Substitute.For<ISyncPeer>();
        int[] expected = request.Infos.OfType<BlockInfo>()
            .Select(info => _syncingFromBlockTree.FindBlock(info.BlockHash, BlockTreeLookupOptions.None)!.Transactions.Length)
            .ToArray();

        await new ReceiptsSyncDispatcher(LimboLogs.Instance).Dispatch(new PeerInfo(peer), request, default);

        await peer.Received(1).GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(),
            Arg.Is<ReadOnlyMemory<int>>(counts => counts.ToArray().SequenceEqual(expected)), default);
    }

    [Test]
    public async Task ShouldLimitBatchSizeToPeerEstimate()
    {
        _feed.InitializeFeed();
        _syncPeerPool.EstimateRequestLimit(RequestType.Receipts, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Receipts, default)
            .Returns(Task.FromResult<int?>(5));
        ReceiptsSyncBatch req = (await _feed.PrepareRequest())!;
        Assert.That(req.Infos.Length, Is.EqualTo(5));
    }
}
