// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Snappier;

namespace Nethermind.BeaconChain.ValidatorApi.AttesterDuties;

/// <summary>Serves <see cref="IAttesterApi"/> from the head the import worker last published (<see cref="ValidatorApiHead"/>).</summary>
/// <remarks>
/// A submitted attestation is checked as gossip against the head snapshot on the calling thread by <see cref="SingleAttestationValidator"/>,
/// which also adds it to the <see cref="AttestationPool"/> aggregates are served from, admitted to the worker's bounded fork-choice queue,
/// and then published. A submitted Gloas-slot attestation is refused as a submission failure.
/// </remarks>
public sealed class AttesterApi(
    BeaconChainSpec spec,
    SlotClock slotClock,
    CommitteeCacheLru committeeCache,
    BeaconSyncOrchestrator orchestrator,
    SingleAttestationValidator attestationValidator,
    ValidatorApiHead apiHead) : IAttesterApi
{
    // This is an API work budget, not the block's MAX_ATTESTATIONS_ELECTRA limit of aggregated attestations.
    internal const int MaxAttestationsPerRequest = 128;

    private readonly Lock _submissionLock = new();
    private readonly HashSet<(ulong Epoch, ulong Attester)> _acceptedAttestations = [];
    private ulong _acceptedEpoch;
    private readonly ConditionalWeakTable<BeaconStateFulu, Lazy<Checkpoint>> _unrealizedJustification = [];

    /// <inheritdoc/>
    public ValueTask<DutiesResult<AttesterDuty>> GetAttesterDuties(ulong epoch, IReadOnlyList<ulong> validatorIndices, CancellationToken cancellationToken)
    {
        apiHead.RequireDutyEpoch(epoch);
        (HeadSnapshot head, ForkedBeaconState state) = apiHead.RequireHeadState();
        ulong headEpoch = BeaconStateAccessors.ComputeEpochAtSlot(state.Slot);
        // MIN_SEED_LOOKAHEAD: a state knows the shufflings of its previous, current and next epochs.
        if (epoch > headEpoch + 1) throw ValidatorApiHead.NotReady($"The head at epoch {headEpoch} is too far behind to know the committees of epoch {epoch}.");
        if (epoch + 1 < headEpoch) throw ValidatorApiHead.InvalidRequest($"Epoch {epoch} is before the previous epoch of the head at epoch {headEpoch}.");

        CommitteeCache committees = state.GetCommittees(committeeCache, epoch);
        ReadOnlySpan<Validator> validators = state.Validators;
        HashSet<ulong> wanted = [.. validatorIndices];
        List<AttesterDuty> duties = [];
        ulong startSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch);
        for (ulong slot = startSlot; slot < startSlot + Presets.SlotsPerEpoch; slot++)
        {
            for (int committeeIndex = 0; committeeIndex < committees.CommitteesPerSlot; committeeIndex++)
            {
                ReadOnlySpan<int> committee = committees.GetBeaconCommittee(slot, committeeIndex);
                for (int position = 0; position < committee.Length; position++)
                {
                    int validatorIndex = committee[position];
                    if (wanted.Contains((ulong)validatorIndex))
                        duties.Add(new AttesterDuty(validators[validatorIndex].Pubkey, (ulong)validatorIndex, (ulong)committeeIndex, (ulong)committee.Length,
                            (ulong)committees.CommitteesPerSlot, (ulong)position, slot));
                }
            }
        }

        return new(new DutiesResult<AttesterDuty>(ValidatorApiHead.DependentRoot(head, state, epoch), !head.ExecutionInSync, duties));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// phase0/validator.md "Attestation data" reads the head state advanced to <paramref name="slot"/>. Within the head's epoch
    /// advancing changes neither checkpoint; across one boundary, <c>process_justification_and_finalization</c> runs once on the
    /// head's participation, which is the source computed here. A head further behind is refused rather than advanced.
    /// </remarks>
    public ValueTask<AttestationData> ProduceAttestationData(ulong slot, ulong committeeIndex, CancellationToken cancellationToken)
    {
        ulong epoch = spec.GetEpoch(slot);
        apiHead.RefuseGloas(epoch);
        (ulong earliestSlot, ulong latestSlot) = attestationValidator.CurrentSlots();
        if (slot < earliestSlot || slot > latestSlot) throw ValidatorApiHead.InvalidRequest($"Slot {slot} is not the current slot {slotClock.CurrentSlot}.");
        (HeadSnapshot head, ForkedBeaconState.OfFulu headState) = apiHead.RequireFuluHeadState();
        BeaconStateFulu state = headState.State;
        SyncingStatus status = apiHead.Status(head);
        if (status.IsOptimistic) throw ValidatorApiHead.NotReady("The head's execution payload is not yet verified.");
        if (status.IsSyncing) throw ValidatorApiHead.NotReady("The consensus head is more than an epoch behind the current slot.");
        if (slot < status.HeadSlot) throw ValidatorApiHead.InvalidRequest($"Slot {slot} is before the head at slot {status.HeadSlot}.");

        ulong headEpoch = state.GetCurrentEpoch();
        Checkpoint source = epoch == headEpoch ? state.CurrentJustifiedCheckpoint!
            : epoch == headEpoch + 1 ? _unrealizedJustification.GetValue(state,
                static snapshot => new(() => EpochProcessing.ComputeJustificationAndFinalization(snapshot, new EpochCache()).CurrentJustifiedCheckpoint)).Value
            : throw ValidatorApiHead.NotReady($"The head state at epoch {headEpoch} is not advanced to epoch {epoch}.");
        return new(new AttestationData
        {
            Slot = slot,
            BeaconBlockRoot = head.Status.HeadRoot,
            Source = new Checkpoint { Epoch = source.Epoch, Root = source.Root },
            Target = new Checkpoint { Epoch = epoch, Root = ValidatorApiHead.BlockRootAtSlot(head, headState, BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch)) },
        });
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Applies the electra/p2p-interface.md <c>beacon_attestation_{subnet_id}</c> checks against the head snapshot, including
    /// suppression of accepted attester/epoch pairs. Fork choice checks the vote again on the worker against its target state,
    /// so a vote whose committee differs there is not counted.
    /// </remarks>
    public ValueTask<IReadOnlyList<SubmissionFailure>> SubmitAttestations(IReadOnlyList<SingleAttestation> attestations, CancellationToken cancellationToken)
    {
        if (attestations.Count > MaxAttestationsPerRequest) throw ValidatorApiHead.InvalidRequest($"At most {MaxAttestationsPerRequest} attestations may be submitted at once.");
        cancellationToken.ThrowIfCancellationRequested();
        if (!_submissionLock.TryEnter()) throw ValidatorApiHead.NotReady("The node is already verifying an attestation submission. Retry later.");
        try
        {
            HeadSnapshot head = apiHead.RequireFuluHeadState().Head;
            if (head.ForkChoice is null) throw ValidatorApiHead.NotReady("The node has no fork-choice view yet.");

            ulong earliestEpoch = spec.GetEpoch(attestationValidator.CurrentSlots().Earliest);
            if (_acceptedEpoch != earliestEpoch)
            {
                _acceptedAttestations.RemoveWhere(pair => pair.Epoch + 1 < earliestEpoch);
                _acceptedEpoch = earliestEpoch;
            }

            List<SubmissionFailure> failures = [];
            for (int i = 0; i < attestations.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SingleAttestation attestation = attestations[i];
                if (attestation.Data is { } data && spec.GetEpoch(data.Slot) is var epoch && epoch >= spec.GloasForkEpoch)
                {
                    failures.Add(new SubmissionFailure(i, $"Epoch {epoch} is a Gloas epoch; this node serves attestations up to Fulu."));
                    continue;
                }

                bool accepted = attestation.Data?.Target is { } target && _acceptedAttestations.Contains((target.Epoch, attestation.AttesterIndex));
                AttestationCheck check = attestationValidator.Check(attestation, subnet: null, verifySignature: !accepted);
                if (accepted && check.Refusal is null) continue;
                string? refusal = check.Refusal
                    ?? (orchestrator.QueueGossipAttestation(check.Vote!) ? Publish(attestation, check.Subnet) : "The local attestation queue is full. Retry later.");
                if (refusal is null)
                    _acceptedAttestations.Add((attestation.Data!.Target!.Epoch, attestation.AttesterIndex));
                else
                    failures.Add(new SubmissionFailure(i, refusal));
            }

            return new(failures);
        }
        finally
        {
            _submissionLock.Exit();
        }
    }

    /// <returns>Why the attestation was not published, or <c>null</c>.</returns>
    private string? Publish(SingleAttestation attestation, ulong subnet) =>
        apiHead.Publish(GossipTopics.Topic(ForkDigest.Compute(spec, spec.GetEpoch(attestation.Data!.Slot)), GossipTopics.BeaconAttestationTopicNames[subnet]),
            Snappy.CompressToArray(SingleAttestation.Encode(attestation)), "attestation");
}
