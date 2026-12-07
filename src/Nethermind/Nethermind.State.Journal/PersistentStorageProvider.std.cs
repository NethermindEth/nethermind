// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Cpu;
using Nethermind.Core.Threading;
using Nethermind.Evm.State;
using Nethermind.Int256;
using MemoryMarshal = System.Runtime.InteropServices.MemoryMarshal;

namespace Nethermind.State;

internal sealed partial class PersistentStorageProvider
{
    private static readonly ArrayPool<KeyValuePair<StorageCell, UInt256>> PendingOriginalsPool =
        ArrayPool<KeyValuePair<StorageCell, UInt256>>.Create(LargeMapPool<StorageCell, UInt256>.MaxRetainedCapacity, 1);
    private ArrayPoolList<KeyValuePair<StorageCell, UInt256>>? _pendingOriginalValues;
    private bool _originalsIndexed;
    // The pool serves a rent from up to two sizes above the one asked for, so a list this large may never have grown.
    internal const int RetainedPendingCapacity = PooledDictionaryCapacity * 4;

    // Memoizes captured values only; transaction originals still resolve through the journal. Every entry holds its
    // cell's round original, which stays fixed until the round ends or a storage clear is restored, and both drop the
    // memo: so no entry goes stale and a cell remembered twice holds the same value twice. Four entries keep the cells
    // a contract alternates between (a balance and a total supply written in turn) from evicting each other.
    private const int CapturedMemoSize = 4;

    [InlineArray(CapturedMemoSize)]
    private struct CapturedCells
    {
        private StorageCell _first;
    }

    [InlineArray(CapturedMemoSize)]
    private struct CapturedOriginals
    {
        private UInt256 _first;
    }

    private CapturedCells _capturedCells;
    private CapturedOriginals _capturedOriginals;
    private int _capturedCount;
    private int _nextCapturedEntry;

    public void SetBackendScope(IWorldStateScopeProvider.IScope? scope)
    {
        _currentScope = scope;
        // A list within RetainedPendingCapacity is kept: the pool shared by every provider serves only a few overlapping
        // scopes, so handing it back makes concurrent ones, the prewarmer's, allocate their own.
        if (scope is null && _pendingOriginalValues is { Capacity: > RetainedPendingCapacity })
        {
            _pendingOriginalValues.Dispose();
            _pendingOriginalValues = null;
        }
    }

    private partial bool HasCapturedOriginals => _originalValues.Count != 0 || _pendingOriginalValues is { Count: > 0 };

    public partial void GetOriginal(in StorageCell storageCell, out UInt256 value)
    {
        int entry = FindCapturedOriginal(in storageCell);
        if (entry < 0) entry = LoadCapturedOriginal(in storageCell);

        // Journal originals (OriginalIdx != -1) only exist above a transaction snapshot, so with none on the
        // stack the captured original is the answer.
        if (_transactionChangesSnapshots.Count != 0 && HasJournalHeads && !IsKnownJournalMiss(in storageCell)
            && TryGetJournalledTransactionStartValue(in storageCell, _transactionChangesSnapshots.Peek(), out value))
        {
            return;
        }

        value = _capturedOriginals[entry];
    }

    /// <summary>Returns the memo entry holding the captured original of <paramref name="storageCell"/>, or -1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindCapturedOriginal(in StorageCell storageCell)
    {
        int count = _capturedCount;
        for (int i = 0; i < count; i++)
        {
            ref StorageCell cell = ref _capturedCells[i];
            if (cell.Index.Equals(in storageCell.Index) && cell.Address == storageCell.Address) return i;
        }

        return -1;
    }

    /// <summary>Remembers the captured original of <paramref name="storageCell"/>, evicting the oldest entry when full.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int RememberCapturedOriginal(in StorageCell storageCell, in UInt256 value)
    {
        int entry = _nextCapturedEntry;
        _nextCapturedEntry = (entry + 1) & (CapturedMemoSize - 1);
        if (_capturedCount < CapturedMemoSize) _capturedCount++;
        _capturedCells[entry] = storageCell;
        _capturedOriginals[entry] = value;
        return entry;
    }

