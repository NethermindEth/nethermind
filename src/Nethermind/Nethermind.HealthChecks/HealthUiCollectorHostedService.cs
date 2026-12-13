// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using HealthChecks.UI.Core.HostedService;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Nethermind.HealthChecks;

internal sealed class HealthUiCollectorHostedService(
    IServiceProvider serviceProvider,
    TimeSpan evaluationInterval,
    IHostApplicationLifetime lifetime,
    ILogger<HealthUiCollectorHostedService> logger) : BackgroundService
{
    private readonly IServiceProvider _serviceProvider = serviceProvider;
    private readonly TimeSpan _evaluationInterval = evaluationInterval;
    private readonly IHostApplicationLifetime _lifetime = lifetime;
    private readonly ILogger<HealthUiCollectorHostedService> _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await WaitForApplicationStartedAsync(stoppingToken).ConfigureAwait(false);
        IServiceScopeFactory scopeFactory = _serviceProvider.GetRequiredService<IServiceScopeFactory>();
        while (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogDebug("Executing HealthCheck collector HostedService.");
            using (IServiceScope scope = scopeFactory.CreateScope())
            {
                try
                {
                    await scope.ServiceProvider.GetRequiredService<IHealthCheckReportCollector>().Collect(stoppingToken).ConfigureAwait(false);
                    _logger.LogDebug("HealthCheck collector HostedService executed successfully.");
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "HealthCheck collector HostedService threw an error: {Error}", exception.Message);
                }
            }

            await Task.Delay(_evaluationInterval, stoppingToken).ConfigureAwait(false);
        }
    }

    // Keep the host service provider alive until the active collection has released its scope.
    public override Task StopAsync(CancellationToken cancellationToken) => base.StopAsync(CancellationToken.None);

    private async Task WaitForApplicationStartedAsync(CancellationToken cancellationToken)
    {
        if (_lifetime.ApplicationStarted.IsCancellationRequested) return;

        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = _lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
