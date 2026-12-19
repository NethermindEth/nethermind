// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Snappier;

namespace Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;

/// <summary>Serves <see cref="IAggregatorApi"/> from the attestations the node validated and the gossip checks it runs.</summary>
/// <remarks>
/// A submitted aggregate goes through the <c>beacon_aggregate_and_proof</c> checks a gossip aggregate does: the stateless ones in
/// <see cref="AggregateAttestations"/> on the calling thread, then the aggregator's and the aggregate's on the worker, which feeds it to fork
/// choice. The aggregate is published once accepted, whether or not the call still waits for the verdict, which it does for at most a third
/// of a slot: one accepted later is in fork choice and marked seen, so it would otherwise never reach peers, as a resubmission is ignored.
/// An accepted aggregate whose publication failed is held while gossip still takes its epoch, and published when it is submitted again.
/// </remarks>
public sealed class AggregatorApi(
    BeaconChainSpec spec,
    SlotClock slotClock,
    HeadSnapshotHolder headSnapshots,
    BeaconSyncOrchestrator orchestrator,
    IGossipRouter gossip,
    AttestationPool attestationPool,
    AttestationSubnets attestationSubnets,
    IAggregateAttestations aggregateAttestations,
    ValidatorApiHead apiHead) : IAggregatorApi
{
    /// <summary>The longest a submitted aggregate waits for the worker's verdict: a third of a slot, so an aggregate due two thirds into its slot is still published within it.</summary>
    private readonly TimeSpan _aggregateVerdictTimeout = TimeSpan.FromMilliseconds(spec.SecondsPerSlot * 1000 * GloasTiming.AttestationDueBps / Presets.BasisPoints);

    // Accepted aggregates whose publication failed, by target epoch and aggregator, as gossip marks an aggregator seen.
    private readonly ConcurrentDictionary<(ulong TargetEpoch, ulong AggregatorIndex), byte[]> _unpublished = new();

    /// <inheritdoc/>
    /// <remarks>
    /// An aggregator's subnet is joined from <see cref="AttestationSubnets.JoinLeadSlots"/> before its slot until the slot has passed
    /// (<see cref="AttestationSubnets"/>); a subscription that does not aggregate needs nothing joined, as its attestation is published by
    /// fanout. A subscription for a slot that has passed is ignored.
    /// </remarks>
    /// <exception cref="BeaconNodeApiException">
    /// <see cref="BeaconNodeApiError.InvalidRequest"/> for a committee outside its slot's committee count or a slot after the next epoch,
    /// and <see cref="BeaconNodeApiError.NotSupported"/> for a Gloas slot; then nothing is subscribed.
    /// </exception>
    public ValueTask SubscribeToBeaconCommittees(IReadOnlyList<BeaconCommitteeSubscription> subscriptions, CancellationToken cancellationToken)
    {
        ulong currentSlot = slotClock.CurrentSlot;
        ulong endSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(slotClock.CurrentEpoch + 2);
        foreach (BeaconCommitteeSubscription subscription in subscriptions)
        {
            if (subscription.CommitteesAtSlot is 0 or > Presets.MaxCommitteesPerSlot || subscription.CommitteeIndex >= subscription.CommitteesAtSlot)
                throw ValidatorApiHead.InvalidRequest($"Committee {subscription.CommitteeIndex} is not one of the {subscription.CommitteesAtSlot} committees of slot {subscription.Slot}.");
            if (subscription.Slot >= endSlot) throw ValidatorApiHead.InvalidRequest($"Slot {subscription.Slot} is after the epoch following the current epoch {slotClock.CurrentEpoch}.");
            apiHead.RefuseGloas(spec.GetEpoch(subscription.Slot));
        }

        // Checking the attestations of a joined subnet needs the head state.
        headSnapshots.CaptureState = true;
        foreach (BeaconCommitteeSubscription subscription in subscriptions)
        {
            if (subscription.IsAggregator && subscription.Slot >= currentSlot)
                attestationSubnets.Add(GossipTopics.ComputeSubnetForAttestation(subscription.CommitteesAtSlot, subscription.Slot, subscription.CommitteeIndex), subscription.Slot);
        }

        attestationSubnets.JoinAggregations(currentSlot);
        return default;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Served from the <see cref="AttestationPool"/>, which aggregates every attestation the node validated for the vote, while fork choice
    /// in the head snapshot holds the block voted for with a payload that is valid or has none. beacon-APIs <c>getAggregatedAttestationV2</c>
    /// answers 503 while that block is optimistic. A vote was pooled for a block fork choice held, so a block it no longer holds was pruned
    /// off the finalized chain, and is answered 404 like a block whose payload became invalid.
    /// </remarks>
    public ValueTask<Attestation> GetAggregateAttestation(ulong slot, Hash256 attestationDataRoot, ulong committeeIndex, CancellationToken cancellationToken)
    {
        apiHead.RefuseGloas(spec.GetEpoch(slot));
        Attestation aggregate = attestationPool.GetAggregate(slot, attestationDataRoot, committeeIndex)
            ?? throw new BeaconNodeApiException(BeaconNodeApiError.NotFound, $"No attestation of committee {committeeIndex} at slot {slot} with data root {attestationDataRoot} is held.");
        Hash256 blockRoot = aggregate.Data!.BeaconBlockRoot!;
        return ExecutionStatusOf(headSnapshots.Current?.ForkChoice?.Nodes, blockRoot) switch
        {
            ExecutionStatus.Valid or ExecutionStatus.Irrelevant => new(aggregate),
            ExecutionStatus.Optimistic => throw ValidatorApiHead.NotReady($"Block {blockRoot} is optimistic: its execution payload is not verified yet."),
            _ => throw new BeaconNodeApiException(BeaconNodeApiError.NotFound, $"Block {blockRoot} has an invalid execution payload or is no longer held by fork choice."),
        };
    }

    // Fork choice orders its nodes parents first, so the block of a recent vote is near the end.
    private static ExecutionStatus? ExecutionStatusOf(IReadOnlyList<ForkChoiceSnapshotNode>? nodes, Hash256 root)
    {
        if (nodes is null) return null;
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            if (nodes[i].Root == root) return nodes[i].ExecutionStatus;
        }

        return null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// An aggregate ignored because gossip already covers it, by its aggregator or by a superset of its bits, is neither published
    /// again nor refused: the network has it (p2p-interface.md <c>beacon_aggregate_and_proof</c> Seen).
    /// </remarks>
    /// <exception cref="BeaconNodeApiException"><see cref="BeaconNodeApiError.NotReady"/> before gossip has started.</exception>
    public async ValueTask<IReadOnlyList<SubmissionFailure>> SubmitAggregateAndProofs(IReadOnlyList<SignedAggregateAndProof> aggregates, CancellationToken cancellationToken)
    {
        foreach (SignedAggregateAndProof aggregate in aggregates)
        {
            if (aggregate.Message?.Aggregate?.Data is { } data) apiHead.RefuseGloas(spec.GetEpoch(data.Slot));
        }

        if (!orchestrator.GossipStarted) throw ValidatorApiHead.NotReady("Gossip has not started yet; the node is still catching up.");
        // beacon_aggregate_and_proof takes the current and the previous epoch.
        foreach (KeyValuePair<(ulong TargetEpoch, ulong AggregatorIndex), byte[]> held in _unpublished)
        {
            if (held.Key.TargetEpoch + 1 < slotClock.CurrentEpoch) _unpublished.TryRemove(held.Key, out _);
        }

        Task<string?>[] submissions = new Task<string?>[aggregates.Count];
        for (int i = 0; i < submissions.Length; i++) submissions[i] = SubmitAggregate(aggregates[i], cancellationToken);
        string?[] refusals = await Task.WhenAll(submissions);

        List<SubmissionFailure> failures = [];
        for (int i = 0; i < refusals.Length; i++)
        {
            if (refusals[i] is { } refusal) failures.Add(new SubmissionFailure(i, refusal));
        }

        return failures;
    }

    /// <returns>Why the aggregate was not published, or <c>null</c>.</returns>
    private async Task<string?> SubmitAggregate(SignedAggregateAndProof aggregate, CancellationToken cancellationToken)
    {
        if (aggregate.Message is not { Aggregate: { Data.Target: not null, CommitteeBits: { } committeeBits, AggregationBits: { } aggregationBits } attestation } message)
            return "The aggregate has no attestation.";

        byte[] compressed = Snappy.CompressToArray(SignedAggregateAndProof.Encode(aggregate));
        (ulong TargetEpoch, ulong AggregatorIndex) held = (attestation.Data.Target.Epoch, message.AggregatorIndex);
        TaskCompletionSource<MessageValidity> verdictGiven = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GossipVerdict verdict = new(verdictGiven.TrySetResult, null);
        MessageValidity checkedHere = gossip.Handle(GossipTopics.BeaconAggregateAndProof, gloasTopic: false, compressed, verdict, source: null);
        if (!verdict.IsHandedOff) verdict.Complete(checkedHere);

        try
        {
            return await PublishOnceChecked().WaitAsync(_aggregateVerdictTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return "The node did not finish checking the aggregate in time; it is published if accepted later.";
        }

        // Runs to the verdict even when the call stops waiting for it.
        async Task<string?> PublishOnceChecked() => await verdictGiven.Task switch
        {
            MessageValidity.Ignored when aggregateAttestations.IsSeen(attestation.Data, committeeBits, aggregationBits, message.AggregatorIndex) =>
                _unpublished.TryGetValue(held, out byte[]? unpublished) && unpublished.AsSpan().SequenceEqual(compressed) ? Publish() : null,
            MessageValidity.Accepted => Publish(),
            MessageValidity.Rejected => "The aggregate fails a beacon_aggregate_and_proof gossip rule.",
            MessageValidity.Throttled => "The node is too busy to check the aggregate.",
            _ => "The aggregate cannot be checked now, such as for a block the node does not know or a slot outside the current and previous epoch.",
        };

        string? Publish()
        {
            string? refusal = apiHead.Publish(GossipTopics.Topic(ForkDigest.Compute(spec, spec.GetEpoch(attestation.Data.Slot)), GossipTopics.BeaconAggregateAndProof), compressed, "aggregate");
            if (refusal is null) _unpublished.TryRemove(held, out _);
            else _unpublished[held] = compressed;
            return refusal;
        }
    }
}
