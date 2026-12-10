// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv4.Kademlia;

/// <summary>
/// Selects the endpoint the discv4 restore would seat from a signed record.
/// </summary>
/// <remarks>
/// Mirrors the discv4 restore: listener-supported families in order, with no routability
/// filtering, so the guard stays congruent with the filterless restore.
/// </remarks>
public sealed class Discv4DiscoveryEndpointSelector(NetworkListenerState listenerState) : IDiscoveryEndpointSelector
{
    private readonly NetworkListenerState _listenerState = listenerState;

    /// <inheritdoc/>
    public bool TrySelectEndpoint(NodeRecord enr, [NotNullWhen(true)] out IPEndPoint? endpoint)
    {
        IPAddress localIp = _listenerState.DiscoveryAddress ?? _listenerState.PreferredAddress;
        Span<AddressFamily> addressFamilies = stackalloc AddressFamily[2];
        int count = DiscoveryAddressSupport.GetSupportedFamilies(localIp, preferredEndpoint: null, addressFamilies);
        return DiscoveryEndpointSelection.TrySelect(enr, addressFamilies[..count], out endpoint);
    }
}
