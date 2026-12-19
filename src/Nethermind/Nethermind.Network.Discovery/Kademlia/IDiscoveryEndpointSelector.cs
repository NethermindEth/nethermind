// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Nethermind.Network.Enr;

namespace Nethermind.Network.Discovery.Kademlia;

/// <summary>
/// Decides whether a signed record advertises a seated endpoint in a form a protocol's persistence can keep.
/// </summary>
/// <remarks>
/// Save and restore must agree on a usable restart seed. Each protocol registers the predicate matching its own
/// persistence: the discv4 selector requires its restore's family-ordered choice to be the seated endpoint, while
/// the discv5 selector accepts any acceptable advertised endpoint so a signed record is kept as an ENR, because
/// the light-client ENR-only store drops enode rows and discv5 restore can use any acceptable advertised family.
/// </remarks>
public interface IDiscoveryEndpointSelector
{
    /// <summary>
    /// Returns whether <paramref name="enr"/> should be persisted in record form for a node seated at <paramref name="seatedEndpoint"/>.
    /// </summary>
    /// <param name="enr">The signed record to test.</param>
    /// <param name="seatedEndpoint">The discovery endpoint the routing table seated.</param>
    /// <returns><see langword="true"/> when the record form may be persisted; otherwise <see langword="false"/>.</returns>
    bool AdvertisesSeatedEndpoint(NodeRecord enr, IPEndPoint seatedEndpoint);
}
