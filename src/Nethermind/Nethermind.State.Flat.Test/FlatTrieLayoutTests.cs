// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.State.Flat.Test.Persistence;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.State.Flat.Test;

public class FlatTrieLayoutTests
{
    private static readonly FlatTrieLayout AllElided = new(ElideStorageLeaves: true, ElideStateLeaves: true);
    private static readonly FlatTrieLayout DefaultLayout = AllElided with { StorageTrieBucketSize = FlatTrieLayout.DefaultStorageTrieBucketSize };
    private static readonly FlatTrieLayout StateLeavesElided = new(ElideStorageLeaves: false, ElideStateLeaves: true);
    private static readonly FlatTrieLayout FullWithFullAddressKeys = FlatTrieLayout.Full with { FullAddressStorageKeys = true };
    private const int StateAccounts = 200;

    [Test]
    public void New_db_keeps_the_layout_it_was_created_with([Values] bool elide)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        FlatTrieLayout created = Resolve(db, Config(elide));
        WriteState(db, created);

        FlatDbConfig other = Config(!elide);
        other.ConvertTrieLayout = true;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(created, Is.EqualTo(new FlatTrieLayout(elide, elide)));
            Assert.That(created.FullAddressStorageKeys, Is.EqualTo(elide));
            Assert.That(Resolve(db, Config(false)), Is.EqualTo(created));
            Assert.That(Resolve(db, other), Is.EqualTo(elide ? created : StateLeavesElided),
                "only a conversion to a layout eliding more changes it, and it keeps the split storage keys");
        }
    }

    [Test]
    public void Elision_marks_the_disk_layout_as_incompatible_with_older_clients([Values] bool convert)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        FlatDbConfig config = Config(true);
        config.ConvertTrieLayout = convert;
        if (convert) WriteState(db, FlatTrieLayout.Full);
        FlatTrieLayout layout = Resolve(db, config);
        if (!convert) WriteState(db, layout);

        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        byte[] record = metadata.Get(Keccak.Compute("Layout").Bytes)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Enum.IsDefined((FlatLayout)record[0]), Is.False);
            Assert.That(BasePersistence.ReadLayout(metadata), Is.EqualTo(FlatLayout.Flat));
            Assert.That(Resolve(db, config), Is.EqualTo(convert ? StateLeavesElided : AllElided));
        }
    }

    [Test]
    public void Cancellation_after_the_last_scan_skips_compaction()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        using CancellationTokenSource cancellation = new();
        IColumnsDb<FlatDbColumns> columns = Substitute.For<IColumnsDb<FlatDbColumns>>();
        columns.GetColumnDb(Arg.Any<FlatDbColumns>()).Returns(call =>
        {
            FlatDbColumns column = call.Arg<FlatDbColumns>();
            if (column == FlatDbColumns.FallbackNodes) cancellation.Cancel();
            return db.GetColumnDb(column);
        });
        FlatTrieLayout storageOnly = new(ElideStorageLeaves: true, ElideStateLeaves: false);
        FlatTrieLayoutConverter converter = new(columns, LimboLogs.Instance);

        Assert.That(() => converter.Convert(FullWithFullAddressKeys, storageOnly, cancellation.Token), Throws.TypeOf<OperationCanceledException>());
        columns.Received(1).GetColumnDb(FlatDbColumns.StorageNodes);
        Assert.That(BasePersistence.ReadTrieLayoutConversion(db.GetColumnDb(FlatDbColumns.Metadata)), Is.EqualTo(FullWithFullAddressKeys), "the conversion is still pending");
    }

    [Test]
    public void Failed_flush_of_a_converted_column_keeps_the_conversion_pending()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IDb failingFlush = Substitute.For<IDb>();
        failingFlush.When(static column => column.FlushOrThrow()).Do(static _ => throw new System.IO.IOException("flush failed"));
        int storageNodeColumns = 0;
        IColumnsDb<FlatDbColumns> columns = Substitute.For<IColumnsDb<FlatDbColumns>>();
        columns.GetColumnDb(Arg.Any<FlatDbColumns>()).Returns(call =>
        {
            FlatDbColumns column = call.Arg<FlatDbColumns>();
            // The scan takes the column first; the second take flushes and compacts it.
            return column == FlatDbColumns.StorageNodes && ++storageNodeColumns == 2 ? failingFlush : db.GetColumnDb(column);
        });
        FlatTrieLayoutConverter converter = new(columns, LimboLogs.Instance);

        Assert.That(() => converter.Convert(FullWithFullAddressKeys, new FlatTrieLayout(ElideStorageLeaves: true, ElideStateLeaves: false)),
            Throws.TypeOf<System.IO.IOException>());
        Assert.That(BasePersistence.ReadTrieLayoutConversion(db.GetColumnDb(FlatDbColumns.Metadata)), Is.EqualTo(FullWithFullAddressKeys), "the conversion is still pending");
    }

    [Test]
    public void Conversion_stopped_part_way_completes_at_the_next_startup([Values] bool convert)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        (List<(TreePath Path, byte[] Rlp)> state, List<(TreePath Path, byte[] Rlp)> storage) = WriteState(db, FullWithFullAddressKeys);
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        BasePersistence.WriteTrieLayout(metadata, AllElided);
        BasePersistence.WriteTrieLayoutConversion(metadata, FullWithFullAddressKeys);

        FlatDbConfig config = Config(true);
        config.ConvertTrieLayout = convert;
        (FlatTrieLayout layout, TestLogger logger) = ResolveLogged(db, config);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(layout, Is.EqualTo(AllElided));
            Assert.That(CountStoredLeaves(db), convert ? Is.Zero : Is.Positive);
            Assert.That(BasePersistence.ReadTrieLayoutConversion(metadata), convert ? Is.Null : Is.EqualTo(FullWithFullAddressKeys));
            Assert.That(logger.GetSnapshot().Any(line => line.Contains("did not finish")), Is.EqualTo(!convert));
        }

        AssertNodesLoad(new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: layout), state, storage);
    }

    [Test]
    public void Conversion_refuses_an_unknown_slot_encoding()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        WriteState(db, FlatTrieLayout.Full);
        int storedLeaves = CountStoredLeaves(db);
        BasePersistence.SetSlotEncoding(db.GetColumnDb(FlatDbColumns.Metadata), 0x7f);

        FlatDbConfig config = Config(true);
        config.ConvertTrieLayout = true;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => Resolve(db, config), Throws.InstanceOf<Core.Exceptions.InvalidConfigurationException>());
            Assert.That(CountStoredLeaves(db), Is.EqualTo(storedLeaves));
            Assert.That(BasePersistence.ReadTrieLayout(db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
        }
    }

    [Test]
    public void Interrupted_conversion_reads_both_stored_and_rebuilt_leaves()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        (List<(TreePath Path, byte[] Rlp)> state, List<(TreePath Path, byte[] Rlp)> storage) = WriteState(db, FullWithFullAddressKeys);
        BasePersistence.WriteTrieLayout(db.GetColumnDb(FlatDbColumns.Metadata), AllElided);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: AllElided);
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.None))
        {
            (TreePath path, byte[] rlp) = storage.First(node => LeafRlp.IsLeaf(node.Rlp));
            batch.SetStorageTrieNode(TestItem.AddressA.ToAccountPath, path, rlp);
            (path, rlp) = state.First(node => LeafRlp.IsLeaf(node.Rlp));
            batch.SetStateTrieNode(path, rlp);
        }

        FlatTrieLayout reopened = Resolve(db, Config(false));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened, Is.EqualTo(AllElided));
            Assert.That(CountStoredLeaves(db), Is.Positive.And.LessThan(state.Count + storage.Count));
        }
        AssertNodesLoad(new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: reopened), state, storage);
    }

    /// <summary>Flat history reads the flat storage column by split keys, so with history on, storage leaves are stored.</summary>
    [Test]
    public void New_db_elides_leaves_and_storage_buckets_by_default([Values] bool history)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        FlatTrieLayout layout = Resolve(db, new FlatDbConfig { Layout = FlatLayout.Flat, HistoryEnabled = history });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(layout, Is.EqualTo(history ? StateLeavesElided : DefaultLayout));
            Assert.That(layout.FullAddressStorageKeys, Is.EqualTo(!history));
            Assert.That(BasePersistence.ReadTrieLayout(db.GetColumnDb(FlatDbColumns.Metadata)), Is.EqualTo(layout), "the layout is recorded");
        }
    }

    [Test]
    public void Flat_history_refuses_a_db_with_full_address_storage_keys()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        Resolve(db, Config(true));

        Assert.That(() => Resolve(db, new FlatDbConfig { Layout = FlatLayout.Flat, HistoryEnabled = true }),
            Throws.InstanceOf<Core.Exceptions.InvalidConfigurationException>());
    }

    [Test]
    public void Stored_leaves_turn_the_default_storage_buckets_off() =>
        Assert.That(FlatTrieLayout.FromConfig(new FlatDbConfig { ElideTrieLeaves = false }), Is.EqualTo(FlatTrieLayout.Full));

    [Test]
    public void Db_without_a_record_is_full_unless_converted([Values] bool convert)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        (List<(TreePath Path, byte[] Rlp)> stateNodes, List<(TreePath Path, byte[] Rlp)> storageNodes) = WriteState(db, FlatTrieLayout.Full);

        FlatDbConfig config = new() { Layout = FlatLayout.Flat, ConvertTrieLayout = convert };
        (FlatTrieLayout layout, TestLogger logger) = ResolveLogged(db, config);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(layout, Is.EqualTo(convert ? StateLeavesElided : FlatTrieLayout.Full));
            Assert.That(Resolve(db, Config(false)), Is.EqualTo(layout), "the layout is recorded");
            Assert.That(CountStoredLeaves(db, FlatDbColumns.StateTopNodes, FlatDbColumns.StateNodes), convert ? Is.Zero : Is.Positive);
            Assert.That(CountStoredLeaves(db, FlatDbColumns.StorageNodes), Is.Positive, "split storage keys keep the storage leaves");
            Assert.That(logger.GetSnapshot().Count(line => line.Contains(nameof(IFlatDbConfig.ConvertTrieLayout))), Is.EqualTo(convert ? 0 : 1),
                "an unconverted DB tells how to convert it");
            Assert.That(logger.GetSnapshot().Count(line => line.Contains("keeps its storage trie leaves")), Is.EqualTo(1));
        }

        AssertNodesLoad(new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: layout), stateNodes, storageNodes);
    }

    [Test]
    public void Elided_layout_reads_every_node_it_does_not_store()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        (List<(TreePath Path, byte[] Rlp)> stateNodes, List<(TreePath Path, byte[] Rlp)> storageNodes) = WriteState(db, AllElided);

        Assert.That(CountStoredLeaves(db), Is.Zero);
        AssertNodesLoad(new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: AllElided), stateNodes, storageNodes);
    }

    /// <summary>
    /// A DB with leaves elided converts to buckets on request, and every node then loads, most of the storage ones rebuilt.
    /// A DB with split storage keys keeps every storage node, as a range read for a bucket would also scan the accounts that share its key prefix.
    /// </summary>
    [Test]
    public void Db_converts_to_storage_buckets_only_with_full_address_storage_keys([Values] bool fullAddressStorageKeys)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        FlatTrieLayout seed = fullAddressStorageKeys ? AllElided : StateLeavesElided;
        (List<(TreePath Path, byte[] Rlp)> stateNodes, List<(TreePath Path, byte[] Rlp)> storageNodes) = WriteState(db, seed);
        BasePersistence.WriteTrieLayout(db.GetColumnDb(FlatDbColumns.Metadata), seed);
        int storedBefore = db.GetColumnDb(FlatDbColumns.StorageNodes).GetAll().Count();

        FlatDbConfig config = new() { Layout = FlatLayout.Flat, StorageTrieBucketSize = 16, ConvertTrieLayout = true };
        FlatTrieLayout layout = Resolve(db, config);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(layout, Is.EqualTo(fullAddressStorageKeys ? AllElided with { StorageTrieBucketSize = 16 } : seed));
            Assert.That(db.GetColumnDb(FlatDbColumns.StorageNodes).GetAll().Count(), fullAddressStorageKeys ? Is.LessThan(storedBefore) : Is.EqualTo(storedBefore));
        }

        AssertNodesLoad(new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: layout), stateNodes, storageNodes);
    }

    [Test]
    public void Conversion_to_storage_buckets_needs_full_address_storage_keys([Values] bool fullAddressStorageKeys, [Values] bool elideStorageLeaves)
    {
        FlatTrieLayout from = StateLeavesElided with { FullAddressStorageKeys = fullAddressStorageKeys };
        FlatTrieLayout to = new(elideStorageLeaves, ElideStateLeaves: true, StorageTrieBucketSize: 16) { FullAddressStorageKeys = fullAddressStorageKeys };

        Assert.That(FlatTrieLayoutConverter.CanConvert(from, to), Is.EqualTo(fullAddressStorageKeys));
    }

    [TestCase(-1, null)]
    [TestCase(FlatTrieLayout.MaxStorageTrieBucketSize + 1, null)]
    [TestCase(16, false)]
    public void Invalid_bucket_size_is_refused(int bucketSize, bool? elide) =>
        Assert.That(() => FlatTrieLayout.FromConfig(new FlatDbConfig { StorageTrieBucketSize = bucketSize, ElideTrieLeaves = elide }),
            Throws.InstanceOf<Core.Exceptions.InvalidConfigurationException>());

    /// <summary>Elision needs the <see cref="FlatLayout.Flat"/> key layout; the default flags must not warn on any other.</summary>
    [TestCase(null, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    public void Other_layouts_store_every_node(bool? elide, bool warns)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        FlatDbConfig config = new() { Layout = FlatLayout.FlatInTrie, ElideTrieLeaves = elide };
        (FlatTrieLayout layout, TestLogger logger) = ResolveLogged(db, config);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(layout, Is.EqualTo(FlatTrieLayout.Full));
            Assert.That(logger.GetSnapshot().Any(line => line.Contains(nameof(FlatLayout.FlatInTrie))), Is.EqualTo(warns));
        }
    }

    /// <summary>
    /// A record this version does not write, such as one of a later layout or one that elides storage leaves with split
    /// storage keys, is refused, not read as another layout.
    /// </summary>
    [TestCase(new byte[] { 1, 0, 16 })]
    [TestCase(new byte[] { 1, 8, 0 })]
    [TestCase(new byte[] { 1, 1, 0 })]
    [TestCase(new byte[] { 1, 3, 0 })]
    [TestCase(new byte[] { 2, 3, 0 })]
    [TestCase(new byte[] { 1, 3 })]
    [TestCase(new byte[] { 1, 1, FlatTrieLayout.MaxStorageTrieBucketSize + 1 })]
    [TestCase(new byte[] { 1, 3, 16 })]
    [TestCase(new byte[0])]
    public void Unknown_record_is_refused(byte[] record)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        WriteState(db, FlatTrieLayout.Full);
        db.GetColumnDb(FlatDbColumns.Metadata).Set(Keccak.Compute("TrieLayout").Bytes, record);

        Assert.That(() => Resolve(db, Config(true)), Throws.InstanceOf<Core.Exceptions.InvalidConfigurationException>());
    }

    [Test]
    public void Padded_storage_words_keep_their_original_leaf([Values] bool convert)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        FlatTrieLayout layout = convert ? FullWithFullAddressKeys : AllElided;
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: layout);
        ValueHash256 key = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup(UInt256.Zero, ref key);
        byte[] leaf = new byte[128];
        leaf = leaf[..LeafRlp.Write(key, 0, Rlp.Encode(new byte[] { 0, 1 }), leaf)];
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.None))
        {
            batch.SetStorage(TestItem.AddressA, UInt256.Zero, UInt256.One);
            batch.SetStorageTrieNode(TestItem.AddressA.ToAccountPath, TreePath.Empty, leaf);
        }

        if (convert) new FlatTrieLayoutConverter(db, LimboLogs.Instance).Convert(layout, AllElided);
        AssertNodesLoad(new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: AllElided), [], [(TreePath.Empty, leaf)]);
    }

    [Test]
    public void Record_round_trips([Values] bool storageLeaves, [Values] bool stateLeaves, [Values] bool buckets, [Values] bool fullAddressStorageKeys)
    {
        // Buckets elide storage leaves.
        FlatTrieLayout layout = new(storageLeaves || buckets, stateLeaves, buckets ? 16 : 0) { FullAddressStorageKeys = fullAddressStorageKeys };
        if (layout.ElideStorageLeaves && !fullAddressStorageKeys)
            Assert.That(() => FlatTrieLayout.Decode(layout.Encode()), Throws.InstanceOf<Core.Exceptions.InvalidConfigurationException>());
        else
            Assert.That(FlatTrieLayout.Decode(layout.Encode()), Is.EqualTo(layout));
    }

    /// <summary>
    /// A storage leaf is rebuilt from the flat slots of its own account only, also when an account with many slots shares
    /// the first 4 bytes of its address hash.
    /// </summary>
    [Test]
    public void Storage_leaf_rebuild_reads_only_the_slots_of_its_account([Values] bool fullAddressStorageKeys)
    {
        const int neighbourSlots = 10_000;
        ValueHash256 neighbour = new("0x01020304" + new string('a', 56));
        ValueHash256 account = new("0x01020304" + new string('b', 56));
        ValueHash256 slotKey = Keccak.Compute("slot").ValueHash256;
        byte[] value = Rlp.Encode(new byte[] { 5 });
        byte[] leaf = new byte[128];
        leaf = leaf[..LeafRlp.Write(slotKey, 0, value, leaf)];
        FlatTrieLayout layout = AllElided with { FullAddressStorageKeys = fullAddressStorageKeys };
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        using (IPersistence.IWriteBatch batch = new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: layout)
                   .CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.None))
        {
            for (int i = 0; i < neighbourSlots; i++) batch.SetStorageRawEncoded(neighbour, Keccak.Compute(i.ToString()).ValueHash256, value);
            batch.SetStorageRawEncoded(account, slotKey, value);
            batch.SetStorageTrieNode(account, TreePath.Empty, leaf);
        }

        StorageCountingView? view = null;
        ITrieNodeLog log = Substitute.For<ITrieNodeLog>();
        log.OpenView(Arg.Any<IColumnsDb<FlatDbColumns>>(), Arg.Any<ReaderFlags>()).Returns(_ => view = new StorageCountingView(db.CreateSnapshot()));
        using IPersistence.IPersistenceReader reader = new RocksDbPersistence(db, LimboLogs.Instance, log, trieLayout: layout).CreateReader();
        byte[]? read = null;
        reader.TryLoadStorageRlp(account, TreePath.Empty, ValueKeccak.Compute(leaf), ReadFlags.None,
            static (rlp, result) => result[0] = rlp.ToArray(), new Span<byte[]?>(ref read));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(read, Is.EqualTo(leaf));
            Assert.That(view!.Storage.KeysWalked, fullAddressStorageKeys ? Is.EqualTo(1) : Is.GreaterThan(neighbourSlots));
        }
    }

    /// <summary>
    /// A storage leaf that replaces a node at its path deletes that node, also when the node is still in the trie node log
    /// and not in RocksDB, so a read never gets the stale node in place of the leaf rebuilt from flat.
    /// </summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task Elided_leaf_replaces_the_node_stored_at_its_path(bool trieNodeLog, bool overlappingSync)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        using TempPath directory = TempPath.GetTempDirectory();
        FlatDbConfig logConfig = new() { TrieNodeLogEnabled = true, TrieNodeLogStateBytes = 8192, TrieNodeLogStorageBytes = 8192 };
        await using TrieNodeLog? log = trieNodeLog ? new TrieNodeLog(directory.Path, new RealFileSystem(), db, logConfig, LimboLogs.Instance) : null;
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, log ?? (ITrieNodeLog)NullTrieNodeLog.Instance, trieLayout: AllElided);

        Address contract = TestItem.AddressA;
        ValueHash256 slotKey = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup(UInt256.One, ref slotKey);
        TreePath path = new TreePath(slotKey, 64).Truncate(1);
        byte[] staleBranch = FlatTestHelpers.BranchRlp([.. Enumerable.Repeat(FlatTestHelpers.LeafRlp(0x80), 2), .. new byte[14][]]);
        byte[] leaf = new byte[128];
        leaf = leaf[..LeafRlp.Write(slotKey, path.Length, Rlp.Encode(new byte[] { 5 }), leaf)];

        StateId first = new(1, Keccak.Compute("1"));
        IPersistence.IWriteBatch? sync = overlappingSync ? persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.None) : null;
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.PreGenesis, first, WriteFlags.None))
        {
            batch.SetStorageTrieNode(contract.ToAccountPath, path, staleBranch);
        }

        using (IPersistence.IWriteBatch batch = sync ?? persistence.CreateWriteBatch(first, new StateId(2, Keccak.Compute("2")), WriteFlags.None))
        {
            batch.SetStorage(contract, UInt256.One, 5);
            batch.SetStorageTrieNode(contract.ToAccountPath, path, leaf);
        }

        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        byte[]? read = null;
        reader.TryLoadStorageRlp(contract.ToAccountPath, path, ValueKeccak.Compute(leaf), ReadFlags.None,
            static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref read));
        Assert.That(read, Is.EqualTo(leaf));
    }

    /// <summary>While a migration runs, a moved leaf may not be in flat yet, so leaves are stored as they are.</summary>
    [Test]
    public void Leaves_are_stored_while_a_migration_runs()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        BasePersistence.WriteMigrationCursor(db.GetColumnDb(FlatDbColumns.Metadata), new MigrationCursor(ValueKeccak.Zero, null));

        WriteState(db, AllElided);

        Assert.That(CountStoredLeaves(db), Is.Positive);
    }

    /// <summary>Trie stores that sync and BAL healing use pass the expected hash, so a leaf rebuilt from a flat account that changed is not served.</summary>
    [Test]
    public void Trie_store_adapter_refuses_a_leaf_rebuilt_from_a_changed_account()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        (List<(TreePath Path, byte[] Rlp)> stateNodes, _) = WriteState(db, AllElided);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: AllElided);
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.None))
        {
            for (int i = 0; i < StateAccounts; i++) batch.SetAccount(Address.FromNumber((UInt256)(i + 1)), new Account(1_000, 1_000));
        }

        (TreePath path, byte[] leaf) = stateNodes.First(node => LeafRlp.IsLeaf(node.Rlp));
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        PersistenceTrieStoreAdapter adapter = new(reader, Substitute.For<IPersistence.IWriteBatch>(), enableDoubleWriteCheck: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.LoadStateRlp(path, ReadFlags.None), Is.Not.Null.And.Not.EqualTo(leaf), "rebuilt from the changed account");
            Assert.That(adapter.TryLoadRlp(path, Keccak.Compute(leaf)), Is.Null);
        }
    }

    /// <summary>A read by hash does not serve a storage leaf rebuilt from a slot that changed.</summary>
    [Test]
    public void Storage_read_by_hash_refuses_a_leaf_rebuilt_from_a_changed_slot()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: AllElided);
        Address contract = TestItem.AddressA;
        ValueHash256 slotKey = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup(UInt256.One, ref slotKey);
        TreePath path = new TreePath(slotKey, 64).Truncate(1);
        byte[] leaf = new byte[128];
        leaf = leaf[..LeafRlp.Write(slotKey, path.Length, Rlp.Encode(new byte[] { 5 }), leaf)];
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.None))
        {
            batch.SetStorage(contract, UInt256.One, 5);
            batch.SetStorageTrieNode(contract.ToAccountPath, path, leaf);
        }

        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.None))
        {
            batch.SetStorage(contract, UInt256.One, 6);
        }

        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        bool called = false;
        bool found = reader.TryLoadStorageRlp(contract.ToAccountPath, path, ValueKeccak.Compute(leaf), ReadFlags.None,
            static (_, result) => result[0] = true, new Span<bool>(ref called));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.LoadStorageRlp(contract.ToAccountPath.ToHash256(), path, ReadFlags.None), Is.Not.Null.And.Not.EqualTo(leaf), "rebuilt from the changed slot");
            Assert.That(found, Is.False);
            Assert.That(called, Is.False);
        }
    }

    /// <summary>
    /// A leaf snap sync stored at a short path is rebuilt from the account its stub names, though an account from a later
    /// pivot is under that path too.
    /// </summary>
    [Test]
    public void State_leaf_rebuild_reads_the_account_its_stub_names([Values] bool otherAccountUnderPath, [Values] bool accountInFlat)
    {
        ValueHash256 key = new("0x11" + new string('a', 62));
        TreePath path = new TreePath(key, 64).Truncate(1);
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: AllElided);
        byte[] leaf = new byte[128];
        leaf = leaf[..LeafRlp.Write(key, path.Length, AccountDecoder.Instance.Encode(new Account(1, 1)), leaf)];
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.None))
        {
            if (accountInFlat) batch.SetAccountRaw(key, new AccountStruct(1, 1));
            if (otherAccountUnderPath) batch.SetAccountRaw(new ValueHash256("0x1e" + new string('a', 62)), new AccountStruct(2, 2));
            batch.SetStateTrieNode(path, leaf);
        }

        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        Assert.That(reader.LoadStateRlp(path, ReadFlags.None), accountInFlat ? Is.EqualTo(leaf) : Is.Null);
    }

    /// <summary>
    /// The storage key rewrite keeps every slot of accounts that share the 4-byte prefix of the split key, whether they
    /// are sorted in memory or, over a one-slot buffer, streamed with a retry when a later account sorts first,
    /// and the conversion that follows in the same startup reaches the configured buckets, by default as well.
    /// </summary>
    [Test]
    public void Storage_key_conversion_keeps_every_slot_and_elides_every_leaf([Values(1, FlatStorageKeyConverter.DefaultMaxBufferedEntries)] int maxBufferedEntries, [Values(null, 0)] int? bucketSize)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        Dictionary<Address, UInt256[]> slots = SharedPrefixStorage();
        Hash256 stateRoot = WriteStorageState(db, slots);

        if (maxBufferedEntries != FlatStorageKeyConverter.DefaultMaxBufferedEntries)
            new FlatStorageKeyConverter(db, LimboLogs.Instance, maxBufferedEntries).Convert(FlatTrieLayout.Full);
        FlatTrieLayout layout = Resolve(db, new FlatDbConfig { Layout = FlatLayout.Flat, ConvertTrieLayout = true, ConvertStorageKeys = true, StorageTrieBucketSize = bucketSize });

        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: layout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(layout, Is.EqualTo(AllElided with { StorageTrieBucketSize = bucketSize ?? FlatTrieLayout.DefaultStorageTrieBucketSize }));
            Assert.That(layout.FullAddressStorageKeys, Is.True);
            Assert.That(BasePersistence.ReadTrieLayout(db.GetColumnDb(FlatDbColumns.Metadata)), Is.EqualTo(layout), "the layout is recorded");
            Assert.That(BasePersistence.ReadStorageKeyConversion(db.GetColumnDb(FlatDbColumns.Metadata)), Is.False, "the rewrite is no longer pending");
            Assert.That(CountStoredLeaves(db, FlatDbColumns.StorageNodes, FlatDbColumns.FallbackNodes), Is.Zero);
            Assert.That(db.GetColumnDb(FlatDbColumns.Storage).GetAll().Count(), Is.EqualTo(slots.Values.Sum(static s => s.Length)), "no old key is left");

            using (IPersistence.IPersistenceReader reader = persistence.CreateReader())
            {
                foreach ((Address address, UInt256[] addressSlots) in slots)
                {
                    foreach (UInt256 slot in addressSlots)
                    {
                        UInt256 value = default;
                        Assert.That(reader.TryGetSlot(address, slot, ref value), Is.True, $"slot {slot} of {address}");
                        Assert.That(value, Is.EqualTo(slot + 1), $"slot {slot} of {address}");
                    }
                }
            }

            FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), persistence, LimboLogs.Instance, System.IO.Path.GetTempPath());
            Assert.That(verifier.VerifySyncedState(Build.A.BlockHeader.WithNumber(1).WithStateRoot(stateRoot).TestObject, CancellationToken.None), Is.True);
        }
    }

    [Test]
    public void Pending_storage_key_conversion_is_refused()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        WriteStorageState(db, new Dictionary<Address, UInt256[]> { [TestItem.AddressA] = [1, 2] });
        BasePersistence.WriteStorageKeyConversion(db.GetColumnDb(FlatDbColumns.Metadata), true);

        Assert.That(() => Resolve(db, Config(true)), Throws.InstanceOf<Core.Exceptions.InvalidConfigurationException>());
    }

    /// <summary>
    /// Two pairs of accounts whose address hashes share the first 4 bytes, an account with many slots and a few small ones.
    /// In the first pair both accounts hold the same slots, so the lower address leads its group; in the second, the higher
    /// address alone holds the group's first slot.
    /// </summary>
    private static Dictionary<Address, UInt256[]> SharedPrefixStorage()
    {
        const int pairSlots = 10;
        List<(Address Lower, Address Higher)> pairs = [];
        Dictionary<uint, Address> byPrefix = [];
        for (int i = 1; pairs.Count < 2; i++)
        {
            Address address = Address.FromNumber((UInt256)i);
            ValueHash256 hash = address.ToAccountPath;
            uint prefix = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(hash.Bytes);
            if (!byPrefix.TryGetValue(prefix, out Address? other))
            {
                byPrefix[prefix] = address;
                continue;
            }

            bool otherIsLower = other.ToAccountPath.Bytes[4..20].SequenceCompareTo(hash.Bytes[4..20]) < 0;
            pairs.Add(otherIsLower ? (other, address) : (address, other));
            byPrefix.Remove(prefix);
        }

        UInt256[] all = [.. Enumerable.Range(0, pairSlots).Select(static s => (UInt256)s)];
        UInt256 first = all.MinBy(static slot =>
        {
            ValueHash256 key = ValueKeccak.Zero;
            StorageTree.ComputeKeyWithLookup(slot, ref key);
            return key.ToUInt256(isBigEndian: true);
        });

        Dictionary<Address, UInt256[]> slots = new()
        {
            [pairs[0].Lower] = all,
            [pairs[0].Higher] = all,
            [pairs[1].Lower] = [.. all.Where(slot => slot != first)],
            [pairs[1].Higher] = all,
            [TestItem.AddressA] = [.. Enumerable.Range(0, 300).Select(static s => (UInt256)s)],
        };
        for (int i = 0; i < 8; i++) slots[Address.FromNumber((UInt256)(1_000_000 + i))] = [(UInt256)i, (UInt256)(i + 100)];
        return slots;
    }

    /// <summary>Writes accounts with the given slots, and their tries with every node stored, with split storage keys.</summary>
    /// <returns>The state root.</returns>
    private static Hash256 WriteStorageState(SnapshotableMemColumnsDb<FlatDbColumns> db, Dictionary<Address, UInt256[]> slots)
    {
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance);
        using IPersistence.IPersistenceReader syncReader = persistence.CreateReader(ReaderFlags.Sync);
        using IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        StateTree stateTree = new(new PersistenceTrieStoreAdapter(syncReader, batch, enableDoubleWriteCheck: false), LimboLogs.Instance);
        foreach ((Address address, UInt256[] addressSlots) in slots)
        {
            StorageTree storageTree = new(new PersistenceStorageTrieStoreAdapter(syncReader, batch, address.ToAccountPath.ToHash256(), enableDoubleWriteCheck: false), LimboLogs.Instance);
            foreach (UInt256 slot in addressSlots)
            {
                storageTree.Set(slot, (slot + 1).ToBigEndian().WithoutLeadingZeros());
                batch.SetStorage(address, slot, slot + 1);
            }

            storageTree.Commit();
            Account account = new(1, 1, storageTree.RootHash, Keccak.OfAnEmptyString);
            stateTree.Set(address, account);
            batch.SetAccount(address, account);
        }

        stateTree.Commit();
        return stateTree.RootHash;
    }

    private static FlatDbConfig Config(bool elide) => new() { Layout = FlatLayout.Flat, ElideTrieLeaves = elide, StorageTrieBucketSize = 0 };

    private static FlatTrieLayout Resolve(SnapshotableMemColumnsDb<FlatDbColumns> db, IFlatDbConfig config) =>
        FlatTrieLayout.Resolve(db, config, LimboLogs.Instance);

    private static (FlatTrieLayout Layout, TestLogger Logger) ResolveLogged(SnapshotableMemColumnsDb<FlatDbColumns> db, IFlatDbConfig config)
    {
        TestLogger logger = new();
        return (FlatTrieLayout.Resolve(db, config, new OneLoggerLogManager(new ILogger(logger))), logger);
    }

    /// <summary>Writes a state of many accounts, one with storage, through a block batch of a persistence in <paramref name="layout"/>.</summary>
    private static (List<(TreePath Path, byte[] Rlp)> StateNodes, List<(TreePath Path, byte[] Rlp)> StorageNodes) WriteState(
        SnapshotableMemColumnsDb<FlatDbColumns> db, FlatTrieLayout layout)
    {
        const int slots = 40;
        RawTrieStore store = new(new TestMemDb());
        Address contract = TestItem.AddressA;
        StorageTree storage = new(store.GetTrieStore(contract.ToAccountPath.ToHash256()), LimboLogs.Instance);
        for (int slot = 0; slot < slots; slot++) storage.Set((UInt256)slot, ((UInt256)(slot + 1)).ToMinimalBigEndian());
        storage.Commit();

        StateTree state = new(store.GetTrieStore(null), LimboLogs.Instance);
        Dictionary<Address, Account> written = [];
        written[contract] = new Account(1, 1).WithChangedStorageRoot(storage.RootHash);
        for (int i = 0; i < StateAccounts; i++) written[Address.FromNumber((UInt256)(i + 1))] = new Account((ulong)i, (UInt256)(i * 7 + 1));
        foreach ((Address address, Account account) in written) state.Set(address, account);
        state.Commit();

        NodeCollector collector = new();
        new PatriciaTree(store.GetTrieStore(null), LimboLogs.Instance).Accept(collector, state.RootHash, new VisitingOptions { MaxDegreeOfParallelism = 1 });

        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: layout);
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.PreGenesis, new StateId(0, state.RootHash), WriteFlags.None))
        {
            foreach ((Address address, Account account) in written) batch.SetAccount(address, account);
            for (int slot = 0; slot < slots; slot++) batch.SetStorage(contract, (UInt256)slot, (UInt256)(slot + 1));
            foreach ((TreePath path, byte[] rlp) in collector.StateNodes) batch.SetStateTrieNode(path, rlp);
            foreach ((TreePath path, byte[] rlp) in collector.StorageNodes) batch.SetStorageTrieNode(contract.ToAccountPath, path, rlp);
        }

        return (collector.StateNodes, collector.StorageNodes);
    }

    private static void AssertNodesLoad(IPersistence persistence, List<(TreePath Path, byte[] Rlp)> stateNodes, List<(TreePath Path, byte[] Rlp)> storageNodes)
    {
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        using IDisposable multipleScope = Assert.EnterMultipleScope();
        foreach ((TreePath path, byte[] rlp) in stateNodes)
        {
            byte[]? byPath = null;
            reader.TryLoadStateRlp(path, ReadFlags.None, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref byPath));
            byte[]? byHash = null;
            reader.TryLoadStateRlp(path, ValueKeccak.Compute(rlp), ReadFlags.None, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref byHash));
            Assert.That(byPath, Is.EqualTo(rlp), $"state node at {path} by path");
            Assert.That(byHash, Is.EqualTo(rlp), $"state node at {path} by hash");
        }

        Hash256 contract = TestItem.AddressA.ToAccountPath.ToHash256();
        foreach ((TreePath path, byte[] rlp) in storageNodes)
        {
            byte[]? byPath = null;
            reader.TryLoadStorageRlp(contract, path, ReadFlags.None, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref byPath));
            byte[]? byHash = null;
            reader.TryLoadStorageRlp(contract.ValueHash256, path, ValueKeccak.Compute(rlp), ReadFlags.None, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref byHash));
            Assert.That(byPath, Is.EqualTo(rlp), $"storage node at {path} by path");
            Assert.That(byHash, Is.EqualTo(rlp), $"storage node at {path} by hash");
        }
    }

    private static int CountStoredLeaves(SnapshotableMemColumnsDb<FlatDbColumns> db, params FlatDbColumns[] columns) =>
        (columns.Length != 0 ? columns : [FlatDbColumns.StateTopNodes, FlatDbColumns.StateNodes, FlatDbColumns.StorageNodes, FlatDbColumns.FallbackNodes])
            .Sum(column => db.GetColumnDb(column).GetAll().Count(kv => kv.Value is not null && LeafRlp.IsLeaf(kv.Value)));

    /// <summary>A reader view that counts the keys a range read of the flat storage column walks.</summary>
    private sealed class StorageCountingView(IColumnDbSnapshot<FlatDbColumns> snapshot) : ITrieNodeLog.IView, IColumnDbSnapshot<FlatDbColumns>
    {
        public PreimageStorageKeyTests.CountingSortedStore Storage { get; } = new((ISortedKeyValueStore)snapshot.GetColumn(FlatDbColumns.Storage));
        public IColumnDbSnapshot<FlatDbColumns> Snapshot => this;
        public IReadOnlyKeyValueStore GetColumn(FlatDbColumns column) => column == FlatDbColumns.Storage ? Storage : snapshot.GetColumn(column);
        public void Dispose() => snapshot.Dispose();
    }

    private sealed class NodeCollector : ITreeVisitor<TreePathContextWithStorage>
    {
        public List<(TreePath Path, byte[] Rlp)> StateNodes { get; } = [];
        public List<(TreePath Path, byte[] Rlp)> StorageNodes { get; } = [];
        public bool IsFullDbScan => true;
        public bool ShouldVisit(in TreePathContextWithStorage nodeContext, in ValueHash256 nextNode) => true;
        public void VisitTree(in TreePathContextWithStorage nodeContext, in ValueHash256 rootHash) { }
        public void VisitMissingNode(in TreePathContextWithStorage nodeContext, in ValueHash256 nodeHash) =>
            throw new InvalidOperationException($"Missing node {nodeHash} at {nodeContext.Path}");
        public void VisitBranch(in TreePathContextWithStorage nodeContext, TrieNode node) => Add(nodeContext, node);
        public void VisitExtension(in TreePathContextWithStorage nodeContext, TrieNode node) => Add(nodeContext, node);
        public void VisitLeaf(in TreePathContextWithStorage nodeContext, TrieNode node) => Add(nodeContext, node);
        public void VisitAccount(in TreePathContextWithStorage nodeContext, TrieNode node, in AccountStruct account) { }

        private void Add(in TreePathContextWithStorage nodeContext, TrieNode node)
        {
            if (node.FullRlp.Length < Hash256.Size && nodeContext.Path.Length != 0) return;
            (nodeContext.Storage is null ? StateNodes : StorageNodes).Add((nodeContext.Path, node.FullRlp.ToArray()!));
        }
    }
}
