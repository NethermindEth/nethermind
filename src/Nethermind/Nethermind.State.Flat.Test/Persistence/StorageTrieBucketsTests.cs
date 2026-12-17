// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test.Persistence;

[TestFixture]
public class StorageTrieBucketsTests
{
    private static readonly Address Contract = TestItem.AddressA;

    [Test]
    public void Rebuilds_every_storage_node_of_a_bucket_from_flat_storage([Values(1, 2, 5, 16, 17, 60)] int slots)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance);
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            WriteSlots(batch, slots);
        }

        AssertNodesLoad(persistence, nodes, slots, storedNonBuckets: false);
    }

    [Test]
    public void Block_batch_deletes_bucket_nodes_and_keeps_larger_ones([Values(16, 60, 300)] int slots)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance);
        List<(TreePath Path, byte[] Rlp)> nodes = BuildStorageTrie(slots);
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            WriteSlots(batch, slots);
            WriteNodes(batch, nodes);
        }

        Assert.That(StoredNodeCount(db), Is.EqualTo(nodes.Count(n => !StorageLeafElision.IsLeaf(n.Rlp))), "a sync batch keeps every non-leaf node");

        StateId from;
        using (IPersistence.IPersistenceReader reader = persistence.CreateReader()) from = reader.CurrentState;
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(from, new StateId(1, Keccak.Compute("state"))))
        {
            WriteSlots(batch, slots);
            WriteNodes(batch, nodes);
        }

        int expectedStored = nodes.Count(n => !StorageLeafElision.IsLeaf(n.Rlp) && SlotsUnder(n.Path, slots) > StorageTrieBuckets.MaxSlots);
        Assert.That(StoredNodeCount(db), Is.EqualTo(expectedStored));
        AssertNodesLoad(persistence, nodes, slots, storedNonBuckets: true);
    }

    private static void AssertNodesLoad(IPersistence persistence, List<(TreePath Path, byte[] Rlp)> nodes, int slots, bool storedNonBuckets)
    {
        ValueHash256 address = Contract.ToAccountPath;
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        foreach ((TreePath path, byte[] rlp) in nodes)
        {
            byte[]? loaded = null;
            bool found = reader.TryLoadStorageRlp(address, path, ValueKeccak.Compute(rlp), ReadFlags.None,
                static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref loaded));
            bool expected = storedNonBuckets || SlotsUnder(path, slots) <= StorageTrieBuckets.MaxSlots;
            Assert.That(found, Is.EqualTo(expected), $"node at {path}");
            if (expected) Assert.That(loaded, Is.EqualTo(rlp), $"node at {path}");
        }
    }

    private static List<(TreePath Path, byte[] Rlp)> BuildStorageTrie(int slots)
    {
        RawTrieStore store = new(new TestMemDb());
        StorageTree storage = new(store.GetTrieStore(Contract.ToAccountPath.ToHash256()), LimboLogs.Instance);
        for (int slot = 0; slot < slots; slot++) storage.Set((UInt256)slot, ((UInt256)(slot + 1)).ToMinimalBigEndian());
        storage.Commit();

        StateTree state = new(store.GetTrieStore(null), LimboLogs.Instance);
        state.Set(Contract, new Account(1, 1).WithChangedStorageRoot(storage.RootHash));
        state.Commit();

        StorageNodeCollector collector = new();
        new PatriciaTree(store.GetTrieStore(null), LimboLogs.Instance).Accept(collector, state.RootHash, new VisitingOptions { MaxDegreeOfParallelism = 1 });
        collector.Nodes.Sort(static (a, b) => a.Path.CompareTo(b.Path));
        return collector.Nodes;
    }

    private static int SlotsUnder(in TreePath path, int slots)
    {
        int count = 0;
        for (int slot = 0; slot < slots; slot++)
        {
            ValueHash256 key = ValueKeccak.Zero;
            StorageTree.ComputeKeyWithLookup((UInt256)slot, ref key);
            if (new TreePath(key, 64).Truncate(path.Length) == path) count++;
        }

        return count;
    }

    private static void WriteSlots(IPersistence.IWriteBatch batch, int slots)
    {
        for (int slot = 0; slot < slots; slot++) batch.SetStorage(Contract, (UInt256)slot, (UInt256)(slot + 1));
    }

    private static void WriteNodes(IPersistence.IWriteBatch batch, List<(TreePath Path, byte[] Rlp)> nodes)
    {
        ValueHash256 address = Contract.ToAccountPath;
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
