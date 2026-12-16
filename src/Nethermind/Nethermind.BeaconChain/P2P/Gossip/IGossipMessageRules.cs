// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>What differs between gossip message types for <see cref="GossipRouter"/>.</summary>
public interface IGossipMessageRules<T> where T : class
{
    /// <summary>The most bytes a message may decompress to.</summary>
    int MaxSize { get; }

    /// <param name="topicName">The canonical name of the topic the message arrived on, without its fork digest.</param>
    /// <remarks>A message this throws on is rejected as malformed.</remarks>
    T Decode(string topicName, ReadOnlySpan<byte> payload);

    /// <returns><c>null</c> when the message passes and its event's subscriber gives the verdict.</returns>
    Verdict? Validate(T message);

    /// <summary>Undoes what <see cref="Validate"/> claimed for a message that is then not consumed.</summary>
    void ReleaseClaim(T message);
}
