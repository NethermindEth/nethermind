// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Threading;
using Nethermind.Logging;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.Store.Test;

public class PatriciaTrieWitnessGeneratorTests
{
    [Test]
    public void Nested_witness_walk_shares_and_restores_worker_budget([Range(0, 2)] int budget, [Values] bool parallelize)
    {
        Scenario scenario = MakeFuzz(seed: 101, size: 6000);
        (TestMemDb db, Hash256 root) = BuildTrie(scenario.Existing);
        HashSet<Hash256AsKey> expected = RunGenerator(db, root, scenario, parallelize: false);
        using ParallelUnbalancedWork.WorkerScope? outer = budget == 0 ? null : ParallelUnbalancedWork.BeginWorkerScope(budget);
        int expectedBudget = budget != 0 ? budget : parallelize ? Core.Cpu.RuntimeInformation.ProcessorCount : 0;
        CollectingSink sink = new(() => Assert.That(ParallelUnbalancedWork.WorkerScheduler.Current?.Concurrency ?? 0, Is.EqualTo(expectedBudget)));

        PatriciaTrieWitnessGenerator.Generate(new RawScopedTrieStore(new TestNodeStorage(db)), root, BuildEntries(scenario), sink, parallelize);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sink.Nodes.Keys.Order(), Is.EqualTo(expected.Order()));
            Assert.That(ParallelUnbalancedWork.WorkerScope.Current, Is.SameAs(outer));
        }
    }

    /// <summary>
    /// The generator must report exactly the pre-state nodes a real execution touches, using a read-capturing store
    /// that replays the reads and deletions as the ground truth.
    /// </summary>
    [TestCaseSource(nameof(WitnessCases))]
    public void Witness_matches_capture_during_mutation(Scenario scenario)
    {
        (TestMemDb db, Hash256 root) = BuildTrie(scenario.Existing);

        HashSet<Hash256AsKey> oracle = CaptureDuringMutation(db, root, scenario, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(RunGenerator(db, root, scenario, parallelize: false).Order(), Is.EqualTo(oracle.Order()));
            Assert.That(RunGenerator(db, root, scenario, parallelize: true).Order(), Is.EqualTo(oracle.Order()));
        }
    }

    /// <summary>
    /// The witness must be self-sufficient: a verifier holding only the generated nodes can serve every read and
    /// re-apply every write to recompute the post-state root, without ever hitting a missing node.
    /// </summary>
    [TestCaseSource(nameof(WitnessCases))]
    public void Witness_alone_serves_reads_and_writes(Scenario scenario)
    {
        (TestMemDb db, Hash256 root) = BuildTrie(scenario.Existing);

        Hash256 expectedRoot = ApplyWrites(new RawScopedTrieStore(new TestNodeStorage(db)), root, scenario, out Dictionary<Hash256AsKey, byte[]> readValues);

        // Rebuild a store holding ONLY the witness nodes; Nodes are addressed by their hash.
        Dictionary<Hash256AsKey, byte[]> witness = CollectWitness(db, root, scenario);
        TestNodeStorage witnessStorage = new(new TestMemDb());
        foreach ((Hash256AsKey hash, byte[] rlp) in witness)
        {
            witnessStorage.Set(null, TreePath.Empty, new ValueHash256(hash.Value.Bytes), rlp);
        }

        IScopedTrieStore witnessStore = new RawScopedTrieStore(witnessStorage);
        PatriciaTree tree = new(witnessStore, LimboLogs.Instance) { RootHash = root };

        foreach (Hash256 key in scenario.Reads)
        {
            byte[] value = tree.Get(key.Bytes).ToArray();
            Assert.That(value, Is.EqualTo(readValues[key]), $"read mismatch for {key}");
        }

        foreach ((Hash256 key, byte[]? value) in scenario.Writes) tree.Set(key.Bytes, value!);
        foreach (Hash256 key in scenario.Deletes) tree.Set(key.Bytes, (byte[])null!);
        tree.UpdateRootHash();

        Assert.That(tree.RootHash, Is.EqualTo(expectedRoot));
    }

    /// <summary>Regression for the EEST <c>witness_state_replay_order</c> tests.</summary>
    [Test]
    public void Upsert_before_delete_does_not_capture_collapse_sibling()
    {
        // a and b branch at nibble 3 vs 5 under prefix "12"; c takes a fresh slot (nibble 7).
        Hash256 a = Hash("1234000000000000000000000000000000000000000000000000000000000000");
        Hash256 b = Hash("1256000000000000000000000000000000000000000000000000000000000000");
        Hash256 c = Hash("1278000000000000000000000000000000000000000000000000000000000000");
        byte[] valC = Bytes.FromHexString("cc");

        (TestMemDb db, Hash256 root) = BuildTrie([(a, Bytes.FromHexString("aa")), (b, Bytes.FromHexString("bb"))]);

        HashSet<Hash256AsKey> upsertFirst = CaptureOrdered(db, root, (c, valC), (a, null));
        HashSet<Hash256AsKey> deleteFirst = CaptureOrdered(db, root, (a, null), (c, valC));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleteFirst.Count, Is.GreaterThan(upsertFirst.Count), "scenario must be order-sensitive");

            Assert.That(RunGenerator(db, root,
                [new(a, PatriciaTrieWitnessGenerator.AccessType.Delete), new(c, PatriciaTrieWitnessGenerator.AccessType.Upsert)]),
                Is.EquivalentTo(upsertFirst));

            Assert.That(RunGenerator(db, root,
                [new(a, PatriciaTrieWitnessGenerator.AccessType.Delete), new(c, PatriciaTrieWitnessGenerator.AccessType.Read)]),
                Is.EquivalentTo(deleteFirst));
        }
    }

    private static HashSet<Hash256AsKey> RunGenerator(TestMemDb db, Hash256 root, PatriciaTrieWitnessGenerator.PathEntry[] entries)
    {
        CollectingSink sink = new();
        PatriciaTrieWitnessGenerator.Generate(new RawScopedTrieStore(new TestNodeStorage(db)), root, entries, sink);
        return [.. sink.Nodes.Keys];
    }

    private static HashSet<Hash256AsKey> CaptureOrdered(TestMemDb db, Hash256 root, params (Hash256 key, byte[]? value)[] ops)
    {
        CapturingScopedTrieStore store = new(new RawScopedTrieStore(new TestNodeStorage(db)));
        PatriciaTree tree = new(store, LimboLogs.Instance) { RootHash = root };
        foreach ((Hash256 key, byte[]? value) in ops) tree.Set(key.Bytes, value!);
        tree.UpdateRootHash();
        return [.. store.Captured.Keys];
    }

    private static HashSet<Hash256AsKey> RunGenerator(TestMemDb db, Hash256 root, Scenario scenario, bool parallelize)
    {
        CollectingSink sink = new();
        IScopedTrieStore store = new RawScopedTrieStore(new TestNodeStorage(db));
        PatriciaTrieWitnessGenerator.Generate(store, root, BuildEntries(scenario), sink, parallelize);
        return [.. sink.Nodes.Keys];
    }

    private static Dictionary<Hash256AsKey, byte[]> CollectWitness(TestMemDb db, Hash256 root, Scenario scenario)
    {
        CollectingSink sink = new();
        IScopedTrieStore store = new RawScopedTrieStore(new TestNodeStorage(db));
        PatriciaTrieWitnessGenerator.Generate(store, root, BuildEntries(scenario), sink);
        return sink.Nodes;
    }

    private static PatriciaTrieWitnessGenerator.PathEntry[] BuildEntries(Scenario scenario)
    {
        List<PatriciaTrieWitnessGenerator.PathEntry> entries = [];
        foreach (Hash256 key in scenario.Reads) entries.Add(new(key, PatriciaTrieWitnessGenerator.AccessType.Read));
        foreach ((Hash256 key, byte[]? _) in scenario.Writes!) entries.Add(new(key, PatriciaTrieWitnessGenerator.AccessType.Upsert));
        foreach (Hash256 key in scenario.Deletes) entries.Add(new(key, PatriciaTrieWitnessGenerator.AccessType.Delete));
        return [.. entries];
    }

    private static HashSet<Hash256AsKey> CaptureDuringMutation(TestMemDb db, Hash256 root, Scenario scenario, out Hash256 postRoot)
    {
        CapturingScopedTrieStore store = new(new RawScopedTrieStore(new TestNodeStorage(db)));
        postRoot = ApplyWrites(store, root, scenario, out _);
        return [.. store.Captured.Keys];
    }

    private static Hash256 ApplyWrites(IScopedTrieStore store, Hash256 root, Scenario scenario, out Dictionary<Hash256AsKey, byte[]> readValues)
    {
        PatriciaTree tree = new(store, LimboLogs.Instance) { RootHash = root };

        readValues = [];
        foreach (Hash256 key in scenario.Reads) readValues[key] = tree.Get(key.Bytes).ToArray();

        foreach ((Hash256 key, byte[]? value) in scenario.Writes) tree.Set(key.Bytes, value!);
        foreach (Hash256 key in scenario.Deletes) tree.Set(key.Bytes, (byte[])null!);
        tree.UpdateRootHash();
        return tree.RootHash;
    }

    private static (TestMemDb db, Hash256 root) BuildTrie(List<(Hash256 key, byte[]? value)> items)
    {
        TestMemDb db = new();
        IScopedTrieStore store = new RawScopedTrieStore(new TestNodeStorage(db));
        PatriciaTree tree = new(store, LimboLogs.Instance) { RootHash = Keccak.EmptyTreeHash };
        foreach ((Hash256 key, byte[]? value) in items) tree.Set(key.Bytes, value!);
        tree.Commit();
        return (db, tree.RootHash);
    }

    public sealed class Scenario(
        string name,
        List<(Hash256 key, byte[]? value)> existing,
        List<Hash256> reads,
        List<Hash256> deletes,
        List<(Hash256 key, byte[]? value)> writes)
    {
        public string Name { get; } = name;
        public List<(Hash256 key, byte[]? value)> Existing { get; } = existing;
        public List<Hash256> Reads { get; } = reads;
        public List<Hash256> Deletes { get; } = deletes;
        public List<(Hash256 key, byte[]? value)> Writes { get; } = writes;
        public override string ToString() => Name;
    }

    public static IEnumerable<TestCaseData> WitnessCases()
    {
        for (int seed = 0; seed < 20; seed++)
        {
            yield return Case(MakeFuzz(seed, 1 + new Random(seed).Next(800)));
        }

        // Large enough that a child branch also exceeds the parallelization threshold, exercising the nested parallel path and its flipCount + GetSpanOffset span recovery.
        yield return Case(MakeFuzz(seed: 101, size: 6000));
        yield return Case(MakeFuzz(seed: 102, size: 12000));

        // Reuse BulkSet's fixtures for their structural edge cases; a non-empty update value is a write, a null/empty one a deletion.
        int idx = 0;
        foreach (TestCaseData tc in PatriciaTreeBulkSetterTests.BulkSetTestGen())
        {
            List<(Hash256 key, byte[]? value)> existing = (List<(Hash256 key, byte[]? value)>)tc.Arguments[0]!;
            List<(Hash256 key, byte[]? value)> updates = (List<(Hash256 key, byte[]? value)>)tc.Arguments[1]!;
            List<(Hash256 key, byte[]? value)> writes = updates.Where(u => u.value is { Length: > 0 }).ToList();
            List<Hash256> deletes = updates.Where(u => u.value is null or { Length: 0 }).Select(u => u.key).ToList();
            yield return Case(new Scenario($"bulkset {idx++}: {tc.TestName}", existing, [], deletes, writes));
        }

        // Collapse: deleting one of a two-child branch's children forces the lone sibling into the witness.
        List<(Hash256, byte[]?)> twoChild =
        [
            (Hash("aaaa000000000000000000000000000000000000000000000000000000000000"), Bytes.FromHexString("01")),
            (Hash("aaaabbbb00000000000000000000000000000000000000000000000000000000"), Bytes.FromHexString("02")),
        ];
        yield return Case(new Scenario("collapse one of two", twoChild, [], [Hash("aaaa000000000000000000000000000000000000000000000000000000000000")], []));

        // Chained collapse through an extension.
        List<(Hash256, byte[]?)> chained =
        [
            (Hash("1111111111111111111111111111111111111111111111111111111111111111"), Bytes.FromHexString("01")),
            (Hash("2222222222222222222222222222222222222222222222222222222222222222"), Bytes.FromHexString("02")),
            (Hash("2233333333333333333333333333333333333333333333333333333333333333"), Bytes.FromHexString("03")),
        ];
        yield return Case(new Scenario("chained collapse", chained, [],
        [
            Hash("2222222222222222222222222222222222222222222222222222222222222222"),
            Hash("2233333333333333333333333333333333333333333333333333333333333333"),
        ], []));

        // Absent-key read and absent-key delete over a populated trie.
        List<(Hash256, byte[]?)> populated = PatriciaTreeBulkSetterTests.GenRandomOfLength(50, 99);
        yield return Case(new Scenario("absent read/delete", populated,
            [Hash("dd")], [Hash("ee")], []));

        List<(Hash256, byte[]?)> splitBase =
        [
            (Hash("1a"), Bytes.FromHexString("01")),
            (Hash("2b"), Bytes.FromHexString("02")),
        ];
        yield return Case(new Scenario("off-key insert keeps sibling out", splitBase,
            [], [Hash("1a")], [(Hash("1c"), Bytes.FromHexString("03"))]));

        List<(Hash256, byte[]?)> mixedBase = PatriciaTreeBulkSetterTests.GenRandomOfLength(40, 7);
        List<Hash256> mixedPresent = PresentKeys(mixedBase);
        yield return Case(new Scenario("mixed read/write/delete", mixedBase,
            mixedPresent.Take(5).ToList(),
            mixedPresent.Skip(5).Take(5).ToList(),
            [(Hash("abcdef0000000000000000000000000000000000000000000000000000000000"), Bytes.FromHexString("ff")),
             (mixedPresent[10], Bytes.FromHexString("aa"))]));

        static TestCaseData Case(Scenario s) => new TestCaseData(s).SetName(s.Name);
    }

    private static Scenario MakeFuzz(int seed, int size)
    {
        Random rng = new(seed);
        List<(Hash256 key, byte[]? value)> existing = PatriciaTreeBulkSetterTests.GenRandomOfLength(size, seed);
        List<Hash256> present = PresentKeys(existing);

        List<Hash256> reads = PickSubset(present, rng);
        List<Hash256> deletes = PickSubset(present, rng);

        // Sprinkle in absent keys (a disjoint random set).
        List<(Hash256 key, byte[]? value)> absent = PatriciaTreeBulkSetterTests.GenRandomOfLength(8, ~seed);
        for (int i = 0; i < rng.Next(5); i++) reads.Add(absent[i].key);
        for (int i = 0; i < rng.Next(5); i++) deletes.Add(absent[4 + i].key);

        return new Scenario($"fuzz {seed} (n={size})", existing, reads, deletes, []);
    }

    private static List<Hash256> PickSubset(List<Hash256> from, Random rng)
    {
        List<Hash256> picked = [];
        foreach (Hash256 key in from)
        {
            if (rng.NextDouble() < 0.3) picked.Add(key);
        }
        return picked;
    }

    private static List<Hash256> PresentKeys(List<(Hash256 key, byte[]? value)> items) =>
        items.Where(it => it.value is { Length: > 0 }).Select(it => it.key).Distinct().ToList();

    private static Hash256 Hash(string hex) => new(hex.Length >= 64 ? hex[..64] : hex.PadRight(64, '0'));

    private sealed class CollectingSink(Action? onAdd = null) : PatriciaTrieWitnessGenerator.ISink
    {
        private readonly object _lock = new();
        public Dictionary<Hash256AsKey, byte[]> Nodes { get; } = [];

        // Locked for the parallel walk; TryAdd asserts the "each node reported exactly once" contract.
        public void Add(in TreePath path, TrieNode node)
        {
            onAdd?.Invoke();
            byte[] rlp = node.FullRlp.ToArray()!;
            lock (_lock)
            {
                Assert.That(Nodes.TryAdd(node.Keccak!, rlp), Is.True, $"node reported more than once: {node.Keccak}");
            }
        }
    }

    /// <summary>Wraps a scoped store and records the RLP of every node whose data is loaded from the backing db.</summary>
    private sealed class CapturingScopedTrieStore(IScopedTrieStore baseStore) : IScopedTrieStore
    {
        public Dictionary<Hash256AsKey, byte[]> Captured { get; } = [];

        public TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) => baseStore.FindCachedOrUnknown(in path, hash);

        public byte[] LoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) => Capture(hash, baseStore.LoadRlp(in path, hash, flags)!);

        public byte[] TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) => Capture(hash, baseStore.TryLoadRlp(in path, hash, flags)!);

        private byte[] Capture(Hash256 hash, byte[] rlp)
        {
            if (rlp is not null) Captured[hash] = rlp;
            return rlp!;
        }

        public ITrieNodeResolver GetStorageTrieNodeResolver(Hash256? address) => baseStore.GetStorageTrieNodeResolver(address);

        public ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) => baseStore.BeginCommit(root, writeFlags);
    }
}
