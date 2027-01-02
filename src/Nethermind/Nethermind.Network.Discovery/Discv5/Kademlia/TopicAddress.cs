// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Nethermind.Network.Enr;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

internal static class TopicAddress
{
    internal static IPAddress Normalize(IPAddress address) => address.NormalizeMappedIPv4();

    internal static bool IsLan(IPAddress address) => address.IsLoopbackOrPrivateOrLinkLocal;

    internal static bool MatchesSource(NodeRecord record, IPAddress source)
    {
        source = Normalize(source);
        bool v4 = source.AddressFamily == AddressFamily.InterNetwork;
        IPAddress? advertised = record.GetObj<IPAddress>(v4 ? EnrContentKey.Ip : EnrContentKey.Ip6);
        IPAddress? other = record.GetObj<IPAddress>(v4 ? EnrContentKey.Ip6 : EnrContentKey.Ip);
        return advertised is not null && KademliaAdapter.HasSameAddressBytes(Normalize(advertised), source) &&
               (other is null || DiscoveryV5App.IsDiscoveryAddressRoutable(Normalize(other)));
    }

    internal static bool CanRelay(NodeRecord record, IPAddress requester) =>
        Endpoint(record) is { } address && CanRelay(address, requester);

    internal static bool CanRelay(IPAddress address, IPAddress requester) =>
        DiscoveryV5App.IsDiscoveryAddressAcceptable(Normalize(address), PeerAddressPolicy.GetPermissions(requester)) &&
        (!IPAddress.IsLoopback(address) || IPAddress.IsLoopback(requester));

    internal static IPAddress? Endpoint(NodeRecord record)
    {
        IPAddress? v4 = record.GetObj<IPAddress>(EnrContentKey.Ip)?.NormalizeMappedIPv4();
        IPAddress? v6 = record.GetObj<IPAddress>(EnrContentKey.Ip6)?.NormalizeMappedIPv4();
        if (v4 is { IsMulticast: true }) v4 = null;
        if (v6 is { IsMulticast: true }) v6 = null;
        return Rank(v4) >= Rank(v6) ? v4 : v6;
    }

    // TopDisc uses /24 for both address families. LAN nodes do not occupy a prefix slot.
    internal static int? Prefix(NodeRecord record)
    {
        if (Endpoint(record) is not { } address || IsLan(address)) return null;
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        int prefix = (int)(BinaryPrimitives.ReadUInt32BigEndian(bytes) >> 8);
        return address.AddressFamily == AddressFamily.InterNetwork ? prefix : prefix | (1 << 24);
    }

    private static int Rank(IPAddress? address)
    {
        if (address is null) return -1;
        if (address.IsWildcardOrNone) return 0;
        if (IPAddress.IsLoopback(address)) return 1;
        if (!IsLan(address)) return 4;
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        return address.IsIPv6LinkLocal || (address.AddressFamily == AddressFamily.InterNetwork && bytes[0] == 169 && bytes[1] == 254) ? 2 : 3;
    }
}
