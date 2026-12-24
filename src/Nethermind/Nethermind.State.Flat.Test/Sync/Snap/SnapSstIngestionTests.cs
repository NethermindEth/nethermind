// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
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
using Nethermind.Synchronization.SnapSync;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.State.Flat.Test.Sync.Snap;

[TestFixture]
public class SnapSstIngestionTests
{
    // Small enough that a few hundred accounts fill several files per bucket.
    private const long SmallBucketBytes = 4096;
    private const int AccountCount = 600;
    // Small enough that as many nodes fill a few files per bucket.
    private const long SmallNodeBucketBytes = 1024;
    // Enough ranges that the few accounts of a small bucket fall in several.
    private const int SmallAccountRangeBits = 12;

    [Test]
    public void Leaves_are_ingested_and_the_latest_write_wins([Values] bool splitFiles)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapSstIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SmallBucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance,
            splitFiles ? SmallAccountRangeBits : 0);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion);

        ingestion.Begin();
        WriteAccounts(persistence, 0, AccountCount, nonce: 1);
        WriteSlots(persistence, Path(0), 3, value: 7);
        WriteSlots(persistence, Path(1), 30, value: 7);
        WriteAccounts(persistence, 0, 1, nonce: 2);
        WriteSlots(persistence, Path(0), 1, value: 9);
        ingestion.End();

        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ingestion.IngestedFiles, Is.GreaterThan(SnapSstIngestion.BucketCount));
            Assert.That(Nonce(reader, 0), Is.EqualTo((UInt256)2));
            Assert.That(Nonce(reader, AccountCount - 1), Is.EqualTo((UInt256)1));
            Assert.That(Slot(reader, Path(0), 0), Is.EqualTo((UInt256)9));
            Assert.That(Slot(reader, Path(0), 2), Is.EqualTo((UInt256)7));
            Assert.That(Slot(reader, Path(1), 29), Is.EqualTo((UInt256)7));
            Assert.That(Directory.GetFiles(StagingDir(db)), Is.Empty);
            Assert.That(ingestion.IsActive, Is.False);
        }
    }

    /// <summary>
    /// A snap sync reader sees no leaf at a key a buffered write may replace, rather than the older ingested value, so a
    /// boundary check never stores a node over a leaf value that a newer write changes; other keys read as ingested,
    /// also when ingested after the reader was created.
    /// </summary>
    [Test]
    public void Sync_readers_see_no_leaf_that_a_buffered_write_may_replace()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapSstIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SnapSstIngestion.BucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion);
        // An account in another bucket, so no buffered write is near it.
        int other = Enumerable.Range(1, 100).First(i => Path(i).Bytes[0] >> 4 != Path(0).Bytes[0] >> 4);

        ingestion.Begin();
        WriteAccounts(persistence, 0, 1, nonce: 1);
        WriteSlots(persistence, Path(0), 1, value: 1);
        ingestion.Drain();
        WriteAccounts(persistence, 0, 1, nonce: 2);
        WriteSlots(persistence, Path(0), 1, value: 2);

        using (IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync))
        {
            WriteAccounts(persistence, other, 1, nonce: 1);
            ingestion.Drain();
            WriteAccounts(persistence, 0, 1, nonce: 3);
            WriteSlots(persistence, Path(0), 1, value: 3);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reader.GetAccountRaw(Path(0)), Is.Null);
                Assert.That(CountAccounts(reader, Path(0)), Is.Zero);
                Assert.That(CountSlots(reader, Path(0)), Is.Zero);
                Assert.That(Nonce(reader, other), Is.EqualTo((UInt256)1));
                Assert.That(CountAccounts(reader, Path(other)), Is.EqualTo(1));
            }
        }

        ingestion.Drain();
        using (IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync))
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Nonce(reader, 0), Is.EqualTo((UInt256)3));
                Assert.That(Slot(reader, Path(0), 0), Is.EqualTo((UInt256)3));
                Assert.That(CountSlots(reader, Path(0)), Is.EqualTo(1));
            }
        }

        ingestion.End();

        static int CountAccounts(IPersistence.IPersistenceReader reader, in ValueHash256 account)
        {
            // Account keys are the first 20 bytes of the path, so the range ends past that prefix.
            ValueHash256 end = account;
            for (int i = 19; i >= 0 && ++end.BytesAsSpan[i] == 0; i--) { }
            using IPersistence.IFlatIterator iterator = reader.CreateAccountIterator(account, end);
            int count = 0;
            while (iterator.MoveNext()) count++;
            return count;
        }

        static int CountSlots(IPersistence.IPersistenceReader reader, in ValueHash256 account)
        {
            using IPersistence.IFlatIterator iterator = reader.CreateStorageIterator(account, ValueKeccak.Zero, ValueKeccak.MaxValue);
            int count = 0;
            while (iterator.MoveNext()) count++;
            return count;
        }
    }

    /// <summary>
    /// The sweep deletes only the files snap sync staged, also with ingestion off on the next run, and leaves the files
    /// another consumer staged.
    /// </summary>
    [Test]
    public void Restart_keeps_ingested_leaves_drops_buffered_ones_and_sweeps_staged_files([Values] bool ingestOnRestart)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        string stagingDir;
        string otherConsumerFile;
        using (IColumnsDb<FlatDbColumns> db = Open(directory.Path))
        {
            SnapSstIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SnapSstIngestion.BucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
            RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion);
            ingestion.Begin();
            WriteAccounts(persistence, 0, 1, nonce: 1);
            ingestion.Drain();
            WriteAccounts(persistence, 1, 1, nonce: 1);

            // A crash between staging a file and ingesting it leaves the file behind.
            stagingDir = StagingDir(db);
            Directory.CreateDirectory(stagingDir);
            File.WriteAllBytes(System.IO.Path.Combine(stagingDir, "Account_0.sst"), [1, 2, 3]);
            string otherConsumerDir = System.IO.Path.Combine(((ISstIngestible)db.GetColumnDb(FlatDbColumns.Account)).IngestStagingDir, "other");
            Directory.CreateDirectory(otherConsumerDir);
            otherConsumerFile = System.IO.Path.Combine(otherConsumerDir, "Account_0.sst");
            File.WriteAllBytes(otherConsumerFile, [1, 2, 3]);
            // No End: the process dies with the second account still buffered.
        }

        using (IColumnsDb<FlatDbColumns> db = Open(directory.Path))
        {
            SnapSstIngestion ingestion = new(db, ingestLeaves: ingestOnRestart, ingestTrieNodes: false, SnapSstIngestion.BucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
            RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion);
            ingestion.Begin();

            using IPersistence.IPersistenceReader reader = persistence.CreateReader();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.GetFiles(stagingDir), Is.Empty);
                Assert.That(File.Exists(otherConsumerFile), Is.True);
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
        SnapSstIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SnapSstIngestion.BucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion);
        ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
        syncConfig.EnableSnapDoubleWriteCheck.Returns(doubleWriteCheck);
        FlatSnapTrieFactory factory = new(persistence, Substitute.For<IPersistenceManager>(), db, new MemDb(), syncConfig, ingestion, LimboLogs.Instance);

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
    public void Trie_nodes_are_ingested_readable_while_buffered_and_the_latest_write_wins([Values] bool splitFiles)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        (SnapSstIngestion ingestion, RocksDbPersistence persistence) = CreateNodeIngestion(db, SmallNodeBucketBytes, splitFiles);

        ingestion.Begin();
        WriteNodes(persistence, 0, AccountCount, version: 1);
        WriteNodes(persistence, 0, 1, version: 2);
        AssertNodes(persistence, AccountCount, latestOfFirst: 2);
        ingestion.End();

        AssertNodes(persistence, AccountCount, latestOfFirst: 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ingestion.IngestedFiles, Is.GreaterThan(2 * SnapSstIngestion.BucketCount));
            Assert.That(Directory.GetFiles(StagingDir(db)), Is.Empty);
        }
    }

    [Test]
    public void A_delete_after_a_buffered_put_wins([Values] bool putIngestedFirst)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        (SnapSstIngestion ingestion, RocksDbPersistence persistence) = CreateNodeIngestion(db, SnapSstIngestion.BucketBytes);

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
            using IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync);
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
            (SnapSstIngestion ingestion, RocksDbPersistence persistence) = CreateNodeIngestion(db, SnapSstIngestion.BucketBytes);
            ingestion.Begin();
            WriteNodes(persistence, 0, 1, version: 1);
            ingestion.Drain();
            WriteNodes(persistence, 1, 1, version: 1);
            // No End: the process dies with the second node still buffered.
        }

        using (IColumnsDb<FlatDbColumns> db = Open(directory.Path))
        {
            (SnapSstIngestion ingestion, RocksDbPersistence persistence) = CreateNodeIngestion(db, SnapSstIngestion.BucketBytes);
            ingestion.Begin();
            WriteNodes(persistence, 2, 1, version: 1);

            using IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync);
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

    /// <summary>A range delete of a write batch also deletes the keys still buffered in its range, whatever the batch kind.</summary>
    [Test]
    public void Range_deletes_delete_buffered_writes([Values] bool leaves, [Values] bool atomic)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapSstIngestion ingestion = new(db, ingestLeaves: leaves, ingestTrieNodes: !leaves, SnapSstIngestion.BucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion);

        ingestion.Begin();
        if (leaves)
        {
            WriteAccounts(persistence, 0, 2, nonce: 1);
            WriteSlots(persistence, Path(0), 2, value: 1);
        }
        else WriteNodes(persistence, 0, 2, version: 1);

        using (IPersistence.IWriteBatch batch = atomic
            ? persistence.CreateAtomicWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL)
            : persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            if (leaves)
            {
                batch.DeleteAccountRange(Path(0), Path(0));
                batch.DeleteStorageRange(Path(0), ValueKeccak.Zero, ValueKeccak.MaxValue);
            }
            else
            {
                // The subtree of the node at StatePath(0), the first eight nibbles of Path(0).
                ValueHash256 lower = Path(0);
                lower.BytesAsSpan[4..].Clear();
                ValueHash256 upper = lower;
                upper.BytesAsSpan[4..].Fill(0xff);
                batch.DeleteStateTrieNodeRange(lower, upper);
                batch.DeleteStorageTrieNodeRange(Path(0), ValueKeccak.Zero, ValueKeccak.MaxValue);
            }

            if (batch is IPersistence.IAtomicPersistenceBatch transaction) transaction.Commit();
        }

        ingestion.End();
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            if (leaves)
            {
                Assert.That(reader.GetAccountRaw(Path(0)), Is.Null);
                UInt256 value = default;
                Assert.That(reader.TryGetStorageRaw(Path(0), Path(0), ref value), Is.False);
                Assert.That(Nonce(reader, 1), Is.EqualTo((UInt256)1));
            }
            else
            {
                Assert.That(StateNode(reader, 0), Is.Null);
                Assert.That(StorageNode(reader, 0), Is.Null);
                Assert.That(StateNode(reader, 1), Is.EqualTo(Node(1, 1)));
                Assert.That(StorageNode(reader, 1), Is.EqualTo(Node(1, 1)));
            }
        }
    }

    /// <summary>
    /// A probe answers without ingesting: a range that may hold a buffered write is not empty. A range delete ingests
    /// only the buckets that may buffer a key of its range.
    /// </summary>
    [Test]
    public void Probes_ingest_nothing_and_range_deletes_ingest_only_what_their_range_may_hold([Values] bool fullAddressStorageKeys)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapSstIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: true, SnapSstIngestion.BucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
        FlatTrieLayout? layout = fullAddressStorageKeys ? new FlatTrieLayout(false, false) { FullAddressStorageKeys = true } : null;
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion, trieLayout: layout);
        ValueHash256 written = Path(0);
        // An account in the same bucket, so only the tracked keys tell the two apart.
        ValueHash256 other = Path(Enumerable.Range(1, 100).First(i => Path(i).Bytes[0] >> 4 == written.Bytes[0] >> 4));

        ingestion.Begin(fullAddressStorageKeys);
        WriteSlots(persistence, written, 3, value: 1);
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(batch.IsStorageRangeEmpty(written, ValueKeccak.Zero, ValueKeccak.MaxValue), Is.False);
                Assert.That(batch.IsStorageRangeEmpty(other, ValueKeccak.Zero, ValueKeccak.MaxValue), Is.True);
                Assert.That(ingestion.IngestedFiles, Is.Zero, "a probe ingests nothing");
            }

            batch.DeleteStorageRange(other, ValueKeccak.Zero, ValueKeccak.MaxValue);
            Assert.That(ingestion.IngestedFiles, Is.Zero, "a delete of a range with no buffered key ingests nothing");
            batch.DeleteStorageRange(written, ValueKeccak.Zero, ValueKeccak.MaxValue);
            Assert.That(ingestion.IngestedFiles, Is.EqualTo(1), "a delete of a range with a buffered key ingests its bucket");
        }

        ingestion.End();
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        UInt256 value = default;
        Assert.That(reader.TryGetStorageRaw(written, Path(0), ref value), Is.False);
    }

    [Test]
    public void An_atomic_batch_hands_its_writes_to_ingestion_only_when_it_commits()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapSstIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: true, SnapSstIngestion.BucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion);

        ingestion.Begin();
        foreach (bool commit in (bool[])[false, true])
        {
            int index = commit ? 1 : 0;
            using IPersistence.IAtomicPersistenceBatch batch = persistence.CreateAtomicWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
            batch.SetStorageRawEncoded(Path(index), Path(0), Rlp.Encode(new UInt256(7)));
            batch.SetStorageTrieNode(Path(index), StoragePath(index), Node(index, 1));
            if (commit) batch.Commit();
        }

        ingestion.End();
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        UInt256 value = default;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.TryGetStorageRaw(Path(0), Path(0), ref value), Is.False, "disposed without a commit");
            Assert.That(StorageNode(reader, 0), Is.Null, "disposed without a commit");
            Assert.That(Slot(reader, Path(1), 0), Is.EqualTo((UInt256)7));
            Assert.That(StorageNode(reader, 1), Is.EqualTo(Node(1, 1)));
        }
    }

    [Test]
    public void Range_reads_of_a_write_batch_see_buffered_leaves()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapSstIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SnapSstIngestion.BucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion);

        ingestion.Begin();
        WriteAccounts(persistence, 0, 1, nonce: 1);
        ISortedKeyValueStore reads = ingestion.ReadsOf(FlatDbColumns.Account, forWriteBatch: true)!;

        using (ISortedView view = reads.GetViewBetween([0], Enumerable.Repeat((byte)0xff, BaseFlatPersistence.AccountKeyLength + 1).ToArray()))
        {
            byte[]? first = view.MoveNext() ? view.CurrentKey.ToArray() : null;
            Assert.That(first, Is.EqualTo(Path(0).Bytes[..BaseFlatPersistence.AccountKeyLength].ToArray()));
        }

        ingestion.End();
    }

    [Test]
    public void A_failed_ingest_stops_the_node()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        IProcessExitSource processExitSource = Substitute.For<IProcessExitSource>();
        SnapSstIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SnapSstIngestion.BucketBytes, processExitSource, LimboLogs.Instance);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion);

        ingestion.Begin();
        // A file in place of the staging directory makes the ingest fail.
        File.WriteAllBytes(((ISstIngestible)db.GetColumnDb(FlatDbColumns.Account)).IngestStagingDir, []);
        WriteAccounts(persistence, 0, 1, nonce: 1);
        WriteAccounts(persistence, 1, 1, nonce: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<InvalidOperationException>(ingestion.Drain);
            Assert.Throws<InvalidOperationException>(() => WriteAccounts(persistence, 2, 1, nonce: 1));
            processExitSource.Received(1).Exit(ExitCodes.GeneralError);
        }
    }

    /// <summary>
    /// A checkpoint is written only once every write it covers is ingested, so a crash right after it loses no buffered
    /// write that a resumed run would not fetch again.
    /// </summary>
    [Test]
    public void A_checkpoint_is_saved_only_after_the_writes_it_covers_are_ingested([Values] bool ingestFails)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using (IColumnsDb<FlatDbColumns> db = Open(directory.Path))
        {
            SnapSstIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SnapSstIngestion.BucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
            RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion);
            FlatSnapTrieFactory factory = new(persistence, Substitute.For<IPersistenceManager>(), db, new MemDb(), new SyncConfig(), ingestion, LimboLogs.Instance);

            factory.EnsureInitialize();
            // A file in place of the staging directory makes the ingest fail.
            if (ingestFails) File.WriteAllBytes(((ISstIngestible)db.GetColumnDb(FlatDbColumns.Account)).IngestStagingDir, []);
            WriteAccounts(persistence, 0, 1, nonce: 1);
            SnapCheckpoint checkpoint = new()
            {
                AnchorNumber = 1,
                AnchorHash = TestItem.KeccakA,
                Partitions = [new AccountRangeProgress(ValueKeccak.Zero, ValueKeccak.MaxValue, MoreAccountsToRight: true)],
                StoragesToRetrieve = [],
                StorageRanges = [],
                AccountsToRefresh = [],
                CodesToRetrieve = [],
                UpdatedStorages = [],
            };

            if (ingestFails) Assert.Throws<InvalidOperationException>(() => factory.SaveCheckpoint(checkpoint));
            else factory.SaveCheckpoint(checkpoint);
            // No FinalizeSync: the process dies here.
        }

        using (IColumnsDb<FlatDbColumns> db = Open(directory.Path))
        {
            using IPersistence.IPersistenceReader reader = new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, SnapSstIngestion.Disabled).CreateReader();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(BasePersistence.ReadSnapCheckpoint(db.GetColumnDb(FlatDbColumns.Metadata)), ingestFails ? Is.Null : Is.Not.Null);
                if (!ingestFails) Assert.That(Nonce(reader, 0), Is.EqualTo((UInt256)1));
            }
        }
    }

    /// <summary>
    /// While a batch of a bucket is ingested, a later write of a key swaps out a newer batch behind it, and a read of the
    /// key sees the newer value.
    /// </summary>
    [Test]
    public void A_read_sees_the_newest_of_the_batches_waiting_for_ingest()
    {
        using ManualResetEventSlim ingestStarted = new();
        using ManualResetEventSlim releaseIngest = new();
        GatedIngestColumn stateNodes = new(ingestStarted, releaseIngest);
        IColumnsDb<FlatDbColumns> db = Substitute.For<IColumnsDb<FlatDbColumns>>();
        db.GetColumnDb(Arg.Any<FlatDbColumns>()).Returns(new MemDb());
        db.GetColumnDb(FlatDbColumns.StateNodes).Returns(stateNodes);
        db.GetColumnDb(FlatDbColumns.StorageNodes).Returns(new GatedIngestColumn(ingestStarted, releaseIngest));
        // Every write fills its bucket, so each swaps out a batch of its own.
        SnapSstIngestion ingestion = new(db, ingestLeaves: false, ingestTrieNodes: true, bucketBytes: 1, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
        byte[] key = [0x10, 1, 2, 3];
        IWriteBatch writer = ingestion.WriterOf(FlatDbColumns.StateNodes)!;
        ISortedKeyValueStore reads = ingestion.ReadsOf(FlatDbColumns.StateNodes)!;

        ingestion.Begin();
        Task first = Task.Run(() => writer.PutSpan(key, [1]));
        Assert.That(ingestStarted.Wait(TimeSpan.FromSeconds(10)), Is.True, "first ingest started");
        Task second = Task.Run(() => writer.PutSpan(key, [2]));

        Assert.That(() => reads.Get(key), Is.EqualTo(new byte[] { 2 }).After(5000, 10));
        releaseIngest.Set();
        Task.WaitAll(first, second);
        ingestion.End();

        Assert.That(stateNodes.Get(key), Is.EqualTo(new byte[] { 2 }));
    }

    [Test]
    public void Ingests_only_on_the_flat_layout([Values(FlatLayout.Flat, FlatLayout.FlatInTrie)] FlatLayout layout)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapSstIngestion ingestion = new(db, new FlatDbConfig { Layout = layout }, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);

        ingestion.Begin();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ingestion.IsActive, Is.EqualTo(layout == FlatLayout.Flat));
            Assert.That(ingestion.WriterOf(FlatDbColumns.Account), layout == FlatLayout.Flat ? Is.Not.Null : Is.Null);
            Assert.That(ingestion.WriterOf(FlatDbColumns.StateNodes), layout == FlatLayout.Flat ? Is.Not.Null : Is.Null);
        }

        ingestion.End();
    }

    /// <summary>A rerun in the same process, as after a pivot reorg, reports only the files it ingested.</summary>
    [Test]
    public void A_rerun_counts_only_its_own_files()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapSstIngestion ingestion = new(db, ingestLeaves: true, ingestTrieNodes: false, SnapSstIngestion.BucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion);

        for (int run = 0; run < 2; run++)
        {
            ingestion.Begin();
            WriteAccounts(persistence, 0, 1, nonce: 1);
            ingestion.End();
            Assert.That(ingestion.IngestedFiles, Is.EqualTo(1), $"run {run}");
        }
    }

    // Keys start with a 4-byte account number, so 32 bits give a range per account and 31 bits one per two accounts.
    [TestCase(0, ExpectedResult = 1)]
    [TestCase(31, ExpectedResult = 4)]
    [TestCase(32, ExpectedResult = 7)]
    public int Split_batches_write_a_file_per_key_range_below_level_0(int splitPrefixBits)
    {
        int[] slotsPerAccount = [10, 100, 10, 10, 10, 10, 10];
        int files;
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        IDb column = db.GetColumnDb(FlatDbColumns.Storage);

        using (ISstIngestWriteBatch batch = ((ISstIngestible)column).StartSstIngestBatch(SnapSstIngestion.StagingDirOf((ISstIngestible)column), splitPrefixBits: splitPrefixBits))
        {
            // Accounts interleave, as responses for several accounts do.
            for (int slot = 0; slot < slotsPerAccount.Max(); slot++)
            {
                for (int account = slotsPerAccount.Length - 1; account >= 0; account--)
                {
                    if (slot < slotsPerAccount[account]) batch.PutSpan(StorageKey(account, slot), Value(account, slot));
                }
            }

            SstSealStats seal = batch.Seal();
            batch.Ingest();
            files = seal.Files;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(seal.Entries, Is.EqualTo(slotsPerAccount.Sum()));
                Assert.That(FilesAtLevel(column, 0), Is.Zero, "disjoint files land below level 0");
            }
        }

        using (Assert.EnterMultipleScope())
        {
            for (int account = 0; account < slotsPerAccount.Length; account++)
            {
                for (int slot = 0; slot < slotsPerAccount[account]; slot++)
                    Assert.That(column.Get(StorageKey(account, slot)), Is.EqualTo(Value(account, slot)));
            }
        }

        return files;

        static byte[] StorageKey(int account, int slot)
        {
            byte[] key = new byte[52];
            BinaryPrimitives.WriteInt32BigEndian(key, account);
            BinaryPrimitives.WriteInt32BigEndian(key.AsSpan(4), slot);
            return key;
        }
    }

    /// <summary>The files of a split batch are ingested in one call, so a damaged later file leaves the earlier ranges out too.</summary>
    [Test]
    public void A_failed_ingest_of_a_split_batch_commits_none_of_its_files()
    {
        byte[] first = new byte[52];
        byte[] second = new byte[52];
        BinaryPrimitives.WriteInt32BigEndian(second, 1);
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        IDb column = db.GetColumnDb(FlatDbColumns.Storage);
        string stagingDir = SnapSstIngestion.StagingDirOf((ISstIngestible)column);

        using ISstIngestWriteBatch batch = ((ISstIngestible)column).StartSstIngestBatch(stagingDir, splitPrefixBits: 32);
        batch.PutSpan(first, [1]);
        batch.PutSpan(second, [2]);
        Assert.That(batch.Seal().Files, Is.EqualTo(2));
        string last = Directory.GetFiles(stagingDir).MaxBy(static file => int.Parse(System.IO.Path.GetFileNameWithoutExtension(file).Split('_')[^1]))!;
        File.WriteAllBytes(last, new byte[(int)new FileInfo(last).Length]);

        Assert.That(batch.Ingest, Throws.Exception);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(column.Get(first), Is.Null);
            Assert.That(column.Get(second), Is.Null);
        }
    }

    /// <summary>
    /// A key written behind what the bucket ingested before, as a trie node parent written after its children, overlaps
    /// the earlier file; cut off into a file of its own, it leaves the rest of the batch free to land in the last level.
    /// </summary>
    [Test]
    public void A_cut_at_the_ingested_keys_keeps_the_rest_of_the_batch_in_the_last_level([Values] bool cut)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        ISstIngestible column = (ISstIngestible)db.GetColumnDb(FlatDbColumns.StateNodes);

        using (ISstIngestWriteBatch first = column.StartSstIngestBatch(SnapSstIngestion.StagingDirOf(column)))
        {
            for (int i = 100; i < 200; i++) first.PutSpan(NodeKey(i), Value(i, 1));
            first.Seal();
            first.Ingest();
        }

        using ISstIngestWriteBatch second = column.StartSstIngestBatch(SnapSstIngestion.StagingDirOf(column));
        second.PutSpan(NodeKey(150), Value(150, 2));
        for (int i = 200; i < 300; i++) second.PutSpan(NodeKey(i), Value(i, 2));
        SstSealStats seal = second.Seal(cut ? NodeKey(199) : default);
        second.Ingest();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seal.Files, Is.EqualTo(cut ? 2 : 1));
            Assert.That(FilesAtLevel((IDb)column, LastLevel), Is.EqualTo(cut ? 2 : 1), "the first batch and, when cut, the rest of the second");
            Assert.That(((IDb)column).Get(NodeKey(150)), Is.EqualTo(Value(150, 2)));
            Assert.That(((IDb)column).Get(NodeKey(199)), Is.EqualTo(Value(199, 1)));
            Assert.That(((IDb)column).Get(NodeKey(299)), Is.EqualTo(Value(299, 2)));
        }
    }

    /// <summary>
    /// The production wiring of the cut: with the setting on, a batch that writes below and above what its bucket
    /// ingested before is cut there, and the part above lands in the last level.
    /// </summary>
    [Test]
    public void The_config_cuts_a_batch_at_what_its_bucket_ingested_before([Values] bool splitFiles)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        SnapSstIngestion ingestion = new(db, new FlatDbConfig { Layout = FlatLayout.Flat, SnapIngestTrieNodes = true, SnapIngestSplitFiles = splitFiles },
            Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
        IWriteBatch writer = ingestion.WriterOf(FlatDbColumns.StateNodes)!;

        ingestion.Begin();
        for (int i = 100; i < 200; i++) writer.PutSpan(NodeKey(i), Value(i, 1));
        ingestion.Drain();
        WriteBehindAndAbove(writer);
        ingestion.End();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ingestion.IngestedFiles, Is.EqualTo(splitFiles ? 3 : 2));
            Assert.That(FilesAtLevel(db.GetColumnDb(FlatDbColumns.StateNodes), LastLevel), Is.EqualTo(splitFiles ? 2 : 1));
        }
    }

    /// <summary>
    /// A run starts its marks from what the column holds: a restart cuts its first batch over what the run before
    /// ingested, and a rerun after a wipe in the same process cuts nothing, as a fresh start.
    /// </summary>
    [Test]
    public void A_run_starts_its_marks_from_what_the_column_holds([Values] bool wipe)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<FlatDbColumns> db = Open(directory.Path);
        (SnapSstIngestion ingestion, _) = CreateNodeIngestion(db, SnapSstIngestion.BucketBytes, splitFiles: true);
        ingestion.Begin();
        IWriteBatch writer = ingestion.WriterOf(FlatDbColumns.StateNodes)!;
        for (int i = 100; i < 200; i++) writer.PutSpan(NodeKey(i), Value(i, 1));
        ingestion.End();

        if (wipe) BasePersistence.ClearAllColumns(db);
        else (ingestion, _) = CreateNodeIngestion(db, SnapSstIngestion.BucketBytes, splitFiles: true);
        ingestion.Begin();
        WriteBehindAndAbove(ingestion.WriterOf(FlatDbColumns.StateNodes)!);
        ingestion.End();

        Assert.That(ingestion.IngestedFiles, Is.EqualTo(wipe ? 1 : 2));
    }

    /// <summary>Writes, in one batch, two keys at or below 199 and the keys above it up to 299.</summary>
    private static void WriteBehindAndAbove(IWriteBatch writer)
    {
        writer.PutSpan(NodeKey(150), Value(150, 2));
        writer.PutSpan(NodeKey(199), Value(199, 2));
        for (int i = 200; i < 300; i++) writer.PutSpan(NodeKey(i), Value(i, 2));
    }

    private static byte[] NodeKey(int index)
    {
        byte[] key = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(key, index);
        return key;
    }

    // RocksDB keeps 7 levels by default.
    private const int LastLevel = 6;

    private static int FilesAtLevel(IDb column, int level) => int.Parse(((ColumnDb)column).GatherProperty($"rocksdb.num-files-at-level{level}")!);

    private static byte[] Value(int index, int version) => Keccak.Compute([.. BitConverter.GetBytes(index), (byte)version]).BytesToArray();

    private static (SnapSstIngestion, RocksDbPersistence) CreateNodeIngestion(IColumnsDb<FlatDbColumns> db, long bucketBytes, bool splitFiles = false)
    {
        SnapSstIngestion ingestion = new(db, ingestLeaves: false, ingestTrieNodes: true, bucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance,
            splitFiles ? SmallAccountRangeBits : 0);
        return (ingestion, new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, snapSstIngestion: ingestion));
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
        using IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync);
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

    private static string StagingDir(IColumnsDb<FlatDbColumns> db) => SnapSstIngestion.StagingDirOf((ISstIngestible)db.GetColumnDb(FlatDbColumns.Account));

    internal static IColumnsDb<FlatDbColumns> Open(string path)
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

    /// <summary>A column whose first ingest waits for <paramref name="release"/>, and which then stores what a batch holds.</summary>
    private sealed class GatedIngestColumn(ManualResetEventSlim started, ManualResetEventSlim release) : TestMemDb, ISstIngestible
    {
        private int _ingests;

        private void OnIngest()
        {
            if (Interlocked.Increment(ref _ingests) != 1) return;

            started.Set();
            release.Wait();
        }

        // No file is staged, so the sweep finds nothing here.
        public string IngestStagingDir { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString());

        public ISstIngestWriteBatch StartSstIngestBatch(string stagingDir, bool indexed = false, int splitPrefixBits = 0) => new Batch(this);

        private sealed class Batch(GatedIngestColumn column) : ISstIngestWriteBatch
        {
            private readonly Dictionary<byte[], byte[]?> _writes = [with(Bytes.EqualityComparer)];

            public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) => _writes[key.ToArray()] = value;

            public void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => _writes[key.ToArray()] = value.ToArray();

            public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => throw new NotSupportedException();

            public void Clear() => throw new NotSupportedException();

            public SstSealStats Seal(ReadOnlySpan<byte> splitAfter = default) => new(_writes.Count, 0, 0, 1);

            public void Ingest()
            {
                column.OnIngest();
                foreach ((byte[] key, byte[]? value) in _writes) column.Set(key, value);
            }

            public void DeleteStagedFiles() { }

            public bool TryGetBuffered(ReadOnlySpan<byte> key, out bool isDelete, out ReadOnlySpan<byte> value)
            {
                bool found = _writes.TryGetValue(key.ToArray(), out byte[]? written);
                isDelete = found && written is null;
                value = written;
                return found;
            }

            public void Dispose() { }
        }
    }
}
