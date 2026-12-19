// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Db;

/// <summary>
/// One column database over two stores: the columns in <c>heavyColumns</c> live in <c>heavy</c>, every other column
/// in <c>main</c>, so writes to the two sets go through separate write queues.
/// </summary>
/// <remarks>
/// <para>
/// A batch whose writes skip the WAL, as sync batches do, promises no atomicity, so its two halves are written one
/// after the other without coordination.
/// </para>
/// <para>
/// A durable batch that writes both stores keeps the atomicity of a single store as follows:
/// <list type="bullet">
/// <item>Readers: the two writes run under the write side of a gate whose read side guards snapshot creation, so no
/// snapshot sees one half without the other.</item>
/// <item>Crashes: the heavy half is also recorded as a redo log in the main half, under a commit sequence number.
/// The main half is written and its WAL synced before the heavy half is written, with that sequence number, and
/// synced. The heavy store is therefore never ahead of the main one, and is at most one commit behind it, which
/// <see cref="Open"/> rolls forward from the redo log.</item>
/// </list>
/// </para>
/// </remarks>
public sealed class SplitColumnsDb<T> : IColumnsDb<T>, ITunableDb where T : struct, Enum
{
    private const byte OpPut = 0;
    private const byte OpDelete = 1;
    private const byte OpMerge = 2;

    private static readonly byte[] CommitSeqKey = Keccak.Compute("SplitColumnsDbCommitSeq").BytesToArray();
    private static readonly byte[] RedoKey = Keccak.Compute("SplitColumnsDbRedo").BytesToArray();
    private static readonly byte[] SplitMarkerKey = Keccak.Compute("SplitColumnsDbEnabled").BytesToArray();

    private readonly IColumnsDb<T> _main;
    private readonly IColumnsDb<T> _heavy;
    private readonly T _metadata;
    private readonly T[] _columns;
    private readonly bool[] _isHeavy;
    private readonly ReaderWriterLockSlim _gate = new(LockRecursionPolicy.NoRecursion);
    private long _commitSeq;

    private SplitColumnsDb(IColumnsDb<T> main, IColumnsDb<T> heavy, IReadOnlyCollection<T> heavyColumns, T metadata, long commitSeq)
    {
        _main = main;
        _heavy = heavy;
        _metadata = metadata;
        _columns = Enum.GetValues<T>();
        _isHeavy = new bool[_columns.Length];
        foreach (T column in heavyColumns) _isHeavy[IndexOf(column)] = true;
        _commitSeq = commitSeq;
    }

    /// <summary>Wraps the two stores, first completing a durable commit a crash left half written.</summary>
    /// <param name="metadata">A column that stays in <paramref name="main"/>, where the commit bookkeeping is kept.</param>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="main"/> already holds data written without the split, or the stores are out of step by more
    /// than one commit.
    /// </exception>
    public static SplitColumnsDb<T> Open(IColumnsDb<T> main, IColumnsDb<T> heavy, IReadOnlyCollection<T> heavyColumns, T metadata)
    {
        IDb mainMetadata = main.GetColumnDb(metadata);
        IDb heavyMetadata = heavy.GetColumnDb(metadata);
        if (mainMetadata.Get(SplitMarkerKey) is null)
        {
            foreach (T column in heavyColumns)
            {
                if (main.GetColumnDb(column) is ISortedKeyValueStore { FirstKey: not null })
                    throw new InvalidOperationException($"Column {column} already holds data in the main store; splitting it off needs a new database.");
            }

            mainMetadata.Set(SplitMarkerKey, [1]);
            main.SyncWal();
        }

        long heavySeq = heavyMetadata.Get(CommitSeqKey) is { } heavySeqBytes ? BinaryPrimitives.ReadInt64BigEndian(heavySeqBytes) : 0;
        long commitSeq = heavySeq;
        SplitColumnsDb<T> db = new(main, heavy, heavyColumns, metadata, commitSeq);
        if (mainMetadata.Get(RedoKey) is { } redo)
        {
            long redoSeq = BinaryPrimitives.ReadInt64BigEndian(redo);
            if (redoSeq == heavySeq + 1)
            {
                db.ReplayIntoHeavy(redo);
                commitSeq = redoSeq;
            }
            else if (redoSeq != heavySeq)
            {
                throw new InvalidOperationException($"The heavy store is at commit {heavySeq} and the main store at {redoSeq}; only one commit can be rolled forward.");
            }
        }

        db._commitSeq = commitSeq;
        return db;
    }

