// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <inheritdoc/>
/// <remarks>Each cache keeps its <see cref="Capacity"/> most recently used messages; an evicted one only has a later copy checked again.</remarks>
public sealed class SeenGossipMessages : ISeenGossipMessages
{
    public const int Capacity = 2048;

    private readonly LruKeyCache<ValueHash256> _messages = new(Capacity, "beacon gossip seen messages");

    // Apart from _messages, so a flood of cheap distinct votes cannot evict the message ids of the other topics.
    private readonly LruKeyCache<ValueHash256> _payloadAttestations = new(Capacity, "beacon gossip seen payload attestation messages");
    private readonly LruKeyCache<ValueHash256> _attestations = new(Capacity, "beacon gossip seen attestation messages");

    /// <inheritdoc/>
    public bool IsSeen(in GossipMessageKey message) => CacheOf(message.TopicName).Get(message.Hash);

    /// <inheritdoc/>
    public bool TryMarkSeen(in GossipMessageKey message) => CacheOf(message.TopicName).Set(message.Hash);

    /// <inheritdoc/>
    public void Forget(in GossipMessageKey message) => CacheOf(message.TopicName).Delete(message.Hash);

    private LruKeyCache<ValueHash256> CacheOf(string topicName) => topicName switch
    {
        GossipTopics.PayloadAttestationMessage => _payloadAttestations,
        _ when GossipTopics.TryParseBeaconAttestationTopicName(topicName, out _) => _attestations,
        _ => _messages,
    };
}
