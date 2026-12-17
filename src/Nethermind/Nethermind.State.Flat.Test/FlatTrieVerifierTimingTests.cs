// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Threading;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;
using static Nethermind.State.Flat.Test.FlatTrieVerifierStreamingTests;

namespace Nethermind.State.Flat.Test;

/// <summary>Times the rebuild of the tries from flat against the trie walk on a generated state in RocksDB.</summary>
[Explicit("Timing only: seeds millions of slots in a temporary RocksDB")]
[NonParallelizable]
public class FlatTrieVerifierTimingTests
{
    [Test]
    public void Time_StreamingAgainstTrieWalk(
        [Values(TrieNodeLayout.Full, TrieNodeLayout.LeafElided, TrieNodeLayout.Bucketed)] TrieNodeLayout layout,
        [Values(20_000)] int accounts,
        [Values(100)] int slotsPerAccount)
    {
        StorageTrieBuckets.ResetNotBucketCache();
        using TempPath directory = TempPath.GetTempDirectory();
        using IContainer configs = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        RocksDbFactory factory = new(configs.Resolve<IRocksDbConfigFactory>(), configs.Resolve<IDbConfig>(),
            new HyperClockCacheWrapper(), new RealFileSystem(), LimboLogs.Instance, directory.Path);
        using IColumnsDb<FlatDbColumns> db = factory.CreateColumnsDb<FlatDbColumns>(new DbSettings(DbNames.Flat, DbNames.Flat));
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance);

        Stopwatch seed = Stopwatch.StartNew();
        NodeStorage nodeStorage = new(new MemDb());
        StateTree stateTree = new(new RawScopedTrieStore(nodeStorage), LimboLogs.Instance);
        long slots = 0;
        for (int index = 0; index < accounts; index++)
        {
            Hash256 path = Keccak.Compute(index.ToString());
            int count = index % 1_000 == 0 ? slotsPerAccount * 500 : slotsPerAccount;
            StorageTree storageTree = new(new RawScopedTrieStore(nodeStorage, path), LimboLogs.Instance);
            for (int slot = 0; slot < count; slot++)
            {
                storageTree.Set((UInt256)slot, ((UInt256)(index * 1_000_000L + slot + 1)).ToBigEndian().WithoutLeadingZeros());
            }

            storageTree.Commit();
            slots += count;
            stateTree.Set(path, new Account((ulong)index, (UInt256)(index + 1), storageTree.RootHash, Keccak.OfAnEmptyString));
        }

        stateTree.Commit();
        Hash256 stateRoot = stateTree.RootHash;
        new Importer(nodeStorage, persistence, LimboLogs.Instance).Copy(new StateId(1, stateRoot)).GetAwaiter().GetResult();
        if (layout == TrieNodeLayout.Full) WriteEveryNode(nodeStorage, stateRoot, db);
        else if (layout == TrieNodeLayout.Bucketed) new StorageTrieBucketizer(db, new FlatDbConfig { Layout = FlatLayout.Flat }, LimboLogs.Instance).Run();
        db.Flush();
        seed.Stop();
        Report($"{layout}: {accounts:N0} accounts, {slots:N0} slots seeded in {seed.Elapsed}");

