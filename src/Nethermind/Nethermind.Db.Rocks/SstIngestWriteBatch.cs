// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.RocksDbBindings;
using Nethermind.RocksDbBindings.Native;

namespace Nethermind.Db.Rocks;

/// <summary>Buffers writes in memory and writes them sorted, the latest write of each key only, to staged SST files.</summary>
/// <param name="indexed">Whether to keep a hash index of the keys, for <see cref="TryGetBuffered"/>.</param>
/// <param name="splitPrefixLength">The length, at most 8, of the key prefix naming an owner to split files at; 0 writes one file.</param>
/// <param name="compress">Whether the files use the column's compression.</param>
/// <remarks>
/// <para>
/// Writes that arrive in strictly ascending key order are written as they are, without a sort. Otherwise an indexed batch
/// sorts a copy of its entries, so the index stays valid for lookups while the file is written.
/// </para>
/// <para>
/// With a split prefix, an owner holding at least <see cref="OwnFileBytes"/> gets files of its own, and runs of smaller
/// owners are cut into files of about <see cref="GroupFileBytes"/>. RocksDB places an ingested file in the lowest level
/// whose files its key range does not overlap. One file of a whole batch spans every owner the batch touched, so a later
/// batch writing any of them overlaps it; narrow files keep the overlap to the owners actually written again.
/// </para>
/// </remarks>
internal sealed class SstIngestWriteBatch(ColumnDb columnDb, bool indexed = false, int splitPrefixLength = 0, bool compress = true) : ISstIngestWriteBatch
{
    internal const long OwnFileBytes = 256 * 1024;
    internal const long GroupFileBytes = 4 * 1024 * 1024;
    private const int SlabSize = 1 << 20;
    private const int InitialIndexSize = 1 << 16;

    private static long _fileSeq;
    private static readonly ArrayPool<byte> _slabPool = ArrayPool<byte>.Create(SlabSize, 1024);
    private static readonly ArrayPool<Entry> _entryPool = ArrayPool<Entry>.Create(1 << 22, 8);
    private static readonly EnvOptions _envOptions = new();

    private readonly List<byte[]> _slabs = [];
    private readonly List<string> _stagedFiles = [];
    private readonly List<long> _stagedFileBytes = [];
    private Entry[] _index = _entryPool.Rent(InitialIndexSize);
    // Position + 1 of the latest entry of each key, by key hash, with linear probing; 0 is an empty slot.
    private int[]? _hashIndex = indexed ? RentHashIndex(2 * InitialIndexSize) : null;
    private int _hashIndexCount;
    private int _count;
    private int _slabIndex = -1;
    private int _slabOffset;
    private bool _isAscending = true;
    private bool _isSealed;

    public SstSealStats SealStats { get; private set; }

    private struct Entry
    {
        public ulong KeyPrefix;
        public int Slab;
        public int Offset;
        public int KeyLen;
        public int ValLen; // -1 encodes delete
        public int Seq;
    }

    public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
    {
        if (value is null) Append(key, default, isDelete: true);
        else Append(key, value, isDelete: false);
    }

    public void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
        Append(key, value, isDelete: false);

    public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
        throw new NotSupportedException("SST ingestion does not support merge writes");

    private void Append(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool isDelete)
    {
        if (_isSealed) throw new InvalidOperationException("An SST ingest batch takes no writes once sealed");

        int length = key.Length + (isDelete ? 0 : value.Length);
        Span<byte> destination = Reserve(length, out int slab, out int offset);
        key.CopyTo(destination);
        if (!isDelete) value.CopyTo(destination[key.Length..]);

        if (_count == _index.Length) GrowIndex();
        ulong prefix = ReadPrefix(key);
        if (_isAscending && _count > 0 && !IsAbove(key, prefix, in _index[_count - 1])) _isAscending = false;
        _index[_count] = new Entry
        {
            KeyPrefix = prefix,
            Slab = slab,
            Offset = offset,
            KeyLen = key.Length,
            ValLen = isDelete ? -1 : value.Length,
            Seq = _count,
        };
        if (_hashIndex is not null) AddToHashIndex(_count, key, prefix);
        _count++;
    }

