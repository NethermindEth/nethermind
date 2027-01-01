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
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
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
        await using JsonRpcRunner runner = CreateRunner(rpcConfig, [], webSocketsEnabled: true);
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
        (int port, int enginePort) = FreePortPair();
        string host = IPAddress.Loopback.ToString();
        JsonRpcConfig rpcConfig = new() { Enabled = true, Host = host, Port = port, EngineHost = host, EnginePort = enginePort };
        JsonRpcUrlCollection urls = new(LimboLogs.Instance, rpcConfig, includeWebSockets: false);
        ScopedConfigurer configurer = new();
        Assert.That(urls.Values.Count(static url => url.IsAuthenticated), Is.EqualTo(1), "the fixture must configure an engine URL");
        await using JsonRpcRunner runner = CreateRunner(rpcConfig, [configurer]);

        await runner.Start(deadline.Token);

        foreach (int listening in new[] { port, enginePort })
        {
            using TcpClient client = new();
            Assert.That(async () => await client.ConnectAsync(IPAddress.Loopback, listening, deadline.Token), Throws.Nothing, $"port {listening}");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(configurer.UrlCollections, Has.Count.EqualTo(2));
            Assert.That(configurer.UrlCollections.Select(static collection => collection.Values.All(static url => url.IsAuthenticated)), Is.EqualTo(new[] { true, false }));
            IJsonRpcUrlCollection publicUrls = configurer.UrlCollections.Single(static collection => collection.Values.All(static url => !url.IsAuthenticated));
            IJsonRpcUrlCollection engineUrls = configurer.UrlCollections.Single(static collection => collection.Values.All(static url => url.IsAuthenticated));
            Assert.That(publicUrls.Values.Select(static url => url.Port), Is.EqualTo(new[] { port }));
            Assert.That(engineUrls.Values.Select(static url => url.Port), Is.EqualTo(new[] { enginePort }));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Legacy_configurer_runs_once_on_expected_host([Values(true, false)] bool publicHost)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        (int publicPort, int enginePort) = FreePortPair();

        JsonRpcConfig rpcConfig = new()
        {
            Enabled = true,
            Host = IPAddress.Loopback.ToString(),
            Port = publicPort,
            EnabledModules = publicHost ? ModuleType.DefaultModules.ToArray() : [ModuleType.Engine],
        };
        if (publicHost)
        {
            rpcConfig.EngineHost = IPAddress.Loopback.ToString();
            rpcConfig.EnginePort = enginePort;
        }

        LegacyConfigurer configurer = new();
        await using JsonRpcRunner runner = CreateRunner(rpcConfig, [configurer]);

        await runner.Start(deadline.Token);

        IJsonRpcUrlCollection configuredUrls = await configurer.Configured.Task.WaitAsync(deadline.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(configurer.ConfigureCount, Is.EqualTo(1));
            Assert.That(configuredUrls.Values.All(url => url.IsAuthenticated), Is.EqualTo(!publicHost));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Engine_host_inline_scheduling_matches_listener_ownership(
        [Values(
            InlineSchedulingScenario.Dedicated,
            InlineSchedulingScenario.DefaultAuthenticated,
            InlineSchedulingScenario.SharedHttp,
            InlineSchedulingScenario.SharedWebSocket,
            InlineSchedulingScenario.UnspecifiedEngineHost)] InlineSchedulingScenario scenario,
        [Values] bool preferInlineScheduling)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        (int publicPort, int enginePort) = FreePortPair();
        JsonRpcConfig rpcConfig = new()
        {
            Enabled = true,
            Host = IPAddress.Loopback.ToString(),
            Port = publicPort,
            PreferInlineScheduling = preferInlineScheduling,
        };
        bool expectedInlineScheduling;
        bool webSocketsEnabled = false;
        switch (scenario)
        {
            case InlineSchedulingScenario.Dedicated:
                rpcConfig.EngineHost = IPAddress.Loopback.ToString();
                rpcConfig.EnginePort = enginePort;
                expectedInlineScheduling = true;
                break;
            case InlineSchedulingScenario.DefaultAuthenticated:
                rpcConfig.EnabledModules = [ModuleType.Engine, ModuleType.Eth];
                expectedInlineScheduling = false;
                break;
            case InlineSchedulingScenario.SharedHttp:
                rpcConfig.EngineHost = IPAddress.Loopback.ToString();
                rpcConfig.EnginePort = publicPort;
                rpcConfig.EnabledModules = [ModuleType.Engine, ModuleType.Eth];
                expectedInlineScheduling = false;
                break;
            case InlineSchedulingScenario.SharedWebSocket:
                rpcConfig.EngineHost = IPAddress.Loopback.ToString();
                rpcConfig.EnginePort = enginePort;
                rpcConfig.WebSocketsPort = enginePort;
                webSocketsEnabled = true;
                expectedInlineScheduling = preferInlineScheduling;
                break;
            case InlineSchedulingScenario.UnspecifiedEngineHost:
                rpcConfig.EngineHost = null!;
                rpcConfig.EnginePort = enginePort;
                expectedInlineScheduling = preferInlineScheduling;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        TransportOptionsConfigurer configurer = new();
        await using JsonRpcRunner runner = CreateRunner(rpcConfig, [configurer], webSocketsEnabled: webSocketsEnabled);

        await runner.Start(deadline.Token);

        Assert.That(await configurer.InlineScheduling.Task.WaitAsync(deadline.Token), Is.EqualTo(expectedInlineScheduling));
    }

    [Test]
    [NonParallelizable]
    public async Task Public_host_inline_scheduling_follows_config([Values] bool preferInlineScheduling)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        JsonRpcConfig rpcConfig = new()
        {
            Enabled = true,
            Host = IPAddress.Loopback.ToString(),
            Port = FreePort(),
            PreferInlineScheduling = preferInlineScheduling,
        };

        TransportOptionsConfigurer configurer = new();
        await using JsonRpcRunner runner = CreateRunner(rpcConfig, [configurer]);

        await runner.Start(deadline.Token);

        Assert.That(await configurer.InlineScheduling.Task.WaitAsync(deadline.Token), Is.EqualTo(preferInlineScheduling));
    }

    [Test]
    [NonParallelizable]
    public async Task Start_maps_health_ui_only_on_additional_health_listener()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        (int primaryPort, int healthPort) = FreePortPair();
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
            await using JsonRpcRunner runner = CreateRunner(rpcConfig, [configurer], healthChecksConfig: healthChecksConfig);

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
        (int publicPort, int enginePort) = FreePortPair();
        string host = IPAddress.Loopback.ToString();
        JsonRpcConfig rpcConfig = new() { Enabled = true, Host = host, Port = publicPort, EngineHost = host, EnginePort = enginePort };
        TaskCompletionSource requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource engineStopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentShutdownConfigurer configurer = new(requestStarted, releaseRequest, engineStopping);
        await using JsonRpcRunner runner = CreateRunner(rpcConfig, [configurer]);

        await runner.Start(deadline.Token);
        using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(10) };
        Task<HttpResponseMessage> publicRequest = client.GetAsync(
            $"http://{host}:{publicPort}/hold",
            HttpCompletionOption.ResponseHeadersRead,
            deadline.Token);
        Task? disposeTask = null;
        HttpResponseMessage? publicResponse = null;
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
    public async Task Dispose_waits_for_host_scope_cleanup_after_deadline_and_shares_completion()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        ManualTimeProvider timeProvider = new();
        int port = FreePort();
        JsonRpcConfig rpcConfig = new() { Enabled = true, Host = IPAddress.Loopback.ToString(), Port = port };
        GatedHostedServiceConfigurer configurer = new();
        WarningLogger warningLogger = new();
        await using JsonRpcRunner runner = CreateRunner(
            rpcConfig,
            [configurer],
            disposalTimeProvider: timeProvider,
            logManager: new OneLoggerLogManager(new(warningLogger)));
        Task? firstDispose = null;
        Task? secondDispose = null;
        GatedHostedService? hostedService = null;
        ScopeProbe? scope = null;
        try
        {
            await runner.Start(deadline.Token);
            hostedService = await configurer.Created.Task.WaitAsync(deadline.Token);
            await hostedService.Started.Task.WaitAsync(deadline.Token);
            firstDispose = runner.DisposeAsync().AsTask();
            scope = await hostedService.ScopeStarted.Task.WaitAsync(deadline.Token);
            await timeProvider.TimerCreated.WaitAsync(deadline.Token);
            secondDispose = runner.DisposeAsync().AsTask();

            Assert.That(timeProvider.DueTime, Is.EqualTo(TimeSpan.FromSeconds(75)));
            timeProvider.AdvanceAndFireTimer(TimeSpan.FromSeconds(75));
            await warningLogger.ShutdownWarning.Task.WaitAsync(deadline.Token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstDispose.IsCompleted, Is.False);
                Assert.That(secondDispose.IsCompleted, Is.False);
                Assert.That(scope.Disposed.Task.IsCompleted, Is.False);
                Assert.That(hostedService.Disposed.Task.IsCompleted, Is.False);
            }

            hostedService.Release.TrySetResult();
            await Task.WhenAll(firstDispose, secondDispose).WaitAsync(deadline.Token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(scope.Disposed.Task.IsCompleted, Is.True);
                Assert.That(hostedService.Disposed.Task.IsCompleted, Is.True);
            }
        }
        finally
        {
            hostedService?.Release.TrySetResult();
            firstDispose ??= runner.DisposeAsync().AsTask();
            if (!firstDispose.IsCompleted)
            {
                await timeProvider.TimerCreated.WaitAsync(TimeSpan.FromSeconds(5));
                timeProvider.AdvanceAndFireTimer(TimeSpan.FromSeconds(75));
            }

            await firstDispose.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Dispose_during_second_host_build_does_not_leave_unpublished_host_listening()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        (int publicPort, int enginePort) = FreePortPair();
        string host = IPAddress.Loopback.ToString();
        JsonRpcConfig rpcConfig = new() { Enabled = true, Host = host, Port = publicPort, EngineHost = host, EnginePort = enginePort };
        TaskCompletionSource engineHostBuilt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource publicHostBuildStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releasePublicHostBuild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GatedBuildConfigurer configurer = new(engineHostBuilt, publicHostBuildStarted, releasePublicHostBuild);
        await using JsonRpcRunner runner = CreateRunner(rpcConfig, [configurer]);

        Task startTask = Task.Run(() => runner.Start(deadline.Token));
        try
        {
            await engineHostBuilt.Task.WaitAsync(deadline.Token);
            await publicHostBuildStarted.Task.WaitAsync(deadline.Token);
            await runner.DisposeAsync().AsTask().WaitAsync(deadline.Token);

            releasePublicHostBuild.TrySetResult();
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
            releasePublicHostBuild.TrySetResult();
            await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>Startup rolls back the engine host it already started when the public port cannot bind.</summary>
    [Test]
    [NonParallelizable]
    public async Task Start_releases_engine_port_when_public_port_is_taken()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        using TcpListener occupied = new(IPAddress.Loopback, 0);
        occupied.Start();
        int publicPort = ((IPEndPoint)occupied.LocalEndpoint).Port;
        int enginePort = FreePort();
        string host = IPAddress.Loopback.ToString();
        JsonRpcConfig rpcConfig = new() { Enabled = true, Host = host, Port = publicPort, EngineHost = host, EnginePort = enginePort };
        await using JsonRpcRunner runner = CreateRunner(rpcConfig, []);

        Assert.That(async () => await runner.Start(deadline.Token), Throws.InstanceOf<PortInUseException>());

        using TcpListener engine = new(IPAddress.Loopback, enginePort);
        Assert.That(engine.Start, Throws.Nothing);
    }

    /// <summary>Shutdown that lands after the hosts are published owns them, so the interrupted start must not fail.</summary>
    [Test]
    [NonParallelizable]
    public async Task Start_returns_when_shutdown_interrupts_published_host_startup()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        int port = FreePort();
        JsonRpcConfig rpcConfig = new() { Enabled = true, Host = IPAddress.Loopback.ToString(), Port = port };
        BlockingStartConfigurer configurer = new();
        await using JsonRpcRunner runner = CreateRunner(rpcConfig, [configurer]);

        Task startTask = Task.Run(() => runner.Start(deadline.Token));
        await configurer.StartEntered.Task.WaitAsync(deadline.Token);
        await runner.DisposeAsync().AsTask().WaitAsync(deadline.Token);

        Assert.That(async () => await startTask.WaitAsync(deadline.Token), Throws.Nothing);
    }

    private static JsonRpcRunner CreateRunner(
        JsonRpcConfig rpcConfig,
        IJsonRpcServiceConfigurer[] configurers,
        HealthChecksConfig? healthChecksConfig = null,
        bool webSocketsEnabled = false,
        TimeProvider? disposalTimeProvider = null,
        ILogManager? logManager = null)
    {
        logManager ??= LimboLogs.Instance;
        Bootstrap.Instance.JsonRpcService = Substitute.For<IJsonRpcService>();
        Bootstrap.Instance.LogManager = logManager;
        Bootstrap.Instance.JsonSerializer = new EthereumJsonSerializer();
        Bootstrap.Instance.JsonRpcLocalStats = Substitute.For<IJsonRpcLocalStats>();
        Bootstrap.Instance.JsonRpcAuthentication = Substitute.For<IRpcAuthentication>();
        return new(
            Substitute.For<IJsonRpcProcessor>(),
            new JsonRpcUrlCollection(LimboLogs.Instance, rpcConfig, webSocketsEnabled),
            StartupTests.JsonRpcWebSocketsManager(),
            new ConfigProvider(rpcConfig, new InitConfig { WebSocketsEnabled = webSocketsEnabled }, healthChecksConfig ?? new HealthChecksConfig()),
            Substitute.For<IRpcAuthentication>(),
            logManager,
            configurers,
            Substitute.For<ITxPool>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IReceiptFinder>(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISyncPeerPool>(),
            Substitute.For<IMainProcessingContext>())
        {
            DisposalTimeProvider = disposalTimeProvider ?? TimeProvider.System
        };
    }

    private static int FreePort()
    {
        using TcpListener listener = ListenOnFreePort();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Returns two distinct free loopback ports.</summary>
    /// <remarks>
    /// Both listeners stay open until both ports are read, since the OS may hand out a just-released port again.
    /// </remarks>
    private static (int First, int Second) FreePortPair()
    {
        using TcpListener first = ListenOnFreePort();
        using TcpListener second = ListenOnFreePort();
        return (((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port);
    }

    private static TcpListener ListenOnFreePort()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static JsonRpcUrl CreateUrl(string host, int port) =>
        new(Uri.UriSchemeHttp, host, port, RpcEndpoint.Http, false, ["eth"]);

    public enum InlineSchedulingScenario
    {
        Dedicated,
        DefaultAuthenticated,
        SharedHttp,
        SharedWebSocket,
        UnspecifiedEngineHost,
    }

    private sealed class LegacyConfigurer : IJsonRpcServiceConfigurer
    {
        public int ConfigureCount { get; private set; }
        public TaskCompletionSource<IJsonRpcUrlCollection> Configured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Configure(IServiceCollection services)
        {
            ConfigureCount++;
            ServiceDescriptor urlCollection = services.Single(static descriptor => descriptor.ServiceType == typeof(IJsonRpcUrlCollection));
            Configured.TrySetResult((IJsonRpcUrlCollection)urlCollection.ImplementationInstance!);
        }
    }

    private sealed class WarningLogger : InterfaceLogger
    {
        public TaskCompletionSource ShutdownWarning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Info(string text) { }

        public void Warn(string text)
        {
            if (text.Contains("JSON RPC service shutdown exceeded", StringComparison.Ordinal))
                ShutdownWarning.TrySetResult();
        }

        public void Debug(string text) { }
        public void Trace(string text) { }
        public void Error(string text, Exception? ex = null) { }
        public bool IsInfo => true;
        public bool IsWarn => true;
        public bool IsDebug => true;
        public bool IsTrace => true;
        public bool IsError => true;
    }

    private sealed class TransportOptionsConfigurer : IJsonRpcServiceConfigurer, IJsonRpcServiceConfigurerWithUrlCollection
    {
        public TaskCompletionSource<bool> InlineScheduling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Configure(IServiceCollection services) { }

        public void Configure(IServiceCollection services, IJsonRpcUrlCollection urlCollection) =>
            services.AddSingleton<IStartupFilter>(provider => new TransportOptionsStartupFilter(
                provider.GetRequiredService<IOptions<SocketTransportOptions>>(), InlineScheduling));
    }

    private sealed class TransportOptionsStartupFilter(
        IOptions<SocketTransportOptions> options,
        TaskCompletionSource<bool> inlineScheduling) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            inlineScheduling.TrySetResult(options.Value.UnsafePreferInlineScheduling);
            return next;
        }
    }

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
        TaskCompletionSource engineHostBuilt,
        TaskCompletionSource publicHostBuildStarted,
        TaskCompletionSource releasePublicHostBuild) : IJsonRpcServiceConfigurer, IJsonRpcServiceConfigurerWithUrlCollection
    {
        public void Configure(IServiceCollection services) { }

        public void Configure(IServiceCollection services, IJsonRpcUrlCollection urlCollection)
        {
            if (urlCollection.Values.All(static url => !url.IsAuthenticated))
            {
                publicHostBuildStarted.TrySetResult();
                releasePublicHostBuild.Task.GetAwaiter().GetResult();
            }
            else
            {
                engineHostBuilt.TrySetResult();
            }
        }
    }

    private sealed class BlockingStartConfigurer : IJsonRpcServiceConfigurer
    {
        public TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Configure(IServiceCollection services) =>
            services.AddKeyedSingleton<IHostedService>(JsonRpcHosting.HostedServiceKey, (_, _) => new BlockingStartHostedService(StartEntered));
    }

    private sealed class BlockingStartHostedService(TaskCompletionSource startEntered) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            startEntered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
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
