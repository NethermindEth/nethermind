// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.Config;
using Nethermind.Core.Collections;
using Nethermind.Core.Exceptions;
using Nethermind.Core.ServiceStopper;
using Nethermind.BeaconChain.ValidatorClient.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorClient.AttesterDuties;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.ValidatorClient;

/// <summary>Runs the attester and aggregation duties of the configured validators slot by slot, through <see cref="Attester"/> and <see cref="Aggregator"/>.</summary>
/// <remarks>
/// <para>
/// Each slot it first looks up keys not yet scheduled for activation (once an epoch). At the attestation deadline, a third into the slot,
/// it polls the duties of the slot's epoch and the next, replacing them whenever the node answers, which is how a re-org that
/// changes their dependent root is picked up, and the <see cref="Attester"/> attests.
/// </para>
/// <para>
/// Aggregation rides on the same duties, so they are fetched in one place and handed to the <see cref="Aggregator"/> once the slot is
/// attested to, usually an epoch ahead of their slot. It aggregates at the aggregation deadline, two thirds into the slot, for the data attested to.
/// </para>
/// <para>A duty that fails, for whatever reason, is skipped, logged and counted; the next slot runs regardless.</para>
/// </remarks>
public sealed class AttesterDutyRunner(
    IValidatorClientConfig config,
    IBeaconNodeValidatorApi node,
    IAttesterApi attesterApi,
    Attester attester,
    Aggregator aggregator,
    BeaconChainSpec spec,
    SlotClock slotClock,
    ILogManager logManager) : IStoppableService, IDisposable
{
    private readonly ILogger _logger = logManager.GetClassLogger<AttesterDutyRunner>();
    private readonly long _attestationDueMilliseconds = (long)(spec.SecondsPerSlot * 1000 * GloasTiming.AttestationDueBps / Presets.BasisPoints);
    private readonly long _aggregateDueMilliseconds = (long)(spec.SecondsPerSlot * 1000 * GloasTiming.AggregateDueBps / Presets.BasisPoints);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Dictionary<ulong, DutiesResult<AttesterDuty>> _dutiesByEpoch = [];
    private readonly Dictionary<ulong, BlsPublicKey> _keysByIndex = [];
    private BlsPublicKey[] _unsettledKeys = ParsePublicKeys(config.PublicKeys);
    private ulong[] _validatorIndices = [];
    private ulong? _keysLookedUpInEpoch;
    private CancellationTokenRegistration _driverStopped;
    private Task _run = Task.CompletedTask;

    /// <summary>Waits out a delay; tests replace it to advance a manual clock instead of sleeping.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = static (delay, cancellationToken) => Task.Delay(delay, cancellationToken);

    string IStoppableService.Description => "attester and aggregation duties";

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
                await WaitUntil(slotClock.SlotStartMilliseconds(slot) + _attestationDueMilliseconds, cancellationToken);
                using ArrayPoolList<AttesterDuty> duties = await PrepareAsync(slot, validatorIndices, cancellationToken);
                AttestationData? data = await attester.AttestAsync(slot, duties, cancellationToken);
                await aggregator.SubscribeAsync(slot, _dutiesByEpoch.Values, cancellationToken);

                List<(AttesterDuty Duty, BlsSignature SelectionProof)> aggregations = aggregator.AggregationsOf(duties);
                if (aggregations.Count == 0) continue;
                await WaitUntil(slotClock.SlotStartMilliseconds(slot) + _aggregateDueMilliseconds, cancellationToken);
                await aggregator.AggregateAsync(slot, data, aggregations, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        if (_logger.IsInfo) _logger.Info("Attester duties stopped");
    }

    private async Task WaitUntil(long unixMilliseconds, CancellationToken cancellationToken)
    {
        // Timers can fire marginally early, and a duty must not be performed before its deadline.
        for (long remaining = unixMilliseconds - slotClock.UnixMilliseconds; remaining > 0; remaining = unixMilliseconds - slotClock.UnixMilliseconds)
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
                ValidatorDuty.LogFailure(_logger, "Looking up the validator keys", e);
            }
        }

        return _validatorIndices;
    }

    private async Task<ArrayPoolList<AttesterDuty>> PrepareAsync(ulong slot, ulong[] validatorIndices, CancellationToken cancellationToken)
    {
        ulong epoch = spec.GetEpoch(slot);
        foreach (ulong knownEpoch in _dutiesByEpoch.Keys)
        {
            if (knownEpoch < epoch) _dutiesByEpoch.Remove(knownEpoch);
        }

        if (validatorIndices.Length == 0) return new ArrayPoolList<AttesterDuty>(0);
        // An epoch's first slot is prepared during the previous epoch, when the node still refuses the duties of the epoch after it.
        ulong lastDutyEpoch = Math.Min(epoch + 1, slotClock.CurrentEpoch + 1);
        for (ulong dutyEpoch = epoch; dutyEpoch <= lastDutyEpoch; dutyEpoch++)
        {
            // The node refuses Gloas duties; this client performs duties up to Fulu.
            if (dutyEpoch >= spec.GloasForkEpoch) break;
            try
            {
                DutiesResult<AttesterDuty> epochDuties = await attesterApi.GetAttesterDuties(dutyEpoch, validatorIndices, cancellationToken);
                if (_dutiesByEpoch.TryGetValue(dutyEpoch, out DutiesResult<AttesterDuty>? known) && known.DependentRoot != epochDuties.DependentRoot && _logger.IsInfo)
                    _logger.Info($"Attester duties of epoch {dutyEpoch} changed with their dependent root, from {known.DependentRoot} to {epochDuties.DependentRoot}");
                _dutiesByEpoch[dutyEpoch] = epochDuties with { Duties = OwnDuties(slot, epochDuties.Duties) };
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                ValidatorDuty.LogFailure(_logger, $"Fetching the attester duties of epoch {dutyEpoch}", e);
            }
        }

        ArrayPoolList<AttesterDuty> duties = new(0);
        if (_dutiesByEpoch.TryGetValue(epoch, out DutiesResult<AttesterDuty>? slotEpochDuties))
        {
            foreach (AttesterDuty duty in slotEpochDuties.Duties)
            {
                if (duty.Slot == slot) duties.Add(duty);
            }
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

    /// <returns>The <paramref name="duties"/> from <paramref name="slot"/> on whose validator index still holds the key it was looked up for.</returns>
    /// <remarks>
    /// Only final indices are kept, so a mismatch takes a node whose head contradicts the state the key was looked up in. Such a duty is dropped, and once its slot
    /// comes it is counted as skipped and its key looked up again.
    /// </remarks>
    private List<AttesterDuty> OwnDuties(ulong slot, IReadOnlyList<AttesterDuty> duties)
    {
        List<AttesterDuty> own = [with(duties.Count)];
        foreach (AttesterDuty duty in duties)
        {
            // An index forgotten earlier in this poll has no key left to check against.
            if (duty.Slot < slot || !_keysByIndex.TryGetValue(duty.ValidatorIndex, out BlsPublicKey key)) continue;
            if (duty.PublicKey == key)
            {
                own.Add(duty);
            }
            else if (duty.Slot == slot)
            {
                attester.Skip("IndexReassigned", 1, $"validator {duty.ValidatorIndex} is now {duty.PublicKey}, not {key}; looking {key} up again");
                ForgetIndex(duty.ValidatorIndex);
            }
        }

        return own;
    }

    /// <summary>Drops <paramref name="validatorIndex"/> and looks its key up again at the next slot.</summary>
    private void ForgetIndex(ulong validatorIndex)
    {
        _keysByIndex.Remove(validatorIndex, out BlsPublicKey key);
        _validatorIndices = [.. _keysByIndex.Keys];
        _unsettledKeys = [.. _unsettledKeys, key];
        _keysLookedUpInEpoch = null;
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
