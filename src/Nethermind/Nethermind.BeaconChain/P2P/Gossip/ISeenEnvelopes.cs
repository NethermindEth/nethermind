// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>The (block root, builder index) pairs of the execution payload envelopes that passed every gossip check.</summary>
public interface ISeenEnvelopes
{
    /// <summary>Whether a valid envelope from <paramref name="builderIndex"/> has been seen for the block <paramref name="blockRoot"/>.</summary>
    bool IsSeen(Hash256 blockRoot, ulong builderIndex);

    /// <summary>Records that an envelope for <paramref name="blockRoot"/> from <paramref name="builderIndex"/> passed every gossip check, its signature included.</summary>
    /// <remarks>The spec IGNOREs later envelopes for the pair only once a valid one is seen, so an unverified envelope must never mark it.</remarks>
    /// <returns>Whether the pair was not marked yet, so this envelope is the first valid one for it.</returns>
    bool MarkSeen(Hash256 blockRoot, ulong builderIndex);
}
