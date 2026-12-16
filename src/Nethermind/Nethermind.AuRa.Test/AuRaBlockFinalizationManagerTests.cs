// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Blockchain;
using Nethermind.Consensus.AuRa;
using Nethermind.Consensus.AuRa.Validators;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.State.Repositories;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.AuRa.Test
{
    public class AuRaBlockFinalizationManagerTests
    {
        private IBranchProcessor _blockProcessor;
        private IValidatorStore _validatorStore;
        private ILogManager _logManager;

        [SetUp]
        public void Initialize()
        {
            Substitute.For<IChainLevelInfoRepository>();
            _blockProcessor = Substitute.For<IBranchProcessor>();
            _validatorStore = Substitute.For<IValidatorStore>();
            _logManager = LimboLogs.Instance;

            SetValidators([TestItem.AddressA, TestItem.AddressB, TestItem.AddressC]);
        }

        private void SetValidators(Address[] validators)
        {
            _validatorStore.GetValidators(Arg.Any<ulong?>()).Returns(validators);
            _validatorStore.GetValidatorsInfo(Arg.Any<ulong?>()).Returns(new ValidatorInfo(0, 0, validators));
        }

        [Test]
        public void correctly_initializes_lastFinalizedBlock()
        {
            BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree().OfChainLength(3, 1, 1);
            FinalizeToLevel(1, blockTreeBuilder.ChainLevelInfoRepository);

            AuRaBlockFinalizationManager finalizationManager = new(blockTreeBuilder.TestObject, blockTreeBuilder.ChainLevelInfoRepository, _validatorStore, _logManager);
            finalizationManager.SetMainBlockBranchProcessor(_blockProcessor);
            Assert.That(finalizationManager.LastFinalizedBlockLevel, Is.EqualTo(1));
        }

        [Test]
        public void repeated_SetMainBlockBranchProcessor_is_idempotent()
        {
            // The merge plugin can end up calling SetMainBlockBranchProcessor via the wrapper
            // as well. Initialization must be safe to invoke more than once.
            BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree().OfChainLength(3, 1, 1);
            FinalizeToLevel(1, blockTreeBuilder.ChainLevelInfoRepository);

            AuRaBlockFinalizationManager finalizationManager = new(blockTreeBuilder.TestObject, blockTreeBuilder.ChainLevelInfoRepository, _validatorStore, _logManager);
            finalizationManager.SetMainBlockBranchProcessor(_blockProcessor);
            finalizationManager.SetMainBlockBranchProcessor(_blockProcessor);

            Assert.That(finalizationManager.LastFinalizedBlockLevel, Is.EqualTo(1));
        }

        // No finalized level: the scan walks from the head down to genesis (head + 1 reads).
        [TestCase(200_000UL, null, true, 200_001UL, 0UL)]
        // Stops at the last finalized level.
        [TestCase(2_000UL, 1_301UL, true, 700UL, 1_301UL)]
        // Not loaded: no read at all.
        [TestCase(200_000UL, null, false, 0UL, 0UL)]
        public void Initial_scan_loads_last_finalized_level(ulong headNumber, ulong? finalizedLevel, bool loadLastFinalizedBlockLevel, ulong expectedLoadLevelCalls, ulong expectedLastFinalizedLevel)
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.Head.Returns(Build.A.Block.WithNumber(headNumber).TestObject);
            CountingChainLevelInfoRepository chainLevelInfoRepository = new(finalizedLevel);

            AuRaBlockFinalizationManager finalizationManager = new(blockTree, chainLevelInfoRepository, _validatorStore, _logManager, loadLastFinalizedBlockLevel: loadLastFinalizedBlockLevel);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(chainLevelInfoRepository.LoadLevelCalls, Is.EqualTo(expectedLoadLevelCalls));
                Assert.That(finalizationManager.LastFinalizedBlockLevel, Is.EqualTo(expectedLastFinalizedLevel));
            }
        }

        private void FinalizeToLevel(ulong upperLevel, IChainLevelInfoRepository chainLevelInfoRepository)
        {
            for (ulong i = 0; i <= upperLevel; i++)
            {
                ChainLevelInfo? level = chainLevelInfoRepository.LoadLevel(i);
                if (level?.MainChainBlock is not null)
                {
                    level.MainChainBlock.IsFinalized = true;
                    chainLevelInfoRepository.PersistLevel(i, level);
                }
            }
        }

        public static IEnumerable FinalizingTests
        {
            get
            {
                yield return new TestCaseData(10, ulong.MaxValue, new[] { TestItem.AddressA, TestItem.AddressB }, 1);
                yield return new TestCaseData(10, ulong.MaxValue, new[] { TestItem.AddressA, TestItem.AddressB, TestItem.AddressC }, 1);
                yield return new TestCaseData(10, ulong.MaxValue, new[] { TestItem.AddressA, TestItem.AddressB, TestItem.AddressC, TestItem.AddressD }, 2);

                yield return new TestCaseData(10, 0UL, new[] { TestItem.AddressA }, 0);
                yield return new TestCaseData(10, 0UL, new[] { TestItem.AddressA, TestItem.AddressB }, 1);
                yield return new TestCaseData(10, 0UL, new[] { TestItem.AddressA, TestItem.AddressB, TestItem.AddressC }, 2);
                yield return new TestCaseData(10, 0UL, TestItem.Addresses.Take(10).ToArray(), 6);
            }
        }

        [TestCaseSource(nameof(FinalizingTests))]
        public void correctly_finalizes_blocks_in_chain(int chainLength, ulong twoThirdsMajorityTransition, Address[] blockCreators, int notFinalizedExpectedCount)
        {
            SetValidators(blockCreators);

            BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree();
            HashSet<BlockHeader> finalizedBlocks = [];

            AuRaBlockFinalizationManager finalizationManager = new(blockTreeBuilder.TestObject, blockTreeBuilder.ChainLevelInfoRepository, _validatorStore, _logManager, twoThirdsMajorityTransition);
            finalizationManager.SetMainBlockBranchProcessor(_blockProcessor);
            finalizationManager.BlocksFinalized += (sender, args) =>
            {
                foreach (BlockHeader block in args.FinalizedBlocks)
                {
                    finalizedBlocks.Add(block);
                }
            };

            blockTreeBuilder.OfChainLength(chainLength, blockBeneficiaries: blockCreators);

            int start = 0;
            for (ulong i = 0; i < (ulong)chainLength; i++)
            {
                Hash256 blockHash = blockTreeBuilder.ChainLevelInfoRepository.LoadLevel(i).MainChainBlock.BlockHash;
                Block? block = blockTreeBuilder.TestObject.FindBlock(blockHash, BlockTreeLookupOptions.None);
                _blockProcessor.BlockProcessed += Raise.EventWith(new BlockProcessedEventArgs(block, []));
            }

            IEnumerable<bool> isBlockFinalized = Enumerable.Range(start, chainLength).Select(i => blockTreeBuilder.ChainLevelInfoRepository.LoadLevel((ulong)i).MainChainBlock.IsFinalized);
            IEnumerable<bool> expected = Enumerable.Range(start, chainLength).Select(i => i < chainLength - notFinalizedExpectedCount);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(finalizedBlocks.Count, Is.EqualTo(chainLength - notFinalizedExpectedCount));
                Assert.That(isBlockFinalized, Is.EqualTo(expected));
            }
        }

        [Test]
        public void correctly_finalizes_blocks_in_already_in_chain_on_initialize()
        {
            int count = 2;
            BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree().OfChainLength(count, blockBeneficiaries: [TestItem.AddressA, TestItem.AddressB]);
            AuRaBlockFinalizationManager finalizationManager = new(blockTreeBuilder.TestObject, blockTreeBuilder.ChainLevelInfoRepository, _validatorStore, _logManager);
            finalizationManager.SetMainBlockBranchProcessor(_blockProcessor);

            IEnumerable<bool> result = Enumerable.Range(0, count).Select(i => blockTreeBuilder.ChainLevelInfoRepository.LoadLevel((ulong)i).MainChainBlock.IsFinalized);
            Assert.That(result, Is.EqualTo(new[] { true, false }));
        }

        [TestCase(2, 4, ExpectedResult = new[] { 1, 3, 1, 0 })]
        [TestCase(1, 4, ExpectedResult = new[] { 1, 3, 3, 1 })]
        [TestCase(4, 5, ExpectedResult = new[] { 1, 3, 1, 0, 0 })]
        public int[] correctly_finalizes_blocks_on_reorganisations(int validators, int chainLength)
        {
            SetValidators(TestItem.Addresses.Take(validators).ToArray());

            void ProcessBlock(BlockTreeBuilder blockTreeBuilder1, int level, int index)
            {
                Hash256 blockHash = blockTreeBuilder1.ChainLevelInfoRepository.LoadLevel((ulong)level).BlockInfos[index].BlockHash;
                Block? block = blockTreeBuilder1.TestObject.FindBlock(blockHash, BlockTreeLookupOptions.None);
                _blockProcessor.BlockProcessed += Raise.EventWith(new BlockProcessedEventArgs(block, []));
            }

            Block genesis = Build.A.Block.Genesis.TestObject;
            BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree(genesis);

            AuRaBlockFinalizationManager finalizationManager = new(blockTreeBuilder.TestObject, blockTreeBuilder.ChainLevelInfoRepository, _validatorStore, _logManager);
            finalizationManager.SetMainBlockBranchProcessor(_blockProcessor);

            blockTreeBuilder
                .OfChainLength(out Block headBlock, chainLength, 1, blockBeneficiaries: TestItem.Addresses.Take(validators).ToArray())
                .OfChainLength(out Block alternativeHeadBlock, chainLength, 0, splitFrom: 2, blockBeneficiaries: TestItem.Addresses.Skip(validators).Take(validators).ToArray());

            for (int i = 0; i < chainLength - 1; i++)
            {
                ProcessBlock(blockTreeBuilder, i, 0);
            }

            for (int i = 1; i < chainLength - 1; i++)
            {
                ProcessBlock(blockTreeBuilder, i, 1);
            }

            ProcessBlock(blockTreeBuilder, chainLength - 1, 0);

            int[] finalizedBLocks = Enumerable.Range(0, chainLength)
                .Select(i => blockTreeBuilder.ChainLevelInfoRepository.LoadLevel((ulong)i).BlockInfos.Select((b, j) => b.IsFinalized ? j + 1 : 0).Sum())
                .ToArray();
            return finalizedBLocks;
        }

        [Test]
        public void Switching_siblings_does_not_persist_unchanged_finality()
        {
            BlockTreeBuilder builder = Build.A.BlockTree().OfChainLength(3, blockBeneficiaries: [TestItem.AddressA]);
            BlockTree tree = builder.TestObject;
            IChainLevelInfoRepository levels = Substitute.For<IChainLevelInfoRepository>();
            levels.LoadLevel(Arg.Any<ulong>()).Returns(call => builder.ChainLevelInfoRepository.LoadLevel(call.Arg<ulong>()));
            levels.StartBatch().Returns(_ => builder.ChainLevelInfoRepository.StartBatch());
            using AuRaBlockFinalizationManager manager = new(tree, levels, _validatorStore, _logManager);
            manager.SetMainBlockBranchProcessor(_blockProcessor);
            Block parent = tree.FindBlock(1, BlockTreeLookupOptions.None)!;
            Block sibling = Build.A.Block.WithParent(parent).WithBeneficiary(TestItem.AddressA).WithExtraData([1]).TestObject;
            tree.SuggestBlock(sibling, BlockTreeSuggestOptions.None);
            levels.ClearReceivedCalls();

            _blockProcessor.BlocksProcessing += Raise.EventWith(new BlocksProcessingEventArgs([sibling]));
            _blockProcessor.BlockProcessed += Raise.EventWith(new BlockProcessedEventArgs(sibling, []));

            levels.Received().LoadLevel(1);
            levels.DidNotReceiveWithAnyArgs().PersistLevel(default, default!, default);
        }

        [Test]
        public void Switching_siblings_preserves_the_prefix_finalized_before_the_quorum_transition([Values] bool repeatB)
        {
            Block genesis = Build.A.Block.Genesis.TestObject;
            BlockTreeBuilder builder = Build.A.BlockTree(genesis);
            BlockTree tree = builder.TestObject;
            AuRaBlockFinalizationManager manager = new(tree, builder.ChainLevelInfoRepository, _validatorStore, _logManager, twoThirdsMajorityTransition: 3);
            manager.SetMainBlockBranchProcessor(_blockProcessor);
            Address[] sealers = repeatB
                ? [TestItem.AddressA, TestItem.AddressB, TestItem.AddressB, TestItem.AddressC]
                : [TestItem.AddressA, TestItem.AddressB, TestItem.AddressC];
            builder.OfChainLength(out Block head, sealers.Length + 1, blockBeneficiaries: sealers);
            Block first = tree.FindBlock(1, BlockTreeLookupOptions.None)!;
            Block parent = tree.FindBlock(head.Number - 1, BlockTreeLookupOptions.None)!;
            Block sibling = Build.A.Block.WithParent(parent).WithBeneficiary(TestItem.AddressA).TestObject;
            tree.SuggestBlock(sibling, BlockTreeSuggestOptions.None);

            void Process(Block block)
            {
                _blockProcessor.BlocksProcessing += Raise.EventWith(new BlocksProcessingEventArgs([block]));
                _blockProcessor.BlockProcessed += Raise.EventWith(new BlockProcessedEventArgs(block, []));
            }

            Process(genesis);
            Process(first);
            if (repeatB) Process(tree.FindBlock(2, BlockTreeLookupOptions.None)!);
            Process(parent);
            Assert.That(builder.ChainLevelInfoRepository.LoadLevel(1).MainChainBlock.IsFinalized, Is.True);
            Process(head);
            _validatorStore.GetValidatorsInfo(3UL).Returns(new ValidatorInfo(2, 0, [TestItem.AddressA, TestItem.AddressB, TestItem.AddressC, TestItem.AddressD]));
            _validatorStore.ClearReceivedCalls();
            Process(sibling);
            _validatorStore.Received(repeatB ? 2 : 1).GetValidatorsInfo(Arg.Any<ulong?>());
            _validatorStore.Received(1).GetValidatorsInfo(2UL);
            Assert.That(builder.ChainLevelInfoRepository.LoadLevel(1).MainChainBlock.IsFinalized, Is.True);
        }

        [TestCase(0, false)]
        [TestCase(1, false)]
        [TestCase(3, false)]
        [TestCase(3, true)]
        public void correctly_finalizes_blocks_again_on_reorganisation_to_not_processed_sibling(int ancestorsWithSameSealer, bool finalizedPrefix)
        {
            Block genesis = Build.A.Block.Genesis.TestObject;
            BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree(genesis);
            BlockTree blockTree = blockTreeBuilder.TestObject;

            AuRaBlockFinalizationManager finalizationManager = new(blockTree, blockTreeBuilder.ChainLevelInfoRepository, _validatorStore, _logManager);
            finalizationManager.SetMainBlockBranchProcessor(_blockProcessor);
            List<(Hash256 Finalized, Hash256 FinalizedBy)> finalizations = [];
            finalizationManager.BlocksFinalized += (_, args) => finalizations.AddRange(args.FinalizedBlocks.Select(b => (b.Hash!, args.FinalizingBlock.Hash!)));

            Address[] sealers = [.. Enumerable.Repeat(TestItem.AddressA, ancestorsWithSameSealer), TestItem.AddressB];
            if (finalizedPrefix) sealers = [TestItem.AddressB, .. sealers];
            blockTreeBuilder.OfChainLength(out Block head, sealers.Length + 1, blockBeneficiaries: sealers);
            Block[] chain = Enumerable.Range(0, sealers.Length + 1).Select(i => blockTree.FindBlock((ulong)i, BlockTreeLookupOptions.None)!).ToArray();
            Block sibling = Build.A.Block.WithParent(chain[^2]).WithBeneficiary(TestItem.AddressC).TestObject;
            blockTree.SuggestBlock(sibling, BlockTreeSuggestOptions.None);

            foreach (Block block in chain)
            {
                _blockProcessor.BlocksProcessing += Raise.EventWith(new BlocksProcessingEventArgs([block]));
                _blockProcessor.BlockProcessed += Raise.EventWith(new BlockProcessedEventArgs(block, []));
            }

            Block[] shared = chain[(finalizedPrefix ? 2 : 1)..^1];
            _blockProcessor.BlocksProcessing += Raise.EventWith(new BlocksProcessingEventArgs([sibling]));
            Assert.That(shared.Select(b => blockTreeBuilder.ChainLevelInfoRepository.LoadLevel(b.Number).MainChainBlock.IsFinalized), Is.All.True);
            _blockProcessor.BlockProcessed += Raise.EventWith(new BlockProcessedEventArgs(sibling, []));

            IEnumerable<(Hash256, Hash256)> expected = shared.Select(b => (b.Hash!, head.Hash!))
                .Concat(shared.Select(b => (b.Hash!, sibling.Hash!)));
            if (finalizedPrefix) expected = expected.Prepend((chain[1].Hash!, chain[2].Hash!));
            Assert.That(finalizations, Is.EqualTo(expected.Prepend((genesis.Hash!, genesis.Hash!))));
        }

        public static IEnumerable GetLastFinalizedByTests
        {
            get
            {
                yield return new TestCaseData(2, new[] { TestItem.AddressA, TestItem.AddressB }, 2) { ExpectedResult = 0UL };
                yield return new TestCaseData(10, new[] { TestItem.AddressA, TestItem.AddressB }, 2) { ExpectedResult = 8UL };
                yield return new TestCaseData(10, new[] { TestItem.AddressA, TestItem.AddressB, TestItem.AddressC }, 3) { ExpectedResult = 7UL };
                yield return new TestCaseData(10, new[] { TestItem.AddressA, TestItem.AddressB, TestItem.AddressC }, 4) { ExpectedResult = 0UL };
                yield return new TestCaseData(10, new[] { TestItem.AddressA, TestItem.AddressB, TestItem.AddressC }, 2) { ExpectedResult = 8UL };
                yield return new TestCaseData(100, TestItem.Addresses.Take(30).ToArray(), 30) { ExpectedResult = 70UL };
            }
        }

        [TestCaseSource(nameof(GetLastFinalizedByTests))]
        public ulong GetLastFinalizedBy_test(int chainLength, Address[] beneficiaries, int minForFinalization)
        {
            SetupValidators(minForFinalization, beneficiaries);
            BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree().OfChainLength(chainLength, blockBeneficiaries: beneficiaries);
            BlockTree blockTree = blockTreeBuilder.TestObject;
            AuRaBlockFinalizationManager finalizationManager = new(blockTree, blockTreeBuilder.ChainLevelInfoRepository, _validatorStore, _logManager);
            finalizationManager.SetMainBlockBranchProcessor(_blockProcessor);

            ulong result = finalizationManager.GetLastLevelFinalizedBy(blockTree.Head.Hash);
            return result;
        }

        private void SetupValidators(int minForFinalization, params Address[] beneficiaries)
        {
            Address[] validators = beneficiaries.Union(TestItem.Addresses.TakeLast(Math.Max(0, minForFinalization - 1) * 2 - beneficiaries.Length)).ToArray();
            SetValidators(validators);
        }

        public static IEnumerable GetFinalizationLevelTests
        {
            get
            {
                yield return new TestCaseData(2, new[] { TestItem.AddressA, TestItem.AddressB }, 2, 2UL) { ExpectedResult = null };
                yield return new TestCaseData(10, new[] { TestItem.AddressA, TestItem.AddressB }, 2, 5UL) { ExpectedResult = 6UL };
                yield return new TestCaseData(10, new[] { TestItem.AddressA, TestItem.AddressB, TestItem.AddressC }, 3, 5UL) { ExpectedResult = 7UL };
                yield return new TestCaseData(10, new[] { TestItem.AddressA, TestItem.AddressB, TestItem.AddressC, TestItem.AddressD }, 4, 5UL) { ExpectedResult = 8UL };
                yield return new TestCaseData(100, TestItem.Addresses.Take(30).ToArray(), 30, 60UL) { ExpectedResult = 89UL };
            }
        }

        [TestCaseSource(nameof(GetFinalizationLevelTests))]
        public ulong? GetFinalizationLevel_tests(int chainLength, Address[] beneficiaries, int minForFinalization, ulong level)
        {
            SetupValidators(minForFinalization, beneficiaries);
            BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree().OfChainLength(chainLength, blockBeneficiaries: beneficiaries);
            BlockTree blockTree = blockTreeBuilder.TestObject;
            AuRaBlockFinalizationManager finalizationManager = new(blockTree, blockTreeBuilder.ChainLevelInfoRepository, _validatorStore, _logManager);
            finalizationManager.SetMainBlockBranchProcessor(_blockProcessor);

            ulong? result = finalizationManager.GetFinalizationLevel(level);
            return result;
        }

        [TestCase(2, 11UL, 10UL, ExpectedResult = 11UL)]
        [TestCase(3, 11UL, 10UL, ExpectedResult = null)]
        [TestCase(3, 20UL, 10UL, ExpectedResult = 12UL)]
        public ulong? GetFinalizationLevel_when_before_pivot_and_not_synced(int minForFinalization, ulong bestKnownBlock, ulong level)
        {
            SetupValidators(minForFinalization);
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.BestKnownNumber.Returns(bestKnownBlock);
            AuRaBlockFinalizationManager finalizationManager = new(
                blockTree,
                Substitute.For<IChainLevelInfoRepository>(),
                _validatorStore,
                _logManager);

            finalizationManager.SetMainBlockBranchProcessor(_blockProcessor);

            return finalizationManager.GetFinalizationLevel(level);
        }

        [TestCase(10, 4, 5, false)]
        [TestCase(10, 4, 5, true)]
        public void correctly_de_finalizes_blocks_on_block_reprocessing(int chainLength, int rerun, int validatorCount, bool twoThirdsMajorityTransition)
        {
            Address[] blockCreators = TestItem.Addresses.Take(validatorCount).ToArray();
            SetValidators(blockCreators);

            BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree();
            AuRaBlockFinalizationManager finalizationManager = new(
                blockTreeBuilder.TestObject,
                blockTreeBuilder.ChainLevelInfoRepository,
                _validatorStore,
                _logManager,
                twoThirdsMajorityTransition ? 0UL : ulong.MaxValue);
            finalizationManager.SetMainBlockBranchProcessor(_blockProcessor);

            blockTreeBuilder.OfChainLength(chainLength, blockBeneficiaries: blockCreators);
            FinalizeToLevel((ulong)chainLength, blockTreeBuilder.ChainLevelInfoRepository);

            List<Block> blocks = Enumerable.Range(1, rerun)
                .Select(i => blockTreeBuilder.TestObject.FindBlock((ulong)(chainLength - i), BlockTreeLookupOptions.None))
                .Reverse()
                .ToList();

            _blockProcessor.BlocksProcessing += Raise.EventWith(new BlocksProcessingEventArgs(blocks));

            int majority = (twoThirdsMajorityTransition ? (validatorCount - 1) * 2 / 3 : (validatorCount - 1) / 2) + 1;
            for (int i = 1; i < rerun + majority; i++)
            {
                Assert.That(blockTreeBuilder.ChainLevelInfoRepository.LoadLevel((ulong)(chainLength - i)).MainChainBlock.IsFinalized, Is.False);
            }

            Assert.That(blockTreeBuilder.ChainLevelInfoRepository.LoadLevel((ulong)(chainLength - rerun - majority - 1)).MainChainBlock.IsFinalized, Is.True);
        }
    }
}
