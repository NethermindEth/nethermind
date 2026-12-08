// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Net;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>
/// Selects the endpoint the discv5 restore would seat from a signed record.
/// </summary>
/// <remarks>
/// Selection delegates to <see cref="KademliaAdapter.TryGetAcceptableDiscoveryEndpoint"/>, the same
/// routine the discv5 restore runs, so save and restore share one code path. Congruence is live:
/// the listener address is read from <see cref="NetworkListenerState"/> on every call, and the
/// admission flag follows the same external-IP rule the app applies at restore time.
/// </remarks>
public sealed class Discv5DiscoveryEndpointSelector(NetworkListenerState listenerState, bool allowNonRoutable) : IDiscoveryEndpointSelector
{
    private readonly NetworkListenerState _listenerState = listenerState;
    private readonly bool _allowNonRoutable = allowNonRoutable;

    /// <inheritdoc/>
    public bool TrySelectEndpoint(NodeRecord enr, [NotNullWhen(true)] out IPEndPoint? endpoint)
    {
        IPAddress localIp = _listenerState.DiscoveryAddress ?? _listenerState.PreferredAddress;
        return KademliaAdapter.TryGetAcceptableDiscoveryEndpoint(enr, _allowNonRoutable, localIp, preferredEndpoint: null, out endpoint);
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
