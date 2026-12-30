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
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.Api.Endpoints;

/// <summary>
/// The proposer and sync-committee duty routes, and what every validator-duty route shares. Each route is a thin handler over its duty's
/// API: it decodes the request, makes one call and encodes the result. <see cref="BeaconApiEndpoints"/> turns a <see cref="BeaconNodeApiException"/>
/// into its status, and every other <c>/eth/v1/validator/*</c> route answers through it as not supported.
/// </summary>
internal sealed class ValidatorEndpoints(IProposerApi proposerApi, IGloasProposerApi gloasProposerApi, ISyncCommitteeApi syncCommitteeApi, BeaconChainSpec spec)
{
    [HttpGet("/eth/v2/validator/duties/proposer/{epoch}"), Negotiated]
    public async Task<IResult> ProposerDuties(string epoch, CancellationToken cancellationToken)
    {
        if (!TryParseUInt(epoch, out ulong parsedEpoch)) return Invalid($"Invalid epoch '{epoch}'.");
        DutiesResult<ProposerDuty> duties = await proposerApi.GetProposerDuties(parsedEpoch, cancellationToken);
        return ApiResults.Json(ToDto(duties, static duty => new ProposerDutyDto(duty.PublicKey.ToString(), duty.ValidatorIndex.ToString(), duty.Slot.ToString())));
    }

    [HttpPost("/eth/v1/validator/duties/sync/{epoch}"), Negotiated]
    public async Task<IResult> SyncDuties(string epoch, [FromBody] ulong[] indices, CancellationToken cancellationToken)
    {
        if (!TryParseUInt(epoch, out ulong parsedEpoch)) return Invalid($"Invalid epoch '{epoch}'.");
        if (indices.Length == 0) return Invalid("At least one validator index is required.");
        DutiesResult<SyncDuty> duties = await syncCommitteeApi.GetSyncDuties(parsedEpoch, indices, cancellationToken);
        return ApiResults.Json(ToDto(duties, static duty => new SyncDutyDto(duty.PublicKey.ToString(), duty.ValidatorIndex.ToString(), ToStrings(duty.ValidatorSyncCommitteeIndices))));
    }

    [HttpPost("/eth/v1/validator/sync_committee_subscriptions"), Negotiated]
    public async Task<IResult> SubscribeToSyncCommittees([FromBody] SyncCommitteeSubscriptionDto[] items, CancellationToken cancellationToken)
    {
        if (ConvertItems<SyncCommitteeSubscriptionDto, SyncCommitteeSubscription>(items, "Subscription", FromDto, out SyncCommitteeSubscription[] subscriptions) is { } malformed) return malformed;
        await syncCommitteeApi.SubscribeToSyncCommittees(subscriptions, cancellationToken);
        return Results.Ok();
    }

    [HttpPost("/eth/v1/beacon/pool/sync_committees"), Negotiated]
    public Task<IResult> SubmitSyncCommitteeMessages([FromBody] SyncCommitteeMessageDto[] items, CancellationToken cancellationToken) =>
        SubmitWellFormed(items, "Sync committee message", FromDto, syncCommitteeApi.SubmitSyncCommitteeMessages, "Some sync committee messages were not published.", cancellationToken);

    [HttpGet("/eth/v1/validator/sync_committee_contribution"), Negotiated]
    public async Task<IResult> ProduceContribution([FromQuery(Name = "slot")] string? slot, [FromQuery(Name = "subcommittee_index")] string? subcommitteeIndex,
        [FromQuery(Name = "beacon_block_root")] string? root, CancellationToken cancellationToken)
    {
        if (!TryParseUInt(slot, out ulong parsedSlot) || !TryParseUInt(subcommitteeIndex, out ulong parsedSubcommitteeIndex) || root is null || !HexConvert.TryParseHash(root, out Hash256? parsedRoot))
        {
            return Invalid($"Invalid slot '{slot}', subcommittee index '{subcommitteeIndex}' or beacon block root '{root}'.");
        }

        SyncCommitteeContribution contribution = await syncCommitteeApi.ProduceSyncCommitteeContribution(parsedSlot, parsedSubcommitteeIndex, parsedRoot!, cancellationToken);
        return ApiResults.Data(ToDto(contribution));
    }

