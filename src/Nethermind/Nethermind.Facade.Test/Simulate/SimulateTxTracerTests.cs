// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade.Simulate;
using NUnit.Framework;

namespace Nethermind.Facade.Test.Simulate;

public class SimulateTxTracerTests
{
    [Test]
    public void Traces_calls_only_when_the_result_needs_them(
        [Values] bool traceTransfers,
        [Values(TxType.Legacy, TxType.FrameTx)] TxType type,
        [Values] bool isContractCreation)
    {
        Transaction tx = Build.A.Transaction.WithType(type).WithTo(isContractCreation ? null : TestItem.AddressB).TestObject;
        SimulateTxTracer tracer = new(traceTransfers, tx, 1, TestItem.KeccakA, 1, 0, 0);
        bool expected = traceTransfers || type == TxType.FrameTx || isContractCreation;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.IsTracingActions, Is.EqualTo(expected));
            Assert.That(tracer.IsTracingLogs, Is.EqualTo(expected));
        }
    }

    [TestCase(ExecutionType.TRANSACTION, 1)]
    [TestCase(ExecutionType.CALL, 1)]
    [TestCase(ExecutionType.CREATE, 1)]
    [TestCase(ExecutionType.CREATE2, 1)]
    [TestCase(ExecutionType.CALLCODE, 0)]
    [TestCase(ExecutionType.DELEGATECALL, 0)]
    public void Traces_a_transfer_only_for_a_call_that_moves_ether(ExecutionType callType, int expectedLogs)
    {
        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressB).TestObject;
        SimulateTxTracer tracer = new(true, tx, 1, TestItem.KeccakA, 1, 0, 0);

        tracer.ReportAction(100_000, 1, TestItem.AddressB, TestItem.AddressC, Array.Empty<byte>(), callType);
        tracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(21_000, 21_000), [], []);

        Assert.That(tracer.TraceResult!.Logs, Has.Count.EqualTo(expectedLogs));
    }
}
