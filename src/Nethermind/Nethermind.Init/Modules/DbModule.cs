// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Db.Rpc;
using Nethermind.JsonRpc.Client;
using Nethermind.Logging;
using Nethermind.Serialization.Json;

namespace Nethermind.Init.Modules;

/// <summary>
/// Declares the default database and some classes for utility functions.
/// Additional databases can be added by plugin using the <see cref="ContainerBuilderExtensions.AddDatabase"/> or
/// <see cref="ContainerBuilderExtensions.AddColumnDatabase{T}"/> DSL. These just create a keyed <see cref="IDb"/>,
/// so plugins can override individual database separately. To override all, replace <see cref="IDbFactory"/>.
/// These are all lazy as usual and no database is created until a service that require them is created.
/// </summary>
/// <param name="initConfig"></param>
/// <param name="receiptConfig"></param>
/// <param name="syncConfig"></param>
public class DbModule(
    IInitConfig initConfig,
    IReceiptConfig receiptConfig,
    ISyncConfig syncConfig
) : Module
{
    protected override void Load(ContainerBuilder builder)
    {
        builder
            .AddSingleton<IRocksDbConfigFactory, RocksDbConfigFactory>()
            .AddSingleton<IDbFactory, RocksDbFactory>()
            .AddSingleton<IDbProvider, DbProvider>()
            .AddScoped<IReadOnlyDbProvider, IDbProvider>((dbProvider) => dbProvider.AsReadOnly(false))

            // Allow requesting keyed specialization instead of `IDb`.
            .AddKeyedAdapter<IKeyValueStore, IDb>((db) => db)
            .AddKeyedAdapter<IDbMeta, IDb>((db) => db)
            .AddKeyedAdapter<ITunableDb, IDb>((db) =>
            {
                if (db is ITunableDb tunableDb) return tunableDb;
                return new NoopTunableDb();
            })
            .AddKeyedAdapter<IReadOnlyKeyValueStore, IKeyValueStore>((kv) => kv)
            .AddKeyedAdapter<ISortedKeyValueStore, IKeyValueStore>((key, kv) =>
            {
                if (kv is not ISortedKeyValueStore sortedKeyValue)
                    throw new InvalidOperationException($"{nameof(IKeyValueStore)}:{key} is not of type {nameof(ISortedKeyValueStore)}");
                return sortedKeyValue;
            })

            .AddDatabase(DbNames.State)
            .AddDatabase(DbNames.Code)
            .AddDatabase(DbNames.Metadata, RefuseMetadataAfterRepair)
            .AddDatabase(DbNames.BlockNumbers, RefuseToOpenAfterRepair)
            .AddDatabase(DbNames.BadBlocks)
            .AddDatabase(DbNames.Blocks, RefuseToOpenAfterRepair)
            .AddDatabase(DbNames.Headers, RefuseToOpenAfterRepair)
            .AddDatabase(DbNames.BlockInfos, RefuseToOpenAfterRepair)
            .AddDatabase(DbNames.BlockAccessLists)

            .AddColumnDatabase<ReceiptsColumns>(DbNames.Receipts, RefuseToOpenAfterRepair)
            .AddColumnDatabase<BlobTxsColumns>(DbNames.BlobTransactions)

            .AddSingleton<HyperClockCacheWrapper>((ctx) => new HyperClockCacheWrapper(ctx.Resolve<IDbConfig>().SharedBlockCacheSize))
            ;

        switch (initConfig.DiagnosticMode)
        {
            case DiagnosticMode.MemDb:
                builder.AddSingleton<IDbFactory, MemDbFactory>();
                break;
            case DiagnosticMode.RpcDb:
                builder.AddDecorator<IDbFactory>(CreateRpcDbFactory);
                break;
            case DiagnosticMode.ReadOnlyDb:
                builder.AddDecorator<IDbFactory, ReadOnlyDbFactory>();
                break;
        }

        // Change receipt db to readonlycolumndb if receipt is disabled
        bool useReceiptsDb = receiptConfig.StoreReceipts || syncConfig.DownloadReceiptsInFastSync;
        if (!useReceiptsDb)
        {
            builder.AddSingleton<IColumnsDb<ReceiptsColumns>>((_) => new ReadOnlyColumnsDb<ReceiptsColumns>(new MemColumnsDb<ReceiptsColumns>(), false));
        }

    }

    private static void RefuseToOpenAfterRepair(DbSettings settings) => settings.RefuseToOpenAfterRepair = true;

    // Repair can drop a delete and so bring back an old "bodies complete" next to a newer sync pivot. With the whole
    // DB gone the node walks the old headers and bodies again, so unlike the block-tree DBs this one does not need a resync.
    private static void RefuseMetadataAfterRepair(DbSettings settings)
    {
        settings.RefuseToOpenAfterRepair = true;
        settings.RepairRefusalAdvice =
            "which can lose sync, history pruning and log index progress, or bring back old values of it. " +
            "Delete the whole directory of this DB to make sync check the old headers and bodies again. " +
            "If LogIndex.Enabled is true, also set LogIndex.Reset to true for that one start. " +
            "Restarting once with --force-resync also works, but deletes the other databases too.";
    }

    private IDbFactory CreateRpcDbFactory(
        IComponentContext ctx,
        IDbFactory baseDbFactory)
    {
        IJsonSerializer jsonSerializer = ctx.Resolve<IJsonSerializer>();
        ILogManager logManager = ctx.Resolve<ILogManager>();

        RpcDbFactory rpcDbFactory = new(
            baseDbFactory,
            jsonSerializer,
            new BasicJsonRpcClient(
                new Uri(initConfig.RpcDbUrl),
                jsonSerializer,
                logManager
            ), logManager);
        return rpcDbFactory;
    }

    private class ReadOnlyDbFactory(IDbFactory baseDbFactory) : IDbFactory
    {
        public IDb CreateDb(DbSettings dbSettings) => baseDbFactory.CreateDb(dbSettings).AsReadOnly(true);

        public IColumnsDb<T> CreateColumnsDb<T>(DbSettings dbSettings) where T : struct, Enum => baseDbFactory.CreateColumnsDb<T>(dbSettings).CreateReadOnly(true);
    }

}
