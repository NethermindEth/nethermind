// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.StateTransition;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Takes the gossip blocks that passed every check needing no beacon state, to finish checking and import them.</summary>
public interface IGossipBeaconBlockQueue
{
    /// <param name="verdict">The block's pending verdict, which the queue's consumer gives once it has checked a queued block.</param>
    /// <returns><c>false</c> when the queue is full; the verdict is then left to the caller.</returns>
    bool TryQueueBlock(ForkedSignedBeaconBlock block, GossipVerdict verdict);
}
