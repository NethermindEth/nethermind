// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.InvalidChainTracker;
using Nethermind.Merge.Plugin.Synchronization;
using Nethermind.Merge.Plugin.Test;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State.Proofs;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.Blocks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test;

public partial class BlockDownloaderTests
{
    [Test]
    [NonParallelizable]
    public async Task Stored_block_rejection_preserves_diagnostics_without_peer(
        [Values(AddBlockResult.UnknownParent, AddBlockResult.CannotAccept, AddBlockResult.InvalidBlock)] AddBlockResult rejection,
        [Values] bool maskSensitiveData)
    {
        bool previous = SensitiveLogMasking.Enabled;
        SensitiveLogMasking.Enabled = maskSensitiveData;
        try
        {
            BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder trees = BlockTreeTests.BlockTreeTestScenario
                .GoesLikeThis().WithBlockTrees(1, 2).InsertBeaconPivot(1).InsertBeaconBlocks(1, 1);
            TestLogger logger = new();
            await using IContainer node = CreateMergeNode(builder => builder
                    .AddSingleton<IBlockTree>(trees.NotSyncedTree)
                    .AddKeyedSingleton<IDb>(DbNames.Metadata, trees.NotSyncedTreeBuilder.MetadataDb)
                    .AddDecorator<IBlockTree>((_, tree) => new StoredBlockRejectionTree(tree, rejection))
                    .AddSingleton<ILogManager>(new OneLoggerLogManager(new(logger))),
                new MergeConfig { TerminalTotalDifficulty = "0" });
            PostMergeContext context = node.Resolve<PostMergeContext>();
            BlockHeader header = trees.SyncedTree.FindHeader(1UL, BlockTreeLookupOptions.None)!;
            context.BeaconPivot.EnsurePivot(header);
            context.BeaconPivot.ProcessDestination = header;
            context.ConfigureBestPeer(new PeerInfo(new SyncPeerMock(trees.SyncedTree, false, Response.AllCorrect, 16000000)));

            using BlocksRequest? request = await context.ForwardSyncFeedComponent.BlockDownloader.PrepareRequest(CancellationToken.None);

            string peer = maskSensitiveData ? "[redacted]" : string.Empty;
            string expected = rejection switch
            {
                AddBlockResult.UnknownParent => $"Peer {peer} sent orphaned blocks/headers inside the batch:",
                AddBlockResult.CannotAccept => $"Block download deferred: Block tree cannot accept block/header from peer {peer}:",
                _ => $"Peer {peer} sent an invalid block/header:"
            };
            string[] logs = logger.GetSnapshot();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(((StoredBlockRejectionTree)context.BlockTree).Rejections, Is.EqualTo(1));
                Assert.That(logs, Has.Some.Contains(expected));
                Assert.That(logs, Has.None.Contains(nameof(NullReferenceException)));
            }
        }
        finally
        {
            SensitiveLogMasking.Enabled = previous;
        }
    }

    private sealed class StoredBlockRejectionTree(IBlockTree tree, AddBlockResult rejection) : BlockTreeTestDouble(tree)
    {
        public int Rejections { get; private set; }

        public override AddBlockResult SuggestBlock(Block block, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess)
        {
            if (block.Number == 0) return base.SuggestBlock(block, options);
            Rejections++;
            return rejection;
        }
    }

    [TestCase(16UL, 32UL, false, 32UL, 32UL)]
    [TestCase(16UL, 32UL, false, 32UL, 29UL)]
    [TestCase(16UL, 32UL, true, 0UL, 32UL)]
    [TestCase(16UL, SyncBatchSizeMax * 8, true, 32UL, 32UL)]
    [TestCase(16UL, SyncBatchSizeMax * 8, true, 32UL, SyncBatchSizeMax * 8)]
    [TestCase(16UL, SyncBatchSizeMax * 8, false, 32UL, 32UL)]
    [TestCase(16UL, SyncBatchSizeMax * 8, false, 32UL, SyncBatchSizeMax * 8 - 16UL)]
    public async Task Merge_Happy_path(ulong beaconPivot, ulong headNumber, bool enableFastSync, ulong fastSyncLag, ulong insertedBeaconBlocks)
    {
        bool withReceipts = enableFastSync;
        ulong notSyncedTreeStartingBlockNumber = 3;

        PersistentReceiptStorage? receiptStorage = withReceipts ? TestPersistentReceiptStorage.Create() : null;
        BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder blockTrees = BlockTreeTests.BlockTreeTestScenario
            .GoesLikeThis()
            .WithBlockTrees(notSyncedTreeStartingBlockNumber + 1, headNumber + 1, receiptStorage: receiptStorage)
            .InsertBeaconPivot(beaconPivot)
            .InsertBeaconHeaders(notSyncedTreeStartingBlockNumber + 1, beaconPivot - 1)
            .InsertBeaconBlocks(beaconPivot + 1, insertedBeaconBlocks, BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder.TotalDifficultyMode.Null);
        BlockTree syncedTree = blockTrees.SyncedTree;

        await using IContainer container = CreateMergeNode(blockTrees,
            new SyncConfig()
            {
                FastSync = enableFastSync,
                SnapSync = enableFastSync,
                StateMinDistanceFromHead = fastSyncLag
            },
            new MergeConfig()
            {
                TerminalTotalDifficulty = "0"
            });
        PostMergeContext ctx = container.Resolve<PostMergeContext>();

        ctx.BeaconPivot.EnsurePivot(blockTrees.SyncedTree.FindHeader(beaconPivot, BlockTreeLookupOptions.None));
        ctx.BeaconPivot.ProcessDestination = blockTrees.SyncedTree.FindHeader(beaconPivot, BlockTreeLookupOptions.None);

        Response responseOptions = Response.AllCorrect;
        if (withReceipts)
        {
            responseOptions |= Response.WithTransactions;
        }

        SyncPeerMock syncPeer = new(syncedTree, withReceipts, responseOptions, 16000000, receiptStorage: receiptStorage);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);
        if (enableFastSync)
        {
            await ctx.FastSyncUntilNoRequest(peerInfo);
            ulong expectedDownloadStart = notSyncedTreeStartingBlockNumber;
            ulong expectedDownloadEnd = ulong.Min(headNumber, insertedBeaconBlocks - fastSyncLag);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(ulong.Max(notSyncedTreeStartingBlockNumber, expectedDownloadEnd)));
                Assert.That(ctx.BlockTree.BestKnownNumber, Is.EqualTo(ulong.Max(notSyncedTreeStartingBlockNumber, expectedDownloadEnd)));
            }

            ulong receiptCount = 0;
            for (ulong i = expectedDownloadStart; i < expectedDownloadEnd; i++)
            {
                if (i % 3 == 0)
                {
                    receiptCount += 2;
                }
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.ReceiptCount, Is.EqualTo(withReceipts ? (int)receiptCount : 0));
                Assert.That(ctx.BeaconPivot.ProcessDestination?.Number, Is.EqualTo(ulong.Max(insertedBeaconBlocks - fastSyncLag, beaconPivot)));
            }
        }

        await ctx.FullSyncUntilNoRequest(peerInfo);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(insertedBeaconBlocks));
            Assert.That(syncPeer.RequestedBodyNumbers, Has.Member(notSyncedTreeStartingBlockNumber + 1), "Bodies of header-only beacon blocks come from the peer");
            Assert.That(syncPeer.RequestedBodyNumbers, Has.None.InRange(beaconPivot, insertedBeaconBlocks), "Bodies already stored by NewPayload are not requested again");
        }

        SuggestedStateRoots suggestedStateRoots = container.Resolve<SuggestedStateRoots>();
        ulong expectedFastSyncEnd = ulong.Max(notSyncedTreeStartingBlockNumber, insertedBeaconBlocks.SaturatingSub(fastSyncLag));
        if (insertedBeaconBlocks > expectedFastSyncEnd)
        {
            BlockTreeSuggestOptions[] processingOptions = suggestedStateRoots.SuggestedOptions
                .Where(options => options.ContainsFlag(BlockTreeSuggestOptions.ShouldProcess))
                .ToArray();
            Assert.That(processingOptions, Is.Not.Empty, "the test must observe at least one merge processing suggestion");
            Assert.That(processingOptions.All(options => options.ContainsFlag(BlockTreeSuggestOptions.NonBlockingProcessing)), Is.True,
                "merge processing suggestions must opt into asynchronous processing");
        }
        if (enableFastSync && expectedFastSyncEnd > notSyncedTreeStartingBlockNumber)
        {
            Assert.That(suggestedStateRoots.SuggestedOptions.Any(options =>
                !options.ContainsFlag(BlockTreeSuggestOptions.ShouldProcess) &&
                !options.ContainsFlag(BlockTreeSuggestOptions.NonBlockingProcessing)), Is.True,
                "merge fast-sync suggestions must not opt into asynchronous processing");
        }
    }

    [TestCase(null)]
    [TestCase(20UL)]
    public async Task Merge_downloads_only_bodies_not_stored_by_new_payload(ulong? corruptedBlockNumber)
    {
        const ulong beaconPivot = 16;
        const ulong lastBeaconBlock = 24;
        const ulong headNumber = 32;
        BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder blockTrees = BlockTreeTests.BlockTreeTestScenario
            .GoesLikeThis()
            .WithBlockTrees(4, headNumber + 1)
            .InsertBeaconPivot(beaconPivot)
            .InsertBeaconHeaders(4, beaconPivot - 1)
            .InsertBeaconBlocks(beaconPivot + 1, lastBeaconBlock, BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder.TotalDifficultyMode.Null)
            .InsertBeaconHeaders(lastBeaconBlock + 1, headNumber, BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder.TotalDifficultyMode.Null);

        if (corruptedBlockNumber is { } number)
        {
            Block stored = blockTrees.SyncedTree.FindBlock(number, BlockTreeLookupOptions.None)!;
            blockTrees.NotSyncedTree.Insert(new Block(stored.Header, new BlockBody([Build.A.Transaction.SignedAndResolved().TestObject], [], stored.Withdrawals)));
        }

        IBlockValidator blockValidator = Substitute.For<IBlockValidator>();
        blockValidator.ValidateSuggestedBlock(default!, default!, out _).ReturnsForAnyArgs(true);
        blockValidator.ValidateProcessedBlock(default!, default!, default!, out _).ReturnsForAnyArgs(true);
        blockValidator.ValidateBodyAgainstHeader(default!, default!, out _)
            .ReturnsForAnyArgs(static call => BlockValidator.ValidateTxRootMatchesTxs(call.ArgAt<BlockHeader>(0), call.ArgAt<BlockBody>(1), out _));
        blockValidator.ValidateBodyAgainstHeader(Arg.Any<BlockHeader>(), Arg.Any<BlockBody>(), ref Arg.Any<BlockBodyValidationCache>(), out Arg.Any<string?>())
            .Returns(static call => BlockValidator.ValidateTxRootMatchesTxs(call.ArgAt<BlockHeader>(0), call.ArgAt<BlockBody>(1), out _));

        await using IContainer container = CreateMergeNode(builder => builder
                .AddSingleton<IBlockTree>(blockTrees.NotSyncedTree)
                .AddKeyedSingleton<IDb>(DbNames.Metadata, blockTrees.NotSyncedTreeBuilder.MetadataDb)
                .AddSingleton(blockValidator)
                .AddDecorator<IBlockTree, BlockLookupRecordingBlockTree>(),
            new MergeConfig { TerminalTotalDifficulty = "0" });
        PostMergeContext ctx = container.Resolve<PostMergeContext>();
        ctx.BeaconPivot.EnsurePivot(blockTrees.SyncedTree.FindHeader(beaconPivot, BlockTreeLookupOptions.None));
        ctx.BeaconPivot.ProcessDestination = blockTrees.SyncedTree.FindHeader(beaconPivot, BlockTreeLookupOptions.None);

        SyncPeerMock syncPeer = new(blockTrees.SyncedTree, false, Response.AllCorrect, 16000000);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);
        await ctx.FullSyncUntilNoRequest(peerInfo);

        IEnumerable<ulong> headerOnlyNumbers = Enumerable.Range(4, (int)(beaconPivot - 4))
            .Concat(Enumerable.Range((int)lastBeaconBlock + 1, (int)(headNumber - lastBeaconBlock)))
            .Select(static n => (ulong)n);
        Hash256[] headerOnlyHashes = headerOnlyNumbers.Select(n => blockTrees.SyncedTree.FindHeader(n, BlockTreeLookupOptions.None)!.Hash!).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(headNumber));
            Assert.That(syncPeer.RequestedBodyNumbers, Is.EquivalentTo(corruptedBlockNumber is { } corrupted ? headerOnlyNumbers.Append(corrupted) : headerOnlyNumbers));
            Assert.That(((BlockLookupRecordingBlockTree)ctx.BlockTree).LookedUpBlocks.Intersect(headerOnlyHashes), Is.Empty, "Blocks without a stored body are not looked up");
        }
    }

    [TestCase(32UL, 32, false)]
    [TestCase(32UL, 32, true)]
    public async Task Can_reach_terminal_block(ulong headNumber, int threshold, bool withBeaconPivot)
    {
        UInt256 ttd = 10000000;
        BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder blockTrees = BlockTreeTests.BlockTreeTestScenario
            .GoesLikeThis()
            .WithBlockTrees(4, headNumber + 1, true, ttd)
            .InsertBeaconPivot(16)
            .InsertBeaconHeaders(4, 15)
            .InsertBeaconBlocks(17, headNumber, BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder.TotalDifficultyMode.Null);

        BlockTree syncedTree = blockTrees.SyncedTree;
        await using IContainer container = CreateMergeNode(blockTrees, new MergeConfig()
        {
            TerminalTotalDifficulty = $"{ttd}"
        });
        PostMergeContext ctx = container.Resolve<PostMergeContext>();

        if (withBeaconPivot)
            ctx.BeaconPivot.EnsurePivot(blockTrees.SyncedTree.FindHeader(16UL, BlockTreeLookupOptions.None));

        SyncPeerMock syncPeer = new(syncedTree, false, Response.AllCorrect, 16000000);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);
        await ctx.FullSyncUntilNoRequest(peerInfo);
        Assert.That(ctx.PoSSwitcher.HasEverReachedTerminalBlock(), Is.True);
    }

    [TestCase(32UL, 16, false, 16)]
    [TestCase(32UL, 16, true, 3)] // No beacon header, so it does not sync
    public async Task IfNoBeaconPivot_thenStopAtPoS(ulong headNumber, int ttdBlock, bool withBeaconPivot, int expectedBestKnownNumber)
    {
        UInt256 ttd = 10_000_000;
        int negativeTd = BlockHeaderBuilder.DefaultDifficulty.ToInt32(null);
        BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder blockTrees = BlockTreeTests.BlockTreeTestScenario
            .GoesLikeThis()
            .WithBlockTrees(
                4,
                headNumber + 1,
                true,
                ttd,
                syncedSplitFrom: ttdBlock,
                syncedSplitVariant: negativeTd
            );
        BlockTree notSyncedTree = blockTrees.NotSyncedTree;
        BlockTree syncedTree = blockTrees.SyncedTree;

        await using IContainer container = CreateMergeNode(blockTrees, new MergeConfig()
        {
            TerminalTotalDifficulty = $"{ttd}"
        });
        PostMergeContext ctx = container.Resolve<PostMergeContext>();

        if (withBeaconPivot)
            ctx.BeaconPivot.EnsurePivot(blockTrees.SyncedTree.FindHeader(16UL, BlockTreeLookupOptions.None));

        SyncPeerMock syncPeer = new(syncedTree, false, Response.AllCorrect, 16000000);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);
        await ctx.FullSyncUntilNoRequest(peerInfo);
        Assert.That(notSyncedTree.BestKnownNumber, Is.EqualTo(expectedBestKnownNumber));
    }

    [Test]
    public async Task Downloaded_pos_block_on_a_non_terminal_pow_parent_is_rejected()
    {
        UInt256 ttd = 1_000_000_000_000;
        TestSpecProvider specProvider = new(London.Instance) { TerminalTotalDifficulty = ttd };
        BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder blockTrees = BlockTreeTests.BlockTreeTestScenario
            .GoesLikeThis()
            .WithBlockTrees(4, 4, true, ttd);
        BlockTree localTree = blockTrees.NotSyncedTree;
        BlockTree remoteTree = blockTrees.SyncedTree;
        BlockHeader parent = remoteTree.Head!.Header;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parent.Hash, Is.EqualTo(localTree.Head!.Hash));
            Assert.That(remoteTree.GetTotalDifficulty(parent), Is.LessThan(ttd));
        }

        // The chain continues past the zero-difficulty block.
        Block posBlock = Build.A.Block
            .WithParent(parent)
            .WithGasLimit(parent.GasLimit)
            .WithDifficulty(0)
            .WithNonce(0)
            .WithBaseFeePerGas(BaseFeeCalculator.Calculate(parent, specProvider.GetSpec(parent)))
            .TestObject;
        Block child = Build.A.Block
            .WithParent(posBlock)
            .WithGasLimit(posBlock.GasLimit)
            .WithDifficulty(parent.Difficulty)
            .WithBaseFeePerGas(BaseFeeCalculator.Calculate(posBlock.Header, specProvider.GetSpec(posBlock.Header)))
            .TestObject;
        remoteTree.SuggestBlock(posBlock);
        remoteTree.SuggestBlock(child);
        remoteTree.TryUpdateMainChain(child.Header, true, preloadedBlocks: [posBlock, child]);
        Assert.That(remoteTree.Head!.Hash, Is.EqualTo(child.Hash));

        await using IContainer node = CreateMergeNode(builder => builder
                .AddSingleton<IBlockTree>(localTree)
                .AddKeyedSingleton<IDb>(DbNames.Metadata, blockTrees.NotSyncedTreeBuilder.MetadataDb)
                .AddDecorator<IBlockTree, StateTrackingBlockTree>()
                .AddSingleton<ISpecProvider>(specProvider)
                .AddSingleton<IBlockValidator, BlockValidator>(),
            new MergeConfig { TerminalTotalDifficulty = ttd.ToString() });
        PostMergeContext ctx = node.Resolve<PostMergeContext>();

        PeerInfo peerInfo = new(new SyncPeerMock(remoteTree, false, Response.AllCorrect, ttd * 1000));
        ctx.ConfigureBestPeer(peerInfo);
        await ctx.FullSyncUntilNoRequest(peerInfo);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(localTree.Head!.Hash, Is.EqualTo(parent.Hash));
            Assert.That(localTree.IsKnownBlock(posBlock.Number, posBlock.Hash!), Is.False);
            Assert.That(localTree.IsKnownBlock(child.Number, child.Hash!), Is.False);
            Assert.That(() => ctx.PeerPool.Received().ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed,
                Arg.Is<string>(static details => details.Contains("A proof-of-stake block cannot follow a non-terminal proof-of-work parent."))), Throws.Nothing);
        }
    }

    [TestCase(32UL, 32UL, 0UL, 32UL)]
    [TestCase(32UL, 32UL, 10UL, 22UL)]
    public async Task WillSkipBlocksToIgnore(ulong pivot, ulong headNumber, ulong blocksToIgnore, ulong expectedBestKnownNumber)
    {
        BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder blockTrees = BlockTreeTests.BlockTreeTestScenario
            .GoesLikeThis()
            .WithBlockTrees(4, headNumber + 1)
            .InsertBeaconPivot(pivot)
            .InsertBeaconHeaders(4, pivot - 1);

        BlockTree syncedTree = blockTrees.SyncedTree;
        await using IContainer container = CreateMergeNode(blockTrees, new SyncConfig()
        {
            FastSync = true,
            SnapSync = true,
            StateMinDistanceFromHead = blocksToIgnore
        });
        PostMergeContext ctx = container.Resolve<PostMergeContext>();

        ctx.BeaconPivot.EnsurePivot(blockTrees.SyncedTree.FindHeader(pivot, BlockTreeLookupOptions.None));
        ctx.BeaconPivot.ProcessDestination = blockTrees.SyncedTree.FindHeader(pivot, BlockTreeLookupOptions.None);

        Response responseOptions = Response.AllCorrect;

        SyncPeerMock syncPeer = new(syncedTree, false, responseOptions, 16000000);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);
        await ctx.FastSyncUntilNoRequest(peerInfo);
        Assert.That(ctx.BlockTree.BestKnownNumber, Is.EqualTo(expectedBestKnownNumber));
    }

    [Test]
    public async Task Recalculate_header_total_difficulty()
    {
        UInt256 ttd = 10000000;
        BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder blockTrees = BlockTreeTests.BlockTreeTestScenario
            .GoesLikeThis()
            .WithBlockTrees(1, 4, true, ttd);

        BlockTree notSyncedTree = blockTrees.NotSyncedTree;
        BlockTree syncedTree = blockTrees.SyncedTree;

        blockTrees
            .InsertOtherChainToMain(notSyncedTree, 1, 3) // Need to have the header inserted to LRU which mean we need to move the head forward
            .InsertBeaconHeaders(1, 3, tdMode: BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder.TotalDifficultyMode.Null);

        ISealValidator sealValidator = Substitute.For<ISealValidator>();
        sealValidator.ValidateSeal(Arg.Any<BlockHeader>(), Arg.Any<bool>()).Returns((info =>
        {
            BlockHeader header = (BlockHeader)info[0];
            // Simulate something calls find header on the header, causing the TD to get recalculated
            notSyncedTree.FindHeader(header.Hash, BlockTreeLookupOptions.DoNotCreateLevelIfMissing);
            return true;
        }));

        await using IContainer container = CreateMergeNode((builder) =>
        {
            builder
                .AddSingleton<IBlockTree>(notSyncedTree)
                .AddKeyedSingleton<IDb>(DbNames.Metadata, blockTrees.NotSyncedTreeBuilder.MetadataDb)
                .AddSingleton<ISealValidator>(sealValidator);
        }, new MergeConfig()
        {
            TerminalTotalDifficulty = $"{ttd}"
        });
        PostMergeContext ctx = container.Resolve<PostMergeContext>();

        BlockHeader lastHeader = syncedTree.FindHeader(3, BlockTreeLookupOptions.None)!;

        ctx.BeaconPivot.EnsurePivot(lastHeader);

        SyncPeerMock syncPeer = new(syncedTree, false, Response.AllCorrect, 16000000);
        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);

        Block? lastBestSuggestedBlock = null;

        notSyncedTree.NewBestSuggestedBlock += (_, args) =>
        {
            lastBestSuggestedBlock = args.Block;
        };

        await ctx.FullSyncUntilNoRequest(peerInfo);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lastBestSuggestedBlock!.Hash, Is.EqualTo(lastHeader.Hash!));
            Assert.That(notSyncedTree.GetTotalDifficulty(lastBestSuggestedBlock.Header), Is.Not.Null.And.Not.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public async Task BlockDownloader_works_correctly_with_withdrawals()
    {
        ulong fastSyncLag = 2;
        await using IContainer container = CreateMergeNode((_) =>
        {
        }, new SyncConfig()
        {
            FastSync = true,
            SnapSync = true,
            StateMinDistanceFromHead = fastSyncLag,
        });
        PostMergeContext ctx = container.Resolve<PostMergeContext>();

        Response responseOptions = Response.AllCorrect | Response.WithTransactions;

        ulong headNumber = 5;

        // normally chain length should be head number + 1 so here we setup a slightly shorter chain which
        // will only be fixed slightly later
        ulong chainLength = headNumber + 1;
        SyncPeerMock syncPeerInternal = new(chainLength, true, responseOptions, true);
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => syncPeerInternal.GetBlockHeaders(ci.ArgAt<ulong>(0), ci.ArgAt<int>(1), ci.ArgAt<int>(2), ci.ArgAt<CancellationToken>(3)));

        syncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>())
            .Returns(ci => syncPeerInternal.GetBlockBodies(ci.ArgAt<IReadOnlyList<Hash256>>(0), ci.ArgAt<CancellationToken>(1)));

        syncPeer.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(async ci => await syncPeerInternal.GetReceipts(ci.ArgAt<IReadOnlyList<Hash256>>(0), ci.ArgAt<CancellationToken>(2)));


        syncPeer.TotalDifficulty.Returns(_ => syncPeerInternal.TotalDifficulty);
        syncPeer.HeadHash.Returns(_ => syncPeerInternal.HeadHash);
        syncPeer.HeadNumber.Returns(_ => syncPeerInternal.HeadNumber);

        PeerInfo peerInfo = new(syncPeer);
        ctx.ConfigureBestPeer(peerInfo);
        await ctx.FastSyncUntilNoRequest(peerInfo);
        Assert.That(ctx.BlockTree.BestSuggestedHeader!.Number, Is.EqualTo(ulong.Min(headNumber, headNumber.SaturatingSub(fastSyncLag))));

        syncPeerInternal.ExtendTree(chainLength * 2);
        await ctx.FullSyncUntilNoRequest(peerInfo);
    }

    [Test]
    public void BlockDownloader_does_not_stop_processing_when_main_chain_is_unknown([Values(2UL, 6UL, 34UL, 129UL, 1024UL)] ulong pivot)
    {
        BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder blockTrees = BlockTreeTests.BlockTreeTestScenario
             .GoesLikeThis()
             .WithBlockTrees(1, (int)(pivot + 1), false, 0)
             .InsertBeaconPivot(pivot)
             .InsertBeaconHeaders(1, pivot)
             .InsertBeaconBlocks(pivot, pivot, BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder.TotalDifficultyMode.Null);

        using IContainer container = CreateMergeNode(blockTrees, new MergeConfig()
        {
            TerminalTotalDifficulty = $"0"
        });

        PostMergeContext ctx = container.Resolve<PostMergeContext>();
        ctx.BeaconPivot.EnsurePivot(blockTrees.SyncedTree.FindHeader(pivot, BlockTreeLookupOptions.None));
        ctx.BeaconPivot.ProcessDestination = blockTrees.SyncedTree.FindHeader(pivot, BlockTreeLookupOptions.None);

        SyncPeerMock syncPeer = new(blockTrees.SyncedTree, true, Response.AllCorrect | Response.WithTransactions, 0);
        ctx.FullSyncUntilNoRequest(new PeerInfo(syncPeer));
    }

    public enum WideVReply { Committed, ParentPending, ParentStored, EntryGone, NotCommitted, NonCanonicalR, MalformedSibling, NotMerge }

    // The v items hold chain ids 2^64 - 1 and 2^64, and a 32-byte v. A non-canonical r has a leading zero, which the
    // wide v diagnostic reads past. Insert-only sync does not execute the parent, so its hash is not the last valid one.
    [TestCase("0x020000000000000021", WideVReply.Committed, TestName = "Committed body with chain id 2^64 - 1 in v marks its block invalid and keeps its sibling")]
    [TestCase("0x020000000000000023", WideVReply.Committed, TestName = "Committed body with chain id 2^64 in v marks its block invalid and keeps its sibling")]
    [TestCase("0x0100000000000000000000000000000000000000000000000000000000000000", WideVReply.Committed, TestName = "Committed body with a 32-byte v marks its block invalid and keeps its sibling")]
    [TestCase("0x020000000000000023", WideVReply.ParentPending, TestName = "Committed body with chain id 2^64 in v is not requested again and marks its block invalid once its pending parent is suggested")]
    [TestCase("0x020000000000000023", WideVReply.ParentStored, TestName = "Committed body with chain id 2^64 in v marks its block invalid when its parent is stored")]
    [TestCase("0x020000000000000023", WideVReply.EntryGone, TestName = "Committed body with chain id 2^64 in v that arrives after the buffer is cleared is not a breach")]
    [TestCase("0x020000000000000023", WideVReply.NotCommitted, TestName = "Body with chain id 2^64 in v that the header does not commit to is a breach")]
    [TestCase("0x020000000000000023", WideVReply.NonCanonicalR, TestName = "Body with chain id 2^64 in v and a non-canonical r is a breach")]
    [TestCase("0x020000000000000023", WideVReply.MalformedSibling, TestName = "Committed body with chain id 2^64 in v beside a malformed body is a breach")]
    [TestCase("0x020000000000000023", WideVReply.NotMerge, TestName = "Committed body with chain id 2^64 in v is a breach for a downloader that records no invalid block")]
    public async Task Rejects_committed_body_with_legacy_v_wider_than_uint64(string v, WideVReply reply)
    {
        byte[] s = [0xa0, .. Enumerable.Repeat((byte)0x06, 32)];
        byte[] r = reply == WideVReply.NonCanonicalR ? [0x82, 0x00, 0x06] : s;
        byte[] vBytes = Bytes.FromHexString(v);
        byte[] tx = Sequence([0x80, 0x01, 0x82, 0x52, 0x08, 0x94, .. new byte[20], 0x80, 0x80, (byte)(0x80 + vBytes.Length), .. vBytes, .. r, .. s]);
        byte[] invalidBody = Sequence([.. Sequence(tx), Rlp.EmptyListByte]);
        // Uncles that are a string, not a sequence.
        byte[] siblingBody = reply == WideVReply.MalformedSibling ? [0xc2, Rlp.EmptyListByte, 0x80] : [0xc2, Rlp.EmptyListByte, Rlp.EmptyListByte];

        BlockBody encoded = BlockBodyDecoder.Instance.DecodeWithEncodedTransactions(invalidBody)!;
        Hash256 txRoot = TxTrie.CalculateRoot(encoded.Transactions);
        BlockBodyDecoder.ReturnTransactions(encoded);

        IForwardHeaderProvider headerProvider = Substitute.For<IForwardHeaderProvider>();
        IBlockValidator blockValidator = Substitute.For<IBlockValidator>();
        blockValidator.ValidateBodyAgainstHeader(default!, default!, out _).ReturnsForAnyArgs(static call =>
            BlockValidator.ValidateTxRootMatchesTxs(call.ArgAt<BlockHeader>(0), call.ArgAt<BlockBody>(1), out _)
            && BlockValidator.ValidateUnclesHashMatches(call.ArgAt<BlockHeader>(0), call.ArgAt<BlockBody>(1), out _)
            && BlockValidator.ValidateWithdrawalsHashMatches(call.ArgAt<BlockHeader>(0), call.ArgAt<BlockBody>(1), out _));
        blockValidator.ValidateBodyAgainstHeader(Arg.Any<BlockHeader>(), Arg.Any<BlockBody>(), ref Arg.Any<BlockBodyValidationCache>(), out Arg.Any<string?>())
            .Returns(static call => BlockValidator.ValidateTxRootMatchesTxs(call.ArgAt<BlockHeader>(0), call.ArgAt<BlockBody>(1), out _)
                && BlockValidator.ValidateUnclesHashMatches(call.ArgAt<BlockHeader>(0), call.ArgAt<BlockBody>(1), out _)
                && BlockValidator.ValidateWithdrawalsHashMatches(call.ArgAt<BlockHeader>(0), call.ArgAt<BlockBody>(1), out _));
        blockValidator.ValidateSuggestedBlock(default!, default!, out _, default).ReturnsForAnyArgs(true);
        bool merge = reply != WideVReply.NotMerge;
        TestSpecProvider specProvider = new(London.Instance) { TerminalTotalDifficulty = merge ? 0 : null };
        void Configure(ContainerBuilder builder) => builder
            .AddSingleton<IForwardHeaderProvider>(headerProvider)
            .AddSingleton<ISpecProvider>(specProvider)
            .AddSingleton(blockValidator);
        await using IContainer container = merge
            ? CreateMergeNode(Configure, new MergeConfig { TerminalTotalDifficulty = "0" }, new SyncConfig { FastSync = true, SnapSync = true })
            : CreateFastSyncNode(configurer: Configure);
        Context ctx = container.Resolve<Context>();
        ctx.StateMissing = true;
        IInvalidChainTracker? tracker = merge ? container.Resolve<IInvalidChainTracker>() : null;

        BlockHeader genesis = ctx.BlockTree.Genesis!;
        BlockHeader validChild = Build.A.BlockHeader.WithParent(genesis).TestObject;
        BlockHeader parent = reply == WideVReply.ParentStored ? genesis : validChild;
        BlockHeader invalidChild = Build.A.BlockHeader.WithParent(parent)
            .WithTransactionsRoot(reply == WideVReply.NotCommitted ? Keccak.Compute("another body") : txRoot).TestObject;
        BlockHeader?[] chain = reply == WideVReply.ParentStored ? [genesis, invalidChild] : [genesis, validChild, invalidChild];
        headerProvider.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IOwnedReadOnlyList<BlockHeader?>?>(new ArrayPoolList<BlockHeader?>(chain.Length, chain)));

        BlockDownloader downloader = ctx.ForwardSyncFeedComponent.BlockDownloader;
        BlocksRequest request = (await downloader.PrepareRequest(CancellationToken.None))!;
        Assert.That(request.BodiesRequests.Select(static header => header.Hash), Is.EqualTo(chain[1..].Select(static header => header!.Hash)));
        request.OwnedBodies = reply is WideVReply.ParentPending or WideVReply.ParentStored ? Encoded(invalidBody) : Encoded(siblingBody, invalidBody);
        if (reply == WideVReply.EntryGone) downloader.PruneDownloadBuffer();

        PeerInfo peerInfo = new(Substitute.For<ISyncPeer>());
        SyncResponseHandlingResult result = downloader.HandleResponse(request, peerInfo);
        // Suggests the blocks whose bodies the reply gave.
        BlocksRequest? retry = await downloader.PrepareRequest(CancellationToken.None);
        if (reply == WideVReply.ParentPending)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retry?.BodiesRequests.Select(static header => header.Hash), Is.EqualTo(new[] { validChild.Hash }), "the rejected body must not be requested again");
                Assert.That(tracker!.IsOnKnownInvalidChain(invalidChild.Hash!, out _), Is.False, "the block must not be marked before its parent is suggested");
            }

            retry!.OwnedBodies = Encoded(siblingBody);
            Assert.That(downloader.HandleResponse(retry, peerInfo), Is.EqualTo(SyncResponseHandlingResult.OK));
            retry = await downloader.PrepareRequest(CancellationToken.None);
        }

        retry?.Dispose();

        bool tracked = reply is WideVReply.Committed or WideVReply.ParentPending or WideVReply.ParentStored;
        string? breach = reply switch
        {
            WideVReply.Committed or WideVReply.ParentPending or WideVReply.ParentStored or WideVReply.EntryGone => null,
            WideVReply.NotCommitted => "invalid block received: body matches none of the requested headers",
            _ => "invalid block bodies received"
        };
        bool siblingStored = reply is not (WideVReply.ParentStored or WideVReply.EntryGone or WideVReply.NonCanonicalR or WideVReply.MalformedSibling or WideVReply.NotMerge);
        // The tracker answers the zero hash for a block whose parent precedes the merge, as genesis does here. Otherwise the
        // parent is the last valid hash only once it is executed, which insert-only sync does not do.
        Hash256? insertedParentLastValid = reply == WideVReply.ParentStored ? Keccak.Zero : null;
        Hash256 executedParentLastValid = reply == WideVReply.ParentStored ? Keccak.Zero : parent.Hash!;
        using (Assert.EnterMultipleScope())
        {
            // A reply none of whose bodies is used makes the peer sleep.
            Assert.That(result, Is.EqualTo(breach is null && reply != WideVReply.EntryGone ? SyncResponseHandlingResult.OK : SyncResponseHandlingResult.LesserQuality));
            if (breach is null)
            {
                ctx.PeerPool.DidNotReceive().ReportBreachOfProtocol(Arg.Any<PeerInfo>(), Arg.Any<DisconnectReason>(), Arg.Any<string>());
            }
            else
            {
                ctx.PeerPool.Received(1).ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed, breach);
            }

            if (tracker is not null)
            {
                Assert.That(tracker.IsOnKnownInvalidChain(invalidChild.Hash!, out Hash256? lastValidHash), Is.EqualTo(tracked));
                Assert.That(lastValidHash, Is.EqualTo(insertedParentLastValid));
                Assert.That(tracker.IsOnKnownInvalidChain(validChild.Hash!, out _), Is.False, "the valid sibling must not be marked");
            }

            Assert.That(ctx.BlockTree.FindBlock(validChild.Hash!, BlockTreeLookupOptions.None), siblingStored ? Is.Not.Null : Is.Null);
            Assert.That(ctx.BlockTree.FindBlock(invalidChild.Hash!, BlockTreeLookupOptions.None), Is.Null);
        }

        if (tracked)
        {
            // A reply that omits the body ends the wait for it. Once the parent is executed, a later pass that reaches the
            // block makes the parent its last valid hash.
            downloader.HandleResponse(new BlocksRequest { BodiesRequests = new ArrayPoolList<BlockHeader>(1, [invalidChild]) }, peerInfo);
            ctx.BlockTree.MarkChainAsProcessed([ctx.BlockTree.FindBlock(parent.Hash!, BlockTreeLookupOptions.None)!]);
            chain = [parent, invalidChild, Build.A.BlockHeader.WithParent(invalidChild).TestObject];
            await AssertRecordedOnNextPass("a record must take the parent once it is executed");

            // Newer nodes evict the record from the tracker.
            for (int i = 0; i < 1024; i++) tracker!.SetChildParent(Keccak.Compute($"child {i}"), Keccak.Compute($"parent {i}"));
            Assert.That(tracker!.IsOnKnownInvalidChain(invalidChild.Hash!, out _), Is.False, "the record must be evicted");
            await AssertRecordedOnNextPass("an evicted record must be made again");

            tracker.OnInvalidBlock(parent.Hash!, parent.ParentHash);
            tracker.IsOnKnownInvalidChain(parent.Hash!, out Hash256? parentLastValidHash);
            tracker.IsOnKnownInvalidChain(invalidChild.Hash!, out Hash256? movedLastValidHash);
            Assert.That(movedLastValidHash, Is.EqualTo(parentLastValidHash), "a parent found invalid later must move the last valid hash back");
        }

        async Task AssertRecordedOnNextPass(string message)
        {
            using BlocksRequest? again = await downloader.PrepareRequest(CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(again, Is.Null, "neither the rejected body nor its descendant may be requested");
                Assert.That(tracker!.IsOnKnownInvalidChain(invalidChild.Hash!, out Hash256? lastValidHash), Is.True, message);
                Assert.That(lastValidHash, Is.EqualTo(executedParentLastValid), message);
            }
        }

        static OwnedBlockBodies Encoded(params byte[][] bodies)
        {
            IMemoryOwner<byte> memory = MemoryPool<byte>.Shared.Rent(bodies.Sum(static body => body.Length));
            Range[] ranges = new Range[bodies.Length];
            int start = 0;
            for (int i = 0; i < bodies.Length; i++)
            {
                bodies[i].CopyTo(memory.Memory[start..]);
                ranges[i] = new Range(start, start + bodies[i].Length);
                start += bodies[i].Length;
            }

            return new OwnedBlockBodies(memory, ranges, BlockBodyDecoder.Instance);
        }

        static byte[] Sequence(byte[] content) => content.Length <= 55
            ? [(byte)(Rlp.EmptyListByte + content.Length), .. content]
            : [0xf8, (byte)content.Length, .. content];
    }

    [TestCase(new byte[] { 0xd2, 0x89, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x01, 0x80, 0x80, 0x80, 0x1b, 0x01, 0x01 }, new byte[0], true, TestName = "Committed body with a legacy nonce above 64 bits marks its block invalid")]
    [TestCase(new byte[] { 0x83, 0x06, 0xc1, 0x80 }, new byte[0], false, TestName = "Malformed frame transaction body without an SSZ root leaves its block unmarked")]
    [TestCase(new byte[] { 0xea, 0x80, 0x01, 0x01, 0x80, 0xa1, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x80, 0x1b, 0x01, 0x01 }, new byte[0], true, TestName = "Committed body with a value above 256 bits marks its block invalid")]
    [TestCase(new byte[] { 0xd2, 0x89, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x01, 0x80, 0x80, 0x80, 0x1b, 0x01, 0x01 }, new byte[] { 0xc1, 0xc0 }, false, TestName = "Undecodable body with items its header does not bind leaves its block unmarked")]
    [TestCase(new byte[] { 0x8a, 0xc9, 0x80, 0x01, 0x01, 0x80, 0x80, 0x80, 0x1b, 0x01, 0x01 }, new byte[0], false, TestName = "Valid legacy transaction wrapped in a string leaves its block unmarked")]
    public async Task Records_block_whose_committed_body_does_not_decode(byte[] encodedTx, byte[] extraItems, bool tracked)
    {
        byte[] leaf = encodedTx[0] >= Rlp.EmptyListByte ? encodedTx : encodedTx[(encodedTx[0] > 0xb7 ? 2 : 1)..];
        PatriciaTree txTrie = new();
        txTrie.Set(Rlp.Encode(0), leaf);
        txTrie.UpdateRootHash();
        (BlockDownloader downloader, IInvalidChainTracker tracker, Context ctx, IContainer node, BlockHeader invalidChild) =
            CreateMergeDownloaderWithChild(txTrie.RootHash);
        await using IContainer container = node;

        BlocksRequest request = (await downloader.PrepareRequest(CancellationToken.None))!;
        byte[] txs = ListOf(encodedTx);
        request.OwnedBodies = EncodedBodies(ListOf([.. txs, Rlp.EmptyListByte, .. extraItems]));
        PeerInfo peerInfo = new(Substitute.For<ISyncPeer>());
        SyncResponseHandlingResult result = downloader.HandleResponse(request, peerInfo);
        using BlocksRequest? retry = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
            Assert.That(tracker.IsOnKnownInvalidChain(invalidChild.Hash!, out _), Is.EqualTo(tracked));
            Assert.That(retry is null, Is.EqualTo(tracked), "a rejected body must not be requested again");
        }
        ctx.PeerPool.Received(1).ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed, "invalid block bodies received");
    }

    /// <remarks>Reporting the only peer puts the feed to sleep, which prunes the buffer before the next request records the verdict.</remarks>
    [Test]
    public async Task Records_block_whose_committed_body_does_not_decode_after_the_feed_slept()
    {
        byte[] leaf = [0xd2, 0x89, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x01, 0x80, 0x80, 0x80, 0x1b, 0x01, 0x01];
        (BlockDownloader downloader, IInvalidChainTracker tracker, _, IContainer node, BlockHeader invalidChild) =
            CreateMergeDownloaderWithChild(TxTrie.CalculateRoot([leaf]));
        await using IContainer container = node;

        BlocksRequest request = (await downloader.PrepareRequest(CancellationToken.None))!;
        request.OwnedBodies = EncodedBodies(ListOf([.. ListOf(leaf), Rlp.EmptyListByte]));
        downloader.HandleResponse(request, new PeerInfo(Substitute.For<ISyncPeer>()));
        downloader.PruneDownloadBuffer();
        using BlocksRequest? retry = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracker.IsOnKnownInvalidChain(invalidChild.Hash!, out _), Is.True);
            Assert.That(retry, Is.Null);
        }
    }

    [Test]
    public async Task Undecodable_body_with_a_trailing_item_leaves_its_block_unmarked()
    {
        byte[] tx = [0xc9, 0x80, 0x01, 0x01, 0x80, 0x80, 0x80, 0x1b, 0x01, 0x01];
        byte[] content = [0xca, .. tx, Rlp.EmptyListByte, Rlp.EmptyListByte, Rlp.EmptyListByte];
        await AssertBodyLeavesBlockUnmarked([(byte)(Rlp.EmptyListByte + content.Length), .. content], TxTrie.CalculateRoot([tx]), Keccak.EmptyTreeHash);
    }

    [Test]
    public async Task Body_with_withdrawals_over_the_local_count_limit_leaves_its_block_unmarked()
    {
        byte[] tx = [0xc9, 0x80, 0x01, 0x01, 0x80, 0x80, 0x80, 0x1b, 0x01, 0x01];
        byte[][] leaves = new byte[BlockBodyDecoder.WithdrawalsCountLimit.Limit + 1][];
        Array.Fill(leaves, new byte[] { Rlp.EmptyListByte });
        byte[] withdrawals = [0xf9, (byte)(leaves.Length >> 8), (byte)leaves.Length, .. Enumerable.Repeat(Rlp.EmptyListByte, leaves.Length)];
        byte[] content = [0xca, .. tx, Rlp.EmptyListByte, .. withdrawals];
        await AssertBodyLeavesBlockUnmarked([0xf9, (byte)(content.Length >> 8), (byte)content.Length, .. content], TxTrie.CalculateRoot([tx]), TxTrie.CalculateRoot(leaves));
    }

    [Test]
    public async Task Body_with_an_authorization_list_over_the_local_limit_leaves_its_block_unmarked()
    {
        int tuples = checked((int)(RlpLimit.MaxBlockGas / GasCostOf.PerAuthBaseCost + 1)) + 1;
        byte[] authorizations = Prefixed(0xc0, Enumerable.Repeat(Rlp.EmptyListByte, tuples).ToArray());
        byte[] payload = [0x01, 0x80, 0x80, 0x80, 0x80, 0x80 + Address.Size, .. new byte[Address.Size], 0x80, 0x80, Rlp.EmptyListByte, .. authorizations, 0x80, 0x80, 0x80];
        byte[] leaf = [(byte)TxType.SetCode, .. Prefixed(0xc0, payload)];
        byte[] txs = Prefixed(0xc0, Prefixed(0x80, leaf));
        byte[] content = [.. txs, Rlp.EmptyListByte];
        await AssertBodyLeavesBlockUnmarked(Prefixed(0xc0, content), TxTrie.CalculateRoot([leaf]), null);

        static byte[] Prefixed(byte offset, byte[] content)
        {
            if (content.Length <= 55) return [(byte)(offset + content.Length), .. content];
            byte[] length = BitConverter.GetBytes(content.Length).Reverse().SkipWhile(static b => b == 0).ToArray();
            return [(byte)(offset + 55 + length.Length), .. length, .. content];
        }
    }

    [Test]
    public async Task Frame_transaction_body_with_more_frames_than_allowed_leaves_its_block_unmarked()
    {
        byte[] frames = [0xf8, (byte)(Eip8141Constants.MaxFrames + 1), .. Enumerable.Repeat(Rlp.EmptyListByte, Eip8141Constants.MaxFrames + 1)];
        byte[] payload = [0x01, Rlp.EmptyListByte, 0x80, 0x80 + Address.Size, .. new byte[Address.Size], .. frames];
        byte[] leaf = [(byte)TxType.FrameTx, 0xf8, (byte)payload.Length, .. payload];
        await Records_block_whose_committed_body_does_not_decode([0xb8, (byte)leaf.Length, .. leaf], [], false);
    }

    [TestCase(Eip8141Constants.MaxFrames + 1, 0)]
    [TestCase(1, Eip8250Constants.MaxNonceKeys + 1)]
    public async Task Frame_transaction_body_over_a_count_limit_marks_its_block_invalid(int frameCount, int keyCount)
    {
        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            ChainId = 1,
            SenderAddress = TestItem.AddressA,
            MaxFee = 1,
            GasPrice = 0,
            NonceKeys = keyCount == 0 ? null : [.. Enumerable.Range(1, keyCount).Select(static i => (UInt256)i)],
            Frames = [.. Enumerable.Repeat(new TxFrame(FrameMode.Default, FrameFlags.None, null, 1, 0, UInt256.Zero, default), frameCount)],
        };
        byte[] encoded = TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping);
        byte[] leaf = new byte[1 + FrameTxSsz.RootLength];
        leaf[0] = (byte)TxType.FrameTx;
        FrameTxSsz.WriteTransactionRoot(tx, leaf.AsSpan(1));
        PatriciaTree txTrie = new();
        txTrie.Set(Rlp.Encode(0), leaf);
        txTrie.UpdateRootHash();
        (BlockDownloader downloader, IInvalidChainTracker tracker, Context _, IContainer node, BlockHeader child) =
            CreateMergeDownloaderWithChild(txTrie.RootHash);
        await using IContainer container = node;

        BlocksRequest request = (await downloader.PrepareRequest(CancellationToken.None))!;
        byte[] body = Prefixed(0xc0, [.. Prefixed(0xc0, Prefixed(0x80, encoded)), Rlp.EmptyListByte]);
        request.OwnedBodies = EncodedBodies(body);
        PeerInfo peerInfo = new(Substitute.For<ISyncPeer>());
        SyncResponseHandlingResult result = downloader.HandleResponse(request, peerInfo);
        using BlocksRequest? retry = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
            Assert.That(tracker.IsOnKnownInvalidChain(child.Hash!, out _), Is.True);
            Assert.That(retry, Is.Null);
        }

        static byte[] Prefixed(byte offset, byte[] content)
        {
            if (content.Length <= 55) return [(byte)(offset + content.Length), .. content];
            byte[] length = BitConverter.GetBytes(content.Length).Reverse().SkipWhile(static b => b == 0).ToArray();
            return [(byte)(offset + 55 + length.Length), .. length, .. content];
        }
    }

    [Test]
    public async Task Body_failing_with_a_non_rlp_exception_leaves_its_block_unmarked_and_reports_the_peer()
    {
        byte[] body = ThrowingHeaderDecoder.BodyWithUncle();
        (BlockDownloader downloader, IInvalidChainTracker tracker, Context ctx, IContainer node, BlockHeader child) =
            CreateMergeDownloaderWithChild(Keccak.EmptyTreeHash, unclesHash: UnclesHashOf(body));
        await using IContainer container = node;
        PeerInfo peerInfo = new(Substitute.For<ISyncPeer>());

        BlocksRequest request = (await downloader.PrepareRequest(CancellationToken.None))!;
        request.OwnedBodies = EncodedBodies(body, ThrowingHeaderDecoder.BodyDecoder);
        SyncResponseHandlingResult result = downloader.HandleResponse(request, peerInfo);
        using BlocksRequest? retry = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
            Assert.That(tracker.IsOnKnownInvalidChain(child.Hash!, out _), Is.False);
            Assert.That(retry, Is.Not.Null);
        }
        ctx.PeerPool.Received(1).ReportBreachOfProtocol(peerInfo, DisconnectReason.ForwardSyncFailed, "invalid block bodies received");
    }

    private static byte[] ListOf(byte[] content) => content.Length <= 55
        ? [(byte)(Rlp.EmptyListByte + content.Length), .. content]
        : [0xf8, (byte)content.Length, .. content];

    private async Task AssertBodyLeavesBlockUnmarked(byte[] body, Hash256 txRoot, Hash256? withdrawalsRoot)
    {
        (BlockDownloader downloader, IInvalidChainTracker tracker, Context _, IContainer node, BlockHeader child) =
            CreateMergeDownloaderWithChild(txRoot, withdrawalsRoot);
        await using IContainer container = node;

        BlocksRequest request = (await downloader.PrepareRequest(CancellationToken.None))!;
        request.OwnedBodies = EncodedBodies(body);
        SyncResponseHandlingResult result = downloader.HandleResponse(request, new PeerInfo(Substitute.For<ISyncPeer>()));
        using BlocksRequest? retry = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
            Assert.That(tracker.IsOnKnownInvalidChain(child.Hash!, out _), Is.False);
            Assert.That(retry, Is.Not.Null);
        }
    }

    private static Hash256 UnclesHashOf(byte[] body)
    {
        RlpReader reader = new RlpReader(body).EnterSequence(out _);
        reader.ReadEncodedItem();
        return Keccak.Compute(reader.ReadEncodedItem());
    }

    [Test]
    public async Task Valid_withdrawal_wrapped_in_a_string_leaves_its_block_unmarked()
    {
        byte[] tx = [0xc9, 0x80, 0x01, 0x01, 0x80, 0x80, 0x80, 0x1b, 0x01, 0x01];
        byte[] withdrawal = [0xd8, 0x80, 0x80, 0x94, .. new byte[Address.Size], 0x80];
        byte[] withdrawals = [(byte)(Rlp.EmptyListByte + 1 + withdrawal.Length), (byte)(Rlp.EmptyByteArrayByte + withdrawal.Length), .. withdrawal];
        byte[] content = [0xca, .. tx, Rlp.EmptyListByte, .. withdrawals];
        (BlockDownloader downloader, IInvalidChainTracker tracker, Context ctx, IContainer node, BlockHeader child) =
            CreateMergeDownloaderWithChild(TxTrie.CalculateRoot([tx]), TxTrie.CalculateRoot([withdrawal]));
        await using IContainer container = node;

        BlocksRequest request = (await downloader.PrepareRequest(CancellationToken.None))!;
        request.OwnedBodies = EncodedBodies([(byte)(Rlp.EmptyListByte + content.Length), .. content]);
        PeerInfo peerInfo = new(Substitute.For<ISyncPeer>());
        SyncResponseHandlingResult result = downloader.HandleResponse(request, peerInfo);
        using BlocksRequest? retry = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
            Assert.That(tracker.IsOnKnownInvalidChain(child.Hash!, out _), Is.False);
            Assert.That(retry, Is.Not.Null);
        }
    }

    [Test]
    public async Task Valid_block_retried_after_a_transport_decode_error_is_accepted_and_not_marked()
    {
        byte[] tx = [0xc9, 0x80, 0x01, 0x01, 0x80, 0x80, 0x80, 0x1b, 0x01, 0x01];
        byte[] body = [0xcc, 0xca, .. tx, Rlp.EmptyListByte];
        (BlockDownloader downloader, IInvalidChainTracker tracker, Context ctx, IContainer node, BlockHeader child) =
            CreateMergeDownloaderWithChild(TxTrie.CalculateRoot([tx]));
        await using IContainer container = node;
        PeerInfo peerInfo = new(Substitute.For<ISyncPeer>());

        BlocksRequest request = (await downloader.PrepareRequest(CancellationToken.None))!;
        request.OwnedBodies = EncodedBodies(body[..^1]);
        SyncResponseHandlingResult truncated = downloader.HandleResponse(request, peerInfo);

        using BlocksRequest retry = (await downloader.PrepareRequest(CancellationToken.None))!;
        Assert.That(retry.BodiesRequests.Select(static header => header.Hash), Is.EqualTo(new[] { child.Hash }), "the body must be requested again");
        retry.OwnedBodies = EncodedBodies(body);
        SyncResponseHandlingResult accepted = downloader.HandleResponse(retry, peerInfo);
        using BlocksRequest? next = await downloader.PrepareRequest(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(truncated, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
            Assert.That(accepted, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(ctx.BlockTree.FindBlock(child.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(tracker.IsOnKnownInvalidChain(child.Hash!, out _), Is.False);
        }
    }

    private (BlockDownloader, IInvalidChainTracker, Context, IContainer, BlockHeader) CreateMergeDownloaderWithChild(Hash256 txRoot, Hash256? withdrawalsRoot = null, Hash256? unclesHash = null)
    {
        IBlockValidator blockValidator = Substitute.For<IBlockValidator>();
        blockValidator.ValidateBodyAgainstHeader(default!, default!, out _).ReturnsForAnyArgs(true);
        blockValidator.ValidateBodyAgainstHeader(Arg.Any<BlockHeader>(), Arg.Any<BlockBody>(), ref Arg.Any<BlockBodyValidationCache>(), out Arg.Any<string?>())
            .Returns(true);
        blockValidator.ValidateSuggestedBlock(default!, default!, out _, default).ReturnsForAnyArgs(true);
        IForwardHeaderProvider headerProvider = Substitute.For<IForwardHeaderProvider>();
        TestSpecProvider specProvider = new(London.Instance) { TerminalTotalDifficulty = 0 };
        IContainer container = CreateMergeNode(builder => builder
            .AddSingleton<IForwardHeaderProvider>(headerProvider)
            .AddSingleton<ISpecProvider>(specProvider)
            .AddSingleton(blockValidator), new MergeConfig { TerminalTotalDifficulty = "0" });
        Context ctx = container.Resolve<Context>();

        BlockHeader genesis = ctx.BlockTree.Genesis!;
        BlockHeader child = Build.A.BlockHeader.WithParent(genesis).WithTransactionsRoot(txRoot)
            .WithUnclesHash(unclesHash ?? Keccak.OfAnEmptySequenceRlp).WithWithdrawalsRoot(withdrawalsRoot).TestObject;
        BlockHeader?[] chain = [genesis, child];
        headerProvider.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IOwnedReadOnlyList<BlockHeader?>?>(new ArrayPoolList<BlockHeader?>(chain.Length, chain)));

        return (ctx.ForwardSyncFeedComponent.BlockDownloader, container.Resolve<IInvalidChainTracker>(), ctx, container, child);
    }

    private static OwnedBlockBodies EncodedBodies(byte[] body, BlockBodyDecoder? decoder = null)
    {
        IMemoryOwner<byte> memory = MemoryPool<byte>.Shared.Rent(body.Length);
        body.CopyTo(memory.Memory);
        return new OwnedBlockBodies(memory, [new Range(0, body.Length)], decoder ?? BlockBodyDecoder.Instance);
    }

    private IContainer CreateMergeNode(Action<ContainerBuilder>? configurer = null, params IConfig[] configs)
    {
        IConfigProvider configProvider = new ConfigProvider(configs);
        return CreateNode((builder) =>
        {
            builder
                .AddModule(new TestMergeModule())
                .AddSingleton<PostMergeContext>();
            configurer?.Invoke(builder);
        }, configProvider);
    }

    private IContainer CreateMergeNode(BlockTreeTests.BlockTreeTestScenario.ScenarioBuilder treeBuilder, params IConfig[] configs) =>
        CreateMergeNode((builder) =>
        {
            builder
                .AddSingleton<IBlockTree>(treeBuilder.NotSyncedTree)
                .AddKeyedSingleton<IDb>(DbNames.Metadata, treeBuilder.NotSyncedTreeBuilder.MetadataDb)
                .AddDecorator<IBlockTree, StateTrackingBlockTree>();
        }, configs);

    private sealed class BlockLookupRecordingBlockTree(IBlockTree blockTree) : BlockTreeTestDouble(blockTree)
    {
        private readonly ConcurrentQueue<Hash256> _lookedUpBlocks = new();

        public IReadOnlyCollection<Hash256> LookedUpBlocks => _lookedUpBlocks;

        public override Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null)
        {
            _lookedUpBlocks.Enqueue(blockHash);
            return base.FindBlock(blockHash, options, blockNumber);
        }
    }

    private record PostMergeContext(
        IBeaconPivot BeaconPivot,
        IPoSSwitcher PoSSwitcher,
        ResponseBuilder ResponseBuilder,
        SyncFeedComponent<BlocksRequest> ForwardSyncFeedComponent,
        IForwardSyncController ForwardSyncController,
        IBlockTree BlockTree,
        IReceiptStorage ReceiptStorage,
        ISyncPeerPool PeerPool
    ) : Context(
        ResponseBuilder,
        ForwardSyncFeedComponent,
        ForwardSyncController,
        BlockTree,
        ReceiptStorage,
        PeerPool
    )
    {
        public void InsertBeaconHeaderFrom(SyncPeerMock syncPeer, ulong high, ulong low)
        {
            BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.BeaconHeaderInsert;
            for (ulong i = high; i >= low; --i)
            {
                BlockHeader? beaconHeader = syncPeer.BlockTree.FindHeader(i, BlockTreeLookupOptions.None)!;

                AddBlockResult insertResult = BlockTree!.Insert(beaconHeader!, syncPeer.BlockTree.GetTotalDifficulty(beaconHeader!), headerOptions);
                Assert.That(insertResult, Is.EqualTo(AddBlockResult.Added));
                if (i == low) break;
            }
        }

        public override void ShouldFastSyncedUntil(ulong blockNumber) =>
            // With post merge, best suggested header always follow beacon pivot but not necessarily synced.
            // But BestSuggestedBody is updated, unlike PreMerge.
            // I don't make the rules
            Assert.That(BlockTree.BestSuggestedBody!.Number, Is.EqualTo(blockNumber));
    }
}
