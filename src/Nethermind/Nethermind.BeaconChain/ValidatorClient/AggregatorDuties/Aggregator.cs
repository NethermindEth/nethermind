// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.Core.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.ValidatorClient.AggregatorDuties;

/// <summary>Performs the aggregation duties that ride on the attester duties, talking to the node only through <see cref="IBeaconNodeValidatorApi"/> and <see cref="IAggregatorApi"/>.</summary>
/// <remarks>
/// Once a duty is known, its selection proof is signed and the node told of the committee, as aggregator or not (phase0/validator.md
/// "Lookahead"), usually an epoch ahead, so the node joins an aggregator's subnet in time. At the aggregation deadline each aggregator
/// of the slot signs the node's best aggregate of its committee for the data attested to, and the aggregates are submitted in one call.
/// </remarks>
public sealed class Aggregator(IBeaconNodeValidatorApi node, IAggregatorApi aggregatorApi, IValidatorSigner signer, SlotClock slotClock, ILogManager logManager)
{
    private readonly ILogger _logger = logManager.GetClassLogger<Aggregator>();

    // The duties the node was told of, with the selection proof of each one that aggregates.
    private readonly Dictionary<AttesterDuty, BlsSignature?> _subscribedDuties = [];

    /// <summary>Signs the selection proof of each of <paramref name="knownDuties"/> from <paramref name="slot"/> on that the node was not told of yet, and subscribes the node to their committees.</summary>
    /// <remarks>A duty whose selection proof or subscription failed is tried again next slot.</remarks>
    internal async Task SubscribeAsync(ulong slot, IEnumerable<DutiesResult<AttesterDuty>> knownDuties, CancellationToken cancellationToken)
    {
        foreach (AttesterDuty subscribed in _subscribedDuties.Keys)
        {
            if (subscribed.Slot < slot) _subscribedDuties.Remove(subscribed);
        }

        List<AttesterDuty> duties = [];
        foreach (DutiesResult<AttesterDuty> epochDuties in knownDuties)
        {
            foreach (AttesterDuty duty in epochDuties.Duties)
            {
                if (duty.Slot >= slot && !_subscribedDuties.ContainsKey(duty)) duties.Add(duty);
            }
        }

        if (duties.Count == 0) return;
        Task<BlsSignature?>[] signing = new Task<BlsSignature?>[duties.Count];
        for (int i = 0; i < signing.Length; i++)
        {
            AttesterDuty duty = duties[i];
            signing[i] = ValidatorDuty.SignAsync(() => signer.SignAggregationSlot(duty.PublicKey, duty.Slot, cancellationToken), (_, _, detail) =>
            {
                if (_logger.IsWarn) _logger.Warn($"No selection proof for the duty of validator {duty.ValidatorIndex} at slot {duty.Slot}; asking again next slot: {detail}");
            });
        }

        BlsSignature?[] selectionProofs = await Task.WhenAll(signing);
        List<BeaconCommitteeSubscription> subscriptions = [];
        Dictionary<AttesterDuty, BlsSignature?> subscribing = [];
        for (int i = 0; i < duties.Count; i++)
        {
            if (selectionProofs[i] is not { } selectionProof) continue;
            AttesterDuty duty = duties[i];
            bool aggregator = BeaconStateAccessors.IsAggregator((int)duty.CommitteeLength, selectionProof);
            subscriptions.Add(new BeaconCommitteeSubscription(duty.ValidatorIndex, duty.CommitteeIndex, duty.CommitteesAtSlot, duty.Slot, aggregator));
            subscribing[duty] = aggregator ? selectionProof : null;
        }

        if (subscriptions.Count == 0) return;
        try
        {
            await aggregatorApi.SubscribeToBeaconCommittees(subscriptions, cancellationToken);
            foreach ((AttesterDuty duty, BlsSignature? selectionProof) in subscribing) _subscribedDuties[duty] = selectionProof;
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            ValidatorDuty.LogFailure(_logger, "Subscribing to the committees of the attester duties", e);
        }
    }

    /// <returns>Each of <paramref name="duties"/> whose selection proof selects its validator to aggregate, with that proof.</returns>
    internal List<(AttesterDuty Duty, BlsSignature SelectionProof)> AggregationsOf(IReadOnlyList<AttesterDuty> duties)
    {
        List<(AttesterDuty Duty, BlsSignature SelectionProof)> aggregations = [];
        foreach (AttesterDuty duty in duties)
        {
            if (_subscribedDuties.GetValueOrDefault(duty) is { } selectionProof) aggregations.Add((duty, selectionProof));
        }

        return aggregations;
    }

