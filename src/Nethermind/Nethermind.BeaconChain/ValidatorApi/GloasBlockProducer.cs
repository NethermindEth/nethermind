// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.IO;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.SyncCommittee;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.Config;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;

namespace Nethermind.BeaconChain.ValidatorApi;

/// <summary>Builds the unsigned Gloas blocks <see cref="IGloasProposerApi.ProduceGloasBlock"/> serves, each with the envelope of its self-built payload (gloas/validator.md "Block proposal").</summary>
/// <remarks>
/// <para>
/// The Gloas sibling of <see cref="BeaconBlockProducer"/>, which describes when the payload build starts and how operations are packed. The
/// block carries a bid for the payload the local execution layer builds, under <c>BUILDER_INDEX_SELF_BUILD</c>; no bid of a builder is considered.
/// </para>
/// <para>
/// The payload builds on the head's own payload or, by <c>should_build_on_full</c>, on the one before it. The latter moves the execution
/// layer's head back to that payload when it had accepted the head's, so only <see cref="ProduceAsync"/> does it, never the early build.
/// </para>
/// <para>
/// The previous slot's payload timeliness votes on the parent are included, aggregated by what they say: with the block and slot fixed there
/// are four such votes at most, which is <c>MAX_PAYLOAD_ATTESTATIONS</c>.
/// </para>
/// <para>Thread safety: not thread-safe; only the import worker calls it, as it reads the importer's states and sends forkchoice updates.</para>
/// </remarks>
public sealed class GloasBlockProducer(
    BeaconChainSpec spec,
    EngineDriver engine,
    PubkeyCache pubkeys,
    ProposerPreparations preparations,
    ProposerLookaheadHolder proposerLookaheads,
    BlockAttestationPool attestations,
    PayloadAttestationPool payloadAttestations,
    SyncCommitteePool syncCommittees,
    BeaconChainStore store,
    IBlocksConfig blocksConfig,
    ILogManager logManager)
{
    private static readonly UInt256 WeiPerGwei = 1_000_000_000;

    private readonly ILogger _logger = logManager.GetClassLogger<GloasBlockProducer>();
    private PreparedPayload? _prepared;

    /// <summary>Starts building the payload of <paramref name="slot"/> on the head when a prepared validator proposes it.</summary>
    /// <param name="headExecHash">The head of the forkchoice state last sent, which the execution layer answered VALID.</param>
    /// <remarks>
    /// A build that cannot start is left to <see cref="ProduceAsync"/>; this never throws for the execution layer. An earlier build is kept until
    /// another starts, as the block may still be on its payload: <see cref="ProduceAsync"/> takes only one that fits the block.
    /// </remarks>
    public async Task PreparePayloadAsync(BlockImporter importer, HeadView head, Hash256 headExecHash, Hash256 safeExecHash, Hash256 finalizedExecHash, ulong slot)
    {
        if (proposerLookaheads.Current?.TryGetProposer(slot, out ulong proposer) != true || preparations.GetFeeRecipient(proposer) is not { } feeRecipient) return;

        try
        {
            BlockBase blockBase = CreateBase(importer, head, slot);
            if (blockBase.PreState.GetBeaconProposerIndex() != proposer || blockBase.ParentBlockHash != headExecHash) return;
            byte[] payloadId = await StartBuild(blockBase, head.HeadRoot, headExecHash, safeExecHash, finalizedExecHash, feeRecipient);
            _prepared = new PreparedPayload(head.HeadRoot, blockBase.ParentBlockHash, slot, feeRecipient, payloadId);
        }
        catch (BeaconNodeApiException e)
        {
            if (_logger.IsWarn) _logger.Warn($"The payload of slot {slot} for proposer {proposer} did not start building early; it is built when the block is asked for: {e.Message}");
        }
    }

    /// <summary>Builds the unsigned block of <paramref name="slot"/> on <paramref name="head"/>, with its envelope, its blobs and their cell proofs.</summary>
    /// <param name="headExecHash">The head of the forkchoice state last sent, which the execution layer answered VALID.</param>
    /// <exception cref="BeaconNodeApiException">
    /// <see cref="BeaconNodeApiError.InvalidRequest"/> for a randao reveal that is not the proposer's or a proposer with no fee recipient prepared;
    /// <see cref="BeaconNodeApiError.NotReady"/> when the head's state or payload is not held, the execution layer builds no usable payload, or
    /// the block fails its own state transition.
    /// </exception>
    public async Task<ProducedGloasBlock> ProduceAsync(BlockImporter importer, HeadView head, Hash256 headExecHash, Hash256 safeExecHash, Hash256 finalizedExecHash,
        ulong slot, BlsSignature randaoReveal, Hash256 graffiti)
    {
        BlockBase blockBase = CreateBase(importer, head, slot);
        BeaconStateGloas preState = blockBase.PreState;
        EpochCache cache = blockBase.Cache;
        ulong proposerIndex = preState.GetBeaconProposerIndex();
        Address feeRecipient = preparations.GetFeeRecipient(proposerIndex)
            ?? throw new BeaconNodeApiException(BeaconNodeApiError.InvalidRequest, $"No fee recipient is prepared for the proposer {proposerIndex} of slot {slot}; prepare_beacon_proposer names it.");
        BeaconBlockBodyGloas body = new()
        {
            RandaoReveal = randaoReveal,
            // electra/validator.md get_eth1_vote: with every pre-request deposit processed the vote is the state's own eth1_data.
            Eth1Data = new Eth1Data { DepositRoot = preState.Eth1Data!.DepositRoot, DepositCount = preState.Eth1Data.DepositCount, BlockHash = preState.Eth1Data.BlockHash },
            Graffiti = graffiti,
            ProposerSlashings = [],
            AttesterSlashings = [],
            Deposits = [],
            VoluntaryExits = [],
            BlsToExecutionChanges = [],
            ParentExecutionRequests = blockBase.ParentRequests,
        };
        try
        {
            GloasBlockProcessing.ProcessRandao(preState.Clone(), body, pubkeys, verifySignature: true);
        }
        catch (BeaconStateException e)
        {
            throw new BeaconNodeApiException(BeaconNodeApiError.InvalidRequest, $"The randao reveal is not the signature of the proposer {proposerIndex} of slot {slot} over its epoch: {e.Message}");
        }

        // Taken only now, so a refused request leaves the early build to the next one.
        PreparedPayload? prepared = _prepared;
        _prepared = null;
        byte[] payloadId = prepared is not null && prepared.ParentRoot == head.HeadRoot && prepared.ParentBlockHash == blockBase.ParentBlockHash && prepared.Slot == slot && prepared.FeeRecipient == feeRecipient
            ? prepared.PayloadId
            : await StartBuild(blockBase, head.HeadRoot, headExecHash, safeExecHash, finalizedExecHash, feeRecipient);
        (ExecutionPayloadGloas payload, ExecutionRequestsGloas requests, SszKzgCommitment[] commitments, BlobsBundleV2 bundle, UInt256 payloadValue) = await GetPayload(payloadId);

        body.SignedExecutionPayloadBid = new SignedExecutionPayloadBid
        {
            Message = new ExecutionPayloadBid
            {
                ParentBlockHash = blockBase.ParentBlockHash,
                ParentBlockRoot = head.HeadRoot,
                BlockHash = payload.BlockHash,
                PrevRandao = payload.PrevRandao,
                FeeRecipient = payload.FeeRecipient,
                GasLimit = payload.GasLimit,
                BuilderIndex = Presets.BuilderIndexSelfBuild,
                Slot = slot,
                Value = 0,
                ExecutionPayment = 0,
                BlobKzgCommitments = commitments,
                ExecutionRequestsRoot = SszRoots.HashTreeRoot(requests),
            },
            Signature = new BlsSignature(SignatureSets.G2PointAtInfinity),
        };
        body.PayloadAttestations = PackPayloadAttestations(preState, slot, head.HeadRoot);
        (BeaconStateGloas working, body.Attestations, ulong attestationRewards) =
            GloasBlockOperationPacker.PackAttestations(blockBase.Working, cache, pubkeys, attestations.GetOnChainCandidates(slot), (int)proposerIndex);
        body.SyncAggregate = syncCommittees.GetSyncAggregate(slot - 1, head.HeadRoot);
        ulong syncRewards = 0;
        try
        {
            syncRewards = GloasBlockOperationPacker.ProcessSyncAggregate(working, body.SyncAggregate, cache, pubkeys, (int)proposerIndex);
        }
        catch (BeaconStateException e)
        {
            if (_logger.IsWarn) _logger.Warn($"The sync aggregate of slot {slot} is refused; the block carries an empty one: {e.Message}");
            body.SyncAggregate = SyncCommitteePool.EmptySyncAggregate();
        }

        BeaconBlockGloas block = new() { Slot = slot, ProposerIndex = proposerIndex, ParentRoot = head.HeadRoot, StateRoot = Hash256.Zero, Body = body };
        ulong consensusValue = attestationRewards + syncRewards;
        Hash256? stateRoot = ComputeStateRoot(preState, block, payload, cache, out string? failure);
        if (stateRoot is null)
        {
            if (_logger.IsWarn) _logger.Warn($"The block of slot {slot} with {body.Attestations.Length} attestations and {body.PayloadAttestations.Length} payload attestations fails its state transition; building it without them and its sync aggregate: {failure}");
            body.Attestations = [];
            body.PayloadAttestations = [];
            body.SyncAggregate = SyncCommitteePool.EmptySyncAggregate();
            consensusValue = 0;
            stateRoot = ComputeStateRoot(preState, block, payload, cache, out failure);
        }

        block.StateRoot = stateRoot ?? throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, $"The block of slot {slot} fails its own state transition: {failure}");
        ExecutionPayloadEnvelope envelope = new()
        {
            Payload = payload,
            ExecutionRequests = requests,
            BuilderIndex = Presets.BuilderIndexSelfBuild,
            BeaconBlockRoot = SszRoots.HashTreeRoot(block),
            ParentBeaconBlockRoot = head.HeadRoot,
        };
        if (_logger.IsInfo) _logger.Info($"Produced block of slot {slot} for proposer {proposerIndex}: payload {payload.BlockNumber} ({payload.BlockHash}) on {payload.ParentHash}, {body.Attestations.Length} attestations, {body.PayloadAttestations.Length} payload attestations, {commitments.Length} blobs");
        return new ProducedGloasBlock(block, envelope, bundle.Blobs, bundle.Proofs, payloadValue, (UInt256)consensusValue * WeiPerGwei);
    }

    /// <summary>The state and payload the block of <paramref name="slot"/> builds on, by gloas/validator.md <c>prepare_execution_payload</c>.</summary>
    private BlockBase CreateBase(BlockImporter importer, HeadView head, ulong slot)
    {
        if (importer.AdvanceForGloasProposal(head.HeadRoot, slot) is not ({ } preState, { } cache))
            throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, $"The post-state of the head {head.HeadRoot} is not held.");

        Hash256 parentBlockHash = preState.LatestBlockHash!;
        ExecutionRequestsGloas parentRequests = new() { Deposits = [], Withdrawals = [], Consolidations = [], BuilderDeposits = [], BuilderExits = [] };
        if (importer.ShouldBuildOnFull(head, slot))
        {
            parentBlockHash = preState.LatestExecutionPayloadBid!.BlockHash!;
            // The requests of a pre-Gloas parent were processed in its own block.
            if (spec.IsGloasSlot(head.HeadSlot)) parentRequests = ReadExecutionRequests(head.HeadRoot);
        }

        BeaconBlockGloas parentPayloadOnly = new()
        {
            Body = new BeaconBlockBodyGloas
            {
                SignedExecutionPayloadBid = new SignedExecutionPayloadBid { Message = new ExecutionPayloadBid { ParentBlockHash = parentBlockHash } },
                ParentExecutionRequests = parentRequests,
            },
        };
        BeaconStateGloas working = preState.Clone();
        GloasBlockProcessing.ProcessParentExecutionPayload(working, parentPayloadOnly, cache);
        GloasBlockProcessing.ProcessWithdrawals(working);
        return new BlockBase(preState, working, cache, parentBlockHash, parentRequests);
    }

    private ExecutionRequestsGloas ReadExecutionRequests(Hash256 blockRoot)
    {
        try
        {
            if (store.TryGetExecutionPayloadEnvelope(blockRoot, out SignedExecutionPayloadEnvelope? envelope)) return envelope.Message!.ExecutionRequests!;
        }
        catch (InvalidDataException e)
        {
            throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, $"The execution payload envelope of the head {blockRoot} is unreadable: {e.Message}");
        }

        throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, $"The execution payload envelope of the head {blockRoot} is not held.");
    }

    private async Task<byte[]> StartBuild(BlockBase blockBase, Hash256 headRoot, Hash256 headExecHash, Hash256 safeExecHash, Hash256 finalizedExecHash, Address feeRecipient)
    {
        // The safe payload must be the new head or one of its ancestors.
        if (safeExecHash == headExecHash) safeExecHash = blockBase.ParentBlockHash;
        ulong targetGasLimit = blockBase.PreState.LatestExecutionPayloadBid!.GasLimit;
        if (blocksConfig.TargetBlockGasLimit is { } configuredGasLimit) targetGasLimit = configuredGasLimit;
        PayloadAttributes attributes = new()
        {
            Timestamp = blockBase.PreState.ComputeTimeAtSlot(blockBase.PreState.Slot),
            PrevRandao = blockBase.PreState.GetRandaoMix(blockBase.PreState.GetCurrentEpoch()),
            SuggestedFeeRecipient = feeRecipient,
            Withdrawals = PayloadConverter.ToCoreWithdrawals(blockBase.Working.PayloadExpectedWithdrawals),
            ParentBeaconBlockRoot = headRoot,
            SlotNumber = blockBase.PreState.Slot,
            TargetGasLimit = targetGasLimit,
        };
        try
        {
            return await engine.StartGloasPayloadBuild(blockBase.ParentBlockHash, safeExecHash, finalizedExecHash, attributes)
                ?? throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, "The execution layer did not start building a payload.");
        }
        catch (EngineUnavailableException e)
        {
            throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, e.Message);
        }
    }

    /// <summary>The built payload in its beacon form, with its execution requests, blob commitments, blobs bundle and value.</summary>
    private async Task<(ExecutionPayloadGloas Payload, ExecutionRequestsGloas Requests, SszKzgCommitment[] Commitments, BlobsBundleV2 Bundle, UInt256 Value)> GetPayload(byte[] payloadId)
    {
        try
        {
            GetPayloadV6Result built = await engine.GetGloasPayload(payloadId);
            return (PayloadConverter.ToExecutionPayloadGloas(built.ExecutionPayload), PayloadConverter.ToExecutionRequestsGloas(built.ExecutionRequests ?? []),
                PayloadConverter.ToCommitments(built.BlobsBundle), built.BlobsBundle, built.BlockValue);
        }
        catch (Exception e) when (e is EngineUnavailableException or InvalidDataException)
        {
            throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, $"The execution layer built no usable payload: {e.Message}");
        }
    }

    /// <summary>The held votes of the slot before <paramref name="slot"/> on the parent block, aggregated by their data.</summary>
    private PayloadAttestation[] PackPayloadAttestations(BeaconStateGloas state, ulong slot, Hash256 parentRoot)
    {
        List<PayloadAttestationMessage> votes = payloadAttestations.GetVotes(slot - 1, parentRoot);
        if (votes.Count == 0) return [];

        ulong[] committee = state.GetPtc(slot - 1, spec).Indices!;
        Dictionary<(bool PayloadPresent, bool BlobDataAvailable), (PayloadAttestation Attestation, List<BlsSignature> Signatures)> aggregates = [];
        foreach (PayloadAttestationMessage vote in votes)
        {
            (bool, bool) key = (vote.Data!.PayloadPresent, vote.Data.BlobDataAvailable);
            if (!aggregates.TryGetValue(key, out (PayloadAttestation Attestation, List<BlsSignature> Signatures) aggregate))
                aggregates[key] = aggregate = (new PayloadAttestation { AggregationBits = new BitArray(committee.Length), Data = vote.Data }, []);
            for (int seat = 0; seat < committee.Length; seat++)
            {
                if (committee[seat] != vote.ValidatorIndex) continue;
                aggregate.Attestation.AggregationBits![seat] = true;
                // The indexed form repeats a validator for each of its seats, so its signature counts once for each.
                aggregate.Signatures.Add(vote.Signature);
            }
        }

        List<PayloadAttestation> packed = [];
        foreach ((PayloadAttestation attestation, List<BlsSignature> signatures) in aggregates.Values)
        {
            if (signatures.Count == 0) continue;
            attestation.Signature = BlsSignature.Aggregate([.. signatures]);
            packed.Add(attestation);
        }

        return [.. packed];
    }

    /// <returns>The block's post-state root, or <c>null</c> with the reason when the block fails its state transition or its payload does not fit the state after it.</returns>
    private Hash256? ComputeStateRoot(BeaconStateGloas preState, BeaconBlockGloas block, ExecutionPayloadGloas payload, EpochCache cache, out string? failure)
    {
        BeaconStateGloas postState = preState.Clone();
        try
        {
            GloasBlockProcessing.ProcessBlock(postState, block, cache, pubkeys, engine, spec, verifySignatures: false);
            failure = GloasBlockProcessing.PayloadMismatchWithState(postState, payload);
        }
        catch (BeaconStateException e)
        {
            failure = e.Message;
        }

        return failure is null ? cache.Hasher.HashTreeRoot(postState) : null;
    }

    /// <param name="PreState">The head's state processed to the block's slot.</param>
    /// <param name="Working">A copy of <paramref name="PreState"/> with the parent's payload and the withdrawals of the block applied.</param>
    /// <param name="ParentBlockHash">The payload the block's own payload builds on.</param>
    /// <param name="ParentRequests">The execution requests of the head's payload when the block builds on it, otherwise none.</param>
    private sealed record BlockBase(BeaconStateGloas PreState, BeaconStateGloas Working, EpochCache Cache, Hash256 ParentBlockHash, ExecutionRequestsGloas ParentRequests);

    private sealed record PreparedPayload(Hash256 ParentRoot, Hash256 ParentBlockHash, ulong Slot, Address FeeRecipient, byte[] PayloadId);
}
