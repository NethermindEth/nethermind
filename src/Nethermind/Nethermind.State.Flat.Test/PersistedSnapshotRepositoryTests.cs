// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using System;
using System.IO;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.PersistedSnapshots.Storage;
using Nethermind.Trie;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test;

[TestFixture]
public class PersistedSnapshotRepositoryTests
{
    private string _testDir = null!;
    private ResourcePool _pool = null!;
    private INodeRecordBuffer _buffer = null!;

    [SetUp]
    public void SetUp()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"nethermind_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDir);
        _pool = new ResourcePool(new FlatDbConfig());
        _buffer = FlatTestHelpers.NewTestBuffer();
    }

    [TearDown]
    public void TearDown()
    {
        _buffer.Dispose();
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, recursive: true);
    }

    private Snapshot CreateTestSnapshot(StateId from, StateId to, Address? account = null, UInt256 balance = default)
    {
        SnapshotContent content = new();
        if (account is not null)
            content.Accounts[account] = Build.An.Account.WithBalance(balance == 0 ? 1000 : balance).TestObject;
        return new Snapshot(from, to, content, _pool, ResourcePool.Usage.MainBlockProcessing, null);
    }

    [Test]
    public void TryAcquire_WhenObservedSnapshotIsRetired_UsesCurrentEntry([Values] bool replace)
    {
        using FlatTestContainer tier = new(arenaFileSizeBytes: 4096);
        StateId parent = new(0, Keccak.EmptyTreeHash);
        StateId state = new(1, Keccak.Compute("lease-replacement"));
        using Snapshot source = CreateTestSnapshot(parent, state, TestItem.AddressA);
        PersistedSnapshotBucket bucket = new(tier.Resolve<ISnapshotCatalog>(), SnapshotTier.PersistedBase, LimboLogs.Instance.GetClassLogger<PersistedSnapshotBucket>());
        bool RemoveFrom(Func<ArrayPoolList<PersistedSnapshot>, bool> remove)
        {
            using ArrayPoolList<PersistedSnapshot> removed = new(1);
            bool any = remove(removed);
            tier.Repository.ReclaimRemoved(removed);
            return any;
        }
        try
        {
            using (PersistedSnapshot original = tier.ConvertToPersistedBase(source))
            {
                bucket.Add(state, original);
                Assert.That(RemoveFrom(removed => tier.Repository.RemovePersistedStateExact(state, removed)), Is.True);
            }
            Assert.That(bucket.TryGet(state, out PersistedSnapshot? observed), Is.True);
            PersistedSnapshot? retired = observed;
            void Retire(PersistedSnapshot current)
            {
                if (replace)
                {
                    using PersistedSnapshot replacement = new(parent, state, current.Reservation, tier.Blobs,
                        SnapshotTier.PersistedBase, RefCountedBloomFilter.AlwaysTrue());
                    Assert.That(bucket.Replace(state, replacement), Is.True);
                }
                else
                {
                    Assert.That(RemoveFrom(removed => bucket.RemoveExact(state, removed)), Is.True);
                }
                Assert.That(retired!.TryAcquire(), Is.False, "the observed instance must have drained before acquisition");
            }
            Retire(observed!);
            bool acquired = bucket.TryAcquire(state, ref observed);
            Assert.That(bucket.TryLease(state, out PersistedSnapshot? fresh), Is.EqualTo(replace));
            fresh?.Dispose();
            using (observed)
            {
                Assert.That(acquired, Is.EqualTo(replace), "replacement must not look like a missing snapshot");
                if (replace)
                {
#pragma warning disable NUnit2045 // The lease must remain valid before removing its repository entry.
                    Assert.That(observed, Is.Not.SameAs(retired));
#pragma warning restore NUnit2045
                    Assert.That(RemoveFrom(removed => bucket.RemoveExact(state, removed)), Is.True);
                    Assert.That(observed!.TryGetAccount(TestItem.AddressA, out Account? account), Is.True);
                    Assert.That(account!.Balance, Is.EqualTo((UInt256)1000), "the acquired lease must keep the replacement readable after removal");
                }
                else
                {
                    Assert.That(observed, Is.Null);
                }
            }
        }
        finally
        {
            bucket.DisposeAndClear();
        }
    }

    [Test]
    public void PersistSnapshot_And_Query()
    {
        using FlatTestContainer tier = new(arenaFileSizeBytes: 4096);
        SnapshotRepository repo = tier.Repository;

        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("1"));
        Snapshot snap = CreateTestSnapshot(s0, s1, TestItem.AddressA);

        tier.ConvertToPersistedBase(snap).Dispose();
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(repo.PersistedSnapshotCount, Is.EqualTo(1));
#pragma warning restore NUnit2045

        Assert.That(repo.TryLeasePersistedState(s1, SnapshotTier.PersistedBase, out PersistedSnapshot? persisted), Is.True);
        Assert.That(persisted!.From, Is.EqualTo(s0));
        Assert.That(persisted.To, Is.EqualTo(s1));
        Assert.That(persisted.TryGetAccount(TestItem.AddressA, out Account? decoded), Is.True);
        Assert.That(decoded!.Balance, Is.EqualTo((UInt256)1000));
        persisted.Dispose();
    }

    /// <summary>
    /// Regression for PersistedSnapshotBucket.Add: it must not re-enter the bucket's non-reentrant
    /// <see cref="System.Threading.Lock"/> via Set (that deadlocked), and an overwrite at an existing
    /// <c>To</c> must dispose the displaced snapshot and roll its accounting back net-zero (not
    /// double-count). Converting the same (From, To) twice drives that overwrite path: a regressed
    /// deadlock would hang this test, and a double-count would make PersistedSnapshotCount == 2.
    /// </summary>
    [Test]
    public void ConvertToPersistedBase_DuplicateTo_OverwritesNetZero_AndNewestWins()
    {
        using FlatTestContainer tier = new(arenaFileSizeBytes: 4096);
        SnapshotRepository repo = tier.Repository;

        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("1"));

        tier.ConvertToPersistedBase(CreateTestSnapshot(s0, s1, TestItem.AddressA, 1000)).Dispose();
        tier.ConvertToPersistedBase(CreateTestSnapshot(s0, s1, TestItem.AddressA, 2000)).Dispose();

