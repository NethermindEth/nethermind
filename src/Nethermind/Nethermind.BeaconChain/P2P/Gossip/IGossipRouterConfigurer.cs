// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Adjusts the gossipsub router of <see cref="BeaconP2P"/> before it starts.</summary>
public interface IGossipRouterConfigurer
{
    /// <param name="token">Cancelled when the host stops.</param>
    void Configure(PubsubRouter router, PubsubSettings settings, CancellationToken token);

    /// <summary>Gets, and subscribes to, a topic of the configured router.</summary>
    ITopic GetTopic(PubsubRouter router, string topicId);
}

/// <summary>Leaves the gossipsub router as <see cref="BeaconP2P"/> configured it.</summary>
public sealed class NoGossipRouterConfigurer : IGossipRouterConfigurer
{
    public static readonly NoGossipRouterConfigurer Instance = new();

    private NoGossipRouterConfigurer() { }

    public void Configure(PubsubRouter router, PubsubSettings settings, CancellationToken token) { }

    public ITopic GetTopic(PubsubRouter router, string topicId) => router.GetTopic(topicId);
}
