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
    /// <summary>Signals that feeds must stop because the pivot cannot recover to a usable target.</summary>
    bool IsInvalid => false;
    ConcurrentHashSet<Hash256> UpdatedStorages { get; }
    ulong Diff { get; }
    /// <summary>Returns <c>true</c> if state sync can be finalized at <paramref name="pivot"/>.</summary>
    /// <param name="pivot">The proposed finalization point.</param>
    /// <returns><c>true</c> if ready to finalize; otherwise <c>false</c>.</returns>
    bool CanFinalize(BlockHeader pivot);

    /// <summary>Consumes a completed intermediate state after healing and any required verification.</summary>
    /// <param name="pivot">The completed state, available for read-only processing.</param>
    void OnStateSynced(BlockHeader pivot) { }
}
