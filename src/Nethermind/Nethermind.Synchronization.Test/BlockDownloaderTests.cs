// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.Visitors;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Evm;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State.Proofs;
using Nethermind.Stats.Model;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Synchronization.Blocks;
using Nethermind.Synchronization.Peers;
using NSubstitute;
using NUnit.Framework;
using BlockTree = Nethermind.Blockchain.BlockTree;
using Autofac;
using Humanizer;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core.Events;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Utils;
using Nethermind.Merge.Plugin;
using Nethermind.Stats;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using NonBlocking;
using NSubstitute.ExceptionExtensions;
using IContainer = Autofac.IContainer;

using Nethermind.Merge.Plugin.InvalidChainTracker;
using Nethermind.Merge.Plugin.Synchronization;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.Test.ParallelSync;
using Nethermind.Synchronization.Test.Mocks;


namespace Nethermind.Synchronization.Test;

[Parallelizable(ParallelScope.All)]
public partial class BlockDownloaderTests
{
    private const int FullBatch = 24;
    private const ulong SyncBatchSizeMax = 128;

    [TestCase(1UL, false, 0UL)]
    [TestCase(32UL, false, 0UL)]
    [TestCase(32UL, true, 0UL)]
    [TestCase(1UL, true, 0UL)]
    [TestCase(2UL, true, 0UL)]
    [TestCase(3UL, true, 0UL)]
    [TestCase(32UL, true, 0UL)]
    [TestCase(SyncBatchSizeMax * 8, true, 0UL)]
    [TestCase(SyncBatchSizeMax * 8, false, 0UL)]
    [TestCase(1UL, false, 32UL)]
    [TestCase(32UL, false, 32UL)]
    [TestCase(32UL, true, 32UL)]
    [TestCase(1UL, true, 32UL)]
    [TestCase(2UL, true, 32UL)]
    [TestCase(3UL, true, 32UL)]
    [TestCase(32UL, true, 32UL)]
    [TestCase(SyncBatchSizeMax * 8, true, 32UL)]
    [TestCase(SyncBatchSizeMax * 8, false, 32UL)]
    public async Task Happy_path(ulong headNumber, bool enableFastSync, ulong fastSynclag)
    {
        await using IContainer node = CreateNode(configProvider: new ConfigProvider(new SyncConfig()
        {
            FastSync = enableFastSync,
            SnapSync = enableFastSync,
            StateMinDistanceFromHead = fastSynclag
        }));
        Context ctx = node.Resolve<Context>();
        bool withReceipts = enableFastSync;
        Response responseOptions = Response.AllCorrect;
        if (enableFastSync)
        {
            responseOptions |= Response.WithTransactions;
        }

        // normally chain length should be head number + 1 so here we setup a slightly shorter chain which
        // will only be fixed slightly later
        ulong chainLength = headNumber + 1;
        SyncPeerMock syncPeer = new(chainLength, withReceipts, responseOptions);

        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);

