// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nethermind.Core.Collections;

/// <remarks>
/// The set is an open-addressing table over the item list: a slot holds the list position of an item plus one, or zero
/// when empty, so an added item is written once, to the list, and the table takes a single int. Items leave only from
/// the end of the list, newest first, and emptying the slot of the newest item leaves the table exactly as it was
/// before that item was added, so linear probing needs no tombstones. Growing reinserts in list order, which keeps
/// that true.
/// </remarks>
public sealed partial class JournalSet<T> where T : notnull, IEquatable<T>
{
    private const int MinSlotsLog2 = 4;

    // Null for a value type compared by its own equality, whose methods the JIT then calls directly.
    private readonly IEqualityComparer<T>? _comparer;
    // Never more than half full, so every probe reaches an empty slot.
    private int[] _slots = [];
    // 32 minus the log2 of the slot count: the home slot is the top bits of the scrambled hash.
    private int _slotShift;

    public JournalSet(EqualityComparer<T> equalityComparer)
    {
        IEqualityComparer<T>? comparer = GenericEqualityComparer.GetOptimized(equalityComparer);
        _comparer = typeof(T).IsValueType ? comparer : comparer ?? EqualityComparer<T>.Default;
    }

    public int Count => _items.Count;

    public bool Contains(in T item) => _slots.Length != 0 && _slots[FindSlot(in item, Items)] != 0;

    public bool Add(in T item)
    {
        if (_items.Count >= _slots.Length >> 1) Grow();

        ReadOnlySpan<T> items = Items;
        ref int slot = ref _slots[FindSlot(in item, items)];
        if (slot != 0) return false;

        slot = items.Length + 1;
        _items.Add(item);
        return true;
    }

    private partial void ClearItems()
    {
        if (_items.Count <= _slots.Length / CollectionExtensions.SparseClearCapacityDivisor)
        {
            Truncate(0);
            return;
        }

        Array.Clear(_slots);
        _items.Clear();
    }

    private partial void Truncate(int count)
    {
        ReadOnlySpan<T> items = Items;
        int[] slots = _slots;
        int mask = slots.Length - 1;
        for (int position = items.Length - 1; position >= count; position--)
        {
            int slot = HomeSlot(in items[position]);
            while (slots[slot] != position + 1) slot = (slot + 1) & mask;
            slots[slot] = 0;
        }

        CollectionsMarshal.SetCount(_items, count);
    }

    /// <summary>Returns the slot holding <paramref name="item"/>, or the empty slot that ends its probe.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindSlot(in T item, ReadOnlySpan<T> items)
    {
        int[] slots = _slots;
        int mask = slots.Length - 1;
        int slot = HomeSlot(in item);
        while (true)
        {
            int position = slots[slot];
            if (position == 0 || AreEqual(in items[position - 1], in item)) return slot;
            slot = (slot + 1) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int HomeSlot(in T item)
    {
        int hash = typeof(T).IsValueType && _comparer is null
            ? EqualityComparer<T>.Default.GetHashCode(item)
            : _comparer!.GetHashCode(item);
        // Fibonacci hashing spreads hashes that differ only in their high bits or form a run of small numbers.
        return (int)(((uint)hash * 0x9E3779B9u) >> _slotShift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool AreEqual(in T x, in T y) =>
        typeof(T).IsValueType && _comparer is null
            ? EqualityComparer<T>.Default.Equals(x, y)
            : _comparer!.Equals(x, y);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow()
    {
        int log2 = Math.Max(MinSlotsLog2, BitOperations.Log2((uint)_slots.Length) + 1);
        int[] slots = new int[1 << log2];
        _slots = slots;
        _slotShift = 32 - log2;
        int mask = slots.Length - 1;
        ReadOnlySpan<T> items = Items;
        for (int position = 0; position < items.Length; position++)
        {
            int slot = HomeSlot(in items[position]);
            while (slots[slot] != 0) slot = (slot + 1) & mask;
            slots[slot] = position + 1;
        }
    }
}
