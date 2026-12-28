// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Blockchain.Find;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Facade.Find;
using Nethermind.History;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Serialization.Json;

namespace Nethermind.PortfolioViewer.Plugin;

/// <summary>Hooks the portfolio viewer middleware into the JSON-RPC web host.</summary>
/// <remarks>
/// Services are registered in the web host's MS DI container (not Autofac) because
/// <see cref="IJsonRpcUrlCollection"/> only exists there; the Autofac dependencies are bridged in.
/// </remarks>
public sealed class PortfolioViewerConfigurer(
    IPortfolioViewerConfig config, IInitConfig initConfig, IBackgroundTaskScheduler scheduler,
    ILogFinder logFinder, IBlockFinder blockFinder, ISpecProvider specProvider, ILogManager logManager,
    IJsonRpcConfig jsonRpcConfig, IHistoryPruner? historyPruner = null) : IJsonRpcServiceConfigurer, IJsonRpcServiceConfigurerWithUrlCollection
{
    private readonly ILogger _logger = logManager.GetClassLogger<PortfolioViewerConfigurer>();
    private readonly IJsonRpcUrlCollection _allUrls = new JsonRpcUrlCollection(NullLogManager.Instance, jsonRpcConfig, initConfig.WebSocketsEnabled);
    private int _missingHttpWarningLogged;

    private bool HasUnauthenticatedHttpUrl => _allUrls.Values.Any(static url =>
        !url.IsAuthenticated && url.RpcEndpoint.HasFlag(RpcEndpoint.Http));

    public void Configure(IServiceCollection services) => ConfigureCore(services);

    public void Configure(IServiceCollection services, IJsonRpcUrlCollection urlCollection)
    {
        if (!urlCollection.Values.Any(static url => !url.IsAuthenticated && url.RpcEndpoint.HasFlag(RpcEndpoint.Http)))
        {
            if (!HasUnauthenticatedHttpUrl && _logger.IsWarn && Interlocked.Exchange(ref _missingHttpWarningLogged, 1) == 0)
                _logger.Warn("Portfolio Viewer is enabled but no unauthenticated HTTP JSON-RPC endpoint is configured; it will not be served.");

            return;
        }

        ConfigureCore(services);
    }

    private void ConfigureCore(IServiceCollection services)
    {
        DetectionCache cache = new(initConfig.BaseDbPath, logManager);
        services.AddSingleton(config);
        services.AddSingleton(logManager);
        // The host's URL collection holds only its own listeners; exclude every port of this node from sibling probes.
        services.AddSingleton<ISiblingNodeRegistry>(_ => new SiblingNodeRegistry(
            config, _allUrls, logManager));
        services.AddSingleton<IDetectionCache>(cache);
        services.AddSingleton<IPinnedCidStore>(new PinnedCidStore(initConfig.BaseDbPath, logManager));
        services.AddSingleton<IDetectionScanner>(new DetectionScanner(scheduler, logFinder, blockFinder, cache, logManager, specProvider.ChainId, historyPruner));
        services.AddTransient<IStartupFilter, PortfolioViewerStartupFilter>();
    }
}

internal sealed class PortfolioViewerStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
        app =>
        {
            app.UseMiddleware<PortfolioViewerMiddleware>();
            next(app);
        };
}

/// <summary>Serves the embedded portfolio viewer page and its detection/IPFS/sibling-proxy endpoints under
/// <c>/portfolio*</c>, so the multi-chain view works through a single JSON-RPC port.</summary>
public sealed class PortfolioViewerMiddleware(RequestDelegate next, IJsonRpcUrlCollection jsonRpcUrlCollection, ISiblingNodeRegistry siblings, IDetectionCache detection, IDetectionScanner scanner, IPinnedCidStore pins, IPortfolioViewerConfig config, ILogManager logManager)
{
    private readonly ILogger _logger = logManager.GetClassLogger<PortfolioViewerMiddleware>();
    private static readonly PathString NodesPath = new("/portfolio-nodes");
    private static readonly PathString ProxyPathPrefix = new("/portfolio-rpc");
    private static readonly PathString DetectProxyPathPrefix = new("/portfolio-detect-rpc");
    private static readonly PathString DetectPath = new("/portfolio-detect");
    private static readonly PathString IpfsPathPrefix = new("/portfolio-ipfs");
    private static readonly PathString PinPathPrefix = new("/portfolio-ipfs-pin");

