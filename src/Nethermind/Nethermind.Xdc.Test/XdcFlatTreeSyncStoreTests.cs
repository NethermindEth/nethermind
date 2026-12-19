// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Sync;
using Nethermind.Synchronization.FastSync;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

public class XdcFlatTreeSyncStoreTests
{
    // Without the mark, a restart finds patricia data and no flat state, and takes the staged nodes for a patricia state.
    [Test]
    public void The_first_saved_node_marks_an_empty_flat_db_as_wiped_for_the_sync([Values] bool flatHoldsState)
    {
        INodeStorage nodeStorage = new NodeStorage(new MemDb());
        IPersistence.IPersistenceReader reader = Substitute.For<IPersistence.IPersistenceReader>();
        reader.CurrentState.Returns(flatHoldsState ? new StateId(1, TestItem.KeccakA) : StateId.PreGenesis);
        IPersistence persistence = Substitute.For<IPersistence>();
        persistence.CreateReader(Arg.Any<ReaderFlags>()).Returns(reader);
        using FlatSyncState syncState = new();
        XdcFlatTreeSyncStore store = new(
            new PatriciaTreeSyncStore(nodeStorage, Substitute.For<IStateBoundaryWriter>(), LimboLogs.Instance),
            nodeStorage,
            persistence,
            Substitute.For<IPersistenceManager>(),
            new Importer(nodeStorage, persistence, LimboLogs.Instance),
            syncState,
            Substitute.For<IProcessExitSource>(),
            LimboLogs.Instance);

        store.SaveNode(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakC, [1]);
        store.SaveNode(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakD, [2]);

        persistence.Received(flatHoldsState ? 0 : 1).Clear();
    }
}
