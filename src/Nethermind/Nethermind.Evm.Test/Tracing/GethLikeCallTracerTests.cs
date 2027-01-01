// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.Test.Tracing;

[TestFixture]
public class GethLikeCallTracerTests : VirtualMachineTestsBase
{
    private static readonly JsonSerializerOptions SerializerOptions = new(EthereumJsonSerializer.JsonOptionsIndented) { NewLine = "\n" };
    private static readonly IReleaseSpec CancunSpec = MainnetSpecProvider.Instance.GetSpec(MainnetSpecProvider.CancunActivation);
    // ArrayPoolList only returns a rental when its capacity is non-zero.
    private const int ProbeBufferCapacity = 32;

    [Test]
    public void Call_inputs_count_toward_the_shared_trace_data_budget()
    {
        TraceDataBudget budget = new(2 * NativeCallTracer.CallFrameRetainedBytes + 3);
        GethTraceOptions options = GetGethTraceOptions(null) with { NativeTraceDataBudget = budget };
        Transaction tx = Build.A.Transaction.TestObject;
        using NativeCallTracer first = new(tx, CancunSpec, options);
        using NativeCallTracer second = new(tx, CancunSpec, options);

        first.ReportAction(21_000, 0, TestItem.AddressA, TestItem.AddressB, new byte[3], ExecutionType.CALL);

        Assert.That(budget.Used, Is.EqualTo(NativeCallTracer.CallFrameRetainedBytes + 3));
        Assert.Throws<TraceDataLimitExceededException>(() =>
            second.ReportAction(21_000, 0, TestItem.AddressA, TestItem.AddressB, new byte[1], ExecutionType.CALL));
    }

    [Test]
    public void Empty_records_count_toward_the_shared_budget()
    {
        TraceDataBudget budget = new(NativeCallTracer.CallFrameRetainedBytes + NativeCallTracer.LogEntryRetainedBytes);
        GethTraceOptions options = GetGethTraceOptions(WithLog) with { NativeTraceDataBudget = budget };
        using NativeCallTracer tracer = new(Build.A.Transaction.TestObject, CancunSpec, options);

        tracer.ReportAction(21_000, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
        tracer.ReportLog(new LogEntry(TestItem.AddressA, [], []));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(budget.Used, Is.EqualTo(budget.Limit));
            Assert.That(() => tracer.ReportLog(new LogEntry(TestItem.AddressA, [], [])), Throws.TypeOf<TraceDataLimitExceededException>());
        }
    }

    [Test]
    public void A_kept_log_is_charged_in_one_go([Values] bool fits)
    {
        LogEntry log = new(TestItem.AddressA, new byte[3], [TestItem.KeccakA, TestItem.KeccakB]);
        long logBytes = NativeCallTracer.RetainedLogBytes(log.Data.Length, log.Topics.Length);
        long limit = NativeCallTracer.CallFrameRetainedBytes + logBytes;
        ITraceDataGate gate = Substitute.For<ITraceDataGate>();
        TraceDataBudget budget = new(fits ? limit : limit - 1, gate);
        GethTraceOptions options = GetGethTraceOptions(WithLog) with { NativeTraceDataBudget = budget };
        using NativeCallTracer tracer = new(Build.A.Transaction.TestObject, CancunSpec, options);
        tracer.ReportAction(21_000, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);

        if (fits) tracer.ReportLog(log);
        else Assert.That(() => tracer.ReportLog(log), Throws.TypeOf<TraceDataLimitExceededException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(budget.Used, Is.EqualTo(limit));
            gate.Received(2).Charge(Arg.Any<long>(), Arg.Any<bool>());
            gate.Received(1).Charge(logBytes, fits);
        }
    }

    [Test]
    public void A_log_of_a_reverted_call_gives_back_its_whole_charge()
    {
        TraceDataBudget budget = new(1_000);
        GethTraceOptions options = GetGethTraceOptions(WithLog) with { NativeTraceDataBudget = budget };
        using NativeCallTracer tracer = new(Build.A.Transaction.WithGasLimit(100_000).TestObject, CancunSpec, options);
        tracer.ReportAction(79_000, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
        tracer.ReportAction(50_000, 0, TestItem.AddressB, TestItem.AddressC, default, ExecutionType.CALL);
        tracer.ReportLog(new LogEntry(TestItem.AddressC, new byte[3], [TestItem.KeccakA, TestItem.KeccakB]));
        tracer.ReportActionRevert(40_000, ReadOnlyMemory<byte>.Empty);
        tracer.ReportActionEnd(30_000, ReadOnlyMemory<byte>.Empty);

        tracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(49_000, 49_000), [], []);

        Assert.That(budget.Used, Is.EqualTo(2 * NativeCallTracer.CallFrameRetainedBytes));
    }

