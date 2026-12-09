// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Api.Monitoring;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core.Authentication;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Threading;
using Nethermind.HealthChecks;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Hosting;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Runner.Ethereum;
using Nethermind.Runner.JsonRpc;
using Nethermind.Runner.Test.JsonRpc;
using Nethermind.Serialization.Json;
using Nethermind.Synchronization.Peers;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Ethereum;

public class JsonRpcRunnerTests
{
    private static readonly Func<string, CancellationToken, Task<IPAddress[]>> ResolveNodeLan = static (host, _) => host switch
    {
        "node.lan" => Task.FromResult<IPAddress[]>([IPAddress.Parse("10.0.8.103"), IPAddress.Parse("fd00::1"), IPAddress.Parse("10.0.8.103")]),
        _ => throw new AssertionException($"Unexpected lookup of '{host}'"),
    };

    [TestCase("127.0.0.1", "http://127.0.0.1:8545")]
    [TestCase("0.0.0.0", "http://0.0.0.0:8545")]
    [TestCase("[::1]", "http://[::1]:8545")]
    [TestCase("[::]", "http://[::]:8545")]
    [TestCase("localhost", "http://localhost:8545")]
    [TestCase("LOCALHOST", "http://LOCALHOST:8545")]
    [TestCase("*", "http://*:8545")]
    [TestCase("+", "http://+:8545")]
    public async Task ResolveAsync_keeps_hosts_Kestrel_binds_explicitly(string host, string expected) =>
        Assert.That(await JsonRpcListenUrls.ResolveAsync([CreateUrl(host, 8545)], ResolveNodeLan, CancellationToken.None), Is.EqualTo(new[] { expected }));

    [Test]
    public async Task ResolveAsync_binds_host_name_to_each_resolved_address() =>
        Assert.That(
            await JsonRpcListenUrls.ResolveAsync([CreateUrl("node.lan", 8545), CreateUrl("node.lan", 8551)], ResolveNodeLan, CancellationToken.None),
            Is.EqualTo(new[]
            {
                "http://10.0.8.103:8545",
                "http://[fd00::1]:8545",
                "http://10.0.8.103:8551",
                "http://[fd00::1]:8551",
            }));

    [Test]
    public void ResolveAsync_throws_when_host_name_cannot_be_resolved([Values] bool lookupThrows) =>
        Assert.That(
            () => JsonRpcListenUrls.ResolveAsync(
                [CreateUrl("node.lan", 8545)],
                lookupThrows ? static (_, _) => throw new SocketException((int)SocketError.HostNotFound) : static (_, _) => Task.FromResult<IPAddress[]>([]),
                CancellationToken.None),
            Throws.InvalidOperationException.With.Message.Contains("node.lan"));

