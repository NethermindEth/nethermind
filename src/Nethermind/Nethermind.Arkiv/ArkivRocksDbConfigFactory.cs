// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Db.Rocks.Config;

namespace Nethermind.Arkiv;

/// <summary>Opens the plugin's database with the global RocksDB options: core declares per-table options for its own tables only, and a Debug build refuses a table without them.</summary>
public sealed class ArkivRocksDbConfigFactory(IRocksDbConfigFactory inner, IDbConfig config) : IRocksDbConfigFactory
{
    public IRocksDbConfig GetForDatabase(string? databaseName, string? columnName) =>
        string.Equals(databaseName, ArkivModule.DbName, StringComparison.OrdinalIgnoreCase)
            ? new PerTableDbConfig(config, databaseName, columnName, validate: false)
            : inner.GetForDatabase(databaseName, columnName);
}
