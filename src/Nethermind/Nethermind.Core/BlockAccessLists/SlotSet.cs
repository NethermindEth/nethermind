// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nethermind.Core.Collections;
using Nethermind.Int256;

namespace Nethermind.Core.BlockAccessLists;

/// <summary>A set of storage slot keys, hashed as <see cref="StorageSlotKey"/> hashes them.</summary>
internal sealed class SlotSet : IReadOnlySet<UInt256>
{
    /// <summary>The keys, for callers that enumerate them without the boxed enumerator of <see cref="IEnumerable{T}"/>.</summary>
    internal OptimizedHashSet<StorageSlotKey> Slots { get; } = [];

    public int Count => Slots.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Add(in UInt256 slot) => Slots.Add(StorageSlotKey.Of(in slot));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(in UInt256 slot) => Slots.Remove(StorageSlotKey.Of(in slot));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(in UInt256 slot) => Slots.Contains(StorageSlotKey.Of(in slot));

    bool IReadOnlySet<UInt256>.Contains(UInt256 item) => Contains(in item);

    public IEnumerator<UInt256> GetEnumerator()
    {
        foreach (StorageSlotKey slot in Slots) yield return slot.Index;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool IsProperSubsetOf(IEnumerable<UInt256> other) => ToHashSet().IsProperSubsetOf(other);

    public bool IsProperSupersetOf(IEnumerable<UInt256> other) => ToHashSet().IsProperSupersetOf(other);

    public bool IsSubsetOf(IEnumerable<UInt256> other) => ToHashSet().IsSubsetOf(other);

    public bool IsSupersetOf(IEnumerable<UInt256> other) => ToHashSet().IsSupersetOf(other);

    public bool Overlaps(IEnumerable<UInt256> other) => ToHashSet().Overlaps(other);

    public bool SetEquals(IEnumerable<UInt256> other) => ToHashSet().SetEquals(other);

    private HashSet<UInt256> ToHashSet()
    {
        HashSet<UInt256> set = [with(Count)];
        foreach (StorageSlotKey slot in Slots) set.Add(slot.Index);
        return set;
    }
}
