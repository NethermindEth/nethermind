// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;

namespace Nethermind.Db;

/// <summary>Column store that can write sorted SST files and ingest them, bypassing the memtable and the write queue.</summary>
public interface ISstIngestible
{
    ISstIngestWriteBatch StartSstIngestBatch();

    /// <summary>The directory staged files are written to, on the same file system as the store so ingestion can move them.</summary>
    string IngestStagingDir { get; }
}

/// <summary>
/// Write batch that buffers into staged SST files; nothing becomes visible until <see cref="IngestStagedFiles"/>.
/// Of writes to the same key, the last one wins. Dispose releases buffers only: staged files that were neither
/// ingested nor deleted stay on disk.
/// </summary>
public interface ISstIngestWriteBatch : IWriteBatch
{
    /// <summary>Flushes remaining buffered writes to staged SST files and returns every staged file path.</summary>
    IReadOnlyList<string> SealToStagedFiles();

    /// <summary>Ingests all staged files into the column family in one atomic call.</summary>
    void IngestStagedFiles();

    /// <summary>Deletes staged files that were never ingested (failure cleanup).</summary>
    void DeleteStagedFiles();
}
