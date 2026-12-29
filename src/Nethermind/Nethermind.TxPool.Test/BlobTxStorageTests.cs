// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using CkzgLib;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.TxPool.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class BlobTxStorageTests
{
    [Test]
    public void TryGetBlobTransactionsFromBlock_should_decode_legacy_entries([Range(1, 3)] int txCount)
    {
        const ulong blockNumber = 42;
        MemColumnsDb<BlobTxsColumns> columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb);
        MempoolTransaction[] transactions = CreateBlobTransactions(txCount);

        byte[] legacyEntry = MempoolTxDecoder.Instance.Encode(transactions);
        columnsDb.GetColumnDb(BlobTxsColumns.ProcessedTxs)
            .Set(blockNumber.ToBigEndianSpanWithoutLeadingZeros(out _), legacyEntry);

        Assert.That(blobTxStorage.TryGetBlobTransactionsFromBlock(blockNumber, out MempoolTransaction[]? decoded), Is.True);
        AssertNetworkWrappersEqual(transactions, decoded!);
    }

    // Between #11094 and #13592 the column held one whole-block array written with RlpBehaviors.Storage.
    [Test]
    public void TryGetBlobTransactionsFromBlock_should_decode_v1_storage_block_arrays([Range(1, 3)] int txCount)
    {
        const ulong blockNumber = 42;
        MemColumnsDb<BlobTxsColumns> columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb);
        MempoolTransaction[] transactions = CreateV1BlobTransactions(txCount);

        byte[] storageEntry = MempoolTxDecoder.Instance.Encode(transactions, RlpBehaviors.Storage);
        columnsDb.GetColumnDb(BlobTxsColumns.ProcessedTxs)
            .Set(blockNumber.ToBigEndianSpanWithoutLeadingZeros(out _), storageEntry);

        Assert.That(blobTxStorage.TryGetBlobTransactionsFromBlock(blockNumber, out MempoolTransaction[]? decoded), Is.True);
        AssertNetworkWrappersEqual(transactions, decoded!);
    }

    [Test]
    public void TryGetBlobTransactionsFromBlock_should_roundtrip_current_v1_entries([Range(1, 2)] int txCount)
    {
        const ulong blockNumber = 42;
        BlobTxStorage blobTxStorage = new();
        MempoolTransaction[] transactions = CreateV1BlobTransactions(txCount);

        using (ArrayPoolListRef<MempoolTransaction> pooledTransactions = new(transactions.AsSpan()))
        {
            blobTxStorage.AddBlobTransactionsFromBlock(blockNumber, pooledTransactions);
        }

        Assert.That(blobTxStorage.TryGetBlobTransactionsFromBlock(blockNumber, out MempoolTransaction[]? decoded), Is.True);
        AssertNetworkWrappersEqual(transactions, decoded!);
    }

    [Test]
    public void Missing_processed_payload_is_a_cache_miss([Values(0, 1)] int missingIndex)
    {
        using MemColumnsDb<BlobTxsColumns> db = new();
        BlobTxStorage storage = new(db);
        using ArrayPoolListRef<MempoolTransaction> transactions = new(2);
        transactions.Add(CreateBlobTransaction(TestItem.PrivateKeyA, 0));
        transactions.Add(CreateBlobTransaction(TestItem.PrivateKeyA, 1));
        storage.AddBlobTransactionsFromBlock(358, transactions);
        IDb processed = db.GetColumnDb(BlobTxsColumns.ProcessedTxs);
        byte[][] payloadKeys = processed.GetAllKeys().Where(static key => key.Length == 12).OrderBy(static key => key[^1]).ToArray();
        processed.Remove(payloadKeys[missingIndex]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.TryGetBlobTransactionsFromBlock(358, out MempoolTransaction[]? restored), Is.False);
            Assert.That(restored, Is.Null);
        }
    }

    [Test]
    public void Invalid_processed_index_is_a_cache_miss_and_can_be_replaced_or_deleted(
        [Values("", "00", "000000", "000000000001", "0000000000", "00ffffffff", "007fffffff", "000001b209")] string encodedIndex,
        [Values] bool replace, [Values] bool orphanedPayload)
    {
        using MemColumnsDb<BlobTxsColumns> db = new();
        BlobTxStorage storage = new(db);
        IDb processed = db.GetColumnDb(BlobTxsColumns.ProcessedTxs);
        byte[] orphanKey = new byte[sizeof(ulong) + sizeof(int)];
        BinaryPrimitives.WriteUInt64BigEndian(orphanKey, 358);
        BinaryPrimitives.WriteInt32BigEndian(orphanKey.AsSpan(sizeof(ulong)), 3);
        if (orphanedPayload) processed.PutSpan(orphanKey, [1]);
        processed.PutSpan(358UL.ToBigEndianSpanWithoutLeadingZeros(out _), Convert.FromHexString(encodedIndex));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.TryGetBlobTransactionsFromBlock(358, out MempoolTransaction[]? restored), Is.False);
            Assert.That(restored, Is.Null);
        }
        if (replace)
        {
            using ArrayPoolListRef<MempoolTransaction> transactions = new(1, CreateBlobTransaction());
            storage.AddBlobTransactionsFromBlock(358, transactions);
            Assert.That(storage.TryGetBlobTransactionsFromBlock(358, out MempoolTransaction[]? restored), Is.True);
            AssertProcessedTransactions(transactions, restored!);
        }

        storage.DeleteBlobTransactionsFromBlock(358);
        // Payloads orphaned by a damaged index are reclaimed by finalization cleanup.
        Assert.That(processed.GetAllKeys(), Is.EquivalentTo(orphanedPayload ? new[] { orphanKey } : Array.Empty<byte[]>()));
    }

    [Test]
    public void Processed_transactions_survive_pool_deletion_and_storage_restart(
        [Values(1, 4, 16)] int count, [Values] bool stored)
    {
        using MemColumnsDb<BlobTxsColumns> db = new();
        BlobTxStorage storage = new(db);
        using ArrayPoolListRef<MempoolTransaction> transactions = new(count);
        for (int i = 0; i < count; i++)
        {
            MempoolTransaction tx = CreateBlobTransaction(TestItem.PrivateKeyA, i, blobCount: i % 4 == 1 ? 3 : 1);
            transactions.Add(tx);
            if (stored) storage.Add(tx);
        }

        storage.AddBlobTransactionsFromBlock(358, transactions);
        foreach (MempoolTransaction tx in transactions) storage.Delete(tx.Hash, tx.Timestamp);
        storage = new BlobTxStorage(db);

        Assert.That(storage.TryGetBlobTransactionsFromBlock(358, out MempoolTransaction[]? restored), Is.True);
        AssertProcessedTransactions(transactions, restored!);
        storage.DeleteBlobTransactionsFromBlock(358);
        Assert.That(db.GetColumnDb(BlobTxsColumns.ProcessedTxs).GetAllKeys(), Is.Empty);
    }

    [Test]
    public void Processed_transactions_preserve_pending_sidecar_changes()
    {
        using MemColumnsDb<BlobTxsColumns> db = new();
        BlobTxStorage storage = new(db);
        MempoolTransaction tx = CreateBlobTransaction();
        storage.Add(tx);
        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
        wrapper.Proofs[0] ^= 1;
        using ArrayPoolListRef<MempoolTransaction> transactions = new(1, tx);

        storage.AddBlobTransactionsFromBlock(358, transactions);

        Assert.That(storage.TryGetBlobTransactionsFromBlock(358, out MempoolTransaction[]? restored), Is.True);
        AssertProcessedTransactions(transactions, restored!);
    }

    [Test]
    public void Processed_transactions_read_replace_and_delete_legacy_records([Values] bool replace)
    {
        using MemColumnsDb<BlobTxsColumns> db = new();
        BlobTxStorage storage = new(db);
        using ArrayPoolListRef<MempoolTransaction> transactions = new(1, CreateBlobTransaction());
        using ArrayPoolSpan<byte> legacy = MempoolTxDecoder.Instance.EncodeToArrayPoolSpan(transactions.AsSpan(), RlpBehaviors.Storage);
        db.GetColumnDb(BlobTxsColumns.ProcessedTxs).PutSpan(358UL.ToBigEndianSpanWithoutLeadingZeros(out _), legacy);

        if (replace) storage.AddBlobTransactionsFromBlock(358, transactions);

        Assert.That(storage.TryGetBlobTransactionsFromBlock(358, out MempoolTransaction[]? restored), Is.True);
        AssertProcessedTransactions(transactions, restored!);
        storage.DeleteBlobTransactionsFromBlock(358);
        Assert.That(db.GetColumnDb(BlobTxsColumns.ProcessedTxs).GetAllKeys(), Is.Empty);
    }

    [Test]
    public void Replacing_processed_block_removes_obsolete_payloads_and_preserves_other_blocks()
    {
        using MemColumnsDb<BlobTxsColumns> db = new();
        BlobTxStorage storage = new(db);
        using ArrayPoolListRef<MempoolTransaction> original = new(2, CreateBlobTransaction(), CreateBlobTransaction(TestItem.PrivateKeyB));
        using ArrayPoolListRef<MempoolTransaction> replacement = new(1, CreateBlobTransaction(TestItem.PrivateKeyC));
        storage.AddBlobTransactionsFromBlock(358, original);
        storage.AddBlobTransactionsFromBlock(359, original);

        storage.AddBlobTransactionsFromBlock(358, replacement);

        Assert.That(storage.TryGetBlobTransactionsFromBlock(358, out MempoolTransaction[]? restored), Is.True);
        AssertProcessedTransactions(replacement, restored!);
        Assert.That(db.GetColumnDb(BlobTxsColumns.ProcessedTxs).GetAllKeys().Count(), Is.EqualTo(5));
        storage.DeleteBlobTransactionsFromBlock(358);
        Assert.That(storage.TryGetBlobTransactionsFromBlock(359, out restored), Is.True);
        AssertProcessedTransactions(original, restored!);
        storage.DeleteBlobTransactionsFromBlock(359);
        Assert.That(db.GetColumnDb(BlobTxsColumns.ProcessedTxs).GetAllKeys(), Is.Empty);
    }

    [TestCase(0, true)]
    [TestCase(1, true)]
    [TestCase(2, true)]
    [TestCase(3, false)]
    public void TryGetProcessedTransaction_should_read_the_row_at_the_stored_position(int position, bool expectedHit)
    {
        BlobTxStorage storage = new();
        MempoolTransaction[] transactions = CreateV1BlobTransactions(3);
        SaveProcessed(storage, 358, transactions);

        bool hit = ((IProcessedBlobTxStorage)storage).TryGetProcessedTransaction(358, position, out MempoolTransaction? transaction);

        Assert.That(hit, Is.EqualTo(expectedHit));
        if (expectedHit) AssertNetworkWrappersEqual([transactions[position]], [transaction!]);
        else Assert.That(transaction, Is.Null);
    }

    [Test]
    public void TryGetProcessedTransaction_should_miss_for_a_block_without_rows([Values(357UL, 359UL)] ulong blockNumber)
    {
        BlobTxStorage storage = new();
        SaveProcessed(storage, 358, CreateV1BlobTransactions(1));

        bool hit = ((IProcessedBlobTxStorage)storage).TryGetProcessedTransaction(blockNumber, 0, out MempoolTransaction? transaction);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hit, Is.False);
            Assert.That(transaction, Is.Null);
        }
    }

    [Test]
    public void TryGetProcessedTransaction_should_miss_for_a_legacy_entry()
    {
        MemColumnsDb<BlobTxsColumns> db = new();
        BlobTxStorage storage = new(db);
        MempoolTransaction[] transactions = CreateBlobTransactions(2);
        db.GetColumnDb(BlobTxsColumns.ProcessedTxs).Set(
            358UL.ToBigEndianSpanWithoutLeadingZeros(out _),
            MempoolTxDecoder.Instance.Encode(transactions));

        Assert.That(((IProcessedBlobTxStorage)storage).TryGetProcessedTransaction(358, 0, out _), Is.False);
    }

    [Test]
    public void TryGetProcessedTransaction_should_miss_for_a_corrupt_row()
    {
        MemColumnsDb<BlobTxsColumns> db = new();
        BlobTxStorage storage = new(db);
        SaveProcessed(storage, 358, CreateV1BlobTransactions(1));
        byte[] key = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(key, 358);
        db.GetColumnDb(BlobTxsColumns.ProcessedTxs).Set(key, [0xff, 0xff, 0xff]);

        Assert.That(((IProcessedBlobTxStorage)storage).TryGetProcessedTransaction(358, 0, out _), Is.False);
    }

    [Test]
    public void TryGetProcessedTransactions_should_return_hits_and_misses_in_key_order()
    {
        BlobTxStorage storage = new();
        MempoolTransaction[] first = CreateV1BlobTransactions(2);
        MempoolTransaction[] second = CreateV1BlobTransactions(1);
        SaveProcessed(storage, 358, first);
        SaveProcessed(storage, 359, second);
        ProcessedBlobTxKey[] keys =
        [
            new(359, 0), new(358, 5), new(358, 1), new(360, 0), new(358, 0)
        ];
        MempoolTransaction?[] results = new MempoolTransaction[keys.Length];
        results[1] = first[0];

        int found = ((IProcessedBlobTxStorage)storage).TryGetProcessedTransactions(keys, results);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.EqualTo(3));
            Assert.That(results.Select(static tx => tx is not null), Is.EqualTo(new[] { true, false, true, false, true }));
        }
        AssertNetworkWrappersEqual([second[0], first[1], first[0]], [results[0]!, results[2]!, results[4]!]);
    }

    [Test]
    public void TryGetProcessedTransactions_should_return_zero_for_no_keys()
    {
        BlobTxStorage storage = new();

        Assert.That(((IProcessedBlobTxStorage)storage).TryGetProcessedTransactions([], []), Is.Zero);
    }

    [Test]
    public void TryGetProcessedTransactions_should_reject_a_results_span_shorter_than_keys()
    {
        BlobTxStorage storage = new();
        MempoolTransaction?[] results = new MempoolTransaction[1];

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ((IProcessedBlobTxStorage)storage).TryGetProcessedTransactions([new(1, 0), new(1, 1)], results));
    }

    [Test]
    public void Processed_rows_read_as_misses_after_the_block_is_deleted([Values] bool batched)
    {
        BlobTxStorage storage = new();
        SaveProcessed(storage, 358, CreateV1BlobTransactions(2));
        IProcessedBlobTxStorage reader = storage;
        Assert.That(reader.TryGetProcessedTransaction(358, 1, out _), Is.True);

        storage.DeleteBlobTransactionsFromBlock(358);

        MempoolTransaction?[] results = new MempoolTransaction[2];
        int found = batched
            ? reader.TryGetProcessedTransactions([new(358, 0), new(358, 1)], results)
            : reader.TryGetProcessedTransaction(358, 1, out _) ? 1 : 0;
        Assert.That(found, Is.Zero);
    }

    [Test]
    public void Processed_rows_read_as_misses_after_one_row_is_removed_underneath_the_index()
    {
        MemColumnsDb<BlobTxsColumns> db = new();
        BlobTxStorage storage = new(db);
        MempoolTransaction[] transactions = CreateV1BlobTransactions(2);
        SaveProcessed(storage, 358, transactions);
        byte[] key = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(key, 358);
        db.GetColumnDb(BlobTxsColumns.ProcessedTxs).Remove(key);
        MempoolTransaction?[] results = new MempoolTransaction[2];

        int found = ((IProcessedBlobTxStorage)storage).TryGetProcessedTransactions([new(358, 0), new(358, 1)], results);

        Assert.That(found, Is.EqualTo(1));
        AssertNetworkWrappersEqual([transactions[1]], [results[1]!]);
        Assert.That(results[0], Is.Null);
    }

    [Test]
    public async Task Processed_row_reads_do_not_wait_for_a_block_being_saved([Values] bool batched)
    {
        using TrackingColumnsDb db = new();
        BlobTxStorage storage = new(db);
        MempoolTransaction[] stored = CreateV1BlobTransactions(1);
        SaveProcessed(storage, 358, stored);
        using ManualResetEventSlim writeStarted = new();
        using ManualResetEventSlim releaseWrite = new();
        using ManualResetEventSlim lockedReadStarted = new();
        db.ProcessedWriteGate = (writeStarted, releaseWrite);
        Task writer = Task.Factory.StartNew(() => SaveProcessed(storage, 359, stored),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<bool> lockedRead = Task.FromResult(false);
        Task<bool> read = Task.FromResult(false);
        try
        {
            Assert.That(writeStarted.Wait(TimeSpan.FromSeconds(10)), Is.True, "writer reached the processed column write");
            // Control: the locked whole-block read is held back by the same write, so the gate really holds the lock.
            lockedRead = Task.Factory.StartNew(() =>
            {
                lockedReadStarted.Set();
                return storage.TryGetBlobTransactionsFromBlock(358, out _);
            },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
#pragma warning disable NUnit2045 // The control wait is meaningful only once the locked read has started.
            Assert.That(lockedReadStarted.Wait(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(lockedRead.Wait(TimeSpan.FromMilliseconds(200)), Is.False, "the whole-block read waits for the lock");
#pragma warning restore NUnit2045

            MempoolTransaction?[] results = new MempoolTransaction[1];
            read = Task.Factory.StartNew(() => batched
                ? ((IProcessedBlobTxStorage)storage).TryGetProcessedTransactions([new(358, 0)], results) == 1
                : ((IProcessedBlobTxStorage)storage).TryGetProcessedTransaction(358, 0, out _),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            bool found = await read.WaitAsync(TimeSpan.FromSeconds(10));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.True, "read completed while the save held the lock");
                Assert.That(lockedRead.IsCompleted, Is.False);
            }
        }
        finally
        {
            releaseWrite.Set();
            await Task.WhenAll(writer, lockedRead, read).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static void SaveProcessed(BlobTxStorage storage, ulong blockNumber, MempoolTransaction[] transactions)
    {
        using ArrayPoolListRef<MempoolTransaction> batch = new(transactions.Length);
        batch.AddRange(transactions);
        storage.AddBlobTransactionsFromBlock(blockNumber, batch);
    }

    [Test]
    public void Processed_block_write_failure_preserves_previous_block([Values] bool stored)
    {
        using TrackingColumnsDb db = new();
        BlobTxStorage storage = new(db);
        using ArrayPoolListRef<MempoolTransaction> original = new(1, CreateBlobTransaction());
        using ArrayPoolListRef<MempoolTransaction> replacement = new(2, CreateBlobTransaction(TestItem.PrivateKeyB), CreateBlobTransaction(TestItem.PrivateKeyC));
        if (stored)
        {
            foreach (MempoolTransaction tx in replacement) storage.Add(tx);
        }
        storage.AddBlobTransactionsFromBlock(358, original);
        db.FailProcessedWriteAfter = 1;
        MempoolTransaction[] replacementTransactions = replacement.AsSpan().ToArray();

        Assert.Throws<InvalidOperationException>(() => SaveProcessed(storage, replacementTransactions));

        Assert.That(storage.TryGetBlobTransactionsFromBlock(358, out MempoolTransaction[]? restored), Is.True);
        AssertProcessedTransactions(original, restored!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.GetColumnDb(BlobTxsColumns.ProcessedTxs).GetAllKeys().Count(), Is.EqualTo(2));
            Assert.That(db.ActiveSpans, Is.Zero);
        }

        static void SaveProcessed(BlobTxStorage storage, MempoolTransaction[] transactions)
        {
            using ArrayPoolListRef<MempoolTransaction> batch = new(transactions.Length);
            batch.AddRange(transactions);
            storage.AddBlobTransactionsFromBlock(358, batch);
        }
    }

    private static void AssertProcessedTransactions(in ArrayPoolListRef<MempoolTransaction> expected, MempoolTransaction[] actual)
    {
        Assert.That(actual.Length, Is.EqualTo(expected.Count));
        for (int i = 0; i < actual.Length; i++)
        {
            ShardBlobNetworkWrapper expectedWrapper = expected[i].NetworkWrapper!;
            ShardBlobNetworkWrapper actualWrapper = actual[i].NetworkWrapper!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual[i].Transaction, Is.EqualTo(expected[i].Transaction).UsingTransactionComparer(
                    nameof(Transaction.SenderAddress)), $"Transaction {i}");
                Assert.That(actualWrapper.CellMask, Is.EqualTo(expectedWrapper.CellMask), $"Cell mask {i}");
                Assert.That(actualWrapper.Cells, Is.EqualTo(expectedWrapper.Cells), $"Cells {i}");
            }
        }
    }

    [Test]
    public void should_throw_when_trying_to_add_null_tx()
    {
        BlobTxStorage blobTxStorage = new();

        Action act = () => blobTxStorage.Add(null!);
        Assert.That(act, Throws.TypeOf<ArgumentNullException>());
    }

    [Test]
    public void should_throw_when_trying_to_add_tx_with_null_hash()
    {
        BlobTxStorage blobTxStorage = new();

        Transaction tx = Build.A.Transaction.TestObject;
        tx.Hash = null;

        Action act = () => blobTxStorage.Add(tx);
        Assert.That(act, Throws.TypeOf<ArgumentNullException>());
    }

    [Test]
    public void TryGetNetworkForm_should_match_the_mempool_encoding_of_the_decoded_record(
        [Values] ProofVersion version,
        [Values] StoredCellTrailer trailer)
    {
        MemColumnsDb<BlobTxsColumns> columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb);
        MempoolTransaction tx = CreateBlobTransaction(TestItem.PrivateKeyA, blobCount: 2, spec: version is ProofVersion.V0 ? Cancun.Instance : Osaka.Instance);
        // Every version, so a new one fails here until the transcoder serves it.
        tx = tx with { NetworkWrapper = tx.NetworkWrapper! with { Version = version } };
        if (trailer is StoredCellTrailer.Cells)
        {
            tx = tx with
            {
                NetworkWrapper = tx.NetworkWrapper! with
                {
                    CellMask = BlobCellMask.FromIndices([1, 3]),
                    Cells = [[1], [2]]
                }
            };
        }

        blobTxStorage.Add(tx);
        if (trailer is StoredCellTrailer.None)
        {
            StoreFullRecord(columnsDb, tx, MempoolTxDecoder.Instance.Encode(tx));
        }

        Assert.That(blobTxStorage.TryGet(tx.Hash!, tx.SenderAddress!, tx.Timestamp, out MempoolTransaction? decoded), Is.True);
        bool found = ((IBlobTxNetworkFormStorage)blobTxStorage).TryGetNetworkForm(tx.Hash!, tx.Timestamp, out IOwnedReadOnlyList<byte>? networkForm);
        using (networkForm)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(networkForm!.AsSpan().ToArray(), Is.EqualTo(MempoolTxDecoder.Instance.Encode(decoded, RlpBehaviors.SkipTypedWrapping)));
            Assert.That(networkForm.Count, Is.EqualTo(decoded!.GetLength()));
        }
    }

    [Test]
    public void TryGetNetworkForm_should_read_a_pinned_record_from_RocksDb()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IContainer configs = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        using IColumnsDb<BlobTxsColumns> db = new RocksDbFactory(configs.Resolve<IRocksDbConfigFactory>(), configs.Resolve<IDbConfig>(),
                new HyperClockCacheWrapper(), new RealFileSystem(), LimboLogs.Instance, directory.Path)
            .CreateColumnsDb<BlobTxsColumns>(new DbSettings(DbNames.BlobTransactions, "blobs"));
        Assert.That(db.GetColumnDb(BlobTxsColumns.FullBlobTxs), Is.InstanceOf<IReadOnlyNativeKeyValueStore>());

        BlobTxStorage blobTxStorage = new(db);
        MempoolTransaction tx = CreateBlobTransaction(TestItem.PrivateKeyA, blobCount: 2, spec: Osaka.Instance);
        blobTxStorage.Add(tx);
        db.Flush();

        IBlobTxNetworkFormStorage storage = blobTxStorage;
        bool found = storage.TryGetNetworkForm(tx.Hash!, tx.Timestamp, out IOwnedReadOnlyList<byte>? networkForm);
        using (networkForm)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(networkForm!.AsSpan().ToArray(), Is.EqualTo(MempoolTxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping)));
            Assert.That(storage.TryGetNetworkForm(TestItem.KeccakC, tx.Timestamp, out _), Is.False);
        }
    }

    [Test]
    public void TryGetNetworkForm_should_release_the_pinned_record_after_the_copy([Values] bool malformed)
    {
        PinnedColumnsDb db = new();
        BlobTxStorage blobTxStorage = new(db);
        IBlobTxNetworkFormStorage storage = blobTxStorage;
        MempoolTransaction tx = CreateBlobTransaction(TestItem.PrivateKeyA, blobCount: 2, spec: Osaka.Instance);
        if (malformed)
        {
            StoreFullRecord(db, tx, [0xc1, 0x80]);
            Assert.That(() => storage.TryGetNetworkForm(tx.Hash!, tx.Timestamp, out _), Throws.InstanceOf<RlpReaderException>());
        }
        else
        {
            blobTxStorage.Add(tx);
            Assert.That(storage.TryGetNetworkForm(tx.Hash!, tx.Timestamp, out IOwnedReadOnlyList<byte>? networkForm), Is.True);
            using (networkForm)
            {
                // The released slice is overwritten, so equal bytes show that the copy ran before the release.
                Assert.That(networkForm!.AsSpan().ToArray(), Is.EqualTo(MempoolTxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping)));
            }
        }

        Assert.That(storage.TryGetNetworkForm(TestItem.KeccakC, tx.Timestamp, out _), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.FullTxs.NativeReads, Is.EqualTo(2));
            Assert.That(db.FullTxs.LiveHandles, Is.Zero);
        }
    }

    /// <summary>Lends copies of the full records as native slices and overwrites each copy when it is released.</summary>
    private sealed class PinnedMemDb : TestMemDb, IReadOnlyNativeKeyValueStore
    {
        private readonly Dictionary<nint, byte[]> _pins = [];
        private nint _lastHandle;
        public int NativeReads { get; private set; }
        public int LiveHandles => _pins.Count;

        public ReadOnlySpan<byte> GetNativeSlice(scoped ReadOnlySpan<byte> key, out nint handle, ReadFlags flags = ReadFlags.None)
        {
            NativeReads++;
            handle = 0;
            if (Get(key, flags) is not { } value) return null;
            byte[] copy = (byte[])value.Clone();
            handle = ++_lastHandle;
            _pins.Add(handle, copy);
            return copy;
        }

        public void DangerousReleaseHandle(nint handle)
        {
            if (!_pins.Remove(handle, out byte[]? copy)) throw new InvalidOperationException("Native handle released twice.");
            copy.AsSpan().Fill(0xff);
        }
    }

    private sealed class PinnedColumnsDb : IColumnsDb<BlobTxsColumns>
    {
        private readonly MemColumnsDb<BlobTxsColumns> _columns = new();
        public PinnedMemDb FullTxs { get; } = new();
        public IDb GetColumnDb(BlobTxsColumns key) => key is BlobTxsColumns.FullBlobTxs ? FullTxs : _columns.GetColumnDb(key);
        public IEnumerable<BlobTxsColumns> ColumnKeys => _columns.ColumnKeys;
        public IColumnsWriteBatch<BlobTxsColumns> StartWriteBatch() => new InMemoryColumnWriteBatch<BlobTxsColumns>(this);
        public IColumnDbSnapshot<BlobTxsColumns> CreateSnapshot() => throw new NotSupportedException();
        public void Flush(bool onlyWal = false) { }
        public void Dispose() => FullTxs.Dispose();
    }

    public enum StoredCellTrailer
    {
        None,
        EmptyCells,
        Cells
    }

    /// <param name="editNetworkItems">
    /// When set, stores a hand-built record made of the network items of <paramref name="tx"/> that it returns.
    /// </param>
    [TestCaseSource(nameof(RecordsNotServedAsNetworkForm))]
    public void TryGetNetworkForm_should_miss_for_a_record_it_does_not_serve(MempoolTransaction tx, bool stored, Func<byte[][], byte[][]> editNetworkItems)
    {
        MemColumnsDb<BlobTxsColumns> columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb);
        if (editNetworkItems is not null)
        {
            StoreFullRecord(columnsDb, tx, BuildFullRecord(tx.Type, editNetworkItems(ReadNetworkItems(tx))));
        }
        else if (stored)
        {
            blobTxStorage.Add(tx);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(((IBlobTxNetworkFormStorage)blobTxStorage).TryGetNetworkForm(tx.Hash!, tx.Timestamp, out IOwnedReadOnlyList<byte>? networkForm), Is.False);
            Assert.That(networkForm, Is.Null);
        }
    }

    private static IEnumerable<TestCaseData> RecordsNotServedAsNetworkForm()
    {
        yield return new TestCaseData(CreateBlobTransaction(), false, null).SetArgDisplayNames("missing record");
        yield return new TestCaseData(CreateV1BlobTransactions(1)[0], true, null).SetArgDisplayNames("sparse blobs");
        yield return new TestCaseData(BuildBlobCarryingFrameTx(blobCount: 2, ProofVersion.V1), true, null).SetArgDisplayNames("frame transaction");

        MempoolTransaction v0Tx = CreateBlobTransaction(TestItem.PrivateKeyA, blobCount: 2, spec: Cancun.Instance);
        yield return new TestCaseData(v0Tx, true, (Func<byte[][], byte[][]>)(static items => [items[0], [0x00], .. items[1..]]))
            .SetArgDisplayNames("explicit 0x00 V0 version byte");

        // The items of a V1 record are the transaction fields, the version byte, blobs, commitments and proofs.
        MempoolTransaction v1Tx = CreateBlobTransaction(TestItem.PrivateKeyA, blobCount: 2, spec: Osaka.Instance);
        yield return new TestCaseData(v1Tx, true, WithBlobsItem([0x80])).SetArgDisplayNames("blobs as an empty byte array");
        yield return new TestCaseData(v1Tx, true, WithBlobsItem([0xc0])).SetArgDisplayNames("empty blob list");
        yield return new TestCaseData(v1Tx, true, WithBlobsItem([0xc1, 0x80])).SetArgDisplayNames("empty blob entry");
        yield return new TestCaseData(v1Tx, true, (Func<byte[][], byte[][]>)(static items => [items[0], [0x02], .. items[2..]]))
            .SetArgDisplayNames("version byte above the latest");

        static Func<byte[][], byte[][]> WithBlobsItem(byte[] blobs) => items => [items[0], items[1], blobs, .. items[3..]];
    }

    [Test]
    public void Can_read_a_stored_record_with_an_explicit_v0_version()
    {
        MempoolTransaction tx = CreateBlobTransaction(TestItem.PrivateKeyA, blobCount: 2, spec: Cancun.Instance);
        MemColumnsDb<BlobTxsColumns> columnsDb = new();
        BlobTxStorage storage = new(columnsDb);
        byte[][] items = ReadNetworkItems(tx);
        StoreFullRecord(columnsDb, tx, BuildFullRecord(tx.Type, [items[0], [0], .. items[1..]]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.TryGet(tx.Hash!, tx.SenderAddress!, tx.Timestamp, out MempoolTransaction? decoded), Is.True);
            Assert.That(decoded?.NetworkWrapper, Is.TypeOf<ShardBlobNetworkWrapper>());
        }
    }

    private static byte[][] ReadNetworkItems(MempoolTransaction tx)
    {
        byte[] typedTx = MempoolTxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping);
        return [.. ReadSequenceItems(typedTx.AsSpan(1))];
    }

    private static List<byte[]> ReadSequenceItems(ReadOnlySpan<byte> encoded)
    {
        RlpReader reader = new RlpReader(encoded).EnterSequence(out _);
        List<byte[]> items = [];
        while (reader.HasNext) items.Add(reader.ReadEncodedItem().ToArray());
        return items;
    }

    private static byte[] BuildFullRecord(TxType type, byte[][] networkItems)
    {
        int contentLength = networkItems.Sum(static item => item.Length);
        byte[] typedTx = new byte[1 + Rlp.LengthOfSequence(contentLength)];
        typedTx[0] = (byte)type;
        RlpWriter writer = RlpWriter.ContentWriter(typedTx.AsSpan(1));
        RlpSequence sequence = writer.StartSequence(contentLength);
        foreach (byte[] item in networkItems) writer.WriteEncoded(item);
        writer.EndSequence(sequence);
        return Rlp.Encode(typedTx);
    }

    private static void StoreFullRecord(IColumnsDb<BlobTxsColumns> columnsDb, MempoolTransaction tx, byte[] record)
    {
        byte[] key = new byte[64];
        tx.Timestamp.WriteBigEndian(key);
        tx.Hash!.Bytes.CopyTo(key.AsSpan(32));
        columnsDb.GetColumnDb(BlobTxsColumns.FullBlobTxs).Set(key, record);
    }

    // Persisted in the same mempool form as a type-3, so the type and sidecar both have to survive.
    [Test]
    public void should_roundtrip_blob_carrying_frame_tx_with_sidecar()
    {
        const ProofVersion version = ProofVersion.V1;
        BlobTxStorage blobTxStorage = new();
        MempoolTransaction tx = BuildBlobCarryingFrameTx(blobCount: 2, version);
        blobTxStorage.Add(tx);

        Assert.That(blobTxStorage.TryGet(tx.Hash, tx.Transaction.SenderAddress!, tx.Timestamp, out MempoolTransaction? full), Is.True);
        ShardBlobNetworkWrapper expected = tx.NetworkWrapper!;
        ShardBlobNetworkWrapper actual = full!.NetworkWrapper!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(full.Type, Is.EqualTo(TxType.FrameTx));
            Assert.That(actual.Version, Is.EqualTo(version));
            Assert.That(actual.Blobs, Is.EqualTo(expected.Blobs));
            Assert.That(actual.Commitments, Is.EqualTo(expected.Commitments));
            Assert.That(actual.Proofs, Is.EqualTo(expected.Proofs));

            LightTransaction light = (LightTransaction)blobTxStorage.GetAll().Single().Transaction;
            Assert.That(light.Type, Is.EqualTo(TxType.FrameTx));
            Assert.That(light.ProofVersion, Is.EqualTo(version));
            Assert.That(light.BlobVersionedHashes, Is.EqualTo(tx.BlobVersionedHashes));
        }
    }

    [Test]
    public void Restore_skips_only_frame_transactions_with_a_signature_list([Values] bool keyed, [Values] bool elided)
    {
        using MemColumnsDb<BlobTxsColumns> db = new();
        (MempoolTransaction blob, MempoolTransaction frame) = AddCurrentTransactions(db);
        MempoolTransaction prior = BuildBlobCarryingFrameTx(2, ProofVersion.V1);

        // The previous payload had an optional nonce_keys list, then a signatures list between frames and fees.
        if (keyed) prior.NonceKeys = [1];
        byte[][] items = ReadNetworkItems(prior);
        List<byte[]> fields = ReadSequenceItems(items[0]);
        fields.Insert(5, RlpTestHelper.OfEmptyList);
        if (!keyed) fields.RemoveAt(1);
        items[0] = RlpTestHelper.EncodeSequence([.. fields]);
        StorePriorFrameRecord(db, prior, items, elided);

        BlobTxStorage reopened = new(db);
        MempoolTransaction[] restored = [.. reopened.GetAll()];
        TxLookupKey[] keys =
        [
            new(blob.Hash, blob.SenderAddress!, blob.Timestamp),
            new(prior.Hash, prior.SenderAddress!, prior.Timestamp),
            new(frame.Hash, frame.SenderAddress!, frame.Timestamp)
        ];
        MempoolTransaction?[] results = new MempoolTransaction[keys.Length];
        int found = reopened.TryGetMany(keys, keys.Length, results);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored.Select(static tx => tx.Hash), Is.EquivalentTo(new[] { blob.Hash, frame.Hash }));
            Assert.That(reopened.TryGet(prior.Hash, prior.SenderAddress!, prior.Timestamp, out _), Is.False);
            Assert.That(reopened.TryGetWithoutBlobs(prior.Hash, prior.SenderAddress!, out _), Is.False);
            Assert.That(found, Is.EqualTo(2));
            Assert.That(results[0]?.Hash, Is.EqualTo(blob.Hash));
            Assert.That(results[1], Is.Null);
            Assert.That(results[2]?.Hash, Is.EqualTo(frame.Hash));
        }
    }

    [Test]
    public void Restore_skips_only_frame_transactions_with_an_old_hash([Values] bool explicitTarget, [Values] bool elided)
    {
        using MemColumnsDb<BlobTxsColumns> db = new();
        (MempoolTransaction blob, MempoolTransaction frame) = AddCurrentTransactions(db);
        MempoolTransaction prior = BuildBlobCarryingFrameTx(2, ProofVersion.V1);

        byte[][] items = ReadNetworkItems(prior);
        if (!explicitTarget)
        {
            List<byte[]> fields = ReadSequenceItems(items[0]);
            List<byte[]> frameFields = ReadSequenceItems(ReadSequenceItems(fields[4]).Single());
            frameFields[2] = RlpTestHelper.OfEmptyByteArray;
            fields[4] = RlpTestHelper.EncodeSequence(RlpTestHelper.EncodeSequence([.. frameFields]));
            items[0] = RlpTestHelper.EncodeSequence([.. fields]);
        }
        StorePriorFrameRecord(db, prior, items, elided);

        BlobTxStorage reopened = new(db);
        MempoolTransaction[] restored = [.. reopened.GetAll()];
        Assert.That(restored.Select(static tx => tx.Hash), Is.EquivalentTo(new[] { blob.Hash, frame.Hash }));
        foreach (MempoolTransaction light in restored)
        {
            Assert.That(light.SenderAddress, Is.Not.Null);
            bool found = reopened.TryGet(light.Hash, light.SenderAddress, light.Timestamp, out MempoolTransaction? full);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.True);
                Assert.That(full?.Hash, Is.EqualTo(light.Hash));
            }
        }
    }

    private static (MempoolTransaction Blob, MempoolTransaction Frame) AddCurrentTransactions(IColumnsDb<BlobTxsColumns> db)
    {
        BlobTxStorage storage = new(db);
        MempoolTransaction blob = CreateBlobTransaction();
        MempoolTransaction frame = BuildBlobCarryingFrameTx(1, ProofVersion.V1);
        storage.Add(blob);
        storage.Add(frame);
        return (blob, frame);
    }

    private static void StorePriorFrameRecord(IColumnsDb<BlobTxsColumns> db, MempoolTransaction prior, byte[][] items, bool elided)
    {
        byte[] canonical = [(byte)TxType.FrameTx, .. items[0]];
        prior.Hash = Keccak.Compute(canonical);
        db.GetColumnDb(BlobTxsColumns.LightBlobTxs).Set(prior.Hash, LightTxDecoder.Encode(prior));
        StoreFullRecord(db, prior, BuildFullRecord(prior.Type, items));
        if (elided)
        {
            items[2] = RlpTestHelper.OfEmptyList;
            db.GetColumnDb(BlobTxsColumns.FullBlobTxs).Set([0x01, .. prior.Hash.Bytes], BuildFullRecord(prior.Type, items));
        }
    }

    private static MempoolTransaction BuildBlobCarryingFrameTx(int blobCount, ProofVersion version)
    {
        // The count only has to satisfy the RLP round-trip; nothing here verifies KZG.
        int proofsCount = version is ProofVersion.V1 ? blobCount * Ckzg.CellsPerExtBlob : blobCount;
        byte[][] versionedHashes = new byte[blobCount][];
        byte[][] blobs = new byte[blobCount][];
        byte[][] commitments = new byte[blobCount][];
        byte[] proofs = new byte[proofsCount * Ckzg.BytesPerProof];
        for (int i = 0; i < blobCount; i++)
        {
            byte[] hash = new byte[Eip4844Constants.BytesPerBlobVersionedHash];
            hash[0] = KzgPolynomialCommitments.KzgBlobHashVersionV1;
            hash[1] = (byte)i;
            versionedHashes[i] = hash;
            blobs[i] = [(byte)i];
            commitments[i] = [(byte)(i + 1)];
        }
        for (int i = 0; i < proofsCount; i++)
        {
            proofs[i * Ckzg.BytesPerProof] = (byte)(i + 2);
        }

        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            ChainId = TestBlockchainIds.ChainId,
            Nonce = 0,
            SenderAddress = TestItem.AddressA,
            GasLimit = 1_000_000,
            GasPrice = 1,
            MaxFee = 100_000_000,
            DecodedMaxFeePerGas = 100,
            Frames =
            [
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, default),
            ],
            BlobVersionedHashes = versionedHashes,
        };
        tx.Hash = tx.CalculateHash();
        return new MempoolTransaction(tx, new ShardBlobNetworkWrapper(blobs, commitments, proofs, version));
    }

    [Test]
    public void TryGetMany_AfterDatabaseCloses_PreservesOwnedTransactions(
        [Values(1, 2, 4)] int count, [Values("present", "deleted", "flushed-delete")] string state)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        MempoolTransaction[] stored = CreateBlobTransactions(2);
        for (int i = 0; i < stored.Length; i++)
        {
            stored[i].Timestamp = (ulong)(i + 17);
        }
        MempoolTransaction[] results = Enumerable.Repeat<MempoolTransaction>(stored[0], count + 1).ToArray();
        MempoolTransaction[] expected = new MempoolTransaction[count + 1];
        expected[^1] = stored[0];
        using IContainer configs = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        using (IColumnsDb<BlobTxsColumns> db = new RocksDbFactory(configs.Resolve<IRocksDbConfigFactory>(), configs.Resolve<IDbConfig>(),
                   new HyperClockCacheWrapper(), new RealFileSystem(), LimboLogs.Instance, directory.Path)
               .CreateColumnsDb<BlobTxsColumns>(new DbSettings(DbNames.BlobTransactions, "blobs")))
        {
            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule())
                .AddSingleton<IColumnsDb<BlobTxsColumns>>(db)
                .Build();
            IBlobTxStorage storage = container.Resolve<IBlobTxStorage>();
            foreach (MempoolTransaction tx in stored) storage.Add(tx);
            db.Flush();
            TxLookupKey[] keys = new TxLookupKey[count];
            for (int i = 0; i < count; i++)
            {
                if (i == 1)
                {
                    keys[i] = new TxLookupKey(TestItem.KeccakC, TestItem.AddressC, 99);
                    continue;
                }
                MempoolTransaction tx = stored[i == 2 ? 1 : 0];
                expected[i] = tx;
                keys[i] = new TxLookupKey(tx.Hash!, tx.SenderAddress!, tx.Timestamp);
            }

            int expectedCount = expected.Take(count).Count(static tx => tx is not null);
            Assert.That(storage.TryGetMany(keys, count, results), Is.EqualTo(expectedCount));
            if (state != "present")
            {
                storage.Delete(stored[0].Hash!.ValueHash256, stored[0].Timestamp);
                if (state == "flushed-delete") db.Flush();
                for (int i = 0; i < count; i++)
                {
                    if (ReferenceEquals(expected[i]?.Transaction, stored[0].Transaction)) expected[i] = default!;
                }

                expectedCount = expected.Take(count).Count(static tx => tx is not null);
                Assert.That(storage.TryGetMany(keys, count, results), Is.EqualTo(expectedCount));
            }
        }

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < results.Length; i++)
            {
                Assert.That(results[i], Is.EqualTo(expected[i]).UsingMempoolTransactionComparer());
            }
        }
    }

    [Test]
    public void TryGetMany_should_return_zero_for_empty_batch()
    {
        BlobTxStorage blobTxStorage = new();
        MempoolTransaction[] results = Array.Empty<MempoolTransaction>();

        int found = blobTxStorage.TryGetMany([], 0, results);
        Assert.That(found, Is.EqualTo(0));
    }

    [Test]
    public void TryGetMany_should_batch_retrieve_stored_transactions()
    {
        BlobTxStorage blobTxStorage = new();
        EthereumEcdsa ecdsa = new(BlockchainIds.Mainnet);

        MempoolTransaction[] txs = new MempoolTransaction[3];
        TxLookupKey[] keys = new TxLookupKey[3];

        for (int i = 0; i < 3; i++)
        {
            txs[i] = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce((ulong)i)
                .SignedAndResolved(ecdsa, TestItem.PrivateKeys[i]).MempoolTestObject;

            blobTxStorage.Add(txs[i]);
            keys[i] = new TxLookupKey(txs[i].Hash, txs[i].SenderAddress!, txs[i].Timestamp);
        }

        MempoolTransaction?[] results = new MempoolTransaction[3];
        int found = blobTxStorage.TryGetMany(keys, 3, results);

        Assert.That(found, Is.EqualTo(3));
        for (int i = 0; i < 3; i++)
        {
            Assert.That(results[i], Is.EqualTo(txs[i]).UsingMempoolTransactionComparer());
        }
    }

    [Test]
    public void TryGetMany_should_handle_mix_of_existing_and_missing_keys()
    {
        BlobTxStorage blobTxStorage = new();
        EthereumEcdsa ecdsa = new(BlockchainIds.Mainnet);

        MempoolTransaction[] txs = new MempoolTransaction[2];
        for (int i = 0; i < 2; i++)
        {
            txs[i] = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce((ulong)i)
                .SignedAndResolved(ecdsa, TestItem.PrivateKeys[i]).MempoolTestObject;

            blobTxStorage.Add(txs[i]);
        }

        TxLookupKey[] keys = new TxLookupKey[3];
        keys[0] = new TxLookupKey(txs[0].Hash, txs[0].SenderAddress!, txs[0].Timestamp);
        keys[1] = new TxLookupKey(txs[1].Hash, txs[1].SenderAddress!, txs[1].Timestamp);
        keys[2] = new TxLookupKey(TestItem.KeccakA, TestItem.AddressC, UInt256.One);

        MempoolTransaction?[] results = new MempoolTransaction[3];
        int found = blobTxStorage.TryGetMany(keys, 3, results);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.EqualTo(2));
            Assert.That(results[0], Is.Not.Null);
            Assert.That(results[1], Is.Not.Null);
            Assert.That(results[2], Is.Null);
        }
    }

    [Test]
    public void TryGetWithoutBlobs_should_return_tx_with_elided_blob_payloads()
    {
        BlobTxStorage blobTxStorage = new();
        MempoolTransaction tx = CreateBlobTransaction();

        blobTxStorage.Add(tx);

        Assert.That(blobTxStorage.TryGetWithoutBlobs(tx.Hash, tx.Transaction.SenderAddress!, out MempoolTransaction? elidedTx), Is.True);

        ShardBlobNetworkWrapper originalWrapper = tx.NetworkWrapper!;
        ShardBlobNetworkWrapper elidedWrapper = elidedTx!.NetworkWrapper!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(elidedTx.Hash, Is.EqualTo(tx.Hash));
            Assert.That(elidedTx.Nonce, Is.EqualTo(tx.Nonce));
            Assert.That(elidedTx.SenderAddress, Is.EqualTo(tx.SenderAddress));
            Assert.That(elidedWrapper.Blobs, Is.Empty);
            Assert.That(elidedWrapper.Commitments, Is.EqualTo(originalWrapper.Commitments));
            Assert.That(elidedWrapper.Proofs, Is.EqualTo(originalWrapper.Proofs));
            Assert.That(elidedWrapper.Version, Is.EqualTo(originalWrapper.Version));
            Assert.That(elidedWrapper.CellMask, Is.EqualTo(BlobCellMask.Empty));
            Assert.That(elidedWrapper.Cells, Is.Null);
        }
    }

    [Test]
    public void TryGetWithoutBlobs_should_return_false_for_missing_tx()
    {
        BlobTxStorage blobTxStorage = new();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blobTxStorage.TryGetWithoutBlobs(TestItem.KeccakA, TestItem.AddressA, out MempoolTransaction? tx), Is.False);
            Assert.That(tx, Is.Null);
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void TryGetFullRecordWithoutBlobs_should_match_the_elided_full_read(bool cellProofs, bool partial)
    {
        MempoolTransaction tx = partial
            ? CreateV1BlobTransactions(1)[0]
            : CreateBlobTransaction(TestItem.PrivateKeyA, blobCount: 2, spec: cellProofs ? Osaka.Instance : Cancun.Instance);

        byte[] expectedRecord = PersistMetadataRecord(tx, storage =>
            storage.TryGet(tx.Hash!, tx.SenderAddress!, tx.Timestamp, out MempoolTransaction? read) ? BlobTransactionPayload.Elide(read) : null);
        MempoolTransaction? elided = null;
        byte[] actualRecord = PersistMetadataRecord(tx, storage =>
            ((IBlobTxElidedReadStorage)storage).TryGetFullRecordWithoutBlobs(tx.Hash!, tx.SenderAddress!, tx.Timestamp, out elided) ? elided : null);

        ShardBlobNetworkWrapper wrapper = elided!.NetworkWrapper!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actualRecord, Is.EqualTo(expectedRecord));
            Assert.That(BlobTransactionPayload.Elide(elided), Is.SameAs(elided));
            Assert.That(elided.Hash, Is.EqualTo(tx.Hash));
            Assert.That(elided.SenderAddress, Is.EqualTo(tx.SenderAddress));
            Assert.That(elided.Timestamp, Is.EqualTo(tx.Timestamp));
            Assert.That(wrapper.Blobs, Is.Empty);
            Assert.That(wrapper.Commitments, Is.EqualTo(tx.NetworkWrapper!.Commitments));
            Assert.That(wrapper.Proofs, Is.EqualTo(tx.NetworkWrapper!.Proofs));
            Assert.That(wrapper.CellMask, Is.EqualTo(BlobCellMask.Empty));
            Assert.That(wrapper.Cells, Is.Null);
        }

        static byte[] PersistMetadataRecord(MempoolTransaction tx, Func<IBlobTxStorage, MempoolTransaction?> read)
        {
            MemColumnsDb<BlobTxsColumns> columnsDb = new();
            IDb fullBlobTxsDb = columnsDb.GetColumnDb(BlobTxsColumns.FullBlobTxs);
            using IContainer container = CreateStorageContainer(columnsDb);
            IBlobTxStorage storage = container.Resolve<IBlobTxStorage>();
            storage.Add(tx);
            byte[] elidedKey = [0x01, .. tx.Hash!.Bytes];
            fullBlobTxsDb.Remove(elidedKey);

            ((IBlobTxMetadataStorage)storage).AddWithoutBlobs(read(storage)!);
            return fullBlobTxsDb.Get(elidedKey)!;
        }
    }

    [Test]
    public void TryGet_should_release_the_read_record([Values] bool withoutBlobs)
    {
        using TrackingColumnsDb db = new();
        using IContainer container = CreateStorageContainer(db);
        IBlobTxStorage blobTxStorage = container.Resolve<IBlobTxStorage>();
        IBlobTxMetadataStorage metadataStorage = (IBlobTxMetadataStorage)blobTxStorage;
        MempoolTransaction tx = CreateBlobTransaction();
        blobTxStorage.Add(tx);

        bool found = withoutBlobs
            ? metadataStorage.TryGetWithoutBlobs(tx.Hash!, tx.SenderAddress!, out MempoolTransaction? read)
            : blobTxStorage.TryGet(tx.Hash!, tx.SenderAddress!, tx.Timestamp, out read);
        bool missingFound = withoutBlobs
            ? metadataStorage.TryGetWithoutBlobs(TestItem.KeccakC, tx.SenderAddress!, out MempoolTransaction? missing)
            : blobTxStorage.TryGet(TestItem.KeccakC, tx.SenderAddress!, tx.Timestamp, out missing);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(read!.Hash, Is.EqualTo(tx.Hash));
            Assert.That(read.SenderAddress, Is.EqualTo(tx.SenderAddress));
            Assert.That(missingFound, Is.False);
            Assert.That(missing, Is.Null);
            Assert.That(db.ActiveSpans, Is.Zero);
        }
    }

    [Test]
    public void Add_should_not_rewrite_existing_elided_payload()
    {
        MemColumnsDb<BlobTxsColumns> columnsDb = new();
        MemDb fullBlobTxsDb = (MemDb)columnsDb.GetColumnDb(BlobTxsColumns.FullBlobTxs);
        BlobTxStorage blobTxStorage = new(columnsDb);
        MempoolTransaction tx = CreateBlobTransaction();

        blobTxStorage.Add(tx);
        long writesAfterInsert = fullBlobTxsDb.WritesCount;
        blobTxStorage.Add(tx);

        Assert.That(fullBlobTxsDb.WritesCount, Is.EqualTo(writesAfterInsert + 1));
    }

    [Test]
    public void AddWithoutBlobs_should_not_restore_deleted_transaction()
    {
        BlobTxStorage blobTxStorage = new();
        MempoolTransaction tx = CreateBlobTransaction();
        blobTxStorage.Add(tx);
        Assert.That(blobTxStorage.TryGet(tx.Hash, tx.Transaction.SenderAddress!, tx.Timestamp, out MempoolTransaction? storedTx), Is.True);

        blobTxStorage.Delete(tx.Hash, tx.Timestamp);
        blobTxStorage.AddWithoutBlobs(storedTx!);

        Assert.That(blobTxStorage.TryGetWithoutBlobs(tx.Hash, tx.SenderAddress!, out _), Is.False);
    }

    [Test]
    public void Delete_should_remove_elided_payload_as_well()
    {
        TrackingColumnsDb columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb);
        MempoolTransaction tx = CreateBlobTransaction();

        blobTxStorage.Add(tx);
        columnsDb.ResetWriteBatchTracking();
        blobTxStorage.Delete(tx.Hash, tx.Timestamp);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blobTxStorage.TryGetWithoutBlobs(tx.Hash, tx.SenderAddress!, out _), Is.False);
            Assert.That(columnsDb.StartedWriteBatchCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Delete_should_not_commit_partial_batch_when_column_write_fails()
    {
        TrackingColumnsDb columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb);
        MempoolTransaction transaction = CreateBlobTransaction();
        blobTxStorage.Add(transaction);
        columnsDb.FailNextLightColumnWrite = true;

        Assert.That(
            () => blobTxStorage.Delete(transaction.Hash, transaction.Timestamp),
            Throws.TypeOf<InvalidOperationException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blobTxStorage.TryGet(
                transaction.Hash,
                transaction.SenderAddress!,
                transaction.Timestamp,
                out _), Is.True);
            Assert.That(blobTxStorage.TryGetWithoutBlobs(
                transaction.Hash,
                transaction.SenderAddress!,
                out _), Is.True);
            Assert.That(CountLightTransactions(blobTxStorage), Is.EqualTo(1));
        }
    }

    [Test]
    public void DeleteMany_should_use_one_write_batch()
    {
        TrackingColumnsDb columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb);
        MempoolTransaction first = CreateBlobTransaction();
        MempoolTransaction second = Build.A.Transaction
            .WithShardBlobTxTypeAndFields()
            .WithNonce(1)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Mainnet), TestItem.PrivateKeyB).MempoolTestObject;
        blobTxStorage.Add(first);
        blobTxStorage.Add(second);
        BlobTxDeleteKey[] keys =
        [
            new(first.Hash, first.Timestamp),
            new(second.Hash, second.Timestamp)
        ];

        columnsDb.ResetWriteBatchTracking();
        ((IAtomicBlobTxStorage)blobTxStorage).DeleteMany(keys);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(columnsDb.StartedWriteBatchCount, Is.EqualTo(1));
            Assert.That(blobTxStorage.TryGet(first.Hash, first.SenderAddress!, first.Timestamp, out _), Is.False);
            Assert.That(blobTxStorage.TryGet(second.Hash, second.SenderAddress!, second.Timestamp, out _), Is.False);
            Assert.That(blobTxStorage.TryGetWithoutBlobs(first.Hash, first.SenderAddress!, out _), Is.False);
            Assert.That(blobTxStorage.TryGetWithoutBlobs(second.Hash, second.SenderAddress!, out _), Is.False);
            Assert.That(blobTxStorage.GetAll(), Is.Empty);
        }
    }

    [Test]
    public void Add_should_use_one_write_batch_across_columns()
    {
        TrackingColumnsDb columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb);
        MempoolTransaction transaction = CreateBlobTransaction();

        blobTxStorage.Add(transaction);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(columnsDb.StartedWriteBatchCount, Is.EqualTo(1));
            Assert.That(blobTxStorage.TryGet(
                transaction.Hash,
                transaction.SenderAddress!,
                transaction.Timestamp,
                out _), Is.True);
            Assert.That(blobTxStorage.TryGetWithoutBlobs(
                transaction.Hash,
                transaction.SenderAddress!,
                out _), Is.True);
            Assert.That(CountLightTransactions(blobTxStorage), Is.EqualTo(1));
        }
    }

    [Test]
    public void Replace_should_remove_obsolete_body_in_same_write_batch()
    {
        TrackingColumnsDb columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb);
        MempoolTransaction transaction = CreateBlobTransaction();
        blobTxStorage.Add(transaction);
        UInt256 obsoleteTimestamp = transaction.Timestamp;
        transaction.Timestamp += UInt256.One;
        columnsDb.ResetWriteBatchTracking();

        ((IAtomicBlobTxStorage)blobTxStorage).Replace(transaction, [obsoleteTimestamp]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(columnsDb.StartedWriteBatchCount, Is.EqualTo(1));
            Assert.That(blobTxStorage.TryGet(
                transaction.Hash,
                transaction.SenderAddress!,
                obsoleteTimestamp,
                out _), Is.False);
            Assert.That(blobTxStorage.TryGet(
                transaction.Hash,
                transaction.SenderAddress!,
                transaction.Timestamp,
                out _), Is.True);
            Assert.That(CountLightTransactions(blobTxStorage), Is.EqualTo(1));
        }
    }

    [Test]
    public void Replace_should_not_commit_partial_batch_when_column_write_fails()
    {
        TrackingColumnsDb columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb);
        MempoolTransaction transaction = CreateBlobTransaction();
        blobTxStorage.Add(transaction);
        UInt256 originalTimestamp = transaction.Timestamp;
        transaction.Timestamp += UInt256.One;
        columnsDb.FailNextLightColumnWrite = true;

        Assert.That(
            () => ((IAtomicBlobTxStorage)blobTxStorage).Replace(transaction, [originalTimestamp]),
            Throws.TypeOf<InvalidOperationException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blobTxStorage.TryGet(
                transaction.Hash,
                transaction.SenderAddress!,
                originalTimestamp,
                out _), Is.True);
            Assert.That(blobTxStorage.TryGet(
                transaction.Hash,
                transaction.SenderAddress!,
                transaction.Timestamp,
                out _), Is.False);
            Assert.That(blobTxStorage.TryGetWithoutBlobs(
                transaction.Hash,
                transaction.SenderAddress!,
                out _), Is.True);
            Assert.That(CountLightTransactions(blobTxStorage), Is.EqualTo(1));
        }
    }

    [Test]
    public void DeleteMany_should_not_commit_partial_batch_when_column_write_fails()
    {
        TrackingColumnsDb columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb);
        MempoolTransaction transaction = CreateBlobTransaction();
        blobTxStorage.Add(transaction);
        columnsDb.FailNextLightColumnWrite = true;

        Assert.That(
            () => ((IAtomicBlobTxStorage)blobTxStorage).DeleteMany(
                [new BlobTxDeleteKey(transaction.Hash!.ValueHash256, transaction.Timestamp)]),
            Throws.TypeOf<InvalidOperationException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blobTxStorage.TryGet(
                transaction.Hash,
                transaction.SenderAddress!,
                transaction.Timestamp,
                out _), Is.True);
            Assert.That(blobTxStorage.TryGetWithoutBlobs(
                transaction.Hash,
                transaction.SenderAddress!,
                out _), Is.True);
            Assert.That(CountLightTransactions(blobTxStorage), Is.EqualTo(1));
        }
    }

    private static int CountLightTransactions(BlobTxStorage storage)
    {
        int count = 0;
        foreach (MempoolTransaction _ in storage.GetAll())
        {
            count++;
        }

        return count;
    }

    [Test]
    public void TryGetMany_should_handle_all_missing_keys()
    {
        BlobTxStorage blobTxStorage = new();

        TxLookupKey[] keys =
        [
            new TxLookupKey(TestItem.KeccakA, TestItem.AddressA, UInt256.One),
            new TxLookupKey(TestItem.KeccakB, TestItem.AddressB, UInt256.One),
        ];

        MempoolTransaction?[] results = new MempoolTransaction[2];
        int found = blobTxStorage.TryGetMany(keys, 2, results);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.EqualTo(0));
            Assert.That(results[0], Is.Null);
            Assert.That(results[1], Is.Null);
        }
    }

    /// <remarks>
    /// Each case pins the exception of the decode failure mode it exercises. Light records are read without the checks
    /// of the canonical form, so a non-canonical scalar is not one of them.
    /// </remarks>
    private static IEnumerable<TestCaseData> CorruptLightTxRecords()
    {
        yield return new TestCaseData((Func<byte[], byte[]>)(valid => valid[..2]), typeof(RlpReaderException))
            .SetName("GetAll_skips_unreadable_record(truncated)");
        yield return new TestCaseData((Func<byte[], byte[]>)(_ => []), typeof(RlpReaderException))
            .SetName("GetAll_skips_unreadable_record(empty)");
        yield return new TestCaseData((Func<byte[], byte[]>)(_ => [0xff, 0xff, 0xff, 0xff]), typeof(RlpReaderException))
            .SetName("GetAll_skips_unreadable_record(garbage)");
        // A record written by a newer version carrying one optional field beyond this build's set: every record
        // fails after a downgrade. Two elements, since EIP-8141 records already read one more than a blob record.
        yield return new TestCaseData((Func<byte[], byte[]>)(valid => [.. valid, 0x01, 0x01]), typeof(RlpReaderException))
            .SetName("GetAll_skips_unreadable_record(extra_optional_field)");
    }

    [TestCaseSource(nameof(CorruptLightTxRecords))]
    public void GetAll_should_skip_unreadable_records_and_warn_once(Func<byte[], byte[]> corrupt, Type expectedDecodeException)
    {
        InterfaceLogger iLogger = Substitute.For<InterfaceLogger>();
        iLogger.IsWarn.Returns(true);

        MemColumnsDb<BlobTxsColumns> columnsDb = new();
        BlobTxStorage blobTxStorage = new(columnsDb, new OneLoggerLogManager(new ILogger(iLogger)));
        MempoolTransaction[] txs = [CreateBlobTransaction(TestItem.PrivateKeyA), CreateBlobTransaction(TestItem.PrivateKeyB)];

        byte[] corruptRecord = corrupt(LightTxDecoder.Encode(txs[0]));
        Exception decodeFailure = Assert.Catch(expectedDecodeException, () => LightTxDecoder.Decode(corruptRecord),
            "case no longer exercises the decode failure mode it is meant to cover")!;

        blobTxStorage.Add(txs[0]);
        columnsDb.GetColumnDb(BlobTxsColumns.LightBlobTxs).Set(TestItem.KeccakA, corruptRecord);
        blobTxStorage.Add(txs[1]);

        MempoolTransaction[] restored = blobTxStorage.GetAll().ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored.Select(static tx => tx.Hash), Is.EquivalentTo(txs.Select(static tx => tx.Hash)));
            iLogger.Received(1).Warn(Arg.Is<string>(message =>
                message.Contains("Skipped 1 of 3 ") && message.Contains($"{decodeFailure.GetType().Name}: {decodeFailure.Message}")));
        }
    }

    private static MempoolTransaction CreateBlobTransaction() => CreateBlobTransaction(TestItem.PrivateKeyA);

    private static MempoolTransaction[] CreateBlobTransactions(int count)
    {
        MempoolTransaction[] transactions = new MempoolTransaction[count];
        for (int i = 0; i < count; i++)
        {
            transactions[i] = CreateBlobTransaction(TestItem.PrivateKeys[i], i);
        }

        return transactions;
    }

    private static MempoolTransaction[] CreateV1BlobTransactions(int count)
    {
        MempoolTransaction[] transactions = CreateBlobTransactions(count);
        BlobCellMask cellMask = BlobCellMask.FromIndices([1, 3]);
        for (int i = 0; i < transactions.Length; i++)
        {
            transactions[i] = transactions[i] with
            {
                NetworkWrapper = transactions[i].NetworkWrapper! with
                {
                    Blobs = [],
                    Version = ProofVersion.V1,
                    CellMask = cellMask,
                    Cells = [[(byte)(i + 1)], [(byte)(i + 2)]]
                }
            };
        }

        return transactions;
    }

    private static void AssertNetworkWrappersEqual(MempoolTransaction[] expected, MempoolTransaction[] actual)
    {
        Assert.That(actual, Has.Length.EqualTo(expected.Length));
        for (int i = 0; i < expected.Length; i++)
        {
            ShardBlobNetworkWrapper expectedWrapper = expected[i].NetworkWrapper!;
            ShardBlobNetworkWrapper actualWrapper = actual[i].NetworkWrapper!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actualWrapper.Blobs, Is.EqualTo(expectedWrapper.Blobs));
                Assert.That(actualWrapper.Commitments, Is.EqualTo(expectedWrapper.Commitments));
                Assert.That(actualWrapper.Proofs, Is.EqualTo(expectedWrapper.Proofs));
                Assert.That(actualWrapper.Version, Is.EqualTo(expectedWrapper.Version));
                Assert.That(actualWrapper.CellMask, Is.EqualTo(expectedWrapper.CellMask));
                Assert.That(actualWrapper.Cells, Is.EqualTo(expectedWrapper.Cells));
            }
        }
    }

    private static MempoolTransaction CreateBlobTransaction(PrivateKey signer, int nonce = 0, int blobCount = 1, IReleaseSpec? spec = null) => Build.A.Transaction
        .WithShardBlobTxTypeAndFields(blobCount, spec: spec)
        .WithNonce(nonce)
        .WithMaxFeePerGas(1.GWei)
        .WithMaxPriorityFeePerGas(1.GWei)
        .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Mainnet), signer).MempoolTestObject;

    private static IContainer CreateStorageContainer(IColumnsDb<BlobTxsColumns> db) =>
        new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton(db)
            .Build();

    private sealed class TrackingColumnsDb : IColumnsDb<BlobTxsColumns>
    {
        private readonly MemColumnsDb<BlobTxsColumns> _inner = new();
        private readonly Dictionary<BlobTxsColumns, IDb> _columnDbs = [];

        public int StartedWriteBatchCount { get; private set; }
        public bool FailNextLightColumnWrite { get; set; }
        public int? FailProcessedWriteAfter { get; set; }
        public (ManualResetEventSlim Started, ManualResetEventSlim Release)? ProcessedWriteGate { get; set; }
        public int ActiveSpans => _columnDbs.Values.Cast<DirectWriteRejectingDb>().Sum(static db => db.ActiveSpans);
        public IEnumerable<BlobTxsColumns> ColumnKeys => _inner.ColumnKeys;

        public IDb GetColumnDb(BlobTxsColumns key)
        {
            if (!_columnDbs.TryGetValue(key, out IDb? db))
            {
                db = new DirectWriteRejectingDb(_inner.GetColumnDb(key), key);
                _columnDbs.Add(key, db);
            }

            return db;
        }

        public IColumnsWriteBatch<BlobTxsColumns> StartWriteBatch()
        {
            StartedWriteBatchCount++;
            return new TrackingColumnsWriteBatch(_inner.StartWriteBatch(), this);
        }

        public void ResetWriteBatchTracking() => StartedWriteBatchCount = 0;

        public IColumnDbSnapshot<BlobTxsColumns> CreateSnapshot() => _inner.CreateSnapshot();

        public void Flush(bool onlyWal = false) => _inner.Flush(onlyWal);

        public void Dispose() => _inner.Dispose();
    }

    private sealed class TrackingColumnsWriteBatch(
        IColumnsWriteBatch<BlobTxsColumns> inner,
        TrackingColumnsDb owner) : IColumnsWriteBatch<BlobTxsColumns>
    {
        public IWriteBatch GetColumnBatch(BlobTxsColumns key)
        {
            IWriteBatch batch = inner.GetColumnBatch(key);
            if (key == BlobTxsColumns.LightBlobTxs && owner.FailNextLightColumnWrite)
            {
                owner.FailNextLightColumnWrite = false;
                return new FailingWriteBatch(batch);
            }
            if (key == BlobTxsColumns.ProcessedTxs && owner.ProcessedWriteGate is { } gate)
            {
                owner.ProcessedWriteGate = null;
                return new GatedWriteBatch(batch, gate.Started, gate.Release);
            }
            if (key == BlobTxsColumns.ProcessedTxs && owner.FailProcessedWriteAfter is { } successfulWrites)
            {
                owner.FailProcessedWriteAfter = null;
                return new FailingWriteBatch(batch, successfulWrites);
            }

            return batch;
        }

        public void Clear() => inner.Clear();

        public void Dispose() => inner.Dispose();
    }

    private sealed class GatedWriteBatch(IWriteBatch inner, ManualResetEventSlim started, ManualResetEventSlim release) : IWriteBatch
    {
        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            started.Set();
            release.Wait();
            inner.Set(key, value, flags);
        }

        public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
            inner.Merge(key, value, flags);

        public void Clear() => inner.Clear();

        public void Dispose() { }
    }

    private sealed class FailingWriteBatch(IWriteBatch inner, int successfulWrites = 0) : IWriteBatch
    {
        private int _writes;

        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (_writes++ == successfulWrites) throw new InvalidOperationException("Simulated column write failure.");
            inner.Set(key, value, flags);
        }

        public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
            inner.Merge(key, value, flags);

        public void Clear() => inner.Clear();

        public void Dispose() { }
    }

    private sealed class DirectWriteRejectingDb(IDb inner, BlobTxsColumns column) : IDb
    {
        public string Name => inner.Name;
        public int ActiveSpans { get; private set; }

        public byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => inner.Get(key, flags);

        public Span<byte> GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            Span<byte> value = inner.GetSpan(key, flags);
            if (!value.IsEmpty) ActiveSpans++;
            return value;
        }

        public void DangerousReleaseMemory(in ReadOnlySpan<byte> value)
        {
            if (!value.IsEmpty) ActiveSpans--;
            inner.DangerousReleaseMemory(value);
        }

        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (column == BlobTxsColumns.LightBlobTxs
                || column == BlobTxsColumns.FullBlobTxs && key.Length == 64)
            {
                throw new InvalidOperationException("Full and light blob transaction writes must use a columns batch.");
            }

            inner.Set(key, value, flags);
        }

        public IEnumerable<KeyValuePair<byte[], byte[]>> GetAll(bool ordered = false) => inner.GetAll(ordered);

        public IEnumerable<byte[]> GetAllKeys(bool ordered = false) => inner.GetAllKeys(ordered);

        public IEnumerable<byte[]> GetAllValues(bool ordered = false) => inner.GetAllValues(ordered);

        public IWriteBatch StartWriteBatch() =>
            throw new InvalidOperationException("Blob transaction writes must use a columns batch.");

        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);

        public void Dispose() { }
    }
}
