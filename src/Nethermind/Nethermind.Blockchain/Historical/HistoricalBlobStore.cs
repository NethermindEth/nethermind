// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Historical;

/// <summary>Keeps historical blobs in flat files, one for every <see cref="HistoricalEraFile.SlotCount"/> block numbers.</summary>
/// <remarks>
/// Eras are written in parallel, each under the lock of its file, and reads take no lock. The codec applies to new blobs
/// only, as each blob records its own.
/// </remarks>
public sealed class HistoricalBlobStore : IHistoricalBlobStore, IDisposable
{
    public const string FileExtension = ".era";

    private readonly string _directory;
    private readonly HistoricalBlobCodec _codec;
    private readonly ISyncPivotStore _syncPivotStore;
    private readonly ConcurrentDictionary<ulong, HistoricalEraFile> _files = new();

    public HistoricalBlobStore(string directory, HistoricalBlobCodec codec, ISyncPivotStore syncPivotStore)
    {
        _directory = directory;
        _codec = codec;
        _syncPivotStore = syncPivotStore;

        Directory.CreateDirectory(directory);
        foreach (string path in Directory.EnumerateFiles(directory, "*" + FileExtension))
        {
            if (ulong.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out ulong era))
            {
                _files[era] = new HistoricalEraFile(path);
            }
        }
    }

    public IHistoricalBlobWriter BeginWrite(ulong blockNumber) => StartWriter(blockNumber, null)!;

    public bool TryBeginWrite(ulong blockNumber, in ValueHash256 blockHash, [NotNullWhen(true)] out IHistoricalBlobWriter? writer)
    {
        writer = blockNumber > _syncPivotStore.SyncPivot.BlockNumber ? null : StartWriter(blockNumber, blockHash);
        return writer is not null;
    }

    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
    {
        if (!TryBeginWrite(blockNumber, blockHash, out IHistoricalBlobWriter? writer)) return false;

        using (writer)
        {
            writer.Write(value);
            writer.Commit(blockHash);
        }

        return true;
    }

    public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash) =>
        _files.TryGetValue(blockNumber / HistoricalEraFile.SlotCount, out HistoricalEraFile? file) ? file.Read(SlotOf(blockNumber), blockHash) : null;

    public bool Contains(ulong blockNumber, in ValueHash256 blockHash) =>
        _files.TryGetValue(blockNumber / HistoricalEraFile.SlotCount, out HistoricalEraFile? file)
        && file.TryGetBlockHash(SlotOf(blockNumber), out ValueHash256 storedHash)
        && storedHash == blockHash;

    public void Delete(ulong blockNumber, in ValueHash256 blockHash)
    {
        ulong era = blockNumber / HistoricalEraFile.SlotCount;
        int slot = SlotOf(blockNumber);
        if (!_files.TryGetValue(era, out HistoricalEraFile? file)) return;

        lock (file.Lock)
        {
            if (file.IsDeleted || !file.TryGetBlockHash(slot, out ValueHash256 storedHash) || storedHash != blockHash) return;

            file.Clear(slot, slot + 1);
            RemoveIfEmpty(era, file);
        }
    }

    public void DeleteRange(ulong fromInclusive, ulong toExclusive)
    {
        if (fromInclusive >= toExclusive) return;

        // Goes over the files rather than the range, which can span far more eras than are stored.
        foreach ((ulong era, HistoricalEraFile file) in _files)
        {
            ulong eraStart = era * HistoricalEraFile.SlotCount;
            if (toExclusive <= eraStart || fromInclusive >= eraStart + HistoricalEraFile.SlotCount) continue;

            int firstSlot = (int)(ulong.Max(fromInclusive, eraStart) - eraStart);
            int endSlot = (int)ulong.Min(toExclusive - eraStart, HistoricalEraFile.SlotCount);
            lock (file.Lock)
            {
                if (file.IsDeleted) continue;

                file.Clear(firstSlot, endSlot);
                RemoveIfEmpty(era, file);
            }
        }
    }

    public void Flush()
    {
        foreach (KeyValuePair<ulong, HistoricalEraFile> entry in _files)
        {
            lock (entry.Value.Lock)
            {
                entry.Value.Flush();
            }
        }
    }

    public void Dispose()
    {
        Flush();
        foreach (KeyValuePair<ulong, HistoricalEraFile> entry in _files) entry.Value.Dispose();
    }

    private static int SlotOf(ulong blockNumber) => (int)(blockNumber % HistoricalEraFile.SlotCount);

    private (HistoricalEraFile File, int Slot) LockForWrite(ulong blockNumber)
    {
        ulong era = blockNumber / HistoricalEraFile.SlotCount;
        while (true)
        {
            HistoricalEraFile file = _files.GetOrAdd(era, static (era, directory) =>
                new HistoricalEraFile(Path.Combine(directory, era.ToString("D6", CultureInfo.InvariantCulture) + FileExtension)), _directory);

            file.Lock.Enter();
            if (!file.IsDeleted) return (file, SlotOf(blockNumber));

            // Deleted while waiting for the lock, and no longer in the dictionary.
            file.Lock.Exit();
        }
    }

    /// <returns><see langword="null"/> when the slot holds another block than <paramref name="onlyForBlock"/>, if that is given.</returns>
    private HistoricalBlobWriter? StartWriter(ulong blockNumber, ValueHash256? onlyForBlock)
    {
        (HistoricalEraFile file, int slot) = LockForWrite(blockNumber);
        HistoricalBlobWriter? writer = null;
        try
        {
            bool holdsAnotherBlock = onlyForBlock is not null
                && file.TryGetBlockHash(slot, out ValueHash256 storedHash)
                && storedHash != onlyForBlock.Value;
            if (!holdsAnotherBlock) writer = new HistoricalBlobWriter(file, slot, _codec);
            return writer;
        }
        finally
        {
            if (writer is null) file.Lock.Exit();
        }
    }

    // Removed from the dictionary last and under the lock, so a new file cannot be created at the path before the old one is gone.
    private void RemoveIfEmpty(ulong era, HistoricalEraFile file)
    {
        if (!file.IsEmpty) return;

        file.DeleteFile();
        _files.TryRemove(era, out _);
    }
}
