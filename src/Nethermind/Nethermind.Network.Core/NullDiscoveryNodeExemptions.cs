// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using Nethermind.Core.Crypto;

namespace Nethermind.Network;

/// <summary>Exemptions for hosts without managed static/trusted nodes; nothing is exempt.</summary>
public sealed class NullDiscoveryNodeExemptions : IDiscoveryNodeExemptions
{
    /// <summary>The shared instance; the lookup holds no state.</summary>
    public static readonly NullDiscoveryNodeExemptions Instance = new();

    private NullDiscoveryNodeExemptions()
    {
    }

    /// <inheritdoc/>
    public bool IsExempt(PublicKey nodeId) => false;
}
