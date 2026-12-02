// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.Api.Endpoints;

/// <summary>
/// The validator-duty routes, each a thin handler over <see cref="IBeaconNodeValidatorApi"/>: it decodes the request, makes one call
/// and encodes the result. <see cref="BeaconApiEndpoints"/> turns a <see cref="BeaconNodeApiException"/> into its status, and every
/// other <c>/eth/v1/validator/*</c> route answers through it as not supported.
/// </summary>
internal sealed class ValidatorEndpoints(IBeaconNodeValidatorApi validatorApi, BeaconChainSpec spec)
{
    [HttpPost("/eth/v1/validator/duties/attester/{epoch}"), Negotiated]
    public async Task<IResult> AttesterDuties(string epoch, [FromBody] ulong[] indices, CancellationToken cancellationToken)
    {
        if (!TryParseUInt(epoch, out ulong parsedEpoch)) return Invalid($"Invalid epoch '{epoch}'.");
        if (indices.Length == 0) return Invalid("At least one validator index is required.");
        DutiesResult<AttesterDuty> duties = await validatorApi.GetAttesterDuties(parsedEpoch, indices, cancellationToken);
        return ApiResults.Json(ToDto(duties, static duty => new AttesterDutyDto(duty.PublicKey.ToString(), duty.ValidatorIndex.ToString(), duty.CommitteeIndex.ToString(),
            duty.CommitteeLength.ToString(), duty.CommitteesAtSlot.ToString(), duty.ValidatorCommitteeIndex.ToString(), duty.Slot.ToString())));
    }

    [HttpGet("/eth/v2/validator/duties/proposer/{epoch}"), Negotiated]
    public async Task<IResult> ProposerDuties(string epoch, CancellationToken cancellationToken)
    {
        if (!TryParseUInt(epoch, out ulong parsedEpoch)) return Invalid($"Invalid epoch '{epoch}'.");
        DutiesResult<ProposerDuty> duties = await validatorApi.GetProposerDuties(parsedEpoch, cancellationToken);
        return ApiResults.Json(ToDto(duties, static duty => new ProposerDutyDto(duty.PublicKey.ToString(), duty.ValidatorIndex.ToString(), duty.Slot.ToString())));
    }

    [HttpPost("/eth/v1/validator/duties/sync/{epoch}"), Negotiated]
    public async Task<IResult> SyncDuties(string epoch, [FromBody] ulong[] indices, CancellationToken cancellationToken)
    {
        if (!TryParseUInt(epoch, out ulong parsedEpoch)) return Invalid($"Invalid epoch '{epoch}'.");
        if (indices.Length == 0) return Invalid("At least one validator index is required.");
        DutiesResult<SyncDuty> duties = await validatorApi.GetSyncDuties(parsedEpoch, indices, cancellationToken);
        return ApiResults.Json(ToDto(duties, static duty => new SyncDutyDto(duty.PublicKey.ToString(), duty.ValidatorIndex.ToString(), ToStrings(duty.ValidatorSyncCommitteeIndices))));
    }

    [HttpGet("/eth/v1/validator/attestation_data"), Negotiated(Ssz = true)]
    public async Task<IResult> AttestationData([FromQuery(Name = "slot")] string? slot, [FromQuery(Name = "committee_index")] string? committeeIndex, CancellationToken cancellationToken)
    {
        ulong parsedCommitteeIndex = 0;
        if (!TryParseUInt(slot, out ulong parsedSlot) || (committeeIndex is not null && !TryParseUInt(committeeIndex, out parsedCommitteeIndex)))
        {
            return Invalid($"Invalid slot '{slot}' or committee index '{committeeIndex}'.");
        }

        AttestationData data = await validatorApi.ProduceAttestationData(parsedSlot, parsedCommitteeIndex, cancellationToken);
        return ApiResults.SszOrJson(
            ssz: () => ApiResults.Ssz(Types.AttestationData.Encode(data)),
            json: () => ApiResults.Data(ToDto(data)));
    }

