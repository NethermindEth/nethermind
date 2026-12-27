// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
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

    /// <summary>EIP-8298 <c>SETCODEFROM</c> recordings not yet written; a later one for an account replaces an earlier one.</summary>
    internal readonly PendingCodeHashJournal PendingCodeHashes => _trackingState.PendingCodeHashes;
    /// <summary>EIP-7851 <c>SETSELFDELEGATE</c> recordings not yet written, or <see langword="null"/> if none was ever made.</summary>
    internal readonly PendingDelegationJournal? PendingDelegations => _trackingState.PendingDelegations;

    private bool _isTracingAccess = isTracingAccess;
    private TrackingState _trackingState = TrackingState.RentState();

    // Word-sized: every call frame stores all six, and zkVMs charge a 32-bit store several times a 64-bit one.
    private nint _addressesSnapshots;
    private nint _storageKeysSnapshots;
    private nint _destroyListSnapshots;
    private nint _logsSnapshots;
    private nint _pendingCodeHashesSnapshots;
    private nint _pendingDelegationsSnapshots;
    private nint _vouchStorageSnapshots;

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
        _trackingState.ClearAccessedAddresses();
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

    internal readonly void RecordPendingCodeHash(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code)
        => _trackingState.PendingCodeHashes.Record(new PendingCodeHash(address, codeHash, code));

    internal readonly bool TryGetPendingCodeHash(Address address, out PendingCodeHash pending)
        => _trackingState.PendingCodeHashes.TryGetLatest(address, out pending);
    internal readonly void RecordPendingDelegation(Address address, byte[] delegation)
        => (_trackingState.PendingDelegations ??= new()).Record(address, delegation);

    /// <summary>Sets the EIP-8565 vouch storage of <paramref name="address"/> at <paramref name="key"/>, to a non-zero
    /// value when <paramref name="vouches"/> holds and to zero otherwise.</summary>
    /// <remarks>Kept for the whole transaction, across EIP-8141 frames, and undone with the frame, failed frame or
    /// unrolled atomic batch that wrote it.</remarks>
    internal readonly void Vouch(Address address, in UInt256 key, bool vouches)
    {
        if (vouches) (_trackingState.VouchStorage ??= new()).Set(new StorageCell(address, in key), true);
        else _trackingState.VouchStorage?.Set(new StorageCell(address, in key), false);
    }

    /// <summary>Returns whether the EIP-8565 vouch storage of <paramref name="address"/> holds a non-zero value at <paramref name="key"/>.</summary>
    internal readonly bool IsVouched(Address address, in UInt256 key)
        => _trackingState.VouchStorage?.Contains(new StorageCell(address, in key)) == true;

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
        _pendingCodeHashesSnapshots = _trackingState.PendingCodeHashes.TakeSnapshot();
        // Allocated on the first recording, so a frame entered before it has nothing to restore beyond.
        _pendingDelegationsSnapshots = _trackingState.PendingDelegations?.TakeSnapshot() ?? 0;
        _vouchStorageSnapshots = _trackingState.VouchStorage?.TakeSnapshot() ?? 0;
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
        _trackingState.PendingCodeHashes.Restore((int)_pendingCodeHashesSnapshots);
        _trackingState.PendingDelegations?.Restore((int)_pendingDelegationsSnapshots);
        _trackingState.VouchStorage?.Restore((int)_vouchStorageSnapshots);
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
        public PendingCodeHashJournal PendingCodeHashes { get; } = new();
        public PendingDelegationJournal? PendingDelegations;
        public VouchStorage? VouchStorage;
        public Dictionary<AddressAsKey, UInt256>? TransientCreates;
        public bool PrecompilesCleared;

        public void ClearAccessedAddresses()
        {
            AccessedAddresses.Clear();
            ForgetAddressHits();
        }

        partial void ForgetAddressHits();
        partial void ClearWarmthHints();

        private void Clear()
        {
            AccessedAddresses.Clear();
            AccessedStorageCells.Clear();
            Logs.Clear();
            DestroyList.Clear();
            CreateList.Clear();
            PendingCodeHashes.Clear();
            PendingDelegations?.Clear();
            VouchStorage?.Clear();
            TransientCreates = null;
            ClearWarmthHints();
            PrecompilesCleared = false;
        }
    }
}

/// <summary>An EIP-8298 pending code hash and the code behind it, kept so the hash resolves when it is written.</summary>
internal readonly record struct PendingCodeHash(Address Address, ValueHash256 CodeHash, ReadOnlyMemory<byte> Code);

/// <summary>
/// EIP-8298 pending code hashes in recording order, indexed by account so a lookup and a snapshot restore
/// cost no more than the recordings they touch.
/// </summary>
internal sealed class PendingCodeHashJournal
{
    private readonly List<(PendingCodeHash Pending, int Previous)> _recorded = [];
    private readonly Dictionary<AddressAsKey, int> _latest = [];

    public int Count => _recorded.Count;

    /// <summary>The index of the latest recording of each account.</summary>
    public Dictionary<AddressAsKey, int>.ValueCollection LatestIndices => _latest.Values;

    public PendingCodeHash this[int index] => _recorded[index].Pending;

    public int TakeSnapshot() => _recorded.Count;

    /// <summary>Drops the recordings made after <paramref name="snapshot"/>; a snapshot taken before a <see cref="Clear"/> drops nothing.</summary>
    public void Restore(int snapshot)
    {
        if (snapshot >= _recorded.Count) return;

        for (int i = _recorded.Count - 1; i >= snapshot; i--)
        {
            (PendingCodeHash pending, int previous) = _recorded[i];
            if (previous < 0) _latest.Remove(pending.Address);
            else _latest[pending.Address] = previous;
        }

        _recorded.RemoveRange(snapshot, _recorded.Count - snapshot);
    }

    public void Record(in PendingCodeHash pending)
    {
        ref int latest = ref CollectionsMarshal.GetValueRefOrAddDefault(_latest, pending.Address, out bool exists);
        _recorded.Add((pending, exists ? latest : -1));
        latest = _recorded.Count - 1;
    }

    public bool TryGetLatest(Address address, out PendingCodeHash pending)
    {
        if (_latest.TryGetValue(address, out int index))
        {
            pending = _recorded[index].Pending;
            return true;
        }

        pending = default;
        return false;
    }

    public void Clear()
    {
        _recorded.Clear();
        _latest.Clear();
    }
}
