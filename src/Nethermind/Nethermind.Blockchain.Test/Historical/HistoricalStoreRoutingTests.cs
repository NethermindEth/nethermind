// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Historical;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Historical;

/// <summary>How the block, receipt and block access list stores divide their data between their database and the historical store.</summary>
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class HistoricalStoreRoutingTests
{
    private const ulong Pivot = 10;

    public enum StoreKind { Blocks, Receipts, CompactReceipts, BlockAccessLists }

    private readonly TempPath _directory = TempPath.GetTempDirectory();
    private readonly ISyncPivotStore _syncPivotStore = Substitute.For<ISyncPivotStore>();
    private HistoricalBlobStore _historical = null!;

    [SetUp]
    public void SetUp()
    {
        _syncPivotStore.SyncPivot.Returns((Pivot, TestItem.KeccakA));
        _historical = new HistoricalBlobStore(_directory.Path, HistoricalBlobCodec.None);
    }

    [TearDown]
    public void TearDown()
    {
        _historical.Dispose();
        _directory.Dispose();
    }

    [Test]
    public void Stores_a_block_historically_up_to_the_pivot_unless_another_one_has_its_slot([Values] StoreKind kind)
    {
        StoreUnderTest store = CreateStore(kind, _historical);
        Block below = BlockAt(Pivot - 1);
        Block atPivot = BlockAt(Pivot);
        Block above = BlockAt(Pivot + 1);
        Block sibling = BlockAt(Pivot, nonce: 1);
        foreach (Block block in new[] { below, atPivot, above, sibling }) store.Insert(block);

        using (Assert.EnterMultipleScope())
        {
            AssertStored(store, below, historical: true, database: false);
            AssertStored(store, atPivot, historical: true, database: false);
            AssertStored(store, above, historical: false, database: true);
            AssertStored(store, sibling, historical: false, database: true);
        }

        // Another block becomes canonical below a pivot that was rewound and moved up again.
        store.Delete(atPivot);
        store.Insert(sibling);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Has(atPivot), Is.False);
            AssertStored(store, sibling, historical: true, database: true);
        }
    }

    [Test]
    public void Deletes_from_both_places([Values] StoreKind kind, [Values] bool byRange)
    {
        StoreUnderTest store = CreateStore(kind, _historical);
        Block deleted = BlockAt(4);
        Block kept = BlockAt(5);
        store.Insert(deleted);
        store.Insert(kept);
        // As a crash between the flush and the delete of a move leaves it.
        using (IMemoryOwner<byte> payload = _historical.Get(deleted.Number, deleted.Hash!)!) store.Database.Set(KeyOf(deleted), payload.Memory.ToArray());

        if (byRange) store.DeleteRange(deleted.Number, deleted.Number + 1);
        else store.Delete(deleted);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Has(deleted), Is.False);
            Assert.That(store.Database.KeyExists(KeyOf(deleted)), Is.False);
            AssertStored(store, kept, historical: true, database: false);
        }
    }

    [Test]
    public void Reads_an_entry_that_moves_between_the_two_lookups([Values] StoreKind kind)
    {
        MovingBlobStore moving = new(_historical);
        StoreUnderTest store = CreateStore(kind, moving);
        Block block = BlockAt(3);
        store.Insert(block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Has(block), Is.True);
            foreach ((string name, Func<Block, byte[]?> read) in store.Reads)
            {
                moving.Restart();
                Assert.That(read(block), Is.EqualTo(PayloadOf(block)), name);
            }
        }
    }

    [Test]
    public async Task Writes_deferred_blocks_to_the_database([Values(StoreKind.Blocks, StoreKind.BlockAccessLists)] StoreKind kind)
    {
        Block block = BlockAt(3);
        await using DeferredBlockDataWriter writer = DeferredWriteTestHelpers.ManualWriter();
        StoreUnderTest store = CreateStore(kind, _historical, writer);
        store.InsertDeferred(block);
        writer.Pump();

        AssertStored(store, block, historical: false, database: true);
    }

    [Test]
    public void Stores_the_same_bytes_from_an_encoded_body_as_the_database([Values(0, 3)] int transactionCount)
    {
        Block block = Build.A.Block.WithNumber(3).WithTransactions(transactionCount, MainnetSpecProvider.Instance).TestObject;
        byte[] encodedBody = new BlockBodyDecoder().Encode(block.Body);
        TestMemDb blocksDb = new();
        new BlockStore(blocksDb, Tiered(blocksDb, _historical)).Insert(block.Header, encodedBody);

        using IMemoryOwner<byte> stored = _historical.Get(block.Number, block.Hash!)!;
        Assert.That(stored.Memory.ToArray(), Is.EqualTo(new BlockDecoder().Encode(block)));
    }

    [Test]
    public void GetRlps_mixes_historical_and_database_blocks([Values] bool allHistorical)
    {
        TestMemDb blocksDb = new();
        BlockStore store = new(blocksDb, Tiered(blocksDb, _historical));
        Block[] blocks = [BlockAt(Pivot), BlockAt(allHistorical ? Pivot - 1 : Pivot + 1), BlockAt(3)];
        foreach (Block block in blocks) store.Insert(block);
        (ulong, ValueHash256)[] keys = [.. blocks.Select(static block => (block.Number, block.Hash!.ValueHash256)), .. allHistorical ? Array.Empty<(ulong, ValueHash256)>() : [(4ul, TestItem.KeccakB.ValueHash256)]];

        using PooledSegmentedBuffer buffer = new(1024);
        ReadOnlyMemory<byte>?[] rlps = new ReadOnlyMemory<byte>?[keys.Length];
        store.GetRlps(keys, buffer, rlps);

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < blocks.Length; i++) Assert.That(rlps[i]?.ToArray(), Is.EqualTo(new BlockDecoder().Encode(blocks[i])));
            if (!allHistorical) Assert.That(rlps[^1], Is.Null);
        }
    }

    // Lists 0 and 3 are in the database, 1 and 2 are historical, and each one takes 100 bytes.
    [TestCase(long.MaxValue, false, 4)]
    [TestCase(long.MaxValue, true, 4)]
    [TestCase(50, false, 1)]
    [TestCase(150, false, 2)]
    [TestCase(150, true, 2)]
    [TestCase(250, false, 3)]
    public void AppendRlps_keeps_the_order_and_the_byte_limit(long byteLimit, bool movesDuringRead, int expectedAppended)
    {
        MovingBlobStore moving = new(_historical);
        BlockAccessListStore store = new(Tiered(new TestMemDb(), movesDuringRead ? moving : _historical));
        ulong[] numbers = [Pivot + 1, Pivot, 3, Pivot + 2];
        ValueHash256[] hashes = numbers.Select(static number => Keccak.Compute(number.ToBigEndianByteArray()).ValueHash256).ToArray();
        byte[][] lists = numbers.Select(static number => Enumerable.Repeat((byte)number, 100).ToArray()).ToArray();
        for (int i = 0; i < numbers.Length; i++) store.Insert(numbers[i], new Hash256(hashes[i]), lists[i]);

        using ArrayPoolList<byte> appendedBytes = new(0);
        Range?[] ranges = new Range?[numbers.Length];
        int appended = store.AppendRlps(numbers, hashes, appendedBytes, ranges, byteLimit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(appended, Is.EqualTo(expectedAppended));
            Assert.That(appendedBytes.AsSpan().ToArray(), Is.EqualTo(lists.Take(appended).SelectMany(static list => list)));
            for (int i = 0; i < appended; i++) Assert.That(appendedBytes.AsSpan()[ranges[i]!.Value].ToArray(), Is.EqualTo(lists[i]));
        }
    }

    [Test]
    public void Receipt_batch_is_durable_in_the_historical_store_only_with_its_transaction_index()
    {
        TestMemColumnsDb<ReceiptsColumns> database = new();
        PersistentReceiptStorage storage = CreateReceiptStorage(database, _historical, compact: true);
        Block block = BlockAt(3);
        Task flush;
        using (IReceiptsInsertBatch batch = storage.StartInsertBatch())
        {
            batch.Insert(block, ReceiptsOf(block));
            flush = Task.Run(storage.Flush);
            Assert.That(flush.Wait(TimeSpan.FromMilliseconds(100)), Is.False);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(flush.Wait(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(_historical.Contains(block.Number, block.Hash!), Is.True);
            Assert.That(database.GetColumnDb(ReceiptsColumns.Transactions).KeyExists(block.Transactions[0].Hash!), Is.True);
        }
    }

    [Test]
    public void Receipt_migration_reads_and_writes_the_database_only()
    {
        TestMemColumnsDb<ReceiptsColumns> database = new();
        IReceiptMigrationStore storage = CreateReceiptStorage(database, _historical, compact: true);
        Block historicalBlock = BlockAt(2);
        storage.Insert(historicalBlock, ReceiptsOf(historicalBlock));
        Block block = BlockAt(3);
        storage.InsertForMigration(block, ReceiptsOf(block));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_historical.Contains(historicalBlock.Number, historicalBlock.Hash!), Is.True);
            Assert.That(storage.GetForMigration(historicalBlock.Number, historicalBlock.Hash!), Is.Empty);
            Assert.That(_historical.Contains(block.Number, block.Hash!), Is.False);
            Assert.That(database.GetColumnDb(ReceiptsColumns.Blocks).KeyExists(KeyOf(block)), Is.True);
            Assert.That(storage.GetForMigration(block.Number, block.Hash!), Has.Length.EqualTo(ReceiptsOf(block).Length));
        }
    }

    private void AssertStored(StoreUnderTest store, Block block, bool historical, bool database)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_historical.Contains(block.Number, block.Hash!), Is.EqualTo(historical), $"{block.Number} is historical");
            Assert.That(store.Database.KeyExists(KeyOf(block)), Is.EqualTo(database), $"{block.Number} is in the database");
            Assert.That(store.Has(block), Is.True);
            foreach ((string name, Func<Block, byte[]?> read) in store.Reads) Assert.That(read(block), Is.EqualTo(PayloadOf(block)), $"{name} of {block.Number}");
        }
    }

    private static byte[] KeyOf(Block block) => Bytes.Concat(block.Number.ToBigEndianByteArray(), block.Hash!.Bytes);

    private static Block BlockAt(ulong number, ulong nonce = 0) => Build.A.Block
        .WithNumber(number)
        .WithTransactions(Build.A.Transaction.WithNonce(nonce).SignedAndResolved().TestObject)
        .WithReceiptsRoot(Keccak.Compute((number * 2 + nonce).ToBigEndianByteArray()))
        .TestObject;

    // What every read is reduced to, so that the assertions do not depend on the store.
    private static byte[] PayloadOf(Block block) => block.Hash!.Bytes.ToArray();

    private static TxReceipt[] ReceiptsOf(Block block) =>
        [Build.A.Receipt.WithLogs(Build.A.LogEntry.WithData(PayloadOf(block)).TestObject).WithCalculatedBloom().TestObject];

    private StoreUnderTest CreateStore(StoreKind kind, IHistoricalBlobStore historical, IDeferredBlockDataWriter? writer = null)
    {
        switch (kind)
        {
            case StoreKind.Blocks:
                {
                    TestMemDb database = new();
                    BlockStore store = new(database, Tiered(database, historical), deferredWriter: writer);
                    return new StoreUnderTest(database, block => store.Insert(block), store.InsertDeferred,
                        block => store.HasBlock(block.Number, block.Hash!),
                        block => store.Delete(block.Number, block.Hash!), store.DeleteRange,
                        [
                            ("block", block => HashOf(store.Get(block.Number, block.Hash!))),
                            ("rlp", block => HashOfRlp(store.GetRlp(block.Number, block.Hash!))),
                            ("owned rlp", block => { using MemoryManager<byte>? rlp = store.GetOwnedRlp(block.Number, block.Hash!); return HashOfRlp(rlp?.Memory.ToArray()); }),
                            ("recovery block", block =>
                            {
                                ReceiptRecoveryBlock recovery = store.GetReceiptRecoveryBlock(block.Number, block.Hash!)!.Value;
                                byte[] hash = recovery.Header.CalculateHash().Bytes.ToArray();
                                recovery.Dispose();
                                return hash;
                            }),
                            ("rlps", block =>
                            {
                                using PooledSegmentedBuffer buffer = new(1024);
                                ReadOnlyMemory<byte>?[] rlps = new ReadOnlyMemory<byte>?[1];
                                store.GetRlps([(block.Number, block.Hash!.ValueHash256)], buffer, rlps);
                                return HashOfRlp(rlps[0]?.ToArray());
                            }),
                        ]);
                }
            case StoreKind.BlockAccessLists:
                {
                    TestMemDb database = new();
                    BlockAccessListStore store = new(Tiered(database, historical), deferredWriter: writer);
                    return new StoreUnderTest(database, block => store.Insert(block.Number, block.Hash!, PayloadOf(block)),
                        block =>
                        {
                            block.EncodedBlockAccessList = PayloadOf(block);
                            store.InsertFromBlockDeferred(block);
                        },
                        block => store.Exists(block.Number, block.Hash!),
                        block => store.Delete(block.Number, block.Hash!), store.DeleteRange,
                        [
                            ("rlp", block => { using MemoryManager<byte>? rlp = store.GetRlp(block.Number, block.Hash!); return rlp?.Memory.ToArray(); }),
                            ("appended rlp", block =>
                            {
                                using ArrayPoolList<byte> appended = new(0);
                                store.AppendRlps([block.Number], [block.Hash!.ValueHash256], appended, new Range?[1]);
                                return appended.AsSpan().ToArray();
                            }),
                        ]);
                }
            default:
                {
                    TestMemColumnsDb<ReceiptsColumns> database = new();
                    PersistentReceiptStorage storage = CreateReceiptStorage(database, historical, kind == StoreKind.CompactReceipts);
                    return new StoreUnderTest((TestMemDb)database.GetColumnDb(ReceiptsColumns.Blocks),
                        block => { storage.Insert(block, ReceiptsOf(block)); storage.ClearCache(); }, static _ => throw new NotSupportedException(),
                        block => storage.HasBlock(block.Number, block.Hash!),
                        block => storage.RemoveReceipts(block.Number, block.Hash!), storage.RemoveReceiptsRange,
                        [
                            ("receipts", block => { byte[]? data = storage.Get(block).FirstOrDefault()?.Logs![0].Data; storage.ClearCache(); return data; }),
                            ("iterator", block =>
                            {
                                Assert.That(storage.TryGetReceiptsIterator(block.Number, block.Hash!, out ReceiptsIterator iterator), Is.True);
                                using (iterator)
                                {
                                    if (!iterator.TryGetNext(out TxReceiptStructRef receipt)) return null;
                                    LogEntriesIterator logs = iterator.IterateLogs(receipt);
                                    if (!logs.TryGetNext(out LogEntryStructRef log)) return null;
                                    byte[] data = new byte[log.DataLength];
                                    log.CopyDataTo(data);
                                    return data;
                                }
                            }),
                        ]);
                }
        }
    }

    private TieredBlockDataStore Tiered(IDb database, IHistoricalBlobStore historical) => TestTieredBlockDataStore.Over(database, historical, _syncPivotStore);

    private PersistentReceiptStorage CreateReceiptStorage(TestMemColumnsDb<ReceiptsColumns> database, IHistoricalBlobStore historical, bool compact)
    {
        TestSpecProvider specProvider = new(Byzantium.Instance);
        IBlockStore blockStore = Substitute.For<IBlockStore>();
        blockStore.GetReceiptRecoveryBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(static call => new ReceiptRecoveryBlock(BlockAt(call.Arg<ulong>())));
        return new PersistentReceiptStorage(database, Tiered(database.GetColumnDb(ReceiptsColumns.Blocks), historical), specProvider, new ReceiptsRecovery(new EthereumEcdsa(specProvider.ChainId), specProvider),
            Substitute.For<IBlockTree>(), blockStore, new ReceiptConfig(), new ReceiptArrayStorageDecoder(compact))
        { MigratedBlockNumber = 0 };
    }

    private static byte[]? HashOf(Block? block) => block?.Header.CalculateHash().Bytes.ToArray();

    private static byte[]? HashOfRlp(byte[]? rlp) => rlp is null ? null : HashOf(new BlockDecoder().Decode(rlp));

    private sealed record StoreUnderTest(
        TestMemDb Database,
        Action<Block> Insert,
        Action<Block> InsertDeferred,
        Func<Block, bool> Has,
        Action<Block> Delete,
        Action<ulong, ulong> DeleteRange,
        IReadOnlyList<(string Name, Func<Block, byte[]?> Read)> Reads);

    /// <summary>Misses the first lookup of each block, as if the block moved here after it.</summary>
    private sealed class MovingBlobStore(IHistoricalBlobStore inner) : IHistoricalBlobStore
    {
        private readonly HashSet<ulong> _lookedUp = [];

        public void Restart() => _lookedUp.Clear();

        public IHistoricalBlobWriter BeginWrite(ulong blockNumber) => inner.BeginWrite(blockNumber);
        public bool TryBeginWrite(ulong blockNumber, in ValueHash256 blockHash, [NotNullWhen(true)] out IHistoricalBlobWriter? writer) => inner.TryBeginWrite(blockNumber, blockHash, out writer);
        public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags) => inner.TryWrite(blockNumber, blockHash, value, writeFlags);
        public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash) => _lookedUp.Add(blockNumber) ? null : inner.Get(blockNumber, blockHash);
        public bool Contains(ulong blockNumber, in ValueHash256 blockHash) => !_lookedUp.Add(blockNumber) && inner.Contains(blockNumber, blockHash);
        public void Delete(ulong blockNumber, in ValueHash256 blockHash) => inner.Delete(blockNumber, blockHash);
        public void DeleteRange(ulong fromInclusive, ulong toExclusive) => inner.DeleteRange(fromInclusive, toExclusive);
        public void Flush() => inner.Flush();
    }
}