    /// <summary>beacon-APIs <c>submitPoolAttestationsV2</c>: from Electra the body is a list of <c>SingleAttestation</c>.</summary>
    [HttpPost("/eth/v2/beacon/pool/attestations"), Negotiated]
    public async Task<IResult> SubmitAttestations([FromHeader(Name = ResponseEnvelope.ConsensusVersionHeader)] string? consensusVersion,
        [FromBody] SingleAttestationDto[] items, CancellationToken cancellationToken)
    {
        if (RequireElectraBody(consensusVersion) is { } wrongFork) return wrongFork;
        if (items.Length > BeaconNodeValidatorApi.MaxAttestationsPerRequest)
            return Invalid($"At most {BeaconNodeValidatorApi.MaxAttestationsPerRequest} attestations may be submitted per request.");
        return await SubmitWellFormed(items, "Attestation", FromDto, validatorApi.SubmitAttestations, "Some attestations were not published.", cancellationToken);
    }

    [HttpPost("/eth/v1/validator/beacon_committee_subscriptions"), Negotiated]
    public async Task<IResult> SubscribeToBeaconCommittees([FromBody] BeaconCommitteeSubscriptionDto[] items, CancellationToken cancellationToken)
    {
        if (ConvertItems<BeaconCommitteeSubscriptionDto, BeaconCommitteeSubscription>(items, "Subscription", FromDto, out BeaconCommitteeSubscription[] subscriptions) is { } malformed) return malformed;
        await validatorApi.SubscribeToBeaconCommittees(subscriptions, cancellationToken);
        return Results.Ok();
    }

    /// <summary>beacon-APIs <c>getAggregatedAttestationV2</c>: the Electra <c>Attestation</c>, versioned by its slot's fork.</summary>
    [HttpGet("/eth/v2/validator/aggregate_attestation"), Negotiated]
    public async Task<IResult> AggregateAttestation([FromQuery(Name = "attestation_data_root")] string? root, [FromQuery(Name = "slot")] string? slot,
        [FromQuery(Name = "committee_index")] string? committeeIndex, CancellationToken cancellationToken)
    {
        if (root is null || !HexConvert.TryParseHash(root, out Hash256? parsedRoot) || !TryParseUInt(slot, out ulong parsedSlot) || !TryParseUInt(committeeIndex, out ulong parsedCommitteeIndex))
        {
            return Invalid($"Invalid attestation data root '{root}', slot '{slot}' or committee index '{committeeIndex}'.");
        }

        Attestation aggregate = await validatorApi.GetAggregateAttestation(parsedSlot, parsedRoot!, parsedCommitteeIndex, cancellationToken);
        BeaconFork fork = spec.ForkAtEpoch(spec.GetEpoch(parsedSlot));
        return ApiResults.Json(new VersionedDto<AttestationDto>(ResponseEnvelope.ForkName(fork), ToDto(aggregate))).WithConsensusVersion(fork);
    }

    /// <summary>beacon-APIs <c>publishAggregateAndProofsV2</c>: from Electra the body is a list of Electra <c>SignedAggregateAndProof</c>.</summary>
    [HttpPost("/eth/v2/validator/aggregate_and_proofs"), Negotiated]
    public async Task<IResult> SubmitAggregateAndProofs([FromHeader(Name = ResponseEnvelope.ConsensusVersionHeader)] string? consensusVersion,
        [FromBody] SignedAggregateAndProofDto[] items, CancellationToken cancellationToken)
    {
        if (RequireElectraBody(consensusVersion) is { } wrongFork) return wrongFork;
        return await SubmitWellFormed(items, "Aggregate", FromDto, validatorApi.SubmitAggregateAndProofs, "Some aggregates were not published.", cancellationToken);
    }

    [HttpPost("/eth/v1/validator/sync_committee_subscriptions"), Negotiated]
    public async Task<IResult> SubscribeToSyncCommittees([FromBody] SyncCommitteeSubscriptionDto[] items, CancellationToken cancellationToken)
    {
        if (ConvertItems<SyncCommitteeSubscriptionDto, SyncCommitteeSubscription>(items, "Subscription", FromDto, out SyncCommitteeSubscription[] subscriptions) is { } malformed) return malformed;
        await validatorApi.SubscribeToSyncCommittees(subscriptions, cancellationToken);
        return Results.Ok();
    }

    [HttpPost("/eth/v1/beacon/pool/sync_committees"), Negotiated]
    public Task<IResult> SubmitSyncCommitteeMessages([FromBody] SyncCommitteeMessageDto[] items, CancellationToken cancellationToken) =>
        SubmitWellFormed(items, "Sync committee message", FromDto, validatorApi.SubmitSyncCommitteeMessages, "Some sync committee messages were not published.", cancellationToken);

