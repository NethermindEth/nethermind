// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.Synchronization.Blocks;
using Nethermind.Synchronization.DbTuner;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Reporting;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Synchronization.StateSync;

namespace Nethermind.Synchronization
{
    public class Synchronizer(
        ISyncModeSelector syncModeSelector,
        ISyncReport syncReport,
        ISyncConfig syncConfig,
        IBlockTree blockTree,
        ISyncPivotResolver syncPivotResolver,
        ILogManager logManager,
        INodeStatsManager nodeStatsManager,
        [KeyFilter(nameof(FullSyncFeed))] SyncFeedComponent<BlocksRequest> fullSyncComponent,
        [KeyFilter(nameof(FastSyncFeed))] SyncFeedComponent<BlocksRequest> fastSyncComponent,
        IStateSyncRunner stateSyncRunner,
        [KeyFilter(nameof(HeadersSyncRunner))] IHeadersSyncRunner fastHeadersSyncRunner,
        SyncFeedComponent<BodiesSyncBatch> oldBodiesComponent,
        SyncFeedComponent<ReceiptsSyncBatch> oldReceiptsComponent,
        SyncFeedComponent<BlockAccessListsSyncBatch> oldBlockAccessListsComponent,
#pragma warning disable CS9113 // Parameter is unread. But it need to be instantiated to function
        SyncDbTuner syncDbTuner,
        MallocTrimmer mallocTrimmer,
#pragma warning restore CS9113 // Parameter is unread.
        IProcessExitSource exitSource)
        : ISynchronizer
    {
        private const int FeedsTerminationTimeout = 5_000;

        /// <summary>How long <see cref="DisposeAsync"/> waits for the fast headers runner, as long as its dispatcher waits for in-flight downloads.</summary>
        private const int HeadersSyncTerminationTimeout = 10_000;

        /// <remarks>
        /// The state sync join is a memory-safety barrier, not a tidy-shutdown courtesy like the feed tasks: the
        /// databases are disposed the moment <see cref="DisposeAsync"/> returns, and a dispatcher worker still inside
        /// HandleResponse then writes to a freed native handle (#13154). It is bounded because the runner sets
        /// ProcessTerminationTimeout to infinite - a wait with no ceiling here is a node that never exits - so the
        /// budget bounds the race rather than closing it. Ordering teardown after sync (making this an
        /// <c>IStoppableService</c>) is what closes it, and is out of scope here.
        /// </remarks>
        internal const int DefaultStateSyncTerminationTimeout = 60_000;

        /// <summary>How long <see cref="DisposeAsync"/> waits for the state sync runner before giving up on it.</summary>
        /// <remarks>
        /// Settable rather than a <c>const</c> so the give-up branch can be exercised in milliseconds; nothing outside
        /// the tests sets it. See <see cref="DefaultStateSyncTerminationTimeout"/> for why this wait exists and why it
        /// is bounded at all.
        /// </remarks>
        internal int StateSyncTerminationTimeout { get; init; } = DefaultStateSyncTerminationTimeout;

        private readonly ILogger _logger = logManager.GetClassLogger<Synchronizer>();

        private CancellationTokenSource? _syncCancellation = new();

        /// <remarks>
        /// <see cref="Start"/> publishes <see cref="_stateSyncTask"/> and <see cref="DisposeAsync"/> joins it, from
        /// different threads and with no ordering between them. Guarding both with one lock also makes a dispose that
        /// wins the race safe, by refusing to start after it. It orders those two fields and the cancellation token
        /// read alongside them - not the whole of <see cref="Start"/>, whose remaining wiring runs outside it.
        /// </remarks>
        private readonly Lock _startStopLock = new();

        private Task _stateSyncTask = Task.CompletedTask;

        private Task _headersSyncTask = Task.CompletedTask;

        private bool _disposed;

        /* sync events are used mainly for managing sync peers reputation */
        public event EventHandler<SyncEventArgs>? SyncEvent;

        public ISyncModeSelector SyncModeSelector => syncModeSelector;

        public virtual void Start()
        {
            if (!syncConfig.SynchronizationEnabled)
            {
                return;
            }

            CancellationToken gateToken;
            lock (_startStopLock)
            {
                if (_disposed)
                {
                    return;
                }

                // Read under the lock: a DisposeAsync that wins the race nulls the field, and this method
                // goes on to use the token after leaving the lock.
                gateToken = _syncCancellation!.Token;

                StartFullSyncComponents();

                if (syncConfig.FastSync)
                {
                    StartFastBlocksComponents();

                    StartFastSyncComponents();

                    StartSnapAndStateSyncComponents();
                }
            }

            if (syncConfig.ExitOnSynced)
            {
                exitSource.WatchForExit(SyncModeSelector, logManager, TimeSpan.FromSeconds(syncConfig.ExitOnSyncedWaitTimeSec));
            }

            WireMultiSyncModeSelector();

            SyncModeSelector.Changed += syncReport.SyncModeSelectorOnChanged;

            if (syncConfig.GCOnFeedFinished)
            {
                SyncModeSelector.Changed += GCOnFeedFinished;
            }

            // Mode selection only begins once startup prerequisites are met: the DB block load has finished
            // and the starting sync pivot has been resolved. Until then the feeds wired above stay dormant.
            _ = StartModeSelectorAfterGates(gateToken);
        }

        private async Task StartModeSelectorAfterGates(CancellationToken cancellationToken)
        {
            try
            {
                // Gate 1: the block tree cannot accept new blocks while a bulk DB load holds it, so wait for
                // that to finish (the old DbLoad sync mode polled the same flag every selector tick).
                while (!blockTree.CanAcceptNewBlocks)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(syncConfig.MultiSyncModeSelectorLoopTimerMs), cancellationToken);
                }
                await syncPivotResolver.EnsureSyncPivot(cancellationToken);
                await SyncModeSelector.StartAsync();
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error("Failed to start sync mode selector", e);
            }
        }

        private void GCOnFeedFinished(object? sender, SyncModeChangedEventArgs e)
        {
            if (WasAnyModeFinished(e, SyncMode.StateNodes, SyncMode.FastReceipts, SyncMode.FastBlockAccessLists, SyncMode.FastBlocks))
            {
                GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            }
        }

        private static bool WasAnyModeFinished(SyncModeChangedEventArgs e, params ReadOnlySpan<SyncMode> modes)
        {
            foreach (SyncMode mode in modes)
            {
                if (e.WasModeFinished(mode))
                {
                    return true;
                }
            }

            return false;
        }

        private void StartFullSyncComponents()
        {
            // BlockDownloader is one singleton shared by the full and fast sync components, so this subscription covers both.
            fullSyncComponent.BlockDownloader.SyncEvent += DownloaderOnSyncEvent;
            fullSyncComponent.Dispatcher.Start(_syncCancellation!.Token).ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    if (_logger.IsError) _logger.Error("Full sync block downloader failed", t.Exception);
                }
                else
                {
                    if (_logger.IsInfo) _logger.Info("Full sync block downloader task completed.");
                }
            });
        }

        private void StartFastSyncComponents() =>
            fastSyncComponent.Dispatcher.Start(_syncCancellation!.Token).ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    if (_logger.IsError) _logger.Error("Fast sync failed", t.Exception);
                }
                else
                {
                    if (_logger.IsInfo) _logger.Info("Fast sync blocks downloader task completed.");
                }
            });

        private void StartSnapAndStateSyncComponents() =>
            _stateSyncTask = stateSyncRunner.Run(_syncCancellation!.Token).ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    if (_logger.IsError) _logger.Error("State sync failed", t.Exception);
                }
                else
                {
                    if (_logger.IsInfo) _logger.Info("State sync task completed.");
                }
            });

        private void StartFastBlocksComponents()
        {
            if (syncConfig.DownloadHeadersInFastSync)
            {
                _headersSyncTask = fastHeadersSyncRunner.Run(_syncCancellation!.Token).ContinueWith(t =>
                {
                    if (t.IsFaulted)
                    {
                        if (_logger.IsError) _logger.Error("Fast blocks headers downloader failed", t.Exception);
                    }
                    else
                    {
                        if (_logger.IsInfo) _logger.Info("Fast blocks headers task completed.");
                    }
                });

                if (syncConfig.DownloadBodiesInFastSync)
                {
                    Task bodiesTask = oldBodiesComponent.Dispatcher.Start(_syncCancellation.Token).ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                        {
                            if (_logger.IsError) _logger.Error("Fast bodies sync failed", t.Exception);
                        }
                        else
                        {
                            if (_logger.IsInfo) _logger.Info("Fast blocks bodies task completed.");
                        }
                    });
                }

                if (syncConfig.DownloadReceiptsInFastSync)
                {
                    Task receiptsTask = oldReceiptsComponent.Dispatcher.Start(_syncCancellation.Token).ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                        {
                            if (_logger.IsError) _logger.Error("Fast receipts sync failed", t.Exception);
                        }
                        else
                        {
                            if (_logger.IsInfo) _logger.Info("Fast blocks receipts task completed.");
                        }
                    });
                }

                if (syncConfig.DownloadBlockAccessListsInFastSync)
                {
                    Task blockAccessListsTask = oldBlockAccessListsComponent.Dispatcher.Start(_syncCancellation.Token).ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                        {
                            if (_logger.IsError) _logger.Error("Fast block access lists sync failed", t.Exception);
                        }
                        else
                        {
                            if (_logger.IsInfo) _logger.Info("Fast blocks access lists task completed.");
                        }
                    });
                }
            }
        }

        private static NodeStatsEventType Convert(SyncEvent syncEvent) => syncEvent switch
        {
            Synchronization.SyncEvent.Started => NodeStatsEventType.SyncStarted,
            Synchronization.SyncEvent.Failed => NodeStatsEventType.SyncFailed,
            Synchronization.SyncEvent.Cancelled => NodeStatsEventType.SyncCancelled,
            Synchronization.SyncEvent.Completed => NodeStatsEventType.SyncCompleted,
            _ => throw new ArgumentOutOfRangeException(nameof(syncEvent))
        };

        private void DownloaderOnSyncEvent(object? sender, SyncEventArgs e)
        {
            nodeStatsManager.ReportSyncEvent(e.Peer.Node, Convert(e.SyncEvent));
            SyncEvent?.Invoke(this, e);
        }

        public async ValueTask DisposeAsync()
        {
            Task stateSyncTask;
            Task headersSyncTask;
            lock (_startStopLock)
            {
                // Container teardown can dispose this more than once, and a repeat run would wait on
                // the feed tasks again - the full termination timeout when any feed failed to finish.
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                stateSyncTask = _stateSyncTask;
                headersSyncTask = _headersSyncTask;
            }

            _syncCancellation?.Cancel();

            using CancellationTokenSource timeoutCts = new();
            // The budgets start here so they run concurrently rather than back to back.
            Task feedsTimeout = Task.Delay(FeedsTerminationTimeout, timeoutCts.Token);
            Task headersSyncTimeout = Task.Delay(HeadersSyncTerminationTimeout, timeoutCts.Token);
            Task stateSyncTimeout = Task.Delay(StateSyncTerminationTimeout, timeoutCts.Token);

            Task feedsTask = Task.WhenAll(
                fullSyncComponent.Feed.FeedTask,
                fastSyncComponent.Feed.FeedTask,
                oldBodiesComponent.Feed.FeedTask,
                oldReceiptsComponent.Feed.FeedTask,
                oldBlockAccessListsComponent.Feed.FeedTask);

            if (await Task.WhenAny(feedsTimeout, feedsTask) == feedsTimeout && _logger.IsWarn)
            {
                _logger.Warn("Sync feeds dispose timeout");
            }

            if (await Task.WhenAny(headersSyncTimeout, headersSyncTask) == headersSyncTimeout && _logger.IsWarn)
            {
                _logger.Warn("Fast headers sync dispose timeout");
            }

            // The state sync runner is joined separately: the databases are disposed right after this returns, so
            // its dispatcher must have drained its in-flight workers by then.
            if (await Task.WhenAny(stateSyncTimeout, stateSyncTask) == stateSyncTimeout && _logger.IsWarn)
            {
                _logger.Warn($"State sync did not stop within {StateSyncTerminationTimeout}ms, databases are disposed under in-flight sync work");
            }

            timeoutCts.Cancel();

            CancellationTokenExtensions.CancelDisposeAndClear(ref _syncCancellation);
        }

        private void WireMultiSyncModeSelector()
        {
            WireFeedWithModeSelector(fullSyncComponent.Feed);
            WireFeedWithModeSelector(fastSyncComponent.Feed);
            WireFeedWithModeSelector(oldBodiesComponent.Feed);
            WireFeedWithModeSelector(oldReceiptsComponent.Feed);
            WireFeedWithModeSelector(oldBlockAccessListsComponent.Feed);
        }

        public void WireFeedWithModeSelector<T>(ISyncFeed<T>? feed)
        {
            if (feed is null) return;
            SyncModeSelector.Changed += ((sender, args) =>
            {
                feed?.SyncModeSelectorOnChanged(args.Current);
            });
            feed?.SyncModeSelectorOnChanged(SyncModeSelector.Current);
        }
    }
}

