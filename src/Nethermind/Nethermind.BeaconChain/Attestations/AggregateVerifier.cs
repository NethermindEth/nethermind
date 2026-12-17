// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Collections;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using G1Affine = Nethermind.Crypto.Bls.P1Affine;

namespace Nethermind.BeaconChain.Attestations;

/// <inheritdoc/>
/// <remarks>
/// p2p-interface.md validate_beacon_aggregate_and_proof_gossip reads the committees, the domain and the keys from
/// <c>store.block_states[get_head(store).root]</c>, so an aggregate for a target of another shuffling than the head's is authenticated
/// with the head's checkpoint state first, even when a state of its target is held; only then does fork choice build a state for the target,
/// at most one per aggregator and <see cref="MaxOffHeadBuildsPerEpoch"/> per epoch. No rule makes fork choice replay blocks.
/// </remarks>
public sealed class AggregateVerifier(BeaconChainSpec spec, PubkeyCache pubkeys, CommitteeCacheLru committees) : IAggregateVerifier
{
    /// <summary>Registry walks a slot may spend on committee counts of epochs outside the current and previous one.</summary>
    public const int MaxOutOfWindowCommitteeScansPerSlot = 2;

    /// <summary>A sibling of a decision block can carry the same RANDAO reveal and so the same committees; such a target is rare, and each costs a whole state.</summary>
    private const int MaxOffHeadBuildsPerEpoch = 2;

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

    /// <inheritdoc/>
    public void Apply(IForkChoiceState state, SignedAggregateAndProof signed)
    {
        AggregateAndProof message = signed.Message!;
        Attestation aggregate = message.Aggregate!;
        bool verified = Verify(state, aggregate.Data!, aggregate.AggregationBits!, aggregate.CommitteeBits!, aggregate.Signature, gloasContainer: false,
            new AggregatorProof(message.AggregatorIndex, message.SelectionProof, SszRoots.HashTreeRoot(message), signed.Signature));
        state.OnAttestation(aggregate, isFromBlock: false, verifySignature: !verified);
    }

    /// <inheritdoc/>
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
        if (data.Index != 0 && (gloasContainer || spec.IsGloasSlot(data.Slot)))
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
        CommitteeCache epochCommittees = committees.GetOrBuild(state, targetEpoch);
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
        if (!pubkeys.HasKeys([proof.AggregatorIndex], validators.Length) || !pubkeys.HasKeys(vote.AttestingIndices, validators.Length))
            throw new ForkChoiceException("Validator public key cache is incomplete");
        if (!SignatureSets.TryGetValidatorKey(pubkeys, validators, proof.AggregatorIndex, out G1Affine key))
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The selection proof signature is valid".
            throw new ForkChoiceException($"Aggregator {proof.AggregatorIndex} has no valid public key") { RejectGossip = true };

        // compute_signing_root(slot, domain): hash_tree_root of a uint64 is its little-endian chunk.
        Span<byte> slotRoot = stackalloc byte[32];
        slotRoot.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(slotRoot, slot);
        Hash256 selectionRoot = Domains.ComputeSigningRoot(new Hash256(slotRoot), state.GetDomain(DomainType.SelectionProof, targetEpoch));
        Hash256 aggregatorRoot = Domains.ComputeSigningRoot(proof.MessageRoot, state.GetDomain(DomainType.AggregateAndProof, targetEpoch));

        BlockSignatureBatch batch = new(pubkeys.SignatureVerifier);
        if (!BlockSignatureBatch.Verify(pubkeys.SignatureVerifier, key, proof.SelectionProof, selectionRoot, batch.Defer("Aggregate selection proof is invalid"))
            || !BlockSignatureBatch.Verify(pubkeys.SignatureVerifier, key, proof.Signature, aggregatorRoot, batch.Defer("Aggregator signature is invalid"))
            || !vote.IsValid(state, pubkeys, verifySignature: true, batch.Defer("Aggregate signature is invalid")))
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
}
