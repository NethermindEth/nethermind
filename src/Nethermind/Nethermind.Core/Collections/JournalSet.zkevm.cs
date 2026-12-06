// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Nethermind.Core.Collections;

/// <remarks>Items are kept in an <see cref="OptimizedHashSet{T}"/>, so the comparer must be the item's own equality.</remarks>
public sealed partial class JournalSet<T>(EqualityComparer<T> equalityComparer) where T : notnull, IEquatable<T>
{
    private readonly OptimizedHashSet<T> _set = [with(GenericEqualityComparer.GetOptimized(equalityComparer))];

    public int Count => _set.Count;

    public bool Contains(in T item) => _set.Contains(item);

    public bool Add(in T item)
    {
        if (_set.Add(item))
        {
            GuestList<T>.Add(_items, in item);
            return true;
        }

        return false;
    }

    // The set's own Clear already zeroes only the buckets in use while it is sparse.
    private partial void ClearItems()
    {
        _set.Clear();
        GuestList<T>.Reset(_items);
    }

    private partial void Truncate(int count)
    {
        foreach (T item in CollectionsMarshal.AsSpan(_items)[count..])
        {
            _set.Remove(item);
        }

        GuestList<T>.Truncate(_items, count);
    }
}