public class SynchronizerModule(ISyncConfig syncConfig) : Module
{
    protected override void Load(ContainerBuilder builder)
    {
        base.Load(builder);
        builder.RegisterInstance(NoBlockAdmissionDelay.Instance)
            .As<IBlockAdmissionDelay>()
            .PreserveExistingDefaults();

        builder
            .AddSingleton<ISynchronizer, Synchronizer>()

            .AddSingleton<ISyncModeSelector, MultiSyncModeSelector>()
            .AddSingleton<ISyncProgressResolver, SyncProgressResolver>()
            .AddSingleton<ISyncReport, SyncReport>()
            .AddSingleton<SyncDbTuner>()
            .AddSingleton<MallocTrimmer>()
            .AddSingleton<ISyncPointers, SyncPointers>()
            .AddSingleton<IBeaconSyncStrategy>(No.BeaconSync)
            .AddSingleton<ISyncPivotResolver>(No.SyncPivot)
            .AddSingleton<IPivot, Pivot>() // Used by sync report
            .AddSingleton<IBetterPeerStrategy, TotalDifficultyBetterPeerStrategy>()
            .AddSingleton<IPoSSwitcher>(NoPoS.Instance)

            // For blocks. There are two block scope, Fast and Full
            .AddScoped<SyncFeedComponent<BlocksRequest>>()

            // The direct implementation is decorated by merge plugin (not the interface)
            // so it's declared on its own and other usage is bound.
            .AddSingleton<BlockDownloader>()
            .Bind<IForwardSyncController, BlockDownloader>()

            .AddScoped<IForwardHeaderProvider, PowForwardHeaderProvider>()
            .AddScoped<ISyncDownloader<BlocksRequest>, MultiBlockDownloader>()

            .Add<IPeerAllocationStrategyFactory<BlocksRequest>, BlocksSyncPeerAllocationStrategyFactory>()
            .AddScoped<SyncDispatcher<BlocksRequest>>()

            // For headers. There are two header scope, Fast and Beacon
            .AddScoped<ISyncDownloader<HeadersSyncBatch>, HeadersSyncDownloader>()
            .AddScoped<IPeerAllocationStrategyFactory<HeadersSyncBatch>, FastBlocksPeerAllocationStrategyFactory>()

            // Default TotalDifficulty calculation strategy used when processing headers
            .AddScoped<ITotalDifficultyStrategy, CumulativeTotalDifficultyStrategy>();

        builder.Register(static ctx => new SimpleDispatcher<HeadersSyncBatch>(
                ctx.Resolve<ISimpleSyncFeed<HeadersSyncBatch>>(),
                ctx.Resolve<ISyncDownloader<HeadersSyncBatch>>(),
                ctx.Resolve<IPeerAllocationStrategyFactory<HeadersSyncBatch>>(),
                AllocationContexts.Headers,
                ctx.Resolve<ISyncPeerPool>(),
                ctx.Resolve<ISyncConfig>(),
                ctx.Resolve<ILogManager>()))
            .AsSelf()
            .InstancePerLifetimeScope();

        ConfigureStateSyncComponent(builder);
        ConfigureSnapComponent(builder);
        ConfigureReceiptSyncComponent(builder);
        ConfigureBlockAccessListsSyncComponent(builder);
        ConfigureBodiesSyncComponent(builder);

        builder
            .RegisterNamedComponentInItsOwnLifetime<IHeadersSyncRunner>(nameof(HeadersSyncRunner), static scopeConfig => scopeConfig
                .AddScoped<HeadersSyncFeed>()
                .Bind<ISimpleSyncFeed<HeadersSyncBatch>, HeadersSyncFeed>()
                .AddScoped<IHeadersSyncRunner, HeadersSyncRunner>())
            .RegisterNamedComponentInItsOwnLifetime<SyncFeedComponent<BlocksRequest>>(nameof(FastSyncFeed), ConfigureFastSync)
            .RegisterNamedComponentInItsOwnLifetime<SyncFeedComponent<BlocksRequest>>(nameof(FullSyncFeed), ConfigureFullSync)

            .AddSingleton<SyncPeerPool>()
                .Bind<ISyncPeerPool, SyncPeerPool>()
                .Bind<IPeerDifficultyRefreshPool, SyncPeerPool>()

            .AddSingleton<ISyncServer, SyncServer>();

        builder
            .AddDecorator<ISyncConfig>((ctx, syncConfig) =>
            {
                ILogManager logManager = ctx.Resolve<ILogManager>();
                ILogger logger = logManager.GetClassLogger<SynchronizerModule>();

                if (syncConfig.DownloadReceiptsInFastSync && !syncConfig.DownloadBodiesInFastSync)
                {
                    if (logger.IsWarn) logger.Warn($"{nameof(syncConfig.DownloadReceiptsInFastSync)} is selected but {nameof(syncConfig.DownloadBodiesInFastSync)} - enabling bodies to support receipts download.");
                    syncConfig.DownloadBodiesInFastSync = true;
                }

                return syncConfig;
            });

    }