    /// <summary>Whether <paramref name="main"/> was opened as the main store of a split database before.</summary>
    public static bool IsSplit(IColumnsDb<T> main, T metadata) => main.GetColumnDb(metadata).Get(SplitMarkerKey) is not null;

    private int IndexOf(T column) => Array.IndexOf(_columns, column);

    private bool IsHeavy(T column) => _isHeavy[IndexOf(column)];

    private void ReplayIntoHeavy(byte[] redo)
    {
        using IColumnsWriteBatch<T> batch = _heavy.StartWriteBatch();
        int position = sizeof(long);
        while (position < redo.Length)
        {
            T column = _columns[redo[position]];
            byte op = redo[position + 1];
            int keyLength = BinaryPrimitives.ReadInt32BigEndian(redo.AsSpan(position + 2));
            position += 2 + sizeof(int);
            ReadOnlySpan<byte> key = redo.AsSpan(position, keyLength);
            position += keyLength;
            int valueLength = BinaryPrimitives.ReadInt32BigEndian(redo.AsSpan(position));
            position += sizeof(int);
            ReadOnlySpan<byte> value = redo.AsSpan(position, valueLength);
            position += valueLength;

            IWriteBatch columnBatch = batch.GetColumnBatch(column);
            switch (op)
            {
                case OpPut: columnBatch.PutSpan(key, value); break;
                case OpDelete: columnBatch.Remove(key); break;
                case OpMerge: columnBatch.Merge(key, value); break;
                default: throw new InvalidDataException($"Unknown operation {op} in the split redo log");
            }
        }

        batch.GetColumnBatch(_metadata).PutSpan(CommitSeqKey, EncodeSeq(BinaryPrimitives.ReadInt64BigEndian(redo)));
        batch.Dispose();
        _heavy.SyncWal();
    }

