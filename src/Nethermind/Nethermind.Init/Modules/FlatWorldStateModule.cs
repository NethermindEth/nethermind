// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Abstractions;
using Autofac;
using Nethermind.Api.Monitoring;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Blockchain.FullPruning;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core.Exceptions;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Db.Rocks.Config;
using Nethermind.State.Flat.History.Changesets;
using Nethermind.Core.Container;
using Nethermind.Init.Steps;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules.Admin;
using Nethermind.Logging;
using Nethermind.Api;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.ScopeProvider;
using Nethermind.State.Flat.PersistedSnapshots.Storage;
using Nethermind.State.Flat.Sync;
using Nethermind.State.Flat.Sync.Snap;

namespace Nethermind.Init.Modules;

public class FlatWorldStateModule(IFlatDbConfig flatDbConfig) : Module
{
    private const string VerifyTrieDirectory = "verify-trie";
    private const string PersistedSnapshotDirectory = "persistedSnapshot";
    private const string TrieNodeLogDirectory = "flatTrieNodeLog";

    protected override void Load(ContainerBuilder builder)
    {
        builder

            // Implementation of nethermind interfaces
            .AddSingleton<FlatStateReader>()
            .AddSingleton<FlatWorldStateManager>()
            .AddSingleton<SnapFlatStateServer>()
            .AddSingleton<FlatTrieVerifier, IFlatDbManager, IPersistence, ILogManager, IInitConfig, IComponentContext>((flatDbManager, persistence, logManager, initConfig, ctx) =>
                new FlatTrieVerifier(flatDbManager, persistence, logManager, VerifyTrieDirectory.GetApplicationResourcePath(initConfig.BaseDbPath), ctx.ResolveOptionalKeyed<IDb>(DbNames.Code)))
            .AddSingleton<FlatStateBoundary>()

            // Stub out the pruning trie store admin RPC with a disabled response.
            .AddSingleton<PruningTrieStateAdminRpcModuleStub>()

            // The actual flatDb components
            .AddSingleton<IFlatDbManager>((ctx) => new FlatDbManager(
                ctx.Resolve<IResourcePool>(),
                ctx.Resolve<IProcessExitSource>(),
                ctx.Resolve<INodeRecordBuffer>(),
                ctx.Resolve<ISnapshotCompactor>(),
                ctx.Resolve<ISnapshotRepository>(),
                ctx.Resolve<IPersistenceManager>(),
                ctx.Resolve<IPersistedSnapshotLoader>(),
                ctx.Resolve<IFlatDbConfig>(),
                ctx.Resolve<IBlocksConfig>(),
                ctx.Resolve<ILogManager>(),
                ctx.Resolve<IMetricsConfig>().EnableDetailedMetric,
                ctx.Resolve<FlatTrieLayout>()))
            .AddSingleton<FlatSyncState>()
            .AddSingleton<IResourcePool, ResourcePool>()
            .AddSingleton<INodeRecordBuffer, IFlatDbConfig>(c => new NodeRecordBuffer(c.TrieNodeLogEnabled ? 0 : c.CompressedNodeRecordBufferMemoryBudget, NodeRecordBuffer.DefaultGenerationBytes))
            .AddSingleton<ICompactionSchedule, CompactionSchedule>()
            .AddSingleton<ISnapshotCompactor, SnapshotCompactor>()
            .AddSingleton<IPersistenceManager, PersistenceManager>()
            .AddSingleton<IArenaManager, IFlatDbConfig, IInitConfig, ILogManager>((cfg, initConfig, logManager) =>
            {
                string basePath = PersistedSnapshotDirectory.GetApplicationResourcePath(initConfig.BaseDbPath);
                return new ArenaManager(Path.Combine(basePath, "arena"), cfg, logManager);
            })
            .AddSingleton<BlobArenaManager, IFlatDbConfig, IInitConfig>((cfg, initConfig) =>
            {
                string basePath = PersistedSnapshotDirectory.GetApplicationResourcePath(initConfig.BaseDbPath);
                return new BlobArenaManager(
                    Path.Combine(basePath, "blob"),
                    cfg.ArenaFileSizeBytes);
            })
            .AddSingleton<IPersistedSnapshotCompactor, PersistedSnapshotCompactor>()
            .AddSingleton<ISnapshotRepository, SnapshotRepository>()
            .AddSingleton<IPersistedSnapshotLoader, PersistedSnapshotLoader>()
            .AddSingleton<ITrieWarmer>(flatDbConfig.TrieWarmerWorkerCount == 0
                ? _ => new NoopTrieWarmer()
                : ctx => ctx.Resolve<TrieWarmer>())
            .AddSingleton<TrieWarmer>()
            .Add<FlatOverridableWorldScope>()

            // Sync components
            .AddSingleton<FlatSnapTrieFactory>()
            .AddSingleton<TrieReassembler>()
            .AddSingleton<FlatBalHealing>()
            .AddSingleton<IFlatStateRootIndex>((ctx) => new FlatStateRootIndex(
                ctx.Resolve<IBlockTree>(),
                ctx.Resolve<ISyncConfig>().SnapServingMaxDepth))
            .AddSingleton<FlatTreeSyncStore, IPersistence, IPersistenceManager, ILogManager, FlatTrieVerifier, FlatSyncState, IComponentContext>(
                (persistence, persistenceManager, logManager, trieVerifier, syncState, ctx) =>
                    new FlatTreeSyncStore(persistence, persistenceManager, logManager, ctx.ResolveOptional<IHistoryPivotSeeder>(), trieVerifier, syncState,
                        ctx.Resolve<IColumnsDb<FlatDbColumns>>()))
            .AddSingleton<FlatFullStateFinder>()

            // Persistences
            .AddColumnDatabase<FlatDbColumns>(DbNames.Flat, static settings => settings.PersistRepairMarkerUntilAcknowledged = true)
            .AddDecorator<IColumnsDb<FlatDbColumns>>(static (ctx, main) =>
            {
                if (!ctx.Resolve<IFlatDbConfig>().SplitStorageInstance)
                {
                    if (SplitColumnsDb<FlatDbColumns>.IsSplit(main, FlatDbColumns.Metadata))
                        throw new InvalidOperationException($"The flat DB keeps its storage columns in a second instance; enable FlatDb.{nameof(IFlatDbConfig.SplitStorageInstance)}.");
                    return main;
                }

                IColumnsDb<FlatDbColumns> heavy = ctx.Resolve<IDbFactory>().CreateColumnsDb<FlatDbColumns>(
                    new DbSettings(ContainerBuilderExtensions.GetTitleDbName(DbNames.Flat), DbNames.Flat + "_storage") { PersistRepairMarkerUntilAcknowledged = true });
                return SplitColumnsDb<FlatDbColumns>.Open(main, heavy, [FlatDbColumns.Storage, FlatDbColumns.StorageNodes], FlatDbColumns.Metadata);
            })
            .AddKeyedSingleton<IDb>(DbNames.PersistedSnapshotCatalog, ctx => ctx
                .Resolve<IDbFactory>()
                .CreateDb(new DbSettings(
                    nameof(DbNames.PersistedSnapshotCatalog),
                    Path.Combine(PersistedSnapshotDirectory, "catalog"))))
            .AddSingleton<SnapshotCatalog>()
            .AddSingleton<ISnapshotCatalog>(ctx => ctx.Resolve<SnapshotCatalog>())
            .AddSingleton<ITrieNodeLog, IFlatDbConfig, IInitConfig, IColumnsDb<FlatDbColumns>, IFileSystem, ILogManager>((cfg, initConfig, db, fileSystem, logManager) =>
            {
                string basePath = TrieNodeLogDirectory.GetApplicationResourcePath(initConfig.BaseDbPath);
                // The log is recovered across restarts, keeping its deduplication window, unless it is now disabled or
                // its shard layout changed; then whatever the previous run left is merged into RocksDB first.
                if (!cfg.TrieNodeLogEnabled || !TrieNodeLog.MatchesOnDiskLayout(basePath, fileSystem, cfg))
                    TrieNodeLog.MergeAllOnDisk(basePath, fileSystem, db, logManager);
                return cfg.TrieNodeLogEnabled
                    ? new TrieNodeLog(basePath, fileSystem, db, cfg, logManager)
                    : NullTrieNodeLog.Instance;
            })
            .AddSingleton<FlatTrieLayout, IColumnsDb<FlatDbColumns>, IFlatDbConfig, ILogManager, IProcessExitSource>(
                static (db, config, logs, exit) => FlatTrieLayout.Resolve(db, config, logs, exit.Token))
            .AddSingleton<RocksDbPersistence>()
            .AddSingleton<FlatInTriePersistence>()
            .AddSingleton<HalfPathMigrationCursor>()
            .Add<CarryForwardCachingPersistence>()
            .Add<HalfPathFallbackPersistence>()
            .AddDecorator<IRocksDbConfigFactory, FlatRocksDbConfigAdjuster>()
            .AddSingleton<FlatLayoutResolver>()
            .Intercept<IFlatDbConfig>((config, ctx) =>
            {
                if (config.Layout == FlatLayout.Auto) ctx.Resolve<FlatLayoutResolver>().Resolve(config);
            })

            .AddSingleton<IPersistence, IFlatDbConfig, IProcessExitSource, ILogManager, IComponentContext>((flatDbConfig, exitSource, logManager, ctx) =>
            {
                IPersistence persistence = flatDbConfig.Layout switch
                {
                    FlatLayout.Flat => ctx.Resolve<RocksDbPersistence>(),
                    FlatLayout.FlatInTrie => ctx.Resolve<FlatInTriePersistence>(),
                    FlatLayout.PreimageFlatV1 or FlatLayout.PreimageFlat =>
                        new PreimageRocksdbPersistence(ctx.Resolve<IColumnsDb<FlatDbColumns>>(), logManager, flatDbConfig.Layout, ctx.Resolve<ITrieNodeLog>()),
                    _ => throw new NotSupportedException($"Unsupported layout {flatDbConfig.Layout}")
                };

                // Below the reader caches, so what they cache already includes the fallback.
                if (ctx.Resolve<HalfPathMigrationCursor>().Current is not null)
                    persistence = ctx.Resolve<HalfPathFallbackPersistence>(TypedParameter.From<IPersistence>(persistence));

                IPersistence cachedReader = new CachedReaderPersistence(persistence, exitSource, logManager);
                return flatDbConfig.EnableCarryForwardCache
                    ? ctx.Resolve<CarryForwardCachingPersistence>(TypedParameter.From<IPersistence>(cachedReader),
                        new NamedParameter("slotCapacity", flatDbConfig.CarryForwardSlotCapacity))
                    : cachedReader;
            })
            ;

        if (!flatDbConfig.EnableLongFinality)
        {
            builder
                .AddSingleton<ISnapshotCatalog>(NullSnapshotCatalog.Instance)
                .AddSingleton<IPersistedSnapshotLoader>(NullPersistedSnapshotLoader.Instance)
                .AddSingleton<IPersistedSnapshotCompactor>(NullPersistedSnapshotCompactor.Instance);
        }

        // Registered unconditionally so `nethermind import-flat-db` can always find it. Carrying
        // [StepCommand] keeps it out of a normal node start; it runs only when selected below or by name.
        builder
            .AddSingleton<Importer>()
            .AddStep(typeof(ImportFlatDb));

        if (flatDbConfig.ImportFromPruningTrieState)
            builder.SelectStepTarget(typeof(ImportFlatDb));

        // Registered unconditionally: a migration, once started, continues whether or not it is still configured.
        builder
            .AddSingleton<HalfPathMigrator>()
            .AddStep(typeof(PreparePruningTrieStateMigration))
            .AddStep(typeof(StartPruningTrieStateMigration));

        // Only pulls the state DB open during init; PruningTrieStoreModule still decides.
        if (flatDbConfig.DropPruningTrieState)
        {
            builder.AddStep(typeof(DropPruningTrieState));
        }

        builder.RegisterInstance(NullHistoricalTrieVisitor.Instance)
            .As<IHistoricalTrieVisitor>()
            .ExternallyOwned()
            .PreserveExistingDefaults();

        if (flatDbConfig.HistoryRetention == HistoryRetentionMode.Rolling && flatDbConfig.HistoryRetentionBlocks == 0)
        {
            throw new InvalidConfigurationException(
                "FlatDb.HistoryRetention is Rolling but FlatDb.HistoryRetentionBlocks is 0, so the window has no " +
                "size. Set the window size, or set FlatDb.HistoryRetention=None to retain history unbounded.", -1);
        }

        // The number alone used to select the windowed shape. Refusing here rather than inferring the mode keeps a
        // configuration written against that behaviour from silently becoming an unbounded archive.
        if (flatDbConfig.HistoryRetention != HistoryRetentionMode.Rolling && flatDbConfig.HistoryRetentionBlocks != 0)
        {
            throw new InvalidConfigurationException(
                $"FlatDb.HistoryRetentionBlocks is set to {flatDbConfig.HistoryRetentionBlocks} but " +
                $"FlatDb.HistoryRetention is {flatDbConfig.HistoryRetention}; the block count is the size of a " +
                "rolling window only. Set FlatDb.HistoryRetention=Rolling to keep the window, or unset the block count.", -1);
        }

        if (flatDbConfig.HistoryRetention == HistoryRetentionMode.SinceBlock && flatDbConfig.HistoryRetentionSinceBlock == 0)
        {
            throw new InvalidConfigurationException(
                "FlatDb.HistoryRetention is SinceBlock but FlatDb.HistoryRetentionSinceBlock is 0, which is genesis and " +
                "so the same as None. Set the first block to keep, or set FlatDb.HistoryRetention=None.", -1);
        }

        if (flatDbConfig.HistoryRetention != HistoryRetentionMode.SinceBlock && flatDbConfig.HistoryRetentionSinceBlock != 0)
        {
            throw new InvalidConfigurationException(
                $"FlatDb.HistoryRetentionSinceBlock is set to {flatDbConfig.HistoryRetentionSinceBlock} but " +
                $"FlatDb.HistoryRetention is {flatDbConfig.HistoryRetention}. Set FlatDb.HistoryRetention=SinceBlock " +
                "to start history there, or unset the block.", -1);
        }

        if (flatDbConfig.HistoryEnabled)
        {
            builder.AddModule(new FlatHistoryModule());
            if (flatDbConfig.HistoryTransactionIndexEnabled)
            {
                builder
                    .AddSingleton<IInlineCapturePolicy, InlineCapturePolicy>()
                    .AddSingleton<InlineChangesetCapture>()
                    .AddSingleton<IMainProcessingModule, InlineChangesetCaptureModule>();
            }
        }
        else if (flatDbConfig.IsHistoryWindowed()
            || !string.IsNullOrWhiteSpace(flatDbConfig.HistorySliceAddresses)
            || flatDbConfig.HistoryVerifyEveryBlock
            || flatDbConfig.ArchiveProofBuildEnabled
            || flatDbConfig.ArchiveProofServeEnabled
            || flatDbConfig.HistoryTransactionIndexEnabled
            || flatDbConfig.HistoryTransactionIndexRetrofitFromBlock != 0)
        {
            throw new InvalidConfigurationException(
                "FlatDb.HistoryRetention, FlatDb.HistorySliceAddresses, FlatDb.HistoryVerifyEveryBlock, " +
                "FlatDb.ArchiveProofBuildEnabled, FlatDb.ArchiveProofServeEnabled, FlatDb.HistoryTransactionIndexEnabled and " +
                "FlatDb.HistoryTransactionIndexRetrofitFromBlock all require FlatDb.HistoryEnabled: " +
                "with it off no history is captured, so these settings would be silently ignored. Enable FlatDb.HistoryEnabled or unset them.", -1);
        }
    }

    internal class PruningTrieStateAdminRpcModuleStub : IPruningTrieStateAdminRpcModule
    {
        public ResultWrapper<PruningStatus> admin_prune() => ResultWrapper<PruningStatus>.Success(PruningStatus.Disabled);
    }
}
