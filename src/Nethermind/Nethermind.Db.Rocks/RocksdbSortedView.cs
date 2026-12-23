// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.RocksDbBindings;

namespace Nethermind.Db.Rocks;

internal class RocksdbSortedView(Iterator iterator, ReadOptions readOptions) : IBackwardSeekableSortedView, IReverseSortedView
{
    private readonly Iterator _iterator = iterator;
    private readonly ReadOptions _readOptions = readOptions;
    private bool _started = false;

    protected ReadOptions ReadOptions => _readOptions;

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
        return _started = IsValidOrThrow();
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
        return _iterator.Valid();
    }

    public bool MovePrevious()
    {
        if (!_started || !IsValidOrThrow()) return false;
        _iterator.Prev();
        return IsValidOrThrow();
    }

    private bool IsValidOrThrow()
    {
        if (_iterator.Valid()) return true;
        _iterator.ThrowIfError();
        return false;
    }

    public bool SeekTo(ReadOnlySpan<byte> key)
    {
        _iterator.Seek(key);
        _started = true;
        return _iterator.Valid();
    }

    public ReadOnlySpan<byte> CurrentKey => _iterator.GetKeySpan();
    public ReadOnlySpan<byte> CurrentValue => _iterator.GetValueSpan();
}
