// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Init.Steps.Migrations;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.State.Repositories;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Ethereum.Steps.Migrations
{
    public class ReceiptMigrationTests
    {
        [TestCase(0, 0UL, TestName = "Receiptless_block_advances_migration_pointer")]
        [TestCase(1, ulong.MaxValue, TestName = "Truncated_legacy_receipts_leave_migration_pointer_gap")]
        public async Task Legacy_receipt_cardinality_updates_migration_pointer(
            int receiptCount,
            ulong expectedMigratedBlockNumber)
        {
            PersistentReceiptStorage source = TestPersistentReceiptStorage.Create();
            BlockTreeBuilder blockTreeBuilder = Core.Test.Builders.Build.A.BlockTree()
                .WithTransactions(source)
                .OfChainLength(2);
            IBlockTree blockTree = blockTreeBuilder.TestObject;
            Block block = blockTree.FindBlock(1)!;
            TxReceipt[] receipts = source.Get(block)[..receiptCount];

            TestMemColumnsDb<ReceiptsColumns> destinationDb = new();
            PersistentReceiptStorage destination = TestPersistentReceiptStorage.Create(destinationDb);
            destination.MigratedBlockNumber = ulong.MaxValue;
            TestReceiptStorage receiptStorage = new(LegacyReceipts(block, receipts), destination);
            TestMemColumnsDb<ReceiptsColumns> receiptColumnDb = new();
            ISyncModeSelector syncModeSelector = Substitute.For<ISyncModeSelector>();
            syncModeSelector.Current.Returns(SyncMode.WaitingForBlock);

            ReceiptMigration migration = new(
                receiptStorage,
                blockTree,
                syncModeSelector,
                blockTreeBuilder.ChainLevelInfoRepository,
                new ReceiptConfig { StoreReceipts = true, ReceiptsMigration = true },
                receiptColumnDb,
                Substitute.For<IReceiptsRecovery>(),
                LimboLogs.Instance);

            await migration.Run(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(IndexedTransactionCount(destinationDb), Is.Zero);
                Assert.That(destination.MigratedBlockNumber, Is.EqualTo(expectedMigratedBlockNumber));
            }
        }

        [Test]
        public async Task Incomplete_legacy_receipts_leave_migration_pointer_gap()
        {
            PersistentReceiptStorage source = TestPersistentReceiptStorage.Create();
            BlockTreeBuilder blockTreeBuilder = Core.Test.Builders.Build.A.BlockTree()
                .WithTransactions(source)
                .OfChainLength(3);
            IBlockTree blockTree = blockTreeBuilder.TestObject;
            Block incompleteBlock = blockTree.FindBlock(1)!;
            Block completeBlock = blockTree.FindBlock(2)!;

            TxReceipt receipt = Core.Test.Builders.Build.A.Receipt.WithTransactionHash(TestItem.KeccakA).TestObject;

            TestMemColumnsDb<ReceiptsColumns> destinationDb = new();
            PersistentReceiptStorage destination = TestPersistentReceiptStorage.Create(destinationDb);
            destination.MigratedBlockNumber = ulong.MaxValue;
            TestReceiptStorage receiptStorage = new(LegacyReceipts(incompleteBlock, [receipt, null]), destination);
            TestMemColumnsDb<ReceiptsColumns> receiptColumnDb = new();
            ISyncModeSelector syncModeSelector = Substitute.For<ISyncModeSelector>();
            syncModeSelector.Current.Returns(SyncMode.WaitingForBlock);

            ReceiptMigration migration = new(
                receiptStorage,
                blockTree,
                syncModeSelector,
                blockTreeBuilder.ChainLevelInfoRepository,
                new ReceiptConfig { StoreReceipts = true, ReceiptsMigration = true },
                receiptColumnDb,
                Substitute.For<IReceiptsRecovery>(),
                LimboLogs.Instance);

            await migration.Run(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(IndexedTransactionCount(destinationDb), Is.EqualTo(completeBlock.Transactions.Length));
                Assert.That(destination.MigratedBlockNumber, Is.EqualTo(2));
            }
        }

        [TestCase(true, false, false, 0UL, TestName = "Missing_block_body_is_skipped_without_holding_migration_pointer")]
        [TestCase(false, true, false, ulong.MaxValue, TestName = "Failed_receipt_recovery_leaves_migration_pointer_gap")]
        [TestCase(false, false, true, ulong.MaxValue, TestName = "Missing_transaction_hash_after_recovery_leaves_migration_pointer_gap")]
        public async Task Unmigrated_complete_receipts_preserve_legacy_data(
            bool missingBlockBody,
            bool recoveryFails,
            bool recoveryLeavesTransactionHashMissing,
            ulong expectedMigratedBlockNumber)
        {
            PersistentReceiptStorage source = TestPersistentReceiptStorage.Create();
            BlockTreeBuilder blockTreeBuilder = Core.Test.Builders.Build.A.BlockTree()
                .WithTransactions(source)
                .OfChainLength(2);
            IBlockTree populatedBlockTree = blockTreeBuilder.TestObject;
            Block block = populatedBlockTree.FindBlock(1)!;
            TxReceipt[] receipts = source.Get(block);
            Assert.That(receipts, Is.Not.Empty);
            if (recoveryLeavesTransactionHashMissing) receipts[0].TxHash = null;

            IBlockTree migrationBlockTree = populatedBlockTree;
            if (missingBlockBody)
            {
                migrationBlockTree = Substitute.For<IBlockTree>();
                migrationBlockTree.Head.Returns(populatedBlockTree.Head);
                migrationBlockTree.FindBlock(Arg.Any<Hash256>(), BlockTreeLookupOptions.None).Returns((Block?)null);
            }

            IReceiptsRecovery recovery = Substitute.For<IReceiptsRecovery>();
            recovery.TryRecover(Arg.Any<Block>(), Arg.Any<TxReceipt[]>(), true)
                .Returns(recoveryFails
                    ? ReceiptsRecoveryResult.Fail
                    : recoveryLeavesTransactionHashMissing
                        ? ReceiptsRecoveryResult.Skipped
                        : ReceiptsRecoveryResult.Success);
            TestMemColumnsDb<ReceiptsColumns> destinationDb = new();
            PersistentReceiptStorage destination = TestPersistentReceiptStorage.Create(destinationDb);
            destination.MigratedBlockNumber = ulong.MaxValue;
            TestReceiptStorage receiptStorage = new(LegacyReceipts(block, receipts), destination);
            ISyncModeSelector syncModeSelector = Substitute.For<ISyncModeSelector>();
            syncModeSelector.Current.Returns(SyncMode.WaitingForBlock);
            CollectingLogger logger = new();

            ReceiptMigration migration = new(
                receiptStorage,
                migrationBlockTree,
                syncModeSelector,
                blockTreeBuilder.ChainLevelInfoRepository,
                new ReceiptConfig { StoreReceipts = true, ReceiptsMigration = true },
                new TestMemColumnsDb<ReceiptsColumns>(),
                recovery,
                new OneLoggerLogManager(new ILogger(logger)));

            await migration.Run(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(IndexedTransactionCount(destinationDb), Is.Zero);
                Assert.That(destination.MigratedBlockNumber, Is.EqualTo(expectedMigratedBlockNumber));
            }

            if (missingBlockBody)
            {
                Assert.That(
                    logger.Warnings,
                    Has.Some.Contains("skipped 2 blocks with missing bodies"));
            }
            else
            {
                recovery.Received().TryRecover(Arg.Any<Block>(), Arg.Any<TxReceipt[]>(), true);
            }
        }

        [Test]
        public async Task Applies_the_index_policy_to_receipts_in_the_historical_store_without_rewriting_them([Values(0UL, 1UL, 2UL, ulong.MaxValue)] ulong txLookupLimit)
        {
            PersistentReceiptStorage source = TestPersistentReceiptStorage.Create();
            BlockTreeBuilder blockTreeBuilder = Core.Test.Builders.Build.A.BlockTree()
                .WithTransactions(source)
                .OfChainLength(3);
            IBlockTree blockTree = blockTreeBuilder.TestObject;
            Block block = blockTree.FindBlock(1)!;
            // Only the flat file store holds the receipts, so the migration reads none from the database.
            TestMemColumnsDb<ReceiptsColumns> receiptsDb = new();
            ReceiptConfig config = new() { ReceiptsMigration = true, TxLookupLimit = txLookupLimit };
            PersistentReceiptStorage flatFiles = CreateMigrationStorage(receiptsDb, blockTree, config);
            flatFiles.Insert(block, source.Get(block), ensureCanonical: false);
            flatFiles.MigratedBlockNumber = ulong.MaxValue;
            TestReceiptStorage receiptStorage = new(TestPersistentReceiptStorage.Create(), flatFiles);
            byte[] transactionIndexKey = block.Transactions[0].Hash!.BytesToArray();
            if (txLookupLimit == ulong.MaxValue) receiptsDb.GetColumnDb(ReceiptsColumns.Transactions).Set(transactionIndexKey, [1]);
            receiptsDb.GetColumnDb(ReceiptsColumns.Default).Set(transactionIndexKey, new ReceiptStorageDecoder().Encode(source.Get(block)[0], RlpBehaviors.Storage));
            Assert.That(flatFiles.FindBlockHash(block.Transactions[0].Hash!), Is.EqualTo(block.Hash));
            ISyncModeSelector syncModeSelector = Substitute.For<ISyncModeSelector>();
            syncModeSelector.Current.Returns(SyncMode.WaitingForBlock);

            ReceiptMigration migration = new(
                receiptStorage,
                blockTree,
                syncModeSelector,
                blockTreeBuilder.ChainLevelInfoRepository,
                config,
                receiptsDb,
                Substitute.For<IReceiptsRecovery>(),
                LimboLogs.Instance);

            await migration.Run(CancellationToken.None);

            bool expired = txLookupLimit is 1 or ulong.MaxValue;
            config.TxLookupLimit = 0;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(flatFiles.FindBlockHash(block.Transactions[0].Hash!), expired ? Is.Null : Is.EqualTo(block.Hash));
                Assert.That(receiptsDb.GetColumnDb(ReceiptsColumns.Transactions).Get(transactionIndexKey), expired ? Is.Null : Is.Not.Null);
                Assert.That(flatFiles.LowestIndexedTxBlockNumber, Is.EqualTo(expired ? block.Number + 1 : 0UL));
                Assert.That(receiptsDb.GetColumnDb(ReceiptsColumns.Default).Get(transactionIndexKey), Is.Null, "where old versions had the index");
            }
        }

        public enum IndexGap { None, MissingReceipts, Rewind }

        [TestCase(null, IndexGap.None, 0UL, TestName = "Forced_unlimited_migration_restores_the_index_floor_across_restarts")]
        [TestCase(null, IndexGap.MissingReceipts, 2UL, TestName = "Forced_unlimited_migration_stops_the_index_floor_at_missing_receipts")]
        [TestCase(null, IndexGap.Rewind, 5UL, TestName = "Forced_unlimited_migration_does_not_count_a_block_rewound_during_the_read")]
        [TestCase(3UL, IndexGap.None, 5UL, TestName = "Explicit_migration_below_the_index_floor_cannot_bridge_a_gap")]
        [TestCase(4UL, IndexGap.None, 0UL, TestName = "Explicit_migration_reaching_the_index_floor_restores_it")]
        public async Task Unlimited_migration_only_reports_the_contiguous_reindexed_range(ulong? end, IndexGap gap, ulong expectedFloor)
        {
            PersistentReceiptStorage source = TestPersistentReceiptStorage.Create();
            BlockTreeBuilder builder = Core.Test.Builders.Build.A.BlockTree().WithTransactions(source).OfChainLength(5);
            IBlockTree tree = builder.TestObject;
            Block first = tree.FindBlock(1)!;
            Block last = tree.FindBlock(4)!;
            TestMemColumnsDb<ReceiptsColumns> db = new();
            ReceiptConfig config = new() { ReceiptsMigration = true, ForceReceiptsMigration = true, TxLookupLimit = 0 };
            PersistentReceiptStorage storage = CreateMigrationStorage(db, tree, config);
            ((IReceiptMigrationStore)storage).DeleteTransactionIndexForMigration(last.Number, [last.Transactions[0].Hash!]);
            IReceiptMigrationStore legacy = LegacyReceipts(tree, source);
            if (gap == IndexGap.MissingReceipts) legacy.GetForMigration(first.Number, first.Hash!).Returns([]);
            if (gap == IndexGap.Rewind)
            {
                TxReceipt[] receipts = source.Get(last);
                legacy.GetForMigration(last.Number, last.Hash!).Returns(_ =>
                {
                    tree.TryRewindHead(last.ParentHash!);
                    return receipts;
                });
            }
            ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
            selector.Current.Returns(SyncMode.WaitingForBlock);
            ReceiptMigration migration = new(new TestReceiptStorage(legacy, storage), tree, selector, builder.ChainLevelInfoRepository,
                config, db, Substitute.For<IReceiptsRecovery>(), LimboLogs.Instance);

            if (end.HasValue)
            {
                await migration.Run(0, end.Value);
                await migration._migrationTask!;
            }
            else
            {
                await migration.Run(CancellationToken.None);
            }

            PersistentReceiptStorage reopened = CreateMigrationStorage(db, tree, config);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reopened.FindBlockHash(first.Transactions[0].Hash!), gap == IndexGap.MissingReceipts ? Is.Null : Is.EqualTo(first.Hash));
                if (gap == IndexGap.Rewind) Assert.That(tree.IsMainChain(last.Header), Is.False);
                else Assert.That(reopened.FindBlockHash(last.Transactions[0].Hash!), end == 3 ? Is.Null : Is.EqualTo(last.Hash));
                Assert.That(storage.LowestIndexedTxBlockNumber, Is.EqualTo(expectedFloor));
                Assert.That(reopened.LowestIndexedTxBlockNumber, Is.EqualTo(expectedFloor));
            }
        }

        [Test]
        public async Task Migration_keeps_a_transaction_moved_to_a_new_block_during_the_receipt_read([Values(0UL, 1UL)] ulong limit)
        {
            PersistentReceiptStorage source = TestPersistentReceiptStorage.Create();
            BlockTreeBuilder builder = Core.Test.Builders.Build.A.BlockTree().WithTransactions(source).OfChainLength(2);
            IBlockTree tree = builder.TestObject;
            Block original = tree.FindBlock(1)!;
            Block sibling = Core.Test.Builders.Build.A.Block.WithParent(tree.FindBlock(0)!).WithExtraData([0xBB]).TestObject;
            Transaction moved = original.Transactions[0];
            Block replacement = Core.Test.Builders.Build.A.Block.WithParent(sibling).WithTransactions(moved).TestObject;
            TestMemColumnsDb<ReceiptsColumns> db = new();
            ReceiptConfig config = new() { ReceiptsMigration = true, TxLookupLimit = limit, CompactTxIndex = false };
            PersistentReceiptStorage storage = CreateMigrationStorage(db, tree, config);
            TxReceipt[] receipts = source.Get(original);
            IReceiptMigrationStore legacy = Substitute.For<IReceiptMigrationStore>();
            Hash256? beforeResume = null;
            legacy.GetForMigration(original.Number, original.Hash!).Returns(_ =>
            {
                tree.SuggestBlock(sibling);
                tree.SuggestBlock(replacement);
                tree.TryUpdateMainChain(replacement.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [sibling, replacement]);
                beforeResume = storage.FindBlockHash(moved.Hash!);
                return receipts;
            });
            ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
            selector.Current.Returns(SyncMode.WaitingForBlock);
            ReceiptMigration migration = new(new TestReceiptStorage(legacy, storage), tree, selector, builder.ChainLevelInfoRepository,
                config, db, Substitute.For<IReceiptsRecovery>(), LimboLogs.Instance);

            await migration.Run(1, 1);
            await migration._migrationTask!;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(beforeResume, Is.EqualTo(replacement.Hash), "reorg indexed the transaction");
                Assert.That(storage.FindBlockHash(moved.Hash!), Is.EqualTo(replacement.Hash), "after migration");
                Assert.That(CreateMigrationStorage(db, tree, config).FindBlockHash(moved.Hash!), Is.EqualTo(replacement.Hash), "after restart");
            }
        }

        private static PersistentReceiptStorage CreateMigrationStorage(IColumnsDb<ReceiptsColumns> db, IBlockTree tree, ReceiptConfig config) =>
            new(db, TestTieredBlockDataStore.DatabaseOnly(db.GetColumnDb(ReceiptsColumns.Blocks)), MainnetSpecProvider.Instance,
                Substitute.For<IReceiptsRecovery>(), tree, Substitute.For<IBlockStore>(), config);

        [TestCase(null, 0UL, false, false, false, false)] // No change to migrate
        [TestCase(5UL, 5UL, false, false, false, true)] // Explicit command and partially migrated
        [TestCase(null, 5UL, true, false, false, true)] // Partially migrated
        [TestCase(5UL, 0UL, false, false, false, true)] // Explicit command
        [TestCase(null, 0UL, true, false, false, true)] // Force reset
        [TestCase(null, 0UL, false, false, true, true)] // Encoding mismatch
        [TestCase(null, 0UL, false, true, false, true)] // Encoding mismatch
        [TestCase(null, 0UL, false, true, true, false)] // Encoding match
        public async Task RunMigration(ulong? commandStartBlockNumber, ulong currentMigratedBlockNumber, bool forceReset, bool receiptIsCompact, bool useCompactEncoding, bool wasMigrated)
        {
            int chainLength = 10;
            IReceiptConfig receiptConfig = new ReceiptConfig()
            {
                ForceReceiptsMigration = forceReset,
                StoreReceipts = true,
                ReceiptsMigration = true,
                CompactReceiptStore = useCompactEncoding
            };

            PersistentReceiptStorage source = TestPersistentReceiptStorage.Create();
            BlockTreeBuilder blockTreeBuilder = Core.Test.Builders.Build.A.BlockTree()
                .WithTransactions(source)
                .OfChainLength(chainLength);
            IBlockTree blockTree = blockTreeBuilder.TestObject;
            IChainLevelInfoRepository chainLevelInfoRepository = blockTreeBuilder.ChainLevelInfoRepository;

            TestMemColumnsDb<ReceiptsColumns> destinationDb = new();
            PersistentReceiptStorage destination = TestPersistentReceiptStorage.Create(destinationDb);
            destination.MigratedBlockNumber = currentMigratedBlockNumber;
            TestReceiptStorage receiptStorage = new(LegacyReceipts(blockTree, source), destination);
            ReceiptArrayStorageDecoder receiptArrayStorageDecoder = new(receiptIsCompact);

            ISyncModeSelector syncModeSelector = Substitute.For<ISyncModeSelector>();
            syncModeSelector.Current.Returns(SyncMode.WaitingForBlock);

            TestMemColumnsDb<ReceiptsColumns> receiptColumnDb = new();
            TestMemDb blocksDb = (TestMemDb)receiptColumnDb.GetColumnDb(ReceiptsColumns.Blocks);
            TestMemDb txDb = (TestMemDb)receiptColumnDb.GetColumnDb(ReceiptsColumns.Transactions);
            TestMemDb defaultDb = (TestMemDb)receiptColumnDb.GetColumnDb(ReceiptsColumns.Default);

            // Put the last block receipt encoding. The blocks after it have no transactions.
            Block lastBlock = blockTree.FindBlock((ulong)(chainLength - 3))!;
            TxReceipt[] receipts = source.Get(lastBlock);
            using (ArrayPoolSpan<byte> encodedReceipts = receiptArrayStorageDecoder.EncodeToArrayPoolSpan(receipts, RlpBehaviors.Storage))
            {
                ((IKeyValueStoreWithBatching)blocksDb).PutSpan(Bytes.Concat(lastBlock.Number.ToBigEndianByteArray(), lastBlock.Hash!.BytesToArray()).AsSpan(), encodedReceipts);
            }

            ReceiptMigration migration = new(
                receiptStorage,
                blockTree,
                syncModeSelector,
                chainLevelInfoRepository,
                receiptConfig,
                receiptColumnDb,
                Substitute.For<IReceiptsRecovery>(),
                LimboLogs.Instance
            );

            if (commandStartBlockNumber.HasValue)
            {
                _ = migration.Run(0, commandStartBlockNumber.Value);
                await migration._migrationTask!;
            }
            else
            {
                await migration.Run(CancellationToken.None);
                Assert.That(() => destination.MigratedBlockNumber, Is.InRange(0, 1).After(1000, 10));
            }

            if (wasMigrated)
            {
                int blockNum = commandStartBlockNumber.HasValue ? (int)commandStartBlockNumber.Value : (chainLength - 1);
                Block?[] migratedBlocks = Enumerable.Range(1, blockNum)
                    .Select(blockNumber => blockTree.FindBlock((ulong)blockNumber))
                    .ToArray();
                int txCount = migratedBlocks.Sum(block => block!.Transactions.Length);
                int receiptBlockCount = migratedBlocks.Count(block => block!.Transactions.Length > 0);
                defaultDb.KeyWasWritten((item => item.Item2 is null), txCount);
                ((TestMemDb)receiptColumnDb.GetColumnDb(ReceiptsColumns.Blocks)).KeyWasRemoved((_ => true), receiptBlockCount);
                Assert.That(IndexedTransactionCount(destinationDb), Is.EqualTo(txCount));
            }
            else
            {
                txDb.KeyWasWritten((item => item.Item2 is null), 0);
            }
        }

        [Test]
        public async Task Checks_the_encoding_of_receipts_in_the_database_without_visiting_the_blocks_above_them([Values] bool anyInDatabase, [Values] bool sameEncoding, [Values] bool legacyAtHead)
        {
            const ulong storedNumber = 1;
            PersistentReceiptStorage stored = TestPersistentReceiptStorage.Create();
            BlockTreeBuilder blockTreeBuilder = Core.Test.Builders.Build.A.BlockTree().WithTransactions(stored).OfChainLength(20);
            IBlockTree blockTree = blockTreeBuilder.TestObject;
            Block block = blockTree.FindBlock(storedNumber)!;
            TestMemColumnsDb<ReceiptsColumns> receiptColumnDb = new();
            IReceiptMigrationStore migrationStore = Substitute.For<IReceiptMigrationStore>();
            migrationStore.MigratedBlockNumber.Returns(0UL);
            migrationStore.GetForMigration(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns([]);
            if (anyInDatabase)
            {
                migrationStore.GetForMigration(block.Number, block.Hash!).Returns(stored.Get(block));
                using ArrayPoolSpan<byte> encoded = new ReceiptArrayStorageDecoder(sameEncoding).EncodeToArrayPoolSpan(stored.Get(block), RlpBehaviors.Storage);
                receiptColumnDb.GetColumnDb(ReceiptsColumns.Blocks).PutSpan(Bytes.Concat(block.Number.ToBigEndianByteArray(), block.Hash!.BytesToArray()), encoded);
            }

            if (legacyAtHead)
            {
                Block head = blockTree.FindBlock(blockTree.Head!.Number)!;
                migrationStore.GetForMigration(head.Number, head.Hash!).Returns(stored.Get(head));
                using ArrayPoolSpan<byte> encoded = new ReceiptArrayStorageDecoder(compactEncoding: false).EncodeToArrayPoolSpan(stored.Get(head), RlpBehaviors.Storage);
                receiptColumnDb.GetColumnDb(ReceiptsColumns.Blocks).PutSpan(head.Hash!.Bytes, encoded);
            }

            IChainLevelInfoRepository chainLevels = Substitute.For<IChainLevelInfoRepository>();
            chainLevels.LoadLevel(Arg.Any<ulong>()).Returns(call => blockTreeBuilder.ChainLevelInfoRepository.LoadLevel(call.Arg<ulong>()));
            ISyncModeSelector syncModeSelector = Substitute.For<ISyncModeSelector>();
            syncModeSelector.Current.Returns(SyncMode.WaitingForBlock);
            ReceiptMigration migration = new(
                migrationStore,
                blockTree,
                syncModeSelector,
                chainLevels,
                new ReceiptConfig { StoreReceipts = true, ReceiptsMigration = true, CompactReceiptStore = true },
                receiptColumnDb,
                Substitute.For<IReceiptsRecovery>(),
                LimboLogs.Instance);

            await migration.Run(CancellationToken.None);

            bool migrates = legacyAtHead || (anyInDatabase && !sameEncoding);
            migrationStore.Received(migrates ? 1 : 0).MigratedBlockNumber = ulong.MaxValue;
            // A migration visits every block.
            if (!migrates) chainLevels.Received(anyInDatabase ? 1 : 0).LoadLevel(Arg.Any<ulong>());
        }

        public enum PostShrinkMigrationScenario
        {
            ExplicitAfterRewind,
            AutomaticAfterRewind,
            AutomaticAfterUnprocessedShorterReorg
        }

        [Test]
        public async Task ReceiptMigration_after_canonical_shrink_does_not_mark_non_canonical_levels(
            [Values] PostShrinkMigrationScenario scenario)
        {
            const ulong rewindHeight = 5;
            const ulong unmarkedCanonicalHeight = 3;
            const ulong tipHeight = 10;

            PersistentReceiptStorage source = TestPersistentReceiptStorage.Create();
            BlockTreeBuilder blockTreeBuilder = Core.Test.Builders.Build.A.BlockTree()
                .WithTransactions(source)
                .OfChainLength((int)tipHeight + 1);
            IBlockTree blockTree = blockTreeBuilder.TestObject;
            IChainLevelInfoRepository chainLevelInfoRepository = blockTreeBuilder.ChainLevelInfoRepository;

            Block rewindTarget = blockTree.FindBlock(rewindHeight)!;
            Block unmarkedBlock = blockTree.FindBlock(unmarkedCanonicalHeight)!;
            Block rewound8 = blockTree.FindBlock(8)!;
            Block rewoundTip = blockTree.FindBlock(tipHeight)!;
            int canonicalTxCountUpToRewind = Enumerable.Range(1, (int)rewindHeight)
                .Sum(number => blockTree.FindBlock((ulong)number)!.Transactions.Length);

            // Simulate an ancient canonical level below head whose HasBlockOnMainChain flag was not yet set.
            ChainLevelInfo levelBelowHead = chainLevelInfoRepository.LoadLevel(unmarkedCanonicalHeight)!;
            chainLevelInfoRepository.PersistLevel(unmarkedCanonicalHeight, new ChainLevelInfo(false, levelBelowHead.BlockInfos));

            Block parentForNextFcu;
            if (scenario == PostShrinkMigrationScenario.AutomaticAfterUnprocessedShorterReorg)
            {
                // Unprocessed shorter reorg (BlockDownloader path) clears (6, 10] and clamps the mark to 6
                // while leaving Head parked at the now non-canonical block 10.
                Block shorterBranchTip = Core.Test.Builders.Build.A.Block
                    .WithNumber(rewindHeight + 1)
                    .WithParent(rewindTarget)
                    .WithExtraData([0xAA])
                    .TestObject;
                blockTree.SuggestBlock(shorterBranchTip);
                Assert.That(blockTree.TryUpdateMainChain(shorterBranchTip.Header, wereProcessed: false, forceUpdateHeadBlock: false, preloadedBlocks: [shorterBranchTip]), Is.True);
                parentForNextFcu = shorterBranchTip;
            }
            else
            {
                Assert.That(blockTree.TryRewindHead(rewindTarget.Hash!), Is.True);
                parentForNextFcu = rewindTarget;
            }

            TestMemColumnsDb<ReceiptsColumns> destinationDb = new();
            PersistentReceiptStorage destination = TestPersistentReceiptStorage.Create(destinationDb);
            destination.MigratedBlockNumber = tipHeight + 1;
            TestReceiptStorage receiptStorage = new(LegacyReceipts(blockTree, source), destination);
            TestMemColumnsDb<ReceiptsColumns> receiptColumnDb = new();
            IKeyValueStoreWithBatching blocksDb = (TestMemDb)receiptColumnDb.GetColumnDb(ReceiptsColumns.Blocks);
            ReceiptConfig receiptConfig = new() { StoreReceipts = true, ReceiptsMigration = true };
            ReceiptArrayStorageDecoder decoder = new(receiptConfig.CompactReceiptStore);
            foreach (Block seeded in new[] { rewindTarget, rewoundTip })
            {
                using ArrayPoolSpan<byte> encoded = decoder.EncodeToArrayPoolSpan(source.Get(seeded), RlpBehaviors.Storage);
                blocksDb.PutSpan(Bytes.Concat(seeded.Number.ToBigEndianByteArray(), seeded.Hash!.BytesToArray()).AsSpan(), encoded);
            }

            ISyncModeSelector syncModeSelector = Substitute.For<ISyncModeSelector>();
            syncModeSelector.Current.Returns(SyncMode.WaitingForBlock);

            ReceiptMigration migration = new(
                receiptStorage,
                blockTree,
                syncModeSelector,
                chainLevelInfoRepository,
                receiptConfig,
                receiptColumnDb,
                Substitute.For<IReceiptsRecovery>(),
                LimboLogs.Instance);

            if (scenario == PostShrinkMigrationScenario.ExplicitAfterRewind)
            {
                _ = await migration.Run(0, tipHeight);
                await migration._migrationTask!;
            }
            else
            {
                await migration.Run(CancellationToken.None);
            }

            using (Assert.EnterMultipleScope())
            {
                if (scenario == PostShrinkMigrationScenario.AutomaticAfterUnprocessedShorterReorg)
                {
                    Assert.That(chainLevelInfoRepository.LoadLevel(unmarkedCanonicalHeight)!.HasBlockOnMainChain, Is.False, "unmarked level must not be guessed while head is non-canonical");
                    Assert.That(IndexedTransactionCount(destinationDb), Is.EqualTo(canonicalTxCountUpToRewind - unmarkedBlock.Transactions.Length), "unmarked level is deferred until head is canonical");
                    Assert.That(destination.MigratedBlockNumber, Is.EqualTo(tipHeight + 1), "skipped unmarked levels below non-canonical head must hold the migration pointer");
                }
                else
                {
                    Assert.That(chainLevelInfoRepository.LoadLevel(unmarkedCanonicalHeight)!.HasBlockOnMainChain, Is.True, "unmarked level at or below canonical head must still be repaired");
                    Assert.That(IndexedTransactionCount(destinationDb), Is.EqualTo(canonicalTxCountUpToRewind), "only canonical blocks must be migrated");
                    if (scenario == PostShrinkMigrationScenario.AutomaticAfterRewind)
                    {
                        Assert.That(destination.MigratedBlockNumber, Is.Zero, "rewound levels above canonical head must not hold the migration pointer");
                    }
                }

                Assert.That(blockTree.IsMainChain(rewound8.Header), Is.False, "migration must not mark non-canonical level 8 canonical");
                Assert.That(blockTree.IsMainChain(rewoundTip.Header), Is.False, "migration must not mark non-canonical tip canonical");
            }

            Block nextBlock = Core.Test.Builders.Build.A.Block
                .WithNumber(parentForNextFcu.Number + 1)
                .WithParent(parentForNextFcu)
                .WithExtraData([0xBB])
                .TestObject;
            blockTree.SuggestBlock(nextBlock);
            Assert.That(blockTree.TryUpdateMainChain(nextBlock.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [nextBlock]), Is.True);

            if (scenario == PostShrinkMigrationScenario.AutomaticAfterUnprocessedShorterReorg)
            {
                await migration.Run(CancellationToken.None);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(blockTree.Head!.Hash, Is.EqualTo(nextBlock.Hash));
                Assert.That(blockTree.IsMainChain(nextBlock.Header), Is.True);
                Assert.That(blockTree.IsMainChain(rewound8.Header), Is.False, "level 8 must not remain canonical after forced FCU");
                Assert.That(blockTree.FindCanonicalBlockInfo(8), Is.Null);
                Assert.That(blockTree.FindCanonicalBlockInfo(tipHeight), Is.Null);
                Assert.That(chainLevelInfoRepository.LoadLevel(unmarkedCanonicalHeight)!.HasBlockOnMainChain, Is.True, "deferred unmarked canonical level must be repaired once head is canonical");
                Assert.That(IndexedTransactionCount(destinationDb), Is.EqualTo(canonicalTxCountUpToRewind), "deferred canonical block receipts must be migrated once head is canonical");
                if (scenario != PostShrinkMigrationScenario.ExplicitAfterRewind)
                {
                    Assert.That(destination.MigratedBlockNumber, Is.Zero);
                }
            }
        }

        [Test]
        public async Task Failed_explicit_migration_is_logged_and_does_not_fail_the_next_run()
        {
            IChainLevelInfoRepository chainLevelInfoRepository = Substitute.For<IChainLevelInfoRepository>();
            chainLevelInfoRepository.LoadLevel(Arg.Any<ulong>()).Returns(_ => throw new InvalidOperationException("Test failure"));
            ISyncModeSelector syncModeSelector = Substitute.For<ISyncModeSelector>();
            syncModeSelector.Current.Returns(SyncMode.WaitingForBlock);
            CollectingLogger logger = new();

            ReceiptMigration migration = CreateExplicitMigration(chainLevelInfoRepository, syncModeSelector, new OneLoggerLogManager(new ILogger(logger)));

            await migration.Run(0, 1);
            await Task.WhenAny(migration._migrationTask!);
            await migration.Run(0, 1);
            await migration._migrationTask!;

            Assert.That(logger.Errors, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task Replacing_a_waiting_explicit_migration_joins_it_without_logging_an_error([Values] bool waitHonoursCancellation)
        {
            TaskCompletionSource<CancellationToken> firstToken = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource finishFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
            selector.WaitUntilMode(Arg.Any<Func<SyncMode, bool>>(), Arg.Any<CancellationToken>()).Returns(call =>
                !firstToken.TrySetResult(call.Arg<CancellationToken>()) ? Task.CompletedTask
                : waitHonoursCancellation ? Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>())
                : finishFirst.Task);
            IChainLevelInfoRepository levels = Substitute.For<IChainLevelInfoRepository>();
            CollectingLogger logger = new();
            ReceiptMigration migration = CreateExplicitMigration(levels, selector, new OneLoggerLogManager(new ILogger(logger)));

            await migration.Run(1, 1);
            await firstToken.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Task<bool> second = migration.Run(2, 2);
            if (!waitHonoursCancellation)
            {
                Assert.That(second.IsCompleted, Is.False);
                finishFirst.SetResult();
            }

            await second.WaitAsync(TimeSpan.FromSeconds(10));
            await migration._migrationTask!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(logger.Errors, Is.Empty);
            levels.Received(1).LoadLevel(2);
        }

        [Test]
        public async Task Overlapping_explicit_migrations_join_the_previous_run_before_replacing_it()
        {
            TaskCompletionSource<CancellationToken> firstToken = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource finishFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
            selector.WaitUntilMode(Arg.Any<Func<SyncMode, bool>>(), Arg.Any<CancellationToken>()).Returns(call =>
                firstToken.TrySetResult(call.Arg<CancellationToken>()) ? finishFirst.Task : Task.CompletedTask);
            IChainLevelInfoRepository levels = Substitute.For<IChainLevelInfoRepository>();
            ReceiptMigration migration = CreateExplicitMigration(levels, selector, LimboLogs.Instance);
            await migration.Run(1, 1);
            Task first = migration._migrationTask!;
            CancellationToken token = await firstToken.Task.WaitAsync(TimeSpan.FromSeconds(10));

            TaskCompletionSource cancelling = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim resumeCancellation = new();
            using CancellationTokenRegistration registration = token.Register(() =>
            {
                cancelling.SetResult();
                resumeCancellation.Wait(TimeSpan.FromSeconds(10));
            });

            Task<bool> second = Task.Run(() => migration.Run(2, 2));
            Task<bool> third;
            try
            {
                await cancelling.Task.WaitAsync(TimeSpan.FromSeconds(10));
                finishFirst.SetResult();
                await first.WaitAsync(TimeSpan.FromSeconds(10));

                third = migration.Run(3, 3);
                Assert.That(third.IsCompleted, Is.False);
            }
            finally
            {
                finishFirst.TrySetResult();
                resumeCancellation.Set();
            }

            await Task.WhenAll(second, third).WaitAsync(TimeSpan.FromSeconds(10));
            await migration._migrationTask!.WaitAsync(TimeSpan.FromSeconds(10));
            levels.Received(1).LoadLevel(3);
        }

        private static ReceiptMigration CreateExplicitMigration(IChainLevelInfoRepository levels, ISyncModeSelector selector, ILogManager logManager) =>
            new(new TestReceiptStorage(TestPersistentReceiptStorage.Create(), TestPersistentReceiptStorage.Create()),
                Substitute.For<IBlockTree>(),
                selector,
                levels,
                new ReceiptConfig { StoreReceipts = true, ReceiptsMigration = true },
                new TestMemColumnsDb<ReceiptsColumns>(),
                Substitute.For<IReceiptsRecovery>(),
                logManager);

        [TestCaseSource(nameof(PointerTrackerScenarios))]
        public void MigrationPointerTracker_advances_pointer_only_across_contiguously_completed_blocks(
            ulong to, ulong[] completionOrder, ulong[] expectedPointerAfterEachCompletion)
        {
            PersistentReceiptStorage receiptStorage = TestPersistentReceiptStorage.Create();
            receiptStorage.MigratedBlockNumber = to + 1;
            ReceiptMigration.MigrationPointerTracker tracker = new(receiptStorage, to);

            for (int i = 0; i < completionOrder.Length; i++)
            {
                tracker.ReportCompleted(completionOrder[i]);
                Assert.That(receiptStorage.MigratedBlockNumber, Is.EqualTo(expectedPointerAfterEachCompletion[i]),
                    $"pointer after completing block {completionOrder[i]}");
            }
        }

        private static IEnumerable<TestCaseData> PointerTrackerScenarios()
        {
            yield return new TestCaseData(3UL, new ulong[] { 3UL, 2UL, 1UL, 0UL }, new ulong[] { 3UL, 2UL, 1UL, 0UL })
                .SetName("DescendingCompletionAdvancesOneByOne");
            yield return new TestCaseData(10UL, new ulong[] { 10UL, 9UL, 7UL, 8UL }, new ulong[] { 10UL, 9UL, 9UL, 7UL })
                .SetName("GapHoldsPointerUntilFilledThenJumps");
            yield return new TestCaseData(3UL, new ulong[] { 0UL, 1UL, 2UL, 3UL }, new ulong[] { 4UL, 4UL, 4UL, 0UL })
                .SetName("UnfinishedHighestBlockHoldsPointerUntilItCompletes");
        }

        [TestCaseSource(nameof(IncompletePointerTrackerScenarios))]
        public void MigrationPointerTracker_does_not_advance_across_incomplete_blocks(
            ulong to, MigrationReport[] reports, ulong expectedPointer)
        {
            PersistentReceiptStorage receiptStorage = TestPersistentReceiptStorage.Create();
            receiptStorage.MigratedBlockNumber = to + 1;
            ReceiptMigration.MigrationPointerTracker tracker = new(receiptStorage, to);

            foreach (MigrationReport report in reports)
            {
                if (report.IsComplete)
                {
                    tracker.ReportCompleted(report.BlockNumber);
                }
                else
                {
                    tracker.ReportIncomplete(report.BlockNumber);
                }
            }

            Assert.That(receiptStorage.MigratedBlockNumber, Is.EqualTo(expectedPointer));
        }

        private static IEnumerable<TestCaseData> IncompletePointerTrackerScenarios()
        {
            yield return new TestCaseData(5UL,
                new[] { Complete(4), Complete(3), Incomplete(5), Complete(2) },
                6UL).SetName("HigherIncompleteDiscardsEarlierLowerCompletions");
            yield return new TestCaseData(5UL,
                new[] { Complete(5), Incomplete(4), Complete(3), Complete(2) },
                5UL).SetName("LowerCompletionsAfterIncompleteDoNotAdvancePointer");
            yield return new TestCaseData(5UL,
                new[] { Complete(5), Complete(4), Incomplete(2), Incomplete(3), Complete(1), Complete(0) },
                4UL).SetName("HighestOfMultipleIncompleteBlocksHoldsPointer");
        }

        private static MigrationReport Complete(ulong blockNumber) => new(blockNumber, true);

        private static MigrationReport Incomplete(ulong blockNumber) => new(blockNumber, false);

        public readonly record struct MigrationReport(ulong BlockNumber, bool IsComplete);

        private sealed class CollectingLogger : InterfaceLogger
        {
            public List<string> Warnings { get; } = [];
            public List<string> Errors { get; } = [];

            public void Info(string text) { }
            public void Warn(string text) => Warnings.Add(text);
            public void Debug(string text) { }
            public void Trace(string text) { }
            public void Error(string text, Exception? ex = null) => Errors.Add(text);
            public bool IsInfo => false;
            public bool IsWarn => true;
            public bool IsDebug => false;
            public bool IsTrace => false;
            public bool IsError => true;
        }

        /// <summary>A store whose only receipts are <paramref name="receipts"/>, which may be in a form that a real store does not accept.</summary>
        private static IReceiptMigrationStore LegacyReceipts(Block block, TxReceipt?[] receipts)
        {
            IReceiptMigrationStore store = Substitute.For<IReceiptMigrationStore>();
            store.GetForMigration(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns([]);
            store.GetForMigration(block.Number, block.Hash!).Returns(receipts);
            return store;
        }

        /// <summary>A store with the receipts of <paramref name="source"/>, complete as the legacy encoding stored them.</summary>
        private static IReceiptMigrationStore LegacyReceipts(IBlockTree blockTree, IReceiptStorage source)
        {
            IReceiptMigrationStore store = Substitute.For<IReceiptMigrationStore>();
            store.GetForMigration(Arg.Any<ulong>(), Arg.Any<Hash256>())
                .Returns(call => source.Get(blockTree.FindBlock(call.Arg<Hash256>(), BlockTreeLookupOptions.None)!));
            return store;
        }

        private static int IndexedTransactionCount(IColumnsDb<ReceiptsColumns> receiptsDb) =>
            receiptsDb.GetColumnDb(ReceiptsColumns.Transactions).GetAllKeys().Count();

        private class TestReceiptStorage(IReceiptMigrationStore inStorage, IReceiptMigrationStore outStorage) : IReceiptMigrationStore
        {
            public Hash256? FindBlockHash(Hash256 txHash) => inStorage.FindBlockHash(txHash);

            public ulong LowestIndexedTxBlockNumber => outStorage.LowestIndexedTxBlockNumber;

            public bool InsertForMigration(Block block, TxReceipt[] receipts) => outStorage.InsertForMigration(block, receipts);

            public void RecordReindexedRange(ulong from, ulong previousFloor) => outStorage.RecordReindexedRange(from, previousFloor);

            public void DeleteTransactionIndexForMigration(ulong blockNumber, ReadOnlySpan<Hash256> transactionHashes) => outStorage.DeleteTransactionIndexForMigration(blockNumber, transactionHashes);

            public TxReceipt?[] GetForMigration(ulong blockNumber, Hash256 blockHash) => inStorage.GetForMigration(blockNumber, blockHash);

            public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true) => inStorage.Get(block, recover, recoverSender);

            public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => inStorage.Get(blockHash, recover);

            public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator) => inStorage.TryGetReceiptsIterator(blockNumber, blockHash, out iterator);

            public void Insert(Block block, TxReceipt[]? txReceipts, IReleaseSpec spec, bool ensureCanonical, WriteFlags writeFlags, ulong? lastBlockNumber) => outStorage.Insert(block, txReceipts, spec, ensureCanonical, writeFlags, lastBlockNumber);
            public void Insert(Block block, TxReceipt[]? txReceipts, bool ensureCanonical, WriteFlags writeFlags, ulong? lastBlockNumber) => outStorage.Insert(block, txReceipts, ensureCanonical, writeFlags, lastBlockNumber);

            public ulong MigratedBlockNumber
            {
                get => outStorage.MigratedBlockNumber;
                set => outStorage.MigratedBlockNumber = value;
            }

            public bool HasBlock(ulong blockNumber, Hash256 hash) => outStorage.HasBlock(blockNumber, hash);
            public void Flush() => outStorage.Flush();

            public bool EnsureCanonical(Block block) => outStorage.EnsureCanonical(block);

            public void RemoveReceipts(Block block)
            {
            }

#pragma warning disable CS0067
            public event EventHandler<BlockReplacementEventArgs>? NewCanonicalReceipts;
            public event EventHandler<ReceiptsEventArgs>? ReceiptsInserted;
#pragma warning restore CS0067
        }
    }
}