    // Local Kubo gateway (art rendering) and RPC API (pin/add only). Opt-in from the UI after a privacy prompt.
    private const string IpfsGateway = "http://127.0.0.1:8080";
    private const string IpfsApi = "http://127.0.0.1:5001";
    private static readonly HttpClient IpfsClient = new() { Timeout = TimeSpan.FromSeconds(30) };
    // Bounded so an unresolvable CID doesn't hang the request; the UI retries, re-triggering the node's fetch.
    private static readonly TimeSpan IpfsGetTimeout = TimeSpan.FromSeconds(10);

    // Media types the gateway response may keep; anything else is served as an opaque download so a hostile
    // HTML/SVG/XML CID can't be treated as an active document under this origin. SVG is allowed but neutralised
    // by the CSP sandbox + nosniff set on every response (it renders in <img> but can't script).
    private static readonly HashSet<string> SafeIpfsMediaTypes =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "image/png", "image/jpeg", "image/gif", "image/webp", "image/avif", "image/apng", "image/bmp", "image/svg+xml",
        "video/mp4", "video/webm", "video/ogg", "audio/mpeg", "audio/ogg", "audio/wav", "audio/webm", "application/json",
    ];

    // Siblings receive these calls on loopback, where they can expose additional RPC modules.
    private static readonly HashSet<string> PortfolioRpcMethods =
    [
        with(StringComparer.Ordinal),
        "eth_blockNumber", "eth_call", "eth_chainId", "eth_getBalance",
        "eth_getBlockByNumber", "eth_getCode", "eth_getLogs", "eth_syncing",
    ];
    private static readonly JsonDocumentOptions ProxyJsonOptions = new() { AllowDuplicateProperties = false };

    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, TypeInfoResolver = PortfolioViewerJsonContext.Default };

    private static readonly ManifestEmbeddedFileProvider FileProvider =
        new(typeof(PortfolioViewerMiddleware).Assembly, "wwwroot");

    private static readonly Dictionary<PathString, (IFileInfo File, string ContentType)> Routes = new()
    {
        [new PathString("/portfolio")] = (FileProvider.GetFileInfo("portfolio.html"), "text/html; charset=utf-8"),
        [new PathString("/portfolio-sw.js")] = (FileProvider.GetFileInfo("portfolio-sw.js"), "text/javascript; charset=utf-8"),
        [new PathString("/portfolio.webmanifest")] = (FileProvider.GetFileInfo("portfolio.webmanifest"), "application/manifest+json"),
        [new PathString("/portfolio-icon.svg")] = (FileProvider.GetFileInfo("portfolio-icon.svg"), "image/svg+xml"),
    };

    public Task InvokeAsync(HttpContext context)
    {
        PathString path = context.Request.Path;
        bool isStaticFile = HttpMethods.IsGet(context.Request.Method) && Routes.ContainsKey(path);
        bool isNodesList = HttpMethods.IsGet(context.Request.Method) && path == NodesPath;
        bool isProxy = HttpMethods.IsPost(context.Request.Method) && path.StartsWithSegments(ProxyPathPrefix) && !path.StartsWithSegments(DetectProxyPathPrefix);
        bool isDetectProxy = HttpMethods.IsPost(context.Request.Method) && path.StartsWithSegments(DetectProxyPathPrefix);
        bool isDetectGet = HttpMethods.IsGet(context.Request.Method) && path == DetectPath;
        bool isDetectPost = HttpMethods.IsPost(context.Request.Method) && path == DetectPath;
        bool isDetectDelete = HttpMethods.IsDelete(context.Request.Method) && path == DetectPath;
        bool isPin = HttpMethods.IsPost(context.Request.Method) && path.StartsWithSegments(PinPathPrefix);
        bool isUnpinAll = HttpMethods.IsDelete(context.Request.Method) && path == PinPathPrefix; // disabling auto-pin
        bool isIpfs = HttpMethods.IsGet(context.Request.Method) && path.StartsWithSegments(IpfsPathPrefix);
        if (!isStaticFile && !isNodesList && !isProxy && !isDetectProxy && !isDetectGet && !isDetectPost && !isDetectDelete && !isIpfs && !isPin && !isUnpinAll)
        {
            return next(context);
        }

        // Not served on authenticated (Engine API) ports.
        if (!jsonRpcUrlCollection.TryGetValue(context.Connection.LocalPort, out JsonRpcUrl? url) || url.IsAuthenticated)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        if ((isIpfs || isPin || isUnpinAll) && !config.IpfsEnabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        // CSRF guard: reject state-changing requests carrying a foreign Origin (browsers attach Origin on any
        // cross-origin request, incl. CORS-simple POSTs), so a drive-by page can't enqueue scans or pin CIDs.
        bool isSideEffecting = isProxy || isDetectProxy || isDetectPost || isDetectDelete || isPin || isUnpinAll;
        if (isSideEffecting && IsCrossOrigin(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        if (isPin) return ServePinAsync(context);
        if (isUnpinAll) return ServeUnpinAllAsync(context);
        if (isIpfs) return ServeIpfsAsync(context);
        if (isNodesList) return ServeNodesAsync(context);
        if (isProxy) return ProxyAsync(context);
        if (isDetectProxy) return ProxyDetectAsync(context);
        if (isDetectGet) return ServeDetectGetAsync(context);
        if (isDetectPost) return ServeDetectPostAsync(context);
        if (isDetectDelete)
        {
            // with chainId+address: drop one account (per-account rescan); with no params: drop everything (diagnostic)
            string? delAddress = context.Request.Query["address"];
            if (!string.IsNullOrEmpty(delAddress) && long.TryParse(context.Request.Query["chainId"], out long delChainId))
                detection.Remove(delChainId, delAddress);
            else
                detection.Clear();
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }

        (IFileInfo file, string contentType) = Routes[path];
        if (!file.Exists)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        context.Response.ContentType = contentType;
        // force a fresh fetch each load, so a browser never runs a stale UI after a plugin upgrade
        context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        return context.Response.SendFileAsync(file);
    }

    // Absent Origin counts as same-origin; an unparseable "null" Origin counts as cross-origin.
    private static bool IsCrossOrigin(HttpContext context)
    {
        string? origin = context.Request.Headers.Origin;
        if (string.IsNullOrEmpty(origin)) return false;
        return !Uri.TryCreate(origin, UriKind.Absolute, out Uri? parsed) || parsed.Authority != context.Request.Host.Value;
    }

    // A browser tags any cross-site load (fetch, img, etc.) with Sec-Fetch-Site: cross-site, so this blocks a
    // foreign page from driving the local gateway while leaving same-origin loads and direct navigation alone.
    private static bool IsCrossSiteFetch(HttpContext context) =>
        string.Equals(context.Request.Headers["Sec-Fetch-Site"], "cross-site", StringComparison.Ordinal);

    // A CID (optionally with a subpath); rejects any '.'/'..' segment so it can't escape the '/ipfs/' URL prefix.
    private static bool IsSafeIpfsRef(string s)
    {
        if (s.Length is 0 or > 256) return false;
        int segmentStart = 0;
        for (int i = 0; i <= s.Length; i++)
        {
            if (i == s.Length || s[i] == '/')
            {
                int len = i - segmentStart;
                if (len == 1 && s[segmentStart] == '.') return false;
                if (len == 2 && s[segmentStart] == '.' && s[segmentStart + 1] == '.') return false;
                segmentStart = i + 1;
                continue;
            }
            char c = s[i];
            if (!char.IsLetterOrDigit(c) && c is not ('.' or '-' or '_')) return false;
        }
        return true;
    }

    private async Task ServeNodesAsync(HttpContext context)
    {
        IReadOnlyList<SiblingNode> nodes = await siblings.GetSiblingsAsync(context.RequestAborted);
        List<NodeInfo> payload = [with(nodes.Count)];
        foreach (SiblingNode node in nodes) payload.Add(new NodeInfo(node.Port, node.ChainId));
        context.Response.ContentType = "application/json";
        await TypeInfoJsonSerializer.SerializeAsync(context.Response.Body, payload, JsonOpts, context.RequestAborted);
    }

    // Forwards to the local IPFS gateway so the browser renders off-chain NFT art same-origin.
    private async Task ServeIpfsAsync(HttpContext context)
    {
        context.Request.Path.StartsWithSegments(IpfsPathPrefix, out PathString remaining);
        string rel = remaining.Value?.TrimStart('/') ?? string.Empty;
        if (!IsSafeIpfsRef(rel))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (IsCrossSiteFetch(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        cts.CancelAfter(IpfsGetTimeout);
        try
        {
            using HttpResponseMessage resp = await IpfsClient.GetAsync(
                $"{IpfsGateway}/ipfs/{rel}", HttpCompletionOption.ResponseHeadersRead, cts.Token);
            context.Response.StatusCode = (int)resp.StatusCode;
            // Serve gateway bytes as inert content: an HTML/SVG CID must not execute with same-origin access to
            // the viewer's storage/RPC. Block MIME sniffing, sandbox the response as a document, and only keep an
            // allowlisted media type — anything else becomes an opaque download.
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            string? mediaType = resp.Content.Headers.ContentType?.MediaType;
            context.Response.ContentType = mediaType is not null && SafeIpfsMediaTypes.Contains(mediaType)
                ? resp.Content.Headers.ContentType!.ToString()
                : "application/octet-stream";
            // IPFS is content-addressed, so a resolved response never changes — cache it permanently
            if (resp.IsSuccessStatusCode)
                context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            await resp.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException
                                  && !context.RequestAborted.IsCancellationRequested)
        {
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status502BadGateway;
        }
    }

    // Pins the CID on the user's own Kubo node (auto-pin viewed art). Only pin/add is ever issued — not a
    // general node-API proxy.
    private Task ServePinAsync(HttpContext context)
    {
        context.Request.Path.StartsWithSegments(PinPathPrefix, out PathString remaining);
        string cid = remaining.Value?.TrimStart('/') ?? string.Empty;
        if (!IsSafeIpfsRef(cid))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return Task.CompletedTask;
        }

        // Fire-and-forget: the pin must survive the browser navigating away, and it's best-effort, so ack now.
        _ = PinAsync(cid);
        context.Response.StatusCode = StatusCodes.Status202Accepted;
        return Task.CompletedTask;
    }

    private async Task PinAsync(string cid)
    {
        try
        {
            // pin/add succeeds even when the CID is already pinned, so it can't tell us whether we created the
            // pin. Skip anything already pinned (possibly by the operator) and record only pins we newly add, so
            // unpin-all never removes a pin the operator created independently.
            using (HttpResponseMessage ls = await IpfsClient.PostAsync($"{IpfsApi}/api/v0/pin/ls?arg={Uri.EscapeDataString(cid)}&type=recursive", content: null))
            {
                if (ls.IsSuccessStatusCode) return; // already pinned — leave ownership with whoever created it
            }
            using HttpResponseMessage resp = await IpfsClient.PostAsync($"{IpfsApi}/api/v0/pin/add?arg={Uri.EscapeDataString(cid)}", content: null);
            if (resp.IsSuccessStatusCode) pins.Add(cid);
        }
        // best-effort: no local Kubo RPC (5001), or the content couldn't be retrieved
        catch (OperationCanceledException) { }
        catch (HttpRequestException e)
        {
            if (_logger.IsDebug) _logger.Debug($"Could not pin {cid} on the local IPFS node: {e.Message}");
        }
    }

    // Unpins only the CIDs this plugin pinned (never the user's other pins) and reclaims the space. Issued when
    // the user turns auto-pin off.
    private Task ServeUnpinAllAsync(HttpContext context)
    {
        _ = UnpinAllAsync();
        context.Response.StatusCode = StatusCodes.Status202Accepted;
        return Task.CompletedTask;
    }

    private async Task UnpinAllAsync()
    {
        IReadOnlyCollection<string> ours = pins.Snapshot();
        if (ours.Count == 0) return;
        bool unpinnedAny = false;
        foreach (string cid in ours)
        {
            // drop each CID from the store only after its unpin succeeds, so a failure is retained for a later
            // retry and a pin added concurrently (after the snapshot) is never forgotten
            try
            {
                using HttpResponseMessage resp = await IpfsClient.PostAsync($"{IpfsApi}/api/v0/pin/rm?arg={Uri.EscapeDataString(cid)}", content: null);
                if (resp.IsSuccessStatusCode) { pins.Remove(cid); unpinnedAny = true; }
            }
            // best-effort per pin: no local Kubo RPC (5001), or already unpinned
            catch (OperationCanceledException) { }
            catch (HttpRequestException e)
            {
                if (_logger.IsDebug) _logger.Debug($"Could not unpin {cid} on the local IPFS node: {e.Message}");
            }
        }
        if (!unpinnedAny) return;
        try { using HttpResponseMessage _ = await IpfsClient.PostAsync($"{IpfsApi}/api/v0/repo/gc", content: null); }
        catch (OperationCanceledException) { }
        catch (HttpRequestException e)
        {
            if (_logger.IsDebug) _logger.Debug($"Could not garbage-collect the local IPFS node: {e.Message}");
        }
    }

    private const int MaxProxyBodyBytes = 1024 * 1024;

    private static async Task<bool> ReadProxyBodyAsync(HttpContext context, MemoryStream body)
    {
        if (context.Request.ContentLength <= MaxProxyBodyBytes || context.Request.ContentLength is null)
        {
            const int bufferSize = 16 * 1024;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            try
            {
                while (true)
                {
                    int remaining = MaxProxyBodyBytes - (int)body.Length;
                    int read = await context.Request.Body.ReadAsync(
                        buffer.AsMemory(0, Math.Min(bufferSize, remaining + 1)), context.RequestAborted);
                    if (read == 0)
                    {
                        body.Position = 0;
                        return true;
                    }

                    if (read > remaining) break;
                    body.Write(buffer.AsSpan(0, read));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        return false;
    }

    private async Task ProxyAsync(HttpContext context)
    {
        context.Request.Path.StartsWithSegments(ProxyPathPrefix, out PathString remaining);
        if (!int.TryParse(remaining.Value?.TrimStart('/'), out int port) || !siblings.IsKnownSibling(port))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using MemoryStream body = new();
        if (!await ReadProxyBodyAsync(context, body)) return;
        if (!AllowsPortfolioRequest(body.GetBuffer().AsMemory(0, checked((int)body.Length))))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        context.Response.ContentType = "application/json";
        await siblings.ProxyAsync(port, body, context.Response.Body, context.RequestAborted);
    }

    private static bool AllowsPortfolioRequest(ReadOnlyMemory<byte> body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body, ProxyJsonOptions);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array) return IsPortfolioCall(root);
            if (root.GetArrayLength() == 0) return false;
            foreach (JsonElement request in root.EnumerateArray())
            {
                if (!IsPortfolioCall(request)) return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsPortfolioCall(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object) return false;

        bool allowedMethod = false;
        foreach (JsonProperty property in request.EnumerateObject())
        {
            if (!string.Equals(property.Name, "method", StringComparison.OrdinalIgnoreCase)) continue;
            if (!property.NameEquals("method")
                || property.Value.ValueKind != JsonValueKind.String
                || !PortfolioRpcMethods.Contains(property.Value.GetString()!))
            {
                return false;
            }

            allowedMethod = true;
        }

        return allowedMethod;
    }

    private async Task ProxyDetectAsync(HttpContext context)
    {
        context.Request.Path.StartsWithSegments(DetectProxyPathPrefix, out PathString remaining);
        if (!int.TryParse(remaining.Value?.TrimStart('/'), out int port) || !siblings.IsKnownSibling(port))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using MemoryStream requestBody = new();
        if (!await ReadProxyBodyAsync(context, requestBody)) return;

        DetectPost? request;
        try
        {
            request = await TypeInfoJsonSerializer.DeserializeAsync<DetectPost>(requestBody, JsonOpts, context.RequestAborted);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is null || !Address.TryParse(request.Address, out _))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // A sibling without the portfolio plugin can dispatch a JSON-RPC request on this path.
        using MemoryStream body = new(TypeInfoJsonSerializer.SerializeToUtf8Bytes(request, JsonOpts));
        context.Response.ContentType = "application/json";
        await siblings.ProxyDetectAsync(port, body, context.Response.Body, context.RequestAborted);
    }

    private async Task ServeDetectGetAsync(HttpContext context)
    {
        long chainId = long.TryParse(context.Request.Query["chainId"], out long parsed) ? parsed : 0;
        string address = context.Request.Query["address"].ToString();
        DetectionEntry? entry = string.IsNullOrEmpty(address) ? null : detection.Get(chainId, address);
        context.Response.ContentType = "application/json";
        await TypeInfoJsonSerializer.SerializeAsync(context.Response.Body, entry, JsonOpts, context.RequestAborted);
    }

    private async Task ServeDetectPostAsync(HttpContext context)
    {
        DetectPost? post = await TypeInfoJsonSerializer.DeserializeAsync<DetectPost>(context.Request.BodyReader, JsonOpts, context.RequestAborted);
        if (post is null || !Address.TryParse(post.Address, out Address? account) || account is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        scanner.RequestScan(post.ChainId, account);
        context.Response.ContentType = "application/json";
        await TypeInfoJsonSerializer.SerializeAsync(context.Response.Body, detection.Get(post.ChainId, post.Address), JsonOpts, context.RequestAborted);
    }

    internal sealed record DetectPost(long ChainId, string Address);

    internal readonly record struct NodeInfo(int Port, string ChainId);
}
