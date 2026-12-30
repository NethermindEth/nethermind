// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Nethermind.Specs.Forks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.FourByte;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Noop;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Preimage;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.StateGas;
using Nethermind.Blockchain.Tracing.ParityStyle;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.Test.Tracing;

[NonParallelizable]
public class GethLikeNativeTracerFactoryTests
{
    private readonly Block _block = Build.A.Block.TestObject;
    private readonly Transaction _tx = Build.A.Transaction.TestObject;
    private readonly string _disposeTrackingTracerName = $"{nameof(GethLikeNativeTracerFactoryTests)}-{Guid.NewGuid():N}";
    private DisposeTrackingTracer _createdTracer = null!;

    [OneTimeSetUp]
    public void RegisterDisposeTrackingTracer() => GethLikeNativeTracerFactory.RegisterTracer(
        _disposeTrackingTracerName, (options, _, _, _) => _createdTracer = new DisposeTrackingTracer(options));

    [TestCase("bad", true)]
    [TestCase("5s", false)]
    public void CreateTracer_DisposesOnlyWhenTimeoutValidationFails(string timeout, bool invalid)
    {
        GethTraceOptions options = new() { Tracer = _disposeTrackingTracerName, ParsedTimeout = CustomTimeDurationConverter.Parse(timeout) };
        _createdTracer = null!;

        if (invalid)
        {
            Assert.Throws<TraceDurationFormatException>(() => GethLikeNativeTracerFactory.CreateTracer(
                options, _block, _tx, null!, Substitute.For<IReleaseSpec>()));
            Assert.That(_createdTracer, Is.Not.Null, "tracer construction must precede timeout validation");
        }
        else
        {
            using GethLikeNativeTxTracer tracer = GethLikeNativeTracerFactory.CreateTracer(
                options, _block, _tx, null!, Substitute.For<IReleaseSpec>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer, Is.SameAs(_createdTracer));
                Assert.That(_createdTracer.DisposeCalls, Is.Zero);
            }
        }

