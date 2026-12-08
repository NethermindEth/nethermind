// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using HealthChecks.UI.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Nethermind.Api;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Processing;
using Nethermind.Config;
using Nethermind.Core.Authentication;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.HealthChecks;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Hosting;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Runner.Monitoring;
using Nethermind.Serialization.Json;
using Nethermind.Sockets;
using Nethermind.Synchronization.Peers;
using Nethermind.TxPool;
using IBlockTree = Nethermind.Blockchain.IBlockTree;

namespace Nethermind.Runner.JsonRpc;

public class Startup : IStartup
{
    private const string ApplicationJsonContentType = "application/json";
    private static readonly StringValues JsonContentTypeHeader = new(ApplicationJsonContentType);

    // Rendered straight into the client-visible JSON-RPC error, so it must not carry transport-layer detail.
    private const string MalformedRequestBodyMessage = "Invalid request body.";

    // Kestrel's own 408 names MinRequestBodyDataRate. AddServerHeader is false for the same reason, so the server
    // stack must not be re-advertised through an error this endpoint serves unauthenticated.
    private const string RequestBodyTimeoutMessage = "Request body read timed out.";
    private const string UnsupportedContentEncodingMessage = "Unsupported request body content encoding. Supported: gzip, deflate, br.";
    private const string RequestDecompressionSizeLimitRequiredMessage = "Compressed request bodies require a configured size limit.";

    private IJsonRpcProcessor _jsonRpcProcessor = null!;
    private IJsonRpcService _jsonRpcService = null!;
    private IJsonRpcLocalStats _jsonRpcLocalStats = null!;
    private EthereumJsonSerializer _jsonSerializer = null!;
    private IJsonRpcConfig _jsonRpcConfig = null!;
    private RequestDelegate? _jsonRpcRequestPipeline;
    private MinDataRate? _minResponseDataRate;
    private IRpcAuthentication? _rpcAuthentication;
    private ILogger _logger = default;
    private static readonly TimeSpan MinResponseDataRateGracePeriod = TimeSpan.FromSeconds(10);
    private UnsentResponseCounter _unsentResponses = null!;
    private ClientAddressResolver _clientAddressResolver = null!;

    public Startup() { }

    internal Startup(
        IJsonRpcProcessor jsonRpcProcessor,
        IJsonRpcService jsonRpcService,
        IJsonRpcLocalStats jsonRpcLocalStats,
        EthereumJsonSerializer jsonSerializer,
        IJsonRpcConfig jsonRpcConfig,
        IRpcAuthentication? rpcAuthentication = null,
        ILogger logger = default
    )
    {
        _jsonRpcProcessor = jsonRpcProcessor;
        _jsonRpcService = jsonRpcService;
        _jsonRpcLocalStats = jsonRpcLocalStats;
        _jsonSerializer = jsonSerializer;
        _jsonRpcConfig = jsonRpcConfig;
        _minResponseDataRate = CreateMinResponseDataRate(jsonRpcConfig);
        _logger = logger;
        _rpcAuthentication = rpcAuthentication;
        _clientAddressResolver = CreateClientAddressResolver(jsonRpcConfig, logger);
        _unsentResponses = new UnsentResponseCounter(_clientAddressResolver);
    }

    IServiceProvider IStartup.ConfigureServices(IServiceCollection services) => Build(services);

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton<DataFeedFactory>(static provider => new DataFeedFactory(
            provider.GetRequiredService<ITxPool>(),
            provider.GetRequiredService<ISpecProvider>(),
            provider.GetRequiredService<IReceiptFinder>(),
            provider.GetRequiredService<IBlockTree>(),
            provider.GetRequiredService<ISyncPeerPool>(),
            provider.GetRequiredService<IMainProcessingContext>(),
            provider.GetService<ILogManager>() ?? NullLogManager.Instance));

