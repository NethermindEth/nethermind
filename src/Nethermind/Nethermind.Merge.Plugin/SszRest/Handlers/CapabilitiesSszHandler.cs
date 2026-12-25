// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Forks = Nethermind.Specs.Forks;

namespace Nethermind.Merge.Plugin.SszRest.Handlers;

/// <summary>
/// Handles <c>GET /engine/v1/capabilities</c>, the HTTP/REST equivalent of
/// <c>engine_exchangeCapabilities</c>.
/// </summary>
/// <remarks>
/// <c>supported_forks</c> lists the SSZ schemas available for the active chain. A chain that explicitly
/// enables EIP-7805 additionally advertises the <c>bogota</c> schema. Callers select a schema on
/// fork-scoped requests with <c>Eth-Execution-Version</c>.
/// </remarks>
public sealed class CapabilitiesSszHandler(ISpecProvider specProvider) : SszEndpointHandlerBase
{
    private static readonly byte[] _standardResponseBody = BuildBody(Forks.Bogota.Instance);
    private static readonly byte[] _focilResponseBody = BuildBody(Forks.Eip7805Prototype.Instance);

    public override string HttpMethod => "GET";
    public override string Resource => SszRestPaths.Capabilities;
    public override int? Version => null;
    public override string ReportName => nameof(IEngineRpcModule.engine_exchangeCapabilities);

    public override Task HandleAsync(HttpContext ctx, int version, ReadOnlyMemory<char> extra, ReadOnlySequence<byte> body)
    {
        ctx.Response.ContentType = "application/json";
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        byte[] responseBody = SszRestPaths.IsForkSupported(nameof(Forks.Bogota), specProvider.GetFinalSpec())
            ? _focilResponseBody
            : _standardResponseBody;
        ctx.Response.ContentLength = responseBody.Length;
        return ctx.Response.Body.WriteAsync(responseBody, 0, responseBody.Length, ctx.RequestAborted);
    }

    private static byte[] BuildBody(IReleaseSpec spec)
    {
        string supportedForksJson = JsonSerializer.Serialize(SszRestPaths.GetSupportedForks(spec), SszRestJsonContext.Default.IEnumerableString);
        string forkScopedEndpointsJson = JsonSerializer.Serialize(ForkScopedEndpointNames(spec), SszRestJsonContext.Default.IEnumerableString);
        string blobVersionsJson = JsonSerializer.Serialize(BlobVersionNames(), SszRestJsonContext.Default.IEnumerableString);

        return Encoding.UTF8.GetBytes(
            $"{{\"supported_forks\":{supportedForksJson}," +
            $"\"fork_scoped_endpoints\":{forkScopedEndpointsJson}," +
            $"\"independently_versioned\":{{\"{SszRestPaths.Blobs}\":{blobVersionsJson}}}," +
            $"\"unscoped_endpoints\":[\"{SszRestPaths.Capabilities}\",\"{SszRestPaths.ClientVersion}\"]," +
            $"\"limits\":{{" +
            $"\"bodies.max_count\":{SszRestLimits.MaxBodiesRequest}," +
            $"\"blobs.max_versioned_hashes\":{SszRestLimits.MaxBlobsRequest}," +
            $"\"payload.max_bytes\":{SszMiddleware.MaxBodySize}}}}}");
    }

    // The spec advertises POST bodies/hash and GET bodies together as one "bodies" family.
    private static IEnumerable<string> ForkScopedEndpointNames(IReleaseSpec spec)
    {
        List<string> names = [];
        HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];

        foreach ((string HttpMethod, string Resource) endpoint in SszRestPaths.ForkScopedEndpoints)
        {
            if (endpoint.Resource.Equals(
                    SszRestPaths.InclusionList,
                    StringComparison.OrdinalIgnoreCase) &&
                !SszRestPaths.IsForkSupported(nameof(Forks.Bogota), spec))
            {
                continue;
            }

            string name =
                endpoint.Resource.Equals(SszRestPaths.PayloadBodiesByHash, StringComparison.OrdinalIgnoreCase) ||
                endpoint.Resource.Equals(SszRestPaths.PayloadBodiesByRange, StringComparison.OrdinalIgnoreCase)
                    ? SszRestPaths.PayloadBodiesByRange
                    : endpoint.Resource;

            if (seen.Add(name))
            {
                names.Add(name);
            }
        }

        return names;
    }

    private static IEnumerable<string> BlobVersionNames() =>
        Enumerable.Range(EngineApiVersions.GetBlobs.V1, EngineApiVersions.GetBlobs.Latest - EngineApiVersions.GetBlobs.V1 + 1).Select(static version => $"v{version}");
}
