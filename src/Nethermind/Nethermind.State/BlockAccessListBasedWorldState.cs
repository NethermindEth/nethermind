// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing.State;
using Nethermind.Int256;
using Nethermind.Logging;

[assembly: InternalsVisibleTo("Nethermind.Evm.Test")]

namespace Nethermind.State;

public class BlockAccessListBasedWorldState(IWorldState state, ILogManager logManager) : WorldStateDecorator(state)
{
    private ReadOnlyBlockAccessList? _suggestedBlockAccessList;
    private BlockHeader? _suggestedBlockHeader;
    private IWorldState? _parentReader;
    private static readonly ReadOnlyAccountChanges EmptyChanges = new(Address.Zero);
    internal bool AllowUndeclaredFrameReads { private get; set; }
    /// <summary>Set for a block in which a creation wipes pre-block storage; <see langword="null"/> otherwise.</summary>
    internal IPreBlockStorageWriteBacks? PreBlockStorageWriteBacks { private get; set; }
    private WorldState? _parentWorldState;
    private FrozenDictionary<ValueHash256, (uint Index, byte[] Code)>? _codeChangesByHash;
    private uint _blockAccessIndex = 0;
    private Address? _contextAccount;
    private ReadOnlyAccountChanges? _contextChanges;
    private readonly Dictionary<StorageCell, UInt256> _pureReadValues = [];
    private StorageCell _lastPureRead;
    private UInt256 _lastPureReadValue;
    private bool _hasPureRead;
    // A nonconsecutive hit enables the dictionary probe until the next miss.
    private bool _reusePureReads;
    private Address? _lastPureAccountAddress;
    private Account? _lastPureAccount;
    private BalReadCoverage? _readCoverage;
    private UInt256 _scratchBalance;
    private ValueHash256 _scratchCodeHash;
    private readonly TransientStorageProvider _transientStorageProvider = new(logManager);

    // _codeChangesByHash is monotonic across the block (a code blob deployed at any tx is
    // queryable at any later tx), so it is built once per block in Setup and not rebuilt here.
    public void SetBlockAccessIndex(uint index) => _blockAccessIndex = index;

    public void Setup(Block suggestedBlock)
        => Setup(suggestedBlock, null);

    /// <summary>Sets up a BAL-backed execution slice with optional worker-owned storage-read coverage.</summary>
    public void Setup(Block suggestedBlock, BalReadCoverage? readCoverage)
    {
        _contextAccount = null;
        _contextChanges = null;
        _readCoverage = readCoverage;
        _suggestedBlockAccessList = suggestedBlock.BlockAccessList;
        _suggestedBlockHeader = suggestedBlock.Header;
        _pureReadValues.ClearAndTrim();
        _hasPureRead = false;
        _reusePureReads = false;
        _lastPureReadValue = default;
        _lastPureAccountAddress = null;
        _lastPureAccount = null;
        _codeChangesByHash = _suggestedBlockAccessList?.GetCodeChangesByHash();
        _transientStorageProvider.Reset();
    }

    public void SetParentReader(IWorldState parentReader)
    {
        if (_parentReader is not null && !ReferenceEquals(_parentReader, parentReader))
        {
            ThrowParentReaderAlreadyAttached();
        }

        _parentReader = parentReader;
        _parentWorldState = parentReader as WorldState;
    }

    public void ClearParentReader()
    {
        _readCoverage = null;
        AllowUndeclaredFrameReads = false;
        PreBlockStorageWriteBacks = null;
        _parentReader = null;
        _parentWorldState = null;
        _suggestedBlockAccessList = null;
        _suggestedBlockHeader = null;
        _codeChangesByHash = null;
        _contextAccount = null;
        _contextChanges = null;
        _pureReadValues.ClearAndTrim();
        _hasPureRead = false;
        _reusePureReads = false;
        _lastPureReadValue = default;
        _lastPureAccountAddress = null;
        _lastPureAccount = null;
    }

    public class InvalidBlockLevelAccessListException(BlockHeader block, string message) : InvalidBlockException(block, "InvalidBlockLevelAccessList: " + message)
    {
        internal bool UndeclaredAccess { get; init; }
    }

    public override void AddToBalance(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance) => oldBalance = GetBalance(address);

