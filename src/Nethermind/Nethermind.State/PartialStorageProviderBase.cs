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

namespace Nethermind.State
{
    /// <summary>
    /// Contains common code for both Persistent and Transient storage providers
    /// </summary>
    internal abstract class PartialStorageProviderBase(ILogManager logManager)
    {
        protected readonly OptimizedDictionary<StorageCell, HeadChange> _intraBlockCache = [];
        protected readonly ILogger _logger = logManager.GetClassLogger<PartialStorageProviderBase>();
        protected readonly List<Change> _changes = [with(Resettable.StartCapacity)];
        private int _protectedPosition = Resettable.EmptyPosition;
        private int _intraBlockCacheHighWater;

        /// <summary>The journal entry heading the change chain of the cell written last, or -1.</summary>
        /// <remarks>
        /// A read-modify-write of one slot looks its cell up several times: the read, the current and original values
        /// the SSTORE charge needs, and the write. The entry answers all but the write with a cell compare instead of
        /// hashing the 52-byte cell. It stays the cell's head until the next write moves it, which
        /// <see cref="PushUpdate(in StorageCell, in UInt256, ref HeadChange, bool)"/> records, or a restore or reset
        /// shrinks the journal, which forgets it.
        /// </remarks>
        private int _lastWrittenIdx = -1;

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
        public virtual void Set(in StorageCell storageCell, in UInt256 newValue) => PushUpdate(in storageCell, newValue);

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
            if (snapshot == currentPosition)
            {
                return;
            }

            _lastWrittenIdx = -1;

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

                ref HeadChange head = ref _intraBlockCache.GetValueRefOrNullRef(change.StorageCell);
                if (Unsafe.IsNullRef(ref head))
                {
                    throw new InvalidOperationException($"Missing head entry for {change.StorageCell} at position {position}");
                }

                if (head.CurrentIdx != position)
                {
                    throw new InvalidOperationException($"Expected checked value {head.CurrentIdx} to be equal to {currentPosition} - {i}");
                }

                if (change.PrevIdx != -1)
                {
                    ref readonly Change previous = ref changes[change.PrevIdx];
                    head = new HeadChange(previous.Value, change.PrevIdx, previous.OriginalIdx);
                }
                else
                {
                    _intraBlockCache.Remove(change.StorageCell);
                }
            }

            CollectionsMarshal.SetCount(_changes, snapshot + 1);

