// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Kademlia;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Kademlia;

internal static class DiscoveryKademliaConfigFactory
{
    public static KademliaConfig<Node> Create(Node currentNode, IReadOnlyList<Node> bootNodes, IDiscoveryConfig discoveryConfig)
        => new()
        {
            CurrentNodeId = currentNode,
            KSize = discoveryConfig.BucketSize,
            Alpha = discoveryConfig.Concurrency,
            Beta = discoveryConfig.BitsPerHop,
            // The bond PING and the FINDNODE can each wait their timeout for an outbound slot and again for the answer; one more SendNodeTimeout is slack for scheduling.
            LookupFindNeighbourHardTimeout = TimeSpan.FromMilliseconds((2L * discoveryConfig.PingTimeout) + discoveryConfig.BondWaitTime + (3L * discoveryConfig.SendNodeTimeout)),
            RefreshPingTimeout = TimeSpan.FromMilliseconds(discoveryConfig.PingTimeout),
            RefreshInterval = TimeSpan.FromMilliseconds(discoveryConfig.DiscoveryInterval),
            BootNodes = bootNodes,
            MergeOnRefresh = static (incoming, existing) =>
            {
                if (!ReferenceEquals(incoming, existing))
                {
                    incoming.MergeEnrStateFrom(existing);
                    // The flag records a PING answered at this endpoint; a node that moved must be checked again.
                    if (incoming.DiscoveryAddress.Equals(existing.DiscoveryAddress))
                    {
                        incoming.ValidatedProtocol ??= existing.ValidatedProtocol;
                    }
                }

                return incoming;
            }
        };
}
