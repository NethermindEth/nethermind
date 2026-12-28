// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test;

[Parallelizable(ParallelScope.All)]
public class ChainHeadInfoProviderTests
{
    private const ulong HeadGasLimit = 30_000_000;

    [Test]
    public async Task Test_chain_reports_the_shared_processing_state()
    {
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create();
        BlockProcessingTracker tracker = chain.Container.Resolve<BlockProcessingTracker>();
        tracker.IsProcessingBlock = true;
        Assert.That(chain.ChainHeadInfoProvider.IsProcessingBlock, Is.True);
        tracker.IsProcessingBlock = false;
        Assert.That(chain.ChainHeadInfoProvider.IsProcessingBlock, Is.False);
    }

    [TestCase(9_999_999UL, 12_000_000UL, TestName = "seeds_from_the_processed_head_while_syncing")]
    [TestCase(9_999_999UL, 9_999_999UL, TestName = "seeds_from_the_processed_head_when_synced")]
    public void Head_number_is_seeded_from_the_processed_head(ulong headNumber, ulong bestKnownNumber)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.WithNumber(headNumber).WithGasLimit(HeadGasLimit).TestObject);
        blockTree.BestKnownNumber.Returns(bestKnownNumber);

        Assert.That(CreateProvider(blockTree).HeadNumber, Is.EqualTo(headNumber));
    }

    [Test]
    public void Head_number_is_zero_on_a_fresh_database()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns((Block?)null);
        blockTree.BestKnownNumber.Returns(12_000_000UL);

        ChainHeadInfoProvider provider = CreateProvider(blockTree);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.HeadNumber, Is.Zero);
            Assert.That(provider.BlockGasLimit, Is.Null);
        }
    }

    [Test]
    public void Head_facts_are_seeded_from_a_processed_head()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.WithNumber(9_999_999).WithGasLimit(HeadGasLimit)
            .WithBaseFeePerGas(7).WithTimestamp(1_000_000).TestObject);

        ChainHeadInfoProvider provider = CreateProvider(blockTree);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.BlockGasLimit, Is.EqualTo(HeadGasLimit));
            Assert.That(provider.CurrentBaseFee, Is.EqualTo((UInt256)7));
            Assert.That(provider.HeadTimestamp, Is.EqualTo(1_000_000));
        }
    }

    [Test]
    public void Head_facts_are_not_seeded_from_a_genesis_head()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.WithNumber(0).WithGasLimit(5_000).WithBaseFeePerGas(7).TestObject);

        ChainHeadInfoProvider provider = CreateProvider(blockTree);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.HeadNumber, Is.Zero);
            Assert.That(provider.BlockGasLimit, Is.Null);
            Assert.That(provider.CurrentBaseFee, Is.EqualTo(UInt256.Zero));
        }
    }

    [TestCase(true, false, ExpectedResult = false, TestName = "Not_syncing_after_a_switch_to_a_much_shorter_branch")]
    [TestCase(false, false, ExpectedResult = true, TestName = "Syncing_when_the_blocks_above_the_head_are_not_processed")]
    [TestCase(true, true, ExpectedResult = true, TestName = "Syncing_when_canonical_blocks_above_the_head_are_executed_again")]
    public bool Is_syncing_with_a_best_block_far_above_the_head(bool bestProcessed, bool bestCanonical)
    {
        BlockHeader best = Build.A.BlockHeader.WithNumber(100).TestObject;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.WithNumber(60).WithGasLimit(HeadGasLimit).TestObject);
        blockTree.FindBestSuggestedHeader().Returns(best);
        blockTree.FindLevel(100).Returns(new ChainLevelInfo(bestCanonical, new BlockInfo(best.Hash!, 0) { WasProcessed = bestProcessed }));

        return CreateProvider(blockTree).IsSyncing;
    }

    [Test]
    public void Production_parent_state_stays_bound_when_the_head_changes([Values] bool buildsOnHead)
    {
        Block parent = Build.A.Block.WithNumber(15).TestObject;
        Block other = Build.A.Block.WithNumber(16).WithParent(parent).TestObject;
        BlockHeader target = Build.A.BlockHeader.WithParent(parent.Header).TestObject;
        IBlockTree tree = Substitute.For<IBlockTree>();
        tree.Head.Returns(buildsOnHead ? parent : other);
        tree.FindHeader(parent.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded, parent.Number).Returns(parent.Header);
        IChainHeadSpecProvider spec = Substitute.For<IChainHeadSpecProvider>();
        spec.GetSpec(Arg.Any<ForkActivation>()).Returns(Cancun.Instance);
        ChainHeadInfoProvider provider = new(spec, tree, Substitute.For<IStateReader>(), new());

        IReadOnlyStateProvider? state = provider.GetProductionParentState(target);
        tree.Head.Returns(other);
        Assert.That((state as SpecificBlockReadOnlyStateProvider)?.BaseBlock, Is.SameAs(parent.Header));
    }

    private static ChainHeadInfoProvider CreateProvider(IBlockTree blockTree)
    {
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(Cancun.Instance);
        return new ChainHeadInfoProvider(specProvider, blockTree, Substitute.For<IReadOnlyStateProvider>(), new());
    }
}
