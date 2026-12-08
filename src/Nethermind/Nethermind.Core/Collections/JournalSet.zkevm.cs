// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;

namespace Nethermind.Core.Collections;

public sealed partial class JournalSet<T> where T : notnull, IEquatable<T>
{
    // The set's own Clear already zeroes only the buckets in use while it is sparse.
    private partial void ClearItems()
    {
        _set.Clear();
        GuestList<T>.Reset(_items);
    }

    private partial void Truncate(int count) => GuestList<T>.Truncate(_items, count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial void AddItem(in T item) => GuestList<T>.Add(_items, in item);
}
