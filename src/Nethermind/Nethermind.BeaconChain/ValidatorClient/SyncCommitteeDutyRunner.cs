// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;
using Nethermind.Core.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Core.ServiceStopper;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.ValidatorClient;

/// <summary>Performs the sync committee duties of the configured validators, talking to the node only through <see cref="IBeaconNodeValidatorApi"/> and <see cref="ISyncCommitteeApi"/>.</summary>
/// <remarks>
/// <para>
/// A sibling of <see cref="AttesterDutyRunner"/> with its own loop, so a slow node or signer here never delays an attestation. Once an epoch
/// it looks up keys not yet in the registry, fetches the sync duties of the current sync committee period and, from
/// <see cref="NextPeriodLeadEpochs"/> before its end, of the next one, and subscribes the node to the subnets of every validator on duty
/// until its period ends. A fetch or subscription that fails is tried again next slot.
/// </para>
/// <para>
/// A committee signs from the last slot before its period until the last slot but one of it (altair/validator.md "Sync Committee"), so the
/// message of a slot is signed by the committee of the next slot's period. A third into each slot the validators on duty sign the head
/// block root, and the messages are submitted in one call. Meanwhile each signs a selection proof for each subcommittee it is in, so that
/// two thirds in only one signature is left: each one selected signs the node's contribution of its subcommittee for that root, and the
/// contributions are submitted in one call.
/// </para>
/// <para>A duty that fails, for whatever reason, is skipped, logged and counted; the next slot runs regardless. Gloas slots are not performed.</para>
/// </remarks>
public sealed class SyncCommitteeDutyRunner(
    IValidatorClientConfig config,
    IBeaconNodeValidatorApi node,
    ISyncCommitteeApi syncCommitteeApi,
    IValidatorSigner signer,
    BeaconChainSpec spec,
    SlotClock slotClock,
    ILogManager logManager) : IStoppableService, IDisposable
{
    /// <summary>
    /// The epochs before a sync committee period from which its duties are fetched and its subnets joined: the most of the 1 to
    /// <c>SYNC_COMMITTEE_SUBNET_COUNT</c> epochs altair/validator.md "Sync committee subnet stability" draws from.
    /// </summary>
    internal const ulong NextPeriodLeadEpochs = SyncCommitteeContribution.SubnetCount;

    private readonly ILogger _logger = logManager.GetClassLogger<SyncCommitteeDutyRunner>();
    private readonly ValidatorIndexLookup _validators = new(config, node, logManager.GetClassLogger<SyncCommitteeDutyRunner>());
    private readonly long _syncMessageDueMilliseconds = (long)(spec.SecondsPerSlot * 1000 * GloasTiming.SyncMessageDueBps / Presets.BasisPoints);
    private readonly long _contributionDueMilliseconds = (long)(spec.SecondsPerSlot * 1000 * GloasTiming.ContributionDueBps / Presets.BasisPoints);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Dictionary<ulong, IReadOnlyList<SyncDuty>> _dutiesByPeriod = [];
    private ulong? _preparedEpoch;
    private CancellationTokenRegistration _driverStopped;
    private Task _run = Task.CompletedTask;

    /// <summary>Waits out a delay; tests replace it to advance a manual clock instead of sleeping.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = static (delay, cancellationToken) => Task.Delay(delay, cancellationToken);

    string IStoppableService.Description => "sync committee duties";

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
        if (_logger.IsInfo) _logger.Info($"Performing sync committee duties for {_validators.KeyCount} validator keys");
        try
        {
            for (ulong slot = slotClock.CurrentSlot; ; slot = Math.Max(slot + 1, slotClock.CurrentSlot))
            {
                await PrepareAsync(slot, cancellationToken);
                await WaitUntil(slotClock.SlotStartMilliseconds(slot) + _syncMessageDueMilliseconds, cancellationToken);
                IReadOnlyList<SyncDuty> duties = DutiesAt(slot);
                if (duties.Count == 0) continue;

                if (await HeadRootToSignAsync(slot, duties.Count, cancellationToken) is not { } headRoot) continue;
                Task signingMessages = SignMessagesAsync(slot, headRoot, duties, cancellationToken);
                Task<List<(SyncDuty Duty, ulong SubcommitteeIndex, BlsSignature SelectionProof)>> selecting = SelectAggregationsAsync(slot, duties, cancellationToken);
                await Task.WhenAll(signingMessages, selecting);
                await WaitUntil(slotClock.SlotStartMilliseconds(slot) + _contributionDueMilliseconds, cancellationToken);
                await ContributeAsync(slot, headRoot, await selecting, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        if (_logger.IsInfo) _logger.Info("Sync committee duties stopped");
    }

    private async Task WaitUntil(long unixMilliseconds, CancellationToken cancellationToken)
    {
        // Timers can fire marginally early, and a duty must not be performed before its deadline.
        for (long remaining = unixMilliseconds - slotClock.UnixMilliseconds; remaining > 0; remaining = unixMilliseconds - slotClock.UnixMilliseconds)
            await Delay(TimeSpan.FromMilliseconds(remaining), cancellationToken);
    }

    private async Task PrepareAsync(ulong slot, CancellationToken cancellationToken)
    {
        ulong epoch = spec.GetEpoch(slot);
        ulong period = epoch / Presets.EpochsPerSyncCommitteePeriod;
        foreach (ulong knownPeriod in _dutiesByPeriod.Keys)
        {
            if (knownPeriod < period) _dutiesByPeriod.Remove(knownPeriod);
        }

        await _validators.Update(epoch, cancellationToken);
        if (_validators.Indices.Length == 0 || _preparedEpoch == epoch) return;

        bool prepared = true;
        List<SyncCommitteeSubscription> subscriptions = [];
        ulong lastPeriod = epoch + NextPeriodLeadEpochs >= (period + 1) * Presets.EpochsPerSyncCommitteePeriod ? period + 1 : period;
        for (ulong dutyPeriod = period; dutyPeriod <= lastPeriod; dutyPeriod++)
        {
            ulong dutyEpoch = Math.Max(epoch, dutyPeriod * Presets.EpochsPerSyncCommitteePeriod);
            // The node refuses Gloas duties; this client performs duties up to Fulu.
            if (dutyEpoch >= spec.GloasForkEpoch) break;
            try
            {
                DutiesResult<SyncDuty> duties = await syncCommitteeApi.GetSyncDuties(dutyEpoch, _validators.Indices, cancellationToken);
                _dutiesByPeriod[dutyPeriod] = duties.Duties;
                foreach (SyncDuty duty in duties.Duties)
                    subscriptions.Add(new SyncCommitteeSubscription(duty.ValidatorIndex, duty.ValidatorSyncCommitteeIndices, (dutyPeriod + 1) * Presets.EpochsPerSyncCommitteePeriod));
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                prepared = false;
                ValidatorDuty.LogFailure(_logger, $"Fetching the sync committee duties of period {dutyPeriod}", e);
            }
        }

        if (subscriptions.Count > 0)
        {
            try
            {
                await syncCommitteeApi.SubscribeToSyncCommittees(subscriptions, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                prepared = false;
                ValidatorDuty.LogFailure(_logger, "Subscribing to the sync committee subnets", e);
            }
        }

        if (prepared) _preparedEpoch = epoch;
    }

    /// <summary>The duties of the validators that sign the message of <paramref name="slot"/>: those of the committee of the next slot's period.</summary>
    private IReadOnlyList<SyncDuty> DutiesAt(ulong slot) =>
        spec.GetEpoch(slot) < spec.GloasForkEpoch && _dutiesByPeriod.TryGetValue(spec.GetEpoch(slot + 1) / Presets.EpochsPerSyncCommitteePeriod, out IReadOnlyList<SyncDuty>? duties)
            ? duties
            : [];

    /// <summary>Reads the head block root the validators on duty sign at <paramref name="slot"/>, unless the node refuses the slot's duties.</summary>
    /// <returns>The head block root, or <c>null</c> when the slot's messages are skipped.</returns>
    /// <remarks>
    /// Read before any signing: an optimistic node must sign neither a sync committee message nor a selection proof
    /// (bellatrix/optimistic-sync.md "Participating in sync committees").
    /// </remarks>
    private async Task<Hash256?> HeadRootToSignAsync(ulong slot, int dutyCount, CancellationToken cancellationToken)
    {
        try
        {
            if (await ValidatorDuty.RefusalToPerform(node, slotClock, slot, cancellationToken) is not { } refusal) return await node.GetHeadBlockRoot(cancellationToken);
            SkipMessages(refusal.Reason, dutyCount, refusal.Detail);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            SkipMessages(e is BeaconNodeApiException nodeRefusal ? nodeRefusal.Error.ToString() : "Failed", dutyCount, e.Message);
        }

        return null;
    }

    /// <summary>Has every validator on duty sign <paramref name="headRoot"/> and submits the messages in one call (altair/validator.md "Sync committee messages").</summary>
    private async Task SignMessagesAsync(ulong slot, Hash256 headRoot, IReadOnlyList<SyncDuty> duties, CancellationToken cancellationToken)
    {
        try
        {
            Task<BlsSignature?>[] signing = new Task<BlsSignature?>[duties.Count];
            for (int i = 0; i < signing.Length; i++)
            {
                SyncDuty duty = duties[i];
                signing[i] = ValidatorDuty.SignAsync(() => signer.SignSyncCommitteeMessage(duty.PublicKey, slot, headRoot, cancellationToken), SkipMessages, cancellationToken);
            }

            BlsSignature?[] signatures = await Task.WhenAll(signing);
            List<SyncCommitteeMessage> messages = [];
            for (int i = 0; i < signatures.Length; i++)
            {
                if (signatures[i] is { } signature)
                    messages.Add(new SyncCommitteeMessage { Slot = slot, BeaconBlockRoot = headRoot, ValidatorIndex = duties[i].ValidatorIndex, Signature = signature });
            }

            if (messages.Count == 0) return;
            IReadOnlyList<SubmissionFailure> failures = await syncCommitteeApi.SubmitSyncCommitteeMessages(messages, cancellationToken);
            foreach (SubmissionFailure failure in failures)
                SkipMessages("RefusedOnSubmit", 1, $"the node refused the sync committee message of validator {messages[failure.Index].ValidatorIndex}: {failure.Message}");

            Interlocked.Add(ref Metrics.ValidatorSyncCommitteeMessagesSubmittedCount, (ulong)(messages.Count - failures.Count));
            if (_logger.IsInfo) _logger.Info($"Submitted {messages.Count - failures.Count} sync committee messages for slot {slot}");
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            SkipMessages(e is BeaconNodeApiException nodeRefusal ? nodeRefusal.Error.ToString() : "Failed", duties.Count, e.Message);
            if (e is not BeaconNodeApiException && _logger.IsError) _logger.Error($"Sync committee messages of slot {slot} failed unexpectedly.", e);
        }
    }

    /// <summary>Has each validator on duty sign a selection proof for each of its subcommittees (altair/validator.md "Aggregation selection").</summary>
    /// <returns>The subcommittees whose contribution a validator is selected to aggregate, with the proof that selects it.</returns>
    private async Task<List<(SyncDuty Duty, ulong SubcommitteeIndex, BlsSignature SelectionProof)>> SelectAggregationsAsync(ulong slot, IReadOnlyList<SyncDuty> duties, CancellationToken cancellationToken)
    {
        List<(SyncDuty Duty, ulong SubcommitteeIndex)> memberships = [];
        foreach (SyncDuty duty in duties)
        {
            HashSet<ulong> subcommittees = [];
            foreach (ulong position in duty.ValidatorSyncCommitteeIndices)
            {
                if (subcommittees.Add(position / SyncCommitteeContribution.SubcommitteeSize)) memberships.Add((duty, position / SyncCommitteeContribution.SubcommitteeSize));
            }
        }

        Task<BlsSignature?>[] proving = new Task<BlsSignature?>[memberships.Count];
        for (int i = 0; i < proving.Length; i++)
        {
            (SyncDuty duty, ulong subcommitteeIndex) = memberships[i];
            proving[i] = ValidatorDuty.SignAsync(() => signer.SignSyncCommitteeSelectionProof(duty.PublicKey, slot, subcommitteeIndex, cancellationToken), (_, _, detail) =>
            {
                if (_logger.IsWarn) _logger.Warn($"No selection proof for validator {duty.ValidatorIndex} in sync subcommittee {subcommitteeIndex} at slot {slot}: {detail}");
            }, cancellationToken);
        }

        BlsSignature?[] selectionProofs = await Task.WhenAll(proving);
        List<(SyncDuty Duty, ulong SubcommitteeIndex, BlsSignature SelectionProof)> aggregations = [];
        for (int i = 0; i < selectionProofs.Length; i++)
        {
            if (selectionProofs[i] is { } selectionProof && BeaconStateAccessors.IsSyncCommitteeAggregator(selectionProof))
                aggregations.Add((memberships[i].Duty, memberships[i].SubcommitteeIndex, selectionProof));
        }

        return aggregations;
    }

    /// <summary>
    /// Has the validator of each of <paramref name="aggregations"/> sign the node's contribution of the subcommittee for
    /// <paramref name="blockRoot"/>, and submits each once signed (altair/validator.md "Sync committee contributions").
    /// </summary>
    /// <param name="blockRoot">The block root the messages of the slot signed.</param>
    private async Task ContributeAsync(ulong slot, Hash256 blockRoot, List<(SyncDuty Duty, ulong SubcommitteeIndex, BlsSignature SelectionProof)> aggregations, CancellationToken cancellationToken)
    {
        if (aggregations.Count == 0) return;

        try
        {
            if (await ValidatorDuty.RefusalToPerform(node, slotClock, slot, cancellationToken) is { } refusal)
            {
                SkipContributions(refusal.Reason, aggregations.Count, refusal.Detail);
                return;
            }

            Dictionary<ulong, SyncCommitteeContribution?> contributions = [];
            List<(SyncDuty Duty, ContributionAndProof ContributionAndProof)> signing = [];
            foreach ((SyncDuty duty, ulong subcommitteeIndex, BlsSignature selectionProof) in aggregations)
            {
                if (!contributions.TryGetValue(subcommitteeIndex, out SyncCommitteeContribution? contribution))
                    contributions[subcommitteeIndex] = contribution = await GetContributionAsync(slot, subcommitteeIndex, blockRoot, cancellationToken);
                if (contribution is null)
                    SkipContributions("NotFound", 1, $"the node holds no sync committee message of subcommittee {subcommitteeIndex} at slot {slot} for validator {duty.ValidatorIndex} to aggregate");
                else
                    signing.Add((duty, new ContributionAndProof { AggregatorIndex = duty.ValidatorIndex, Contribution = contribution, SelectionProof = selectionProof }));
            }

            Task<bool>[] submitting = new Task<bool>[signing.Count];
            for (int i = 0; i < submitting.Length; i++)
                submitting[i] = SignAndSubmitAsync(slot, signing[i].Duty, signing[i].ContributionAndProof, cancellationToken);

            int submitted = (await Task.WhenAll(submitting)).Count(static accepted => accepted);
            if (submitted == 0) return;
            Interlocked.Add(ref Metrics.ValidatorSyncCommitteeContributionsSubmittedCount, (ulong)submitted);
            if (_logger.IsInfo) _logger.Info($"Submitted {submitted} sync committee contributions for slot {slot}");
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            SkipContributions(e is BeaconNodeApiException nodeRefusal ? nodeRefusal.Error.ToString() : "Failed", aggregations.Count, e.Message);
            if (e is not BeaconNodeApiException && _logger.IsError) _logger.Error($"Sync committee contributions of slot {slot} failed unexpectedly.", e);
        }
    }

    /// <summary>Has the aggregator sign <paramref name="contributionAndProof"/> and submits it as soon as it is signed.</summary>
    /// <returns>Whether the node took the contribution.</returns>
    /// <remarks>Each is submitted on its own, so a stalled signing request delays no other aggregator's contribution.</remarks>
    private async Task<bool> SignAndSubmitAsync(ulong slot, SyncDuty duty, ContributionAndProof contributionAndProof, CancellationToken cancellationToken)
    {
        try
        {
            if (await ValidatorDuty.SignAsync(() => signer.SignContributionAndProof(duty.PublicKey, contributionAndProof, cancellationToken), SkipContributions, cancellationToken) is not { } signature)
                return false;

            IReadOnlyList<SubmissionFailure> failures = await syncCommitteeApi.SubmitContributionAndProofs([new SignedContributionAndProof { Message = contributionAndProof, Signature = signature }], cancellationToken);
            if (failures.Count == 0) return true;
            SkipContributions("RefusedOnSubmit", 1, $"the node refused the contribution of validator {duty.ValidatorIndex}: {failures[0].Message}");
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            SkipContributions(e is BeaconNodeApiException nodeRefusal ? nodeRefusal.Error.ToString() : "Failed", 1, e.Message);
            if (e is not BeaconNodeApiException && _logger.IsError) _logger.Error($"The sync committee contribution of validator {duty.ValidatorIndex} at slot {slot} failed unexpectedly.", e);
        }

        return false;
    }

    private async Task<SyncCommitteeContribution?> GetContributionAsync(ulong slot, ulong subcommitteeIndex, Hash256 blockRoot, CancellationToken cancellationToken)
    {
        try
        {
            return await syncCommitteeApi.ProduceSyncCommitteeContribution(slot, subcommitteeIndex, blockRoot, cancellationToken);
        }
        catch (BeaconNodeApiException e) when (e.Error == BeaconNodeApiError.NotFound)
        {
            return null;
        }
    }

    private void SkipMessages(string reason, int dutyCount, string detail)
    {
        Metrics.BeaconChainValidatorSyncCommitteeMessagesSkipped.AddOrUpdate(new StringLabel(reason), dutyCount, (_, skipped) => skipped + dutyCount);
        if (_logger.IsWarn) _logger.Warn($"Skipped {dutyCount} sync committee message duties: {detail}");
    }

    private void SkipContributions(string reason, int dutyCount, string detail)
    {
        Metrics.BeaconChainValidatorSyncCommitteeContributionsSkipped.AddOrUpdate(new StringLabel(reason), dutyCount, (_, skipped) => skipped + dutyCount);
        if (_logger.IsWarn) _logger.Warn($"Skipped {dutyCount} sync committee aggregation duties: {detail}");
    }
}
