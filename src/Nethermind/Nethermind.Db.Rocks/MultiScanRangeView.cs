// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.RocksDbBindings;

namespace Nethermind.Db.Rocks;

/// <summary>Walks the ranges of a prepared multi-range scan iterator, seeking each range's start in order.</summary>
internal sealed class MultiScanRangeView(Iterator iterator, ReadOptions readOptions, ReadOnlyMemory<KeyRange> ranges) : IMultiRangeView
{
    private int _range = -1;
    private bool _started;

    public bool MoveNextRange()
    {
        _started = false;
        return ++_range < ranges.Length;
    }

    public bool MoveNext()
    {
        if (_started)
        {
            iterator.Next();
        }
        else
        {
            iterator.Seek(ranges.Span[_range].First.Span);
            _started = true;
        }

        if (iterator.Valid()) return true;
        iterator.ThrowIfError();
        return false;
    }

    public ReadOnlySpan<byte> CurrentKey => iterator.GetKeySpan();
    public ReadOnlySpan<byte> CurrentValue => iterator.GetValueSpan();

    // The read options must outlive the iterator.
    public void Dispose()
    {
        iterator.Dispose();
        readOptions.Dispose();
    }
}