    private bool IsAbove(ReadOnlySpan<byte> key, ulong prefix, in Entry previous) =>
        prefix != previous.KeyPrefix ? prefix > previous.KeyPrefix : key.SequenceCompareTo(KeySpan(in previous)) > 0;

    private ReadOnlySpan<byte> KeySpan(in Entry e) => _slabs[e.Slab].AsSpan(e.Offset, e.KeyLen);

    private bool IsKey(in Entry e, ReadOnlySpan<byte> key, ulong prefix) =>
        e.KeyPrefix == prefix && e.KeyLen == key.Length && KeySpan(in e).SequenceEqual(key);

    private static ulong ReadPrefix(ReadOnlySpan<byte> key)
    {
        if (key.Length >= sizeof(ulong)) return BinaryPrimitives.ReadUInt64BigEndian(key);
        Span<byte> padded = stackalloc byte[sizeof(ulong)];
        padded.Clear();
        key.CopyTo(padded);
        return BinaryPrimitives.ReadUInt64BigEndian(padded);
    }

    private static int Hash(ReadOnlySpan<byte> key)
    {
        HashCode hash = default;
        hash.AddBytes(key);
        return hash.ToHashCode();
    }

    private static int[] RentHashIndex(int length)
    {
        // The shared pool hands out powers of two, so the length works as a mask.
        int[] table = ArrayPool<int>.Shared.Rent(length);
        table.AsSpan().Clear();
        return table;
    }

    private void AddToHashIndex(int position, ReadOnlySpan<byte> key, ulong prefix)
    {
        if (2 * (_hashIndexCount + 1) > _hashIndex!.Length) GrowHashIndex();

        int[] table = _hashIndex!;
        int mask = table.Length - 1;
        for (int slot = Hash(key) & mask; ; slot = (slot + 1) & mask)
        {
            int stored = table[slot];
            if (stored == 0)
            {
                table[slot] = position + 1;
                _hashIndexCount++;
                return;
            }

            if (IsKey(in _index[stored - 1], key, prefix))
            {
                table[slot] = position + 1;
                return;
            }
        }
    }

    private void GrowHashIndex()
    {
        int[] old = _hashIndex!;
        int[] grown = RentHashIndex(old.Length * 2);
        int mask = grown.Length - 1;
        foreach (int stored in old)
        {
            if (stored == 0) continue;
            int slot = Hash(KeySpan(in _index[stored - 1])) & mask;
            while (grown[slot] != 0) slot = (slot + 1) & mask;
            grown[slot] = stored;
        }

        ArrayPool<int>.Shared.Return(old);
        _hashIndex = grown;
    }

    public bool TryGetBuffered(ReadOnlySpan<byte> key, out bool isDelete, out ReadOnlySpan<byte> value)
    {
        int[] table = _hashIndex ?? throw new InvalidOperationException("The batch was started without an index");
        ulong prefix = ReadPrefix(key);
        int mask = table.Length - 1;
        for (int slot = Hash(key) & mask; ; slot = (slot + 1) & mask)
        {
            int stored = table[slot];
            if (stored == 0) break;

            ref Entry e = ref _index[stored - 1];
            if (!IsKey(in e, key, prefix)) continue;

            isDelete = e.ValLen < 0;
            value = isDelete ? default : _slabs[e.Slab].AsSpan(e.Offset + e.KeyLen, e.ValLen);
            return true;
        }

        isDelete = false;
        value = default;
        return false;
    }

    private Span<byte> Reserve(int length, out int slab, out int offset)
    {
        if (length > SlabSize)
        {
            byte[] dedicated = new byte[length];
            _slabs.Add(dedicated);
            slab = _slabs.Count - 1;
            offset = 0;
            return dedicated;
        }

        if (_slabIndex < 0 || _slabOffset + length > SlabSize)
        {
            do
            {
                _slabIndex++;
            }
            while (_slabIndex < _slabs.Count && _slabs[_slabIndex].Length != SlabSize);

            if (_slabIndex == _slabs.Count) _slabs.Add(_slabPool.Rent(SlabSize));
            _slabOffset = 0;
        }

        slab = _slabIndex;
        offset = _slabOffset;
        _slabOffset += length;
        return _slabs[slab].AsSpan(offset, length);
    }

