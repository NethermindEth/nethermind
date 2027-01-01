// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Api.Endpoints;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.BeaconChain.ValidatorApi.PtcDuties;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;
using Nethermind.Config;
using Nethermind.Logging;
using ILogger = Nethermind.Logging.ILogger;

namespace Nethermind.BeaconChain.Api;

/// <summary>
/// Owns the Beacon API's own Kestrel instance: a separate listener from the Engine/JSON-RPC host,
/// with no JWT authentication and no trusted-port middleware, started and stopped with the plugin's
/// lifetime and cancelled from the process exit token.
/// </summary>
public sealed class BeaconApiHost(
    IBeaconApiConfig apiConfig,
    BeaconChainSpec spec,
    ConfigSpecOverrides configSpecOverrides,
    IBeaconChainStatusSource statusSource,
    SlotClock slotClock,
    BeaconChainStore store,
    LocalMetadataSource metadataSource,
    IEngineDriver engine,
    IProcessExitSource processExitSource,
    ILogManager logManager,
    IAttesterApi attesterApi,
    IAggregatorApi aggregatorApi,
    IProposerApi proposerApi,
    IGloasProposerApi gloasProposerApi,
    ISyncCommitteeApi syncCommitteeApi,
    IPtcApi ptcApi,
    CommitteeCacheLru committees,
    BeaconP2P? p2p = null,
    BeaconPeerManager? peerManager = null,
    BeaconDiscovery? discovery = null,
    ForkChoiceSnapshotHolder? forkChoiceSnapshots = null,
    HeadSnapshotHolder? headSnapshots = null,
    DataColumnSidecarPool? columnPool = null,
    BeaconChainService? driver = null) : IAsyncDisposable
{
    private readonly ILogger _logger = logManager.GetClassLogger<BeaconApiHost>();
    private WebApplication? _app;
    private StateRequestLimiter? _stateLimiter;
    private int _port;
    private CancellationTokenRegistration _exitRegistration;
    private CancellationTokenRegistration _driverRegistration;
    private int _disposed;

    /// <summary>The port actually bound; differs from <see cref="IBeaconApiConfig.Port"/> only when
    /// that config requested an ephemeral port (0), as tests do.</summary>
    public int Port => Volatile.Read(ref _port);

    public async Task StartAsync(CancellationToken token)
    {
        StateRequestLimiter stateLimiter = _stateLimiter = new StateRequestLimiter(apiConfig);
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelCore().UseUrls($"http://{apiConfig.Host}:{apiConfig.Port}");
        builder.Services.AddRoutingCore();
        BeaconApiEndpoints.AddServices(builder.Services, spec, configSpecOverrides, statusSource, slotClock, store, metadataSource, engine, logManager, attesterApi, aggregatorApi, proposerApi, gloasProposerApi, syncCommitteeApi, ptcApi, committees, p2p, peerManager, discovery, forkChoiceSnapshots, headSnapshots, columnPool);

        WebApplication app = builder.Build();
        if (IsLoopbackHost(apiConfig.Host))
            app.Use(ValidateLoopbackRequest);
        app.Use(stateLimiter.InvokeAsync);
        BeaconApiEndpoints.UseMiddleware(app, logManager);
        MapRoutes(app);

        await app.StartAsync(token);
        int port = new Uri(app.Urls.First()).Port;
        // Publish the port before the app: a thread that observes _app via the volatile read below
        // must also see the already-final Port.
        Volatile.Write(ref _port, port);
        Volatile.Write(ref _app, app);

        // The API must not outlive the node: stop it the moment the process starts exiting, rather
        // than waiting for whatever step in the shutdown sequence eventually disposes the plugin.
        // The registration is disposed in DisposeAsync so a later exit never re-enters a disposed host.
        _exitRegistration = processExitSource.Token.Register(static state => _ = ((BeaconApiHost)state!).StopAsync(), this);
        _driverRegistration = driver?.Stopping.Register(static state => _ = ((BeaconApiHost)state!).StopAsync(), this) ?? default;

        if (_logger.IsInfo) _logger.Info($"Beacon API listening on http://{apiConfig.Host}:{port}");
    }

    /// <summary>Maps the routes every endpoint service declares; they depend on what <see cref="BeaconApiEndpoints.AddServices"/> registers.</summary>
    internal static void MapRoutes(WebApplication app)
    {
        app.MapService(typeof(NodeEndpoints));
        app.MapService(typeof(ConfigEndpoints));
        app.MapService(typeof(BeaconEndpoints));
        app.MapService(typeof(BlobsEndpoint));
        app.MapService(typeof(BeaconStatesEndpoints));
        app.MapService(typeof(DebugEndpoints));
        app.MapService(typeof(ValidatorEndpoints));
        app.MapService(typeof(AttesterEndpoints));
        app.MapService(typeof(AggregatorEndpoints));
        app.MapService(typeof(PtcEndpoints));
        app.MapService(typeof(GloasProposerEndpoints));
        app.MapService(typeof(EventsEndpoint));

        app.MapFallback(c => ApiErrors.Write(c, StatusCodes.Status404NotFound, "Unknown endpoint", c.RequestAborted));
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address) && IPAddress.IsLoopback(address));

    private static Task ValidateLoopbackRequest(HttpContext context, RequestDelegate next)
    {
        if (!IsLoopbackHost(context.Request.Host.Host))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return Task.CompletedTask;
        }

        string origin = context.Request.Headers.Origin.ToString();
        string fetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if ((origin.Length > 0 && !origin.Equals($"{context.Request.Scheme}://{context.Request.Host}", StringComparison.OrdinalIgnoreCase)) ||
            (fetchSite.Length > 0 && fetchSite is not "same-origin" and not "none"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        return next(context);
    }

    public async Task StopAsync()
    {
        WebApplication? app = Volatile.Read(ref _app);
        if (app is not null)
        {
            try
            {
                using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
                await app.StopAsync(deadline.Token);
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error("Error stopping the Beacon API host.", e);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _exitRegistration.DisposeAsync();
        await _driverRegistration.DisposeAsync();
        await StopAsync();

        WebApplication? app = Volatile.Read(ref _app);
        if (app is not null)
        {
            await app.DisposeAsync();
        }

        _stateLimiter?.Dispose();
    }
}
