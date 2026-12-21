// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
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
    // Without the mark, a restart finds patricia data and no flat state, and takes the staged nodes for a patricia state.
    [Test]
    public void The_first_saved_node_marks_an_empty_flat_db_as_wiped_for_the_sync([Values] bool flatHoldsState)
    {
        IPersistence.IPersistenceReader reader = Substitute.For<IPersistence.IPersistenceReader>();
        reader.CurrentState.Returns(flatHoldsState ? new StateId(1, TestItem.KeccakA) : StateId.PreGenesis);
        IPersistence persistence = Substitute.For<IPersistence>();
        persistence.CreateReader(Arg.Any<ReaderFlags>()).Returns(reader);
        using FlatSyncState syncState = new();
        XdcFlatTreeSyncStore store = CreateStore(new NodeStorage(new MemDb()), persistence, syncState);

        store.SaveNode(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakC, [1]);
        store.SaveNode(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakD, [2]);

        persistence.Received(flatHoldsState ? 0 : 1).Clear();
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

        byte[] nibbles = Nibbles.BytesToNibbleBytes(Keccak.Compute(TestItem.AddressA.Bytes).Bytes);
        TrieNode leaf = TrieNodeFactory.CreateLeaf(nibbles, Rlp.Encode(new Account(1, 5)));
        TreePath rootPath = TreePath.Empty;
        leaf.ResolveKey(NullTrieNodeResolver.Instance, ref rootPath);
        byte[] rootRlp = leaf.FullRlp.ToArray()!;
        Hash256 root = Keccak.Compute(rootRlp);
        store.SaveNode(null, TreePath.Empty, root, rootRlp);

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

    private static XdcFlatTreeSyncStore CreateStore(INodeStorage nodeStorage, IPersistence persistence, FlatSyncState syncState) => new(
        new PatriciaTreeSyncStore(nodeStorage, Substitute.For<IStateBoundaryWriter>(), LimboLogs.Instance),
        nodeStorage,
        persistence,
        Substitute.For<IPersistenceManager>(),
        syncState,
        Substitute.For<IProcessExitSource>(),
        LimboLogs.Instance);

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
