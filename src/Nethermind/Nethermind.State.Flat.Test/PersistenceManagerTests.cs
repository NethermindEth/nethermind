// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.PersistedSnapshots.Storage;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.State.Flat.Test;

[TestFixture]
public class PersistenceManagerTests
{
    private PersistenceManager _persistenceManager = null!;
    private FlatDbConfig _config = null!;
    private TestFinalizedStateProvider _finalizedStateProvider = null!;
    private FlatTestContainer _tier = null!;
    private SnapshotRepository _snapshotRepository = null!;
    private IPersistence _persistence = null!;
    private IPersistedSnapshotCompactor _persistedSnapshotCompactor = null!;
    private ResourcePool _resourcePool = null!;
    private StateId Block0 = new(0, Keccak.EmptyTreeHash);

    [SetUp]
    public void SetUp()
    {
        _config = new FlatDbConfig
        {
            CompactSize = 16,
            CompactionOffset = 0,
            MinReorgDepth = 64,
            MaxInMemoryBaseSnapshotCount = 128 + 32,
            MaxReorgDepth = 256,
            LongFinalityMaxReorgDepth = 90000,
            EnableLongFinality = true
        };

        _resourcePool = new ResourcePool(_config);
        _finalizedStateProvider = new TestFinalizedStateProvider();
        // SnapshotRepository owns both tiers over a real temp-dir-backed persisted store, wired the
        // production way through FlatWorldStateModule; the container pairs it with its loader (load on
        // build, teardown on dispose).
        _tier = new FlatTestContainer(_config, finalizedStateProvider: _finalizedStateProvider);
        _snapshotRepository = _tier.Repository;
        _persistence = Substitute.For<IPersistence>();

        IPersistence.IPersistenceReader persistenceReader = Substitute.For<IPersistence.IPersistenceReader>();
        persistenceReader.CurrentState.Returns(Block0);
        _persistence.CreateReader().Returns(persistenceReader);

        _persistedSnapshotCompactor = Substitute.For<IPersistedSnapshotCompactor>();

        _persistenceManager = new PersistenceManager(
            _config,
            _tier.Resolve<ICompactionSchedule>(),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());
    }

    [TearDown]
    public async Task TearDown()
    {
        _persistenceManager.Dispose();
        await _persistedSnapshotCompactor.DisposeAsync();
        _tier.Dispose();
    }

    private StateId CreateStateId(ulong blockNumber, byte rootByte = 0)
    {
        byte[] bytes = new byte[32];
        bytes[0] = rootByte;
        return new StateId(blockNumber, new ValueHash256(bytes));
    }

    private Snapshot CreateSnapshot(StateId from, StateId to, bool compacted = false, Action<Snapshot>? populate = null)
    {
        Snapshot snapshot = _resourcePool.CreateSnapshot(from, to, ResourcePool.Usage.ReadOnlyProcessingEnv);
        snapshot.Content.Accounts[TestItem.AddressA] = new Account(1, 100);
        populate?.Invoke(snapshot);

        if (compacted)
        {
            _snapshotRepository.TryAdd(snapshot, SnapshotTier.InMemoryCompacted);
        }
        else
        {
            _snapshotRepository.TryAdd(snapshot, SnapshotTier.InMemoryBase);
        }

        // AddStateId is needed for GetStatesAtBlockNumber to work
        _snapshotRepository.AddStateId(to);

        // The repository owns the snapshot it holds, so the caller gets a lease of its own to dispose.
        snapshot.AcquireLease();
        return snapshot;
    }

    // Persist a base directly into the (real) persisted tier, bypassing the in-memory tier.
    private void PersistBase(StateId from, StateId to)
    {
        Snapshot snapshot = _resourcePool.CreateSnapshot(from, to, ResourcePool.Usage.MainBlockProcessing);
        snapshot.Content.Accounts[TestItem.AddressA] = new Account(1, 100);
        _tier.ConvertToPersistedBase(snapshot).Dispose();
    }

    private Snapshot CreateSnapshotWithSelfDestruct(StateId from, StateId to)
    {
        Snapshot snapshot = _resourcePool.CreateSnapshot(from, to, ResourcePool.Usage.ReadOnlyProcessingEnv);
        snapshot.Content.SelfDestructedStorageAddresses[TestItem.AddressA] = false; // false = should be processed
        return snapshot;
    }

