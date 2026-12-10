// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.Config;
using Nethermind.Core.Attributes;
using Nethermind.Core.Collections;
using Nethermind.Core.Exceptions;
using Nethermind.Core.ServiceStopper;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.ValidatorClient;

/// <summary>Performs the attester duties of the configured validators, talking to the node only through <see cref="IBeaconNodeValidatorApi"/>.</summary>
/// <remarks>
/// <para>
/// Each slot it first looks up keys not yet scheduled for activation (once an epoch). At the attestation deadline, a third into the slot,
/// it fetches the slot's duties afresh, which is how a re-org that changes their dependent root is picked up, checks the node is
/// synced, asks for the slot's attestation data once and has every validator with a duty in the slot sign it concurrently.
/// It submits the signed attestations in calls of at most <see cref="BeaconNodeValidatorApi.MaxAttestationsPerRequest"/>,
/// retrying a node that is not ready until aggregators collect at two thirds of the slot.
/// </para>
/// <para>
/// A validator is never asked to sign for a target epoch at or before one it was already asked to sign for. That guard lives
/// in memory only and is lost on restart; the remote signer's slashing protection is the durable one.
/// </para>
/// <para>A duty that fails, for whatever reason, is skipped, logged and counted; the next slot runs regardless.</para>
/// </remarks>
public sealed class AttesterDutyRunner(
    IValidatorClientConfig config,
    IBeaconNodeValidatorApi node,
    IValidatorSigner signer,
    BeaconChainSpec spec,
    SlotClock slotClock,
    ILogManager logManager) : IStoppableService, IDisposable
{
    private static readonly TimeSpan SubmitRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly ILogger _logger = logManager.GetClassLogger<AttesterDutyRunner>();
    private readonly long _attestationDueMilliseconds = (long)(spec.SecondsPerSlot * 1000 * GloasTiming.AttestationDueBps / Presets.BasisPoints);
    private readonly long _aggregateDueMilliseconds = (long)(spec.SecondsPerSlot * 1000 * GloasTiming.AggregateDueBps / Presets.BasisPoints);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Dictionary<ulong, ulong> _lastSignedTargetEpochs = [];
    private readonly Dictionary<ulong, BlsPublicKey> _keysByIndex = [];
    private BlsPublicKey[] _unsettledKeys = ParsePublicKeys(config.PublicKeys);
    private ulong[] _validatorIndices = [];
    private ulong? _keysLookedUpInEpoch;
    private CancellationTokenRegistration _driverStopped;
    private Task _run = Task.CompletedTask;

    /// <summary>Waits out a delay; tests replace it to advance a manual clock instead of sleeping.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = static (delay, cancellationToken) => Task.Delay(delay, cancellationToken);

    /// <summary>The most attestations one submission carries; tests lower it to split a slot's attestations.</summary>
    internal int MaxAttestationsPerSubmission { get; init; } = BeaconNodeValidatorApi.MaxAttestationsPerRequest;

    string IStoppableService.Description => "attester duties";

    /// <summary>Performs the duties in the background until <see cref="StopAsync"/> is called or <paramref name="driverStopping"/> is cancelled.</summary>
    /// <returns>The background run, which ends without faulting once stopped.</returns>
    public Task Start(CancellationToken driverStopping)
    {
        CancellationToken cancellationToken = _stopping.Token;
        _driverStopped = driverStopping.Register(static state => _ = ((CancellationTokenSource)state!).CancelAsync(), _stopping);
        return _run = Task.Run(() => RunAsync(cancellationToken), CancellationToken.None);
    }

    /// <summary>Stops the duties and waits until no call to the node or the signer is in flight.</summary>
    public async Task StopAsync()
    {
        await _stopping.CancelAsync();
        await _run;
    }

    public void Dispose()
    {
        _driverStopped.Dispose();
        _stopping.Cancel();
        _stopping.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        if (_logger.IsInfo) _logger.Info($"Performing attester duties for {_unsettledKeys.Length} validator keys");
        if (spec.GloasForkEpoch != Presets.FarFutureEpoch && _logger.IsWarn) _logger.Warn($"Attester duties stop at the Gloas fork epoch {spec.GloasForkEpoch}: Gloas duties are not supported yet");
        try
        {
            for (ulong slot = slotClock.CurrentSlot; ; slot = Math.Max(slot + 1, slotClock.CurrentSlot))
            {
                ulong[] validatorIndices = await GetValidatorIndicesAsync(spec.GetEpoch(slot), cancellationToken);
                await WaitForAttestationDeadlineAsync(slot, cancellationToken);
                using ArrayPoolList<AttesterDuty> duties = await PrepareAsync(slot, validatorIndices, cancellationToken);
                await AttestAsync(slot, duties, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        if (_logger.IsInfo) _logger.Info("Attester duties stopped");
    }

    private async Task WaitForAttestationDeadlineAsync(ulong slot, CancellationToken cancellationToken)
    {
        long attestationDue = slotClock.SlotStartMilliseconds(slot) + _attestationDueMilliseconds;
        // Timers can fire marginally early, and attesting before the deadline is not allowed.
        for (long remaining = attestationDue - slotClock.UnixMilliseconds; remaining > 0; remaining = attestationDue - slotClock.UnixMilliseconds)
            await Delay(TimeSpan.FromMilliseconds(remaining), cancellationToken);
    }

    private async Task<ulong[]> GetValidatorIndicesAsync(ulong epoch, CancellationToken cancellationToken)
    {
        if (_unsettledKeys.Length > 0 && _keysLookedUpInEpoch != epoch)
        {
            try
            {
                await LookUpKeysAsync(cancellationToken);
                _keysLookedUpInEpoch = epoch;
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogFailure("Looking up the validator keys", e);
            }
        }

        return _validatorIndices;
    }

    private async Task<ArrayPoolList<AttesterDuty>> PrepareAsync(ulong slot, ulong[] validatorIndices, CancellationToken cancellationToken)
    {
        ulong epoch = spec.GetEpoch(slot);
        ArrayPoolList<AttesterDuty> duties = new(0);
        // The node refuses Gloas duties; this client performs duties up to Fulu.
        if (validatorIndices.Length == 0 || epoch >= spec.GloasForkEpoch) return duties;
        try
        {
            DutiesResult<AttesterDuty> epochDuties = await node.GetAttesterDuties(epoch, validatorIndices, cancellationToken);
            foreach (AttesterDuty duty in epochDuties.Duties)
            {
                if (duty.Slot != slot) continue;
                BlsPublicKey key = _keysByIndex[duty.ValidatorIndex];
                if (duty.PublicKey == key)
                {
                    duties.Add(duty);
                    continue;
                }

                // Only final indices are kept, so this takes a node whose head contradicts the state the key was looked up in.
                Skip("IndexReassigned", 1, $"validator {duty.ValidatorIndex} is now {duty.PublicKey}, not {key}; looking {key} up again");
                ForgetIndex(duty.ValidatorIndex);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailure($"Fetching the attester duties of epoch {epoch}", e);
        }

        return duties;
    }

    private async Task LookUpKeysAsync(CancellationToken cancellationToken)
    {
        HashSet<BlsPublicKey> settled = [];
        foreach (ValidatorSummary validator in await node.GetValidators(_unsettledKeys, cancellationToken))
        {
            // Until its activation is scheduled a validator has no duties, and a re-org can still give its index to another
            // deposit; scheduling needs the deposit finalized (is_eligible_for_activation), so the index is final from then on.
            if (validator.ActivationEpoch == Presets.FarFutureEpoch || !settled.Add(validator.PublicKey)) continue;
            _keysByIndex[validator.ValidatorIndex] = validator.PublicKey;
            if (_logger.IsInfo) _logger.Info($"Validator {validator.PublicKey} is index {validator.ValidatorIndex}");
        }

        _validatorIndices = [.. _keysByIndex.Keys];
        _unsettledKeys = Array.FindAll(_unsettledKeys, key => !settled.Contains(key));
        if (_unsettledKeys.Length > 0 && _logger.IsInfo) _logger.Info($"{_unsettledKeys.Length} validator keys are not scheduled for activation yet; looking them up again next epoch");
    }

    /// <summary>Drops <paramref name="validatorIndex"/> and looks its key up again at the next slot.</summary>
    private void ForgetIndex(ulong validatorIndex)
    {
        _keysByIndex.Remove(validatorIndex, out BlsPublicKey key);
        _validatorIndices = [.. _keysByIndex.Keys];
        _unsettledKeys = [.. _unsettledKeys, key];
        _keysLookedUpInEpoch = null;
    }

    private async Task AttestAsync(ulong slot, IReadOnlyList<AttesterDuty> duties, CancellationToken cancellationToken)
    {
        if (duties.Count == 0) return;
        // The duties not yet counted as skipped or submitted, so a failure counts each duty under one reason only.
        int unreported = duties.Count;
        try
        {
            if (slotClock.CurrentSlot > slot)
            {
                Skip("Late", unreported, $"slot {slot} passed while preparing its duties");
                return;
            }

            SyncingStatus status = await node.GetSyncingStatus(cancellationToken);
            if (status.IsSyncing || status.IsOptimistic)
            {
                Skip(status.IsSyncing ? "Syncing" : "Optimistic", unreported, status.IsSyncing ? $"the node is {status.SyncDistance} slots behind" : "the head is optimistic");
                return;
            }

            AttestationData data = await node.ProduceAttestationData(slot, 0, cancellationToken);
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
            for (int i = 0; i < signingTasks.Length; i++) signingTasks[i] = SignAsync(signing[i], data, cancellationToken);
            BlsSignature?[] signatures = await Task.WhenAll(signingTasks);

            using ArrayPoolList<SingleAttestation> attestations = new(signing.Count);
            for (int i = 0; i < signatures.Length; i++)
            {
                if (signatures[i] is { } signature)
                    attestations.Add(new SingleAttestation { CommitteeIndex = signing[i].CommitteeIndex, AttesterIndex = signing[i].ValidatorIndex, Data = data, Signature = signature });
                else
                    unreported--;
            }

            if (attestations.Count == 0) return;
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
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Skip(e is BeaconNodeApiException nodeRefusal ? nodeRefusal.Error.ToString() : "Failed", unreported, e.Message);
            if (e is not BeaconNodeApiException && _logger.IsError) _logger.Error($"Attester duties of slot {slot} failed unexpectedly.", e);
        }
    }

    private async Task<IReadOnlyList<SubmissionFailure>> SubmitAsync(ulong slot, IReadOnlyList<SingleAttestation> attestations, CancellationToken cancellationToken)
    {
        long aggregateDue = slotClock.SlotStartMilliseconds(slot) + _aggregateDueMilliseconds;
        while (true)
        {
            try
            {
                return await node.SubmitAttestations(attestations, cancellationToken);
            }
            // The node also answers NotReady while it verifies another submission, such as one through the REST API.
            catch (BeaconNodeApiException e) when (e.Error == BeaconNodeApiError.NotReady && slotClock.UnixMilliseconds < aggregateDue)
            {
                await Delay(SubmitRetryDelay, cancellationToken);
            }
        }
    }

    private async Task<BlsSignature?> SignAsync(AttesterDuty duty, AttestationData data, CancellationToken cancellationToken)
    {
        try
        {
            return await signer.SignAttestation(duty.PublicKey, data, cancellationToken);
        }
        catch (ValidatorSignerException e)
        {
            Interlocked.Increment(ref Metrics.ValidatorSignerFailuresCount);
            Skip(e.Refused ? "SignerRefused" : "SignerUnreachable", 1, e.Message);
            return null;
        }
    }

    private void Skip(string reason, int dutyCount, string detail)
    {
        Metrics.BeaconChainValidatorAttestationsSkipped.AddOrUpdate(new StringLabel(reason), dutyCount, (_, skipped) => skipped + dutyCount);
        if (_logger.IsWarn) _logger.Warn($"Skipped {dutyCount} attester duties: {detail}");
    }

    private void LogFailure(string action, Exception e)
    {
        if (e is BeaconNodeApiException)
        {
            if (_logger.IsWarn) _logger.Warn($"{action} failed: {e.Message}");
        }
        else if (_logger.IsError) _logger.Error($"{action} failed unexpectedly.", e);
    }

    private static BlsPublicKey[] ParsePublicKeys(string[] publicKeys)
    {
        if (publicKeys.Length == 0)
            throw new InvalidConfigurationException("ValidatorClient.PublicKeys is empty; name at least one validator key.", ExitCodes.ForbiddenOptionValue);

        BlsPublicKey[] parsed = new BlsPublicKey[publicKeys.Length];
        for (int i = 0; i < parsed.Length; i++)
        {
            if (!HexConvert.TryParsePubKey(publicKeys[i], out parsed[i]))
                throw new InvalidConfigurationException($"ValidatorClient.PublicKeys entry '{publicKeys[i]}' is not a 0x-prefixed 48-byte BLS public key.", ExitCodes.ForbiddenOptionValue);
        }

        return parsed;
    }
}
