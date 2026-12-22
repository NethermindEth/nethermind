// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Nethermind.Core.Crypto;

namespace Nethermind.Network.Discovery.Discv5;

/// <summary>A service advertised and searched for by the discv5 node source.</summary>
public sealed record DiscoveryTopic(Hash256 Id)
{
    /// <summary>Derives the eth protocol topic using go-ethereum's chain-specific service name.</summary>
    public static DiscoveryTopic Eth(ulong chainId, Hash256 genesisHash)
    {
        ArgumentNullException.ThrowIfNull(genesisHash);
        string name = FormattableString.Invariant($"eth/{chainId}/{genesisHash}");
        return new(new Hash256(SHA256.HashData(Encoding.UTF8.GetBytes(name))));
    }
}
