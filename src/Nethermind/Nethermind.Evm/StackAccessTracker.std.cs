// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;

namespace Nethermind.Evm;

public partial struct StackAccessTracker
{
    private sealed partial class TrackingState
    {
        // Rented once per top-level execution, not per frame, so one slot per thread is the whole win;
        // the collections a returned state keeps sized would otherwise be retained a slot at a time.
        private static readonly EvmObjectPool<TrackingState> _trackerPool = new(localCapacity: 1);

        [InlineArray(16)]
        private struct AddressHints
        {
            private Address? _first;
        }

        // A duplicate enables the address hints. Reverts and direct journal clears invalidate them.
        private AddressHints _addressHints;
        private Address? _lastAddressHit;
        private ulong _addressVersion;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool WarmUpAddress(Address address)
        {
            if (_lastAddressHit is { } last && _addressVersion == AccessedAddresses.RemovalVersion &&
                (ReferenceEquals(last, address) || ReferenceEquals(_addressHints[address.Bytes[Address.Size - 1] & 15], address))) return false;
            return WarmUpAddressInJournal(address);
        }

        partial void ForgetAddressHits() => _lastAddressHit = null;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool WarmUpAddressInJournal(Address address)
        {
            if (AccessedAddresses.Add(address)) return true;

            if (_addressVersion != AccessedAddresses.RemovalVersion)
            {
                _addressHints = default;
                _addressVersion = AccessedAddresses.RemovalVersion;
            }
            else if (_lastAddressHit is { } last)
            {
                _addressHints[last.Bytes[Address.Size - 1] & 15] = last;
            }
            _lastAddressHit = address;
            return false;
        }

        private const int SlotCacheSize = 128;

        [InlineArray(SlotCacheSize)]
        private struct SlotPositions
        {
            private nuint _first;
        }

        // Each bucket holds two half-word journal positions. Checking the full cell handles both rollback
        // and positions that wrap in a large access list.
        private SlotPositions _positions;
        private StorageCell _lastDuplicate;
        private LowSlotAccounts _secondaryAccounts;
        private Address? _cachedAddress;
        private ulong _lowSlots;

        // Removals invalidate the bitmaps and duplicate slot because they have no journal position.
        private ulong _removalVersion;

        public bool IsCold(in StorageCell cell)
        {
            if (IsKnownWarm(in cell)) return false;
            if (!AccessedStorageCells.Contains(cell)) return true;
            RememberWarm(in cell, added: false);
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool WarmUp(in StorageCell cell)
        {
            if (IsKnownWarm(in cell)) return false;
            bool added = AccessedStorageCells.Add(cell);
            RememberWarm(in cell, added);
            return added;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsKnownWarm(in StorageCell cell)
        {
            if (cell.Index.IsUint64 && cell.Index.u0 < 64)
            {
                if (ReferenceEquals(_cachedAddress, cell.Address))
                    return (_lowSlots & (1UL << (int)cell.Index.u0)) != 0 && _removalVersion == AccessedStorageCells.RemovalVersion;
                ref LowSlotAccounts.Entry entry = ref _secondaryAccounts.For(cell.Address);
                return ReferenceEquals(entry.Account, cell.Address) && (entry.Slots & (1UL << (int)cell.Index.u0)) != 0
                    && _removalVersion == AccessedStorageCells.RemovalVersion;
            }

            nuint positions = _positions[(int)cell.Index.u0 & (SlotCacheSize - 1)];
            int position = (int)(uint)(positions & (nuint.MaxValue >> (nuint.Size * 4)));
            ReadOnlySpan<StorageCell> cells = AccessedStorageCells.Items;
            if ((uint)position < (uint)cells.Length && cells[position].Equals(in cell)) return true;
            int previous = (int)(uint)(positions >> (nuint.Size * 4));
            if ((uint)previous < (uint)cells.Length && cells[previous].Equals(in cell)) return true;
            return ReferenceEquals(_lastDuplicate.Address, cell.Address) && _lastDuplicate.Index.Equals(in cell.Index)
                && _removalVersion == AccessedStorageCells.RemovalVersion;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RememberWarm(in StorageCell cell, bool added)
        {
            if (added && !(cell.Index.IsUint64 && cell.Index.u0 < 64))
            {
                ref nuint positions = ref _positions[(int)cell.Index.u0 & (SlotCacheSize - 1)];
                positions = (positions << (nuint.Size * 4)) | ((uint)AccessedStorageCells.TakeSnapshot() & (nuint.MaxValue >> (nuint.Size * 4)));
                return;
            }

            ulong version = AccessedStorageCells.RemovalVersion;
            if (_removalVersion != version)
            {
                _lowSlots = 0;
                _secondaryAccounts = default;
                _lastDuplicate = default;
                _removalVersion = version;
            }

            if (cell.Index.IsUint64 && cell.Index.u0 < 64)
            {
                if (_cachedAddress is null || ReferenceEquals(_cachedAddress, cell.Address))
                {
                    _cachedAddress = cell.Address;
                    _lowSlots |= 1UL << (int)cell.Index.u0;
                    return;
                }
                ref LowSlotAccounts.Entry entry = ref _secondaryAccounts.For(cell.Address);
                if (!ReferenceEquals(entry.Account, cell.Address))
                {
                    entry.Slots = 0;
                    entry.Account = cell.Address;
                }

                entry.Slots |= 1UL << (int)cell.Index.u0;
            }
            else
            {
                _lastDuplicate = cell;
            }
        }

        partial void ClearWarmthHints()
        {
            _addressHints = default;
            _lastAddressHit = null;
            _cachedAddress = null;
            _lowSlots = 0;
            _secondaryAccounts = default;
            _lastDuplicate = default;
        }
    }
}
