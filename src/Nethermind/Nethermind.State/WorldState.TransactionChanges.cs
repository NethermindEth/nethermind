// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.State;

public sealed partial class WorldState
{
    internal sealed record PreExecutionChanges(List<KeyValuePair<AddressAsKey, Account?>> Accounts, List<SlotWrite> Slots)
    {
        public void Apply(WorldState state)
        {
            foreach ((AddressAsKey address, Account? account) in Accounts)
            {
                state._stateProvider.GetPureRead(address.Value);
                state._stateProvider.SetState(address.Value, account);
            }
            foreach (ref readonly SlotWrite slot in CollectionsMarshal.AsSpan(Slots))
            {
                state.Get(in slot.Cell, out _);
                state.Set(in slot.Cell, in slot.Value);
            }
        }
    }

    internal PreExecutionChanges? CapturePreExecutionChanges(int maxEntries)
    {
        List<KeyValuePair<AddressAsKey, Account?>>? accounts = _stateProvider.CopyPreExecutionChanges(maxEntries);
        if (accounts is null) return null;
        List<SlotWrite>? slots = _persistentStorageProvider.CopyPreExecutionChanges(maxEntries - accounts.Count);
        return slots is null ? null : new(accounts, slots);
    }

    /// <summary>Detached journal entries for one executed transaction on an identical prefix.</summary>
    internal sealed record TransactionChanges(AccountWrite[] Accounts, SlotWrite[] Slots)
    {
        public void Apply(WorldState state)
        {
            state.TakeSnapshot(newTransactionStart: true);
            state._stateProvider.ApplyTransactionChanges(Accounts);
            foreach (ref readonly SlotWrite slot in Slots.AsSpan())
            {
                // SSTORE reads the slot first, capturing its block-start value for future EIP-2200 originals.
                state.Get(in slot.Cell, out _);
                state.Set(in slot.Cell, in slot.Value);
            }
        }
    }

    internal readonly struct AccountWrite(Address address, Account? account, ChangeType type)
    {
        public readonly Address Address = address;
        public readonly Account? Account = account;
        public readonly ChangeType Type = type;
    }

    internal readonly struct SlotWrite(in StorageCell cell, in UInt256 value)
    {
        public readonly StorageCell Cell = cell;
        public readonly UInt256 Value = value;
    }

    internal TransactionChanges? CaptureTransactionChanges(in Snapshot before, int remainingEntries)
    {
        // Freeze any account the provider can still update in place before sharing it with another build.
        Snapshot after = TakeSnapshot();
        int accounts = after.StateSnapshot - before.StateSnapshot;
        int slots = after.StorageSnapshot.PersistentStorageSnapshot - before.StorageSnapshot.PersistentStorageSnapshot;
        if (accounts < 0 || slots < 0 || (long)accounts + slots > remainingEntries
            || after.StorageSnapshot.TransientStorageSnapshot != Snapshot.EmptyPosition
            || _stateProvider.HasStagedCode || !_persistentStorageProvider.CanReplayWrites)
            return null;

        return new(_stateProvider.CopyTransactionChanges(before.StateSnapshot),
            _persistentStorageProvider.CopyTransactionChanges(before.StorageSnapshot.PersistentStorageSnapshot));
    }
}

internal partial class StateProvider
{
    internal List<KeyValuePair<AddressAsKey, Account?>>? CopyPreExecutionChanges(int maxEntries)
    {
        // System execution may stage code or remove an account and its storage. Re-execute such calls.
        if (_codeBatch is { Count: > 0 } || _removedWithStorage.Count != 0 || _blockChanges.Count > maxEntries) return null;
        List<KeyValuePair<AddressAsKey, Account?>> changes = [];
        foreach ((AddressAsKey address, ChangeTrace trace) in _blockChanges)
            if (trace.Before != trace.After) changes.Add(new(address, trace.After));
        return changes;
    }

    internal bool HasStagedCode => _codeInsertJournal.Count != 0;

    internal WorldState.AccountWrite[] CopyTransactionChanges(int before)
    {
        ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes)[(before + 1)..];
        if (changes.IsEmpty) return [];
        WorldState.AccountWrite[] writes = new WorldState.AccountWrite[changes.Length];
        for (int i = 0; i < changes.Length; i++)
            writes[i] = new(changes[i].Address, changes[i].Account, changes[i].ChangeType);
        return writes;
    }

    internal void ApplyTransactionChanges(ReadOnlySpan<WorldState.AccountWrite> writes)
    {
        foreach (ref readonly WorldState.AccountWrite write in writes)
        {
            // Delete distinguishes a chain starting with New from one whose first entry read a parent account.
            if (write.Type == ChangeType.JustCache)
                GetThroughCache(write.Address);
            else
                Push(write.Address, write.Account, write.Type);
        }
        _needsStateRootUpdate |= writes.Length != 0;
    }
}

internal sealed partial class PersistentStorageProvider
{
    internal List<WorldState.SlotWrite>? CopyPreExecutionChanges(int maxEntries)
    {
        List<WorldState.SlotWrite> slots = [];
        foreach ((AddressAsKey _, PerContractState state) in _storages)
        {
            if (state.WasCleared || !state.CopyPreExecutionChanges(slots, maxEntries)) return null;
        }
        return slots;
    }

    private sealed partial class PerContractState
    {
        internal bool CopyPreExecutionChanges(List<WorldState.SlotWrite> slots, int maxEntries)
        {
            if (BlockChange.Count > maxEntries - slots.Count) return false;
            foreach ((SlotKey key, StorageChangeTrace trace) in BlockChange)
                if (trace.IsPendingWrite) slots.Add(new(new StorageCell(Address, in key.Index), trace.After));
            return true;
        }
    }

    internal bool CanReplayWrites => _storageClearJournal.Count == 0 && _destroyedThisRound.Count == 0;

    internal WorldState.SlotWrite[] CopyTransactionChanges(int before)
    {
        ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes)[(before + 1)..];
        if (changes.IsEmpty) return [];
        WorldState.SlotWrite[] writes = new WorldState.SlotWrite[changes.Length];
        for (int i = 0; i < changes.Length; i++)
            writes[i] = new(in changes[i].StorageCell, in changes[i].Value);
        return writes;
    }
}
