// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>Advertises and discovers services by their 32-byte TopDisc identifiers.</summary>
/// <remarks>Stopping the discovery app cancels outstanding operations.</remarks>
public interface ITopicDiscoveryService
{
    /// <summary>Maintains registrations for the topic until cancellation.</summary>
    Task AdvertiseAsync(Hash256 topic, CancellationToken token);

    /// <summary>Streams distinct advertisers across lookup passes until the caller stops reading.</summary>
    IAsyncEnumerable<Node> DiscoverAsync(Hash256 topic, CancellationToken token);
}
