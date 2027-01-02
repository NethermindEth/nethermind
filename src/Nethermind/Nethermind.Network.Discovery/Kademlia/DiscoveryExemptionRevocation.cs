// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Kademlia;

/// <summary>Rechecks a routing-table contact when its subnet exemption is revoked.</summary>
internal sealed class DiscoveryExemptionRevocation : IDisposable
{
    private readonly IDiscoveryNodeExemptions _exemptions;
    private readonly IKeyOperator<PublicKey, Node, ValueHash256> _keyOperator;
    private readonly IHealthRoutingTable<Node, ValueHash256> _table;
    private readonly ILogger _logger;

    public DiscoveryExemptionRevocation(
        IDiscoveryNodeExemptions exemptions,
        IKeyOperator<PublicKey, Node, ValueHash256> keyOperator,
        IHealthRoutingTable<Node, ValueHash256> table,
        ILogManager logManager)
    {
        _exemptions = exemptions;
        _keyOperator = keyOperator;
        _table = table;
        _logger = logManager.GetClassLogger<DiscoveryExemptionRevocation>();
        _exemptions.ExemptionRevoked += OnExemptionRevoked;
    }

    public void Dispose() => _exemptions.ExemptionRevoked -= OnExemptionRevoked;

    private void OnExemptionRevoked(object? sender, PublicKey nodeId)
    {
        try
        {
            _table.Recheck(_keyOperator.GetKeyHash(nodeId));
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error("Failed to recheck routing table after discovery exemption revocation.", e);
        }
    }
}
