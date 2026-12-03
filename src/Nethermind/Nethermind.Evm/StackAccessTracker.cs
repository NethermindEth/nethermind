// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.Evm;

public partial struct StackAccessTracker(bool isTracingAccess) : IDisposable
{
    public StackAccessTracker() : this(false) { }

    public readonly JournalSet<AddressAsKey> AccessedAddresses => _trackingState.AccessedAddresses;
    public readonly JournalSet<StorageCell> AccessedStorageCells => _trackingState.AccessedStorageCells;
    public readonly JournalCollection<LogEntry> Logs => _trackingState.Logs;
    public readonly JournalSet<Address> DestroyList => _trackingState.DestroyList;
    public readonly HashSet<AddressAsKey> CreateList => _trackingState.CreateList;

    private bool _isTracingAccess = isTracingAccess;
    private TrackingState _trackingState = TrackingState.RentState();

    // Word-sized: every call frame stores all four, and zkVMs charge a 32-bit store several times a 64-bit one.
    private nint _addressesSnapshots;
    private nint _storageKeysSnapshots;
    private nint _destroyListSnapshots;
    private nint _logsSnapshots;

    public readonly bool IsCold(Address? address) => address is null || !_trackingState.AccessedAddresses.Contains(address);

    public readonly bool IsCold(in StorageCell storageCell) => _trackingState.IsCold(in storageCell);

    /// <summary>Returns whether <paramref name="address"/> is a precompile that counts as accessed without being in the set.</summary>
    /// <remarks>
    /// EIP-2929 adds the precompiles to the accessed addresses at transaction start. They are checked through the spec
    /// instead of being inserted, until <see cref="ClearAccessList"/> empties the access list. The spec is asked first,
    /// so an access to an address that is not a precompile reads nothing more than before.
    /// </remarks>
    public readonly bool IsPrewarmedPrecompile(Address address, IReleaseSpec spec) =>
        spec.IsPrecompile(address) && !_trackingState.PrecompilesCleared;

