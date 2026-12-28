// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using BenchmarkDotNet.Attributes;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NSubstitute;

namespace Nethermind.Evm.Benchmark;

[MemoryDiagnoser]
public class FrameGasEstimatorBenchmark
{
    private const ulong GasCap = 100_000_000;
    private const ulong FrameExecutionNeed = 20_000;

    private GasEstimator _estimator = null!;
    private Transaction _tx = null!;
    private BlockExecutionContext _context;
    private bool[] _fill = null!;

    [Params(8, 64)]
    public int FrameCount { get; set; }

    [Params(0, 1024)]
    public int FrameDataLength { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _estimator = new GasEstimator(new FixedNeedProcessor(), Substitute.For<IReadOnlyStateProvider>());
        Random random = new(42);
        TxFrame[] frames = new TxFrame[FrameCount];
        for (int i = 0; i < frames.Length; i++)
        {
            byte[] data = new byte[FrameDataLength];
            random.NextBytes(data);
            frames[i] = new TxFrame(FrameMode.Sender, default, TestItem.AddressB, 0, 0, UInt256.Zero, data);
        }
        _tx = new Transaction { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = frames };
        _context = new BlockExecutionContext(Build.A.BlockHeader.WithNumber(1).WithGasLimit(60_000_000).TestObject, Eip8141Prototype.Instance);
        _fill = new bool[FrameCount];
        Array.Fill(_fill, true);
    }

    [Benchmark]
    public bool EstimateFrameGas() =>
        _estimator.EstimateFrameGas(_tx, _context, _fill, _fill, GasCap, 150, null, CancellationToken.None, out _).IsError;

    private sealed class FixedNeedProcessor : ITransactionProcessor
    {
        public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions options)
        {
            TxFrame[] frames = transaction.Frames!;
            IFrameTxReceiptTracer tracer = (IFrameTxReceiptTracer)txTracer;
            TxFrameReceipt[] receipts = new TxFrameReceipt[frames.Length];
            for (int i = 0; i < frames.Length; i++)
            {
                bool ok = frames[i].ExecutionGasLimit >= FrameExecutionNeed;
                tracer.ReportFrameEnd(i, ok ? null : EvmExceptionType.OutOfGas);
                receipts[i] = new TxFrameReceipt(ok ? TxFrameReceipt.StatusSuccess : TxFrameReceipt.StatusFailure,
                    ok ? FrameExecutionNeed : frames[i].ExecutionGasLimit, 0, []);
            }
            tracer.ReportFrameTxReceipt(transaction.SenderAddress!, receipts);
            return TransactionResult.Ok;
        }

        public void SetBlockExecutionContext(BlockHeader blockHeader) { }

        public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) { }
    }
}
