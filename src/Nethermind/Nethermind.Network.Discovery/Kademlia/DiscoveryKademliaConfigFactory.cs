// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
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
            LookupFindNeighbourHardTimeout = TimeSpan.FromMilliseconds(discoveryConfig.PingTimeout + discoveryConfig.BondWaitTime + (2L * discoveryConfig.SendNodeTimeout)),
            RefreshPingTimeout = TimeSpan.FromMilliseconds(discoveryConfig.PingTimeout),
            RefreshInterval = TimeSpan.FromMilliseconds(discoveryConfig.DiscoveryInterval),
            BootNodes = bootNodes,
            IsSameEndpoint = SameDiscoveryEndpoint,
            MergeOnRefresh = static (incoming, existing) =>
            {
                if (!ReferenceEquals(incoming, existing))
                {
                    // A newer signed record is authoritative for the advertised TCP port, even when it omits one.
                    bool hasNewerEnr = incoming.Enr is { } incomingRecord &&
                        (existing.Enr is not { } existingRecord || incomingRecord.EnrSequence > existingRecord.EnrSequence);
                    incoming.MergeEnrStateFrom(existing);
                    // The flag records a PING answered at this endpoint; a node that moved must be checked again.
                    if (SameDiscoveryEndpoint(incoming, existing))
                    {
                        incoming.ValidatedProtocol ??= existing.ValidatedProtocol;
                        if (incoming.Port == 0 && existing.Port > 0 && !hasNewerEnr)
                        {
                            // Discovery-only updates (e.g. a pong) carry no TCP port; retain the incumbent's known RLPx address.
                            incoming.Port = existing.Port;
                        }
                    }
                }

                return incoming;
            }
        };

    private static bool SameDiscoveryEndpoint(Node first, Node second)
    {
        IPEndPoint left = first.DiscoveryAddress;
        IPEndPoint right = second.DiscoveryAddress;
        return left.Port == right.Port && KademliaAdapterBase.HasSameAddressBytes(left.Address, right.Address);
    }
}
