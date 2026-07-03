// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>
/// Provides standardized discv5 TopDisc advertisement and lookup operations for arbitrary 32-byte topics.
/// </summary>
public interface ITopicDiscoveryService
{
    /// <summary>
    /// Runs one advertisement placement cycle for <paramref name="topic"/>.
    /// </summary>
    /// <param name="topic">The 32-byte service or topic identifier to advertise.</param>
    /// <param name="token">Cancellation token for network registration requests.</param>
    /// <returns>The number of active and pending registrar placements after the cycle.</returns>
    Task<TopicDiscoveryAdvertisementResult> AdvertiseAsync(Hash256 topic, CancellationToken token);

    /// <summary>
    /// Searches TopDisc registrars for advertisers of <paramref name="topic"/>.
    /// </summary>
    /// <param name="topic">The 32-byte service or topic identifier to search for.</param>
    /// <param name="targetAdvertiserCount">The desired number of distinct advertisers to return.</param>
    /// <param name="token">Cancellation token for network lookup requests.</param>
    /// <returns>Distinct advertiser nodes returned by queried registrars.</returns>
    Task<Node[]> DiscoverAsync(Hash256 topic, int targetAdvertiserCount, CancellationToken token);
}
