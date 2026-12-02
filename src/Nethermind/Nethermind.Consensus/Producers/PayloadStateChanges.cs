// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Cpu;
using Nethermind.Core.Crypto;
using Nethermind.Core.Threading;
using Nethermind.Int256;
using Nethermind.State;
using static Nethermind.Evm.State.IWorldStateScopeProvider;

namespace Nethermind.Consensus.Producers;

/// <summary>The write batch a candidate would apply to its parent during the final state commit.</summary>
internal sealed class PayloadStateChanges : IWorldStateWriteBatch
{
    private readonly Dictionary<AddressAsKey, Account?> _accounts = [];
    private readonly Dictionary<AddressAsKey, SlotWrites> _storage = [];

    private sealed class SlotWrites(int estimate) : IStorageWriteBatch
    {
        internal readonly Dictionary<UInt256, UInt256> Slots = [with(estimate)];
        internal bool Cleared;
        internal bool HadParentStorage;
        internal IStorageWriteBatch? Destination;

        public void Set(in UInt256 index, in UInt256 value)
        {
            Slots[index] = value;
            Destination?.Set(in index, in value);
        }
        public void Clear()
        {
            Slots.Clear();
            Cleared = true;
            Destination?.Clear();
        }

        public void Dispose()
        {
            IStorageWriteBatch? destination = Destination;
            Destination = null;
            destination?.Dispose();
        }
    }

    public event EventHandler<AccountUpdated>? OnAccountUpdated;
    public void Set(Address key, Account? account) => _accounts[key] = account;

