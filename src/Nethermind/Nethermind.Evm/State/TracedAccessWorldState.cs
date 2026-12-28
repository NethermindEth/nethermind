// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Evm.State;

/// <remarks>
/// Records only while <see cref="SetGeneratingBlockAccessList"/> holds a slice, so the decorator can sit
/// idle in a simulation stack; with none installed every member delegates to the decorated state.
/// <see cref="Clear"/>, <see cref="SetIndex"/> and <see cref="IncrementIndex"/> instead go through the
/// guarded <see cref="GeneratingBlockAccessList"/>, so a missed setup in block processing fails fast with
/// an <see cref="InvalidOperationException"/> naming it instead of emitting an empty BAL.
/// </remarks>
public partial class TracedAccessWorldState(IWorldState state, bool parallel) : WorldStateDecorator(state), IBlockAccessListSource
{
    private BlockAccessListAtIndex? _generatingBlockAccessList;
    private int _systemAccountReadSuppressionDepth;
    private UInt256 _scratchBalance;
    private ValueHash256 _scratchCodeHash;
    // Single-slot cache for the last storage cell read: a repeated same-cell SLOAD skips the BAL
    // read-recording. Reset in Clear() and Restore() (a revert can un-record the cell's slot).
    private StorageCell _lastReadStorageCell;
    private AccountChangesAtIndex? _lastReadStorageChanges;

    /// <summary>Optional worker coverage replacing materialization of declared read-only slots.</summary>
    /// <remarks>Set only between execution slices, with the same coverage used by the BAL-backed state.</remarks>
    public BalReadCoverage? ReadCoverage { get; set; }

    public BlockAccessListAtIndex? GetGeneratingBlockAccessList() => _generatingBlockAccessList;
    public void SetGeneratingBlockAccessList(BlockAccessListAtIndex? bal)
    {
        // The cached entry belongs to the outgoing slice, so it cannot survive the swap.
        _lastReadStorageChanges = null;
        _generatingBlockAccessList = bal;
    }

