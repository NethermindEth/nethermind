// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Decodes, checks and consumes the messages of a topic added by <see cref="IGossipRouter.AddTopic"/>.</summary>
public interface IGossipTopicHandler
{
    /// <summary>The most bytes a message of the topic decompresses to; a larger one is rejected before it reaches <see cref="Handle"/>.</summary>
    int MaxMessageSize { get; }

    /// <summary>Runs every gossip rule of the topic on a message and, when it passes, consumes it.</summary>
    /// <remarks>Called concurrently. An exception is taken as a local fault, never the sender's, so a malformed message must be returned as rejected.</remarks>
    /// <param name="payload">The decompressed message, not a copy of one that passed recently.</param>
    /// <returns>The verdict, given to the pubsub router at once, and why a message that is not <see cref="MessageValidity.Accepted"/> was dropped.</returns>
    (MessageValidity Validity, GossipDropReason Reason) Handle(ReadOnlySpan<byte> payload);
}