    [Test]
    public void A_discarded_call_returns_its_charges_to_the_shared_budget()
    {
        TraceDataBudget budget = new(128);
        budget.Add(8);
        TraceDataBudget discarded = budget.CreateChild();
        discarded.Add(64);
        Assert.That(() => discarded.Add(64), Throws.TypeOf<TraceDataLimitExceededException>());
        discarded.Release(discarded.Used);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(budget.Used, Is.EqualTo(8));
            Assert.That(budget.TryAdd(120), Is.True);
        }
    }

    [Test]
    public void Output_budget_failure_keeps_the_nested_frame_owned([Values] bool reverted)
    {
        GethTraceOptions options = GetGethTraceOptions(null) with { NativeTraceDataBudget = new TraceDataBudget(2 * NativeCallTracer.CallFrameRetainedBytes + 1) };
        NativeCallTracer tracer = new(Build.A.Transaction.TestObject, CancunSpec, options);
        TrackingPool pool;
        try
        {
            tracer.ReportAction(50_000, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.TRANSACTION);
            tracer.ReportAction(30_000, 0, TestItem.AddressB, TestItem.AddressC, default, ExecutionType.CALL);
            pool = AttachRentalProbe(TopLevelFramesOf(tracer)[^1]);

            byte[] output = new byte[2];
            Assert.Throws<TraceDataLimitExceededException>(() =>
            {
                if (reverted) tracer.ReportActionRevert(20_000, output);
                else tracer.ReportActionEnd(20_000, output);
            });
        }
        finally
        {
            tracer.Dispose();
        }

        Assert.That(pool.Returned, Has.Count.EqualTo(1));
    }

    internal const string? WithLog = """{"withLog":true}""";
    internal const string? OnlyTopCall = """{"onlyTopCall":true}""";
    internal const string? WithLogAndOnlyTopCall = """{"withLog":true,"onlyTopCall":true}""";

    private string ExecuteCallTrace(byte[] code, string? tracerConfig = null, bool wrapped = false)
    {
        (_, Transaction tx) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000, code);
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(tracerConfig));
        ITxTracer executionTracer = wrapped ? new CompositeTxTracer(NullTxTracer.Instance, tracer.WithCancellation(CancellationToken.None)) : tracer;
        Execute(executionTracer, code, MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace callTrace = tracer.BuildResult();
        return JsonSerializer.Serialize(callTrace.CustomTracerResult?.Value, SerializerOptions);
    }

    internal static GethTraceOptions GetGethTraceOptions(string? config) => GethTraceOptions.Default with
    {
        Tracer = NativeCallTracer.CallTracer,
        TracerConfig = config is not null ? JsonSerializer.Deserialize<JsonElement>(config) : null
    };

    [TestCase("99", "unknown panic code: 0x99", false)]
    [TestCase("99", "unknown panic code: 0x99", true)]
    [TestCase("10000000000000000", "unknown panic code: 0x10000000000000000", false)]
    [TestCase("10000000000000000", "unknown panic code: 0x10000000000000000", true)]
    [TestCase("22", "invalid encoded storage byte array accessed", false)]
    [TestCase("22", "invalid encoded storage byte array accessed", true)]
    public void Call_tracer_decodes_panic_reason(string code, string expected, bool nested)
    {
        byte[] output = Bytes.FromHexString("4e487b71" + code.PadLeft(64, '0'));
        Transaction tx = Build.A.Transaction.WithGasLimit(100000).TestObject;
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(null));
        tracer.ReportAction(79000, 0, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        if (nested)
            tracer.ReportAction(50000, 0, TestItem.AddressB, TestItem.AddressC, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        tracer.ReportActionRevert(40000, output);
        if (nested)
        {
            tracer.ReportActionEnd(30000, ReadOnlyMemory<byte>.Empty);
            tracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(49000, 49000), [], []);
        }
        else
            tracer.MarkAsFailed(TestItem.AddressB, new GasConsumed(39000, 39000), output, TransactionSubstate.GetErrorMessage(output));
        using GethLikeTxTrace trace = tracer.BuildResult();
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(trace.CustomTracerResult!.Value, SerializerOptions));
        JsonElement frame = nested ? json.RootElement.GetProperty("calls")[0] : json.RootElement;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.GetProperty("error").GetString(), Is.EqualTo("execution reverted"));
            Assert.That(frame.GetProperty("revertReason").GetString(), Is.EqualTo(expected));
            Assert.That(frame.GetProperty("output").GetString(), Is.EqualTo(output.ToHexString(withZeroX: true)));
        }
    }

    [Test]
    public void Decoded_revert_reasons_count_toward_the_shared_budget([Values] bool nested)
    {
        const int abiWordLength = 32;
        string reason = new('r', abiWordLength);
        int selectorLength = TransactionSubstate.ErrorFunctionSelector.Length;
        int stringDataOffset = selectorLength + 2 * abiWordLength;
        byte[] output = new byte[stringDataOffset + abiWordLength];
        TransactionSubstate.ErrorFunctionSelector.CopyTo(output, 0);
        output[selectorLength + abiWordLength - 1] = abiWordLength;
        output[stringDataOffset - 1] = (byte)reason.Length;
        Encoding.ASCII.GetBytes(reason).CopyTo(output, stringDataOffset);
        long reasonBytes = reason.Length * sizeof(char);
        long expected = nested
            ? 2 * NativeCallTracer.CallFrameRetainedBytes + output.Length + reasonBytes
            : NativeCallTracer.CallFrameRetainedBytes + output.Length + reasonBytes;
        TraceDataBudget budget = new(expected);
        GethTraceOptions options = GetGethTraceOptions(null) with { NativeTraceDataBudget = budget };
        using NativeCallTracer tracer = new(Build.A.Transaction.WithGasLimit(100000).TestObject, CancunSpec, options);
        tracer.ReportAction(79000, 0, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        if (nested)
            tracer.ReportAction(50000, 0, TestItem.AddressB, TestItem.AddressC, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        tracer.ReportActionRevert(40000, output);
        if (nested)
            tracer.ReportActionEnd(60000, ReadOnlyMemory<byte>.Empty);
        else
            tracer.MarkAsFailed(TestItem.AddressB, new GasConsumed(39000, 39000), output, TransactionSubstate.GetErrorMessage(output));

        Assert.That(budget.Used, Is.EqualTo(expected));
    }

    [Test]
    public void Call_tracer_omits_empty_decoded_revert_reason([Values] bool nested, [Values("", " ", "reason")] string reason)
    {
        const int abiWordLength = 32;
        int selectorLength = TransactionSubstate.ErrorFunctionSelector.Length;
        int stringDataOffset = selectorLength + 2 * abiWordLength;
        byte[] output = new byte[stringDataOffset + (reason.Length == 0 ? 0 : abiWordLength)];
        TransactionSubstate.ErrorFunctionSelector.CopyTo(output, 0);
        output[selectorLength + abiWordLength - 1] = abiWordLength;
        output[stringDataOffset - 1] = (byte)reason.Length;
        Encoding.ASCII.GetBytes(reason).CopyTo(output, stringDataOffset);
        Transaction tx = Build.A.Transaction.WithGasLimit(100000).TestObject;
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(null));
        tracer.ReportAction(79000, 0, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        if (nested)
            tracer.ReportAction(50000, 0, TestItem.AddressB, TestItem.AddressC, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        tracer.ReportActionRevert(40000, output);
        if (nested)
            tracer.ReportActionEnd(60000, ReadOnlyMemory<byte>.Empty);
        else
            tracer.MarkAsFailed(TestItem.AddressB, new GasConsumed(39000, 39000), output, TransactionSubstate.GetErrorMessage(output));
        using GethLikeTxTrace trace = tracer.BuildResult();
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(trace.CustomTracerResult!.Value, SerializerOptions));
        JsonElement frame = nested ? json.RootElement.GetProperty("calls")[0] : json.RootElement;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.GetProperty("error").GetString(), Is.EqualTo("execution reverted"));
            Assert.That(frame.GetProperty("output").GetString(), Is.EqualTo(output.ToHexString(withZeroX: true)));
            Assert.That(frame.TryGetProperty("revertReason", out JsonElement decoded), Is.EqualTo(reason.Length != 0));
            if (reason.Length != 0)
                Assert.That(decoded.GetString(), Is.EqualTo(reason));
        }
    }

    [Test]
    public void Call_tracer_records_insufficient_balance_attempt(
        [Values(null, WithLog, OnlyTopCall)] string? config,
        [Values(Instruction.CALL, Instruction.CALLCODE)] Instruction opcode,
        [Values] bool withInput)
    {
        string memorySetup = withInput ? "63deadbeef600052600060006004601c" : "6000600060006000";
        byte[] code = Bytes.FromHexString(memorySetup + "7fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff73000000000000000000000000000000000000beef61ffff" + ((byte)opcode).ToString("x2") + "00");
        using JsonDocument result = JsonDocument.Parse(ExecuteCallTrace(code, config));
        JsonElement root = result.RootElement;
        Assert.That(root.TryGetProperty("error", out _), Is.False);
        bool hasCalls = root.TryGetProperty("calls", out JsonElement calls);
        Assert.That(hasCalls, Is.EqualTo(config != OnlyTopCall));
        if (!hasCalls) return;

        Assert.That(calls.GetArrayLength(), Is.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls[0].GetProperty("error").GetString(), Is.EqualTo("insufficient balance for transfer"));
            Assert.That(calls[0].GetProperty("gasUsed").GetString(), Is.EqualTo("0x0"));
            Assert.That(calls[0].GetProperty("type").GetString(), Is.EqualTo(opcode.ToString()));
            Assert.That(calls[0].GetProperty("input").GetString(), Is.EqualTo(withInput ? "0xdeadbeef" : "0x"));
            Assert.That(calls[0].GetProperty("to").GetString(), Is.EqualTo("0x000000000000000000000000000000000000beef"));
        }
    }

    [Test]
    public void Depth_rejected_frame_preserves_call_type_and_value(
        [Values(ExecutionType.CALL, ExecutionType.CALLCODE, ExecutionType.DELEGATECALL, ExecutionType.STATICCALL)] ExecutionType callType,
        [Values(null, OnlyTopCall)] string? config)
    {
        Transaction tx = Build.A.Transaction.WithGasLimit(100000).TestObject;
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(config));
        tracer.ReportAction(79000, 1, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        tracer.ReportRejectedAction(10000, 10000, 1, TestItem.AddressB, TestItem.AddressC, ReadOnlyMemory<byte>.Empty, callType, EvmExceptionType.CallDepthExceeded);
        tracer.ReportActionEnd(70000, ReadOnlyMemory<byte>.Empty);
        using GethLikeTxTrace trace = tracer.BuildResult();
        NativeCallTracerCallFrame root = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value!;
        Assert.That(root.Calls, Has.Count.EqualTo(config == OnlyTopCall ? 0 : 1));
        if (config == OnlyTopCall) return;

        NativeCallTracerCallFrame child = root.Calls[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(child.Type, Is.EqualTo(callType.ToInstruction()));
            Assert.That(child.Error, Is.EqualTo("max call depth exceeded"));
            Assert.That(child.GasUsed, Is.Zero);
            Assert.That(child.Gas, Is.EqualTo(10000));
            Assert.That(child.Value, callType == ExecutionType.STATICCALL ? Is.Null : Is.EqualTo((UInt256)1));
        }
    }

    [Test]
    public void Call_tracer_records_depth_rejection(
        [Values(Instruction.CALL, Instruction.CALLCODE, Instruction.DELEGATECALL, Instruction.STATICCALL)] Instruction opcode)
    {
        Prepare call = opcode switch
        {
            Instruction.CALL => Prepare.EvmCode.Call(TestItem.AddressC, 50000),
            Instruction.CALLCODE => Prepare.EvmCode.CallCode(TestItem.AddressC, 50000),
            Instruction.DELEGATECALL => Prepare.EvmCode.DelegateCall(TestItem.AddressC, 50000),
            Instruction.STATICCALL => Prepare.EvmCode.StaticCall(TestItem.AddressC, 50000),
            _ => throw new ArgumentOutOfRangeException(nameof(opcode), opcode, null)
        };
        byte[] code = call.Op(Instruction.POP).STOP().Done;
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000, code);
        ExecutionEnvironment env = ExecutionEnvironment.Rent(
            new CodeInfo(code),
            executingAccount: Recipient,
            caller: Sender,
            codeSource: Recipient,
            callDepth: VirtualMachineStatics.MaxCallDepth,
            value: UInt256.Zero,
            inputData: ReadOnlyMemory<byte>.Empty);
        EthereumGasPolicy gas = new() { Value = 1_000_000 };
        StackAccessTracker accessTracker = new();
        using VmState<EthereumGasPolicy> vmState = VmState<EthereumGasPolicy>.RentTopLevel(
            gas,
            ExecutionType.CALL,
            env,
            in accessTracker,
            Snapshot.Empty);
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(null));
        Machine.SetBlockExecutionContext(new BlockExecutionContext(block.Header, CancunSpec));
        Machine.SetTxExecutionContext(new TxExecutionContext(Sender, CodeInfoRepository, null, UInt256.Zero));

        Machine.ExecuteTransaction<OffFlag>(vmState, TestState, tracer);
        using GethLikeTxTrace result = tracer.BuildResult();
        NativeCallTracerCallFrame root = (NativeCallTracerCallFrame)result.CustomTracerResult!.Value!;
        NativeCallTracerCallFrame rejected = root.Calls![0];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejected.Type, Is.EqualTo(opcode), "type");
            Assert.That(rejected.Error, Is.EqualTo("max call depth exceeded"), "error");
            Assert.That(rejected.Gas, Is.EqualTo(50000UL), "gas");
            Assert.That(rejected.GasUsed, Is.Zero, "gasUsed");
        }
    }

    [Test]
    public void Rejected_call_preserves_parent_logs_and_following_sibling([Values] bool nested, [Values] bool wrapped)
    {
        byte[] rejectedCall = Bytes.FromHexString("60006000600060007fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff73000000000000000000000000000000000000beef61fffff150");
        byte[] body = [.. Prepare.EvmCode.Log(0, 0).Done, .. rejectedCall,
            .. Prepare.EvmCode.Log(0, 0).Call(TestItem.AddressD, 1000).STOP().Done];
        TestState.CreateAccount(TestItem.AddressC, 0);
        TestState.InsertCode(TestItem.AddressC, body, Spec);
        byte[] code = nested ? Prepare.EvmCode.Call(TestItem.AddressC, 70000).STOP().Done : body;

        using JsonDocument result = JsonDocument.Parse(ExecuteCallTrace(code, WithLog, wrapped));
        JsonElement parent = nested ? result.RootElement.GetProperty("calls")[0] : result.RootElement;
        JsonElement calls = parent.GetProperty("calls");
        Assert.That(calls.GetArrayLength(), Is.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parent.TryGetProperty("error", out _), Is.False);
            Assert.That(calls[0].GetProperty("error").GetString(), Is.EqualTo("insufficient balance for transfer"));
            Assert.That(calls[1].TryGetProperty("error", out _), Is.False);
            Assert.That(parent.GetProperty("logs")[0].GetProperty("position").GetString(), Is.EqualTo("0x0"));
            Assert.That(parent.GetProperty("logs")[1].GetProperty("position").GetString(), Is.EqualTo("0x1"));
        }
    }

    [Test]
    public void Call_tracer_does_not_request_opcode_capture([Values] bool enableCapture)
    {
        Transaction tx = Build.A.Transaction.TestObject;
        GethTraceOptions options = GetGethTraceOptions(WithLog) with
        {
            DisableStack = !enableCapture,
            DisableStorage = !enableCapture,
            EnableMemory = enableCapture,
            EnableReturnData = enableCapture
        };
        using NativeCallTracer tracer = new(tx, CancunSpec, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.IsTracingInstructions, Is.False);
            Assert.That(tracer.IsTracingStack, Is.False);
            Assert.That(tracer.IsTracingOpLevelStorage, Is.False);
            Assert.That(tracer.IsTracingMemory, Is.False);
            Assert.That(tracer.IsTracingReturnData, Is.False);
            Assert.That(tracer.IsTracingActions, Is.True);
            Assert.That(tracer.IsTracingLogs, Is.True);
        }
    }

    [Test]
    public void Call_trace_log_indices_include_hidden_children_and_discard_reverts([Values] bool onlyTopCall, [Values] bool childReverts)
    {
        byte[] childCode = childReverts
            ? Prepare.EvmCode.Log(0, 0).Log(0, 0).Revert(0, 0).Done
            : Prepare.EvmCode.Log(0, 0).Log(0, 0).STOP().Done;
        TestState.CreateAccount(TestItem.AddressC, 0);
        TestState.InsertCode(TestItem.AddressC, childCode, Spec);
        byte[] code = Prepare.EvmCode.Log(0, 0).Call(TestItem.AddressC, 30000).Log(0, 0).STOP().Done;

        using JsonDocument trace = JsonDocument.Parse(ExecuteCallTrace(code, onlyTopCall ? WithLogAndOnlyTopCall : WithLog));
        JsonElement root = trace.RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.GetProperty("logs")[0].GetProperty("index").GetString(), Is.EqualTo("0x0"));
            Assert.That(root.GetProperty("logs")[1].GetProperty("index").GetString(), Is.EqualTo(childReverts ? "0x1" : "0x3"));
            if (!onlyTopCall && !childReverts)
            {
                Assert.That(root.GetProperty("calls")[0].GetProperty("logs")[0].GetProperty("index").GetString(), Is.EqualTo("0x1"));
                Assert.That(root.GetProperty("calls")[0].GetProperty("logs")[1].GetProperty("index").GetString(), Is.EqualTo("0x2"));
            }
        }
    }

    private static TestCaseData[] OpcodeFaultCases =>
    [
        new("6000600060006000600173000000000000000000000000000000000000beef6000f1", 35000UL, "out of gas", 36600UL),
        new("6000600060006000600073000000000000000000000000000000000000beef6000f1", 23000UL, "out of gas: out of gas", 100UL),
        new("600060006000600060017300000000000000000000000000000000000056786000f1", 29548UL, "out of gas: out of gas", 100UL),
        new("600060006000600060007300000000000000000000000000000000000056786000f1", 21050UL, "out of gas", 100UL),
        new("6001600055", 23306UL, "out of gas: not enough gas for reentrancy sentry", 0UL),
        new("6001600055", 26000UL, "out of gas", 22100UL),
        new("600061100052", 21100UL, "out of gas", 422UL),
        new("6001600101", 21006UL, "out of gas", 3UL),
        new("60016000600037", 21009UL, "out of gas", 3UL),
        new("60016000600039", 21009UL, "out of gas", 3UL),
        new("6001600060003e", 21009UL, "out of gas", 3UL),
        new("600060006000600060017300000000000000000000000000000000000056786000f2", 29548UL, "out of gas", 11600UL),
        new("600060006000600060017300000000000000000000000000000000000056786040f2", 29548UL, "out of gas", 11664UL),
        new("60006000620100006000600073000000000000000000000000000000000000beef6000f2", 24000UL, "out of gas", 16936UL),
        new("6000600062010000600073000000000000000000000000000000000000beef6000fa", 24000UL, "out of gas", 16936UL),
        new("600060006000600073000000000000000000000000000000000000beef6000fa", 23000UL, "out of gas: out of gas", 100UL),
        new("600060006000600073000000000000000000000000000000000000beef6000f4", 23000UL, "out of gas: out of gas", 100UL)
    ];

    /// <remarks>
    /// As in Geth, the struct loggers report a failing step's cost as zero; the EIP-3155 file tracer keeps the cost
    /// the step could not pay.
    /// </remarks>
    [TestCaseSource(nameof(OpcodeFaultCases))]
    public void Opcode_fault_preserves_error_and_calculated_cost(string bytecode, ulong gasLimit, string expectedError, ulong expectedCost)
    {
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.CancunActivation, gasLimit, Bytes.FromHexString(bytecode));
        GethLikeTxMemoryTracer tracer = new(tx, GethTraceOptions.Default);
        _processor.CallAndRestore(tx, block.Header, tracer);
        using GethLikeTxTrace result = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Entries[^1].Error, Is.EqualTo(expectedError));
            Assert.That(result.Entries[^1].GasCost, Is.Zero);
            Assert.That(result.Gas, Is.EqualTo(gasLimit));
        }

        string? fileError = null;
        ulong fileCost = ulong.MaxValue;
        using GethLikeTxFileTracer fileTracer = new(entry =>
        {
            fileError = entry.Error;
            fileCost = entry.GasCost;
        }, GethTraceOptions.Default);
        _processor.CallAndRestore(tx, block.Header, fileTracer.WithCancellation(CancellationToken.None));
        using GethLikeTxTrace fileResult = fileTracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fileError, Is.EqualTo(expectedError), "file error");
            Assert.That(fileCost, Is.EqualTo(expectedCost), "file gas cost");
        }

        using JsonDocument streamed = ExecuteStreamingTrace(block, tx, GethTraceOptions.Default);
        JsonElement last = streamed.RootElement[streamed.RootElement.GetArrayLength() - 1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(last.GetProperty("error").GetString(), Is.EqualTo(expectedError), "streaming error");
            Assert.That(last.GetProperty("gasCost").GetUInt64(), Is.Zero, "streaming gas cost");
        }
    }

    [TestCaseSource(nameof(OpcodeFaultCases))]
    public void Child_opcode_fault_keeps_diagnostics_and_parent_resumes(string bytecode, ulong gasLimit, string expectedError, ulong _)
    {
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Bytes.FromHexString(bytecode), CancunSpec);
        TestState.Commit(CancunSpec);
        byte[] code = Prepare.EvmCode.Call(TestItem.AddressC, checked((long)gasLimit - 21000)).Op(Instruction.STOP).Done;
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.CancunActivation, 1000000, code);
        GethLikeTxMemoryTracer tracer = new(tx, GethTraceOptions.Default);
        _processor.CallAndRestore(tx, block.Header, tracer.WithCancellation(CancellationToken.None));
        using GethLikeTxTrace result = tracer.BuildResult();
        int faults = 0;
        foreach (GethTxTraceEntry entry in result.Entries)
        {
            if (entry.Error is null) continue;
            faults++;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(entry.Error, Is.EqualTo(expectedError));
                Assert.That(entry.GasCost, Is.Zero);
                Assert.That(entry.Depth, Is.EqualTo(2));
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(faults, Is.EqualTo(1));
            Assert.That(result.Entries[^1].Opcode, Is.EqualTo("STOP"));
            Assert.That(result.Entries[^1].Depth, Is.EqualTo(1));
            Assert.That(result.Entries[^1].Error, Is.Null);
        }
    }

    [TestCase("600160005500", "SSTORE", "out of gas: write protection")]
    [TestCase("ff", "SELFDESTRUCT", "stack underflow (0 <=> 1)")]
    // The MSTORE8 at 0x25ec0 leaves 4922 gas, short of the constant charge Geth takes before write protection.
    [TestCase("5f62025ec05361beefff", "SELFDESTRUCT", "out of gas")]
    // Geth rejects LOG while executing it, so its write protection carries no out-of-gas prefix.
    [TestCase("5f5f5f5fa2", "LOG2", "write protection")]
    [TestCase("5f5f60205fa2", "LOG2", "write protection")]
    public void Static_storage_fault_keeps_dynamic_gas_error(string childCode, string opcode, string error)
    {
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Bytes.FromHexString(childCode), CancunSpec);
        TestState.Commit(CancunSpec);
        byte[] code = Prepare.EvmCode.StaticCall(TestItem.AddressC, 65535).Op(Instruction.STOP).Done;
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000, code);
        GethLikeTxMemoryTracer tracer = new(tx, GethTraceOptions.Default);
        _processor.CallAndRestore(tx, block.Header, tracer);
        using GethLikeTxTrace result = tracer.BuildResult();
        GethTxTraceEntry storage = result.Entries[^2];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.Opcode, Is.EqualTo(opcode));
            Assert.That(storage.Error, Is.EqualTo(error));
            Assert.That(storage.GasCost, Is.Zero);
            Assert.That(result.Failed, Is.False);
            Assert.That(result.Entries[^1].Opcode, Is.EqualTo("STOP"));
        }
    }

    [Test]
    public void File_logger_retains_execution_fault([Values("fe", "600156", "6001600060003e")] string bytecode)
    {
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000, Bytes.FromHexString(bytecode));
        string? lastError = null;
        using GethLikeTxFileTracer tracer = new(entry => lastError = entry.Error, GethTraceOptions.Default);
        _processor.CallAndRestore(tx, block.Header, tracer);
        using GethLikeTxTrace result = tracer.BuildResult();
        Assert.That(lastError, Is.Not.Null.And.Not.Empty);
    }

    private static System.Collections.Generic.IEnumerable<TestCaseData> NonGasOpcodeFaultCases()
    {
        yield return new("fe", 0UL, "invalid opcode: INVALID", 100000UL);
        yield return new("0c", 0UL, "invalid opcode: opcode 0xc not defined", 100000UL);
        yield return new("01", 0UL, "stack underflow (0 <=> 2)", 100000UL);
        yield return new("600156", 0UL, "invalid jump destination", 100000UL);
        yield return new("6001600060003e", 0UL, "return data out of bounds", 100000UL);
        // REVERT is not an exceptional halt, so it keeps its cost and has no error.
        yield return new("60206000fd", 3UL, null, 100000UL);
        yield return new("fe", 0UL, "invalid opcode: INVALID", 21000UL);
        yield return new("fe", 0UL, "invalid opcode: INVALID", 21009UL);
        yield return new("600101", 0UL, "stack underflow (1 <=> 2)", 100000UL);
        yield return new("600160006110003e", 0UL, "out of gas", 21100UL);
        yield return new("600160006110003e", 0UL, "return data out of bounds", 22000UL);
    }

    [TestCaseSource(nameof(NonGasOpcodeFaultCases))]
    public void Opcode_fault_matches_struct_logger_callback_phase(string bytecode, ulong cost, string? error, ulong gasLimit)
    {
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.PragueActivation, gasLimit, Bytes.FromHexString(bytecode));
        GethLikeTxMemoryTracer tracer = new(tx, GethTraceOptions.Default);
        _processor.CallAndRestore(tx, block.Header, tracer);
        using GethLikeTxTrace result = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Entries[^1].GasCost, Is.EqualTo(cost));
            Assert.That(result.Entries[^1].Error, Is.EqualTo(error));
            Assert.That(result.Failed, Is.True);
        }

        using JsonDocument streamed = ExecuteStreamingTrace(block, tx, GethTraceOptions.Default);
        JsonElement last = streamed.RootElement[streamed.RootElement.GetArrayLength() - 1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(last.GetProperty("gasCost").GetUInt64(), Is.EqualTo(cost), "streaming gas cost");
            Assert.That(last.TryGetProperty("error", out JsonElement streamedError) ? streamedError.GetString() : null,
                Is.EqualTo(error), "streaming error");
        }
    }

    private static System.Collections.Generic.IEnumerable<TestCaseData> StorageOpcodeCases()
    {
        foreach (TestCaseData scenario in StorageOpcodeScenarios())
            foreach (bool disableStack in new[] { false, true })
                yield return new TestCaseData([.. scenario.Arguments, disableStack]);
    }

    private static System.Collections.Generic.IEnumerable<TestCaseData> StorageOpcodeScenarios()
    {
        foreach (ForkActivation activation in new[] { MainnetSpecProvider.CancunActivation, MainnetSpecProvider.PragueActivation })
        {
            yield return new TestCaseData(activation, "6000600055", 24000UL, 1UL, 0UL, "out of gas");
            yield return new TestCaseData(activation, "6002600055", 24000UL, 1UL, 0UL, "out of gas");
            yield return new TestCaseData(activation, "6001600055", 23307UL, 1UL, 2200UL, null);
            yield return new TestCaseData(activation, "60016000556002600055", 45412UL, 0UL, 0UL, "out of gas: not enough gas for reentrancy sentry");
        }
        foreach (ForkActivation activation in new ForkActivation[] { new(MainnetSpecProvider.IstanbulBlockNumber), new(MainnetSpecProvider.BerlinBlockNumber - 1), new(MainnetSpecProvider.BerlinBlockNumber) })
        {
            yield return new TestCaseData(activation, "6000600055", 24000UL, 1UL, 0UL, "out of gas");
            yield return new TestCaseData(activation, "6002600055", 24000UL, 1UL, 0UL, "out of gas");
        }
    }

    [TestCaseSource(nameof(StorageOpcodeCases))]
    public void Storage_opcode_reports_cost_and_error(ForkActivation activation, string bytecode, ulong gasLimit, ulong initialValue, ulong expectedCost, string? expectedError, bool disableStack)
    {
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(activation);
        TestState.CreateAccount(Recipient, 1.Ether);
        TestState.Set(new StorageCell(Recipient, 0), (Nethermind.Int256.UInt256)initialValue);
        TestState.Commit(spec);
        (Block block, Transaction tx) = PrepareTx(activation, gasLimit, Bytes.FromHexString(bytecode));
        GethLikeTxMemoryTracer tracer = new(tx, GethTraceOptions.Default with { DisableStack = disableStack });
        _processor.CallAndRestore(tx, block.Header, new CompositeTxTracer(NullTxTracer.Instance, tracer.WithCancellation(CancellationToken.None)));
        using GethLikeTxTrace result = tracer.BuildResult();
        GethTxTraceEntry? lastStorage = null;
        foreach (GethTxTraceEntry entry in result.Entries)
            if (entry.Opcode == "SSTORE") lastStorage = entry;
        Assert.That(lastStorage, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lastStorage!.GasCost, Is.EqualTo(expectedCost));
            Assert.That(lastStorage.Error, Is.EqualTo(expectedError));
            ulong expectedValue = bytecode switch
            {
                "6000600055" => 0,
                "6001600055" => 1,
                _ => 2
            };
            using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(result, SerializerOptions));
            JsonElement storageEntry = json.RootElement.GetProperty("structLogs")[result.Entries.IndexOf(lastStorage)];
            bool hasStorage = storageEntry.TryGetProperty("storage", out JsonElement storage);
            Assert.That(hasStorage, Is.EqualTo(expectedError is null));
            if (hasStorage)
                Assert.That(storage.GetProperty("0x" + new string('0', 64)).GetString(), Is.EqualTo("0x" + expectedValue.ToString("x64")));
            Assert.That(lastStorage.Refund, Is.Null, "the counter before the SSTORE");
        }

        using JsonDocument streamed = ExecuteStreamingTrace(block, tx, GethTraceOptions.Default with { DisableStack = disableStack });
        using JsonDocument expected = JsonDocument.Parse(JsonSerializer.Serialize(result, SerializerOptions));
        Assert.That(JsonElement.DeepEquals(streamed.RootElement, expected.RootElement.GetProperty("structLogs")), Is.True);
    }

    private JsonDocument ExecuteStreamingTrace(Block block, Transaction tx, GethTraceOptions options)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            using GethLikeTxDirectStreamingTracer streamingTracer = new(tx, options, writer, null, CancellationToken.None);
            writer.WriteStartArray();
            using CompositeTxTracer executionTracer = new(NullTxTracer.Instance, streamingTracer.WithCancellation(CancellationToken.None));
            _processor.CallAndRestore(tx, block.Header, executionTracer);
            using GethLikeTxTrace result = streamingTracer.BuildResult();
            writer.WriteEndArray();
            writer.Flush();
        }
        return JsonDocument.Parse(buffer.WrittenMemory);
    }

    private static System.Collections.Generic.IEnumerable<TestCaseData> OutOfGasTraceCases()
    {
        (string Code, ulong Gas, string CancunError, string PragueError)[] cases =
        [
            ("600060006420000000006000600073000000000000000000000000000000000000beef6000f1", 31000UL, "out of gas: gas uint64 overflow", "out of gas: gas uint64 overflow"),
            ("6000600060017fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff600073000000000000000000000000000000000000beef6000f1", 31000UL, "gas uint64 overflow", "gas uint64 overflow"),
            ("6000600060006000600173000000000000000000000000000000000000beef6000f1", 35000UL, "out of gas", "out of gas: out of gas"),
            ("6000600060006000600073000000000000000000000000000000000000beef6000f1", 23000UL, "out of gas: out of gas", "out of gas: out of gas"),
            ("600060006000600060017300000000000000000000000000000000000056786000f1", 29548UL, "out of gas: out of gas", "out of gas: out of gas"),
            ("600060006000600060007300000000000000000000000000000000000056786000f1", 21050UL, "out of gas", "out of gas"),
            ("6001600055", 23306UL, "out of gas: not enough gas for reentrancy sentry", "out of gas: not enough gas for reentrancy sentry"),
            ("6001600055", 26000UL, "out of gas", "out of gas"),
            ("600061100052", 21100UL, "out of gas", "out of gas"),
            ("6001600101", 21006UL, "out of gas", "out of gas"),
            ("60006000620100006000600073000000000000000000000000000000000000beef6000f1", 24000UL, "out of gas: out of gas", "out of gas: out of gas"),
            ("60006000620100006000600073000000000000000000000000000000000000beef6000f2", 24000UL, "out of gas", "out of gas: out of gas"),
            ("6000600062010000600073000000000000000000000000000000000000beef6000fa", 24000UL, "out of gas", "out of gas: out of gas"),
            ("600060006000600060017300000000000000000000000000000000000056786000f2", 29548UL, "out of gas", "out of gas: out of gas"),
            ("600060006000600073000000000000000000000000000000000000beef6000fa", 23000UL, "out of gas: out of gas", "out of gas: out of gas"),
            ("600060006000600073000000000000000000000000000000000000beef6000f4", 23000UL, "out of gas: out of gas", "out of gas: out of gas")
        ];
        foreach ((string code, ulong gas, string cancunError, string pragueError) in cases)
        {
            yield return new TestCaseData(code, gas, cancunError, MainnetSpecProvider.CancunActivation);
            yield return new TestCaseData(code, gas, pragueError, MainnetSpecProvider.PragueActivation);
        }
        yield return new TestCaseData("600060006000600060017300000000000000000000000000000000000056786000f1", 29548UL, "out of gas: out of gas", new ForkActivation(MainnetSpecProvider.IstanbulBlockNumber));
        yield return new TestCaseData("600060006000600060017300000000000000000000000000000000000056786000f2", 29548UL, "out of gas", new ForkActivation(MainnetSpecProvider.IstanbulBlockNumber));
        yield return new TestCaseData("6001600055", 23306UL, "out of gas", new ForkActivation(MainnetSpecProvider.IstanbulBlockNumber - 1));
        yield return new TestCaseData("6001600055", 23306UL, "out of gas: not enough gas for reentrancy sentry", new ForkActivation(MainnetSpecProvider.IstanbulBlockNumber));
    }

    [TestCaseSource(nameof(OutOfGasTraceCases))]
    public void Call_trace_preserves_out_of_gas_reason(string bytecode, ulong gasLimit, string expectedError, ForkActivation activation) =>
        AssertCallGasError(Bytes.FromHexString(bytecode), gasLimit, activation, expectedError);

    private void AssertCallGasError(byte[] code, ulong gasLimit, ForkActivation activation, string expectedError)
    {
        (Block block, Transaction tx) = PrepareTx(activation, gasLimit, code);
        using NativeCallTracer tracer = new(tx, MainnetSpecProvider.Instance.GetSpec(activation), GetGethTraceOptions(null));
        _processor.CallAndRestore(tx, block.Header, tracer);
        using GethLikeTxTrace result = tracer.BuildResult();
        using JsonDocument trace = JsonDocument.Parse(JsonSerializer.Serialize(result.CustomTracerResult?.Value, SerializerOptions));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.RootElement.GetProperty("error").GetString(), Is.EqualTo(expectedError));
            Assert.That(trace.RootElement.GetProperty("gasUsed").GetString(), Is.EqualTo($"0x{gasLimit:x}"));
        }
    }

    [Test]
    public void Call_trace_preserves_delegation_gas_error([Values] bool warm)
    {
        Address delegatedAccount = new("0x000000000000000000000000000000000000beef");
        Address target = warm ? TestItem.AddressA : new Address("0x000000000000000000000000000000000000abcd");
        TestState.CreateAccount(delegatedAccount, 0);
        TestState.InsertCode(delegatedAccount, Bytes.FromHexString("ef0100" + target.ToString()[2..]), Spec);
        ulong gasLimit = warm ? 23650UL : 24000UL;
        byte[] code = Bytes.FromHexString("6000600060006000600073000000000000000000000000000000000000beef6000f1");
        AssertCallGasError(code, gasLimit, MainnetSpecProvider.PragueActivation, "out of gas: out of gas");
    }

    [Test]
    public void Call_trace_error_details_stay_in_failed_child([Values] bool onlyTopCall, [Values] bool parentReverts, [Values] bool wrapped)
    {
        byte[] childCode = Bytes.FromHexString("6001600055");
        TestState.CreateAccount(TestItem.AddressC, 0);
        TestState.InsertCode(TestItem.AddressC, childCode, Spec);
        byte[] code = parentReverts
            ? Prepare.EvmCode.Call(TestItem.AddressC, 2306).Op(Instruction.POP).Revert(0, 0).Done
            : Prepare.EvmCode.Call(TestItem.AddressC, 2306).Op(Instruction.POP).STOP().Done;
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000, code);
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(onlyTopCall ? OnlyTopCall : null));
        using CompositeTxTracer composite = new(tracer, new GasCheckpointTracer());
        using CancellationTxTracer cancellation = new(composite);
        _processor.CallAndRestore(tx, block.Header, wrapped ? cancellation : tracer);
        using GethLikeTxTrace result = tracer.BuildResult();
        using JsonDocument trace = JsonDocument.Parse(JsonSerializer.Serialize(result.CustomTracerResult?.Value, SerializerOptions));
        JsonElement root = trace.RootElement;

        using (Assert.EnterMultipleScope())
        {
            if (parentReverts)
                Assert.That(root.GetProperty("error").GetString(), Is.EqualTo("execution reverted"));
            else
                Assert.That(root.TryGetProperty("error", out _), Is.False);
            if (onlyTopCall)
                Assert.That(root.TryGetProperty("calls", out _), Is.False);
            else
                Assert.That(root.GetProperty("calls")[0].GetProperty("error").GetString(),
                    Is.EqualTo("out of gas: not enough gas for reentrancy sentry"));
        }
    }

    [Test]
    public void Call_trace_decodes_revert_reasons_from_revert_data(
        [Values("réverted ✓", "a\nb\tc", "0xdead", TransactionSubstate.Revert)] string reason,
        [Values(32, 64)] int offset, [Values] bool nested) =>
        Assert.That(TraceRevertReason(TransactionSubstateTests.ErrorStringPayload(reason, offset), nested), Is.EqualTo(reason));

    // Undecodable data also leaves the error text "revert", but sets no reason.
    [Test]
    public void Call_trace_sets_no_revert_reason_for_undecodable_revert_data([Values] bool nested) =>
        Assert.That(TraceRevertReason(Bytes.FromHexString("deadbeef" + new string('0', 64)), nested), Is.Null);

    private string? TraceRevertReason(byte[] payload, bool nested)
    {
        byte[] revertCode = Prepare.EvmCode.StoreDataInMemory(0, payload).Revert(payload.Length, 0).Done;
        byte[] code = revertCode;
        if (nested)
        {
            TestState.CreateAccount(TestItem.AddressC, 0);
            TestState.InsertCode(TestItem.AddressC, revertCode, Spec);
            code = Prepare.EvmCode.Call(TestItem.AddressC, 50000).STOP().Done;
        }

        using JsonDocument trace = JsonDocument.Parse(ExecuteCallTrace(code));
        JsonElement frame = nested ? trace.RootElement.GetProperty("calls")[0] : trace.RootElement;
        return frame.TryGetProperty("revertReason", out JsonElement decoded) ? decoded.GetString() : null;
    }

    private static TestCaseData[] ActionDiagnosticCompositionCases =>
    [
        new("01", 100000UL, "stack underflow (0 <=> 2)"),
        new("600160006110003e", 21100UL, "out of gas"),
        new("600101", 100000UL, "stack underflow (1 <=> 2)"),
        new("60016001f1", 100000UL, "stack underflow (2 <=> 7)"),
        new("5f5f5f5f5f5ff1", 100000UL, "stack underflow (6 <=> 7)"),
        new("5f5f5f5f5f5ff2", 100000UL, "stack underflow (6 <=> 7)"),
        new("56", 100000UL, "stack underflow (0 <=> 1)"),
        new("60016000680100000000000000003e", 100000UL, "gas uint64 overflow"),
        new("6001600067ffffffffffffffff3e", 100000UL, "gas uint64 overflow"),
        new("68010000000000000000600060003e", 100000UL, "gas uint64 overflow"),
        new("600160006420000000003e", 100000UL, "out of gas: gas uint64 overflow"),
        new("60016000637fffffdf3e", 100000UL, "out of gas"),
        new("60016000637fffffe03e", 100000UL, "out of gas"),
        new("6001600063800000003e", 100000UL, "out of gas"),
        new("6001600063800000003e", 10000000000000UL, "return data out of bounds"),
        new("6000600063800000003e", 100000UL, null),
        new("6001600060003e", 100000UL, "return data out of bounds"),
        new("60006001680100000000000000003e", 100000UL, "return data out of bounds"),
        new("60006000680100000000000000003e", 100000UL, null)
    ];

    private static System.Collections.Generic.IEnumerable<TestCaseData> PartialPopUnderflowCases()
    {
        foreach (Instruction opcode in new[] { Instruction.CALL, Instruction.CALLCODE, Instruction.DELEGATECALL, Instruction.STATICCALL, Instruction.EXTCODECOPY, Instruction.CREATE2,
                     Instruction.KECCAK256, Instruction.EXP, Instruction.BLOCKHASH, Instruction.BLOBHASH, Instruction.MCOPY, Instruction.LOG4, Instruction.SELFDESTRUCT })
        {
            int required = opcode switch
            {
                Instruction.CALL or Instruction.CALLCODE => 7,
                Instruction.DELEGATECALL or Instruction.STATICCALL or Instruction.LOG4 => 6,
                Instruction.KECCAK256 or Instruction.EXP => 2,
                Instruction.BLOCKHASH or Instruction.BLOBHASH or Instruction.SELFDESTRUCT => 1,
                Instruction.MCOPY => 3,
                _ => 4
            };
            for (int depth = 0; depth < required; depth++)
                yield return new TestCaseData(opcode, depth, required);
        }
    }

    [TestCaseSource(nameof(PartialPopUnderflowCases))]
    public void Partial_pop_underflow_diagnostics_preserve_initial_depth(Instruction opcode, int depth, int required)
    {
        Prepare code = Prepare.EvmCode;
        for (int i = 0; i < depth; i++) code.PushData(0);
        Call_trace_diagnostics_do_not_depend_on_opcode_tracer(code.Op(opcode).Done.ToHexString(), 100000UL,
            $"stack underflow ({depth} <=> {required})");
    }

    [TestCaseSource(nameof(ActionDiagnosticCompositionCases))]
    public void Call_trace_diagnostics_do_not_depend_on_opcode_tracer(string bytecode, ulong gasLimit, string? expectedError)
    {
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.PragueActivation, gasLimit, Bytes.FromHexString(bytecode));
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(MainnetSpecProvider.PragueActivation);
        using NativeCallTracer standalone = new(tx, spec, GetGethTraceOptions(null));
        _processor.CallAndRestore(tx, block.Header, standalone);
        using GethLikeTxTrace standaloneResult = standalone.BuildResult();
        string standaloneJson = JsonSerializer.Serialize(standaloneResult.CustomTracerResult?.Value, SerializerOptions);

        using NativeCallTracer composed = new(tx, spec, GetGethTraceOptions(null));
        using CompositeTxTracer executionTracer = new(composed, new GasCheckpointTracer());
        _processor.CallAndRestore(tx, block.Header, executionTracer);
        using GethLikeTxTrace composedResult = composed.BuildResult();
        string composedJson = JsonSerializer.Serialize(composedResult.CustomTracerResult?.Value, SerializerOptions);

        using JsonDocument standaloneTrace = JsonDocument.Parse(standaloneJson);
        using JsonDocument composedTrace = JsonDocument.Parse(composedJson);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(standaloneJson, Is.EqualTo(composedJson));
            Assert.That(standaloneTrace.RootElement.TryGetProperty("error", out JsonElement standaloneError) ? standaloneError.GetString() : null, Is.EqualTo(expectedError));
            Assert.That(composedTrace.RootElement.TryGetProperty("error", out JsonElement composedError) ? composedError.GetString() : null, Is.EqualTo(expectedError));
        }
    }

    /// <summary>Forces the traced dispatch and checks that every action error is preceded by a report of no gas left.</summary>
    private sealed class GasCheckpointTracer : TxTracer
    {
        private ulong _actionGas = ulong.MaxValue;
        public override bool IsTracingInstructions => true;
        public override bool IsTracingActions => true;
        public bool HaltsLeftNoGas { get; private set; } = true;
        public int Errors { get; private set; }
        public int CodeDepositDetails { get; private set; }
        public List<ulong> RemainingGasReports { get; } = [];
        public override void ReportActionRemainingGas(ulong gas)
        {
            RemainingGasReports.Add(gas);
            _actionGas = gas;
        }

        public override void ReportActionErrorDetails(string error)
        {
            if (error == "contract creation code storage out of gas" || error.StartsWith("max code size exceeded", StringComparison.Ordinal)) CodeDepositDetails++;
        }

        public override void ReportActionError(EvmExceptionType evmExceptionType)
        {
            HaltsLeftNoGas &= _actionGas == 0;
            _actionGas = ulong.MaxValue;
            Errors++;
        }
    }

    public enum ChildOutcome { StackUnderflow, InvalidInstruction, InvalidJumpDestination, StackOverflow, StaticCallViolation, PrecompileFailure, OutOfGas, Revert }

    public enum FailedCreate { StackUnderflow, InvalidInstruction, DepositOutOfGas, InvalidDeposit, Revert, ExecutionOutOfGas, Oversize, InvalidDepositOutOfGas }

    public enum TraceDispatch { Untraced, Cancelable, Traced }

    [Test]
    public void Invalid_opcode_action_detail_does_not_change_struct_step(
        [Values(Instruction.INVALID, (Instruction)0x0c, (Instruction)0xe0, Instruction.VOUCH)] Instruction opcode,
        [Values] bool child, [Values] TraceDispatch dispatch) =>
        AssertOpcodeActionDetail(opcode, MainnetSpecProvider.ShanghaiActivation, opcode switch
        {
            Instruction.INVALID => "invalid opcode: INVALID",
            (Instruction)0x0c => "invalid opcode: opcode 0xc not defined",
            // Geth has no name for the draft EIP-8565 VOUCH, which Shanghai does not define.
            Instruction.VOUCH => "invalid opcode: opcode 0xa5 not defined",
            _ => "invalid opcode: RJUMP"
        }, child, dispatch);

    [Test]
    public void Push0_action_detail_respects_active_fork([Values] bool shanghai, [Values] bool child, [Values] TraceDispatch dispatch)
    {
        ForkActivation activation = shanghai
            ? MainnetSpecProvider.ShanghaiActivation
            : new ForkActivation(MainnetSpecProvider.ParisBlockNumber + 1, MainnetSpecProvider.ShanghaiBlockTimestamp - 1);
        AssertOpcodeActionDetail(Instruction.PUSH0, activation, shanghai ? null : "invalid opcode: PUSH0", child, dispatch);
    }

    [Test]
    public void Invalid_opcode_without_execution_gas_preserves_out_of_gas([Values] TraceDispatch dispatch) =>
        AssertOpcodeActionDetail(Instruction.INVALID, MainnetSpecProvider.ShanghaiActivation, "out of gas", false, dispatch, 21000);

    private void AssertOpcodeActionDetail(Instruction opcode, ForkActivation activation, string? expectedError,
        bool child, TraceDispatch dispatch, ulong gasLimit = 100000)
    {
        byte[] code = [(byte)opcode];
        if (child)
        {
            TestState.CreateAccount(TestItem.AddressC, 0);
            TestState.InsertCode(TestItem.AddressC, code, Spec);
            code = Prepare.EvmCode.Call(TestItem.AddressC, (long)ChildGas).Op(Instruction.POP).STOP().Done;
        }

        (Block block, Transaction tx) = PrepareTx(activation, gasLimit, code);
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(activation);
        NativeCallTracer native = new(tx, spec, GetGethTraceOptions(null));
        GethLikeTxMemoryTracer? memory = dispatch == TraceDispatch.Traced ? new(tx, GethTraceOptions.Default) : null;
        OpcodeDetailTracer instructionObserver = new(true, false);
        OpcodeDetailTracer memoryObserver = new(false, true);
        using ITxTracer tracer = dispatch switch
        {
            TraceDispatch.Untraced => native,
            TraceDispatch.Cancelable => native.WithCancellation(CancellationToken.None),
            _ => new CompositeTxTracer(native.WithCancellation(CancellationToken.None), memory!, instructionObserver, memoryObserver)
                .WithCancellation(CancellationToken.None)
        };
        _processor.CallAndRestore(tx, block.Header, tracer);
        using GethLikeTxTrace callResult = native.BuildResult();
        using GethLikeTxTrace? opcodeResult = memory?.BuildResult();
        NativeCallTracerCallFrame root = (NativeCallTracerCallFrame)callResult.CustomTracerResult!.Value!;
        NativeCallTracerCallFrame frame = child ? root.Calls.AssertSingle() : root;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.Error, Is.EqualTo(expectedError), "native frame error");
            Assert.That(instructionObserver.Details, Is.Zero, "instruction tracers do not receive action-only opcode details");
            Assert.That(memoryObserver.Details, Is.Zero, "memory tracers do not receive action-only opcode details");
            Assert.That(frame.To, Is.EqualTo(child ? TestItem.AddressC : tx.To), "failing frame target");
            if (child)
            {
                Assert.That(root.Error, Is.Null, "the caller survives the child's failure");
                Assert.That(frame.Gas, Is.EqualTo(ChildGas), "forwarded gas");
                Assert.That(frame.GasUsed, expectedError is null ? Is.LessThan(ChildGas) : Is.EqualTo(ChildGas), "child gas used");
            }
        }

        if (opcodeResult is not null)
        {
            // The struct step names a byte by the active fork's opcode set and, as in Geth, gives INVALID no constant
            // cost, so it reports the invalid opcode even where the native frame keeps running out of gas.
            string expectedName = expectedError is null || opcode == Instruction.INVALID
                ? OpcodeJsonNames.GetName(opcode)
                : $"opcode 0x{(byte)opcode:x} not defined";
            string? expectedStepError = expectedError is null ? null : $"invalid opcode: {expectedName}";
            int matchingSteps = 0;
            foreach (GethTxTraceEntry entry in opcodeResult.Entries)
            {
                using (Assert.EnterMultipleScope())
                {
                    if (entry.ProgramCounter == 0 && entry.Depth == (child ? 2 : 1))
                    {
                        matchingSteps++;
                        Assert.That(entry.Opcode, Is.EqualTo(expectedName), "struct step name");
                        Assert.That(entry.Error, Is.EqualTo(expectedStepError), "struct step error");
                        if (expectedError is not null)
                            Assert.That(entry.GasCost, Is.Zero, "invalid opcode step gas cost");
                    }
                    else
                    {
                        Assert.That(entry.Error, Is.Null, $"struct step {entry.ProgramCounter} at depth {entry.Depth}");
                    }
                }
            }
            Assert.That(matchingSteps, Is.EqualTo(1), "the opcode's struct step is present exactly once");
        }
    }

    private sealed class OpcodeDetailTracer : TxTracer
    {
        public int Details { get; private set; }

        public OpcodeDetailTracer(bool instructions, bool memory)
        {
            IsTracingActions = true;
            IsTracingInstructions = instructions;
            IsTracingMemory = memory;
        }

        public override void ReportActionErrorDetails(string error)
        {
            if (error.StartsWith("invalid opcode:", StringComparison.Ordinal)) Details++;
        }
    }

    private const ulong ChildGas = 10000;
    private const ulong RevertGas = 6; // PUSH1 0, PUSH1 0, REVERT

    [Test(Description = "Like geth, a call frame that halts on anything but REVERT reports all its gas as used, while the root reports the transaction's gasUsed")]
    public void Failed_child_frame_reports_gas_used([Values] ChildOutcome outcome, [Values(1, 2)] int depth, [Values] TraceDispatch dispatch)
    {
        Address child = outcome == ChildOutcome.PrecompileFailure ? new Address("0x0000000000000000000000000000000000000009") : TestItem.AddressC;
        // The 1025th push overflows the 1024-item stack.
        byte[] pushes = new byte[1025];
        pushes.AsSpan().Fill((byte)Instruction.PUSH0);
        byte[] childCode = outcome switch
        {
            ChildOutcome.StackUnderflow => [(byte)Instruction.ADD],
            ChildOutcome.InvalidInstruction => [(byte)Instruction.INVALID],
            ChildOutcome.InvalidJumpDestination => Prepare.EvmCode.PushData(0).Op(Instruction.JUMP).Done,
            ChildOutcome.StackOverflow => pushes,
            ChildOutcome.StaticCallViolation => Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Done,
            ChildOutcome.OutOfGas => Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(0).Op(Instruction.JUMP).Done,
            ChildOutcome.Revert => Prepare.EvmCode.Revert(0, 0).Done,
            _ => [] // blake2f rejects an input that is not 213 bytes long
        };
        if (childCode.Length != 0)
        {
            TestState.CreateAccount(child, 0);
            TestState.InsertCode(child, childCode, Spec);
        }

        Prepare callChild = outcome == ChildOutcome.StaticCallViolation
            ? Prepare.EvmCode.StaticCall(child, (long)ChildGas)
            : Prepare.EvmCode.Call(child, (long)ChildGas);
        byte[] code = callChild.Op(Instruction.POP).STOP().Done;
        if (depth == 2)
        {
            TestState.CreateAccount(TestItem.AddressD, 0);
            TestState.InsertCode(TestItem.AddressD, code, Spec);
            code = Prepare.EvmCode.Call(TestItem.AddressD, 50000).Op(Instruction.POP).STOP().Done;
        }

        using GethLikeTxTrace trace = TraceFailedFrame(code, dispatch, outcome == ChildOutcome.Revert ? 0 : 1, out ulong spentGas);
        NativeCallTracerCallFrame root = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value!;
        NativeCallTracerCallFrame frame = depth == 1 ? root.Calls.AssertSingle() : root.Calls.AssertSingle().Calls.AssertSingle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.To, Is.EqualTo(child), "to");
            Assert.That(frame.Gas, Is.EqualTo(ChildGas), "gas");
            Assert.That(frame.GasUsed, Is.EqualTo(outcome == ChildOutcome.Revert ? RevertGas : ChildGas), "gasUsed");
            Assert.That(frame.Error, Is.Not.Null, "error");
            if (outcome == ChildOutcome.Revert)
            {
                Assert.That(frame.Error, Is.EqualTo("execution reverted"), "revert error");
            }

            if (outcome == ChildOutcome.StackOverflow)
            {
                Assert.That(frame.Error, Is.EqualTo("stack limit reached 1024 (1023)"), "stack overflow error");
            }

            if (depth == 2)
            {
                Assert.That(root.Calls[0].Error, Is.Null, "the middle frame survives its child's failure");
            }

            Assert.That(root.GasUsed, Is.EqualTo(spentGas), "the root reports the transaction's gasUsed");
        }
    }

    [Test(Description = "Like geth, a precompile that rejects its input after charging gas fails with its own error")]
    public void Precompile_failure_reports_precompile_error([Values] bool child, [Values] bool enoughGas, [Values] TraceDispatch dispatch)
    {
        ulong gasLimit = child || enoughGas ? 100000UL : 50000UL;
        (Block block, Transaction tx) = PreparePairingFailure(child, enoughGas, gasLimit);
        GasSpentTracer receipt = new();
        _processor.CallAndRestore(tx, block.Header, receipt);

        NativeCallTracer native = new(tx, CancunSpec, GetGethTraceOptions(null));
        GethLikeTxMemoryTracer memory = new(tx, GethTraceOptions.Default);
        using ITxTracer tracer = dispatch switch
        {
            TraceDispatch.Untraced => native,
            TraceDispatch.Cancelable => native.WithCancellation(CancellationToken.None),
            _ => new CompositeTxTracer(native.WithCancellation(CancellationToken.None), memory).WithCancellation(CancellationToken.None)
        };
        _processor.CallAndRestore(tx, block.Header, tracer);
        using GethLikeTxTrace callResult = native.BuildResult();
        using GethLikeTxTrace structResult = memory.BuildResult();
        NativeCallTracerCallFrame root = (NativeCallTracerCallFrame)callResult.CustomTracerResult!.Value!;
        NativeCallTracerCallFrame frame = child ? root.Calls.AssertSingle() : root;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.To, Is.EqualTo(Pairing), "failing frame target");
            Assert.That(frame.Error, Is.EqualTo(enoughGas ? "bad elliptic curve pairing size" : "out of gas"), "precompile error");
            Assert.That(root.GasUsed, Is.EqualTo(receipt.SpentGas), "the root reports the transaction's gasUsed");
            if (child)
            {
                Assert.That(root.Error, Is.Null, "the caller survives the precompile's failure");
                Assert.That(frame.GasUsed, Is.EqualTo(frame.Gas), "a failed precompile consumes all its gas");
            }
            else
            {
                Assert.That(receipt.SpentGas, Is.EqualTo(gasLimit), "a failed root precompile consumes all its gas");
            }
            Assert.That(structResult.Entries.Select(static entry => entry.Error), Is.All.Null, "struct log steps");
        }
    }

    [Test(Description = "A tracer's own exception while it takes a precompile's error is not taken for a precompile fault")]
    public void Precompile_error_tracer_exception_propagates([Values] bool child)
    {
        (Block block, Transaction tx) = PreparePairingFailure(child, enoughGas: true, 100000);

        Assert.Throws<OperationCanceledException>(() => _processor.CallAndRestore(tx, block.Header, new ThrowingActionErrorDetailsTracer()));
    }

    private static readonly Address Pairing = new("0x0000000000000000000000000000000000000008");

    /// <summary>Calls the pairing precompile with one byte, which is not a multiple of its 192-byte input size.</summary>
    /// <remarks>The 45000 base cost is charged before the size check, so 50000 gas reaches the check and 10000 does not.</remarks>
    private (Block block, Transaction tx) PreparePairingFailure(bool child, bool enoughGas, ulong gasLimit)
    {
        byte[] input = [1];
        byte[] code = Prepare.EvmCode.CallWithInput(Pairing, enoughGas ? 50000 : (long)ChildGas, input).Op(Instruction.POP).STOP().Done;
        Transaction? rootCall = child ? null : Build.A.Transaction
            .WithGasLimit(gasLimit)
            .WithGasPrice(1)
            .WithNonce(TestState.GetNonce(Sender))
            .WithData(input)
            .To(Pairing)
            .SignedAndResolved(SenderKey)
            .TestObject;
        return PrepareTx(MainnetSpecProvider.CancunActivation, gasLimit, code, transaction: rootCall);
    }

    private sealed class ThrowingActionErrorDetailsTracer : TxTracer
    {
        public ThrowingActionErrorDetailsTracer() => IsTracingActions = true;

        public override void ReportActionErrorDetails(string error) => throw new OperationCanceledException();
    }

    [Test(Description = "Like geth, a CREATE frame that halts or fails its code deposit reports all its gas as used")]
    public void Failed_create_frame_reports_gas_used([Values] FailedCreate outcome, [Values] TraceDispatch dispatch,
        [Values(Instruction.CREATE, Instruction.CREATE2)] Instruction opcode)
    {
        byte[] initCode = outcome switch
        {
            FailedCreate.StackUnderflow => [(byte)Instruction.ADD],
            FailedCreate.InvalidInstruction => [(byte)Instruction.INVALID],
            FailedCreate.DepositOutOfGas => Prepare.EvmCode.ForInitOf(new byte[1024]).Done,
            FailedCreate.InvalidDeposit => Prepare.EvmCode.ForInitOf([0xEF]).Done,
            FailedCreate.InvalidDepositOutOfGas => DepositInitCode(1024, 0xEF),
            FailedCreate.Oversize => DepositInitCode(checked((int)CancunSpec.MaxCodeSize + 1)),
            FailedCreate.ExecutionOutOfGas => Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(0).Op(Instruction.JUMP).Done,
            _ => Prepare.EvmCode.Revert(0, 0).Done
        };
        Prepare create = opcode == Instruction.CREATE
            ? Prepare.EvmCode.Create(initCode, 0)
            : Prepare.EvmCode.Create2(initCode, new byte[32], 0);
        byte[] code = create.Op(Instruction.POP).STOP().Done;

        using GethLikeTxTrace trace = TraceFailedFrame(code, dispatch, outcome == FailedCreate.Revert ? 0 : 1, out ulong spentGas);
        NativeCallTracerCallFrame root = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value!;
        NativeCallTracerCallFrame frame = root.Calls.AssertSingle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.Type, Is.EqualTo(opcode), "type");
            Assert.That(frame.GasUsed, Is.EqualTo(outcome == FailedCreate.Revert ? RevertGas : frame.Gas), "gasUsed");
            Assert.That(frame.To, Is.Null, "a failed CREATE deploys no contract");
            Assert.That(frame.Output.IsEmpty, Is.True, "failed creation output");
            Assert.That(root.Error, Is.Null, "the parent survives a failed creation");
            if (outcome is FailedCreate.DepositOutOfGas or FailedCreate.InvalidDeposit or FailedCreate.InvalidDepositOutOfGas
                or FailedCreate.Oversize or FailedCreate.ExecutionOutOfGas)
            {
                string expectedError = outcome switch
                {
                    FailedCreate.DepositOutOfGas or FailedCreate.Oversize => "contract creation code storage out of gas",
                    FailedCreate.InvalidDeposit or FailedCreate.InvalidDepositOutOfGas => "invalid code: must not begin with 0xef",
                    _ => "out of gas"
                };
                Assert.That(frame.Error, Is.EqualTo(expectedError), "creation error precedence");
            }
            Assert.That(frame.Error, Is.Not.Null, "error");
            if (outcome == FailedCreate.Revert)
            {
                Assert.That(frame.Error, Is.EqualTo("execution reverted"), "revert error");
            }

            Assert.That(root.GasUsed, Is.EqualTo(spentGas), "the root reports the transaction's gasUsed");
        }
    }

    private static byte[] DepositInitCode(int length, byte firstByte = 0) => Prepare.EvmCode
        .PushData(firstByte).PushData(0).Op(Instruction.MSTORE8)
        .PushData(length).PushData(0).Op(Instruction.RETURN).Done;

    public enum DepositOutcome { EnoughGas, InsufficientGas, InvalidCode, InvalidCodeAndInsufficientGas, Oversize, OversizeAndInvalidCode, OversizeWithDepositGas, ExecutionOutOfGas }

    private static IEnumerable<TestCaseData> RootDepositCases()
    {
        ForkActivation[] forks = [new(0), new(MainnetSpecProvider.HomesteadBlockNumber), MainnetSpecProvider.CancunActivation, MainnetSpecProvider.OsakaActivation];
        foreach (ForkActivation activation in forks)
        {
            foreach (TraceDispatch dispatch in Enum.GetValues<TraceDispatch>())
            {
                yield return new TestCaseData(activation, DepositOutcome.EnoughGas, dispatch);
                yield return new TestCaseData(activation, DepositOutcome.InsufficientGas, dispatch);
            }
        }
        foreach (DepositOutcome outcome in new[] { DepositOutcome.InvalidCode, DepositOutcome.InvalidCodeAndInsufficientGas, DepositOutcome.Oversize, DepositOutcome.OversizeAndInvalidCode, DepositOutcome.ExecutionOutOfGas })
        {
            foreach (TraceDispatch dispatch in Enum.GetValues<TraceDispatch>())
            {
                yield return new TestCaseData(MainnetSpecProvider.CancunActivation, outcome, dispatch);
            }
        }
        foreach (ForkActivation activation in new[] { MainnetSpecProvider.CancunActivation, MainnetSpecProvider.AmsterdamActivation })
        {
            yield return new TestCaseData(activation, DepositOutcome.OversizeWithDepositGas, TraceDispatch.Traced);
        }
        // Leaves exactly the 200 * 24577 deposit gas after RETURN; one less cannot pay for it.
        yield return new TestCaseData(MainnetSpecProvider.CancunActivation, DepositOutcome.OversizeWithDepositGas, TraceDispatch.Traced, 4_972_019UL);
        yield return new TestCaseData(MainnetSpecProvider.CancunActivation, DepositOutcome.Oversize, TraceDispatch.Traced, 4_972_018UL);
    }

    [TestCaseSource(nameof(RootDepositCases))]
    public void Root_create_code_deposit_diagnostic(ForkActivation activation, DepositOutcome outcome, TraceDispatch dispatch,
        ulong? gasLimitOverride = null)
    {
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(activation);
        int length = outcome switch
        {
            DepositOutcome.InsufficientGas or DepositOutcome.InvalidCodeAndInsufficientGas => 1024,
            DepositOutcome.Oversize or DepositOutcome.OversizeAndInvalidCode or DepositOutcome.OversizeWithDepositGas => checked((int)spec.MaxCodeSize + 1),
            _ => 1
        };
        byte[] initCode = outcome == DepositOutcome.ExecutionOutOfGas
            ? Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(0).Op(Instruction.JUMP).Done
            : DepositInitCode(length, outcome is DepositOutcome.InvalidCode or DepositOutcome.InvalidCodeAndInsufficientGas or DepositOutcome.OversizeAndInvalidCode ? (byte)0xEF : (byte)0);
        // 1024 bytes require 204800 deposit gas; this budget comfortably executes the short initcode,
        // but cannot pay that deposit. The one-byte control requires only 200 deposit gas. Before Amsterdam, about 4.9M
        // gas pays for an oversized deposit, so only its size fails it; from Amsterdam on, the size is checked first.
        ulong gasLimit = gasLimitOverride ?? (outcome == DepositOutcome.OversizeWithDepositGas ? 6_000_000UL : 100_000UL);
        (Block block, Transaction tx) = PrepareInitTx(activation, gasLimit, initCode);
        Address address = ContractAddress.From(Sender, TestState.GetNonce(Sender));
        GasSpentTracer receipt = new();
        _processor.CallAndRestore(tx, block.Header, receipt);
        using GethLikeTxMemoryTracer baseline = new(tx, GethTraceOptions.Default);
        _processor.CallAndRestore(tx, block.Header, baseline);
        using GethLikeTxTrace expectedStruct = baseline.BuildResult();

        NativeCallTracer native = new(tx, spec, GetGethTraceOptions(null));
        using GethLikeTxMemoryTracer memory = new(tx, GethTraceOptions.Default);
        using ITxTracer tracer = dispatch switch
        {
            TraceDispatch.Untraced => native,
            TraceDispatch.Cancelable => native.WithCancellation(CancellationToken.None),
            _ => new CompositeTxTracer(memory.WithCancellation(CancellationToken.None),
                new CompositeTxTracer(NullTxTracer.Instance, native).WithCancellation(CancellationToken.None))
        };
        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);
        using GethLikeTxTrace result = native.BuildResult();
        using GethLikeTxTrace actualStruct = memory.BuildResult();
        NativeCallTracerCallFrame frame = (NativeCallTracerCallFrame)result.CustomTracerResult!.Value!;
        bool frontierEmpty = activation.BlockNumber == 0 && outcome == DepositOutcome.InsufficientGas;
        bool success = outcome == DepositOutcome.EnoughGas || frontierEmpty;
        string? error = outcome switch
        {
            DepositOutcome.EnoughGas => null,
            DepositOutcome.InsufficientGas => frontierEmpty ? null : "contract creation code storage out of gas",
            DepositOutcome.InvalidCode or DepositOutcome.InvalidCodeAndInsufficientGas or DepositOutcome.OversizeAndInvalidCode => "invalid code: must not begin with 0xef",
            DepositOutcome.Oversize => "contract creation code storage out of gas",
            DepositOutcome.OversizeWithDepositGas => $"max code size exceeded: code size {length} limit {spec.MaxCodeSize}",
            _ => "out of gas"
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.Type, Is.EqualTo(Instruction.CREATE));
            Assert.That(frame.Error, Is.EqualTo(error));
            Assert.That(frame.Gas, Is.EqualTo(gasLimit));
            Assert.That(frame.GasUsed, Is.EqualTo(receipt.SpentGas));
            if (!success) Assert.That(frame.GasUsed, Is.EqualTo(gasLimit));
            Assert.That(frame.To, Is.EqualTo(success ? address : null));
            Assert.That(frame.Output.ToArray(), Is.EqualTo(receipt.Output));
            Assert.That(TestState.AccountExists(address), Is.EqualTo(success));
            if (success) Assert.That(TestState.GetCode(address).ToArray(), Is.EqualTo(frontierEmpty ? Array.Empty<byte>() : new byte[length]));
        }
        if (dispatch == TraceDispatch.Traced) AssertDepositStructTrace(actualStruct, expectedStruct);
    }

    private static IEnumerable<TestCaseData> ChildDepositCases()
    {
        foreach (ForkActivation activation in new ForkActivation[] { new(0), new(MainnetSpecProvider.HomesteadBlockNumber), MainnetSpecProvider.OsakaActivation })
        {
            foreach (int length in new[] { 1, 1024 })
            {
                yield return new TestCaseData(activation, Instruction.CREATE, length, false);
            }
        }
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(MainnetSpecProvider.OsakaActivation);
        int oversize = checked((int)spec.MaxCodeSize + 1);
        yield return new TestCaseData(MainnetSpecProvider.OsakaActivation, Instruction.CREATE, oversize, false);
        yield return new TestCaseData(MainnetSpecProvider.OsakaActivation, Instruction.CREATE2, oversize, false);
        yield return new TestCaseData(MainnetSpecProvider.OsakaActivation, Instruction.CREATE, oversize, false, (byte)0xEF);
        yield return new TestCaseData(MainnetSpecProvider.OsakaActivation, Instruction.CREATE, oversize, false, (byte)0, 6_000_000UL);
        yield return new TestCaseData(MainnetSpecProvider.OsakaActivation, Instruction.CREATE2, 1, false);
        yield return new TestCaseData(MainnetSpecProvider.OsakaActivation, Instruction.CREATE2, 1024, false);
        yield return new TestCaseData(MainnetSpecProvider.OsakaActivation, Instruction.CREATE, 1024, true);
        yield return new TestCaseData(MainnetSpecProvider.OsakaActivation, Instruction.CREATE2, 1024, true);
    }

    [TestCaseSource(nameof(ChildDepositCases))]
    public void Child_create_code_deposit_diagnostic(ForkActivation activation, Instruction opcode, int length, bool onlyTopCall,
        byte firstByte = 0, ulong gasLimit = 100000)
    {
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(activation);
        byte[] initCode = DepositInitCode(length, firstByte);
        byte[] salt = new byte[32];
        Prepare create = opcode == Instruction.CREATE
            ? Prepare.EvmCode.Create(initCode, 0)
            : Prepare.EvmCode.Create2(initCode, salt, 0);
        // Before EIP-150, a failed CREATE leaves no parent gas; STOP still exposes its result on the stack.
        byte[] code = create.STOP().Done;
        (Block block, Transaction tx) = PrepareTx(activation, gasLimit, code);
        ulong nonce = TestState.GetNonce(Recipient);
        Address address = opcode == Instruction.CREATE ? ContractAddress.From(Recipient, nonce) : ContractAddress.From(Recipient, salt, initCode);
        UInt256 balance = TestState.GetBalance(Recipient);
        GasSpentTracer receipt = new();
        _processor.CallAndRestore(tx, block.Header, receipt);
        using GethLikeTxMemoryTracer baseline = new(tx, GethTraceOptions.Default);
        _processor.CallAndRestore(tx, block.Header, baseline);
        using GethLikeTxTrace expectedStruct = baseline.BuildResult();
        NativeCallTracer native = new(tx, spec, GetGethTraceOptions(onlyTopCall ? OnlyTopCall : null));
        GethLikeTxMemoryTracer memory = new(tx, GethTraceOptions.Default);
        using CompositeTxTracer tracer = new(memory.WithCancellation(CancellationToken.None),
            new CompositeTxTracer(NullTxTracer.Instance, native).WithCancellation(CancellationToken.None));
        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);
        using GethLikeTxTrace result = native.BuildResult();
        using GethLikeTxTrace actualStruct = memory.BuildResult();
        NativeCallTracerCallFrame root = (NativeCallTracerCallFrame)result.CustomTracerResult!.Value!;
        bool frontierEmpty = activation.BlockNumber == 0 && length == 1024;
        bool success = length == 1 || frontierEmpty;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.Error, Is.Null, "the parent survives");
            Assert.That(root.GasUsed, Is.EqualTo(receipt.SpentGas));
            Assert.That(root.Output.IsEmpty, Is.True);
            Assert.That(actualStruct.Entries[^1].Opcode, Is.EqualTo("STOP"));
            Assert.That(actualStruct.Entries[^1].Depth, Is.EqualTo(1));
            Assert.That(actualStruct.Entries[^1].Stack?.ToArray(), Is.EqualTo(success ? address.Bytes.PadLeft(32) : new byte[32]));
            Assert.That(root.Calls, Has.Count.EqualTo(onlyTopCall ? 0 : 1));
            Assert.That(TestState.AccountExists(address), Is.EqualTo(success));
            if (success) Assert.That(TestState.GetCode(address).ToArray(), Is.EqualTo(frontierEmpty ? Array.Empty<byte>() : new byte[length]));
            Assert.That(TestState.GetNonce(Recipient), Is.EqualTo(nonce + 1));
            Assert.That(TestState.GetBalance(Recipient), Is.EqualTo(balance + tx.Value));
        }
        if (!onlyTopCall)
        {
            NativeCallTracerCallFrame child = root.Calls.AssertSingle();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(child.Type, Is.EqualTo(opcode));
                string? error = success ? null
                    : firstByte == 0xEF ? "invalid code: must not begin with 0xef"
                    // About 4.9M gas pays for an oversized deposit before Amsterdam, so only its size fails it.
                    : length > spec.MaxCodeSize && gasLimit > 5_000_000 ? $"max code size exceeded: code size {length} limit {spec.MaxCodeSize}"
                    : "contract creation code storage out of gas";
                Assert.That(child.Error, Is.EqualTo(error));
                Assert.That(child.To, Is.EqualTo(success ? address : null));
                Assert.That(child.Input.ToArray(), Is.EqualTo(initCode));
                Assert.That(child.Output.ToArray(), Is.EqualTo(success ? new byte[length] : Array.Empty<byte>()));
                if (frontierEmpty)
                    Assert.That(child.GasUsed, Is.LessThan(child.Gas), "Frontier retains the child's unspent deposit gas");
                else if (!success)
                    Assert.That(child.GasUsed, Is.EqualTo(child.Gas));
            }
        }
        AssertDepositStructTrace(actualStruct, expectedStruct);
    }

    private static void AssertDepositStructTrace(GethLikeTxTrace actual, GethLikeTxTrace expected)
    {
        Assert.That(actual.Entries, Has.Count.EqualTo(expected.Entries.Count));
        for (int i = 0; i < expected.Entries.Count; i++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual.Entries[i].Error, Is.EqualTo(expected.Entries[i].Error), $"entry {i} error");
                Assert.That(actual.Entries[i].GasCost, Is.EqualTo(expected.Entries[i].GasCost), $"entry {i} cost");
                Assert.That(actual.Entries[i].Gas, Is.EqualTo(expected.Entries[i].Gas), $"entry {i} gas");
            }
        }
    }

    /// <summary>Traces <paramref name="code"/> with the callTracer through the chosen dispatch, and measures the gas
    /// the transaction spends with no tracer observing it.</summary>
    /// <remarks>The traced dispatch runs beside a <see cref="GasCheckpointTracer"/>, which checks the action errors.</remarks>
    private GethLikeTxTrace TraceFailedFrame(byte[] code, TraceDispatch dispatch, int expectedErrors, out ulong spentGas)
    {
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000, code);

        GasSpentTracer receipt = new();
        _processor.CallAndRestore(tx, block.Header, receipt);
        spentGas = receipt.SpentGas;

        NativeCallTracer native = new(tx, CancunSpec, GetGethTraceOptions(null));
        GasCheckpointTracer checkpoints = new();
        // Disposing a wrapper disposes the callTracer too, so the result is built first.
        using ITxTracer tracer = dispatch switch
        {
            TraceDispatch.Untraced => native,
            TraceDispatch.Cancelable => new CancellationTxTracer(native),
            _ => new CompositeTxTracer(native, checkpoints)
        };
        _processor.CallAndRestore(tx, block.Header, tracer);

        if (dispatch == TraceDispatch.Traced)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(checkpoints.Errors, Is.EqualTo(expectedErrors), "action errors");
                Assert.That(checkpoints.HaltsLeftNoGas, Is.True, "every action error follows a report of no gas left");
                Assert.That(checkpoints.CodeDepositDetails, Is.Zero, "instruction tracers do not receive code-deposit detail");
            }
        }

        return native.BuildResult();
    }

    /// <summary>Records the gas the transaction spends, which the receipt carries, without tracing any action.</summary>
    private sealed class GasSpentTracer : TxTracer
    {
        public ulong SpentGas { get; private set; }
        public byte[] Output { get; private set; } = [];
        public override bool IsTracingReceipt => true;

        public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null) =>
            (SpentGas, Output) = (gasSpent.SpentGas, output);

        public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null) =>
            (SpentGas, Output) = (gasSpent.SpentGas, output);
    }

    [Test]
    public void Test_CallTrace_SingleCall()
    {
        byte[] code = Prepare.EvmCode
            .PushData(SampleHexData1.PadLeft(64, '0'))
            .PushData(0)
            .Op(Instruction.SSTORE)
            .PushData(SampleHexData2.PadLeft(64, '0'))
            .PushData(32)
            .Op(Instruction.SSTORE)
            .Op(Instruction.STOP)
            .Done;

        string callTrace = ExecuteCallTrace(code);
        const string expectedCallTrace = """
{
  "type": "CALL",
  "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
  "to": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
  "value": "0x1",
  "gas": "0x186a0",
  "gasUsed": "0xfebc",
  "input": "0x"
}
""";
        Assert.That(callTrace, Is.EqualTo(expectedCallTrace));
    }

    [Test]
    public void Test_CallTrace_NestedCalls()
    {
        byte[] code = CreateNestedCallsCode();
        string callTrace = ExecuteCallTrace(code);
        const string expectedCallTrace = """
{
  "type": "CALL",
  "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
  "to": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
  "value": "0x1",
  "gas": "0x186a0",
  "gasUsed": "0x16644",
  "input": "0x",
  "calls": [
    {
      "type": "CALL",
      "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "to": "0x76e68a8696537e4141926f3e528733af9e237d69",
      "value": "0x0",
      "gas": "0xc350",
      "gasUsed": "0x8400",
      "input": "0xa01234",
      "calls": [
        {
          "type": "CREATE",
          "from": "0x76e68a8696537e4141926f3e528733af9e237d69",
          "to": "0xd75a3a95360e44a3874e691fb48d77855f127069",
          "value": "0x0",
          "gas": "0x4513",
          "gasUsed": "0x26a",
          "input": "0x7f000000000000000000000000000000000000000000000000000000000000000060005260036000f3",
          "output": "0x000000"
        }
      ]
    },
    {
      "type": "DELEGATECALL",
      "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "to": "0x76e68a8696537e4141926f3e528733af9e237d69",
      "value": "0x1",
      "gas": "0xa342",
      "gasUsed": "0x8400",
      "input": "0x",
      "calls": [
        {
          "type": "CREATE",
          "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
          "to": "0x89aa9b2ce05aaef815f25b237238c0b4ffff6ae3",
          "value": "0x0",
          "gas": "0x2585",
          "gasUsed": "0x26a",
          "input": "0x7f000000000000000000000000000000000000000000000000000000000000000060005260036000f3",
          "output": "0x000000"
        }
      ]
    }
  ]
}
""";
        Assert.That(callTrace, Is.EqualTo(expectedCallTrace));
    }

    [Test]
    public void Test_CallTrace_NestedCalls_WithLog()
    {
        byte[] code = CreateNestedCallsCode();
        string callTrace = ExecuteCallTrace(code, WithLog);
        const string expectedCallTrace = """
{
  "type": "CALL",
  "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
  "to": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
  "value": "0x1",
  "gas": "0x186a0",
  "gasUsed": "0x16644",
  "input": "0x",
  "logs": [
    {
      "address": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "data": "0x",
      "topics": [],
      "index": "0x2",
      "position": "0x2"
    }
  ],
  "calls": [
    {
      "type": "CALL",
      "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "to": "0x76e68a8696537e4141926f3e528733af9e237d69",
      "value": "0x0",
      "gas": "0xc350",
      "gasUsed": "0x8400",
      "input": "0xa01234",
      "logs": [
        {
          "address": "0x76e68a8696537e4141926f3e528733af9e237d69",
          "data": "0x",
          "topics": ["0x1f675bff07515f5df96737194ea945c36c41e7b4fcef307b7cd4d0e602a69111","0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760"
          ],
          "index": "0x0",
          "position": "0x1"
        }
      ],
      "calls": [
        {
          "type": "CREATE",
          "from": "0x76e68a8696537e4141926f3e528733af9e237d69",
          "to": "0xd75a3a95360e44a3874e691fb48d77855f127069",
          "value": "0x0",
          "gas": "0x4513",
          "gasUsed": "0x26a",
          "input": "0x7f000000000000000000000000000000000000000000000000000000000000000060005260036000f3",
          "output": "0x000000"
        }
      ]
    },
    {
      "type": "DELEGATECALL",
      "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "to": "0x76e68a8696537e4141926f3e528733af9e237d69",
      "value": "0x1",
      "gas": "0xa342",
      "gasUsed": "0x8400",
      "input": "0x",
      "logs": [
        {
          "address": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
          "data": "0x",
          "topics": ["0x1f675bff07515f5df96737194ea945c36c41e7b4fcef307b7cd4d0e602a69111","0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760"
          ],
          "index": "0x1",
          "position": "0x1"
        }
      ],
      "calls": [
        {
          "type": "CREATE",
          "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
          "to": "0x89aa9b2ce05aaef815f25b237238c0b4ffff6ae3",
          "value": "0x0",
          "gas": "0x2585",
          "gasUsed": "0x26a",
          "input": "0x7f000000000000000000000000000000000000000000000000000000000000000060005260036000f3",
          "output": "0x000000"
        }
      ]
    }
  ]
}
""";
        Assert.That(callTrace, Is.EqualTo(expectedCallTrace));
    }

    [Test]
    public void Test_CallTrace_NestedCalls_OnlyTopCall()
    {
        byte[] code = CreateNestedCallsCode();
        string callTrace = ExecuteCallTrace(code, OnlyTopCall);
        const string expectedCallTrace = """
{
  "type": "CALL",
  "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
  "to": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
  "value": "0x1",
  "gas": "0x186a0",
  "gasUsed": "0x16644",
  "input": "0x"
}
""";
        Assert.That(callTrace, Is.EqualTo(expectedCallTrace));
    }

    [Test]
    public void Test_CallTrace_NestedCalls_WithLogsAndOnlyTopCall()
    {
        byte[] code = CreateNestedCallsCode();
        string callTrace = ExecuteCallTrace(code, WithLogAndOnlyTopCall);
        const string expectedCallTrace = """
{
  "type": "CALL",
  "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
  "to": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
  "value": "0x1",
  "gas": "0x186a0",
  "gasUsed": "0x16644",
  "input": "0x",
  "logs": [
    {
      "address": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "data": "0x",
      "topics": [],
      "index": "0x2",
      "position": "0x0"
    }
  ]
}
""";
        Assert.That(callTrace, Is.EqualTo(expectedCallTrace));
    }

    [Test]
    public void Call_frame_logs_serialize_as_their_entries()
    {
        NativeCallTracerLogEntry[] logs =
        [
            new(TestItem.AddressB, [], [], 0, 0),
            new(TestItem.AddressC, [0x01, 0xab, 0xff], [TestItem.KeccakA], 0x10, 3),
            new(TestItem.AddressD, new byte[64], [TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC, TestItem.KeccakD], ulong.MaxValue, 0x1234)
        ];
        using NativeCallTracerCallFrame frame = new() { Type = Instruction.CALL, From = TestItem.AddressA, Gas = 0x5208 };
        string withoutLogs = JsonSerializer.Serialize(frame, EthereumJsonSerializer.JsonOptions);

        frame.Logs = [with(logs)];

        string entries = string.Join(',', logs.Select(static log => JsonSerializer.Serialize(log, EthereumJsonSerializer.JsonOptions)));
        Assert.That(JsonSerializer.Serialize(frame, EthereumJsonSerializer.JsonOptions), Is.EqualTo($"{withoutLogs[..^1]},\"logs\":[{entries}]}}"));
    }

    [Test]
    public void Test_CallTrace_WithLog_LogIndexStart_OffsetsIndex()
    {
        byte[] code = CreateNestedCallsCode();
        (_, Transaction tx) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000, code);
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(WithLog) with { LogIndex = new BlockLogIndex(5) });
        using GethLikeTxTrace trace = Execute(tracer, code, MainnetSpecProvider.CancunActivation).BuildResult();

        NativeCallTracerCallFrame topFrame = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(topFrame.Calls[0].Logs!.AssertSingle().Index, Is.EqualTo(5UL));
            Assert.That(topFrame.Calls[1].Logs!.AssertSingle().Index, Is.EqualTo(6UL));
            Assert.That(topFrame.Logs!.AssertSingle().Index, Is.EqualTo(7UL));
        }
    }

    [Test]
    public void Test_CallTrace_NestedCalls_RevertParentCall()
    {
        byte[] code = CreateNestedCallsCode(true);
        string callTrace = ExecuteCallTrace(code, WithLog);
        const string expectedCallTrace = """
{
  "type": "CALL",
  "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
  "to": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
  "value": "0x1",
  "gas": "0x186a0",
  "gasUsed": "0x1664a",
  "input": "0x",
  "error": "execution reverted",
  "calls": [
    {
      "type": "CALL",
      "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "to": "0x76e68a8696537e4141926f3e528733af9e237d69",
      "value": "0x0",
      "gas": "0xc350",
      "gasUsed": "0x8400",
      "input": "0xa01234",
      "calls": [
        {
          "type": "CREATE",
          "from": "0x76e68a8696537e4141926f3e528733af9e237d69",
          "to": "0xd75a3a95360e44a3874e691fb48d77855f127069",
          "value": "0x0",
          "gas": "0x4513",
          "gasUsed": "0x26a",
          "input": "0x7f000000000000000000000000000000000000000000000000000000000000000060005260036000f3",
          "output": "0x000000"
        }
      ]
    },
    {
      "type": "DELEGATECALL",
      "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "to": "0x76e68a8696537e4141926f3e528733af9e237d69",
      "value": "0x1",
      "gas": "0xa342",
      "gasUsed": "0x8400",
      "input": "0x",
      "calls": [
        {
          "type": "CREATE",
          "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
          "to": "0x89aa9b2ce05aaef815f25b237238c0b4ffff6ae3",
          "value": "0x0",
          "gas": "0x2585",
          "gasUsed": "0x26a",
          "input": "0x7f000000000000000000000000000000000000000000000000000000000000000060005260036000f3",
          "output": "0x000000"
        }
      ]
    }
  ]
}
""";
        Assert.That(callTrace, Is.EqualTo(expectedCallTrace));
    }

    [Test]
    public void Test_CallTrace_NestedCalls_RevertInternalCall()
    {
        byte[] code = CreateNestedCallsCode(false, true);
        string callTrace = ExecuteCallTrace(code, WithLog);
        const string expectedCallTrace = """
{
  "type": "CALL",
  "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
  "to": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
  "value": "0x1",
  "gas": "0x186a0",
  "gasUsed": "0x16650",
  "input": "0x",
  "logs": [
    {
      "address": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "data": "0x",
      "topics": [],
      "index": "0x0",
      "position": "0x2"
    }
  ],
  "calls": [
    {
      "type": "CALL",
      "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "to": "0x76e68a8696537e4141926f3e528733af9e237d69",
      "value": "0x0",
      "gas": "0xc350",
      "gasUsed": "0x8406",
      "input": "0xa01234",
      "error": "execution reverted",
      "calls": [
        {
          "type": "CREATE",
          "from": "0x76e68a8696537e4141926f3e528733af9e237d69",
          "to": "0xd75a3a95360e44a3874e691fb48d77855f127069",
          "value": "0x0",
          "gas": "0x4513",
          "gasUsed": "0x26a",
          "input": "0x7f000000000000000000000000000000000000000000000000000000000000000060005260036000f3",
          "output": "0x000000"
        }
      ]
    },
    {
      "type": "DELEGATECALL",
      "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "to": "0x76e68a8696537e4141926f3e528733af9e237d69",
      "value": "0x1",
      "gas": "0xa33c",
      "gasUsed": "0x8406",
      "input": "0x",
      "error": "execution reverted",
      "calls": [
        {
          "type": "CREATE",
          "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
          "to": "0x89aa9b2ce05aaef815f25b237238c0b4ffff6ae3",
          "value": "0x0",
          "gas": "0x257f",
          "gasUsed": "0x26a",
          "input": "0x7f000000000000000000000000000000000000000000000000000000000000000060005260036000f3",
          "output": "0x000000"
        }
      ]
    }
  ]
}
""";
        Assert.That(callTrace, Is.EqualTo(expectedCallTrace));
    }

    [Test(Description = "A nested frame that catches a child's revert and keeps running must stay successful and keep the log it emits")]
    public void Test_CallTrace_NestedCall_CatchesChildRevert_KeepsPostCatchLog()
    {
        Address revertAddress = TestItem.AddressC;
        byte[] revertCode = Prepare.EvmCode.Revert(0, 0).Done;
        TestState.CreateAccount(revertAddress, 0);
        TestState.InsertCode(revertAddress, revertCode, Spec);

        Address catchAddress = TestItem.AddressD;
        byte[] catchAndLogCode = Prepare.EvmCode.Call(TestItem.AddressC, 30000).Log(0, 0).STOP().Done;
        TestState.CreateAccount(catchAddress, 0);
        TestState.InsertCode(catchAddress, catchAndLogCode, Spec);

        byte[] txCode = Prepare.EvmCode.Call(catchAddress, 60000).STOP().Done;
        (_, Transaction tx) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000, txCode);
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(WithLog));
        using GethLikeTxTrace trace = Execute(tracer, txCode, MainnetSpecProvider.CancunActivation).BuildResult();

        NativeCallTracerCallFrame topFrame = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value!;
        NativeCallTracerCallFrame catchFrame = topFrame.Calls.AssertSingle();
        NativeCallTracerCallFrame revertFrame = catchFrame.Calls.AssertSingle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(topFrame.Error, Is.Null);
            Assert.That(topFrame.Logs, Is.Null);

            Assert.That(catchFrame.To, Is.EqualTo(catchAddress));
            Assert.That(catchFrame.Error, Is.Null, "a frame that swallows a child revert and returns must stay successful");
            Assert.That(catchFrame.Logs, Is.Not.Null, "the post-catch log belongs to the catcher frame");

            NativeCallTracerLogEntry catcherLog = catchFrame.Logs!.AssertSingle();
            Assert.That(catcherLog.Address, Is.EqualTo(catchAddress));
            Assert.That(catcherLog.Position, Is.EqualTo(1UL));
            Assert.That(catcherLog.Index, Is.EqualTo(0UL));

            Assert.That(revertFrame.To, Is.EqualTo(revertAddress));
            Assert.That(revertFrame.Error, Is.EqualTo("execution reverted"));
            Assert.That(revertFrame.Logs, Is.Null);
        }
    }

    [Test]
    public void Test_CallTrace_NestedCalls_RevertAllCalls()
    {
        byte[] code = CreateNestedCallsCode(true, true);
        string callTrace = ExecuteCallTrace(code, WithLog);
        const string expectedCallTrace = """
{
  "type": "CALL",
  "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
  "to": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
  "value": "0x1",
  "gas": "0x186a0",
  "gasUsed": "0x16656",
  "input": "0x",
  "error": "execution reverted",
  "calls": [
    {
      "type": "CALL",
      "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "to": "0x76e68a8696537e4141926f3e528733af9e237d69",
      "value": "0x0",
      "gas": "0xc350",
      "gasUsed": "0x8406",
      "input": "0xa01234",
      "error": "execution reverted",
      "calls": [
        {
          "type": "CREATE",
          "from": "0x76e68a8696537e4141926f3e528733af9e237d69",
          "to": "0xd75a3a95360e44a3874e691fb48d77855f127069",
          "value": "0x0",
          "gas": "0x4513",
          "gasUsed": "0x26a",
          "input": "0x7f000000000000000000000000000000000000000000000000000000000000000060005260036000f3",
          "output": "0x000000"
        }
      ]
    },
    {
      "type": "DELEGATECALL",
      "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
      "to": "0x76e68a8696537e4141926f3e528733af9e237d69",
      "value": "0x1",
      "gas": "0xa33c",
      "gasUsed": "0x8406",
      "input": "0x",
      "error": "execution reverted",
      "calls": [
        {
          "type": "CREATE",
          "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
          "to": "0x89aa9b2ce05aaef815f25b237238c0b4ffff6ae3",
          "value": "0x0",
          "gas": "0x257f",
          "gasUsed": "0x26a",
          "input": "0x7f000000000000000000000000000000000000000000000000000000000000000060005260036000f3",
          "output": "0x000000"
        }
      ]
    }
  ]
}
""";
        Assert.That(callTrace, Is.EqualTo(expectedCallTrace));
    }

    public enum RejectedAction { CallBalance, CreateBalance, CreateNonceOverflow, Create2Collision }

    [Test]
    public void Test_CallTrace_RejectedAction_RecordsFailedFrame([Values] RejectedAction scenario)
    {
        byte[] initCode = Prepare.EvmCode.ForInitOf(new byte[3]).Done;
        byte[] salt = Bytes.FromHexString("0x01").PadLeft(32);
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done, Spec);
        // The transaction runs at AddressB; an account with code already sits at its CREATE2 address.
        Address collision = ContractAddress.From(TestItem.AddressB, salt, initCode);
        TestState.CreateAccount(collision, 0);
        TestState.InsertCode(collision, Prepare.EvmCode.Op(Instruction.STOP).Done, Spec);
        if (scenario == RejectedAction.CreateNonceOverflow)
            TestState.CreateAccount(Recipient, 0, nonce: ulong.MaxValue);
        Prepare rejectedAction = scenario switch
        {
            RejectedAction.CallBalance => Prepare.EvmCode.CallWithValue(TestItem.AddressC, 50000, 1000.Ether),
            RejectedAction.CreateBalance => Prepare.EvmCode.Create(initCode, 1000.Ether),
            RejectedAction.CreateNonceOverflow => Prepare.EvmCode.Create(initCode, 0),
            _ => Prepare.EvmCode.Create2(initCode, salt, 0),
        };
        byte[] code = rejectedAction.Op(Instruction.POP).STOP().Done;

        using JsonDocument trace = JsonDocument.Parse(ExecuteCallTrace(code));

        JsonElement calls = trace.RootElement.GetProperty("calls");
        JsonElement rejected = calls[0];
        bool collided = scenario == RejectedAction.Create2Collision;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls.GetArrayLength(), Is.EqualTo(1), "calls");
            Assert.That(rejected.GetProperty("type").GetString(), Is.EqualTo(scenario switch
            {
                RejectedAction.CallBalance => "CALL",
                RejectedAction.Create2Collision => "CREATE2",
                _ => "CREATE",
            }), "type");
            Assert.That(rejected.GetProperty("input").GetString(), Is.EqualTo(scenario == RejectedAction.CallBalance ? "0x" : initCode.ToHexString(withZeroX: true)), "input");
            Assert.That(rejected.GetProperty("error").GetString(), Is.EqualTo(scenario switch
            {
                RejectedAction.Create2Collision => "contract address collision",
                RejectedAction.CreateNonceOverflow => "nonce uint64 overflow",
                _ => "insufficient balance for transfer",
            }), "error");
            // A failed precheck returns all the gas; a collision consumes it.
            Assert.That(rejected.GetProperty("gasUsed").GetString(),
                Is.EqualTo(collided ? rejected.GetProperty("gas").GetString() : "0x0"), "gasUsed");
            Assert.That(rejected.TryGetProperty("to", out _), Is.EqualTo(scenario == RejectedAction.CallBalance), "to");
            Assert.That(rejected.TryGetProperty("calls", out _), Is.False, "nested calls");
        }
    }

    [Test]
    public void Test_CallTrace_CallDepthExceeded_ConsumesNoGas()
    {
        // Calls itself until the self-call fails at the depth limit, then calls identity with no value and with 1 wei,
        // and creates: four failed attempts. Before EIP-150 a call forwards what it asks for, so 2M gas gets that deep.
        byte[] code = Bytes.FromHexString("0x60006000600060006000306102005a03f1603c576000600060006000600060046000f1506000600060006000600160046000f150600060006000f0505b00");
        ForkActivation homestead = (ForkActivation)MainnetSpecProvider.HomesteadBlockNumber;
        (Block block, Transaction tx) = PrepareTx(homestead, 2_000_000, code);
        using NativeCallTracer tracer = new(tx, SpecProvider.GetSpec(homestead), GetGethTraceOptions(null));
        _processor.CallAndRestore(tx, block.Header, tracer);
        using GethLikeTxTrace trace = tracer.BuildResult();

        NativeCallTracerCallFrame deepest = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value!;
        while (deepest.CallsSpan.Length == 1 && deepest.CallsSpan[0].Error is null)
        {
            deepest = deepest.CallsSpan[0];
        }

        NativeCallTracerCallFrame[] attempts = deepest.CallsSpan.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempts, Has.Length.EqualTo(4), "attempts");
            Assert.That(attempts.Select(static frame => frame.Error), Is.All.EqualTo("max call depth exceeded"), "errors");
            Assert.That(attempts.Select(static frame => frame.GasUsed), Is.All.Zero, "gasUsed");
        }
    }

    [Test]
    public void Test_CallTrace_SelfDestruct()
    {
        byte[] code = Prepare.EvmCode
            .PushData(TestItem.AddressA)
            .Op(Instruction.SELFDESTRUCT)
            .Done;

        string callTrace = ExecuteCallTrace(code);
        const string expectedCallTrace = """
            {
              "type": "CALL",
              "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
              "to": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
              "value": "0x1",
              "gas": "0x186a0",
              "gasUsed": "0x6593",
              "input": "0x",
              "calls": [
                {
                  "type": "SELFDESTRUCT",
                  "from": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
                  "to": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
                  "value": "0xad78ebc5ac6200001",
                  "gas": "0x0",
                  "gasUsed": "0x0",
                  "input": "0x"
                }
              ]
            }
            """;
        Assert.That(callTrace, Is.EqualTo(expectedCallTrace));
    }

    [Test]
    public void Test_CallTrace_SelfDestruct_OnlyTopCall()
    {
        byte[] code = Prepare.EvmCode
            .PushData(TestItem.AddressA)
            .Op(Instruction.SELFDESTRUCT)
            .Done;

        string callTrace = ExecuteCallTrace(code, OnlyTopCall);
        const string expectedCallTrace = """
            {
              "type": "CALL",
              "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
              "to": "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358",
              "value": "0x1",
              "gas": "0x186a0",
              "gasUsed": "0x6593",
              "input": "0x"
            }
            """;
        Assert.That(callTrace, Is.EqualTo(expectedCallTrace));
    }

    [Test(Description = "Like geth, a SELFDESTRUCT that runs out of gas paying for the new beneficiary account reports no frame")]
    public void Test_CallTrace_SelfDestruct_OutOfGas_OmitsFrame([Values] bool enoughGas)
    {
        Address beneficiary = new("0x00000000000000000000000000000000000000be");
        byte[] childCode = Prepare.EvmCode.PushData(beneficiary).Op(Instruction.SELFDESTRUCT).Done;
        TestState.CreateAccount(TestItem.AddressC, 1);
        TestState.InsertCode(TestItem.AddressC, childCode, Spec);
        // The new account charge of 25000 runs after the beneficiary access, so 10000 gas reaches it but cannot pay it.
        byte[] code = Prepare.EvmCode.Call(TestItem.AddressC, enoughGas ? 50000 : 10000).Op(Instruction.POP).STOP().Done;

        (_, Transaction tx) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000, code);
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(null));
        using GethLikeTxTrace trace = Execute(tracer, code, MainnetSpecProvider.CancunActivation).BuildResult();
        NativeCallTracerCallFrame child = ((NativeCallTracerCallFrame)trace.CustomTracerResult!.Value!).Calls.AssertSingle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(child.Error, Is.EqualTo(enoughGas ? null : "out of gas"));
            Assert.That(child.Calls.Select(static frame => frame.Type), Is.EqualTo(enoughGas ? new[] { Instruction.SELFDESTRUCT } : Array.Empty<Instruction>()));
        }
    }

    [Test(Description = "Like geth, the EIP-7708 transfer log of a SELFDESTRUCT comes before its frame")]
    public void Test_CallTrace_SelfDestruct_TransferLog_Position()
    {
        Transaction tx = Build.A.Transaction.WithGasLimit(100000).TestObject;
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(WithLog));
        LogEntry transferLog = new(TestItem.AddressA, [], [Keccak.Zero]);

        tracer.ReportAction(100000, 0, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        tracer.ReportSelfDestruct(TestItem.AddressB, 1, TestItem.AddressC);
        tracer.ReportLog(transferLog);
        tracer.ReportActionEnd(90000, ReadOnlyMemory<byte>.Empty);
        tracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(10000, 10000), [], [transferLog]);
        using GethLikeTxTrace trace = tracer.BuildResult();
        NativeCallTracerCallFrame root = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.Logs!.AssertSingle().Position, Is.Zero);
            Assert.That(root.Calls.AssertSingle().Type, Is.EqualTo(Instruction.SELFDESTRUCT));
        }
    }

    public enum CreateOutcome { Success, Revert, InvalidOpcode, AddressCollision }

    [Test]
    public void Test_CallTrace_TopLevelCreate_AddressCollision_ReportsStateGasReservoir()
    {
        byte[] initCode = Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.RETURN).Done;
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(MainnetSpecProvider.AmsterdamActivation);
        TestState.CreateAccount(ContractAddress.From(Sender, TestState.GetNonce(Sender)), 0, 1);
        TestState.Commit(spec);
        (_, Transaction tx) = PrepareInitTx(MainnetSpecProvider.AmsterdamActivation, Eip7825Constants.DefaultTxGasLimitCap + 100_000, initCode);
        Block block = BuildBlock(MainnetSpecProvider.AmsterdamActivation, SenderRecipientAndMiner.Default, null, 2 * Eip7825Constants.DefaultTxGasLimitCap);
        using NativeCallTracer tracer = new(tx, spec, GetGethTraceOptions(null));

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        NativeCallTracerCallFrame frame = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.Error, Is.EqualTo("contract address collision"));
            Assert.That(frame.StateGasReservoir, Is.EqualTo(100_000UL));
        }
    }

    [TestCase(CreateOutcome.Success, TestName = "TopLevelCreate_Success")]
    [TestCase(CreateOutcome.Revert, TestName = "TopLevelCreate_Revert")]
    [TestCase(CreateOutcome.InvalidOpcode, TestName = "TopLevelCreate_InvalidOpcode")]
    [TestCase(CreateOutcome.AddressCollision, TestName = "TopLevelCreate_AddressCollision")]
    public void Test_CallTrace_TopLevelCreate(CreateOutcome outcome)
    {
        byte[] initCode;
        if (outcome == CreateOutcome.AddressCollision)
        {
            initCode = Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.RETURN).Done;
            Address deploymentAddress = ContractAddress.From(Sender, TestState.GetNonce(Sender));
            TestState.CreateAccount(deploymentAddress, 0);
            TestState.InsertCode(deploymentAddress, new byte[] { 0xEF }, SpecProvider.GenesisSpec);
            TestState.Commit(SpecProvider.GenesisSpec);
        }
        else
        {
            initCode = outcome switch
            {
                CreateOutcome.Revert => Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done,
                CreateOutcome.InvalidOpcode => Prepare.EvmCode.Op(Instruction.INVALID).Done,
                _ => Prepare.EvmCode.ForInitOf(new byte[3]).Done
            };
        }

        (Block block, Transaction tx) = PrepareInitTx(MainnetSpecProvider.CancunActivation, 100000, initCode);
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(null));
        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec((block.Header.Number, block.Header.Timestamp))), tracer);
        using GethLikeTxTrace trace = tracer.BuildResult();

        NativeCallTracerCallFrame? frame = trace.CustomTracerResult?.Value as NativeCallTracerCallFrame;
        Assert.That(frame, Is.Not.Null, "expected a top-level CREATE call frame");
        Assert.That(frame!.Type, Is.EqualTo(Instruction.CREATE));
        if (outcome == CreateOutcome.AddressCollision)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(frame.Error, Is.EqualTo("contract address collision"));
                Assert.That(frame.To, Is.Null);
                Assert.That(frame.Gas, Is.EqualTo(100000UL));
                Assert.That(frame.GasUsed, Is.EqualTo(100000UL), "a collision consumes all the gas");
                Assert.That(frame.Input.ToArray(), Is.EqualTo(initCode));
            }
        }
        else if (outcome == CreateOutcome.Success)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(frame.Error, Is.Null, "expected no error on successful CREATE");
                Assert.That(frame.To, Is.Not.Null, "expected deployed contract address");
            }
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(frame.Error, Is.Not.Null, "expected error description on a halted CREATE");
                Assert.That(frame.To, Is.Null, "a failed CREATE deploys no contract, so `to` must be omitted");
            }
        }
    }

    [Test(Description = "A top-level CREATE whose code deposit fails reports no gas left before its error")]
    public void Top_level_create_deposit_failure_reports_no_gas_left([Values] bool invalidCode)
    {
        byte[] initCode = Prepare.EvmCode.ForInitOf(invalidCode ? new byte[] { 0xEF } : new byte[1024]).Done;
        (Block block, Transaction tx) = PrepareInitTx(MainnetSpecProvider.CancunActivation, 100000, initCode);
        GasCheckpointTracer checkpoints = new();

        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec((block.Header.Number, block.Header.Timestamp))), checkpoints);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpoints.Errors, Is.EqualTo(1), "action errors");
            Assert.That(checkpoints.HaltsLeftNoGas, Is.True, "every action error follows a report of no gas left");
        }
    }

    [Test]
    public void Invalid_code_frame_reports_zero_gas_once_before_error()
    {
        if (!TestState.AccountExists(Recipient)) TestState.CreateAccount(Recipient, UInt256.Zero);
        using ExecutionEnvironment environment = ExecutionEnvironment.Rent(
            null!, Recipient, Sender, Recipient, 0, UInt256.Zero, ReadOnlyMemory<byte>.Empty);
        using StackAccessTracker accessTracker = new();
        Snapshot snapshot = TestState.TakeSnapshot();
        using VmState<EthereumGasPolicy> state = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(100_000), ExecutionType.TRANSACTION, environment, in accessTracker, in snapshot);
        Machine.SetBlockExecutionContext(new BlockExecutionContext(
            Build.A.BlockHeader.WithNumber(BlockNumber).WithTimestamp(Timestamp).TestObject, Spec));
        Machine.SetTxExecutionContext(new TxExecutionContext(Sender, CodeInfoRepository, null, UInt256.Zero));
        GasCheckpointTracer checkpoints = new();

        try
        {
            TransactionSubstate result = Machine.ExecuteTransaction<OnFlag>(state, TestState, checkpoints);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.EvmExceptionType, Is.EqualTo(EvmExceptionType.InvalidCode));
                Assert.That(checkpoints.Errors, Is.EqualTo(1), "action errors");
                Assert.That(checkpoints.RemainingGasReports, Is.EqualTo([0UL]), "invalid code reports no gas exactly once");
            }
        }
        finally
        {
            TestState.Restore(snapshot);
        }
    }

    [Test]
    public void Test_CallTrace_MarkAsFailed_WithoutEvmError_NoCrash()
    {
        Transaction tx = Build.A.Transaction.WithGasLimit(100000).WithData([0x00]).TestObject;
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(null));

        tracer.ReportAction(100000, 0, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.CREATE);
        tracer.ReportActionEnd(40000, TestItem.AddressB, new byte[] { 0xEF });

        Assert.That(
            () => tracer.MarkAsFailed(TestItem.AddressB, new GasConsumed(60000, 60000), [], "deploy failed post-EVM"),
            Throws.Nothing);

        using GethLikeTxTrace trace = tracer.BuildResult();
        NativeCallTracerCallFrame? frame = trace.CustomTracerResult?.Value as NativeCallTracerCallFrame;
        Assert.That(frame, Is.Not.Null, "expected a top-level call frame (ReportAction populated _callStack)");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame!.Type, Is.EqualTo(Instruction.CREATE));
            Assert.That(frame.Error, Is.Null, "no EVM exception fired; Error must stay null when _error is null");
        }
    }

    [Test]
    public void Test_CallTrace_TopLevelCreate_WithLog_DeployContractFailure_LogsCleared()
    {
        byte[] initCode = Prepare.EvmCode
            .PushData(0)
            .PushData(0)
            .Op(Instruction.LOG0)
            .PushData(0xEF)
            .PushData(0)
            .Op(Instruction.MSTORE8)
            .PushData(1)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        (Block block, Transaction tx) = PrepareInitTx(MainnetSpecProvider.CancunActivation, 100000, initCode);
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(WithLog));
        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec((block.Header.Number, block.Header.Timestamp))), tracer);
        using GethLikeTxTrace trace = tracer.BuildResult();

        NativeCallTracerCallFrame? frame = trace.CustomTracerResult?.Value as NativeCallTracerCallFrame;
        Assert.That(frame, Is.Not.Null, "expected a top-level call frame (EVM ran before deployment was rejected)");
        Assert.That(frame!.Logs, Is.Null, "logs must be cleared on a failed CREATE frame even when _error is null");
    }

    [Test]
    public void Test_CallTrace_ReportLog_EmptyCallStack_DoesNotThrow()
    {
        // A frame transaction running entirely through default code emits an EIP-7708 transfer log
        // without any ReportAction, so callTracer sees an empty call stack.
        Transaction tx = Build.A.Transaction.TestObject;
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(WithLog));

        Assert.That(
            () => tracer.ReportLog(new LogEntry(TestItem.AddressA, [], [])),
            Throws.Nothing);
    }

    [Test]
    public void Test_CallTrace_EveryTopLevelFrame_IsReturnedToThePool()
    {
        // A plain transaction, deliberately: only a root BuildResult leaves behind can be skipped, and a
        // frame transaction's roots are folded into the one synthetic root the trace takes ownership of.
        Transaction tx = Build.A.Transaction.WithGasLimit(100000).TestObject;
        NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(null));

        // Two top-level invocations, which is what a transaction running more than one frame produces:
        // each frame enters at depth 0, so each leaves its own root on the call stack.
        ReportTopLevelInvocation(tracer, TestItem.AddressB);
        ReportTopLevelInvocation(tracer, TestItem.AddressC);

        NativeCallTracerCallFrame[] roots = TopLevelFramesOf(tracer);
        Assert.That(roots, Has.Length.EqualTo(2), "both top-level invocations should be on the call stack");

        tracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(21000, 21000), [], []);
        GethLikeTxTrace trace = tracer.BuildResult();

        TrackingPool[] pools = new TrackingPool[roots.Length];
        for (int i = 0; i < roots.Length; i++)
        {
            pools[i] = AttachRentalProbe(roots[i]);
        }

        tracer.Dispose();
        trace.Dispose();

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < roots.Length; i++)
            {
                Assert.That(pools[i].Returned, Has.Count.EqualTo(1), $"top-level frame {i} never returned its pooled buffers");
            }
        }
    }

    private static void ReportTopLevelInvocation(NativeCallTracer tracer, Address to)
    {
        tracer.ReportAction(50000, 1, TestItem.AddressA, to, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        tracer.ReportActionEnd(40000ul, ReadOnlyMemory<byte>.Empty);
    }

    private static NativeCallTracerCallFrame[] TopLevelFramesOf(NativeCallTracer tracer) =>
        ((ArrayPoolList<NativeCallTracerCallFrame>)typeof(NativeCallTracer)
            .GetField("_callStack", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(tracer)!).AsSpan().ToArray();

    /// <summary>Gives a call frame a buffer rented from a pool of its own, so that whether the frame was
    /// disposed can be read off that pool rather than inferred from the frame.</summary>
    /// <returns>The pool, which receives the rental back when the frame is disposed.</returns>
    /// <remarks>The frame's own buffers come from the shared pool and it exposes no seam to swap that, so the
    /// probe is attached through <see cref="NativeCallTracerCallFrame.Logs"/>. Disposing a frame disposes
    /// every buffer it holds, so a returned rental here means the whole frame went back.</remarks>
    private static TrackingPool AttachRentalProbe(NativeCallTracerCallFrame callFrame)
    {
        TrackingPool pool = new();
        callFrame.Logs?.Dispose();
        callFrame.Logs = new ArrayPoolList<NativeCallTracerLogEntry>(pool, ProbeBufferCapacity);
        return pool;
    }

    private sealed class TrackingPool : ArrayPool<NativeCallTracerLogEntry>
    {
        public List<NativeCallTracerLogEntry[]> Returned { get; } = [];
        public override NativeCallTracerLogEntry[] Rent(int minimumLength) => new NativeCallTracerLogEntry[minimumLength];
        public override void Return(NativeCallTracerLogEntry[] array, bool clearArray = false) => Returned.Add(array);
    }

    [Test]
    public void Test_CallTrace_NestedInputAndOutput_SurviveCallerMemoryReuse([Values] bool childReverts)
    {
        byte[] txData = [0xaa, 0xbb];
        byte[] callerMemory = [1, 2, 3, 4, 5];
        byte[] txOutput = [0xcc];
        Transaction tx = Build.A.Transaction.WithGasLimit(100000).WithData(txData).TestObject;
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(null));

        tracer.ReportAction(100000, 0, TestItem.AddressA, TestItem.AddressB, txData, ExecutionType.TRANSACTION);
        tracer.ReportAction(50000, 0, TestItem.AddressB, TestItem.AddressC, callerMemory.AsMemory(0, 4), ExecutionType.CALL);
        if (childReverts) tracer.ReportActionRevert(30000, callerMemory.AsMemory(1, 4));
        else tracer.ReportActionEnd(30000, callerMemory.AsMemory(1, 4));
        callerMemory.AsSpan().Fill(0xff);
        tracer.ReportActionEnd(10000, ReadOnlyMemory<byte>.Empty);
        tracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(21000, 21000), txOutput, []);

        using GethLikeTxTrace trace = tracer.BuildResult();
        NativeCallTracerCallFrame root = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value;
        NativeCallTracerCallFrame child = root.Calls[0];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.Input.ToArray(), Is.EqualTo(txData));
            Assert.That(root.Output.ToArray(), Is.EqualTo(txOutput));
            Assert.That(child.Input.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            Assert.That(child.Output.ToArray(), Is.EqualTo(new byte[] { 2, 3, 4, 5 }));
        }
    }

    [Test]
    public void Test_CallTrace_NestedBytesBeyondOneChunk_KeepTheirValues()
    {
        // Enough bytes to fill several chunks, and one input larger than any chunk grown so far.
        const int FrameCount = 300;
        const int LargeInputLength = 64 * 1024;
        Transaction tx = Build.A.Transaction.WithGasLimit(100000).TestObject;
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(null));
        byte[] callerMemory = new byte[LargeInputLength];

        tracer.ReportAction(100000, 0, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.TRANSACTION);
        for (int i = 0; i < FrameCount; i++)
        {
            int inputLength = i == FrameCount / 2 ? LargeInputLength : 68;
            callerMemory.AsSpan(0, inputLength).Fill((byte)i);
            tracer.ReportAction(50000, 0, TestItem.AddressB, TestItem.AddressC, callerMemory.AsMemory(0, inputLength), ExecutionType.CALL);
            callerMemory.AsSpan(0, 32).Fill((byte)~i);
            tracer.ReportActionEnd(40000, callerMemory.AsMemory(0, 32));
        }
        callerMemory.AsSpan().Clear();
        tracer.ReportActionEnd(10000, ReadOnlyMemory<byte>.Empty);
        tracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(21000, 21000), [], []);

        using GethLikeTxTrace trace = tracer.BuildResult();
        ReadOnlySpan<NativeCallTracerCallFrame> children = ((NativeCallTracerCallFrame)trace.CustomTracerResult!.Value).Calls.AsSpan();

        Assert.That(children.Length, Is.EqualTo(FrameCount));
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < FrameCount; i++)
            {
                int inputLength = i == FrameCount / 2 ? LargeInputLength : 68;
                Assert.That(children[i].Input.Length, Is.EqualTo(inputLength), $"frame {i} input length");
                Assert.That(children[i].Input.Span.IndexOfAnyExcept((byte)i), Is.EqualTo(-1), $"frame {i} input");
                Assert.That(children[i].Output.Span.IndexOfAnyExcept((byte)~i), Is.EqualTo(-1), $"frame {i} output");
                Assert.That(children[i].Output.Length, Is.EqualTo(32), $"frame {i} output length");
            }
        }
    }

    [Test]
    public void Test_CallTrace_NestedBytes_OutliveTheTracer()
    {
        Transaction tx = Build.A.Transaction.WithGasLimit(100000).TestObject;
        using NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(null));
        byte[] input = [1, 2, 3, 4];

        tracer.ReportAction(100000, 0, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.TRANSACTION);
        tracer.ReportAction(50000, 0, TestItem.AddressB, TestItem.AddressC, input, ExecutionType.CALL);
        tracer.ReportActionEnd(40000, input);
        tracer.ReportActionEnd(10000, ReadOnlyMemory<byte>.Empty);
        tracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(21000, 21000), [], []);
        using GethLikeTxTrace trace = tracer.BuildResult();

        // A parallel block trace disposes the transaction tracer before the response is written, so the trace must
        // own the bytes: anything the tracer handed back would be rented again and overwritten here.
        tracer.Dispose();
        byte[][] rented = new byte[8][];
        for (int i = 0; i < rented.Length; i++)
        {
            rented[i] = ArrayPool<byte>.Shared.Rent(4 * 1024);
            rented[i].AsSpan().Fill(0xff);
        }

        NativeCallTracerCallFrame child = ((NativeCallTracerCallFrame)trace.CustomTracerResult!.Value).Calls[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(child.Input.ToArray(), Is.EqualTo(input));
            Assert.That(child.Output.ToArray(), Is.EqualTo(input));
        }

        foreach (byte[] array in rented) ArrayPool<byte>.Shared.Return(array);
    }

    [Test]
    public void Test_CallTrace_NestedFrames_AllocateNothingButTheFrames()
    {
        // More frames than the shared pool keeps per array size on most machines, so per-frame rentals would miss it.
        const int FrameCount = 4096;
        const int Runs = 5;
        Transaction tx = Build.A.Transaction.WithGasLimit(100000).TestObject;
        byte[] callerMemory = new byte[68];
        NativeCallTracerCallFrame[] bareFrames = new NativeCallTracerCallFrame[FrameCount];

        long traced = long.MaxValue;
        long bare = long.MaxValue;
        for (int run = 0; run < Runs; run++)
        {
            using (NativeCallTracer tracer = new(tx, CancunSpec, GetGethTraceOptions(null)))
            {
                tracer.ReportAction(100000, 0, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.TRANSACTION);

                long tracedBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < FrameCount; i++)
                {
                    tracer.ReportAction(50000, 0, TestItem.AddressB, TestItem.AddressC, callerMemory, ExecutionType.CALL);
                    tracer.ReportActionEnd(40000, callerMemory.AsMemory(0, 32));
                }
                traced = Math.Min(traced, GC.GetAllocatedBytesForCurrentThread() - tracedBefore);

                tracer.ReportActionEnd(10000, ReadOnlyMemory<byte>.Empty);
                tracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(21000, 21000), [], []);
                using GethLikeTxTrace trace = tracer.BuildResult();
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < FrameCount; i++)
            {
                bareFrames[i] = new NativeCallTracerCallFrame();
            }
            bare = Math.Min(bare, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        // Renting per frame cost about 200 bytes a frame. The slack covers per-trace lists, such as the root's child
        // list and the chunk list, which some builds and runtimes do not serve from the shared pool.
        Assert.That(traced, Is.LessThanOrEqualTo(bare + FrameCount * 8),
            $"tracing {FrameCount} frames allocated {traced} bytes, {bare} of them for the frames themselves");
    }

    private static GethLikeTxTrace TraceAmsterdamTopCall(bool withSubFrame)
    {
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();
        spec.IsEip8037Enabled.Returns(true);
        Transaction tx = Build.A.Transaction.WithGasLimit(100000).TestObject;
        using NativeCallTracer tracer = new(tx, spec, GetGethTraceOptions(null));

        tracer.ReportActionStateGasReservoir(300);
        tracer.ReportAction(100000, 1, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        if (withSubFrame)
        {
            tracer.ReportActionStateGasReservoir(200);
            tracer.ReportAction(50000, 0, TestItem.AddressB, TestItem.AddressC, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
            tracer.ReportActionStateGasUsed(300);
            tracer.ReportActionEnd(30000, ReadOnlyMemory<byte>.Empty);
        }
        tracer.ReportActionEnd(withSubFrame ? 10000ul : 40000ul, ReadOnlyMemory<byte>.Empty);
        tracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(21000, 21000, 25000, 5000, 30000, 9000), [], []);

        return tracer.BuildResult();
    }

    [Test]
    public void Test_CallTrace_Amsterdam_TopFrame_IncludesTwoDimensionalGas()
    {
        using GethLikeTxTrace trace = TraceAmsterdamTopCall(withSubFrame: false);
        NativeCallTracerCallFrame frame = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value;
        string json = JsonSerializer.Serialize(trace.CustomTracerResult.Value, SerializerOptions);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.Eip8037Gas, Is.EqualTo(new TwoDimensionalGas(25000, 5000, 9000)));
            Assert.That(json, Does.Contain("""
              "regularGasUsed": "0x61a8",
              "stateGasUsed": "0x1388",
              "gasRefund": "0x2328",
              "stateGasReservoir": "0x12c",
            """.ReplaceLineEndings("\n")));
        }
    }

    [Test]
    public void Test_CallTrace_Amsterdam_EveryFrame_IncludesStateGasReservoir()
    {
        using GethLikeTxTrace trace = TraceAmsterdamTopCall(withSubFrame: true);
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(trace.CustomTracerResult!.Value, SerializerOptions));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json.RootElement.GetProperty("stateGasReservoir").GetString(), Is.EqualTo("0x12c"));
            JsonElement child = json.RootElement.GetProperty("calls")[0];
            Assert.That(child.GetProperty("stateGasReservoir").GetString(), Is.EqualTo("0xc8"));
            Assert.That(child.GetProperty("stateGasUsed").GetString(), Is.EqualTo("0x12c"));
            Assert.That(child.GetProperty("regularGasUsed").GetString(), Is.EqualTo("0x4dbc"));
            Assert.That(child.TryGetProperty("gasRefund", out _), Is.False);
        }
    }

    /// <remarks>
    /// The transaction funds the reservoir with 20 gas less than one new slot costs. A value call the balance check
    /// rejects and a precompile call leave it whole, the next child drains it, so the last child enters with an empty
    /// reservoir.
    /// </remarks>
    [Test]
    public void Call_trace_reports_the_state_gas_reservoir_at_frame_entry([Values] bool amsterdam)
    {
        ForkActivation activation = amsterdam ? MainnetSpecProvider.AmsterdamActivation : MainnetSpecProvider.CancunActivation;
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(activation);
        TestState.CreateAccount(TestItem.AddressC, 0);
        TestState.InsertCode(TestItem.AddressC, Prepare.EvmCode.PushData(1).PushData(1).Op(Instruction.SSTORE).Op(Instruction.STOP).Done, spec);
        TestState.CreateAccount(TestItem.AddressD, 0);
        TestState.InsertCode(TestItem.AddressD, Prepare.EvmCode.Op(Instruction.STOP).Done, spec);
        byte[] code = Prepare.EvmCode
            .CallWithValue(TestItem.AddressD, 1000, UInt256.MaxValue)
            .Call(IdentityPrecompile.Address, 1000)
            .Call(TestItem.AddressC, 200_000)
            .Call(TestItem.AddressD, 1000)
            .Op(Instruction.STOP)
            .Done;
        (Block block, Transaction tx) = PrepareTx(activation, Eip7825Constants.DefaultTxGasLimitCap + (ulong)GasCostOf.SSetState - 20, code,
            blockGasLimit: 2 * Eip7825Constants.DefaultTxGasLimitCap);
        using NativeCallTracer tracer = new(tx, spec, GetGethTraceOptions(null));

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);

        using GethLikeTxTrace result = tracer.BuildResult();
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(result.CustomTracerResult!.Value, SerializerOptions));
        JsonElement root = json.RootElement;
        JsonElement[] frames = [root, .. root.GetProperty("calls").EnumerateArray()];
        string?[] reservoirs = [.. frames.Select(static f => f.TryGetProperty("stateGasReservoir", out JsonElement r) ? r.GetString() : null)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.TryGetProperty("error", out _), Is.False);
            Assert.That(frames[1].GetProperty("error").GetString(), Is.EqualTo("insufficient balance for transfer"));
            Assert.That(reservoirs, Is.EqualTo(amsterdam
                ? [.. Enumerable.Repeat($"0x{GasCostOf.SSetState - 20:x}", 4), "0x0"]
                : new string?[5]));
        }
    }

    [Test]
    public void Call_trace_reports_negative_state_gas_when_a_child_clears_its_parents_slot([Values] bool reservoirFunded)
    {
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(MainnetSpecProvider.AmsterdamActivation);
        TestState.CreateAccount(TestItem.AddressC, 0);
        TestState.InsertCode(TestItem.AddressC, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.SSTORE).Done, spec);
        byte[] code = Prepare.EvmCode
            .PushData(1).PushData(0).Op(Instruction.SSTORE)
            .DelegateCall(TestItem.AddressC, 100_000)
            .Op(Instruction.STOP).Done;
        ulong reservoir = reservoirFunded ? (ulong)GasCostOf.SSetState : 0;
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.AmsterdamActivation,
            Eip7825Constants.DefaultTxGasLimitCap + reservoir, code, blockGasLimit: 2 * Eip7825Constants.DefaultTxGasLimitCap);
        using NativeCallTracer tracer = new(tx, spec, GetGethTraceOptions(null));

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);

        using GethLikeTxTrace result = tracer.BuildResult();
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(result.CustomTracerResult!.Value, SerializerOptions));
        JsonElement root = json.RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.GetProperty("calls")[0].GetProperty("stateGasUsed").GetString(), Is.EqualTo($"-0x{GasCostOf.SSetState:x}"));
            Assert.That(root.GetProperty("stateGasUsed").GetString(), Is.EqualTo("0x0"));
        }
    }

    public enum FailedChild { CallReverts, CreateReverts, CallHalts }

    /// <remarks>
    /// The child sets a new slot and fails, so its state gas is rolled back: a reverted child used its execution gas,
    /// whichever budget paid for the slot, and a halted child used all of its gas.
    /// </remarks>
    [Test]
    public void Call_trace_reports_a_failed_frame_after_its_state_gas_rollback(
        [Values] FailedChild child, [Values(0UL, 1_000UL, 1_000_000UL)] ulong reservoir)
    {
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(MainnetSpecProvider.AmsterdamActivation);
        bool halts = child == FailedChild.CallHalts;
        Prepare setSlot = Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE);
        byte[] failing = halts ? setSlot.Op(Instruction.INVALID).Done : setSlot.PushData(0).PushData(0).Op(Instruction.REVERT).Done;
        byte[] code;
        if (child == FailedChild.CreateReverts)
        {
            code = Prepare.EvmCode.Create(failing, 0).Op(Instruction.STOP).Done;
        }
        else
        {
            TestState.CreateAccount(TestItem.AddressC, 0);
            TestState.InsertCode(TestItem.AddressC, failing, spec);
            code = Prepare.EvmCode.Call(TestItem.AddressC, 300_000).Op(Instruction.STOP).Done;
        }
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.AmsterdamActivation, Eip7825Constants.DefaultTxGasLimitCap + reservoir, code,
            blockGasLimit: 2 * Eip7825Constants.DefaultTxGasLimitCap);
        using NativeCallTracer tracer = new(tx, spec, GetGethTraceOptions(null));
        ParityLikeTxTracer parity = new(block, tx, ParityTraceTypes.Trace);

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), new CompositeTxTracer(tracer, parity));

        using GethLikeTxTrace result = tracer.BuildResult();
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(result.CustomTracerResult!.Value, SerializerOptions));
        JsonElement frame = json.RootElement.GetProperty("calls")[0];
        // Four pushes and the SSTORE's execution charge; a REVERT of no data is free.
        const ulong execution = 4 * GasCostOf.VeryLow + Eip8038Constants.ColdStorageAccess + Eip8038Constants.StorageWrite;
        string expectedGasUsed = halts ? frame.GetProperty("gas").GetString()! : $"0x{execution:x}";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.GetProperty("error").GetString(), Is.EqualTo(halts ? "invalid opcode: INVALID" : "execution reverted"));
            Assert.That(frame.GetProperty("gasUsed").GetString(), Is.EqualTo(expectedGasUsed));
            Assert.That(frame.GetProperty("regularGasUsed").GetString(), Is.EqualTo(expectedGasUsed));
            Assert.That(frame.GetProperty("stateGasUsed").GetString(), Is.EqualTo("0x0"));
            // The trace_* tracer takes no state-gas reports, so the frame's gas comes from the VM as well.
            if (!halts) Assert.That(parity.BuildResult().Action!.Subtraces[0].Result!.GasUsed, Is.EqualTo(execution));
        }
    }

    /// <remarks>The creating frame pays for the new account, so the creation's own state gas is its code deposit.</remarks>
    [Test]
    public void Call_trace_reports_the_state_gas_of_a_nested_creation([Values] bool reservoirFunded)
    {
        const int codeLength = 3;
        const ulong reservoir = 1_000_000;
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(MainnetSpecProvider.AmsterdamActivation);
        byte[] code = Prepare.EvmCode.Create(Prepare.EvmCode.ForInitOf(new byte[codeLength]).Done, 0).Op(Instruction.STOP).Done;
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.AmsterdamActivation,
            Eip7825Constants.DefaultTxGasLimitCap + (reservoirFunded ? reservoir : 0), code, blockGasLimit: 2 * Eip7825Constants.DefaultTxGasLimitCap);
        using NativeCallTracer tracer = new(tx, spec, GetGethTraceOptions(null));

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);

        using GethLikeTxTrace result = tracer.BuildResult();
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(result.CustomTracerResult!.Value, SerializerOptions));
        JsonElement create = json.RootElement.GetProperty("calls")[0];
        const ulong deposit = (ulong)GasCostOf.CodeDepositState * codeLength;
        // The init code's four pushes and its MSTORE of the first memory word, then the execution charge of a one-word deposit.
        const ulong execution = 5 * GasCostOf.VeryLow + GasCostOf.Memory + GasCostOf.CodeDepositExecutionPerWord;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.TryGetProperty("error", out _), Is.False);
            Assert.That(create.GetProperty("stateGasUsed").GetString(), Is.EqualTo($"0x{deposit:x}"));
            Assert.That(create.GetProperty("regularGasUsed").GetString(), Is.EqualTo($"0x{execution:x}"));
            Assert.That(create.GetProperty("gasUsed").GetString(), Is.EqualTo($"0x{execution + (reservoirFunded ? 0 : deposit):x}"));
            Assert.That(create.GetProperty("stateGasReservoir").GetString(),
                Is.EqualTo(reservoirFunded ? $"0x{reservoir - (ulong)GasCostOf.CreateState:x}" : "0x0"));
        }
    }

    [Test]
    public void Call_trace_reports_a_selfdestruct_frame_without_gas_on_Amsterdam()
    {
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(MainnetSpecProvider.AmsterdamActivation);
        // The beneficiary is new, so the opcode draws state gas from a reservoir that stays funded.
        byte[] code = Prepare.EvmCode.PushData(TestItem.AddressF).Op(Instruction.SELFDESTRUCT).Done;
        (Block block, Transaction tx) = PrepareTx(MainnetSpecProvider.AmsterdamActivation, Eip7825Constants.DefaultTxGasLimitCap + 1_000_000, code,
            blockGasLimit: 2 * Eip7825Constants.DefaultTxGasLimitCap);
        using NativeCallTracer tracer = new(tx, spec, GetGethTraceOptions(null));

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);

        using GethLikeTxTrace result = tracer.BuildResult();
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(result.CustomTracerResult!.Value, SerializerOptions));
        JsonElement frame = json.RootElement.GetProperty("calls")[0];
        string[] gasFields = ["gas", "gasUsed", "regularGasUsed", "stateGasUsed", "stateGasReservoir"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.GetProperty("type").GetString(), Is.EqualTo("SELFDESTRUCT"));
            Assert.That(gasFields.Select(field => frame.GetProperty(field).GetString()), Is.All.EqualTo("0x0"));
        }
    }

    [Test]
    public void Test_CallTrace_Amsterdam_SubFrames_OmitTransactionSettlement()
    {
        using GethLikeTxTrace trace = TraceAmsterdamTopCall(withSubFrame: true);
        NativeCallTracerCallFrame frame = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.Eip8037Gas, Is.Not.Null, "top frame carries the two-dimensional gas");
            Assert.That(frame.Calls, Has.Count.EqualTo(1));
            Assert.That(frame.Calls[0].Eip8037Gas, Is.Null, "sub-frames omit transaction settlement");
        }
    }

    [Test]
    public void Test_CallTrace_DeepNesting_DoesNotThrow()
    {
        using NativeCallTracerCallFrame root = BuildLinearCallChain(VirtualMachineStatics.MaxCallDepth);
        GethLikeCustomTrace customTrace = new() { Value = root };

        Assert.That(
            () => JsonSerializer.Serialize(customTrace, EthereumJsonSerializer.JsonOptions),
            Throws.Nothing);
    }

    [Test]
    public void Test_CallTrace_LeafFrame_OmitsCalls([Values] bool callsTouched)
    {
        using NativeCallTracerCallFrame frame = BuildLinearCallChain(1);
        if (callsTouched)
        {
            Assert.That(frame.Calls, Is.Empty);
        }

        string json = JsonSerializer.Serialize(frame, EthereumJsonSerializer.JsonOptions);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Is.EqualTo("""{"type":"CALL","from":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","to":"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358","gas":"0x186a0","gasUsed":"0xc350","input":"0x"}"""));
            Assert.That(frame.HasCalls, Is.EqualTo(callsTouched), "serializing a leaf frame must not allocate its calls list");
        }
    }

    [Test]
    public void Test_CallTrace_EveryFrameField_Serializes()
    {
        using NativeCallTracerCallFrame root = new()
        {
            Type = Instruction.CALL,
            From = TestItem.AddressA,
            To = TestItem.AddressB,
            Value = 1,
            Gas = 100_000,
            GasUsed = 50_000,
            Eip8037Gas = new TwoDimensionalGas(25_000, 5_000, 9_000),
            Input = new byte[] { 0x12, 0x34 },
            Output = new byte[] { 0xab },
            Error = "execution reverted",
            RevertReason = "reason",
            Logs = new ArrayPoolList<NativeCallTracerLogEntry>(1) { new(TestItem.AddressC, [0xcd], [TestItem.KeccakA], 3, 1) }
        };
        root.Calls.Add(new NativeCallTracerCallFrame { Type = Instruction.STATICCALL, Gas = 1, GasUsed = 0 });

        string json = JsonSerializer.Serialize(root, EthereumJsonSerializer.JsonOptions);

        Assert.That(json, Is.EqualTo("""{"type":"CALL","from":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","to":"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358","value":"0x1","gas":"0x186a0","gasUsed":"0xc350","regularGasUsed":"0x61a8","stateGasUsed":"0x1388","gasRefund":"0x2328","stateGasReservoir":"0x0","input":"0x1234","output":"0xab","error":"execution reverted","revertReason":"reason","logs":[{"address":"0x76e68a8696537e4141926f3e528733af9e237d69","data":"0xcd","topics":["0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760"],"index":"0x3","position":"0x1"}],"calls":[{"type":"STATICCALL","from":null,"gas":"0x1","gasUsed":"0x0","regularGasUsed":"0x0","stateGasUsed":"0x0","stateGasReservoir":"0x0","input":"0x"}]}"""));
    }

    [Test]
    public void Test_CallTrace_DeepNesting_StreamedJsonIsComplete()
    {
        int depth = VirtualMachineStatics.MaxCallDepth;
        using NativeCallTracerCallFrame root = BuildLinearCallChain(depth);
        GethLikeCustomTrace customTrace = new() { Value = root };

        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream, new JsonWriterOptions { SkipValidation = true, MaxDepth = EthereumJsonSerializer.DefaultMaxDepth }))
        {
            JsonSerializer.Serialize(writer, customTrace, EthereumJsonSerializer.JsonOptions);
        }

        string output = Encoding.UTF8.GetString(stream.ToArray());

        using JsonDocument document = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = EthereumJsonSerializer.DefaultMaxDepth });
        JsonElement element = document.RootElement;
        int observed = 1;
        while (element.TryGetProperty("calls", out JsonElement calls))
        {
            Assert.That(calls.GetArrayLength(), Is.EqualTo(1), $"frame at depth {observed} should have one child");
            element = calls[0];
            observed++;
        }
        Assert.That(observed, Is.EqualTo(depth), "deserialized frame chain depth should match the constructed depth");
    }

    [Test]
    public void Test_CallTrace_DeepNesting_FailsBeyondMaxDepth()
    {
        int boundary = EthereumJsonSerializer.DefaultMaxDepth / 2;

        using NativeCallTracerCallFrame atBoundary = BuildLinearCallChain(boundary);
        Assert.That(
            () => JsonSerializer.Serialize(new GethLikeCustomTrace { Value = atBoundary }, EthereumJsonSerializer.JsonOptions),
            Throws.Nothing,
            $"chain of {boundary} frames must serialize");

        using NativeCallTracerCallFrame justOver = BuildLinearCallChain(boundary + 1);
        Assert.That(
            () => JsonSerializer.Serialize(new GethLikeCustomTrace { Value = justOver }, EthereumJsonSerializer.JsonOptions),
            Throws.TypeOf<JsonException>()
                .With.InnerException.TypeOf<InvalidOperationException>()
                .And.InnerException.Message.EqualTo(
                    $"CurrentDepth ({EthereumJsonSerializer.DefaultMaxDepth}) is equal to or larger than the maximum allowed depth of {EthereumJsonSerializer.DefaultMaxDepth}. Cannot write the next JSON object or array."),
            $"chain of {boundary + 1} frames must throw the writer's depth-too-large error");
    }

    private static NativeCallTracerCallFrame BuildLinearCallChain(int depth)
    {
        NativeCallTracerCallFrame root = new()
        {
            Type = Instruction.CALL,
            From = TestItem.AddressA,
            To = TestItem.AddressB,
            Gas = 100_000,
            GasUsed = 50_000,
        };
        NativeCallTracerCallFrame current = root;
        for (int i = 1; i < depth; i++)
        {
            NativeCallTracerCallFrame child = new()
            {
                Type = Instruction.CALL,
                From = TestItem.AddressA,
                To = TestItem.AddressB,
                Gas = 100_000,
                GasUsed = 50_000,
            };
            current.Calls.Add(child);
            current = child;
        }
        return root;
    }

    private byte[] CreateNestedCallsCode(bool revertParentCall = false, bool revertCreateCall = false)
    {
        byte[] deployedCode = new byte[3];

        byte[] initCode = Prepare.EvmCode.ForInitOf(deployedCode).Done;

        Prepare createCodePrepare = Prepare.EvmCode
            .Create(initCode, 0)
            .Log(0, 0, [TestItem.KeccakA, TestItem.KeccakB]);
        byte[] createCode = revertCreateCall ? createCodePrepare.Revert(0, 0).Done : createCodePrepare.STOP().Done;

        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, createCode, Spec);
        Prepare callCodePrepare = Prepare.EvmCode
            .CallWithInput(TestItem.AddressC, 50000, SampleHexData1)
            .DelegateCall(TestItem.AddressC, 50000)
            .Log(0, 0);
        return revertParentCall ? callCodePrepare.Revert(0, 0).Done : callCodePrepare.Done;
    }
}
