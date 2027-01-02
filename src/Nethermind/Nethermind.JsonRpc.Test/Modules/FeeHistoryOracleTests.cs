// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Int256;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Eth.FeeHistory;
using Nethermind.Evm;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.JsonRpc.Test.Modules.GasPriceOracleTests;

namespace Nethermind.JsonRpc.Test.Modules
{
    public class FeeHistoryOracleTests
    {
        [Test]
        public void GetFeeHistory_BlocksToCheckLess1_ReturnsFailingWrapper()
        {
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle();
            ResultWrapper<FeeHistoryResults> expected = ResultWrapper<FeeHistoryResults>.Fail("blockCount: Value 0 is less than 1", ErrorCodes.InvalidParams);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(0, BlockParameter.Latest, []);
            Assert.That(resultWrapper, Is.EqualTo(expected).UsingPropertiesComparer());
        }

        [Test]
        public async Task GetFeeHistory_NewestBlockByHash_ReturnsHistoryOfThatBlock([Values] bool canonical, [Values] bool requireCanonical)
        {
            await using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
            IBlockTree blockTree = container.Resolve<IBlockTree>();
            Block genesis = Build.A.Block.Genesis.TestObject;
            Block staleParent = Build.A.Block.WithParent(genesis).WithGasLimit(100).WithGasUsed(25).TestObject;
            Block staleBlock = Build.A.Block.WithParent(staleParent).WithGasLimit(100).WithGasUsed(20).TestObject;
            Block mainBlock = Build.A.Block.WithParent(genesis).WithGasLimit(100).WithGasUsed(50).TestObject;
            AddToMainChain(blockTree, genesis);
            AddToMainChain(blockTree, staleParent);
            AddToMainChain(blockTree, staleBlock);
            IFeeHistoryOracle feeHistoryOracle = container.Resolve<IFeeHistoryOracle>();
            // Cached while canonical, then left behind by a reorg to a shorter chain, so a hash lookup must not trust the cache.
            feeHistoryOracle.GetFeeHistory(1, new BlockParameter(staleBlock.Number), []).Dispose();
            AddToMainChain(blockTree, mainBlock);
            Block block = canonical ? mainBlock : staleBlock;

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, new BlockParameter(block.Hash!, requireCanonical), []);

