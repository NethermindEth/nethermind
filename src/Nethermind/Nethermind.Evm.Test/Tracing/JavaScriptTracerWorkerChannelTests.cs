// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using NUnit.Framework;
using Message = Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript.JavaScriptTracerWorkerChannel.Message;

namespace Nethermind.Evm.Test.Tracing;

public class JavaScriptTracerWorkerChannelTests
{
    private static byte[] Encode(Context context, int resultLimit = JavaScriptTracerWorkerContext.MaxFrameBytes, bool requestLimit = false) =>
        Encode(writer => JavaScriptTracerWorkerContext.Write(writer, context, resultLimit, requestLimit));

    private static byte[] Encode(CallFrame frame) => Encode(writer => JavaScriptTracerWorkerContext.Write(writer, frame));

    private static byte[] Encode(FrameResult frame, int depth = 0, Log.Contract? contract = null, bool writeContract = false) =>
        Encode(writer => JavaScriptTracerWorkerContext.Write(writer, frame, depth, contract, writeContract));

    private static byte[] Encode(Action<BinaryWriter> write)
    {
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream)) write(writer);
        return stream.ToArray();
    }

    [Test]
    public void Worker_renders_the_result_of_a_transaction_callback([Values] bool fitsBudget)
    {
        using MemoryStream input = new();
        using MemoryStream output = new();
        JavaScriptTracerWorkerChannel request = new(Stream.Null, input);
        request.Write(JavaScriptTracerWorkerChannel.Message.Compile, "{ result: function (ctx) { return ctx.gasUsed; }, fault: function () {} }"u8);
        request.Write(JavaScriptTracerWorkerChannel.Message.BeginTransaction, [1]);
        request.Write(JavaScriptTracerWorkerChannel.Message.InvokeResult,
            Encode(new Context { type = "CALL", gasUsed = 21_000 },
                resultLimit: fitsBudget ? 5 : 4, requestLimit: true));
        request.Write(JavaScriptTracerWorkerChannel.Message.EndTransaction, []);
        request.Write(JavaScriptTracerWorkerChannel.Message.Shutdown, []);
        input.Position = 0;

        Assert.That(JavaScriptTracerWorker.Run(input, output), Is.Zero);

        output.Position = 0;
        JavaScriptTracerWorkerChannel response = new(output, Stream.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Read(JavaScriptTracerWorkerChannel.Message.Ready, 1),
                Is.EqualTo(new[] { JavaScriptTracerWorker.ProtocolVersion }));
            Assert.That(response.Read(JavaScriptTracerWorkerChannel.Message.CompileResult, 1), Is.EqualTo(new byte[] { 0 }));
            Assert.That(response.Read(JavaScriptTracerWorkerChannel.Message.BeginTransactionResult, 1),
                Is.EqualTo(new[] { (byte)(JavaScriptTracerScript.Function.result | JavaScriptTracerScript.Function.fault) }));
            if (fitsBudget)
                Assert.That(Encoding.UTF8.GetString(response.Read(Message.Result, 5)), Is.EqualTo("21000"));
            else
                Assert.That(response.Read(Message.ResultBudgetExceeded, 0), Is.Empty);
        }
    }

    [Test]
    public void Worker_exit_observes_the_caller_contract_on_the_retained_log()
    {
        using MemoryStream input = new();
        using MemoryStream output = new();
        JavaScriptTracerWorkerChannel request = new(Stream.Null, input);
        request.Write(Message.Compile, """
            { step: function (log) { this.log = log; }, fault: function () {}, enter: function () {},
              exit: function () { this.address = toHex(this.log.contract.getAddress()); },
              result: function () { return this.address; } }
            """u8);
        request.Write(Message.BeginTransaction, [1]);
        Address caller = Address.Zero;
        Log.Contract outer = new(Address.Zero, caller, 0, null) { WorkerId = 1 };
        Log.Contract inner = new(Address.Zero, new Address("0x0000000000000000000000000000000000000001"), 0, null) { WorkerId = 2 };
        SendStep(outer, 1);
        request.Write(Message.InvokeEnter, Encode(new CallFrame { Type = "CALL", From = caller, To = Address.Zero }));
        SendStep(inner, 2);
        request.Write(Message.InvokeExit, Encode(new FrameResult { Output = [] }, 1, outer));
        request.Write(Message.InvokeResult, Encode(new Context { type = "CALL" }));
        request.Write(Message.EndTransaction, []);
        request.Write(Message.Shutdown, []);
        input.Position = 0;

        Assert.That(JavaScriptTracerWorker.Run(input, output), Is.Zero);

        output.Position = 0;
        JavaScriptTracerWorkerChannel response = new(output, Stream.Null);
        response.Read(Message.Ready, 1);
        response.Read(Message.CompileResult, 1);
        response.Read(Message.BeginTransactionResult, 1);
        for (int i = 0; i < 4; i++) response.Read(Message.Result, 0);
        Assert.That(Encoding.UTF8.GetString(response.Read(Message.Result, 64)), Is.EqualTo($"\"{caller}\""));

        void SendStep(Log.Contract contract, int depth)
        {
            Log log = new() { CurrentContract = contract, depth = depth, op = Log.Opcode.Of(Instruction.STOP) };
            using MemoryStream payload = new();
            using BinaryWriter writer = new(payload);
            JavaScriptTracerWorkerContext.WriteLog(writer, log, writeContract: true);
            request.Write(Message.InvokeStep, payload.GetBuffer().AsSpan(0, (int)payload.Length));
        }
    }

    [Test]
    public void Worker_preserves_hook_order_and_reads_only_requested_opcode_data()
    {
        using MemoryStream input = new();
        using MemoryStream output = new();
        JavaScriptTracerWorkerChannel request = new(Stream.Null, input);
        request.Write(Message.Compile, """
            {
                setup: function (config) { this.values = [JSON.parse(config).label]; },
                enter: function (frame) { this.values.push(frame.getType()); },
                step: function (log) {
                    this.values.push(log.op.toString(), log.stack.peek(0).toString(), toHex(log.memory.slice(0, 2)));
                },
                postStep: function (log) { this.values.push(log.getPC()); },
                fault: function (log) { this.values.push(log.getError()); },
                exit: function (frame) { this.values.push(frame.getGasUsed()); },
                result: function () { return this.values; }
            }
            """u8);
        request.Write(Message.BeginTransaction, [1]);
        request.Write(Message.InvokeSetup, """{"label":"begin"}"""u8);
        request.Write(Message.InvokeEnter, Encode(new CallFrame
        {
            Type = "CALL",
            From = Address.Zero,
            To = Address.Zero,
        }));

        Log log = new() { op = Log.Opcode.Of(Instruction.PUSH1), pc = 3 };
        log.stack.Items = new(new byte[EvmStack.WordSize]);
        log.memory.MemoryTrace = new(32, new byte[32]);
        SendLog(Message.InvokeStep);
        byte[] word = new byte[EvmStack.WordSize];
        word[^1] = 7;
        request.Write(Message.StackWord, word);
        request.Write(Message.Memory, [1, 2]);
        SendLog(Message.InvokePostStep);
        log.error = "out of gas";
        SendLog(Message.InvokeFault);
        request.Write(Message.InvokeExit, Encode(new FrameResult { GasUsed = 17, Output = [] }));
        request.Write(Message.InvokeResult, Encode(new Context { type = "CALL" }));
        request.Write(Message.EndTransaction, []);
        request.Write(Message.Shutdown, []);
        input.Position = 0;

        Assert.That(JavaScriptTracerWorker.Run(input, output), Is.Zero);

        output.Position = 0;
        JavaScriptTracerWorkerChannel response = new(output, Stream.Null);
        response.Read(Message.Ready, 1);
        response.Read(Message.CompileResult, 1);
        response.Read(Message.BeginTransactionResult, 1);
        response.Read(Message.Result, 0);
        response.Read(Message.Result, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Read(Message.ReadStackWord, 8), Is.EqualTo(new byte[] { 0, 0, 0, 0, 32, 0, 0, 0 }));
            Assert.That(response.Read(Message.ReadMemory, 8), Is.EqualTo(new byte[] { 0, 0, 0, 0, 2, 0, 0, 0 }));
            for (int i = 0; i < 4; i++) response.Read(Message.Result, 0);
            Assert.That(Encoding.UTF8.GetString(response.Read(Message.Result, 128)),
                Is.EqualTo("""["begin","CALL","PUSH1","7","0x0102",3,"out of gas",17]"""));
        }

        void SendLog(Message message)
        {
            using MemoryStream payload = new();
            using BinaryWriter writer = new(payload);
            JavaScriptTracerWorkerContext.WriteLog(writer, log, writeContract: false);
            request.Write(message, payload.ToArray());
        }
    }

    [Test]
    public void Worker_returns_a_compile_error_for_invalid_tracer_syntax()
    {
        using MemoryStream input = new();
        using MemoryStream output = new();
        JavaScriptTracerWorkerChannel request = new(Stream.Null, input);
        request.Write(JavaScriptTracerWorkerChannel.Message.Compile, "{ result:"u8);
        input.Position = 0;

        Assert.That(JavaScriptTracerWorker.Run(input, output), Is.Zero);

        output.Position = 0;
        JavaScriptTracerWorkerChannel response = new(output, Stream.Null);
        response.Read(JavaScriptTracerWorkerChannel.Message.Ready, 1);
        byte[] rejected = response.Read(JavaScriptTracerWorkerChannel.Message.CompileResult, 3073);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejected[0], Is.EqualTo(1));
            Assert.That(Encoding.UTF8.GetString(rejected.AsSpan(1)), Does.Contain("could not be compiled"));
        }
    }

    [Test]
    public void Worker_reports_a_missing_required_hook_and_keeps_serving()
    {
        using MemoryStream input = new();
        using MemoryStream output = new();
        JavaScriptTracerWorkerChannel request = new(Stream.Null, input);
        request.Write(Message.Compile, "{ result: function () { return 1; } }"u8);
        request.Write(Message.BeginTransaction, [0]);
        request.Write(Message.BeginTransaction, [1]);
        request.Write(Message.Shutdown, []);
        input.Position = 0;

        Assert.That(JavaScriptTracerWorker.Run(input, output), Is.Zero);

        output.Position = 0;
        JavaScriptTracerWorkerChannel response = new(output, Stream.Null);
        response.Read(Message.Ready, 1);
        response.Read(Message.CompileResult, 1);
        byte[] invalidData = response.Read(Message.BeginTransactionError, 3073);
        byte[] invalidArgument = response.Read(Message.BeginTransactionError, 3073);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalidData[0], Is.Zero);
            Assert.That(Encoding.UTF8.GetString(invalidData.AsSpan(1)), Is.EqualTo("trace object must expose a function fault()"));
            Assert.That(invalidArgument[0], Is.EqualTo(1));
            Assert.That(Encoding.UTF8.GetString(invalidArgument.AsSpan(1)), Is.EqualTo("trace object must expose a function fault()"));
        }
    }

    [Test]
    public void Worker_clears_frame_view_lengths_before_the_result()
    {
        using MemoryStream input = new();
        using MemoryStream output = new();
        JavaScriptTracerWorkerChannel request = new(Stream.Null, input);
        request.Write(Message.Compile, """
            {
                step: function (log) { this.log = log; this.during = [log.stack.length(), log.memory.length()]; },
                fault: function () {},
                result: function () { return this.during.concat([this.log.stack.length(), this.log.memory.length()]); }
            }
            """u8);
        request.Write(Message.BeginTransaction, [1]);
        Log log = new() { op = Log.Opcode.Of(Instruction.PUSH1) };
        log.stack.Items = new(new byte[EvmStack.WordSize]);
        log.memory.MemoryTrace = new(32, new byte[32]);
        using (MemoryStream payload = new())
        using (BinaryWriter writer = new(payload))
        {
            JavaScriptTracerWorkerContext.WriteLog(writer, log, writeContract: false);
            request.Write(Message.InvokeStep, payload.ToArray());
        }
        request.Write(Message.InvokeResult, Encode(new Context { type = "CALL" }));
        request.Write(Message.EndTransaction, []);
        request.Write(Message.Shutdown, []);
        input.Position = 0;

        Assert.That(JavaScriptTracerWorker.Run(input, output), Is.Zero);

        output.Position = 0;
        JavaScriptTracerWorkerChannel response = new(output, Stream.Null);
        response.Read(Message.Ready, 1);
        response.Read(Message.CompileResult, 1);
        response.Read(Message.BeginTransactionResult, 1);
        response.Read(Message.Result, 0);
        Assert.That(Encoding.UTF8.GetString(response.Read(Message.Result, 64)), Is.EqualTo("[1,32,0,0]"));
    }

    [TestCase(false, "opcode 0xa5 not defined")]
    [TestCase(true, "VOUCH")]
    public void Worker_names_an_opcode_as_the_traced_fork_does(bool eip8565, string expected)
    {
        using MemoryStream input = new();
        using MemoryStream output = new();
        JavaScriptTracerWorkerChannel request = new(Stream.Null, input);
        request.Write(Message.Compile, """
            { step: function (log) { this.name = log.op.toString(); }, fault: function () {}, result: function () { return this.name; } }
            """u8);
        request.Write(Message.BeginTransaction, [1]);
        Log log = new() { op = Log.Opcode.Of(Instruction.VOUCH, eip8565) };
        using (MemoryStream payload = new())
        using (BinaryWriter writer = new(payload))
        {
            JavaScriptTracerWorkerContext.WriteLog(writer, log, writeContract: false);
            request.Write(Message.InvokeStep, payload.ToArray());
        }
        request.Write(Message.InvokeResult, Encode(new Context { type = "CALL" }));
        request.Write(Message.EndTransaction, []);
        request.Write(Message.Shutdown, []);
        input.Position = 0;

        Assert.That(JavaScriptTracerWorker.Run(input, output), Is.Zero);

        output.Position = 0;
        JavaScriptTracerWorkerChannel response = new(output, Stream.Null);
        response.Read(Message.Ready, 1);
        response.Read(Message.CompileResult, 1);
        response.Read(Message.BeginTransactionResult, 1);
        response.Read(Message.Result, 0);
        Assert.That(Encoding.UTF8.GetString(response.Read(Message.Result, 64)), Is.EqualTo($"\"{expected}\""));
    }

    [Test]
    public void Worker_keeps_contracts_of_live_frames_only()
    {
        Log.Contract outer = new(Address.Zero, Address.SystemUser, 1, new byte[] { 1 }) { WorkerId = 1 };
        Log.Contract inner = new(Address.SystemUser, Address.Zero, 2, new byte[] { 2 }) { WorkerId = 2 };
        Log.Contract sibling = new(Address.SystemUser, Address.Zero, 3, new byte[] { 3 }) { WorkerId = 3 };
        List<(int Id, Log.Contract? Contract)> contracts = [];
        Log decoded = new();

        Read(outer, depth: 1, writeContract: true);
        Log.Contract outerDecoded = decoded.contract;
        Read(inner, depth: 2, writeContract: true);
        Read(outer, depth: 1, writeContract: false);
        int afterInnerExit = contracts.Count;
        Read(sibling, depth: 2, writeContract: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterInnerExit, Is.EqualTo(2));
            Assert.That(contracts, Has.Count.EqualTo(3));
            Assert.That(contracts[1].Contract, Is.SameAs(outerDecoded));
            Assert.That(contracts[2].Id, Is.EqualTo(3));
            Assert.That(() => Read(inner, depth: 2, writeContract: false), Throws.TypeOf<InvalidDataException>());
        }

        void Read(Log.Contract contract, int depth, bool writeContract)
        {
            Log log = new() { depth = depth, contract = contract };
            using MemoryStream payload = new();
            using BinaryWriter writer = new(payload);
            JavaScriptTracerWorkerContext.WriteLog(writer, log, writeContract);
            JavaScriptTracerWorkerContext.ReadLog(payload.ToArray(), decoded, contracts, maxDepth: 1025);
        }
    }

    [Test]
    public void Reader_reports_the_budget_before_the_frame_limit()
    {
        using MemoryStream stream = new();
        JavaScriptTracerWorkerChannel channel = new(stream, stream);
        channel.Write(Message.Result, "12345"u8);
        stream.Position = 0;
        TraceDataBudget budget = new(4);

        channel.ReadHeader(out int length);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => channel.ReadPayload(length, maxLength: 2, budget), Throws.TypeOf<TraceDataLimitExceededException>());
            Assert.That(budget.Used, Is.Zero);
        }
    }

    [Test]
    public void Reader_refunds_the_budget_when_a_result_exceeds_the_frame_limit()
    {
        using MemoryStream stream = new();
        JavaScriptTracerWorkerChannel channel = new(stream, stream);
        channel.Write(Message.Result, "12345"u8);
        stream.Position = 0;
        TraceDataBudget budget = new(5);

        channel.ReadHeader(out int length);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => channel.ReadPayload(length, maxLength: 2, budget), Throws.TypeOf<InvalidDataException>());
            Assert.That(budget.Used, Is.Zero);
        }
    }

    [TestCase(false, false)]
    [TestCase(true, true)]
    public void Compile_errors_keep_their_type_unless_captured(bool captureErrors, bool failure) =>
        Assert.That(GethLikeBlockJavaScriptTracer.IsStartFailure(new ArgumentException("SyntaxError"), captureErrors), Is.EqualTo(failure));

    [Test]
    public void Access_denied_worker_setup_is_a_tracer_failure() =>
        Assert.That(GethLikeBlockJavaScriptTracer.IsStartFailure(new UnauthorizedAccessException(), captureJavaScriptErrors: false), Is.True);

    [TestCase(false)]
    [TestCase(true)]
    public void Worker_concurrency_limit_is_not_a_tracer_failure(bool captureErrors) =>
        Assert.That(GethLikeBlockJavaScriptTracer.IsStartFailure(new ConcurrencyLimitReachedException("limit"), captureErrors), Is.False);

    [Test]
    public void Worker_start_requires_an_operating_system_memory_limit()
    {
        Assume.That(!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows());

        Assert.That(() => JavaScriptTracerWorker.Start(CancellationToken.None), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void Worker_reports_a_result_above_the_frame_limit_as_a_limit()
    {
        using MemoryStream input = new();
        using MemoryStream output = new();
        JavaScriptTracerWorkerChannel request = new(Stream.Null, input);
        request.Write(Message.Compile, "{ result: function (ctx) { return ctx.gasUsed; }, fault: function () {} }"u8);
        request.Write(Message.BeginTransaction, [1]);
        request.Write(Message.InvokeResult,
            Encode(new Context { type = "CALL", gasUsed = 21_000 }, resultLimit: 4, requestLimit: false));
        request.Write(Message.EndTransaction, []);
        request.Write(Message.Shutdown, []);
        input.Position = 0;

        Assert.That(JavaScriptTracerWorker.Run(input, output), Is.Zero);

        output.Position = 0;
        JavaScriptTracerWorkerChannel response = new(output, Stream.Null);
        response.Read(Message.Ready, 1);
        response.Read(Message.CompileResult, 1);
        response.Read(Message.BeginTransactionResult, 1);
        Assert.That(response.Read(Message.ResultBudgetExceeded, 0), Is.Empty);
    }

    [Test]
    public void Worker_enter_reads_the_retained_caller_memory()
    {
        using MemoryStream input = new();
        using MemoryStream output = new();
        JavaScriptTracerWorkerChannel request = new(Stream.Null, input);
        request.Write(Message.Compile, """
            { step: function (log) { this.log = log; }, fault: function () {}, exit: function () {},
              enter: function () { this.memory = toHex(this.log.memory.slice(0, 2)); },
              result: function () { return this.memory; } }
            """u8);
        request.Write(Message.BeginTransaction, [1]);
        Log log = new() { op = Log.Opcode.Of(Instruction.CALL) };
        log.stack.Items = new(new byte[EvmStack.WordSize]);
        log.memory.MemoryTrace = new(32, new byte[32]);
        using (MemoryStream payload = new())
        using (BinaryWriter writer = new(payload))
        {
            JavaScriptTracerWorkerContext.WriteLog(writer, log, writeContract: false);
            request.Write(Message.InvokeStep, payload.ToArray());
        }
        request.Write(Message.InvokeEnter, Encode(new CallFrame { Type = "CALL", From = Address.Zero, To = Address.Zero }));
        request.Write(Message.Memory, [1, 2]);
        request.Write(Message.InvokeResult, Encode(new Context { type = "CALL" }));
        request.Write(Message.EndTransaction, []);
        request.Write(Message.Shutdown, []);
        input.Position = 0;

        Assert.That(JavaScriptTracerWorker.Run(input, output), Is.Zero);

        output.Position = 0;
        JavaScriptTracerWorkerChannel response = new(output, Stream.Null);
        response.Read(Message.Ready, 1);
        response.Read(Message.CompileResult, 1);
        response.Read(Message.BeginTransactionResult, 1);
        response.Read(Message.Result, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Read(Message.ReadMemory, 8), Is.EqualTo(new byte[] { 0, 0, 0, 0, 2, 0, 0, 0 }));
            Assert.That(response.Read(Message.Result, 0), Is.Empty);
            Assert.That(Encoding.UTF8.GetString(response.Read(Message.Result, 64)), Is.EqualTo("\"0x0102\""));
        }
    }

    [Test]
    public void Failure_to_stop_the_worker_does_not_escape_the_cancellation(
        [Values(nameof(JavaScriptTracerWorker.Compile), nameof(JavaScriptTracerWorker.BeginTransaction), nameof(JavaScriptTracerWorker.InvokeHook))] string method)
    {
        using CancellationTokenSource deadline = new();
        UnclosableStream fromWorker = new(deadline);
        using JavaScriptTracerWorker worker = JavaScriptTracerWorker.Connect(fromWorker, Stream.Null);

        Assert.That(() => Call(worker, method, deadline.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(fromWorker.CloseAttempted, Is.True, "The cancellation did not try to stop the worker.");
    }

    [Test]
    public void Cancelled_callback_does_not_wait_for_a_worker_that_failed_to_stop()
    {
        using CancellationTokenSource deadline = new();
        UnclosableStream fromWorker = new(deadline);
        using JavaScriptTracerWorker worker = JavaScriptTracerWorker.Connect(fromWorker, Stream.Null);
        deadline.Cancel();

        Assert.That(() => Call(worker, nameof(JavaScriptTracerWorker.InvokeHook), deadline.Token), Throws.InstanceOf<OperationCanceledException>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fromWorker.CloseAttempted, Is.True, "The cancellation did not try to stop the worker.");
            Assert.That(worker.CanReuse, Is.False);
        }
    }

    private static void Call(JavaScriptTracerWorker worker, string method, CancellationToken cancellationToken)
    {
        JavaScriptTracerStateChannel state = new(Stream.Null, Stream.Null);
        switch (method)
        {
            case nameof(JavaScriptTracerWorker.Compile):
                worker.Compile("{}", maxCollectionLength: 1, maxJsonParseLength: 1, cancellationToken);
                break;
            case nameof(JavaScriptTracerWorker.BeginTransaction):
                worker.BeginTransaction(state, static _ => false, captureErrors: false, cancellationToken);
                break;
            case nameof(JavaScriptTracerWorker.InvokeHook):
                worker.InvokeHook(JavaScriptTracerScript.Function.setup, new Log(), new CallFrame(), new FrameResult(), "{}",
                    state, static _ => false, cancellationToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(method));
        }
    }

    [Test]
    public void Linux_worker_requires_a_delegated_cgroup()
    {
        Assume.That(OperatingSystem.IsLinux());
        Assume.That(Environment.GetEnvironmentVariable(JavaScriptTracerWorkerLimit.CgroupEnvironmentVariable), Is.Null.Or.Empty);

        Assert.That(JavaScriptTracerWorkerLimit.PrepareLinuxCgroup, Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void Reader_rejects_a_frame_larger_than_the_expected_message()
    {
        using MemoryStream stream = new();
        JavaScriptTracerWorkerChannel channel = new(stream, stream);
        channel.Write(JavaScriptTracerWorkerChannel.Message.Ready, [1, 2]);
        stream.Position = 0;

        Assert.That(() => channel.Read(JavaScriptTracerWorkerChannel.Message.Ready, 1), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void Reader_charges_a_result_to_its_budget()
    {
        using MemoryStream stream = new();
        JavaScriptTracerWorkerChannel channel = new(stream, stream);
        channel.Write(Message.Result, "12345"u8);
        stream.Position = 0;
        TraceDataBudget budget = new(5);

        channel.ReadHeader(out int length);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(channel.ReadPayload(length, JavaScriptTracerWorkerContext.MaxFrameBytes, budget), Is.EqualTo("12345"u8.ToArray()));
            Assert.That(budget.Used, Is.EqualTo(5));
        }
    }

    [Test]
    public void Reader_rejects_a_result_above_its_budget_without_charging_it()
    {
        using MemoryStream stream = new();
        JavaScriptTracerWorkerChannel channel = new(stream, stream);
        channel.Write(Message.Result, "12345"u8);
        stream.Position = 0;
        TraceDataBudget budget = new(4);

        channel.ReadHeader(out int length);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => channel.ReadPayload(length, JavaScriptTracerWorkerContext.MaxFrameBytes, budget), Throws.TypeOf<TraceDataLimitExceededException>());
            Assert.That(budget.Used, Is.Zero);
        }
    }

    [Test]
    public void Reader_refunds_the_budget_when_a_result_is_truncated()
    {
        using MemoryStream stream = new();
        JavaScriptTracerWorkerChannel channel = new(stream, stream);
        channel.Write(Message.Result, "12345"u8);
        stream.SetLength(stream.Length - 2);
        stream.Position = 0;
        TraceDataBudget budget = new(5);

        channel.ReadHeader(out int length);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => channel.ReadPayload(length, JavaScriptTracerWorkerContext.MaxFrameBytes, budget), Throws.TypeOf<EndOfStreamException>());
            Assert.That(budget.Used, Is.Zero);
        }
    }

    /// <summary>The output of a worker that sends only its ready message. The next read cancels the trace, and closing always fails.</summary>
    private sealed class UnclosableStream(CancellationTokenSource cancellation) : MemoryStream(ReadyMessage())
    {
        public bool CloseAttempted { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (cancellation.IsCancellationRequested) throw new InvalidOperationException("A read after the cancellation blocks on a live worker.");
            int read = base.Read(buffer, offset, count);
            if (read == 0) cancellation.Cancel();
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            CloseAttempted = true;
            throw new InvalidOperationException("The stream cannot be closed.");
        }

        private static byte[] ReadyMessage()
        {
            using MemoryStream ready = new();
            new JavaScriptTracerWorkerChannel(Stream.Null, ready).Write(Message.Ready, [JavaScriptTracerWorker.ProtocolVersion]);
            return ready.ToArray();
        }
    }
}
