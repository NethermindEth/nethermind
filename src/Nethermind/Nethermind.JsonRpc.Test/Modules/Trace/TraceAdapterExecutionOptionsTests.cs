// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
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

    private static void AssertProcessedOnceWith(ITransactionProcessor processor, Transaction transaction, ExecutionOptions options)
    {
        processor.Received(1).Process(Arg.Any<Transaction>(), Arg.Any<ITxTracer>(), Arg.Any<ExecutionOptions>());
        processor.Received(1).Process(transaction, NullTxTracer.Instance, options);
    }
}