    [HttpPost("/eth/v1/validator/contribution_and_proofs"), Negotiated]
    public Task<IResult> SubmitContributionAndProofs([FromBody] SignedContributionAndProofDto[] items, CancellationToken cancellationToken) =>
        SubmitWellFormed(items, "Contribution", FromDto, syncCommitteeApi.SubmitContributionAndProofs, "Some contributions were not published.", cancellationToken);

    [HttpPost("/eth/v1/validator/prepare_beacon_proposer"), Negotiated]
    public async Task<IResult> PrepareBeaconProposers([FromBody] ProposerPreparationDto[] items, CancellationToken cancellationToken)
    {
        if (ConvertItems<ProposerPreparationDto, ProposerPreparation>(items, "Preparation", FromDto, out ProposerPreparation[] preparations) is { } malformed) return malformed;
        await proposerApi.PrepareBeaconProposers(preparations, cancellationToken);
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

        ProducedBlock produced = await proposerApi.ProduceBlock(parsedSlot, parsedReveal, parsedGraffiti!, cancellationToken);
        BeaconFork fork = spec.ForkAtEpoch(spec.GetEpoch(parsedSlot));
        return WithBlockValues(ApiResults.SszOrJson(
            ssz: () => ApiResults.Ssz(EncodeBlockContents(produced)),
            json: () => ApiResults.Write(c => WriteProducedBlock(c, fork.Name, produced))), produced).WithConsensusVersion(fork);
    }

    /// <summary>beacon-APIs <c>publishBlockV2</c> of a Fulu <c>SignedBlockContents</c> or a Gloas <c>SignedBeaconBlock</c>, in JSON or SSZ, with <c>broadcast_validation</c> <c>gossip</c>, its default, only.</summary>
    /// <remarks>A published Fulu block that fails its import is answered with 202.</remarks>
    [HttpPost("/eth/v2/beacon/blocks")]
    public async Task<IResult> PublishBlock(HttpContext c, [FromHeader(Name = ResponseEnvelope.ConsensusVersionHeader)] string? consensusVersion,
        [FromQuery(Name = "broadcast_validation")] string? broadcastValidation)
    {
        if (consensusVersion is not ("fulu" or "gloas")) return Invalid($"The {ResponseEnvelope.ConsensusVersionHeader} header must name fulu or gloas.");
        if (broadcastValidation is not null && broadcastValidation != "gossip") return Invalid($"Broadcast validation '{broadcastValidation}' is not served; only gossip is.");
        if (consensusVersion == "gloas")
        {
            (SignedBeaconBlockGloas? block, IResult? malformed) = await ReadBody(c, "signed block", DecodeGloasBlock, static json => DecodeGloasBlock(SignedBeaconBlockGloas.Encode(BeaconJsonReader.ReadSignedGloasBlock(json))));
            if (malformed is not null) return malformed;
            await gloasProposerApi.PublishGloasBlock(block!, c.RequestAborted);
            return Results.Ok();
        }

        (SignedBlockContents? contents, IResult? unreadable) = await ReadBody(c, "block contents", DecodeSignedBlockContents, ReadSignedBlockContents);
        if (unreadable is not null) return unreadable;
        return await proposerApi.PublishBlock(contents!, c.RequestAborted) ? Results.Ok() : Results.Accepted();
    }

    [HttpGet("/eth/v1/validator/{**path}")]
    [HttpPost("/eth/v1/validator/{**path}")]
    public static Task NotServed(HttpContext c) => Task.FromException(
        new BeaconNodeApiException(BeaconNodeApiError.NotSupported, $"{c.Request.Method} {c.Request.Path} is not served by this node yet."));

