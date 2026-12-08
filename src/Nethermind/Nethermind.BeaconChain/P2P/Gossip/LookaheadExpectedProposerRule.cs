// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Answers the expected proposer from the published proposer lookahead.</summary>
/// <remarks>
/// The published lookahead answers only for a branch whose latest block before the lookahead's first slot is its
/// dependent root. Any other branch, or a slot outside the lookahead, cannot be verified immediately, which the spec
/// turns into an IGNORE.
/// </remarks>
public sealed class LookaheadExpectedProposerRule(ProposerLookaheadHolder proposerLookahead) : IExpectedProposerRule
{
    public ProposerLookaheadSnapshot? Current => proposerLookahead.Current;

    public ExpectedProposer Check(IReadOnlyDictionary<Hash256, ForkChoiceSnapshotNode>? nodes, ForkChoiceSnapshotNode? parent, BeaconBlockHeader header)
    {
        if (nodes is null || parent is null || proposerLookahead.Current is not { } lookahead || !lookahead.TryGetProposer(header.Slot, out ulong expected))
        {
            return ExpectedProposer.Unverifiable;
        }

        Hash256 dependentRoot = parent.Root;
        while (parent.Slot >= lookahead.StartSlot && parent.ParentRoot is { } parentRoot
            && nodes.TryGetValue(parentRoot, out parent))
        {
            dependentRoot = parent.Root;
        }

        if (dependentRoot != lookahead.DependentRoot)
        {
            return ExpectedProposer.Unverifiable;
        }

        return expected == header.ProposerIndex ? ExpectedProposer.Expected : ExpectedProposer.Unexpected;
    }
}
