// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using Autofac;
using Autofac.Core;
using Autofac.Features.AttributeFilters;
using Nethermind.Api;
using Nethermind.Api.Steps;
using Nethermind.Blockchain.FlatFiles;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Db.LogIndex;
using Nethermind.Facade.Find;
using Nethermind.History;
using Nethermind.Init.Steps;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Repositories;
using Nethermind.TxPool;

namespace Nethermind.Init.Modules;

public class BlockTreeModule(IReceiptConfig receiptConfig, ILogIndexConfig logIndexConfig, IHistoryConfig historyConfig, IInitConfig initConfig) : Autofac.Module
{
    protected override void Load(ContainerBuilder builder)
    {
        builder
            .AddSingleton<IHeaderStore, HeaderStore>()
            .AddSingleton<IHeaderFinder>(c => c.Resolve<IHeaderStore>())
            .AddSingleton<IBlockStore, IDb, TieredBlockDataStore, IHeaderDecoder, IDeferredBlockDataWriter, IStatePersistenceBarrier>(CreateBlockStore)
            .AddSingleton<IDeferredBlockDataWriter>(CreateDeferredWriter)
            .AddSingleton<IReceiptMigrationStore, PersistentReceiptStorage>()
            .Bind<IReceiptStorage, IReceiptMigrationStore>()
            .AddSingleton<IBadBlockStore, IDb, IInitConfig, IHeaderDecoder, ILogManager>(CreateBadBlockStore)
            .AddSingleton<IBlockAccessListStore, TieredBlockDataStore, IDeferredBlockDataWriter, IStatePersistenceBarrier>(CreateBalStore)
            .AddSingleton<IChainLevelInfoRepository, ChainLevelInfoRepository>()
            .AddSingleton<IBlobTxStorage, BlobTxStorage>()
            .AddSingleton<IBlobCustodyTracker, BlobCustodyTracker>()
            .AddSingleton<IReceiptsRecovery, IEthereumEcdsa, ISpecProvider, IReceiptConfig>((ecdsa, specProvider, receiptConfig) =>
                new ReceiptsRecovery(ecdsa, specProvider, !receiptConfig.CompactReceiptStore)
            )
            .AddSingleton<IReceiptsRootCalculator, ReceiptsRootCalculator>()
            .AddSingleton<FullInfoReceiptFinder>()
            .Bind<IReceiptFinder, FullInfoReceiptFinder>()
            // Defaults to whatever the unkeyed finder is (not FullInfoReceiptFinder directly), so an override of
            // IReceiptFinder — a plugin's or a test's — propagates here. With derivation on,
            // ReceiptRegenerationModule replaces this registration with a wrapper around the same unkeyed finder.
            .AddKeyedSingleton<IReceiptFinder>(IReceiptFinder.RegenerableKey, ctx => ctx.Resolve<IReceiptFinder>())
            .AddSingleton<IHistoryPruner, HistoryPruner>()
            .AddSingleton<BlockAccessListServingWindow>()
            .AddSingleton<BlockTreeMutationLock>()
            .AddSingleton<ISyncPivotStore, SyncPivotStore>()
            .AddSingleton<IBlockTree, BlockTree>()
            .AddSingleton<IStateHeaderProvider, ReorgDepthStateHeaderProvider>()
            .Bind<IBlockFinder, IBlockTree>()
            .AddSingleton<IBlockTreeHealer, IBlockTree>((bt) => (IBlockTreeHealer)bt)
            .AddSingleton<IReadOnlyBlockTree, IBlockTree>((bt) => bt.AsReadOnly());

        AddTieredStore(builder, DbNames.Blocks, "blocks", bareHashFallback: true, static pruner => new BlockHistoryCutoff(pruner), static ctx => ctx.ResolveKeyed<IDb>(DbNames.Blocks),
            static _ => FlatFileValueCopier.Instance);
        AddTieredStore(builder, DbNames.Receipts, "receipts", bareHashFallback: true, static pruner => new BlockHistoryCutoff(pruner),
            static ctx => ctx.Resolve<IColumnsDb<ReceiptsColumns>>().GetColumnDb(ReceiptsColumns.Blocks),
            CreateReceiptConverter);
        AddTieredStore(builder, DbNames.BlockAccessLists, "blockAccessLists", bareHashFallback: false, static pruner => new BlockAccessListHistoryCutoff(pruner), static ctx => ctx.ResolveKeyed<IDb>(DbNames.BlockAccessLists),
            static _ => FlatFileValueCopier.Instance);

        // Registered to LOSE: this module loads after FlatWorldStateModule, and Autofac's default is
        // last-registration-wins, so a plain registration here would silently beat the flat-history module's
        // SlicedReceiptRetention and turn the whole retention half of that feature into a no-op.
        builder.RegisterInstance(NullPrunedReceiptRetention.Instance)
            .As<IPrunedReceiptRetention>()
            .ExternallyOwned()
            .PreserveExistingDefaults();

        builder.Register(ctx => ctx.Resolve<IReceiptStorage>() as IReceiptPruner
                ?? throw new DependencyResolutionException("The configured receipt storage must implement IReceiptPruner or register a separate IReceiptPruner."))
            .As<IReceiptPruner>()
            .ExternallyOwned()
            .PreserveExistingDefaults();

        builder.AddSingleton<ILogIndexBuilder, LogIndexBuilder>()
            .AddDecorator<ILogIndexConfig>((ctx, config) =>
            {
                IPruningConfig pruningConfig = ctx.Resolve<IPruningConfig>();
                config.MaxReorgDepth ??= pruningConfig.PruningBoundary;
                return config;
            });

        builder.AddSingleton<IRpcLogFinder, RangeLimitedLogFinder>();

        if (logIndexConfig.Enabled)
        {
            builder
                .AddSingleton<ILogIndexStorage, LogIndexStorage>()
                .AddSingleton<ILogFinder, IndexedLogFinder>();
        }
        else
        {
            builder
                .AddSingleton<ILogIndexStorage, DisabledLogIndexStorage>()
                .AddSingleton<ILogFinder, LogFinder>();
        }

        if (!historyConfig.FlatFiles)
        {
            ThrowIfFlatFilesWereDisabled();
        }
        else if (initConfig.DiagnosticMode != DiagnosticMode.ReadOnlyDb)
        {
            builder.AddStep(typeof(StartMovingHistory));
        }

        if (!receiptConfig.StoreReceipts)
        {
            builder.AddSingleton<IReceiptMigrationStore>(NullReceiptStorage.Instance);
        }
    }

