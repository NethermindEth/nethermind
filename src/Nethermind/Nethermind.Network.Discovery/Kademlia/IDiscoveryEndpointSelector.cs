// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Net;
using Nethermind.Network.Enr;

namespace Nethermind.Network.Discovery.Kademlia;

/// <summary>
/// Selects the endpoint a protocol's restore would seat from a signed record.
/// </summary>
/// <remarks>
/// Save and restore must agree on the seated endpoint or a restart silently drops the signed
/// record. Each protocol registers the selector that mirrors its own restore path, and the
/// persistence guard keeps the record form only when that selector chooses the seated endpoint.
/// </remarks>
public interface IDiscoveryEndpointSelector
{
    /// <summary>
    /// Selects the endpoint the protocol restore would seat from <paramref name="enr"/>.
    /// </summary>
    /// <param name="enr">The signed record to select from.</param>
    /// <param name="endpoint">The selected endpoint when one was chosen.</param>
    /// <returns><see langword="true"/> when an endpoint was selected; otherwise <see langword="false"/>.</returns>
    bool TrySelectEndpoint(NodeRecord enr, [NotNullWhen(true)] out IPEndPoint? endpoint);
}
