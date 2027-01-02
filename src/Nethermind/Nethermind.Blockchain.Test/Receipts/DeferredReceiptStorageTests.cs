// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Receipts;

[TestFixture(true)]
[TestFixture(false)]
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class DeferredReceiptStorageTests(bool useCompactReceipts)
{
    private readonly TestSpecProvider _specProvider = new(Byzantium.Instance);
    private TestMemColumnsDb<ReceiptsColumns> _receiptsDb = null!;
    private ReceiptsRecovery _receiptsRecovery = null!;
    private IBlockTree _blockTree = null!;
    private IBlockStore _blockStore = null!;
    private ReceiptConfig _receiptConfig = null!;
    private ReceiptArrayStorageDecoder _decoder = null!;
    private StatePersistenceBarrier _barrier = null!;
    private DeferredBlockDataWriter _writer = null!;
    private PersistentReceiptStorage _storage = null!;
    private ILogManager _logManager = null!;
    private InterfaceLogger _logger = null!;

    [SetUp]
    public void SetUp()
    {
        EthereumEcdsa ethereumEcdsa = new(_specProvider.ChainId);
        _receiptConfig = new ReceiptConfig();
        _receiptsRecovery = new(ethereumEcdsa, _specProvider);
        _receiptsDb = new TestMemColumnsDb<ReceiptsColumns>();
        _blockTree = Substitute.For<IBlockTree>();
        _blockStore = Substitute.For<IBlockStore>();
        _decoder = new ReceiptArrayStorageDecoder(useCompactReceipts);
        _barrier = new StatePersistenceBarrier();
        _writer = DeferredWriteTestHelpers.ManualWriter(_barrier);
        _logger = Substitute.For<InterfaceLogger>();
        _logger.IsWarn.Returns(true);
        ILogger logger = new(_logger);
        _logManager = Substitute.For<ILogManager>();
        _logManager.GetClassLogger<PersistentReceiptStorage>().Returns(logger);
        _storage = CreateStorage(_writer, _barrier);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _writer.DisposeAsync();
        _receiptsDb.Dispose();
    }

    private PersistentReceiptStorage CreateStorage(DeferredBlockDataWriter? writer, IStatePersistenceBarrier? barrier = null) =>
        new(_receiptsDb, TestTieredBlockDataStore.DatabaseOnly(_receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)), _specProvider, _receiptsRecovery, _blockTree, _blockStore, _receiptConfig, _decoder, writer, barrier, _logManager)
        { MigratedBlockNumber = 0 };

    // Receipts as read by a fresh store over the same database - durable state independent of any overlay.
    private TxReceipt[] DurableReceipts(Block block) => CreateStorage(null).Get(block);

    private (Block block, TxReceipt[] receipts) PrepareBlock()
    {
        Block block = Build.A.Block
            .WithNumber(1)
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject)
            .WithReceiptsRoot(TestItem.KeccakA)
            .TestObject;

        _blockTree.FindBlock(block.Hash!).Returns(block);
        _blockTree.FindBlockHash(block.Number).Returns(block.Hash);
        _blockTree.FindBestSuggestedHeader().Returns(block.Header);

        TxReceipt[] receipts = [Build.A.Receipt.WithCalculatedBloom().TestObject];
        return (block, receipts);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Container_disposal_drains_queued_receipts_before_closing_their_database()
    {
        using TempPath path = TempPath.GetTempDirectory();
        (Block block, TxReceipt[] receipts) = PrepareBlock();

        await using (IContainer container = CreateContainer())
        {
            IReceiptStorage storage = container.Resolve<IReceiptStorage>();
            DisposalSignal disposal = container.Resolve<DisposalSignal>();
            // The synchronizer resolves the receipts database under this service, after the writer was created.
            container.ResolveKeyed<ITunableDb>(DbNames.Receipts);

            // Disposed after everything resolved later, so the insert is still queued when the disposal reaches the writer.
            container.Resolve<IDeferredBlockDataWriter>().Enqueue(disposal.Started.Wait);
            storage.InsertDeferred(block, receipts, _specProvider.GetSpec(block.Header));
        }

        await using IContainer restarted = CreateContainer();
        Assert.That(restarted.Resolve<IReceiptStorage>().Get(block), Has.Length.EqualTo(receipts.Length));

        IContainer CreateContainer() => new ContainerBuilder()
            .AddModule(new TestNethermindModule(
                new InitConfig { BaseDbPath = path.Path },
                new ReceiptConfig { CompactReceiptStore = useCompactReceipts }))
            .AddSingleton<IDbFactory, RocksDbFactory>()
            .AddSingleton<DisposalSignal>()
            .Build();
    }

    private sealed class DisposalSignal : IDisposable
    {
        public ManualResetEventSlim Started { get; } = new();

        public void Dispose() => Started.Set();
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deferred_insert_is_visible_before_flush()
    {
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        receipts[0].TxHash = block.Transactions[0].Hash;
        _storage.InsertDeferred(block, receipts, _specProvider.GetSpec(block.Header));

        // Kill the LRU so only the pending overlay can serve.
        _storage.ClearCache();

        TxReceipt? pending;
        int txIndex;
        int logIndexStart;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.HasBlock(block.Number, block.Hash!), Is.True);
            Assert.That(_storage.TryGetReceipt(new ReceiptRecoveryBlock(block), block.Transactions[0].Hash!, out pending, out txIndex, out logIndexStart), Is.True);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending, Is.SameAs(receipts[0]));
            Assert.That(txIndex, Is.Zero);
            Assert.That(logIndexStart, Is.Zero);
            Assert.That(_storage.FindTransactionIndex(block, block.Transactions[0].Hash!), Is.EqualTo(0), "the pending receipts give the index");
        }
        _storage.Get(block).AssertEquivalentTo(receipts, nameof(TxReceipt.Error));

