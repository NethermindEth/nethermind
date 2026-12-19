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

/// <summary>Buffers writes in memory and writes them sorted, the latest write of each key only, to one staged SST file.</summary>
internal sealed class SstIngestWriteBatch(ColumnDb columnDb) : ISstIngestWriteBatch
{
    private const int SlabSize = 1 << 20;

    private static long _fileSeq;
    private static readonly ArrayPool<byte> _slabPool = ArrayPool<byte>.Create(SlabSize, 1024);
    private static readonly ArrayPool<Entry> _entryPool = ArrayPool<Entry>.Create(1 << 22, 8);
    private static readonly EnvOptions _envOptions = new();

    private readonly List<byte[]> _slabs = [];
    private readonly List<string> _stagedFiles = [];
    private Entry[] _index = _entryPool.Rent(1 << 16);
    private int _count;
    private int _slabIndex = -1;
    private int _slabOffset;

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
        int length = key.Length + (isDelete ? 0 : value.Length);
        Span<byte> destination = Reserve(length, out int slab, out int offset);
        key.CopyTo(destination);
        if (!isDelete) value.CopyTo(destination[key.Length..]);

        if (_count == _index.Length) GrowIndex();
        _index[_count] = new Entry
        {
            KeyPrefix = ReadPrefix(key),
            Slab = slab,
            Offset = offset,
            KeyLen = key.Length,
            ValLen = isDelete ? -1 : value.Length,
            Seq = _count,
        };
        _count++;
    }

    private static ulong ReadPrefix(ReadOnlySpan<byte> key)
    {
        if (key.Length >= sizeof(ulong)) return BinaryPrimitives.ReadUInt64BigEndian(key);
        Span<byte> padded = stackalloc byte[sizeof(ulong)];
        padded.Clear();
        key.CopyTo(padded);
        return BinaryPrimitives.ReadUInt64BigEndian(padded);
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
        if (_count == 0) return _stagedFiles;

        EntryComparer comparer = new(_slabs);
        _index.AsSpan(0, _count).Sort(comparer);

        Directory.CreateDirectory(columnDb.IngestStagingDir);
        string file = Path.Combine(columnDb.IngestStagingDir, $"{columnDb.Name}_{Interlocked.Increment(ref _fileSeq)}.sst");
        try
        {
            WriteSorted(file, comparer);
        }
        catch
        {
            TryDelete(file);
            throw;
        }

        _stagedFiles.Add(file);
        Clear();
        return _stagedFiles;
    }

    /// <summary>Writes the sorted entries to <paramref name="file"/>, the latest write of each key only.</summary>
    /// <remarks>
    /// Safety: an entry's key, and value for a put, are <c>KeyLen</c> (+ <c>ValLen</c>) contiguous bytes at <c>Offset</c>
    /// inside its pinned slab, so the native put and delete never read past the slab.
    /// </remarks>
    private unsafe void WriteSorted(string file, EntryComparer comparer)
    {
        using SstFileWriter writer = new(_envOptions, columnDb.WriterOptions());
        rocksdb_sstfilewriter_t* writerHandle = (rocksdb_sstfilewriter_t*)writer.Handle;
        writer.Open(file);
        for (int i = 0; i < _count; i++)
        {
            ref Entry e = ref _index[i];
            // Equal keys sort by ascending Seq, so the last of each run is the latest write.
            if (i + 1 < _count && comparer.IsSameKey(in e, in _index[i + 1])) continue;
            fixed (byte* slabPtr = &MemoryMarshal.GetArrayDataReference(_slabs[e.Slab]))
            {
                byte* data = slabPtr + e.Offset;
                sbyte* err = null;
                if (e.ValLen < 0) RocksDbNative.rocksdb_sstfilewriter_delete(writerHandle, (sbyte*)data, (UIntPtr)e.KeyLen, &err);
                else RocksDbNative.rocksdb_sstfilewriter_put(writerHandle, (sbyte*)data, (UIntPtr)e.KeyLen, (sbyte*)(data + e.KeyLen), (UIntPtr)e.ValLen, &err);
                if (err is not null) throw new RocksDbNativeException((IntPtr)err);
            }
        }
        writer.Finish();
    }

    public void IngestStagedFiles()
    {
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
            if (slab.Length == SlabSize) _slabPool.Return(slab);
        }
        _entryPool.Return(_index);
        _index = [];
    }
}
