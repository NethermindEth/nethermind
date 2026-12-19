// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Decodes and checks the messages of a gossip topic, for the one who joins it (<see cref="IGossipRouter.JoinTopic{T}"/>).</summary>
/// <remarks>Called from any thread and concurrently.</remarks>
/// <typeparam name="T">The type the topic carries.</typeparam>
public interface IGossipTopicHandler<T> where T : class
{
    /// <summary>The largest SSZ encoding of a <typeparamref name="T"/>; a larger message is rejected before it is decoded.</summary>
    int MaxSize { get; }

    /// <summary>Decodes the uncompressed SSZ <paramref name="payload"/>; a message it throws for is rejected.</summary>
    T Decode(byte[] payload);

    /// <summary>Runs every gossip rule of the topic on <paramref name="message"/> and, when it passes, consumes it.</summary>
    /// <returns>The verdict for the pubsub router and, for a message that is not accepted, why it was dropped.</returns>
    (MessageValidity Validity, GossipDropReason Reason) Check(T message);
}
