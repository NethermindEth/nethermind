// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Libp2p.Core;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Decodes the messages of one gossip topic, checks the rules of the topic that need no beacon state and hands them to the <see cref="IGossipConsumer"/>.</summary>
/// <remarks>
/// Proposer signature and shuffling, parent-block checks and the aggregator's selection proof and signatures need the head state
/// and run in the import pipeline behind the <see cref="IGossipConsumer"/>.
/// </remarks>
/// <typeparam name="T">The decoded message.</typeparam>
public interface IGossipMessageHandler<T> where T : class
{
    /// <summary>The most bytes the decompressed message may take.</summary>
    int MaxSize { get; }

    /// <summary>Decodes the SSZ <paramref name="payload"/> that arrived on the topic <paramref name="topic"/>.</summary>
    /// <param name="topic">The topic name, without its fork digest, such as <c>beacon_attestation_5</c>.</param>
    /// <exception cref="Exception">The payload is not a valid message; the router rejects it.</exception>
    T Decode(ReadOnlySpan<byte> payload, string topic);

    /// <summary>Checks <paramref name="message"/>.</summary>
    /// <param name="source">The authenticated delivering peer, or <see langword="null"/> for a local call.</param>
    /// <returns><see langword="null"/> when it passes and its verdict is the consumer's to give.</returns>
    GossipCheck? Check(T message, PeerId? source);

    /// <summary>Hands <paramref name="message"/>, which passed <see cref="Check"/>, to the <see cref="IGossipConsumer"/>.</summary>
    /// <returns><see langword="false"/> when the consumer refuses it for local load.</returns>
    bool Handle(T message, GossipVerdict verdict);
}
