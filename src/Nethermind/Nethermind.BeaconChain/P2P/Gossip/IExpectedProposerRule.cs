// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>fulu/p2p-interface.md: a block header's proposer is the expected one for its slot in the shuffling of its branch.</summary>
public interface IExpectedProposerRule
{
    /// <summary>The lookahead the rule answers from; a newly published one can answer a header that could not be verified before.</summary>
    ProposerLookaheadSnapshot? Current { get; }

    /// <param name="nodes">The published fork-choice nodes by root, or <c>null</c> before a snapshot is published.</param>
    /// <param name="parent">The header's parent among <paramref name="nodes"/>, or <c>null</c> when it is not among them.</param>
    ExpectedProposer Check(IReadOnlyDictionary<Hash256, ForkChoiceSnapshotNode>? nodes, ForkChoiceSnapshotNode? parent, BeaconBlockHeader header);
}

/// <summary>The outcome of <see cref="IExpectedProposerRule.Check"/>.</summary>
public enum ExpectedProposer
{
    Expected,
    Unexpected,
    Unverifiable,

    /// <summary>No expected-proposer rule was applied.</summary>
    Unchecked,
}
