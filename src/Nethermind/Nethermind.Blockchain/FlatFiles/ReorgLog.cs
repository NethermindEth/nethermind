// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.FlatFiles;

/// <summary>Where the blobs are that another block replaced in the slot of their number, until one of the blocks is final.</summary>
/// <remarks>
/// <para>
/// The entries are in memory, and in a log file from which they are read back. A record is the block number and the
/// offset of the blob as little-endian u64, then the block hash.
/// </para>
/// <para>
/// Lookups need no lock. Every other member that takes a range of block numbers needs the lock of their flat file, so that
/// what it logs matches the slots of that file: a record is synced after its blob and before the slot is overwritten, and
/// goes away only after the slot that replaces it is synced.
/// </para>
/// </remarks>
internal sealed class ReorgLog(string path)
{
    private const int RecordLength = 2 * sizeof(ulong) + Hash256.Size;

    private readonly ConcurrentDictionary<(ulong BlockNumber, ValueHash256 BlockHash), long> _offsets = new();
    private readonly Dictionary<(ulong BlockNumber, ValueHash256 BlockHash), long> _logged = [];
    private readonly Lock _logLock = new();
    // Negative when the file may not hold exactly the logged entries: a torn or stale record, or a change that failed. It is
    // then rewritten before anything relies on it.
    private long _logLength;

    /// <summary>Reads the entries back.</summary>
    /// <param name="isStored">
    /// Whether the blob of the block is at the offset. A crash can leave a torn record, or one whose blob was deleted.
    /// </param>
    /// <remarks>Leaves the file as it is, as the store may only be read.</remarks>
    public void Load(Func<ulong, ValueHash256, long, bool> isStored)
    {
        if (!File.Exists(path)) return;

        ReadOnlySpan<byte> log = File.ReadAllBytes(path);
        long length = log.Length;
        for (; log.Length >= RecordLength; log = log[RecordLength..])
        {
            ulong blockNumber = BinaryPrimitives.ReadUInt64LittleEndian(log);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(log[sizeof(ulong)..]);
            ValueHash256 blockHash = new(log[(2 * sizeof(ulong))..RecordLength]);
            if (isStored(blockNumber, blockHash, offset)) _offsets[(blockNumber, blockHash)] = offset;
        }

        foreach (KeyValuePair<(ulong, ValueHash256), long> entry in _offsets) _logged.Add(entry.Key, entry.Value);
        _logLength = _logged.Count * RecordLength == length ? length : -1;
    }

    public bool TryGet(ulong blockNumber, in ValueHash256 blockHash, out long offset) => _offsets.TryGetValue((blockNumber, blockHash), out offset);

    public void Add(ulong blockNumber, in ValueHash256 blockHash, long offset) => _offsets[(blockNumber, blockHash)] = offset;

    public bool Remove(ulong blockNumber, in ValueHash256 blockHash) => _offsets.TryRemove((blockNumber, blockHash), out _);

    public void RemoveRange(ulong fromInclusive, ulong toExclusive)
    {
        foreach (KeyValuePair<(ulong BlockNumber, ValueHash256), long> entry in _offsets)
        {
            if (entry.Key.BlockNumber >= fromInclusive && entry.Key.BlockNumber < toExclusive) _offsets.TryRemove(entry.Key, out _);
        }
    }

    /// <returns>The highest offset in the range, or 0 when it has no entry.</returns>
    public long GetLastOffset(ulong fromInclusive, ulong toExclusive)
    {
        long lastOffset = 0;
        foreach (KeyValuePair<(ulong BlockNumber, ValueHash256), long> entry in _offsets)
        {
            if (entry.Key.BlockNumber >= fromInclusive && entry.Key.BlockNumber < toExclusive) lastOffset = long.Max(lastOffset, entry.Value);
        }

        return lastOffset;
    }

    /// <summary>The block numbers up to <paramref name="toInclusive"/> that have an entry.</summary>
    public HashSet<ulong> GetBlockNumbers(ulong toInclusive)
    {
        HashSet<ulong> blockNumbers = [];
        foreach (KeyValuePair<(ulong BlockNumber, ValueHash256), long> entry in _offsets)
        {
            if (entry.Key.BlockNumber <= toInclusive) blockNumbers.Add(entry.Key.BlockNumber);
        }

        return blockNumbers;
    }

    /// <summary>Logs and syncs the new entries of the range, whose blobs are synced.</summary>
    public void LogAdded(ulong fromInclusive, ulong toExclusive)
    {
        lock (_logLock)
        {
            using ArrayPoolList<KeyValuePair<(ulong BlockNumber, ValueHash256 BlockHash), long>> added = new(0);
            foreach (KeyValuePair<(ulong BlockNumber, ValueHash256 BlockHash), long> entry in _offsets)
            {
                if (entry.Key.BlockNumber < fromInclusive || entry.Key.BlockNumber >= toExclusive) continue;
                if (!_logged.TryGetValue(entry.Key, out long logged) || logged != entry.Value) added.Add(entry);
            }

            foreach (KeyValuePair<(ulong, ValueHash256), long> entry in added) _logged[entry.Key] = entry.Value;
            if (_logLength < 0)
            {
                Rewrite();
                return;
            }

            if (added.Count == 0) return;

            long position = _logLength;
            _logLength = -1;
            bool isNew = !File.Exists(path);
            using (SafeFileHandle handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            {
                WriteRecords(handle, added, position);
            }

            if (isNew) SyncDirectory();
            _logLength = position + added.Count * RecordLength;
        }
    }

    /// <summary>Drops the records of the range that have no entry anymore, once the slots of their numbers are synced.</summary>
    public void DropRemoved(ulong fromInclusive, ulong toExclusive)
    {
        lock (_logLock)
        {
            foreach (KeyValuePair<(ulong BlockNumber, ValueHash256), long> entry in _logged)
            {
                if (entry.Key.BlockNumber < fromInclusive || entry.Key.BlockNumber >= toExclusive || _offsets.ContainsKey(entry.Key)) continue;
                _logged.Remove(entry.Key);
            }

            // Compares the length, so that it also rewrites a file that is not as it should be.
            if (_logged.Count * RecordLength != _logLength) Rewrite();
        }
    }

    // Replaces the file rather than truncating it, as a crash in between would lose the records that stay.
    private void Rewrite()
    {
        _logLength = -1;
        if (_logged.Count == 0)
        {
            File.Delete(path);
        }
        else
        {
            string newPath = path + ".new";
            using (SafeFileHandle handle = File.OpenHandle(newPath, FileMode.Create, FileAccess.Write)) WriteRecords(handle, _logged, 0);
            File.Move(newPath, path, overwrite: true);
        }

        SyncDirectory();
        _logLength = _logged.Count * RecordLength;
    }

    private static void WriteRecords(SafeFileHandle handle, IReadOnlyCollection<KeyValuePair<(ulong BlockNumber, ValueHash256 BlockHash), long>> entries, long position)
    {
        using ArrayPoolSpan<byte> records = new(entries.Count * RecordLength);
        Span<byte> record = records;
        foreach (((ulong blockNumber, ValueHash256 blockHash), long offset) in entries)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(record, blockNumber);
            BinaryPrimitives.WriteInt64LittleEndian(record[sizeof(ulong)..], offset);
            blockHash.Bytes.CopyTo(record[(2 * sizeof(ulong))..]);
            record = record[RecordLength..];
        }

        RandomAccess.Write(handle, records, position);
        RandomAccess.FlushToDisk(handle);
    }

    private void SyncDirectory() => DurableDirectory.Fsync(Path.GetDirectoryName(path)!);
}
