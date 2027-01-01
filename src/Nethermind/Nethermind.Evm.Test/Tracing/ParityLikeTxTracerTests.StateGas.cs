// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using NUnit.Framework;

namespace Nethermind.Evm.Test.Tracing;

public partial class ParityLikeTxTracerTests
{
    private const ulong AmsterdamReservoir = 200_000;

    private static readonly byte[] StoreToFreshSlotCode = Prepare.EvmCode.PushData(1).PushData(1).Op(Instruction.SSTORE).Done;

    [Test]
    public void Amsterdam_frame_reports_state_gas_apart_from_execution_gas([Values] bool fromReservoir, [Values] bool reverts)
    {
        byte[] code = reverts ? [.. StoreToFreshSlotCode, .. Prepare.EvmCode.Revert(0, 0).Done] : StoreToFreshSlotCode;
        ulong reservoir = fromReservoir ? AmsterdamReservoir : 0;

        ParityLikeTxTrace trace = TraceAmsterdam(code, reservoir);

        ParityTraceAction action = trace.Action!;
        ParityVmOperationTrace store = trace.VmTrace!.Operations!.Single(static op => op!.Pc == 4)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(action.StateGasReservoir, Is.EqualTo(reservoir));
            Assert.That(action.Result!.StateGasUsed, Is.EqualTo(reverts ? 0 : GasCostOf.SSetState));
            // Gas used is the execution gas alone, also when the state gas spilled into the execution budget.
            Assert.That(action.Result!.GasUsed, Is.EqualTo(trace.VmTrace.Operations!.Aggregate(0UL, static (sum, op) => sum + op!.Cost)));
            Assert.That(store.StateGasCost, Is.EqualTo(GasCostOf.SSetState));
            Assert.That(store.StateUsed, Is.EqualTo(fromReservoir ? reservoir - GasCostOf.SSetState : 0UL));
        }
    }

    /// <remarks>With a reservoir short of the child's charge, the charge spills into the child's execution gas, which its
    /// parent's gas used then counts only through the child's.</remarks>
    [Test]
    public void Amsterdam_parent_counts_the_state_gas_of_its_children([Values] bool childReverts, [Values(0UL, 50_000UL, AmsterdamReservoir)] ulong reservoir)
    {
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        byte[] childCode = childReverts ? [.. StoreToFreshSlotCode, .. Prepare.EvmCode.Revert(0, 0).Done] : StoreToFreshSlotCode;
        TestState.InsertCode(TestItem.AddressC, childCode, SpecProvider.GenesisSpec);
        byte[] code = Prepare.EvmCode.Call(TestItem.AddressC, 200_000).Op(Instruction.STOP).Done;

        ParityLikeTxTrace trace = TraceAmsterdam(code, reservoir);

        ParityTraceAction child = trace.Action!.Subtraces.Single();
        ParityVmTrace childVmTrace = trace.VmTrace!.Operations!.Single(static op => op!.Sub is not null)!.Sub!;
        long expected = childReverts ? 0 : GasCostOf.SSetState;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(child.StateGasReservoir, Is.EqualTo(reservoir));
            Assert.That(child.Result!.StateGasUsed, Is.EqualTo(expected));
            Assert.That(child.Result!.GasUsed, Is.EqualTo(childVmTrace.Operations!.Aggregate(0UL, static (sum, op) => sum + op!.Cost)));
            Assert.That(trace.Action.Result!.StateGasUsed, Is.EqualTo(expected));
            Assert.That(trace.Action.Result!.GasUsed, Is.EqualTo(SumOfCosts(trace.VmTrace) - child.Gas + child.Result!.GasUsed));
        }
    }

    [Test]
    public void Amsterdam_creation_counts_its_code_deposit_as_state_gas()
    {
        byte[] deployedCode = [0x00, 0x00, 0x00];
        byte[] code = Prepare.EvmCode.Create(Prepare.EvmCode.ForInitOf(deployedCode).Done, 0).Op(Instruction.STOP).Done;

        ParityLikeTxTrace trace = TraceAmsterdam(code, AmsterdamReservoir);

        IReleaseSpec spec = SpecProvider.GetSpec(MainnetSpecProvider.AmsterdamActivation);
        CodeDepositHandler.CalculateCost(spec, deployedCode.Length, out _, out long depositStateGas);
        ParityTraceAction create = trace.Action!.Subtraces.Single();
        ParityVmOperationTrace createOperation = trace.VmTrace!.Operations!.Single(static op => op!.Sub is not null)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.Result!.Code, Is.EqualTo(deployedCode));
            // The creation charge is the creating operation's, made before the frame is entered.
            Assert.That(create.Result!.StateGasUsed, Is.EqualTo(depositStateGas));
            Assert.That(createOperation.StateGasCost, Is.EqualTo(GasCostOf.CreateState));
            Assert.That(trace.Action.Result!.StateGasUsed, Is.EqualTo(GasCostOf.CreateState + depositStateGas));
        }
    }

    [Test]
    public void Amsterdam_top_level_creation_leaves_its_creation_charge_out_of_its_state_gas()
    {
        byte[] deployedCode = [0x00, 0x00, 0x00];
        (_, Transaction tx) = PrepareInitTx(MainnetSpecProvider.AmsterdamActivation, Eip7825Constants.DefaultTxGasLimitCap + AmsterdamReservoir,
            Prepare.EvmCode.ForInitOf(deployedCode).Done);
        Block block = BuildBlock(MainnetSpecProvider.AmsterdamActivation, SenderRecipientAndMiner.Default, null, 2 * Eip7825Constants.DefaultTxGasLimitCap);
        IReleaseSpec spec = SpecProvider.GetSpec(block.Header);
        ParityLikeTxTracer tracer = new(block, tx, ParityTraceTypes.Trace | ParityTraceTypes.VmTrace);
        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);
        ParityLikeTxTrace trace = tracer.BuildResult();

        CodeDepositHandler.CalculateCost(spec, deployedCode.Length, out ulong depositExecutionGas, out long depositStateGas);
        ParityTraceAction action = trace.Action!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(action.Result!.Code, Is.EqualTo(deployedCode));
            // The transaction charged the creation before entering the frame, out of the reservoir the frame reports.
            Assert.That(action.StateGasReservoir, Is.EqualTo(AmsterdamReservoir - (ulong)GasCostOf.CreateState));
            Assert.That(action.Result!.StateGasUsed, Is.EqualTo(depositStateGas));
            Assert.That(action.Result!.GasUsed, Is.EqualTo(SumOfCosts(trace.VmTrace!) + depositExecutionGas));
        }
    }

    [Test]
    public void Amsterdam_refill_after_a_spill_costs_its_execution_charge([Values] bool streaming)
    {
        // The slot's charge spills into the gas left, so clearing it leaves more gas than the clearing SSTORE began with.
        byte[] code = [.. StoreToFreshSlotCode, .. Prepare.EvmCode.PushData(0).PushData(1).Op(Instruction.SSTORE).Done];

        ParityLikeTxTrace buffered = TraceAmsterdam(code, 0);
        ParityVmOperationTrace refill = buffered.VmTrace!.Operations![^1]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refill.StateGasCost, Is.EqualTo(-GasCostOf.SSetState));
            Assert.That(refill.Cost, Is.LessThan((ulong)GasCostOf.SSetState));
            Assert.That(buffered.Action!.Result!.StateGasUsed, Is.Zero);
            Assert.That(buffered.Action.Result!.GasUsed, Is.EqualTo(SumOfCosts(buffered.VmTrace)));
            if (streaming)
            {
                // Storage ends as it began, so a second run sees the same fresh slot.
                string expected = new EthereumJsonSerializer().Serialize(buffered.VmTrace);
                string streamed = StreamAmsterdamVmTrace(code, 0);
                using JsonDocument streamedJson = JsonDocument.Parse(streamed);
                using JsonDocument expectedJson = JsonDocument.Parse(expected);
                Assert.That(JsonElement.DeepEquals(streamedJson.RootElement, expectedJson.RootElement), $"streamed {streamed}, buffered {expected}");
            }
        }
    }

    [Test]
    public void Amsterdam_child_refilling_state_gas_its_parent_paid_reports_a_net_refill()
    {
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Prepare.EvmCode.PushData(0).PushData(1).Op(Instruction.SSTORE).Done, SpecProvider.GenesisSpec);
        // The delegated child clears, in its caller's storage, the slot its caller set.
        byte[] code = [.. StoreToFreshSlotCode, .. Prepare.EvmCode.DelegateCall(TestItem.AddressC, 100_000).Op(Instruction.STOP).Done];

        ParityLikeTxTrace trace = TraceAmsterdam(code, AmsterdamReservoir);

        ParityTraceAction child = trace.Action!.Subtraces.Single();
        ParityVmTrace childVmTrace = trace.VmTrace!.Operations!.Single(static op => op!.Sub is not null)!.Sub!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(child.Result!.StateGasUsed, Is.EqualTo(-GasCostOf.SSetState));
            Assert.That(child.Result!.GasUsed, Is.EqualTo(SumOfCosts(childVmTrace)));
            Assert.That(trace.Action.Result!.StateGasUsed, Is.Zero);
            Assert.That(new EthereumJsonSerializer().Serialize(child.Result), Does.Contain($"\"stateGasUsed\":\"-0x{GasCostOf.SSetState:x}\""));
        }
    }

    /// <remarks>
    /// A value call its balance check rejects refunds the NEW_ACCOUNT charge it made, so it charges no state gas. The
    /// stream writes the state gas of an operation that enters a frame only once the frame returns.
    /// </remarks>
    [TestCase(Instruction.CALL, false, GasCostOf.NewAccountState)]
    [TestCase(Instruction.CALL, true, 0L)]
    [TestCase(Instruction.CREATE, false, GasCostOf.CreateState)]
    public void Amsterdam_operation_entering_a_frame_reports_its_net_state_gas(Instruction opcode, bool rejected, long stateGasCost)
    {
        byte[] code = (opcode == Instruction.CREATE
                ? Prepare.EvmCode.Create(Prepare.EvmCode.Op(Instruction.STOP).Done, 0)
                : Prepare.EvmCode.CallWithValue(TestItem.AddressF, 100_000, rejected ? UInt256.MaxValue : 1))
            .Op(Instruction.STOP)
            .Done;

        ParityVmOperationTrace buffered = TraceAmsterdam(code, AmsterdamReservoir).VmTrace!.Operations![^2]!;
        // The call created its target, which the second run must find empty again.
        TearDown();
        Setup();
        using JsonDocument streamed = JsonDocument.Parse(StreamAmsterdamVmTrace(code, AmsterdamReservoir));
        JsonElement ops = streamed.RootElement.GetProperty("ops");
        JsonElement streamedOperation = ops[ops.GetArrayLength() - 2];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(buffered.StateGasCost, Is.EqualTo(stateGasCost), "buffered");
            Assert.That(streamedOperation.TryGetProperty("stateGasCost", out JsonElement streamedCost) ? streamedCost.GetInt64() : 0, Is.EqualTo(stateGasCost), "streamed");
        }
    }

    /// <remarks>
    /// The NEW_ACCOUNT charge spills into the execution gas when the reservoir is empty, and is refunded only after the
    /// operation's trace ends.
    /// </remarks>
    [Test]
    public void Amsterdam_rejected_call_leaves_its_refunded_state_gas_out_of_its_cost(
        [Values(0UL, 50_000UL, AmsterdamReservoir)] ulong reservoir, [Values] bool streaming)
    {
        const ulong forwardedGas = 100_000;
        byte[] code = Prepare.EvmCode.CallWithValue(TestItem.AddressF, (long)forwardedGas, UInt256.MaxValue).Op(Instruction.STOP).Done;

        ulong cost;
        if (streaming)
        {
            using JsonDocument streamed = JsonDocument.Parse(StreamAmsterdamVmTrace(code, reservoir));
            cost = streamed.RootElement.GetProperty("ops").EnumerateArray().Single(static op => op.GetProperty("op").GetString() == "CALL").GetProperty("cost").GetUInt64();
        }
        else
        {
            cost = TraceAmsterdam(code, reservoir).VmTrace!.Operations![^2]!.Cost;
        }

        Assert.That(cost, Is.EqualTo(forwardedGas + Eip8038Constants.ColdAccountAccess + Eip8038Constants.CallValue));
    }

    [Test]
    public void Amsterdam_nested_creation_collision_reports_the_reservoir_it_is_entered_with()
    {
        byte[] deployedCode = new byte[3];
        byte[] initCode = Prepare.EvmCode.ForInitOf(deployedCode).Done;
        byte[] salt = [1];
        byte[] code = Prepare.EvmCode.Create2(initCode, salt, 0).Op(Instruction.POP).Create2(initCode, salt, 0).Op(Instruction.STOP).Done;

        ParityTraceAction collision = TraceAmsterdam(code, AmsterdamReservoir).Action!.Subtraces[1];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(collision.Error, Is.EqualTo("Contract address collision"));
            Assert.That(collision.StateGasReservoir,
                Is.EqualTo(AmsterdamReservoir - (ulong)(GasCostOf.CreateState + GasCostOf.CodeDepositState * deployedCode.Length)));
        }
    }

    [Test]
    public void Amsterdam_top_level_creation_collision_reports_the_budgets_after_intrinsic_gas()
    {
        const ulong reservoir = 100_000;
        IReleaseSpec spec = SpecProvider.GetSpec(MainnetSpecProvider.AmsterdamActivation);
        TestState.CreateAccount(ContractAddress.From(Sender, TestState.GetNonce(Sender)), 0, 1);
        TestState.Commit(spec);
        (_, Transaction tx) = PrepareInitTx(MainnetSpecProvider.AmsterdamActivation, Eip7825Constants.DefaultTxGasLimitCap + reservoir, [0x00]);
        Block block = BuildBlock(MainnetSpecProvider.AmsterdamActivation, SenderRecipientAndMiner.Default, null, 2 * Eip7825Constants.DefaultTxGasLimitCap);
        ParityLikeTxTracer tracer = new(block, tx, ParityTraceTypes.Trace);

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);

        ParityTraceAction action = tracer.BuildResult().Action!;
        ulong intrinsicGas = IntrinsicGasCalculator.Calculate(tx, spec, block.GasLimit).Standard;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(action.Error, Is.EqualTo("Contract address collision"));
            Assert.That(action.StateGasReservoir, Is.EqualTo(reservoir));
            Assert.That(action.Gas, Is.EqualTo(Eip7825Constants.DefaultTxGasLimitCap - intrinsicGas));
        }
    }

    [Test]
    public void Amsterdam_call_to_an_account_without_code_reports_zero_state_gas()
    {
        (Block block, Transaction tx) = PrepareAmsterdamTx([], 0);
        ParityLikeTxTracer tracer = new(block, tx, ParityTraceTypes.Trace);
        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);

        ParityTraceAction action = tracer.BuildResult().Action!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(action.StateGasReservoir, Is.Zero);
            Assert.That(action.Result!.StateGasUsed, Is.Zero);
            Assert.That(action.Result!.GasUsed, Is.Zero);
        }
    }

    [Test]
    public void State_gas_members_are_absent_before_Amsterdam([Values] bool hasCode)
    {
        // A recipient without code takes the plain value-transfer path, which runs no frame.
        (ParityLikeTxTrace trace, _, _) = ExecuteAndTraceParityCall(MainnetSpecProvider.OsakaActivation, 100_000, hasCode ? StoreToFreshSlotCode : []);

        string json = new EthereumJsonSerializer().Serialize(trace);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Action!.StateGasReservoir, Is.Null);
            Assert.That(trace.Action.Result!.StateGasUsed, Is.Null);
            Assert.That((trace.VmTrace?.Operations ?? []).Select(static op => op!.StateGasCost), Is.All.Zero);
            Assert.That(json, Does.Not.Contain("stateGas").And.Not.Contain("stateUsed"));
        }
    }

    [Test]
    public void Streamed_vm_trace_writes_the_state_gas_of_its_operations()
    {
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, StoreToFreshSlotCode, SpecProvider.GenesisSpec);
        // The second SSTORE follows a child frame, and spills what is left of the reservoir after the first two.
        byte[] code = Prepare.EvmCode.Call(TestItem.AddressC, 200_000).PushData(1).PushData(2).Op(Instruction.SSTORE)
            .PushData(1).PushData(3).Op(Instruction.SSTORE).Done;
        const ulong reservoir = 2 * GasCostOf.SSetState + 1_000;

        using JsonDocument streamed = JsonDocument.Parse(StreamAmsterdamVmTrace(code, reservoir));

        JsonElement[] ops = [.. streamed.RootElement.GetProperty("ops").EnumerateArray()];
        JsonElement[] stores = [.. ops.Where(static op => op.GetProperty("op").GetString() == "SSTORE")];
        JsonElement call = ops.Single(static op => op.GetProperty("op").GetString() == "CALL");
        JsonElement childStore = call.GetProperty("sub").GetProperty("ops").EnumerateArray().Last();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(childStore.GetProperty("stateGasCost").GetInt64(), Is.EqualTo(GasCostOf.SSetState));
            Assert.That(childStore.GetProperty("ex").GetProperty("stateUsed").GetUInt64(), Is.EqualTo(reservoir - GasCostOf.SSetState));
            Assert.That(call.TryGetProperty("stateGasCost", out _), Is.False);
            Assert.That(call.GetProperty("ex").GetProperty("stateUsed").GetUInt64(), Is.EqualTo(reservoir - GasCostOf.SSetState));
            Assert.That(stores[0].GetProperty("ex").GetProperty("stateUsed").GetUInt64(), Is.EqualTo(1_000UL));
            // A spilled charge leaves the reservoir empty and stays out of the execution cost.
            Assert.That(stores[1].GetProperty("stateGasCost").GetInt64(), Is.EqualTo(GasCostOf.SSetState));
            Assert.That(stores[1].GetProperty("ex").TryGetProperty("stateUsed", out _), Is.False);
            Assert.That(stores[1].GetProperty("cost").GetUInt64(), Is.EqualTo(stores[0].GetProperty("cost").GetUInt64()));
        }
    }

    [TestCase(0L, "0x0")]
    [TestCase(97920L, "0x17e80")]
    [TestCase(-97920L, "-0x17e80")]
    [TestCase(long.MinValue, "-0x8000000000000000")]
    public void Result_state_gas_used_is_a_signed_quantity(long stateGasUsed, string quantity)
    {
        EthereumJsonSerializer serializer = new();
        ParityTraceResult result = new() { GasUsed = 1, StateGasUsed = stateGasUsed, Output = [] };

        string json = serializer.Serialize(result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Is.EqualTo($$"""{"gasUsed":"0x1","stateGasUsed":"{{quantity}}","output":"0x"}"""));
            Assert.That(serializer.Deserialize<ParityTraceResult>(json)!.StateGasUsed, Is.EqualTo(stateGasUsed));
        }
    }

    [TestCase("0x8000000000000000")]
    [TestCase("-0x8000000000000001")]
    [TestCase("-0xffffffffffffffff")]
    [TestCase("1")]
    public void Result_state_gas_used_out_of_range_is_rejected(string quantity) =>
        Assert.That(() => new EthereumJsonSerializer().Deserialize<ParityTraceResult>($"{{\"gasUsed\":\"0x1\",\"stateGasUsed\":\"{quantity}\"}}"),
            Throws.InstanceOf<JsonException>());

    [Test]
    public void Stored_state_gas_members_round_trip()
    {
        EthereumJsonSerializer serializer = new();
        ParityTraceAction action = new() { CallType = "call", Gas = 2, StateGasReservoir = 3 };
        ParityVmOperationTrace operation = new() { Cost = 4, StateGasCost = -5, StateUsed = 6, Push = [] };

        ParityTraceAction readAction = serializer.Deserialize<ParityTraceAction>(serializer.Serialize(action))!;
        ParityVmOperationTrace readOperation = serializer.Deserialize<ParityVmOperationTrace>(serializer.Serialize(operation))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(readAction.StateGasReservoir, Is.EqualTo(3UL));
            Assert.That(readOperation.StateGasCost, Is.EqualTo(-5L));
            Assert.That(readOperation.StateUsed, Is.EqualTo(6UL));
        }
    }

    private static ulong SumOfCosts(ParityVmTrace vmTrace) => vmTrace.Operations!.Aggregate(0UL, static (sum, op) => sum + op!.Cost);

    /// <param name="reservoir">The state gas the transaction carries above the EIP-7825 cap, which fills its reservoir.</param>
    private (Block Block, Transaction Tx) PrepareAmsterdamTx(byte[] code, ulong reservoir)
    {
        ulong gasLimit = reservoir == 0 ? 1_000_000 : Eip7825Constants.DefaultTxGasLimitCap + reservoir;
        (_, Transaction tx) = PrepareTx(MainnetSpecProvider.AmsterdamActivation, gasLimit, code);
        Block block = BuildBlock(MainnetSpecProvider.AmsterdamActivation, SenderRecipientAndMiner.Default, null, 2 * Eip7825Constants.DefaultTxGasLimitCap);
        return (block, tx);
    }

    private ParityLikeTxTrace TraceAmsterdam(byte[] code, ulong reservoir)
    {
        (Block block, Transaction tx) = PrepareAmsterdamTx(code, reservoir);
        ParityLikeTxTracer tracer = new(block, tx, ParityTraceTypes.Trace | ParityTraceTypes.VmTrace);
        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        return tracer.BuildResult();
    }

    private string StreamAmsterdamVmTrace(byte[] code, ulong reservoir)
    {
        (Block block, Transaction tx) = PrepareAmsterdamTx(code, reservoir);
        ArrayBufferWriter<byte> sink = new();
        using (Utf8JsonWriter writer = new(sink, new JsonWriterOptions { SkipValidation = true }))
        {
            StreamingParityLikeTxTracer tracer = new(
                block, tx, ParityTraceTypes.Trace | ParityTraceTypes.VmTrace,
                writer, pipeWriter: null, CancellationToken.None, fillVmTraceSlot: true);
            try
            {
                _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
                tracer.BuildResult();
            }
            finally
            {
                tracer.ReleaseResources();
            }
        }

        return System.Text.Encoding.UTF8.GetString(sink.WrittenSpan);
    }
}
