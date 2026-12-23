// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Libp2p.Core;
using Nethermind.Network.Libp2p;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Decodes and checks <c>attester_slashing</c> messages, as the slashing type of the topic's fork.</summary>
public sealed class AttesterSlashingGossipHandler(BeaconChainSpec spec, SlotClock slotClock, GossipSeen seen, Lazy<IGossipConsumer> consumer)
    : IGossipMessageHandler<AttesterSlashing>, IGossipMessageHandler<AttesterSlashingGloas>
{
    // gloas/p2p-interface.md type-specific SSZ bound: the Gloas lists are progressive, so the type itself carries none.
    private const int MaxAttesterSlashingSizeGloas = 2097616;

    int IGossipMessageHandler<AttesterSlashing>.MaxSize => Eth2MessageId.MaxGossipSize;

    int IGossipMessageHandler<AttesterSlashingGloas>.MaxSize => MaxAttesterSlashingSizeGloas;

    AttesterSlashing IGossipMessageHandler<AttesterSlashing>.Decode(ReadOnlySpan<byte> payload, string topic) => GossipRules.Decode<AttesterSlashing>(payload);

    AttesterSlashingGloas IGossipMessageHandler<AttesterSlashingGloas>.Decode(ReadOnlySpan<byte> payload, string topic) => GossipRules.Decode<AttesterSlashingGloas>(payload);

    GossipCheck? IGossipMessageHandler<AttesterSlashing>.Check(AttesterSlashing slashing, PeerId? source) =>
        ValidateAttesterSlashing(slashing.Attestation1!.AttestingIndices!, slashing.Attestation1.Data!, slashing.Attestation2!.AttestingIndices!, slashing.Attestation2.Data!, gloas: false);

    GossipCheck? IGossipMessageHandler<AttesterSlashingGloas>.Check(AttesterSlashingGloas slashing, PeerId? source) =>
        ValidateAttesterSlashing(slashing.Attestation1!.AttestingIndices!, slashing.Attestation1.Data!, slashing.Attestation2!.AttestingIndices!, slashing.Attestation2.Data!, gloas: true);

    bool IGossipMessageHandler<AttesterSlashing>.Handle(AttesterSlashing slashing, GossipVerdict verdict) => consumer.Value.TryQueueAttesterSlashing(slashing, verdict);

    bool IGossipMessageHandler<AttesterSlashingGloas>.Handle(AttesterSlashingGloas slashing, GossipVerdict verdict) => consumer.Value.TryQueueGloasAttesterSlashing(slashing, verdict);

    // gloas attester_slashing (EIP-8560): IGNORE from GLOAS_FORK_EPOCH, whatever the topic's fork; then phase0: IGNORE unless an
    // intersecting index is not in the seen set, then REJECT non-slashable data.
    private GossipCheck? ValidateAttesterSlashing(ulong[] indices1, AttestationData data1, ulong[] indices2, AttestationData data2, bool gloas)
    {
        // is_future_epoch allows MAXIMUM_GOSSIP_CLOCK_DISPARITY. The slot is read once, so a slot boundary between two clock reads cannot add a second slot.
        ulong currentSlot = slotClock.CurrentSlot;
        ulong latestSlot = slotClock.UnixMilliseconds + GossipRouter.MaximumGossipClockDisparityMs >= slotClock.SlotStartMilliseconds(currentSlot + 1) ? currentSlot + 1 : currentSlot;
        if (spec.AttesterSlashingsDisabledAt(latestSlot))
        {
            return GossipCheck.Ignore(GossipDropReason.AttesterSlashingsDisabled);
        }

        if (!seen.HasUnseenSlashingIndex(indices1, indices2, out bool intersects))
        {
            return GossipCheck.Ignore(intersects ? GossipDropReason.Duplicate : GossipDropReason.InvalidField);
        }

        if (!BeaconStateAccessors.IsSlashableAttestationData(data1, data2))
        {
            return GossipCheck.Reject(GossipDropReason.InvalidField);
        }

        return HasValidIndices(indices1, gloas) && HasValidIndices(indices2, gloas) ? null : GossipCheck.Reject(GossipDropReason.InvalidField);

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
