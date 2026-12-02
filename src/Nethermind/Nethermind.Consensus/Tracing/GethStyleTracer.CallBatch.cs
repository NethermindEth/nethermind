// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.State.OverridableEnv;

namespace Nethermind.Consensus.Tracing;

public partial class GethStyleTracer
{
    CallBatch IGethStyleTracer.OpenCallBatch(BlockHeader header, GethTraceOptions options) => new(this, header, options, blockProcessingEnv);

    internal sealed class CallBatch(GethStyleTracer owner, BlockHeader header, GethTraceOptions options, IOverridableEnv<BlockProcessingComponents> env) : IDisposable
    {
        private readonly TracerRuntime.Batch _runtime = new();
        private Scope<BlockProcessingComponents>? _scope;
        private UInt256? _blobFee;
        private Dictionary<Address, ulong>? _originalNonces;
        private bool _disposed;
        internal bool CanReuse { get; set; }
        internal bool Prepared { get; private set; }

        internal GethLikeTxTrace? Trace(Transaction tx, CancellationToken token, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null)
        {
            token.ThrowIfCancellationRequested();
            tx.Hash ??= tx.CalculateHash();
            // A buffered caller may enumerate an inner bundle after disposing the outer enumerator.
            if (_disposed) return owner.TraceCall(header, tx, options, token, writer, pipeWriter);
            UInt256? fee = GetCallBlobBaseFee(tx, options);
            if (_blobFee != fee) CloseScope();
            _blobFee = fee;
            try
            {
                _scope ??= env.BuildAndOverride(header.Clone(), stateOverride: null);
                GethLikeTxTrace? result = owner.TraceCall(header, tx, options with { JavaScriptBatch = _runtime }, token, writer, pipeWriter, this);
                if (Prepared) _scope.Component.WorldState.Reset();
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
            if (Prepared)
            {
                // The executor loads the nonce before applying a single call's overrides.
                if (tx.SenderAddress is { } sender && sender != Address.SystemUser && _originalNonces?.TryGetValue(sender, out ulong nonce) == true)
                    tx.Nonce = nonce;
                return;
            }

            if (options.StateOverrides is { } overrides)
            {
                if (CanReuse)
                {
                    foreach ((Address address, AccountOverride account) in overrides)
                        if (account?.Nonce is not null) (_originalNonces ??= [])[address] = state.GetNonce(address);
                }
                state.ApplyStateOverrides(code, overrides, spec, number, merkleize: false);
            }
            if (CanReuse)
            {
                // Transactions commit their journals. Flush the baseline to this private scope once so Reset()
                // discards each call's in-memory commits and exposes the same accounts and slots to the next call.
                state.Commit(spec.WithoutEip158(), commitRoots: true);
                Prepared = true;
            }
        }

        private void CloseScope()
        {
            _scope?.Dispose();
            _scope = null;
            _originalNonces = null;
            Prepared = CanReuse = false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { CloseScope(); }
            finally { _runtime.Dispose(); }
        }
    }
}
