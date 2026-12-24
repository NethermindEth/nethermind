// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using HealthChecks.UI.Core;
using HealthChecks.UI.Core.HostedService;
using HealthChecks.UI.Core.Notifications;
using HealthChecks.UI.Data;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nethermind.Api.Monitoring;
using Nethermind.Core.Test;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Hosting;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Network;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.HealthChecks.Test
{
    public class HealthModuleTests
    {
        [Test]
        public async Task Ui_collects_health_without_http([Values] bool healthy)
        {
            INodeHealthService nodeHealthService = Substitute.For<INodeHealthService>();
            nodeHealthService.CheckHealth().Returns(CreateResult(healthy, "Current status"));
            using ServiceProvider provider = CreateUiServices(nodeHealthService);
            using IServiceScope scope = provider.CreateScope();
            HealthChecksDb db = await InitializeUi(scope);

            await scope.ServiceProvider.GetRequiredService<IHealthCheckReportCollector>().Collect(CancellationToken.None);

            HealthCheckExecution execution = await db.Executions.Include(item => item.Entries).SingleAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(execution.Name, Is.EqualTo("health"));
                Assert.That(execution.Status, Is.EqualTo(healthy ? UIHealthStatus.Healthy : UIHealthStatus.Unhealthy));
                Assert.That(execution.Entries.Single().Description, Is.EqualTo("Current status."));
                Assert.That(execution.LastExecuted, Is.GreaterThan(DateTime.MinValue));
            }
            nodeHealthService.Received(1).CheckHealth();
        }

        [Test]
        public void Configurer_registers_health_services_for_websocket_only_health_url()
        {
            INodeHealthService nodeHealthService = Substitute.For<INodeHealthService>();
            HealthChecksConfig healthChecksConfig = new() { Enabled = true, UIEnabled = true };
            JsonRpcConfig jsonRpcConfig = new() { Enabled = true, Host = "localhost", Port = 1, EnabledModules = [ModuleType.Health] };
            ServiceCollection services = new();
            JsonRpcUrlCollection urls = new(LimboLogs.Instance, jsonRpcConfig, includeWebSockets: false);
            urls[1].RpcEndpoint = RpcEndpoint.Ws;

            new HealthCheckJsonRpcConfigurer(
                nodeHealthService,
                healthChecksConfig,
                Substitute.For<IIPResolver>(),
                new MetricsConfig(),
                jsonRpcConfig,
                LimboLogs.Instance).Configure(services, urls);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(services.Any(descriptor => descriptor.ServiceType == typeof(HealthCheckService)), Is.True);
                Assert.That(services.Any(descriptor => descriptor.ServiceType == typeof(IHealthCheckReportCollector)), Is.True);
            }
        }

        [TestCase(true, "http://127.0.0.1:2/health")]
        [TestCase(false, "http://localhost:1/health")]
        public async Task Ui_collects_health_from_preferred_scoped_endpoint(bool additionalOnly, string endpoint)
        {
            INodeHealthService nodeHealthService = Substitute.For<INodeHealthService>();
            nodeHealthService.CheckHealth().Returns(CreateResult(true, "Current status"));
            JsonRpcConfig jsonRpcConfig = new()
            {
                Enabled = true,
                Host = "localhost",
                Port = 1,
                EnabledModules = additionalOnly ? [ModuleType.Eth] : [ModuleType.Health],
                AdditionalRpcUrls = ["http://127.0.0.1:2|http|health"]
            };
            JsonRpcUrlCollection urls = new(LimboLogs.Instance, jsonRpcConfig, includeWebSockets: false);
            using ServiceProvider provider = CreateUiServices(nodeHealthService, jsonRpcConfig: jsonRpcConfig, urlCollection: urls);
            using IServiceScope scope = provider.CreateScope();
            await InitializeUi(scope, endpoint);

            await scope.ServiceProvider.GetRequiredService<IHealthCheckReportCollector>().Collect(CancellationToken.None);

            nodeHealthService.Received(1).CheckHealth();
        }

        [Test]
        public async Task Configurer_registers_one_ui_worker_and_shared_history_for_two_health_hosts()
        {
            INodeHealthService nodeHealthService = Substitute.For<INodeHealthService>();
            HealthChecksConfig healthChecksConfig = new() { Enabled = true, UIEnabled = true };
            JsonRpcConfig jsonRpcConfig = new() { Enabled = true, Host = "localhost", Port = 1 };
            HealthCheckJsonRpcConfigurer configurer = new(
                nodeHealthService,
                healthChecksConfig,
                Substitute.For<IIPResolver>(),
                new MetricsConfig(),
                jsonRpcConfig,
                LimboLogs.Instance);
            JsonRpcUrlCollection publicUrls = new(LimboLogs.Instance, new JsonRpcConfig(), includeWebSockets: false)
            {
                [1] = new JsonRpcUrl("http", "localhost", 1, RpcEndpoint.Http, false, [ModuleType.Health])
            };
            JsonRpcUrlCollection engineUrls = new(LimboLogs.Instance, new JsonRpcConfig(), includeWebSockets: false)
            {
                [2] = new JsonRpcUrl("http", "localhost", 2, RpcEndpoint.Http, true, [ModuleType.Health])
            };
            ServiceCollection publicServices = new();
            ServiceCollection engineServices = new();
            IHostedService existingHostedService = Substitute.For<IHostedService>();
            IHostApplicationLifetime publicLifetime = Substitute.For<IHostApplicationLifetime>();
            IHostApplicationLifetime engineLifetime = Substitute.For<IHostApplicationLifetime>();
            engineServices.AddSingleton(existingHostedService);
            publicServices.AddSingleton(publicLifetime);
            engineServices.AddSingleton(engineLifetime);

            configurer.Configure(publicServices, publicUrls);
            configurer.Configure(engineServices, engineUrls);

            publicServices.AddLogging();
            publicServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            engineServices.AddLogging();
            engineServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            using ServiceProvider publicProvider = publicServices.BuildServiceProvider();
            using ServiceProvider engineProvider = engineServices.BuildServiceProvider();
            using IServiceScope publicScope = publicProvider.CreateScope();
            using IServiceScope engineScope = engineProvider.CreateScope();
            HealthChecksDb publicDb = publicScope.ServiceProvider.GetRequiredService<HealthChecksDb>();
            HealthChecksDb engineDb = engineScope.ServiceProvider.GetRequiredService<HealthChecksDb>();
            IHostedService[] publicUiHostedServices = publicProvider.GetKeyedServices<IHostedService>(JsonRpcHosting.HostedServiceKey).ToArray();
            publicDb.Configurations.Add(new HealthCheckConfiguration { Name = "health", Uri = "http://localhost:1/health" });
            await publicDb.SaveChangesAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(publicUiHostedServices, Has.Length.EqualTo(3));
                Assert.That(publicUiHostedServices.Count(static service => service is HealthUiCollectorHostedService), Is.EqualTo(1));
                Assert.That(engineProvider.GetKeyedServices<IHostedService>(JsonRpcHosting.HostedServiceKey), Is.Empty);
                Assert.That(engineServices.Count(descriptor => descriptor.ServiceType == typeof(IHostedService)), Is.EqualTo(2));
                Assert.That(engineServices.Any(descriptor => ReferenceEquals(descriptor.ImplementationInstance, existingHostedService)), Is.True);
                Assert.That(await engineDb.Configurations.CountAsync(), Is.EqualTo(1));
            }
        }

        [Test]
        public async Task Ui_collector_waits_for_collection_before_disposing_scope_when_stop_token_expires()
        {
            TaskCompletionSource collectionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource collectionCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseCollection = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource scopeDisposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource applicationStarted = new();
            IHostApplicationLifetime lifetime = Substitute.For<IHostApplicationLifetime>();
            lifetime.ApplicationStarted.Returns(applicationStarted.Token);
            GatedReportCollector collector = new(collectionStarted, collectionCanceled, releaseCollection, scopeDisposed);
            ServiceCollection services = new();
            services.AddLogging();
            services.AddSingleton(lifetime);
            services.AddScoped<IHealthCheckReportCollector>(_ => collector);
            using ServiceProvider provider = services.BuildServiceProvider();
            HealthUiCollectorHostedService hostedService = new(
                provider,
                TimeSpan.FromSeconds(1),
                lifetime,
                provider.GetRequiredService<ILogger<HealthUiCollectorHostedService>>());
            Task? stopTask = null;

            try
            {
                await hostedService.StartAsync(CancellationToken.None);
                applicationStarted.Cancel();
                await collectionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

                using CancellationTokenSource expiredStopToken = new();
                expiredStopToken.Cancel();
                stopTask = hostedService.StopAsync(expiredStopToken.Token);
                await collectionCanceled.Task.WaitAsync(TimeSpan.FromSeconds(10));

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(stopTask.IsCompleted, Is.False);
                    Assert.That(scopeDisposed.Task.IsCompleted, Is.False);
                }

                releaseCollection.TrySetResult();
                await stopTask.WaitAsync(TimeSpan.FromSeconds(10));
                await scopeDisposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                releaseCollection.TrySetResult();
                if (stopTask is not null) await stopTask.WaitAsync(TimeSpan.FromSeconds(10));
                hostedService.Dispose();
            }
        }

        [Test]
        public async Task Ui_updates_history_and_notifies_on_failure_and_recovery()
        {
            INodeHealthService nodeHealthService = Substitute.For<INodeHealthService>();
            IHealthCheckFailureNotifier notifier = Substitute.For<IHealthCheckFailureNotifier>();
            using ServiceProvider provider = CreateUiServices(nodeHealthService, notifier);

            using (IServiceScope scope = provider.CreateScope())
            {
                await InitializeUi(scope);
            }

            foreach (bool healthy in new[] { true, false, false, true })
            {
                nodeHealthService.CheckHealth().Returns(CreateResult(healthy, healthy ? "Recovered" : "Failed"));
                using IServiceScope scope = provider.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IHealthCheckReportCollector>().Collect(CancellationToken.None);
            }

            using IServiceScope finalScope = provider.CreateScope();
            HealthChecksDb db = finalScope.ServiceProvider.GetRequiredService<HealthChecksDb>();
            HealthCheckExecution execution = await db.Executions.Include(item => item.Entries).Include(item => item.History).SingleAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(execution.Status, Is.EqualTo(UIHealthStatus.Healthy));
                Assert.That(execution.Entries.Single().Description, Is.EqualTo("Recovered."));
                Assert.That(execution.History.Select(item => item.Status), Is.EqualTo(new[] { UIHealthStatus.Unhealthy, UIHealthStatus.Healthy }));
            }
            await notifier.Received(2).NotifyDown("health", Arg.Is<UIHealthReport>(report => report.Status == UIHealthStatus.Unhealthy));
            await notifier.Received(1).NotifyWakeUp("health");
        }

        [Test]
        public async Task Ui_passes_report_data_to_notifier_without_serializing()
        {
            IEnumerable<string> errors = new[] { "error" }.Select<string, string>(_ => throw new InvalidOperationException("Unexpected JSON serialization"));
            CheckHealthResult result = CreateResult(false, "Failed");
            result.Errors = errors;
            INodeHealthService nodeHealthService = Substitute.For<INodeHealthService>();
            nodeHealthService.CheckHealth().Returns(result);
            IHealthCheckFailureNotifier notifier = Substitute.For<IHealthCheckFailureNotifier>();
            using ServiceProvider provider = CreateUiServices(nodeHealthService, notifier);
            using IServiceScope scope = provider.CreateScope();
            await InitializeUi(scope);

            await scope.ServiceProvider.GetRequiredService<IHealthCheckReportCollector>().Collect(CancellationToken.None);

            await notifier.Received(1).NotifyDown("health", Arg.Is<UIHealthReport>(report =>
                ReferenceEquals(report.Entries["node-health"].Data[nameof(CheckHealthResult.Errors)], errors)));
        }

        [TestCase(null, false)]
        [TestCase(" ", false)]
        [TestCase("http://localhost:3/hook", true)]
        public async Task Ui_sends_webhooks_only_to_a_configured_uri(string? webhooksUri, bool sent)
        {
            INodeHealthService nodeHealthService = Substitute.For<INodeHealthService>();
            nodeHealthService.CheckHealth().Returns(CreateResult(false, "Failed"));
            TestLogger logger = new();
            RecordingHttpHandler webhookHandler = new();
            using ServiceProvider provider = CreateUiServices(
                nodeHealthService,
                healthChecksConfig: new HealthChecksConfig { Enabled = true, UIEnabled = true, WebhooksEnabled = true, WebhooksUri = webhooksUri },
                webhookHandler: webhookHandler,
                logManager: new OneLoggerLogManager(new(logger)));
            using IServiceScope scope = provider.CreateScope();
            await InitializeUi(scope);

            await scope.ServiceProvider.GetRequiredService<IHealthCheckReportCollector>().Collect(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(webhookHandler.RequestUris, Is.EqualTo(sent ? new[] { webhooksUri } : []));
                Assert.That(logger.LogList.Any(message => message.Contains("HealthChecks.WebhooksUri")), Is.Not.EqualTo(sent));
            }
        }

        [Test]
        public async Task Ui_stores_health_check_exceptions()
        {
            INodeHealthService nodeHealthService = Substitute.For<INodeHealthService>();
            nodeHealthService.CheckHealth().Returns(_ => throw new InvalidOperationException("Health failure"));
            using ServiceProvider provider = CreateUiServices(nodeHealthService);
            using IServiceScope scope = provider.CreateScope();
            HealthChecksDb db = await InitializeUi(scope);

            await scope.ServiceProvider.GetRequiredService<IHealthCheckReportCollector>().Collect(CancellationToken.None);

            HealthCheckExecution execution = await db.Executions.Include(item => item.Entries).SingleAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(execution.Status, Is.EqualTo(UIHealthStatus.Unhealthy));
                Assert.That(execution.Entries.Single().Description, Is.EqualTo("Health failure"));
            }
        }

        [Test]
        public async Task Ui_uses_http_collector_for_additional_endpoints()
        {
            INodeHealthService nodeHealthService = Substitute.For<INodeHealthService>();
            IHealthCheckReportCollector httpCollector = Substitute.For<IHealthCheckReportCollector>();
            using ServiceProvider provider = CreateUiServices(nodeHealthService, httpCollector: httpCollector);
            using IServiceScope scope = provider.CreateScope();
            HealthChecksDb db = await InitializeUi(scope);
            db.Configurations.Add(new HealthCheckConfiguration { Name = "remote", Uri = "http://localhost:2/health" });
            await db.SaveChangesAsync();

            await scope.ServiceProvider.GetRequiredService<IHealthCheckReportCollector>().Collect(CancellationToken.None);

            nodeHealthService.DidNotReceive().CheckHealth();
            await httpCollector.Received(1).Collect(CancellationToken.None);
        }

        private static CheckHealthResult CreateResult(bool healthy, string description) => new()
        {
            Healthy = healthy,
            Errors = [],
            Messages = [(description, description)]
        };

        private static ServiceProvider CreateUiServices(INodeHealthService nodeHealthService, IHealthCheckFailureNotifier? notifier = null,
            IHealthCheckReportCollector? httpCollector = null, JsonRpcConfig? jsonRpcConfig = null, IJsonRpcUrlCollection? urlCollection = null,
            HealthChecksConfig? healthChecksConfig = null, HttpMessageHandler? webhookHandler = null, ILogManager? logManager = null)
        {
            ServiceCollection services = new();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            IServer server = Substitute.For<IServer>();
            FeatureCollection serverFeatures = new();
            ServerAddressesFeature serverAddresses = new();
            serverAddresses.Addresses.Add("http://localhost:1");
            serverFeatures.Set<IServerAddressesFeature>(serverAddresses);
            server.Features.Returns(serverFeatures);
            services.AddSingleton(server);
            services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
            IIPResolver ipResolver = Substitute.For<IIPResolver>();
            ipResolver.Resolve(Arg.Any<CancellationToken>())
                .Returns(new ValueTask<IIPResolver.NethermindIp>(new IIPResolver.NethermindIp(IPAddress.Loopback, IPAddress.Loopback)));
            HealthCheckJsonRpcConfigurer configurer = new(
                nodeHealthService,
                healthChecksConfig ?? new HealthChecksConfig { Enabled = true, UIEnabled = true },
                ipResolver,
                new MetricsConfig(),
                jsonRpcConfig ?? new JsonRpcConfig { Host = "localhost", Port = 1 },
                logManager ?? LimboLogs.Instance);
            if (urlCollection is null) configurer.Configure(services);
            else configurer.Configure(services, urlCollection);
            if (webhookHandler is null) services.AddSingleton(notifier ?? Substitute.For<IHealthCheckFailureNotifier>());
            else services.AddHttpClient("health-checks-webhooks").ConfigurePrimaryHttpMessageHandler(() => webhookHandler);
            services.AddSingleton(new DbContextOptionsBuilder<HealthChecksDb>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            if (httpCollector is not null)
            {
                object key = services.Single(descriptor => descriptor.IsKeyedService && descriptor.ServiceType == typeof(IHealthCheckReportCollector)).ServiceKey!;
                services.AddKeyedSingleton(key, httpCollector);
            }
            services.AddHttpClient("health-checks").ConfigurePrimaryHttpMessageHandler(() => new RejectHttpHandler());
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        }

        private static async Task<HealthChecksDb> InitializeUi(IServiceScope scope, string endpoint = "http://localhost:1/health")
        {
            HealthChecksDb db = scope.ServiceProvider.GetRequiredService<HealthChecksDb>();
            await db.Database.EnsureCreatedAsync();
            db.Configurations.Add(new HealthCheckConfiguration { Name = "health", Uri = endpoint });
            await db.SaveChangesAsync();
            return db;
        }

        private sealed class RejectHttpHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("Unexpected HTTP health poll");
        }

        private sealed class RecordingHttpHandler : HttpMessageHandler
        {
            public List<string> RequestUris { get; } = [];

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                RequestUris.Add(request.RequestUri!.ToString());
                return Task.FromResult(new HttpResponseMessage());
            }
        }

        private sealed class GatedReportCollector(
            TaskCompletionSource collectionStarted,
            TaskCompletionSource collectionCanceled,
            TaskCompletionSource releaseCollection,
            TaskCompletionSource scopeDisposed) : IHealthCheckReportCollector, IDisposable
        {
            public async Task Collect(CancellationToken cancellationToken)
            {
                using CancellationTokenRegistration registration = cancellationToken.Register(() => collectionCanceled.TrySetResult());
                collectionStarted.TrySetResult();
                await releaseCollection.Task;
            }

            public void Dispose() => scopeDisposed.TrySetResult();
        }

        [Test]
        public void NodeStatus_returns_expected_results()
        {
            INodeHealthService nodeHealthService = Substitute.For<INodeHealthService>();
            nodeHealthService.CheckHealth().Returns(new CheckHealthResult()
            {
                Healthy = true,
                Errors = new List<string>(),
                IsSyncing = true,
                Messages = new List<(string, string)>()
                {
                    {("Still syncing", "Syncing in progress")}
                }
            });
            IHealthRpcModule healthRpcModule = new HealthRpcModule(nodeHealthService);
            ResultWrapper<NodeStatusResult> nodeStatus = healthRpcModule.health_nodeStatus();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(nodeStatus.Data.Healthy, Is.EqualTo(true));
                Assert.That(nodeStatus.Data.Messages.First(), Is.EqualTo("Still syncing"));
                Assert.That(nodeStatus.Data.IsSyncing, Is.EqualTo(true));
                Assert.That(nodeStatus.Data.Errors, Is.Empty);
            }
        }
    }
}
