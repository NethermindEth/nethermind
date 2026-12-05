// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Sequencer;
using Nethermind.Evm.State;
using Nethermind.State;

namespace Nethermind.Eez.Follower.RollupX;

internal sealed class NativeDerivedBlockExecutor(ILifetimeScope rootLifetime, IWorldStateManager worldStates,
    DerivedBlockBuilder builder, NativeCanonicalHistory history, NativeParentHistory parents) : IDerivedBlockExecutor
{
    public IDerivedBlockSession BeginSession() =>
        BeginSession(static b => b.AddScoped<NativeDerivedSuffix>().AddScoped<IBlockProcessor.IBlockTransactionsExecutor, NativeDerivedTransactionsExecutor>());

    /// <summary>A session that executes an ordinary block to pick its pool transactions into <paramref name="pool"/>.</summary>
    internal IDerivedBlockSession BeginPoolSession(RollupXPoolSelection pool) =>
        BeginSession(b => b.AddScoped(pool).AddScoped<IBlockProcessor.IBlockTransactionsExecutor, RollupXPoolTransactionsExecutor>());

    private IDerivedBlockSession BeginSession(Action<ContainerBuilder> transactions)
    {
        NativeL1HeaderChain captured = history.Read();
        IWorldStateScopeProvider state = worldStates.CreateResettableWorldState();
        ILifetimeScope scope = rootLifetime.BeginLifetimeScope(b =>
        {
            b.AddScoped(state).AddScoped(captured).AddScoped<IReceiptStorage>(NullReceiptStorage.Instance).AddScoped<NativeDerivedOrigin>();
            transactions(b);
        });
        IDerivedBlockSession execution = DerivedBlockExecutor.OpenSession(scope, builder);
        return new Session(execution, history, parents, scope.Resolve<NativeDerivedOrigin>(), captured);
    }

    private sealed class Session(IDerivedBlockSession execution, NativeCanonicalHistory history, NativeParentHistory parents,
        NativeDerivedOrigin context, NativeL1HeaderChain captured) : IDerivedBlockSession
    {
        private NativeL1HeaderChain _evidence = captured;
        private L1Anchor? _settlement;

        public async ValueTask<Block> ExecuteAsync(BlockHeader parent, DerivedBlock derived, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            L1Anchor anchor = derived.NativeHistoryAnchor ?? throw NativeL1Header.Invalid("derived native block has no settlement anchor");
            if (_settlement is { } bound && bound != anchor)
                throw NativeL1Header.Invalid("derived native session changed settlement anchor");
            NativeHistoryState state = parents.ReadParent(parent);
            if (state.Endpoint < _evidence.FirstNumber || state.Endpoint > _evidence.Endpoint.Number ||
                anchor.Number < _evidence.FirstNumber || anchor.Number > _evidence.Endpoint.Number)
                _evidence = await history.Prepare(state.Endpoint, anchor, token);
            NativeL1Header endpoint = _evidence.At(anchor.Number);
            if (endpoint.Hash != anchor.Hash.ValueHash256 || endpoint.Timestamp != anchor.Timestamp ||
                endpoint.PrevRandao != anchor.MixHash.ValueHash256 || anchor.ParentHash is { } hash && endpoint.ParentHash != hash.ValueHash256)
                throw NativeL1Header.Invalid("derived native history differs from settlement anchor");
            if (_evidence.Endpoint.Number != anchor.Number) _evidence = _evidence.Range(_evidence.FirstNumber, anchor.Number);
            _settlement = anchor;
            context.Evidence = _evidence;
            token.ThrowIfCancellationRequested();
            context.DeriveOrigin = derived.NativeOriginFromParent;
            try { return await execution.ExecuteAsync(parent, derived, token); }
            finally { context.DeriveOrigin = false; }
        }

        public void Dispose() => execution.Dispose();
    }
}
