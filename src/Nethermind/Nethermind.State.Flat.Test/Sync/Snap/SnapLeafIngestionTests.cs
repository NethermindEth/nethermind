// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.IO;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.State.Flat.Test.Sync.Snap;

[TestFixture]
public class SnapLeafIngestionTests
{
    // Small enough that a few hundred accounts fill several files per bucket.
    private const long SmallBucketBytes = 4096;
    private const int AccountCount = 600;
    // Small enough that as many nodes fill a few files per bucket.
    private const long SmallNodeBucketBytes = 1024;

    [Test]
    public void Leaves_are_ingested_and_the_latest_write_wins()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapLeafIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SmallBucketBytes, LimboLogs.Instance);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapLeafIngestion: ingestion);

        ingestion.Begin();
        WriteAccounts(persistence, 0, AccountCount, nonce: 1);
        WriteSlots(persistence, Path(0), 3, value: 7);
        WriteAccounts(persistence, 0, 1, nonce: 2);
        WriteSlots(persistence, Path(0), 1, value: 9);
        ingestion.End();

        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ingestion.IngestedFiles, Is.GreaterThan(SnapLeafIngestion.BucketCount));
            Assert.That(Nonce(reader, 0), Is.EqualTo((UInt256)2));
            Assert.That(Nonce(reader, AccountCount - 1), Is.EqualTo((UInt256)1));
            Assert.That(Slot(reader, Path(0), 0), Is.EqualTo((UInt256)9));
            Assert.That(Slot(reader, Path(0), 2), Is.EqualTo((UInt256)7));
            Assert.That(Directory.GetFiles(((ISstIngestible)db.GetColumnDb(FlatDbColumns.Account)).IngestStagingDir), Is.Empty);
            Assert.That(ingestion.IsActive, Is.False);
        }
    }

    [Test]
    public void Buffered_leaves_are_visible_only_after_a_drain()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapLeafIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SnapLeafIngestion.BucketBytes, LimboLogs.Instance);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapLeafIngestion: ingestion);

        ingestion.Begin();
        WriteAccounts(persistence, 0, 1, nonce: 1);
        using (IPersistence.IPersistenceReader reader = persistence.CreateReader())
            Assert.That(reader.GetAccountRaw(Path(0)), Is.Null);

        ingestion.Drain();
        using (IPersistence.IPersistenceReader reader = persistence.CreateReader())
            Assert.That(Nonce(reader, 0), Is.EqualTo((UInt256)1));
    }

    [Test]
    public void Restart_keeps_ingested_leaves_drops_buffered_ones_and_sweeps_staged_files()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        string stagingDir;
        using (IColumnsDb<FlatDbColumns> db = Open(directory.Path))
        {
            SnapLeafIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SnapLeafIngestion.BucketBytes, LimboLogs.Instance);
            RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapLeafIngestion: ingestion);
            ingestion.Begin();
            WriteAccounts(persistence, 0, 1, nonce: 1);
            ingestion.Drain();
            WriteAccounts(persistence, 1, 1, nonce: 1);

            // A crash between staging a file and ingesting it leaves the file behind.
            stagingDir = ((ISstIngestible)db.GetColumnDb(FlatDbColumns.Account)).IngestStagingDir;
            Directory.CreateDirectory(stagingDir);
            File.WriteAllBytes(System.IO.Path.Combine(stagingDir, "Account_0.sst"), [1, 2, 3]);
            // No End: the process dies with the second account still buffered.
        }

        using (IColumnsDb<FlatDbColumns> db = Open(directory.Path))
        {
            SnapLeafIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SnapLeafIngestion.BucketBytes, LimboLogs.Instance);
            RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapLeafIngestion: ingestion);
            ingestion.Begin();

            using IPersistence.IPersistenceReader reader = persistence.CreateReader();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.GetFiles(stagingDir), Is.Empty);
                Assert.That(Nonce(reader, 0), Is.EqualTo((UInt256)1));
                Assert.That(reader.GetAccountRaw(Path(1)), Is.Null);
            }
        }
    }

    [Test]
    public void Snap_trie_factory_ingests_between_initialize_and_finalize([Values] bool doubleWriteCheck)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapLeafIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SnapLeafIngestion.BucketBytes, LimboLogs.Instance);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapLeafIngestion: ingestion);
        ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
        syncConfig.EnableSnapDoubleWriteCheck.Returns(doubleWriteCheck);
        FlatSnapTrieFactory factory = new(persistence, Substitute.For<IPersistenceManager>(), db, new MemDb(), syncConfig, LimboLogs.Instance, leafIngestion: ingestion);

        factory.EnsureInitialize();
        bool wasActive = ingestion.IsActive;
        WriteAccounts(persistence, 0, 1, nonce: 1);
        factory.FinalizeSync();

        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wasActive, Is.EqualTo(!doubleWriteCheck));
            Assert.That(ingestion.IsActive, Is.False);
            Assert.That(Nonce(reader, 0), Is.EqualTo((UInt256)1));
        }
    }

    [Test]
    public void Trie_nodes_are_ingested_readable_while_buffered_and_the_latest_write_wins()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        (SnapLeafIngestion ingestion, RocksDbPersistence persistence) = CreateNodeIngestion(db, SmallNodeBucketBytes);

        ingestion.Begin();
        WriteNodes(persistence, 0, AccountCount, version: 1);
        WriteNodes(persistence, 0, 1, version: 2);
        AssertNodes(persistence, AccountCount, latestOfFirst: 2);
        ingestion.End();

        AssertNodes(persistence, AccountCount, latestOfFirst: 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ingestion.IngestedFiles, Is.GreaterThan(2 * SnapLeafIngestion.BucketCount));
            Assert.That(Directory.GetFiles(((ISstIngestible)db.GetColumnDb(FlatDbColumns.StateNodes)).IngestStagingDir), Is.Empty);
        }
    }

    [Test]
    public void A_delete_after_a_buffered_put_wins([Values] bool putIngestedFirst)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        (SnapLeafIngestion ingestion, RocksDbPersistence persistence) = CreateNodeIngestion(db, SnapLeafIngestion.BucketBytes);

        ingestion.Begin();
        WriteNodes(persistence, 0, 2, version: 1);
        if (putIngestedFirst) ingestion.Drain();
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            // A null span deletes the node.
            batch.SetStateTrieNode(StatePath(0), default);
            batch.SetStorageTrieNode(Path(0), StoragePath(0), default);
        }

        AssertDeletedFirstNode(persistence);
        ingestion.End();
        AssertDeletedFirstNode(persistence);

        static void AssertDeletedFirstNode(IPersistence persistence)
        {
            using IPersistence.IPersistenceReader reader = persistence.CreateReader();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(StateNode(reader, 0), Is.Null);
                Assert.That(StorageNode(reader, 0), Is.Null);
                Assert.That(StateNode(reader, 1), Is.EqualTo(Node(1, 1)));
                Assert.That(StorageNode(reader, 1), Is.EqualTo(Node(1, 1)));
            }
        }
    }

    [Test]
    public void Restart_keeps_ingested_trie_nodes_and_drops_buffered_ones()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using (IColumnsDb<FlatDbColumns> db = Open(directory.Path))
        {
            (SnapLeafIngestion ingestion, RocksDbPersistence persistence) = CreateNodeIngestion(db, SnapLeafIngestion.BucketBytes);
            ingestion.Begin();
            WriteNodes(persistence, 0, 1, version: 1);
            ingestion.Drain();
            WriteNodes(persistence, 1, 1, version: 1);
            // No End: the process dies with the second node still buffered.
        }

        using (IColumnsDb<FlatDbColumns> db = Open(directory.Path))
        {
            (SnapLeafIngestion ingestion, RocksDbPersistence persistence) = CreateNodeIngestion(db, SnapLeafIngestion.BucketBytes);
            ingestion.Begin();
            WriteNodes(persistence, 2, 1, version: 1);

            using IPersistence.IPersistenceReader reader = persistence.CreateReader();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(StateNode(reader, 0), Is.EqualTo(Node(0, 1)));
                Assert.That(StorageNode(reader, 0), Is.EqualTo(Node(0, 1)));
                Assert.That(StateNode(reader, 1), Is.Null);
                Assert.That(StorageNode(reader, 1), Is.Null);
                Assert.That(StateNode(reader, 2), Is.EqualTo(Node(2, 1)));
            }

            ingestion.End();
        }
    }

    [Test]
    public void Range_deletes_of_ingested_trie_node_columns_throw()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        (SnapLeafIngestion ingestion, RocksDbPersistence persistence) = CreateNodeIngestion(db, SnapLeafIngestion.BucketBytes);

        ingestion.Begin();
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
            Assert.Throws<InvalidOperationException>(() => batch.DeleteStorageTrieNodeRange(Path(0), ValueKeccak.Zero, ValueKeccak.MaxValue));
        ingestion.End();
    }

    [Test]
    public void Ascending_writes_skip_the_sort([Values] bool ascending, [Values] bool indexed)
    {
        const int count = 100;
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        IDb column = db.GetColumnDb(FlatDbColumns.StorageNodes);

        using (ISstIngestWriteBatch batch = ((ISstIngestible)column).StartSstIngestBatch(indexed))
        {
            for (int i = 0; i < count; i++)
            {
                int index = ascending ? i : count - 1 - i;
                batch.PutSpan(Key(index), [(byte)index]);
            }

            // Out of order, a rewrite of an earlier key; the latest write wins.
            if (!ascending) batch.PutSpan(Key(0), [byte.MaxValue]);

            batch.SealToStagedFiles();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(batch.SealStats.WasPresorted, Is.EqualTo(ascending));
                Assert.That(batch.SealStats.Entries, Is.EqualTo(count));
            }

            Assert.That(batch.IngestStagedFiles(), Has.All.InRange(0, 6), "the level each file landed in");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(column.Get(Key(0)), Is.EqualTo(new[] { ascending ? (byte)0 : byte.MaxValue }));
            Assert.That(column.Get(Key(count - 1)), Is.EqualTo(new[] { (byte)(count - 1) }));
        }

        static byte[] Key(int index)
        {
            byte[] key = new byte[28];
            BinaryPrimitives.WriteInt32BigEndian(key.AsSpan(8), index);
            return key;
        }
    }

    [Test]
    public void Split_batches_write_disjoint_files_at_account_boundaries([Values] bool compress)
    {
        // Account 1 holds more than 256 KiB, so it gets a file of its own between the files of accounts 0 and 2.
        int[] slotsPerAccount = [10, 4000, 10];
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        IDb column = db.GetColumnDb(FlatDbColumns.Storage);

        using (ISstIngestWriteBatch batch = ((ISstIngestible)column).StartSstIngestBatch(splitPrefixLength: 4, compress: compress))
        {
            for (int slot = 0; slot < slotsPerAccount[1]; slot++)
            {
                foreach (int account in (int[])[2, 0, 1])
                {
                    if (slot < slotsPerAccount[account]) batch.PutSpan(Key(account, slot), Value(account, slot));
                }
            }

            batch.SealToStagedFiles();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(batch.SealStats.Files, Is.EqualTo(3));
                Assert.That(batch.IngestStagedFiles(), Has.None.EqualTo(0), "disjoint files land below level 0");
            }
        }

        using (Assert.EnterMultipleScope())
        {
            for (int account = 0; account < slotsPerAccount.Length; account++)
                Assert.That(column.Get(Key(account, slotsPerAccount[account] - 1)), Is.EqualTo(Value(account, slotsPerAccount[account] - 1)));
        }

        static byte[] Key(int account, int slot)
        {
            byte[] key = new byte[52];
            BinaryPrimitives.WriteInt32BigEndian(key, account);
            BinaryPrimitives.WriteInt32BigEndian(key.AsSpan(4), slot);
            return key;
        }

        static byte[] Value(int account, int slot) => Keccak.Compute(Key(account, slot)).BytesToArray();
    }

    private static (SnapLeafIngestion, RocksDbPersistence) CreateNodeIngestion(IColumnsDb<FlatDbColumns> db, long bucketBytes)
    {
        SnapLeafIngestion ingestion = new(db, ingestLeaves: false, ingestTrieNodes: true, bucketBytes, LimboLogs.Instance);
        return (ingestion, new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapLeafIngestion: ingestion));
    }

    // Paths of 8 nibbles are stored in the StateNodes and StorageNodes columns.
    private static TreePath StatePath(int index) => new(Path(index), 8);

    private static TreePath StoragePath(int index) => new(Path(index + 1), 8);

    private static byte[] Node(int index, byte version) => [version, .. BitConverter.GetBytes(index)];

    private static void WriteNodes(IPersistence persistence, int first, int count, byte version)
    {
        for (int start = first; start < first + count; start += 50)
        {
            using IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
            for (int i = start; i < Math.Min(start + 50, first + count); i++)
            {
                batch.SetStateTrieNode(StatePath(i), Node(i, version));
                batch.SetStorageTrieNode(Path(i), StoragePath(i), Node(i, version));
            }
        }
    }

    private static void AssertNodes(IPersistence persistence, int count, byte latestOfFirst)
    {
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(StateNode(reader, 0), Is.EqualTo(Node(0, latestOfFirst)));
            Assert.That(StorageNode(reader, 0), Is.EqualTo(Node(0, latestOfFirst)));
            for (int i = 1; i < count; i++)
            {
                Assert.That(StateNode(reader, i), Is.EqualTo(Node(i, 1)));
                Assert.That(StorageNode(reader, i), Is.EqualTo(Node(i, 1)));
            }
        }
    }

    private static byte[]? StateNode(IPersistence.IPersistenceReader reader, int index)
    {
        byte[]? rlp = null;
        reader.TryLoadStateRlp(StatePath(index), ReadFlags.None, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref rlp));
        return rlp;
    }

    private static byte[]? StorageNode(IPersistence.IPersistenceReader reader, int index)
    {
        byte[]? rlp = null;
        reader.TryLoadStorageRlp(Path(index).ToCommitment(), StoragePath(index), ReadFlags.None, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref rlp));
        return rlp;
    }

    private static IColumnsDb<FlatDbColumns> Open(string path)
    {
        DbConfig dbConfig = new();
        return new RocksDbFactory(
                new RocksDbConfigFactory(dbConfig, new PruningConfig(), new TestHardwareInfo(), LimboLogs.Instance, validateConfig: false),
                dbConfig, new HyperClockCacheWrapper(), new RealFileSystem(), LimboLogs.Instance, path)
            .CreateColumnsDb<FlatDbColumns>(new DbSettings("Flat", path));
    }

    private static ValueHash256 Path(int index) => Keccak.Compute(BitConverter.GetBytes(index)).ValueHash256;

    private static void WriteAccounts(IPersistence persistence, int first, int count, ulong nonce)
    {
        // A batch per few accounts, as snap sync commits one per response.
        for (int start = first; start < first + count; start += 50)
        {
            using IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
            for (int i = start; i < Math.Min(start + 50, first + count); i++)
                batch.SetAccountRaw(Path(i), new AccountStruct(nonce, 100));
        }
    }

    private static void WriteSlots(IPersistence persistence, in ValueHash256 account, int count, ulong value)
    {
        using IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        for (int i = 0; i < count; i++)
            batch.SetStorageRawEncoded(account, Path(i), Rlp.Encode(new UInt256(value)));
    }

    private static UInt256 Nonce(IPersistence.IPersistenceReader reader, int index) =>
        AccountDecoder.Slim.Decode(reader.GetAccountRaw(Path(index)))!.Nonce;

    private static UInt256 Slot(IPersistence.IPersistenceReader reader, in ValueHash256 account, int index)
    {
        UInt256 value = default;
        Assert.That(reader.TryGetStorageRaw(account, Path(index), ref value), Is.True);
        return value;
    }
}