    private void ConfigureFullSync(ContainerBuilder scopeConfig) => scopeConfig.AddScoped<ISyncFeed<BlocksRequest>, FullSyncFeed>();

    private void ConfigureFastSync(ContainerBuilder scopeConfig)
    {
        if (syncConfig.FastSync)
        {
            scopeConfig.AddScoped<ISyncFeed<BlocksRequest>, FastSyncFeed>();
        }
        else
        {
            scopeConfig.AddScoped<ISyncFeed<BlocksRequest>, NoopSyncFeed<BlocksRequest>>();
        }
    }

    private void ConfigureSnapComponent(ContainerBuilder serviceCollection)
    {
        serviceCollection
            .AddSingleton<ProgressTracker>()
            .AddSingleton<ISnapTrieFactory, PatriciaSnapTrieFactory>()
            .AddSingleton<ISnapProvider, SnapProvider>()
            .AddSingleton<ISimpleSyncFeed<SnapSyncBatch>, SnapSyncFeed>()
            .AddSingleton<ISyncDownloader<SnapSyncBatch>, SnapSyncDownloader>()
            .AddSingleton<IPeerAllocationStrategyFactory<SnapSyncBatch>, SnapSyncAllocationStrategyFactory>()
            .AddSingleton<ISnapSyncRunner, SnapSyncRunner>();

        serviceCollection.Register(static ctx => new SimpleDispatcher<SnapSyncBatch>(
            ctx.Resolve<ISimpleSyncFeed<SnapSyncBatch>>(),
            ctx.Resolve<ISyncDownloader<SnapSyncBatch>>(),
            ctx.Resolve<IPeerAllocationStrategyFactory<SnapSyncBatch>>(),
            AllocationContexts.Snap,
            ctx.Resolve<ISyncPeerPool>(),
            ctx.Resolve<ISyncConfig>(),
            ctx.Resolve<ILogManager>()))
            .AsSelf()
            .SingleInstance();
    }