    public override void AddToBalance(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
    {
        if (_generatingBlockAccessList is null) { base.AddToBalance(address, in balanceChange, spec, out oldBalance); return; }

        UInt256? currentBalance = GetBalanceCurrent(address);
        base.AddToBalance(address, balanceChange, spec, out oldBalance);
        oldBalance = currentBalance ?? oldBalance;

        UInt256 newBalance = oldBalance + balanceChange;
        if (!ShouldSuppressSystemUserZeroBalanceChange(address, in balanceChange))
        {
            _generatingBlockAccessList.AddBalanceChange(address, oldBalance, newBalance);
            if (balanceChange.IsZero) RecordEmptyTouch(_generatingBlockAccessList, address);
        }
    }

    public override bool AddToBalanceAndCreateIfNotExists(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
    {
        if (_generatingBlockAccessList is null) return base.AddToBalanceAndCreateIfNotExists(address, in balanceChange, spec, out oldBalance);

        // Single probe: a miss in GetAccountChanges is not memoized, so re-deriving existence and
        // balance from the address would be three full dictionary misses on first touch.
        AccountChangesAtIndex? accountChanges = _generatingBlockAccessList.GetAccountChanges(address);
        bool? currentlyExists = accountChanges?.AccountExists ?? AccountExistsCurrent(accountChanges);
        UInt256? currentBalance = accountChanges?.BalanceChange?.Value;
        bool wasCreated = base.AddToBalanceAndCreateIfNotExists(address, balanceChange, spec, out oldBalance);
        oldBalance = currentBalance ?? oldBalance;
        wasCreated = currentlyExists.HasValue ? !currentlyExists.Value : wasCreated;

        UInt256 newBalance = oldBalance + balanceChange;
        if (!ShouldSuppressSystemUserZeroBalanceChange(address, in balanceChange))
        {
            // Skip the GetOrAddAccountChanges probe when physical existence is already recorded.
            if (accountChanges?.AccountExists is not true) _generatingBlockAccessList.RecordAccountExistence(address, true);
            // A zero credit records only the account's entry, which the line above or an earlier access already made.
            if (!balanceChange.IsZero) _generatingBlockAccessList.AddBalanceChange(address, oldBalance, newBalance);
            else RecordEmptyTouch(_generatingBlockAccessList, address);
        }

        return wasCreated;
    }

    private enum SlotStoreRead { None, FirstInBlock, Repeat }

    /// <summary>Reads the cell through the guest's world state, which also tells whether the block read it before.</summary>
    /// <remarks>
    /// Left <see cref="SlotStoreRead.None"/>, the caller reads the value itself. Only the guest, whose world state marks
    /// a slot's first read in the block, implements it.
    /// </remarks>
    partial void ReadThroughSlotStore(in StorageCell storageCell, ref UInt256 value, ref SlotStoreRead read);

    public override IDisposable? BeginSystemAccountReadSuppression() => new SystemAccountReadSuppressionScope(this);

    public override void Get(in StorageCell storageCell, out UInt256 value)
    {
        if (_generatingBlockAccessList is null)
        {
            base.Get(in storageCell, out value);
            return;
        }

        // Already recorded this exact cell; reuse its entry and skip the read-recording.
        if (_lastReadStorageChanges is { } cached && _lastReadStorageCell.Equals(storageCell))
        {
            GetInternal(cached, in storageCell, out value);
            return;
        }

        GetStorageSlow(in storageCell, out value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GetStorageSlow(in StorageCell storageCell, out UInt256 value)
    {
        value = default;
        SlotStoreRead slotStoreRead = SlotStoreRead.None;
        if (!parallel) ReadThroughSlotStore(in storageCell, ref value, ref slotStoreRead);
        if (slotStoreRead == SlotStoreRead.Repeat)
        {
            _lastReadStorageChanges = null;
            return;
        }

        bool covered = ReadCoverage?.TryMark(storageCell) == true;
        AccountChangesAtIndex accountChanges = GeneratingBlockAccessList.RecordReadAndGet(storageCell.Address);
        _lastReadStorageCell = storageCell;
        _lastReadStorageChanges = accountChanges;

        if (parallel)
        {
            if (accountChanges.StorageChanges.TryGetValue(in storageCell.Index, out StorageChange change))
            {
                value = change.Value;
                return;
            }

            if (!covered) accountChanges.AddStorageRead(in storageCell.Index);
            if (accountChanges.PreBlockStorageWipe == PreBlockStorageWipe.Created)
            {
                if (!covered && slotStoreRead == SlotStoreRead.None) base.Get(in storageCell, out _);
                // A write that netted back to the pre-block value leaves no change, only that value as the prestate.
                accountChanges.TryGetPreTxStorage(in storageCell.Index, out value);
                return;
            }
        }
        // The decorated state already holds this transaction's writes, so the value needs no change lookup.
        else if (!covered) accountChanges.AddStorageReadUnchecked(in storageCell.Index);

        if (slotStoreRead == SlotStoreRead.None) base.Get(in storageCell, out value);
    }

    public override void IncrementNonce(Address address, ulong delta, out ulong oldNonce)
    {
        if (_generatingBlockAccessList is null) { base.IncrementNonce(address, delta, out oldNonce); return; }

        ulong? currentNonce = GetNonceCurrent(address);
        base.IncrementNonce(address, delta, out oldNonce);
        oldNonce = currentNonce ?? oldNonce;
        _generatingBlockAccessList.AddNonceChange(address, oldNonce, oldNonce + delta);
    }

    public override void SubtractFromBalanceAndSetNonce(Address address, in UInt256 balanceChange, ulong nonce, IReleaseSpec spec)
    {
        if (_generatingBlockAccessList is null) State.SubtractFromBalanceAndSetNonce(address, in balanceChange, nonce, spec);
        else base.SubtractFromBalanceAndSetNonce(address, in balanceChange, nonce, spec);
    }

    public override void SetNonce(Address address, in ulong nonce)
    {
        if (_generatingBlockAccessList is null) { base.SetNonce(address, nonce); return; }

        // Deliberately no AddAccountRead: the probe belongs to the tracer, not the caller, and EIP-7928 lists
        // only actual changes.
        ulong oldNonce = GetNonceInternal(address);
        base.SetNonce(address, nonce);
        if (nonce != oldNonce)
        {
            _generatingBlockAccessList.AddNonceChange(address, oldNonce, nonce);
        }
    }

    public override bool InsertCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec, bool isGenesis = false)
    {
        if (_generatingBlockAccessList is not null)
        {
            _generatingBlockAccessList.AddCodeChange(address, GetCodeInternal(address), code);
        }
        return base.InsertCode(address, codeHash, code, spec, isGenesis);
    }

    /// <remarks>
    /// Recorded like <see cref="InsertCode"/> so a parallel run reads the code within the transaction; the
    /// finalizing <see cref="DeleteAccount"/> drops the change, so the account has no code change in the list.
    /// </remarks>
    public override void InsertTransientCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec)
    {
        _generatingBlockAccessList?.AddCodeChange(address, GetCodeInternal(address), code);
        base.InsertTransientCode(address, in codeHash, code, spec);
    }

    public override bool AdoptCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec)
    {
        _generatingBlockAccessList?.AddAdoptedCodeChange(address, GetCodeInternal(address), code, in codeHash);
        return base.AdoptCode(address, in codeHash, code, spec);
    }

    public override void Set(in StorageCell storageCell, in UInt256 newValue)
    {
        if (_generatingBlockAccessList is null)
        {
            base.Set(in storageCell, in newValue);
            return;
        }

        GetInternal(in storageCell, out UInt256 oldValue);
        Set(in storageCell, in newValue, in oldValue);
    }

    public override void Set(in StorageCell storageCell, in UInt256 newValue, in UInt256 currentValue)
    {
        if (_generatingBlockAccessList is null)
        {
            base.Set(in storageCell, in newValue, in currentValue);
            return;
        }

        RecordStorageWrite(_generatingBlockAccessList, in storageCell, in currentValue, in newValue);
        State.Set(in storageCell, in newValue, in currentValue);
    }

    /// <summary>Records a storage write in the block access list, seeding the slot's value from before a clear in the transaction.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RecordStorageWrite(BlockAccessListAtIndex generatingBlockAccessList, in StorageCell storageCell, in UInt256 currentValue, in UInt256 newValue)
    {
        int slotHint = -1;
        RecordStorageWrite(generatingBlockAccessList, in storageCell, in currentValue, in newValue, ref slotHint);
    }

    /// <param name="slotHint">Where the block access list found the slot's record last; see <see cref="BlockAccessListAtIndex.AddStorageChange(Address, in UInt256, in UInt256, in UInt256, ref int)"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RecordStorageWrite(BlockAccessListAtIndex generatingBlockAccessList, in StorageCell storageCell, in UInt256 currentValue, in UInt256 newValue,
        ref int slotHint)
    {
        AssertCurrentStorageValue(in storageCell, in currentValue);
        if (State.TryGetStorageBeforeClear(in storageCell, out UInt256 beforeClear)
            || (currentValue != newValue && TryGetStorageBeforeWipe(in storageCell, out beforeClear)))
            generatingBlockAccessList.SeedPreTxStorage(storageCell.Address, in storageCell.Index, in beforeClear);
        generatingBlockAccessList.AddStorageChange(storageCell.Address, in storageCell.Index, in currentValue, in newValue, ref slotHint);
    }

