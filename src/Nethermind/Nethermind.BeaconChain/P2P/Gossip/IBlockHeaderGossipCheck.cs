// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>The <c>beacon_block</c> gossip rules that need beacon state, checked against what fork choice has published.</summary>
public interface IBlockHeaderGossipCheck
{
    /// <summary>Whether the block's later field rules may REJECT: its parent is validated and, for Gloas, its parent's payload is available (fulu and gloas/p2p-interface.md).</summary>
    bool CanRejectBlockFields(ForkedSignedBeaconBlock block);

    /// <summary>Whether the finalized checkpoint is known to be an ancestor of <paramref name="blockRoot"/>.</summary>
    bool HasFinalizedAncestor(Hash256 blockRoot);

    /// <summary>The phase0 p2p-interface.md <c>beacon_block</c> rules that need beacon state, for a Fulu block's header.</summary>
    BlockHeaderCheck CheckBlockHeader(BeaconBlockHeader header, Hash256 blockRoot, BlsSignature signature, BeaconBlockBody body);
}

/// <summary>The outcome of <see cref="IBlockHeaderGossipCheck.CheckBlockHeader"/>.</summary>
public enum BlockHeaderCheck
{
    Verified,
    Unverifiable,
    NotAboveParentSlot,
    NotFinalizedDescendant,
    UnexpectedProposer,
    InvalidSignature,
    InvalidTimestamp,
    ExcessiveCommitments,

    /// <summary>No rule was applied, so the verdict is left to the import pipeline.</summary>
    Unchecked,
}
