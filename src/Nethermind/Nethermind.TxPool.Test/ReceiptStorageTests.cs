// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Historical;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Specs;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Core.Test;

namespace Nethermind.TxPool.Test
{
    [TestFixture(true)]
    [TestFixture(false)]
    [Parallelizable(ParallelScope.All)]
    [FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
    public class ReceiptStorageTests(bool useEip2718)
    {
        private readonly bool _useEip2718 = useEip2718;
        private ISpecProvider _specProvider = null!;
        private IEthereumEcdsa _ethereumEcdsa = null!;
        private IReceiptStorage _persistentStorage = null!;
        private IReceiptFinder _receiptFinder = null!;
        private IReceiptStorage _inMemoryStorage = null!;
        private IBlockTree _blockTree = null!;
        private IBlockStore _blockStore = null!;

        [SetUp]
        public void Setup()
        {
            _specProvider = MainnetSpecProvider.Instance;
            _ethereumEcdsa = new EthereumEcdsa(_specProvider.ChainId);
            _blockTree = Build.A.BlockTree()
                .WithBlocks(Build.A.Block.TestObject)
                .TestObject;
            _blockStore = Substitute.For<IBlockStore>();
            ReceiptsRecovery receiptsRecovery = new(_ethereumEcdsa, _specProvider);
            MemColumnsDb<ReceiptsColumns> receiptsDb = new();
            _persistentStorage = new PersistentReceiptStorage(
                receiptsDb,
                TestTieredBlockDataStore.DatabaseOnly(receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)),
                _specProvider,
                receiptsRecovery,
                _blockTree,
                _blockStore,
                new ReceiptConfig()
            );
            _receiptFinder = new FullInfoReceiptFinder(_persistentStorage, receiptsRecovery, Substitute.For<IBlockFinder>());
            _inMemoryStorage = new InMemoryReceiptStorage();
        }

        [Test]
        public void should_add_and_fetch_receipt_from_in_memory_storage()
            => TestAddAndGetReceipt(_inMemoryStorage, clearSender: false);

        [Test]
        public void should_add_and_fetch_receipt_from_persistent_storage()
            => TestAddAndGetReceipt(_persistentStorage, _receiptFinder, clearSender: true);

        [Test]
        public void should_add_and_fetch_receipt_from_persistent_storage_with_eip_658()
            => TestAddAndGetReceipt(_persistentStorage, clearSender: false);

        [Test]
        public void In_memory_storage_indexes_and_removes_receipts_of_block_without_cached_hashes()
        {
            Transaction transaction = GetSignedTransaction();
            Block block = GetBlock(transaction);
            TxReceipt receipt = GetReceipt(transaction, block);
            Hash256 blockHash = block.Hash!;
            Hash256 transactionHash = transaction.Hash!;
            block.Header.Hash = null;
            transaction.Hash = null;

            _inMemoryStorage.Insert(block, receipt);
            Assert.That(_inMemoryStorage.FindBlockHash(transactionHash), Is.EqualTo(blockHash));

            _inMemoryStorage.RemoveReceipts(block);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_inMemoryStorage.FindBlockHash(transactionHash), Is.Null);
                Assert.That(_inMemoryStorage.Get(blockHash), Is.Empty);
            }
        }

        [TestCase(true, TestName = "should_not_throw_if_receiptFinder_asked_for_not_existing_receipts_by_block")]
        [TestCase(false, TestName = "should_not_throw_if_receiptFinder_asked_for_not_existing_receipts_by_hash")]
        public void should_not_throw_if_receiptFinder_asked_for_not_existing_receipts(bool byBlock)
        {
            Block block = Build.A.Block.WithNumber(0).WithTransactions(5, _specProvider).TestObject;
            TxReceipt[] receipts = byBlock ? _receiptFinder.Get(block) : _receiptFinder.Get(block.Hash!);
            Assert.That(receipts, Is.Empty);
        }

        private void TestAddAndGetReceipt(IReceiptStorage storage, IReceiptFinder? receiptFinder = null, bool clearSender = false)
        {
            receiptFinder ??= storage;

            Transaction transaction = GetSignedTransaction();
            if (clearSender)
            {
                transaction.SenderAddress = null;
            }
            Block block = GetBlock(transaction);
            _blockTree.Insert(block, BlockTreeInsertBlockOptions.SaveHeader);
            TxReceipt receipt = GetReceipt(transaction, block);
            storage.Insert(block, receipt);
            receipt = storage.Get(block)[0];
            Hash256 blockHash = storage.FindBlockHash(transaction.Hash!)!;
            Assert.That(blockHash, Is.EqualTo(block.Hash));
            TxReceipt fetchedReceipt = receiptFinder.Get(block).ForTransaction(transaction.Hash!)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(receipt.StatusCode, Is.EqualTo(fetchedReceipt.StatusCode));
                Assert.That(receipt.PostTransactionState, Is.EqualTo(fetchedReceipt.PostTransactionState));
                Assert.That(receipt.TxHash, Is.EqualTo(transaction.Hash));
            }
            if (clearSender)
            {
                Assert.That(receipt.Sender, Is.EqualTo(TestItem.AddressA));
            }
        }

        private Transaction GetSignedTransaction(Address? to = null)
            => Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

        private static TxReceipt GetReceipt(Transaction transaction, Block block)
            => Build.A.Receipt.WithState(TestItem.KeccakB)
                .WithTransactionHash(transaction.Hash)
                .WithBlockHash(block.Hash).TestObject;

        private Block GetBlock(Transaction transaction) =>
            Build.A.Block.WithNumber(1)
                .WithParent(_blockTree.Genesis!)
                .WithTransactions(transaction)
                .WithReceiptsRoot(TestItem.KeccakA).TestObject;
    }
}
