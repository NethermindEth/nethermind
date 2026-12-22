// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.RocksDbBindings;
using Nethermind.RocksDbBindings.Native;

namespace Nethermind.Db.Rocks;

/// <summary>Buffers writes in memory and writes them sorted, the latest write of each key only, to staged SST files of disjoint key ranges.</summary>
/// <param name="stagingDir">The directory to stage the files in.</param>
/// <param name="indexed">Whether to keep a hash index of the keys, for <see cref="TryGetBuffered"/>.</param>
/// <param name="splitPrefixBits">The number of leading key bits naming a key range that gets files of its own; 0 for none.</param>
/// <remarks>
/// An indexed batch sorts a copy of its entries, so the index stays valid for lookups while the file is written. The
/// buffers come from the shared pools, which release what stays unused after the ingestion ends.
/// </remarks>
internal sealed class SstIngestWriteBatch(ColumnDb columnDb, string stagingDir, bool indexed = false, int splitPrefixBits = 0) : ISstIngestWriteBatch
{
    private const int SlabSize = 1 << 20;
    private const int InitialIndexSize = 1 << 16;

    private static long _fileSeq;
    private static readonly EnvOptions _envOptions = new();

    private readonly List<byte[]> _slabs = [];
    private Entry[] _index = ArrayPool<Entry>.Shared.Rent(InitialIndexSize);
    // Position + 1 of the latest entry of each key, by key hash, with linear probing; 0 is an empty slot.
    private int[]? _hashIndex = indexed ? RentHashIndex(2 * InitialIndexSize) : null;
    private int _hashIndexCount;
    private int _count;
    private int _slabIndex = -1;
    private int _slabOffset;
    private bool _isSealed;
    private readonly List<string> _stagedFiles = [];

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

    /// <exception cref="NotSupportedException">Always: an SST ingest batch is written once and not reused.</exception>
    public void Clear() => throw new NotSupportedException("An SST ingest batch cannot be cleared");

    private void Append(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool isDelete)
    {
        if (_isSealed) throw new InvalidOperationException("An SST ingest batch takes no writes once sealed");

        int length = key.Length + (isDelete ? 0 : value.Length);
        Span<byte> destination = Reserve(length, out int slab, out int offset);
        key.CopyTo(destination);
        if (!isDelete) value.CopyTo(destination[key.Length..]);

        if (_count == _index.Length) GrowIndex();
        ulong prefix = ReadPrefix(key);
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

            if (_slabIndex == _slabs.Count) _slabs.Add(ArrayPool<byte>.Shared.Rent(SlabSize));
            _slabOffset = 0;
        }

