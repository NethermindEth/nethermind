// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Threading;
using Nethermind.Int256;
using Nethermind.State;
using static Nethermind.Evm.State.IWorldStateScopeProvider;
using RuntimeInformation = Nethermind.Core.Cpu.RuntimeInformation;

namespace Nethermind.Consensus.Producers;

/// <summary>The write batch a candidate would apply to its parent during the final state commit.</summary>
internal sealed class PayloadStateChanges(bool uniqueStorageWrites = false) : IWorldStateWriteBatch
{
    private readonly Dictionary<AddressAsKey, Account?> _accounts = [];
    private readonly List<(AddressAsKey Address, SlotWrites Writes)> _storage = [];
    private Dictionary<AddressAsKey, SlotWrites>? _storageIndex = uniqueStorageWrites ? null : [];
    private ReadOnlySpan<(AddressAsKey Address, SlotWrites Writes)> Contracts => CollectionsMarshal.AsSpan(_storage);

    private Dictionary<AddressAsKey, SlotWrites> StorageIndex
    {
        get
        {
            if (_storageIndex is null)
            {
                Dictionary<AddressAsKey, SlotWrites> index = [with(_storage.Count)];
                foreach ((AddressAsKey address, SlotWrites writes) in Contracts) index.Add(address, writes);
                _storageIndex = index;
            }
            return _storageIndex;
        }
    }

    internal int StorageCount => _storage.Count;

    private sealed class SlotWrites(int estimate, bool uniqueWrites) : IStorageWriteBatch
    {
        private readonly List<KeyValuePair<UInt256, UInt256>> _slots = [with(estimate)];
        private Dictionary<UInt256, int>? _positions;
        internal int Count => _slots.Count;
        internal ReadOnlySpan<KeyValuePair<UInt256, UInt256>> Slots => CollectionsMarshal.AsSpan(_slots);
        internal bool Cleared;
        internal bool HadParentStorage;
        internal IStorageWriteBatch? Destination;

        internal bool TryReuse(int estimatedEntries)
        {
            // Avoid carrying a peak-sized array through smaller builds.
            if (!uniqueWrites || _slots.Capacity < estimatedEntries || _slots.Capacity > 2L * estimatedEntries) return false;
            _slots.Clear();
            _positions = null;
            Cleared = false;
            return true;
        }

        public void Set(in UInt256 index, in UInt256 value)
        {
            KeyValuePair<UInt256, UInt256> slot = new(index, value);
            if (uniqueWrites)
            {
                _slots.Add(slot);
            }
            else
            {
                ref int position = ref CollectionsMarshal.GetValueRefOrAddDefault(Positions, index, out bool exists);
                if (exists) _slots[position] = slot;
                else
                {
                    position = _slots.Count;
                    _slots.Add(slot);
                }
            }
            Destination?.Set(in index, in value);
        }

        internal Dictionary<UInt256, int> Positions
        {
            get
            {
                if (_positions is null)
                {
                    _positions = [with(uniqueWrites ? _slots.Count : _slots.Capacity)];
                    for (int i = 0; i < _slots.Count; i++) _positions.Add(_slots[i].Key, i);
                }
                return _positions;
            }
        }

        public void Clear()
        {
            _slots.Clear();
            _positions?.Clear();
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

    private SlotWrites AddStorage(Address key, int estimatedEntries, SlotWrites? discarded = null)
    {
        SlotWrites storage = uniqueStorageWrites && discarded is not null && discarded.TryReuse(estimatedEntries)
            ? discarded : new(estimatedEntries, uniqueStorageWrites);
        _storageIndex?.Add(key, storage);
        _storage.Add((key, storage));
        return storage;
    }

    public void Dispose() { }

    /// <summary>Records a fresh candidate's changes as the underlying batch builds its trie.</summary>
    internal IWorldStateWriteBatch WriteThrough(IScope parent, int estimatedAccountNum, PayloadStateChanges? discarded = null, WorldState? executionState = null, Task? release = null)
    {
        if (executionState is not null) _storage.EnsureCapacity(executionState.PendingStorageRootCount);
        return new FirstBatch(this, parent, parent.StartWriteBatch(estimatedAccountNum), discarded, executionState, release);
    }

    internal bool CanRetainFreshTrie { get; private set; } = true;

    private sealed class FirstBatch(PayloadStateChanges changes, IScope parent, IWorldStateWriteBatch destination, PayloadStateChanges? discarded, WorldState? executionState, Task? release) : IWorldStateWriteBatch
    {
        private PayloadStateChanges? _discarded = discarded;
        private int _discardedIndex;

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
            SlotWrites? reusable = _discarded is { } old && _discardedIndex < old._storage.Count ? old._storage[_discardedIndex++].Writes : null;
            SlotWrites slots = changes.AddStorage(key, estimatedEntries, reusable);
            if (executionState is null) slots.HadParentStorage = parent.Get(key)?.HasStorage == true;
            slots.Destination = destination.CreateStorageWriteBatch(key, estimatedEntries);
            return slots;
        }

        public void Dispose()
        {
            try
            {
                // All writers are opened before the workers start. Setup or worker failure can leave some unprocessed.
                List<Exception>? failures = null;
                foreach ((AddressAsKey address, SlotWrites slots) in changes.Contracts)
                {
                    // The execution journal keeps the pre-block root through this flush, even after a worker clears the tree.
                    if (slots.Cleared && (executionState?.MayHaveHadStorageBeforeBlock(address) ?? slots.HadParentStorage))
                        changes.CanRetainFreshTrie = false;
                    if (slots.Destination is null) continue;
                    try { slots.Dispose(); }
                    catch (Exception error) { (failures ??= []).Add(error); }
                }
                if (failures is not null) throw new AggregateException(failures);
            }
            finally
            {
                _discarded = null;
                try { destination.Dispose(); }
                finally { release?.GetAwaiter().GetResult(); }
            }
        }
    }

