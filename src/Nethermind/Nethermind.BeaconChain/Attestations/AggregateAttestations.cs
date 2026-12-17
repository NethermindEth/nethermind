// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Attributes;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Nethermind.Network.Libp2p;

namespace Nethermind.BeaconChain.Attestations;

/// <summary>Joins the <c>beacon_aggregate_and_proof</c> topic of every fork, checks its gossip rules and has fork choice apply the aggregates that pass them.</summary>
/// <remarks>
/// The rules needing no beacon state run as a message arrives; the others run on the beacon sync worker (<see cref="IAggregateVerifier"/>).
/// An aggregate is marked seen only once fork choice accepted it, its aggregator included: a forged one would otherwise suppress the real one.
/// </remarks>
public sealed class AggregateAttestations
{
    // p2p-interface.md Seen: retain two epochs of TARGET_AGGREGATORS_PER_COMMITTEE aggregators per committee and slot.
    private static readonly int SeenAggregatorCacheSize = 2 * (int)Presets.SlotsPerEpoch * Presets.MaxCommitteesPerSlot * (int)Presets.TargetAggregatorsPerCommittee;

    // p2p-interface.md Seen: retain two epochs of two distinct votes per committee; eviction only permits repeat verification.
    private static readonly int SeenDataCacheSize = 4 * (int)Presets.SlotsPerEpoch * Presets.MaxCommitteesPerSlot;
    private const int SeenBitsPerData = (int)Presets.TargetAggregatorsPerCommittee;

    /// <summary>The most held, uncached blocks decoded per slot for an aggregate's payload claim.</summary>
    private const int VotedBlockSlotReadsPerSlot = 16;

    private static readonly StringLabel GossipAggregateRejected = new("gossip_aggregate");

    private readonly IBeaconSyncOrchestrator _orchestrator;
    private readonly IAggregateVerifier _verifier;
    private readonly BeaconChainSpec _spec;
    private readonly SlotClock _slotClock;
    private readonly BeaconChainStore _store;
    private readonly FailedBlockRoots _failedBlocks;
    private readonly ColumnGossipRouter _headers;
    private readonly ILogger _logger;
    private readonly StoredBlockSlots _votedBlockSlots;
    private readonly PerSlotBudget _votedBlockSlotReads = new(VotedBlockSlotReadsPerSlot);

    // Written on the worker; read on the network thread.
    private readonly LruKeyCache<(ulong TargetEpoch, ulong AggregatorIndex)> _seenAggregators = new(SeenAggregatorCacheSize, "beacon gossip aggregators");
    private readonly Lock _seenBitsLock = new();
    private readonly LruCache<(ValueHash256 DataRoot, int CommitteeIndex), List<BitArray>> _seenBits = new(SeenDataCacheSize, "beacon gossip aggregate bits");

    /// <param name="store">Where the block an aggregate votes for is read from.</param>
    /// <param name="failedBlocks">Roots known to have failed block validation.</param>
    /// <param name="headers">Answers from the published fork-choice snapshot whether a block descends from the finalized checkpoint.</param>
    public AggregateAttestations(IGossipRouter gossip, IBeaconSyncOrchestrator orchestrator, IAggregateVerifier verifier, BeaconChainSpec spec, SlotClock slotClock,
        BeaconChainStore store, FailedBlockRoots failedBlocks, ColumnGossipRouter headers, ILogManager logManager)
    {
        _orchestrator = orchestrator;
        _verifier = verifier;
        _spec = spec;
        _slotClock = slotClock;
        _store = store;
        _failedBlocks = failedBlocks;
        _headers = headers;
        _logger = logManager.GetClassLogger<AggregateAttestations>();
        _votedBlockSlots = new StoredBlockSlots(store, slotClock, _logger, "beacon gossip voted block slots");
        gossip.AddTopic(GossipTopics.BeaconAggregateAndProof, BeaconFork.Fulu, new FuluHandler(this));
        gossip.AddTopic(GossipTopics.BeaconAggregateAndProof, BeaconFork.Gloas, new GloasHandler(this));
    }

