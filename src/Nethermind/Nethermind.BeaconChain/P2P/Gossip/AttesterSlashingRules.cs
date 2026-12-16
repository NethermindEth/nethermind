// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.Network.Libp2p;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Runs every <c>attester_slashing</c> rule except the signatures, which fork choice verifies before it gives the verdict.</summary>
public sealed class FuluAttesterSlashingRules(ISeenSlashedIndices seenIndices) : IGossipMessageRules<AttesterSlashing>
{
    public int MaxSize => Eth2MessageId.MaxGossipSize;

    public AttesterSlashing Decode(string topicName, ReadOnlySpan<byte> payload)
    {
        AttesterSlashing.Decode(payload, out AttesterSlashing message);
        return message;
    }

    public Verdict? Validate(AttesterSlashing message) => AttesterSlashingChecks.Validate(
        seenIndices, message.Attestation1!.AttestingIndices!, message.Attestation1.Data!, message.Attestation2!.AttestingIndices!, message.Attestation2.Data!, gloas: false);

    public void ReleaseClaim(AttesterSlashing message) { }
}

/// <inheritdoc cref="FuluAttesterSlashingRules"/>
public sealed class GloasAttesterSlashingRules(ISeenSlashedIndices seenIndices) : IGossipMessageRules<AttesterSlashingGloas>
{
    // gloas/p2p-interface.md type-specific SSZ bound: the Gloas lists are progressive, so the type itself carries none.
    private const int MaxSizeBytes = 2097616;

    public int MaxSize => MaxSizeBytes;

    public AttesterSlashingGloas Decode(string topicName, ReadOnlySpan<byte> payload)
    {
        AttesterSlashingGloas.Decode(payload, out AttesterSlashingGloas message);
        return message;
    }

    public Verdict? Validate(AttesterSlashingGloas message) => AttesterSlashingChecks.Validate(
        seenIndices, message.Attestation1!.AttestingIndices!, message.Attestation1.Data!, message.Attestation2!.AttestingIndices!, message.Attestation2.Data!, gloas: true);

    public void ReleaseClaim(AttesterSlashingGloas message) { }
}

file static class AttesterSlashingChecks
{
    // phase0 attester_slashing: IGNORE unless an intersecting index is not in the seen set, then REJECT non-slashable data.
    public static Verdict? Validate(ISeenSlashedIndices seenIndices, ulong[] indices1, AttestationData data1, ulong[] indices2, AttestationData data2, bool gloas)
    {
        if (!seenIndices.HasUnseen(indices1, indices2, out bool intersects))
        {
            return Verdict.Ignore(intersects ? GossipDropReason.Duplicate : GossipDropReason.InvalidField);
        }

        if (!BeaconStateAccessors.IsSlashableAttestationData(data1, data2))
        {
            return Verdict.Reject(GossipDropReason.InvalidField);
        }

        return HasValidIndices(indices1, gloas) && HasValidIndices(indices2, gloas) ? null : Verdict.Reject(GossipDropReason.InvalidField);

        // is_valid_indexed_attestation index rules needing no state: sorted and unique, and in Gloas (EIP-7688) within the committee bound.
        static bool HasValidIndices(ulong[] indices, bool gloas)
        {
            if (gloas && indices.Length > Presets.MaxValidatorsPerCommittee * Presets.MaxCommitteesPerSlot)
            {
                return false;
            }

            for (int i = 1; i < indices.Length; i++)
            {
                if (indices[i] <= indices[i - 1])
                {
                    return false;
                }
            }

            return true;
        }
    }
}