    internal PayloadStatePrefetch? GetPrefetchKeys(Hash256 parentRoot)
    {
        // A block can retain many more keys than are worth copying for an advisory read. Skip that handoff.
        const int maxKeys = 16_384;
        int accountCount = _accounts.Count;
        if (accountCount + (long)_storage.Count > maxKeys) return null;
        int slotCount = 0;
        foreach ((AddressAsKey address, SlotWrites storage) in Contracts)
        {
            if (!_accounts.ContainsKey(address)) accountCount++;
            if (storage.Slots.Length > maxKeys - slotCount - accountCount) return null;
            slotCount += storage.Slots.Length;
        }
        if (accountCount + slotCount == 0) return null;

        Address[] accounts = new Address[accountCount];
        StorageCell[] slots = new StorageCell[slotCount];
        int accountIndex = 0;
        int slotIndex = 0;
        foreach (AddressAsKey key in _accounts.Keys) accounts[accountIndex++] = key.Value;
        foreach ((AddressAsKey address, SlotWrites storage) in Contracts)
        {
            if (!_accounts.ContainsKey(address)) accounts[accountIndex++] = address.Value;
            foreach ((UInt256 index, _) in storage.Slots) slots[slotIndex++] = new StorageCell(address.Value, in index);
        }
        return new(parentRoot, accounts, slots);
    }

    // Reversing a clear of pre-existing storage would require the parent's untouched slots too.
    // A direct storage-root replacement also changes the tree a backend must open on its next write.
    public bool CanApplyIncrementally(IScope parent)
    {
        foreach ((AddressAsKey address, SlotWrites storage) in Contracts)
            if (storage.Cleared && parent.Get(address)?.HasStorage == true) return false;
        foreach ((AddressAsKey address, Account? account) in _accounts)
            if ((account?.StorageRoot ?? Keccak.EmptyTreeHash) != (parent.Get(address)?.StorageRoot ?? Keccak.EmptyTreeHash))
                return false;
        return true;
    }

    // A payload rebuild calls this once even when it compares many contracts.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool PrefersFreshTrie(WorldState state)
    {
        long restoreWrites = 0;
        long droppedContractReads = 0;
        long possibleMatches = _accounts.Count;
        foreach ((AddressAsKey address, SlotWrites old) in Contracts)
        {
            int pending = state.EstimatePendingStorageWrites(address);
            int count = old.Count;
            int reusable = Math.Min(count, pending);
            possibleMatches += reusable;
            restoreWrites += count - reusable;
            if (pending == 0) droppedContractReads += count;
        }
        // Count a parent read and a restoring write for slots on wholly dropped contracts, and
        // credit every possible matching slot or account before choosing a fresh trie.
        if (restoreWrites + droppedContractReads > possibleMatches) return true;

        long excess = restoreWrites - _accounts.Count;
        if (excess <= 0) return false;

        foreach ((AddressAsKey address, SlotWrites old) in Contracts)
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
            foreach ((AddressAsKey address, _) in Contracts)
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
            ReadOnlySpan<(AddressAsKey Address, SlotWrites Writes)> nextContracts = Contracts;
            ReadOnlySpan<(AddressAsKey Address, SlotWrites Writes)> oldContracts = previous is null ? [] : previous.Contracts;
            int common = Math.Min(nextContracts.Length, oldContracts.Length);
            int prefixLength = 0;
            for (; prefixLength < common && nextContracts[prefixLength].Address.Equals(oldContracts[prefixLength].Address); prefixLength++)
                Prepare(nextContracts[prefixLength].Address, nextContracts[prefixLength].Writes, oldContracts[prefixLength].Writes);

            // An append normally preserves the prior contract order. Only an unmatched pair of tails needs indexes.
            Dictionary<AddressAsKey, SlotWrites>? oldIndex = prefixLength < common ? previous!.StorageIndex : null;
            Dictionary<AddressAsKey, SlotWrites>? nextIndex = prefixLength < common ? StorageIndex : null;
            foreach ((AddressAsKey address, SlotWrites next) in nextContracts[prefixLength..])
            {
                SlotWrites? old = null;
                oldIndex?.TryGetValue(address, out old);
                Prepare(address, next, old);
            }

            foreach ((AddressAsKey address, SlotWrites old) in oldContracts[prefixLength..])
                if (nextIndex?.ContainsKey(address) != true) Prepare(address, null, old);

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
                int survivingSlots = 0;
                if (next is not null)
                {
                    // The same execution prefix normally emits the same ordered writes. Skip both indexes in that case.
                    if (MemoryMarshal.AsBytes(next.Slots).SequenceEqual(MemoryMarshal.AsBytes(old.Slots))) return;
                    foreach (KeyValuePair<UInt256, UInt256> slot in next.Slots)
                    {
                        if (old.Positions.TryGetValue(slot.Key, out int position))
                        {
                            survivingSlots++;
                            if (slot.Value == old.Slots[position].Value) continue;
                        }
                        deltas.Add(slot);
                    }
                }

                if (survivingSlots < old.Slots.Length)
                {
                    IStorageTree? parentTree = null;
                    foreach ((UInt256 index, _) in old.Slots)
                    {
                        if (next?.Positions.ContainsKey(index) == true) continue;
                        (parentTree ??= parent.CreateStorageTree(address)).Get(in index, out UInt256 value);
                        deltas.Add(new(index, value));
                    }
                }
            }

            SlotWrites? all = old is null ? next : null;
            int count = all is null ? deltas.Count - offset : all.Slots.Length;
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