    /// <summary>Whether a valid aggregate of <paramref name="aggregatorIndex"/> for the target epoch, or one covering the same bits for the same vote, was seen.</summary>
    public bool IsSeen(AttestationData data, BitArray committeeBits, BitArray aggregationBits, ulong aggregatorIndex)
    {
        if (_seenAggregators.Get((data.Target!.Epoch, aggregatorIndex)))
        {
            return true;
        }

        (ValueHash256, int) key = DataKey(data, committeeBits);
        lock (_seenBitsLock)
        {
            if (_seenBits.TryGet(key, out List<BitArray>? seen))
            {
                foreach (BitArray prior in seen)
                {
                    if (IsNonStrictSuperset(prior, aggregationBits))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>Records an aggregate that passed every rule, so later ones it covers are ignored.</summary>
    public void MarkSeen(AttestationData data, BitArray committeeBits, BitArray aggregationBits, ulong aggregatorIndex)
    {
        _seenAggregators.Set((data.Target!.Epoch, aggregatorIndex));
        (ValueHash256, int) key = DataKey(data, committeeBits);
        lock (_seenBitsLock)
        {
            if (!_seenBits.TryGet(key, out List<BitArray>? seen))
            {
                seen = [];
                _seenBits.Set(key, seen);
            }

            // p2p-interface.md is_non_strict_superset: a set the new one covers answers no additional lookup.
            seen.RemoveAll(prior => IsNonStrictSuperset(aggregationBits, prior));
            if (seen.Count == SeenBitsPerData)
            {
                seen.RemoveAt(0);
            }

            seen.Add(new BitArray(aggregationBits));
        }
    }

    // is_non_strict_superset (p2p-interface.md) compares bits of one committee; bits of another length cover nothing.
    private static bool IsNonStrictSuperset(BitArray prior, BitArray bits)
    {
        if (prior.Length != bits.Length)
        {
            return false;
        }

        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i] && !prior[i])
            {
                return false;
            }
        }

        return true;
    }

    // p2p-interface.md beacon_aggregate_and_proof: aggregate_cache_key is (hash_tree_root(aggregate.data), committee index).
    private static (ValueHash256 DataRoot, int CommitteeIndex) DataKey(AttestationData data, BitArray committeeBits)
    {
        int committeeIndex = 0;
        while (committeeIndex < committeeBits.Length && !committeeBits[committeeIndex])
        {
            committeeIndex++;
        }

        return (SszRoots.HashTreeRoot(data).ValueHash256, committeeIndex);
    }

    // validate_beacon_aggregate_and_proof_gossip: the index and committee-bit REJECTs come first, then the two seen-set IGNOREs.
    // A nonzero committee index needs the head registry before the clock can decide an IGNORE.
    private GossipTopicResult Check(AttestationData data, BitArray committeeBits, BitArray aggregationBits, ulong aggregatorIndex, BeaconFork fork, Action<IForkChoiceState> apply)
    {
        if (data.Index > fork.MaxAttestationDataIndex || CountSetBits(committeeBits) != 1)
        {
            return GossipTopicResult.Drop(MessageValidity.Rejected, GossipDropReason.InvalidField);
        }

        if (IsSeen(data, committeeBits, aggregationBits, aggregatorIndex))
        {
            return GossipTopicResult.Drop(MessageValidity.Ignored, GossipDropReason.Duplicate);
        }

        // ethereum/consensus-specs electra and gloas/p2p-interface.md: failed blocks have been seen even though import never stores them.
        if (_failedBlocks.Contains(data.BeaconBlockRoot!))
        {
            return GossipTopicResult.Drop(MessageValidity.Rejected, GossipDropReason.InvalidField);
        }

        if (!_store.HasBlock(data.BeaconBlockRoot!))
        {
            return GossipTopicResult.Drop(MessageValidity.Ignored, GossipDropReason.UnknownBlock);
        }

        // ethereum/consensus-specs gloas/p2p-interface.md: committee range rejection precedes timing ignores.
        if (!committeeBits[0])
        {
            return GossipTopicResult.Defer(Queue);
        }

        ulong currentSlot = _slotClock.CurrentSlot;
        if (data.Slot > currentSlot + 1)
        {
            return GossipTopicResult.Drop(MessageValidity.Ignored, GossipDropReason.FutureSlot);
        }

        ulong epoch = _spec.GetEpoch(data.Slot);
        if (!IsCurrentOrPreviousEpoch(epoch))
        {
            return GossipTopicResult.Drop(MessageValidity.Ignored, GossipDropReason.StaleSlot);
        }

        bool early = data.Slot > currentSlot && _slotClock.MillisecondsToNextSlot > GossipRouter.MaximumGossipClockDisparityMs;
        bool invalidPayloadClaim = fork == BeaconFork.Gloas && data.Index != 0 && _headers.HasFinalizedAncestor(data.BeaconBlockRoot!)
            && IsVoteForHeldBlockAtItsSlot(data);
        if (data.Target!.Epoch != epoch || CountSetBits(aggregationBits) == 0 || invalidPayloadClaim)
        {
            // An early next-slot aggregate has not yet passed the future-slot IGNORE ordered before these REJECTs.
            return GossipTopicResult.Drop(early ? MessageValidity.Ignored : MessageValidity.Rejected, GossipDropReason.InvalidField);
        }

        return early ? GossipTopicResult.HoldUntil(data.Slot, Queue) : GossipTopicResult.Defer(Queue);

        void Queue(GossipVerdict verdict)
        {
            // A full queue refuses the aggregate for local load: no penalty, and a later copy is checked again.
            if (!_orchestrator.QueueWork(state => verdict.Settle(Process(state, data, committeeBits, aggregationBits, aggregatorIndex, apply)), notBeforeSlot: 0))
            {
                verdict.Complete(MessageValidity.Throttled);
            }
        }
    }

    /// <returns>True when accepted, false for a gossip rejection, or null when the check could not decide or must ignore.</returns>
    private bool? Process(IForkChoiceState state, AttestationData data, BitArray committeeBits, BitArray aggregationBits, ulong aggregatorIndex, Action<IForkChoiceState> apply)
    {
        // Another aggregate covering this one may have been accepted while it was queued.
        if (IsSeen(data, committeeBits, aggregationBits, aggregatorIndex)) return null;

        try
        {
            apply(state);
        }
        catch (Exception e)
        {
            Metrics.BeaconChainForkChoiceRejections.Increment(GossipAggregateRejected);
            if (_logger.IsTrace) _logger.Trace($"Refused gossip aggregate for slot {data.Slot} with target epoch {data.Target!.Epoch} root {data.Target.Root}: {e.Message}");
            return e is ForkChoiceException { RejectGossip: true } or BeaconStateException { RejectGossip: true } ? false : null;
        }

        MarkSeen(data, committeeBits, aggregationBits, aggregatorIndex);
        return true;
    }

    // ethereum/consensus-specs gloas/p2p-interface.md: a same-slot attestation must use index 0.
    private bool IsVoteForHeldBlockAtItsSlot(AttestationData data) =>
        _votedBlockSlots.TryRead(data.BeaconBlockRoot!, _votedBlockSlotReads, out ulong blockSlot)
        && blockSlot == data.Slot;

    // deneb p2p is_current_or_previous_epoch: start(epoch) - disparity <= now <= start(epoch + 2) + disparity, both ends inclusive.
    private bool IsCurrentOrPreviousEpoch(ulong epoch)
    {
        ulong currentSlot = _slotClock.CurrentSlot;
        long now = _slotClock.UnixMilliseconds;
        ulong latestSlot = now + GossipRouter.MaximumGossipClockDisparityMs >= _slotClock.SlotStartMilliseconds(currentSlot + 1) ? currentSlot + 1 : currentSlot;
        ulong earliestSlot = currentSlot > 0 && now - GossipRouter.MaximumGossipClockDisparityMs <= _slotClock.SlotStartMilliseconds(currentSlot) ? currentSlot - 1 : currentSlot;
        return epoch <= _spec.GetEpoch(latestSlot) && epoch + 1 >= _spec.GetEpoch(earliestSlot);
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

    private sealed class FuluHandler(AggregateAttestations aggregates) : IGossipTopicHandler
    {
        public int MaxMessageSize => Eth2MessageId.MaxGossipSize;

        public GossipTopicResult Handle(ReadOnlySpan<byte> payload)
        {
            if (!GossipPayload.TryDecode(payload, aggregates._logger, out SignedAggregateAndProof? signed))
                return GossipTopicResult.Drop(MessageValidity.Rejected, GossipDropReason.InvalidSsz);

            Attestation aggregate = signed.Message!.Aggregate!;
            return aggregates.Check(aggregate.Data!, aggregate.CommitteeBits!, aggregate.AggregationBits!, signed.Message.AggregatorIndex, BeaconFork.Fulu,
                state => aggregates._verifier.Apply(state, signed));
        }
    }

    private sealed class GloasHandler(AggregateAttestations aggregates) : IGossipTopicHandler
    {
        // gloas/p2p-interface.md type-specific SSZ bound: the Gloas lists are progressive, so the type itself carries none.
        public int MaxMessageSize => 16829;

        public GossipTopicResult Handle(ReadOnlySpan<byte> payload)
        {
            if (!GossipPayload.TryDecode(payload, aggregates._logger, out SignedAggregateAndProofGloas? signed))
                return GossipTopicResult.Drop(MessageValidity.Rejected, GossipDropReason.InvalidSsz);

            AttestationGloas aggregate = signed.Message!.Aggregate!;
            return aggregates.Check(aggregate.Data!, aggregate.CommitteeBits!, aggregate.AggregationBits!, signed.Message.AggregatorIndex, BeaconFork.Gloas,
                state => aggregates._verifier.Apply(state, signed));
        }
    }
}