    [Conditional("DEBUG")]
    private void AssertCurrentStorageValue(in StorageCell cell, in UInt256 expected)
    {
        GetInternal(in cell, out UInt256 actual);
        Debug.Assert(actual == expected, "Storage must not change between reading the current value and recording the write.");
    }

    public override ref readonly UInt256 GetBalance(Address address)
    {
        if (_generatingBlockAccessList is null) return ref base.GetBalance(address);

        AccountChangesAtIndex? accountChanges = RecordReadAndGetChanges(address);
        // Tested before it is read: matching the nullable whole copies it, change or not.
        if (accountChanges is not null && accountChanges.BalanceChange.HasValue)
        {
            _scratchBalance = accountChanges.BalanceChange.GetValueOrDefault().Value;
            return ref _scratchBalance;
        }
        return ref base.GetBalance(address);
    }

    public override ulong GetNonce(Address address)
    {
        if (_generatingBlockAccessList is null) return base.GetNonce(address);

        AddAccountRead(address);
        return GetNonceInternal(address);
    }

    public override ref readonly ValueHash256 GetCodeHash(Address address)
    {
        if (_generatingBlockAccessList is null) return ref base.GetCodeHash(address);

        AccountChangesAtIndex? accountChanges = RecordReadAndGetChanges(address);
        if (accountChanges is not null && accountChanges.CodeChange.HasValue)
        {
            _scratchCodeHash = accountChanges.CodeChange.GetValueOrDefault().CodeHash;
            return ref _scratchCodeHash;
        }
        return ref base.GetCodeHash(address);
    }