        slab = _slabIndex;
        offset = _slabOffset;
        _slabOffset += length;
        return _slabs[slab].AsSpan(offset, length);
    }

    private void GrowIndex()
    {
        Entry[] grown = ArrayPool<Entry>.Shared.Rent(_index.Length * 2);
        Array.Copy(_index, grown, _count);
        ArrayPool<Entry>.Shared.Return(_index);
        _index = grown;
    }

    private readonly struct EntryComparer(List<byte[]> slabs) : IComparer<Entry>
    {
        public ReadOnlySpan<byte> KeyOf(in Entry e) => slabs[e.Slab].AsSpan(e.Offset, e.KeyLen);

        public bool IsSameKey(in Entry x, in Entry y) =>
            x.KeyPrefix == y.KeyPrefix && x.KeyLen == y.KeyLen && KeyOf(in x).SequenceEqual(KeyOf(in y));

        public int Compare(Entry x, Entry y)
        {
            int c = x.KeyPrefix.CompareTo(y.KeyPrefix);
            if (c != 0) return c;
            c = KeyOf(in x).SequenceCompareTo(KeyOf(in y));
            return c != 0 ? c : x.Seq.CompareTo(y.Seq);
        }
    }

    public SstSealStats Seal(ReadOnlySpan<byte> splitAfter = default)
    {
        if (_isSealed) throw new InvalidOperationException("An SST ingest batch is sealed once");
        _isSealed = true;
        if (_count == 0) return default;

        EntryComparer comparer = new(_slabs);
        // The hash index points into _index, so an indexed batch sorts a copy.
        Entry[] sorted = _index;
        if (_hashIndex is not null)
        {
            sorted = ArrayPool<Entry>.Shared.Rent(_count);
            Array.Copy(_index, sorted, _count);
        }

        sorted.AsSpan(0, _count).Sort(comparer);

        Directory.CreateDirectory(stagingDir);
        SstSealStats stats;
        try
        {
            stats = WriteFiles(comparer, sorted, FirstAbove(comparer, sorted, splitAfter)) with
            {
                HighestKey = comparer.KeyOf(in sorted[_count - 1]).ToArray()
            };
        }
        catch
        {
            DeleteStagedFiles();
            throw;
        }
        finally
        {
            if (sorted != _index) ArrayPool<Entry>.Shared.Return(sorted);
        }

        return stats;
    }

    /// <returns>The position of the first sorted entry above <paramref name="splitAfter"/>; 0 when it is empty.</returns>
    private int FirstAbove(EntryComparer comparer, Entry[] sorted, ReadOnlySpan<byte> splitAfter)
    {
        if (splitAfter.IsEmpty) return 0;

        int low = 0;
        int high = _count;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (comparer.KeyOf(in sorted[middle]).SequenceCompareTo(splitAfter) <= 0) low = middle + 1;
            else high = middle;
        }

        return low;
    }

    private ulong RangeOf(in Entry e) => splitPrefixBits == 0 ? 0 : e.KeyPrefix >> (64 - splitPrefixBits);

    /// <summary>Writes the sorted entries to one file per key range, each cut again at <paramref name="firstAbove"/>.</summary>
    /// <remarks>Writes of one key share a range and a side of the cut, so they never land in different files.</remarks>
    private SstSealStats WriteFiles(EntryComparer comparer, Entry[] sorted, int firstAbove)
    {
        if (splitPrefixBits == 0 || (_count > 0 && RangeOf(in sorted[0]) == RangeOf(in sorted[_count - 1])))
        {
            return firstAbove > 0 && firstAbove < _count
                ? Sum(WriteFile(comparer, sorted, 0, firstAbove), WriteFile(comparer, sorted, firstAbove, _count))
                : WriteFile(comparer, sorted, 0, _count);
        }

        SstSealStats stats = default;
        int fileStart = 0;
        for (int i = 1; i <= _count; i++)
        {
            if (i < _count && i != firstAbove && RangeOf(in sorted[i]) == RangeOf(in sorted[fileStart])) continue;

            stats = Sum(stats, WriteFile(comparer, sorted, fileStart, i));
            fileStart = i;
        }

        return stats;
    }

    private static SstSealStats Sum(in SstSealStats x, in SstSealStats y) =>
        new(x.Entries + y.Entries, x.Deletes + y.Deletes, x.FileBytes + y.FileBytes, x.Files + y.Files);

    private SstSealStats WriteFile(EntryComparer comparer, Entry[] sorted, int from, int to)
    {
        string file = Path.Combine(stagingDir, $"{columnDb.Name}_{Interlocked.Increment(ref _fileSeq)}.sst");
        // Staged before writing, so a failure deletes it with the rest.
        _stagedFiles.Add(file);
        (long entries, long deletes) = WriteSorted(file, comparer, sorted, from, to);
        return new SstSealStats(entries, deletes, new FileInfo(file).Length, 1);
    }

    /// <summary>Writes the sorted entries <paramref name="from"/> to <paramref name="to"/> to <paramref name="file"/>, the latest write of each key only.</summary>
    /// <returns>The number of keys written, and of those written as deletes.</returns>
    /// <remarks>
    /// Safety: an entry's key, and value for a put, are <c>KeyLen</c> (+ <c>ValLen</c>) contiguous bytes at <c>Offset</c>
    /// inside its pinned slab, so the native put and delete never read past the slab.
    /// </remarks>
    private unsafe (long Entries, long Deletes) WriteSorted(string file, EntryComparer comparer, Entry[] sorted, int from, int to)
    {
        using SstFileWriter writer = new(_envOptions, columnDb.WriterOptions());
        rocksdb_sstfilewriter_t* writerHandle = (rocksdb_sstfilewriter_t*)writer.Handle;
        writer.Open(file);
        long written = 0;
        long deletes = 0;
        for (int i = from; i < to; i++)
        {
            ref Entry e = ref sorted[i];
            // Equal keys sort by ascending Seq, so the last of each run is the latest write.
            if (i + 1 < to && comparer.IsSameKey(in e, in sorted[i + 1])) continue;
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

    public void Ingest()
    {
        if (_stagedFiles.Count == 0) return;

        columnDb.IngestFiles(_stagedFiles);
        _stagedFiles.Clear();
    }

    public void DeleteStagedFiles()
    {
        foreach (string file in _stagedFiles) TryDelete(file);
        _stagedFiles.Clear();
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
            if (slab.Length == SlabSize) ArrayPool<byte>.Shared.Return(slab);
        }
        _slabs.Clear();
        ArrayPool<Entry>.Shared.Return(_index);
        _index = [];
        if (_hashIndex is not null) ArrayPool<int>.Shared.Return(_hashIndex);
        _hashIndex = null;
    }
}
