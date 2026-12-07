// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Resettables;
using Nethermind.Evm.Tracing.State;
using Nethermind.Int256;
using Nethermind.Logging;
#if ZK_EVM
using JournalPosition = nint;
#else
using JournalPosition = byte;
#endif

namespace Nethermind.State
{
    /// <summary>
    /// Contains common code for both Persistent and Transient storage providers
    /// </summary>
    internal abstract class PartialStorageProviderBase(ILogManager logManager)
    {
        /// <summary>Maps each journalled cell to its head, the index in <see cref="_changes"/> of its newest change.</summary>
        /// <remarks>
        /// Built only once the journal outgrows <see cref="SmallJournalSize"/> updates or a storage clear needs it. Most
        /// transactions write a handful of cells, and below that size scanning the journal finds a head for less than
        /// hashing the cell into the map, then removing it again at commit, costs.
        /// </remarks>
        protected readonly OptimizedDictionary<StorageCell, nint> _intraBlockCache = [];
        protected readonly ILogger _logger = logManager.GetClassLogger<PartialStorageProviderBase>();
        protected readonly List<Change> _changes = [with(Resettable.StartCapacity)];
        private int _protectedPosition = Resettable.EmptyPosition;
        private int _intraBlockCacheHighWater;
        // While false, _intraBlockCache is empty and the journal holds only updates, at most SmallJournalSize of them.
        private bool _headsIndexed;
        // Stands in for a map slot while the heads are unindexed: what is written to it is dropped, as a scan finds the head anew.
        private nint _unindexedHead;

        internal const int SmallJournalSize = 16;

        private const int CachedPositions = 128;

        [InlineArray(CachedPositions)]
        private struct JournalPositions
        {
            private JournalPosition _first;
        }

        private JournalPositions _positions;
        private nuint _largeSlot;
        private nint _largePosition = -1;

        // The last cell found absent from the journal, and the journal length then. Only an append can add the cell,
        // so the absence holds while the length is the same; a restore or reset forgets it.
        private StorageCell _journalMissCell;
        private int _journalMissCount = -1;

        // In a large journal, cache the last write or dictionary hit. The slot's low word rejects
        // misses before touching the journal. The full cell check handles collisions and position reuse.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref Change FindRememberedChange(in StorageCell cell, nint after, out nint position)
        {
            if (_changes.Count <= CachedPositions) position = _positions[(int)cell.Index.u0 & (CachedPositions - 1)];
            else
            {
                position = _largePosition;
                if ((nuint)cell.Index.u0 != _largeSlot) return ref Unsafe.NullRef<Change>();
            }
            Span<Change> changes = CollectionsMarshal.AsSpan(_changes);
            if (position > after && (nuint)position < (uint)changes.Length)
            {
                ref Change change = ref Unsafe.Add(ref MemoryMarshal.GetReference(changes), position);
                ref readonly StorageCell candidate = ref change.StorageCell;
                if (candidate.Address == cell.Address && candidate.Index.Equals(in cell.Index))
                {
                    Debug.Assert(LookUpHead(in cell) == position);
                    return ref change;
                }
            }

            return ref Unsafe.NullRef<Change>();
        }

        // stack of snapshot indexes on changes for start of each transaction
        // this is needed for OriginalValues for new transactions
        protected readonly Stack<int> _transactionChangesSnapshots = new();

        /// <summary>
        /// Get the storage value at the specified storage cell
        /// </summary>
        /// <param name="storageCell">Storage location</param>
        /// <param name="value">Value at cell</param>
        public void Get(in StorageCell storageCell, out UInt256 value) => GetCurrentValue(in storageCell, out value);

        /// <summary>
        /// Set the provided value to storage at the specified storage cell
        /// </summary>
        /// <param name="storageCell">Storage location</param>
        /// <param name="newValue">Value to store</param>
        public abstract void Set(in StorageCell storageCell, in UInt256 newValue);

        /// <summary>
        /// Creates a restartable snapshot.
        /// </summary>
        /// <param name="newTransactionStart"> Indicates new transaction will start here.</param>
        /// <returns>Snapshot index</returns>
        public int TakeSnapshot(bool newTransactionStart)
        {
            int position = _changes.Count - 1;
            _protectedPosition = position;
            if (_logger.IsTrace) Trace(position);
            if (newTransactionStart && position != Resettable.EmptyPosition)
            {
                _transactionChangesSnapshots.Push(position);
            }

            return position;

            // Keeps the interpolated string handler out of the inlinable snapshot path.
            [MethodImpl(MethodImplOptions.NoInlining)]
            void Trace(int snapshot) => _logger.Trace($"Storage snapshot {snapshot}");
        }

