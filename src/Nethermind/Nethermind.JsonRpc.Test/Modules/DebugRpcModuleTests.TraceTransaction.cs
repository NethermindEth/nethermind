// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Headers;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Evm;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.FourByte;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Noop;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;
using Nethermind.JsonRpc.Modules.Proof;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Newtonsoft.Json.Linq;

namespace Nethermind.JsonRpc.Test.Modules;

public partial class DebugRpcModuleTests
{
    private static IEnumerable<TestCaseData> TimeoutSelectorCases()
    {
        foreach (string method in new[] { "debug_traceCall", "debug_traceTransaction", "debug_traceBlock", "debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceBadBlock" })
        {
            foreach (bool streamMode in new[] { false, true })
            {
                foreach (string kind in new[] { "noop", "mux-empty", "mux-null", "mux-omitted" })
                    yield return new TestCaseData(method, false, streamMode, kind, "abc");
                yield return new TestCaseData(method, true, streamMode, "mux-empty", "abc");
            }
        }
        foreach (string method in new[] { "debug_traceCall", "debug_traceBadBlock" })
            foreach (string kind in new[] { "mux-empty", "mux-null", "mux-omitted" })
                foreach (string timeout in new[] { "5s", "5" })
                    yield return new TestCaseData(method, false, false, kind, timeout);
    }

