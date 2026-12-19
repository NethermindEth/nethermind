// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Collections;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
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
using G1Affine = Nethermind.Crypto.Bls.P1Affine;

namespace Nethermind.BeaconChain.Attestations;

/// <summary>Joins the <c>beacon_aggregate_and_proof</c> topic of every fork, checks its gossip rules and has fork choice apply the aggregates that pass them.</summary>
/// <remarks>
/// The rules needing no beacon state run as a message arrives; the others run on the beacon sync worker (<see cref="Apply(IForkChoiceState, SignedAggregateAndProof)"/>).
/// An aggregate is marked seen only once fork choice accepted it, its aggregator included: a forged one would otherwise suppress the real one.
/// p2p-interface.md validate_beacon_aggregate_and_proof_gossip reads the committees, the domain and the keys from
/// <c>store.block_states[get_head(store).root]</c>, so an aggregate for a target of another shuffling than the head's is authenticated
/// with the head's checkpoint state first, even when a state of its target is held; only then does fork choice build a state for the target,
/// at most one per aggregator and <see cref="MaxOffHeadBuildsPerEpoch"/> per epoch. No rule makes fork choice replay blocks.
/// </remarks>
public sealed class AggregateAttestations : IAggregateAttestations
{
    // p2p-interface.md Seen: retain two epochs of TARGET_AGGREGATORS_PER_COMMITTEE aggregators per committee and slot.
    private static readonly int SeenAggregatorCacheSize = 2 * (int)Presets.SlotsPerEpoch * Presets.MaxCommitteesPerSlot * (int)Presets.TargetAggregatorsPerCommittee;

    // p2p-interface.md Seen: retain two epochs of two distinct votes per committee; eviction only permits repeat verification.
    private static readonly int SeenDataCacheSize = 4 * (int)Presets.SlotsPerEpoch * Presets.MaxCommitteesPerSlot;
    private const int SeenBitsPerData = (int)Presets.TargetAggregatorsPerCommittee;

    /// <summary>The most held, uncached blocks decoded per slot for an aggregate's payload claim.</summary>
    private const int VotedBlockSlotReadsPerSlot = 16;

    /// <summary>Registry walks a slot may spend on committee counts of epochs outside the current and previous one.</summary>
    public const int MaxOutOfWindowCommitteeScansPerSlot = 2;

    /// <summary>A sibling of a decision block can carry the same RANDAO reveal and so the same committees; such a target is rare, and each costs a whole state.</summary>
    private const int MaxOffHeadBuildsPerEpoch = 2;

    private static readonly StringLabel GossipAggregateRejected = new("gossip_aggregate");

    private readonly IBeaconSyncOrchestrator _orchestrator;
    private readonly PubkeyCache _pubkeys;
    private readonly CommitteeCacheLru _committees;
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

    // Written and read only on the worker.
    private readonly List<(Hash256 Head, ulong Epoch, int Count)> _committeeCounts = [];
    private ulong _outOfWindowCommitteeScanSlot;
    private int _outOfWindowCommitteeScans;

    private ulong _offHeadBuildEpoch;
    private int _offHeadBuilds;

    /// <summary>The target epoch and aggregator of each aggregate that cost one of <see cref="_offHeadBuilds"/>, so one selected aggregator cannot spend them all.</summary>
    /// <remarks>Keyed as p2p-interface.md keys its first-aggregate-per-aggregator rule, so a previous-epoch duty does not use up a current-epoch one.</remarks>
    private readonly HashSet<(ulong TargetEpoch, ulong AggregatorIndex)> _offHeadAggregators = [];

    private readonly record struct AggregatorProof(ulong AggregatorIndex, BlsSignature SelectionProof, Hash256 MessageRoot, BlsSignature Signature);

    /// <summary>How many times the committee count of an aggregate's epoch was computed by walking the registry.</summary>
    public int CommitteeCountScans { get; private set; }

