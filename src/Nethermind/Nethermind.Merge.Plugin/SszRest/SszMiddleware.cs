// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Nethermind.Config;
using Nethermind.Core.Authentication;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.SszRest.Handlers;

namespace Nethermind.Merge.Plugin.SszRest;

/// <summary>
/// ASP.NET Core middleware that routes binary SSZ-REST engine API calls to
/// the appropriate <see cref="ISszEndpointHandler"/>.
/// </summary>
public sealed class SszMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IJsonRpcUrlCollection _urlCollection;
    private readonly IRpcAuthentication _auth;
    private readonly IJsonRpcLocalStats _localStats;
    private readonly ILogger _logger;
    private readonly CancellationToken _processExitToken;
    private readonly ISpecProvider _specProvider;

    private const string EnginePrefix = SszRestPaths.BasePath;

    /// <summary>
    /// Request header that selects the fork (and thus the SSZ container shape) for fork-scoped
    /// endpoints, per execution-apis#793 (e.g. <c>Eth-Execution-Version: cancun</c>).
    /// </summary>
    public const string ForkHeaderName = "Eth-Execution-Version";

    /// <summary>
    /// <see cref="HttpContext.Items"/> key under which the resolved fork is stashed for fork-scoped
    /// endpoints, so handlers can read it back without re-parsing the request. A typo in a reader
    /// would silently disable fork filtering, hence the single shared constant.
    /// </summary>
    internal const string RouteForkItemKey = "SszRouteFork";

    /// <summary>
    /// Maximum allowed request body size in bytes (64 MiB).
    /// Mirrors the <c>payload.max_bytes</c> example value advertised in the Engine API
    /// SSZ-REST spec capabilities response (see https://github.com/ethereum/execution-apis/pull/793).
    /// </summary>
    public const int MaxBodySize = 0x4000000;

    private readonly FrozenDictionary<string, List<ISszEndpointHandler>> _postRoutes;
    private readonly FrozenDictionary<string, List<ISszEndpointHandler>> _getRoutes;
    private readonly FrozenDictionary<string, List<ISszEndpointHandler>>.AlternateLookup<ReadOnlySpan<char>> _postLookup;
    private readonly FrozenDictionary<string, List<ISszEndpointHandler>>.AlternateLookup<ReadOnlySpan<char>> _getLookup;

    // Verb-agnostic set of resources whose registered name spans several path segments ("payloads/witness",
    // "bodies/hash"). Used to decide whether a request path is a whole resource or a resource + path extra.
    private readonly FrozenSet<string> _multiSegmentResources;
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _multiSegmentLookup;

    // Resources carrying a path parameter between a fixed head and tail ("payloads/{payloadId}/witness").
    private readonly (string Head, string Tail, string Resource)[] _templatedResources;

    private enum SszRequestKind { NotEngine, EngineWrongMediaType, EngineOk }

    public SszMiddleware(
        RequestDelegate next,
        IJsonRpcUrlCollection urlCollection,
        IRpcAuthentication auth,
        ISpecProvider specProvider,
        IEnumerable<ISszEndpointHandler> handlers,
        IProcessExitSource processExitSource,
        IJsonRpcLocalStats localStats,
        ILogManager logManager)
    {
        _next = next;
        _urlCollection = urlCollection;
        _auth = auth;
        _specProvider = specProvider;
        _localStats = localStats;
        _logger = logManager.GetClassLogger<SszMiddleware>();
        _processExitToken = processExitSource.Token;
        (_postRoutes, _getRoutes) = BuildRoutes(handlers);
        _postLookup = _postRoutes.GetAlternateLookup<ReadOnlySpan<char>>();
        _getLookup = _getRoutes.GetAlternateLookup<ReadOnlySpan<char>>();

        HashSet<string> multiSegment = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (string resource in _postRoutes.Keys) if (resource.Contains('/')) multiSegment.Add(resource);
        foreach (string resource in _getRoutes.Keys) if (resource.Contains('/')) multiSegment.Add(resource);
        _multiSegmentResources = multiSegment.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _multiSegmentLookup = _multiSegmentResources.GetAlternateLookup<ReadOnlySpan<char>>();

        List<(string Head, string Tail, string Resource)> templated = [];
        foreach (string resource in multiSegment)
        {
            int open = resource.IndexOf("/{", StringComparison.Ordinal);
            int close = resource.IndexOf("}/", StringComparison.Ordinal);
            if (open > 0 && close > open) templated.Add((resource[..open], resource[(close + 2)..], resource));
        }
        _templatedResources = [.. templated];
    }

    private static (FrozenDictionary<string, List<ISszEndpointHandler>> post,
                    FrozenDictionary<string, List<ISszEndpointHandler>> get)
        BuildRoutes(IEnumerable<ISszEndpointHandler> handlers)
    {
        Dictionary<string, List<ISszEndpointHandler>> postDict = [];
        Dictionary<string, List<ISszEndpointHandler>> getDict = [];

        foreach (ISszEndpointHandler h in handlers)
        {
            Dictionary<string, List<ISszEndpointHandler>> dict =
                h.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase)
                    ? getDict
                    : postDict;

            if (!dict.TryGetValue(h.Resource, out List<ISszEndpointHandler>? list))
                dict[h.Resource] = list = [];

            list.Add(h);
        }

        FrozenDictionary<string, List<ISszEndpointHandler>> post = postDict.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        FrozenDictionary<string, List<ISszEndpointHandler>> get = getDict.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        return (post, get);
    }

    public Task InvokeAsync(HttpContext ctx)
    {
        SszRequestKind kind = ClassifySszRequest(ctx);

        if (kind == SszRequestKind.NotEngine)
            return _next(ctx);

        if (_processExitToken.IsCancellationRequested)
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        }

        if (!_urlCollection.TryGetValue(ctx.Connection.LocalPort, out JsonRpcUrl? url) || !url.IsAuthenticated || !url.RpcEndpoint.HasFlag(RpcEndpoint.Http))
        {
            return _next(ctx);
        }

        Interlocked.Increment(ref Metrics.SszRestRequestsTotal);

        if (kind == SszRequestKind.EngineWrongMediaType)
        {
            Interlocked.Increment(ref Metrics.SszRestRequestsClientErrorTotal);
            return SszEndpointHandlerBase.WriteErrorAsync(
                ctx,
                StatusCodes.Status415UnsupportedMediaType,
                "Engine API hot-path endpoints require Content-Type: application/octet-stream (POST) " +
                "or Accept: application/octet-stream (GET)",
                SszRestErrorCodes.UnsupportedMediaType);
        }

        return ProcessSszRequestAsync(ctx);
    }

    private async Task ProcessSszRequestAsync(HttpContext ctx)
    {
        string? fork = null;
        string? authHeader = ctx.Request.Headers.Authorization;
        if (authHeader is null || !await _auth.Authenticate(authHeader))
        {
            Interlocked.Increment(ref Metrics.SszRestRequestsClientErrorTotal);
            await SszEndpointHandlerBase.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized,
                "Authentication error");
        }
        else if (!TryRoute(ctx.Request.Path.Value ?? string.Empty, out int version,
                     out ReadOnlyMemory<char> pathSegment, out bool forkScoped))
        {
            Interlocked.Increment(ref Metrics.SszRestRequestsClientErrorTotal);
            await SszEndpointHandlerBase.WriteErrorAsync(ctx, StatusCodes.Status404NotFound,
                "Unknown SSZ endpoint", SszRestErrorCodes.MethodNotFound);
        }
        else if (forkScoped && !TryResolveFork(ctx, out fork, out Task? forkError))
        {
            Interlocked.Increment(ref Metrics.SszRestRequestsClientErrorTotal);
            await forkError!;
        }
        else if (!TryResolveHandler(ctx.Request.Method, pathSegment, version, fork, out ISszEndpointHandler? handler, out ReadOnlyMemory<char> extra, out bool endpointNotAvailableForFork))
        {
            Interlocked.Increment(ref Metrics.SszRestRequestsClientErrorTotal);
            if (endpointNotAvailableForFork)
            {
                await SszEndpointHandlerBase.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest,
                    $"Fork '{fork}' does not support {ctx.Request.Method} {EnginePrefix}{pathSegment.Span}",
                    MergeErrorCodes.UnsupportedFork);
            }
            else
            {
                await SszEndpointHandlerBase.WriteErrorAsync(ctx, StatusCodes.Status404NotFound,
                    $"Unknown method: {ctx.Request.Method} {EnginePrefix}{pathSegment.Span}",
                    SszRestErrorCodes.MethodNotFound);
            }
        }
        else
        {
            if (fork is not null)
            {
                ctx.Items[RouteForkItemKey] = fork;
            }

            if (_logger.IsTrace)
            {
                _logger.Trace(extra.IsEmpty
                    ? $"SSZ-REST {ctx.Request.Method} {EnginePrefix}{pathSegment.Span}"
                    : $"SSZ-REST {ctx.Request.Method} {EnginePrefix}{pathSegment.Span}/{extra.Span}");
            }

            await DispatchAsync(ctx, handler!, version, extra);
        }
    }

    /// <summary>Shared body-read + handler invocation + metrics + error mapping for the fork-routed endpoints.</summary>
    private async Task DispatchAsync(HttpContext ctx, ISszEndpointHandler handler, int version, ReadOnlyMemory<char> extra)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        PipeReader reader = ctx.Request.BodyReader;
        ReadOnlySequence<byte> body = default;
        bool bodyRead = false;
        bool success = false;
        try
        {
            body = await ReadBodyAsync(ctx, reader);
            bodyRead = true;
            Interlocked.Add(ref Metrics.SszRestRequestBytesTotal, body.Length);

            await handler.HandleAsync(ctx, version, extra, body);

            int status = ctx.Response.StatusCode;
            switch (status)
            {
                case >= 200 and < 300:
                    success = true;
                    Interlocked.Increment(ref Metrics.SszRestRequestsSuccessTotal);
                    break;
                case >= 400 and < 500:
                    Interlocked.Increment(ref Metrics.SszRestRequestsClientErrorTotal);
                    break;
                case >= 500:
                    Interlocked.Increment(ref Metrics.SszRestRequestsServerErrorTotal);
                    break;
            }
        }
        catch (InvalidOperationException ex) when (!bodyRead)
        {
            Interlocked.Increment(ref Metrics.SszRestRequestsClientErrorTotal);
            await SszEndpointHandlerBase.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, ex.Message);
        }
        catch (Exception ex) when (!bodyRead && (ex is IOException and not EndOfStreamException or OperationCanceledException || ctx.RequestAborted.IsCancellationRequested))
        {
            // The client sent a bad body or went away before sending all of it, e.g. on its own request timeout.
            // On a connection or HTTP/2 stream reset, Kestrel fails the read with a plain IOException before it cancels RequestAborted.
            Interlocked.Increment(ref Metrics.SszRestRequestsClientErrorTotal);
            if (_logger.IsDebug) _logger.Debug($"SSZ-REST request body not read at {ctx.Request.Path.Value}: {ex.Message}");
            if (!ctx.RequestAborted.IsCancellationRequested && ex is BadHttpRequestException or OperationCanceledException)
                await SszEndpointHandlerBase.WriteErrorAsync(ctx,
                    ex is BadHttpRequestException bad ? bad.StatusCode : StatusCodes.Status400BadRequest,
                    ex is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } ? ex.Message : "Request body could not be read");
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            // Malformed SSZ encoding is 400 with type=ssz-decode-error, no detail (execution-apis#793).
            Interlocked.Increment(ref Metrics.SszRestDecodeFailuresTotal);
            Interlocked.Increment(ref Metrics.SszRestRequestsClientErrorTotal);
            if (_logger.IsDebug) _logger.Debug($"SSZ-REST malformed body at {ctx.Request.Path.Value}: {ex.Message}");
            await SszEndpointHandlerBase.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest,
                string.Empty, SszRestErrorCodes.SszDecodeError);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // The client went away before it got the response, e.g. on its own request timeout.
            Interlocked.Increment(ref Metrics.SszRestRequestsClientErrorTotal);
            if (_logger.IsDebug) _logger.Debug($"SSZ-REST client disconnected before the response at {ctx.Request.Path.Value}");
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref Metrics.SszRestRequestsServerErrorTotal);
            if (_logger.IsError) _logger.Error($"SSZ-REST handler error for {ctx.Request.Path.Value}", ex);

            // If the inner code already aborted the request, writing a 500 would throw a duplicate OperationCanceledException.
            if (!ctx.RequestAborted.IsCancellationRequested)
                await SszEndpointHandlerBase.WriteErrorAsync(ctx, StatusCodes.Status500InternalServerError, "Internal server error");
        }
        finally
        {
            if (bodyRead) reader.AdvanceTo(body.End);
            // SSZ-REST times include writing the response to the socket, unlike JSON-RPC streamable results, which are timed
            // once buffered; the transport label keeps the two apart for large responses (getPayload, getBlobs).
            long handlingTimeMicroseconds = (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMicroseconds;
            _localStats.ReportCall(new RpcReport(handler.ReportName, handlingTimeMicroseconds, success, RpcTransport.SszRest),
                handlingTimeMicroseconds, ctx.Response.ContentLength);
        }
    }

    private static bool TryRoute(string path, out int version,
        out ReadOnlyMemory<char> pathSegment, out bool forkScoped)
    {
        version = 1;
        pathSegment = default;
        forkScoped = false;

        ReadOnlySpan<char> span = path.AsSpan();
        if (!span.StartsWith(EnginePrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
            return false;

        // Collapse a trailing slash so `/foo` and `/foo/` route identically; pathLen bounds every later slice so the slash never reaches `extra`.
        int pathLen = path.Length;
        bool hadTrailingSlash = pathLen > EnginePrefix.Length && path[pathLen - 1] == '/';
        if (hadTrailingSlash)
        {
            pathLen--;
            span = span[..pathLen];
        }

        int offset = EnginePrefix.Length;
        span = span[offset..];
        if (span.IsEmpty) return false;

        // The first path segment is the resource; its scoping decides how fork/version are found.
        int slash = span.IndexOf('/');
        ReadOnlySpan<char> resource = slash < 0 ? span : span[..slash];
        ReadOnlySpan<char> rest = slash < 0 ? default : span[(slash + 1)..];

        switch (SszRestPaths.GetScoping(resource))
        {
            case SszRestPaths.ResourceScoping.Unscoped:
                if (!rest.IsEmpty || hadTrailingSlash) return false;
                pathSegment = path.AsMemory(offset, pathLen - offset);
                return true;

            case SszRestPaths.ResourceScoping.PathVersioned:
                // Version travels in a trailing /v{N} segment (e.g. /blobs/v1); no fork header.
                if (rest.StartsWith("v", StringComparison.OrdinalIgnoreCase) && int.TryParse(rest[1..], out int parsed))
                {
                    version = parsed;
                    pathSegment = path.AsMemory(offset, resource.Length);
                    return true;
                }
                return false;

            default:
                // Fork-scoped: fork (and thus version) is resolved later from the Eth-Execution-Version header.
                forkScoped = true;
                pathSegment = path.AsMemory(offset, pathLen - offset);
                return true;
        }
    }

    /// <summary>
    /// Resolves the fork for a fork-scoped endpoint from the <see cref="ForkHeaderName"/> request
    /// header. Returns <c>false</c> and sets <paramref name="error"/> to a ready-to-await 400
    /// response when the header is missing or names a fork this EL does not support.
    /// </summary>
    private bool TryResolveFork(HttpContext ctx, out string? fork, out Task? error)
    {
        fork = null;
        error = null;

        StringValues headerValues = ctx.Request.Headers[ForkHeaderName];
        if (headerValues.Count > 1)
        {
            error = SszEndpointHandlerBase.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest,
                $"Request carries {headerValues.Count} '{ForkHeaderName}' headers, expected exactly one",
                SszRestErrorCodes.InvalidRequest);
            return false;
        }

        string? headerValue = headerValues.Count == 1 ? headerValues[0] : null;
        if (string.IsNullOrEmpty(headerValue))
        {
            error = SszEndpointHandlerBase.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest,
                $"Request must carry an '{ForkHeaderName}' header", MergeErrorCodes.UnsupportedFork);
            return false;
        }

        if (!SszRestPaths.SupportedForks.Contains(headerValue) &&
            (!SszRestPaths.IsBogotaFork(headerValue) ||
            !SszRestPaths.IsForkSupported(headerValue, _specProvider.GetFinalSpec())))
        {
            error = SszEndpointHandlerBase.WriteErrorAsync(
                ctx,
                StatusCodes.Status400BadRequest,
                $"Fork '{headerValue}' is not supported by this EL",
                MergeErrorCodes.UnsupportedFork);
            return false;
        }

        fork = headerValue;
        return true;
    }

    private bool TryResolveHandler(string method, ReadOnlyMemory<char> pathSegment, int version, string? fork,
        out ISszEndpointHandler? handler, out ReadOnlyMemory<char> extra, out bool endpointNotAvailableForFork)
    {
        handler = null;
        extra = default;
        endpointNotAvailableForFork = false;

        bool isPost = HttpMethods.IsPost(method);
        bool isGet = !isPost && HttpMethods.IsGet(method);
        if (!isPost && !isGet) return false;

        ReadOnlyMemory<char> resource = pathSegment;
        ReadOnlyMemory<char> extraMem = default;

        // Multi-segment resources ("payloads/witness", "bodies/hash") stay whole;
        // anything else splits into resource + path extra ("payloads/{id}")
        if (!_multiSegmentLookup.Contains(pathSegment.Span))
        {
            int firstSlash = pathSegment.Span.IndexOf('/');
            if (firstSlash > 0)
            {
                resource = pathSegment[..firstSlash];
                extraMem = pathSegment[(firstSlash + 1)..];

                // A templated resource ("payloads/{payloadId}/witness") passes its parameter on as the path extra.
                if (TryMatchTemplate(resource.Span, extraMem, out string? templated, out ReadOnlyMemory<char> parameter))
                {
                    resource = templated.AsMemory();
                    extraMem = parameter;
                }
            }
        }

        if (fork is not null)
        {
            IReleaseSpec? activeSpec = SszRestPaths.SupportedForks.Contains(fork)
                ? null
                : _specProvider.GetFinalSpec();
            int? mappedVersion = SszRestPaths.MapForkToVersion(fork, resource.Span, method, activeSpec, out bool recognizedResource);
            if (mappedVersion is null)
            {
                // Known endpoint the requested fork predates (e.g. paris + bodies) → let the caller
                // emit 400 unsupported-fork; a genuinely unknown resource stays 404 method-not-found.
                endpointNotAvailableForFork = recognizedResource;
                return false;
            }
            version = mappedVersion.Value;
        }

        FrozenDictionary<string, List<ISszEndpointHandler>>.AlternateLookup<ReadOnlySpan<char>>
            lookup = isPost ? _postLookup : _getLookup;

        if (lookup.TryGetValue(resource.Span, out List<ISszEndpointHandler>? exactList))
        {
            ISszEndpointHandler? fallback = null;
            foreach (ISszEndpointHandler candidate in exactList)
            {
                if (candidate.Version == version)
                {
                    if (!extraMem.IsEmpty && !candidate.AcceptsPathExtra)
                        return false;

                    handler = candidate;
                    extra = extraMem;
                    return true;
                }
                if (candidate.Version is null) fallback = candidate;
            }
            if (fallback is not null)
            {
                if (!extraMem.IsEmpty && !fallback.AcceptsPathExtra)
                    return false;

                handler = fallback;
                extra = extraMem;
                return true;
            }
        }

        return false;
    }

    /// <summary>Matches a <paramref name="head"/> and an <paramref name="extra"/> of <c>{parameter}/{tail}</c> against the templated resources.</summary>
    private bool TryMatchTemplate(ReadOnlySpan<char> head, ReadOnlyMemory<char> extra,
        [NotNullWhen(true)] out string? resource, out ReadOnlyMemory<char> parameter)
    {
        foreach ((string templateHead, string tail, string templated) in _templatedResources)
        {
            int tailStart = extra.Length - tail.Length;
            if (tailStart > 1
                && extra.Span[tailStart - 1] == '/'
                && head.Equals(templateHead, StringComparison.OrdinalIgnoreCase)
                && extra.Span[tailStart..].Equals(tail, StringComparison.OrdinalIgnoreCase))
            {
                resource = templated;
                parameter = extra[..(tailStart - 1)];
                return true;
            }
        }

        resource = null;
        parameter = default;
        return false;
    }

    private SszRequestKind ClassifySszRequest(HttpContext ctx)
    {
        string path = ctx.Request.Path.Value ?? string.Empty;

        if (!path.StartsWith("/engine/", StringComparison.OrdinalIgnoreCase))
            return SszRequestKind.NotEngine;

        ReadOnlySpan<char> span = path.AsSpan("/engine/".Length);
        int nextSlash = span.IndexOf('/');
        ReadOnlySpan<char> versionSegment = nextSlash < 0 ? span : span[..nextSlash];

        bool isVersioned = versionSegment.StartsWith("v", StringComparison.OrdinalIgnoreCase)
            && versionSegment.Length > 1
            && int.TryParse(versionSegment[1..], out _);

        if (!isVersioned)
            return SszRequestKind.NotEngine;

        bool isEnginePrefix = path.StartsWith(EnginePrefix, StringComparison.OrdinalIgnoreCase);

        switch (ctx.Request.Method)
        {
            case "POST":
                if (!isEnginePrefix) return SszRequestKind.EngineOk;
                return ctx.Request.ContentType?.Contains(
                    MediaTypeNames.Application.Octet, StringComparison.OrdinalIgnoreCase) == true
                    ? SszRequestKind.EngineOk
                    : SszRequestKind.EngineWrongMediaType;

            case "GET":
                if (!isEnginePrefix) return SszRequestKind.EngineOk;
                if (IsDiagnosticGetPath(path))
                    return SszRequestKind.EngineOk;

                return AcceptsOctetStream(ctx)
                    ? SszRequestKind.EngineOk
                    : SszRequestKind.EngineWrongMediaType;

            default:
                return SszRequestKind.NotEngine;
        }
    }

    /// <summary>Whether the request's <c>Accept</c> header allows an SSZ response body.</summary>
    /// <remarks>An absent header means any type is acceptable (RFC 9110 §12.5.1).</remarks>
    private static bool AcceptsOctetStream(HttpContext ctx)
    {
        bool anyValue = false;
        foreach (string? v in ctx.Request.Headers.Accept)
        {
            if (string.IsNullOrWhiteSpace(v)) continue;
            anyValue = true;

            foreach (Range r in v.AsSpan().Split(','))
            {
                ReadOnlySpan<char> range = v.AsSpan()[r].Trim();
                if (range.IsEmpty) continue;

                int semicolon = range.IndexOf(';');
                ReadOnlySpan<char> mediaType = (semicolon < 0 ? range : range[..semicolon]).TrimEnd();
                if (!mediaType.Equals(MediaTypeNames.Application.Octet, StringComparison.OrdinalIgnoreCase)
                    && !mediaType.Equals("application/*", StringComparison.OrdinalIgnoreCase)
                    && !mediaType.Equals("*/*", StringComparison.Ordinal))
                    continue;

                if (!IsRejectedByQualityValue(semicolon < 0 ? default : range[(semicolon + 1)..]))
                    return true;
            }
        }
        return !anyValue;
    }

    /// <summary>Whether <paramref name="parameters"/> carries <c>q=0</c>, which refuses the media range.</summary>
    private static bool IsRejectedByQualityValue(ReadOnlySpan<char> parameters)
    {
        foreach (Range r in parameters.Split(';'))
        {
            ReadOnlySpan<char> parameter = parameters[r].Trim();
            if (!parameter.StartsWith("q=", StringComparison.OrdinalIgnoreCase)) continue;

            return double.TryParse(parameter[2..], CultureInfo.InvariantCulture, out double quality) && quality <= 0d;
        }
        return false;
    }

    private static bool IsDiagnosticGetPath(string path)
    {
        ReadOnlySpan<char> span = path.AsSpan();
        const string capabilitiesPath = $"{EnginePrefix}{SszRestPaths.Capabilities}";
        const string identityPath = $"{EnginePrefix}{SszRestPaths.ClientVersion}";

        return span.Equals(capabilitiesPath.AsSpan(), StringComparison.OrdinalIgnoreCase)
            || (span.StartsWith(capabilitiesPath.AsSpan(), StringComparison.OrdinalIgnoreCase) && span.Length > capabilitiesPath.Length && span[capabilitiesPath.Length] == '/')
            || span.Equals(identityPath.AsSpan(), StringComparison.OrdinalIgnoreCase)
            || (span.StartsWith(identityPath.AsSpan(), StringComparison.OrdinalIgnoreCase) && span.Length > identityPath.Length && span[identityPath.Length] == '/');
    }

    /// <summary>
    /// Returns the request body as a <see cref="ReadOnlySequence{T}"/> over the PipeReader's pooled segments.
    /// The caller MUST call <see cref="PipeReader.AdvanceTo(SequencePosition)"/> once the wire object has been decoded.
    /// </summary>
    private static async Task<ReadOnlySequence<byte>> ReadBodyAsync(HttpContext ctx, PipeReader reader)
    {
        long? contentLength = ctx.Request.ContentLength;
        switch (contentLength)
        {
            case > MaxBodySize:
                throw new InvalidOperationException($"Request body too large: {contentLength} bytes exceeds limit of {MaxBodySize}");

            case > 0:
                {
                    int len = (int)contentLength;
                    ReadResult rr = await reader.ReadAtLeastAsync(len, ctx.RequestAborted);
                    if (rr.Buffer.Length < len)
                        throw new EndOfStreamException($"Expected {len} bytes but stream ended with {rr.Buffer.Length}");
                    // Slice to ContentLength: keep-alive can pack the next request's framing into the same buffer.
                    return rr.Buffer.Slice(0, len);
                }
        }

        // ContentLength unknown (chunked): drain without consuming so the final ReadResult holds the whole body.
        while (true)
        {
            ReadResult rr = await reader.ReadAsync(ctx.RequestAborted);
            switch (rr)
            {
                case { Buffer.Length: > MaxBodySize }:
                    throw new InvalidOperationException($"Request body too large: exceeds limit of {MaxBodySize}");

                case { IsCompleted: true }:
                    return rr.Buffer;

                default:
                    reader.AdvanceTo(rr.Buffer.Start, rr.Buffer.End);
                    break;
            }
        }
    }
}