#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(repo.PersistedSnapshotCount, Is.EqualTo(1), "overwrite must be net-zero, not double-counted");
#pragma warning restore NUnit2045
        Assert.That(repo.TryLeasePersistedState(s1, SnapshotTier.PersistedBase, out PersistedSnapshot? persisted), Is.True);
        Assert.That(persisted!.TryGetAccount(TestItem.AddressA, out Account? acct), Is.True);
        Assert.That(acct!.Balance, Is.EqualTo((UInt256)2000), "the second (newest) snapshot must win the overwrite");
        persisted.Dispose();
    }

    [Test]
    public void NewerSnapshot_OverridesOlderValue()
    {
        using FlatTestContainer tier = new(arenaFileSizeBytes: 4096);
        SnapshotRepository repo = tier.Repository;

        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("1"));
        StateId s2 = new(2, Keccak.Compute("2"));

        TreePath path = FlatTestHelpers.CanonicalPath(Keccak.Compute("path"), 4);
        byte[] rlp1 = FlatTestHelpers.LeafRlp(0xC0);
        byte[] rlp2 = FlatTestHelpers.LeafRlp(0xC1, 0x80);

        INodeRecordBufferPin bufferRetain1 = _buffer.PinHead();
        SnapshotContent content1 = new();
        content1.SetStateNodeRlp(_buffer, path, rlp1);
        using Snapshot snap1 = new(s0, s1, content1, _pool, ResourcePool.Usage.MainBlockProcessing, bufferRetain1);

        INodeRecordBufferPin bufferRetain2 = _buffer.PinHead();
        SnapshotContent content2 = new();
        content2.SetStateNodeRlp(_buffer, path, rlp2);
        using Snapshot snap2 = new(s1, s2, content2, _pool, ResourcePool.Usage.MainBlockProcessing, bufferRetain2);

        tier.ConvertToPersistedBase(snap1).Dispose();
        tier.ConvertToPersistedBase(snap2).Dispose();