            while (_transactionChangesSnapshots.TryPeek(out int lastOriginalSnapshot) && lastOriginalSnapshot > snapshot)
            {
                _transactionChangesSnapshots.Pop();
            }

        }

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
        protected virtual void CommitCore(IStorageTracer tracer) => Reset();

        /// <summary>
        /// Reset the storage state
        /// </summary>
        public virtual void Reset(bool resetBlockChanges = true) => Reset();

        private void Reset()
        {
            if (_logger.IsTrace) _logger.Trace("Resetting storage");

            ClearIntraBlockCache();
            _changes.Clear();
            _lastWrittenIdx = -1;
            _protectedPosition = Resettable.EmptyPosition;
            _transactionChangesSnapshots.Clear();
        }

        private void ClearIntraBlockCache()
        {
            int highWater = Math.Max(_intraBlockCacheHighWater, _intraBlockCache.Count);
            if (!Core.Collections.CollectionExtensions.IsSparseForRemoval(highWater, _intraBlockCache.Capacity))
            {
                FullyClearIntraBlockCache();
                return;
            }

            _intraBlockCacheHighWater = highWater;
            ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes);
            for (int i = changes.Length - 1; i >= 0; i--)
            {
                ref readonly Change change = ref changes[i];
                if (change.PrevIdx == -1 && change.ChangeType == StorageChangeType.Update) _intraBlockCache.Remove(change.StorageCell);
            }

            Debug.Assert(_intraBlockCache.Count == 0, "Every cached cell has an update without a previous one.");
            if (_intraBlockCache.Count != 0) FullyClearIntraBlockCache();
        }

        private void FullyClearIntraBlockCache()
        {
            _intraBlockCache.ClearAndTrim();
            _intraBlockCacheHighWater = 0;
        }

        /// <summary>
        /// Attempt to get the current value at the storage cell
        /// </summary>
        /// <param name="storageCell">Storage location</param>
        /// <param name="value">Resulting value</param>
        /// <returns>True if value has been set</returns>
        protected bool TryGetCachedValue(in StorageCell storageCell, out UInt256 value)
        {
            if (IsLastWritten(in storageCell, out int lastWritten))
            {
                value = CollectionsMarshal.AsSpan(_changes)[lastWritten].Value;
                return true;
            }

            // If the cache is completely empty (no writes or reads yet this transaction),
            // skip hashing the 52-byte cell.
            if (_intraBlockCache.Count != 0)
            {
                ref HeadChange head = ref _intraBlockCache.GetValueRefOrNullRef(storageCell);
                if (!Unsafe.IsNullRef(ref head))
                {
                    value = head.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        /// <summary>Whether <paramref name="storageCell"/> is the cell written last, and if so the journal entry heading its chain.</summary>
        /// <remarks>That entry holds what the cell's <see cref="HeadChange"/> does: its value and original index.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected bool IsLastWritten(in StorageCell storageCell, out int index)
        {
            index = _lastWrittenIdx;
            bool isLastWritten = index >= 0 && CollectionsMarshal.AsSpan(_changes)[index].StorageCell.Equals(storageCell);
            Debug.Assert(!isLastWritten || _intraBlockCache.TryGetValue(storageCell, out HeadChange head) && head.CurrentIdx == index,
                "The cell written last must head its change chain at the remembered journal index.");
            return isLastWritten;
        }

        /// <summary>
        /// Get the current value at the specified location
        /// </summary>
        /// <param name="storageCell">Storage location</param>
        /// <param name="value">Value at location</param>
        protected abstract void GetCurrentValue(in StorageCell storageCell, out UInt256 value);

        /// <summary>
        /// Update the storage cell with provided value
        /// </summary>
        /// <param name="cell">Storage location</param>
        /// <param name="value">Value to set</param>
        private void PushUpdate(in StorageCell cell, in UInt256 value)
        {
            // Overwrites the head in place, never removes+re-adds — ClearStorage relies on this
            // to legally clear slots while enumerating _intraBlockCache.
            ref HeadChange head = ref _intraBlockCache.GetValueRefOrAddDefault(cell, out bool exists);
            PushUpdate(in cell, value, ref head, exists);
        }

        protected void PushUpdate(in StorageCell cell, in UInt256 value, ref HeadChange head, bool exists)
        {
            int prevIdx = exists ? head.CurrentIdx : -1;

            if (prevIdx > _protectedPosition)
            {
                // No snapshot can observe the intermediate value of this entry.
                CollectionsMarshal.AsSpan(_changes)[prevIdx].Value = value;
                head.Value = value;
                _lastWrittenIdx = prevIdx;
                return;
            }

            // The first write to a cell in a tx (head at or before the tx boundary) captures the
            // overwritten value as the tx original; later writes carry it forward.
            int currentSnapshot = _transactionChangesSnapshots.TryPeek(out int s) ? s : Resettable.EmptyPosition;
            bool firstWriteThisTx = !exists || head.CurrentIdx <= currentSnapshot;
            int originalIdx = firstWriteThisTx ? prevIdx : head.OriginalIdx;

            int index = _changes.Count;
            head.Set(value, index, originalIdx);
            CollectionsMarshal.SetCount(_changes, index + 1);
            CollectionsMarshal.AsSpan(_changes)[index].SetUpdate(in cell, in value, prevIdx, originalIdx);
            _lastWrittenIdx = index;
        }

        protected void PushStorageClear(int journalIndex)
        {
            StorageCell marker = default;
            _changes.Add(new Change(in marker, UInt256.Zero, StorageChangeType.StorageClear, journalIndex, -1));
            _protectedPosition = _changes.Count - 1;
        }

        protected virtual void RestoreStorageClear(int journalIndex) =>
            throw new InvalidOperationException($"{GetType().Name} cannot restore storage clear journal entry {journalIndex}");

        /// <summary>
        /// Clear all storage at specified address
        /// </summary>
        /// <param name="address">Contract address</param>
        public virtual void ClearStorage(Address address)
        {
            // We are setting cached values to zero so we do not use previously set values
            // when the contract is revived with CREATE2 inside the same block.
            // Clearing existing entries never adds or removes keys, so enumeration remains valid.
            foreach (StorageCell cell in _intraBlockCache.Keys)
            {
                if (cell.Address == address)
                {
                    ref HeadChange head = ref _intraBlockCache.GetValueRefOrNullRef(cell);
                    ClearSlot(in cell, ref head, exists: true);
                }
            }
        }

        protected virtual void ClearSlot(in StorageCell cell, ref HeadChange head, bool exists) =>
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
            /// <remarks><inheritdoc cref="HeadChange.Set" path="/remarks"/></remarks>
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

        /// <summary>
        /// Head of a cell's change chain, with the newest value and original-index inlined so reads
        /// and <see cref="PersistentStorageProvider.GetOriginal"/> resolve with a single lookup.
        /// </summary>
        protected struct HeadChange(in UInt256 value, int currentIdx, int originalIdx)
        {
            public UInt256 Value = value;
            public int CurrentIdx { readonly get; private set; } = currentIdx;
            public int OriginalIdx { readonly get; private set; } = originalIdx;

            /// <summary>Overwrites the head in place.</summary>
            /// <remarks>
            /// Assigning a new head through a ref builds it in a temporary and block-copies it, which the guest
            /// does through corelib's out-of-line <c>Memmove</c>; field stores move the words directly.
            /// </remarks>
            public void Set(in UInt256 value, int currentIdx, int originalIdx)
            {
                Value = value;
                CurrentIdx = currentIdx;
                OriginalIdx = originalIdx;
            }
        }
    }
}
