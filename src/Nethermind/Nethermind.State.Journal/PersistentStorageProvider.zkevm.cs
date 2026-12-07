// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.State;

internal sealed partial class PersistentStorageProvider
{
    // Memoizes the last captured value only; transaction originals still resolve through the journal. A wider memo
    // pays a scan on every miss and a write on every capture, and here a miss reads the originals map directly, so on
    // loops over more cells than the memo holds it costs more than it saves.
    private StorageCell _lastCapturedCell;
    private UInt256 _lastCapturedOriginal;

    public void SetBackendScope(IWorldStateScopeProvider.IScope? scope) => _currentScope = scope;

    public partial void GetOriginal(in StorageCell storageCell, out UInt256 value)
    {
        if (_lastCapturedCell.Address is null || _lastCapturedCell.Index != storageCell.Index || _lastCapturedCell.Address != storageCell.Address)
            LoadCapturedOriginal(in storageCell);

        // Journal originals (OriginalIdx != -1) only exist above a transaction snapshot, so with none on the
        // stack the captured original is the answer.
        if (_transactionChangesSnapshots.Count != 0 && HasJournalHeads && !IsKnownJournalMiss(in storageCell)
            && TryGetJournalledTransactionStartValue(in storageCell, _transactionChangesSnapshots.Peek(), out value))
        {
            return;
        }

        value = _lastCapturedOriginal;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LoadCapturedOriginal(in StorageCell storageCell)
    {
        if (!TryGetRoundOriginal(in storageCell, out UInt256 value))
        {
            EnsureOriginalsIndexed();
            if (!_originalValues.TryGetValue(storageCell, out value))
                throw new InvalidOperationException("Get original should only be called after get within the same caching round");
        }

        _lastCapturedCell = storageCell;
        _lastCapturedOriginal = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial void ForgetCapturedOriginals() => _lastCapturedCell = default;

    private partial bool HasCapturedOriginals
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _originalValues.Count != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial void CaptureOriginalValue(in StorageCell cell, in UInt256 value)
    {
        OptimizedDictionary<StorageCell, UInt256> originals = _originalValues;
        if (originals.Count == originals.Capacity && originals.Capacity > OriginalsGrowIntoLargeAbove && !originals.ContainsKey(cell))
        {
            GrowOriginalsIntoLarge();
        }

        ref UInt256 slot = ref _originalValues.GetValueRefOrAddDefault(cell, out bool exists);
        if (!exists)
        {
            slot = value;
        }
        _lastCapturedCell = cell;
        _lastCapturedOriginal = slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial void EnsureOriginalsIndexed() { }

    // The guest captures every original straight into the map, so the map already answers.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial bool TryGetRoundOriginal(in StorageCell storageCell, out UInt256 value)
    {
        value = default;
        return false;
    }

    private partial bool SaveChangeUnlessRoundOriginal(in Change change, bool hasStorageClears)
    {
        if (_originalValues.TryGetValue(change.StorageCell, out UInt256 initialValue)
            && initialValue == change.Value && (!hasStorageClears || !WasCleared(change.StorageCell.Address)))
        {
            return false;
        }

        GetOrCreateStorage(change.StorageCell.Address).SaveChange(change.StorageCell, change.Value);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial void EndPendingOriginalsRound() { }

    private partial void UpdateRootHashes(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch) =>
        UpdateRootHashesSingleThread(writeBatch);

    private sealed class DefaultableDictionary()
    {
        /// <summary>A full map of at least this many entries moves into one from <see cref="LargeMaps"/>.</summary>
        private const int GrowIntoLargeAt = 512;
        private static readonly LargeMapPool<StorageSlotKey, StorageChangeTrace> LargeMaps = new(comparer: null, minRetainedCapacity: GrowIntoLargeAt * 2);

        private bool _missingAreDefault;
        private bool _clearedNonEmptyStorage;
        private OptimizedDictionary<StorageSlotKey, StorageChangeTrace> _dictionary = [];
        private OptimizedDictionary<StorageSlotKey, StorageChangeTrace>? _spare;
        // The contract's own map while a pooled large one holds its entries.
        private OptimizedDictionary<StorageSlotKey, StorageChangeTrace>? _parked;
        public int EstimatedSize => _dictionary.Count + (_missingAreDefault ? 1 : 0);
        public int Count => _dictionary.Count;
        public bool HasClear => _missingAreDefault;
        public bool ClearedNonEmptyStorage => _clearedNonEmptyStorage;

        public void Reset(int capacity)
        {
            _missingAreDefault = false;
            _clearedNonEmptyStorage = false;
            if (_parked is not null)
            {
                if (_dictionary.Capacity > capacity) LargeMaps.Return(_dictionary);
                if (_spare is not null && _spare.Capacity > capacity) LargeMaps.Return(_spare);
                _dictionary = _parked;
                _parked = null;
                _spare = null;
                _dictionary.ClearAndTrim(capacity, capacity);
                return;
            }

            if (_spare is not null && _spare.Capacity > _dictionary.Capacity)
            {
                _dictionary = _spare;
            }

            _spare = null;
            if (_dictionary.Count > capacity)
            {
                // These arrays will be discarded; clearing their entries first only adds writes.
                _dictionary = [with(capacity)];
            }
            else
            {
                _dictionary.ClearAndTrim(capacity, capacity);
            }
        }
        public void ClearAndSetMissingAsDefault(bool clearedNonEmptyStorage = false)
        {
            _missingAreDefault = true;
            // Preserve a non-empty clear when multiple clears occur before the root is flushed.
            _clearedNonEmptyStorage |= clearedNonEmptyStorage;
            _dictionary.Clear();
        }

        public ClearSnapshot ClearRevertibly(bool clearedNonEmptyStorage)
        {
            OptimizedDictionary<StorageSlotKey, StorageChangeTrace>? previousEntries = null;
            if (_dictionary.Count != 0)
            {
                previousEntries = _dictionary;
                _dictionary = _spare ?? [];
                _spare = null;
            }

            ClearSnapshot snapshot = new(previousEntries, _missingAreDefault, _clearedNonEmptyStorage);
            _missingAreDefault = true;
            // Preserve a non-empty clear when multiple clears occur before the root is flushed.
            _clearedNonEmptyStorage |= clearedNonEmptyStorage;
            return snapshot;
        }

        public void Restore(ClearSnapshot snapshot)
        {
            if (snapshot.PreviousEntries is not null)
            {
                _dictionary.Clear();
                if (_spare is null || _dictionary.Capacity > _spare.Capacity)
                {
                    _spare = _dictionary;
                }

                _dictionary = snapshot.PreviousEntries;
            }
            else
            {
                _dictionary.Clear();
            }

            _missingAreDefault = snapshot.MissingAreDefault;
            _clearedNonEmptyStorage = snapshot.ClearedNonEmptyStorage;
        }

        public ref StorageChangeTrace GetValueRefOrAddDefault(in UInt256 storageCellIndex, out bool exists)
        {
            OptimizedDictionary<StorageSlotKey, StorageChangeTrace> dictionary = _dictionary;
            if (dictionary.Count == dictionary.Capacity && dictionary.Count >= GrowIntoLargeAt && !dictionary.ContainsKey(StorageSlotKey.Of(in storageCellIndex)))
            {
                GrowIntoLarge();
            }

            ref StorageChangeTrace value = ref _dictionary.GetValueRefOrAddDefault(StorageSlotKey.Of(in storageCellIndex), out exists);
            if (!exists && _missingAreDefault)
            {
                // Where we know the rest of the tree is empty
                // we can say the value was found but is default
                // rather than having to check the database
                exists = true;
            }
            return ref value;
        }

        /// <summary>Moves the entries into a pooled large map instead of rehashing the full one upwards.</summary>
        /// <remarks>Per-contract maps are trimmed back to <see cref="PooledDictionaryCapacity"/>, so a heavy contract would
        /// otherwise regrow on the LOH every block or call.</remarks>
        private void GrowIntoLarge()
        {
            OptimizedDictionary<StorageSlotKey, StorageChangeTrace> current = _dictionary;
            OptimizedDictionary<StorageSlotKey, StorageChangeTrace> large = LargeMaps.Rent(current.Count * 2);
            foreach (KeyValuePair<StorageSlotKey, StorageChangeTrace> entry in current) large.Add(entry.Key, entry.Value);

            if (_parked is null)
            {
                current.Clear();
                _parked = current;
            }
            else
            {
                LargeMaps.Return(current); // a map is already parked, so this one is surplus
            }

            _dictionary = large;
        }

        public ref StorageChangeTrace GetValueRefOrNullRef(in UInt256 storageCellIndex)
            => ref _dictionary.GetValueRefOrNullRef(StorageSlotKey.Of(in storageCellIndex));

        public OptimizedDictionary<StorageSlotKey, StorageChangeTrace>.Enumerator GetEnumerator() => _dictionary.GetEnumerator();

        public void UnmarkClear()
        {
            _missingAreDefault = false;
            _clearedNonEmptyStorage = false;
        }

        public readonly record struct ClearSnapshot(
            OptimizedDictionary<StorageSlotKey, StorageChangeTrace>? PreviousEntries,
            bool MissingAreDefault,
            bool ClearedNonEmptyStorage);
    }

    private sealed partial class PerContractState
    {
        /// <remarks>
        /// ILC block-copies each 104-byte pair through corelib's out-of-line Memmove several times per entry, so
        /// the guest reaches each entry's key and value in place instead. The host keeps the pair walk: its dictionary has
        /// no in-place enumerator accessors.
        /// </remarks>
        [SkipLocalsInit]
        private partial (int writes, int skipped) WriteChanges(IWorldStateScopeProvider.IStorageWriteBatch storageWriteBatch)
        {
            int writes = 0;
            int skipped = 0;

            // Deletes are likely rare, so start with zero capacity; the pooled array is rented only on first Add.
            using ArrayPoolListRef<UInt256> deferredDeletes = new(0);

            OptimizedDictionary<StorageSlotKey, StorageChangeTrace>.Enumerator entries = BlockChange.GetEnumerator();
            while (entries.MoveNext())
            {
                ref readonly UInt256 key = ref entries.CurrentKey.Index;
                ref StorageChangeTrace change = ref entries.CurrentValue;
                if (!change.IsPendingWrite)
                {
                    skipped++;
                }
                else if (CommitAndWriteUnlessDelete(in key, ref change, storageWriteBatch))
                {
                    writes++;
                }
                else
                {
                    deferredDeletes.Add(key);
                }
            }

            writes += WriteDeletes(deferredDeletes.AsSpan(), storageWriteBatch);
            return (writes, skipped);
        }

        private static partial class Pool
        {
            private static ConcurrentQueue<PerContractState> _pool => field ??= [];
        }
    }
}
