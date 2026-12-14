// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules.Trace;

/// <summary>The execution options that the trace adapters pass to the transaction processor.</summary>
public class TraceAdapterExecutionOptionsTests
{
    // Replays of mined transactions run through both, so they must not ask for an exemption such as SkipRollupFees.
    [Test]
    public void Shared_trace_helpers_run_without_extra_options()
    {
        Transaction transaction = Build.A.Transaction.TestObject;
        ITransactionProcessor viaExtension = Substitute.For<ITransactionProcessor>();
        ITransactionProcessor viaAdapter = Substitute.For<ITransactionProcessor>();

        viaExtension.Trace(transaction, NullTxTracer.Instance);
        new TraceTransactionProcessorAdapter(viaAdapter).Execute(transaction, NullTxTracer.Instance);

        AssertProcessedOnceWith(viaExtension, transaction, ExecutionOptions.SkipValidationAndCommit);
        AssertProcessedOnceWith(viaAdapter, transaction, ExecutionOptions.SkipValidationAndCommit);
    }

    // A priced transaction takes the early return, an unpriced one the path that clears the base fee. The overlay module
    // replays mined transactions through the default, so only the trace module's call scope passes SkipRollupFees.
    [Test]
    public void Unpriced_call_trace_adapter_passes_its_extra_options([Values] bool priced, [Values] bool withExtra)
    {
        ITransactionProcessor processor = Substitute.For<ITransactionProcessor>();
        UnpricedCallTraceAdapter adapter = withExtra ? new(processor, ExecutionOptions.SkipRollupFees) : new(processor);
        adapter.SetBlockExecutionContext(new BlockExecutionContext(Build.A.BlockHeader.WithBaseFee(7).TestObject, Prague.Instance));
        Transaction transaction = Build.A.Transaction.WithGasPrice(priced ? 7UL : 0UL).TestObject;

        adapter.Execute(transaction, NullTxTracer.Instance);

        AssertProcessedOnceWith(processor, transaction,
            withExtra ? ExecutionOptions.SkipValidationAndCommit | ExecutionOptions.SkipRollupFees : ExecutionOptions.SkipValidationAndCommit);
    }

    private static void AssertProcessedOnceWith(ITransactionProcessor processor, Transaction transaction, ExecutionOptions options)
    {
        processor.Received(1).Process(Arg.Any<Transaction>(), Arg.Any<ITxTracer>(), Arg.Any<ExecutionOptions>());
        processor.Received(1).Process(transaction, NullTxTracer.Instance, options);
    }
}
