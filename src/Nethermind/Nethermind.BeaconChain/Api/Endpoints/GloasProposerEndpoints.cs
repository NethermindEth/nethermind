// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.Api.Endpoints;

/// <summary>The block production routes new in Gloas, each a thin handler over <see cref="IGloasProposerApi"/> as <see cref="ValidatorEndpoints"/> describes, which also serves the publication of the block.</summary>
public sealed class GloasProposerEndpoints(IGloasProposerApi proposerApi)
{
    private const string ExecutionPayloadIncludedHeader = "Eth-Execution-Payload-Included";

    /// <summary>beacon-APIs <c>produceBlockV4</c>: a block with the local execution layer's payload, in JSON or SSZ.</summary>
    /// <remarks>
    /// The <c>BuilderConfig</c> body is required and checked, but its builders are not asked: the node takes no builder bids, so the block is always
    /// self-built. <c>skip_randao_verification</c> is not honoured, so the reveal is always checked.
    /// </remarks>
    [HttpPost("/eth/v4/validator/blocks/{slot}")]
    public async Task<IResult> ProduceBlock(HttpContext c, string slot, [FromHeader(Name = ResponseEnvelope.ConsensusVersionHeader)] string? consensusVersion,
        [FromQuery(Name = "randao_reveal")] string? randaoReveal, [FromQuery(Name = "graffiti")] string? graffiti, [FromQuery(Name = "include_payload")] string? includePayload)
    {
        if (ContentNegotiation.Negotiate(c, sszSupported: true) is null) return ApiResults.Write(ContentNegotiation.WriteNotAcceptable);
        if (RequireGloas(consensusVersion) is { } wrongVersion) return wrongVersion;
        Hash256? parsedGraffiti = Hash256.Zero;
        if (!ValidatorEndpoints.TryParseUInt(slot, out ulong parsedSlot) || randaoReveal is null || !HexConvert.TryParseSignature(randaoReveal, out BlsSignature parsedReveal)
            || (graffiti is not null && !HexConvert.TryParseHash(graffiti, out parsedGraffiti)) || !bool.TryParse(includePayload, out bool payloadIncluded))
        {
            return ValidatorEndpoints.Invalid($"Invalid slot '{slot}', randao reveal '{randaoReveal}', graffiti '{graffiti}' or include payload '{includePayload}'.");
        }

        (_, IResult? unreadable) = await ValidatorEndpoints.ReadBody(c, "builder config", CheckBuilderConfigSsz, CheckBuilderConfigJson);
        if (unreadable is not null) return unreadable;

        ProducedGloasBlock produced = await proposerApi.ProduceGloasBlock(parsedSlot, parsedReveal, parsedGraffiti!, c.RequestAborted);
        IResult body = ApiResults.SszOrJson(
            ssz: () => ApiResults.Ssz(payloadIncluded ? EncodeBlockContents(produced) : BeaconBlockGloas.Encode(produced.Block)),
            json: () => ApiResults.Write(response => WriteProducedBlock(response, produced, payloadIncluded)));
        return ApiResults.Write(response =>
        {
            response.Response.Headers[ExecutionPayloadIncludedHeader] = payloadIncluded ? "true" : "false";
            response.Response.Headers[ValidatorEndpoints.ExecutionPayloadValueHeader] = produced.ExecutionPayloadValue.ToString();
            response.Response.Headers[ValidatorEndpoints.ConsensusBlockValueHeader] = produced.ConsensusBlockValue.ToString();
            return body.ExecuteAsync(response);
        }).WithConsensusVersion(BeaconFork.Gloas);
    }

