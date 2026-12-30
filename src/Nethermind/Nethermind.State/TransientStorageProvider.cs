// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.State
{
    /// <summary>
    /// EIP-1153 provides a transient store for contracts that doesn't persist
    /// storage across calls. Reverts will rollback any transient state changes.
    /// </summary>
    internal sealed class TransientStorageProvider(ILogManager logManager) : PartialStorageProviderBase(logManager)
    {

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override void Set(in StorageCell cell, in UInt256 value)
        {
            if (TryCoalesceUpdate(in cell, in value)) return;
            if (value.IsZero)
            {
                SetZero(in cell);
                return;
            }

            ref nint head = ref _intraBlockCache.GetValueRefOrAddDefault(cell, out bool exists);
            if (exists && value == CollectionsMarshal.AsSpan(_changes)[(int)(uint)head].Value) return;
            PushUpdate(in cell, in value, ref head, exists);
        }

        /// <remarks>An absent cell already reads zero, so only a present non-zero cell is journaled.</remarks>
        private void SetZero(in StorageCell cell)
        {
            if (_intraBlockCache.Count == 0) return;
            ref nint head = ref _intraBlockCache.GetValueRefOrNullRef(cell);
            if (Unsafe.IsNullRef(ref head) || CollectionsMarshal.AsSpan(_changes)[(int)(uint)head].Value.IsZero) return;
            PushUpdate(in cell, in UInt256.Zero, ref head, exists: true);
        }

        protected override void ClearSlot(in StorageCell cell, ref nint head, bool exists)
        {
            if (!CollectionsMarshal.AsSpan(_changes)[(int)(uint)head].Value.IsZero) base.ClearSlot(in cell, ref head, exists);
        }

        /// <summary>
        /// Get the storage value at the specified storage cell
        /// </summary>
        /// <param name="storageCell">Storage location</param>
        /// <param name="value">Value at cell</param>
        protected override void GetCurrentValue(in StorageCell storageCell, out UInt256 value) =>
            TryGetCachedValue(in storageCell, out value);
    }
}