#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(repo.TryLeasePersistedState(s2, SnapshotTier.PersistedBase, out PersistedSnapshot? newest), Is.True);
#pragma warning restore NUnit2045
        Assert.That(newest!.TryLoadStateNodeRlp(path, out byte[]? result), Is.True);
        Assert.That(result, Is.EqualTo(rlp2));
        newest.Dispose();
    }

    [Test]
    public void LoadFromCatalog_RestoresSnapshots()
    {
        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("1"));
        MemDb catalogDb = new();

        using (FlatTestContainer tier1 = new(arenaFileSizeBytes: 4096, baseDbPath: _testDir, catalogDb: catalogDb))
        {
            SnapshotRepository repo = tier1.Repository;
            Snapshot snap = CreateTestSnapshot(s0, s1, TestItem.AddressA);
            tier1.ConvertToPersistedBase(snap).Dispose();
        }

        using (FlatTestContainer tier2 = new(arenaFileSizeBytes: 4096, baseDbPath: _testDir, catalogDb: catalogDb))
        {
            SnapshotRepository repo = tier2.Repository;
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
            Assert.That(repo.PersistedSnapshotCount, Is.EqualTo(1));
#pragma warning restore NUnit2045
            Assert.That(repo.TryLeasePersistedState(s1, SnapshotTier.PersistedBase, out PersistedSnapshot? snapshot), Is.True);
            snapshot!.Dispose();
        }
    }

    [Test]
    public void ConvertSnapshot_RoundTrip_AllDataCategories()
    {
        using FlatTestContainer tier = new(arenaFileSizeBytes: 4096);
        SnapshotRepository repo = tier.Repository;

        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("1"));

        Address acctAddr = TestItem.AddressA;
        Address selfDestructAddr = TestItem.AddressB;
        Address storageAddr = TestItem.AddressC;
        UInt256 slotIndex = (UInt256)42;
        byte[] slotBytes = new byte[32];
        slotBytes[31] = 0xAB;
        slotBytes[30] = 0xCD;
        UInt256 slotValue = new(slotBytes, isBigEndian: true);

        TreePath statePath = FlatTestHelpers.CanonicalPath(Keccak.Compute("state_path"), 4);
        byte[] stateRlp = FlatTestHelpers.LeafRlp(0xC2, 0x80, 0x80);
        Hash256 storageTrieAddr = Keccak.Compute("storage_trie_addr");
        TreePath storagePath = FlatTestHelpers.CanonicalPath(Keccak.Compute("storage_path"), 6);
        byte[] storageRlp = FlatTestHelpers.LeafRlp(0xC1, 0x80);

        INodeRecordBufferPin bufferPin = _buffer.PinHead();
        SnapshotContent content = new();
        content.Accounts[acctAddr] = Build.An.Account.WithBalance(500).TestObject;
        content.Storages[(storageAddr, slotIndex)] = slotValue;
        content.SelfDestructedStorageAddresses[selfDestructAddr] = false;
        content.SetStateNodeRlp(_buffer, statePath, stateRlp);
        content.SetStorageNodeRlp(_buffer, storageTrieAddr, storagePath, storageRlp);
        using Snapshot snap = new(s0, s1, content, _pool, ResourcePool.Usage.MainBlockProcessing, bufferPin);

        tier.ConvertToPersistedBase(snap).Dispose();

        Assert.That(repo.TryLeasePersistedState(s1, SnapshotTier.PersistedBase, out PersistedSnapshot? persisted), Is.True);
        using PersistedSnapshot _ = persisted!;

