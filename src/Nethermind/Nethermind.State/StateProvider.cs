// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Resettables;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing.State;
using Nethermind.Int256;
using Nethermind.Logging;
using static Nethermind.State.StateProvider;

namespace Nethermind.State;

internal partial class StateProvider(ILogManager logManager, LocalMetrics metrics,
    int initialAccountCapacity = WorldState.DefaultInitialAccountCapacity) : IJournal<int>
{
    private static readonly UInt256 _zero = UInt256.Zero;

    private readonly LocalMetrics _metrics = metrics;


    // Address -> index of its newest change in _changes; older changes reachable via Change.PrevIdx.
    private readonly OptimizedDictionary<AddressAsKey, int> _intraTxCache = [];
    private readonly OptimizedHashSet<AddressAsKey> _committedThisRound = [];
    private readonly OptimizedHashSet<AddressAsKey> _nullAccountReads = [];
    // Only guarding against hot duplicates within the current block; the cross-block
    // "already persisted" hint now lives on ICodeDb itself (see ICodeDb.ContainsCode).
    // This is intentional: the lifetime of "is this code durably persisted" must match
    // the lifetime of the durable storage, not the StateProvider — otherwise a transient
    // (overlay) codeDb could poison the hint with non-durable entries.
    private readonly AssociativeKeyCache<ValueHash256> _blockCodeInsertFilter = new(256);
    // Code staged for CodeDb by the current transaction, paired with the change-log position of the
    // code-hash update referencing it, so Restore can drop code whose deployment an ancestor frame reverted.
    private readonly List<(int Position, ValueHash256 CodeHash, int Length)> _codeInsertJournal = [];
    private readonly OptimizedDictionary<AddressAsKey, ChangeTrace> _blockChanges = [with(initialAccountCapacity)];
    private Dictionary<AddressAsKey, ChangeTrace>? _commitTrace;
    private List<AddressAsKey> _removedWithStorage = [];
    // Handed back by a detached write-back once it is done with the list it took.
    private List<AddressAsKey>? _spareRemovedWithStorage;
    private List<AddressAsKey>? _removedSinceCommit;

    private readonly List<Change> _keptInCache = [];
    private readonly ILogger _logger = logManager?.GetClassLogger<StateProvider>() ?? throw new ArgumentNullException(nameof(logManager));
    private Dictionary<Hash256AsKey, byte[]>? _codeBatch;
    private Dictionary<Hash256AsKey, byte[]>.AlternateLookup<ValueHash256> _codeBatchAlternate;
    // EIP-8360 TCREATE code: readable until the transaction ends and never written to CodeDb.
    private Dictionary<Hash256AsKey, byte[]>? _transientCode;
    private Dictionary<Hash256AsKey, byte[]>.AlternateLookup<ValueHash256> _transientCodeAlternate;

    private readonly List<Change> _changes = [with(Resettable.StartCapacity)];
    // Positions in _changes where each transaction still in the journal started; GetOriginalBalance reads below the top one.
    private readonly Stack<int> _transactionChangesSnapshots = new();
    // Changes at or below the newest snapshot or restore point are observable by a later restore and must not be rewritten.
    private int _protectedPosition = Resettable.EmptyPosition;
    internal IWorldStateScopeProvider.IScope? _tree;

    private bool _needsStateRootUpdate;
    private IWorldStateScopeProvider.ICodeDb? _codeDb;

    private IWorldStateScopeProvider.IScope Tree => _tree ?? ThrowOutsideScope();

    private IWorldStateScopeProvider.ICodeDb CodeDb => _codeDb ?? ThrowCodeOutsideScope();

    [DoesNotReturn, StackTraceHidden]
    private static IWorldStateScopeProvider.IScope ThrowOutsideScope() =>
        throw new InvalidOperationException("State can only be used within a world-state scope.");

    [DoesNotReturn, StackTraceHidden]
    private static IWorldStateScopeProvider.ICodeDb ThrowCodeOutsideScope() =>
        throw new InvalidOperationException("Code storage can only be used within a world-state scope.");

    // Invalidates the front cache when a restore/commit/reset recycles the change stacks.
    private void InvalidateFrontCache() => _epoch++;

    // Indexed by the low address byte. Reads hit only on the same instance; writes match by value, so an update
    // through another instance still reaches the entry.
    private const int FrontCacheSize = 32;

    [InlineArray(FrontCacheSize)]
    private struct FrontCache
    {
        private FrontEntry _first;
    }

    private struct FrontEntry
    {
        public Address? Address;
        public Account? Account;
        public long Epoch;
    }

    private FrontCache _frontCache;
    private long _epoch;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref FrontEntry FrontSlot(Address address) =>
        ref _frontCache[address.Bytes[Address.Size - 1] & (FrontCacheSize - 1)];

    // The writer may hold a distinct Address instance for the same account.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateFrontCache(Address address, Account? account)
    {
        ref FrontEntry entry = ref FrontSlot(address);
        if (entry.Epoch == _epoch && entry.Address == address) entry.Account = account;
    }

    // Position of the newest non-cache change when its account was allocated for it and no snapshot, commit or
    // reference-returning read has happened since, so nothing but that change can observe an overwrite of it.
    private int _overwritableChange = -1;

    public void RecalculateStateRoot()
    {
        Tree.UpdateRootHash();
        _needsStateRootUpdate = false;
    }

    public Hash256 StateRoot
    {
        get
        {
            if (_needsStateRootUpdate) ThrowStateRootNeedsToBeUpdated();
            return Tree.RootHash;

            [DoesNotReturn, StackTraceHidden]
            static void ThrowStateRootNeedsToBeUpdated() => throw new InvalidOperationException("State root needs to be updated");
        }
    }

    public int ChangedAccountCount => _blockChanges.Count;

    public void SetScope(IWorldStateScopeProvider.IScope? scope)
    {
        _tree = scope;
        _codeDb = scope?.CodeDb;
    }

    public bool IsContract(Address address)
    {
        Account? account = GetThroughCache(address);
        return account is not null && account.IsContract;
    }

    public bool AccountExists(Address address) => GetThroughCache(address) is not null;

    public Account GetAccount(Address address)
    {
        _overwritableChange = -1;
        return GetThroughCache(address) ?? Account.TotallyEmpty;
    }

    public bool IsDeadAccount(Address address)
    {
        Account? account = GetThroughCache(address);
        return account?.IsEmpty ?? true;
    }

    public ulong GetNonce(Address address)
    {
        Account? account = GetThroughCache(address);
        return account?.Nonce ?? 0;
    }

    public ref readonly UInt256 GetBalance(Address address)
    {
        _overwritableChange = -1;
        Account? account = GetThroughCache(address);
        return ref account is not null ? ref account.Balance : ref _zero;
    }

    /// <summary>Returns the balance <paramref name="address"/> had at the start of the current transaction.</summary>
    /// <remarks>
    /// The transaction starts at the last transaction snapshot, or at the last commit when there is none. Walks the
    /// account's changes back to the newest one at or before that point; with none, the committed state holds the value.
    /// </remarks>
    public UInt256 GetOriginalBalance(Address address)
    {
        int transactionStart = _transactionChangesSnapshots.TryPeek(out int snapshot) ? snapshot : Resettable.EmptyPosition;
        if (_intraTxCache.TryGetValue(address, out int index))
        {
            ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes);
            while (index > transactionStart)
            {
                index = changes[index].PrevIdx;
                if (index == -1) return GetState(address)?.Balance ?? UInt256.Zero;
            }

            return changes[index].Account?.Balance ?? UInt256.Zero;
        }

        return GetState(address)?.Balance ?? UInt256.Zero;
    }

    public bool InsertCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec, bool isGenesis = false)
    {
        bool inserted = false;

        // Read the account first: for a cold one this appends the JustCache change, so the anchor
        // taken below is the position the code-hash update occupies rather than one before it.
        Account? account = GetThroughCache(address) ?? ThrowIfNull(address);

        // Don't reinsert if already inserted. This can be the case when the same
        // code is used by multiple deployments. Either from factory contracts (e.g. LPs)
        // or people copy and pasting popular contracts
        if (!_blockCodeInsertFilter.Get(codeHash) && !CodeDb.ContainsCode(codeHash))
        {
            if (_codeBatch is null)
            {
                _codeBatch = [with(Hash256AsKeyComparer.Instance)];
                _codeBatchAlternate = _codeBatch.GetAlternateLookup<ValueHash256>();
            }

            // Only first-time additions are journaled; an entry staged by an already committed
            // transaction must stay in the batch even if a later frame re-inserts and reverts.
            byte[] codeBytes = code.AsArray();
            CollectionsMarshal.GetValueRefOrAddDefault(_codeBatchAlternate, codeHash, out bool alreadyStaged) = codeBytes;
            bool journalCode = !alreadyStaged;

            _blockCodeInsertFilter.Set(codeHash);
            inserted = true;

            if (journalCode)
            {
                _codeInsertJournal.Add((_changes.Count, codeHash, code.Length));

                _metrics.IncrementCodeWrites();
                _metrics.IncrementCodeBytesWritten(code.Length);
            }
        }

        SetCodeHash(address, account, in codeHash, spec, isGenesis);
        return inserted;
    }

    /// <summary>Sets the code of an EIP-8360 <c>TCREATE</c> account without staging it for CodeDb.</summary>
    /// <remarks>
    /// The code is kept apart from <see cref="_codeBatch"/> and, unlike it, is not journaled: an entry left by a
    /// reverted frame only keeps content-addressed code readable until the transaction ends. A persistent
    /// deployment of the same code goes through <see cref="InsertCode"/>, which this neither marks nor suppresses.
    /// </remarks>
    public void InsertTransientCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec)
    {
        Account account = GetThroughCache(address) ?? ThrowIfNull(address);
        if (codeHash != Keccak.OfAnEmptyString.ValueHash256)
        {
            if (_transientCode is null)
            {
                _transientCode = [with(Hash256AsKeyComparer.Instance)];
                _transientCodeAlternate = _transientCode.GetAlternateLookup<ValueHash256>();
            }

            _transientCodeAlternate.TryAdd(codeHash, code.AsArray());
        }

        SetCodeHash(address, account, in codeHash, spec, isGenesis: false);
    }

    /// <summary>Drops the code of the transaction's EIP-8360 <c>TCREATE</c> accounts, which it has finalized.</summary>
    /// <remarks>Commit and Reset also drop it, for a transaction that ended without finalizing its accounts.</remarks>
    public void ResetTransientCode() => _transientCode?.Clear();

    private void SetCodeHash(Address address, Account account, in ValueHash256 codeHash, IReleaseSpec spec, bool isGenesis)
    {
        if (account.CodeHash.ValueHash256 != codeHash)
        {
            _needsStateRootUpdate = true;
            if (_logger.IsTrace) TraceUpdate(address, codeHash, account);
            Account changedAccount = account.WithChangedCodeHash((Hash256)codeHash);

            // Not coalesced: InsertCode anchors the staged code to the fresh position this change takes.
            Push(address, changedAccount, ChangeType.Update);
        }
        else if (spec.IsEip158Enabled && !isGenesis)
        {
            if (_logger.IsTrace) Trace(address);
            if (account.IsEmpty)
            {
                PushTouch(address, account, spec, account.Balance.IsZero);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceUpdate(Address address, in ValueHash256 codeHash, Account account)
            => _logger.Trace($"Update {address} C {account.CodeHash} -> {codeHash}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Trace(Address address) => _logger.Trace($"Touch {address} (code hash)");
    }

    [DoesNotReturn, StackTraceHidden]
    private static Account ThrowIfNull(Address address)
        => throw new InvalidOperationException($"Account {address} is null when updating code hash");

    [SkipLocalsInit]
    private void SetNewBalance(Address address, in UInt256 balanceChange, IReleaseSpec releaseSpec, bool isSubtracting, out UInt256 oldBalance)
    {
        _needsStateRootUpdate = true;

        Account GetThroughCacheCheckExists()
        {
            Account? result = GetThroughCache(address);
            if (result is null)
            {
                ThrowNonExistingAccount();
            }

            return result;

            [DoesNotReturn, StackTraceHidden]
            static void ThrowNonExistingAccount()
                => throw new InvalidOperationException("Updating balance of a non-existing account");
        }

        bool isZero = balanceChange.IsZero;
        if (isZero)
        {
            // this also works like this in Geth (they don't follow the spec ¯\_(*~*)_/¯)
            // however we don't do it because of a consensus issue with Geth, just to avoid
            // hitting non-existing account when subtracting Zero-value from the sender
            if (releaseSpec.IsEip158Enabled && !isSubtracting)
            {
                Account touched = GetThroughCacheCheckExists();

                if (_logger.IsTrace) TraceTouch(address);
                if (touched.IsEmpty)
                {
                    PushTouch(address, touched, releaseSpec, true);
                }
            }

            oldBalance = 0;
            return;
        }

        Account account = GetThroughCacheCheckExists();

        if (isSubtracting && account.Balance < balanceChange)
        {
            ThrowInsufficientBalanceException(address);
        }

        oldBalance = account.Balance;
        UInt256 newBalance = isSubtracting ? account.Balance - balanceChange : account.Balance + balanceChange;

        if (_logger.IsTrace) TraceUpdate(address, in balanceChange, isSubtracting, account, in newBalance);

        PushUpdate(address, account, account.Nonce, in newBalance);

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceTouch(Address address) => _logger.Trace($"Touch {address} (balance)");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceUpdate(Address address, in UInt256 balanceChange, bool isSubtracting, Account account, in UInt256 newBalance)
            => _logger.Trace($"Update {address} B {account.Balance.ToHexString(skipLeadingZeros: true)} -> {newBalance.ToHexString(skipLeadingZeros: true)} ({(isSubtracting ? "-" : "+")}{balanceChange})");

        [DoesNotReturn, StackTraceHidden]
        static void ThrowInsufficientBalanceException(Address address)
            => throw new InsufficientBalanceException(address);
    }

    public void SubtractFromBalance(Address address, in UInt256 balanceChange, IReleaseSpec releaseSpec)
        => SubtractFromBalance(address, balanceChange, releaseSpec, out _);
    public void SubtractFromBalance(Address address, in UInt256 balanceChange, IReleaseSpec releaseSpec, out UInt256 oldBalance)
        => SetNewBalance(address, balanceChange, releaseSpec, true, out oldBalance);

    public void AddToBalance(Address address, in UInt256 balanceChange, IReleaseSpec releaseSpec)
        => AddToBalance(address, balanceChange, releaseSpec, out _);

    public void AddToBalance(Address address, in UInt256 balanceChange, IReleaseSpec releaseSpec, out UInt256 oldBalance)
        => SetNewBalance(address, balanceChange, releaseSpec, false, out oldBalance);

    public void IncrementNonce(Address address, ulong delta)
        => IncrementNonce(address, delta, out _);

    public void IncrementNonce(Address address, ulong delta, out ulong oldNonce)
    {
        _needsStateRootUpdate = true;
        Account account = GetThroughCache(address) ?? ThrowNullAccount(address);
        oldNonce = account.Nonce;
        ulong newNonce = oldNonce + delta;
        if (_logger.IsTrace) Trace(address, oldNonce, newNonce);

        PushUpdate(address, account, newNonce, in account.Balance);

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Trace(Address address, ulong oldNonce, ulong newNonce)
            => _logger.Trace($"Update {address} N {oldNonce.ToHexString(skipLeadingZeros: true)} -> {newNonce.ToHexString(skipLeadingZeros: true)}");

        [DoesNotReturn, StackTraceHidden]
        static Account ThrowNullAccount(Address address)
            => throw new InvalidOperationException($"Account {address} is null when incrementing nonce");
    }

    public void DecrementNonce(Address address, ulong delta)
    {
        _needsStateRootUpdate = true;
        Account? account = GetThroughCache(address) ?? ThrowNullAccount(address);
        ulong newNonce = account.Nonce - delta;
        if (_logger.IsTrace) Trace(address, account.Nonce, newNonce);

        PushUpdate(address, account, newNonce, in account.Balance);

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Trace(Address address, ulong oldNonce, ulong newNonce)
            => _logger.Trace($"  Update {address} N {oldNonce.ToHexString(skipLeadingZeros: true)} -> {newNonce.ToHexString(skipLeadingZeros: true)}");

        [DoesNotReturn, StackTraceHidden]
        static Account ThrowNullAccount(Address address)
            => throw new InvalidOperationException($"Account {address} is null when decrementing nonce");
    }

    public ref readonly ValueHash256 GetCodeHash(Address address)
    {
        Account? account = GetThroughCache(address);
        return ref account is not null ? ref account.CodeHash.ValueHash256 : ref Keccak.OfAnEmptyString.ValueHash256;
    }

    public ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash)
        => GetCodeCore(in codeHash);

    private ReadOnlyMemory<byte> GetCodeCore(in ValueHash256 codeHash)
    {
        if (codeHash == Keccak.OfAnEmptyString.ValueHash256) return Array.Empty<byte>();

        if (_codeBatch is not null && _codeBatchAlternate.TryGetValue(codeHash, out byte[]? pending))
        {
            return pending;
        }

        if (_transientCode is not null && _transientCodeAlternate.TryGetValue(codeHash, out byte[]? transient))
        {
            return transient;
        }

        ReadOnlyMemory<byte> code = CodeDb.GetCode(codeHash);
        return code.IsNull() ? ThrowMissingCode(in codeHash) : code;

        [DoesNotReturn, StackTraceHidden]
        static ReadOnlyMemory<byte> ThrowMissingCode(in ValueHash256 codeHash)
            => throw new InvalidOperationException($"Code {codeHash} is missing from the database.");
    }

    public ReadOnlyMemory<byte> GetCode(Address address)
    {
        Account? account = GetThroughCache(address);
        if (account is null)
        {
            return Array.Empty<byte>();
        }

        return GetCode(in account.CodeHash.ValueHash256);
    }

    public void DeleteAccount(Address address)
    {
        _needsStateRootUpdate = true;
        PushDelete(address);
    }

    /// <inheritdoc cref="IWorldState.RemoveEmptyAccounts"/>
    /// <param name="snapshot">A position from <see cref="TakeSnapshot(bool)"/>.</param>
    /// <param name="onRemoved">Called for each removed account.</param>
    public void RemoveEmptyAccounts(int snapshot, Action<Address> onRemoved)
    {
        int count = _changes.Count;
        for (int i = snapshot + 1; i < count; i++)
        {
            Change change = _changes[i];
            // Only the account's newest change holds its value at the end of the transaction.
            if (change.ChangeType is ChangeType.Touch or ChangeType.Update or ChangeType.New
                && change.RequiredAccount.IsEmpty
                && _intraTxCache[change.Address] == i)
            {
                DeleteAccount(change.Address);
                onRemoved(change.Address);
            }
        }
    }

    public int TakeSnapshot() => TakeSnapshot(newTransactionStart: false);

    /// <summary>Creates a restartable snapshot.</summary>
    /// <param name="newTransactionStart">A transaction starts here, so <see cref="GetOriginalBalance"/> reads the state before it.</param>
    public int TakeSnapshot(bool newTransactionStart)
    {
        int currentPosition = _changes.Count - 1;
        _protectedPosition = currentPosition;
        _overwritableChange = -1;
        if (_logger.IsTrace) Trace(currentPosition);
        if (newTransactionStart && currentPosition != Resettable.EmptyPosition)
        {
            _transactionChangesSnapshots.Push(currentPosition);
        }

        return currentPosition;

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Trace(int currentPosition) => _logger.Trace($"State snapshot {currentPosition}");
    }

    /// <summary>
    /// Restores the <see cref="StateProvider"/> to a prior state snapshot.
    /// Rolls back any changes recorded after the specified <paramref name="snapshot"/> index,
    /// while preserving lightweight cache-only entries.
    /// </summary>
    /// <param name="snapshot">Zero-based index representing the position in the change log to restore to.
    /// Must be a position returned by <see cref="TakeSnapshot"/>, -1 or the current last change index: updates after the
    /// newest snapshot are coalesced, so any other position can fall inside a rewritten change.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown if <paramref name="snapshot"/> is beyond the current position,
    /// or if internal consistency checks fail during rollback.</exception>
    public void Restore(int snapshot)
    {
        int lastIndex = _changes.Count - 1;
        if (snapshot > lastIndex) ThrowCannotRestore(lastIndex, snapshot);
        Debug.Assert(snapshot <= _protectedPosition || snapshot == lastIndex, "Restoring to a position no snapshot protects");
        if (_logger.IsTrace) Trace(snapshot);
        _overwritableChange = -1;
        // Ahead of the no-op check: an unanchored re-stage sits one past the log, so it is unwound
        // even by a restore to the current position.
        if (_codeInsertJournal.Count > 0) RestoreCodeInserts(snapshot);
        while (_transactionChangesSnapshots.TryPeek(out int transactionStart) && transactionStart > snapshot)
        {
            _transactionChangesSnapshots.Pop();
        }
        _protectedPosition = snapshot;
        // No-op if already at the desired snapshot
        if (snapshot == lastIndex) return;
        InvalidateFrontCache();

        int stepsBack = lastIndex - snapshot;
        // Reserve capacity up‐front (avoid grows)
        if (_keptInCache.Capacity < stepsBack)
            _keptInCache.Capacity = stepsBack;

        ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes);
        // Roll back each change from newest down to target
        for (int nextPosition = changes.Length - 1; nextPosition > snapshot; nextPosition--)
        {
            ref readonly Change change = ref changes[nextPosition];
            ref int head = ref _intraTxCache.GetValueRefOrNullRef(change.Address);

            if (Unsafe.IsNullRef(ref head)) ThrowUnexpectedPosition(nextPosition, -1);
            if (head != nextPosition) ThrowUnexpectedPosition(nextPosition, head);

            if (change.PrevIdx != -1)
            {
                head = change.PrevIdx;
            }
            else if (change.ChangeType == ChangeType.JustCache)
            {
                // Keep the read-only entry; its head is stale until re-appended below.
                _keptInCache.Add(change);
            }
            else
            {
                // Remove address entry entirely if no more changes
                _intraTxCache.Remove(change.Address);
            }
        }

        ReadOnlySpan<Change> keepInCache = CollectionsMarshal.AsSpan(_keptInCache);
        // Truncate the change log to the restore point
        CollectionsMarshal.SetCount(_changes, snapshot + 1);

        // Re-append any cache-only entries, updating their positions
        foreach (ref readonly Change kept in keepInCache)
        {
            snapshot++;
            _changes.Add(kept);
            _intraTxCache[kept.Address] = snapshot;
        }
        _keptInCache.Clear();

        // Local helpers to keep cold code from throws and string interpolation out of hot code.
        [MethodImpl(MethodImplOptions.NoInlining)]
        void Trace(int snap) => _logger.Trace($"Restoring state snapshot {snap}");

        [DoesNotReturn, StackTraceHidden]
        static void ThrowCannotRestore(int current, int snap)
            => throw new InvalidOperationException($"{nameof(StateProvider)} tried to restore snapshot {snap} beyond current position {current}");

        [DoesNotReturn, StackTraceHidden]
        static void ThrowUnexpectedPosition(int expected, int actual)
            => throw new InvalidOperationException($"Expected actual position {actual} to be equal to {expected}");
    }

    /// <summary>
    /// Drops code staged for CodeDb after the given snapshot, so that a reverted contract creation
    /// leaves no runtime bytecode that committed state no longer references.
    /// </summary>
    /// <remarks>
    /// An entry is anchored to the change-log position the code-hash update referencing it occupies, so
    /// <c>position > snapshot</c> selects exactly the entries whose account changes are being unwound.
    /// A re-stage for an account already carrying the hash pushes no update to anchor to, and takes the
    /// position one past the log instead, so every restore unwinds it and no surviving change can
    /// reference it. Dropping it loses nothing: such code is already durable in CodeDb, which is why
    /// the account carries its hash, so the staging is a redundant re-write rather than load-bearing.
    /// The insert filter is rolled back with the batch, otherwise a later surviving deployment of the
    /// same code would be suppressed and lost. The staged-write counters are rolled back too, so they
    /// keep reporting the bytes that actually reach CodeDb.
    /// </remarks>
    private void RestoreCodeInserts(int snapshot)
    {
        ReadOnlySpan<(int Position, ValueHash256 CodeHash, int Length)> entries = CollectionsMarshal.AsSpan(_codeInsertJournal);
        int keep = entries.Length;
        while (keep > 0)
        {
            ref readonly (int Position, ValueHash256 CodeHash, int Length) entry = ref entries[keep - 1];
            if (entry.Position <= snapshot) break;

            _codeBatchAlternate.Remove(entry.CodeHash);
            _blockCodeInsertFilter.Delete(entry.CodeHash);
            _metrics.DecrementCodeWrites(entry.Length);
            keep--;
        }

        CollectionsMarshal.SetCount(_codeInsertJournal, keep);
    }

    public void CreateAccount(Address address, in UInt256 balance, in ulong nonce = default)
    {
        _needsStateRootUpdate = true;
        if (_logger.IsTrace) Trace(address, balance, nonce);

        Account account = (balance.IsZero && nonce == 0) ? Account.TotallyEmpty : new Account(nonce, balance);
        PushNew(address, account);

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Trace(Address address, in UInt256 balance, in ulong nonce)
            => _logger.Trace($"Creating account: {address} with balance {balance.ToHexString(skipLeadingZeros: true)} and nonce {nonce.ToHexString(skipLeadingZeros: true)}");
    }

    // used by Arbitrum
    public void CreateEmptyAccountIfDeletedOrNew(Address address)
    {
        if (_intraTxCache.TryGetValue(address, out int head))
        {
            //we only want to persist empty accounts if they were deleted or created as empty
            //we don't want to do it for account empty due to a change (e.g. changed balance to zero)
            Change lastChange = _changes[head];
            if (lastChange.ChangeType == ChangeType.Delete ||
                (lastChange.ChangeType is ChangeType.Touch or ChangeType.New && lastChange.RequiredAccount.IsEmpty))
            {
                _needsStateRootUpdate = true;
                if (_logger.IsTrace) Trace(address);

                Push(address, Account.TotallyEmpty, ChangeType.RecreateEmpty);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Trace(Address address)
            => _logger.Trace($"Creating zombie account: {address}");
    }

    public void CreateAccountIfNotExists(Address address, in UInt256 balance, in ulong nonce = default)
    {
        if (!AccountExists(address))
        {
            CreateAccount(address, balance, nonce);
        }
    }

    public bool AddToBalanceAndCreateIfNotExists(Address address, in UInt256 balance, IReleaseSpec spec, out UInt256 oldBalance)
    {
        if (AccountExists(address))
        {
            AddToBalance(address, balance, spec, out oldBalance);
            return false;
        }
        else
        {
            oldBalance = 0;
            CreateAccount(address, balance);
            return true;
        }
    }

    public void Commit(IReleaseSpec releaseSpec, IWorldStateTracer stateTracer, bool commitRoots, bool isGenesis)
    {
        // Committed code can no longer be reverted, and the change-log positions it was journaled
        // against are about to be discarded.
        _codeInsertJournal.Clear();
        _overwritableChange = -1;

        Task codeFlushTask = !commitRoots || _codeBatch is null || _codeBatch.Count == 0
            ? Task.CompletedTask
            : CommitCodeAsync(CodeDb);

        bool isTracing = _logger.IsTrace;
        int stepsBack = _changes.Count - 1;
        if (stepsBack < 0)
        {
            if (isTracing) TraceNoChanges();

            ResetTransientCode();
            AwaitCodeFlush(codeFlushTask);
            return;
        }

        if (isTracing) TraceCommit(stepsBack);
        if (_changes[stepsBack].IsNull)
        {
            ThrowStartOfCommitIsNull(stepsBack);
        }

        bool removeEmptyAccounts = releaseSpec.IsEip158Enabled && !isGenesis;
        ReadOnlySpan<Change> changes = CollectionsMarshal.AsSpan(_changes);
        if (stateTracer.IsTracingState)
        {
            Dictionary<AddressAsKey, ChangeTrace> trace = _commitTrace ??= [];
            trace.ClearAndTrim();
            CommitChanges<OnFlag>(changes, removeEmptyAccounts, isTracing, trace);
            // Reporting code changes reads both the code DB and the lookup recycled by the flush worker.
            AwaitCodeFlush(codeFlushTask);
            trace.ReportStateTrace(stateTracer, _nullAccountReads, this);
        }
        else
        {
            CommitChanges<OffFlag>(changes, removeEmptyAccounts, isTracing, null);
        }

        InvalidateFrontCache();
        ClearIntraTxCache(changes);
        _changes.Clear();
        _transactionChangesSnapshots.Clear();
        _protectedPosition = Resettable.EmptyPosition;
        _committedThisRound.ClearAndTrim();
        _nullAccountReads.ClearAndTrim();
        // A commit ends the transaction, which has finalized its TCREATE accounts by then.
        ResetTransientCode();

        AwaitCodeFlush(codeFlushTask);

        // A single processor persists the batch inline, so its task is always the completed one and
        // there is nothing to await; skipping the awaiter keeps the task machinery out of the guest.
        static void AwaitCodeFlush(Task codeFlushTask)
        {
            if (Core.Cpu.RuntimeInformation.IsSingleProcessor)
            {
                Debug.Assert(codeFlushTask.IsCompletedSuccessfully, "A single processor persists the code batch inline.");
                return;
            }

            codeFlushTask.GetAwaiter().GetResult();
        }

        Task CommitCodeAsync(IWorldStateScopeProvider.ICodeDb codeDb)
        {
            Dictionary<Hash256AsKey, byte[]>? dict = Interlocked.Exchange(ref _codeBatch, null);

            if (dict is null)
                return Task.CompletedTask;

            _codeBatchAlternate = default;

            void PersistCodeBatch()
            {
                using (IWorldStateScopeProvider.ICodeSetter batch = codeDb.BeginCodeWrite())
                {
                    // Insert ordered for improved performance
                    using ArrayPoolListRef<KeyValuePair<Hash256AsKey, byte[]>> entries = dict.ToPooledListRef();
                    entries.Sort(static (a, b) => a.Key.CompareTo(b.Key));
                    foreach (KeyValuePair<Hash256AsKey, byte[]> kvp in entries)
                        batch.Set(kvp.Key.Value, kvp.Value);
                }

                // Mark all inserted codes as persisted on the codeDb itself. For durable
                // codeDbs this populates a hint cache used by ContainsCode; for transient
                // (overlay) codeDbs this is a no-op — overlay writes must not be reported
                // as durably persisted.
                foreach (Hash256AsKey kvp in dict.Keys)
                    codeDb.MarkCodePersisted(kvp.Value.ValueHash256);

                // Reuse Dictionary if not already re-initialized
                dict.Clear();

                if (Interlocked.CompareExchange(ref _codeBatch, dict, null) is null)
                    _codeBatchAlternate = dict.GetAlternateLookup<ValueHash256>();
            }
            // A single processor gains nothing from the hop to the pool, and the guest folds it away.
            if (Core.Cpu.RuntimeInformation.IsSingleProcessor)
            {
                PersistCodeBatch();
                return Task.CompletedTask;
            }

            return Task.Run(PersistCodeBatch);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceCommit(int currentPosition) => _logger.Trace($"Committing state changes (at {currentPosition})");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceNoChanges() => _logger.Trace("No state changes to commit");

        [DoesNotReturn, StackTraceHidden]
        static void ThrowStartOfCommitIsNull(int currentPosition)
            => throw new InvalidOperationException($"Change at current position {currentPosition} was null when committing {nameof(StateProvider)}");
    }

    private void ClearIntraTxCache(ReadOnlySpan<Change> changes)
    {
        if (!Core.Collections.CollectionExtensions.IsSparseForRemoval(_intraTxCache.Count, _intraTxCache.Capacity))
        {
            _intraTxCache.ClearAndTrim();
            return;
        }

        foreach (ref readonly Change change in changes)
        {
            if (change.PrevIdx == -1) _intraTxCache.Remove(change.Address);
        }

        Debug.Assert(_intraTxCache.Count == 0, "Every cached address has a change without a previous one.");
        if (_intraTxCache.Count != 0) _intraTxCache.ClearAndTrim();
    }

    private void CommitChanges<TStateTracing>(
        ReadOnlySpan<Change> changes,
        bool removeEmptyAccounts,
        bool isTracing,
        Dictionary<AddressAsKey, ChangeTrace>? trace)
        where TStateTracing : struct, IFlag
    {
        Debug.Assert(TStateTracing.IsActive == (trace is not null));

        for (int i = changes.Length - 1; i >= 0; i--)
        {
            ref readonly Change change = ref changes[i];
            if (!TStateTracing.IsActive && change.ChangeType == ChangeType.JustCache)
            {
                // Safe to skip without touching the head: JustCache is always the bottom of its chain.
                Debug.Assert(change.PrevIdx == -1);
                continue;
            }

            // Walking newest first meets an account's head before its older changes, which commit with the head.
            int head = TStateTracing.IsActive ? -1 : _intraTxCache[change.Address];
            Debug.Assert(head <= i || changes[head].Address == change.Address);
            bool alreadyCommitted = TStateTracing.IsActive
                ? _committedThisRound.Contains(change.Address)
                : head > i;
            if (alreadyCommitted)
            {
                if (TStateTracing.IsActive && change.ChangeType == ChangeType.JustCache)
                {
                    RequireTrace(trace).UpdateTrace(change.Address, change.Account);
                }

                continue;
            }

            // because it was not committed yet it means that the just cache is the only state (so it was read only)
            if (TStateTracing.IsActive && change.ChangeType == ChangeType.JustCache)
            {
                Debug.Assert(change.PrevIdx == -1);
                _nullAccountReads.Add(change.Address);
                continue;
            }

            int forAssertion = TStateTracing.IsActive ? _intraTxCache[change.Address] : head;
            if (forAssertion != i)
            {
                ThrowUnexpectedCommitPosition(i, forAssertion);
            }

            if (TStateTracing.IsActive) _committedThisRound.Add(change.Address);

            switch (change.ChangeType)
            {
                case ChangeType.JustCache:
                    break;
                case ChangeType.Touch:
                case ChangeType.Update:
                    {
                        Account account = change.RequiredAccount;
                        if (removeEmptyAccounts && account.IsEmpty)
                        {
                            if (isTracing) TraceRemoveEmpty(change);
                            SetState(change.Address, null);
                            if (TStateTracing.IsActive) RequireTrace(trace).AddToTrace(change.Address, null);
                        }
                        else
                        {
                            if (isTracing) TraceUpdate(change);
                            SetState(change.Address, account);
                            if (TStateTracing.IsActive) RequireTrace(trace).AddToTrace(change.Address, account);
                        }

                        break;
                    }
                case ChangeType.New:
                    {
                        Account account = change.RequiredAccount;
                        if (!removeEmptyAccounts || !account.IsEmpty)
                        {
                            if (isTracing) TraceCreate(change);
                            SetState(change.Address, account);
                            if (TStateTracing.IsActive) RequireTrace(trace).AddToTrace(change.Address, account);
                        }

                        break;
                    }
                case ChangeType.RecreateEmpty:
                    {
                        Account account = change.RequiredAccount;
                        if (isTracing) TraceCreate(change);
                        SetState(change.Address, account);
                        if (TStateTracing.IsActive) RequireTrace(trace).AddToTrace(change.Address, account);

                        break;
                    }
                case ChangeType.Delete:
                    {
                        if (isTracing) TraceRemove(change);
                        // Only a chain that starts with New proves the account was absent before the commit window.
                        // Block production commits once per block, so a New can sit above the delete of a pre-existing account.
                        int oldest = change.PrevIdx;
                        while (oldest != -1 && changes[oldest].PrevIdx != -1) oldest = changes[oldest].PrevIdx;
                        bool wasItCreatedNow = oldest != -1 && changes[oldest].ChangeType == ChangeType.New;

                        if (!wasItCreatedNow)
                        {
                            SetState(change.Address, null);
                            if (TStateTracing.IsActive) RequireTrace(trace).AddToTrace(change.Address, null);
                        }

                        break;
                    }
                default:
                    ThrowUnknownChangeType();
                    break;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Dictionary<AddressAsKey, ChangeTrace> RequireTrace(Dictionary<AddressAsKey, ChangeTrace>? trace) =>
        trace ?? throw new InvalidOperationException("State tracing is active without a trace accumulator.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceRemove(in Change change) => _logger.Trace($"Commit remove {change.Address}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceCreate(in Change change)
        => _logger.Trace($"Commit create {change.Address} B = {change.RequiredAccount.Balance.ToHexString(skipLeadingZeros: true)} N = {change.RequiredAccount.Nonce.ToHexString(skipLeadingZeros: true)}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceUpdate(in Change change)
        => _logger.Trace($"Commit update {change.Address} B = {change.RequiredAccount.Balance.ToHexString(skipLeadingZeros: true)} N = {change.RequiredAccount.Nonce.ToHexString(skipLeadingZeros: true)} C = {change.RequiredAccount.CodeHash}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceRemoveEmpty(in Change change)
        => _logger.Trace($"Commit remove empty {change.Address} B = {change.RequiredAccount.Balance.ToHexString(skipLeadingZeros: true)} N = {change.RequiredAccount.Nonce.ToHexString(skipLeadingZeros: true)}");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowUnknownChangeType() => throw new ArgumentOutOfRangeException("changeType", "Unknown change type.");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowUnexpectedCommitPosition(int expected, int actual)
        => throw new InvalidOperationException($"Expected checked value {actual} to be equal to {expected}");

    /// <summary>Forgets the removals of the block just committed, so the next block in the scope reports only its own.</summary>
    internal void ClearRemovedAccounts() => _removedWithStorage.Clear();

    /// <summary>
    /// Whether <paramref name="address"/> has an account at the end of the block, or <see langword="null"/> when the block
    /// never loaded the account through this provider.
    /// </summary>
    internal bool? HasAccountAtBlockEnd(Address address) =>
        _blockChanges.TryGetValue(address, out ChangeTrace change) ? change.After is not null : null;

    /// <summary>
    /// Copies the final value of every account the block touched, reads included, out of the block's change record.
    /// </summary>
    /// <remarks>
    /// A copy rather than a handover: the record is the scope's account state and the next block keeps reading it.
    /// </remarks>
    /// <returns>The copied accounts; the caller owns the list.</returns>
    internal ArrayPoolList<KeyValuePair<AddressAsKey, Account?>> CopyAccountChanges()
    {
        ArrayPoolList<KeyValuePair<AddressAsKey, Account?>> accounts = [with(_blockChanges.Count)];
        foreach (KeyValuePair<AddressAsKey, ChangeTrace> change in _blockChanges)
        {
            accounts.Add(new KeyValuePair<AddressAsKey, Account?>(change.Key, change.Value.After));
        }

        return accounts;
    }

    /// <summary>
    /// Hands over the accounts the block removed while they held storage, whether or not the block touched that
    /// storage, leaving an empty list in their place.
    /// </summary>
    /// <returns>The removals; the caller owns the list and returns it with <see cref="ReturnRemovedAccounts"/>.</returns>
    internal List<AddressAsKey> DetachRemovedAccountsWithStorage()
    {
        List<AddressAsKey> removed = _removedWithStorage;
        _removedWithStorage = Interlocked.Exchange(ref _spareRemovedWithStorage, null) ?? [];
        return removed;
    }

    /// <summary>Takes back a list from <see cref="DetachRemovedAccountsWithStorage"/>, to be reused by a later block.</summary>
    internal void ReturnRemovedAccounts(List<AddressAsKey> removed)
    {
        removed.Clear();
        Volatile.Write(ref _spareRemovedWithStorage, removed);
    }

    /// <summary>The accounts removed since the last commit while they may have held storage; the reader clears it.</summary>
    internal List<AddressAsKey>? RemovedSinceCommit => _removedSinceCommit;

    internal void FlushToTree(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch)
    {
        int writes = 0;
        int skipped = 0;

        foreach (KeyValuePair<AddressAsKey, ChangeTrace> entry in _blockChanges)
        {
            if (entry.Value.Before != entry.Value.After)
            {
                _blockChanges.GetValueRefOrNullRef(entry.Key).Before = entry.Value.After;
                writeBatch.Set(entry.Key, entry.Value.After);
                writes++;
            }
            else
            {
                skipped++;
            }
        }

        if (writes > 0)
            _metrics.IncrementStateTreeWrites(writes);
        if (skipped > 0)
            _metrics.IncrementStateSkippedWrites(skipped);
    }

    public bool WarmUp(Address address)
        => GetState(address) is not null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref ChangeTrace GetOrAddBlockChange(AddressAsKey key, out bool exists)
        => ref _blockChanges.GetValueRefOrAddDefault(key, out exists);

    internal Account? GetPureRead(Address address) => GetState(address);

    /// <summary>Layers a transaction prefix over cached block-start account changes.</summary>
    internal void ApplyAccountOverlay(IStateReadOverlay overlay)
    {
        InvalidateFrontCache();
        _nullAccountReads.ClearAndTrim();
        if (_blockChanges.Count == 0) return;

        foreach (KeyValuePair<AddressAsKey, ChangeTrace> entry in _blockChanges)
        {
            if (overlay.TryGetAccount(entry.Key.Value, entry.Value.After, out Account? account)) _blockChanges.GetValueRefOrNullRef(entry.Key).After = account;
        }
    }

    private Account? GetState(Address address)
    {
        AddressAsKey addressAsKey = address;
        ref ChangeTrace accountChanges = ref GetOrAddBlockChange(addressAsKey, out bool exists);
        if (!exists)
        {
            _metrics.IncrementStateTreeReads();
            Account? account = Tree.Get(address);
            if (account is not null)
            {
                accountChanges = new(account, account);
            }
            return account;
        }

        _metrics.IncrementStateTreeCacheHits();
        return accountChanges.After;
    }

    internal void SetState(Address address, Account? account)
    {
        _metrics.IncrementAccountWrites();
        ref ChangeTrace accountChanges = ref GetOrAddBlockChange(address, out bool exists);
        if (account is null)
        {
            _metrics.IncrementAccountDeleted();
            // A block that removes an account it never read has nothing to compare against, so the removal would go
            // unrecorded and the storage that goes with the account would stay readable to a cache that cannot infer
            // the wipe from a root. Resolved here rather than through GetState: the block did not read this account,
            // and the read counters must keep saying so.
            if (!exists)
            {
                Account? removed = Tree.Get(address);
                accountChanges = new(removed, removed);
            }
            // A removal takes the account's storage with it whichever path removed it; caches of that storage learn of it here.
            if (accountChanges.After is { } previous && (previous.HasStorage || !Tree.StorageRootsAreAuthoritative))
            {
                _removedWithStorage.Add(address);
                (_removedSinceCommit ??= []).Add(address);
            }
        }

        accountChanges.After = account;
        _needsStateRootUpdate = true;
    }

    private Account? GetAndAddToCache(Address address)
    {
        // Rarely non-empty, and probing an empty set still hashes the key.
        if (_nullAccountReads.Count != 0 && _nullAccountReads.Contains(address)) return null;

        Account? account = GetState(address);
        if (account is not null)
        {
            PushJustCache(address, account);
        }
        else
        {
            // just for tracing - potential perf hit, maybe a better solution?
            _nullAccountReads.Add(address);
        }

        return account;
    }

    internal Account? GetThroughCache(Address address)
    {
        ref FrontEntry entry = ref FrontSlot(address);
        if (ReferenceEquals(entry.Address, address) && entry.Epoch == _epoch) return entry.Account;

        Account? account = _intraTxCache.TryGetValue(address, out int head)
            ? _changes[head].Account
            : GetAndAddToCache(address);
        entry.Address = address;
        entry.Epoch = _epoch;
        return entry.Account = account;
    }

    private void PushJustCache(Address address, Account account)
        => Push(address, account, ChangeType.JustCache);

    private void PushUpdate(Address address, Account account)
        => Push(address, account, ChangeType.Update, coalesce: true);

    /// <summary>Records <paramref name="account"/>, the current value of <paramref name="address"/>, with a new nonce and balance.</summary>
    /// <remarks>
    /// Overwrites the account in place when it is the one at <see cref="_overwritableChange"/>: no snapshot can restore
    /// to its value and no caller holds it, so the journal would never read it back. Otherwise allocates a new account.
    /// </remarks>
    private void PushUpdate(Address address, Account account, ulong nonce, in UInt256 balance)
    {
        if (_overwritableChange != -1 && ReferenceEquals(_changes[_overwritableChange].Account, account))
        {
            Debug.Assert(_changes[_overwritableChange].Address == address);
            Unsafe.AsRef(in account.Nonce) = nonce;
            Unsafe.AsRef(in account.Balance) = balance;
            return;
        }

        Account changedAccount = nonce == account.Nonce ? account.WithChangedBalance(balance) : account.WithChangedNonce(nonce);
        Debug.Assert(changedAccount.Balance == balance);
        int count = _changes.Count;
        PushUpdate(address, changedAccount);
        // Only an appended change holds changedAccount; otherwise the tail may be another address's cached account.
        if (_changes.Count > count) _overwritableChange = _changes.Count - 1;
    }

    private void PushTouch(Address address, Account account, IReleaseSpec releaseSpec, bool isZero)
    {
        if (isZero && address == releaseSpec.Eip158IgnoredAccount) return;
        Push(address, account, ChangeType.Touch);
    }

    private void PushDelete(Address address)
        => Push(address, null, ChangeType.Delete);

    private void PushNew(Address address, Account account)
        => Push(address, account, ChangeType.New);

    /// <param name="coalesce">
    /// Whether an update may rewrite the account's head update in place when no snapshot can observe the value it replaces.
    /// </param>
    private void Push(Address address, Account? touchedAccount, ChangeType changeType, bool coalesce = false)
    {
        if (changeType != ChangeType.JustCache) _overwritableChange = -1;
        ref int head = ref _intraTxCache.GetValueRefOrAddDefault(address, out bool exists);
        if (changeType == ChangeType.Touch
            && exists && _changes[head].ChangeType == ChangeType.Touch)
        {
            return;
        }

        if (coalesce && exists && head > _protectedPosition)
        {
            ref Change last = ref CollectionsMarshal.AsSpan(_changes)[head];
            if (last.ChangeType == ChangeType.Update)
            {
                last.Account = touchedAccount;
                UpdateFrontCache(address, touchedAccount);
                return;
            }
        }

        // Only a change rewrites the account's leaf at commit, so only a change is worth warming its trie path
        // for, and only the transaction's first change of an account needs to say so. No-op for backends
        // without trie warm-up.
        if (changeType != ChangeType.JustCache && (!exists || _changes[head].ChangeType == ChangeType.JustCache))
        {
            _tree?.HintWarmAccount(address);
        }

        int prevIdx = exists ? head : -1;
        head = _changes.Count;
        _changes.Add(new Change(address, touchedAccount, changeType, prevIdx));
        if (changeType != ChangeType.JustCache) UpdateFrontCache(address, touchedAccount);
    }

    public ArrayPoolList<AddressAsKey>? ChangedAddresses()
    {
        int count = _blockChanges.Count;
        if (count == 0)
        {
            return null;
        }
        else
        {
            ArrayPoolList<AddressAsKey> addresses = [with(count), .. _blockChanges.Keys];
            return addresses;
        }
    }

    /// <summary>
    /// Drops the block's record of every account <paramref name="bal"/> changes, handing its committed value to
    /// <paramref name="scope"/> as the one the BAL is applied over.
    /// </summary>
    /// <remarks>
    /// Call after a commit with roots and before the BAL is applied. A hint only fills an empty slot, so a later hint of
    /// the account's pre-block value (one the caches still hold) cannot override the committed one. Removals with
    /// storage stay recorded: a removed account's cached slots must go whether or not the BAL recreated it.
    /// </remarks>
    internal void ForgetBlockChanges(ReadOnlyBlockAccessList bal, IWorldStateScopeProvider.IScope scope)
    {
        foreach (ReadOnlyAccountChanges accountChanges in bal.AccountChanges)
        {
            if (accountChanges.HasStateChanges && _blockChanges.Remove(accountChanges.Address, out ChangeTrace change))
                scope.HintGet(accountChanges.Address, change.After);
        }
    }

    /// <summary>Has the write-back drop the cached storage of <paramref name="address"/>, as for an account removed with storage.</summary>
    internal void ForgetCachedStorage(Address address) => _removedWithStorage.Add(address);

    public void Reset(bool resetBlockChanges = true)
    {
        if (_logger.IsTrace) Trace();
        _overwritableChange = -1;
        // The changes being discarded are exactly the ones the journal covers (it is cleared on every
        // commit), so unwind it on both paths: otherwise its code either reaches CodeDb unreferenced
        // or, when the batch is dropped below, stays counted as written without ever being written.
        if (_codeInsertJournal.Count > 0) RestoreCodeInserts(Snapshot.EmptyPosition);
        if (resetBlockChanges)
        {
            _blockCodeInsertFilter.Clear();
            _blockChanges.Clear();
            _removedWithStorage.Clear();
            _removedSinceCommit?.Clear();
            _codeBatch?.Clear();
        }
        ResetTransientCode();
        _intraTxCache.ClearAndTrim();
        _committedThisRound.ClearAndTrim();
        _nullAccountReads.ClearAndTrim();
        InvalidateFrontCache();
        _changes.Clear();
        _transactionChangesSnapshots.Clear();
        _protectedPosition = Resettable.EmptyPosition;
        _needsStateRootUpdate = false;

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Trace() => _logger.Trace("Clearing state provider caches");
    }

    public void UpdateStateRootIfNeeded()
    {
        if (_needsStateRootUpdate)
        {
            RecalculateStateRoot();
        }
    }

    // used in EthereumTests
    internal void SetNonce(Address address, in ulong nonce)
    {
        _needsStateRootUpdate = true;
        Account account = GetThroughCache(address) ?? ThrowNullAccount(address);
        if (_logger.IsTrace) Trace(address, account.Nonce, nonce);

        PushUpdate(address, account, nonce, in account.Balance);

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Trace(Address address, ulong oldNonce, ulong newNonce)
            => _logger.Trace($"Update {address} N {oldNonce} -> {newNonce}");

        [DoesNotReturn, StackTraceHidden]
        static Account ThrowNullAccount(Address address)
            => throw new InvalidOperationException($"Account {address} is null when incrementing nonce");
    }

    internal void SubtractFromBalanceAndSetNonce(Address address, in UInt256 balanceChange, ulong nonce)
    {
        // Subtracting zero leaves the account untouched.
        if (balanceChange.IsZero)
        {
            SetNonce(address, nonce);
            return;
        }

        _needsStateRootUpdate = true;
        Account account = GetThroughCache(address) ?? ThrowNonExistingAccount();
        if (account.Balance < balanceChange)
        {
            ThrowInsufficientBalanceException(address);
        }

        UInt256 newBalance = account.Balance - balanceChange;
        Account changedAccount = new(nonce, newBalance, account.StorageRoot, account.CodeHash);
        if (_logger.IsTrace) Trace(address, account, changedAccount);

        PushUpdate(address, changedAccount);

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Trace(Address address, Account account, Account changedAccount)
            => _logger.Trace($"Update {address} B {account.Balance.ToHexString(skipLeadingZeros: true)} -> {changedAccount.Balance.ToHexString(skipLeadingZeros: true)} N {account.Nonce} -> {changedAccount.Nonce}");

        [DoesNotReturn, StackTraceHidden]
        static Account ThrowNonExistingAccount()
            => throw new InvalidOperationException("Updating balance of a non-existing account");

        [DoesNotReturn, StackTraceHidden]
        static void ThrowInsufficientBalanceException(Address address)
            => throw new InsufficientBalanceException(address);
    }

    private struct Change(Address address, Account? account, ChangeType type, int prevIdx)
    {
        public readonly Address Address = address;
        public Account? Account = account;
        public readonly ChangeType ChangeType = type;

        /// <summary>Index into <c>_changes</c> of the previous change for the same address, or -1 if none.</summary>
        public readonly int PrevIdx = prevIdx;

        public readonly bool IsNull => ChangeType == ChangeType.Null;
        public readonly Account RequiredAccount => Account ?? throw new InvalidOperationException($"{ChangeType} changes require an account value.");
    }

    internal struct ChangeTrace(Account? before, Account? after)
    {
        public ChangeTrace(Account? after) : this(null, after)
        {
        }

        public Account? Before { get; set; } = before;
        public Account? After { get; set; } = after;
    }
}

internal static class Extensions
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void AddToTrace(this Dictionary<AddressAsKey, ChangeTrace> trace, Address address, Account? change) => trace.Add(address, new ChangeTrace(change));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void UpdateTrace(this Dictionary<AddressAsKey, ChangeTrace> trace, Address address, Account? change) => trace[address] = new ChangeTrace(change, trace[address].After);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ReportStateTrace(this Dictionary<AddressAsKey, ChangeTrace> trace, IWorldStateTracer stateTracer, OptimizedHashSet<AddressAsKey> nullAccountReads, StateProvider stateProvider)
    {
        foreach (Address nullRead in nullAccountReads)
        {
            // // this may be enough, let us write tests
            stateTracer.ReportAccountRead(nullRead);
        }
        ReportChanges(trace, stateTracer, stateProvider);
    }

    private static void ReportChanges(Dictionary<AddressAsKey, ChangeTrace> trace, IStateTracer stateTracer, StateProvider stateProvider)
    {
        foreach (KeyValuePair<AddressAsKey, ChangeTrace> entry in trace)
        {
            Address address = entry.Key;
            ChangeTrace change = entry.Value;
            bool someChangeReported = false;

            Account? before = change.Before;
            Account? after = change.After;

            UInt256? beforeBalance = before?.Balance;
            UInt256? afterBalance = after?.Balance;

            UInt256? beforeNonce = before?.Nonce;
            UInt256? afterNonce = after?.Nonce;

            Hash256? beforeCodeHash = before?.CodeHash;
            Hash256? afterCodeHash = after?.CodeHash;

            if (beforeCodeHash != afterCodeHash)
            {
                ReadOnlyMemory<byte> beforeCode = beforeCodeHash is null
                    ? default
                    : beforeCodeHash == Keccak.OfAnEmptyString
                        ? Array.Empty<byte>()
                        : stateProvider.GetCode(in beforeCodeHash.ValueHash256);
                ReadOnlyMemory<byte> afterCode = afterCodeHash is null
                    ? default
                    : afterCodeHash == Keccak.OfAnEmptyString
                        ? Array.Empty<byte>()
                        : stateProvider.GetCode(in afterCodeHash.ValueHash256);

                if (!(beforeCode.IsEmpty && afterCode.IsEmpty))
                {
                    stateTracer.ReportCodeChange(address, beforeCode, afterCode);
                }

                someChangeReported = true;
            }

            if (afterBalance != beforeBalance)
            {
                stateTracer.ReportBalanceChange(address, beforeBalance, afterBalance);
                someChangeReported = true;
            }

            if (afterNonce != beforeNonce)
            {
                stateTracer.ReportNonceChange(address, beforeNonce, afterNonce);
                someChangeReported = true;
            }

            if (!someChangeReported)
            {
                stateTracer.ReportAccountRead(address);
            }
        }
    }
}
