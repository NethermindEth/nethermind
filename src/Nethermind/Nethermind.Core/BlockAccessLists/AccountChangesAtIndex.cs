// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core.Collections;
using Nethermind.Int256;

namespace Nethermind.Core.BlockAccessLists;

/// <summary>
/// Per-account changes recorded at a single BAL index (i.e. one transaction). Each scalar field
/// (balance / nonce / code) collapses to a single optional value because at one index there can
/// only be one final value. Storage changes carry one <see cref="StorageChange"/> per slot.
/// </summary>
public class AccountChangesAtIndex(Address address)
{
    public Address Address { get; internal set; } = address;

    public BalanceChange? BalanceChange { get; internal set; }
    public NonceChange? NonceChange { get; internal set; }
    public CodeChange? CodeChange { get; internal set; }

    /// <summary>Physical existence after a mutation at this index, independently of EIP-161 emptiness.</summary>
    public bool? AccountExists { get; internal set; }

    /// <summary>How this index removed storage the account held before the block, which a block access list cannot express.</summary>
    public PreBlockStorageWipe PreBlockStorageWipe { get; internal set; }

    public UInt256? PreTxBalance { get; internal set; }
    /// <summary>The nonce before the transaction, or <see langword="null"/> until a nonce change records it.</summary>
    public ulong? PreTxNonce { get; internal set; }
    /// <summary>The code before the transaction, or <see langword="default"/> until a code change records it.</summary>
    public ReadOnlyMemory<byte> PreTxCode { get; internal set; }

    // One record per slot this index wrote or seeded: its change, if any, and its transaction prestate, so a write
    // resolves both with a single lookup. The records sit in a list, found through the index, so walking the changes
    // reads them in place.
    private readonly List<StorageSlot> _storageSlots = [];
    private readonly OptimizedDictionary<StorageSlotKey, int> _storageSlotIndex = [];
    // The record GetOrAddSlot last resolved: a contract writing one slot again and again skips the index. A hit needs the
    // full key to match. An index left over from before a reset meets the emptied list and fails the bounds check, and
    // that first miss overwrites it. The key's low limb sits beside it, so a different slot, which almost always differs
    // there, misses without reading the list.
    private int _lastSlot = -1;
    private ulong _lastSlotLowLimb;
    private int _storageChangeCount;
    private readonly HashSet<UInt256> _storageReads = [with(UInt256Comparer.GetOptimized())];
    private bool _storageReadsMayHoldChangedSlots;
    // The read AddStorageReadUnchecked recorded last, held out of the set: an SSTORE reads its slot just before it writes
    // it, and a write that changes the slot drops the read, so it never enters the set to leave it again. It counts as a
    // member: what reads the set, or removes a key that may be it, adds it first.
    private UInt256 _pendingRead;
    private bool _hasPendingRead;
    // Set once StorageReads hands out the set, until Reset: a caller may hold the set, so reads go straight into it.
    private bool _storageReadsExposed;

    /// <summary>The slots changed at this index, each with its change.</summary>
    public StorageChangeView StorageChanges => new(this);
    public int StorageChangeCount => _storageChangeCount;
    internal int StorageSlotIndexCapacity => _storageSlotIndex.Capacity;

    /// <summary>Slots read but not changed at this index.</summary>
    /// <remarks>The first access after <see cref="AddStorageReadUnchecked"/> compacts the set, so it is not safe for concurrent readers.</remarks>
    public HashSet<UInt256> StorageReads
    {
        get
        {
            AddPendingRead();
            _storageReadsExposed = true;
            if (_storageReadsMayHoldChangedSlots) RemoveChangedSlotsFromReads();
            return _storageReads;
        }
    }

    private void RemoveChangedSlotsFromReads()
    {
        _storageReadsMayHoldChangedSlots = false;
        foreach (KeyValuePair<UInt256, StorageChange> change in StorageChanges) _storageReads.Remove(change.Key);
    }

