// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Eez.Follower;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.JsonRpc.Client;

namespace Nethermind.Eez.CrossChain;

/// <summary>Tells a cross-chain transaction from an ordinary one by running it on its source chain.</summary>
internal interface ICrossChainClassifier
{
    /// <returns>Whether a call of the run enters the manager, or <see langword="null"/> when the run failed, which holds the transaction.</returns>
    /// <remarks>rX:crates/eez-node/src/ingress.rs:807 and :917, which fails closed.</remarks>
    Task<bool?> IsCrossChain(Transaction transaction, Address sender, CancellationToken token);
}

/// <summary>Runs the transaction on the L2 head this node holds, as <c>debug_traceCall</c> on <c>latest</c> would.</summary>
/// <remarks>A transaction over the head's gas limit is not run: no block can include it, so it goes to the pool, which refuses it.</remarks>
internal sealed class LocalCrossChainClassifier(IBlockTree blockTree, IShareableTxProcessorSource processors, ISpecProvider specs, Address manager)
    : ICrossChainClassifier
{
    public Task<bool?> IsCrossChain(Transaction transaction, Address sender, CancellationToken token)
    {
        if (blockTree.Head?.Header is not { } head) return Task.FromResult<bool?>(null);
        if (transaction.GasLimit > head.GasLimit) return Task.FromResult<bool?>(false);
        if (!processors.TryBuild(head, out IReadOnlyTxProcessingScope? scope)) return Task.FromResult<bool?>(null);
        using (scope)
        {
            DispatchTracer tracer = new(manager);
            transaction.SenderAddress ??= sender;
            try
            {
                scope.TransactionProcessor.CallAndRestore(transaction, new BlockExecutionContext(head, specs.GetSpec(head)), tracer, ExecutionOptions.SkipValidation);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return Task.FromResult<bool?>(null);
            }
            return Task.FromResult<bool?>(tracer.Found);
        }
    }

    private sealed class DispatchTracer : TxTracer
    {
        private readonly Address _manager;

        public DispatchTracer(Address manager)
        {
            _manager = manager;
            IsTracingActions = true;
        }

        public bool Found { get; private set; }

        public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType,
            bool isPrecompileCall = false) =>
            Found |= CrossChainDispatch.IsDispatch(to, input.Span, _manager);
    }
}

/// <summary>Traces the transaction on the L1 <c>pending</c> block through <c>debug_traceCall</c> with the call tracer.</summary>
internal sealed class TraceCrossChainClassifier(IJsonRpcClient rpc, Address manager) : ICrossChainClassifier
{
    public async Task<bool?> IsCrossChain(Transaction transaction, Address sender, CancellationToken token)
    {
        EezL1CallFrame? frame;
        try
        {
            frame = await rpc.Post<EezL1CallFrame?>("debug_traceCall",
                new { from = sender, to = transaction.To, gas = transaction.GasLimit.ToHexString(true), value = transaction.Value, data = transaction.Data.ToArray() },
                "pending", new { tracer = "callTracer" }).WaitAsync(token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
        return frame is { } root ? CrossChainDispatch.Contains(in root, manager) : null;
    }
}
