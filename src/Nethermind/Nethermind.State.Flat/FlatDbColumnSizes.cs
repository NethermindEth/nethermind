// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Db;
using Nethermind.Logging;

namespace Nethermind.State.Flat;

/// <summary>Logs the on-disk size and estimated key count of each flat DB data column.</summary>
public static class FlatDbColumnSizes
{
    private static readonly FlatDbColumns[] Columns =
    [
        FlatDbColumns.Account,
        FlatDbColumns.Storage,
        FlatDbColumns.StateNodes,
        FlatDbColumns.StateTopNodes,
        FlatDbColumns.StorageNodes,
        FlatDbColumns.FallbackNodes,
    ];

    /// <param name="stage">When the sizes are taken, as the log line reads it, e.g. "at startup".</param>
    public static void Log(IColumnsDb<FlatDbColumns> db, ILogger logger, string stage)
    {
        if (!logger.IsInfo) return;
        foreach (FlatDbColumns column in Columns)
        {
            IDb columnDb = db.GetColumnDb(column);
            long size = columnDb.GatherMetric().Size;
            logger.Info($"Flat DB column {column} {stage}: {size / (double)(1L << 30):N2} GiB ({size:N0} bytes) in files, ~{columnDb.EstimatedCount:N0} keys");
        }
    }
}
