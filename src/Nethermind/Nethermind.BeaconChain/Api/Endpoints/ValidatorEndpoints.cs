// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.Api.Endpoints;

/// <summary>
/// The proposer and sync-committee duty routes, and what every validator-duty route shares. Each route is a thin handler over its duty's
/// API: it decodes the request, makes one call and encodes the result. <see cref="BeaconApiEndpoints"/> turns a <see cref="BeaconNodeApiException"/>
/// into its status, and every other <c>/eth/v1/validator/*</c> route answers through it as not supported.
/// </summary>
internal sealed class ValidatorEndpoints(IProposerApi proposerApi, ISyncCommitteeApi syncCommitteeApi)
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

    [HttpGet("/eth/v1/validator/{**path}")]
    [HttpPost("/eth/v1/validator/{**path}")]
    public static Task NotServed(HttpContext c) => Task.FromException(
        new BeaconNodeApiException(BeaconNodeApiError.NotSupported, $"{c.Request.Method} {c.Request.Path} is not served by this node yet."));

    /// <summary>Whether the <c>Eth-Consensus-Version</c> header names a fork whose bodies use the Electra containers.</summary>
    /// <returns>The error response when it does not.</returns>
    internal static IResult? RequireElectraBody(string? consensusVersion) => consensusVersion is "electra" or "fulu" or "gloas"
        ? null
        : Invalid($"The {ResponseEnvelope.ConsensusVersionHeader} header must name electra or a later fork.");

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

    private sealed record FailureDto(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("message")] string Message);

    private sealed record IndexedErrorDto(
        [property: JsonPropertyName("code")] int Code,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("failures")] FailureDto[] Failures);
}
