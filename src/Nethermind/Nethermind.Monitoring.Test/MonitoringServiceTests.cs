// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api.Monitoring;
using Nethermind.Core;
using Nethermind.Init.Steps;
using Nethermind.Logging;
using Nethermind.Monitoring.Metrics;
using Nethermind.Network;
using NUnit.Framework;

namespace Nethermind.Monitoring.Test;

public class MonitoringServiceTests
{
    [Test]
    public async Task Disposing_container_stops_metrics_server()
    {
        // The probed port is released before the server binds it, so retry on a fresh port if another process takes it in between.
        int port = 0;
        IContainer? container = null;
        for (int attempt = 0; attempt < 3 && container is null; attempt++)
        {
            port = GetFreePort();
            IContainer candidate = BuildMonitoringContainer(port);
            try
            {
                await candidate.Resolve<IMonitoringService>().StartAsync();
                container = candidate;
            }
            catch (IOException)
            {
                await candidate.DisposeAsync();
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(container, Is.Not.Null, "metrics server did not start");
            Assert.That(await ServesMetrics(port), Is.True);
        }
        await container!.DisposeAsync();

        using TcpListener reboundListener = new(IPAddress.Loopback, port);
        Assert.DoesNotThrow(() => reboundListener.Start());
    }

    [Test]
    public async Task Taken_metrics_port_fails_startup_and_disposal_does_not_throw()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        IContainer container = BuildMonitoringContainer(((IPEndPoint)listener.LocalEndpoint).Port);
        StartMonitoring step = new(container.Resolve<IMonitoringService>(), LimboLogs.Instance, container.Resolve<IMetricsConfig>());

        await Assert.ThatAsync(() => step.Execute(CancellationToken.None), Throws.InstanceOf<PortInUseException>());
        await Assert.ThatAsync(async () => await container.DisposeAsync(), Throws.Nothing);
    }

    [Test]
    public async Task Counters_only_monitoring_runs_update_actions_without_exposing_or_pushing_metrics()
    {
        using TcpListener pushGateway = new(IPAddress.Loopback, 0);
        pushGateway.Start();
        using TcpListener exposeListener = new(IPAddress.Loopback, 0);
        exposeListener.Start();
        MetricsConfig config = new()
        {
            Enabled = false,
            CountersEnabled = true,
            IntervalSeconds = 1,
            ExposeHost = "127.0.0.1",
            ExposePort = ((IPEndPoint)exposeListener.LocalEndpoint).Port,
            PushGatewayUrl = $"http://127.0.0.1:{((IPEndPoint)pushGateway.LocalEndpoint).Port}/metrics",
            InitializeStaticLabels = false
        };
        await using IContainer container = BuildMonitoringContainer(config);
        IMonitoringService monitoringService = container.Resolve<IMonitoringService>();
        TaskCompletionSource updated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        monitoringService.AddMetricsUpdateAction(() => updated.TrySetResult());
        StartMonitoring step = new(monitoringService, LimboLogs.Instance, config);

        await Assert.ThatAsync(() => step.Execute(CancellationToken.None), Throws.Nothing,
            "metrics server tried to bind the expose port");

        Assert.That(await Task.WhenAny(updated.Task, Task.Delay(TimeSpan.FromSeconds(5))), Is.SameAs(updated.Task),
            "metrics update actions never ran");
        bool pushed = pushGateway.Pending();
        pushGateway.Stop();
        Assert.That(pushed, Is.False, "metrics were pushed to the Pushgateway");
    }

    private static int GetFreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static IContainer BuildMonitoringContainer(int port)
    {
        MetricsConfig config = new()
        {
            Enabled = true,
            ExposeHost = "127.0.0.1",
            ExposePort = port,
            InitializeStaticLabels = false
        };
        return BuildMonitoringContainer(config);
    }

    private static IContainer BuildMonitoringContainer(MetricsConfig config) =>
        new ContainerBuilder()
            .AddModule(new MonitoringModule())
            .AddSingleton<IMetricsConfig>(config)
            .AddSingleton<ILogManager>(LimboLogs.Instance)
            .AddSingleton<IMetricsController, MetricsController>()
            .Build();

