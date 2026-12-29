// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Testably.Abstractions;

namespace Nethermind.Blockchain.Historical;

/// <summary>Keeps historical blobs in flat files, one for every <see cref="HistoricalEraFile.SlotCount"/> block numbers.</summary>
/// <remarks>
/// Eras are written in parallel, each under the lock of its file, and reads take no lock. The codec applies to new blobs
/// only, as each blob records its own. At most <c>maxOpenFiles</c> files hold an open handle while idle.
/// </remarks>
public sealed class HistoricalBlobStore : IHistoricalBlobStore, IDisposable
{
    public const string FileExtension = ".era";
    public const int MaxOpenFiles = 256;

    private readonly string _directory;
    private readonly HistoricalBlobCodec _codec;
    private readonly OpenFileLimit _openFiles;
    private readonly ConcurrentDictionary<ulong, HistoricalEraFile> _files = new();

    public HistoricalBlobStore(string directory, HistoricalBlobCodec codec, int maxOpenFiles)
    {
        _directory = directory;
        _codec = codec;
        _openFiles = new OpenFileLimit(maxOpenFiles);

        DurableDirectory.Create(directory, new RealFileSystem());
        foreach (string path in Directory.EnumerateFiles(directory, "*" + FileExtension))
        {
            if (ulong.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out ulong era))
            {
                _files[era] = new HistoricalEraFile(path, _openFiles);
            }
        }
    }

    public IHistoricalBlobWriter BeginWrite(ulong blockNumber)
    {
        (HistoricalEraFile file, int slot) = LockForWrite(blockNumber);
        return new HistoricalBlobWriter(file, slot, _codec);
    }

    /// <remarks>Compresses before it takes the lock of the era, which the writes of its other blocks wait for.</remarks>
    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
    {
        using PooledBufferWriter compressed = new();
        ReadOnlySpan<byte> stored = HistoricalEraFile.Encode(_codec, value, compressed);

        (HistoricalEraFile file, int slot) = LockForWrite(blockNumber);
        try
        {
            if (file.TryGetBlockHash(slot, out ValueHash256 storedHash) && storedHash != blockHash) return false;

            file.AppendBlob(slot, _codec, stored, (uint)value.Length, blockHash);
            return true;
        }
        finally
        {
            file.Lock.Exit();
        }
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
            HistoricalEraFile file = _files.GetOrAdd(era, static (era, store) =>
                new HistoricalEraFile(Path.Combine(store._directory, era.ToString("D6", CultureInfo.InvariantCulture) + FileExtension), store._openFiles), this);

            file.Lock.Enter();
            if (!file.IsDeleted) return (file, SlotOf(blockNumber));

            // Deleted while waiting for the lock, and no longer in the dictionary.
            file.Lock.Exit();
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
