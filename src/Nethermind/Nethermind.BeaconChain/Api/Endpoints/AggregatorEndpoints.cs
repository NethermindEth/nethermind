// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.Api.Endpoints;

/// <summary>The aggregator duty routes, each a thin handler over <see cref="IAggregatorApi"/> as <see cref="ValidatorEndpoints"/> describes.</summary>
internal sealed class AggregatorEndpoints(IAggregatorApi aggregatorApi, BeaconChainSpec spec)
{
    [HttpPost("/eth/v1/validator/beacon_committee_subscriptions"), Negotiated]
    public async Task<IResult> SubscribeToBeaconCommittees([FromBody] BeaconCommitteeSubscriptionDto[] items, CancellationToken cancellationToken)
    {
        if (ConvertItems<BeaconCommitteeSubscriptionDto, BeaconCommitteeSubscription>(items, "Subscription", FromDto, out BeaconCommitteeSubscription[] subscriptions) is { } malformed) return malformed;
        await aggregatorApi.SubscribeToBeaconCommittees(subscriptions, cancellationToken);
        return Results.Ok();
    }

    /// <summary>beacon-APIs <c>getAggregatedAttestationV2</c>: the Electra <c>Attestation</c>, versioned by its slot's fork.</summary>
    [HttpGet("/eth/v2/validator/aggregate_attestation"), Negotiated(Ssz = true)]
    public async Task<IResult> AggregateAttestation([FromQuery(Name = "attestation_data_root")] string? root, [FromQuery(Name = "slot")] string? slot,
        [FromQuery(Name = "committee_index")] string? committeeIndex, CancellationToken cancellationToken)
    {
        if (root is null || !HexConvert.TryParseHash(root, out Hash256? parsedRoot) || !ValidatorEndpoints.TryParseUInt(slot, out ulong parsedSlot) || !ValidatorEndpoints.TryParseUInt(committeeIndex, out ulong parsedCommitteeIndex))
        {
            return ValidatorEndpoints.Invalid($"Invalid attestation data root '{root}', slot '{slot}' or committee index '{committeeIndex}'.");
        }

        Attestation aggregate = await aggregatorApi.GetAggregateAttestation(parsedSlot, parsedRoot!, parsedCommitteeIndex, cancellationToken);
        BeaconFork fork = spec.ForkAtEpoch(spec.GetEpoch(parsedSlot));
        return ApiResults.SszOrJson(
            ssz: () => ApiResults.Ssz(Attestation.Encode(aggregate)),
            json: () => ApiResults.Json(new VersionedDto<AttestationDto>(ResponseEnvelope.ForkName(fork), ToDto(aggregate)))).WithConsensusVersion(fork);
    }

    /// <summary>beacon-APIs <c>publishAggregateAndProofsV2</c>: from Electra the body is a list of Electra <c>SignedAggregateAndProof</c>.</summary>
    [HttpPost("/eth/v2/validator/aggregate_and_proofs"), Negotiated]
    public async Task<IResult> SubmitAggregateAndProofs([FromHeader(Name = ResponseEnvelope.ConsensusVersionHeader)] string? consensusVersion,
        [FromBody] SignedAggregateAndProofDto[] items, CancellationToken cancellationToken)
    {
        if (ValidatorEndpoints.RequireElectraBody(consensusVersion) is { } wrongFork) return wrongFork;
        return await ValidatorEndpoints.SubmitWellFormed(items, "Aggregate", FromDto, aggregatorApi.SubmitAggregateAndProofs, "Some aggregates were not published.", cancellationToken);
    }

    /// <summary>Converts each item of a JSON array.</summary>
    /// <returns>The error response naming the first item <paramref name="fromDto"/> refuses.</returns>
    private static IResult? ConvertItems<TDto, TItem>(TDto[] dtos, string itemName, Func<TDto?, TItem?> fromDto, out TItem[] items) where TItem : class
    {
        items = new TItem[dtos.Length];
        for (int i = 0; i < items.Length; i++)
        {
            if (fromDto(dtos[i]) is not { } item) return ValidatorEndpoints.Invalid($"{itemName} {i} is malformed.");
            items[i] = item;
        }

        return null;
    }

