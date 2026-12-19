// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>The <c>sync_committee_contribution_and_proof</c> topic, whose rules <see cref="SyncCommitteeValidator"/> checks.</summary>
public sealed class SyncCommitteeContributionHandler(SyncCommitteeValidator validator) : IGossipTopicHandler<SignedContributionAndProof>
{
    // Fixed-size SSZ: aggregator_index (8), the contribution's slot, beacon_block_root, subcommittee_index and aggregation_bits, and three BLS signatures.
    public int MaxSize => 8 + 8 + 32 + 8 + SyncCommitteeContribution.SubcommitteeSize / 8 + 3 * BlsSignature.Length;

    public SignedContributionAndProof Decode(byte[] payload)
    {
        SignedContributionAndProof.Decode(payload, out SignedContributionAndProof contribution);
        return contribution;
    }

    public (MessageValidity Validity, GossipDropReason Reason) Check(SignedContributionAndProof contribution)
    {
        SyncCommitteeCheck check = validator.CheckContribution(contribution);
        return (check.Validity, check.Reason);
    }
}