    private string HistoryDirectory => "history".GetApplicationResourcePath(initConfig.BaseDbPath);

    /// <summary>Registers the tiered store of one kind of data, with its flat file store and cutoff, all keyed by <paramref name="name"/>.</summary>
    private void AddTieredStore(ContainerBuilder builder, string name, string directoryName, bool bareHashFallback, Func<Lazy<IHistoryPruner>, IHistoryCutoff> createCutoff, Func<IComponentContext, IDb> resolveDb,
        Func<IComponentContext, IFlatFileValueConverter> resolveConverter) =>
        builder
            .AddKeyedSingleton<FlatFileStore>(name, _ => OpenFlatFileStore(directoryName))
            .AddKeyedSingleton<IFlatFileStore>(name, ctx => GetFlatFileStore(ctx, name))
            .AddKeyedSingleton<IHistoryCutoff>(name, ctx => createCutoff(ctx.Resolve<Lazy<IHistoryPruner>>()))
            .AddKeyedSingleton<TieredBlockDataStore>(name, ctx => new TieredBlockDataStore(name, resolveDb(ctx), bareHashFallback, ctx.ResolveKeyed<IFlatFileStore>(name), resolveConverter(ctx), ctx.Resolve<ISyncPivotStore>(),
                ctx.Resolve<IChainLevelInfoRepository>(), ctx.ResolveKeyed<IHistoryCutoff>(name), ctx.Resolve<ILogManager>()));

    private IFlatFileValueConverter CreateReceiptConverter(IComponentContext ctx)
    {
        if (!receiptConfig.CompactReceiptStore || !receiptConfig.StoreTxHashes) return FlatFileValueCopier.Instance;

        return new ReceiptTxHashesConverter(ctx.Resolve<Lazy<IBlockStore>>());
    }

