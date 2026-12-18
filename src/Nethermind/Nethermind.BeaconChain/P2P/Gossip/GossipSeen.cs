// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Runtime.CompilerServices;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <inheritdoc cref="IGossipSeen"/>
/// <remarks>Marked by the import worker and read on the network thread.</remarks>
public sealed class GossipSeen(SlotClock slotClock) : IGossipSeen
{
    private const int SeenProposalCacheSize = 1024;
    private const int SeenEnvelopeCacheSize = 1024;
    private const int SeenSlashedIndexCacheSize = 8192;

    // p2p-interface.md Seen: retain two epochs of TARGET_AGGREGATORS_PER_COMMITTEE aggregators per committee and slot.
    private static readonly int SeenAggregatorCacheSize = 2 * (int)Presets.SlotsPerEpoch * Presets.MaxCommitteesPerSlot * (int)Presets.TargetAggregatorsPerCommittee;

    // p2p-interface.md Seen: retain two epochs of two distinct votes per committee; eviction only permits repeat verification.
    private static readonly int SeenAggregateDataCacheSize = 4 * (int)Presets.SlotsPerEpoch * Presets.MaxCommitteesPerSlot;
    private const int SeenAggregateBitsPerData = (int)Presets.TargetAggregatorsPerCommittee;

    /// <summary>The most payload attestations raised for fork choice to verify per (peer, slot, validator) while none has verified.</summary>
    internal const int PayloadAttestationVerifyAttempts = 3;

    /// <summary>The most (peer, validator) pairs whose verify attempts are counted per slot; the least recently claimed one is evicted past it.</summary>
    internal const int PayloadAttestationPairsPerSlot = (int)Presets.PtcSize * PayloadAttestationVerifyAttempts;

    // Written by the import worker once a block's proposer signature verifies; read on the network thread.
    private readonly LruKeyCache<(ulong Slot, ulong Proposer)> _seenProposals = new(SeenProposalCacheSize, "beacon gossip proposals");

    // Written by the import worker once an envelope verifies; read on the network thread.
    private readonly LruKeyCache<(Hash256 Root, ulong BuilderIndex)> _seenEnvelopes = new(SeenEnvelopeCacheSize, "beacon gossip envelopes");

    // Written by the import worker once an aggregate verifies, its aggregator included; read on the network thread.
    private readonly LruKeyCache<(ulong TargetEpoch, ulong AggregatorIndex)> _seenAggregators = new(SeenAggregatorCacheSize, "beacon gossip aggregators");
    private readonly Lock _seenAggregateBitsLock = new();
    private readonly LruCache<(ValueHash256 DataRoot, int CommitteeIndex), List<BitArray>> _seenAggregateBits = new(SeenAggregateDataCacheSize, "beacon gossip aggregate bits");

    // Written once an attester slashing verifies; read on the network thread. An evicted index only makes a later slashing consumed again.
    private readonly LruKeyCache<ulong> _seenSlashedIndices = new(SeenSlashedIndexCacheSize, "beacon gossip slashed indices");

    // Unverified attempts are peer-scoped so forged votes cannot suppress another peer's genuine vote.
    private readonly Lock _payloadAttestationLock = new();
    // Keyed by slot and dropped a whole slot at a time; a flood of distinct indices evicts only unverified pairs, so it neither censors a vote nor reopens a verified pair.
    private readonly Dictionary<ulong, SlotPayloadAttestations> _payloadAttestationPairs = [];
    private readonly ConditionalWeakTable<PayloadAttestationMessage, PeerId> _payloadAttestationSources = [];

    /// <inheritdoc/>
    public bool IsProposalSeen(ulong slot, ulong proposerIndex) => _seenProposals.Get((slot, proposerIndex));
    /// <inheritdoc/>
    public void MarkProposalSeen(ulong slot, ulong proposerIndex) => _seenProposals.Set((slot, proposerIndex));
    /// <summary>Whether a valid envelope from <paramref name="builderIndex"/> has been seen for the block <paramref name="blockRoot"/>.</summary>
    public bool IsEnvelopeSeen(Hash256 blockRoot, ulong builderIndex) => _seenEnvelopes.Get((blockRoot, builderIndex));
    /// <inheritdoc/>
    public bool MarkEnvelopeSeen(Hash256 blockRoot, ulong builderIndex) => _seenEnvelopes.Set((blockRoot, builderIndex));

