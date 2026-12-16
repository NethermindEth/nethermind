// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>
/// Decides whether a signed record advertises an acceptable seated endpoint under the discv5 restore's rules.
/// </summary>
/// <remarks>
/// Checked through <see cref="KademliaAdapter.TryGetAcceptableDiscoveryEndpoint"/>, the same routine the discv5
/// restore runs, with the seated endpoint's family preferred so a dual-stack record that advertises the seated
/// endpoint keeps its signed form even when the restore would choose another family first. Congruence is live:
/// the listener address is read from <see cref="NetworkListenerState"/> on every call, and the admission flag
/// follows the same external-IP rule the app applies at restore time.
/// </remarks>
public sealed class Discv5DiscoveryEndpointSelector(NetworkListenerState listenerState, bool allowNonRoutable) : IDiscoveryEndpointSelector
{
    private readonly NetworkListenerState _listenerState = listenerState;
    private readonly bool _allowNonRoutable = allowNonRoutable;

    /// <inheritdoc/>
    /// <remarks>
    /// Comparison is scope-insensitive: the socket carries an IPv6 scope for a link-local source while
    /// a record never does, so <see cref="IPEndPoint.Equals"/> would reject the seated endpoint.
    /// </remarks>
    public bool AdvertisesSeatedEndpoint(NodeRecord enr, IPEndPoint seatedEndpoint)
    {
        IPAddress localIp = _listenerState.DiscoveryAddress ?? _listenerState.PreferredAddress;
        return KademliaAdapter.TryGetAcceptableDiscoveryEndpoint(
                   enr,
                   _allowNonRoutable,
                   localIp,
                   preferredEndpoint: seatedEndpoint,
                   out IPEndPoint? advertised) &&
               advertised.Port == seatedEndpoint.Port &&
               KademliaAdapterBase.HasSameAddressBytes(advertised.Address, seatedEndpoint.Address);
    }

    /// <summary>
    /// Returns whether records with non-routable endpoints are admissible for a node advertising <paramref name="externalIp"/>.
    /// </summary>
    /// <remarks>
    /// Single source for the admission flag the discv5 restore and its persistence selector apply:
    /// only a node behind NAT or on a local network accepts such records, matching the bootnode rule.
    /// </remarks>
    /// <param name="externalIp">The address the local node advertises.</param>
    /// <returns><see langword="true"/> when non-routable endpoints are admissible.</returns>
    public static bool ShouldAcceptNonRoutableEnrs(IPAddress externalIp) =>
        !IPAddress.Any.Equals(externalIp)
        && !IPAddress.IPv6Any.Equals(externalIp)
        && !IPAddress.None.Equals(externalIp)
        && externalIp.IsLoopbackOrPrivateOrLinkLocal;
}
