// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using Nethermind.Config;
using Nethermind.Core.Crypto;
using Nethermind.Network.Config;

namespace Nethermind.Network;

/// <summary>Exemption lookup for managed static/trusted nodes and config static peers.</summary>
/// <remarks>
/// Config static peers (<c>Network.StaticPeers</c>) are matched by node id so a routing-table entry built
/// from discovery stays exempt even though its <c>IsStatic</c> flag is unset and refresh merges ENR state only.
/// </remarks>
public sealed class ManagedNodeExemptions(
    IStaticNodesManager staticNodesManager,
    ITrustedNodesManager trustedNodesManager,
    INetworkConfig networkConfig) : IDiscoveryNodeExemptions
{
    // Mirror NodesLoader: only enode entries from config become static peers.
    // Parse ids from validated enode syntax without DNS so a transient DNS failure
    // cannot omit a configured static identity for the lifetime of the process.
    private readonly HashSet<PublicKey> _configStaticIds = ParseConfigStaticIds(networkConfig.StaticPeers);

    private static HashSet<PublicKey> ParseConfigStaticIds(string? staticPeers)
    {
        HashSet<PublicKey> ids = [];
        if (string.IsNullOrWhiteSpace(staticPeers))
        {
            return ids;
        }

        string[] entries = staticPeers.Split(",", StringSplitOptions.RemoveEmptyEntries);
        foreach (string entry in entries)
        {
            if (TryParseEnodeId(entry.Trim(), out PublicKey? nodeId) && nodeId is not null)
            {
                ids.Add(nodeId);
            }
        }

        return ids;
    }

    private static bool TryParseEnodeId(string nodeString, out PublicKey? nodeId)
    {
        nodeId = null;
        if (!Enode.IsEnode(nodeString, out Uri? parsed) || parsed is null)
        {
            return false;
        }

        if (parsed.Port == -1 || parsed.AbsolutePath is not "/" || parsed.Fragment.Length > 0)
        {
            return false;
        }

        if (parsed.Query.Length != 0)
        {
            const string prefix = "?discport=";
            if (!parsed.Query.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            if (!ushort.TryParse(parsed.Query[prefix.Length..],
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                return false;
            }
        }

        try
        {
            nodeId = new PublicKey(parsed.UserInfo);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public bool IsExempt(PublicKey nodeId)
        => _configStaticIds.Contains(nodeId)
            || staticNodesManager.ContainsNode(nodeId)
            || trustedNodesManager.ContainsNode(nodeId);
}
