// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Net;
using System.Threading;
using HealthChecks.UI.Core.HostedService;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Nethermind.Api.Extensions;
using Nethermind.Api.Monitoring;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Hosting;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Network;

namespace Nethermind.HealthChecks;

public class HealthCheckJsonRpcConfigurer(
    INodeHealthService nodeHealthService,
    IHealthChecksConfig healthChecksConfig,
    IIPResolver ipResolver,
    IMetricsConfig metricsConfig,
    IJsonRpcConfig jsonRpcConfig,
    ILogManager logManager
) : IJsonRpcServiceConfigurer, IJsonRpcServiceConfigurerWithUrlCollection
{
    private const string VendorCollectorHostedServiceFullName = "HealthChecks.UI.Core.HostedService.HealthCheckCollectorHostedService";
    private const string UiDatabaseName = "HealthChecksUI";

    private readonly ILogger _logger = logManager.GetClassLogger<HealthCheckJsonRpcConfigurer>();
    private readonly InMemoryDatabaseRoot _uiDatabaseRoot = new();
    private int _uiHostConfigured;

    public void Configure(IServiceCollection service) => ConfigureCore(service, uiEndpoint: null);

    public void Configure(IServiceCollection service, IJsonRpcUrlCollection urlCollection)
    {
        JsonRpcUrl? uiEndpoint = GetHealthEndpoint(urlCollection);
        if (uiEndpoint is null) return;

        ConfigureCore(service, uiEndpoint);
    }

    private void ConfigureCore(IServiceCollection service, JsonRpcUrl? uiEndpoint)
    {
        service.AddHealthChecks()
            .AddTypeActivatedCheck<NodeHealthCheck>(
                "node-health",
                args: new object[] { nodeHealthService, logManager });
        if (healthChecksConfig.UIEnabled)
        {
            if (!healthChecksConfig.Enabled)
            {
                if (_logger.IsWarn) _logger.Warn("To use HealthChecksUI please enable HealthChecks. (--HealthChecks.Enabled=true)");
                return;
            }

            string endpoint = uiEndpoint is null ? BuildEndpointForUi() : BuildEndpointForUi(uiEndpoint);

            string? webhooksUri = healthChecksConfig.WebhooksEnabled ? healthChecksConfig.WebhooksUri : null;
            if (healthChecksConfig.WebhooksEnabled && string.IsNullOrWhiteSpace(webhooksUri))
            {
                if (_logger.IsWarn) _logger.Warn("HealthChecks webhooks are enabled but no URL is set, so none will be sent. (--HealthChecks.WebhooksUri=<url>)");
            }

            int serviceCount = service.Count;
            HealthChecksUIBuilder uiBuilder = service.AddHealthChecksUI(setup =>
                {
                    setup.AddHealthCheckEndpoint(NodeHealthReportCollector.EndpointName, endpoint);
                    setup.SetEvaluationTimeInSeconds(healthChecksConfig.PollingInterval);
                    setup.SetHeaderText("Nethermind Node Health");
                    if (!string.IsNullOrWhiteSpace(webhooksUri))
                    {
                        setup.AddWebhookNotification("webhook",
                            uri: webhooksUri,
                            payload: healthChecksConfig.WebhooksPayload,
                            restorePayload: healthChecksConfig.WebhooksRestorePayload,
                            customDescriptionFunc: (livenessName, report) =>
                            {
                                string description = report.Entries["node-health"].Description ?? string.Empty;

                                string hostname = Dns.GetHostName();

                                HealthChecksWebhookInfo info = new(description, ipResolver, metricsConfig, hostname);
                                return info.GetFullInfo();
                            }
                        );
                    }
                });
            if (uiEndpoint is null)
            {
                uiBuilder.AddInMemoryStorage();
            }
            else
            {
                uiBuilder.AddInMemoryStorage(options => options.UseInMemoryDatabase(UiDatabaseName, _uiDatabaseRoot));
            }

            if (uiEndpoint is not null)
            {
                // The singleton configurer serves both hosts of one runner; the first host owns shared UI state and worker lifetime.
                bool ownsUiHost = Interlocked.CompareExchange(ref _uiHostConfigured, 1, 0) == 0;
                for (int i = service.Count - 1; i >= serviceCount; i--)
                {
                    ServiceDescriptor descriptor = service[i];
                    if (descriptor.ServiceType != typeof(IHostedService) ||
                        descriptor.ImplementationType?.Assembly != typeof(IHealthCheckReportCollector).Assembly)
                    {
                        continue;
                    }

                    if (ownsUiHost)
                    {
                        Type implementationType = descriptor.ImplementationType!;
                        if (implementationType.FullName == VendorCollectorHostedServiceFullName)
                        {
                            // The pinned vendor type is internal, and its stop method cannot await the async ApplicationStarted callback.
                            service[i] = ServiceDescriptor.DescribeKeyed(
                                typeof(IHostedService),
                                JsonRpcHosting.HostedServiceKey,
                                (provider, _) => ActivatorUtilities.CreateInstance<HealthUiCollectorHostedService>(
                                    provider, TimeSpan.FromSeconds(healthChecksConfig.PollingInterval)),
                                descriptor.Lifetime);
                            continue;
                        }

                        service[i] = ServiceDescriptor.DescribeKeyed(typeof(IHostedService), JsonRpcHosting.HostedServiceKey, implementationType, descriptor.Lifetime);
                    }
                    else
                    {
                        service.RemoveAt(i);
                    }
                }
            }

            for (int i = 0; i < service.Count; i++)
            {
                ServiceDescriptor collector = service[i];
                if (collector.ServiceType == typeof(IHealthCheckReportCollector))
                {
                    service.AddKeyedScoped(typeof(IHealthCheckReportCollector), NodeHealthReportCollector.HttpCollectorKey, collector.ImplementationType!);
                    break;
                }
            }
            service.Replace(ServiceDescriptor.Scoped<IHealthCheckReportCollector>(provider =>
                ActivatorUtilities.CreateInstance<NodeHealthReportCollector>(provider, endpoint,
                    (Func<IHealthCheckReportCollector>)(() => provider.GetRequiredKeyedService<IHealthCheckReportCollector>(NodeHealthReportCollector.HttpCollectorKey)))));
        }
    }

    private JsonRpcUrl? GetHealthEndpoint(IJsonRpcUrlCollection urlCollection) =>
        urlCollection.Values.FirstOrDefault(url => url.Port == jsonRpcConfig.Port && url.IsModuleEnabled(ModuleType.Health))
        ?? urlCollection.Values.FirstOrDefault(static url => url.IsModuleEnabled(ModuleType.Health));

    private string BuildEndpointForUi() => BuildEndpointForUi(jsonRpcConfig.Host, jsonRpcConfig.Port, Uri.UriSchemeHttp);

    private string BuildEndpointForUi(JsonRpcUrl url) => BuildEndpointForUi(url.Host, url.Port, url.Scheme);

    private string BuildEndpointForUi(string configuredHost, int port, string scheme)
    {
        string host = configuredHost;
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        if (host is "*" or "+" ||
            IPAddress.TryParse(host, out IPAddress? address) &&
            (IPAddress.Any.Equals(address) || IPAddress.IPv6Any.Equals(address)))
        {
            host = "localhost";
        }

        return new UriBuilder(scheme, host, port, healthChecksConfig.Slug).ToString();
    }
}
