// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.State.Flat;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Proofs;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using Testably.Abstractions;

namespace Nethermind.Benchmarks.State;

/// <summary>
/// eth_getProof with storage keys on a persisted RocksDB flat DB, by <see cref="FlatTrieLayout.StorageTrieBucketSize"/>:
/// the walk <see cref="FlatStateReader"/> runs for the RPC, over a fresh reader per proof, for contracts of several storage sizes.
/// </summary>
/// <remarks>
/// One state is written once with every trie node stored, then copied and converted to each bucket size, so the layouts
/// hold the same data; their proofs are checked to be byte-identical when built and at each setup. The DBs are kept under
/// <c>NETHERMIND_PROOF_BENCH_DB</c> (the temp folder by default) and reused by later processes.
/// Each iteration proves <see cref="ContractsPerIteration"/> random contracts of each size; per-proof latency and allocation
/// are printed as <c>PROOFSTATS</c> lines at cleanup, as BenchmarkDotNet reports only the mean over a whole iteration.
/// A cold iteration reopens the DB after dropping its files from the page cache (Linux only); a warm one first proves the same
/// contracts once on other readers; a repeat one proves each contract twice on one reader and times the second.
/// </remarks>
[MemoryDiagnoser]
[WarmupCount(WarmupIterations)]
[IterationCount(MeasuredIterations)]
[InvocationCount(1)]
public class StorageProofBucketBenchmark
{
    private const int WarmupIterations = 1;
    private const int MeasuredIterations = 15;
    private const int ContractsPerIteration = 32;
    private const string BuildVersion = "complete-v1";

    private static readonly int[] GroupSlots = [1, 5, 20, 31, 100, 1000];
    private static readonly int[] BucketSizes = [0, 16, 31];
    private static readonly bool Small = Environment.GetEnvironmentVariable("NETHERMIND_PROOF_BENCH_SMALL") == "1";
    private static readonly int ContractsPerGroup = Small ? 8 : 256;
    private static readonly int FillerAccounts = Small ? 1_000 : 300_000;
    private static readonly ILogger Logger = NullLogManager.Instance.GetClassLogger<StorageProofBucketBenchmark>();

    public enum ProofMode
    {
        Cold,
        Warm,
        Repeat,
    }

    [Params(0, 16, 31)]
    public int BucketSize { get; set; }

    /// <summary>Storage keys requested; a contract with fewer slots adds keys it does not hold.</summary>
    [Params(1, 10)]
    public int Keys { get; set; }

    [Params(ProofMode.Cold, ProofMode.Warm, ProofMode.Repeat)]
    public ProofMode Mode { get; set; }

    private string _root = null!;
    private Store _store = null!;
    private Hash256 _stateRoot = null!;
    private int _iteration;
    private (Address Address, UInt256[] Keys, int Group)[] _batch = [];
    private readonly List<List<(double Micros, long Bytes)>[]> _samples = [];

    [GlobalSetup]
    public void Setup()
    {
        _root = Environment.GetEnvironmentVariable("NETHERMIND_PROOF_BENCH_DB")
            ?? Path.Combine(Path.GetTempPath(), Small ? "nethermind-proof-bucket-bench-small" : "nethermind-proof-bucket-bench");
        if (!File.Exists(Path.Combine(_root, BuildVersion)))
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
            Build(_root);
        }

