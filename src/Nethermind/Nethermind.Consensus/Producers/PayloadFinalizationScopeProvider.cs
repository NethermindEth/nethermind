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
using static Nethermind.Evm.State.IWorldStateScopeProvider;

namespace Nethermind.Consensus.Producers;

/// <summary>Runs each candidate against fresh parent state and retains the last candidate's trie for finalization.</summary>
internal sealed class PayloadFinalizationScopeProvider(Func<IWorldStateScopeProvider> createProvider) : IWorldStateScopeProvider, IDisposable
{
    private readonly IWorldStateScopeProvider _reader = createProvider();
    private CandidateScope? _candidate;
    private Round? _round;

    public bool HasRoot(BlockHeader? baseBlock) => _reader.HasRoot(baseBlock);
    public bool HasStateForTargetBlock(BlockHeader targetBlock) => _reader.HasStateForTargetBlock(targetBlock);
    public bool TryBeginScope(BlockHeader? baseBlock, LocalMetrics metrics, [NotNullWhen(true)] out IScope? scope) =>
        _reader.TryBeginScope(baseBlock, metrics, out scope);

    public bool TryBeginScopeAtTarget(BlockHeader target, LocalMetrics metrics, [NotNullWhen(true)] out IScope? scope)
    {
        if (!_reader.TryBeginScopeAtTarget(target, metrics, out scope)) return false;
        scope = _candidate = new CandidateScope(this, scope, target);
        return true;
    }

    internal void BeginFinalization(BlockToProduce block, bool hasBlockAccessList = false)
    {
        if (block.PayloadRound is not { IsCancellationRequested: false } identity || _candidate is not { CanCapture: true } candidate) return;

        if (_round is null || !ReferenceEquals(_round.Identity, identity))
        {
            _round?.Dispose();
            _round = new Round(identity, identity.Token);
        }
        candidate.BeginFinalization(_round, hasBlockAccessList ? null : block.CommittedTransactions);
    }

    public void Dispose()
    {
        _round?.Dispose();
        (_reader as IDisposable)?.Dispose();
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

        public void Dispose()
        {
            try { Scope.Dispose(); }
            finally { (provider as IDisposable)?.Dispose(); }
        }
    }

    private RetainedTrie? OpenTrie(BlockHeader target, Hash256 parentRoot)
    {
        // A Patricia provider owns its StateTree. Two scopes over the same provider would reset each other's root.
        IWorldStateScopeProvider provider = createProvider();
        try
        {
            if (provider.TryBeginScopeAtTarget(target, new LocalMetrics(), out IScope? scope))
                return new RetainedTrie(provider, scope, parentRoot);
        }
        catch
        {
            (provider as IDisposable)?.Dispose();
            throw;
        }

        (provider as IDisposable)?.Dispose();
        return null;
    }

    private sealed class CandidateScope(PayloadFinalizationScopeProvider owner, IScope parent, BlockHeader target) : IScope
    {
        private Round? _round;
        private PayloadStateChanges? _changes;
        private PayloadTransactions? _handoff;
        private RetainedTrie? _trie;
        private bool _applied;
        private bool _hashed;
        internal bool CanCapture { get; private set; } = parent.StorageRootsAreAuthoritative;

        private IScope Current => _applied && _trie is not null ? _trie.Scope : parent;

        public Hash256 RootHash => Current.RootHash;
        public bool StorageRootsAreAuthoritative => parent.StorageRootsAreAuthoritative;
        public ICodeDb CodeDb => parent.CodeDb;
        public Account? Get(Address address) => Current.Get(address);
        public void HintGet(Address address, Account? account) => Current.HintGet(address, account);
        public void HintWarmAccount(Address address) => parent.HintWarmAccount(address);
        public void HintWarmSlot(Address address, in UInt256 index) => parent.HintWarmSlot(address, in index);
        public bool SupportsPrefetch => parent.SupportsPrefetch;
        public void Prefetch(Span<Address> accounts, Span<StorageCell> slots, CancellationToken token) => parent.Prefetch(accounts, slots, token);
        public IStorageTree CreateStorageTree(Address address) => Current.CreateStorageTree(address);
        public Task HintBal(ReadOnlyBlockAccessList bal, IAsyncBalReaderSink? sink = null) => parent.HintBal(bal, sink);

        internal void BeginFinalization(Round round, PayloadTransactions? handoff)
        {
            _round = round;
            _handoff = parent.SupportsPrefetch ? handoff : null;
            _changes = new PayloadStateChanges();
        }

        public IWorldStateWriteBatch StartWriteBatch(int estimatedAccountNum)
        {
            // A plugin that flushes an intermediate root no longer has the entire candidate in its last batch.
            CanCapture = false;
            if (_changes is not null) return _changes;
            _round = null;
            return Current.StartWriteBatch(estimatedAccountNum);
        }

        public void UpdateRootHash()
        {
            if (_changes is { } changes)
            {
                _changes = null;
                Apply(changes);
            }
            Current.UpdateRootHash();
            _hashed = true;
        }

        private void Apply(PayloadStateChanges changes)
        {
            if (_handoff is not null) _handoff.StatePrefetch = changes.GetPrefetchKeys(parent.RootHash);
            _trie = _round!.Take();
            bool incremental = changes.CanApplyIncrementally(parent);
            if (_trie?.ParentRoot != parent.RootHash || !incremental)
            {
                _trie?.Dispose();
                _trie = null;
            }
            if (_trie is null && incremental)
                _trie = owner.OpenTrie(target, parent.RootHash);

            // A clear or root replacement can erase untouched parent slots. Building it on the clean parent also
            // discards any cached storage trees whose root no longer identifies that contract's storage.
            changes.Apply(_trie?.Scope ?? parent, parent, _trie?.Previous);
            if (_trie is not null) _trie.Previous = changes;
            _applied = true;
        }

        public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken token = default)
        {
            CanCapture = false;
            _round = null;
            Current.ApplyBal(bal, token);
        }

        public void Commit(ulong blockNumber)
        {
            CanCapture = false;
            _round = null;
            Current.Commit(blockNumber);
        }

        public void WriteBackCommittedState(Func<IBlockChangeSnapshot> takeSnapshot) => Current.WriteBackCommittedState(takeSnapshot);

        public void Dispose()
        {
            owner._candidate = null;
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
                parent.Dispose();
            }
        }
    }
}
