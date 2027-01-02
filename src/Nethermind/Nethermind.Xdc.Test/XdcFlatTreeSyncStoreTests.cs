// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync;
using Nethermind.Synchronization.FastSync;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

public class XdcFlatTreeSyncStoreTests
{
    // A new node persists the genesis state to flat before it syncs. Without the mark, a restart takes that state for the
    // node's own and drops the staged trie, or, on an empty flat DB, takes the staged nodes for a patricia state.
    [Test]
    public void The_first_saved_node_wipes_flat_and_marks_it_for_the_sync([Values(null, 0ul, 5ul)] ulong? flatStateBlock)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> columnsDb = new();
        IPersistence persistence = new RocksDbPersistence(columnsDb, LimboLogs.Instance, NullTrieNodeLog.Instance);
        if (flatStateBlock is { } block)
        {
            using IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.PreGenesis, new StateId(block, TestItem.KeccakA));
            batch.SetAccount(TestItem.AddressA, new Account(1, 5));
        }

        IPersistenceManager persistenceManager = Substitute.For<IPersistenceManager>();
        using FlatSyncState syncState = new();
        XdcFlatTreeSyncStore store = CreateStore(new NodeStorage(new MemDb()), persistence, syncState, persistenceManager);

        store.SaveNode(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakC, [1]);
        store.SaveNode(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakD, [2]);

        IDb metadata = columnsDb.GetColumnDb(FlatDbColumns.Metadata);
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BasePersistence.ReadWipedForSync(metadata), Is.True, "wipe mark");
            Assert.That(BasePersistence.ReadCurrentState(metadata), Is.EqualTo(StateId.PreGenesis), "state pointer");
            Assert.That(reader.GetAccount(TestItem.AddressA), Is.Null, "account of the wiped state");
            persistenceManager.Received(1).ResetPersistedStateId();
        }
    }

    // A restart must find the DB still marked: stopped by the sync or crashed after a flush, the import is redone.
    [Test]
    public void An_import_stopped_by_the_state_sync_leaves_the_flat_db_marked_as_wiped_for_the_sync()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> columnsDb = new();
        using CancellationTokenSource stateSyncCancellation = new();
        CancellingPersistence persistence = new(new RocksDbPersistence(columnsDb, LimboLogs.Instance, NullTrieNodeLog.Instance), stateSyncCancellation);
        using FlatSyncState syncState = new();
        XdcFlatTreeSyncStore store = CreateStore(new NodeStorage(new MemDb()), persistence, syncState);

        Hash256 root = SaveSingleAccountState(store);

        Assert.Throws<OperationCanceledException>(() =>
            store.FinalizeSync(Build.A.BlockHeader.WithNumber(7).WithStateRoot(root).TestObject, stateSyncCancellation.Token));

        IDb metadata = columnsDb.GetColumnDb(FlatDbColumns.Metadata);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistence.DataBatches, Is.Positive, "the import must have written before it stopped");
            Assert.That(BasePersistence.ReadWipedForSync(metadata), Is.True, "wipe mark");
            Assert.That(BasePersistence.ReadCurrentState(metadata), Is.EqualTo(StateId.PreGenesis), "state pointer");
        }
    }

    // The seeder records which state its history image is for, so seeding after the pointer moved would be too late.
    [Test]
    public void Finalizing_seeds_the_flat_history_at_the_pivot_before_the_state_pointer_moves()
    {
        const ulong pivotNumber = 7;
        using SnapshotableMemColumnsDb<FlatDbColumns> columnsDb = new();
        IPersistence persistence = new RocksDbPersistence(columnsDb, LimboLogs.Instance, NullTrieNodeLog.Instance);
        IDb metadata = columnsDb.GetColumnDb(FlatDbColumns.Metadata);
        RecordingSeeder seeder = new(() => BasePersistence.ReadCurrentState(metadata));
        using FlatSyncState syncState = new();
        XdcFlatTreeSyncStore store = CreateStore(new NodeStorage(new MemDb()), persistence, syncState, historyPivotSeeder: seeder);
        Hash256 root = SaveSingleAccountState(store);

        store.FinalizeSync(Build.A.BlockHeader.WithNumber(pivotNumber).WithStateRoot(root).TestObject);

        StateId pivot = new(pivotNumber, root);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(seeder.Calls, Is.EqualTo(new[] { (pivot, StateId.PreGenesis) }), "seeded pivot and the state pointer at that time");
            Assert.That(BasePersistence.ReadCurrentState(metadata), Is.EqualTo(pivot), "state pointer after the import");
        }
    }

    // A restart that finds the whole trie staged saves no node, so only finalizing can wipe what an interrupted import left.
    [Test]
    public void Finalizing_after_a_restart_wipes_what_an_interrupted_import_left()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> columnsDb = new();
        IPersistence persistence = new RocksDbPersistence(columnsDb, LimboLogs.Instance, NullTrieNodeLog.Instance);
        NodeStorage nodeStorage = new(new MemDb());
        using FlatSyncState syncState = new();
        Hash256 root = SaveSingleAccountState(CreateStore(nodeStorage, persistence, syncState));
        using (IPersistence.IWriteBatch leftover = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            leftover.SetStorage(TestItem.AddressB, 1, 7);
        }

        BlockHeader pivot = Build.A.BlockHeader.WithNumber(7).WithStateRoot(root).TestObject;
        CreateStore(nodeStorage, persistence, syncState).FinalizeSync(pivot);

        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        UInt256 slot = 0;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.TryGetSlot(TestItem.AddressB, 1, ref slot), Is.False, "slot left by the interrupted import");
            Assert.That(reader.GetAccount(TestItem.AddressA), Is.Not.Null, "imported account");
            Assert.That(BasePersistence.ReadCurrentState(columnsDb.GetColumnDb(FlatDbColumns.Metadata)), Is.EqualTo(new StateId(pivot)), "state pointer");
        }
    }

    // Claiming otherwise makes the state sync take its write lock for every received node.
    [Test]
    public void Received_nodes_invalidate_nothing_in_the_staged_trie()
    {
        using FlatSyncState syncState = new();
        ITreeSyncStore store = CreateStore(new NodeStorage(new MemDb()), Substitute.For<IPersistence>(), syncState);

        Assert.That(store.InvalidatesNodes, Is.False);
    }

    private static Hash256 SaveSingleAccountState(XdcFlatTreeSyncStore store)
    {
        byte[] nibbles = Nibbles.BytesToNibbleBytes(Keccak.Compute(TestItem.AddressA.Bytes).Bytes);
        TrieNode leaf = TrieNodeFactory.CreateLeaf(nibbles, Rlp.Encode(new Account(1, 5)));
        TreePath rootPath = TreePath.Empty;
        leaf.ResolveKey(NullTrieNodeResolver.Instance, ref rootPath);
        byte[] rootRlp = leaf.FullRlp.ToArray()!;
        Hash256 root = Keccak.Compute(rootRlp);
        store.SaveNode(null, TreePath.Empty, root, rootRlp);
        return root;
    }

    private static XdcFlatTreeSyncStore CreateStore(INodeStorage nodeStorage, IPersistence persistence, FlatSyncState syncState, IPersistenceManager? persistenceManager = null, IHistoryPivotSeeder? historyPivotSeeder = null) => new(
        new PatriciaTreeSyncStore(nodeStorage, Substitute.For<IStateBoundaryWriter>(), LimboLogs.Instance),
        nodeStorage,
        persistence,
        persistenceManager ?? Substitute.For<IPersistenceManager>(),
        syncState,
        Substitute.For<IProcessExitSource>(),
        LimboLogs.Instance,
        historyPivotSeeder);

    private sealed class RecordingSeeder(Func<StateId> currentState) : IHistoryPivotSeeder
    {
        public List<(StateId Pivot, StateId Current)> Calls { get; } = [];

        public void SeedPivot(ulong pivotBlock, in ValueHash256 pivotStateRoot) =>
            Calls.Add((new StateId(pivotBlock, pivotStateRoot), currentState()));
    }

    /// <summary>Stops the state sync once the import has written a data batch, as a shutdown during the import does.</summary>
    private sealed class CancellingPersistence(IPersistence inner, CancellationTokenSource stateSyncCancellation) : IPersistence
    {
        public int DataBatches { get; private set; }

        public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None) => inner.CreateReader(flags);

        public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None)
        {
            if (flags.HasFlag(WriteFlags.DisableWAL))
            {
                DataBatches++;
                stateSyncCancellation.Cancel();
            }

            return inner.CreateWriteBatch(from, to, flags);
        }

        public void Flush() => inner.Flush();

        public void Clear() => inner.Clear();
    }
}