    /// <summary>beacon-APIs <c>getExecutionPayloadEnvelope</c>: the unsigned envelope of the block the node built last.</summary>
    [HttpGet("/eth/v1/validator/execution_payload_envelopes/{slot}/{beacon_block_root}"), Negotiated(Ssz = true)]
    public IResult ExecutionPayloadEnvelope(string slot, [FromRoute(Name = "beacon_block_root")] string root)
    {
        if (!ValidatorEndpoints.TryParseUInt(slot, out ulong parsedSlot) || !HexConvert.TryParseHash(root, out Hash256? parsedRoot))
            return ValidatorEndpoints.Invalid($"Invalid slot '{slot}' or beacon block root '{root}'.");
        if (proposerApi.GetProducedBlock(parsedRoot!) is not { } produced || produced.Block.Slot != parsedSlot)
            throw new BeaconNodeApiException(BeaconNodeApiError.NotFound, $"The node holds no payload it built for the block {root} of slot {slot}.");
        return ApiResults.SszOrJson(
            ssz: () => ApiResults.Ssz(Types.ExecutionPayloadEnvelope.Encode(produced.Envelope)),
            json: () => ApiResults.Write(async c =>
            {
                c.Response.ContentType = ContentNegotiation.Json;
                await using BeaconJsonStream stream = new(c.Response.BodyWriter, c.RequestAborted);
                stream.Writer.WriteStartObject();
                stream.Writer.WriteString("version", BeaconFork.Gloas.Name);
                stream.Writer.WritePropertyName("data");
                BeaconJsonWriter.WriteExecutionPayloadEnvelope(stream.Writer, produced.Envelope);
                stream.Writer.WriteEndObject();
                await stream.FlushAsync();
            })).WithConsensusVersion(BeaconFork.Gloas);
    }

    /// <summary>beacon-APIs <c>publishExecutionPayloadEnvelope</c>, in JSON or SSZ, with <c>broadcast_validation</c> <c>gossip</c>, its default, only.</summary>
    /// <remarks>With <c>Eth-Blob-Data-Included</c> false the blobs are those of the block the node built last, which the envelope must be of.</remarks>
    [HttpPost("/eth/v1/beacon/execution_payload_envelopes")]
    public async Task<IResult> PublishEnvelope(HttpContext c, [FromHeader(Name = ResponseEnvelope.ConsensusVersionHeader)] string? consensusVersion,
        [FromHeader(Name = "Eth-Blob-Data-Included")] string? blobDataIncluded, [FromQuery(Name = "broadcast_validation")] string? broadcastValidation)
    {
        if (RequireGloas(consensusVersion) is { } wrongVersion) return wrongVersion;
        if (!bool.TryParse(blobDataIncluded, out bool blobsIncluded)) return ValidatorEndpoints.Invalid("The Eth-Blob-Data-Included header must be true or false.");
        if (broadcastValidation is not null && broadcastValidation != "gossip") return ValidatorEndpoints.Invalid($"Broadcast validation '{broadcastValidation}' is not served; only gossip is.");

        (SignedEnvelopeContents? contents, IResult? unreadable) = blobsIncluded
            ? await ValidatorEndpoints.ReadBody(c, "execution payload envelope contents", DecodeContents, ReadContents)
            : await ValidatorEndpoints.ReadBody(c, "execution payload envelope", ssz => WithHeldBlobs(DecodeEnvelope(ssz)), json => WithHeldBlobs(CheckLimits(BeaconJsonReader.ReadSignedExecutionPayloadEnvelope(json))));
        if (unreadable is not null) return unreadable;
        await proposerApi.PublishExecutionPayloadEnvelope(contents!.Envelope, contents.Blobs, contents.KzgProofs, c.RequestAborted);
        return Results.Ok();
    }

    private static IResult? RequireGloas(string? consensusVersion) =>
        consensusVersion == BeaconFork.Gloas.Name ? null : ValidatorEndpoints.Invalid($"The {ResponseEnvelope.ConsensusVersionHeader} header must name gloas.");

    private SignedEnvelopeContents WithHeldBlobs(SignedExecutionPayloadEnvelope envelope) =>
        envelope.Message!.BeaconBlockRoot is { } blockRoot && proposerApi.GetProducedBlock(blockRoot) is { } produced
            ? new SignedEnvelopeContents(envelope, produced.Blobs, produced.KzgProofs)
            : throw new InvalidDataException($"the node holds no blobs for the block {envelope.Message.BeaconBlockRoot}, so they must be included");

    private static SignedEnvelopeContents DecodeContents(byte[] ssz)
    {
        SignedExecutionPayloadEnvelopeContentsWire.Decode(ssz, out SignedExecutionPayloadEnvelopeContentsWire wire);
        return new SignedEnvelopeContents(wire.SignedExecutionPayloadEnvelope!, ValidatorEndpoints.ToBytes(wire.Blobs!), ValidatorEndpoints.ToBytes(wire.KzgProofs!));
    }

