// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.RocksDbBindings;

namespace Nethermind.Db.Rocks;

internal class RocksdbSortedView(Iterator iterator, ReadOptions readOptions, DbOnTheRocks database) : IBackwardSeekableSortedView, IReverseSortedView
{
    private readonly Iterator _iterator = iterator;
    private readonly ReadOptions _readOptions = readOptions;
    private readonly DbOnTheRocks _database = database;
    private bool _started = false;

    protected ReadOptions ReadOptions => _readOptions;

    protected DbOnTheRocks Database => _database;

    protected void Restart() => _started = false;

    // The read options own the iterate-bound buffers, so the iterator must go first.
    public void Dispose()
    {
        _iterator.Dispose();
        _readOptions.Dispose();
    }

    public bool StartBefore(ReadOnlySpan<byte> value)
    {
        if (_started)
            throw new InvalidOperationException($"{nameof(StartBefore)} can only be called before starting iteration.");

        return SeekBefore(value);
    }

    public bool SeekBefore(ReadOnlySpan<byte> key)
    {
        _iterator.SeekForPrev(key);
        return _started = _database.IsValidOrThrow(_iterator);
    }

    public bool MoveNext()
    {
        if (!_started)
        {
            _iterator.SeekToFirst();
            _started = true;
        }
        else
        {
            _iterator.Next();
        }
        return _database.IsValidOrThrow(_iterator);
    }

    public bool MovePrevious()
    {
        if (!_started || !_database.IsValidOrThrow(_iterator)) return false;
        _iterator.Prev();
        return _database.IsValidOrThrow(_iterator);
    }

    public bool SeekTo(ReadOnlySpan<byte> key)
    {
        _iterator.Seek(key);
        _started = true;
        return _database.IsValidOrThrow(_iterator);
    }

    public ReadOnlySpan<byte> CurrentKey => _iterator.GetKeySpan();
    public ReadOnlySpan<byte> CurrentValue => _iterator.GetValueSpan();
}
