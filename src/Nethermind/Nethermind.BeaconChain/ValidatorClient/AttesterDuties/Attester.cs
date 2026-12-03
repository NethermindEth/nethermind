// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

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
/// It checks the node is synced, asks for the slot's attestation data once, has every validator with a duty in the slot sign it
/// concurrently and submits the signed attestations in one call.
/// </para>
/// <para>
/// A validator is never asked to sign for a target epoch at or before one it was already asked to sign for. That guard lives
/// in memory only and is lost on restart; the remote signer's slashing protection is the durable one.
/// </para>
/// </remarks>
public sealed class Attester(IBeaconNodeValidatorApi node, IAttesterApi attesterApi, IValidatorSigner signer, SlotClock slotClock, ILogManager logManager)
{
    private readonly ILogger _logger = logManager.GetClassLogger<Attester>();
    private readonly Dictionary<ulong, ulong> _lastSignedTargetEpochs = [];

    /// <summary>Attests to <paramref name="slot"/> for each of its <paramref name="duties"/>.</summary>
    /// <returns>The attestation data of the slot, or <c>null</c> when none was produced.</returns>
    internal async Task<AttestationData?> AttestAsync(ulong slot, IReadOnlyList<AttesterDuty> duties, CancellationToken cancellationToken)
    {
        if (duties.Count == 0) return null;
        try
        {
            if (await ValidatorDuty.RefusalToPerform(node, slotClock, slot, cancellationToken) is { } refusal)
            {
                Skip(refusal.Reason, duties.Count, refusal.Detail);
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
                signingTasks[i] = ValidatorDuty.SignAsync(() => signer.SignAttestation(duty.PublicKey, data, cancellationToken), Skip);
            }

            BlsSignature?[] signatures = await Task.WhenAll(signingTasks);

            using ArrayPoolList<SingleAttestation> attestations = new(signing.Count);
            for (int i = 0; i < signatures.Length; i++)
            {
                if (signatures[i] is { } signature)
                    attestations.Add(new SingleAttestation { CommitteeIndex = signing[i].CommitteeIndex, AttesterIndex = signing[i].ValidatorIndex, Data = data, Signature = signature });
            }

            if (attestations.Count > 0)
            {
                IReadOnlyList<SubmissionFailure> failures = await attesterApi.SubmitAttestations(attestations, cancellationToken);
                foreach (SubmissionFailure failure in failures)
                    Skip("RefusedOnSubmit", 1, $"the node refused the attestation of validator {attestations[failure.Index].AttesterIndex}: {failure.Message}");

                Interlocked.Add(ref Metrics.ValidatorAttestationsSubmittedCount, (ulong)(attestations.Count - failures.Count));
                if (_logger.IsInfo) _logger.Info($"Submitted {attestations.Count - failures.Count} attestations for slot {slot}");
            }

            return data;
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Skip(e is BeaconNodeApiException nodeRefusal ? nodeRefusal.Error.ToString() : "Failed", duties.Count, e.Message);
            if (e is not BeaconNodeApiException && _logger.IsError) _logger.Error($"Attester duties of slot {slot} failed unexpectedly.", e);
            return null;
        }
    }

    private void Skip(string reason, int dutyCount, string detail)
    {
        Metrics.BeaconChainValidatorAttestationsSkipped.AddOrUpdate(new StringLabel(reason), dutyCount, (_, skipped) => skipped + dutyCount);
        if (_logger.IsWarn) _logger.Warn($"Skipped {dutyCount} attester duties: {detail}");
    }
}
