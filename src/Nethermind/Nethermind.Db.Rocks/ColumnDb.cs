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

    public ISstIngestWriteBatch StartSstIngestBatch(bool indexed = false) => new SstIngestWriteBatch(this, indexed);

    public string IngestStagingDir => Path.Combine(_instance.FullPath, "sst_ingest");

    internal ILogger Logger => _logger;

    internal ColumnFamilyOptions WriterOptions() =>
        _instance.GetColumnFamilyOptions(Name)
            ?? throw new InvalidOperationException($"No column family options registered for column {Name}");

    /// <summary>Ingests <paramref name="files"/> into the column family in one atomic call, moving them into the database.</summary>
    /// <param name="files">The files to ingest.</param>
    /// <param name="fileBytes">The size of the last file, to find the level it landed in.</param>
    /// <returns>The level the last file landed in, or -1 when it is not found, as when a compaction already moved it.</returns>
    internal int IngestFiles(IReadOnlyList<string> files, long fileBytes)
    {
        if (files.Count == 0) return -1;
        try
        {
            _db.IngestExternalFiles([.. files], IngestOptions, _columnFamily);
        }
        catch (RocksDbException e)
        {
            HandleFatalDbError(e);
            throw;
        }

        return FindLevel(fileBytes);
    }

    /// <remarks>
    /// An ingested file is moved as it is, so its size identifies it among the live files well enough for statistics;
    /// reading only the file metadata keeps the listing cheap.
    /// </remarks>
    private int FindLevel(long fileBytes)
    {
        List<LiveFileMetadata>? liveFiles = _db.GetLiveFilesMetadata(populateFileMetadataOnly: true);
        if (liveFiles is null) return -1;

        foreach (LiveFileMetadata file in liveFiles)
        {
            if ((long)file.FileMetadata.FileSize == fileBytes) return file.FileMetadata.FileLevel;
        }

        return -1;
    }
}
