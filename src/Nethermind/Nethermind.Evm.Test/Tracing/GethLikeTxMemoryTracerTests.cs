// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Serialization.Json;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test.Tracing;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public class GethLikeTxMemoryTracerTests : GethLikeTracerTestsBase
{
    /// <summary>Mainnet with EIP-8565 on at Bogota, so the draft VOUCH opcode can be traced.</summary>
    private static readonly OverridableReleaseSpec BogotaWithVouch = new(Bogota.Instance) { IsEip8565Enabled = true };

    protected override ISpecProvider SpecProvider { get; } = new OverridableSpecProvider(MainnetSpecProvider.Instance,
        static spec => spec == Bogota.Instance ? BogotaWithVouch : spec);

    [Test]
    public void Serialized_trace_reflects_entry_mutations([Values(0, 1)] long limit)
    {
        byte[] code = Prepare.EvmCode.PushData("0x1").Op(Instruction.STOP).Done;
        using GethLikeTxTrace trace = ExecuteAndTrace(GethTraceOptions.Default with { Limit = limit }, code);
        EthereumJsonSerializer serializer = new();
        using JsonDocument original = JsonDocument.Parse(serializer.Serialize(trace));
        Assert.That(original.RootElement.GetProperty("structLogs").GetArrayLength(), Is.EqualTo(limit == 0 ? 2 : 1));

        GethTxTraceEntry entry = trace.Entries[0];
        entry.ProgramCounter = 123;
        trace.Entries.Clear();
        trace.Entries.Add(entry);
        trace.Entries.Add(new GethTxTraceEntry { Opcode = "ADDED" });

        using JsonDocument modified = JsonDocument.Parse(serializer.Serialize(trace));
        JsonElement entries = modified.RootElement.GetProperty("structLogs");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries.GetArrayLength(), Is.EqualTo(2));
            Assert.That(entries[0].GetProperty("pc").GetInt64(), Is.EqualTo(123));
            Assert.That(entries[1].GetProperty("op").GetString(), Is.EqualTo("ADDED"));
        }
    }

    [Test]
    public void Can_trace_gas_halt_with_stop()
    {
        byte[] code = Prepare.EvmCode
            .PushData("0x1")
            .PushData("0x2")
            .Op(Instruction.ADD)
            .Op(Instruction.STOP)
            .Done;

        int[] gasCosts = new int[] { 3, 3, 3, 0 };

        GethLikeTxTrace trace = ExecuteAndTrace(code);

        int gasTotal = 0;
        for (int i = 0; i < gasCosts.Length; i++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trace.Entries[i].Gas, Is.EqualTo(79000 - gasTotal), $"gas[{i}]");
                Assert.That(trace.Entries[i].GasCost, Is.EqualTo(gasCosts[i]), $"gasCost[{i}]");
            }
            gasTotal += gasCosts[i];
        }
    }

    [Test]
    public void Can_trace_gas_halt_with_return()
    {
        byte[] code = Prepare.EvmCode
            .PushData("0x1")
            .PushData("0x2")
            .Op(Instruction.ADD)
            .Op(Instruction.RETURN)
            .Done;

        int[] gasCosts = new int[] { 3, 3, 3, 0 };

        GethLikeTxTrace trace = ExecuteAndTrace(code);

        int gasTotal = 0;
        for (int i = 0; i < gasCosts.Length; i++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trace.Entries[i].Gas, Is.EqualTo(79000 - gasTotal), $"gas[{i}]");
                Assert.That(trace.Entries[i].GasCost, Is.EqualTo(gasCosts[i]), $"gasCost[{i}]");
            }
            gasTotal += gasCosts[i];
        }
    }

    [Test]
    public void Unpaid_memory_expansion_cost_reaches_a_tracer_behind_wrappers([Values] bool wrapped)
    {
        const int offset = 0x100000;
        byte[] code = Prepare.EvmCode
            .PushData("0x1")
            .PushData(offset)
            .Op(Instruction.MSTORE)
            .Done;

        // The EIP-3155 file tracer reports the cost the opcode could not pay.
        const ulong words = offset / EvmStack.WordSize + 1;
        Assert.That(TraceLastFileStep(Activation, 100000UL, code, wrapped).GasCost,
            Is.EqualTo(GasCostOf.VeryLow + GasCostOf.Memory * words + words * words / 512));
    }

    /// <remarks>
    /// As in Geth, the struct logger reports a failing step's cost as zero; the EIP-3155 file tracer keeps the cost the
    /// step could not pay.
    /// </remarks>
    [TestCaseSource(nameof(OutOfGasOperations))]
    public void Out_of_gas_operation_reports_zero_cost_and_file_tracer_its_full_cost(byte[] code, ulong gasAfterIntrinsic, ulong expectedGasCost)
    {
        using GethLikeTxTrace trace = ExecuteAndTrace(GasCostOf.Transaction + gasAfterIntrinsic, code);
        (string? fileError, ulong fileGasCost) = TraceLastFileStep(Activation, GasCostOf.Transaction + gasAfterIntrinsic, code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Entries[^1].Error, Is.EqualTo("out of gas"));
            Assert.That(trace.Entries[^1].GasCost, Is.Zero);
            Assert.That(trace.Entries[^1].StateGasCost, Is.Zero);
            Assert.That(fileError, Is.EqualTo("out of gas"), "file error");
            Assert.That(fileGasCost, Is.EqualTo(expectedGasCost), "file gas cost");
        }
    }

    /// <summary>Returns the error and gas cost of the last step the EIP-3155 file tracer writes.</summary>
    private (string? Error, ulong GasCost) TraceLastFileStep(ForkActivation activation, ulong gasLimit, byte[] code, bool wrapped = false)
    {
        (Block block, Transaction transaction) = PrepareTx(activation, gasLimit, code);
        string? error = null;
        ulong gasCost = 0;
        GethLikeTxFileTracer tracer = new(entry => (error, gasCost) = (entry.Error, entry.GasCost), GethTraceOptions.Default);
        using ITxTracer executionTracer = wrapped
            ? new CancellationTxTracer(new CompositeTxTracer(NullTxTracer.Instance, tracer))
            : tracer;

        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), executionTracer);
        using GethLikeTxTrace trace = tracer.BuildResult();
        return (error, gasCost);
    }

    /// <remarks>
    /// Geth only prices the execution dimension of an EIP-8037 cost, so the state charge a step could not pay never
    /// shows up in the file tracer's <c>gasCost</c>; the struct logger reports zero.
    /// </remarks>
    [TestCaseSource(nameof(AmsterdamOutOfGasOperations))]
    public void Out_of_gas_operation_reports_its_execution_cost_on_Amsterdam(byte[] code, ulong gasAfterIntrinsic, ulong expectedGasCost)
    {
        ForkActivation activation = MainnetSpecProvider.AmsterdamActivation;
        (_, Transaction sizing) = PrepareTx(activation, 0, code);
        ulong intrinsicGas = IntrinsicGasCalculator.Calculate(sizing, SpecProvider.GetSpec(activation)).MinimalGas;
        (Block block, Transaction transaction) = PrepareTx(activation, intrinsicGas + gasAfterIntrinsic, code);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);

        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        (string? fileError, ulong fileGasCost) = TraceLastFileStep(activation, intrinsicGas + gasAfterIntrinsic, code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Entries[^1].Error, Is.EqualTo("out of gas"));
            Assert.That(trace.Entries[^1].GasCost, Is.Zero);
            Assert.That(trace.Entries[^1].StateGasCost, Is.Zero);
            Assert.That(fileError, Is.EqualTo("out of gas"), "file error");
            Assert.That(fileGasCost, Is.EqualTo(expectedGasCost), "file gas cost");
        }
    }

    /// <remarks>
    /// The SSTORE that restores the slot gives back the state gas that the first SSTORE took from the gas left, so
    /// the gas left can grow across it.
    /// </remarks>
    [Test]
    public void Sstore_that_refills_state_gas_reports_its_execution_cost_on_Amsterdam([Values] bool reservoirFunded)
    {
        (Block block, Transaction transaction) = PrepareSetClearSetSlotTx(reservoirFunded);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);

        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        GethTxTraceEntry restore = trace.Entries.Where(static e => e.Opcode == "SSTORE").ElementAt(1);
        Assert.That(restore.GasCost, Is.EqualTo(Eip8038Constants.WarmAccess));
    }

    [Test]
    public void Step_reports_the_state_gas_reservoir_before_the_operation_on_Amsterdam()
    {
        (Block block, Transaction transaction) = PrepareSetClearSetSlotTx(reservoirFunded: true);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);

        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        GethTxTraceEntry[] entries = [.. trace.Entries];
        int[] sstores = [.. Enumerable.Range(0, entries.Length).Where(i => entries[i].Opcode == "SSTORE")];
        ulong funded = (ulong)GasCostOf.SSetState - 20;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sstores.Select(i => entries[i].StateGasCost),
                Is.EqualTo(new[] { GasCostOf.SSetState, -GasCostOf.SSetState, GasCostOf.SSetState }));
            Assert.That(sstores.Select(i => entries[i].StateGasReservoir), Is.EqualTo(new[] { funded, 0UL, funded }));
            Assert.That(entries[sstores[0] + 1].StateGasReservoir, Is.Zero);
            Assert.That(entries[sstores[1] + 1].StateGasReservoir, Is.EqualTo(funded));
        }
    }

    [Test]
    public void Step_omits_state_gas_fields_before_Amsterdam()
    {
        byte[] code = Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done;
        (Block block, Transaction transaction) = PrepareTx(MainnetSpecProvider.CancunActivation, Eip7825Constants.DefaultTxGasLimitCap + 100_000, code,
            blockGasLimit: 2 * Eip7825Constants.DefaultTxGasLimitCap);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);

        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Failed, Is.False);
            Assert.That(trace.Entries.Select(static e => e.StateGasCost), Is.All.Zero);
            Assert.That(trace.Entries.Select(static e => e.StateGasReservoir), Is.All.Zero);
            Assert.That(trace.Eip8037Gas, Is.Null);
        }
    }

    [Test]
    public void Step_that_halts_drops_its_state_gas_cost()
    {
        GethLikeTxMemoryTracer tracer = new(Build.A.Transaction.TestObject, GethTraceOptions.Default);
        using ExecutionEnvironment environment = ExecutionEnvironment.Rent(
            null!, Address.Zero, Address.Zero, null, callDepth: 0, value: UInt256.Zero, inputData: default);
        tracer.StartOperation(0, Instruction.SSTORE, 100, in environment);
        tracer.ReportOperationStateGasReservoir(7);
        tracer.ReportOperationStateGasCost(GasCostOf.SSetState);
        tracer.ReportOperationError(EvmExceptionType.OutOfGas);

        using GethLikeTxTrace trace = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Entries[0].StateGasCost, Is.Zero);
            Assert.That(trace.Entries[0].StateGasReservoir, Is.EqualTo(7UL));
        }
    }

    [Test]
    public void Result_reports_gas_dimensions_on_Amsterdam([Values] bool isEip8037Enabled, [Values] bool failed)
    {
        byte[] code = failed
            ? Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.INVALID).Done
            : Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done;
        (Block block, Transaction transaction) = PrepareTx(MainnetSpecProvider.AmsterdamActivation, 1_000_000, code);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default, isEip8037Enabled: isEip8037Enabled);

        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        string json = new EthereumJsonSerializer().Serialize(trace);
        if (!isEip8037Enabled)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trace.Eip8037Gas, Is.Null);
                Assert.That(json, Does.Not.Contain("regularGasUsed").And.Not.Contain("stateGasUsed").And.Not.Contain("gasRefund"));
            }
            return;
        }

        TwoDimensionalGas gas = trace.Eip8037Gas!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Failed, Is.EqualTo(failed));
            Assert.That(gas.StateGasUsed, Is.EqualTo(failed ? 0UL : (ulong)GasCostOf.SSetState));
            Assert.That(gas.RegularGasUsed, Is.EqualTo(failed ? 1_000_000UL : trace.Gas - (ulong)GasCostOf.SSetState));
            Assert.That(gas.GasRefund, Is.Zero);
            Assert.That(json, Does.Contain($"\"gas\":{trace.Gas},\"regularGasUsed\":{gas.RegularGasUsed},\"stateGasUsed\":{gas.StateGasUsed},\"gasRefund\":0,"));
            Assert.That(new EthereumJsonSerializer().Deserialize<GethLikeTxTrace>(json)!.Eip8037Gas, Is.EqualTo(gas));
        }
    }

    private static TestCaseData[] AmsterdamOutOfGasOperations()
    {
        byte[] sstore = Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Done;
        byte[] create = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).Op(Instruction.CREATE).Done;
        byte[] create2 = Prepare.EvmCode.PushData(0).PushData(32).PushData(0).PushData(0).Op(Instruction.CREATE2).Done;
        return
        [
            new TestCaseData(sstore, 3000UL, Eip8038Constants.ColdStorageAccess + Eip8038Constants.StorageWrite).SetArgDisplayNames("SSTORE execution"),
            new TestCaseData(sstore, 14000UL, Eip8038Constants.ColdStorageAccess + Eip8038Constants.StorageWrite).SetArgDisplayNames("SSTORE state"),
            new TestCaseData(create, 1000UL, Eip8038Constants.CreateAccess).SetArgDisplayNames("CREATE execution"),
            new TestCaseData(create, 20000UL, Eip8038Constants.CreateAccess).SetArgDisplayNames("CREATE state"),
            new TestCaseData(create2, 1000UL, Eip8038Constants.CreateAccess).SetArgDisplayNames("CREATE2 execution"),
            new TestCaseData(create2, 12013UL, Eip8038Constants.CreateAccess + GasCostOf.InitCodeWord + GasCostOf.Sha3Word + GasCostOf.Memory).SetArgDisplayNames("CREATE2 dynamic"),
        ];
    }

    /// <remarks>
    /// As in Geth, a step's <c>gasCost</c> is its execution charge; the state gas it spills into, or refills, the
    /// remaining gas shows only in <c>gas</c>.
    /// </remarks>
    [TestCaseSource(nameof(AmsterdamStateGasOperations))]
    public void Operation_reports_its_execution_cost_on_Amsterdam(byte[] code, string opcode, ulong expectedGasCost, long? expectedRefund, long expectedStateGasCost)
    {
        (Block block, Transaction transaction) = PrepareTx(MainnetSpecProvider.AmsterdamActivation, 1_000_000, code);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);

        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        GethTxTraceEntry entry = trace.Entries.Last(e => e.Opcode == opcode && e.Depth == 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Failed, Is.False);
            Assert.That(entry.Error, Is.Null);
            Assert.That(entry.GasCost, Is.EqualTo(expectedGasCost));
            Assert.That(entry.Refund, Is.EqualTo(expectedRefund));
            Assert.That(entry.StateGasCost, Is.EqualTo(expectedStateGasCost));
        }
    }

    /// <summary>Restores a slot to its original value: the refund counter is zero when the restoring SSTORE starts.</summary>
    internal static byte[] RestoredSlotCode =>
        Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).PushData(0).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done;

    [Test]
    public void Restoring_sstore_shows_its_refund_on_the_next_step_on_Amsterdam()
    {
        (Block block, Transaction transaction) = PrepareTx(MainnetSpecProvider.AmsterdamActivation, 1_000_000, RestoredSlotCode);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);

        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        GethTxTraceEntry[] entries = [.. trace.Entries];
        int restore = Array.FindLastIndex(entries, e => e.Opcode == "SSTORE");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries[restore].GasCost, Is.EqualTo(GasCostOf.WarmStateRead));
            Assert.That(entries[restore].Refund, Is.Null);
            Assert.That(entries[restore + 1].Opcode, Is.EqualTo("STOP"));
            Assert.That(entries[restore + 1].Refund, Is.EqualTo((long)Eip8038Constants.StorageWrite));
        }
    }

    internal static TestCaseData[] AmsterdamStateGasOperations()
    {
        Address newAccount = new("0x1000000000000000000000000000000000000001");
        return
        [
            new TestCaseData(Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done, "SSTORE",
                Eip8038Constants.ColdStorageAccess + Eip8038Constants.StorageWrite, null, GasCostOf.SSetState).SetArgDisplayNames("SSTORE new slot"),
            new TestCaseData(RestoredSlotCode, "SSTORE", GasCostOf.WarmStateRead, null, -GasCostOf.SSetState).SetArgDisplayNames("SSTORE restored slot"),
            new TestCaseData(Prepare.EvmCode.PushData(0).PushData(0).PushData(0).Op(Instruction.CREATE).Op(Instruction.STOP).Done, "CREATE",
                Eip8038Constants.CreateAccess, null, GasCostOf.CreateState).SetArgDisplayNames("CREATE new account"),
            new TestCaseData(Prepare.EvmCode.PushData(0).PushData(32).PushData(0).PushData(0).Op(Instruction.CREATE2).Op(Instruction.STOP).Done, "CREATE2",
                Eip8038Constants.CreateAccess + GasCostOf.InitCodeWord + GasCostOf.Sha3Word + GasCostOf.Memory, null, GasCostOf.CreateState).SetArgDisplayNames("CREATE2 new account"),
            new TestCaseData(Prepare.EvmCode.CallWithValue(newAccount, 0, 1).Op(Instruction.STOP).Done, "CALL",
                Eip8038Constants.ColdAccountAccess + Eip8038Constants.CallValue, null, GasCostOf.NewAccountState).SetArgDisplayNames("CALL value to new account"),
            // The balance check rejects the call and refills the charge, which the step still reports.
            new TestCaseData(Prepare.EvmCode.CallWithValue(newAccount, 0, UInt256.MaxValue).Op(Instruction.STOP).Done, "CALL",
                Eip8038Constants.ColdAccountAccess + Eip8038Constants.CallValue, null, GasCostOf.NewAccountState).SetArgDisplayNames("CALL above balance to new account"),
            new TestCaseData(Prepare.EvmCode.PushData(newAccount).Op(Instruction.SELFDESTRUCT).Done, "SELFDESTRUCT",
                GasCostOf.SelfDestructEip150 + Eip8038Constants.ColdAccountAccess + Eip8038Constants.AccountWrite, null, GasCostOf.NewAccountState).SetArgDisplayNames("SELFDESTRUCT to new account"),
        ];
    }

    internal static TestCaseData[] OutOfGasOperations() =>
    [
        new TestCaseData(Prepare.EvmCode.PushData(1).Done, 2UL, GasCostOf.VeryLow).SetArgDisplayNames("PUSH1"),
        new TestCaseData(Prepare.EvmCode.PushData(2).PushData(2).Op(Instruction.EXP).Done, 11UL, GasCostOf.Exp + GasCostOf.ExpByteEip160).SetArgDisplayNames("EXP base"),
        new TestCaseData(Prepare.EvmCode.PushData(2).PushData(2).Op(Instruction.EXP).Done, 30UL, GasCostOf.Exp + GasCostOf.ExpByteEip160).SetArgDisplayNames("EXP"),
        // The exponent is longer than the base, so the reported cost must come from the exponent's slot.
        new TestCaseData(Prepare.EvmCode.PushData(256).PushData(2).Op(Instruction.EXP).Done, 11UL, GasCostOf.Exp + 2 * GasCostOf.ExpByteEip160).SetArgDisplayNames("EXP base, two-byte exponent"),
        new TestCaseData(Prepare.EvmCode.PushData(256).PushData(2).Op(Instruction.EXP).Done, 30UL, GasCostOf.Exp + 2 * GasCostOf.ExpByteEip160).SetArgDisplayNames("EXP, two-byte exponent"),
        // Nine bytes reach the exponent's second limb; PUSH9 and PUSH1 leave 5 gas, so the fixed charge fails.
        new TestCaseData(Prepare.EvmCode.PushData(UInt256.One << 64).PushData(2).Op(Instruction.EXP).Done, 11UL, GasCostOf.Exp + 9 * GasCostOf.ExpByteEip160).SetArgDisplayNames("EXP base, nine-byte exponent"),
        new TestCaseData(Prepare.EvmCode.PushData(32).PushData(0).Op(Instruction.KECCAK256).Done, 20UL, GasCostOf.Sha3).SetArgDisplayNames("KECCAK256 base"),
        new TestCaseData(Prepare.EvmCode.PushData(32).PushData(0).Op(Instruction.KECCAK256).Done, 40UL, GasCostOf.Sha3 + GasCostOf.Sha3Word + GasCostOf.Memory).SetArgDisplayNames("KECCAK256"),
        new TestCaseData(Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(0).Op(Instruction.LOG3).Done, 100UL, GasCostOf.Log + 3 * GasCostOf.LogTopic).SetArgDisplayNames("LOG3"),
        new TestCaseData(Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Done, 3000UL, GasCostOf.SSet).SetArgDisplayNames("SSTORE"),
        new TestCaseData(Prepare.EvmCode.PushData(0).PushData(0).PushData(0).Op(Instruction.CREATE).Done, 1000UL, GasCostOf.Create).SetArgDisplayNames("CREATE"),
        new TestCaseData(Prepare.EvmCode.PushData(32).PushData(0).PushData(0).Op(Instruction.CREATE).Done, 32010UL, GasCostOf.Create + GasCostOf.Memory).SetArgDisplayNames("CREATE dynamic"),
        new TestCaseData(Prepare.EvmCode.PushData(1).PushData(1).Op(Instruction.SIGNEXTEND).Done, 10UL, GasCostOf.Low).SetArgDisplayNames("SIGNEXTEND"),
        new TestCaseData(Prepare.EvmCode.PushData(0).Op(Instruction.BLOCKHASH).Done, 22UL, GasCostOf.BlockHash).SetArgDisplayNames("BLOCKHASH"),
        new TestCaseData(Prepare.EvmCode.PushData(1).PushData(0).PushData(0).PushData(TestItem.AddressC).Op(Instruction.EXTCODECOPY).Done, 715UL,
            GasCostOf.ExtCodeEip150 + GasCostOf.Memory + GasCostOf.Memory).SetArgDisplayNames("EXTCODECOPY"),
        // Before Berlin, Geth prices the 5000 in its gas function, with the new-account charge for an empty beneficiary.
        new TestCaseData(Prepare.EvmCode.PushData(0).Op(Instruction.SELFDESTRUCT).Done, 4000UL, GasCostOf.SelfDestructEip150 + GasCostOf.NewAccount).SetArgDisplayNames("SELFDESTRUCT"),
    ];

    [Test]
    public void AccessGasDiagnostics_WhenOperationRepeats_PreservesColdAndWarmCosts(
        [Values(Instruction.SLOAD, Instruction.BALANCE, Instruction.EXTCODESIZE, Instruction.EXTCODEHASH)] Instruction opcode,
        [Values] bool wrapped)
    {
        UInt256 argument = opcode == Instruction.SLOAD ? UInt256.One : new UInt256(TestItem.AddressC.Bytes, isBigEndian: true);
        byte[] code = Prepare.EvmCode
            .PushData(argument).Op(opcode).Op(Instruction.POP)
            .PushData(argument).Op(opcode).Op(Instruction.STOP)
            .Done;
        (Block block, Transaction transaction) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000UL, code);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);
        using ITxTracer executionTracer = wrapped
            ? new CancellationTxTracer(new CompositeTxTracer(new TestAllTracerWithOutput(), tracer))
            : tracer;

        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), executionTracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        ulong coldCost = opcode == Instruction.SLOAD ? GasCostOf.ColdSLoad : GasCostOf.ColdAccountAccess;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Failed, Is.False, "tracing diagnostics must preserve successful execution");
            Assert.That(trace.Entries.Where(entry => entry.Opcode == opcode.ToString()).Select(entry => entry.GasCost),
                Is.EqualTo(new[] { coldCost, GasCostOf.WarmStateRead }), "the tracer must receive cold and warm access costs");
        }
    }

    /// <remarks>As in Geth, the stack is checked before the constant gas, so the underflow outranks running out of gas.</remarks>
    [Test]
    public void Can_trace_stack_underflow_failure([ValueSource(nameof(StackUnderflowGasAfterIntrinsic))] ulong gasAfterIntrinsic)
    {
        using GethLikeTxTrace trace = ExecuteAndTrace(GasCostOf.Transaction + gasAfterIntrinsic, Prepare.EvmCode.Op(Instruction.ADD).Done);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Failed, Is.EqualTo(true));
            Assert.That(trace.Entries[0].Error, Is.EqualTo("stack underflow (0 <=> 2)"));
            Assert.That(trace.Entries[0].GasCost, Is.Zero);
        }
    }

    [TestCase(Instruction.ADD, "", "stack underflow (0 <=> 2)")]
    [TestCase(Instruction.KECCAK256, "", "stack underflow (0 <=> 2)")]
    [TestCase(Instruction.SELFDESTRUCT, "", "stack underflow (0 <=> 1)")]
    [TestCase(Instruction.LOG4, "600060006000", "stack underflow (3 <=> 6)")]
    public void Can_trace_stack_underflow_error_text(Instruction opcode, string pushes, string error)
    {
        byte[] code = [.. Bytes.FromHexString(pushes), (byte)opcode];

        using GethLikeTxTrace trace = ExecuteAndTrace(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Failed, Is.EqualTo(true));
            Assert.That(trace.Entries[^1].Error, Is.EqualTo(error));
        }
    }

    internal static readonly ulong[] StackUnderflowGasAfterIntrinsic = [GasCostOf.VeryLow - 1, 100000UL];

    [Test]
    public void Can_trace_stack_overflow_failure()
    {
        byte[] code = Prepare.EvmCode
            .Op(Instruction.JUMPDEST)
            .PushData("0xab")
            .PushData("0x0")
            .Op(Instruction.JUMP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(code);
        Assert.That(trace.Failed, Is.EqualTo(true));
        AssertFailedStep(TraceStructLogs(code, Activation), "PUSH1", "stack limit reached 1024 (1023)");
    }

    [Test]
    public void Can_trace_invalid_jump_failure()
    {
        byte[] code = Prepare.EvmCode
            .PushData("0xab")
            .Op(Instruction.JUMP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Failed, Is.EqualTo(true));
            Assert.That(trace.Entries.Last().Error, Is.EqualTo("invalid jump destination"));
        }
    }

    [Test]
    public void Can_trace_invalid_opcode_failure()
    {
        byte[] code = Prepare.EvmCode
            .Op(Instruction.INVALID)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Failed, Is.EqualTo(true));
            Assert.That(trace.Entries.Last().Error, Is.EqualTo("invalid opcode: INVALID"));
        }
    }

    [Test]
    public void Can_trace_opcodes()
    {
        byte[] code = Prepare.EvmCode
            .PushData("0xa01234")
            .PushData("0x0")
            .Op(Instruction.STOP)
            .Done;

        string[] opCodes = new[] { "PUSH3", "PUSH1", "STOP" };

        GethLikeTxTrace trace = ExecuteAndTrace(code);
        for (int i = 0; i < opCodes.Length; i++)
        {
            Assert.That(trace.Entries[i].Opcode, Is.EqualTo(opCodes[i]));
        }
    }

    [Test]
    public void Callee_out_of_gas_leaves_the_calling_step_without_error([Values] bool precompile)
    {
        using GethLikeTxTrace trace = ExecuteAndTrace(CalleeOutOfGasCode(precompile));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Failed, Is.False);
            Assert.That(trace.Entries.Where(static e => e.Error is not null).Select(static e => e.Depth).ToArray(),
                Is.EqualTo(precompile ? Array.Empty<int>() : [2]), "depths of the steps with an error");
        }
    }

    [Test]
    public void Can_trace_call_depth()
    {
        byte[] deployedCode = new byte[3];

        byte[] initCode = Prepare.EvmCode
            .ForInitOf(deployedCode)
            .Done;

        byte[] createCode = Prepare.EvmCode
            .Create(initCode, 0)
            .Op(Instruction.STOP)
            .Done;

        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, createCode, Spec);

        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressC, 50000)
            .Op(Instruction.STOP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(code);
        int[] depths = new int[]
        {
            1, 1, 1, 1, 1, 1, 1, 1, // STACK FOR CALL
              2, 2, 2, 2, 2, 2, 2, 2, 2, 2, // CALL
                3, 3, 3, 3, 3, 3, // CREATE
              2, // STOP
            1, // STOP
        };

        Assert.That(trace.Entries.Count, Is.EqualTo(depths.Length));
        for (int i = 0; i < depths.Length; i++)
        {
            Assert.That(trace.Entries[i].Depth, Is.EqualTo(depths[i]), $"entries[{i}]");
        }
    }

    [Test]
    public void Stack_is_cleared_and_restored_when_moving_between_call_levels()
    {
        byte[] deployedCode = new byte[3];

        byte[] initCode = Prepare.EvmCode
            .ForInitOf(deployedCode)
            .Done;

        byte[] createCode = Prepare.EvmCode
            .PushData(SampleHexData1) // just to test if stack is restored
            .Create(initCode, 0)
            .Op(Instruction.STOP)
            .Done;

        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, createCode, Spec);

        byte[] code = Prepare.EvmCode
            .PushData(SampleHexData1) // just to test if stack is restored
            .Call(TestItem.AddressC, 50000)
            .Op(Instruction.STOP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(code);
        /* depths
        {
            1, 1, 1, 1, 1, 1, 1, 1, 1, // SAMPLE STACK + STACK FOR CALL [0..8]
            2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2 // SAMPLE STACK + CALL [9..19]
            3, 3, 3, 3, 3, 3, // CREATE [20..25]
            2, // STOP [26]
            1, // STOP [27]
        }; */

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Entries[0].StackWordCount(), Is.EqualTo(0), "BEGIN 1");
            Assert.That(trace.Entries[8].StackWordCount(), Is.EqualTo(8), "CALL FROM 1");
            Assert.That(trace.Entries[9].StackWordCount(), Is.EqualTo(0), "BEGIN 2");
            Assert.That(trace.Entries[19].StackWordCount(), Is.EqualTo(4), "CREATE FROM 2");
            Assert.That(trace.Entries[20].StackWordCount(), Is.EqualTo(0), "BEGIN 3");
            Assert.That(trace.Entries[25].StackWordCount(), Is.EqualTo(2), "END 3");
            Assert.That(trace.Entries[26].StackWordCount(), Is.EqualTo(2), "END 2");
            Assert.That(trace.Entries[27].StackWordCount(), Is.EqualTo(2), "END 1");
        }
    }

    [Test]
    public void Memory_is_cleared_and_restored_when_moving_between_call_levels()
    {
        byte[] deployedCode = new byte[3];

        byte[] initCode = Prepare.EvmCode
            .ForInitOf(deployedCode)
            .Done;

        byte[] createCode = Prepare.EvmCode
            .StoreDataInMemory(32, SampleHexData1.PadLeft(64, '0')) // just to test if memory is restored
            .Create(initCode, 0)
            .Op(Instruction.STOP)
            .Done;

        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, createCode, Spec);

        byte[] code = Prepare.EvmCode
            .StoreDataInMemory(64, SampleHexData2.PadLeft(64, '0')) // just to test if memory is restored
            .Call(TestItem.AddressC, 50000)
            .Op(Instruction.STOP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(code);
        /* depths
        {
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 // MEMORY + STACK FOR CALL [0..10]
            2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2 // MEMORY + CALL [11..23]
            3, 3, 3, 3, 3, 3, // CREATE [24..29]
            2, // STOP [30]
            1, // STOP [21]
        }; */

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Entries[0].MemoryWordCount(), Is.EqualTo(0), "BEGIN 1");
            Assert.That(trace.Entries[10].MemoryWordCount(), Is.EqualTo(3), "CALL FROM 1");
            Assert.That(trace.Entries[11].MemoryWordCount(), Is.EqualTo(0), "BEGIN 2");
            Assert.That(trace.Entries[23].MemoryWordCount(), Is.EqualTo(2), "CREATE FROM 2");
            Assert.That(trace.Entries[24].MemoryWordCount(), Is.EqualTo(0), "BEGIN 3");
            Assert.That(trace.Entries[29].MemoryWordCount(), Is.EqualTo(1), "END 3");
            Assert.That(trace.Entries[30].MemoryWordCount(), Is.EqualTo(2), "END 2");
            Assert.That(trace.Entries[31].MemoryWordCount(), Is.EqualTo(3), "END 1");
        }
    }

    [Test]
    public void Storage_is_cleared_and_restored_when_moving_between_call_levels()
    {
        byte[] deployedCode = new byte[3];

        byte[] initCode = Prepare.EvmCode
            .ForInitOf(deployedCode)
            .Done;

        byte[] createCode = Prepare.EvmCode
            .PersistData("0x1", HexZero) // just to test if storage is restored
            .Create(initCode, 0)
            .Op(Instruction.STOP)
            .Done;

        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, createCode, Spec);

        byte[] code = Prepare.EvmCode
            .PersistData("0x2", HexZero) // just to test if storage is restored
            .PersistData("0x3", HexZero) // just to test if storage is restored
            .Call(TestItem.AddressC, 70000)
            .Op(Instruction.STOP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(code);
        /* depths
        {
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 // 2x SSTORE + STACK FOR CALL [0..13]
            2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2 // SSTORE + CALL [14..26]
            3, 3, 3, 3, 3, 3, // CREATE [27..32]
            2, // STOP [33]
            1, // STOP [34]
        }; */

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Entries[0].Storage, Is.Null, "BEGIN 1");
            Assert.That(trace.Entries[13].Storage, Is.Null, "CALL FROM 1");
            Assert.That(trace.Entries[14].Storage, Is.Null, "BEGIN 2");
            Assert.That(trace.Entries[26].Storage, Is.Null, "CREATE FROM 2");
            Assert.That(trace.Entries[27].Storage, Is.Null, "BEGIN 3");
            Assert.That(trace.Entries[32].Storage, Is.Null, "END 3");
            Assert.That(trace.Entries[33].Storage, Is.Null, "END 2");
            Assert.That(trace.Entries[34].Storage, Is.Null, "END 1");

            Assert.That(trace.Entries[2].Opcode, Is.EqualTo("SSTORE"), "SSTORE 0x2 opcode");
            Assert.That(trace.Entries[5].Opcode, Is.EqualTo("SSTORE"), "SSTORE 0x3 opcode");
            Assert.That(trace.Entries[16].Opcode, Is.EqualTo("SSTORE"), "SSTORE 0x1 opcode");
        }

        // Storage content is built lazily during serialization; verify via JSON.
        using JsonDocument doc = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(trace));
        JsonElement[] logs = doc.RootElement.GetProperty("structLogs").EnumerateArray().ToArray();
        const string slot1 = "0x0000000000000000000000000000000000000000000000000000000000000001";
        const string slot2 = "0x0000000000000000000000000000000000000000000000000000000000000002";
        const string slot3 = "0x0000000000000000000000000000000000000000000000000000000000000003";
        const string zero = "0x0000000000000000000000000000000000000000000000000000000000000000";

        using (Assert.EnterMultipleScope())
        {
            JsonElement s2 = logs[2].GetProperty("storage");
            Assert.That(s2.EnumerateObject().Count(), Is.EqualTo(1), "SSTORE 0x2: one slot");
            Assert.That(s2.GetProperty(slot2).GetString(), Is.EqualTo(zero), "SSTORE 0x2: slot2=0");

            JsonElement s5 = logs[5].GetProperty("storage");
            Assert.That(s5.EnumerateObject().Count(), Is.EqualTo(2), "SSTORE 0x3: two slots");
            Assert.That(s5.GetProperty(slot2).GetString(), Is.EqualTo(zero), "SSTORE 0x3: slot2 still present");
            Assert.That(s5.GetProperty(slot3).GetString(), Is.EqualTo(zero), "SSTORE 0x3: slot3=0");

            JsonElement s16 = logs[16].GetProperty("storage");
            Assert.That(s16.EnumerateObject().Count(), Is.EqualTo(1), "SSTORE 0x1: isolated to callee");
            Assert.That(s16.GetProperty(slot1).GetString(), Is.EqualTo(zero), "SSTORE 0x1: slot1=0");
        }
    }

    [Test]
    public void Can_trace_pc()
    {
        byte[] code = Prepare.EvmCode
            .PushData("0x0") // 0
            .Op(Instruction.JUMPDEST) // 2
            .PushData("0x1") // 3
            .Op(Instruction.ADD) // 5
            .Op(Instruction.DUP1) // 6
            .PushData("0x3") // 7
            .Op(Instruction.GT) // 9
            .PushData("0x2") // 10
            .Op(Instruction.JUMPI) // 12
            .Op(Instruction.STOP) // 13
            .Done;

        int[] pcs = new[] { 0, 2, 3, 5, 6, 7, 9, 10, 12, 2, 3, 5, 6, 7, 9, 10, 12, 2, 3, 5, 6, 7, 9, 10, 12, 13 };

        GethLikeTxTrace trace = ExecuteAndTrace(code);
        Assert.That(trace.Entries.Count, Is.EqualTo(pcs.Length));
        for (int i = 0; i < pcs.Length; i++)
        {
            Assert.That(trace.Entries[i].ProgramCounter, Is.EqualTo(pcs[i]));
        }
    }

    [Test]
    public void Can_trace_stack()
    {
        byte[] code = Prepare.EvmCode
            .PushData(SampleHexData1)
            .PushData(HexZero)
            .Op(Instruction.POP)
            .Op(Instruction.STOP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(code);

        UInt256 sample1 = Hex(SampleHexData1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Entries[0].StackWordCount(), Is.EqualTo(0), "entry[0] length");

            Assert.That(trace.Entries[1].StackWordCount(), Is.EqualTo(1), "entry[1] length");
            Assert.That(trace.Entries[1].GetStackWord(0), Is.EqualTo(sample1), "entry[1][0]");

            Assert.That(trace.Entries[2].StackWordCount(), Is.EqualTo(2), "entry[2] length");
            Assert.That(trace.Entries[2].GetStackWord(0), Is.EqualTo(sample1), "entry[2][0]");
            Assert.That(trace.Entries[2].GetStackWord(1), Is.EqualTo(UInt256.Zero), "entry[2][1]");

            Assert.That(trace.Entries[3].StackWordCount(), Is.EqualTo(1), "entry[3] length");
            Assert.That(trace.Entries[3].GetStackWord(0), Is.EqualTo(sample1), "entry[3][0]");
        }
    }

    [Test]
    public void Can_trace_memory()
    {
        byte[] code = Prepare.EvmCode
            .PushData(SampleHexData1.PadLeft(64, '0'))
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(SampleHexData2.PadLeft(64, '0'))
            .PushData(32)
            .Op(Instruction.MSTORE)
            .Op(Instruction.STOP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(code);

        /* note the curious Geth trace behaviour where memory grows now but is populated from the next trace entry */

        UInt256 sample1 = Hex(SampleHexData1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Entries[0].MemoryWordCount(), Is.EqualTo(0), "entry[0] length");

            Assert.That(trace.Entries[1].MemoryWordCount(), Is.EqualTo(0), "entry[1] length");

            Assert.That(trace.Entries[2].MemoryWordCount(), Is.EqualTo(0), "entry[2] length");

            Assert.That(trace.Entries[3].MemoryWordCount(), Is.EqualTo(1), "entry[3] length");
            Assert.That(trace.Entries[3].GetMemoryWord(0), Is.EqualTo(sample1), "entry[3][0]");

            Assert.That(trace.Entries[4].MemoryWordCount(), Is.EqualTo(1), "entry[4] length");
            Assert.That(trace.Entries[4].GetMemoryWord(0), Is.EqualTo(sample1), "entry[4][0]");

            Assert.That(trace.Entries[5].MemoryWordCount(), Is.EqualTo(1), "entry[5] length");
            Assert.That(trace.Entries[5].GetMemoryWord(0), Is.EqualTo(sample1), "entry[5][0]");
        }
    }

    [Test]
    public void Can_trace_extcodesize_optimization()
    {
        // From https://github.com/NethermindEth/nethermind/issues/5717
        byte[] code = Bytes.FromHexString("0x60246044607460d1606b60b9603369866833515b6d086c607f3b15749e4886579008320052006f");

        GethLikeTxTrace trace = ExecuteAndTrace(code);

        using (Assert.EnterMultipleScope())
        {
            AssertEntry(trace.Entries[^4], expectedPc: 25, expectedOpcode: "EXTCODESIZE", expectedStackTop: Hex("866833515b6d086c607f"), expectedStackCount: 8);
            AssertEntry(trace.Entries[^3], expectedPc: 26, expectedOpcode: "ISZERO", expectedStackTop: UInt256.Zero, expectedStackCount: 8);
            AssertEntry(trace.Entries[^2], expectedPc: 27, expectedOpcode: "PUSH21", expectedStackTop: UInt256.One, expectedStackCount: 8);
            Assert.That(trace.Entries[^1].ProgramCounter, Is.EqualTo(49));
            Assert.That(trace.Entries[^1].Opcode, Is.EqualTo(nameof(Instruction.STOP)));
        }
    }

    [Test]
    public void Can_trace_refund_on_storage_clear()
    {
        GethLikeTxTrace trace = ExecuteAndTrace(ClearSstoreCode());

        GethTxTraceEntry sstore = trace.Entries.Single(e => e.Opcode == "SSTORE");
        GethTxTraceEntry stop = trace.Entries.Single(e => e.Opcode == "STOP");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sstore.Refund, Is.Null, "the counter before the clearing SSTORE");
            Assert.That(stop.Refund, Is.EqualTo(Spec.GasCosts.SClearRefund), "refund after the clearing SSTORE");
        }
    }

    [Test]
    public void Failing_sstore_reports_refund_counter_before_it()
    {
        (Block block, Transaction transaction) = PrepareChildClearOutOfGasTx();
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        using GethLikeTxTrace trace = tracer.BuildResult();

        GethTxTraceEntry sstore = trace.Entries.Single(e => e.Opcode == "SSTORE");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sstore.Error, Is.Not.Null);
            Assert.That(sstore.Refund, Is.Null);
        }
    }

    [Test]
    public void Refund_is_rolled_back_when_frame_reverts()
    {
        GethLikeTxTrace trace = ExecuteAndTrace(ChildClearThenRevertCode());

        GethTxTraceEntry revert = trace.Entries.Single(e => e.Opcode == "REVERT");
        GethTxTraceEntry topLevelStop = trace.Entries.Last(e => e.Opcode == "STOP" && e.Depth == 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(revert.Refund, Is.EqualTo(Spec.GasCosts.SClearRefund), "refund visible inside the reverting frame");
            Assert.That(topLevelStop.Refund, Is.Null, "refund rolled back after the frame reverts");
        }
    }

    [Test]
    public void Parent_frame_refund_survives_child_revert()
    {
        GethLikeTxTrace trace = ExecuteAndTrace(RefundThenChildRevertCode());

        GethTxTraceEntry topLevelStop = trace.Entries.Last(e => e.Opcode == "STOP" && e.Depth == 1);

        Assert.That(
            topLevelStop.Refund, Is.EqualTo(Spec.GasCosts.SClearRefund),
            "parent refund must persist after the child frame reverts"
        );
    }

    [Test]
    public void Legacy_self_destruct_refund_is_reported_after_child_returns()
    {
        const long destroyRefund = (long)RefundOf.DestroyBeforeEip3529;
        GethLikeTxMemoryTracer tracer = new(null, GethTraceOptions.Default, destroyRefund);
        using ExecutionEnvironment environment = ExecutionEnvironment.Rent(
            null!, Address.Zero, Address.Zero, null, callDepth: 0, value: UInt256.Zero, inputData: default);

        tracer.ReportAction(100, UInt256.Zero, Address.Zero, Address.Zero, default, ExecutionType.TRANSACTION);
        tracer.ReportAction(50, UInt256.Zero, Address.Zero, Address.Zero, default, ExecutionType.CALL);
        tracer.ReportSelfDestruct(TestItem.AddressA, UInt256.Zero, Address.Zero);
        tracer.ReportSelfDestruct(TestItem.AddressA, UInt256.Zero, Address.Zero);
        tracer.ReportActionEnd(25, default);
        tracer.StartOperation(0, Instruction.STOP, 50, in environment);
        tracer.ReportActionEnd(50, default);

        Assert.That(tracer.BuildResult().Entries.Single().Refund, Is.EqualTo(destroyRefund));
    }

    [Test]
    public void Can_trace_returndata_when_enabled()
    {
        const string word = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

        byte[] calleeCode = Prepare.EvmCode
            .StoreDataInMemory(0, word)
            .Return(32, 0)
            .Done;

        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, calleeCode, Spec);
        TestState.Commit(Spec);

        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressC, 50000)
            .Op(Instruction.STOP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(GethTraceOptions.Default with { EnableReturnData = true }, code);

        GethTxTraceEntry call = trace.Entries.Last(e => e.Opcode == "CALL");
        GethTxTraceEntry topLevelStop = trace.Entries.Last(e => e.Opcode == "STOP" && e.Depth == 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.ReturnData, Is.Null, "no return data before the call executes");
            Assert.That(topLevelStop.ReturnData?.ToArray(), Is.EqualTo(Bytes.FromHexString(word)), "return data visible after the inner call returns");
        }
    }

    [Test]
    public void Unchanged_returndata_shares_one_copy_across_opcodes()
    {
        const string word = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
        const string otherWord = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";

        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Prepare.EvmCode.StoreDataInMemory(0, word).Return(32, 0).Done, Spec);
        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, Prepare.EvmCode.StoreDataInMemory(0, otherWord).Return(32, 0).Done, Spec);
        TestState.Commit(Spec);

        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressC, 50000)
            .Call(TestItem.AddressC, 50000)
            .Call(TestItem.AddressD, 50000)
            .Op(Instruction.STOP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(GethTraceOptions.Default with { EnableReturnData = true }, code);

        byte[] wordBytes = Bytes.FromHexString(word);
        GethTxTraceEntry[] firstReturn = trace.Entries.Where(e => e.Depth == 1 && e.ReturnData is { } data && data.Span.SequenceEqual(wordBytes)).ToArray();
        GethTxTraceEntry topLevelStop = trace.Entries.Last(e => e.Opcode == "STOP" && e.Depth == 1);
        string json = new EthereumJsonSerializer().Serialize(trace);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstReturn, Has.Length.GreaterThan(1));
            Assert.That(firstReturn.All(e => ReturnDataArray(e) == ReturnDataArray(firstReturn[0])), Is.True);
            Assert.That(topLevelStop.ReturnData?.ToArray(), Is.EqualTo(Bytes.FromHexString(otherWord)));
            Assert.That(json, Does.Contain($"\"returnData\":\"0x{word}\""));
            Assert.That(json, Does.Contain($"\"returnData\":\"0x{otherWord}\""));
        }

        static byte[]? ReturnDataArray(GethTxTraceEntry entry) =>
            MemoryMarshal.TryGetArray(entry.ReturnData!.Value, out ArraySegment<byte> segment) ? segment.Array : null;
    }

    [Test]
    public void ReturnData_is_omitted_when_not_enabled()
    {
        const string word = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

        byte[] calleeCode = Prepare.EvmCode
            .StoreDataInMemory(0, word)
            .Return(32, 0)
            .Done;

        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, calleeCode, Spec);
        TestState.Commit(Spec);

        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressC, 50000)
            .Op(Instruction.STOP)
            .Done;

        // Default options leave EnableReturnData off, so the field must never be populated.
        GethLikeTxTrace trace = ExecuteAndTrace(code);

        Assert.That(trace.Entries.All(e => e.ReturnData is null), Is.True);
    }

    [Test]
    public void Storage_snapshot_accumulates_per_address_across_repeated_calls_to_same_contract()
    {
        const string val1 = "11";
        const string val2 = "22";

        byte[] calleeCode = Prepare.EvmCode
            .PersistData("0x1", val1)
            .PersistData("0x2", val2)
            .Op(Instruction.STOP)
            .Done;

        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, calleeCode, Spec);

        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressC, 70000)
            .Call(TestItem.AddressC, 70000)
            .Op(Instruction.STOP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(code);

        Assert.That(trace.Entries.Count(e => e.Opcode == "SSTORE"), Is.EqualTo(4),
            "expected four SSTORE entries (two per invocation)");

        AssertStreamingMatchesInMemory(code);
    }

    [Test]
    public void Storage_snapshot_is_emitted_on_SLOAD()
    {
        const string val = "42";

        byte[] code = Prepare.EvmCode
            .PersistData("0x1", val)
            .PushData("0x1")
            .Op(Instruction.SLOAD)
            .Op(Instruction.STOP)
            .Done;

        GethLikeTxTrace trace = ExecuteAndTrace(code);

        Assert.That(trace.Entries.Any(e => e.Opcode == "SLOAD"), Is.True, "expected an SLOAD entry");

        AssertStreamingMatchesInMemory(code);
    }

    /// <remarks>As in Geth, a step that halts with an error does not execute its opcode, so it records no storage.</remarks>
    [TestCase(Instruction.CALL, 25112L, "out of gas", 2)]
    [TestCase(Instruction.CALL, 24412L, "out of gas: not enough gas for reentrancy sentry", 2)]
    [TestCase(Instruction.STATICCALL, 50000L, "out of gas: write protection", 1)]
    public void Failed_SSTORE_step_has_no_storage(Instruction callOpcode, long callGas, string expectedError, int expectedSStoreSteps)
    {
        byte[] calleeCode = Prepare.EvmCode
            .PersistData("0x0", "0x1")
            .PersistData("0x1", "0x1")
            .Done;
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, calleeCode, Spec);
        TestState.Commit(Spec);

        Prepare caller = Prepare.EvmCode;
        byte[] code = (callOpcode == Instruction.CALL ? caller.Call(TestItem.AddressC, callGas) : caller.StaticCall(TestItem.AddressC, callGas))
            .Op(Instruction.STOP)
            .Done;
        ForkActivation activation = MainnetSpecProvider.CancunActivation;

        (Block block, Transaction transaction) = PrepareTx(activation, 100000UL, code);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        using GethLikeTxTrace trace = tracer.BuildResult();
        using JsonDocument inMemory = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(trace));

        using (Assert.EnterMultipleScope())
        {
            foreach ((string tracerName, JsonElement[] entries) in (ReadOnlySpan<(string, JsonElement[])>)[
                ("in-memory", inMemory.RootElement.GetProperty("structLogs").EnumerateArray().ToArray()),
                ("streaming", ExecuteStreamingTracerEntries(code, activation))])
            {
                JsonElement[] sstores = [.. entries.Where(static e => e.GetProperty("op").GetString() == "SSTORE")];
                Assert.That(sstores, Has.Length.EqualTo(expectedSStoreSteps), $"{tracerName}: SSTORE steps");
                Assert.That(sstores[^1].GetProperty("error").GetString(), Is.EqualTo(expectedError), $"{tracerName}: failed SSTORE error");
                Assert.That(sstores[^1].TryGetProperty("storage", out _), Is.False, $"{tracerName}: failed SSTORE storage");
                Assert.That(sstores[..^1].All(static e => e.TryGetProperty("storage", out _)), Is.True, $"{tracerName}: successful SSTORE storage");
            }
        }
    }

    /// <remarks>
    /// Geth checks the stack, then gas, and rejects LOG and TSTORE while executing them, so their write protection carries
    /// no out-of-gas prefix. Other writes fail in their gas function, which Geth reports as running out of gas.
    /// </remarks>
    [TestCase("5f5f5f5f60015f5af1", 50000, "CALL", "out of gas: write protection")]
    [TestCase("5f5f5ff0", 50000, "CREATE", "out of gas: write protection")]
    [TestCase("5f5f5ff0", 30000, "CREATE", "out of gas")]
    [TestCase("5f5f5f5ff5", 50000, "CREATE2", "out of gas: write protection")]
    [TestCase("5fff", 50000, "SELFDESTRUCT", "out of gas: write protection")]
    [TestCase("6001600055", 50000, "SSTORE", "out of gas: write protection")]
    [TestCase("5f5f5f5fa2", 50000, "LOG2", "write protection")]
    [TestCase("5f5f5f5fa2", 1000, "LOG2", "out of gas")]
    [TestCase("a2", 50000, "LOG2", "stack underflow (0 <=> 4)")]
    [TestCase("600160005d", 50000, "TSTORE", "write protection")]
    [TestCase("600160005d", 105, "TSTORE", "out of gas")]
    // Geth sizes and prices a LOG's memory before it executes it, so an expansion no gas pays runs out of gas first.
    [TestCase("63800000005fa0", 50000, "LOG0", "out of gas")]
    [TestCase("64ffffffffff5fa0", 50000, "LOG0", "out of gas: gas uint64 overflow")]
    [TestCase("600168010000000000000000a0", 50000, "LOG0", "gas uint64 overflow")]
    public void Static_context_write_step_error(string calleeCode, long calleeGas, string expectedOpcode, string expectedError) =>
        AssertStaticContextWriteStepError(calleeCode, calleeGas, expectedOpcode, expectedError, MainnetSpecProvider.CancunActivation);

    /// <remarks>Like TSTORE, VOUCH halts in a static context while executing, after its fixed charge.</remarks>
    [TestCase("60016000a5", 50000, "VOUCH", "write protection")]
    [TestCase("60016000a5", 105, "VOUCH", "out of gas")]
    public void Static_context_vouch_step_error(string calleeCode, long calleeGas, string expectedOpcode, string expectedError) =>
        AssertStaticContextWriteStepError(calleeCode, calleeGas, expectedOpcode, expectedError, MainnetSpecProvider.BogotaActivation);

    private void AssertStaticContextWriteStepError(string calleeCode, long calleeGas, string expectedOpcode, string expectedError,
        ForkActivation activation)
    {
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Bytes.FromHexString(calleeCode), Spec);
        TestState.Commit(Spec);
        byte[] code = Prepare.EvmCode.StaticCall(TestItem.AddressC, calleeGas).Op(Instruction.STOP).Done;

        AssertFailedStep(TraceStructLogs(code, activation), expectedOpcode, expectedError, depth: 2);
    }

    /// <remarks>
    /// The name comes from the fork's opcode set, as ethereum/execution-apis#986 proposes: CLZ is not defined before
    /// Osaka, and 0xb0 and 0xfc only in draft forks.
    /// </remarks>
    [TestCase(0xb0)]
    [TestCase(0xfc)]
    [TestCase(0x1e)]
    public void Undefined_opcode_step_name(byte opcode)
    {
        string name = $"opcode 0x{opcode:x} not defined";
        AssertFailedStep(TraceStructLogs([opcode], MainnetSpecProvider.CancunActivation), name, $"invalid opcode: {name}");
    }

    /// <remarks>
    /// Before executing them, Geth requires one, two and two stack items; while executing, it checks the depth the
    /// EIP-8024 immediate selects and rejects an immediate in the excluded ranges.
    /// </remarks>
    [TestCase("e680", "DUPN", "stack underflow (0 <=> 1)")]
    [TestCase("5fe680", "DUPN", "stack underflow (1 <=> 17)")]
    [TestCase("e780", "SWAPN", "stack underflow (0 <=> 2)")]
    [TestCase("5f5fe780", "SWAPN", "stack underflow (2 <=> 18)")]
    [TestCase("e89d", "EXCHANGE", "stack underflow (0 <=> 2)")]
    [TestCase("5f5fe89d", "EXCHANGE", "stack underflow (2 <=> 4)")]
    [TestCase("5fe65b", "DUPN", "invalid opcode: DUPN (operand: 0x5b)")]
    [TestCase("5f5fe89f", "EXCHANGE", "stack underflow (2 <=> 29)")]
    [TestCase("5f5fe88f", "EXCHANGE", "stack underflow (2 <=> 30)")]
    [TestCase("5f5fe852", "EXCHANGE", "invalid opcode: EXCHANGE (operand: 0x52)")]
    // A missing immediate reads as zero.
    [TestCase("5fe6", "DUPN", "stack underflow (1 <=> 145)")]
    [TestCase("5f5fe7", "SWAPN", "stack underflow (2 <=> 146)")]
    public void Immediate_opcode_step_error(string code, string expectedOpcode, string expectedError) =>
        AssertFailedStep(TraceStructLogs(Bytes.FromHexString(code), MainnetSpecProvider.AmsterdamActivation), expectedOpcode, expectedError);

    /// <remarks>Geth checks that DUPN has room for the item it pushes before it reads the immediate.</remarks>
    [Test]
    public void Dupn_on_full_stack_step_error([Values("e680", "e65b")] string dupn)
    {
        byte[] code = [.. Enumerable.Repeat((byte)Instruction.PUSH0, EvmStack.MaxStackSize - 1), .. Bytes.FromHexString(dupn)];
        AssertFailedStep(TraceStructLogs(code, MainnetSpecProvider.AmsterdamActivation), "DUPN", "stack limit reached 1024 (1023)");
    }

    /// <summary>Traces <paramref name="code"/> with the in-memory and the streaming struct logger.</summary>
    private (string Tracer, JsonElement[] Entries)[] TraceStructLogs(byte[] code, ForkActivation activation)
    {
        (Block block, Transaction transaction) = PrepareTx(activation, 100000UL, code);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        using GethLikeTxTrace trace = tracer.BuildResult();
        using JsonDocument inMemory = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(trace));

        return [
            ("in-memory", [.. inMemory.RootElement.GetProperty("structLogs").EnumerateArray().Select(static e => e.Clone())]),
            ("streaming", ExecuteStreamingTracerEntries(code, activation))];
    }

    /// <summary>Asserts the last step at <paramref name="depth"/>, the one that halted its frame, in each tracer's output.</summary>
    /// <remarks>As in Geth, a step that halts exceptionally reports a zero gas cost.</remarks>
    private static void AssertFailedStep((string Tracer, JsonElement[] Entries)[] traces, string expectedOpcode, string expectedError,
        int depth = 1)
    {
        using (Assert.EnterMultipleScope())
        {
            foreach ((string tracer, JsonElement[] entries) in traces)
            {
                JsonElement step = entries.Last(e => e.GetProperty("depth").GetInt32() == depth);
                Assert.That(step.GetProperty("op").GetString(), Is.EqualTo(expectedOpcode), $"{tracer}: op");
                Assert.That(step.TryGetProperty("error", out JsonElement error) ? error.GetString() : null, Is.EqualTo(expectedError), $"{tracer}: error");
                Assert.That(step.GetProperty("gasCost").GetUInt64(), Is.Zero, $"{tracer}: gasCost");
            }
        }
    }

    [Test]
    public void Streamed_deep_stack_of_mixed_width_words_matches_in_memory()
    {
        const int depth = 300;
        Prepare prepare = Prepare.EvmCode;
        for (int i = 0; i < depth; i++)
        {
            prepare.PushData((i % 4) switch
            {
                0 => UInt256.Zero,
                1 => (UInt256)i,
                2 => (UInt256.One << 159) + (UInt256)i,
                _ => UInt256.MaxValue >> (i % 8),
            });
        }
        byte[] code = prepare.Op(Instruction.STOP).Done;

        Assert.That(ExecuteStreamingTracerEntries(code)[^1].GetProperty("stack").GetArrayLength(), Is.EqualTo(depth),
            "precondition: the last entry carries the whole stack");
        AssertStreamingMatchesInMemory(code);
    }

    private void AssertStreamingMatchesInMemory(byte[] code)
    {
        GethLikeTxTrace trace = ExecuteAndTrace(code);
        using JsonDocument inMemoryDoc = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(trace));
        JsonElement[] inMemory = inMemoryDoc.RootElement.GetProperty("structLogs").EnumerateArray().ToArray();
        JsonElement[] streamed = ExecuteStreamingTracerEntries(code);

        Assert.That(inMemory.Length, Is.EqualTo(streamed.Length), "entry count");
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < inMemory.Length; i++)
                Assert.That(JsonElement.DeepEquals(inMemory[i], streamed[i]), Is.True,
                    $"entry[{i}] differs\n in-memory: {inMemory[i].GetRawText()}\n streaming: {streamed[i].GetRawText()}");
        }
    }

    private JsonElement[] ExecuteStreamingTracerEntries(byte[] code, ForkActivation? activation = null)
    {
        (Block block, Transaction transaction) = PrepareTx(activation ?? Activation, 100000, code);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            GethLikeTxDirectStreamingTracer tracer = new(transaction, GethTraceOptions.Default with { EnableMemory = true }, writer, pipeWriter: null, CancellationToken.None);
            writer.WriteStartArray();
            _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
            tracer.BuildResult();
            writer.WriteEndArray();
            writer.Flush();
        }

        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
    }

    /// <summary>As in Geth's struct logger, an action rejected by its balance precheck leaves its opcode without an error.</summary>
    [TestCase(Instruction.CALL)]
    [TestCase(Instruction.CREATE)]
    public void Rejected_action_leaves_no_error_on_its_opcode(Instruction operation)
    {
        Prepare code = operation == Instruction.CALL
            ? Prepare.EvmCode.CallWithValue(TestItem.AddressC, 50_000, UInt256.MaxValue)
            : Prepare.EvmCode.Create([(byte)Instruction.STOP], UInt256.MaxValue);
        byte[] bytecode = code.Op(Instruction.POP).Op(Instruction.STOP).Done;
        using GethLikeTxTrace trace = ExecuteAndTrace(bytecode);
        JsonElement streamed = ExecuteStreamingTracerEntries(bytecode).Single(e => e.GetProperty("op").GetString() == operation.ToString());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Entries.Single(entry => entry.Opcode == operation.ToString()).Error, Is.Null, "memory tracer");
            Assert.That(streamed.TryGetProperty("error", out _), Is.False, "streaming tracer");
        }
    }

    private static void AssertEntry(GethTxTraceEntry entry, long expectedPc, string expectedOpcode, UInt256 expectedStackTop, int expectedStackCount)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.ProgramCounter, Is.EqualTo(expectedPc));
            Assert.That(entry.Opcode, Is.EqualTo(expectedOpcode));
            Assert.That(entry.GetStackWord(entry.StackWordCount() - 1), Is.EqualTo(expectedStackTop));
            Assert.That(entry.StackWordCount(), Is.EqualTo(expectedStackCount));
        }
    }

    private static UInt256 Hex(string hex) => new(Bytes.FromHexString(hex), isBigEndian: true);
}
