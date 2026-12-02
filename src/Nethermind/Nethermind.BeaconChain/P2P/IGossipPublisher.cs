// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.BeaconChain.P2P;

/// <summary>Publishes a gossip message on a topic, whether or not the node subscribes to it.</summary>
public interface IGossipPublisher
{
    /// <exception cref="InvalidOperationException">The P2P host is not started.</exception>
    void Publish(string topicId, byte[] data);
}
