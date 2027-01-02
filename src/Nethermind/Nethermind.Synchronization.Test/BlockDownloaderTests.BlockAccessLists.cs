// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.History;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.InvalidChainTracker;
using Nethermind.Network.Contract.P2P;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.Blocks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using Nethermind.Synchronization.Reporting;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using IContainer = Autofac.IContainer;

namespace Nethermind.Synchronization.Test;

public partial class BlockDownloaderTests
{
    [TestCase(false, false, false, false)]
    [TestCase(true, false, false, false)]
    [TestCase(false, true, false, false)]
    // Having served the block's body, the peer has the block, so withholding its list is a breach.
    [TestCase(false, false, true, false)]
    // A peer ahead of our local head may have pruned the list while retaining the body.
    [TestCase(false, false, true, true)]
    [TestCase(true, false, true, true)]
    // An advertised head past our best known header does not move the block out of the serving window.
    [TestCase(false, false, true, true, false)]
    // Processing can go ahead without the list, so the peer may still be backfilling it.
    [TestCase(false, false, true, false, true, true)]
    // Missed slots leave the block inside the height window yet older than the retention period.
    [TestCase(false, false, true, false, true, false, true)]
    // A block that can execute without its list is not held back, which the warning says.
    [TestCase(true, false, true, false, true, true)]
    // During beacon sync the best known header follows the downloaded blocks; the beacon head marks the chain tip.
    [TestCase(false, false, true, true, true, false, false, true)]
    public async Task Reports_peer_returning_unavailable_block_access_list(bool isStatic, bool isTrusted, bool peerServedBody, bool peerPastRetention, bool peerHeadKnown = true, bool processing = false, bool pastRetentionPeriod = false, bool farHeadIsBeacon = false)
    {
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        IForwardHeaderProvider forwardHeaderProvider = Substitute.For<IForwardHeaderProvider>();
        IBlockTree farKnownBlockTree = Substitute.For<IBlockTree>();
        farKnownBlockTree.BestKnownNumber.Returns(farHeadIsBeacon ? 2UL : ulong.MaxValue);
        farKnownBlockTree.BestKnownBeaconNumber.Returns(farHeadIsBeacon ? ulong.MaxValue : 0UL);
        ulong retentionSeconds = HistoryRetentionConstants.HistoryPruneEpochs * 32 * new BlocksConfig().SecondsPerSlot;
        ulong now = HeaderTimestamp + (pastRetentionPeriod ? retentionSeconds + 1 : retentionSeconds);
        await using IContainer node = CreateFastSyncNode(configurer: builder =>
        {
            builder
                .AddSingleton<IForwardHeaderProvider>(forwardHeaderProvider)
                .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger)))
                .AddSingleton<ITimestamper>(new ManualTimestamper(DateTime.UnixEpoch.AddSeconds(now)));
            if (peerPastRetention && peerHeadKnown)
            {
                builder.AddSingleton<BlockAccessListServingWindow, IHistoryPruner, ISpecProvider, ITimestamper, IBlocksConfig>(
                    (historyPruner, specProvider, timestamper, blocksConfig) => new(farKnownBlockTree, historyPruner, specProvider, timestamper, blocksConfig));
            }

