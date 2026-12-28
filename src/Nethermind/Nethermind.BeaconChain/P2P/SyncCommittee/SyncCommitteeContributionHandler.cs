// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Types;
using Nethermind.Libp2p.Core;

namespace Nethermind.BeaconChain.P2P.SyncCommittee;

/// <summary>The <c>sync_committee_contribution_and_proof</c> topic, whose rules <see cref="SyncCommitteeValidator"/> checks.</summary>
public sealed class SyncCommitteeContributionHandler(SyncCommitteeValidator validator) : IGossipMessageHandler<SignedContributionAndProof>
{
    // Fixed-size SSZ: aggregator_index (8), the contribution's slot, beacon_block_root, subcommittee_index and aggregation_bits, and three BLS signatures.
    public int MaxSize => 8 + 8 + 32 + 8 + SyncCommitteeContribution.SubcommitteeSize / 8 + 3 * BlsSignature.Length;

    public SignedContributionAndProof Decode(ReadOnlySpan<byte> payload, string topic) => GossipRules.Decode<SignedContributionAndProof>(payload);

    public GossipCheck? Check(SignedContributionAndProof contribution, PeerId? source) => validator.CheckContribution(contribution).ToGossipCheck();

    /// <inheritdoc/>
    /// <remarks>The check consumed it already.</remarks>
    public bool Handle(SignedContributionAndProof contribution, GossipVerdict verdict) => true;
}
