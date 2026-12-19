// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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

    [Test]
    public void Leaves_are_ingested_and_the_latest_write_wins()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapLeafIngestion ingestion = new(db, enabled: true, SmallBucketBytes, LimboLogs.Instance);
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
        SnapLeafIngestion ingestion = new(db, enabled: true, SnapLeafIngestion.BucketBytes, LimboLogs.Instance);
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
            SnapLeafIngestion ingestion = new(db, enabled: true, SnapLeafIngestion.BucketBytes, LimboLogs.Instance);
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
            SnapLeafIngestion ingestion = new(db, enabled: true, SnapLeafIngestion.BucketBytes, LimboLogs.Instance);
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
        SnapLeafIngestion ingestion = new(db, enabled: true, SnapLeafIngestion.BucketBytes, LimboLogs.Instance);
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