        TimeSpan cpu = Process.GetCurrentProcess().TotalProcessorTime;
        Stopwatch streaming = Stopwatch.StartNew();
        FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), persistence, LimboLogs.Instance, directory.Path);
        bool isOk = verifier.VerifySyncedState(Build.A.BlockHeader.WithNumber(1).WithStateRoot(stateRoot).TestObject, CancellationToken.None);
        streaming.Stop();
        Report($"{layout}: streaming {streaming.Elapsed} (cpu {Process.GetCurrentProcess().TotalProcessorTime - cpu}, {Environment.ProcessorCount} cpus), {verifier.Stats}");
        cpu = Process.GetCurrentProcess().TotalProcessorTime;

        StorageTrieBuckets.ResetNotBucketCache();
        Stopwatch walk = Stopwatch.StartNew();
        FlatTrieVerifier walkVerifier = new(LimboLogs.Instance);
        bool walkIsOk;
        using (IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync))
        using (IPersistence.IPersistenceReader trieReader = persistence.CreateReader(ReaderFlags.Sync | ReaderFlags.FullScan))
        {
            walkIsOk = walkVerifier.Verify(reader, new ReaderTrieStore(trieReader, null), stateRoot, CancellationToken.None);
        }

        walk.Stop();
        Report($"{layout}: trie walk {walk.Elapsed} (cpu {Process.GetCurrentProcess().TotalProcessorTime - cpu}), {walkVerifier.Stats}");

        streaming.Restart();
        Assert.That(verifier.VerifySyncedState(Build.A.BlockHeader.WithNumber(1).WithStateRoot(stateRoot).TestObject, CancellationToken.None), Is.True);
        streaming.Stop();
        Report($"{layout}: streaming again {streaming.Elapsed}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.True);
            Assert.That(walkIsOk, Is.True);
            Assert.That(verifier.Stats, Is.EqualTo(walkVerifier.Stats));
        }
    }

    /// <summary>Appends <paramref name="line"/> to <c>flat-verifier-timing.txt</c> in the temporary directory, as the test runner keeps no progress output.</summary>
    private static void Report(string line) =>
        System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "flat-verifier-timing.txt"), line + Environment.NewLine);

    /// <summary>Writes every node of the state as it is, so leaves the persistence elides are stored too.</summary>
    private static void WriteEveryNode(NodeStorage nodeStorage, Hash256 stateRoot, IColumnsDb<FlatDbColumns> db)
    {
        NodeWriter writer = new(db);
        new PatriciaTree(new RawScopedTrieStore(nodeStorage), LimboLogs.Instance).Accept(writer, stateRoot, new VisitingOptions { MaxDegreeOfParallelism = 1 });
    }

    private sealed class NodeWriter(IColumnsDb<FlatDbColumns> db) : ITreeVisitor<TreePathContextWithStorage>
    {
        public bool IsFullDbScan => true;
        public bool ShouldVisit(in TreePathContextWithStorage nodeContext, in ValueHash256 nextNode) => true;
        public void VisitTree(in TreePathContextWithStorage nodeContext, in ValueHash256 rootHash) { }
        public void VisitMissingNode(in TreePathContextWithStorage nodeContext, in ValueHash256 nodeHash) =>
            throw new InvalidOperationException($"Missing node {nodeHash} at {nodeContext.Path}");
        public void VisitBranch(in TreePathContextWithStorage nodeContext, TrieNode node) => Write(nodeContext, node);
        public void VisitExtension(in TreePathContextWithStorage nodeContext, TrieNode node) => Write(nodeContext, node);
        public void VisitLeaf(in TreePathContextWithStorage nodeContext, TrieNode node) => Write(nodeContext, node);
        public void VisitAccount(in TreePathContextWithStorage nodeContext, TrieNode node, in AccountStruct account) { }

        private void Write(in TreePathContextWithStorage nodeContext, TrieNode node)
        {
            if (node.FullRlp.Length < Hash256.Size && nodeContext.Path.Length != 0) return;

            TreePath path = nodeContext.Path;
            if (nodeContext.Storage is { } address)
            {
                db.GetColumnDb(path.Length <= 15 ? FlatDbColumns.StorageNodes : FlatDbColumns.FallbackNodes)
                    .PutSpan(StorageNodeKey(address.ValueHash256, path), node.FullRlp.AsSpan());
            }
            else
            {
                db.GetColumnDb(path.Length switch { <= 5 => FlatDbColumns.StateTopNodes, <= 15 => FlatDbColumns.StateNodes, _ => FlatDbColumns.FallbackNodes })
                    .PutSpan(StateNodeKey(path), node.FullRlp.AsSpan());
            }
        }
    }
}
