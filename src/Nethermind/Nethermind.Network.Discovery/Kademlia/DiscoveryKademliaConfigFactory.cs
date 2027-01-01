// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Net;
using Nethermind.Kademlia;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Kademlia;

internal static class DiscoveryKademliaConfigFactory
{
    public static KademliaConfig<Node> Create(Node currentNode, IReadOnlyList<Node> bootNodes, IDiscoveryConfig discoveryConfig)
        => Create(currentNode, bootNodes, discoveryConfig, NullDiscoveryNodeExemptions.Instance);

    public static KademliaConfig<Node> Create(
        Node currentNode,
        IReadOnlyList<Node> bootNodes,
        IDiscoveryConfig discoveryConfig,
        IDiscoveryNodeExemptions exemptions)
        => new()
        {
            CurrentNodeId = currentNode,
            KSize = discoveryConfig.BucketSize,
            Alpha = discoveryConfig.Concurrency,
            Beta = discoveryConfig.BitsPerHop,
            // Each PING, ENRREQUEST and FINDNODE of a lookup step can wait half its timeout for an outbound slot before
            // its response timeout starts, so the second term adds those waits. One more SendNodeTimeout is slack for scheduling.
            LookupFindNeighbourHardTimeout = TimeSpan.FromMilliseconds(
                (3L * discoveryConfig.PingTimeout) + (2L * discoveryConfig.BondWaitTime) + discoveryConfig.EnrTimeout + (2L * discoveryConfig.SendNodeTimeout)
                + (((3L * discoveryConfig.PingTimeout) + discoveryConfig.EnrTimeout + discoveryConfig.SendNodeTimeout) / 2)),
            RefreshPingTimeout = TimeSpan.FromMilliseconds(discoveryConfig.PingTimeout),
            RefreshInterval = TimeSpan.FromMilliseconds(discoveryConfig.DiscoveryInterval),
            BootNodes = bootNodes,
            AreSameEndpoint = static (first, second) => first.DiscoveryAddress.Equals(second.DiscoveryAddress),
            RequireReplacementValidation = true,
            GetSubnet = node => node.Id.Equals(currentNode.Id) ? null : GetSubnet(node, exemptions)?.Prefix,
            GetScopedSubnet = node => node.Id.Equals(currentNode.Id) ? null : GetSubnet(node, exemptions),
            IsVerified = static node => node.ValidatedProtocol is not null,
            MergeOnRefresh = static (incoming, existing) =>
            {
                if (!ReferenceEquals(incoming, existing))
                {
                    if (existing.Enr is { } retained && existing.IsVerifiedEnr(retained)
                        && incoming.Enr is { } candidate && incoming.IsVerifiedEnr(candidate)
                        && candidate.EnrSequence < retained.EnrSequence)
                    {
                        existing.IsStatic |= incoming.IsStatic;
                        existing.IsTrusted |= incoming.IsTrusted;
                        existing.IsBootnode |= incoming.IsBootnode;
                        existing.MergeEnrStateFrom(incoming);
                        return existing;
                    }
                    incoming.IsStatic |= existing.IsStatic;
                    incoming.IsTrusted |= existing.IsTrusted;
                    incoming.IsBootnode |= existing.IsBootnode;
                    incoming.MergeEnrStateFrom(existing);
                    // The flag records a PING answered at this endpoint; a node that moved must be checked again.
                    if (incoming.DiscoveryAddress.Equals(existing.DiscoveryAddress))
                    {
                        incoming.ValidatedProtocol ??= existing.ValidatedProtocol;
                        DiscoveryLiveness.CarryProof(incoming, existing);
                    }
                }

                return incoming;
            }
        };

    private static (UInt128 Prefix, long ScopeId)? GetSubnet(Node node, IDiscoveryNodeExemptions exemptions)
    {
        IPAddress address = node.DiscoveryAddress.Address;
        // Static and bootnode exemptions stay flag-based so they keep applying to contacts already stored
        // in the table; trusted membership is looked up live so its revocation can be rechecked.
        // Trusted exemption matches by node ID only: a record reusing a trusted ID from another endpoint
        // still skips the quota, but the identity-keyed table holds at most one entry for that ID.
        if (node.IsStatic || node.IsBootnode || exemptions.IsExempt(node.Id)) return null;
        bool local = address.IsLoopbackOrPrivateOrLinkLocal;
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out int length);
        if (length == 4)
        {
            uint ip = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            return (((UInt128)0xffff << 32) | (local ? ip : ip & 0xffffff00u), 0);
        }

        UInt128 prefix = local
            ? BinaryPrimitives.ReadUInt128BigEndian(bytes)
            : ((UInt128)(BinaryPrimitives.ReadUInt64BigEndian(bytes) >> 16)) << 80;
        return (prefix, address.IsIPv6LinkLocal ? address.ScopeId : 0);
    }
}
