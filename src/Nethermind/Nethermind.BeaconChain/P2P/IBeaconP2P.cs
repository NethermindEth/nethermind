// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Libp2p.Core;

namespace Nethermind.BeaconChain.P2P;

/// <summary>The beacon chain's libp2p host: its lifecycle, and gossip once it has started.</summary>
public interface IBeaconP2P : IGossipPublisher, IGossipTopicSource
{
    /// <summary>The peer id this node listens under, or <c>null</c> until the host has started.</summary>
    PeerId? LocalPeerId { get; }

    /// <summary>Starts listening and the pubsub router.</summary>
    /// <param name="token">Must stay uncancelled for the host lifetime, including the pubsub heartbeat.</param>
    Task StartAsync(CancellationToken token);
}