    private void ConfigureReceiptSyncComponent(ContainerBuilder serviceCollection)
    {
        ConfigureSingletonSyncFeed<ReceiptsSyncBatch, ReceiptsSyncFeed, ReceiptsSyncDispatcher, FastBlocksPeerAllocationStrategyFactory>(serviceCollection);

        if (!syncConfig.FastSync || !syncConfig.DownloadHeadersInFastSync ||
            !syncConfig.DownloadBodiesInFastSync ||
            !syncConfig.DownloadReceiptsInFastSync)
        {
            serviceCollection.AddSingleton<ISyncFeed<ReceiptsSyncBatch>, NoopSyncFeed<ReceiptsSyncBatch>>();
        }
    }

    private void ConfigureBlockAccessListsSyncComponent(ContainerBuilder serviceCollection)
    {
        ConfigureSingletonSyncFeed<BlockAccessListsSyncBatch, BlockAccessListsSyncFeed, BlockAccessListsSyncDispatcher, FastBlocksPeerAllocationStrategyFactory>(serviceCollection);

        if (!syncConfig.FastSync || !syncConfig.DownloadHeadersInFastSync ||
            !syncConfig.DownloadBlockAccessListsInFastSync)
        {
            serviceCollection.AddSingleton<ISyncFeed<BlockAccessListsSyncBatch>, NoopSyncFeed<BlockAccessListsSyncBatch>>();
        }
    }