#pragma warning disable NUnit2045 // Each operation advances state required by the following check.
        Assert.That(_storage.TryGetReceiptsIterator(block.Number, block.Hash!, out ReceiptsIterator iterator), Is.True);
#pragma warning restore NUnit2045
        Assert.That(iterator.TryGetNext(out _), Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deferred_insert_is_durable_after_flush()
    {
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        _storage.InsertDeferred(block, receipts, _specProvider.GetSpec(block.Header));

        _writer.Pump();

        // A fresh storage over the same database (no writer) proves durability.
        PersistentReceiptStorage reopened = CreateStorage(null);
        reopened.Get(block).AssertEquivalentTo(receipts, nameof(TxReceipt.Error));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deferred_canonical_index_serves_before_and_after_flush()
    {
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        _storage.InsertDeferred(block, receipts, _specProvider.GetSpec(block.Header));

        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));

        Hash256 txHash = block.Transactions[0].Hash!;
        Assert.That(_storage.FindBlockHash(txHash), Is.EqualTo(block.Hash), "pending index should serve before flush");

        _writer.Pump();

        Assert.That(_storage.FindBlockHash(txHash), Is.EqualTo(block.Hash), "database index should serve after flush");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deferred_canonical_write_batches_insert_and_prune()
    {
        _receiptConfig.TxLookupLimit = 1;
        Transaction oldTransaction = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
        Block oldBlock = Build.A.Block.WithNumber(1).WithTransactions(oldTransaction).TestObject;
        Transaction newTransaction = Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject;
        Block newBlock = Build.A.Block.WithNumber(2).WithTransactions(newTransaction).TestObject;

        TestMemDb transactionDb = (TestMemDb)_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        transactionDb.Set(oldTransaction.Hash!.Bytes, oldBlock.Hash!.BytesToArray());
        _blockTree.FindBestSuggestedHeader().Returns(newBlock.Header);
        _blockTree.FindBlockHash(oldBlock.Number).Returns(oldBlock.Hash);
        _blockTree.FindBlockHash(newBlock.Number).Returns(newBlock.Hash);
        _blockStore.GetReceiptRecoveryBlock(oldBlock.Number, oldBlock.Hash).Returns(new ReceiptRecoveryBlock(oldBlock));

        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(newBlock));
        Assert.That(_storage.FindBlockHash(newTransaction.Hash!), Is.EqualTo(newBlock.Hash), "pending index before batch commit");

        _writer.Pump();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactionDb[oldTransaction.Hash.Bytes], Is.Null, "expired index removed");
            Assert.That(_storage.FindBlockHash(newTransaction.Hash!), Is.EqualTo(newBlock.Hash), "new index committed");
            Assert.That(_receiptsDb.WriteBatchCount, Is.EqualTo(1), "insert and prune share one RocksDB batch");
        }

    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deferred_canonical_cache_does_not_resurrect_a_final_prune_deletion()
    {
        _receiptConfig.TxLookupLimit = 1;
        Transaction sharedTransaction = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
        Transaction survivorTransaction = Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject;
        Block replacementBlock = Build.A.Block.WithNumber(1).WithTransactions(sharedTransaction).TestObject;
        Block newBlock = Build.A.Block.WithNumber(2).WithTransactions(sharedTransaction, survivorTransaction).TestObject;
        Hash256 replacementHash = replacementBlock.Hash!;

        TestMemDb transactionDb = (TestMemDb)_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        Hash256 initialPruneHash = TestItem.KeccakA;
        transactionDb.Set(sharedTransaction.Hash!.Bytes, initialPruneHash.BytesToArray());
        _blockTree.FindBestSuggestedHeader().Returns(newBlock.Header);
        _blockTree.FindBlockHash(replacementBlock.Number).Returns(initialPruneHash);
        _blockTree.FindBlockHash(newBlock.Number).Returns(newBlock.Hash);

        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(newBlock));
        _blockTree.FindBlockHash(replacementBlock.Number).Returns(replacementHash);
        _blockStore.GetReceiptRecoveryBlock(replacementBlock.Number, replacementHash).Returns(new ReceiptRecoveryBlock(replacementBlock));
        _writer.Pump();

        using (Assert.EnterMultipleScope())
        {
            _blockStore.Received(1).GetReceiptRecoveryBlock(replacementBlock.Number, replacementHash);
            Assert.That(transactionDb[sharedTransaction.Hash.Bytes], Is.Null, "the final prune deletion wins in the batch");
            Assert.That(_storage.FindBlockHash(sharedTransaction.Hash), Is.Null, "the cache must match the final deletion");
            Assert.That(_storage.FindBlockHash(survivorTransaction.Hash!), Is.EqualTo(newBlock.Hash), "non-deleted transactions remain cached");
        }
    }

    [Test]
    [MaxTime(Timeout.MaxTestTime)]
    public void Malformed_prune_data_is_skipped_without_blocking_canonical_batch([Values] bool throwsDuringLoad)
    {
        _receiptConfig.TxLookupLimit = 1;
        Transaction oldTransaction = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
        Block oldBlock = Build.A.Block.WithNumber(1).WithTransactions(oldTransaction).TestObject;
        Transaction newTransaction = Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject;
        Block newBlock = Build.A.Block.WithNumber(2).WithTransactions(newTransaction).TestObject;

        TestMemDb transactionDb = (TestMemDb)_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        transactionDb.Set(oldTransaction.Hash!.Bytes, oldBlock.Hash!.BytesToArray());
        _blockTree.FindBestSuggestedHeader().Returns(newBlock.Header);
        _blockTree.FindBlockHash(oldBlock.Number).Returns(oldBlock.Hash);
        if (throwsDuringLoad)
        {
            _blockStore.GetReceiptRecoveryBlock(oldBlock.Number, oldBlock.Hash).Returns(_ => throw new RlpReaderException("malformed block"));
        }
        else
        {
            _blockStore.GetReceiptRecoveryBlock(oldBlock.Number, oldBlock.Hash).Returns(
                new ReceiptRecoveryBlock(null, oldBlock.Header, new byte[] { 0x80 }, transactionCount: 1));
        }

        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(newBlock));
        _writer.Pump();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactionDb[oldTransaction.Hash.Bytes], Is.EqualTo(oldBlock.Hash.BytesToArray()), "existing index preserved");
            Assert.That(transactionDb[newTransaction.Hash!.Bytes], Is.Not.Null, "new index committed despite malformed prune data");
            Assert.That(_receiptsDb.WriteBatchCount, Is.EqualTo(1), "canonical insert commits in one batch");
            _logger.Received(1).Warn(Arg.Is<string>(message => message.Contains(oldBlock.Number.ToString())));
        }
    }

    public enum OldBlock { Stored, Empty, Malformed, MissingBody, Unknown }

    [TestCase(OldBlock.Stored, 2ul, TestName = "Deferred_prune_raises_the_index_floor_above_the_block_it_removes")]
    [TestCase(OldBlock.Empty, 0ul, TestName = "Deferred_prune_leaves_the_index_floor_when_the_old_block_is_empty")]
    [TestCase(OldBlock.Malformed, 0ul, TestName = "Deferred_prune_leaves_the_index_floor_when_the_old_body_is_malformed")]
    [TestCase(OldBlock.MissingBody, 0ul, TestName = "Deferred_prune_leaves_the_index_floor_when_the_old_body_is_missing")]
    [TestCase(OldBlock.Unknown, 0ul, TestName = "Deferred_prune_leaves_the_index_floor_when_the_old_block_is_unknown")]
    [MaxTime(Timeout.MaxTestTime)]
    public void Deferred_prune_records_the_index_floor_only_for_a_block_it_removes(OldBlock old, ulong expectedFloor)
    {
        _receiptConfig.TxLookupLimit = 1;
        Block oldBlock = old == OldBlock.Empty
            ? Build.A.Block.WithNumber(1).TestObject
            : Build.A.Block.WithNumber(1).WithTransactions(Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject).TestObject;
        Block newBlock = Build.A.Block.WithNumber(2).WithTransactions(Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject).TestObject;

        _blockTree.FindBestSuggestedHeader().Returns(newBlock.Header);
        _blockTree.FindBlockHash(oldBlock.Number).Returns(old == OldBlock.Unknown ? null : oldBlock.Hash);
        _blockTree.FindBlockHash(newBlock.Number).Returns(newBlock.Hash);
        _blockStore.GetReceiptRecoveryBlock(oldBlock.Number, oldBlock.Hash!).Returns(old switch
        {
            OldBlock.Stored or OldBlock.Empty => new ReceiptRecoveryBlock(oldBlock),
            OldBlock.Malformed => new ReceiptRecoveryBlock(null, oldBlock.Header, new byte[] { 0x80 }, transactionCount: 1),
            _ => (ReceiptRecoveryBlock?)null
        });

        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(newBlock));
        _writer.Pump();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.FindBlockHash(newBlock.Transactions[0].Hash!), Is.EqualTo(newBlock.Hash), "the new block is indexed");
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.EqualTo(expectedFloor));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deferred_skip_notifies_before_index_io_and_retries_a_failed_floor_write_before_pruning()
    {
        _receiptConfig.TxLookupLimit = 1;
        (Block oldBlock, _) = PrepareBlock();
        Block skipped = Build.A.Block.WithNumber(2).WithTransactions(Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject).TestObject;
        _blockTree.FindBestSuggestedHeader().Returns(Build.A.BlockHeader.WithNumber(3).TestObject);
        _blockStore.GetReceiptRecoveryBlock(oldBlock.Number, oldBlock.Hash!).Returns(_ => new ReceiptRecoveryBlock(oldBlock));
        TestMemDb transactionDb = (TestMemDb)_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        transactionDb.Set(oldBlock.Transactions[0].Hash!.Bytes, oldBlock.Hash!.BytesToArray());
        TestMemDb defaultColumn = (TestMemDb)_receiptsDb.GetColumnDb(ReceiptsColumns.Default);
        Hash256 floorKey = Keccak.Compute(nameof(IReceiptStorage.LowestIndexedTxBlockNumber));
        int attempts = 0;
        byte[]? firstFloor = null;
        bool oldEntryPresentOnRetry = false;
        defaultColumn.WriteFunc = (key, value) =>
        {
            if (!key.AsSpan().SequenceEqual(floorKey.Bytes)) return true;
            if (++attempts == 1)
            {
                firstFloor = value;
                throw new IOException("Transient write failure");
            }
            oldEntryPresentOnRetry = transactionDb[oldBlock.Transactions[0].Hash!.Bytes] is not null;
            return true;
        };
        Block? notified = null;
        _storage.NewCanonicalReceipts += (_, e) => notified = e.Block;

        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(skipped));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(notified, Is.SameAs(skipped));
            Assert.That(transactionDb.ReadsCount, Is.Zero, "no inline index lookup");
            Assert.That(attempts, Is.Zero, "no inline floor write");
        }

        _writer.Pump();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstFloor, Is.EqualTo(new byte[] { 3 }), "the skip comes before the prune of block 1");
            Assert.That(oldEntryPresentOnRetry, Is.True);
            Assert.That(CreateStorage(null).LowestIndexedTxBlockNumber, Is.EqualTo(skipped.Number + 1), "the retry persisted the skipped block's floor");
            Assert.That(transactionDb[oldBlock.Transactions[0].Hash!.Bytes], Is.Null, "the old entry was still pruned");
        }
    }

    public enum PendingWrite { None, SameBlock, Sibling }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deferred_skip_checks_the_index_after_earlier_queued_writes([Values] PendingWrite pending)
    {
        _receiptConfig.TxLookupLimit = 1;
        _receiptConfig.CompactTxIndex = false;
        Transaction shared = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(shared).TestObject;
        Block sibling = Build.A.Block.WithNumber(1).WithTimestamp(1).WithTransactions(shared).TestObject;
        BlockHeader next = Build.A.BlockHeader.WithNumber(2).TestObject;
        IDb transactionDb = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        if (pending != PendingWrite.SameBlock) transactionDb.PutSpan(shared.Hash!.Bytes, block.Hash!.Bytes);

        if (pending != PendingWrite.None)
        {
            Block queued = pending == PendingWrite.Sibling ? sibling : block;
            _blockTree.FindBestSuggestedHeader().Returns(queued.Header);
            _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(queued));
        }

        _blockTree.FindBestSuggestedHeader().Returns(next);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));
        _writer.Drain();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactionDb[shared.Hash!.Bytes], Is.EqualTo((pending == PendingWrite.Sibling ? sibling : block).Hash!.BytesToArray()));
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.EqualTo(pending == PendingWrite.Sibling ? block.Number + 1 : 0ul));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deferred_prune_removes_nothing_while_the_index_floor_cannot_be_written()
    {
        _receiptConfig.TxLookupLimit = 1;
        Transaction oldTransaction = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
        Block oldBlock = Build.A.Block.WithNumber(1).WithTransactions(oldTransaction).TestObject;
        Block newBlock = Build.A.Block.WithNumber(2).WithTransactions(Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject).TestObject;

        TestMemDb transactionDb = (TestMemDb)_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        transactionDb.Set(oldTransaction.Hash!.Bytes, oldBlock.Hash!.BytesToArray());
        _blockTree.FindBestSuggestedHeader().Returns(newBlock.Header);
        _blockTree.FindBlockHash(oldBlock.Number).Returns(oldBlock.Hash);
        _blockTree.FindBlockHash(newBlock.Number).Returns(newBlock.Hash);
        _blockStore.GetReceiptRecoveryBlock(oldBlock.Number, oldBlock.Hash).Returns(_ => new ReceiptRecoveryBlock(oldBlock));
        Hash256 floorKey = Keccak.Compute(nameof(IReceiptStorage.LowestIndexedTxBlockNumber));
        TestMemDb defaultColumn = (TestMemDb)_receiptsDb.GetColumnDb(ReceiptsColumns.Default);
        defaultColumn.WriteFunc = (key, _) => key.AsSpan().SequenceEqual(floorKey.Bytes) ? throw new IOException("Test failure") : true;

        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(newBlock));
        _writer.Pump();
        byte[]? oldEntryWhileFailing = transactionDb[oldTransaction.Hash.Bytes];
        ulong floorWhileFailing = _storage.LowestIndexedTxBlockNumber;

        defaultColumn.WriteFunc = null;
        _writer.Drain();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(oldEntryWhileFailing, Is.Not.Null, "an entry the record does not cover is kept");
            Assert.That(floorWhileFailing, Is.Zero);
            Assert.That(transactionDb[oldTransaction.Hash.Bytes], Is.Null, "removed once the record is written");
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.EqualTo(oldBlock.Number + 1));
            Assert.That(transactionDb[newBlock.Transactions[0].Hash!.Bytes], Is.Not.Null, "the new block is indexed");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Pending_index_scan_resolves_each_tx_to_its_own_block()
    {
        Block blockA = Build.A.Block
            .WithNumber(10)
            .WithTransactions(
                Build.A.Transaction.WithNonce(0).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                Build.A.Transaction.WithNonce(1).SignedAndResolved(TestItem.PrivateKeyA).TestObject)
            .WithReceiptsRoot(TestItem.KeccakA).TestObject;
        Block blockB = Build.A.Block
            .WithNumber(11)
            .WithTransactions(Build.A.Transaction.WithNonce(0).SignedAndResolved(TestItem.PrivateKeyB).TestObject)
            .WithReceiptsRoot(TestItem.KeccakB).TestObject;

        foreach (Block b in (Block[])[blockA, blockB])
        {
            _blockTree.FindBlock(b.Hash!).Returns(b);
            _blockTree.FindBlockHash(b.Number).Returns(b.Hash);
        }
        _blockTree.FindBestSuggestedHeader().Returns(blockB.Header);

        TxReceipt[] receiptsA = [Build.A.Receipt.WithCalculatedBloom().TestObject, Build.A.Receipt.WithCalculatedBloom().TestObject];
        TxReceipt[] receiptsB = [Build.A.Receipt.WithCalculatedBloom().TestObject];

        _storage.InsertDeferred(blockA, receiptsA, _specProvider.GetSpec(blockA.Header));
        _storage.InsertDeferred(blockB, receiptsB, _specProvider.GetSpec(blockB.Header));
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(blockA));
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(blockB));

        // The lazy scan must resolve every tx of every pending block to its own block, not just the first.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.FindBlockHash(blockA.Transactions[0].Hash!), Is.EqualTo(blockA.Hash), "pending scan, block A tx 0");
            Assert.That(_storage.FindBlockHash(blockA.Transactions[1].Hash!), Is.EqualTo(blockA.Hash), "pending scan, block A tx 1");
            Assert.That(_storage.FindBlockHash(blockB.Transactions[0].Hash!), Is.EqualTo(blockB.Hash), "pending scan, block B tx 0");
        }

        _writer.Pump();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.FindBlockHash(blockA.Transactions[1].Hash!), Is.EqualTo(blockA.Hash), "durable index, block A tx 1");
            Assert.That(_storage.FindBlockHash(blockB.Transactions[0].Hash!), Is.EqualTo(blockB.Hash), "durable index, block B tx 0");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Noncompact_same_height_pending_reorg_prefers_latest_canonical_publication()
    {
        _receiptConfig.CompactTxIndex = false;
        Transaction transaction = Build.A.Transaction.SignedAndResolved().TestObject;
        Block oldBlock = Build.A.Block
            .WithNumber(10)
            .WithParentHash(TestItem.KeccakA)
            .WithTransactions(transaction)
            .TestObject;
        Block newBlock = Build.A.Block
            .WithNumber(10)
            .WithParentHash(TestItem.KeccakB)
            .WithTransactions(transaction)
            .TestObject;
        _blockTree.FindBestSuggestedHeader().Returns(newBlock.Header);
        _blockTree.FindBlockHash(newBlock.Number).Returns(newBlock.Hash);

        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(oldBlock));
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(newBlock));

        Assert.That(_storage.FindBlockHash(transaction.Hash!), Is.EqualTo(newBlock.Hash), "latest pending publication");

        _writer.Pump();

        Assert.That(_storage.FindBlockHash(transaction.Hash!), Is.EqualTo(newBlock.Hash), "durable FIFO last writer");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Removed_receipts_are_not_resurrected_by_queued_writes()
    {
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        _storage.InsertDeferred(block, receipts, _specProvider.GetSpec(block.Header));

        _storage.RemoveReceipts(block);
        _storage.ClearCache();

        Assert.That(_storage.Get(block), Is.Empty, "removed receipts must not be readable before flush");

        _writer.Pump();

        _storage.ClearCache();
        Assert.That(_storage.Get(block), Is.Empty, "a queued insert must not resurrect removed receipts");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Disabled_writer_falls_back_to_synchronous_insert()
    {
        await using DeferredBlockDataWriter disabled = DeferredWriteTestHelpers.DisabledWriter();
        PersistentReceiptStorage storage = CreateStorage(disabled);

        (Block block, TxReceipt[] receipts) = PrepareBlock();
        storage.InsertDeferred(block, receipts, _specProvider.GetSpec(block.Header));

        // Durable without any pump: a fresh storage over the same database can read it.
        PersistentReceiptStorage reopened = CreateStorage(null);
        reopened.Get(block).AssertEquivalentTo(receipts, nameof(TxReceipt.Error));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Writer_fault_recovers_inline_then_rearms_deferral()
    {
        await using DeferredBlockDataWriter writer = DeferredWriteTestHelpers.ManualWriter();
        int attempts = 0;
        writer.Enqueue(() => { if (++attempts <= 2) throw new InvalidOperationException("transient"); });

        writer.Pump();
        Assert.That(attempts, Is.EqualTo(2), "failing item is retried once by the consumer");

        bool ranInline = false;
        writer.Enqueue(() => ranInline = true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempts, Is.EqualTo(3), "the retained write recovers before later work");
            Assert.That(ranInline, Is.True, "the write that triggers recovery executes inline behind the backlog");
        }

        bool ranDeferred = false;
        writer.Enqueue(() => ranDeferred = true);
        Assert.That(ranDeferred, Is.False, "successful recovery must re-arm deferred mode");

        writer.Pump();
        Assert.That(ranDeferred, Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Writer_fault_preserves_fifo_order_for_buffered_and_later_writes()
    {
        await using DeferredBlockDataWriter writer = DeferredWriteTestHelpers.ManualWriter();
        int firstAttempts = 0;
        List<int> order = [];
        writer.Enqueue(() =>
        {
            order.Add(1);
            if (++firstAttempts <= 2) throw new InvalidOperationException("transient");
        });
        writer.Enqueue(() => order.Add(2));

        writer.Pump();
        writer.Enqueue(() => order.Add(3));

        Assert.That(order, Is.EqualTo(new[] { 1, 1, 1, 2, 3 }));

        writer.Enqueue(() => order.Add(4));
        Assert.That(order, Is.EqualTo(new[] { 1, 1, 1, 2, 3 }), "the re-armed writer must defer later writes");

        writer.Pump();
        Assert.That(order, Is.EqualTo(new[] { 1, 1, 1, 2, 3, 4 }));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Transient_write_fault_recovers_on_drain()
    {
        await using DeferredBlockDataWriter writer = DeferredWriteTestHelpers.ManualWriter();
        int attempts = 0;
        writer.Enqueue(() => { if (++attempts <= 2) throw new InvalidOperationException("transient"); });

        writer.Pump(); // both in-loop attempts fail, so the write is retained and the writer faults
        Assert.That(attempts, Is.EqualTo(2));

        // The drain retries the retained write inline; the disk has recovered, so it lands and persist proceeds.
        Assert.DoesNotThrow(() => writer.Drain());
        Assert.That(attempts, Is.EqualTo(3), "retained write retried once more at drain, then succeeded");

        bool ranDeferred = false;
        writer.Enqueue(() => ranDeferred = true);
        Assert.That(ranDeferred, Is.False, "drain recovery must re-arm deferred mode");

        writer.Pump();
        Assert.That(ranDeferred, Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Live_writer_continues_after_transient_fault_recovery()
    {
        await using DeferredBlockDataWriter writer = new(enabled: true, capacity: 8, LimboLogs.Instance);
        int attempts = 0;
        writer.Enqueue(() => { if (Interlocked.Increment(ref attempts) <= 2) throw new InvalidOperationException("transient"); });

        writer.Drain();

        int laterWrites = 0;
        writer.Enqueue(() => Interlocked.Increment(ref laterWrites));
        writer.Drain();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempts, Is.EqualTo(3));
            Assert.That(laterWrites, Is.EqualTo(1));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Barrier_drain_returns_after_writer_completed_normally()
    {
        StatePersistenceBarrier barrier = new();
        DeferredBlockDataWriter writer = new(enabled: true, capacity: 8, LimboLogs.Instance, barrier);
        await writer.DisposeAsync();

        Task drain = Task.Run(barrier.FlushDeferred);
        Task completed = await Task.WhenAny(drain, Task.Delay(Timeout.MaxTestTime));

        Assert.That(completed, Is.SameAs(drain), "a completed writer generation must not make the barrier spin");
        await drain;
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Persistent_write_fault_aborts_drain()
    {
        await using DeferredBlockDataWriter writer = DeferredWriteTestHelpers.ManualWriter();
        writer.Enqueue(() => throw new InvalidOperationException("disk down"));
        writer.Pump();

        Assert.Throws<InvalidOperationException>(() => writer.Drain(), "a still-failing write must abort state persistence");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Live_writer_drains_on_dispose()
    {
        await using DeferredBlockDataWriter writer = new(enabled: true, capacity: 8, LimboLogs.Instance);
        int ran = 0;
        for (int i = 0; i < 5; i++) writer.Enqueue(() => Interlocked.Increment(ref ran));

        await writer.DisposeAsync();
        Assert.That(ran, Is.EqualTo(5), "all queued work completes before dispose returns");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Barrier_flush_makes_receipts_durable()
    {
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        _storage.InsertDeferred(block, receipts, _specProvider.GetSpec(block.Header));

        // Consumer is not running, so only the barrier (via the writer's drain) makes it durable.
        Assert.That(DurableReceipts(block), Is.Empty, "not durable until the barrier flushes");

        _barrier.FlushDeferred();

        DurableReceipts(block).AssertEquivalentTo(receipts, nameof(TxReceipt.Error));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Barrier_flush_makes_canonical_tx_index_durable()
    {
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        _storage.InsertDeferred(block, receipts, _specProvider.GetSpec(block.Header));
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));

        Hash256 txHash = block.Transactions[0].Hash!;
        Assert.That(CreateStorage(null).FindBlockHash(txHash), Is.Null, "tx-index not durable until the barrier flushes");

        _barrier.FlushDeferred();

        Assert.That(CreateStorage(null).FindBlockHash(txHash), Is.EqualTo(block.Hash), "tx-index durable after the barrier flush");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Removed_receipts_stay_removed_when_flush_races_after_delete()
    {
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        _storage.InsertDeferred(block, receipts, _specProvider.GetSpec(block.Header));

        // Delete happens while the write is still queued; the queued flush must then skip.
        _storage.RemoveReceipts(block);
        _writer.Pump();

        _storage.ClearCache();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.Get(block), Is.Empty);
            Assert.That(_storage.HasBlock(block.Number, block.Hash!), Is.False);
        }
    }
}
