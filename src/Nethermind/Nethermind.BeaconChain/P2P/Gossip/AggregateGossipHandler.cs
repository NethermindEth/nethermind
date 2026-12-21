// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Libp2p.Core;
using Nethermind.Network.Libp2p;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Decodes and checks <c>beacon_aggregate_and_proof</c> messages, as the aggregate type of the topic's fork.</summary>
/// <param name="headers">Tells whether a voted block descends from the finalized checkpoint.</param>
public sealed class AggregateGossipHandler(BeaconChainSpec spec, SlotClock slotClock, ColumnGossipRouter headers, GossipSeen seen, GossipRules rules,
    Lazy<IGossipConsumer> consumer)
    : IGossipMessageHandler<SignedAggregateAndProof>, IGossipMessageHandler<SignedAggregateAndProofGloas>
{
    // gloas/p2p-interface.md type-specific SSZ bound: the Gloas lists are progressive, so the type itself carries none.
    private const int MaxSignedAggregateAndProofSizeGloas = 16829;

    /// <summary>The most held, uncached blocks decoded per slot for an aggregate's payload claim.</summary>
    internal const int VotedBlockSlotReadsPerSlot = 16;

    private readonly PerSlotBudget _votedBlockSlotReads = new(VotedBlockSlotReadsPerSlot);

    int IGossipMessageHandler<SignedAggregateAndProof>.MaxSize => Eth2MessageId.MaxGossipSize;

    int IGossipMessageHandler<SignedAggregateAndProofGloas>.MaxSize => MaxSignedAggregateAndProofSizeGloas;

    SignedAggregateAndProof IGossipMessageHandler<SignedAggregateAndProof>.Decode(ReadOnlySpan<byte> payload, string topic) => GossipRules.Decode<SignedAggregateAndProof>(payload);

    SignedAggregateAndProofGloas IGossipMessageHandler<SignedAggregateAndProofGloas>.Decode(ReadOnlySpan<byte> payload, string topic) => GossipRules.Decode<SignedAggregateAndProofGloas>(payload);

    GossipCheck? IGossipMessageHandler<SignedAggregateAndProof>.Check(SignedAggregateAndProof aggregate, PeerId? source) =>
        ValidateAggregate(aggregate.Message!.Aggregate!.Data!, aggregate.Message.Aggregate.CommitteeBits!, aggregate.Message.Aggregate.AggregationBits!, aggregate.Message.AggregatorIndex, BeaconFork.Fulu);

    GossipCheck? IGossipMessageHandler<SignedAggregateAndProofGloas>.Check(SignedAggregateAndProofGloas aggregate, PeerId? source) =>
        ValidateAggregate(aggregate.Message!.Aggregate!.Data!, aggregate.Message.Aggregate.CommitteeBits!, aggregate.Message.Aggregate.AggregationBits!, aggregate.Message.AggregatorIndex, BeaconFork.Gloas);

    bool IGossipMessageHandler<SignedAggregateAndProof>.Handle(SignedAggregateAndProof aggregate, GossipVerdict verdict) => consumer.Value.TryQueueAggregateAndProof(aggregate, verdict);

    bool IGossipMessageHandler<SignedAggregateAndProofGloas>.Handle(SignedAggregateAndProofGloas aggregate, GossipVerdict verdict) => consumer.Value.TryQueueGloasAggregateAndProof(aggregate, verdict);

    // validate_beacon_aggregate_and_proof_gossip: the index and committee-bit REJECTs come first, then the two seen-set IGNOREs.
    // A nonzero committee index needs the head registry before the clock can decide an IGNORE.
    private GossipCheck? ValidateAggregate(AttestationData data, BitArray committeeBits, BitArray aggregationBits, ulong aggregatorIndex, BeaconFork fork)
    {
        if (data.Index > fork.MaxAttestationDataIndex)
        {
            return GossipCheck.Reject(GossipDropReason.InvalidField);
        }

        if (CountSetBits(committeeBits) != 1)
        {
            return GossipCheck.Reject(GossipDropReason.InvalidField);
        }

        if (seen.IsAggregateSeen(data, committeeBits, aggregationBits, aggregatorIndex))
        {
            return GossipCheck.Ignore(GossipDropReason.Duplicate);
        }

        if (rules.CheckVotedBlock(data.BeaconBlockRoot!) is { } blockVerdict)
            return blockVerdict;

        // ethereum/consensus-specs gloas/p2p-interface.md: committee range rejection precedes timing ignores.
        if (!committeeBits[0])
            return null;

        GossipCheck? timing = rules.CheckNotFromFuture(data.Slot);
        if (timing is { DeferToSlot: null })
        {
            return timing;
        }

        ulong epoch = spec.GetEpoch(data.Slot);
        if (!IsCurrentOrPreviousEpoch(epoch))
        {
            return GossipCheck.Ignore(GossipDropReason.StaleSlot);
        }

        bool invalidPayloadClaim = fork == BeaconFork.Gloas && data.Index != 0 && headers.HasFinalizedAncestor(data.BeaconBlockRoot!)
            && IsVoteForHeldBlockAtItsSlot(data);
        if (data.Target!.Epoch != epoch || CountSetBits(aggregationBits) == 0 || invalidPayloadClaim)
        {
            // An early next-slot aggregate has not yet passed the future-slot IGNORE ordered before these REJECTs.
            return timing is null ? GossipCheck.Reject(GossipDropReason.InvalidField) : GossipCheck.Ignore(GossipDropReason.InvalidField);
        }

        return timing;
    }

    // ethereum/consensus-specs gloas/p2p-interface.md: a same-slot attestation must use index 0.
    private bool IsVoteForHeldBlockAtItsSlot(AttestationData data) =>
        rules.TryReadBlockSlot(data.BeaconBlockRoot!, _votedBlockSlotReads, out ulong blockSlot)
        && blockSlot == data.Slot;

    // deneb p2p is_current_or_previous_epoch: start(epoch) - disparity <= now <= start(epoch + 2) + disparity, both ends inclusive.
    private bool IsCurrentOrPreviousEpoch(ulong epoch)
    {
        ulong currentSlot = slotClock.CurrentSlot;
        long now = slotClock.UnixMilliseconds;
        ulong latestSlot = now + GossipRouter.MaximumGossipClockDisparityMs >= slotClock.SlotStartMilliseconds(currentSlot + 1) ? currentSlot + 1 : currentSlot;
        ulong earliestSlot = currentSlot > 0 && now - GossipRouter.MaximumGossipClockDisparityMs <= slotClock.SlotStartMilliseconds(currentSlot) ? currentSlot - 1 : currentSlot;
        return epoch <= spec.GetEpoch(latestSlot) && epoch + 1 >= spec.GetEpoch(earliestSlot);
    }

    private static int CountSetBits(BitArray bits)
    {
        int count = 0;
        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i])
            {
                count++;
            }
        }

        return count;
    }
}
