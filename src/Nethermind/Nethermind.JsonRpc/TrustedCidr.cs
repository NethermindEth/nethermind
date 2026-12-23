// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Nethermind.JsonRpc;

internal readonly struct TrustedCidr
{
    private readonly uint _network;
    private readonly uint _mask;

    private TrustedCidr(uint network, uint mask)
    {
        _network = network & mask;
        _mask = mask;
    }

    public bool Contains(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out int written)) return false;

        int offset = written == 4 ? 0 : address.IsIPv4MappedToIPv6 ? 12 : -1;
        return offset >= 0 && (BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]) & _mask) == _network;
    }

    public static bool TryParse(string cidr, out TrustedCidr network)
    {
        network = default;
        int slash = cidr.IndexOf('/');
        if (slash < 1 || slash == cidr.Length - 1) return false;

        if (!IPAddress.TryParse(cidr.AsSpan(0, slash), out IPAddress? addr)) return false;
        if (addr.AddressFamily != AddressFamily.InterNetwork) return false;
        if (!int.TryParse(cidr.AsSpan(slash + 1), out int prefix) || prefix < 0 || prefix > 32) return false;

        Span<byte> bytes = stackalloc byte[4];
        if (!addr.TryWriteBytes(bytes, out _)) return false;
        uint ip = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        uint mask = prefix == 0 ? 0u : ~0u << (32 - prefix);
        network = new TrustedCidr(ip, mask);
        return true;
    }
}
