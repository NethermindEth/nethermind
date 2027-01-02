// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Crypto;

namespace Nethermind.Merge.Plugin.Synchronization;

internal static class BeaconPivotExtensions
{
    /// <summary>Points forward sync at <paramref name="header"/>, the tip of the beacon main chain to follow.</summary>
    /// <remarks>
    /// Blocks above it and its siblings belong to a branch that is no longer followed. A mark left there makes a forkchoice update
    /// back to that branch skip the reorg, while the levels below still point at this one.
    /// </remarks>
    public static void MoveProcessDestination(this IBeaconPivot beaconPivot, IBlockTree blockTree, BlockHeader header)
    {
        beaconPivot.ProcessDestination = header; // Set before the mark, see ChainLevelHelper.TryRestoreBeaconMainChain.
        if (header.Number <= blockTree.BestKnownBeaconNumber)
        {
            blockTree.UpdateBeaconMainChain([new BlockInfo(header.GetOrCalculateHash(), 0) { BlockNumber = header.Number }], blockTree.BestKnownBeaconNumber);
        }
    }
}
