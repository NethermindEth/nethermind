// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System;
using System.Buffers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin.Data;

namespace Nethermind.Merge.Plugin.SszRest.Handlers;

/// <summary>SSZ-REST equivalent of <c>engine_forkchoiceUpdatedV5</c>.</summary>
/// <remarks>Dedicated rather than a <see cref="ForkchoiceUpdatedSszHandler{TVersion,TWire}"/> descriptor
/// because V5 alone returns <see cref="ForkchoiceUpdatedV2Result"/>.</remarks>
public sealed class ForkchoiceUpdatedV5SszHandler(IEngineRpcModule engineModule, ISpecProvider specProvider) : SszEndpointHandlerBase
{
    public override string HttpMethod => "POST";
    public override string Resource => SszRestPaths.Forkchoice;
    public override int? Version => EngineApiVersions.Fcu.V5;

    public override async Task HandleAsync(HttpContext ctx, int version, ReadOnlyMemory<char> extra, ReadOnlySequence<byte> body)
    {
        if (SszRestPaths.UsesSeparateInclusionLists(GetRequestedFork(ctx)))
        {
            ForkchoiceUpdatedV5SeparateListsRequestWire.Decode(body, out ForkchoiceUpdatedV5SeparateListsRequestWire separate);
            await HandleAsync(ctx, separate.ForkchoiceState, separate.PayloadAttributes, separate.CustodyColumns, SszCodec.PayloadAttributesFromWire);
            return;
        }

        ForkchoiceUpdatedV5RequestWire.Decode(body, out ForkchoiceUpdatedV5RequestWire wire);
        await HandleAsync(ctx, wire.ForkchoiceState, wire.PayloadAttributes, wire.CustodyColumns, SszCodec.PayloadAttributesFromWire);
    }

    private async Task HandleAsync<TAttributes>(HttpContext ctx, ForkchoiceStateWire forkchoiceState, TAttributes[]? payloadAttributes,
        SszCustodyColumns[]? custodyColumns, Func<TAttributes, PayloadAttributes> fromWire)
        where TAttributes : struct, ISszPayloadAttributesWire
    {
        if (GetForkMismatchMessage(ctx, ForkchoiceUpdatedHelpers.FirstTimestamp(payloadAttributes)) is { } mismatch)
        {
            await WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, mismatch, MergeErrorCodes.UnsupportedFork);
            return;
        }

        ForkchoiceStateV1 state = SszCodec.ForkchoiceStateV1FromWire(forkchoiceState);
        PayloadAttributes? attrs = payloadAttributes is { Length: > 0 } a ? fromWire(a[0]) : null;
        BitArray? custody = custodyColumns is { Length: > 0 } c ? c[0].Bits : null;

        ResultWrapper<ForkchoiceUpdatedV2Result> result = await engineModule.engine_forkchoiceUpdatedV5(state, attrs, custody);
        await WriteSszResultAsync(ctx, result, SszCodec.EncodeForkchoiceUpdatedResponseV2);
    }

    // Mirrors ForkchoiceUpdatedSszHandler's fork check (that handler is generic over V1-returning descriptors).
    private string? GetForkMismatchMessage(HttpContext ctx, ulong? timestamp)
    {
        if (!timestamp.HasValue || GetRequestedFork(ctx) is not { } requestedFork)
            return null;

        IReleaseSpec payloadSpec = specProvider.GetSpec(ForkActivation.TimestampOnly(timestamp.Value));
        string payloadForkSegment = SszRestPaths.GetEngineApiForkName(payloadSpec);
        return string.Equals(payloadForkSegment, requestedFork, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"Eth-Execution-Version fork '{requestedFork}' does not match the fork for timestamp {timestamp.Value}";
    }
}
