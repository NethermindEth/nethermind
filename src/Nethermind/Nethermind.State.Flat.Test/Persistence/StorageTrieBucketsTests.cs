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
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test.Persistence;

// The cache of nodes seen not to be buckets is process-wide, so no other test may fill it meanwhile.
[TestFixture, NonParallelizable]
public class StorageTrieBucketsTests
{
    private static readonly ValueHash256 Contract = TestItem.AddressA.ToAccountPath;

    [SetUp]
    public void ResetNotBucketCache() => StorageTrieBuckets.ResetNotBucketCache();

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
    public void Block_batch_elides_a_node_that_shrinks_into_a_bucket()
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
    public void Block_batch_keeps_a_bucket_once_it_grows_past_the_limit([Values(13, 20, 60)] int after)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        const int before = 10;
        using (IPersistence.IWriteBatch batch = BlockBatch(persistence, 1))
        {
            WriteSlots(batch, Contract, before);
            WriteNodes(batch, Contract, BuildStorageTrie(before));
        }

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
    public void Bucketize_deletes_every_bucket_node_of_accounts_sharing_a_key_prefix()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = CreatePersistence(db);
        (ValueHash256 Address, int Slots)[] accounts =
        [
            (new ValueHash256("0xaabbccdd01000000000000000000000000000000000000000000000000000000"), 300),
            (new ValueHash256("0xaabbccdd02000000000000000000000000000000000000000000000000000000"), 60),
            (new ValueHash256("0xaabbccdd03000000000000000000000000000000000000000000000000000000"), 16),
            (Contract, 17),
        ];

        int expectedStored = 0;
        using (IPersistence.IWriteBatch batch = SyncBatch(persistence))
        {
            foreach ((ValueHash256 address, int slots) in accounts)
            {
                List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
                WriteSlots(batch, address, slots);
                WriteNodes(batch, address, nodes);
                expectedStored += ExpectedStored(nodes, slots);
            }
        }

        StorageTrieBucketizer.Result? result = new StorageTrieBucketizer(db, new FlatDbConfig { Layout = FlatLayout.Flat }, LimboLogs.Instance).Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StoredNodeCount(db), Is.EqualTo(expectedStored));
            Assert.That(result!.Value.Nodes - result.Value.Deleted, Is.EqualTo(expectedStored));
        }

        foreach ((ValueHash256 address, int slots) in accounts)
            AssertNodesLoad(persistence, address, BuildStorageTrie(slots), slots, storedNonBuckets: true);
    }

    private static IPersistence CreatePersistence(SnapshotableMemColumnsDb<FlatDbColumns> db) =>
        new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance);

    private static IPersistence.IWriteBatch SyncBatch(IPersistence persistence) =>
        persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);

    private static IPersistence.IWriteBatch BlockBatch(IPersistence persistence, int block)
    {
        StateId from;
        using (IPersistence.IPersistenceReader reader = persistence.CreateReader()) from = reader.CurrentState;
        return persistence.CreateWriteBatch(from, new StateId((ulong)block, Keccak.Compute(block.ToString())));
    }

    private static int ExpectedStored(List<(TreePath Path, byte[] Rlp)> nodes, int slots) =>
        nodes.Count(n => !StorageLeafElision.IsLeaf(n.Rlp) && SlotsUnder(n.Path, slots) > StorageTrieBuckets.MaxSlots);

    /// <summary>Loads every node by hash and by path alone; with <paramref name="storedNonBuckets"/> false, nodes over a bucket are absent.</summary>
    private static void AssertNodesLoad(IPersistence persistence, in ValueHash256 address, List<(TreePath Path, byte[] Rlp)> nodes, int slots, bool storedNonBuckets)
    {
        Hash256 addressHash = new(address);
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        foreach ((TreePath path, byte[] rlp) in nodes)
        {
            bool expected = storedNonBuckets || SlotsUnder(path, slots) <= StorageTrieBuckets.MaxSlots;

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

    private static List<(TreePath Path, byte[] Rlp)> BuildStorageTrie(int slots)
    {
        Address contract = TestItem.AddressA;
        RawTrieStore store = new(new TestMemDb());
        StorageTree storage = new(store.GetTrieStore(contract.ToAccountPath.ToHash256()), LimboLogs.Instance);
        for (int slot = 0; slot < slots; slot++) storage.Set((UInt256)slot, SlotValue(slot));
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