        /// <summary>
        /// Restore the state to the provided snapshot
        /// </summary>
        /// <param name="snapshot">Snapshot index</param>
        /// <exception cref="InvalidOperationException">Throws exception if snapshot is invalid</exception>
        public void Restore(int snapshot)
        {
            if (_logger.IsTrace) TraceRestore(snapshot);

            int currentPosition = _changes.Count - 1;
            if (snapshot > currentPosition)
            {
                ThrowCannotRestore(snapshot, currentPosition);
            }

            _protectedPosition = snapshot;
            _largePosition = -1;
            _journalMissCount = -1;
            if (snapshot == currentPosition)
            {
                return;
            }

            if (snapshot == Resettable.EmptyPosition)
            {
                RestoreStorageClears();
                ResetJournal(trim: false);
                return;
            }

            if (_headsIndexed)
            {
                if (_intraBlockCache.Count > _intraBlockCacheHighWater) _intraBlockCacheHighWater = _intraBlockCache.Count;

                ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes);
                for (int i = 0; i < currentPosition - snapshot; i++)
                {
                    int position = currentPosition - i;
                    ref readonly Change change = ref changes[position];
                    if (change.ChangeType == StorageChangeType.StorageClear)
                    {
                        RestoreStorageClear(change.PrevIdx);
                        continue;
                    }

                    if (change.PrevIdx == -1)
                    {
                        if (!_intraBlockCache.Remove(change.StorageCell, out nint removed) || removed != position)
                            ThrowInvalidHead(in change.StorageCell, position);
                    }
                    else
                    {
                        ref nint head = ref _intraBlockCache.GetValueRefOrNullRef(change.StorageCell);
                        if (Unsafe.IsNullRef(ref head) || head != position)
                            ThrowInvalidHead(in change.StorageCell, position);

                        head = (nint)(uint)change.PrevIdx;
                    }
                }
            }

            CollectionsMarshal.SetCount(_changes, snapshot + 1);

            while (_transactionChangesSnapshots.TryPeek(out int lastOriginalSnapshot) && lastOriginalSnapshot > snapshot)
            {
                _transactionChangesSnapshots.Pop();
            }

            // Keeps the interpolated string handler out of the inlinable restore path.
            [MethodImpl(MethodImplOptions.NoInlining)]
            void TraceRestore(int snapshot) => _logger.Trace($"Restoring storage snapshot {snapshot}");
        }

        [DoesNotReturn, StackTraceHidden]
        private void ThrowCannotRestore(int snapshot, int currentPosition) =>
            throw new InvalidOperationException($"{GetType().Name} tried to restore snapshot {snapshot} beyond current position {currentPosition}");

        private static void ThrowInvalidHead(in StorageCell cell, int position) =>
            throw new InvalidOperationException($"Expected the journal head for {cell} at position {position}.");

        /// <summary>
        /// Commit persistent storage
        /// </summary>
        /// <param name="stateTracer">State tracer</param>
        public virtual void Commit(IStorageTracer tracer)
        {
            if (_changes.Count == 0)
            {
                if (_logger.IsTrace) _logger.Trace("No storage changes to commit");
            }
            else
            {
                CommitCore(tracer);
            }
        }

        /// <summary>
        /// Called by Commit
        /// Used for storage-specific logic
        /// </summary>
        /// <param name="tracer">Storage tracer</param>
        protected virtual void CommitCore(IStorageTracer tracer) => ResetJournal(trim: true);

        /// <summary>
        /// Reset the storage state
        /// </summary>
        public virtual void Reset(bool resetBlockChanges = true) => ResetJournal(trim: true);

        private void ResetJournal(bool trim)
        {
            if (_logger.IsTrace) _logger.Trace("Resetting storage");

            if (_headsIndexed)
            {
                ClearIntraBlockCache(trim);
                _headsIndexed = false;
            }
            else if (trim && _intraBlockCache.Capacity > Core.Collections.CollectionExtensions.DefaultTrimAboveCapacity)
            {
                // A restore emptying the journal leaves the map grown but unindexed; trim it as committing it indexed would.
                FullyClearIntraBlockCache(trim: true);
            }

            _changes.Clear();
            _largePosition = -1;
            _journalMissCount = -1;
            _protectedPosition = Resettable.EmptyPosition;
            _transactionChangesSnapshots.Clear();
        }

