// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Autofac;
using Nethermind.Api.Monitoring;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.Facade.Eth;
using Nethermind.Init;
using Nethermind.Logging;
using Nethermind.Monitoring.Metrics;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Monitoring;

public class MonitoringModule : Module
{
    protected override void Load(ContainerBuilder builder) => builder
        .AddSingleton<IMonitoringService, MonitoringService>()
        .AddSingleton<IMetricsController, IMetricsConfig, ISyncConfig, IPruningConfig, ISpecProvider, ILogManager>(
            PrepareProductInfoMetrics)

        .Intercept<IEthSyncingInfo>((syncInfo, ctx) =>
        {
            ctx.Resolve<IMonitoringService>().AddMetricsUpdateAction(() =>
            {
                Synchronization.Metrics.SyncTimeSeconds = (long)syncInfo.UpdateAndGetSyncTime().TotalSeconds;
            });
        })

        // Attached via the sync-mode selector (not resolved during IMonitoringService
        // construction) to avoid a container cycle: IMonitoringService -> tracker ->
        // ISyncModeSelector -> ... -> IMonitoringService.
        .Intercept<ISyncModeSelector>((syncModeSelector, ctx) =>
        {
            Synchronization.SyncTimeInModeTracker tracker = new(syncModeSelector);
            ctx.Resolve<IMonitoringService>().AddMetricsUpdateAction(tracker.UpdateMetrics);
        })
        ;

    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "The runner is not trimmed, so the static members of discovered Metrics types are kept.")]
    private IMetricsController PrepareProductInfoMetrics(IMetricsConfig metricsConfig, ISyncConfig syncConfig, IPruningConfig pruningConfig, ISpecProvider specProvider, ILogManager logManager)
    {
        // Need to be set here, or we cant start before blocktree, which is the one that set this normally.
        ProductInfo.Network = $"{(specProvider.ChainId == specProvider.NetworkId ? BlockchainIds.GetBlockchainName(specProvider.NetworkId) : specProvider.ChainId)}";

        ProductInfo.Instance = metricsConfig.NodeName;

        ProductInfo.SyncType = syncConfig.FastSync
           ? syncConfig.SnapSync ? "Snap" : "Fast"
           : "Full";


        ProductInfo.PruningMode = pruningConfig.Mode.ToString();
        Init.Metrics.Version = VersionToMetrics.ConvertToNumber(ProductInfo.Version);

        IMetricsController controller = new MetricsController(metricsConfig, logManager);

        IEnumerable<Type> metrics = TypeDiscovery.FindNethermindBasedTypes(nameof(Init.Metrics));
        foreach (Type metric in metrics)
        {
            controller.RegisterMetrics(metric);
        }

        return controller;
    }
}
