// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>
/// Adapts discv5 distance-based FINDNODE requests to the protocol-specific Kademlia routing table.
/// </summary>
public interface IKademliaAdapter : IKademliaMessageSender<PublicKey, Node>, IAsyncDisposable
{
    /// <summary>
    /// Gets known nodes at the requested log distances from the local node.
    /// </summary>
    /// <param name="distances">The requested XOR log distances.</param>
    /// <param name="excluding">An optional node to exclude from the result.</param>
    Node[] GetNodesAtDistances(IEnumerable<int> distances, Node? excluding = null);

    /// <summary>
    /// Queries <paramref name="receiver"/> for nodes advertising <paramref name="topic"/>.
    /// </summary>
    /// <param name="receiver">Node to query.</param>
    /// <param name="topic">The 32-byte discovery topic.</param>
    /// <param name="distances">Topic-table distances requested as auxiliary routing information.</param>
    /// <param name="token">Cancellation token for the request.</param>
    Task<Node[]?> FindTopicNodes(Node receiver, Hash256 topic, IEnumerable<int> distances, CancellationToken token);

    /// <summary>
    /// Gets validated auxiliary topic-service nodes learned for <paramref name="topic"/>.
    /// </summary>
    /// <param name="topic">The 32-byte discovery topic.</param>
    Node[] GetTopicServiceNodes(Hash256 topic);

    /// <summary>
    /// Registers the local node record as an advertiser for <paramref name="topic"/> with <paramref name="registrar"/>.
    /// </summary>
    /// <param name="registrar">Registrar node to receive the advertisement.</param>
    /// <param name="topic">The 32-byte discovery topic.</param>
    /// <param name="distances">Topic-table distances requested as auxiliary routing information.</param>
    /// <param name="ticket">Registrar-issued ticket from a previous attempt, or empty for the first attempt.</param>
    /// <param name="token">Cancellation token for the request.</param>
    Task<TopicRegistrationResult?> RegisterTopic(Node registrar, Hash256 topic, IEnumerable<int> distances, ReadOnlyMemory<byte> ticket, CancellationToken token);

    Task RunAsync(CancellationToken token);
}
