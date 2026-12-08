// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.JsonRpc.TraceStore.Ots;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.JsonRpc.TraceStore.Test;

public class PackedHistoryBlockTracerTests
{
    [Test]
    public async Task Production_execution_membership_matches_parity_without_trace_store(
        [Values("call", "revert", "nested-revert", "create", "create2", "rejected-create", "suicide", "precompile-zero", "precompile-value")] string scenario)
    {
        OracleTracer oracle = new();
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Osaka.Instance))
            .AddSingleton<IMainProcessingModule>(new CollectorModule(oracle)));
        ulong nonce = 0;
        Address child = TestItem.AddressC;
        if (scenario == "nested-revert")
        {
            byte[] runtime = Prepare.EvmCode.CallWithValue(TestItem.AddressF, 50000, 1).PushData(0).PushData(0).Op(Instruction.REVERT).Done;
            Block deployment = await chain.AddBlock(ExecutionTransaction(nonce++, Prepare.EvmCode.ForInitOf(runtime).Done, 0));
            child = chain.ReceiptStorage.Get(deployment)[0].ContractAddress!;
        }
        byte[] init = Prepare.EvmCode.ForInitOf(new byte[] { (byte)Instruction.STOP }).Done;
        Prepare code = scenario switch
        {
            "call" => Prepare.EvmCode.CallWithValue(TestItem.AddressF, 50000, 1),
            "revert" => Prepare.EvmCode.CallWithValue(TestItem.AddressF, 50000, 1).PushData(0).PushData(0).Op(Instruction.REVERT),
            "nested-revert" => Prepare.EvmCode.CallWithValue(child, 150000, 2),
            "create" => Prepare.EvmCode.Create(init, 1),
            "create2" => Prepare.EvmCode.Create2(init, [1], 1),
            "rejected-create" => Prepare.EvmCode.Create(init, 100),
            "suicide" => Prepare.EvmCode.PushData(TestItem.AddressF).Op(Instruction.SELFDESTRUCT),
            "precompile-zero" => Prepare.EvmCode.CallWithValue(new Address("0x0000000000000000000000000000000000000004"), 50000, 0),
            _ => Prepare.EvmCode.CallWithValue(new Address("0x0000000000000000000000000000000000000004"), 50000, 1)
        };
        Transaction tx = ExecutionTransaction(nonce, code.Op(Instruction.STOP).Done, 10);
        Block block = await chain.AddBlock(tx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions, Has.Length.EqualTo(1));
            Assert.That(oracle.CheckedTransactions, Is.GreaterThanOrEqualTo(1));
        }
    }

    [Test]
    public void Rejected_actions_and_nested_failures_match_parity(
        [Values(ExecutionType.CALL, ExecutionType.CREATE, ExecutionType.CREATE2)] ExecutionType type,
        [Values(EvmExceptionType.NotEnoughBalance, EvmExceptionType.TransactionCollision, EvmExceptionType.CallDepthExceeded)] EvmExceptionType error) =>
        Compare(tracer =>
        {
            tracer.ReportAction(100000, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.TRANSACTION);
            tracer.ReportRejectedAction(1000, 0, 0, TestItem.AddressB, TestItem.AddressC, default, type, error);
            tracer.ReportAction(1000, 1, TestItem.AddressB, TestItem.AddressD, default, ExecutionType.CALL);
            tracer.ReportSelfDestruct(TestItem.AddressD, 1, TestItem.AddressF);
            tracer.ReportActionError(EvmExceptionType.OutOfGas);
            tracer.ReportActionRevert(0, default);
        });

    [Test]
    public void Precompile_filter_and_successful_creation_match_parity([Values] bool topLevel, [Values(0, 1)] int value) =>
        Compare(tracer =>
        {
            if (!topLevel) tracer.ReportAction(100000, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.TRANSACTION);
            tracer.ReportAction(1000, (UInt256)value, TestItem.AddressB, TestItem.AddressC, default,
                topLevel ? ExecutionType.TRANSACTION : ExecutionType.STATICCALL, isPrecompileCall: true);
            tracer.ReportActionEnd(0, default);
            if (!topLevel)
            {
                tracer.ReportAction(1000, 0, TestItem.AddressB, TestItem.AddressD, default, ExecutionType.CREATE2);
                tracer.ReportActionEnd(0, TestItem.AddressF, default);
                tracer.ReportActionEnd(0, default);
            }
        });

    [Test]
    public void No_frame_root_fallback_matches_parity([Values] bool creation, [Values] bool failed) =>
        Compare(_ => { }, creation, failed);

    [Test]
    public void Frame_synthetic_root_and_undispatched_frames_match_parity([Values] bool failed)
    {
        Transaction tx = FrameTxTestFrames.FrameTx(
            new TxFrame(FrameMode.Sender, 0, TestItem.AddressC, 10000, 10000, 0, default),
            new TxFrame(FrameMode.Verify, 0, TestItem.AddressD, 10000, 10000, 0, default),
            new TxFrame(FrameMode.Sender, 0, TestItem.AddressF, 10000, 10000, 0, default));
        Compare(tracer =>
        {
            tracer.ReportAction(1000, 0, tx.SenderAddress!, TestItem.AddressC, default, ExecutionType.TRANSACTION, isPrecompileCall: true);
            tracer.ReportActionEnd(0, default);
            IFrameTxReceiptTracer frames = (IFrameTxReceiptTracer)tracer;
            frames.ReportFrameEnd(0, null);
            frames.ReportFrameEnd(1, EvmExceptionType.Revert);
            frames.ReportFrameTxReceipt(TestItem.AddressA,
                [new(1, 0, 0, []), new(0, 0, 0, []), new(2, 0, 0, [])]);
        }, failed: failed, transaction: tx);
    }

    [Test]
    public void Empty_blocks_and_non_body_system_traces_do_not_invent_postings()
    {
        Block block = Build.A.Block.TestObject;
        PackedHistoryBlockTracer collector = new();
        collector.StartNewBlockTrace(block);
        Assert.That(collector.StartNewTxTrace(null), Is.SameAs(NullTxTracer.Instance));
        collector.EndTxTrace();
        Assert.That(collector.StartNewTxTrace(new SystemTransaction()), Is.SameAs(NullTxTracer.Instance));
        collector.EndTxTrace();
        collector.EndBlockTrace();
        Assert.That(collector.TakeCompleted(block), Is.Empty);
        Assert.Throws<InvalidDataException>(() => collector.TakeCompleted(block));
    }

    [Test]
    public void Completed_dictionary_is_detached_and_speculative_state_is_reset()
    {
        Transaction tx = Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithTo(TestItem.AddressB).TestObject;
        Block block = Build.A.Block.WithTransactions(tx).TestObject;
        PackedHistoryBlockTracer collector = new();
        collector.StartNewBlockTrace(block);
        Assert.Throws<InvalidDataException>(() => collector.TakeCompleted(block));
        ITxTracer tracer = collector.StartNewTxTrace(tx);
        Assert.Throws<InvalidDataException>(() => collector.EndTxTrace());
        tracer.MarkAsSuccess(TestItem.AddressB, default, [], []);
        collector.EndTxTrace(); collector.EndBlockTrace();
        Dictionary<Address, HashSet<int>> first = collector.TakeCompleted(block);
        collector.StartNewBlockTrace(Build.A.Block.TestObject);
        Assert.That(first.Keys, Is.EquivalentTo(new[] { TestItem.AddressA, TestItem.AddressB }));
        Assert.Throws<InvalidDataException>(() => collector.TakeCompleted(block));
    }

    [Test]
    public void Duplicate_memberships_do_not_consume_position_budget()
    {
        Transaction tx = Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithTo(TestItem.AddressA).TestObject;
        Block block = Build.A.Block.WithTransactions(tx).TestObject;
        PackedHistoryBlockTracer collector = new(maxPositions: 1);
        collector.StartNewBlockTrace(block);
        ITxTracer tracer = collector.StartNewTxTrace(tx);
        for (int i = 0; i < 10; i++)
        {
            tracer.ReportAction(1, 0, TestItem.AddressA, TestItem.AddressA, default, ExecutionType.TRANSACTION);
            tracer.ReportActionEnd(0, default);
        }
        tracer.MarkAsSuccess(TestItem.AddressA, default, [], []);
        collector.EndTxTrace(); collector.EndBlockTrace();
        Assert.That(collector.TakeCompleted(block)[TestItem.AddressA], Is.EquivalentTo(new[] { 0 }));
    }

    [Test]
    public void Shared_addresses_preserve_each_transaction_position()
    {
        Transaction[] transactions = [
            Build.A.Transaction.WithHash(TestItem.KeccakA).WithSenderAddress(TestItem.AddressA).WithTo(TestItem.AddressB).TestObject,
            Build.A.Transaction.WithHash(TestItem.KeccakB).WithSenderAddress(TestItem.AddressA).WithTo(TestItem.AddressB).TestObject];
        Block block = Build.A.Block.WithTransactions(transactions).TestObject;
        OracleTracer oracle = new();
        oracle.StartNewBlockTrace(block);
        foreach (Transaction tx in transactions)
        {
            using ITxTracer tracer = oracle.StartNewTxTrace(tx);
            tracer.MarkAsSuccess(TestItem.AddressB, default, [], []);
            oracle.EndTxTrace();
        }
        oracle.EndBlockTrace();
        Assert.That(oracle.CheckedTransactions, Is.EqualTo(2));
    }

    [Test]
    public void Oversized_block_is_rejected_before_transaction_tracing()
    {
        Block empty = Build.A.Block.TestObject;
        Block oversized = empty.WithReplacedBody(empty.Body.WithChangedTransactions(new Transaction[65537]));
        PackedHistoryBlockTracer collector = new();
        Assert.Throws<InvalidDataException>(() => collector.StartNewBlockTrace(oversized));
        collector.StartNewBlockTrace(empty);
        collector.EndBlockTrace();
        Assert.That(collector.TakeCompleted(empty), Is.Empty);
    }

    [Test]
    public void Position_and_memory_bounds_reject_incomplete_output([Values] bool memory)
    {
        Transaction tx = Build.A.Transaction.TestObject;
        Block block = Build.A.Block.WithTransactions(tx).TestObject;
        PackedHistoryBlockTracer collector = memory ? new(memoryBudget: 4096) : new(maxPositions: 0);
        collector.StartNewBlockTrace(block);
        ITxTracer tracer = collector.StartNewTxTrace(tx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.IsTracingActions && tracer.IsTracingReceipt, Is.True);
            Assert.That(tracer.IsCollectingLogs || tracer.IsTracingInstructions || tracer.IsTracingCode || tracer.IsTracingState, Is.False);
        }
        Assert.Throws<InvalidDataException>(() => tracer.ReportAction(1, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.TRANSACTION));
        tracer.ReportActionEnd(0, default);
        tracer.MarkAsSuccess(TestItem.AddressB, default, [], []);
        collector.EndTxTrace();
        Assert.Throws<InvalidDataException>(() => collector.EndBlockTrace());
        Assert.Throws<InvalidDataException>(() => collector.TakeCompleted(block));
    }

    private static Transaction ExecutionTransaction(ulong nonce, byte[] data, UInt256 value) =>
        Build.A.Transaction.WithTo(null).WithNonce(nonce).WithGasLimit(500000).WithGasPrice(2_000_000_000)
            .WithValue(value).WithData(data).SignedAndResolved(TestItem.PrivateKeyB).TestObject;

    private static void Compare(Action<ITxTracer> actions, bool creation = false, bool failed = false, Transaction? transaction = null)
    {
        Transaction tx = transaction ?? Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithTo(creation ? null : TestItem.AddressB).TestObject;
        tx.Hash ??= TestItem.KeccakA;
        Block block = Build.A.Block.WithTransactions(tx).TestObject;
        OracleTracer oracle = new();
        oracle.StartNewBlockTrace(block);
        using ITxTracer tracer = oracle.StartNewTxTrace(tx);
        actions(tracer);
        if (failed) tracer.MarkAsFailed(TestItem.AddressB, default, [], "Reverted");
        else tracer.MarkAsSuccess(TestItem.AddressB, default, [], []);
        oracle.EndTxTrace(); oracle.EndBlockTrace();
        Assert.That(oracle.CheckedTransactions, Is.EqualTo(1));
    }

    private sealed class CollectorModule(OracleTracer tracer) : Module, IMainProcessingModule
    {
        protected override void Load(ContainerBuilder builder) => builder.RegisterInstance(tracer).As<IBlockTracer>();
    }

    private sealed class OracleTracer : BlockTracer
    {
        private readonly PackedHistoryBlockTracer _collector = new();
        private readonly ParityLikeBlockTracer _parity = new(ParityTraceTypes.Trace);
        private Block? _block;
        internal int CheckedTransactions;
        public override void StartNewBlockTrace(Block block)
        {
            _block = block;
            _collector.StartNewBlockTrace(block); _parity.StartNewBlockTrace(block);
        }
        public override ITxTracer StartNewTxTrace(Transaction? tx) => new CompositeTxTracer(((IBlockTracer)_parity).StartNewTxTrace(tx), _collector.StartNewTxTrace(tx));
        public override void EndTxTrace() { _parity.EndTxTrace(); _collector.EndTxTrace(); }
        public override void EndBlockTrace()
        {
            _parity.EndBlockTrace(); _collector.EndBlockTrace();
            Block block = _block ?? throw new AssertionException("Oracle block not started");
            Dictionary<Address, HashSet<int>> expected = [];
            foreach (ParityLikeTxTrace trace in _parity.BuildResult())
            {
                if (trace.TransactionPosition is not { } position || trace.Action is not { } root) continue;
                Stack<ParityTraceAction> actions = new();
                actions.Push(root);
                while (actions.TryPop(out ParityTraceAction? action))
                {
                    Add(action.From); Add(action.To); Add(action.Result?.Address);
                    Add(OtsRpcModule.GetDestination(action, root, block.Transactions[position]));
                    foreach (ParityTraceAction child in action.Subtraces) actions.Push(child);
                }
                void Add(Address? address)
                {
                    if (address is null) return;
                    if (!expected.TryGetValue(address, out HashSet<int>? positions)) expected.Add(address, positions = []);
                    positions.Add(position);
                }
            }
            Dictionary<Address, HashSet<int>> actual = _collector.TakeCompleted(block);
            Assert.That(actual.Keys, Is.EquivalentTo(expected.Keys));
            using (Assert.EnterMultipleScope())
                foreach ((Address address, HashSet<int> positions) in expected)
                    Assert.That(actual[address], Is.EquivalentTo(positions), address.ToString());
            CheckedTransactions += block.Transactions.Length;
        }
    }
}
