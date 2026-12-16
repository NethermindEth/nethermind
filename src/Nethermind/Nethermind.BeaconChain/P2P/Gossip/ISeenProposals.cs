// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>The (slot, proposer) pairs that already have a block with a valid proposer signature.</summary>
public interface ISeenProposals
{
    /// <summary>Whether a block with a valid proposer signature has been seen for <paramref name="slot"/> and <paramref name="proposerIndex"/>.</summary>
    bool IsProposalSeen(ulong slot, ulong proposerIndex);

    /// <summary>Records that a block for <paramref name="slot"/> by <paramref name="proposerIndex"/> passed its proposer signature check.</summary>
    /// <remarks>The spec IGNOREs later blocks for the pair only once one with a valid signature is seen, so a forged block must never mark it.</remarks>
    void MarkProposalSeen(ulong slot, ulong proposerIndex);
}
