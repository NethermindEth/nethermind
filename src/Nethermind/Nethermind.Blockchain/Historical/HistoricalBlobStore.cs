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
/// only, as each blob records its own. A block that another one replaced at its number stays readable until
/// <see cref="DropForks"/>, but its blob stays in the file for as long as the file. At most <c>maxOpenFiles</c> files hold an open handle while idle.
/// </remarks>
public sealed class HistoricalBlobStore : IHistoricalBlobStore, IDisposable
{
    public const string FileExtension = ".era";
    public const int MaxOpenFiles = 256;
    private const string ReorgLogName = "reorg.log";

    private readonly string _directory;
    private readonly HistoricalBlobCodec _codec;
    private readonly OpenFileLimit _openFiles;
    private readonly ReorgLog _reorgLog;
    private readonly ConcurrentDictionary<ulong, HistoricalEraFile> _files = new();

    public HistoricalBlobStore(string directory, HistoricalBlobCodec codec, int maxOpenFiles)
    {
        _directory = directory;
        _codec = codec;
        _openFiles = new OpenFileLimit(maxOpenFiles);
        _reorgLog = new ReorgLog(Path.Combine(directory, ReorgLogName));

        DurableDirectory.Create(directory, new RealFileSystem());
        foreach (string path in Directory.EnumerateFiles(directory, "*" + FileExtension))
        {
            if (ulong.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out ulong era))
            {
                _files[era] = OpenEra(path, era);
            }
        }

        _reorgLog.Load((blockNumber, blockHash, offset) =>
            _files.TryGetValue(blockNumber / HistoricalEraFile.SlotCount, out HistoricalEraFile? file) && file.IsBlobAt(offset, blockHash));
    }

    public IHistoricalBlobWriter BeginWrite(ulong blockNumber)
    {
        (HistoricalEraFile file, int slot) = LockForWrite(blockNumber);
        return new HistoricalBlobWriter(file, slot, _codec);
    }

    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags) =>
        TryWrite(blockNumber, blockHash, value, out _);

    /// <inheritdoc/>
    /// <remarks>Compresses before it takes the lock of the era, which the writes of its other blocks wait for.</remarks>
    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, out bool added)
    {
        added = false;
        if (_files.TryGetValue(blockNumber / HistoricalEraFile.SlotCount, out HistoricalEraFile? existing) && existing.ContainsPayload(SlotOf(blockNumber), blockHash)) return true;

        using PooledBufferWriter compressed = new();
        ReadOnlySpan<byte> stored = HistoricalEraFile.Encode(_codec, value, compressed);

        (HistoricalEraFile file, int slot) = LockForWrite(blockNumber);
        try
        {
            added = file.AppendBlob(slot, _codec, stored, (uint)value.Length, blockHash);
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
        && file.Contains(SlotOf(blockNumber), blockHash);

    public void Delete(ulong blockNumber, in ValueHash256 blockHash)
    {
        ulong era = blockNumber / HistoricalEraFile.SlotCount;
        if (!_files.TryGetValue(era, out HistoricalEraFile? file)) return;

        lock (file.Lock)
        {
            if (file.IsDeleted) return;

            file.Delete(SlotOf(blockNumber), blockHash);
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

    public void DropForks(ulong upToInclusive, Func<ulong, ValueHash256?> getCanonicalHash)
    {
        foreach (ulong blockNumber in _reorgLog.GetBlockNumbers(upToInclusive))
        {
            if (getCanonicalHash(blockNumber) is not { } canonicalHash) continue;
            if (!_files.TryGetValue(blockNumber / HistoricalEraFile.SlotCount, out HistoricalEraFile? file)) continue;

            lock (file.Lock)
            {
                if (!file.IsDeleted) file.KeepOnly(SlotOf(blockNumber), canonicalHash);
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
        try
        {
            Flush();
        }
        finally
        {
            foreach (KeyValuePair<ulong, HistoricalEraFile> entry in _files) entry.Value.Dispose();
        }
    }

    private HistoricalEraFile OpenEra(string path, ulong era) => new(path, era * HistoricalEraFile.SlotCount, _openFiles, _reorgLog);

    private static int SlotOf(ulong blockNumber) => (int)(blockNumber % HistoricalEraFile.SlotCount);

    private (HistoricalEraFile File, int Slot) LockForWrite(ulong blockNumber)
    {
        ulong era = blockNumber / HistoricalEraFile.SlotCount;
        while (true)
        {
            HistoricalEraFile file = _files.GetOrAdd(era, static (era, store) =>
                store.OpenEra(Path.Combine(store._directory, era.ToString("D6", CultureInfo.InvariantCulture) + FileExtension), era), this);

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

        try
        {
            file.DeleteFile();
        }
        finally
        {
            if (file.IsDeleted) _files.TryRemove(era, out _);
        }
    }
}
