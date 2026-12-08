// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.SkipList;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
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
}