    /// <summary>Whether the <c>Eth-Consensus-Version</c> header names a fork whose bodies use the Electra containers.</summary>
    /// <returns>The error response when it does not.</returns>
    internal static IResult? RequireElectraBody(string? consensusVersion) => consensusVersion is "electra" or "fulu" or "gloas"
        ? null
        : Invalid($"The {ResponseEnvelope.ConsensusVersionHeader} header must name electra or a later fork.");

    /// <summary>Converts each item of a JSON array.</summary>
    /// <returns>The error response naming the first item <paramref name="fromDto"/> refuses.</returns>
    public static IResult? ConvertItems<TDto, TItem>(TDto[] dtos, string itemName, Func<TDto?, TItem?> fromDto, out TItem[] items) where TItem : class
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
    internal static async Task<IResult> SubmitWellFormed<TDto, TItem>(TDto[] dtos, string itemName, Func<TDto?, TItem?> fromDto,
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

    /// <summary>Reads a JSON or SSZ body that the handler takes unbound, because the JSON body binding refuses the SSZ form.</summary>
    /// <param name="what">What the body holds, for the message of a malformed one.</param>
    /// <returns>The value, or the error response when it cannot be read.</returns>
    public static async Task<(TValue? Value, IResult? Error)> ReadBody<TValue>(HttpContext c, string what, Func<byte[], TValue> fromSsz, Func<JsonElement, TValue> fromJson) where TValue : class
    {
        bool ssz = ContentNegotiation.HasContentType(c, ContentNegotiation.OctetStream);
        if (!ssz && !ContentNegotiation.HasContentType(c, ContentNegotiation.Json))
        {
            return (null, ApiResults.Error(StatusCodes.Status415UnsupportedMediaType, $"Request Content-Type must be '{ContentNegotiation.Json}' or '{ContentNegotiation.OctetStream}'"));
        }

        try
        {
            if (ssz)
            {
                using MemoryStream body = new();
                await c.Request.Body.CopyToAsync(body, c.RequestAborted);
                return (fromSsz(body.ToArray()), null);
            }

            using JsonDocument document = await JsonDocument.ParseAsync(c.Request.Body, cancellationToken: c.RequestAborted);
            return (fromJson(document.RootElement), null);
        }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or InvalidDataException or ArgumentException)
        {
            return (null, Invalid($"Malformed {what}: {e.Message}"));
        }
        catch (BadHttpRequestException e)
        {
            return (null, ApiResults.Error(e.StatusCode, e.Message));
        }
    }

    private static SignedBeaconBlockGloas DecodeGloasBlock(byte[] ssz)
    {
        SignedBeaconBlockGloas.Decode(ssz, out SignedBeaconBlockGloas block);
        return block;
    }

    private static SignedBlockContents DecodeSignedBlockContents(byte[] ssz)
    {
        SignedBlockContentsWire.Decode(ssz, out SignedBlockContentsWire wire);
        return new SignedBlockContents(wire.SignedBlock!, ToBytes(wire.Blobs!), ToBytes(wire.KzgProofs!));
    }

    private static SignedBlockContents ReadSignedBlockContents(JsonElement json)
    {
        (byte[][] kzgProofs, byte[][] blobs) = BeaconJsonReader.ReadBlobs(json);
        // The SSZ codec checks the list limits the JSON form leaves open.
        SignedBeaconBlock.Decode(SignedBeaconBlock.Encode(BeaconJsonReader.ReadSignedBlock(json)), out SignedBeaconBlock checkedBlock);
        return new SignedBlockContents(checkedBlock, blobs, kzgProofs);
    }

    public static byte[][] ToBytes(SszBlob[] blobs)
    {
        byte[][] bytes = new byte[blobs.Length][];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = blobs[i].Bytes!;
        return bytes;
    }

