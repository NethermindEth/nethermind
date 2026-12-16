// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P;

/// <summary>The beacon chain's libp2p host: its lifecycle, and gossip once it has started.</summary>
public interface IBeaconP2P
{
    /// <summary>The peer id this node listens under, or <c>null</c> until the host has started.</summary>
    PeerId? LocalPeerId { get; }

    /// <summary>Starts listening and the pubsub router.</summary>
    /// <param name="token">Must stay uncancelled for the host lifetime, including the pubsub heartbeat.</param>
    Task StartAsync(CancellationToken token);

    /// <summary>Gets (and subscribes) the pubsub topic.</summary>
    /// <exception cref="InvalidOperationException">The host is not started.</exception>
    ITopic GetTopic(string topicId);

    /// <summary>Publishes a gossip message on a topic, whether or not the node subscribes to it.</summary>
    /// <exception cref="InvalidOperationException">The host is not started.</exception>
    void Publish(string topicId, byte[] data);
}
