// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Nethermind.Core;

namespace Nethermind.Merge.Plugin.SszRest.Handlers;

/// <summary>SSZ-REST equivalent of <c>engine_newPayloadWithWitnessV6</c>, decoding the request in the shape of the
/// fork it names: the flat inclusion list, or the EIP-8369 separate inclusion lists and omission claims.</summary>
public sealed class NewPayloadWithWitnessV6SszHandler(IEngineRpcModule engineModule) : SszEndpointHandlerBase
{
    private readonly NewPayloadWithWitnessSszHandler<NewPayloadWithWitnessDescriptorV6, NewPayloadV6RequestWire> _inclusionList = new(engineModule);
    private readonly NewPayloadWithWitnessSszHandler<NewPayloadWithWitnessSeparateListsDescriptorV6, NewPayloadV6SeparateListsRequestWire> _separateInclusionLists = new(engineModule);

    public override string HttpMethod => "POST";
    public override string Resource => SszRestPaths.PayloadWithWitness;
    public override int? Version => EngineApiVersions.NewPayload.V6;

    public override Task HandleAsync(HttpContext ctx, int version, ReadOnlyMemory<char> extra, ReadOnlySequence<byte> body) =>
        SszRestPaths.UsesSeparateInclusionLists(GetRequestedFork(ctx))
            ? _separateInclusionLists.HandleAsync(ctx, version, extra, body)
            : _inclusionList.HandleAsync(ctx, version, extra, body);
}
