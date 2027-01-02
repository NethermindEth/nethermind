// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.Specs;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Core.Test.Modules;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Admin;
using Nethermind.State.Flat;
using Nethermind.State.Flat.History;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test;
using Nethermind.Db;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.State;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Synchronization;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Trie.PruningTrieStore;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules;

public class DebugBridgeTests
{
    public enum RawTransactionLookup { Present, ReceiptsRemoved, Unindexed, Mismatched, Pending }

    [TestCaseSource(nameof(RawTransactionLookupCases))]
    public async Task GetTransactionFromHash_WithStoredLocator_DoesNotReadReceiptBodies(
        RawTransactionLookup lookup,
        int position,
        bool compactIndex,
        TxType type)
    {
        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
        receiptFinder.Get(Arg.Any<Block>()).Returns(_ => throw new InvalidOperationException("Receipt bodies must not be read"));
        Transaction pending = Build.A.Transaction.WithNonce(3).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        ITxPool txPool = Substitute.For<ITxPool>();
        txPool.TryGetPendingTransaction(pending.Hash!, out Arg.Any<MempoolTransaction?>())
            .Returns(call =>
            {
                call[1] = new MempoolTransaction(pending, null);
                return true;
            });
        // The stale locator is written to the index directly, behind the storage, so its cache of locations is left off.
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new ReceiptConfig { TxLookupLimit = 0, CompactTxIndex = compactIndex, DeferredPersistence = false, TxLookupCacheSize = 0 }))
            .AddKeyedSingleton<IReceiptFinder>(IReceiptFinder.RegenerableKey, receiptFinder)
            .AddSingleton<IGethStyleTracer>(Substitute.For<IGethStyleTracer>())
            .AddSingleton<ITxPool>(txPool)
            .Build();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.Genesis.TestObject;
        AddToMainChain(tree, genesis);
        Transaction[] transactions = new Transaction[3];
        TxReceipt[] receipts = new TxReceipt[transactions.Length];
        for (int i = 0; i < transactions.Length; i++)
        {
            transactions[i] = Build.A.Transaction.WithType(type).WithNonce((ulong)i).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            receipts[i] = Build.A.Receipt.WithTransactionHash(transactions[i].Hash).WithIndex(i).WithLogs().TestObject;
        }
        Block block = Build.A.Block.WithParent(genesis).WithTransactions(transactions).TestObject;
        AddToMainChain(tree, block);
        IReceiptStorage storage = container.Resolve<IReceiptStorage>();
        storage.Insert(block, receipts);
        Hash256 hash = transactions[position].Hash!;
        Assert.That(storage.FindBlockHash(hash), Is.EqualTo(block.Hash), "the production locator must be populated before the lookup");

        if (lookup == RawTransactionLookup.ReceiptsRemoved)
        {
            container.Resolve<IReceiptPruner>().RemoveReceipts(block.Number, block.Hash!);
            Assert.That(storage.FindBlockHash(hash), Is.EqualTo(block.Hash), "removing receipt bodies must retain the transaction locator");
        }
        else if (lookup == RawTransactionLookup.Unindexed)
        {
            hash = TestItem.KeccakA;
        }
        else if (lookup == RawTransactionLookup.Pending)
        {
            hash = pending.Hash!;
        }
        else if (lookup == RawTransactionLookup.Mismatched)
        {
            container.Resolve<IDbProvider>().ReceiptsDb!.GetColumnDb(ReceiptsColumns.Transactions)
                .Set(hash.Bytes, compactIndex ? Rlp.Encode(genesis.Number) : genesis.Hash!.Bytes.ToArray());
            Assert.That(storage.FindBlockHash(hash), Is.EqualTo(genesis.Hash), "the stale locator must point to a block without the requested transaction");
        }

        MempoolTransaction? actual = container.Resolve<IDebugBridge>().GetTransactionFromHash(hash);
        Assert.That(actual?.Hash, Is.EqualTo(lookup is RawTransactionLookup.Present or RawTransactionLookup.ReceiptsRemoved or RawTransactionLookup.Pending ? hash : null));
        receiptFinder.DidNotReceiveWithAnyArgs().Get(default(Block)!);
    }

    [Test]
    public async Task GetFromDb_with_unknown_database_returns_invalid_params()
    {
        await using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        IDebugRpcModule module = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();

        using JsonRpcResponse response = await RpcTest.TestRequest(module, "debug_getFromDb", "0x", "0x");

        Error error = RpcTest.AssertError(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(error.Message, Does.StartWith("Unknown database, expected one of: "));
        }
    }

    public enum ProcessingState { Running, PausedExecuting, PausedQueued, PausedIdle }

    public enum HistoricalSync { Complete, CompleteDeepRewind, CompleteWithoutRewind, Headers, Bodies, Receipts, ReceiptsInactive, AccessLists, DeleteProgressFloor, BodyFloor, ReceiptFloor, AccessListFloor, BodyAboveHead, AccessListActivation, AccessListActivationGap, AccessListActivationFloor, AccessListActivationRepeatedRewind }

    private static IEnumerable<TestCaseData> HistoricalSyncCases()
    {
        foreach (HistoricalSync history in Enum.GetValues<HistoricalSync>())
            yield return new TestCaseData(false, history);
        yield return new TestCaseData(true, HistoricalSync.Complete);
        yield return new TestCaseData(true, HistoricalSync.Headers);
    }

    [TestCaseSource(nameof(HistoricalSyncCases))]
    public async Task Delete_slice_after_rewind_below_advanced_pivot(bool force, HistoricalSync history)
    {
        TestStateBoundary boundary = new();
        bool activatesAccessLists = history is HistoricalSync.AccessListActivation or HistoricalSync.AccessListActivationGap or HistoricalSync.AccessListActivationFloor or HistoricalSync.AccessListActivationRepeatedRewind;
        ulong activation = history == HistoricalSync.AccessListActivationRepeatedRewind ? 4UL : 3;
        ISyncPeer peer = Substitute.For<ISyncPeer>();
        peer.HeadNumber.Returns(5UL);
        peer.HeadHash.Returns(TestItem.KeccakC);
        peer.TotalDifficulty.Returns(UInt256.MaxValue);
        ISyncPeerPool peerPool = Substitute.For<ISyncPeerPool>();
        peerPool.InitializedPeers.Returns([new Nethermind.Synchronization.Peers.PeerInfo(peer)]);
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new SyncConfig
            {
                FastSync = true,
                PivotNumber = 3,
                PivotHash = TestItem.KeccakA.ToString(),
                StateMinDistanceFromHead = 1,
                HeaderStateDistance = 1,
                AncientBodiesBarrier = history == HistoricalSync.BodyFloor ? 3UL : history == HistoricalSync.BodyAboveHead ? 2UL : 1,
                AncientReceiptsBarrier = history == HistoricalSync.ReceiptFloor ? 3UL : 1,
                AncientBlockAccessListsBarrier = history is HistoricalSync.AccessListFloor or HistoricalSync.AccessListActivationFloor ? 3UL : 1
            }, new FlatDbConfig { Enabled = false }))
            .AddSingleton<ISyncPeerPool>(peerPool)
            .AddSingleton<IStateBoundary>(boundary)
            .AddSingleton<ISpecProvider>(activatesAccessLists
                ? new TestSpecProvider(Osaka.Instance) { ForkOnBlockNumber = activation, NextForkSpec = Amsterdam.Instance }
                : new TestSpecProvider(Amsterdam.Instance))
            .Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block[] blocks = new Block[5];
        for (int i = 0; i < blocks.Length; i++)
        {
            blocks[i] = (i == 0 ? Build.A.Block.Genesis : Build.A.Block.WithParent(blocks[i - 1])).WithBlockAccessListHash(activatesAccessLists && (ulong)i < activation ? null : TestItem.KeccakA).TestObject;
            AddToMainChain(tree, blocks[i]);
        }
        Assert.That(tree.SyncPivot.BlockNumber, Is.EqualTo(3));
        boundary.BestPersistedState = 4;
        tree.ForkChoiceUpdated(blocks[4].Hash!, blocks[4].Hash!);
        Assert.That(tree.SyncPivot.BlockNumber, Is.EqualTo(4), "finalized persisted progress advances the live pivot");
        tree.LowestInsertedHeader = blocks[history == HistoricalSync.Headers ? 2 : 1].Header;
        ISyncPointers pointers = container.Resolve<ISyncPointers>();
        pointers.LowestInsertedBodyNumber = history is HistoricalSync.Bodies or HistoricalSync.BodyAboveHead ? 2UL : history == HistoricalSync.BodyFloor ? 3UL : 1;
        pointers.LowestInsertedReceiptBlockNumber = history is HistoricalSync.Receipts or HistoricalSync.ReceiptsInactive ? 2UL : history == HistoricalSync.ReceiptFloor ? 3UL : 1;
        ulong lowestAccessList = history switch
        {
            HistoricalSync.AccessLists or HistoricalSync.AccessListActivation => 2,
            HistoricalSync.AccessListFloor or HistoricalSync.AccessListActivationFloor or HistoricalSync.AccessListActivationRepeatedRewind => 3,
            HistoricalSync.AccessListActivationGap => 4,
            _ => 1
        };
        pointers.LowestInsertedBlockAccessListBlockNumber = lowestAccessList;
        container.Resolve<IBarrierSyncFeed<BodiesSyncBatch>>().InitializeFeed();
        container.Resolve<IBarrierSyncFeed<ReceiptsSyncBatch>>().InitializeFeed();
        container.Resolve<IBarrierSyncFeed<BlockAccessListsSyncBatch>>().InitializeFeed();
        ISyncProgressResolver progress = container.Resolve<ISyncProgressResolver>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(progress.IsFastBlocksHeadersFinished(), Is.EqualTo(history != HistoricalSync.Headers));
            Assert.That(progress.IsFastBlocksBodiesFinished(), Is.EqualTo(history != HistoricalSync.Bodies));
            Assert.That(progress.IsFastBlocksReceiptsFinished(), Is.EqualTo(history is not (HistoricalSync.Receipts or HistoricalSync.ReceiptsInactive)));
            Assert.That(progress.IsFastBlockAccessListsFinished(), Is.EqualTo(history is not (HistoricalSync.AccessLists or HistoricalSync.AccessListActivationGap)));
        }
        IDebugRpcModule debug = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        ISyncModeSelector selector = container.Resolve<ISyncModeSelector>();
        if (history != HistoricalSync.ReceiptsInactive) selector.Update();
        SyncMode backfill = history switch
        {
            HistoricalSync.Headers => SyncMode.FastHeaders,
            HistoricalSync.Bodies => SyncMode.FastBodies,
            HistoricalSync.Receipts => SyncMode.FastReceipts,
            HistoricalSync.AccessLists or HistoricalSync.AccessListActivationGap => SyncMode.FastBlockAccessLists,
            _ => SyncMode.None
        };
        if (backfill != SyncMode.None)
            Assert.That(selector.Current.HasFlag(SyncMode.Full | backfill), Is.True, $"full sync must coexist with backfill, got {selector.Current}");
        ulong retainedHead = history is HistoricalSync.BodyAboveHead or HistoricalSync.CompleteDeepRewind or HistoricalSync.AccessListActivation ? 1UL : 2;
        if (history != HistoricalSync.CompleteWithoutRewind)
        {
            bool canRewind = history is HistoricalSync.Complete or HistoricalSync.CompleteDeepRewind or HistoricalSync.DeleteProgressFloor or HistoricalSync.AccessListActivation or HistoricalSync.AccessListActivationRepeatedRewind;
            Assert.That(debug.debug_setHead(new BlockParameter(retainedHead)).Data, Is.EqualTo(canRewind));
            if (!canRewind)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(tree.Head!.Hash, Is.EqualTo(blocks[4].Hash));
                    Assert.That(tree.SyncPivot, Is.EqualTo((4UL, blocks[4].Hash!)));
                    Assert.That(container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes), Is.EqualTo(blocks[4].Hash!.Bytes.ToArray()));
                }
                // Direct tree callers can rewind without RPC policy; deletion must still protect their retained sync progress.
                Assert.That(tree.TryRewindHead(blocks[retainedHead].Hash!), Is.True);
            }
        }
        ulong expectedPivot = history switch
        {
            HistoricalSync.Complete or HistoricalSync.DeleteProgressFloor or HistoricalSync.AccessListActivationRepeatedRewind => 2,
            HistoricalSync.CompleteDeepRewind or HistoricalSync.AccessListActivation => 1,
            _ => 4
        };
        Assert.That(tree.SyncPivot.BlockNumber, Is.EqualTo(expectedPivot));

        IDbProvider db = container.Resolve<IDbProvider>();
        byte[]? headerProgress = db.MetadataDb.Get(MetadataDbKeys.LowestInsertedFastHeaderHash);
        byte[]? bodyProgress = db.MetadataDb.Get(MetadataDbKeys.LowestInsertedBodyNumber);
        byte[]? accessListProgress = db.MetadataDb.Get(MetadataDbKeys.LowestInsertedBlockAccessListBlockNumber);
        bool accepted = history is HistoricalSync.Complete or HistoricalSync.CompleteDeepRewind or HistoricalSync.CompleteWithoutRewind or HistoricalSync.AccessListActivation or HistoricalSync.AccessListActivationRepeatedRewind;
        if (accepted)
        {
            selector.Update();
            if (history != HistoricalSync.CompleteWithoutRewind)
                Assert.That(selector.Current.HasFlag(SyncMode.Full), Is.True, $"rewind must remain in full sync before cleanup, got {selector.Current}");
        }
        ResultWrapper<int> result = debug.debug_deleteChainSlice(history == HistoricalSync.DeleteProgressFloor ? 1 : history is HistoricalSync.CompleteDeepRewind or HistoricalSync.AccessListActivation ? 2 : 3, force);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(accepted ? ResultType.Success : ResultType.Failure));
            if (accepted) Assert.That(result.Data, Is.EqualTo(4 - retainedHead));
            else
            {
                Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
                string expectedError = history switch
                {
                    HistoricalSync.Headers or HistoricalSync.Bodies or HistoricalSync.Receipts or HistoricalSync.AccessLists or HistoricalSync.AccessListActivationGap =>
                        "Ancient backfill is running below the sync pivot; choose a startNumber above it.",
                    HistoricalSync.ReceiptsInactive =>
                        "Historical sync is unfinished; wait for it to complete or choose a startNumber above the sync pivot.",
                    HistoricalSync.BodyAboveHead =>
                        "Historical sync progress is above the replacement head; rewind less deeply before deleting chain levels.",
                    _ => "Historical sync progress lies in the deletion range; choose a higher startNumber."
                };
                Assert.That(result.Result.Error, Is.EqualTo(expectedError));
            }
            Assert.That(tree.Head!.Hash, Is.EqualTo(blocks[retainedHead].Hash));
            // Not FindBlock: rewind listeners load removed blocks in the background and may briefly re-cache them across the deletion.
            Assert.That(tree.HasBlock(3, blocks[3].Hash!), Is.EqualTo(!accepted));
            Assert.That(tree.HasBlock(4, blocks[4].Hash!), Is.EqualTo(!accepted));
            Assert.That(tree.FindBlock(blocks[1].Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(tree.LowestInsertedHeader!.Hash, Is.EqualTo(blocks[history == HistoricalSync.Headers ? 2 : 1].Hash));
            Assert.That(pointers.LowestInsertedBodyNumber, Is.EqualTo(history is HistoricalSync.Bodies or HistoricalSync.BodyAboveHead ? 2 : history == HistoricalSync.BodyFloor ? 3 : 1));
            Assert.That(pointers.LowestInsertedReceiptBlockNumber, Is.EqualTo(history is HistoricalSync.Receipts or HistoricalSync.ReceiptsInactive ? 2 : history == HistoricalSync.ReceiptFloor ? 3 : 1));
            ulong expectedAccessList = accepted && activatesAccessLists ? retainedHead : lowestAccessList;
            Assert.That(pointers.LowestInsertedBlockAccessListBlockNumber, Is.EqualTo(expectedAccessList));
            Assert.That(tree.SyncPivot, Is.EqualTo(accepted ? (retainedHead, blocks[retainedHead].Hash!) : (expectedPivot, blocks[expectedPivot].Hash!)));
            Assert.That(db.MetadataDb.Get(MetadataDbKeys.LowestInsertedFastHeaderHash), Is.EqualTo(headerProgress));
            Assert.That(db.MetadataDb.Get(MetadataDbKeys.LowestInsertedBodyNumber), Is.EqualTo(bodyProgress));
            Assert.That(db.MetadataDb.Get(MetadataDbKeys.LowestInsertedBlockAccessListBlockNumber), Is.EqualTo(accepted && activatesAccessLists ? Rlp.Encode(expectedAccessList) : accessListProgress));
        }
        if (accepted)
        {
            selector.Update();
            Assert.That(selector.Current.HasFlag(SyncMode.Full), Is.True, $"recovery must allow synchronization to resume, got {selector.Current}");
        }
        if (history == HistoricalSync.AccessListActivationRepeatedRewind)
        {
            Assert.That(debug.debug_setHead(new BlockParameter(1)).Data, Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Head!.Hash, Is.EqualTo(blocks[1].Hash));
                Assert.That(tree.SyncPivot, Is.EqualTo((1UL, blocks[1].Hash!)));
                Assert.That(pointers.LowestInsertedBlockAccessListBlockNumber, Is.EqualTo(2));
                Assert.That(tree.FindLevel(3), Is.Null);
            }
            retainedHead = 1;
        }
        Block replacement = Build.A.Block.WithParent(blocks[retainedHead]).WithExtraData([0xAB]).TestObject;
        AddToMainChain(tree, replacement);
        Assert.That(tree.Head!.Hash, Is.EqualTo(replacement.Hash));
    }

    [Test]
    public async Task Delete_slice_uses_the_validated_end_when_a_header_arrives()
    {
        ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new SyncConfig { FastSync = false }))
            .AddSingleton<ISyncModeSelector>(selector)
            .Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.Genesis.TestObject;
        AddToMainChain(tree, genesis);
        Block pending = Build.A.Block.WithParent(genesis).TestObject;
        tree.SuggestBlock(pending, BlockTreeSuggestOptions.ForceDontSetAsMain);
        BlockHeader arriving = Build.A.BlockHeader.WithParent(pending.Header).TestObject;
        IDebugRpcModule debug = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        int syncChecks = 0;
        selector.Current.Returns(_ =>
        {
            // The second read is in-lock revalidation, after its deletion end has been captured.
            if (++syncChecks == 2)
                tree.Insert(arriving, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
            return SyncMode.Full;
        });

        ResultWrapper<int> result = debug.debug_deleteChainSlice(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(syncChecks, Is.EqualTo(2));
            Assert.That(tree.BestKnownNumber, Is.EqualTo(2));
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(result.Data, Is.EqualTo(1));
            Assert.That(tree.FindBlock(pending.Hash!, BlockTreeLookupOptions.None), Is.Null);
            Assert.That(tree.FindHeader(arriving.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(tree.FindLevel(2)!.HasBlockOnMainChain, Is.True, "the arriving header's marker is outside the deletion range");
            Assert.That(tree.Head!.Hash, Is.EqualTo(genesis.Hash));
        }
    }

    [Test]
    public async Task Head_reset_refuses_active_initial_sync([Values] bool byHash, [Values(SyncMode.StateNodes, SyncMode.Full)] SyncMode mode)
    {
        ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
        selector.Current.Returns(mode);
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<ISyncModeSelector>(selector)
            .Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.Genesis.TestObject;
        Block head = Build.A.Block.WithParent(genesis).TestObject;
        AddToMainChain(tree, genesis);
        AddToMainChain(tree, head);

        ResultWrapper<bool> result = ResetHead(container, genesis, byHash);

        using (Assert.EnterMultipleScope())
        {
            bool accepted = mode == SyncMode.Full;
            Assert.That(result.Data, Is.EqualTo(accepted));
            Assert.That(tree.Head!.Hash, Is.EqualTo(accepted ? genesis.Hash : head.Hash));
            Assert.That(container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes),
                Is.EqualTo((accepted ? genesis.Hash : head.Hash)!.Bytes.ToArray()));
            Assert.That(tree.FindBlock(head.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
        }
    }

    [Test]
    public async Task Chain_mutation_during_backfill_respects_pivot(
        [Values] ChainMutation mutation,
        [Values(1, 2, 3)] int target)
    {
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
        selector.Current.Returns(SyncMode.Full | SyncMode.FastHeaders);
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new SyncConfig { FastSync = false }))
            .AddSingleton<ISyncModeSelector>(selector)
            .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger)))
            .Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block[] blocks = new Block[5];
        for (int i = 0; i < blocks.Length; i++)
        {
            blocks[i] = (i == 0 ? Build.A.Block.Genesis : Build.A.Block.WithParent(blocks[i - 1])).TestObject;
            AddToMainChain(tree, blocks[i]);
        }
        tree.SyncPivot = (2, blocks[2].Hash!);
        IDebugRpcModule debug = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        bool accepted = target >= 2;
        if (mutation == ChainMutation.DeleteSlice)
        {
            ResultWrapper<int> result = debug.debug_deleteChainSlice(target + 1, force: true);
            if (accepted) Assert.That(result.Data, Is.EqualTo(4 - target));
            else
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
                    Assert.That(result.Result.Error, Is.EqualTo("Ancient backfill is running below the sync pivot; choose a startNumber above it."));
                }
            }
        }
        else
        {
            Assert.That(ResetHead(container, blocks[target], mutation == ChainMutation.ResetByHash).Data, Is.EqualTo(accepted));
            if (!accepted)
            {
                string parameter = mutation == ChainMutation.ResetByHash ? blocks[target].Hash!.ToString() : target.ToString();
                AssertCalls(() => logger.Received(1).Warn($"Cannot rewind the head to {parameter}: the sync pivot cannot follow it; rewind less deeply."));
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.Head!.Hash, Is.EqualTo(blocks[accepted ? target : 4].Hash));
            Assert.That(container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes),
                Is.EqualTo(blocks[accepted ? target : 4].Hash!.Bytes.ToArray()));
            Assert.That(tree.SyncPivot, Is.EqualTo((2UL, blocks[2].Hash!)));
            Assert.That(tree.FindBlock(blocks[2].Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
            // Not FindBlock: rewind listeners load removed blocks in the background and may briefly re-cache them across the deletion.
            Assert.That(tree.HasBlock(4, blocks[4].Hash!), Is.EqualTo(!(accepted && mutation == ChainMutation.DeleteSlice)));
        }
    }

    private static IEnumerable<TestCaseData> InitialSyncCases()
    {
        foreach (SyncMode mode in new[] { SyncMode.BeaconHeaders, SyncMode.StateNodes, SyncMode.Full | SyncMode.StateNodes, SyncMode.UpdatingPivot, SyncMode.DbLoad })
            yield return new TestCaseData(mode, 1L);
        yield return new TestCaseData(SyncMode.StateNodes, 2L);
    }

    [TestCaseSource(nameof(InitialSyncCases))]
    public async Task Delete_slice_refuses_initial_sync_modes(SyncMode mode, long start)
    {
        ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
        selector.Current.Returns(mode);
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new SyncConfig { FastSync = false }))
            .AddSingleton<ISyncModeSelector>(selector)
            .Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.Genesis.TestObject;
        AddToMainChain(tree, genesis);
        Block pending = Build.A.Block.WithParent(genesis).TestObject;
        tree.SuggestBlock(pending, BlockTreeSuggestOptions.ForceDontSetAsMain);
        tree.SyncPivot = (1, pending.Hash!);
        Block abovePivot = Build.A.Block.WithParent(pending).TestObject;
        tree.SuggestBlock(abovePivot, BlockTreeSuggestOptions.ForceDontSetAsMain);
        ResultWrapper<int> result = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create()
            .debug_deleteChainSlice(start, force: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
            Assert.That(result.Result.Error, Is.EqualTo("Initial synchronization is active; wait for it to complete before deleting chain levels."));
            Assert.That(tree.FindBlock(pending.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(tree.FindBlock(abovePivot.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(tree.SyncPivot, Is.EqualTo((1UL, pending.Hash!)));
            Assert.That(tree.Head!.Hash, Is.EqualTo(genesis.Hash));
        }
    }

    [Test]
    public async Task Delete_slice_validates_start_against_known_chain([Values(1L, 2L, long.MaxValue)] long start)
    {
        await using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.Genesis.TestObject;
        AddToMainChain(tree, genesis);
        Block pending = Build.A.Block.WithParent(genesis).TestObject;
        tree.SuggestBlock(pending, BlockTreeSuggestOptions.ForceDontSetAsMain);
        IDebugRpcModule debug = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();

        ResultWrapper<int> result = debug.debug_deleteChainSlice(start);

        using (Assert.EnterMultipleScope())
        {
            if (start == 1)
            {
                Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
                Assert.That(result.Data, Is.EqualTo(1));
            }
            else
                Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(tree.FindBlock(pending.Hash!, BlockTreeLookupOptions.None), start == 1 ? Is.Null : Is.Not.Null);
            Assert.That(tree.Head!.Hash, Is.EqualTo(genesis.Hash));
        }
    }

    [Test]
    public async Task Delete_slice_validates_range_length([Values(1L, 2L)] long start)
    {
        await using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.Genesis.TestObject;
        AddToMainChain(tree, genesis);
        BlockHeader last = Build.A.BlockHeader.WithNumber(50_002).TestObject;
        tree.Insert(last, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        Assert.That(tree.BestKnownNumber, Is.EqualTo(50_002));

        ResultWrapper<int> result = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create()
            .debug_deleteChainSlice(start);

        using (Assert.EnterMultipleScope())
        {
            if (start == 2)
            {
                Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
                Assert.That(result.Data, Is.EqualTo(1));
            }
            else
                Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(tree.FindHeader(last.Hash!, BlockTreeLookupOptions.None), start == 2 ? Is.Null : Is.Not.Null);
            Assert.That(tree.Head!.Hash, Is.EqualTo(genesis.Hash));
        }
    }

    [Test]
    public async Task Delete_slice_rejects_start_without_chain([Values(-1L, 0L, 1L)] long start)
    {
        await using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        IDebugRpcModule debug = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        ResultWrapper<int> result = debug.debug_deleteChainSlice(start);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            if (start == 1)
                Assert.That(result.Result.Error, Is.EqualTo("startNumber must be positive and cannot exceed the known chain high-water mark (0)."));
        }
    }

    [Test]
    public async Task Delete_slice_refuses_missing_new_head_body([Values] bool throughRpc)
    {
        await using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        Block target = Build.A.Block.WithParent(genesis).TestObject;
        Block head = Build.A.Block.WithParent(target).TestObject;
        foreach (Block block in new[] { genesis, target, head }) AddToMainChain(tree, block);
        container.Resolve<IBlockStore>().Delete(target.Number, target.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.FindBlock(target.Hash!, BlockTreeLookupOptions.None), Is.Null);
            Assert.That(container.Resolve<IWorldStateManager>().GlobalWorldState.HasRoot(target.Header), Is.True);
            Assert.That(container.Resolve<IWorldStateManager>().GlobalStateReader.HasStateForBlock(target.Header), Is.True);
        }

        if (throughRpc)
        {
            ResultWrapper<int> result = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create()
                .debug_deleteChainSlice(2, force: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
                Assert.That(result.Result.Error, Is.EqualTo("The new head body or state is unavailable for block processing."));
            }
        }
        else
            Assert.That(() => tree.DeleteChainSlice(2, force: true), Throws.InvalidOperationException
                .With.Message.EqualTo("The replacement head block is unavailable."));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.Head!.Hash, Is.EqualTo(head.Hash));
            Assert.That(tree.FindBlock(head.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(tree.FindLevel(2), Is.Not.Null);
            Assert.That(container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes), Is.EqualTo(head.Hash!.Bytes.ToArray()));
        }
    }

    [Test]
    public async Task Refused_mutation_does_not_interrupt_canonical_updates(
        [Values] ChainMutation mutation,
        [Values(ProcessingState.Running, ProcessingState.PausedExecuting, ProcessingState.PausedQueued)] ProcessingState processingState)
    {
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        await using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule())
            .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger))).Build();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        Block head = Build.A.Block.WithParent(genesis).TestObject;
        Block next = Build.A.Block.WithParent(head).TestObject;
        AddToMainChain(tree, genesis);
        AddToMainChain(tree, head);
        tree.SuggestBlock(next);
        IDebugRpcModule debug = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        if (processingState != ProcessingState.Running) container.Resolve<IBlockProcessingPauseControl>().Pause();
        container.Resolve<BlockProcessingTracker>().IsProcessingBlock = processingState == ProcessingState.PausedExecuting;
        if (processingState == ProcessingState.PausedQueued)
            await container.Resolve<IBlockProcessingQueue>().Enqueue(head, ProcessingOptions.None);
        const string refusalWarning = "Cannot mutate the chain: pause block processing and wait for it to drain.";
        TaskCompletionSource refusing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim releaseRefusal = new();
        logger.When(x => x.Warn(refusalWarning))
            .Do(_ =>
            {
                refusing.SetResult();
                if (!releaseRefusal.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("refusal was not released");
            });
        Task<int> request = Task.Run(() => MutateChain(debug, genesis, mutation));
        bool updated = false;
        Exception? assertionFailure = null;
        try
        {
            try
            {
                await refusing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException($"Did not observe the expected refusal warning: {refusalWarning}", exception);
            }
            updated = tree.TryUpdateMainChain(next.Header, true, true, next);
        }
        catch (Exception exception)
        {
            assertionFailure = exception;
        }
        finally
        {
            releaseRefusal.Set();
            container.Resolve<BlockProcessingTracker>().IsProcessingBlock = false;
        }
        await DrainWorkers(request, assertionFailure);
        int result = await request;
        using (Assert.EnterMultipleScope())
        {
            AssertCalls(() => logger.Received(1).Warn(refusalWarning));
            Assert.That(updated, Is.True, "an ineligible request must not acquire maintenance and interrupt a live canonical update");
            Assert.That(result, Is.EqualTo(mutation == ChainMutation.DeleteSlice ? ErrorCodes.ResourceUnavailable : 0));
            Assert.That(tree.Head!.Hash, Is.EqualTo(next.Hash));
            Assert.That(container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes), Is.EqualTo(next.Hash!.Bytes.ToArray()));
        }
    }

    [Test]
    public async Task Chain_mutation_requires_paused_and_drained_processing(
        [Values] ChainMutation mutation, [Values] ProcessingState processingState)
    {
        await using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        Block head = Build.A.Block.WithParent(genesis).TestObject;
        AddToMainChain(tree, genesis);
        AddToMainChain(tree, head);
        IBlockProcessingPauseControl pause = container.Resolve<IBlockProcessingPauseControl>();
        if (processingState != ProcessingState.Running) pause.Pause();
        container.Resolve<BlockProcessingTracker>().IsProcessingBlock = processingState == ProcessingState.PausedExecuting;
        if (processingState == ProcessingState.PausedQueued)
            await container.Resolve<IBlockProcessingQueue>().Enqueue(head, ProcessingOptions.None);
        IDebugRpcModule debug = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();

        int result = MutateChain(debug, genesis, mutation);

        bool accepted = processingState == ProcessingState.PausedIdle;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(accepted ? 1 : mutation == ChainMutation.DeleteSlice ? ErrorCodes.ResourceUnavailable : 0));
            Assert.That(tree.Head!.Hash, Is.EqualTo(accepted ? genesis.Hash : head.Hash));
            Assert.That(container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes),
                Is.EqualTo((accepted ? genesis : head).Hash!.Bytes.ToArray()));
        }
        if (!accepted && processingState != ProcessingState.PausedQueued)
        {
            container.Resolve<BlockProcessingTracker>().IsProcessingBlock = false;
            pause.Pause();
            Assert.That(MutateChain(debug, genesis, mutation), Is.EqualTo(1), "retry must succeed after processing becomes paused and idle");
        }
    }

    [TestCase("latest", 2UL)]
    [TestCase("safe", 1UL)]
    [TestCase("finalized", 0UL)]
    [TestCase("hash", 1UL)]
    public async Task SetHead_resolves_tags_and_hashes(string parameter, ulong expectedNumber)
    {
        await using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        Block safe = Build.A.Block.WithParent(genesis).TestObject;
        Block head = Build.A.Block.WithParent(safe).TestObject;
        foreach (Block block in new[] { genesis, safe, head }) AddToMainChain(tree, block);
        tree.ForkChoiceUpdated(genesis.Hash, safe.Hash);
        IDebugRpcModule debug = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();

        string response = await RpcTest.TestSerializedRequest(debug, "debug_setHead", parameter == "hash" ? safe.Hash!.ToString() : parameter);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":true,\"id\":67}"));
            Assert.That(tree.Head!.Number, Is.EqualTo(expectedNumber));
        }
    }

    public enum TrieRetention { Pruned, AtBoundary, Archive }

    [Test]
    public async Task Head_reset_respects_trie_retention([Values] TrieRetention retention, [Values] bool byHash)
    {
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(
                new FlatDbConfig { Enabled = false },
                new InitConfig { StateDbKeyScheme = INodeStorage.KeyScheme.HalfPath },
                new SyncConfig { TrieHealing = false, SnapServingEnabled = false },
                new PruningConfig { Mode = retention == TrieRetention.Archive ? PruningMode.None : PruningMode.Memory, PruningBoundary = 64 }))
            .Build();
        IWorldState worldState = container.Resolve<IMainProcessingContext>().WorldState;
        IWorldStateManager manager = container.Resolve<IWorldStateManager>();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        Block head = Build.A.Block.WithNumber(0).TestObject;
        AddToMainChain(blockTree, head);
        Block target = head;
        int targetNumber = retention == TrieRetention.AtBoundary ? 2 : 1;
        for (int i = 1; i <= 66; i++)
        {
            using (worldState.BeginScope(head.Header))
            {
                if (i == 1) worldState.CreateAccount(TestItem.AddressA, 1);
                worldState.Set(new StorageCell(TestItem.AddressA, 0), (UInt256)(i + 6));
                worldState.Commit(Frontier.Instance);
                worldState.CommitTree((ulong)i);
                head = Build.A.Block.WithParent(head).WithStateRoot(worldState.StateRoot).TestObject;
            }
            AddToMainChain(blockTree, head);
            if (i == targetNumber) target = head;
        }
        manager.FlushCache(CancellationToken.None);
        TrieStore trieStore = (TrieStore)container.Resolve<MainPruningTrieStoreFactory>().PruningTrieStore;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trieStore.LastPersistedBlockNumber, Is.EqualTo(66));
            Assert.That(trieStore.HasRoot(target.StateRoot!), Is.True, "root presence alone does not enforce retention");
        }
        ResultWrapper<bool> result = ResetHead(container, target, byHash);

        bool accepted = retention != TrieRetention.Pruned;
        Hash256 expectedHead = (accepted ? target : head).Hash!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(result.Data, Is.EqualTo(accepted));
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(expectedHead));
            Assert.That(blockTree.BestSuggestedHeader!.Hash, Is.EqualTo(expectedHead));
            Assert.That(blockTree.IsMainChain(head.Header), Is.EqualTo(!accepted));
            Assert.That(container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes), Is.EqualTo(expectedHead.Bytes.ToArray()));
        }
        manager.GlobalStateReader.GetStorage(blockTree.Head!.Header, TestItem.AddressA, 0, out UInt256 stored);
        Assert.That(stored, Is.EqualTo((UInt256)(accepted ? targetNumber + 6 : 72)));
    }

    [Test]
    public async Task Head_reset_accepts_live_snapshot_with_history_enabled([Values] bool byHash)
    {
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new FlatDbConfig { Enabled = true, HistoryEnabled = true, Layout = FlatLayout.Flat }))
            .Build();
        IWorldState state = container.Resolve<IMainProcessingContext>().WorldState;
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            state.Commit(Frontier.Instance);
            state.CommitTree(0);
        }
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        AddToMainChain(blockTree, genesis);
        Block target;
        using (state.BeginScope(genesis.Header))
        {
            state.CreateAccount(TestItem.AddressA, 1);
            state.Commit(Frontier.Instance);
            state.CommitTree(1);
            target = Build.A.Block.WithParent(genesis).WithStateRoot(state.StateRoot).TestObject;
        }
        AddToMainChain(blockTree, target);
        Block head;
        using (state.BeginScope(target.Header))
        {
            state.AddToBalance(TestItem.AddressA, 1, Frontier.Instance);
            state.Commit(Frontier.Instance);
            state.CommitTree(2);
            head = Build.A.Block.WithParent(target).WithStateRoot(state.StateRoot).TestObject;
        }
        AddToMainChain(blockTree, head);
        ResultWrapper<bool> result = ResetHead(container, target, byHash);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data, Is.True);
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(target.Hash));
            Assert.That(container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes), Is.EqualTo(target.Hash!.Bytes.ToArray()));
            Assert.That(container.Resolve<IWorldStateManager>().GlobalWorldState.HasRoot(head.Header), Is.False, "abandoned snapshot is removed");
        }
        Block replacement;
        using (state.BeginScope(target.Header))
        {
            Assert.That(state.GetBalance(TestItem.AddressA), Is.EqualTo((UInt256)1));
            state.AddToBalance(TestItem.AddressA, 2, Frontier.Instance);
            state.Commit(Frontier.Instance);
            state.CommitTree(2);
            replacement = Build.A.Block.WithParent(target).WithStateRoot(state.StateRoot).TestObject;
        }
        IStateReader reader = container.Resolve<IWorldStateManager>().GlobalStateReader;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.TryGetAccount(replacement.Header, TestItem.AddressA, out AccountStruct account), Is.True);
            Assert.That(account.Balance, Is.EqualTo((UInt256)3));
        }
    }

    [TestCase("debug_setHead", "0x42")]
    [TestCase("debug_setHead", "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [TestCase("debug_resetHead", "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Head_reset_unknown_target_returns_false_without_changing_head(string method, string parameter)
    {
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger)))
            .Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        Block head = Build.A.Block.WithNumber(0).TestObject;
        AddToMainChain(blockTree, head);
        IDebugRpcModule debug = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();

        string response = await RpcTest.TestSerializedRequest(debug, method, parameter);

        using (Assert.EnterMultipleScope())
        {
            string expectedTarget = parameter == "0x42" ? "66" : parameter;
            AssertCalls(() => logger.Received(1).Warn($"Cannot rewind the head to {expectedTarget}: block is unknown."));
            Assert.That(response, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":false,\"id\":67}"));
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(head.Hash));
            Assert.That(container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes), Is.EqualTo(head.Hash!.Bytes.ToArray()));
        }
    }

    public enum ChainMutation { ResetByHash, ResetByNumber, DeleteSlice }

    [Test]
    public async Task Chain_mutation_refuses_overlap_across_modules(
        [Values] ChainMutation firstMutation, [Values] ChainMutation secondMutation, [Values] bool mutationThrows)
    {
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        ObservedPersistenceManager? persistence = null;
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new FlatDbConfig { Enabled = true }))
            .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger)))
            .AddDecorator<IPersistenceManager>((_, inner) => persistence = new ObservedPersistenceManager(inner))
            .Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        IWorldState state = container.Resolve<IMainProcessingContext>().WorldState;
        Block[] blocks = new Block[3];
        for (int i = 0; i < blocks.Length; i++)
        {
            BlockHeader? parent = i == 0 ? IWorldState.PreGenesis : blocks[i - 1].Header;
            using (state.BeginScope(parent))
            {
                if (i == 0) state.CreateAccount(TestItem.AddressA, 1);
                else state.AddToBalance(TestItem.AddressA, 1, Frontier.Instance);
                state.Commit(Frontier.Instance);
                state.CommitTree((ulong)i);
                blocks[i] = (i == 0 ? Build.A.Block.WithNumber(0) : Build.A.Block.WithParent(blocks[i - 1]))
                    .WithStateRoot(state.StateRoot).TestObject;
            }
            AddToMainChain(blockTree, blocks[i]);
        }
        IRpcModuleFactory<IDebugRpcModule> factory = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>();
        IDebugRpcModule first = factory.Create();
        await using ILifetimeScope wrappedScope = container.BeginLifetimeScope(builder => builder
            .AddSingleton<IBlockTree>(new BlockTreeOverlay(blockTree.AsReadOnly(), blockTree))
            .AddScoped<IRpcModuleFactory<IDebugRpcModule>, DebugModuleFactory>());
        IDebugRpcModule second = wrappedScope.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        // Explicit rendezvous holds the mutation open; timeouts only prevent a hung test.
        TaskCompletionSource mutationEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim releaseMutation = new();
        InvalidOperationException injectedFailure = new("mutation failure");
        int cleanupCalls = 0;
        void BlockFirstMutation()
        {
            mutationEntered.SetResult();
            if (!releaseMutation.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("mutation was not released");
            if (mutationThrows) throw injectedFailure;
        }
        persistence!.BeforeDrop = () =>
        {
            if (Interlocked.Increment(ref cleanupCalls) == 1 && firstMutation != ChainMutation.DeleteSlice)
                BlockFirstMutation();
        };
        if (firstMutation == ChainMutation.DeleteSlice)
            blockTree.NewHeadBlock += (_, args) =>
            {
                if (args.Block.Hash == blocks[1].Hash) BlockFirstMutation();
            };
        Task<(int? Result, Exception? Failure)> firstTask = Task.Run<(int?, Exception?)>(() =>
        {
            try
            {
                return (MutateChain(first, blocks[1], firstMutation), null);
            }
            catch (Exception exception)
            {
                return (null, exception);
            }
        });
        int? overlappingResult = null;
        int callsWhileBlocked = 0;
        Hash256? headWhileBlocked = null;
        byte[]? persistedHeadWhileBlocked = null;
        bool targetRetained = false;
        IAdminRpcModule admin = container.Resolve<IRpcModuleFactory<IAdminRpcModule>>().Create();
        TaskCompletionSource<(bool Result, Exception? Failure)> resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread resumeThread = new(() =>
        {
            try { resumed.SetResult((admin.admin_resumeBlockProcessing().Data, null)); }
            catch (Exception exception) { resumed.SetResult((false, exception)); }
        })
        { IsBackground = true };
        Exception? assertionFailure = null;
        try
        {
            await mutationEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            overlappingResult = MutateChain(second, blocks[0], secondMutation);
            Assert.That(blockTree.TryUpdateMainChain(blocks[2].Header, true, true, blocks[2]), Is.False,
                "forkchoice and downloader writes must not move the head during maintenance");
            Assert.That(() => blockTree.DeleteChainSlice(1, force: true), Throws.InvalidOperationException,
                "direct tree deletion must report maintenance refusal without deleting levels");
            string refusal = secondMutation == ChainMutation.DeleteSlice
                ? "Cannot delete the chain slice from 1: chain mutation contention or overlapping maintenance; retry the request."
                : $"Cannot rewind the head to {(secondMutation == ChainMutation.ResetByHash ? blocks[0].Hash!.ToString() : "0")}: chain mutation contention or overlapping maintenance; retry the request.";
            AssertCalls(() => logger.Received().Warn(refusal));
            await using (IContainer independent = new ContainerBuilder().AddModule(new TestNethermindModule()).Build())
            {
                independent.Resolve<IBlockProcessingPauseControl>().Pause();
                IBlockTree independentTree = independent.Resolve<IBlockTree>();
                Block genesis = Build.A.Block.WithNumber(0).TestObject;
                AddToMainChain(independentTree, genesis);
                Assert.That(ResetHead(independent, genesis, byHash: true).Data, Is.True,
                    "maintenance on another node must remain independent");
            }
            callsWhileBlocked = Volatile.Read(ref cleanupCalls);
            headWhileBlocked = blockTree.Head?.Hash;
            persistedHeadWhileBlocked = container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes);
            targetRetained = blockTree.FindBlock(blocks[1].Hash!, BlockTreeLookupOptions.None) is not null;
            resumeThread.Start();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(SpinWait.SpinUntil(() => resumed.Task.IsCompleted ||
                    (resumeThread.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(10)), Is.True);
                Assert.That(resumed.Task.IsCompleted, Is.False, "admin resume must wait for state cleanup");
                Assert.That(container.Resolve<IBlockProcessingPauseControl>().IsPaused, Is.True);
            }
        }
        catch (Exception exception)
        {
            assertionFailure = exception;
        }
        finally
        {
            releaseMutation.Set();
        }
        Task workers = (resumeThread.ThreadState & ThreadState.Unstarted) == 0
            ? Task.WhenAll(firstTask, resumed.Task)
            : firstTask;
        await DrainWorkers(workers, assertionFailure);
        (int? Result, Exception? Failure) firstOutcome = await firstTask;
        (bool resumeResult, Exception? resumeFailure) = await resumed.Task;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumeFailure, Is.Null);
            Assert.That(resumeResult, Is.True);
        }
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        int retryResult = MutateChain(second, blocks[0], secondMutation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(overlappingResult, Is.EqualTo(secondMutation == ChainMutation.DeleteSlice ? ErrorCodes.ResourceUnavailable : 0));
            Assert.That(callsWhileBlocked, Is.EqualTo(firstMutation == ChainMutation.DeleteSlice ? 0 : 1));
            Assert.That(headWhileBlocked, Is.EqualTo(blocks[1].Hash));
            Assert.That(persistedHeadWhileBlocked, Is.EqualTo(blocks[1].Hash!.Bytes.ToArray()));
            Assert.That(targetRetained, Is.True, "an overlapping deletion must not remove the reset target");
            Assert.That(firstOutcome.Failure, mutationThrows ? Is.SameAs(injectedFailure) : Is.Null);
            Assert.That(firstOutcome.Result, Is.EqualTo(mutationThrows ? (int?)null : 1));
            int expectedRetry = secondMutation == ChainMutation.DeleteSlice && firstMutation != ChainMutation.DeleteSlice ? 2 : 1;
            Assert.That(retryResult, Is.EqualTo(expectedRetry), "the gate must be released after success or failure");
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(blocks[0].Hash));
            Assert.That(container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes), Is.EqualTo(blocks[0].Hash!.Bytes.ToArray()));
        }
    }

    private static async Task DrainWorkers(Task workers, Exception? assertionFailure)
    {
        try
        {
            await workers.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception cleanupFailure) when (assertionFailure is not null)
        {
            throw new AggregateException(assertionFailure, cleanupFailure);
        }
        if (assertionFailure is not null) ExceptionDispatchInfo.Capture(assertionFailure).Throw();
    }

    private sealed class ObservedPersistenceManager(IPersistenceManager inner) : IPersistenceManager
    {
        public Action? BeforeDrop { get; set; }
        public State.Flat.Persistence.IPersistence.IPersistenceReader LeaseReader(State.Flat.Persistence.ReaderFlags flags = State.Flat.Persistence.ReaderFlags.None) => inner.LeaseReader(flags);
        public StateId GetCurrentPersistedStateId() => inner.GetCurrentPersistedStateId();
        public Task AddToPersistence(StateId latestSnapshot) => inner.AddToPersistence(latestSnapshot);
        public StateId FlushToPersistence(CancellationToken cancellationToken) => inner.FlushToPersistence(cancellationToken);
        public int PersistInMemoryTailForShutdown(CancellationToken cancellationToken) => inner.PersistInMemoryTailForShutdown(cancellationToken);
        public int CompactReloadedSnapshots(CancellationToken cancellationToken) => inner.CompactReloadedSnapshots(cancellationToken);
        public void ResetPersistedStateId() => inner.ResetPersistedStateId();
        public void DropStateNotReachableFrom(in StateId head)
        {
            BeforeDrop?.Invoke();
            inner.DropStateNotReachableFrom(head);
        }
        public bool TryWriteOnPersistedState(in StateId expected, Action<State.Flat.Persistence.IPersistence.IWriteBatch> write) =>
            inner.TryWriteOnPersistedState(expected, write);
    }

    private static int MutateChain(IDebugRpcModule debug, Block target, ChainMutation mutation) => mutation switch
    {
        ChainMutation.ResetByHash => debug.debug_resetHead(target.Hash!).Data ? 1 : 0,
        ChainMutation.ResetByNumber => debug.debug_setHead(new BlockParameter(target.Number)).Data ? 1 : 0,
        _ => DeleteSlice(debug, target),
    };

    private static int DeleteSlice(IDebugRpcModule debug, Block target)
    {
        ResultWrapper<int> result = debug.debug_deleteChainSlice((long)target.Number + 1, force: true);
        return result.Result.ResultType == ResultType.Success ? result.Data : result.ErrorCode;
    }

    private static void AssertCalls(Action assertion) => Assert.That(assertion, Throws.Nothing);

    private static ResultWrapper<bool> ResetHead(IContainer container, Block target, bool byHash)
    {
        IDebugRpcModule debug = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        return ResetHead(debug, target, byHash);
    }

    private static ResultWrapper<bool> ResetHead(IDebugRpcModule debug, Block target, bool byHash) => byHash
        ? debug.debug_resetHead(target.Hash!)
        : debug.debug_setHead(new BlockParameter(target.Number));

    private static void AddToMainChain(IBlockTree blockTree, Block block)
    {
        blockTree.SuggestBlock(block);
        blockTree.TryUpdateMainChain(block.Header, wereProcessed: true, forceUpdateHeadBlock: true, block);
    }

    public enum UnavailableState { Missing, Historical, RestrictedHistorical }

    [Test]
    public async Task Head_reset_refuses_state_unavailable_for_processing([Values] UnavailableState state, [Values] bool byHash)
    {
        IPersistenceManager persistence = Substitute.For<IPersistenceManager>();
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new FlatDbConfig
            {
                Enabled = true,
                HistoryEnabled = true,
                HistoryRetention = HistoryRetentionMode.Rolling,
                HistoryRetentionBlocks = 1,
                Layout = FlatLayout.Flat,
                HistorySliceAddresses = TestItem.AddressA.ToString()
            }))
            .AddSingleton(persistence)
            .Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        Block target = Build.A.Block.WithParent(genesis).WithStateRoot(TestItem.KeccakB).TestObject;
        Block head = Build.A.Block.WithParent(target).WithStateRoot(TestItem.KeccakA).TestObject;
        foreach (Block block in new[] { genesis, target, head })
        {
            AddToMainChain(blockTree, block);
        }
        persistence.GetCurrentPersistedStateId().Returns(new StateId(head.Header));
        HistoryAvailability availability = container.Resolve<HistoryAvailability>();
        byte format = container.Resolve<HistoryRowFormat>().FormatVersion;
        IColumnsDb<FlatHistoryColumns> columns = container.Resolve<IColumnsDb<FlatHistoryColumns>>();
        if (state != UnavailableState.Missing)
        {
            using IColumnsWriteBatch<FlatHistoryColumns> batch = columns.StartWriteBatch();
            HistoryAvailability.MarkBlock(batch.GetColumnBatch(FlatHistoryColumns.AvailableBlocks), target.Number, target.StateRoot!, format);
            availability.PublishWatermark(head.Number, format);
        }
        if (state == UnavailableState.RestrictedHistorical)
        {
            availability.PublishScope(HistoryKeyLayout.ToFlatStateKey(TestItem.AddressA.ToAccountPath.Bytes), 0);
            availability.PublishGlobalFloor(head.Number);
        }
        IWorldStateManager worldState = container.Resolve<IWorldStateManager>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(worldState.GlobalStateReader.HasStateForBlock(target.Header), Is.EqualTo(state != UnavailableState.Missing), "only retained historical state is readable");
            Assert.That(worldState.GlobalWorldState.HasRoot(head.Header), Is.True, "persisted state remains writable");
        }
        ResultWrapper<bool> result = ResetHead(container, target, byHash);
        ResultWrapper<int> deletion = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create()
            .debug_deleteChainSlice((long)head.Number, force: true);
        Assert.That(deletion.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data, Is.False);
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(head.Hash));
            Assert.That(blockTree.BestSuggestedHeader!.Hash, Is.EqualTo(head.Hash));
            Assert.That(blockTree.IsMainChain(head.Header), Is.True);
            Assert.That(container.Resolve<IDbProvider>().BlockInfosDb.Get(Keccak.Zero.Bytes), Is.EqualTo(head.Hash!.Bytes.ToArray()));
            Assert.That(worldState.GlobalWorldState.HasRoot(target.Header), Is.False);
            IFlatDbManager flatDbManager = container.Resolve<IFlatDbManager>();
            Assert.That(flatDbManager.HasStateForBlock(new StateId(target.Header), ResourcePool.Usage.PostMainBlockProcessing), Is.False);
            Assert.That(flatDbManager.HasStateForBlock(new StateId(target.Header), ResourcePool.Usage.ReadOnlyProcessingEnv), Is.EqualTo(state != UnavailableState.Missing));
            AssertCalls(() => persistence.DidNotReceive().DropStateNotReachableFrom(Arg.Any<StateId>()));
        }
    }

    /// <summary>A state served from history has the block's values but not its trie, so a witness over it is refused before anything runs.</summary>
    [Test]
    public async Task Execution_witness_over_state_without_trie_is_refused_before_execution()
    {
        IPersistenceManager persistence = Substitute.For<IPersistenceManager>();
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new FlatDbConfig { Enabled = true, HistoryEnabled = true, Layout = FlatLayout.Flat }))
            .AddSingleton(persistence)
            .Build();
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        Block parent = Build.A.Block.WithParent(genesis).WithStateRoot(TestItem.KeccakB).TestObject;
        Block target = Build.A.Block.WithParent(parent).WithStateRoot(TestItem.KeccakC).TestObject;
        Block head = Build.A.Block.WithParent(target).WithStateRoot(TestItem.KeccakA).TestObject;
        foreach (Block block in new[] { genesis, parent, target, head })
        {
            AddToMainChain(blockTree, block);
        }
        persistence.GetCurrentPersistedStateId().Returns(new StateId(head.Header));
        HistoryAvailability availability = container.Resolve<HistoryAvailability>();
        byte format = container.Resolve<HistoryRowFormat>().FormatVersion;
        using (IColumnsWriteBatch<FlatHistoryColumns> batch = container.Resolve<IColumnsDb<FlatHistoryColumns>>().StartWriteBatch())
        {
            HistoryAvailability.MarkBlock(batch.GetColumnBatch(FlatHistoryColumns.AvailableBlocks), parent.Number, parent.StateRoot!, format);
            availability.PublishWatermark(head.Number, format);
        }
        Assert.That(container.Resolve<IWorldStateManager>().GlobalStateReader.HasStateForBlock(parent.Header), Is.True,
            "precondition: the parent's values are served from history");

        IDebugRpcModule debug = container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();

        Assert.That(() => debug.debug_executionWitness(new BlockParameter(target.Number)),
            Throws.TypeOf<StateNotRetainedException>().With.Message.Contains($"witness of block {target.Number}").And.Message.Contains($"trie of block {parent.Number}"));
    }

    public enum Target { Unknown, HeaderOnly, CurrentHead, Ancestor, MissingState, AboveHead, SideBranch }

    [TestCase(Target.Unknown, false)]
    [TestCase(Target.HeaderOnly, false)]
    [TestCase(Target.CurrentHead, true)]
    [TestCase(Target.Ancestor, true)]
    [TestCase(Target.MissingState, false)]
    [TestCase(Target.AboveHead, false)]
    [TestCase(Target.SideBranch, false)]
    public void UpdateHeadBlock_MovesTheLiveHeadBeforeDroppingState(Target target, bool expected)
    {
        BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(3);
        BlockTree blockTree = builder.TestObject;
        Block previousHead = blockTree.Head!;
        BlockHeader headerOnly = Build.A.BlockHeader.WithParent(previousHead.Header).TestObject;
        blockTree.SuggestHeader(headerOnly);
        BlockHeader ancestor = blockTree.FindHeader(1, BlockTreeLookupOptions.None)!;
        Block future = Build.A.Block.WithParent(previousHead).TestObject;
        Block sibling = Build.A.Block.WithParent(blockTree.FindBlock(0, BlockTreeLookupOptions.None)!).WithExtraData([0xAB]).TestObject;
        blockTree.SuggestBlock(future);
        blockTree.SuggestBlock(sibling);
        Hash256 hash = target switch
        {
            Target.Unknown => TestItem.KeccakA,
            Target.HeaderOnly => headerOnly.Hash!,
            Target.CurrentHead => previousHead.Hash!,
            Target.AboveHead => future.Hash!,
            Target.SideBranch => sibling.Hash!,
            _ => ancestor.Hash!,
        };
        IWorldStateManager worldStateManager = Substitute.For<IWorldStateManager>();
        worldStateManager.GlobalWorldState.HasRoot(Arg.Any<BlockHeader>()).Returns(target != Target.MissingState);
        worldStateManager.GlobalStateReader.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(true);
        IBlockProcessingPauseControl pauseControl = Substitute.For<IBlockProcessingPauseControl>();
        pauseControl.IsPaused.Returns(true);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.IsEmpty.Returns(true);
        TestLogger logger = new();
        ILogManager logManager = new OneLoggerLogManager(new ILogger(logger));
        DebugBridge bridge = new(
            Substitute.For<IConfigProvider>(),
            Substitute.For<IReadOnlyDbProvider>(),
            Substitute.For<IGethStyleTracer>(),
            blockTree,
            Substitute.For<IReceiptStorage>(),
            Substitute.For<IReceiptFinder>(),
            Substitute.For<IReceiptsMigration>(),
            Substitute.For<ISpecProvider>(),
            ReceiptsRootCalculator.Instance,
            Substitute.For<ISyncModeSelector>(),
            Substitute.For<IBadBlockStore>(),
            worldStateManager,
            logManager, new BlockTreeMutationLock(), pauseControl, processingQueue, new BlockProcessingTracker(),
            Substitute.For<ISyncProgressResolver>(), Substitute.For<ISyncPointers>(), Substitute.For<ITxPool>());

        List<(Hash256 CleanupTarget, Hash256? LiveHead, byte[]? PersistedHead)> cleanupHeads = [];
        worldStateManager.When(manager => manager.DropStateNotReachableFrom(Arg.Any<BlockHeader>()))
            .Do(call => cleanupHeads.Add((call.Arg<BlockHeader>().Hash!, blockTree.Head?.Hash, builder.BlockInfoDb.Get(Keccak.Zero.Bytes))));

        bool updated = bridge.UpdateHeadBlock(hash);

        BlockHeader expectedHead = expected ? blockTree.FindHeader(hash, BlockTreeLookupOptions.None)! : previousHead.Header;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated, Is.EqualTo(expected));
            foreach ((Hash256 cleanupTarget, Hash256? liveHead, byte[]? persistedHead) in cleanupHeads)
            {
                Assert.That(liveHead, Is.EqualTo(cleanupTarget), "live head must move before cleanup");
                Assert.That(persistedHead, Is.EqualTo(cleanupTarget.Bytes.ToArray()), "persisted head must move before cleanup");
            }
            if (target == Target.MissingState)
                Assert.That(logger.LogList, Does.Contain($"Cannot rewind the head to {hash}: state is unavailable for block processing."));
            Assert.That(blockTree.Head!.Hash, Is.EqualTo(expectedHead.Hash));
            // The persisted head pointer (keyed by Keccak.Zero) must follow the live head, never a rejected target.
            Assert.That(builder.BlockInfoDb.Get(Keccak.Zero.Bytes), Is.EqualTo(expectedHead.Hash!.Bytes.ToArray()));
            if (expected)
                AssertCalls(() => worldStateManager.Received(1).DropStateNotReachableFrom(Arg.Is<BlockHeader>(h => h.Hash == expectedHead.Hash)));
            else
                AssertCalls(() => worldStateManager.DidNotReceive().DropStateNotReachableFrom(Arg.Any<BlockHeader>()));
        }
    }

    private static IEnumerable<TestCaseData> RawTransactionLookupCases()
    {
        foreach (bool compactIndex in new[] { false, true })
        {
            foreach (TxType type in new[] { TxType.Legacy, TxType.EIP1559 })
            {
                for (int position = 0; position < 3; position++)
                {
                    yield return new TestCaseData(RawTransactionLookup.Present, position, compactIndex, type);
                    yield return new TestCaseData(RawTransactionLookup.ReceiptsRemoved, position, compactIndex, type);
                }
            }

            yield return new TestCaseData(RawTransactionLookup.Unindexed, 0, compactIndex, TxType.Legacy);
            yield return new TestCaseData(RawTransactionLookup.Mismatched, 0, compactIndex, TxType.Legacy);
            yield return new TestCaseData(RawTransactionLookup.Pending, 0, compactIndex, TxType.Legacy);
        }
    }

    // A chain can commit to receipts in a form the default root rule does not reproduce (XDC's typed sign
    // transactions), so inserted receipts must be checked with the registered calculator.
    [Test]
    public void InsertReceipts_checks_the_root_with_the_injected_calculator([Values] bool calculatorAccepts)
    {
        Block block = Build.A.Block.WithReceiptsRoot(TestItem.KeccakA).TestObject;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
        IReceiptStorage receiptStorage = Substitute.For<IReceiptStorage>();
        IReceiptsRootCalculator calculator = Substitute.For<IReceiptsRootCalculator>();
        calculator.GetReceiptsRoot(Arg.Any<TxReceipt[]>(), Arg.Any<IReceiptSpec>(), TestItem.KeccakA)
            .Returns(calculatorAccepts ? TestItem.KeccakA : TestItem.KeccakB);
        TxReceipt[] receipts = [Build.A.Receipt.TestObject];
        DebugBridge bridge = new(
            Substitute.For<IConfigProvider>(),
            Substitute.For<IReadOnlyDbProvider>(),
            Substitute.For<IGethStyleTracer>(),
            blockTree,
            receiptStorage,
            Substitute.For<IReceiptFinder>(),
            Substitute.For<IReceiptsMigration>(),
            Substitute.For<ISpecProvider>(),
            calculator,
            Substitute.For<ISyncModeSelector>(),
            Substitute.For<IBadBlockStore>(),
            Substitute.For<IWorldStateManager>(),
            LimboLogs.Instance, new BlockTreeMutationLock(), Substitute.For<IBlockProcessingPauseControl>(),
            Substitute.For<IBlockProcessingQueue>(), new BlockProcessingTracker(),
            Substitute.For<ISyncProgressResolver>(), Substitute.For<ISyncPointers>(), Substitute.For<ITxPool>());

        if (calculatorAccepts)
        {
            bridge.InsertReceipts(new BlockParameter(block.Number), receipts);
            receiptStorage.ReceivedWithAnyArgs(1).Insert(default!, default, ensureCanonical: false);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => bridge.InsertReceipts(new BlockParameter(block.Number), receipts));
            Assert.That(receiptStorage.ReceivedCalls(), Is.Empty);
        }
    }

    // A block selected by hash may be off the main chain, where its transactions are not to be indexed as canonical.
    [Test]
    public void InsertReceipts_indexes_the_transactions_only_of_a_main_chain_block([Values] bool onMainChain)
    {
        Block block = Build.A.Block.WithReceiptsRoot(TestItem.KeccakA).TestObject;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
        blockTree.IsMainChain(block.Header).Returns(onMainChain);
        IReceiptStorage receiptStorage = Substitute.For<IReceiptStorage>();
        IReceiptsRootCalculator calculator = Substitute.For<IReceiptsRootCalculator>();
        calculator.GetReceiptsRoot(Arg.Any<TxReceipt[]>(), Arg.Any<IReceiptSpec>(), TestItem.KeccakA).Returns(TestItem.KeccakA);
        TxReceipt[] receipts = [Build.A.Receipt.TestObject];
        DebugBridge bridge = new(
            Substitute.For<IConfigProvider>(),
            Substitute.For<IReadOnlyDbProvider>(),
            Substitute.For<IGethStyleTracer>(),
            blockTree,
            receiptStorage,
            Substitute.For<IReceiptFinder>(),
            Substitute.For<IReceiptsMigration>(),
            Substitute.For<ISpecProvider>(),
            calculator,
            Substitute.For<ISyncModeSelector>(),
            Substitute.For<IBadBlockStore>(),
            Substitute.For<IWorldStateManager>(),
            LimboLogs.Instance, new BlockTreeMutationLock(), Substitute.For<IBlockProcessingPauseControl>(),
            Substitute.For<IBlockProcessingQueue>(), new BlockProcessingTracker(),
            Substitute.For<ISyncProgressResolver>(), Substitute.For<ISyncPointers>(), Substitute.For<ITxPool>());

        bridge.InsertReceipts(new BlockParameter(block.Hash!), receipts);

        receiptStorage.Received(1).Insert(block, receipts, onMainChain);
    }
}
