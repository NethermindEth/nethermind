// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.State;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NSubstitute.ReturnsExtensions;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test
{
    [Parallelizable(ParallelScope.Self)]
    [TestFixture]
    public class SyncProgressResolverTests
    {
        private IBlockTree _blockTree = null!;
        private IStateReader _stateReader = null!;

        [SetUp]
        public void Setup()
        {
            _blockTree = Substitute.For<IBlockTree>();
            _stateReader = Substitute.For<IStateReader>();
        }

        [Test]
        public void Header_block_is_0_when_no_header_was_suggested()
        {
            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, new SyncConfig { PivotNumber = 1 });
            _blockTree.BestSuggestedHeader.ReturnsNull();
            Assert.That(syncProgressResolver.FindBestHeader(), Is.EqualTo(0));
        }

        [Test]
        public void Header_block_uses_head_when_no_header_was_suggested()
        {
            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, new SyncConfig { PivotNumber = 1 });
            Block head = Build.A.Block.WithNumber(5).TestObject;
            _blockTree.Head.Returns(head);
            _blockTree.BestSuggestedHeader.ReturnsNull();

            Assert.That(syncProgressResolver.FindBestHeader(), Is.EqualTo(head.Number));
        }

        [Test]
        public void Best_block_is_0_when_no_block_was_suggested()
        {
            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, new SyncConfig { PivotNumber = 1 });
            _blockTree.BestSuggestedBody.ReturnsNull();
            Assert.That(syncProgressResolver.FindBestFullBlock(), Is.EqualTo(0));
        }

        [Test]
        public void Best_block_uses_head_when_no_block_was_suggested()
        {
            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, new SyncConfig { PivotNumber = 1 });
            Block head = Build.A.Block.WithNumber(5).TestObject;
            _blockTree.Head.Returns(head);
            _blockTree.BestSuggestedBody.ReturnsNull();

            Assert.That(syncProgressResolver.FindBestFullBlock(), Is.EqualTo(head.Number));
        }

        [Test]
        public void Chain_difficulty_uses_head_when_no_block_was_suggested()
        {
            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, new SyncConfig { PivotNumber = 1 });
            Block head = Build.A.Block.WithNumber(5).TestObject;
            _blockTree.Head.Returns(head);
            _blockTree.BestSuggestedBody.ReturnsNull();
            SetTotalDifficulty(head.Header, 10);

            Assert.That(syncProgressResolver.ChainDifficulty, Is.EqualTo((UInt256)10));
        }

        [Test]
        public void Total_difficulty_by_hash_is_the_recorded_one()
        {
            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, new SyncConfig { PivotNumber = 1 });
            BlockHeader parent = Build.A.BlockHeader.WithNumber(4).TestObject;
            // Taiko headers have a non-zero difficulty while the total difficulty stays zero.
            BlockHeader best = Build.A.BlockHeader.WithParent(parent).WithDifficulty(5).TestObject;
            _blockTree.BestSuggestedHeader.Returns(best);
            _blockTree.FindHeader(parent.Hash!, Arg.Any<ulong?>()).Returns(parent);
            _blockTree.FindHeader(best.Hash!, Arg.Any<ulong?>()).Returns(best);
            SetTotalDifficulty(parent, UInt256.Zero);
            SetTotalDifficulty(best, UInt256.Zero);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(syncProgressResolver.GetTotalDifficulty(best.Hash!), Is.EqualTo((UInt256?)UInt256.Zero));
                Assert.That(syncProgressResolver.GetTotalDifficulty(parent.Hash!), Is.EqualTo((UInt256?)UInt256.Zero));
                Assert.That(syncProgressResolver.GetTotalDifficulty(TestItem.KeccakA), Is.Null);
            }
        }

        [Test]
        public void Suggested_pointers_behind_head_are_not_hidden()
        {
            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, new SyncConfig { PivotNumber = 1 });
            Block head = Build.A.Block.WithNumber(5).TestObject;
            Block suggested = Build.A.Block.WithNumber(4).TestObject;
            _blockTree.Head.Returns(head);
            _blockTree.BestSuggestedHeader.Returns(suggested.Header);
            _blockTree.BestSuggestedBody.Returns(suggested);
            SetTotalDifficulty(head.Header, 10);
            SetTotalDifficulty(suggested.Header, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(syncProgressResolver.FindBestHeader(), Is.EqualTo(suggested.Number));
                Assert.That(syncProgressResolver.FindBestFullBlock(), Is.EqualTo(suggested.Number));
                Assert.That(syncProgressResolver.ChainDifficulty, Is.EqualTo(UInt256.One));
            }
        }

        [Test]
        public void Best_state_is_head_when_there_are_no_suggested_blocks()
        {
            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, new SyncConfig { PivotNumber = 1 });
            Block head = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(5).WithStateRoot(TestItem.KeccakA).TestObject).TestObject;
            _blockTree.Head.Returns(head);
            _blockTree.BestSuggestedHeader.Returns(head.Header);
            _stateReader.HasStateForBlock(head.Header).Returns(true);
            Assert.That(syncProgressResolver.FindBestFullState(), Is.EqualTo(head.Number));
        }

        [TestCase(true, 6UL)]
        [TestCase(false, 5UL)]
        public void Best_state_depends_on_whether_suggested_block_has_state(bool suggestedHasState, ulong expectedNumber)
        {
            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, new SyncConfig { PivotNumber = 1 });
            Block head = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(5).WithStateRoot(TestItem.KeccakA).TestObject).TestObject;
            BlockHeader suggested = Build.A.BlockHeader.WithNumber(6).WithStateRoot(TestItem.KeccakB).TestObject;
            _blockTree.Head.Returns(head);
            _blockTree.BestSuggestedHeader.Returns(suggested);
            _blockTree.FindHeader(Arg.Any<Hash256>(), BlockTreeLookupOptions.TotalDifficultyNotNeeded).Returns(head.Header);
            _stateReader.HasStateForBlock(head.Header!).Returns(true);
            _stateReader.HasStateForBlock(suggested).Returns(suggestedHasState);
            Assert.That(syncProgressResolver.FindBestFullState(), Is.EqualTo(expectedNumber));
        }

        [Test]
        public void Is_fast_block_finished_returns_true_when_no_fast_sync_is_used()
        {
            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, new SyncConfig { FastSync = false, PivotNumber = 1 });
            using (Assert.EnterMultipleScope())
            {
                Assert.That(syncProgressResolver.IsFastBlocksHeadersFinished(), Is.True);
                Assert.That(syncProgressResolver.IsFastBlocksBodiesFinished(), Is.True);
                Assert.That(syncProgressResolver.IsFastBlocksReceiptsFinished(), Is.True);
            }
        }

        [TestCase(null, false)]
        [TestCase(2UL, false)]
        [TestCase(1UL, true)]
        public void Is_fast_block_headers_finished_once_the_lowest_inserted_header_reaches_block_one(ulong? lowestInsertedNumber, bool expected)
        {
            _blockTree.SyncPivot.Returns((1000UL, Hash256.Zero));
            _blockTree.LowestInsertedHeader.Returns(lowestInsertedNumber is null ? null : Build.A.BlockHeader.WithNumber(lowestInsertedNumber.Value).TestObject);

            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, new SyncConfig { FastSync = true, PivotNumber = 1000 });
            Assert.That(syncProgressResolver.IsFastBlocksHeadersFinished(), Is.EqualTo(expected));
        }

        [Test]
        public void Is_fast_block_bodies_finished_returns_false_when_blocks_not_downloaded()
        {
            SyncConfig syncConfig = new()
            {
                FastSync = true,
                DownloadBodiesInFastSync = true,
                DownloadReceiptsInFastSync = true,
                PivotNumber = 1,
            };
            _blockTree.SyncPivot.Returns((1UL, Hash256.Zero));
            _blockTree.LowestInsertedHeader.Returns(Build.A.BlockHeader.WithNumber(1).WithStateRoot(TestItem.KeccakA).TestObject);

            SyncProgressResolver syncProgressResolver = CreateProgressResolver(false, syncConfig);
            Assert.That(syncProgressResolver.IsFastBlocksBodiesFinished(), Is.False);
        }

        [Test]
        public void Is_fast_block_receipts_finished_returns_true_when_receipts_not_downloaded_and_we_do_not_want_to_download_receipts()
        {
            SyncConfig syncConfig = new()
            {
                FastSync = true,
                DownloadBodiesInFastSync = true,
                DownloadReceiptsInFastSync = false,
                PivotNumber = 1,
            };
            _blockTree.LowestInsertedHeader.Returns(Build.A.BlockHeader.WithNumber(1).WithStateRoot(TestItem.KeccakA).TestObject);

            SyncProgressResolver syncProgressResolver = CreateProgressResolver(true, syncConfig);
            Assert.That(syncProgressResolver.IsFastBlocksReceiptsFinished(), Is.True);
        }


        private void SetTotalDifficulty(BlockHeader header, UInt256 totalDifficulty) =>
            _blockTree.GetTotalDifficulty(Arg.Is<BlockHeader>(h => h.Hash == header.Hash)).Returns((UInt256?)totalDifficulty);

        private SyncProgressResolver CreateProgressResolver(bool isReceiptFinished, SyncConfig syncConfig)
        {
            IBarrierSyncFeed<ReceiptsSyncBatch> receiptFeed = Substitute.For<IBarrierSyncFeed<ReceiptsSyncBatch>>();
            receiptFeed.IsFinished.Returns(isReceiptFinished);

            return new SyncProgressResolver(
                _blockTree,
                new FullStateFinder(_blockTree, _stateReader),
                syncConfig,
                Substitute.For<IBarrierSyncFeed<BodiesSyncBatch>>(),
                receiptFeed,
                Substitute.For<IBarrierSyncFeed<BlockAccessListsSyncBatch>>(),
                new SyncStatusTracker()
            );
        }
    }
}
