// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Extensions;
using Nethermind.Facade.Eth;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Merge.Plugin.Handlers;

/// <summary>The sync rule shared by <c>engine_getBlobsV2</c>, <c>engine_getBlobsV3</c> and <c>engine_getBlobsV4</c>.</summary>
internal static class GetBlobsSyncGate
{
    /// <summary>Whether getBlobs should return a top-level null for the node's current sync state.</summary>
    /// <remarks>
    /// Historical body and receipt downloads can continue while the node follows the head.
    /// Beacon control also sets <see cref="SyncStatus.WaitingForBlock"/> during catch-up,
    /// so a waiting node that reports syncing can serve only within the reported head-distance tolerance.
    /// The waiting bit comes from the report's status, so that it matches the reported heights.
    /// A report whose status is <see cref="SyncStatus.None"/> falls back to <see cref="IEthSyncingInfo.SyncStatus"/>,
    /// for providers that leave the status out.
    /// </remarks>
    internal static bool IsBehindHead(IEthSyncingInfo? ethSyncingInfo)
    {
        if (ethSyncingInfo is null) return false;

        SyncingResult info = ethSyncingInfo.GetFullInfo();
        if (!info.IsSyncing) return false;

        SyncStatus status = info.SyncStatus != SyncStatus.None ? info.SyncStatus : ethSyncingInfo.SyncStatus;
        return (status & SyncStatus.WaitingForBlock) == 0
            || info.HighestBlock.SaturatingSub(info.CurrentBlock) > EthSyncingInfo.MaxDistanceForSynced;
    }
}
