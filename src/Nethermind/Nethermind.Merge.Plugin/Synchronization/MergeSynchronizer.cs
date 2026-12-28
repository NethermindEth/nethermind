// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Logging;
using Nethermind.Synchronization;
using Nethermind.Synchronization.Blocks;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Merge.Plugin.Synchronization;

public class MergeSynchronizer(
    [KeyFilter(nameof(BeaconHeadersSyncRunner))] IHeadersSyncRunner beaconHeadersSyncRunner,
    ISyncConfig syncConfig,
    Synchronizer baseSynchronizer,
    ILogManager logManager)
    : ISynchronizer
{
    private static readonly TimeSpan BeaconHeadersTerminationTimeout = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource? _syncCancellation = new();
    private readonly ILogger _logger = logManager.GetClassLogger<Synchronizer>();
    private Task _beaconHeadersTask = Task.CompletedTask;

    public void Start()
    {
        if (!syncConfig.SynchronizationEnabled)
        {
            return;
        }

        baseSynchronizer.Start();
        StartBeaconHeadersComponents();
    }

    /// <remarks>Waits for the beacon headers sync, as the databases it writes to are disposed right after this returns.</remarks>
    public async ValueTask DisposeAsync()
    {
        _syncCancellation?.Cancel();
        if (await Task.WhenAny(_beaconHeadersTask, Task.Delay(BeaconHeadersTerminationTimeout)) != _beaconHeadersTask && _logger.IsWarn)
        {
            _logger.Warn("Beacon headers sync dispose timeout");
        }
    }

    private void StartBeaconHeadersComponents() => _beaconHeadersTask = beaconHeadersSyncRunner.Run(_syncCancellation!.Token).ContinueWith(t =>
    {
        if (t.IsFaulted)
        {
            if (_logger.IsError) _logger.Error("Beacon headers downloader failed", t.Exception);
        }
        else
        {
            if (_logger.IsInfo) _logger.Info("Beacon headers task completed.");
        }
    });

    // May crash `dotnet format` if declared before any other use of `baseSynchronizer`.
    // Seems like a bug in dotnet formatter or analyzer somewhere
    public event EventHandler<SyncEventArgs>? SyncEvent
    {
        add => baseSynchronizer.SyncEvent += value;
        remove => baseSynchronizer.SyncEvent -= value;
    }
}

public class MergeSynchronizerModule : Module
{
    protected override void Load(ContainerBuilder builder) => builder
            .AddSingleton<ISynchronizer, MergeSynchronizer>()
            .AddSingleton<IChainLevelHelper, ChainLevelHelper>()
            .AddSingleton<BlockDownloader, MergeBlockDownloader>()
            .AddSingleton<IForwardHeaderProvider, PosForwardHeaderProvider>()

            .RegisterNamedComponentInItsOwnLifetime<IHeadersSyncRunner>(nameof(BeaconHeadersSyncRunner), static scopeConfig => scopeConfig
                .AddScoped<BeaconHeadersSyncFeed>()
                .Bind<ISimpleSyncFeed<HeadersSyncBatch>, BeaconHeadersSyncFeed>()
                .AddScoped<ISyncDownloader<HeadersSyncBatch>, BeaconHeadersSyncDownloader>()
                .AddScoped<IHeadersSyncRunner, BeaconHeadersSyncRunner>());
}
