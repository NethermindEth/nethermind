// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using Nethermind.Db.Rocks.Config;
using Nethermind.Logging;
using Nethermind.RocksDbBindings;

namespace Nethermind.Db.Rocks;

/// <summary>One column family of a <see cref="ColumnsDb{T}"/>.</summary>
public class ColumnDb(RocksDbInstance instance, string name, IRocksDbConfig config, ILogManager logManager)
    : DbOnTheRocks(instance, instance.Db.GetColumnFamily(name), name, config, logManager), ISstIngestible
{
    private static readonly IngestExternalFileOptions IngestOptions = new IngestExternalFileOptions()
        .SetMoveFiles(true)
        .SetAllowGlobalSeqno(true)
        .SetAllowBlockingFlush(true);

    /// <summary>
    /// Clearing a single column family is not supported; it shares the underlying database with the other columns.
    /// </summary>
    /// <exception cref="NotSupportedException">Always thrown; clearing a single column family is not supported.</exception>
    public override void Clear() => throw new NotSupportedException();

    public ISstIngestWriteBatch StartSstIngestBatch(bool indexed = false, int splitPrefixBits = 0) => new SstIngestWriteBatch(this, indexed, splitPrefixBits);

    public string IngestStagingDir => Path.Combine(_instance.FullPath, "sst_ingest");

    internal ILogger Logger => _logger;

    internal ColumnFamilyOptions WriterOptions() =>
        _instance.GetColumnFamilyOptions(Name)
            ?? throw new InvalidOperationException($"No column family options registered for column {Name}");

    /// <summary>Ingests <paramref name="files"/> into the column family in one atomic call, moving them into the database.</summary>
    internal void IngestFiles(List<string> files)
    {
        try
        {
            _db.IngestExternalFiles([.. files], IngestOptions, _columnFamily);
        }
        catch (RocksDbException e)
        {
            HandleFatalDbError(e);
            throw;
        }
    }
}
