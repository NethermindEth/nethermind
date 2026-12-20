// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.State;

public sealed partial class GuestWorldState : IGuestSlotStore, IGuestBlockReadTracker
{
    int IGuestSlotStore.ReadForStore(in StorageCell storageCell, out UInt256 current, out UInt256 original)
    {
        int index = SlotOf(in storageCell);
        ref SlotEntry slot = ref _slots[index];
        slot.RoundTick = _accessTick;
        current = ReadSlot(index);
        original = slot.TxStamp == _txId ? slot.TxOriginal : current;
        return index;
    }

    bool IGuestBlockReadTracker.MarkBlockRead(in StorageCell storageCell)
    {
        int index = SlotOf(in storageCell);
        ref SlotEntry slot = ref _slots[index];
        if (slot.BlockReadLogged) return false;
        slot.BlockReadLogged = true;
        return true;
    }

    bool IGuestBlockReadTracker.ReadMarkingBlockRead(in StorageCell storageCell, out UInt256 value)
    {
        int index = SlotOf(in storageCell);
        value = ReadSlotInRound(index);
        ref SlotEntry slot = ref _slots[index];
        if (slot.BlockReadLogged) return false;
        slot.BlockReadLogged = true;
        return true;
    }

    void IGuestSlotStore.WriteAt(int slot, in StorageCell storageCell, in UInt256 current, in UInt256 newValue) => SetSlot(slot, in newValue, in current);

    void IGuestSlotStore.ReadTransient(Address address, in UInt256 index, out UInt256 value)
    {
        if (_transientCount != 0 && _transientIndex.TryGetValue(new StorageCell(address, in index), out int entry))
        {
            value = _transients[entry].Value;
            return;
        }

        value = default;
    }
}
