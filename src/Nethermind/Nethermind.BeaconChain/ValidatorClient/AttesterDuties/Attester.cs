// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.Core.Attributes;
using Nethermind.Core.Collections;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.ValidatorClient.AttesterDuties;

/// <summary>Performs the attester duties of a slot, talking to the node only through <see cref="IBeaconNodeValidatorApi"/> and <see cref="IAttesterApi"/>.</summary>
/// <remarks>
/// <para>
/// It checks the node is synced, asks for the slot's attestation data once and has every validator with a duty in the slot sign it
/// concurrently. It submits the signed attestations in calls of at most <see cref="AttesterApi.MaxAttestationsPerRequest"/>,
/// retrying a node that is not ready until aggregators collect at two thirds of the slot.
/// </para>
/// <para>
/// A validator is never asked to sign for a target epoch at or before one it was already asked to sign for. That guard lives
/// in memory only and is lost on restart; the remote signer's slashing protection is the durable one.
/// </para>
/// </remarks>
public sealed class Attester(IBeaconNodeValidatorApi node, IAttesterApi attesterApi, IValidatorSigner signer, BeaconChainSpec spec, SlotClock slotClock, ILogManager logManager)
{
    private static readonly TimeSpan SubmitRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly ILogger _logger = logManager.GetClassLogger<Attester>();
    private readonly long _aggregateDueMilliseconds = (long)(spec.SecondsPerSlot * 1000 * GloasTiming.AggregateDueBps / Presets.BasisPoints);
    private readonly Dictionary<ulong, ulong> _lastSignedTargetEpochs = [];

    /// <summary>Waits out a delay; tests replace it to advance a manual clock instead of sleeping.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = static (delay, cancellationToken) => Task.Delay(delay, cancellationToken);

    /// <summary>The most attestations one submission carries; tests lower it to split a slot's attestations.</summary>
    internal int MaxAttestationsPerSubmission { get; init; } = AttesterApi.MaxAttestationsPerRequest;

    /// <summary>Attests to <paramref name="slot"/> for each of its <paramref name="duties"/>.</summary>
    /// <returns>The attestation data of the slot, or <c>null</c> when none was produced.</returns>
    internal async Task<AttestationData?> AttestAsync(ulong slot, IReadOnlyList<AttesterDuty> duties, CancellationToken cancellationToken)
    {
        if (duties.Count == 0) return null;
        // The duties not yet counted as skipped or submitted, so a failure counts each duty under one reason only.
        int unreported = duties.Count;
        try
        {
            if (await ValidatorDuty.RefusalToPerform(node, slotClock, slot, cancellationToken) is { } refusal)
            {
                Skip(refusal.Reason, unreported, refusal.Detail);
                return null;
            }

            AttestationData data = await attesterApi.ProduceAttestationData(slot, 0, cancellationToken);
            ulong targetEpoch = data.Target!.Epoch;
            using ArrayPoolList<AttesterDuty> signing = new(duties.Count);
            foreach (AttesterDuty duty in duties)
            {
                if (_lastSignedTargetEpochs.TryGetValue(duty.ValidatorIndex, out ulong signedTargetEpoch) && signedTargetEpoch >= targetEpoch)
                {
                    Skip("AlreadySigned", 1, $"validator {duty.ValidatorIndex} was already asked to sign for target epoch {signedTargetEpoch}");
                    unreported--;
                    continue;
                }

                // Recorded before asking: a request that fails in transit may still have been signed.
                _lastSignedTargetEpochs[duty.ValidatorIndex] = targetEpoch;
                signing.Add(duty);
            }

            Task<BlsSignature?>[] signingTasks = new Task<BlsSignature?>[signing.Count];
            for (int i = 0; i < signingTasks.Length; i++)
            {
                AttesterDuty duty = signing[i];
                signingTasks[i] = ValidatorDuty.SignAsync(() => signer.SignAttestation(duty.PublicKey, data, cancellationToken), Skip, cancellationToken);
            }

            BlsSignature?[] signatures = await Task.WhenAll(signingTasks);

            using ArrayPoolList<SingleAttestation> attestations = new(signing.Count);
            for (int i = 0; i < signatures.Length; i++)
            {
                if (signatures[i] is { } signature)
                    attestations.Add(new SingleAttestation { CommitteeIndex = signing[i].CommitteeIndex, AttesterIndex = signing[i].ValidatorIndex, Data = data, Signature = signature });
                else
                    unreported--;
            }

            if (attestations.Count > 0)
            {
                int accepted = 0;
                for (int start = 0; start < attestations.Count; start += MaxAttestationsPerSubmission)
                {
                    using ArrayPoolList<SingleAttestation> submission = new(attestations.AsSpan().Slice(start, Math.Min(MaxAttestationsPerSubmission, attestations.Count - start)));
                    IReadOnlyList<SubmissionFailure> failures = await SubmitAsync(slot, submission, cancellationToken);
                    foreach (SubmissionFailure failure in failures)
                        Skip("RefusedOnSubmit", 1, $"the node refused the attestation of validator {submission[failure.Index].AttesterIndex}: {failure.Message}");

                    unreported -= submission.Count;
                    accepted += submission.Count - failures.Count;
                    Interlocked.Add(ref Metrics.ValidatorAttestationsSubmittedCount, (ulong)(submission.Count - failures.Count));
                }

                if (_logger.IsInfo) _logger.Info($"Submitted {accepted} attestations for slot {slot}");
            }

            return data;
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Skip(e is BeaconNodeApiException nodeRefusal ? nodeRefusal.Error.ToString() : "Failed", unreported, e.Message);
            if (e is not BeaconNodeApiException && _logger.IsError) _logger.Error($"Attester duties of slot {slot} failed unexpectedly.", e);
            return null;
        }
    }

    private async Task<IReadOnlyList<SubmissionFailure>> SubmitAsync(ulong slot, IReadOnlyList<SingleAttestation> attestations, CancellationToken cancellationToken)
    {
        long aggregateDue = slotClock.SlotStartMilliseconds(slot) + _aggregateDueMilliseconds;
        while (true)
        {
            try
            {
                return await attesterApi.SubmitAttestations(attestations, cancellationToken);
            }
            // The node also answers NotReady while it verifies another submission, such as one through the REST API.
            catch (BeaconNodeApiException e) when (e.Error == BeaconNodeApiError.NotReady && slotClock.UnixMilliseconds < aggregateDue)
            {
                await Delay(SubmitRetryDelay, cancellationToken);
            }
        }
    }

    internal void Skip(string reason, int dutyCount, string detail)
    {
        Metrics.BeaconChainValidatorAttestationsSkipped.AddOrUpdate(new StringLabel(reason), dutyCount, (_, skipped) => skipped + dutyCount);
        if (_logger.IsWarn) _logger.Warn($"Skipped {dutyCount} attester duties: {detail}");
    }
}