    /// <inheritdoc/>
    /// <remarks>
    /// A prior transaction that only touched an empty account records no indexed change in the suggested
    /// BAL, so the EIP-161 deletion such a touch causes is invisible here: an empty parent account that an
    /// earlier transaction already removed is reported as still existing. Distinguishing that from the
    /// first touch of the same account is not possible from the BAL, which declares both identically, and
    /// this arm favours the first touch. The result is only read by the EIP-161 RIPEMD-160 exception in
    /// <c>VirtualMachine.RunPrecompile</c>, which credits a value-less call only to an account that is
    /// present and empty. Here <see cref="AccountExists"/> means non-empty, so that exception never
    /// reaches this method and the divergence has no effect.
    /// </remarks>
    public override bool AddToBalanceAndCreateIfNotExists(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
    {
        oldBalance = GetBalance(address);
        if (AccountExists(address)) return false;

        ReadOnlyAccountChanges changes = ResolveContext(address);
        if (changes.TryGetLastBalanceChangeBefore(_blockAccessIndex, out _)
            || changes.TryGetLastNonceChangeBefore(_blockAccessIndex, out _)
            || changes.TryGetLastCodeChangeBefore(_blockAccessIndex, out _))
        {
            // EIP-161 removes an account left empty by a prior transaction.
            return true;
        }

        // An unchanged empty parent account still physically exists, despite being logically dead.
        return _parentWorldState is { } parent
            ? ReadParentAccount(parent, address) is null
            : !_parentReader!.AccountExists(address);
    }

    public override void Get(in StorageCell storageCell, out UInt256 value)
    {
        if (TryGetCachedDeclaredRead(in storageCell, out value))
        {
            _readCoverage?.TryMark(in storageCell);
            return;
        }
        GetStorageSlow(in storageCell, out value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GetStorageSlow(in StorageCell storageCell, out UInt256 value)
    {
        if (_reusePureReads && TryReadRevisitedCell(in storageCell, out value))
        {
            _readCoverage?.TryMark(in storageCell);
            return;
        }
        ReadOnlyAccountChanges accountChanges = ResolveContext(storageCell.Address);

        if (accountChanges.TryGetDeclaredSlotChanges(storageCell.Index, out ReadOnlySlotChanges? slotChanges))
        {
            if (slotChanges is null) _readCoverage?.TryMark(storageCell);
            if (slotChanges is not null && slotChanges.TryGetLastBefore(_blockAccessIndex, out StorageChange storageChange))
            {
                value = storageChange.Value;
                return;
            }

            if (CreatedOverPreBlockStorage(storageCell.Address, accountChanges))
            {
                value = default;
                PreBlockStorageWriteBacks?.Resolve(in storageCell, _blockAccessIndex, ref value);
                return;
            }
            if (slotChanges is null && ReadDeclaredStorageSlow(in storageCell, out value)) return;
            _parentReader!.Get(in storageCell, out value);
            return;
        }

        if (AllowUndeclaredFrameReads)
        {
            _parentReader!.Get(in storageCell, out value);
            return;
        }
        throw MissingStorage(storageCell);
    }

    public override void GetOriginal(in StorageCell storageCell, out UInt256 value)
    {
        if (TryGetCachedDeclaredRead(in storageCell, out value)) return;
        GetOriginalStorageSlow(in storageCell, out value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GetOriginalStorageSlow(in StorageCell storageCell, out UInt256 value)
    {
        if (_reusePureReads && TryReadRevisitedCell(in storageCell, out value)) return;
        ReadOnlyAccountChanges accountChanges = ResolveContext(storageCell.Address);

        if (accountChanges.TryGetDeclaredSlotChanges(storageCell.Index, out ReadOnlySlotChanges? slotChanges))
        {
            if (slotChanges is not null && slotChanges.TryGetLastBefore(_blockAccessIndex, out StorageChange storageChange))
            {
                value = storageChange.Value;
                return;
            }

            if (CreatedOverPreBlockStorage(storageCell.Address, accountChanges))
            {
                value = default;
                PreBlockStorageWriteBacks?.Resolve(in storageCell, _blockAccessIndex, ref value);
                return;
            }
            if (slotChanges is null && ReadDeclaredStorageSlow(in storageCell, out value)) return;
            _parentReader!.GetOriginal(in storageCell, out value);
            return;
        }

        if (AllowUndeclaredFrameReads)
        {
            _parentReader!.GetOriginal(in storageCell, out value);
            return;
        }
        throw MissingStorage(storageCell);
    }

    /// <remarks>Writes do not reach this state, so its balance is the one at the start of the transaction.</remarks>
    public override UInt256 GetOriginalBalance(Address address) => GetBalance(address);

    public override void IncrementNonce(Address address, ulong delta, out ulong oldNonce) => oldNonce = GetNonce(address);

    /// <remarks>
    /// Only read-only declarations against an immutable parent enter this cache; Setup and ClearParentReader invalidate it.
    /// On a miss, the caller must overwrite the output through the slow path.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetCachedDeclaredRead(in StorageCell cell, out UInt256 value)
    {
        if (_hasPureRead && _lastPureRead.Index == cell.Index && _lastPureRead.Address == cell.Address)
        {
            value = _lastPureReadValue;
            return true;
        }
        Unsafe.SkipInit(out value);
        return false;
    }

    private bool TryReadRevisitedCell(in StorageCell cell, out UInt256 value)
    {
        if (_pureReadValues.TryGetValue(cell, out value))
        {
            _lastPureRead = cell;
            _lastPureReadValue = value;
            return true;
        }

        _reusePureReads = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ReadDeclaredStorageSlow(in StorageCell cell, out UInt256 value)
    {
        value = default;
        if (_parentWorldState is not { } worldState) return false;
        ref UInt256 cached = ref CollectionsMarshal.GetValueRefOrAddDefault(_pureReadValues, cell, out bool exists);
        // The concrete parent reads its own caches and cannot resize this worker's dictionary.
        if (exists) _reusePureReads = true;
        else worldState.GetPureReadStorage(in cell, out cached);
        value = cached;
        _lastPureRead = cell;
        _lastPureReadValue = value;
        _hasPureRead = true;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Account? ReadParentAccount(WorldState parent, Address address)
    {
        if (ReferenceEquals(address, _lastPureAccountAddress)) return _lastPureAccount;
        Account? account = parent.GetPureReadAccount(address);
        _lastPureAccountAddress = address;
        _lastPureAccount = account;
        return account;
    }

    public override void SetNonce(Address address, in ulong nonce) { }

    public override bool InsertCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec, bool isGenesis = false)
        => true;

    public override void InsertTransientCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec) { }

    public override bool AdoptCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec)
        => true;

    /// <inheritdoc/>
    /// <remarks>Reads can come from the current BAL slice even when the parent trie has no pending writes.</remarks>
    public override bool MayHavePendingStorage(Address address) => true;

    public override void Set(in StorageCell storageCell, in UInt256 newValue) { }

    public override void Set(in StorageCell storageCell, in UInt256 newValue, in UInt256 currentValue) { }

    public override ref readonly UInt256 GetBalance(Address address)
    {
        ReadOnlyAccountChanges accountChanges = ResolveContext(address);

        if (accountChanges.TryGetLastBalanceChangeBefore(_blockAccessIndex, out BalanceChange balanceChange))
        {
            _scratchBalance = balanceChange.Value;
            return ref _scratchBalance;
        }
        if (_parentWorldState is { } worldState)
        {
            Account? account = ReadParentAccount(worldState, address);
            _scratchBalance = account?.Balance ?? UInt256.Zero;
            return ref _scratchBalance;
        }
        return ref _parentReader!.GetBalance(address);
    }

    public override ulong GetNonce(Address address)
    {
        ReadOnlyAccountChanges accountChanges = ResolveContext(address);

        return accountChanges.TryGetLastNonceChangeBefore(_blockAccessIndex, out NonceChange nonceChange)
            ? nonceChange.Value
            : _parentWorldState is { } worldState
                ? ReadParentAccount(worldState, address)?.Nonce ?? 0
                : _parentReader!.GetNonce(address);
    }

    public override ref readonly ValueHash256 GetCodeHash(Address address)
    {
        ReadOnlyAccountChanges accountChanges = ResolveContext(address);

        if (accountChanges.TryGetLastCodeChangeBefore(_blockAccessIndex, out CodeChange codeChange))
        {
            _scratchCodeHash = codeChange.CodeHash;
            return ref _scratchCodeHash;
        }
        if (_parentWorldState is { } worldState)
        {
            Account? account = ReadParentAccount(worldState, address);
            _scratchCodeHash = account?.CodeHash.ValueHash256 ?? Keccak.OfAnEmptyString.ValueHash256;
            return ref _scratchCodeHash;
        }
        return ref _parentReader!.GetCodeHash(address);
    }

    public override ReadOnlyMemory<byte> GetCode(Address address)
    {
        ReadOnlyAccountChanges accountChanges = ResolveContext(address);

        return accountChanges.TryGetLastCodeChangeBefore(_blockAccessIndex, out CodeChange codeChange)
            ? codeChange.IsAdopted ? GetAdoptedCode(codeChange.CodeHash) : codeChange.Code
            : _parentWorldState is { } worldState
                ? ReadParentAccount(worldState, address) is { } account ? worldState.GetCode(account.CodeHash.ValueHash256) : Array.Empty<byte>()
                : _parentReader!.GetCode(address);
    }

    /// <returns>Declared code, or <c>default</c> for code the block does not declare, so callers read by address.</returns>
    public override ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash)
        => TryGetDeclaredCode(in codeHash, out byte[]? code) ? code : default;

    public override void SubtractFromBalance(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance) => oldBalance = GetBalance(address);

    public override void DeleteAccount(Address address) { }

    public override void CreateAccount(Address address, in UInt256 balance, in ulong nonce = default) { }

    public override void CreateAccountIfNotExists(Address address, in UInt256 balance, in ulong nonce = default) { }

    public override bool TryGetAccount(Address address, out AccountStruct account)
    {
        ReadOnlyAccountChanges accountChanges = ResolveContext(address);

        bool exists;
        if (_parentWorldState is { } worldState)
        {
            account = (ReadParentAccount(worldState, address) ?? Account.TotallyEmpty).ToStruct();
            exists = !account.IsTotallyEmpty;
        }
        else
        {
            exists = _parentReader!.TryGetAccount(address, out account);
        }
        ulong nonce = exists ? account.Nonce : 0;
        UInt256 balance = exists ? account.Balance : UInt256.Zero;
        ValueHash256 storageRoot = exists ? account.StorageRoot : Keccak.EmptyTreeHash.ValueHash256;
        ValueHash256 codeHash = exists ? account.CodeHash : Keccak.OfAnEmptyString.ValueHash256;

        bool hasPriorChange = false;
        if (accountChanges.TryGetLastNonceChangeBefore(_blockAccessIndex, out NonceChange nonceChange))
        {
            nonce = nonceChange.Value;
            hasPriorChange = true;
        }

        if (accountChanges.TryGetLastBalanceChangeBefore(_blockAccessIndex, out BalanceChange balanceChange))
        {
            balance = balanceChange.Value;
            hasPriorChange = true;
        }

        if (accountChanges.TryGetLastCodeChangeBefore(_blockAccessIndex, out CodeChange codeChange))
        {
            codeHash = codeChange.CodeHash;
            hasPriorChange |= codeChange.IsAdopted || codeChange.Code.Length != 0;
        }

        if (!exists && !hasPriorChange)
        {
            account = AccountStruct.TotallyEmpty;
            return false;
        }

        account = new(nonce, balance, storageRoot, codeHash);
        return true;
    }

    // BAL-backed account/storage mutations are restored by the generated BAL journal;
    // the world-state snapshot only owns transient storage for this wrapper.
    public override void Restore(Snapshot snapshot)
        => _transientStorageProvider.Restore(snapshot.StorageSnapshot.TransientStorageSnapshot);

    public override Snapshot TakeSnapshot(bool newTransactionStart = false)
    {
        int transientSnapshot = _transientStorageProvider.TakeSnapshot(newTransactionStart);
        return new Snapshot(new Snapshot.Storage(Snapshot.EmptyPosition, transientSnapshot), Snapshot.EmptyPosition);
    }

    public override bool AccountExists(Address address)
        // EIP-161 non-emptiness of the effective state at this index: reading only the parent would miss
        // same-block deletions and wrongly refund EIP-8037 create-state gas on a later CREATE2 over the address.
        // Derived types may override the individual getters; only the exact type may take the direct-array path.
        => GetType() == typeof(BlockAccessListBasedWorldState)
            ? HasAccountState(address) || IsUnchangedEmptyWithStorage(address)
            : !GetBalance(address).IsZero || GetNonce(address) != 0 || IsContract(address);

    /// <summary>
    /// Whether <paramref name="address"/> is an empty parent account that holds storage and no earlier index changed.
    /// </summary>
    /// <remarks>
    /// Such an account physically exists, as it does for sequential execution, so a zero-value call reaches it and its
    /// EIP-161 removal is recorded. A removal by an earlier transaction of the block leaves no trace in the block access
    /// list, so a later transaction still sees the account.
    /// </remarks>
    private bool IsUnchangedEmptyWithStorage(Address address)
    {
        ReadOnlyAccountChanges changes = ResolveContext(address);
        if (changes.TryGetLastBalanceChangeBefore(_blockAccessIndex, out _)
            || changes.TryGetLastNonceChangeBefore(_blockAccessIndex, out _)
            || changes.TryGetLastCodeChangeBefore(_blockAccessIndex, out _))
        {
            return false;
        }

        return _parentWorldState is { } parent
            ? ReadParentAccount(parent, address) is { IsEmpty: true, HasStorage: true }
            : _parentReader!.TryGetAccount(address, out AccountStruct account) && account is { IsEmpty: true, HasStorage: true };
    }

    /// <summary>Whether a contract creation at an earlier index replaced the storage the account held before the block.</summary>
    /// <remarks>
    /// Only a creation sets the nonce of a parent account with a zero nonce: no key signs for the accounts that hold
    /// storage with a zero nonce (EIP-8253). An account with a zero nonce and no storage has no parent storage to hide.
    /// </remarks>
    private bool CreatedOverPreBlockStorage(Address address, ReadOnlyAccountChanges changes)
        => changes.TryGetLastNonceChangeBefore(_blockAccessIndex, out _)
            && (_parentWorldState is { } parent
                ? (ReadParentAccount(parent, address)?.Nonce ?? 0) == 0
                : _parentReader!.GetNonce(address) == 0);

    public override bool IsContract(Address address)
        => GetCodeHash(address) != Keccak.OfAnEmptyString;

    public override bool IsDeadAccount(Address address)
        // Same exact-type gate as AccountExists, for the same reason.
        => GetType() == typeof(BlockAccessListBasedWorldState)
            ? !HasAccountState(address)
            : !AccountExists(address) ||
                (GetBalance(address) == 0 &&
                GetNonce(address) == 0 &&
                GetCodeHash(address) == Keccak.OfAnEmptyString);

    private bool HasAccountState(Address address)
    {
        ReadOnlyAccountChanges changes = ResolveContext(address);
        if (changes.TryGetLastBalanceChangeBefore(_blockAccessIndex, out BalanceChange balance)
            ? !balance.Value.IsZero
            : _parentWorldState is { } balanceParent
                ? !(ReadParentAccount(balanceParent, address)?.Balance ?? UInt256.Zero).IsZero
                : !_parentReader!.GetBalance(address).IsZero)
        {
            return true;
        }

        if (changes.TryGetLastNonceChangeBefore(_blockAccessIndex, out NonceChange nonce)
            ? nonce.Value != 0
            : _parentWorldState is { } nonceParent
                ? (ReadParentAccount(nonceParent, address)?.Nonce ?? 0) != 0
                : _parentReader!.GetNonce(address) != 0)
        {
            return true;
        }

        return changes.TryGetLastCodeChangeBefore(_blockAccessIndex, out CodeChange code)
            ? code.CodeHash != Keccak.OfAnEmptyString
            : _parentWorldState is { } codeParent
                ? (ReadParentAccount(codeParent, address)?.CodeHash.ValueHash256 ?? Keccak.OfAnEmptyString.ValueHash256) != Keccak.OfAnEmptyString
                : _parentReader!.GetCodeHash(address) != Keccak.OfAnEmptyString;
    }

    public override void ClearStorage(Address address) { }

    public override bool TryGetStorageBeforeClear(in StorageCell storageCell, out UInt256 value)
    {
        value = default;
        return false;
    }

    // BAL-backed mutations do not own MPT changes; CommitTree still delegates to commit the parent tree.
    public override void Commit(IReleaseSpec releaseSpec, IWorldStateTracer tracer, bool isGenesis = false, bool commitRoots = true) { }

    public override void DecrementNonce(Address address, ulong delta) { }

    public override void RecalculateStateRoot() { }

    public override void Reset(bool resetBlockChanges = true) { }

    public override ArrayPoolList<AddressAsKey> GetAccountChanges()
    {
        CheckInitialized();
        return _suggestedBlockAccessList.GetStateChangedAddresses();
    }

    public override void GetTransientState(in StorageCell storageCell, out UInt256 value)
        => _transientStorageProvider.Get(in storageCell, out value);

    public override void SetTransientState(in StorageCell storageCell, in UInt256 newValue)
        => _transientStorageProvider.Set(in storageCell, newValue);

    public override void ResetTransient()
        => _transientStorageProvider.Reset();

    [MemberNotNull(nameof(_suggestedBlockAccessList), nameof(_suggestedBlockHeader))]
    private void CheckInitialized()
    {
        if (_suggestedBlockAccessList is null)
            ThrowNotInitialized(nameof(_suggestedBlockAccessList));

        if (_suggestedBlockHeader is null)
            ThrowNotInitialized(nameof(_suggestedBlockHeader));
    }

    private IWorldState GetParentReader()
    {
        if (_parentReader is null)
        {
            ThrowNotInitialized(nameof(_parentReader));
        }

        return _parentReader;
    }

    private BlockHeader SuggestedBlockHeader
        => _suggestedBlockHeader ?? throw new InvalidOperationException($"{nameof(_suggestedBlockHeader)} was not initialized.");

    private ReadOnlyAccountChanges GetAccountChangesOrThrow(Address address)
    {
        Debug.Assert(_suggestedBlockAccessList is not null);
        ReadOnlyAccountChanges? accountChanges = _suggestedBlockAccessList.GetAccountChanges(address);
        if (accountChanges is null)
        {
            if (AllowUndeclaredFrameReads) return EmptyChanges;
            throw MissingAccount(address);
        }

        return accountChanges;
    }

    private ReadOnlyAccountChanges ResolveContext(Address address)
    {
        // A cached context has passed setup and parent validation. Setup and ClearParentReader invalidate it.
        // Value equality on the 20 bytes, deliberately unlike ReadParentAccount's ReferenceEquals memo:
        // distinct Address instances for the same account are common here and must hit.
        if (address.Equals(_contextAccount))
        {
            return _contextChanges!;
        }
        return ResolveContextMiss(address);
    }

    private ReadOnlyAccountChanges ResolveContextMiss(Address address)
    {
        CheckInitialized();
        // Parent-reader wiring is validated first: its failure is a node-side bug (InvalidOperationException)
        // and must not be masked by the undeclared-address InvalidBlockException.
        GetParentReader();
        ReadOnlyAccountChanges accountChanges = GetAccountChangesOrThrow(address);
        _contextChanges = accountChanges;
        _contextAccount = address;
        return accountChanges;
    }

    /// <remarks>
    /// EIP-8298: adopted bytecode is declared at a lower block access index or is in the pre-block state.
    /// A hash found in neither is a malformed BAL, so it must surface as <see cref="InvalidBlockLevelAccessListException"/>
    /// so the block is rejected as invalid, not as the code database's <see cref="InvalidOperationException"/>.
    /// </remarks>
    private ReadOnlyMemory<byte> GetAdoptedCode(in ValueHash256 codeHash)
    {
        if (TryGetDeclaredCode(in codeHash, out byte[]? code)) return code;

        IWorldState parentReader = GetParentReader();
        ReadOnlyMemory<byte> parentCode;
        try
        {
            parentCode = parentReader.GetCode(in codeHash);
        }
        catch (InvalidOperationException)
        {
            parentCode = default;
        }

        return parentCode.IsNull() ? ThrowMissingAdoptedCode(in codeHash) : parentCode;
    }

    private bool TryGetDeclaredCode(in ValueHash256 codeHash, [NotNullWhen(true)] out byte[]? code)
    {
        code = null;

        if (_codeChangesByHash is { } codeChangesByHash
            && codeChangesByHash.TryGetValue(codeHash, out (uint Index, byte[] Code) entry)
            && entry.Index < _blockAccessIndex)
        {
            code = entry.Code;
            return true;
        }
        return false;
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowNotInitialized(string fieldName)
        => throw new InvalidOperationException($"{fieldName} was not initialized.");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowParentReaderAlreadyAttached()
        => throw new InvalidOperationException($"{nameof(_parentReader)} is already attached.");

    private InvalidBlockLevelAccessListException MissingAccount(Address address)
        => new(SuggestedBlockHeader, $"Suggested block-level access list missing account changes for {address} at index {_blockAccessIndex}.") { UndeclaredAccess = true };

    [DoesNotReturn, StackTraceHidden]
    private ReadOnlyMemory<byte> ThrowMissingAdoptedCode(in ValueHash256 codeHash)
        => throw new InvalidBlockLevelAccessListException(SuggestedBlockHeader, $"Adopted code {codeHash} at index {_blockAccessIndex} is neither declared at a lower index nor in the parent state.");

    private InvalidBlockLevelAccessListException MissingStorage(in StorageCell storageCell)
        => new(SuggestedBlockHeader, $"Storage access for {storageCell.Address} not in block access list at index {_blockAccessIndex}.") { UndeclaredAccess = true };
}