    public IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries) => AddStorage(key, estimatedEntries);

    private SlotWrites AddStorage(Address key, int estimatedEntries)
    {
        SlotWrites storage = new(estimatedEntries);
        _storage.Add(key, storage);
        return storage;
    }

    public void Dispose() { }

    /// <summary>Records a fresh candidate's changes as the underlying batch builds its trie.</summary>
    internal IWorldStateWriteBatch WriteThrough(IScope parent, IWorldStateWriteBatch destination) => new FirstBatch(this, parent, destination);

    internal bool CanRetainFreshTrie { get; private set; } = true;

    private sealed class FirstBatch(PayloadStateChanges changes, IScope parent, IWorldStateWriteBatch destination) : IWorldStateWriteBatch
    {
        public event EventHandler<AccountUpdated> OnAccountUpdated
        {
            add => destination.OnAccountUpdated += value;
            remove => destination.OnAccountUpdated -= value;
        }

        public void Set(Address key, Account? account)
        {
            if (changes.CanRetainFreshTrie && (account?.StorageRoot ?? Keccak.EmptyTreeHash) != (parent.Get(key)?.StorageRoot ?? Keccak.EmptyTreeHash))
                changes.CanRetainFreshTrie = false;
            changes.Set(key, account);
            destination.Set(key, account);
        }

        public IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries)
        {
            SlotWrites slots = changes.AddStorage(key, estimatedEntries);
            slots.HadParentStorage = parent.Get(key)?.HasStorage == true;
            slots.Destination = destination.CreateStorageWriteBatch(key, estimatedEntries);
            return slots;
        }

        public void Dispose()
        {
            try
            {
                // All writers are opened before the workers start. Setup or worker failure can leave some unprocessed.
                List<Exception>? failures = null;
                foreach (SlotWrites slots in changes._storage.Values)
                {
                    // Clear may erase parent slots absent from this candidate's journal.
                    if (slots.Cleared && slots.HadParentStorage) changes.CanRetainFreshTrie = false;
                    if (slots.Destination is null) continue;
                    try { slots.Dispose(); }
                    catch (Exception error) { (failures ??= []).Add(error); }
                }
                if (failures is not null) throw new AggregateException(failures);
            }
            finally { destination.Dispose(); }
        }
    }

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

    internal bool PrefersFreshTrie(WorldState state)
    {
        long restoreWrites = 0;
        long droppedContractReads = 0;
        long possibleMatches = _accounts.Count;
        foreach ((AddressAsKey address, SlotWrites old) in _storage)
        {
            int pending = state.EstimatePendingStorageWrites(address);
            int reusable = Math.Min(old.Slots.Count, pending);
            possibleMatches += reusable;
            restoreWrites += old.Slots.Count - reusable;
            if (pending == 0) droppedContractReads += old.Slots.Count;
        }
        // Count a parent read and a restoring write for slots on wholly dropped contracts, and
        // credit every possible matching slot or account before choosing a fresh trie.
        if (restoreWrites + droppedContractReads > possibleMatches) return true;

        long excess = restoreWrites - _accounts.Count;
        if (excess <= 0) return false;

        foreach ((AddressAsKey address, SlotWrites old) in _storage)
        {
            excess -= state.CountMatchingStorageWrites(address, old.Slots, excess);
            if (excess <= 0) return false;
        }
        return true;
    }

    /// <summary>Moves <paramref name="target"/> from the previous candidate to this one. A null predecessor starts at the parent.</summary>
    public void Apply(IScope target, IScope parent, PayloadStateChanges? previous)
    {
        using (IWorldStateWriteBatch batch = target.StartWriteBatch(_accounts.Count))
        {
            ApplyStorage(batch, parent, previous);

            if (previous is not null)
            {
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

    private void ApplyStorage(IWorldStateWriteBatch batch, IScope parent, PayloadStateChanges? previous)
    {
        if (_storage.Count == 0 && previous?._storage.Count is null or 0) return;
        using ArrayPoolList<StorageWork> work = new(0);
        using ArrayPoolList<KeyValuePair<UInt256, UInt256>> deltas = new(0);
        try
        {
            foreach ((AddressAsKey address, SlotWrites next) in _storage)
            {
                SlotWrites? old = null;
                previous?._storage.TryGetValue(address, out old);
                Prepare(address, next, old);
            }

            if (previous is not null)
                foreach ((AddressAsKey address, SlotWrites old) in previous._storage)
                    if (!_storage.ContainsKey(address)) Prepare(address, null, old);

            if (work.Count < 3)
            {
                foreach (ref StorageWork item in work.AsSpan()) item.Apply(deltas);
                return;
            }

            work.AsSpan().Sort(static (a, b) => b.Count.CompareTo(a.Count));
            using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount);
            ParallelUnbalancedWork.For(0, work.Count, RuntimeInformation.ParallelOptionsLogicalCores, (work, deltas), static (i, state) =>
            {
                state.work.GetRef(i).Apply(state.deltas);
                return state;
            });
        }
        catch (Exception error)
        {
            // The parallel loop has joined. A failed preparation or worker can leave unopened work or unfinished batches.
            List<Exception>? failures = null;
            foreach (ref StorageWork item in work.AsSpan())
            {
                try { item.Close(); }
                catch (Exception cleanup) { (failures ??= [error]).Add(cleanup); }
            }
            if (failures is not null) throw new AggregateException(failures);
            throw;
        }

        void Prepare(Address address, SlotWrites? next, SlotWrites? old)
        {
            int offset = deltas.Count;
            if (old is not null)
            {
                if (next is not null)
                    foreach (KeyValuePair<UInt256, UInt256> slot in next.Slots)
                        if (!old.Slots.TryGetValue(slot.Key, out UInt256 value) || slot.Value != value) deltas.Add(slot);

                IStorageTree? parentTree = null;
                foreach (UInt256 index in old.Slots.Keys)
                {
                    if (next?.Slots.ContainsKey(index) == true) continue;
                    (parentTree ??= parent.CreateStorageTree(address)).Get(in index, out UInt256 value);
                    deltas.Add(new(index, value));
                }
            }

            SlotWrites? all = old is null ? next : null;
            int count = all?.Slots.Count ?? deltas.Count - offset;
            if (count == 0 && all is not { Cleared: true }) return;

            // Opening trees and clearing flat storage touch scope-wide state. Only Set and Dispose run on workers.
            work.Add(new StorageWork(all, offset, count));
            ref StorageWork item = ref work.GetRef(work.Count - 1);
            item.Writer = batch.CreateStorageWriteBatch(address, count);
            if (all is { Cleared: true }) item.Writer.Clear();
        }
    }

    private struct StorageWork(SlotWrites? all, int offset, int count)
    {
        internal readonly int Count = count;
        internal IStorageWriteBatch? Writer;

        internal void Apply(ArrayPoolList<KeyValuePair<UInt256, UInt256>> deltas)
        {
            if (all is not null)
            {
                foreach ((UInt256 index, UInt256 value) in all.Slots) Writer!.Set(in index, in value);
            }
            else
            {
                foreach ((UInt256 index, UInt256 value) in deltas.AsSpan().Slice(offset, Count)) Writer!.Set(in index, in value);
            }
            Close();
        }

        internal void Close()
        {
            IStorageWriteBatch? writer = Writer;
            Writer = null;
            writer?.Dispose();
        }
    }
}