            if (!canonical && requireCanonical)
            {
                ResultWrapper<FeeHistoryResults> expected = ResultWrapper<FeeHistoryResults>.Fail($"{block.Hash} block is not canonical", ErrorCodes.InvalidInput);
                Assert.That(resultWrapper, Is.EqualTo(expected).UsingPropertiesComparer());
            }
            else
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(resultWrapper.Data.OldestBlock, Is.EqualTo(block.Number));
                    Assert.That(resultWrapper.Data.GasUsedRatio, Is.EqualTo((double[])[block.GasUsed / (double)block.GasLimit]));
                }
            }
        }

        private static readonly BlockParameter[] UnknownNewestBlocks =
            [new(0UL), new(TestItem.KeccakA), new(TestItem.KeccakA, requireCanonical: true)];

        /// <remarks>The message is compared too: a known block that is not canonical fails with the same error code.</remarks>
        [Test]
        public void GetFeeHistory_NewestBlockIsNull_ReturnsFailingWrapper([ValueSource(nameof(UnknownNewestBlocks))] BlockParameter newestBlock)
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.FindBlock(Arg.Any<ulong>()).Returns((Block?)null);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);
            ResultWrapper<FeeHistoryResults> expected = ResultWrapper<FeeHistoryResults>.Fail("request beyond head block", ErrorCodes.ResourceNotFound);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, newestBlock, []);
            Assert.That(resultWrapper, Is.EqualTo(expected).UsingPropertiesComparer());
        }

        [Test]
        public async Task GetFeeHistory_BlocksReadByHashBeforeProcessing_ReadTheirReceiptsOnceCanonical()
        {
            using BasicTestBlockchain chain = await BasicTestBlockchain.Create();
            Block parent = BuildBlockWithSignedTestTransactions(chain.BlockTree.Head!);
            Block child = BuildBlockWithSignedTestTransactions(parent);
            PersistentReceiptStorage receiptStorage = TestPersistentReceiptStorage.Create();
            using FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: chain.BlockTree, receiptStorage: receiptStorage);
            // Stored before they are processed, as newPayload does, so they have no receipts yet.
            chain.BlockTree.SuggestBlock(parent, BlockTreeSuggestOptions.ForceDontSetAsMain);
            chain.BlockTree.SuggestBlock(child, BlockTreeSuggestOptions.ForceDontSetAsMain);
            feeHistoryOracle.GetFeeHistory(2, new BlockParameter(child.Hash!), [20, 40, 60, 80.5]).Dispose();

            receiptStorage.Insert(parent, BuildReceiptsWithGasUsed([10, 20, 30, 40], eip8116Receipts: false), ensureCanonical: false);
            receiptStorage.Insert(child, BuildReceiptsWithGasUsed([10, 20, 30, 40], eip8116Receipts: false), ensureCanonical: false);
            chain.BlockTree.TryUpdateMainChain(child.Header, true, preloadedBlocks: [parent, child]);
            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(2, new BlockParameter(child.Number), [20, 40, 60, 80.5]);

            // Rewards from the tx gas limits would be 4, 10, 13, 22.
            Assert.That(resultWrapper.Data.Reward, Is.EqualTo((UInt256[][])[[4, 10, 10, 22], [4, 10, 10, 22]]));
        }

        private static Block BuildBlockWithSignedTestTransactions(Block parent)
        {
            Transaction[] transactions = GetTestTransactions();
            // Read back from the block store, which does not decode an empty signature.
            foreach (Transaction transaction in transactions) transaction.Signature = new Signature(1, 1, 27);
            return Build.A.Block.WithParent(parent).WithBaseFeePerGas(3).WithGasUsed(100).WithTransactions(transactions).TestObject;
        }


        [TestCase(3UL, 5UL)]
        [TestCase(4UL, 10UL)]
        [TestCase(0UL, 1UL)]
        public void GetFeeHistory_IfPendingBlockDoesNotExistAndLastBlockNumberGreaterThanHeadNumber_ReturnsError(ulong pendingBlockNumber, ulong lastBlockNumber)
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.FindPendingBlock().Returns(Build.A.Block.WithNumber(pendingBlockNumber).TestObject);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);
            ResultWrapper<FeeHistoryResults> expected = ResultWrapper<FeeHistoryResults>.Fail("request beyond head block", ErrorCodes.ResourceNotFound);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, new BlockParameter(lastBlockNumber), []);

            Assert.That(resultWrapper, Is.EqualTo(expected).UsingPropertiesComparer());
        }

        [Test]
        public void GetFeeHistory_IfBlockBodyPrunedButHeaderExists_ReturnsPrunedHistoryUnavailable()
        {
            // On snap-synced nodes, pre-pivot blocks have headers but no bodies.
            // FindBlock returns null; FindHeader returns the header.
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.FindHeader(Arg.Any<BlockParameter>()).Returns(Build.A.BlockHeader.TestObject);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);
            ResultWrapper<FeeHistoryResults> expected = ResultWrapper<FeeHistoryResults>.Fail(ErrorMessages.PrunedHistoryUnavailable, ErrorCodes.PrunedHistoryUnavailable);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, new BlockParameter(0UL), []);
            Assert.That(resultWrapper, Is.EqualTo(expected).UsingPropertiesComparer());
        }

        [Test]
        public void GetFeeHistory_IfRewardPercentilesNotInAscendingOrder_ResultsInFailure()
        {
            ulong blockCount = 10;
            double[] rewardPercentiles = [0, 2, 3, 5, 1];
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.FindBlock(BlockParameter.Latest).Returns(Build.A.Block.TestObject);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(blockCount, BlockParameter.Latest, rewardPercentiles);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resultWrapper.Result.Error, Is.EqualTo("rewardPercentiles: Value at index 4: 1 is less than or equal to the value at previous index 3: 5."));
                Assert.That(resultWrapper.Result.ResultType, Is.EqualTo(ResultType.Failure));
            }
        }

        [Test]
        public void GetFeeHistory_IfTooManyRewardPercentiles_ResultsInFailure()
        {
            ulong blockCount = 10;
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.FindBlock(BlockParameter.Latest).Returns(Build.A.Block.TestObject);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);

            double[] percentiles = Enumerable.Range(1, 999).Select(p => p / 10d).ToArray();
            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(blockCount, BlockParameter.Latest, percentiles);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resultWrapper.Result.Error, Is.EqualTo("rewardPercentiles: 999 is over the query limit 100."));
                Assert.That(resultWrapper.Result.ResultType, Is.EqualTo(ResultType.Failure));
            }
        }

        [TestCase(new double[] { -1, 1, 2 }, TestName = "NegativePercentile")]
        [TestCase(new[] { 1, 2.2, 101, 102 }, TestName = "PercentileOver100")]
        public void GetFeeHistory_IfRewardPercentilesContainInvalidNumber_ResultsInFailure(double[] rewardPercentiles)
        {
            ulong blockCount = 10;
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.FindBlock(BlockParameter.Latest).Returns(Build.A.Block.TestObject);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(blockCount, BlockParameter.Latest, rewardPercentiles);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resultWrapper.Result.Error, Is.EqualTo("rewardPercentiles: Some values are below 0 or greater than 100."));
                Assert.That(resultWrapper.Result.ResultType, Is.EqualTo(ResultType.Failure));
            }
        }

        [TestCase(3UL, 3UL, 5, 6)] //Target gas used: 3/2 = 1.5 | Actual Gas used = 3 | Base Fee Delta = Max((((3-1.5)/1.5 * 5) / 8, 1) = 1 | Next Base Fee = 5 + 1 = 6
        [TestCase(3UL, 3UL, 11, 13)] //Target gas used: 3/2 = 1.5 | Actual Gas used = 3 | Base Fee Delta = Max((((3-1.5)/1.5) * 11) / 8, 1) = 2 | Next Base Fee = 11 + 2 = 13
        [TestCase(100UL, 95UL, 20, 22)] //Target gas used: 100/2 = 50 | Actual Gas used = 95 | Base Fee Delta = Max((((95-50)/50) * 20) / 8, 1) = 2 | Next Base Fee = 20 + 2 = 22
        [TestCase(100UL, 40UL, 20, 20)] //Target gas used: 100/2 = 50 | Actual Gas used = 40 | Base Fee Delta = (((50-40)/50) * 20) / 8 = 0 | Next Base Fee = 20 - 0 = 20
        [TestCase(100UL, 40UL, 50, 49)] //Target gas used: 100/2 = 50 | Actual Gas used = 40 | Base Fee Delta = (((50-40)/50) * 50) / 8 = 1 | Next Base Fee = 50 - 1 = 49
        public void GetFeeHistory_IfLondonEnabled_NextBaseFeePerGasCalculatedCorrectly(ulong gasLimit, ulong gasUsed, long baseFee, long expectedNextBaseFee)
        {
            ulong blockCount = 1;
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            BlockHeader blockHeader = Build.A.BlockHeader.WithBaseFee((UInt256)baseFee).WithGasLimit(gasLimit).WithGasUsed(gasUsed).TestObject;
            BlockParameter newestBlock = new(0UL);
            Block headBlock = Build.A.Block.Genesis.WithHeader(blockHeader).TestObject;
            blockTree.FindBlock(newestBlock).Returns(headBlock);
            ISpecProvider specProvider = GetSpecProviderWithEip1559EnabledAs(true);

            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree, specProvider: specProvider);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(blockCount, newestBlock, []);

            UInt256 resultNextBaseFee = resultWrapper.Data.BaseFeePerGas[1];
            UInt256 resultBaseFee = resultWrapper.Data.BaseFeePerGas[0];

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resultNextBaseFee, Is.EqualTo((UInt256)expectedNextBaseFee));
                Assert.That(resultBaseFee, Is.EqualTo((UInt256)baseFee));
            }

        }

        [Test]
        public async Task GetFeeHistory_DoesNotLoadTheParentOfTheOldestBlock()
        {
            await using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule())
                .AddDecorator<IBlockTree, BodyReadHookBlockTree>()
                .Build();
            BodyReadHookBlockTree blockTree = (BodyReadHookBlockTree)container.Resolve<IBlockTree>();
            Block genesis = Build.A.Block.Genesis.TestObject;
            Block parent = Build.A.Block.WithParent(genesis).TestObject;
            Block oldest = Build.A.Block.WithParent(parent).WithGasLimit(100).WithGasUsed(50).TestObject;
            // A head above the requested block, so the requested block is not the one held in memory.
            Block head = Build.A.Block.WithParent(oldest).TestObject;
            foreach (Block block in (Block[])[genesis, parent, oldest, head])
            {
                AddToMainChain(blockTree, block);
            }

            IFeeHistoryOracle feeHistoryOracle = container.Resolve<IFeeHistoryOracle>();
            int oldestReadsBefore = blockTree.StoreReads(oldest.Number);
            int parentReadsBefore = blockTree.StoreReads(parent.Number);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, new BlockParameter(oldest.Number), []);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resultWrapper.Data.OldestBlock, Is.EqualTo(oldest.Number));
                Assert.That(blockTree.StoreReads(oldest.Number), Is.GreaterThan(oldestReadsBefore), "the requested block is loaded");
                Assert.That(blockTree.StoreReads(parent.Number), Is.EqualTo(parentReadsBefore), "the parent of the oldest block is not loaded");
            }
        }

        [TestCase(3UL, 3UL, 1)]
        [TestCase(100UL, 95UL, 0.95)]
        [TestCase(12UL, 3UL, 0.25)]
        [TestCase(100UL, 40UL, 0.4)]
        [TestCase(3UL, 1UL, 0.3333333333333333)]
        public void GetFeeHistory_GasUsedRatioCalculatedCorrectly(ulong gasLimit, ulong gasUsed, double expectedGasUsedRatio)
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            BlockHeader blockHeader = Build.A.BlockHeader.WithGasLimit(gasLimit).WithGasUsed(gasUsed).TestObject;

            Block headBlock = Build.A.Block.Genesis.WithHeader(blockHeader).TestObject;
            BlockParameter newestBlock = new(0UL);
            blockTree.Head.Returns(headBlock);
            blockTree.FindBlock(newestBlock).Returns(headBlock);
            ISpecProvider specProvider = GetSpecProviderWithEip1559EnabledAs(true);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree, specProvider: specProvider);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, newestBlock, []);

            Assert.That(resultWrapper.Data.GasUsedRatio![0], Is.EqualTo(expectedGasUsedRatio));
        }

        [TestCase(3, 3)]
        [TestCase(5, 5)]
        public void GetFeeHistory_IfLondonNotEnabled_NextBaseFeeIsParentBaseFee(long baseFee, long expectedNextBaseFee)
        {
            ISpecProvider specProvider = GetSpecProviderWithEip1559EnabledAs(false);
            BlockHeader blockHeader = Build.A.BlockHeader.WithBaseFee((UInt256)baseFee).TestObject;
            Block headBlock = Build.A.Block.Genesis.WithHeader(blockHeader).TestObject;
            BlockParameter newestBlock = new(0UL);
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.FindBlock(newestBlock).Returns(headBlock);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree, specProvider: specProvider);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, newestBlock, []);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resultWrapper.Data.BaseFeePerGas![1], Is.EqualTo((UInt256)expectedNextBaseFee));
                Assert.That(resultWrapper.Data.BaseFeePerGas![0], Is.EqualTo((UInt256)baseFee));
            }
        }

        [Test]
        public void GetFeeHistory_IfRewardPercentilesIsEmpty_RewardsIsNull()
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.FindBlock(BlockParameter.Latest).Returns(Build.A.Block.TestObject);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, BlockParameter.Latest, []);

            Assert.That(resultWrapper.Data.Reward, Is.Null, "an empty rewardPercentiles array means no reward computation was requested");
        }

        [TestCase(5, new ulong[] { 0, 0, 0, 0, 0 })]
        [TestCase(7, new ulong[] { 0, 0, 0, 0, 0, 0, 0 })]
        public void GetFeeHistory_NoTxsInBlock_ReturnsArrayOfZerosAsBigAsRewardPercentiles(int sizeOfRewardPercentiles, ulong[] expectedRewards)
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            Block noTxBlock = Build.A.Block.TestObject;
            BlockParameter newestBlock = new(0UL);
            blockTree.FindBlock(newestBlock).Returns(noTxBlock);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);
            double[] rewardPercentiles = Enumerable.Range(1, sizeOfRewardPercentiles).Select(static x => (double)x).ToArray();

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, newestBlock, rewardPercentiles);

            UInt256[] expectedRewardsUInt256 = expectedRewards.Select(static x => (UInt256)x).ToArray();
            Assert.That(resultWrapper.Data.Reward![0], Is.EqualTo(expectedRewardsUInt256));
        }


        [TestCase(5UL, 10UL, 6UL)]
        [TestCase(5UL, 3UL, 0UL)]
        public void GetFeeHistory_GivenValidInputs_FirstBlockNumberCalculatedCorrectly(ulong blockCount, ulong newestBlockNumber, ulong expectedOldestBlockNumber)
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            const BlockTreeLookupOptions options = BlockTreeLookupOptions.ExcludeTxHashes |
                                                   BlockTreeLookupOptions.TotalDifficultyNotNeeded |
                                                   BlockTreeLookupOptions.DoNotCreateLevelIfMissing;

            Block? parent = null;
            Block? latestBlock = null;
            ulong latestBlockNumber = 0;
            // build a full chain
            while (latestBlockNumber <= newestBlockNumber)
            {
                latestBlock = parent is not null ? Build.A.Block.WithNumber(latestBlockNumber).WithParent(parent).TestObject : Build.A.Block.Genesis.TestObject;
                blockTree.FindBlock(latestBlock.Hash!, options, latestBlock.Number).Returns(latestBlock);
                blockTree.FindParent(latestBlock, BlockTreeLookupOptions.RequireCanonical).Returns(parent);
                parent = latestBlock;
                latestBlockNumber++;
            }

            latestBlockNumber--;

            BlockParameter newestBlockParameter = new(latestBlockNumber);
            blockTree.Head.Returns(latestBlock!);
            blockTree.FindBlock(new BlockParameter(latestBlockNumber)).Returns(latestBlock);

            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(blockCount, newestBlockParameter, []);

            Assert.That(resultWrapper.Data.OldestBlock, Is.EqualTo(expectedOldestBlockNumber));
        }

        [Test]
        public void GetFeeHistory_IfAncestorBodyUnavailable_TruncatesAtOldestAvailableBlock([Values] bool withRewards)
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            const BlockTreeLookupOptions options = BlockTreeLookupOptions.ExcludeTxHashes |
                                                   BlockTreeLookupOptions.TotalDifficultyNotNeeded |
                                                   BlockTreeLookupOptions.DoNotCreateLevelIfMissing;

            // Block 2's body is unavailable (e.g. expired history), so only blocks 3..5 can be reported.
            Block block2 = Build.A.Block.WithNumber(2UL).WithParentHash(TestItem.KeccakH).WithGasLimit(100).WithGasUsed(2).TestObject;
            Block block3 = Build.A.Block.WithParent(block2).WithGasLimit(100).WithGasUsed(30).WithBaseFeePerGas(3).TestObject;
            Block block4 = Build.A.Block.WithParent(block3).WithGasLimit(100).WithGasUsed(40).WithBaseFeePerGas(4).TestObject;
            Block block5 = Build.A.Block.WithParent(block4).WithGasLimit(100).WithGasUsed(50).WithBaseFeePerGas(5).TestObject;
            foreach (Block block in (Block[])[block3, block4, block5])
            {
                blockTree.FindBlock(block.Hash!, options, block.Number).Returns(block);
            }
            blockTree.Head.Returns(block5);
            blockTree.FindBlock(new BlockParameter(5UL)).Returns(block5);

            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(10UL, new BlockParameter(5UL), withRewards ? [50] : []);

            FeeHistoryResults result = resultWrapper.Data;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.OldestBlock, Is.EqualTo(3UL));
                Assert.That(result.GasUsedRatio, Is.EqualTo((double[])[0.3, 0.4, 0.5]));
                Assert.That(result.BlobGasUsedRatio.Count, Is.EqualTo(3));
                Assert.That(result.BaseFeePerGas.Take(3), Is.EqualTo((UInt256[])[3, 4, 5]));
                Assert.That(result.BaseFeePerGas.Count, Is.EqualTo(4));
                Assert.That(result.BaseFeePerBlobGas.Count, Is.EqualTo(4));
                Assert.That(result.Reward?.Count, Is.EqualTo(withRewards ? 3 : null));
                if (result.Reward is not null) Assert.That(result.Reward, Has.None.Null);
            }
        }

        [Test]
        public void GetFeeHistory_IfCachedAncestorBodyGoesMissingBeforeRewards_TruncatesAtOldestAvailableBlock()
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            Block block3 = Build.A.Block.WithNumber(3UL).WithParentHash(TestItem.KeccakH).WithBaseFeePerGas(3).WithTransactions(GetTestTransactions()).TestObject;
            Block block4 = Build.A.Block.WithParent(block3).WithBaseFeePerGas(4).WithTransactions(GetTestTransactions()).TestObject;
            Block block5 = Build.A.Block.WithParent(block4).WithBaseFeePerGas(5).WithTransactions(GetTestTransactions()).TestObject;
            foreach (Block block in (Block[])[block3, block4, block5])
            {
                blockTree.FindBlock(block.Hash!, Arg.Any<BlockTreeLookupOptions>(), block.Number).Returns(block);
            }
            blockTree.Head.Returns(block5);
            blockTree.FindBlock(new BlockParameter(5UL)).Returns(block5);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);

            feeHistoryOracle.GetFeeHistory(3UL, new BlockParameter(5UL), []).Dispose();
            blockTree.FindBlock(block3.Hash!, Arg.Any<BlockTreeLookupOptions>(), block3.Number).Returns((Block?)null);
            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(3UL, new BlockParameter(5UL), [50]);

            FeeHistoryResults result = resultWrapper.Data;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.OldestBlock, Is.EqualTo(4UL));
                Assert.That(result.GasUsedRatio.Count, Is.EqualTo(2));
                Assert.That(result.BaseFeePerGas.Take(2), Is.EqualTo((UInt256[])[4, 5]));
                Assert.That(result.Reward, Has.Count.EqualTo(2).And.None.Null);
            }
        }

        [Test]
        public async Task GetFeeHistory_UsesHeadersUntilRewardsAreRequested()
        {
            await using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule())
                .AddDecorator<IBlockTree, BodyReadHookBlockTree>()
                .Build();
            BodyReadHookBlockTree tree = (BodyReadHookBlockTree)container.Resolve<IBlockTree>();
            Block genesis = Build.A.Block.Genesis.TestObject;
            Block empty = Build.A.Block.WithParent(genesis).WithGasLimit(100).WithGasUsed(0).TestObject;
            Block block = BuildBlockWithSignedTestTransactions(empty);
            foreach (Block item in (Block[])[genesis, empty, block, Build.A.Block.WithParent(block).TestObject])
                AddToMainChain(tree, item);

            using FeeHistoryOracle oracle = new(tree, NullReceiptStorage.Instance, new TestSpecProvider(Cancun.Instance), new JsonRpcConfig());
            BlockParameter newest = new(block.Number);
            int initialReads = tree.TotalBodyReads;
            using ResultWrapper<FeeHistoryResults> history = oracle.GetFeeHistory(3, newest, []);
            Assert.That(tree.TotalBodyReads, Is.EqualTo(initialReads));
            using ResultWrapper<FeeHistoryResults> upgraded = oracle.GetFeeHistory(3, newest, [25, 50, 75]);
            Assert.That(tree.TotalBodyReads, Is.EqualTo(initialReads + 1), "only the non-empty block needs a body");
            using FeeHistoryOracle other = new(tree, NullReceiptStorage.Instance, new TestSpecProvider(Cancun.Instance), new JsonRpcConfig());
            using ResultWrapper<FeeHistoryResults> expected = other.GetFeeHistory(3, newest, [25, 50, 75]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(history.Data.OldestBlock, Is.Zero);
                Assert.That(history.Data.Reward, Is.Null);
                Assert.That(history.Data.BaseFeePerGas, Is.EqualTo(expected.Data.BaseFeePerGas));
                Assert.That(history.Data.BaseFeePerBlobGas, Is.EqualTo(expected.Data.BaseFeePerBlobGas));
                Assert.That(history.Data.GasUsedRatio, Is.EqualTo(expected.Data.GasUsedRatio));
                Assert.That(history.Data.BlobGasUsedRatio, Is.EqualTo(expected.Data.BlobGasUsedRatio));
                Assert.That(upgraded.Data.Reward, Is.EqualTo(expected.Data.Reward));
            }
        }

        [Test]
        public async Task GetFeeHistory_StoredHeadersRespectMissingBodies([Values] bool newestBodyMissing)
        {
            await using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
            IBlockTree tree = container.Resolve<IBlockTree>();
            Block[] chain = new Block[5];
            for (int i = 0; i < chain.Length; i++)
            {
                chain[i] = i == 0 ? Build.A.Block.Genesis.TestObject : Build.A.Block.WithParent(chain[i - 1]).TestObject;
                AddToMainChain(tree, chain[i]);
            }

            Block missing = chain[newestBodyMissing ? 3 : 2];
            container.Resolve<IBlockStore>().Delete(missing.Number, missing.Hash!);
            using FeeHistoryOracle oracle = GetSubstitutedFeeHistoryOracle(blockTree: tree);
            using ResultWrapper<FeeHistoryResults> result = oracle.GetFeeHistory(4, new BlockParameter(3UL), []);
            if (newestBodyMissing)
            {
                Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.PrunedHistoryUnavailable));
            }
            else
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(result.Data.OldestBlock, Is.EqualTo(3));
                    Assert.That(result.Data.GasUsedRatio, Has.Count.EqualTo(1));
                    Assert.That(result.Data.BaseFeePerGas, Has.Count.EqualTo(2));
                }
            }
        }

        [TestCase(1023UL, 0)]
        [TestCase(2UL, 1021)]
        public void GetFeeHistory_OnlyBatchesAncestorsBelowCacheWindow(ulong cacheDistance, int expectedBatchedHeaders)
        {
            BodyReadHookBlockTree tree = new(Build.A.BlockTree().OfChainLength(1024).TestObject);
            using FeeHistoryOracle oracle = new(tree, NullReceiptStorage.Instance, new TestSpecProvider(Cancun.Instance), new JsonRpcConfig(), cacheDistance);
            oracle.GetFeeHistory(1022, new BlockParameter(1021UL), []).Dispose();
            int batchedBefore = tree.BatchedHeaderCount;
            int byHashBefore = tree.HeaderReadsByHash;

            // Block 1022 is missing from the fee cache while its parent is cached.
            using ResultWrapper<FeeHistoryResults> result = oracle.GetFeeHistory(1024, BlockParameter.Latest, []);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.BatchedHeaderCount - batchedBefore, Is.EqualTo(expectedBatchedHeaders));
                Assert.That(tree.HeaderReadsByHash - byHashBefore, Is.EqualTo(1), "only block 1022 needs an individual header lookup");
                Assert.That(result.Data.OldestBlock, Is.Zero);
                Assert.That(result.Data.GasUsedRatio, Has.Count.EqualTo(1024));
            }
        }

        [Test]
        public async Task GetFeeHistory_ReorgAfterNewestLookup_FollowsOriginalParents()
        {
            await using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
            BodyReadHookBlockTree tree = new(container.Resolve<IBlockTree>());
            Block genesis = Build.A.Block.Genesis.TestObject;
            AddToMainChain(tree, genesis);
            Block parent = genesis;
            for (ulong i = 1; i <= 4; i++)
            {
                parent = Build.A.Block.WithParent(parent).WithGasLimit(100).WithGasUsed(i).TestObject;
                AddToMainChain(tree, parent);
            }

            using FeeHistoryOracle oracle = GetSubstitutedFeeHistoryOracle(blockTree: tree, maxDistFromHead: 0);
            tree.BeforeStoreRead = number =>
            {
                Assert.That(number, Is.EqualTo(3));
                tree.BeforeStoreRead = null;
                Block forkParent = genesis;
                for (int i = 1; i <= 4; i++)
                {
                    forkParent = Build.A.Block.WithParent(forkParent).WithGasLimit(100).WithGasUsed(50).TestObject;
                    AddToMainChain(tree, forkParent);
                }
            };

            using ResultWrapper<FeeHistoryResults> result = oracle.GetFeeHistory(3, new BlockParameter(3UL), []);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.BeforeStoreRead, Is.Null);
                Assert.That(tree.BatchedHeaderCount, Is.EqualTo(2));
                Assert.That(result.Data.GasUsedRatio, Is.EqualTo((double[])[0.01, 0.02, 0.03]));
            }
        }

        private static void AddToMainChain(IBlockTree blockTree, Block block)
        {
            blockTree.SuggestBlock(block);
            blockTree.TryUpdateMainChain(block.Header, wereProcessed: true, forceUpdateHeadBlock: true, block);
        }

        [TestCase(-1, 6)]
        [TestCase(0, 6)]
        [TestCase(2, 2)]
        [TestCase(1024, 6)]
        public async Task GetFeeHistory_BlockCountAboveConfiguredMax_IsLowered(int maxBlockCount, int expectedBlockCount)
        {
            using FeeHistoryTestBlockchain chain = await FeeHistoryTestBlockchain.Create(blockCount: 5);
            using FeeHistoryOracle feeHistoryOracle = chain.CreateOracle(new JsonRpcConfig { FeeHistoryMaxBlockCount = maxBlockCount });

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(10UL, new BlockParameter(5UL), []);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resultWrapper.Data.OldestBlock, Is.EqualTo((ulong)(6 - expectedBlockCount)));
                Assert.That(resultWrapper.Data.GasUsedRatio.Count, Is.EqualTo(expectedBlockCount));
            }
        }

        [TestCase(2UL, 5UL, TestName = "Newest block cached, its parent is not")]
        [TestCase(1UL, 2UL, TestName = "One uncached block")]
        [CancelAfter(30_000)]
        public async Task GetFeeHistory_UncachedRequestsAtLimit_RejectsMoreUncachedButServesCached(ulong blockCount, ulong newestBlock, CancellationToken cancellationToken)
        {
            using FeeHistoryTestBlockchain chain = await FeeHistoryTestBlockchain.Create(blockCount: 5);
            // Only the head is cached, so every other block is read from the database.
            using FeeHistoryOracle feeHistoryOracle = chain.CreateOracle(new JsonRpcConfig { FeeHistoryMaxConcurrentRequests = 1 }, maxDistanceFromHead: 0);
            BlockParameter head = new(chain.BlockTree.Head!.Number);
            feeHistoryOracle.GetFeeHistory(1, head, []).Dispose();

            ulong oldestBlock = newestBlock - blockCount + 1;
            // Building the chain reads blocks too.
            int readsBefore = chain.LookupHooks.StoreReads(oldestBlock);
            await using PausedRequest uncached = chain.PauseUncachedRequest(feeHistoryOracle, blockCount, newestBlock, cancellationToken);

            Assert.That(() => feeHistoryOracle.GetFeeHistory(blockCount, new BlockParameter(newestBlock), []), Throws.TypeOf<LimitExceededException>());
            Assert.That(chain.LookupHooks.StoreReads(oldestBlock), Is.EqualTo(readsBefore + 1), "the rejected request must not read the block");
            using (ResultWrapper<FeeHistoryResults> cached = feeHistoryOracle.GetFeeHistory(1, head, []))
            {
                Assert.That(cached.Data.OldestBlock, Is.EqualTo(head.BlockNumber));
            }

            using ResultWrapper<FeeHistoryResults> uncachedResult = await uncached.Release();
            using ResultWrapper<FeeHistoryResults> afterSlotReleased = feeHistoryOracle.GetFeeHistory(blockCount, new BlockParameter(newestBlock), []);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(uncachedResult.Data.OldestBlock, Is.EqualTo(oldestBlock));
                Assert.That(afterSlotReleased.Data.OldestBlock, Is.EqualTo(oldestBlock));
                Assert.That(chain.LookupHooks.StoreReads(oldestBlock), Is.EqualTo(readsBefore + 2), "the block is not cached, so the last request read it with the released slot");
            }
        }

        [Test]
        [CancelAfter(30_000)]
        public async Task GetFeeHistory_UncachedRequestsAtLimit_ServesRewardsOfCachedBlocks(CancellationToken cancellationToken)
        {
            using FeeHistoryTestBlockchain chain = await FeeHistoryTestBlockchain.Create(blockCount: 5);
            // The head and its parent are cached, so the block before them is read from the database.
            using FeeHistoryOracle feeHistoryOracle = chain.CreateOracle(new JsonRpcConfig { FeeHistoryMaxConcurrentRequests = 1 }, maxDistanceFromHead: 1);
            BlockParameter head = new(chain.BlockTree.Head!.Number);
            ulong uncachedBlock = head.BlockNumber!.Value - 2;
            // Caches the two newest blocks without their rewards, as processing a new head does.
            feeHistoryOracle.GetFeeHistory(2, head, []).Dispose();

            await using PausedRequest uncached = chain.PauseUncachedRequest(feeHistoryOracle, 1, uncachedBlock, cancellationToken);

            using (ResultWrapper<FeeHistoryResults> withRewards = feeHistoryOracle.GetFeeHistory(2, head, [50]))
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(withRewards.Data.OldestBlock, Is.EqualTo(uncachedBlock + 1));
                    Assert.That(withRewards.Data.Reward!.Count, Is.EqualTo(2));
                    Assert.That(withRewards.Data.Reward, Has.All.Count.EqualTo(1));
                }
            }

            using ResultWrapper<FeeHistoryResults> uncachedResult = await uncached.Release();
            Assert.That(uncachedResult.Data.OldestBlock, Is.EqualTo(uncachedBlock));
        }

        [Test]
        [CancelAfter(30_000)]
        public async Task GetFeeHistory_ConcurrentRewardRequests_ReadCachedBlockOnce(CancellationToken cancellationToken)
        {
            using FeeHistoryTestBlockchain chain = await FeeHistoryTestBlockchain.Create(blockCount: 5);
            using FeeHistoryOracle feeHistoryOracle = chain.CreateOracle(new JsonRpcConfig());
            ulong headNumber = chain.BlockTree.Head!.Number;
            BlockParameter head = new(headNumber);
            // Caches the head without its rewards, as processing a new head does.
            feeHistoryOracle.GetFeeHistory(1, head, []).Dispose();
            int readsBefore = chain.LookupHooks.StoreReads(headNumber);

            using BodyReadPause pause = chain.LookupHooks.PauseFirstStoreRead(headNumber, cancellationToken);
            Task<ResultWrapper<FeeHistoryResults>> first = Task.Run(() => feeHistoryOracle.GetFeeHistory(1, head, [50]), cancellationToken);
            pause.WaitUntilReading();

            ResultWrapper<FeeHistoryResults>? secondResult = null;
            Exception? secondError = null;
            Thread second = new(() =>
            {
                try
                {
                    secondResult = feeHistoryOracle.GetFeeHistory(1, head, [50]);
                }
                catch (Exception e)
                {
                    secondError = e;
                }
            });
            second.Start();
            // The second request either waits for the first one's read or reads the body itself.
            while (second.IsAlive
                   && (second.ThreadState & ThreadState.WaitSleepJoin) == 0
                   && chain.LookupHooks.StoreReads(headNumber) == readsBefore + 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Thread.Yield();
            }

            pause.Release();
            using ResultWrapper<FeeHistoryResults> firstResult = await first;
            second.Join();
            Assert.That(secondError, Is.Null, "the second request is served");
            using ResultWrapper<FeeHistoryResults> secondResultWrapper = secondResult!;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.LookupHooks.StoreReads(headNumber), Is.EqualTo(readsBefore + 1), "the rewards of a cached block are read once");
                Assert.That(secondResultWrapper.Data.Reward![0], Is.EqualTo(firstResult.Data.Reward![0]));
            }
        }

        [Test]
        [CancelAfter(30_000)]
        public async Task GetFeeHistory_UncachedRequestsAtLimit_ReportsBlockBeyondHead([Values] bool byHash, CancellationToken cancellationToken)
        {
            using FeeHistoryTestBlockchain chain = await FeeHistoryTestBlockchain.Create(blockCount: 5);
            using FeeHistoryOracle feeHistoryOracle = chain.CreateOracle(new JsonRpcConfig { FeeHistoryMaxConcurrentRequests = 1 }, maxDistanceFromHead: 0);
            await using PausedRequest uncached = chain.PauseUncachedRequest(feeHistoryOracle, 1, 2, cancellationToken);

            using ResultWrapper<FeeHistoryResults> beyondHead = feeHistoryOracle.GetFeeHistory(1, byHash ? new BlockParameter(TestItem.KeccakA) : new BlockParameter(10UL), []);
            Assert.That(beyondHead.ErrorCode, Is.EqualTo(ErrorCodes.ResourceNotFound));
        }

        [Test]
        [CancelAfter(30_000)]
        public async Task GetFeeHistory_UncachedRequestsAtLimit_NewestHeaderNotFound_ReadsNoBody(CancellationToken cancellationToken)
        {
            using FeeHistoryTestBlockchain chain = await FeeHistoryTestBlockchain.Create(blockCount: 5);
            using FeeHistoryOracle feeHistoryOracle = chain.CreateOracle(new JsonRpcConfig { FeeHistoryMaxConcurrentRequests = 1 }, maxDistanceFromHead: 0);
            await using PausedRequest uncached = chain.PauseUncachedRequest(feeHistoryOracle, 1, 2, cancellationToken);
            int readsBefore = chain.LookupHooks.StoreReads(3);
            // The header lookup misses, as just before the block is added, while a body lookup would find the block.
            chain.LookupHooks.MissingHeaderOnce = 3;

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, new BlockParameter(3UL), [50]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resultWrapper.ErrorCode, Is.EqualTo(ErrorCodes.ResourceNotFound));
                Assert.That(chain.LookupHooks.StoreReads(3), Is.EqualTo(readsBefore), "a block whose header is not found is not read");
            }
        }

        [Test]
        [CancelAfter(30_000)]
        public async Task GetFeeHistory_UncachedRequestsAtLimit_ServesHeadNotCachedYet(CancellationToken cancellationToken)
        {
            using FeeHistoryTestBlockchain chain = await FeeHistoryTestBlockchain.Create(blockCount: 5);
            // Created after the chain is built, so the head is not cached, as right before its asynchronous fill.
            using FeeHistoryOracle feeHistoryOracle = chain.CreateOracle(new JsonRpcConfig { FeeHistoryMaxConcurrentRequests = 1 }, maxDistanceFromHead: 0);
            await using PausedRequest uncached = chain.PauseUncachedRequest(feeHistoryOracle, 1, 2, cancellationToken);

            using ResultWrapper<FeeHistoryResults> latest = feeHistoryOracle.GetFeeHistory(1, BlockParameter.Latest, [50]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(latest.Data.OldestBlock, Is.EqualTo(chain.BlockTree.Head!.Number));
                Assert.That(latest.Data.Reward![0], Has.Count.EqualTo(1));
            }
        }

        [TestCase(0)]
        [TestCase(-1)]
        [CancelAfter(30_000)]
        public async Task GetFeeHistory_ConcurrentRequestsLimitNotPositive_ServesConcurrentUncachedRequests(int limit, CancellationToken cancellationToken)
        {
            using FeeHistoryTestBlockchain chain = await FeeHistoryTestBlockchain.Create(blockCount: 5);
            using FeeHistoryOracle feeHistoryOracle = chain.CreateOracle(new JsonRpcConfig { FeeHistoryMaxConcurrentRequests = limit }, maxDistanceFromHead: 0);
            await using PausedRequest first = chain.PauseUncachedRequest(feeHistoryOracle, 1, 2, cancellationToken);

            using (ResultWrapper<FeeHistoryResults> second = feeHistoryOracle.GetFeeHistory(2, new BlockParameter(4UL), []))
            {
                Assert.That(second.Data.OldestBlock, Is.EqualTo(3UL));
            }

            using ResultWrapper<FeeHistoryResults> firstResult = await first.Release();
            Assert.That(firstResult.Data.OldestBlock, Is.EqualTo(2UL));
        }

        [Test]
        public async Task GetFeeHistory_LookupFails_ReleasesUncachedRequestSlot()
        {
            using FeeHistoryTestBlockchain chain = await FeeHistoryTestBlockchain.Create(blockCount: 5);
            using FeeHistoryOracle feeHistoryOracle = chain.CreateOracle(new JsonRpcConfig { FeeHistoryMaxConcurrentRequests = 1 }, maxDistanceFromHead: 0);
            chain.LookupHooks.BeforeStoreRead = blockNumber =>
            {
                if (blockNumber == 3) throw new InvalidOperationException("Database read failed");
            };

            Assert.That(() => feeHistoryOracle.GetFeeHistory(1, new BlockParameter(3UL), []), Throws.InvalidOperationException);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, new BlockParameter(2UL), []);
            Assert.That(resultWrapper.Data.OldestBlock, Is.EqualTo(2UL));
        }

        [TestCase(2UL, 2UL)]
        [TestCase(7UL, 7UL)]
        [TestCase(32UL, 32UL)]
        public void GetFeeHistory_IfLastBlockIsPendingBlock_LastBlockNumberSetToPendingBlockNumber(ulong blockNumber, ulong lastBlockNumberExpected)
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            Block pendingBlock = Build.A.Block.WithNumber(blockNumber).TestObject;
            blockTree.FindBlock(BlockParameter.Pending).Returns(pendingBlock);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);

            using ResultWrapper<FeeHistoryResults> resultWrapper =
                feeHistoryOracle.GetFeeHistory(1, BlockParameter.Pending, []);

            Assert.That(resultWrapper.Data.OldestBlock, Is.EqualTo(lastBlockNumberExpected));
        }

        [TestCase(2UL, 2UL)]
        [TestCase(7UL, 7UL)]
        [TestCase(32UL, 32UL)]
        public void GetFeeHistory_IfLastBlockIsLatestBlock_LastBlockNumberSetToHeadBlockNumber(ulong blockNumber, ulong lastBlockNumberExpected)
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            Block headBlock = Build.A.Block.WithNumber(blockNumber).TestObject;
            blockTree.FindBlock(BlockParameter.Latest).Returns(headBlock);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);

            using ResultWrapper<FeeHistoryResults> resultWrapper =
                feeHistoryOracle.GetFeeHistory(1, BlockParameter.Latest, []);

            Assert.That(resultWrapper.Data.OldestBlock, Is.EqualTo(lastBlockNumberExpected));
        }

        [Test]
        public void GetFeeHistory_IfLastBlockIsEarliestBlock_LastBlockNumberSetToGenesisBlockNumber()
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.FindBlock(BlockParameter.Earliest).Returns(Build.A.Block.Genesis.TestObject);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree);

            using ResultWrapper<FeeHistoryResults> resultWrapper =
                feeHistoryOracle.GetFeeHistory(1, BlockParameter.Earliest, []);

            Assert.That(resultWrapper.Data.OldestBlock, Is.EqualTo(0));
        }

        [TestCase(new double[] { 20, 40, 60, 80.5 }, new ulong[] { 4, 10, 10, 22 })]
        [TestCase(new double[] { 10, 20, 30, 40 }, new ulong[] { 4, 4, 10, 10 })]
        public void GetFeeHistory_GivenValidInputs_CalculatesPercentilesCorrectly(double[] rewardPercentiles, ulong[] expected)
        {
            Transaction[] transactions = GetTestTransactions();
            Block headBlock = Build.A.Block.Genesis.WithBaseFeePerGas(3).WithGasUsed(100).WithTransactions(transactions).TestObject;
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            BlockParameter newestBlockParameter = new(0UL);
            blockTree.FindBlock(newestBlockParameter).Returns(headBlock);
            IReceiptStorage? receiptStorage = GetTestReceiptStorageForBlockWithGasUsed(headBlock, [10, 20, 30, 40]);
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree, receiptStorage: receiptStorage);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, newestBlockParameter, rewardPercentiles);

            UInt256[] expectedUInt256 = expected.Select(static x => (UInt256)x).ToArray();
            Assert.That(resultWrapper.Data.Reward!.Count, Is.EqualTo(1));
            Assert.That(resultWrapper.Data.Reward![0], Is.EqualTo(expectedUInt256));
        }

        [Test]
        public void GetFeeHistory_WithoutRewardPercentiles_DoesNotReadReceipts()
        {
            Block headBlock = Build.A.Block.Genesis.WithBaseFeePerGas(3).WithGasUsed(100).WithTransactions(GetTestTransactions()).TestObject;
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            BlockParameter newestBlockParameter = new(0UL);
            blockTree.FindBlock(newestBlockParameter).Returns(headBlock);
            blockTree.FindBlock(headBlock.Hash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(headBlock);
            PersistentReceiptStorage receiptStorage = TestPersistentReceiptStorage.Create();
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree, receiptStorage: receiptStorage);

            feeHistoryOracle.GetFeeHistory(1, newestBlockParameter, []).Dispose();
            // Rewards built by the call above would have fallen back to the gas limits: 4, 10, 13, 22.
            receiptStorage.Insert(headBlock, BuildReceiptsWithGasUsed([10, 20, 30, 40], eip8116Receipts: false), ensureCanonical: false);
            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, newestBlockParameter, [20, 40, 60, 80.5]);

            Assert.That(resultWrapper.Data.Reward![0], Is.EqualTo((UInt256[])[4, 10, 10, 22]), "the cached block reads its receipts once percentiles are requested");
        }

        [Test]
        public async Task GetFeeHistory_RewardPercentilesWeighEachReceiptByItsOwnGas([Values] bool eip8116Enabled, [Values] ReceiptSource receiptSource)
        {
            using BasicTestBlockchain chain = await BasicTestBlockchain.Create();
            Transaction[] transactions = GetTestTransactions();
            // The storage caches inserted receipts only when every sender is known.
            foreach (Transaction transaction in transactions) transaction.SenderAddress = TestItem.AddressA;
            Block headBlock = Build.A.Block.WithParent(chain.BlockTree.Head!).WithBaseFeePerGas(3).WithGasUsed(100).WithTransactions(transactions).WithReceiptsRoot(TestItem.KeccakA).TestObject;
            // Skip processing: the chain's processor would reject this hand-built block and drop it from the tree.
            chain.BlockTree.SuggestBlock(headBlock, BlockTreeSuggestOptions.None);
            chain.BlockTree.TryUpdateMainChain(headBlock.Header, true, preloadedBlocks: headBlock);
            BlockParameter newestBlockParameter = new(headBlock.Number);
            PersistentReceiptStorage receiptStorage = (PersistentReceiptStorage)chain.ReceiptStorage;
            receiptStorage.Insert(headBlock, BuildReceiptsWithGasUsed([10, 20, 30, 40], eip8116Enabled), ensureCanonical: false);
            // Read the receipts back from the database rather than the insert-populated cache.
            if (receiptSource != ReceiptSource.Cache) receiptStorage.ClearCache();
            // Receipts below the migration pointer are read without the iterator.
            if (receiptSource == ReceiptSource.DatabaseWithoutIterator) receiptStorage.MigratedBlockNumber = ulong.MaxValue;
            TestSpecProvider specProvider = new(new OverridableReleaseSpec(Bogota.Instance) { IsEip8116Enabled = eip8116Enabled });
            using FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: chain.BlockTree, receiptStorage: receiptStorage, specProvider: specProvider);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, newestBlockParameter, [20, 40, 60, 80.5]);

            Assert.That(resultWrapper.Data.Reward![0], Is.EqualTo(new UInt256[] { 4, 10, 10, 22 }));
        }

        // Rewards are weighted by receipt gas, or by tx GasLimit when receipts are unavailable; the
        // percentile threshold must use that same total rather than the header GasUsed, which is
        // pre-refund under EIP-7778 and never matched the GasLimit weights.
        [TestCase(2_000_000ul, new ulong[] { 100_000, 100_000 }, 50.0, 1ul, TestName = "Post-refund receipt gas, not the pre-refund header total")]
        [TestCase(50_000ul, null, 60.0, 10ul, TestName = "Tx gas limits when receipts are pruned, not the header total")]
        public void GetFeeHistory_RewardPercentilesUseTheWeightTotal_NotHeaderGasUsed(
            ulong headerGasUsed, ulong[]? receiptGasUsed, double percentile, ulong expectedReward)
        {
            const ulong gasLimitPerTx = 100_000;
            Transaction[] transactions =
            [
                Build.A.Transaction.WithHash(TestItem.KeccakA).WithMaxFeePerGas(20).WithMaxPriorityFeePerGas(1)
                    .WithType(TxType.EIP1559).WithGasLimit(gasLimitPerTx).TestObject,
                Build.A.Transaction.WithHash(TestItem.KeccakB).WithMaxFeePerGas(20).WithMaxPriorityFeePerGas(10)
                    .WithType(TxType.EIP1559).WithGasLimit(gasLimitPerTx).TestObject,
            ];
            Block headBlock = Build.A.Block.Genesis.WithBaseFeePerGas(3)
                .WithGasUsed(headerGasUsed)
                .WithTransactions(transactions).TestObject;
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            BlockParameter newestBlockParameter = new(0UL);
            blockTree.FindBlock(newestBlockParameter).Returns(headBlock);

            // A null case means no receipts, which is how the pruned-receipts fallback onto tx gas limits is reached.
            IReceiptStorage receiptStorage = receiptGasUsed is null ? TestPersistentReceiptStorage.Create() : GetTestReceiptStorageForBlockWithGasUsed(headBlock, receiptGasUsed);

            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree, receiptStorage: receiptStorage);

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(1, newestBlockParameter, [percentile]);

            Assert.That(resultWrapper.Data.Reward!.Count, Is.EqualTo(1));
            Assert.That(resultWrapper.Data.Reward![0], Is.EqualTo(new UInt256[] { expectedReward }));
        }

        private static IEnumerable<TestCaseData> GetFeeHistory_GivenValidInputs_CalculatesPercentilesCorrectlyOnMultipleCalls_TestCases()
        {
            yield return new TestCaseData(
                    new double[][] { [20, 40, 60, 80.5], [10, 20, 30, 40] },
                    new ulong[][] { [4, 10, 10, 22], [4, 4, 10, 10] },
                    3,
                    15)
                .SetName("High then low percentiles");
            yield return new TestCaseData(
                    new double[][] { [10, 20, 30, 40], [20, 40, 60, 80.5] },
                    new ulong[][] { [4, 4, 10, 10], [4, 10, 10, 22] },
                    3,
                    15)
                .SetName("Low then high percentiles");
        }

        [TestCaseSource(nameof(GetFeeHistory_GivenValidInputs_CalculatesPercentilesCorrectlyOnMultipleCalls_TestCases))]
        public void GetFeeHistory_GivenValidInputs_CalculatesPercentilesCorrectlyOnMultipleCalls(double[][] rewardPercentilesArray, ulong[][] expectedArray, int cacheSize, int repetitions)
        {
            Transaction[] transactions = GetTestTransactions();
            Block headBlock = Build.A.Block.Genesis.WithBaseFeePerGas(3).WithGasUsed(100).WithTransactions(transactions).TestObject;
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            BlockParameter newestBlockParameter = new(0UL);
            blockTree.FindBlock(newestBlockParameter).Returns(headBlock);
            IReceiptStorage? receiptStorage = GetTestReceiptStorageForBlockWithGasUsed(headBlock, new ulong[] { 10, 20, 30, 40 });
            FeeHistoryOracle feeHistoryOracle = GetSubstitutedFeeHistoryOracle(blockTree: blockTree, receiptStorage: receiptStorage);
            while (repetitions-- > 0)
            {
                for (int i = 0; i < rewardPercentilesArray.Length; i++)
                {
                    using ResultWrapper<FeeHistoryResults> resultWrapper =
                        feeHistoryOracle.GetFeeHistory(1, newestBlockParameter, rewardPercentilesArray[i]);

                    UInt256[] expectedUInt256 = expectedArray[i].Select(static x => (UInt256)x).ToArray();
                    Assert.That(resultWrapper.Data.Reward!.Count, Is.EqualTo(1));
                    Assert.That(resultWrapper.Data.Reward![0], Is.EqualTo(expectedUInt256));
                }

            }
        }

        private static IReceiptStorage GetTestReceiptStorageForBlockWithGasUsed(Block block, ulong[] gasUsedArray)
        {
            PersistentReceiptStorage receiptStorage = TestPersistentReceiptStorage.Create();
            receiptStorage.Insert(block, BuildReceiptsWithGasUsed(gasUsedArray, eip8116Receipts: false), ensureCanonical: false);
            return receiptStorage;
        }

        public enum ReceiptSource
        {
            Cache,
            Database,
            DatabaseWithoutIterator,
        }

        private static TxReceipt[] BuildReceiptsWithGasUsed(ulong[] gasUsedArray, bool eip8116Receipts)
        {
            TxReceipt[] txReceiptsArray = new TxReceipt[gasUsedArray.Length];
            ulong gasUsedTotal = 0;
            for (int i = 0; i < gasUsedArray.Length; i++)
            {
                gasUsedTotal += gasUsedArray[i];
                txReceiptsArray[i] = new TxReceipt() { GasUsedTotal = eip8116Receipts ? gasUsedArray[i] : gasUsedTotal, Logs = [Build.A.LogEntry.TestObject] };
            }
            return txReceiptsArray;
        }

        private static Transaction[] GetTestTransactions()
        {
            Transaction[] transactions = new Transaction[]
            {
                //Rewards:
                Build.A.Transaction.WithHash(TestItem.KeccakA).WithMaxFeePerGas(20).WithMaxPriorityFeePerGas(13)
                    .WithType(TxType.EIP1559).TestObject, //13
                Build.A.Transaction.WithHash(TestItem.KeccakB).WithMaxFeePerGas(10).WithMaxPriorityFeePerGas(7).TestObject, //4
                Build.A.Transaction.WithHash(TestItem.KeccakC).WithMaxFeePerGas(25).WithMaxPriorityFeePerGas(24)
                    .WithType(TxType.EIP1559).TestObject, //22
                Build.A.Transaction.WithHash(TestItem.KeccakD).WithMaxFeePerGas(15).WithMaxPriorityFeePerGas(10)
                    .WithType(TxType.EIP1559).TestObject //10
            };
            return transactions;
        }

        public static IEnumerable<TestCaseData> AscendingBlockNumberTestCases()
        {
            yield return new TestCaseData(
                Cancun.Instance,
                new[] { 0.5, 0.3333333333333333 }
            );
            yield return new TestCaseData(
                Prague.Instance,
                new[] { 0.3333333333333333, 0.2222222222222222 }
            );
        }

        [Test]
        [TestCaseSource(nameof(AscendingBlockNumberTestCases))]
        public void GetFeeHistory_ResultsSortedInOrderOfAscendingBlockNumber(IReleaseSpec spec, IEnumerable<double> blobGasUsedRatio)
        {
            BlockParameter newestBlockParameter = new(1UL);
            FeeHistoryOracle feeHistoryOracle = SetUpFeeHistoryManager(newestBlockParameter, spec);
            double[] rewardPercentiles = { 0 };
            using FeeHistoryResults expected = new(0,
                new ArrayPoolList<UInt256>([2, 3, 3]),
                new ArrayPoolList<double>([0.6, 0.25]),
                new ArrayPoolList<UInt256>([1, 1, 1]),
                new ArrayPoolList<double>(2, blobGasUsedRatio),
                new ArrayPoolList<ArrayPoolList<UInt256>>(
                [
                    new ArrayPoolList<UInt256>([1]),
                    new ArrayPoolList<UInt256>([0])
                ])
            );

            using ResultWrapper<FeeHistoryResults> resultWrapper = feeHistoryOracle.GetFeeHistory(2, newestBlockParameter, rewardPercentiles);
            Assert.That(resultWrapper.Data, Is.EqualTo(expected).UsingPropertiesComparer());

            static FeeHistoryOracle SetUpFeeHistoryManager(BlockParameter blockParameter, IReleaseSpec spec)
            {
                Transaction txFirstBlock = Build.A.Transaction.WithGasPrice(3).TestObject; //Reward: Min (3, 3-2) => 1
                Transaction txSecondBlock = Build.A.Transaction.WithGasPrice(2).TestObject; //Reward: BaseFee > FeeCap => 0

                const BlockTreeLookupOptions options = BlockTreeLookupOptions.ExcludeTxHashes |
                                                       BlockTreeLookupOptions.TotalDifficultyNotNeeded |
                                                       BlockTreeLookupOptions.DoNotCreateLevelIfMissing;

                Block firstBlock = Build.A.Block.Genesis.WithBaseFeePerGas(2).WithGasUsed(3).WithBlobGasUsed(3 * Eip4844Constants.GasPerBlob).WithExcessBlobGas(0).WithGasLimit(5)
                    .WithTransactions(txFirstBlock).TestObject;
                Block secondBlock = Build.A.Block.WithNumber(1).WithBaseFeePerGas(3).WithGasUsed(2).WithBlobGasUsed(2 * Eip4844Constants.GasPerBlob).WithExcessBlobGas(0).WithGasLimit(8)
                    .WithTransactions(txSecondBlock).WithParent(firstBlock).TestObject;

                IBlockTree blockTree = Substitute.For<IBlockTree>();
                blockTree.FindBlock(blockParameter).Returns(secondBlock);
                blockTree.Head.Returns(secondBlock);
                blockTree.FindParent(secondBlock, BlockTreeLookupOptions.RequireCanonical).Returns(firstBlock);
                blockTree.FindBlock(firstBlock.Hash!, options, firstBlock.Number).Returns(firstBlock);

                PersistentReceiptStorage receiptStorage = TestPersistentReceiptStorage.Create();
                receiptStorage.Insert(firstBlock, [new() { GasUsed = 3, Logs = [] }], ensureCanonical: false);
                receiptStorage.Insert(secondBlock, [new() { GasUsed = 2, Logs = [] }], ensureCanonical: false);
                FeeHistoryOracle feeHistoryOracle1 =
                    GetSubstitutedFeeHistoryOracle(blockTree: blockTree, receiptStorage: receiptStorage, spec: spec);
                return feeHistoryOracle1;
            }
        }

        [Test]
        public void GetFeeHistory_BaseFeePerBlobGasNewestPlusOne_UsesNextBlockEstimate()
        {
            // The last entry of baseFeePerBlobGas (index = blockCount) is the NEXT block's
            // estimated fee — derived from CalculateExcessBlobGas(newestBlock.Header), not the current fee.
            // Use large excess so the fake-exponential produces a fee well above MinBlobGasPrice,
            // ensuring current and next are numerically distinct after BlobGasUsed=0 reduces excess.
            const BlockTreeLookupOptions options = BlockTreeLookupOptions.ExcludeTxHashes |
                                                   BlockTreeLookupOptions.TotalDifficultyNotNeeded |
                                                   BlockTreeLookupOptions.DoNotCreateLevelIfMissing;

            IReleaseSpec spec = Cancun.Instance;
            ulong excessBlobGas = spec.GasCosts.MaxBlobGasPerBlock * 16;
            Block block = Build.A.Block.Genesis
                .WithBaseFeePerGas(1)
                .WithGasUsed(1).WithGasLimit(10)
                .WithBlobGasUsed(0)
                .WithExcessBlobGas(excessBlobGas)
                .TestObject;

            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
            blockTree.Head.Returns(block);
            blockTree.FindBlock(block.Hash!, options, block.Number).Returns(block);

            ISpecProvider specProvider = SpecProviderSubstitute.Create();
            specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
            specProvider.GetSpec(Arg.Any<ForkActivation>()).BaseFeeCalculator.Returns(new DefaultBaseFeeCalculator());

            FeeHistoryOracle oracle = new(blockTree, NullReceiptStorage.Instance, specProvider, new JsonRpcConfig());
            using ResultWrapper<FeeHistoryResults> result = oracle.GetFeeHistory(1, new BlockParameter(0UL), []);

            ArrayPoolList<UInt256> fees = result.Data.BaseFeePerBlobGas;
            Assert.That(fees.Count, Is.EqualTo(2), "blockCount + 1 entries");

            BlobGasCalculator.TryCalculateFeePerBlobGas(excessBlobGas, spec.BlobBaseFeeUpdateFraction, out UInt256 expectedCurrentFee);
            Assert.That(fees[0], Is.EqualTo(expectedCurrentFee), "index 0 is the current block's blob base fee");

            ulong nextExcess = BlobGasCalculator.CalculateExcessBlobGas(block.Header, spec) ?? 0;
            BlobGasCalculator.TryCalculateFeePerBlobGas(nextExcess, spec.BlobBaseFeeUpdateFraction, out UInt256 expectedNextFee);
            Assert.That(fees[1], Is.EqualTo(expectedNextFee), "index 1 is the next block's estimated blob base fee");
            Assert.That(fees[1], Is.LessThan(fees[0]), "next fee must be lower since BlobGasUsed=0 reduces excess blob gas");
        }

        [Test]
        public void GetFeeHistory_CacheCleanedUp_CleansUpAgainAtLaterHead()
        {
            PrebuiltChainBlockTree chain = new(length: 4096);
            BodyReadHookBlockTree blockTree = new(chain);
            // Each cleanup keeps the head and its parent.
            using FeeHistoryOracle oracle = new(blockTree, NullReceiptStorage.Instance, new TestSingleReleaseSpecProvider(Cancun.Instance), new JsonRpcConfig(), maxDistanceFromHead: 1);

            CacheHeads(oracle, chain, 0, 2047);
            Assert.That(IsReadFromTree(oracle, blockTree, 0), Is.False, "2048 entries start no cleanup");

            // The 2049th entry starts a cleanup at head 2048.
            CacheHeads(oracle, chain, 2048, 2048);
            Assert.That(() => IsReadFromTree(oracle, blockTree, 2046), Is.True.After(10_000, 10));
            Assert.That(IsReadFromTree(oracle, blockTree, 2047), Is.False, "the oldest block within the distance stays");

            // 2049 entries again at head 4095, from 2047 up: only a second cleanup removes block 2048.
            CacheHeads(oracle, chain, 2049, 4095);
            Assert.That(() => IsReadFromTree(oracle, blockTree, 2048), Is.True.After(10_000, 10));
        }

        [Test]
        public void GetFeeHistory_HeadBelowCacheDistance_CleanupRemovesNothing()
        {
            PrebuiltChainBlockTree chain = new(length: 2051);
            BodyReadHookBlockTree blockTree = new(chain);
            using FeeHistoryOracle oracle = new(blockTree, NullReceiptStorage.Instance, new TestSingleReleaseSpecProvider(Cancun.Instance), new JsonRpcConfig(), maxDistanceFromHead: 2049);

            // Blocks 0 to 2048 are 2049 entries, which start a cleanup at a head below the distance.
            chain.SetHead(2048);
            oracle.GetFeeHistory(1024, new BlockParameter(2048UL), []).Dispose();
            oracle.GetFeeHistory(1024, new BlockParameter(1024UL), []).Dispose();
            oracle.GetFeeHistory(1, new BlockParameter(0UL), []).Dispose();

            // At head 2050 a cleanup removes block 0 only, and it starts after the first one ended.
            chain.SetHead(2050);
            Assert.That(() => IsReadFromTree(oracle, blockTree, 0), Is.True.After(10_000, 10));

            int readsBefore = blockTree.TotalBodyReads;
            oracle.GetFeeHistory(1024, new BlockParameter(2048UL), []).Dispose();
            oracle.GetFeeHistory(1024, new BlockParameter(1024UL), []).Dispose();
            Assert.That(blockTree.TotalBodyReads, Is.EqualTo(readsBefore), "blocks 1 to 2048 are still cached");
        }

        /// <summary>Moves the head through <paramref name="from"/> to <paramref name="to"/>, caching each one as a request for the latest block does.</summary>
        private static void CacheHeads(FeeHistoryOracle oracle, PrebuiltChainBlockTree chain, ulong from, ulong to)
        {
            for (ulong number = from; number <= to; number++)
            {
                chain.SetHead(number);
                oracle.GetFeeHistory(1, BlockParameter.Latest, []).Dispose();
            }
        }

        /// <returns>Whether a request for the block reads it from the tree, which it does once the block is not cached.</returns>
        private static bool IsReadFromTree(FeeHistoryOracle oracle, BodyReadHookBlockTree blockTree, ulong blockNumber)
        {
            int readsBefore = blockTree.StoreReads(blockNumber);
            oracle.GetFeeHistory(1, new BlockParameter(blockNumber), []).Dispose();
            return blockTree.StoreReads(blockNumber) > readsBefore;
        }

        private static FeeHistoryOracle GetSubstitutedFeeHistoryOracle(
            IBlockTree? blockTree = null,
            IReceiptStorage? receiptStorage = null,
            ISpecProvider? specProvider = null,
            ulong? maxDistFromHead = null,
            IReleaseSpec? spec = null)
        {
            ISpecProvider provider;
            if (specProvider is not null)
            {
                provider = specProvider;
            }
            else
            {
                provider = SpecProviderSubstitute.Create();
                provider.GetSpec(Arg.Any<ForkActivation>()).BaseFeeCalculator.Returns(new DefaultBaseFeeCalculator());
                if (spec is not null)
                {
                    provider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
                }
            }

            return new(
                blockTree ?? Substitute.For<IBlockTree>(),
                receiptStorage ?? NullReceiptStorage.Instance,
                provider,
                new JsonRpcConfig(),
                maxDistFromHead);
        }

        private sealed class FeeHistoryTestBlockchain : BasicTestBlockchain
        {
            public BodyReadHookBlockTree LookupHooks => (BodyReadHookBlockTree)BlockTree;

            public static async Task<FeeHistoryTestBlockchain> Create(int blockCount)
            {
                FeeHistoryTestBlockchain chain = new();
                // EIP-1559 from genesis, so blocks have a base fee and accept typed transactions.
                await chain.Build(builder => builder
                    .AddSingleton<ISpecProvider>(new TestSpecProvider(Cancun.Instance))
                    .AddDecorator<IBlockTree>((_, blockTree) => new BodyReadHookBlockTree(blockTree)));
                await chain.BuildSomeBlocks(blockCount);
                return chain;
            }

            /// <remarks>Created after the chain is built, so no block is cached until a request reads it.</remarks>
            public FeeHistoryOracle CreateOracle(IJsonRpcConfig jsonRpcConfig, ulong? maxDistanceFromHead = null) =>
                new(BlockTree, ReceiptStorage, SpecProvider, jsonRpcConfig, maxDistanceFromHead);

            /// <summary>
            /// Runs a request without reward percentiles in the background and returns once it checks for the body of its oldest
            /// block, which it then waits on, holding its slot, until released.
            /// </summary>
            public PausedRequest PauseUncachedRequest(FeeHistoryOracle oracle, ulong blockCount, ulong newestBlock, CancellationToken cancellationToken)
            {
                BodyReadPause pause = LookupHooks.PauseFirstStoreRead(newestBlock - blockCount + 1, cancellationToken);
                Task<ResultWrapper<FeeHistoryResults>> request = Task.Run(() => oracle.GetFeeHistory(blockCount, new BlockParameter(newestBlock), []), cancellationToken);
                pause.WaitUntilReading();
                return new PausedRequest(pause, request);
            }
        }

        /// <summary>Counts body lookups and existence checks and can pause a request during either read.</summary>
        private sealed class BodyReadHookBlockTree(IBlockTree inner) : BlockTreeTestDouble(inner), IBlockFinder
        {
            private readonly ConcurrentDictionary<ulong, int> _storeReads = new();
            private int _totalBodyReads;
            private int _batchedHeaderCount;
            private int _headerReadsByHash;

            public Action<ulong>? BeforeStoreRead { get; set; }

            public int StoreReads(ulong blockNumber) => _storeReads.GetValueOrDefault(blockNumber);

            public int TotalBodyReads => Volatile.Read(ref _totalBodyReads);

            public int BatchedHeaderCount => Volatile.Read(ref _batchedHeaderCount);

            public int HeaderReadsByHash => Volatile.Read(ref _headerReadsByHash);

            public override BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null)
            {
                Interlocked.Increment(ref _headerReadsByHash);
                return base.FindHeader(blockHash, options, blockNumber);
            }

            public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found)
            {
                Interlocked.Add(ref _batchedHeaderCount, headers.Length);
                Inner!.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
            }

            /// <summary>The next header lookup of this block number finds nothing.</summary>
            public ulong? MissingHeaderOnce { get; set; }

            public override BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options)
            {
                if (MissingHeaderOnce == blockNumber)
                {
                    MissingHeaderOnce = null;
                    return null;
                }

                return base.FindHeader(blockNumber, options);
            }

            /// <summary>Holds the next store read at <paramref name="blockNumber"/> until the pause is released.</summary>
            public BodyReadPause PauseFirstStoreRead(ulong blockNumber, CancellationToken cancellationToken)
            {
                BodyReadPause pause = new(cancellationToken);
                BeforeStoreRead = number =>
                {
                    if (number == blockNumber) pause.HoldFirst();
                };
                return pause;
            }

            public override Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null)
            {
                if (blockNumber is { } number) OnBodyRead(number);
                else Interlocked.Increment(ref _totalBodyReads);
                return base.FindBlock(blockHash, options, blockNumber);
            }

            public override Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options)
            {
                OnBodyRead(blockNumber);
                return base.FindBlock(blockNumber, options);
            }

            public override bool HasBlock(ulong blockNumber, Hash256 blockHash)
            {
                OnStoreRead(blockNumber);
                return base.HasBlock(blockNumber, blockHash);
            }

            private void OnBodyRead(ulong blockNumber)
            {
                Interlocked.Increment(ref _totalBodyReads);
                OnStoreRead(blockNumber);
            }

            private void OnStoreRead(ulong blockNumber)
            {
                _storeReads.AddOrUpdate(blockNumber, 1, static (_, reads) => reads + 1);
                BeforeStoreRead?.Invoke(blockNumber);
            }
        }

        /// <summary>A canonical chain of blocks built in advance, whose head the test sets.</summary>
        /// <remarks>Lookups by hash are answered only together with the block number, as the oracle makes them for ancestors and rewards; a newest block given by hash is not supported.</remarks>
        private sealed class PrebuiltChainBlockTree : BlockTreeTestDouble
        {
            private readonly Block[] _blocks;

            public PrebuiltChainBlockTree(int length)
            {
                _blocks = new Block[length];
                _blocks[0] = Build.A.Block.Genesis.TestObject;
                for (int i = 1; i < length; i++)
                {
                    _blocks[i] = Build.A.Block.WithParent(_blocks[i - 1]).TestObject;
                }
            }

            public void SetHead(ulong blockNumber) => Head = _blocks[blockNumber];

            public override Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) =>
                blockNumber < (ulong)_blocks.Length ? _blocks[blockNumber] : null;

            public override Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) =>
                blockNumber is { } number && FindBlock(number, options) is { } block && block.Hash == blockHash ? block : null;

            public override BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) =>
                FindBlock(blockNumber, options)?.Header;

            public override BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) =>
                FindBlock(blockHash, options, blockNumber)?.Header;
        }

        /// <summary>A request held at a body read by <see cref="FeeHistoryTestBlockchain.PauseUncachedRequest"/>.</summary>
        private sealed class PausedRequest(BodyReadPause pause, Task<ResultWrapper<FeeHistoryResults>> request) : IAsyncDisposable
        {
            private bool _released;

            /// <summary>Lets the request finish and returns its result, which the caller disposes.</summary>
            public Task<ResultWrapper<FeeHistoryResults>> Release()
            {
                _released = true;
                pause.Release();
                return request;
            }

            /// <remarks>Finishes a request the test did not release, so a failed assertion does not leave it waiting.</remarks>
            public async ValueTask DisposeAsync()
            {
                if (_released) return;
                pause.Release();
                (await request).Dispose();
            }
        }

        /// <summary>Holds the first body read it is given until <see cref="Release"/>; later reads pass.</summary>
        private sealed class BodyReadPause(CancellationToken cancellationToken) : IDisposable
        {
            private readonly ManualResetEventSlim _reading = new();
            private readonly ManualResetEventSlim _release = new();
            private int _held;

            public void HoldFirst()
            {
                if (Interlocked.Exchange(ref _held, 1) == 1) return;
                _reading.Set();
                _release.Wait(cancellationToken);
            }

            public void WaitUntilReading() => _reading.Wait(cancellationToken);

            public void Release() => _release.Set();

            /// <remarks>Releases a held read, so a failed assertion does not leave the reading request waiting.</remarks>
            public void Dispose() => Release();
        }
    }
}