    private void GrowIndex()
    {
        Entry[] grown = _entryPool.Rent(_index.Length * 2);
        Array.Copy(_index, grown, _count);
        _entryPool.Return(_index);
        _index = grown;
    }

    public void Clear()
    {
        for (int i = _slabs.Count - 1; i >= 0; i--)
        {
            if (_slabs[i].Length != SlabSize) _slabs.RemoveAt(i);
        }
        _count = 0;
        _slabIndex = -1;
        _slabOffset = 0;
        _isAscending = true;
        _isSealed = false;
        _hashIndex?.AsSpan().Clear();
        _hashIndexCount = 0;
    }

    private readonly struct EntryComparer(List<byte[]> slabs) : IComparer<Entry>
    {
        private ReadOnlySpan<byte> KeySpan(in Entry e) => slabs[e.Slab].AsSpan(e.Offset, e.KeyLen);

        public bool IsSameKey(in Entry x, in Entry y) =>
            x.KeyPrefix == y.KeyPrefix && x.KeyLen == y.KeyLen && KeySpan(in x).SequenceEqual(KeySpan(in y));

        public int Compare(Entry x, Entry y)
        {
            int c = x.KeyPrefix.CompareTo(y.KeyPrefix);
            if (c != 0) return c;
            c = KeySpan(in x).SequenceCompareTo(KeySpan(in y));
            return c != 0 ? c : x.Seq.CompareTo(y.Seq);
        }
    }

    public IReadOnlyList<string> SealToStagedFiles()
    {
        if (_isSealed || _count == 0)
        {
            _isSealed = true;
            return _stagedFiles;
        }

        _isSealed = true;
        EntryComparer comparer = new(_slabs);
        long start = Stopwatch.GetTimestamp();
        Entry[] sorted = _index;
        if (!_isAscending)
        {
            // The hash index points into _index, so an indexed batch sorts a copy.
            if (_hashIndex is not null)
            {
                sorted = _entryPool.Rent(_count);
                Array.Copy(_index, sorted, _count);
            }

            sorted.AsSpan(0, _count).Sort(comparer);
        }

        long sortTicks = Stopwatch.GetTimestamp() - start;

        Directory.CreateDirectory(columnDb.IngestStagingDir);
        long written = 0;
        long deletes = 0;
        if (splitPrefixLength == 0) WriteFile(comparer, sorted, 0, _count, ref written, ref deletes);
        else WriteSplit(comparer, sorted, ref written, ref deletes);

        if (sorted != _index) _entryPool.Return(sorted);

        long fileBytes = 0;
        foreach (long bytes in _stagedFileBytes) fileBytes += bytes;
        SealStats = new SstSealStats(written, deletes, fileBytes, _isAscending, sortTicks, Stopwatch.GetTimestamp() - start - sortTicks, _stagedFiles.Count);
        return _stagedFiles;
    }

    private ulong OwnerOf(in Entry e) => e.KeyPrefix >> (64 - 8 * splitPrefixLength);

    /// <summary>Writes the sorted entries to files cut at owner boundaries, as the type remarks describe.</summary>
    private void WriteSplit(EntryComparer comparer, Entry[] sorted, ref long written, ref long deletes)
    {
        int fileStart = 0;
        long fileBytes = 0;
        for (int ownerStart = 0; ownerStart < _count;)
        {
            ulong owner = OwnerOf(in sorted[ownerStart]);
            int ownerEnd = ownerStart;
            long ownerBytes = 0;
            for (; ownerEnd < _count && OwnerOf(in sorted[ownerEnd]) == owner; ownerEnd++)
                ownerBytes += sorted[ownerEnd].KeyLen + Math.Max(sorted[ownerEnd].ValLen, 0);

            bool ownFile = ownerBytes >= OwnFileBytes;
            if ((ownFile || fileBytes >= GroupFileBytes) && ownerStart > fileStart)
            {
                WriteFile(comparer, sorted, fileStart, ownerStart, ref written, ref deletes);
                fileStart = ownerStart;
                fileBytes = 0;
            }

            fileBytes += ownerBytes;
            if (ownFile)
            {
                WriteFile(comparer, sorted, fileStart, ownerEnd, ref written, ref deletes);
                fileStart = ownerEnd;
                fileBytes = 0;
            }

            ownerStart = ownerEnd;
        }

        if (fileStart < _count) WriteFile(comparer, sorted, fileStart, _count, ref written, ref deletes);
    }

