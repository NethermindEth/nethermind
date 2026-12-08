// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Arkiv.Execution;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// Tracing on the node as the Runner composes it (<see cref="ArkivHost"/>): <c>debug_trace*</c> and <c>trace_*</c>
/// replay a block on the stock trace processor, outside Arkiv's block processing, and an Arkiv transaction is no EVM
/// execution to replay. Each answer is read in full, not streamed.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivTracingTests
{
    private static readonly GethTraceOptions StructLogs = GethTraceOptions.Default with { StreamMode = false };
    private static readonly GethTraceOptions CallTracer = GethTraceOptions.Default with { StreamMode = false, Tracer = "callTracer" };

    [Test]
    public async Task Replays_of_an_imported_block_are_refused_at_the_head_and_below_it()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Transaction transfer = Transfer(0);
        Block first = await host.ProduceAndImport(transfer);
        IDebugRpcModule debug = host.Container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        ITraceRpcModule trace = host.Container.Resolve<IRpcModuleFactory<ITraceRpcModule>>().Create();
        // The head's own header, so its hash, over a body without the protocol purge: an execution the block never had.
        Block withoutPurge = new(first.Header, first.Body.WithChangedTransactions([transfer]));

        Dictionary<string, string> atHead = Replays(debug, trace, transfer, first);
        string crafted = Outcome(() => debug.debug_traceBlock(Rlp.Encode(withoutPurge), StructLogs));
        await host.ProduceAndImport();
        await host.ProduceAndImport();
        Dictionary<string, string> below = Replays(debug, trace, transfer, first);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Chain.Head.Number, Is.GreaterThan(first.Number), "below the store's head as well as the canonical one");
            foreach ((string call, string outcome) in atHead) Assert.That(outcome, Does.Contain(ArkivTransactionProcessor.NotTraceable), $"{call} at the head");
            Assert.That(crafted, Does.Contain(ArkivTransactionProcessor.NotTraceable), "debug_traceBlock of a body the head never had");
            foreach ((string call, string outcome) in below) Assert.That(outcome, Does.Contain(ArkivTransactionProcessor.NotTraceable), $"{call} below the head");
        }
    }

    /// <summary>Each replay of <paramref name="block"/>, or of <paramref name="transaction"/> in it, and what it answered.</summary>
    private static Dictionary<string, string> Replays(IDebugRpcModule debug, ITraceRpcModule trace, Transaction transaction, Block block)
    {
        BlockParameter number = new(block.Number);
        return new()
        {
            ["debug_traceTransaction with struct logs"] = Outcome(() => debug.debug_traceTransaction(transaction.Hash!, StructLogs)),
            ["debug_traceTransaction with callTracer"] = Outcome(() => debug.debug_traceTransaction(transaction.Hash!, CallTracer)),
            ["debug_traceBlockByNumber with struct logs"] = Outcome(() => debug.debug_traceBlockByNumber(number, StructLogs)),
            ["debug_traceBlockByNumber with callTracer"] = Outcome(() => debug.debug_traceBlockByNumber(number, CallTracer)),
            ["trace_block"] = Outcome(() => trace.trace_block(number)),
            ["trace_transaction"] = Outcome(() => trace.trace_transaction(transaction.Hash!)),
        };
    }

    /// <summary>
    /// What <paramref name="call"/> answered: its error, the number of traces it returned (a streamed answer is read in
    /// full here, as the server would write it), or what it threw.
    /// </summary>
    private static string Outcome<T>(Func<ResultWrapper<T>> call)
    {
        try
        {
            using ResultWrapper<T> result = call();
            if (result.Result.ResultType == ResultType.Failure) return $"failed: {result.Result.Error}";
            return result.Data is IEnumerable<object> traces ? $"{traces.Count()} traces" : $"a trace: {result.Data}";
        }
        catch (Exception e)
        {
            return $"threw: {e}";
        }
    }

    private static Transaction Transfer(ulong nonce) => Build.A.Transaction
        .WithType(TxType.EIP1559)
        .WithChainId(ArkivHost.ChainId)
        .WithNonce(nonce)
        .WithTo(ArkivHost.Keys[8].Address)
        .WithValue(1)
        .WithGasLimit(21_000)
        .WithMaxFeePerGas(10 * Unit.GWei)
        .WithMaxPriorityFeePerGas(Unit.GWei)
        .SignedAndResolved(ArkivHost.Ecdsa, ArkivHost.Keys[0])
        .TestObject;
}