    // Its database writes stay in memory, so the files must not change either.
    private bool FlatFilesAreReadOnly => initConfig.DiagnosticMode == DiagnosticMode.ReadOnlyDb;

    private IFlatFileStore GetFlatFileStore(IComponentContext ctx, string name)
    {
        if (!historyConfig.FlatFiles) return NullFlatFileStore.Instance;

        FlatFileStore flatFiles = ctx.ResolveKeyed<FlatFileStore>(name);
        return FlatFilesAreReadOnly ? new ReadOnlyFlatFileStore(flatFiles) : flatFiles;
    }

    private FlatFileStore OpenFlatFileStore(string directoryName) =>
        new(Path.Combine(HistoryDirectory, directoryName), historyConfig.FlatFilesCompression, FlatFileStore.MaxOpenFiles, FlatFilesAreReadOnly ? FileAccess.Read : FileAccess.ReadWrite);

    private void ThrowIfFlatFilesWereDisabled()
    {
        if (Directory.Exists(HistoryDirectory) && Directory.EnumerateFiles(HistoryDirectory, "*" + FlatFileStore.FileExtension, SearchOption.AllDirectories).Any())
        {
            throw new InvalidConfigurationException(
                $"{HistoryDirectory} holds history in flat files, which cannot be read with {nameof(IHistoryConfig.FlatFiles)} disabled. Enable it, or resync with an empty database.",
                ExitCodes.ConflictingConfigurations);
        }
    }

    // Activate the DBs and files the writer targets before the writer itself, so Autofac's reverse-activation-order
    // disposal drains the writer (flushing queued writes) before it closes them.
    private IDeferredBlockDataWriter CreateDeferredWriter(IComponentContext ctx)
    {
        if (receiptConfig.DeferredPersistence)
        {
            ctx.ResolveKeyed<IDb>(DbNames.Blocks);
            ctx.ResolveKeyed<IDb>(DbNames.Headers);
            ctx.ResolveKeyed<IDb>(DbNames.BlockNumbers);
            ctx.ResolveKeyed<IDb>(DbNames.BlockAccessLists);
            ctx.Resolve<IColumnsDb<ReceiptsColumns>>();
            ctx.ResolveKeyed<TieredBlockDataStore>(DbNames.Blocks);
            ctx.ResolveKeyed<TieredBlockDataStore>(DbNames.Receipts);
            ctx.ResolveKeyed<TieredBlockDataStore>(DbNames.BlockAccessLists);
        }
        return new DeferredBlockDataWriter(receiptConfig.DeferredPersistence, receiptConfig.MaxDeferredWrites, ctx.Resolve<ILogManager>(), ctx.Resolve<IStatePersistenceBarrier>());
    }

    private IBlockStore CreateBlockStore([KeyFilter(DbNames.Blocks)] IDb blocksDb, [KeyFilter(DbNames.Blocks)] TieredBlockDataStore blocks, IHeaderDecoder headerDecoder, IDeferredBlockDataWriter deferredWriter, IStatePersistenceBarrier persistenceBarrier) =>
        new BlockStore(blocksDb, blocks, headerDecoder, deferredWriter: deferredWriter, persistenceBarrier: persistenceBarrier);

    private IBadBlockStore CreateBadBlockStore([KeyFilter(DbNames.BadBlocks)] IDb badBlockDb, IInitConfig initConfig, IHeaderDecoder headerDecoder, ILogManager logManager) =>
        new BadBlockStore(badBlockDb, initConfig.BadBlocksStored ?? 100, headerDecoder, logManager: logManager);

    private IBlockAccessListStore CreateBalStore([KeyFilter(DbNames.BlockAccessLists)] TieredBlockDataStore bals, IDeferredBlockDataWriter deferredWriter, IStatePersistenceBarrier persistenceBarrier) =>
        new BlockAccessListStore(bals, deferredWriter: deferredWriter, persistenceBarrier: persistenceBarrier);
}
