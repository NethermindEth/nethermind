// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.State.Snap;
using NSubstitute;
using Nethermind.Trie;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test.Persistence;

public class StorageTrieBucketsTests
{
    private const int BucketSize = 16;
    private static readonly ValueHash256 Contract = TestItem.AddressA.ToAccountPath;
    private static readonly FlatTrieLayout BucketLayout = new(ElideStorageLeaves: true, ElideStateLeaves: false, BucketSize);
    private static readonly FlatTrieLayout FullWithFullAddressKeys = FlatTrieLayout.Full with { FullAddressStorageKeys = true };

    [Test]
    public void Rebuilds_every_storage_node_of_a_bucket_from_flat_storage([Values(1, 2, 5, 16, 17, 60)] int slots)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
        using (IPersistence.IWriteBatch batch = SyncBatch(persistence)) WriteSlots(batch, Contract, slots);

        AssertNodesLoad(persistence, Contract, nodes, slots, storedNonBuckets: false);
    }

    [Test]
    public void Block_batch_leaves_out_bucket_nodes_and_keeps_larger_ones([Values(16, 60, 300)] int slots)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 1))
        {
            WriteSlots(batch, Contract, slots);
            WriteNodes(batch, nodes, path => SlotCode(SlotsUnder(path, slots)));
        }

        Assert.That(StoredNodeCount(db), Is.EqualTo(ExpectedStored(nodes, slots)));
        AssertNodesLoad(persistence, Contract, nodes, slots, storedNonBuckets: true);
    }

    /// <summary>
    /// A block inserting into or deleting from a storage whose buckets sync left out stores every node over a bucket, and every
    /// node it writes over a node that was stored, whose count it does not know; it leaves out the others; every node loads.
    /// </summary>
    [TestCase(10, 13)]
    [TestCase(10, 60)]
    [TestCase(60, 10)]
    [TestCase(60, 13)]
    [TestCase(60, 300)]
    public void Block_batch_over_elided_buckets_keeps_every_node_loadable(int before, int after)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        RocksDbPersistence persistence = CreatePersistence(db);
        SnapWholeStorage(persistence, before);

        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(after);
        List<(TreePath Path, byte[] Rlp)> written = Changed(BuildStorageTrie(before), nodes);
        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 1))
        {
            WriteSlotChanges(batch, before, after);
            WriteNodes(batch, written, path => CommitSlotCode(path, before, after));
        }

        using (Assert.EnterMultipleScope())
        {
            foreach ((TreePath path, byte[] _) in nodes.Where(static n => !LeafRlp.IsLeaf(n.Rlp)))
            {
                bool storedUnknown = written.Any(n => n.Path == path) && SlotsUnder(path, before) > BucketSize;
                Assert.That(IsStored(db, path), Is.EqualTo(SlotsUnder(path, after) > BucketSize || storedUnknown), $"node at {path}");
            }
        }

        AssertNodesLoad(persistence, Contract, nodes, after, storedNonBuckets: true);
    }

    /// <summary>
    /// Blocks that grow a storage past a bucket and shrink it back, with every node's count known, store exactly the nodes
    /// over a bucket: the top of a grown bucket is written, and a node that becomes a bucket is deleted where it was stored;
    /// every node loads.
    /// </summary>
    [TestCase(10, 60)]
    [TestCase(13, 17)]
    [TestCase(17, 16)]
    [TestCase(60, 10)]
    [TestCase(300, 13)]
    public void Block_batch_with_known_counts_stores_exactly_the_nodes_over_a_bucket(int before, int after)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        RocksDbPersistence persistence = CreatePersistence(db);
        SnapWholeStorage(persistence, before);

        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(after);
        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 1))
        {
            WriteSlotChanges(batch, before, after);
            WriteNodes(batch, Changed(BuildStorageTrie(before), nodes), path => SlotCode(SlotsUnder(path, after)));
        }

        AssertStoredExactlyNonBuckets(db, nodes, after);
        AssertNodesLoad(persistence, Contract, nodes, after, storedNonBuckets: true);
    }

    /// <summary>
    /// A block batch persisted through the persistence the production module wires, with its reader and carry-forward
    /// caches over the store, leaves out the bucket nodes, so every decorator passes the slot codes on.
    /// </summary>
    [Test]
    public void Block_batch_through_the_production_persistence_leaves_out_bucket_nodes([Values] bool carryForwardCache)
    {
        const int slots = 60;
        using FlatTestContainer tier = new(new FlatDbConfig { StorageTrieBucketSize = BucketSize, EnableCarryForwardCache = carryForwardCache });
        IPersistence persistence = tier.Resolve<IPersistence>();
        RocksDbPersistence store = tier.Resolve<RocksDbPersistence>();
        Assert.That(persistence, Is.Not.SameAs(store), "the module wraps the store");

        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 1))
        {
            WriteSlots(batch, Contract, slots);
            WriteNodes(batch, nodes, path => SlotCode(SlotsUnder(path, slots)));
        }

        using (IPersistence.IPersistenceReader reader = store.CreateReader())
        using (Assert.EnterMultipleScope())
        {
            foreach ((TreePath path, byte[] _) in nodes.Where(static n => !LeafRlp.IsLeaf(n.Rlp)))
            {
                bool stored = ((IStoredTrieNodeReader)reader).CopyStoredStorageNode(Contract, path, new byte[StorageTrieBuckets.MaxNodeLength]) != IStoredTrieNodeReader.NotStored;
                Assert.That(stored, Is.EqualTo(SlotsUnder(path, slots) > BucketSize), $"node at {path}");
            }
        }

        AssertNodesLoad(store, Contract, nodes, slots, storedNonBuckets: true);
    }

    /// <summary>
    /// A bucket a reader rebuilt on one thread serves the nodes in it to the reader's other threads, as early apply and commit
    /// load them after the warm-up, without another range read.
    /// </summary>
    [Test]
    public void Bucket_a_reader_rebuilt_serves_its_nodes_to_other_threads_without_a_range_read()
    {
        const int slots = 60;
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        SnapWholeStorage(persistence, slots);
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
        (TreePath root, byte[] rootRlp) = nodes.First(n => SlotsUnder(n.Path, slots) is > 1 and <= BucketSize
            && SlotsUnder(n.Path.Truncate(n.Path.Length - 1), slots) > BucketSize);
        List<(TreePath Path, byte[] Rlp)> inside = [.. nodes.Where(n => n.Path.Length > root.Length && n.Path.Truncate(root.Length) == root)];
        Assume.That(inside, Is.Not.Empty);

        StorageTrieBuckets.SharedBuckets shared = new();
        IPersistence.IPersistenceReader noRangeReads = Substitute.For<IPersistence.IPersistenceReader>();
        noRangeReads.CreateStorageIterator(default, default, default).ReturnsForAnyArgs(_ => throw new InvalidOperationException("range read"));
        using (IPersistence.IPersistenceReader reader = persistence.CreateReader())
        {
            Assert.That(Rebuild(reader, root, rootRlp), Is.EqualTo(rootRlp), "the root, with a range read");
        }

        using (Assert.EnterMultipleScope())
        {
            foreach ((TreePath path, byte[] rlp) in inside)
                Assert.That(System.Threading.Tasks.Task.Run(() => Rebuild(noRangeReads, path, rlp)).Result, Is.EqualTo(rlp), $"node at {path}");
        }

        byte[]? Rebuild(IPersistence.IPersistenceReader reader, TreePath path, byte[] rlp)
        {
            byte[]? rebuilt = null;
            StorageTrieBuckets.TryRebuild(reader, StorageTrieBuckets.NextReaderId(), Contract, path, BucketSize, ValueKeccak.Compute(rlp),
                static (node, result) => result[0] = node.ToArray(), new Span<byte[]?>(ref rebuilt), shared);
            return rebuilt;
        }
    }

    private static void WriteSlotChanges(IPersistence.IWriteBatch batch, int before, int after)
    {
        for (int slot = Math.Min(before, after); slot < Math.Max(before, after); slot++)
            batch.SetStorage(TestItem.AddressA, (UInt256)slot, after > before ? (UInt256)(slot + 1) : null);
    }

    [Test]
    public void Conversion_deletes_every_bucket_node_of_accounts_sharing_a_key_prefix()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence fullPersistence = new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: FullWithFullAddressKeys);
        (ValueHash256 Address, int Slots)[] accounts =
        [
            (new ValueHash256("0xaabbccdd01000000000000000000000000000000000000000000000000000000"), 300),
            (new ValueHash256("0xaabbccdd02000000000000000000000000000000000000000000000000000000"), 60),
            (new ValueHash256("0xaabbccdd03000000000000000000000000000000000000000000000000000000"), 16),
            (Contract, 17),
        ];

        int expectedStored = 0;
        using (IPersistence.IWriteBatch batch = SyncBatch(fullPersistence))
        {
            foreach ((ValueHash256 address, int slots) in accounts)
            {
                List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
                WriteSlots(batch, address, slots);
                WriteNodes(batch, address, nodes);
                expectedStored += ExpectedStored(nodes, slots);
            }
        }

        new FlatTrieLayoutConverter(db, LimboLogs.Instance).Convert(FullWithFullAddressKeys, BucketLayout);

        IPersistence persistence = CreatePersistence(db);
        Assert.That(StoredNodeCount(db), Is.EqualTo(expectedStored));
        foreach ((ValueHash256 address, int slots) in accounts)
            AssertNodesLoad(persistence, address, BuildStorageTrie(slots), slots, storedNonBuckets: true);
    }

    /// <summary>
    /// While a conversion to buckets is pending, the DB is written in the bucket layout, so a storage trie snap-written then
    /// already leaves its buckets out: finishing the conversion must keep every node over a bucket, the root included.
    /// </summary>
    [Test]
    public void Finishing_a_pending_bucket_conversion_keeps_the_nodes_over_a_bucket_written_meanwhile([Values(17, 60, 300)] int slots)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        BasePersistence.WriteTrieLayoutConversion(db.GetColumnDb(FlatDbColumns.Metadata), FullWithFullAddressKeys);
        IPersistence persistence = CreatePersistence(db);
        SnapWholeStorage(persistence, slots);

        new FlatTrieLayoutConverter(db, LimboLogs.Instance).Convert(FullWithFullAddressKeys, BucketLayout);

        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
        Assert.That(StoredNodeCount(db), Is.EqualTo(ExpectedStored(nodes, slots)));
        AssertNodesLoad(persistence, Contract, nodes, slots, storedNonBuckets: true);
    }

    /// <summary>
    /// A conversion from a DB that elides its storage leaves, resumed before it deleted anything or after it deleted every
    /// bucket, deletes exactly the nodes a fresh pass deletes: a child that is not stored may be a leaf or a bucket, and the
    /// flat slots tell the count either way.
    /// </summary>
    [Test]
    public void Resumed_bucket_conversion_deletes_what_a_fresh_pass_deletes([Values(17, 60, 300)] int slots, [Values] bool afterPass)
    {
        FlatTrieLayout leavesElided = new(ElideStorageLeaves: true, ElideStateLeaves: false);
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
        using (IPersistence.IWriteBatch batch = SyncBatch(new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: leavesElided)))
        {
            WriteSlots(batch, Contract, slots);
            WriteNodes(batch, Contract, nodes);
        }

        if (afterPass) new FlatTrieLayoutConverter(db, LimboLogs.Instance).Convert(leavesElided, BucketLayout);
        BasePersistence.WriteTrieLayoutConversion(db.GetColumnDb(FlatDbColumns.Metadata), leavesElided);
        new FlatTrieLayoutConverter(db, LimboLogs.Instance).Convert(leavesElided, BucketLayout);

        AssertStoredExactlyNonBuckets(db, nodes, slots);
        AssertNodesLoad(CreatePersistence(db), Contract, nodes, slots, storedNonBuckets: true);
    }

    [Test]
    public void Snap_range_does_not_write_bucket_nodes([Values(1, 5, 16, 17, 60, 300)] int slots)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);

        SnapWholeStorage(persistence, slots);

        Assert.That(StoredNodeCount(db), Is.EqualTo(ExpectedStored(nodes, slots)));
        AssertNodesLoad(persistence, Contract, nodes, slots, storedNonBuckets: true);
    }

    /// <summary>
    /// The root healed to changed a slot of a bucket a range completed at an earlier root, so the bucket rebuilds to a hash
    /// healing does not expect: healing saves the node, goes down under it, and leaves the slot as the healed root has it.
    /// </summary>
    [Test]
    public void Healing_saves_a_bucket_whose_slots_changed_after_its_range_and_the_nodes_under_it()
    {
        const int slots = 60;
        const int changedSlot = 7;
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        SnapWholeStorage(persistence, slots);
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots, changedSlot);

        using FlatSyncState syncState = new();
        FlatTreeSyncStore store = new(persistence, Substitute.For<IPersistenceManager>(), LimboLogs.Instance, null, null, syncState);
        Hash256 address = Contract.ToCommitment();
        TreePath changed = new(SlotKey(changedSlot), 64);
        int saved = 0;
        Heal(TreePath.Empty);

        UInt256 value = default;
        using (IPersistence.IPersistenceReader reader = persistence.CreateReader())
            reader.TryGetStorageRaw(Contract, SlotKey(changedSlot), ref value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved, Is.EqualTo(nodes.Count(n => changed.Truncate(n.Path.Length) == n.Path)), "healing saves the path down to the changed slot");
            Assert.That(value, Is.EqualTo((UInt256)ChangedValue), "the healed slot");
        }

        AssertNodesLoad(persistence, Contract, nodes, slots, storedNonBuckets: true);

        void Heal(TreePath path)
        {
            byte[] rlp = nodes.Single(n => n.Path == path).Rlp;
            ValueHash256 hash = ValueKeccak.Compute(rlp);
            if (store.NodeExistsOrRemoveMismatchedNode(address, path, hash)) return;

            store.SaveNode(address, path, hash, rlp);
            saved++;
            foreach (TreePath child in nodes.Select(static n => n.Path).Where(p => IsBelow(p, path)).ToList())
            {
                if (!nodes.Any(n => IsBelow(n.Path, path) && IsBelow(child, n.Path))) Heal(child);
            }
        }

        static bool IsBelow(in TreePath path, in TreePath ancestor) => path.Length > ancestor.Length && path.Truncate(ancestor.Length) == ancestor;
    }

    /// <summary>
    /// A block that changes one slot writes only the nodes on its path: the ones in a bucket, which it counted from the rebuilt
    /// bucket, are left out, and the ones above, read as stored, are stored; every node loads.
    /// </summary>
    [Test]
    public void Block_batch_leaves_out_the_changed_nodes_of_a_bucket()
    {
        const int slots = 60;
        const int changedSlot = 7;
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        SnapWholeStorage(persistence, slots);

        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots, changedSlot);
        TreePath changed = new(SlotKey(changedSlot), 64);
        List<(TreePath Path, byte[] Rlp)> written = [.. nodes.Where(n => changed.Truncate(n.Path.Length) == n.Path)];
        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 1))
        {
            batch.SetStorage(TestItem.AddressA, (UInt256)changedSlot, ChangedValue);
            WriteNodes(batch, written, path => CommitSlotCode(path, slots, slots));
        }

        int storedInBuckets = written.Count(n => !LeafRlp.IsLeaf(n.Rlp) && SlotsUnder(n.Path, slots) <= BucketSize && IsStored(db, n.Path));
        Assert.That(storedInBuckets, Is.Zero);
        AssertNodesLoad(persistence, Contract, nodes, slots, storedNonBuckets: true);
    }

    private static bool IsStored(SnapshotableMemColumnsDb<FlatDbColumns> db, in TreePath path)
    {
        using IPersistence.IPersistenceReader reader = CreatePersistence(db).CreateReader();
        return ((IStoredTrieNodeReader)reader).CopyStoredStorageNode(Contract, path, new byte[StorageTrieBuckets.MaxNodeLength]) != IStoredTrieNodeReader.NotStored;
    }

    /// <summary>
    /// A slot whose leaf holds its word with a leading zero byte, which flat cannot reproduce, keeps its leaf and every node
    /// above it stored, whether snap sync, the conversion or a block writes the storage; every node still loads.
    /// </summary>
    [Test]
    public void Padded_storage_word_keeps_the_nodes_above_it_stored([Values] WriteRoute route)
    {
        const int slots = 60;
        const int paddedSlot = 7;
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots, paddedSlot, PaddedValue(paddedSlot));
        if (route == WriteRoute.Snap)
        {
            SnapWholeStorage(CreatePersistence(db), slots, paddedSlot);
        }
        else if (route == WriteRoute.Block)
        {
            using IPersistence.IWriteBatch batch = BlockBatch(CreatePersistence(db), 1);
            WriteSlots(batch, Contract, slots);
            TreePath paddedPath = new(SlotKey(paddedSlot), 64);
            WriteNodes(batch, nodes, path => paddedPath.Truncate(path.Length) == path ? ManySlots : SlotCode(SlotsUnder(path, slots)));
        }
        else
        {
            IPersistence full = new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: FullWithFullAddressKeys);
            using (IPersistence.IWriteBatch batch = SyncBatch(full))
            {
                WriteSlots(batch, Contract, slots);
                WriteNodes(batch, Contract, nodes);
            }

            new FlatTrieLayoutConverter(db, LimboLogs.Instance).Convert(FullWithFullAddressKeys, BucketLayout);
        }

        TreePath padded = new(SlotKey(paddedSlot), 64);
        int storedOnPath = nodes.Count(n => padded.Truncate(n.Path.Length) == n.Path);
        Hash256 address = Contract.ToCommitment();
        IPersistence persistence = CreatePersistence(db);
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        using IDisposable multipleScope = Assert.EnterMultipleScope();
        Assert.That(StoredNodeCount(db), Is.GreaterThanOrEqualTo(storedOnPath), "the leaf and the nodes above it");
        foreach ((TreePath path, byte[] rlp) in nodes)
        {
            byte[]? byHash = null;
            reader.TryLoadStorageRlp(Contract, path, ValueKeccak.Compute(rlp), ReadFlags.None,
                static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref byHash));
            byte[]? byPath = null;
            reader.TryLoadStorageRlp(address, path, ReadFlags.None, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref byPath));
            Assert.That(byHash, Is.EqualTo(rlp), $"node at {path} by hash");
            Assert.That(byPath, Is.EqualTo(rlp), $"node at {path} by path");
        }
    }

    public enum WriteRoute
    {
        Snap,
        Conversion,
        Block,
    }

    /// <summary>The word of <paramref name="slot"/> with a leading zero byte, as a contract may write it but flat stores it without.</summary>
    private static byte[] PaddedValue(int slot) => [0, .. SlotValue(slot)];

    private static void SnapWholeStorage(IPersistence persistence, int slots, int paddedSlot = -1)
    {
        PathWithStorageSlot[] entries = [.. Enumerable.Range(0, slots)
            .Select(slot => new PathWithStorageSlot(SlotKey(slot), Rlp.Encode(slot == paddedSlot ? PaddedValue(slot) : SlotValue(slot))))
            .OrderBy(static entry => entry.Path)];
        using FlatSnapStorageTree tree = new(persistence.CreateReader(ReaderFlags.Sync), persistence.CreateAtomicWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL),
            Contract.ToCommitment(), enableDoubleWriteCheck: false, enableNodeDoubleWriteCheck: false, LimboLogs.Instance, BucketSize);
        tree.BulkSetAndUpdateRootHash(entries);
        Assert.That(tree.Commit(ValueKeccak.Zero, ValueKeccak.MaxValue), Is.True);
    }

    private static RocksDbPersistence CreatePersistence(SnapshotableMemColumnsDb<FlatDbColumns> db) =>
        new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: BucketLayout);

    /// <summary>Asserts each non-leaf node is stored exactly when its subtree holds more slots than a bucket.</summary>
    private static void AssertStoredExactlyNonBuckets(SnapshotableMemColumnsDb<FlatDbColumns> db, List<(TreePath Path, byte[] Rlp)> nodes, int slots)
    {
        using (Assert.EnterMultipleScope())
        {
            foreach ((TreePath path, byte[] rlp) in nodes.Where(static n => !LeafRlp.IsLeaf(n.Rlp)))
                Assert.That(IsStored(db, path), Is.EqualTo(SlotsUnder(path, slots) > BucketSize), $"node at {path}");
        }
    }

    private static IPersistence.IWriteBatch SyncBatch(IPersistence persistence) =>
        persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);

    private static IPersistence.IWriteBatch BlockBatch(IPersistence persistence, int block)
    {
        StateId from;
        using (IPersistence.IPersistenceReader reader = persistence.CreateReader()) from = reader.CurrentState;
        return persistence.CreateWriteBatch(from, new StateId((ulong)block, Keccak.Compute(block.ToString())));
    }

    private static int ExpectedStored(List<(TreePath Path, byte[] Rlp)> nodes, int slots) =>
        nodes.Count(n => !LeafRlp.IsLeaf(n.Rlp) && SlotsUnder(n.Path, slots) > BucketSize);

    /// <summary>Loads every node by hash and by path alone; with <paramref name="storedNonBuckets"/> false, nodes over a bucket are absent.</summary>
    private static void AssertNodesLoad(IPersistence persistence, in ValueHash256 address, List<(TreePath Path, byte[] Rlp)> nodes, int slots, bool storedNonBuckets)
    {
        Hash256 addressHash = new(address);
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        foreach ((TreePath path, byte[] rlp) in nodes)
        {
            bool expected = storedNonBuckets || SlotsUnder(path, slots) <= BucketSize;

            byte[]? byHash = null;
            bool foundByHash = reader.TryLoadStorageRlp(address, path, ValueKeccak.Compute(rlp), ReadFlags.None,
                static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref byHash));
            byte[]? byPath = null;
            bool foundByPath = reader.TryLoadStorageRlp(addressHash, path, ReadFlags.None,
                static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref byPath));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(foundByHash, Is.EqualTo(expected), $"node at {path} by hash");
                Assert.That(foundByPath, Is.EqualTo(expected), $"node at {path} by path");
                if (expected)
                {
                    Assert.That(byHash, Is.EqualTo(rlp), $"node at {path} by hash");
                    Assert.That(byPath, Is.EqualTo(rlp), $"node at {path} by path");
                }
            }
        }
    }

    private const byte ChangedValue = 0xff;

    /// <param name="changedSlot">A slot holding <paramref name="changedValue"/>, by default <see cref="ChangedValue"/>, instead of its usual value.</param>
    private static List<(TreePath Path, byte[] Rlp)> BuildStorageTrie(int slots, int changedSlot = -1, byte[]? changedValue = null)
    {
        Address contract = TestItem.AddressA;
        RawTrieStore store = new(new TestMemDb());
        StorageTree storage = new(store.GetTrieStore(contract.ToAccountPath.ToHash256()), LimboLogs.Instance);
        for (int slot = 0; slot < slots; slot++) storage.Set((UInt256)slot, slot == changedSlot ? changedValue ?? [ChangedValue] : SlotValue(slot));
        storage.Commit();

        StateTree state = new(store.GetTrieStore(null), LimboLogs.Instance);
        state.Set(contract, new Account(1, 1).WithChangedStorageRoot(storage.RootHash));
        state.Commit();

        StorageNodeCollector collector = new();
        new PatriciaTree(store.GetTrieStore(null), LimboLogs.Instance).Accept(collector, state.RootHash, new VisitingOptions { MaxDegreeOfParallelism = 1 });
        collector.Nodes.Sort(static (a, b) => a.Path.CompareTo(b.Path));
        return collector.Nodes;
    }

    private static byte[] SlotValue(int slot) => ((UInt256)(slot + 1)).ToMinimalBigEndian();

    private static ValueHash256 SlotKey(int slot)
    {
        ValueHash256 key = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup((UInt256)slot, ref key);
        return key;
    }

    private static int SlotsUnder(in TreePath path, int slots)
    {
        int count = 0;
        for (int slot = 0; slot < slots; slot++)
        {
            if (new TreePath(SlotKey(slot), 64).Truncate(path.Length) == path) count++;
        }

        return count;
    }

    /// <summary>Writes the slots as block persistence does for <see cref="Contract"/>, and raw, as sync does, for an address with no preimage.</summary>
    private static void WriteSlots(IPersistence.IWriteBatch batch, in ValueHash256 address, int slots)
    {
        for (int slot = 0; slot < slots; slot++)
        {
            if (address == Contract) batch.SetStorage(TestItem.AddressA, (UInt256)slot, (UInt256)(slot + 1));
            else batch.SetStorageRawEncoded(address, SlotKey(slot), Rlp.Encode(SlotValue(slot)));
        }
    }

    /// <summary>The nodes of <paramref name="after"/> that <paramref name="before"/> does not hold at the same path, as a block writes them.</summary>
    private static List<(TreePath Path, byte[] Rlp)> Changed(List<(TreePath Path, byte[] Rlp)> before, List<(TreePath Path, byte[] Rlp)> after)
    {
        HashSet<(TreePath, ValueHash256)> old = [.. before.Select(static n => (n.Path, ValueKeccak.Compute(n.Rlp)))];
        return [.. after.Where(n => !old.Contains((n.Path, ValueKeccak.Compute(n.Rlp))))];
    }

    private static void WriteNodes(IPersistence.IWriteBatch batch, in ValueHash256 address, List<(TreePath Path, byte[] Rlp)> nodes)
    {
        foreach ((TreePath path, byte[] rlp) in nodes) batch.SetStorageTrieNode(address, path, rlp);
    }

    /// <summary>Writes the nodes as block persistence does, each with the slot code its record carries.</summary>
    private static void WriteNodes(IPersistence.IWriteBatch batch, List<(TreePath Path, byte[] Rlp)> nodes, Func<TreePath, byte> slotCode)
    {
        foreach ((TreePath path, byte[] rlp) in nodes) batch.SetStorageTrieNode(Contract, path, rlp, slotCode(path));
    }

    // The slot codes of node records: 0 unknown, the slot count plus one, and 255 for more or for a leaf flat cannot reproduce.
    private const byte UnknownSlots = 0;
    private const byte ManySlots = 255;

    private static byte SlotCode(int slots) => (byte)(slots + 1);

    /// <summary>The slot code a block commit gives the node at <paramref name="path"/>: exact when the node it replaced was rebuilt from a bucket, unknown when it was stored.</summary>
    private static byte CommitSlotCode(in TreePath path, int before, int after) =>
        SlotsUnder(path, before) > BucketSize ? UnknownSlots : SlotCode(SlotsUnder(path, after));

    private static int StoredNodeCount(SnapshotableMemColumnsDb<FlatDbColumns> db) =>
        db.GetColumnDb(FlatDbColumns.StorageNodes).GetAll().Count() + db.GetColumnDb(FlatDbColumns.FallbackNodes).GetAll().Count();

    private sealed class StorageNodeCollector : ITreeVisitor<TreePathContextWithStorage>
    {
        public List<(TreePath Path, byte[] Rlp)> Nodes { get; } = [];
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
            if (nodeContext.Storage is not null && (node.FullRlp.Length >= Hash256.Size || nodeContext.Path.Length == 0))
                Nodes.Add((nodeContext.Path, node.FullRlp.ToArray()!));
        }
    }
}