    private static byte[] EncodeSeq(long seq)
    {
        byte[] bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, seq);
        return bytes;
    }

    public IDb GetColumnDb(T key) => IsHeavy(key) ? _heavy.GetColumnDb(key) : _main.GetColumnDb(key);

    public IEnumerable<T> ColumnKeys => _main.ColumnKeys;

    public IColumnsWriteBatch<T> StartWriteBatch() => new SplitWriteBatch(this);

    public IColumnDbSnapshot<T> CreateSnapshot() => CreateSnapshot(sequentialReadAhead: false);

    public IColumnDbSnapshot<T> CreateSnapshot(bool sequentialReadAhead)
    {
        _gate.EnterReadLock();
        try
        {
            IColumnDbSnapshot<T> main = _main.CreateSnapshot(sequentialReadAhead);
            try
            {
                return new SplitSnapshot(this, main, _heavy.CreateSnapshot(sequentialReadAhead));
            }
            catch
            {
                main.Dispose();
                throw;
            }
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public IDbMeta.DbMetric GatherMetric()
    {
        IDbMeta.DbMetric main = _main.GatherMetric();
        IDbMeta.DbMetric heavy = _heavy.GatherMetric();
        return new IDbMeta.DbMetric
        {
            Size = main.Size + heavy.Size,
            CacheSize = main.CacheSize + heavy.CacheSize,
            IndexSize = main.IndexSize + heavy.IndexSize,
            MemtableSize = main.MemtableSize + heavy.MemtableSize,
            TotalReads = main.TotalReads + heavy.TotalReads,
            TotalWrites = main.TotalWrites + heavy.TotalWrites,
        };
    }

    public long EstimatedCount => _main.EstimatedCount + _heavy.EstimatedCount;

    public void Flush(bool onlyWal = false)
    {
        _heavy.Flush(onlyWal);
        _main.Flush(onlyWal);
    }

    public void SyncWal()
    {
        _heavy.SyncWal();
        _main.SyncWal();
    }

    public void FlushOrThrow()
    {
        _heavy.FlushOrThrow();
        _main.FlushOrThrow();
    }

    public void Clear()
    {
        _heavy.Clear();
        _main.Clear();
    }

    public void Compact()
    {
        _heavy.Compact();
        _main.Compact();
    }

    public void InterruptCompactions()
    {
        _heavy.InterruptCompactions();
        _main.InterruptCompactions();
    }

    public bool WasRepairedOnOpen => _main.WasRepairedOnOpen || _heavy.WasRepairedOnOpen;

    public void AcknowledgeRepair()
    {
        _heavy.AcknowledgeRepair();
        _main.AcknowledgeRepair();
    }

    public void Tune(ITunableDb.TuneType type)
    {
        (_heavy as ITunableDb)?.Tune(type);
        (_main as ITunableDb)?.Tune(type);
    }

    public void Dispose()
    {
        _heavy.Dispose();
        _main.Dispose();
        _gate.Dispose();
    }

    private sealed class SplitSnapshot(SplitColumnsDb<T> db, IColumnDbSnapshot<T> main, IColumnDbSnapshot<T> heavy) : IColumnDbSnapshot<T>
    {
        public IReadOnlyKeyValueStore GetColumn(T key) => db.IsHeavy(key) ? heavy.GetColumn(key) : main.GetColumn(key);

        public void Dispose()
        {
            heavy.Dispose();
            main.Dispose();
        }
    }

    private sealed class SplitWriteBatch(SplitColumnsDb<T> db) : IColumnsWriteBatch<T>
    {
        private readonly IColumnsWriteBatch<T> _main = db._main.StartWriteBatch();
        private IColumnsWriteBatch<T>? _heavy;
        private ArrayBufferWriter<byte>? _redo;
        private bool _skipsWal;
        private bool _disposed;

        public IWriteBatch GetColumnBatch(T key)
        {
            if (!db.IsHeavy(key)) return new ColumnBatch(this, _main.GetColumnBatch(key), column: -1);

            _heavy ??= db._heavy.StartWriteBatch();
            return new ColumnBatch(this, _heavy.GetColumnBatch(key), db.IndexOf(key));
        }

        private void Record(int column, byte op, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags)
        {
            if (column < 0 || _skipsWal) return;

            if ((flags & WriteFlags.DisableWAL) != 0)
            {
                _skipsWal = true;
                _redo = null;
                return;
            }

            _redo ??= new ArrayBufferWriter<byte>(4096);
            Span<byte> header = _redo.GetSpan(2 + sizeof(int));
            header[0] = (byte)column;
            header[1] = op;
            BinaryPrimitives.WriteInt32BigEndian(header[2..], key.Length);
            _redo.Advance(2 + sizeof(int));
            _redo.Write(key);
            BinaryPrimitives.WriteInt32BigEndian(_redo.GetSpan(sizeof(int)), value.Length);
            _redo.Advance(sizeof(int));
            _redo.Write(value);
        }

        public void Clear()
        {
            _main.Clear();
            _heavy?.Clear();
            _redo?.Clear();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_heavy is null)
            {
                _main.Dispose();
                return;
            }

            if (_skipsWal || _redo is null)
            {
                _heavy.Dispose();
                _main.Dispose();
                return;
            }

            CommitDurably(_heavy, _redo);
        }

        private void CommitDurably(IColumnsWriteBatch<T> heavy, ArrayBufferWriter<byte> redo)
        {
            db._gate.EnterWriteLock();
            try
            {
                long seq = db._commitSeq + 1;
                byte[] record = new byte[sizeof(long) + redo.WrittenCount];
                BinaryPrimitives.WriteInt64BigEndian(record, seq);
                redo.WrittenSpan.CopyTo(record.AsSpan(sizeof(long)));
                _main.GetColumnBatch(db._metadata).PutSpan(RedoKey, record);
                _main.Dispose();
                db._main.SyncWal();

                heavy.GetColumnBatch(db._metadata).PutSpan(CommitSeqKey, EncodeSeq(seq));
                heavy.Dispose();
                db._heavy.SyncWal();
                db._commitSeq = seq;
            }
            finally
            {
                db._gate.ExitWriteLock();
            }
        }

        /// <param name="column">The column's index when it is a heavy one, which the redo log records; otherwise -1.</param>
        private sealed class ColumnBatch(SplitWriteBatch owner, IWriteBatch inner, int column) : IWriteBatch
        {
            public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
            {
                owner.Record(column, value is null ? OpDelete : OpPut, key, value, flags);
                inner.Set(key, value, flags);
            }

            public void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None)
            {
                owner.Record(column, OpPut, key, value, flags);
                inner.PutSpan(key, value, flags);
            }

            public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None)
            {
                owner.Record(column, OpMerge, key, value, flags);
                inner.Merge(key, value, flags);
            }

            public void Clear() => owner.Clear();

            public void Dispose() => owner.Dispose();
        }
    }
}
