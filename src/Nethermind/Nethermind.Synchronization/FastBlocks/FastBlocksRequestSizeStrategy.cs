// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Blockchain;
using Nethermind.Stats;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Peers.AllocationStrategies;

namespace Nethermind.Synchronization.FastBlocks
{
    /// <summary>
    /// Picks the peer whose stats size the next bodies or receipts request, before that request is built.
    /// </summary>
    /// <remarks>
    /// The request starts at or below <paramref name="highestPendingNumber"/>, so a peer whose history starts above it
    /// cannot serve the request, and every peer that can serve it is admitted. The request's own allocation
    /// (<see cref="FastBlocksAllocationStrategy"/>) checks its exact range.
    /// </remarks>
    internal sealed class FastBlocksRequestSizeStrategy(TransferSpeedType speedType, Func<ulong> highestPendingNumber) : IPeerAllocationStrategy
    {
        private readonly BySpeedStrategy _fastest = new(speedType, true);

        public PeerInfo? Allocate(PeerInfo? currentPeer, IEnumerable<PeerInfo> peers, INodeStatsManager nodeStatsManager, IBlockTree blockTree)
        {
            ulong number = highestPendingNumber();
            bool HasHistory(PeerInfo peer) => FastBlocksAllocationStrategy.HasHistory(peer, speedType, number);
            if (currentPeer is not null && !HasHistory(currentPeer)) currentPeer = null;
            return _fastest.Allocate(currentPeer, peers.Where(HasHistory), nodeStatsManager, blockTree);
        }
    }
}
