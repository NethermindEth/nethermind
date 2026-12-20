// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;

namespace Nethermind.Db;

/// <summary>Column store that can write sorted SST files and ingest them, bypassing the memtable and the write queue.</summary>
public interface ISstIngestible
{
    /// <param name="indexed">Whether the batch keeps a key index, so <see cref="ISstIngestWriteBatch.TryGetBuffered"/> can find what it holds.</param>
    /// <param name="split">How the batch is cut into files at owner boundaries; the default writes one file.</param>
    ISstIngestWriteBatch StartSstIngestBatch(bool indexed = false, SstFileSplit split = default);

    /// <summary>The directory staged files are written to, on the same file system as the store so ingestion can move them.</summary>
    string IngestStagingDir { get; }
}

/// <summary>
/// Write batch that buffers in memory and is written to staged SST files of disjoint key ranges; nothing becomes
/// visible in the store until <see cref="Ingest"/>. Of writes to the same key, the last one wins.
/// </summary>
/// <remarks>Dispose releases buffers only: a staged file that was neither ingested nor deleted stays on disk.</remarks>
public interface ISstIngestWriteBatch : IWriteBatch
{
    /// <summary>Writes the buffered writes to staged SST files; the batch takes no writes after.</summary>
    /// <param name="splitAfter">
    /// A key no file spans: keys up to it and keys above it go to different files. Empty for none.
    /// </param>
    /// <remarks>The buffered writes stay readable through <see cref="TryGetBuffered"/> until the batch is disposed.</remarks>
    SstSealStats Seal(ReadOnlySpan<byte> splitAfter = default);

    /// <summary>Ingests the staged files into the store in one atomic call, moving them into the database.</summary>
    void Ingest();

    /// <summary>The level each ingested file is in now, or -1 for one not found; lists every live file of the store.</summary>
    IReadOnlyList<int> FindIngestedLevels();

    /// <summary>Deletes the staged files that were never ingested (failure cleanup).</summary>
    void DeleteStagedFiles();

    /// <summary>Finds the latest buffered write of <paramref name="key"/>, in a batch started with an index.</summary>
    /// <param name="key">The key to look for.</param>
    /// <param name="isDelete">Whether that write deletes the key.</param>
    /// <param name="value">The value written, valid until the batch is disposed.</param>
    bool TryGetBuffered(ReadOnlySpan<byte> key, out bool isDelete, out ReadOnlySpan<byte> value);
}

/// <summary>How an SST ingest batch is cut into files of disjoint key ranges at owner boundaries.</summary>
/// <param name="OwnerPrefixBits">The number, at most 64, of leading key bits naming an owner, such as an account or a range of accounts; 0 for no cuts.</param>
/// <param name="OwnFileBytes">The bytes from which an owner's writes get a file of their own; 0 gives every owner its own file.</param>
/// <param name="GroupFileBytes">The bytes after which a run of smaller owners is cut into another file.</param>
/// <remarks>
/// RocksDB places an ingested file in the lowest level whose files its key range does not overlap. One file of a whole
/// batch spans every owner the batch wrote, so a later batch writing any owner in between overlaps it; narrow files
/// keep the overlap to the owners actually written again.
/// </remarks>
public readonly record struct SstFileSplit(int OwnerPrefixBits, long OwnFileBytes, long GroupFileBytes);

/// <param name="Entries">The keys written to the files, the latest write of each.</param>
/// <param name="Deletes">The keys of <paramref name="Entries"/> written as deletes.</param>
/// <param name="FileBytes">The size of the files.</param>
/// <param name="Files">The number of files.</param>
public readonly record struct SstSealStats(long Entries, long Deletes, long FileBytes, int Files);