    private partial void ForgetCapturedOriginals()
    {
        if (_capturedCount == 0) return;
        _capturedCount = 0;
        _nextCapturedEntry = 0;
        _capturedCells = default;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int LoadCapturedOriginal(in StorageCell storageCell)
    {
        if (!TryGetRoundOriginal(in storageCell, out UInt256 value))
        {
            EnsureOriginalsIndexed();
            if (!_originalValues.TryGetValue(storageCell, out value))
                throw new InvalidOperationException("Get original should only be called after get within the same caching round");
        }

        return RememberCapturedOriginal(in storageCell, in value);
    }

    // The pending originals are indexed lazily, so a slot's round original is read from its block change while the
    // round has no storage clear; the originals map stays the fallback.
    private partial bool TryGetRoundOriginal(in StorageCell storageCell, out UInt256 value)
    {
        Address address = storageCell.Address;
        if (_storageClearJournal.Count != 0 || (_destroyedThisRound.Count != 0 && _destroyedThisRound.Contains(address))
            || !TryGetStorage(address, out PerContractState? storage))
        {
            value = default;
            return false;
        }

        return storage.TryGetRoundOriginal(in storageCell.Index, _originalsRound, out value);
    }

    private bool TryGetStorage(Address address, [NotNullWhen(true)] out PerContractState? storage)
    {
        if (TryGetRememberedStorage(address, out storage)) return true;
        if (!_storages.TryGetValue(address, out storage)) return false;

        RememberStorage(address, storage);
        return true;
    }

    private partial bool SaveChangeUnlessRoundOriginal(in Change change, bool hasStorageClears)
    {
        if (!hasStorageClears)
        {
            return GetOrCreateStorage(change.StorageCell.Address)
                .SaveChangeUnlessRoundOriginal(in change.StorageCell, in change.Value, _originalsRound);
        }

        if (_originalValues.TryGetValue(change.StorageCell, out UInt256 initialValue)
            && initialValue == change.Value && !WasCleared(change.StorageCell.Address))
        {
            return false;
        }

        GetOrCreateStorage(change.StorageCell.Address).SaveChange(change.StorageCell, change.Value);
        return true;
    }

    private partial void CaptureOriginalValue(in StorageCell cell, in UInt256 value)
    {
        if (!_originalsIndexed)
        {
            // Written into the added element rather than passed to Add: the by-value pair is copied as one 64-byte
            // load across the narrower stores that built it, which cannot be forwarded and stalls every capture.
            (_pendingOriginalValues ??= RentPendingOriginals()).AddUninitialized(1)[0] = new KeyValuePair<StorageCell, UInt256>(cell, value);
            RememberCapturedOriginal(in cell, in value);
            return;
        }

        RememberCapturedOriginal(in cell, CaptureIndexedOriginalValue(in cell, in value));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ArrayPoolList<KeyValuePair<StorageCell, UInt256>> RentPendingOriginals()
    {
        ArrayPoolList<KeyValuePair<StorageCell, UInt256>> list = new(PendingOriginalsPool, PooledDictionaryCapacity);
        // A kept list is dropped with its provider rather than disposed, which the debug build would report as a leak.
        GC.SuppressFinalize(list);
        return list;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial void EnsureOriginalsIndexed()
    {
        if (!_originalsIndexed) IndexPendingOriginals();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void IndexPendingOriginals()
    {
        if (_pendingOriginalValues is { } pending)
        {
            foreach (KeyValuePair<StorageCell, UInt256> entry in pending)
            {
                CaptureIndexedOriginalValue(entry.Key, entry.Value);
            }

            ClearPendingOriginals();
        }

        _originalsIndexed = true;
    }

    private partial void EndPendingOriginalsRound()
    {
        ClearPendingOriginals();
        _originalsIndexed = false;
    }

    private void ClearPendingOriginals()
    {
        if (_pendingOriginalValues is not { } pending) return;
        if (pending.Capacity > Core.Collections.CollectionExtensions.DefaultTrimAboveCapacity)
        {
            pending.Dispose();
            _pendingOriginalValues = null;
        }
        else
        {
            pending.Clear();
        }
    }

    private UInt256 CaptureIndexedOriginalValue(in StorageCell cell, in UInt256 value)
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
        return slot;
    }

    private partial void UpdateRootHashes(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch)
    {
        if (_toUpdateRoots.Count >= 3)
            UpdateRootHashesMultiThread(writeBatch);
        else
            UpdateRootHashesSingleThread(writeBatch);
    }

    private void UpdateRootHashesMultiThread(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch)
    {
        // We can recalculate the roots in parallel as they are all independent tries
        using ArrayPoolList<(
            AddressAsKey Key, PerContractState ContractState,
            IWorldStateScopeProvider.IStorageWriteBatch WriteBatch
            )> storages = new(_toUpdateRoots.Count);

        foreach (KeyValuePair<AddressAsKey, bool> kv in _toUpdateRoots)
        {
            if (!kv.Value) continue;
            if (!_storages.TryGetValue(kv.Key, out PerContractState? contractState))
            {
                Debug.Fail($"Storage root marked changed for {kv.Key} but no contract state is present");
                continue;
            }
            storages.Add((
                kv.Key,
                contractState,
                writeBatch.CreateStorageWriteBatch(kv.Key, contractState.EstimatedChanges)));
        }

        if (storages.Count == 0) return;

        // Schedule larger changes first to help balance the work
        storages.AsSpan().Sort(static (a, b) => b.ContractState.EstimatedChanges.CompareTo(a.ContractState.EstimatedChanges));

        using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount);
        ParallelUnbalancedWork.For(
            0,
            storages.Count,
            RuntimeInformation.ParallelOptionsLogicalCores,
            (storages, metrics: _metrics, writes: 0, skips: 0),
            static (i, state) =>
            {
                ref (AddressAsKey Key, PerContractState ContractState, IWorldStateScopeProvider.IStorageWriteBatch WriteBatch) kvp = ref state.storages.GetRef(i);
                (int writes, int skipped) = kvp.ContractState.ProcessStorageChanges(kvp.WriteBatch);
                state.writes += writes;
                state.skips += skipped;

                return state;
            },
            static (state) => state.metrics.AddStorageTreeWrites(state.writes, state.skips)
        );
    }

    private sealed class DefaultableDictionary()
    {
        /// <summary>A full map of at least this many entries moves into a pooled large one.</summary>
        internal const int GrowIntoLargeAt = 512;

        private bool _missingAreDefault;
        private bool _clearedNonEmptyStorage;
        private SlotMap _dictionary = new();
        private SlotMap? _spare;
        // The contract's own map while a pooled large one holds its entries.
        private SlotMap? _parked;
        public int EstimatedSize => _dictionary.Count + (_missingAreDefault ? 1 : 0);
        public int Count => _dictionary.Count;
        public bool HasClear => _missingAreDefault;
        public bool ClearedNonEmptyStorage => _clearedNonEmptyStorage;

        /// <summary>The entries in insertion order, to read or update in place; adding or clearing entries invalidates the span.</summary>
        public Span<SlotMap.Entry> Entries => _dictionary.Entries;

        public void Reset(int capacity)
        {
            _missingAreDefault = false;
            _clearedNonEmptyStorage = false;
            if (_parked is not null)
            {
                _dictionary.ReturnLarge();
                _spare?.ReturnLarge();
                _dictionary = _parked;
                _parked = null;
                _spare = null;
                _dictionary.ClearAndTrim(capacity);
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
                _dictionary = new SlotMap(capacity);
            }
            else
            {
                _dictionary.ClearAndTrim(capacity);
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
            SlotMap? previousEntries = null;
            if (_dictionary.Count != 0)
            {
                previousEntries = _dictionary;
                _dictionary = _spare ?? new SlotMap();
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref StorageChangeTrace GetValueRefOrAddDefault(in UInt256 storageCellIndex, out bool exists)
        {
            ref StorageChangeTrace hinted = ref _dictionary.GetHintedValueRefOrNullRef(in storageCellIndex);
            if (!Unsafe.IsNullRef(ref hinted))
            {
                exists = true;
                return ref hinted;
            }

            return ref AddOrGetValueRef(in storageCellIndex, out exists);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ref StorageChangeTrace AddOrGetValueRef(in UInt256 storageCellIndex, out bool exists)
        {
            SlotMap dictionary = _dictionary;
            if (dictionary.Count == dictionary.Capacity && dictionary.Count >= GrowIntoLargeAt && !dictionary.ContainsKey(in storageCellIndex))
            {
                GrowIntoLarge();
            }

            ref StorageChangeTrace value = ref _dictionary.GetValueRefOrAddDefault(in storageCellIndex, out exists);
            if (!exists && _missingAreDefault)
            {
                // Where we know the rest of the tree is empty
                // we can say the value was found but is default
                // rather than having to check the database
                exists = true;
            }
            return ref value;
        }

        /// <summary>Moves the entries into a pooled large map instead of growing the full one.</summary>
        /// <remarks>Per-contract maps are trimmed back to <see cref="PooledDictionaryCapacity"/>, so a heavy contract would
        /// otherwise regrow on the LOH every block or call.</remarks>
        private void GrowIntoLarge()
        {
            SlotMap current = _dictionary;
            SlotMap large = SlotMap.RentLarge(current.Count * 2);
            large.AddRange(current.Entries);

            if (_parked is null)
            {
                current.Clear();
                _parked = current;
            }
            else
            {
                current.ReturnLarge(); // a map is already parked, so this one is surplus
            }

            _dictionary = large;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref StorageChangeTrace GetValueRefOrNullRef(in UInt256 storageCellIndex)
            => ref _dictionary.GetValueRefOrNullRef(in storageCellIndex);

        public Enumerator GetEnumerator() => new(_dictionary);

        /// <summary>The entries in insertion order as key-value pairs.</summary>
        public struct Enumerator(SlotMap map)
        {
            private int _index = -1;

            public bool MoveNext() => ++_index < map.Count;

            public readonly KeyValuePair<StorageSlotKey, StorageChangeTrace> Current
            {
                get
                {
                    ref readonly SlotMap.Entry entry = ref map.Entries[_index];
                    return new(entry.Key, entry.Value);
                }
            }
        }

        public void UnmarkClear()
        {
            _missingAreDefault = false;
            _clearedNonEmptyStorage = false;
        }

        public readonly record struct ClearSnapshot(
            SlotMap? PreviousEntries,
            bool MissingAreDefault,
            bool ClearedNonEmptyStorage);
    }

    /// <summary>A contract's block changes by slot: the entries in insertion order, chained by slot hash once a scan gets long, and a hint per low slot bits.</summary>
    /// <remarks>
    /// Each transaction reads its slots afresh, so most lookups find a slot the map already holds. The hint for a slot's
    /// low bits names the entry such a slot last resolved to, so one compare finds it without hashing the slot. A hint is
    /// only a guess and needs no upkeep: one naming an entry past <see cref="Count"/> (left by a clear) or holding another
    /// slot falls back to the map, and since a slot has one entry, a hint naming an entry that holds the slot is right.
    /// Up to <see cref="ScanAtMost"/> entries the map compares them in turn; past that, each entry links to the next one
    /// of its hash bucket. The hints are inline bytes while every position fits a byte, then a table. Entries grow through
    /// the capacities a dictionary grows through and the buckets number at most one per entry, so a map takes no more
    /// room than a dictionary of its slots. Entries are never removed one at a time, so they stay in insertion order, as
    /// the map's enumeration ran.
    /// </remarks>
    private sealed class SlotMap
    {
        private const int ScanAtMost = 8;
        // Pairs of places by the low slot bits, each keeping the two slots hinted last: few enough slots share a pair that
        // a small map's slots rarely evict each other, and inline in fields no larger than a dictionary's.
        private const int ByteHintCount = 64;
        // Positions of a map of at most this many entries fit a byte.
        private const int ByteHintCapacity = 256;
        // Sparse enough that the few dozen slots a contract reads in a transaction rarely share a hint and evict each other.
        private const int HintCount = 256;
        private static readonly LargeMaps LargePool = new();

        public struct Entry
        {
            public StorageSlotKey Key;
            public StorageChangeTrace Value;
            // Kept by the map alone, once it is indexed: one past the position of the next entry in this entry's
            // bucket (or zero at the end), and the slot's hash, which fills the entry's padding.
            internal int Next;
            internal int Hash;
        }

        [InlineArray(ByteHintCount)]
        private struct ByteHints
        {
            private byte _first;
        }

        // Invariants: _count <= _entries.Length. _buckets is null while the map is scanned, which holds at most
        // ScanAtMost entries, and set, with a power-of-two length, once it is not; then each entry below _count holds its
        // slot's hash, each bucket holds one past the position of its first entry (or zero), and the Next links from it
        // reach exactly the entries below _count whose hash maps to it. _hints is set, with a power-of-two length,
        // whenever _entries holds more than ByteHintCapacity entries, so while it is null every position fits a byte.
        private Entry[] _entries;
        private int[]? _buckets;
        private ushort[]? _hints;
        private int _count;
        // The hints while _hints is null.
        private ByteHints _byteHints;
        // While the map is scanned, bit (slot & 31) is set for each slot added since the last clear, so most absent
        // slots skip the scan. Once it is indexed, nonzero only while the map is rented from the pool.
        private uint _scannedSlots;

        public SlotMap() => _entries = [];

        public SlotMap(int capacity)
        {
            _entries = new Entry[capacity];
            if (capacity > ByteHintCapacity) _hints = new ushort[HintCount];
            if (capacity > ScanAtMost) Index();
        }

        /// <summary>Rents a map of at least <paramref name="minCapacity"/> entries from the pool shared by all providers.</summary>
        public static SlotMap RentLarge(int minCapacity)
        {
            SlotMap map = LargePool.Rent(minCapacity);
            map._scannedSlots = 1; // the pool creates its maps indexed
            return map;
        }

        /// <summary>Hands a rented map back to the pool; the map must not be used again. Does nothing for an owned map.</summary>
        public void ReturnLarge()
        {
            if (_buckets is null || _scannedSlots == 0) return;

            _scannedSlots = 0;
            LargePool.Return(this);
        }

        public int Count => _count;

        public int Capacity => _entries.Length;

        public Span<Entry> Entries => _entries.AsSpan(0, _count);

        /// <summary>The slot's change when its hint names it, or a null ref when the map must be asked.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref StorageChangeTrace GetHintedValueRefOrNullRef(in UInt256 index)
        {
            ushort[]? hints = _hints;
            if (hints is not null)
            {
                // In bounds: the hint count is a power of two, so the masked slot bits are below it.
                return ref Hinted(Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(hints), (int)index.u0 & (hints.Length - 1)), in index);
            }

            ref byte pair = ref BytePair(in index);
            ref StorageChangeTrace first = ref Hinted(pair, in index);
            return ref Unsafe.IsNullRef(ref first) ? ref Hinted(Unsafe.Add(ref pair, 1), in index) : ref first;
        }

        /// <summary>The first of the slot's pair of byte hints.</summary>
        // In bounds: the pair's first place is even and below ByteHintCount, so it and the next one are hint places.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref byte BytePair(in UInt256 index) => ref Unsafe.Add(ref _byteHints[0], ((int)index.u0 << 1) & (ByteHintCount - 2));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref StorageChangeTrace Hinted(int entry, in UInt256 index)
        {
            if ((uint)entry < (uint)_count)
            {
                // In bounds: entry < _count <= _entries.Length.
                ref Entry candidate = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_entries), entry);
                if (candidate.Key.Index.Equals(in index)) return ref candidate.Value;
            }

            return ref Unsafe.NullRef<StorageChangeTrace>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref StorageChangeTrace GetValueRefOrNullRef(in UInt256 index)
        {
            ref StorageChangeTrace hinted = ref GetHintedValueRefOrNullRef(in index);
            return ref Unsafe.IsNullRef(ref hinted) ? ref FindAndHint(in index) : ref hinted;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ref StorageChangeTrace FindAndHint(in UInt256 index)
        {
            int position = _buckets is null ? Scan(in index) : Find(in index, StorageSlotKey.Of(in index).GetHashCode());
            if (position < 0) return ref Unsafe.NullRef<StorageChangeTrace>();

            SetHint(in index, position);
            return ref _entries[position].Value;
        }

        public bool ContainsKey(in UInt256 index) => !Unsafe.IsNullRef(ref GetValueRefOrNullRef(in index));

        public bool TryGetValue(in UInt256 index, out StorageChangeTrace value)
        {
            ref StorageChangeTrace found = ref GetValueRefOrNullRef(in index);
            if (Unsafe.IsNullRef(ref found))
            {
                value = default;
                return false;
            }

            value = found;
            return true;
        }

        /// <summary>The slot's change, added as a default one when the map does not hold the slot.</summary>
        public ref StorageChangeTrace GetValueRefOrAddDefault(in UInt256 index, out bool exists)
        {
            int position;
            if (_buckets is null)
            {
                position = Scan(in index);
                exists = position >= 0;
                if (!exists) position = AppendScanned(in index);
            }
            else
            {
                int hash = StorageSlotKey.Of(in index).GetHashCode();
                position = Find(in index, hash);
                exists = position >= 0;
                if (!exists) position = AppendIndexed(in index, hash);
            }

            SetHint(in index, position);
            return ref _entries[position].Value;
        }

        /// <summary>The position of the slot's entry in a scanned map, or -1.</summary>
        private int Scan(in UInt256 index)
        {
            if ((_scannedSlots & (1u << (int)index.u0)) == 0) return -1;

            Entry[] entries = _entries;
            for (int i = 0; i < _count; i++)
            {
                if (entries[i].Key.Index.Equals(in index)) return i;
            }

            return -1;
        }

        /// <summary>The position of the slot's entry in an indexed map, or -1.</summary>
        private int Find(in UInt256 index, int hash)
        {
            int[] buckets = _buckets!;
            Entry[] entries = _entries;
            int position = buckets[hash & (buckets.Length - 1)] - 1;
            while (position >= 0)
            {
                ref Entry entry = ref entries[position];
                if (entry.Hash == hash && entry.Key.Index.Equals(in index)) return position;
                position = entry.Next - 1;
            }

            return -1;
        }

        /// <remarks>An entry past the last <see langword="ushort"/> goes unhinted, and its slot is found through the buckets.</remarks>
        private void SetHint(in UInt256 index, int position)
        {
            if (_hints is { } hints)
            {
                if (position < ushort.MaxValue) hints[(int)index.u0 & (hints.Length - 1)] = (ushort)position;
            }
            else
            {
                // Without a hint table the map holds at most ByteHintCapacity entries, so the position fits a byte.
                // The pair keeps the slot hinted last first and the one before it second.
                ref byte pair = ref BytePair(in index);
                if (pair != position)
                {
                    Unsafe.Add(ref pair, 1) = pair;
                    pair = (byte)position;
                }
            }
        }

        /// <summary>Adds entries for slots an indexed map does not hold, taken from an indexed map, so each holds its hash.</summary>
        public void AddRange(ReadOnlySpan<Entry> entries)
        {
            if (_count + entries.Length > _entries.Length) Grow(_count + entries.Length);
            int[] buckets = _buckets!;
            foreach (ref readonly Entry entry in entries)
            {
                int position = _count++;
                _entries[position] = entry;
                Link(buckets, position);
            }
        }

        private int AppendScanned(in UInt256 index)
        {
            int position = AddEntry(in index);
            _scannedSlots |= 1u << (int)index.u0;
            if (_count > ScanAtMost) Index();
            return position;
        }

        private int AppendIndexed(in UInt256 index, int hash)
        {
            int position = AddEntry(in index);
            _entries[position].Hash = hash;
            Link(_buckets!, position);
            return position;
        }

        private int AddEntry(in UInt256 index)
        {
            if (_count == _entries.Length) Grow(NextCapacity(_count));

            int position = _count++;
            // Field stores: the entry may hold a slot from before a clear, and a struct assignment copies through a temporary.
            ref Entry entry = ref _entries[position];
            entry.Key = StorageSlotKey.Of(in index);
            entry.Value = default;
            return position;
        }

        /// <summary>The next capacity a dictionary of <paramref name="count"/> entries grows to (its primes, up to past
        /// <see cref="DefaultableDictionary.GrowIntoLargeAt"/>, where a full map moves into a large one instead), then double.</summary>
        private static int NextCapacity(int count)
        {
            foreach (int capacity in (ReadOnlySpan<int>)[3, 7, 17, 37, 89, 197, 431, 919])
            {
                if (capacity > count) return capacity;
            }

            return count * 2;
        }

        private void Grow(int capacity)
        {
            Entry[] entries = new Entry[capacity];
            Array.Copy(_entries, entries, _count);
            _entries = entries;
            if (capacity > ByteHintCapacity) _hints ??= new ushort[HintCount];
            if (_buckets is not null) Rehash();
        }

        /// <summary>Starts finding entries through buckets rather than a scan.</summary>
        private void Index()
        {
            foreach (ref Entry entry in Entries) entry.Hash = entry.Key.GetHashCode();
            _scannedSlots = 0;
            Rehash();
        }

        /// <summary>Half the power of two at or above the capacity: about one entry per bucket, and no more buckets than
        /// a dictionary's one per entry of capacity.</summary>
        private static int BucketCount(int capacity) => (int)BitOperations.RoundUpToPowerOf2((uint)capacity) / 2;

        /// <summary>Links every entry into new buckets.</summary>
        private void Rehash()
        {
            int[] buckets = new int[BucketCount(_entries.Length)];
            for (int position = 0; position < _count; position++) Link(buckets, position);
            _buckets = buckets;
        }

        private void Link(int[] buckets, int position)
        {
            ref Entry entry = ref _entries[position];
            ref int bucket = ref buckets[entry.Hash & (buckets.Length - 1)];
            entry.Next = bucket;
            bucket = position + 1;
        }

        /// <summary>Drops every entry; the hints need no reset, as every entry they name is now past <see cref="Count"/>.</summary>
        public void Clear()
        {
            if (_buckets is not null) Array.Clear(_buckets);
            else _scannedSlots = 0;
            _count = 0;
        }

        /// <summary>Drops every entry, and the arrays as well when they hold more than <paramref name="capacity"/> entries.</summary>
        public void ClearAndTrim(int capacity)
        {
            if (_entries.Length <= capacity)
            {
                Clear();
                return;
            }

            _count = 0;
            _entries = new Entry[capacity];
            if (_buckets is not null) _buckets = new int[BucketCount(capacity)];
        }

        /// <summary>Large maps shared by all providers, for maps that outgrow what their owners keep between blocks or calls.</summary>
        /// <remarks>
        /// Keeps maps as <see cref="LargeMapPool{TKey, TValue}"/> keeps dictionaries: at most
        /// <see cref="MaxRetainedEntries"/> entries of capacity, and only maps between the smallest capacity a contract rents
        /// and <see cref="MaxRetainedCapacity"/>, as anything else would never be rented again.
        /// </remarks>
        private sealed class LargeMaps
        {
            private const int MinRetainedCapacity = DefaultableDictionary.GrowIntoLargeAt * 2;
            private const int MaxRetainedEntries = LargeMapPool<StorageCell, UInt256>.MaxRetainedEntries;
            private const int MaxRetainedCapacity = LargeMapPool<StorageCell, UInt256>.MaxRetainedCapacity;
            private const int MaxReuseCapacityFactor = 4;
            private readonly Lock _lock = new();
            private readonly List<SlotMap> _retained = [];
            private int _retainedEntries;

            public SlotMap Rent(int minCapacity)
            {
                lock (_lock)
                {
                    int bestFit = -1;
                    int largestNearby = -1;
                    for (int i = 0; i < _retained.Count; i++)
                    {
                        int capacity = _retained[i].Capacity;
                        if (capacity < minCapacity) continue;

                        if (bestFit < 0 || capacity < _retained[bestFit].Capacity) bestFit = i;
                        if (capacity <= (long)minCapacity * MaxReuseCapacityFactor
                            && (largestNearby < 0 || capacity > _retained[largestNearby].Capacity)) largestNearby = i;
                    }

                    int best = largestNearby >= 0 ? largestNearby : bestFit;
                    if (best >= 0)
                    {
                        SlotMap retained = _retained[best];
                        _retained.RemoveAt(best);
                        _retainedEntries -= retained.Capacity;
                        return retained;
                    }
                }

                return new SlotMap(minCapacity);
            }

            public void Return(SlotMap map)
            {
                int capacity = map.Capacity;
                if (capacity > MaxRetainedCapacity || capacity < MinRetainedCapacity) return;

                lock (_lock)
                {
                    if (_retainedEntries + capacity > MaxRetainedEntries) return;
                    _retainedEntries += capacity;
                }

                map.Clear();
                lock (_lock) _retained.Add(map);
            }
        }
    }

    private sealed partial class PerContractState
    {
        [SkipLocalsInit]
        private partial (int writes, int skipped) WriteChanges(IWorldStateScopeProvider.IStorageWriteBatch storageWriteBatch)
        {
            int writes = 0;
            int skipped = 0;

            // Deletes are likely rare, so start with zero capacity; the pooled array is rented only on first Add.
            using ArrayPoolListRef<UInt256> deferredDeletes = new(0);

            foreach (ref SlotMap.Entry entry in BlockChange.Entries)
            {
                ref readonly UInt256 key = ref entry.Key.Index;
                if (!entry.Value.IsPendingWrite)
                {
                    skipped++;
                }
                else if (CommitAndWriteUnlessDelete(in key, ref entry.Value, storageWriteBatch))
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
            private static readonly ConcurrentQueue<PerContractState> _pool = [];
        }
    }
}