    private ref StorageSlot FindSlot(in UInt256 key)
    {
        ref int index = ref _storageSlotIndex.GetValueRefOrNullRef(StorageSlotKey.Of(in key));
        if (Unsafe.IsNullRef(ref index)) return ref Unsafe.NullRef<StorageSlot>();

        return ref CollectionsMarshal.AsSpan(_storageSlots)[index];
    }

    /// <summary>Resolves <paramref name="key"/> through <paramref name="hint"/> first, then as <see cref="GetOrAddSlot(in UInt256)"/>.</summary>
    /// <remarks>
    /// A record holds one key, so a hint whose record holds this key is the slot's, however old the hint. Any other
    /// hint misses and is replaced.
    /// </remarks>
    private ref StorageSlot GetOrAddSlot(in UInt256 key, ref int hint)
    {
        Span<StorageSlot> slots = CollectionsMarshal.AsSpan(_storageSlots);
        int at = hint;
        if ((uint)at < (uint)slots.Length && slots[at].Key == key) return ref slots[at];

        ref StorageSlot slot = ref GetOrAddSlot(in key);
        hint = _lastSlot;
        return ref slot;
    }

    private ref StorageSlot GetOrAddSlot(in UInt256 key)
    {
        if (key.u0 == _lastSlotLowLimb)
        {
            Span<StorageSlot> slots = CollectionsMarshal.AsSpan(_storageSlots);
            int last = _lastSlot;
            if ((uint)last < (uint)slots.Length && slots[last].Key == key) return ref slots[last];
        }

        ref int index = ref _storageSlotIndex.GetValueRefOrAddDefault(StorageSlotKey.Of(in key), out bool exists);
        if (!exists)
        {
            index = _storageSlots.Count;
            _storageSlots.Add(new StorageSlot { Key = key });
        }

        _lastSlot = index;
        _lastSlotLowLimb = key.u0;
        return ref CollectionsMarshal.AsSpan(_storageSlots)[index];
    }

    public bool HasStorageChange(in UInt256 key)
    {
        ref StorageSlot slot = ref FindSlot(in key);
        return !Unsafe.IsNullRef(ref slot) && slot.HasChange;
    }

    public void SetStorageChange(in UInt256 key, StorageChange storageChange)
    {
        ref StorageSlot slot = ref GetOrAddSlot(in key);
        if (!slot.HasChange)
        {
            slot.HasChange = true;
            _storageChangeCount++;
        }
        slot.Change = storageChange;
    }

    public bool RemoveStorageChange(in UInt256 key)
    {
        ref StorageSlot slot = ref FindSlot(in key);
        if (Unsafe.IsNullRef(ref slot) || !slot.HasChange) return false;

        // The record stays, empty if it holds no prestate either, so the index of every other record holds.
        slot.HasChange = false;
        slot.Change = default;
        _storageChangeCount--;
        return true;
    }

    /// <summary>Drops every storage change, keeping the slots' transaction prestate.</summary>
    public void ClearStorageChanges()
    {
        if (_storageChangeCount == 0) return;

        foreach (ref StorageSlot slot in CollectionsMarshal.AsSpan(_storageSlots))
        {
            slot.HasChange = false;
            slot.Change = default;
        }
        _storageChangeCount = 0;
    }

    public void AddStorageRead(in UInt256 key)
    {
        AddPendingRead();
        _storageReads.Add(key);
    }

    /// <summary>Records a read of <paramref name="key"/>, which may also have a change at this index.</summary>
    /// <remarks>
    /// Saves the change lookup on every read: a changed slot recorded here leaves the reads when
    /// <see cref="StorageReads"/> is next accessed, so EIP-7928 still lists it only as a change.
    /// </remarks>
    public void AddStorageReadUnchecked(in UInt256 key)
    {
        if (_storageReadsExposed)
        {
            AddReadOfSlotThatMayHaveChange(key);
            return;
        }

        AddPendingRead();
        _pendingRead = key;
        _hasPendingRead = true;
    }

