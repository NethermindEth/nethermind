// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using ConcurrentCollections;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Synchronization.FastSync;

public interface IStateSyncPivot
{
    BlockHeader? GetPivotHeader();
    void UpdateHeaderForcefully();
    /// <summary>Checks for and retains a terminally invalid target that requires state sync to stop.</summary>
    /// <returns>The invalid target, or <c>null</c> if state sync may continue.</returns>
    BlockHeader? CheckForInvalidTarget() => null;
    ConcurrentHashSet<Hash256> UpdatedStorages { get; }
    ulong Diff { get; }
    /// <summary>Returns <c>true</c> if state sync can be finalized at <paramref name="pivot"/>.</summary>
    /// <param name="pivot">The proposed finalization point.</param>
    /// <returns><c>true</c> if ready to finalize; otherwise <c>false</c>.</returns>
    bool CanFinalize(BlockHeader pivot);

    /// <summary>Consumes a completed intermediate state after healing and any required verification.</summary>
    /// <param name="pivot">The completed state, available for read-only processing.</param>
    void OnStateSynced(BlockHeader pivot) { }

    /// <summary>
    /// Returns <c>true</c> if a snap sync checkpoint anchored at the sync pivot block itself can be resumed, because this
    /// policy selects the sync pivot as the state sync pivot. Checkpoints above the sync pivot are resumable regardless.
    /// </summary>
    /// <param name="anchor">The checkpoint anchor, at the sync pivot number.</param>
    bool CanResumeAtSyncPivot(BlockHeader anchor) => false;
}
