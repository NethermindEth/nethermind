// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.State;

public sealed partial class WorldState
{
    internal int PendingStorageRootCount => _persistentStorageProvider.PendingStorageRootCount;

    internal int EstimatePendingStorageWrites(AddressAsKey address) => _persistentStorageProvider.EstimatePendingWrites(address);

    internal bool MayHaveHadStorageBeforeBlock(Address address) => _persistentStorageProvider.MayHaveHadStorageBeforeBlock(address);

    internal int CountMatchingStorageWrites(Address address, ReadOnlySpan<KeyValuePair<UInt256, UInt256>> slots, long limit) =>
        _persistentStorageProvider.CountMatchingWrites(address, slots, limit);

    internal sealed record PreExecutionChanges(List<KeyValuePair<AddressAsKey, Account?>> Accounts, List<(SlotWrite Write, bool IsBlind)> Slots)
    {
        public void Apply(WorldState state)
        {
            foreach ((AddressAsKey address, Account? account) in Accounts)
            {
                state._stateProvider.GetPureRead(address.Value);
                state._stateProvider.SetState(address.Value, account);
            }
            foreach (ref readonly (SlotWrite Write, bool IsBlind) slot in CollectionsMarshal.AsSpan(Slots))
            {
                // EIP-2935 can overwrite an unread slot. Seeding zero as its original would elide a deletion.
                if (slot.IsBlind)
                    state.Set(in slot.Write.Cell, in slot.Write.Value);
                else
                    state._persistentStorageProvider.ReplayWrite(in slot.Write);
            }
        }
    }

    internal PreExecutionChanges? CapturePreExecutionChanges(int maxEntries)
    {
        List<KeyValuePair<AddressAsKey, Account?>>? accounts = _stateProvider.CopyPreExecutionChanges(maxEntries);
        if (accounts is null) return null;
        List<(SlotWrite Write, bool IsBlind)>? slots = _persistentStorageProvider.CopyPreExecutionChanges(maxEntries - accounts.Count);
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
                state._persistentStorageProvider.ReplayWrite(in slot);
        }
    }

    internal readonly struct AccountWrite(Address address, Account? account, ChangeType type)
    {
        public readonly Address Address = address;
        public readonly Account? Account = account;
        public readonly ChangeType Type = type;
    }

    internal readonly struct SlotWrite(in StorageCell cell, in UInt256 value, in UInt256 original)
    {
        public readonly StorageCell Cell = cell;
        public readonly UInt256 Value = value;
        public readonly UInt256 Original = original;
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

        SlotWrite[]? slotWrites = _persistentStorageProvider.CopyTransactionChanges(before.StorageSnapshot.PersistentStorageSnapshot);
        return slotWrites is null ? null : new(_stateProvider.CopyTransactionChanges(before.StateSnapshot), slotWrites);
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
    internal int PendingStorageRootCount => _toUpdateRoots.Count;

    internal int EstimatePendingWrites(AddressAsKey address) =>
        _storages.TryGetValue(address, out PerContractState? storage) ? storage.EstimatedChanges : 0;

    internal bool MayHaveHadStorageBeforeBlock(Address address) =>
        !_storages.TryGetValue(address, out PerContractState? storage) || storage.HadStorageBeforeBlock != false;

    internal int CountMatchingWrites(Address address, ReadOnlySpan<KeyValuePair<UInt256, UInt256>> slots, long limit) =>
        _storages.TryGetValue(address, out PerContractState? storage) ? storage.CountMatchingWrites(slots, limit) : 0;

    internal List<(WorldState.SlotWrite Write, bool IsBlind)>? CopyPreExecutionChanges(int maxEntries)
    {
        List<(WorldState.SlotWrite, bool)> slots = [];
        foreach ((AddressAsKey _, PerContractState state) in _storages)
        {
            if (state.WasCleared || !state.CopyPreExecutionChanges(slots, maxEntries)) return null;
        }
        return slots;
    }

    private sealed partial class PerContractState
    {
        internal int CountMatchingWrites(ReadOnlySpan<KeyValuePair<UInt256, UInt256>> slots, long limit)
        {
            int matches = 0;
            foreach ((UInt256 index, UInt256 value) in slots)
            {
                ref StorageChangeTrace trace = ref BlockChange.GetValueRefOrNullRef(in index);
                if (!Unsafe.IsNullRef(ref trace) && trace.IsPendingWrite && trace.After == value && ++matches >= limit)
                    break;
            }
            return matches;
        }

        internal bool CopyPreExecutionChanges(List<(WorldState.SlotWrite, bool)> slots, int maxEntries)
        {
            if (BlockChange.Count > maxEntries - slots.Count) return false;
            foreach ((StorageSlotKey key, StorageChangeTrace trace) in BlockChange)
            {
                if (trace.IsPendingWrite)
                    slots.Add((new(new StorageCell(Address, in key.Index), trace.After, trace.Before), trace.IsInitialValue));
            }
            return true;
        }

        internal void SeedOriginal(in WorldState.SlotWrite slot)
        {
            EnsureStorageTree();
            ref StorageChangeTrace trace = ref BlockChange.GetValueRefOrAddDefault(in slot.Cell.Index, out bool exists);
            if (!exists) trace.Set(slot.Original, slot.Original, isInitialValue: false);
            if (trace.CapturedRound != Provider._originalsRound)
            {
                // Pre-execution may already have committed a new value into this round.
                Provider.CaptureOriginalValue(in slot.Cell, trace.After);
                trace.SetCapturedRound(Provider._originalsRound);
            }
        }
    }

    internal bool CanReplayWrites => _storageClearJournal.Count == 0 && _destroyedThisRound.Count == 0;

    internal void ReplayWrite(in WorldState.SlotWrite slot)
    {
        GetOrCreateStorage(slot.Cell.Address).SeedOriginal(in slot);
        Set(in slot.Cell, in slot.Value);
    }

    internal WorldState.SlotWrite[]? CopyTransactionChanges(int before)
    {
        ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes)[(before + 1)..];
        if (changes.IsEmpty) return [];
        WorldState.SlotWrite[] writes = new WorldState.SlotWrite[changes.Length];
        for (int i = 0; i < changes.Length; i++)
        {
            ref readonly Change change = ref changes[i];
            if (!TryGetRoundOriginal(in change.StorageCell, out UInt256 original)) return null;
            writes[i] = new(in change.StorageCell, in change.Value, in original);
        }
        return writes;
    }
}
