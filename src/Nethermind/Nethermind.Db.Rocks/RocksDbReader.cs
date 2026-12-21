// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.RocksDbBindings;

namespace Nethermind.Db.Rocks;

/// <summary>
/// Used by `DbOnTheRocks`, `ColumnDb` and `RocksDbSnapshot` to ensure all the methods of
/// `ISortedKeyValueStore` are implemented for the three classes. The three classes are expected
/// to create their relevant read options and create this class then call this class instead of
/// implementing `ISortedKeyValueStore` implementation themselves.
/// This tends to call `DbOnTheRocks` back though.
/// </summary>
/// <remarks>
/// Constructor that accepts pre-created <see cref="ReadOptions"/> instead of a factory.
/// Used by <see cref="ColumnsDb{T}.ColumnDbSnapshot"/> to share a single pair of ReadOptions
/// across all column readers, avoiding per-reader native handle allocation and finalizer pressure.
/// </remarks>
public class RocksDbReader(DbOnTheRocks mainDb,
    ReadOptions options,
    ReadOptions hintCacheMissOptions,
    Func<ReadOptions> readOptionsFactory,
    DisposableLazy<DbOnTheRocks.IteratorManager>? iteratorManager = null,
    IColumnFamilyHandle? columnFamily = null) : ISortedKeyValueStore, IReadPrefetcher, IDisposable
{
    private readonly DbOnTheRocks _mainDb = mainDb;
    private readonly Func<ReadOptions> _readOptionsFactory = readOptionsFactory;
    private readonly DisposableLazy<DbOnTheRocks.IteratorManager>? _iteratorManager = iteratorManager;
    private readonly IColumnFamilyHandle? _columnFamily = columnFamily;

    private readonly ReadOptions _options = options;
    private readonly ReadOptions _hintCacheMissOptions = hintCacheMissOptions;
    private readonly bool _ownsReadOptions;
    private int _disposed;

    internal DisposableLazy<DbOnTheRocks.IteratorManager>? IteratorManager => _iteratorManager;

    internal InFlightOperations? Reads { get; init; }

    public RocksDbReader(DbOnTheRocks mainDb,
        Func<ReadOptions> readOptionsFactory,
        DisposableLazy<DbOnTheRocks.IteratorManager>? iteratorManager = null,
        IColumnFamilyHandle? columnFamily = null)
        : this(mainDb, readOptionsFactory(), readOptionsFactory(), readOptionsFactory, iteratorManager, columnFamily)
    {
        _ownsReadOptions = true;
        _hintCacheMissOptions.SetFillCache(false);
    }

    public virtual void Dispose()
    {
        if (!_ownsReadOptions || Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _options.Dispose();
        _hintCacheMissOptions.Dispose();
    }

    [ThreadStatic]
    private static int _readsOnThread;

    internal bool DrainReads() => Reads is not { } reads || DrainReads(reads, _mainDb.PinnedSliceDrainTimeout);

    internal void ReleaseAfterReads(Action release) => _mainDb.ReleaseSnapshotAfterReads(Reads!, release);

    internal static bool DrainReads(InFlightOperations reads, TimeSpan timeout)
    {
        reads.Close();
        return _readsOnThread == 0 ? reads.WaitForAll(timeout) : reads.Count == 0;
    }

    private InFlightOperations? BeginRead()
    {
        InFlightOperations? reads = Reads;
        if (reads is null) return null;
        ObjectDisposedException.ThrowIf(!reads.TryBegin(), this);
        _readsOnThread++;
        return reads;
    }

    private static void EndRead(InFlightOperations? reads)
    {
        if (reads is null) return;
        _readsOnThread--;
        reads.End();
    }

    public byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
    {
        InFlightOperations? reads = BeginRead();
        try
        {
            if ((flags & ReadFlags.HintReadAhead) != 0 && _iteratorManager is not null)
            {
                byte[]? result = _mainDb.GetWithIterator(key, _iteratorManager.Value, flags, out bool success);
                if (success)
                {
                    return result;
                }
            }

            ReadOptions readOptions = ((flags & ReadFlags.HintCacheMiss) != 0 ? _hintCacheMissOptions : _options);
            return _mainDb.Get(key, _columnFamily, readOptions);
        }
        finally
        {
            EndRead(reads);
        }
    }

    public int Get(scoped ReadOnlySpan<byte> key, Span<byte> output, ReadFlags flags = ReadFlags.None)
    {
        InFlightOperations? reads = BeginRead();
        try
        {
            ReadOptions readOptions = ((flags & ReadFlags.HintCacheMiss) != 0 ? _hintCacheMissOptions : _options);
            return _mainDb.GetCStyleWithColumnFamily(key, output, _columnFamily, readOptions);
        }
        finally
        {
            EndRead(reads);
        }
    }

    public Span<byte> GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
    {
        InFlightOperations? reads = BeginRead();
        try
        {
            ReadOptions readOptions = ((flags & ReadFlags.HintCacheMiss) != 0 ? _hintCacheMissOptions : _options);
            return _mainDb.GetSpanWithColumnFamily(key, _columnFamily, readOptions);
        }
        finally
        {
            EndRead(reads);
        }
    }

    public bool TryGet<TArg>(scoped ReadOnlySpan<byte> key, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        InFlightOperations? reads = BeginRead();
        try
        {
            if ((flags & ReadFlags.HintReadAhead) != 0 && _iteratorManager is not null
                && _mainDb.TryGetWithIterator(key, _iteratorManager.Value, flags, action, arg, out bool found))
            {
                return found;
            }

            ReadOptions readOptions = ((flags & ReadFlags.HintCacheMiss) != 0 ? _hintCacheMissOptions : _options);
            return _mainDb.TryGetPinnedWithColumnFamily(key, _columnFamily, readOptions, action, arg);
        }
        finally
        {
            EndRead(reads);
        }
    }

    public void DangerousReleaseMemory(in ReadOnlySpan<byte> span) => _mainDb.DangerousReleaseMemory(span);

    public void Prefetch(ReadOnlySpan<byte> keys, int keyLength) => _mainDb.Prefetch(keys, keyLength, _columnFamily, _options);

    public bool IsCached(ReadOnlySpan<byte> key) => _mainDb.IsCached(key, _columnFamily);

    public bool KeyExists(ReadOnlySpan<byte> key) => _mainDb.KeyExistsWithColumn(key, _columnFamily);


    public byte[]? FirstKey
    {
        get
        {
            InFlightOperations? reads = BeginRead();
            try
            {
                using Iterator iterator = _mainDb.CreateIterator(_options, _columnFamily);
                iterator.SeekToFirst();
                return iterator.Valid() ? iterator.GetKeySpan().ToArray() : null;
            }
            finally
            {
                EndRead(reads);
            }
        }
    }

    public byte[]? LastKey
    {
        get
        {
            InFlightOperations? reads = BeginRead();
            try
            {
                using Iterator iterator = _mainDb.CreateIterator(_options, _columnFamily);
                iterator.SeekToLast();
                return iterator.Valid() ? iterator.GetKeySpan().ToArray() : null;
            }
            finally
            {
                EndRead(reads);
            }
        }
    }

    internal bool TryGetCeilingInSnapshot(
        scoped ReadOnlySpan<byte> lowerBoundInclusive, scoped ReadOnlySpan<byte> upperBoundExclusive,
        Span<byte> keyBuffer, out int keyLength, Span<byte> valueBuffer, out int valueLength)
    {
        _mainDb.ThrowIfDisposing();
        keyLength = valueLength = 0;
        InFlightOperations? reads = BeginRead();
        try
        {
            using ReadOptions readOptions = _readOptionsFactory();
            if (_mainDb.CrossesPrefixBucket(lowerBoundInclusive, upperBoundExclusive)) readOptions.SetTotalOrderSeek(true);
            readOptions.SetIterateBounds(lowerBoundInclusive, upperBoundExclusive);
            using Iterator iterator = _mainDb.CreateIterator(readOptions, _columnFamily);
            iterator.SeekToFirst();
            if (!iterator.Valid())
            {
                iterator.ThrowIfError();
                return false;
            }

            ReadOnlySpan<byte> key = iterator.GetKeySpan();
            ReadOnlySpan<byte> value = iterator.GetValueSpan();
            keyLength = key.Length;
            valueLength = value.Length;
            key.TryCopyTo(keyBuffer);
            value.TryCopyTo(valueBuffer);
            return true;
        }
        finally
        {
            EndRead(reads);
        }
    }

    public ISortedView GetViewBetween(ReadOnlySpan<byte> firstKey, ReadOnlySpan<byte> lastKey, ReadFlags flags = ReadFlags.None)
    {
        ReadOptions readOptions = _readOptionsFactory();
        if ((flags & ReadFlags.HintCacheMiss) != 0) readOptions.SetFillCache(false);
        if ((flags & ReadFlags.HintReadAhead) != 0) readOptions.SetReadaheadSize(_mainDb.ReadAheadSize);
        bool totalOrder = _mainDb.CrossesPrefixBucket(firstKey, lastKey);
        if (totalOrder) readOptions.SetTotalOrderSeek(true);
        readOptions.SetIterateBounds(firstKey, lastKey);

        Iterator iterator = _mainDb.CreateIterator(readOptions, _columnFamily);
        return (flags & ReadFlags.HintRepeatedReads) != 0
            ? new RebindableRocksdbSortedView(iterator, readOptions, _mainDb, firstKey.Length, lastKey.Length, totalOrder)
            : new RocksdbSortedView(iterator, readOptions);
    }

    /// <inheritdoc/>
    /// <remarks>One RocksDB multi-range scan: preparing it reads the data blocks of every range together.</remarks>
    public IMultiRangeView GetMultiRangeView(IReadOnlyList<KeyRange> ranges, ReadFlags flags = ReadFlags.None)
    {
        ReadOptions readOptions = _readOptionsFactory();
        if ((flags & ReadFlags.HintCacheMiss) != 0) readOptions.SetFillCache(false);
        readOptions.SetTotalOrderSeek(true);
        try
        {
            return new MultiScanRangeView(_mainDb.CreateMultiScanIterator(readOptions, ranges, (flags & ReadFlags.HintAsyncIo) != 0, _columnFamily), readOptions, ranges);
        }
        catch
        {
            readOptions.Dispose();
            throw;
        }
    }
}