    private static SignedEnvelopeContents ReadContents(JsonElement json)
    {
        (byte[][] kzgProofs, byte[][] blobs) = BeaconJsonReader.ReadBlobs(json);
        return new SignedEnvelopeContents(CheckLimits(BeaconJsonReader.ReadSignedExecutionPayloadEnvelope(json.GetProperty("signed_execution_payload_envelope"))), blobs, kzgProofs);
    }

    private static SignedExecutionPayloadEnvelope DecodeEnvelope(byte[] ssz)
    {
        SignedExecutionPayloadEnvelope.Decode(ssz, out SignedExecutionPayloadEnvelope envelope);
        return envelope;
    }

    // The SSZ codec checks the list limits the JSON form leaves open.
    private static SignedExecutionPayloadEnvelope CheckLimits(SignedExecutionPayloadEnvelope envelope) => DecodeEnvelope(SignedExecutionPayloadEnvelope.Encode(envelope));

    /// <summary>Checks the fixed part of an SSZ <c>BuilderConfig</c>: <c>min_bid</c>, <c>builder_boost_factor</c> and the offset of <c>builders</c>.</summary>
    private static string CheckBuilderConfigSsz(byte[] ssz)
    {
        const int fixedLength = 2 * sizeof(ulong) + sizeof(uint);
        return ssz.Length >= fixedLength && BinaryPrimitives.ReadUInt32LittleEndian(ssz.AsSpan(2 * sizeof(ulong))) == fixedLength
            ? string.Empty
            : throw new InvalidDataException("the body is not an SSZ BuilderConfig");
    }

    private static string CheckBuilderConfigJson(JsonElement json) =>
        ValidatorEndpoints.TryParseUInt(json.GetProperty("min_bid").GetString(), out _) && ValidatorEndpoints.TryParseUInt(json.GetProperty("builder_boost_factor").GetString(), out _)
            && json.GetProperty("builders").ValueKind == JsonValueKind.Array
            ? string.Empty
            : throw new FormatException("min_bid and builder_boost_factor must be decimal uint64 and builders a list");

    private static byte[] EncodeBlockContents(ProducedGloasBlock produced) => GloasBlockContentsWire.Encode(new GloasBlockContentsWire
    {
        Block = produced.Block,
        ExecutionPayloadEnvelope = produced.Envelope,
        KzgProofs = ValidatorEndpoints.ToWireProofs(produced.KzgProofs),
        Blobs = ValidatorEndpoints.ToWireBlobs(produced.Blobs),
    });

    private static async Task WriteProducedBlock(HttpContext c, ProducedGloasBlock produced, bool payloadIncluded)
    {
        c.Response.ContentType = ContentNegotiation.Json;
        await using BeaconJsonStream stream = new(c.Response.BodyWriter, c.RequestAborted);
        Utf8JsonWriter w = stream.Writer;
        w.WriteStartObject();
        w.WriteString("version", BeaconFork.Gloas.Name);
        w.WriteString("consensus_block_value", produced.ConsensusBlockValue.ToString());
        w.WriteString("execution_payload_value", produced.ExecutionPayloadValue.ToString());
        w.WriteBoolean("execution_payload_included", payloadIncluded);
        w.WritePropertyName("data");
        if (payloadIncluded)
        {
            w.WriteStartObject();
            w.WritePropertyName("block");
            BeaconJsonWriter.WriteBeaconBlock(w, produced.Block);
            w.WritePropertyName("execution_payload_envelope");
            BeaconJsonWriter.WriteExecutionPayloadEnvelope(w, produced.Envelope);
            await ValidatorEndpoints.WriteHexArray(stream, "kzg_proofs", produced.KzgProofs);
            await ValidatorEndpoints.WriteHexArray(stream, "blobs", produced.Blobs);
            w.WriteEndObject();
        }
        else
        {
            BeaconJsonWriter.WriteBeaconBlock(w, produced.Block);
        }

        w.WriteEndObject();
        await stream.FlushAsync();
    }

    private sealed record SignedEnvelopeContents(SignedExecutionPayloadEnvelope Envelope, IReadOnlyList<byte[]> Blobs, IReadOnlyList<byte[]> KzgProofs);
}
