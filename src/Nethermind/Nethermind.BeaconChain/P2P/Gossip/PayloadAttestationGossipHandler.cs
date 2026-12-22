// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>
/// Decodes and checks <c>payload_attestation_message</c> messages: every rule except the signature (and PTC membership until
/// <see cref="GossipSeen.RequiresPtc"/> is set). A vote passing them is raised for fork choice to verify, which gives its verdict.
/// </summary>
/// <remarks>
/// The spec IGNOREs a repeat only after a valid vote, but the signature cannot be checked here and each forged vote under a PTC
/// member's index would cost fork choice a BLS verify: a pair from each peer is raised at most <see cref="GossipSeen.PayloadAttestationVerifyAttempts"/> times
/// until <see cref="GossipSeen.MarkPayloadAttestationVerified"/> records a vote that verified, and none once <see cref="GossipSeen.MarkPayloadAttestationRejected"/> records a vote of the peer for the slot.
/// </remarks>
public sealed class PayloadAttestationGossipHandler(BeaconChainSpec spec, SlotClock slotClock, GossipSeen seen, GossipRules rules, Lazy<IGossipConsumer> consumer)
    : IGossipMessageHandler<PayloadAttestationMessage>
{
    // Fixed-size SSZ: validator_index (8), PayloadAttestationData (32 + 8 + 1 + 1) and the BLS signature (96).
    private const int PayloadAttestationMessageSize = 146;

    /// <summary>The most stored blocks decoded per slot to read the slot of the held, uncached block a payload attestation votes on.</summary>
    internal const int PtcBlockSlotReadsPerSlot = 16;

    private readonly PerSlotBudget _ptcBlockSlotReads = new(PtcBlockSlotReadsPerSlot);

    /// <inheritdoc/>
    public int MaxSize => PayloadAttestationMessageSize;

    /// <inheritdoc/>
    public PayloadAttestationMessage Decode(ReadOnlySpan<byte> payload, string topic) => GossipRules.Decode<PayloadAttestationMessage>(payload);

    /// <inheritdoc/>
    // gloas/p2p-interface.md validate_payload_attestation_message_gossip: known invalid blocks reject after the prior IGNOREs.
    public GossipCheck? Check(PayloadAttestationMessage vote, PeerId? source)
    {
        PayloadAttestationData data = vote.Data!;
        if (!spec.IsGloasSlot(data.Slot))
        {
            return GossipCheck.Reject(GossipDropReason.InvalidField);
        }

        if (seen.IsPayloadAttestationVerified(vote))
        {
            return GossipCheck.Ignore(GossipDropReason.Duplicate);
        }

        if (CheckCurrentSlot(data.Slot) is { } timing)
        {
            return timing;
        }

        if (rules.CheckVotedBlock(data.BeaconBlockRoot!) is { } blockVerdict)
            return blockVerdict;

        Hash256 blockRoot = data.BeaconBlockRoot!;
        // Exhausting this local read budget leaves the slot unknown; independent membership checks can still reject the vote.
        if (rules.TryReadBlockSlot(blockRoot, _ptcBlockSlotReads, out ulong blockSlot) && blockSlot != data.Slot)
            return GossipCheck.Ignore(GossipDropReason.InvalidField);

        return seen.ClaimPayloadAttestationPair(vote, source) is { } drop ? new GossipCheck(drop.Reason, drop.Validity) : null;
    }

    /// <inheritdoc/>
    public bool Handle(PayloadAttestationMessage vote, GossipVerdict verdict) => consumer.Value.TryQueuePayloadAttestationMessage(vote, verdict);

    // altair p2p is_current_slot: start(slot) - MAXIMUM_GOSSIP_CLOCK_DISPARITY <= now <= start(slot + 1) + MAXIMUM_GOSSIP_CLOCK_DISPARITY.
    private GossipCheck? CheckCurrentSlot(ulong slot)
    {
        long now = slotClock.UnixMilliseconds;
        // Checked before any slot-start time, which a wire slot near ulong.MaxValue would overflow.
        if (slot > slotClock.CurrentSlot + 1 || now + GossipRouter.MaximumGossipClockDisparityMs < slotClock.SlotStartMilliseconds(slot))
        {
            return GossipCheck.Ignore(GossipDropReason.FutureSlot);
        }

        return now > slotClock.SlotStartMilliseconds(slot + 1) + GossipRouter.MaximumGossipClockDisparityMs ? GossipCheck.Ignore(GossipDropReason.StaleSlot) : null;
    }
}
