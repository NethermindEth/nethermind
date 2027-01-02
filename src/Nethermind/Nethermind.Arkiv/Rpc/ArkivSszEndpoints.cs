// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nethermind.Api.Extensions;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin.SszRest.Handlers;

namespace Nethermind.Arkiv.Rpc;

/// <summary>
/// The Engine API's SSZ-REST endpoints (<c>/engine/v1/...</c>) on an Arkiv node, which builds no execution witness
/// (<see cref="ArkivWitnessRefusal"/>): <c>GET capabilities</c> lists no witness resource, and an authenticated,
/// negotiated <c>GET payloads/{payload_id}/witness</c> that reaches the handler is refused before the payload is looked
/// up, with the answer <c>POST payloads/witness</c> gives: HTTP 404, problem type
/// <c>/engine-api/errors/method-not-found</c>, and <see cref="ArkivWitnessRefusal.Message"/> as its detail. A request in
/// a wire fork the endpoint does not support can be refused earlier, with HTTP 400.
/// </summary>
/// <remarks>
/// Decorates each configurer of the JSON-RPC web host: after the decorated configurer runs, the whole collection it
/// added to is scanned, and any stock capabilities or witness-payload handler still in it is replaced by Arkiv's, which
/// takes its route (method, resource, version) from the handler it replaces; so a configurer that registers neither
/// still has one registered before it replaced. The capabilities are filtered in the document's top-level lists, of
/// names containing <c>witness</c> in any case. A node without the Arkiv plugin keeps the stock endpoints.
/// </remarks>
public sealed class ArkivSszEndpoints(IJsonRpcServiceConfigurer inner) : IJsonRpcServiceConfigurer
{
    public void Configure(IServiceCollection services)
    {
        inner.Configure(services);
        for (int i = 0; i < services.Count; i++)
        {
            ServiceDescriptor service = services[i];
            if (service.ServiceType != typeof(ISszEndpointHandler) || service.IsKeyedService) continue;
            if (service.ImplementationType == typeof(CapabilitiesSszHandler))
            {
                services[i] = ServiceDescriptor.Singleton<ISszEndpointHandler>(static provider =>
                    new WithoutWitnesses(ActivatorUtilities.CreateInstance<CapabilitiesSszHandler>(provider)));
            }
            else if (service.ImplementationType == typeof(GetPayloadWithWitnessSszHandler))
            {
                services[i] = ServiceDescriptor.Singleton<ISszEndpointHandler>(static provider =>
                    new WitnessRefused(ActivatorUtilities.CreateInstance<GetPayloadWithWitnessSszHandler>(provider)));
            }
        }
    }

    /// <summary>
    /// The stock capabilities document without the witness resources (<see cref="ArkivEngineCapabilities.IsWitness"/>)
    /// in any of its lists. It is built from the stock answer at the first request and kept.
    /// </summary>
    private sealed class WithoutWitnesses(ISszEndpointHandler stock) : ISszEndpointHandler
    {
        private byte[]? _document;

        public string HttpMethod => stock.HttpMethod;
        public string Resource => stock.Resource;
        public int? Version => stock.Version;
        public bool AcceptsPathExtra => stock.AcceptsPathExtra;
        public string ReportName => stock.ReportName;

        public async Task HandleAsync(HttpContext ctx, int version, ReadOnlyMemory<char> extra, ReadOnlySequence<byte> body)
        {
            byte[] document = _document ??= await Filter(version, extra, body);
            ctx.Response.ContentType = "application/json";
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentLength = document.Length;
            await ctx.Response.Body.WriteAsync(document, ctx.RequestAborted);
        }

        private async Task<byte[]> Filter(int version, ReadOnlyMemory<char> extra, ReadOnlySequence<byte> body)
        {
            DefaultHttpContext answer = new();
            using MemoryStream written = new();
            answer.Response.Body = written;
            await stock.HandleAsync(answer, version, extra, body);
            if (answer.Response.StatusCode != StatusCodes.Status200OK || JsonNode.Parse(written.ToArray()) is not JsonObject document)
                throw new InvalidOperationException("Arkiv: the SSZ-REST capabilities are not a JSON document");
            foreach (KeyValuePair<string, JsonNode?> entry in document)
            {
                if (entry.Value is not JsonArray list) continue;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i] is JsonValue value && value.TryGetValue(out string? name) && ArkivEngineCapabilities.IsWitness(name))
                        list.RemoveAt(i);
                }
            }
            return Encoding.UTF8.GetBytes(document.ToJsonString());
        }
    }

    /// <summary>A witness endpoint, on its stock route, refused with <see cref="ArkivWitnessRefusal.Message"/>.</summary>
    private sealed class WitnessRefused(ISszEndpointHandler stock) : ISszEndpointHandler
    {
        public string HttpMethod => stock.HttpMethod;
        public string Resource => stock.Resource;
        public int? Version => stock.Version;
        public bool AcceptsPathExtra => stock.AcceptsPathExtra;
        public string ReportName => stock.ReportName;

        public Task HandleAsync(HttpContext ctx, int version, ReadOnlyMemory<char> extra, ReadOnlySequence<byte> body) =>
            SszEndpointHandlerBase.WriteErrorAsync(ctx, StatusCodes.Status404NotFound, ArkivWitnessRefusal.Message, ErrorCodes.MethodNotFound);
    }
}