    private void WriteFile(EntryComparer comparer, Entry[] sorted, int from, int to, ref long written, ref long deletes)
    {
        string file = Path.Combine(columnDb.IngestStagingDir, $"{columnDb.Name}_{Interlocked.Increment(ref _fileSeq)}.sst");
        // Staged before writing, so a failure deletes it with the rest.
        _stagedFiles.Add(file);
        (long Entries, long Deletes) fileWritten = WriteSorted(file, comparer, sorted, from, to);
        written += fileWritten.Entries;
        deletes += fileWritten.Deletes;
        _stagedFileBytes.Add(new FileInfo(file).Length);
    }

    /// <summary>Writes the sorted entries <paramref name="from"/> to <paramref name="to"/> to <paramref name="file"/>, the latest write of each key only.</summary>
    /// <returns>The number of keys written, and of those written as deletes.</returns>
    /// <remarks>
    /// Safety: an entry's key, and value for a put, are <c>KeyLen</c> (+ <c>ValLen</c>) contiguous bytes at <c>Offset</c>
    /// inside its pinned slab, so the native put and delete never read past the slab.
    /// </remarks>
    private unsafe (long Entries, long Deletes) WriteSorted(string file, EntryComparer comparer, Entry[] sorted, int from, int to)
    {
        using SstFileWriter writer = new(_envOptions, columnDb.WriterOptions(compress));
        rocksdb_sstfilewriter_t* writerHandle = (rocksdb_sstfilewriter_t*)writer.Handle;
        writer.Open(file);
        long written = 0;
        long deletes = 0;
        for (int i = from; i < to; i++)
        {
            ref Entry e = ref sorted[i];
            // Equal keys sort by ascending Seq, so the last of each run is the latest write; strictly ascending writes have none.
            if (!_isAscending && i + 1 < to && comparer.IsSameKey(in e, in sorted[i + 1])) continue;
            fixed (byte* slabPtr = &MemoryMarshal.GetArrayDataReference(_slabs[e.Slab]))
            {
                byte* data = slabPtr + e.Offset;
                sbyte* err = null;
                if (e.ValLen < 0)
                {
                    RocksDbNative.rocksdb_sstfilewriter_delete(writerHandle, (sbyte*)data, (UIntPtr)e.KeyLen, &err);
                    deletes++;
                }
                else RocksDbNative.rocksdb_sstfilewriter_put(writerHandle, (sbyte*)data, (UIntPtr)e.KeyLen, (sbyte*)(data + e.KeyLen), (UIntPtr)e.ValLen, &err);
                if (err is not null) throw new RocksDbNativeException((IntPtr)err);
            }

            written++;
        }

        writer.Finish();
        return (written, deletes);
    }

    public IReadOnlyList<int> IngestStagedFiles()
    {
        int[] levels = columnDb.IngestFiles(_stagedFiles, _stagedFileBytes);
        _stagedFiles.Clear();
        _stagedFileBytes.Clear();
        return levels;
    }

    public void DeleteStagedFiles()
    {
        foreach (string file in _stagedFiles) TryDelete(file);
        _stagedFiles.Clear();
        _stagedFileBytes.Clear();
    }

    private void TryDelete(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch (Exception e)
        {
            if (columnDb.Logger.IsDebug) columnDb.Logger.Debug($"Failed to delete staged SST file '{file}'; it is swept on the next start. {e}");
        }
    }

    public void Dispose()
    {
        foreach (byte[] slab in _slabs)
        {
            if (slab.Length == SlabSize) _slabPool.Return(slab);
        }
        _slabs.Clear();
        _entryPool.Return(_index);
        _index = [];
        if (_hashIndex is not null) ArrayPool<int>.Shared.Return(_hashIndex);
        _hashIndex = null;
    }
}