            if (processing) builder.AddSingleton<BlockDownloader, AccessListOnProcessingBlockDownloader>();
        });
        Context ctx = node.Resolve<Context>();
        ctx.StateMissing = !processing;
        byte[] servedAccessList = [0xc0];
        ConfigureBlockAccessListRequest(ctx, forwardHeaderProvider, TestItem.KeccakA, Keccak.Compute(servedAccessList));
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.ProtocolVersion.Returns(EthVersions.Eth71);
        syncPeer.HeadNumber.Returns(peerPastRetention ? ulong.MaxValue : 2UL);
        syncPeer.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303, isStatic) { IsTrusted = isTrusted });
        PeerInfo peerInfo = new(syncPeer);
        ctx.PeerPool.InitializedPeers.Returns([peerInfo]);

        using BlocksRequest bodyRequest = (await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None))!;
        if (peerServedBody)
        {
            bodyRequest.OwnedBodies = new OwnedBlockBodies([new BlockBody(), new BlockBody()]);
            ctx.ForwardSyncFeedComponent.BlockDownloader.HandleResponse(bodyRequest, peerInfo);
        }

        // Serving one list does not offset withholding another, and a repeated answer does not repeat the warning.
        byte[]?[][] responses = [[null, servedAccessList], [null]];
        List<SyncResponseHandlingResult> results = [];
        foreach (byte[]?[] response in responses)
        {
            // A peer that answers without a list the block can execute without sleeps for lists until the pool wakes it.
            peerInfo.TryToWakeUp(DateTime.UtcNow, TimeSpan.Zero);
            using BlocksRequest request = (await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None))!;
            request.BlockAccessLists = BuildBlockAccessLists(response);
            results.Add(ctx.ForwardSyncFeedComponent.BlockDownloader.HandleResponse(request, peerInfo));
        }

        bool breach = peerServedBody && !(peerPastRetention && peerHeadKnown) && !processing && !pastRetentionPeriod;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results, Is.All.EqualTo(processing ? SyncResponseHandlingResult.OK : SyncResponseHandlingResult.LesserQuality));
            // Only a withheld list that the block can execute without puts the peer to sleep for lists.
            Assert.That(peerInfo.IsAsleep(AllocationContexts.BlockAccessLists), Is.EqualTo(processing));
            ctx.PeerPool.Received(breach ? responses.Length : 0).ReportBreachOfProtocol(
                Arg.Any<PeerInfo>(),
                Arg.Any<DisconnectReason>(),
                Arg.Any<string>());
            logger.Received(isStatic || isTrusted ? 1 : 0).Warn(Arg.Is<string>(message =>
                message.Contains("block access list") && message.Contains("sync cannot pass this block") != processing));
        }
    }

    [Test]
    public async Task Prepares_only_one_download_type_per_request()
    {
        IForwardHeaderProvider forwardHeaderProvider = Substitute.For<IForwardHeaderProvider>();
        await using IContainer node = CreateFastSyncNode(configurer: builder => builder.AddSingleton<IForwardHeaderProvider>(forwardHeaderProvider));
        Context ctx = node.Resolve<Context>();
        ctx.StateMissing = true;
        ConfigureBlockAccessListRequest(ctx, forwardHeaderProvider);

        using BlocksRequest bodyRequest = (await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bodyRequest.BodiesRequests.Count, Is.EqualTo(1));
            Assert.That(bodyRequest.BlockAccessListsRequests.Count, Is.EqualTo(0));
            Assert.That(bodyRequest.ReceiptsRequests.Count, Is.EqualTo(0));
        }

        using BlocksRequest blockAccessListRequest = (await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockAccessListRequest.BodiesRequests.Count, Is.EqualTo(0));
            Assert.That(blockAccessListRequest.BlockAccessListsRequests.Count, Is.EqualTo(1));
            Assert.That(blockAccessListRequest.ReceiptsRequests.Count, Is.EqualTo(0));
        }

        BlocksRequest? noRequest = await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None);

        Assert.That(noRequest, Is.Null);
    }

    [Test]
    public async Task Sizes_each_request_type_by_the_peers_that_serve_it([Values] bool blockAccessListsPeerFree)
    {
        IForwardHeaderProvider forwardHeaderProvider = Substitute.For<IForwardHeaderProvider>();
        await using IContainer node = CreateFastSyncNode(configurer: builder => builder.AddSingleton<IForwardHeaderProvider>(forwardHeaderProvider));
        Context ctx = node.Resolve<Context>();
        ctx.StateMissing = true;
        ConfigureBlockAccessListRequest(ctx, forwardHeaderProvider);
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.ProtocolVersion.Returns(blockAccessListsPeerFree ? EthVersions.Eth71 : EthVersions.Eth70);
        syncPeer.IsInitialized.Returns(true);
        ctx.PeerPool.InitializedPeers.Returns([new PeerInfo(syncPeer)]);

        using BlocksRequest bodyRequest = (await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None))!;
        using BlocksRequest blockAccessListRequest = (await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None))!;

        await ctx.PeerPool.Received().EstimateRequestLimit(RequestType.Bodies, BlocksSyncPeerAllocationStrategyFactory.AllocationStrategy, AllocationContexts.Blocks, Arg.Any<CancellationToken>());
        await ctx.PeerPool.Received().EstimateRequestLimit(RequestType.Receipts, BlocksSyncPeerAllocationStrategyFactory.ReceiptsAllocationStrategy, AllocationContexts.Blocks, Arg.Any<CancellationToken>());
        // Without a free eth/71 peer the estimate would only wait for an allocation, so the default size is used.
        await ctx.PeerPool.Received(blockAccessListsPeerFree ? 1 : 0).EstimateRequestLimit(RequestType.BlockAccessLists, BlocksSyncPeerAllocationStrategyFactory.BlockAccessListsAllocationStrategy, AllocationContexts.BlockAccessLists, Arg.Any<CancellationToken>());
        Assert.That(blockAccessListRequest.BlockAccessListsRequests.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task Full_sync_processing_does_not_request_block_access_lists()
    {
        IForwardHeaderProvider forwardHeaderProvider = Substitute.For<IForwardHeaderProvider>();
        await using IContainer node = CreateNode(builder => builder.AddSingleton<IForwardHeaderProvider>(forwardHeaderProvider));
        Context ctx = node.Resolve<Context>();
        ConfigureBlockAccessListRequest(ctx, forwardHeaderProvider);

        using BlocksRequest bodyRequest = (await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bodyRequest.BodiesRequests.Count, Is.EqualTo(1));
            Assert.That(bodyRequest.BlockAccessListsRequests.Count, Is.EqualTo(0));
        }

        BlocksRequest? noRequest = await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None);

        Assert.That(noRequest, Is.Null);
    }

    [Test]
    public async Task Full_sync_processing_satisfies_block_without_downloaded_block_access_list()
    {
        IForwardHeaderProvider forwardHeaderProvider = Substitute.For<IForwardHeaderProvider>();
        await using IContainer node = CreateNode(builder => builder.AddSingleton<IForwardHeaderProvider>(forwardHeaderProvider));
        Context ctx = node.Resolve<Context>();
        ConfigureBlockAccessListRequest(ctx, forwardHeaderProvider);

        BlocksRequest bodyRequest = (await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None))!;
        bodyRequest.OwnedBodies = new OwnedBlockBodies([new BlockBody()]);

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        PeerInfo peerInfo = new(syncPeer);

        SyncResponseHandlingResult result = ctx.ForwardSyncFeedComponent.BlockDownloader.HandleResponse(bodyRequest, peerInfo);
        BlocksRequest? noRequest = await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(noRequest, Is.Null);
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Does_not_request_block_access_lists_from_pre_eth71_peer()
    {
        IForwardHeaderProvider forwardHeaderProvider = Substitute.For<IForwardHeaderProvider>();
        await using IContainer node = CreateFastSyncNode(configurer: builder => builder.AddSingleton<IForwardHeaderProvider>(forwardHeaderProvider));
        Context ctx = node.Resolve<Context>();
        ctx.StateMissing = true;
        ConfigureBlockAccessListRequest(ctx, forwardHeaderProvider);

        BlocksRequest request = (await ctx.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None))!;
        request.BodiesRequests.Dispose();
        request.BodiesRequests = new ArrayPoolList<BlockHeader>(0);
        request.ReceiptsRequests.Dispose();
        request.ReceiptsRequests = new ArrayPoolList<BlockHeader>(0);

        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.ProtocolVersion.Returns(EthVersions.Eth70);
        PeerInfo peerInfo = new(syncPeer);

        await ctx.ForwardSyncFeedComponent.Downloader.Dispatch(peerInfo, request, CancellationToken.None);
        SyncResponseHandlingResult result = ctx.ForwardSyncFeedComponent.BlockDownloader.HandleResponse(request, peerInfo);

        Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
        await syncPeer.DidNotReceive().GetBlockAccessLists(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>());
        ctx.PeerPool.DidNotReceive().ReportBreachOfProtocol(
            Arg.Any<PeerInfo>(),
            Arg.Any<DisconnectReason>(),
            Arg.Any<string>());
    }

    public enum AccessListSource { Served, Withheld, EmptyReply, ServedByOtherPeer, WithheldByAllPeers, NoEth71Peer, OutsideServingWindow, Stored }

    [TestCase(false, false, AccessListSource.Served)]
    [TestCase(true, false, AccessListSource.Served)]
    [TestCase(false, true, AccessListSource.Served)]
    [TestCase(true, true, AccessListSource.Withheld)]
    [TestCase(true, false, AccessListSource.EmptyReply)]
    // A peer that answered without the list sleeps for lists, so the retry goes to another peer.
    [TestCase(true, false, AccessListSource.ServedByOtherPeer)]
    // Each peer is asked once, up to the retry cap.
    [TestCase(true, false, AccessListSource.WithheldByAllPeers)]
    [TestCase(true, false, AccessListSource.NoEth71Peer)]
    [TestCase(false, true, AccessListSource.OutsideServingWindow)]
    // The list of a beacon body from engine_newPayload is already in the store.
    [TestCase(true, false, AccessListSource.Stored)]
    public async Task Full_sync_downloads_access_lists_of_executed_blocks_when_execution_uses_them(
        bool parallelExecution, bool batchRead, AccessListSource source)
    {
        // A far beacon head puts the block below the serving window, where peers may have pruned its list.
        IBlockTree farBeaconBlockTree = Substitute.For<IBlockTree>();
        farBeaconBlockTree.BestKnownBeaconNumber.Returns(ulong.MaxValue);
        CountingBlockAccessListStore? countingStore = null;
        await using CatchUp catchUp = CreateCatchUp(1, reconstruct: false,
            new BlocksConfig { ParallelExecution = parallelExecution, ParallelExecutionBatchRead = batchRead },
            builder =>
            {
                builder.AddDecorator<IBlockAccessListStore>((_, inner) => countingStore = new CountingBlockAccessListStore(inner));
                if (source == AccessListSource.OutsideServingWindow)
                {
                    builder.AddSingleton<BlockAccessListServingWindow, IHistoryPruner, ISpecProvider, ITimestamper, IBlocksConfig>(
                        (historyPruner, specProvider, timestamper, blocksConfig) => new(farBeaconBlockTree, historyPruner, specProvider, timestamper, blocksConfig));
                }
            });
        if (source == AccessListSource.NoEth71Peer) catchUp.Peer.SyncPeer.ProtocolVersion.Returns(EthVersions.Eth70);
        bool served = source is AccessListSource.Served or AccessListSource.ServedByOtherPeer;
        Block block = catchUp.Blocks[0];
        PeerInfo[] peers = [catchUp.Peer, .. Enumerable.Range(0, source switch
        {
            AccessListSource.ServedByOtherPeer => 1,
            AccessListSource.WithheldByAllPeers => 3,
            _ => 0,
        }).Select(_ => CreateBlockAccessListsPeer(block.Number))];
        catchUp.Ctx.PeerPool.InitializedPeers.Returns(peers);
        if (source == AccessListSource.Stored) catchUp.BalStore.Insert(block.Number, block.Hash!, catchUp.Bal);
        bool suggested = false;
        catchUp.Ctx.BlockTree.NewBestSuggestedBlock += (_, args) => suggested |= args.Block.Hash == block.Hash;

        BlocksRequest bodyRequest = (await catchUp.Downloader.PrepareRequest(CancellationToken.None))!;
        bodyRequest.OwnedBodies = new OwnedBlockBodies([block.Body]);
        catchUp.Downloader.HandleResponse(bodyRequest, catchUp.Peer);

        int accessListRequests = 0;
        while (accessListRequests < 4 && await catchUp.Downloader.PrepareRequest(CancellationToken.None) is { } request)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request.BlockAccessListsRequests, Has.Count.EqualTo(1));
                Assert.That(request.ReceiptsRequests, Is.Empty);
                Assert.That(suggested, Is.False);
            }
            // The allocation takes the awake list peers in turn.
            PeerInfo peer = peers[accessListRequests];
            bool servedNow = source == AccessListSource.Served || (source == AccessListSource.ServedByOtherPeer && peer != catchUp.Peer);
            accessListRequests++;
            request.BlockAccessLists = source == AccessListSource.EmptyReply ? BuildBlockAccessLists() : BuildBlockAccessLists(servedNow ? catchUp.Bal : null);
            SyncResponseHandlingResult result = catchUp.Downloader.HandleResponse(request, peer);
            using (Assert.EnterMultipleScope())
            {
                // A weak peer sleeps for bodies too, which would hold back each retry of a list that the block does not need.
                Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK));
                Assert.That(peer.IsAsleep(AllocationContexts.BlockAccessLists), Is.EqualTo(!servedNow));
            }
        }

        bool usesAccessLists = parallelExecution || batchRead;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(suggested, Is.True);
            // An unserved list does not hold the block back: it executes without one when no awake list peer is left,
            // after the retry cap, or at once without an eth/71 peer.
            Assert.That(accessListRequests, Is.EqualTo(!usesAccessLists ? 0 : source switch
            {
                AccessListSource.Served or AccessListSource.Withheld or AccessListSource.EmptyReply => 1,
                AccessListSource.ServedByOtherPeer => 2,
                AccessListSource.WithheldByAllPeers => 3,
                _ => 0,
            }));
            // The store is checked once, when the block enters the download buffer, not on each request.
            Assert.That(countingStore!.ExistsCalls, Is.EqualTo(1));
            Assert.That(catchUp.BalStore.Exists(block.Number, block.Hash!), Is.EqualTo((usesAccessLists && served) || source == AccessListSource.Stored));
        }
    }

    [Test]
    public async Task Keeps_a_downloaded_access_list_only_in_an_encoding_newPayload_accepts([Values] bool canonical)
    {
        // Either list matches the header's commitment.
        byte[] accessList = canonical ? BlockAccessListEncodings.Canonical : BlockAccessListEncodings.LeadingZero;
        await using CatchUp catchUp = CreateCatchUp(1, reconstruct: false, new BlocksConfig { ParallelExecution = true }, blockAccessList: accessList);
        Block block = catchUp.Blocks[0];
        bool suggested = false;
        catchUp.Ctx.BlockTree.NewBestSuggestedBlock += (_, args) => suggested |= args.Block.Hash == block.Hash;

        BlocksRequest bodyRequest = (await catchUp.Downloader.PrepareRequest(CancellationToken.None))!;
        bodyRequest.OwnedBodies = new OwnedBlockBodies([block.Body]);
        catchUp.Downloader.HandleResponse(bodyRequest, catchUp.Peer);
        BlocksRequest accessListRequest = (await catchUp.Downloader.PrepareRequest(CancellationToken.None))!;
        Assert.That(accessListRequest.BlockAccessListsRequests, Has.Count.EqualTo(1));
        accessListRequest.BlockAccessLists = BuildBlockAccessLists(accessList);

        SyncResponseHandlingResult result = catchUp.Downloader.HandleResponse(accessListRequest, catchUp.Peer);
        using BlocksRequest? next = await catchUp.Downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(canonical ? SyncResponseHandlingResult.OK : SyncResponseHandlingResult.LesserQuality));
            catchUp.Ctx.PeerPool.Received(canonical ? 0 : 1).ReportBreachOfProtocol(
                catchUp.Peer,
                DisconnectReason.ForwardSyncFailed,
                Arg.Is<string>(static message => message.Contains("error decoding block access list")));
            // A rejected list is requested again rather than attached to the block.
            Assert.That(next?.BlockAccessListsRequests.Count ?? 0, Is.EqualTo(canonical ? 0 : 1));
            Assert.That(suggested, Is.EqualTo(canonical));
            Assert.That(catchUp.BalStore.Exists(block.Number, block.Hash!), Is.EqualTo(canonical));
        }
    }

    public enum UnservedReply { Withheld, Empty }

    [Test]
    public async Task Marks_an_invalid_block_whose_required_access_list_is_not_served([Values] UnservedReply reply)
    {
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes, (InvalidBlock, TestItem.KeccakA));
        BlockDownloader downloader = container.Resolve<Context>().ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(1);

        await ServeBodies(downloader, peer, InvalidBlock);
        using BlocksRequest? next = await AnswerAccessLists(downloader, peer, reply == UnservedReply.Empty ? [] : [null]);
        using BlocksRequest? later = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.Resolve<IInvalidChainTracker>().IsOnKnownInvalidChain(hashes[0], out _), Is.True);
            Assert.That(next, Is.Null);
            Assert.That(later, Is.Null);
            Assert.That(container.Resolve<ValidationCounter>().Count, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Marks_an_invalid_block_when_the_feed_falls_asleep_after_its_access_list_is_withheld()
    {
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes, (InvalidBlock, TestItem.KeccakA));
        BlockDownloader downloader = container.Resolve<Context>().ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(1);

        await ServeBodies(downloader, peer, InvalidBlock);
        BlocksRequest request = (await downloader.PrepareRequest(CancellationToken.None))!;
        request.BlockAccessLists = BuildBlockAccessLists((byte[]?)null);
        downloader.HandleResponse(request, peer);
        downloader.PruneDownloadBuffer();
        (await downloader.PrepareRequest(CancellationToken.None))?.Dispose();

        Assert.That(container.Resolve<IInvalidChainTracker>().IsOnKnownInvalidChain(hashes[0], out _), Is.True);
    }

    [Test]
    public async Task Drops_a_block_of_an_abandoned_branch_when_the_feed_wakes_up([Values] bool bodyArrivesAsleep)
    {
        await using IContainer container = CreateNodeWithStateAhead(out _, (ValidBlock, TestItem.KeccakA));
        Context ctx = container.Resolve<Context>();
        ISyncFeed<BlocksRequest> feed = ctx.ForwardSyncFeedComponent.Feed;
        BlockDownloader downloader = ctx.ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(1);

        feed.SyncModeSelectorOnChanged(SyncMode.Full);
        if (bodyArrivesAsleep) feed.SyncModeSelectorOnChanged(SyncMode.None);
        await ServeBodies(downloader, peer, ValidBlock);
        if (!bodyArrivesAsleep)
        {
            (await AnswerAccessLists(downloader, peer, [null]))?.Dispose();
            feed.SyncModeSelectorOnChanged(SyncMode.None);
        }
        Assert.That(downloader.DownloadRequestBufferSize, Is.EqualTo(1));

        BlockHeader genesis = ctx.BlockTree.Genesis!;
        BlockHeader otherBranch = Build.A.BlockHeader.WithParent(genesis).WithDifficulty(0).WithExtraData([1]).TestObject;
        ReturnHeaders(container, genesis, otherBranch);
        feed.SyncModeSelectorOnChanged(SyncMode.Full);
        using BlocksRequest? request = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request!.BodiesRequests, Is.EqualTo(new[] { otherBranch }));
            Assert.That(downloader.DownloadRequestBufferSize, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Checks_a_block_above_the_first_header_window_after_wake_up_once_a_window_covers_it([Values] bool abandoned)
    {
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes, (ValidBlock, TestItem.KeccakA), (InvalidBlock, TestItem.KeccakA));
        Context ctx = container.Resolve<Context>();
        ISyncFeed<BlocksRequest> feed = ctx.ForwardSyncFeedComponent.Feed;
        BlockDownloader downloader = ctx.ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(2);
        using IOwnedReadOnlyList<BlockHeader?> chain = (await container.Resolve<IForwardHeaderProvider>().GetBlockHeaders(0, 3, CancellationToken.None))!;
        (BlockHeader genesis, BlockHeader first, BlockHeader second) = (chain[0]!, chain[1]!, chain[2]!);

        feed.SyncModeSelectorOnChanged(SyncMode.Full);
        await ServeBodies(downloader, peer, ValidBlock, InvalidBlock);
        BlocksRequest accessLists = (await downloader.PrepareRequest(CancellationToken.None))!;
        accessLists.BlockAccessLists = BuildBlockAccessLists(null, null);
        downloader.HandleResponse(accessLists, peer);
        feed.SyncModeSelectorOnChanged(SyncMode.None);

        ReturnHeaders(container, genesis, first);
        feed.SyncModeSelectorOnChanged(SyncMode.Full);
        (await downloader.PrepareRequest(CancellationToken.None))?.Dispose();
        Assert.That(downloader.DownloadRequestBufferSize, Is.EqualTo(2));

        BlockHeader otherBranch = Build.A.BlockHeader.WithParent(first).WithDifficulty(0).WithExtraData([1]).TestObject;
        ReturnHeaders(container, genesis, first, abandoned ? otherBranch : second);
        using BlocksRequest? request = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.Resolve<IInvalidChainTracker>().IsOnKnownInvalidChain(hashes[1], out _), Is.EqualTo(!abandoned));
            Assert.That(request?.BodiesRequests ?? (IEnumerable<BlockHeader>)[], Is.EqualTo(abandoned ? [otherBranch] : Array.Empty<BlockHeader>()));
            Assert.That(downloader.DownloadRequestBufferSize, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task Drops_a_block_of_an_abandoned_branch_when_the_feed_wakes_up_during_a_header_lookup()
    {
        await using IContainer container = CreateNodeWithStateAhead(out _, (ValidBlock, TestItem.KeccakA));
        Context ctx = container.Resolve<Context>();
        ISyncFeed<BlocksRequest> feed = ctx.ForwardSyncFeedComponent.Feed;
        BlockDownloader downloader = ctx.ForwardSyncFeedComponent.BlockDownloader;
        IForwardHeaderProvider headerProvider = container.Resolve<IForwardHeaderProvider>();
        IOwnedReadOnlyList<BlockHeader?> abandonedChain = (await headerProvider.GetBlockHeaders(0, 2, CancellationToken.None))!;
        TaskCompletionSource<IOwnedReadOnlyList<BlockHeader?>?> lookup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        headerProvider.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(_ => lookup.Task);

        feed.SyncModeSelectorOnChanged(SyncMode.Full);
        Task<BlocksRequest?> staleRequest = downloader.PrepareRequest(CancellationToken.None);
        feed.SyncModeSelectorOnChanged(SyncMode.None);
        BlockHeader genesis = ctx.BlockTree.Genesis!;
        BlockHeader otherBranch = Build.A.BlockHeader.WithParent(genesis).WithDifficulty(0).WithExtraData([1]).TestObject;
        ReturnHeaders(container, genesis, otherBranch);
        feed.SyncModeSelectorOnChanged(SyncMode.Full);
        lookup.SetResult(abandonedChain);
        (await staleRequest)?.Dispose();
        Assert.That(downloader.DownloadRequestBufferSize, Is.EqualTo(1));

        using BlocksRequest? request = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request!.BodiesRequests, Is.EqualTo(new[] { otherBranch }));
            Assert.That(downloader.DownloadRequestBufferSize, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Keeps_the_blocks_behind_a_withheld_one_when_the_first_header_window_after_wake_up_is_short()
    {
        byte[] accessList = BlockAccessListEncodings.Canonical;
        Hash256 accessListHash = Keccak.Compute(accessList);
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes,
            (ValidBlock, TestItem.KeccakA), (InvalidBlock, accessListHash), (ValidBlock, accessListHash), (ValidBlock, accessListHash), (ValidBlock, accessListHash));
        Context ctx = container.Resolve<Context>();
        ISyncFeed<BlocksRequest> feed = ctx.ForwardSyncFeedComponent.Feed;
        BlockDownloader downloader = ctx.ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(5);
        using IOwnedReadOnlyList<BlockHeader?> chain = (await container.Resolve<IForwardHeaderProvider>().GetBlockHeaders(0, 6, CancellationToken.None))!;

        feed.SyncModeSelectorOnChanged(SyncMode.Full);
        await ServeBodies(downloader, peer, ValidBlock, InvalidBlock, ValidBlock, ValidBlock, ValidBlock);
        (await AnswerAccessLists(downloader, peer, null, accessList, accessList, accessList, accessList))?.Dispose();
        feed.SyncModeSelectorOnChanged(SyncMode.None);
        Assert.That(downloader.DownloadRequestBufferSize, Is.EqualTo(5));

        ReturnHeaders(container, chain[0], chain[1]);
        feed.SyncModeSelectorOnChanged(SyncMode.Full);
        (await downloader.PrepareRequest(CancellationToken.None))?.Dispose();
        Assert.That(downloader.DownloadRequestBufferSize, Is.EqualTo(5));

        ReturnHeaders(container, [.. chain]);
        (await downloader.PrepareRequest(CancellationToken.None))?.Dispose();
        Assert.That(container.Resolve<IInvalidChainTracker>().IsOnKnownInvalidChain(hashes[1], out _), Is.True);
    }

    [Test]
    public async Task Keeps_the_blocks_behind_a_withheld_one_when_a_header_lookup_outlasts_the_sleep([Values] bool wakesUpFirst)
    {
        byte[] accessList = BlockAccessListEncodings.Canonical;
        Hash256 accessListHash = Keccak.Compute(accessList);
        await using IContainer container = CreateNodeWithStateAhead(out _,
            (ValidBlock, TestItem.KeccakA), (ValidBlock, accessListHash), (ValidBlock, accessListHash), (ValidBlock, accessListHash), (ValidBlock, accessListHash));
        Context ctx = container.Resolve<Context>();
        ISyncFeed<BlocksRequest> feed = ctx.ForwardSyncFeedComponent.Feed;
        BlockDownloader downloader = ctx.ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(5);
        IForwardHeaderProvider headerProvider = container.Resolve<IForwardHeaderProvider>();
        using IOwnedReadOnlyList<BlockHeader?> chain = (await headerProvider.GetBlockHeaders(0, 6, CancellationToken.None))!;

        feed.SyncModeSelectorOnChanged(SyncMode.Full);
        await ServeBodies(downloader, peer, ValidBlock, ValidBlock, ValidBlock, ValidBlock, ValidBlock);
        (await AnswerAccessLists(downloader, peer, null, accessList, accessList, accessList, accessList))?.Dispose();

        TaskCompletionSource<IOwnedReadOnlyList<BlockHeader?>?> lookup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        headerProvider.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(lookup.Task);
        Task<BlocksRequest?> pending = downloader.PrepareRequest(CancellationToken.None);
        feed.SyncModeSelectorOnChanged(SyncMode.None);
        if (wakesUpFirst) feed.SyncModeSelectorOnChanged(SyncMode.Full);
        lookup.SetResult(new ArrayPoolList<BlockHeader?>(2, [chain[0], chain[1]]));
        (await pending)?.Dispose();

        Assert.That(downloader.DownloadRequestBufferSize, Is.EqualTo(5));
    }

    [Test]
    public async Task Takes_the_access_lists_stored_during_the_sleep([Values] bool ofWithheldBlock)
    {
        byte[] accessList = BlockAccessListEncodings.Canonical;
        Hash256 accessListHash = Keccak.Compute(accessList);
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes, (ValidBlock, accessListHash), (ValidBlock, accessListHash));
        Context ctx = container.Resolve<Context>();
        ISyncFeed<BlocksRequest> feed = ctx.ForwardSyncFeedComponent.Feed;
        BlockDownloader downloader = ctx.ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(2);

        feed.SyncModeSelectorOnChanged(SyncMode.Full);
        await ServeBodies(downloader, peer, ValidBlock, ValidBlock);
        BlocksRequest unserved = (await AnswerAccessLists(downloader, peer, null, null))!;
        unserved.BlockAccessLists = BuildBlockAccessLists(null, null);
        downloader.HandleResponse(unserved, peer);
        feed.SyncModeSelectorOnChanged(SyncMode.None);

        int stored = ofWithheldBlock ? 0 : 1;
        container.Resolve<IBlockAccessListStore>().Insert((ulong)stored + 1, hashes[stored], accessList);
        feed.SyncModeSelectorOnChanged(SyncMode.Full);
        using BlocksRequest? request = await downloader.PrepareRequest(CancellationToken.None);

        Assert.That(request?.BlockAccessListsRequests.Select(static header => header.Hash), Is.EqualTo(new[] { hashes[1 - stored] }));
    }

    [Test]
    public async Task Keeps_a_block_behind_a_missing_body_when_the_feed_falls_asleep([Values] bool sleepsAgain)
    {
        byte[] accessList = BlockAccessListEncodings.Canonical;
        Hash256 accessListHash = Keccak.Compute(accessList);
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes,
            (ValidBlock, TestItem.KeccakA), (ValidBlock, accessListHash), (InvalidBlock, accessListHash));
        BlockDownloader downloader = container.Resolve<Context>().ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(3);
        using IOwnedReadOnlyList<BlockHeader?> chain = (await container.Resolve<IForwardHeaderProvider>().GetBlockHeaders(0, 4, CancellationToken.None))!;

        BlocksRequest bodies = (await downloader.PrepareRequest(CancellationToken.None))!;
        bodies.OwnedBodies = new OwnedBlockBodies([ValidBlock.Body, null, InvalidBlock.Body]);
        downloader.HandleResponse(bodies, peer);
        BlocksRequest accessLists = (await downloader.PrepareRequest(CancellationToken.None))!;
        accessLists.BlockAccessLists = BuildBlockAccessLists(null, accessList, accessList);
        downloader.HandleResponse(accessLists, peer);
        downloader.PruneDownloadBuffer();

        if (sleepsAgain) ReturnHeaders(container, chain[0], chain[1]);
        (await downloader.PrepareRequest(CancellationToken.None))?.Dispose(); // Asks for the withheld access list again.
        if (sleepsAgain)
        {
            downloader.PruneDownloadBuffer();
            ReturnHeaders(container, [.. chain]);
        }

        BlocksRequest missingBody = (await downloader.PrepareRequest(CancellationToken.None))!;
        Assert.That(missingBody.BodiesRequests.Select(static header => header.Hash), Is.EqualTo(new[] { hashes[1] }));
        missingBody.OwnedBodies = new OwnedBlockBodies([ValidBlock.Body]);
        downloader.HandleResponse(missingBody, peer);
        // One waiting body is validated on each pass: the one that arrived, then the one behind it.
        for (int i = 0; i < 2; i++) (await downloader.PrepareRequest(CancellationToken.None))?.Dispose();

        Assert.That(container.Resolve<IInvalidChainTracker>().IsOnKnownInvalidChain(hashes[2], out _), Is.True);
    }

    private static void ReturnHeaders(IContainer container, params BlockHeader?[] headers) =>
        container.Resolve<IForwardHeaderProvider>().GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IOwnedReadOnlyList<BlockHeader?>?>(new ArrayPoolList<BlockHeader?>(headers.Length, headers)));

    [Test]
    public async Task Marks_an_invalid_block_whose_receipts_are_not_served()
    {
        byte[] accessList = BlockAccessListEncodings.Canonical;
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes, (InvalidBlock, Keccak.Compute(accessList)));
        BlockDownloader downloader = container.Resolve<Context>().ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(1);

        await ServeBodies(downloader, peer, InvalidBlock);
        BlocksRequest receipts = (await AnswerAccessLists(downloader, peer, accessList))!;
        Assert.That(receipts.ReceiptsRequests, Has.Count.EqualTo(1));
        downloader.HandleResponse(receipts, peer);
        using BlocksRequest? next = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.Resolve<IInvalidChainTracker>().IsOnKnownInvalidChain(hashes[0], out _), Is.True);
            Assert.That(next, Is.Null);
        }
    }

    [Test]
    public async Task Suggests_a_valid_block_once_its_withheld_access_list_is_served()
    {
        byte[] accessList = BlockAccessListEncodings.Canonical;
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes, (ValidBlock, Keccak.Compute(accessList)));
        Context ctx = container.Resolve<Context>();
        BlockDownloader downloader = ctx.ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(1);

        await ServeBodies(downloader, peer, ValidBlock);
        BlocksRequest request = (await AnswerAccessLists(downloader, peer, [null]))!;
        for (int i = 0; i < 3; i++)
        {
            request.BlockAccessLists = BuildBlockAccessLists((byte[]?)null);
            downloader.HandleResponse(request, peer);
            request = (await downloader.PrepareRequest(CancellationToken.None))!;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.Resolve<IInvalidChainTracker>().IsOnKnownInvalidChain(hashes[0], out _), Is.False);
            Assert.That(container.Resolve<ValidationCounter>().Count, Is.EqualTo(1));
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.Zero);
        }

        request.BlockAccessLists = BuildBlockAccessLists(accessList);
        downloader.HandleResponse(request, peer);
        (await downloader.PrepareRequest(CancellationToken.None))?.Dispose();
        Assert.That(ctx.BlockTree.BestSuggestedHeader!.Hash, Is.EqualTo(hashes[0]));
    }

    [Test]
    public async Task Keeps_requesting_a_withheld_access_list_while_the_local_clock_is_behind()
    {
        byte[] accessList = BlockAccessListEncodings.Canonical;
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes, (ValidBlock, Keccak.Compute(accessList)));
        Context ctx = container.Resolve<Context>();
        BlockDownloader downloader = ctx.ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(1);
        ValidationCounter validation = container.Resolve<ValidationCounter>();
        validation.Error = BlockErrorMessages.FutureSealParameters;

        await ServeBodies(downloader, peer, ValidBlock);
        BlocksRequest? request = await AnswerAccessLists(downloader, peer, [null]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request?.BlockAccessListsRequests, Has.Count.EqualTo(1));
            Assert.That(container.Resolve<IInvalidChainTracker>().IsOnKnownInvalidChain(hashes[0], out _), Is.False);
        }

        validation.Error = null;
        request!.BlockAccessLists = BuildBlockAccessLists(accessList);
        downloader.HandleResponse(request, peer);
        (await downloader.PrepareRequest(CancellationToken.None))?.Dispose();
        Assert.That(ctx.BlockTree.BestSuggestedHeader!.Hash, Is.EqualTo(hashes[0]));
    }

    [Test]
    public async Task Marks_an_invalid_block_behind_a_valid_one_whose_access_list_is_withheld([Values] bool invalidBlockListServed, [Values] bool fallsAsleep)
    {
        byte[] accessList = BlockAccessListEncodings.Canonical;
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes, (ValidBlock, TestItem.KeccakA), (InvalidBlock, Keccak.Compute(accessList)));
        BlockDownloader downloader = container.Resolve<Context>().ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(2);

        await ServeBodies(downloader, peer, ValidBlock, InvalidBlock);
        (await AnswerAccessLists(downloader, peer, null, invalidBlockListServed ? accessList : null))?.Dispose();
        if (fallsAsleep) downloader.PruneDownloadBuffer();
        (await downloader.PrepareRequest(CancellationToken.None))?.Dispose();

        IInvalidChainTracker tracker = container.Resolve<IInvalidChainTracker>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracker.IsOnKnownInvalidChain(hashes[0], out _), Is.False);
            Assert.That(tracker.IsOnKnownInvalidChain(hashes[1], out Hash256? lastValidHash), Is.True);
            Assert.That(lastValidHash, Is.Null, "the valid block is not executed");
        }
    }

    [Test]
    public async Task Does_not_judge_a_proof_of_work_block_before_its_ancestors_are_suggested()
    {
        Block proofOfWork = Build.A.Block.WithWithdrawals([]).WithDifficulty(1).TestObject;
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes, (ValidBlock, TestItem.KeccakA), (proofOfWork, TestItem.KeccakA));
        BlockDownloader downloader = container.Resolve<Context>().ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(2);

        await ServeBodies(downloader, peer, ValidBlock, proofOfWork);
        (await AnswerAccessLists(downloader, peer, null, null))?.Dispose();
        (await downloader.PrepareRequest(CancellationToken.None))?.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.Resolve<ValidationCounter>().Count, Is.EqualTo(1), "only the first block");
            Assert.That(container.Resolve<IInvalidChainTracker>().IsOnKnownInvalidChain(hashes[1], out _), Is.False);
        }
    }

    [Test]
    public async Task Names_the_parent_as_last_valid_only_once_it_is_processed()
    {
        byte[] accessList = BlockAccessListEncodings.Canonical;
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes, (ValidBlock, Keccak.Compute(accessList)), (InvalidBlock, TestItem.KeccakA));
        Context ctx = container.Resolve<Context>();
        BlockDownloader downloader = ctx.ForwardSyncFeedComponent.BlockDownloader;
        IInvalidChainTracker tracker = container.Resolve<IInvalidChainTracker>();
        PeerInfo peer = CreateBlockAccessListsPeer(2);

        await ServeBodies(downloader, peer, ValidBlock, InvalidBlock);
        (await AnswerAccessLists(downloader, peer, accessList, null))?.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Hash, Is.EqualTo(hashes[0]));
            Assert.That(tracker.IsOnKnownInvalidChain(hashes[1], out Hash256? inserted), Is.True);
            Assert.That(inserted, Is.Null);
        }

        ctx.BlockTree.TryUpdateMainChain(ctx.BlockTree.BestSuggestedHeader!, wereProcessed: true);
        (await downloader.PrepareRequest(CancellationToken.None))?.Dispose();
        tracker.IsOnKnownInvalidChain(hashes[1], out Hash256? processed);
        Assert.That(processed, Is.EqualTo(hashes[0]));
    }

    [Test]
    public async Task Judges_a_block_without_its_access_list_only_after_its_ancestors()
    {
        // Without transactions the parent does not wait for receipts; gas used above the limit makes its header invalid.
        Block parent = Build.A.Block.WithWithdrawals([]).WithDifficulty(0).WithGasUsed(ulong.MaxValue).TestObject;
        byte[] accessList = BlockAccessListEncodings.Canonical;
        await using IContainer container = CreateNodeWithStateAhead(out Hash256[] hashes, (parent, Keccak.Compute(accessList)), (InvalidBlock, TestItem.KeccakA));
        BlockDownloader downloader = container.Resolve<Context>().ForwardSyncFeedComponent.BlockDownloader;
        PeerInfo peer = CreateBlockAccessListsPeer(2);

        await ServeBodies(downloader, peer, parent, InvalidBlock);
        using BlocksRequest? next = await AnswerAccessLists(downloader, peer, accessList, null);

        IInvalidChainTracker tracker = container.Resolve<IInvalidChainTracker>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracker.IsOnKnownInvalidChain(hashes[0], out _), Is.True);
            Assert.That(tracker.IsOnKnownInvalidChain(hashes[1], out _), Is.False, "the invalid parent must not be reported as the last valid block");
        }
    }

    private static Block ValidBlock => Build.A.Block.WithWithdrawals([]).WithDifficulty(0).TestObject;

    /// <summary>A block whose only fault is a transaction with too little gas for the intrinsic cost, which validation finds before execution.</summary>
    private static Block InvalidBlock => Build.A.Block.WithWithdrawals([]).WithDifficulty(0)
        .WithTransactions(Build.A.Transaction.WithGasLimit(1).SignedAndResolved().TestObject).TestObject;

    private static async Task ServeBodies(BlockDownloader downloader, PeerInfo peer, params Block[] blocks)
    {
        BlocksRequest request = (await downloader.PrepareRequest(CancellationToken.None))!;
        Assert.That(request.BodiesRequests, Has.Count.EqualTo(blocks.Length));
        request.OwnedBodies = new OwnedBlockBodies([.. blocks.Select(static block => block.Body)]);
        downloader.HandleResponse(request, peer);
    }

    private static async Task<BlocksRequest?> AnswerAccessLists(BlockDownloader downloader, PeerInfo peer, params byte[]?[] accessLists)
    {
        BlocksRequest request = (await downloader.PrepareRequest(CancellationToken.None))!;
        Assert.That(request.BlockAccessListsRequests, Is.Not.Empty);
        request.BlockAccessLists = BuildBlockAccessLists(accessLists);
        downloader.HandleResponse(request, peer);
        return await downloader.PrepareRequest(CancellationToken.None);
    }

    /// <summary>
    /// A merge node with the real block validator that already has the state of <paramref name="blocks"/>, so that their access lists are required.
    /// The headers are valid under Amsterdam, except for what <paramref name="blocks"/> sets.
    /// </summary>
    private IContainer CreateNodeWithStateAhead(out Hash256[] hashes, params (Block Block, Hash256 AccessListHash)[] blocks)
    {
        IForwardHeaderProvider headerProvider = Substitute.For<IForwardHeaderProvider>();
        IReleaseSpec spec = Amsterdam.Instance;
        IContainer container = CreateMergeNode(builder => builder
            .AddSingleton<IForwardHeaderProvider>(headerProvider)
            .AddSingleton<ISpecProvider>(new TestSpecProvider(spec) { TerminalTotalDifficulty = 0 })
            .AddSingleton<IFullStateFinder>(new SettableFullStateFinder { Best = (ulong)blocks.Length })
            .AddSingleton<ValidationCounter>()
            .AddSingleton<IBlockValidator, CountingBlockValidator>(), new MergeConfig { TerminalTotalDifficulty = "0" });
        Context ctx = container.Resolve<Context>();

        BlockHeader[] chain = new BlockHeader[blocks.Length + 1];
        chain[0] = ctx.BlockTree.Genesis!;
        for (int i = 0; i < blocks.Length; i++)
        {
            chain[i + 1] = Build.A.BlockHeader.WithParent(chain[i])
                .WithDifficulty(blocks[i].Block.Header.Difficulty)
                .WithNonce(0)
                .WithTimestamp(chain[i].Timestamp + 12)
                .WithGasLimit(chain[i].GasLimit)
                .WithBaseFee(BaseFeeCalculator.Calculate(chain[i], spec))
                .WithWithdrawalsRoot(Keccak.EmptyTreeHash)
                .WithBlobGasUsed(0)
                .WithExcessBlobGas(0)
                .WithParentBeaconBlockRoot(Keccak.Zero)
                .WithRequestsHash(ExecutionRequestExtensions.EmptyRequestsHash)
                .WithSlotNumber((ulong)i + 1)
                .WithTransactionsRoot(blocks[i].Block.Header.TxRoot!)
                .WithGasUsed(blocks[i].Block.Header.GasUsed)
                .WithBlockAccessListHash(blocks[i].AccessListHash)
                .TestObject;
        }

        headerProvider.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IOwnedReadOnlyList<BlockHeader?>?>(
                new ArrayPoolList<BlockHeader?>(chain.Length, chain[(int)ctx.BlockTree.BestSuggestedHeader!.Number..])));
        hashes = [.. chain.Skip(1).Select(static header => header.Hash!)];
        return container;
    }

    private sealed class ValidationCounter
    {
        public int Count;

        /// <summary>The error that validation fails with, instead of validating the block.</summary>
        public string? Error;
    }

    private sealed class CountingBlockValidator(
        ITxValidator txValidator,
        IHeaderValidator headerValidator,
        IUnclesValidator unclesValidator,
        ISpecProvider specProvider,
        ILogManager logManager,
        ValidationCounter counter)
        : BlockValidator(txValidator, headerValidator, unclesValidator, specProvider, logManager), IBlockValidator
    {
        bool IBlockValidator.ValidateSuggestedBlock(Block block, BlockHeader parent, [NotNullWhen(false)] out string? error, bool validateHashes)
        {
            counter.Count++;
            error = counter.Error;
            return error is null && ValidateSuggestedBlock(block, parent, out error, validateHashes);
        }
    }

    private static PeerInfo CreateBlockAccessListsPeer(ulong headNumber)
    {
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.ProtocolVersion.Returns(EthVersions.Eth71);
        syncPeer.HeadNumber.Returns(headNumber);
        return new PeerInfo(syncPeer);
    }

    private const ulong HeaderTimestamp = 1_000_000;

    private static void ConfigureBlockAccessListRequest(Context ctx, IForwardHeaderProvider forwardHeaderProvider, params Hash256[] accessListHashes)
    {
        if (accessListHashes.Length == 0) accessListHashes = [TestItem.KeccakA];

        BlockHeader[] chain = new BlockHeader[accessListHashes.Length + 1];
        chain[0] = ctx.BlockTree.Genesis!;
        for (int i = 0; i < accessListHashes.Length; i++)
        {
            chain[i + 1] = Build.A.BlockHeader
                .WithParent(chain[i])
                .WithTimestamp(HeaderTimestamp)
                .WithBlockAccessListHash(accessListHashes[i])
                .TestObject;
        }

        forwardHeaderProvider
            .GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                IOwnedReadOnlyList<BlockHeader?> headers = new ArrayPoolList<BlockHeader?>(chain.Length, chain);
                return Task.FromResult<IOwnedReadOnlyList<BlockHeader?>?>(headers);
            });

        ctx.PeerPool
            .EstimateRequestLimit(Arg.Any<RequestType>(), Arg.Any<IPeerAllocationStrategy>(), Arg.Any<AllocationContexts>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<int?>(accessListHashes.Length));
    }

    private static IOwnedReadOnlyList<byte[]?> BuildBlockAccessLists(params byte[]?[] blockAccessLists) =>
        new ArrayPoolList<byte[]?>(blockAccessLists);

    /// <summary>Counts the store checks for a list, which are database reads.</summary>
    private sealed class CountingBlockAccessListStore(IBlockAccessListStore inner) : IBlockAccessListStore
    {
        public int ExistsCalls { get; private set; }
        public Lock WriteLock => inner.WriteLock;
        public void InsertFromBlock(Block block) => inner.InsertFromBlock(block);
        public void InsertFromBlockDeferred(Block block) => inner.InsertFromBlockDeferred(block);
        public void Insert(ulong blockNumber, Hash256 blockHash, byte[] bal) => inner.Insert(blockNumber, blockHash, bal);
        public void Insert(ulong blockNumber, Hash256 blockHash, scoped ReadOnlySpan<byte> bal) => inner.Insert(blockNumber, blockHash, bal);
        public void Insert(ulong blockNumber, Hash256 blockHash, ReadOnlyBlockAccessList bal) => inner.Insert(blockNumber, blockHash, bal);
        public MemoryManager<byte>? GetRlp(ulong blockNumber, Hash256 blockHash) => inner.GetRlp(blockNumber, blockHash);
        public ReadOnlyBlockAccessList? Get(ulong blockNumber, Hash256 blockHash) => inner.Get(blockNumber, blockHash);
        public void Delete(ulong blockNumber, Hash256 blockHash) => inner.Delete(blockNumber, blockHash);
        public void DeleteRange(ulong fromInclusive, ulong toExclusive) => inner.DeleteRange(fromInclusive, toExclusive);
        public void Flush() => inner.Flush();

        public bool Exists(ulong blockNumber, Hash256 blockHash)
        {
            ExistsCalls++;
            return inner.Exists(blockNumber, blockHash);
        }
    }

    /// <summary>Requests block access lists while processing, as the merge downloader does for reconstructable blocks.</summary>
    private sealed class AccessListOnProcessingBlockDownloader(
        IBlockTree blockTree,
        IBlockValidator blockValidator,
        ISyncReport syncReport,
        IReceiptStorage receiptStorage,
        ISpecProvider specProvider,
        IBetterPeerStrategy betterPeerStrategy,
        IFullStateFinder fullStateFinder,
        IForwardHeaderProvider forwardHeaderProvider,
        ISyncPeerPool syncPeerPool,
        IReceiptsRecovery receiptsRecovery,
        IBlockProcessingQueue processingQueue,
        ISyncConfig syncConfig,
        BlockAccessListServingWindow balServingWindow,
        IBlockAdmissionDelay admissionDelay,
        ILogManager logManager)
        : BlockDownloader(blockTree, blockValidator, syncReport, receiptStorage, specProvider, betterPeerStrategy, fullStateFinder,
            forwardHeaderProvider, syncPeerPool, receiptsRecovery, processingQueue, syncConfig, balServingWindow, admissionDelay, logManager)
    {
        protected override bool ShouldDownloadAccessList(BlockHeader header, bool shouldProcess) => true;
    }
}