    public override ReadOnlyMemory<byte> GetCode(Address address)
    {
        if (_generatingBlockAccessList is null) return base.GetCode(address);

        AddAccountRead(address);
        return GetCodeInternal(address);
    }

    public override void SubtractFromBalance(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
    {
        if (_generatingBlockAccessList is null) { base.SubtractFromBalance(address, in balanceChange, spec, out oldBalance); return; }

        oldBalance = 0;

        // Intentionally not gated on read suppression: system transactions debit Address.SystemUser
        // as their sender, and that zero touch must stay out of BALs.
        if (address == Address.SystemUser && balanceChange.IsZero)
        {
            return;
        }

        UInt256? currentBalance = GetBalanceCurrent(address);
        base.SubtractFromBalance(address, balanceChange, spec, out oldBalance);
        oldBalance = currentBalance ?? oldBalance;

        UInt256 newBalance = oldBalance - balanceChange;
        _generatingBlockAccessList.AddBalanceChange(address, oldBalance, newBalance);
    }

    public override void DeleteAccount(Address address)
    {
        _generatingBlockAccessList?.DeleteAccount(address, GetBalanceInternal(address));
        base.DeleteAccount(address);
        _generatingBlockAccessList?.RecordAccountExistence(address, false);
    }

    public override void CreateAccount(Address address, in UInt256 balance, in ulong nonce = default)
    {
        RecordCreateAccount(address, balance, nonce);
        base.CreateAccount(address, balance, nonce);
    }

    public override void CreateAccountIfNotExists(Address address, in UInt256 balance, in ulong nonce = default)
    {
        RecordCreateAccount(address, balance, nonce);
        base.CreateAccountIfNotExists(address, balance, nonce);
    }

    public override bool TryGetAccount(Address address, out AccountStruct account)
    {
        if (_generatingBlockAccessList is null) return base.TryGetAccount(address, out account);

        AddAccountRead(address);
        account = AccountExistsInternal(address) ? new(
            GetNonceInternal(address),
            GetBalanceInternal(address),
            Keccak.EmptyTreeHash, // no caller on either the block or the simulation path reads it
            GetCodeHashInternal(address)) : AccountStruct.TotallyEmpty;
        return !account.IsTotallyEmpty;
    }

    public override void AddAccountRead(Address address)
    {
        if (_systemAccountReadSuppressionDepth == 0 || address != Address.SystemUser)
        {
            _generatingBlockAccessList?.AddAccountRead(address);
        }
    }

    private bool ShouldSuppressSystemUserZeroBalanceChange(Address address, in UInt256 balanceChange)
        => _systemAccountReadSuppressionDepth != 0 && address == Address.SystemUser && balanceChange.IsZero;

    /// <summary>Records physical existence, honoring SystemUser suppression.</summary>
    /// <remarks>
    /// Unlike a read, this creates the account's BAL entry, so an unguarded call would put a
    /// suppressed <see cref="Address.SystemUser"/> into the generated BAL and change its hash.
    /// </remarks>
    private void RecordAccountExistence(Address address, bool exists)
    {
        if (_systemAccountReadSuppressionDepth == 0 || address != Address.SystemUser)
        {
            _generatingBlockAccessList?.RecordAccountExistence(address, exists);
        }
    }

    /// <summary>Records the account read (honoring SystemUser suppression) and returns its change entry in one probe.</summary>
    /// <remarks>Only reached from members that have already established a live slice.</remarks>
    private AccountChangesAtIndex? RecordReadAndGetChanges(Address address)
        // Suppressed SystemUser reads must not be recorded: use a non-mutating lookup.
        => _systemAccountReadSuppressionDepth != 0 && address == Address.SystemUser
            ? _generatingBlockAccessList!.GetAccountChanges(address)
            : _generatingBlockAccessList!.RecordReadAndGet(address);

    /// <summary>The live slice, for the control members that must not silently no-op without one.</summary>
    /// <remarks>Every recording member checks <see cref="_generatingBlockAccessList"/> for null and delegates
    /// to the decorated state instead; see the class remarks.</remarks>
    private BlockAccessListAtIndex GeneratingBlockAccessList
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _generatingBlockAccessList ?? ThrowGeneratingBlockAccessListNotSet();
    }

