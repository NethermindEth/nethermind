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
    [TestCase(false, false, 0)]
    [TestCase(true, true, 0)]
    [TestCase(true, true, 16)]
    public void Time_StreamingAgainstTrieWalk(bool elideStorageLeaves, bool elideStateLeaves, int storageTrieBucketSize)
    {
        const int accounts = 20_000;
        const int slotsPerAccount = 100;
        FlatTrieLayout layout = new(elideStorageLeaves, elideStateLeaves, storageTrieBucketSize);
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
        if (layout != FlatTrieLayout.Full) new FlatTrieLayoutConverter(db, LimboLogs.Instance).Convert(FlatTrieLayout.Full, layout);
        db.Flush();
        persistence = new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: layout);
        seed.Stop();
        Report($"{layout}: {accounts:N0} accounts, {slots:N0} slots seeded in {seed.Elapsed}");

        TimeSpan cpu = Process.GetCurrentProcess().TotalProcessorTime;
        Stopwatch streaming = Stopwatch.StartNew();
        FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), persistence, LimboLogs.Instance, directory.Path);
        bool isOk = verifier.VerifySyncedState(Build.A.BlockHeader.WithNumber(1).WithStateRoot(stateRoot).TestObject, CancellationToken.None);
        streaming.Stop();
        Report($"{layout}: streaming {streaming.Elapsed} (cpu {Process.GetCurrentProcess().TotalProcessorTime - cpu}, {Environment.ProcessorCount} cpus), {verifier.Stats}");
        cpu = Process.GetCurrentProcess().TotalProcessorTime;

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
}
