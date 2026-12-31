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

namespace Nethermind.Blockchain.FlatFiles;

/// <summary>Keeps blobs in flat files, one for every <see cref="FlatFile.SlotCount"/> block numbers.</summary>
/// <remarks>
/// Files are written in parallel, each under its own lock, and reads take no lock. The codec applies to new blobs
/// only, as each blob records its own. A block that another one replaced at its number stays readable until
/// <see cref="DropForks"/>, but its blob stays in the file for as long as the file. At most <c>maxOpenFiles</c> files hold an open handle while idle.
/// </remarks>
public sealed class FlatFileStore : IFlatFileStore, IDisposable
{
    public const string FileExtension = ".flat";
    public const int MaxOpenFiles = 256;
    private const string ReorgLogName = "reorg.log";

    private readonly string _directory;
    private readonly FlatFileCodec _codec;
    private readonly FileAccess _access;
    private readonly OpenFileLimit _openFiles;
    private readonly ReorgLog _reorgLog;
    private readonly ConcurrentDictionary<ulong, FlatFile> _files = new();

    /// <param name="access">With <see cref="FileAccess.Read"/>, nothing on disk changes and only reads work.</param>
    public FlatFileStore(string directory, FlatFileCodec codec, int maxOpenFiles, FileAccess access)
    {
        _directory = directory;
        _codec = codec;
        _access = access;
        _openFiles = new OpenFileLimit(maxOpenFiles);
        _reorgLog = new ReorgLog(Path.Combine(directory, ReorgLogName));

        if (access != FileAccess.Read) CreateDirectory();
        else if (!Directory.Exists(directory)) return;

        foreach (string path in Directory.EnumerateFiles(directory, "*" + FileExtension))
        {
            if (ulong.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out ulong fileNumber))
            {
                _files[fileNumber] = OpenFile(path, fileNumber);
            }
        }

