// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using static Nethermind.Evm.State.IWorldStateScopeProvider;

namespace Nethermind.Consensus.Producers;

/// <summary>The write batch a candidate would apply to its parent during the final state commit.</summary>
internal sealed class PayloadStateChanges : IWorldStateWriteBatch
{
    private readonly Dictionary<AddressAsKey, Account?> _accounts = [];
    private readonly Dictionary<AddressAsKey, SlotWrites> _storage = [];

    // Each contract gets its own batch before the world's parallel storage flush starts.
    private sealed class SlotWrites(int estimate) : IStorageWriteBatch
    {
        internal readonly Dictionary<UInt256, UInt256> Slots = [with(estimate)];
        internal bool Cleared;

        public void Set(in UInt256 index, in UInt256 value) => Slots[index] = value;
        public void Clear()
        {
            Slots.Clear();
            Cleared = true;
        }
        public void Dispose() { }
    }

    public event EventHandler<AccountUpdated>? OnAccountUpdated;
    public void Set(Address key, Account? account) => _accounts[key] = account;

    public IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries)
    {
        SlotWrites storage = new(estimatedEntries);
        _storage.Add(key, storage);
        return storage;
    }

    public void Dispose() { }

    internal PayloadStatePrefetch? GetPrefetchKeys(Hash256 parentRoot)
    {
        // A block can retain many more keys than are worth copying for an advisory read. Skip that handoff.
        const int maxKeys = 16_384;
        int accountCount = _accounts.Count;
        if (accountCount + (long)_storage.Count > maxKeys) return null;
        int slotCount = 0;
        foreach ((AddressAsKey address, SlotWrites storage) in _storage)
        {
            if (!_accounts.ContainsKey(address)) accountCount++;
            if (storage.Slots.Count > maxKeys - slotCount - accountCount) return null;
            slotCount += storage.Slots.Count;
        }
        if (accountCount + slotCount == 0) return null;

        Address[] accounts = new Address[accountCount];
        StorageCell[] slots = new StorageCell[slotCount];
        int accountIndex = 0;
        int slotIndex = 0;
        foreach (AddressAsKey key in _accounts.Keys) accounts[accountIndex++] = key.Value;
        foreach ((AddressAsKey address, SlotWrites storage) in _storage)
        {
            if (!_accounts.ContainsKey(address)) accounts[accountIndex++] = address.Value;
            foreach (UInt256 index in storage.Slots.Keys) slots[slotIndex++] = new StorageCell(address.Value, in index);
        }
        return new(parentRoot, accounts, slots);
    }

    // Reversing a clear of pre-existing storage would require the parent's untouched slots too.
    // A direct storage-root replacement also changes the tree a backend must open on its next write.
    public bool CanApplyIncrementally(IScope parent)
    {
        foreach ((AddressAsKey address, SlotWrites storage) in _storage)
            if (storage.Cleared && parent.Get(address)?.HasStorage == true) return false;
        foreach ((AddressAsKey address, Account? account) in _accounts)
            if ((account?.StorageRoot ?? Keccak.EmptyTreeHash) != (parent.Get(address)?.StorageRoot ?? Keccak.EmptyTreeHash))
                return false;
        return true;
    }

    /// <summary>Moves <paramref name="target"/> from the previous candidate to this one. A null predecessor starts at the parent.</summary>
    public void Apply(IScope target, IScope parent, PayloadStateChanges? previous)
    {
        using (IWorldStateWriteBatch batch = target.StartWriteBatch(_accounts.Count))
        {
            foreach ((AddressAsKey address, SlotWrites slots) in _storage)
            {
                SlotWrites? oldSlots = null;
                previous?._storage.TryGetValue(address, out oldSlots);
                ApplyStorage(batch, parent, address, slots, oldSlots);
            }

            if (previous is not null)
            {
                foreach ((AddressAsKey address, SlotWrites oldSlots) in previous._storage)
                    if (!_storage.ContainsKey(address)) ApplyStorage(batch, parent, address, null, oldSlots);

                foreach ((AddressAsKey address, Account? oldAccount) in previous._accounts)
                    if (!_accounts.ContainsKey(address)) ApplyAccount(batch, target, address, parent.Get(address), oldAccount);
            }

            foreach ((AddressAsKey address, Account? account) in _accounts)
            {
                if (previous is null)
                    batch.Set(address, account);
                else
                    ApplyAccount(batch, target, address, account,
                        previous._accounts.TryGetValue(address, out Account? oldAccount) ? oldAccount : parent.Get(address));
            }
        }

        // The world state normally receives these when a storage batch updates the account's storage root.
        // A reused tree has the right root even when all this candidate's slot writes matched the last one.
        if (OnAccountUpdated is { } updated)
        {
            OnAccountUpdated = null;
            foreach (AddressAsKey address in _storage.Keys)
                if (target.Get(address) is { } account) updated(target, new AccountUpdated(address, account));
        }
    }

    private static void ApplyAccount(IWorldStateWriteBatch batch, IScope target, Address address, Account? next, Account? previous)
    {
        if (next == previous) return;
        // Account writes from the execution world carry the parent's storage root. The retained tree already holds
        // the previous candidate's slots; the backend replaces this root again for a contract with changed slots.
        if (next is not null && target.Get(address) is { } current && next.StorageRoot != current.StorageRoot)
            next = next.WithChangedStorageRoot(current.StorageRoot);
        batch.Set(address, next);
    }

    private static void ApplyStorage(IWorldStateWriteBatch batch, IScope parent, Address address, SlotWrites? next, SlotWrites? previous)
    {
        IStorageWriteBatch? writer = null;
        int estimate = next?.Slots.Count ?? 0;
        try
        {
            if (next is { Cleared: true } && previous is null)
            {
                writer = batch.CreateStorageWriteBatch(address, estimate);
                writer.Clear();
            }
            if (next is not null)
                foreach ((UInt256 index, UInt256 value) in next.Slots)
                    if (previous is null || !previous.Slots.TryGetValue(index, out UInt256 old) || old != value)
                        (writer ??= batch.CreateStorageWriteBatch(address, estimate)).Set(in index, in value);

            if (previous is not null)
            {
                IStorageTree? parentTree = null;
                foreach (UInt256 index in previous.Slots.Keys)
                {
                    if (next?.Slots.ContainsKey(index) == true) continue;
                    (parentTree ??= parent.CreateStorageTree(address)).Get(in index, out UInt256 value);
                    (writer ??= batch.CreateStorageWriteBatch(address, estimate)).Set(in index, in value);
                }
            }
        }
        finally
        {
            writer?.Dispose();
        }
    }
}
