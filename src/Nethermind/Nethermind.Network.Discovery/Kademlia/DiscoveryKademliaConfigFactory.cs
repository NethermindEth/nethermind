// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Kademlia;
using Nethermind.Network.Enr;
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
            IsSameEndpoint = SameDiscoveryEndpoint,
            MergeOnRefresh = static (incoming, existing) =>
            {
                if (!ReferenceEquals(incoming, existing))
                {
                    // A newer signed record is authoritative for the advertised TCP port, even when it omits one.
                    // The adapter shares ENR state before admission, so incoming and existing can expose the same
                    // record; a verified record without TCP for this family is still authoritative.
                    NodeRecord? incomingRecord = incoming.Enr;
                    NodeRecord? existingRecord = existing.Enr;
                    bool hasNewerEnr = incomingRecord is not null &&
                        (existingRecord is null || incomingRecord.EnrSequence > existingRecord.EnrSequence);
                    bool hasSharedVerifiedEnrWithoutTcp = incomingRecord is not null &&
                        ReferenceEquals(incomingRecord, existingRecord) &&
                        incoming.IsVerifiedEnr(incomingRecord) &&
                        !incomingRecord.TryGetTcpEndpoint(incoming.Address.AddressFamily, out _);
                    incoming.MergeEnrStateFrom(existing);
                    // The flag records a PING answered at this endpoint; a node that moved must be checked again.
                    if (SameDiscoveryEndpoint(incoming, existing))
                    {
                        incoming.ValidatedProtocol ??= existing.ValidatedProtocol;
                        if (incoming.Port == 0 && existing.Port > 0 && !hasNewerEnr && !hasSharedVerifiedEnrWithoutTcp)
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
        => first.DiscoveryPort == second.DiscoveryPort
            && first.Address.Address.Equals(second.Address.Address);
}
