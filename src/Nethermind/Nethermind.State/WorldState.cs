// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing.State;
using Nethermind.Int256;
using Nethermind.Logging;

[assembly: InternalsVisibleTo("Ethereum.Test.Base")]
[assembly: InternalsVisibleTo("Ethereum.Blockchain.Test")]
[assembly: InternalsVisibleTo("Nethermind.State.Test")]
[assembly: InternalsVisibleTo("Nethermind.State.ZkEvm.Test")]
[assembly: InternalsVisibleTo("Nethermind.Benchmark")]
[assembly: InternalsVisibleTo("Nethermind.Blockchain.Test")]
[assembly: InternalsVisibleTo("Nethermind.Consensus")]
[assembly: InternalsVisibleTo("Nethermind.Consensus.Test")]
[assembly: InternalsVisibleTo("Nethermind.Consensus")]
[assembly: InternalsVisibleTo("Nethermind.Merge.Plugin")]
[assembly: InternalsVisibleTo("Nethermind.State.Flat.Test")]
[assembly: InternalsVisibleTo("Nethermind.Synchronization.Test")]
[assembly: InternalsVisibleTo("Nethermind.Synchronization")]

namespace Nethermind.State
{
    public sealed partial class WorldState : IWorldState
    {
        /// <summary>The initial account-map capacity used for block processing.</summary>
        public const int DefaultInitialAccountCapacity = 4_096;

        internal readonly StateProvider _stateProvider;
        internal readonly PersistentStorageProvider _persistentStorageProvider;
        private readonly TransientStorageProvider _transientStorageProvider;
        // Per-scope counter accumulator shared with the providers and scope; folded into the global
        // Metrics in Commit/EndScope to avoid per-increment cross-thread contention.
        private readonly LocalMetrics _localMetrics = new();
        private IWorldStateScopeProvider.IScope? _currentScope;
        private bool _isInScope;
        private readonly ILogger _logger;
        private readonly EventHandler<IWorldStateScopeProvider.AccountUpdated> _onAccountUpdated;
        private readonly Func<IWorldStateScopeProvider.IBlockChangeSnapshot> _takeBlockChangeSnapshot;
        private readonly Action<Address> _clearStorageOfRemovedAccount;

        public Hash256 StateRoot
        {
            get
            {
                GuardInScope();
                return _stateProvider.StateRoot;
            }
        }

