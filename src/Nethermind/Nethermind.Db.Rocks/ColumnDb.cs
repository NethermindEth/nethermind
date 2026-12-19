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

    public ISstIngestWriteBatch StartSstIngestBatch(bool indexed = false, int splitPrefixLength = 0, bool compress = true) =>
        new SstIngestWriteBatch(this, indexed, splitPrefixLength, compress);

    public string IngestStagingDir => Path.Combine(_instance.FullPath, "sst_ingest");

    internal ILogger Logger => _logger;

    /// <remarks>
    /// The open column keeps its own copy of the options it was opened with, so turning compression off here changes
    /// only the SST files written after; a process uses one setting for every writer.
    /// </remarks>
    internal ColumnFamilyOptions WriterOptions(bool compress)
    {
        ColumnFamilyOptions options = _instance.GetColumnFamilyOptions(Name)
            ?? throw new InvalidOperationException($"No column family options registered for column {Name}");
        if (!compress) options.SetCompression(Compression.No);
        return options;
    }

    /// <summary>Ingests <paramref name="files"/> into the column family in one atomic call, moving them into the database.</summary>
    /// <param name="files">The files to ingest.</param>
    /// <param name="fileBytes">The size of each file, to find the level it landed in.</param>
    /// <returns>The level each file landed in, or -1 for one not found, as when a compaction already moved it.</returns>
    internal int[] IngestFiles(IReadOnlyList<string> files, IReadOnlyList<long> fileBytes)
    {
        if (files.Count == 0) return [];
        try
        {
            _db.IngestExternalFiles([.. files], IngestOptions, _columnFamily);
        }
        catch (RocksDbException e)
        {
            HandleFatalDbError(e);
            throw;
        }

        return FindLevels(fileBytes);
    }

    /// <remarks>
    /// An ingested file is moved as it is, so its size identifies it among the live files well enough for statistics;
    /// reading only the file metadata keeps the listing cheap.
    /// </remarks>
    private int[] FindLevels(IReadOnlyList<long> fileBytes)
    {
        int[] levels = new int[fileBytes.Count];
        Array.Fill(levels, -1);
        List<LiveFileMetadata>? liveFiles = _db.GetLiveFilesMetadata(populateFileMetadataOnly: true);
        if (liveFiles is null) return levels;

        Dictionary<long, List<int>> filesBySize = [];
        for (int i = 0; i < fileBytes.Count; i++)
        {
            if (!filesBySize.TryGetValue(fileBytes[i], out List<int>? sameSize)) filesBySize[fileBytes[i]] = sameSize = [];
            sameSize.Add(i);
        }

        foreach (LiveFileMetadata file in liveFiles)
        {
            if (!filesBySize.TryGetValue((long)file.FileMetadata.FileSize, out List<int>? sameSize) || sameSize.Count == 0) continue;
            levels[sameSize[^1]] = file.FileMetadata.FileLevel;
            sameSize.RemoveAt(sameSize.Count - 1);
        }

        return levels;
    }
}