    /// <summary>Moves the read <see cref="AddStorageReadUnchecked"/> holds back into the set.</summary>
    private void AddPendingRead()
    {
        if (!_hasPendingRead) return;

        _hasPendingRead = false;
        AddReadOfSlotThatMayHaveChange(_pendingRead);
    }

    private void AddReadOfSlotThatMayHaveChange(in UInt256 key)
    {
        if (_storageReads.Add(key) && _storageChangeCount != 0) _storageReadsMayHoldChangedSlots = true;
    }

    public bool RemoveStorageRead(in UInt256 key)
    {
        AddPendingRead();
        return _storageReads.Remove(key);
    }

    /// <summary>
    /// Records a write of <paramref name="after"/> over <paramref name="before"/> to <paramref name="key"/> at
    /// <paramref name="index"/>, with one lookup of the slot.
    /// </summary>
    /// <param name="key">The slot written.</param>
    /// <param name="before">The value the write replaces, which becomes the transaction prestate on the slot's first write.</param>
    /// <param name="after">The value written.</param>
    /// <param name="index">The block access list index of the write.</param>
    /// <param name="journalEpoch">The current snapshot epoch.</param>
    /// <param name="previous">The slot's change before this write, or <see langword="default"/> without one.</param>
    /// <param name="hadChange">Whether the slot had a change before this write.</param>
    /// <returns>Whether this snapshot epoch needs an undo record of <paramref name="previous"/>.</returns>
    /// <remarks>
    /// A write back to the transaction prestate drops the slot's change and lists it as a read, as EIP-7928 does.
    /// One undo per slot between snapshot boundaries also covers interleaved writes to other slots.
    /// </remarks>
    /// <param name="slotHint">The slot's record index a caller kept from an earlier write, updated to its current one.</param>
    internal bool RecordStorageWrite(in UInt256 key, in UInt256 before, in UInt256 after, uint index, ulong journalEpoch,
        out StorageChange previous, out bool hadChange, ref int slotHint)
    {
        ref StorageSlot slot = ref GetOrAddSlot(in key, ref slotHint);
        hadChange = slot.HasChange;
        previous = slot.Change;
        bool needsUndo = !slot.HasPreTx || slot.JournalEpoch != journalEpoch;
        if (!slot.HasPreTx)
        {
            slot.PreTx = before;
            slot.HasPreTx = true;
        }
        slot.JournalEpoch = journalEpoch;

        if (slot.PreTx != after)
        {
            slot.Change = new StorageChange(index, after);
            if (_hasPendingRead && _pendingRead == key) _hasPendingRead = false;
            if (!hadChange)
            {
                slot.HasChange = true;
                _storageChangeCount++;
                // An existing change already excludes this slot from the read set, or the next StorageReads access will.
                if (_storageReads.Count != 0) _storageReads.Remove(key);
            }
        }
        else
        {
            if (hadChange)
            {
                slot.HasChange = false;
                slot.Change = default;
                _storageChangeCount--;
            }
            if (!_hasPendingRead || _pendingRead != key) _storageReads.Add(key);
        }

        return needsUndo;
    }

    /// <summary>Records a slot's transaction prestate known before its first write, such as one hidden by a storage clear.</summary>
    /// <returns>Whether the slot had no prestate before.</returns>
    public bool SeedPreTxStorage(in UInt256 key, in UInt256 value)
    {
        ref StorageSlot slot = ref GetOrAddSlot(in key);
        if (slot.HasPreTx) return false;

        slot.PreTx = value;
        slot.HasPreTx = true;
        slot.JournalEpoch = ulong.MaxValue;
        return true;
    }

    /// <summary>Undoes <see cref="SeedPreTxStorage"/> for a slot.</summary>
    internal void RemovePreTxStorage(in UInt256 key)
    {
        ref StorageSlot slot = ref FindSlot(in key);
        slot.PreTx = default;
        slot.HasPreTx = false;
    }