        public WorldState(
            IWorldStateScopeProvider scopeProvider,
            ILogManager logManager,
            int initialAccountCapacity = DefaultInitialAccountCapacity)
        {
            ScopeProvider = scopeProvider;
            _stateProvider = new StateProvider(logManager, _localMetrics, initialAccountCapacity);
            _persistentStorageProvider = new PersistentStorageProvider(_stateProvider, logManager, _localMetrics, initialAccountCapacity);
            _transientStorageProvider = new TransientStorageProvider(logManager);
            _logger = logManager.GetClassLogger<WorldState>();
            _onAccountUpdated = (_, updatedAccount) => _stateProvider.SetState(updatedAccount.Address, updatedAccount.Account);
            _takeBlockChangeSnapshot = () => new BlockChangeSnapshot(
                _stateProvider.CopyAccountChanges(),
                _persistentStorageProvider.DetachBlockChanges());
            _clearStorageOfRemovedAccount = _persistentStorageProvider.ClearStorage;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [MemberNotNull(nameof(_currentScope))]
        private void GuardInScope()
        {
            if (_currentScope is null) ThrowOutOfScope();
        }

        [Conditional("DEBUG")]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void DebugGuardInScope()
        {
#if DEBUG
            if (_currentScope is null) ThrowOutOfScope();
#endif
        }

        [StackTraceHidden, DoesNotReturn]
        private void ThrowOutOfScope() => throw new InvalidOperationException($"{nameof(IWorldState)} must only be used within scope");

        public Account GetAccount(Address address)
        {
            DebugGuardInScope();
            return _stateProvider.GetAccount(address);
        }

        public bool TryGetAccount(Address address, out AccountStruct account)
        {
            // Note: This call is for compatibility with `IAccountStateProvider` and should not be called directly by VM. Because its slower.
            Account stateAccount = _stateProvider.GetAccount(address);
            account = new AccountStruct(stateAccount.Nonce, stateAccount.Balance, _persistentStorageProvider.GetStorageRoot(address), stateAccount.CodeHash);

            return !account.IsTotallyEmpty;
        }

        public bool IsContract(Address address)
        {
            DebugGuardInScope();
            return _stateProvider.IsContract(address);
        }

        public void GetOriginal(in StorageCell storageCell, out UInt256 value)
        {
            DebugGuardInScope();
            _persistentStorageProvider.GetOriginal(in storageCell, out value);
        }

        public UInt256 GetOriginalBalance(Address address)
        {
            DebugGuardInScope();
            return _stateProvider.GetOriginalBalance(address);
        }
        public void Get(in StorageCell storageCell, out UInt256 value)
        {
            DebugGuardInScope();
            _persistentStorageProvider.Get(in storageCell, out value);
        }
        public void Set(in StorageCell storageCell, in UInt256 newValue)
        {
            DebugGuardInScope();
            _persistentStorageProvider.Set(storageCell, newValue);
        }

        public void Set(in StorageCell storageCell, in UInt256 newValue, in UInt256 currentValue)
            => Set(in storageCell, in newValue);

        /// <summary>Reads a parent-state slot without recording a journal entry.</summary>
        /// <remarks>Only for immutable BAL parent readers.</remarks>
        internal void GetPureReadStorage(in StorageCell cell, out UInt256 value)
        {
            DebugGuardInScope();
            _persistentStorageProvider.GetPureRead(in cell, out value);
        }

        public bool TryGetStorageBeforeClear(in StorageCell storageCell, out UInt256 value)
        {
            DebugGuardInScope();
            return _persistentStorageProvider.TryGetBeforeClear(in storageCell, out value);
        }

        /// <summary>Reads a parent-state account without recording a journal entry.</summary>
        /// <remarks>Only for immutable BAL parent readers.</remarks>
        internal Account? GetPureReadAccount(Address address)
        {
            DebugGuardInScope();
            return _stateProvider.GetPureRead(address);
        }
        public void GetTransientState(in StorageCell storageCell, out UInt256 value)
        {
            DebugGuardInScope();
            _transientStorageProvider.Get(in storageCell, out value);
        }
        public void SetTransientState(in StorageCell storageCell, in UInt256 newValue)
        {
            DebugGuardInScope();
            _transientStorageProvider.Set(storageCell, newValue);
        }
        public void Reset(bool resetBlockChanges = true)
        {
            DebugGuardInScope();
            _stateProvider.Reset(resetBlockChanges);
            _persistentStorageProvider.Reset(resetBlockChanges);
            _transientStorageProvider.Reset(resetBlockChanges);
        }
        public bool MayHavePendingStorage(Address address) => !IsTrieBacked || _persistentStorageProvider.HasCachedStorage(address);

        /// <summary>Refuses an overlay before changing accounts if locally cached storage would hide its values.</summary>
        public bool TryApplyAccountOverlay(IStateReadOverlay overlay)
        {
            if (_persistentStorageProvider.HasCachedStorage(overlay)) return false;
            _stateProvider.ApplyAccountOverlay(overlay);
            return true;
        }

        public void WarmUp(AccessList? accessList, CancellationToken cancellationToken = default)
        {
            if (accessList?.IsEmpty == false)
            {
                // Bail once cancelled (block done) so an over-declared list can't stall the end-of-block join.
                const int cancellationCheckMask = 0x3F; // check the token once per 64 warmed entries
                int warmed = 0;
                foreach ((Address address, AccessList.StorageKeysEnumerable storages) in accessList)
                {
                    if ((++warmed & cancellationCheckMask) == 0 && cancellationToken.IsCancellationRequested) return;
                    bool exists = _stateProvider.WarmUp(address);
                    foreach (UInt256 storage in storages)
                    {
                        if ((++warmed & cancellationCheckMask) == 0 && cancellationToken.IsCancellationRequested) return;
                        _persistentStorageProvider.WarmUp(new StorageCell(address, in storage), isEmpty: !exists);
                    }
                }
            }
        }

        public void WarmUp(Address address) => _stateProvider.WarmUp(address);

        public void Prefetch(Span<Address> accounts, Span<StorageCell> slots, CancellationToken cancellationToken) =>
            _currentScope?.Prefetch(accounts, slots, cancellationToken);

        public bool SupportsPrefetch => _currentScope?.SupportsPrefetch ?? false;

        public bool IsTrieBacked => _currentScope?.StorageRootsAreAuthoritative ?? true;
        public bool IsStateRootKnown => _currentScope?.IsStateRootKnown ?? true;
        public void ClearStorage(Address address)
        {
            DebugGuardInScope();
            _persistentStorageProvider.ClearStorage(address);
            _transientStorageProvider.ClearStorage(address);
        }
        public void MarkStorageDestroyed(Address address)
        {
            DebugGuardInScope();
            _persistentStorageProvider.MarkStorageDestroyed(address);
            _transientStorageProvider.ClearStorage(address);
        }
        public void RecalculateStateRoot()
        {
            DebugGuardInScope();
            _stateProvider.RecalculateStateRoot();
        }
        public void DeleteAccount(Address address)
        {
            DebugGuardInScope();
            _stateProvider.DeleteAccount(address);
        }
        public void CreateAccount(Address address, in UInt256 balance, in ulong nonce = default)
        {
            DebugGuardInScope();
            _stateProvider.CreateAccount(address, balance, nonce);
        }

        public void CreateEmptyAccountIfDeleted(Address address) => _stateProvider.CreateEmptyAccountIfDeletedOrNew(address);

        public bool InsertCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec, bool isGenesis = false)
        {
            DebugGuardInScope();
            return _stateProvider.InsertCode(address, codeHash, code, spec, isGenesis);
        }

