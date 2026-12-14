// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.ForkChoice;
using Nethermind.Blockchain.Headers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Init.Modules;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Xdc.RLP;
using Nethermind.Xdc.Test.Helpers;
using Nethermind.Xdc.Types;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

[TestFixture, Parallelizable(ParallelScope.All)]
internal class XdcBlockTreeTests
{
    [TestCase(true, TestName = "Suggest_BlockBelowFinalizedHeight_WhenBodyAlreadyStored_ReturnsAlreadyKnownAndKeepsTheBody")]
    [TestCase(false, TestName = "Suggest_BlockBelowFinalizedHeight_WhenOnlyHeaderKnown_ReturnsAlreadyKnownAndKeepsTheBody")]
    public void Suggest_BlockBelowFinalizedHeight_WhenKnown_ReturnsAlreadyKnownAndKeepsTheBody(bool bodyAlreadyStored)
    {
        (XdcBlockTree blockTree, IXdcConsensusContext consensus) = BuildBlockTree();

        Block genesis = XdcBlock(0UL, Keccak.Zero);
        Block block1 = XdcBlock(1UL, genesis.Hash!);
        Block block2 = XdcBlock(2UL, block1.Hash!);

        blockTree.SuggestBlock(genesis);
        if (bodyAlreadyStored)
        {
            blockTree.SuggestBlock(block1);
        }
        else
        {
            blockTree.Insert(block1.Header); // sync inserts headers ahead of the bodies
        }
        blockTree.SuggestBlock(block2);
        blockTree.UpdateHeadBlock(block2.Hash!);

        consensus.HighestCommitBlock.Returns(new BlockRoundInfo(block2.Hash!, 1, block2.Number));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.SuggestBlock(block1), Is.EqualTo(AddBlockResult.AlreadyKnown));
            Assert.That(blockTree.FindBlock(block1.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded, blockNumber: block1.Number),
                Is.Not.Null, "the finalized-height branch must delegate to the base so a re-suggested body is kept");
        }
    }

    [Test]
    public void Suggest_BlockBelowFinalizedHeight_WhenUnknown_ReturnsInvalidBlock()
    {
        (XdcBlockTree blockTree, IXdcConsensusContext consensus) = BuildBlockTree();

        Block genesis = XdcBlock(0UL, Keccak.Zero);
        Block block1 = XdcBlock(1UL, genesis.Hash!);
        Block block2 = XdcBlock(2UL, block1.Hash!);

        blockTree.SuggestBlock(genesis);
        blockTree.SuggestBlock(block1);
        blockTree.SuggestBlock(block2);
        blockTree.UpdateHeadBlock(block2.Hash!);

        consensus.HighestCommitBlock.Returns(new BlockRoundInfo(block2.Hash!, 1, block2.Number));

        Block unknown = XdcBlock(1UL, genesis.Hash!, nonce: 1UL);
        Assert.That(blockTree.SuggestBlock(unknown), Is.EqualTo(AddBlockResult.InvalidBlock));
    }

    [Test]
    public void Suggest_BlockAboveFinalizedHeight_ConnectedToFinalizedChain_ReturnsAdded()
    {
        (XdcBlockTree blockTree, IXdcConsensusContext consensus) = BuildBlockTree();

        Block genesis = XdcBlock(0UL, Keccak.Zero);
        Block block1 = XdcBlock(1UL, genesis.Hash!);
        Block block2 = XdcBlock(2UL, block1.Hash!);
        Block block3 = XdcBlock(3UL, block2.Hash!);

        blockTree.SuggestBlock(genesis);
        blockTree.SuggestBlock(block1);
        blockTree.SuggestBlock(block2);
        blockTree.SuggestBlock(block3);
        blockTree.UpdateHeadBlock(block3.Hash!);

        consensus.HighestCommitBlock.Returns(new BlockRoundInfo(block2.Hash!, 1, block2.Number));

        Block block3Alt = XdcBlock(3UL, block2.Hash!, nonce: 1UL);
        Assert.That(blockTree.SuggestBlock(block3Alt), Is.EqualTo(AddBlockResult.Added));
    }

    [Test]
    public void Suggest_BlockAboveFinalizedHeight_ForkBeforeFinalized_ReturnsInvalidBlock()
    {
        (XdcBlockTree blockTree, IXdcConsensusContext consensus) = BuildBlockTree();

        Block genesis = XdcBlock(0UL, Keccak.Zero);
        Block block1 = XdcBlock(1UL, genesis.Hash!);
        Block block2 = XdcBlock(2UL, block1.Hash!);
        Block block3 = XdcBlock(3UL, block2.Hash!);

        // block2Fork forks at height 2 — same height as the finalized block
        Block block2Fork = XdcBlock(2UL, block1.Hash!, nonce: 1UL);
        Block block3Fork = XdcBlock(3UL, block2Fork.Hash!);

        blockTree.SuggestBlock(genesis);
        blockTree.SuggestBlock(block1);
        blockTree.SuggestBlock(block2);
        blockTree.SuggestBlock(block2Fork);
        blockTree.SuggestBlock(block3);
        blockTree.UpdateHeadBlock(block3.Hash!);

        consensus.HighestCommitBlock.Returns(new BlockRoundInfo(block2.Hash!, 1, block2.Number));

        Assert.That(blockTree.SuggestBlock(block3Fork), Is.EqualTo(AddBlockResult.InvalidBlock));
    }

    [Test]
    public void Suggest_BlockAboveFinalizedHeight_UnknownParent_ReturnsUnknownParent()
    {
        (XdcBlockTree blockTree, IXdcConsensusContext consensus) = BuildBlockTree();

        Block genesis = XdcBlock(0UL, Keccak.Zero);
        Block block1 = XdcBlock(1UL, genesis.Hash!);
        blockTree.SuggestBlock(genesis);
        blockTree.SuggestBlock(block1);
        blockTree.UpdateHeadBlock(block1.Hash!);

        consensus.HighestCommitBlock.Returns(new BlockRoundInfo(block1.Hash!, 1, block1.Number));

        Block disconnected = XdcBlock(2UL, Keccak.Compute("other"));
        Assert.That(blockTree.SuggestBlock(disconnected), Is.EqualTo(AddBlockResult.UnknownParent));
    }

    [TestCase(5UL, false, true)] // higher round from a remote (non-self-mined) block overrides an equal-TD self-mined head
    [TestCase(1UL, false, false)] // same round from a remote block does not override - self-mined tie-break still applies
    [TestCase(1UL, true, true)] // same round, also self-mined, overrides (unchanged proposal-race behavior)
    [TestCase(0UL, true, false)] // lower round does not override, even if self-mined
    public void IsSameTdButPreferred_BreaksEqualTdTieByRoundThenSelfMined(ulong candidateRound, bool candidateSelfMined, bool expectedOverride)
    {
        XdcBlockHeader head = XdcHeaderWithRound(1UL, Keccak.Zero, round: 1, selfMined: true);
        XdcBlockHeader candidate = XdcHeaderWithRound(1UL, Keccak.Zero, round: candidateRound, selfMined: candidateSelfMined, nonce: 1UL);

        Assert.That(XdcSuggestedBlockComparer.IsSameTdButPreferred(candidate, 2, head, 2), Is.EqualTo(expectedOverride));
    }

    [Test]
    public void IsSameTdButPreferred_DifferentTotalDifficulty_NeverOverrides()
    {
        XdcBlockHeader head = XdcHeaderWithRound(1UL, Keccak.Zero, round: 1, selfMined: false);
        XdcBlockHeader candidate = XdcHeaderWithRound(1UL, Keccak.Zero, round: 5, selfMined: true, nonce: 1UL);

        Assert.That(XdcSuggestedBlockComparer.IsSameTdButPreferred(candidate, 3, head, 2), Is.False);
    }

    [Test]
    public void IsSameTdButPreferred_MissingConsensusData_NeverOverrides()
    {
        XdcBlockHeader head = XdcHeaderWithRound(1UL, Keccak.Zero, round: 1, selfMined: false);
        XdcBlockHeader candidate = Build.A.XdcBlockHeader().WithNumber(1UL).TestObject;

        Assert.That(XdcSuggestedBlockComparer.IsSameTdButPreferred(candidate, 2, head, 2), Is.False);
    }

    private static XdcBlockHeader XdcHeaderWithRound(ulong number, Hash256 parentHash, ulong round, bool selfMined, ulong nonce = 0)
    {
        XdcBlockHeader header = new(
            parentHash,
            Keccak.OfAnEmptySequenceRlp,
            Address.Zero,
            UInt256.One,
            number,
            XdcConstants.DefaultTargetGasLimit,
            1_700_000_000,
            [],
            isSelfMined: selfMined)
        {
            Nonce = nonce
        };
        header.ExtraConsensusData = new ExtraFieldsV2(round, null!);
        header.Hash = header.CalculateHash().ToHash256();
        return header;
    }

    private static Block XdcBlock(ulong number, Hash256 parentHash, ulong nonce = 0)
    {
        XdcBlockHeader header = Build.A.XdcBlockHeader()
            .WithNumber(number)
            .WithParentHash(parentHash)
            .TestObject;
        header.Nonce = nonce;
        header.Hash = header.CalculateHash().ToHash256();
        return Build.A.Block.WithHeader(header).TestObject;
    }

    [Test]
    public async Task Block_processing_blockhash_lookups_keep_the_stack_slab()
    {
        using XdcTestBlockchain blockchain = await XdcTestBlockchain.Create();
        IBlockhashProvider provider = ((MainProcessingContext)blockchain.MainProcessingContext).LifetimeScope.Resolve<IBlockhashProvider>();
        (XdcBlockTree blockTree, _) = BuildBlockTree();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IStackIndependentBlockhashLookup.Declares(provider), Is.True, "untraced Xdc block processing must run on the stack slab");
            Assert.That(IStackIndependentBlockhashLookup.Declares(blockTree), Is.True);
            // A subclass can re-implement header lookups, so only the exact store and tree types declare.
            Assert.That(IStackIndependentBlockhashLookup.Declares(new XdcHeaderStoreSubclass()), Is.False);
            Assert.That(IStackIndependentBlockhashLookup.Declares(BuildBlockTree(new XdcHeaderStoreSubclass()).Item1), Is.False);
            Assert.That(IStackIndependentBlockhashLookup.Declares(BuildBlockTree(subclassTree: true).Item1), Is.False);
        }
    }

    private sealed class XdcHeaderStoreSubclass() : XdcHeaderStore(new TestMemDb(), new TestMemDb(), new XdcHeaderDecoder());

    private sealed class XdcBlockTreeSubclass(IXdcConsensusContext consensus, BlockTreeBuilder builder, IHeaderStore headerStore) : XdcBlockTree(
        consensus, builder.BlockStore, headerStore, builder.BlockInfoDb, builder.MetadataDb, builder.BadBlockStore, builder.BlockAccessListStore,
        builder.ChainLevelInfoRepository, MainnetSpecProvider.Instance, builder.SyncConfig, builder.StateBoundary, builder.BlockInfoSkipList,
        new TotalDifficultySuggestedBlockComparer(builder.BlockInfoSkipList, MainnetSpecProvider.Instance), LimboLogs.Instance, new BlockTreeMutationLock());

    private static (XdcBlockTree, IXdcConsensusContext) BuildBlockTree(XdcHeaderStore? headerStore = null, bool subclassTree = false)
    {
        IXdcConsensusContext consensus = Substitute.For<IXdcConsensusContext>();
        consensus.HighestCommitBlock.Returns((BlockRoundInfo)null!);

        XdcHeaderStore xdcHeaderStore = headerStore ?? new(new TestMemDb(), new TestMemDb(), new XdcHeaderDecoder());
        BlockTreeBuilder builder = Build.A.BlockTree(MainnetSpecProvider.Instance)
            .WithHeaderStore(xdcHeaderStore)
            .WithoutSettingHead;

        XdcBlockTree blockTree = subclassTree ? new XdcBlockTreeSubclass(consensus, builder, xdcHeaderStore) : new XdcBlockTree(
            consensus,
            builder.BlockStore,
            xdcHeaderStore,
            builder.BlockInfoDb,
            builder.MetadataDb,
            builder.BadBlockStore,
            builder.BlockAccessListStore,
            builder.ChainLevelInfoRepository,
            MainnetSpecProvider.Instance,
            builder.SyncConfig,
            builder.StateBoundary,
            builder.BlockInfoSkipList,
            new TotalDifficultySuggestedBlockComparer(builder.BlockInfoSkipList, MainnetSpecProvider.Instance),
            LimboLogs.Instance,
            new BlockTreeMutationLock());

        return (blockTree, consensus);
    }
}
