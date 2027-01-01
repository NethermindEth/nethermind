// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.FlatFiles;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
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
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.FlatFiles;

/// <summary>How the block, receipt and block access list stores divide their data between their database and the flat file store.</summary>
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class FlatFileRoutingTests
{
    private const ulong Pivot = 10;

    public enum StoreKind { Blocks, Receipts, CompactReceipts, BlockAccessLists }

    private readonly TempPath _directory = TempPath.GetTempDirectory();
    private readonly ISyncPivotStore _syncPivotStore = Substitute.For<ISyncPivotStore>();
    private FlatFileStore _flatFiles = null!;

    [SetUp]
    public void SetUp()
    {
        _syncPivotStore.SyncPivot.Returns((Pivot, TestItem.KeccakA));
        _flatFiles = new FlatFileStore(_directory.Path, FlatFileCodec.None, FlatFileStore.MaxOpenFiles, FileAccess.ReadWrite);
    }

    [TearDown]
    public void TearDown()
    {
        _flatFiles.Dispose();
        _directory.Dispose();
    }

    [Test]
    public void Stores_every_block_in_flat_files_whatever_the_pivot_or_the_other_blocks_at_its_number([Values] StoreKind kind)
    {
        StoreUnderTest store = CreateStore(kind, _flatFiles);
        Block atPivot = BlockAt(Pivot);
        Block above = BlockAt(Pivot + 1);
        Block sibling = BlockAt(Pivot + 1, nonce: 1);
        foreach (Block block in new[] { atPivot, above, sibling }) store.Insert(block);

        using (Assert.EnterMultipleScope())
        {
            foreach (Block block in new[] { atPivot, above, sibling }) AssertStored(store, block, flatFiles: true, database: false);
        }

        store.Delete(sibling);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Has(sibling), Is.False);
            AssertStored(store, above, flatFiles: true, database: false);
        }
    }

    [Test]
    public void Deletes_from_both_places([Values] StoreKind kind, [Values] bool byRange)
    {
        StoreUnderTest store = CreateStore(kind, _flatFiles);
        Block deleted = BlockAt(4);
        Block kept = BlockAt(5);
        store.Insert(deleted);
        store.Insert(kept);
        // As a crash between the flush and the delete of a move leaves it.
        using (IMemoryOwner<byte> payload = _flatFiles.Get(deleted.Number, deleted.Hash!)!) store.Database.Set(KeyOf(deleted), payload.Memory.ToArray());

        if (byRange) store.DeleteRange(deleted.Number, deleted.Number + 1);
        else store.Delete(deleted);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Has(deleted), Is.False);
            Assert.That(store.Database.KeyExists(KeyOf(deleted)), Is.False);
            AssertStored(store, kept, flatFiles: true, database: false);
        }
    }

    [Test]
    public void Reads_an_entry_that_moves_between_the_two_lookups([Values] StoreKind kind)
    {
        MovingBlobStore moving = new(_flatFiles);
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
    public async Task Stores_deferred_blocks_in_flat_files([Values(StoreKind.Blocks, StoreKind.BlockAccessLists)] StoreKind kind)
    {
        Block block = BlockAt(Pivot + 1);
        await using DeferredBlockDataWriter writer = DeferredWriteTestHelpers.ManualWriter();
        StoreUnderTest store = CreateStore(kind, _flatFiles, writer);
        store.InsertDeferred(block);
        writer.Pump();

        AssertStored(store, block, flatFiles: true, database: false);
    }

    [Test]
    public async Task Persistence_barrier_makes_the_flat_files_durable([Values] StoreKind kind, [Values] bool deferred)
    {
        Block block = BlockAt(Pivot + 1);
        StatePersistenceBarrier barrier = new();
        await using DeferredBlockDataWriter writer = DeferredWriteTestHelpers.ManualWriter();
        StoreUnderTest store = CreateStore(kind, _flatFiles, deferred ? writer : null, barrier);
        if (deferred) store.InsertDeferred(block);
        else store.Insert(block);
        writer.Pump();

        barrier.FlushDeferred();

        // Without the log of the slots, which would bring back what was not flushed.
        Assert.That(Directory.GetFiles(_directory.Path, "*.log"), Is.Empty);
        using FlatFileStore recovered = new(_directory.Path, FlatFileCodec.None, FlatFileStore.MaxOpenFiles, FileAccess.ReadWrite);
        Assert.That(recovered.Contains(block.Number, block.Hash!), Is.True);
    }

    [Test]
    public async Task Database_without_flat_files_is_flushed_with_state_only_when_its_writes_are_deferred(
        [Values(StoreKind.Receipts, StoreKind.BlockAccessLists)] StoreKind kind, [Values] bool deferred)
    {
        IStatePersistenceBarrier barrier = Substitute.For<IStatePersistenceBarrier>();
        await using DeferredBlockDataWriter writer = deferred ? DeferredWriteTestHelpers.ManualWriter() : DeferredWriteTestHelpers.DisabledWriter();

        CreateStore(kind, NullFlatFileStore.Instance, writer, barrier);

        barrier.Received(deferred ? 1 : 0).RegisterFlush(Arg.Any<Action>());
    }

    [Test]
    public void Stores_the_same_bytes_from_an_encoded_body_as_the_database([Values(0, 3)] int transactionCount)
    {
        Block block = Build.A.Block.WithNumber(3).WithTransactions(transactionCount, MainnetSpecProvider.Instance).TestObject;
        byte[] encodedBody = new BlockBodyDecoder().Encode(block.Body);
        TestMemDb blocksDb = new();
        new BlockStore(blocksDb, Tiered(blocksDb, _flatFiles)).Insert(block.Header, encodedBody);

        using IMemoryOwner<byte> stored = _flatFiles.Get(block.Number, block.Hash!)!;
        Assert.That(stored.Memory.ToArray(), Is.EqualTo(new BlockDecoder().Encode(block)));
    }

    [Test]
    public void GetRlps_mixes_flat_file_and_database_blocks([Values] bool allInFlatFiles)
    {
        TestMemDb blocksDb = new();
        BlockStore store = new(blocksDb, Tiered(blocksDb, _flatFiles));
        Block[] blocks = [BlockAt(Pivot), BlockAt(allInFlatFiles ? Pivot - 1 : Pivot + 1), BlockAt(3)];
        foreach (Block block in blocks) store.Insert(block);
        (ulong, ValueHash256)[] keys = [.. blocks.Select(static block => (block.Number, block.Hash!.ValueHash256)), .. allInFlatFiles ? Array.Empty<(ulong, ValueHash256)>() : [(4ul, TestItem.KeccakB.ValueHash256)]];

        using PooledSegmentedBuffer buffer = new(1024);
        ReadOnlyMemory<byte>?[] rlps = new ReadOnlyMemory<byte>?[keys.Length];
        store.GetRlps(keys, buffer, rlps);

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < blocks.Length; i++) Assert.That(rlps[i]?.ToArray(), Is.EqualTo(new BlockDecoder().Encode(blocks[i])));
            if (!allInFlatFiles) Assert.That(rlps[^1], Is.Null);
        }
    }

    // Lists 0 and 3 are in the database, 1 and 2 are in flat files, and each one takes 100 bytes.
    [TestCase(long.MaxValue, false, 4)]
    [TestCase(long.MaxValue, true, 4)]
    [TestCase(50, false, 1)]
    [TestCase(150, false, 2)]
    [TestCase(150, true, 2)]
    [TestCase(250, false, 3)]
    public void AppendRlps_keeps_the_order_and_the_byte_limit(long byteLimit, bool movesDuringRead, int expectedAppended)
    {
        MovingBlobStore moving = new(_flatFiles);
        BlockAccessListStore store = new(Tiered(new TestMemDb(), movesDuringRead ? moving : _flatFiles));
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
    public void Receipt_batch_is_durable_in_the_flat_file_store_only_with_its_transaction_index()
    {
        TestMemColumnsDb<ReceiptsColumns> database = new();
        MovingBlobStore files = new(_flatFiles);
        PersistentReceiptStorage storage = CreateReceiptStorage(database, files, compact: true);
        Block block = BlockAt(3);
        Task flush = Task.CompletedTask;
        bool flushedDuringCommit = false;
        bool indexedBeforeWrite = false;
        files.OnWrite = () =>
        {
            indexedBeforeWrite = database.GetColumnDb(ReceiptsColumns.Transactions).KeyExists(block.Transactions[0].Hash!);
            flush = Task.Run(storage.Flush);
            flushedDuringCommit = flush.Wait(TimeSpan.FromMilliseconds(100));
        };
        using (IReceiptsInsertBatch batch = storage.StartInsertBatch())
        {
            batch.Insert(block, ReceiptsOf(block));
            Assert.That(_flatFiles.Contains(block.Number, block.Hash!), Is.False);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(indexedBeforeWrite, Is.True);
            Assert.That(flushedDuringCommit, Is.False);
            Assert.That(flush.Wait(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(_flatFiles.Contains(block.Number, block.Hash!), Is.True);
            Assert.That(database.GetColumnDb(ReceiptsColumns.Transactions).KeyExists(block.Transactions[0].Hash!), Is.True);
        }
    }

    [Test]
    public void Receipt_migration_reads_and_writes_the_database_only()
    {
        TestMemColumnsDb<ReceiptsColumns> database = new();
        IReceiptMigrationStore storage = CreateReceiptStorage(database, _flatFiles, compact: true);
        Block flatFileBlock = BlockAt(2);
        storage.Insert(flatFileBlock, ReceiptsOf(flatFileBlock));
        Block block = BlockAt(3);
        storage.InsertForMigration(block, ReceiptsOf(block));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_flatFiles.Contains(flatFileBlock.Number, flatFileBlock.Hash!), Is.True);
            Assert.That(storage.GetForMigration(flatFileBlock.Number, flatFileBlock.Hash!), Is.Empty);
            Assert.That(_flatFiles.Contains(block.Number, block.Hash!), Is.False);
            Assert.That(database.GetColumnDb(ReceiptsColumns.Blocks).KeyExists(KeyOf(block)), Is.True);
            Assert.That(storage.GetForMigration(block.Number, block.Hash!), Has.Length.EqualTo(ReceiptsOf(block).Length));
        }

        storage.Insert(block, ReceiptsOf(block));
        Assert.That(storage.GetForMigration(block.Number, block.Hash!), Is.Empty, "the database has what may be an older version");
    }

    private void AssertStored(StoreUnderTest store, Block block, bool flatFiles, bool database)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_flatFiles.Contains(block.Number, block.Hash!), Is.EqualTo(flatFiles), $"{block.Number} is in a flat file");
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

    private StoreUnderTest CreateStore(StoreKind kind, IFlatFileStore flatFiles, IDeferredBlockDataWriter? writer = null, IStatePersistenceBarrier? barrier = null)
    {
        switch (kind)
        {
            case StoreKind.Blocks:
                {
                    TestMemDb database = new();
                    BlockStore store = new(database, Tiered(database, flatFiles), deferredWriter: writer, persistenceBarrier: barrier);
                    return new StoreUnderTest(database, block => store.Insert(block), store.InsertDeferred,
                        block => store.HasBlock(block.Number, block.Hash!),
                        block => store.Delete(block.Number, block.Hash!), store.DeleteRange,
                        [
                            ("block", block => HashOf(store.Get(block.Number, block.Hash!))),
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
                    BlockAccessListStore store = new(Tiered(database, flatFiles), deferredWriter: writer, persistenceBarrier: barrier);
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
                    PersistentReceiptStorage storage = CreateReceiptStorage(database, flatFiles, kind == StoreKind.CompactReceipts, writer, barrier);
                    return new StoreUnderTest((TestMemDb)database.GetColumnDb(ReceiptsColumns.Blocks),
                        block => { storage.Insert(block, ReceiptsOf(block)); storage.ClearCache(); }, block => storage.InsertDeferred(block, ReceiptsOf(block), Byzantium.Instance),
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

    private TieredBlockDataStore Tiered(IDb database, IFlatFileStore flatFiles) => TestTieredBlockDataStore.Over(database, flatFiles, _syncPivotStore);

    private PersistentReceiptStorage CreateReceiptStorage(TestMemColumnsDb<ReceiptsColumns> database, IFlatFileStore flatFiles, bool compact, IDeferredBlockDataWriter? writer = null, IStatePersistenceBarrier? barrier = null)
    {
        TestSpecProvider specProvider = new(Byzantium.Instance);
        IBlockStore blockStore = Substitute.For<IBlockStore>();
        blockStore.GetReceiptRecoveryBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(static call => new ReceiptRecoveryBlock(BlockAt(call.Arg<ulong>())));
        return new PersistentReceiptStorage(database, Tiered(database.GetColumnDb(ReceiptsColumns.Blocks), flatFiles), specProvider, new ReceiptsRecovery(new EthereumEcdsa(specProvider.ChainId), specProvider),
            Substitute.For<IBlockTree>(), blockStore, new ReceiptConfig(), new ReceiptArrayStorageDecoder(compact), deferredWriter: writer, persistenceBarrier: barrier)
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
    private sealed class MovingBlobStore(IFlatFileStore inner) : IFlatFileStore
    {
        private readonly HashSet<ulong> _lookedUp = [];

        public Action? OnWrite { get; set; }
        public void Restart() => _lookedUp.Clear();

        public bool TakesWrites => inner.TakesWrites;
        public IFlatFileWriter BeginWrite(ulong blockNumber) => inner.BeginWrite(blockNumber);
        public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
        {
            OnWrite?.Invoke();
            return inner.TryWrite(blockNumber, blockHash, value, writeFlags);
        }

        public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash) => _lookedUp.Add(blockNumber) ? null : inner.Get(blockNumber, blockHash);
        public bool Contains(ulong blockNumber, in ValueHash256 blockHash) => !_lookedUp.Add(blockNumber) && inner.Contains(blockNumber, blockHash);
        public void Delete(ulong blockNumber, in ValueHash256 blockHash) => inner.Delete(blockNumber, blockHash);
        public void DeleteRange(ulong fromInclusive, ulong toExclusive, Action syncDatabase) => inner.DeleteRange(fromInclusive, toExclusive, syncDatabase);
        public void DropForks(ulong upToInclusive, Func<ulong, ValueHash256?> getCanonicalHash) => inner.DropForks(upToInclusive, getCanonicalHash);
        public void Flush() => inner.Flush();
    }
}