        ulong effectiveHead = headNumber.SaturatingSub(fastSynclag);
        if (enableFastSync)
        {
            await ctx.FastSyncUntilNoRequest(peerInfo);
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(effectiveHead));
        }

        syncPeer.ExtendTree(chainLength * 2);
        await ctx.FullSyncUntilNoRequest(peerInfo);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(peerInfo.HeadNumber));
            // full sync does not set main chain, but triggers it processing which eventually set main chain
            Assert.That(ctx.BlockTree.IsMainChain(ctx.BlockTree.BestSuggestedHeader!.Hash!), Is.EqualTo(false));
        }

        if (enableFastSync)
        {
            int receiptCount = 0;
            for (ulong i = 0; i < effectiveHead; i++)
            {
                if (i % 3 == 0)
                {
                    receiptCount += 2;
                }
            }

            Assert.That(ctx.ReceiptCount, Is.EqualTo(withReceipts ? receiptCount : 0));
        }
    }

    [Test]
    public async Task BlockDownloader_uses_non_blocking_suggestions_only_for_processing()
    {
        await using IContainer node = CreateNode(configProvider: new ConfigProvider(new SyncConfig
        {
            FastSync = true,
            SnapSync = true,
            StateMinDistanceFromHead = 2
        }));
        Context ctx = node.Resolve<Context>();
        SuggestedStateRoots suggestedStateRoots = node.Resolve<SuggestedStateRoots>();
        SyncPeerMock syncPeer = new(8, true, Response.AllCorrect | Response.WithTransactions);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);

        await ctx.FastSyncUntilNoRequest(peerInfo);

        // The state arrives while bodies downloaded for insertion are still buffered without their receipts.
        syncPeer.ExtendTree(16);
        await ctx.HandleFastSyncOneRequest(peerInfo);
        int insertedReceipts = ctx.ReceiptCount;
        await ctx.FullSyncUntilNoRequest(peerInfo);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(peerInfo.HeadNumber));
            Assert.That(ctx.ReceiptCount, Is.EqualTo(insertedReceipts), "the buffered blocks must be processed, not inserted");
        }
        Assert.That(suggestedStateRoots.SuggestedOptions.Any(options => options == BlockTreeSuggestOptions.None), Is.True,
            "fast-sync suggestions must not opt into asynchronous processing");
        BlockTreeSuggestOptions[] processingOptions = suggestedStateRoots.SuggestedOptions
            .Where(options => options.ContainsFlag(BlockTreeSuggestOptions.ShouldProcess))
            .ToArray();
        Assert.That(processingOptions, Is.Not.Empty, "the test must observe at least one processing suggestion");
        Assert.That(processingOptions.All(options => options.ContainsFlag(BlockTreeSuggestOptions.NonBlockingProcessing)), Is.True,
            "processing suggestions must opt into asynchronous processing");
    }

    [Test]
    public async Task Dispatches_ready_cached_tail_before_requesting_new_headers()
    {
        await using IContainer node = CreateNode();
        Context ctx = node.Resolve<Context>();
        List<ulong> suggestedNumbers = [];
        TaskCompletionSource<object?> allBodiesSuggested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.BlockTree.NewBestSuggestedBlock += (_, args) =>
        {
            suggestedNumbers.Add(args.Block.Number);
            if (suggestedNumbers.Count == 128) allBodiesSuggested.TrySetResult(null);
        };

        PeerInfo originalPeer = new(Substitute.For<ISyncPeer>());
        ISyncPeer originalSyncPeer = originalPeer.SyncPeer;
        originalSyncPeer.IsInitialized.Returns(true);
        originalSyncPeer.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));
        originalSyncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        originalSyncPeer.HeadHash.Returns(TestItem.KeccakA);
        originalSyncPeer.HeadNumber.Returns(1000UL);

        PeerInfo preferredPeer = new(Substitute.For<ISyncPeer>());
        ISyncPeer preferredSyncPeer = preferredPeer.SyncPeer;
        preferredSyncPeer.IsInitialized.Returns(true);
        preferredSyncPeer.Node.Returns(new Node(TestItem.PublicKeyB, "127.0.0.2", 30303));
        preferredSyncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        preferredSyncPeer.HeadHash.Returns(TestItem.KeccakB);
        preferredSyncPeer.HeadNumber.Returns(1001UL);

        ctx.PeerPool.GetPeer(originalSyncPeer.Node).Returns(originalPeer);
        ctx.PeerPool.GetPeer(preferredSyncPeer.Node).Returns(preferredPeer);
        int allocations = 0;
        ctx.PeerPool.Allocate(Arg.Any<IPeerAllocationStrategy>(), Arg.Any<AllocationContexts>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                PeerInfo peer = Interlocked.Increment(ref allocations) == 1 ? originalPeer : preferredPeer;
                SyncPeerAllocation allocation = new(AllocationContexts.ForwardHeader, null);
                allocation.AllocatePeer(peer);
                return Task.FromResult(allocation);
            });

        TaskCompletionSource<object?> preferredHeaderRequestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<IOwnedReadOnlyList<BlockHeader>?> blockedHeaderResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ulong> blockedHeaderStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        preferredSyncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                preferredHeaderRequestStarted.TrySetResult(null);
                blockedHeaderStart.TrySetResult(callInfo.ArgAt<ulong>(0));
                return blockedHeaderResponse.Task;
            });
        originalSyncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ulong start = callInfo.ArgAt<ulong>(0);
                int count = Math.Min(callInfo.ArgAt<int>(1), (int)(129 - start));
                return ctx.ResponseBuilder.BuildHeaderResponse(start, count, Response.AllCorrect | Response.WithTransactions);
            });

        BlocksRequest firstRequest = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest()
            ?? throw new AssertionException("The initial body request was not prepared.");
        Assert.That(firstRequest.BodiesRequests, Has.Count.EqualTo(128));

        firstRequest.OwnedBodies = await ctx.ResponseBuilder.BuildBlocksResponse(
            firstRequest.BodiesRequests.Select(static header => header.Hash!).ToArray(),
            Response.AllCorrect | Response.WithTransactions);

        Assert.That(ctx.ForwardSyncFeedComponent.Feed.HandleResponse(firstRequest, originalPeer), Is.EqualTo(SyncResponseHandlingResult.OK));

        Task<BlocksRequest> followUpTask = ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        try
        {
            Task firstProgress = await Task.WhenAny(allBodiesSuggested.Task, preferredHeaderRequestStarted.Task, followUpTask)
                .WaitAsync(TimeSpan.FromSeconds(2));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstProgress, Is.SameAs(allBodiesSuggested.Task),
                    "ready body dispatch must win before the different preferred peer's header request");
                Assert.That(suggestedNumbers, Is.EqualTo(Enumerable.Range(1, 128).Select(static number => (ulong)number)),
                    "all 128 ready bodies must be suggested before the preferred peer's header response is released");
                Assert.That(blockedHeaderResponse.Task.IsCompleted, Is.False,
                    "ready body dispatch must not depend on the different preferred peer's gated response");
            }
        }
        finally
        {
            if (preferredHeaderRequestStarted.Task.IsCompleted)
            {
                ulong start = await blockedHeaderStart.Task.WaitAsync(TimeSpan.FromSeconds(2));
                blockedHeaderResponse.TrySetResult(await ctx.ResponseBuilder.BuildHeaderResponse(start, 1, Response.AllCorrect));
            }

            BlocksRequest? cleanupRequest = await followUpTask.WaitAsync(TimeSpan.FromSeconds(2));
            cleanupRequest?.Dispose();
        }
    }

    [Test]
    public async Task Invoke_TryUpdateMainChain_Once()
    {
        ulong headNumber = 100;
        ulong fastSyncLag = 10;
        bool withReceipts = true;
        ulong chainLength = headNumber + 1;

        await using IContainer node = CreateNode(configProvider: new ConfigProvider(new SyncConfig()
        {
            FastSync = true,
            SnapSync = true,
            StateMinDistanceFromHead = fastSyncLag,
        }));
        Context ctx = node.Resolve<Context>();

        SyncPeerMock syncPeer = new(chainLength, withReceipts, Response.AllCorrect | Response.WithTransactions);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);

        List<ulong> newHeadSequence = [];
        ctx.BlockTree.BlockAddedToMain += (_, b) => newHeadSequence.Add(b.Block.Number);

        await ctx.FastSyncUntilNoRequest(peerInfo);
        ulong effectiveHead = headNumber.SaturatingSub(fastSyncLag);
        Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(effectiveHead));

        List<ulong> expectedNewHeadSequence = Enumerable
            .Range(1, (int)(chainLength - fastSyncLag - 1))
            .Select(i => (ulong)i)
            .ToList();
        Assert.That(newHeadSequence, Is.EqualTo(expectedNewHeadSequence));
    }

    [Test]
    public async Task Suggested_state_roots_match_highest_known_header([Values] bool suggestAsync, [Values] bool alreadyKnown)
    {
        await using IContainer node = CreateNode();
        IBlockTree blockTree = node.Resolve<IBlockTree>();
        IFullStateFinder stateFinder = node.Resolve<IFullStateFinder>();
        Assert.That(stateFinder.FindBestFullState(), Is.Zero);

        Block genesisRootBlock = Build.A.Block.WithNumber(2).WithStateRoot(blockTree.Genesis!.StateRoot!).TestObject;
        blockTree.Insert(genesisRootBlock.Header, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        Assert.That(stateFinder.FindBestFullState(), Is.EqualTo(2), "genesis registers its state root");

        Block matchingRootBlock = Build.A.Block.WithNumber(4).WithStateRoot(TestItem.KeccakA).TestObject;
        Block unknownRootBlock = Build.A.Block.WithNumber(7).WithStateRoot(TestItem.KeccakB).TestObject;
        blockTree.Insert(Build.A.Block.WithNumber(4).WithStateRoot(TestItem.KeccakB).TestObject.Header, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        blockTree.Insert(matchingRootBlock.Header, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded | BlockTreeInsertHeaderOptions.NotOnMainChain);
        blockTree.Insert(unknownRootBlock.Header, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        Assert.That(stateFinder.FindBestFullState(), Is.EqualTo(2), "inserted headers do not register state roots");

        Block rejectedBlock = Build.A.Block.WithNumber(1).WithParentHash(TestItem.KeccakC).WithStateRoot(TestItem.KeccakB).TestObject;
        AddBlockResult rejectedResult = suggestAsync
            ? await blockTree.SuggestBlockAsync(rejectedBlock)
            : blockTree.SuggestBlock(rejectedBlock);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejectedResult, Is.EqualTo(AddBlockResult.UnknownParent));
            Assert.That(stateFinder.FindBestFullState(), Is.EqualTo(2), "rejected suggestions do not register state roots");
        }

        Block suggestedBlock = Build.A.Block.WithParent(blockTree.Genesis).WithStateRoot(TestItem.KeccakA).TestObject;
        if (alreadyKnown) blockTree.SuggestHeader(suggestedBlock.Header);
        AddBlockResult result = suggestAsync
            ? await blockTree.SuggestBlockAsync(suggestedBlock)
            : blockTree.SuggestBlock(suggestedBlock);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(alreadyKnown ? AddBlockResult.AlreadyKnown : AddBlockResult.Added));
            Assert.That(stateFinder.FindBestFullState(), Is.EqualTo(4), "state availability follows roots, not suggested heights");
        }
    }

    [Test]
    public async Task Full_sync_fast_forwards_over_blocks_already_covered_by_persisted_state([Values] bool fastSync)
    {
        ulong persistedState = 16;
        SettableFullStateFinder stateFinder = new();
        void Configure(ContainerBuilder builder) => builder.AddSingleton<IFullStateFinder>(stateFinder);
        await using IContainer node = fastSync ? CreateFastSyncNode(configurer: Configure) : CreateNode(Configure);
        // State exactly at the pivot is available, so fast sync does not lag behind the head either.
        node.Resolve<IBlockTree>().SyncPivot = (persistedState, Keccak.Zero);
        Context ctx = node.Resolve<Context>();
        SuggestedStateRoots suggestedStateRoots = node.Resolve<SuggestedStateRoots>();
        Assert.That(node.Resolve<IFullStateFinder>(), Is.SameAs(stateFinder));

        stateFinder.Best = persistedState;

        SyncPeerMock syncPeer = new(persistedState + 1, withReceipts: true, Response.AllCorrect | Response.WithTransactions);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);

        await ctx.FullSyncUntilNoRequest(peerInfo);
        Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(persistedState));

        // The persisted state jumps ahead of the now non-genesis head, as after a crash with a flat
        // backend. Blocks in the gap must fast-forward onto the main chain rather than be sent for
        // processing (which would find no parent state, throw, and delete the branch).
        ulong advancedState = 32;
        stateFinder.Best = advancedState;
        syncPeer.ExtendTree(64);

        await ctx.FullSyncUntilNoRequest(peerInfo);

        // The pivot follows the persisted state and can be raised before the finder reports that state.
        syncPeer.ExtendTree(96);
        await ctx.FastSyncUntilNoRequest(peerInfo);

        Hash256 gapBlockHash = ctx.BlockTree.FindHeader(advancedState, BlockTreeLookupOptions.None)!.Hash!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BlockTree.IsMainChain(gapBlockHash), Is.True);
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(peerInfo.HeadNumber));
            Assert.That(ctx.ReceiptCount, Is.GreaterThan(0));
            // One header batch spans the state, and only the blocks above it are processed.
            Assert.That(suggestedStateRoots.SuggestedOptions.Select(static options => options.ContainsFlag(BlockTreeSuggestOptions.ShouldProcess)),
                Is.EqualTo(Enumerable.Range(1, (int)peerInfo.HeadNumber).Select(number => (ulong)number > advancedState)));
        }
    }

    [Test]
    public async Task Full_sync_keeps_early_blocks_buffered_until_due()
    {
        IBlockAdmissionDelay admission = Substitute.For<IBlockAdmissionDelay>();
        admission.ShouldDefer(Arg.Any<BlockHeader>()).Returns(true);
        await using IContainer node = CreateNode(builder => builder.AddSingleton<IBlockAdmissionDelay>(admission));
        Context ctx = node.Resolve<Context>();
        PeerInfo peer = new(new SyncPeerMock(5, false, Response.AllCorrect | Response.WithTransactions));
        ctx.ConfigureBestPeer(peer);
        Assert.That(await ctx.HandleOneRequest(peer), Is.EqualTo(SyncResponseHandlingResult.OK));

        using BlocksRequest? early = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(early, Is.Null);
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.Zero);
        }

        admission.ShouldDefer(Arg.Any<BlockHeader>()).Returns(false);
        using BlocksRequest? due = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(due, Is.Null);
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(4));
            Assert.That(() => ctx.PeerPool.DidNotReceiveWithAnyArgs().ReportBreachOfProtocol(default!, default, default!), Throws.Nothing);
        }
    }

    [Test]
    public async Task Full_sync_pauses_header_peer_and_keeps_bodies_when_block_is_ahead_of_clock()
    {
        const ulong earlyBlock = 3;
        bool early = true;
        IBlockValidator blockValidator = Substitute.For<IBlockValidator>();
        blockValidator.ValidateSuggestedBlock(default!, default!, out _, default).ReturnsForAnyArgs(ci =>
        {
            if (!early || ci.ArgAt<Block>(0).Number != earlyBlock) return true;
            ci[2] = BlockErrorMessages.FutureSealParameters;
            return false;
        });
        blockValidator.ValidateBodyAgainstHeader(Arg.Any<BlockHeader>(), Arg.Any<BlockBody>(), ref Arg.Any<BlockBodyValidationCache>(), out Arg.Any<string?>())
            .Returns(true);
        await using IContainer node = CreateNode(builder => builder.AddSingleton<IBlockValidator>(blockValidator));
        Context ctx = node.Resolve<Context>();
        PeerInfo peer = new(new SyncPeerMock(5, false, Response.AllCorrect | Response.WithTransactions));
        ctx.ConfigureBestPeer(peer);
        Assert.That(await ctx.HandleOneRequest(peer), Is.EqualTo(SyncResponseHandlingResult.OK));

        using BlocksRequest? refused = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused, Is.Null);
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(earlyBlock - 1));
            Assert.That(peer.IsAsleep(AllocationContexts.ForwardHeader), Is.True);
        }

        early = false;
        peer.TryToWakeUp(DateTime.UtcNow, TimeSpan.Zero);
        using BlocksRequest? due = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(due, Is.Null, "the bodies must not be downloaded again");
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(4));
        }

        ctx.PeerPool.DidNotReceiveWithAnyArgs().ReportBreachOfProtocol(default!, default, default!);
    }

    /// <summary>
    /// A node that finds a block of the chain it syncs to invalid stays below it with nothing queued and nothing failed,
    /// so the time of the first rejection is all that tells it from a node that waits for blocks.
    /// </summary>
    [TestCase(false, true)]
    [TestCase(false, false)]
    // As a block that failed processing before: it passes validation here and the block tree refuses it.
    [TestCase(true, false)]
    public async Task Rejected_block_is_reported_until_a_block_at_its_height_is_accepted(bool rejectedByBlockTree, bool acceptedBySync)
    {
        const ulong rejectedBlock = 3;
        bool rejecting = true;
        int rejections = 0;
        IBlockTree? blockTree = null;
        IBlockValidator blockValidator = Substitute.For<IBlockValidator>();
        blockValidator.ValidateSuggestedBlock(default!, default!, out _, default).ReturnsForAnyArgs(ci =>
        {
            if (!rejecting || ci.ArgAt<Block>(0).Number != rejectedBlock) return true;
            rejections++;
            if (rejectedByBlockTree)
            {
                blockTree!.ReportBadBlock(ci.ArgAt<Block>(0));
                return true;
            }

            ci[2] = "invalid";
            return false;
        });
        blockValidator.ValidateBodyAgainstHeader(Arg.Any<BlockHeader>(), Arg.Any<BlockBody>(), ref Arg.Any<BlockBodyValidationCache>(), out Arg.Any<string?>())
            .Returns(true);
        await using IContainer node = CreateNode(builder => builder.AddSingleton<IBlockValidator>(blockValidator));
        Context ctx = node.Resolve<Context>();
        blockTree = ctx.BlockTree;
        PeerInfo peer = new(new SyncPeerMock(5, false, Response.AllCorrect | Response.WithTransactions));
        ctx.ConfigureBestPeer(peer);
        DateTime? beforeSync = ctx.ForwardSyncController.FirstRejectionSinceLastAcceptedBlock;
        SyncResponseHandlingResult downloaded = await ctx.HandleOneRequest(peer);

        using BlocksRequest? refused = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        DateTime? rejectedAt = ctx.ForwardSyncController.FirstRejectionSinceLastAcceptedBlock;
        BlockHeader lastAccepted = ctx.BlockTree.BestSuggestedHeader!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(beforeSync, Is.Null);
            Assert.That(downloaded, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(refused, Is.Null);
            Assert.That(lastAccepted.Number, Is.EqualTo(rejectedBlock - 1));
            Assert.That(rejectedAt, Is.Not.Null);
        }

        // The blocks accepted before the rejected one are processed after it is rejected, and it is downloaded and
        // validated again. The delay is there so that a second rejection that reset the time would record another one.
        await Task.Delay(20);
        ctx.BlockTree.TryUpdateMainChain(lastAccepted, wereProcessed: true, forceUpdateHeadBlock: true);
        await ctx.HandleOneRequest(peer);
        using BlocksRequest? refusedAgain = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BlockTree.Head!.Number, Is.EqualTo(rejectedBlock - 1));
            Assert.That(refusedAgain, Is.Null);
            Assert.That(rejections, Is.EqualTo(2));
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(rejectedBlock - 1));
            Assert.That(ctx.ForwardSyncController.FirstRejectionSinceLastAcceptedBlock, Is.EqualTo(rejectedAt));
        }

        if (acceptedBySync)
        {
            rejecting = false;
            await ctx.FullSyncUntilNoRequest(peer);
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.GreaterThanOrEqualTo(rejectedBlock));
        }
        else
        {
            // As a block of another branch that arrives outside sync and becomes the head.
            Block sibling = Build.A.Block.WithParent(lastAccepted).WithDifficulty(lastAccepted.Difficulty + 1).WithExtraData([1]).TestObject;
            Assert.That(ctx.BlockTree.SuggestBlock(sibling), Is.EqualTo(AddBlockResult.Added));
            ctx.BlockTree.TryUpdateMainChain(sibling.Header, wereProcessed: true, forceUpdateHeadBlock: true);
            Assert.That(ctx.BlockTree.Head!.Hash, Is.EqualTo(sibling.Hash));
        }

        Assert.That(ctx.ForwardSyncController.FirstRejectionSinceLastAcceptedBlock, Is.Null);
    }

    [Test]
    public async Task Full_sync_keeps_processing_when_head_is_genesis_without_persisted_state()
    {
        SettableFullStateFinder stateFinder = new();
        await using IContainer node = CreateNode(builder => builder.AddSingleton<IFullStateFinder>(stateFinder));
        Context ctx = node.Resolve<Context>();
        SuggestedStateRoots suggestedStateRoots = node.Resolve<SuggestedStateRoots>();
        SyncPeerMock syncPeer = new(131, withReceipts: false, Response.AllCorrect);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);
        // Without fast sync no state sync fills in the state at the pivot, so the pivot must not matter.
        ctx.StateMissing = true;

        await ctx.HandleOneRequest(peerInfo);
        await ctx.HandleOneRequest(peerInfo);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BlockTree.Head!.Number, Is.Zero);
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.GreaterThan(1));
            Assert.That(stateFinder.FindBestFullState(), Is.Zero);
        }

        using BlocksRequest? finalRequest = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(finalRequest, Is.Null);
            Assert.That(ctx.ReceiptCount, Is.Zero);

            BlockTreeSuggestOptions processingOptions = BlockTreeSuggestOptions.ShouldProcess | BlockTreeSuggestOptions.NonBlockingProcessing;
            Assert.That(suggestedStateRoots.SuggestedOptions, Is.Not.Empty);
            Assert.That(suggestedStateRoots.SuggestedOptions, Has.All.EqualTo(processingOptions));
        }
    }

    [Test]
    public async Task ForwardHeaderProvider_ReturnedSameHeaders_EvenAfterSuggestion()
    {
        ulong headNumber = 200;
        ulong fastSyncLag = 10;
        bool withReceipts = true;
        ulong chainLength = headNumber + 1;

        IForwardHeaderProvider mockForwardHeaderProvider = Substitute.For<IForwardHeaderProvider>();

        await using IContainer node = CreateNode(configProvider: new ConfigProvider(new SyncConfig()
        {
            FastSync = true,
            SnapSync = true,
            StateMinDistanceFromHead = fastSyncLag,
        }),
            configurer: (builder) => builder.AddSingleton<IForwardHeaderProvider>(mockForwardHeaderProvider));

        Context ctx = node.Resolve<Context>();
        SyncPeerMock syncPeer = new(chainLength, withReceipts, Response.AllCorrect | Response.WithTransactions);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);

        mockForwardHeaderProvider.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())!
            .Returns((c) => syncPeer.GetBlockHeaders(0, 200, 0, default));

        Func<Task> act = async () => await ctx.FastSyncUntilNoRequest(peerInfo);
        Assert.That(async () => await act(), Throws.Nothing);
    }

    [Test]
    public async Task Catch_exception_from_forwardHeaderProvider()
    {
        IForwardHeaderProvider mockForwardHeaderProvider = Substitute.For<IForwardHeaderProvider>();
        mockForwardHeaderProvider.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Throws(new Exception("test exception"));

        await using IContainer node = CreateNode(configProvider: new ConfigProvider(new SyncConfig()
        {
            FastSync = true,
            SnapSync = true
        }),
            configurer: (builder) => builder.AddSingleton<IForwardHeaderProvider>(mockForwardHeaderProvider));

        Context ctx = node.Resolve<Context>();
        Func<Task<BlocksRequest?>> act = () => ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None);

        Assert.That(async () => await act(), Throws.Nothing);
    }

    [Test]
    public async Task Defers_downloaded_blocks_without_blaming_peer_when_tree_is_unavailable()
    {
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsDebug.Returns(true);
        logger.IsError.Returns(true);
        await using IContainer node = CreateNode(builder =>
            builder.AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger))));
        Context ctx = node.Resolve<Context>();
        SyncPeerMock syncPeer = new(5, false, Response.AllCorrect | Response.WithTransactions);
        PeerInfo peer = new(syncPeer);
        ctx.ConfigureBestPeer(peer);
        Assert.That(await ctx.HandleOneRequest(peer), Is.EqualTo(SyncResponseHandlingResult.OK));
        Hash256? headBefore = ctx.BlockTree.BestSuggestedHeader!.Hash;
        logger.ClearReceivedCalls();

        TaskCompletionSource<LevelVisitOutcome> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockTreeVisitor visitor = Substitute.For<IBlockTreeVisitor>();
        visitor.PreventsAcceptingNewBlocks.Returns(true);
        visitor.EndLevelExclusive.Returns(1UL);
        visitor.VisitLevelStart(Arg.Any<ChainLevelInfo>(), 0, Arg.Any<CancellationToken>()).Returns(release.Task);
        Task visit = ctx.BlockTree.Accept(visitor, CancellationToken.None);
        try
        {
            Assert.That(ctx.BlockTree.CanAcceptNewBlocks, Is.False);
            using BlocksRequest? request = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request, Is.Null);
                Assert.That(ctx.BlockTree.BestSuggestedHeader!.Hash, Is.EqualTo(headBefore));
                // SensitiveLogMasking is process-wide and other tests in this assembly toggle it,
                // so accept the peer in either its plain or its masked form.
                Assert.That(() => logger.Received(1).Debug(Arg.Is<string>(message =>
                    message.Contains("Block download deferred: Block tree cannot accept block/header from peer") &&
                    (message.Contains(peer.ToString()) || message.Contains("from peer [redacted]:")))), Throws.Nothing);
                Assert.That(() => logger.DidNotReceiveWithAnyArgs().Error(default!, default), Throws.Nothing);
                Assert.That(() => logger.DidNotReceiveWithAnyArgs().Error(default!, default, default), Throws.Nothing);
            }
        }
        finally
        {
            release.SetResult(LevelVisitOutcome.StopVisiting);
            await visit;
        }

        await ctx.FullSyncUntilNoRequest(peer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(4));
            Assert.That(() => ctx.PeerPool.DidNotReceiveWithAnyArgs().ReportBreachOfProtocol(default!, default, default!), Throws.Nothing);
        }
    }

    [Test]
    public async Task Propagate_cancellation_from_forwardHeaderProvider()
    {
        using CancellationTokenSource cts = new();
        IForwardHeaderProvider mockForwardHeaderProvider = Substitute.For<IForwardHeaderProvider>();
        mockForwardHeaderProvider.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromException<IOwnedReadOnlyList<BlockHeader?>?>(new OperationCanceledException(cts.Token));
            });

        await using IContainer node = CreateNode(configProvider: new ConfigProvider(new SyncConfig()
        {
            FastSync = true,
            SnapSync = true
        }),
            configurer: (builder) => builder.AddSingleton<IForwardHeaderProvider>(mockForwardHeaderProvider));

        Context ctx = node.Resolve<Context>();
        Func<Task<BlocksRequest?>> act = () => ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(cts.Token);

        // A cancelled request must surface as cancellation to the dispatcher, which owns the cancel
        // handling; converting it to a null request hides the shutdown from the feed lifecycle.
        Assert.That(async () => await act(), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task Return_Null_On_InConsistentHeaderSequence()
    {
        using ArrayPoolList<BlockHeader?> headers = new(1);
        headers.Add(Build.A.EmptyBlockHeader);
        headers.Add(Build.A.EmptyBlockHeader);

        IForwardHeaderProvider mockForwardHeaderProvider = Substitute.For<IForwardHeaderProvider>();
        mockForwardHeaderProvider.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IOwnedReadOnlyList<BlockHeader?>?>(headers));

        await using IContainer node = CreateNode(configProvider: new ConfigProvider(new SyncConfig()
        {
            FastSync = true,
            SnapSync = true
        }),
            configurer: (builder) => builder.AddSingleton<IForwardHeaderProvider>(mockForwardHeaderProvider));

        Context ctx = node.Resolve<Context>();
        BlocksRequest? res = await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None);
        Assert.That(res, Is.Null);
    }

    // The request lists are locals, so the shared pool shows whether they went back: it hands a thread the array that
    // thread returned last, per size class (the technique of TxTrieTests.Encoding_failure_returns_the_scratch_rental).
    [Test]
    public async Task Returns_the_request_lists_to_the_pool_when_assembling_a_request_throws()
    {
        IForwardHeaderProvider headerProvider = Substitute.For<IForwardHeaderProvider>();
        await using IContainer node = CreateNode(builder => builder.AddSingleton<IForwardHeaderProvider>(headerProvider));
        Context ctx = node.Resolve<Context>();

        using IOwnedReadOnlyList<BlockHeader> chain = (await ctx.ResponseBuilder.BuildHeaderResponse(0, 3, Response.AllCorrect))!;
        // Capacity 100 puts the batch in another size class, so its own return cannot hide the request lists.
        ArrayPoolList<BlockHeader?> headers = new(100, chain);
        headerProvider.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IOwnedReadOnlyList<BlockHeader?>?>(headers));
        int estimates = 0;
        ctx.PeerPool.EstimateRequestLimit(Arg.Any<RequestType>(), Arg.Any<IPeerAllocationStrategy>(), Arg.Any<AllocationContexts>(), Arg.Any<CancellationToken>())
            .Returns<Task<int?>>(_ =>
            {
                estimates++;
                throw new InvalidOperationException("estimate failed");
            });

        int size = headers.Count;
        BlockHeader[] headerList = ArrayPool<BlockHeader>.Shared.Rent(size);
        ArrayPool<BlockHeader>.Shared.Return(headerList);
        int[] countList = ArrayPool<int>.Shared.Rent(size);
        ArrayPool<int>.Shared.Return(countList);

        Task<BlocksRequest?> request = ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None);
        bool completedOnThisThread = request.IsCompleted;
        BlockHeader[] headerListAfter = ArrayPool<BlockHeader>.Shared.Rent(size);
        int[] countListAfter = ArrayPool<int>.Shared.Rent(size);
        ArrayPool<BlockHeader>.Shared.Return(headerListAfter);
        ArrayPool<int>.Shared.Return(countListAfter);
        BlocksRequest? result = await request;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(completedOnThisThread, Is.True, "the pool check needs the request to complete on this thread");
            Assert.That(result, Is.Null);
            Assert.That(estimates, Is.EqualTo(1), "the first request-limit estimate must be the throw site");
            Assert.That(headerListAfter, Is.SameAs(headerList), "the first header list was not returned to the pool");
            Assert.That(countListAfter, Is.SameAs(countList), "the receipt count list was not returned to the pool");
        }
    }

    [Test]
    public async Task Skit_spawning_request_when_block_processing_queue_is_high()
    {
        IForwardHeaderProvider mockForwardHeaderProvider = Substitute.For<IForwardHeaderProvider>();
        IBlockProcessingQueue blockProcessingQueue = Substitute.For<IBlockProcessingQueue>();
        blockProcessingQueue.Count.Returns(10000);
        IFullStateFinder fullStateFinder = Substitute.For<IFullStateFinder>();

        await using IContainer node = CreateNode(configProvider: new ConfigProvider(new SyncConfig()
        {
            FastSync = true,
            SnapSync = true
        }),
            configurer: (builder) => builder
                .AddSingleton<IForwardHeaderProvider>(mockForwardHeaderProvider)
                .AddSingleton<IBlockProcessingQueue>(blockProcessingQueue)
                .AddSingleton<IFullStateFinder>(fullStateFinder));

        Context ctx = node.Resolve<Context>();
        BlocksRequest? request = await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None);

        Assert.That(request, Is.Null);
        await mockForwardHeaderProvider.DidNotReceive()
            .GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>());
        fullStateFinder.DidNotReceive().FindBestFullState();
    }

    [Test]
    public async Task Ancestor_lookup_simple()
    {
        IBlockTree instance = CachedBlockTreeBuilder.OfLength(1024);
        await using IContainer node = CreateNode(builder =>
            builder.AddSingleton<IBlockTree>(instance));
        Context ctx = node.Resolve<Context>();

        Response blockResponseOptions = Response.AllCorrect;
        SyncPeerMock syncPeer = new(2048 + 1, false, blockResponseOptions);

        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);

        Block block1024 = Build.A.Block.WithParent(ctx.BlockTree.Head!).WithDifficulty(ctx.BlockTree.Head!.Difficulty + 1).TestObject;
        Block block1025 = Build.A.Block.WithParent(block1024).WithDifficulty(block1024.Difficulty + 1).TestObject;
        Block block1026 = Build.A.Block.WithParent(block1025).WithDifficulty(block1025.Difficulty + 1).TestObject;
        ctx.BlockTree.SuggestBlock(block1024);
        ctx.BlockTree.SuggestBlock(block1025);
        ctx.BlockTree.SuggestBlock(block1026);

        for (uint i = 0; i < 1023; i++)
        {
            Assert.That(syncPeer.BlockTree.FindBlock(i, BlockTreeLookupOptions.None)!.Hash, Is.EqualTo(ctx.BlockTree.FindBlock(i, BlockTreeLookupOptions.None)!.Hash), i.ToString());
        }

        await ctx.FullSyncUntilNoRequest(peerInfo);
        Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(peerInfo.HeadNumber));
        ctx.WasSuggested(ctx.BlockTree.BestSuggestedHeader.GetOrCalculateHash());
    }

    [Test]
    public async Task Ancestor_failure_blocks()
    {
        using IContainer node = CreateNode(builder =>
            builder.AddSingleton<IBlockTree>(CachedBlockTreeBuilder.OfLength(2048 + 1)));
        Context ctx = node.Resolve<Context>();

        Response responseOptions = Response.AllCorrect;
        SyncPeerMock syncPeer = new(2072 + 1, true, responseOptions);

        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);
        await ctx.FullSyncUntilNoRequest(peerInfo);
        ctx.PeerPool.Received().ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed, Arg.Any<string>());
        Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(2048));
    }

    [Test]
    public async Task Can_sync_with_peer_when_it_times_out([Values(32, 1, 0)] int ignoredBlocks, [Values] bool mergeDownloader)
    {
        Action<ContainerBuilder> configurer = builder =>
            builder.AddSingleton<ISyncPeerPool>(Substitute.For<ISyncPeerPool>());

        await using IContainer node = mergeDownloader ? CreateMergeNode(configurer) : CreateNode(configurer);
        Context ctx = node.Resolve<Context>();
        ISyncPeerPool peerPool = node.Resolve<ISyncPeerPool>();

        int requestCount = 0;
        peerPool.EstimateRequestLimit(
                Arg.Any<RequestType>(),
                Arg.Any<IPeerAllocationStrategy>(),
                Arg.Any<AllocationContexts>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<int?>>((_) =>
            {
                if (requestCount < 3)
                {
                    requestCount++;
                    return Task.FromResult<int?>(null);
                }

                // Randomly not trigger timeout
                return Task.FromResult<int?>(FullBatch - 1);
            });

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async ci => await ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect));

        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildBlocksResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.TimeoutOnFullBatch));

        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.HeadNumber.Returns((ulong)(FullBatch + ignoredBlocks + 20));

        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);

        await ctx.FullDispatcherSync(peerInfo.HeadNumber);
        Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(peerInfo.HeadNumber));
    }

    [TestCase(32UL, 32UL, 0, true)]
    [TestCase(32UL, 16UL, 0, true)]
    [TestCase(32UL, 32UL, 0, false)]
    [TestCase(32UL, 16UL, 0, false)]
    [TestCase(32UL, 16UL, 100, true)]
    [TestCase(32UL, 16UL, 100, false)]
    [TestCase(500UL, 250UL, 0, true)]
    [TestCase(500UL, 250UL, 0, false)]
    public async Task Can_sync_partially_when_only_some_bodies_is_available(ulong blockCount, ulong availableBlock, int minResponseLength, bool mergeDownloader)
    {
        await using IContainer node = mergeDownloader ? CreateMergeNode() : CreateNode();
        Context ctx = node.Resolve<Context>();

        Response responseOptions = Response.AllCorrect | Response.WithTransactions & ~Response.AllKnown | Response.Consistent;
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async ci => await ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), responseOptions));

        List<Hash256> requestedHashes = [];
        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                IList<Hash256> blockHashes = ci.ArgAt<IList<Hash256>>(0);
                int responseLength = Math.Min(minResponseLength, blockHashes.Count);
                lock (requestedHashes)
                {
                    blockHashes = blockHashes.Where((hash) =>
                    {
                        BlockHeader? header = ctx.ResponseBuilder.GetHeader(hash);
                        return header is not null && header.Number <= availableBlock;
                    }).ToList();
                    requestedHashes.AddRange(blockHashes);
                }

                if (blockHashes.Count == 0)
                {
                    return new OwnedBlockBodies([]);
                }

                BlockBody?[] response = ctx.ResponseBuilder
                    .BuildBlocksResponse(blockHashes, responseOptions)
                    .Result
                    .Bodies!;

                if (response.Length < responseLength)
                {
                    BlockBody?[] nullPaddedResponse = new BlockBody[responseLength];
                    for (int i = 0; i < response.Length; i++)
                    {
                        nullPaddedResponse[i] = response[i];
                    }
                    response = nullPaddedResponse;
                }

                return new OwnedBlockBodies(response);
            });

        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.HeadNumber.Returns(blockCount);

        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);

        Assert.That(ctx.BlockTree.BestSuggestedBody!.Number, Is.EqualTo(0));
        await ctx.FullDispatcherSync(availableBlock, 10000);
        Assert.That(ctx.BlockTree.BestSuggestedBody.Number, Is.EqualTo(availableBlock));
    }

    [Test]
    public async Task Peer_only_advertise_one_header()
    {
        await using IContainer node = CreateNode();
        Context ctx = node.Resolve<Context>();

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => ctx.ResponseBuilder.BuildHeaderResponse(0, 1, Response.AllCorrect));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.HeadNumber.Returns(1UL);
        ctx.ConfigureBestPeer(peerInfo);

        await ctx.FullSyncUntilNoRequest(peerInfo);
        Assert.That(ctx.BlockTree.BestSuggestedBody!.Number, Is.EqualTo(0));
    }

    [Test]
    public async Task Peer_sends_just_one_item_when_advertising_more_blocks_but_no_bodies([Values(33UL, 65UL)] ulong headNumber)
    {
        await using IContainer node = CreateNode();
        Context ctx = node.Resolve<Context>();

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect | Response.NoBody));

        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildBlocksResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.JustFirst));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(headNumber);
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        ctx.ConfigureBestPeer(peerInfo);

        await ctx.FullSyncUntilNoRequest(peerInfo);

        Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(headNumber));
    }

    [Test]
    public async Task Throws_on_inconsistent_batch()
    {
        await using IContainer node = CreateNode();
        Context ctx = node.Resolve<Context>();
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect ^ Response.Consistent));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.HeadNumber.Returns(1024UL);
        ctx.ConfigureBestPeer(peerInfo);

        await ctx.FullSyncUntilNoRequest(peerInfo);
        ctx.PeerPool.Received().ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed, Arg.Any<string>());
    }

    [Test]
    public async Task Throws_on_invalid_seal()
    {
        await using IContainer node = CreateNode(builder => builder.AddSingleton<ISealValidator>(Always.Invalid));
        Context ctx = node.Resolve<Context>();

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(1000UL);
        ctx.ConfigureBestPeer(peerInfo);

        await ctx.Feed.PrepareRequest(default);
        ctx.PeerPool.Received().ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed, Arg.Any<string>());
    }

    [Test]
    public async Task Throws_on_invalid_header()
    {
        await using IContainer node = CreateNode(builder => builder.AddSingleton<IBlockValidator>(Always.Invalid));
        Context ctx = node.Resolve<Context>();

        Response options = Response.AllCorrect | Response.Consistent;
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), options));
        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildBlocksResponse(ci.ArgAt<IList<Hash256>>(0), options | Response.JustFirst));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(1000UL);
        ctx.ConfigureBestPeer(peerInfo);

        BlocksRequest blockRequest = await ctx.Feed.PrepareRequest(default);
        await ctx.ForwardSyncFeedComponent.Downloader.Dispatch(peerInfo, blockRequest, default);
        ctx.Feed.HandleResponse(blockRequest, peerInfo);
        _ = await ctx.Feed.PrepareRequest(default); // The block is validated here.

        ctx.PeerPool.Received().ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed, Arg.Any<string>());
    }

    [Test]
    public async Task Reports_breach_on_body_that_does_not_decode([Values] bool rlpError)
    {
        await using IContainer node = CreateNode();
        Context ctx = node.Resolve<Context>();

        Response options = Response.AllCorrect | Response.Consistent;
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), options));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(1000UL);
        ctx.ConfigureBestPeer(peerInfo);

        BlocksRequest blockRequest = await ctx.Feed.PrepareRequest(default);
        // A body whose uncles item is a byte string instead of a sequence, or one whose uncle decode fails otherwise.
        byte[] malformedBody = rlpError ? [0xc2, 0xc0, 0x80] : ThrowingHeaderDecoder.BodyWithUncle();
        IMemoryOwner<byte> memory = MemoryPool<byte>.Shared.Rent(malformedBody.Length);
        malformedBody.CopyTo(memory.Memory);
        blockRequest.OwnedBodies = new OwnedBlockBodies(memory, [new Range(0, malformedBody.Length)],
            rlpError ? BlockBodyDecoder.Instance : ThrowingHeaderDecoder.BodyDecoder);

        SyncResponseHandlingResult result = ctx.Feed.HandleResponse(blockRequest, peerInfo);

        Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
        ctx.PeerPool.Received().ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed, Arg.Any<string>());
    }

    [Test]
    public async Task Rejects_more_bodies_than_requested_without_decoding_them([Values] bool lastEntryEmpty)
    {
        await using IContainer node = CreateNode();
        Context ctx = node.Resolve<Context>();

        Response options = Response.AllCorrect | Response.Consistent;
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), options));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(1000UL);
        ctx.ConfigureBestPeer(peerInfo);

        BlocksRequest blockRequest = await ctx.Feed.PrepareRequest(default);
        int present = lastEntryEmpty ? blockRequest.BodiesRequests.Count : blockRequest.BodiesRequests.Count + 1;
        byte[] body = ThrowingHeaderDecoder.BodyWithUncle();
        IMemoryOwner<byte> memory = MemoryPool<byte>.Shared.Rent(body.Length * (blockRequest.BodiesRequests.Count + 1));
        Range[] ranges = new Range[blockRequest.BodiesRequests.Count + 1];
        for (int i = 0; i < present; i++)
        {
            body.CopyTo(memory.Memory[(i * body.Length)..]);
            ranges[i] = new Range(i * body.Length, (i + 1) * body.Length);
        }

        if (lastEntryEmpty)
        {
            memory.Memory.Span[present * body.Length] = Rlp.EmptyListByte;
            ranges[present] = new Range(present * body.Length, present * body.Length + 1);
        }

        blockRequest.OwnedBodies = new OwnedBlockBodies(memory, ranges, ThrowingHeaderDecoder.BodyDecoder);

        SyncResponseHandlingResult result = ctx.Feed.HandleResponse(blockRequest, peerInfo);

        Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
        ctx.PeerPool.Received().ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed, "more block bodies received than requested");
        ctx.PeerPool.DidNotReceive().ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed, "invalid block bodies received");
    }

    [Test]
    public async Task Reports_breach_on_receipts_that_do_not_decode()
    {
        await using IContainer node = CreateNode(configProvider: new ConfigProvider(new SyncConfig { FastSync = true, SnapSync = true }));
        Context ctx = node.Resolve<Context>();
        SyncPeerMock syncPeer = new(101, withReceipts: true, Response.AllCorrect | Response.WithTransactions);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);
        ctx.StateMissing = true;
        ISyncFeed<BlocksRequest> feed = ctx.ForwardSyncFeedComponent.Feed;

        BlocksRequest bodiesRequest = await feed.PrepareRequest(default);
        await ctx.ForwardSyncFeedComponent.Downloader.Dispatch(peerInfo, bodiesRequest, default);
        feed.HandleResponse(bodiesRequest, peerInfo);
        BlocksRequest receiptsRequest = await feed.PrepareRequest(default);
        Assert.That(receiptsRequest.ReceiptsRequests, Is.Not.Empty);
        // Receipts kept encoded decode on the first read, so a malformed peer reply throws there.
        IOwnedReadOnlyList<TxReceipt[]?> receipts = Substitute.For<IOwnedReadOnlyList<TxReceipt[]?>>();
        receipts.Count.Returns(receiptsRequest.ReceiptsRequests.Count);
        receipts[Arg.Any<int>()].Throws(new RlpReaderException("malformed"));
        receiptsRequest.Receipts = receipts;

        SyncResponseHandlingResult result = feed.HandleResponse(receiptsRequest, peerInfo);

        Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
        ctx.PeerPool.Received().ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed, "invalid receipts received");
    }

    [Test]
    public async Task Prune_download_requests_map()
    {
        await using IContainer node = CreateNode(builder => builder
            .AddDecorator<ISyncConfig>((_, syncConfig) =>
            {
                syncConfig.ForwardSyncDownloadBufferMemoryBudget = 3200000;
                return syncConfig;
            })
            .AddSingleton<IBlockValidator>(Always.Invalid));
        Context ctx = node.Resolve<Context>();

        SyncPeerMock syncPeer = new(40, true, Response.AllCorrect);
        SyncPeerMock syncPeer2 = new(40, true, Response.AllCorrect, withWithdrawals: true);
        SyncPeerMock syncPeer3 = new(40, false, Response.AllCorrect, withWithdrawals: true);

        IForwardSyncController forwardSyncController = ctx.ForwardSyncController;

        ctx.ConfigureBestPeer(syncPeer);
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await forwardSyncController.PrepareRequest()), Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(forwardSyncController.DownloadRequestBufferSize, Is.EqualTo(32));

        ctx.ConfigureBestPeer(syncPeer2);
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await forwardSyncController.PrepareRequest()), Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(forwardSyncController.DownloadRequestBufferSize, Is.EqualTo(64));

        ctx.ConfigureBestPeer(syncPeer3);
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await forwardSyncController.PrepareRequest()), Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(forwardSyncController.DownloadRequestBufferSize, Is.EqualTo(96));

        Assert.That((await forwardSyncController.PrepareRequest()), Is.Null);
        Assert.That(forwardSyncController.DownloadRequestBufferSize, Is.EqualTo(32));
    }

    [Test]
    public async Task Can_DownloadBlockOutOfOrder([Values] bool isMerge)
    {
        uint chainLength = 1024;
        uint syncPivotNumber = 128;
        uint beaconPivotNumber = 256;
        uint fastSyncLag = 1;

        Response responseOptions = Response.AllCorrect | Response.WithTransactions;
        SyncPeerMock syncPeer = new(chainLength, true, responseOptions);
        syncPeer.HeadNumber = beaconPivotNumber; // For POW

        BlockHeader syncPivot = syncPeer.BlockTree.FindHeader(syncPivotNumber)!;
        ISyncConfig syncConfig = new SyncConfig()
        {
            FastSync = true,
            SnapSync = true,
            StateMinDistanceFromHead = fastSyncLag,
            PivotNumber = syncPivot.Number,
            PivotHash = syncPivot.Hash!.ToString(),
        };

        await using IContainer container = isMerge
            ? CreateMergeNode((_) => { }, syncConfig, new MergeConfig() { TerminalTotalDifficulty = "0" })
            : CreateNode(configProvider: new ConfigProvider(syncConfig));

        Context ctx = container.Resolve<Context>();

        // Simulate fast header
        BlockHeader syncPivotHeader = syncPeer.BlockTree.FindHeader(syncPivotNumber)!;
        ctx.BlockTree.Insert(syncPivotHeader, syncPeer.BlockTree.GetTotalDifficulty(syncPivotHeader));

        if (isMerge)
        {
            PostMergeContext mergeContext = container.Resolve<PostMergeContext>();
            mergeContext.BeaconPivot.EnsurePivot(syncPeer.BlockTree.FindHeader(beaconPivotNumber, BlockTreeLookupOptions.None));
            mergeContext.InsertBeaconHeaderFrom(syncPeer, beaconPivotNumber, syncPivotNumber);
            mergeContext.BeaconPivot.ProcessDestination = syncPeer.BlockTree.FindHeader(beaconPivotNumber, BlockTreeLookupOptions.None);
        }

        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);

        ctx.StateMissing = true;
        BlocksRequest req1 = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        Assert.That(req1, Is.Not.Null);
        await ctx.ForwardSyncFeedComponent.Downloader.Dispatch(peerInfo, req1, default);

        while (true)
        {
            BlocksRequest? req = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
            if (req is null) break;
            await ctx.ForwardSyncFeedComponent.Downloader.Dispatch(peerInfo, req, default);
            ctx.ForwardSyncFeedComponent.Feed.HandleResponse(req);
        }

        ctx.ForwardSyncFeedComponent.Feed.HandleResponse(req1);

        // Receipt for the first req
        BlocksRequest finalReq = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        await ctx.ForwardSyncFeedComponent.Downloader.Dispatch(peerInfo, finalReq, default);
        ctx.ForwardSyncFeedComponent.Feed.HandleResponse(finalReq);

        _ = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();

        ctx.ShouldFastSyncedUntil(beaconPivotNumber - fastSyncLag);
    }


    [Test]
    public async Task Second_sync_does_not_redownload_blocks()
    {
        SyncPeerMock syncPeer = new(10, false, Response.AllCorrect);

        await using IContainer node = CreateNode();
        Context ctx = node.Resolve<Context>();
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);

        await ctx.FullSyncUntilNoRequest(peerInfo);
        ulong afterFirstSync = ctx.BlockTree.BestSuggestedHeader!.Number;

        syncPeer.ExtendTree(20);

        // Simulate 5 blocks arriving via P2P - advances BestKnownNumber without going through BlockDownloader
        for (ulong i = afterFirstSync + 1; i <= afterFirstSync + 5; i++)
        {
            BlockHeader? header = syncPeer.BlockTree.FindHeader(i, BlockTreeLookupOptions.None);
            if (header is not null) ctx.BlockTree.SuggestHeader(header);
        }
        ulong bestKnownAfterPropagation = ctx.BlockTree.BestKnownNumber;

        using BlocksRequest? secondRequest = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        Assert.That(secondRequest, Is.Not.Null);
        Assert.That(secondRequest.BodiesRequests.Count, Is.GreaterThan(0));
        Assert.That(secondRequest.BodiesRequests[0].Number, Is.GreaterThan(bestKnownAfterPropagation));
    }

    private class SlowSealValidator : ISealValidator
    {
        public bool ValidateParams(BlockHeader parent, BlockHeader header, bool isUncle = false)
        {
            Thread.Sleep(1000);
            return true;
        }

        public bool ValidateSeal(BlockHeader header, bool force)
        {
            Thread.Sleep(1000);
            return true;
        }
    }

    [Test]
    public async Task Flag_lesser_quality_on_body_download_failure()
    {
        await using IContainer node = CreateNode();
        Context ctx = node.Resolve<Context>();

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect | Response.WithTransactions));

        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OwnedBlockBodies>(new TimeoutException()));

        syncPeer.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildReceiptsResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.WithTransactions));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(1UL);
        ctx.ConfigureBestPeer(peerInfo);
        Assert.That((await ctx.HandleOneRequest(peerInfo)), Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
    }

    [Test]
    public async Task Sparse_bodies_response_is_matched_by_content_and_not_reported()
    {
        BlockBody? lastBody = null;
        Hash256? lastRoot = null;
        bool reusedRoot = false;
        IBlockValidator blockValidator = Substitute.For<IBlockValidator>();
        blockValidator.ValidateSuggestedBlock(default!, default!, out _).ReturnsForAnyArgs(true);
        blockValidator
            .ValidateBodyAgainstHeader(Arg.Any<BlockHeader>(), Arg.Any<BlockBody>(), ref Arg.Any<BlockBodyValidationCache>(), out Arg.Any<string?>())
            .Returns(ci =>
            {
                BlockBody body = ci.ArgAt<BlockBody>(1);
                BlockBodyValidationCache cache = ci.ArgAt<BlockBodyValidationCache>(2);
                Hash256 root = cache.GetTxRoot(body);
                ci[2] = cache;
                if (ReferenceEquals(lastBody, body)) reusedRoot |= ReferenceEquals(lastRoot, root);
                lastBody = body;
                lastRoot = root;
                return ci.ArgAt<BlockHeader>(0).TxRoot == root;
            });
        await using IContainer node = CreateNode(builder => builder.AddSingleton<IBlockValidator>(blockValidator));
        Context ctx = node.Resolve<Context>();

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect | Response.WithTransactions));

        // The peer omits the first requested body, as the protocol allows for a body it does not have.
        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                OwnedBlockBodies full = await ctx.ResponseBuilder.BuildBlocksResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.WithTransactions);
                return new OwnedBlockBodies(full.Bodies.Skip(1).ToArray());
            });

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(8UL);
        ctx.ConfigureBestPeer(peerInfo);

        SyncResponseHandlingResult result = await ctx.HandleOneRequest(peerInfo);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(reusedRoot, Is.True, "the root must survive matching the same body to its next header");
        }
        ctx.PeerPool.DidNotReceiveWithAnyArgs().ReportBreachOfProtocol(default!, default, default!);

        // The bodies that were sent were matched to their headers, so only the omitted body is asked for again.
        using BlocksRequest? followUp = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();
        Assert.That(followUp, Is.Not.Null);
        Assert.That(followUp!.BodiesRequests.Select(static b => b.Number), Is.EqualTo(new[] { 1UL }));
    }

    // A consensus engine whose validation data is derived from processed blocks (e.g. XDPoS snapshots) cannot judge a
    // header that sync downloaded ahead of processing; it throws BlockTreeNotReadyException, and the peer is not blamed.
    [Test]
    public async Task Downloaded_block_validation_not_ready_is_deferred_without_reporting_the_peer()
    {
        bool ready = false;
        IBlockValidator blockValidator = Substitute.For<IBlockValidator>();
        blockValidator.ValidateSuggestedBlock(default!, default!, out _, default)
            .ReturnsForAnyArgs(_ => ready ? true : throw new BlockTreeNotReadyException("Validation data not available yet."));
        blockValidator.ValidateBodyAgainstHeader(default!, default!, out _).ReturnsForAnyArgs(true);
        await using IContainer node = CreateNode(builder => builder.AddSingleton<IBlockValidator>(blockValidator));
        Context ctx = node.Resolve<Context>();

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect | Response.WithTransactions));
        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildBlocksResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.WithTransactions));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(2UL);
        ctx.ConfigureBestPeer(peerInfo);

        Assert.That(await ctx.HandleOneRequest(peerInfo), Is.EqualTo(SyncResponseHandlingResult.OK));
        using (BlocksRequest? deferred = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest())
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(deferred, Is.Null);
                Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.Zero);
            }
        }

        ready = true;
        await ctx.FullSyncUntilNoRequest(peerInfo);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.GreaterThan(0));
            Assert.That(() => ctx.PeerPool.DidNotReceiveWithAnyArgs().ReportBreachOfProtocol(default!, default, default!), Throws.Nothing);
        }
    }

    [Test]
    public async Task Downloaded_blocks_are_validated_without_deriving_the_body_roots_again()
    {
        IBlockValidator blockValidator = Substitute.For<IBlockValidator>();
        blockValidator.ValidateSuggestedBlock(default!, default!, out _, default).ReturnsForAnyArgs(true);
        blockValidator.ValidateBodyAgainstHeader(Arg.Any<BlockHeader>(), Arg.Any<BlockBody>(), ref Arg.Any<BlockBodyValidationCache>(), out Arg.Any<string?>())
            .Returns(true);
        await using IContainer node = CreateNode(builder => builder.AddSingleton<IBlockValidator>(blockValidator));
        Context ctx = node.Resolve<Context>();

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect | Response.WithTransactions));
        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildBlocksResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.WithTransactions));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(2UL);
        ctx.ConfigureBestPeer(peerInfo);

        Assert.That(await ctx.HandleOneRequest(peerInfo), Is.EqualTo(SyncResponseHandlingResult.OK));
        using BlocksRequest? followUp = await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest();

        blockValidator.Received().ValidateSuggestedBlock(Arg.Any<Block>(), Arg.Any<BlockHeader>(), out Arg.Any<string?>(), false);
        blockValidator.DidNotReceive().ValidateSuggestedBlock(Arg.Any<Block>(), Arg.Any<BlockHeader>(), out Arg.Any<string?>(), true);
    }

    [Test]
    public async Task Throws_on_receipt_task_exception_when_downloading_receipts()
    {
        await using IContainer node = CreateFastSyncNode(fastSyncLag: 1);
        Context ctx = node.Resolve<Context>();

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);

        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect | Response.WithTransactions | Response.AllKnown));

        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildBlocksResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.WithTransactions));

        syncPeer.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IOwnedReadOnlyList<TxReceipt[]?>>(new TimeoutException()));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(10UL);
        ctx.ConfigureBestPeer(peerInfo);
        Assert.That((await ctx.HandleFastSyncOneRequest(peerInfo)), Is.EqualTo(SyncResponseHandlingResult.OK));
        Assert.That((await ctx.HandleFastSyncOneRequest(peerInfo)), Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
    }

    [Test]
    public async Task On_null_receipt_will_retry()
    {
        await using IContainer node = CreateFastSyncNode(fastSyncLag: 1);
        Context ctx = node.Resolve<Context>();

        Response responseOptions = Response.AllCorrect | Response.WithTransactions;

        ulong headNumber = 5;

        // normally chain length should be head number + 1 so here we setup a slightly shorter chain which
        // will only be fixed slightly later
        ulong chainLength = headNumber + 1;
        SyncPeerMock syncPeerInternal = new(chainLength, true, responseOptions);
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => syncPeerInternal.GetBlockHeaders(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), ci.ArgAt<int>(2), ci.ArgAt<CancellationToken>(3)));

        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci => syncPeerInternal.GetBlockBodies(ci.ArgAt<IReadOnlyList<Hash256>>(0), ci.ArgAt<CancellationToken>(1)));

        syncPeer.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                ArrayPoolList<TxReceipt[]?> receipts = (await syncPeerInternal
                    .GetReceipts(ci.ArgAt<IReadOnlyList<Hash256>>(0), ci.ArgAt<CancellationToken>(2)))
                    .ToPooledList();
                receipts[^1] = null;
                return (IOwnedReadOnlyList<TxReceipt[]?>)receipts;
            });

        syncPeer.TotalDifficulty.Returns(_ => syncPeerInternal.TotalDifficulty);
        syncPeer.HeadHash.Returns(_ => syncPeerInternal.HeadHash);
        syncPeer.HeadNumber.Returns(_ => syncPeerInternal.HeadNumber);

        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);
        Assert.That((await ctx.HandleFastSyncOneRequest(peerInfo)), Is.EqualTo(SyncResponseHandlingResult.OK));
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await ctx.HandleFastSyncOneRequest(peerInfo)), Is.EqualTo(SyncResponseHandlingResult.OK));
#pragma warning restore NUnit2045

        Assert.That((await ctx.ForwardSyncFeedComponent.Feed.PrepareRequest(default)).ReceiptsRequests.Count, Is.GreaterThan(0));
    }

    [Test]
    public async Task Does_mark_low_quality_on_transaction_count_different_than_receipts_count_in_block()
    {
        await using IContainer node = CreateFastSyncNode(fastSyncLag: 1);
        Context ctx = node.Resolve<Context>();

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect | Response.WithTransactions));

        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildBlocksResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.WithTransactions));

        syncPeer.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildReceiptsResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.WithTransactions)
                .Result.Select(r => r is null || r.Length == 0 ? r : r.Skip(1).ToArray()).ToPooledList(10));

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(2UL);
        ctx.ConfigureBestPeer(peerInfo);
        Assert.That((await ctx.HandleFastSyncOneRequest(peerInfo)), Is.EqualTo(SyncResponseHandlingResult.OK));
        Assert.That((await ctx.HandleFastSyncOneRequest(peerInfo)), Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
    }

    [Test]
    public async Task Mark_low_quality_on_incorrect_receipts_root([Values] bool eth69)
    {
        await using IContainer node = CreateFastSyncNode(fastSyncLag: 1);
        Context ctx = node.Resolve<Context>();

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);

        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect | Response.WithTransactions));

        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildBlocksResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.WithTransactions));

        syncPeer.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildReceiptsResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.WithTransactions | Response.IncorrectReceiptRoot, eth69).Result);

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(2UL);
        ctx.ConfigureBestPeer(peerInfo);
        Assert.That((await ctx.HandleFastSyncOneRequest(peerInfo)), Is.EqualTo(SyncResponseHandlingResult.OK));
        Assert.That((await ctx.HandleFastSyncOneRequest(peerInfo)), Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
    }

    [Test]
    public async Task Validates_eth69_network_receipts_from_encoded_bytes([Values] bool invalidRoot)
    {
        SyncConfig syncConfig = new()
        {
            FastSync = true,
            SnapSync = true,
            StateMinDistanceFromHead = 1,
        };
        await using IContainer node = CreateNode(
            builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(Cancun.Instance)),
            new ConfigProvider(syncConfig));
        Context ctx = node.Resolve<Context>();

        ReceiptMessageDecoder receiptDecoder = new();
        ReceiptMessageDecoder69 decoder69 = new();
        BlockHeader genesisHeader = ctx.BlockTree.Genesis!;
        Block[] chain = new Block[3];
        TxReceipt[][] validReceipts = new TxReceipt[3][];
        Block parent = new(genesisHeader);
        for (int i = 1; i <= 2; i++)
        {
            Transaction tx = Build.A.Transaction.WithNonce((ulong)i).SignedAndResolved().TestObject;
            LogEntry log = Build.A.LogEntry.WithAddress(tx.SenderAddress!).WithTopics(TestItem.KeccakA).TestObject;
            TxReceipt receipt = Build.A.Receipt
                .WithBlockNumber((ulong)i)
                .WithStatusCode(StatusCode.Success)
                .WithGasUsedTotal(21_000)
                .WithLogs(log)
                .TestObject;
            validReceipts[i] = [receipt];
            Hash256 receiptsRoot = ReceiptTrie.CalculateRoot(Cancun.Instance, validReceipts[i], receiptDecoder);
            parent = chain[i] = Build.A.Block
                .WithParent(parent)
                .WithTransactions(tx)
                .WithReceiptsRoot(receiptsRoot)
                .TestObject;
        }

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ulong start = ci.ArgAt<ulong>(0);
                int max = ci.ArgAt<int>(1);
                ArrayPoolList<BlockHeader> headers = [with(max)];
                for (int i = 0; i < max && start + (ulong)i <= 2; i++)
                {
                    ulong num = start + (ulong)i;
                    headers.Add(num == 0 ? genesisHeader : chain[(int)num].Header);
                }

                return Task.FromResult<IOwnedReadOnlyList<BlockHeader>?>(headers);
            });
        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                IReadOnlyList<Hash256> hashes = ci.ArgAt<IReadOnlyList<Hash256>>(0);
                BlockBody[] bodies = hashes.Select(h => chain.First(b => b?.Hash == h).Body).ToArray();
                return Task.FromResult(new OwnedBlockBodies(bodies));
            });
        syncPeer.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                IReadOnlyList<Hash256> hashes = ci.ArgAt<IReadOnlyList<Hash256>>(0);
                ArrayPoolList<byte> buffer = [with(hashes.Count * 128)];
                Range[] ranges = new Range[hashes.Count];
                for (int i = 0; i < hashes.Count; i++)
                {
                    Block block = chain.First(b => b?.Hash == hashes[i]);
                    TxReceipt wire = invalidRoot
                        ? Build.A.Receipt.WithStatusCode(StatusCode.Failure).WithGasUsedTotal(99_000).WithLogs(validReceipts[block.Number][0].Logs!).TestObject
                        : validReceipts[block.Number][0];
                    int start = buffer.Count;
                    buffer.AddRange(RlpTestHelper.EncodeSequence([decoder69.Encode(wire, RlpBehaviors.Eip658Receipts)]));
                    ranges[i] = new Range(start, buffer.Count);
                }

                // Set Bloom.Empty on decoded receipts so falling back to ReceiptTrie.CalculateRoot(blockReceipts) would mismatch the log bloom root.
                IOwnedReadOnlyList<TxReceipt[]?> networkReceipts = (IOwnedReadOnlyList<TxReceipt[]?>)(object)NetworkBlockReceipts.FromBuffer(
                    buffer,
                    ranges,
                    withBloom: false,
                    (ref RlpReader reader) => reader.DecodeNonNullArray((ref RlpReader item) =>
                    {
                        TxReceipt decoded = decoder69.Decode(ref item, RlpBehaviors.Eip658Receipts)!;
                        decoded.Bloom = Bloom.Empty;
                        return decoded;
                    })!);
                return Task.FromResult(networkReceipts);
            });

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(3UL);
        ctx.ConfigureBestPeer(peerInfo);
        Assert.That(await ctx.HandleFastSyncOneRequest(peerInfo), Is.EqualTo(SyncResponseHandlingResult.OK));
        Assert.That(
            await ctx.HandleFastSyncOneRequest(peerInfo),
            Is.EqualTo(invalidRoot ? SyncResponseHandlingResult.LesserQuality : SyncResponseHandlingResult.OK));
    }

    [Test]
    public async Task Requests_receipts_with_block_transaction_counts()
    {
        await using IContainer node = CreateFastSyncNode(fastSyncLag: 1);
        Context ctx = node.Resolve<Context>();

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.TotalDifficulty.Returns(UInt256.MaxValue);

        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildHeaderResponse(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), Response.AllCorrect | Response.WithTransactions));

        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ctx.ResponseBuilder.BuildBlocksResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.WithTransactions));

        List<int> expectedCounts = [];
        List<int> receiptCounts = [];
        syncPeer.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                IOwnedReadOnlyList<TxReceipt[]?> receipts = ctx.ResponseBuilder.BuildReceiptsResponse(ci.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.WithTransactions).Result;
                expectedCounts.AddRange(ci.ArgAt<ReadOnlyMemory<int>>(1).ToArray());
                receiptCounts.AddRange(receipts.Select(static r => r?.Length ?? 0));
                return receipts;
            });

        PeerInfo peerInfo = new(syncPeer);
        syncPeer.HeadNumber.Returns(2UL);
        ctx.ConfigureBestPeer(peerInfo);
        Assert.That((await ctx.HandleFastSyncOneRequest(peerInfo)), Is.EqualTo(SyncResponseHandlingResult.OK));
        await ctx.HandleFastSyncOneRequest(peerInfo);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiptCounts, Is.Not.Empty);
            Assert.That(expectedCounts, Is.EqualTo(receiptCounts));
        }
    }

    [Flags]
    internal enum Response
    {
        Consistent = 1,
        AllCorrect = 7,
        JustFirst = 8,
        AllKnown = 16,
        TimeoutOnFullBatch = 32,
        NoBody = 64,
        WithTransactions = 128,
        IncorrectReceiptRoot = 256,
        ValidTimestamps = 512
    }

    private IContainer CreateFastSyncNode(ulong fastSyncLag = 1, Action<ContainerBuilder>? configurer = null) =>
        CreateNode(configurer, new ConfigProvider(new SyncConfig()
        {
            FastSync = true,
            SnapSync = true,
            StateMinDistanceFromHead = fastSyncLag,
        }));

    internal static IContainer CreateNode(Action<ContainerBuilder>? configurer = null, IConfigProvider? configProvider = null)
    {
        configProvider ??= new ConfigProvider();
        configProvider.GetConfig<IFlatDbConfig>().Enabled = TestStateBackend.UseFlatDb;

        Block genesis = Build.A.Block.Genesis.TestObject;
        ContainerBuilder b = new ContainerBuilder()
            .AddModule(new TestNethermindModule(configProvider))
            .AddSingleton<SuggestedStateRoots>()
            .AddSingleton<IFullStateFinder, SuggestedFullStateFinder>()
            .AddDecorator<IBlockTree, StateTrackingBlockTree>()
            .AddSingleton<ISealValidator>(Always.Valid)
            .AddSingleton<ISpecProvider>(new MainnetSpecProvider())
            .AddSingleton<IBlockValidator>(Always.Valid)
            .AddSingleton<ISyncPeerPool>(Substitute.For<ISyncPeerPool>())
            .AddSingleton<ResponseBuilder>()
            .AddDecorator<IBlockTree>((ctx, tree) =>
            {
                if (tree.Genesis is null)
                {
                    // Mirror a real node: GenesisLoader processes genesis and makes it canonical, so it is
                    // on the main chain before any sync. Without this, the canonicalization walk would treat
                    // genesis as a non-canonical root and move it.
                    tree.SuggestBlock(genesis);
                    tree.TryUpdateMainChain(genesis.Header, wereProcessed: true);
                }
                return tree;
            })

            .AddSingleton<Dictionary<ulong, Hash256>, IBlockTree>((blockTree) => new Dictionary<ulong, Hash256>()
            {
                {
                    0UL, blockTree.Genesis!.Hash!
                },
            })
            .AddSingleton<Context>();

        configurer?.Invoke(b);
        return b
            .Build();
    }

    internal record Context
    {
        private static readonly TimeSpan SyncUntilNoRequestTimeout = TimeSpan.FromMinutes(2);

        private readonly ConcurrentDictionary<Hash256, bool> _wasSuggested = new();
        private readonly (ulong BlockNumber, Hash256? BlockHash) _syncPivot;
        public ActivatedSyncFeed<BlocksRequest> Feed => (ActivatedSyncFeed<BlocksRequest>)ForwardSyncFeedComponent.Feed;
        public ResponseBuilder ResponseBuilder { get; init; }
        public SyncFeedComponent<BlocksRequest> ForwardSyncFeedComponent { get; init; }
        public IForwardSyncController ForwardSyncController { get; init; }
        public IBlockTree BlockTree { get; init; }
        public IReceiptStorage ReceiptStorage { get; init; }

        public int ReceiptCount
        {
            get
            {
                int count = 0;
                for (ulong number = 1; number <= BlockTree.BestKnownNumber; number++)
                {
                    if (BlockTree.FindBlock(number, BlockTreeLookupOptions.None) is { } block) count += ReceiptStorage.Get(block).Length;
                }

                return count;
            }
        }

        public ISyncPeerPool PeerPool { get; init; }

        public Context(
            ResponseBuilder ResponseBuilder,
            SyncFeedComponent<BlocksRequest> ForwardSyncFeedComponent,
            IForwardSyncController ForwardSyncController,
            IBlockTree BlockTree,
            IReceiptStorage ReceiptStorage,
            ISyncPeerPool PeerPool
        )
        {
            this.ResponseBuilder = ResponseBuilder;
            this.ForwardSyncFeedComponent = ForwardSyncFeedComponent;
            this.ForwardSyncController = ForwardSyncController;
            this.BlockTree = BlockTree;
            this.ReceiptStorage = ReceiptStorage;
            this.PeerPool = PeerPool;
            _syncPivot = BlockTree.SyncPivot;
            BlockTree.NewBestSuggestedBlock += (sender, args) => _wasSuggested[args.Block.Hash!] = true;
        }

        /// <summary>Keeps the sync pivot above the blocks of any test chain, and so above any available state, so that a node with fast sync enabled only inserts blocks.</summary>
        public bool StateMissing
        {
            set => BlockTree.SyncPivot = value ? (10_000UL, Keccak.Zero) : _syncPivot;
        }

        public void ConfigureBestPeer(ISyncPeer syncPeer) =>
            ConfigureBestPeer(new PeerInfo(syncPeer));

        public void ConfigureBestPeer(PeerInfo peerInfo)
        {
            PeerPool.GetPeer(peerInfo.SyncPeer.Node).Returns(peerInfo);
            SemaphoreSlim peerSemaphore = new(1, 1);
            PeerPool
                .Allocate(Arg.Any<IPeerAllocationStrategy>(), Arg.Any<AllocationContexts>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(async ci =>
                {
                    CancellationToken token = ci.ArgAt<CancellationToken>(3);
                    await peerSemaphore.WaitAsync(token);
                    SyncPeerAllocation peerAllocation = new(ci.ArgAt<AllocationContexts>(1), null, () => peerSemaphore.Release());
                    peerAllocation.AllocatePeer(peerInfo);
                    return peerAllocation;
                });
        }

        private async Task SyncUntilNoRequest(PeerInfo peerInfo, bool stateMissing)
        {
            StateMissing = stateMissing;
            using AutoCancelTokenSource cts = AutoCancelTokenSource.ThatCancelAfter(SyncUntilNoRequestTimeout);

            while (true)
            {
                BlocksRequest? blockRequest = await ForwardSyncFeedComponent.Feed.PrepareRequest(cts.Token);
                if (blockRequest is null)
                {
                    Assert.That(cts.Token.IsCancellationRequested, Is.False,
                        "Timed out waiting for the sync feed to run out of requests.");
                    break;
                }

                await ForwardSyncFeedComponent.Downloader.Dispatch(peerInfo, blockRequest, cts.Token);
                ForwardSyncFeedComponent.Feed.HandleResponse(blockRequest, peerInfo);
            }
        }

        public Task FastSyncUntilNoRequest(PeerInfo peerInfo) =>
            SyncUntilNoRequest(peerInfo, stateMissing: true);

        public Task FullSyncUntilNoRequest(PeerInfo peerInfo) =>
            SyncUntilNoRequest(peerInfo, stateMissing: false);

        public void WasSuggested(Hash256 blockHash) =>
            Assert.That(_wasSuggested.TryGetValue(blockHash, out _), Is.True);

        public async Task FullDispatcherSync(ulong untilBestSuggestedHeaderIs, long timeoutMs = 10000)
        {
            using AutoCancelTokenSource cts = AutoCancelTokenSource.ThatCancelAfter(timeoutMs.Milliseconds());

            Task waitTask = Wait.ForEventCondition<BlockEventArgs>(cts.Token,
                e => BlockTree.NewBestSuggestedBlock += e,
                e => BlockTree.NewBestSuggestedBlock -= e,
                (arg) => arg.Block.Number == untilBestSuggestedHeaderIs);

            if (BlockTree.BestSuggestedHeader?.Number == untilBestSuggestedHeaderIs) return;
            Task dLoop = ForwardSyncFeedComponent.Dispatcher.Start(cts.Token);
            ForwardSyncFeedComponent.Feed.Activate();

            await waitTask;
            ForwardSyncFeedComponent.Feed.Finish();
            await dLoop;
        }

        public async Task<SyncResponseHandlingResult> HandleOneRequest(PeerInfo peerInfo)
        {
            BlocksRequest blockRequest = await ForwardSyncFeedComponent.Feed.PrepareRequest(default);
            try
            {
                await ForwardSyncFeedComponent.Downloader.Dispatch(peerInfo, blockRequest, default);
            }
            catch (Exception)
            {
            }

            return ForwardSyncFeedComponent.Feed.HandleResponse(blockRequest, peerInfo);
        }

        public async Task<SyncResponseHandlingResult> HandleFastSyncOneRequest(PeerInfo peerInfo)
        {
            StateMissing = true;
            BlocksRequest blockRequest = await ForwardSyncFeedComponent.Feed.PrepareRequest(default);
            Assert.That(blockRequest, Is.Not.Null);
            try
            {
                await ForwardSyncFeedComponent.Downloader.Dispatch(peerInfo, blockRequest, default);
            }
            catch (Exception)
            {
            }

            return ForwardSyncFeedComponent.Feed.HandleResponse(blockRequest, peerInfo);
        }

        public virtual void ShouldFastSyncedUntil(ulong blockNumber) =>
            Assert.That(BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(blockNumber));

        public void Deconstruct(out ResponseBuilder ResponseBuilder, out SyncFeedComponent<BlocksRequest> ForwardSyncFeedComponent, out IForwardSyncController ForwardSyncController, out IBlockTree BlockTree, out IReceiptStorage ReceiptStorage, out ISyncPeerPool PeerPool)
        {
            ResponseBuilder = this.ResponseBuilder;
            ForwardSyncFeedComponent = this.ForwardSyncFeedComponent;
            ForwardSyncController = this.ForwardSyncController;
            BlockTree = this.BlockTree;
            ReceiptStorage = this.ReceiptStorage;
            PeerPool = this.PeerPool;
        }
    }

    private sealed class SuggestedStateRoots
    {
        private readonly ConcurrentDictionary<Hash256, bool> _roots = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<BlockTreeSuggestOptions> _suggestedOptions = new();

        public IReadOnlyCollection<BlockTreeSuggestOptions> SuggestedOptions => _suggestedOptions;

        public bool Contains(Hash256 stateRoot) => _roots.ContainsKey(stateRoot);

        public AddBlockResult Record(Block block, BlockTreeSuggestOptions options, AddBlockResult result)
        {
            if (block.Number != 0)
            {
                _suggestedOptions.Enqueue(options);
            }
            if (result is AddBlockResult.Added or AddBlockResult.AlreadyKnown)
            {
                _roots.TryAdd(block.StateRoot!, true);
            }

            return result;
        }
    }

    private sealed class StateTrackingBlockTree(IBlockTree blockTree, SuggestedStateRoots stateRoots) : BlockTreeTestDouble(blockTree)
    {
        public override AddBlockResult SuggestBlock(Block block, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess) =>
            stateRoots.Record(block, options, base.SuggestBlock(block, options));

        public override async ValueTask<AddBlockResult> SuggestBlockAsync(Block block, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess) =>
            stateRoots.Record(block, options, await base.SuggestBlockAsync(block, options));
    }

    private sealed class SuggestedFullStateFinder(IBlockTree blockTree, SuggestedStateRoots stateRoots) : IFullStateFinder
    {
        public ulong FindBestFullState()
        {
            for (ulong number = blockTree.BestKnownNumber; ; number--)
            {
                if (blockTree.FindLevel(number) is { } level)
                {
                    foreach (BlockInfo blockInfo in level.BlockInfos)
                    {
                        BlockHeader? header = blockTree.FindHeader(blockInfo.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, number);
                        if (header?.StateRoot is { } stateRoot && stateRoots.Contains(stateRoot))
                        {
                            return number;
                        }
                    }
                }

                if (number == 0) return 0;
            }
        }
    }

    private sealed class SettableFullStateFinder : IFullStateFinder
    {
        public ulong Best { get; set; }
        public ulong FindBestFullState() => Best;
    }

    private class SyncPeerMock : ISyncPeer
    {
        private readonly bool _withReceipts;
        private readonly bool _withWithdrawals;
        private readonly BlockHeadersMessageSerializer _headersSerializer = new();
        private readonly BlockBodiesMessageSerializer _bodiesSerializer = new();
        private readonly ReceiptsMessageSerializer _receiptsSerializer = new(MainnetSpecProvider.Instance);
        private readonly Response _flags;

        public IBlockTree BlockTree { get; private set; } = null!;
        private IReceiptStorage _receiptStorage = TestPersistentReceiptStorage.Create();

        public string Name => "Mock";
        public DisconnectReason? DisconnectReason { get; private set; }

        public SyncPeerMock(ulong chainLength, bool withReceipts, Response flags, bool withWithdrawals = false)
        {
            _withReceipts = withReceipts;
            _withWithdrawals = withWithdrawals;
            _flags = flags;
            BuildTree(chainLength, withReceipts);
        }

        public SyncPeerMock(BlockTree blockTree, bool withReceipts, Response flags, UInt256 peerTotalDifficulty, bool withWithdrawals = false, IReceiptStorage? receiptStorage = null)
        {
            _withReceipts = withReceipts;
            _receiptStorage = receiptStorage!;
            _withWithdrawals = withWithdrawals;
            _flags = flags;
            BlockTree = blockTree;
            HeadNumber = BlockTree.Head!.Number;
            HeadHash = BlockTree.HeadHash!;
            TotalDifficulty = peerTotalDifficulty;
        }

        private void BuildTree(ulong chainLength, bool withReceipts)
        {
            _receiptStorage = TestPersistentReceiptStorage.Create();
            BlockTreeBuilder builder = Build.A.BlockTree(MainnetSpecProvider.Instance);
            if (withReceipts)
            {
                builder = builder.WithTransactions(_receiptStorage);
            }

            builder = builder.OfChainLength(chainLength, 0, 0, _withWithdrawals);
            BlockTree = builder.TestObject;

            HeadNumber = BlockTree.Head!.Number;
            HeadHash = BlockTree.HeadHash!;
            TotalDifficulty = BlockTree.GetTotalDifficulty(BlockTree.Head.Header) ?? 0;
        }

        public void ExtendTree(ulong newLength) =>
            BuildTree(newLength, _withReceipts);

        public Node Node { get; } = null!;
        public string ClientId { get; } = null!;
        public byte ProtocolVersion { get; } = default;
        public bool CanGetNodeData => true;
        public string ProtocolCode { get; } = null!;
        public Hash256? HeadHash { get; set; }
        public PublicKey Id => Node.Id;
        public ulong HeadNumber { get; set; }
        public UInt256? TotalDifficulty { get; set; }
        public bool IsInitialized { get; set; }
        public bool IsPriority { get; set; }

        public System.Collections.Concurrent.ConcurrentQueue<ulong> RequestedBodyNumbers { get; } = new();

        public async Task<OwnedBlockBodies> GetBlockBodies(IReadOnlyList<Hash256> blockHashes, CancellationToken token)
        {
            BlockBody[] headers = new BlockBody[blockHashes.Count];
            int i = 0;
            foreach (Hash256 blockHash in blockHashes)
            {
                Block block = BlockTree.FindBlock(blockHash, BlockTreeLookupOptions.None)!;
                RequestedBodyNumbers.Enqueue(block.Number);
                headers[i++] = block.Body;
            }

            using BlockBodiesMessage message = new(headers);
            byte[] messageSerialized = new byte[_bodiesSerializer.GetLength(message)];
            _bodiesSerializer.Serialize(messageSerialized, message);
            return await Task.FromResult(_bodiesSerializer.Deserialize(messageSerialized).Bodies!);
        }

        public async Task<IOwnedReadOnlyList<BlockHeader>?> GetBlockHeaders(ulong number, int maxBlocks, int skip, CancellationToken token)
        {
            bool justFirst = _flags.HasFlag(Response.JustFirst);
            bool timeoutOnFullBatch = _flags.HasFlag(Response.TimeoutOnFullBatch);

            if (timeoutOnFullBatch && number >= FullBatch)
            {
                throw new TimeoutException();
            }

            BlockHeader[] headers = new BlockHeader[maxBlocks];
            for (int i = 0; i < (justFirst ? 1 : maxBlocks); i++)
            {
                headers[i] = BlockTree.FindHeader(number + (ulong)i, BlockTreeLookupOptions.None)!;
            }

            using BlockHeadersMessage message = new(headers.ToPooledList());
            byte[] messageSerialized = new byte[_headersSerializer.GetLength(message)];
            _headersSerializer.Serialize(messageSerialized, message);
            return await Task.FromResult(_headersSerializer.Deserialize(messageSerialized).BlockHeaders);
        }

        public async Task<IOwnedReadOnlyList<TxReceipt[]?>> GetReceipts(IReadOnlyList<Hash256> blockHash, CancellationToken token)
        {
            TxReceipt[][] receipts = new TxReceipt[blockHash.Count][];
            int i = 0;
            foreach (Hash256 keccak in blockHash)
            {
                Block? block = BlockTree.FindBlock(keccak, BlockTreeLookupOptions.None);
                TxReceipt[] blockReceipts = _receiptStorage.Get(block!);
                receipts[i++] = blockReceipts;
            }

            using ReceiptsMessage message = new(receipts.ToPooledList<TxReceipt[]?>());
            byte[] messageSerialized = new byte[_receiptsSerializer.GetLength(message)];
            _receiptsSerializer.Serialize(messageSerialized, message);
            return await Task.FromResult(_receiptsSerializer.Deserialize(messageSerialized).TxReceipts);
        }

        public void Disconnect(DisconnectReason reason, string details) =>
            DisconnectReason = reason;

        public Task<IOwnedReadOnlyList<BlockHeader>?> GetBlockHeaders(Hash256 startHash, int maxBlocks, int skip, CancellationToken token) =>
            throw new NotImplementedException();

        public Task<BlockHeader?> GetHeadBlockHeader(Hash256? hash, CancellationToken token) =>
            throw new NotImplementedException();

        public void NotifyOfNewBlock(Block block, UInt256 totalDifficulty, SendBlockMode mode) =>
            throw new NotImplementedException();

        public void SendNewTransactions(ReadOnlySpan<Transaction> txs, bool sendFullTx) =>
            throw new NotImplementedException();

        public Task<IByteArrayList> GetNodeData(IReadOnlyList<Hash256> hashes, CancellationToken token) =>
            throw new NotImplementedException();

        public void RegisterSatelliteProtocol<T>(string protocol, T protocolHandler) where T : class =>
            throw new NotImplementedException();

        public bool TryGetSatelliteProtocol<T>(string protocol, out T protocolHandler) where T : class =>
            throw new NotImplementedException();
    }

    internal class ResponseBuilder(IBlockTree blockTree, Dictionary<ulong, Hash256> testHeaderMapping)
    {
        private static readonly ReceiptMessageDecoder ReceiptDecoder = new();

        private readonly IBlockTree _blockTree = blockTree;
        private readonly Dictionary<ulong, Hash256> _testHeaderMapping = testHeaderMapping;

        public async Task<IOwnedReadOnlyList<BlockHeader>?> BuildHeaderResponse(ulong startNumber, int number, Response flags)
        {
            bool consistent = flags.HasFlag(Response.Consistent);
            bool justFirst = flags.HasFlag(Response.JustFirst);
            bool allKnown = flags.HasFlag(Response.AllKnown);
            bool timeoutOnFullBatch = flags.HasFlag(Response.TimeoutOnFullBatch);
            bool withTransaction = flags.HasFlag(Response.WithTransactions);

            if (timeoutOnFullBatch && number >= FullBatch)
            {
                throw new TimeoutException();
            }

            BlockHeader startBlock = _blockTree.FindHeader(_testHeaderMapping[startNumber], BlockTreeLookupOptions.None)
                ?? throw new($"Null start block {startNumber} {_testHeaderMapping[startNumber]}");

            BlockHeader[] headers = new BlockHeader[number];
            headers[0] = startBlock;
            if (!justFirst)
            {
                for (int i = 1; i < number; i++)
                {
                    Hash256 receiptRoot = i == 1 ? Keccak.EmptyTreeHash : new Hash256("0x9904791428367d3f36f2be68daf170039dd0b3d6b23da00697de816a05fb5cc1");
                    BlockHeaderBuilder blockHeaderBuilder = consistent
                        ? Build.A.BlockHeader.WithReceiptsRoot(receiptRoot).WithParent(headers[i - 1])
                        : Build.A.BlockHeader.WithReceiptsRoot(receiptRoot).WithNumber(headers[i - 1].Number + 1);

                    if (flags.HasFlag(Response.ValidTimestamps))
                        blockHeaderBuilder.WithTimestamp(headers[i - 1].Timestamp + 1);

                    if (withTransaction)
                    {
                        // We don't know the TX root yet, it should be populated by `BuildBlocksResponse` and `BuildReceiptsResponse`.
                        blockHeaderBuilder.WithTransactionsRoot(Keccak.Compute("something"));
                        blockHeaderBuilder.WithReceiptsRoot(Keccak.Compute("something"));
                    }

                    BlockHeader header = blockHeaderBuilder.TestObject;
                    if (consistent && !_bodies.ContainsKey(header.Hash!))
                    {
                        Block block = BuildBlockForHeader(header, i, withTransaction);
                        _bodies[header.Hash!] = block.Body;
                    }
                    headers[i] = header;

                    if (allKnown)
                    {
                        _blockTree.SuggestHeader(header);
                    }

                    _testHeaderMapping[startNumber + (ulong)i] = headers[i].Hash!;
                }
            }

            foreach (BlockHeader header in headers)
            {
                _headers[header.Hash!] = header;
            }

            using BlockHeadersMessage message = new(headers.ToPooledList());
            byte[] messageSerialized = new byte[_headersSerializer.GetLength(message)];
            _headersSerializer.Serialize(messageSerialized, message);
            return await Task.FromResult(_headersSerializer.Deserialize(messageSerialized).BlockHeaders);
        }

        private readonly BlockHeadersMessageSerializer _headersSerializer = new();
        private readonly BlockBodiesMessageSerializer _bodiesSerializer = new();
        private readonly ReceiptsMessageSerializer _receiptsSerializer = new(MainnetSpecProvider.Instance);
        private readonly ReceiptsMessageInnerSerializer69 _receiptsSerializer69 = new(MainnetSpecProvider.Instance);
        private readonly Dictionary<Hash256, BlockHeader> _headers = [];
        private readonly Dictionary<Hash256, BlockBody> _bodies = [];

        public async Task<OwnedBlockBodies> BuildBlocksResponse(IList<Hash256> blockHashes, Response flags)
        {
            bool consistent = flags.HasFlag(Response.Consistent);
            bool justFirst = flags.HasFlag(Response.JustFirst);
            bool allKnown = flags.HasFlag(Response.AllKnown);
            bool timeoutOnFullBatch = flags.HasFlag(Response.TimeoutOnFullBatch);
            bool withTransactions = flags.HasFlag(Response.WithTransactions);

            if (timeoutOnFullBatch && blockHashes.Count >= FullBatch)
            {
                throw new TimeoutException();
            }

            BlockHeader[] blockHeaders = new BlockHeader[blockHashes.Count];
            BlockBody[] blockBodies = new BlockBody[blockHashes.Count];

            for (int i = 0; i < blockHashes.Count; i++)
            {
                if (consistent && _headers.TryGetValue(blockHashes[i], out BlockHeader? value))
                {
                    blockHeaders[i] = value;
                }
                else
                {
                    blockHeaders[i] = Build.A.BlockHeader.WithNumber(blockHeaders[i - 1].Number + 1).WithHash(blockHashes[i]).TestObject;
                }
                _headers[blockHashes[i]] = blockHeaders[i];
                BlockHeader header = blockHeaders[i];

                BlockBody body = consistent
                    ? _bodies[blockHashes[i]]
                    : BuildBlockForHeader(header, i, withTransactions).Body;

                _testHeaderMapping[header.Number] = header.Hash!;

                blockBodies[i] = body;
                _bodies[blockHashes[i]] = blockBodies[i];

                if (allKnown)
                {
                    _blockTree.SuggestBlock(new Block(header, body));
                }

                if (justFirst) break;
            }

            using BlockBodiesMessage message = new(blockBodies);
            byte[] messageSerialized = new byte[_bodiesSerializer.GetLength(message)];
            _bodiesSerializer.Serialize(messageSerialized, message);
            return await Task.FromResult(_bodiesSerializer.Deserialize(messageSerialized).Bodies!);
        }

        private Block BuildBlockForHeader(BlockHeader header, int txSeed, bool withTransactions)
        {
            BlockBuilder blockBuilder = Build.A.Block.WithHeader(header);

            if (withTransactions && header.TxRoot != Keccak.EmptyTreeHash)
            {
                blockBuilder.WithTransactions(
                    Build.A.Transaction.WithValue(txSeed * 2).SignedAndResolved().TestObject,
                    Build.A.Transaction.WithValue(txSeed * 2 + 1).SignedAndResolved().TestObject);
            }

            Block block = blockBuilder.TestObject;
            return block;
        }

        public async Task<IOwnedReadOnlyList<TxReceipt[]?>> BuildReceiptsResponse(IList<Hash256> blockHashes, Response flags = Response.AllCorrect, bool eth69 = false)
        {
            TxReceipt[][] receipts = new TxReceipt[blockHashes.Count][];
            for (int i = 0; i < receipts.Length; i++)
            {
                BlockBody body = _bodies[blockHashes[i]];
                ulong blockNumber = _headers[blockHashes[i]].Number;
                receipts[i] = body.Transactions
                    .Select(t =>
                    {
                        ReceiptBuilder builder = Build.A.Receipt
                            .WithBlockNumber(blockNumber)
                            .WithStatusCode(StatusCode.Success)
                            .WithGasUsed(10)
                            .WithGasUsedTotal(10)
                            .WithLogs(Build.A.LogEntry.WithAddress(t.SenderAddress!).WithTopics(TestItem.KeccakA).TestObject);
                        if (!eth69) builder.WithBloom(Bloom.Empty);
                        return builder.TestObject;
                    })
                    .ToArray();

                _headers[blockHashes[i]].ReceiptsRoot = flags.HasFlag(Response.IncorrectReceiptRoot)
                    ? Keccak.EmptyTreeHash
                    : ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec((ForkActivation)blockNumber), receipts[i], ReceiptDecoder);
            }

            ReceiptsMessageSerializer serializer = eth69 ? _receiptsSerializer69 : _receiptsSerializer;
            using ReceiptsMessage message = new(receipts.ToPooledList<TxReceipt[]?>());
            byte[] messageSerialized = new byte[serializer.GetLength(message)];
            serializer.Serialize(messageSerialized, message);
            return await Task.FromResult(serializer.Deserialize(messageSerialized).TxReceipts);
        }

        public BlockHeader? GetHeader(Hash256 hash) =>
            _headers.TryGetValue(hash, out BlockHeader? header) ? header : _blockTree.FindHeader(hash, BlockTreeLookupOptions.None)!;
    }

    [Test]
    public async Task Validated_body_head_update_preserves_a_concurrent_protocol_announcement(
        [Values] bool merge, [Values] bool interleave, [Values] bool higherNumber)
    {
        await using IContainer node = CreateNode(builder =>
        {
            builder.AddSingleton<IBlockValidator, BlockValidator>();
            if (merge)
                builder.AddSingleton<IBeaconPivot>(Substitute.For<IBeaconPivot>())
                    .AddSingleton<IInvalidChainTracker>(Substitute.For<IInvalidChainTracker>())
                    .AddSingleton<BlockDownloader, MergeBlockDownloader>();
        });
        Context context = node.Resolve<Context>();
        ISyncPeer headerPeer = Substitute.For<ISyncPeer>();
        headerPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        headerPeer.HeadNumber.Returns(1000UL);
        headerPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => context.ResponseBuilder.BuildHeaderResponse(call.ArgAt<ulong>(0), call.ArgAt<int>(1),
                Response.AllCorrect | Response.ValidTimestamps));
        context.ConfigureBestPeer(new PeerInfo(headerPeer));
        using BlocksRequest request = (await context.Feed.PrepareRequest())!;
        BlockHeader first = request.BodiesRequests[0];
        using SyncPeerPoolTests.HeadRacePeer remote = new(context.BlockTree.Genesis!.Hash!, 0);
        remote.Peer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(call => context.ResponseBuilder.BuildBlocksResponse(call.ArgAt<IList<Hash256>>(0),
                Response.AllCorrect | Response.JustFirst));
        PeerInfo bodyPeer = new(remote.Peer);
        await context.ForwardSyncFeedComponent.Downloader.Dispatch(bodyPeer, request, default);
        context.Feed.HandleResponse(request, bodyPeer);
        if (interleave)
            remote.OnNumberRead = () => remote.Protocol.SetHead(TestItem.KeccakB, higherNumber ? 20UL : 0UL);

        using BlocksRequest? next = await context.Feed.PrepareRequest();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.BlockTree.FindBlock(first.Hash!, BlockTreeLookupOptions.None)!.Hash, Is.EqualTo(first.Hash));
            Assert.That(remote.Protocol.HeadHash, Is.EqualTo(interleave ? TestItem.KeccakB : first.Hash));
            Assert.That(remote.Protocol.HeadNumber, Is.EqualTo(interleave ? higherNumber ? 20UL : 0UL : first.Number));
        }
    }

    public enum HeaderFault { None, Hash, Timestamp }

    [Test]
    public async Task Validated_body_credits_its_serving_peer([Values] bool merge, [Values] HeaderFault fault,
        [Values(AllocationContexts.Bodies, AllocationContexts.Receipts)] AllocationContexts lateContext)
    {
        await using IContainer node = CreateNode(builder =>
        {
            builder.AddSingleton<IBlockValidator, BlockValidator>();
            if (merge)
                builder.AddSingleton<IBeaconPivot>(Substitute.For<IBeaconPivot>())
                    .AddSingleton<IInvalidChainTracker>(Substitute.For<IInvalidChainTracker>())
                    .AddSingleton<BlockDownloader, MergeBlockDownloader>();
        });
        Context context = node.Resolve<Context>();
        ISyncPeer headerPeer = Substitute.For<ISyncPeer>();
        headerPeer.TotalDifficulty.Returns(UInt256.MaxValue);
        headerPeer.HeadNumber.Returns(1000UL);
        headerPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => context.ResponseBuilder.BuildHeaderResponse(call.ArgAt<ulong>(0), call.ArgAt<int>(1), Response.AllCorrect | Response.ValidTimestamps));
        PeerInfo headerPeerInfo = new(headerPeer);
        context.ConfigureBestPeer(headerPeerInfo);
        ISyncPeer bodyPeer = Substitute.For<ISyncPeer>();
        bodyPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(call => context.ResponseBuilder.BuildBlocksResponse(call.ArgAt<IList<Hash256>>(0), Response.AllCorrect | Response.JustFirst));
        PeerInfo bodyPeerInfo = new(bodyPeer);

        using BlocksRequest request = (await context.Feed.PrepareRequest())!;
        BlockHeader first = request.BodiesRequests[0];
        Hash256 requestedHash = first.Hash!;
        await context.ForwardSyncFeedComponent.Downloader.Dispatch(bodyPeerInfo, request, default);
        Assert.That(node.Resolve<IBlockValidator>().ValidateSuggestedBlock(new Block(first, request.OwnedBodies!.Bodies[0]!),
            context.BlockTree.FindHeader(first.ParentHash!)!, out string? validationError), Is.True, validationError);
        using CancellationTokenSource dispatchStop = new(TimeSpan.FromSeconds(30));
        TaskCompletionSource<OwnedBlockBodies> lateReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<IOwnedReadOnlyList<TxReceipt[]?>> lateReceipts = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource lateSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bodyPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            lateSent.TrySetResult();
            return lateReply.Task;
        });
        bodyPeer.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            lateSent.TrySetResult();
            return lateReceipts.Task;
        });
        BlockInfo info = new(first.Hash!, UInt256.Zero) { BlockNumber = first.Number };
        using FastBlocksBatch outstanding = lateContext == AllocationContexts.Bodies
            ? new BodiesSyncBatch([info]) : new ReceiptsSyncBatch([info]);
        ISyncPeerPool issuedPool = SyncPeerPoolTests.CreateIssuedRequestPool(bodyPeerInfo);
        Task outstandingDownload = outstanding is BodiesSyncBatch bodies
            ? SyncDispatcherTests.DispatchOnce(bodies, new BodiesSyncDownloader(LimboLogs.Instance), issuedPool, lateContext, dispatchStop.Token)
            : SyncDispatcherTests.DispatchOnce((ReceiptsSyncBatch)outstanding, new ReceiptsSyncDispatcher(LimboLogs.Instance), issuedPool, lateContext, dispatchStop.Token);
        await lateSent.Task.WaitAsync(dispatchStop.Token);
        bodyPeerInfo.RecordNoProgress(AllocationContexts.Bodies);
        bodyPeerInfo.RecordNoProgress(AllocationContexts.Receipts);
        context.ConfigureBestPeer(bodyPeerInfo);
        ValidatedBodyFeed feed = new(request, context.Feed);
        try
        {
            using CancellationTokenSource progressStop = CancellationTokenSource.CreateLinkedTokenSource(dispatchStop.Token);
            await using SyncDispatcher<BlocksRequest> dispatcher = new(new TestSyncConfig(), feed,
                Substitute.For<ISyncDownloader<BlocksRequest>>(), context.PeerPool,
                new StaticPeerAllocationStrategyFactory<BlocksRequest>(FirstFree.Instance), LimboLogs.Instance);
            feed.Activate();
            Task running = dispatcher.Start(progressStop.Token);
            try
            {
                await Task.WhenAny(running, feed.Accounted.Task).WaitAsync(dispatchStop.Token);
                if (running.IsCompleted) await running;
                Assert.That(feed.Accounted.Task.IsCompleted, Is.True);
            }
            finally
            {
                await progressStop.CancelAsync();
                await running;
            }
        }
        finally
        {
            if (lateContext == AllocationContexts.Bodies) lateReply.TrySetException(new TimeoutException());
            else lateReceipts.TrySetException(new TimeoutException());
            await outstandingDownload;
        }
        Assert.That(outstanding.RequestTimedOut, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bodyPeerInfo.ServedHeadNumber, Is.Zero);
            Assert.That(bodyPeerInfo.HasWeakness(AllocationContexts.Bodies), Is.False,
                "a pre-progress request cannot restore timeout evidence after validated matching-context work");
            Assert.That(bodyPeerInfo.HasNoProgress(AllocationContexts.Receipts), Is.True);
            Assert.That(bodyPeerInfo.HasWeakness(AllocationContexts.Receipts), Is.True);
            Assert.That(bodyPeerInfo.HasTimeoutEvidence, Is.EqualTo(lateContext == AllocationContexts.Receipts),
                "body progress cannot fence an already-issued receipt timeout");
            Assert.That(request.VerifiedProgressContexts, Is.EqualTo(AllocationContexts.Bodies),
                "the validated body must not manufacture receipt or BAL progress");
        }
        if (fault == HeaderFault.Hash) first.Hash = TestItem.KeccakA;
        if (fault == HeaderFault.Timestamp) first.Timestamp = 0;
        // The forward headers come from the header peer again; the body peer advertises no head to serve them.
        context.ConfigureBestPeer(headerPeerInfo);
        using BlocksRequest? next = await context.Feed.PrepareRequest();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.BlockTree.FindBlock(requestedHash, BlockTreeLookupOptions.None) is not null, Is.EqualTo(fault == HeaderFault.None));
            Assert.That(bodyPeerInfo.ServedHeadNumber, Is.EqualTo(fault == HeaderFault.None ? first.Number : 0UL));
        }
    }

    private sealed class ValidatedBodyFeed(BlocksRequest request, ISyncFeed<BlocksRequest> productionFeed) : SyncFeed<BlocksRequest>
    {
        private bool _issued;
        public TaskCompletionSource Accounted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool IsMultiFeed => false;
        public override AllocationContexts Contexts => AllocationContexts.Blocks;
        public override string FeedName => nameof(ValidatedBodyFeed);
        public override void SyncModeSelectorOnChanged(SyncMode current) { }
        public override async Task<BlocksRequest> PrepareRequest(CancellationToken token = default)
        {
            if (!_issued)
            {
                _issued = true;
                return request;
            }
            Accounted.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return null!;
        }
        public override SyncResponseHandlingResult HandleResponse(BlocksRequest response, PeerInfo? peer = null) =>
            productionFeed.HandleResponse(response, peer);
    }
}