#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(persisted!.TryGetAccount(acctAddr, out Account? account), Is.True);
#pragma warning restore NUnit2045
        Assert.That(account, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(account!.Balance, Is.EqualTo((UInt256)500));

            Assert.That(persisted.TryGetSlot(storageAddr, slotIndex, out UInt256? readSlot), Is.True);
            Assert.That(readSlot.GetValueOrDefault().ToBigEndian(), Is.EqualTo(slotBytes));

            Assert.That(persisted.TryGetSelfDestructFlag(selfDestructAddr), Is.Not.Null);

            Assert.That(persisted.TryLoadStateNodeRlp(statePath, out byte[]? stateResult), Is.True);
            Assert.That(stateResult, Is.EqualTo(stateRlp));

            Assert.That(persisted.TryLoadStorageNodeRlp(storageTrieAddr.ValueHash256, storagePath, out byte[]? storageResult), Is.True);
            Assert.That(storageResult, Is.EqualTo(storageRlp));
        }
    }

    [Test]
    public void RemoveStatesUntil_RemovesOldSnapshots()
    {
        using FlatTestContainer tier = new(arenaFileSizeBytes: 4096);
        SnapshotRepository repo = tier.Repository;

        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("1"));
        StateId s2 = new(2, Keccak.Compute("2"));
        StateId s3 = new(3, Keccak.Compute("3"));

        Snapshot snap1 = CreateTestSnapshot(s0, s1, TestItem.AddressA);
        Snapshot snap2 = CreateTestSnapshot(s1, s2, TestItem.AddressB);
        Snapshot snap3 = CreateTestSnapshot(s2, s3, TestItem.AddressC);

        tier.ConvertToPersistedBase(snap1).Dispose();
        tier.ConvertToPersistedBase(snap2).Dispose();
        tier.ConvertToPersistedBase(snap3).Dispose();
        Assert.That(repo.PersistedSnapshotCount, Is.EqualTo(3));

        // Remove states until block 2 (removes snap1 with To=1)
        repo.RemovePersistedStatesUntil(2);
        Assert.That(repo.PersistedSnapshotCount, Is.EqualTo(2));
    }

    [Test]
    public void ManyBaseSnapshots_ShareUnderlyingFiles([Values(100, 1000)] int count)
    {
        // Regression for the old "Blob arena id space exhausted (65535 arenas per tier)"
        // bug: ids were minted per base-conversion call, so 65k base
        // snapshots used 65k blob arena ids. Per-file ids pack many writers into one file —
        // file count stays bounded under steady state.
        using FlatTestContainer tier = new(arenaFileSizeBytes: 64 * 1024);
        SnapshotRepository repo = tier.Repository;

        StateId prev = new(0, Keccak.EmptyTreeHash);
        for (int i = 1; i <= count; i++)
        {
            StateId next = new((ulong)i, Keccak.Compute($"s{i}"));
            Snapshot snap = CreateTestSnapshot(prev, next, TestItem.Addresses[i % TestItem.Addresses.Length]);
            tier.ConvertToPersistedBase(snap).Dispose();
            prev = next;
        }

        Assert.That(repo.PersistedSnapshotCount, Is.EqualTo(count));
        // Files stay packed: bounded by max file size / typical write size, not by snapshot count.
        int blobFileCount = Directory.GetFiles(Path.Combine(tier.BaseDbPath, "persistedSnapshot", "blob"), "blob_*.bin").Length;
        Assert.That(blobFileCount, Is.LessThan(count),
            "expected many base snapshots to share blob arena files");
    }

    [TestCase(true, TestName = "ConvertSnapshot_RecordsBlobRange(with trie nodes)")]
    [TestCase(false, TestName = "ConvertSnapshot_RecordsBlobRange(no trie nodes)")]
    public void ConvertSnapshot_RecordsBlobRange(bool withTrieNode)
    {
        using FlatTestContainer tier = new(arenaFileSizeBytes: 64 * 1024);
        SnapshotRepository repo = tier.Repository;

        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("1"));
        INodeRecordBufferPin bufferPin = _buffer.PinHead();
        SnapshotContent content = new();
        content.Accounts[TestItem.AddressA] = Build.An.Account.WithBalance(1000).TestObject;
        if (withTrieNode)
            content.SetStateNodeRlp(_buffer, FlatTestHelpers.CanonicalPath(Keccak.Compute("p"), 4), FlatTestHelpers.LeafRlp(0xC2, 0x80, 0x80));

        using Snapshot snapshot = new(s0, s1, content, _pool, ResourcePool.Usage.MainBlockProcessing, bufferPin);
        using PersistedSnapshot persisted = tier.ConvertToPersistedBase(snapshot);

        if (withTrieNode)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(persisted.BlobRange.IsEmpty, Is.False, "a base snapshot with trie nodes records a non-empty blob range");
                Assert.That(persisted.BlobRange.Length, Is.GreaterThan(0));
            }
        }
        else
        {
            Assert.That(persisted.BlobRange.IsEmpty, Is.True, "a base snapshot with no trie nodes has no blob region");
        }
    }

    [TestCase(true, TestName = "BlobRange_SurvivesReloadViaMetadata(with trie nodes)")]
    [TestCase(false, TestName = "BlobRange_SurvivesReloadViaMetadata(no trie nodes)")]
    public void BlobRange_SurvivesReloadViaMetadata(bool withTrieNode)
    {
        // The blob range lives in the snapshot's own metadata table (blob_range key), not the
        // catalog, so it must round-trip a restart: read back by the PersistedSnapshot ctor.
        MemDb catalogDb = new();

        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("1"));

        using (FlatTestContainer tier1 = new(arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir, catalogDb: catalogDb))
        {
            SnapshotRepository repo1 = tier1.Repository;
            INodeRecordBufferPin bufferPin = _buffer.PinHead();
            SnapshotContent content = new();
            content.Accounts[TestItem.AddressA] = Build.An.Account.WithBalance(1000).TestObject;
            if (withTrieNode)
                content.SetStateNodeRlp(_buffer, FlatTestHelpers.CanonicalPath(Keccak.Compute("p"), 4), FlatTestHelpers.LeafRlp(0xC2, 0x80, 0x80));
            using Snapshot snapshot = new(s0, s1, content, _pool, ResourcePool.Usage.MainBlockProcessing, bufferPin);
            tier1.ConvertToPersistedBase(snapshot).Dispose();
        }

        using FlatTestContainer tier2 = new(arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir, catalogDb: catalogDb);
        SnapshotRepository repo2 = tier2.Repository;

        Assert.That(repo2.TryLeasePersistedState(s1, SnapshotTier.PersistedBase, out PersistedSnapshot? reloaded), Is.True);
        using (reloaded)
            Assert.That(reloaded!.BlobRange.IsEmpty, Is.EqualTo(!withTrieNode),
                "the base's blob range must round-trip a restart via its metadata table");
    }

    [Test]
    public void LeaseBaseSnapshotsInRange_ReturnsBasesTilingWindow()
    {
        using FlatTestContainer tier = new(arenaFileSizeBytes: 64 * 1024);
        SnapshotRepository repo = tier.Repository;

        StateId[] ids = new StateId[4];
        ids[0] = new(0, Keccak.EmptyTreeHash);
        for (int i = 1; i < 4; i++)
        {
            ids[i] = new((ulong)i, Keccak.Compute($"s{i}"));
            tier.ConvertToPersistedBase(
                CreateTestSnapshot(ids[i - 1], ids[i], TestItem.Addresses[i])).Dispose();
        }

        using PersistedSnapshotList bases = repo.LeaseBaseSnapshotsInRange(ids[0], ids[3]);
        Assert.That(bases.Count, Is.EqualTo(3));
        // Walk-back order: newest first.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bases[0].To, Is.EqualTo(ids[3]));
            Assert.That(bases[^1].From, Is.EqualTo(ids[0]));
        }
    }

    /// <summary>
    /// Regression for the ReconstructBloom pass inside LoadFromCatalog: after a restart, a bloom is
    /// rebuilt only for the widest snapshot covering each range and shared across it. The CompactSized
    /// covering (0, 4] holds every address written across the four bases, and each contained base adopts
    /// that one wide bloom (the same instance) rather than the AlwaysTrue placeholder or its own.
    /// </summary>
    [Test]
    public void LoadFromCatalog_ReconstructsBloom_SharedFromWidest()
    {
        StateId[] ids = new StateId[5];
        ids[0] = new(0, Keccak.EmptyTreeHash);
        for (int i = 1; i <= 4; i++) ids[i] = new((ulong)i, Keccak.Compute($"s{i}"));

        MemDb catalogDb = new();

        // Session 1: 4 bases + a CompactSize=4 CompactSized covering all 4 of them.
        using (FlatTestContainer tier1 = new(
            arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir, catalogDb: catalogDb,
            configure: b => b.AddSingleton<ICompactionSchedule>(ScheduleHelper.CreateWithOffset(new FlatDbConfig { CompactSize = 4 }, 0))))
        {
            SnapshotRepository repo = tier1.Repository;
            for (int i = 1; i <= 4; i++)
                tier1.ConvertToPersistedBase(
                    CreateTestSnapshot(ids[i - 1], ids[i], TestItem.Addresses[i - 1])).Dispose();

            tier1.Compactor.DoCompactCompactSized(ids[4]);  // CompactSized at To=4 covering (0, 4]
        }

        // Session 2: reload. LoadFromCatalog now auto-calls ReconstructBloom.
        using FlatTestContainer tier2 = new(arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir, catalogDb: catalogDb);
        SnapshotRepository repo2 = tier2.Repository;

        // With the v7 (To, depth)-keyed catalog the base at ids[4] survives alongside the
        // CompactSized at the same To — both buckets must lease independently.
        Assert.That(repo2.TryLeasePersistedState(ids[4], SnapshotTier.PersistedCompactSized, out PersistedSnapshot? compactSizedAt4), Is.True);
        using (compactSizedAt4)
        {
            // The widest snapshot covering (0, 4] — the chain's starting snapshot. Its bloom is rebuilt
            // from its own merged table and holds every address written across the four bases.
            BloomFilter shared = compactSizedAt4!.Bloom;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(shared.Count, Is.GreaterThan(0),
                    "ReconstructBloom must have built a real bloom for the widest (starting) snapshot");
                Assert.That(compactSizedAt4.From.BlockNumber, Is.EqualTo(0));
                Assert.That(compactSizedAt4.To.BlockNumber, Is.EqualTo(4));
            }
            for (int i = 1; i <= 4; i++)
            {
                ulong key = PersistedSnapshotBloomBuilder.AddressKey(TestItem.Addresses[i - 1]);
                Assert.That(shared.MightContain(key), Is.True,
                    $"AddressKey for base {i} must be in the widest snapshot's merged bloom");
            }

            // Each contained base adopts the widest snapshot's bloom (the same instance), not its own.
            for (int i = 1; i <= 4; i++)
            {
                Assert.That(repo2.TryLeasePersistedState(ids[i], SnapshotTier.PersistedBase, out PersistedSnapshot? baseAt), Is.True,
                    $"base at ids[{i}] must round-trip under v7");
                using (baseAt)
                    Assert.That(ReferenceEquals(baseAt!.Bloom, shared), Is.True,
                        $"base {i} must share the widest snapshot's bloom");
            }
        }
    }

    /// <summary>
    /// A base and a CompactSized snapshot sharing the same To are distinct catalog entries —
    /// the depth (snapshot size) differentiates them — so both round-trip independently across a
    /// reload: SnapshotCount on reload equals the number of <c>Add</c> calls in the prior session.
    /// </summary>
    [Test]
    public void LoadFromCatalog_RoundTripsBaseAndCompactSizedAtSameTo()
    {
        StateId[] ids = new StateId[5];
        ids[0] = new(0, Keccak.EmptyTreeHash);
        for (int i = 1; i <= 4; i++) ids[i] = new((ulong)i, Keccak.Compute($"s{i}"));

        MemDb catalogDb = new();

        using (FlatTestContainer tier1 = new(
            arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir, catalogDb: catalogDb,
            configure: b => b.AddSingleton<ICompactionSchedule>(ScheduleHelper.CreateWithOffset(new FlatDbConfig { CompactSize = 4 }, 0))))
        {
            SnapshotRepository repo = tier1.Repository;
            for (int i = 1; i <= 4; i++)
                tier1.ConvertToPersistedBase(
                    CreateTestSnapshot(ids[i - 1], ids[i], TestItem.Addresses[i - 1])).Dispose();

            tier1.Compactor.DoCompactCompactSized(ids[4]);

            Assert.That(repo.PersistedSnapshotCount, Is.EqualTo(5), "session 1 must hold 4 bases + 1 CompactSized");
        }

        using FlatTestContainer tier2 = new(arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir, catalogDb: catalogDb);
        SnapshotRepository repo2 = tier2.Repository;

        Assert.That(repo2.PersistedSnapshotCount, Is.EqualTo(5),
            "all five snapshots (4 bases + 1 CompactSized at the last base's To) must round-trip under v7");
        for (int i = 1; i <= 4; i++)
        {
            Assert.That(repo2.TryLeasePersistedState(ids[i], SnapshotTier.PersistedBase, out PersistedSnapshot? b), Is.True,
                $"base at ids[{i}] must survive reload");
            b!.Dispose();
        }
        Assert.That(repo2.TryLeasePersistedState(ids[4], SnapshotTier.PersistedCompactSized, out PersistedSnapshot? compactSized), Is.True);
        compactSized!.Dispose();
    }

    /// <summary>
    /// Exercise the parallel-then-serial split in <c>LoadFromCatalog</c>: build enough
    /// snapshots in session 1 to spread across multiple <see cref="System.Threading.Tasks.Parallel.ForEach"/>
    /// partitions, reload in session 2, and verify the parallel construction + serial
    /// sorted-set rebuild preserves: snapshot count, per-bucket leasability, ordered-id
    /// invariants (the From/To chain reachable via <c>LeaseBaseSnapshotsInRange</c>), and the
    /// ReconstructBloom end-state (snapshots in a compacted range share that range's bloom).
    /// Stays below <c>ParallelLoadThreshold</c> so the progress logger is bypassed —
    /// that codepath is a one-line gate we trust by inspection.
    /// </summary>
    [Test]
    public void LoadFromCatalog_Parallel_PreservesOrderingAndDicts()
    {
        const int N = 32;
        StateId[] ids = new StateId[N + 1];
        ids[0] = new(0, Keccak.EmptyTreeHash);
        for (int i = 1; i <= N; i++) ids[i] = new((ulong)i, Keccak.Compute($"s{i}"));

        MemDb catalogDb = new();

        using (FlatTestContainer tier1 = new(
            arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir, catalogDb: catalogDb,
            configure: b => b.AddSingleton<ICompactionSchedule>(ScheduleHelper.CreateWithOffset(new FlatDbConfig { CompactSize = 8 }, 0))))
        {
            SnapshotRepository repo = tier1.Repository;
            for (int i = 1; i <= N; i++)
                tier1.ConvertToPersistedBase(
                    CreateTestSnapshot(ids[i - 1], ids[i], TestItem.Addresses[(i - 1) % TestItem.Addresses.Length])).Dispose();

            // Throw in two CompactSized snapshots (CompactSize=8) at boundaries 8 and 16 so the
            // catalog has multi-bucket entries that exercise the bucket-routing branch
            // in the parallel LoadSnapshot.
            tier1.Compactor.DoCompactCompactSized(ids[8]);
            tier1.Compactor.DoCompactCompactSized(ids[16]);
        }

        using FlatTestContainer tier2 = new(arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir, catalogDb: catalogDb);
        SnapshotRepository repo2 = tier2.Repository;

        Assert.That(repo2.PersistedSnapshotCount, Is.EqualTo(N + 2));
        for (int i = 1; i <= N; i++)
        {
            Assert.That(repo2.TryLeasePersistedState(ids[i], SnapshotTier.PersistedBase, out PersistedSnapshot? b), Is.True, $"base ids[{i}] missing");
            b!.Dispose();
        }
        Assert.That(repo2.TryLeasePersistedState(ids[8], SnapshotTier.PersistedCompactSized, out PersistedSnapshot? p8), Is.True);
        p8!.Dispose();
        Assert.That(repo2.TryLeasePersistedState(ids[16], SnapshotTier.PersistedCompactSized, out PersistedSnapshot? p16), Is.True);
        p16!.Dispose();

        // Ordered-id invariant: the bases tile the whole (0, N] window via their From chain.
        // Catches a missing or mis-routed sorted-set entry.
        using (PersistedSnapshotList chain = repo2.LeaseBaseSnapshotsInRange(ids[0], ids[N]))
            Assert.That(chain.Count, Is.EqualTo(N), "every base must be reachable via the From chain");

        // Bloom end-state: a bloom is rebuilt for the widest snapshot covering each range and shared
        // across it — base ids[1] adopts the CompactSized covering (0, 8] rather than carrying its own.
        Assert.That(repo2.TryLeasePersistedState(ids[8], SnapshotTier.PersistedCompactSized, out PersistedSnapshot? compactSizedAt8), Is.True);
        using (compactSizedAt8)
        {
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
            Assert.That(compactSizedAt8!.Bloom.Count, Is.GreaterThan(0), "CompactSized at ids[8] must have a real bloom");
#pragma warning restore NUnit2045
            Assert.That(repo2.TryLeasePersistedState(ids[1], SnapshotTier.PersistedBase, out PersistedSnapshot? baseAt1), Is.True);
            using (baseAt1)
                Assert.That(ReferenceEquals(baseAt1!.Bloom, compactSizedAt8.Bloom), Is.True,
                    "base ids[1] must share the CompactSized's bloom");
        }
    }

    // With bloom disabled (bits-per-key 0) the loader's Convert path uses the AlwaysTrue
    // sentinel and ReconstructBloom returns early on restart — data must still survive.
    [Test]
    public void LoadFromCatalog_BloomDisabled_SkipsReconstructionButDataSurvives()
    {
        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("nb1"));
        MemDb catalogDb = new();

        using (FlatTestContainer tier1 = new(
            config: new FlatDbConfig { PersistedSnapshotBloomBitsPerKey = 0 },
            arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir, catalogDb: catalogDb))
        {
            tier1.ConvertToPersistedBase(CreateTestSnapshot(s0, s1, TestItem.AddressA)).Dispose();
        }

        using FlatTestContainer tier2 = new(
            config: new FlatDbConfig { PersistedSnapshotBloomBitsPerKey = 0 },
            arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir, catalogDb: catalogDb);

        Assert.That(tier2.Repository.TryLeasePersistedState(s1, SnapshotTier.PersistedBase, out PersistedSnapshot? p), Is.True);
        using (p)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(p!.Bloom.Count, Is.EqualTo(0), "bloom disabled → AlwaysTrue sentinel, no reconstruction");
                Assert.That(p.TryGetAccount(TestItem.AddressA, out _), Is.True, "data must survive restart with bloom disabled");
            }
        }
    }

    // With validation enabled, Convert runs PersistedSnapshotUtils.ValidatePersistedSnapshot
    // on the freshly written base; a valid snapshot must convert and round-trip without throwing.
    [Test]
    public void ConvertToPersistedBase_WithValidationEnabled_RoundTrips()
    {
        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("val1"));

        using FlatTestContainer tier = new(
            config: new FlatDbConfig { ValidatePersistedSnapshot = true },
            arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir);

        using PersistedSnapshot p = tier.ConvertToPersistedBase(CreateTestSnapshot(s0, s1, TestItem.AddressA, 77));
