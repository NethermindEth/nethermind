// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.State.OverridableEnv;

namespace Nethermind.Consensus.Tracing;

public partial class GethStyleTracer
{
    public IGethTraceCallBatch? OpenCallBatch(BlockHeader header, GethTraceOptions options) =>
        options.TxIndex is null ? new CallBatch(this, header, options, blockProcessingEnv) : null;

    private sealed class CallBatch(GethStyleTracer owner, BlockHeader header, GethTraceOptions options, IOverridableEnv<BlockProcessingComponents> env) : IBudgetedGethTraceCallBatch
    {
        private readonly GethTraceOptions _batchOptions = options with { JavaScriptBatch = new TracerRuntime.Batch() };
        private Scope<BlockProcessingComponents>? _scope;
        private Dictionary<Address, ulong>? _originalNonces;
        private bool _disposed;
        internal CallBatchPreparation Preparation { get; } = new();

        public GethLikeTxTrace? Trace(Transaction tx, CancellationToken token, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
            Trace(tx, nativeTraceDataBudget: null, javaScriptResultBudget: null, token, writer, pipeWriter);

        public GethLikeTxTrace? Trace(Transaction tx, TraceDataBudget? nativeTraceDataBudget, TraceDataBudget? javaScriptResultBudget, CancellationToken token) =>
            Trace(tx, nativeTraceDataBudget, javaScriptResultBudget, token, writer: null, pipeWriter: null);

        /// <summary>Returns <paramref name="callOptions"/> with the budgets that are set, copying it only when one is.</summary>
        private static GethTraceOptions WithBudgets(GethTraceOptions callOptions, TraceDataBudget? nativeTraceDataBudget, TraceDataBudget? javaScriptResultBudget) =>
            nativeTraceDataBudget is null && javaScriptResultBudget is null
                ? callOptions
                : callOptions with
                {
                    NativeTraceDataBudget = nativeTraceDataBudget ?? callOptions.NativeTraceDataBudget,
                    JavaScriptResultBudget = javaScriptResultBudget ?? callOptions.JavaScriptResultBudget
                };

        /// <remarks>
        /// A call in the shared scope uses the batch options; a call after disposal uses the same options without the
        /// shared JavaScript runtimes. Only the options of the path taken get the call's budgets.
        /// </remarks>
        private GethLikeTxTrace? Trace(Transaction tx, TraceDataBudget? nativeTraceDataBudget, TraceDataBudget? javaScriptResultBudget,
            CancellationToken token, Utf8JsonWriter? writer, PipeWriter? pipeWriter)
        {
            token.ThrowIfCancellationRequested();
            tx.Hash ??= tx.CalculateHash();
            // A buffered caller may enumerate an inner bundle after disposing the outer enumerator.
            if (_disposed)
                return owner.TraceCall(header, tx, WithBudgets(options, nativeTraceDataBudget, javaScriptResultBudget), token, writer, pipeWriter);
            try
            {
                _scope ??= env.BuildAndOverride(header.Clone(), stateOverride: null);
                GethLikeTxTrace? result = owner.TraceCall(header, tx, WithBudgets(_batchOptions, nativeTraceDataBudget, javaScriptResultBudget),
                    token, writer, pipeWriter, this);
                if (Preparation.Prepared) _scope.Component.WorldState.Reset();
                else CloseScope();
                return result;
            }
            catch
            {
                CloseScope();
                throw;
            }
        }

        internal BlockProcessingComponents Components => _scope!.Component;

        internal void Prepare(Transaction tx, IOverridableCodeInfoRepository code, IReleaseSpec spec, ulong number)
        {
            IWorldState state = Components.WorldState;
            if (Preparation.Prepared)
            {
                // The executor loads the nonce before applying a single call's overrides.
                if (tx.SenderAddress is { } sender && sender != Address.SystemUser && _originalNonces?.TryGetValue(sender, out ulong nonce) == true)
                    tx.Nonce = nonce;
                return;
            }

            if (options.StateOverrides is { } overrides)
            {
                if (Preparation.CanReuse)
                {
                    foreach ((Address address, AccountOverride account) in overrides)
                        if (account?.Nonce is not null) (_originalNonces ??= [])[address] = state.GetNonce(address);
                }
                state.ApplyStateOverrides(code, overrides, spec, number, merkleize: false);
            }
            if (Preparation.CanReuse)
            {
                // Transactions commit their journals. Flush the baseline to this private scope once so Reset()
                // discards each call's in-memory commits and exposes the same accounts and slots to the next call.
                state.Commit(spec.WithoutEip158(), commitRoots: true);
                Preparation.Prepared = true;
            }
        }

        private void CloseScope()
        {
            _scope?.Dispose();
            _scope = null;
            _originalNonces = null;
            Preparation.Prepared = Preparation.CanReuse = false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { CloseScope(); }
            finally { _batchOptions.JavaScriptBatch!.Dispose(); }
        }
    }
}
