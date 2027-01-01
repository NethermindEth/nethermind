// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Network;

/// <summary>Looks up managed trusted nodes by identity for discovery subnet-limit exemptions.</summary>
public sealed class TrustedNodeExemptions : IDiscoveryNodeExemptions
{
    private readonly ITrustedNodesManager _trustedNodesManager;

    public TrustedNodeExemptions(ITrustedNodesManager trustedNodesManager)
    {
        _trustedNodesManager = trustedNodesManager;
        _trustedNodesManager.NodeRemoved += OnNodeRemoved;
    }

    /// <inheritdoc/>
    public bool IsExempt(PublicKey nodeId) => _trustedNodesManager.IsTrusted(nodeId);

    /// <inheritdoc/>
    public event EventHandler<PublicKey>? ExemptionRevoked;

    private void OnNodeRemoved(object? sender, NodeEventArgs e) => ExemptionRevoked?.Invoke(this, e.Node.Id);
}
