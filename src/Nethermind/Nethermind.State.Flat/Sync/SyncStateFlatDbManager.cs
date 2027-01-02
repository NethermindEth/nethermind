// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.Persistence;

namespace Nethermind.State.Flat.Sync;

/// <summary>Exposes verified intermediate sync states to readers without enabling block processing on them.</summary>
public sealed class SyncStateFlatDbManager(
    IFlatDbManager inner,
    FlatSyncState syncState,
    INodeRecordBuffer nodeRecordBuffer,
    IResourcePool resourcePool) : IFlatDbManager
{
    public SnapshotBundle GatherSnapshotBundle(in StateId baseBlock, ResourcePool.Usage usage) =>
        usage == ResourcePool.Usage.ReadOnlyProcessingEnv && syncState.TryLease(baseBlock, out ReadOnlySnapshotBundle? bundle)
            ? new SnapshotBundle(bundle, nodeRecordBuffer, resourcePool, usage, privateNodeRecords: true)
            : inner.GatherSnapshotBundle(baseBlock, usage);

    public SnapshotBundle GatherSnapshotBundle(in StateId baseBlock, ResourcePool.Usage usage, bool filterInMemorySlotReads) =>
        usage == ResourcePool.Usage.ReadOnlyProcessingEnv && syncState.TryLease(baseBlock, out ReadOnlySnapshotBundle? bundle)
            ? new SnapshotBundle(bundle, nodeRecordBuffer, resourcePool, usage, filterInMemorySlotReads: filterInMemorySlotReads, privateNodeRecords: true)
            : inner.GatherSnapshotBundle(baseBlock, usage, filterInMemorySlotReads);

    public ReadOnlySnapshotBundle GatherReadOnlySnapshotBundle(in StateId baseBlock) =>
        syncState.TryLease(baseBlock, out ReadOnlySnapshotBundle? bundle)
            ? bundle
            : inner.GatherReadOnlySnapshotBundle(baseBlock);

    public ReadOnlySnapshotBundle GatherReadOnlySnapshotBundle(in StateId baseBlock, ReaderFlags readerFlags) =>
        syncState.TryLease(baseBlock, out ReadOnlySnapshotBundle? bundle)
            ? bundle
            : inner.GatherReadOnlySnapshotBundle(baseBlock, readerFlags);

    public bool HasStateForBlock(in StateId stateId) => syncState.HasState(stateId) || inner.HasStateForBlock(stateId);

    public bool HasFullStateForBlock(in StateId stateId) => syncState.HasState(stateId) || inner.HasFullStateForBlock(stateId);

    public bool HasStateForBlock(in StateId stateId, ResourcePool.Usage usage) =>
        usage == ResourcePool.Usage.ReadOnlyProcessingEnv && syncState.HasState(stateId) || inner.HasStateForBlock(stateId, usage);

    public bool IsHistoricalState(in StateId stateId) => inner.IsHistoricalState(stateId);

    public void AddSnapshot(Snapshot snapshot, TransientResource transientResource) => inner.AddSnapshot(snapshot, transientResource);

    public void FlushCache(CancellationToken cancellationToken) => inner.FlushCache(cancellationToken);

    public void DropStateNotReachableFrom(in StateId head)
    {
        syncState.Clear();
        inner.DropStateNotReachableFrom(head);
    }
}
