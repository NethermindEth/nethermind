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
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test;

public class FlatTrieLayoutTests
{
    private static readonly FlatTrieLayout AllElided = new(ElideStorageLeaves: true, ElideStateLeaves: true, StorageTrieBucketSize: 16);

    [TestCase(false, false, 0)]
    [TestCase(true, false, 0)]
    [TestCase(true, true, 0)]
    [TestCase(true, true, 16)]
    public void New_db_keeps_the_layout_it_was_created_with(bool storageLeaves, bool stateLeaves, int bucketSize)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        FlatTrieLayout created = Resolve(db, Config(storageLeaves, stateLeaves, bucketSize));
        WriteState(db, created);

        FlatDbConfig other = Config(!storageLeaves, !stateLeaves, bucketSize == 0 ? 8 : 0);
        other.ConvertTrieLayout = true;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(created, Is.EqualTo(new FlatTrieLayout(storageLeaves, stateLeaves, bucketSize)));
            Assert.That(Resolve(db, Config(false, false, 0)), Is.EqualTo(created));
            FlatTrieLayout converted = FlatTrieLayout.FromConfig(other);
            Assert.That(Resolve(db, other), Is.EqualTo(FlatTrieLayoutConverter.CanConvert(created, converted) ? converted : created),
                "only a conversion to a layout eliding more changes it");
        }
    }

    [Test]
    public void Db_without_a_record_is_full_unless_converted([Values] bool convert)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        (List<(TreePath Path, byte[] Rlp)> stateNodes, List<(TreePath Path, byte[] Rlp)> storageNodes) = WriteState(db, FlatTrieLayout.Full);

        FlatDbConfig config = Config(true, true, 16);
        config.ConvertTrieLayout = convert;
        FlatTrieLayout layout = Resolve(db, config);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(layout, Is.EqualTo(convert ? AllElided : FlatTrieLayout.Full));
            Assert.That(Resolve(db, Config(false, false, 0)), Is.EqualTo(layout), "the layout is recorded");
            Assert.That(CountStoredLeaves(db), convert ? Is.Zero : Is.Positive);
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

    [Test]
    public void Bucket_size_out_of_range_is_rejected([Values(-1, FlatTrieLayout.MaxStorageTrieBucketSize + 1)] int bucketSize) =>
        Assert.That(() => FlatTrieLayout.FromConfig(Config(false, false, bucketSize)), Throws.InstanceOf<Core.Exceptions.InvalidConfigurationException>());

    private static FlatDbConfig Config(bool storageLeaves, bool stateLeaves, int bucketSize) => new()
    {
        Layout = FlatLayout.Flat,
        ElideStorageLeaves = storageLeaves,
        ElideStateLeaves = stateLeaves,
        StorageTrieBucketSize = bucketSize,
    };

    private static FlatTrieLayout Resolve(SnapshotableMemColumnsDb<FlatDbColumns> db, IFlatDbConfig config) =>
        FlatTrieLayout.Resolve(db, config, LimboLogs.Instance);

    /// <summary>Writes a state of many accounts, one with storage, through a block batch of a persistence in <paramref name="layout"/>.</summary>
    private static (List<(TreePath Path, byte[] Rlp)> StateNodes, List<(TreePath Path, byte[] Rlp)> StorageNodes) WriteState(
        SnapshotableMemColumnsDb<FlatDbColumns> db, FlatTrieLayout layout)
    {
        const int accounts = 200, slots = 40;
        RawTrieStore store = new(new TestMemDb());
        Address contract = TestItem.AddressA;
        StorageTree storage = new(store.GetTrieStore(contract.ToAccountPath.ToHash256()), LimboLogs.Instance);
        for (int slot = 0; slot < slots; slot++) storage.Set((UInt256)slot, ((UInt256)(slot + 1)).ToMinimalBigEndian());
        storage.Commit();

        StateTree state = new(store.GetTrieStore(null), LimboLogs.Instance);
        Dictionary<Address, Account> written = [];
        written[contract] = new Account(1, 1).WithChangedStorageRoot(storage.RootHash);
        for (int i = 0; i < accounts; i++) written[Address.FromNumber((UInt256)(i + 1))] = new Account((ulong)i, (UInt256)(i * 7 + 1));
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

    private static int CountStoredLeaves(SnapshotableMemColumnsDb<FlatDbColumns> db) =>
        new[] { FlatDbColumns.StateTopNodes, FlatDbColumns.StateNodes, FlatDbColumns.StorageNodes, FlatDbColumns.FallbackNodes }
            .Sum(column => db.GetColumnDb(column).GetAll().Count(kv => kv.Value is not null && StorageLeafElision.IsLeaf(kv.Value)));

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
