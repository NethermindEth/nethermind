// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Logging;
using Nethermind.State.Pbt.Migration;

namespace Nethermind.State.Pbt;

/// <summary>
/// Supplies the rocksdb config of the pbt database and its columns.
/// </summary>
/// <remarks>
/// <see cref="PerTableDbConfig"/> resolves per-column options from <see cref="IDbConfig"/> by naming
/// convention, and the pbt columns have no entries there: they live in <see cref="IPbtConfig"/>, so
/// the backend that owns them owns their tuning too. The per-table config is therefore built with
/// validation off, and the pbt options appended to it in increasing precedence: the shared ones, the
/// flat-entry or node-group ones, the column's own, then the group's additional ones, so that each
/// wins over the ones before it and all of them win over the global database options.
/// Like the flat account and storage columns, <see cref="PbtColumns.Accounts"/> and
/// <see cref="PbtColumns.Storages"/> get their own block caches carved out of
/// <see cref="IPbtConfig.BlockCacheSizeBudget"/> instead of competing in the shared one.
/// </remarks>
public sealed class PbtRocksDbConfigAdjuster(
    IRocksDbConfigFactory rocksDbConfigFactory,
    IDbConfig dbConfig,
    IPbtConfig pbtConfig,
    IDisposableStack disposeStack,
    ILogManager logManager)
    : IRocksDbConfigFactory
{
    private readonly ILogger _logger = logManager.GetClassLogger<PbtRocksDbConfigAdjuster>();

    public IRocksDbConfig GetForDatabase(string? databaseName, string? columnName)
    {
        // The migration's scratch genesis source has no IDbConfig entries either, so it takes the global options.
        if (databaseName == MigrationGenesisSource.DbName) return new PerTableDbConfig(dbConfig, databaseName, columnName, validate: false);
        if (databaseName != nameof(DbNames.Pbt)) return rocksDbConfigFactory.GetForDatabase(databaseName, columnName);

        IRocksDbConfig config = new PerTableDbConfig(dbConfig, databaseName, columnName, validate: false);
        return new AdjustedRocksdbConfig(
            config,
            pbtConfig.RocksDbOptions + ColumnRocksDbOptions(columnName),
            config.WriteBufferSize.GetValueOrDefault(),
            DedicatedBlockCache(columnName));
    }

    private string ColumnRocksDbOptions(string? columnName) => columnName switch
    {
        nameof(PbtColumns.Accounts) => FlatEntryRocksDbOptions(pbtConfig.AccountsRocksDbOptions),
        nameof(PbtColumns.Storages) => FlatEntryRocksDbOptions(pbtConfig.StoragesRocksDbOptions),
        nameof(PbtColumns.Codes) => FlatEntryRocksDbOptions(pbtConfig.CodesRocksDbOptions),
        nameof(PbtColumns.CodeLeaves) => FlatEntryRocksDbOptions(pbtConfig.CodeLeavesRocksDbOptions),
        nameof(PbtColumns.Metadata) => pbtConfig.MetadataRocksDbOptions,
        nameof(PbtColumns.AccountNodeGroups) or nameof(PbtColumns.CodeNodeGroups) or nameof(PbtColumns.StorageNodeGroups) or nameof(PbtColumns.TopNodeGroups)
            => pbtConfig.NodeGroupsRocksDbOptions + pbtConfig.NodeGroupsAdditionalRocksDbOptions,
        _ => "",
    };

    private string FlatEntryRocksDbOptions(string columnRocksDbOptions) =>
        pbtConfig.FlatEntriesRocksDbOptions + columnRocksDbOptions + pbtConfig.FlatEntriesAdditionalRocksDbOptions;

    private nint? DedicatedBlockCache(string? columnName)
    {
        double share = columnName switch
        {
            nameof(PbtColumns.Accounts) => 0.3,
            nameof(PbtColumns.Storages) => 0.7,
            _ => 0,
        };
        if (share == 0) return null;

        ulong cacheCapacity = (ulong)(pbtConfig.BlockCacheSizeBudget * share);
        if (cacheCapacity == 0)
            throw new InvalidConfigurationException(
                $"Block cache capacity must be greater than zero. Check Pbt.{nameof(IPbtConfig.BlockCacheSizeBudget)}.",
                ExitCodes.ForbiddenOptionValue);
        if (_logger.IsInfo) _logger.Info($"Setting {(cacheCapacity / 1UL.MiB):N0} MB of block cache to {columnName}");
        HyperClockCacheWrapper cacheWrapper = new(cacheCapacity);
        disposeStack.Push(cacheWrapper);
        return cacheWrapper.Handle;
    }
}
