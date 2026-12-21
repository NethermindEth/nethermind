// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Core;
using Autofac.Features.AttributeFilters;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Historical;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Db.LogIndex;
using Nethermind.Facade.Find;
using Nethermind.History;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Repositories;
using Nethermind.TxPool;

namespace Nethermind.Init.Modules;

public class BlockTreeModule(IReceiptConfig receiptConfig, ILogIndexConfig logIndexConfig) : Autofac.Module
{
    protected override void Load(ContainerBuilder builder)
    {
        builder
            .AddSingleton<IHeaderStore, HeaderStore>()
            .AddSingleton<IHeaderFinder>(c => c.Resolve<IHeaderStore>())
            .AddSingleton<IBlockStore, IDb, IHistoricalBlobStore, IHeaderDecoder, IDeferredBlockDataWriter, IStatePersistenceBarrier>(CreateBlockStore)
            .AddSingleton<IDeferredBlockDataWriter>(CreateDeferredWriter)
            .AddSingleton<IReceiptMigrationStore, PersistentReceiptStorage>()
            .Bind<IReceiptStorage, IReceiptMigrationStore>()
            .AddSingleton<IBadBlockStore, IDb, IInitConfig, IHeaderDecoder, ILogManager>(CreateBadBlockStore)
            .AddSingleton<IBlockAccessListStore, IDb, IHistoricalBlobStore, IDeferredBlockDataWriter, IStatePersistenceBarrier>(CreateBalStore)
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
            .AddKeyedSingleton<IHistoricalBlobStore>(DbNames.Blocks, NullHistoricalBlobStore.Instance)
            .AddKeyedSingleton<IHistoricalBlobStore>(DbNames.Receipts, NullHistoricalBlobStore.Instance)
            .AddKeyedSingleton<IHistoricalBlobStore>(DbNames.BlockAccessLists, NullHistoricalBlobStore.Instance)
            .AddSingleton<IBlockTree, BlockTree>()
            .AddSingleton<IStateHeaderProvider, ReorgDepthStateHeaderProvider>()
            .Bind<IBlockFinder, IBlockTree>()
            .AddSingleton<IBlockTreeHealer, IBlockTree>((bt) => (IBlockTreeHealer)bt)
            .AddSingleton<IReadOnlyBlockTree, IBlockTree>((bt) => bt.AsReadOnly());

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

        if (!receiptConfig.StoreReceipts)
        {
            builder.AddSingleton<IReceiptMigrationStore>(NullReceiptStorage.Instance);
        }
    }

    // Activate the DBs the writer targets before the writer itself, so Autofac's reverse-activation-order
    // disposal drains the writer (flushing queued writes) before it closes those DBs.
    private IDeferredBlockDataWriter CreateDeferredWriter(IComponentContext ctx)
    {
        if (receiptConfig.DeferredPersistence)
        {
            ctx.ResolveKeyed<IDb>(DbNames.Blocks);
            ctx.ResolveKeyed<IDb>(DbNames.Headers);
            ctx.ResolveKeyed<IDb>(DbNames.BlockNumbers);
            ctx.ResolveKeyed<IDb>(DbNames.BlockAccessLists);
            ctx.Resolve<IColumnsDb<ReceiptsColumns>>();
        }
        return new DeferredBlockDataWriter(receiptConfig.DeferredPersistence, receiptConfig.MaxDeferredWrites, ctx.Resolve<ILogManager>(), ctx.Resolve<IStatePersistenceBarrier>());
    }

    private IBlockStore CreateBlockStore([KeyFilter(DbNames.Blocks)] IDb blocksDb, [KeyFilter(DbNames.Blocks)] IHistoricalBlobStore historicalBlocks, IHeaderDecoder headerDecoder, IDeferredBlockDataWriter deferredWriter, IStatePersistenceBarrier persistenceBarrier) =>
        new BlockStore(blocksDb, historicalBlocks, headerDecoder, deferredWriter: deferredWriter, persistenceBarrier: persistenceBarrier);

    private IBadBlockStore CreateBadBlockStore([KeyFilter(DbNames.BadBlocks)] IDb badBlockDb, IInitConfig initConfig, IHeaderDecoder headerDecoder, ILogManager logManager) =>
        new BadBlockStore(badBlockDb, initConfig.BadBlocksStored ?? 100, headerDecoder, logManager: logManager);

    private IBlockAccessListStore CreateBalStore([KeyFilter(DbNames.BlockAccessLists)] IDb balDb, [KeyFilter(DbNames.BlockAccessLists)] IHistoricalBlobStore historicalBals, IDeferredBlockDataWriter deferredWriter, IStatePersistenceBarrier persistenceBarrier) =>
        new BlockAccessListStore(balDb, historicalBals, deferredWriter: deferredWriter, persistenceBarrier: persistenceBarrier);
}
