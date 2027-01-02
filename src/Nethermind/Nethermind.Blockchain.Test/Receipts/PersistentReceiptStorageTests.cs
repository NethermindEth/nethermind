// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.FlatFiles;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Core.Test.IO;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Db.Rocks.Config;
using Nethermind.Evm;
using Nethermind.Init.Modules;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.Blockchain.Test.Receipts;


[TestFixture(true, false)]
[TestFixture(false, false)]
[TestFixture(true, true)]
[TestFixture(false, true)]
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class PersistentReceiptStorageTests(bool useCompactReceipts, bool flatFiles)
{
    private readonly TestSpecProvider _specProvider = new(Byzantium.Instance);
    private TestMemColumnsDb<ReceiptsColumns> _receiptsDb = null!;
    private ReceiptsRecovery _receiptsRecovery = null!;
    private IBlockTree _blockTree = null!;
    private IBlockStore _blockStore = null!;
    private ReceiptConfig _receiptConfig = null!;
    private PersistentReceiptStorage _storage = null!;
    private ReceiptArrayStorageDecoder _decoder = null!;
    private IStateHistoryCaptureStatus _captureStatus = null!;
    private ILogManager _logManager = null!;
    private InterfaceLogger _logger = null!;
    private readonly TempPath _flatFilesDirectory = TempPath.GetTempDirectory();
    private IFlatFileStore _flatFiles = NullFlatFileStore.Instance;
    private readonly ISyncPivotStore _syncPivotStore = Substitute.For<ISyncPivotStore>();

    [SetUp]
    public void SetUp()
    {
        EthereumEcdsa ethereumEcdsa = new(_specProvider.ChainId);
        _receiptConfig = new ReceiptConfig();
        _receiptsRecovery = new(ethereumEcdsa, _specProvider);
        _receiptsDb = new TestMemColumnsDb<ReceiptsColumns>();
        _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks).Set(Keccak.Zero, Array.Empty<byte>());
        _blockTree = Substitute.For<IBlockTree>();
        _blockStore = Substitute.For<IBlockStore>();
        _logger = Substitute.For<InterfaceLogger>();
        _logger.IsWarn.Returns(true);
        ILogger logger = new(_logger);
        _logManager = Substitute.For<ILogManager>();
        _logManager.GetClassLogger<PersistentReceiptStorage>().Returns(logger);
        if (flatFiles)
        {
            _syncPivotStore.SyncPivot.Returns((ulong.MaxValue, Keccak.Zero));
            _flatFiles = new FlatFileStore(_flatFilesDirectory.Path, FlatFileCodec.None, FlatFileStore.MaxOpenFiles, FileAccess.ReadWrite);
        }

        CreateStorage();
    }

    [TearDown]
    public void TearDown()
    {
        _receiptsDb.Dispose();
        (_flatFiles as IDisposable)?.Dispose();
        _flatFilesDirectory.Dispose();
    }

    [Test]
    public void RemoveReceiptsRanges_TakesEveryRangeAndKeepsTheHeightsBetween()
    {
        Dictionary<ulong, Block> blocks = [];
        for (ulong number = 1; number <= 5; number++)
        {
            (Block block, _) = InsertBlock(Build.A.Block.WithNumber(number).WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject).TestObject);
            blocks[number] = block;
        }

        _storage.RemoveReceiptsRanges([(1, 3), (4, 5)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.HasBlock(1, blocks[1].Hash!), Is.False);
            Assert.That(_storage.HasBlock(2, blocks[2].Hash!), Is.False);
            Assert.That(_storage.HasBlock(3, blocks[3].Hash!), Is.True, "the height between the ranges survives");
            Assert.That(_storage.HasBlock(4, blocks[4].Hash!), Is.False);
            Assert.That(_storage.HasBlock(5, blocks[5].Hash!), Is.True, "the upper bound is exclusive");
        }
    }

    [Test]
    public void RemoveReceiptsRanges_StopsServingACachedBlockInsideARange()
    {
        (Block block, _) = InsertBlock();
        Assert.That(_storage.Get(block), Is.Not.Empty, "priming the cache");

        _storage.RemoveReceiptsRanges([((ulong)block.Number, (ulong)block.Number + 1)]);

        Assert.That(_storage.Get(block), Is.Empty);
    }

    [Test]
    public void SweepTransactionIndex_DropsOnlyEntriesNamingReclaimedBlocks()
    {
        IDb txIndex = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        Hash256 stale = TestItem.KeccakA;
        Hash256 retained = TestItem.KeccakB;
        Hash256 legacy = TestItem.KeccakC;

        txIndex.Set(stale, Rlp.Encode(5UL));
        txIndex.Set(retained, Rlp.Encode(50UL));
        txIndex.Set(legacy, TestItem.KeccakD.BytesToArray());

        byte[]? cursor = _storage.SweepTransactionIndex(retainedFromBlock: 10, resumeFrom: null, maxEntries: 100, isHeightRetained: null, CancellationToken.None, out int removed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(txIndex.Get(stale), Is.Null);
            Assert.That(txIndex.Get(retained), Is.Not.Null);
            Assert.That(txIndex.Get(legacy), Is.Not.Null, "a hash whose header does not resolve is left alone rather than guessed at");
            Assert.That(removed, Is.EqualTo(1));
            Assert.That(cursor, Is.Null, "reaching the end reports no resume point");
        }
    }

    [Test]
    public void SweepTransactionIndex_KeepsAnEntryNamingARetainedHeightBelowTheBoundary()
    {
        IDb txIndex = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        Hash256 sliced = TestItem.KeccakA;
        Hash256 stale = TestItem.KeccakB;
        txIndex.Set(sliced, Rlp.Encode(5UL));
        txIndex.Set(stale, Rlp.Encode(6UL));

        _storage.SweepTransactionIndex(retainedFromBlock: 10, resumeFrom: null, maxEntries: 100, isHeightRetained: static height => height == 5, CancellationToken.None, out int removed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(txIndex.Get(sliced), Is.Not.Null, "a retained sliced height keeps its transactions findable by hash");
            Assert.That(txIndex.Get(stale), Is.Null);
            Assert.That(removed, Is.EqualTo(1));
        }
    }

    [Test]
    public void SweepTransactionIndex_DropsEntriesStoredAsBlockHash()
    {
        IDb txIndex = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        Block stale = Build.A.Block.WithNumber(5).TestObject;
        Block retained = Build.A.Block.WithNumber(50).TestObject;
        _blockTree.FindHeader(stale.Hash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(stale.Header);
        _blockTree.FindHeader(retained.Hash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(retained.Header);

        txIndex.Set(TestItem.KeccakA, stale.Hash!.BytesToArray());
        txIndex.Set(TestItem.KeccakB, retained.Hash!.BytesToArray());

        _storage.SweepTransactionIndex(retainedFromBlock: 10, resumeFrom: null, maxEntries: 100, isHeightRetained: null, CancellationToken.None, out int removed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(txIndex.Get(TestItem.KeccakA), Is.Null,
                "CompactTxIndex=false stores the block hash, and this one names a block below the boundary - the only mechanism that reclaims it");
            Assert.That(txIndex.Get(TestItem.KeccakB), Is.Not.Null);
            Assert.That(removed, Is.EqualTo(1));
        }
    }

    [Test]
    public void SweepTransactionIndex_drops_a_warmed_location()
    {
        _receiptConfig.TxLookupLimit = 10ul;
        CreateStorage();
        (Block block, TxReceipt[] receipts) = InsertBlock();
        _blockTree.FindBestSuggestedHeader().Returns(block.Header);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));
        Hash256 txHash = receipts[0].TxHash!;

        Assert.That(_storage.FindBlockHash(txHash), Is.EqualTo(block.Hash));

        byte[]? cursor = _storage.SweepTransactionIndex(
            retainedFromBlock: 10,
            resumeFrom: null,
            maxEntries: 2,
            isHeightRetained: null,
            CancellationToken.None,
            out int removed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cursor, Is.Null);
            Assert.That(removed, Is.EqualTo(1));
            Assert.That(_storage.FindBlockHash(txHash), Is.Null);
        }
    }

    // Backwards, this either walks the whole index every pass finding nothing or lets it grow without bound.
    [TestCase(1_000_000ul, 2_500_000ul, true, TestName = "Sweeps_once_pruning_has_passed_the_lookup_horizon")]
    [TestCase(2_000_000ul, 500_000ul, false, TestName = "Leaves_the_index_alone_below_the_horizon")]
    [TestCase(4_000_000ul, 2_500_000ul, true, TestName = "Sweeps_when_head_is_short_of_the_limit_and_nothing_else_ever_will")]
    [TestCase(0ul, 2_500_000ul, false, TestName = "Leaves_the_index_alone_when_the_limit_is_the_index_forever_sentinel")]
    [TestCase(ulong.MaxValue, 2_500_000ul, false, TestName = "Leaves_the_index_alone_when_the_limit_is_the_never_index_sentinel")]
    public void SweepTransactionIndex_RunsOnlyOncePastTheLookupHorizon(ulong txLookupLimit, ulong retainedFromBlock, bool expectSwept)
    {
        _receiptConfig.TxLookupLimit = txLookupLimit;
        _blockTree.Head.Returns(Build.A.Block.WithNumber(3_000_000).TestObject);
        CreateStorage();

        IDb txIndex = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        txIndex.Set(TestItem.KeccakA, Rlp.Encode(100UL));

        _storage.SweepTransactionIndex(retainedFromBlock, resumeFrom: null, maxEntries: 100, isHeightRetained: null, CancellationToken.None, out int removed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(removed, Is.EqualTo(expectSwept ? 1 : 0));
            Assert.That(txIndex.Get(TestItem.KeccakA), expectSwept ? Is.Null : Is.Not.Null,
                expectSwept
                    ? "above the horizon the per-block path can no longer reach these, so the sweep is the only mechanism"
                    : "everywhere else master retains the index, and destroying entries an operator asked to keep cannot be undone");
        }
    }

    [Test]
    public void SweepTransactionIndex_CancelledWalk_StillCoversItsMinimumSlice()
    {
        IDb txIndex = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        foreach (Hash256 key in new[] { TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC, TestItem.KeccakD })
        {
            txIndex.Set(key, Rlp.Encode(5UL));
        }

        using CancellationTokenSource cts = new();
        cts.Cancel();

        byte[]? cursor = _storage.SweepTransactionIndex(retainedFromBlock: 10, resumeFrom: null, maxEntries: 100, isHeightRetained: null, cts.Token, out int removed);

        using (Assert.EnterMultipleScope())
        {
            // Fewer entries than the minimum slice, so a spent budget must not stop the walk before it does anything.
            Assert.That(removed, Is.EqualTo(4));
            Assert.That(cursor, Is.Null, "the column ended before the slice did");
        }
    }

    [Test]
    public void SweepTransactionIndex_CancelledPastItsMinimumSlice_ReportsWhereToResume()
    {
        IDb txIndex = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        const int entries = 5000;
        for (int i = 0; i < entries; i++)
        {
            txIndex.Set(Keccak.Compute(i.ToBigEndianByteArray()), Rlp.Encode(5UL));
        }

        using CancellationTokenSource cts = new();
        cts.Cancel();

        byte[]? cursor = _storage.SweepTransactionIndex(retainedFromBlock: 10, resumeFrom: null, maxEntries: entries * 2, isHeightRetained: null, cts.Token, out int removed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cursor, Is.Not.Null, "past the minimum slice the token has to be honoured, or the budget means nothing");
            Assert.That(removed, Is.LessThan(entries), "and it has to stop short of the column");
            Assert.That(removed, Is.GreaterThan(0));
        }
    }

    [Test]
    public void SweepTransactionIndex_HonoursItsBudgetAndResumes()
    {
        IDb txIndex = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        Hash256[] keys = [TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC, TestItem.KeccakD];
        foreach (Hash256 key in keys)
        {
            txIndex.Set(key, Rlp.Encode(5UL));
        }

        byte[]? cursor = _storage.SweepTransactionIndex(retainedFromBlock: 10, resumeFrom: null, maxEntries: 2, isHeightRetained: null, CancellationToken.None, out int firstRemoved);
        Assert.That(cursor, Is.Not.Null, "stopping on budget has to report where to pick up, or the tail is never reached");

        int total = firstRemoved;
        while (cursor is not null)
        {
            cursor = _storage.SweepTransactionIndex(retainedFromBlock: 10, resumeFrom: cursor, maxEntries: 2, isHeightRetained: null, CancellationToken.None, out int removed);
            total += removed;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(total, Is.EqualTo(keys.Length), "resuming from the reported key must eventually cover every entry");
            foreach (Hash256 key in keys)
            {
                Assert.That(txIndex.Get(key), Is.Null);
            }
        }
    }

    private void CreateStorage(bool captureHealthy = true, bool configuredDecoder = false)
    {
        _decoder = new ReceiptArrayStorageDecoder(useCompactReceipts);
        IStateHistoryCaptureStatus captureStatus = Substitute.For<IStateHistoryCaptureStatus>();
        captureStatus.CaptureHealthy.Returns(captureHealthy);
        _captureStatus = captureStatus;
        _storage = new PersistentReceiptStorage(
            _receiptsDb,
            TestTieredBlockDataStore.Over(_receiptsDb.GetColumnDb(ReceiptsColumns.Blocks), _flatFiles, _syncPivotStore),
            _specProvider,
            _receiptsRecovery,
            _blockTree,
            _blockStore,
            _receiptConfig,
            configuredDecoder ? null : _decoder,
            logManager: _logManager,
            historyCaptureStatus: captureStatus
        )
        { MigratedBlockNumber = 0 };
    }

    [Test]
    public void Prefetch_reads_the_receipts_and_bodies_of_the_blocks([Values(null, true, false)] bool? prefetchBodies)
    {
        using PrefetchingTestDb receiptsBlocksDb = new();
        TestMemColumnsDb<ReceiptsColumns> receiptsDb = new();
        receiptsDb.SetColumnDb(ReceiptsColumns.Blocks, receiptsBlocksDb);
        using PrefetchingTestDb blocksDb = new();
        PersistentReceiptStorage storage = new(receiptsDb, TestTieredBlockDataStore.DatabaseOnly(receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)), _specProvider, _receiptsRecovery, _blockTree, new BlockStore(blocksDb, TestTieredBlockDataStore.DatabaseOnly(blocksDb)), _receiptConfig, _decoder, logManager: _logManager);
        Block block = Build.A.Block.WithNumber(3).TestObject;
        byte[] key = Bytes.Concat(block.Number.ToBigEndianByteArray(), block.Hash!.BytesToArray());
        (ulong Number, ValueHash256 Hash)[] blocks = [(block.Number, block.Hash!.ValueHash256)];

        if (prefetchBodies is { } flag)
        {
            storage.Prefetch(blocks, flag);
        }
        else
        {
            storage.Prefetch(blocks);
        }

        bool expectsBodies = prefetchBodies ?? true;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiptsBlocksDb.Prefetches, Is.EqualTo(new[] { new[] { key } }));
            Assert.That(blocksDb.Prefetches, expectsBodies ? Is.EqualTo(new[] { new[] { key } }) : Is.Empty);
        }
    }

    [Test]
    public void Prefetch_overload_dispatches_to_single_argument_override([Values] bool prefetchBodies)
    {
        LegacyPrefetchReceiptFinder legacyFinder = new();
        IReceiptFinder finder = legacyFinder;
        (ulong Number, ValueHash256 Hash)[] blocks = [(3UL, TestItem.KeccakA.ValueHash256)];

        finder.Prefetch(blocks, prefetchBodies);

        Assert.That(legacyFinder.PrefetchedBlocks, Is.EqualTo(blocks));
    }

    private sealed class LegacyPrefetchReceiptFinder : IReceiptFinder
    {
        public (ulong Number, ValueHash256 Hash)[]? PrefetchedBlocks { get; private set; }

        public Hash256? FindBlockHash(Hash256 txHash) => null;
        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true) => [];
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => [];
        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            iterator = default;
            return false;
        }

        public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks) => PrefetchedBlocks = blocks.ToArray();
    }

    [Test]
    public void Network_receipts_store_the_same_receipts_and_index_as_decoded_ones([Values] bool eip658, [Values] bool eip7668, [Values] bool inBatch)
    {
        Assume.That(!flatFiles, "Inspects the receipts database.");
        IReleaseSpec spec = eip658 ? Byzantium.Instance : SpuriousDragon.Instance;
        _specProvider.NextForkSpec = eip7668 ? new OverridableReleaseSpec(spec) { IsEip7668Enabled = true } : spec;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).WithType(TxType.EIP1559).SignedAndResolved().TestObject).TestObject;
        TxReceipt[] CreateSpecReceipts()
        {
            TxReceipt[] specReceipts = CreateReceipts();
            if (!eip658)
            {
                specReceipts[0].PostTransactionState = TestItem.KeccakC;
                specReceipts[1].PostTransactionState = TestItem.KeccakD;
            }

            return specReceipts;
        }

        TxReceipt[] receipts = CreateSpecReceipts();
        foreach (TxReceipt receipt in receipts) receipt.Bloom = new Bloom(receipt.Logs);
        ReceiptMessageDecoder decoder = new();
        RlpBehaviors behaviors = eip658 ? RlpBehaviors.Eip658Receipts : RlpBehaviors.None;
        byte[] message = RlpTestHelper.EncodeSequence([.. receipts.Select(receipt => decoder.Encode(receipt, behaviors))]);
        TestMemColumnsDb<ReceiptsColumns> otherDb = new();
        otherDb.GetColumnDb(ReceiptsColumns.Blocks).Set(Keccak.Zero, Array.Empty<byte>());
        PersistentReceiptStorage other = new(otherDb, TestTieredBlockDataStore.DatabaseOnly(otherDb.GetColumnDb(ReceiptsColumns.Blocks)), _specProvider, _receiptsRecovery, _blockTree, _blockStore, _receiptConfig, _decoder)
        { MigratedBlockNumber = 0 };

        // Sync stores receipts against blocks from the database, whose transactions have no senders.
        byte[] encodedBlock = new BlockDecoder().Encode(block);
        RlpReader reader = new(encodedBlock);
        Block stored = new BlockDecoder().Decode(ref reader)!;
        _blockStore.Get(stored.Number, stored.Hash!, Arg.Any<RlpBehaviors>(), Arg.Any<bool>()).Returns(stored);
        Transaction[] encodedTransactions = BlockBodyDecoder.DecodeEncodedTransactionsOfBlock(encodedBlock);
        TxReceipt[]? inserted = null;
        other.ReceiptsInserted += (_, args) => inserted = args.TxReceipts;
        TxReceipt[]? insertedDecoded = null;
        _storage.ReceiptsInserted += (_, args) => insertedDecoded = args.TxReceipts;

        _storage.Insert(stored, CreateSpecReceipts(), ensureCanonical: true);
        Block withEncodedTransactions = new(stored.Header, new BlockBody(encodedTransactions, []));
        bool keptEncoded;
        if (inBatch)
        {
            using IReceiptsInsertBatch batch = other.StartInsertBatch();
            keptEncoded = batch.TryInsertNetworkReceipts(withEncodedTransactions, message, withBloom: true);
            if (keptEncoded)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(other.HasBlock(stored.Number, stored.Hash!), Is.False);
                    Assert.That(otherDb.GetColumnDb(ReceiptsColumns.Transactions).Get(block.Transactions[0].Hash!), Is.Null);
                    Assert.That(inserted, Is.Null);
                }
            }
        }
        else
        {
            keptEncoded = other.TryInsertNetworkReceipts(withEncodedTransactions, message, withBloom: true, ensureCanonical: true);
        }

        foreach (Transaction transaction in encodedTransactions) TxDecoder.TxObjectPool.Return(transaction);

        Assert.That(keptEncoded, Is.EqualTo(useCompactReceipts));
        if (keptEncoded)
        {
            AssertSameContent(otherDb);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(inserted!.Select(static r => r.Recipient), Is.EqualTo(block.Transactions.Select(static tx => tx.To)));
                Assert.That(inserted!.Select(static r => r.Bloom), Is.EqualTo(insertedDecoded!.Select(static r => r.Bloom)));
            }
        }
    }

    [Test]
    public void Stored_receipts_are_served_encoded_as_the_recovered_ones([Values] bool eip658)
    {
        if (!eip658) _specProvider.NextForkSpec = SpuriousDragon.Instance;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).WithType(TxType.EIP1559).SignedAndResolved().TestObject).WithReceiptsRoot(TestItem.KeccakA).TestObject;
        TxReceipt[] receipts = CreateReceipts();
        if (!eip658)
        {
            receipts[0].PostTransactionState = TestItem.KeccakC;
            receipts[1].PostTransactionState = TestItem.KeccakD;
        }

        _storage.Insert(block, receipts);
        _blockStore.GetOwnedRlp(block.Number, block.Hash!).Returns(_ => ArrayMemoryManager.From(new BlockDecoder().Encode(block)));
        ReceiptMessageDecoder decoder = new();
        RlpBehaviors behaviors = eip658 ? RlpBehaviors.Eip658Receipts : RlpBehaviors.None;
        byte[] expected = RlpTestHelper.EncodeSequence([.. _storage.Get(block).Select(receipt => decoder.Encode(receipt, behaviors))]);

        using ArrayPoolList<byte> encoded = new(0);

        bool served = _storage.TryAppendNetworkReceipts(block.Header, withBloom: true, encoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(served, Is.EqualTo(useCompactReceipts));
            Assert.That(encoded.AsSpan().ToArray(), Is.EqualTo(served ? expected : []));
            // Receipts that are not compact are left to the decoders without a read of the block.
            _blockStore.Received(useCompactReceipts ? 1 : 0).GetOwnedRlp(block.Number, block.Hash!);
        }
    }

    private void AssertSameContent(TestMemColumnsDb<ReceiptsColumns> otherDb)
    {
        foreach (ReceiptsColumns column in new[] { ReceiptsColumns.Default, ReceiptsColumns.Transactions, ReceiptsColumns.Blocks })
        {
            Assert.That(otherDb.GetColumnDb(column).GetAll().ToDictionary(static kv => kv.Key.ToHexString(), static kv => kv.Value),
                Is.EquivalentTo(_receiptsDb.GetColumnDb(column).GetAll().ToDictionary(static kv => kv.Key.ToHexString(), static kv => kv.Value)),
                column.ToString());
        }
    }

    private static TxReceipt[] CreateReceipts() =>
    [
        Build.A.Receipt.WithGasUsedTotal(21_000).WithLogs(Build.A.LogEntry.TestObject).TestObject,
        Build.A.Receipt.WithGasUsedTotal(100_000).WithStatusCode(StatusCode.Failure).TestObject,
    ];

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Returns_null_for_missing_tx()
    {
        Hash256? blockHash = _storage.FindBlockHash(Keccak.Zero);
        Assert.That(blockHash, Is.Null);
    }

    /// <summary>
    /// The receipt backfill keeps its lowest-inserted-block pointer in the legacy tx-hash keyed column. A lookup of
    /// that key is not a transaction and must not decode the pointer as a receipt. 24,600,000 is the mainnet ancient
    /// receipts barrier: RLP 0x84 0x01 0x77..., which used to fail as "expected a sequence prefix ... got 119".
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void FindBlockHash_returns_null_for_the_lowest_inserted_receipt_pointer_key()
    {
        _receiptsDb.GetColumnDb(ReceiptsColumns.Default)
            .Set(PersistentReceiptStorage.LowestInsertedReceiptBlockKey, Rlp.Encode(24_600_000UL));

        Assert.That(_storage.FindBlockHash(Keccak.Zero), Is.Null);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void FindBlockHash_returns_null_for_the_migration_progress_key()
    {
        _storage.MigratedBlockNumber = 24_600_000;

        Assert.That(_storage.FindBlockHash(Keccak.Compute(nameof(PersistentReceiptStorage.MigratedBlockNumber))), Is.Null);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void FindBlockHash_still_serves_a_receipt_stored_in_the_legacy_format()
    {
        TxReceipt receipt = Build.A.Receipt.WithBlockHash(TestItem.KeccakB).WithTransactionHash(TestItem.KeccakA).TestObject;
        _receiptsDb.GetColumnDb(ReceiptsColumns.Default)
            .Set(TestItem.KeccakA, new ReceiptStorageDecoder().Encode(receipt, RlpBehaviors.Storage));

        Assert.That(_storage.FindBlockHash(TestItem.KeccakA), Is.EqualTo(TestItem.KeccakB));
    }

    [Test]
    public void FindBlockHash_span_read_resolves_the_current_canonical_number([Values(0UL, 1UL, ulong.MaxValue)] ulong number)
    {
        IndexReadDb index = new();
        index.Set(TestItem.KeccakA, Rlp.Encode(number));
        PersistentReceiptStorage storage = CreateStorageWithIndex(index);
        _blockTree.FindBlockHash(number).Returns(TestItem.KeccakB);
        Assert.That(storage.FindBlockHash(TestItem.KeccakA), Is.EqualTo(TestItem.KeccakB));
        _blockTree.FindBlockHash(number).Returns(TestItem.KeccakC);
        Assert.That(storage.FindBlockHash(TestItem.KeccakA), Is.EqualTo(TestItem.KeccakC));
        _blockTree.FindBlockHash(number).Returns((Hash256?)null);
        Assert.That(storage.FindBlockHash(TestItem.KeccakA), Is.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(index.SpanReads, Is.EqualTo(3));
            Assert.That(index.Releases, Is.EqualTo(3));
            Assert.That(index.ArrayReads, Is.Zero);
        }
    }

    [Test]
    public void FindBlockHash_span_read_preserves_a_legacy_hash()
    {
        IndexReadDb index = new();
        index.Set(TestItem.KeccakA, TestItem.KeccakB.BytesToArray());
        PersistentReceiptStorage storage = CreateStorageWithIndex(index);
        Assert.That(storage.FindBlockHash(TestItem.KeccakA), Is.EqualTo(TestItem.KeccakB));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(index.SpanReads, Is.EqualTo(1));
            Assert.That(index.Releases, Is.EqualTo(1));
            Assert.That(index.ArrayReads, Is.Zero);
        }
    }

    [Test]
    public void FindBlockHash_does_not_read_receipts_to_fill_the_location_cache()
    {
        (PersistentReceiptStorage storage, IndexReadDb blocks) = CreateStorageWithTrackedBlocks();
        Block block = Build.A.Block.WithNumber(1).WithReceiptsRoot(TestItem.KeccakA)
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject).TestObject;
        Hash256 txHash = block.Transactions[0].Hash!;
        _blockTree.FindHeader(block.Hash!, Arg.Any<BlockTreeLookupOptions>()).Returns(block.Header);
        _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions).Set(txHash, block.Hash!.BytesToArray());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.FindBlockHash(txHash), Is.EqualTo(block.Hash));
            Assert.That(blocks.SpanReads, Is.Zero);
            Assert.That(blocks.ArrayReads, Is.Zero);
        }
    }

    [Test]
    public void FindBlockHash_missing_index_preserves_the_obsolete_receipt_fallback([Values] bool legacyReceipt)
    {
        IndexReadDb index = new();
        if (legacyReceipt)
        {
            TxReceipt receipt = Build.A.Receipt.WithBlockHash(TestItem.KeccakB).WithTransactionHash(TestItem.KeccakA).TestObject;
            _receiptsDb.GetColumnDb(ReceiptsColumns.Default)
                .Set(TestItem.KeccakA, new ReceiptStorageDecoder().Encode(receipt, RlpBehaviors.Storage));
        }
        PersistentReceiptStorage storage = CreateStorageWithIndex(index);
        Assert.That(storage.FindBlockHash(TestItem.KeccakA), Is.EqualTo(legacyReceipt ? TestItem.KeccakB : null));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(index.SpanReads, Is.EqualTo(1));
            Assert.That(index.Releases, Is.EqualTo(1));
            Assert.That(index.ArrayReads, Is.Zero);
        }
    }

    [Test]
    public void FindBlockHash_empty_rocksdb_index_falls_back_to_the_obsolete_receipt([Values] bool legacyReceipt)
    {
        using TempPath path = TempPath.GetTempDirectory();
        using IContainer container = CreateRocksDbContainer(path.Path);
        using IColumnsDb<ReceiptsColumns> columns = container.Resolve<IDbFactory>().CreateColumnsDb<ReceiptsColumns>(new DbSettings("Receipts", "receipts"));
        IDb index = columns.GetColumnDb(ReceiptsColumns.Transactions);
        index.Set(TestItem.KeccakA.Bytes, Array.Empty<byte>());
        if (legacyReceipt)
        {
            TxReceipt receipt = Build.A.Receipt.WithBlockHash(TestItem.KeccakB).WithTransactionHash(TestItem.KeccakA).TestObject;
            _receiptsDb.GetColumnDb(ReceiptsColumns.Default)
                .Set(TestItem.KeccakA, new ReceiptStorageDecoder().Encode(receipt, RlpBehaviors.Storage));
        }
        PersistentReceiptStorage storage = CreateStorageWithIndex(index);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(index.Get(TestItem.KeccakA), Is.EqualTo(Array.Empty<byte>()));
            Assert.That(storage.FindBlockHash(TestItem.KeccakA), Is.EqualTo(legacyReceipt ? TestItem.KeccakB : null));
        }
    }

    private static IEnumerable<byte[]> MalformedIndexValues() =>
    [
        [0x89, 1, 2, 3, 4, 5, 6, 7, 8, 9],
        Enumerable.Repeat((byte)0xc0, Hash256.Size + 1).ToArray()
    ];

    [Test]
    public void FindBlockHash_preserves_malformed_index_exceptions([ValueSource(nameof(MalformedIndexValues))] byte[] value)
    {
        IndexReadDb index = new();
        index.Set(TestItem.KeccakA, value);
        PersistentReceiptStorage storage = CreateStorageWithIndex(index);
        Exception? original = Assert.Catch(() =>
        {
            RlpReader reader = new(value);
            reader.DecodeULong<OffFlag>();
        });
        Assert.That(original, Is.Not.Null);
        Assert.That(() => storage.FindBlockHash(TestItem.KeccakA), Throws.TypeOf(original!.GetType()));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(index.SpanReads, Is.EqualTo(1));
            Assert.That(index.Releases, Is.EqualTo(1));
            Assert.That(index.ArrayReads, Is.Zero);
        }
    }

    [Test]
    public void FindBlockHash_preserves_oversized_values_with_a_valid_rlp_prefix([Values] bool rocksDb)
    {
        using TempPath path = TempPath.GetTempDirectory();
        using IContainer? container = rocksDb ? CreateRocksDbContainer(path.Path) : null;
        using IColumnsDb<ReceiptsColumns>? columns = container?.Resolve<IDbFactory>().CreateColumnsDb<ReceiptsColumns>(new DbSettings("Receipts", "receipts"));
        IndexReadDb trackedIndex = new();
        IDb index = columns?.GetColumnDb(ReceiptsColumns.Transactions) ?? trackedIndex;
        byte[] value = new byte[Hash256.Size + 1];
        value[0] = 1;
        index.Set(TestItem.KeccakA, value);
        PersistentReceiptStorage storage = CreateStorageWithIndex(index);
        _blockTree.FindBlockHash(1UL).Returns(TestItem.KeccakB);
        Hash256? result = storage.FindBlockHash(TestItem.KeccakA);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(TestItem.KeccakB));
            Assert.That(trackedIndex.SpanReads, Is.EqualTo(rocksDb ? 0 : 1));
            Assert.That(trackedIndex.Releases, Is.EqualTo(rocksDb ? 0 : 1));
            Assert.That(trackedIndex.ArrayReads, Is.Zero);
        }
    }

    [Test]
    public void FindBlockHash_releases_the_index_when_canonical_resolution_throws()
    {
        IndexReadDb index = new();
        index.Set(TestItem.KeccakA, Rlp.Encode(1UL));
        PersistentReceiptStorage storage = CreateStorageWithIndex(index);
        IOException failure = new("canonical lookup failure");
        _blockTree.FindBlockHash(1UL).Returns(_ => throw failure);
        Exception? thrown = Assert.Catch(() => storage.FindBlockHash(TestItem.KeccakA));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(index.SpanReads, Is.EqualTo(1));
            Assert.That(index.Releases, Is.EqualTo(1));
            Assert.That(index.ArrayReads, Is.Zero);
        }
    }

    [Test]
    public void FindBlockHash_propagates_io_errors_without_retrying()
    {
        IOException failure = new("index read failure");
        IndexReadDb index = new()
        {
            SpanFailure = failure
        };
        PersistentReceiptStorage storage = CreateStorageWithIndex(index);
        Exception? thrown = Assert.Catch(() => storage.FindBlockHash(TestItem.KeccakA));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(index.SpanReads, Is.EqualTo(1));
            Assert.That(index.Releases, Is.Zero);
            Assert.That(index.ArrayReads, Is.Zero);
        }
    }

    [Test]
    public async Task FindBlockHash_pending_index_precedes_the_cached_location_and_db_read([Values] bool compactIndex)
    {
        _receiptConfig.CompactTxIndex = compactIndex;
        IndexReadDb index = new() { SpanFailure = new IOException("must not read the index") };
        StatePersistenceBarrier barrier = new();
        await using DeferredBlockDataWriter writer = DeferredWriteTestHelpers.ManualWriter(barrier);
        PersistentReceiptStorage storage = CreateStorageWithIndex(index, writer, barrier);
        (Block block, TxReceipt[] _) = PrepareBlock();
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));
        writer.Drain();
        Hash256 hash = block.Transactions[0].Hash!;
        Hash256 oldCanonicalHash = block.Hash!;
        Assert.That(storage.FindBlockHash(hash), Is.EqualTo(oldCanonicalHash));

        // Keep the old cached height canonical while a different-height location is still pending.
        Block pendingBlock = Build.A.Block
            .WithNumber(block.Number + 1)
            .WithTransactions(block.Transactions)
            .WithReceiptsRoot(TestItem.KeccakB)
            .TestObject;
        PrepareBlock(pendingBlock);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(pendingBlock));
        Assert.That(storage.FindBlockHash(hash), Is.EqualTo(pendingBlock.Hash));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(index.SpanReads, Is.Zero);
            Assert.That(index.Releases, Is.Zero);
            Assert.That(index.ArrayReads, Is.Zero);
        }
    }

    [Test]
    public async Task FindBlockHash_serves_a_processed_block_without_reading_the_index([Values] bool compactIndex)
    {
        _receiptConfig.CompactTxIndex = compactIndex;
        // The index written lands outside the one read, which stays empty, so a hit can only come from the cache.
        IndexReadDb index = new();
        StatePersistenceBarrier barrier = new();
        await using DeferredBlockDataWriter writer = DeferredWriteTestHelpers.ManualWriter(barrier);
        PersistentReceiptStorage storage = CreateStorageWithIndex(index, writer, barrier);
        (Block block, TxReceipt[] _) = PrepareBlock();
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));
        writer.Drain();
        Hash256 hash = block.Transactions[0].Hash!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.FindBlockHash(hash), Is.EqualTo(block.Hash));
            Assert.That(index.SpanReads, Is.Zero);
        }

        _blockTree.FindBlockHash(block.Number).Returns(TestItem.KeccakC);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.FindBlockHash(hash), Is.Null, "a block no longer canonical is left to the index");
            Assert.That(index.SpanReads, Is.EqualTo(1));
        }
    }

    [Test]
    public void FindBlockHash_does_not_serve_a_synchronously_warmed_location_after_receipt_removal()
    {
        (Block block, TxReceipt[] _) = PrepareBlock();
        _blockTree.FindBestSuggestedHeader().Returns(block.Header);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));

        _storage.RemoveReceipts(block);

        Assert.That(_storage.FindBlockHash(block.Transactions[0].Hash!), Is.Null);
    }

    [Test]
    public void Migration_index_deletion_drops_a_warmed_location_but_keeps_receipts()
    {
        _receiptConfig.TxLookupLimit = 10ul;
        CreateStorage();
        (Block block, TxReceipt[] receipts) = InsertBlock();
        _blockTree.FindBestSuggestedHeader().Returns(block.Header);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));
        Hash256 transactionHash = receipts[0].TxHash!;

        Hash256? warmedBlockHash = _storage.FindBlockHash(transactionHash);
        ((IReceiptMigrationStore)_storage).DeleteTransactionIndexForMigration(block.Number, [transactionHash]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warmedBlockHash, Is.EqualTo(block.Hash));
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.EqualTo(block.Number + 1));
            Assert.That(_storage.FindBlockHash(transactionHash), Is.Null);
            Assert.That(_storage.HasBlock(block.Number, block.Hash!), Is.True);
            Assert.That(_storage.Get(block), Is.Not.Empty);
        }
    }

    [Test]
    public void FindBlockHash_does_not_cache_the_location_it_read()
    {
        (Block block, TxReceipt[] _) = InsertBlock();
        Hash256 hash = block.Transactions[0].Hash!;
        IDb transactions = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        byte[] entry = transactions[hash.Bytes]!;

        Assert.That(_storage.FindBlockHash(hash), Is.EqualTo(block.Hash));
        transactions.Remove(hash.Bytes);
        Assert.That(_storage.FindBlockHash(hash), Is.Null, "the removed index entry is not served from a stale cache");

        transactions[hash.Bytes] = entry;
        _storage.RemoveReceipts(block);
        Assert.That(_storage.FindBlockHash(hash), Is.Null);
    }

    [Test]
    public void FindBlockHash_reads_the_index_again_once_the_cached_block_is_not_canonical([Values] bool compactIndex)
    {
        _receiptConfig.CompactTxIndex = compactIndex;
        IndexReadDb index = new();
        PersistentReceiptStorage storage = CreateStorageWithIndex(index);
        (Block block, TxReceipt[] _) = PrepareBlock();
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));
        Hash256 hash = block.Transactions[0].Hash!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.FindBlockHash(hash), Is.EqualTo(block.Hash));
            Assert.That(index.SpanReads, Is.Zero);
        }

        _blockTree.FindBlockHash(block.Number).Returns(TestItem.KeccakC);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.FindBlockHash(hash), Is.EqualTo(compactIndex ? TestItem.KeccakC : block.Hash));
            Assert.That(index.SpanReads, Is.EqualTo(1));
        }
    }

    [Test]
    public void FindBlockHash_does_not_cache_a_block_that_does_not_hold_the_transaction()
    {
        (Block block, TxReceipt[] _) = InsertBlock();
        Hash256 hash = block.Transactions[0].Hash!;
        IDb transactions = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        // A number entry left by a reorganisation names the block now canonical at that height.
        Block other = Build.A.Block.WithNumber(block.Number).WithReceiptsRoot(TestItem.KeccakA).WithExtraData([1])
            .WithTransactions(Build.A.Transaction.WithNonce(5).SignedAndResolved().TestObject).TestObject;
        InsertBlock(other);
        transactions[hash.Bytes] = Rlp.Encode(block.Number);

        Assert.That(_storage.FindBlockHash(hash), Is.EqualTo(other.Hash));
        transactions.Remove(hash.Bytes);
        Assert.That(_storage.FindBlockHash(hash), Is.Null);
    }

    [Test]
    public void Receipts_cache_holds_the_configured_number_of_blocks()
    {
        _receiptConfig.ReceiptsCacheSize = 2;
        CreateStorage();
        Block[] blocks = new Block[3];
        for (int i = 0; i < blocks.Length; i++)
        {
            (blocks[i], _) = InsertBlock(Build.A.Block.WithNumber((ulong)i + 1).WithReceiptsRoot(TestItem.KeccakA)
                .WithTransactions(Build.A.Transaction.WithNonce((ulong)i).SignedAndResolved().TestObject).TestObject);
        }

        // Only the cached blocks are still served once the stored receipts are gone.
        foreach (Block block in blocks)
        {
            _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks).Remove(StoredReceiptsKey(block));
            _flatFiles.Delete(block.Number, block.Hash!.ValueHash256);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.Get(blocks[0]), Is.Empty);
            Assert.That(_storage.Get(blocks[1]), Has.Length.EqualTo(1));
            Assert.That(_storage.Get(blocks[2]), Has.Length.EqualTo(1));
        }
    }

    private static IContainer CreateRocksDbContainer(string path)
    {
        InitConfig initConfig = new() { BaseDbPath = path };
        return new ContainerBuilder()
            .AddModule(new DbModule(initConfig, new ReceiptConfig(), new SyncConfig()))
            .AddSingleton<IDbConfig>(new DbConfig())
            .AddSingleton<IInitConfig>(initConfig)
            .AddSingleton<IPruningConfig>(new PruningConfig())
            .AddSingleton<IHardwareInfo>(new TestHardwareInfo(1.GiB))
            .AddSingleton<IFileSystem>(new RealFileSystem())
            .AddSingleton<ILogManager>(LimboLogs.Instance)
            .Build();
    }

    private PersistentReceiptStorage CreateStorageWithIndex(IDb index, IDeferredBlockDataWriter? writer = null, IStatePersistenceBarrier? barrier = null)
    {
        IColumnsDb<ReceiptsColumns> columns = Substitute.For<IColumnsDb<ReceiptsColumns>>();
        columns.GetColumnDb(Arg.Any<ReceiptsColumns>()).Returns(call =>
            call.Arg<ReceiptsColumns>() == ReceiptsColumns.Transactions ? index : _receiptsDb.GetColumnDb(call.Arg<ReceiptsColumns>()));
        columns.StartWriteBatch().Returns(_ => _receiptsDb.StartWriteBatch());
        return new PersistentReceiptStorage(columns, TestTieredBlockDataStore.DatabaseOnly(columns.GetColumnDb(ReceiptsColumns.Blocks)), _specProvider, _receiptsRecovery, _blockTree, _blockStore,
            _receiptConfig, _decoder, writer, barrier, _logManager);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Receipt_reads_from_a_native_store_decode_before_releasing_the_pinned_value()
    {
        PinnedReadDb blocks = new();
        PinnedReadDb legacy = new();
        TxReceipt legacyReceipt = Build.A.Receipt.WithBlockHash(TestItem.KeccakB).WithTransactionHash(TestItem.KeccakA).TestObject;
        legacy.Set(TestItem.KeccakA, new ReceiptStorageDecoder().Encode(legacyReceipt, RlpBehaviors.Storage));
        IColumnsDb<ReceiptsColumns> columns = Substitute.For<IColumnsDb<ReceiptsColumns>>();
        columns.GetColumnDb(Arg.Any<ReceiptsColumns>()).Returns(call => call.Arg<ReceiptsColumns>() switch
        {
            ReceiptsColumns.Blocks => blocks,
            ReceiptsColumns.Default => legacy,
            _ => _receiptsDb.GetColumnDb(call.Arg<ReceiptsColumns>())
        });
        columns.StartWriteBatch().Returns(_ => _receiptsDb.StartWriteBatch());
        PersistentReceiptStorage storage = new(columns, TestTieredBlockDataStore.DatabaseOnly(columns.GetColumnDb(ReceiptsColumns.Blocks)), _specProvider, _receiptsRecovery, _blockTree, _blockStore,
            _receiptConfig, _decoder, logManager: _logManager)
        { MigratedBlockNumber = 0 };
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        storage.Insert(block, receipts);
        storage.ClearCache();
        _blockTree.FindBlock(block.Hash!).Returns((Block?)null);
        _blockTree.FindHeader(block.Hash!, Arg.Any<BlockTreeLookupOptions>()).Returns(block.Header);

        Hash256? legacyBlockHash = storage.FindBlockHash(TestItem.KeccakA);
        TxReceipt[] retained = storage.Get(block.Hash!);
        _blockTree.FindBlock(block.Hash!).Returns(block);
        TxReceipt?[] migrated = ((IReceiptMigrationStore)storage).GetForMigration(block.Number, block.Hash!);
        bool found = storage.TryGetReceipt(new ReceiptRecoveryBlock(block), receipts[0].TxHash!, out TxReceipt? single, out _, out _);
        TxReceipt[] read = storage.Get(block);
        TxReceipt[] missing = storage.Get(Build.A.Block.WithNumber(9).WithReceiptsRoot(TestItem.KeccakA).TestObject);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(migrated.Single()!.GasUsedTotal, Is.EqualTo(receipts[0].GasUsedTotal));
            Assert.That(found, Is.EqualTo(useCompactReceipts));
            Assert.That(single?.GasUsedTotal, Is.EqualTo(useCompactReceipts ? receipts[0].GasUsedTotal : null));
            Assert.That(read.Single().GasUsedTotal, Is.EqualTo(receipts[0].GasUsedTotal));
            Assert.That(missing, Is.Empty);
            Assert.That(legacyBlockHash, Is.EqualTo(TestItem.KeccakB));
            Assert.That(retained.SingleOrDefault()?.GasUsedTotal, Is.EqualTo(useCompactReceipts ? null : receipts[0].GasUsedTotal));
            Assert.That(blocks.Lent, Is.EqualTo(4));
            Assert.That(blocks.Outstanding, Is.Zero);
            Assert.That(legacy.Lent, Is.EqualTo(1));
            Assert.That(legacy.Outstanding, Is.Zero);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Transaction_index_and_network_receipt_reads_from_a_native_store_finish_before_releasing_the_pinned_value()
    {
        PinnedReadDb blocks = new();
        IColumnsDb<ReceiptsColumns> columns = Substitute.For<IColumnsDb<ReceiptsColumns>>();
        columns.GetColumnDb(Arg.Any<ReceiptsColumns>()).Returns(call => call.Arg<ReceiptsColumns>() == ReceiptsColumns.Blocks
            ? blocks
            : _receiptsDb.GetColumnDb(call.Arg<ReceiptsColumns>()));
        columns.StartWriteBatch().Returns(_ => _receiptsDb.StartWriteBatch());
        PersistentReceiptStorage storage = new(columns, TestTieredBlockDataStore.DatabaseOnly(columns.GetColumnDb(ReceiptsColumns.Blocks)), _specProvider, _receiptsRecovery, _blockTree, _blockStore,
            _receiptConfig, _decoder, logManager: _logManager);
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).WithType(TxType.EIP1559).SignedAndResolved().TestObject).WithReceiptsRoot(TestItem.KeccakA).TestObject;
        storage.Insert(block, CreateReceipts());
        ReceiptMessageDecoder decoder = new();
        byte[] expected = RlpTestHelper.EncodeSequence([.. storage.Get(block).Select(receipt => decoder.Encode(receipt, RlpBehaviors.Eip658Receipts))]);
        storage.ClearCache();
        _blockStore.GetOwnedRlp(block.Number, block.Hash!).Returns(_ => ArrayMemoryManager.From(new BlockDecoder().Encode(block)));
        int lentBefore = blocks.Lent;
        using ArrayPoolList<byte> encoded = new(0);

        int index = storage.FindTransactionIndex(block, block.Transactions[1].Hash!);
        bool served = storage.TryAppendNetworkReceipts(block.Header, withBloom: true, encoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(index, Is.EqualTo(useCompactReceipts ? 1 : -1));
            Assert.That(served, Is.EqualTo(useCompactReceipts));
            Assert.That(encoded.AsSpan().ToArray(), Is.EqualTo(served ? expected : []));
            Assert.That(blocks.Lent - lentBefore, Is.EqualTo(useCompactReceipts ? 2 : 1));
            Assert.That(blocks.Outstanding, Is.Zero);
        }
    }

    private sealed class PinnedReadDb : TestMemDb, IReadOnlyNativeKeyValueStore
    {
        private readonly Dictionary<nint, byte[]> _borrowed = [];
        public int Lent { get; private set; }
        public int Outstanding => _borrowed.Count;

        public ReadOnlySpan<byte> GetNativeSlice(scoped ReadOnlySpan<byte> key, out nint handle, ReadFlags flags = ReadFlags.None)
        {
            byte[]? stored = Get(key, flags);
            if (stored is null)
            {
                handle = 0;
                return null;
            }

            // Pinned, as a native slice does not move while it is lent.
            byte[] value = GC.AllocateUninitializedArray<byte>(stored.Length, pinned: true);
            stored.CopyTo(value, 0);

            handle = ++Lent;
            _borrowed.Add(handle, value);
            return value;
        }

        public void DangerousReleaseHandle(nint handle)
        {
            Assert.That(_borrowed.Remove(handle, out byte[]? value), Is.True);
            value.AsSpan().Fill(0xff);
        }
    }

    private sealed class IndexReadDb : TestMemDb, IReadOnlyKeyValueStore
    {
        private byte[]? _borrowed;
        public int SpanReads { get; private set; }
        public int Releases { get; private set; }
        public int ArrayReads { get; private set; }
        public Exception? SpanFailure { get; init; }

        public override byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            ArrayReads++;
            return base.Get(key, flags);
        }

        Span<byte> IReadOnlyKeyValueStore.GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags)
        {
            SpanReads++;
            if (SpanFailure is not null) throw SpanFailure;
            _borrowed = base.Get(key, flags)?.ToArray();
            return _borrowed.AsSpan();
        }

        void IReadOnlyKeyValueStore.DangerousReleaseMemory(in ReadOnlySpan<byte> span)
        {
            Assert.That(span.IsNull(), Is.EqualTo(_borrowed is null));
            Releases++;
            if (_borrowed is not null) _borrowed.AsSpan().Fill(0xff);
            _borrowed = null;
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ReceiptsIterator_does_not_throw_on_empty_span()
    {
        _storage.TryGetReceiptsIterator(1, Keccak.Zero, out ReceiptsIterator iterator);
        Assert.That(iterator.TryGetNext(out _), Is.False);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ReceiptsIterator_does_not_throw_on_null()
    {
        _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks).Set(Keccak.Zero, null!);
        _storage.TryGetReceiptsIterator(1, Keccak.Zero, out ReceiptsIterator iterator);
        Assert.That(iterator.TryGetNext(out _), Is.False);
    }

    [TestCase(new byte[] { 0x01 })]
    [TestCase(new byte[] { ReceiptArrayStorageDecoder.CompactEncodingWithTxHashes, 0x83, 1, 2, 3 })]
    [MaxTime(Timeout.MaxTestTime)]
    public void ReceiptsIterator_releases_a_malformed_stored_value(byte[] stored)
    {
        (PersistentReceiptStorage storage, PinnedReadDb blocks) = CreateStorageOver(new PinnedReadDb());
        (Block block, _) = PrepareBlock();
        blocks.Set(StoredReceiptsKey(block), stored);

        Assert.Catch<RlpReaderException>(() => storage.TryGetReceiptsIterator(block.Number, block.Hash!, out _));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks.Lent, Is.EqualTo(1));
            Assert.That(blocks.Outstanding, Is.Zero);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ReceiptsIterator_keeps_a_well_formed_stored_value_until_disposed()
    {
        (PersistentReceiptStorage storage, PinnedReadDb blocks) = CreateStorageOver(new PinnedReadDb());
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        storage.Insert(block, receipts);
        storage.ClearCache();

        Assert.That(storage.TryGetReceiptsIterator(block.Number, block.Hash!, out ReceiptsIterator iterator), Is.True);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(iterator.TryGetNext(out TxReceiptStructRef receipt), Is.True);
                Assert.That(receipt.GasUsedTotal, Is.EqualTo(receipts[0].GasUsedTotal));
                Assert.That(blocks.Lent, Is.EqualTo(1));
                Assert.That(blocks.Outstanding, Is.EqualTo(1));
            }
        }
        finally
        {
            iterator.Dispose();
        }

        Assert.That(blocks.Outstanding, Is.Zero);
    }

    [Test]
    public void ReceiptsIterator_keeps_the_native_value_until_disposed([Values] bool legacyKey)
    {
        (PersistentReceiptStorage storage, PinnedReadDb blocks) = CreateStorageOver(new PinnedReadDb());
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        storage.Insert(block, receipts);
        storage.ClearCache();
        if (legacyKey)
        {
            blocks.Set(block.Hash!, blocks.Get(StoredReceiptsKey(block))!);
            blocks.Set(StoredReceiptsKey(block), []);
        }

        Assert.That(storage.TryGetReceiptsIterator(block.Number, block.Hash!, out ReceiptsIterator iterator), Is.True);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(blocks.Outstanding, Is.EqualTo(1));
                Assert.That(iterator.TryGetNext(out TxReceiptStructRef receipt), Is.True);
                Assert.That(receipt.GasUsedTotal, Is.EqualTo(receipts[0].GasUsedTotal));
            }
        }
        finally
        {
            iterator.Dispose();
        }

        Assert.That(blocks.Outstanding, Is.Zero);
    }

    [Test]
    public void ReceiptsIterator_releases_an_empty_or_malformed_native_value([Values] bool malformed)
    {
        (PersistentReceiptStorage storage, PinnedReadDb blocks) = CreateStorageOver(new PinnedReadDb());
        (Block block, _) = PrepareBlock();
        blocks.Set(block.Hash!, malformed ? [0x01] : []);

        if (malformed)
        {
            Assert.Catch<RlpReaderException>(() => storage.TryGetReceiptsIterator(block.Number, block.Hash!, out _));
        }
        else
        {
            Assert.That(storage.TryGetReceiptsIterator(block.Number, block.Hash!, out ReceiptsIterator iterator), Is.True);
            using ReceiptsIterator empty = iterator;
            Assert.That(empty.TryGetNext(out _), Is.False);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks.Lent, Is.EqualTo(1));
            Assert.That(blocks.Outstanding, Is.Zero);
        }
    }

    private (PersistentReceiptStorage Storage, IndexReadDb Blocks) CreateStorageWithTrackedBlocks() => CreateStorageOver(new IndexReadDb());

    private (PersistentReceiptStorage Storage, TDb Blocks) CreateStorageOver<TDb>(TDb blocks) where TDb : IDb
    {
        IColumnsDb<ReceiptsColumns> columns = Substitute.For<IColumnsDb<ReceiptsColumns>>();
        columns.GetColumnDb(Arg.Any<ReceiptsColumns>()).Returns(call => call.Arg<ReceiptsColumns>() == ReceiptsColumns.Blocks
            ? blocks
            : _receiptsDb.GetColumnDb(call.Arg<ReceiptsColumns>()));
        columns.StartWriteBatch().Returns(_ => _receiptsDb.StartWriteBatch());
        PersistentReceiptStorage storage = new(columns, TestTieredBlockDataStore.DatabaseOnly(columns.GetColumnDb(ReceiptsColumns.Blocks)), _specProvider, _receiptsRecovery, _blockTree, _blockStore,
            _receiptConfig, _decoder, logManager: _logManager)
        { MigratedBlockNumber = 0 };
        return (storage, blocks);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Get_returns_empty_on_empty_span() =>
        Assert.That(_storage.Get(Keccak.Zero), Is.EqualTo(Array.Empty<TxReceipt>()));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Migration_read_preserves_legacy_missing_receipts()
    {
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        TxReceipt[] legacyReceipts = [receipts[0], null!];
        using ArrayPoolSpan<byte> encoded = _decoder.EncodeToArrayPoolSpan(legacyReceipts, RlpBehaviors.Storage);
        Hash256 blockHash = block.Hash ?? throw new AssertionException("Test block hash is missing.");
        byte[] encodedBytes = ((ReadOnlySpan<byte>)encoded).ToArray();
        ReadOnlySpan<byte> encodedSpan = encodedBytes;
        Assert.That(_decoder.DecodeAllowingMissing(in encodedSpan), Has.Length.EqualTo(2));

        _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)[blockHash.Bytes] = encodedBytes;
        _storage.ClearCache();
        Assert.That(_storage.Get(blockHash), Has.Length.EqualTo(1));

        TxReceipt?[] migrationReceipts = ((IReceiptMigrationStore)_storage)
            .GetForMigration(block.Number, blockHash);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(migrationReceipts, Has.Length.EqualTo(2));
            Assert.That(migrationReceipts[0], Is.Not.Null);
            Assert.That(migrationReceipts[1], Is.Null);
        }
    }

    [TestCase(true, 1)]
    [TestCase(false, 0)]
    [MaxTime(Timeout.MaxTestTime)]
    public void Get_logs_legacy_receipt_count_mismatch_only_on_recovering_reads(bool recover, int expectedWarnings)
    {
        Block block = Build.A.Block
            .WithNumber(1)
            .WithTransactions(
                Build.A.Transaction.SignedAndResolved().TestObject,
                Build.A.Transaction.SignedAndResolved().TestObject,
                Build.A.Transaction.SignedAndResolved().TestObject)
            .WithReceiptsRoot(TestItem.KeccakA)
            .TestObject;
        PrepareBlock(block);
        TxReceipt[] legacyReceipts =
        [
            Build.A.Receipt.WithCalculatedBloom().TestObject,
            null!,
            Build.A.Receipt.WithCalculatedBloom().TestObject
        ];
        byte[] encoded = _decoder.Encode(legacyReceipts, RlpBehaviors.Storage);
        _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)[block.Hash!.Bytes] = encoded;

        TxReceipt[] receipts = _storage.Get(block, recover);

        Assert.That(receipts, Has.Length.EqualTo(1));
        _logger.Received(expectedWarnings).Warn(Arg.Is<string>(message =>
            message.Contains(block.ToString(Block.Format.FullHashAndNumber)) &&
            message.Contains("decoded 1 for 3 transactions")));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Adds_and_retrieves_receipts_for_block()
    {
        (Block? block, TxReceipt[]? receipts) = InsertBlock();

        _storage.ClearCache();
        _storage.Get(block).AssertEquivalentTo(receipts, nameof(TxReceipt.Error));
        // second should be from cache
        _storage.Get(block).AssertEquivalentTo(receipts, nameof(TxReceipt.Error));
    }

    [Test]
    public void Get_serves_zero_length_blooms_after_eip7668([Values] bool eip7668)
    {
        _specProvider.NextForkSpec = eip7668 ? new OverridableReleaseSpec(Bogota.Instance) { IsEip7668Enabled = true } : Bogota.Instance;
        // The storage reads whether the chain ever schedules EIP-7668 on construction.
        CreateStorage();
        (Block block, _) = PrepareBlock();
        // A receipt synced without a bloom would compute one lazily on read.
        TxReceipt receipt = Build.A.Receipt.WithLogs(new LogEntry(TestItem.AddressA, [], [TestItem.KeccakA])).TestObject;
        receipt.Bloom = null;

        _storage.Insert(block, [receipt]);
        _storage.ClearCache();

        Assert.That(_storage.Get(block).Select(static r => r.Bloom.IsZeroLength), Is.All.EqualTo(eip7668));
    }

    [Test]
    public void TryGetReceipt_matches_the_receipt_Get_recovers([Values] bool eip7668, [Values] bool eip8116, [Values] bool fromRlp, [Values] bool storeTxHashes)
    {
        _specProvider.NextForkSpec = new OverridableReleaseSpec(Bogota.Instance) { IsEip7668Enabled = eip7668, IsEip8116Enabled = eip8116 };
        CreateStorage();
        LogEntry log = new(TestItem.AddressA, [1, 2], [TestItem.KeccakA]);
        Block block = Build.A.Block.WithNumber(1).WithReceiptsRoot(TestItem.KeccakA).WithTransactions(
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).WithType(TxType.EIP1559).WithMaxFeePerGas(2).WithTo(null).WithCode([0x00]).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(3).SignedAndResolved().TestObject).TestObject;
        PrepareBlock(block);
        TxReceipt[] receipts = WithTransactionHashes(block,
            Build.A.Receipt.WithLogs(log, log).WithGasUsedTotal(30_000).TestObject,
            Build.A.Receipt.WithStatusCode(StatusCode.Failure).WithGasUsedTotal(80_000).TestObject,
            Build.A.Receipt.WithLogs(log).WithGasUsedTotal(110_000).TestObject,
            Build.A.Receipt.WithGasUsedTotal(131_000).TestObject);
        WriteStoredReceipts(block, receipts, storeTxHashes);

        ClearSendersAndCache();
        TxReceipt[] expected = _storage.Get(block);
        Address?[] senders = block.Transactions.Select(static tx => tx.SenderAddress).ToArray();
        for (int i = 0; i < receipts.Length; i++)
        {
            ClearSendersAndCache();
            ReceiptRecoveryBlock recoveryBlock = RecoveryBlock(block, fromRlp);
            bool served = _storage.TryGetReceipt(recoveryBlock, block.Transactions[i].Hash!, out TxReceipt? receipt, out int txIndex, out int logIndexStart);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(recoveryBlock.GetNextTransactionValueHash(), Is.EqualTo(block.Transactions[0].Hash!.ValueHash256), "the caller's cursor must not advance");
                Assert.That(served, Is.EqualTo(useCompactReceipts));
            }
            if (!served) continue;
            receipt.AssertEquivalentTo(expected[i]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(txIndex, Is.EqualTo(i));
                Assert.That(logIndexStart, Is.EqualTo(expected.GetBlockLogFirstIndex(i)));
            }
            if (!fromRlp) Assert.That(block.Transactions[i].SenderAddress, Is.EqualTo(senders[i]));
        }

        ClearSendersAndCache();
