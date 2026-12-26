// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.State;
using static Nethermind.Evm.State.IWorldStateScopeProvider;

namespace Nethermind.Consensus.Producers;

/// <summary>Runs each candidate against fresh parent state and retains the last candidate's trie for finalization.</summary>
internal sealed class PayloadFinalizationScopeProvider(Func<IWorldStateScopeProvider> createProvider,
    Func<Hash256?, PreBlockCaches?>? getWarmedAccounts = null, bool prefetchEnabled = true) : IWorldStateScopeProvider, IDisposable
{
    private readonly Lazy<IWorldStateScopeProvider> _reader = new(createProvider);
    private IWorldStateScopeProvider? _executionProvider;
    private int _disposed;
    private CandidateScope? _candidate;
    private Round? _round;

    public bool HasRoot(BlockHeader? baseBlock) => _reader.Value.HasRoot(baseBlock);
    public bool HasStateForTargetBlock(BlockHeader targetBlock) => _reader.Value.HasStateForTargetBlock(targetBlock);
    public bool TryBeginScope(BlockHeader? baseBlock, LocalMetrics metrics, [NotNullWhen(true)] out IScope? scope) =>
        _reader.Value.TryBeginScope(baseBlock, metrics, out scope);

    public bool TryBeginScopeAtTarget(BlockHeader target, LocalMetrics metrics, [NotNullWhen(true)] out IScope? scope)
    {
        IWorldStateScopeProvider execution = Interlocked.Exchange(ref _executionProvider, null) ?? createProvider();
        try
        {
            PreBlockCaches? warmedAccounts = execution.GetType() == typeof(TrieStoreScopeProvider) ? getWarmedAccounts?.Invoke(target.ParentHash) : null;
            if (execution.TryBeginScopeAtTarget(target, metrics, out scope))
            {
                scope = _candidate = new CandidateScope(this, execution, scope, warmedAccounts);
                return true;
            }
        }
        catch
        {
            (execution as IDisposable)?.Dispose();
            throw;
        }
        ReturnProvider(execution);
        return false;
    }

    private void ReturnProvider(IWorldStateScopeProvider execution)
    {
        (Interlocked.Exchange(ref _executionProvider, execution) as IDisposable)?.Dispose();
        if (Volatile.Read(ref _disposed) != 0)
            (Interlocked.Exchange(ref _executionProvider, null) as IDisposable)?.Dispose();
    }

    internal void BeginFinalization(BlockToProduce block, WorldState? executionState = null, bool hasBlockAccessList = false)
    {
        if (block.PayloadRound is not { IsCancellationRequested: false } identity || _candidate is not { CanCapture: true } candidate) return;

        if (_round is null || !ReferenceEquals(_round.Identity, identity))
        {
            Round? previous = _round;
            _round = null;
            previous?.Dispose();
            _round = new Round(identity, identity.Token);
        }
        candidate.BeginFinalization(_round, prefetchEnabled && !hasBlockAccessList ? block.CommittedTransactions : null, executionState);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _round?.Dispose();
        (Interlocked.Exchange(ref _executionProvider, null) as IDisposable)?.Dispose();
        if (_reader.IsValueCreated) (_reader.Value as IDisposable)?.Dispose();
    }

    // A round has at most one idle scope. Cancellation takes ownership of the idle scope, while an in-flight
    // candidate keeps its scope until branch processing and its background readers have finished.
    private sealed class Round : IDisposable
    {
        public readonly object Identity;
        private RetainedTrie? _idle;
        private readonly CancellationTokenRegistration _registration;
        private int _closed;
        private Task? _release;

        public Round(object identity, CancellationToken cancellation)
        {
            Identity = identity;
            _registration = cancellation.UnsafeRegister(static state => ((Round)state!).Close(), this);
        }

        public RetainedTrie? Take() => Interlocked.Exchange(ref _idle, null);

        public void Return(RetainedTrie trie)
        {
            Interlocked.Exchange(ref _idle, trie)?.Dispose();
            if (Volatile.Read(ref _closed) != 0) Take()?.Dispose();
        }

        private void Close()
        {
            Volatile.Write(ref _closed, 1);
            if (Take() is { } idle)
                _release = Task.Run(idle.Dispose);
        }

        public void Dispose()
        {
            Volatile.Write(ref _closed, 1);
            _registration.Dispose();
            Take()?.Dispose();
            _release?.GetAwaiter().GetResult();
        }
    }

    private sealed class RetainedTrie(IWorldStateScopeProvider provider, IScope scope, Hash256 parentRoot) : IDisposable
    {
        public readonly IScope Scope = scope;
        public readonly Hash256 ParentRoot = parentRoot;
        public PayloadStateChanges? Previous;

        public bool SupportsIndependentDisposal => provider is IIndependentScopeDisposal { SupportsIndependentDisposal: true };

        public void Dispose()
        {
            try { Scope.Dispose(); }
            finally { (provider as IDisposable)?.Dispose(); }
        }
    }

    private sealed class CandidateScope(PayloadFinalizationScopeProvider owner, IWorldStateScopeProvider executionProvider, IScope parent, PreBlockCaches? warmedAccounts) : IScope
    {
        private const int MinContractsForParallelDisposal = 64;
        private Round? _round;
        private PayloadStateChanges? _changes;
        private PayloadTransactions? _handoff;
        private RetainedTrie? _trie;
        private Hash256? _parentRoot;
        private PayloadStateChanges? _freshChanges;
        private WorldState? _executionState;
        private bool _applied;
        private bool _hashed;
        private bool _disposed;
        internal bool CanCapture { get; private set; } = parent.StorageRootsAreAuthoritative;

        private IScope Current => _applied && _trie is not null ? _trie.Scope : parent;

        public Hash256 RootHash => Current.RootHash;
        public bool StorageRootsAreAuthoritative => parent.StorageRootsAreAuthoritative;
        public ICodeDb CodeDb => parent.CodeDb;
        private PreBlockCaches? _warmedAccounts = warmedAccounts;
        private Hash256? _readRoot;

        public Account? Get(Address address)
        {
            if (_warmedAccounts is { } cache && cache.TryReadProducerAccount(_readRoot ??= parent.RootHash, address, out Account? account))
            {
                parent.HintGet(address, account);
                return account;
            }
            return Current.Get(address);
        }
        public void HintGet(Address address, Account? account) => Current.HintGet(address, account);
        public void HintWarmAccount(Address address) => parent.HintWarmAccount(address);
        public void HintWarmSlot(Address address, in UInt256 index) => parent.HintWarmSlot(address, in index);
        public void HintWarmSlot(Address address, in UInt256 index, bool isDelete) => parent.HintWarmSlot(address, in index, isDelete);
        public bool SupportsPrefetch => parent.SupportsPrefetch;
        public void Prefetch(Span<Address> accounts, Span<StorageCell> slots, CancellationToken token) => parent.Prefetch(accounts, slots, token);
        public IStorageTree CreateStorageTree(Address address) => Current.CreateStorageTree(address);
        public Task HintBal(ReadOnlyBlockAccessList bal, IAsyncBalReaderSink? sink = null) => parent.HintBal(bal, sink);

        internal void BeginFinalization(Round round, PayloadTransactions? handoff, WorldState? executionState)
        {
            _executionState = executionState;
            _round = round;
            _hashed = false;
            _handoff = parent.SupportsPrefetch ? handoff : null;
            // The concrete WorldState flushes its per-contract change map once, with a single Set per changed slot.
            _changes = new PayloadStateChanges(uniqueStorageWrites: executionState is not null);
        }

        public IWorldStateWriteBatch StartWriteBatch(int estimatedAccountNum)
        {
            _warmedAccounts = null;
            // A plugin that flushes an intermediate root no longer has the entire candidate in its last batch.
            if (!CanCapture) ApplyPendingChanges();
            CanCapture = false;
            if (_changes is not null)
            {
                _parentRoot = parent.RootHash;
                _trie ??= TakePreviousTrie();
                PayloadStateChanges? discarded = null;
                Task? release = null;
                if (_trie?.Previous is { } previous && _executionState is { } state && previous.PrefersFreshTrie(state))
                {
                    discarded = previous;
                    if (previous.StorageCount >= MinContractsForParallelDisposal && Environment.ProcessorCount > 1 && _trie.SupportsIndependentDisposal)
                    {
                        release = Task.Run(_trie.Dispose);
                        _trie = null;
                    }
                    else
                    {
                        DiscardTrie();
                    }
                }
                if (_trie is not null) return _changes;
                _freshChanges = _changes;
                try { return _changes.WriteThrough(parent, estimatedAccountNum, discarded, _executionState, release); }
                catch
                {
                    release?.GetAwaiter().GetResult();
                    throw;
                }
            }
            _round = null;
            return Current.StartWriteBatch(estimatedAccountNum);
        }

        public void UpdateRootHash()
        {
            _hashed = false;
            ApplyPendingChanges();
            Current.UpdateRootHash();
            _hashed = true;
        }

        private void ApplyPendingChanges()
        {
            _warmedAccounts = null;
            if (_changes is { } changes)
            {
                _changes = null;
                Apply(changes);
            }
        }

        private void Apply(PayloadStateChanges changes)
        {
            _parentRoot ??= parent.RootHash;
            if (_handoff is not null) _handoff.StatePrefetch = changes.GetPrefetchKeys(_parentRoot);
            if (_freshChanges is not null)
            {
                if (!changes.CanRetainFreshTrie) _round = null;
                return;
            }
            _trie ??= TakePreviousTrie();
            bool incremental = changes.CanApplyIncrementally(parent);
            if (!incremental)
            {
                _round = null;
                DiscardTrie();
            }

            // A clear or root replacement can erase untouched parent slots. Building it on the clean parent also
            // discards any cached storage trees whose root no longer identifies that contract's storage.
            changes.Apply(_trie?.Scope ?? parent, parent, _trie?.Previous);
            if (_trie is not null) _trie.Previous = changes;
            else _freshChanges = changes;
            _applied = true;
        }

        private void DiscardTrie()
        {
            RetainedTrie? trie = _trie;
            _trie = null;
            trie?.Dispose();
        }

        private RetainedTrie? TakePreviousTrie()
        {
            RetainedTrie? trie = _round!.Take();
            if (trie is null || trie.ParentRoot == parent.RootHash) return trie;
            trie.Dispose();
            return null;
        }

        public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken token = default)
        {
            ApplyPendingChanges();
            CanCapture = false;
            _round = null;
            Current.ApplyBal(bal, token);
        }

        public void Commit(ulong blockNumber)
        {
            ApplyPendingChanges();
            CanCapture = false;
            _round = null;
            Current.Commit(blockNumber);
        }

        public void WriteBackCommittedState(Func<IBlockChangeSnapshot> takeSnapshot) => Current.WriteBackCommittedState(takeSnapshot);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner._candidate = null;
            // A Patricia scope and its provider share one StateTree; both move to the round together.
            if (_freshChanges is not null && _hashed && _round is not null)
            {
                _round.Return(new RetainedTrie(executionProvider, parent, _parentRoot!) { Previous = _freshChanges });
                return;
            }
            try
            {
                if (_trie is not null)
                {
                    if (_hashed && _round is not null) _round.Return(_trie);
                    else _trie.Dispose();
                }
            }
            finally
            {
                try { parent.Dispose(); }
                catch
                {
                    (executionProvider as IDisposable)?.Dispose();
                    throw;
                }
                owner.ReturnProvider(executionProvider);
            }
        }
    }
}