        private void ClearIntraBlockCache(bool trim)
        {
            int highWater = Math.Max(_intraBlockCacheHighWater, _intraBlockCache.Count);
            _intraBlockCacheHighWater = highWater;
            if (!Core.Collections.CollectionExtensions.IsSparseForRemoval(highWater, _intraBlockCache.Capacity))
            {
                FullyClearIntraBlockCache(trim);
                return;
            }

            ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes);
            for (int i = changes.Length - 1; i >= 0; i--)
            {
                ref readonly Change change = ref changes[i];
                if (change.PrevIdx == -1 && change.ChangeType == StorageChangeType.Update) _intraBlockCache.Remove(change.StorageCell);
            }

            Debug.Assert(_intraBlockCache.Count == 0, "Every cached cell has an update without a previous one.");
            if (_intraBlockCache.Count != 0) FullyClearIntraBlockCache(trim);
        }

        private void FullyClearIntraBlockCache(bool trim)
        {
            if (trim)
            {
                _intraBlockCache.ClearAndTrim();
                _intraBlockCacheHighWater = 0;
            }
            else
            {
                _intraBlockCache.Clear();
            }
        }

        /// <summary>
        /// Attempt to get the current value at the storage cell
        /// </summary>
        /// <param name="storageCell">Storage location</param>
        /// <param name="value">Resulting value</param>
        /// <returns>True if value has been set</returns>
        protected bool TryGetCachedValue(in StorageCell storageCell, out UInt256 value)
        {
            ref Change head = ref FindJournalHead(in storageCell, out _);
            if (!Unsafe.IsNullRef(ref head))
            {
                value = head.Value;
                return true;
            }

            value = default;
            return false;
        }

        protected ref Change FindJournalHead(in StorageCell storageCell, out nint position)
        {
            if (_changes.Count != 0)
            {
                ref Change remembered = ref FindRememberedChange(in storageCell, -1, out position);
                if (!Unsafe.IsNullRef(ref remembered)) return ref remembered;

                position = LookUpHead(in storageCell);
                if (position != -1)
                {
                    RememberPosition(in storageCell, position);
                    return ref CollectionsMarshal.AsSpan(_changes)[(int)(uint)position];
                }
            }

            RememberJournalMiss(in storageCell);
            position = -1;
            return ref Unsafe.NullRef<Change>();
        }

        /// <summary>Whether the journal holds a head, a cell's newest change.</summary>
        /// <remarks>Unindexed, the journal holds only updates, so any entry is a head or leads to one.</remarks>
        protected bool HasJournalHeads => _headsIndexed ? _intraBlockCache.Count != 0 : _changes.Count != 0;

        /// <summary>Returns the journal position of the head of <paramref name="cell"/>, or -1 when the journal holds no change to it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private nint LookUpHead(in StorageCell cell)
        {
            if (!_headsIndexed) return ScanForHead(in cell);

            ref nint head = ref _intraBlockCache.GetValueRefOrNullRef(cell);
            return Unsafe.IsNullRef(ref head) ? -1 : head;
        }

        /// <summary>Finds the head of <paramref name="cell"/> in an unindexed journal: its newest change, as each change outdates the ones before it.</summary>
        private int ScanForHead(in StorageCell cell)
        {
            Debug.Assert(!_headsIndexed);
            ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes);
            for (int i = changes.Length - 1; i >= 0; i--)
            {
                ref readonly StorageCell candidate = ref changes[i].StorageCell;
                if (candidate.Index.Equals(in cell.Index) && candidate.Address == cell.Address) return i;
            }

            return -1;
        }

        /// <summary>Returns the head slot of <paramref name="cell"/>, which <see cref="PushUpdate"/> takes, adding an empty one when the cell has no change.</summary>
        /// <remarks>Unindexed, the slot is a stand-in that only carries the head found to <see cref="PushUpdate"/>.</remarks>
        protected ref nint GetHeadRefOrAddDefault(in StorageCell cell, out bool exists)
        {
            if (_headsIndexed) return ref _intraBlockCache.GetValueRefOrAddDefault(cell, out exists);

            int head = ScanForHead(in cell);
            exists = head != -1;
            _unindexedHead = exists ? head : 0;
            return ref _unindexedHead;
        }

        /// <summary>Returns the head slot of <paramref name="cell"/>, or a null reference when the cell has no change.</summary>
        /// <inheritdoc cref="GetHeadRefOrAddDefault" path="/remarks"/>
        protected ref nint FindHeadRef(in StorageCell cell)
        {
            if (_headsIndexed) return ref _intraBlockCache.GetValueRefOrNullRef(cell);

            int head = ScanForHead(in cell);
            if (head == -1) return ref Unsafe.NullRef<nint>();
            _unindexedHead = head;
            return ref _unindexedHead;
        }

        /// <summary>Whether <see cref="_intraBlockCache"/> holds the heads; otherwise <see cref="GetUnindexedHeads"/> lists them.</summary>
        protected bool HeadsIndexed => _headsIndexed;

        /// <summary>Lists the heads of an unindexed journal in the order the index enumerates them: by each cell's first change.</summary>
        /// <param name="heads">At least <see cref="SmallJournalSize"/> long.</param>
        /// <returns>The number of heads written to <paramref name="heads"/>.</returns>
        [SkipLocalsInit]
        protected int GetUnindexedHeads(Span<int> heads)
        {
            Debug.Assert(!_headsIndexed);
            ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes);
            // The entry in heads of the cell each change belongs to; a change's previous one comes before it.
            Span<byte> cellOf = stackalloc byte[SmallJournalSize];
            int count = 0;
            for (int i = 0; i < changes.Length; i++)
            {
                int previous = changes[i].PrevIdx;
                int cell = previous == -1 ? count++ : cellOf[previous];
                cellOf[i] = (byte)cell;
                heads[cell] = i;
            }

            return count;
        }

        /// <summary>Builds <see cref="_intraBlockCache"/> from the journal, adding cells in the order of their first change.</summary>
        /// <remarks>
        /// That is the order a map kept from the start enumerates them in too: restores only ever remove the newest
        /// cells, so the slots they free are refilled in order.
        /// </remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        protected void EnsureHeadsIndexed()
        {
            if (_headsIndexed) return;

            Debug.Assert(_intraBlockCache.Count == 0);
            ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes);
            for (int i = 0; i < changes.Length; i++)
            {
                _intraBlockCache[changes[i].StorageCell] = i;
            }

            _headsIndexed = true;
        }

        /// <summary>Records that the journal holds no entry for <paramref name="storageCell"/>.</summary>
        /// <remarks>
        /// Only a journal that spans transactions, as in block building, has a transaction snapshot; without one the
        /// original never reads the journal, so nothing is recorded.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected void RememberJournalMiss(in StorageCell storageCell)
        {
            if (_transactionChangesSnapshots.Count == 0) return;
            _journalMissCell = storageCell;
            _journalMissCount = _changes.Count;
        }

        /// <summary>Whether the journal is known to hold no entry for <paramref name="storageCell"/>.</summary>
        protected bool IsKnownJournalMiss(in StorageCell storageCell) =>
            _journalMissCount == _changes.Count && _journalMissCell.Index.Equals(in storageCell.Index)
            && _journalMissCell.Address == storageCell.Address;

        /// <summary>
        /// Get the current value at the specified location
        /// </summary>
        /// <param name="storageCell">Storage location</param>
        /// <param name="value">Value at location</param>
        protected abstract void GetCurrentValue(in StorageCell storageCell, out UInt256 value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected bool TryCoalesceUpdate(in StorageCell cell, in UInt256 value)
        {
            ref Change remembered = ref FindRememberedChange(in cell, _protectedPosition, out _);
            if (Unsafe.IsNullRef(ref remembered)) return false;
            remembered.Value = value;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RememberPosition(in StorageCell cell, nint position)
        {
            if (_changes.Count <= CachedPositions) _positions[(int)cell.Index.u0 & (CachedPositions - 1)] = (JournalPosition)position;
            else
            {
                _largePosition = position;
                _largeSlot = (nuint)cell.Index.u0;
            }
        }

        protected void PushUpdate(in StorageCell cell, in UInt256 value, ref nint head, bool exists)
        {
            int prevIdx = exists ? (int)(uint)head : -1;

            if (prevIdx > _protectedPosition)
            {
                // No snapshot can observe the intermediate value of this entry.
                RememberPosition(in cell, (nint)(uint)prevIdx);
                CollectionsMarshal.AsSpan(_changes)[prevIdx].Value = value;
                return;
            }

            // The first write to a cell in a tx (head at or before the tx boundary) captures the
            // overwritten value as the tx original; later writes carry it forward.
            int currentSnapshot = _transactionChangesSnapshots.TryPeek(out int s) ? s : Resettable.EmptyPosition;
            bool firstWriteThisTx = !exists || head <= currentSnapshot;
            int originalIdx = firstWriteThisTx ? prevIdx : CollectionsMarshal.AsSpan(_changes)[(int)(uint)head].OriginalIdx;

            int index = _changes.Count;
            head = (nint)(uint)index;
            CollectionsMarshal.SetCount(_changes, index + 1);
            CollectionsMarshal.AsSpan(_changes)[index].SetUpdate(in cell, in value, prevIdx, originalIdx);
            RememberPosition(in cell, (nint)(uint)index);
            if (!_headsIndexed && index >= SmallJournalSize) EnsureHeadsIndexed();
        }

        protected void PushStorageClear(int journalIndex)
        {
            Debug.Assert(_headsIndexed, "An unindexed journal holds only updates.");
            StorageCell marker = default;
            _changes.Add(new Change(in marker, UInt256.Zero, StorageChangeType.StorageClear, journalIndex, -1));
            _protectedPosition = _changes.Count - 1;
        }

        protected virtual void RestoreStorageClears() { }

        protected virtual void RestoreStorageClear(int journalIndex) =>
            throw new InvalidOperationException($"{GetType().Name} cannot restore storage clear journal entry {journalIndex}");

        /// <summary>
        /// Clear all storage at specified address
        /// </summary>
        /// <param name="address">Contract address</param>
        public virtual void ClearStorage(Address address)
        {
            if (_changes.Count == 0) return;
            // Pushes below must keep the heads current, which the stand-in slots of an unindexed journal do not.
            EnsureHeadsIndexed();

            // We are setting cached values to zero so we do not use previously set values
            // when the contract is revived with CREATE2 inside the same block.
            // Clearing existing entries never adds or removes keys, so enumeration remains valid.
            foreach (StorageCell cell in _intraBlockCache.Keys)
            {
                if (cell.Address == address)
                {
                    ref nint head = ref _intraBlockCache.GetValueRefOrNullRef(cell);
                    ClearSlot(in cell, ref head, exists: true);
                }
            }
        }

        protected virtual void ClearSlot(in StorageCell cell, ref nint head, bool exists) =>
            PushUpdate(in cell, UInt256.Zero, ref head, exists);

        /// <summary>
        /// Used for tracking each change to storage
        /// </summary>
        protected struct Change(in StorageCell storageCell, in UInt256 value, StorageChangeType changeType, int prevIdx, int originalIdx)
        {
            public StorageCell StorageCell = storageCell;
            public UInt256 Value = value;
            public StorageChangeType ChangeType = changeType;

            /// <summary>
            /// Index into <c>_changes</c> of the previous change for the same cell, or the derived
            /// provider's clear journal for <see cref="StorageChangeType.StorageClear"/>.
            /// </summary>
            public int PrevIdx = prevIdx;

            /// <summary>
            /// Index into <c>_changes</c> of this cell's value at the transaction's start (its EIP-2200
            /// "original"), or -1 when that is the block-level value in <c>_originalValues</c>. Carried
            /// forward on later same-tx writes so <see cref="PersistentStorageProvider.GetOriginal"/> is O(1).
            /// </summary>
            public int OriginalIdx = originalIdx;

            public readonly bool IsNull => ChangeType == StorageChangeType.Null;

            /// <summary>Overwrites this entry in place with an update of <paramref name="storageCell"/> to <paramref name="value"/>.</summary>
            public void SetUpdate(in StorageCell storageCell, in UInt256 value, int prevIdx, int originalIdx)
            {
                StorageCell = storageCell;
                Value = value;
                ChangeType = StorageChangeType.Update;
                PrevIdx = prevIdx;
                OriginalIdx = originalIdx;
            }
        }

        protected enum StorageChangeType
        {
            Null,
            Update,
            StorageClear,
        }
    }
}