    [DoesNotReturn, StackTraceHidden]
    private static BlockAccessListAtIndex ThrowGeneratingBlockAccessListNotSet() =>
        throw new InvalidOperationException("Block access list tracing requires a generating block access list to be set.");

    public void SetIndex(uint index)
        => GeneratingBlockAccessList.Index = index;

    public void IncrementIndex()
        => GeneratingBlockAccessList.Index++;

    public void Clear()
    {
        GeneratingBlockAccessList.Clear();
        _systemAccountReadSuppressionDepth = 0;
        _lastReadStorageChanges = null;
    }

    BlockAccessListAtIndex? IBlockAccessListSource.GeneratedBlockAccessList => _generatingBlockAccessList;

    public override void Restore(Snapshot snapshot)
    {
        // A revert can un-record the last cell's slot, so drop the single-slot cache.
        _lastReadStorageChanges = null;
        _generatingBlockAccessList?.Restore(snapshot.BlockAccessListSnapshot);
        base.Restore(snapshot);
    }

    public override Snapshot TakeSnapshot(bool newTransactionStart = false)
    {
        if (_generatingBlockAccessList is null) return base.TakeSnapshot(newTransactionStart);

        int blockAccessListSnapshot = _generatingBlockAccessList.TakeSnapshot();
        Snapshot snapshot = base.TakeSnapshot(newTransactionStart);
        return new(snapshot.StorageSnapshot, snapshot.StateSnapshot, blockAccessListSnapshot);
    }

    public override bool AccountExists(Address address)
    {
        if (_generatingBlockAccessList is null) return base.AccountExists(address);

        AddAccountRead(address);
        return AccountExistsInternal(address);
    }

    public override bool IsContract(Address address)
    {
        if (_generatingBlockAccessList is null) return base.IsContract(address);

        AddAccountRead(address);
        return GetCodeHashInternal(address) != Keccak.OfAnEmptyString;
    }

    public override bool IsDeadAccount(Address address)
    {
        if (_generatingBlockAccessList is null) return base.IsDeadAccount(address);

        AddAccountRead(address);
        return !AccountExistsInternal(address) ||
            (
                GetBalanceInternal(address) == 0 &&
                GetNonceInternal(address) == 0 &&
                GetCodeHashInternal(address) == Keccak.OfAnEmptyString);
    }

