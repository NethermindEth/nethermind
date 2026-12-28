// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Api;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Network;

namespace Nethermind.Init.Modules;

public static class ContainerBuilderExtensions
{
    /// <summary>
    /// Register some set of component that is meant to expose `INetworkStorage`.
    /// These are stored outside of rocksdb using `SimpleFilePublicKeyDb`.
    /// </summary>
    /// <param name="builder">The container builder</param>
    /// <param name="dbName">Service key</param>
    /// <param name="storePath">Path relative to BaseDbPath to store db</param>
    /// <returns></returns>
    public static ContainerBuilder AddNetworkStorage(this ContainerBuilder builder, string dbName, string storePath) => builder
            .AddKeyedSingleton<IFullDb>(dbName, ctx =>
            {
                ILogManager logManager = ctx.Resolve<ILogManager>();
                IInitConfig initConfig = ctx.Resolve<IInitConfig>();

                return initConfig.DiagnosticMode == DiagnosticMode.MemDb
                    ? new MemDb(dbName)
                    : new SimpleFilePublicKeyDb(dbName, storePath.GetApplicationResourcePath(initConfig.BaseDbPath),
                        logManager);
            })
            .AddKeyedSingleton<IDb>(dbName, ctx => ctx.ResolveKeyed<IFullDb>(dbName))
            .AddKeyedSingleton<INetworkStorage>(dbName, ctx =>
            {
                ILogManager logManager = ctx.Resolve<ILogManager>();
                IFullDb db = ctx.ResolveKeyed<IFullDb>(dbName);
                return new NetworkStorage(db, logManager);
            });

    // Note: The convention for `dbName` is that it is camelCase.
    // this is not necessarily true for plugins. More importantly, this is also the path. Use the overloads taking `keyName`
    // for more explicit params.
    public static ContainerBuilder AddDatabase(this ContainerBuilder builder, string dbName) => builder
        .AddDatabase(dbName, GetTitleDbName(dbName), dbName);

    public static ContainerBuilder AddDatabase(this ContainerBuilder builder, string dbName, Action<DbSettings>? configure) => builder
        .AddDatabase(dbName, GetTitleDbName(dbName), dbName, configure);

    // The overloads without `configure` stay so that plugins compiled against them keep binding.
    public static ContainerBuilder AddDatabase(this ContainerBuilder builder, string keyName, string dbName, string path) => builder
        .AddDatabase(keyName, dbName, path, null);

    public static ContainerBuilder AddDatabase(this ContainerBuilder builder, string keyName, string dbName, string path, Action<DbSettings>? configure) => builder
        .AddKeyedSingleton<IDb>(keyName, (ctx) =>
        {
            DbSettings settings = new(dbName, path);
            configure?.Invoke(settings);
            return ctx.Resolve<IDbFactory>().CreateDb(settings);
        });

    public static ContainerBuilder AddColumnDatabase<T>(this ContainerBuilder builder, string dbName, Action<DbSettings>? configure = null) where T : struct, Enum
    {
        builder
            .AddSingleton<IColumnsDb<T>>((ctx) =>
            {
                DbSettings settings = new(GetTitleDbName(dbName), dbName);
                configure?.Invoke(settings);
                return ctx.Resolve<IDbFactory>().CreateColumnsDb<T>(settings);
            });

        // Externally owned, as the columns DB above owns the instance. A second owner would close it while services
        // created before this one, such as the deferred block-data writer, still write to it.
        builder.Register<ITunableDb>(ctx => ctx.Resolve<IColumnsDb<T>>() as ITunableDb ?? new NoopTunableDb())
            .Named<ITunableDb>(dbName)
            .SingleInstance()
            .ExternallyOwned();

        return builder;
    }

    internal static string GetTitleDbName(string dbName) => char.ToUpper(dbName[0]) + dbName[1..];
}
