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
/// <param name="indexed">Whether to keep a hash index of the keys, for <see cref="TryGetBuffered"/>.</param>
/// <param name="split">How the batch is cut into files at owner boundaries.</param>
/// <remarks>An indexed batch sorts a copy of its entries, so the index stays valid for lookups while the file is written.</remarks>
internal sealed class SstIngestWriteBatch(ColumnDb columnDb, bool indexed = false, SstFileSplit split = default) : ISstIngestWriteBatch
{
    private const int SlabSize = 1 << 20;
    private const int InitialIndexSize = 1 << 16;

    private static long _fileSeq;
    private static readonly ArrayPool<byte> _slabPool = ArrayPool<byte>.Create(SlabSize, 1024);
    private static readonly ArrayPool<Entry> _entryPool = ArrayPool<Entry>.Create(1 << 22, 8);
    private static readonly EnvOptions _envOptions = new();

    private readonly List<byte[]> _slabs = [];
    private Entry[] _index = _entryPool.Rent(InitialIndexSize);
    // Position + 1 of the latest entry of each key, by key hash, with linear probing; 0 is an empty slot.
    private int[]? _hashIndex = indexed ? RentHashIndex(2 * InitialIndexSize) : null;
    private int _hashIndexCount;
    private int _count;
    private int _slabIndex = -1;
    private int _slabOffset;
    private bool _isSealed;
    private readonly List<string> _stagedFiles = [];
    private readonly List<long> _stagedFileBytes = [];
    private readonly List<long> _ingestedFileBytes = [];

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
            sorted = _entryPool.Rent(_count);
            Array.Copy(_index, sorted, _count);
        }

        sorted.AsSpan(0, _count).Sort(comparer);

        Directory.CreateDirectory(columnDb.IngestStagingDir);
        long written = 0;
        long deletes = 0;
        try
        {
            WriteFiles(comparer, sorted, FirstAbove(comparer, sorted, splitAfter), ref written, ref deletes);
        }
        catch
        {
            DeleteStagedFiles();
            throw;
        }
        finally
        {
            if (sorted != _index) _entryPool.Return(sorted);
        }

        long fileBytes = 0;
        foreach (long bytes in _stagedFileBytes) fileBytes += bytes;
        return new SstSealStats(written, deletes, fileBytes, _stagedFiles.Count);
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

    private ulong OwnerOf(in Entry e) => split.OwnerPrefixLength == 0 ? 0 : e.KeyPrefix >> (64 - 8 * split.OwnerPrefixLength);

    /// <summary>
    /// Writes the sorted entries to files cut at <paramref name="firstAbove"/> and, with an owner prefix, at owner
    /// boundaries as <see cref="SstFileSplit"/> describes.
    /// </summary>
    /// <remarks>Writes of one key share an owner and a side of the cut, so they never land in different files.</remarks>
    private void WriteFiles(EntryComparer comparer, Entry[] sorted, int firstAbove, ref long written, ref long deletes)
    {
        bool byOwner = split.OwnerPrefixLength > 0;
        int fileStart = 0;
        long fileBytes = 0;
        for (int runStart = 0; runStart < _count;)
        {
            // A run is one owner's entries on one side of the cut.
            ulong owner = OwnerOf(in sorted[runStart]);
            int runLimit = runStart < firstAbove ? firstAbove : _count;
            int runEnd = runStart;
            long runBytes = 0;
            for (; runEnd < runLimit && OwnerOf(in sorted[runEnd]) == owner; runEnd++)
                runBytes += sorted[runEnd].KeyLen + Math.Max(sorted[runEnd].ValLen, 0);

            bool ownFile = byOwner && runBytes >= split.OwnFileBytes;
            bool cut = runStart == firstAbove || ownFile || (byOwner && fileBytes >= split.GroupFileBytes);
            if (cut && runStart > fileStart)
            {
                WriteFile(comparer, sorted, fileStart, runStart, ref written, ref deletes);
                fileStart = runStart;
                fileBytes = 0;
            }

            fileBytes += runBytes;
            if (ownFile)
            {
                WriteFile(comparer, sorted, fileStart, runEnd, ref written, ref deletes);
                fileStart = runEnd;
                fileBytes = 0;
            }

            runStart = runEnd;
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
        _ingestedFileBytes.AddRange(_stagedFileBytes);
        _stagedFileBytes.Clear();
    }

    public IReadOnlyList<int> FindIngestedLevels() => columnDb.FindLevels(_ingestedFileBytes);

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
