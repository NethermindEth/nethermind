// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.Persistence;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test;

/// <summary>
/// Replays <see cref="PersistenceManager.AddToPersistence"/> for persisted-tier chunks step by step (persist, publish the
/// new state, then <see cref="SnapshotRepository.RemoveStatesUntil"/>) and reads an older block between the publish and
/// the prune, as a concurrent JSON-RPC read can.
/// </summary>
[TestFixture]
public class PersistWindowReadTests
{
    private static StateId State(ulong n) => n == 0 ? new StateId(0, Keccak.EmptyTreeHash) : new StateId(n, Keccak.Compute($"persist-window-{n}"));

    [Test]
    public void Read_of_the_previous_persisted_block_during_a_persist_is_not_mixed_with_the_new_state([Values] bool leaseBeforePersist)
    {
        FlatDbConfig config = new()
        {
            CompactSize = 16,
            CompactionOffset = 0,
            MinReorgDepth = 64,
            MaxInMemoryBaseSnapshotCount = 160,
            EnableLongFinality = true,
            InlineCompaction = true,
        };
        using FlatTestContainer node = new(config, loadPersistedTier: false);
        FlatDbManager manager = (FlatDbManager)node.Resolve<IFlatDbManager>();
        PersistenceManager persistence = (PersistenceManager)node.Resolve<IPersistenceManager>();
        SnapshotRepository repository = node.Repository;

        // Chain 0..4. AddressB holds 1000 from genesis and changes to 4444 only at block 4.
        StateId parent = StateId.PreGenesis;
        for (ulong n = 0; n <= 4; n++)
        {
            StateId to = State(n);
            Snapshot snapshot = node.ResourcePool.CreateSnapshot(parent, to, ResourcePool.Usage.MainBlockProcessing);
            snapshot.Content.Accounts[TestItem.AddressA] = new Account(n, 100);
            if (n == 0) snapshot.Content.Accounts[TestItem.AddressB] = new Account(0, 1000);
            if (n == 4) snapshot.Content.Accounts[TestItem.AddressB] = new Account(0, 4444);
            manager.AddSnapshot(snapshot, node.ResourcePool.GetCachedResource(ResourcePool.Usage.MainBlockProcessing));
            parent = to;
        }

        // Genesis goes to the database the way an in-memory chunk is persisted.
        Assert.That(repository.TryLeaseInMemoryState(State(0), SnapshotTier.InMemoryBase, out Snapshot? genesis), Is.True);
        using (genesis) persistence.PersistSnapshot(genesis!);
        persistence.ResetPersistedStateId();
        repository.RemoveStatesUntil(0);

        // Blocks 1..4 move to the persisted-snapshot tier, as long-finality conversion and the kept shutdown tail do.
        for (ulong n = 1; n <= 4; n++)
        {
            Assert.That(repository.TryLeaseInMemoryState(State(n), SnapshotTier.InMemoryBase, out Snapshot? inMemory), Is.True);
            using (inMemory) node.Loader.ConvertAndRegister(inMemory!);
            repository.RemoveAndReleaseInMemoryKnownState(State(n), SnapshotTier.InMemoryCompacted);
            repository.RemoveAndReleaseInMemoryKnownState(State(n), SnapshotTier.InMemoryBase);
        }

        for (ulong n = 1; n <= 3; n++) PersistPersistedChunk(n, prune: true);

        using (IPersistence.IPersistenceReader database = persistence.LeaseReader())
        using (Assert.EnterMultipleScope())
        {
            Assert.That(database.CurrentState, Is.EqualTo(State(3)));
            Assert.That(database.GetAccount(TestItem.AddressB)!.Balance, Is.EqualTo((UInt256)1000));
        }

        using ReadOnlySnapshotBundle? before = leaseBeforePersist ? manager.GatherReadOnlySnapshotBundle(State(3)) : null;

        // Persist block 4 and publish it, then read block 3 before its snapshots are pruned.
        PersistPersistedChunk(4, prune: false);

        try
        {
            using ReadOnlySnapshotBundle during = manager.GatherReadOnlySnapshotBundle(State(3));
            Assert.That(during.GetAccount(TestItem.AddressB)?.Balance, Is.EqualTo((UInt256)1000),
                "block 3 read while block 4 is persisted must not show block 4's value");
        }
        catch (StateNotRetainedException)
        {
            // Block 3 is below the database state now: no state is a valid answer, a mixed one is not.
            // Even a primed cache can be cleared by the background timer; the held lease is checked below.
        }

        Assert.That(manager.HasStateForBlock(State(3)), Is.False);

        repository.RemoveStatesUntil(4);
        manager.DropStateNotReachableFrom(State(4));

        if (before is not null)
        {
            Assert.That(before.GetAccount(TestItem.AddressB)?.Balance, Is.EqualTo((UInt256)1000),
                "a block 3 bundle leased before the persist must still read block 3 after the prune");
        }

        void PersistPersistedChunk(ulong n, bool prune)
        {
            Assert.That(repository.TryLeaseBasePersistedSnapshot(State(n), out PersistedSnapshot? persisted), Is.True);
            using (persisted)
            {
                repository.RemoveSiblingAndDescendents(persisted!.To);
                persistence.PersistPersistedSnapshot(persisted);
            }
            persistence.ResetPersistedStateId();
            if (prune) repository.RemoveStatesUntil(n);
        }
    }
}
