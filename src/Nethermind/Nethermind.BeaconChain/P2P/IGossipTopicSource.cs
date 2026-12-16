// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P;

/// <summary>Gives the pubsub topics to subscribe gossip on.</summary>
public interface IGossipTopicSource
{
    /// <exception cref="InvalidOperationException">The P2P host is not started.</exception>
    ITopic GetTopic(string topicId);
}
