// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv4.Kademlia;

/// <summary>
/// Decides whether a signed record advertises the endpoint the discv4 restore would seat.
/// </summary>
/// <remarks>
/// Mirrors the discv4 restore: listener-supported families in order, with no routability
/// filtering, so the record form is kept only when that first choice is the seated endpoint.
/// </remarks>
public sealed class Discv4DiscoveryEndpointSelector(NetworkListenerState listenerState) : IDiscoveryEndpointSelector
{
    private readonly NetworkListenerState _listenerState = listenerState;

    /// <inheritdoc/>
    /// <remarks>
    /// Comparison is scope-insensitive: the socket carries an IPv6 scope for a link-local source while
    /// a record never does, so <see cref="IPEndPoint.Equals"/> would reject the seated endpoint.
    /// </remarks>
    public bool AdvertisesSeatedEndpoint(NodeRecord enr, IPEndPoint seatedEndpoint)
    {
        IPAddress localIp = _listenerState.DiscoveryAddress ?? _listenerState.PreferredAddress;
        Span<AddressFamily> addressFamilies = stackalloc AddressFamily[2];
        int count = DiscoveryAddressSupport.GetSupportedFamilies(localIp, preferredEndpoint: null, addressFamilies);
        return DiscoveryEndpointSelection.TrySelect(enr, addressFamilies[..count], out IPEndPoint? selected) &&
               selected.Port == seatedEndpoint.Port &&
               KademliaAdapterBase.HasSameAddressBytes(selected.Address, seatedEndpoint.Address);
    }
}
