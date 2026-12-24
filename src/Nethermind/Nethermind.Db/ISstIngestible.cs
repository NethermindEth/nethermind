// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;

namespace Nethermind.Db;

/// <summary>Column store that can write sorted SST files and ingest them, bypassing the memtable and the write queue.</summary>
public interface ISstIngestible
{
    /// <param name="stagingDir">
    /// The directory the batch stages its file in, under <see cref="IngestStagingDir"/>. Each consumer uses a directory of
    /// its own, so deleting the files it left staged never deletes files another consumer staged.
    /// </param>
    /// <param name="indexed">Whether the batch keeps a key index, so <see cref="ISstIngestWriteBatch.TryGetBuffered"/> can find what it holds.</param>
    ISstIngestWriteBatch StartSstIngestBatch(string stagingDir, bool indexed = false);

    /// <summary>The root of the staging directories, on the same file system as the store so ingestion can move the staged files.</summary>
    string IngestStagingDir { get; }
}

/// <summary>
/// Write batch that buffers in memory and is written to one staged SST file; nothing becomes visible in the store
/// until <see cref="Ingest"/>. Of writes to the same key, the last one wins.
/// </summary>
/// <remarks>Dispose releases buffers only: a staged file that was neither ingested nor deleted stays on disk.</remarks>
public interface ISstIngestWriteBatch : IWriteBatch
{
    /// <summary>Writes the buffered writes to the staged SST file; the batch takes no writes after.</summary>
    /// <remarks>The buffered writes stay readable through <see cref="TryGetBuffered"/> until the batch is disposed.</remarks>
    SstSealStats Seal();

    /// <summary>Ingests the staged file into the store, moving it into the database.</summary>
    void Ingest();

    /// <summary>Deletes the staged file if it was never ingested (failure cleanup).</summary>
    void DeleteStagedFile();

    /// <summary>Finds the latest buffered write of <paramref name="key"/>, in a batch started with an index.</summary>
    /// <param name="key">The key to look for.</param>
    /// <param name="isDelete">Whether that write deletes the key.</param>
    /// <param name="value">The value written, valid until the batch is disposed.</param>
    bool TryGetBuffered(ReadOnlySpan<byte> key, out bool isDelete, out ReadOnlySpan<byte> value);
}

/// <param name="Entries">The keys written to the file, the latest write of each.</param>
/// <param name="Deletes">The keys of <paramref name="Entries"/> written as deletes.</param>
/// <param name="FileBytes">The size of the file.</param>
public readonly record struct SstSealStats(long Entries, long Deletes, long FileBytes);