    /// <summary>Empties the accessed addresses and storage keys, the pre-warmed precompiles included.</summary>
    /// <remarks>
    /// Lets an engine start a call with an empty EIP-2929 access list rather than the transaction's pre-warmed one.
    /// Call it only on entry to the top-level frame of a transaction that is not an EIP-8141 frame transaction: that
    /// frame never restores its access snapshot. A frame transaction snapshots the access list before each frame and
    /// restores it when the frame or its atomic batch fails, and a clear in between invalidates that snapshot.
    /// </remarks>
    public readonly void ClearAccessList()
    {
        _trackingState.AccessedAddresses.Clear();
        _trackingState.ForgetAddressHits();
        _trackingState.AccessedStorageCells.Clear();
        _trackingState.PrecompilesCleared = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool WarmUp(Address address)
        => _trackingState.WarmUpAddress(address);

    /// <returns><see langword="true"/> when the cell was cold.</returns>
    /// <remarks>
    /// An access list holds a slot only under its address, so a cold cell is added together with its account, as Geth's
    /// <c>AddSlotToAccessList</c> does. Only after <see cref="ClearAccessList"/> can that account be cold: a frame's
    /// storage account is otherwise warmed before the frame runs. The top-level account of a cleared call then turns warm
    /// with its first storage access, and a later access to it is charged as warm.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool WarmUp(in StorageCell storageCell)
    {
        if (!_trackingState.WarmUp(in storageCell)) return false;
        if (_trackingState.PrecompilesCleared) _trackingState.AccessedAddresses.Add(storageCell.Address);
        return true;
    }

    [SkipLocalsInit]
    public readonly void WarmUp(AccessList? accessList)
    {
        if (accessList?.IsEmpty == false)
        {
            foreach ((Address address, AccessList.StorageKeysEnumerable storages) in accessList)
            {
                _trackingState.AccessedAddresses.Add(address);
                foreach (UInt256 storage in storages)
                {
                    _trackingState.AccessedStorageCells.Add(new StorageCell(address, in storage));
                }
            }
        }
    }

    public readonly void ToBeDestroyed(Address address) => _trackingState.DestroyList.Add(address);

    public readonly void WasCreated(Address address) => _trackingState.CreateList.Add(address);

    /// <summary>
    /// EIP-8360 <c>TCREATE</c> accounts of the current transaction, with the balance each had at the start of the transaction,
    /// or <see langword="null"/> while no <c>TCREATE</c> has run.
    /// </summary>
    /// <remarks>
    /// Not journaled, so call-frame snapshots carry no cost for it: a reverted creation keeps its entry, and
    /// <see cref="IsTransientCreate"/> tells it apart through the nonce the world-state rollback reset.
    /// </remarks>
    public readonly Dictionary<AddressAsKey, UInt256>? TransientCreates => _trackingState.TransientCreates;

    /// <summary>Records an EIP-8360 <c>TCREATE</c> account and the balance it had at the start of the transaction.</summary>
    public readonly void WasTransientlyCreated(Address address, in UInt256 originalBalance) =>
        (_trackingState.TransientCreates ??= [with(AddressAsKey.EqualityComparer)])[address] = originalBalance;

    /// <summary>Returns whether <paramref name="address"/> is a live EIP-8360 <c>TCREATE</c> account.</summary>
    /// <remarks>
    /// EIP-8360 gives the account nonce 1 when its initcode starts and requires nonce 0 before (EIP-684), so a
    /// recorded account whose nonce is 0 had its creation reverted.
    /// </remarks>
    /// <param name="worldState">The state the creation was made in.</param>
    /// <param name="address">The account to check.</param>
    /// <param name="originalBalance">The balance the account had at the start of the transaction, the EIP-8360 original balance.</param>
    public readonly bool IsTransientCreate(IWorldState worldState, Address address, out UInt256 originalBalance)
    {
        if (_trackingState.TransientCreates?.TryGetValue(address, out originalBalance) == true && worldState.GetNonce(address) != 0)
            return true;

        originalBalance = default;
        return false;
    }

    /// <summary>Makes this tracker share the tracked state of <paramref name="parent"/>; take a snapshot before use.</summary>
    /// <remarks>
    /// Copies no snapshot positions, as the caller overwrites them. Where cached frames keep their references
    /// (<see cref="ExecutionEnvironment.KeepsCachedReferences"/>), it stores the state reference only when it changed:
    /// a frame reused within a transaction already holds it, and the store takes a GC write barrier.
    /// </remarks>
    internal void ShareStateWith(in StackAccessTracker parent)
    {
        if (!ExecutionEnvironment.KeepsCachedReferences || !ReferenceEquals(_trackingState, parent._trackingState)) _trackingState = parent._trackingState;
        _isTracingAccess = parent._isTracingAccess;
    }

    public void TakeSnapshot()
    {
        _addressesSnapshots = _trackingState.AccessedAddresses.TakeSnapshot();
        _storageKeysSnapshots = _trackingState.AccessedStorageCells.TakeSnapshot();
        _destroyListSnapshots = _trackingState.DestroyList.TakeSnapshot();
        _logsSnapshots = _trackingState.Logs.TakeSnapshot();
    }

    public readonly void Restore()
    {
        // When tracing access, don't restore the access sets on sub-frame revert.
        // The generated list will pre-warm all touched addresses.
        if (!_isTracingAccess)
        {
            _trackingState.AccessedAddresses.Restore((int)_addressesSnapshots);
            _trackingState.AccessedStorageCells.Restore((int)_storageKeysSnapshots);
        }
        _trackingState.DestroyList.Restore((int)_destroyListSnapshots);
        _trackingState.Logs.Restore((int)_logsSnapshots);
    }

    public void Dispose()
    {
        TrackingState state = _trackingState;
        _trackingState = null!;
        TrackingState.ResetAndReturn(state);
    }

    private sealed partial class TrackingState
    {
        public static TrackingState RentState()
        {
            if (_trackerPool.TryDequeue(out TrackingState? tracker)) return tracker;
            return new TrackingState();
        }

        public static void ResetAndReturn(TrackingState state)
        {
            state.Clear();
            _trackerPool.Enqueue(state);
        }

        // Keyed by the struct so the set calls the address hash directly rather than through a shared-generic comparer.
        public JournalSet<AddressAsKey> AccessedAddresses { get; } = new(AddressAsKey.EqualityComparer);
        public JournalSet<StorageCell> AccessedStorageCells { get; } = new(StorageCell.EqualityComparer);
        public JournalCollection<LogEntry> Logs { get; } = [];
        public JournalSet<Address> DestroyList { get; } = new(Address.EqualityComparer);
        public HashSet<AddressAsKey> CreateList { get; } = [with(AddressAsKey.EqualityComparer)];
        public Dictionary<AddressAsKey, UInt256>? TransientCreates;
        public bool PrecompilesCleared;

        [InlineArray(16)]
        private struct AddressHints
        {
            private Address? _first;
        }

        // A duplicate enables the address hints. Reverts and direct journal clears invalidate them.
        private AddressHints _addressHints;
        private bool _hasAddressHits;
        private ulong _addressVersion;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool WarmUpAddress(Address address)
        {
            if (_hasAddressHits && _addressVersion == AccessedAddresses.RemovalVersion &&
                ReferenceEquals(_addressHints[address.Bytes[Address.Size - 1] & 15], address)) return false;
            if (AccessedAddresses.Add(address)) return true;
            RememberAddress(address);
            return false;
        }

        public void ForgetAddressHits() => _hasAddressHits = false;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RememberAddress(Address address)
        {
            if (_addressVersion != AccessedAddresses.RemovalVersion)
            {
                _addressHints = default;
                _addressVersion = AccessedAddresses.RemovalVersion;
            }
            _addressHints[address.Bytes[Address.Size - 1] & 15] = address;
            _hasAddressHits = true;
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
        private Address? _cachedAddress;
        // The bitmap and duplicate slot lack a journal position, so removals invalidate both.
        private ulong _removalVersion;
        private ulong _lowSlots;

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
                return ReferenceEquals(_cachedAddress, cell.Address) && (_lowSlots & (1UL << (int)cell.Index.u0)) != 0
                    && _removalVersion == AccessedStorageCells.RemovalVersion;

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
                _lastDuplicate = default;
                _removalVersion = version;
            }

            if (cell.Index.IsUint64 && cell.Index.u0 < 64)
            {
                if (!ReferenceEquals(_cachedAddress, cell.Address))
                {
                    _lowSlots = 0;
                    _cachedAddress = cell.Address;
                }

                _lowSlots |= 1UL << (int)cell.Index.u0;
            }
            else
            {
                _lastDuplicate = cell;
            }
        }

        private void Clear()
        {
            AccessedAddresses.Clear();
            AccessedStorageCells.Clear();
            Logs.Clear();
            DestroyList.Clear();
            CreateList.Clear();
            TransientCreates = null;
            _addressHints = default;
            _hasAddressHits = false;
            _cachedAddress = null;
            _lastDuplicate = default;
            PrecompilesCleared = false;
        }
    }
}