    /// <summary>Reads the captured transaction-prestate value for a slot, if one was recorded this transaction.</summary>
    public bool TryGetPreTxStorage(in UInt256 key, out UInt256 value)
    {
        ref StorageSlot slot = ref FindSlot(in key);
        if (!Unsafe.IsNullRef(ref slot) && slot.HasPreTx)
        {
            value = slot.PreTx;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>What this index holds for one slot: its change and its transaction prestate, each when present.</summary>
    internal struct StorageSlot
    {
        public UInt256 Key;
        public StorageChange Change;
        public UInt256 PreTx;
        public ulong JournalEpoch;
        public bool HasChange;
        public bool HasPreTx;
    }

    /// <summary>The slots an <see cref="AccountChangesAtIndex"/> changed, each with its change.</summary>
    /// <remarks>A view over the live records: it reflects every later change and enumerates without allocating.</remarks>
    public readonly struct StorageChangeView : IEnumerable<KeyValuePair<UInt256, StorageChange>>
    {
        private readonly AccountChangesAtIndex _owner;

        internal StorageChangeView(AccountChangesAtIndex owner) => _owner = owner;

        public int Count => _owner._storageChangeCount;

        /// <summary>The capacity of the records behind the view, which also hold slots with only a prestate.</summary>
        internal int Capacity => _owner._storageSlots.Capacity;

        public StorageChange this[in UInt256 key] =>
            TryGetValue(in key, out StorageChange change) ? change : throw new KeyNotFoundException();

        public bool TryGetValue(in UInt256 key, out StorageChange change)
        {
            ref StorageSlot slot = ref _owner.FindSlot(in key);
            if (!Unsafe.IsNullRef(ref slot) && slot.HasChange)
            {
                change = slot.Change;
                return true;
            }

            change = default;
            return false;
        }

        public Enumerator GetEnumerator() => new(_owner._storageSlots);

        IEnumerator<KeyValuePair<UInt256, StorageChange>> IEnumerable<KeyValuePair<UInt256, StorageChange>>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public struct Enumerator : IEnumerator<KeyValuePair<UInt256, StorageChange>>
        {
            private readonly List<StorageSlot> _slots;
            private int _index;

            internal Enumerator(List<StorageSlot> slots)
            {
                _slots = slots;
                _index = -1;
            }

            public readonly KeyValuePair<UInt256, StorageChange> Current
            {
                get
                {
                    ref readonly StorageSlot slot = ref CollectionsMarshal.AsSpan(_slots)[_index];
                    return new(slot.Key, slot.Change);
                }
            }

            readonly object IEnumerator.Current => Current;

            public bool MoveNext()
            {
                ReadOnlySpan<StorageSlot> slots = CollectionsMarshal.AsSpan(_slots);
                while (++_index < slots.Length)
                {
                    if (slots[_index].HasChange) return true;
                }

                return false;
            }

            void IEnumerator.Reset() => _index = -1;

            public readonly void Dispose() { }
        }
    }

    public void Reset(Address address)
    {
        Address = address;
        BalanceChange = null;
        NonceChange = null;
        CodeChange = null;
        AccountExists = null;
        PreBlockStorageWipe = PreBlockStorageWipe.None;
        PreTxBalance = null;
        PreTxNonce = null;
        PreTxCode = default;
        // Most accounts a transaction touches hold no slots; skip the clear and trim calls for them.
        if (_storageSlots.Count != 0)
        {
            _storageSlotIndex.ClearAndTrim();
            _storageSlots.Clear();
            if (_storageSlots.Capacity > Collections.CollectionExtensions.DefaultTrimAboveCapacity)
                _storageSlots.Capacity = Collections.CollectionExtensions.DefaultTrimToCapacity;
        }

        _storageChangeCount = 0;
        if (_storageReads.Count != 0 || _storageReads.Capacity > Collections.CollectionExtensions.DefaultTrimAboveCapacity) _storageReads.ClearAndTrim();
        _storageReadsMayHoldChangedSlots = false;
        _hasPendingRead = false;
        _storageReadsExposed = false;
    }
}