        _store = Store.Open(Path.Combine(_root, LayoutDir(BucketSize)), LayoutOf(BucketSize));
        using (IPersistence.IPersistenceReader reader = _store.Persistence.CreateReader()) _stateRoot = reader.CurrentState.StateRoot.ToCommitment();
        string expected = File.ReadAllText(Path.Combine(_root, "digest"));
        string actual = Digest(_store, _stateRoot);
        if (actual != expected) throw new InvalidOperationException($"Proofs of bucket size {BucketSize} differ from the full layout: {actual} != {expected}");
        Console.WriteLine($"// PROOFCHECK bucket={BucketSize} identical to full layout, digest {actual}");
    }

    [IterationSetup]
    public void PrepareIteration()
    {
        _batch = PickBatch(_iteration++, Keys);
        if (Mode == ProofMode.Cold)
        {
            _store.Dispose();
            if (OperatingSystem.IsLinux())
            {
                foreach (string file in Directory.EnumerateFiles(Path.Combine(_root, LayoutDir(BucketSize)), "*", SearchOption.AllDirectories))
                    DropFromPageCache(file);
            }

            _store = Store.Open(Path.Combine(_root, LayoutDir(BucketSize)), LayoutOf(BucketSize));
        }
        else
        {
            foreach ((Address address, UInt256[] keys, int _) in _batch)
            {
                using ReadOnlySnapshotBundle bundle = OpenBundle(_store.Persistence);
                Prove(bundle, _stateRoot, address, keys);
            }
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _store.Dispose();
        List<List<(double Micros, long Bytes)>[]> measured = _samples.Count > MeasuredIterations ? _samples[^MeasuredIterations..] : _samples;
        for (int group = 0; group < GroupSlots.Length; group++)
        {
            double[] micros = [.. measured.SelectMany(iteration => iteration[group]).Select(static s => s.Micros).Order()];
            long[] bytes = [.. measured.SelectMany(iteration => iteration[group]).Select(static s => s.Bytes).Order()];
            if (micros.Length == 0) continue;
            Console.WriteLine(
                $"// PROOFSTATS bucket={BucketSize} mode={Mode} keys={Keys} slots={GroupSlots[group]} n={micros.Length} " +
                $"median_us={Percentile(micros, 0.5):F1} p90_us={Percentile(micros, 0.9):F1} p99_us={Percentile(micros, 0.99):F1} " +
                $"mean_us={micros.Average():F1} alloc_median_B={Percentile(bytes, 0.5)} alloc_p99_B={Percentile(bytes, 0.99)}");
        }
    }

    [Benchmark]
    public int Prove()
    {
        List<(double Micros, long Bytes)>[] samples = [.. GroupSlots.Select(static _ => new List<(double, long)>())];
        _samples.Add(samples);
        int nodes = 0;
        foreach ((Address address, UInt256[] keys, int group) in _batch)
        {
            using ReadOnlySnapshotBundle bundle = OpenBundle(_store.Persistence);
            if (Mode == ProofMode.Repeat) Prove(bundle, _stateRoot, address, keys);

            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            AccountProof proof = Prove(bundle, _stateRoot, address, keys);
            double micros = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            samples[group].Add((micros, GC.GetAllocatedBytesForCurrentThread() - allocated));
            nodes += proof.StorageProofs[0].Proof.Length;
        }

        return nodes;
    }

    /// <summary>Opens the bundle <see cref="FlatStateReader"/> reads persisted state with, over a reader of its own as the cached reader hands out.</summary>
    private static ReadOnlySnapshotBundle OpenBundle(IPersistence persistence) =>
        new(new SnapshotPooledList(0), new RefCountingPersistenceReader(persistence.CreateReader(), Logger), recordDetailedMetrics: false,
            PersistedSnapshotStack.Empty(), bufferPin: null);

    /// <summary>Collects a proof as eth_getProof does: <see cref="FlatStateReader"/> runs the collector over the bundle.</summary>
    private static AccountProof Prove(ReadOnlySnapshotBundle bundle, Hash256 stateRoot, Address address, UInt256[] keys)
    {
        AccountProofCollector collector = new(address, keys);
        new NodeRecordBufferVisitor<TreePathContextWithStorage>(bundle, bundle.StateSnapshot, new TreeVisitorAdapter<TreePathContextWithStorage>(collector),
            VisitingOptions.Default, null).Accept(stateRoot, null);
        return collector.BuildResult();
    }

    /// <summary>The contracts an iteration proves, the same for every bucket size: <see cref="ContractsPerIteration"/> of each size, interleaved.</summary>
    private static (Address Address, UInt256[] Keys, int Group)[] PickBatch(int iteration, int keys)
    {
        Random random = new(iteration * 7919 + keys);
        int[][] picks = [.. GroupSlots.Select(_ => Enumerable.Range(0, ContractsPerGroup).OrderBy(_ => random.Next()).Take(ContractsPerIteration).ToArray())];
        List<(Address, UInt256[], int)> batch = [];
        for (int i = 0; i < picks[0].Length; i++)
        {
            for (int group = 0; group < GroupSlots.Length; group++)
                batch.Add((ContractAddress(group, picks[group][i]), RequestKeys(random, GroupSlots[group], keys), group));
        }

        return [.. batch];
    }

    /// <summary>Distinct slots the contract holds, then slots past its last when it holds fewer than <paramref name="count"/>.</summary>
    private static UInt256[] RequestKeys(Random random, int slots, int count)
    {
        IEnumerable<int> held = Enumerable.Range(0, slots).OrderBy(_ => random.Next()).Take(count);
        return [.. held.Concat(Enumerable.Range(slots, Math.Max(0, count - slots))).Select(static slot => (UInt256)slot)];
    }

    private static string LayoutDir(int bucketSize) => $"b{bucketSize}";

    private static FlatTrieLayout LayoutOf(int bucketSize) => new(ElideStorageLeaves: true, ElideStateLeaves: true, bucketSize);

    private static Address ContractAddress(int group, int index) => new(Keccak.Compute($"contract-{group}-{index}").Bytes[..Address.Size]);

    private static Address FillerAddress(int index) => new(Keccak.Compute($"filler-{index}").Bytes[..Address.Size]);

    /// <summary>A storage word as contracts hold them: small counters, addresses and hashes.</summary>
    private static UInt256 SlotValue(Random random)
    {
        int length = random.Next(3) switch { 0 => random.Next(1, 5), 1 => Address.Size, _ => 32 };
        byte[] bytes = new byte[length];
        random.NextBytes(bytes);
        bytes[0] |= 1;
        return new UInt256(bytes, isBigEndian: true);
    }

    /// <summary>A keccak over every proof of every contract with ten keys, the same for any layout holding the same state.</summary>
    private static string Digest(Store store, Hash256 stateRoot)
    {
        KeccakHash hash = KeccakHash.Create();
        for (int group = 0; group < GroupSlots.Length; group++)
        {
            Random random = new(group);
            for (int index = 0; index < ContractsPerGroup; index++)
            {
                using ReadOnlySnapshotBundle bundle = OpenBundle(store.Persistence);
                AccountProof proof = Prove(bundle, stateRoot, ContractAddress(group, index), RequestKeys(random, GroupSlots[group], 10));
                if (proof.StorageRoot == Keccak.EmptyTreeHash || proof.StorageProofs.Any(static p => p.Proof.Length == 0))
                    throw new InvalidOperationException($"Contract {index} of size {GroupSlots[group]} has no storage proof");
                foreach (byte[] node in proof.Proof) hash.Update(node);
                foreach (StorageProof storageProof in proof.StorageProofs)
                {
                    foreach (byte[] node in storageProof.Proof) hash.Update(node);
                    hash.Update(storageProof.Value?.ToArray() ?? []);
                }
            }
        }

        return Convert.ToHexString(hash.Hash);
    }

    private static void Build(string root)
    {
        Stopwatch watch = Stopwatch.StartNew();
        string full = Path.Combine(root, "full");
        Hash256 stateRoot;
        using (Store store = Store.Open(full, FlatTrieLayout.Full))
        {
            BasePersistence.WriteTrieLayout(store.Db.GetColumnDb(FlatDbColumns.Metadata), FlatTrieLayout.Full);
            stateRoot = WriteState(store.Persistence);
            foreach (FlatDbColumns column in Enum.GetValues<FlatDbColumns>()) store.Db.GetColumnDb(column).Compact();
            Console.WriteLine($"// PROOFBUILD full state {stateRoot} written in {watch.Elapsed}: " +
                $"{store.Db.GetColumnDb(FlatDbColumns.StorageNodes).GetAll().Count()} stored storage nodes, DB {DirectorySize(full) / 1024 / 1024} MiB");
        }

        foreach (int bucketSize in BucketSizes)
        {
            string target = Path.Combine(root, LayoutDir(bucketSize));
            CopyDirectory(full, target);
            using Store store = Store.Open(target, FlatTrieLayout.Full);
            new FlatTrieLayoutConverter(store.Db, NullLogManager.Instance).Convert(FlatTrieLayout.Full, LayoutOf(bucketSize));
            foreach (FlatDbColumns column in Enum.GetValues<FlatDbColumns>()) store.Db.GetColumnDb(column).Compact();
            Console.WriteLine($"// PROOFBUILD bucket={bucketSize} converted at {watch.Elapsed}: {store.Db.GetColumnDb(FlatDbColumns.StorageNodes).GetAll().Count()} " +
                $"stored storage nodes, DB {DirectorySize(target) / 1024 / 1024} MiB");
        }

        string? digest = null;
        foreach (int bucketSize in BucketSizes.Prepend(-1))
        {
            using Store store = bucketSize < 0 ? Store.Open(full, FlatTrieLayout.Full) : Store.Open(Path.Combine(root, LayoutDir(bucketSize)), LayoutOf(bucketSize));
            string layoutDigest = Digest(store, stateRoot);
            Console.WriteLine($"// PROOFBUILD bucket={(bucketSize < 0 ? "full" : bucketSize)} digest {layoutDigest}");
            if (digest is not null && layoutDigest != digest) throw new InvalidOperationException($"Proofs of bucket size {bucketSize} differ from the full layout");
            digest ??= layoutDigest;
        }

        Directory.Delete(full, recursive: true);
        File.WriteAllText(Path.Combine(root, "digest"), digest);
        File.WriteAllText(Path.Combine(root, BuildVersion), "");
        Console.WriteLine($"// PROOFBUILD done in {watch.Elapsed}");
    }

    /// <summary>Writes contracts of every size and the filler accounts, with every trie node, as sync batches.</summary>
    /// <returns>The state root.</returns>
    private static Hash256 WriteState(IPersistence persistence)
    {
        BatchSink sink = new(persistence);
        Random random = new(42);
        StateTree state = new(new SinkTrieStore(sink, null), LimboLogs.Instance);
        for (int group = 0; group < GroupSlots.Length; group++)
        {
            for (int index = 0; index < ContractsPerGroup; index++)
            {
                Address address = ContractAddress(group, index);
                StorageTree storage = new(new SinkTrieStore(sink, address.ToAccountPath.ToCommitment()), LimboLogs.Instance);
                for (int slot = 0; slot < GroupSlots[group]; slot++)
                {
                    UInt256 value = SlotValue(random);
                    storage.Set((UInt256)slot, value.ToMinimalBigEndian());
                    sink.Batch.SetStorage(address, (UInt256)slot, value);
                    sink.Count();
                }

                storage.Commit();
                Account account = new Account(1, (UInt256)(index + 1)).WithChangedStorageRoot(storage.RootHash).WithChangedCodeHash(Keccak.Compute(address.Bytes));
                state.Set(address, account);
                sink.Batch.SetAccount(address, account);
                sink.Count();
            }
        }

        for (int index = 0; index < FillerAccounts; index++)
        {
            Address address = FillerAddress(index);
            Account account = new((UInt256)(index + 1));
            state.Set(address, account);
            sink.Batch.SetAccount(address, account);
            sink.Count();
        }

        state.Commit();
        Hash256 stateRoot = state.RootHash;
        sink.Dispose();
        persistence.CreateWriteBatch(StateId.PreGenesis, new StateId(1, stateRoot)).Dispose();
        return stateRoot;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(directory.Replace(source, target));
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(source, target));
    }

    private static long DirectorySize(string path) =>
        Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(static file => new FileInfo(file).Length);

    private static double Percentile(double[] sorted, double p) => sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];

    private static long Percentile(long[] sorted, double p) => sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];

    private static void DropFromPageCache(string path)
    {
        const int readOnly = 0;
        const int dontNeed = 4;
        int fd = OpenFile(path, readOnly);
        if (fd < 0) return;
        _ = FAdvise(fd, 0, 0, dontNeed);
        _ = CloseFile(fd);
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int OpenFile(string path, int flags);

    [DllImport("libc", EntryPoint = "posix_fadvise")]
    private static extern int FAdvise(int fd, long offset, long length, int advice);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseFile(int fd);

    /// <summary>A flat RocksDB on disk with the production column options and a small block cache of its own.</summary>
    private sealed class Store : IDisposable
    {
        private readonly HyperClockCacheWrapper _blockCache;

        private Store(IColumnsDb<FlatDbColumns> db, IPersistence persistence, HyperClockCacheWrapper blockCache)
        {
            Db = db;
            Persistence = persistence;
            _blockCache = blockCache;
        }

        public IColumnsDb<FlatDbColumns> Db { get; }
        public IPersistence Persistence { get; }

        public static Store Open(string path, FlatTrieLayout layout)
        {
            Directory.CreateDirectory(path);
            DbConfig dbConfig = new();
            RocksDbConfigFactory configFactory = new(dbConfig, new PruningConfig(), new TestHardwareInfo(8L * 1024 * 1024 * 1024), NullLogManager.Instance, validateConfig: false);
            HyperClockCacheWrapper blockCache = new(32UL * 1024 * 1024);
            RocksDbFactory factory = new(configFactory, dbConfig, blockCache, new RealFileSystem(), NullLogManager.Instance, path);
            IColumnsDb<FlatDbColumns> db = factory.CreateColumnsDb<FlatDbColumns>(new DbSettings(nameof(DbNames.Flat), DbNames.Flat));
            return new Store(db, new RocksDbPersistence(db, NullLogManager.Instance, NullTrieNodeLog.Instance, trieLayout: layout), blockCache);
        }

        public void Dispose()
        {
            Db.Dispose();
            _blockCache.Dispose();
        }
    }

    /// <summary>The sync write batch the trie commits and flat writes go to, replaced every so many writes to bound its size.</summary>
    private sealed class BatchSink(IPersistence persistence) : IDisposable
    {
        private const int WritesPerBatch = 200_000;
        private int _writes;

        public IPersistence.IWriteBatch Batch { get; private set; } = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);

        public void Count()
        {
            if (++_writes < WritesPerBatch) return;
            Batch.Dispose();
            Batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
            _writes = 0;
        }

        public void Dispose() => Batch.Dispose();
    }

    /// <summary>A trie store a new trie commits to the sink through, storing every node it references by hash, and the root.</summary>
    private sealed class SinkTrieStore(BatchSink sink, Hash256? address) : IScopedTrieStore, ICommitter
    {
        public TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) => new(NodeType.Unknown, hash);
        public byte[]? LoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) => throw new InvalidOperationException("The trie is built in memory");
        public byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) => null;
        public ITrieNodeResolver GetStorageTrieNodeResolver(Hash256? storageAddress) => new SinkTrieStore(sink, storageAddress);
        public INodeStorage.KeyScheme Scheme => INodeStorage.KeyScheme.HalfPath;
        public ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) => this;

        public TrieNode CommitNode(ref TreePath path, TrieNode node)
        {
            if (node.FullRlp.Length < Hash256.Size && path.Length != 0) return node;
            if (address is null) sink.Batch.SetStateTrieNode(path, node.FullRlp.AsSpan());
            else sink.Batch.SetStorageTrieNode(address.ValueHash256, path, node.FullRlp.AsSpan());
            sink.Count();
            return node;
        }

        public void Dispose() { }
    }
}