    /// <inheritdoc/>
    public bool IsAggregateSeen(AttestationData data, BitArray committeeBits, BitArray aggregationBits, ulong aggregatorIndex)
    {
        if (_seenAggregators.Get((data.Target!.Epoch, aggregatorIndex)))
        {
            return true;
        }

        (ValueHash256, int) key = AggregateDataKey(data, committeeBits);
        lock (_seenAggregateBitsLock)
        {
            if (_seenAggregateBits.TryGet(key, out List<BitArray>? seen))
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

    /// <inheritdoc/>
    public void MarkAggregateSeen(AttestationData data, BitArray committeeBits, BitArray aggregationBits, ulong aggregatorIndex)
    {
        _seenAggregators.Set((data.Target!.Epoch, aggregatorIndex));
        (ValueHash256, int) key = AggregateDataKey(data, committeeBits);
        lock (_seenAggregateBitsLock)
        {
            if (!_seenAggregateBits.TryGet(key, out List<BitArray>? seen))
            {
                seen = [];
                _seenAggregateBits.Set(key, seen);
            }

            // p2p-interface.md is_non_strict_superset: a set the new one covers answers no additional lookup.
            seen.RemoveAll(prior => IsNonStrictSuperset(aggregationBits, prior));
            if (seen.Count == SeenAggregateBitsPerData)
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
    private static (ValueHash256 DataRoot, int CommitteeIndex) AggregateDataKey(AttestationData data, BitArray committeeBits)
    {
        int committeeIndex = 0;
        while (committeeIndex < committeeBits.Length && !committeeBits[committeeIndex])
        {
            committeeIndex++;
        }

        return (SszRoots.HashTreeRoot(data).ValueHash256, committeeIndex);
    }

    /// <inheritdoc/>
    public bool HasUnseenSlashingIndex(ulong[] indices1, ulong[] indices2, out bool intersects)
    {
        HashSet<ulong> second = [.. indices2];
        intersects = false;
        foreach (ulong index in indices1)
        {
            if (second.Contains(index))
            {
                intersects = true;
                if (!_seenSlashedIndices.Get(index))
                    return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public void MarkSlashedIndicesSeen(IEnumerable<ulong> indices)
    {
        foreach (ulong index in indices)
        {
            _seenSlashedIndices.Set(index);
        }
    }

    /// <inheritdoc/>
    public bool RequiresPtc { get; set; }

    /// <inheritdoc/>
    public void SetPtc(ulong slot, ulong[]? members)
    {
        lock (_payloadAttestationLock)
        {
            if (GetSlotPayloadAttestations(slot, create: true) is { } attestations)
            {
                attestations.Members = members is null ? null : [.. members];
            }
        }
    }

    /// <inheritdoc/>
    public void MarkPayloadAttestationVerified(PayloadAttestationMessage vote)
    {
        lock (_payloadAttestationLock)
        {
            if (GetSlotPayloadAttestations(vote.Data!.Slot, create: true) is { } slot)
            {
                slot.Verified.Add(vote.ValidatorIndex);
            }
        }
    }

    /// <summary>Whether a vote for the payload attestation's (slot, validator) pair already verified, so fork choice need not verify another.</summary>
    /// <remarks>Votes raised before the first one verified are already queued; the spec IGNOREs each of them once a valid one is seen.</remarks>
    public bool IsPayloadAttestationVerified(PayloadAttestationMessage vote)
    {
        lock (_payloadAttestationLock)
        {
            return GetSlotPayloadAttestations(vote.Data!.Slot, create: false)?.Verified.Contains(vote.ValidatorIndex) == true;
        }
    }

    /// <inheritdoc/>
    public void MarkPayloadAttestationRejected(PayloadAttestationMessage vote)
    {
        if (!_payloadAttestationSources.TryGetValue(vote, out PeerId? source))
        {
            return;
        }

        lock (_payloadAttestationLock)
        {
            // Past the cap a peer keeps only its per-validator attempts; the cap bounds the set against peer id churn.
            if (GetSlotPayloadAttestations(vote.Data!.Slot, create: true) is { } slot && slot.RejectedPeers.Count < PayloadAttestationPairsPerSlot)
            {
                slot.RejectedPeers.Add(source);
            }
        }
    }

    /// <inheritdoc/>
    public MessageValidity? GetSettledPayloadAttestationValidity(PayloadAttestationMessage vote)
    {
        PeerId? source = _payloadAttestationSources.TryGetValue(vote, out PeerId? peer) ? peer : null;
        lock (_payloadAttestationLock)
        {
            return GetSlotPayloadAttestations(vote.Data!.Slot, create: false) switch
            {
                { } slot when slot.Verified.Contains(vote.ValidatorIndex) => MessageValidity.Ignored,
                { } slot when source is not null && slot.RejectedPeers.Contains(source) => MessageValidity.Throttled,
                _ => null,
            };
        }
    }

    /// <summary>
    /// Spends one of the <see cref="PayloadAttestationVerifyAttempts"/> verify attempts of the vote's (peer, slot, validator), after the PTC
    /// membership check once <see cref="RequiresPtc"/> is set.
    /// </summary>
    /// <returns>Why the vote is dropped, or <c>null</c> when it is raised for fork choice to verify.</returns>
    /// <remarks>The attempt count and the verified mark change under one lock, so concurrent handlers cannot overspend a pair's attempts.</remarks>
    public (GossipDropReason Reason, MessageValidity Validity)? ClaimPayloadAttestationPair(PayloadAttestationMessage vote, PeerId? source)
    {
        lock (_payloadAttestationLock)
        {
            if (GetSlotPayloadAttestations(vote.Data!.Slot, create: true) is not { } slot)
            {
                return (GossipDropReason.StaleSlot, MessageValidity.Ignored);
            }

            if (slot.Verified.Contains(vote.ValidatorIndex))
            {
                return (GossipDropReason.Duplicate, MessageValidity.Ignored);
            }

            // gloas/p2p-interface.md: [REJECT] validator_index not in get_ptc(head state, data.slot). No pair is tracked before this passes.
            if (RequiresPtc)
            {
                if (slot.Members is not { } members)
                {
                    return (GossipDropReason.InvalidField, MessageValidity.Ignored);
                }

                if (!members.Contains(vote.ValidatorIndex))
                {
                    return (GossipDropReason.InvalidField, MessageValidity.Rejected);
                }
            }

            // Drops that depend only on the delivering peer are throttled, so pubsub caches no id and another peer's copy is still checked.
            if (source is not null && slot.RejectedPeers.Contains(source))
            {
                return (GossipDropReason.PayloadAttestationPeerRejected, MessageValidity.Throttled);
            }

            if (!slot.Pairs.TryGet((source, vote.ValidatorIndex), out PayloadAttestationPair? pair))
            {
                pair = new PayloadAttestationPair();
                slot.Pairs.Set((source, vote.ValidatorIndex), pair);
            }

            if (pair.Attempts >= PayloadAttestationVerifyAttempts)
            {
                return (GossipDropReason.Duplicate, MessageValidity.Throttled);
            }

            pair.Attempts++;
            if (source is not null)
            {
                _payloadAttestationSources.AddOrUpdate(vote, source);
            }

            return null;
        }
    }

    /// <summary>Gives back the verify attempt <see cref="ClaimPayloadAttestationPair"/> spent on a vote that was not verified.</summary>
    public void ReleasePayloadAttestationAttempt(PayloadAttestationMessage vote, PeerId? source)
    {
        lock (_payloadAttestationLock)
        {
            if (GetSlotPayloadAttestations(vote.Data!.Slot, create: false) is not { } slot)
            {
                return;
            }

            if (slot.Pairs.TryGet((source, vote.ValidatorIndex), out PayloadAttestationPair? pair) && pair.Attempts > 0)
            {
                pair.Attempts--;
            }
        }
    }

    // Callers hold _payloadAttestationLock. Null when the slot is not tracked and not created, or is too old to be voted.
    private SlotPayloadAttestations? GetSlotPayloadAttestations(ulong slot, bool create)
    {
        if (!_payloadAttestationPairs.TryGetValue(slot, out SlotPayloadAttestations? attestations))
        {
            // A vote for a slot before the previous one fails the current-slot rule, so a dropped slot never comes back.
            ulong current = slotClock.CurrentSlot;
            if (!create || slot + 1 < current)
            {
                return null;
            }

            foreach (ulong old in _payloadAttestationPairs.Keys)
            {
                if (old + 1 < current)
                    _payloadAttestationPairs.Remove(old);
            }

            attestations = new SlotPayloadAttestations();
            _payloadAttestationPairs[slot] = attestations;
        }

        return attestations;
    }

    private sealed class PayloadAttestationPair
    {
        public int Attempts;
    }

    private sealed class SlotPayloadAttestations
    {
        // Only votes fork choice accepted are marked, and it accepts only get_ptc members, so this holds at most PTC_SIZE indices.
        public readonly HashSet<ulong> Verified = [];

        // The PTC of the slot from the head state; null while unknown.
        public HashSet<ulong>? Members;

        // Peers that sent a vote fork choice rejected for the slot; none of their later votes for it is verified.
        public readonly HashSet<PeerId> RejectedPeers = [];

        // Peer churn may reopen a spent budget, but must not grow retained state without bound.
        public readonly LruCache<(PeerId? Peer, ulong Validator), PayloadAttestationPair> Pairs = new(PayloadAttestationPairsPerSlot, "beacon gossip payload attestations");
    }
}