    /// <summary>Has each aggregator sign the node's best aggregate of its committee for <paramref name="data"/> and submits them in one call (phase0/validator.md "Broadcast aggregate").</summary>
    /// <param name="data">What the slot's attesters signed, or <c>null</c> when it was not produced, which leaves nothing to aggregate.</param>
    internal async Task AggregateAsync(ulong slot, AttestationData? data, List<(AttesterDuty Duty, BlsSignature SelectionProof)> aggregations, CancellationToken cancellationToken)
    {
        if (data is null)
        {
            Skip("NoAttestationData", aggregations.Count, $"slot {slot} has no attestation data to aggregate");
            return;
        }

        try
        {
            if (await ValidatorDuty.RefusalToPerform(node, slotClock, slot, cancellationToken) is { } refusal)
            {
                Skip(refusal.Reason, aggregations.Count, refusal.Detail);
                return;
            }

            Hash256 dataRoot = SszRoots.HashTreeRoot(data);
            Dictionary<ulong, Attestation?> aggregates = [];
            List<(AttesterDuty Duty, AggregateAndProof AggregateAndProof)> signing = [];
            foreach ((AttesterDuty duty, BlsSignature selectionProof) in aggregations)
            {
                if (!aggregates.TryGetValue(duty.CommitteeIndex, out Attestation? aggregate))
                    aggregates[duty.CommitteeIndex] = aggregate = await GetAggregateAsync(slot, dataRoot, duty.CommitteeIndex, cancellationToken);
                if (aggregate is null)
                    Skip("NotFound", 1, $"the node holds no attestation of committee {duty.CommitteeIndex} at slot {slot} for validator {duty.ValidatorIndex} to aggregate");
                else
                    signing.Add((duty, new AggregateAndProof { AggregatorIndex = duty.ValidatorIndex, Aggregate = aggregate, SelectionProof = selectionProof }));
            }

            Task<BlsSignature?>[] signingTasks = new Task<BlsSignature?>[signing.Count];
            for (int i = 0; i < signingTasks.Length; i++)
            {
                (AttesterDuty duty, AggregateAndProof aggregateAndProof) = signing[i];
                signingTasks[i] = ValidatorDuty.SignAsync(() => signer.SignAggregateAndProof(duty.PublicKey, aggregateAndProof, cancellationToken), Skip);
            }

            BlsSignature?[] signatures = await Task.WhenAll(signingTasks);
            List<SignedAggregateAndProof> signed = [];
            for (int i = 0; i < signatures.Length; i++)
            {
                if (signatures[i] is { } signature) signed.Add(new SignedAggregateAndProof { Message = signing[i].AggregateAndProof, Signature = signature });
            }

            if (signed.Count == 0) return;
            IReadOnlyList<SubmissionFailure> failures = await aggregatorApi.SubmitAggregateAndProofs(signed, cancellationToken);
            foreach (SubmissionFailure failure in failures)
                Skip("RefusedOnSubmit", 1, $"the node refused the aggregate of validator {signed[failure.Index].Message!.AggregatorIndex}: {failure.Message}");

            Interlocked.Add(ref Metrics.ValidatorAggregatesSubmittedCount, (ulong)(signed.Count - failures.Count));
            if (_logger.IsInfo) _logger.Info($"Submitted {signed.Count - failures.Count} aggregates for slot {slot}");
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Skip(e is BeaconNodeApiException nodeRefusal ? nodeRefusal.Error.ToString() : "Failed", aggregations.Count, e.Message);
            if (e is not BeaconNodeApiException && _logger.IsError) _logger.Error($"Aggregation duties of slot {slot} failed unexpectedly.", e);
        }
    }

    private async Task<Attestation?> GetAggregateAsync(ulong slot, Hash256 dataRoot, ulong committeeIndex, CancellationToken cancellationToken)
    {
        try
        {
            return await aggregatorApi.GetAggregateAttestation(slot, dataRoot, committeeIndex, cancellationToken);
        }
        catch (BeaconNodeApiException e) when (e.Error == BeaconNodeApiError.NotFound)
        {
            return null;
        }
    }

    private void Skip(string reason, int dutyCount, string detail)
    {
        Metrics.BeaconChainValidatorAggregationsSkipped.AddOrUpdate(new StringLabel(reason), dutyCount, (_, skipped) => skipped + dutyCount);
        if (_logger.IsWarn) _logger.Warn($"Skipped {dutyCount} aggregation duties: {detail}");
    }
}
