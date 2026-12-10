// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.Api.Endpoints;

/// <summary>
/// The validator-duty routes, each a thin handler over <see cref="IBeaconNodeValidatorApi"/>: it decodes the request, makes one call
/// and encodes the result. <see cref="BeaconApiEndpoints"/> turns a <see cref="BeaconNodeApiException"/> into its status, and every
/// other <c>/eth/v1/validator/*</c> route answers through it as not supported.
/// </summary>
internal sealed class ValidatorEndpoints(IBeaconNodeValidatorApi validatorApi)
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

    /// <summary>beacon-APIs <c>submitPoolAttestationsV2</c>: from Electra the body is a list of <c>SingleAttestation</c>, as JSON or SSZ.</summary>
    [HttpPost("/eth/v2/beacon/pool/attestations"), Negotiated(SszBody = true)]
    public async Task<IResult> SubmitAttestations([FromHeader(Name = ResponseEnvelope.ConsensusVersionHeader)] string? consensusVersion,
        SszOrJsonBody<SingleAttestationDto[]> requestBody, CancellationToken cancellationToken)
    {
        if (consensusVersion is not ("electra" or "fulu" or "gloas"))
        {
            return Invalid($"The {ResponseEnvelope.ConsensusVersionHeader} header must name electra or a later fork.");
        }

        SingleAttestation?[] items;
        if (requestBody.Json is { } json)
        {
            if (json.Length > BeaconNodeValidatorApi.MaxAttestationsPerRequest) return TooManyAttestations();
            items = Array.ConvertAll(json, FromDto);
        }
        else if (requestBody.TryDecodeSsz(out SingleAttestation[]? decoded))
        {
            if (decoded.Length > BeaconNodeValidatorApi.MaxAttestationsPerRequest) return TooManyAttestations();
            items = decoded;
        }
        else
        {
            return Invalid($"The request body is not an SSZ list of {nameof(SingleAttestation)}.");
        }

        List<SingleAttestation> attestations = [with(items.Length)];
        List<int> originalIndices = [with(items.Length)];
        List<FailureDto> failures = [];
        for (int i = 0; i < items.Length; i++)
        {
            if (items[i] is { } attestation)
            {
                attestations.Add(attestation);
                originalIndices.Add(i);
            }
            else
            {
                failures.Add(new FailureDto(i, $"Attestation {i} is malformed."));
            }
        }

        if (attestations.Count > 0)
        {
            IReadOnlyList<SubmissionFailure> submissionFailures = await validatorApi.SubmitAttestations(attestations, cancellationToken);
            foreach (SubmissionFailure failure in submissionFailures)
                failures.Add(new FailureDto(originalIndices[failure.Index], failure.Message));
        }
        if (failures.Count == 0) return Results.Ok();
        failures.Sort(static (left, right) => left.Index.CompareTo(right.Index));
        IResult body = ApiResults.Json(new IndexedErrorDto(StatusCodes.Status400BadRequest, "Some attestations were not published.", [.. failures]));
        return ApiResults.Write(c =>
        {
            c.Response.StatusCode = StatusCodes.Status400BadRequest;
            return body.ExecuteAsync(c);
        });
    }

    [HttpGet("/eth/v1/validator/{**path}")]
    [HttpPost("/eth/v1/validator/{**path}")]
    public static Task NotServed(HttpContext c) => Task.FromException(
        new BeaconNodeApiException(BeaconNodeApiError.NotSupported, $"{c.Request.Method} {c.Request.Path} is not served by this node yet."));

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

    private static IResult TooManyAttestations() =>
        Invalid($"At most {BeaconNodeValidatorApi.MaxAttestationsPerRequest} attestations may be submitted per request.");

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

    private sealed record FailureDto(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("message")] string Message);

    private sealed record IndexedErrorDto(
        [property: JsonPropertyName("code")] int Code,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("failures")] FailureDto[] Failures);
}
