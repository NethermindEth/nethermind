// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Net;
using HealthChecks.UI.Core.HostedService;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nethermind.Api.Extensions;
using Nethermind.Api.Monitoring;
using Nethermind.JsonRpc;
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
    private readonly ILogger _logger = logManager.GetClassLogger<HealthCheckJsonRpcConfigurer>();

    public void Configure(IServiceCollection service) => ConfigureCore(service, urlCollection: null);

    public void Configure(IServiceCollection service, IJsonRpcUrlCollection urlCollection)
    {
        if (!HasHealthEndpoint(urlCollection)) return;

        ConfigureCore(service, urlCollection);
    }

    private void ConfigureCore(IServiceCollection service, IJsonRpcUrlCollection? urlCollection)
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

            if (urlCollection is not null && !HasConfiguredUiEndpoint(urlCollection)) return;

            string endpoint = BuildEndpointForUi();
            service.AddHealthChecksUI(setup =>
                {
                    setup.AddHealthCheckEndpoint(NodeHealthReportCollector.EndpointName, endpoint);
                    setup.SetEvaluationTimeInSeconds(healthChecksConfig.PollingInterval);
                    setup.SetHeaderText("Nethermind Node Health");
                    if (healthChecksConfig.WebhooksEnabled)
                    {
                        setup.AddWebhookNotification("webhook",
                            uri: healthChecksConfig.WebhooksUri,
                            payload: healthChecksConfig.WebhooksPayload,
                            restorePayload: healthChecksConfig.WebhooksRestorePayload,
                            customDescriptionFunc: (livenessName, report) =>
                            {
                                string description = report.Entries["node-health"].Description;

                                string hostname = Dns.GetHostName();

                                HealthChecksWebhookInfo info = new(description, ipResolver, metricsConfig, hostname);
                                return info.GetFullInfo();
                            }
                        );
                    }
                })
                .AddInMemoryStorage();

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

    private bool HasHealthEndpoint(IJsonRpcUrlCollection urlCollection) =>
        urlCollection.Values.Any(static url =>
            url.RpcEndpoint.HasFlag(RpcEndpoint.Http) && url.IsModuleEnabled(ModuleType.Health));

    private bool HasConfiguredUiEndpoint(IJsonRpcUrlCollection urlCollection) =>
        urlCollection.Values.Any(url =>
            url.Port == jsonRpcConfig.Port &&
            url.RpcEndpoint.HasFlag(RpcEndpoint.Http) &&
            url.IsModuleEnabled(ModuleType.Health));

    private string BuildEndpointForUi()
    {
        string host = jsonRpcConfig.Host.Replace("0.0.0.0", "localhost");
        host = host.Replace("[::]", "localhost");
        return new UriBuilder("http", host, jsonRpcConfig.Port, healthChecksConfig.Slug).ToString();
    }
}