    [Test]
    public void ResolveAsync_throws_when_host_name_resolves_to_unspecified_address([Values("0.0.0.0", "::", "::ffff:0.0.0.0")] string unspecified) =>
        Assert.That(
            () => JsonRpcListenUrls.ResolveAsync(
                [CreateUrl("node.lan", 8545)],
                (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("10.0.8.103"), IPAddress.Parse(unspecified)]),
                CancellationToken.None),
            Throws.InvalidOperationException.With.Message.Contains("unspecified"));

    [Test]
    public async Task ResolveAsync_passes_cancellation_to_lookup()
    {
        using CancellationTokenSource cts = new();
        TaskCompletionSource lookupStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string[]> lookup = JsonRpcListenUrls.ResolveAsync(
            [CreateUrl("node.lan", 8545)],
            async (_, token) =>
            {
                lookupStarted.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return [];
            },
            cts.Token);

        await lookupStarted.Task;
        cts.Cancel();

        Assert.That(() => lookup, Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task Start_returns_when_host_lookup_is_cancelled()
    {
        using CancellationTokenSource cts = new();
        cts.Cancel();
        JsonRpcUrlCollection urls = new(LimboLogs.Instance, new JsonRpcConfig { Enabled = true, Host = "node.lan" }, false);
        await using JsonRpcRunner runner = new(null!, urls, null!, null!, null!, LimboLogs.Instance, [], null!, null!, null!, null!, null!, null!);

        await runner.Start(cts.Token);
    }

    /// <summary>
    /// Runs the production host wiring: <see cref="JsonRpcRunner"/>'s WebHost signals shutdown through its own
    /// application lifetime, which the WebSocket pipeline has to observe to close open sockets.
    /// </summary>
    [Test]
    [NonParallelizable]
    public async Task Dispose_closes_open_WebSockets_with_going_away()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        int port = FreePort();
        JsonRpcConfig rpcConfig = new() { Enabled = true, Host = IPAddress.Loopback.ToString(), Port = port, WebSocketsPort = port };
        Bootstrap.Instance.JsonRpcService = Substitute.For<IJsonRpcService>();
        Bootstrap.Instance.LogManager = LimboLogs.Instance;
        Bootstrap.Instance.JsonSerializer = new EthereumJsonSerializer();
        Bootstrap.Instance.JsonRpcLocalStats = Substitute.For<IJsonRpcLocalStats>();
        Bootstrap.Instance.JsonRpcAuthentication = Substitute.For<IRpcAuthentication>();
        await using JsonRpcRunner runner = new(
            Substitute.For<IJsonRpcProcessor>(),
            new JsonRpcUrlCollection(LimboLogs.Instance, rpcConfig, includeWebSockets: true),
            StartupTests.JsonRpcWebSocketsManager(),
            new ConfigProvider(rpcConfig, new InitConfig { WebSocketsEnabled = true }, new HealthChecksConfig()),
            Substitute.For<IRpcAuthentication>(),
            LimboLogs.Instance,
            [],
            Substitute.For<ITxPool>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IReceiptFinder>(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISyncPeerPool>(),
            Substitute.For<IMainProcessingContext>());
        await runner.Start(deadline.Token);
        using ClientWebSocket client = new();
        await client.ConnectAsync(new Uri($"ws://{IPAddress.Loopback}:{port}"), deadline.Token);
        Task<WebSocketReceiveResult> received = client.ReceiveAsync(new byte[128], deadline.Token);

        Stopwatch stopwatch = Stopwatch.StartNew();
        ValueTask stopped = runner.DisposeAsync();
        WebSocketReceiveResult result = await received;
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, deadline.Token);
        await stopped;
        stopwatch.Stop();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Close));
            Assert.That(result.CloseStatus, Is.EqualTo(WebSocketCloseStatus.EndpointUnavailable));
            // Without the close, the host waits a minute for the open socket before aborting it.
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        }
    }

    /// <summary>The engine URLs are served by a server of their own; both servers must listen.</summary>
    [Test]
    [NonParallelizable]
    public async Task Start_listens_on_public_and_engine_ports()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        int port = FreePort();
        int enginePort = FreePort();
        string host = IPAddress.Loopback.ToString();
        JsonRpcConfig rpcConfig = new() { Enabled = true, Host = host, Port = port, EngineHost = host, EnginePort = enginePort };
        Bootstrap.Instance.JsonRpcService = Substitute.For<IJsonRpcService>();
        Bootstrap.Instance.LogManager = LimboLogs.Instance;
        Bootstrap.Instance.JsonSerializer = new EthereumJsonSerializer();
        Bootstrap.Instance.JsonRpcLocalStats = Substitute.For<IJsonRpcLocalStats>();
        Bootstrap.Instance.JsonRpcAuthentication = Substitute.For<IRpcAuthentication>();
        JsonRpcUrlCollection urls = new(LimboLogs.Instance, rpcConfig, includeWebSockets: false);
        ScopedConfigurer configurer = new();
        Assert.That(urls.Values.Count(static url => url.IsAuthenticated), Is.EqualTo(1), "the fixture must configure an engine URL");
        await using JsonRpcRunner runner = new(
            Substitute.For<IJsonRpcProcessor>(),
            urls,
            StartupTests.JsonRpcWebSocketsManager(),
            new ConfigProvider(rpcConfig, new InitConfig(), new HealthChecksConfig()),
            Substitute.For<IRpcAuthentication>(),
            LimboLogs.Instance,
            [configurer],
            Substitute.For<ITxPool>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IReceiptFinder>(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISyncPeerPool>(),
            Substitute.For<IMainProcessingContext>());

        await runner.Start(deadline.Token);

        foreach (int listening in new[] { port, enginePort })
        {
            using TcpClient client = new();
            Assert.That(async () => await client.ConnectAsync(IPAddress.Loopback, listening, deadline.Token), Throws.Nothing, $"port {listening}");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(configurer.UrlCollections, Has.Count.EqualTo(2));
            IJsonRpcUrlCollection publicUrls = configurer.UrlCollections.Single(static collection => collection.Values.All(static url => !url.IsAuthenticated));
            IJsonRpcUrlCollection engineUrls = configurer.UrlCollections.Single(static collection => collection.Values.All(static url => url.IsAuthenticated));
            Assert.That(publicUrls.Values.Select(static url => url.Port), Is.EqualTo(new[] { port }));
            Assert.That(engineUrls.Values.Select(static url => url.Port), Is.EqualTo(new[] { enginePort }));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Start_maps_health_ui_only_on_additional_health_listener()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        int primaryPort = FreePort();
        int healthPort = FreePort();
        string host = IPAddress.Loopback.ToString();
        JsonRpcConfig rpcConfig = new()
        {
            Enabled = true,
            Host = host,
            Port = primaryPort,
            EnabledModules = [ModuleType.Eth],
            AdditionalRpcUrls = [$"http://{host}:{healthPort}|http|health"]
        };
        HealthChecksConfig healthChecksConfig = new() { Enabled = true, UIEnabled = true, PollingInterval = 60 };
        INodeHealthService nodeHealthService = Substitute.For<INodeHealthService>();
        nodeHealthService.CheckHealth().Returns(new CheckHealthResult { Healthy = true, Errors = [], Messages = [] });
        Bootstrap.Instance.JsonRpcService = Substitute.For<IJsonRpcService>();
        Bootstrap.Instance.LogManager = LimboLogs.Instance;
        Bootstrap.Instance.JsonSerializer = new EthereumJsonSerializer();
        Bootstrap.Instance.JsonRpcLocalStats = Substitute.For<IJsonRpcLocalStats>();
        Bootstrap.Instance.JsonRpcAuthentication = Substitute.For<IRpcAuthentication>();
        HealthCheckJsonRpcConfigurer configurer = new(
            nodeHealthService,
            healthChecksConfig,
            Substitute.For<IIPResolver>(),
            new MetricsConfig(),
            rpcConfig,
            LimboLogs.Instance);
        string stylesheetPath = Path.Combine(AppContext.BaseDirectory, "nethermind.css");
        bool stylesheetCreated = !File.Exists(stylesheetPath);
        if (stylesheetCreated) File.WriteAllText(stylesheetPath, string.Empty);

        try
        {
            await using JsonRpcRunner runner = new(
                Substitute.For<IJsonRpcProcessor>(),
                new JsonRpcUrlCollection(LimboLogs.Instance, rpcConfig, includeWebSockets: false),
                StartupTests.JsonRpcWebSocketsManager(),
                new ConfigProvider(rpcConfig, new InitConfig(), healthChecksConfig),
                Substitute.For<IRpcAuthentication>(),
                LimboLogs.Instance,
                [configurer],
                Substitute.For<ITxPool>(),
                Substitute.For<ISpecProvider>(),
                Substitute.For<IReceiptFinder>(),
                Substitute.For<IBlockTree>(),
                Substitute.For<ISyncPeerPool>(),
                Substitute.For<IMainProcessingContext>());

            await runner.Start(deadline.Token);
            using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(10) };
            string healthApiResponse;
            do
            {
                using HttpResponseMessage healthApi = await client.GetAsync($"http://{host}:{healthPort}/healthchecks-api", deadline.Token);
                healthApiResponse = await healthApi.Content.ReadAsStringAsync(deadline.Token);
                if (healthApi.IsSuccessStatusCode && healthApiResponse.Contains("\"node-health\"", StringComparison.Ordinal)) break;
                await Task.Delay(TimeSpan.FromMilliseconds(50), deadline.Token);
            }
            while (true);

            nodeHealthService.Received().CheckHealth();
            using HttpResponseMessage extraResponse = await client.GetAsync($"http://{host}:{healthPort}/healthchecks-ui", deadline.Token);
            using HttpResponseMessage primaryResponse = await client.GetAsync($"http://{host}:{primaryPort}/healthchecks-ui", deadline.Token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(healthApiResponse, Does.Contain("\"node-health\""));
                Assert.That(extraResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(primaryResponse.StatusCode, Is.Not.EqualTo(HttpStatusCode.OK));
            }
        }
        finally
        {
            if (stylesheetCreated) File.Delete(stylesheetPath);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Dispose_starts_engine_shutdown_while_public_request_is_in_flight()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        int publicPort = FreePort();
        int enginePort = FreePort();
        string host = IPAddress.Loopback.ToString();
        JsonRpcConfig rpcConfig = new() { Enabled = true, Host = host, Port = publicPort, EngineHost = host, EnginePort = enginePort };
        Bootstrap.Instance.JsonRpcService = Substitute.For<IJsonRpcService>();
        Bootstrap.Instance.LogManager = LimboLogs.Instance;
        Bootstrap.Instance.JsonSerializer = new EthereumJsonSerializer();
        Bootstrap.Instance.JsonRpcLocalStats = Substitute.For<IJsonRpcLocalStats>();
        Bootstrap.Instance.JsonRpcAuthentication = Substitute.For<IRpcAuthentication>();
        TaskCompletionSource requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource engineStopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentShutdownConfigurer configurer = new(requestStarted, releaseRequest, engineStopping);
        await using JsonRpcRunner runner = new(
            Substitute.For<IJsonRpcProcessor>(),
            new JsonRpcUrlCollection(LimboLogs.Instance, rpcConfig, includeWebSockets: false),
            StartupTests.JsonRpcWebSocketsManager(),
            new ConfigProvider(rpcConfig, new InitConfig(), new HealthChecksConfig()),
            Substitute.For<IRpcAuthentication>(),
            LimboLogs.Instance,
            [configurer],
            Substitute.For<ITxPool>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IReceiptFinder>(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISyncPeerPool>(),
            Substitute.For<IMainProcessingContext>());

        await runner.Start(deadline.Token);
        using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(10) };
        Task<HttpResponseMessage> publicRequest = client.GetAsync(
            $"http://{host}:{publicPort}/hold",
            HttpCompletionOption.ResponseHeadersRead,
            deadline.Token);
        Task disposeTask = null;
        HttpResponseMessage publicResponse = null;
        try
        {
            await requestStarted.Task.WaitAsync(deadline.Token);
            disposeTask = runner.DisposeAsync().AsTask();
            await engineStopping.Task.WaitAsync(deadline.Token);

            Assert.That(publicRequest.IsCompleted, Is.False, "the public request must remain gated until shutdown has started on the engine host");

            releaseRequest.TrySetResult();
            publicResponse = await publicRequest.WaitAsync(deadline.Token);
            await disposeTask.WaitAsync(deadline.Token);
            Assert.That(publicResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        finally
        {
            releaseRequest.TrySetResult();
            disposeTask ??= runner.DisposeAsync().AsTask();
            try
            {
                publicResponse ??= await publicRequest.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                publicResponse?.Dispose();
                await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Dispose_returns_after_deadline_while_host_scope_cleanup_continues()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        ManualTimeProvider timeProvider = new();
        int port = FreePort();
        JsonRpcConfig rpcConfig = new() { Enabled = true, Host = IPAddress.Loopback.ToString(), Port = port };
        Bootstrap.Instance.JsonRpcService = Substitute.For<IJsonRpcService>();
        Bootstrap.Instance.LogManager = LimboLogs.Instance;
        Bootstrap.Instance.JsonSerializer = new EthereumJsonSerializer();
        Bootstrap.Instance.JsonRpcLocalStats = Substitute.For<IJsonRpcLocalStats>();
        Bootstrap.Instance.JsonRpcAuthentication = Substitute.For<IRpcAuthentication>();
        GatedHostedServiceConfigurer configurer = new();
        await using JsonRpcRunner runner = new(
            Substitute.For<IJsonRpcProcessor>(),
            new JsonRpcUrlCollection(LimboLogs.Instance, rpcConfig, includeWebSockets: false),
            StartupTests.JsonRpcWebSocketsManager(),
            new ConfigProvider(rpcConfig, new InitConfig(), new HealthChecksConfig()),
            Substitute.For<IRpcAuthentication>(),
            LimboLogs.Instance,
            [configurer],
            Substitute.For<ITxPool>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IReceiptFinder>(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISyncPeerPool>(),
            Substitute.For<IMainProcessingContext>())
        {
            DisposalTimeProvider = timeProvider
        };
        Task disposeTask = null;
        GatedHostedService hostedService = null;
        try
        {
            await runner.Start(deadline.Token);
            hostedService = await configurer.Created.Task.WaitAsync(deadline.Token);
            await hostedService.Started.Task.WaitAsync(deadline.Token);
            disposeTask = runner.DisposeAsync().AsTask();
            ScopeProbe scope = await hostedService.ScopeStarted.Task.WaitAsync(deadline.Token);
            await timeProvider.TimerCreated.WaitAsync(deadline.Token);

            Assert.That(timeProvider.DueTime, Is.EqualTo(TimeSpan.FromSeconds(75)));
            timeProvider.AdvanceAndFireTimer(TimeSpan.FromSeconds(75));
            await disposeTask.WaitAsync(deadline.Token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(scope.Disposed.Task.IsCompleted, Is.False);
                Assert.That(hostedService.Disposed.Task.IsCompleted, Is.False);
            }

            hostedService.Release.TrySetResult();
            await scope.Disposed.Task.WaitAsync(deadline.Token);
            await hostedService.Disposed.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            hostedService?.Release.TrySetResult();
            disposeTask ??= runner.DisposeAsync().AsTask();
            if (!disposeTask.IsCompleted)
            {
                await timeProvider.TimerCreated.WaitAsync(TimeSpan.FromSeconds(5));
                timeProvider.AdvanceAndFireTimer(TimeSpan.FromSeconds(75));
            }

            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Dispose_during_second_host_build_does_not_leave_unpublished_host_listening()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        int publicPort = FreePort();
        int enginePort;
        do
        {
            enginePort = FreePort();
        }
        while (enginePort == publicPort);
        string host = IPAddress.Loopback.ToString();
        JsonRpcConfig rpcConfig = new() { Enabled = true, Host = host, Port = publicPort, EngineHost = host, EnginePort = enginePort };
        Bootstrap.Instance.JsonRpcService = Substitute.For<IJsonRpcService>();
        Bootstrap.Instance.LogManager = LimboLogs.Instance;
        Bootstrap.Instance.JsonSerializer = new EthereumJsonSerializer();
        Bootstrap.Instance.JsonRpcLocalStats = Substitute.For<IJsonRpcLocalStats>();
        Bootstrap.Instance.JsonRpcAuthentication = Substitute.For<IRpcAuthentication>();
        TaskCompletionSource publicHostBuilt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource engineHostBuildStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseEngineHostBuild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GatedBuildConfigurer configurer = new(publicHostBuilt, engineHostBuildStarted, releaseEngineHostBuild);
        await using JsonRpcRunner runner = new(
            Substitute.For<IJsonRpcProcessor>(),
            new JsonRpcUrlCollection(LimboLogs.Instance, rpcConfig, includeWebSockets: false),
            StartupTests.JsonRpcWebSocketsManager(),
            new ConfigProvider(rpcConfig, new InitConfig(), new HealthChecksConfig()),
            Substitute.For<IRpcAuthentication>(),
            LimboLogs.Instance,
            [configurer],
            Substitute.For<ITxPool>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IReceiptFinder>(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISyncPeerPool>(),
            Substitute.For<IMainProcessingContext>());

        Task startTask = Task.Run(() => runner.Start(deadline.Token));
        try
        {
            await publicHostBuilt.Task.WaitAsync(deadline.Token);
            await engineHostBuildStarted.Task.WaitAsync(deadline.Token);
            await runner.DisposeAsync().AsTask().WaitAsync(deadline.Token);

            releaseEngineHostBuild.TrySetResult();
            await startTask.WaitAsync(deadline.Token);

            using TcpClient publicClient = new();
            using TcpClient engineClient = new();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(async () => await publicClient.ConnectAsync(IPAddress.Loopback, publicPort, deadline.Token), Throws.InstanceOf<SocketException>());
                Assert.That(async () => await engineClient.ConnectAsync(IPAddress.Loopback, enginePort, deadline.Token), Throws.InstanceOf<SocketException>());
            }
        }
        finally
        {
            releaseEngineHostBuild.TrySetResult();
            await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static JsonRpcUrl CreateUrl(string host, int port) =>
        new(Uri.UriSchemeHttp, host, port, RpcEndpoint.Http, false, ["eth"]);

    private sealed class ScopedConfigurer : IJsonRpcServiceConfigurer, IJsonRpcServiceConfigurerWithUrlCollection
    {
        public List<IJsonRpcUrlCollection> UrlCollections { get; } = [];

        public void Configure(IServiceCollection services) { }

        public void Configure(IServiceCollection services, IJsonRpcUrlCollection urlCollection) => UrlCollections.Add(urlCollection);
    }

    private sealed class GatedHostedServiceConfigurer : IJsonRpcServiceConfigurer
    {
        public TaskCompletionSource<GatedHostedService> Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Configure(IServiceCollection services)
        {
            services.AddScoped<ScopeProbe>();
            services.AddKeyedSingleton<IHostedService>(JsonRpcHosting.HostedServiceKey, (provider, _) =>
            {
                GatedHostedService hostedService = new(provider);
                Created.TrySetResult(hostedService);
                return hostedService;
            });
        }
    }

    private sealed class GatedHostedService(IServiceProvider serviceProvider) : IHostedService, IDisposable
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ScopeProbe> ScopeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            using IServiceScope scope = serviceProvider.GetRequiredService<IServiceScopeFactory>().CreateScope();
            ScopeProbe probe = scope.ServiceProvider.GetRequiredService<ScopeProbe>();
            ScopeStarted.TrySetResult(probe);
            await Release.Task;
        }

        public void Dispose() => Disposed.TrySetResult();
    }

    private sealed class GatedBuildConfigurer(
        TaskCompletionSource publicHostBuilt,
        TaskCompletionSource engineHostBuildStarted,
        TaskCompletionSource releaseEngineHostBuild) : IJsonRpcServiceConfigurer, IJsonRpcServiceConfigurerWithUrlCollection
    {
        public void Configure(IServiceCollection services) { }

        public void Configure(IServiceCollection services, IJsonRpcUrlCollection urlCollection)
        {
            if (urlCollection.Values.All(static url => !url.IsAuthenticated))
            {
                publicHostBuilt.TrySetResult();
                return;
            }

            engineHostBuildStarted.TrySetResult();
            releaseEngineHostBuild.Task.GetAwaiter().GetResult();
        }
    }

    private sealed class ScopeProbe : IDisposable
    {
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose() => Disposed.TrySetResult();
    }

    private sealed class ConcurrentShutdownConfigurer(
        TaskCompletionSource requestStarted,
        TaskCompletionSource releaseRequest,
        TaskCompletionSource engineStopping) : IJsonRpcServiceConfigurer, IJsonRpcServiceConfigurerWithUrlCollection
    {
        public void Configure(IServiceCollection services) { }

        public void Configure(IServiceCollection services, IJsonRpcUrlCollection urlCollection)
        {
            if (urlCollection.Values.All(static url => url.IsAuthenticated))
            {
                services.AddSingleton<IStartupFilter>(provider => new ApplicationStoppingFilter(
                    provider.GetRequiredService<IHostApplicationLifetime>(), engineStopping));
            }
            else
            {
                services.AddSingleton<IStartupFilter>(new BlockingRequestFilter(requestStarted, releaseRequest));
            }
        }
    }

    private sealed class BlockingRequestFilter(TaskCompletionSource requestStarted, TaskCompletionSource releaseRequest) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextRequest) =>
            {
                if (context.Request.Path.Value is not "/hold")
                {
                    await nextRequest();
                    return;
                }

                requestStarted.TrySetResult();
                await releaseRequest.Task;
                context.Response.StatusCode = (int)HttpStatusCode.OK;
            });
            next(app);
        };
    }

    private sealed class ApplicationStoppingFilter(IHostApplicationLifetime lifetime, TaskCompletionSource engineStopping) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            lifetime.ApplicationStopping.Register(() => engineStopping.TrySetResult());
            return next;
        }
    }
}
