// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Resettables;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing.State;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.State;

/// <summary>
/// Manages persistent storage allowing for snapshotting and restoring
/// Persists data to ITrieStore
/// </summary>
internal sealed partial class PersistentStorageProvider(StateProvider stateProvider, ILogManager logManager, LocalMetrics metrics,
    int initialAccountCapacity = WorldState.DefaultInitialAccountCapacity)
    : PartialStorageProviderBase(logManager)
{
    private IWorldStateScopeProvider.IScope? _currentScope;
    private readonly StateProvider _stateProvider = stateProvider;
    private readonly LocalMetrics _metrics = metrics;
    private readonly int _initialAccountCapacity = initialAccountCapacity;
    /// <summary>The change-map capacity a per-contract state is trimmed to when it goes back to the pool.</summary>
    internal const int PooledDictionaryCapacity = 512;

    private OptimizedDictionary<AddressAsKey, PerContractState> _storages = [with(initialAccountCapacity)];
    // Handed back by a detached write-back once it is done with the map it took.
    private OptimizedDictionary<AddressAsKey, PerContractState>? _spareStorages;
    private readonly OptimizedDictionary<AddressAsKey, bool> _toUpdateRoots = [];

    internal bool HasRootsToUpdate => _toUpdateRoots.Count > 0;

    /// <summary>
    /// <see href="https://eips.ethereum.org/EIPS/eip-1283"/>
    /// </summary>
    private OptimizedDictionary<StorageCell, UInt256> _originalValues = [];
    // The provider's own map while a pooled large one holds the round's entries.
    private OptimizedDictionary<StorageCell, UInt256>? _parkedOriginalValues;
    // A map past the trim limit is cut back every round, so it would regrow on the LOH. A resize takes the next prime
    // at least twice the capacity, under 2.4 times it here (3,371 grows to 7,013, 4,049 to 8,419), so a full map above
    // 5/12 of the limit moves into a pooled one instead.
    private const int OriginalsGrowIntoLargeAbove = Core.Collections.CollectionExtensions.DefaultTrimAboveCapacity * 5 / 12;
    private static readonly LargeMapPool<StorageCell, UInt256> OriginalsPool = new(comparer: null, minRetainedCapacity: (OriginalsGrowIntoLargeAbove + 1) * 2);
    // Memoizes captured values only; transaction originals still resolve through the journal.
    private StorageCell _lastCapturedCell;
    private UInt256 _lastCapturedOriginal;
    private readonly OptimizedHashSet<AddressAsKey> _destroyedThisRound = [];
    private readonly List<StorageClearChange> _storageClearJournal = [];
    // Each clear owns a consecutive range. Restoring clears in reverse order removes the tail.
    private List<KeyValuePair<StorageCell, UInt256>>? _clearOriginals;
    private const int MaxRetainedClearOriginals = 1024; // 72 KiB of entries on 64-bit hosts.

    // The low bit belongs to StorageChangeTrace.IsInitialValue; zero means never captured.
    private ulong _originalsRound = 2;

    internal bool HasCachedStorage(Address address) => _storages.ContainsKey(address);

    /// <summary>Detects cached storage that would shadow an overlay, since contract reads consult local changes before the backend.</summary>
    internal bool HasCachedStorage(IStateReadOverlay overlay)
    {
        foreach (KeyValuePair<AddressAsKey, PerContractState> storage in _storages)
            if ((storage.Value.EstimatedChanges != 0 || storage.Value.HasJournalledWrites) && overlay.HasStorage(storage.Key.Value)) return true;
        return false;
    }

    private void EndOriginalsRound()
    {
        _lastCapturedCell = default;
        EndPendingOriginalsRound();
        if (_parkedOriginalValues is not null)
        {
            OriginalsPool.Return(_originalValues);
            _originalValues = _parkedOriginalValues;
            _parkedOriginalValues = null;
        }

        _originalValues.ClearAndTrim();
        if ((_originalsRound += 2) == (1UL << 33)) _originalsRound = 2;
    }

    /// <summary>
    /// Reset the storage state
    /// </summary>
    public override void Reset(bool resetBlockChanges = true)
    {
        if (!resetBlockChanges)
        {
            RestoreStorageClears();
        }

        _storageClearJournal.Clear();
        TruncateClearOriginals(0);
        base.Reset();
        EndOriginalsRound();
        _destroyedThisRound.ClearAndTrim();
        if (resetBlockChanges)
        {
            _storages.ResetAndClear();
            InvalidateStorageMemo();
            _toUpdateRoots.Clear();
        }
    }

    private IWorldStateScopeProvider.IScope CurrentScope =>
        _currentScope ?? throw new InvalidOperationException("Persistent storage can only be used within a world-state scope.");

    public override void Set(in StorageCell storageCell, in UInt256 newValue)
    {
        IWorldStateScopeProvider.IScope currentScope = CurrentScope;
        _metrics.IncrementStorageWrites();
        // Pair with HasStorageToClear: cached writes can bypass LoadFromTree, so register before journaling.
        // The mark precedes the journal add so no order of operations can observe a journalled cell
        // behind a false flag, which would read the pre-write value.
        PerContractState state = GetOrCreateStorage(storageCell.Address);
        if (!TryCoalesceUpdate(in storageCell, in newValue))
        {
            state.MarkJournalled(in storageCell.Index);
            ref nint head = ref _intraBlockCache.GetValueRefOrAddDefault(storageCell, out bool exists);
            PushUpdate(in storageCell, in newValue, ref head, exists);
        }
        else
        {
            Debug.Assert(state.MayHaveJournalled(_originalsRound, in storageCell.Index),
                "ClearStorage protects unmarked journal entries from coalescing.");
        }
        HintStorageWrite(in storageCell, currentScope, state);
    }

    protected override void ClearSlot(in StorageCell storageCell, ref nint head, bool exists)
    {
        IWorldStateScopeProvider.IScope currentScope = CurrentScope;
        _metrics.IncrementStorageWrites();
        PerContractState state = GetOrCreateStorage(storageCell.Address);
        PushUpdate(in storageCell, UInt256.Zero, ref head, exists);
        HintStorageWrite(in storageCell, currentScope, state);
    }

    private static void HintStorageWrite(in StorageCell storageCell, IWorldStateScopeProvider.IScope currentScope, PerContractState state)
    {
        // Write-time warm-up hint: the commit-time HintSet fires too late for speculative
        // (populator) executions, which never commit. No-op for backends without trie warm-up.
        bool hintSlot = state.TakeSlotWarmHint(in storageCell.Index);
        bool hintAccount = state.TakeAccountWarmHint();
        if (hintSlot || hintAccount) EmitStorageWarmHints(in storageCell, currentScope, hintSlot, hintAccount);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EmitStorageWarmHints(in StorageCell storageCell, IWorldStateScopeProvider.IScope currentScope, bool hintSlot, bool hintAccount)
    {
        if (hintSlot) currentScope.HintWarmSlot(storageCell.Address, storageCell.Index);
        // The storage root lives in the account, so anything that moves it rewrites the account's leaf as well,
        // and the account write path never sees a contract the block only stores to. The same holds for
        // ResetContractState and ClearStorage, which move the root without writing a slot.
        if (hintAccount) currentScope.HintWarmAccount(storageCell.Address);
    }

    /// <summary>
    /// Get the current value at the specified location
    /// </summary>
    /// <param name="storageCell">Storage location</param>
    /// <param name="value">Value at location</param>
    /// <remarks>
    /// The journal only ever holds cells this contract has written, so for one that has written nothing
    /// the probe cannot hit and is pure cost — and it is the more expensive of the two lookups, hashing
    /// the whole <see cref="StorageCell"/> rather than just the index. That probe is skipped only when the
    /// last-resolved contract is this one and its filter rules out a journalled write to this slot this
    /// round: a reference compare against the memo, never a map probe. Every other case falls back to the
    /// probe-first path, which does not resolve the contract on a journal hit — so a read that alternates between contracts keeps its original cost
    /// rather than paying <see cref="GetOrCreateStorage"/> on every hit.
    /// </remarks>
    protected override void GetCurrentValue(in StorageCell storageCell, out UInt256 value)
    {
        if (_lastStorageAddress == storageCell.Address && _lastStorage is { } cached && !cached.MayHaveJournalled(_originalsRound, in storageCell.Index))
        {
            // The filter skips the zeros a clear journals unmarked, so it rules the cell out only while no clear is journalled.
            if (_storageClearJournal.Count == 0) RememberJournalMiss(in storageCell);
            cached.LoadFromTree(in storageCell, out value);
            return;
        }

        if (!TryGetCachedValue(in storageCell, out value))
            GetOrCreateStorage(storageCell.Address).LoadFromTree(in storageCell, out value);
    }

    /// <summary>
    /// Return the original persistent storage value from the storage cell
    /// </summary>
    /// <param name="storageCell">Storage location.</param>
    /// <param name="value">Original value at the cell.</param>
    public void GetOriginal(in StorageCell storageCell, out UInt256 value)
    {
        if (_lastCapturedCell.Address is null || _lastCapturedCell.Index != storageCell.Index || _lastCapturedCell.Address != storageCell.Address)
            LoadCapturedOriginal(in storageCell);

        // Journal originals (OriginalIdx != -1) only exist above a transaction snapshot, so with none on the
        // stack the captured original is the answer.
        if (_transactionChangesSnapshots.Count != 0 && _intraBlockCache.Count != 0 && !IsKnownJournalMiss(in storageCell)
            && TryGetJournalledTransactionStartValue(in storageCell, _transactionChangesSnapshots.Peek(), out value))
        {
            return;
        }

        value = _lastCapturedOriginal;
    }

    /// <summary>Reads a slot's value at the start of the current transaction from the block's journal.</summary>
    /// <remarks>
    /// A head the transaction has not written still holds that value. One it has written points at it through
    /// <c>OriginalIdx</c>, where -1 means nothing in the block wrote the slot before, so the journal has no answer.
    /// </remarks>
    /// <param name="storageCell">Storage location.</param>
    /// <param name="currentSnapshot">The journal position the current transaction started at.</param>
    /// <param name="value">The value at the start of the transaction, when the journal holds it.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetJournalledTransactionStartValue(in StorageCell storageCell, int currentSnapshot, out UInt256 value)
    {
        ref Change head = ref FindJournalHead(in storageCell, out nint position);
        if (!Unsafe.IsNullRef(ref head))
        {
            if (position <= currentSnapshot)
            {
                value = head.Value;
                return true;
            }

            int originalIdx = head.OriginalIdx;
            if (originalIdx != -1)
            {
                value = CollectionsMarshal.AsSpan(_changes)[originalIdx].Value;
                return true;
            }
        }

        value = default;
        return false;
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

    /// <summary>The one-entry memo that <see cref="GetOrCreateStorage"/> and <see cref="TryGetStorage"/> share.</summary>
    private bool TryGetRememberedStorage(Address address, [NotNullWhen(true)] out PerContractState? storage)
    {
        storage = _lastStorageAddress == address ? _lastStorage : null;
        return storage is not null;
    }

    private void RememberStorage(Address address, PerContractState storage)
    {
        _lastStorageAddress = address;
        _lastStorage = storage;
    }

    public Hash256 GetStorageRoot(Address address) => GetOrCreateStorage(address).StorageRoot;

    private OptimizedHashSet<AddressAsKey>? _tempToUpdateRoots;
    private Dictionary<StorageCell, StorageChangeTrace>? _commitTrace;
    /// <summary>
    /// Called by Commit
    /// Used for persistent storage specific logic
    /// </summary>
    /// <param name="tracer">Storage tracer</param>
    [SkipLocalsInit]
    protected override void CommitCore(IStorageTracer tracer)
    {
        if (_logger.IsTrace) _logger.Trace("Committing storage changes");

        int currentPosition = _changes.Count - 1;
        if (currentPosition < 0)
        {
            _destroyedThisRound.ClearAndTrim();
            return;
        }
        if (_changes[currentPosition].IsNull)
        {
            throw new InvalidOperationException($"Change at current position {currentPosition} was null when committing {nameof(PartialStorageProviderBase)}");
        }

        OptimizedHashSet<AddressAsKey> toUpdateRoots = (_tempToUpdateRoots ??= []);

        ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes);
        Dictionary<StorageCell, StorageChangeTrace>? trace;
        if (tracer.IsTracingStorage)
        {
            trace = _commitTrace ??= [];
            trace.ClearAndTrim();
            if (_destroyedThisRound.Count == 0)
            {
                CommitChanges<OnFlag, OffFlag>(changes, toUpdateRoots, trace);
            }
            else
            {
                CommitChanges<OnFlag, OnFlag>(changes, toUpdateRoots, trace);
            }
        }
        else
        {
            trace = null;
            if (_destroyedThisRound.Count == 0)
            {
                CommitChanges<OffFlag, OffFlag>(changes, toUpdateRoots, null);
            }
            else
            {
                CommitChanges<OffFlag, OnFlag>(changes, toUpdateRoots, null);
            }
        }

        foreach (AddressAsKey address in toUpdateRoots)
        {
            // since the accounts could be empty accounts that are removing (EIP-158)
            if (_stateProvider.AccountExists(address))
            {
                _toUpdateRoots[address] = true;
                // Add storage tree, will accessed later, which may be in parallel
                // As we can't add a new storage tries in parallel to the _storages Dict do it here
                GetOrCreateStorage(address).EnsureStorageTree();
            }
            else if (_storages.TryGetValue(address, out PerContractState? storage) && storage.WasCleared)
            {
                _toUpdateRoots[address] = true;
                storage.EnsureStorageTree();
            }
            else
            {
                _toUpdateRoots.Remove(address);
                // BlockChange need to be kept to keep selfdestruct marker (via DefaultableDictionary) working.
                storage?.RemoveStorageTree();
            }
        }
        toUpdateRoots.Clear();

        try
        {
            if (trace is not null)
            {
                TraceOriginalValues(tracer, trace);
            }

            base.CommitCore(tracer);
            EndOriginalsRound();
            _destroyedThisRound.ClearAndTrim();
            if (tracer.IsTracingStorage)
            {
                foreach (StorageClearChange clear in _storageClearJournal) tracer.ReportStorageClear(clear.Address);
            }
            if (trace is not null)
            {
                ReportChanges(tracer, trace);
            }
        }
        finally
        {
            _storageClearJournal.Clear();
            TruncateClearOriginals(0);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceOriginalValues(IStorageTracer tracer, Dictionary<StorageCell, StorageChangeTrace> trace)
    {
        EnsureOriginalsIndexed();
        foreach ((StorageCell cell, UInt256 originalValue) in _originalValues)
        {
            if (trace.TryGetValue(cell, out StorageChangeTrace changeTrace))
            {
                trace[cell] = new StorageChangeTrace(in originalValue, changeTrace.After);
            }
            else
            {
                tracer.ReportStorageRead(cell);
            }
        }
    }

    private void CommitChanges<TStorageTracing, HasDestroyedAccounts>(
        ReadOnlySpan<Change> changes,
        OptimizedHashSet<AddressAsKey> toUpdateRoots,
        Dictionary<StorageCell, StorageChangeTrace>? trace)
        where TStorageTracing : struct, IFlag
        where HasDestroyedAccounts : struct, IFlag
    {
        Debug.Assert(TStorageTracing.IsActive == (trace is not null));
        Debug.Assert(HasDestroyedAccounts.IsActive == (_destroyedThisRound.Count != 0));
        bool hasStorageClears = _storageClearJournal.Count != 0;
        if (hasStorageClears) EnsureOriginalsIndexed();

        // Heads come mostly grouped by contract, so the root set is probed once per run of one.
        Address? lastRootUpdate = null;
        // SaveChange and backend hints must not re-enter the journal while its heads are enumerated.
        foreach (nint head in _intraBlockCache.Values)
        {
            Debug.Assert((nuint)head < (uint)changes.Length);
            ref readonly Change change = ref changes[(int)(uint)head];
            Debug.Assert(change.ChangeType == StorageChangeType.Update);
            Debug.Assert(_intraBlockCache[change.StorageCell] == head);

            // A SaveChange would resurrect the dead value over the Clear() marker;
            // tracers still see the cell zeroed, as the journaled path reported it.
            if (HasDestroyedAccounts.IsActive && _destroyedThisRound.Contains(change.StorageCell.Address))
            {
                if (TStorageTracing.IsActive)
                {
                    RequireTrace(trace)[change.StorageCell] = new StorageChangeTrace(UInt256.Zero);
                }

                continue;
            }

            if (_logger.IsTrace)
            {
                TraceUpdate(change);
            }

            if (SaveChangeUnlessRoundOriginal(in change, hasStorageClears)
                && !ReferenceEquals(change.StorageCell.Address, lastRootUpdate))
            {
                lastRootUpdate = change.StorageCell.Address;
                toUpdateRoots.Add(lastRootUpdate);
            }

            if (TStorageTracing.IsActive)
            {
                RequireTrace(trace)[change.StorageCell] = new StorageChangeTrace(change.Value);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SkipLocalsInit]
    private void TraceUpdate(in Change change)
    {
        Unsafe.SkipInit(out EvmWord buffer);
        _logger.Trace($"  Update {change.StorageCell.Address}_{change.StorageCell.Index} V = {change.Value.ToMinimalBigEndian(ref buffer).ToHexString(true)}");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Dictionary<StorageCell, StorageChangeTrace> RequireTrace(Dictionary<StorageCell, StorageChangeTrace>? trace)
        => trace ?? throw new InvalidOperationException("Storage tracing is active without a trace accumulator.");

    internal void FlushToTree(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch)
    {
        if (_toUpdateRoots.Count == 0)
            return;

        UpdateRootHashes(writeBatch);

        _toUpdateRoots.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial void UpdateRootHashes(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch);

    private void UpdateRootHashesSingleThread(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch)
    {
        foreach (KeyValuePair<AddressAsKey, bool> kvp in _toUpdateRoots)
        {
            if (!kvp.Value) continue;

            if (!_storages.TryGetValue(kvp.Key, out PerContractState? contractState))
            {
                Debug.Fail($"Storage root marked changed for {kvp.Key} but no contract state is present");
                continue;
            }

            (int writes, int skipped) = contractState.ProcessStorageChanges(
                writeBatch.CreateStorageWriteBatch(kvp.Key, contractState.EstimatedChanges));

            ReportMetrics(writes, skipped);
        }
    }

    // Static + atomic on purpose: called from ParallelUnbalancedWork worker finalizers
    // (see PersistentStorageProvider.std.cs), so it must not touch the non-atomic per-scope LocalMetrics.
    private static void ReportMetrics(int writes, int skipped)
    {
        if (skipped > 0)
            Db.Metrics.IncrementStorageSkippedWrites(skipped);

        if (writes > 0)
            Db.Metrics.IncrementStorageTreeWrites(writes);
    }

    /// <summary>Rejects pooling contract states while storage journal entries remain.</summary>
    /// <remarks>Always on, not a debug assert: release CI never runs debug builds, both callers run once
    /// per block, and the journal gate's safety rests on this ordering.</remarks>
    [DoesNotReturn, StackTraceHidden]
    private static void ThrowJournalNotEmpty()
        => throw new InvalidOperationException("storage states must not be pooled while storage journal entries remain");

    /// <summary>Drops the block's storage changes, returning each contract's state to the pool.</summary>
    /// <remarks>
    /// Only a block that took no snapshot has states to return here, and it pays for them on its own thread. One that
    /// detached its changes left an empty map behind, and its states belong to the snapshot, which returns them once
    /// written; that is also what keeps a state from being returned twice.
    /// </remarks>
    public void ClearStorageMap()
    {
        if (_intraBlockCache.Count != 0) ThrowJournalNotEmpty();
        EndOriginalsRound();
        _storages.ResetAndClear();
        InvalidateStorageMemo();
    }

    /// <summary>Drops the block's storage changes of every account <paramref name="bal"/> changed, whose slots are now the scope's.</summary>
    /// <remarks>
    /// The write-back then carries only the BAL's slots for such an account, so when the block touched others of its
    /// slots (or wiped it) before the BAL was applied, the account's cached storage is dropped instead.
    /// </remarks>
    internal void ForgetBlockChanges(ReadOnlyBlockAccessList bal)
    {
        if (_intraBlockCache.Count != 0) ThrowJournalNotEmpty();
        foreach (ReadOnlyAccountChanges accountChanges in bal.AccountChanges)
        {
            if (!accountChanges.HasStateChanges || !_storages.Remove(accountChanges.Address, out PerContractState? state)) continue;

            if (state.TouchesSlotsOutside(accountChanges)) _stateProvider.ForgetCachedStorage(accountChanges.Address);
            state.Return();
        }

        InvalidateStorageMemo();
    }

    /// <summary>
    /// Hands over the block's storage changes, leaving an empty map in their place, with each contract's block-end
    /// fate already resolved so the snapshot needs nothing from the state provider afterwards.
    /// </summary>
    /// <remarks>
    /// A handover rather than a copy: <see cref="ClearStorageMap"/> drops the map at the end of every commit anyway.
    /// The two references that outlive the map are dealt with: the last-contract memo is invalidated here, and the
    /// storage clear journal is emptied by the commit before this runs.
    /// </remarks>
    /// <returns>The changes; the caller owns the snapshot and must dispose it.</returns>
    internal IWorldStateScopeProvider.IBlockChangeSnapshot DetachBlockChanges()
    {
        if (_intraBlockCache.Count != 0) ThrowJournalNotEmpty();
        EndOriginalsRound();
        foreach (KeyValuePair<AddressAsKey, PerContractState> storage in _storages)
        {
            storage.Value.BlockEndFate = FateOf(storage);
        }

        OptimizedDictionary<AddressAsKey, PerContractState> storages = _storages;
        _storages = Interlocked.Exchange(ref _spareStorages, null) ?? [with(_initialAccountCapacity)];
        InvalidateStorageMemo();
        return new StorageChangeSnapshot(this, storages, _stateProvider.DetachRemovedAccountsWithStorage());
    }

    /// <summary>
    /// The storage half of a committed block's changes, detached from the provider that produced it.
    /// </summary>
    /// <remarks>
    /// Owns the contract states until disposed, when it returns them to their pool. The provider gives them up once
    /// the block is committed, so nothing else reads or mutates them and the snapshot may be written on another
    /// thread, after the scope that produced it has been disposed. Nothing it touches may reach that scope.
    /// </remarks>
    private sealed class StorageChangeSnapshot(
        PersistentStorageProvider provider,
        OptimizedDictionary<AddressAsKey, PerContractState> storages,
        List<AddressAsKey> removedWithStorage) : IWorldStateScopeProvider.IBlockChangeSnapshot
    {
        /// <summary>
        /// Writes the block's final value of every slot touched into <paramref name="writeBatch"/>, after a clear for
        /// every contract whose pre-block storage the block wiped or whose account it removed.
        /// </summary>
        /// <remarks>
        /// Clears come first, so none may follow a slot write of the same write-back. An account removed with storage
        /// the block never touched has no contract state, so the removals the state provider recorded are checked as
        /// well. A batch that drops what it held on a clear ends the write there: it has nothing left to complete, and
        /// the block's own slots are all that would go back in.
        /// </remarks>
        public void WriteTo(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch)
        {
            if (!writeBatch.AcceptsStorageWrites) return;

            foreach (AddressAsKey removed in removedWithStorage)
            {
                // Only a block that saw the storage empty before touching it can prove the cache holds none of its slots.
                if (!storages.TryGetValue(removed, out PerContractState? state) || state.HadStorageBeforeBlock != false)
                {
                    ClearCachedStorage(writeBatch, removed.Value);
                    if (!writeBatch.AcceptsStorageWrites) return;
                }
            }

            foreach (KeyValuePair<AddressAsKey, PerContractState> storage in storages)
            {
                PerContractState state = storage.Value;
                if (state.BlockEndFate == AccountFate.Unknown || state.ClearsPreBlockStorage(state.BlockEndFate == AccountFate.Present))
                {
                    ClearCachedStorage(writeBatch, storage.Key.Value);
                    if (!writeBatch.AcceptsStorageWrites) return;
                }
            }

            if (!writeBatch.AcceptsStorageWrites) return;

            foreach (KeyValuePair<AddressAsKey, PerContractState> storage in storages)
            {
                if (storage.Value.BlockEndFate == AccountFate.Present) storage.Value.WriteSlots(writeBatch);
            }
        }

        public void Dispose()
        {
            // The write-back thread, so recycling costs the block nothing on the path that gets here; the blocks
            // that take no snapshot pay for it in ClearStorageMap instead. Each state was rented by the block that
            // filled it and is released once, which is what keeps the pool sound.
            storages.ResetAndClear();
            Volatile.Write(ref provider._spareStorages, storages);
            provider._stateProvider.ReturnRemovedAccounts(removedWithStorage);
        }
    }

    private enum AccountFate { Present, Removed, Unknown }

    private static void ClearCachedStorage(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch, Address address)
    {
        using IWorldStateScopeProvider.IStorageWriteBatch storageWriteBatch = writeBatch.CreateStorageWriteBatch(address, 0);
        storageWriteBatch.Clear();
    }

    // An address with storage touched but no account record was read directly, so it exists unchanged, unless it was
    // also written: execution always loads an account before writing its storage, so such a contract has no state the
    // caches can vouch for, and its cached pre-block slots must go rather than be trusted.
    private AccountFate FateOf(KeyValuePair<AddressAsKey, PerContractState> storage) =>
        _stateProvider.HasAccountAtBlockEnd(storage.Key.Value) switch
        {
            true => AccountFate.Present,
            false => AccountFate.Removed,
            null => storage.Value.WasWritten ? AccountFate.Unknown : AccountFate.Present,
        };

    private Address? _lastStorageAddress;
    private PerContractState? _lastStorage;

    private void InvalidateStorageMemo()
    {
        _lastStorageAddress = null;
        _lastStorage = null;
    }

    private PerContractState GetOrCreateStorage(Address address)
    {
        if (TryGetRememberedStorage(address, out PerContractState? remembered)) return remembered;

        ref PerContractState? value = ref _storages.GetValueRefOrAddDefault(address, out bool exists);
        if (!exists) value = PerContractState.Rent(address, this);
        PerContractState storage = value ?? ThrowNoStorageState(address);
        RememberStorage(address, storage);
        return storage;
    }

    [DoesNotReturn, StackTraceHidden]
    private static PerContractState ThrowNoStorageState(Address address) =>
        throw new InvalidOperationException($"No storage state is available for {address}.");

    public void WarmUp(in StorageCell storageCell, bool isEmpty)
    {
        if (!isEmpty)
        {
            LoadFromTree(in storageCell, out _);
        }
    }

    private void LoadFromTree(in StorageCell storageCell, out UInt256 value) =>
        GetOrCreateStorage(storageCell.Address).LoadFromTree(in storageCell, out value);

    internal void GetPureRead(in StorageCell storageCell, out UInt256 value) =>
        GetOrCreateStorage(storageCell.Address).LoadFromTreeStorage(in storageCell, out value);

    /// <summary>Reads the value a slot held at the start of the current transaction when its contract's storage was cleared in it.</summary>
    /// <returns><see langword="false"/> when the contract's storage was not cleared in the current transaction.</returns>
    internal bool TryGetBeforeClear(in StorageCell storageCell, out UInt256 value)
    {
        if (_storageClearJournal.Count == 0)
        {
            value = default;
            return false;
        }

        int currentSnapshot = _transactionChangesSnapshots.TryPeek(out int s) ? s : Resettable.EmptyPosition;
        foreach (StorageClearChange clear in _storageClearJournal)
        {
            if (clear.Address != storageCell.Address || clear.ChangeIndex <= currentSnapshot)
            {
                continue;
            }

            if (TryGetJournalledTransactionStartValue(in storageCell, currentSnapshot, out value))
            {
                return true;
            }

            if (clear.BlockChange.PreviousEntries is { } entries && entries.TryGetValue(storageCell.Index, out StorageChangeTrace trace))
            {
                value = trace.After;
            }
            else if (clear.BlockChange.MissingAreDefault)
            {
                value = default;
            }
            else
            {
                GetPureRead(in storageCell, out value);
            }

            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Reads skip the registry/change journal that writes use: repeat reads are served by
    /// <see cref="PerContractState.BlockChange"/>, which is inherently revert-safe (reads have
    /// no side effects). Only the first-loaded value is captured here, backing
    /// <see cref="GetOriginal"/> and commit-time <see cref="IStorageTracer.ReportStorageRead"/>.
    /// </summary>
    private partial void CaptureOriginalValue(in StorageCell cell, in UInt256 value);

    private partial void EnsureOriginalsIndexed();

    /// <summary>The original of a slot read in this round, taken from the slot's block change instead of the originals map.</summary>
    /// <returns><c>false</c> when the block change cannot answer, and the caller reads the originals map.</returns>
    private partial bool TryGetRoundOriginal(in StorageCell storageCell, out UInt256 value);

    /// <summary>Saves a committed change unless it writes back the slot's original.</summary>
    /// <returns><c>true</c> when the change was saved, so its storage root needs an update.</returns>
    private partial bool SaveChangeUnlessRoundOriginal(in Change change, bool hasStorageClears);

    private partial void EndPendingOriginalsRound();

    private partial bool HasCapturedOriginals { get; }

    private void GrowOriginalsIntoLarge()
    {
        OptimizedDictionary<StorageCell, UInt256> current = _originalValues;
        OptimizedDictionary<StorageCell, UInt256> large = OriginalsPool.Rent(current.Count * 2);
        foreach (KeyValuePair<StorageCell, UInt256> entry in current) large.Add(entry.Key, entry.Value);

        if (_parkedOriginalValues is null)
        {
            current.Clear();
            _parkedOriginalValues = current;
        }
        else
        {
            OriginalsPool.Return(current); // an earlier large map that filled up
        }

        _originalValues = large;
    }

    [SkipLocalsInit]
    private void ReportChanges(IStorageTracer tracer, Dictionary<StorageCell, StorageChangeTrace> trace)
    {
        Unsafe.SkipInit(out EvmWord beforeBuffer);
        Unsafe.SkipInit(out EvmWord afterBuffer);
        foreach ((StorageCell address, StorageChangeTrace change) in trace)
        {
            UInt256 before = change.Before;
            UInt256 after = change.After;

            if (before != after)
            {
                tracer.ReportStorageChange(address, before.IsZero ? StorageTree.ZeroBytes : before.ToMinimalBigEndian(ref beforeBuffer).ToArray(), after.IsZero ? StorageTree.ZeroBytes : after.ToMinimalBigEndian(ref afterBuffer).ToArray());
            }
            else if (!after.IsZero && WasCleared(address.Address))
            {
                tracer.ReportStorageRestore(address, after.ToMinimalBigEndian(ref afterBuffer).ToArray());
            }
        }
    }

    private bool WasCleared(Address address)
    {
        foreach (StorageClearChange clear in _storageClearJournal)
            if (clear.Address == address) return true;
        return false;
    }

    /// <summary>
    /// Reads are not journaled, so a commit round can have an empty change list while cells were
    /// still read this round: those reads must be reported to storage tracers and the round's
    /// original-value capture must be cleared, which the change-driven commit otherwise does.
    /// </summary>
    [SkipLocalsInit]
    public override void Commit(IStorageTracer tracer)
    {
        if (_changes.Count == 0)
        {
            if (HasCapturedOriginals)
            {
                if (tracer.IsTracingStorage)
                {
                    EnsureOriginalsIndexed();
                    foreach (StorageCell cell in _originalValues.Keys)
                    {
                        tracer.ReportStorageRead(cell);
                    }
                }

                EndOriginalsRound();
            }

            _destroyedThisRound.ClearAndTrim();
            return;
        }

        base.Commit(tracer);
    }

    public void MarkStorageDestroyed(Address address)
    {
        _destroyedThisRound.Add(address);
        ResetContractState(address);
    }

    /// <summary>
    /// Clears the storage of each account the state commit just removed, since the storage goes with the account, so
    /// later reads in the block see empty storage and a later re-creation starts from it.
    /// </summary>
    internal void ClearStorageOfRemovedAccounts()
    {
        List<AddressAsKey>? removed = _stateProvider.RemovedSinceCommit;
        if (removed is null || removed.Count == 0) return;

        foreach (AddressAsKey address in removed) ResetContractState(address);
        removed.Clear();
    }

    private void ResetContractState(Address address)
    {
        EnsureOriginalsIndexed();
        IWorldStateScopeProvider.IScope currentScope = CurrentScope;
        _toUpdateRoots.TryAdd(address, true);
        PerContractState state = GetOrCreateStorage(address);
        state.Clear();
        if (state.TakeAccountWarmHint()) currentScope.HintWarmAccount(address);
    }

    public override void ClearStorage(Address address)
    {
        IWorldStateScopeProvider.IScope currentScope = CurrentScope;
        if (!HasStorageToClear(address, out PerContractState? contractState))
        {
            return;
        }

        EnsureOriginalsIndexed();
        int originalStart = _clearOriginals?.Count ?? 0;
        // Every storage read/write registers the contract before adding originals or journal entries.
        if (contractState is not null)
        {
            foreach (KeyValuePair<StorageCell, UInt256> readCell in _originalValues)
            {
                if (readCell.Key.Address == address)
                {
                    (_clearOriginals ??= []).Add(readCell);
                }
            }

            base.ClearStorage(address);
        }

        if (_clearOriginals is not null)
        {
            foreach (KeyValuePair<StorageCell, UInt256> readCell in CollectionsMarshal.AsSpan(_clearOriginals)[originalStart..])
            {
                ref nint head = ref _intraBlockCache.GetValueRefOrAddDefault(readCell.Key, out bool exists);
                if (!exists)
                {
                    ClearSlot(readCell.Key, ref head, exists: false);
                }
            }
        }

        bool? rootUpdate = _toUpdateRoots.TryGetValue(address, out bool currentRootUpdate) ? currentRootUpdate : null;
        contractState ??= GetOrCreateStorage(address);
        bool wasCleared = contractState.WasCleared;
        DefaultableDictionary.ClearSnapshot blockChange = contractState.ClearRevertibly();
        _toUpdateRoots[address] = true;
        if (contractState.TakeAccountWarmHint()) currentScope.HintWarmAccount(address);
        int journalIndex = _storageClearJournal.Count;
        _storageClearJournal.Add(new StorageClearChange(address, blockChange, originalStart, rootUpdate, wasCleared, _changes.Count));
        PushStorageClear(journalIndex);
    }

    /// <summary>
    /// Determines whether <paramref name="address"/> has readable storage that must be cleared.
    /// </summary>
    /// <remarks>
    /// Reads and writes register the address in <see cref="_storages"/>; <see cref="Set"/> does so
    /// explicitly because a cached write can bypass the loading path. When the pending account has
    /// no storage root, reads can still resolve through the scope's pre-block account until account
    /// changes are flushed, so that backend account must also be checked.
    /// </remarks>
    /// <param name="address">The account whose storage will be cleared.</param>
    /// <param name="contractState">The registered contract state, if present. Registration includes every
    /// address with original values or journal entries, even when no slots are currently cached.</param>
    private bool HasStorageToClear(Address address, out PerContractState? contractState)
    {
        if (_storages.TryGetValue(address, out contractState))
        {
            return true;
        }

        Account? account = _stateProvider.GetThroughCache(address);
        if (account?.HasStorage == true)
        {
            return true;
        }

        return !CurrentScope.StorageRootsAreAuthoritative || CurrentScope.Get(address)?.HasStorage == true;
    }

    protected override void RestoreStorageClears()
    {
        for (int i = _storageClearJournal.Count - 1; i >= 0; i--)
            RestoreStorageClear(i);
    }

    protected override void RestoreStorageClear(int journalIndex)
    {
        EnsureOriginalsIndexed();
        int lastIndex = _storageClearJournal.Count - 1;
        if ((uint)journalIndex >= (uint)_storageClearJournal.Count || journalIndex != lastIndex)
        {
            throw new InvalidOperationException($"Expected storage clear journal entry {lastIndex}, got {journalIndex}");
        }

        StorageClearChange change = _storageClearJournal[journalIndex];
        _storageClearJournal.RemoveAt(journalIndex);
        GetOrCreateStorage(change.Address).RestoreClear(change.BlockChange, change.WasCleared);

        _lastCapturedCell = default;
        foreach (StorageCell cell in _originalValues.Keys)
        {
            if (cell.Address == change.Address)
            {
                _originalValues.Remove(cell);
            }
        }

        if (_clearOriginals is not null)
        {
            foreach (KeyValuePair<StorageCell, UInt256> original in CollectionsMarshal.AsSpan(_clearOriginals)[change.OriginalStart..])
            {
                _originalValues[original.Key] = original.Value;
            }
            TruncateClearOriginals(change.OriginalStart);
        }

        if (change.RootUpdate is { } rootUpdate)
        {
            _toUpdateRoots[change.Address] = rootUpdate;
        }
        else
        {
            _toUpdateRoots.Remove(change.Address);
        }
    }

    private void TruncateClearOriginals(int count)
    {
        if (_clearOriginals is not { } originals) return;
        if (count == 0 && originals.Capacity > MaxRetainedClearOriginals)
            _clearOriginals = null;
        else
            originals.RemoveRange(count, originals.Count - count);
    }

    private readonly record struct StorageClearChange(
        Address Address,
        DefaultableDictionary.ClearSnapshot BlockChange,
        int OriginalStart,
        bool? RootUpdate,
        bool WasCleared,
        int ChangeIndex);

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

    /// <summary>Large maps shared by all providers, for maps that outgrow what their owners keep between blocks or calls.</summary>
    /// <remarks>
    /// Keeps at most <see cref="MaxRetainedEntries"/> entries of capacity, and only maps between the smallest capacity its
    /// owner rents and <see cref="MaxRetainedCapacity"/> built with the pool's comparer: anything else would never be
    /// rented again, or would be rented with the wrong comparer.
    /// </remarks>
    internal sealed class LargeMapPool<TKey, TValue>(IEqualityComparer<TKey>? comparer, int minRetainedCapacity) where TKey : notnull, IEquatable<TKey>
    {
        internal const int MaxRetainedEntries = 256 * 1024;
        internal const int MaxRetainedCapacity = 128 * 1024;
        private const int MaxReuseCapacityFactor = 4;
        private readonly IEqualityComparer<TKey> _comparer = comparer ?? EqualityComparer<TKey>.Default;
        private readonly Lock _lock = new();
        private readonly List<OptimizedDictionary<TKey, TValue>> _retained = [];
        private int _retainedEntries;

        public OptimizedDictionary<TKey, TValue> Rent(int minCapacity)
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
                    OptimizedDictionary<TKey, TValue> retained = _retained[best];
                    _retained.RemoveAt(best);
                    _retainedEntries -= retained.Capacity;
                    return retained;
                }
            }

            return new OptimizedDictionary<TKey, TValue>(minCapacity, _comparer);
        }

        public void Return(OptimizedDictionary<TKey, TValue> map)
        {
            int capacity = map.Capacity;
            if (capacity > MaxRetainedCapacity || capacity < minRetainedCapacity || !ReferenceEquals(map.Comparer, _comparer)) return;

            lock (_lock)
            {
                if (_retainedEntries + capacity > MaxRetainedEntries) return;
                _retainedEntries += capacity;
            }

            map.Clear();
            lock (_lock) _retained.Add(map);
        }
    }

    private sealed partial class PerContractState : IReturnable
    {
        private IWorldStateScopeProvider.IStorageTree? _backend;

        private readonly DefaultableDictionary BlockChange = new();
        private bool _wasWritten = false;
        // Round 0 is never issued, so it means no write journalled.
        private ulong _journalledRound;
        // The slots journalled in _journalledRound, as a filter of SlotFilterWord and SlotFilterBit.
        private JournalFilter _journalledSlots;
        // Whether the contract held storage before the block and whether the block cleared it: together they say if a
        // cache of pre-block slots must drop them. Captured at the first tree creation, before any flush moves the root.
        private bool _hadStorageBeforeBlock;
        private bool _storageRootSeen;
        private bool _wasCleared;
        private bool _accountHinted;
        private bool _hasSlotHint;
        private UInt256 _lastHintSlot;
        private PersistentStorageProvider? _provider;
        private Address? _address;

        private PerContractState(Address address, PersistentStorageProvider provider) => Initialize(address, provider);

        private void Initialize(Address address, PersistentStorageProvider provider)
        {
            _address = address;
            _provider = provider;
            ForgetLastRead();
        }

        public int EstimatedChanges => BlockChange.EstimatedSize;

        private UInt256 _lastReadIndex;
        private UInt256 _lastReadValue;
        private ulong _lastReadRound;
        private const int SmallSlotCount = 16;
        private UInt256[]? _smallReads;
        private const int MappedSlotCount = 4;
        private const uint SmallSlotMask = (1u << SmallSlotCount) - 1;
        private const uint MappedReadsDisabled = 1u << (SmallSlotCount + MappedSlotCount);
        private (UInt256 Index, UInt256 Value)[]? _mappedReads;
        private nuint _readMask;

        /// <summary>Drops the memo of the last slot read, for anything that can change what a read returns.</summary>
        /// <remarks>Round 0 is never issued, so it is the "no memo" sentinel.</remarks>
        private void ForgetLastRead()
        {
            _lastReadRound = 0;
            _readMask = 0;
        }

        private PersistentStorageProvider Provider =>
            _provider ?? throw new InvalidOperationException("A returned storage state cannot be used.");

        private Address Address =>
            _address ?? throw new InvalidOperationException("A returned storage state cannot be used.");

        public bool WasWritten => _wasWritten;

        /// <summary>Claims a slot hint unless the preceding hint targeted the same slot.</summary>
        /// <remarks>Hints are best-effort, like account hints: a declined hint is also considered spent.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TakeSlotWarmHint(in UInt256 slot)
        {
            if (_hasSlotHint && _lastHintSlot == slot) return false;
            _hasSlotHint = true;
            _lastHintSlot = slot;
            return true;
        }

        /// <summary>
        /// Claims the one account trie warm hint this contract needs for the block.
        /// </summary>
        /// <remarks>
        /// Spent whether or not the scope keeps the hint. A scope that drops this one drops the block's slot hints as
        /// well, because both are gated on the same disposed and paused flags, so the contract is never left with its
        /// slots warmed and its account path cold.
        /// </remarks>
        /// <returns><see langword="true"/> for the first caller, <see langword="false"/> for every later one.</returns>
        public bool TakeAccountWarmHint()
        {
            if (_accountHinted) return false;
            _accountHinted = true;
            return true;
        }

        /// <summary>The account's fate at block end.</summary>
        /// <remarks>
        /// Resolved by <see cref="DetachBlockChanges"/> on the block thread, while the state provider still holds the
        /// block's account record. The detached snapshot is written after the scope is gone, so it must not reach back
        /// into the provider to work this out for itself.
        /// </remarks>
        public AccountFate BlockEndFate { get; set; }

        public Hash256 StorageRoot
        {
            get
            {
                EnsureStorageTree();
                return _backend.RootHash;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [MemberNotNull(nameof(_backend))]
        internal void EnsureStorageTree()
        {
            if (_backend is not null) return;
            CreateStorageTree();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [MemberNotNull(nameof(_backend))]
        private void CreateStorageTree()
        {
            _backend = Provider.CurrentScope.CreateStorageTree(Address);

            bool isEmpty = Provider.CurrentScope.StorageRootsAreAuthoritative && _backend.RootHash == Keccak.EmptyTreeHash;
            if (!_storageRootSeen)
            {
                _storageRootSeen = true;
                _hadStorageBeforeBlock = !isEmpty;
            }

            if (isEmpty && !_wasWritten)
            {
                // Slight optimization that skips the tree
                BlockChange.ClearAndSetMissingAsDefault();
                ForgetLastRead();
            }
        }

        public void Clear()
        {
            EnsureStorageTree();
            _wasCleared = true;
            ForgetLastRead();
            BlockChange.ClearAndSetMissingAsDefault(ClearsPersistedStorage);
        }

        public DefaultableDictionary.ClearSnapshot ClearRevertibly()
        {
            EnsureStorageTree();
            _wasCleared = true;
            ForgetLastRead();
            return BlockChange.ClearRevertibly(ClearsPersistedStorage);
        }

        public bool WasCleared => _wasCleared;

        public void RestoreClear(DefaultableDictionary.ClearSnapshot snapshot, bool wasCleared)
        {
            _wasCleared = wasCleared;
            ForgetLastRead();
            BlockChange.Restore(snapshot);
        }

        /// <summary>Whether a clear would drop storage that is already persisted.</summary>
        /// <remarks>
        /// Scopes <see cref="Db.Metrics.StorageCleared"/> to clears that discard committed state.
        /// <see cref="IWorldStateScopeProvider.IStorageTree.RootHash"/> is the last committed root, so
        /// storage written and cleared inside one commit window is not counted; post-Byzantium that
        /// window is the whole block, before it a single transaction.
        /// </remarks>
        private bool ClearsPersistedStorage
        {
            get
            {
                EnsureStorageTree();
                return _backend.RootHash != Keccak.EmptyTreeHash;
            }
        }

        public void Return()
        {
            _address = null;
            _provider = null;
            _backend = null;
            _wasWritten = false;
            _journalledRound = 0;
            ForgetLastRead();
            _hadStorageBeforeBlock = false;
            _storageRootSeen = false;
            _wasCleared = false;
            _accountHinted = false;
            _hasSlotHint = false;
            // A later block may never detach its changes, and would then read whatever this one left behind.
            BlockEndFate = AccountFate.Present;
            Pool.Return(this);
        }

        /// <summary>Whether the write journal may hold a cell belonging to this contract.</summary>
        /// <remarks>
        /// Distinct from <c>_wasWritten</c>, which is set when a change is applied at commit time and so is
        /// still false while the block executes. This one is set on the <see cref="PersistentStorageProvider.Set"/>
        /// path before the cell is journaled. <see cref="PersistentStorageProvider.ClearSlot"/> journals zeros without a mark:
        /// a read that skips the probe still sees zero, because <see cref="PersistentStorageProvider.ClearStorage"/> clears the
        /// slot map revertibly in the same journal unit.
        /// It is never cleared while the journal could still hold an entry: a revert leaves it set, costing
        /// only a probe that misses, and contracts are dropped only once the journal is empty.
        /// </remarks>
        public bool HasJournalledWrites => _journalledRound != 0;

        /// <summary>Whether the write journal may hold the cell at <paramref name="index"/> of this contract in the given originals round.</summary>
        /// <remarks>
        /// Every round ends with the journal empty, so a mark from an earlier round cannot cover a live entry.
        /// A reused round number after the counter wraps only reports a stale mark, which costs a probe that misses.
        /// Within a round the marks are a one-cache-line filter over the slot's low nine bits: a contract that writes
        /// some hundred slots and goes on reading others still skips the probe for most of them, and a colliding slot
        /// only costs a probe that misses.
        /// </remarks>
        public bool MayHaveJournalled(ulong round, in UInt256 index) =>
            _journalledRound == round && (_journalledSlots[SlotFilterWord(in index)] & SlotFilterBit(in index)) != 0;

        /// <summary>Marks that this contract has journalled a write to the slot at <paramref name="index"/> this block and this round.</summary>
        /// <remarks>Also runs off the block thread: the sequential BAL apply executes as iteration 0 of the
        /// parallel executor's loop, whose join publishes the flag before the block thread reads it.</remarks>
        public void MarkJournalled(in UInt256 index)
        {
            ulong round = Provider._originalsRound;
            if (_journalledRound != round)
            {
                _journalledRound = round;
                _journalledSlots = default;
            }

            _journalledSlots[SlotFilterWord(in index)] |= SlotFilterBit(in index);
        }

        private const int JournalFilterWords = 8;

        [InlineArray(JournalFilterWords)]
        private struct JournalFilter
        {
            private ulong _first;
        }

        private static int SlotFilterWord(in UInt256 index) => (int)(index.u0 >> 6) & (JournalFilterWords - 1);

        // The shift count is taken mod 64, so this keys on the low six bits of the slot.
        private static ulong SlotFilterBit(in UInt256 index) => 1UL << (int)index.u0;

        public bool TryGetRoundOriginal(in UInt256 index, ulong round, out UInt256 original)
        {
            ref StorageChangeTrace entry = ref BlockChange.GetValueRefOrNullRef(in index);
            if (Unsafe.IsNullRef(ref entry) || entry.CapturedRound != round)
            {
                original = default;
                return false;
            }

            original = entry.After;
            return true;
        }

        public void SaveChange(in StorageCell storageCell, in UInt256 value)
        {
            ref StorageChangeTrace valueChanges = ref BlockChange.GetValueRefOrAddDefault(storageCell.Index, out bool exists);
            Save(in storageCell, in value, ref valueChanges, exists);
        }

        public bool SaveChangeUnlessRoundOriginal(in StorageCell storageCell, in UInt256 value, ulong round)
        {
            ref StorageChangeTrace valueChanges = ref BlockChange.GetValueRefOrAddDefault(storageCell.Index, out bool exists);
            if (exists && valueChanges.CapturedRound == round && valueChanges.After == value) return false;

            Save(in storageCell, in value, ref valueChanges, exists);
            return true;
        }

        private void Save(in StorageCell storageCell, in UInt256 value, ref StorageChangeTrace valueChanges, bool exists)
        {
            ForgetLastRead();
            _wasWritten = true;
            if (!exists || valueChanges.IsInitialValue)
            {
                valueChanges.Set(UInt256.Zero, value, isInitialValue: true);
            }
            else
            {
                valueChanges.Set(valueChanges.Before, value, isInitialValue: false);
            }

            EnsureStorageTree();
            _backend.HintSet(storageCell.Index, value);
        }

        /// <remarks>
        /// A loop over one slot lands here every iteration with the same index. The memo mirrors
        /// <c>BlockChange</c>, and everything that rewrites <c>BlockChange</c> drops it, so the memoized
        /// value cannot go stale; the round is part of the key, so the first read of each round still
        /// captures its original.
        /// </remarks>
        [SkipLocalsInit]
        public void LoadFromTree(in StorageCell storageCell, out UInt256 value)
        {
            PersistentStorageProvider provider = Provider;
            ulong round = provider._originalsRound;
            int slot = (int)storageCell.Index.u0 & (SmallSlotCount - 1);
            if (_lastReadRound == round)
            {
                if (_lastReadIndex.Equals(in storageCell.Index))
                {
                    provider._metrics.IncrementStorageTreeCache();
                    value = _lastReadValue;
                    return;
                }

                if ((_readMask & ((nuint)1 << slot)) != 0 && storageCell.Index.IsUint64 && storageCell.Index.u0 < SmallSlotCount)
                {
                    provider._metrics.IncrementStorageTreeCache();
                    value = _smallReads![slot];
                    return;
                }

                int bucket = slot & (MappedSlotCount - 1);
                if ((_readMask & ((nuint)1 << (SmallSlotCount + bucket))) != 0 &&
                    _mappedReads![bucket].Index.Equals(in storageCell.Index))
                {
                    provider._metrics.IncrementStorageTreeCache();
                    value = _mappedReads[bucket].Value;
                    return;
                }
            }
            else
            {
                _readMask = 0;
            }

            ref StorageChangeTrace valueChange = ref BlockChange.GetValueRefOrAddDefault(storageCell.Index, out bool exists);
            if (!exists)
            {
                bool hadTree = _backend is not null;
                LoadFromTreeStorage(in storageCell, out value);
                if (!hadTree) valueChange = ref BlockChange.GetValueRefOrAddDefault(storageCell.Index, out _);

                valueChange.Set(value, value, isInitialValue: false);
            }
            else
            {
                Provider._metrics.IncrementStorageTreeCache();
                value = valueChange.After;
            }

            if (valueChange.CapturedRound != round)
            {
                // Capture updates the provider's separate originals map, leaving this dictionary ref valid.
                provider.CaptureOriginalValue(storageCell, value);
                valueChange.SetCapturedRound(round);
            }
            else if (storageCell.Index.IsUint64 && storageCell.Index.u0 < SmallSlotCount)
            {
                UInt256[] reads = _smallReads ??= new UInt256[SmallSlotCount];
                if ((_readMask & SmallSlotMask) == 0 && _lastReadRound == round && _lastReadIndex.IsUint64 && _lastReadIndex.u0 < SmallSlotCount)
                {
                    int previous = (int)_lastReadIndex.u0;
                    reads[previous] = _lastReadValue;
                    _readMask |= (nuint)1 << previous;
                }
                reads[slot] = value;
                _readMask |= (nuint)1 << slot;
            }
            else if ((_readMask & MappedReadsDisabled) == 0)
            {
                int bucket = slot & (MappedSlotCount - 1);
                nuint bit = (nuint)1 << (SmallSlotCount + bucket);
                if ((_readMask & bit) != 0)
                {
                    // On a collision, drop the buckets and stop filling them until invalidation, so a scan does not keep replacing them.
                    _readMask = (_readMask & SmallSlotMask) | MappedReadsDisabled;
                }
                else
                {
                    _mappedReads ??= new (UInt256, UInt256)[MappedSlotCount];
                    _mappedReads[bucket] = (storageCell.Index, value);
                    _readMask |= bit;
                }
            }

            _lastReadIndex = storageCell.Index;
            _lastReadValue = value;
            _lastReadRound = round;
        }

        public void LoadFromTreeStorage(in StorageCell storageCell, out UInt256 value)
        {
            Provider._metrics.IncrementStorageTreeReads();

            EnsureStorageTree();
            _backend.Get(storageCell.Index, out value);
        }

        public (int writes, int skipped) ProcessStorageChanges(IWorldStateScopeProvider.IStorageWriteBatch storageWriteBatch)
        {
            // Rewrites BlockChange below, and the commit that normally bumps the round first returns
            // early when nothing was read or written - so drop the memo here rather than rely on that.
            ForgetLastRead();
            EnsureStorageTree();
            using IWorldStateScopeProvider.IStorageWriteBatch _ = storageWriteBatch;

            if (BlockChange.HasClear)
            {
                storageWriteBatch.Clear();
                if (BlockChange.ClearedNonEmptyStorage) Db.Metrics.IncrementStorageCleared();
                BlockChange.UnmarkClear(); // Note: Until the storage write batch is disposed, this BlockCache will pass read through the uncleared storage tree
            }

            // Inserts/updates must be applied before deletes. Final root is identical regardless of order
            // (an MPT is canonical for its key set), but a delete can collapse a branch (compression) which needs
            // resolving the surviving sibling node. Applying deletes last keeps the trie traversal aligned with
            // stateless verifiers that insert before deleting (see EELS client), which may avoid unnecessary branch
            // node collapses causing extra node resolving. So the captured witness node-set matches and partial-trie replay stays consistent.
            return WriteChanges(storageWriteBatch);
        }

        private partial (int writes, int skipped) WriteChanges(IWorldStateScopeProvider.IStorageWriteBatch storageWriteBatch);

        /// <summary>Marks a pending change as committed, writing its value now unless it clears the slot.</summary>
        /// <returns><see langword="false"/> when the change clears the slot, so its delete must follow every write.</returns>
        /// <remarks>Safe while enumerating <see cref="BlockChange"/>: it only overwrites an existing entry, never adds or removes one.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CommitAndWriteUnlessDelete(in UInt256 key, ref StorageChangeTrace change, IWorldStateScopeProvider.IStorageWriteBatch storageWriteBatch)
        {
            UInt256 after = change.After;
            change.Set(after, after, isInitialValue: false);
            if (after.IsZero) return false;

            storageWriteBatch.Set(in key, in after);
            return true;
        }

        private static int WriteDeletes(ReadOnlySpan<UInt256> keys, IWorldStateScopeProvider.IStorageWriteBatch storageWriteBatch)
        {
            foreach (ref readonly UInt256 key in keys)
            {
                storageWriteBatch.Set(in key, UInt256.Zero);
            }

            return keys.Length;
        }

        /// <summary>Whether the contract held storage before the block, or <see langword="null"/> when the block never resolved its tree.</summary>
        public bool? HadStorageBeforeBlock => _storageRootSeen ? _hadStorageBeforeBlock : null;

        /// <summary>
        /// Whether a cache of the contract's pre-block slots must drop them: the block cleared storage the contract held
        /// before it, or removed the account. A contract without storage had no slots to cache.
        /// </summary>
        public bool ClearsPreBlockStorage(bool accountExists) => _hadStorageBeforeBlock && (_wasCleared || !accountExists);

        /// <summary>Writes the block's final value of every slot touched, reads included, into <paramref name="writeBatch"/>.</summary>
        /// <remarks>
        /// Reads only this contract's address and recorded changes. It must never resolve the storage tree, as
        /// <see cref="ProcessStorageChanges"/> does: the scope that owns the tree may already have been disposed by
        /// the time a detached snapshot is written.
        /// </remarks>
        [SkipLocalsInit]
        public void WriteSlots(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch)
        {
            if (BlockChange.Count == 0) return;

            using IWorldStateScopeProvider.IStorageWriteBatch storageWriteBatch = writeBatch.CreateStorageWriteBatch(Address, BlockChange.Count);
            foreach (KeyValuePair<StorageSlotKey, StorageChangeTrace> kvp in BlockChange)
            {
                storageWriteBatch.Set(kvp.Key, kvp.Value.After);
            }
        }

        /// <summary>Whether the block wiped this storage or touched a slot that <paramref name="balChanges"/> does not write.</summary>
        public bool TouchesSlotsOutside(ReadOnlyAccountChanges balChanges)
        {
            if (_wasCleared) return true;

            foreach (KeyValuePair<StorageSlotKey, StorageChangeTrace> kvp in BlockChange)
            {
                if (!balChanges.TryGetDeclaredSlotChanges(kvp.Key, out ReadOnlySlotChanges? slotChanges) || slotChanges is null) return true;
            }

            return false;
        }

        public void RemoveStorageTree() => _backend = null;

        internal static PerContractState Rent(Address address, PersistentStorageProvider persistentStorageProvider)
            => Pool.Rent(address, persistentStorageProvider);

        private static partial class Pool
        {
            private static int _poolCount;

            public static PerContractState Rent(Address address, PersistentStorageProvider provider)
            {
                if (Volatile.Read(ref _poolCount) > 0 && _pool.TryDequeue(out PerContractState? item))
                {
                    Interlocked.Decrement(ref _poolCount);
                    item.Initialize(address, provider);
                    return item;
                }

                return new PerContractState(address, provider);
            }

            public static void Return(PerContractState item)
            {
                const int MaxPooledCount = 2048;

                // shared pool fallback
                if (Interlocked.Increment(ref _poolCount) > MaxPooledCount)
                {
                    Interlocked.Decrement(ref _poolCount);
                    return;
                }

                item.BlockChange.Reset(PooledDictionaryCapacity);
                _pool.Enqueue(item);
            }
        }
    }

    private struct StorageChangeTrace
    {
        public StorageChangeTrace(in UInt256 before, in UInt256 after)
        {
            After = after;
            Before = before;
        }

        public StorageChangeTrace(in UInt256 after)
        {
            After = after;
            Before = UInt256.Zero;
            _metadata = 1;
        }

        public void SetCapturedRound(ulong round) => _metadata = round | (_metadata & 1);

        /// <summary>Overwrites the trace in place, clearing its captured round.</summary>
        /// <remarks>
        /// Assigning a new trace through a ref builds it in a zeroed temporary and block-copies it, and the
        /// guest makes that copy through corelib's out-of-line <c>Memmove</c>; field stores move the words directly.
        /// </remarks>
        public void Set(in UInt256 before, in UInt256 after, bool isInitialValue)
        {
            Before = before;
            After = after;
            _metadata = isInitialValue ? 1UL : 0UL;
        }

        public UInt256 Before { readonly get; private set; }
        public UInt256 After { readonly get; private set; }
        private ulong _metadata;
        public readonly bool IsInitialValue => (_metadata & 1) != 0;
        public readonly bool IsPendingWrite => Before != After || IsInitialValue;
        public readonly ulong CapturedRound => _metadata & ~1UL;
    }
}
