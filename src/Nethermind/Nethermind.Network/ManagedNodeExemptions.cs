// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Config;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Network.Config;

namespace Nethermind.Network;

/// <summary>Exemption lookup for managed static/trusted nodes and config static peers.</summary>
/// <remarks>
/// Config static peers (<c>Network.StaticPeers</c>) are matched by node id so a routing-table entry built
/// from discovery stays exempt even though its <c>IsStatic</c> flag is unset and refresh merges ENR state only.
/// </remarks>
public sealed class ManagedNodeExemptions : IDiscoveryNodeExemptions
{
    private readonly IStaticNodesManager _staticNodesManager;
    private readonly ITrustedNodesManager _trustedNodesManager;
    private readonly HashSet<PublicKey> _configStaticIds;

    public ManagedNodeExemptions(
        IStaticNodesManager staticNodesManager,
        ITrustedNodesManager trustedNodesManager,
        INetworkConfig networkConfig,
        ILogManager logManager)
    {
        _staticNodesManager = staticNodesManager;
        _trustedNodesManager = trustedNodesManager;
        ILogger logger = logManager.GetClassLogger<ManagedNodeExemptions>();
        // Mirror NodesLoader: only enode entries from config become static peers.
        // Parse ids from validated enode syntax without DNS so a transient DNS failure
        // cannot omit a configured static identity for the lifetime of the process.
        _configStaticIds = ParseConfigStaticIds(networkConfig.StaticPeers, logger);
    }

    private static HashSet<PublicKey> ParseConfigStaticIds(string? staticPeers, ILogger logger)
    {
        HashSet<PublicKey> ids = [];
        foreach (NetworkNode node in NetworkNode.ParseNodes(staticPeers, logger))
        {
            if (node.IsEnode)
            {
                ids.Add(node.NodeId);
            }
        }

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
            || _staticNodesManager.ContainsNode(nodeId)
            || _trustedNodesManager.ContainsNode(nodeId);
}