    private void ConfigureBodiesSyncComponent(ContainerBuilder serviceCollection)
    {
        ConfigureSingletonSyncFeed<BodiesSyncBatch, BodiesSyncFeed, BodiesSyncDownloader, FastBlocksPeerAllocationStrategyFactory>(serviceCollection);

        if (!syncConfig.FastSync || !syncConfig.DownloadHeadersInFastSync ||
            !syncConfig.DownloadBodiesInFastSync)
        {
            serviceCollection.AddSingleton<ISyncFeed<BodiesSyncBatch>, NoopSyncFeed<BodiesSyncBatch>>();
        }

    }

    private void ConfigureStateSyncComponent(ContainerBuilder serviceCollection)
    {
        serviceCollection
            .AddSingleton<IStateSyncPivot, StateSyncPivot>()
            .AddSingleton<ITreeSyncStore, PatriciaTreeSyncStore>()
            .AddSingleton<TreeSync>()
            .AddSingleton<ISimpleSyncFeed<StateSyncBatch>, StateSyncFeed>()
            .AddSingleton<ISyncDownloader<StateSyncBatch>, StateSyncDownloader>()
            .AddSingleton<IPeerAllocationStrategyFactory<StateSyncBatch>, StateSyncAllocationStrategyFactory>()
            .AddSingleton<BalFetcher>()
            .AddSingleton<StateHealingStrategy>()
            .AddSingleton<IStateSyncRunner, StateSyncRunner>();

        serviceCollection.Register(static ctx => new SimpleDispatcher<StateSyncBatch>(
            ctx.Resolve<ISimpleSyncFeed<StateSyncBatch>>(),
            ctx.Resolve<ISyncDownloader<StateSyncBatch>>(),
            ctx.Resolve<IPeerAllocationStrategyFactory<StateSyncBatch>>(),
            AllocationContexts.State,
            ctx.Resolve<ISyncPeerPool>(),
            ctx.Resolve<ISyncConfig>(),
            ctx.Resolve<ILogManager>()))
            .AsSelf()
            .SingleInstance();
    }

    private static void ConfigureSingletonSyncFeed<TBatch, TFeed, TDownloader, TAllocationStrategy>(ContainerBuilder serviceCollection) where TFeed : class, ISyncFeed<TBatch> where TDownloader : class, ISyncDownloader<TBatch> where TAllocationStrategy : class, IPeerAllocationStrategyFactory<TBatch> => serviceCollection
            .AddSingleton<ISyncFeed<TBatch>, TFeed>()
            .AddSingleton<SyncFeedComponent<TBatch>>()
            .AddSingleton<ISyncDownloader<TBatch>, TDownloader>()
            .AddSingleton<IPeerAllocationStrategyFactory<TBatch>, TAllocationStrategy>()
            .AddSingleton<SyncDispatcher<TBatch>>();

}
