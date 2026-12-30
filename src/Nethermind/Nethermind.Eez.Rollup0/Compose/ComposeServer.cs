// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nethermind.Api.Steps;
using Nethermind.Core.ServiceStopper;
using Nethermind.Init.Steps;
using ILogger = Nethermind.Logging.ILogger;
using ILogManager = Nethermind.Logging.ILogManager;

namespace Nethermind.Eez.Compose;

/// <summary>The sequencer's compose.v1 listener: HTTP/2, with mutual TLS when <see cref="ComposeTls"/> is set.</summary>
/// <remarks>The listener pings each connection every second, as upstream's does, so a composer that vanished is noticed.</remarks>
internal sealed class ComposeServer(IPEndPoint endpoint, ComposeTls? tls, ComposeService service, ILogManager logManager) : IStoppableService, IAsyncDisposable
{
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);

    private readonly ILogger _logger = logManager.GetClassLogger<ComposeServer>();
    private WebApplication? _app;

    public string Description => "EEZ compose.v1 listener";

    /// <summary>The address the listener is bound to, once started.</summary>
    public Uri? Address { get; private set; }

    public async Task Start(CancellationToken token)
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ApplicationName = "Nethermind.Eez.Rollup0" });
        builder.WebHost.UseKestrelCore();
        if (tls is not null) builder.WebHost.UseKestrelHttpsConfiguration();
        builder.Logging.ClearProviders();
        builder.Services.AddRoutingCore();
        builder.Services.AddSingleton<IHostLifetime, ComposeHostLifetime>();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.Http2.KeepAlivePingDelay = KeepAliveInterval;
            kestrel.Limits.Http2.KeepAlivePingTimeout = KeepAliveTimeout;
            kestrel.Listen(endpoint, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                if (tls is null) return;
                listen.UseHttps(https =>
                {
                    https.ServerCertificateChain = tls.Intermediates;
                    https.ServerCertificate = tls.Certificate;
                    https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                    https.ClientCertificateValidation = (certificate, chain, _) => tls.Trusts(certificate, chain, ComposeTls.ClientAuthentication);
                    https.HandshakeTimeout = HandshakeTimeout;
                });
            });
        });
        builder.Services.AddGrpc(grpc =>
        {
            grpc.MaxReceiveMessageSize = Wire.MaxMessageBytes;
            grpc.MaxSendMessageSize = Wire.MaxMessageBytes;
        });
        builder.Services.AddSingleton(service);

        WebApplication app = builder.Build();
        try
        {
            app.MapGrpcService<ComposeService>();
            await app.StartAsync(token);
            using IEnumerator<string> addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.GetEnumerator();
            if (!addresses.MoveNext()) throw new InvalidOperationException("The compose.v1 listener did not bind an address.");
            Address = new Uri(addresses.Current);
            _app = app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        if (_logger.IsInfo) _logger.Info($"Serving compose.v1 on {Address}{(tls is null ? " in plaintext" : " with mutual TLS")}.");
        if (tls is null && !IPAddress.IsLoopback(endpoint.Address) && _logger.IsWarn)
            _logger.Warn($"compose.v1 is served in plaintext beyond loopback on {endpoint}; any host that reaches it can compose blocks.");
    }

    public async Task StopAsync()
    {
        if (_app is { } app) await app.StopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is { } app) await app.DisposeAsync();
        tls?.Dispose();
    }

    private sealed class ComposeHostLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

/// <summary>Starts the compose.v1 listener before the driver produces the first block.</summary>
[RunnerStepDependencies(typeof(InitializeBlockchain), typeof(ReviewBlockTree))]
internal sealed class StartComposeServer(ComposeServer server) : IStep
{
    public bool MustInitialize => true;

    public Task Execute(CancellationToken cancellationToken) => server.Start(cancellationToken);
}
