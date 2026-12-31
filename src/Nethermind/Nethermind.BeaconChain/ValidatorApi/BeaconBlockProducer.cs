// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.SyncCommittee;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.Consensus.Producers;
using Nethermind.Core.Collections;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using ExecutionPayload = Nethermind.BeaconChain.Types.ExecutionPayload;

namespace Nethermind.BeaconChain.ValidatorApi;

/// <summary>Builds the unsigned Fulu blocks <see cref="IBeaconNodeValidatorApi.ProduceBlock"/> serves (phase0/validator.md "Block proposal").</summary>
/// <remarks>
/// <para>
/// A block is built on the head state processed to its slot, which <see cref="BlockImporter.AdvanceForProposal"/> copies, with the payload
/// the local execution layer builds. That build starts in <see cref="PreparePayloadAsync"/>, two thirds into the slot before, when a prepared
/// validator proposes the next slot; otherwise it starts when the block is asked for and the execution layer has no time to fill it.
/// </para>
/// <para>
/// Attestations are packed greedily from the on-chain aggregates of the <see cref="BlockAttestationPool"/>, the one whose new participation
/// flags reward the proposer most first, ranked again against the flags of those packed before it: each is run through
/// <c>process_attestation</c> on a copy of the block's state, and one is kept only when it passes and sets a participation flag the state
/// does not have yet, up to <c>MAX_ATTESTATIONS_ELECTRA</c>. The sync aggregate combines the best contribution held of each
/// subcommittee for the previous slot and the parent root, and is kept only when <c>process_sync_aggregate</c> accepts it with its
/// signature. Slashings, voluntary exits and BLS-to-execution changes are left empty: the node pools none.
/// </para>
/// <para>
/// The state root comes from running the block through the state transition without signature checks. A block that fails it is built again
/// without attestations and sync aggregate; one that fails again is refused, so a block that fails its own transition is never handed out.
/// </para>
/// <para>Thread safety: not thread-safe; only the import worker calls it, as it reads the importer's states and sends forkchoice updates.</para>
/// </remarks>
public sealed class BeaconBlockProducer(
    BeaconChainSpec spec,
    EngineDriver engine,
    PubkeyCache pubkeys,
    ProposerPreparations preparations,
    ProposerLookaheadHolder proposerLookaheads,
    BlockAttestationPool attestations,
    SyncCommitteePool syncCommittees,
    ILogManager logManager)
{
    private static readonly UInt256 WeiPerGwei = 1_000_000_000;

    private readonly ILogger _logger = logManager.GetClassLogger<BeaconBlockProducer>();
    private PreparedPayload? _prepared;

    /// <summary>Starts building the payload of <paramref name="slot"/> on the head when a prepared validator proposes it.</summary>
    /// <param name="headExecHash">The head of the forkchoice state last sent, which the execution layer answered VALID.</param>
    /// <remarks>A build that cannot start is left to <see cref="ProduceAsync"/>; this never throws for the execution layer.</remarks>
    public async Task PreparePayloadAsync(BlockImporter importer, Hash256 headRoot, Hash256 headExecHash, Hash256 safeExecHash, Hash256 finalizedExecHash, ulong slot)
    {
        _prepared = null;
        if (spec.IsGloasSlot(slot) || proposerLookaheads.Current?.TryGetProposer(slot, out ulong proposer) != true
            || preparations.GetFeeRecipient(proposer) is not { } feeRecipient
            || importer.AdvanceForProposal(headRoot, slot) is not ({ } state, _)
            || state.GetBeaconProposerIndex() != proposer || state.LatestExecutionPayloadHeader!.BlockHash != headExecHash)
            return;

        try
        {
            if (await engine.StartPayloadBuild(headExecHash, safeExecHash, finalizedExecHash, Attributes(state, feeRecipient)) is { } payloadId)
                _prepared = new PreparedPayload(headRoot, slot, feeRecipient, payloadId);
        }
        catch (EngineUnavailableException e)
        {
            if (_logger.IsWarn) _logger.Warn($"The payload of slot {slot} for proposer {proposer} did not start building early; it is built when the block is asked for: {e.Message}");
        }
    }

    /// <summary>Builds the unsigned block of <paramref name="slot"/> on <paramref name="headRoot"/>, with its blobs and their cell proofs.</summary>
    /// <param name="headExecHash">The head of the forkchoice state last sent, which the execution layer answered VALID.</param>
    /// <exception cref="BeaconNodeApiException">
    /// <see cref="BeaconNodeApiError.InvalidRequest"/> for a randao reveal that is not the proposer's or a proposer with no fee recipient prepared;
    /// <see cref="BeaconNodeApiError.NotReady"/> when the head state is not held, the execution layer builds no usable payload, or the block
    /// fails its own state transition.
    /// </exception>
    public async Task<ProducedBlock> ProduceAsync(BlockImporter importer, Hash256 headRoot, Hash256 headExecHash, Hash256 safeExecHash, Hash256 finalizedExecHash,
        ulong slot, BlsSignature randaoReveal, Hash256 graffiti)
    {
        if (importer.AdvanceForProposal(headRoot, slot) is not ({ } preState, { } cache))
            throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, $"The post-state of the head {headRoot} is not held.");

        int proposerIndex = (int)preState.GetBeaconProposerIndex();
        ulong epoch = preState.GetCurrentEpoch();
        if (!SignatureSets.VerifyRandaoReveal(preState, proposerIndex, epoch, randaoReveal, pubkeys))
            throw new BeaconNodeApiException(BeaconNodeApiError.InvalidRequest, $"The randao reveal is not the signature of the proposer {proposerIndex} of slot {slot} over epoch {epoch}.");
        Address feeRecipient = preparations.GetFeeRecipient((ulong)proposerIndex)
            ?? throw new BeaconNodeApiException(BeaconNodeApiError.InvalidRequest, $"No fee recipient is prepared for the proposer {proposerIndex} of slot {slot}; prepare_beacon_proposer names it.");
        if (preState.LatestExecutionPayloadHeader!.BlockHash != headExecHash)
            throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, $"The execution layer's head {headExecHash} is not the payload of the head {headRoot}.");

        // Taken only now, so a refused request leaves the early build to the next one.
        PreparedPayload? prepared = _prepared;
        _prepared = null;
        byte[] payloadId = prepared is not null && prepared.ParentRoot == headRoot && prepared.Slot == slot && prepared.FeeRecipient == feeRecipient
            ? prepared.PayloadId
            : await StartBuild(headExecHash, safeExecHash, finalizedExecHash, Attributes(preState, feeRecipient));
        (ExecutionPayload payload, ExecutionRequests requests, SszKzgCommitment[] commitments, BlobsBundleV2 bundle, UInt256 payloadValue) = await GetPayload(payloadId);

        (BeaconStateFulu working, Attestation[] packed, ulong attestationRewards) = BlockOperationPacker.PackAttestations(preState, cache, pubkeys, attestations.GetOnChainCandidates(slot), proposerIndex);
        SyncAggregate syncAggregate = syncCommittees.GetSyncAggregate(slot - 1, headRoot);
        ulong syncRewards = 0;
        try
        {
            syncRewards = BlockOperationPacker.ProcessSyncAggregate(working, syncAggregate, cache, pubkeys, proposerIndex);
        }
        catch (BeaconStateException e)
        {
            if (_logger.IsWarn) _logger.Warn($"The sync aggregate of slot {slot} is refused; the block carries an empty one: {e.Message}");
            syncAggregate = SyncCommitteePool.EmptySyncAggregate();
        }

        BeaconBlock block = new()
        {
            Slot = slot,
            ProposerIndex = (ulong)proposerIndex,
            ParentRoot = headRoot,
            StateRoot = Hash256.Zero,
            Body = new BeaconBlockBody
            {
                RandaoReveal = randaoReveal,
                // electra/validator.md get_eth1_vote: with every pre-request deposit processed the vote is the state's own eth1_data.
                Eth1Data = new Eth1Data { DepositRoot = preState.Eth1Data!.DepositRoot, DepositCount = preState.Eth1Data.DepositCount, BlockHash = preState.Eth1Data.BlockHash },
                Graffiti = graffiti,
                ProposerSlashings = [],
                AttesterSlashings = [],
                Attestations = packed,
                Deposits = [],
                VoluntaryExits = [],
                SyncAggregate = syncAggregate,
                ExecutionPayload = payload,
                BlsToExecutionChanges = [],
                BlobKzgCommitments = commitments,
                ExecutionRequests = requests,
            },
        };

        ulong consensusValue = attestationRewards + syncRewards;
        Hash256? stateRoot = ComputeStateRoot(preState, block, cache, out string? failure);
        if (stateRoot is null && (packed.Length > 0 || syncAggregate.SyncCommitteeBits!.HasAnySet()))
        {
            if (_logger.IsWarn) _logger.Warn($"The block of slot {slot} with {packed.Length} attestations fails its state transition; building it without attestations and sync aggregate: {failure}");
            block.Body.Attestations = [];
            block.Body.SyncAggregate = SyncCommitteePool.EmptySyncAggregate();
            consensusValue = 0;
            stateRoot = ComputeStateRoot(preState, block, cache, out failure);
        }

        block.StateRoot = stateRoot ?? throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, $"The block of slot {slot} fails its own state transition: {failure}");
        if (_logger.IsInfo) _logger.Info($"Produced block of slot {slot} for proposer {proposerIndex}: payload {payload.BlockNumber} ({payload.BlockHash}), {block.Body.Attestations.Length} attestations, {block.Body.BlobKzgCommitments!.Length} blobs");
        return new ProducedBlock(block, bundle.Blobs, bundle.Proofs, payloadValue, (UInt256)consensusValue * WeiPerGwei);
    }

    private async Task<byte[]> StartBuild(Hash256 headExecHash, Hash256 safeExecHash, Hash256 finalizedExecHash, PayloadAttributes attributes)
    {
        try
        {
            return await engine.StartPayloadBuild(headExecHash, safeExecHash, finalizedExecHash, attributes)
                ?? throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, "The execution layer did not start building a payload.");
        }
        catch (EngineUnavailableException e)
        {
            throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, e.Message);
        }
    }

    /// <summary>The built payload in its beacon form, with its execution requests, blob commitments, blobs bundle and value.</summary>
    private async Task<(ExecutionPayload Payload, ExecutionRequests Requests, SszKzgCommitment[] Commitments, BlobsBundleV2 Bundle, UInt256 Value)> GetPayload(byte[] payloadId)
    {
        try
        {
            GetPayloadV5Result built = await engine.GetPayload(payloadId);
            ExecutionPayloadV3 payload = built.ExecutionPayload;
            BlobsBundleV2 bundle = built.BlobsBundle;
            return (PayloadConverter.ToExecutionPayload(payload), PayloadConverter.ToExecutionRequests(built.ExecutionRequests ?? []), PayloadConverter.ToCommitments(bundle), bundle, built.BlockValue);
        }
        catch (Exception e) when (e is EngineUnavailableException or InvalidDataException)
        {
            throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, $"The execution layer built no usable payload: {e.Message}");
        }
    }

    /// <returns>The block's post-state root, or <c>null</c> with the reason when the block fails its state transition.</returns>
    private Hash256? ComputeStateRoot(BeaconStateFulu preState, BeaconBlock block, EpochCache cache, out string? failure)
    {
        BeaconStateFulu postState = preState.Clone();
        try
        {
            StateTransition.StateTransition.ApplyPrepared(postState, new SignedBeaconBlock { Message = block }, cache, pubkeys, BuiltPayload.Instance, spec, validateResult: false, verifySignatures: false);
            failure = null;
            return cache.Hasher.HashTreeRoot(postState);
        }
        catch (BeaconStateException e)
        {
            failure = e.Message;
            return null;
        }
    }

    /// <summary>bellatrix/validator.md <c>prepare_execution_payload</c>: the payload attributes of a block on <paramref name="state"/>, processed to the block's slot.</summary>
    private static PayloadAttributes Attributes(BeaconStateFulu state, Address feeRecipient)
    {
        using ArrayPoolList<SszWithdrawal> withdrawals = new(Presets.DefaultMaxWithdrawalsPerPayload);
        BlockProcessing.GetExpectedWithdrawals(state, withdrawals);
        return new PayloadAttributes
        {
            Timestamp = state.GenesisTime + state.Slot * Presets.SecondsPerSlot,
            PrevRandao = state.GetRandaoMix(state.GetCurrentEpoch()),
            SuggestedFeeRecipient = feeRecipient,
            Withdrawals = PayloadConverter.ToCoreWithdrawals(withdrawals.AsSpan()),
            ParentBeaconBlockRoot = SszRoots.HashTreeRoot(state.LatestBlockHeader!),
        };
    }

    private sealed record PreparedPayload(Hash256 ParentRoot, ulong Slot, Address FeeRecipient, byte[] PayloadId);

    /// <summary>The execution verdict on a payload the execution layer built itself: valid, without asking it again.</summary>
    private sealed class BuiltPayload : INewPayloadNotifier
    {
        public static readonly BuiltPayload Instance = new();

        public ExecutionStatus NotifyNewPayload(BeaconBlockBody body) => ExecutionStatus.Valid;
    }
}
