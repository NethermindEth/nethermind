// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.PtcDuties;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.Api.Endpoints;

/// <summary>The payload timeliness committee routes, each a thin handler over <see cref="IPtcApi"/> as <see cref="ValidatorEndpoints"/> describes.</summary>
public sealed class PtcEndpoints(IPtcApi ptcApi)
{
    private static readonly int MaxVotesSszLength = PayloadAttestationMessage.GetLength(new PayloadAttestationMessage[Presets.PtcSize]);

    [HttpPost("/eth/v1/validator/duties/ptc/{epoch}"), Negotiated]
    public async Task<IResult> PtcDuties(string epoch, [FromBody] ulong[] indices, CancellationToken cancellationToken)
    {
        if (!ValidatorEndpoints.TryParseUInt(epoch, out ulong parsedEpoch)) return ValidatorEndpoints.Invalid($"Invalid epoch '{epoch}'.");
        if (indices.Length == 0) return ValidatorEndpoints.Invalid("At least one validator index is required.");
        DutiesResult<PtcDuty> duties = await ptcApi.GetPtcDuties(parsedEpoch, indices, cancellationToken);
        return ApiResults.Json(ValidatorEndpoints.ToDto(duties, static duty => new PtcDutyDto(duty.PublicKey.ToString(), duty.ValidatorIndex.ToString(), duty.Slot.ToString())));
    }

    /// <summary>beacon-APIs <c>producePayloadAttestationData</c>: 204 when the node saw no block for the slot.</summary>
    [HttpGet("/eth/v1/validator/payload_attestation_data"), Negotiated(Ssz = true)]
    public async Task<IResult> PayloadAttestationData([FromQuery(Name = "slot")] string? slot, CancellationToken cancellationToken)
    {
        if (!ValidatorEndpoints.TryParseUInt(slot, out ulong parsedSlot)) return ValidatorEndpoints.Invalid($"Invalid slot '{slot}'.");
        if (await ptcApi.ProducePayloadAttestationData(parsedSlot, cancellationToken) is not { } data) return Results.NoContent();
        return ApiResults.SszOrJson(
            ssz: () => ApiResults.Ssz(Types.PayloadAttestationData.Encode(data)),
            json: () => ApiResults.Json(new VersionedDto<PayloadAttestationDataDto>(BeaconFork.Gloas.Name,
                new PayloadAttestationDataDto(data.BeaconBlockRoot!.ToString(), data.Slot.ToString(), data.PayloadPresent, data.BlobDataAvailable)))).WithConsensusVersion(BeaconFork.Gloas);
    }

    /// <summary>beacon-APIs <c>submitPayloadAttestationMessages</c>: a list of at most <c>PTC_SIZE</c> <c>PayloadAttestationMessage</c>, as JSON or SSZ.</summary>
    [HttpPost("/eth/v1/beacon/pool/payload_attestations"), Negotiated(SszBody = true)]
    public async Task<IResult> SubmitPayloadAttestations([FromHeader(Name = ResponseEnvelope.ConsensusVersionHeader)] string? consensusVersion,
        SszOrJsonBody<PayloadAttestationMessageDto[]> requestBody, CancellationToken cancellationToken)
    {
        if (consensusVersion != BeaconFork.Gloas.Name) return ValidatorEndpoints.Invalid($"The {ResponseEnvelope.ConsensusVersionHeader} header must name gloas.");
        if (requestBody.Json is { } dtos)
        {
            if ((ulong)dtos.Length > Presets.PtcSize) return ValidatorEndpoints.Invalid($"At most {Presets.PtcSize} payload attestations may be submitted per request.");
            return await Submit(dtos, FromDto, cancellationToken);
        }

        if (await requestBody.ReadSszListAsync<PayloadAttestationMessage>(MaxVotesSszLength, cancellationToken) is not { } votes)
            return ValidatorEndpoints.Invalid($"The request body is not an SSZ list of at most {Presets.PtcSize} {nameof(PayloadAttestationMessage)}.");
        return await Submit(votes, static vote => vote, cancellationToken);
    }

    private Task<IResult> Submit<TItem>(TItem[] items, Func<TItem?, PayloadAttestationMessage?> toVote, CancellationToken cancellationToken) =>
        ValidatorEndpoints.SubmitWellFormed(items, "Payload attestation", toVote, ptcApi.SubmitPayloadAttestations, "Some payload attestations were not published.", cancellationToken);

    private static PayloadAttestationMessage? FromDto(PayloadAttestationMessageDto? dto) =>
        dto?.Data is { } data && ValidatorEndpoints.TryParseUInt(dto.ValidatorIndex, out ulong validatorIndex) && ValidatorEndpoints.TryParseUInt(data.Slot, out ulong slot)
            && HexConvert.TryParseHash(data.BeaconBlockRoot, out Hash256? root) && HexConvert.TryParseSignature(dto.Signature, out BlsSignature signature)
            ? new PayloadAttestationMessage
            {
                ValidatorIndex = validatorIndex,
                Data = new Types.PayloadAttestationData { BeaconBlockRoot = root, Slot = slot, PayloadPresent = data.PayloadPresent, BlobDataAvailable = data.BlobDataAvailable },
                Signature = signature,
            }
            : null;

    private sealed record VersionedDto<TData>(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("data")] TData Data);

    private sealed record PtcDutyDto(
        [property: JsonPropertyName("pubkey")] string PublicKey,
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("slot")] string Slot);

    public sealed record PayloadAttestationDataDto(
        [property: JsonPropertyName("beacon_block_root")] string BeaconBlockRoot,
        [property: JsonPropertyName("slot")] string Slot,
        [property: JsonPropertyName("payload_present"), JsonRequired] bool PayloadPresent,
        [property: JsonPropertyName("blob_data_available"), JsonRequired] bool BlobDataAvailable);

    public sealed record PayloadAttestationMessageDto(
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("data")] PayloadAttestationDataDto Data,
        [property: JsonPropertyName("signature")] string Signature);
}