    public static byte[][] ToBytes(SszKzgCommitment[] kzgProofs)
    {
        byte[][] bytes = new byte[kzgProofs.Length][];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = kzgProofs[i].AsSpan().ToArray();
        return bytes;
    }

    public static SszBlob[] ToWireBlobs(IReadOnlyList<byte[]> blobs)
    {
        SszBlob[] wire = new SszBlob[blobs.Count];
        for (int i = 0; i < wire.Length; i++) wire[i] = new SszBlob { Bytes = blobs[i] };
        return wire;
    }

    public static SszKzgCommitment[] ToWireProofs(IReadOnlyList<byte[]> kzgProofs)
    {
        SszKzgCommitment[] wire = new SszKzgCommitment[kzgProofs.Count];
        for (int i = 0; i < wire.Length; i++) wire[i] = SszKzgCommitment.FromSpan(kzgProofs[i]);
        return wire;
    }

    private static byte[] EncodeBlockContents(ProducedBlock produced) =>
        BlockContentsWire.Encode(new BlockContentsWire { Block = produced.Block, KzgProofs = ToWireProofs(produced.KzgProofs), Blobs = ToWireBlobs(produced.Blobs) });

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

    public static async Task WriteHexArray(BeaconJsonStream stream, string name, IReadOnlyList<byte[]> items)
    {
        stream.Writer.WriteStartArray(name);
        foreach (byte[] item in items)
        {
            BeaconJsonWriter.WriteHexValue(stream.Writer, item);
            await stream.CheckpointAsync();
        }

        stream.Writer.WriteEndArray();
    }

    internal static DutiesDto<TDto> ToDto<TDuty, TDto>(DutiesResult<TDuty> duties, Func<TDuty, TDto> toDto)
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

    internal static IResult Invalid(string message) => ApiResults.Error(StatusCodes.Status400BadRequest, message);

    internal static bool TryParseUInt(string? value, out ulong result) => ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result);

    internal static AttestationDataDto ToDto(AttestationData data) =>
        new(data.Slot.ToString(), data.Index.ToString(), data.BeaconBlockRoot!.ToString(), ToDto(data.Source!), ToDto(data.Target!));

    private static CheckpointDto ToDto(Checkpoint checkpoint) => new(checkpoint.Epoch.ToString(), checkpoint.Root!.ToString());

    internal static AttestationData? FromDto(AttestationDataDto? dto) =>
        dto is not null && TryParseUInt(dto.Slot, out ulong slot) && TryParseUInt(dto.Index, out ulong index) && HexConvert.TryParseHash(dto.BeaconBlockRoot, out Hash256? root)
            && FromDto(dto.Source) is { } source && FromDto(dto.Target) is { } target
            ? new AttestationData { Slot = slot, Index = index, BeaconBlockRoot = root, Source = source, Target = target }
            : null;

    private static Checkpoint? FromDto(CheckpointDto? dto) =>
        dto is not null && TryParseUInt(dto.Epoch, out ulong epoch) && HexConvert.TryParseHash(dto.Root, out Hash256? root)
            ? new Checkpoint { Epoch = epoch, Root = root }
            : null;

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
    public const string ExecutionPayloadValueHeader = "Eth-Execution-Payload-Value";
    public const string ConsensusBlockValueHeader = "Eth-Consensus-Block-Value";

    public sealed record ProposerPreparationDto(
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("fee_recipient")] string FeeRecipient);

    internal sealed record DutiesDto<TDuty>(
        [property: JsonPropertyName("dependent_root"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DependentRoot,
        [property: JsonPropertyName("execution_optimistic")] bool ExecutionOptimistic,
        [property: JsonPropertyName("data")] TDuty[] Data);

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

    private sealed record FailureDto(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("message")] string Message);

    private sealed record IndexedErrorDto(
        [property: JsonPropertyName("code")] int Code,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("failures")] FailureDto[] Failures);
}
