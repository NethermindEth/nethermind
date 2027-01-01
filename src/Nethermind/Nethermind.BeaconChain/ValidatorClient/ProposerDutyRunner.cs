// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.Config;
using Nethermind.Core.Collections;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.ServiceStopper;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.ValidatorClient;

/// <summary>Performs the block proposals of the configured validators, talking to the node only through <see cref="IBeaconNodeValidatorApi"/>, <see cref="IProposerApi"/> and <see cref="IGloasProposerApi"/>.</summary>
/// <remarks>
/// <para>
/// A sibling of <see cref="AttesterDutyRunner"/> with its own loop, so a slow block never delays an attestation. Before each slot it looks up
/// keys not yet in the registry (once an epoch), polls the proposer duties of the slot's epoch and the next, and once an epoch tells the node
/// the fee recipient of every validator found (<see cref="IValidatorClientConfig.FeeRecipient"/>). A fetch or preparation that fails is tried
/// again before the next slot.
/// </para>
/// <para>
/// At the start of a slot one of its validators proposes, it checks the node is synced, has the validator sign the randao reveal, asks the node
/// for the block and checks it is that validator's block of the slot paying the configured fee recipient, has the validator sign the block's
/// header, and publishes the block. From Gloas on it then has the validator sign the envelope of the block's payload and publishes that with
/// the payload's blobs; a failure in between leaves a published block without its payload.
/// </para>
/// <para>
/// A validator is never asked to sign a block for a slot at or before one it was already asked to sign a block for. That guard lives in memory
/// only and is lost on restart; the remote signer's slashing protection is the durable one.
/// </para>
/// <para>
/// Constructing one throws <see cref="InvalidConfigurationException"/> when <see cref="IValidatorClientConfig.FeeRecipient"/> is not set to an
/// address. A proposal that fails, for whatever reason, is skipped, logged and counted; the next slot runs regardless.
/// </para>
/// </remarks>
public sealed class ProposerDutyRunner(
    IValidatorClientConfig config,
    IBeaconNodeValidatorApi node,
    IProposerApi proposerApi,
    IGloasProposerApi gloasProposerApi,
    IValidatorSigner signer,
    BeaconChainSpec spec,
    SlotClock slotClock,
    ISlotTimer slotTimer,
    ILogManager logManager) : IStoppableService, IDisposable
{
    private readonly ILogger _logger = logManager.GetClassLogger<ProposerDutyRunner>();
    private readonly Address _feeRecipient = ParseFeeRecipient(config.FeeRecipient);
    private readonly SlotDutyLoop _loop = new("Block proposal duties", slotClock, logManager.GetClassLogger<ProposerDutyRunner>());

    string IStoppableService.Description => "block proposal duties";

    /// <summary>Performs the duties in the background until <see cref="StopAsync"/> is called or <paramref name="driverStopping"/> is cancelled.</summary>
    /// <returns>The background run, which ends without faulting once stopped.</returns>
    public Task Start(CancellationToken driverStopping)
    {
        ValidatorIndexLookup validators = new(config, node, _logger);
        Dictionary<ulong, IReadOnlyList<ProposerDuty>> dutiesByEpoch = [];
        Dictionary<ulong, ulong> lastSignedSlots = [];
        ulong? preparedEpoch = null;
        if (_logger.IsInfo) _logger.Info($"Performing block proposal duties for {validators.KeyCount} validator keys, paying fees to {_feeRecipient}");
        return _loop.Start(async (slot, cancellationToken) =>
        {
            preparedEpoch = await PrepareAsync(slot, validators, dutiesByEpoch, preparedEpoch, cancellationToken);
            await slotTimer.WaitUntil(slotClock.SlotStartMilliseconds(slot), cancellationToken);
            if (DutyAt(slot, dutiesByEpoch) is { } duty) await ProposeAsync(slot, duty, lastSignedSlots, cancellationToken);
        }, driverStopping);
    }

    /// <summary>Stops the duties and waits until no call to the node or the signer is in flight.</summary>
    public Task StopAsync() => _loop.StopAsync();

    public void Dispose() => _loop.Dispose();

    /// <summary>Fetches the duties of the epoch of <paramref name="slot"/> and the next into <paramref name="dutiesByEpoch"/>, and prepares the fee recipient once per epoch.</summary>
    /// <returns>The epoch the fee recipient is prepared for, which is <paramref name="preparedEpoch"/> unless this call prepared it.</returns>
    private async Task<ulong?> PrepareAsync(ulong slot, ValidatorIndexLookup validators, Dictionary<ulong, IReadOnlyList<ProposerDuty>> dutiesByEpoch, ulong? preparedEpoch, CancellationToken cancellationToken)
    {
        ulong epoch = spec.GetEpoch(slot);
        foreach (ulong knownEpoch in dutiesByEpoch.Keys)
        {
            if (knownEpoch < epoch) dutiesByEpoch.Remove(knownEpoch);
        }

        await validators.Update(epoch, cancellationToken);
        if (validators.Indices.Length == 0) return preparedEpoch;
        HashSet<ulong> ours = [.. validators.Indices];
        // An epoch's first slot is prepared during the previous epoch, when the node still refuses the duties of the epoch after it.
        ulong lastDutyEpoch = Math.Min(epoch + 1, slotClock.CurrentEpoch + 1);
        for (ulong dutyEpoch = epoch; dutyEpoch <= lastDutyEpoch; dutyEpoch++)
        {
            try
            {
                List<ProposerDuty> duties = [];
                foreach (ProposerDuty duty in (await proposerApi.GetProposerDuties(dutyEpoch, cancellationToken)).Duties)
                {
                    if (ours.Contains(duty.ValidatorIndex)) duties.Add(duty);
                }

                dutiesByEpoch[dutyEpoch] = duties;
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                ValidatorDuty.LogFailure(_logger, $"Fetching the proposer duties of epoch {dutyEpoch}", e);
            }
        }

        if (preparedEpoch == epoch) return preparedEpoch;
        using ArrayPoolList<ProposerPreparation> preparations = new(validators.Indices.Length);
        foreach (ulong validatorIndex in validators.Indices) preparations.Add(new ProposerPreparation(validatorIndex, _feeRecipient));
        try
        {
            await proposerApi.PrepareBeaconProposers(preparations, cancellationToken);
            return epoch;
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            ValidatorDuty.LogFailure(_logger, "Preparing the fee recipient of the proposers", e);
            return preparedEpoch;
        }
    }

    private ProposerDuty? DutyAt(ulong slot, Dictionary<ulong, IReadOnlyList<ProposerDuty>> dutiesByEpoch)
    {
        if (!dutiesByEpoch.TryGetValue(spec.GetEpoch(slot), out IReadOnlyList<ProposerDuty>? duties)) return null;
        foreach (ProposerDuty duty in duties)
        {
            if (duty.Slot == slot) return duty;
        }

        return null;
    }

    /// <summary>Has the proposer of <paramref name="slot"/> sign the node's block of it and publishes the block (phase0/validator.md "Block proposal").</summary>
    /// <param name="lastSignedSlots">The last slot each validator was asked to sign a block for, which this call records before asking.</param>
    private async Task ProposeAsync(ulong slot, ProposerDuty duty, Dictionary<ulong, ulong> lastSignedSlots, CancellationToken cancellationToken)
    {
        try
        {
            if (await ValidatorDuty.RefusalToPerform(node, slotClock, slot, cancellationToken) is { } refusal)
            {
                Skip(refusal.Reason, 1, refusal.Detail);
                return;
            }

            if (lastSignedSlots.TryGetValue(duty.ValidatorIndex, out ulong signedSlot) && signedSlot >= slot)
            {
                Skip("AlreadySigned", 1, $"validator {duty.ValidatorIndex} was already asked to sign a block for slot {signedSlot}");
                return;
            }

            ulong epoch = spec.GetEpoch(slot);
            if (await ValidatorDuty.SignAsync(() => signer.SignRandaoReveal(duty.PublicKey, epoch, cancellationToken), Skip, cancellationToken) is not { } randaoReveal) return;
            if (spec.IsGloasSlot(slot))
            {
                await ProposeGloasAsync(slot, duty, randaoReveal, lastSignedSlots, cancellationToken);
                return;
            }

            ProducedBlock produced = await proposerApi.ProduceBlock(slot, randaoReveal, Hash256.Zero, cancellationToken);
            BeaconBlock block = produced.Block;
            if (block.Body?.ExecutionPayload is not { } payload || !IsExpected(slot, duty, block.Slot, block.ProposerIndex, payload.FeeRecipient)) return;
            BeaconBlockHeader header = new() { Slot = block.Slot, ProposerIndex = block.ProposerIndex, ParentRoot = block.ParentRoot, StateRoot = block.StateRoot, BodyRoot = SszRoots.HashTreeRoot(block.Body) };
            if (await SignBlockAsync(duty, header, lastSignedSlots, cancellationToken) is not { } signature) return;

            bool imported = await proposerApi.PublishBlock(new SignedBlockContents(new SignedBeaconBlock { Message = block, Signature = signature }, produced.Blobs, produced.KzgProofs), cancellationToken);
            if (!imported)
            {
                Metrics.BeaconChainValidatorBlocksNotImported++;
                if (_logger.IsWarn) _logger.Warn($"Published block {SszRoots.HashTreeRoot(block)} of slot {slot} for validator {duty.ValidatorIndex}, but the node failed to import it");
                return;
            }

            Metrics.BeaconChainValidatorBlocksProposed++;
            if (_logger.IsInfo) _logger.Info($"Proposed block {SszRoots.HashTreeRoot(block)} of slot {slot} for validator {duty.ValidatorIndex} with {produced.Blobs.Count} blobs");
        }
        catch (BeaconNodeApiException e) when (e.Error == BeaconNodeApiError.ColumnsUnpublished)
        {
            Metrics.BeaconChainValidatorBlocksPartiallyPublished++;
            if (_logger.IsWarn) _logger.Warn($"Published the block of slot {slot} for validator {duty.ValidatorIndex}, but not all of its data column sidecars: {e.Message}");
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Skip(e is BeaconNodeApiException nodeRefusal ? nodeRefusal.Error.ToString() : "Failed", 1, e.Message);
            if (e is not BeaconNodeApiException && _logger.IsError) _logger.Error($"Block proposal of slot {slot} failed unexpectedly.", e);
        }
    }

    /// <summary>The Gloas part of <see cref="ProposeAsync"/>: publishes the signed block, then the signed envelope of its payload (gloas/validator.md "Block proposal").</summary>
    private async Task ProposeGloasAsync(ulong slot, ProposerDuty duty, BlsSignature randaoReveal, Dictionary<ulong, ulong> lastSignedSlots, CancellationToken cancellationToken)
    {
        ProducedGloasBlock produced = await gloasProposerApi.ProduceGloasBlock(slot, randaoReveal, Hash256.Zero, cancellationToken);
        BeaconBlockGloas block = produced.Block;
        if (block.Body?.SignedExecutionPayloadBid?.Message is not { } bid || !IsExpected(slot, duty, block.Slot, block.ProposerIndex, bid.FeeRecipient)) return;
        BeaconBlockHeader header = new() { Slot = block.Slot, ProposerIndex = block.ProposerIndex, ParentRoot = block.ParentRoot, StateRoot = block.StateRoot, BodyRoot = SszRoots.HashTreeRoot(block.Body) };
        if (await SignBlockAsync(duty, header, lastSignedSlots, cancellationToken) is not { } signature) return;

        await gloasProposerApi.PublishGloasBlock(new SignedBeaconBlockGloas { Message = block, Signature = signature }, cancellationToken);
        Metrics.BeaconChainValidatorBlocksProposed++;
        if (await ValidatorDuty.SignAsync(() => signer.SignExecutionPayloadEnvelope(duty.PublicKey, produced.Envelope, cancellationToken), Skip, cancellationToken) is not { } envelopeSignature) return;
        await gloasProposerApi.PublishExecutionPayloadEnvelope(new SignedExecutionPayloadEnvelope { Message = produced.Envelope, Signature = envelopeSignature }, produced.Blobs, produced.KzgProofs, cancellationToken);
        if (_logger.IsInfo) _logger.Info($"Proposed block {produced.Envelope.BeaconBlockRoot} of slot {slot} for validator {duty.ValidatorIndex} and its payload with {produced.Blobs.Count} blobs");
    }

    /// <summary>Whether the node's block is the one the validator is to sign; one that is not is counted as skipped.</summary>
    private bool IsExpected(ulong slot, ProposerDuty duty, ulong blockSlot, ulong proposerIndex, Address? feeRecipient)
    {
        if (blockSlot == slot && proposerIndex == duty.ValidatorIndex && feeRecipient == _feeRecipient) return true;
        Skip("UnexpectedBlock", 1, $"the node's block for slot {slot} is of slot {blockSlot} and proposer {proposerIndex}, paying {feeRecipient}");
        return false;
    }

    private Task<BlsSignature?> SignBlockAsync(ProposerDuty duty, BeaconBlockHeader header, Dictionary<ulong, ulong> lastSignedSlots, CancellationToken cancellationToken)
    {
        // Recorded before asking: a request that fails in transit may still have been signed.
        lastSignedSlots[duty.ValidatorIndex] = header.Slot;
        return ValidatorDuty.SignAsync(() => signer.SignBlock(duty.PublicKey, header, cancellationToken), Skip, cancellationToken);
    }

    private void Skip(string reason, int dutyCount, string detail)
    {
        Metrics.BeaconChainValidatorProposalsSkipped.AddOrUpdate(new StringLabel(reason), dutyCount, (_, skipped) => skipped + dutyCount);
        if (_logger.IsWarn) _logger.Warn($"Skipped {dutyCount} block proposal duties: {detail}");
    }

    private static Address ParseFeeRecipient(string? feeRecipient) =>
        HexConvert.TryParseAddress(feeRecipient, out Address? address)
            ? address
            : throw new InvalidConfigurationException($"ValidatorClient.FeeRecipient '{feeRecipient}' is not a 0x-prefixed 20-byte execution address; it is required to propose blocks.", ExitCodes.ForbiddenOptionValue);
}
