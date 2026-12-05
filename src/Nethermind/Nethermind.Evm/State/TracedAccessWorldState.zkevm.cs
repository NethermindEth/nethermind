// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Int256;

namespace Nethermind.Evm.State;

/// <remarks>
/// SSTORE reads and writes a slot through the decorated state's slot store, recording what <see cref="Get"/> and
/// <see cref="Set(in StorageCell, in UInt256, in UInt256)"/> record. Without a slot store underneath, or in a parallel
/// slice, whose reads resolve against the slice's own changes, it reads and writes through those members instead.
/// </remarks>
public partial class TracedAccessWorldState : IGuestSlotStore
{
    // Resolved once: a type test against an interface walks the type's interfaces.
    private readonly IGuestSlotStore? _slots = parallel ? null : state as IGuestSlotStore;
    private readonly IGuestBlockReadTracker? _blockReads = parallel ? null : state as IGuestBlockReadTracker;

    /// <remarks>Transient storage is not in the block access list, so the read records nothing.</remarks>
    void IGuestSlotStore.ReadTransient(Address address, in UInt256 index, out UInt256 value)
    {
        IGuestSlotStore? slots = _slots;
        if (slots is null)
            GetTransientState(new StorageCell(address, in index), out value);
        else
            slots.ReadTransient(address, in index, out value);
    }

    int IGuestSlotStore.ReadForStore(in StorageCell storageCell, out UInt256 current, out UInt256 original)
    {
        IGuestSlotStore? slots = _slots;
        if (slots is null)
        {
            Get(in storageCell, out current);
            GetOriginal(in storageCell, out original);
            return -1;
        }

        if (_generatingBlockAccessList is not null &&
            (_lastReadStorageChanges is null || !_lastReadStorageCell.Equals(storageCell)))
        {
            RecordStoreRead(in storageCell);
        }

        return slots.ReadForStore(in storageCell, out current, out original);
    }

    /// <summary>Records the read of a cell other than the last one read, as <see cref="Get"/> does outside a parallel slice.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RecordStoreRead(in StorageCell storageCell)
    {
        if (_blockReads?.MarkBlockRead(in storageCell) == false) return;

        bool covered = ReadCoverage?.TryMark(storageCell) == true;
        AccountChangesAtIndex accountChanges = _generatingBlockAccessList!.RecordReadAndGet(storageCell.Address);
        _lastReadStorageCell = storageCell;
        _lastReadStorageChanges = accountChanges;
        if (!covered) accountChanges.AddStorageReadUnchecked(in storageCell.Index);
    }

    // The block access list lists each slot's read once per block, so a slot read before in the block records nothing.
    partial void ReadThroughSlotStore(in StorageCell storageCell, ref UInt256 value, ref SlotStoreRead read)
    {
        IGuestBlockReadTracker? blockReads = _blockReads;
        if (blockReads is not null) read = blockReads.ReadMarkingBlockRead(in storageCell, out value) ? SlotStoreRead.FirstInBlock : SlotStoreRead.Repeat;
    }

    void IGuestSlotStore.WriteAt(int slot, in StorageCell storageCell, in UInt256 current, in UInt256 newValue)
    {
        if (slot < 0)
        {
            Set(in storageCell, in newValue, in current);
            return;
        }

        if (_generatingBlockAccessList is not null)
            RecordStorageWrite(_generatingBlockAccessList, in storageCell, in current, in newValue, ref BalSlotHint(slot));
        _slots!.WriteAt(slot, in storageCell, in current, in newValue);
    }

    // Per slot of the slot store, where the block access list found its record last: a contract writes its slots again
    // and again, and the hint finds the record without the slot lookup.
    private int[] _balSlotHints = [];

    private ref int BalSlotHint(int slot)
    {
        if ((uint)slot >= (uint)_balSlotHints.Length)
            Array.Resize(ref _balSlotHints, Math.Max(slot + 1, 2 * _balSlotHints.Length));
        return ref _balSlotHints[slot];
    }
}
