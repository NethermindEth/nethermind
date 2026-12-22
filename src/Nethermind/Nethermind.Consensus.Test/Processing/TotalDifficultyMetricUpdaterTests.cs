// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using Nethermind.Blockchain.SkipList;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;
using BlockchainMetrics = Nethermind.Blockchain.Metrics;

namespace Nethermind.Consensus.Test.Processing;

[NonParallelizable]
public class TotalDifficultyMetricUpdaterTests
{
    [Test]
    public void Publishes_total_difficulty_of_processed_blocks_until_disposed()
    {
        UInt256 originalTotalDifficulty = BlockchainMetrics.TotalDifficulty;
        try
        {
            IBranchProcessor branchProcessor = Substitute.For<IBranchProcessor>();
            IBlockInfoSkipList blockInfoSkipList = Substitute.For<IBlockInfoSkipList>();
            Block known = Build.A.Block.WithNumber(1).TestObject;
            Block unknown = Build.A.Block.WithNumber(2).TestObject;
            blockInfoSkipList.GetTotalDifficulty(known.Header).Returns((UInt256)123);
            blockInfoSkipList.GetTotalDifficulty(unknown.Header).Returns((UInt256?)null);

            TotalDifficultyMetricUpdater updater = new(branchProcessor, blockInfoSkipList);

            branchProcessor.BlockProcessed += Raise.EventWith(new BlockProcessedEventArgs(known, []));
            Assert.That(BlockchainMetrics.TotalDifficulty, Is.EqualTo((UInt256)123));

            branchProcessor.BlockProcessed += Raise.EventWith(new BlockProcessedEventArgs(unknown, []));
            Assert.That(BlockchainMetrics.TotalDifficulty, Is.EqualTo(UInt256.Zero));

            updater.Dispose();
            branchProcessor.BlockProcessed += Raise.EventWith(new BlockProcessedEventArgs(known, []));
            Assert.That(BlockchainMetrics.TotalDifficulty, Is.EqualTo(UInt256.Zero));
        }
        finally
        {
            BlockchainMetrics.TotalDifficulty = originalTotalDifficulty;
        }
    }

    [Test]
    public void Total_difficulty_is_looked_up_unless_a_zero_difficulty_block_extends_the_last_one()
    {
        Block powBlock = Build.A.Block.WithNumber(1).WithDifficulty(2).TestObject;
        Block terminalBlock = Build.A.Block.WithParent(powBlock).WithDifficulty(2).TestObject;
        Block firstPosBlock = Build.A.Block.WithParent(terminalBlock).WithDifficulty(0).TestObject;
        Block secondPosBlock = Build.A.Block.WithParent(firstPosBlock).WithDifficulty(0).TestObject;
        Block positiveDifficultyChild = Build.A.Block.WithParent(secondPosBlock).WithDifficulty(3).TestObject;
        Block descendant = Build.A.Block.WithParent(positiveDifficultyChild).WithDifficulty(0).TestObject;
        Block otherTerminalBlock = Build.A.Block.WithParent(powBlock).WithDifficulty(3).TestObject;
        Block otherPosBlock = Build.A.Block.WithParent(otherTerminalBlock).WithDifficulty(0).TestObject;
        Block unknownPosBlock = Build.A.Block.WithParentHash(TestItem.KeccakA).WithNumber(5).WithDifficulty(0).TestObject;
        Block unknownPosChild = Build.A.Block.WithParent(unknownPosBlock).WithDifficulty(0).TestObject;

        (Block Block, UInt256? TotalDifficulty, bool IsLookedUp)[] steps =
        [
            (powBlock, 2, true),
            (terminalBlock, 4, true),
            (firstPosBlock, 4, false),
            (secondPosBlock, 4, false),
            (positiveDifficultyChild, 7, true),
            (descendant, 7, false),
            (otherPosBlock, 5, true),
            (unknownPosBlock, null, true),
            (unknownPosChild, 6, true),
        ];

        List<Hash256> lookedUp = [];
        IBlockInfoSkipList blockInfoSkipList = Substitute.For<IBlockInfoSkipList>();
        blockInfoSkipList.GetTotalDifficulty(Arg.Any<BlockHeader>()).Returns(call =>
        {
            Hash256 hash = call.Arg<BlockHeader>().Hash!;
            lookedUp.Add(hash);
            return steps.Single(step => step.Block.Hash == hash).TotalDifficulty;
        });
        IBranchProcessor branchProcessor = Substitute.For<IBranchProcessor>();
        using TotalDifficultyMetricUpdater updater = new(branchProcessor, blockInfoSkipList);

        UInt256 originalTotalDifficulty = BlockchainMetrics.TotalDifficulty;
        try
        {
            foreach ((Block block, UInt256? totalDifficulty, bool isLookedUp) in steps)
            {
                lookedUp.Clear();
                BlockchainMetrics.TotalDifficulty = 1000; // as another processor in the same process would

                branchProcessor.BlockProcessed += Raise.EventWith(new BlockProcessedEventArgs(block, []));

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(BlockchainMetrics.TotalDifficulty, Is.EqualTo(totalDifficulty ?? UInt256.Zero), block.ToString(Block.Format.Short));
                    Assert.That(lookedUp, Is.EqualTo(isLookedUp ? new[] { block.Hash! } : []), block.ToString(Block.Format.Short));
                }
            }
        }
        finally
        {
            BlockchainMetrics.TotalDifficulty = originalTotalDifficulty;
        }
    }
}
