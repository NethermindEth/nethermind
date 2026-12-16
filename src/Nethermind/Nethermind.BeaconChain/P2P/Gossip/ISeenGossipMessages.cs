// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>The gossip messages that passed validation, so a copy under another message id is dropped without being checked again.</summary>
public interface ISeenGossipMessages
{
    bool IsSeen(in GossipMessageKey message);

    /// <returns><c>false</c> when the message is already marked, as by a concurrent handler of a copy.</returns>
    bool TryMarkSeen(in GossipMessageKey message);

    /// <summary>Unmarks a message that was not consumed after all, so a later copy is checked again.</summary>
    void Forget(in GossipMessageKey message);
}