        public void InsertTransientCode(Address address, in ValueHash256 codeHash, ReadOnlyMemory<byte> code, IReleaseSpec spec)
        {
            DebugGuardInScope();
            _stateProvider.InsertTransientCode(address, codeHash, code, spec);
        }

        public void DiscardTransientCode()
        {
            DebugGuardInScope();
            _stateProvider.ResetTransientCode();
        }

        public void AddToBalance(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
        {
            DebugGuardInScope();
            _stateProvider.AddToBalance(address, balanceChange, spec, out oldBalance);
        }
        public void AddToBalance(Address address, in UInt256 balanceChange, IReleaseSpec spec)
            => AddToBalance(address, balanceChange, spec, out _);
        public bool AddToBalanceAndCreateIfNotExists(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
        {
            DebugGuardInScope();
            return _stateProvider.AddToBalanceAndCreateIfNotExists(address, balanceChange, spec, out oldBalance);
        }
        public void SubtractFromBalance(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
        {
            DebugGuardInScope();
            _stateProvider.SubtractFromBalance(address, balanceChange, spec, out oldBalance);
        }
        public void IncrementNonce(Address address, ulong delta, out ulong oldNonce)
        {
            DebugGuardInScope();
            _stateProvider.IncrementNonce(address, delta, out oldNonce);
        }
        public void DecrementNonce(Address address, ulong delta)
        {
            DebugGuardInScope();
            _stateProvider.DecrementNonce(address, delta);
        }

        public void CommitTree(ulong blockNumber)
        {
            GuardInScope();
            _stateProvider.UpdateStateRootIfNeeded();
            _currentScope.Commit(blockNumber);
            // The scope may cache the state it reads; it takes the block's final values before the providers drop them.
            _currentScope.WriteBackCommittedState(_takeBlockChangeSnapshot);
            _stateProvider.ClearRemovedAccounts();
            _persistentStorageProvider.ClearStorageMap();
        }

        public ulong GetNonce(Address address)
        {
            DebugGuardInScope();
            return _stateProvider.GetNonce(address);
        }

        public bool HasCode(Address address) => _stateProvider.GetAccount(address).HasCode;

        public bool TryBeginScope(BlockHeader? baseBlock, [NotNullWhen(true)] out IDisposable? scopeCloser)
        {
            if (_logger.IsTrace) _logger.Trace($"Beginning WorldState scope with baseblock {baseBlock?.ToString(BlockHeader.Format.Short) ?? "null"} with stateroot {baseBlock?.StateRoot?.ToString() ?? "null"}.");
            return TryBeginScope(baseBlock, atTarget: false, out scopeCloser);
        }

        public bool TryBeginScopeAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IDisposable? scopeCloser)
        {
            ArgumentNullException.ThrowIfNull(targetBlock);
            if (_logger.IsTrace) _logger.Trace($"Beginning WorldState scope for target {targetBlock.ToString(BlockHeader.Format.Short)}.");
            return TryBeginScope(targetBlock, atTarget: true, out scopeCloser);
        }

        private bool TryBeginScope(BlockHeader? block, bool atTarget, [NotNullWhen(true)] out IDisposable? scopeCloser)
        {
            if (Interlocked.CompareExchange(ref _isInScope, true, false))
            {
                throw new InvalidOperationException("Cannot create nested worldstate scope.");
            }

            try
            {
                bool acquired = atTarget
                    ? ScopeProvider.TryBeginScopeAtTarget(block!, _localMetrics, out IWorldStateScopeProvider.IScope? scope)
                    : ScopeProvider.TryBeginScope(block, _localMetrics, out scope);
                if (!acquired)
                {
                    EndScope();
                    scopeCloser = null;
                    return false;
                }

                _currentScope = scope!;
                _stateProvider.SetScope(scope);
                _persistentStorageProvider.SetBackendScope(scope);
            }
            catch
            {
                EndScope();
                throw;
            }

            scopeCloser = new ScopeCloser(this, block, atTarget);
            return true;
        }

        /// <summary>Ends the scope on the first dispose. A class rather than a lambda, so a scope allocates one object.</summary>
        private sealed class ScopeCloser(WorldState worldState, BlockHeader? block, bool atTarget) : IDisposable
        {
            private WorldState? _worldState = worldState;

            public void Dispose()
            {
                WorldState? owner = Interlocked.Exchange(ref _worldState, null);
                if (owner is null) return;
                owner.EndScope();
                if (owner._logger.IsTrace) owner._logger.Trace($"WorldState scope for {(atTarget ? "target" : "baseblock")} {block?.ToString(BlockHeader.Format.Short) ?? "null"} closed");
            }
        }

        private void EndScope()
        {
            try
            {
                if (_currentScope is not null)
                {
                    // Reset first: it unwinds code staged since the last commit, and this scope's only
                    // remaining chance to report that is the flush below.
                    Reset();
                    // Fold any counters accumulated outside a Commit (e.g. prewarmer read warming) before the scope closes.
                    _localMetrics.Flush();
                    _stateProvider.SetScope(null);
                    _persistentStorageProvider.SetBackendScope(null);
                    _currentScope.Dispose();
                }
            }
            finally
            {
                _currentScope = null;
                _isInScope = false;
            }
        }

        public bool IsInScope => _currentScope is not null;
        public IWorldStateScopeProvider ScopeProvider { get; }

        public bool HasStateForTargetBlock(BlockHeader targetBlock)
        {
            ArgumentNullException.ThrowIfNull(targetBlock);
            return ScopeProvider.HasStateForTargetBlock(targetBlock);
        }

        public Task HintBal(ReadOnlyBlockAccessList bal)
        {
            GuardInScope();
            return _currentScope.HintBal(bal);
        }

        internal static Task HintBalForParallelApply(IWorldState state, ReadOnlyBlockAccessList bal)
        {
            while (state is WorldStateDecorator decorator) state = decorator.InnerState;
            if (state is not WorldState worldState) return state.HintBal(bal);
            worldState.GuardInScope();
            ParallelApplyHint hint = new();
            Task completed = worldState._currentScope.HintBal(bal, hint);
            return completed.IsCompleted ? completed : Task.WhenAny(completed, hint.AccountsReady.Task).Unwrap();
        }

        internal Task HintBalWrites(ReadOnlyBlockAccessList bal)
        {
            GuardInScope();
            return _currentScope.HintBal(bal, WritesOnlyBalReaderSink.Instance);
        }

        /// <summary>Starts writes-only BAL warming when <paramref name="state"/> wraps a <see cref="WorldState"/>.</summary>
        /// <remarks>
        /// Unwraps <see cref="WorldStateDecorator"/> layers to avoid adding public <see cref="IWorldState"/> surface;
        /// non-<see cref="WorldState"/> implementations and custom wrappers that do not derive from
        /// <see cref="WorldStateDecorator"/> skip warming and return <see langword="null"/>.
        /// </remarks>
        internal static Task? HintBalWrites(IWorldState state, ReadOnlyBlockAccessList bal)
        {
            while (state is WorldStateDecorator decorator) state = decorator.InnerState;
            return state is WorldState worldState ? worldState.HintBalWrites(bal) : null;
        }

        /// <inheritdoc/>
        public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken cancellationToken = default)
        {
            GuardInScope();
            // The block's change record still feeds the cache write-back with what the BAL did not cover (AuRa's
            // contract rewrites and system accounts); only the BAL's own accounts leave it, now that the scope holds them.
            _stateProvider.ForgetBlockChanges(bal, _currentScope);
            _currentScope.ApplyBal(bal, cancellationToken);
            Reset(resetBlockChanges: false);
            _persistentStorageProvider.ForgetBlockChanges(bal);
        }

        public ref readonly UInt256 GetBalance(Address address)
        {
            DebugGuardInScope();
            return ref _stateProvider.GetBalance(address);
        }

        public ValueHash256 GetStorageRoot(Address address)
        {
            DebugGuardInScope();
            ArgumentNullException.ThrowIfNull(address);
            return _persistentStorageProvider.GetStorageRoot(address);
        }

        public ReadOnlyMemory<byte> GetCode(Address address)
        {
            DebugGuardInScope();
            return _stateProvider.GetCode(address);
        }

        public ref readonly ValueHash256 GetCodeHash(Address address)
        {
            DebugGuardInScope();
            return ref _stateProvider.GetCodeHash(address);
        }

        public bool AccountExists(Address address)
        {
            DebugGuardInScope();
            return _stateProvider.AccountExists(address);
        }

        public bool IsNonZeroAccount(Address address, out bool accountExists)
        {
            DebugGuardInScope();
            Account? account = _stateProvider.GetThroughCache(address);
            accountExists = account is not null;
            return account is not null && (account.IsContract || account.Nonce != 0);
        }

        public bool IsDeadAccount(Address address)
        {
            DebugGuardInScope();
            return _stateProvider.IsDeadAccount(address);
        }

        public bool HasStateForBlock(BlockHeader? header) => ScopeProvider.HasRoot(header);

        public void Commit(IReleaseSpec releaseSpec, IWorldStateTracer tracer, bool isGenesis = false, bool commitRoots = true)
        {
            GuardInScope();
            _transientStorageProvider.Commit(tracer);
            _persistentStorageProvider.Commit(tracer);
            _stateProvider.Commit(releaseSpec, tracer, commitRoots, isGenesis);
            _persistentStorageProvider.ClearStorageOfRemovedAccounts();

            if (commitRoots && (_persistentStorageProvider.HasRootsToUpdate || _stateProvider.ChangedAccountCount > 0))
            {
                using IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch = _currentScope.StartWriteBatch(_stateProvider.ChangedAccountCount);
                writeBatch.OnAccountUpdated += _onAccountUpdated;
                _persistentStorageProvider.FlushToTree(writeBatch);
                _stateProvider.FlushToTree(writeBatch);
            }

            // Fold this scope's accumulated counters into the global metrics. Runs per-tx commit and
            // at block-end on the block-processing thread, keeping ProcessingStats' MainThread* deltas current.
            _localMetrics.Flush();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Snapshot TakeSnapshot(bool newTransactionStart = false)
        {
            DebugGuardInScope();
            int persistentSnapshot = _persistentStorageProvider.TakeSnapshot(newTransactionStart);
            int transientSnapshot = _transientStorageProvider.TakeSnapshot(newTransactionStart);
            Snapshot.Storage storageSnapshot = new(persistentSnapshot, transientSnapshot);
            int stateSnapshot = _stateProvider.TakeSnapshot(newTransactionStart);
            return new Snapshot(storageSnapshot, stateSnapshot, -1);
        }

        public void Restore(Snapshot snapshot)
        {
            DebugGuardInScope();
            _persistentStorageProvider.Restore(snapshot.StorageSnapshot.PersistentStorageSnapshot);
            _transientStorageProvider.Restore(snapshot.StorageSnapshot.TransientStorageSnapshot);
            _stateProvider.Restore(snapshot.StateSnapshot);
        }

        internal void Restore(int state, int persistentStorage, int transientStorage)
        {
            DebugGuardInScope();
            Restore(new Snapshot(new Snapshot.Storage(persistentStorage, transientStorage), state, -1));
        }

        public void SetNonce(Address address, in ulong nonce)
        {
            DebugGuardInScope();
            _stateProvider.SetNonce(address, nonce);
        }

        public void SubtractFromBalanceAndSetNonce(Address address, in UInt256 balanceChange, ulong nonce, IReleaseSpec spec)
        {
            DebugGuardInScope();
            _stateProvider.SubtractFromBalanceAndSetNonce(address, in balanceChange, nonce);
        }

        public void CreateAccountIfNotExists(Address address, in UInt256 balance, in ulong nonce = default)
        {
            DebugGuardInScope();
            _stateProvider.CreateAccountIfNotExists(address, balance, nonce);
        }

        ArrayPoolList<AddressAsKey>? IWorldState.GetAccountChanges()
        {
            DebugGuardInScope();
            return _stateProvider.ChangedAddresses();
        }

        public void ResetTransient()
        {
            DebugGuardInScope();
            _transientStorageProvider.Reset();
        }

        public void RemoveEmptyAccounts(in Snapshot snapshot)
        {
            DebugGuardInScope();
            // Journaled, unlike the clear in Commit, so a restore to the snapshot brings the storage back.
            _stateProvider.RemoveEmptyAccounts(snapshot.StateSnapshot, _clearStorageOfRemovedAccount);
        }

        /// <inheritdoc cref="IWorldStateScopeProvider.IBlockChangeSnapshot"/>
        private sealed class BlockChangeSnapshot(
            ArrayPoolList<KeyValuePair<AddressAsKey, Account?>> accounts,
            IWorldStateScopeProvider.IBlockChangeSnapshot storage) : IWorldStateScopeProvider.IBlockChangeSnapshot
        {
            // Accounts first is safe only because a storage clear cannot drop an account write; the ordering that
            // matters, every storage clear before every slot write, is the storage snapshot's own.
            public void WriteTo(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch)
            {
                foreach (KeyValuePair<AddressAsKey, Account?> account in accounts)
                {
                    writeBatch.Set(account.Key.Value, account.Value);
                }

                storage.WriteTo(writeBatch);
            }

            public void Dispose()
            {
                // The storage half owns the pooled contract states and the world state's spare collections, so it is
                // released even if returning the account copy fails.
                try
                {
                    accounts.Dispose();
                }
                finally
                {
                    storage.Dispose();
                }
            }
        }
    }

    internal sealed class ParallelApplyHint : IWorldStateScopeProvider.IAsyncBalReaderSink
    {
        internal TaskCompletionSource AccountsReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnAccountRead(Address address, Account? account) { }
        public void OnStorageRead(in StorageCell storageCell, in UInt256 value) { }
    }

    internal interface IBalHintOptions
    {
        bool WritesOnly { get; }

        TaskCompletionSource? AccountsReady => null;

        public static ArrayPoolList<ReadOnlyAccountChanges> CopyAccounts(ReadOnlySpan<ReadOnlyAccountChanges> accounts, bool writesOnly)
        {
            if (!writesOnly) return [with(accounts)];

            const int initialWriteCapacity = 32;
            for (int i = 0; i < accounts.Length; i++)
            {
                if (accounts[i].HasStateChanges)
                {
                    ArrayPoolList<ReadOnlyAccountChanges> filtered = [with(Math.Min(accounts.Length - i, initialWriteCapacity))];
                    filtered.Add(accounts[i]);
                    for (i++; i < accounts.Length; i++)
                    {
                        ReadOnlyAccountChanges account = accounts[i];
                        if (account.HasStateChanges) filtered.Add(account);
                    }

                    return filtered;
                }
            }

            return ArrayPoolList<ReadOnlyAccountChanges>.Empty();
        }
    }

    internal sealed class WritesOnlyBalReaderSink : IWorldStateScopeProvider.IAsyncBalReaderSink, IBalHintOptions
    {
        public static readonly WritesOnlyBalReaderSink Instance = new();

        public bool WritesOnly => true;

        public void OnAccountRead(Address address, Account? account) { }

        public void OnStorageRead(in StorageCell storageCell, in UInt256 value) { }
    }
}
