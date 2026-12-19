// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Nethermind.Network.Enr;

namespace Nethermind.Stats.Model;

/// <summary>Selects a node's UDP discovery endpoint from an Ethereum Node Record.</summary>
/// <remarks>
/// Extraction reads only the record's address and port entries, never the identity key, so selection succeeds
/// for records whose key cannot be decompressed; key validation stays in the Node-building path. Both the discv4
/// persistence selector and <see cref="Node.TryFromDiscoveryEnr(NodeRecord, AddressFamily, out Node)"/> select
/// through this routine, keeping the discv4 save path congruent with the listener-ordered restore; callers that
/// order or filter families themselves (a preferred endpoint, the discv5 admission gate) are outside this congruence.
/// </remarks>
public static class DiscoveryEndpointSelection
{
    /// <summary>Tries the given address families in order and returns the first usable discovery endpoint.</summary>
    /// <param name="enr">The Ethereum Node Record to read.</param>
    /// <param name="addressFamilies">The address families to try, in listener-supported order.</param>
    /// <param name="endpoint">The first usable discovery endpoint when the record contains one.</param>
    /// <returns><see langword="true"/> when a usable discovery endpoint was selected; otherwise <see langword="false"/>.</returns>
    public static bool TrySelect(NodeRecord enr, Span<AddressFamily> addressFamilies, [NotNullWhen(true)] out IPEndPoint? endpoint)
    {
        for (int i = 0; i < addressFamilies.Length; i++)
        {
            if (enr.TryGetDiscoveryEndpoint(addressFamilies[i], out endpoint))
            {
                return true;
            }
        }

        endpoint = null;
        return false;
    }
}