    [HttpGet("/eth/v1/validator/sync_committee_contribution"), Negotiated]
    public async Task<IResult> ProduceContribution([FromQuery(Name = "slot")] string? slot, [FromQuery(Name = "subcommittee_index")] string? subcommitteeIndex,
        [FromQuery(Name = "beacon_block_root")] string? root, CancellationToken cancellationToken)
    {
        if (!TryParseUInt(slot, out ulong parsedSlot) || !TryParseUInt(subcommitteeIndex, out ulong parsedSubcommitteeIndex) || root is null || !HexConvert.TryParseHash(root, out Hash256? parsedRoot))
        {
            return Invalid($"Invalid slot '{slot}', subcommittee index '{subcommitteeIndex}' or beacon block root '{root}'.");
        }

        SyncCommitteeContribution contribution = await validatorApi.ProduceSyncCommitteeContribution(parsedSlot, parsedSubcommitteeIndex, parsedRoot!, cancellationToken);
        return ApiResults.Data(ToDto(contribution));
    }

    [HttpPost("/eth/v1/validator/contribution_and_proofs"), Negotiated]
    public Task<IResult> SubmitContributionAndProofs([FromBody] SignedContributionAndProofDto[] items, CancellationToken cancellationToken) =>
        SubmitWellFormed(items, "Contribution", FromDto, validatorApi.SubmitContributionAndProofs, "Some contributions were not published.", cancellationToken);

    [HttpPost("/eth/v1/validator/prepare_beacon_proposer"), Negotiated]
    public async Task<IResult> PrepareBeaconProposers([FromBody] ProposerPreparationDto[] items, CancellationToken cancellationToken)
    {
        if (ConvertItems<ProposerPreparationDto, ProposerPreparation>(items, "Preparation", FromDto, out ProposerPreparation[] preparations) is { } malformed) return malformed;
        await validatorApi.PrepareBeaconProposers(preparations, cancellationToken);
        return Results.Ok();
    }

    /// <summary>beacon-APIs <c>produceBlockV3</c>: always a full block with the local execution layer's payload, in JSON or SSZ.</summary>
    /// <remarks>
    /// <c>builder_boost_factor</c> is checked and ignored, as the node has no builder. <c>skip_randao_verification</c> is not honoured, so the
    /// reveal is always checked.
    /// </remarks>
    [HttpGet("/eth/v3/validator/blocks/{slot}"), Negotiated(Ssz = true)]
    public async Task<IResult> ProduceBlock(string slot, [FromQuery(Name = "randao_reveal")] string? randaoReveal, [FromQuery(Name = "graffiti")] string? graffiti,
        [FromQuery(Name = "builder_boost_factor")] string? builderBoostFactor, CancellationToken cancellationToken)
    {
        Hash256? parsedGraffiti = Hash256.Zero;
        if (!TryParseUInt(slot, out ulong parsedSlot) || randaoReveal is null || !HexConvert.TryParseSignature(randaoReveal, out BlsSignature parsedReveal)
            || (graffiti is not null && !HexConvert.TryParseHash(graffiti, out parsedGraffiti)) || (builderBoostFactor is not null && !TryParseUInt(builderBoostFactor, out _)))
        {
            return Invalid($"Invalid slot '{slot}', randao reveal '{randaoReveal}', graffiti '{graffiti}' or builder boost factor '{builderBoostFactor}'.");
        }

        ProducedBlock produced = await validatorApi.ProduceBlock(parsedSlot, parsedReveal, parsedGraffiti!, cancellationToken);
        BeaconFork fork = spec.ForkAtEpoch(spec.GetEpoch(parsedSlot));
        return WithBlockValues(ApiResults.SszOrJson(
            ssz: () => ApiResults.Ssz(EncodeBlockContents(produced)),
            json: () => ApiResults.Write(c => WriteProducedBlock(c, ResponseEnvelope.ForkName(fork), produced))), produced).WithConsensusVersion(fork);
    }

