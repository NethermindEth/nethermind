// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        protected readonly OptimizedDictionary<StorageCell, nint> _intraBlockCache = [];
        protected readonly ILogger _logger = logManager.GetClassLogger<PartialStorageProviderBase>();
        protected readonly List<Change> _changes = [with(Resettable.StartCapacity)];
        private int _protectedPosition = Resettable.EmptyPosition;
        private int _intraBlockCacheHighWater;
        private readonly OptimizedDictionary<AddressAsKey, int> _lastCellByAddress = [];
        private readonly List<(int Position, int Previous)> _cellLinks = [];
        private int _indexedChanges;
        private bool _indexOnNextClear;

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
                    Debug.Assert(_intraBlockCache.TryGetValue(cell, out nint head) && head == position);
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
            if (_logger.IsTrace) _logger.Trace($"Storage snapshot {position}");
            if (newTransactionStart && position != Resettable.EmptyPosition)
            {
                _transactionChangesSnapshots.Push(position);
            }

            return position;
        }

        /// <summary>
        /// Restore the state to the provided snapshot
        /// </summary>
        /// <param name="snapshot">Snapshot index</param>
        /// <exception cref="InvalidOperationException">Throws exception if snapshot is invalid</exception>
        public void Restore(int snapshot)
        {
            if (_logger.IsTrace) _logger.Trace($"Restoring storage snapshot {snapshot}");

            int currentPosition = _changes.Count - 1;
            if (snapshot > currentPosition)
            {
                throw new InvalidOperationException($"{GetType().Name} tried to restore snapshot {snapshot} beyond current position {currentPosition}");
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

            if (_indexedChanges > snapshot + 1) RestoreCellIndex(snapshot);
            CollectionsMarshal.SetCount(_changes, snapshot + 1);

            while (_transactionChangesSnapshots.TryPeek(out int lastOriginalSnapshot) && lastOriginalSnapshot > snapshot)
            {
                _transactionChangesSnapshots.Pop();
            }
        }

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

            _indexOnNextClear = false;
            if (_indexedChanges != 0)
            {
                _lastCellByAddress.ClearAndTrim();
                _cellLinks.Clear();
                if (_cellLinks.Capacity > Core.Collections.CollectionExtensions.DefaultTrimAboveCapacity) _cellLinks.Capacity = 0;
                _indexedChanges = 0;
            }
            ClearIntraBlockCache(trim);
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

                ref nint head = ref _intraBlockCache.GetValueRefOrNullRef(storageCell);
                if (!Unsafe.IsNullRef(ref head))
                {
                    position = head;
                    RememberPosition(in storageCell, position);
                    return ref CollectionsMarshal.AsSpan(_changes)[(int)(uint)position];
                }
            }

            RememberJournalMiss(in storageCell);
            position = -1;
            return ref Unsafe.NullRef<Change>();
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
        }

        protected void PushStorageClear(int journalIndex)
        {
            StorageCell marker = default;
            _changes.Add(new Change(in marker, UInt256.Zero, StorageChangeType.StorageClear, journalIndex, -1));
            _protectedPosition = _changes.Count - 1;
        }

        protected virtual void RestoreStorageClears() { }

        protected virtual void RestoreStorageClear(int journalIndex) =>
            throw new InvalidOperationException($"{GetType().Name} cannot restore storage clear journal entry {journalIndex}");

        /// <summary>
        /// Clear cached values so a contract revived with CREATE2 in the same block cannot read them.
        /// </summary>
        /// <param name="address">Contract address</param>
        public virtual void ClearStorage(Address address)
        {
            if (_intraBlockCache.Count == 0) return;

            // Scanning costs less than building links for a single clear or a dense address.
            // After a sparse clear, index the journal on the next clear in this round.
            if (!_indexOnNextClear)
            {
                int cleared = 0;
                foreach (StorageCell cell in _intraBlockCache.Keys)
                {
                    if (cell.Address != address) continue;
                    ref nint head = ref _intraBlockCache.GetValueRefOrNullRef(cell);
                    ClearSlot(in cell, ref head, exists: true);
                    cleared++;
                }

                _indexOnNextClear = cleared <= Math.Max(_intraBlockCache.Count, _intraBlockCacheHighWater) / 2;
                return;
            }

            ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes);
            for (; _indexedChanges < changes.Length; _indexedChanges++)
            {
                ref readonly Change change = ref changes[_indexedChanges];
                if (change.PrevIdx != -1 || change.ChangeType != StorageChangeType.Update) continue;

                ref int last = ref _lastCellByAddress.GetValueRefOrAddDefault(change.StorageCell.Address, out bool exists);
                _cellLinks.Add((_indexedChanges, exists ? last : -1));
                last = _cellLinks.Count - 1;
            }

            if (!_lastCellByAddress.TryGetValue(address, out int link)) return;
            while (link >= 0)
            {
                (int position, int previous) = _cellLinks[link];
                StorageCell cell = _changes[position].StorageCell;
                ref nint head = ref _intraBlockCache.GetValueRefOrNullRef(cell);
                ClearSlot(in cell, ref head, exists: true);
                link = previous;
            }
        }

        private void RestoreCellIndex(int snapshot)
        {
            while (_cellLinks.Count > 0 && _cellLinks[^1].Position > snapshot)
            {
                (int position, int previous) = _cellLinks[^1];
                Address address = _changes[position].StorageCell.Address;
                if (previous < 0) _lastCellByAddress.Remove(address);
                else _lastCellByAddress[address] = previous;
                _cellLinks.RemoveAt(_cellLinks.Count - 1);
            }
            _indexedChanges = snapshot + 1;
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
