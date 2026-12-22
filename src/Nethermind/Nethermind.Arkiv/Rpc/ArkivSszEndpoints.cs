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

/// <summary>Takes the witness resources out of the SSZ-REST capabilities document and refuses the witness payload endpoint (<see cref="ArkivWitnessRefusal"/>).</summary>
/// <remarks>Arkiv's handlers replace the stock ones after the decorated configurer has run and keep their routes (method, resource, version).</remarks>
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

    /// <summary>The stock capabilities document without the witness resources, built at the first request and kept.</summary>
    private sealed class WithoutWitnesses(ISszEndpointHandler stock) : ISszEndpointHandler
    {
        private byte[]? _document;

        public string HttpMethod => stock.HttpMethod;
        public string Resource => stock.Resource;
        public int? Version => stock.Version;
        public bool AcceptsPathExtra => stock.AcceptsPathExtra;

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

    private sealed class WitnessRefused(ISszEndpointHandler stock) : ISszEndpointHandler
    {
        public string HttpMethod => stock.HttpMethod;
        public string Resource => stock.Resource;
        public int? Version => stock.Version;
        public bool AcceptsPathExtra => stock.AcceptsPathExtra;

        public Task HandleAsync(HttpContext ctx, int version, ReadOnlyMemory<char> extra, ReadOnlySequence<byte> body) =>
            SszEndpointHandlerBase.WriteErrorAsync(ctx, StatusCodes.Status404NotFound, ArkivWitnessRefusal.Message, ErrorCodes.MethodNotFound);
    }
}
