// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Autofac.Core;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Int256;
using Nethermind.Init.Modules;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.State.Flat.Test;

[TestFixture]
[NonParallelizable]
public class CarryForwardCachingPersistenceTests
{
    private static readonly StateId Basis0 = new(0, Keccak.EmptyTreeHash);
    private static readonly StateId Basis1 = new(1, Keccak.EmptyTreeHash);
    private static readonly Address Address = TestItem.AddressA;

    public enum SnapshotAcquisitionFailure
    {
        None,
        WrongState,
        MetadataRead,
        UnsupportedAtomic,
        ThrowingAtomic
    }

    [Test]
    public void Failed_atomic_acquisition_releases_snapshot_and_preserves_storage(
        [Values(FlatLayout.Flat, FlatLayout.FlatInTrie)] FlatLayout layout,
        [Values(SnapshotAcquisitionFailure.WrongState, SnapshotAcquisitionFailure.MetadataRead,
            SnapshotAcquisitionFailure.UnsupportedAtomic, SnapshotAcquisitionFailure.ThrowingAtomic)] SnapshotAcquisitionFailure failure)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        FaultingSnapshotColumns columns = new(db);
        IPersistence persistence = layout == FlatLayout.Flat
            ? new RocksDbPersistence(columns, LimboLogs.Instance, NullTrieNodeLog.Instance, SnapSstIngestion.Disabled)
            : new FlatInTriePersistence(columns, LimboLogs.Instance, NullTrieNodeLog.Instance);
        Account account = new(1, 100);
        using (IPersistence.IWriteBatch seed = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync))
        {
            seed.SetAccount(Address, account);
            seed.SetStorage(Address, UInt256.One, UInt256.One);
        }
        int snapshotsBefore = columns.SnapshotsCreated;
        int disposalsBefore = columns.SnapshotDisposals;
        int acquisitionsBefore = columns.AtomicAcquisitions;
        StateId from = failure == SnapshotAcquisitionFailure.WrongState ? Basis0 : StateId.Sync;
        StateId to = failure == SnapshotAcquisitionFailure.WrongState ? Basis1 : StateId.Sync;
        columns.AcquisitionFailure = failure;
        Type expected = failure switch
        {
            SnapshotAcquisitionFailure.WrongState => typeof(InvalidOperationException),
            SnapshotAcquisitionFailure.UnsupportedAtomic => typeof(NotSupportedException),
            _ => typeof(IOException)
        };
        try
        {
            Assert.Throws(expected, () => persistence.CreateAtomicWriteBatch(from, to));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(columns.SnapshotsCreated - snapshotsBefore, Is.EqualTo(1));
                Assert.That(columns.SnapshotDisposals - disposalsBefore, Is.EqualTo(1));
                Assert.That(columns.AtomicAcquisitions - acquisitionsBefore,
                    Is.EqualTo(failure is SnapshotAcquisitionFailure.UnsupportedAtomic or SnapshotAcquisitionFailure.ThrowingAtomic ? 1 : 0));
            }
            columns.AcquisitionFailure = SnapshotAcquisitionFailure.None;
            using (IPersistence.IPersistenceReader reader = persistence.CreateReader())
            {
                UInt256 stored = default;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(reader.GetAccount(Address), Is.EqualTo(account));
                    Assert.That(reader.TryGetSlot(Address, UInt256.One, ref stored), Is.True);
                    Assert.That(stored, Is.EqualTo(UInt256.One));
                    Assert.That(reader.CurrentState, Is.EqualTo(StateId.PreGenesis));
                }
            }
            using (IPersistence.IAtomicPersistenceBatch retry = persistence.CreateAtomicWriteBatch(StateId.Sync, StateId.Sync))
            {
                retry.SetStorage(Address, UInt256.One, new UInt256(2));
                retry.Commit();
            }
            using IPersistence.IPersistenceReader after = persistence.CreateReader();
            UInt256 updated = default;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(after.GetAccount(Address), Is.EqualTo(account));
                Assert.That(after.TryGetSlot(Address, UInt256.One, ref updated), Is.True);
                Assert.That(updated, Is.EqualTo(new UInt256(2)));
            }
        }
        finally
        {
            columns.ReleaseUndisposedSnapshots();
        }
    }

    [Test]
    public async Task Closed_atomic_batch_does_not_rent_written_sets_again()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance, SnapSstIngestion.Disabled);
        await using CarryForwardCachingPersistence cache = new(persistence);
        IPersistence.IAtomicPersistenceBatch batch = cache.CreateAtomicWriteBatch(StateId.Sync, StateId.Sync);
        batch.SetAccount(Address, new Account(1, 100));
        batch.SetStorage(Address, UInt256.One, UInt256.One);
        batch.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.HasSpareWrittenAccounts, Is.True);
            Assert.That(cache.HasSpareWrittenSlots, Is.True);
        }
        Assert.Throws<ObjectDisposedException>(() => batch.SetAccount(Address, null));
        Assert.Throws<ObjectDisposedException>(() => batch.SetStorage(Address, UInt256.One, null));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.HasSpareWrittenAccounts, Is.True);
            Assert.That(cache.HasSpareWrittenSlots, Is.True);
        }
    }

    [Test]
    public Task Published_atomic_writes_invalidate_both_caches_when_snapshot_cleanup_throws() =>
        CheckPublishedWritesAfterSnapshotCleanupFailure(carryForward: true);

    [Test]
    public Task Published_atomic_writes_invalidate_cached_reader_before_caller_disposal() =>
        CheckPublishedWritesAfterSnapshotCleanupFailure(carryForward: false);

    private static async Task CheckPublishedWritesAfterSnapshotCleanupFailure(bool carryForward)
    {
        string path = Path.Combine("testdb", TestContext.CurrentContext.Test.ID);
        Directory.CreateDirectory(path);
        DbConfig config = new();
        using HyperClockCacheWrapper blockCache = new();
        RocksDbConfigFactory options = new(config, new PruningConfig(), new TestHardwareInfo(), LimboLogs.Instance, validateConfig: false);
        RocksDbFactory factory = new(options, config, blockCache, new RealFileSystem(), LimboLogs.Instance, path);
        using IColumnsDb<FlatDbColumns> db = factory.CreateColumnsDb<FlatDbColumns>(new DbSettings(DbNames.Flat, path) { DeleteOnStart = true });
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsError.Returns(true);
        ILogManager logs = new OneLoggerLogManager(new ILogger(logger));
        FaultingSnapshotColumns columns = new(db);
        RocksDbPersistence persistence = new(columns, logs, NullTrieNodeLog.Instance, SnapSstIngestion.Disabled);
        using (IPersistence.IWriteBatch initial = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.None))
        {
            initial.SetAccount(Address, new Account(1, 100));
            initial.SetStorage(Address, UInt256.One, UInt256.One);
        }

        await using CachedReaderPersistence readers = new(persistence, new NoExitSource(), logs);
        await using CarryForwardCachingPersistence? carried = carryForward ? new(readers) : null;
        IPersistence cache = (IPersistence?)carried ?? readers;
        using IPersistence.IPersistenceReader old = readers.CreateReader();
        using (IPersistence.IPersistenceReader reader = cache.CreateReader())
        {
            UInt256 value = default;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reader.GetAccount(Address), Is.Not.Null);
                Assert.That(reader.TryGetSlot(Address, UInt256.One, ref value), Is.True);
            }
        }

        columns.ThrowNextSnapshotCleanup = true;
        using IPersistence.IAtomicPersistenceBatch batch = cache.CreateAtomicWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        batch.SetAccount(Address, null);
        batch.SetStorage(Address, UInt256.One, null);
        Assert.That(() => batch.Commit(), Throws.Nothing);
        logger.Received(1).Error("Failed to release the persistence transaction.",
            Arg.Is<Exception>(exception => exception is IOException && exception.Message == "Snapshot cleanup failed after publication."));

        using IPersistence.IPersistenceReader direct = persistence.CreateReader();
        using IPersistence.IPersistenceReader cached = cache.CreateReader();
        UInt256 directValue = default;
        UInt256 cachedValue = default;
        UInt256 oldValue = default;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(direct.GetAccount(Address), Is.Null);
            Assert.That(cached.GetAccount(Address), Is.Null);
            Assert.That(direct.TryGetSlot(Address, UInt256.One, ref directValue), Is.False);
            Assert.That(cached.TryGetSlot(Address, UInt256.One, ref cachedValue), Is.False);
            Assert.That(old.GetAccount(Address), Is.EqualTo(new Account(1, 100)));
            Assert.That(old.TryGetSlot(Address, UInt256.One, ref oldValue), Is.True);
            Assert.That(oldValue, Is.EqualTo(UInt256.One));
            Assert.That(columns.AtomicAcquisitions, Is.EqualTo(1));
            Assert.That(() => batch.Commit(), Throws.TypeOf<ObjectDisposedException>());
        }
    }

    private sealed class NoExitSource : IProcessExitSource
    {
        public CancellationToken Token => default;
        public void Exit(int exitCode) { }
    }

    private sealed class FaultingSnapshotColumns(IColumnsDb<FlatDbColumns> inner) : IColumnsDb<FlatDbColumns>
    {
        public bool ThrowNextSnapshotCleanup;
        public SnapshotAcquisitionFailure AcquisitionFailure;
        public int SnapshotsCreated;
        public int SnapshotDisposals;
        public int AtomicAcquisitions;
        private readonly List<Snapshot> _snapshots = [];
        public IDb GetColumnDb(FlatDbColumns key) => inner.GetColumnDb(key);
        public IEnumerable<FlatDbColumns> ColumnKeys => inner.ColumnKeys;
        public IColumnsWriteBatch<FlatDbColumns> StartWriteBatch() => inner.StartWriteBatch();
        public IAtomicColumnsWriteBatch<FlatDbColumns> StartAtomicWriteBatch()
        {
            AtomicAcquisitions++;
            return AcquisitionFailure switch
            {
                SnapshotAcquisitionFailure.UnsupportedAtomic => throw new NotSupportedException("Atomic capability is unavailable."),
                SnapshotAcquisitionFailure.ThrowingAtomic => throw new IOException("Atomic acquisition failed."),
                _ => inner.StartAtomicWriteBatch()
            };
        }
        public IColumnDbSnapshot<FlatDbColumns> CreateSnapshot()
        {
            bool fail = ThrowNextSnapshotCleanup;
            ThrowNextSnapshotCleanup = false;
            Snapshot snapshot = new(inner.CreateSnapshot(), fail, AcquisitionFailure == SnapshotAcquisitionFailure.MetadataRead, this);
            SnapshotsCreated++;
            _snapshots.Add(snapshot);
            return snapshot;
        }
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void Dispose() { }
        public void ReleaseUndisposedSnapshots()
        {
            foreach (Snapshot snapshot in _snapshots)
                if (!snapshot.Disposed) snapshot.Dispose();
        }

        private sealed class Snapshot(IColumnDbSnapshot<FlatDbColumns> inner, bool fail, bool failMetadata, FaultingSnapshotColumns owner) : IColumnDbSnapshot<FlatDbColumns>
        {
            public bool Disposed;
            public IReadOnlyKeyValueStore GetColumn(FlatDbColumns key) => failMetadata && key == FlatDbColumns.Metadata
                ? throw new IOException("Snapshot metadata read failed.") : inner.GetColumn(key);
            public void Dispose()
            {
                owner.SnapshotDisposals++;
                Disposed = true;
                inner.Dispose();
                if (fail) throw new System.IO.IOException("Snapshot cleanup failed after publication.");
            }
        }
    }

    public enum CacheKind
    {
        Account,
        Slot
    }

    [TestCaseSource(nameof(SlotReadCasesWithAndWithoutDispose))]
    public async Task TryGetSlot_SecondReadAfterScenario_ReadsInnerExpectedTimes(Action<CarryForwardCachingPersistence, FakePersistence> scenario, int expectedSlotReads, bool disposedWithAReaderOpen)
    {
        FakePersistence inner = new();
        await using CarryForwardCachingPersistence cache = new(inner);
        // The open reader keeps the slot table alive, so the cache must go on serving and invalidating it.
        using IPersistence.IPersistenceReader? openReader = disposedWithAReaderOpen ? cache.CreateReader() : null;
        if (disposedWithAReaderOpen) await cache.DisposeAsync();

        ReadSlot(cache, 1);
        scenario(cache, inner);
        ReadSlot(cache, 1);

        Assert.That(inner.SlotReads, Is.EqualTo(expectedSlotReads));
    }

    // The plan sees only the samples this cache cannot serve, and the inner reader's plan is returned unchanged.
    [Test]
    public async Task PlanPrefetch_ForwardsOnlyTheSamplesTheCacheCannotServe([Values(IPersistence.PrefetchColumns.None,
        IPersistence.PrefetchColumns.Accounts, IPersistence.PrefetchColumns.Slots, IPersistence.PrefetchColumns.All)] IPersistence.PrefetchColumns plan)
    {
        FakePersistence inner = new() { Plan = plan };
        await using CarryForwardCachingPersistence cache = new(inner);
        UInt256 value = default;
        using (IPersistence.IPersistenceReader reader = cache.CreateReader())
        {
            reader.GetAccount(TestItem.AddressA);
            reader.TryGetSlot(TestItem.AddressA, 1, ref value);
        }

        IPersistence.PrefetchColumns planned;
        using (IPersistence.IPersistenceReader reader = cache.CreateReader())
        {
            planned = ((IPersistence.IPrefetchingReader)reader).PlanPrefetch([TestItem.AddressA, TestItem.AddressB],
                [new StorageCell(TestItem.AddressA, 1), new StorageCell(TestItem.AddressB, 1)]);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(planned, Is.EqualTo(plan));
            Assert.That(inner.PlannedAccounts, Is.EqualTo(new[] { TestItem.AddressB }));
            Assert.That(inner.PlannedSlots, Is.EqualTo(new[] { new StorageCell(TestItem.AddressB, 1) }));
        }
    }

    [Test]
    public async Task Prefetch_PassesOnlyThePlannedColumnsDown([Values(IPersistence.PrefetchColumns.None, IPersistence.PrefetchColumns.Accounts, IPersistence.PrefetchColumns.Slots)] IPersistence.PrefetchColumns columns)
    {
        FakePersistence inner = new();
        await using CarryForwardCachingPersistence cache = new(inner);
        using (IPersistence.IPersistenceReader reader = cache.CreateReader())
        {
            ((IPersistence.IPrefetchingReader)reader).Prefetch(columns, [TestItem.AddressB], [new StorageCell(TestItem.AddressB, 1)], CancellationToken.None);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inner.PrefetchedAccounts, columns == IPersistence.PrefetchColumns.Accounts ? Has.Count.EqualTo(1) : Is.Empty);
            Assert.That(inner.PrefetchedSlots, columns == IPersistence.PrefetchColumns.Slots ? Has.Count.EqualTo(1) : Is.Empty);
        }
    }

    [Test]
    public async Task Prefetch_ForwardsOnlyTheKeysTheCacheCannotServe()
    {
        FakePersistence inner = new();
        await using CarryForwardCachingPersistence cache = new(inner);
        UInt256 value = default;
        using (IPersistence.IPersistenceReader reader = cache.CreateReader())
        {
            reader.GetAccount(TestItem.AddressA);
            reader.TryGetSlot(TestItem.AddressA, 1, ref value);
        }

        using (IPersistence.IPersistenceReader reader = cache.CreateReader())
        {
            ((IPersistence.IPrefetchingReader)reader).Prefetch(IPersistence.PrefetchColumns.All, [TestItem.AddressA, TestItem.AddressB],
                [new StorageCell(TestItem.AddressA, 1), new StorageCell(TestItem.AddressA, 2), new StorageCell(TestItem.AddressB, 1)],
                CancellationToken.None);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inner.PrefetchedAccounts, Is.EqualTo(new[] { TestItem.AddressB }));
            Assert.That(inner.PrefetchedSlots, Is.EqualTo(new[] { new StorageCell(TestItem.AddressA, 2), new StorageCell(TestItem.AddressB, 1) }));
        }
    }

    [Test]
    public async Task GetAccount_SecondReadAtSameBasis_ServedFromCache()
    {
        FakePersistence inner = new();
        await using CarryForwardCachingPersistence cache = new(inner);

        using (IPersistence.IPersistenceReader reader = cache.CreateReader()) reader.GetAccount(Address);
        using (IPersistence.IPersistenceReader reader = cache.CreateReader()) reader.GetAccount(Address);

        Assert.That(inner.AccountReads, Is.EqualTo(1));
    }

    [Test]
    public async Task GetAccount_WrittenAccount_InvalidatedOnCommit([Values] bool slim)
    {
        FakePersistence inner = new();
        await using CarryForwardCachingPersistence cache = new(inner);
        Account account = new(1, 100);

        ReadAccount(cache, Address);
        using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(Basis0, Basis1))
        {
            if (slim) batch.SetSlimAccount(Address, AccountDecoder.Slim.Encode(account));
            else batch.SetAccount(Address, account);
        }
        inner.ReaderState = Basis1;
        ReadAccount(cache, Address);

        Assert.That(inner.AccountReads, Is.EqualTo(2));
    }

    [Test]
    public async Task WriteBatch_Aborted_EvictsItsWritesAndKeepsTheBasis()
    {
        FakePersistence inner = new();
        await using CarryForwardCachingPersistence cache = new(inner);
        ReadAccount(cache, TestItem.AddressA);
        ReadAccount(cache, TestItem.AddressB);
        using IPersistence.IPersistenceReader openedBefore = cache.CreateReader();

        // The inner store discards the batch, so it stays at Basis0.
        using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(Basis0, Basis1))
        {
            batch.SetAccount(TestItem.AddressB, new Account(2, 200));
            batch.Abort();
        }

        openedBefore.GetAccount(TestItem.AddressB);
        int readsBefore = inner.AccountReads;
        ReadAccount(cache, TestItem.AddressA);
        ReadAccount(cache, TestItem.AddressB);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inner.LastWriteBatch!.AbortCount, Is.EqualTo(1), "the abort reaches the inner batch");
            Assert.That(inner.LastWriteBatch.DisposeCount, Is.EqualTo(1));
            Assert.That(readsBefore, Is.EqualTo(3), "a reader opened before the abort reads the evicted account from the store");
            Assert.That(inner.AccountReads - readsBefore, Is.EqualTo(1),
                "at the kept basis the unwritten account is served from the cache; the evicted one, which the reader opened before did not refill, is read again");
            Assert.That(cache.HasSpareWrittenAccounts, Is.True, "the written set is returned");
        }
    }

    // A store that ignores the abort commits the batch on dispose, here at the same state id, so the cache must not serve
    // what it held before the batch, to a reader opened before the close or after it. A self-destruct makes the close clear
    // the whole cache rather than evict the written keys.
    [Test]
    public async Task WriteBatch_AbortedOverAStoreThatCommitsAnyway_ServesWhatTheStoreHolds([Values] bool selfDestruct)
    {
        ModelPersistence model = new(addresses: 1, slotsPerAddress: 1);
        await using CarryForwardCachingPersistence cache = new(model);
        Address address = TestItem.Addresses[0];
        UInt256 slot = 0;
        using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(model.Current.Id, new StateId(1, Keccak.EmptyTreeHash)))
        {
            batch.SetAccount(address, new Account(1, 100));
            batch.SetStorage(address, slot, BaseFlatPersistence.DecodeSlotValue([0x11]));
        }

        // Fills the cache.
        CheckReads(cache.CreateReader(), model.Current, "the first reader");
        ModelPersistence.State before = model.Current;
        IPersistence.IPersistenceReader openedBefore = cache.CreateReader();

        using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(model.Current.Id, model.Current.Id))
        {
            if (selfDestruct) batch.SelfDestruct(address);
            else batch.SetStorage(address, slot, BaseFlatPersistence.DecodeSlotValue([0x22]));
            batch.SetAccount(address, new Account(2, 200));
            batch.Abort();
        }

        // In this order: a reader opened before the close that filled the cache would show in the reader opened after it.
        CheckReads(openedBefore, before, "a reader opened before the close");
        CheckReads(cache.CreateReader(), model.Current, "a reader opened after the close");

        void CheckReads(IPersistence.IPersistenceReader reader, ModelPersistence.State expected, string which)
        {
            using (reader)
            {
                UInt256 value = default;
                bool found = reader.TryGetSlot(address, slot, ref value);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(reader.GetAccount(address), Is.EqualTo(expected.Accounts.GetValueOrDefault(address)), $"account read by {which}");
                    Assert.That(found ? (UInt256?)value : null, Is.EqualTo(expected.Slots.TryGetValue((address, slot), out UInt256 stored) ? (UInt256?)stored : null), $"slot read by {which}");
                }
            }
        }
    }

    // A reader whose inner snapshot is pinned before an aborted close, over a store that commits it anyway, must not join
    // the generation the close starts: it would refill the evicted account from its older snapshot, and a later commit
    // that does not touch the account would carry that value forward.
    [Test]
    public async Task CreateReader_OpenedAcrossAnAbortedClose_DoesNotRefillTheCache([Values] bool sameId)
    {
        ModelPersistence model = new(addresses: 1, slotsPerAddress: 1);
        await using CarryForwardCachingPersistence cache = new(model);
        Address address = TestItem.Addresses[0];
        Account oldAccount = new(1, 100);
        Account newAccount = new(2, 200);
        using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(model.Current.Id, Basis1))
            batch.SetAccount(address, oldAccount);

        model.AfterPin = () =>
        {
            StateId to = sameId ? model.Current.Id : new StateId(2, Keccak.EmptyTreeHash);
            using IPersistence.IWriteBatch batch = cache.CreateWriteBatch(model.Current.Id, to);
            batch.SetAccount(address, newAccount);
            batch.Abort();
        };
        using (IPersistence.IPersistenceReader acrossTheClose = cache.CreateReader())
            Assert.That(acrossTheClose.GetAccount(address), Is.EqualTo(oldAccount), "the reader reads its own snapshot");

        using (cache.CreateWriteBatch(model.Current.Id, new StateId(3, Keccak.EmptyTreeHash))) { }

        using IPersistence.IPersistenceReader reader = cache.CreateReader();
        Assert.That(reader.GetAccount(address), Is.EqualTo(newAccount));
    }

    [Test]
    public async Task GetAccount_WhenCapacityExceeded_EvictsAllThenReCaches()
    {
        FakePersistence inner = new();
        await using CarryForwardCachingPersistence cache = new(inner, maxEntriesPerKind: 1);

        ReadAccount(cache, TestItem.AddressA);
        ReadAccount(cache, TestItem.AddressA);
        ReadAccount(cache, TestItem.AddressB);
        ReadAccount(cache, TestItem.AddressA);

        Assert.That(inner.AccountReads, Is.EqualTo(3), "second distinct address overflows capacity 1, clearing the first");
    }

    [TestCase(false, 1, 1, TestName = "GetAccount_WriteSetWithinCap_UnwrittenAccountCarriedForward")]
    [TestCase(false, 2, 2, TestName = "GetAccount_WriteSetOverCap_DropsAllCachedAccounts")]
    [TestCase(true, 1, 1, TestName = "TryGetSlot_WriteSetWithinCap_UnwrittenSlotCarriedForward")]
    [TestCase(true, 2, 2, TestName = "TryGetSlot_WriteSetOverCap_DropsAllCachedSlots")]
    public async Task Read_AfterCommit_WriteSetCapDecidesCarryForward(bool writeSlots, int writes, int expectedInnerReads)
    {
        FakePersistence inner = new();
        await using CarryForwardCachingPersistence cache = new(inner, maxEntriesPerKind: 1);
        Address[] writtenAccounts = [TestItem.AddressB, TestItem.AddressC];

        ReadUnwritten();
        using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(Basis0, Basis1))
        {
            for (int i = 0; i < writes; i++)
            {
                if (writeSlots) batch.SetStorage(Address, (UInt256)(i + 2), BaseFlatPersistence.DecodeSlotValue([0x22]));
                else batch.SetAccount(writtenAccounts[i], new Account(1, 100));
            }
        }
        inner.ReaderState = Basis1;
        ReadUnwritten();

        Assert.That(writeSlots ? inner.SlotReads : inner.AccountReads, Is.EqualTo(expectedInnerReads));

        void ReadUnwritten()
        {
            if (writeSlots) ReadSlot(cache, 1);
            else ReadAccount(cache, TestItem.AddressA);
        }
    }

    [Test]
    public async Task WriteBatch_CommittedWrittenSet_KeptForTheNextBatch([Values] bool accounts, [Values(1, 2)] int written)
    {
        FakePersistence inner = new();
        await using CarryForwardCachingPersistence cache = new(inner, maxEntriesPerKind: 1);

        using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(Basis0, Basis1))
        {
            for (int i = 0; i < written; i++)
            {
                if (accounts) batch.SetAccount(TestItem.Addresses[i], TestItem.GenerateRandomAccount());
                else batch.SetStorage(Address, (UInt256)i, BaseFlatPersistence.DecodeSlotValue([0x22]));
            }
        }

        Assert.That(accounts ? cache.HasSpareWrittenAccounts : cache.HasSpareWrittenSlots, Is.True);
    }

    [Test]
    public async Task WriteBatch_ClearingAnEmptyCache_KeepsItsAccountTable()
    {
        // The default cap: the pre-sized account table is about 2 MB, so replacing it would show up here.
        await using CarryForwardCachingPersistence cache = new(new FakePersistence());

        long before = GC.GetAllocatedBytesForCurrentThread();
        using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(Basis0, Basis1))
        {
            // A raw write clears everything, as every snap sync and healing batch does.
            batch.SetAccountRaw(default, new AccountStruct(1, 100));
        }

        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(256 * 1024));
    }

    [TestCaseSource(nameof(CacheReadCases))]
    public async Task RetainedReader_RecordsCurrentCacheProbeButNotStaleBypass(CacheKind kind, bool found)
    {
        bool detailedMetricsEnabled = Db.Metrics.DetailedMetricsEnabled;
        FakePersistence inner = new()
        {
            AccountExists = found,
            SlotExists = found,
        };
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, inner);
        try
        {
            cache.Clear();
            Db.Metrics.DetailedMetricsEnabled = true;
            long hitsBefore = GetHits(kind);
            long missesBefore = GetMisses(kind);

            using IPersistence.IPersistenceReader reader = cache.CreateReader();
            bool firstReadFound = Read(kind, reader, 1);
            bool secondReadFound = Read(kind, reader, 1);
            int innerReadsAfterCurrentReads = GetInnerReads(kind, inner);

            using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(Basis0, Basis1)) { }
            inner.ReaderState = Basis1;
            bool staleReadFound = Read(kind, reader, 1);

            long hitsDelta = GetHits(kind) - hitsBefore;
            long missesDelta = GetMisses(kind) - missesBefore;
            int totalInnerReads = GetInnerReads(kind, inner);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstReadFound, Is.EqualTo(found), "the initial inner read result is preserved");
                Assert.That(secondReadFound, Is.EqualTo(found), "the cached result is preserved, including a missing value");
                Assert.That(staleReadFound, Is.EqualTo(found), "the stale reader delegates to the inner persistence");
                Assert.That(hitsDelta, Is.EqualTo(1), "the current reader's second read is a cache hit");
                Assert.That(missesDelta, Is.EqualTo(1), "only the current cache probe is a miss");
                Assert.That(innerReadsAfterCurrentReads, Is.EqualTo(1), "the second current read uses the cached result");
                Assert.That(totalInnerReads, Is.EqualTo(2), "the retained reader bypasses the cache after its generation becomes stale");
            }
        }
        finally
        {
            cache.Clear();
            Db.Metrics.DetailedMetricsEnabled = detailedMetricsEnabled;
        }
    }

    [TestCaseSource(nameof(CacheKinds))]
    public async Task Reader_CapturesDetailedMetricsEnabledAtConstruction(CacheKind kind)
    {
        bool detailedMetricsEnabled = Db.Metrics.DetailedMetricsEnabled;
        FakePersistence inner = new();
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, inner);
        try
        {
            cache.Clear();
            long disabledReaderMissesBefore = GetMisses(kind);
            Db.Metrics.DetailedMetricsEnabled = false;
            using (IPersistence.IPersistenceReader reader = cache.CreateReader())
            {
                Db.Metrics.DetailedMetricsEnabled = true;
                Read(kind, reader, 1);
            }
            long disabledReaderMissesDelta = GetMisses(kind) - disabledReaderMissesBefore;

            Db.Metrics.DetailedMetricsEnabled = true;
            long enabledReaderMissesBefore = GetMisses(kind);
            using (IPersistence.IPersistenceReader reader = cache.CreateReader())
            {
                Db.Metrics.DetailedMetricsEnabled = false;
                Read(kind, reader, 2);
            }
            long enabledReaderMissesDelta = GetMisses(kind) - enabledReaderMissesBefore;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(disabledReaderMissesDelta, Is.Zero, "a false-to-true flag change does not affect an existing reader");
                Assert.That(enabledReaderMissesDelta, Is.EqualTo(1), "a true-to-false flag change does not affect an existing reader");
            }
        }
        finally
        {
            cache.Clear();
            Db.Metrics.DetailedMetricsEnabled = detailedMetricsEnabled;
        }
    }

    [TestCaseSource(nameof(CacheKinds))]
    public async Task OnCommitted_IncrementalInvalidationPublishesCacheCount(CacheKind kind)
    {
        FakePersistence inner = new();
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, inner);
        try
        {
            cache.Clear();
            Read(kind, cache, 1);
            long countAfterFill = GetCount(kind);

            Invalidate(kind, cache, 1);
            long countAfterCommit = GetCount(kind);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(countAfterFill, Is.EqualTo(1));
                Assert.That(countAfterCommit, Is.Zero, "this branch evicts a written account or slot at commit");
            }
        }
        finally
        {
            cache.Clear();
        }
    }

    [Test]
    public async Task Clear_PublishesZeroCacheCounts()
    {
        FakePersistence inner = new();
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, inner);
        try
        {
            cache.Clear();
            ReadAccount(cache, Address);
            ReadSlot(cache, 1);
            long accountCountAfterFill = Metrics.CarryForwardAccountCount;
            long slotCountAfterFill = Metrics.CarryForwardSlotCount;

            cache.Clear();
            long accountCountAfterClear = Metrics.CarryForwardAccountCount;
            long slotCountAfterClear = Metrics.CarryForwardSlotCount;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(accountCountAfterFill, Is.EqualTo(1));
                Assert.That(slotCountAfterFill, Is.EqualTo(1));
                Assert.That(accountCountAfterClear, Is.Zero);
                Assert.That(slotCountAfterClear, Is.Zero);
            }
        }
        finally
        {
            cache.Clear();
        }
    }

    // Slots replace within a set instead; see SlotCapacity_ReplacesWithinASetInsteadOfWiping.
    [TestCase(CacheKind.Account, TestName = "account")]
    public async Task CapacityWipe_PublishesPostRefillCount(CacheKind kind)
    {
        FakePersistence inner = new();
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, inner, maxEntriesPerKind: 1);
        try
        {
            cache.Clear();
            long wipesBefore = Metrics.CarryForwardAccountWipes;
            long slotEvictionsBefore = Metrics.CarryForwardSlotEvictions;

            Read(kind, cache, 1);
            Read(kind, cache, 2);

            long wipesDelta = Metrics.CarryForwardAccountWipes - wipesBefore;
            long slotEvictionsDelta = Metrics.CarryForwardSlotEvictions - slotEvictionsBefore;
            long countAfterRefill = GetCount(kind);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(wipesDelta, Is.EqualTo(1));
                Assert.That(slotEvictionsDelta, Is.Zero);
                Assert.That(countAfterRefill, Is.EqualTo(1), "the gauge is published after the overflowing fill");
            }
        }
        finally
        {
            cache.Clear();
        }
    }

    [Test]
    public async Task SlotCapacity_ReplacesWithinASetInsteadOfWiping()
    {
        const int capacity = CarryForwardSlotTable.Ways;
        FakePersistence inner = new();
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, inner, slotCapacity: capacity);
        try
        {
            cache.Clear();
            long evictionsBefore = Metrics.CarryForwardSlotEvictions;

            for (int slot = 0; slot <= capacity; slot++) ReadSlot(cache, (ulong)slot);
            int innerReadsAfterFill = inner.SlotReads;
            ReadSlot(cache, (ulong)capacity);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Metrics.CarryForwardSlotEvictions - evictionsBefore, Is.EqualTo(1));
                Assert.That(Metrics.CarryForwardSlotCount, Is.EqualTo(capacity), "a full table stays full");
                Assert.That(inner.SlotReads, Is.EqualTo(innerReadsAfterFill), "the newest slot is served from the cache");
            }
        }
        finally
        {
            cache.Clear();
        }
    }

    [Test]
    public async Task Reader_Dispose_WhenTheInnerReaderThrows_StillReleasesTheSlotTable()
    {
        FakePersistence inner = new();
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, inner);
        IPersistence.IPersistenceReader reader = cache.CreateReader();
        await cache.DisposeAsync();
        inner.ThrowOnReaderDispose = true;

        Assert.Throws<InvalidOperationException>(reader.Dispose);
        Assert.That(cache.SlotTable.IsAllocated, Is.False);
    }

    [Test]
    public async Task TryGetSlot_WorkingSetOfAQuarterOfTheCapacity_IsServedFromTheCache()
    {
        const int slots = 131072;
        FakePersistence inner = new();
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, inner);
        using IPersistence.IPersistenceReader reader = cache.CreateReader();
        UInt256 value = default;

        for (int pass = 0; pass < 2; pass++)
        {
            for (ulong slot = 0; slot < slots; slot++) reader.TryGetSlot(Address, slot, ref value);
        }

        // Full sets make about 0.8% of the second pass miss at the default capacity, and 6.5% at half of it.
        Assert.That(inner.SlotReads - slots, Is.LessThan(slots / 50));
    }

    [Test]
    public async Task TryGetSlot_WhileTheCacheLockIsHeld_ReadsWithoutWaitingOrCaching()
    {
        FakePersistence inner = new();
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, inner);
        using IPersistence.IPersistenceReader reader = cache.CreateReader();
        UInt256 value = default;
        bool completed;

        using (cache.CacheLock.EnterScope())
        {
            Thread read = new(() => reader.TryGetSlot(Address, 1, ref value));
            read.Start();
            completed = read.Join(TimeSpan.FromSeconds(10));
        }

        reader.TryGetSlot(Address, 1, ref value);
        reader.TryGetSlot(Address, 1, ref value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(completed, Is.True, "a read does not wait for the lock to cache what it read");
            Assert.That(inner.SlotReads, Is.EqualTo(2), "the read under the held lock was not cached, the next one was");
        }
    }

    [Test]
    public async Task CreateReader_SyncReader_BypassesTheCache()
    {
        FakePersistence inner = new();
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, inner);

        for (int i = 0; i < 2; i++)
        {
            using IPersistence.IPersistenceReader reader = cache.CreateReader(ReaderFlags.Sync);
            UInt256 value = default;
            reader.TryGetSlot(Address, 1, ref value);
        }

        Assert.That(inner.SlotReads, Is.EqualTo(2));
    }

    [Test]
    public async Task DisposeAsync_FreesTheSlotTableOnceTheLastReaderIsDisposed()
    {
        FakePersistence inner = new();
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, inner);
        IPersistence.IPersistenceReader reader = cache.CreateReader();
        UInt256 value = default;
        reader.TryGetSlot(Address, 1, ref value);

        await cache.DisposeAsync();
        await cache.DisposeAsync();
        bool allocatedWhileReaderOpen = cache.SlotTable.IsAllocated;
        bool readByOpenReader = reader.TryGetSlot(Address, 1, ref value);
        reader.Dispose();
        reader.Dispose();
        bool allocatedAfterReaderDisposed = cache.SlotTable.IsAllocated;
        bool readAfterDispose;
        using (IPersistence.IPersistenceReader lateReader = cache.CreateReader())
        {
            readAfterDispose = lateReader.TryGetSlot(Address, 1, ref value);
        }
        Invalidate(CacheKind.Slot, cache, 1);
        using (IPersistence.IWriteBatch clearingBatch = cache.CreateWriteBatch(Basis1, Basis1)) clearingBatch.SelfDestruct(Address);
        cache.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocatedWhileReaderOpen, Is.True, "an open reader holds a lease");
            Assert.That(readByOpenReader, Is.True);
            Assert.That(allocatedAfterReaderDisposed, Is.False);
            Assert.That(readAfterDispose, Is.True, "a reader created after dispose reads the inner persistence");
            Assert.That(cache.SlotTable.IsAllocated, Is.False, "commits and clears after dispose leave the freed table alone");
            Assert.That(inner.SlotReads, Is.EqualTo(2), "the open reader hit the cache, the late one bypassed it");
        }
    }

    [Test]
    public async Task RandomOperations_EveryReadMatchesThePersistenceAtTheReaderState([Values(4, 8, CarryForwardCachingPersistence.DefaultSlotCapacity)] int capacity)
    {
        const int operations = 1_000_000;
        const int maxOpenReaders = 8;
        bool detailedMetricsEnabled = Db.Metrics.DetailedMetricsEnabled;
        Db.Metrics.DetailedMetricsEnabled = true;
        long hits;
        int slotCount;
        int slotCapacity;
        int reads = 0;
        List<string> mismatches = [];
        try
        {
            long hitsBefore = Metrics.CarryForwardSlotHits;
            Random random = new(capacity);
            ModelPersistence model = new(addresses: 4, slotsPerAddress: 8);
            await using IContainer container = CreateCacheContainer();
            CarryForwardCachingPersistence cache = ResolveCache(container, model, capacity, capacity);
            List<(IPersistence.IPersistenceReader Reader, ModelPersistence.State State)> readers = [];

            for (int i = 0; i < operations && mismatches.Count < 10; i++)
            {
                int operation = random.Next(1000);
                if (operation < 850)
                {
                    if (readers.Count == 0 || random.Next(4) == 0)
                    {
                        if (readers.Count == maxOpenReaders)
                        {
                            readers[0].Reader.Dispose();
                            readers.RemoveAt(0);
                        }
                        readers.Add((cache.CreateReader(), ModelPersistence.LastReaderState!));
                    }

                    (IPersistence.IPersistenceReader reader, ModelPersistence.State state) = random.Next(2) == 0
                        ? readers[^1]
                        : readers[random.Next(readers.Count)];
                    reads++;
                    string? mismatch = random.Next(4) == 0
                        ? model.CheckAccountRead(reader, state, random)
                        : model.CheckSlotRead(reader, state, random);
                    if (mismatch is not null) mismatches.Add($"operation {i}: {mismatch}");
                }
                else if (operation < 880)
                {
                    if (readers.Count == 0) continue;
                    int index = random.Next(readers.Count);
                    readers[index].Reader.Dispose();
                    readers.RemoveAt(index);
                }
                else if (operation < 998)
                {
                    model.CommitRandomBatch(cache, random, clearAllShare: 0.03);
                }
                else
                {
                    // Snap sync clears the persistence before anything reads it, so no reader spans the clear.
                    foreach ((IPersistence.IPersistenceReader reader, _) in readers) reader.Dispose();
                    readers.Clear();
                    cache.Clear();
                }
            }

            foreach ((IPersistence.IPersistenceReader reader, _) in readers) reader.Dispose();
            hits = Metrics.CarryForwardSlotHits - hitsBefore;
            slotCount = cache.SlotTable.Count;
            slotCapacity = cache.SlotTable.Capacity;
        }
        finally
        {
            Db.Metrics.DetailedMetricsEnabled = detailedMetricsEnabled;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mismatches, Is.Empty);
            Assert.That(reads, Is.GreaterThan(operations / 2));
            Assert.That(hits, Is.GreaterThan(reads / 100), "the cache served a share of the reads");
            Assert.That(slotCount, Is.LessThanOrEqualTo(slotCapacity));
        }
    }

    // A slot table smaller than the model's key set keeps replacing entries in full sets, so that case commits less to
    // keep its run time close to the default-capacity case.
    [TestCase(64, 500, 0)]
    [TestCase(CarryForwardCachingPersistence.DefaultSlotCapacity, 30_000, 0)]
    [TestCase(64, 0, 30, Explicit = true, Reason = "Time-based stress run")]
    [TestCase(CarryForwardCachingPersistence.DefaultSlotCapacity, 0, 30, Explicit = true, Reason = "Time-based stress run")]
    public async Task ConcurrentReadersAndCommitter_ReadEachReaderState(int capacity, int commits, int stressSeconds)
    {
        const int readerThreads = 16;
        const int readsPerReader = 64;
        TimeSpan stress = TimeSpan.FromSeconds(stressSeconds);
        MismatchLog mismatches = new();
        ModelPersistence model = new(addresses: 8, slotsPerAddress: 16);
        await using IContainer container = CreateCacheContainer();
        CarryForwardCachingPersistence cache = ResolveCache(container, model, capacity, capacity);
        using Barrier startLine = new(readerThreads + 1);
        using CancellationTokenSource stopReaders = new();

        Task committer = Task.Factory.StartNew(() =>
        {
            Random random = new(1);
            startLine.SignalAndWait();
            Stopwatch elapsed = Stopwatch.StartNew();
            for (int committed = 0; committed < commits || elapsed.Elapsed < stress; committed++)
            {
                model.CommitRandomBatch(cache, random, clearAllShare: 0.005);
                Thread.SpinWait(random.Next(2000));
            }
        }, TaskCreationOptions.LongRunning);

        Task[] readerTasks = new Task[readerThreads];
        for (int t = 0; t < readerThreads; t++)
        {
            int seed = t + 2;
            readerTasks[t] = Task.Factory.StartNew(() =>
            {
                Random random = new(seed);
                startLine.SignalAndWait();
                do
                {
                    using IPersistence.IPersistenceReader reader = cache.CreateReader();
                    ModelPersistence.State state = ModelPersistence.LastReaderState!;
                    for (int i = 0; i < readsPerReader; i++)
                    {
                        string? mismatch = random.Next(4) == 0
                            ? model.CheckAccountRead(reader, state, random)
                            : model.CheckSlotRead(reader, state, random);
                        if (mismatch is not null) mismatches.Add(mismatch);
                    }
                } while (!committer.IsCompleted && !stopReaders.IsCancellationRequested);
            }, TaskCreationOptions.LongRunning);
        }

        // Only a hang guard: the work is fixed, so a slow machine takes longer rather than failing. A run that times
        // out stops its readers, so they do not keep spinning through the tests that follow.
        try
        {
            await Task.WhenAll([committer, .. readerTasks]).WaitAsync(TimeSpan.FromMinutes(5));
        }
        finally
        {
            stopReaders.Cancel();
        }

        Assert.That(mismatches.Count, Is.Zero, mismatches.ToString());
    }

    internal const int PatternVersionBits = 40;

    /// <summary>A slot value for <paramref name="key"/> written at <paramref name="version"/> whose limbs check each other.</summary>
    internal static UInt256 Pattern(int key, ulong version)
    {
        ulong u0 = ((ulong)key << PatternVersionBits) | version;
        ulong u1 = u0 * 0x9E3779B97F4A7C15UL;
        ulong u2 = u1 ^ 0xBF58476D1CE4E5B9UL;
        return new UInt256(u0, u1, u2, ~u0);
    }

    private static IEnumerable<TestCaseData> SlotReadCases()
    {
        yield return new TestCaseData((Action<CarryForwardCachingPersistence, FakePersistence>)((_, _) => { }), 1)
        { TestName = "same_basis_served_from_cache" };

        yield return new TestCaseData((Action<CarryForwardCachingPersistence, FakePersistence>)((cache, inner) =>
        {
            using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(Basis0, Basis1))
                batch.SetStorage(Address, 2, BaseFlatPersistence.DecodeSlotValue([0x22]));
            inner.ReaderState = Basis1;
        }), 1)
        { TestName = "unwritten_slot_carried_forward" };

        yield return new TestCaseData((Action<CarryForwardCachingPersistence, FakePersistence>)((cache, inner) =>
        {
            using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(Basis0, Basis1))
                batch.SetStorage(Address, 1, BaseFlatPersistence.DecodeSlotValue([0x22]));
            inner.ReaderState = Basis1;
        }), 2)
        { TestName = "written_slot_invalidated" };

        yield return ClearingScenario("self_destruct_clears_cache", batch => batch.SelfDestruct(Address));
        yield return ClearingScenario("delete_account_range_clears_cache", batch => batch.DeleteAccountRange(default, default));
        yield return ClearingScenario("delete_storage_range_clears_cache", batch => batch.DeleteStorageRange(default, default, default));
        yield return ClearingScenario("set_account_raw_clears_cache", batch => batch.SetAccountRaw(default, new AccountStruct(1, 100)));
        yield return ClearingScenario("set_storage_raw_encoded_clears_cache", batch => batch.SetStorageRawEncoded(default, default, default));

        yield return new TestCaseData((Action<CarryForwardCachingPersistence, FakePersistence>)((cache, _) =>
        {
            // Advance the cache basis but leave the reader behind, so it must bypass the cache.
            using (cache.CreateWriteBatch(Basis0, Basis1)) { }
        }), 2)
        { TestName = "reader_behind_basis_bypasses" };
    }

    private static IEnumerable<TestCaseData> SlotReadCasesWithAndWithoutDispose()
    {
        foreach (TestCaseData data in SlotReadCases())
        {
            yield return new TestCaseData(data.Arguments[0], data.Arguments[1], false) { TestName = data.TestName };
            yield return new TestCaseData(data.Arguments[0], data.Arguments[1], true) { TestName = $"{data.TestName}_after_dispose" };
        }
    }

    private static IEnumerable<TestCaseData> CacheKinds()
    {
        yield return new TestCaseData(CacheKind.Account) { TestName = "account" };
        yield return new TestCaseData(CacheKind.Slot) { TestName = "slot" };
    }

    private static IContainer CreateCacheContainer() => new ContainerBuilder()
        .AddModule(new FlatWorldStateModule(new FlatDbConfig()))
        .Build();

    private static CarryForwardCachingPersistence ResolveCache(IContainer container, IPersistence inner, int? maxEntriesPerKind = null, int? slotCapacity = null)
    {
        List<Parameter> parameters = [TypedParameter.From<IPersistence>(inner)];
        if (maxEntriesPerKind is int capacity) parameters.Add(new NamedParameter("maxEntriesPerKind", capacity));
        if (slotCapacity is int slots) parameters.Add(new NamedParameter("slotCapacity", slots));
        return container.Resolve<CarryForwardCachingPersistence>(parameters);
    }

    private static IEnumerable<TestCaseData> CacheReadCases()
    {
        yield return new TestCaseData(CacheKind.Account, true) { TestName = "account_found" };
        yield return new TestCaseData(CacheKind.Account, false) { TestName = "account_not_found" };
        yield return new TestCaseData(CacheKind.Slot, true) { TestName = "slot_found" };
        yield return new TestCaseData(CacheKind.Slot, false) { TestName = "slot_not_found" };
    }

    private static TestCaseData ClearingScenario(string name, Action<IPersistence.IWriteBatch> write) =>
        new((Action<CarryForwardCachingPersistence, FakePersistence>)((cache, inner) =>
        {
            using (IPersistence.IWriteBatch batch = cache.CreateWriteBatch(Basis0, Basis1))
                write(batch);
            inner.ReaderState = Basis1;
        }), 2)
        { TestName = name };

    private static void ReadSlot(IPersistence persistence, UInt256 slot)
    {
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        UInt256 value = default;
        reader.TryGetSlot(Address, slot, ref value);
    }

    private static void ReadAccount(IPersistence persistence, Address address)
    {
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        reader.GetAccount(address);
    }

    private static bool Read(CacheKind kind, IPersistence persistence, int key)
    {
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        return Read(kind, reader, key);
    }

    private static bool Read(CacheKind kind, IPersistence.IPersistenceReader reader, int key)
    {
        if (kind == CacheKind.Account)
        {
            return reader.GetAccount(GetAddress(key)) is not null;
        }

        UInt256 slot = new((ulong)key);
        UInt256 value = default;
        return reader.TryGetSlot(Address, slot, ref value);
    }

    private static void Invalidate(CacheKind kind, CarryForwardCachingPersistence cache, int key)
    {
        using IPersistence.IWriteBatch batch = cache.CreateWriteBatch(Basis0, Basis1);
        if (kind == CacheKind.Account)
        {
            batch.SetAccount(GetAddress(key), new Account(1, 100));
            return;
        }

        UInt256 slot = new((ulong)key);
        batch.SetStorage(Address, slot, BaseFlatPersistence.DecodeSlotValue([0x22]));
    }

    private static Address GetAddress(int key) => key == 1 ? Address : TestItem.AddressB;

    private static long GetHits(CacheKind kind) => kind == CacheKind.Account
        ? Metrics.CarryForwardAccountHits
        : Metrics.CarryForwardSlotHits;

    private static long GetMisses(CacheKind kind) => kind == CacheKind.Account
        ? Metrics.CarryForwardAccountMisses
        : Metrics.CarryForwardSlotMisses;

    private static long GetCount(CacheKind kind) => kind == CacheKind.Account
        ? Metrics.CarryForwardAccountCount
        : Metrics.CarryForwardSlotCount;

    private static int GetInnerReads(CacheKind kind, FakePersistence inner) => kind == CacheKind.Account
        ? inner.AccountReads
        : inner.SlotReads;

    /// <summary>Counts mismatches from many threads and keeps the first few messages.</summary>
    private sealed class MismatchLog
    {
        private const int Kept = 5;
        private readonly string?[] _messages = new string?[Kept];
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Add(string mismatch)
        {
            int index = Interlocked.Increment(ref _count) - 1;
            if (index < Kept) Volatile.Write(ref _messages[index], mismatch);
        }

        public override string ToString() => string.Join(Environment.NewLine, _messages);
    }

    /// <summary>
    /// A versioned in-memory persistence: each commit publishes an immutable <see cref="State"/>, and a reader keeps the
    /// state it was created at, like a database snapshot. It is the reference the cache's reads are checked against.
    /// </summary>
    private sealed class ModelPersistence : IPersistence
    {
        [ThreadStatic] private static State? _lastReaderState;

        private readonly Address[] _addresses;
        private readonly UInt256[] _slots;
        private readonly Dictionary<ValueHash256, Address> _addressesByHash = [];
        private readonly Dictionary<ValueHash256, UInt256> _slotsByHash = [];
        private State _state = new(0, ImmutableDictionary<Address, Account>.Empty, ImmutableDictionary<(Address, UInt256), UInt256>.Empty);

        public ModelPersistence(int addresses, int slotsPerAddress)
        {
            _addresses = new Address[addresses];
            for (int i = 0; i < addresses; i++)
            {
                _addresses[i] = TestItem.Addresses[i];
                _addressesByHash[HashOf(_addresses[i])] = _addresses[i];
            }

            _slots = new UInt256[slotsPerAddress];
            for (int i = 0; i < slotsPerAddress; i++)
            {
                // Small slots and hashed-looking ones, as contracts use both.
                _slots[i] = i % 2 == 0 ? new UInt256((ulong)i) : new UInt256(Keccak.Compute([(byte)i]).Bytes, isBigEndian: true);
                _slotsByHash[HashOf(_slots[i])] = _slots[i];
            }
        }

        /// <summary>The state the calling thread's last <see cref="CreateReader"/> call pinned.</summary>
        public static State? LastReaderState => _lastReaderState;

        public State Current => Volatile.Read(ref _state);

        /// <summary>Run once by the next <see cref="CreateReader"/>, right after it pins its state.</summary>
        public Action? AfterPin { get; set; }

        public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None)
        {
            State state = Current;
            Action? afterPin = AfterPin;
            AfterPin = null;
            afterPin?.Invoke();
            _lastReaderState = state;
            return new Reader(state);
        }

        public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None) =>
            new WriteBatch(this, Current, to.BlockNumber);

        public void Flush() { }

        public void Clear()
        {
            State current = Current;
            Volatile.Write(ref _state, current with { Accounts = current.Accounts.Clear(), Slots = current.Slots.Clear() });
        }

        /// <summary>Commits one random write batch through <paramref name="cache"/>.</summary>
        /// <param name="clearAllShare">The share of batches carrying a write that makes the cache clear everything.</param>
        public void CommitRandomBatch(CarryForwardCachingPersistence cache, Random random, double clearAllShare)
        {
            State current = Current;
            ulong block = current.Block + 1;
            using IPersistence.IWriteBatch batch = cache.CreateWriteBatch(current.Id, new StateId(block, Keccak.EmptyTreeHash));

            int writes = random.Next(6);
            for (int i = 0; i < writes; i++)
            {
                int key = random.Next(_addresses.Length * _slots.Length);
                Address address = _addresses[key / _slots.Length];
                UInt256 slot = _slots[key % _slots.Length];
                if (random.Next(3) == 0)
                {
                    batch.SetAccount(address, random.Next(5) == 0 ? null : new Account(block, (UInt256)key));
                }
                else
                {
                    batch.SetStorage(address, slot, random.Next(5) == 0 ? null : Pattern(key, block));
                }
            }

            if (random.NextDouble() >= clearAllShare) return;

            int keyToClear = random.Next(_addresses.Length * _slots.Length);
            Address clearedAddress = _addresses[keyToClear / _slots.Length];
            UInt256 clearedSlot = _slots[keyToClear % _slots.Length];
            switch (random.Next(5))
            {
                case 0:
                    batch.SelfDestruct(clearedAddress);
                    break;
                case 1:
                    batch.SetStorageRawEncoded(HashOf(clearedAddress), HashOf(clearedSlot),
                        Pattern(keyToClear, block).ToBigEndian());
                    break;
                case 2:
                    batch.SetAccountRaw(HashOf(clearedAddress), new AccountStruct(block + 1, (UInt256)keyToClear));
                    break;
                case 3:
                    ValueHash256 slotHash = HashOf(clearedSlot);
                    batch.DeleteStorageRange(HashOf(clearedAddress), slotHash, random.Next(2) == 0 ? slotHash : ValueKeccak.Zero);
                    break;
                default:
                    ValueHash256 addressHash = HashOf(clearedAddress);
                    batch.DeleteAccountRange(addressHash, addressHash);
                    break;
            }
        }

        public string? CheckSlotRead(IPersistence.IPersistenceReader reader, State state, Random random)
        {
            Address address = _addresses[random.Next(_addresses.Length)];
            UInt256 slot = _slots[random.Next(_slots.Length)];
            UInt256 value = default;
            bool found = reader.TryGetSlot(address, slot, ref value);
            bool expectedFound = state.Slots.TryGetValue((address, slot), out UInt256 expected);
            return found == expectedFound && (!found || value == expected)
                ? null
                : $"slot {address}:{slot} at block {state.Block}: read ({found}, {value}), expected ({expectedFound}, {expected})";
        }

        public string? CheckAccountRead(IPersistence.IPersistenceReader reader, State state, Random random)
        {
            Address address = _addresses[random.Next(_addresses.Length)];
            Account? account = reader.GetAccount(address);
            Account? expected = state.Accounts.GetValueOrDefault(address);
            return Equals(account, expected)
                ? null
                : $"account {address} at block {state.Block}: read {account}, expected {expected}";
        }

        private static ValueHash256 HashOf(Address address) => ValueKeccak.Compute(address.Bytes);

        private static ValueHash256 HashOf(in UInt256 slot) => ValueKeccak.Compute(slot.ToBigEndian());

        public sealed record State(ulong Block, ImmutableDictionary<Address, Account> Accounts, ImmutableDictionary<(Address, UInt256), UInt256> Slots)
        {
            public StateId Id => new(Block, Keccak.EmptyTreeHash);
        }

        private sealed class Reader(State state) : IPersistence.IPersistenceReader
        {
            public Account? GetAccount(Address address) => state.Accounts.GetValueOrDefault(address);

            public bool TryGetSlot(Address address, in UInt256 slot, ref UInt256 outValue)
            {
                if (!state.Slots.TryGetValue((address, slot), out UInt256 value)) return false;
                outValue = value;
                return true;
            }

            public StateId CurrentState => state.Id;
            public MigrationCursor? GetMigrationCursor() => null;
            public bool TryLoadStateRlp<TArg>(in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => false;
            public bool TryLoadStorageRlp<TArg>(Hash256 address, in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => false;
            public bool TryLoadStateRlp<TArg>(in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => false;
            public bool TryLoadStorageRlp<TArg>(in ValueHash256 address, in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => false;
            public byte[]? GetAccountRaw(in ValueHash256 addrHash) => null;
            public bool TryGetStorageRaw(in ValueHash256 addrHash, in ValueHash256 slotHash, ref UInt256 value) => false;
            public IPersistence.IFlatIterator CreateAccountIterator(in ValueHash256 startKey, in ValueHash256 endKey) => throw new NotSupportedException();
            public IPersistence.IFlatIterator CreateStorageIterator(in ValueHash256 accountKey, in ValueHash256 startSlotKey, in ValueHash256 endSlotKey) => throw new NotSupportedException();
            public bool IsPreimageMode => false;
            public void Dispose() { }
        }

        /// <summary>Applies its writes in order and publishes them as one new state on dispose, as a database batch does.</summary>
        private sealed class WriteBatch(ModelPersistence model, State from, ulong block) : IPersistence.IWriteBatch
        {
            private readonly ImmutableDictionary<Address, Account>.Builder _accounts = from.Accounts.ToBuilder();
            private readonly ImmutableDictionary<(Address, UInt256), UInt256>.Builder _slots = from.Slots.ToBuilder();

            public void SelfDestruct(Address addr) => RemoveSlots(addr, ValueKeccak.Zero, ValueKeccak.Zero, all: true);

            public void SetAccount(Address addr, Account? account)
            {
                if (account is null) _accounts.Remove(addr);
                else _accounts[addr] = account;
            }

            public void SetStorage(Address addr, in UInt256 slot, in UInt256? value)
            {
                if (value is null) _slots.Remove((addr, slot));
                else _slots[(addr, slot)] = value.Value;
            }

            public void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue) =>
                _slots[(model._addressesByHash[addrHash], model._slotsByHash[slotHash])] = new UInt256(rlpValue, isBigEndian: true);

            public void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account) => _accounts[model._addressesByHash[addrHash]] = account.ToAccount();

            public void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath)
            {
                foreach (Address address in model._addresses)
                {
                    ValueHash256 hash = HashOf(address);
                    if (hash.CompareTo(fromPath) >= 0 && hash.CompareTo(toPath) <= 0) _accounts.Remove(address);
                }
            }

            // A zero upper bound stands for the whole range here.
            public void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath) =>
                RemoveSlots(model._addressesByHash[addressHash], fromPath, toPath, all: toPath == ValueKeccak.Zero);

            public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount)
            {
                foreach (Address address in model._addresses)
                {
                    ValueHash256 hash = HashOf(address);
                    if (hash.CompareTo(fromPath) >= 0 && hash.CompareTo(toPath) <= 0 && hash != keptAccount) RemoveSlots(address, ValueKeccak.Zero, ValueKeccak.Zero, all: true);
                }
            }

            public void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp) { }
            public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp) { }
            public void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to) { }
            public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to) { }
            public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to, Action? beforeDelete) { }
            public void SetMigrationCursor(in MigrationCursor? cursor) { }

            public void Dispose() => Volatile.Write(ref model._state, new State(block, _accounts.ToImmutable(), _slots.ToImmutable()));

            private void RemoveSlots(Address address, in ValueHash256 fromPath, in ValueHash256 toPath, bool all)
            {
                foreach (UInt256 slot in model._slots)
                {
                    ValueHash256 hash = HashOf(slot);
                    if (all || (hash.CompareTo(fromPath) >= 0 && hash.CompareTo(toPath) <= 0)) _slots.Remove((address, slot));
                }
            }
        }
    }

    public sealed class FakePersistence : IPersistence
    {
        public StateId ReaderState = Basis0;
        public int AccountReads;
        public int SlotReads;
        public bool AccountExists = true;
        public bool SlotExists = true;
        public bool ThrowOnReaderDispose;
        public readonly List<Address> PrefetchedAccounts = [];
        public readonly List<StorageCell> PrefetchedSlots = [];
        public readonly List<Address> PlannedAccounts = [];
        public readonly List<StorageCell> PlannedSlots = [];
        public IPersistence.PrefetchColumns Plan = IPersistence.PrefetchColumns.All;
        public FakeWriteBatch? LastWriteBatch;

        public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None) => new Reader(this);
        public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None) => LastWriteBatch = new FakeWriteBatch();
        public void Flush() { }
        public void Clear() { }

        private sealed class Reader(FakePersistence parent) : IPersistence.IPersistenceReader, IPersistence.IPrefetchingReader
        {
            public Account? GetAccount(Address address)
            {
                parent.AccountReads++;
                return parent.AccountExists ? new Account(1, 100) : null;
            }

            public bool TryGetSlot(Address address, in UInt256 slot, ref UInt256 outValue)
            {
                parent.SlotReads++;
                if (!parent.SlotExists) return false;
                outValue = BaseFlatPersistence.DecodeSlotValue([0x11]);
                return true;
            }

            public StateId CurrentState => parent.ReaderState;
            public MigrationCursor? GetMigrationCursor() => null;
            public bool TryLoadStateRlp<TArg>(in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => false;
            public bool TryLoadStorageRlp<TArg>(Hash256 address, in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => false;
            public bool TryLoadStateRlp<TArg>(in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => false;
            public bool TryLoadStorageRlp<TArg>(in ValueHash256 address, in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => false;
            public byte[]? GetAccountRaw(in ValueHash256 addrHash) => null;
            public bool TryGetStorageRaw(in ValueHash256 addrHash, in ValueHash256 slotHash, ref UInt256 value) => false;
            public IPersistence.IFlatIterator CreateAccountIterator(in ValueHash256 startKey, in ValueHash256 endKey) => throw new NotSupportedException();
            public IPersistence.IFlatIterator CreateStorageIterator(in ValueHash256 accountKey, in ValueHash256 startSlotKey, in ValueHash256 endSlotKey) => throw new NotSupportedException();
            public bool IsPreimageMode => false;

            public bool SupportsPrefetch => true;

            public IPersistence.PrefetchColumns PlanPrefetch(Span<Address> accountSamples, Span<StorageCell> slotSamples)
            {
                parent.PlannedAccounts.AddRange(accountSamples);
                parent.PlannedSlots.AddRange(slotSamples);
                return parent.Plan;
            }

            public void Prefetch(IPersistence.PrefetchColumns columns, Span<Address> accounts, Span<StorageCell> slots, CancellationToken cancellationToken)
            {
                parent.PrefetchedAccounts.AddRange(accounts);
                parent.PrefetchedSlots.AddRange(slots);
            }

            public void Dispose()
            {
                if (parent.ThrowOnReaderDispose) throw new InvalidOperationException("The inner reader failed to dispose");
            }
        }
    }
}
