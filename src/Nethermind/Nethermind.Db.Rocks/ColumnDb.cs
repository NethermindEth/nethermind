// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Db.Rocks.Config;
using Nethermind.Logging;
using Nethermind.RocksDbBindings;
using Nethermind.RocksDbBindings.Native;

namespace Nethermind.Db.Rocks;

/// <summary>One column family of a <see cref="ColumnsDb{T}"/>.</summary>
public class ColumnDb(RocksDbInstance instance, string name, IRocksDbConfig config, ILogManager logManager)
    : DbOnTheRocks(instance, instance.Db.GetColumnFamily(name), name, config, logManager), ISstIngestible
{
    private static long _sstIngestSeq;

    private readonly RocksDbInstance _instance = instance;

    /// <summary>
    /// Clearing a single column family is not supported; it shares the underlying database with the other columns.
    /// </summary>
    /// <exception cref="NotSupportedException">Always thrown; clearing a single column family is not supported.</exception>
    public override void Clear() => throw new NotSupportedException();

    public ISstIngestWriteBatch StartSstIngestBatch() => new SstIngestWriteBatch(this);

    public string IngestStagingDir => Path.Combine(_instance.FullPath, "sst_ingest");

    private const int MaxL0FilesBeforeThrottle = 20;
    private const int L0DrainMaxPolls = 1500;
    private const int L0DrainPollMs = 20;

    private static readonly IngestExternalFileOptions IngestOptions = new IngestExternalFileOptions()
        .SetMoveFiles(true)
        .SetAllowGlobalSeqno(true)
        .SetAllowBlockingFlush(true);

    public void IngestStagedFiles(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return;
        try
        {
            _db.IngestExternalFiles([.. files], IngestOptions, _columnFamily);
        }
        catch (RocksDbException x)
        {
            // Ingestion also flushes this column's memtable and reads live SST metadata to pick a target level, so
            // corruption reported here is only the staged file's when the message names one; otherwise it is the
            // live DB's and must still schedule the repair marker.
            bool stagedFileCorruption = false;
            foreach (string file in files)
            {
                if (x.Message.Contains(Path.GetFileName(file), StringComparison.Ordinal))
                {
                    stagedFileCorruption = true;
                    break;
                }
            }

            HandleFatalDbError(x, scheduleRepairMarker: !stagedFileCorruption);
            throw;
        }
    }

    public void WaitForIngestCompactionHeadroom(CancellationToken cancellationToken)
    {
        for (int i = 0; i < L0DrainMaxPolls; i++)
        {
            if (cancellationToken.IsCancellationRequested) return;
            string? v = _db.GetProperty("rocksdb.num-files-at-level0", _columnFamily!);
            if (!int.TryParse(v, out int l0Files) || l0Files < MaxL0FilesBeforeThrottle) return;
            Thread.Sleep(L0DrainPollMs);
        }

        ILogger logger = _logger;
        if (logger.IsWarn) logger.Warn($"L0 of {_instance.Name} column {Name} did not drain below {MaxL0FilesBeforeThrottle} files within {L0DrainMaxPolls * L0DrainPollMs / 1000}s; continuing SST ingestion without compaction headroom");
    }

    private sealed class SstIngestWriteBatch(ColumnDb columnDb) : ISstIngestWriteBatch
    {
        private const long MaxBufferedBytes = 128L * 1024 * 1024;
        private const int SlabSize = 1 << 20;
        private const int RunBufferSize = 1 << 20;
        private const int RunHeaderSize = 2 * sizeof(int);

        // Worst-case permanent retention: slabs <= 1024 x 1 MiB = 1 GiB; entries <= 6 arrays/bucket over 2^16..2^22 x 32 B ~= 1.5 GiB.
        // 6 covers peak concurrency: six column batches alive per persist, one persist in flight.
        private static readonly ArrayPool<byte> _slabPool = ArrayPool<byte>.Create(SlabSize, 1024);
        private static readonly ArrayPool<Entry> _entryPool = ArrayPool<Entry>.Create(1 << 22, 6);
        // Dedicated pool for the slab-reference list backing so the per-persist list allocation stays off the shared
        // pool; sized to the worst-case 1024 slabs over the six concurrent column batches of a single in-flight persist.
        private static readonly ArrayPool<byte[]> _slabListPool = ArrayPool<byte[]>.Create(1024, 6);
        private static readonly EnvOptions _envOptions = new();

        private readonly ColumnDb _columnDb = columnDb;
        private readonly ArrayPoolList<byte[]> _slabs = new(_slabListPool, 16);
        private readonly ArrayPoolList<string> _stagedFiles = [with(4)];
        private readonly ArrayPoolList<string> _runFiles = [with(4)];
        private Entry[] _index = _entryPool.Rent(1 << 16);
        private int _count;
        private int _slabIndex = -1;
        private int _slabOffset;
        private long _bufferedBytes;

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

            _bufferedBytes += length + Unsafe.SizeOf<Entry>();
            if (_bufferedBytes >= MaxBufferedBytes) SpillRun();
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
            _slabIndex = _slabs.Count > 0 ? 0 : -1;
            _slabOffset = 0;
            _bufferedBytes = 0;
        }

        private readonly struct EntryComparer(byte[][] slabs) : IComparer<Entry>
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

        private unsafe void FlushChunk()
        {
            if (_count == 0) return;

            EntryComparer comparer = new(_slabs.UnsafeGetInternalArray());
            _index.AsSpan(0, _count).Sort(comparer);

            string file = NextStagingPath("sst");

            try
            {
                using SstFileWriter writer = new(_envOptions, WriterOptions());
                rocksdb_sstfilewriter_t* writerHandle = (rocksdb_sstfilewriter_t*)writer.Handle;
                writer.Open(file);
                for (int i = 0; i < _count; i++)
                {
                    ref Entry e = ref _index[i];
                    // Equal keys sort by ascending Seq; only the last of each run (the latest write) is emitted.
                    if (i + 1 < _count && comparer.IsSameKey(in e, in _index[i + 1])) continue;
                    // Safety: Reserve wrote KeyLen (+ ValLen for puts) contiguous bytes at [Offset, Offset + length)
                    // inside _slabs[Slab], so data, data + KeyLen and data + KeyLen + ValLen all stay within the pinned
                    // slab; the native put/delete therefore cannot read or write past the slab's bounds.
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
            catch (Exception writerError)
            {
                HandleWriterError(writerError, file);
                throw;
            }

            _stagedFiles.Add(file);
            Clear();
        }

        private string NextStagingPath(string extension)
        {
            Directory.CreateDirectory(_columnDb.IngestStagingDir);
            return Path.Combine(_columnDb.IngestStagingDir, $"{_columnDb.Name}_{Interlocked.Increment(ref _sstIngestSeq)}.{extension}");
        }

        private ColumnFamilyOptions WriterOptions() =>
            _columnDb._instance.GetColumnFamilyOptions(_columnDb.Name)
                ?? throw new InvalidOperationException($"No column family options registered for column {_columnDb.Name} of {_columnDb._instance.Name}");

        private void HandleWriterError(Exception writerError, string? file)
        {
            if (writerError is RocksDbException dbEx) _columnDb.HandleFatalDbError(dbEx, scheduleRepairMarker: false);
            if (file is null) return;
            try
            {
                if (File.Exists(file)) File.Delete(file);
            }
            catch (Exception cleanupError)
            {
                if (_columnDb._logger.IsDebug) _columnDb._logger.Debug($"Failed to delete partial SST file '{file}' after a writer error; it will be swept on next startup. {cleanupError}");
            }
        }

        /// <summary>Writes the buffered entries to a temporary sorted run file and empties the buffer.</summary>
        /// <remarks>
        /// A run holds one record per key, the latest write, as <c>[i32 keyLen][i32 valLen, -1 = delete][key][value]</c>
        /// in key order. Runs are merged into the staged SST files by <see cref="MergeRunsToStagedFiles"/>, so the files
        /// of one batch never overlap however many times the buffer filled up.
        /// </remarks>
        private void SpillRun()
        {
            if (_count == 0) return;

            EntryComparer comparer = new(_slabs.UnsafeGetInternalArray());
            _index.AsSpan(0, _count).Sort(comparer);

            string file = NextStagingPath("run");
            _runFiles.Add(file);
            // Names restart with every process, so a leftover the startup sweep could not delete may hold this one;
            // no redo marker lists a run file, so overwriting it is safe.
            using (FileStream stream = new(file, FileMode.Create, FileAccess.Write, FileShare.None, RunBufferSize))
            {
                Span<byte> header = stackalloc byte[RunHeaderSize];
                for (int i = 0; i < _count; i++)
                {
                    ref Entry e = ref _index[i];
                    if (i + 1 < _count && comparer.IsSameKey(in e, in _index[i + 1])) continue;
                    BinaryPrimitives.WriteInt32LittleEndian(header, e.KeyLen);
                    BinaryPrimitives.WriteInt32LittleEndian(header[sizeof(int)..], e.ValLen);
                    stream.Write(header);
                    stream.Write(_slabs[e.Slab].AsSpan(e.Offset, e.KeyLen + Math.Max(e.ValLen, 0)));
                }
            }

            Clear();
        }

        /// <summary>Merges the spilled runs into staged SST files whose key ranges do not overlap.</summary>
        /// <remarks>
        /// K-way merge that streams one record per run and reads the entries still buffered straight from memory, as the
        /// newest source. Of the records sharing a key only the one from the newest source is written, a delete included.
        /// A new output file starts once the current one holds <see cref="MaxBufferedBytes"/>, always between two keys, so
        /// the outputs are globally sorted and RocksDB can ingest them below L0. The runs are deleted only when the merge
        /// ends, so the staging directory briefly holds about twice the bytes this batch persists.
        /// </remarks>
        private void MergeRunsToStagedFiles()
        {
            RunReader?[] readers = new RunReader?[_runFiles.Count];
            SstFileWriter? writer = null;
            string? file = null;
            try
            {
                ColumnFamilyOptions writerOptions = WriterOptions();
                PriorityQueue<MergeSource, MergeSource> heads = new(readers.Length + 1, MergeSourceComparer.Instance);
                for (int i = 0; i < readers.Length; i++)
                {
                    RunReader reader = readers[i] = new RunReader(_runFiles[i], i);
                    if (reader.MoveNext()) heads.Enqueue(reader, reader);
                }

                BufferedEntries buffered = new(this, readers.Length);
                if (buffered.MoveNext()) heads.Enqueue(buffered, buffered);

                long writtenBytes = 0;
                while (heads.TryDequeue(out MergeSource? newest, out _))
                {
                    if (writer is not null && writtenBytes >= MaxBufferedBytes)
                    {
                        writer.Finish();
                        writer.Dispose();
                        writer = null;
                        _stagedFiles.Add(file!);
                        file = null;
                    }

                    if (writer is null)
                    {
                        file = NextStagingPath("sst");
                        writer = new SstFileWriter(_envOptions, writerOptions);
                        writer.Open(file);
                        writtenBytes = 0;
                    }

                    WriteRecord(writer, newest.Record, newest.KeyLen, newest.ValLen);
                    writtenBytes += newest.KeyLen + Math.Max(newest.ValLen, 0);

                    while (heads.TryPeek(out MergeSource? older, out _) && older.Key.SequenceEqual(newest.Key))
                    {
                        heads.Dequeue();
                        if (older.MoveNext()) heads.Enqueue(older, older);
                    }

                    if (newest.MoveNext()) heads.Enqueue(newest, newest);
                }

                if (writer is not null)
                {
                    writer.Finish();
                    writer.Dispose();
                    writer = null;
                    _stagedFiles.Add(file!);
                    file = null;
                }
            }
            catch (Exception writerError)
            {
                writer?.Dispose();
                HandleWriterError(writerError, file);
                throw;
            }
            finally
            {
                foreach (RunReader? reader in readers) reader?.Dispose();
                DeleteRunFiles();
                Clear();
            }
        }

        /// <summary>Appends one record to an open SST file writer.</summary>
        /// <remarks>
        /// Safety: <paramref name="record"/> holds <paramref name="keyLen"/> key bytes followed by the value bytes (none
        /// for a delete, which is <paramref name="valLen"/> below zero), so every pointer handed to the native call stays
        /// within the pinned span.
        /// </remarks>
        private static unsafe void WriteRecord(SstFileWriter writer, ReadOnlySpan<byte> record, int keyLen, int valLen)
        {
            rocksdb_sstfilewriter_t* writerHandle = (rocksdb_sstfilewriter_t*)writer.Handle;
            fixed (byte* data = &MemoryMarshal.GetReference(record))
            {
                sbyte* err = null;
                if (valLen < 0) RocksDbNative.rocksdb_sstfilewriter_delete(writerHandle, (sbyte*)data, (UIntPtr)keyLen, &err);
                else RocksDbNative.rocksdb_sstfilewriter_put(writerHandle, (sbyte*)data, (UIntPtr)keyLen, (sbyte*)(data + keyLen), (UIntPtr)valLen, &err);
                if (err is not null) throw new RocksDbNativeException((IntPtr)err);
            }
        }

        private void DeleteRunFiles()
        {
            foreach (string file in _runFiles)
            {
                try
                {
                    if (File.Exists(file)) File.Delete(file);
                }
                catch (Exception e)
                {
                    if (_columnDb._logger.IsDebug) _columnDb._logger.Debug($"Failed to delete SST ingest run file '{file}'; it will be swept on next startup. {e}");
                }
            }
            _runFiles.Clear();
        }

        /// <summary>One sorted input of the merge, positioned on a single record: the key bytes followed by the value bytes.</summary>
        private abstract class MergeSource(int index)
        {
            public int Index => index;
            public int KeyLen { get; protected set; }
            public int ValLen { get; protected set; }
            public abstract ReadOnlySpan<byte> Record { get; }
            public ReadOnlySpan<byte> Key => Record[..KeyLen];

            public abstract bool MoveNext();
        }

        /// <summary>Walks the entries still buffered in memory in key order, yielding the latest write of each key.</summary>
        private sealed class BufferedEntries : MergeSource
        {
            private readonly SstIngestWriteBatch _batch;
            private readonly EntryComparer _comparer;
            private int _next;
            private int _current;

            public BufferedEntries(SstIngestWriteBatch batch, int index) : base(index)
            {
                _batch = batch;
                _comparer = new EntryComparer(batch._slabs.UnsafeGetInternalArray());
                batch._index.AsSpan(0, batch._count).Sort(_comparer);
            }

            public override ReadOnlySpan<byte> Record
            {
                get
                {
                    ref Entry e = ref _batch._index[_current];
                    return _batch._slabs[e.Slab].AsSpan(e.Offset, e.KeyLen + Math.Max(e.ValLen, 0));
                }
            }

            public override bool MoveNext()
            {
                Entry[] index = _batch._index;
                int count = _batch._count;
                while (_next + 1 < count && _comparer.IsSameKey(in index[_next], in index[_next + 1])) _next++;
                if (_next >= count) return false;

                _current = _next++;
                KeyLen = index[_current].KeyLen;
                ValLen = index[_current].ValLen;
                return true;
            }
        }

        /// <summary>Streams the records of one spilled run, holding a single record in memory.</summary>
        private sealed class RunReader(string file, int index) : MergeSource(index), IDisposable
        {
            private readonly FileStream _stream = new(file, FileMode.Open, FileAccess.Read, FileShare.Read, RunBufferSize, FileOptions.SequentialScan);
            private byte[] _record = new byte[256];
            private int _length;

            public override ReadOnlySpan<byte> Record => _record.AsSpan(0, _length);

            public override bool MoveNext()
            {
                Span<byte> header = stackalloc byte[RunHeaderSize];
                int read = _stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
                if (read == 0) return false;
                if (read < header.Length) throw new EndOfStreamException($"SST ingest run file '{file}' is truncated");

                KeyLen = BinaryPrimitives.ReadInt32LittleEndian(header);
                ValLen = BinaryPrimitives.ReadInt32LittleEndian(header[sizeof(int)..]);
                _length = KeyLen + Math.Max(ValLen, 0);
                if (_record.Length < _length) _record = new byte[Math.Max(_length, _record.Length * 2)];
                _stream.ReadExactly(_record, 0, _length);
                return true;
            }

            public void Dispose() => _stream.Dispose();
        }

        /// <summary>Orders merge heads by key; of equal keys the head of the newer source comes first.</summary>
        private sealed class MergeSourceComparer : IComparer<MergeSource>
        {
            public static readonly MergeSourceComparer Instance = new();

            public int Compare(MergeSource? x, MergeSource? y)
            {
                int c = x!.Key.SequenceCompareTo(y!.Key);
                return c != 0 ? c : y.Index.CompareTo(x.Index);
            }
        }

        public IReadOnlyList<string> SealToStagedFiles()
        {
            if (_runFiles.Count == 0)
            {
                FlushChunk();
            }
            else
            {
                MergeRunsToStagedFiles();
            }

            return _stagedFiles;
        }

        public void IngestStagedFiles()
        {
            _columnDb.IngestStagedFiles(_stagedFiles);
            _stagedFiles.Clear();
        }

        public void DeleteStagedFiles()
        {
            foreach (string file in _stagedFiles)
            {
                try
                {
                    if (File.Exists(file)) File.Delete(file);
                }
                catch (Exception e)
                {
                    if (_columnDb._logger.IsDebug) _columnDb._logger.Debug($"Failed to delete staged SST file '{file}' during cleanup; it will be swept on next startup. {e}");
                }
            }
            _stagedFiles.Clear();
            DeleteRunFiles();
        }

        public void Dispose()
        {
            DeleteRunFiles();
            _runFiles.Dispose();
            foreach (byte[] slab in _slabs)
            {
                if (slab.Length == SlabSize) _slabPool.Return(slab);
            }
            _slabs.Dispose();
            _entryPool.Return(_index);
            _index = [];
            _stagedFiles.Dispose();
        }
    }

}