    public override void ClearStorage(Address address)
    {
        AddAccountRead(address);
        if (parallel && _generatingBlockAccessList is { } bal && HoldsPreBlockStorage(address))
            bal.RecordPreBlockStorageWipe(address, PreBlockStorageWipe.Created);
        base.ClearStorage(address);
    }

    public override void GetOriginal(in StorageCell storageCell, out UInt256 value)
    {
        if (parallel && WipedInTransaction(in storageCell))
        {
            base.Get(in storageCell, out _);
            value = default;
            return;
        }

        base.GetOriginal(in storageCell, out value);
    }

    /// <summary>
    /// Records a zero credit to an empty account that holds storage from before the block: EIP-161 removes it, with its
    /// storage, if the transaction leaves it empty.
    /// </summary>
    /// <remarks>
    /// Only the parallel executor needs the record: its state comes from the block access list, which cannot express the
    /// removal. Sequential execution removes the storage itself.
    /// </remarks>
    private void RecordEmptyTouch(BlockAccessListAtIndex bal, Address address)
    {
        if (parallel
            && GetBalanceInternal(address).IsZero
            && GetNonceInternal(address) == 0
            && GetCodeHashInternal(address) == Keccak.OfAnEmptyString.ValueHash256
            && HoldsPreBlockStorage(address))
        {
            bal.RecordPreBlockStorageWipe(address, PreBlockStorageWipe.Touched);
        }
    }

    /// <summary>Whether <paramref name="address"/> holds storage in the state the decorated world state reads from.</summary>
    /// <remarks>On the parallel path that is the parent state: slices never write storage roots.</remarks>
    private bool HoldsPreBlockStorage(Address address)
        => base.TryGetAccount(address, out AccountStruct account) && account.HasStorage;

    /// <summary>Whether a creation in this transaction cleared the cell's pre-block storage.</summary>
    /// <remarks>The original value stays zero after later writes to the cell: only the current value follows them.</remarks>
    private bool WipedInTransaction(in StorageCell storageCell)
        => _generatingBlockAccessList is { MayHavePreBlockStorageWipes: true } bal
            && bal.GetAccountChanges(storageCell.Address)?.PreBlockStorageWipe == PreBlockStorageWipe.Created;

    /// <summary>Reads the value a slot held before a creation in this transaction wiped its pre-block storage.</summary>
    /// <remarks>
    /// The block access list nets a write against that value, not against the wiped zero. The decorated state on the
    /// parallel path ignores the wipe, so it still holds the value.
    /// </remarks>
    private bool TryGetStorageBeforeWipe(in StorageCell storageCell, out UInt256 value)
    {
        if (parallel && WipedInTransaction(in storageCell))
        {
            base.Get(in storageCell, out value);
            return true;
        }

        value = default;
        return false;
    }

    public override void DecrementNonce(Address address, ulong delta)
    {
        if (_generatingBlockAccessList is null) { base.DecrementNonce(address, delta); return; }

        ulong? currentNonce = GetNonceCurrent(address);
        base.DecrementNonce(address, delta);
        ulong oldNonce = currentNonce ?? (GetNonce(address) + delta);
        _generatingBlockAccessList.AddNonceChange(address, oldNonce, oldNonce - delta);
    }
    private UInt256 GetBalanceInternal(Address address)
        => GetBalanceCurrent(address) ?? base.GetBalance(address);

    private UInt256? GetBalanceCurrent(Address address)
    {
        AccountChangesAtIndex? accountChanges = _generatingBlockAccessList?.GetAccountChanges(address);
        return accountChanges?.BalanceChange?.Value;
    }

    private ulong GetNonceInternal(Address address)
        => GetNonceCurrent(address) ?? base.GetNonce(address);

