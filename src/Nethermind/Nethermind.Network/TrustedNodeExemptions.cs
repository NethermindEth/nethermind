// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;

namespace Nethermind.Network;

/// <summary>Looks up managed trusted nodes by identity for discovery subnet-limit exemptions.</summary>
public sealed class TrustedNodeExemptions(ITrustedNodesManager trustedNodesManager) : IDiscoveryNodeExemptions
{
    /// <inheritdoc/>
    public bool IsExempt(PublicKey nodeId) => trustedNodesManager.IsTrusted(nodeId);
}