    [Test]
    public void GetCurrentPersistedStateId_does_not_overwrite_the_state_of_a_persist_that_finished_meanwhile()
    {
        StateId persisted = CreateStateId(1, 1);
        using Snapshot snapshot = CreateSnapshot(Block0, persisted);
        _snapshotRepository.SetLastCommittedStateId(persisted);

        bool persistDuringRead = true;
        IPersistence.IPersistenceReader reader = Substitute.For<IPersistence.IPersistenceReader>();
        reader.CurrentState.Returns(_ =>
        {
            if (persistDuringRead)
            {
                persistDuringRead = false;
                _persistenceManager.FlushToPersistence(default);
            }
            return Block0;
        });
        _persistence.CreateReader().Returns(reader);

        StateId duringPersist = _persistenceManager.GetCurrentPersistedStateId();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(duringPersist, Is.EqualTo(persisted));
            Assert.That(_persistenceManager.GetCurrentPersistedStateId(), Is.EqualTo(persisted));
        }
    }

    [Test]
    public void TryWriteOnPersistedState_writes_only_on_the_expected_state_and_never_waits_for_the_lock()
    {
        IPersistence.IPersistenceReader syncReader = Substitute.For<IPersistence.IPersistenceReader>();
        syncReader.CurrentState.Returns(Block0);
        _persistence.CreateReader(ReaderFlags.Sync).Returns(syncReader);
        FakeWriteBatch batch = new();
        _persistence.CreateWriteBatch(Block0, Block0).Returns(batch);

        IPersistence.IWriteBatch? written = null;
        bool writtenWhileLocked = true;
        bool wrote = _persistenceManager.TryWriteOnPersistedState(Block0, b =>
        {
            written = b;
            writtenWhileLocked = _persistenceManager.TryWriteOnPersistedState(Block0, static _ => Assert.Fail("written while locked"));
        });
        bool wroteOnMovedState = _persistenceManager.TryWriteOnPersistedState(CreateStateId(1, 1), static _ => Assert.Fail("written on a moved state"));
        bool wroteAfterRelease = _persistenceManager.TryWriteOnPersistedState(Block0, static _ => { });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrote, Is.True);
            Assert.That(written, Is.SameAs(batch));
            Assert.That(writtenWhileLocked, Is.False, "the lock is held until the batch is disposed");
            Assert.That(wroteOnMovedState, Is.False);
            Assert.That(wroteAfterRelease, Is.True, "the lock is released");
            Assert.That(batch.DisposeCount, Is.EqualTo(2));
            Assert.That(batch.AbortCount, Is.Zero, "a write that completes is committed");
        }
    }

    [Test]
    public void TryWriteOnPersistedState_WhenTheWriteThrows_CommitsNothingAndReleasesTheLock()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance);
        Account seeded = new(3, 300);
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.PreGenesis, Block0, WriteFlags.None))
            batch.SetAccount(TestItem.AddressC, seeded);
        using PersistenceManager persistenceManager = CreatePersistenceManager(persistence);

        Account account = new(1, 100);
        MigrationCursor cursor = new(ValueKeccak.Compute("cursor"), null);
        InvalidOperationException failure = new("write failed");
        InvalidOperationException? thrown = Assert.Throws<InvalidOperationException>(() =>
            persistenceManager.TryWriteOnPersistedState(Block0, b =>
            {
                Write(b);
                throw failure;
            }));

        using (IPersistence.IPersistenceReader reader = persistence.CreateReader())
        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(reader.CurrentState, Is.EqualTo(Block0));
            Assert.That(reader.GetAccount(TestItem.AddressA), Is.Null, "the write of the failed callback is not committed");
            Assert.That(BasePersistence.ReadMigrationCursor(metadata), Is.Null, "neither is its migration cursor");
            Assert.That(reader.GetAccount(TestItem.AddressC), Is.EqualTo(seeded));
        }

        bool wrote = persistenceManager.TryWriteOnPersistedState(Block0, Write);

        using (IPersistence.IPersistenceReader reader = persistence.CreateReader())
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrote, Is.True, "the failed write released the lock");
            Assert.That(reader.CurrentState, Is.EqualTo(Block0));
            Assert.That(reader.GetAccount(TestItem.AddressA), Is.EqualTo(account));
            Assert.That(BasePersistence.ReadMigrationCursor(metadata), Is.EqualTo(cursor));
        }

        void Write(IPersistence.IWriteBatch batch)
        {
            batch.SetAccount(TestItem.AddressA, account);
            batch.SetMigrationCursor(cursor);
        }
    }

    [Test]
    public async Task AddToPersistence_PinnedHead_RetainsUnfinalizedPersistedForks()
    {
        const int ForkCount = 400;
        StateId latest = Block0;
        for (int i = 1; i <= ForkCount; i++)
        {
            StateId setup = new(1, Keccak.Compute($"setup-{i}"));
            latest = new(2, Keccak.Compute($"test-{i}"));
            CreateSnapshot(Block0, setup);
            _snapshotRepository.SetLastCommittedStateId(setup);
            await _persistenceManager.AddToPersistence(setup);
            CreateSnapshot(setup, latest);
            _snapshotRepository.SetLastCommittedStateId(latest);
            await _persistenceManager.AddToPersistence(latest);
        }

        using AssembledSnapshotResult assembled = _snapshotRepository.AssembleSnapshots(latest, Block0, 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_persistenceManager.GetCurrentPersistedStateId(), Is.EqualTo(Block0));
            Assert.That(_snapshotRepository.SnapshotCount, Is.EqualTo(_config.MaxInMemoryBaseSnapshotCount));
            Assert.That(assembled.InMemory.Count + assembled.Persisted.Count, Is.EqualTo(2));
            Assert.That(_snapshotRepository.PersistedSnapshotCount,
                Is.EqualTo(ForkCount * 2 - _config.MaxInMemoryBaseSnapshotCount));
        }
    }

    [Test]
    public void RemoveFinalizedPersistedForks_RemovesDescendantsOfPrunedFork([Values] bool compactedGrandchild)
    {
        StateId canonical1 = CreateStateId(1, 1);
        StateId canonical2 = CreateStateId(2, 1);
        StateId tip = CreateStateId(3, 1);
        StateId orphan1 = CreateStateId(1, 2);
        StateId orphan2 = CreateStateId(2, 2);
        StateId orphan3 = CreateStateId(3, 2);
        PersistBase(Block0, canonical1);
        PersistBase(canonical1, canonical2);
        PersistBase(canonical2, tip);
        PersistBase(Block0, orphan1);
        PersistBase(orphan1, orphan2);
        using Snapshot orphanSnapshot = CreateSnapshot(orphan2, orphan3, compacted: compactedGrandchild);
        _snapshotRepository.SetLastCommittedStateId(tip);
        _finalizedStateProvider.SetFinalizedBlockNumber(1);
        _finalizedStateProvider.SetFinalizedStateRootAt(1, new Hash256(canonical1.StateRoot));

        _snapshotRepository.RemoveFinalizedPersistedForks(Block0);

        using AssembledSnapshotResult assembled = _snapshotRepository.AssembleSnapshots(tip, Block0, 3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_snapshotRepository.HasState(orphan1), Is.False);
            Assert.That(_snapshotRepository.HasState(orphan2), Is.False);
            Assert.That(_snapshotRepository.HasState(orphan3), Is.False);
            Assert.That(_snapshotRepository.PersistedSnapshotCount, Is.EqualTo(3));
            Assert.That(_snapshotRepository.SnapshotCount, Is.Zero);
            Assert.That(_snapshotRepository.CompactedSnapshotCount, Is.Zero);
            Assert.That(assembled.Persisted.Count, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task AddToPersistence_PrunesOnlyKnownFinalizedPersistedForks(
        [Values(0ul, 1ul, 2ul)] ulong finalizedBlock,
        [Values(0ul, 1ul, 2ul)] ulong rootLookupCeiling,
        [Values] bool pruneDirectly)
    {
        StateId canonical1 = CreateStateId(1, 1);
        StateId canonical2 = CreateStateId(2, 1);
        StateId orphan1 = CreateStateId(1, 2);
        StateId orphan2 = CreateStateId(2, 2);
        StateId tip = CreateStateId(3, 1);
        StateId sibling = CreateStateId(3, 2);
        PersistBase(Block0, canonical1);
        PersistBase(canonical1, canonical2);
        PersistBase(Block0, orphan1);
        PersistBase(orphan1, orphan2);
        PersistBase(canonical2, tip);
        PersistBase(canonical2, sibling);
        _snapshotRepository.SetLastCommittedStateId(tip);
        _finalizedStateProvider.SetFinalizedBlockNumber(finalizedBlock);
        _finalizedStateProvider.RootLookupCeiling = rootLookupCeiling;
        _finalizedStateProvider.SetFinalizedStateRootAt(1, new Hash256(canonical1.StateRoot));
        _finalizedStateProvider.SetFinalizedStateRootAt(2, new Hash256(canonical2.StateRoot));

        Assert.That(_snapshotRepository.TryLeaseBasePersistedSnapshot(orphan1, out PersistedSnapshot? reader), Is.True);
        ArenaReservation reservation = reader!.Reservation;
        bool pruneParent = finalizedBlock >= 1 && rootLookupCeiling >= 1;
        bool pruneChild = pruneParent;
        int expectedCount = 6 - (pruneParent ? 1 : 0) - (pruneChild ? 1 : 0);
        using (reader)
        {
            if (pruneDirectly) _snapshotRepository.RemoveFinalizedPersistedForks(Block0);
            else await _persistenceManager.AddToPersistence(tip);

            using AssembledSnapshotResult assembled = _snapshotRepository.AssembleSnapshots(tip, Block0, 3);
            List<CatalogEntry> catalog = [.. _tier.Resolve<ISnapshotCatalog>().Load()];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_persistenceManager.GetCurrentPersistedStateId(), Is.EqualTo(Block0));
                Assert.That(_snapshotRepository.PersistedSnapshotCount, Is.EqualTo(expectedCount));
                Assert.That(catalog, Has.Count.EqualTo(expectedCount));
                Assert.That(_snapshotRepository.HasBasePersistedSnapshot(orphan1), Is.EqualTo(!pruneParent));
                Assert.That(_snapshotRepository.HasBasePersistedSnapshot(orphan2), Is.EqualTo(!pruneChild));
                Assert.That(_snapshotRepository.HasBasePersistedSnapshot(sibling), Is.True);
                Assert.That(assembled.Persisted.Count, Is.EqualTo(3), "canonical ancestry is still needed above the RocksDB state");
                Assert.That(reader.TryGetAccount(TestItem.AddressA, out Account? account), Is.True);
                Assert.That(account, Is.EqualTo(new Account(1, 100)), "an existing reader survives pruning");
            }
        }

        if (pruneParent)
            Assert.That(reservation.AcquireLease, Throws.TypeOf<System.InvalidOperationException>(),
                "the orphan's arena reservation is released after its last reader");

        if (finalizedBlock == 2 && rootLookupCeiling < 2)
        {
            _finalizedStateProvider.RootLookupCeiling = 2;
            await _persistenceManager.AddToPersistence(tip);
            Assert.That(_snapshotRepository.PersistedSnapshotCount, Is.EqualTo(4),
                "missing roots must be retried even when the finalized height has not advanced");
        }
        _persistence.DidNotReceive().CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>());
    }

    [TestCase(true, false, true)]
    [TestCase(false, false, true)]
    [TestCase(false, true, true)]
    [TestCase(true, false, false)]
    public async Task AddToPersistence_CachesFinalizedRootsUntilHeightsExpire(bool connectedToPersistedState, bool hasFork, bool pruneSnapshots)
    {
        StateId parent = CreateStateId(1);
        StateId tip = CreateStateId(2);
        StateId from = connectedToPersistedState ? Block0 : CreateStateId(0, 2);
        PersistBase(from, parent);
        PersistBase(parent, tip);
        StateId orphan = CreateStateId(1, 2);
        if (hasFork) PersistBase(from, orphan);
        _snapshotRepository.SetLastCommittedStateId(tip);
        _finalizedStateProvider.SetFinalizedBlockNumber(2);
        _finalizedStateProvider.SetFinalizedStateRootAt(1, new Hash256(parent.StateRoot));
        _finalizedStateProvider.SetFinalizedStateRootAt(2, new Hash256(tip.StateRoot));

        await _persistenceManager.AddToPersistence(tip);
        await _persistenceManager.AddToPersistence(tip);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_finalizedStateProvider.GetLookupCount(1), Is.EqualTo(1));
            Assert.That(_finalizedStateProvider.GetLookupCount(2), Is.EqualTo(1));
            Assert.That(_snapshotRepository.HasBasePersistedSnapshot(orphan), Is.EqualTo(hasFork));
        }

        if (pruneSnapshots)
        {
            _snapshotRepository.RemovePersistedStatesUntil(2);
            PersistBase(Block0, parent);
        }
        else
        {
            _snapshotRepository.RemoveFinalizedPersistedForks(tip);
        }
        await _persistenceManager.AddToPersistence(tip);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_finalizedStateProvider.GetLookupCount(1), Is.EqualTo(2), "the expired height must be evicted from the cache");
            Assert.That(_finalizedStateProvider.GetLookupCount(2), Is.EqualTo(1));
        }
    }

    [TestCase(2ul, false)]
    [TestCase(2ul, true)]
    [TestCase(100ul, false)]
    public async Task AddToPersistence_DefersFinalizedForkPruningWhenLocalChainDisagrees(ulong finalizedBlock, bool anchorMatches)
    {
        StateId parent = CreateStateId(1, 1);
        StateId tip = CreateStateId(2, 1);
        PersistBase(Block0, parent);
        PersistBase(parent, tip);
        _snapshotRepository.SetLastCommittedStateId(tip);
        _finalizedStateProvider.SetFinalizedBlockNumber(finalizedBlock);
        _finalizedStateProvider.SetFinalizedStateRootAt(1, TestItem.KeccakA);
        _finalizedStateProvider.SetFinalizedStateRootAt(2, anchorMatches ? new Hash256(tip.StateRoot) : TestItem.KeccakB);

        await _persistenceManager.AddToPersistence(tip);
        using (AssembledSnapshotResult assembled = _snapshotRepository.AssembleSnapshots(tip, Block0, 2))
            Assert.That(assembled.Persisted.Count, Is.EqualTo(2), "the branch being built must retain its ancestry");

        _finalizedStateProvider.SetFinalizedBlockNumber(2);
        _finalizedStateProvider.SetFinalizedStateRootAt(1, new Hash256(parent.StateRoot));
        _finalizedStateProvider.SetFinalizedStateRootAt(2, new Hash256(tip.StateRoot));
        StateId orphan = CreateStateId(1, 2);
        PersistBase(Block0, orphan);
        await _persistenceManager.AddToPersistence(tip);
        Assert.That(_snapshotRepository.HasBasePersistedSnapshot(orphan), Is.False,
            "pruning resumes after finality agrees with the local chain");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AddToPersistence_FinalizedPruningPreservesCurrentPersistedBase(bool rootMatches)
    {
        StateId persisted = CreateStateId(1, 1);
        StateId tip = CreateStateId(2, 1);
        PersistBase(Block0, persisted);
        PersistBase(persisted, tip);
        StateId sibling = CreateStateId(1, 2);
        PersistBase(Block0, sibling);
        _persistence.CreateReader().CurrentState.Returns(persisted);
        _persistenceManager.ResetPersistedStateId();
        _snapshotRepository.SetLastCommittedStateId(tip);
        _finalizedStateProvider.SetFinalizedBlockNumber(2);
        _finalizedStateProvider.SetFinalizedStateRootAt(1, rootMatches ? new Hash256(persisted.StateRoot) : TestItem.KeccakA);
        _finalizedStateProvider.SetFinalizedStateRootAt(2, new Hash256(tip.StateRoot));

        await _persistenceManager.AddToPersistence(tip);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_snapshotRepository.HasBasePersistedSnapshot(persisted), Is.True);
            Assert.That(_snapshotRepository.HasBasePersistedSnapshot(sibling), Is.False);
        }
    }

    [Test]
    public void RemoveFinalizedPersistedForks_PrunesAcrossPruneBatches()
    {
        const ulong TipBlock = 1001;
        StateId parent = Block0;
        for (ulong block = 1; block <= TipBlock; block++)
        {
            StateId canonical = CreateStateId(block, 1);
            PersistBase(parent, canonical);
            _finalizedStateProvider.SetFinalizedStateRootAt(block, new Hash256(canonical.StateRoot));
            parent = canonical;
        }
        StateId firstBatchOrphan = CreateStateId(1, 2);
        StateId secondBatchOrphan = CreateStateId(1000, 2);
        PersistBase(Block0, firstBatchOrphan);
        PersistBase(CreateStateId(999, 1), secondBatchOrphan);
        _snapshotRepository.SetLastCommittedStateId(parent);
        _finalizedStateProvider.SetFinalizedBlockNumber(TipBlock);

        // Direct call: at this depth AddToPersistence would also take the finalized RocksDB persist path.
        _snapshotRepository.RemoveFinalizedPersistedForks(Block0);

        using AssembledSnapshotResult assembled = _snapshotRepository.AssembleSnapshots(parent, Block0, (int)TipBlock);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_snapshotRepository.HasBasePersistedSnapshot(firstBatchOrphan), Is.False);
            Assert.That(_snapshotRepository.HasBasePersistedSnapshot(secondBatchOrphan), Is.False);
            Assert.That(_snapshotRepository.PersistedSnapshotCount, Is.EqualTo((int)TipBlock));
            Assert.That(assembled.Persisted.Count, Is.EqualTo((int)TipBlock));
        }
    }

    [Test]
    public async Task AddToPersistence_ReusesVerifiedAncestryUntilReorg([Values] bool reorg, [Values] bool orphanRootAboveParent)
    {
        // Same-height states enumerate by root, so one variant evaluates the orphan after the parent invalidated the height's root.
        StateId parent = CreateStateId(1, orphanRootAboveParent ? (byte)1 : (byte)3);
        StateId orphan = CreateStateId(1, orphanRootAboveParent ? (byte)3 : (byte)1);
        StateId tip = CreateStateId(2, 1);
        PersistBase(Block0, parent);
        PersistBase(parent, tip);
        PersistBase(Block0, orphan);
        _snapshotRepository.SetLastCommittedStateId(tip);
        _finalizedStateProvider.SetFinalizedBlockNumber(2);
        _finalizedStateProvider.SetFinalizedStateRootAt(1, TestItem.KeccakA);
        _finalizedStateProvider.SetFinalizedStateRootAt(2, new Hash256(tip.StateRoot));
        await _persistenceManager.AddToPersistence(tip);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_snapshotRepository.HasBasePersistedSnapshot(parent), Is.True, "a locally committed ancestor outranks a lagging canonical root");
            Assert.That(_snapshotRepository.HasBasePersistedSnapshot(orphan), Is.False, "a sibling at the same height is still pruned");
        }

        StateId next;
        if (reorg)
        {
            StateId altParent = CreateStateId(1, 2);
            next = CreateStateId(2, 2);
            PersistBase(Block0, altParent);
            PersistBase(altParent, next);
            _finalizedStateProvider.SetFinalizedStateRootAt(1, new Hash256(altParent.StateRoot));
            _finalizedStateProvider.SetFinalizedStateRootAt(2, new Hash256(next.StateRoot));
        }
        else
        {
            next = CreateStateId(3, 1);
            PersistBase(tip, next);
        }
        _snapshotRepository.SetLastCommittedStateId(next);
        // The first pass after a reorg only invalidates the stale cached root at the finalized tip.
        await _persistenceManager.AddToPersistence(next);
        await _persistenceManager.AddToPersistence(next);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_snapshotRepository.HasBasePersistedSnapshot(parent), Is.EqualTo(!reorg));
            Assert.That(_snapshotRepository.HasBasePersistedSnapshot(tip), Is.EqualTo(!reorg));
        }
    }

    [Test]
    public void DetermineSnapshotAction_InsufficientInMemoryDepth_ReturnsNull()
    {
        // Two independent reasons for null: the depth above the fold target (60-16=44) is under
        // MinReorgDepth (64), and no seed is configured at 16.
        StateId persisted = Block0;
        StateId latest = CreateStateId(60);
        _finalizedStateProvider.SetFinalizedBlockNumber(100);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null);
            Assert.That(toConvert, Is.Null);
        }
    }

    [TestCase(true, TestName = "DetermineSnapshotAction_SufficientDepthAndFinalized_ReturnsCompactedSnapshot")]
    [TestCase(false, TestName = "DetermineSnapshotAction_SufficientDepthAndFinalized_BaseAtFinalizedBlock")]
    public void DetermineSnapshotAction_SufficientDepthAndFinalized(bool useCompacted)
    {
        // Persisted at Block0, latest at 100, finalized at the target block (= the single seed).
        // With CompactSize=16, finalized must be >= persisted + 16 for the normal-trigger seed to
        // engage; the non-compacted case uses a base at block 16 to satisfy that gate.
        StateId persisted = Block0;
        StateId latest = CreateStateId(100);

        StateId target = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(target.StateRoot.Bytes));

        using Snapshot expectedSnapshot = CreateSnapshot(persisted, target, compacted: useCompacted);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Not.Null);
            Assert.That(toConvert, Is.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toPersist!.From, Is.EqualTo(persisted));
            Assert.That(toPersist.To, Is.EqualTo(target));
        }

        toPersist.Dispose();
    }

    [Test]
    public void DetermineSnapshotAction_FreshDb_PersistsGenesisBaseFirst()
    {
        // Nothing persisted yet (PreGenesis). The schedule anchors the next compaction boundary at
        // genesis (block 16) instead of the ulong.MaxValue "no further boundary" sentinel, so the
        // finalized trigger engages from a fresh DB. The genesis base (PreGenesis -> Block0) is the
        // first persistable chunk: a single PreGenesis -> 16 span would be 17 (> CompactSize), so the
        // walk persists the genesis base before the wider Block0 -> 16 chunk.
        IPersistence.IPersistenceReader reader = Substitute.For<IPersistence.IPersistenceReader>();
        reader.CurrentState.Returns(StateId.PreGenesis);

        IPersistence persistence = Substitute.For<IPersistence>();
        persistence.CreateReader().Returns(reader);

        using PersistenceManager pm = new(
            _config,
            ScheduleHelper.CreateWithOffset(_config, 0),
            _finalizedStateProvider,
            persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());

        // Depth 101 is past MinReorgDepth + CompactSize (80) but far below the force-persist backstop
        // (90000), so only the finalized branch can produce a snapshot here.
        StateId boundary = CreateStateId(16);
        StateId latest = CreateStateId(100);
        _finalizedStateProvider.SetFinalizedBlockNumber(100);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(boundary.StateRoot.Bytes));

        using Snapshot genesis = CreateSnapshot(StateId.PreGenesis, Block0, compacted: false);
        using Snapshot boundaryChunk = CreateSnapshot(Block0, boundary, compacted: true);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, _) = pm.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toPersist!.From, Is.EqualTo(StateId.PreGenesis));
            Assert.That(toPersist.To, Is.EqualTo(Block0));
        }

        toPersist.Dispose();
    }

    [Test]
    public void DetermineSnapshotAction_UnfinalizedButBelowForceLimit_ReturnsNull()
    {
        // Depth (150) is below LongFinalityMaxReorgDepth (90000), so the backstop doesn't fire.
        // Finalized (10) < nextBoundary (16), so the normal-trigger gate also doesn't fire.
        // Neither Phase 1 path activates; Phase 2 is below the SnapshotCount threshold.
        StateId persisted = Block0;
        StateId latest = CreateStateId(150);
        _finalizedStateProvider.SetFinalizedBlockNumber(10);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null);
            Assert.That(toConvert, Is.Null);
        }
    }

    [Test]
    public void DetermineSnapshotAction_LongFinalityDisabled_SkipsConversionPath()
    {
        // In-memory depth ~301, finality stalled at block 10. With EnableLongFinality off, the
        // conversion path must not fire and we must not invoke the converter.
        _config.EnableLongFinality = false;
        _persistenceManager = new PersistenceManager(
            _config,
            ScheduleHelper.CreateWithOffset(_config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());

        StateId persisted = Block0;
        StateId latest = CreateStateId(300);
        StateId target = CreateStateId(1);
        _finalizedStateProvider.SetFinalizedBlockNumber(10);

        using Snapshot expectedSnapshot = CreateSnapshot(persisted, target, compacted: false);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = _persistenceManager.DetermineSnapshotAction(latest);

        // The load-bearing check: the long-finality conversion path is short-circuited.
        // toPersist may still be populated by the normal finalized-snapshot-to-RocksDB
        // fall-through (its behaviour is unchanged), but no persisted-snapshot conversion
        // and no force-persisted-snapshot was returned.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toConvert, Is.Null, "Conversion path must be gated when EnableLongFinality is false");
        }

        // Sanity: with the flag off no snapshot was converted into the persisted tier.
        toPersist?.Dispose();
        Assert.That(_snapshotRepository.PersistedSnapshotCount, Is.EqualTo(0));
    }

    [Test]
    public void DetermineSnapshotAction_BackstopExceeded_SeedsFromInMemoryTier()
    {
        // Backstop: snapshotsDepth (95000) > LongFinalityMaxReorgDepth (90000), finalized not in range.
        // Phase 1 must seed from the in-memory tier's latest registered state.
        StateId latest = CreateStateId(95000);
        // tierTip spans at most CompactSize from Block0 so the base it anchors is a persist candidate.
        StateId tierTip = CreateStateId(_config.CompactSize);
        _finalizedStateProvider.SetFinalizedBlockNumber(10);

        // CreateSnapshot registers the snapshot's To, so GetLastSnapshotId returns tierTip and the backstop
        // seeds on it; emulate a one-hop graph by registering a base at tierTip with From = Block0.
        using Snapshot expected = CreateSnapshot(Block0, tierTip, compacted: false);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(toConvert, Is.Null);
            // The backstop seed lands on tierTip; the BFS finds the in-memory base whose From == Block0
            // (currentPersistedState) and returns it as toPersist.
            Assert.That(toPersist, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toPersist!.From, Is.EqualTo(Block0));
            Assert.That(toPersist.To, Is.EqualTo(tierTip));
        }

        toPersist.Dispose();
    }

    // With MinReorgDepth >= the configured backstop, the effective backstop is raised to
    // MinReorgDepth + CompactSize (90016). A depth just past the configured 90000 does NOT force-persist.
    // Under long finality the forced persist waits one more CompactSize (90032), so a fold of up to
    // CompactSize keeps the new base at or below the window floor (head - backstop).
    [TestCase(90001, false, TestName = "DetermineSnapshotAction_BackstopRaised_BelowMinPlusCompactSize_NoForce")]
    [TestCase(90032, false, TestName = "DetermineSnapshotAction_BackstopRaised_AtBackstopPlusCompactSize_NoForce")]
    [TestCase(90033, true, TestName = "DetermineSnapshotAction_BackstopRaised_PastBackstopPlusCompactSize_Forces")]
    public void DetermineSnapshotAction_BackstopRaisedAboveMinReorgDepth(int latestBlock, bool expectForcedPersist)
    {
        // MinReorgDepth == configured backstop == 90000, CompactSize 16 → effective backstop 90016.
        FlatDbConfig config = new()
        {
            CompactSize = 16,
            MinReorgDepth = 90000,
            MaxReorgDepth = 90000,
            LongFinalityMaxReorgDepth = 90000,
            EnableLongFinality = true,
            MaxInMemoryBaseSnapshotCount = 160,
        };
        using PersistenceManager pm = new(
            config,
            ScheduleHelper.CreateWithOffset(config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());

        // Finalized below the next boundary so only the backstop (not the finalized trigger) can fire;
        // a registered base at tierTip gives FindSnapshotToPersist a candidate.
        StateId tierTip = CreateStateId(config.CompactSize);
        using Snapshot expected = CreateSnapshot(Block0, tierTip, compacted: false);
        _finalizedStateProvider.SetFinalizedBlockNumber(5);

        (_, Snapshot? toPersist, _) = pm.DetermineSnapshotAction(CreateStateId((ulong)latestBlock));

        Assert.That(toPersist is not null, Is.EqualTo(expectForcedPersist));
        toPersist?.Dispose();
    }

    // The window floor only applies under long finality. With EnableLongFinality=false the backstop is a
    // plain memory bound and nothing promises retention past it, so the forced persist fires one block past
    // the effective backstop (90016), without the extra CompactSize the long-finality case waits for.
    [TestCase(90016, false)]
    [TestCase(90017, true)]
    public void DetermineSnapshotAction_LongFinalityDisabled_ForcesPastBackstop(int latestBlock, bool expectForcedPersist)
    {
        FlatDbConfig config = new()
        {
            CompactSize = 16,
            MinReorgDepth = 90000,
            MaxReorgDepth = 90000,
            LongFinalityMaxReorgDepth = 90000,
            EnableLongFinality = false,
            MaxInMemoryBaseSnapshotCount = 160,
        };
        using PersistenceManager pm = new(
            config,
            ScheduleHelper.CreateWithOffset(config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());

        StateId tierTip = CreateStateId(config.CompactSize);
        using Snapshot expected = CreateSnapshot(Block0, tierTip, compacted: false);
        _finalizedStateProvider.SetFinalizedBlockNumber(5);

        (_, Snapshot? toPersist, _) = pm.DetermineSnapshotAction(CreateStateId((ulong)latestBlock));

        Assert.That(toPersist is not null, Is.EqualTo(expectForcedPersist));
        toPersist?.Dispose();
    }

    // A backstop within CompactSize of ulong.MaxValue ("never force-persist") must not wrap the
    // backstop + CompactSize threshold into a small depth.
    [Test]
    public void DetermineSnapshotAction_NearMaxBackstop_NeverForces([Values(ulong.MaxValue, ulong.MaxValue - 15)] ulong backstop)
    {
        FlatDbConfig config = new()
        {
            CompactSize = 16,
            MinReorgDepth = 128,
            LongFinalityMaxReorgDepth = backstop,
            EnableLongFinality = true,
            MaxInMemoryBaseSnapshotCount = 160,
        };
        using PersistenceManager pm = new(
            config,
            ScheduleHelper.CreateWithOffset(config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());

        using Snapshot expected = CreateSnapshot(Block0, CreateStateId(config.CompactSize), compacted: false);
        _finalizedStateProvider.SetFinalizedBlockNumber(5);

        (_, Snapshot? toPersist, _) = pm.DetermineSnapshotAction(CreateStateId(90000));

        Assert.That(toPersist, Is.Null);
        toPersist?.Dispose();
    }

    // EIP-8252: under the default long-finality config the force-persist backstop depth IS the
    // REORG_RETENTION_WINDOW. MinReorgDepth + CompactSize (128 + 32) stays far below it, so the effective
    // backstop is the window itself. A CompactSize fold right past the window would advance the base ahead
    // of the window floor (head - window) and prune state still inside the window, so the forced persist
    // fires only past window + CompactSize (the strict `>` in DetermineSnapshotAction).
    [TestCase(0UL, false, TestName = "DetermineSnapshotAction_BackstopAtRetentionWindow_AtWindow_NoForce")]
    [TestCase(32UL, false, TestName = "DetermineSnapshotAction_BackstopAtRetentionWindow_AtWindowPlusCompactSize_NoForce")]
    [TestCase(33UL, true, TestName = "DetermineSnapshotAction_BackstopAtRetentionWindow_PastWindowPlusCompactSize_Forces")]
    public void DetermineSnapshotAction_BackstopUsesReorgRetentionWindow(ulong pastWindow, bool expectForcedPersist)
    {
        FlatDbConfig config = new()
        {
            CompactSize = 32,
            MinReorgDepth = 128,
            MaxReorgDepth = 256,
            LongFinalityMaxReorgDepth = FlatDbConfig.ReorgRetentionWindow,
            EnableLongFinality = true,
            MaxInMemoryBaseSnapshotCount = 160,
        };
        using PersistenceManager pm = new(
            config,
            ScheduleHelper.CreateWithOffset(config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());

        // Finalized far below the next boundary so only the backstop (not the finalized trigger) can fire;
        // a registered base at tierTip gives FindSnapshotToPersist a candidate to return.
        StateId tierTip = CreateStateId(config.CompactSize);
        using Snapshot expected = CreateSnapshot(Block0, tierTip, compacted: false);
        _finalizedStateProvider.SetFinalizedBlockNumber(5);

        // The persisted base sits at Block0, so snapshotsDepth == the latest block number.
        (_, Snapshot? toPersist, _) = pm.DetermineSnapshotAction(CreateStateId(FlatDbConfig.ReorgRetentionWindow + pastWindow));

        Assert.That(toPersist is not null, Is.EqualTo(expectForcedPersist));
        toPersist?.Dispose();
    }

    // Under a finality stall the forced persist must keep every in-window block reconstructable. Fired right
    // past the window, the fold would move the base up to CompactSize past the window floor and prune the
    // oldest in-window blocks. Drive the persist one block past the window (no fold yet) and one block past
    // window + CompactSize (the fold runs), and check the floor block survives both.
    [TestCase(1UL, 0UL)]
    [TestCase(33UL, 32UL)]
    public async Task AddToPersistence_ForcedFoldAcrossWindowFloor_KeepsInWindowForkPointReadable(ulong pastWindow, ulong expectedBase)
    {
        FlatDbConfig config = new()
        {
            CompactSize = 32,
            MinReorgDepth = 128,
            MaxReorgDepth = 256,
            LongFinalityMaxReorgDepth = FlatDbConfig.ReorgRetentionWindow,
            EnableLongFinality = true,
            MaxInMemoryBaseSnapshotCount = 160,
        };
        using PersistenceManager pm = new(
            config,
            ScheduleHelper.CreateWithOffset(config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());

        ulong window = FlatDbConfig.ReorgRetentionWindow;

        // Base snapshots for blocks 1..CompactSize + 1, a compacted edge over the first CompactSize (the fold
        // picked first), then a compacted snapshot to the head.
        List<Snapshot> leases = [];
        List<StateId> canonical = [Block0];
        for (ulong b = 1; b <= config.CompactSize + 1; b++)
        {
            StateId s = CreateStateId(b);
            leases.Add(CreateSnapshot(canonical[^1], s));
            canonical.Add(s);
        }
        leases.Add(CreateSnapshot(Block0, canonical[(int)config.CompactSize], compacted: true));
        StateId head = CreateStateId(window + pastWindow);
        leases.Add(CreateSnapshot(canonical[^1], head, compacted: true));
        _snapshotRepository.SetLastCommittedStateId(head);
        _finalizedStateProvider.SetFinalizedBlockNumber(0); // finality stalled: the window, not finality, bounds retention

        await pm.AddToPersistence(head);

        ulong windowLow = head.BlockNumber - window; // the oldest block the window must retain
        StateId persistedBase = pm.GetCurrentPersistedStateId();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedBase.BlockNumber, Is.EqualTo(expectedBase), "forced persist fired at the wrong depth");
            // Base stayed at or below the floor...
            Assert.That(persistedBase.BlockNumber, Is.LessThanOrEqualTo(windowLow),
                "forced fold advanced the persisted base past the window floor");
            // ...and every in-window block's state is still present.
            for (ulong b = windowLow; b < (ulong)canonical.Count; b++)
                Assert.That(_snapshotRepository.HasState(canonical[(int)b]), Is.True,
                    $"post-state of in-window block {b} was pruned");
        }

        // Presence is not reconstructability: assemble the floor block's state through the normal read
        // path (the snapshot gather + ReadOnlySnapshotBundle that FlatStateReader reads through) and read
        // a known value, proving the state actually rebuilds rather than that a snapshot object exists.
        AssembledSnapshotResult assembled = _snapshotRepository.AssembleSnapshots(canonical[(int)windowLow], persistedBase, estimatedSize: 3);
        assembled.Persisted.Dispose(); // no persisted tier here; the bundle owns and disposes the in-memory list
        using (ReadOnlySnapshotBundle bundle = new(assembled.InMemory, Substitute.For<IPersistence.IPersistenceReader>(), false, PersistedSnapshotStack.Empty(), bufferPin: null))
            Assert.That(bundle.GetAccount(TestItem.AddressA), Is.EqualTo(new Account(1, 100)),
                "floor block state is reconstructable through the normal reader, not merely present");

        foreach (Snapshot s in leases) s.Dispose();
    }

    // A competing branch's newPayload advances the committed state ahead of the forkchoice-selected head.
    // The forced persist must fold along the forkchoice head's branch, not the committed one — else
    // RemoveSiblingAndDescendents prunes the selected head's branch. Assert the fold endpoint lands on the
    // forkchoice branch; seeding from the committed tip instead (the prior behaviour) lands it on the competing one.
    // The depth is measured from the forkchoice head too: with only the competing tip past the backstop, nothing persists.
    [TestCase(6UL, false, true, TestName = "DetermineSnapshotAction_ForcedPersist_FollowsForkchoiceHead_NotCommittedBranch")]
    [TestCase(3UL, true, false, TestName = "DetermineSnapshotAction_ForcedPersist_DepthFromForkchoiceHead_NotCommittedBranch")]
    public void DetermineSnapshotAction_ForcedPersist_AnchorsOnForkchoiceHead(ulong forkchoiceTip, bool enableLongFinality, bool expectPersist)
    {
        FlatDbConfig config = new()
        {
            CompactSize = 2,
            MinReorgDepth = 1,
            MaxReorgDepth = 3,
            LongFinalityMaxReorgDepth = 3,
            EnableLongFinality = enableLongFinality,
            MaxInMemoryBaseSnapshotCount = 160,
        };
        using PersistenceManager pm = new(
            config,
            ScheduleHelper.CreateWithOffset(config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());

        // Two branches from the persisted base (Block0): the forkchoice-selected one (root 1) and a competing
        // one (root 2) that newPayload extended further and committed.
        List<Snapshot> leases = [];
        List<StateId> forkchoiceBranch = [];
        StateId prevC = Block0, prevO = Block0, forkchoiceHead = Block0, committedTip = Block0;
        for (ulong b = 1; b <= forkchoiceTip; b++)
        {
            StateId c = CreateStateId(b, 1);
            leases.Add(CreateSnapshot(prevC, c));
            forkchoiceBranch.Add(c);
            prevC = forkchoiceHead = c;
        }
        for (ulong b = 1; b <= 7; b++)
        {
            StateId o = CreateStateId(b, 2);
            leases.Add(CreateSnapshot(prevO, o));
            prevO = committedTip = o;
        }
        _snapshotRepository.SetLastCommittedStateId(committedTip);
        _finalizedStateProvider.SetForkchoiceHead(forkchoiceHead);
        _finalizedStateProvider.SetFinalizedBlockNumber(0);

        (PersistedSnapshot? persisted, Snapshot? toPersist, _) = pm.DetermineSnapshotAction(committedTip);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted, Is.Null);
            if (expectPersist)
            {
                Assert.That(toPersist, Is.Not.Null, "the backstop must force-persist");
                Assert.That(forkchoiceBranch, Does.Contain(toPersist!.To),
                    "forced fold followed the forkchoice-selected head, not the committed competing branch");
            }
            else
            {
                Assert.That(toPersist, Is.Null, "only the competing tip is past the backstop; the forkchoice head is not");
            }
        }
        persisted?.Dispose();
        toPersist?.Dispose();
        foreach (Snapshot s in leases) s.Dispose();
    }

    [TestCase(0UL, 40UL, false, TestName = "DetermineSnapshotAction_ByteBudgetDisabled_FinalizedBelowFloor_ReturnsNull")]
    [TestCase(1UL, 40UL, false, TestName = "DetermineSnapshotAction_OverByteBudget_FinalizedBelowFloor_ReturnsNull")]
    [TestCase(1UL, 79UL, false, TestName = "DetermineSnapshotAction_OverByteBudget_FinalizedOneBelowFloor_ReturnsNull")]
    [TestCase(1UL, 80UL, true, TestName = "DetermineSnapshotAction_OverByteBudget_FinalizedAtFloor_Persists")]
    public void DetermineSnapshotAction_ByteBudget_FinalizedTriggerKeepsMinReorgDepth(ulong byteBudget, ulong latestBlock, bool expectPersist)
    {
        using PersistenceManager pm = CreateByteBudgetManager(byteBudget, enableLongFinality: false);

        StateId target = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(target.StateRoot.Bytes));

        using Snapshot expected = CreateSnapshot(Block0, target, compacted: true);
        Assert.That(_snapshotRepository.InMemoryBytes, Is.GreaterThan(0));

        (_, Snapshot? toPersist, _) = pm.DetermineSnapshotAction(CreateStateId(latestBlock));

        AssertPersistKeepsMinReorgDepth(toPersist, latestBlock, expectPersist);
    }

    private static void AssertPersistKeepsMinReorgDepth(Snapshot? toPersist, ulong latestBlock, bool expectPersist)
    {
        Assert.That(toPersist is not null, Is.EqualTo(expectPersist));
        if (toPersist is not null)
        {
            Assert.That(latestBlock - toPersist.To.BlockNumber, Is.GreaterThanOrEqualTo(ByteBudgetMinReorgDepth));
            toPersist.Dispose();
        }
    }

    private const ulong ByteBudgetMinReorgDepth = 64;

    private PersistenceManager CreateByteBudgetManager(ulong byteBudget, bool enableLongFinality, int maxInMemoryBaseSnapshotCount = 160, IFlatPersistenceCaptureHook? captureHook = null)
    {
        _config.MinReorgDepth = ByteBudgetMinReorgDepth;
        _config.EnableLongFinality = enableLongFinality;
        _config.MaxInMemoryBaseSnapshotCount = maxInMemoryBaseSnapshotCount;
        _config.MaxInMemorySnapshotBytes = byteBudget;

        _persistenceManager.Dispose();
        _tier.Dispose();
        _tier = new FlatTestContainer(_config, finalizedStateProvider: _finalizedStateProvider, configure: builder =>
        {
            builder
                .AddSingleton(_persistence)
                .AddSingleton(_persistedSnapshotCompactor);
            if (captureHook is not null) builder.AddSingleton<IFlatPersistenceCaptureHook>(captureHook);
        });
        _snapshotRepository = _tier.Repository;
        _persistenceManager = (PersistenceManager)_tier.Resolve<IPersistenceManager>();
        return _persistenceManager;
    }

    // The byte budget is the one persist that fires with finality stalled and the depth far below the backstop.
    [Test]
    public void DetermineSnapshotAction_OverByteBudget_WhileTheCaptureHookHoldsTheFlatPersist_PersistsNothing()
    {
        RecordingCaptureHook hook = new();
        using PersistenceManager pm = CreateByteBudgetManager(byteBudget: 1, enableLongFinality: true, maxInMemoryBaseSnapshotCount: 1, hook);

        StateId tierTip = CreateStateId(16);
        using Snapshot expected = CreateSnapshot(Block0, tierTip, compacted: false);
        _finalizedStateProvider.SetFinalizedBlockNumber(5);
        hook.Hold();

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, _) = pm.DetermineSnapshotAction(CreateStateId(100));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null, "a byte-budget persist would move the state the pivot image reads");
        }

        toPersist?.Dispose();
    }

    [TestCase(0, true, TestName = "DetermineSnapshotAction_FinalityStalled_OverByteBudget_AboveInMemoryFloor_PrefersConversion")]
    [TestCase(1, false, TestName = "DetermineSnapshotAction_FinalityStalled_OverByteBudget_AtInMemoryFloor_KeepsWindowAndPersists")]
    public void DetermineSnapshotAction_FinalityStalled_OverByteBudget_ConversionRespectsInMemoryFloor(int maxInMemoryBaseSnapshotCount, bool expectConversion)
    {
        using PersistenceManager pm = CreateByteBudgetManager(byteBudget: 1, enableLongFinality: true, maxInMemoryBaseSnapshotCount);

        StateId tierTip = CreateStateId(16);
        using Snapshot expected = CreateSnapshot(Block0, tierTip, compacted: false);
        _finalizedStateProvider.SetFinalizedBlockNumber(5);

        (_, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = pm.DetermineSnapshotAction(CreateStateId(100));

        Assert.That(toConvert is not null, Is.EqualTo(expectConversion));
        AssertPersistKeepsMinReorgDepth(toPersist, 100, !expectConversion);
        toConvert?.Compacted?.Dispose();
        toConvert?.Base?.Dispose();
    }

    [TestCase(5UL, 80, false, true, TestName = "DetermineSnapshotAction_OverSnapshotCount_FinalityStalled_Converts")]
    [TestCase(16UL, 80, false, false, TestName = "DetermineSnapshotAction_OverSnapshotCount_BoundaryFinalizedBelowDepthGate_WaitsForPersist")]
    [TestCase(16UL, 32, false, true, TestName = "DetermineSnapshotAction_OverSnapshotCount_DepthExceedsCountLimit_Converts")]
    [TestCase(16UL, 80, true, true, TestName = "DetermineSnapshotAction_OverSnapshotCount_HeldPersist_Converts")]
    public void DetermineSnapshotAction_OverSnapshotCount_ConversionRespectsFinalizedPersist(
        ulong finalizedBlock, int maxInMemoryBaseSnapshotCount, bool held, bool expectConversion)
    {
        RecordingCaptureHook hook = new();
        using PersistenceManager pm = CreateByteBudgetManager(byteBudget: 0, enableLongFinality: true, maxInMemoryBaseSnapshotCount, hook);

        using Snapshot expected = CreateSnapshot(Block0, CreateStateId(16), compacted: false);
        for (ulong block = 17; block <= 96; block++)
        {
            using Snapshot backlog = CreateSnapshot(CreateStateId(block - 1), CreateStateId(block));
        }
        _snapshotRepository.SetLastCommittedStateId(CreateStateId(96));
        _finalizedStateProvider.SetFinalizedBlockNumber(finalizedBlock);
        if (held) hook.Hold();

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) =
            pm.DetermineSnapshotAction(CreateStateId(16 + ByteBudgetMinReorgDepth - 1));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_snapshotRepository.SnapshotCount, Is.GreaterThan(maxInMemoryBaseSnapshotCount));
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null);
            Assert.That(toConvert is not null, Is.EqualTo(expectConversion));
        }
        toConvert?.Compacted?.Dispose();
        toConvert?.Base?.Dispose();
    }

    [TestCase(null, true, TestName = "DetermineSnapshotAction_OverSnapshotCount_SameHeightSiblings_WithoutCommittedHead_Converts")]
    [TestCase(79UL, true, TestName = "DetermineSnapshotAction_OverSnapshotCount_SameHeightSiblings_BelowDepthGate_Converts")]
    [TestCase(80UL, false, TestName = "DetermineSnapshotAction_OverSnapshotCount_SameHeightSiblings_AtDepthGate_WaitsForPersist")]
    [TestCase(81UL, false, TestName = "DetermineSnapshotAction_OverSnapshotCount_SameHeightSiblings_AboveDepthGate_WaitsForPersist")]
    public void DetermineSnapshotAction_OverSnapshotCount_SameHeightSiblings_RequiresCommittedDepthGate(ulong? committedBlock, bool expectConversion)
    {
        using PersistenceManager pm = CreateByteBudgetManager(byteBudget: 0, enableLongFinality: true, maxInMemoryBaseSnapshotCount: 80);

        StateId previous = Block0;
        for (ulong block = 1; block <= 79; block++)
        {
            StateId next = CreateStateId(block);
            using Snapshot canonical = CreateSnapshot(previous, next);
            previous = next;
        }
        using Snapshot sibling1 = CreateSnapshot(CreateStateId(78), CreateStateId(79, rootByte: 1));
        using Snapshot sibling2 = CreateSnapshot(CreateStateId(78), CreateStateId(79, rootByte: 2));

        if (committedBlock is 79)
        {
            _snapshotRepository.SetLastCommittedStateId(CreateStateId(79));
        }
        else if (committedBlock is 80 or 81)
        {
            StateId committed = CreateStateId(80);
            using Snapshot toCommitted = CreateSnapshot(CreateStateId(79), committed);
            if (committedBlock is 81)
            {
                committed = CreateStateId(81);
                using Snapshot pastCommitted = CreateSnapshot(CreateStateId(80), committed);
            }
            _snapshotRepository.SetLastCommittedStateId(committed);
        }
        _finalizedStateProvider.SetFinalizedBlockNumber(16);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) =
            pm.DetermineSnapshotAction(CreateStateId(79));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_snapshotRepository.SnapshotCount, Is.GreaterThan(80));
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null);
            Assert.That(toConvert is not null, Is.EqualTo(expectConversion));
        }
        toConvert?.Compacted?.Dispose();
        toConvert?.Base?.Dispose();
    }

    [TestCase(0UL, 100UL, false, TestName = "DetermineSnapshotAction_FinalityStalled_NoByteBudget_ReturnsNull")]
    [TestCase(1UL, 100UL, true, TestName = "DetermineSnapshotAction_FinalityStalled_OverByteBudget_ForcesPersistAboveFloor")]
    [TestCase(1UL, 50UL, false, TestName = "DetermineSnapshotAction_FinalityStalled_OverByteBudget_FloorHoldsBelowMinReorgDepth")]
    [TestCase(1UL, 65UL, false, TestName = "DetermineSnapshotAction_FinalityStalled_OverByteBudget_FloorHoldsAfterFold")]
    [TestCase(1UL, 79UL, false, TestName = "DetermineSnapshotAction_FinalityStalled_OverByteBudget_FloorHoldsOneBelowBoundary")]
    [TestCase(1UL, 80UL, true, TestName = "DetermineSnapshotAction_FinalityStalled_OverByteBudget_PersistsAtBoundary")]
    [TestCase(1UL, 80UL, false, 79UL, TestName = "DetermineSnapshotAction_OverByteBudget_QueuedHeightAboveCommittedHead_KeepsFloor")]
    [TestCase(1UL, 81UL, true, 80UL, TestName = "DetermineSnapshotAction_OverByteBudget_QueuedHeightAboveCommittedHead_PersistsAtFloor")]
    public void DetermineSnapshotAction_ByteBudget_ForcesBackstopWhenFinalityStalled(ulong byteBudget, ulong latestBlock, bool expectPersist, ulong? committedBlock = null)
    {
        using PersistenceManager pm = CreateByteBudgetManager(byteBudget, enableLongFinality: false);

        StateId tierTip = CreateStateId(16);
        using Snapshot expected = CreateSnapshot(Block0, tierTip, compacted: false);
        _finalizedStateProvider.SetFinalizedBlockNumber(5);
        if (committedBlock is { } headBlock)
        {
            StateId head = CreateStateId(headBlock);
            CreateSnapshot(tierTip, head);
            _snapshotRepository.SetLastCommittedStateId(head);
        }
        string leasesBefore = expected.ToString();

        (_, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = pm.DetermineSnapshotAction(CreateStateId(latestBlock));

        Assert.That(toConvert, Is.Null);
        AssertPersistKeepsMinReorgDepth(toPersist, committedBlock ?? latestBlock, expectPersist);
        Assert.That(expected.ToString(), Is.EqualTo(leasesBefore), "a rejected or returned candidate must not keep a lease");
    }

    [Test]
    public void DetermineSnapshotAction_FinalityStalled_OverByteBudget_NeverPersistsPersistedTierCandidate()
    {
        using PersistenceManager pm = CreateByteBudgetManager(byteBudget: 1, enableLongFinality: true);

        StateId persistedTierTip = CreateStateId(16);
        PersistBase(Block0, persistedTierTip);
        using Snapshot inMemory = CreateSnapshot(persistedTierTip, CreateStateId(32), compacted: false);
        _finalizedStateProvider.SetFinalizedBlockNumber(5);
        Assert.That(_snapshotRepository.TryLeaseBasePersistedSnapshot(persistedTierTip, out PersistedSnapshot? persistedTierSnapshot), Is.True);
        string leasesBefore = persistedTierSnapshot!.ToString();

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = pm.DetermineSnapshotAction(CreateStateId(100));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null);
            Assert.That(toConvert, Is.Null);
            Assert.That(persistedTierSnapshot.ToString(), Is.EqualTo(leasesBefore), "the rejected persisted-tier candidate must be released");
        }

        persistedToPersist?.Dispose();
        toPersist?.Dispose();
        persistedTierSnapshot.Dispose();
    }

    [Test]
    public void SnapshotRepository_InMemoryBytes_ReturnsToZeroAfterRemove([Values] bool compacted)
    {
        Assert.That(_snapshotRepository.InMemoryBytes, Is.EqualTo(0));

        Snapshot snapshot = CreateSnapshot(Block0, CreateStateId(1), compacted);
        Assert.That(_snapshotRepository.InMemoryBytes, Is.GreaterThan(0));

        _snapshotRepository.RemoveAndReleaseInMemoryKnownState(snapshot.To, compacted ? SnapshotTier.InMemoryCompacted : SnapshotTier.InMemoryBase);
        Assert.That(_snapshotRepository.InMemoryBytes, Is.EqualTo(0));
    }

    [Test]
    public void DetermineSnapshotAction_FinalizedGatePassesButSeedMissing_BackstopStillForcesPersist()
    {
        // Regression: with MinReorgDepth == the configured backstop (both 90000), the finalized
        // trigger's depth gate (depth + CompactSize > MinReorgDepth) is satisfied across the whole
        // operating range above the backstop. When the finalized branch is entered but yields no seed
        // (its synthetic boundary root resolves to null here), the backstop must STILL fire — it is an
        // independent fallback, not an `else if` shadowed by the always-satisfied finalized depth gate.
        // Before the fix this returned no persist candidate, so deep state never persisted.
        FlatDbConfig config = new()
        {
            CompactSize = 16,
            MinReorgDepth = 90000,
            MaxReorgDepth = 90000,
            LongFinalityMaxReorgDepth = 90000,
            EnableLongFinality = true,
            MaxInMemoryBaseSnapshotCount = 160,
        };
        using PersistenceManager pm = new(
            config,
            ScheduleHelper.CreateWithOffset(config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());

        // Finalized at/above the next boundary so the finalized branch IS entered, but leave
        // GetFinalizedHeader(16) unset so its seed resolves to null. Depth (90033) exceeds the effective
        // backstop (MinReorgDepth + CompactSize = 90016) plus the long-finality CompactSize, so the backstop must persist.
        StateId tierTip = CreateStateId(config.CompactSize);
        using Snapshot expected = CreateSnapshot(Block0, tierTip, compacted: false);
        _finalizedStateProvider.SetFinalizedBlockNumber(90000);

        (_, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = pm.DetermineSnapshotAction(CreateStateId(90033));

        Assert.That(toPersist, Is.Not.Null, "Backstop must force a persist even when the finalized branch ran but found no seed");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toPersist!.From, Is.EqualTo(Block0));
            Assert.That(toPersist.To, Is.EqualTo(tierTip));
            Assert.That(toConvert, Is.Null);
        }
        toPersist.Dispose();
    }

    [Test]
    public void DetermineSnapshotAction_FinalizedBeyondHead_SeedsAtBoundary()
    {
        // Catch-up sync: CL reports a finalized block far beyond the local chain head.
        // GetFinalizedHeader(finalizedBlockNumber) would return null, but the boundary
        // block (persisted + CompactSize) IS locally synced, so the canonical-root lookup
        // resolves there. Phase 1 must seed at the boundary and persist the boundary snapshot.
        StateId persisted = Block0;
        StateId latest = CreateStateId(200);
        StateId boundary = CreateStateId(_config.CompactSize);

        _finalizedStateProvider.SetFinalizedBlockNumber(25_128_361);
        // Deliberately leave GetFinalizedHeader(25_128_361) unset → returns null;
        // only the boundary block has a known canonical state root.
        _finalizedStateProvider.SetFinalizedStateRootAt(_config.CompactSize, new Hash256(boundary.StateRoot.Bytes));

        using Snapshot expected = CreateSnapshot(persisted, boundary, compacted: false);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(toConvert, Is.Null);
            Assert.That(toPersist, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toPersist!.From, Is.EqualTo(persisted));
            Assert.That(toPersist.To, Is.EqualTo(boundary));
        }

        toPersist.Dispose();
    }

    [Test]
    public void TryFindSnapshotToConvert_PrefersBoundaryCompactedOverBase()
    {
        // Phase 2 must globally prefer a CompactSize-wide compacted (→ large repo via Branch A)
        // over any in-memory base (→ small repo via Branch B), regardless of block-number
        // ordering. Seed an in-memory base at state(1) and a CompactSize-wide (16-wide) compacted
        // at state(16) — both have From == Block0 on disk — and assert the compacted is picked.
        StateId persisted = Block0;
        StateId baseTo = CreateStateId(1);
        StateId compactedTo = CreateStateId(16);

        // Base at state(1) — sub-CompactSize; Branch B candidate.
        using Snapshot baseSnap = CreateSnapshot(persisted, baseTo, compacted: false);
        // 16-wide compacted from Block0 — boundary, should win under the two-pass form.
        using Snapshot compactedSnap = CreateSnapshot(persisted, compactedTo, compacted: true);

        PersistenceManager.ConversionCandidate? result = InvokeTryFindSnapshotToConvert(persisted);

        Assert.That(result, Is.Not.Null);
#pragma warning disable NUnit2045 // The nullable value must be checked before accessing its contents.
        Assert.That(result!.Compacted, Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(result.Compacted!.From, Is.EqualTo(persisted));
        Assert.That(result.Compacted.To, Is.EqualTo(compactedTo));
        Assert.That(result.Base, Is.Null);

        result.Compacted.Dispose();
    }

    [Test]
    public void ConvertCompactedRange_BoundaryCompacted_RemovesOnlyConvertedStates_PreservingOutsider()
    {
        // Branch A converts the in-memory bases spanning the boundary compacted's range, then must
        // remove ONLY those gathered states from the in-memory tier. A state outside the gathered
        // range (here one below `start`, standing in for a snapshot added concurrently mid-convert)
        // must survive — the old bulk RemoveStatesUntil(end) would have wrongly swept it.
        StateId compactedFrom = CreateStateId(2);
        StateId compactedTo = CreateStateId(2 + _config.CompactSize); // span == CompactSize → Branch A
        StateId baseA = CreateStateId(5);
        StateId baseB = CreateStateId(10);
        StateId outsider = CreateStateId(1); // below start (= compactedFrom.BlockNumber + 1)

        // ConvertCompactedRange persists the gathered snapshot into the real persisted tier.
        // The converted/boundary snapshots are disposed by it (via RemoveAndRelease + the
        // pre-leased candidate), so they are NOT wrapped in `using`. Only the survivor is.
        PersistBase(Block0, compactedFrom);
        CreateSnapshot(compactedFrom, compactedTo, compacted: true);
        CreateSnapshot(compactedFrom, baseA, compacted: false);
        CreateSnapshot(baseA, baseB, compacted: false);
        CreateSnapshot(baseB, compactedTo, compacted: false);
        using Snapshot outsiderSnap = CreateSnapshot(Block0, outsider, compacted: false);

        Assert.That(_snapshotRepository.HasState(outsider), Is.True);

        _snapshotRepository.TryLeaseInMemoryState(compactedTo, SnapshotTier.InMemoryCompacted, out Snapshot? compactedForConvert);
        InvokeConvertCompactedRange(compactedForConvert!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_snapshotRepository.HasState(outsider), Is.True, "state below `start` must survive");
            // Gathered states are converted into the persisted tier (so HasState still sees them) but
            // must be dropped from the in-memory tier — check in-memory presence via TryLeaseInMemoryState.
            Assert.That(_snapshotRepository.TryLeaseInMemoryState(baseA, SnapshotTier.InMemoryBase, out _), Is.False, "baseA removed from the in-memory tier");
            Assert.That(_snapshotRepository.TryLeaseInMemoryState(baseB, SnapshotTier.InMemoryBase, out _), Is.False, "baseB removed from the in-memory tier");
            Assert.That(_snapshotRepository.TryLeaseInMemoryState(compactedTo, SnapshotTier.InMemoryCompacted, out _), Is.False, "boundary compacted removed");
        }
    }

    [Test]
    public void ConvertCompactedRange_ForkWithInMemoryParent_StaysAssemblable()
    {
        // The fork's parent sits below the range and is still in memory, so converting the fork would put
        // a persisted snapshot on top of an in-memory one, which no assembly walk can follow back to disk.
        StateId forkPoint = CreateStateId(15);
        StateId compactedFrom = CreateStateId(16);
        StateId compactedTo = CreateStateId(16 + _config.CompactSize);
        StateId forkParent = CreateStateId(16, rootByte: 1);
        StateId forkTip = CreateStateId(17, rootByte: 1);

        PersistBase(Block0, forkPoint);
        PersistBase(forkPoint, compactedFrom);
        CreateSnapshot(compactedFrom, compactedTo, compacted: true);
        CreateSnapshot(compactedFrom, CreateStateId(17));
        CreateSnapshot(forkPoint, forkParent);
        CreateSnapshot(forkParent, forkTip);

        _snapshotRepository.TryLeaseInMemoryState(compactedTo, SnapshotTier.InMemoryCompacted, out Snapshot? compactedForConvert);
        InvokeConvertCompactedRange(compactedForConvert!);

        using AssembledSnapshotResult assembled = _snapshotRepository.AssembleSnapshots(forkTip, Block0, estimatedSize: 4);
        Assert.That(assembled.SnapshotCount, Is.GreaterThan(0), "the fork tip must still assemble down to the persisted state");
    }

    [TestCase(1)]
    [TestCase(8)]
    public async Task AddToPersistence_RepeatedForks_ReleasesConvertedCompactedSnapshots(int forkCount)
    {
        // Keep the conversion threshold reached while each fork stays below a full compaction boundary.
        for (int i = 0; i < _config.MaxInMemoryBaseSnapshotCount; i++)
            CreateSnapshot(Block0, CreateStateId(3, (byte)i));

        ISnapshotCompactor compactor = _tier.Resolve<ISnapshotCompactor>();
        List<Snapshot> convertedCompacts = [];
        List<int> compactedCountsAtHandoff = [];
        StateId latest = Block0;
        _persistedSnapshotCompactor
            .EnqueueAsync(Arg.Any<ArrayPoolList<StateId>>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                using ArrayPoolList<StateId> batch = call.Arg<ArrayPoolList<StateId>>();
                if (batch[0] == latest)
                    compactedCountsAtHandoff.Add(_snapshotRepository.CompactedSnapshotCount);
                return ValueTask.CompletedTask;
            });

        for (int i = 1; i <= forkCount; i++)
        {
            StateId setup = CreateStateId(1, (byte)i);
            latest = CreateStateId(2, (byte)i);
            Account setupAccount = new(1, (UInt256)i);
            CreateSnapshot(Block0, setup, populate: snapshot => snapshot.Content.Accounts[TestItem.AddressB] = setupAccount);
            CreateSnapshot(setup, latest);

#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
            Assert.That(compactor.DoCompactSnapshot(latest), Is.True);
#pragma warning restore NUnit2045
            Assert.That(_snapshotRepository.TryLeaseInMemoryState(latest, SnapshotTier.InMemoryCompacted, out Snapshot? compacted), Is.True);
            using (compacted)
            {
                convertedCompacts.Add(compacted!);
                await _persistenceManager.AddToPersistence(latest);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(compacted!.TryGetAccount(TestItem.AddressB, out Account? account), Is.True);
                    Assert.That(account, Is.EqualTo(setupAccount), "an active reader must survive conversion");
                }
            }
        }

        using AssembledSnapshotResult assembled = _snapshotRepository.AssembleSnapshots(latest, Block0, 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_snapshotRepository.SnapshotCount, Is.EqualTo(_config.MaxInMemoryBaseSnapshotCount));
            Assert.That(_snapshotRepository.CompactedSnapshotCount, Is.Zero, "converted forks must not retain compacted snapshots");
            Assert.That(compactedCountsAtHandoff, Has.Count.EqualTo(forkCount));
            Assert.That(compactedCountsAtHandoff, Is.All.Zero, "compacted snapshots must be released before the potentially blocking handoff");
            Assert.That(assembled.InMemory.Count, Is.Zero);
            Assert.That(assembled.Persisted.Count, Is.EqualTo(2), "the persisted bases must still cover the fork");
            foreach (Snapshot compacted in convertedCompacts)
            {
                bool retained = compacted.TryAcquire();
                if (retained) compacted.Dispose();
                Assert.That(retained, Is.False, "compacted data must be released after the last reader exits");
            }
        }
    }

    [Test]
    public async Task AddToPersistence_InMemoryPersist_PrunesPersistedTier()
    {
        // Persisting an in-memory snapshot must trigger RemoveStatesUntil on both tier repos so
        // superseded tier entries get cleared — the toPersist branch must prune, not only the
        // persistedToPersist branch.
        StateId from = Block0;
        StateId to = CreateStateId(16);
        StateId latest = CreateStateId(100);

        // AddToPersistence persists then prunes this in-memory snapshot, so the repo owns its disposal.
        _ = CreateSnapshot(from, to, compacted: true);

        // A persisted entry below the new persisted block must be pruned by the persist.
        StateId stale = CreateStateId(8);
        PersistBase(Block0, stale);
        Assert.That(_snapshotRepository.HasBasePersistedSnapshot(stale), Is.True);

        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(to.StateRoot.Bytes));

        IPersistence.IWriteBatch writeBatch = Substitute.For<IPersistence.IWriteBatch>();
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(writeBatch);

        await _persistenceManager.AddToPersistence(latest);

        // Persisting the in-memory snapshot at `to` must prune the persisted tier below `to`.
        Assert.That(_snapshotRepository.HasBasePersistedSnapshot(stale), Is.False);
    }

    [Test]
    public async Task AddToPersistence_TierSourcePersist_PrunesPersistedTier()
    {
        // Sibling of AddToPersistence_InMemoryPersist_PrunesPersistedTier for the persistedToPersist
        // branch. Tier-source persists must also drive RemoveStatesUntil so superseded entries are cleared.
        StateId target = CreateStateId(16);
        StateId latest = CreateStateId(100);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(target.StateRoot.Bytes));

        // No in-memory snapshot — DetermineSnapshotAction takes the tier-fallback path and persists
        // the base in the persisted tier whose From == the current persisted state (Block0).
        PersistBase(Block0, target);
        // A persisted entry below `target` must be pruned by the persist.
        StateId stale = CreateStateId(8);
        PersistBase(Block0, stale);

        FakeWriteBatch writeBatch = new();
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(writeBatch);

        await _persistenceManager.AddToPersistence(latest);

        Assert.That(_snapshotRepository.HasBasePersistedSnapshot(stale), Is.False);
    }

    [TestCase(0ul, 90ul, false, false)]
    [TestCase(0ul, 96ul, false, true)]
    [TestCase(4ul, 90ul, true, true)]
    [TestCase(4ul, 90ul, false, false)]
    [TestCase(4ul, 96ul, false, true)]
    public void DetermineSnapshotAction_PartialPersistedTierChunk_WaitsOneWindowForFullChunk(ulong baseBlock, ulong latestBlock, bool baseHasPersistedSnapshot, bool expectPersist)
    {
        StateId boundary = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(boundary.StateRoot.Bytes));
        StateId persistedBase = baseBlock == 0 ? Block0 : CreateStateId(baseBlock);
        if (baseBlock != 0)
        {
            _persistence.CreateReader().CurrentState.Returns(persistedBase);
            _persistenceManager.ResetPersistedStateId();
        }
        if (baseHasPersistedSnapshot && baseBlock != 0) PersistBase(Block0, persistedBase);
        StateId middle = CreateStateId(8);
        PersistBase(persistedBase, middle);
        PersistBase(middle, boundary);
        Assert.That(_snapshotRepository.TryLeaseBasePersistedSnapshot(middle, out PersistedSnapshot? candidate), Is.True);
        string? leasesBefore = candidate?.ToString();

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) =
            _persistenceManager.DetermineSnapshotAction(CreateStateId(latestBlock));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist?.To, expectPersist ? Is.EqualTo(middle) : Is.Null);
            Assert.That(toPersist, Is.Null);
            Assert.That(toConvert, Is.Null);
        }

        persistedToPersist?.Dispose();
        Assert.That(candidate?.ToString(), Is.EqualTo(leasesBefore), "a skipped or returned candidate must not keep a lease");
        candidate?.Dispose();
    }

    [Test]
    public void DetermineSnapshotAction_PartialPersistedTierChunk_KeepsConvertingWhileWaiting()
    {
        using PersistenceManager pm = CreateByteBudgetManager(byteBudget: 0, enableLongFinality: true, maxInMemoryBaseSnapshotCount: 0);
        StateId boundary = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(boundary.StateRoot.Bytes));
        StateId middle = CreateStateId(8);
        PersistBase(Block0, middle);
        PersistBase(middle, boundary);
        using Snapshot inMemory = CreateSnapshot(boundary, CreateStateId(17), compacted: false);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) =
            pm.DetermineSnapshotAction(CreateStateId(90));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null);
            Assert.That(toConvert?.Base?.From, Is.EqualTo(boundary));
            Assert.That(toConvert?.Base?.To, Is.EqualTo(CreateStateId(17)));
        }

        toConvert?.Base?.Dispose();
    }

    [Test]
    public void DetermineSnapshotAction_FreshDbPartialPersistedTierChunk_PersistsWithoutWaiting()
    {
        IPersistence.IPersistenceReader reader = Substitute.For<IPersistence.IPersistenceReader>();
        reader.CurrentState.Returns(StateId.PreGenesis);
        IPersistence persistence = Substitute.For<IPersistence>();
        persistence.CreateReader().Returns(reader);
        using PersistenceManager pm = new(
            _config,
            ScheduleHelper.CreateWithOffset(_config, 0),
            _finalizedStateProvider,
            persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());
        StateId boundary = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(boundary.StateRoot.Bytes));
        PersistBase(StateId.PreGenesis, Block0);
        PersistBase(Block0, boundary);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) =
            pm.DetermineSnapshotAction(CreateStateId(90));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist?.From, Is.EqualTo(StateId.PreGenesis));
            Assert.That(persistedToPersist?.To, Is.EqualTo(Block0));
            Assert.That(toPersist, Is.Null);
            Assert.That(toConvert, Is.Null);
        }

        persistedToPersist?.Dispose();
    }

    [Test]
    public void DetermineSnapshotAction_FullPersistedTierChunk_PersistsWithoutWaiting()
    {
        StateId boundary = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(boundary.StateRoot.Bytes));
        PersistBase(Block0, boundary);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) =
            _persistenceManager.DetermineSnapshotAction(CreateStateId(90));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist?.To, Is.EqualTo(boundary));
            Assert.That(toPersist, Is.Null);
            Assert.That(toConvert, Is.Null);
        }

        persistedToPersist?.Dispose();
    }

    [Test]
    public void DetermineSnapshotAction_UnfinalizedBelowBackstop_ReturnsNull()
    {
        // Unfinalized (finalized at 10, persisted at 0 — not in range for the CompactSize=16
        // gate) AND in-memory depth (300) below LongFinalityMaxReorgDepth (90000): no force-persist,
        // no Phase 1 candidate. Phase 2 entry guard (SnapshotCount > 160) also not satisfied with
        // a single created snapshot. Action: do nothing.
        StateId persisted = Block0;
        StateId latest = CreateStateId(300);
        StateId target = CreateStateId(1);

        _finalizedStateProvider.SetFinalizedBlockNumber(10);

        using Snapshot expectedSnapshot = CreateSnapshot(persisted, target, compacted: false);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null);
            Assert.That(toConvert, Is.Null);
        }
    }

    [Test]
    public void DetermineSnapshotAction_UnfinalizedForkAtBoundary_PersistsHeadReachableFork()
    {
        // Two unfinalized forks at the boundary block 16, both starting from Block0. The committed head's
        // chain runs through target2, not the arbitrary target1. The backstop force-persist must follow the
        // committed head's chain (target2) — persisting target1 would orphan the head.
        StateId persisted = Block0;
        StateId target1 = CreateStateId(16, rootByte: 1); // off-chain fork
        StateId target2 = CreateStateId(16, rootByte: 2); // on the committed head's chain
        StateId head = CreateStateId(95000); // depth > LongFinalityMaxReorgDepth (90000) → backstop fires

        _finalizedStateProvider.SetFinalizedBlockNumber(10); // unfinalized at the boundary

        using Snapshot fork1 = CreateSnapshot(persisted, target1, compacted: true);
        using Snapshot fork2 = CreateSnapshot(persisted, target2, compacted: true);
        using Snapshot toHead = CreateSnapshot(target2, head, compacted: true); // head reachable only via target2
        _snapshotRepository.SetLastCommittedStateId(head);

        (_, Snapshot? toPersist, _) = _persistenceManager.DetermineSnapshotAction(head);

        Assert.That(toPersist, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toPersist!.From, Is.EqualTo(persisted));
            Assert.That(toPersist.To, Is.EqualTo(target2));
        }

        toPersist.Dispose();
    }

    [Test]
    public void DetermineSnapshotAction_LongerNonCanonicalFork_PersistsCommittedHeadChain()
    {
        // The longest in-memory chain runs through target1 (longHead is the max, so GetLastSnapshotId would
        // pick it), but the committed head is the shorter chain through target2. The backstop must follow the
        // committed head (target2), not the longer fork (target1) that the GetLastSnapshotId fallback would pick.
        StateId persisted = Block0;
        StateId target1 = CreateStateId(16, rootByte: 1); // boundary state on the longer, non-canonical fork
        StateId target2 = CreateStateId(16, rootByte: 2); // boundary state on the committed head's chain
        StateId longHead = CreateStateId(95001, rootByte: 1); // longest chain, but not committed
        StateId committedHead = CreateStateId(95000, rootByte: 2);

        _finalizedStateProvider.SetFinalizedBlockNumber(0); // unfinalized at the boundary

        // longHead (block 95001) is the max, so the GetLastSnapshotId fallback would pick the longer fork —
        // only honouring the committed head selects target2.
        using Snapshot fork2 = CreateSnapshot(persisted, target2, compacted: true);
        using Snapshot toCommittedHead = CreateSnapshot(target2, committedHead, compacted: true);
        using Snapshot fork1 = CreateSnapshot(persisted, target1, compacted: true);
        using Snapshot toLongHead = CreateSnapshot(target1, longHead, compacted: true);
        _snapshotRepository.SetLastCommittedStateId(committedHead);

        // latestSnapshot at the longest chain makes the in-memory depth exceed LongFinalityMaxReorgDepth, triggering the
        // force-persist (backstop) branch.
        (_, Snapshot? toPersist, _) = _persistenceManager.DetermineSnapshotAction(longHead);

        Assert.That(toPersist, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toPersist!.From, Is.EqualTo(persisted));
            Assert.That(toPersist.To, Is.EqualTo(target2));
        }

        toPersist.Dispose();
    }

    [Test]
    public void DetermineSnapshotAction_NoSnapshotAvailable_ReturnsNull()
    {
        StateId persisted = Block0;
        StateId latest = CreateStateId(100);
        _finalizedStateProvider.SetFinalizedBlockNumber(100);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(CreateStateId(16).StateRoot.Bytes));

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, _) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null);
        }
    }

    [Test]
    public void DetermineSnapshotAction_FinalizedNoInMemory_FallsBackToPersistedSnapshot()
    {
        // Setup: persisted at Block0, latest at 100, finalized at 16 — the BFS seeds with the
        // finalized state, which corresponds exactly to the persisted snapshot we mock below.
        StateId latest = CreateStateId(100);
        StateId target = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(target.StateRoot.Bytes));

        // Don't create any in-memory snapshots — persist a base into the tier so the fallback finds it.
        PersistBase(Block0, target);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, PersistenceManager.ConversionCandidate? toConvert) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Not.Null);
            Assert.That(toPersist, Is.Null);
            Assert.That(toConvert, Is.Null);
        }

        persistedToPersist!.Dispose();
    }

    [Test]
    public void DetermineSnapshotAction_SnapshotWithWrongFromState_ReturnsNull()
    {
        // Setup: snapshot exists but doesn't start from current persisted state
        StateId persisted = Block0;
        StateId latest = CreateStateId(100);
        StateId wrongFrom = CreateStateId(5);
        StateId target = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(100);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(target.StateRoot.Bytes));

        using Snapshot wrongSnapshot = CreateSnapshot(wrongFrom, target, compacted: true);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, _) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null);
        }
    }

    [Test]
    public void DetermineSnapshotAction_MultipleStatesAtBlock_SelectsCorrectOne()
    {
        // Setup: multiple state roots at same block number (reorg scenario). Set finalized at the
        // candidate block so the single-seed BFS lands directly on the finalized state root.
        StateId persisted = Block0;
        StateId latest = CreateStateId(100);
        StateId target1 = CreateStateId(16, rootByte: 1);
        StateId target2 = CreateStateId(16, rootByte: 2);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(target2.StateRoot.Bytes));

        using Snapshot snapshot1 = CreateSnapshot(persisted, target1, compacted: true);
        using Snapshot snapshot2 = CreateSnapshot(persisted, target2, compacted: true);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, _) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Not.Null);
        }
        Assert.That(toPersist!.To.StateRoot.Bytes, Is.SequenceEqualTo(target2.StateRoot.Bytes));

        toPersist.Dispose();
    }

    public void DetermineSnapshotAction_LatestSnapshotBelowPersistedBlock_ReturnsNullWithoutUnderflow()
    {
        // A deep reorg below a force-persisted unfinalized block can leave the latest snapshot behind the
        // last persisted block. The in-memory depth must saturate to 0 (not underflow to ~2^64) so the
        // backstop does not fire and force-persist a stale head ancestor.
        StateId persisted = CreateStateId(100);

        IPersistence.IPersistenceReader reader = Substitute.For<IPersistence.IPersistenceReader>();
        reader.CurrentState.Returns(persisted);

        IPersistence persistence = Substitute.For<IPersistence>();
        persistence.CreateReader().Returns(reader);

        using PersistenceManager pm = new(
            _config,
            ScheduleHelper.CreateWithOffset(_config, 0),
            _finalizedStateProvider,
            persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());

        // Latest snapshot (50) is below the persisted block (100); finalized far behind so the buggy
        // underflow path would take the backstop branch. Stage a head-ancestor snapshot it would return.
        StateId latest = CreateStateId(50);
        StateId headAncestor = CreateStateId(101);
        _finalizedStateProvider.SetFinalizedBlockNumber(10);

        using Snapshot staged = CreateSnapshot(persisted, headAncestor, compacted: false);
        _snapshotRepository.SetLastCommittedStateId(headAncestor);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, _) = pm.DetermineSnapshotAction(latest);
        using Snapshot? toDispose = toPersist; // dispose if the buggy underflow path returned a snapshot

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null);
        }
    }

    [Test]
    public void DetermineSnapshotAction_ExactlyAtMinimumBoundary_ReturnsNull()
    {
        // One block short of the fold threshold (79-16=63 < MinReorgDepth). No seed at 16 and no
        // backstop (79 << LongFinalityMaxReorgDepth) either, so all three paths yield null.
        StateId persisted = Block0;
        StateId latest = CreateStateId(79);
        _finalizedStateProvider.SetFinalizedBlockNumber(100);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, _) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Null);
        }
    }

    [Test]
    public void DetermineSnapshotAction_OneAboveMinimumBoundary_ReturnsSnapshot()
    {
        // Setup: persisted at Block0, latest at 80, finalized at the candidate block (16) so the
        // single-seed BFS lands directly on it. Folding to 16 leaves 80-16=64 reachable, exactly
        // MinReorgDepth — the first head at which the normal-trigger gate opens.
        StateId persisted = Block0;
        StateId latest = CreateStateId(80);
        StateId target = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(target.StateRoot.Bytes));

        using Snapshot expectedSnapshot = CreateSnapshot(persisted, target, compacted: true);

        (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, _) = _persistenceManager.DetermineSnapshotAction(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedToPersist, Is.Null);
            Assert.That(toPersist, Is.Not.Null);
        }

        toPersist!.Dispose();
    }

    // Folding must leave MinReorgDepth reachable above the new base, so the gate opens only once the
    // head is that far past the fold target (block 16 here) — at head 80, not 79.
    [TestCase(79u, false, TestName = "DetermineSnapshotAction_FoldKeepsMinReorgDepth_BelowFloorHolds")]
    [TestCase(80u, true, TestName = "DetermineSnapshotAction_FoldKeepsMinReorgDepth_AtFloorFolds")]
    public void DetermineSnapshotAction_FoldNeverDropsBelowMinReorgDepth(ulong latestBlock, bool expectFold)
    {
        StateId target = CreateStateId(_config.CompactSize);
        _finalizedStateProvider.SetFinalizedBlockNumber(_config.CompactSize);
        _finalizedStateProvider.SetFinalizedStateRootAt(_config.CompactSize, new Hash256(target.StateRoot.Bytes));

        using Snapshot seed = CreateSnapshot(Block0, target, compacted: true);

        (_, Snapshot? toPersist, _) = _persistenceManager.DetermineSnapshotAction(CreateStateId(latestBlock));

        Assert.That(toPersist is not null, Is.EqualTo(expectFold));
        if (toPersist is not null)
        {
            Assert.That(latestBlock - toPersist.To.BlockNumber, Is.GreaterThanOrEqualTo(_config.MinReorgDepth),
                "folding left less than MinReorgDepth reachable above the new base");
            toPersist.Dispose();
        }
    }

    [Test]
    public void PersistSnapshot_WithAccountsStorageAndTrieNodes_WritesToBatch()
    {
        // Arrange
        StateId from = Block0;
        StateId to = CreateStateId(16);
        using INodeRecordBuffer buffer = FlatTestHelpers.NewTestBuffer();
        using Snapshot snapshot = _resourcePool.CreateSnapshot(from, to, ResourcePool.Usage.ReadOnlyProcessingEnv, buffer);

        // Add accounts
        snapshot.Content.Accounts[TestItem.AddressA] = new Account(1, 100);
        snapshot.Content.Accounts[TestItem.AddressB] = new Account(2, 200);

        // Add storage
        snapshot.Content.Storages[(TestItem.AddressA, (UInt256)1)] = BaseFlatPersistence.DecodeSlotValue([42]);
        snapshot.Content.Storages[(TestItem.AddressA, (UInt256)2)] = BaseFlatPersistence.DecodeSlotValue([99]);

        // Add trie nodes
        TreePath path = TreePath.Empty;
        snapshot.Content.SetStateNodeRlp(buffer, path, FlatTestHelpers.LeafRlpA);

        FakeWriteBatch writeBatch = new();
        _persistence.CreateWriteBatch(from, to).Returns(writeBatch);

        // Act
        _persistenceManager.PersistSnapshot(snapshot);

        // Assert
        Assert.That(writeBatch.SetAccountCalls, Has.Some.Matches<(Address Addr, Account? Account)>(c => c.Addr == TestItem.AddressA));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(writeBatch.SetAccountCalls, Has.Some.Matches<(Address Addr, Account? Account)>(c => c.Addr == TestItem.AddressB));
            Assert.That(writeBatch.SetStorageCalls, Has.Some.Matches<(Address Addr, UInt256 Slot, UInt256? Value)>(c => c.Addr == TestItem.AddressA && c.Slot == (UInt256)1));
            Assert.That(writeBatch.SetStorageCalls, Has.Some.Matches<(Address Addr, UInt256 Slot, UInt256? Value)>(c => c.Addr == TestItem.AddressA && c.Slot == (UInt256)2));
            Assert.That(writeBatch.SetStateTrieNodeCalls, Has.Some.Matches<(TreePath Path, byte[] Rlp)>(c => c.Path == path && c.Rlp.AsSpan().SequenceEqual(Bytes.FromHexString(FlatTestHelpers.LeafRlpA))));
            Assert.That(writeBatch.AbortCount, Is.Zero, "a persist that completes is committed");
        }
    }

    [Test]
    public void PersistPersistedSnapshot_WritesAccountsAndStorageNodes_ReadableFromPersistence()
    {
        RocksDbPersistence persistence = new(new SnapshotableMemColumnsDb<FlatDbColumns>(), LimboLogs.Instance, NullTrieNodeLog.Instance);
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.PreGenesis, Block0, WriteFlags.None))
            batch.SetAccount(TestItem.AddressC, new Account(3, 300));

        Account eoa = new(1, 100);
        Account contract = new(2, 200, TestItem.KeccakA, TestItem.KeccakB);
        Hash256 contractPath = Keccak.Compute(TestItem.AddressB.Bytes);
        using INodeRecordBuffer buffer = FlatTestHelpers.NewTestBuffer();
        using (Snapshot snapshot = _resourcePool.CreateSnapshot(Block0, CreateStateId(1), ResourcePool.Usage.MainBlockProcessing, buffer))
        {
            snapshot.Content.Accounts[TestItem.AddressA] = eoa;
            snapshot.Content.Accounts[TestItem.AddressB] = contract;
            snapshot.Content.Accounts[TestItem.AddressC] = null;
            snapshot.Content.SetStorageNodeRlp(buffer, contractPath, TreePath.Empty, FlatTestHelpers.LeafRlpA);

            using PersistedSnapshot persisted = _tier.ConvertToPersistedBase(snapshot);
            using PersistenceManager persistenceManager = CreatePersistenceManager(persistence);
            persistenceManager.PersistPersistedSnapshot(persisted);
        }

        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        byte[]? storageRootRlp = null;
        reader.TryLoadStorageRlp(contractPath, TreePath.Empty, ReadFlags.None, (rlp, _) => storageRootRlp = rlp.ToArray(), 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.GetAccount(TestItem.AddressA), Is.EqualTo(eoa));
            Assert.That(reader.GetAccount(TestItem.AddressB), Is.EqualTo(contract));
            Assert.That(reader.GetAccount(TestItem.AddressC), Is.Null);
            Assert.That(storageRootRlp, Is.EqualTo(Bytes.FromHexString(FlatTestHelpers.LeafRlpA)));
        }
    }

    [Test]
    public async Task Synchronous_lease_failure_preserves_the_write_result([Values] bool writeFails)
    {
        StateId from = CreateStateId(1);
        StateId to = CreateStateId(2);
        using Snapshot empty = CreateSnapshot(Block0, from);
        PersistedSnapshot released = _tier.ConvertToPersistedBase(empty);
        released.Dispose();
        _snapshotRepository.RemovePersistedStatesUntil(to.BlockNumber);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(released.BlobRange.IsEmpty, Is.True);
            Assert.That(released.TryAcquire(), Is.False);
        }

        using INodeRecordBuffer buffer = FlatTestHelpers.NewTestBuffer();
        using Snapshot snapshot = CreateSnapshotToPersist(buffer, from, to);
        using PersistedSnapshot persisted = _tier.ConvertToPersistedBase(snapshot);
        ISnapshotRepository repository = Substitute.For<ISnapshotRepository>();
        repository.LeaseBaseSnapshotsInRange(from, to).Returns(new PersistedSnapshotList(1) { released });
        using PersistenceManager manager = CreatePersistenceManager(_persistence, repository);
        InvalidOperationException failure = new("write failed");
        _persistence.CreateWriteBatch(from, to).Returns(_ => writeFails ? throw failure : new FakeWriteBatch());

        if (writeFails)
            Assert.That(await Assert.ThrowsAsync<InvalidOperationException>(() => manager.WriteWithBlobReadAhead(persisted, Task.CompletedTask)), Is.SameAs(failure));
        else
            await manager.WriteWithBlobReadAhead(persisted, Task.CompletedTask);
    }

    [Test]
    public async Task Blob_read_ahead_releases_the_base_leases_even_if_the_previous_drop_failed([Values] bool failed, [Values] bool writeFails)
    {
        StateId to = CreateStateId(1);
        using INodeRecordBuffer buffer = FlatTestHelpers.NewTestBuffer();
        using Snapshot snapshot = CreateSnapshotToPersist(buffer, Block0, to);
        PersistedSnapshot persisted = _tier.ConvertToPersistedBase(snapshot);
        using (persisted)
        {
            FakeWriteBatch batch = new();
            if (writeFails) batch.ThrowOn(nameof(IPersistence.IWriteBatch.SetStorage), new InvalidOperationException("write failed"));
            _persistence.CreateWriteBatch(Block0, to).Returns(batch);
            Task previous = failed ? Task.FromException(new InvalidOperationException("previous drop failed")) : Task.CompletedTask;
            if (writeFails)
                Assert.Throws<InvalidOperationException>(() => _persistenceManager.WriteWithBlobReadAhead(persisted, previous));
            else
                await _persistenceManager.WriteWithBlobReadAhead(persisted, previous);
        }

        _snapshotRepository.RemovePersistedStatesUntil(to.BlockNumber + 1);
        Assert.That(persisted.TryAcquire(), Is.False);
    }

    // The first write, a middle one and one in the last loop; both persist paths call all three.
    private static readonly string[] FailingWrites =
    [
        nameof(IPersistence.IWriteBatch.SelfDestruct),
        nameof(IPersistence.IWriteBatch.SetStorage),
        nameof(IPersistence.IWriteBatch.SetStorageTrieNode),
    ];

    [Test]
    public void Persist_WhenAWriteThrows_AbortsTheBatchBeforeDisposingIt([Values] bool persistedTier, [ValueSource(nameof(FailingWrites))] string failingWrite)
    {
        StateId to = CreateStateId(1);
        using INodeRecordBuffer buffer = FlatTestHelpers.NewTestBuffer();
        using Snapshot snapshot = CreateSnapshotToPersist(buffer, Block0, to);
        using PersistedSnapshot? persisted = persistedTier ? _tier.ConvertToPersistedBase(snapshot) : null;
        FakeWriteBatch batch = new();
        InvalidOperationException failure = new("write failed");
        batch.ThrowOn(failingWrite, failure);
        _persistence.CreateWriteBatch(Block0, to).Returns(batch);

        InvalidOperationException? thrown = Assert.Throws<InvalidOperationException>(() => Persist(_persistenceManager, snapshot, persisted));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(failingWrite switch
            {
                nameof(IPersistence.IWriteBatch.SelfDestruct) => batch.SelfDestructCalls.Count,
                nameof(IPersistence.IWriteBatch.SetStorage) => batch.SetStorageCalls.Count,
                _ => batch.SetStorageTrieNodeCalls.Count,
            }, Is.EqualTo(1), "the failing write was reached");
            Assert.That(batch.AbortedAtDispose, Is.True, "the batch is aborted before it is disposed");
            Assert.That(batch.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Persist_WhenAWriteThrows_LeavesTheStoreAtItsStateAndARetryPersists(
        [Values] bool persistedTier, [Values] bool trieNodeLog, [ValueSource(nameof(FailingWrites))] string failingWrite)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        await using TrieNodeLog? log = trieNodeLog
            ? new TrieNodeLog(directory.Path, new RealFileSystem(), db, new FlatDbConfig { TrieNodeLogEnabled = true, TrieNodeLogStateBytes = 8192, TrieNodeLogStorageBytes = 8192 }, LimboLogs.Instance)
            : null;
        RocksDbPersistence store = new(db, LimboLogs.Instance, (ITrieNodeLog?)log ?? NullTrieNodeLog.Instance);
        Account seeded = new(3, 300);
        using (IPersistence.IWriteBatch seed = store.CreateWriteBatch(StateId.PreGenesis, Block0, WriteFlags.None))
        {
            seed.SetAccount(TestItem.AddressA, seeded);
            seed.SetStateTrieNode(TreePath.Empty, Bytes.FromHexString(FlatTestHelpers.LeafRlpB));
        }

        StateId to = CreateStateId(1);
        using INodeRecordBuffer buffer = FlatTestHelpers.NewTestBuffer();
        using Snapshot snapshot = CreateSnapshotToPersist(buffer, Block0, to);
        using PersistedSnapshot? persisted = persistedTier ? _tier.ConvertToPersistedBase(snapshot) : null;
        InvalidOperationException failure = new("write failed");
        using PersistenceManager persistenceManager = CreatePersistenceManager(new FailingWritePersistence(store, failingWrite, failure));

        InvalidOperationException? thrown = Assert.Throws<InvalidOperationException>(() => Persist(persistenceManager, snapshot, persisted));

        using (IPersistence.IPersistenceReader reader = store.CreateReader())
        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(reader.CurrentState, Is.EqualTo(Block0), "the snapshot is not recorded as persisted");
            Assert.That(reader.GetAccount(TestItem.AddressA), Is.EqualTo(seeded));
            Assert.That(reader.GetAccount(TestItem.AddressB), Is.Null);
            Assert.That(ReadSlot(reader, TestItem.AddressB, 1), Is.Null);
            Assert.That(reader.LoadStateRlp(TreePath.Empty, ReadFlags.None), Is.EqualTo(Bytes.FromHexString(FlatTestHelpers.LeafRlpB)));
            Assert.That(reader.LoadStorageRlp(ContractPath, TreePath.Empty, ReadFlags.None), Is.Null);
        }

        Persist(persistenceManager, snapshot, persisted);

        using (IPersistence.IPersistenceReader reader = store.CreateReader())
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(to));
            Assert.That(reader.GetAccount(TestItem.AddressA), Is.EqualTo(PersistedEoa));
            Assert.That(reader.GetAccount(TestItem.AddressB), Is.EqualTo(PersistedContract));
            Assert.That(ReadSlot(reader, TestItem.AddressB, 1), Is.EqualTo(PersistedSlotValue));
            Assert.That(reader.LoadStateRlp(TreePath.Empty, ReadFlags.None), Is.EqualTo(Bytes.FromHexString(FlatTestHelpers.LeafRlpA)));
            Assert.That(reader.LoadStorageRlp(ContractPath, TreePath.Empty, ReadFlags.None), Is.EqualTo(Bytes.FromHexString(FlatTestHelpers.LeafRlpC)));
        }
    }

    private static readonly Account PersistedEoa = new(1, 100);
    private static readonly Account PersistedContract = new(2, 200, TestItem.KeccakA, TestItem.KeccakB);
    private static readonly UInt256 PersistedSlotValue = BaseFlatPersistence.DecodeSlotValue([42]);
    private static readonly Hash256 ContractPath = Keccak.Compute(TestItem.AddressB.Bytes);

    // The lowest address, so its self-destruct is the first write on the persisted tier too, which writes by address.
    private static readonly Address SelfDestructedAddress = new("0x0000000000000000000000000000000000000001");

    /// <summary>
    /// A snapshot with a self-destruct of an address that holds nothing, an account, a slot, a state node and a storage
    /// node, in the order the persist writes them.
    /// </summary>
    private Snapshot CreateSnapshotToPersist(INodeRecordBuffer buffer, StateId from, StateId to)
    {
        Snapshot snapshot = _resourcePool.CreateSnapshot(from, to, ResourcePool.Usage.MainBlockProcessing, buffer);
        snapshot.Content.SelfDestructedStorageAddresses[SelfDestructedAddress] = false; // false: the storage is to be deleted
        snapshot.Content.Accounts[TestItem.AddressA] = PersistedEoa;
        snapshot.Content.Accounts[TestItem.AddressB] = PersistedContract;
        snapshot.Content.Storages[(TestItem.AddressB, (UInt256)1)] = PersistedSlotValue;
        snapshot.Content.SetStateNodeRlp(buffer, TreePath.Empty, FlatTestHelpers.LeafRlpA);
        snapshot.Content.SetStorageNodeRlp(buffer, ContractPath, TreePath.Empty, FlatTestHelpers.LeafRlpC);
        return snapshot;
    }

    private static void Persist(PersistenceManager persistenceManager, Snapshot snapshot, PersistedSnapshot? persisted)
    {
        if (persisted is null) persistenceManager.PersistSnapshot(snapshot);
        else persistenceManager.PersistPersistedSnapshot(persisted);
    }

    private static UInt256? ReadSlot(IPersistence.IPersistenceReader reader, Address address, UInt256 slot)
    {
        UInt256 value = default;
        return reader.TryGetSlot(address, slot, ref value) ? value : null;
    }

    private PersistenceManager CreatePersistenceManager(IPersistence persistence, ISnapshotRepository? repository = null) => new(
        _config,
        _tier.Resolve<ICompactionSchedule>(),
        _finalizedStateProvider,
        persistence,
        repository ?? _snapshotRepository,
        NullStatePersistenceBarrier.Instance,
        LimboLogs.Instance,
        _persistedSnapshotCompactor,
        _tier.Loader,
        Substitute.For<IProcessExitSource>());

    [Test]
    public void Block_data_is_flushed_before_either_tier_is_persisted([Values] bool persistedTier)
    {
        IStatePersistenceBarrier barrier = Substitute.For<IStatePersistenceBarrier>();
        using Snapshot snapshot = _resourcePool.CreateSnapshot(Block0, CreateStateId(1), ResourcePool.Usage.MainBlockProcessing);
        using PersistedSnapshot persisted = _tier.ConvertToPersistedBase(snapshot);
        using PersistenceManager persistenceManager = new(
            _config,
            _tier.Resolve<ICompactionSchedule>(),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            barrier,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());

        if (persistedTier) persistenceManager.PersistPersistedSnapshot(persisted);
        else persistenceManager.PersistSnapshot(snapshot);

        Received.InOrder(() =>
        {
            barrier.FlushDeferred();
            _persistence.CreateWriteBatch(Block0, CreateStateId(1));
        });
    }

    [Test]
    public void PersistSnapshot_WithSelfDestructedAddresses_CallsSelfDestruct()
    {
        // Arrange
        StateId from = Block0;
        StateId to = CreateStateId(16);
        using Snapshot snapshot = CreateSnapshotWithSelfDestruct(from, to);

        IPersistence.IWriteBatch writeBatch = Substitute.For<IPersistence.IWriteBatch>();
        _persistence.CreateWriteBatch(from, to).Returns(writeBatch);

        // Act
        _persistenceManager.PersistSnapshot(snapshot);

        // Assert
        writeBatch.Received().SelfDestruct(TestItem.AddressA);
    }

    [Test]
    public void PersistSnapshot_EmptySnapshot_CreatesWriteBatch()
    {
        // Arrange
        StateId from = Block0;
        StateId to = CreateStateId(16);
        using Snapshot snapshot = _resourcePool.CreateSnapshot(from, to, ResourcePool.Usage.ReadOnlyProcessingEnv);

        IPersistence.IWriteBatch writeBatch = Substitute.For<IPersistence.IWriteBatch>();
        _persistence.CreateWriteBatch(from, to).Returns(writeBatch);

        // Act
        _persistenceManager.PersistSnapshot(snapshot);

        // Assert
        _persistence.Received(1).CreateWriteBatch(from, to);
    }

    [Test]
    public async Task AddToPersistence_WithAvailableSnapshot_PersistsAndUpdatesState()
    {
        // Finalized at the candidate block so the single-seed BFS lands directly on it.
        StateId from = Block0;
        StateId to = CreateStateId(16);
        StateId latest = CreateStateId(100);

        // AddToPersistence persists then prunes this in-memory snapshot, so the repo owns its disposal.
        _ = CreateSnapshot(from, to, compacted: true);

        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(to.StateRoot.Bytes));

        IPersistence.IWriteBatch writeBatch = Substitute.For<IPersistence.IWriteBatch>();
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(writeBatch);

        await _persistenceManager.AddToPersistence(latest);

        _persistence.Received().CreateWriteBatch(from, to);
        Assert.That(_persistenceManager.GetCurrentPersistedStateId(), Is.EqualTo(to));
    }

    [Test]
    public async Task AddToPersistence_WithCaptureHook_CapturesHistoryUpToPersistedBlock()
    {
        RecordingCaptureHook hook = new();
        using PersistenceManager manager = new(
            _config,
            ScheduleHelper.CreateWithOffset(_config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>(),
            hook);

        StateId from = Block0;
        StateId to = CreateStateId(16);
        StateId latest = CreateStateId(100);
        _ = CreateSnapshot(from, to, compacted: true);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(to.StateRoot.Bytes));
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(Substitute.For<IPersistence.IWriteBatch>());

        await manager.AddToPersistence(latest);

        Assert.That(hook.CapturedUpTo, Is.EqualTo(to));
    }

    [Test]
    public void FlushToPersistence_WhenEveryBlockHasABase_PersistsFullChunks()
    {
        StateId previous = Block0;
        for (ulong block = 1; block <= 32; block++)
        {
            StateId next = CreateStateId(block);
            CreateSnapshot(previous, next);
            previous = next;
        }
        CreateSnapshot(Block0, CreateStateId(16), compacted: true);
        CreateSnapshot(CreateStateId(16), CreateStateId(32), compacted: true);
        _snapshotRepository.SetLastCommittedStateId(CreateStateId(32));
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(Substitute.For<IPersistence.IWriteBatch>());

        StateId flushed = _persistenceManager.FlushToPersistence(CancellationToken.None);

        Assert.That(flushed, Is.EqualTo(CreateStateId(32)), "the connected chain must be drained");
        _persistence.Received(2).CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>());
    }

    // A single base wider than CompactSize — the state a bulk import commits in one step on top of the persisted
    // base — is the only edge out of it. It cannot be split, so it must be persistable; skipping it
    // wedges persistence for good while snapshots pile up behind it.
    [Test]
    public void FlushToPersistence_WhenTheOnlyEdgeFromThePersistedBaseIsAWideBase_PersistsIt()
    {
        StateId imported = CreateStateId(1000);
        CreateSnapshot(Block0, imported);
        StateId previous = imported;
        for (ulong block = 1001; block <= 1003; block++)
        {
            StateId next = CreateStateId(block);
            CreateSnapshot(previous, next);
            previous = next;
        }
        _snapshotRepository.SetLastCommittedStateId(previous);
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(Substitute.For<IPersistence.IWriteBatch>());

        StateId flushed = _persistenceManager.FlushToPersistence(CancellationToken.None);

        Assert.That(flushed, Is.EqualTo(previous), "the wide base and the chain after it must be drained");
        _persistence.Received().CreateWriteBatch(Block0, imported);
    }

    [Test]
    public void DetermineSnapshotAction_BackstopExceeded_PersistsAWideBaseFromThePersistedState()
    {
        // The backstop engages past LongFinalityMaxReorgDepth + CompactSize of depth; a single bulk-imported base can span it.
        StateId imported = CreateStateId(_config.LongFinalityMaxReorgDepth);
        using Snapshot wide = CreateSnapshot(Block0, imported);
        StateId previous = imported;
        for (ulong block = imported.BlockNumber + 1; block <= imported.BlockNumber + _config.CompactSize + 1; block++)
        {
            StateId next = CreateStateId(block);
            CreateSnapshot(previous, next).Dispose();
            previous = next;
        }

        (PersistedSnapshot? persisted, Snapshot? toPersist, _) = _persistenceManager.DetermineSnapshotAction(previous);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted, Is.Null);
            Assert.That(toPersist?.To, Is.EqualTo(imported), "a wide base is a persistable unit, not a skip pointer");
        }
        toPersist?.Dispose();
    }

    [Test]
    public void FlushToPersistence_WhenBacklogIsPersistedOnly_DrainsConvertedChunks()
    {
        PersistBase(Block0, CreateStateId(16));
        PersistBase(CreateStateId(16), CreateStateId(32));
        _snapshotRepository.SetLastCommittedStateId(CreateStateId(32));
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(new FakeWriteBatch());

        StateId flushed = _persistenceManager.FlushToPersistence(CancellationToken.None);

        Assert.That(flushed, Is.EqualTo(CreateStateId(32)), "persisted-only candidates must remain visible to the committed seed");
        _persistence.Received(2).CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>());
    }

    [Test]
    public void FlushToPersistence_WhenCommittedChunkConflictsWithFinality_PersistsOnlyCanonicalPrefix()
    {
        StateId narrow = CreateStateId(1);
        StateId head = CreateStateId(16);
        CreateSnapshot(Block0, narrow);
        CreateSnapshot(narrow, head);
        CreateSnapshot(Block0, head, compacted: true);
        _snapshotRepository.SetLastCommittedStateId(head);
        _finalizedStateProvider.SetFinalizedBlockNumber(32);
        _finalizedStateProvider.SetFinalizedStateRootAt(1, new Hash256(narrow.StateRoot.Bytes));
        _finalizedStateProvider.SetFinalizedStateRootAt(16, TestItem.KeccakA);
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(Substitute.For<IPersistence.IWriteBatch>());

        StateId flushed = _persistenceManager.FlushToPersistence(CancellationToken.None);

        Assert.That(flushed, Is.EqualTo(narrow), "a missing finalized-tip root must not permit a conflicting committed chunk");
        _persistence.Received(1).CreateWriteBatch(Block0, narrow);
        _persistence.Received(1).CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>());
    }

    [Test]
    public void FindSnapshotToPersist_WhenWideChunkIsNonCanonical_UsesNarrowChunkOnSameChain()
    {
        StateId narrow = CreateStateId(1);
        StateId head = CreateStateId(16);
        CreateSnapshot(Block0, narrow);
        CreateSnapshot(narrow, head);
        CreateSnapshot(Block0, head, compacted: true);
        _snapshotRepository.SetLastCommittedStateId(head);
        _finalizedStateProvider.SetFinalizedStateRootAt(1, new Hash256(narrow.StateRoot.Bytes));
        _finalizedStateProvider.SetFinalizedStateRootAt(16, TestItem.KeccakA);

        (PersistedSnapshot? persisted, Snapshot? inMemory) =
            _snapshotRepository.FindSnapshotToPersist(head, Block0, (ulong)_config.CompactSize);
        using (persisted)
        using (inMemory)
        {
            Assert.That(persisted?.To ?? inMemory?.To, Is.EqualTo(narrow), "rejecting a wide edge must not reject the entire connected seed");
        }
    }

    [Test]
    public void DetermineSnapshotAction_WhenBackstopHasNoCandidate_WarnsOnlyIfConversionAlsoFails([Values] bool enableConversion)
    {
        FlatDbConfig config = new()
        {
            CompactSize = 16,
            MinReorgDepth = 0,
            MaxReorgDepth = 32,
            LongFinalityMaxReorgDepth = 32,
            MaxInMemoryBaseSnapshotCount = 0,
            EnableLongFinality = enableConversion
        };
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        ILogger wrappedLogger = new(logger);
        ILogManager logManager = Substitute.For<ILogManager>();
        logManager.GetClassLogger<PersistenceManager>().Returns(wrappedLogger);
        using PersistenceManager manager = new(config, _tier.Resolve<ICompactionSchedule>(), _finalizedStateProvider,
            _persistence, _snapshotRepository, NullStatePersistenceBarrier.Instance, logManager,
            _persistedSnapshotCompactor, _tier.Loader, Substitute.For<IProcessExitSource>());
        StateId head = CreateStateId(64);
        CreateSnapshot(Block0, head);
        _snapshotRepository.SetLastCommittedStateId(head);
        // A head that finality contradicts: the backstop may not persist it, so it has no candidate.
        _finalizedStateProvider.SetFinalizedBlockNumber(head.BlockNumber);
        _finalizedStateProvider.SetFinalizedStateRootAt(head.BlockNumber, new Hash256(CreateStateId(head.BlockNumber, rootByte: 1).StateRoot));

        (PersistedSnapshot? persisted, Snapshot? inMemory, PersistenceManager.ConversionCandidate? conversion) =
            manager.DetermineSnapshotAction(head);
        using (persisted)
        using (inMemory)
        using (conversion?.Base)
        using (conversion?.Compacted)
        {
            Assert.That(conversion is not null, Is.EqualTo(enableConversion), "conversion must be considered before warning");
            logger.Received(enableConversion ? 0 : 1).Warn(Arg.Is<string>(message => message.Contains("neither persistence nor conversion")));
        }
        (PersistedSnapshot? repeatedPersisted, Snapshot? repeatedInMemory, PersistenceManager.ConversionCandidate? repeatedConversion) =
            manager.DetermineSnapshotAction(head);
        using (repeatedPersisted)
        using (repeatedInMemory)
        using (repeatedConversion?.Base)
        using (repeatedConversion?.Compacted)
            logger.Received(enableConversion ? 0 : 1).Warn(Arg.Is<string>(message => message.Contains("neither persistence nor conversion")));
    }

    // FlushToPersistence prunes both tiers as it drains, so a flush without capture would leave the flushed
    // range permanently absent from history on every shutdown.
    [Test]
    public void FlushToPersistence_WithCaptureHook_CapturesTheFlushedRange()
    {
        RecordingCaptureHook hook = new();
        using PersistenceManager manager = new(
            _config,
            ScheduleHelper.CreateWithOffset(_config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>(),
            hook);

        StateId to = CreateStateId(16);
        _ = CreateSnapshot(Block0, to, compacted: true);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(to.StateRoot.Bytes));
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(Substitute.For<IPersistence.IWriteBatch>());

        StateId flushed = manager.FlushToPersistence(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(flushed, Is.EqualTo(to));
            Assert.That(hook.CapturedUpTo, Is.EqualTo(to), "the flushed range must be captured before it is pruned");
        }
    }

    [Test]
    public async Task AddToPersistence_WhileTheCaptureHookHoldsTheFlatPersist_PersistsNothingUntilReleased()
    {
        RecordingCaptureHook hook = new();
        using ILifetimeScope scope = CreateManagerScope(hook);
        PersistenceManager manager = scope.Resolve<PersistenceManager>();

        StateId to = CreateStateId(16);
        StateId latest = CreateStateId(100);
        _ = CreateSnapshot(Block0, to, compacted: true);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(to.StateRoot.Bytes));
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(Substitute.For<IPersistence.IWriteBatch>());

        hook.Hold();
        await manager.AddToPersistence(latest);

        using (Assert.EnterMultipleScope())
        {
            _persistence.DidNotReceive().CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>());
            Assert.That(hook.CapturedUpTo, Is.Null);
        }

        hook.Release();
        await manager.AddToPersistence(latest);

        Assert.That(hook.CapturedUpTo, Is.EqualTo(to));
    }

    [Test]
    public async Task AddToPersistence_HeldPastTheBackstop_WaitsForTheReleaseInsteadOfForcingAPersist()
    {
        RecordingCaptureHook hook = new();
        using ILifetimeScope scope = CreateManagerScope(hook);
        PersistenceManager manager = scope.Resolve<PersistenceManager>();

        StateId latest = CreateStateId(95000);
        StateId tierTip = CreateStateId(_config.CompactSize);
        _finalizedStateProvider.SetFinalizedBlockNumber(10);
        _ = CreateSnapshot(Block0, tierTip, compacted: false);
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(Substitute.For<IPersistence.IWriteBatch>());

        hook.Hold();
        Task persist = manager.AddToPersistence(latest);
        await hook.ReleaseAwaited.WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persist.IsCompleted, Is.False, "block processing must wait while the hold keeps the flat state in place");
            _persistence.DidNotReceive().CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>());
        }

        hook.Release();
        await persist.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(hook.CapturedUpTo, Is.EqualTo(tierTip), "the forced persist runs once the hold is released");
    }

    [Test]
    public void FlushToPersistence_WhileTheCaptureHookHoldsTheFlatPersist_KeepsThePersistedState()
    {
        RecordingCaptureHook hook = new();
        using ILifetimeScope scope = CreateManagerScope(hook);
        PersistenceManager manager = scope.Resolve<PersistenceManager>();

        StateId to = CreateStateId(16);
        _ = CreateSnapshot(Block0, to, compacted: true);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(to.StateRoot.Bytes));
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(Substitute.For<IPersistence.IWriteBatch>());

        hook.Hold();
        StateId flushed = manager.FlushToPersistence(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(flushed, Is.EqualTo(Block0));
            _persistence.DidNotReceive().CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>());
            Assert.That(hook.CapturedUpTo, Is.Null);
        }
    }

    // The production registration over the shared tier, with this fixture's persistence and compactor and the given hook.
    private ILifetimeScope CreateManagerScope(IFlatPersistenceCaptureHook hook) => _tier.BeginScope(builder => builder
        .AddSingleton<IPersistence>(_persistence)
        .AddSingleton<IPersistedSnapshotCompactor>(_persistedSnapshotCompactor)
        .AddSingleton<IFlatPersistenceCaptureHook>(hook)
        .AddSingleton<IPersistenceManager, PersistenceManager>());

    // The flush path (genesis-loader / shutdown) must uphold the same capture-before-persist invariant.
    [Test]
    public void FlushToPersistence_WhenCaptureHookThrows_DoesNotPersist()
    {
        using PersistenceManager manager = new(
            _config,
            ScheduleHelper.CreateWithOffset(_config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>(),
            new FlakyCaptureHook(failures: 1));

        StateId to = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(to.StateRoot.Bytes));
        CreateSnapshot(Block0, to, compacted: true);
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(Substitute.For<IPersistence.IWriteBatch>());

        Assert.Throws<System.InvalidOperationException>(() => manager.FlushToPersistence(CancellationToken.None));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.GetCurrentPersistedStateId(), Is.EqualTo(Block0));
            _persistence.DidNotReceive().CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>());
        }
    }

    [Test]
    public async Task AddToPersistence_WhenCaptureHookThrows_DoesNotAdvancePersistence()
    {
        FlakyCaptureHook hook = new(failures: 1);
        using PersistenceManager manager = new(
            _config,
            ScheduleHelper.CreateWithOffset(_config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>(),
            hook);

        StateId from = Block0;
        StateId to = CreateStateId(16);
        StateId latest = CreateStateId(100);
        _ = CreateSnapshot(from, to, compacted: true);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(to.StateRoot.Bytes));
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(Substitute.For<IPersistence.IWriteBatch>());

        await Assert.ThrowsAsync<System.InvalidOperationException>(() => manager.AddToPersistence(latest));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.GetCurrentPersistedStateId(), Is.EqualTo(Block0), "the barrier must not advance past a failed capture");
            _persistence.DidNotReceive().CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>());
        }

        // The aborted range is retried and completes once the hook recovers.
        await manager.AddToPersistence(latest);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.GetCurrentPersistedStateId(), Is.EqualTo(to));
            Assert.That(hook.CapturedUpTo, Is.EqualTo(to));
        }
    }

    [Test]
    public async Task AddToPersistence_CapturesHistoryBeforeAdvancingTheBarrier()
    {
        PersistenceManager manager = null!;
        BarrierObservingCaptureHook hook = new(() => manager.GetCurrentPersistedStateId());
        manager = new(
            _config,
            ScheduleHelper.CreateWithOffset(_config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>(),
            hook);
        using PersistenceManager managerScope = manager;

        StateId from = Block0;
        StateId to = CreateStateId(16);
        StateId latest = CreateStateId(100);
        _ = CreateSnapshot(from, to, compacted: true);
        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(to.StateRoot.Bytes));
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(Substitute.For<IPersistence.IWriteBatch>());

        StateId barrierBefore = manager.GetCurrentPersistedStateId();
        await manager.AddToPersistence(latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hook.BarrierAtCapture, Is.EqualTo(barrierBefore), "history must be captured before the persisted-state barrier is published");
            Assert.That(manager.GetCurrentPersistedStateId(), Is.EqualTo(to));
        }
    }

    [Test]
    public void FlushToPersistence_NoSnapshots_ReturnsCurrentPersistedState()
    {
        // Arrange - no snapshots added
        StateId persisted = Block0;

        // Act
        StateId result = _persistenceManager.FlushToPersistence(CancellationToken.None);

        // Assert
        Assert.That(result, Is.EqualTo(persisted));
    }

    [Test]
    public void FlushToPersistence_WithFinalizedSnapshots_PersistsFinalizedFirst()
    {
        StateId state16 = CreateStateId(16);
        StateId state32 = CreateStateId(32);

        _finalizedStateProvider.SetFinalizedBlockNumber(100);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(state16.StateRoot.Bytes));
        _finalizedStateProvider.SetFinalizedStateRootAt(32, new Hash256(state32.StateRoot.Bytes));

        // Repo-owned; FlushToPersistence prunes (disposes) them once persisted, so don't double-own.
        CreateSnapshot(Block0, state16, compacted: true);
        CreateSnapshot(state16, state32, compacted: true);

        IPersistence.IWriteBatch writeBatch = Substitute.For<IPersistence.IWriteBatch>();
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(writeBatch);

        StateId result = _persistenceManager.FlushToPersistence(CancellationToken.None);

        Assert.That(result, Is.EqualTo(state32));
        _persistence.Received().CreateWriteBatch(Block0, state16);
        _persistence.Received().CreateWriteBatch(state16, state32);
    }

    [Test]
    public void FlushToPersistence_CapturesHistoryWithTheCallersToken_NotTheProcessExitOne()
    {
        using CancellationTokenSource exiting = new();
        exiting.Cancel();
        IProcessExitSource processExitSource = Substitute.For<IProcessExitSource>();
        processExitSource.Token.Returns(exiting.Token);

        CancellationToken captured = new CancellationTokenSource().Token;
        bool wasCalled = false;
        IFlatPersistenceCaptureHook captureHook = Substitute.For<IFlatPersistenceCaptureHook>();
        captureHook
            .When(h => h.CaptureUpTo(Arg.Any<StateId>(), Arg.Any<ISnapshotRepository>(), Arg.Any<CancellationToken>()))
            .Do(call => { wasCalled = true; captured = call.ArgAt<CancellationToken>(2); });

        using PersistenceManager manager = new(
            _config,
            ScheduleHelper.CreateWithOffset(_config, 0),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            NullStatePersistenceBarrier.Instance,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            processExitSource,
            captureHook);

        StateId state16 = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(0);
        CreateSnapshot(Block0, state16, compacted: true);

        IPersistence.IWriteBatch writeBatch = Substitute.For<IPersistence.IWriteBatch>();
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(writeBatch);

        manager.FlushToPersistence(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wasCalled, Is.True, "the flush has to reach the capture, otherwise the assertion below proves nothing");
            Assert.That(captured.IsCancellationRequested, Is.False,
                "the final flush exists to finish the work, so it must not be cancelled by the process exit its own manager links to");
        }
    }

    [Test]
    public void FlushToPersistence_WithUnfinalizedSnapshots_FallsBackToFirstAvailable()
    {
        StateId state16 = CreateStateId(16);
        _finalizedStateProvider.SetFinalizedBlockNumber(0);

        // Repo-owned; FlushToPersistence prunes (disposes) it once persisted, so don't double-own.
        CreateSnapshot(Block0, state16, compacted: true);

        IPersistence.IWriteBatch writeBatch = Substitute.For<IPersistence.IWriteBatch>();
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(writeBatch);

        StateId result = _persistenceManager.FlushToPersistence(CancellationToken.None);

        Assert.That(result, Is.EqualTo(state16));
        _persistence.Received().CreateWriteBatch(Block0, state16);
    }

    [Test]
    public void FlushToPersistence_UnfinalizedForkAtBoundary_PersistsHeadReachableFork()
    {
        // Two unfinalized forks at the boundary block 16; the head's chain runs through target2. The flush
        // must persist target2 (head-reachable), not the arbitrary first fork target1.
        StateId target1 = CreateStateId(16, rootByte: 1); // arbitrary "first" (lowest root)
        StateId target2 = CreateStateId(16, rootByte: 2); // on the head's chain
        StateId head = CreateStateId(32);

        _finalizedStateProvider.SetFinalizedBlockNumber(0); // nothing finalized

        // Repo-owned; FlushToPersistence persists/prunes (disposes) them, so don't double-own.
        CreateSnapshot(Block0, target1, compacted: true);
        CreateSnapshot(Block0, target2, compacted: true);
        CreateSnapshot(target2, head, compacted: true); // head reachable only via target2
        _snapshotRepository.SetLastCommittedStateId(head);

        IPersistence.IWriteBatch writeBatch = Substitute.For<IPersistence.IWriteBatch>();
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(writeBatch);

        StateId result = _persistenceManager.FlushToPersistence(CancellationToken.None);

        Assert.That(result, Is.EqualTo(head));
        _persistence.Received().CreateWriteBatch(Block0, target2);
        _persistence.DidNotReceive().CreateWriteBatch(Block0, target1);
    }

    [Test]
    public void FlushToPersistence_LongerNonCanonicalFork_PersistsCommittedHeadChain()
    {
        // The longest in-memory chain runs through target1 to block 300, but the committed head is the
        // shorter chain through target2 (at block 32). The flush must follow the committed head (target2),
        // stopping at its block, not chase the longer non-canonical fork through target1.
        StateId target1 = CreateStateId(16, rootByte: 1); // boundary state on the longer, non-canonical fork
        StateId target2 = CreateStateId(16, rootByte: 2); // boundary state on the committed head's chain
        StateId longHead = CreateStateId(300); // longest chain (the max), but not committed
        StateId committedHead = CreateStateId(32, rootByte: 2);

        _finalizedStateProvider.SetFinalizedBlockNumber(0); // nothing finalized

        // Repo-owned; FlushToPersistence persists/prunes (disposes) them, so don't double-own.
        CreateSnapshot(Block0, target1, compacted: true);
        CreateSnapshot(Block0, target2, compacted: true);
        CreateSnapshot(target1, longHead, compacted: true);
        CreateSnapshot(target2, committedHead, compacted: true);
        _snapshotRepository.SetLastCommittedStateId(committedHead);

        IPersistence.IWriteBatch writeBatch = Substitute.For<IPersistence.IWriteBatch>();
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(writeBatch);

        StateId result = _persistenceManager.FlushToPersistence(CancellationToken.None);

        Assert.That(result, Is.EqualTo(committedHead));
        _persistence.Received().CreateWriteBatch(Block0, target2);
        _persistence.DidNotReceive().CreateWriteBatch(Block0, target1);
    }

    [Test]
    public void FlushToPersistence_PrefersFinalizedOverUnfinalized()
    {
        // Two snapshots at the same block, one finalized. Set finalized block to the
        // candidate block so the BFS seed lands directly on the finalized state.
        StateId finalizedState = CreateStateId(16, rootByte: 1);
        StateId unfinalizedState = CreateStateId(16, rootByte: 2);

        _finalizedStateProvider.SetFinalizedBlockNumber(16);
        _finalizedStateProvider.SetFinalizedStateRootAt(16, new Hash256(finalizedState.StateRoot.Bytes));

        // Repo-owned; FlushToPersistence prunes (disposes) them once persisted, so don't double-own.
        CreateSnapshot(Block0, finalizedState, compacted: true);
        CreateSnapshot(Block0, unfinalizedState, compacted: true);

        IPersistence.IWriteBatch writeBatch = Substitute.For<IPersistence.IWriteBatch>();
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(writeBatch);

        StateId result = _persistenceManager.FlushToPersistence(CancellationToken.None);

        Assert.That(result.StateRoot.Bytes, Is.SequenceEqualTo(finalizedState.StateRoot.Bytes));
    }

    [Test]
    public void FlushToPersistence_PersistsMultipleSnapshots_InOrder()
    {
        StateId state1 = CreateStateId(1);
        StateId state2 = CreateStateId(2);
        StateId state3 = CreateStateId(3);

        _finalizedStateProvider.SetFinalizedBlockNumber(0);

        // Repo-owned; FlushToPersistence prunes (disposes) them once persisted, so don't double-own.
        CreateSnapshot(Block0, state1, compacted: false);
        CreateSnapshot(state1, state2, compacted: false);
        CreateSnapshot(state2, state3, compacted: false);

        IPersistence.IWriteBatch writeBatch = Substitute.For<IPersistence.IWriteBatch>();
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(writeBatch);

        StateId result = _persistenceManager.FlushToPersistence(CancellationToken.None);

        Assert.That(result, Is.EqualTo(state3));
        Received.InOrder(() =>
        {
            _persistence.CreateWriteBatch(Block0, state1);
            _persistence.CreateWriteBatch(state1, state2);
            _persistence.CreateWriteBatch(state2, state3);
        });
    }

    [Test]
    public void FlushToPersistence_PersistedOnlyTier_WalksAndPrunes()
    {
        // No in-memory snapshot above the persisted point and nothing finalized: the flush must
        // still reach the persisted-tier backlog via the tier-aware latest tip (GetLastSnapshotId
        // folds in the persisted maxes) and prune entries the persist supersedes. Regression for
        // FlushToPersistence early-returning on a persisted-only tier and never pruning it.
        StateId target = CreateStateId(16);
        StateId stale = CreateStateId(8);

        PersistBase(Block0, stale);
        PersistBase(Block0, target);

        FakeWriteBatch writeBatch = new();
        _persistence.CreateWriteBatch(Arg.Any<StateId>(), Arg.Any<StateId>()).Returns(writeBatch);

        StateId result = _persistenceManager.FlushToPersistence(CancellationToken.None);

        Assert.That(result, Is.EqualTo(target));
        _persistence.Received().CreateWriteBatch(Block0, target);
        Assert.That(_snapshotRepository.HasBasePersistedSnapshot(stale), Is.False);
    }

    // Chain Block0->1->2->3->4 plus a fork (3)->(4,1); `remaining` lists the main-chain blocks still held afterwards
    // (the fork survives exactly when block 4 does).
    [TestCase(0ul, 3ul, 0, new ulong[] { 1, 2, 3 }, TestName = "known head above the persisted state")]
    [TestCase(0ul, 3ul, 7, new ulong[] { 1, 2, 3, 4 }, TestName = "unknown head is refused")]
    [TestCase(2ul, 2ul, 0, new ulong[] { 1, 2 }, TestName = "head at the persisted state")]
    [TestCase(5ul, 5ul, 0, new ulong[] { }, TestName = "head at a persisted state nothing is keyed at drops everything")]
    [TestCase(3ul, 2ul, 0, new ulong[] { 1, 2, 3, 4 }, TestName = "head below the persisted state is refused")]
    public void DropStateNotReachableFrom_KeepsHeadAncestryOnly(ulong persistedBlock, ulong headBlock, int headRootByte, ulong[] remaining)
    {
        StateId persisted = persistedBlock == 0 ? Block0 : CreateStateId(persistedBlock);
        _persistence.CreateReader().CurrentState.Returns(persisted);
        StateId previous = Block0;
        for (ulong block = 1; block <= 4; block++)
        {
            CreateSnapshot(previous, CreateStateId(block));
            previous = CreateStateId(block);
        }
        StateId fork4 = CreateStateId(4, rootByte: 1);
        CreateSnapshot(CreateStateId(3), fork4);

        _persistenceManager.DropStateNotReachableFrom(CreateStateId(headBlock, rootByte: (byte)headRootByte));

        HashSet<ulong> kept = [.. remaining];
        using (Assert.EnterMultipleScope())
        {
            for (ulong block = 1; block <= 4; block++)
                Assert.That(_snapshotRepository.HasState(CreateStateId(block)), Is.EqualTo(kept.Contains(block)), $"block {block}");
            Assert.That(_snapshotRepository.HasState(fork4), Is.EqualTo(kept.Contains(4)), "fork");
            Assert.That(_persistenceManager.GetCurrentPersistedStateId(), Is.EqualTo(persisted));
        }
    }

    private PersistenceManager.ConversionCandidate? InvokeTryFindSnapshotToConvert(StateId currentPersistedState)
    {
        // TryFindSnapshotToConvert is private; reach it via reflection so we can unit-test the
        // priority logic without driving the full DetermineSnapshotAction → AddToPersistence loop.
        System.Reflection.MethodInfo method = typeof(PersistenceManager).GetMethod(
            "TryFindSnapshotToConvert",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (PersistenceManager.ConversionCandidate?)method.Invoke(_persistenceManager, [currentPersistedState]);
    }

    [TestCase("ConvertCompactedRange", SnapshotTier.InMemoryCompacted)]
    [TestCase("ConvertSingleBase", SnapshotTier.InMemoryBase)]
    public async Task Conversion_flushes_block_data_before_the_snapshot_is_persisted(string conversion, SnapshotTier tier)
    {
        StateId target = CreateStateId(_config.CompactSize);
        CreateSnapshot(Block0, target, compacted: false);
        CreateSnapshot(Block0, target, compacted: true);
        bool? persistedAtFlush = null;
        IStatePersistenceBarrier barrier = Substitute.For<IStatePersistenceBarrier>();
        barrier.When(static b => b.FlushDeferred())
            .Do(_ => persistedAtFlush ??= _snapshotRepository.HasBasePersistedSnapshot(target));
        using PersistenceManager manager = new(
            _config,
            _tier.Resolve<ICompactionSchedule>(),
            _finalizedStateProvider,
            _persistence,
            _snapshotRepository,
            barrier,
            LimboLogs.Instance,
            _persistedSnapshotCompactor,
            _tier.Loader,
            Substitute.For<IProcessExitSource>());
        Assert.That(_snapshotRepository.TryLeaseInMemoryState(target, tier, out Snapshot? snapshot), Is.True);

        System.Reflection.MethodInfo method = typeof(PersistenceManager).GetMethod(
            conversion,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)method.Invoke(manager, [snapshot])!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedAtFlush, Is.False);
            Assert.That(_snapshotRepository.HasBasePersistedSnapshot(target), Is.True);
        }
    }

    private void InvokeConvertCompactedRange(Snapshot compacted)
    {
        // ConvertCompactedRange is private; reach it via reflection to unit-test the in-memory
        // removal logic directly without driving the full DetermineSnapshotAction → AddToPersistence loop.
        System.Reflection.MethodInfo method = typeof(PersistenceManager).GetMethod(
            "ConvertCompactedRange",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        method.Invoke(_persistenceManager, [compacted]);
    }

    private class TestFinalizedStateProvider : IStateHeaderProvider
    {
        private ulong _finalizedBlockNumber;
        private readonly Dictionary<ulong, Hash256> _finalizedStateRoots = [];
        private readonly Dictionary<ulong, int> _lookupCounts = [];

        private BlockHeader? _forkchoiceHead;

        public ulong FinalizedBlockNumber => _finalizedBlockNumber;

        public ulong RootLookupCeiling { get; set; } = ulong.MaxValue;

        public BlockHeader? ForkchoiceHead => _forkchoiceHead;

        public void SetForkchoiceHead(in StateId head) =>
            _forkchoiceHead = new BlockHeader(Keccak.EmptyTreeHash, Keccak.EmptyTreeHash, Address.Zero, UInt256.Zero, head.BlockNumber, 30_000_000, 0, []) { StateRoot = new Hash256(head.StateRoot) };

        public void SetFinalizedBlockNumber(ulong blockNumber) => _finalizedBlockNumber = blockNumber;

        public void SetFinalizedStateRootAt(ulong blockNumber, Hash256 stateRoot) => _finalizedStateRoots[blockNumber] = stateRoot;

        public int GetLookupCount(ulong blockNumber) => _lookupCounts.GetValueOrDefault(blockNumber);

        public BlockHeader? GetFinalizedHeader(ulong blockNumber)
        {
            _lookupCounts[blockNumber] = GetLookupCount(blockNumber) + 1;
            if (blockNumber > RootLookupCeiling) return null;
            return _finalizedStateRoots.TryGetValue(blockNumber, out Hash256? root)
                ? new BlockHeader(Keccak.EmptyTreeHash, Keccak.EmptyTreeHash, Address.Zero, UInt256.Zero, blockNumber, 30_000_000, 0, []) { StateRoot = root }
                : null;
        }

        public BlockHeader? FindParentHeader(BlockHeader target) => null;
    }

    private sealed class RecordingCaptureHook : IFlatPersistenceCaptureHook
    {
        private readonly TaskCompletionSource _releaseAwaited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RecordingCaptureHook() => _released.SetResult();

        /// <summary>Completes once the persistence manager takes <see cref="FlatPersistReleased"/> to wait on it.</summary>
        public Task ReleaseAwaited => _releaseAwaited.Task;

        public StateId? CapturedUpTo { get; private set; }

        public bool HoldsFlatPersist { get; private set; }

        public Task FlatPersistReleased
        {
            get
            {
                _releaseAwaited.TrySetResult();
                return _released.Task;
            }
        }

        public void CaptureUpTo(in StateId persistedHead, ISnapshotRepository snapshotRepository, System.Threading.CancellationToken cancellationToken) =>
            CapturedUpTo = persistedHead;

        public void Hold()
        {
            _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            HoldsFlatPersist = true;
        }

        public void Release()
        {
            HoldsFlatPersist = false;
            _released.TrySetResult();
        }
    }

    private sealed class FlakyCaptureHook(int failures) : IFlatPersistenceCaptureHook
    {
        public bool HoldsFlatPersist => false;

        public Task FlatPersistReleased => Task.CompletedTask;

        private int _remainingFailures = failures;

        public StateId? CapturedUpTo { get; private set; }

        public void CaptureUpTo(in StateId persistedHead, ISnapshotRepository snapshotRepository, System.Threading.CancellationToken cancellationToken)
        {
            if (_remainingFailures-- > 0) throw new System.InvalidOperationException("simulated history capture failure");
            CapturedUpTo = persistedHead;
        }
    }

    private sealed class BarrierObservingCaptureHook(System.Func<StateId> readBarrier) : IFlatPersistenceCaptureHook
    {
        public bool HoldsFlatPersist => false;

        public Task FlatPersistReleased => Task.CompletedTask;

        public StateId BarrierAtCapture { get; private set; }

        public void CaptureUpTo(in StateId persistedHead, ISnapshotRepository snapshotRepository, System.Threading.CancellationToken cancellationToken) =>
            BarrierAtCapture = readBarrier();
    }

    /// <summary>
    /// Forwards to a real persistence, except that the first call to the write named <paramref name="failingWrite"/>
    /// (<c>SelfDestruct</c>, <c>SetStorage</c> or <c>SetStorageTrieNode</c>) throws <paramref name="exception"/> once it has
    /// been forwarded.
    /// </summary>
    private sealed class FailingWritePersistence(IPersistence inner, string failingWrite, Exception exception) : IPersistence
    {
        private string? _failingWrite = failingWrite;

        public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None) => inner.CreateReader(flags);
        public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None) => new WriteBatch(this, inner.CreateWriteBatch(from, to, flags));
        public void Flush() => inner.Flush();
        public void Clear() => inner.Clear();

        private void ThrowIfFailing([CallerMemberName] string write = "")
        {
            if (write != _failingWrite) return;
            _failingWrite = null;
            throw exception;
        }

        private sealed class WriteBatch(FailingWritePersistence parent, IPersistence.IWriteBatch inner) : IPersistence.IWriteBatch
        {
            public void SelfDestruct(Address addr)
            {
                inner.SelfDestruct(addr);
                parent.ThrowIfFailing();
            }

            public void SetAccount(Address addr, Account? account) => inner.SetAccount(addr, account);
            public void SetSlimAccount(Address addr, scoped ReadOnlySpan<byte> slimRlp) => inner.SetSlimAccount(addr, slimRlp);

            public void SetStorage(Address addr, in UInt256 slot, in UInt256? value)
            {
                inner.SetStorage(addr, slot, value);
                parent.ThrowIfFailing();
            }

            public void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp) => inner.SetStateTrieNode(path, rlp);

            public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp)
            {
                inner.SetStorageTrieNode(address, path, rlp);
                parent.ThrowIfFailing();
            }

            public void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue) => inner.SetStorageRawEncoded(addrHash, slotHash, rlpValue);
            public void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account) => inner.SetAccountRaw(addrHash, account);
            public void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath) => inner.DeleteAccountRange(fromPath, toPath);
            public void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath) => inner.DeleteStorageRange(addressHash, fromPath, toPath);
            public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount) => inner.SelfDestructRange(fromPath, toPath, keptAccount);
            public void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to) => inner.DeleteStateTrieNodeRange(from, to);
            public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to) => inner.DeleteStorageTrieNodeRange(addressHash, from, to);
            public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to, Action? beforeDelete) => inner.DeleteStorageTrieNodeRange(addressHash, from, to, beforeDelete);
            public void SetMigrationCursor(in MigrationCursor? cursor) => inner.SetMigrationCursor(cursor);
            public void Abort() => inner.Abort();
            public void Dispose() => inner.Dispose();
        }
    }
}
