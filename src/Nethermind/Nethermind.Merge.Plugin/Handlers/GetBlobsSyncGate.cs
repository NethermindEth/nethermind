// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Facade.Eth;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Merge.Plugin.Handlers;

/// <summary>The sync rule shared by <c>engine_getBlobsV2</c>, <c>engine_getBlobsV3</c> and <c>engine_getBlobsV4</c>.</summary>
internal static class GetBlobsSyncGate
{
    /// <summary>Whether the node has not reached the chain head yet, so the spec requires a <c>null</c> response.</summary>
    /// <remarks>
    /// <see cref="IEthSyncingInfo.IsSyncing"/> alone also holds while old bodies and receipts download after state sync,
    /// when the node already follows the head and its pool takes gossip (<see cref="SyncMode.WaitingForBlock"/>, see <see cref="SyncedTxGossipPolicy"/>).
    /// </remarks>
    internal static bool IsBehindHead(IEthSyncingInfo? ethSyncingInfo) =>
        ethSyncingInfo is not null && (ethSyncingInfo.SyncMode & SyncMode.WaitingForBlock) == 0 && ethSyncingInfo.IsSyncing();
}
