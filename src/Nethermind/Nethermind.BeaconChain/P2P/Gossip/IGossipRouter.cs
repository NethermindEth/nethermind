// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>
/// The eth2 gossip topics other than the data column ones: checks each message, hands those that pass to the <see cref="IGossipConsumer"/>, and ignores
/// later copies of the messages <see cref="IGossipSeen"/> records.
/// </summary>
public interface IGossipRouter
{
    /// <summary>Subscribes all gossip topics for <paramref name="forkDigest"/>, the Gloas-only ones too when it is a Gloas digest; does nothing when they are already subscribed.</summary>
    /// <remarks>Several digests are subscribed at once around a fork digest change (see <see cref="GossipTopics.DigestsAround"/>).</remarks>
    /// <exception cref="InvalidOperationException">The P2P host is not started.</exception>
    void SubscribeDigest(ForkDigest forkDigest);

    /// <summary>Unsubscribes the gossip topics of <paramref name="forkDigest"/>; does nothing when none are subscribed.</summary>
    void UnsubscribeDigest(ForkDigest forkDigest);

    /// <summary>Joins the topic <paramref name="name"/> on every subscribed pre-Gloas digest; does nothing where it is already joined.</summary>
    /// <remarks>Digests subscribed later join it too.</remarks>
    void JoinTopic(string name);

    /// <summary>Leaves the topic <paramref name="name"/> on every digest; does nothing when it is not joined.</summary>
    void LeaveTopic(string name);

    /// <summary>Validates a raw message on the topic <paramref name="name"/> of a Fulu or Gloas digest and, when it passes, hands it to the <see cref="IGossipConsumer"/>.</summary>
    /// <param name="verdict">The message's pending verdict, handed off with a message given to the consumer or held for the next slot.</param>
    /// <param name="source">The authenticated delivering peer; direct local calls share the null-source budget.</param>
    /// <returns>
    /// <see cref="MessageValidity.Rejected"/> or <see cref="MessageValidity.Ignored"/>. A message given to the consumer is
    /// <see cref="MessageValidity.Ignored"/> too: its signature and state checks run later, and its verdict is the consumer's to give.
    /// </returns>
    MessageValidity Handle(string name, bool gloasTopic, ReadOnlySpan<byte> message, GossipVerdict verdict, PeerId? source);

    /// <summary>Counts a message on the topic <paramref name="name"/> dropped before it reached the consumer.</summary>
    void Drop(string name, GossipDropReason reason);

    /// <summary>Hands the consumer the held next-slot messages whose slot has started.</summary>
    /// <remarks>Runs before every handled message and on each slot tick, so a held message does not wait for later traffic.</remarks>
    void ReleaseDueMessages();
}
