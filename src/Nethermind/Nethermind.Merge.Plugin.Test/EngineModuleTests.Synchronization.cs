// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Events;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Facade.Eth;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.Synchronization;
using Nethermind.Synchronization;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;
using No = Nethermind.Synchronization.No;

namespace Nethermind.Merge.Plugin.Test;

public partial class EngineModuleTests
{
    [Test]
    public async Task Canonical_head_stays_known_when_it_advances_during_level_recalculation([Values] bool advanceHead)
    {
        ILogManager manager = Substitute.For<ILogManager>();
        manager.GetLogger(Arg.Any<string>()).Returns(LimboLogs.Instance.GetLogger("PointerControl"));
        InterfaceLogger underlying = Substitute.For<InterfaceLogger>();
        underlying.IsInfo.Returns(true);
        ILogger blockTreeLogger = new(underlying);
        manager.GetClassLogger<Nethermind.Blockchain.BlockTree>().Returns(blockTreeLogger);
        using MergeTestBlockchain chain = await CreateBlockchain(configurer: builder => builder.AddSingleton<ILogManager>(manager));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        await ProduceBranchV1(rpc, chain, 2, CreateParentBlockRequestOnHead(chain.BlockTree), true);
        ExecutionPayload next = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), Address.Zero);
        TaskCompletionSource searchCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim allowPublication = new(false);
        int hookFired = 0;
        underlying.When(logger => logger.Info(Arg.Is<string>(message => message.StartsWith("Numbers resolved,", StringComparison.Ordinal))))
            .Do(_ =>
            {
                if (Interlocked.CompareExchange(ref hookFired, 1, 0) != 0) return;
                searchCompleted.SetResult();
                Assert.That(allowPublication.Wait(TimeSpan.FromSeconds(10)), Is.True, "the test must release progress publication");
            });
        Task recalculate = Task.Run(chain.BlockTree.RecalculateTreeLevels);
        try
        {
            await searchCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (advanceHead)
            {
                PayloadStatusV1 payload = (await rpc.engine_newPayloadV1(next)).Data;
                Assert.That(payload.Status, Is.EqualTo(PayloadStatus.Valid));
                ForkchoiceUpdatedV1Result forkchoice = (await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(next.BlockHash, Keccak.Zero, Keccak.Zero))).Data;
                Assert.That(forkchoice.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            }
        }
        finally
        {
            allowPublication.Set();
            await recalculate;
        }
        BlockHeader head = chain.BlockTree.Head!.Header;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hookFired, Is.EqualTo(1), "LoadBestKnown must reach the search-publication boundary");
            Assert.That(head.Number, Is.EqualTo(advanceHead ? 3 : 2));
            Assert.That(chain.BlockTree.IsKnownBlock(head.Number, head.Hash!), Is.True, "a current canonical head remains a usable producer parent after concurrent recalculation");
        }
        ForkchoiceUpdatedV1Result build = (await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(head.Hash!, Keccak.Zero, Keccak.Zero), new Nethermind.Consensus.Producers.PayloadAttributes
        {
            Timestamp = head.Timestamp + 12,
            PrevRandao = TestItem.KeccakB,
            SuggestedFeeRecipient = Address.Zero
        })).Data;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(build.PayloadId, Is.Not.Null);
        }
    }

    [Test]
    public async Task forkChoiceUpdatedV1_unknown_block_initiates_syncing()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithHash(TestItem.KeccakA)
            .WithNonce(0)
            .WithDifficulty(0)
            .TestObject;
        Block block = Build.A.Block
            .WithNumber(2)
            .WithParent(parent)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;
        await rpc.engine_newPayloadV1(ExecutionPayload.Create(block));
        // sync has not started yet
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconSync!.IsBeaconSyncHeadersFinished(), Is.True);
            Assert.That(chain.BeaconSync.IsBeaconSyncFinished(block.Header), Is.True);
            Assert.That(chain.BeaconSync.ShouldBeInBeaconHeaders(), Is.False);
            Assert.That(chain.BeaconPivot!.BeaconPivotExists(), Is.False);
        }
        BlockTreePointers pointers = new()
        {
            BestKnownNumber = 0,
            BestSuggestedHeader = chain.BlockTree.Genesis!,
            BestSuggestedBody = chain.BlockTree.FindBlock(0)!,
            BestKnownBeaconBlock = 0,
            LowestInsertedBeaconHeader = null
        };
        AssertBlockTreePointers(chain.BlockTree, pointers);

        ForkchoiceStateV1 forkchoiceStateV1 = new(block.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));

            Assert.That(chain.BeaconSync!.ShouldBeInBeaconHeaders(), Is.True);
            Assert.That(chain.BeaconSync.IsBeaconSyncHeadersFinished(), Is.False);
            Assert.That(chain.BeaconSync.IsBeaconSyncFinished(chain.BlockTree.FindBlock(block.Hash!)?.Header), Is.False);
        }
        AssertBeaconPivotValues(chain.BeaconPivot, block.Header);

        pointers.LowestInsertedBeaconHeader = block.Header;
        pointers.BestKnownBeaconBlock = block.Number;
        AssertBlockTreePointers(chain.BlockTree, pointers);
        AssertExecutionStatusNotChanged(chain.BlockFinder, block.Hash!, startingHead, startingHead);
    }

    [Test]
    public async Task forkChoiceUpdatedV1_unknown_block_without_newPayload_initiates_syncing()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithHash(TestItem.KeccakA)
            .WithNonce(0)
            .WithDifficulty(0)
            .TestObject;
        Block block = Build.A.Block
            .WithNumber(2)
            .WithParent(parent)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;
        // sync has not started yet
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconSync!.ShouldBeInBeaconHeaders(), Is.False);
            Assert.That(chain.BeaconPivot!.BeaconPivotExists(), Is.False);
        }

        ISyncPeer peerWithoutHeader = Substitute.For<ISyncPeer>();
        peerWithoutHeader
            .GetHeadBlockHeader(Arg.Any<Hash256>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<BlockHeader?>(null));

        ISyncPeer peerWithHeader = Substitute.For<ISyncPeer>();
        peerWithHeader
            .GetHeadBlockHeader(Arg.Any<Hash256>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<BlockHeader?>(block.Header));

        chain.SyncPeerPool
            .InitializedPeers
            .Returns(
            [
                new PeerInfo(peerWithoutHeader),
                new PeerInfo(peerWithHeader),
            ]);

        ForkchoiceStateV1 forkchoiceStateV1 = new(block.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));

        await peerWithoutHeader.Received(1).GetHeadBlockHeader(block.Hash!, Arg.Any<CancellationToken>());
        await peerWithHeader.Received(1).GetHeadBlockHeader(block.Hash!, Arg.Any<CancellationToken>());
        Assert.That(chain.BeaconSync.ShouldBeInBeaconHeaders(), Is.True);
    }

    [Test]
    public async Task forkChoiceUpdatedV1_unknown_block_without_newPayload_and_peer_timeout__it_does_not_initiate_syncing()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithHash(TestItem.KeccakA)
            .WithNonce(0)
            .WithDifficulty(0)
            .TestObject;
        Block block = Build.A.Block
            .WithNumber(2)
            .WithParent(parent)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;
        // sync has not started yet
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconSync!.ShouldBeInBeaconHeaders(), Is.False);
            Assert.That(chain.BeaconPivot!.BeaconPivotExists(), Is.False);
        }

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer
            .GetHeadBlockHeader(Arg.Any<Hash256>(), Arg.Any<CancellationToken>())
            .Throws(new TimeoutException());

        chain.SyncPeerPool
            .InitializedPeers
            .Returns([new PeerInfo(syncPeer)]);

        ForkchoiceStateV1 forkchoiceStateV1 = new(block.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));

            Assert.That(chain.BeaconSync.ShouldBeInBeaconHeaders(), Is.False);
        }
    }

    [Test]
    public async Task forkChoiceUpdatedV1_unknown_block_with_unresolvable_header_records_forkchoice_state_for_pivot_update()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block block = Build.A.Block
            .WithNumber(2)
            .WithParent(Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).WithNonce(0).WithDifficulty(0).TestObject)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;

        // No peer can resolve the head header — e.g. right after a restart, before any peers connect
        ISyncPeer peerWithoutHeader = Substitute.For<ISyncPeer>();
        peerWithoutHeader
            .GetHeadBlockHeader(Arg.Any<Hash256>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<BlockHeader?>(null));
        chain.SyncPeerPool.InitializedPeers.Returns([new PeerInfo(peerWithoutHeader)]);

        ForkchoiceStateV1 forkchoiceStateV1 = new(block.Hash!, TestItem.KeccakC, TestItem.KeccakC);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);

        IBlockCacheService blockCacheService = chain.Container.Resolve<IBlockCacheService>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
            Assert.That(chain.BeaconSync!.ShouldBeInBeaconHeaders(), Is.False);
            Assert.That(blockCacheService.FinalizedHash, Is.EqualTo(TestItem.KeccakC));
            Assert.That(blockCacheService.HeadBlockHash, Is.EqualTo(block.Hash));
            // The cache is in-memory only; a node killed here must find the hash again after restart,
            // so it must also reach the block tree's persisted forkchoice slots.
            Assert.That(chain.BlockTree.FinalizedHash, Is.EqualTo(TestItem.KeccakC));
        }
    }

    [Test]
    public async Task forkChoiceUpdatedV1_unknown_block_parent_while_syncing_initiates_new_sync()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithHash(TestItem.KeccakA)
            .WithNonce(0)
            .WithDifficulty(0)
            .TestObject;
        Block block = Build.A.Block
            .WithNumber(2)
            .WithParent(parent)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;

        Block nextUnconnectedBlock = Build.A.Block
            .WithNumber(3)
            .WithParent(block)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;

        nextUnconnectedBlock = Build.A.Block
            .WithNumber(4)
            .WithParent(nextUnconnectedBlock)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;

        await rpc.engine_newPayloadV1(ExecutionPayload.Create(block));
        // sync has not started yet
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconSync!.IsBeaconSyncHeadersFinished(), Is.True);
            Assert.That(chain.BeaconSync.IsBeaconSyncFinished(block.Header), Is.True);
            Assert.That(chain.BeaconSync.ShouldBeInBeaconHeaders(), Is.False);
            Assert.That(chain.BeaconPivot!.BeaconPivotExists(), Is.False);
        }
        BlockTreePointers pointers = new()
        {
            BestKnownNumber = 0,
            BestSuggestedHeader = chain.BlockTree.Genesis!,
            BestSuggestedBody = chain.BlockTree.FindBlock(0)!,
            BestKnownBeaconBlock = 0,
            LowestInsertedBeaconHeader = null
        };
        AssertBlockTreePointers(chain.BlockTree, pointers);

        ForkchoiceStateV1 forkchoiceStateV1 = new(block.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));

            Assert.That(chain.BeaconSync!.ShouldBeInBeaconHeaders(), Is.True);
            Assert.That(chain.BeaconSync.IsBeaconSyncHeadersFinished(), Is.False);
            Assert.That(chain.BeaconSync.IsBeaconSyncFinished(chain.BlockTree.FindBlock(block.Hash!)?.Header), Is.False);
        }
        AssertBeaconPivotValues(chain.BeaconPivot, block.Header);

        pointers.LowestInsertedBeaconHeader = block.Header;
        pointers.BestKnownBeaconBlock = block.Number;

        AssertBlockTreePointers(chain.BlockTree, pointers);

        await rpc.engine_newPayloadV1(ExecutionPayload.Create(nextUnconnectedBlock));
        forkchoiceStateV1 = new(nextUnconnectedBlock.Hash!, startingHead, startingHead);
        forkchoiceUpdatedResult = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));

            Assert.That(chain.BeaconSync.ShouldBeInBeaconHeaders(), Is.True);
            Assert.That(chain.BeaconSync.IsBeaconSyncHeadersFinished(), Is.False);
            Assert.That(chain.BeaconSync.IsBeaconSyncFinished(chain.BlockTree.FindBlock(nextUnconnectedBlock.Hash!)?.Header), Is.False);
        }
        AssertBeaconPivotValues(chain.BeaconPivot, nextUnconnectedBlock.Header);

        pointers.LowestInsertedBeaconHeader = nextUnconnectedBlock.Header;
        pointers.BestKnownBeaconBlock = nextUnconnectedBlock.Number;

        AssertBlockTreePointers(chain.BlockTree, pointers);

        AssertExecutionStatusNotChanged(chain.BlockFinder, block.Hash!, startingHead, startingHead);
    }

    [Test]
    public async Task Eth_syncing_reports_beacon_target_until_beacon_pivot_is_removed()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        EthSyncingInfo ethSyncingInfo = new(chain.BlockTree, Substitute.For<ISyncPointers>(), new SyncConfig(),
            new StaticSelector(SyncMode.All), Substitute.For<ISyncProgressResolver>(), chain.BeaconSync!, LimboLogs.Instance);
        // Leave genesis, which reports syncing on its own
        IReadOnlyList<ExecutionPayload> branch = await ProduceBranchV1(rpc, chain, 1, CreateParentBlockRequestOnHead(chain.BlockTree), true);
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ulong targetNumber = chain.BlockTree.Head!.Number + EthSyncingInfo.MaxDistanceForSynced + 1;
        BlockHeader unknownParent = Build.A.BlockHeader.WithNumber(targetNumber - 1).TestObject;
        Block target = Build.A.Block
            .WithNumber(targetNumber)
            .WithParent(unknownParent)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;

        await rpc.engine_newPayloadV1(ExecutionPayload.Create(target));
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(target.Hash!, startingHead, startingHead));
        SyncingResult syncing = ethSyncingInfo.GetFullInfo();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(syncing.IsSyncing, Is.True);
            Assert.That(syncing.HighestBlock, Is.EqualTo(targetNumber));
        }

        await ProduceBranchV1(rpc, chain, 1, branch[^1], true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconPivot!.BeaconPivotExists(), Is.False);
            Assert.That(ethSyncingInfo.GetFullInfo().IsSyncing, Is.False);
        }
    }

    [Test]
    public async Task should_return_invalid_lvh_null_on_invalid_blocks_during_the_sync()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithHash(TestItem.KeccakA)
            .WithNonce(0)
            .WithDifficulty(0)
            .TestObject;
        Block block = Build.A.Block
            .WithNumber(2)
            .WithParent(parent)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;
        ExecutionPayload startingNewPayload = ExecutionPayload.Create(block);
        await rpc.engine_newPayloadV1(startingNewPayload);

        ForkchoiceStateV1 forkchoiceStateV1 = new(block.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));

        ExecutionPayload[] requests = await CreateBlockRequestBranch(chain, startingNewPayload, TestItem.AddressD, 1);
        foreach (ExecutionPayload r in requests)
        {
            ResultWrapper<PayloadStatusV1> payloadStatus = await rpc.engine_newPayloadV1(r);
            Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        }

        ExecutionPayload[] invalidRequests = await CreateBlockRequestBranch(chain, requests[0], TestItem.AddressD, 1);
        foreach (ExecutionPayload r in invalidRequests)
        {
            Block? newBlock = r.TryGetBlock().Data;
            newBlock!.Header.GasLimit = long.MaxValue; // incorrect gas limit
            newBlock.Header.Hash = newBlock.CalculateHash();
            ResultWrapper<PayloadStatusV1> payloadStatus = await rpc.engine_newPayloadV1(ExecutionPayload.Create(newBlock));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Invalid).ToUpper()));
                Assert.That(payloadStatus.Data.LatestValidHash, Is.Null);
            }
        }
    }

    [Test]
    public async Task newPayloadV1_can_insert_blocks_from_cache_when_syncing()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;

        ExecutionPayload parentBlockRequest = ExecutionPayload.Create(Build.A.Block.WithNumber(2).TestObject);
        ExecutionPayload[] requests = await CreateBlockRequestBranch(chain, parentBlockRequest, Address.Zero, 7);
        ResultWrapper<PayloadStatusV1> payloadStatus;
        foreach (ExecutionPayload r in requests)
        {
            payloadStatus = await rpc.engine_newPayloadV1(r);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
                Assert.That(chain.BeaconSync!.IsBeaconSyncHeadersFinished(), Is.True);
                Assert.That(chain.BeaconSync.ShouldBeInBeaconHeaders(), Is.False);
                Assert.That(chain.BeaconPivot!.BeaconPivotExists(), Is.False);
            }
        }

        int pivotNum = 3;
        Block? pivotBlock = requests[pivotNum].TryGetBlock().Data;
        // initiate sync
        ForkchoiceStateV1 forkchoiceStateV1 = new(pivotBlock!.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        // trigger insertion of blocks in cache into block tree
        payloadStatus = await rpc.engine_newPayloadV1(requests[^1]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
            // check it is syncing
            Assert.That(chain.BeaconSync!.ShouldBeInBeaconHeaders(), Is.True);
            Assert.That(chain.BeaconSync.IsBeaconSyncHeadersFinished(), Is.False);
            Assert.That(chain.BeaconSync.IsBeaconSyncFinished(pivotBlock.Header), Is.False);
        }
        AssertBeaconPivotValues(chain.BeaconPivot!, pivotBlock.Header);
        // check correct blocks are inserted
        for (int i = pivotNum; i < requests.Length; i++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.BlockTree.FindBlock(requests[i].BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Not.Null);
                Assert.That(chain.BlockTree.FindHeader(requests[i].BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Not.Null);
            }
        }

        AssertExecutionStatusNotChanged(chain.BlockFinder, pivotBlock.Hash!, startingHead, startingHead);
    }

    [Test]
    public async Task Payload_refused_by_the_block_tree_is_inserted_when_sent_again([Values] bool parentOnlyInCache)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        BlockTree blockTree = (BlockTree)chain.BlockTree;
        Hash256 startingHead = blockTree.HeadHash!;
        ExecutionPayload[] requests = await CreateBlockRequestBranch(chain, ExecutionPayload.Create(Build.A.Block.WithNumber(2).TestObject), Address.Zero, parentOnlyInCache ? 3 : 2);
        ExecutionPayload pivot = requests[0];
        ExecutionPayload refused = requests[^1];

        foreach (ExecutionPayload request in requests[..^1]) await rpc.engine_newPayloadV1(request);
        await rpc.engine_forkchoiceUpdatedV1(new(pivot.BlockHash, startingHead, startingHead));

        blockTree.BlockAcceptingNewBlocks();
        ResultWrapper<PayloadStatusV1> whileRefused = await rpc.engine_newPayloadV1(refused);
        blockTree.ReleaseAcceptingNewBlocks();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(whileRefused.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(chain.BeaconPivot!.ProcessDestination?.Hash, Is.EqualTo(pivot.BlockHash), "destination while refused");
        }

        await rpc.engine_newPayloadV1(refused);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconPivot!.ProcessDestination?.Hash, Is.EqualTo(refused.BlockHash), "destination once inserted");
            foreach (ExecutionPayload request in requests[1..])
            {
                Assert.That(blockTree.FindBlock(request.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Not.Null, $"body {request.BlockNumber}");
                Assert.That(blockTree.FindHeader(request.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Not.Null, $"header {request.BlockNumber}");
            }
        }
    }

    [Test]
    public async Task first_new_payload_set_beacon_main_chain([Values(null, 1000UL)] ulong? finalTotalDifficulty)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(mergeConfig: new MergeConfig { TerminalTotalDifficulty = finalTotalDifficulty?.ToString(), FinalTotalDifficulty = finalTotalDifficulty?.ToString() });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithHash(TestItem.KeccakA)
            .WithNonce(0)
            .WithDifficulty(0)
            .TestObject;
        Block block = Build.A.Block
            .WithNumber(2)
            .WithParent(parent)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;
        ExecutionPayload startingNewPayload = ExecutionPayload.Create(block);
        await rpc.engine_newPayloadV1(startingNewPayload);
        ForkchoiceStateV1 forkchoiceStateV1 = new(block.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        ExecutionPayload[] requests = await CreateBlockRequestBranch(chain, startingNewPayload, Address.Zero, 4);
        foreach (ExecutionPayload r in requests)
        {
            ResultWrapper<PayloadStatusV1> payloadStatus = await rpc.engine_newPayloadV1(r);
            AssertSyncingLevel(payloadStatus, chain.BlockTree.FindLevel(r.BlockNumber),
                BlockMetadata.BeaconBody | BlockMetadata.BeaconHeader | BlockMetadata.BeaconMainChain);
            Assert.That(chain.BlockTree.GetInfo(r.BlockNumber, r.BlockHash).Info!.TotalDifficulty, Is.EqualTo((UInt256)(finalTotalDifficulty ?? 0)));
        }

        AssertBeaconPivotValues(chain.BeaconPivot!, block.Header);
    }

    [Test]
    public async Task repeated_new_payloads_do_not_change_metadata()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithHash(TestItem.KeccakA)
            .WithNonce(0)
            .WithDifficulty(0)
            .TestObject;
        Block block = Build.A.Block
            .WithNumber(2)
            .WithParent(parent)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;
        ExecutionPayload startingNewPayload = ExecutionPayload.Create(block);
        await rpc.engine_newPayloadV1(startingNewPayload);
        ForkchoiceStateV1 forkchoiceStateV1 = new(block.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        ExecutionPayload[] requests = await CreateBlockRequestBranch(chain, startingNewPayload, Address.Zero, 4);
        foreach (ExecutionPayload r in requests)
        {
            ResultWrapper<PayloadStatusV1> payloadStatus = await rpc.engine_newPayloadV1(r);
            AssertSyncingLevel(payloadStatus, chain.BlockTree.FindLevel(r.BlockNumber),
                BlockMetadata.BeaconBody | BlockMetadata.BeaconHeader | BlockMetadata.BeaconMainChain);
        }

        foreach (ExecutionPayload r in requests)
        {
            ResultWrapper<PayloadStatusV1> payloadStatus = await rpc.engine_newPayloadV1(r);
            AssertSyncingLevel(payloadStatus, chain.BlockTree.FindLevel(r.BlockNumber),
                BlockMetadata.BeaconBody | BlockMetadata.BeaconHeader | BlockMetadata.BeaconMainChain);
        }
    }

    [Test]
    public async Task Can_set_beacon_pivot_in_new_payload_if_null([Values] bool refusedFirst)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 lastHash = (await ProduceBranchV1(rpc, chain, 20, CreateParentBlockRequestOnHead(chain.BlockTree), true)).LastOrDefault()?.BlockHash ?? Keccak.Zero;
        Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(lastHash));
        Block? last = RunForAllBlocksInBranch(chain.BlockTree, chain.BlockTree.HeadHash, static b => b.IsGenesis, true);
        Assert.That(last, Is.Not.Null);
        Assert.That(last!.IsGenesis, Is.True);

        Block newBlock = Build.A.Block.WithNumber(chain.BlockTree.Head!.Number + 1)
            .WithParent(chain.BlockTree.Head!)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithPostMergeFlag(true)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f")).TestObject;
        newBlock.CalculateHash();
        await chain.BlockTree.SuggestBlockAsync(newBlock, BlockTreeSuggestOptions.None);

        Block newBlock2 = Build.A.Block.WithNumber(chain.BlockTree.BestSuggestedBody!.Number + 1)
            .WithParent(chain.BlockTree.BestSuggestedBody!)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithPostMergeFlag(true)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f")).TestObject;
        newBlock2.CalculateHash();

        if (refusedFirst)
        {
            BlockTree blockTree = (BlockTree)chain.BlockTree;
            blockTree.BlockAcceptingNewBlocks();
            await rpc.engine_newPayloadV1(ExecutionPayload.Create(newBlock2));
            blockTree.ReleaseAcceptingNewBlocks();
        }

        Assert.That(chain.BeaconPivot!.BeaconPivotExists(), Is.False);
        ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV1(ExecutionPayload.Create(newBlock2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(chain.BeaconPivot.BeaconPivotExists(), Is.True);
        }
    }


    [Test]
    public async Task BeaconMainChain_is_correctly_set_when_block_was_not_processed()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 lastHash = (await ProduceBranchV1(rpc, chain, 20, CreateParentBlockRequestOnHead(chain.BlockTree), true)).LastOrDefault()?.BlockHash ?? Keccak.Zero;
        Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(lastHash));
        Block? last = RunForAllBlocksInBranch(chain.BlockTree, chain.BlockTree.HeadHash, static b => b.IsGenesis, true);
        Assert.That(last, Is.Not.Null);
        Assert.That(last!.IsGenesis, Is.True);

        Block newBlock = Build.A.Block.WithNumber(chain.BlockTree.Head!.Number + 1)
            .WithParent(chain.BlockTree.Head!)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithPostMergeFlag(true)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f")).TestObject;
        newBlock.CalculateHash();
        await chain.BlockTree.SuggestBlockAsync(newBlock, BlockTreeSuggestOptions.None);

        Block newBlock2 = Build.A.Block.WithNumber(chain.BlockTree.BestSuggestedBody!.Number + 1)
            .WithParent(chain.BlockTree.BestSuggestedBody!)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithPostMergeFlag(true)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f")).TestObject;
        newBlock2.CalculateHash();

        await rpc.engine_newPayloadV1(ExecutionPayload.Create(newBlock2));

        await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(newBlock2.Hash!, newBlock2.Hash!, newBlock2.Hash!), null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.FindLevel(10)!.BlockInfos[0].Metadata, Is.EqualTo(BlockMetadata.None));
            Assert.That(chain.BlockTree.FindLevel(newBlock2.Number)!.BlockInfos[0].Metadata, Is.EqualTo(BlockMetadata.BeaconMainChain | BlockMetadata.BeaconHeader | BlockMetadata.BeaconBody));
        }
    }


    [Test]
    public async Task Repeated_block_do_not_change_metadata()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 lastHash = (await ProduceBranchV1(rpc, chain, 20, CreateParentBlockRequestOnHead(chain.BlockTree), true)).LastOrDefault()?.BlockHash ?? Keccak.Zero;
        Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(lastHash));
        Block? last = RunForAllBlocksInBranch(chain.BlockTree, chain.BlockTree.HeadHash, static b => b.IsGenesis, true);
        Assert.That(last, Is.Not.Null);
        Assert.That(last!.IsGenesis, Is.True);

        Block newBlock = Build.A.Block.WithNumber(chain.BlockTree.Head!.Number + 1)
            .WithParent(chain.BlockTree.Head!)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithPostMergeFlag(true)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f")).TestObject;
        newBlock.CalculateHash();
        await chain.BlockTree.SuggestBlockAsync(newBlock!, BlockTreeSuggestOptions.FillBeaconBlock);


        Block newBlock2 = Build.A.Block.WithNumber(newBlock.Number + 1)
            .WithParent(newBlock)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithPostMergeFlag(true)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f")).TestObject;
        newBlock2.CalculateHash();
        await chain.BlockTree.SuggestBlockAsync(newBlock2!, BlockTreeSuggestOptions.FillBeaconBlock);

        await rpc.engine_newPayloadV1(ExecutionPayload.Create(newBlock2));
        BlockInfo? blockInfo = chain.BlockTree.FindLevel(newBlock2.Number!)?.BlockInfos[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockInfo!.TotalDifficulty, Is.Not.EqualTo(UInt256.Zero));
            Assert.That(blockInfo?.Metadata, Is.EqualTo(BlockMetadata.None));
        }
    }

    [Test]
    public async Task second_new_payload_should_not_set_beacon_main_chain()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithHash(TestItem.KeccakA)
            .WithNonce(0)
            .WithDifficulty(0)
            .TestObject;
        Block block = Build.A.Block
            .WithNumber(2)
            .WithParent(parent)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;
        ExecutionPayload startingNewPayload = ExecutionPayload.Create(block);
        await rpc.engine_newPayloadV1(startingNewPayload);
        ForkchoiceStateV1 forkchoiceStateV1 = new(block.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        ExecutionPayload[] requests = await CreateBlockRequestBranch(chain, startingNewPayload, Address.Zero, 4);
        foreach (ExecutionPayload r in requests)
        {
            ResultWrapper<PayloadStatusV1> payloadStatus = await rpc.engine_newPayloadV1(r);
            AssertSyncingLevel(payloadStatus, chain.BlockTree.FindLevel(r.BlockNumber),
                BlockMetadata.BeaconBody | BlockMetadata.BeaconHeader | BlockMetadata.BeaconMainChain);
        }

        ExecutionPayload[] secondNewPayloads = await CreateBlockRequestBranch(chain, startingNewPayload, TestItem.AddressD, 4);
        foreach (ExecutionPayload r in secondNewPayloads)
        {
            ResultWrapper<PayloadStatusV1> payloadStatus = await rpc.engine_newPayloadV1(r);
            AssertSyncingLevel(payloadStatus, chain.BlockTree.FindLevel(r.BlockNumber),
                BlockMetadata.BeaconBody | BlockMetadata.BeaconHeader | BlockMetadata.BeaconMainChain,
                BlockMetadata.BeaconBody | BlockMetadata.BeaconHeader);
        }
    }

    [TestCase(4, 4)]
    [TestCase(4, 6)] // reorged to higher chain
    [TestCase(5, 3)] // reorged to lower chain
    [TestCase(7, 6, 4)]
    [TestCase(2, 3)]
    [TestCase(3, 2)]
    [TestCase(4, 4, 1)]
    [TestCase(4, 3, 0)]
    [TestCase(3, 3, 0)]
    [TestCase(3, 4, 0)]
    public async Task should_reorg_during_the_sync(int initialChainPayloadsCount, int reorgedChainPayloadCount, int? reorgToIndex = null)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithHash(TestItem.KeccakA)
            .WithNonce(0)
            .WithDifficulty(0)
            .TestObject;
        Block block = Build.A.Block
            .WithNumber(2)
            .WithParent(parent)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithAuthor(Address.Zero)
            .WithPostMergeFlag(true)
            .TestObject;
        ExecutionPayload startingNewPayload = ExecutionPayload.Create(block);
        await rpc.engine_newPayloadV1(startingNewPayload);
        ForkchoiceStateV1 forkchoiceStateV1 = new(block.Hash!, startingHead, startingHead);
        await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        ExecutionPayload[] initialBranchPayloads = await CreateBlockRequestBranch(chain, startingNewPayload, Address.Zero, initialChainPayloadsCount);
        foreach (ExecutionPayload r in initialBranchPayloads)
        {
            await rpc.engine_newPayloadV1(r);
        }

        ExecutionPayload[] newBranchPayloads = await CreateBlockRequestBranch(chain, startingNewPayload, TestItem.AddressD, reorgedChainPayloadCount);
        foreach (ExecutionPayload r in newBranchPayloads)
        {
            await rpc.engine_newPayloadV1(r);
        }

        Hash256 lastHash = newBranchPayloads[reorgToIndex ?? ^1].BlockHash!;
        ForkchoiceStateV1 forkchoiceStateV1Reorg = new(lastHash, lastHash, lastHash);
        await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1Reorg);

        IEnumerable<ExecutionPayload> mainChainRequests = newBranchPayloads.Take(reorgToIndex + 1 ?? newBranchPayloads.Length);
        ExecutionPayload[] requestsToIterate = newBranchPayloads.Length >= initialBranchPayloads.Length ? newBranchPayloads : initialBranchPayloads;
        foreach (ExecutionPayload r in requestsToIterate)
        {
            ChainLevelInfo? lvl = chain.BlockTree.FindLevel(r.BlockNumber);
            foreach (BlockInfo blockInfo in lvl!.BlockInfos)
            {
                if (mainChainRequests!.Any(x => x.BlockHash == blockInfo.BlockHash))
                    Assert.That(blockInfo.Metadata, Is.EqualTo(BlockMetadata.BeaconBody | BlockMetadata.BeaconHeader | BlockMetadata.BeaconMainChain), $"BlockNumber {r.BlockNumber}");
                else
                    Assert.That(blockInfo.Metadata, Is.EqualTo(BlockMetadata.BeaconBody | BlockMetadata.BeaconHeader), $"BlockNumber {r.BlockNumber}");
            }
        }
    }

    [Test]
    public async Task Returns_to_the_old_head_after_a_shorter_branch_took_the_beacon_main_chain([Values] bool byHeaderSync)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader parent = Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).WithNonce(0).WithDifficulty(0).TestObject;
        Block block = Build.A.Block.WithNumber(2).WithParent(parent).WithNonce(0).WithDifficulty(0).WithAuthor(Address.Zero).WithPostMergeFlag(true).TestObject;
        ExecutionPayload pivot = ExecutionPayload.Create(block);
        await rpc.engine_newPayloadV1(pivot);
        ExecutionPayload[] shortBranch = await CreateBlockRequestBranch(chain, pivot, TestItem.AddressD, 3);
        if (!byHeaderSync)
        {
            // Without a pivot these wait in the cache, and the last payload of the branch inserts them all.
            foreach (ExecutionPayload payload in shortBranch[..2]) await rpc.engine_newPayloadV1(payload);
        }

        await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(block.Hash!, startingHead, startingHead));

        ExecutionPayload[] longBranch = await CreateBlockRequestBranch(chain, pivot, Address.Zero, 4);
        foreach (ExecutionPayload payload in longBranch) await rpc.engine_newPayloadV1(payload);

        await rpc.engine_newPayloadV1(shortBranch[2]);
        if (byHeaderSync)
        {
            await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(shortBranch[2].BlockHash, startingHead, startingHead));
            for (int i = 1; i >= 0; i--)
            {
                InsertBeaconHeader(chain, shortBranch[i]);
            }
        }

        Assert.That(FollowedBranch(shortBranch), Is.EqualTo(shortBranch.Select(static p => p.BlockHash)), "short branch");
        await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(longBranch[^1].BlockHash, startingHead, startingHead));
        Assert.That(FollowedBranch(longBranch), Is.EqualTo(longBranch.Select(static p => p.BlockHash)), "long branch");

        Hash256[] FollowedBranch(ExecutionPayload[] branch) =>
            [.. branch.Select(p => chain.BlockTree.FindLevel(p.BlockNumber)!.BeaconMainChainBlock!.BlockHash)];
    }

    [Test]
    public async Task Forward_sync_follows_the_head_when_late_headers_of_another_branch_take_the_beacon_main_chain([Values(null, true, false)] bool? followedDownloaded)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ExecutionPayload start = ExecutionPayload.Create(chain.BlockTree.Head!);
        ExecutionPayload[] followed = await CreateBlockRequestBranch(chain, start, Address.Zero, 5);
        ExecutionPayload[] other = await CreateBlockRequestBranch(chain, start, TestItem.AddressD, 3);

        await SyncHeadersTo(followed, 1);
        foreach (ExecutionPayload payload in followed[2..]) await rpc.engine_newPayloadV1(payload);

        if (followedDownloaded == true) await Download(followed[0]);

        await rpc.engine_newPayloadV1(other[^1]);
        await SetHead(other[^1]);
        await SetHead(followed[^1]);
        InsertHeadersBelow(other, 2);
        if (followedDownloaded == false) await Download(other[0]);

        // Forward sync starts from the last downloaded block of the followed branch.
        IEnumerable<Hash256> expected = followed.Select(static p => p.BlockHash).Prepend(startingHead);
        BlockHeader[]? headers = new ChainLevelHelper(chain.BlockTree, chain.BeaconPivot!, new SyncConfig(), chain.LogManager).GetNextHeaders(10);
        Assert.That(headers?.Select(static h => h.Hash), Is.EqualTo(followedDownloaded == true ? expected.Skip(1) : expected));

        async Task Download(ExecutionPayload payload)
        {
            AddBlockResult result = await chain.BlockTree.SuggestBlockAsync(payload.TryGetBlock().Data!, BlockTreeSuggestOptions.FillBeaconBlock);
            Assert.That(result, Is.EqualTo(AddBlockResult.Added));
        }

        async Task SyncHeadersTo(ExecutionPayload[] branch, int index)
        {
            await rpc.engine_newPayloadV1(branch[index]);
            await SetHead(branch[index]);
            InsertHeadersBelow(branch, index);
        }

        Task SetHead(ExecutionPayload head) => rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(head.BlockHash, startingHead, startingHead));

        void InsertHeadersBelow(ExecutionPayload[] branch, int index)
        {
            while (--index >= 0)
            {
                InsertBeaconHeader(chain, branch[index]);
            }
        }
    }

    [Test]
    public async Task Forward_sync_follows_the_forkchoice_when_a_late_header_ends_the_window([Values(2, 4)] int followedLength, [Values] bool linked, [Values] bool selectsLateHeader)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ExecutionPayload start = ExecutionPayload.Create(chain.BlockTree.Head!);
        ExecutionPayload[] followed = await CreateBlockRequestBranch(chain, start, Address.Zero, followedLength);
        ExecutionPayload[] other = await CreateBlockRequestBranch(chain, start, TestItem.AddressD, 2);

        await rpc.engine_newPayloadV1(followed[^1]);
        await SetHead(followed[^1]);
        InsertBeaconHeader(chain, other[0]);
        foreach (ExecutionPayload payload in followed[..^1].Reverse()) InsertBeaconHeader(chain, payload);
        InsertBeaconHeader(chain, other[1]);
        if (linked) InsertBeaconHeader(chain, other[0]);
        if (selectsLateHeader) await SetHead(other[1]);

        // Linked late headers show no mismatch until the window goes above them.
        int window = linked ? 10 : 3;
        IEnumerable<Hash256> expected = (selectsLateHeader ? other : followed).Select(static p => p.BlockHash).Prepend(startingHead).Take(window);
        BlockHeader[]? headers = new ChainLevelHelper(chain.BlockTree, chain.BeaconPivot!, new SyncConfig(), chain.LogManager).GetNextHeaders(window);
        Assert.That(headers?.Select(static h => h.Hash), Is.EqualTo(expected));

        Task SetHead(ExecutionPayload head) => rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(head.BlockHash, startingHead, startingHead));
    }

    [Test]
    public async Task Forward_sync_follows_the_head_when_its_downloaded_sibling_is_first_at_the_level()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ExecutionPayload start = ExecutionPayload.Create(chain.BlockTree.Head!);
        ExecutionPayload[] followed = await CreateBlockRequestBranch(chain, start, Address.Zero, 2);
        ExecutionPayload[] other = await CreateBlockRequestBranch(chain, start, TestItem.AddressD, 2);

        foreach (ExecutionPayload[] branch in new[] { other, followed })
        {
            await rpc.engine_newPayloadV1(branch[1]);
            await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(branch[1].BlockHash, startingHead, startingHead));
            InsertBeaconHeader(chain, branch[0]);
        }

        InsertBeaconHeader(chain, other[1]);
        foreach (ExecutionPayload payload in other)
        {
            AddBlockResult result = await chain.BlockTree.SuggestBlockAsync(payload.TryGetBlock().Data!, BlockTreeSuggestOptions.FillBeaconBlock);
            Assert.That(result, Is.EqualTo(AddBlockResult.Added));
        }
        Assert.That(chain.BlockTree.FindLevel(other[1].BlockNumber)!.BeaconMainChainBlock!.BlockHash, Is.EqualTo(other[1].BlockHash));

        BlockHeader[]? headers = new ChainLevelHelper(chain.BlockTree, chain.BeaconPivot!, new SyncConfig(), chain.LogManager).GetNextHeaders(10);
        Assert.That(headers?.Select(static h => h.Hash), Is.EqualTo(followed.Select(static p => p.BlockHash).Prepend(startingHead)));
    }

    [Test]
    public async Task Forward_sync_requests_a_new_header_sync_when_a_gap_hides_the_followed_branch()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ExecutionPayload start = ExecutionPayload.Create(chain.BlockTree.Head!);
        ExecutionPayload[] followed = await CreateBlockRequestBranch(chain, start, Address.Zero, 6);
        ExecutionPayload other = (await CreateBlockRequestBranch(chain, start, TestItem.AddressD, 1))[0];

        await rpc.engine_newPayloadV1(followed[^1]);
        await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(followed[^1].BlockHash, startingHead, startingHead));
        foreach (int index in new[] { 4, 2, 1, 0 }) InsertBeaconHeader(chain, followed[index]);
        InsertBeaconHeader(chain, other);
        Assert.That(chain.BeaconPivot!.ShouldForceStartNewSync, Is.False);

        BlockHeader[]? headers = new ChainLevelHelper(chain.BlockTree, chain.BeaconPivot!, new SyncConfig(), chain.LogManager).GetNextHeaders(10);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(headers?.Select(static h => h.Hash), Is.EqualTo(new[] { startingHead, other.BlockHash }));
            Assert.That(chain.BeaconPivot!.ShouldForceStartNewSync, Is.True);
        }
    }

    /// <param name="duringForkchoice">Whether the repair runs inside the forkchoice update, or the update inside the repair.</param>
    [Test]
    public async Task Forward_sync_follows_a_forkchoice_that_races_with_the_repair_of_the_old_branch([Values] bool duringForkchoice)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(configurer: static builder => builder.AddDecorator<IBlockTree, UpdateHookBlockTree>());
        UpdateHookBlockTree blockTree = (UpdateHookBlockTree)chain.BlockTree;
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = blockTree.HeadHash!;
        ExecutionPayload start = ExecutionPayload.Create(blockTree.Head!);
        ExecutionPayload[] followed = await CreateBlockRequestBranch(chain, start, Address.Zero, 4);
        ExecutionPayload[] other = await CreateBlockRequestBranch(chain, start, TestItem.AddressD, 4);

        await rpc.engine_newPayloadV1(followed[^1]);
        await SetHead(followed[^1]);
        InsertBeaconHeader(chain, other[0]);
        foreach (ExecutionPayload payload in followed[..^1].Reverse()) InsertBeaconHeader(chain, payload);
        foreach (ExecutionPayload payload in other[1..].Reverse()) InsertBeaconHeader(chain, payload);

        BlockHeader[]? headers = null;
        blockTree.BeforeNextUpdate = duringForkchoice ? GetNextHeaders : () => SetHead(other[^1]).GetAwaiter().GetResult();
        if (duringForkchoice) await SetHead(other[^1]);
        else GetNextHeaders();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconPivot!.ProcessDestination?.Hash, Is.EqualTo(other[^1].BlockHash));
            Assert.That(headers?.Select(static h => h.Hash), Is.EqualTo(new[] { startingHead, other[0].BlockHash, other[1].BlockHash }));
            Assert.That(other.Select(p => blockTree.FindLevel(p.BlockNumber)!.BeaconMainChainBlock!.BlockHash), Is.EqualTo(other.Select(static p => p.BlockHash)));
        }

        void GetNextHeaders() => headers = new ChainLevelHelper(blockTree, chain.BeaconPivot!, new SyncConfig(), chain.LogManager).GetNextHeaders(3);

        Task SetHead(ExecutionPayload head) => rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(head.BlockHash, startingHead, startingHead));
    }

    /// <summary>Runs an action right before the next update of the beacon main chain is written.</summary>
    private sealed class UpdateHookBlockTree(IBlockTree inner) : BlockTreeTestDouble(inner)
    {
        public Action? BeforeNextUpdate { get; set; }

        public override void UpdateBeaconMainChain(IReadOnlyList<BlockInfo>? blockInfos, ulong clearBeaconMainChainStartPoint)
        {
            Action? action = BeforeNextUpdate;
            BeforeNextUpdate = null;
            action?.Invoke();
            base.UpdateBeaconMainChain(blockInfos, clearBeaconMainChainStartPoint);
        }
    }

    [Test]
    public async Task Returns_to_the_old_head_after_its_sibling_restarted_the_header_sync()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ExecutionPayload start = ExecutionPayload.Create(chain.BlockTree.Head!);
        ExecutionPayload[] branch = await CreateBlockRequestBranch(chain, start, Address.Zero, 3);
        ExecutionPayload sibling = (await CreateBlockRequestBranch(chain, start, TestItem.AddressD, 3))[^1];

        await rpc.engine_newPayloadV1(branch[1]);
        await SetHead(branch[1]);
        await rpc.engine_newPayloadV1(branch[2]);
        await rpc.engine_newPayloadV1(sibling);

        // The parent of the sibling stays unknown, so each update to it starts a header sync, the second one from the same pivot.
        for (int i = 0; i < 2; i++)
        {
            await SetHead(sibling);
            await SetHead(branch[^1]);
            Assert.That(chain.BeaconPivot!.ProcessDestination?.Hash, Is.EqualTo(branch[^1].BlockHash), $"update {i}");
        }

        Task SetHead(ExecutionPayload head) => rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(head.BlockHash, startingHead, startingHead));
    }

    private static void InsertBeaconHeader(MergeTestBlockchain chain, ExecutionPayload payload) =>
        chain.BlockTree.Insert(payload.TryGetBlock().Data!.Header, BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);

    [Test]
    public async Task Blocks_from_cache_inserted_when_fast_headers_sync_finish_before_newPayloadV1_request()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload[] requests = await CreateBlockRequestBranch(chain, ExecutionPayload.Create(chain.BlockTree.Head!), Address.Zero, 7);

        ResultWrapper<PayloadStatusV1> payloadStatus;
        for (int i = 4; i < requests.Length - 1; i++)
        {
            payloadStatus = await rpc.engine_newPayloadV1(requests[i]);
            Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        }

        // use third last block request as beacon pivot so there are blocks in cache
        ForkchoiceStateV1 forkchoiceStateV1 = new(requests[^3].BlockHash, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        // complete headers sync
        BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.BeaconHeaderMetadata
                                                     | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded;
        for (int i = 0; i < requests.Length - 2; i++)
        {
            Block? block = requests[i].TryGetBlock().Data;
            chain.BlockTree.Insert(block!.Header, headerOptions);
        }

        // trigger dangling block insert
        payloadStatus = await rpc.engine_newPayloadV1(requests[^1]);
        Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        // b0 <- h1 ... <- b5 <- b6 <- b7
        // check state is correct and beacon blocks in cache inserted
        for (int i = requests.Length; i-- > requests.Length - 3;)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.BlockTree.FindBlock(requests[i].BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Not.Null);
                Assert.That(chain.BlockTree.FindHeader(requests[i].BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Not.Null);
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconSync!.ShouldBeInBeaconHeaders(), Is.False);
            Assert.That(chain.BeaconSync.IsBeaconSyncHeadersFinished(), Is.True);
            Assert.That(chain.BeaconSync.IsBeaconSyncFinished(chain.BlockTree.BestSuggestedBeaconHeader), Is.False);
        }
    }

    [Test]
    [CancelAfter(30000)]
    public async Task Maintain_correct_pointers_for_beacon_sync_in_archive_sync(CancellationToken cancellationToken)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        // create 7 block gap
        int gap = 7;
        ExecutionPayload headBlockRequest = ExecutionPayload.Create(chain.BlockTree.Head!);
        ExecutionPayload[] branchBlocks = await CreateBlockRequestBranch(chain, headBlockRequest, Address.Zero, gap + 2);
        Block[] missingBlocks = new Block[gap];
        for (int i = 0; i < gap; i++)
        {
            missingBlocks[i] = branchBlocks[i].TryGetBlock().Data!;
        }

        // setting up beacon pivot
        ExecutionPayload pivotRequest = branchBlocks[gap];
        ResultWrapper<PayloadStatusV1> payloadStatus = await rpc.engine_newPayloadV1(pivotRequest);
        Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        Block? pivotBlock = pivotRequest.TryGetBlock().Data;
        // check block tree pointers
        BlockTreePointers pointers = new()
        {
            BestKnownNumber = 0,
            BestSuggestedHeader = chain.BlockTree.Genesis!,
            BestSuggestedBody = chain.BlockTree.FindBlock(0)!,
            BestKnownBeaconBlock = 0,
            LowestInsertedBeaconHeader = null
        };
        AssertBlockTreePointers(chain.BlockTree, pointers);
        // initiate sync
        ForkchoiceStateV1 forkchoiceStateV1 = new(pivotBlock!.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        // trigger insertion of blocks in cache into block tree by adding new block
        ExecutionPayload bestBeaconBlockRequest = branchBlocks[gap + 1];
        payloadStatus = await rpc.engine_newPayloadV1(bestBeaconBlockRequest);
        Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        // simulate headers sync by inserting 3 headers from pivot backwards
        int filledNum = 3;
        BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.BeaconHeaderMetadata |
                                                     BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded;
        for (int i = missingBlocks.Length; i-- > missingBlocks.Length - filledNum;)
        {
            chain.BlockTree.Insert(missingBlocks[i].Header, headerOptions);
        }

        // b0 <- ... h5 <- h6 <- h7 <- b8 <- b9
        // b8: beacon pivot, h5: lowest inserted headers
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconSync!.ShouldBeInBeaconHeaders(), Is.True);
            Assert.That(chain.BeaconSync.IsBeaconSyncHeadersFinished(), Is.False);
            Assert.That(chain.BeaconSync.IsBeaconSyncFinished(pivotBlock.Header), Is.False);
        }
        AssertBeaconPivotValues(chain.BeaconPivot!, pivotBlock.Header);
        pointers.LowestInsertedBeaconHeader = missingBlocks[^filledNum].Header;
        pointers.BestKnownBeaconBlock = 9;
        AssertBlockTreePointers(chain.BlockTree, pointers);
        // finish rest of headers sync
        for (int i = missingBlocks.Length - filledNum; i-- > 0;)
        {
            chain.BlockTree.Insert(missingBlocks[i].Header, headerOptions);
        }

        // headers sync should be finished but not forwards beacon sync
        pointers.LowestInsertedBeaconHeader = missingBlocks[0].Header;
        AssertBlockTreePointers(chain.BlockTree, pointers);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconSync.ShouldBeInBeaconHeaders(), Is.False);
            Assert.That(chain.BeaconSync.IsBeaconSyncHeadersFinished(), Is.True);
            Assert.That(chain.BeaconSync.IsBeaconSyncFinished(chain.BlockTree.BestSuggestedBeaconHeader), Is.False);
        }

        // finish beacon forwards sync
        Block? bestBeaconBlock = bestBeaconBlockRequest.TryGetBlock().Data;
        SemaphoreSlim bestBlockProcessed = new(0);
        chain.BranchProcessor.BlockProcessed += (_, e) =>
        {
            if (e.Block.Hash == bestBeaconBlock!.Hash) bestBlockProcessed.Release();
        };
        // IsBeaconSyncFinished flips on WasProcessed, which is set on the main-chain update -
        // after both waits below. Gate on the event that corresponds to the asserted state.
        Task bestBlockOnMain = Wait.ForEventCondition<BlockReplacementEventArgs>(cancellationToken,
            h => chain.BlockTree.BlockAddedToMain += h,
            h => chain.BlockTree.BlockAddedToMain -= h,
            e => e.Block.Hash == bestBeaconBlock!.Hash);
        foreach (Block block in missingBlocks)
        {
            await chain.BlockTree.SuggestBlockAsync(block, BlockTreeSuggestOptions.ShouldProcess | BlockTreeSuggestOptions.FillBeaconBlock);
        }

        await chain.BlockTree.SuggestBlockAsync(pivotBlock!, BlockTreeSuggestOptions.ShouldProcess | BlockTreeSuggestOptions.FillBeaconBlock);
        await chain.BlockTree.SuggestBlockAsync(bestBeaconBlock!, BlockTreeSuggestOptions.ShouldProcess | BlockTreeSuggestOptions.FillBeaconBlock);

        await bestBlockProcessed.WaitAsync(cancellationToken);
        await chain.BlockProcessingQueue.WaitForBlockProcessing(cancellationToken);
        await bestBlockOnMain;

        bestBeaconBlockRequest = await CreateBlockRequest(chain, bestBeaconBlockRequest, Address.Zero);
        Assert.That((await rpc.engine_newPayloadV1(bestBeaconBlockRequest)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconSync.ShouldBeInBeaconHeaders(), Is.False);
            Assert.That(chain.BeaconSync.IsBeaconSyncHeadersFinished(), Is.True);
            Assert.That(chain.BeaconSync.IsBeaconSyncFinished(chain.BlockTree.BestSuggestedBeaconHeader), Is.True);
        }
    }

    [Test]
    public async Task Blocks_before_pivots_should_not_be_added_if_node_has_never_been_in_sync()
    {
        ISyncConfig syncConfig;
        Block blockBeforePivot;
        {
            using MergeTestBlockchain tmpChain = await CreateBlockchain();
            BlockTree syncedBlockTree = Build.A.BlockTree(tmpChain.BlockTree.Head!, tmpChain.SpecProvider).WithPostMergeRules().OfChainLength(5).TestObject;
            blockBeforePivot = syncedBlockTree.FindBlock(2, BlockTreeLookupOptions.None)!;
            syncConfig = new SyncConfig
            {
                FastSync = true,
                SnapSync = true,
                PivotNumber = syncedBlockTree.Head?.Number ?? 0,
                PivotHash = syncedBlockTree.HeadHash?.ToString() ?? "",
                PivotTotalDifficulty = syncedBlockTree.GetTotalDifficulty(syncedBlockTree.Head!.Header)?.ToString() ?? ""
            };
        }

        using MergeTestBlockchain chain = await CreateBlockchain(configurer: builder => builder.AddSingleton<ISyncConfig>(syncConfig));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload prePivotRequest = ExecutionPayload.Create(blockBeforePivot);
        ResultWrapper<PayloadStatusV1> payloadStatus = await rpc.engine_newPayloadV1(prePivotRequest);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
            Assert.That(chain.BlockTree.FindBlock(prePivotRequest.BlockHash), Is.Null);
        }
    }

    [Test]
    public async Task Blocks_before_pivots_should_not_be_added_if_node_has_been_synced()
    {
        ISyncConfig syncConfig;
        Block blockNr1;
        Block blockBeforePivot;
        {
            using MergeTestBlockchain tmpChain = await CreateBlockchain();
            BlockTree syncedBlockTree = Build.A.BlockTree(tmpChain.BlockTree.Head!, tmpChain.SpecProvider).WithPostMergeRules().OfChainLength(5).TestObject;
            blockNr1 = syncedBlockTree.FindBlock(1, BlockTreeLookupOptions.None)!;
            blockBeforePivot = syncedBlockTree.FindBlock(2, BlockTreeLookupOptions.None)!;
            syncConfig = new SyncConfig
            {
                FastSync = true,
                SnapSync = true,
                PivotNumber = syncedBlockTree.Head?.Number ?? 0,
                PivotHash = syncedBlockTree.HeadHash?.ToString() ?? "",
                PivotTotalDifficulty = syncedBlockTree.GetTotalDifficulty(syncedBlockTree.Head!.Header)?.ToString() ?? ""
            };
        }

        using MergeTestBlockchain chain = await CreateBlockchain(configurer: builder => builder.AddSingleton<ISyncConfig>(syncConfig));
        await chain.BlockTree.SuggestBlockAsync(blockNr1, BlockTreeSuggestOptions.None);
        chain.BlockTree.TryUpdateMainChain(blockNr1.Header, true, true, preloadedBlocks: [blockNr1]);

        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload prePivotRequest = ExecutionPayload.Create(blockBeforePivot);
        ResultWrapper<PayloadStatusV1> payloadStatus = await rpc.engine_newPayloadV1(prePivotRequest);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatus.Valid).ToUpper()));
            Assert.That(chain.BlockTree.FindBlock(prePivotRequest.BlockHash), Is.Not.Null);
        }
    }

    [Test]
    public async Task Maintain_correct_pointers_for_beacon_sync_in_fast_sync()
    {

        ISyncConfig syncConfig;
        Block syncedHead;
        {
            using MergeTestBlockchain tmpChain = await CreateBlockchain();
            BlockTree syncedBlockTree = Build.A.BlockTree(tmpChain.BlockTree.Head!).OfChainLength(5).TestObject;
            syncedHead = syncedBlockTree.Head!;
            syncConfig = new SyncConfig
            {
                FastSync = true,
                SnapSync = true,
                PivotNumber = syncedBlockTree.Head?.Number ?? 0,
                PivotHash = syncedBlockTree.HeadHash?.ToString() ?? "",
                PivotTotalDifficulty = syncedBlockTree.GetTotalDifficulty(syncedBlockTree.Head!.Header)?.ToString() ?? ""
            };
        }


        using MergeTestBlockchain chain = await CreateBlockchain(configurer: builder => builder.AddSingleton<ISyncConfig>(syncConfig));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        // create block gap from fast sync pivot
        int gap = 7;
        ExecutionPayload[] requests =
            await CreateBlockRequestBranch(chain, ExecutionPayload.Create(syncedHead), Address.Zero, gap);
        // setting up beacon pivot
        ExecutionPayload pivotRequest = await CreateBlockRequest(chain, requests[^1], Address.Zero);
        ResultWrapper<PayloadStatusV1> payloadStatus = await rpc.engine_newPayloadV1(pivotRequest);
        Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        Block? pivotBlock = pivotRequest.TryGetBlock().Data;
        // check block tree pointers
        BlockTreePointers pointers = new()
        {
            BestKnownNumber = 0,
            BestSuggestedHeader = chain.BlockTree.Genesis!,
            BestSuggestedBody = chain.BlockTree.FindBlock(0)!,
            BestKnownBeaconBlock = 0,
            LowestInsertedBeaconHeader = null
        };
        AssertBlockTreePointers(chain.BlockTree, pointers);
        // initiate sync
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ForkchoiceStateV1 forkchoiceStateV1 = new(pivotBlock!.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        // trigger insertion of blocks in cache into block tree by adding new block
        ExecutionPayload bestBeaconBlockRequest = await CreateBlockRequest(chain, pivotRequest, Address.Zero);
        payloadStatus = await rpc.engine_newPayloadV1(bestBeaconBlockRequest);
        Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
        // fill in beacon headers until fast headers pivot
        BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.BeaconHeaderMetadata |
                                                     BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded;
        for (int i = requests.Length; i-- > 0;)
        {
            Block? block = requests[i].TryGetBlock().Data;
            chain.BlockTree.Insert(block!.Header, headerOptions);
        }

        // verify correct pointers
        Block? destinationBlock = requests[0].TryGetBlock().Data;
        pointers.LowestInsertedBeaconHeader = destinationBlock!.Header;
        pointers.BestKnownBeaconBlock = 13;
        AssertBlockTreePointers(chain.BlockTree, pointers);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BeaconSync!.ShouldBeInBeaconHeaders(), Is.False);
            Assert.That(chain.BeaconSync.IsBeaconSyncHeadersFinished(), Is.True);
            Assert.That(chain.BeaconSync.IsBeaconSyncFinished(chain.BlockTree.BestSuggestedBeaconHeader), Is.False);
        }
        // TODO: post merge sync checking pointers after state sync
    }

    [Test]
    public async Task Invalid_block_can_create_invalid_best_state_issue_but_recalculating_tree_levels_will_fix_it()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 lastHash = (await ProduceBranchV1(rpc, chain, 30, CreateParentBlockRequestOnHead(chain.BlockTree), true))
            .LastOrDefault()?.BlockHash ?? Keccak.Zero;
        Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(lastHash));

        // send newPayload
        ExecutionPayload validBlockOnTopOfHead = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressD);
        PayloadStatusV1 payloadStatusResponse = (await rpc.engine_newPayloadV1(validBlockOnTopOfHead)).Data;
        Assert.That(payloadStatusResponse.Status, Is.EqualTo(PayloadStatus.Valid));

        // send block with invalid state root
        ExecutionPayload blockWithInvalidStateRoot = await CreateBlockRequest(chain, validBlockOnTopOfHead, TestItem.AddressA);
        blockWithInvalidStateRoot.StateRoot = TestItem.KeccakB;
        TryCalculateHash(blockWithInvalidStateRoot, out Hash256? hash);
        blockWithInvalidStateRoot.BlockHash = hash;
        PayloadStatusV1 invalidStateRootNewPayloadResponse = (await rpc.engine_newPayloadV1(blockWithInvalidStateRoot)).Data;
        Assert.That(invalidStateRootNewPayloadResponse.Status, Is.EqualTo(PayloadStatus.Invalid));

        // send fcU to last new payload
        ForkchoiceUpdatedV1Result response = (await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(validBlockOnTopOfHead.BlockHash, validBlockOnTopOfHead.BlockHash, validBlockOnTopOfHead.BlockHash))).Data;
        Assert.That(response.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        // invalid best state calculation
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.BestSuggestedBody!.Number, Is.LessThan(chain.BlockTree.Head!.Number));
            Assert.That(chain.BlockTree.BestSuggestedHeader!.Number, Is.LessThan(chain.BlockTree.Head!.Number));
        }

        // autofix
        chain.BlockTree.RecalculateTreeLevels();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.BestSuggestedBody!.Number, Is.GreaterThanOrEqualTo(chain.BlockTree.Head!.Number));
            Assert.That(chain.BlockTree.BestSuggestedHeader!.Number, Is.GreaterThanOrEqualTo(chain.BlockTree.Head!.Number));
        }
    }

    [Test]
    public async Task MultiSyncModeSelector_should_fix_block_tree_levels_if_needed()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 lastHash = (await ProduceBranchV1(rpc, chain, 30, CreateParentBlockRequestOnHead(chain.BlockTree), true))
            .LastOrDefault()?.BlockHash ?? Keccak.Zero;
        Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(lastHash));

        // send newPayload
        ExecutionPayload validBlockOnTopOfHead = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressD);
        PayloadStatusV1 payloadStatusResponse = (await rpc.engine_newPayloadV1(validBlockOnTopOfHead)).Data;
        Assert.That(payloadStatusResponse.Status, Is.EqualTo(PayloadStatus.Valid));

        // send block with invalid state root
        ExecutionPayload blockWithInvalidStateRoot = await CreateBlockRequest(chain, validBlockOnTopOfHead, TestItem.AddressA);
        blockWithInvalidStateRoot.StateRoot = TestItem.KeccakB;
        TryCalculateHash(blockWithInvalidStateRoot, out Hash256? hash);
        blockWithInvalidStateRoot.BlockHash = hash;
        PayloadStatusV1 invalidStateRootNewPayloadResponse = (await rpc.engine_newPayloadV1(blockWithInvalidStateRoot)).Data;
        Assert.That(invalidStateRootNewPayloadResponse.Status, Is.EqualTo(PayloadStatus.Invalid));

        // send fcU to last new payload
        ForkchoiceUpdatedV1Result response = (await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(validBlockOnTopOfHead.BlockHash, validBlockOnTopOfHead.BlockHash, validBlockOnTopOfHead.BlockHash))).Data;
        Assert.That(response.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        // invalid best state calculation
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.BestSuggestedBody!.Number, Is.LessThan(chain.BlockTree.Head!.Number));
            Assert.That(chain.BlockTree.BestSuggestedHeader!.Number, Is.LessThan(chain.BlockTree.Head!.Number));
        }

        MultiSyncModeSelector multiSyncModeSelector = CreateMultiSyncModeSelector(chain);
        multiSyncModeSelector.Update();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.BestSuggestedBody!.Number, Is.GreaterThanOrEqualTo(chain.BlockTree.Head!.Number));
            Assert.That(chain.BlockTree.BestSuggestedHeader!.Number, Is.GreaterThanOrEqualTo(chain.BlockTree.Head!.Number));
        }
    }

    private MultiSyncModeSelector CreateMultiSyncModeSelector(MergeTestBlockchain chain)
    {
        BlockHeader peerHeader = chain.BlockTree.Head!.Header;
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.HeadHash.Returns(peerHeader.Hash);
        syncPeer.HeadNumber.Returns(peerHeader.Number);
        syncPeer.TotalDifficulty.Returns(chain.BlockTree.GetTotalDifficulty(peerHeader) ?? 0);
        syncPeer.IsInitialized.Returns(true);
        ISyncPeerPool? syncPeerPool = Substitute.For<ISyncPeerPool>();
        List<PeerInfo> peerInfos = [new(syncPeer)];
        syncPeerPool.InitializedPeers.Returns(peerInfos);

        SyncProgressResolver syncProgressResolver = new(
            chain.BlockTree,
            new FullStateFinder(chain.BlockTree, chain.StateReader),
            new SyncConfig(),
            Substitute.For<IBarrierSyncFeed<BodiesSyncBatch>>(),
            Substitute.For<IBarrierSyncFeed<ReceiptsSyncBatch>>(),
            Substitute.For<IBarrierSyncFeed<BlockAccessListsSyncBatch>>());

        MultiSyncModeSelector multiSyncModeSelector = new(syncProgressResolver,
            syncPeerPool, new SyncConfig(), No.BeaconSync,
            new TotalDifficultyBetterPeerStrategy(LimboLogs.Instance), LimboLogs.Instance);
        multiSyncModeSelector.Update();
        return multiSyncModeSelector;
    }

    private void AssertBlockTreePointers(
        IBlockTree blockTree,
        BlockTreePointers pointers)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.BestKnownNumber, Is.EqualTo(pointers.BestKnownNumber));
            Assert.That(blockTree.BestSuggestedHeader, Is.EqualTo(pointers.BestSuggestedHeader));
            Assert.That(blockTree.BestSuggestedBody?.Header, Is.EqualTo(pointers.BestSuggestedBody?.Header));
            Assert.That(blockTree.BestSuggestedBody?.Body, Is.EqualTo(pointers.BestSuggestedBody?.Body));
            // TODO: post merge sync change to best beacon block
            Assert.That(blockTree.BestSuggestedBeaconHeader?.Number ?? 0, Is.EqualTo(pointers.BestKnownBeaconBlock));
            Assert.That(blockTree.LowestInsertedBeaconHeader?.Hash, Is.EqualTo(pointers.LowestInsertedBeaconHeader?.Hash));
            Assert.That(blockTree.LowestInsertedBeaconHeader?.Number, Is.EqualTo(pointers.LowestInsertedBeaconHeader?.Number));
        }
    }

    private static void AssertSyncingLevel(ResultWrapper<PayloadStatusV1> payloadStatus, ChainLevelInfo? lvl, params BlockMetadata[] expectedMetadata)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payloadStatus.Data.Status, Is.EqualTo(nameof(PayloadStatusV1.Syncing).ToUpper()));
            Assert.That(lvl, Is.Not.Null);
        }

        // The remaining asserts dereference lvl; guard so the helper does not NRE if the level is missing.
        if (lvl is null) return;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lvl.BlockInfos.Length, Is.EqualTo(expectedMetadata.Length));
            for (int i = 0; i < expectedMetadata.Length && i < lvl.BlockInfos.Length; i++)
            {
                Assert.That(lvl.BlockInfos[i].Metadata, Is.EqualTo(expectedMetadata[i]), $"BlockInfos[{i}].Metadata");
            }
        }
    }

    private void AssertBeaconPivotValues(IBeaconPivot beaconPivot, BlockHeader blockHeader)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(beaconPivot.BeaconPivotExists(), Is.True);
            Assert.That(beaconPivot.PivotNumber, Is.EqualTo(blockHeader.Number));
            Assert.That(beaconPivot.PivotHash, Is.EqualTo(blockHeader.Hash ?? blockHeader.CalculateHash()));
        }
    }

    private class BlockTreePointers
    {
        public long BestKnownNumber;
        public BlockHeader? BestSuggestedHeader;
        public Block? BestSuggestedBody;
        public ulong BestKnownBeaconBlock;
        public BlockHeader? LowestInsertedBeaconHeader;
    }
}