    /// <param name="store">Where the block an aggregate votes for is read from.</param>
    /// <param name="failedBlocks">Roots known to have failed block validation.</param>
    /// <param name="headers">Answers from the published fork-choice snapshot whether a block descends from the finalized checkpoint.</param>
    public AggregateAttestations(IGossipRouter gossip, IBeaconSyncOrchestrator orchestrator, PubkeyCache pubkeys, CommitteeCacheLru committees, BeaconChainSpec spec, SlotClock slotClock,
        BeaconChainStore store, FailedBlockRoots failedBlocks, ColumnGossipRouter headers, ILogManager logManager)
    {
        _orchestrator = orchestrator;
        _pubkeys = pubkeys;
        _committees = committees;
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

    /// <inheritdoc/>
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

    /// <summary>Authenticates the aggregator and the aggregate against the head's committees, then applies the aggregate with <c>on_attestation</c>. Use it only on the beacon sync worker.</summary>
    /// <exception cref="ForkChoiceException">The aggregate breaks a gossip rule, cannot be checked now, or is refused by fork choice; nothing is applied.</exception>
    public void Apply(IForkChoiceState state, SignedAggregateAndProof signed)
    {
        AggregateAndProof message = signed.Message!;
        Attestation aggregate = message.Aggregate!;
        bool verified = Verify(state, aggregate.Data!, aggregate.AggregationBits!, aggregate.CommitteeBits!, aggregate.Signature, gloasContainer: false,
            new AggregatorProof(message.AggregatorIndex, message.SelectionProof, SszRoots.HashTreeRoot(message), signed.Signature));
        state.OnAttestation(aggregate, isFromBlock: false, verifySignature: !verified);
    }

    /// <inheritdoc cref="Apply(IForkChoiceState, SignedAggregateAndProof)"/>
    public void Apply(IForkChoiceState state, SignedAggregateAndProofGloas signed)
    {
        AggregateAndProofGloas message = signed.Message!;
        AttestationGloas aggregate = message.Aggregate!;
        bool verified = Verify(state, aggregate.Data!, aggregate.AggregationBits!, aggregate.CommitteeBits!, aggregate.Signature, gloasContainer: true,
            new AggregatorProof(message.AggregatorIndex, message.SelectionProof, SszRoots.HashTreeRoot(message), signed.Signature));
        state.OnAttestation(aggregate, isFromBlock: false, verifySignature: !verified);
    }

    /// <returns>Whether the aggregate signature verified against the committees of its target, so fork choice need not verify it again.</returns>
    private bool Verify(IForkChoiceState state, AttestationData data, BitArray aggregationBits, BitArray committeeBits, BlsSignature signature, bool gloasContainer, AggregatorProof proof)
    {
        CheckpointRef target = CheckpointRef.From(data.Target!);
        Hash256 blockRoot = data.BeaconBlockRoot!;
        if (state.GetBlockSlot(blockRoot) is not { } blockSlot)
            throw new ForkChoiceException($"Attestation head block {blockRoot} is unknown to fork choice");
        CheckCommitteeRange(state, committeeBits, target.Epoch);
        state.ValidateAttestation(data, isFromBlock: false);

        ForkedBeaconState headState = state.GetHeldHeadCheckpointState(target, out bool hasTargetShuffling);
        VerifySignatures(headState, data, aggregationBits, committeeBits, signature, proof);
        bool targetStateHeld = state.IsCheckpointStateHeld(target);
        if (!hasTargetShuffling && !targetStateHeld)
            TakeOffHeadBuild(state, target, proof.AggregatorIndex);

        // p2p-interface.md beacon_aggregate_and_proof: IGNORE unless the finalized checkpoint is an ancestor of the voted block.
        if (!state.DescendsFromFinalized(blockRoot))
            throw new ForkChoiceException($"Aggregate head block {blockRoot} does not descend from the finalized checkpoint");
        if (data.Index != 0 && (gloasContainer || _spec.IsGloasSlot(data.Slot)))
            CheckPayloadStatus(state, data, blockSlot);
        // Fork choice replays blocks to regenerate a state that is not held, which gossip must not cause.
        if (!targetStateHeld)
            state.GetHeldBlockState(target.Root);
        return hasTargetShuffling;
    }

    private void CheckCommitteeRange(IForkChoiceState state, BitArray committeeBits, ulong epoch)
    {
        int index = 0;
        while (index < committeeBits.Length && !committeeBits[index]) index++;
        if (index == 0) return;

        ForkedBeaconState headState = state.GetHeldHeadState();
        Hash256 head = state.GetCachedHeadRoot();
        int count = -1;
        foreach ((Hash256 Head, ulong Epoch, int Count) entry in _committeeCounts)
        {
            if (entry.Head == head && entry.Epoch == epoch)
            {
                count = entry.Count;
                break;
            }
        }
        if (count < 0)
        {
            // The sender names the epoch: one outside the window is scanned within a slot budget and kept out of the memo, so it can
            // neither evict the window's entries nor exceed the budget; past it the epoch IGNORE that follows refuses the message.
            ulong currentSlot = state.CurrentSlot;
            ulong currentEpoch = BeaconStateAccessors.ComputeEpochAtSlot(currentSlot);
            bool inWindow = epoch == currentEpoch || epoch + 1 == currentEpoch;
            if (!inWindow)
            {
                if (_outOfWindowCommitteeScanSlot != currentSlot)
                {
                    _outOfWindowCommitteeScanSlot = currentSlot;
                    _outOfWindowCommitteeScans = 0;
                }
                if (_outOfWindowCommitteeScans >= MaxOutOfWindowCommitteeScansPerSlot) return;
                _outOfWindowCommitteeScans++;
            }

            CommitteeCountScans++;
            int active = 0;
            foreach (Validator validator in headState.ReadOnlyValidators)
                if (validator.IsActiveValidator(epoch)) active++;
            count = CommitteeCache.GetCommitteeCountPerSlot(active);
            if (inWindow)
            {
                if (_committeeCounts.Count == CommitteeCacheLru.DefaultCapacity)
                    _committeeCounts.RemoveAt(0);
                _committeeCounts.Add((head, epoch, count));
            }
        }
        // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The committee index is within the expected range".
        if (index >= count)
            throw new ForkChoiceException($"Committee index {index} is out of range at epoch {epoch}") { RejectGossip = true };
    }

    // p2p-interface.md beacon_aggregate_and_proof: authenticate committee membership and all three signatures before applying votes.
    private void VerifySignatures(ForkedBeaconState state, AttestationData data, BitArray aggregationBits, BitArray committeeBits, BlsSignature signature, AggregatorProof proof)
    {
        ulong slot = data.Slot;
        ulong targetEpoch = data.Target!.Epoch;
        CommitteeCache epochCommittees = _committees.GetOrBuild(state, targetEpoch);
        IndexedVote vote;
        try
        {
            vote = IndexedVote.FromCommittees(state, epochCommittees, data, aggregationBits, committeeBits, signature);
        }
        catch (BeaconStateException e)
        {
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The committee index is within the expected range"; "[REJECT] The number of aggregation bits matches the committee size".
            throw new ForkChoiceException(e.Message) { RejectGossip = true };
        }

        // get_attesting_indices has already refused committee bits naming no committee or one out of range.
        int committeeIndex = 0;
        while (!committeeBits[committeeIndex])
            committeeIndex++;

        ReadOnlySpan<int> committee = epochCommittees.GetBeaconCommittee(slot, committeeIndex);
        if (!BeaconStateAccessors.IsAggregator(committee.Length, proof.SelectionProof))
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The selection proof selects the validator as an aggregator".
            throw new ForkChoiceException($"Validator {proof.AggregatorIndex} is not selected as an aggregator for slot {slot}") { RejectGossip = true };
        if (proof.AggregatorIndex > int.MaxValue || !committee.Contains((int)proof.AggregatorIndex))
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The aggregator is a member of the committee".
            throw new ForkChoiceException($"Aggregator {proof.AggregatorIndex} is not a member of committee {committeeIndex} at slot {slot}") { RejectGossip = true };
        ReadOnlySpan<Validator> validators = state.ReadOnlyValidators;
        if (!_pubkeys.HasKeys([proof.AggregatorIndex], validators.Length) || !_pubkeys.HasKeys(vote.AttestingIndices, validators.Length))
            throw new ForkChoiceException("Validator public key cache is incomplete");
        if (!SignatureSets.TryGetValidatorKey(_pubkeys, validators, proof.AggregatorIndex, out G1Affine key))
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The selection proof signature is valid".
            throw new ForkChoiceException($"Aggregator {proof.AggregatorIndex} has no valid public key") { RejectGossip = true };

        // compute_signing_root(slot, domain): hash_tree_root of a uint64 is its little-endian chunk.
        Span<byte> slotRoot = stackalloc byte[32];
        slotRoot.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(slotRoot, slot);
        Hash256 selectionRoot = Domains.ComputeSigningRoot(new Hash256(slotRoot), state.GetDomain(DomainType.SelectionProof, targetEpoch));
        Hash256 aggregatorRoot = Domains.ComputeSigningRoot(proof.MessageRoot, state.GetDomain(DomainType.AggregateAndProof, targetEpoch));

        BlockSignatureBatch batch = new(_pubkeys.SignatureVerifier);
        if (!BlockSignatureBatch.Verify(_pubkeys.SignatureVerifier, key, proof.SelectionProof, selectionRoot, batch.Defer("Aggregate selection proof is invalid"))
            || !BlockSignatureBatch.Verify(_pubkeys.SignatureVerifier, key, proof.Signature, aggregatorRoot, batch.Defer("Aggregator signature is invalid"))
            || !vote.IsValid(state, _pubkeys, verifySignature: true, batch.Defer("Aggregate signature is invalid")))
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The aggregate signature is valid".
            throw new ForkChoiceException("Aggregate indices or signatures are invalid") { RejectGossip = true };

        try
        {
            batch.Verify();
        }
        catch (BeaconStateException e)
        {
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The selection proof signature is valid"; "[REJECT] The aggregator signature is valid".
            throw new ForkChoiceException(e.Message) { RejectGossip = true };
        }
    }

    private void TakeOffHeadBuild(IForkChoiceState state, CheckpointRef target, ulong aggregatorIndex)
    {
        ulong epoch = BeaconStateAccessors.ComputeEpochAtSlot(state.CurrentSlot);
        if (epoch != _offHeadBuildEpoch)
        {
            _offHeadBuildEpoch = epoch;
            _offHeadBuilds = 0;
            _offHeadAggregators.Clear();
        }

        if (_offHeadBuilds == MaxOffHeadBuildsPerEpoch || !_offHeadAggregators.Add((target.Epoch, aggregatorIndex)))
            throw new ForkChoiceException($"Aggregate target {target} has another shuffling than the head's target, and this epoch's builds for those are spent");

        _offHeadBuilds++;
    }

    // gloas/p2p-interface.md verify_attestation_payload_status: REJECT invalidated payloads, IGNORE optimistic payloads.
    private static void CheckPayloadStatus(IForkChoiceState state, AttestationData data, ulong blockSlot)
    {
        if (blockSlot == data.Slot)
            // ethereum/consensus-specs gloas/p2p-interface.md: "[REJECT] For same-slot attestations, the payload cannot yet be present".
            throw new ForkChoiceException($"Attestation for slot {data.Slot} votes for the payload of a block from its own slot") { RejectGossip = true };
        ExecutionStatus status = state.GetGloasPayloadStatus(data.BeaconBlockRoot!);
        if (status == ExecutionStatus.Invalid)
            throw new ForkChoiceException($"Attestation votes for the invalidated payload of {data.BeaconBlockRoot}") { RejectGossip = true };
        if (status != ExecutionStatus.Valid)
            throw new ForkChoiceException($"Attestation votes for the optimistic payload of {data.BeaconBlockRoot}");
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
                state => aggregates.Apply(state, signed));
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
                state => aggregates.Apply(state, signed));
        }
    }
}
