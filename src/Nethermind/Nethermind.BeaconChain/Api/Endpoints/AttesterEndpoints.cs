// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;

namespace Nethermind.BeaconChain.Api.Endpoints;

/// <summary>The attester duty routes, each a thin handler over <see cref="IAttesterApi"/> as <see cref="ValidatorEndpoints"/> describes.</summary>
internal sealed class AttesterEndpoints(IAttesterApi attesterApi)
{
    private static readonly int MaxAttestationsSszLength = SingleAttestation.GetLength(new SingleAttestation[AttesterApi.MaxAttestationsPerRequest]);

    [HttpPost("/eth/v1/validator/duties/attester/{epoch}"), Negotiated]
    public async Task<IResult> AttesterDuties(string epoch, [FromBody] ulong[] indices, CancellationToken cancellationToken)
    {
        if (!ValidatorEndpoints.TryParseUInt(epoch, out ulong parsedEpoch)) return ValidatorEndpoints.Invalid($"Invalid epoch '{epoch}'.");
        if (indices.Length == 0) return ValidatorEndpoints.Invalid("At least one validator index is required.");
        DutiesResult<AttesterDuty> duties = await attesterApi.GetAttesterDuties(parsedEpoch, indices, cancellationToken);
        return ApiResults.Json(ValidatorEndpoints.ToDto(duties, static duty => new AttesterDutyDto(duty.PublicKey.ToString(), duty.ValidatorIndex.ToString(), duty.CommitteeIndex.ToString(),
            duty.CommitteeLength.ToString(), duty.CommitteesAtSlot.ToString(), duty.ValidatorCommitteeIndex.ToString(), duty.Slot.ToString())));
    }

    [HttpGet("/eth/v1/validator/attestation_data"), Negotiated(Ssz = true)]
    public async Task<IResult> AttestationData([FromQuery(Name = "slot")] string? slot, [FromQuery(Name = "committee_index")] string? committeeIndex, CancellationToken cancellationToken)
    {
        ulong parsedCommitteeIndex = 0;
        if (!ValidatorEndpoints.TryParseUInt(slot, out ulong parsedSlot) || (committeeIndex is not null && !ValidatorEndpoints.TryParseUInt(committeeIndex, out parsedCommitteeIndex)))
        {
            return ValidatorEndpoints.Invalid($"Invalid slot '{slot}' or committee index '{committeeIndex}'.");
        }

        AttestationData data = await attesterApi.ProduceAttestationData(parsedSlot, parsedCommitteeIndex, cancellationToken);
        return ApiResults.SszOrJson(
            ssz: () => ApiResults.Ssz(Types.AttestationData.Encode(data)),
            json: () => ApiResults.Data(ValidatorEndpoints.ToDto(data)));
    }

    /// <summary>beacon-APIs <c>submitPoolAttestationsV2</c>: from Electra the body is a list of <c>SingleAttestation</c>, as JSON or SSZ.</summary>
    [HttpPost("/eth/v2/beacon/pool/attestations"), Negotiated(SszBody = true)]
    public async Task<IResult> SubmitAttestations([FromHeader(Name = ResponseEnvelope.ConsensusVersionHeader)] string? consensusVersion,
        SszOrJsonBody<SingleAttestationDto[]> requestBody, CancellationToken cancellationToken)
    {
        if (ValidatorEndpoints.RequireElectraBody(consensusVersion) is { } wrongFork) return wrongFork;
        if (requestBody.Json is { } dtos)
        {
            if (dtos.Length > AttesterApi.MaxAttestationsPerRequest)
                return ValidatorEndpoints.Invalid($"At most {AttesterApi.MaxAttestationsPerRequest} attestations may be submitted per request.");
            return await Submit(dtos, FromDto, cancellationToken);
        }

        if (await requestBody.ReadSszListAsync<SingleAttestation>(MaxAttestationsSszLength, cancellationToken) is not { } attestations)
            return ValidatorEndpoints.Invalid($"The request body is not an SSZ list of at most {AttesterApi.MaxAttestationsPerRequest} {nameof(SingleAttestation)}.");
        return await Submit(attestations, static attestation => attestation, cancellationToken);
    }

    private Task<IResult> Submit<TItem>(TItem[] items, Func<TItem?, SingleAttestation?> toAttestation, CancellationToken cancellationToken) =>
        ValidatorEndpoints.SubmitWellFormed(items, "Attestation", toAttestation, attesterApi.SubmitAttestations, "Some attestations were not published.", cancellationToken);

    private static SingleAttestation? FromDto(SingleAttestationDto? dto) =>
        dto is not null && ValidatorEndpoints.TryParseUInt(dto.CommitteeIndex, out ulong committeeIndex) && ValidatorEndpoints.TryParseUInt(dto.AttesterIndex, out ulong attesterIndex)
            && ValidatorEndpoints.FromDto(dto.Data) is { } data && HexConvert.TryParseSignature(dto.Signature, out BlsSignature signature)
            ? new SingleAttestation { CommitteeIndex = committeeIndex, AttesterIndex = attesterIndex, Data = data, Signature = signature }
            : null;

    private sealed record AttesterDutyDto(
        [property: JsonPropertyName("pubkey")] string PublicKey,
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("committee_index")] string CommitteeIndex,
        [property: JsonPropertyName("committee_length")] string CommitteeLength,
        [property: JsonPropertyName("committees_at_slot")] string CommitteesAtSlot,
        [property: JsonPropertyName("validator_committee_index")] string ValidatorCommitteeIndex,
        [property: JsonPropertyName("slot")] string Slot);

    internal sealed record SingleAttestationDto(
        [property: JsonPropertyName("committee_index")] string CommitteeIndex,
        [property: JsonPropertyName("attester_index")] string AttesterIndex,
        [property: JsonPropertyName("data")] ValidatorEndpoints.AttestationDataDto Data,
        [property: JsonPropertyName("signature")] string Signature);
}