    [TestCaseSource(nameof(TimeoutSelectorCases))]
    public async Task Debug_trace_invalid_duration_is_validated_after_selector(
        string method, bool missing, bool streamMode, string kind, string timeout)
    {
        using Context context = await Context.Create();
        Transaction transaction = await AddBlockWithTransfer(context);
        Block block = context.Blockchain.BlockTree.Head!;
        if (method == "debug_traceBadBlock") context.Blockchain.Container.Resolve<IBadBlockStore>().Insert(block);
        Dictionary<string, object?> options = new()
        {
            ["tracer"] = kind == "noop" ? "noopTracer" : "muxTracer",
            ["timeout"] = timeout,
            ["streamMode"] = streamMode
        };
        if (kind == "mux-empty") options["tracerConfig"] = new { };
        if (kind == "mux-null") options["tracerConfig"] = null;
        object[] parameters = method switch
        {
            "debug_traceCall" => [new { to = TestItem.AddressC.ToString() }, missing ? TestItem.KeccakA.ToString() : "latest", options],
            "debug_traceTransaction" => [missing ? TestItem.KeccakA : transaction.Hash!, options],
            "debug_traceBlock" => [missing ? "0x00" : Rlp.Encode(block).ToHexString(true), options],
            "debug_traceBlockByNumber" => [missing ? "0x7fffffff" : $"0x{block.Number:x}", options],
            _ => [missing ? TestItem.KeccakA : block.Hash!, options]
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            if (!missing && timeout != "abc")
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That(json["result"], Is.Not.Null, response);
            }
            else
            {
                Assert.That(json["result"], Is.Null, response);
                if (!missing)
                {
                    Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                    Assert.That((string?)json["error"]?["message"], Is.EqualTo("time: invalid duration \"abc\""), response);
                }
                else
                {
                    Assert.That((int?)json["error"]?["code"], Is.EqualTo(method == "debug_traceBlock" ? ErrorCodes.InvalidInput : ErrorCodes.ResourceNotFound), response);
                    Assert.That((string?)json["error"]?["message"], Does.Not.Contain("duration").And.Not.Contain("invalid argument 2"), response);
                }
            }
        }
    }

    [Test]
    public async Task Debug_standard_file_trace_ignores_timeout_strings(
        [Values("debug_standardTraceBlockToFile", "debug_standardTraceBadBlockToFile")] string method,
        [Values("abc", "5s")] string timeout, [Values] bool missing)
    {
        using Context context = await Context.Create();
        await AddBlockWithTransfer(context);
        Block block = context.Blockchain.BlockTree.Head!;
        if (method == "debug_standardTraceBadBlockToFile") context.Blockchain.Container.Resolve<IBadBlockStore>().Insert(block);
        using JsonRpcResponse response = await RpcTest.TestRequest(context.DebugRpcModule, method,
            missing ? TestItem.KeccakA : block.Hash!, new { timeout });
        IEnumerable<string>? paths = (response as ResultWrapper<IEnumerable<string>>)?.Data;
        try
        {
            if (missing)
            {
                Assert.That(response.TryGetError(out Error? error), Is.True);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(error?.Code, Is.EqualTo(ErrorCodes.ResourceNotFound));
                    Assert.That(error?.Message, Does.Not.Contain("duration").And.Not.Contain("invalid argument"));
                }
            }
            else
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(response.TryGetError(out _), Is.False);
                    Assert.That(paths?.Count(), Is.EqualTo(1));
                }
            }
        }
        finally
        {
            foreach (string path in paths ?? []) File.Delete(path);
        }
    }

    [Test]
    public async Task Debug_trace_javascript_result_json_semantics(
        [Values("debug_traceCall", "debug_traceTransaction", "debug_traceBlockByNumber")] string method, [Values] bool mux)
    {
        using Context context = await Context.Create();
        Transaction transaction = await AddBlockWithTransfer(context);
        const string tracer = "{fault:function(){},result:function(){return {date:new Date('2020-01-02T03:04:05.000Z'),"
            + "nested:{n:7,toJSON:function(key){return this.n+':'+key;}},array:[undefined,NaN,function(){}],omitted:function(){}};}}";
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [tracer] = new { } }) }
            : new { tracer };
        object[] parameters = method switch
        {
            "debug_traceCall" => [new { to = TestItem.AddressC.ToString() }, "latest", options],
            "debug_traceTransaction" => [transaction.Hash!, options],
            _ => [context.Blockchain.BlockTree.Head!.Number, options]
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);
        JToken json = JToken.Parse(response);
        JToken? result = method == "debug_traceBlockByNumber" ? json["result"]?[0]?["result"] : json["result"];
        if (mux) result = result?[tracer];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That(result, Is.EqualTo(JToken.Parse("""{"date":"2020-01-02T03:04:05.000Z","nested":"7:nested","array":[null,null,null]}""")).Using(JToken.EqualityComparer), response);
        }
    }

    [Test]
    public async Task Debug_traceCall_javascript_toJSON_failure_preserves_diagnostic([Values] bool mux)
    {
        using Context context = await Context.Create();
        const string tracer = "{fault:function(){},result:function(){return {toJSON:function(){throw Error('serialization failure');}};}}";
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [tracer] = new { } }) }
            : new { tracer };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString() }, "latest", options);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["result"], Is.Null, response);
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Does.Contain("serialization failure"), response);
        }
    }

    [Test]
    public async Task Debug_single_trace_javascript_callback_errors_keep_their_message(
        [Values("debug_traceCall", "debug_traceTransaction")] string method,
        [Values("setup", "step", "fault", "enter", "exit", "result")] string callback, [Values] bool mux)
    {
        using Context context = await Context.Create();
        byte[] code = callback is "enter" or "exit"
            ? Prepare.EvmCode.Call(TestItem.AddressC, 50_000).Op(Instruction.STOP).Done
            : Prepare.EvmCode.Op(callback == "fault" ? Instruction.INVALID : Instruction.STOP).Done;
        Transaction transaction = Build.A.Transaction
            .WithNonce(context.Blockchain.ReadOnlyState.GetNonce(TestItem.AddressA)).WithCode(code).WithGasLimit(100_000)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await context.Blockchain.AddBlock(transaction);
        string tracer = "{fault:function(){" + (callback == "fault" ? "throw Error('kaboom');" : "")
            + "},setup:function(){" + (callback == "setup" ? "throw Error('kaboom');" : "")
            + "},step:function(){" + (callback == "step" ? "throw Error('kaboom');" : "")
            + "},enter:function(){" + (callback == "enter" ? "throw Error('kaboom');" : "")
            + "},exit:function(){" + (callback == "exit" ? "throw Error('kaboom');" : "")
            + "},result:function(){" + (callback == "result" ? "throw Error('kaboom');" : "return {};") + "}}";
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [tracer] = new { } }) }
            : new { tracer };
        object[] parameters = method == "debug_traceCall"
            ? [new { from = TestItem.AddressA.ToString(), data = "0x" + Convert.ToHexString(code), gas = "0x186a0" }, "latest", options]
            : [transaction.Hash!, options];
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["result"], Is.Null, response);
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo(callback == "setup"
                ? "Error: kaboom" : $"Error: kaboom in server-side tracer function '{callback}'"), response);
            Assert.That(json["error"]?["data"], Is.Null, response);
        }
    }

    [Test]
    public async Task Debug_traceTransaction_missing_body_returns_top_level_error(
        [Values] bool streamMode, [Values("5s", "bad")] string timeout)
    {
        ExecutionCount counter = new();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<Nethermind.Evm.TransactionProcessing.ITransactionProcessorAdapter>(
                (_, inner) => new BudgetCountingAdapter(inner, counter)));
        Transaction transaction = Build.A.Transaction.WithTo(TestItem.AddressC)
            .WithNonce(chain.ReadOnlyState.GetNonce(TestItem.AddressB)).WithValue(1).WithGasLimit(100_000)
            .SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(transaction);
        Assert.That(block.Transactions, Has.Length.EqualTo(1));
        chain.BlockTree.DeleteOldBlock(block.Number, block.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.FindHeader(block.Hash!), Is.Not.Null);
            Assert.That(chain.BlockTree.FindBlock(block.Hash!), Is.Null);
        }
        counter.Enabled = true;
        FlushRecordingPipeWriter pipe = new(keepOutput: true);
        using JsonRpcResponse rpcResponse = await RpcTest.TestRequest(chain.DebugRpcModule, "debug_traceTransaction", transaction.Hash!,
            new { timeout, streamMode });
        await JsonRpcResponseWriter.WriteAsync(pipe, rpcResponse, EthereumJsonSerializer.JsonOptions,
            CancellationToken.None);
        string response = Encoding.UTF8.GetString(pipe.WrittenSpan);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(counter.Calls, Is.Zero);
            Assert.That(response, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"transaction not found\"},\"id\":67}"));
        }
    }

    [Test]
    public async Task Debug_traceTransaction_validates_timeout_after_prefix_before_stream_commit(
        [Values("valid", "bad", "prefix-error", "failed-target")] string scenario)
    {
        bool invalidTimeout = scenario is "bad" or "prefix-error";
        ExecutionCount counter = new();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<Nethermind.Evm.TransactionProcessing.ITransactionProcessorAdapter>(
                (_, inner) => new BudgetCountingAdapter(inner, counter)));
        ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressB);
        Transaction[] transactions = new Transaction[3];
        for (int i = 0; i < transactions.Length; i++)
        {
            transactions[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce + (ulong)i).WithValue(1)
                .WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        }
        if (scenario == "failed-target")
            transactions[1] = Build.A.Transaction.WithCode(Prepare.EvmCode.Revert(0, 0).Done).WithNonce(nonce + 1)
                .WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(transactions);
        Assert.That(block.Transactions, Has.Length.EqualTo(3));
        System.IO.Pipelines.Pipe pipe = new(new System.IO.Pipelines.PipeOptions(pauseWriterThreshold: 0));
        counter.Enabled = true;
        List<Hash256> executed = [];
        counter.OnExecute = transaction =>
        {
            executed.Add(transaction.Hash!);
            Assert.That(pipe.Writer.UnflushedBytes, Is.Zero, "no transport bytes during prefix/target Execute");
            if (scenario == "prefix-error") throw new InvalidOperationException("prefix failure");
        };
        try
        {
            using JsonRpcResponse response = await RpcTest.TestRequest(chain.DebugRpcModule, "debug_traceTransaction",
                transactions[1].Hash!, new { timeout = invalidTimeout ? "bad" : "5s", streamMode = true });
            await JsonRpcResponseWriter.WriteAsync(pipe.Writer, response, Nethermind.Serialization.Json.EthereumJsonSerializer.JsonOptions,
                System.Threading.CancellationToken.None);
            await pipe.Writer.CompleteAsync();
            System.IO.Pipelines.ReadResult read = await pipe.Reader.ReadAsync();
            string json = System.Text.Encoding.UTF8.GetString(System.Buffers.BuffersExtensions.ToArray(read.Buffer));
            JObject parsed = JObject.Parse(json);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(counter.Calls, Is.EqualTo(invalidTimeout ? 1 : 2), "prefix once, target only for valid timeout, no suffix");
                Assert.That(executed, Is.EqualTo(invalidTimeout
                    ? new[] { transactions[0].Hash! }
                    : new[] { transactions[0].Hash!, transactions[1].Hash! }));
                Assert.That(parsed["id"]!.Value<int>(), Is.EqualTo(67));
                if (scenario == "prefix-error")
                {
                    Assert.That(parsed["error"], Is.Null);
                    Assert.That(parsed["result"]?["failed"]?.Value<bool>(), Is.True);
                    Assert.That(parsed["result"]?["error"]?.Value<string>(), Does.Contain("prefix failure"));
                    Assert.That(parsed["result"]?["errorCode"]?.Value<int>(), Is.EqualTo(-32603));
                }
                else if (scenario == "failed-target")
                {
                    Assert.That(parsed["error"], Is.Null);
                    Assert.That(parsed["result"]?["failed"]?.Value<bool>(), Is.True);
                    Assert.That(parsed["result"]?["error"], Is.Null);
                    Assert.That(parsed["result"]?["structLogs"], Is.Not.Empty);
                }
                else if (invalidTimeout)
                {
                    Assert.That(parsed["result"], Is.Null);
                    Assert.That(parsed["error"]?["code"]?.Value<int>(), Is.EqualTo(-32000));
                    Assert.That(parsed["error"]?["message"]?.Value<string>(), Does.Contain("time: invalid duration \"bad\""));
                }
                else
                {
                    Assert.That(parsed["error"], Is.Null);
                    Assert.That(parsed["result"]?.ToString(Newtonsoft.Json.Formatting.None),
                        Is.EqualTo("{\"structLogs\":[],\"gas\":21000,\"failed\":false,\"returnValue\":\"0x\"}"));
                }
            }
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    private static readonly string[] TraceTransactionSemanticTimeoutScenarios =
    [
        "unknown", "native", "config", "config-valid-timeout",
        "native-valid-timeout", "type", "oversized", "extension"
    ];

    [Test]
    public async Task Debug_traceTransaction_semantic_timeout_phase(
        [ValueSource(nameof(TraceTransactionSemanticTimeoutScenarios))] string scenario)
    {
        using Context context = await Context.Create();
        Transaction transaction = await AddBlockWithTransfer(context);
        bool invalidConfig = scenario is "config" or "config-valid-timeout";
        object timeout = scenario switch
        {
            "type" => 7,
            "oversized" => new string('x', 65),
            "config-valid-timeout" or "native-valid-timeout" => "5s",
            _ => "bad"
        };
        Dictionary<string, object> options = new()
        {
            ["tracer"] = invalidConfig ? "prestateTracer" : NativeNoopTracer.NoopTracer,
            ["timeout"] = timeout
        };
        if (invalidConfig) options["tracerConfig"] = new { diffMode = Array.Empty<int>() };
        Hash256 hash = scenario == "unknown" ? TestItem.KeccakD : transaction.Hash!;
        string method = scenario == "extension" ? "debug_traceTransactionInBlockByHash" : "debug_traceTransaction";
        object[] parameters = scenario == "extension"
            ? [Rlp.Encode(context.Blockchain.BlockTree.Head!).ToHexString(true), hash, options]
            : [hash, options];
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);
        JToken json = JToken.Parse(response);
        if (scenario == "native-valid-timeout")
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That(json["result"], Is.EqualTo(new JObject()).Using(JToken.EqualityComparer), response);
            }
            return;
        }
        int expectedCode = scenario switch
        {
            "unknown" => ErrorCodes.ResourceNotFound,
            "native" or "extension" or "config" or "config-valid-timeout" => ErrorCodes.InvalidInput,
            _ => ErrorCodes.InvalidParams
        };
        string? diagnostic = scenario switch
        {
            "unknown" => "transaction not found",
            "native" or "extension" => "time: invalid duration \"bad\"",
            "config" or "config-valid-timeout" => "cannot unmarshal",
            _ => null
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(expectedCode), response);
            Assert.That(json["result"], Is.Null, response);
            if (diagnostic is not null) Assert.That((string?)json["error"]?["message"], Does.Contain(diagnostic), response);
        }
    }

    [Test]
    public async Task Debug_traceTransaction_timeout_wire_contract(
        [Values("bad", "type", "oversized", "5s", "0s", "-1s", "4294968s", "00:00:05", "5")] string duration)
    {
        using Context context = await Context.Create();
        Transaction transaction = await AddBlockWithTransfer(context);
        // Check wire input handling before the asynchronous deadline watcher has delivered expiry.
        IDebugRpcModule module = WithDeadlineClock(context.DebugRpcModule, new DeadlineExecution());
        object timeout = duration switch
        {
            "type" => 7,
            "oversized" => new string('x', 65),
            _ => duration
        };

        using (Assert.EnterMultipleScope())
        {
            foreach (bool? streamMode in new bool?[] { null, false, true })
                foreach (string? tracer in new[] { null, "noopTracer" })
                    foreach (bool known in new[] { false, true })
                    {
                        string response = await RpcTest.TestSerializedRequest(module, "debug_traceTransaction",
                            known ? transaction.Hash! : TestItem.KeccakD, new { timeout, streamMode, tracer });
                        string expected = duration is "type" or "oversized"
                            ? """{"jsonrpc":"2.0","error":{"code":-32602,"message":"invalid argument 1"},"id":67}"""
                            : !known
                                ? """{"jsonrpc":"2.0","error":{"code":-32000,"message":"transaction not found"},"id":67}"""
                                : duration == "bad"
                                    ? """{"jsonrpc":"2.0","error":{"code":-32000,"message":"time: invalid duration \"bad\""},"id":67}"""
                                    : tracer is null
                                        ? """{"jsonrpc":"2.0","result":{"structLogs":[],"gas":21000,"failed":false,"returnValue":"0x"},"id":67}"""
                                        : """{"jsonrpc":"2.0","result":{},"id":67}""";

                        Assert.That(JToken.Parse(response), Is.EqualTo(JToken.Parse(expected)).Using(JToken.EqualityComparer),
                            $"streamMode={streamMode}, tracer={tracer}, known={known}");
                    }
        }
    }

    [Test]
    public async Task Debug_traceCall_repeated_deadlines_do_not_poison_next_call(
        [Values(null, "callTracer", "{fault:function(){},result:function(){return {};}}")] string? tracer)
    {
        DeadlineExecution clock = new() { Expiry = "before" };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        clock.Target = nonce + 3;
        IDebugRpcModule module = WithDeadlineClock(chain.DebugRpcModule, clock);
        var call = new { from = TestItem.AddressB, to = TestItem.AddressC, nonce = $"0x{clock.Target:x}", gas = "0x186a0" };
        var options = new { tracer, timeout = "1s", streamMode = false };
        for (int attempt = 0; attempt < 10; attempt++)
        {
            clock.Enabled = true;
            JToken expired = JToken.Parse(await RpcTest.TestSerializedRequest(module, "debug_traceCall", call, block.Hash!, options));
            clock.Enabled = false;
            JToken recovered = JToken.Parse(await RpcTest.TestSerializedRequest(module, "debug_traceCall", call, block.Hash!, options));
            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)expired["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), expired.ToString());
                Assert.That((string?)expired["error"]?["message"], Is.EqualTo("execution timeout"), expired.ToString());
                Assert.That(recovered["error"], Is.Null, recovered.ToString());
                Assert.That(recovered["result"], Is.Not.Null);
                Assert.That(clock.Timers, Has.All.Property(nameof(ExecutionTimer.Disposed)).True);
            }
        }
    }

    [Test]
    public async Task Debug_traceCall_streamed_deadline_before_commit_returns_rpc_error([Values] bool indexed)
    {
        DeadlineExecution clock = new() { Expiry = "before" };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        clock.Target = indexed ? nonce : nonce + 3;
        clock.Enabled = true;
        var call = new { from = TestItem.AddressB, to = TestItem.AddressC, nonce = $"0x{clock.Target:x}", gas = "0x186a0" };
        var options = new { timeout = "1s", streamMode = true, txIndex = indexed ? "0x0" : null };
        using MemoryStream stream = new();
        PipeWriter writer = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
        try
        {
            await RpcTest.TestStreamedRequest(WithDeadlineClock(chain.DebugRpcModule, clock), writer, "debug_traceCall", call, block.Hash!, options);
        }
        finally
        {
            await writer.CompleteAsync();
        }
        JToken response = JToken.Parse(Encoding.UTF8.GetString(stream.ToArray()));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["result"], Is.Null);
            Assert.That((int?)response["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput));
            Assert.That((string?)response["error"]?["message"], Is.EqualTo("execution timeout"));
        }
    }

    [Test]
    public async Task Trace_streamed_deadline_excludes_reader_wait_and_aborts_if_execution_expires(
        [Values("transaction", "call", "indexed-call")] string method, [Values] bool expires)
    {
        DeadlineExecution clock = new() { Expiry = expires ? "after" : "reset" };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressB);
        byte[] code = new byte[24_001];
        for (int i = 0; i < code.Length - 1; i += 3)
        {
            code[i] = (byte)Instruction.PUSH1;
            code[i + 2] = (byte)Instruction.POP;
        }
        Transaction tx = Build.A.Transaction.WithCode(code).WithNonce(nonce).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(tx);
        clock.Target = method == "call" ? nonce + 1 : nonce;
        clock.Enabled = true;
        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        using CancellationTokenSource testWait = new(TimeSpan.FromSeconds(10));
        ArrayBufferWriter<byte> bytes = new();
        Task write = Task.Run(async () =>
        {
            try
            {
                IDebugRpcModule module = WithDeadlineClock(chain.DebugRpcModule, clock);
                if (method == "transaction")
                {
                    await RpcTest.TestStreamedRequest(module, pipe.Writer, "debug_traceTransaction",
                        tx.Hash!, new { timeout = "1s", streamMode = true });
                }
                else
                {
                    var call = new { from = TestItem.AddressB, nonce = $"0x{clock.Target:x}", gas = "0xf4240", data = code.ToHexString(true) };
                    var options = new { timeout = "1s", streamMode = true, txIndex = method == "indexed-call" ? "0x0" : null };
                    await RpcTest.TestStreamedRequest(module, pipe.Writer, "debug_traceCall", call, block.Hash!, options);
                }
            }
            finally { await pipe.Writer.CompleteAsync(); }
        });
        try
        {
            ReadResult first = await pipe.Reader.ReadAsync(testWait.Token);
            try
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(first.Buffer.Length, Is.GreaterThan(16 * 1024));
                    Assert.That(write.IsCompleted, Is.False);
                }
                if (!expires)
                {
                    clock.Advance(clock.Target);
                    clock.Advance(clock.Target);
                }
                foreach (ReadOnlyMemory<byte> segment in first.Buffer) bytes.Write(segment.Span);
            }
            finally { pipe.Reader.AdvanceTo(first.Buffer.End); }
            while (true)
            {
                ReadResult read = await pipe.Reader.ReadAsync(testWait.Token);
                foreach (ReadOnlyMemory<byte> segment in read.Buffer) bytes.Write(segment.Span);
                pipe.Reader.AdvanceTo(read.Buffer.End);
                if (read.IsCompleted) break;
            }
            if (expires)
            {
                GethTraceDeadlineException failure = (await Assert.ThrowsAsync<GethTraceDeadlineException>(() => write))!;
                Assert.That(failure.Message, Is.EqualTo("execution timeout"));
                Assert.Throws<Newtonsoft.Json.JsonReaderException>(() => JToken.Parse(Encoding.UTF8.GetString(bytes.WrittenSpan)));
            }
            else
            {
                await write;
                Assert.That((bool?)JToken.Parse(Encoding.UTF8.GetString(bytes.WrittenSpan))["result"]?["failed"], Is.False);
            }
        }
        finally
        {
            await pipe.Reader.CompleteAsync();
            await write.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task Debug_traceTransaction_javascript_duration_policy(
        [Values("bad", "5s", "0s", "-1s", "121s", "4294968s")] string timeout,
        [Values(null, false, true)] bool? streamMode)
    {
        DeadlineExecution clock = new();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        Transaction transaction = Build.A.Transaction.WithNonce(chain.ReadOnlyState.GetNonce(TestItem.AddressB))
            .SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        await chain.AddBlock(transaction);
        clock.Enabled = true;
        const string tracer = "{fault:function(){},result:function(){return {};}}";
        string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock), "debug_traceTransaction",
            transaction.Hash!, new { tracer, timeout, streamMode });
        string expected;
        if (timeout == "bad")
        {
            expected = """{"jsonrpc":"2.0","error":{"code":-32000,"message":"time: invalid duration \"bad\""},"id":67}""";
        }
        else if (timeout is "0s" or "-1s")
        {
            expected = """{"jsonrpc":"2.0","error":{"code":-32000,"message":"execution timeout"},"id":67}""";
        }
        else
        {
            expected = """{"jsonrpc":"2.0","result":{},"id":67}""";
        }

        Assert.That(JToken.Parse(response), Is.EqualTo(JToken.Parse(expected)).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Debug_traceTransaction_javascript_constructor_precedes_duration(
        [Values("callbacks", "setup")] string failure,
        [Values(null, false, true)] bool? streamMode)
    {
        using Context context = await Context.Create();
        Transaction transaction = await AddBlockWithTransfer(context);
        string tracer = failure == "callbacks" ? "{}"
            : "{fault:function(){},setup:function(){throw Error('setup-before-timeout');},result:function(){return {};}}";
        string validDuration = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction",
            transaction.Hash!, new { tracer, timeout = "5s", streamMode });
        string badDuration = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction",
            transaction.Hash!, new { tracer, timeout = "bad", streamMode });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(validDuration)["error"], Is.Not.Null, validDuration);
            Assert.That(badDuration, Is.EqualTo(validDuration));
        }
    }

    [Test]
    public async Task Debug_traceTransaction_javascript_selector_errors(
        [Values("debug_traceTransaction", "debug_traceTransactionByBlockAndIndex", "debug_traceTransactionByBlockhashAndIndex",
            "debug_traceTransactionInBlockByHash", "debug_traceTransactionInBlockByIndex")] string method,
        [Values("unknownTracer", "{fault:function(){}} ", "{ ) }")] string tracer,
        [Values] bool mux)
    {
        using Context context = await Context.Create();
        Transaction transaction = await AddBlockWithTransfer(context);
        Block block = context.Blockchain.BlockTree.Head!;
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [tracer] = new { } }) }
            : new { tracer };
        string blockRlp = Rlp.Encode(block).ToHexString(true);
        object[] parameters = method switch
        {
            "debug_traceTransaction" => [transaction.Hash!, options],
            "debug_traceTransactionByBlockAndIndex" => [block.Number, "0x0", options],
            "debug_traceTransactionByBlockhashAndIndex" => [block.Hash!, "0x0", options],
            "debug_traceTransactionInBlockByHash" => [blockRlp, transaction.Hash!, options],
            _ => [blockRlp, "0x0", options]
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);
        string expectedMessage = tracer switch
        {
            "unknownTracer" => "ReferenceError: unknownTracer is not defined at <eval>:1:2(0)",
            "{ ) }" => "SyntaxError: Unexpected token ')'",
            _ => "trace object must expose a function result()"
        };
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["result"], Is.Null, response);
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo(expectedMessage), response);
            Assert.That(json["error"]?["data"], Is.Null, response);
        }
    }

    [Test]
    public async Task Debug_extensions_keep_their_javascript_compile_error_envelopes(
        [Values("debug_simulateV1", "debug_traceCallMany", "debug_traceCallMany overrides")] string method, [Values] bool streamMode)
    {
        using Context context = await Context.Create();
        await AddBlockWithTransfer(context);
        const string valid = "{fault:function(){},result:function(){return 1;}}";
        string before = await Send(valid);
        Assert.That(JToken.Parse(before)["error"], Is.Null, before);
        string response = await Send("{ ) }");
        JToken json = JToken.Parse(response);
        if (method == "debug_traceCallMany")
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That((bool?)json["result"]?[0]?[0]?["failed"], Is.True, response);
            }
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["result"], Is.Null, response);
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidParams), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo("Tracer code could not be compiled: SyntaxError: Unexpected token ')'"), response);
            }
        }
        string after = await Send(valid);
        Assert.That(JToken.Parse(after)["error"], Is.Null, after);

        Task<string> Send(string tracer)
        {
            object call = new { from = TestItem.AddressA.ToString(), to = TestItem.AddressD.ToString(), gas = "0x186a0" };
            object options = new { tracer, streamMode };
            return method switch
            {
                "debug_simulateV1" => RpcTest.TestSerializedRequest(context.DebugRpcModule, method,
                    new { blockStateCalls = new[] { new { calls = new[] { call } } } }, "latest", options),
                "debug_traceCallMany" => RpcTest.TestSerializedRequest(context.DebugRpcModule, method,
                    new[] { new { transactions = new[] { call } } }, "latest", options),
                _ => RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceCallMany",
                    new[] { new { transactions = new[] { call }, stateOverrides = new Dictionary<string, object>() } }, "latest", options)
            };
        }
    }

    [TestCase("debug_traceCall", "expression", ErrorCodes.Timeout)]
    [TestCase("debug_traceCall", "setup", ErrorCodes.Timeout)]
    [TestCase("debug_traceCall indexed", "setup", ErrorCodes.Timeout)]
    [TestCase("debug_traceTransaction", "expression", ErrorCodes.Timeout)]
    [TestCase("debug_traceTransaction", "setup", ErrorCodes.Timeout)]
    [TestCase("debug_simulateV1", "setup", ErrorCodes.InternalError)]
    [TestCase("debug_traceCallMany", "setup", null)]
    public async Task Debug_javascript_tracer_creation_stops_at_the_request_timeout(string method, string phase, int? expectedError)
    {
        using Context context = await Context.Create();
        Transaction transaction = await AddBlockWithTransfer(context);
        IJsonRpcConfig config = context.Blockchain.Container.Resolve<IJsonRpcConfig>();
        const string valid = "{fault:function(){},result:function(){return 1;}}";
        // The script ends on its own after 30 s, so a tracer the request timeout cannot stop fails the bound instead of hanging.
        const string busy = "var end=Date.now()+30000;while(Date.now()<end){}throw Error('creation-escape');";
        string tracer = phase == "expression"
            ? "{fault:function(){},result:(function(){" + busy + "})()}"
            : "{fault:function(){},result:function(){return 1;},setup:function(){" + busy + "}}";
        string warm = await Send(valid);
        Assert.That(JToken.Parse(warm)["error"], Is.Null, warm);

        int timeout = config.Timeout;
        config.Timeout = 500;
        Stopwatch elapsed = Stopwatch.StartNew();
        string response = await Send(tracer);
        elapsed.Stop();
        config.Timeout = timeout;
        string after = await Send(valid);

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(15)), response);
            Assert.That(response, Does.Not.Contain("creation-escape"));
            if (expectedError == ErrorCodes.Timeout)
                Assert.That((string?)json["error"]?["message"], Is.EqualTo($"{method.Split(' ')[0]} request was canceled due to enabled timeout."), response);
            else if (expectedError is not null)
                Assert.That((string?)json["error"]?["message"], Does.Contain("canceled"), response);
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(expectedError), response);
            if (expectedError is null) Assert.That((bool?)json["result"]?[0]?[0]?["failed"], Is.True, response);
            Assert.That(JToken.Parse(after)["error"], Is.Null, after);
        }

        Task<string> Send(string script)
        {
            object call = new { from = TestItem.AddressA.ToString(), to = TestItem.AddressD.ToString(), gas = "0x186a0" };
            object options = new { tracer = script, timeout = "30s" };
            return method switch
            {
                "debug_traceCall" => RpcTest.TestSerializedRequest(context.DebugRpcModule, config.Timeout, method, call, "latest", options),
                "debug_traceCall indexed" => RpcTest.TestSerializedRequest(context.DebugRpcModule, config.Timeout, "debug_traceCall", call, "latest",
                    new { tracer = script, timeout = "30s", txIndex = "0x0" }),
                "debug_traceTransaction" => RpcTest.TestSerializedRequest(context.DebugRpcModule, config.Timeout, method, transaction.Hash!, options),
                "debug_simulateV1" => RpcTest.TestSerializedRequest(context.DebugRpcModule, config.Timeout, method,
                    new { blockStateCalls = new[] { new { calls = new[] { call } } } }, "latest", options),
                _ => RpcTest.TestSerializedRequest(context.DebugRpcModule, config.Timeout, method, new[] { new { transactions = new[] { call } } }, "latest", options)
            };
        }
    }

    [TestCase(null, "{}")]
    [TestCase("missingTracer", "{}")]
    [TestCase("prestateTracer", "{\"diffMode\":[]}")]
    public async Task Debug_traceTransaction_unknown_hash_returns_geth_error_before_tracer_validation(string? tracer, string configuration)
    {
        using Context context = await Context.Create();
        using JsonDocument config = JsonDocument.Parse(configuration);
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction",
            TestItem.KeccakA, new { tracer, tracerConfig = config.RootElement, timeout = "5s" });

        Assert.That(JToken.Parse(response), Is.EqualTo(JToken.Parse(
            """{"jsonrpc":"2.0","error":{"code":-32000,"message":"transaction not found"},"id":67}"""))
            .Using(JToken.EqualityComparer));
    }

    [TestCase("{\"diffMode\":[]}", true)]
    [TestCase("{}", false)]
    public async Task Debug_traceTransaction_native_config_errors_are_execution_input_errors(string configuration, bool invalid)
    {
        using Context context = await Context.Create();
        Transaction transaction = await AddBlockWithTransfer(context);
        using JsonDocument config = JsonDocument.Parse(configuration);
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction", transaction.Hash!,
            new { tracer = "prestateTracer", tracerConfig = config.RootElement, timeout = "5s" });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            if (invalid)
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"], Does.Contain("cannot unmarshal"), response);
                Assert.That(json["result"], Is.Null, response);
            }
            else
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That(json["result"], Is.TypeOf<JObject>(), response);
                Assert.That(json["result"]?[transaction.SenderAddress!.ToString()], Is.Not.Null, response);
            }
        }
    }

    [TestCase("json", ErrorCodes.InvalidParams)]
    [TestCase("format", ErrorCodes.InternalError)]
    [TestCase("cancellation", ErrorCodes.Timeout)]
    [NonParallelizable]
    public async Task Debug_traceTransaction_native_host_errors_keep_existing_classification(string failureKind, int expectedError)
    {
        string tracer = $"{nameof(Debug_traceTransaction_native_host_errors_keep_existing_classification)}-{failureKind}-{Guid.NewGuid():N}";
        Exception failure = failureKind switch
        {
            "json" => new JsonException("host construction failure"),
            "format" => new FormatException("host construction failure"),
            _ => new OperationCanceledException("host construction failure")
        };
        GethLikeNativeTracerFactory.RegisterTracer(tracer, (_, _, _, _) => throw failure);
        using Context context = await Context.Create();
        Transaction transaction = await AddBlockWithTransfer(context);
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction", transaction.Hash!,
            new { tracer, timeout = "5s" });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(expectedError), response);
            Assert.That(json["result"], Is.Null, response);
        }
    }

    [TestCaseSource(nameof(TraceTransactionTransferSource))]
    [TestCaseSource(nameof(TraceTransactionContractSource))]
    public async Task Debug_traceTransaction(Func<TestRpcBlockchain, Transaction> factory, GethTraceOptions options, string expected)
    {
        using Context context = await Context.Create();

        Transaction transaction = factory(context.Blockchain);
        await context.Blockchain.AddBlock(transaction);

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction", transaction.Hash, options);

        Assert.That(JToken.Parse(response), Is.EqualTo(JToken.Parse(expected)).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Debug_traceTransaction_opcode_logger_limit_counts_steps_and_preserves_named_output(
        [Values] bool streamMode, [Values(null, NativeCallTracer.CallTracer)] string? tracer)
    {
        using Context context = await Context.Create();
        byte[] code = Prepare.EvmCode.PushData(42).PushData(0).Op(Instruction.MSTORE)
            .PushData(32).PushData(0).Op(Instruction.RETURN).Done;
        Transaction transaction = Build.A.Transaction
            .WithNonce(context.Blockchain.ReadOnlyState.GetNonce(TestItem.AddressA)).WithCode(code).WithGasLimit(100_000)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await context.Blockchain.AddBlock(transaction);
        Dictionary<string, object> options = new() { ["streamMode"] = streamMode };
        if (tracer is not null) options["tracer"] = tracer;
        string unlimited = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction", transaction.Hash, options);
        options["limit"] = 0;
        string zero = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction", transaction.Hash, options);
        options["limit"] = 2;
        string limited = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction", transaction.Hash, options);
        JToken expected = JToken.Parse(unlimited);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expected["error"], Is.Null, unlimited);
            Assert.That(expected["result"], Is.TypeOf<JObject>(), unlimited);
            Assert.That(JToken.DeepEquals(JToken.Parse(zero), expected), Is.True, zero);
        }
        if (expected["result"] is not JObject result) return;
        if (tracer is null)
        {
            JToken? logs = result["structLogs"];
            Assert.That(logs, Is.TypeOf<JArray>(), unlimited);
            if (logs is not JArray entries) return;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(entries, Has.Count.GreaterThan(2), unlimited);
                Assert.That((bool?)result["failed"], Is.False, unlimited);
                Assert.That((string?)result["returnValue"], Is.Not.Null.And.Not.Empty.And.Not.EqualTo("0x"), unlimited);
            }
            if (entries.Count <= 2) return;
            for (int i = 0; i < 2; i++)
            {
                Assert.That(entries[i], Is.TypeOf<JObject>(), unlimited);
                if (entries[i] is not JObject entry) return;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((string?)entry["op"], Is.Not.Null.And.Not.Empty, unlimited);
                    Assert.That((long?)entry["gasCost"], Is.GreaterThan(0), unlimited);
                }
            }
            while (entries.Count > 2)
                entries.RemoveAt(entries.Count - 1);
        }
        Assert.That(JToken.DeepEquals(JToken.Parse(limited), expected), Is.True, limited);
    }

    [Test]
    public async Task Debug_traceTransaction_with_block_override_does_not_mutate_cached_header()
    {
        using Context context = await Context.Create();

        Transaction transaction = await AddBlockWithTransfer(context);

        BlockHeader header = context.Blockchain.BlockTree.Head!.Header;
        UInt256 baseFee = header.BaseFeePerGas;

        GethTraceOptions options = new()
        {
            BlockOverrides = new BlockOverride { BaseFeePerGas = baseFee + UInt256.One }
        };
        await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction", transaction.Hash, options);

        Assert.That(header.BaseFeePerGas, Is.EqualTo(baseFee), "block override must not write into the block-tree-cached header");
    }

    // Block traces ignore block overrides, so they run with a state override or with none.
    private static IEnumerable<TestCaseData> ReplayCases()
    {
        Func<ulong, ulong, GethTraceOptions?> none = static (_, _) => null;
        Func<ulong, ulong, GethTraceOptions?> nonceOverride = static (nonce, _) => new()
        {
            StateOverrides = new Dictionary<Address, AccountOverride> { [TestItem.AddressA] = new() { Nonce = nonce + 5 } }
        };
        Func<ulong, ulong, GethTraceOptions?> timeOverride = static (_, timestamp) => new()
        {
            BlockOverrides = new BlockOverride { Time = timestamp + 12 }
        };

        foreach (string method in new[] { "debug_traceTransaction", "debug_traceBlockByHash", "debug_intermediateRoots", "debug_standardTraceBlockToFile" })
        {
            yield return new TestCaseData(method, none).SetArgDisplayNames(method, "none");
            // debug_intermediateRoots keeps the signed nonces, so a nonce override ends its replay at that transaction.
            if (method != "debug_intermediateRoots")
                yield return new TestCaseData(method, nonceOverride).SetArgDisplayNames(method, "state");
        }

        yield return new TestCaseData("debug_traceTransaction", timeOverride).SetArgDisplayNames("debug_traceTransaction", "block");
        yield return new TestCaseData("debug_storageRangeAt", none).SetArgDisplayNames("debug_storageRangeAt", "none");
        yield return new TestCaseData("proof_getTransactionReceipt", none).SetArgDisplayNames("proof_getTransactionReceipt", "none");
    }

    /// <summary>
    /// A replay writes into each transaction it runs the nonce it loads from state, the sender it recovers and the gas it
    /// spends, with or without overrides, so it runs on copies that keep the transaction's type and state, and the block
    /// tree keeps its own transactions with their values. The block has two transactions, so that a replay up to the
    /// second, as the trace of the second and the storage before it are, runs the first too.
    /// </summary>
    [TestCaseSource(nameof(ReplayCases))]
    public async Task Replay_leaves_the_block_tree_transactions_unchanged(string method, Func<ulong, ulong, GethTraceOptions?> createOptions)
    {
        List<Transaction> replayed = [];
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new ExecutedTransactionsAdapter(inner, replayed)));

        ReplayCopies.Stored[] stored = await ReplayCopies.MineSubclassTransactions(chain, TestItem.PrivateKeyA, replayed, 2);
        BlockHeader head = chain.BlockTree.Head!.Header;
        Hash256 blockHash = head.Hash!;
        Hash256 second = stored[1].Hash;
        GethTraceOptions? options = createOptions(stored[0].Nonce, head.Timestamp);
        Hash256 subject = method == "debug_traceTransaction" ? second : blockHash;

        string? error = method switch
        {
            "debug_intermediateRoots" => chain.DebugRpcModule.debug_intermediateRoots(blockHash, options).Result.Error,
            "debug_standardTraceBlockToFile" => TraceBlockToFile(chain, blockHash, options),
            "debug_storageRangeAt" => ErrorOf(await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, blockHash, 1, TestItem.AddressC, "0x", 10)),
            "proof_getTransactionReceipt" => ProveReceipt(chain, second, head),
            _ => ErrorOf(options is null
                ? await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, subject)
                : await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, subject, options)),
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(error, Is.Null);
            Assert.That(chain.BlockTree.FindBlock(blockHash, BlockTreeLookupOptions.None)!.Transactions,
                Is.EqualTo(stored.Select(static s => s.Instance)).Using<Transaction>(ReferenceEquals), "the block tree keeps its own transactions");
            ReplayCopies.AssertReplayedCopies(replayed, method == "debug_storageRangeAt" ? 1 : 2, stored);
        }

        static string? ErrorOf(string response) => JToken.Parse(response)["error"]?.ToString();

        static string? TraceBlockToFile(TestRpcBlockchain chain, Hash256 blockHash, GethTraceOptions? options)
        {
            ResultWrapper<IEnumerable<string>> result = chain.DebugRpcModule.debug_standardTraceBlockToFile(blockHash, options!);
            foreach (string file in result.Data ?? [])
                File.Delete(file);
            return result.Result.Error;
        }

        // The receipt proof is built from the replay's receipts when stored receipts do not match receiptsRoot, and
        // the transaction proof from the block's own transactions, so both must still prove against the block's roots.
        static string? ProveReceipt(TestRpcBlockchain chain, Hash256 txHash, BlockHeader head)
        {
            Block headBlock = chain.BlockTree.Head!;
            TxReceipt[] storedReceipts = chain.ReceiptStorage.Get(headBlock);
            storedReceipts[0].GasUsedTotal++;
            chain.ReceiptStorage.Insert(headBlock, storedReceipts);

            ResultWrapper<ReceiptWithProof?> result = chain.ProofRpcModule.proof_getTransactionReceipt(txHash, false);
            if (result.Data is not { } proof) return result.Result.Error ?? "no receipt";
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Keccak.Compute(proof.ReceiptProof[0]), Is.EqualTo(head.ReceiptsRoot), "the receipt proof proves against the block's receipts root");
                Assert.That(Keccak.Compute(proof.TxProof[0]), Is.EqualTo(head.TxRoot), "the transaction proof proves against the block's transactions root");
                Assert.That(proof.Receipt.From, Is.EqualTo(TestItem.AddressA));
            }
            return result.Result.Error;
        }
    }

    // Zero is the case where the overridden target would pass for genesis and open pre-genesis state; a cold
    // header cache is the case where the parent lookup keys on the overridden number and misses the store.
    [Test]
    public async Task Debug_traceTransaction_with_block_number_override_traces_against_the_original_parent_state([Values(0ul, 1000ul)] ulong numberOverride)
    {
        using Context context = await Context.Create();

        Transaction transaction = await AddBlockWithTransfer(context);
        ((IClearableCache)context.Blockchain.Container.Resolve<IHeaderStore>()).ClearCache();

        GethTraceOptions options = new() { BlockOverrides = new BlockOverride { Number = numberOverride } };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction", transaction.Hash, options);

        JToken result = JToken.Parse(response)["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["failed"]?.Value<bool>(), Is.False, response);
            Assert.That(result["gas"]?.Value<ulong>(), Is.EqualTo(GasCostOf.Transaction));
        }
    }

    [Test]
    public async Task Historical_trace_reads_storage_override([Values] bool wholeBlock, [Values("callTracer", "prestateTracer", "javascript")] string tracer)
    {
        using Context ctx = await Context.Create();
        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressD).WithNonce(ctx.Blockchain.ReadOnlyState.GetNonce(TestItem.AddressA))
            .WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block block = await ctx.Blockchain.AddBlock(tx);
        const string key = "0x0000000000000000000000000000000000000000000000000000000000000000";
        const string value = "0x000000000000000000000000000000000000000000000000000000000000002a";
        const string untouchedKey = "0x0000000000000000000000000000000000000000000000000000000000000001";
        const string untouchedValue = "0x000000000000000000000000000000000000000000000000000000000000002b";
        object options = new
        {
            tracer = tracer == "javascript" ? "{fault:function(){},result:function(ctx,db){return toHex(db.getState(ctx.to,toWord('0x1')))}}" : tracer,
            tracerConfig = new { diffMode = true },
            stateOverrides = new Dictionary<string, object>
            {
                [TestItem.AddressD.ToString()] = new
                {
                    code = "0x600054600052600160005560206000f3",
                    stateDiff = new Dictionary<string, string> { [key] = value, [untouchedKey] = untouchedValue }
                }
            }
        };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, wholeBlock ? "debug_traceBlockByHash" : "debug_traceTransaction",
            wholeBlock ? block.Hash : tx.Hash, options);
        JToken result = JToken.Parse(response)["result"]!;
        if (wholeBlock) result = result[0]!["result"]!;
        string? actual = tracer switch
        {
            "prestateTracer" => (string?)result["pre"]?[TestItem.AddressD.ToString()]?["storage"]?[key],
            "callTracer" => (string?)result["output"],
            _ => (string?)result
        };
        Assert.That(actual, Is.EqualTo(tracer == "javascript" ? untouchedValue : value), response);
    }

    [Test]
    public async Task Debug_traceTransaction_callTracer_log_index_continues_from_preceding_transactions()
    {
        using Context context = await Context.Create();

        ulong nonce = context.Blockchain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction first = Build.A.Transaction
            .WithNonce(nonce)
            .WithCode(Prepare.EvmCode.Log(0, 0).Log(0, 0).STOP().Done)
            .WithGasLimit(100000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        Transaction second = Build.A.Transaction
            .WithNonce(nonce + 1)
            .WithCode(Prepare.EvmCode.Log(0, 0).STOP().Done)
            .WithGasLimit(100000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        await context.Blockchain.AddBlock(first, second);

        GethTraceOptions options = new()
        {
            Tracer = NativeCallTracer.CallTracer,
            TracerConfig = JsonSerializer.Deserialize<JsonElement>("""{"withLog":true}""")
        };
        string trace = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction", second.Hash, options);
        string blockTrace = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber", context.Blockchain.BlockTree.Head!.Number, options);
        string receipt = await RpcTest.TestSerializedRequest(context.Blockchain.EthRpcModule, "eth_getTransactionReceipt", second.Hash);

        JToken traceLog = JToken.Parse(trace)["result"]!["logs"]!.Single();
        JToken blockTraceLog = JToken.Parse(blockTrace)["result"]![1]!["result"]!["logs"]!.Single();
        JToken receiptLog = JToken.Parse(receipt)["result"]!["logs"]!.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string)receiptLog["logIndex"]!, Is.EqualTo("0x2"));
            Assert.That((string)traceLog["index"]!, Is.EqualTo("0x2"));
            Assert.That((string)blockTraceLog["index"]!, Is.EqualTo("0x2"));
        }
    }

    [TestCaseSource(nameof(TraceTransactionTransferSource))]
    [TestCaseSource(nameof(TraceTransactionContractSource))]
    public async Task Debug_traceTransactionByBlockAndIndex(Func<TestRpcBlockchain, Transaction> factory, GethTraceOptions options, string expected)
    {
        using Context context = await Context.Create();

        Transaction transaction = factory(context.Blockchain);
        await context.Blockchain.AddBlock(transaction);

        ulong blockNumber = context.Blockchain.BlockTree.Head!.Number;
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionByBlockAndIndex", blockNumber, "0x0", options);

        Assert.That(JToken.Parse(response), Is.EqualTo(JToken.Parse(expected)).Using(JToken.EqualityComparer));
    }

    [TestCase("latest")]
    [TestCase("pending")]
    [TestCase(null, TestName = "Debug_traceTransactionByBlockAndIndex_accepts_block_hash")]
    public async Task Debug_traceTransactionByBlockAndIndex_accepts_block_tag_or_hash(string? blockTag)
    {
        using Context context = await Context.Create();

        await AddBlockWithTransfer(context);

        Block head = context.Blockchain.BlockTree.Head!;
        // A hash cannot be a constant TestCase argument, so a null tag stands for the head's hash
        object blockParameter = blockTag ?? (object)head.Hash!;
        string expected = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionByBlockAndIndex", head.Number, "0x0");
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionByBlockAndIndex", blockParameter, "0x0");

        JToken expectedToken = JToken.Parse(expected);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expectedToken["result"]?["failed"]?.Value<bool>(), Is.False, "the numeric baseline must actually trace, otherwise the comparison below is vacuous");
            Assert.That(JToken.Parse(response), Is.EqualTo(expectedToken).Using(JToken.EqualityComparer));
        }
    }

    [Test]
    public async Task Debug_traceTransactionByBlockAndIndex_does_not_fall_back_to_the_canonical_block()
    {
        using Context context = await Context.Create();

        await AddBlockWithTransfer(context);
        Block canonical = context.Blockchain.BlockTree.Head!;
        BlockHeader parent = context.Blockchain.BlockTree.FindHeader(canonical.ParentHash!, BlockTreeLookupOptions.None)!;

        Block sideChain = Build.A.Block
            .WithParent(parent)
            .WithStateRoot(TestItem.KeccakA)
            .WithExtraData([1])
            .TestObject;
        AddBlockResult suggested = context.Blockchain.BlockTree.SuggestBlock(sideChain, BlockTreeSuggestOptions.ForceDontSetAsMain);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(suggested, Is.EqualTo(AddBlockResult.Added), "the sibling must actually reach the block tree for this test to mean anything");
            Assert.That(context.Blockchain.BlockTree.FindBlock(canonical.Number, BlockTreeLookupOptions.RequireCanonical)!.Hash,
                Is.EqualTo(canonical.Hash), "the suggested sibling must stay off the canonical chain for this test to mean anything");
        }

        string byNumber = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionByBlockAndIndex", canonical.Number, "0x0");
        string byHash = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionByBlockAndIndex", sideChain.Hash!, "0x0");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(byNumber)["result"]?["failed"]?.Value<bool>(), Is.False, "the canonical block at that height does have a transaction to trace");
            AssertTracerWasReached(byHash, "has only 0 transactions",
                "a non-canonical hash must not silently trace the canonical block at the same height");
        }
    }

    [Test]
    public async Task Debug_traceTransactionByBlockAndIndex_rejects_a_negative_index()
    {
        using Context context = await Context.Create();

        await AddBlockWithTransfer(context);
        Block head = context.Blockchain.BlockTree.Head!;

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionByBlockAndIndex", head.Number, -1);

        AssertTracerWasReached(response, $"has only {head.Transactions.Length} transactions and the requested tx index was -1",
            "a negative index must be reported by the bounds check, not indexed into the transaction array");
    }

    [Test]
    public async Task Debug_traceTransactionByBlockAndIndex_needs_no_state_for_genesis()
    {
        using Context context = await Context.Create();

        await AddBlockWithTransfer(context);

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionByBlockAndIndex", 0UL, "0x0");

        AssertTracerWasReached(response, "has only 0 transactions",
            "genesis has no parent to replay from, so no base-state check applies and the request must not be rejected");
    }

    /// <summary>
    /// Asserts that a trace request reached transaction tracing rather than being rejected by the base-state
    /// guard, and that the resulting error contains <paramref name="expectedErrorSubstring"/>.
    /// </summary>
    /// <remarks>
    /// A response rejected by the guard has no "result" node, so <c>["result"]?["error"]</c> silently
    /// evaluates to <see langword="null"/> and handing that to <see cref="Does.Contain"/> throws
    /// <see cref="ArgumentException"/> instead of failing the assertion - checking for null first keeps
    /// <paramref name="because"/> reaching the test report.
    /// </remarks>
    private static void AssertTracerWasReached(string response, string expectedErrorSubstring, string because)
    {
        string? error = JToken.Parse(response)["result"]?["error"]?.Value<string>();

        Assert.That(error, Is.Not.Null, because);
        if (error is not null)
        {
            Assert.That(error, Does.Contain(expectedErrorSubstring), because);
        }
    }

    // A streamed trace reports a failure inside `result`, so only non-empty structLogs prove that the trace ran.
    [Test]
    public async Task Debug_traceTransaction_without_options_streams_struct_logs()
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransaction", block.Transactions[^1].Hash!);

        AssertStructLogsTraced(JToken.Parse(response)["result"]!, response);
    }

    private static void AssertStructLogsTraced(JToken trace, string response)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace["error"], Is.Null, response);
            Assert.That((JArray?)trace["structLogs"], Is.Not.Null.And.Not.Empty, response);
        }
    }

    [Test]
    public async Task Debug_trace_buffered_invalid_replay_returns_tracing_failed(
        [Values("debug_traceTransaction", "debug_traceTransactionByBlockhashAndIndex", "debug_traceTransactionByBlockAndIndex",
            "debug_traceBlockByNumber", "debug_traceBlockByHash")] string method)
    {
        using Context context = await Context.Create();
        Transaction transaction = await AddBlockWithTransfer(context);
        Block block = context.Blockchain.BlockTree.Head!;
        GethTraceOptions options = new()
        {
            Tracer = NativeCallTracer.CallTracer,
            StreamMode = false,
            StateOverrides = new Dictionary<Address, AccountOverride> { [TestItem.AddressA] = new() { Balance = UInt256.Zero } }
        };
        object[] parameters = method switch
        {
            "debug_traceTransaction" => [transaction.Hash!, options],
            "debug_traceTransactionByBlockhashAndIndex" => [block.Hash!, 0, options],
            "debug_traceTransactionByBlockAndIndex" => [block.Number, 0, options],
            "debug_traceBlockByNumber" => [block.Number, options],
            _ => [block.Hash!, options]
        };

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Does.StartWith("tracing failed: insufficient funds"), response);
            Assert.That(json["result"], Is.Null, response);
        }
    }

    private static async Task<Transaction> AddBlockWithTransfer(Context context)
    {
        Transaction transaction = Build.A.Transaction
            .WithNonce(context.Blockchain.ReadOnlyState.GetNonce(TestItem.AddressA))
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        await context.Blockchain.AddBlock(transaction);
        return transaction;
    }

    [TestCaseSource(nameof(TraceTransactionTransferSource))]
    [TestCaseSource(nameof(TraceTransactionContractSource))]
    public async Task Debug_traceTransactionByBlockhashAndIndex(Func<TestRpcBlockchain, Transaction> factory, GethTraceOptions options, string expected)
    {
        using Context context = await Context.Create();

        Transaction transaction = factory(context.Blockchain);
        await context.Blockchain.AddBlock(transaction);

        Hash256? blockHash = context.Blockchain.BlockTree.Head!.Hash;
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionByBlockhashAndIndex", blockHash, "0x0", options);

        Assert.That(JToken.Parse(response), Is.EqualTo(JToken.Parse(expected)).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Debug_traceTransactionByBlockhashAndIndex_traces_a_block_whose_own_state_was_never_committed()
    {
        using Context context = await Context.Create();

        await AddBlockWithTransfer(context);
        BlockHeader parent = context.Blockchain.BlockTree.Head!.Header;

        // A root never committed anywhere, so HasStateForBlock fails under both backends.
        Block unprocessed = Build.A.Block
            .WithParent(parent)
            .WithStateRoot(TestItem.KeccakA)
            .TestObject;
        context.Blockchain.BlockTree.SuggestBlock(unprocessed, BlockTreeSuggestOptions.ForceDontSetAsMain);

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionByBlockhashAndIndex", unprocessed.Hash!, "0x0");

        AssertTracerWasReached(response, "has only 0 transactions",
            "the trace replays the block on top of its parent, so the block's own state is not a precondition");
    }

    [TestCaseSource(nameof(TraceTransactionTransferSource))]
    [TestCaseSource(nameof(TraceTransactionContractSource))]
    public async Task Debug_traceTransactionInBlockByHash(Func<TestRpcBlockchain, Transaction> factory, GethTraceOptions options, string expected)
    {
        using Context context = await Context.Create();

        Transaction transaction = factory(context.Blockchain);
        await context.Blockchain.AddBlock(transaction);

        string blockRlp = Rlp.Encode(context.Blockchain.BlockTree.Head!).ToHexString(true);
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionInBlockByHash", blockRlp, transaction.Hash, options);

        Assert.That(JToken.Parse(response), Is.EqualTo(JToken.Parse(expected)).Using(JToken.EqualityComparer));
    }

    [TestCaseSource(nameof(TraceTransactionTransferSource))]
    [TestCaseSource(nameof(TraceTransactionContractSource))]
    public async Task Debug_traceTransactionInBlockByIndex(Func<TestRpcBlockchain, Transaction> factory, GethTraceOptions options, string expected)
    {
        using Context context = await Context.Create();

        Transaction transaction = factory(context.Blockchain);
        await context.Blockchain.AddBlock(transaction);

        string blockRlp = Rlp.Encode(context.Blockchain.BlockTree.Head!).ToHexString(true);
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionInBlockByIndex", blockRlp, "0x0", options);

        Assert.That(JToken.Parse(response), Is.EqualTo(JToken.Parse(expected)).Using(JToken.EqualityComparer));
    }

    private static IEnumerable<TestCaseData> TraceTransactionTransferSource()
    {
        Func<TestRpcBlockchain, Transaction> transferTransaction = (TestRpcBlockchain b) => Build.A.Transaction
            .WithNonce(b.ReadOnlyState.GetNonce(TestItem.AddressA))
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;

        yield return new TestCaseData(
            transferTransaction,
            new GethTraceOptions(),
            """{"jsonrpc":"2.0","result":{"gas":21000,"failed":false,"returnValue":"0x","structLogs":[]},"id":67}"""
        )
        { TestName = "Transfer with blockMemoryTracer" };

        yield return new TestCaseData(
            transferTransaction,
            new GethTraceOptions { Tracer = "{gasUsed: [], step: function(log) { this.gasUsed.push(log.getGas()); }, result: function() { return this.gasUsed; }, fault: function(){}}" },
            """{"jsonrpc":"2.0","result":[],"id":67}"""
        )
        { TestName = "Transfer with javaScriptTracer" };

        yield return new TestCaseData(
            transferTransaction,
            new GethTraceOptions { Tracer = Native4ByteTracer.FourByteTracer },
            """{"jsonrpc":"2.0","result":{},"id":67}"""
        )
        { TestName = "Transfer with " + Native4ByteTracer.FourByteTracer };

        yield return new TestCaseData(
            transferTransaction,
            new GethTraceOptions { Tracer = NativeNoopTracer.NoopTracer },
            """{"jsonrpc":"2.0","result":{},"id":67}"""
        )
        { TestName = "Transfer with " + NativeNoopTracer.NoopTracer };

        yield return new TestCaseData(
            transferTransaction,
            new GethTraceOptions { Tracer = NativeCallTracer.CallTracer },
            """
            {
                "jsonrpc": "2.0",
                "result": {
                    "type": "CALL",
                    "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
                    "to": "0x0000000000000000000000000000000000000000",
                    "value": "0x1",
                    "gas": "0x5208",
                    "gasUsed": "0x5208",
                    "input": "0x"
                },
                "id": 67
            }
            """
        )
        { TestName = "Transfer with " + NativeCallTracer.CallTracer };

        yield return new TestCaseData(
            transferTransaction,
            new GethTraceOptions { Tracer = NativePrestateTracer.PrestateTracer },
            """
            {
                "jsonrpc": "2.0",
                "result": {
                    "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099": {
                        "balance": "0x3635c9adc5de9f09e5",
                        "nonce": 3,
                        "code": "0xabcd",
                        "codeHash": "0xdbe576b4818846aa77e82f4ed5fa78f92766b141f282d36703886d196df39322"
                    },
                    "0x475674cb523a0a2736b7f7534390288fce16982c": {
                        "balance": "0xf618"
                    }
                },
                "id": 67
            }
            """
        )
        { TestName = "Transfer with " + NativePrestateTracer.PrestateTracer };
    }

    private static IEnumerable<TestCaseData> TraceTransactionContractSource()
    {
        byte[] code = Prepare.EvmCode
            .PushData(0)
            .PushData(32)
            .Op(Instruction.SSTORE)
            .Op(Instruction.STOP)
            .Done;

        Func<TestRpcBlockchain, Transaction> contractTransaction = (TestRpcBlockchain b) => Build.A.Transaction
            .WithNonce(b.ReadOnlyState.GetNonce(TestItem.AddressA))
            .WithCode(code)
            .WithGasLimit(100000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;

        yield return new TestCaseData(
            contractTransaction,
            new GethTraceOptions(),
            """
            {
                "jsonrpc": "2.0",
                "result": {
                    "gas": 55278,
                    "failed": false,
                    "returnValue": "0x",
                    "structLogs": [
                        {
                            "pc": 0,
                            "op": "PUSH1",
                            "gas": 46928,
                            "gasCost": 3,
                            "depth": 1,
                            "stack": []
                        },
                        {
                            "pc": 2,
                            "op": "PUSH1",
                            "gas": 46925,
                            "gasCost": 3,
                            "depth": 1,
                            "stack": [
                                "0x0"
                            ]
                        },
                        {
                            "pc": 4,
                            "op": "SSTORE",
                            "gas": 46922,
                            "gasCost": 2200,
                            "depth": 1,
                            "stack": [
                                "0x0",
                                "0x20"
                            ],
                            "storage": {
                                "0x0000000000000000000000000000000000000000000000000000000000000020": "0x0000000000000000000000000000000000000000000000000000000000000000"
                            }
                        },
                        {
                            "pc": 5,
                            "op": "STOP",
                            "gas": 44722,
                            "gasCost": 0,
                            "depth": 1,
                            "stack": []
                        }
                    ]
                },
                "id": 67
            }
            """
        )
        { TestName = "Contract with blockMemoryTracer" };

        yield return new TestCaseData(
            contractTransaction,
            new GethTraceOptions { Tracer = "{gasUsed: [], step: function(log) { this.gasUsed.push(log.getGas()); }, result: function() { return this.gasUsed; }, fault: function(){}}" },
            """{"jsonrpc":"2.0","result":[46928,46925,46922,44722],"id":67}"""
        )
        { TestName = "Contract with javaScriptTracer" };

        yield return new TestCaseData(
            contractTransaction,
            new GethTraceOptions { Tracer = Native4ByteTracer.FourByteTracer },
            """{"jsonrpc":"2.0","result":{},"id":67}"""
        )
        { TestName = "Contract with " + Native4ByteTracer.FourByteTracer };

        yield return new TestCaseData(
            contractTransaction,
            new GethTraceOptions { Tracer = NativeCallTracer.CallTracer },
            """
            {
                "jsonrpc": "2.0",
                "result": {
                    "type": "CREATE",
                    "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
                    "to": "0x0ffd3e46594919c04bcfd4e146203c8255670828",
                    "value": "0x1",
                    "gas": "0x186a0",
                    "gasUsed": "0xd7ee",
                    "input": "0x600060205500"
                },
                "id": 67
            }
            """
        )
        { TestName = "Contract with " + NativeCallTracer.CallTracer };

        yield return new TestCaseData(
            contractTransaction,
            new GethTraceOptions { Tracer = NativePrestateTracer.PrestateTracer },
            """
            {
                "jsonrpc": "2.0",
                "result": {
                    "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099": {
                        "balance": "0x3635c9adc5de9f09e5",
                        "nonce": 3,
                        "code": "0xabcd",
                        "codeHash": "0xdbe576b4818846aa77e82f4ed5fa78f92766b141f282d36703886d196df39322"
                    },
                    "0x475674cb523a0a2736b7f7534390288fce16982c": {
                        "balance": "0xf618"
                    }
                },
                "id": 67
            }
            """
        )
        { TestName = "Contract with " + NativePrestateTracer.PrestateTracer };
    }
}