    private static async Task<bool> ServesMetrics(int port)
    {
        using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(1) };
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using HttpResponseMessage response = await client.GetAsync($"http://127.0.0.1:{port}/metrics");
                if (response.IsSuccessStatusCode)
                    return true;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
            }

            await Task.Delay(50);
        }

        return false;
    }

    [Test]
    public async Task Metrics_controller_keeps_the_host_default_metric_suppression()
    {
        // prometheus-net applies one default-metric setting per process at first collect, so isolate fresh copies.
        IsolatedPrometheusContext context = new();
        try
        {
            Assembly prometheus = context.LoadFromAssemblyName(typeof(Prometheus.Metrics).Assembly.GetName());
            Type metrics = prometheus.GetType(typeof(Prometheus.Metrics).FullName!, throwOnError: true)!;
            Type options = prometheus.GetType(typeof(Prometheus.SuppressDefaultMetricOptions).FullName!, throwOnError: true)!;
            object hostOptions = Activator.CreateInstance(options)!;
            // Suppressing the listener-backed collectors too lets the context unload; the process-metric check catches the regression.
            string[] suppressions =
            [
                nameof(Prometheus.SuppressDefaultMetricOptions.SuppressProcessMetrics),
                nameof(Prometheus.SuppressDefaultMetricOptions.SuppressEventCounters),
                nameof(Prometheus.SuppressDefaultMetricOptions.SuppressMeters)
            ];
            foreach (string suppression in suppressions)
                options.GetProperty(suppression)!.SetValue(hostOptions, true);
            metrics.GetMethod(nameof(Prometheus.Metrics.SuppressDefaultMetrics), [options])!.Invoke(null, [hostOptions]);

            Type controller = context.LoadFromAssemblyName(typeof(MetricsController).Assembly.GetName())
                .GetType(typeof(MetricsController).FullName!, throwOnError: true)!;
            _ = Activator.CreateInstance(controller, new MetricsConfig { InitializeStaticLabels = false }, LimboLogs.Instance);

            object registry = metrics.GetProperty(nameof(Prometheus.Metrics.DefaultRegistry))!.GetValue(null)!;
            await using MemoryStream stream = new();
            await (Task)registry.GetType()
                .GetMethod(nameof(Prometheus.CollectorRegistry.CollectAndExportAsTextAsync), [typeof(Stream), typeof(CancellationToken)])!
                .Invoke(registry, [stream, CancellationToken.None])!;

            Assert.That(Encoding.UTF8.GetString(stream.ToArray()), Does.Not.Contain("process_cpu_seconds_total"));
        }
        finally
        {
            context.Unload();
        }
    }

    private sealed class IsolatedPrometheusContext() : AssemblyLoadContext(nameof(IsolatedPrometheusContext), isCollectible: true)
    {
        private static readonly string[] IsolatedAssemblies =
            [typeof(Prometheus.Metrics).Assembly.GetName().Name!, typeof(MetricsController).Assembly.GetName().Name!];

        protected override Assembly? Load(AssemblyName assemblyName) =>
            Array.IndexOf(IsolatedAssemblies, assemblyName.Name) >= 0
                ? LoadFromAssemblyPath(Path.Join(AppContext.BaseDirectory, assemblyName.Name + ".dll"))
                : null;
    }

    [Test, CancelAfter(10_000)]
    public async Task Push_uses_the_group_in_the_gateway_path(CancellationToken cancellationToken)
    {
        using TcpListener gateway = new(IPAddress.Loopback, 0);
        gateway.Start();
        MetricsConfig config = new()
        {
            Enabled = true,
            IntervalSeconds = 1,
            PushGatewayUrl = $"http://127.0.0.1:{((IPEndPoint)gateway.LocalEndpoint).Port}/metrics/validators-key",
            InitializeStaticLabels = false
        };
        await using IContainer container = BuildMonitoringContainer(config);
        await container.Resolve<IMonitoringService>().StartAsync();
        using TcpClient client = await gateway.AcceptTcpClientAsync(cancellationToken);
        using StreamReader reader = new(client.GetStream());
        string line = (await reader.ReadLineAsync(cancellationToken))!;
        await client.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), cancellationToken);

        Assert.That(line, Does.Contain("/nethermind_group/validators "));
    }

    [TestCase("https://gateway.example/metrics#abc-def", "fallback")]
    [TestCase("https://gateway.example/metrics/validators-123e4567-e89b-12d3", "validators")]
    [TestCase("https://gateway.example/blue-key/metrics", "fallback")]
    [TestCase("https://gateway.example/metrics/my%2Dteam-key", "my%2Dteam")]
    [TestCase("https://gateway.example/metrics/north%2Damerica", "fallback")]
    [TestCase("https://gateway.example/metrics/a%23b-key", "a%23b")]
    [TestCase("https://gateway.example/metrics/a%3Fb-key", "a%3Fb")]
    [TestCase("https://gateway.example/metrics/validators-key", "validators")]
    [TestCase("https://user:secret@gateway.example/metrics/validators-key", "validators")]
    [TestCase("http://prometheus-pushgateway:9091/metrics", "fallback")]
    [TestCase("http://user:password@prometheus-pushgateway:9091", "fallback")]
    [TestCase("http://user:pass-word@gateway:9091", "fallback")]
    [TestCase("http://gateway:9091/metrics?token=abc-def", "fallback")]
    [TestCase("https://gateway.example/metrics/my%20group-key", "my%20group")]
    [TestCase("https://gateway.example/metrics/-key", "fallback")]
    [TestCase("user:pass-word@gateway:9091", "fallback")]
    [TestCase("not a url", "fallback")]
    [TestCase(null, "fallback")]
    public void Group_is_taken_only_from_the_last_path_segment_of_the_pushgateway_url(string? url, string expected) =>
        Assert.That(MonitoringService.GetGroup(url, "fallback"), Is.EqualTo(expected));

    [TestCase("user", "pass")]
    [TestCase("user", "p@ss:word")]
    public void Basic_auth_header_encodes_credentials(string username, string password)
    {
        AuthenticationHeaderValue header = MonitoringService.CreateBasicAuthHeader(username, password);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(header.Scheme, Is.EqualTo("Basic"));
            Assert.That(header.Parameter, Is.EqualTo(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"))));
        }
    }
}