    /// <summary>beacon-APIs <c>publishBlockV2</c> of a Fulu <c>SignedBlockContents</c>, in JSON or SSZ, with <c>broadcast_validation</c> <c>gossip</c>, its default, only.</summary>
    /// <remarks>The body is read here rather than bound, because the JSON body binding refuses the SSZ form.</remarks>
    [HttpPost("/eth/v2/beacon/blocks")]
    public async Task<IResult> PublishBlock(HttpContext c, [FromHeader(Name = ResponseEnvelope.ConsensusVersionHeader)] string? consensusVersion,
        [FromQuery(Name = "broadcast_validation")] string? broadcastValidation)
    {
        if (consensusVersion == "gloas") throw new BeaconNodeApiException(BeaconNodeApiError.NotSupported, "Gloas blocks are not served by this node yet.");
        if (consensusVersion != "fulu") return Invalid($"The {ResponseEnvelope.ConsensusVersionHeader} header must name fulu.");
        if (broadcastValidation is not null && broadcastValidation != "gossip") return Invalid($"Broadcast validation '{broadcastValidation}' is not served; only gossip is.");
        (SignedBlockContents? contents, IResult? unreadable) = await ReadSignedBlockContents(c);
        if (unreadable is not null) return unreadable;
        await validatorApi.PublishBlock(contents!, c.RequestAborted);
        return Results.Ok();
    }

    [HttpGet("/eth/v1/validator/{**path}")]
    [HttpPost("/eth/v1/validator/{**path}")]
    public static Task NotServed(HttpContext c) => Task.FromException(
        new BeaconNodeApiException(BeaconNodeApiError.NotSupported, $"{c.Request.Method} {c.Request.Path} is not served by this node yet."));

    /// <summary>Whether the <c>Eth-Consensus-Version</c> header names a fork whose bodies use the Electra containers.</summary>
    /// <returns>The error response when it does not.</returns>
    private static IResult? RequireElectraBody(string? consensusVersion) => consensusVersion is "electra" or "fulu" or "gloas"
        ? null
        : Invalid($"The {ResponseEnvelope.ConsensusVersionHeader} header must name electra or a later fork.");

    /// <summary>Converts each item of a JSON array.</summary>
    /// <returns>The error response naming the first item <paramref name="fromDto"/> refuses.</returns>
    private static IResult? ConvertItems<TDto, TItem>(TDto[] dtos, string itemName, Func<TDto?, TItem?> fromDto, out TItem[] items) where TItem : class
    {
        items = new TItem[dtos.Length];
        for (int i = 0; i < items.Length; i++)
        {
            if (fromDto(dtos[i]) is not { } item) return Invalid($"{itemName} {i} is malformed.");
            items[i] = item;
        }

        return null;
    }

    /// <summary>Submits the items of a JSON array that convert, so one malformed item does not hold back the others.</summary>
    /// <returns>An empty 200 when nothing was malformed or refused, or a 400 naming each such item by its index in <paramref name="dtos"/>.</returns>
    private static async Task<IResult> SubmitWellFormed<TDto, TItem>(TDto[] dtos, string itemName, Func<TDto?, TItem?> fromDto,
        Func<IReadOnlyList<TItem>, CancellationToken, ValueTask<IReadOnlyList<SubmissionFailure>>> submit, string message, CancellationToken cancellationToken) where TItem : class
    {
        List<TItem> items = [with(dtos.Length)];
        List<int> originalIndices = [with(dtos.Length)];
        List<FailureDto> failures = [];
        for (int i = 0; i < dtos.Length; i++)
        {
            if (fromDto(dtos[i]) is { } item)
            {
                items.Add(item);
                originalIndices.Add(i);
            }
            else
            {
                failures.Add(new FailureDto(i, $"{itemName} {i} is malformed."));
            }
        }

        if (items.Count > 0)
        {
            foreach (SubmissionFailure failure in await submit(items, cancellationToken))
                failures.Add(new FailureDto(originalIndices[failure.Index], failure.Message));
        }

        if (failures.Count == 0) return Results.Ok();
        failures.Sort(static (left, right) => left.Index.CompareTo(right.Index));
        IResult body = ApiResults.Json(new IndexedErrorDto(StatusCodes.Status400BadRequest, message, [.. failures]));
        return ApiResults.Write(c =>
        {
            c.Response.StatusCode = StatusCodes.Status400BadRequest;
            return body.ExecuteAsync(c);
        });
    }