    private ulong? GetNonceCurrent(Address address)
    {
        AccountChangesAtIndex? accountChanges = _generatingBlockAccessList?.GetAccountChanges(address);
        return accountChanges?.NonceChange?.Value;
    }

    private byte[]? GetCodeCurrent(Address address)
        => TryGetCodeChangeCurrent(address, out CodeChange? codeChange) ? codeChange.Value.Code : null;

    private bool GetCodeHashCurrent(Address address, [NotNullWhen(true)] out ValueHash256? hash)
    {
        if (TryGetCodeChangeCurrent(address, out CodeChange? codeChange))
        {
            hash = codeChange.Value.CodeHash;
            return true;
        }
        hash = null;
        return false;
    }

    private bool TryGetCodeChangeCurrent(Address address, [NotNullWhen(true)] out CodeChange? codeChange)
    {
        AccountChangesAtIndex? accountChanges = _generatingBlockAccessList?.GetAccountChanges(address);
        codeChange = accountChanges?.CodeChange;
        return codeChange is not null;
    }

    private ReadOnlyMemory<byte> GetCodeInternal(Address address)
        => GetCodeCurrent(address) is { } code ? code : base.GetCode(address);

    private ValueHash256 GetCodeHashInternal(Address address)
        => GetCodeHashCurrent(address, out ValueHash256? hash) ? hash.Value : base.GetCodeHash(address);

    private void GetInternal(in StorageCell storageCell, out UInt256 value)
        => GetInternal(parallel ? _generatingBlockAccessList?.GetAccountChanges(storageCell.Address) : null, in storageCell, out value);

    private void GetInternal(AccountChangesAtIndex? accountChanges, in StorageCell storageCell, out UInt256 value)
    {
        if (parallel && accountChanges is not null)
        {
            if (accountChanges.StorageChanges.TryGetValue(in storageCell.Index, out StorageChange change))
            {
                value = change.Value;
                return;
            }

            if (accountChanges.PreBlockStorageWipe == PreBlockStorageWipe.Created)
            {
                accountChanges.TryGetPreTxStorage(in storageCell.Index, out value);
                return;
            }
        }

        base.Get(in storageCell, out value);
    }

    private bool AccountExistsInternal(Address address)
        => AccountExistsCurrent(address) ?? base.AccountExists(address);

    private bool? AccountExistsCurrent(Address address)
        => AccountExistsCurrent(_generatingBlockAccessList?.GetAccountChanges(address));

    private static bool? AccountExistsCurrent(AccountChangesAtIndex? accountChanges)
    {
        if (accountChanges is not null && (accountChanges.NonceChange is not null || accountChanges.BalanceChange is not null))
        {
            // if nonce or balance is changed in this tx must exist (could have been created this tx)
            return true;
        }

        // EIP-7928: code-only modifications (e.g. EIP-7702 SetCode) also imply existence at this index.
        if (accountChanges?.CodeChange is { Code.Length: > 0 })
        {
            return true;
        }

        return null;
    }

    private void RecordCreateAccount(Address address, in UInt256 balance, in ulong nonce = default)
    {
        AddAccountRead(address);
        RecordAccountExistence(address, true);
        if (!balance.IsZero)
        {
            _generatingBlockAccessList?.AddBalanceChange(address, 0, balance);
        }
        if (nonce != 0)
        {
            _generatingBlockAccessList?.AddNonceChange(address, 0, nonce);
        }
    }

    private sealed class SystemAccountReadSuppressionScope : IDisposable
    {
        private TracedAccessWorldState? _stateProvider;

        public SystemAccountReadSuppressionScope(TracedAccessWorldState stateProvider)
        {
            _stateProvider = stateProvider;
            stateProvider._systemAccountReadSuppressionDepth++;
        }

        public void Dispose()
        {
            TracedAccessWorldState? stateProvider = _stateProvider;
            if (stateProvider is null)
            {
                return;
            }

            _stateProvider = null;
            stateProvider._systemAccountReadSuppressionDepth--;
        }
    }
}
