// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Primitives;
using Nethermind.Config;
using Nethermind.Core.Test;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Hosting;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Runner.Test.JsonRpc;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class AllowedHostsFilterTests
{
    private const int RpcPort = 8545;
    private const int EnginePort = 8551;

    private static readonly StringSegment[] Patterns = ["localhost", "*.example.com"];

    [TestCase("localhost", ExpectedResult = true)]
    [TestCase("localhost:8545", ExpectedResult = true, TestName = "Ignores the port")]
    [TestCase("LocalHost", ExpectedResult = true, TestName = "Ignores the case")]
    [TestCase("node.example.com:8551", ExpectedResult = true, TestName = "Matches a wildcard subdomain")]
    [TestCase("example.com", ExpectedResult = false, TestName = "Wildcard does not match the parent domain")]
    [TestCase("localhost.evil.com", ExpectedResult = false)]
    [TestCase("evil.com", ExpectedResult = false)]
    [TestCase("127.0.0.1:8545", ExpectedResult = true, TestName = "Accepts an IPv4 literal")]
    [TestCase("[::1]:8545", ExpectedResult = true, TestName = "Accepts an IPv6 literal")]
    [TestCase("", ExpectedResult = true, TestName = "Accepts a missing Host header")]
    public bool IsAllowed_matches_host_patterns(string host) =>
        AllowedHostsFilter.IsAllowed(new HostString(host), Patterns);

    [TestCase(RpcPort, "rpc.example.com", StatusCodes.Status204NoContent)]
    [TestCase(RpcPort, "engine.example.com", StatusCodes.Status403Forbidden)]
    [TestCase(EnginePort, "engine.example.com", StatusCodes.Status204NoContent)]
    [TestCase(EnginePort, "rpc.example.com", StatusCodes.Status403Forbidden)]
    public async Task Application_applies_allowed_hosts_per_port_before_startup_filters(int port, string host, int expectedStatusCode)
    {
        JsonRpcConfig config = CreateConfig();
        config.AllowedHosts = ["rpc.example.com"];
        config.EngineAllowedHosts = ["engine.example.com"];

        Assert.That(await SendAsync(config, port, host), Is.EqualTo(expectedStatusCode));
    }

    [Test]
    public async Task Application_accepts_any_host_by_default_or_when_null([Values(RpcPort, EnginePort)] int port, [Values] bool hostsAreNull)
    {
        JsonRpcConfig config = CreateConfig();
        if (hostsAreNull)
        {
            config.AllowedHosts = null!;
            config.EngineAllowedHosts = null!;
        }

        Assert.That(await SendAsync(config, port, "evil.com"), Is.EqualTo(StatusCodes.Status204NoContent));
    }

    [Test]
    public async Task StopAsync_starts_server_drain_before_waiting_for_hosted_services()
    {
        TaskCompletionSource serverStopStarted = NewSignal();
        TaskCompletionSource serverStopReleased = NewSignal();
        TaskCompletionSource workerStopStarted = NewSignal();
        TaskCompletionSource workerStopReleased = NewSignal();
        GatedHostedService worker = new(
            startTask: Task.CompletedTask,
            startStarted: NewSignal(),
            stopTask: workerStopReleased.Task,
            stopStarted: workerStopStarted);
        LifecycleServer server = new(serverStopStarted, serverStopReleased.Task);
        ApplicationLifetime lifetime = CreateApplicationLifetime();
        await using WebHost webHost = CreateLifecycleHost(server, lifetime, worker);
        await webHost.StartAsync();

        TaskCompletionSource applicationStopped = NewSignal();
        lifetime.ApplicationStopped.Register(() => applicationStopped.TrySetResult());
        Task stopTask = webHost.StopAsync();
        try
        {
            await serverStopStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await workerStopStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(stopTask.IsCompleted, Is.False);
            workerStopReleased.TrySetResult();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(serverStopReleased.Task.IsCompleted, Is.False);
                Assert.That(stopTask.IsCompleted, Is.False);
                Assert.That(applicationStopped.Task.IsCompleted, Is.False);
            }

            serverStopReleased.TrySetResult();
            await stopTask.WaitAsync(TimeSpan.FromSeconds(10));
            await applicationStopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            workerStopReleased.TrySetResult();
            serverStopReleased.TrySetResult();
            await stopTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public async Task StopAsync_caller_cancellation_does_not_cancel_shared_cleanup_during_startup()
    {
        TaskCompletionSource startStarted = NewSignal();
        TaskCompletionSource startReleased = NewSignal();
        GatedHostedService worker = new(
            startTask: startReleased.Task,
            startStarted: startStarted,
            stopTask: Task.CompletedTask,
            stopStarted: NewSignal());
        LifecycleServer server = new(NewSignal(), Task.CompletedTask);
        ApplicationLifetime lifetime = CreateApplicationLifetime();
        DisposalProbe disposalProbe = new();
        WebHost webHost = CreateLifecycleHost(server, lifetime, worker, disposalProbe);
        Task startTask = webHost.StartAsync();
        Task? disposeTask = null;

        try
        {
            await startStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using CancellationTokenSource callerCancellation = new();
            Task stopTask = webHost.StopAsync(callerCancellation.Token);
            callerCancellation.Cancel();

            Assert.That(async () => await stopTask.WaitAsync(TimeSpan.FromSeconds(1)), Throws.InstanceOf<OperationCanceledException>());
            disposeTask = webHost.DisposeAsync().AsTask();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(startTask.IsCompleted, Is.False);
                Assert.That(disposeTask.IsCompleted, Is.False);
                Assert.That(disposalProbe.Disposed.Task.IsCompleted, Is.False);
            }

            startReleased.TrySetResult();
            await startTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));
            await disposalProbe.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            startReleased.TrySetResult();
            await startTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            disposeTask ??= webHost.DisposeAsync().AsTask();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [TestCase("xn--bcher-kva.example", "xn--bcher-kva.example", StatusCodes.Status204NoContent)]
    [TestCase("bücher.example", "xn--bcher-kva.example", StatusCodes.Status204NoContent)]
    [TestCase("*.bücher.example", "www.xn--bcher-kva.example:8545", StatusCodes.Status204NoContent)]
    [TestCase("bücher.example", "xn--zz-", StatusCodes.Status403Forbidden, TestName = "Rejects an invalid punycode label")]
    public async Task Application_matches_punycode_hosts(string allowedHost, string host, int expectedStatusCode)
    {
        JsonRpcConfig config = CreateConfig();
        config.AllowedHosts = [allowedHost];

        Assert.That(await SendAsync(config, RpcPort, host), Is.EqualTo(expectedStatusCode));
    }

    [TestCase("localhost:8551", ExpectedResult = true)]
    [TestCase("http://localhost", ExpectedResult = true)]
    [TestCase("", ExpectedResult = true)]
    [TestCase("*example.com", ExpectedResult = true)]
    [TestCase("a.*.com", ExpectedResult = true)]
    [TestCase("bücher..example", ExpectedResult = true)]
    [TestCase("*.example.com", ExpectedResult = false)]
    [TestCase("localhost", ExpectedResult = false)]
    public bool UseAllowedHosts_warns_about_entries_that_never_match(string host)
    {
        JsonRpcConfig config = CreateConfig();
        config.EngineAllowedHosts = [host];
        return Warns(config);
    }

    [TestCase("*", ExpectedResult = true)]
    [TestCase("https://app.example.com", ExpectedResult = false)]
    public bool UseAllowedHosts_warns_about_any_cors_origin(string corsOrigin)
    {
        JsonRpcConfig config = CreateConfig();
        config.AllowedHosts = ["localhost"];
        config.CorsOrigins = [corsOrigin];
        return Warns(config);
    }

    private static bool Warns(JsonRpcConfig config)
    {
        TestLogger logger = new();

        new ApplicationBuilder(new ServiceCollection().BuildServiceProvider())
            .UseAllowedHosts(config, new JsonRpcUrlCollection(LimboLogs.Instance, config, includeWebSockets: false), new ILogger(logger));

        return logger.LogList.Count > 0;
    }

    private static JsonRpcConfig CreateConfig() => new() { Enabled = true, Port = RpcPort, EnginePort = EnginePort };

    /// <summary>
    /// Builds the request pipeline as <see cref="WebHost"/> does, with a startup filter that answers every request,
    /// as plugin middleware such as SSZ-REST does for its routes.
    /// </summary>
    private static async Task<int> SendAsync(JsonRpcConfig config, int port, string host)
    {
        IConfigProvider configProvider = Substitute.For<IConfigProvider>();
        configProvider.GetConfig<IJsonRpcConfig>().Returns(config);
        IServer server = Substitute.For<IServer>();
        server.Features.Returns(new FeatureCollection());

        ServiceCollection services = new();
        services.AddSingleton(configProvider);
        services.AddSingleton<IJsonRpcUrlCollection>(new JsonRpcUrlCollection(LimboLogs.Instance, config, includeWebSockets: false));
        services.AddSingleton(server);
        services.AddSingleton<IApplicationBuilderFactory, ApplicationBuilderFactory>();
        services.AddSingleton<IStartupFilter, AnsweringStartupFilter>();
        ServiceProvider serviceProvider = services.BuildServiceProvider();

        await using WebHost webHost = new(serviceProvider, new ConfigurationBuilder().Build(), Substitute.For<IStartup>(), LimboLogs.Instance);
        RequestDelegate application = webHost.BuildApplication();

        DefaultHttpContext context = new()
        {
            Connection = { LocalPort = port },
            Request = { Host = new HostString(host) }
        };
        await application(context);
        return context.Response.StatusCode;
    }

    private static WebHost CreateLifecycleHost(IServer server, ApplicationLifetime lifetime, IHostedService hostedService, DisposalProbe? disposalProbe = null)
    {
        JsonRpcConfig config = CreateConfig();
        IConfigProvider configProvider = Substitute.For<IConfigProvider>();
        configProvider.GetConfig<IJsonRpcConfig>().Returns(config);

        ServiceCollection services = new();
        services.AddSingleton(configProvider);
        services.AddSingleton<IJsonRpcUrlCollection>(new JsonRpcUrlCollection(LimboLogs.Instance, config, includeWebSockets: false));
        services.AddSingleton(server);
        services.AddSingleton<IApplicationBuilderFactory, ApplicationBuilderFactory>();
        services.AddSingleton(lifetime);
        services.AddKeyedSingleton<IHostedService>(JsonRpcHosting.HostedServiceKey, hostedService);
        services.AddSingleton<IStartupFilter, AnsweringStartupFilter>();
        services.AddOptions();
        if (disposalProbe is not null) services.AddSingleton<DisposalProbe>(_ => disposalProbe);

        ServiceProvider serviceProvider = services.BuildServiceProvider();
        if (disposalProbe is not null) serviceProvider.GetRequiredService<DisposalProbe>();
        return new WebHost(serviceProvider, new ConfigurationBuilder().Build(), Substitute.For<IStartup>(), LimboLogs.Instance);
    }

    private static ApplicationLifetime CreateApplicationLifetime() =>
        new(Substitute.For<Microsoft.Extensions.Logging.ILogger<ApplicationLifetime>>());

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class AnsweringStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Run(static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            });
            next(app);
        };
    }

    private sealed class LifecycleServer(TaskCompletionSource stopStarted, Task stopTask) : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            stopStarted.TrySetResult();
            return stopTask;
        }

        public void Dispose() { }
    }

    private sealed class GatedHostedService(Task startTask, TaskCompletionSource startStarted, Task stopTask, TaskCompletionSource stopStarted) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            startStarted.TrySetResult();
            return startTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            stopStarted.TrySetResult();
            return stopTask;
        }
    }

    private sealed class DisposalProbe : IDisposable
    {
        public TaskCompletionSource Disposed { get; } = NewSignal();

        public void Dispose() => Disposed.TrySetResult();
    }
}