    /// <summary>Reads a Fulu <c>SignedBlockContents</c> from a JSON or SSZ body.</summary>
    /// <returns>The contents, or the error response when they cannot be read.</returns>
    private static async Task<(SignedBlockContents? Contents, IResult? Error)> ReadSignedBlockContents(HttpContext c)
    {
        bool ssz = ContentNegotiation.IsContentType(c, ContentNegotiation.OctetStream);
        if (!ssz && !ContentNegotiation.IsJsonContentType(c))
        {
            return (null, ApiResults.Error(StatusCodes.Status415UnsupportedMediaType, $"Request Content-Type must be '{ContentNegotiation.Json}' or '{ContentNegotiation.OctetStream}'"));
        }

        try
        {
            if (ssz)
            {
                using MemoryStream body = new();
                await c.Request.Body.CopyToAsync(body, c.RequestAborted);
                SignedBlockContentsWire.Decode(body.ToArray(), out SignedBlockContentsWire wire);
                byte[][] blobBytes = new byte[wire.Blobs!.Length][];
                for (int i = 0; i < blobBytes.Length; i++) blobBytes[i] = wire.Blobs[i].Bytes!;
                byte[][] proofBytes = new byte[wire.KzgProofs!.Length][];
                for (int i = 0; i < proofBytes.Length; i++) proofBytes[i] = wire.KzgProofs[i].AsSpan().ToArray();
                return (new SignedBlockContents(wire.SignedBlock!, blobBytes, proofBytes), null);
            }

            using JsonDocument document = await JsonDocument.ParseAsync(c.Request.Body, cancellationToken: c.RequestAborted);
            (SignedBeaconBlock block, byte[][] kzgProofs, byte[][] blobs) = BeaconJsonReader.ReadSignedBlockContents(document.RootElement);
            // The SSZ codec checks the list limits the JSON form leaves open.
            SignedBeaconBlock.Decode(SignedBeaconBlock.Encode(block), out SignedBeaconBlock checkedBlock);
            return (new SignedBlockContents(checkedBlock, blobs, kzgProofs), null);
        }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or InvalidDataException or ArgumentException)
        {
            return (null, Invalid($"Malformed block contents: {e.Message}"));
        }
        catch (BadHttpRequestException e)
        {
            return (null, ApiResults.Error(e.StatusCode, e.Message));
        }
    }

    private static byte[] EncodeBlockContents(ProducedBlock produced)
    {
        BlockContentsWire contents = new() { Block = produced.Block, KzgProofs = new SszKzgCommitment[produced.KzgProofs.Count], Blobs = new SszBlob[produced.Blobs.Count] };
        for (int i = 0; i < contents.KzgProofs.Length; i++) contents.KzgProofs[i] = SszKzgCommitment.FromSpan(produced.KzgProofs[i]);
        for (int i = 0; i < contents.Blobs.Length; i++) contents.Blobs[i] = new SszBlob { Bytes = produced.Blobs[i] };
        return BlockContentsWire.Encode(contents);
    }

    private static async Task WriteProducedBlock(HttpContext c, string version, ProducedBlock produced)
    {
        c.Response.ContentType = ContentNegotiation.Json;
        await using BeaconJsonStream stream = new(c.Response.BodyWriter, c.RequestAborted);
        Utf8JsonWriter w = stream.Writer;
        w.WriteStartObject();
        w.WriteString("version", version);
        w.WriteBoolean("execution_payload_blinded", false);
        w.WriteString("execution_payload_value", produced.ExecutionPayloadValue.ToString());
        w.WriteString("consensus_block_value", produced.ConsensusBlockValue.ToString());
        w.WritePropertyName("data");
        w.WriteStartObject();
        w.WritePropertyName("block");
        BeaconJsonWriter.WriteBeaconBlock(w, produced.Block);
        await WriteHexArray(stream, "kzg_proofs", produced.KzgProofs);
        await WriteHexArray(stream, "blobs", produced.Blobs);
        w.WriteEndObject();
        w.WriteEndObject();
        await stream.FlushAsync();
    }

    /// <summary>Adds the <c>produceBlockV3</c> headers that describe <paramref name="produced"/> to <paramref name="result"/>.</summary>
    private static IResult WithBlockValues(IResult result, ProducedBlock produced) => ApiResults.Write(c =>
    {
        c.Response.Headers[ExecutionPayloadBlindedHeader] = "false";
        c.Response.Headers[ExecutionPayloadValueHeader] = produced.ExecutionPayloadValue.ToString();
        c.Response.Headers[ConsensusBlockValueHeader] = produced.ConsensusBlockValue.ToString();
        return result.ExecuteAsync(c);
    });

    private static async Task WriteHexArray(BeaconJsonStream stream, string name, IReadOnlyList<byte[]> items)
    {
        stream.Writer.WriteStartArray(name);
        foreach (byte[] item in items)
        {
            BeaconJsonWriter.WriteHexValue(stream.Writer, item);
            await stream.CheckpointAsync();
        }

        stream.Writer.WriteEndArray();
    }

    private static DutiesDto<TDto> ToDto<TDuty, TDto>(DutiesResult<TDuty> duties, Func<TDuty, TDto> toDto)
    {
        TDto[] data = new TDto[duties.Duties.Count];
        for (int i = 0; i < data.Length; i++) data[i] = toDto(duties.Duties[i]);
        return new DutiesDto<TDto>(duties.DependentRoot?.ToString(), duties.ExecutionOptimistic, data);
    }

    private static string[] ToStrings(IReadOnlyList<ulong> values)
    {
        string[] strings = new string[values.Count];
        for (int i = 0; i < strings.Length; i++) strings[i] = values[i].ToString();
        return strings;
    }

    private static IResult Invalid(string message) => ApiResults.Error(StatusCodes.Status400BadRequest, message);

    private static bool TryParseUInt(string? value, out ulong result) => ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result);

    private static AttestationDataDto ToDto(AttestationData data) =>
        new(data.Slot.ToString(), data.Index.ToString(), data.BeaconBlockRoot!.ToString(), ToDto(data.Source!), ToDto(data.Target!));

    private static CheckpointDto ToDto(Checkpoint checkpoint) => new(checkpoint.Epoch.ToString(), checkpoint.Root!.ToString());

    private static SingleAttestation? FromDto(SingleAttestationDto? dto) =>
        dto is not null && TryParseUInt(dto.CommitteeIndex, out ulong committeeIndex) && TryParseUInt(dto.AttesterIndex, out ulong attesterIndex)
            && FromDto(dto.Data) is { } data && HexConvert.TryParseSignature(dto.Signature, out BlsSignature signature)
            ? new SingleAttestation { CommitteeIndex = committeeIndex, AttesterIndex = attesterIndex, Data = data, Signature = signature }
            : null;

    private static AttestationData? FromDto(AttestationDataDto? dto) =>
        dto is not null && TryParseUInt(dto.Slot, out ulong slot) && TryParseUInt(dto.Index, out ulong index) && HexConvert.TryParseHash(dto.BeaconBlockRoot, out Hash256? root)
            && FromDto(dto.Source) is { } source && FromDto(dto.Target) is { } target
            ? new AttestationData { Slot = slot, Index = index, BeaconBlockRoot = root, Source = source, Target = target }
            : null;

    private static Checkpoint? FromDto(CheckpointDto? dto) =>
        dto is not null && TryParseUInt(dto.Epoch, out ulong epoch) && HexConvert.TryParseHash(dto.Root, out Hash256? root)
            ? new Checkpoint { Epoch = epoch, Root = root }
            : null;

    private static BeaconCommitteeSubscription? FromDto(BeaconCommitteeSubscriptionDto? dto) =>
        dto is not null && TryParseUInt(dto.ValidatorIndex, out ulong validatorIndex) && TryParseUInt(dto.CommitteeIndex, out ulong committeeIndex)
            && TryParseUInt(dto.CommitteesAtSlot, out ulong committeesAtSlot) && TryParseUInt(dto.Slot, out ulong slot)
            ? new BeaconCommitteeSubscription(validatorIndex, committeeIndex, committeesAtSlot, slot, dto.IsAggregator)
            : null;

    private static SignedAggregateAndProof? FromDto(SignedAggregateAndProofDto? dto) =>
        dto?.Message is { } message && TryParseUInt(message.AggregatorIndex, out ulong aggregatorIndex) && FromDto(message.Aggregate) is { } aggregate
            && HexConvert.TryParseSignature(message.SelectionProof, out BlsSignature selectionProof) && HexConvert.TryParseSignature(dto.Signature, out BlsSignature signature)
            ? new SignedAggregateAndProof
            {
                Message = new AggregateAndProof { AggregatorIndex = aggregatorIndex, Aggregate = aggregate, SelectionProof = selectionProof },
                Signature = signature,
            }
            : null;

    private static Attestation? FromDto(AttestationDto? dto) =>
        dto is not null && HexConvert.TryParseBitList(dto.AggregationBits, (int)Presets.MaxValidatorsPerSlot, out BitArray? aggregationBits) && FromDto(dto.Data) is { } data
            && HexConvert.TryParseSignature(dto.Signature, out BlsSignature signature) && HexConvert.TryParseBitVector(dto.CommitteeBits, Presets.MaxCommitteesPerSlot, out BitArray? committeeBits)
            ? new Attestation { AggregationBits = aggregationBits, Data = data, Signature = signature, CommitteeBits = committeeBits }
            : null;

    private static AttestationDto ToDto(Attestation attestation) =>
        new(HexConvert.BitListToHex(attestation.AggregationBits!), ToDto(attestation.Data!), attestation.Signature.ToString(), HexConvert.BitVectorToHex(attestation.CommitteeBits!));

    private static SyncCommitteeSubscription? FromDto(SyncCommitteeSubscriptionDto? dto)
    {
        if (dto?.SyncCommitteeIndices is null || !TryParseUInt(dto.ValidatorIndex, out ulong validatorIndex) || !TryParseUInt(dto.UntilEpoch, out ulong untilEpoch)) return null;
        ulong[] positions = new ulong[dto.SyncCommitteeIndices.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            if (!TryParseUInt(dto.SyncCommitteeIndices[i], out positions[i])) return null;
        }

        return new SyncCommitteeSubscription(validatorIndex, positions, untilEpoch);
    }

    private static SyncCommitteeMessage? FromDto(SyncCommitteeMessageDto? dto) =>
        dto is not null && TryParseUInt(dto.Slot, out ulong slot) && HexConvert.TryParseHash(dto.BeaconBlockRoot, out Hash256? root)
            && TryParseUInt(dto.ValidatorIndex, out ulong validatorIndex) && HexConvert.TryParseSignature(dto.Signature, out BlsSignature signature)
            ? new SyncCommitteeMessage { Slot = slot, BeaconBlockRoot = root, ValidatorIndex = validatorIndex, Signature = signature }
            : null;

    private static SignedContributionAndProof? FromDto(SignedContributionAndProofDto? dto) =>
        dto?.Message is { } message && TryParseUInt(message.AggregatorIndex, out ulong aggregatorIndex) && FromDto(message.Contribution) is { } contribution
            && HexConvert.TryParseSignature(message.SelectionProof, out BlsSignature selectionProof) && HexConvert.TryParseSignature(dto.Signature, out BlsSignature signature)
            ? new SignedContributionAndProof
            {
                Message = new ContributionAndProof { AggregatorIndex = aggregatorIndex, Contribution = contribution, SelectionProof = selectionProof },
                Signature = signature,
            }
            : null;

    private static ProposerPreparation? FromDto(ProposerPreparationDto? dto) =>
        dto is not null && TryParseUInt(dto.ValidatorIndex, out ulong validatorIndex) && HexConvert.TryParseAddress(dto.FeeRecipient, out Address? feeRecipient)
            ? new ProposerPreparation(validatorIndex, feeRecipient)
            : null;

    private static SyncCommitteeContribution? FromDto(SyncCommitteeContributionDto? dto) =>
        dto is not null && TryParseUInt(dto.Slot, out ulong slot) && HexConvert.TryParseHash(dto.BeaconBlockRoot, out Hash256? root)
            && TryParseUInt(dto.SubcommitteeIndex, out ulong subcommitteeIndex)
            && HexConvert.TryParseBitVector(dto.AggregationBits, SyncCommitteeContribution.SubcommitteeSize, out BitArray? aggregationBits)
            && HexConvert.TryParseSignature(dto.Signature, out BlsSignature signature)
            ? new SyncCommitteeContribution { Slot = slot, BeaconBlockRoot = root, SubcommitteeIndex = subcommitteeIndex, AggregationBits = aggregationBits, Signature = signature }
            : null;

    private static SyncCommitteeContributionDto ToDto(SyncCommitteeContribution contribution) =>
        new(contribution.Slot.ToString(), contribution.BeaconBlockRoot!.ToString(), contribution.SubcommitteeIndex.ToString(),
            HexConvert.BitVectorToHex(contribution.AggregationBits!), contribution.Signature.ToString());

    private const string ExecutionPayloadBlindedHeader = "Eth-Execution-Payload-Blinded";
    private const string ExecutionPayloadValueHeader = "Eth-Execution-Payload-Value";
    private const string ConsensusBlockValueHeader = "Eth-Consensus-Block-Value";

    internal sealed record ProposerPreparationDto(
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("fee_recipient")] string FeeRecipient);

    private sealed record DutiesDto<TDuty>(
        [property: JsonPropertyName("dependent_root"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DependentRoot,
        [property: JsonPropertyName("execution_optimistic")] bool ExecutionOptimistic,
        [property: JsonPropertyName("data")] TDuty[] Data);

    private sealed record AttesterDutyDto(
        [property: JsonPropertyName("pubkey")] string PublicKey,
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("committee_index")] string CommitteeIndex,
        [property: JsonPropertyName("committee_length")] string CommitteeLength,
        [property: JsonPropertyName("committees_at_slot")] string CommitteesAtSlot,
        [property: JsonPropertyName("validator_committee_index")] string ValidatorCommitteeIndex,
        [property: JsonPropertyName("slot")] string Slot);

    private sealed record ProposerDutyDto(
        [property: JsonPropertyName("pubkey")] string PublicKey,
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("slot")] string Slot);

    private sealed record SyncDutyDto(
        [property: JsonPropertyName("pubkey")] string PublicKey,
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("validator_sync_committee_indices")] string[] ValidatorSyncCommitteeIndices);

    internal sealed record AttestationDataDto(
        [property: JsonPropertyName("slot")] string Slot,
        [property: JsonPropertyName("index")] string Index,
        [property: JsonPropertyName("beacon_block_root")] string BeaconBlockRoot,
        [property: JsonPropertyName("source")] CheckpointDto Source,
        [property: JsonPropertyName("target")] CheckpointDto Target);

    internal sealed record SingleAttestationDto(
        [property: JsonPropertyName("committee_index")] string CommitteeIndex,
        [property: JsonPropertyName("attester_index")] string AttesterIndex,
        [property: JsonPropertyName("data")] AttestationDataDto Data,
        [property: JsonPropertyName("signature")] string Signature);

    internal sealed record BeaconCommitteeSubscriptionDto(
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("committee_index")] string CommitteeIndex,
        [property: JsonPropertyName("committees_at_slot")] string CommitteesAtSlot,
        [property: JsonPropertyName("slot")] string Slot,
        [property: JsonPropertyName("is_aggregator")] bool IsAggregator);

    internal sealed record AttestationDto(
        [property: JsonPropertyName("aggregation_bits")] string AggregationBits,
        [property: JsonPropertyName("data")] AttestationDataDto Data,
        [property: JsonPropertyName("signature")] string Signature,
        [property: JsonPropertyName("committee_bits")] string CommitteeBits);

    internal sealed record AggregateAndProofDto(
        [property: JsonPropertyName("aggregator_index")] string AggregatorIndex,
        [property: JsonPropertyName("aggregate")] AttestationDto Aggregate,
        [property: JsonPropertyName("selection_proof")] string SelectionProof);

    internal sealed record SignedAggregateAndProofDto(
        [property: JsonPropertyName("message")] AggregateAndProofDto Message,
        [property: JsonPropertyName("signature")] string Signature);

    internal sealed record SyncCommitteeSubscriptionDto(
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("sync_committee_indices")] string[] SyncCommitteeIndices,
        [property: JsonPropertyName("until_epoch")] string UntilEpoch);

    internal sealed record SyncCommitteeMessageDto(
        [property: JsonPropertyName("slot")] string Slot,
        [property: JsonPropertyName("beacon_block_root")] string BeaconBlockRoot,
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("signature")] string Signature);

    internal sealed record SyncCommitteeContributionDto(
        [property: JsonPropertyName("slot")] string Slot,
        [property: JsonPropertyName("beacon_block_root")] string BeaconBlockRoot,
        [property: JsonPropertyName("subcommittee_index")] string SubcommitteeIndex,
        [property: JsonPropertyName("aggregation_bits")] string AggregationBits,
        [property: JsonPropertyName("signature")] string Signature);

    internal sealed record ContributionAndProofDto(
        [property: JsonPropertyName("aggregator_index")] string AggregatorIndex,
        [property: JsonPropertyName("selection_proof")] string SelectionProof,
        [property: JsonPropertyName("contribution")] SyncCommitteeContributionDto Contribution);

    internal sealed record SignedContributionAndProofDto(
        [property: JsonPropertyName("message")] ContributionAndProofDto Message,
        [property: JsonPropertyName("signature")] string Signature);

    private sealed record VersionedDto<TData>(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("data")] TData Data);

    private sealed record FailureDto(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("message")] string Message);

    private sealed record IndexedErrorDto(
        [property: JsonPropertyName("code")] int Code,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("failures")] FailureDto[] Failures);
}