    private static BeaconCommitteeSubscription? FromDto(BeaconCommitteeSubscriptionDto? dto) =>
        dto is not null && ValidatorEndpoints.TryParseUInt(dto.ValidatorIndex, out ulong validatorIndex) && ValidatorEndpoints.TryParseUInt(dto.CommitteeIndex, out ulong committeeIndex)
            && ValidatorEndpoints.TryParseUInt(dto.CommitteesAtSlot, out ulong committeesAtSlot) && ValidatorEndpoints.TryParseUInt(dto.Slot, out ulong slot)
            ? new BeaconCommitteeSubscription(validatorIndex, committeeIndex, committeesAtSlot, slot, dto.IsAggregator)
            : null;

    private static SignedAggregateAndProof? FromDto(SignedAggregateAndProofDto? dto) =>
        dto?.Message is { } message && ValidatorEndpoints.TryParseUInt(message.AggregatorIndex, out ulong aggregatorIndex) && FromDto(message.Aggregate) is { } aggregate
            && HexConvert.TryParseSignature(message.SelectionProof, out BlsSignature selectionProof) && HexConvert.TryParseSignature(dto.Signature, out BlsSignature signature)
            ? new SignedAggregateAndProof
            {
                Message = new AggregateAndProof { AggregatorIndex = aggregatorIndex, Aggregate = aggregate, SelectionProof = selectionProof },
                Signature = signature,
            }
            : null;

    private static Attestation? FromDto(AttestationDto? dto) =>
        dto is not null && HexConvert.TryParseBitList(dto.AggregationBits, (int)Presets.MaxValidatorsPerSlot, out BitArray? aggregationBits) && ValidatorEndpoints.FromDto(dto.Data) is { } data
            && HexConvert.TryParseSignature(dto.Signature, out BlsSignature signature) && HexConvert.TryParseBitVector(dto.CommitteeBits, Presets.MaxCommitteesPerSlot, out BitArray? committeeBits)
            ? new Attestation { AggregationBits = aggregationBits, Data = data, Signature = signature, CommitteeBits = committeeBits }
            : null;

    private static AttestationDto ToDto(Attestation attestation) =>
        new(HexConvert.BitListToHex(attestation.AggregationBits!), ValidatorEndpoints.ToDto(attestation.Data!), attestation.Signature.ToString(), HexConvert.BitVectorToHex(attestation.CommitteeBits!));

    internal sealed record BeaconCommitteeSubscriptionDto(
        [property: JsonPropertyName("validator_index")] string ValidatorIndex,
        [property: JsonPropertyName("committee_index")] string CommitteeIndex,
        [property: JsonPropertyName("committees_at_slot")] string CommitteesAtSlot,
        [property: JsonPropertyName("slot")] string Slot,
        [property: JsonPropertyName("is_aggregator"), JsonRequired] bool IsAggregator);

    internal sealed record AttestationDto(
        [property: JsonPropertyName("aggregation_bits")] string AggregationBits,
        [property: JsonPropertyName("data")] ValidatorEndpoints.AttestationDataDto Data,
        [property: JsonPropertyName("signature")] string Signature,
        [property: JsonPropertyName("committee_bits")] string CommitteeBits);

    internal sealed record AggregateAndProofDto(
        [property: JsonPropertyName("aggregator_index")] string AggregatorIndex,
        [property: JsonPropertyName("aggregate")] AttestationDto Aggregate,
        [property: JsonPropertyName("selection_proof")] string SelectionProof);

    internal sealed record SignedAggregateAndProofDto(
        [property: JsonPropertyName("message")] AggregateAndProofDto Message,
        [property: JsonPropertyName("signature")] string Signature);

    private sealed record VersionedDto<TData>(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("data")] TData Data);
}
