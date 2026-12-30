// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.PtcDuties;
using Nethermind.Core.Attributes;
using Nethermind.Core.ServiceStopper;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.ValidatorClient;

/// <summary>Performs the payload timeliness committee duties of the configured validators, talking to the node only through <see cref="IBeaconNodeValidatorApi"/> and <see cref="IPtcApi"/>.</summary>
/// <remarks>
/// <para>
/// A sibling of <see cref="AttesterDutyRunner"/> with its own loop, so a slow node or signer here never delays an attestation. Three quarters
/// into each Gloas slot (gloas/validator.md "Payload timeliness attestation") it reads the slot's duties, so no re-org can leave it with
/// outdated ones, and the validators on duty sign what the node saw of the slot's payload. The votes are submitted in one call.
/// </para>
/// <para>A duty that fails, for whatever reason, is skipped, logged and counted; the next slot runs regardless.</para>
/// </remarks>
public sealed class PtcDutyRunner(
    IValidatorClientConfig config,
    IBeaconNodeValidatorApi node,
    IPtcApi ptcApi,
    IValidatorSigner signer,
    BeaconChainSpec spec,
    SlotClock slotClock,
    ILogManager logManager) : IStoppableService, IDisposable
{
    private readonly ILogger _logger = logManager.GetClassLogger<PtcDutyRunner>();
    private readonly ValidatorIndexLookup _validators = new(config, node, logManager.GetClassLogger<PtcDutyRunner>());
    private readonly CancellationTokenSource _stopping = new();
    private CancellationTokenRegistration _driverStopped;
    private Task _run = Task.CompletedTask;

    /// <summary>Waits out a delay; tests replace it to advance a manual clock instead of sleeping.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = static (delay, cancellationToken) => Task.Delay(delay, cancellationToken);

    string IStoppableService.Description => "payload timeliness committee duties";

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
        if (_logger.IsInfo) _logger.Info($"Performing payload timeliness committee duties for {_validators.KeyCount} validator keys");
        try
        {
            for (ulong slot = slotClock.CurrentSlot; ; slot = Math.Max(slot + 1, slotClock.CurrentSlot))
            {
                if (spec.IsGloasSlot(slot)) await _validators.Update(spec.GetEpoch(slot), cancellationToken);
                await WaitUntil(slotClock.DeadlineMilliseconds(slot, GloasTiming.PayloadAttestationDueBps), cancellationToken);
                if (_validators.Indices.Length > 0) await VoteAsync(slot, await GetDutiesAsync(slot, cancellationToken), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        if (_logger.IsInfo) _logger.Info("Payload timeliness committee duties stopped");
    }

    private async Task WaitUntil(long unixMilliseconds, CancellationToken cancellationToken)
    {
        // Timers can fire marginally early, and a duty must not be performed before its deadline.
        for (long remaining = unixMilliseconds - slotClock.UnixMilliseconds; remaining > 0; remaining = unixMilliseconds - slotClock.UnixMilliseconds)
            await Delay(TimeSpan.FromMilliseconds(remaining), cancellationToken);
    }

    private async Task<List<PtcDuty>> GetDutiesAsync(ulong slot, CancellationToken cancellationToken)
    {
        List<PtcDuty> duties = [];
        try
        {
            foreach (PtcDuty duty in (await ptcApi.GetPtcDuties(spec.GetEpoch(slot), _validators.Indices, cancellationToken)).Duties)
            {
                if (duty.Slot == slot) duties.Add(duty);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            ValidatorDuty.LogFailure(_logger, $"Fetching the payload timeliness committee duties of slot {slot}", e);
        }

        return duties;
    }

    /// <summary>Has every validator on duty sign what the node saw of the payload of <paramref name="slot"/> and submits the votes in one call.</summary>
    private async Task VoteAsync(ulong slot, List<PtcDuty> duties, CancellationToken cancellationToken)
    {
        if (duties.Count == 0) return;
        try
        {
            if (await ValidatorDuty.RefusalToPerform(node, slotClock, slot, cancellationToken) is { } refusal)
            {
                Skip(refusal.Reason, duties.Count, refusal.Detail);
                return;
            }

            if (await ptcApi.ProducePayloadAttestationData(slot, cancellationToken) is not { } data)
            {
                Skip("NoBlock", duties.Count, $"the node saw no block for slot {slot}");
                return;
            }

            Task<BlsSignature?>[] signing = new Task<BlsSignature?>[duties.Count];
            for (int i = 0; i < signing.Length; i++)
            {
                PtcDuty duty = duties[i];
                signing[i] = ValidatorDuty.SignAsync(() => signer.SignPayloadAttestation(duty.PublicKey, data, cancellationToken), Skip, cancellationToken);
            }

            BlsSignature?[] signatures = await Task.WhenAll(signing);
            List<PayloadAttestationMessage> votes = [];
            for (int i = 0; i < signatures.Length; i++)
            {
                if (signatures[i] is { } signature) votes.Add(new PayloadAttestationMessage { ValidatorIndex = duties[i].ValidatorIndex, Data = data, Signature = signature });
            }

            if (votes.Count == 0) return;
            IReadOnlyList<SubmissionFailure> failures = await ptcApi.SubmitPayloadAttestations(votes, cancellationToken);
            foreach (SubmissionFailure failure in failures)
                Skip("RefusedOnSubmit", 1, $"the node refused the payload attestation of validator {votes[failure.Index].ValidatorIndex}: {failure.Message}");

            Interlocked.Add(ref Metrics.ValidatorPayloadAttestationsSubmittedCount, (ulong)(votes.Count - failures.Count));
            if (_logger.IsInfo) _logger.Info($"Submitted {votes.Count - failures.Count} payload attestations for slot {slot}");
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Skip(e is BeaconNodeApiException nodeRefusal ? nodeRefusal.Error.ToString() : "Failed", duties.Count, e.Message);
            if (e is not BeaconNodeApiException && _logger.IsError) _logger.Error($"Payload attestations of slot {slot} failed unexpectedly.", e);
        }
    }

    private void Skip(string reason, int dutyCount, string detail)
    {
        Metrics.BeaconChainValidatorPayloadAttestationsSkipped.AddOrUpdate(new StringLabel(reason), dutyCount, (_, skipped) => skipped + dutyCount);
        if (_logger.IsWarn) _logger.Warn($"Skipped {dutyCount} payload timeliness committee duties: {detail}");
    }
}