        ServiceProvider sp = Build(services);
        IConfigProvider? configProvider = sp.GetService<IConfigProvider>() ?? throw new ApplicationException($"{nameof(IConfigProvider)} could not be resolved");
        IJsonRpcConfig jsonRpcConfig = configProvider.GetConfig<IJsonRpcConfig>();

        IJsonRpcUrlCollection? urlCollection = sp.GetService<IJsonRpcUrlCollection>();
        HashSet<int> engineApiPorts = urlCollection is null
            ? []
            : urlCollection.Values
                .Where(static u => u.IsAuthenticated)
                .Select(static u => u.Port)
                .ToHashSet();

        services.AddJsonRpcTransportMemoryPool();
        services.Configure<KestrelServerOptions>(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = jsonRpcConfig.MaxRequestBodySize;
            options.ConfigureHttpsDefaults(co => co.SslProtocols |= SslProtocols.Tls13);

            options.Limits.Http2.InitialConnectionWindowSize = (int)1.MiB;
            options.Limits.Http2.InitialStreamWindowSize = (int)1.MiB;

            options.ConfigureEndpointDefaults(listenOptions =>
            {
                int port = (listenOptions.EndPoint as IPEndPoint)?.Port ?? 0;
                if (engineApiPorts.Contains(port))
                {
                    // Keep HTTP/1.1 + HTTP/2 on the engine port: SSZ-REST uses HTTP/2, while legacy
                    // Engine API JSON-RPC still relies on HTTP/1.1 and shares the same listener.
                    listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                }
                else
                {
                    listenOptions.Protocols = HttpProtocols.Http1;
                    listenOptions.DisableAltSvcHeader = true;
                }
            });
        });
        Bootstrap.Instance.RegisterJsonRpcServices(services);

        if (jsonRpcConfig.RequestDecompressionEnabled)
        {
            AddJsonRpcRequestDecompression(services);
        }

        services.AddSingleton<MatcherPolicy, LocalPortMatcherPolicy>();

        services.AddCors(options => options.AddDefaultPolicy(CreateCorsPolicy(jsonRpcConfig)));

        services.AddResponseCompression(options =>
        {
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
            options.MimeTypes = ResponseCompressionDefaults.MimeTypes;
            options.EnableForHttps = true;
        });
    }

    internal static void AddJsonRpcRequestDecompression(IServiceCollection services) =>
        services.AddRequestDecompression(options =>
        {
            options.DecompressionProviders.Remove("zstd");
            options.DecompressionProviders["x-gzip"] = options.DecompressionProviders["gzip"];
        });

    private static ServiceProvider Build(IServiceCollection services) => services.BuildServiceProvider();

    internal static CorsPolicy CreateCorsPolicy(IJsonRpcConfig jsonRpcConfig) => new CorsPolicyBuilder()
        .AllowAnyMethod()
        .AllowAnyHeader()
        .WithOrigins(jsonRpcConfig.CorsOrigins)
        .Build();

    public void Configure(IApplicationBuilder app)
    {
        IServiceProvider services = app.ApplicationServices;
        Configure(
            app,
            services.GetRequiredService<IWebHostEnvironment>(),
            services.GetRequiredService<IJsonRpcProcessor>(),
            services.GetRequiredService<IJsonRpcService>(),
            services.GetRequiredService<IJsonRpcLocalStats>(),
            services.GetRequiredService<EthereumJsonSerializer>(),
            services.GetRequiredService<ApplicationLifetime>());
    }

    public void Configure(IApplicationBuilder app, IWebHostEnvironment env, IJsonRpcProcessor jsonRpcProcessor, IJsonRpcService jsonRpcService, IJsonRpcLocalStats jsonRpcLocalStats, EthereumJsonSerializer jsonSerializer, ApplicationLifetime lifetime)
    {

        EthereumJsonSerializer.WarmupSerializer(
            new JsonRpcSuccessResponse { Id = 0 },
            new JsonRpcErrorResponse { Id = 0, Error = new Error { Code = 0, Message = string.Empty } });

        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }

        IConfigProvider? configProvider = app.ApplicationServices.GetService<IConfigProvider>();
        IRpcAuthentication? rpcAuthentication = app.ApplicationServices.GetService<IRpcAuthentication>();

        if (configProvider is null)
        {
            throw new ApplicationException($"{nameof(IConfigProvider)} has not been loaded properly");
        }

        ILogManager? logManager = app.ApplicationServices.GetService<ILogManager>() ?? NullLogManager.Instance;
        ILogger logger = logManager.GetClassLogger<Startup>();
        IInitConfig initConfig = configProvider.GetConfig<IInitConfig>();
        IJsonRpcConfig jsonRpcConfig = configProvider.GetConfig<IJsonRpcConfig>();
        IJsonRpcUrlCollection jsonRpcUrlCollection = app.ApplicationServices.GetRequiredService<IJsonRpcUrlCollection>();
        IHealthChecksConfig healthChecksConfig = configProvider.GetConfig<IHealthChecksConfig>();

        _jsonRpcProcessor = jsonRpcProcessor;
        _jsonRpcService = jsonRpcService;
        _jsonRpcLocalStats = jsonRpcLocalStats;
        _jsonSerializer = jsonSerializer;
        _jsonRpcConfig = jsonRpcConfig;
        _minResponseDataRate = CreateMinResponseDataRate(jsonRpcConfig);
        _rpcAuthentication = rpcAuthentication;
        _logger = logger;
        _clientAddressResolver = CreateClientAddressResolver(jsonRpcConfig, logger);
        _unsentResponses = new UnsentResponseCounter(_clientAddressResolver);

        ConfigureRequestDecompression(app);

        TrustedCidr[] additionalTrustedNetworks = ParseTrustedNetworks(jsonRpcConfig.AdditionalTrustedNetworks, nameof(IJsonRpcConfig.AdditionalTrustedNetworks), logger);

        bool compressTrustedResponses = jsonRpcConfig.CompressTrustedResponses;

        // Trusted non-browser JSON-RPC HTTP POSTs dispatch directly, skipping routing,
        // CORS, compression, and WebSocket middleware. Authentication is still enforced
        // inside the handler for authenticated endpoints.
        app.Use((ctx, next) =>
        {
            if (!TryGetTrustedHttpJsonRpcUrl(ctx, jsonRpcUrlCollection, additionalTrustedNetworks, out JsonRpcUrl? jsonRpcUrl, compressTrustedResponses))
            {
                return next(ctx);
            }

            return ProcessJsonRpcRequestCoreAsync(ctx, jsonRpcUrl);
        });

        app.UseRouting();
        app.UseCors();

        app.UseWhen(
            ctx => ShouldCompressResponse(ctx, jsonRpcUrlCollection, compressTrustedResponses),
            builder => builder.UseResponseCompression());

        app.Use((ctx, next) => HandleJsonRpcHttpRequestAsync(ctx, next, jsonRpcUrlCollection));

        if (initConfig.WebSocketsEnabled)
        {
            UseJsonRpcWebSockets(app, jsonRpcConfig, jsonRpcUrlCollection, logger);
        }

        IReadOnlySet<int> healthPorts = jsonRpcUrlCollection.Values
            .Where(url => url.IsModuleEnabled(ModuleType.Health))
            .Select(url => url.Port)
            .ToHashSet();

        app.UseEndpoints(endpoints =>
        {
            if (healthChecksConfig.Enabled && healthPorts.Count > 0)
            {
                try
                {
                    endpoints.MapHealthChecks(healthChecksConfig.Slug, new HealthCheckOptions()
                    {
                        Predicate = _ => true,
                        ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
                    }).RequireLocalPort(healthPorts);
                }
                catch (Exception e)
                {
                    if (logger.IsError) logger.Error("Unable to initialize health checks. Check if you have Nethermind.HealthChecks.dll in your plugins folder.", e);
                }

                if (healthChecksConfig.UIEnabled && healthPorts.Contains(jsonRpcConfig.Port))
                {
                    try
                    {
                        endpoints.MapHealthChecksUI(setup => setup.AddCustomStylesheet(Path.Combine(AppDomain.CurrentDomain.BaseDirectory!, "nethermind.css")))
                            .RequireLocalPort(healthPorts);
                    }
                    catch (Exception e)
                    {
                        if (logger.IsError) logger.Error("Unable to initialize health checks UI. Check if you have Nethermind.HealthChecks.dll in your plugins folder.", e);
                    }
                }

                try
                {
                    endpoints.MapDataFeeds(lifetime).RequireLocalPort(healthPorts);
                }
                catch (Exception e)
                {
                    if (logger.IsError) logger.Error("Unable to initialize health check data feeds. Check if you have Nethermind.HealthChecks.dll in your plugins folder.", e);
                }
            }
        });

        if (healthChecksConfig.Enabled && healthPorts.Count > 0)
        {
            ManifestEmbeddedFileProvider fileProvider = new(typeof(Startup).Assembly, "wwwroot");

            app.UseWhen(
                ctx => healthPorts.Contains(ctx.Connection.LocalPort),
                builder =>
                {
                    builder.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
                    builder.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });
                });
        }
    }

    internal void ConfigureRequestDecompression(IApplicationBuilder app)
    {
        if (!_jsonRpcConfig.RequestDecompressionEnabled)
        {
            return;
        }

        IApplicationBuilder jsonRpcRequestPipeline = app.New();
        jsonRpcRequestPipeline.UseRequestDecompression();
        jsonRpcRequestPipeline.Run(ctx =>
        {
            JsonRpcRequestFeature request = ctx.Features.Get<JsonRpcRequestFeature>()
                ?? throw new InvalidOperationException("JSON-RPC request state was not initialized.");
            if (!StringValues.IsNullOrEmpty(ctx.Request.Headers.ContentEncoding))
            {
                return PushErrorResponseAsync(ctx, StatusCodes.Status415UnsupportedMediaType, ErrorCodes.InvalidRequest, UnsupportedContentEncodingMessage);
            }

            return ProcessJsonRpcRequestBodyAsync(ctx, request.JsonRpcUrl, request.StartTime, isDecompressed: true, isBrotli: request.IsBrotli);
        });
        _jsonRpcRequestPipeline = jsonRpcRequestPipeline.Build();
    }

    /// <summary>
    /// Serves WebSockets on the ports that enable them. Clients that send an <c>Origin</c> that
    /// <see cref="IJsonRpcConfig.CorsOrigins"/> does not allow are turned away before a socket is accepted.
    /// </summary>
    internal static void UseJsonRpcWebSockets(IApplicationBuilder app, IJsonRpcConfig jsonRpcConfig, IJsonRpcUrlCollection jsonRpcUrlCollection, ILogger logger)
    {
        CorsPolicy corsPolicy = CreateCorsPolicy(jsonRpcConfig);
        app.UseWebSockets(new WebSocketOptions());
        app.UseWhen(ctx =>
            ctx.WebSockets.IsWebSocketRequest &&
            jsonRpcUrlCollection.TryGetValue(ctx.Connection.LocalPort, out JsonRpcUrl jsonRpcUrl) &&
            jsonRpcUrl.RpcEndpoint.HasFlag(RpcEndpoint.Ws),
        builder =>
        {
            builder.UseWebSocketOriginFilter(corsPolicy, logger);
            builder.UseWebSocketsModules();
        });
    }

    private static bool IsLocalhost(IPAddress remoteIp)
        => IPAddress.IsLoopback(remoteIp);

    /// <summary>
    /// Skips response compression for localhost (low benefit, high allocation cost) unless
    /// <see cref="IJsonRpcConfig.CompressTrustedResponses"/> is set, and always for authenticated
    /// URLs such as the Engine API (latency-sensitive consensus path).
    /// </summary>
    internal static bool ShouldCompressResponse(HttpContext ctx, IJsonRpcUrlCollection jsonRpcUrlCollection, bool compressTrustedResponses) =>
        (compressTrustedResponses || !IsLocalhost(ctx.Connection.RemoteIpAddress!)) &&
        !(jsonRpcUrlCollection.TryGetValue(ctx.Connection.LocalPort, out JsonRpcUrl url) && url.IsAuthenticated);

    internal static bool TryGetTrustedHttpJsonRpcUrl(
        HttpContext ctx,
        IJsonRpcUrlCollection jsonRpcUrlCollection,
        TrustedCidr[] additionalTrustedNetworks,
        [NotNullWhen(true)] out JsonRpcUrl? jsonRpcUrl,
        bool compressTrustedResponses = false)
    {
        // Browser requests carry an Origin header and must take the regular pipeline
        // so the CORS middleware can emit Access-Control-Allow-Origin on the response.
        // So must a request whose response is to be compressed, as compression is middleware too.
        if (ctx.Request.Method == "POST" &&
            jsonRpcUrlCollection.TryGetValue(ctx.Connection.LocalPort, out jsonRpcUrl) &&
            jsonRpcUrl.RpcEndpoint.HasFlag(RpcEndpoint.Http) &&
            StringValues.IsNullOrEmpty(ctx.Request.Headers.Origin) &&
            IsTrustedSource(ctx.Connection.RemoteIpAddress, additionalTrustedNetworks) &&
            IsJsonContentType(ctx.Request.ContentType) &&
            !(compressTrustedResponses && !jsonRpcUrl.IsAuthenticated && AcceptsCompressedResponse(ctx.Request.Headers.AcceptEncoding)))
        {
            return true;
        }

        jsonRpcUrl = null;
        return false;
    }

    /// <summary>Whether <c>Accept-Encoding</c> allows a coding the response compression middleware provides.</summary>
    internal static bool AcceptsCompressedResponse(StringValues acceptEncoding)
    {
        if (StringValues.IsNullOrEmpty(acceptEncoding) ||
            !StringWithQualityHeaderValue.TryParseList(acceptEncoding, out IList<StringWithQualityHeaderValue>? codings))
        {
            return false;
        }

        foreach (StringWithQualityHeaderValue coding in codings)
        {
            if (coding.Quality is 0)
            {
                continue;
            }

            StringSegment value = coding.Value;
            if (value.Equals("gzip", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("br", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("*", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal Task HandleJsonRpcHttpRequestAsync(HttpContext ctx, RequestDelegate next, IJsonRpcUrlCollection jsonRpcUrlCollection)
    {
        if (ctx.GetEndpoint() is not null)
        {
            return next(ctx);
        }

        if (!IsJsonContentType(ctx.Request.ContentType))
        {
            return next(ctx);
        }

        string method = ctx.Request.Method;
        if (method is not "POST" and not "GET")
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return Task.CompletedTask;
        }

        if (!jsonRpcUrlCollection.TryGetValue(ctx.Connection.LocalPort, out JsonRpcUrl jsonRpcUrl) || !jsonRpcUrl.RpcEndpoint.HasFlag(RpcEndpoint.Http))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        if (method == "GET" && ctx.Request.Headers.Accept.Count > 0 &&
            !ctx.Request.Headers.Accept[0]!.Contains("text/html", StringComparison.Ordinal))
        {
            return ctx.Response.WriteAsync("Nethermind JSON RPC");
        }

        return ProcessJsonRpcRequestCoreAsync(ctx, jsonRpcUrl);
    }

    internal static bool IsJsonContentType(string? contentType) =>
        contentType is not null &&
        contentType.StartsWith(ApplicationJsonContentType, StringComparison.OrdinalIgnoreCase) &&
        (contentType.Length == ApplicationJsonContentType.Length ||
         contentType[ApplicationJsonContentType.Length] == ';');

    internal static bool IsTrustedSource(IPAddress? remoteIp, TrustedCidr[] additionalTrustedNetworks)
    {
        if (remoteIp is null) return false;
        if (IPAddress.IsLoopback(remoteIp)) return true;

        IPAddress ipv4 = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;
        if (ipv4.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (ipv4.TryWriteBytes(bytes, out _))
            {
                if (bytes[0] == 10) return true;
                if (bytes[0] == 172 && (bytes[1] & 0xF0) == 16) return true;
                if (bytes[0] == 192 && bytes[1] == 168) return true;
            }
        }

        for (int i = 0; i < additionalTrustedNetworks.Length; i++)
        {
            if (additionalTrustedNetworks[i].Contains(remoteIp)) return true;
        }

        return false;
    }

    internal static TrustedCidr[] ParseTrustedNetworks(string[]? cidrs, string configName, ILogger logger)
    {
        if (cidrs is null || cidrs.Length == 0) return [];

        List<TrustedCidr> parsed = [with(cidrs.Length)];
        foreach (string? cidr in cidrs)
        {
            if (string.IsNullOrWhiteSpace(cidr)) continue;
            if (TrustedCidr.TryParse(cidr, out TrustedCidr network))
            {
                parsed.Add(network);
            }
            else if (logger.IsWarn)
            {
                logger.Warn($"Ignoring invalid CIDR in {configName}: '{cidr}'");
            }
        }

        return parsed.ToArray();
    }

    private async Task PushErrorResponseAsync(HttpContext ctx, int statusCode, int errorCode, string message)
    {
        ctx.Response.Headers.ContentType = JsonContentTypeHeader;
        ctx.Response.StatusCode = statusCode;
        JsonRpcErrorResponse response = _jsonRpcService.GetErrorResponse(errorCode, message);
        await _jsonSerializer.SerializeAsync(ctx.Response.BodyWriter, response);
        await ctx.Response.CompleteAsync();
    }

    private void LimitUnauthenticatedResponse(HttpContext ctx)
    {
        if (ctx.Features.Get<IHttpMinResponseDataRateFeature>() is { } dataRate)
        {
            dataRate.MinDataRate = _minResponseDataRate;
        }
    }

    internal static ClientAddressResolver CreateClientAddressResolver(IJsonRpcConfig jsonRpcConfig, ILogger logger) =>
        new(ParseTrustedNetworks(jsonRpcConfig.TrustedProxyNetworks, nameof(IJsonRpcConfig.TrustedProxyNetworks), logger));

    private static MinDataRate? CreateMinResponseDataRate(IJsonRpcConfig jsonRpcConfig) =>
        jsonRpcConfig.MinResponseDataRate > 0 ? new MinDataRate(jsonRpcConfig.MinResponseDataRate, MinResponseDataRateGracePeriod) : null;

    internal async Task ProcessJsonRpcRequestCoreAsync(HttpContext ctx, JsonRpcUrl jsonRpcUrl)
    {
        long startTime = _jsonRpcLocalStats.IsEnabled ? Stopwatch.GetTimestamp() : 0;

        if (_jsonRpcProcessor.ProcessExit.IsCancellationRequested)
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        if (jsonRpcUrl.IsAuthenticated && !await _rpcAuthentication!.Authenticate(ctx.Request.Headers.Authorization))
        {
            await PushErrorResponseAsync(ctx, StatusCodes.Status401Unauthorized, ErrorCodes.InvalidRequest, "Authentication error");
            return;
        }

        if (jsonRpcUrl.MaxRequestBodySize is not null)
        {
            IHttpMaxRequestBodySizeFeature? maxRequestBodySizeFeature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (maxRequestBodySizeFeature is not null)
            {
                maxRequestBodySizeFeature.MaxRequestBodySize = jsonRpcUrl.MaxRequestBodySize;
            }
        }

        if (_jsonRpcRequestPipeline is not null)
        {
            StringValues contentEncoding = ctx.Request.Headers.ContentEncoding;
            if (contentEncoding.Count == 1)
            {
                ReadOnlySpan<char> originalContentEncoding = contentEncoding[0].AsSpan();
                ReadOnlySpan<char> trimmedContentEncoding = originalContentEncoding.Trim();
                if (trimmedContentEncoding.Length != originalContentEncoding.Length)
                {
                    string normalizedContentEncoding = trimmedContentEncoding.ToString();
                    ctx.Request.Headers.ContentEncoding = normalizedContentEncoding;
                    contentEncoding = normalizedContentEncoding;
                }
            }

            if (!IsIdentityContentEncoding(contentEncoding))
            {
                if (jsonRpcUrl.MaxRequestBodySize is null && _jsonRpcConfig.MaxRequestBodySize is null)
                {
                    await PushErrorResponseAsync(ctx, StatusCodes.Status415UnsupportedMediaType, ErrorCodes.InvalidRequest, RequestDecompressionSizeLimitRequiredMessage);
                    return;
                }

                JsonRpcRequestFeature request = new(jsonRpcUrl, startTime, IsBrotliContentEncoding(contentEncoding));
                ctx.Features.Set(request);
                try
                {
                    await _jsonRpcRequestPipeline(ctx);
                }
                finally
                {
                    ctx.Features.Set<JsonRpcRequestFeature>(null!);
                }

                return;
            }
        }

        await ProcessJsonRpcRequestBodyAsync(ctx, jsonRpcUrl, startTime, isDecompressed: false, isBrotli: false);
    }

    private async Task ProcessJsonRpcRequestBodyAsync(HttpContext ctx, JsonRpcUrl jsonRpcUrl, long startTime, bool isDecompressed, bool isBrotli)
    {
        long? contentLength = isDecompressed ? null : ctx.Request.ContentLength;
        long? effectiveMaxRequestBodySize = jsonRpcUrl.MaxRequestBodySize ?? _jsonRpcConfig.MaxRequestBodySize;
        JsonRpcRequestBody collectedBody = new();
        HttpJsonRpcResponseSink? responseSink = null;
        try
        {
            try
            {
                await collectedBody.ReadAsync(ctx, contentLength, effectiveMaxRequestBodySize, ctx.RequestAborted);
            }
            catch (Exception e) when (isDecompressed &&
                                      (e is InvalidDataException ||
                                       (e is InvalidOperationException && isBrotli)))
            {
                throw new Microsoft.AspNetCore.Http.BadHttpRequestException(MalformedRequestBodyMessage, StatusCodes.Status400BadRequest, e);
            }

            JsonRpcContext jsonRpcContext = new(RpcEndpoint.Http, url: jsonRpcUrl)
            {
                RemoteAddress = ctx.Connection.RemoteIpAddress,
                ClientResolver = _clientAddressResolver,
                ForwardedFor = ctx.Request.Headers["X-Forwarded-For"]
            };
            if (!jsonRpcUrl.IsAuthenticated) LimitUnauthenticatedResponse(ctx);
            responseSink = new HttpJsonRpcResponseSink(ctx, jsonRpcUrl, _jsonRpcConfig, _jsonRpcLocalStats, _logger, startTime, jsonRpcUrl.IsAuthenticated || _jsonRpcConfig.MaxUnsentResponsesSize <= 0 ? null : _unsentResponses);

            await _jsonRpcProcessor.ProcessAsync(
                collectedBody.Memory,
                jsonRpcContext,
                responseSink,
                new JsonRpcProcessingOptions(JsonRpcInputMode.SingleDocument),
                ctx.RequestAborted);
        }
        catch (OperationCanceledException e) when (ctx.RequestAborted.IsCancellationRequested && e.CancellationToken == ctx.RequestAborted)
        {
            // The client went away: nobody is left to read an answer, so discard what is buffered instead of finishing it.
            responseSink?.Abort(abortTransport: ctx.Response.HasStarted);
            if (_logger.IsDebug) _logger.Debug("JSON-RPC request aborted by the client.");
        }
        catch (Exception e) when (responseSink is { BytesWritten: > 0 })
        {
            bool responseStarted = ctx.Response.HasStarted;
            responseSink.Abort(abortTransport: responseStarted);
            if (!responseStarted || (e is not OperationCanceledException && e.InnerException is not OperationCanceledException)) throw;
            if (_logger.IsDebug) _logger.Debug("Aborted an incomplete JSON-RPC response after cancellation.");
        }
        catch (Exception e) when (e is OperationCanceledException || e.InnerException is OperationCanceledException)
        {
            JsonRpcErrorResponse error = _jsonRpcService.GetErrorResponse(ErrorCodes.Timeout, "Request was canceled due to enabled timeout.");
            responseSink ??= new HttpJsonRpcResponseSink(ctx, jsonRpcUrl, _jsonRpcConfig, _jsonRpcLocalStats, _logger, startTime);
            await responseSink.WriteSingleAsync(error, RpcReport.Error, ctx.RequestAborted);
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException e)
        {
            responseSink = null;
            if (_logger.IsDebug) LogBadRequest(_logger, e);
            ctx.Response.Headers.ContentType = JsonContentTypeHeader;
            ctx.Response.StatusCode = e.StatusCode;
            // Kestrel raises this for its own body-phase rejections too - a MinRequestBodyDataRate 408, a malformed
            // trailer - and those messages name the server stack or echo the caller's bytes. Only the size limit is
            // ours to disclose, so every other status answers with a message this repo authored.
            (int errorCode, string message) = e.StatusCode switch
            {
                // ThrowRequestBodyTooLarge below: the configured limit is exactly what the caller needs back.
                StatusCodes.Status413PayloadTooLarge => (ErrorCodes.LimitExceeded, e.Message),
                StatusCodes.Status408RequestTimeout => (ErrorCodes.InvalidRequest, RequestBodyTimeoutMessage),
                _ => (ErrorCodes.InvalidRequest, MalformedRequestBodyMessage),
            };
            JsonRpcErrorResponse errResp = _jsonRpcService.GetErrorResponse(errorCode, message);
            await _jsonSerializer.SerializeAsync(ctx.Response.BodyWriter, errResp);
            await ctx.Response.CompleteAsync();
        }
        finally
        {
            try
            {
                if (responseSink is not null)
                {
                    await responseSink.CompleteAsync(ctx.RequestAborted);
                }

                Interlocked.Add(ref Nethermind.JsonRpc.Metrics.JsonRpcBytesReceivedHttp, collectedBody.BytesRead);
            }
            finally
            {
                collectedBody.Dispose();
            }
        }
    }

    private static bool IsBrotliContentEncoding(StringValues contentEncoding) =>
        contentEncoding.Count == 1 && string.Equals(contentEncoding[0], "br", StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentityContentEncoding(StringValues contentEncoding) =>
        contentEncoding.Count == 0 ||
        (contentEncoding.Count == 1 &&
         (contentEncoding[0].AsSpan().Trim().IsEmpty ||
          contentEncoding[0].AsSpan().Trim().Equals("identity", StringComparison.OrdinalIgnoreCase)));

    private sealed class JsonRpcRequestFeature(JsonRpcUrl jsonRpcUrl, long startTime, bool isBrotli)
    {
        public JsonRpcUrl JsonRpcUrl { get; } = jsonRpcUrl;
        public long StartTime { get; } = startTime;
        public bool IsBrotli { get; } = isBrotli;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LogBadRequest(ILogger logger, Exception e) =>
        logger.Debug($"Couldn't read request.{Environment.NewLine}{e}");


}
