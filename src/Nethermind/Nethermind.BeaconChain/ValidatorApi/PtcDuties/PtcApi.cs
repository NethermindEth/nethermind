// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Snappier;

namespace Nethermind.BeaconChain.ValidatorApi.PtcDuties;

/// <summary>Serves <see cref="IPtcApi"/> from the head the import worker last published (<see cref="ValidatorApiHead"/>).</summary>
/// <remarks>
/// A submitted vote goes through the <c>payload_attestation_message</c> checks a gossip vote does: the stateless ones in
/// <see cref="IGossipRouter"/> on the calling thread, then its signature on the worker, which counts it in fork choice. It is published once
/// accepted, whether or not the call still waits for the verdict, as a resubmission of a counted vote is ignored. An accepted vote whose
/// publication failed is held while gossip still takes its slot, and published when it is submitted again.
/// </remarks>
public sealed class PtcApi(
    BeaconChainSpec spec,
    SlotClock slotClock,
    BeaconChainStore store,
    BeaconSyncOrchestrator orchestrator,
    IGossipRouter gossip,
    IGossipSeen gossipSeen,
    ExecutionPayloadArrivals payloadArrivals,
    GloasCustodySamplingAvailability dataAvailability,
    ValidatorApiHead apiHead) : IPtcApi
{
    /// <summary>The longest a submitted vote waits for the worker's verdict: what is left of the slot once votes are due.</summary>
    private readonly TimeSpan _verdictTimeout = TimeSpan.FromMilliseconds(spec.GetSlotComponentMilliseconds(Presets.BasisPoints - GloasTiming.PayloadAttestationDueBps));

    private readonly ConcurrentDictionary<(ulong Slot, ulong ValidatorIndex), byte[]> _unpublished = new();

    /// <inheritdoc/>
    /// <remarks>gloas/validator.md <c>get_ptc_assignment</c>. The committees of the fork epoch come from the upgrade to Gloas, so they are not known before it.</remarks>
    public ValueTask<DutiesResult<PtcDuty>> GetPtcDuties(ulong epoch, IReadOnlyList<ulong> validatorIndices, CancellationToken cancellationToken)
    {
        (HeadSnapshot head, ForkedBeaconState.OfGloas headState) = apiHead.RequireGloasDutyHeadState(epoch);
        ReadOnlySpan<Validator> validators = headState.ReadOnlyValidators;
        HashSet<ulong> wanted = [.. validatorIndices];
        List<PtcDuty> duties = [];
        ulong startSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch);
        for (ulong slot = startSlot; slot < startSlot + Presets.SlotsPerEpoch; slot++)
        {
            foreach (ulong validatorIndex in headState.State.GetPtc(slot, spec).Indices!)
            {
                // A validator can hold several seats of one committee, which its one vote fills.
                if (wanted.Remove(validatorIndex)) duties.Add(new PtcDuty(validators[(int)validatorIndex].Pubkey, validatorIndex, slot));
            }
        }

        // beacon-APIs getPtcDuties: the upgrade's own state decides the committees of the fork epoch.
        Hash256 dependentRoot = epoch == spec.GloasForkEpoch
            ? ValidatorApiHead.BlockRootAtSlot(head, headState, startSlot == 0 ? 0 : startSlot - 1)
            : ValidatorApiHead.DependentRoot(head, headState, epoch);
        return new(new DutiesResult<PtcDuty>(dependentRoot, !head.ExecutionInSync, duties));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// gloas/validator.md "Payload timeliness attestation". The answer is what the node knows now, so a payload or blob data still missing
    /// may arrive until the vote is due. A payload fork choice holds had its blob data checked at import.
    /// </remarks>
    public ValueTask<PayloadAttestationData?> ProducePayloadAttestationData(ulong slot, CancellationToken cancellationToken)
    {
        if (!spec.IsGloasSlot(slot)) throw ValidatorApiHead.InvalidRequest($"Slot {slot} is before the Gloas fork.");
        if (slot != slotClock.CurrentSlot) throw ValidatorApiHead.InvalidRequest($"Slot {slot} is not the current slot {slotClock.CurrentSlot}.");
        HeadSnapshot head = apiHead.RequireHeadState().Head;
        SyncingStatus status = apiHead.Status(head);
        if (status.IsOptimistic) throw ValidatorApiHead.NotReady("The head's execution payload is not yet verified.");
        if (status.IsSyncing) throw ValidatorApiHead.NotReady("The consensus head is more than an epoch behind the current slot.");
        if (head.ForkChoice is not { } forkChoice) throw ValidatorApiHead.NotReady("The node has no fork-choice view yet.");
        if (BlockAt(slot, forkChoice.Nodes, head.Status.HeadRoot!) is not { } block) return new((PayloadAttestationData?)null);

        return new(new PayloadAttestationData
        {
            BeaconBlockRoot = block.Root,
            Slot = slot,
            PayloadPresent = payloadArrivals.ArrivedBefore(block.Root, slotClock.DeadlineMilliseconds(slot, GloasTiming.PayloadDueBps)),
            BlobDataAvailable = block.PayloadHeld || IsDataAvailable(block.Root),
        });
    }

    /// <returns>The block at <paramref name="slot"/>, the head where the proposer made several, or <c>null</c> when none was seen.</returns>
    private static ForkChoiceSnapshotNode? BlockAt(ulong slot, IReadOnlyList<ForkChoiceSnapshotNode> nodes, Hash256 headRoot)
    {
        ForkChoiceSnapshotNode? block = null;
        foreach (ForkChoiceSnapshotNode node in nodes)
        {
            if (node.Slot == slot && (block is null || node.Root == headRoot)) block = node;
        }

        return block;
    }

    private bool IsDataAvailable(Hash256 blockRoot) =>
        store.TryGetForkedBlock(blockRoot, out ForkedSignedBeaconBlock? block)
        && block is ForkedSignedBeaconBlock.OfGloas { Block.Message.Body.SignedExecutionPayloadBid.Message: { } bid }
        && dataAvailability.IsDataAvailable(blockRoot, bid);

    /// <inheritdoc/>
    /// <remarks>A vote ignored because one of its validator for the slot is counted already is neither published again nor refused.</remarks>
    /// <exception cref="BeaconNodeApiException"><see cref="BeaconNodeApiError.NotReady"/> before gossip has started.</exception>
    public async ValueTask<IReadOnlyList<SubmissionFailure>> SubmitPayloadAttestations(IReadOnlyList<PayloadAttestationMessage> votes, CancellationToken cancellationToken)
    {
        if (!orchestrator.GossipStarted) throw ValidatorApiHead.NotReady("Gossip has not started yet; the node is still catching up.");
        foreach (((ulong Slot, ulong ValidatorIndex) held, _) in _unpublished)
        {
            if (held.Slot + 1 < slotClock.CurrentSlot) _unpublished.TryRemove(held, out _);
        }

        Task<string?>[] submissions = new Task<string?>[votes.Count];
        for (int i = 0; i < submissions.Length; i++) submissions[i] = SubmitVote(votes[i], cancellationToken);
        string?[] refusals = await Task.WhenAll(submissions);

        List<SubmissionFailure> failures = [];
        for (int i = 0; i < refusals.Length; i++)
        {
            if (refusals[i] is { } refusal) failures.Add(new SubmissionFailure(i, refusal));
        }

        return failures;
    }

    /// <returns>Why the vote was not published, or <c>null</c>.</returns>
    private async Task<string?> SubmitVote(PayloadAttestationMessage vote, CancellationToken cancellationToken)
    {
        if (vote.Data is not { BeaconBlockRoot: not null } data) return "The payload attestation has no data.";

        byte[] compressed = Snappy.CompressToArray(PayloadAttestationMessage.Encode(vote));
        (ulong Slot, ulong ValidatorIndex) held = (data.Slot, vote.ValidatorIndex);
        TaskCompletionSource<MessageValidity> verdictGiven = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GossipVerdict verdict = new(verdictGiven.TrySetResult, null);
        MessageValidity checkedHere = gossip.Handle(GossipTopics.PayloadAttestationMessage, gloasTopic: true, compressed, verdict, source: null);
        if (!verdict.IsHandedOff) verdict.Complete(checkedHere);

        try
        {
            return await PublishOnceChecked().WaitAsync(_verdictTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return "The node did not finish checking the payload attestation in time; it is published if accepted later.";
        }

        // Runs to the verdict even when the call stops waiting for it.
        async Task<string?> PublishOnceChecked() => await verdictGiven.Task switch
        {
            MessageValidity.Ignored when gossipSeen.GetSettledPayloadAttestationValidity(vote) == MessageValidity.Ignored =>
                _unpublished.TryGetValue(held, out byte[]? unpublished) && unpublished.AsSpan().SequenceEqual(compressed) ? Publish() : null,
            MessageValidity.Accepted => Publish(),
            MessageValidity.Rejected => "The payload attestation fails a payload_attestation_message gossip rule.",
            MessageValidity.Throttled => "The node is too busy to check the payload attestation.",
            _ => "The payload attestation cannot be checked now, such as for a block the node does not know or a slot other than the current one.",
        };

        string? Publish()
        {
            string? refusal = apiHead.Publish(GossipTopics.Topic(ForkDigest.Compute(spec, spec.GetEpoch(data.Slot)), GossipTopics.PayloadAttestationMessage), compressed, "payload attestation");
            if (refusal is null) _unpublished.TryRemove(held, out _);
            else _unpublished[held] = compressed;
            return refusal;
        }
    }
}