#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
        Assert.That(p.TryGetAccount(TestItem.AddressA, out Account? acc), Is.True);
#pragma warning restore NUnit2045
        Assert.That(acc!.Balance, Is.EqualTo((UInt256)77));
    }

    // A converted base records a contiguous trie-RLP blob run, so its blob-range advise calls
    // hit the non-empty fadvise branch (a no-op against the test arena, but must not throw).
    [Test]
    public void AdviseBlobRange_OnConvertedBaseWithTrieNodes_DoesNotThrow()
    {
        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("blob1"));
        using FlatTestContainer tier = new(arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir);

        INodeRecordBufferPin bufferPin = _buffer.PinHead();
        SnapshotContent content = new();
        Nethermind.Trie.TreePath path = FlatTestHelpers.CanonicalPath(Keccak.Compute("bp"), 4);
        content.SetStateNodeRlp(_buffer, path, FlatTestHelpers.LeafRlp(0xC2, 0x80, 0x80));
        using Snapshot snapshot = new(s0, s1, content, _pool, ResourcePool.Usage.MainBlockProcessing, bufferPin);
        using PersistedSnapshot p = tier.ConvertToPersistedBase(snapshot);

        Assert.DoesNotThrow(() => p.AdviseWillNeedBlobRange());
        Assert.DoesNotThrow(() => p.AdviseDontNeedBlobRange());
        Assert.That(p.TryLoadStateNodeRlp(path, out _), Is.True);
    }

    // End-to-end-ish read-through: a base converted with a REAL bloom (default config),
    // wrapped in a PersistedSnapshotStack, resolves a present account/slot and skips absent
    // addresses — exercising the stack's real-bloom gate (MightContain == false → continue).
    [Test]
    public void Stack_RealBloom_AdmitsPresentSkipsAbsentAddresses()
    {
        StateId s0 = new(0, Keccak.EmptyTreeHash);
        StateId s1 = new(1, Keccak.Compute("rb1"));
        using FlatTestContainer tier = new(arenaFileSizeBytes: 64 * 1024, baseDbPath: _testDir);

        SnapshotContent content = new();
        content.Accounts[TestItem.AddressA] = Build.An.Account.WithBalance(123).TestObject;
        byte[] slot = new byte[32]; slot[31] = 0x55;
        content.Storages[(TestItem.AddressA, (UInt256)1)] = new UInt256(slot, isBigEndian: true);
        PersistedSnapshot persisted = tier.ConvertToPersistedBase(
            new Snapshot(s0, s1, content, _pool, ResourcePool.Usage.MainBlockProcessing, null));

        PersistedSnapshotList list = new(1) { persisted };
        using PersistedSnapshotStack stack = new(list, recordDetailedMetrics: false);

#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
        Assert.That(stack.TryGetAccount(TestItem.AddressA, out Account? a), Is.True);
#pragma warning restore NUnit2045
        Assert.That(a!.Balance, Is.EqualTo((UInt256)123));
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
        Assert.That(stack.TryGetSlot(TestItem.AddressA, (UInt256)1, -1, start, out UInt256? sv), Is.True);
#pragma warning restore NUnit2045
        Assert.That(sv!.Value.ToBigEndian().AsSpan()[^1], Is.EqualTo((byte)0x55));

        // Absent addresses: the real bloom excludes them (or the snapshot misses) → fall through.
        foreach (Address absent in new[] { TestItem.AddressB, TestItem.AddressC, TestItem.AddressD, TestItem.AddressE, TestItem.AddressF })
            Assert.That(stack.TryGetAccount(absent, out _), Is.False, $"{absent} must not resolve");
    }
}
