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
    /// <param name="splitPrefixLength">
    /// The length of the key prefix that names an owner, such as an account; when above 0 the batch is split at owner
    /// boundaries into several files, so each file covers a narrow key range. 0 writes one file.
    /// </param>
    /// <param name="compress">Whether the files use the column's compression; uncompressed files are cheaper to write.</param>
    ISstIngestWriteBatch StartSstIngestBatch(bool indexed = false, int splitPrefixLength = 0, bool compress = true);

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
    /// <summary>Writes the buffered writes to staged SST files of disjoint key ranges and returns every staged file path; the batch takes no writes after.</summary>
    /// <remarks>The buffered writes stay readable through <see cref="TryGetBuffered"/> until the batch is disposed.</remarks>
    IReadOnlyList<string> SealToStagedFiles();

    /// <summary>Ingests all staged files into the column family in one atomic call.</summary>
    /// <returns>The level each ingested file landed in, in staged order, or -1 for one that cannot be found.</returns>
    IReadOnlyList<int> IngestStagedFiles();

    /// <summary>Deletes staged files that were never ingested (failure cleanup).</summary>
    void DeleteStagedFiles();

    /// <summary>Finds the latest buffered write of <paramref name="key"/>, in a batch started with an index.</summary>
    /// <param name="key">The key to look for.</param>
    /// <param name="isDelete">Whether that write deletes the key.</param>
    /// <param name="value">The value written, valid until the batch is disposed.</param>
    bool TryGetBuffered(ReadOnlySpan<byte> key, out bool isDelete, out ReadOnlySpan<byte> value);

    /// <summary>The statistics of the last <see cref="SealToStagedFiles"/>.</summary>
    SstSealStats SealStats { get; }
}

/// <param name="Entries">The keys written to the files, the latest write of each.</param>
/// <param name="Deletes">The keys of <paramref name="Entries"/> written as deletes.</param>
/// <param name="FileBytes">The size of the files.</param>
/// <param name="WasPresorted">Whether the writes came in strictly ascending key order, so no sort was needed.</param>
/// <param name="SortTicks">The <see cref="System.Diagnostics.Stopwatch"/> ticks spent sorting.</param>
/// <param name="WriteTicks">The <see cref="System.Diagnostics.Stopwatch"/> ticks spent writing the files.</param>
/// <param name="Files">The number of files written.</param>
public readonly record struct SstSealStats(long Entries, long Deletes, long FileBytes, bool WasPresorted, long SortTicks, long WriteTicks, int Files = 1);
