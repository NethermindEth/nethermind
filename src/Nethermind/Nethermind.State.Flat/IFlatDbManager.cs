// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.State.Flat.Persistence;

namespace Nethermind.State.Flat;

public interface IFlatDbManager : IFlatCommitTarget
{
    SnapshotBundle GatherSnapshotBundle(in StateId baseBlock, ResourcePool.Usage usage);

    /// <inheritdoc cref="GatherSnapshotBundle(in StateId, ResourcePool.Usage)"/>
    /// <param name="filterInMemorySlotReads">Serve the bundle's slot reads through the in-memory snapshots' negative
    /// filter (<see cref="ReadOnlySnapshotBundle.GetSlotFiltered"/>); for read-only execution only. Implementations
    /// may ignore it.</param>
    SnapshotBundle GatherSnapshotBundle(in StateId baseBlock, ResourcePool.Usage usage, bool filterInMemorySlotReads) =>
        GatherSnapshotBundle(baseBlock, usage);
    ReadOnlySnapshotBundle GatherReadOnlySnapshotBundle(in StateId baseBlock);

    /// <inheritdoc cref="GatherReadOnlySnapshotBundle(in StateId)"/>
    /// <param name="readerFlags">Forwarded to the persistence reader backing the bundle; implementations may ignore it.</param>
    ReadOnlySnapshotBundle GatherReadOnlySnapshotBundle(in StateId baseBlock, ReaderFlags readerFlags) => GatherReadOnlySnapshotBundle(baseBlock);
    void FlushCache(CancellationToken cancellationToken);
    bool HasStateForBlock(in StateId stateId);

    /// <summary>Checks whether unrestricted whole-block state is available for <paramref name="stateId"/> (excluding slice-only historical views).</summary>
    bool HasFullStateForBlock(in StateId stateId) => HasStateForBlock(stateId);

    /// <summary>Checks whether state is available for the requested processing usage.</summary>
    /// <remarks>Read-only historical state cannot serve main block processing.</remarks>
    bool HasStateForBlock(in StateId stateId, ResourcePool.Usage usage) => HasStateForBlock(stateId);

    /// <summary>Whether reads at <paramref name="stateId"/> come from flat history, which serves values but no state trie.</summary>
    bool IsHistoricalState(in StateId stateId) => false;

    /// <summary>Drops every snapshot not on the ancestry of <paramref name="head"/> and releases the
    /// bundles cached over them.</summary>
    void DropStateNotReachableFrom(in StateId head);
}

// Used by overridable world state env that has its own snapshot repositories.
public interface IFlatCommitTarget
{
    void AddSnapshot(Snapshot snapshot, TransientResource transientResource);
}