#pragma warning disable NUnit2045 // Each state transition must succeed before the following operation or state check.
        Assert.That(_storage.TryGetReceipt(RecoveryBlock(block, fromRlp), TestItem.KeccakH, out _, out _, out _), Is.False, "a transaction outside the block");
#pragma warning restore NUnit2045
        Assert.That(_storage.TryGetReceipt(RecoveryBlock(block, fromRlp), block.Transactions[0].Hash!, out _, out _, out _), Is.False, "a repeat lookup in one block is served by Get, which caches its receipts");

        TxReceipt[] cached = _storage.Get(block);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.TryGetReceipt(RecoveryBlock(block, fromRlp), block.Transactions[2].Hash!, out TxReceipt? fromCache, out int cachedIndex, out int cachedLogIndexStart), Is.True);
            Assert.That(fromCache, Is.SameAs(cached[2]));
            Assert.That(cachedIndex, Is.EqualTo(2));
            Assert.That(cachedLogIndexStart, Is.EqualTo(cached.GetBlockLogFirstIndex(2)));
        }

        void ClearSendersAndCache()
        {
            foreach (Transaction tx in block.Transactions) tx.SenderAddress = null;
            _storage.ClearCache();
        }
    }

    [Test]
    public void TryGetReceipt_falls_back_to_Get_on_a_repeat_lookup_in_interleaved_blocks([Values] bool storeTxHashes)
    {
        CreateStorage();
        Block[] blocks = [InsertTwoTransactionBlock(1), InsertTwoTransactionBlock(2)];
        _storage.ClearCache();

        foreach (Block block in blocks)
        {
            Assert.That(_storage.TryGetReceipt(new ReceiptRecoveryBlock(block), block.Transactions[0].Hash!, out _, out _, out _), Is.EqualTo(useCompactReceipts));
        }

        foreach (Block block in blocks)
        {
            Assert.That(_storage.TryGetReceipt(new ReceiptRecoveryBlock(block), block.Transactions[1].Hash!, out _, out _, out _), Is.False, $"a repeat lookup in block {block.Number} is served by Get");
        }

        Block InsertTwoTransactionBlock(ulong number)
        {
            Block block = Build.A.Block.WithNumber(number).WithReceiptsRoot(TestItem.KeccakA).WithTransactions(
                Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
                Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject).TestObject;
            PrepareBlock(block);
            WriteStoredReceipts(block, WithTransactionHashes(block, Build.A.Receipt.WithGasUsedTotal(21_000).TestObject, Build.A.Receipt.WithGasUsedTotal(42_000).TestObject), storeTxHashes);
            return block;
        }
    }

    [Test]
    public void TryGetReceipt_falls_back_to_Get_when_stored_receipts_do_not_match_the_transactions([Values] bool emptyItem, [Values] bool storeTxHashes, [Values] bool fromRlp)
    {
        Block block = Build.A.Block.WithNumber(1).WithReceiptsRoot(TestItem.KeccakA).WithTransactions(
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject).TestObject;
        PrepareBlock(block);
        TxReceipt receipt = Build.A.Receipt.WithTransactionHash(block.Transactions[0].Hash).WithGasUsedTotal(21_000).TestObject;
        TxReceipt[] stored = emptyItem ? [receipt, null!, receipt] : [receipt, receipt];
        WriteStoredReceipts(block, stored, storeTxHashes);

        Assert.That(_storage.TryGetReceipt(RecoveryBlock(block, fromRlp), block.Transactions[0].Hash!, out _, out _, out _), Is.False);
    }

    [Test]
    public void TryGetReceipt_without_hash_prefix_recovers_unsigned_transactions(
        [Values(TxType.Legacy, TxType.EIP1559)] TxType type, [Values] bool fromRlp)
    {
        Transaction[] transactions = new Transaction[3];
        TxReceipt[] receipts = new TxReceipt[3];
        for (int i = 0; i < transactions.Length; i++)
        {
            transactions[i] = Build.A.Transaction.WithNonce(i).WithType(type).WithMaxFeePerGas(2).TestObject;
            transactions[i].Hash = transactions[i].CalculateHash();
            receipts[i] = Build.A.Receipt.WithSender(TestItem.AddressA).WithGasUsedTotal((ulong)(21_000 * (i + 1))).TestObject;
        }
        Block block = Build.A.Block.WithNumber(1).WithReceiptsRoot(TestItem.KeccakA).WithTransactions(transactions).TestObject;
        PrepareBlock(block);
        WriteStoredReceipts(block, ReceiptArrayStorageDecoder.WithoutTxHashes.Encode(receipts, RlpBehaviors.Storage));

        for (int i = 0; i < transactions.Length; i++)
        {
            _storage.ClearCache();
            bool served = _storage.TryGetReceipt(RecoveryBlock(block, fromRlp), transactions[i].Hash!, out TxReceipt? receipt, out int txIndex, out int logIndexStart);
            Assert.That(served, Is.True);
            TxReceipt[] expected = _storage.Get(block);
            receipt.AssertEquivalentTo(expected[i]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(txIndex, Is.EqualTo(i));
                Assert.That(logIndexStart, Is.EqualTo(expected.GetBlockLogFirstIndex(i)));
            }
        }
    }

    [Test]
    public void TryGetReceipt_without_hash_prefix_leaves_the_body_lease_owned_by_the_caller()
    {
        Block block = Build.A.Block.WithNumber(1).WithReceiptsRoot(TestItem.KeccakA).WithTransactions(
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject).TestObject;
        PrepareBlock(block);
        WriteStoredReceipts(block, ReceiptArrayStorageDecoder.WithoutTxHashes.Encode(
            [Build.A.Receipt.WithGasUsedTotal(21_000).TestObject, Build.A.Receipt.WithGasUsedTotal(42_000).TestObject], RlpBehaviors.Storage));
        RecoveryMemory owner = new([.. TxDecoder.Instance.Encode(block.Transactions[0]), .. TxDecoder.Instance.Encode(block.Transactions[1])]);
        ReceiptRecoveryBlock recoveryBlock = new(owner, block.Header, owner.Memory, 2);
        try
        {
            Assert.That(_storage.TryGetReceipt(recoveryBlock, block.Transactions[1].Hash!, out _, out int index, out _), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(index, Is.EqualTo(1));
                Assert.That(owner.DisposeCount, Is.Zero);
                Assert.That(recoveryBlock.GetNextTransactionValueHash(), Is.EqualTo(block.Transactions[0].Hash!.ValueHash256));
            }
        }
        finally
        {
            recoveryBlock.Dispose();
        }
        Assert.That(owner.DisposeCount, Is.EqualTo(1));
    }

    private sealed class RecoveryMemory(byte[] bytes, Action? disposed = null) : MemoryManager<byte>
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public override Span<byte> GetSpan() => bytes;
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing)
        {
            Interlocked.Increment(ref _disposeCount);
            disposed?.Invoke();
        }
    }

    [Test]
    public void TryGetReceipt_does_not_scan_body_when_nonempty_hash_prefix_misses()
    {
        (Block block, _) = PrepareBlock();
        TxReceipt[] receipts = [Build.A.Receipt.WithTransactionHash(TestItem.KeccakH).WithGasUsedTotal(21_000).TestObject];
        WriteStoredReceipts(block, ReceiptArrayStorageDecoder.Instance.Encode(receipts, RlpBehaviors.Storage));

        Assert.That(_storage.TryGetReceipt(new ReceiptRecoveryBlock(block), block.Transactions[0].Hash!, out _, out _, out _), Is.False);
    }

    [Test]
    public void TryGetReceipt_without_hash_prefix_rejects_malformed_transaction_envelopes(
        [Values("c0", "8200c0", "b80101")] string malformedHex, [Values] bool beforeTarget)
    {
        (Block block, _) = PrepareBlock();
        byte[] malformed = Bytes.FromHexString(malformedHex);
        byte[] transactions = beforeTarget ? [.. malformed, .. TxDecoder.Instance.Encode(block.Transactions[0])] : malformed;
        ReceiptRecoveryBlock recoveryBlock = new(null, block.Header, transactions, beforeTarget ? 2 : 1);
        TxReceipt receipt = Build.A.Receipt.WithGasUsedTotal(21_000).TestObject;
        TxReceipt[] receipts = beforeTarget ? [receipt, receipt] : [receipt];
        WriteStoredReceipts(block, ReceiptArrayStorageDecoder.WithoutTxHashes.Encode(receipts, RlpBehaviors.Storage));

        Assert.Catch<RlpReaderException>(() => _storage.TryGetReceipt(recoveryBlock, block.Transactions[0].Hash!, out _, out _, out _));
    }

    [Test]
    public void TryGetReceipt_without_hash_prefix_still_decodes_the_target_transaction_fields()
    {
        (Block block, _) = PrepareBlock();
        byte[] transaction = RlpTestHelper.EncodeSequence(Rlp.Encode(0), Rlp.Encode(1), Rlp.Encode(21_000), Rlp.Encode(new byte[] { 1 }),
            Rlp.Encode(0), RlpTestHelper.OfEmptyByteArray, Rlp.Encode(27), Rlp.Encode(1), Rlp.Encode(1));
        ReceiptRecoveryBlock recoveryBlock = new(null, block.Header, transaction, 1);
        WriteStoredReceipts(block, ReceiptArrayStorageDecoder.WithoutTxHashes.Encode(
            [Build.A.Receipt.WithGasUsedTotal(21_000).TestObject], RlpBehaviors.Storage));

        Assert.Catch<RlpReaderException>(() => _storage.TryGetReceipt(recoveryBlock, Keccak.Compute(transaction), out _, out _, out _));
    }

    [Test]
    public void TryGetReceipt_without_hash_prefix_rejects_malformed_target_or_prior_receipt([Values] bool beforeTarget)
    {
        Block block = Build.A.Block.WithNumber(1).WithReceiptsRoot(TestItem.KeccakA).WithTransactions(
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject).TestObject;
        PrepareBlock(block);
        byte[] valid = CompactReceiptStorageDecoder.Instance.Encode(Build.A.Receipt.WithGasUsedTotal(21_000).TestObject, RlpBehaviors.Storage);
        byte[] malformed = RlpTestHelper.EncodeSequence(Rlp.Encode(new byte[33]), RlpTestHelper.OfEmptyByteArray, Rlp.Encode(21_000), RlpTestHelper.OfEmptyList);
        byte[] receipts = beforeTarget ? RlpTestHelper.EncodeSequence(malformed, valid) : RlpTestHelper.EncodeSequence(valid, malformed);
        WriteStoredReceipts(block, [(byte)ReceiptArrayStorageDecoder.CompactEncoding, .. receipts]);

        Assert.Catch<RlpReaderException>(() => _storage.TryGetReceipt(RecoveryBlock(block, true), block.Transactions[1].Hash!, out _, out _, out _));
    }

    [Test]
    public void TryGetReceipt_skips_a_frame_receipt_before_the_requested_one([Values] bool storeTxHashes)
    {
        Transaction frameTx = new()
        {
            Type = TxType.FrameTx,
            SenderAddress = TestItem.AddressA,
            Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, default, default)],
        };
        frameTx.Hash = frameTx.CalculateHash();
        Block block = Build.A.Block.WithNumber(1).WithReceiptsRoot(TestItem.KeccakA)
            .WithTransactions(frameTx, Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject).TestObject;
        PrepareBlock(block);
        LogEntry log = new(TestItem.AddressB, [1], [TestItem.KeccakA]);
        TxReceipt frameReceipt = Build.A.Receipt.WithLogs(log, log).WithGasUsedTotal(50_000).TestObject;
        frameReceipt.TxType = TxType.FrameTx;
        frameReceipt.Payer = TestItem.AddressA;
        frameReceipt.FrameReceipts = [new TxFrameReceipt(TxFrameReceipt.StatusSuccess, 50_000, 0, [log, log])];
        WriteStoredReceipts(block, WithTransactionHashes(block, frameReceipt, Build.A.Receipt.WithLogs(log).WithGasUsedTotal(71_000).TestObject), storeTxHashes);
        _storage.ClearCache();

        bool served = _storage.TryGetReceipt(new ReceiptRecoveryBlock(block), block.Transactions[1].Hash!, out TxReceipt? receipt, out _, out int logIndexStart);

        Assert.That(served, Is.EqualTo(useCompactReceipts));
        if (!served) return;
        TxReceipt[] expected = _storage.Get(block);
        receipt.AssertEquivalentTo(expected[1]);
        Assert.That(logIndexStart, Is.EqualTo(expected.GetBlockLogFirstIndex(1)));
    }

    private void WriteStoredReceipts(Block block, TxReceipt[] receipts, bool storeTxHashes) =>
        WriteStoredReceipts(block, new ReceiptArrayStorageDecoder(useCompactReceipts, storeTxHashes).Encode(receipts, RlpBehaviors.Storage));

    [Test]
    public void FindTransactionIndex_reads_the_stored_hashes_and_hashes_only_the_target([Values] bool cached)
    {
        const int target = 2;
        Block block = InsertThreeTransactionBlock(Build.A.Block.WithNumber(1));
        _storage.ClearCache();
        if (cached) _storage.Get(block);
        Block decoded = Rlp.Decode<Block>(new BlockDecoder().Encode(block))!;
        Hash256 txHash = block.Transactions[target].Hash!;

        int index = _storage.FindTransactionIndex(decoded, txHash);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(index, Is.EqualTo(useCompactReceipts || cached ? target : -1), "only compact receipts store transaction hashes");
            for (int i = 0; i < decoded.Transactions.Length; i++)
            {
                Assert.That(decoded.Transactions[i].IsHashCalculated, Is.EqualTo(i == index), $"transaction {i} is hashed only to confirm the index");
            }
        }
    }

    [Test]
    public void FindTransactionIndex_returns_minus_one_when_the_stored_hashes_do_not_match_the_block()
    {
        Block block = InsertThreeTransactionBlock(Build.A.Block.WithNumber(1));
        Block reordered = Build.A.Block.WithNumber(1).WithReceiptsRoot(TestItem.KeccakA)
            .WithTransactions(block.Transactions[1], block.Transactions[0], block.Transactions[2]).TestObject;
        TxReceipt[] stored = WithTransactionHashes(block, Build.A.Receipt.WithGasUsedTotal(21_000).TestObject,
            Build.A.Receipt.WithGasUsedTotal(42_000).TestObject, Build.A.Receipt.WithGasUsedTotal(63_000).TestObject);
        _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)[reordered.Hash!.Bytes] = _decoder.Encode(stored, RlpBehaviors.Storage);
        _storage.ClearCache();
        Assert.That(_storage.FindTransactionIndex(block, block.Transactions[0].Hash!), Is.EqualTo(useCompactReceipts ? 0 : -1), "precondition: the stored hashes give the index");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.FindTransactionIndex(reordered, block.Transactions[0].Hash!), Is.EqualTo(-1), "the index of another order");
            Assert.That(_storage.FindTransactionIndex(block, TestItem.KeccakH), Is.EqualTo(-1), "a transaction outside the block");
        }
    }

    [Test]
    public void FindTransactionIndex_returns_minus_one_when_receipts_are_stored_without_transaction_hashes()
    {
        Block block = Build.A.Block.WithNumber(1).WithReceiptsRoot(TestItem.KeccakA).WithTransactions(
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject).TestObject;
        PrepareBlock(block);
        WriteStoredReceipts(block, WithTransactionHashes(block, Build.A.Receipt.WithGasUsedTotal(21_000).TestObject,
            Build.A.Receipt.WithGasUsedTotal(42_000).TestObject), storeTxHashes: false);
        _storage.ClearCache();

        Assert.That(_storage.FindTransactionIndex(block, block.Transactions[1].Hash!), Is.EqualTo(-1), "the trace falls back to the lookup by hash");
    }

    [Test]
    public void FindTransactionIndex_returns_minus_one_without_stored_receipts()
    {
        Block block = Build.A.Block.WithNumber(1).WithReceiptsRoot(TestItem.KeccakA)
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject).TestObject;
        PrepareBlock(block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.FindTransactionIndex(block, block.Transactions[0].Hash!), Is.EqualTo(-1));
            _logger.DidNotReceive().Warn(Arg.Any<string>());
        }
    }

    [Test]
    public void FindTransactionIndex_returns_minus_one_when_the_stored_hashes_are_malformed()
    {
        Block block = Build.A.Block.WithNumber(1).WithReceiptsRoot(TestItem.KeccakA)
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject).TestObject;
        PrepareBlock(block);
        byte[] malformed = new byte[2 + Hash256.Size - 1];
        malformed[0] = ReceiptArrayStorageDecoder.CompactEncodingWithTxHashes;
        malformed[1] = 0x80 + Hash256.Size - 1;
        _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)[block.Hash!.Bytes] = malformed;

        int index = _storage.FindTransactionIndex(block, block.Transactions[0].Hash!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(index, Is.EqualTo(-1), "the trace falls back to the lookup by hash");
            _logger.Received(1).Warn(Arg.Is<string>(static message => message.Contains("malformed")));
        }
    }

    /// <remarks>Two blocks at one height hold the same transactions in reverse order; neither is canonical.</remarks>
    [Test]
    public void FindTransactionIndex_reads_the_receipts_of_the_requested_block_at_its_height()
    {
        Block first = InsertThreeTransactionBlock(Build.A.Block.WithNumber(1).WithExtraData([0xAA]), ensureCanonical: false);
        Block second = InsertThreeTransactionBlock(Build.A.Block.WithNumber(1).WithExtraData([0xBB]),
            [first.Transactions[2], first.Transactions[1], first.Transactions[0]], ensureCanonical: false);
        _storage.ClearCache();
        Hash256 txHash = first.Transactions[0].Hash!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.FindTransactionIndex(first, txHash), Is.EqualTo(useCompactReceipts ? 0 : -1), "first block");
            Assert.That(_storage.FindTransactionIndex(second, txHash), Is.EqualTo(useCompactReceipts ? 2 : -1), "second block");
        }
    }

    private Block InsertThreeTransactionBlock(BlockBuilder builder, Transaction[]? transactions = null, bool ensureCanonical = true)
    {
        Block block = builder.WithReceiptsRoot(TestItem.KeccakA).WithTransactions(transactions ??
        [
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject,
        ]).TestObject;
        PrepareBlock(block);
        _storage.Insert(block, WithTransactionHashes(block, Build.A.Receipt.WithGasUsedTotal(21_000).TestObject,
            Build.A.Receipt.WithGasUsedTotal(42_000).TestObject, Build.A.Receipt.WithGasUsedTotal(63_000).TestObject), ensureCanonical);
        return block;
    }

    private static TxReceipt[] WithTransactionHashes(Block block, params TxReceipt[] receipts)
    {
        for (int i = 0; i < receipts.Length; i++) receipts[i].TxHash = block.Transactions[i].Hash;
        return receipts;
    }

    private static ReceiptRecoveryBlock RecoveryBlock(Block block, bool fromRlp) =>
        fromRlp
            ? new BlockDecoder().DecodeToReceiptRecoveryBlock(null, new BlockDecoder().Encode(block), RlpBehaviors.None)!.Value
            : new ReceiptRecoveryBlock(block);

    [Test]
    public void Adds_should_prefix_key_with_blockNumber()
    {
        Assume.That(!flatFiles, "Inspects the receipts database.");
        (Block block, _) = InsertBlock();

        Span<byte> blockNumPrefixed = stackalloc byte[40];
        block.Number.ToBigEndianByteArray().CopyTo(blockNumPrefixed); // TODO: We don't need to create an array here...
        block.Hash!.Bytes.CopyTo(blockNumPrefixed[8..]);

        Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)[blockNumPrefixed], Is.Not.Null);
    }

    [Test]
    public void Adds_should_forward_write_flags()
    {
        Assume.That(!flatFiles, "Inspects the receipts database.");
        (Block block, _) = InsertBlock(writeFlags: WriteFlags.DisableWAL);

        Span<byte> blockNumPrefixed = stackalloc byte[40];
        block.Number.ToBigEndianByteArray().CopyTo(blockNumPrefixed); // TODO: We don't need to create an array here...
        block.Hash!.Bytes.CopyTo(blockNumPrefixed[8..]);

        TestMemDb blockDb = (TestMemDb)_receiptsDb.GetColumnDb(ReceiptsColumns.Blocks);

        blockDb.KeyWasWrittenWithFlags(blockNumPrefixed.ToArray(), WriteFlags.DisableWAL);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Get_receipts_for_block_without_recovering_sender()
    {
        (Block? block, TxReceipt[]? receipts) = InsertBlock();
        foreach (Transaction tx in block.Transactions)
        {
            tx.SenderAddress = null;
        }

        _storage.ClearCache();
        _storage.Get(block, recoverSender: false).AssertEquivalentTo(receipts, nameof(TxReceipt.Error));

        foreach (Transaction tx in block.Transactions)
        {
            Assert.That(tx.SenderAddress, Is.Null);
        }
    }

    // An insert from sync or era import, and a read by block hash (a peer's GetReceipts), recover without senders. On a
    // block decoded from the database, whose transactions carry none, a creation's contract address then stays unset,
    // so those receipts must not serve a later read that asks for full recovery (eth_getBlockReceipts).
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Does_not_cache_receipts_recovered_without_senders([Values] bool readByBlockHash)
    {
        Transaction creation = Build.A.Transaction.WithTo(null).WithCode([0x00]).SignedAndResolved().TestObject;
        Address deployed = ContractAddress.From(creation.SenderAddress, creation.Nonce);
        (Block block, TxReceipt[] receipts) = PrepareBlock(Build.A.Block.WithNumber(1).WithTransactions(creation).WithReceiptsRoot(TestItem.KeccakA).TestObject);

        creation.SenderAddress = null;
        _storage.Insert(block, receipts);
        if (readByBlockHash) _storage.Get(block.Hash!);

        Assert.That(_storage.Get(block)[0].ContractAddress, Is.EqualTo(deployed));
    }

    [Test]
    public void Reads_the_hash_key_after_the_block_number_prefixed_key()
    {
        (Block block, TxReceipt[] receipts) = PrepareBlock();

        using ArrayPoolSpan<byte> encodedReceipts = _decoder.EncodeToArrayPoolSpan(receipts, RlpBehaviors.Storage);
        _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)[block.Hash!.Bytes] = ((ReadOnlySpan<byte>)encodedReceipts).ToArray();

        CreateStorage();
        _storage.Get(block);

        Span<byte> blockNumPrefixed = stackalloc byte[40];
        block.Number.ToBigEndianByteArray().CopyTo(blockNumPrefixed); // TODO: We don't need to create an array here...
        block.Hash!.Bytes.CopyTo(blockNumPrefixed[8..]);

        TestMemDb blocksDb = (TestMemDb)_receiptsDb.GetColumnDb(ReceiptsColumns.Blocks);
        blocksDb.KeyWasRead(blockNumPrefixed.ToArray(), times: 1);
        blocksDb.KeyWasRead(block.Hash.BytesToArray(), times: 1);
    }

    [Test]
    public void Should_be_able_to_get_block_with_hash_address()
    {
        (Block block, TxReceipt[] receipts) = PrepareBlock();

        Span<byte> blockNumPrefixed = stackalloc byte[40];
        block.Number.ToBigEndianByteArray().CopyTo(blockNumPrefixed); // TODO: We don't need to create an array here...
        block.Hash!.Bytes.CopyTo(blockNumPrefixed[8..]);

        using ArrayPoolSpan<byte> encodedReceipts = _decoder.EncodeToArrayPoolSpan(receipts, RlpBehaviors.Storage);
        _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)[block.Hash.Bytes] = ((ReadOnlySpan<byte>)encodedReceipts).ToArray();

        Assert.That(_storage.Get(block).Length, Is.EqualTo(receipts.Length));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Should_not_cache_empty_non_processed_blocks()
    {
        Block block = Build.A.Block
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject)
            .WithReceiptsRoot(TestItem.KeccakA)
            .TestObject;

        TxReceipt[] emptyReceipts = [];
        Assert.That(_storage.Get(block), Is.EqualTo(emptyReceipts));
        // can be from cache:
        Assert.That(_storage.Get(block), Is.EqualTo(emptyReceipts));
        (_, TxReceipt[] receipts) = InsertBlock(block);
        // before should not be cached
        Assert.That(_storage.Get(block), Is.EqualTo(receipts));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Adds_and_retrieves_receipts_for_block_with_iterator_from_cache_after_insert()
    {
        (Block? block, TxReceipt[]? receipts) = InsertBlock();

#pragma warning disable NUnit2045 // Each operation advances state required by the following check.
        Assert.That(_storage.TryGetReceiptsIterator(0, block.Hash!, out ReceiptsIterator iterator), Is.True);
#pragma warning restore NUnit2045
        Assert.That(iterator.TryGetNext(out TxReceiptStructRef receiptStructRef), Is.True);
        Assert.That(receiptStructRef.LogsRlp.ToArray(), Is.Empty);
        receiptStructRef.Logs.AssertEquivalentTo(receipts.First().Logs);
        Assert.That(iterator.TryGetNext(out _), Is.False);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Adds_and_retrieves_receipts_for_block_with_iterator()
    {
        (Block? block, TxReceipt[] _) = InsertBlock();

        _storage.ClearCache();
#pragma warning disable NUnit2045 // Each operation advances state required by the following check.
        Assert.That(_storage.TryGetReceiptsIterator(block.Number, block.Hash!, out ReceiptsIterator iterator), Is.True);
#pragma warning restore NUnit2045
        Assert.That(iterator.TryGetNext(out TxReceiptStructRef receiptStructRef), Is.True);
        Assert.That(receiptStructRef.LogsRlp.ToArray(), Is.Not.Empty);
        Assert.That(receiptStructRef.Logs, Is.Null.Or.Empty);

        Assert.That(iterator.TryGetNext(out _), Is.False);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Log_recovery_takes_the_stored_transaction_hash_without_reading_the_body()
    {
        Assume.That(!flatFiles, "Inspects the receipts database.");
        Assume.That(useCompactReceipts, "Only compact receipts store the transaction hashes.");
        (Block block, TxReceipt[] _) = InsertBlock();
        _storage.ClearCache();
        _blockStore.ClearReceivedCalls();

        Assert.That(ReadStoredReceipts(block)[0], Is.EqualTo(ReceiptArrayStorageDecoder.CompactEncodingWithTxHashes));
        RecoveredLogFields recovered = RecoverFirstLogFields(block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovered.TransactionHash, Is.EqualTo(block.Transactions[0].Hash));
            Assert.That(recovered.Index, Is.EqualTo(0));
            Assert.That(recovered.BlockNumber, Is.EqualTo(block.Number));
            Assert.That(recovered.BlockHash, Is.EqualTo(block.Hash));
        }

        _blockStore.DidNotReceiveWithAnyArgs().GetReceiptRecoveryBlock(default, default!);
    }

    [TestCase(true, ReceiptArrayStorageDecoder.CompactEncodingWithTxHashes)]
    [TestCase(false, ReceiptArrayStorageDecoder.CompactEncoding)]
    [MaxTime(Timeout.MaxTestTime)]
    public void Stores_the_transaction_hashes_only_when_configured(bool storeTxHashes, int marker)
    {
        Assume.That(!flatFiles, "Inspects the receipts database.");
        Assume.That(useCompactReceipts, "Only compact receipts store the transaction hashes.");
        _receiptConfig.StoreTxHashes = storeTxHashes;
        CreateStorage(configuredDecoder: true);

        (Block block, TxReceipt[] _) = InsertBlock();

        Assert.That(ReadStoredReceipts(block)[0], Is.EqualTo(marker));
    }

    /// <summary>
    /// A plugin replaces the compact receipt format by registering a <see cref="RlpDecoderKey.Storage"/> decoder, so
    /// compact receipts must be written and read with the registered decoder, not core's.
    /// </summary>
    /// <remarks>The registration is global, so the fixtures do not run it at the same time.</remarks>
    [Test, MaxTime(Timeout.MaxTestTime)]
    [NonParallelizable]
    public void Compact_receipts_use_the_registered_storage_decoder()
    {
        Assume.That(useCompactReceipts, "Only compact receipts use the storage decoder.");
        using MarkingStorageDecoder decoder = MarkingStorageDecoder.Register();
        (Block block, _) = PrepareBlock();
        _storage.Insert(block, [new MarkedTxReceipt(Build.A.Receipt.WithGasUsedTotal(MarkingStorageDecoder.MarkerGasUsedTotal).TestObject)]);
        _storage.ClearCache();

        bool served = _storage.TryGetReceipt(new ReceiptRecoveryBlock(block), block.Transactions[0].Hash!, out TxReceipt? single, out _, out _);
        _storage.ClearCache();
        Assert.That(_storage.TryGetReceiptsIterator(block.Number, block.Hash!, out ReceiptsIterator iterator), Is.True);
        try
        {
            Assert.That(iterator.TryGetNext(out _), Is.True);
        }
        finally
        {
            iterator.Dispose();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoder.MarkedWrites, Is.EqualTo(1), "written with the registered decoder");
            Assert.That(served, Is.True);
            Assert.That(single, Is.TypeOf<MarkedTxReceipt>(), "single receipt read with the registered decoder");
            Assert.That(decoder.MarkedRefReads, Is.EqualTo(1), "iterator reads with the registered decoder");
            Assert.That(_storage.Get(block), Has.Exactly(1).TypeOf<MarkedTxReceipt>(), "block receipts read with the registered decoder");
            Assert.That(((IReceiptMigrationStore)_storage).GetForMigration(block.Number, block.Hash!), Has.Exactly(flatFiles ? 0 : 1).TypeOf<MarkedTxReceipt>(), "migration reads the database with the registered decoder");
        }
    }

    /// <summary>
    /// <c>eth_getLogs</c> needs the registered compact decoder to implement <see cref="IReceiptRefDecoder"/>, so every
    /// compact receipt read rejects one that does not, the single-receipt read included.
    /// </summary>
    /// <remarks>The registered decoder fails every compact receipt read, so the test does not run alongside others.</remarks>
    [Test, MaxTime(Timeout.MaxTestTime)]
    [NonParallelizable]
    public void Compact_receipt_reads_reject_a_registered_storage_decoder_without_ref_decoding()
    {
        Assume.That(useCompactReceipts, "Only compact receipts use the storage decoder.");
        (Block block, _) = InsertBlock();
        _storage.ClearCache();
        RlpDecoderKey key = new(typeof(TxReceipt), RlpDecoderKey.Storage);
        IRlpDecoder<TxReceipt> registered = Rlp.GetDecoder<TxReceipt>(RlpDecoderKey.Storage)!;
        Rlp.RegisterDecoder(key, new StorageDecoderWithoutRefDecoding());
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => _storage.TryGetReceipt(new ReceiptRecoveryBlock(block), block.Transactions[0].Hash!, out _, out _, out _),
                    Throws.InvalidOperationException, "single receipt read");
                Assert.That(() => _storage.TryGetReceiptsIterator(block.Number, block.Hash!, out _), Throws.InvalidOperationException, "iterator");
                Assert.That(() => _storage.Get(block), Throws.InvalidOperationException, "block receipts read");
            }
        }
        finally
        {
            Rlp.RegisterDecoder(key, registered);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Log_recovery_reads_the_body_for_compact_receipts_without_transaction_hashes()
    {
        Assume.That(!flatFiles, "Inspects the receipts database.");
        Assume.That(useCompactReceipts, "Only compact receipts store the transaction hashes.");
        (Block block, TxReceipt[] receipts) = InsertBlock();
        _storage.ClearCache();
        TxReceipt[] withoutHashes = receipts.Select(static r => new TxReceipt(r) { TxHash = null }).ToArray();
        WriteStoredReceipts(block, _decoder.Encode(withoutHashes, RlpBehaviors.Storage));
        _blockStore.ClearReceivedCalls();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadStoredReceipts(block)[0], Is.EqualTo(ReceiptArrayStorageDecoder.CompactEncoding));
            Assert.That(RecoverFirstLogFields(block).TransactionHash, Is.EqualTo(block.Transactions[0].Hash));
        }
        _blockStore.Received().GetReceiptRecoveryBlock(block.Number, block.Hash!);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Adds_and_retrieves_receipts_for_block_with_iterator_from_cache_after_get()
    {
        (Block? block, TxReceipt[]? receipts) = InsertBlock();

        _storage.ClearCache();
        _storage.Get(block);
#pragma warning disable NUnit2045 // Each operation advances state required by the following check.
        Assert.That(_storage.TryGetReceiptsIterator(0, block.Hash!, out ReceiptsIterator iterator), Is.True);
#pragma warning restore NUnit2045
        Assert.That(iterator.TryGetNext(out TxReceiptStructRef receiptStructRef), Is.True);
        Assert.That(receiptStructRef.LogsRlp.ToArray(), Is.Empty);
        receiptStructRef.Logs.AssertEquivalentTo(receipts.First().Logs);
        Assert.That(iterator.TryGetNext(out _), Is.False);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Should_handle_inserting_null_receipts()
    {
        Block block = Build.A.Block.WithReceiptsRoot(TestItem.KeccakA).TestObject;
        _storage.Insert(block, null);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void HasBlock_should_returnFalseForMissingHash() =>
        Assert.That(_storage.HasBlock(0, Keccak.Compute("missing-value")), Is.False);

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void HasBlock_should_returnTrueForKnownHash()
    {
        (Block? block, TxReceipt[] _) = InsertBlock();
        Assert.That(_storage.HasBlock(block.Number, block.Hash!), Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void EnsureCanonical_should_change_tx_blockhash(
        [Values(false, true)] bool ensureCanonical,
        [Values(false, true)] bool isFinalized)
    {
        (Block block, TxReceipt[] receipts) = InsertBlock(isFinalized: isFinalized);
        Assert.That(_storage.FindBlockHash(receipts[0].TxHash!), Is.EqualTo(block.Hash!));

        Block anotherBlock = Build.A.Block
            .WithTransactions(block.Transactions)
            .WithReceiptsRoot(TestItem.KeccakA)
            .WithExtraData(new byte[] { 1 })
            .TestObject;

        Assert.That(anotherBlock.Hash, Is.Not.EqualTo(block.Hash!));
        _storage.Insert(anotherBlock, new[] { Build.A.Receipt.TestObject }, ensureCanonical);
        _blockTree.FindBlockHash(anotherBlock.Number).Returns(anotherBlock.Hash);

        Hash256? findBlockHash = _storage.FindBlockHash(receipts[0].TxHash!);
        if (ensureCanonical)
        {
            Assert.That(findBlockHash, Is.EqualTo(anotherBlock.Hash!));
        }
        else
        {
            Assert.That(findBlockHash, Is.Not.EqualTo(anotherBlock.Hash!));
        }
    }

    [Test]
    public void EnsureCanonical_should_use_blockNumber_if_finalized()
    {
        (Block block, TxReceipt[] receipts) = InsertBlock(isFinalized: true);
        Span<byte> txHashBytes = receipts[0].TxHash!.Bytes;
        if (_receiptConfig.CompactTxIndex)
        {
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[txHashBytes], Is.EqualTo(Rlp.Encode(block.Number)));
        }
        else
        {
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[txHashBytes], Is.Not.Null);
        }
    }

    [Test]
    public void LowestIndexedTxBlockNumber_follows_the_pruned_index_and_outlives_the_limit()
    {
        _receiptConfig.TxLookupLimit = 1000ul;
        CreateStorage();
        (Block block, TxReceipt[] receipts) = InsertBlock();
        _blockTree.FindBestSuggestedHeader().Returns(block.Header);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));
        ulong beforePruning = _storage.LowestIndexedTxBlockNumber;

        Block newHead = Build.A.Block.WithNumber(1001).TestObject;
        _blockTree.FindBestSuggestedHeader().Returns(newHead.Header);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(newHead));
        // The old index is pruned in a Task.Run, which the thread pool of a loaded runner can start well after a second.
        Assert.That(() => _storage.LowestIndexedTxBlockNumber, Is.EqualTo(block.Number + 1).After(10000, 50), "the block above the pruned one");
        Assert.That(
            () => _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[receipts[0].TxHash!.Bytes],
            Is.Null.After(10000, 50));

        // A restart with the limit lifted: nothing is removed any more, and what was removed stays removed.
        _receiptConfig.TxLookupLimit = 0ul;
        CreateStorage();
        Block later = Build.A.Block.WithNumber(5000).TestObject;
        _blockTree.FindBestSuggestedHeader().Returns(later.Header);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(later));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(beforePruning, Is.Zero, "nothing has left the index yet");
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.EqualTo(block.Number + 1), "read back by a new instance and kept without a limit");
            Assert.That(_storage.FindBlockHash(receipts[0].TxHash!), Is.Null);
        }
    }

    [TestCase(1000ul, TestName = "LowestIndexedTxBlockNumber_rises_above_a_block_stored_beyond_the_limit")]
    [TestCase(ulong.MaxValue, TestName = "LowestIndexedTxBlockNumber_rises_above_a_block_stored_while_the_index_is_off")]
    public void LowestIndexedTxBlockNumber_rises_above_a_block_stored_without_being_indexed(ulong txLookupLimit)
    {
        _receiptConfig.TxLookupLimit = txLookupLimit;
        CreateStorage();

        (Block block, TxReceipt[] receipts) = InsertBlock(headNumber: 1001ul);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[receipts[0].TxHash!.Bytes], Is.Null);
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.EqualTo(block.Number + 1));
        }
    }

    public enum UnindexedStore { AddedToMain, Insert, Migration, BatchDecoded, BatchNetwork, BatchPrepared, BatchPreparedNetwork }

    private void AssumeStoreTakesTheReceipts(UnindexedStore store) =>
        Assume.That(store is not (UnindexedStore.BatchNetwork or UnindexedStore.BatchPreparedNetwork) || useCompactReceipts, "Only compact receipts encode network receipts.");

    /// <summary>Stores <paramref name="block"/> as canonical through one of the paths that leave it out of the index.</summary>
    private void StoreCanonical(UnindexedStore store, Block block, TxReceipt[] receipts)
    {
        switch (store)
        {
            case UnindexedStore.AddedToMain:
                _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));
                return;
            case UnindexedStore.Insert:
                _storage.Insert(block, receipts);
                return;
            case UnindexedStore.Migration:
                ((IReceiptMigrationStore)_storage).InsertForMigration(block, receipts);
                return;
        }

        // Disposed, and so committed, also when the insert throws: the receipts feed does the same.
        using IPreparedReceiptsInsertBatch batch = (IPreparedReceiptsInsertBatch)_storage.StartInsertBatch();
        IReleaseSpec spec = _specProvider.GetSpec(block.Header);
        ReceiptMessageDecoder messageDecoder = new();
        switch (store)
        {
            case UnindexedStore.BatchDecoded:
                batch.Insert(block, receipts);
                break;
            case UnindexedStore.BatchNetwork:
                byte[] message = RlpTestHelper.EncodeSequence([.. receipts.Select(receipt => messageDecoder.Encode(receipt, RlpBehaviors.Eip658Receipts))]);
                Assert.That(batch.TryInsertNetworkReceipts(block, message, withBloom: true), Is.True);
                break;
            case UnindexedStore.BatchPreparedNetwork:
                byte[] encodedBlock = new BlockDecoder().Encode(block);
                byte[] encodedReceipts = RlpTestHelper.EncodeSequence([.. receipts.Select(receipt => messageDecoder.Encode(receipt, RlpBehaviors.Eip658Receipts))]);
                Assert.That(batch.TryPrepareNetworkReceipts(block.Header, encodedBlock, encodedReceipts, withBloom: true, spec, out PreparedReceiptsInsert? preparedNetwork), Is.True);
                batch.InsertPrepared(preparedNetwork!);
                break;
            default:
                Assert.That(batch.TryPrepare(block, receipts, spec, out PreparedReceiptsInsert? prepared), Is.True);
                batch.InsertPrepared(prepared!);
                break;
        }
    }

    [Test]
    public void LowestIndexedTxBlockNumber_rises_only_above_an_unindexed_block_that_has_transactions([Values] UnindexedStore store, [Values] bool withTransactions)
    {
        AssumeStoreTakesTheReceipts(store);
        _receiptConfig.TxLookupLimit = ulong.MaxValue;
        (Block block, TxReceipt[] receipts) = PrepareBlock(withTransactions ? null : Build.A.Block.WithNumber(1).TestObject);
        _blockTree.FindBestSuggestedHeader().Returns(block.Header);

        StoreCanonical(store, block, receipts);

        Assert.That(_storage.LowestIndexedTxBlockNumber, Is.EqualTo(withTransactions ? block.Number + 1 : 0ul));
    }

    // A rewind announces its target again, a migration and debug_insertReceipts store a block again: the limit then
    // refuses a block whose entries, written under an earlier limit, are all still there.
    [Test]
    public void LowestIndexedTxBlockNumber_is_not_raised_for_an_unindexed_block_whose_entries_are_there([Values] UnindexedStore store, [Values] bool compactEntry)
    {
        AssumeStoreTakesTheReceipts(store);
        _receiptConfig.TxLookupLimit = ulong.MaxValue;
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        _blockTree.FindBestSuggestedHeader().Returns(block.Header);
        IDb transactionDb = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        byte[] indexEntry = compactEntry ? Rlp.Encode(block.Number) : block.Hash!.BytesToArray();
        transactionDb.Set(block.Transactions[0].Hash!.Bytes, indexEntry);

        StoreCanonical(store, block, receipts);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactionDb[block.Transactions[0].Hash!.Bytes], Is.EqualTo(indexEntry), "the entry is kept");
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.Zero, "the index still covers the block");
        }
    }

    [Test]
    public void Malformed_index_entry_raises_the_floor_without_losing_the_canonical_notification(
        [ValueSource(nameof(MalformedIndexValues))] byte[] value)
    {
        _receiptConfig.TxLookupLimit = ulong.MaxValue;
        (Block block, _) = PrepareBlock();
        _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions).Set(block.Transactions[0].Hash!.Bytes, value);
        Block? notified = null;
        _storage.NewCanonicalReceipts += (_, e) => notified = e.Block;

        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(notified, Is.SameAs(block));
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.EqualTo(block.Number + 1));
        }
    }

    [Test]
    public void LowestIndexedTxBlockNumber_rises_above_an_unindexed_block_the_index_covers_only_in_part(
        [Values] UnindexedStore store, [Values] bool compactEntry, [Values] bool entriesOfAnotherBlock)
    {
        AssumeStoreTakesTheReceipts(store);
        _receiptConfig.TxLookupLimit = ulong.MaxValue;
        (Block block, _) = PrepareBlock(Build.A.Block.WithNumber(5)
            .WithTransactions(Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject, Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject)
            .WithReceiptsRoot(TestItem.KeccakA)
            .TestObject);
        TxReceipt[] receipts = [Build.A.Receipt.WithCalculatedBloom().TestObject, Build.A.Receipt.WithCalculatedBloom().TestObject];
        Block indexedBlock = entriesOfAnotherBlock ? Build.A.Block.WithNumber(4).TestObject : block;
        _blockTree.FindBestSuggestedHeader().Returns(block.Header);
        IDb transactionDb = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        byte[] indexEntry = compactEntry ? Rlp.Encode(indexedBlock.Number) : indexedBlock.Hash!.BytesToArray();
        transactionDb.Set(block.Transactions[0].Hash!.Bytes, indexEntry);
        // The second transaction has an entry only where it names another block.
        if (entriesOfAnotherBlock) transactionDb.Set(block.Transactions[1].Hash!.Bytes, indexEntry);

        StoreCanonical(store, block, receipts);

        Assert.That(_storage.LowestIndexedTxBlockNumber, Is.EqualTo(block.Number + 1));
    }

    [Test]
    public void An_unindexed_block_is_not_stored_when_its_index_floor_cannot_be_written(
        [Values(UnindexedStore.Insert, UnindexedStore.Migration, UnindexedStore.BatchDecoded, UnindexedStore.BatchNetwork, UnindexedStore.BatchPrepared, UnindexedStore.BatchPreparedNetwork)] UnindexedStore store)
    {
        AssumeStoreTakesTheReceipts(store);
        _receiptConfig.TxLookupLimit = ulong.MaxValue;
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        _blockTree.FindBestSuggestedHeader().Returns(block.Header);
        Hash256 floorKey = Keccak.Compute(nameof(IReceiptStorage.LowestIndexedTxBlockNumber));
        ((TestMemDb)_receiptsDb.GetColumnDb(ReceiptsColumns.Default)).WriteFunc =
            (key, _) => key.AsSpan().SequenceEqual(floorKey.Bytes) ? throw new IOException("Test failure") : true;

        Assert.That(() => StoreCanonical(store, block, receipts), Throws.TypeOf<IOException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.HasBlock(block.Number, block.Hash!), Is.False, "a stored block would be left out of the index with no record of it");
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.Zero);
        }
    }

    [Test]
    public void LowestIndexedTxBlockNumber_is_not_raised_by_EnsureCanonical_refusing_a_block_beyond_the_limit()
    {
        _receiptConfig.TxLookupLimit = 10ul;
        (Block block, TxReceipt[] _) = PrepareBlock(headNumber: 100ul);
        IDb transactionDb = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        byte[] indexEntry = block.Hash!.BytesToArray();
        transactionDb.Set(block.Transactions[0].Hash!.Bytes, indexEntry);

        _storage.EnsureCanonical(block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactionDb[block.Transactions[0].Hash!.Bytes], Is.EqualTo(indexEntry), "the entry written under an earlier limit is kept");
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.Zero, "nothing was stored or removed");
        }
    }

    [Test]
    public void LowestIndexedTxBlockNumber_is_not_raised_by_network_receipts_that_are_rejected([Values] bool inBatch)
    {
        Assume.That(useCompactReceipts, "Only compact receipts encode network receipts.");
        _receiptConfig.TxLookupLimit = ulong.MaxValue;
        CreateStorage();
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).WithType(TxType.EIP1559).SignedAndResolved().TestObject).TestObject;
        TxReceipt[] receipts = CreateReceipts();
        foreach (TxReceipt receipt in receipts) receipt.Bloom = new Bloom(receipt.Logs);
        ReceiptMessageDecoder messageDecoder = new();
        byte[] validMessage = RlpTestHelper.EncodeSequence([.. receipts.Select(r => messageDecoder.Encode(r, RlpBehaviors.Eip658Receipts))]);
        byte[] wrongCountMessage = RlpTestHelper.EncodeSequence([messageDecoder.Encode(receipts[0], RlpBehaviors.Eip658Receipts)]);

        bool Insert(byte[] message)
        {
            if (!inBatch) return _storage.TryInsertNetworkReceipts(block, message, withBloom: true, ensureCanonical: true);

            using IReceiptsInsertBatch batch = _storage.StartInsertBatch();
            return batch.TryInsertNetworkReceipts(block, message, withBloom: true);
        }

        Assert.Throws<InvalidDataException>(() => Insert(wrongCountMessage));
        ulong afterRejection = _storage.LowestIndexedTxBlockNumber;
        bool stored = Insert(validMessage);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterRejection, Is.Zero, "nothing was stored, so no block was left out of the index");
            Assert.That(stored, Is.True);
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.EqualTo(block.Number + 1), "the stored block is not indexed");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void LowestIndexedTxBlockNumber_is_not_raised_by_a_prune_that_finds_no_old_block([Values] bool hashKnown)
    {
        // On the storage of the fixture, which reads the limit when it prunes: a second storage would also listen to
        // the block tree, and its prune could be the one that sets the signal.
        _receiptConfig.TxLookupLimit = 1000ul;
        Block newHead = Build.A.Block.WithNumber(1001).TestObject;
        ulong oldBlockNumber = newHead.Number - 1000ul;
        using ManualResetEventSlim pruneLookedForTheOldBlock = new();
        _blockTree.FindBestSuggestedHeader().Returns(newHead.Header);
        if (hashKnown)
        {
            _blockTree.FindBlockHash(oldBlockNumber).Returns(TestItem.KeccakB);
            _blockStore.GetReceiptRecoveryBlock(oldBlockNumber, TestItem.KeccakB).Returns(_ =>
            {
                pruneLookedForTheOldBlock.Set();
                return (ReceiptRecoveryBlock?)null;
            });
        }
        else
        {
            _blockTree.FindBlockHash(oldBlockNumber).Returns(_ =>
            {
                pruneLookedForTheOldBlock.Set();
                return (Hash256?)null;
            });
        }

        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(newHead));

        // The old index is pruned in a Task.Run, which the thread pool of a loaded runner can start well after a second.
        bool pruneRan = pruneLookedForTheOldBlock.Wait(10000);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pruneRan, Is.True);
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.Zero, "nothing was removed");
        }
    }

    [Test]
    public void LowestIndexedTxBlockNumber_stays_zero_while_every_block_is_indexed()
    {
        _receiptConfig.TxLookupLimit = 0ul;
        CreateStorage();

        (Block block, TxReceipt[] receipts) = InsertBlock(headNumber: 5_000_000ul);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.FindBlockHash(receipts[0].TxHash!), Is.EqualTo(block.Hash));
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.Zero);
        }
    }

    [Test]
    public void SweepTransactionIndex_raises_LowestIndexedTxBlockNumber_once_it_removes_an_entry()
    {
        IDb txIndex = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
        txIndex.Set(TestItem.KeccakB, Rlp.Encode(50UL));
        _storage.SweepTransactionIndex(retainedFromBlock: 10, resumeFrom: null, maxEntries: 100, isHeightRetained: null, CancellationToken.None, out _);
        ulong nothingRemoved = _storage.LowestIndexedTxBlockNumber;

        txIndex.Set(TestItem.KeccakA, Rlp.Encode(5UL));
        _storage.SweepTransactionIndex(retainedFromBlock: 10, resumeFrom: null, maxEntries: 100, isHeightRetained: null, CancellationToken.None, out int removed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nothingRemoved, Is.Zero);
            Assert.That(removed, Is.EqualTo(1));
            Assert.That(_storage.LowestIndexedTxBlockNumber, Is.EqualTo(10ul));
        }
    }

    [Test]
    public void When_TxLookupLimitIs_MaxValue_DoNotIndexTxHash()
    {
        _receiptConfig.TxLookupLimit = ulong.MaxValue;
        CreateStorage();
        (Block block, TxReceipt[] receipts) = InsertBlock(isFinalized: true);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));
        Assert.That(() => _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[receipts[0].TxHash!.Bytes], Is.Null.After(100, 10));
    }

    [TestCase(1ul, false)]
    [TestCase(10ul, false)]
    [TestCase(11ul, true)]
    public void Should_only_prune_index_tx_hashes_if_blockNumber_is_bigger_than_lookupLimit(ulong blockNumber, bool willPruneOldIndices)
    {
        _receiptConfig.TxLookupLimit = 10ul;
        CreateStorage();
        _blockTree.BlockAddedToMain +=
            Raise.EventWith(new BlockReplacementEventArgs(Build.A.Block.WithNumber(blockNumber).TestObject));
        Assert.That(() => _blockTree.ReceivedCalls()
            .Where(static call => call.GetMethodInfo().Name.EndsWith(nameof(_blockTree.FindBlockHash))),
            willPruneOldIndices ? Is.Not.Empty.After(10000, 50) : Is.Empty.After(100, 10));
    }

    [Test]
    public void When_HeadBlockIsFarAhead_DoNotIndexTxHash()
    {
        _receiptConfig.TxLookupLimit = 1000ul;
        CreateStorage();
        (Block block, TxReceipt[] receipts) = InsertBlock(isFinalized: true, headNumber: 1001ul);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));
        Assert.That(() => _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[receipts[0].TxHash!.Bytes], Is.Null.After(100, 10));
    }

    [Test]
    public void When_NewHeadBlock_DoNotRemove_TxIndex_WhenTxIsInOtherBlockNumber()
    {
        CreateStorage();

        Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;

        Block b1a = Build.A.Block.WithNumber(1).TestObject;
        Block b1b = Build.A.Block.WithNumber(1).WithTransactions(tx).TestObject;
        Block b2a = Build.A.Block.WithNumber(2).WithParent(b1a).WithTransactions(tx).TestObject;
        Block b2b = Build.A.Block.WithNumber(2).WithParent(b1b).TestObject;

        InsertBlock(b1a);
        InsertBlock(b1b);
        InsertBlock(b2a);
        InsertBlock(b2b);

        // b1a
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(b1a, null));

        // b1b
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(b1b, b1a));

        // b2a
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(b1a, b1b));
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(b2a, null));

        // b2b
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(b1b, b1a));
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(b2b, b2a));

        Assert.That(_storage.FindBlockHash(tx.Hash!), Is.EqualTo(b1b.Hash!));
    }

    [Test]
    public async Task When_NewHeadBlock_Remove_TxIndex_OfRemovedBlock_Unless_ItsAlsoInNewBlock()
    {
        _receiptConfig.CompactTxIndex = useCompactReceipts;
        CreateStorage();
        (Block block, _) = InsertBlock();
        Block block2 = Build.A.Block
            .WithParent(block)
            .WithNumber(2)
            .WithTransactions(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyC).TestObject)
            .TestObject;
        _blockTree.FindBestSuggestedHeader().Returns(block2.Header);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block2));

        if (_receiptConfig.CompactTxIndex)
        {
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[block.Transactions[0].Hash!.Bytes], Is.EqualTo(Rlp.Encode(block.Number)));
        }
        else
        {
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[block.Transactions[0].Hash!.Bytes], Is.EqualTo(block.Hash!.Bytes.ToArray()));
        }

        Block block3 = Build.A.Block
            .WithNumber(1)
            .WithTransactions(block2.Transactions)
            .WithExtraData(new byte[1])
            .TestObject;
        Block block4 = Build.A.Block
            .WithNumber(2)
            .WithTransactions(block.Transactions)
            .WithExtraData(new byte[1])
            .TestObject;
        _blockTree.FindBestSuggestedHeader().Returns(block4.Header);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block3, block));
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block4, block2));

        await Task.Delay(100);
        if (_receiptConfig.CompactTxIndex)
        {
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[block4.Transactions[0].Hash!.Bytes], Is.EqualTo(Rlp.Encode(block4.Number)));
        }
        else
        {
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[block4.Transactions[0].Hash!.Bytes], Is.EqualTo(block4.Hash!.Bytes.ToArray()));
        }
    }

    [Test]
    public void When_NewHeadBlock_ClearOldTxIndex_And_KeepsReceipts()
    {
        _receiptConfig.TxLookupLimit = 1000ul;
        (Block block, TxReceipt[] receipts) = InsertBlock();

        Span<byte> txHashBytes = receipts[0].TxHash!.Bytes;
        if (_receiptConfig.CompactTxIndex)
        {
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[txHashBytes], Is.EqualTo(Rlp.Encode(block.Number)));
        }
        else
        {
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[txHashBytes], Is.Not.Null);
        }

        _blockTree.FindBestSuggestedHeader().Returns(block.Header);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(block));
        Assert.That(_storage.FindBlockHash(receipts[0].TxHash!), Is.EqualTo(block.Hash));

        Block newHead = Build.A.Block.WithNumber(_receiptConfig.TxLookupLimit.Value + 1ul).TestObject;
        _blockTree.FindBestSuggestedHeader().Returns(newHead.Header);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(newHead));

        // The old index is pruned in a Task.Run, which the thread pool of a loaded runner can start well after a second.
        Assert.That(
            () => _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions)[receipts[0].TxHash!.Bytes],
            Is.Null.After(10000, 50)
            );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.FindBlockHash(receipts[0].TxHash!), Is.Null);
            Assert.That(_storage.HasBlock(receipts[0].BlockNumber, receipts[0].BlockHash!));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task PruneOldTxIndex_acquires_and_releases_the_recovery_lease_under_the_write_lock()
    {
        _receiptConfig.CompactTxIndex = false;
        _receiptConfig.TxLookupLimit = 1ul;

        Transaction oldTransaction = Build.A.Transaction.SignedAndResolved().TestObject;
        Block oldBlock = Build.A.Block.WithNumber(1).WithTransactions(oldTransaction).TestObject;
        Lock writeLock = (Lock)typeof(PersistentReceiptStorage)
            .GetField("_writeLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(_storage)!;
        TaskCompletionSource recoveryLeaseDisposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int leaseAcquiredUnderWriteLock = 0;
        int leaseDisposedUnderWriteLock = 0;
        RecoveryMemory owner = new(TxDecoder.Instance.Encode(oldTransaction), () =>
        {
            Interlocked.Exchange(ref leaseDisposedUnderWriteLock, writeLock.IsHeldByCurrentThread ? 1 : 0);
            recoveryLeaseDisposed.TrySetResult();
        });
        ReceiptRecoveryBlock recoveryBlock = new(owner, oldBlock.Header, owner.Memory, 1);
        _blockTree.FindBlockHash(oldBlock.Number).Returns(oldBlock.Hash);
        _blockStore.GetReceiptRecoveryBlock(oldBlock.Number, oldBlock.Hash!).Returns(_ =>
        {
            Interlocked.Exchange(ref leaseAcquiredUnderWriteLock, writeLock.IsHeldByCurrentThread ? 1 : 0);
            return recoveryBlock;
        });

        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(Build.A.Block.WithNumber(2).TestObject));
        await recoveryLeaseDisposed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(leaseAcquiredUnderWriteLock, Is.EqualTo(1), "the lease must be acquired under the shared write lock");
            Assert.That(leaseDisposedUnderWriteLock, Is.EqualTo(1), "the lease must be disposed under the shared write lock");
            Assert.That(owner.DisposeCount, Is.EqualTo(1), "the lease must be disposed once after pruning");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task BlockAddedToMain_does_not_wait_for_a_blocked_sweep_commit()
    {
        _receiptConfig.CompactTxIndex = false;
        _receiptConfig.TxLookupLimit = 1ul;
        const int staleEntries = 4096;
        using ManualResetEventSlim sweepEntered = new(false);
        using ManualResetEventSlim releaseSweep = new(false);
        BlockingSweepDb transactionDb = new(sweepEntered, releaseSweep);
        _receiptsDb.SetColumnDb(ReceiptsColumns.Transactions, transactionDb);
        CreateStorage();

        Block original = Build.A.Block
            .WithNumber(1)
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject)
            .WithReceiptsRoot(TestItem.KeccakA)
            .TestObject;
        PrepareBlock(original);
        _blockTree.FindBestSuggestedHeader().Returns(original.Header);
        _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(original));
        Hash256 txHash = original.Transactions[0].Hash!;
        Assert.That(_storage.FindBlockHash(txHash), Is.EqualTo(original.Hash));
        _blockTree.FindHeader(original.Hash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(original.Header);

        Block stale = Build.A.Block.WithNumber(5).TestObject;
        _blockTree.FindHeader(stale.Hash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(stale.Header);
        for (int i = 0; i < staleEntries; i++)
        {
            transactionDb.Set(Keccak.Compute(i.ToBigEndianByteArray()), stale.Hash!.BytesToArray());
        }

        transactionDb.PauseNextWrite();
        _blockTree.Head.Returns(Build.A.Block.WithNumber(20).TestObject);
        Task sweep = Task.Run(() => _storage.SweepTransactionIndex(20, null, staleEntries + 1, static height => height == 1, CancellationToken.None, out _));
        Task? foreground = null;
        try
        {
            Assert.That(sweepEntered.Wait(TimeSpan.FromSeconds(10)), Is.True, "the sweep must hold the shared write lock");

            Block replacement = Build.A.Block
                .WithNumber(original.Number)
                .WithTransactions(original.Transactions)
                .WithReceiptsRoot(TestItem.KeccakB)
                .WithExtraData([1])
                .TestObject;
            PrepareBlock(replacement);
            _blockTree.FindBestSuggestedHeader().Returns(replacement.Header);
            // Keep the old canonical answer until after the event: without generation invalidation, this would
            // make the stale warmed location win over the foreground index write.
            _blockTree.FindBlockHash(original.Number).Returns(original.Hash);

            foreground = Task.Run(() => _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(replacement, original)));
            Task completed = await Task.WhenAny(foreground, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.That(completed, Is.SameAs(foreground), "foreground canonical progress must not wait for the sweep");
            await foreground;

            Assert.That(_storage.FindBlockHash(txHash), Is.EqualTo(replacement.Hash));
        }
        finally
        {
            releaseSweep.Set();
            await sweep;
            if (foreground is not null) await foreground;
        }
    }

    [TestCase(false, 5ul, TestName = "Insert tracks the lowest inserted block")]
    [TestCase(true, ulong.MaxValue, TestName = "InsertForMigration leaves the pointer to the migration")]
    public void Migration_pointer_is_advanced_only_by_the_normal_insert_path(bool viaMigration, ulong expectedMigratedBlockNumber)
    {
        const ulong blockNumber = 5;
        _storage.MigratedBlockNumber = ulong.MaxValue;

        (Block block, TxReceipt[] receipts) = PrepareBlock(Build.A.Block
            .WithNumber(blockNumber)
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject)
            .WithReceiptsRoot(TestItem.KeccakA)
            .TestObject);

        if (viaMigration)
        {
            ((IReceiptMigrationStore)_storage).InsertForMigration(block, receipts);
        }
        else
        {
            _storage.Insert(block, receipts);
        }

        Assert.That(_storage.MigratedBlockNumber, Is.EqualTo(expectedMigratedBlockNumber),
            "the migration owns the pointer under parallel out-of-order inserts, so only the normal Insert path may advance it");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Insert_batch_stores_its_blocks_in_one_write_and_then_lowers_the_migrated_block_number()
    {
        _storage.MigratedBlockNumber = ulong.MaxValue;
        (Block high, TxReceipt[] highReceipts) = PrepareBlock(BuildBlock(6, nonce: 0));
        (Block low, TxReceipt[] lowReceipts) = PrepareBlock(BuildBlock(5, nonce: 1));
        (Block mismatched, _) = PrepareBlock(BuildBlock(4, nonce: 2));
        int writeBatches = _receiptsDb.WriteBatchCount;
        int insertedEvents = 0;
        _storage.ReceiptsInserted += (_, _) => insertedEvents++;

        using (IReceiptsInsertBatch batch = _storage.StartInsertBatch())
        {
            batch.Insert(high, highReceipts);
            batch.Insert(low, lowReceipts);
            Assert.Throws<InvalidDataException>(() => batch.Insert(mismatched, []));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_storage.HasBlock(high.Number, high.Hash!), Is.False);
                Assert.That(_storage.FindBlockHash(lowReceipts[0].TxHash!), Is.Null);
                Assert.That(_storage.MigratedBlockNumber, Is.EqualTo(ulong.MaxValue));
                Assert.That(insertedEvents, Is.EqualTo(0));
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_receiptsDb.WriteBatchCount - writeBatches, Is.EqualTo(1));
            Assert.That(insertedEvents, Is.EqualTo(2));
            Assert.That(_storage.HasBlock(high.Number, high.Hash!), Is.True);
            Assert.That(_storage.HasBlock(low.Number, low.Hash!), Is.True);
            Assert.That(_storage.HasBlock(mismatched.Number, mismatched.Hash!), Is.False);
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions).KeyExists(mismatched.Transactions[0].Hash!), Is.False);
            Assert.That(_storage.FindBlockHash(lowReceipts[0].TxHash!), Is.EqualTo(low.Hash));
            Assert.That(_storage.MigratedBlockNumber, Is.EqualTo(low.Number));
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Default).Get(Keccak.Compute(nameof(PersistentReceiptStorage.MigratedBlockNumber)))!
                .ToULongFromBigEndianByteArrayWithoutLeadingZeros(), Is.EqualTo(low.Number));
        }

        static Block BuildBlock(ulong number, ulong nonce) => Build.A.Block
            .WithNumber(number)
            .WithTransactions(Build.A.Transaction.WithNonce(nonce).SignedAndResolved().TestObject)
            .WithReceiptsRoot(TestItem.KeccakA)
            .TestObject;
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Insert_batch_that_fails_to_commit_leaves_nothing_for_a_retry_to_skip_and_keeps_what_was_stored([Values] bool storedBefore)
    {
        IColumnsDb<ReceiptsColumns> columns = Substitute.For<IColumnsDb<ReceiptsColumns>>();
        columns.GetColumnDb(Arg.Any<ReceiptsColumns>()).Returns(call => _receiptsDb.GetColumnDb(call.Arg<ReceiptsColumns>()));
        IColumnsWriteBatch<ReceiptsColumns> failing = Substitute.For<IColumnsWriteBatch<ReceiptsColumns>>();
        IColumnsWriteBatch<ReceiptsColumns> discarded = new TestMemColumnsDb<ReceiptsColumns>().StartWriteBatch();
        failing.GetColumnBatch(Arg.Any<ReceiptsColumns>()).Returns(call => discarded.GetColumnBatch(call.Arg<ReceiptsColumns>()));
        failing.When(static batch => batch.Dispose()).Do(static _ => throw new IOException("Test failure"));
        columns.StartWriteBatch().Returns(failing, _receiptsDb.StartWriteBatch());
        PersistentReceiptStorage storage = new(columns, TestTieredBlockDataStore.Over(columns.GetColumnDb(ReceiptsColumns.Blocks), _flatFiles, _syncPivotStore),
            _specProvider, _receiptsRecovery, _blockTree, _blockStore, _receiptConfig, _decoder, logManager: _logManager)
        { MigratedBlockNumber = 0 };
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        if (storedBefore)
        {
            storage.Insert(block, receipts);
            storage.ClearCache();
        }

        IReceiptsInsertBatch failed = storage.StartInsertBatch();
        failed.Insert(block, receipts);
        // Must not cache receipts that are not committed.
        TxReceipt[] readBeforeCommit = storage.Get(block);
        Assert.That(failed.Dispose, Throws.TypeOf<IOException>());
        bool storedAfterFailure = storage.HasBlock(block.Number, block.Hash!);
        TxReceipt[] readAfterFailure = storage.Get(block);

        using (IReceiptsInsertBatch retry = storage.StartInsertBatch()) retry.Insert(block, receipts);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(readBeforeCommit, storedBefore ? Has.Length.EqualTo(receipts.Length) : Is.Empty);
            Assert.That(storedAfterFailure, Is.EqualTo(storedBefore));
            Assert.That(readAfterFailure, storedBefore ? Has.Length.EqualTo(receipts.Length) : Is.Empty);
            Assert.That(storage.HasBlock(block.Number, block.Hash!), Is.True);
            Assert.That(storage.FindBlockHash(receipts[0].TxHash!), Is.EqualTo(block.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Insert_that_fails_to_index_leaves_no_flat_file_receipts_for_a_retry_to_skip_and_no_stale_cached_ones([Values] bool fromNetwork, [Values] bool storedBefore)
    {
        IDb transactions = Substitute.For<IDb>();
        transactions.StartWriteBatch().Returns(static _ => throw new IOException("Test failure"));
        IColumnsDb<ReceiptsColumns> columns = Substitute.For<IColumnsDb<ReceiptsColumns>>();
        columns.GetColumnDb(Arg.Any<ReceiptsColumns>()).Returns(call =>
            call.Arg<ReceiptsColumns>() == ReceiptsColumns.Transactions ? transactions : _receiptsDb.GetColumnDb(call.Arg<ReceiptsColumns>()));
        ReceiptArrayStorageDecoder decoder = fromNetwork ? new ReceiptArrayStorageDecoder(compactEncoding: true) : _decoder;
        PersistentReceiptStorage storage = new(columns, TestTieredBlockDataStore.Over(_receiptsDb.GetColumnDb(ReceiptsColumns.Blocks), _flatFiles, _syncPivotStore),
            _specProvider, _receiptsRecovery, _blockTree, _blockStore, _receiptConfig, decoder, logManager: _logManager)
        { MigratedBlockNumber = 0 };
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        if (storedBefore)
        {
            storage.Insert(block, [.. receipts.Select(static receipt => new TxReceipt(receipt) { GasUsedTotal = 1 })], ensureCanonical: false);
            Assert.That(storage.Get(block)[0].GasUsedTotal, Is.EqualTo(1));
        }

        foreach (TxReceipt receipt in receipts) receipt.GasUsedTotal = 2;
        byte[] message = RlpTestHelper.EncodeSequence([.. receipts.Select(static receipt => new ReceiptMessageDecoder().Encode(receipt, RlpBehaviors.Eip658Receipts))]);

        Assert.That(() =>
        {
            if (fromNetwork) storage.TryInsertNetworkReceipts(block, message, withBloom: true, ensureCanonical: true);
            else storage.Insert(block, receipts, ensureCanonical: true);
        }, Throws.TypeOf<IOException>());
        using (Assert.EnterMultipleScope())
        {
            // The database stores the new receipts before their index.
            Assert.That(storage.HasBlock(block.Number, block.Hash!), Is.EqualTo(storedBefore || !flatFiles));
            Assert.That(storage.Get(block).FirstOrDefault()?.GasUsedTotal, Is.EqualTo(!flatFiles ? 2 : storedBefore ? 1 : null));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Insert_batch_commits_the_flat_file_receipts_of_the_blocks_that_were_indexed_only([Values] BatchInsert insert)
    {
        Assume.That(flatFiles, Is.True, "the database stores the receipts in the same batch");
        IColumnsWriteBatch<ReceiptsColumns> columnsBatch = Substitute.For<IColumnsWriteBatch<ReceiptsColumns>>();
        columnsBatch.GetColumnBatch(ReceiptsColumns.Transactions).Returns(new BatchThatFailsTheSecondWrite());
        IColumnsDb<ReceiptsColumns> columns = Substitute.For<IColumnsDb<ReceiptsColumns>>();
        columns.GetColumnDb(Arg.Any<ReceiptsColumns>()).Returns(call => _receiptsDb.GetColumnDb(call.Arg<ReceiptsColumns>()));
        columns.StartWriteBatch().Returns(columnsBatch);
        PersistentReceiptStorage storage = new(columns, TestTieredBlockDataStore.Over(_receiptsDb.GetColumnDb(ReceiptsColumns.Blocks), _flatFiles, _syncPivotStore),
            _specProvider, _receiptsRecovery, _blockTree, _blockStore, _receiptConfig, new ReceiptArrayStorageDecoder(compactEncoding: true), logManager: _logManager)
        { MigratedBlockNumber = 0 };
        (Block Block, TxReceipt[] Receipts)[] inserts = [.. Enumerable.Range(1, 3).Select(number => PrepareBlock(Build.A.Block
            .WithNumber((ulong)number)
            .WithTransactions(Build.A.Transaction.WithNonce((ulong)number).SignedAndResolved().TestObject)
            .WithReceiptsRoot(TestItem.KeccakA)
            .TestObject))];

        using (IPreparedReceiptsInsertBatch batch = (IPreparedReceiptsInsertBatch)storage.StartInsertBatch())
        {
            Insert(batch, inserts[0]);
            Assert.That(() => Insert(batch, inserts[1]), Throws.TypeOf<IOException>());
            Insert(batch, inserts[2]);
        }

        Assert.That(inserts.Select(entry => _flatFiles.Contains(entry.Block.Number, entry.Block.Hash!)), Is.EqualTo(new[] { true, false, true }));

        void Insert(IPreparedReceiptsInsertBatch batch, (Block Block, TxReceipt[] Receipts) entry)
        {
            switch (insert)
            {
                case BatchInsert.Decoded:
                    batch.Insert(entry.Block, entry.Receipts);
                    break;
                case BatchInsert.Network:
                    batch.TryInsertNetworkReceipts(entry.Block, RlpTestHelper.EncodeSequence([.. entry.Receipts.Select(static receipt => new ReceiptMessageDecoder().Encode(receipt, RlpBehaviors.Eip658Receipts))]), withBloom: true);
                    break;
                default:
                    Assert.That(batch.TryPrepare(entry.Block, entry.Receipts, _specProvider.GetSpec(entry.Block.Header), out PreparedReceiptsInsert? prepared), Is.True);
                    batch.InsertPrepared(prepared!);
                    break;
            }
        }
    }

    public enum BatchInsert { Decoded, Network, Prepared }

    private sealed class BatchThatFailsTheSecondWrite : IWriteBatch
    {
        private int _writes;

        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (++_writes == 2) throw new IOException("Test failure");
        }

        public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => throw new NotSupportedException();
        public void Clear() { }
        public void Dispose() { }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Insert_batch_indexes_the_receipts_that_are_stored_when_the_commit_fails_halfway()
    {
        using FlatFileStore files = new(Path.Combine(_flatFilesDirectory.Path, "failing"), FlatFileCodec.None, FlatFileStore.MaxOpenFiles, FileAccess.ReadWrite);
        PersistentReceiptStorage storage = new(_receiptsDb, TestTieredBlockDataStore.Over(_receiptsDb.GetColumnDb(ReceiptsColumns.Blocks), new FailingAfterWriteStore(files), _syncPivotStore),
            _specProvider, _receiptsRecovery, _blockTree, _blockStore, _receiptConfig, _decoder, logManager: _logManager)
        { MigratedBlockNumber = 0 };
        (Block block, TxReceipt[] receipts) = PrepareBlock();

        IReceiptsInsertBatch batch = storage.StartInsertBatch();
        batch.Insert(block, receipts);
        Assert.That(batch.Dispose, Throws.TypeOf<IOException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.HasBlock(block.Number, block.Hash!), Is.True);
            Assert.That(storage.FindBlockHash(receipts[0].TxHash!), Is.EqualTo(block.Hash));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Insert_batch_does_not_raise_the_migrated_block_number()
    {
        _storage.MigratedBlockNumber = 3;
        (Block block, TxReceipt[] receipts) = PrepareBlock(Build.A.Block.WithNumber(6)
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject)
            .WithReceiptsRoot(TestItem.KeccakA).TestObject);
        using (IReceiptsInsertBatch batch = _storage.StartInsertBatch())
        {
            batch.Insert(block, receipts);
        }

        Assert.That(_storage.MigratedBlockNumber, Is.EqualTo(3ul));
    }

    [Test]
    public void Insert_batch_invalidates_location_after_an_intervening_canonical_write()
    {
        _receiptConfig.CompactTxIndex = false;
        CreateStorage();

        Block staged = Build.A.Block
            .WithNumber(1)
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject)
            .WithReceiptsRoot(TestItem.KeccakA)
            .TestObject;
        (staged, TxReceipt[] stagedReceipts) = PrepareBlock(staged);

        using (IReceiptsInsertBatch batch = _storage.StartInsertBatch())
        {
            batch.Insert(staged, stagedReceipts);

            Block intervening = Build.A.Block
                .WithNumber(staged.Number)
                .WithTransactions(staged.Transactions)
                .WithReceiptsRoot(TestItem.KeccakB)
                .WithExtraData([1])
                .TestObject;
            PrepareBlock(intervening);
            _blockTree.FindBestSuggestedHeader().Returns(intervening.Header);
            _storage.Insert(intervening, [Build.A.Receipt.TestObject]);
            _blockTree.BlockAddedToMain += Raise.EventWith(new BlockReplacementEventArgs(intervening));

            Assert.That(_storage.FindBlockHash(staged.Transactions[0].Hash!), Is.EqualTo(intervening.Hash));
        }

        Hash256 txHash = staged.Transactions[0].Hash!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.FindBlockHash(txHash), Is.EqualTo(staged.Hash));
            Assert.That(_receiptsDb.GetColumnDb(ReceiptsColumns.Transactions).Get(txHash), Is.EqualTo(staged.Hash!.BytesToArray()));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deriving_from_state_skips_bodies_on_the_processing_path()
    {
        _receiptConfig.DeriveFromState = true;
        CreateStorage();

        Block block = ProcessBlock();

        Assert.That(BodyIsPersisted(block), Is.False);
    }

    // Pre-EIP-658 receipts carry a post-transaction state root that re-execution cannot reproduce.
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void Deriving_from_state_still_stores_pre_eip658_bodies(bool eip658Enabled, bool expectPersisted)
    {
        _specProvider.GenesisSpec = eip658Enabled ? Byzantium.Instance : SpuriousDragon.Instance;
        _specProvider.NextForkSpec = _specProvider.GenesisSpec;
        _receiptConfig.DeriveFromState = true;
        CreateStorage();

        Block block = ProcessBlock();

        Assert.That(BodyIsPersisted(block), Is.EqualTo(expectPersisted));
    }

    // Migration deletes the legacy key after re-inserting, so a skipped write there would destroy the bodies.
    [Test]
    public void Deriving_from_state_does_not_skip_bodies_outside_block_processing([Values] bool viaMigration)
    {
        _receiptConfig.DeriveFromState = true;
        CreateStorage();

        (Block block, TxReceipt[] receipts) = PrepareBlock();
        if (viaMigration)
            ((IReceiptMigrationStore)_storage).InsertForMigration(block, receipts);
        else
            _storage.Insert(block, receipts);

        Assert.That(BodyIsPersisted(block), Is.True);
    }

    // A body skipped while capture is unhealthy is lost once the block leaves the in-memory tier.
    [Test]
    [MaxTime(Timeout.MaxTestTime)]
    public void Deriving_from_state_stores_bodies_without_healthy_history_capture([Values(false, null)] bool? captureHealthy)
    {
        _receiptConfig.DeriveFromState = true;
        if (captureHealthy is { } health)
        {
            CreateStorage(captureHealthy: health);
        }
        else
        {
            _decoder = new ReceiptArrayStorageDecoder(useCompactReceipts);
            _storage = new PersistentReceiptStorage(
                _receiptsDb,
                TestTieredBlockDataStore.DatabaseOnly(_receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)), _specProvider, _receiptsRecovery, _blockTree, _blockStore, _receiptConfig, _decoder)
            { MigratedBlockNumber = 0 };
        }

        Block block = ProcessBlock();

        Assert.That(BodyIsPersisted(block), Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Storing_bodies_is_the_default()
    {
        Block block = ProcessBlock();

        Assert.That(BodyIsPersisted(block), Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deriving_from_state_persists_retained_bodies_when_capture_stops()
    {
        _receiptConfig.DeriveFromState = true;
        CreateStorage();
        IStateHistoryCaptureStatus captureStatus = _captureStatus;
        Block block = ProcessBlock();
        Assert.That(BodyIsPersisted(block), Is.False, "precondition: the body is skipped while capture is healthy");

        captureStatus.CaptureDisabled += Raise.Event<Action>();

        Assert.That(BodyIsPersisted(block), Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deriving_from_state_drops_retained_bodies_once_the_watermark_covers_them()
    {
        _receiptConfig.DeriveFromState = true;
        CreateStorage();
        IStateHistoryCaptureStatus captureStatus = _captureStatus;
        Block block = ProcessBlock();

        captureStatus.WatermarkAdvanced += Raise.Event<Action<ulong>>((ulong)block.Number);
        captureStatus.CaptureDisabled += Raise.Event<Action>();

        Assert.That(BodyIsPersisted(block), Is.False);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deriving_from_state_keeps_retaining_bodies_above_the_watermark()
    {
        _receiptConfig.DeriveFromState = true;
        CreateStorage();
        IStateHistoryCaptureStatus captureStatus = _captureStatus;
        Block block = ProcessBlock();

        captureStatus.WatermarkAdvanced += Raise.Event<Action<ulong>>((ulong)block.Number - 1);
        captureStatus.CaptureDisabled += Raise.Event<Action>();

        Assert.That(BodyIsPersisted(block), Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deriving_from_state_stores_bodies_once_the_retention_cap_is_reached()
    {
        _receiptConfig.DeriveFromState = true;
        CreateStorage();

        Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;
        Block InsertBlockNumber(ulong number)
        {
            Block block = Build.A.Block.WithNumber(number).WithTransactions(tx).WithReceiptsRoot(TestItem.KeccakA).TestObject;
            _storage.InsertDeferred(block, [Build.A.Receipt.WithCalculatedBloom().TestObject], _specProvider.GetSpec((ForkActivation)number));
            return block;
        }

        Block firstRetained = InsertBlockNumber(1);
        for (ulong number = 2; number <= PersistentReceiptStorage.MaxRetainedBodies; number++)
        {
            InsertBlockNumber(number);
        }
        Block overflow = InsertBlockNumber(PersistentReceiptStorage.MaxRetainedBodies + 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(BodyIsPersisted(overflow), Is.True, "at the cap the body must write through");
            Assert.That(BodyIsPersisted(firstRetained), Is.False, "below the cap the skip must keep applying");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deriving_from_state_stores_bodies_once_the_retention_byte_cap_is_reached()
    {
        _receiptConfig.DeriveFromState = true;
        CreateStorage();

        // One shared array: the estimate counts it per block, so the test never holds that much.
        const int LogDataBytes = 8 * 1024 * 1024;
        int blocksToSaturate = (int)(PersistentReceiptStorage.MaxRetainedBytes / LogDataBytes);
        Assert.That(blocksToSaturate, Is.LessThan(PersistentReceiptStorage.MaxRetainedBodies),
            "precondition: the byte cap must bind before the block cap on log-heavy blocks");

        LogEntry heavyLog = new(TestItem.AddressA, new byte[LogDataBytes], [TestItem.KeccakA]);
        Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;
        Block InsertHeavyBlock(ulong number)
        {
            Block block = Build.A.Block.WithNumber(number).WithTransactions(tx).WithReceiptsRoot(TestItem.KeccakA).TestObject;
            _storage.InsertDeferred(block, [Build.A.Receipt.WithLogs(heavyLog).WithCalculatedBloom().TestObject],
                _specProvider.GetSpec((ForkActivation)number));
            return block;
        }

        Block firstRetained = InsertHeavyBlock(1);
        for (ulong number = 2; number <= (ulong)blocksToSaturate; number++)
        {
            InsertHeavyBlock(number);
        }

        Assert.That(_storage.RetainedBytes, Is.GreaterThanOrEqualTo(PersistentReceiptStorage.MaxRetainedBytes),
            "precondition: retention must be saturated by bytes at this point");

        Block overflow = InsertHeavyBlock((ulong)blocksToSaturate + 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(BodyIsPersisted(overflow), Is.True, "at the byte cap the body must write through");
            Assert.That(BodyIsPersisted(firstRetained), Is.False, "below the cap the skip must keep applying");
        }
    }

    // A removal that drops a body without subtracting its bytes latches the skip off once the drift exceeds the cap.
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Removing_receipts_keeps_the_retained_byte_count_in_step()
    {
        _receiptConfig.DeriveFromState = true;
        CreateStorage();
        IStateHistoryCaptureStatus captureStatus = _captureStatus;

        Block block = ProcessBlock();
        Assert.That(_storage.RetainedBytes, Is.GreaterThan(0), "precondition: the skipped body is retained");

        _storage.RemoveReceipts(block);
        long afterRemoval = _storage.RetainedBytes;

        captureStatus.CaptureDisabled += Raise.Event<Action>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterRemoval, Is.Zero, "removal must subtract the body's bytes");
            Assert.That(_storage.RetainedBodyCount, Is.Zero);
            Assert.That(BodyIsPersisted(block), Is.False, "a removed body must not be resurrected by the disable flush");
        }
    }

    // The disable flush may drain between the health check that skipped the write and the retention add.
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Deriving_from_state_persists_a_body_skipped_concurrently_with_the_disable()
    {
        _receiptConfig.DeriveFromState = true;
        CreateStorage();
        _captureStatus.CaptureHealthy.Returns(true, false);

        Block block = ProcessBlock();

        Assert.That(BodyIsPersisted(block), Is.True);
    }

    private Block ProcessBlock()
    {
        (Block block, TxReceipt[] receipts) = PrepareBlock();
        _storage.InsertDeferred(block, receipts, _specProvider.GetSpec((ForkActivation)block.Header.Number));
        return block;
    }

    // A fresh instance has an empty receipts cache, so this reads through to the column.
    private bool BodyIsPersisted(Block block)
    {
        CreateStorage();
        return _storage.HasBlock(block.Number, block.Hash!);
    }

    private (Block block, TxReceipt[] receipts) PrepareBlock(Block? block = null, bool isFinalized = false, ulong? headNumber = null)
    {
        block ??= Build.A.Block
            .WithNumber(1)
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject)
            .WithReceiptsRoot(TestItem.KeccakA)
            .TestObject;

        _blockTree.FindBlock(block.Hash!).Returns(block);
        _blockTree.FindBlock(block.Number).Returns(block);
        _blockTree.FindHeader(block.Number).Returns(block.Header);
        _blockTree.FindBlockHash(block.Number).Returns(block.Hash);
        _blockStore.GetReceiptRecoveryBlock(block.Number, block.Hash!).Returns(new ReceiptRecoveryBlock(block));
        if (isFinalized)
        {
            BlockHeader farHead = Build.A.BlockHeader
                .WithNumber(Reorganization.MaxDepth + 5)
                .TestObject;
            _blockTree.FindBestSuggestedHeader().Returns(farHead);
        }

        if (headNumber is not null)
        {
            BlockHeader farHead = Build.A.BlockHeader
                .WithNumber(headNumber.Value)
                .TestObject;
            _blockTree.FindBestSuggestedHeader().Returns(farHead);
        }

        TxReceipt[] receipts = Array.Empty<TxReceipt>();
        if (block.Transactions.Length == 1)
        {
            receipts = [Build.A.Receipt.WithCalculatedBloom().TestObject];
        }
        return (block, receipts);
    }

    private readonly record struct RecoveredLogFields(Hash256? TransactionHash, int Index, ulong BlockNumber, Hash256 BlockHash);

    private RecoveredLogFields RecoverFirstLogFields(Block block)
    {
        Assert.That(_storage.TryGetReceiptsIterator(block.Number, block.Hash!, out ReceiptsIterator iterator), Is.True);
        try
        {
            Assert.That(iterator.TryGetNext(out TxReceiptStructRef receipt), Is.True);
            bool recovered = iterator.RecoverLogFieldsIfNeeded(ref receipt, out ValueHash256 transactionHash);
            return new RecoveredLogFields(recovered ? transactionHash.ToCommitment() : null, receipt.Index, receipt.BlockNumber, receipt.BlockHash.ToCommitment());
        }
        finally
        {
            iterator.Dispose();
        }
    }

    private byte[] ReadStoredReceipts(Block block) =>
        _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks).Get(StoredReceiptsKey(block))!;

    private void WriteStoredReceipts(Block block, byte[] value) =>
        _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks).Set(StoredReceiptsKey(block), value);

    private static byte[] StoredReceiptsKey(Block block)
    {
        byte[] key = new byte[40];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(block.Number, block.Hash!, key);
        return key;
    }

    private sealed class BlockingSweepDb(ManualResetEventSlim entered, ManualResetEventSlim release) : TestMemDb
    {
        private int _pauseNextWrite;

        public void PauseNextWrite() => Volatile.Write(ref _pauseNextWrite, 1);

        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (Interlocked.Exchange(ref _pauseNextWrite, 0) == 1)
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The sweep write was not released.");
            }

            base.Set(key, value, flags);
        }
    }

    private sealed class MarkedTxReceipt(TxReceipt receipt) : TxReceipt(receipt);

    /// <summary>
    /// Wraps the registered storage decoder until disposed, marking only receipts with
    /// <see cref="MarkerGasUsedTotal"/> so that parallel tests sharing the global registry are unaffected.
    /// </summary>
    private sealed class MarkingStorageDecoder : RlpDecoder<TxReceipt>, IReceiptRefDecoder, IDisposable
    {
        public const ulong MarkerGasUsedTotal = 0x5EED_5EED;

        private static readonly RlpDecoderKey Key = new(typeof(TxReceipt), RlpDecoderKey.Storage);
        private readonly IRlpDecoder<TxReceipt> _inner;
        private readonly IReceiptRefDecoder _innerRef;
        private int _markedWrites;
        private int _markedRefReads;

        private MarkingStorageDecoder(IRlpDecoder<TxReceipt> inner)
        {
            _inner = inner;
            _innerRef = (IReceiptRefDecoder)inner;
        }

        public int MarkedWrites => Volatile.Read(ref _markedWrites);
        public int MarkedRefReads => Volatile.Read(ref _markedRefReads);
        public bool CanDecodeBloom => _innerRef.CanDecodeBloom;

        public static MarkingStorageDecoder Register()
        {
            MarkingStorageDecoder decoder = new(Rlp.GetDecoder<TxReceipt>(RlpDecoderKey.Storage)!);
            Rlp.RegisterDecoder(Key, decoder);
            return decoder;
        }

        public void Dispose() => Rlp.RegisterDecoder(Key, _inner);

        public override int GetLength(TxReceipt item, RlpBehaviors rlpBehaviors = RlpBehaviors.None) => _inner.GetLength(item, rlpBehaviors);

        public override void Encode(ref RlpWriter writer, TxReceipt item, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
        {
            if (item is MarkedTxReceipt) Interlocked.Increment(ref _markedWrites);
            _inner.Encode(ref writer, item, rlpBehaviors);
        }

        protected override TxReceipt? DecodeInternal(ref RlpReader decoderContext, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
        {
            TxReceipt? receipt = _inner.Decode(ref decoderContext, rlpBehaviors);
            return receipt?.GasUsedTotal == MarkerGasUsedTotal ? new MarkedTxReceipt(receipt) : receipt;
        }

        public void DecodeStructRef(scoped ref RlpReader decoderContext, RlpBehaviors rlpBehaviors, out TxReceiptStructRef item)
        {
            _innerRef.DecodeStructRef(ref decoderContext, rlpBehaviors, out item);
            if (item.GasUsedTotal == MarkerGasUsedTotal) Interlocked.Increment(ref _markedRefReads);
        }

        public void DecodeLogEntryStructRef(scoped ref RlpReader decoderContext, RlpBehaviors none, out LogEntryStructRef current) =>
            _innerRef.DecodeLogEntryStructRef(ref decoderContext, none, out current);

        public Hash256[] DecodeTopics(RlpReader reader, RlpBehaviors rlpBehaviors = RlpBehaviors.None) => _innerRef.DecodeTopics(reader, rlpBehaviors);
    }

    private sealed class StorageDecoderWithoutRefDecoding : RlpDecoder<TxReceipt>
    {
        public override int GetLength(TxReceipt item, RlpBehaviors rlpBehaviors = RlpBehaviors.None) =>
            CompactReceiptStorageDecoder.Instance.GetLength(item, rlpBehaviors);

        public override void Encode(ref RlpWriter writer, TxReceipt item, RlpBehaviors rlpBehaviors = RlpBehaviors.None) =>
            CompactReceiptStorageDecoder.Instance.Encode(ref writer, item, rlpBehaviors);

        protected override TxReceipt? DecodeInternal(ref RlpReader reader, RlpBehaviors rlpBehaviors = RlpBehaviors.None) =>
            CompactReceiptStorageDecoder.Instance.Decode(ref reader, rlpBehaviors);
    }

    private (Block block, TxReceipt[] receipts) InsertBlock(Block? block = null, bool isFinalized = false, ulong? headNumber = null, WriteFlags writeFlags = WriteFlags.None)
    {
        (block, TxReceipt[] receipts) = PrepareBlock(block, isFinalized, headNumber);
        _storage.Insert(block, receipts, writeFlags: writeFlags);
        _receiptsRecovery.TryRecover(new ReceiptRecoveryBlock(block), receipts);

        return (block, receipts);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Concurrent_transaction_hash_calculation_during_network_receipt_insert_preserves_tx_index()
    {
        Assume.That(useCompactReceipts, "Only compact receipts encode network receipts.");

        EthereumEcdsa ecdsa = new(_specProvider.ChainId);
        ReceiptMessageDecoder decoder = new();
        const int txCount = 24;

        for (int iteration = 0; iteration < 16; iteration++)
        {
            Transaction[] sourceTxs = new Transaction[txCount];
            TxReceipt[] receipts = new TxReceipt[txCount];
            Hash256[] expectedTxHashes = new Hash256[txCount];
            byte[][] encodedReceipts = new byte[txCount][];

            for (int i = 0; i < txCount; i++)
            {
                Transaction signed = Build.A.Transaction
                    .WithNonce((ulong)(iteration * txCount + i))
                    .WithGasLimit(21_000)
                    .SignedAndResolved(ecdsa, TestItem.PrivateKeyA)
                    .TestObject;
                expectedTxHashes[i] = signed.CalculateHash();
                sourceTxs[i] = signed;

                TxReceipt receipt = Build.A.Receipt
                    .WithStatusCode(StatusCode.Success)
                    .WithGasUsedTotal((ulong)(i + 1) * 21_000)
                    .WithBloom(Bloom.Empty)
                    .WithLogs([])
                    .TestObject;
                receipts[i] = receipt;
                encodedReceipts[i] = decoder.Encode(receipt, RlpBehaviors.Eip658Receipts);
            }

            Hash256 receiptsRoot = ReceiptsRootCalculator.Instance.GetReceiptsRoot(receipts, _specProvider.GenesisSpec, null);
            Block encodedSourceBlock = Build.A.Block
                .WithNumber(100 + iteration)
                .WithTransactions(sourceTxs)
                .WithReceiptsRoot(receiptsRoot)
                .TestObject;
            byte[] blockRlp = new BlockDecoder().Encode(encodedSourceBlock);
            Transaction[] decodedTxs = BlockBodyDecoder.DecodeEncodedTransactionsOfBlock(blockRlp);
            // Mix pooled-owner PreHash entries with shared-array PreHash entries to exercise both paths under contention.
            for (int i = 0; i < txCount; i += 3)
            {
                byte[] standaloneTxRlp = TxDecoder.Instance.Encode(sourceTxs[i]);
                decodedTxs[i].SetPreHash(standaloneTxRlp);
            }

            try
            {
                Block targetBlock = new(encodedSourceBlock.Header, new BlockBody(decodedTxs, []));
                _blockTree.FindBlockHash(targetBlock.Number).Returns(targetBlock.Hash);
                byte[] networkReceiptsRlp = RlpTestHelper.EncodeSequence(encodedReceipts);

                using ManualResetEventSlim startGate = new(false);
                Task racer = Task.Run(() =>
                {
                    startGate.Wait();
                    for (int i = 0; i < decodedTxs.Length; i++)
                    {
                        _ = decodedTxs[i].Hash;
                    }
                });

                using (IReceiptsInsertBatch batch = _storage.StartInsertBatch())
                {
                    startGate.Set();
                    Assert.That(batch.TryInsertNetworkReceipts(targetBlock, networkReceiptsRlp, withBloom: true), Is.True);
                }

                racer.GetAwaiter().GetResult();

                TxReceipt[] storedReceipts = _storage.Get(encodedSourceBlock);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(storedReceipts, Has.Length.EqualTo(txCount), $"iter {iteration} receipt count");
                    for (int i = 0; i < txCount; i++)
                    {
                        Assert.That(_storage.FindBlockHash(expectedTxHashes[i]), Is.EqualTo(targetBlock.Hash), $"iter {iteration} tx index {i}");
                        Assert.That(storedReceipts[i].TxHash, Is.EqualTo(expectedTxHashes[i]), $"iter {iteration} stored receipt tx hash {i}");
                    }
                }
            }
            finally
            {
                foreach (Transaction tx in decodedTxs) TxDecoder.TxObjectPool.Return(tx);
            }
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Prepared_receipts_insert_releases_buffers_once_and_recovers_fallback_tx_hashes([Values] bool networkEncoded)
    {
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).WithType(TxType.EIP1559).SignedAndResolved().TestObject).TestObject;
        _blockTree.FindBlockHash(block.Number).Returns(block.Hash);
        byte[] encodedBlock = new BlockDecoder().Encode(block);
        TxReceipt[] receipts = CreateReceipts();
        foreach (TxReceipt receipt in receipts) receipt.Bloom = new Bloom(receipt.Logs);
        ReceiptMessageDecoder messageDecoder = new();
        byte[] networkReceipts = RlpTestHelper.EncodeSequence([.. receipts.Select(r => messageDecoder.Encode(r, RlpBehaviors.Eip658Receipts))]);
        IReleaseSpec spec = _specProvider.GetSpec(block.Header);

        // Simulate body pruning between preparation and commit so fallback recovery from prepared txHashes is exercised.
        _blockStore.Get(block.Number, block.Hash!, Arg.Any<RlpBehaviors>(), Arg.Any<bool>()).Returns((Block?)null);
        ReceiptsEventArgs? published = null;
        _storage.ReceiptsInserted += (_, args) => published = args;

        using IReceiptsInsertBatch batch = _storage.StartInsertBatch();
        IPreparedReceiptsInsertBatch preparedBatch = (IPreparedReceiptsInsertBatch)batch;

        bool TryPrepareOne(out PreparedReceiptsInsert? item) => networkEncoded
            ? preparedBatch.TryPrepareNetworkReceipts(block.Header, encodedBlock, networkReceipts, withBloom: true, spec, out item)
            : preparedBatch.TryPrepare(block, CreateReceipts(), spec, out item);

        bool canPrepare = TryPrepareOne(out PreparedReceiptsInsert? disposedBeforeInsert);
        if (networkEncoded && !useCompactReceipts)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(canPrepare, Is.False);
                Assert.That(disposedBeforeInsert, Is.Null);
            }

            return;
        }

        Assert.That(canPrepare, Is.True);
        PreparedReceiptsInsert disposedCopy = disposedBeforeInsert!;
        disposedBeforeInsert!.Dispose();
        disposedCopy.Dispose();
        Assert.Throws<ObjectDisposedException>(() => preparedBatch.InsertPrepared(disposedCopy));

        Assert.That(TryPrepareOne(out PreparedReceiptsInsert? toInsert), Is.True);
        PreparedReceiptsInsert insertedCopy = toInsert!;
        preparedBatch.InsertPrepared(toInsert!);
        Assert.Throws<ObjectDisposedException>(() => preparedBatch.InsertPrepared(insertedCopy));
        insertedCopy.Dispose();

        batch.Dispose();

        Assert.That(published, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storage.HasBlock(block.Number, block.Hash!), Is.True);
            Assert.That(_storage.FindBlockHash(block.Transactions[0].Hash!), Is.EqualTo(block.Hash));
            Assert.That(_storage.FindBlockHash(block.Transactions[1].Hash!), Is.EqualTo(block.Hash));
            Assert.That(published!.TxReceipts, Has.Length.EqualTo(2));
            Assert.That(published.TxReceipts[0].BlockHash, Is.EqualTo(block.Hash));
            Assert.That(published.TxReceipts[0].BlockNumber, Is.EqualTo(block.Number));
            Assert.That(published.TxReceipts[0].TxHash, Is.EqualTo(block.Transactions[0].Hash));
            Assert.That(published.TxReceipts[0].GasUsed, Is.EqualTo(21_000UL));
            Assert.That(published.TxReceipts[1].TxHash, Is.EqualTo(block.Transactions[1].Hash));
            Assert.That(published.TxReceipts[1].Index, Is.EqualTo(1));
            Assert.That(published.TxReceipts[1].GasUsed, Is.EqualTo(79_000UL));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Direct_network_receipts_skip_hashing_when_hashes_are_not_stored_or_indexed()
    {
        Assume.That(useCompactReceipts, "Only compact receipts encode network receipts.");

        using TestMemColumnsDb<ReceiptsColumns> db = new();
        ReceiptConfig config = new() { StoreTxHashes = false };
        PersistentReceiptStorage storage = new(db, TestTieredBlockDataStore.DatabaseOnly(db.GetColumnDb(ReceiptsColumns.Blocks)), _specProvider, _receiptsRecovery, _blockTree, _blockStore, config, ReceiptArrayStorageDecoder.WithoutTxHashes);

        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).WithType(TxType.EIP1559).SignedAndResolved().TestObject).TestObject;
        byte[] encodedBlock = new BlockDecoder().Encode(block);
        Transaction[] unhashedTransactions = BlockBodyDecoder.DecodeEncodedTransactionsOfBlock(encodedBlock);
        try
        {
            Block unhashedBlock = new(block.Header, new BlockBody(unhashedTransactions, []));
            TxReceipt[] receipts = CreateReceipts();
            foreach (TxReceipt receipt in receipts) receipt.Bloom = new Bloom(receipt.Logs);
            ReceiptMessageDecoder messageDecoder = new();
            byte[] validMessage = RlpTestHelper.EncodeSequence([.. receipts.Select(r => messageDecoder.Encode(r, RlpBehaviors.Eip658Receipts))]);
            byte[] wrongCountMessage = RlpTestHelper.EncodeSequence([messageDecoder.Encode(receipts[0], RlpBehaviors.Eip658Receipts)]);

            Assert.Throws<InvalidDataException>(() =>
                storage.TryInsertNetworkReceipts(unhashedBlock, wrongCountMessage, withBloom: true, ensureCanonical: false));
            Assert.That(storage.TryInsertNetworkReceipts(unhashedBlock, validMessage, withBloom: true, ensureCanonical: false), Is.True);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(unhashedTransactions.All(static tx => !tx.IsHashCalculated), Is.True, "transactions should stay unhashed");
                Assert.That(storage.HasBlock(block.Number, block.Hash!), Is.True);
                Assert.That(db.GetColumnDb(ReceiptsColumns.Transactions).GetAll(), Is.Empty);
            }
        }
        finally
        {
            foreach (Transaction tx in unhashedTransactions) TxDecoder.TxObjectPool.Return(tx);
        }
    }

    private sealed class FailingAfterWriteStore(IFlatFileStore store) : IFlatFileStore
    {
        public bool TakesWrites => true;
        public IFlatFileWriter BeginWrite(ulong blockNumber) => store.BeginWrite(blockNumber);
        public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
        {
            store.TryWrite(blockNumber, blockHash, value, writeFlags);
            throw new IOException("Test failure");
        }

        public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash) => store.Get(blockNumber, blockHash);
        public bool Contains(ulong blockNumber, in ValueHash256 blockHash) => store.Contains(blockNumber, blockHash);
        public void Delete(ulong blockNumber, in ValueHash256 blockHash) => store.Delete(blockNumber, blockHash);
        public void DeleteRange(ulong fromInclusive, ulong toExclusive, Action syncDatabase) => store.DeleteRange(fromInclusive, toExclusive, syncDatabase);
        public void DropForks(ulong upToInclusive, Func<ulong, ValueHash256?> getCanonicalHash) => store.DropForks(upToInclusive, getCanonicalHash);
        public void Flush() => store.Flush();
    }
}
