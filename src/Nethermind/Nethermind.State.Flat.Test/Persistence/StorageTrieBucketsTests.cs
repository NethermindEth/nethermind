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
using Nethermind.Trie.NodeBuffer;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.State.Snap;
using NSubstitute;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test.Persistence;

public class StorageTrieBucketsTests
{
    private const int BucketSize = 16;
    private static readonly ValueHash256 Contract = TestItem.AddressA.ToAccountPath;
    private static readonly FlatTrieLayout BucketLayout = new(ElideStorageLeaves: true, ElideStateLeaves: false, BucketSize);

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
    public void Block_batch_deletes_bucket_nodes_and_keeps_larger_ones([Values(16, 60, 300)] int slots)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
        using (IPersistence.IWriteBatch batch = SyncBatch(persistence))
        {
            WriteSlots(batch, Contract, slots);
            WriteNodes(batch, Contract, nodes);
        }

        Assert.That(StoredNodeCount(db), Is.EqualTo(nodes.Count(n => !StorageLeafElision.IsLeaf(n.Rlp))), "a sync batch keeps every non-leaf node");

        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 1))
        {
            WriteSlots(batch, Contract, slots);
            WriteNodes(batch, Contract, nodes);
        }

        Assert.That(StoredNodeCount(db), Is.EqualTo(ExpectedStored(nodes, slots)));
        AssertNodesLoad(persistence, Contract, nodes, slots, storedNonBuckets: true);
    }

    [Test]
    public void Block_batch_elides_a_node_that_shrinks_into_a_bucket([Values] bool readAfterRestart)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        const int before = 60, after = 10;
        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 1))
        {
            WriteSlots(batch, Contract, before);
            WriteNodes(batch, Contract, BuildStorageTrie(before));
        }

        Assert.That(StoredNodeCount(db), Is.EqualTo(ExpectedStored(BuildStorageTrie(before), before)));
        persistence = RestartAndRead(db, before, readAfterRestart);

        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(after);
        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 2))
        {
            for (int slot = after; slot < before; slot++) batch.SetStorage(TestItem.AddressA, (UInt256)slot, null);
            WriteNodes(batch, Contract, nodes);
        }

        Assert.That(StoredNodeCount(db), Is.Zero);
        AssertNodesLoad(persistence, Contract, nodes, after, storedNonBuckets: true);
    }

    [Test]
    public void Block_batch_keeps_a_bucket_once_it_grows_past_the_limit([Values(13, 20, 60)] int after, [Values] bool readAfterRestart)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        const int before = 10;
        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 1))
        {
            WriteSlots(batch, Contract, before);
            WriteNodes(batch, Contract, BuildStorageTrie(before));
        }

        persistence = RestartAndRead(db, before, readAfterRestart);
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(after);
        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 2))
        {
            for (int slot = before; slot < after; slot++) batch.SetStorage(TestItem.AddressA, (UInt256)slot, (UInt256)(slot + 1));
            WriteNodes(batch, Contract, nodes);
        }

        Assert.That(StoredNodeCount(db), Is.EqualTo(ExpectedStored(nodes, after)));
        AssertNodesLoad(persistence, Contract, nodes, after, storedNonBuckets: true);
    }

    [Test]
    public void Conversion_deletes_every_bucket_node_of_accounts_sharing_a_key_prefix()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence fullPersistence = new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance);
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

        new FlatTrieLayoutConverter(db, LimboLogs.Instance).Convert(FlatTrieLayout.Full, BucketLayout);

        IPersistence persistence = CreatePersistence(db);
        Assert.That(StoredNodeCount(db), Is.EqualTo(expectedStored));
        foreach ((ValueHash256 address, int slots) in accounts)
            AssertNodesLoad(persistence, address, BuildStorageTrie(slots), slots, storedNonBuckets: true);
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

    [Test]
    public void Warm_up_through_a_bucket_warms_every_node_of_the_bucket()
    {
        const int slots = 60;
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 1))
        {
            WriteSlots(batch, Contract, slots);
            WriteNodes(batch, Contract, nodes);
        }

        Hash256 address = Contract.ToCommitment();
        ValueHash256 root = ValueKeccak.Compute(nodes.Single(static n => n.Path.Length == 0).Rlp);
        int multiNodeBuckets = 0;
        using IDisposable multipleScope = Assert.EnterMultipleScope();
        for (int slot = 0; slot < slots; slot++)
        {
            TreePath slotPath = new(SlotKey(slot), 64);
            TreePath bucketRoot = nodes.Select(static n => n.Path).Where(p => slotPath.Truncate(p.Length) == p && SlotsUnder(p, slots) <= BucketSize)
                .MinBy(static p => p.Length);
            List<(TreePath Path, byte[] Rlp)> bucket = [.. nodes.Where(n => n.Path.Length >= bucketRoot.Length && n.Path.Truncate(bucketRoot.Length) == bucketRoot)];
            if (bucket.Count > 1) multiNodeBuckets++;

            using WarmedNodeBuffer warmed = new(64);
            using NodeRecordBuffer buffer = new(0, NodeRecordBuffer.DefaultGenerationBytes);
            using (ReadOnlySnapshotBundle reader = new(new SnapshotPooledList(0), persistence.CreateReader(), false, PersistedSnapshotStack.Empty(), bufferPin: null))
                BufferWarmUp.WarmUp(buffer, warmed, reader, address, (root, 0), SlotKey(slot), forDelete: false);

            foreach ((TreePath path, byte[] rlp) in bucket)
            {
                Assert.That(warmed.TryGet(address, path, out NodeRecord record, out _), Is.True, $"slot {slot}, node at {path}");
                Assert.That(record.View.Rlp.ToArray(), Is.EqualTo(rlp), $"slot {slot}, node at {path}");
            }
        }

        Assert.That(multiNodeBuckets, Is.Positive, "some slot is under a bucket of more than its leaf");
    }

    private static void SnapWholeStorage(IPersistence persistence, int slots)
    {
        PathWithStorageSlot[] entries = [.. Enumerable.Range(0, slots)
            .Select(static slot => new PathWithStorageSlot(SlotKey(slot), Rlp.Encode(SlotValue(slot))))
            .OrderBy(static entry => entry.Path)];
        using FlatSnapStorageTree tree = new(persistence.CreateReader(ReaderFlags.Sync), SyncBatch(persistence), Contract.ToCommitment(),
            enableDoubleWriteCheck: false, BucketSize);
        tree.BulkSetAndUpdateRootHash(entries);
        Assert.That(tree.Commit(ValueKeccak.Zero, ValueKeccak.MaxValue), Is.True);
    }

    /// <summary>Opens the DB again, with no recorded slot counts, and reads every node, which records the counts of the buckets it rebuilds.</summary>
    private static IPersistence RestartAndRead(SnapshotableMemColumnsDb<FlatDbColumns> db, int slots, bool read)
    {
        IPersistence persistence = CreatePersistence(db);
        if (read) AssertNodesLoad(persistence, Contract, BuildStorageTrie(slots), slots, storedNonBuckets: true);
        return persistence;
    }

    private static IPersistence CreatePersistence(SnapshotableMemColumnsDb<FlatDbColumns> db) =>
        new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: BucketLayout);

    private static IPersistence.IWriteBatch SyncBatch(IPersistence persistence) =>
        persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);

    private static IPersistence.IWriteBatch BlockBatch(IPersistence persistence, int block)
    {
        StateId from;
        using (IPersistence.IPersistenceReader reader = persistence.CreateReader()) from = reader.CurrentState;
        return persistence.CreateWriteBatch(from, new StateId((ulong)block, Keccak.Compute(block.ToString())));
    }

    private static int ExpectedStored(List<(TreePath Path, byte[] Rlp)> nodes, int slots) =>
        nodes.Count(n => !StorageLeafElision.IsLeaf(n.Rlp) && SlotsUnder(n.Path, slots) > BucketSize);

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

    /// <param name="changedSlot">A slot holding <see cref="ChangedValue"/> instead of its usual value.</param>
    private static List<(TreePath Path, byte[] Rlp)> BuildStorageTrie(int slots, int changedSlot = -1)
    {
        Address contract = TestItem.AddressA;
        RawTrieStore store = new(new TestMemDb());
        StorageTree storage = new(store.GetTrieStore(contract.ToAccountPath.ToHash256()), LimboLogs.Instance);
        for (int slot = 0; slot < slots; slot++) storage.Set((UInt256)slot, slot == changedSlot ? [ChangedValue] : SlotValue(slot));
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

    private static void WriteNodes(IPersistence.IWriteBatch batch, in ValueHash256 address, List<(TreePath Path, byte[] Rlp)> nodes)
    {
        foreach ((TreePath path, byte[] rlp) in nodes) batch.SetStorageTrieNode(address, path, rlp);
    }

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