        Assert.That(_createdTracer.DisposeCalls, Is.EqualTo(1));
    }

    [Test]
    public void FlatCallTracer_reuses_block_tracer_without_retaining_frames()
    {
        GethTraceOptions options = new() { Tracer = "flatCallTracer" };
        GethLikeBlockNativeTracer tracer = new(null, (block, tx) =>
            GethLikeNativeTracerFactory.CreateTracer(options, block, tx, null!, Cancun.Instance));
        JsonElement previous = default;
        for (int i = 0; i < 2; i++)
        {
            Block block = Build.A.Block.WithNumber((ulong)i + 1).WithTransactions(_tx).TestObject;
            tracer.StartNewBlockTrace(block);
            using (ITxTracer txTracer = ((IBlockTracer)tracer).StartNewTxTrace(_tx))
            {
                txTracer.ReportAction(100, 0, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
                txTracer.ReportActionEnd(50, new byte[] { (byte)i });
                txTracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(50, 50), [(byte)i], []);
                tracer.EndTxTrace();
            }
            tracer.EndBlockTrace();
            using GethLikeTxTrace result = tracer.BuildResult().Single();
            Assert.That(tracer.BuildResult().Single(), Is.SameAs(result));
            JsonElement rows = (JsonElement)result.CustomTracerResult!.Value;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(rows.GetArrayLength(), Is.EqualTo(1));
                Assert.That(rows[0].GetProperty("blockNumber").GetUInt64(), Is.EqualTo((ulong)i + 1));
                Assert.That(rows[0].GetProperty("result").GetProperty("output").GetString(), Is.EqualTo(i == 0 ? "0x00" : "0x01"));
                if (i == 1) Assert.That(previous[0].GetProperty("blockNumber").GetUInt64(), Is.EqualTo(1));
            }
            previous = rows;
        }
    }

    [Test]
    public void FlatCallTracer_writes_prefixed_lowercase_byte_payloads(
        [Values(0, 3, 4096)] int length,
        [Values(ExecutionType.CALL, ExecutionType.CALLCODE, ExecutionType.DELEGATECALL, ExecutionType.STATICCALL, ExecutionType.CREATE, ExecutionType.CREATE2)] ExecutionType callType)
    {
        bool create = callType is ExecutionType.CREATE or ExecutionType.CREATE2;
        byte[] payload = new byte[length];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 127 % 256);
        using NativeFlatCallTracer tracer = new(_tx, _block, Cancun.Instance, new());
        UInt256 value = length == 4096 ? UInt256.MaxValue : UInt256.Zero;
        tracer.ReportAction(100, value, TestItem.AddressA, TestItem.AddressB, payload, callType);
        if (create) tracer.ReportActionEnd(50, TestItem.AddressB, payload);
        else tracer.ReportActionEnd(50, payload);
        tracer.MarkAsSuccess(TestItem.AddressB, new GasConsumed(50, 50), payload, []);

        using GethLikeTxTrace result = tracer.BuildResult();
        JsonElement rows = (JsonElement)result.CustomTracerResult!.Value;
        string expected = $"\"0x{Convert.ToHexStringLower(payload)}\"";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rows.GetArrayLength(), Is.EqualTo(1));
            Assert.That(rows[0].GetProperty("action").GetProperty(create ? "creationMethod" : "callType").GetString(), Is.EqualTo(callType.ToString().ToLowerInvariant()));
            Assert.That(rows[0].GetProperty("action").GetProperty(create ? "init" : "input").GetRawText(), Is.EqualTo(expected));
            Assert.That(rows[0].GetProperty("result").GetProperty(create ? "code" : "output").GetRawText(), Is.EqualTo(expected));
            JsonElement action = rows[0].GetProperty("action");
            JsonElement outcome = rows[0].GetProperty("result");
            Assert.That(action.GetProperty("from").GetString(), Is.EqualTo(TestItem.AddressA.ToString()));
            Assert.That((create ? outcome.GetProperty("address") : action.GetProperty("to")).GetString(), Is.EqualTo(TestItem.AddressB.ToString()));
            Assert.That(action.GetProperty("gas").GetString(), Is.EqualTo($"0x{_tx.GasLimit:x}"));
            Assert.That(outcome.GetProperty("gasUsed").GetString(), Is.EqualTo("0x32"));
            if (callType == ExecutionType.STATICCALL) Assert.That(action.TryGetProperty("value", out _), Is.False);
            else Assert.That(action.GetProperty("value").GetString(), Is.EqualTo(length == 4096 ? "0x" + new string('f', 64) : "0x0"));
        }
    }

    [Test]
    public void FlatCallTracer_preserves_metadata_snapshot_and_synthetic_nulls([Values] bool isTraceCall, [Values] bool missingHashes)
    {
        Transaction tx = Build.A.Transaction.TestObject;
        tx.Hash = missingHashes ? null : TestItem.KeccakA;
        Block block = Build.A.Block.WithNumber(7).WithTransactions(tx).TestObject;
        block.Header.Hash = missingHashes ? null : TestItem.KeccakB;
        using NativeFlatCallTracer tracer = new(tx, block, Cancun.Instance, new() { IsTraceCall = isTraceCall });
        block.Header.Hash = TestItem.KeccakC;
        tx.Hash = TestItem.KeccakD;
        tracer.ReportAction(100, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
        tracer.ReportAction(80, 0, TestItem.AddressB, TestItem.AddressC, default, ExecutionType.CALL);
        tracer.ReportActionEnd(40, ReadOnlyMemory<byte>.Empty);
        tracer.ReportActionEnd(20, ReadOnlyMemory<byte>.Empty);

        using GethLikeTxTrace result = tracer.BuildResult();
        JsonElement rows = (JsonElement)result.CustomTracerResult!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.BuildResult(), Is.SameAs(result));
            Assert.That(result.TxHash, Is.EqualTo(missingHashes ? null : TestItem.KeccakA));
            Assert.That(rows.GetArrayLength(), Is.EqualTo(2));
            foreach (JsonElement row in rows.EnumerateArray())
            {
                Assert.That(row.GetProperty("blockHash").GetString(), Is.EqualTo(isTraceCall || missingHashes ? null : TestItem.KeccakB.ToString()));
                Assert.That(row.GetProperty("transactionHash").GetString(), Is.EqualTo(isTraceCall || missingHashes ? null : TestItem.KeccakA.ToString()));
                Assert.That(row.GetProperty("blockNumber").GetUInt64(), Is.EqualTo(isTraceCall ? 0UL : 7UL));
                Assert.That(row.GetProperty("transactionPosition").GetInt32(), Is.Zero);
            }
        }
    }

    [Test]
    public void FlatCallTracer_root_only_materialization_observes_cancellation([Values] bool cancelled, [Values] bool useDeadline)
    {
        using CancellationTokenSource cancellation = new();
        using GethTraceDeadline deadline = new(useDeadline ? cancellation.Token : default);
        GethTraceOptions options = new()
        {
            ExecutionCancellationToken = useDeadline ? default : cancellation.Token,
            DeadlineScope = new() { Current = deadline }
        };
        using NativeFlatCallTracer tracer = new(_tx, _block, Cancun.Instance, options);
        tracer.ReportAction(100, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
        tracer.ReportActionEnd(50, ReadOnlyMemory<byte>.Empty);

        if (cancelled) cancellation.Cancel();

        if (cancelled)
        {
            OperationCanceledException exception = Assert.Throws<OperationCanceledException>(() => tracer.BuildResult())!;
            Assert.That(exception.CancellationToken, Is.EqualTo(useDeadline ? deadline.Token : cancellation.Token));
        }
        else
        {
            using GethLikeTxTrace result = tracer.BuildResult();
            JsonElement rows = (JsonElement)result.CustomTracerResult!.Value;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(rows.GetArrayLength(), Is.EqualTo(1));
                Assert.That(rows[0].GetProperty("subtraces").GetInt32(), Is.Zero);
                Assert.That(rows[0].GetProperty("traceAddress").GetArrayLength(), Is.Zero);
            }
        }
    }

    [Test]
    public void FlatCallTracer_without_a_root_fails_instead_of_returning_an_empty_array()
    {
        using GethLikeNativeTxTracer tracer = GethLikeNativeTracerFactory.CreateTracer(
            new() { Tracer = "flatCallTracer" }, _block, _tx, null!, Cancun.Instance);
        Assert.Throws<System.IO.InvalidDataException>(() => tracer.BuildResult());
    }

    [TestCase("{\"includePrecompiles\":true,\"includePrecompiles\":null,\"convertParityErrors\":true,\"convertParityErrors\":null}", true)]
    [TestCase("{\"INCLUDEPRECOMPILES\":true,\"ConvertParityErrors\":true}", true)]
    [TestCase("{\"includePrecompiles\":true,\"includePrecompiles\":false,\"convertParityErrors\":true,\"convertParityErrors\":false}", false)]
    public void FlatCallTracer_config_preserves_geth_boolean_semantics(string config, bool expected)
    {
        using JsonDocument document = JsonDocument.Parse(config);
        NativeFlatCallTracer.JsonConfig parsed =
            NativeFlatCallTracer.ParseConfig(document.RootElement);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.IncludePrecompiles, Is.EqualTo(expected));
            Assert.That(parsed.ConvertParityErrors, Is.EqualTo(expected));
        }
    }

    [TestCase("callTracer", """{"onlyTopCall":"abc"}""", "json: cannot unmarshal string into Go struct field callTracerConfig.onlyTopCall of type bool")]
    [TestCase("callTracer", """{"OnlyTopCall":"abc"}""", "json: cannot unmarshal string into Go struct field callTracerConfig.onlyTopCall of type bool")]
    [TestCase("prestateTracer", """{"diffMode":false,"DIFFMODE":0}""", "json: cannot unmarshal number into Go struct field PrestateTracerConfig.diffMode of type bool")]
    [TestCase("callTracer", """{"withLog":1}""", "json: cannot unmarshal number into Go struct field callTracerConfig.withLog of type bool")]
    [TestCase("prestateTracer", """{"diffMode":{}}""", "json: cannot unmarshal object into Go struct field PrestateTracerConfig.diffMode of type bool")]
    [TestCase("prestateTracer", """{"disableStorage":[]}""", "json: cannot unmarshal array into Go struct field PrestateTracerConfig.disableStorage of type bool")]
    [TestCase("erc7562Tracer", "[]", "json: cannot unmarshal array into Go value of type native.erc7562TracerConfig")]
    [TestCase("erc7562Tracer", "{\"withLog\":1}", "json: cannot unmarshal number into Go struct field erc7562TracerConfig.withLog of type bool")]
    [TestCase("callTracer", "\"x\"", "json: cannot unmarshal string into Go value of type native.callTracerConfig")]
    [TestCase("prestateTracer", "[]", "json: cannot unmarshal array into Go value of type native.PrestateTracerConfig")]
    [TestCase("prestateTracer", "1", "json: cannot unmarshal number into Go value of type native.PrestateTracerConfig")]
    public void ValidateTracerConfig_ReportsGoUnmarshalError(string tracer, string config, string message)
    {
        using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(config);
        GethTraceOptions options = new() { Tracer = tracer, TracerConfig = document.RootElement };

        Assert.That(() => GethLikeNativeTracerFactory.ValidateTracerConfig(options),
            Throws.TypeOf<NativeTracerConfigException>().With.Message.EqualTo(message));
    }

    [TestCase("out of gas", "Out of gas")]
    [TestCase("out of gas: not enough gas for reentrancy sentry", "Out of gas")]
    public void FlatCallTracer_converts_only_geth_error_mappings(string error, string expected)
    {
        using JsonDocument config = JsonDocument.Parse("{\"convertParityErrors\":true}");
        using NativeFlatCallTracer tracer = new(_tx, _block, Cancun.Instance,
            new() { TracerConfig = config.RootElement });
        tracer.ReportAction(100, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
        tracer.ReportActionErrorDetails(error);
        tracer.ReportActionError(EvmExceptionType.OutOfGas);
        tracer.MarkAsFailed(TestItem.AddressB, new GasConsumed(100, 100), [], error);
        using GethLikeTxTrace result = tracer.BuildResult();
        JsonElement rows = (JsonElement)result.CustomTracerResult!.Value;
        Assert.That(rows[0].GetProperty("error").GetString(), Is.EqualTo(expected));
    }

    [Test]
    public void FlatCallTracer_writes_zero_for_missing_nested_value(
        [Values(ExecutionType.CALL, ExecutionType.STATICCALL, ExecutionType.DELEGATECALL, ExecutionType.CALLCODE)] ExecutionType callType)
    {
        using NativeFlatCallTracer tracer = new(_tx, _block, Cancun.Instance, new());
        tracer.ReportAction(100, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
        tracer.ReportAction(50, 1, TestItem.AddressB, TestItem.AddressC, default, callType);
        tracer.ReportActionEnd(25, ReadOnlyMemory<byte>.Empty);
        tracer.ReportActionEnd(20, ReadOnlyMemory<byte>.Empty);
        using GethLikeTxTrace result = tracer.BuildResult();
        JsonElement rows = (JsonElement)result.CustomTracerResult!.Value;
        JsonElement action = rows[1].GetProperty("action");
        Assert.That(action.GetProperty("value").GetString(), Is.EqualTo(callType == ExecutionType.STATICCALL ? "0x0" : "0x1"));
    }

    [Test]
    public void FlatCallTracer_writes_preorder_trace_addresses()
    {
        using NativeFlatCallTracer tracer = new(_tx, _block, Cancun.Instance, new());
        tracer.ReportAction(100, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
        tracer.ReportAction(90, 0, TestItem.AddressB, TestItem.AddressC, default, ExecutionType.CALL);
        tracer.ReportAction(80, 0, TestItem.AddressC, TestItem.AddressD, default, ExecutionType.CALL);
        tracer.ReportActionEnd(70, ReadOnlyMemory<byte>.Empty);
        tracer.ReportAction(60, 0, TestItem.AddressC, TestItem.AddressD, default, ExecutionType.CALL);
        tracer.ReportAction(50, 0, TestItem.AddressD, TestItem.AddressE, default, ExecutionType.CALL);
        tracer.ReportActionEnd(40, ReadOnlyMemory<byte>.Empty);
        tracer.ReportActionEnd(30, ReadOnlyMemory<byte>.Empty);
        tracer.ReportActionEnd(20, ReadOnlyMemory<byte>.Empty);
        tracer.ReportAction(15, 0, TestItem.AddressB, TestItem.AddressE, default, ExecutionType.CALL);
        tracer.ReportActionEnd(10, ReadOnlyMemory<byte>.Empty);
        tracer.ReportActionEnd(5, ReadOnlyMemory<byte>.Empty);
        using GethLikeTxTrace result = tracer.BuildResult();
        JsonElement rows = (JsonElement)result.CustomTracerResult!.Value;
        int[][] addresses = [.. rows.EnumerateArray().Select(static row => row.GetProperty("traceAddress").EnumerateArray().Select(static i => i.GetInt32()).ToArray())];
        int[] subtraces = [.. rows.EnumerateArray().Select(static row => row.GetProperty("subtraces").GetInt32())];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(addresses, Is.EqualTo(new[] { [], [0], [0, 0], [0, 1], [0, 1, 0], new[] { 1 } }));
            Assert.That(subtraces, Is.EqualTo(new[] { 2, 2, 0, 1, 0, 0 }));
        }
    }

    [TestCase(new[] { 0, 1, 2, 2, 0, 1, -1, 1 })]
    public void FlatCallTracer_reports_transaction_position(int[] positions)
    {
        Transaction[] transactions = [.. Enumerable.Range(0, 3).Select(i => Build.A.Transaction.WithNonce((ulong)i).TestObject)];
        Block block = Build.A.Block.WithTransactions(transactions).TestObject;
        foreach (int position in positions)
        {
            Transaction tx = position < 0 ? Build.A.Transaction.WithNonce(9).TestObject : transactions[position];
            using NativeFlatCallTracer tracer = new(tx, block, Cancun.Instance, new());
            tracer.ReportAction(100, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
            tracer.ReportActionEnd(25, ReadOnlyMemory<byte>.Empty);
            using GethLikeTxTrace result = tracer.BuildResult();
            JsonElement rows = (JsonElement)result.CustomTracerResult!.Value;
            Assert.That(rows[0].GetProperty("transactionPosition").GetInt32(), Is.EqualTo(position));
        }
    }

    [Test]
    public void FlatCallTracer_skips_precompile_payloads_and_balances_callbacks(
        [Values(ExecutionType.CALL, ExecutionType.STATICCALL)] ExecutionType callType,
        [Values("end", "createEnd", "revert", "error", "rejected")] string exit)
    {
        using NativeFlatCallTracer tracer = new(_tx, _block, Cancun.Instance, new());
        using UnreadableMemory payload = new();
        Address precompile = new("0x0000000000000000000000000000000000000004");
        tracer.ReportAction(100, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
        if (exit == "rejected")
        {
            tracer.ReportRejectedAction(50, 50, 0, TestItem.AddressB, precompile, payload.Memory,
                callType, EvmExceptionType.NotEnoughBalance);
        }
        else
        {
            tracer.ReportAction(50, 0, TestItem.AddressB, precompile, payload.Memory, callType);
            tracer.ReportRejectedAction(25, 25, 0, precompile, TestItem.AddressC, payload.Memory,
                ExecutionType.CALL, EvmExceptionType.CallDepthExceeded);
            tracer.ReportActionErrorDetails("excluded error");
            switch (exit)
            {
                case "end": tracer.ReportActionEnd(25, payload.Memory); break;
                case "createEnd": tracer.ReportActionEnd(25, precompile, payload.Memory); break;
                case "revert": tracer.ReportActionRevert(25, payload.Memory); break;
                case "error": tracer.ReportActionError(EvmExceptionType.OutOfGas); break;
            }
        }
        // A rejected retained sibling is atomic too; the following sibling must still attach to the root.
        tracer.ReportRejectedAction(50, 50, 0, TestItem.AddressB, TestItem.AddressC, default,
            ExecutionType.CALL, EvmExceptionType.NotEnoughBalance);
        tracer.ReportAction(50, 0, TestItem.AddressB, TestItem.AddressC, new byte[] { 0x12 }, ExecutionType.CALL);
        tracer.ReportActionEnd(25, new byte[] { 0x34 });
        tracer.ReportActionEnd(20, ReadOnlyMemory<byte>.Empty);
        using GethLikeTxTrace result = tracer.BuildResult();
        JsonElement rows = (JsonElement)result.CustomTracerResult!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rows.GetArrayLength(), Is.EqualTo(3));
            Assert.That(rows[0].GetProperty("subtraces").GetInt32(), Is.EqualTo(2));
            Assert.That(rows[0].TryGetProperty("error", out _), Is.False);
            Assert.That(rows[1].GetProperty("traceAddress")[0].GetInt32(), Is.Zero);
            Assert.That(rows[1].GetProperty("error").GetString(), Is.EqualTo("insufficient balance for transfer"));
            Assert.That(rows[2].GetProperty("traceAddress")[0].GetInt32(), Is.EqualTo(1));
            Assert.That(rows[2].GetProperty("action").GetProperty("input").GetString(), Is.EqualTo("0x12"));
            Assert.That(rows[2].GetProperty("result").GetProperty("output").GetString(), Is.EqualTo("0x34"));
            Assert.That(rows[2].GetProperty("result").GetProperty("gasUsed").GetString(), Is.EqualTo("0x19"));
        }
    }

    private sealed class UnreadableMemory : MemoryManager<byte>
    {
        public override Memory<byte> Memory => CreateMemory(1);
        public override Span<byte> GetSpan() => throw new InvalidOperationException("Excluded payload must not be read");
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class DisposeTrackingTracer(GethTraceOptions options) : GethLikeNativeTxTracer(options)
    {
        public int DisposeCalls { get; private set; }
        public override void Dispose() => DisposeCalls++;
    }

    [Test]
    public void Erc7562Tracer_rejects_frame_transactions_before_allocating_call_frames([Values(0, 1, 2)] int frameCount)
    {
        Transaction tx = Build.A.Transaction.WithType(TxType.FrameTx).TestObject;
        tx.Frames = new TxFrame[frameCount];
        for (int i = 0; i < frameCount; i++)
            tx.Frames[i] = new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, 100, 0, ReadOnlyMemory<byte>.Empty);
        TraceDataBudget budget = new(4096);
        Assert.That(() => GethLikeNativeTracerFactory.CreateTracer(
                new() { Tracer = "erc7562Tracer", NativeTraceDataBudget = budget }, _block, tx, null!, Cancun.Instance),
            Throws.TypeOf<NativeErc7562Tracer.UnsupportedFrameTransactionException>().With.Message.EqualTo("erc7562Tracer does not support EIP-8141 frame transactions"));
        Assert.That(budget.Used, Is.Zero);
    }

    [Test]
    public void Erc7562Tracer_materialization_observes_cancellation([Values] bool useDeadline)
    {
        using CancellationTokenSource cancellation = new();
        using GethTraceDeadline deadline = new(useDeadline ? cancellation.Token : default);
        using GethLikeNativeTxTracer tracer = GethLikeNativeTracerFactory.CreateTracer(new()
        {
            Tracer = "erc7562Tracer",
            ExecutionCancellationToken = useDeadline ? default : cancellation.Token,
            DeadlineScope = new() { Current = deadline }
        }, _block, _tx, null!, Cancun.Instance);
        tracer.ReportAction(100, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
        tracer.ReportActionEnd(50, ReadOnlyMemory<byte>.Empty);
        cancellation.Cancel();
        OperationCanceledException exception = Assert.Throws<OperationCanceledException>(() => tracer.BuildResult())!;
        Assert.That(exception.CancellationToken, Is.EqualTo(useDeadline ? deadline.Token : cancellation.Token));
    }

    [Test]
    public void Erc7562Tracer_selfdestruct_metadata_follows_action_outcome([Values] bool fails)
    {
        using GethLikeNativeTxTracer tracer = GethLikeNativeTracerFactory.CreateTracer(
            new() { Tracer = "erc7562Tracer" }, _block, _tx, null!, Cancun.Instance);
        tracer.ReportAction(100, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
        tracer.ReportSelfDestruct(TestItem.AddressB, 0, TestItem.AddressC);
        if (fails) tracer.ReportActionError(EvmExceptionType.OutOfGas);
        else tracer.ReportActionEnd(50, ReadOnlyMemory<byte>.Empty);
        using GethLikeTxTrace result = tracer.BuildResult();
        JsonElement root = (JsonElement)result.CustomTracerResult!.Value;
        Assert.That(root.TryGetProperty("calls", out JsonElement calls), Is.EqualTo(!fails));
        if (!fails) Assert.That(calls[0].GetProperty("type").GetString(), Is.EqualTo("SELFDESTRUCT"));
    }

    [Test]
    public void Erc7562Tracer_detaches_native_payloads_and_releases_retained_budget()
    {
        TraceDataBudget budget = new(32768);
        using GethLikeNativeTxTracer tracer = GethLikeNativeTracerFactory.CreateTracer(
            new() { Tracer = "erc7562Tracer", NativeTraceDataBudget = budget }, _block, _tx, null!, Cancun.Instance);
        tracer.ReportAction(100, 0, TestItem.AddressA, TestItem.AddressB, default, ExecutionType.CALL);
        tracer.ReportAction(50, 0, TestItem.AddressB, TestItem.AddressC, new byte[] { 0x12 }, ExecutionType.CALL);
        tracer.ReportActionEnd(25, new byte[] { 0x34 });
        tracer.ReportActionEnd(20, ReadOnlyMemory<byte>.Empty);
        using GethLikeTxTrace result = tracer.BuildResult();
        tracer.Dispose();
        JsonElement root = (JsonElement)result.CustomTracerResult!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.BuildResult(), Is.SameAs(result));
            Assert.That(root.GetProperty("calls")[0].GetProperty("input").GetString(), Is.EqualTo("0x12"));
            Assert.That(root.GetProperty("calls")[0].GetProperty("output").GetString(), Is.EqualTo("0x34"));
            Assert.That(budget.Used, Is.GreaterThan(0));
        }
        result.ReleaseRetainedData();
        Assert.That(budget.Used, Is.Zero);
    }

    [TestCase("erc7562Tracer", typeof(NativeErc7562Tracer))]
    [TestCase("flatCallTracer", typeof(NativeFlatCallTracer))]
    [TestCase(Native4ByteTracer.FourByteTracer, typeof(Native4ByteTracer))]
    [TestCase(NativeNoopTracer.NoopTracer, typeof(NativeNoopTracer))]
    [TestCase(NativeKeccakPreimageTracer.KeccakPreimageTracer, typeof(NativeKeccakPreimageTracer))]
    [TestCase(NativeStateGasTracer.StateGasTracer, typeof(NativeStateGasTracer))]
    public void CreateTracer_NativeTracerExists(string tracerName, Type expectedTracer)
    {
        GethTraceOptions options = new() { Tracer = tracerName };

        using GethLikeNativeTxTracer nativeTracer = GethLikeNativeTracerFactory.CreateTracer(options, _block, _tx, null!, Substitute.For<IReleaseSpec>());

        Assert.That(nativeTracer, Is.InstanceOf(expectedTracer));
    }

    [Test]
    public void Preimage_tracer_filters_only_keccak_and_preserves_transaction_hash()
    {
        using NativeKeccakPreimageTracer tracer = new(_tx, new GethTraceOptions());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((IInstructionTracingFilter)tracer).InstructionMask, Is.EqualTo(UInt256.One << (int)Instruction.KECCAK256));
            Assert.That(tracer.BuildResult().TxHash, Is.EqualTo(_tx.Hash));
        }
    }

    [Test]
    public void Repeated_preimage_fits_the_exact_retained_budget()
    {
        const int retainedBytes = NativeKeccakPreimageTracer.PreimageEntryRetainedBytes + 32;
        TraceDataBudget budget = new(retainedBytes);
        using NativeKeccakPreimageTracer tracer = new(_tx, new GethTraceOptions { NativeTraceDataBudget = budget });
        byte[] preimage = new byte[32];
        byte[] words = new byte[64];
        words[31] = 32;
        TraceStack stack = new(words);
        ExecutionEnvironment environment = null!;
        for (int pc = 0; pc < 2; pc++)
        {
            tracer.StartOperation(pc, Instruction.KECCAK256, 100, in environment);
            tracer.SetOperationMemory(new TraceMemory(32, preimage));
            tracer.SetOperationStack(stack);
        }

        using GethLikeTxTrace result = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(budget.Used, Is.EqualTo(retainedBytes));
            Assert.That((Dictionary<ValueHash256, byte[]>)result.CustomTracerResult!.Value!, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void CreateTracer_NoopTracer_TracesNothingButTheReceipt()
    {
        GethTraceOptions options = new() { Tracer = NativeNoopTracer.NoopTracer };

        GethLikeNativeTxTracer nativeTracer = GethLikeNativeTracerFactory.CreateTracer(options, _block, _tx, null!, Substitute.For<IReleaseSpec>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nativeTracer.IsTracingInstructions, Is.False);
            Assert.That(nativeTracer.IsTracingActions, Is.False);
            Assert.That(nativeTracer.IsTracingStack, Is.False);
            Assert.That(nativeTracer.IsTracingMemory, Is.False);
            Assert.That(nativeTracer.IsTracingOpLevelStorage, Is.False);
            Assert.That(nativeTracer.IsTracingReceipt, Is.True);
        }
    }

    [Test]
    public void CreateTracer_NativeTracerDoesNotExist()
    {
        GethTraceOptions options = new() { Tracer = "nonExistentTracer" };

        Assert.Throws<ArgumentException>(() => GethLikeNativeTracerFactory.CreateTracer(options, _block, _tx, null!, Substitute.For<IReleaseSpec>()));
    }

    [Test]
    public void IsNativeTracer_TracerNameExists()
    {
        bool isNativeTracer = GethLikeNativeTracerFactory.IsNativeTracer(Native4ByteTracer.FourByteTracer);

        Assert.That(isNativeTracer, Is.True);
    }

    [Test]
    public void IsNativeTracer_TracerNameDoesNotExist()
    {
        bool isNativeTracer = GethLikeNativeTracerFactory.IsNativeTracer("nonExistentTracer");

        Assert.That(isNativeTracer, Is.False);
    }

    [Test]
    public void CreateTracer_TracerNameIsEmpty()
    {
        bool isNativeTracer = GethLikeNativeTracerFactory.IsNativeTracer(string.Empty);

        Assert.That(isNativeTracer, Is.False);
    }

    [Test]
    public void CreateTracer_TracerNameIsNull()
    {
        bool isNativeTracer = GethLikeNativeTracerFactory.IsNativeTracer(null);

        Assert.That(isNativeTracer, Is.False);
    }
}
