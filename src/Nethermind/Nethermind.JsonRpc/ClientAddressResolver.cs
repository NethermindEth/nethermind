// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Primitives;

namespace Nethermind.JsonRpc;

/// <summary>Finds the client that limits per address apply to, looking past trusted reverse proxies.</summary>
/// <remarks>
/// For a peer that is a loopback address or in the trusted proxy networks, the client is the right-most
/// <c>X-Forwarded-For</c> address that is not itself a trusted proxy, so the proxy must append the address of its caller.
/// </remarks>
public sealed class ClientAddressResolver
{
    internal const int MaxForwardedForLength = 512;

    private readonly TrustedCidr[] _trustedProxies;

    internal ClientAddressResolver(TrustedCidr[] trustedProxies) => _trustedProxies = trustedProxies;

    /// <param name="forwarded"><see langword="true"/> when the client address comes from <paramref name="forwardedFor"/>.</param>
    /// <returns>The client address, or <paramref name="peer"/> when the header gives no usable client.</returns>
    internal IPAddress Resolve(IPAddress peer, StringValues forwardedFor, out bool forwarded)
    {
        forwarded = false;
        bool loopback = IsLoopback(peer);
        if (!loopback && !IsInTrustedNetworks(peer))
        {
            return peer;
        }

        IPAddress? client = GetForwardedClient(forwardedFor, loopback);
        if (client is null || IsLoopback(client))
        {
            return peer;
        }

        forwarded = true;
        return client;
    }

    private IPAddress? GetForwardedClient(StringValues forwardedFor, bool skipLoopback)
    {
        int remaining = MaxForwardedForLength;
        for (int i = forwardedFor.Count - 1; i >= 0 && remaining > 0; i--)
        {
            if (i < forwardedFor.Count - 1 && --remaining == 0)
            {
                break;
            }

            ReadOnlySpan<char> value = forwardedFor[i];
            if (value.Length > remaining)
            {
                value = value[^remaining..];
                int firstSeparator = value.IndexOf(',');
                value = firstSeparator < 0 ? [] : value[(firstSeparator + 1)..];
                remaining = 0;
            }
            else
            {
                remaining -= value.Length;
            }

            while (!value.IsEmpty)
            {
                int separator = value.LastIndexOf(',');
                ReadOnlySpan<char> entry = value[(separator + 1)..].Trim();
                value = separator < 0 ? [] : value[..separator];
                if (!TryParseForwardedAddress(entry, out IPAddress? address))
                {
                    return null;
                }

                if (IsInTrustedNetworks(address))
                {
                    skipLoopback = skipLoopback && IsLoopback(address);
                    continue;
                }

                if (!skipLoopback || !IsLoopback(address))
                {
                    return address;
                }
            }
        }

        return null;
    }

    private static bool TryParseForwardedAddress(ReadOnlySpan<char> entry, [NotNullWhen(true)] out IPAddress? address)
    {
        address = null;
        if (!entry.StartsWith('[') && IPAddress.TryParse(entry, out address))
        {
            return true;
        }

        if (IPEndPoint.TryParse(entry, out IPEndPoint? endPoint))
        {
            address = endPoint.Address;
            return true;
        }

        return false;
    }

    private bool IsInTrustedNetworks(IPAddress address)
    {
        TrustedCidr[] networks = _trustedProxies;
        for (int i = 0; i < networks.Length; i++)
        {
            if (networks[i].Contains(address)) return true;
        }

        return false;
    }

    private static bool IsLoopback(IPAddress address)
    {
        if (!address.IsIPv4MappedToIPv6) return IPAddress.IsLoopback(address);

        Span<byte> bytes = stackalloc byte[16];
        return address.TryWriteBytes(bytes, out _) && bytes[12] == 127;
    }

    [SkipLocalsInit]
    internal static UInt128 GetAddressKey(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            bytes[..10].Clear();
            bytes[10] = 0xFF;
            bytes[11] = 0xFF;
            address.TryWriteBytes(bytes[12..], out _);
        }
        else
        {
            address.TryWriteBytes(bytes, out _);
            if (!address.IsIPv4MappedToIPv6)
            {
                bytes[8..].Clear();
            }
        }

        return BinaryPrimitives.ReadUInt128BigEndian(bytes);
    }
}