        _reorgLog.Load((blockNumber, blockHash, offset) =>
            _files.TryGetValue(blockNumber / FlatFile.SlotCount, out FlatFile? file) && file.IsBlobAt(offset, blockHash));
        foreach (KeyValuePair<ulong, FlatFile> entry in _files) entry.Value.LoadUnflushed();
    }

    public bool TakesWrites => true;

    public IFlatFileWriter BeginWrite(ulong blockNumber)
    {
        (FlatFile file, int slot) = LockForWrite(blockNumber);
        return new FlatFileWriter(file, slot, _codec);
    }

    /// <inheritdoc/>
    /// <remarks>Compresses before it takes the lock of the file, which the writes of its other blocks wait for.</remarks>
    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
    {
        using PooledBufferWriter compressed = new();
        ReadOnlySpan<byte> stored = FlatFile.Encode(_codec, value, compressed);
        if (_files.TryGetValue(blockNumber / FlatFile.SlotCount, out FlatFile? existing)
            && existing.HasBlob(SlotOf(blockNumber), _codec, stored, (uint)value.Length, blockHash)) return true;

        (FlatFile file, int slot) = LockForWrite(blockNumber);
        try
        {
            file.AppendBlob(slot, _codec, stored, (uint)value.Length, blockHash);
            return true;
        }
        finally
        {
            file.Lock.Exit();
        }
    }

    public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash) =>
        _files.TryGetValue(blockNumber / FlatFile.SlotCount, out FlatFile? file) ? file.Read(SlotOf(blockNumber), blockHash) : null;

    public bool Contains(ulong blockNumber, in ValueHash256 blockHash) =>
        _files.TryGetValue(blockNumber / FlatFile.SlotCount, out FlatFile? file)
        && file.Contains(SlotOf(blockNumber), blockHash);

    public void Delete(ulong blockNumber, in ValueHash256 blockHash)
    {
        ulong fileNumber = blockNumber / FlatFile.SlotCount;
        if (!_files.TryGetValue(fileNumber, out FlatFile? file)) return;

        lock (file.Lock)
        {
            if (file.IsDeleted) return;

            file.Delete(SlotOf(blockNumber), blockHash);
            RemoveIfEmpty(fileNumber, file);
        }
    }

    public void DeleteRange(ulong fromInclusive, ulong toExclusive, Action syncDatabase)
    {
        if (fromInclusive >= toExclusive) return;

        // Goes over the files rather than the range, which can span far more files than are stored.
        foreach ((ulong fileNumber, FlatFile file) in _files)
        {
            ulong firstBlock = fileNumber * FlatFile.SlotCount;
            if (toExclusive <= firstBlock || fromInclusive >= firstBlock + FlatFile.SlotCount) continue;

            int firstSlot = (int)(ulong.Max(fromInclusive, firstBlock) - firstBlock);
            int endSlot = (int)ulong.Min(toExclusive - firstBlock, FlatFile.SlotCount);
            lock (file.Lock)
            {
                if (file.IsDeleted) continue;

                file.Clear(firstSlot, endSlot, syncDatabase);
                RemoveIfEmpty(fileNumber, file);
            }
        }
    }

    public void DropForks(ulong upToInclusive, Func<ulong, ValueHash256?> getCanonicalHash)
    {
        foreach (ulong blockNumber in _reorgLog.GetBlockNumbers(upToInclusive))
        {
            if (getCanonicalHash(blockNumber) is not { } canonicalHash) continue;
            if (!_files.TryGetValue(blockNumber / FlatFile.SlotCount, out FlatFile? file)) continue;

            lock (file.Lock)
            {
                if (!file.IsDeleted) file.KeepOnly(SlotOf(blockNumber), canonicalHash);
            }
        }
    }

    public void Flush()
    {
        foreach (KeyValuePair<ulong, FlatFile> entry in _files)
        {
            lock (entry.Value.Lock)
            {
                entry.Value.Flush();
            }
        }
    }

    /// <remarks>
    /// Does not flush, as only the owner can sync the database writes that the blocks depend on before that. What is not
    /// flushed is read back at the next start.
    /// </remarks>
    public void Dispose()
    {
        foreach (KeyValuePair<ulong, FlatFile> entry in _files) entry.Value.Dispose();
    }

    private void CreateDirectory()
    {
        DurableDirectory.Create(_directory, new RealFileSystem());
        // The directory and its parent may be there from a process that stopped before it synced their names.
        string parent = Path.GetDirectoryName(Path.GetFullPath(_directory))!;
        DurableDirectory.Fsync(parent);
        DurableDirectory.Fsync(Path.GetDirectoryName(parent) ?? parent);
    }

    private FlatFile OpenFile(string path, ulong fileNumber) => new(path, fileNumber * FlatFile.SlotCount, _access, _openFiles, _reorgLog);

    private static int SlotOf(ulong blockNumber) => (int)(blockNumber % FlatFile.SlotCount);

    private (FlatFile File, int Slot) LockForWrite(ulong blockNumber)
    {
        ulong fileNumber = blockNumber / FlatFile.SlotCount;
        while (true)
        {
            FlatFile file = _files.GetOrAdd(fileNumber, static (fileNumber, store) =>
                store.OpenFile(Path.Combine(store._directory, fileNumber.ToString("D6", CultureInfo.InvariantCulture) + FileExtension), fileNumber), this);

            file.Lock.Enter();
            if (!file.IsDeleted) return (file, SlotOf(blockNumber));

            // Deleted while waiting for the lock, and no longer in the dictionary.
            file.Lock.Exit();
        }
    }

    // Removed from the dictionary last and under the lock, so a new file cannot be created at the path before the old one is gone.
    private void RemoveIfEmpty(ulong fileNumber, FlatFile file)
    {
        if (!file.IsEmpty) return;

        try
        {
            file.DeleteFile();
        }
        finally
        {
            if (file.IsDeleted) _files.TryRemove(fileNumber, out _);
        }
    }
}
