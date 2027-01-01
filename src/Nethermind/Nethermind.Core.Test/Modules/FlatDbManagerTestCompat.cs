// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using Nethermind.Core.Crypto;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Persistence;

namespace Nethermind.Core.Test.Modules;

/// <summary>
/// A LOT of test rely on the fact that trie store will assume state is available as long as the state root is
/// empty tree even if the blocknumber is not -1. This does not work with flat. We will ignore it for now.
/// </summary>
/// <param name="flatDbManager"></param>
internal class FlatDbManagerTestCompat(IFlatDbManager flatDbManager) : IFlatDbManager
{
    public SnapshotBundle GatherSnapshotBundle(in StateId stateId, ResourcePool.Usage usage) =>
        GatherSnapshotBundle(stateId, usage, filterInMemorySlotReads: false);

    public SnapshotBundle GatherSnapshotBundle(in StateId stateId, ResourcePool.Usage usage, bool filterInMemorySlotReads) =>
        flatDbManager.GatherSnapshotBundle(NormalizeState(stateId), usage, filterInMemorySlotReads);

    public ReadOnlySnapshotBundle GatherReadOnlySnapshotBundle(in StateId stateId) => flatDbManager.GatherReadOnlySnapshotBundle(NormalizeState(stateId));

    public ReadOnlySnapshotBundle GatherReadOnlySnapshotBundle(in StateId stateId, ReaderFlags readerFlags) => flatDbManager.GatherReadOnlySnapshotBundle(NormalizeState(stateId), readerFlags);

    public bool HasStateForBlock(in StateId stateId)
    {
        if (stateId.StateRoot == Keccak.EmptyTreeHash) return true;
        return flatDbManager.HasStateForBlock(stateId);
    }

    public bool HasFullStateForBlock(in StateId stateId)
    {
        if (stateId.StateRoot == Keccak.EmptyTreeHash) return true;
        return flatDbManager.HasFullStateForBlock(stateId);
    }

    public bool HasStateForBlock(in StateId stateId, ResourcePool.Usage usage) =>
        stateId.StateRoot == Keccak.EmptyTreeHash || flatDbManager.HasStateForBlock(stateId, usage);

    public bool IsHistoricalState(in StateId stateId) => flatDbManager.IsHistoricalState(NormalizeState(stateId));

    private StateId NormalizeState(StateId stateId)
    {
        if (stateId.StateRoot == Keccak.EmptyTreeHash && stateId.BlockNumber != StateId.PreGenesis.BlockNumber &&
            !flatDbManager.HasStateForBlock(stateId))
            return StateId.PreGenesis;
        return stateId;
    }

    public void FlushCache(CancellationToken cancellationToken) => flatDbManager.FlushCache(cancellationToken);

    public void DropStateNotReachableFrom(in StateId head) => flatDbManager.DropStateNotReachableFrom(head);

    public void AddSnapshot(Snapshot snapshot, TransientResource transientResource) => flatDbManager.AddSnapshot(snapshot, transientResource);
}
