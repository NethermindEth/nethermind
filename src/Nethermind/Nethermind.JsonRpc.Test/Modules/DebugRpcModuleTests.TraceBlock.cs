// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using Microsoft.IO;
using Nethermind.Core.Resettables;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Preimage;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Core.Container;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Tracing;
using Nethermind.Trie;
using Nethermind.Consensus.Tracing;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Newtonsoft.Json.Linq;
using Microsoft.ClearScript;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using NSubstitute;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.FourByte;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Noop;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.StateGas;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

using System.Reflection;
using JavaScriptContext = Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript.Context;
using JavaScriptDb = Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript.Db;

namespace Nethermind.JsonRpc.Test.Modules;

public partial class DebugRpcModuleTests
{
    private static readonly (string Payload, string Diagnostic)[] RawBlockDecodeCases =
    [
        ("0xdeadbeef", "rlp: value size exceeds available input length"),
        ("0xc1", "rlp: value size exceeds available input length"),
        ("0xf864", "rlp: value size exceeds available input length"),
        ("0xfb80000000", "rlp: value size exceeds available input length"),
        ("0xfbffffffff", "rlp: value size exceeds available input length"),
        ("0xfc01", "rlp: value size exceeds available input length"),
        ("0xfc0100000000", "rlp: value size exceeds available input length"),
        ("0xff0100000000000000", "rlp: value size exceeds available input length"),
        ("0xffffffffffffffffff", "rlp: value size exceeds available input length"),
        ("0xf801", "Expected length greater than or equal to 56 and was 1"),
        ("0xf90038", "Length starts with 0"),
        ("0xf83af9ffff" + new string('0', 110), "RLP data is truncated: not enough bytes for the declared length prefix"),
        ("0xc0", "rlp: too few elements for types.extblock"),
        ("0x", "EOF")
    ];

    [Test]
    public async Task Streamed_native_block_traces_give_back_the_budget_of_each_written_transaction()
    {
        using Context context = await Context.Create();
        ulong nonce = context.Blockchain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Block block = await context.Blockchain.AddBlock(
            [.. Enumerable.Range(0, 2).Select(i => Build.A.Transaction
                .WithNonce(nonce + (ulong)i)
                .WithTo(TestItem.AddressB)
                .WithGasLimit(GasCostOf.Transaction)
                .SignedAndResolved(TestItem.PrivateKeyA)
                .TestObject)]);
        // One call frame fits, two do not.
        context.Blockchain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize =
            Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call.NativeCallTracer.CallFrameRetainedBytes * 3 / 2;

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber",
            block.Number, new { tracer = "callTracer", streamMode = true });

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That(json["result"]!.Select(static item => (string?)item["result"]?["type"]), Is.EqualTo(new[] { "CALL", "CALL" }), response);
            Assert.That(json["result"]!.Select(static item => item["error"]), Is.All.Null, response);
        }
    }

    [Test]
    public async Task JavaScript_block_results_share_the_response_budget([Values] bool fits)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        context.Blockchain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize = fits ? 8 : 7;
        const string tracer = "{ fault: function() {}, result: function(ctx) { return 'x' + ctx.txIndex; } }";

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber",
            block.Number, new { tracer, streamMode = false });

        JToken json = JToken.Parse(response);
        if (fits)
        {
            Assert.That(json["result"]!.Select(item => (string?)item["result"]), Is.EqualTo(new[] { "x0", "x1" }), response);
        }
        else
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.ClientLimitExceededError), response);
        }
    }

    [Test]
    public async Task JavaScript_result_budget_checks_the_encoded_size([Values(2, 8192)] int length, [Values] bool escaped, [Values] bool fits)
    {
        using Context context = await Context.Create();
        int limit = length + (escaped ? 4 : 2) - (fits ? 0 : 1);
        context.Blockchain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize = limit;
        string suffix = escaped ? " + '\\n'" : string.Empty;
        string tracer = $"{{ fault: function() {{}}, result: function() {{ return 'x'.repeat({length}){suffix}; }} }}";
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressB.ToString(), gas = "0x5208" }, "latest", new { tracer });
        JToken result = JToken.Parse(response);

        if (fits)
        {
            Assert.That((string?)result["result"], Is.EqualTo(new string('x', length) + (escaped ? "\n" : string.Empty)), response);
        }
        else
        {
            Assert.That((int?)result["error"]?["code"], Is.EqualTo(ErrorCodes.ClientLimitExceededError), response);
        }
    }

    [Test]
    public async Task Debug_traceCall_indexed_mux_charges_only_the_selected_call()
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        const int limit = 2 * NativeCallTracer.CallFrameRetainedBytes;
        context.Blockchain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize = limit;
        string result = new('x', limit - 2);
        string script = $"{{ fault: function() {{}}, result: function() {{ return '{result}'; }} }}";
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressB.ToString(), gas = "0x5208" }, block.Hash!.ToString(), new
            {
                tracer = "muxTracer",
                tracerConfig = new Dictionary<string, object> { [script] = new { }, ["callTracer"] = new { withLog = true } },
                txIndex = "0x1",
                streamMode = false
            });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)json["result"]?[script], Is.EqualTo(result), response);
            Assert.That(json["result"]?["callTracer"], Is.Not.Null, response);
        }
    }

    [Test]
    public async Task Debug_traceBlock_preserves_decode_diagnostic(
        [ValueSource(nameof(RawBlockDecodeCases))] (string Payload, string Diagnostic) input, [Values] bool streamMode,
        [Values("debug_traceBlock", "debug_traceTransactionInBlockByHash", "debug_traceTransactionInBlockByIndex")] string method)
    {
        using Context context = await Context.Create();
        object options = new { streamMode, tracer = "noopTracer" };
        object[] parameters = method switch
        {
            "debug_traceTransactionInBlockByHash" => [input.Payload, TestItem.KeccakA, options],
            "debug_traceTransactionInBlockByIndex" => [input.Payload, 0, options],
            _ => [input.Payload, options]
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);
        JToken json = JToken.Parse(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo($"could not decode block: {input.Diagnostic}"), response);
            Assert.That(json["result"], Is.Null, response);
        }
    }

    [Test]
    public async Task By_number_real_execution_returns_module_only_after_response_disposal(
        [Values("", NativeCallTracer.CallTracer)] string tracer, [Values] bool expires)
    {
        DeadlineExecution clock = new() { Expiry = "after" };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        Block block = await AddDeadlineCommitmentBlock(chain, large: false);
        clock.Target = block.Transactions[0].Nonce;
        clock.Enabled = true;
        chain.RpcConfig.EnabledModules = [ModuleType.Debug];
        IDebugRpcModule module = WithDeadlineClock(chain.DebugRpcModule, clock);
        IRpcModulePool<IDebugRpcModule> pool = Substitute.For<IRpcModulePool<IDebugRpcModule>>();
        pool.GetModule(false, Arg.Any<CancellationToken>()).Returns(module);
        chain.Container.Resolve<IRpcModuleProvider>().Register(pool);
        IJsonRpcService service = chain.Container.Resolve<IJsonRpcService>();
        JsonRpcRequest request = RpcTest.BuildJsonRequest(nameof(IDebugRpcModule.debug_traceBlockByNumber), block.Number,
            new { tracer, timeout = expires ? "1s" : "5s", streamMode = true });
        using JsonRpcResponse response = await service.SendRequestAsync(request, new JsonRpcContext(RpcEndpoint.Http));
        Assert.That(response.TryGetStreamableResult(out _), Is.True);
        await pool.Received(1).GetModule(false, Arg.Any<CancellationToken>());
        pool.DidNotReceive().ReturnModule(module);
        Assert.That(clock.Calls, Is.Zero, "execution must remain deferred while the module is rented");
        using RecyclableMemoryStream stream = RecyclableStream.GetStream("debug-rental");
        PipeWriter writer = new RewindableStreamPipeWriter(stream);
        try
        {
            await JsonRpcResponseWriter.WriteAsync(writer, response, EthereumJsonSerializer.JsonOptions, CancellationToken.None)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await writer.FlushAsync();
            pool.DidNotReceive().ReturnModule(module);
            JToken json = JToken.Parse(Encoding.UTF8.GetString(stream.ToArray()));
            if (expires)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput));
                    Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"));
                    Assert.That(json["result"], Is.Null);
                }
            }
            else
            {
                Assert.That(json["error"], Is.Null);
                JToken? result = json["result"];
                Assert.That(result, Is.TypeOf<JArray>());
                JArray traces = (JArray)result!;
                Assert.That(traces, Has.Count.EqualTo(block.Transactions.Length));
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(clock.Calls, Is.EqualTo(expires ? 1 : block.Transactions.Length));
                Assert.That(clock.Timers, Has.Count.EqualTo(expires ? 1 : block.Transactions.Length));
                Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
            }
            response.Dispose();
            pool.Received(1).ReturnModule(module);
            response.Dispose();
            pool.Received(1).ReturnModule(module);
        }
        finally { await writer.CompleteAsync(); }
    }

    [Test]
    public async Task By_number_deferred_execution_excludes_competing_production_rental([Values] bool expires)
    {
        DeadlineExecution clock = new() { Expiry = "after" };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        Block block = await AddDeadlineCommitmentBlock(chain, large: false);
        clock.Target = block.Transactions[0].Nonce;
        clock.Enabled = true;
        chain.RpcConfig.EnabledModules = [ModuleType.Debug];
        IRpcModuleFactory<IDebugRpcModule> productionFactory = chain.Container.Resolve<IRpcModuleFactory<IDebugRpcModule>>();
        List<(IDebugRpcModule Inner, IDebugRpcModule Clocked)> modules = [];
        IRpcModuleFactory<IDebugRpcModule> factory = Substitute.For<IRpcModuleFactory<IDebugRpcModule>>();
        factory.Create().Returns(_ =>
        {
            IDebugRpcModule inner = productionFactory.Create();
            IDebugRpcModule clocked = WithDeadlineClock(inner, clock);
            modules.Add((inner, clocked));
            return clocked;
        });
        BoundedModulePool<IDebugRpcModule> pool = new(factory, 1, 200_000, new RpcLimits(queuedLimit: 1));
        pool.Preload();
        Assert.That(modules, Has.Count.EqualTo(2), "one shared and one preloaded exclusive module");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(modules[0].Inner, Is.Not.SameAs(modules[1].Inner));
            Assert.That(modules[0].Clocked, Is.Not.SameAs(modules[1].Clocked));
        }
        chain.Container.Resolve<IRpcModuleProvider>().Register(pool);
        IJsonRpcService service = chain.Container.Resolve<IJsonRpcService>();
        JsonRpcRequest request = RpcTest.BuildJsonRequest(nameof(IDebugRpcModule.debug_traceBlockByNumber), block.Number,
            new { timeout = expires ? "1s" : "5s", streamMode = true });
        using JsonRpcResponse response = await service.SendRequestAsync(request, new JsonRpcContext(RpcEndpoint.Http));
        using CancellationTokenSource cancellation = new();
        cancellation.CancelAfter(120_000);
        using RecyclableMemoryStream stream = RecyclableStream.GetStream("debug-competing-rental");
        PipeWriter writer = new RewindableStreamPipeWriter(stream);
        TimeSpan wait = TimeSpan.FromSeconds(10);
        List<Task<IDebugRpcModule>> rentals = [];
        Task? writing = null;
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.TryGetStreamableResult(out _), Is.True);
                Assert.That(clock.Calls, Is.Zero, "execution must remain deferred while the module is rented");
            }
            Task<IDebugRpcModule> first = RentExclusive();
            await AssertQueued(first);
            writing = JsonRpcResponseWriter.WriteAsync(writer, response, EthereumJsonSerializer.JsonOptions, cancellation.Token).AsTask();
            await writing.WaitAsync(wait);
            await writer.FlushAsync(cancellation.Token).AsTask().WaitAsync(wait);
            await AssertQueued(first);
            JToken json = JToken.Parse(Encoding.UTF8.GetString(stream.ToArray()));
            if (expires)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput));
                    Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"));
                    Assert.That(json["result"], Is.Null);
                }
            }
            else
            {
                JToken? result = json["result"];
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(json["error"], Is.Null);
                    Assert.That(result, Is.TypeOf<JArray>());
                }
                JArray traces = (JArray)result!;
                Assert.That(traces, Has.Count.EqualTo(block.Transactions.Length));
                for (int i = 0; i < traces.Count; i++)
                    Assert.That((string?)traces[i]["txHash"], Is.EqualTo(block.Transactions[i].Hash!.ToString()));
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(clock.Calls, Is.EqualTo(expires ? 1 : block.Transactions.Length));
                Assert.That(clock.Timers, Has.Count.EqualTo(expires ? 1 : block.Transactions.Length));
                Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
            }
            response.Dispose();
            IDebugRpcModule firstModule = await first.WaitAsync(wait);
            Assert.That(firstModule, Is.SameAs(modules[1].Clocked));
            response.Dispose();
            Task<IDebugRpcModule> second = RentExclusive();
            await AssertQueued(second);
            await ReturnRental(first);
            IDebugRpcModule secondModule = await second.WaitAsync(wait);
            Assert.That(secondModule, Is.SameAs(firstModule));
            await ReturnRental(second);
        }
        finally
        {
            try
            {
                cancellation.Cancel();
                if (writing is { IsCompleted: false }) await writing.WaitAsync(wait);
            }
            finally
            {
                try { response.Dispose(); }
                finally
                {
                    try
                    {
                        List<Exception> cleanupFailures = [];
                        foreach (Task<IDebugRpcModule> rental in rentals.ToArray())
                        {
                            try { await ReturnRental(rental); }
                            catch (Exception exception) { cleanupFailures.Add(exception); }
                        }
                        Assert.That(cleanupFailures, Is.Empty);
                    }
                    finally { await writer.CompleteAsync().AsTask().WaitAsync(wait); }
                }
            }
        }

        Task<IDebugRpcModule> RentExclusive()
        {
            Task<IDebugRpcModule> rental = pool.GetModule(false);
            rentals.Add(rental);
            return rental;
        }

        async Task AssertQueued(Task<IDebugRpcModule> rental)
        {
            Assert.That(rental.IsCompleted, Is.False);
            // Saturating the private queue proves admission to the production slow path.
            Task<IDebugRpcModule> overflow = RentExclusive();
            await Assert.ThrowsAsync<LimitExceededException>(() => overflow.WaitAsync(wait));
            rentals.Remove(overflow);
        }

        async Task ReturnRental(Task<IDebugRpcModule> rental)
        {
            IDebugRpcModule module = await rental.WaitAsync(wait);
            rentals.Remove(rental);
            pool.ReturnModule(module);
        }
    }

    [Test]
    public Task ByNumber_execution_deadline_preserves_buffered_native_compatibility(
        [Values("callTracer", "prestateTracer", "4byteTracer", "noopTracer", "")] string tracer,
        [Values("0s", "-1s", "1s")] string timeout, [Values] bool filtered, [Values] bool streamMode) =>
        AssertNamedNativeDeadline(nameof(IDebugRpcModule.debug_traceBlockByNumber), tracer, timeout, filtered, streamMode);

    private static async Task AssertNamedNativeDeadline(string method, string tracer, string timeout, bool filtered, bool streamMode, bool deliver = true)
    {
        DeadlineExecution clock = new() { DeliverOnlyAtTarget = !deliver, Target = ulong.MaxValue };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        Assert.That(block.Transactions, Has.Length.EqualTo(3));
        clock.Enabled = true;
        Dictionary<string, object> options = new() { ["timeout"] = timeout, ["streamMode"] = streamMode };
        if (tracer.Length != 0) options["tracer"] = tracer;
        if (filtered) options["txHash"] = block.Transactions[2].Hash!;
        object selector = method == nameof(IDebugRpcModule.debug_traceBlockByNumber) ? block.Number : block.Hash!;
        string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock), method, selector, options);
        JToken json = JToken.Parse(response);
        if (timeout == "1s" || !deliver)
        {
            JToken? result = json["result"];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That(result, Is.TypeOf<JArray>(), response);
            }
            Assert.That((JArray)result!, Has.Count.EqualTo(filtered ? 1 : block.Transactions.Length));
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"), response);
                Assert.That(json["result"], Is.Null, response);
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Timers, Is.Not.Empty);
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    [Test]
    public async Task Specified_block_empty_tracer_uses_default_opcode_logger(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method, [Values] bool streamMode)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        object selector = method == nameof(IDebugRpcModule.debug_traceBlockByNumber) ? block.Number : block.Hash!;
        JToken baseline = JToken.Parse(await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector, new { streamMode }));
        Assert.That(baseline["error"], Is.Null, baseline.ToString());
        JArray traces = (JArray)baseline["result"]!;
        Assert.That(traces, Has.Count.EqualTo(block.Transactions.Length));
        foreach (JToken entry in traces) Assert.That((JArray)entry["result"]!["structLogs"]!, Is.Not.Empty);
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector, new { tracer = "", streamMode });
        Assert.That(JToken.DeepEquals(JToken.Parse(response), baseline), Is.True, response);
    }

    [Test]
    [NonParallelizable]
    public Task Specified_block_registered_native_tracers_enforce_reached_timeout(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values(NativeNoopTracer.NoopTracer, NativeKeccakPreimageTracer.KeccakPreimageTracer, "registered", Native4ByteTracer.FourByteTracer,
            NativeCallTracer.CallTracer, NativePrestateTracer.PrestateTracer, NativeStateGasTracer.StateGasTracer)] string tracer,
        [Values("before", "after")] string expiry) => AssertNamedBlockDeadline(tracer, expiry, streamMode: false, method: method);

    [Test]
    public Task Specified_block_streamed_tracers_enforce_reached_timeout(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values("", NativeCallTracer.CallTracer, NativeNoopTracer.NoopTracer, Native4ByteTracer.FourByteTracer)] string tracer,
        [Values("before", "after")] string expiry) => AssertNamedBlockDeadline(tracer, expiry, streamMode: true, method: method);

    [Test]
    public Task Specified_block_mux_tracers_enforce_reached_timeout(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values("mux-native", "mux-js-constructor-error")] string tracer,
        [Values("before", "after")] string expiry) => AssertNamedBlockDeadline(tracer, expiry, streamMode: false, method: method);

    [Test]
    public Task Specified_block_streamed_timeout_respects_response_commitment(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values("", NativeCallTracer.CallTracer)] string tracer,
        [Values("staged", "committed", "buffered")] string transport) => AssertStreamedTimeoutCommitment(method, tracer, transport);

    [Test]
    public Task Specified_block_nonpositive_noop_timeout_requires_watcher_delivery(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values("0s", "-1s")] string timeout, [Values] bool filtered, [Values] bool streamMode, [Values] bool deliver) =>
        AssertNamedNativeDeadline(method, NativeNoopTracer.NoopTracer, timeout, filtered, streamMode, deliver);

    [Test]
    public async Task Raw_native_deadlines_do_not_inherit_named_block_policy(
        [Values("debug_traceBlock", "debug_traceBadBlock")] string method,
        [Values(NativeNoopTracer.NoopTracer, NativeKeccakPreimageTracer.KeccakPreimageTracer, NativeStateGasTracer.StateGasTracer,
            NativeCallTracer.CallTracer, NativePrestateTracer.PrestateTracer, Native4ByteTracer.FourByteTracer)] string tracer,
        [Values("0s", "-1s")] string timeout, [Values] bool streamMode)
    {
        DeadlineExecution clock = new() { Expiry = "before" };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        Block block = await chain.AddBlock(CreateTraceBlockTransactions(chain));
        chain.Container.Resolve<IBadBlockStore>().Insert(block);
        clock.Enabled = true;
        clock.Target = block.Transactions[0].Nonce;
        object selector = method == nameof(IDebugRpcModule.debug_traceBlock) ? Rlp.Encode(block).ToHexString(true) : block.Hash!;
        string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock), method, selector,
            new { tracer, timeout, streamMode });
        JToken json = JToken.Parse(response);
        // Raw buffered tracing already enforces deadlines for the original allowlist.
        if (method == nameof(IDebugRpcModule.debug_traceBlock) && !streamMode
            && tracer is NativeCallTracer.CallTracer or NativePrestateTracer.PrestateTracer or Native4ByteTracer.FourByteTracer)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["result"], Is.Null, response);
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"), response);
                Assert.That(clock.Timers, Has.Count.EqualTo(1));
                Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
            }
            return;
        }
        Assert.That(json["result"], Is.TypeOf<JArray>(), response);
        JArray traces = (JArray)json["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That(traces, Has.Count.EqualTo(block.Transactions.Length));
            Assert.That(clock.Calls, Is.EqualTo(block.Transactions.Length));
            Assert.That(clock.Timers, Is.Empty, "raw and bad-block routes do not opt into named-block execution budgets");
        }
        for (int i = 0; i < traces.Count; i++)
            using (Assert.EnterMultipleScope())
            {
                Assert.That((string?)traces[i]["txHash"], Is.EqualTo(block.Transactions[i].Hash!.ToString()));
                if (tracer == NativeNoopTracer.NoopTracer) Assert.That(JToken.DeepEquals(traces[i]["result"], new JObject()), Is.True);
            }
    }

    [Test]
    [NonParallelizable]
    public Task ByNumber_streamed_registered_native_tracers_enforce_reached_timeout(
        [Values(NativeNoopTracer.NoopTracer, NativeKeccakPreimageTracer.KeccakPreimageTracer, "registered", Native4ByteTracer.FourByteTracer)] string tracer,
        [Values("before", "after")] string expiry) => AssertNamedBlockDeadline(tracer, expiry, streamMode: true);

    [Test]
    public async Task ByNumber_streamed_tracers_enforce_reached_timeout(
        [Values("", NativeCallTracer.CallTracer, NativeNoopTracer.NoopTracer, Native4ByteTracer.FourByteTracer)] string tracer,
        [Values("before", "after")] string expiry)
    {
        foreach (string method in new[] { nameof(IDebugRpcModule.debug_traceBlockByNumber), nameof(IDebugRpcModule.debug_traceBlockByHash) })
            await AssertNamedBlockDeadline(tracer, expiry, streamMode: true, method: method);
    }

    [Test]
    public Task ByNumber_mux_tracers_enforce_reached_timeout(
        [Values("mux-native", "mux-js-constructor-error")] string tracer,
        [Values("before", "after")] string expiry) => AssertNamedBlockDeadline(tracer, expiry, streamMode: false);

    private static async Task AssertNamedBlockDeadline(string tracer, string expiry, bool streamMode,
        string method = nameof(IDebugRpcModule.debug_traceBlockByNumber))
    {
        if (tracer == "registered")
        {
            tracer = $"native-deadline-{Guid.NewGuid():N}";
            GethLikeNativeTracerFactory.RegisterTracer(tracer, static (options, _, transaction, _) => new NativeNoopTracer(transaction, options));
        }
        DeadlineExecution clock = new() { Expiry = expiry };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        Assert.That(block.Transactions, Has.Length.EqualTo(3));
        clock.Enabled = true;
        clock.Target = block.Transactions[expiry == "before" ? 1 : 0].Nonce;
        Dictionary<string, object> options = new() { ["tracer"] = tracer, ["timeout"] = "1s", ["streamMode"] = streamMode };
        if (tracer.StartsWith("mux-", StringComparison.Ordinal))
        {
            options["tracer"] = "muxTracer";
            Dictionary<string, object> children = new() { [NativeNoopTracer.NoopTracer] = new { } };
            children.Add(tracer == "mux-native" ? NativeCallTracer.CallTracer
                : "{fault:function(){},setup:function(){throw Error('ordinary setup failure');},result:function(){return {};}}", new { });
            options["tracerConfig"] = children;
        }
        object selector = method == nameof(IDebugRpcModule.debug_traceBlockByNumber) ? block.Number : block.Hash!;
        string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock), method, selector, options);
        JToken json = JToken.Parse(response);
        bool setupFailure = tracer == "mux-js-constructor-error";
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo(setupFailure ? "Error: ordinary setup failure" : "execution timeout"), response);
            Assert.That(json["result"], Is.Null, response);
            Assert.That(clock.Timers, Has.Count.EqualTo(!setupFailure && expiry == "before" ? 2 : 1));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    [Test]
    public async Task ByNumber_streamed_timeout_respects_response_commitment(
        [Values("", NativeCallTracer.CallTracer)] string tracer,
        [Values("staged", "committed", "buffered")] string transport)
    {
        foreach (string method in new[] { nameof(IDebugRpcModule.debug_traceBlockByNumber), nameof(IDebugRpcModule.debug_traceBlockByHash) })
            await AssertStreamedTimeoutCommitment(method, tracer, transport);
    }

    private static async Task AssertStreamedTimeoutCommitment(string method, string tracer, string transport)
    {
        DeadlineExecution clock = new() { Expiry = "before" };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        Block block = await AddDeadlineCommitmentBlock(chain, transport != "staged");
        clock.Enabled = true;
        clock.Target = block.Transactions[1].Nonce;
        object selector = method == nameof(IDebugRpcModule.debug_traceBlockByNumber) ? block.Number : block.Hash!;
        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 0));
        using RecyclableMemoryStream stream = RecyclableStream.GetStream("debug-timeout");
        PipeWriter writer = transport == "buffered" ? new RewindableStreamPipeWriter(stream) : pipe.Writer;
        try
        {
            Task Write() => RpcTest.TestStreamedRequest(WithDeadlineClock(chain.DebugRpcModule, clock), writer,
                method, selector, new { tracer, timeout = "1s", streamMode = true });
            if (transport == "committed") await Assert.ThrowsAsync<RpcErrorException>(Write);
            else await Write();
            byte[] bytes;
            if (transport == "buffered") bytes = stream.ToArray();
            else
            {
                Assert.That(pipe.Reader.TryRead(out ReadResult read), Is.True,
                    $"response bytes must have reached the transport pipe; unflushed={writer.UnflushedBytes}, executed={clock.Calls}");
                bytes = read.Buffer.ToArray();
                pipe.Reader.AdvanceTo(read.Buffer.End);
            }
            string response = Encoding.UTF8.GetString(bytes);
            if (transport == "committed")
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(bytes.Length, Is.GreaterThan(16 * 1024), "the error must occur after the staging threshold");
                    Assert.That(response, Does.StartWith("{\"jsonrpc\":\"2.0\",\"result\":["));
                    Assert.That(response, Does.Not.Contain("\"errorCode\""), "a timeout must not become a successful array sentinel");
                }
                Assert.Throws<Newtonsoft.Json.JsonReaderException>(() => JToken.Parse(response),
                    "an aborted stream must not be completed as a successful partial result");
            }
            else
            {
                JToken json = JToken.Parse(response);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                    Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"), response);
                    Assert.That(json["result"], Is.Null, response);
                    Assert.That((int?)json["id"], Is.EqualTo(67), response);
                }
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(clock.Timers, Has.Count.EqualTo(2));
                Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
            }
        }
        finally
        {
            await writer.CompleteAsync();
            if (transport == "buffered") await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    [Test]
    public Task Specified_block_streamed_backpressure_preserves_execution_deadline_scope(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values("", NativeCallTracer.CallTracer)] string tracer, [Values] bool cancelExternal) =>
        AssertNamedBlockBackpressure(method, tracer, cancelExternal);

    private static async Task AssertNamedBlockBackpressure(string method, string tracer, bool cancelExternal)
    {
        DeadlineExecution clock = new();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        Block block = await AddDeadlineCommitmentBlock(chain, large: true);
        clock.Enabled = true;
        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        DeadlineBackpressureWriter writer = new(pipe.Writer, () => clock.Advance(block.Transactions[0].Nonce));
        object selector = method == nameof(IDebugRpcModule.debug_traceBlockByNumber) ? block.Number : block.Hash!;
        using CancellationTokenSource external = new();
        JsonRpcResponseWriterStreamingIdTests.RecordingObserver observer = new();
        Task writing = Task.Run(() => RpcTest.TestStreamedRequest(WithDeadlineClock(chain.DebugRpcModule, clock), writer,
            external.Token, observer, method, selector,
            new { tracer, timeout = "1s", streamMode = true }));
        Task? reading = null;
        Exception? failure = null;
        async Task CleanUp(Func<Task> action)
        {
            try { await action(); }
            catch (Exception exception)
            {
                if (failure is null) failure = exception;
                else if (!ReferenceEquals(failure, exception)) failure.Data["BackpressureCleanupFailure"] = exception;
            }
        }
        try
        {
            await writer.Pending.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(clock.Timers, Has.Count.EqualTo(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(clock.Timers[0].Disposed, Is.EqualTo(tracer == NativeCallTracer.CallTracer),
                    "native emission follows materialization; opcode emission is still executing");
                Assert.That(writing.IsCompleted, Is.False, "an unread transport must apply backpressure");
            }
            if (cancelExternal)
            {
                external.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(() => writing.WaitAsync(TimeSpan.FromSeconds(10)));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(external.IsCancellationRequested, Is.True);
                    Assert.That(observer.Succeeded, Is.False);
                    Assert.That(clock.Timers, Has.Count.EqualTo(1));
                    Assert.That(clock.Timers[0].Disposed, Is.True);
                }
            }
            else
            {
                clock.Advance(block.Transactions[0].Nonce);
                Assert.That(writing.IsCompleted, Is.False, "output waiting must not become an execution timeout");
                ArrayBufferWriter<byte> received = new();
                reading = Task.Run(async () =>
                {
                    while (true)
                    {
                        ReadResult read = await pipe.Reader.ReadAsync();
                        foreach (ReadOnlyMemory<byte> segment in read.Buffer) received.Write(segment.Span);
                        pipe.Reader.AdvanceTo(read.Buffer.End);
                        if (read.IsCompleted) break;
                    }
                });
                await writing.WaitAsync(TimeSpan.FromSeconds(10));
                await writer.CompleteAsync();
                await reading.WaitAsync(TimeSpan.FromSeconds(10));
                JToken json = JToken.Parse(Encoding.UTF8.GetString(received.WrittenSpan));
                Assert.That(json["error"], Is.Null);
                JToken? result = json["result"];
                Assert.That(result, Is.TypeOf<JArray>());
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((JArray)result!, Has.Count.EqualTo(2));
                    Assert.That(clock.Timers, Has.Count.EqualTo(2));
                    Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
                    Assert.That(observer.Succeeded, Is.True);
                }
            }
        }
        catch (Exception exception) { failure = exception; }
        finally
        {
            pipe.Writer.CancelPendingFlush();
            await CleanUp(() => pipe.Reader.CompleteAsync().AsTask());
            await CleanUp(async () =>
            {
                try { await writing.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (RpcErrorException exception) { TestContext.Out.WriteLine($"Observed owned stream expiry during cleanup: {exception.Message}"); }
                catch (OperationCanceledException exception) when (external.IsCancellationRequested)
                { TestContext.Out.WriteLine($"Observed external stream cancellation during cleanup: {exception.Message}"); }
            });
            await CleanUp(() => writer.CompleteAsync().AsTask());
            if (reading is not null) await CleanUp(() => reading.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Test]
    public Task Streaming_deadline_selection_preserves_execution_and_owner_lifetime(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values("full", "selected", "unmatched", "empty")] string selection,
        [Values("reset", "before", "after", "external")] string expiry) => AssertStreamingDeadlineSelection(method, selection, expiry);

    [Test]
    public Task Streaming_js_nonpositive_timeout_does_not_start_without_a_selected_transaction(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values("empty", "unmatched")] string selection) =>
        AssertStreamingDeadlineSelection(method, selection, "reset", immediateJavaScript: true);

    private static async Task AssertStreamingDeadlineSelection(string method, string selection, string expiry, bool immediateJavaScript = false)
    {
        DeadlineExecution clock = new();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = true, EnableInlineJsTracers = immediateJavaScript })
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        Block block = selection == "empty" ? await chain.AddBlock() : await chain.AddBlock(CreateDeadlineTransactions(nonce));
        Assert.That(block.Transactions, Has.Length.EqualTo(selection == "empty" ? 0 : 3));
        using CancellationTokenSource external = new();
        clock.Enabled = true;
        clock.Target = nonce + (selection == "selected" ? 2UL : 1UL);
        clock.Prefix = selection == "selected";
        clock.Expiry = expiry;
        clock.Cancel = external.Cancel;
        GethTraceOptions options = new()
        {
            StreamMode = true,
            Timeout = immediateJavaScript ? TimeSpan.Zero : TimeSpan.FromSeconds(1),
            DeadlineClock = clock,
            TxHash = selection == "selected" ? block.Transactions[2].Hash : selection == "unmatched" ? TestItem.KeccakH : null
        };
        if (immediateJavaScript) options = options with { Tracer = "{fault:function(){},result:function(){return {};}}" };
        using ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>> response = method == nameof(IDebugRpcModule.debug_traceBlockByHash)
            ? chain.DebugRpcModule.debug_traceBlockByHash(block.Hash!, options)
            : chain.DebugRpcModule.debug_traceBlockByNumber(new BlockParameter(block.Number), options);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success));
        IReadOnlyCollection<GethLikeTxTrace> traces = response.Data;
        if (immediateJavaScript)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(traces, Is.TypeOf<GethLikeTxTraceStreamingResult>(), "JavaScript retains master's buffered fallback wrapper");
                Assert.That(traces, Is.Empty);
                Assert.That(clock.Calls, Is.EqualTo(selection == "empty" ? 0 : 3));
                Assert.That(clock.Timers, Is.Empty);
            }
            return;
        }
        Assert.That(traces, Is.InstanceOf<IStreamableResult>());
        using RecyclableMemoryStream output = RecyclableStream.GetStream("deadline-route");
        RewindableStreamPipeWriter writer = new(output);
        bool cancelled = expiry == "external" && selection != "empty";
        bool expired = expiry is "before" or "after" && selection is "full" or "selected";
        try
        {
            async Task Write() => await ((IStreamableResult)traces).WriteToAsync(writer, external.Token);
            if (cancelled)
            {
                await Assert.CatchAsync<OperationCanceledException>(Write);
                Assert.That(external.IsCancellationRequested, Is.True);
            }
            else if (expired)
            {
                RpcErrorException? failure = await Assert.ThrowsAsync<RpcErrorException>(Write);
                Assert.That(failure, Is.Not.Null);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(failure!.Code, Is.EqualTo(ErrorCodes.InvalidInput));
                    Assert.That(failure.Message, Is.EqualTo("execution timeout"));
                }
            }
            else
            {
                await Write();
                using JsonDocument document = JsonDocument.Parse(output.ToArray());
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(document.RootElement.ValueKind, Is.EqualTo(JsonValueKind.Array));
                    Assert.That(document.RootElement.GetArrayLength(), Is.EqualTo(selection == "full" ? 3 : selection == "selected" ? 1 : 0));
                }
            }
        }
        finally { await writer.CompleteAsync(); }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Calls, Is.EqualTo(selection == "empty" ? 0 : (cancelled || expired) && selection != "selected" ? 2 : 3));
            Assert.That(clock.Timers, Has.Count.EqualTo(selection is "unmatched" or "empty" ? 0 : selection == "selected" ? 1 : cancelled || expired ? 2 : 3));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    private sealed class DeadlineBackpressureWriter(PipeWriter writer, Action flushInvocation) : PipeWriter
    {
        internal TaskCompletionSource Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Advance(int bytes) => writer.Advance(bytes);
        public override Memory<byte> GetMemory(int sizeHint = 0) => writer.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => writer.GetSpan(sizeHint);
        public override void CancelPendingFlush() => writer.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => writer.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => writer.CompleteAsync(exception);
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            flushInvocation();
            ValueTask<FlushResult> flush = writer.FlushAsync(cancellationToken);
            if (!flush.IsCompleted) Pending.TrySetResult();
            return flush;
        }
    }

    private static async Task<Block> AddDeadlineCommitmentBlock(TestRpcBlockchain chain, bool large)
    {
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        byte[] code = large ? new byte[24_001] : [0];
        for (int i = 0; i < code.Length - 1; i += 3)
        {
            code[i] = (byte)Instruction.PUSH1;
            code[i + 2] = (byte)Instruction.POP;
        }
        Block block = await chain.AddBlock(
            Build.A.Transaction.WithCode(code).WithNonce(nonce).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
            Build.A.Transaction.WithCode([0]).WithNonce(nonce + 1).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject);
        Assert.That(block.Transactions, Has.Length.EqualTo(2));
        return block;
    }

    [Test]
    public async Task JavaScript_setup_consumes_the_positive_timeout()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        DeadlineExecution clock = new();
        Action advance = () =>
        {
            clock.Advance(0);
            clock.Advance(0);
        };
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(advance){globalThis.advanceForTest=advance;}}"))
            installer.InvokeMethod("install", advance);

        Assert.Throws<GethTraceDeadlineException>(() =>
        {
            using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock,
                "{fault:function(){},setup:function(){advanceForTest();},result:function(){return {};}}", timeoutSeconds: 1);
        });
    }

    [Test]
    public async Task TraceChain_JS_setup_does_not_arm_the_shared_deadline()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        DeadlineExecution clock = new();
        using GethTraceDeadline deadline = new(clock: clock);
        GethTraceDeadlineScope scope = new() { Current = deadline, DeferStartUntilSetupCompletes = true };
        Action advance = () =>
        {
            clock.Advance(0);
            clock.Advance(0);
        };
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(advance){globalThis.advanceForTest=advance;}}"))
            installer.InvokeMethod("install", advance);

        using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock,
            "{fault:function(){},setup:function(){advanceForTest();},result:function(){return {};}}", scope: scope);
        Assert.That(clock.Timers, Is.Empty);
        deadline.Start(TimeSpan.FromSeconds(1));
        clock.Advance(0);
        clock.Advance(0);
        Assert.Throws<GethTraceDeadlineException>(() => tracer.BuildResult().Dispose());
    }

    [Test]
    public async Task JavaScript_immediate_deadline_does_not_reclassify_setup_failure(
        [Values] bool interrupt, [Values(0, -1)] int timeout)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        DeadlineExecution clock = new();
        bool reached = false;
        int timersDuringSetup = -1;
        InvalidOperationException hostFailure = new("host failure");
        Action fail = () =>
        {
            reached = true;
            timersDuringSetup = clock.Timers.Count;
            if (interrupt) engine.Interrupt();
            else throw hostFailure;
        };
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(action){globalThis.failForTest=action;}}"))
            installer.InvokeMethod("install", fail);
        Exception failure = Assert.Catch(() =>
        {
            using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock,
                "{fault:function(){},setup:function(){failForTest();},result:function(){return {};}}", timeoutSeconds: timeout);
        })!;
        Assert.That(failure, Is.Not.Null);
        Exception origin = failure;
        while (origin.InnerException is { } inner) origin = inner;
        engine.Dispose();
        clock.Advance(0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reached, Is.True);
            Assert.That(timersDuringSetup, Is.EqualTo(1));
            Assert.That(JavaScriptTraceFailure.IsRecoverable(failure), Is.False);
            Assert.That(failure, Is.Not.TypeOf<GethTraceDeadlineException>());
            Assert.That(failure.Message, Does.Not.Contain("execution timeout"));
            if (interrupt) Assert.That(failure, Is.TypeOf<ScriptInterruptedException>());
            else Assert.That(origin, Is.SameAs(hostFailure));
            Assert.That(clock.Timers, Has.Count.EqualTo(1));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
            Assert.That(Engine.CurrentEngine, Is.Null);
        }
    }

    [Test]
    public async Task JavaScript_nonpositive_deadline_starts_after_successful_setup_and_requires_watcher_delivery(
        [Values(0, -1)] int timeout, [Values] bool deliver)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        DeadlineExecution clock = new();
        bool setupReached = false;
        bool resultReached = false;
        int timersDuringSetup = -1;
        Action setup = () =>
        {
            setupReached = true;
            timersDuringSetup = clock.Timers.Count;
        };
        Action resultCallback = () => resultReached = true;
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer(
            "{install:function(setup,result){globalThis.setupForTest=setup;globalThis.resultForTest=result;}}"))
            installer.InvokeMethod("install", setup, resultCallback);
        using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock,
            "{fault:function(){},setup:function(){setupForTest();},result:function(){resultForTest();return 7;}}", timeoutSeconds: timeout);
        Assert.That(clock.Timers, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(setupReached, Is.True);
            Assert.That(timersDuringSetup, Is.EqualTo(1));
            Assert.That(clock.Timers[0].Disposed, Is.False);
        }
        if (deliver)
        {
            clock.Timers[0].Fire();
            Assert.Throws<GethTraceDeadlineException>(() => { using GethLikeTxTrace result = tracer.BuildResult(); });
        }
        else
        {
            using GethLikeTxTrace result = tracer.BuildResult();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TraceError, Is.Null);
                Assert.That(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions), Is.EqualTo("7"));
            }
        }
        tracer.Dispose();
        engine.Dispose();
        Assert.That(clock.Timers, Has.Count.EqualTo(1));
        Assert.DoesNotThrow(clock.Timers[0].Fire);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resultReached, Is.EqualTo(!deliver));
            Assert.That(clock.Timers[0].Disposed, Is.True);
            Assert.That(Engine.CurrentEngine, Is.Null);
        }
    }

    [Test]
    public void Recovered_setup_failure_does_not_expire_the_block_trace()
    {
        DeadlineExecution clock = new();
        GethTraceDeadlineScope scope = new();
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(_ =>
        {
            scope.Current!.Start(TimeSpan.FromSeconds(1));
            scope.HasRecoverableSetupFailure = true;
            clock.Advance(0);
            clock.Advance(0);
            Assert.That(scope.Current.Expired, Is.True);
            return NullTxTracer.Instance;
        });
        using GethLikeBlockDeadlineTracer tracer = new(inner, new GethTraceOptions { DeadlineClock = clock }, CancellationToken.None, scope);
        tracer.StartNewBlockTrace(Build.A.Block.TestObject);

        using ITxTracer transaction = tracer.StartNewTxTrace(Build.A.Transaction.TestObject);
        tracer.EndTxTrace();

        inner.Received(1).EndTxTrace();
    }

    [Test]
    public async Task Scoped_javascript_block_tracer_skips_prefix_engines_and_preserves_selected_index(
        [Values(0, 2)] int selectedAt, [Values] bool recover)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        Assert.That(block.Transactions, Has.Length.EqualTo(3));
        DeadlineExecution clock = new();
        GethTraceDeadlineScope scope = new();
        Hash256 target = block.Transactions[selectedAt].Hash!;
        GethTraceOptions options = new()
        {
            Tracer = "{fault:function(){},result:function(ctx){return {txIndex:ctx.txIndex};}}",
            EnforceExecutionDeadline = true,
            CaptureJavaScriptErrors = recover,
            DeadlineScope = scope,
            DeadlineClock = clock,
            Timeout = TimeSpan.Zero
        };
        IBlockTracer<GethLikeTxTrace> inner = GethStyleTracer.CreateOptionsTracer(block.Header, options,
            chain.MainWorldState, new TestSpecProvider(Prague.Instance));
        using GethLikeBlockDeadlineTracer tracer = new(inner, options with { TxHash = target }, CancellationToken.None, scope);
        tracer.StartNewBlockTrace(block);
        for (int i = 0; i <= selectedAt; i++)
        {
            using ITxTracer transaction = tracer.StartNewTxTrace(block.Transactions[i]);
            Assert.That(transaction, Is.TypeOf<CancellationTxTracer>());
            ITxTracer child = ((CancellationTxTracer)transaction).InnerTracer;
            using (Assert.EnterMultipleScope())
            {
                if (i < selectedAt)
                {
                    Assert.That(child, Is.SameAs(NullTxTracer.Instance), "prefix replay must never enter the JS transaction engine or its callbacks");
                    Assert.That(Engine.CurrentEngine, Is.Null);
                    Assert.That(scope.Current, Is.Null);
                    Assert.That(clock.Timers, Is.Empty);
                }
                else
                {
                    Assert.That(child, Is.TypeOf<GethLikeJavaScriptTxTracer>());
                    Assert.That(scope.Current, Is.Not.Null);
                    Assert.That(clock.Timers, Has.Count.EqualTo(1));
                }
            }
            tracer.EndTxTrace();
        }
        tracer.EndBlockTrace();
        IReadOnlyCollection<GethLikeTxTrace> traces = tracer.BuildResult();
        try
        {
            List<GethLikeTxTrace> selected = [];
            foreach (GethLikeTxTrace trace in traces)
                if (trace.TxHash == target) selected.Add(trace);
            using (Assert.EnterMultipleScope())
                Assert.That(selected, Has.Count.EqualTo(1));
            Assert.That((int?)JToken.Parse(JsonSerializer.Serialize(selected[0], EthereumJsonSerializer.JsonOptions))["txIndex"], Is.EqualTo(selectedAt));
            foreach (GethLikeTxTrace trace in traces)
                if (trace.TxHash != target)
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(trace.CustomTracerResult, Is.Null, "an internal alignment entry is not an executed JS result");
                        Assert.That(trace.TraceError, Is.Null);
                    }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(clock.Timers, Has.Count.EqualTo(1));
                Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
                Assert.That(scope.Current, Is.Null);
                Assert.That(Engine.CurrentEngine, Is.Null);
            }
        }
        finally
        {
            foreach (GethLikeTxTrace trace in traces) trace.Dispose();
        }
    }

    [Test]
    public async Task Specified_javascript_prefix_borrows_no_deadline_while_selected_and_direct_owners_expire(
        [Values("prefix", "selected", "direct")] string ownership,
        [Values(0, -1)] int timeout, [Values] bool deliver, [Values("step", "result")] string callback)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        DeadlineExecution clock = new();
        using GethTraceDeadline owner = new(clock: clock);
        using Engine engine = new(Prague.Instance);
        Action expire = () => { if (deliver) clock.Advance(0); };
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(action){globalThis.expirePrefixTest=action;}}"))
            installer.InvokeMethod("install", expire);
        GethTraceDeadlineScope? scope = ownership == "direct" ? null : new() { Current = ownership == "selected" ? owner : null };
        using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock,
            "{fault:function(){},step:function(){" + (callback == "step" ? "expirePrefixTest();" : "")
                + "},result:function(){" + (callback == "result" ? "expirePrefixTest();" : "") + "return 7;}}", scope, timeout);
        Assert.That(clock.Timers, ownership == "prefix" ? Is.Empty : Has.Count.EqualTo(1));
        if (ownership == "selected") owner.Start(TimeSpan.FromSeconds(timeout));
        void Trace()
        {
            if (callback == "step") tracer.SetOperationStack(default);
            using GethLikeTxTrace result = tracer.BuildResult();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TraceError, Is.Null);
                Assert.That(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions), Is.EqualTo("7"));
            }
        }
        if (deliver && ownership != "prefix") Assert.Throws<GethTraceDeadlineException>(Trace);
        else Assert.DoesNotThrow(Trace);
        tracer.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Timers, ownership == "prefix" ? Is.Empty : Has.Count.EqualTo(1));
            Assert.That(owner.Expired, Is.EqualTo(deliver && ownership == "selected"));
            if (ownership != "prefix") Assert.That(clock.Timers[0].Disposed, Is.EqualTo(ownership == "direct"));
            if (scope is not null) Assert.That(scope.Current, Is.SameAs(ownership == "selected" ? owner : null));
        }
        owner.Dispose();
        Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
    }

    [Test]
    public async Task ByNumber_filtered_javascript_prefix_never_owns_execution_deadline(
        [Values("blockOverrides", "noBaseFee", "stateOverrides")] string replay,
        [Values("0s", "-1s")] string timeout, [Values("prefix", "selected", "none")] string delivery)
    {
        DeadlineExecution clock = new() { DeliverOnlyAtTarget = delivery != "prefix" };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        Assert.That(block.Transactions, Has.Length.EqualTo(3));
        clock.Target = delivery == "none" ? ulong.MaxValue : block.Transactions[2].Nonce;
        clock.Enabled = true;
        const string script = "{fault:function(){},result:function(){return {ok:true};}}";
        Dictionary<string, object> options = new()
        {
            ["tracer"] = "muxTracer",
            ["tracerConfig"] = new Dictionary<string, object> { [script] = new { }, ["callTracer"] = new { withLog = true } },
            ["txHash"] = block.Transactions[2].Hash!,
            ["timeout"] = timeout,
            ["streamMode"] = false
        };
        if (replay != "noBaseFee") options[replay] = new { };
        string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock, noBaseFee: replay == "noBaseFee"),
            "debug_traceBlockByNumber", block.Number, options);
        JToken json = JToken.Parse(response);
        if (delivery == "none") Assert.That(json["result"], Is.TypeOf<JArray>(), response);
        using (Assert.EnterMultipleScope())
        {
            if (delivery == "none")
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That((JArray)json["result"]!, Has.Count.EqualTo(1), response);
                Assert.That((string?)json["result"]?[0]?["txHash"], Is.EqualTo(block.Transactions[2].Hash!.ToString()), response);
                Assert.That((bool?)json["result"]?[0]?["result"]?[script]?["ok"], Is.True, response);
            }
            else
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"), response);
                Assert.That(json["result"], Is.Null, response);
            }
            Assert.That(clock.Calls, Is.EqualTo(3), "both prefixes execute before the selected owner's watcher can expire");
            Assert.That(clock.Timers, Has.Count.EqualTo(1), "only the selected transaction may arm an execution deadline");
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    [Test]
    public async Task Specified_javascript_scoped_deadline_propagates_actual_external_cancellation(
        [Values("step", "result")] string callback, [Values] bool hasOwner)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using CancellationTokenSource external = new();
        DeadlineExecution clock = new();
        using GethTraceDeadline owner = new(external.Token, clock);
        using Engine engine = new(Prague.Instance);
        bool continued = false;
        Action cancel = () => external.Cancel();
        Action afterCancellation = () => continued = true;
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer(
            "{install:function(cancel,after){globalThis.cancelTrace=cancel;globalThis.afterScopedCancellation=after;}}"))
            installer.InvokeMethod("install", cancel, afterCancellation);
        GethTraceDeadlineScope scope = new() { Current = hasOwner ? owner : null, External = external.Token };
        string body = "cancelTrace();for(let i=0;i<10000;i++){};afterScopedCancellation();";
        using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock,
            "{fault:function(){},step:function(){" + (callback == "step" ? body : "")
                + "},result:function(){" + (callback == "result" ? body : "") + "return {};}}", scope);
        Assert.That(clock.Timers, hasOwner ? Has.Count.EqualTo(1) : Is.Empty);
        if (hasOwner) owner.Start(TimeSpan.FromSeconds(1));
        OperationCanceledException failure = Assert.Catch<OperationCanceledException>(() =>
        {
            if (callback == "step") tracer.SetOperationStack(default);
            using GethLikeTxTrace result = tracer.BuildResult();
        })!;
        Assert.That(failure, Is.Not.Null);
        tracer.Dispose();
        Assert.That(clock.Timers, hasOwner ? Has.Count.EqualTo(1) : Is.Empty);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure.CancellationToken, Is.EqualTo(external.Token));
            Assert.That(continued, Is.False, "external cancellation must interrupt V8 before the callback continues");
            Assert.That(owner.Expired, Is.False, "external cancellation is not owned execution expiry");
            if (hasOwner) Assert.That(clock.Timers[0].Disposed, Is.False, "the child does not dispose a borrowed owner");
            Assert.That(scope.Current, Is.SameAs(hasOwner ? owner : null));
        }
        owner.Dispose();
        Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
    }

    [Test]
    public async Task Specified_javascript_borrower_disposal_unregisters_without_disposing_deadline()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        DeadlineExecution clock = new() { Expiry = "before" };
        using GethTraceDeadline owner = new(clock: clock);
        using Engine engine = new(Prague.Instance);
        using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock,
            "{fault:function(){},result:function(){return {};}}", new GethTraceDeadlineScope { Current = owner });
        owner.Start(TimeSpan.FromSeconds(1));
        tracer.Dispose();
        engine.Dispose();
        Assert.DoesNotThrow(() => clock.Advance(0), "a disposed engine must no longer receive an interrupt");
        Assert.That(clock.Timers, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(owner.Expired, Is.True);
            Assert.That(clock.Timers[0].Disposed, Is.False);
        }
        owner.Dispose();
        Assert.That(clock.Timers[0].Disposed, Is.True);
    }

    [Test]
    public async Task ByNumber_buffered_javascript_accepts_go_timeout_range(
        [Values("0s", "-1s", "1ns", "121s", "4294968s", "1s")] string timeout) =>
        await AssertJavascriptTimeoutRange("debug_traceBlockByNumber", false, timeout);

    [Test]
    public async Task Specified_block_javascript_accepts_go_timeout_range(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values] bool streamMode,
        [Values("0s", "-1s", "1ns", "121s", "4294968s", "1s")] string timeout) =>
        await AssertJavascriptTimeoutRange(method, streamMode, timeout);

    private static async Task AssertJavascriptTimeoutRange(string method, bool streamMode, string timeout)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        DeadlineExecution clock = new();
        object selector = method == "debug_traceBlockByNumber" ? block.Number : block.Hash!;
        string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(context.DebugRpcModule, clock), method, selector,
            new { tracer = "{fault:function(){},result:function(){return {ok:true};}}", timeout, streamMode });
        JToken json = JToken.Parse(response);
        JToken? result = json["result"];
        Assert.That(result, Is.TypeOf<JArray>(), response);
        JArray entries = (JArray)result!;
        Assert.That(entries, Has.Count.EqualTo(block.Transactions.Length));
        foreach (JToken entry in entries) Assert.That((bool?)entry["result"]?["ok"], Is.True, response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That(clock.Timers, Has.Count.EqualTo(block.Transactions.Length));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    [Test]
    public Task ByNumber_buffered_javascript_owned_expiry_discards_partial_results(
        [Values("0s", "-1s")] string timeout, [Values("before", "after")] string expiry,
        [Values(-1, 0, 1, 2)] int selectedAt, [Values] bool mux) =>
        AssertJavascriptOwnedExpiry("debug_traceBlockByNumber", false, timeout, expiry, "none", selectedAt, mux);

    [Test]
    public async Task Specified_block_javascript_owned_expiry_discards_partial_results(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values] bool streamMode, [Values("before", "after")] string expiry,
        [Values("none", "step", "setup", "construction")] string failure)
    {
        await AssertJavascriptOwnedExpiry(method, streamMode, "1s", expiry, failure);
        if (failure == "step")
            await AssertJavascriptOwnedExpiry(method, streamMode, "1s", expiry, failure, ordinaryMessage: "ordinary failure");
    }

    private static async Task AssertJavascriptOwnedExpiry(string method, bool streamMode, string timeout, string expiry,
        string failure, int? selectedAt = null, bool mux = false, string ordinaryMessage = "execution timeout")
    {
        DeadlineExecution clock = new() { Expiry = expiry, DeliverOnlyAtTarget = selectedAt.HasValue };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        Block block;
        if (selectedAt.HasValue)
        {
            ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
            block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
            Assert.That(block.Transactions, Has.Length.EqualTo(3));
        }
        else block = await chain.AddBlock(CreateTraceBlockTransactions(chain));
        clock.Enabled = true;
        clock.Target = block.Transactions[selectedAt is >= 0 ? selectedAt.Value : expiry == "before" ? 1 : 0].Nonce;
        string script = selectedAt.HasValue ? "{fault:function(){},result:function(){return {};}}"
            : failure == "construction" ? "{ ) }"
            : "{fault:function(){}," + (failure == "setup" ? "setup:function(){throw Error('ordinary setup failure');}," : "")
                + "step:function(){" + (failure == "step" ? $"throw Error('{ordinaryMessage}');" : "") + "},result:function(){return {};}}";
        Dictionary<string, object> options = new()
        {
            ["tracer"] = mux ? "muxTracer" : script,
            ["timeout"] = timeout,
            ["streamMode"] = streamMode
        };
        if (mux) options["tracerConfig"] = new Dictionary<string, object> { [script] = new { }, ["callTracer"] = new { } };
        if (selectedAt is >= 0) options["txHash"] = block.Transactions[selectedAt.Value].Hash!;
        object selector = method == nameof(IDebugRpcModule.debug_traceBlockByNumber) ? block.Number : block.Hash!;
        string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock), method, selector, options);
        JToken json = JToken.Parse(response);
        if (failure is "setup" or "construction")
        {
            Assert.That(json["result"], Is.TypeOf<JArray>(), response);
            JArray entries = (JArray)json["result"]!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That(entries, Has.Count.EqualTo(block.Transactions.Length));
                Assert.That(clock.Calls, Is.EqualTo(block.Transactions.Length));
                Assert.That(clock.Timers, Has.Count.EqualTo(failure == "setup" ? block.Transactions.Length : 0), "a setup attempt uses one budget; a script that does not compile starts none");
                Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
            }
            string expectedError = failure == "setup" ? "Error: ordinary setup failure" : "SyntaxError: Unexpected token ')'";
            for (int i = 0; i < entries.Count; i++)
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((string?)entries[i]["txHash"], Is.EqualTo(block.Transactions[i].Hash!.ToString()), response);
                    Assert.That((string?)entries[i]["error"], Is.EqualTo(expectedError), response);
                    Assert.That(entries[i]["result"]?.Type, Is.EqualTo(JTokenType.Null), response);
                }
            return;
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"), response);
            Assert.That(json["result"], Is.Null, response);
            Assert.That(clock.Timers, Has.Count.EqualTo(selectedAt >= 0 || expiry == "after" ? 1 : 2));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Specified_block_binds_request_token_before_selecting_tracer_graph(
        [Values] bool byHash, [Values] bool filtered, [Values] bool mux)
    {
        IGethStyleTracer? rpcTracer = null;
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<IGethStyleTracer>((_, inner) =>
            {
                rpcTracer = inner;
                return inner;
            }));
        Block block = await chain.AddBlock(CreateTraceBlockTransactions(chain));
        _ = chain.DebugRpcModule;
        Assert.That(rpcTracer, Is.Not.Null, "resolve the tracer through the production RPC factory's child scope");
        using CancellationTokenSource external = new();
        ConcurrentBag<CancellationToken> observed = [];
        string registered = $"request-token-{Guid.NewGuid():N}";
        GethLikeNativeTracerFactory.RegisterTracer(registered, (childOptions, _, transaction, _) =>
        {
            observed.Add(childOptions.ExecutionCancellationToken);
            return new NativeNoopTracer(transaction, childOptions);
        });
        GethTraceOptions options = new()
        {
            EnforceExecutionDeadline = true,
            Tracer = mux ? "muxTracer" : registered,
            TracerConfig = mux ? JsonSerializer.SerializeToElement(new Dictionary<string, object> { [registered] = new { } }) : null,
            TxHash = filtered ? block.Transactions[^1].Hash : null
        };
        BlockParameter selector = byHash ? new(block.Hash!) : new(block.Number);

        IReadOnlyCollection<GethLikeTxTrace> traces = rpcTracer!.TraceBlock(selector, options, external.Token);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(traces, Has.Count.EqualTo(filtered ? 1 : block.Transactions.Length));
                Assert.That(observed, Is.Not.Empty);
                Assert.That(observed, Is.All.EqualTo(external.Token));
                Assert.That(external.IsCancellationRequested, Is.False);
            }
        }
        finally
        {
            traces.TryDispose();
        }
    }

    [Test]
    public async Task Specified_javascript_constructor_failure_releases_timer([Values] bool emptyScope)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        DeadlineExecution clock = new() { FailTimerChange = true };
        void Construct()
        {
            using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock,
                "{fault:function(){},result:function(){return {};}}", emptyScope ? new GethTraceDeadlineScope() : null);
            using GethLikeTxTrace result = tracer.BuildResult();
            Assert.That(result.TraceError, Is.Null);
        }
        if (emptyScope) Assert.DoesNotThrow(Construct);
        else
        {
            InvalidOperationException failure = Assert.Throws<InvalidOperationException>(Construct)!;
            Assert.That(failure, Is.Not.Null);
            Assert.That(failure.Message, Is.EqualTo("timer change failure"));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Timers, emptyScope ? Is.Empty : Has.Count.EqualTo(1));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    [Test]
    public async Task Specified_javascript_request_cancellation_interrupts_user_code(
        [Values("construction", "setup", "step", "result", "result-getter", "toJSON", "valueOf", "toString")] string phase)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        using CancellationTokenSource external = new();
        DeadlineExecution clock = new();
        bool continued = false;
        Action cancel = () => external.Cancel();
        Action afterCancellation = () => continued = true;
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer(
            "{install:function(cancel,after){globalThis.cancelTrace=cancel;globalThis.afterCancellation=after;}}"))
            installer.InvokeMethod("install", cancel, afterCancellation);
        string body = "cancelTrace();for(let i=0;i<10000;i++){};afterCancellation();";
        string script = "{fault:function(){},"
            + (phase == "construction" ? "marker:(function(){" + body + "})()," : "")
            + "setup:function(){" + (phase == "setup" ? body : "") + "},"
            + "step:function(){" + (phase == "step" ? body : "") + "},"
            + "result:function(){" + (phase == "result" ? body : "") + "return "
            + ResultSerializationHook(phase, body) + ";}}";
        OperationCanceledException failure = Assert.Catch<OperationCanceledException>(() =>
        {
            using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock, script, external: external.Token);
            if (phase == "step") tracer.SetOperationStack(default);
            using GethLikeTxTrace result = tracer.BuildResult();
        })!;
        Assert.That(failure, Is.Not.Null);
        engine.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure.CancellationToken, Is.EqualTo(external.Token));
            Assert.That(external.IsCancellationRequested, Is.True);
            Assert.That(continued, Is.False, "V8 must interrupt user code, not merely observe cancellation after its callback returns");
            Assert.That(clock.Timers, Has.Count.EqualTo(1));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
            Assert.That(Engine.CurrentEngine, Is.Null);
        }
    }

    [Test]
    public async Task Specified_javascript_unexpired_deadline_preserves_failure_provenance(
        [Values("input", "host", "fatal", "cancellation", "interrupt", "input-interrupt", "user-timeout")] string kind)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        DeadlineExecution clock = new();
        Action fail = kind switch
        {
            "input" => () => engine.AbortInput("deadline input marker"),
            "host" => () => throw new InvalidOperationException("deadline host marker"),
            "fatal" => () => throw CreateException(true, true, null),
            "cancellation" => () => throw new OperationCanceledException(),
            "interrupt" => engine.Interrupt,
            "input-interrupt" => () =>
            {
                engine.AbortInput("deadline input marker");
                engine.Interrupt();
            }
            ,
            _ => () => { }
        };
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(action){globalThis.failDeadlineTrace=action;}}"))
            installer.InvokeMethod("install", fail);
        using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock,
            "{fault:function(){},result:function(){failDeadlineTrace();throw "
                + (kind == "user-timeout" ? "Error('execution timeout')" : "null") + ";}}");
        if (kind is "input" or "user-timeout")
        {
            using GethLikeTxTrace result = tracer.BuildResult();
            Assert.That(result.TraceError, Does.Contain(kind == "input" ? "deadline input marker" : "execution timeout"));
        }
        else
        {
            Exception failure = Assert.Catch(() => { using GethLikeTxTrace result = tracer.BuildResult(); })!;
            Assert.That(failure, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure, Is.Not.TypeOf<GethTraceDeadlineException>());
                Assert.That(JavaScriptTraceFailure.IsRecoverable(failure), Is.False, failure.ToString());
            }
        }
        tracer.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Timers, Has.Count.EqualTo(1));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    [Test]
    public async Task Specified_javascript_owned_interrupt_is_typed(
        [Values("result", "step", "result-getter", "toJSON", "valueOf", "toString")] string callback, [Values] bool emptyScope)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        DeadlineExecution clock = new() { Expiry = "before" };
        Action expire = () => clock.Advance(0);
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(action){globalThis.expireTrace=action;}}"))
            installer.InvokeMethod("install", expire);
        string body = "expireTrace();for(let i=0;i<10000;i++){};";
        using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock,
            "{fault:function(){},step:function(){" + (callback == "step" ? body : "")
                + "},result:function(){" + (callback == "result" ? body : "") + "return "
                + ResultSerializationHook(callback, body) + ";}}",
            emptyScope ? new GethTraceDeadlineScope() : null);
        void Trace()
        {
            if (callback == "step") tracer.SetOperationStack(default);
            using GethLikeTxTrace result = tracer.BuildResult();
            Assert.That(result.TraceError, Is.Null);
        }
        if (emptyScope) Assert.DoesNotThrow(Trace);
        else Assert.Throws<GethTraceDeadlineException>(Trace);
        tracer.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Timers, emptyScope ? Is.Empty : Has.Count.EqualTo(1));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    [Test]
    public async Task Specified_javascript_owned_deadline_precedes_render_hook_failure(
        [Values("result-getter", "toJSON")] string callback, [Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        DeadlineExecution clock = new() { Expiry = "before" };
        Action expire = () => clock.Advance(0);
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(action){globalThis.expireTrace=action;}}"))
            installer.InvokeMethod("install", expire);
        using GethLikeJavaScriptTxTracer tracer = CreateDeadlineJavaScriptTracer(engine, chain, clock,
            "{fault:function(){},result:function(){return "
                + ResultSerializationHook(callback, "expireTrace();throw 1;") + ";}}", capture: capture);

        Assert.Throws<GethTraceDeadlineException>(() => { using GethLikeTxTrace result = tracer.BuildResult(); });
        tracer.Dispose();
        Assert.That(clock.Timers, Has.Count.EqualTo(1).And.All.Property(nameof(ExecutionTimer.Disposed)).True);
    }

    [Test]
    public async Task Javascript_timeout_range_uses_the_owned_deadline(
        [Values(0, -1, 1, 121, 4_294_968)] int seconds, [Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        DeadlineExecution clock = new();
        using Engine engine = new(Prague.Instance);
        using (GethLikeJavaScriptTxTracer tracer = new(engine, new JavaScriptDb(chain.MainWorldState), new JavaScriptContext(),
            new GethTraceOptions
            {
                Timeout = TimeSpan.FromSeconds(seconds),
                DeadlineClock = clock,
                CaptureJavaScriptErrors = capture,
                Tracer = "{fault:function(){},result:function(){return {};}}"
            }))
        {
            clock.Advance(0);
            if (seconds <= 0)
                Assert.That(() => tracer.BuildResult(), Throws.TypeOf<GethTraceDeadlineException>().With.Message.EqualTo("execution timeout"));
            else
            {
                using GethLikeTxTrace result = tracer.BuildResult();
                Assert.That(result.CustomTracerResult, Is.Not.Null);
            }
        }
        Assert.That(clock.Timers, Has.All.Property(nameof(ExecutionTimer.Disposed)).True);
    }

    [Test]
    public async Task Debug_traceCall_javascript_deadline_cancels_execution(
        [Values("javascript", "mux", "nested-mux", "mux-withlog", "native", "native-mux", "shadowed-mux")] string kind, [Values] bool indexed) =>
        await AssertJavaScriptCallCancellation(kind, indexed, bundle: false);

    [Test]
    public async Task Debug_traceCallMany_keeps_its_existing_deadline_policy([Values("javascript", "mux", "native")] string kind) =>
        await AssertJavaScriptCallCancellation(kind, indexed: false, bundle: true);

    [Test]
    public async Task Debug_traceCall_indexed_deadline_uses_replay_position(
        [Values] bool matchingHash, [Values] bool withLog, [Values] bool expireDuringPrefix)
    {
        DeadlineExecution clock = new() { Expiry = "before", UseExecutionIndex = true, Target = expireDuringPrefix ? 0UL : 1UL };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        Transaction selected = block.Transactions[matchingHash ? 0 : 1];
        LegacyTransactionForRpc call = new(selected, default);
        Transaction converted = call.ToTransaction().Data ?? throw new AssertionException("Signed call conversion failed.");
        Assert.That(converted.CalculateHash() == block.Transactions[0].Hash, Is.EqualTo(matchingHash));
        clock.Enabled = true;
        const string script = "{fault:function(){},result:function(ctx){return {index:ctx.txIndex};}}";
        Dictionary<string, object> options = new()
        {
            ["tracer"] = withLog ? "muxTracer" : script,
            ["timeout"] = "1s",
            ["txIndex"] = "0x1",
            ["streamMode"] = false
        };
        if (withLog) options["tracerConfig"] = new Dictionary<string, object> { [script] = new { }, ["callTracer"] = new { withLog = true } };
        string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock),
            "debug_traceCall", call, block.Hash!, options);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.PrefixCancelled, Is.False, response);
            Assert.That(clock.Calls, Is.EqualTo(2), response);
            Assert.That(clock.TargetCancelled, Is.EqualTo(!expireDuringPrefix), response);
            Assert.That(clock.Timers, Has.Count.EqualTo(1));
            Assert.That(clock.Timers, Has.All.Property(nameof(ExecutionTimer.Disposed)).True);
            if (expireDuringPrefix)
            {
                Assert.That(json["error"], Is.Null, response);
                JToken? result = withLog ? json["result"]?[script] : json["result"];
                Assert.That((int?)result?["index"], Is.EqualTo(1), response);
            }
            else
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"), response);
            }
        }
    }

    private static async Task AssertJavaScriptCallCancellation(string kind, bool indexed, bool bundle)
    {
        DeadlineExecution clock = new() { Expiry = "before" };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        clock.Target = nonce + (indexed ? 1UL : 3UL);
        clock.Enabled = true;
        const string script = "{fault:function(){},result:function(){return {};}}";
        object config = new Dictionary<string, object> { [script] = new { }, ["callTracer"] = new { withLog = kind == "mux-withlog" } };
        if (kind == "nested-mux") config = new Dictionary<string, object> { ["muxTracer"] = config };
        if (kind == "native-mux") config = new Dictionary<string, object> { ["callTracer"] = new { } };
        if (kind == "shadowed-mux") config = JsonSerializer.Deserialize<JsonElement>(
            "{\"muxTracer\":" + JsonSerializer.Serialize(config) + ",\"muxTracer\":{\"callTracer\":{}}}");
        bool javascript = kind is "javascript" or "mux" or "nested-mux" or "mux-withlog";
        string tracer = kind == "native" ? "callTracer" : kind == "javascript" ? script : "muxTracer";
        Dictionary<string, object> options = new() { ["tracer"] = tracer, ["timeout"] = "1s", ["streamMode"] = false };
        if (kind is "mux" or "nested-mux" or "mux-withlog" or "native-mux" or "shadowed-mux") options["tracerConfig"] = config;
        if (indexed) options["txIndex"] = "0x1";
        object call = new { from = TestItem.AddressB.ToString(), to = TestItem.AddressC.ToString(), nonce = $"0x{clock.Target:x}", gas = "0x186a0" };
        string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock),
            bundle ? "debug_traceCallMany" : "debug_traceCall",
            bundle ? new[] { new { transactions = new[] { call } } } : call, block.Hash!, options);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.TargetCancelled, Is.EqualTo(javascript && !bundle), response);
            if (bundle)
            {
                Assert.That((json["result"] as JArray)?.Count, Is.EqualTo(1), response);
                if (javascript) Assert.That((bool?)json["result"]?[0]?[0]?["failed"], Is.True, response);
            }
            if (!javascript || bundle)
                Assert.That(json["error"], Is.Null, response);
            else
            {
                Assert.That(json["result"], Is.Null, response);
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"), response);
            }
        }
        Assert.That(clock.Timers, Has.All.Property(nameof(ExecutionTimer.Disposed)).True);
    }

    private static GethLikeJavaScriptTxTracer CreateDeadlineJavaScriptTracer(
        Engine engine, TestRpcBlockchain chain, DeadlineExecution clock, string script,
        GethTraceDeadlineScope? scope = null, int timeoutSeconds = 1, CancellationToken external = default, bool capture = true) =>
        new(engine, new JavaScriptDb(chain.MainWorldState), new JavaScriptContext(), new GethTraceOptions
        {
            EnforceExecutionDeadline = true,
            CaptureJavaScriptErrors = capture,
            DeadlineClock = clock,
            DeadlineScope = scope,
            ExecutionCancellationToken = external,
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            Tracer = script
        });

    [Test]
    public async Task Debug_traceBlockByNumber_buffered_execution_deadline(
        [Values("callTracer", "flatCallTracer", "prestateTracer", "4byteTracer", "noopTracer", "", "{fault:function(){},result:function(){return {};}}")] string tracer,
        [Values("0s", "-1s", "1s")] string timeout, [Values] bool filtered)
    {
        foreach (string method in new[] { nameof(IDebugRpcModule.debug_traceBlockByNumber), nameof(IDebugRpcModule.debug_traceBlockByHash) })
            await AssertNamedNativeDeadline(method, tracer, timeout, filtered, streamMode: false);
    }

    private static IEnumerable<TestCaseData> BufferedMuxDeadlineCases()
    {
        const string script = "{fault:function(){},result:function(){return {};}}";
        (string Child, string Name, bool RawSupported)[] graphs =
        [
            ("noopTracer", "noop", false),
            ("stateGasTracer", "stateGas", false),
            ("", "both", false),
            (script, "javascript", true),
            ("callTracer", "call", true),
            ("flatCallTracer", "flatCall", true),
            ("prestateTracer", "prestate", true),
            ("4byteTracer", "4byte", true)
        ];
        foreach (bool filtered in new[] { false, true })
        {
            foreach (string tracer in new[] { "noopTracer", "stateGasTracer" })
                yield return new TestCaseData(tracer, null, false, filtered)
                    .SetName($"{nameof(Debug_traceBlockByNumber_buffered_mux_execution_deadline)}_bare_{tracer}_{filtered}");

            yield return new TestCaseData("", null, true, filtered)
                .SetName($"{nameof(Debug_traceBlockByNumber_buffered_mux_execution_deadline)}_bare_opcode_{filtered}");
            yield return new TestCaseData(script, null, true, filtered)
                .SetName($"{nameof(Debug_traceBlockByNumber_buffered_mux_execution_deadline)}_bare_javascript_{filtered}");

            foreach (bool nested in new[] { false, true })
            {
                foreach ((string child, string name, bool rawSupported) in graphs)
                {
                    Dictionary<string, object> children = [];
                    if (child.Length != 0) children[child] = new { };
                    if (child.Length == 0 || name is "javascript" or "call" or "prestate" or "4byte")
                    {
                        children["noopTracer"] = new { };
                        children["stateGasTracer"] = new { };
                    }
                    object config = nested ? new Dictionary<string, object> { ["muxTracer"] = children } : children;
                    yield return new TestCaseData("muxTracer", JsonSerializer.Serialize(config), rawSupported, filtered)
                        .SetName($"{nameof(Debug_traceBlockByNumber_buffered_mux_execution_deadline)}_{name}_nested_{nested}_filtered_{filtered}");
                }
            }
        }
    }

    [TestCaseSource(nameof(BufferedMuxDeadlineCases))]
    public async Task Debug_traceBlockByNumber_buffered_mux_execution_deadline(
        string tracer, string? configuration, bool rawDeadlineSupported, bool filtered)
    {
        DeadlineExecution clock = new();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        Block block = await chain.AddBlock(CreateTraceBlockTransactions(chain));
        clock.Enabled = true;
        Dictionary<string, object> options = new() { ["tracer"] = tracer, ["timeout"] = "0s", ["streamMode"] = false };
        if (configuration is not null) options["tracerConfig"] = JsonSerializer.Deserialize<JsonElement>(configuration);
        if (filtered) options["txHash"] = block.Transactions[^1].Hash!;

        foreach (string method in new[] { "debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceBlock" })
        {
            bool deadlineSupported = method != "debug_traceBlock" || rawDeadlineSupported;
            int timersBefore = clock.Timers.Count;
            string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock),
                method, TraceBlockSelector(method, block), options);
            JToken json = JToken.Parse(response);
            using (Assert.EnterMultipleScope())
            {
                if (deadlineSupported)
                {
                    Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                    Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"), response);
                    Assert.That(json["result"], Is.Null, response);
                }
                else
                {
                    Assert.That(json["error"], Is.Null, response);
                    Assert.That(json["result"] as JArray, Has.Count.EqualTo(filtered ? 1 : block.Transactions.Length), response);
                }
                Assert.That(clock.Calls, Is.GreaterThan(0));
                Assert.That(clock.Timers.Count, deadlineSupported ? Is.GreaterThan(timersBefore) : Is.EqualTo(timersBefore));
                Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
            }
        }
    }

    [TestCase("flatCallTracer", "includePrecompiles")]
    [TestCase("callTracer", "onlyTopCall")]
    [TestCase("prestateTracer", "diffMode")]
    public async Task Debug_traceBlockByNumber_native_config_error_precedes_expired_deadline(string tracer, string field)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber", block.Number,
            new { tracer, timeout = "0s", tracerConfig = JsonSerializer.Deserialize<JsonElement>($$"""{"{{field}}":[]}""") });
        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Not.Null, response);
        Assert.That(json["error"]!.ToString(), Does.Contain("cannot unmarshal").And.Not.Contain("execution timeout"), response);
    }

    [Test]
    public async Task Debug_traceBlockByNumber_does_not_start_deadlines_without_a_selected_transaction(
        [Values("callTracer", "flatCallTracer", "prestateTracer", "4byteTracer", "")] string tracer, [Values] bool empty)
    {
        using Context context = await Context.Create();
        Block block = empty ? await context.Blockchain.AddBlock()
            : await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        Dictionary<string, object> options = new() { ["timeout"] = "0s", ["streamMode"] = false };
        if (tracer.Length != 0) options["tracer"] = tracer;
        if (!empty) options["txHash"] = TestItem.KeccakD;

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber", block.Number, options);
        JToken json = JToken.Parse(response);
#pragma warning disable NUnit2045 // The operation must succeed before inspecting its result.
        Assert.That(json["error"], Is.Null, response);
#pragma warning restore NUnit2045
        Assert.That((JArray)json["result"]!, Is.Empty);
    }

    [Test]
    public async Task Raw_trace_checks_the_gas_cap_before_replaying_a_block()
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        Transaction transaction = block.Transactions[0];
        context.Blockchain.Container.Resolve<IJsonRpcConfig>().GasCap = transaction.GasLimit - 1;
        string rlp = Rlp.Encode(block).ToHexString(true);

        string blockResponse = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlock", rlp);
        string indexResponse = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionInBlockByIndex", rlp, 0);
        string hashResponse = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionInBlockByHash", rlp, transaction.Hash!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)JToken.Parse(blockResponse)["error"]?["code"], Is.EqualTo(ErrorCodes.ClientLimitExceededError));
            Assert.That((int?)JToken.Parse(indexResponse)["error"]?["code"], Is.EqualTo(ErrorCodes.ClientLimitExceededError));
            Assert.That((int?)JToken.Parse(hashResponse)["error"]?["code"], Is.EqualTo(ErrorCodes.ClientLimitExceededError));
        }
    }

    [TestCase("debug_traceTransactionInBlockByIndex", false)]
    [TestCase("debug_traceTransactionInBlockByHash", false)]
    [TestCase("debug_traceBlock", false)]
    [TestCase("debug_traceTransactionInBlockByIndex", true)]
    [TestCase("debug_traceTransactionInBlockByHash", true)]
    [TestCase("debug_traceBlock", true)]
    public async Task Raw_trace_checks_the_transactions_its_executor_runs(string method, bool fullReplay)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(builder =>
        {
            if (fullReplay) builder.AddSingleton<IBlockValidationModule, UnsupportedTraceValidationModule>();
        });
        ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        const int gasCap = 21_000;
        Transaction first = Build.A.Transaction.WithNonce(nonce).WithTo(TestItem.AddressB)
            .WithGasLimit(gasCap).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction second = Build.A.Transaction.WithNonce(nonce + 1).WithTo(TestItem.AddressB)
            .WithGasLimit(gasCap + 1).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block block = await chain.AddBlock([first, second]);
        chain.Container.Resolve<IJsonRpcConfig>().GasCap = gasCap;
        string rlp = Rlp.Encode(block).ToHexString(true);
        object selector = method switch
        {
            "debug_traceTransactionInBlockByHash" => first.Hash!,
            "debug_traceBlock" => new { txHash = first.Hash, streamMode = false },
            _ => 0
        };

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, rlp, selector);
        JToken result = JToken.Parse(response);

        if (fullReplay)
            Assert.That((int?)result["error"]?["code"], Is.EqualTo(ErrorCodes.ClientLimitExceededError), response);
        else
            Assert.That(result["result"], Is.Not.Null, response);
    }

    [Test]
    public async Task Raw_transaction_hash_missing_from_block_does_not_replay()
    {
        List<Transaction> executed = [];
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(builder =>
            builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new ExecutedTransactionsAdapter(inner, executed)));
        Block block = await chain.AddBlock(CreateTraceBlockTransactions(chain));
        executed.Clear();

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceTransactionInBlockByHash", Rlp.Encode(block).ToHexString(true), Keccak.Zero);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)JToken.Parse(response)["error"]?["code"], Is.EqualTo(ErrorCodes.ResourceNotFound), response);
            Assert.That(executed, Is.Empty);
        }
    }

    [Test]
    public async Task NativeConfigPreflight_matches_constructor_null_semantics(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceBlock")] string method,
        [Values("callTracer", "prestateTracer")] string tracer,
        [Values("null", "{\"withLog\":null,\"diffMode\":null}",
            "{\"onlyTopCall\":true,\"onlyTopCall\":null,\"diffMode\":true,\"diffMode\":null}")] string configuration)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        object selector = method switch
        {
            "debug_traceBlockByNumber" => block.Number,
            "debug_traceBlockByHash" => block.Hash!,
            _ => Rlp.Encode(block).ToHexString(true)
        };
        JsonElement tracerConfig = JsonSerializer.Deserialize<JsonElement>(configuration);
        string buffered = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector,
            new { tracer, tracerConfig, streamMode = false });
        string streamed = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector,
            new { tracer, tracerConfig, streamMode = true });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(buffered)["error"], Is.Null, buffered);
            Assert.That(streamed, Is.EqualTo(buffered));
        }
        Assert.That((JArray)JToken.Parse(streamed)["result"]!, Has.Count.EqualTo(block.Transactions.Length));
    }

    [Test]
    public async Task NativeConfigPreflight_malformed_config_streams_like_buffered(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceBlock")] string method,
        [Values("callTracer", "prestateTracer")] string tracer,
        [Values] bool empty)
    {
        using Context context = await Context.Create();
        Block block = empty
            ? await context.Blockchain.AddBlock()
            : await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        object selector = method switch
        {
            "debug_traceBlockByNumber" => block.Number,
            "debug_traceBlockByHash" => block.Hash!,
            _ => Rlp.Encode(block).ToHexString(true)
        };
        JsonElement tracerConfig = JsonSerializer.Deserialize<JsonElement>("""{"onlyTopCall":17,"diffMode":17}""");
        string buffered = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector,
            new { tracer, tracerConfig, streamMode = false });
        string streamed = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector,
            new { tracer, tracerConfig, streamMode = true });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(streamed, Is.EqualTo(buffered));
            Assert.That(JToken.Parse(streamed)["error"], empty ? Is.Null : Is.Not.Null, streamed);
        }
    }

    [Test]
    public async Task NativeStreamTimeout_Valid_duration_keeps_indexed_streaming(
        [Values("5s", "0s", "-1s", "3m", "4294968s")] string timeout)
    {
        IParallelBlockTracer parallel = Substitute.For<IParallelBlockTracer>();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton(parallel));
        Block block = await chain.AddBlock(CreateTraceBlockTransactions(chain));
        var options = new { tracer = "callTracer", timeout, streamMode = true };
        DeadlineExecution clock = new();
        IDebugRpcModule module = WithDeadlineClock(chain.DebugRpcModule, clock);

        using JsonRpcResponse response = await RpcTest.TestRequest(module, "debug_traceBlockByNumber", block.Number, options);
        Assert.That(response.TryGetStreamableResult(out IStreamableResult? result) ? result : null,
            Is.InstanceOf<GethLikeTxTraceStreamingBlockResult>());
        string streamed = await RpcTest.TestSerializedRequest(module, "debug_traceBlockByNumber", block.Number, options);
        Assert.That(parallel.ReceivedCalls(), Is.Not.Empty, "the consumed native stream must use the indexed path");
        string buffered = await RpcTest.TestSerializedRequest(module, "debug_traceBlockByNumber", block.Number,
            new { tracer = "callTracer", timeout, streamMode = false });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(streamed, Is.EqualTo(buffered));
            Assert.That((JArray)JToken.Parse(streamed)["result"]!, Has.Count.EqualTo(block.Transactions.Length));
            Assert.That(clock.Timers, Has.Count.EqualTo(block.Transactions.Length));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    private static IDebugRpcModule WithDeadlineClock(IDebugRpcModule inner, TimeProvider clock, bool noBaseFee = false)
    {
        IDebugRpcModule module = Substitute.For<IDebugRpcModule>();
        module.debug_traceCallMany(Arg.Any<TransactionBundle[]>(), Arg.Any<BlockParameter>(), Arg.Any<GethTraceOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
            inner.debug_traceCallMany(call.Arg<TransactionBundle[]>(), call.Arg<BlockParameter>(), call.Arg<GethTraceOptions>() with { DeadlineClock = clock }, call.Arg<CancellationToken>()));
        module.debug_traceCall(Arg.Any<TransactionForRpc>(), Arg.Any<BlockParameter>(), Arg.Any<GethTraceOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
            inner.debug_traceCall(call.Arg<TransactionForRpc>(), call.Arg<BlockParameter>(),
                call.Arg<GethTraceOptions>() with { DeadlineClock = clock }, call.Arg<CancellationToken>()));
        module.debug_traceTransaction(Arg.Any<Hash256>(), Arg.Any<GethTraceOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
            inner.debug_traceTransaction(call.Arg<Hash256>(), call.Arg<GethTraceOptions>() with { DeadlineClock = clock }, call.Arg<CancellationToken>()));
        module.debug_traceBlockByNumber(Arg.Any<BlockParameter>(), Arg.Any<GethTraceOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
            inner.debug_traceBlockByNumber(call.Arg<BlockParameter>(), call.Arg<GethTraceOptions>() with
            {
                DeadlineClock = clock,
                NoBaseFee = noBaseFee || call.Arg<GethTraceOptions>().NoBaseFee
            }, call.Arg<CancellationToken>()));
        module.debug_traceBlockByHash(Arg.Any<Hash256>(), Arg.Any<GethTraceOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
            inner.debug_traceBlockByHash(call.Arg<Hash256>(), call.Arg<GethTraceOptions>() with
            {
                DeadlineClock = clock,
                NoBaseFee = noBaseFee || call.Arg<GethTraceOptions>().NoBaseFee
            }, call.Arg<CancellationToken>()));
        module.debug_traceBlock(Arg.Any<byte[]>(), Arg.Any<GethTraceOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
            inner.debug_traceBlock(call.Arg<byte[]>(), call.Arg<GethTraceOptions>() with
            {
                DeadlineClock = clock,
                NoBaseFee = noBaseFee || call.Arg<GethTraceOptions>().NoBaseFee
            }, call.Arg<CancellationToken>()));
        module.debug_traceBadBlock(Arg.Any<Hash256>(), Arg.Any<GethTraceOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            Assert.That(call.Arg<GethTraceOptions>().EnforceExecutionDeadline, Is.False);
            return inner.debug_traceBadBlock(call.Arg<Hash256>(), call.Arg<GethTraceOptions>() with { DeadlineClock = clock }, call.Arg<CancellationToken>());
        });
        return module;
    }

    [Test]
    public async Task Debug_traceBlockByNumber_native_config_errors_are_execution_input_errors(
        [Values("callTracer", "flatCallTracer", "prestateTracer", "noopTracer")] string tracer,
        [Values("17", "[]", "\"bad\"", "{\"onlyTopCall\":17,\"diffMode\":17,\"includePrecompiles\":17}")] string configuration,
        [Values] bool empty) =>
        await AssertNativeConfigError("debug_traceBlockByNumber", tracer, configuration, empty);

    [TestCase("debug_traceBlock", "{\"diffMode\":[]}", false, false)]
    [TestCase("debug_traceBlock", "{\"diffMode\":[]}", true, false)]
    [TestCase("debug_traceBlock", "{}", false, false)]
    [TestCase("debug_traceBlock", "{\"diffMode\":[]}", false, true)]
    public async Task Debug_traceBlock_native_config_errors_are_execution_input_errors(
        string method, string configuration, bool empty, bool invalidRlp) =>
        await AssertNativeConfigError(method, "prestateTracer", configuration, empty, invalidRlp: invalidRlp);

    [TestCase("callTracer", "{\"onlyTopCall\":17}", false, false)]
    [TestCase("prestateTracer", "{\"diffMode\":[]}", false, false)]
    [TestCase("prestateTracer", "17", false, false)]
    [TestCase("prestateTracer", "{\"diffMode\":[]}", true, false)]
    [TestCase("prestateTracer", "{\"diffMode\":[]}", false, true)]
    public async Task Debug_traceBlockByHash_native_config_errors_are_execution_input_errors(
        string tracer, string configuration, bool empty, bool unknown) =>
        await AssertNativeConfigError("debug_traceBlockByHash", tracer, configuration, empty, unknown: unknown);

    [Test]
    public async Task Debug_traceTransaction_native_config_errors_are_execution_input_errors() =>
        await AssertNativeConfigError("debug_traceTransaction", "prestateTracer", "{\"diffMode\":[]}", empty: false, expectedError: ErrorCodes.InvalidInput);

    private static async Task AssertNativeConfigError(string method, string tracer, string configuration, bool empty, bool invalidRlp = false, bool unknown = false, int? expectedError = null, bool? streamMode = null)
    {
        using Context context = await Context.Create();
        Block block = empty
            ? await context.Blockchain.AddBlock()
            : await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        using JsonDocument config = JsonDocument.Parse(configuration);

        object options = new { tracer, tracerConfig = config.RootElement, timeout = "5s", streamMode };
        object target = method switch
        {
            "debug_traceBlockByNumber" => block.Number,
            "debug_traceBlockByHash" => unknown ? TestItem.KeccakD : block.Hash!,
            "debug_traceTransaction" => block.Transactions[0].Hash!,
            _ => invalidRlp ? "0xc0" : Rlp.Encode(block).ToHexString(true)
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, target, options);
        JToken json = JToken.Parse(response);

        if (unknown)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.ResourceNotFound), response);
                Assert.That((string?)json["error"]?["message"], Does.Contain(TestItem.KeccakD.ToString()), response);
                Assert.That(json["result"], Is.Null, response);
            }
        }
        else if (expectedError is not null || invalidRlp || !empty && tracer != "noopTracer" && configuration != "{}")
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(expectedError ?? ErrorCodes.InvalidInput), response);
                Assert.That(json["result"], Is.Null, response);
                if (invalidRlp)
                    Assert.That((string?)json["error"]?["message"], Does.Contain("could not decode block:"), response);
            }
        }
        else
        {
            Assert.That(json["error"], Is.Null, response);
            JArray traces = (JArray)json["result"]!;
            Assert.That(traces, Has.Count.EqualTo(block.Transactions.Length), response);
            if (method == "debug_traceBlock")
                for (int i = 0; i < traces.Count; i++)
                    Assert.That((string?)traces[i]["txHash"], Is.EqualTo(block.Transactions[i].Hash!.ToString()), response);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Debug_native_tracer_host_errors_keep_existing_classification_when_buffered(
        [Values("debug_traceBlock", "debug_traceBlockByNumber")] string method, [Values] bool jsonError)
    {
        string tracer = nameof(Debug_native_tracer_host_errors_keep_existing_classification_when_buffered) + method + jsonError;
        Exception failure = jsonError ? new JsonException("host construction failure") : new FormatException("host construction failure");
        GethLikeNativeTracerFactory.RegisterTracer(tracer, (_, _, _, _) => throw failure);
        await AssertNativeConfigError(method, tracer, "{}", empty: false,
            expectedError: jsonError ? ErrorCodes.InvalidParams : ErrorCodes.InternalError, streamMode: false);
    }

    [Test]
    [NonParallelizable]
    [Repeat(2)]
    public async Task Debug_native_tracer_host_json_errors_remain_invalid_params_when_buffered(
        [Values("debug_traceBlockByHash", "debug_traceBlockByNumber")] string method)
    {
        string tracer = $"native-host-buffered-{method}-{Guid.NewGuid():N}";
        GethLikeNativeTracerFactory.RegisterTracer(tracer, static (_, _, _, _) => throw new JsonException("host construction failure"));
        await AssertNativeConfigError(method, tracer, "{}", empty: false, expectedError: ErrorCodes.InvalidParams, streamMode: false);
    }

    [Test]
    public async Task Debug_native_config_errors_preserve_route_classification(
        [Values("debug_traceBlockByHash", "debug_traceBlock", "debug_traceTransaction", "debug_traceCall", "debug_traceBadBlock",
            "debug_traceTransactionInBlockByHash", "debug_traceTransactionInBlockByIndex", "debug_traceTransactionByBlockhashAndIndex",
            "debug_traceTransactionByBlockAndIndex")] string method,
        [Values("callTracer", "prestateTracer")] string tracer,
        [Values(null, "bad", "5s")] string? timeout,
        [Values("17", "[]")] string invalidValue, [Values] bool mux) =>
        await AssertNativeConfigRouteClassification(method, tracer, timeout, invalidValue, mux);

    private static async Task AssertNativeConfigRouteClassification(string method, string tracer, string? timeout, string invalidValue, bool mux)
    {
        JsonElement tracerConfig = JsonSerializer.Deserialize<JsonElement>($$"""{"onlyTopCall":{{invalidValue}},"diffMode":{{invalidValue}}}""");
        if (mux)
        {
            tracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [tracer] = tracerConfig });
            tracer = "muxTracer";
        }
        object options = timeout is null ? new { tracer, tracerConfig } : (object)new { tracer, timeout, tracerConfig };
        string response = await SendRouteTraceRequest(method, options);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That(json["result"], Is.Null, response);
            Assert.That((string?)json["error"]?["message"], Does.Contain("cannot unmarshal").And.Not.Contain("time: invalid duration"), response);
        }
    }

    [Test]
    public async Task Debug_malformed_timeout_is_execution_input_error_on_transaction_routes(
        [Values("debug_traceTransactionInBlockByHash", "debug_traceTransactionInBlockByIndex", "debug_traceTransactionByBlockhashAndIndex",
            "debug_traceTransactionByBlockAndIndex")] string method,
        [Values(null, "noopTracer", "callTracer", "muxTracer")] string? tracer,
        [Values(null, false, true)] bool? streamMode)
    {
        Dictionary<string, object>? tracerConfig = tracer == "muxTracer"
            ? new() { ["{step:function(){},fault:function(){},result:function(){return {};}}"] = new { } }
            : null;
        string response = await SendRouteTraceRequest(method, new { tracer, tracerConfig, timeout = "bad", streamMode });
        const string expected = """{"jsonrpc":"2.0","error":{"code":-32000,"message":"time: invalid duration \"bad\""},"id":67}""";
        Assert.That(JToken.Parse(response), Is.EqualTo(JToken.Parse(expected)).Using(JToken.EqualityComparer), response);
    }

    [Test]
    public async Task Debug_mux_unknown_child_selector_is_an_execution_error(
        [Values("debug_traceCall", "debug_traceTransaction", "debug_traceBlockByNumber", "debug_traceBlockByHash",
            "debug_traceBlock", "debug_traceBadBlock", "debug_traceTransactionInBlockByHash", "debug_traceTransactionInBlockByIndex",
            "debug_traceTransactionByBlockhashAndIndex", "debug_traceTransactionByBlockAndIndex")] string method,
        [Values] bool streamMode, [Values] bool nested, [Values(null, "bad")] string? timeout)
    {
        Dictionary<string, object> children = new() { ["callTracer"] = new { }, ["nope"] = new { } };
        object tracerConfig = nested ? new Dictionary<string, object> { ["muxTracer"] = children } : children;
        string response = await SendRouteTraceRequest(method, new { tracer = "muxTracer", tracerConfig, streamMode, timeout });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["result"], Is.Null, response);
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo("ReferenceError: nope is not defined at <eval>:1:2(0)"), response);
            Assert.That(json["error"]?["data"], Is.Null, response);
        }
    }

    [Test]
    public async Task Debug_mux_valid_children_report_malformed_timeout(
        [Values("debug_traceCall", "debug_traceTransaction", "debug_traceBlockByNumber", "debug_traceBlockByHash",
            "debug_traceBlock", "debug_traceBadBlock", "debug_traceTransactionInBlockByHash", "debug_traceTransactionInBlockByIndex",
            "debug_traceTransactionByBlockhashAndIndex", "debug_traceTransactionByBlockAndIndex")] string method)
    {
        Dictionary<string, object> tracerConfig = new()
        {
            ["callTracer"] = new { },
            ["{fault:function(){},result:function(){return {};}}"] = new { }
        };
        string response = await SendRouteTraceRequest(method, new { tracer = "muxTracer", tracerConfig, streamMode = true, timeout = "bad" });
        const string expected = """{"jsonrpc":"2.0","error":{"code":-32000,"message":"time: invalid duration \"bad\""},"id":67}""";
        Assert.That(JToken.Parse(response), Is.EqualTo(JToken.Parse(expected)).Using(JToken.EqualityComparer), response);
    }

    [Test]
    public async Task Debug_mux_invalid_timeout_does_not_arm_child_timers_before_selector_validation([Values] bool nested)
    {
        using Context context = await Context.Create();
        DeadlineExecution clock = new();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        Dictionary<string, object> children = new()
        {
            ["callTracer"] = new { },
            ["{fault:function(){},result:function(){return {};}}"] = new { },
            ["nope"] = new { }
        };
        object tracerConfig = nested ? new Dictionary<string, object> { ["muxTracer"] = children } : children;
        string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(context.DebugRpcModule, clock),
            "debug_traceBlockByNumber", block.Number, new { tracer = "muxTracer", tracerConfig, timeout = "bad" });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["result"], Is.Null, response);
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo("ReferenceError: nope is not defined at <eval>:1:2(0)"), response);
            Assert.That(clock.Timers, Is.Empty, "an incomplete mux graph must not arm execution timers");
        }
    }

    private static async Task<string> SendRouteTraceRequest(string method, object options)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        if (method == "debug_traceBadBlock") context.Blockchain.Container.Resolve<IBadBlockStore>().Insert(block);
        object selector = method switch
        {
            "debug_traceBlockByHash" or "debug_traceBadBlock" or "debug_traceTransactionByBlockhashAndIndex" => block.Hash!,
            "debug_traceBlockByNumber" or "debug_traceTransactionByBlockAndIndex" => block.Number,
            "debug_traceBlock" or "debug_traceTransactionInBlockByHash" or "debug_traceTransactionInBlockByIndex" => new BlockDecoder().Encode(block),
            "debug_traceTransaction" => block.Transactions[0].Hash!,
            _ => new { to = TestItem.AddressC.ToString(), gas = "0x186a0" }
        };
        object[] parameters = method switch
        {
            "debug_traceCall" => [selector, "latest", options],
            "debug_traceTransactionInBlockByHash" => [selector, block.Transactions[0].Hash!, options],
            "debug_traceTransactionInBlockByIndex" or "debug_traceTransactionByBlockhashAndIndex" or "debug_traceTransactionByBlockAndIndex" => [selector, 0, options],
            _ => [selector, options]
        };
        return await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);
    }

    [Test]
    public async Task NativeStreamTimeout_Config_failure_precedes_bad_duration(
        [Values("callTracer", "prestateTracer")] string tracer,
        [Values("debug_traceBlockByNumber", "debug_traceCall", "debug_traceBadBlock")] string method,
        [Values("bad", "5s")] string timeout)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        if (method == "debug_traceBadBlock") context.Blockchain.Container.Resolve<IBadBlockStore>().Insert(block);
        var tracerConfig = new { withLog = "yes", diffMode = "yes" };
        object selector = method == "debug_traceBlockByNumber" ? block.Number : block.Hash!;
        object[] Parameters(bool streamMode) => method == "debug_traceCall"
            ? [new { to = TestItem.AddressC.ToString(), gas = "0x186a0" }, "latest", new { tracer, tracerConfig, timeout, streamMode }]
            : [selector, new { tracer, tracerConfig, timeout, streamMode }];
        JToken buffered = JToken.Parse(await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, Parameters(false)));
        JToken streamed = JToken.Parse(await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, Parameters(true)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)buffered["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), buffered.ToString());
            Assert.That((int?)streamed["error"]?["code"], Is.EqualTo((int?)buffered["error"]?["code"]), streamed.ToString());
            Assert.That((string?)streamed["error"]?["message"], Does.Contain("cannot unmarshal").And.Not.Contain("time: invalid duration"));
        }
    }

    [Test]
    public async Task NativeStreamTimeout_Registered_constructor_failure_preserves_error_boundary(
        [Values("json", "format", "cancel")] string kind,
        [Values("bad", "5s")] string timeout)
    {
        string tracer = $"native-host-{kind}-{Guid.NewGuid():N}";
        Exception failure = kind switch
        {
            "json" => new JsonException("native host failure"),
            "format" => new FormatException("native host failure"),
            _ => new OperationCanceledException("native host failure")
        };
        int constructorCalls = 0;
        GethLikeNativeTracerFactory.RegisterTracer(tracer, (_, _, _, _) =>
        {
            constructorCalls++;
            throw failure;
        });
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        var options = new { tracer, timeout, streamMode = true };

        if (timeout == "5s")
        {
            using JsonRpcResponse response = await RpcTest.TestRequest(context.DebugRpcModule, "debug_traceBlockByNumber", block.Number, options);
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
            Assert.That(response.TryGetStreamableResult(out IStreamableResult? result) ? result : null,
                Is.InstanceOf<GethLikeTxTraceStreamingBlockResult>());
#pragma warning restore NUnit2045
            Assert.That(constructorCalls, Is.Zero, "the native constructor must remain deferred until the writer is consumed");

            JArray envelopes = JArray.Parse(await StreamToStringAsync(result!));
#pragma warning disable NUnit2045 // The collection shape must be checked before indexing or taking its first element.
            Assert.That(constructorCalls, Is.EqualTo(1));
#pragma warning restore NUnit2045
            Assert.That(envelopes, Has.Count.EqualTo(1));
            Assert.That((int?)envelopes[0]["errorCode"], Is.EqualTo(ErrorCodes.InternalError));
            Assert.That((string?)envelopes[0]["error"], Is.EqualTo("tracing failed: native host failure"));
            Assert.That(envelopes[0]["result"], Is.Null);
        }
        else
        {
            int expectedCode = kind switch
            {
                "json" => ErrorCodes.InvalidParams,
                "format" => ErrorCodes.InternalError,
                _ => ErrorCodes.Timeout
            };
            JToken response = JToken.Parse(await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber", block.Number, options));

            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)response["error"]?["code"], Is.EqualTo(expectedCode), response.ToString());
                Assert.That(response["result"], Is.Null);
                Assert.That(response.ToString(), Does.Not.Contain("time: invalid duration \"bad\""));
            }
        }
    }

    [Test]
    public async Task NativeStreamTimeout_Unselected_transactions_do_not_validate_bad_duration(
        [Values("empty", "unmatched")] string selection)
    {
        using Context context = await Context.Create();
        Block block = selection == "empty"
            ? await context.Blockchain.AddBlock()
            : await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        JToken response = JToken.Parse(await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber", block.Number,
            new { tracer = "noopTracer", timeout = "bad", streamMode = true, txHash = selection == "unmatched" ? TestItem.KeccakD : null }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["error"], Is.Null, response.ToString());
            Assert.That((JArray)response["result"]!, Is.Empty);
        }
    }

    private static IEnumerable<TestCaseData> NativeBooleanConfigCases()
    {
        foreach (string field in new[] { "onlyTopCall", "withLog", "diffMode", "includeEmpty" })
        {
            foreach ((string values, bool expected) in new (string, bool)[]
            {
                ("null", false), ("true,null", true), ("false,null", false),
                ("null,true", true), ("null,false", false), ("true,null,false", false),
                ("false,null,true", true), ("\"true\",null", true), ("\"false\",null", false)
            })
            {
                string[] members = values.Split(',');
                for (int i = 0; i < members.Length; i++) members[i] = $"\"{field}\":{members[i]}";
                string config = "{" + string.Join(',', members) + "}";
                yield return new TestCaseData(field, config, expected).SetName($"Native_boolean_config_{field}_{values}");
            }
            yield return new TestCaseData(field, $$$"""{"{{{field.ToUpperInvariant()}}}":true,"{{{field}}}":null,"unknown":{"nested":null}}""", true)
                .SetName($"Native_boolean_config_{field}_case_insensitive");
        }
    }

    [TestCaseSource(nameof(NativeBooleanConfigCases))]
    public async Task Debug_traceBlockByNumber_native_boolean_config_ignores_null(string field, string config, bool expected)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = false }).Build();
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        byte[] code = Prepare.EvmCode.Log(0, 0).Call(TestItem.AddressC, 30_000).STOP().Done;
        Block block = await chain.AddBlock(Build.A.Transaction.WithNonce(nonce).WithCode(code)
            .WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject);
        string tracer = field is "diffMode" or "includeEmpty" ? "prestateTracer" : "callTracer";
        async Task<JToken> Trace(string json)
        {
            string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByNumber", block.Number,
                new { tracer, tracerConfig = JsonSerializer.Deserialize<JsonElement>(json) });
            JToken result = JToken.Parse(response);
            Assert.That(result["error"], Is.Null, response);
            return result["result"]![0]!["result"]!;
        }

        JToken baseline = await Trace(expected ? $$"""{"{{field}}":true}""" : "{}");
        JToken actual = await Trace(config);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.DeepEquals(actual, baseline), Is.True, actual.ToString());
            Assert.That(actual["calls"] is not null, Is.EqualTo(field is not ("diffMode" or "includeEmpty") && !(field == "onlyTopCall" && expected)));
            Assert.That(actual["logs"] is not null, Is.EqualTo(field == "withLog" && expected));
            Assert.That(actual["pre"] is not null && actual["post"] is not null, Is.EqualTo(field == "diffMode" && expected));
        }
    }

    [Test]
    public async Task Debug_traceBlockByNumber_native_boolean_config_rejects_invalid_types(
        [Values("onlyTopCall", "withLog", "diffMode", "includeEmpty", "disableCode", "disableStorage")] string field,
        [Values("1", "[]", "{}", "\"invalid\"")] string value)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = false }).Build();
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        Block block = await chain.AddBlock(Build.A.Transaction.WithNonce(nonce).WithCode([0])
            .WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject);
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByNumber", block.Number,
            new
            {
                tracer = field is "onlyTopCall" or "withLog" ? "callTracer" : "prestateTracer",
                tracerConfig = JsonSerializer.Deserialize<JsonElement>($$"""{"{{field}}":{{value}}}"""),
                timeout = "0s"
            });
        JToken error = JToken.Parse(response)["error"]!;
#pragma warning disable NUnit2045 // The later assertion consumes or dereferences the value checked by the earlier guard, including through a constraint or conversion.
        Assert.That(error, Is.Not.Null, response);
#pragma warning restore NUnit2045
        Assert.That((string?)error["data"] ?? (string?)error["message"], Does.Contain("cannot unmarshal"), "native config errors remain top-level even with an expired timeout");
    }

    [Test]
    public async Task Debug_traceBlock_setup_failure_precedes_timeout_policy(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceBlock")] string method,
        [Values("0s", "-1s", "121s", "5s")] string timeout,
        [Values("error", "null", "primitive", "timeout-message")] string failure, [Values] bool mux)
    {
        using Context context = await Context.Create();
        DeadlineExecution clock = new();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        object selector = method switch
        {
            "debug_traceBlockByNumber" => block.Number,
            "debug_traceBlockByHash" => block.Hash!,
            _ => Rlp.Encode(block).ToHexString(true)
        };
        string thrown = failure switch { "null" => "null", "primitive" => "42", "timeout-message" => "Error('execution timeout')", _ => "Error('setup-before-timeout')" };
        string script = "{fault:function(){},setup:function(){throw " + thrown + ";},result:function(){return {};}}";
        Dictionary<string, object> options = new() { ["tracer"] = mux ? "muxTracer" : script, ["timeout"] = timeout };
        if (mux) options["tracerConfig"] = new Dictionary<string, object> { [script] = new { }, [script + " "] = new { } };
        IDebugRpcModule module = WithDeadlineClock(context.DebugRpcModule, clock);
        string response = await RpcTest.TestSerializedRequest(module, method, selector, options);
        JToken json = JToken.Parse(response);
        if (mux)
        {
            JToken? error = json["error"];
            Assert.That(error, Is.Not.Null, response);
            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)error["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)error["message"], Is.Not.Null.And.Not.Empty, response);
                Assert.That(json["result"], Is.Null, response);
                if (failure == "timeout-message") Assert.That((string?)error["message"], Is.EqualTo("Error: execution timeout"), response);
                else if (failure != "null")
                    Assert.That((string?)error["message"], Does.Contain(failure == "primitive" ? "42" : "setup-before-timeout"), response);
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(clock.Timers, Has.Count.EqualTo(1), "the first child uses the shared setup budget");
                Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
            }
            return;
        }
        Assert.That(json["error"], Is.Null, response);
        JArray traces = (JArray)json["result"]!;
        Assert.That(traces, Has.Count.EqualTo(block.Transactions.Length), response);
        for (int i = 0; i < traces.Count; i++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((string?)traces[i]["txHash"], Is.EqualTo(block.Transactions[i].Hash!.ToString()), response);
                Assert.That((string?)traces[i]["error"], Is.Not.Null.And.Not.Empty, response);
                if (failure == "timeout-message") Assert.That((string?)traces[i]["error"], Is.EqualTo("Error: execution timeout"), response);
                else if (failure != "null")
                    Assert.That((string?)traces[i]["error"], Does.Contain(failure == "primitive" ? "42" : "setup-before-timeout"), response);
                if (method == "debug_traceBlock") Assert.That(traces[i]["result"], Is.Null, response);
                else Assert.That(traces[i]["result"]?.Type, Is.EqualTo(JTokenType.Null), response);
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Timers, Has.Count.EqualTo(block.Transactions.Length), "each failed setup releases its own budget");
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    private static IEnumerable<TestCaseData> RawBlockTimeoutCases()
    {
        const string raw = "debug_traceBlock";
        const string noop = NativeNoopTracer.NoopTracer;
        const string invalidConfig = """{"diffMode":[]}""";
        const string nullConfig = """{"onlyTopCall":true,"onlyTopCall":null,"withLog":null}""";
        (string Selection, object Timeout, bool? Streaming, string? Tracer, string? Config, string Method, int? Code, string? Diagnostic)[] cases =
        [
            ("genesis", "5s", false, null, null, raw, ErrorCodes.InvalidInput, "genesis is not traceable"),
            ("genesis", "5s", true, null, null, raw, ErrorCodes.InvalidInput, "genesis is not traceable"),
            ("genesis", "5s", false, noop, null, raw, ErrorCodes.InvalidInput, "genesis is not traceable"),
            ("decode", "5s", false, null, null, raw, ErrorCodes.InvalidInput, "could not decode block: rlp: too few elements for types.extblock"),
            ("decode", "5s", true, null, null, raw, ErrorCodes.InvalidInput, "could not decode block: rlp: too few elements for types.extblock"),
            ("empty", "5s", false, null, null, raw, null, null),
            ("empty", "5s", true, null, null, raw, null, null),
            ("decode", "bad", null, noop, null, raw, ErrorCodes.InvalidInput, "could not decode block: rlp: too few elements for types.extblock"),
            ("genesis", "bad", null, noop, null, raw, ErrorCodes.InvalidInput, "genesis is not traceable"),
            ("empty", "bad", null, noop, null, raw, null, null),
            ("nonempty", "bad", false, "muxTracer", "{}", raw, ErrorCodes.InvalidInput, "time: invalid duration"),
            ("empty", "bad", false, "muxTracer", "{}", raw, null, null),
            ("unmatched", "bad", false, "muxTracer", "{}", raw, null, null),
            ("nonempty", "5s", false, "muxTracer", "{}", raw, null, null),
            ("nonempty", "5", false, "muxTracer", "{}", raw, null, null),
            ("nonempty", "bad", false, "muxTracer", "{\"prestateTracer\":{\"diffMode\":[]}}", raw, ErrorCodes.InvalidInput, "cannot unmarshal"),
            ("nonempty", "bad", null, noop, null, raw, ErrorCodes.InvalidInput, "time: invalid duration"),
            ("nonempty", "bad", null, "prestateTracer", invalidConfig, raw, ErrorCodes.InvalidInput, "cannot unmarshal"),
            ("nonempty", "5s", null, "prestateTracer", invalidConfig, raw, ErrorCodes.InvalidInput, "cannot unmarshal"),
            ("nonempty", "5s", null, noop, null, raw, null, null),
            ("nonempty", "bad", null, "callTracer", nullConfig, raw, ErrorCodes.InvalidInput, "time: invalid duration"),
            ("nonempty", "5s", null, "callTracer", nullConfig, raw, null, null),
            ("nonempty", 7, null, noop, null, raw, ErrorCodes.InvalidParams, null),
            ("nonempty", new string('x', 65), null, noop, null, raw, ErrorCodes.InvalidParams, null),
            ("nonempty", "bad", null, noop, null, "debug_traceTransactionInBlockByHash", ErrorCodes.InvalidInput, "time: invalid duration"),
            ("nonempty", "bad", false, null, null, raw, ErrorCodes.InvalidInput, "time: invalid duration"),
            ("nonempty", "bad", true, null, null, raw, ErrorCodes.InvalidInput, "time: invalid duration"),
            ("nonempty", "5s", false, null, null, raw, null, null),
            ("nonempty", "5s", true, null, null, raw, null, null),
            ("empty", "bad", false, null, null, raw, null, null),
            ("empty", "bad", true, null, null, raw, null, null),
            ("unmatched", "bad", false, null, null, raw, null, null),
            ("unmatched", "bad", true, null, null, raw, null, null),
            ("decode", "bad", false, null, null, raw, ErrorCodes.InvalidInput, "could not decode block: rlp: too few elements for types.extblock"),
            ("decode", "bad", true, null, null, raw, ErrorCodes.InvalidInput, "could not decode block: rlp: too few elements for types.extblock")
        ];
        int index = 0;
        foreach ((string selection, object timeout, bool? streaming, string? tracer, string? config, string method, int? code, string? diagnostic) in cases)
        {
            Dictionary<string, object?> options = new() { ["timeout"] = timeout, ["tracer"] = tracer };
            if (streaming is { } streamMode) options["streamMode"] = streamMode;
            if (config is not null) options["tracerConfig"] = JsonSerializer.Deserialize<JsonElement>(config);
            if (selection == "unmatched") options["txHash"] = TestItem.KeccakD;
            yield return new TestCaseData(selection, method, options, code, diagnostic)
                .SetName($"RawBlockTimeout_{index++}_{selection}_{method}");
        }
    }

    [TestCaseSource(nameof(RawBlockTimeoutCases))]
    public async Task Debug_traceBlock_timeout_validation_preserves_fail_fast_errors_and_valid_traces(
        string selection, string method, Dictionary<string, object?> options, int? expectedCode, string? diagnostic)
    {
        using Context context = await Context.Create();
        Block block = selection switch
        {
            "genesis" => context.Blockchain.BlockTree.FindBlock(context.Blockchain.BlockTree.Genesis!.Hash!)!,
            "empty" => await context.Blockchain.AddBlock(),
            _ => await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain))
        };
        string input = selection == "decode" ? "0xc0" : Rlp.Encode(block).ToHexString(true);
        object[] parameters = method == "debug_traceTransactionInBlockByHash"
            ? [input, block.Transactions[0].Hash!, options] : [input, options];
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);
        JToken json = JToken.Parse(response);
        if (expectedCode is not null)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(expectedCode), response);
                Assert.That(json["result"], Is.Null, response);
                if (diagnostic is not null) Assert.That(json["error"]?.ToString(), Does.Contain(diagnostic), response);
            }
        }
        else
        {
            Assert.That(json["error"], Is.Null, response);
            JArray traces = (JArray)json["result"]!;
            Assert.That(traces, Has.Count.EqualTo(selection == "unmatched" ? 0 : block.Transactions.Length), response);
            for (int i = 0; i < traces.Count; i++)
                Assert.That((string?)traces[i]["txHash"], Is.EqualTo(block.Transactions[i].Hash!.ToString()), response);
        }
    }

    private static IEnumerable<TestCaseData> BlockTimeoutPrecedenceCases()
    {
        foreach (string method in new[] { "debug_traceBlockByNumber", "debug_traceBlockByHash" })
        {
            yield return new TestCaseData(false, "\"bad\"", "lookup", method);
            yield return new TestCaseData(false, "\"5s\"", "lookup", method);
            yield return new TestCaseData(true, "\"bad\"", "constructor", method);
            yield return new TestCaseData(true, "\"5s\"", "constructor", method);
            yield return new TestCaseData(false, "7", "type", method);
        }
        yield return new TestCaseData(false, "\"bad\"", "lookup-tx", "debug_traceTransaction");
        yield return new TestCaseData(false, "\"bad\"", "lookup", "debug_intermediateRoots");
        yield return new TestCaseData(false, "7", "type", "debug_intermediateRoots");
        yield return new TestCaseData(false, JsonSerializer.Serialize(new string('x', 65)), "type", "debug_intermediateRoots");
    }

    [Test]
    public async Task Debug_traceBlockByNumber_rejects_non_object_options([Values("17", "[]", "\"bad\"", "true")] string optionsJson)
    {
        using Context context = await Context.Create();
        using JsonDocument options = JsonDocument.Parse(optionsJson);

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber",
            context.Blockchain.BlockTree.Head!.Number, options.RootElement);

        Assert.That((int?)JToken.Parse(response)["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidParams), response);
    }

    [Test]
    public async Task Debug_traceBlockByNumber_null_boolean_preserves_trace_output(
        [Values("disableStorage", "disableStack", "enableMemory", "enableReturnData")] string property,
        [Values] bool enabled, [Values] bool streamMode, [Values] bool nullFirst)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        string members = $"\"limit\":1000,\"streamMode\":{streamMode.ToString().ToLowerInvariant()},\"{property}\":{enabled.ToString().ToLowerInvariant()}";
        using JsonDocument baselineOptions = JsonDocument.Parse("{" + members + "}");
        using JsonDocument nullOptions = JsonDocument.Parse(nullFirst
            ? $"{{\"{property}\":null," + members + "}"
            : "{" + members + $",\"{property}\":null" + "}");

        string expected = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber", block.Number, baselineOptions.RootElement);
        string actual = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber", block.Number, nullOptions.RootElement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(expected)["error"], Is.Null, expected);
            Assert.That(JToken.DeepEquals(JToken.Parse(actual), JToken.Parse(expected)), Is.True, actual);
        }
    }

    [Test]
    public async Task Debug_traceBlockByNumber_unavailable_tag_returns_lookup_error(
        [Values("pending", "safe", "finalized")] string tag,
        [Values] bool streamMode, [Values(null, "unknownTracer")] string? tracer)
    {
        string message = tag == "pending" ? "pending block is not available" : $"{tag} block not found";
        using Context context = await Context.Create();
        await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        context.Blockchain.BlockTree.ForkChoiceUpdated(null, null);

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber",
            tag, new { tracer, streamMode });
        JToken json = JToken.Parse(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["result"], Is.Null, response);
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo(message), response);
        }
    }

    [Test]
    public async Task Debug_traceBlockByNumber_available_tag_matches_number_and_sibling_traces(
        [Values("latest", "safe", "finalized", "earliest")] string tag,
        [Values] bool streamMode, [Values(null, "callTracer")] string? tracer)
    {
        using Context context = await Context.Create();
        Block selected = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        await context.Blockchain.AddBlock([]);
        context.Blockchain.BlockTree.ForkChoiceUpdated(selected.Hash, selected.Hash);
        context.Blockchain.BlockTree.UpdateLowestServedBlock(selected.Number);
        Block expected = tag == "latest" ? context.Blockchain.BlockTree.Head! : selected;
        object options = new { tracer, streamMode };

        JToken baseline = JToken.Parse(await RpcTest.TestSerializedRequest(context.DebugRpcModule,
            "debug_traceBlockByNumber", expected.Number, options));
        Assert.That(baseline["error"], Is.Null, baseline.ToString());
        JToken actual = JToken.Parse(await RpcTest.TestSerializedRequest(context.DebugRpcModule,
            "debug_traceBlockByNumber", tag, options));
        JToken byHash = JToken.Parse(await RpcTest.TestSerializedRequest(context.DebugRpcModule,
            "debug_traceBlockByHash", expected.Hash!, options));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(baseline).Using(JToken.EqualityComparer));
            Assert.That(byHash, Is.EqualTo(baseline).Using(JToken.EqualityComparer));
        }
        if (expected.Transactions.Length > 0)
        {
            JToken transaction = JToken.Parse(await RpcTest.TestSerializedRequest(context.DebugRpcModule,
                "debug_traceTransaction", expected.Transactions[0].Hash!, options));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(transaction["error"], Is.Null, transaction.ToString());
                Assert.That(transaction["result"], Is.EqualTo(baseline["result"]![0]!["result"]).Using(JToken.EqualityComparer));
            }
        }
    }

    [Test]
    public async Task Debug_traceBlockByNumber_streaming_matches_buffered_output([Values] bool enableMemory)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));

        string buffered = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber", block.Number,
            new { enableMemory, enableReturnData = true, streamMode = false });
        string streamed = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber", block.Number,
            new { enableMemory, enableReturnData = true, streamMode = true });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(buffered)["error"], Is.Null, buffered);
            Assert.That(JToken.DeepEquals(JToken.Parse(streamed), JToken.Parse(buffered)), Is.True, streamed);
        }
    }

    [TestCaseSource(nameof(BlockTimeoutPrecedenceCases))]
    public async Task Debug_traceBlock_orders_lookup_and_constructor_before_semantic_timeout(
        bool retainedBlock, string timeoutJson, string expected, string method)
    {
        using Context context = await Context.Create();
        if (retainedBlock)
            await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));

        ulong blockNumber = context.Blockchain.BlockTree.Head!.Number + (retainedBlock ? 0UL : 1UL);
        JsonElement timeout = JsonSerializer.Deserialize<JsonElement>(timeoutJson);
        string tracer = retainedBlock ? "unknownTracer" : NativeNoopTracer.NoopTracer;
        object selector = method == "debug_traceBlockByNumber" ? blockNumber
            : retainedBlock ? context.Blockchain.BlockTree.Head!.Hash! : TestItem.KeccakD;
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector,
            new Dictionary<string, object> { ["tracer"] = tracer, ["timeout"] = timeout });
        JToken json = JToken.Parse(response);

        if (expected == "type")
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidParams), response);
            return;
        }

        if (expected == "lookup-tx")
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.ResourceNotFound), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo("transaction not found"), response);
                Assert.That(json["result"], Is.Null, response);
            }
            return;
        }

        if (expected == "lookup")
        {
            string message = method switch
            {
                "debug_traceBlockByNumber" => $"block #{blockNumber} not found",
                "debug_traceBlockByHash" or "debug_intermediateRoots" => $"block {selector} not found",
                _ => throw new ArgumentOutOfRangeException(nameof(method), method, null)
            };
            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.ResourceNotFound), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo(message), response);
                Assert.That(json["result"], Is.Null, response);
            }
            return;
        }

        Assert.That(json["error"], Is.Null, response);
        JArray traces = (JArray)json["result"]!;
        Assert.That(traces, Has.Count.EqualTo(context.Blockchain.BlockTree.Head!.Transactions.Length));
        for (int i = 0; i < traces.Count; i++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((string?)traces[i]["txHash"], Is.EqualTo(context.Blockchain.BlockTree.Head.Transactions[i].Hash!.ToString()));
                Assert.That((string?)traces[i]["error"], Does.Contain("unknownTracer"));
                Assert.That(traces[i]["result"]?.Type, Is.EqualTo(JTokenType.Null));
            }
        }
    }

    [Test]
    public async Task Debug_traceBlock_rejects_oversized_timeout_tokens_before_lookup(
        [Values("valid", "malformed")] string kind,
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method)
    {
        using Context context = await Context.Create();
        string timeout = kind == "valid" ? new string('0', 64) + "1s" : new string('x', 65);
        object selector = method == "debug_traceBlockByNumber" ? context.Blockchain.BlockTree.Head!.Number + 1 : TestItem.KeccakD;
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method,
            selector, new { tracer = NativeNoopTracer.NoopTracer, timeout });

        Assert.That((int?)JToken.Parse(response)["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidParams), response);
    }

    private static IEnumerable<TestCaseData> BlockTimeoutRouteCases()
    {
        foreach (string method in new[] { "debug_traceBlockByNumber", "debug_traceBlockByHash" })
        {
            foreach (string scenario in new[] { "native", "javascript", "empty-native", "empty-javascript", "javascript-valid", "native-null-config", "native-null-config-valid" })
                foreach (bool streamMode in new[] { false, true })
                    yield return new TestCaseData(scenario, streamMode, scenario.EndsWith("-valid", StringComparison.Ordinal) ? "valid" : "bad", method);
            foreach (string scenario in new[] { "opcode", "empty-opcode", "unmatched-opcode" })
                foreach (string duration in new[] { "bad", "valid", "type", "oversized" })
                    foreach (bool streamMode in new[] { false, true })
                        yield return new TestCaseData(scenario, streamMode, duration, method);
        }
        foreach (string scenario in new[] { "native", "javascript", "empty-native", "empty-javascript" })
            foreach (bool streamMode in new[] { false, true })
                yield return new TestCaseData(scenario, streamMode, "bad", "debug_traceBlock");
    }

    [TestCaseSource(nameof(BlockTimeoutRouteCases))]
    public async Task Debug_traceBlock_defers_timeout_per_transaction_without_changing_routes(string scenario, bool streamMode, string duration, string method) =>
        await AssertBlockTimeoutRoute(scenario, streamMode, duration, method, "bad");

    [TestCase("native", false)]
    [TestCase("opcode", false)]
    [TestCase("opcode", true)]
    [TestCase("javascript", false)]
    [TestCase("empty-native", false)]
    [TestCase("empty-opcode", true)]
    [TestCase("empty-javascript", false)]
    [TestCase("unmatched-opcode", false)]
    [TestCase("unmatched-opcode", true)]
    [TestCase("javascript-valid", false)]
    [TestCase("native-null-config", false)]
    [TestCase("native-null-config-valid", false)]
    [TestCase("native", false, "2562047.788015215502222222h")]
    [TestCase("opcode", false, "2562047.788015215502222222h")]
    [TestCase("opcode", true, "2562047.788015215502222222h")]
    [TestCase("empty-native", false, "2562047.788015215502222222h")]
    [TestCase("empty-opcode", true, "2562047.788015215502222222h")]
    public async Task Debug_traceBlockByNumber_defers_timeout_per_transaction_without_changing_routes(string scenario, bool streamMode, string timeout = "bad") =>
        await AssertBlockTimeoutRoute(scenario, streamMode, scenario.EndsWith("-valid", StringComparison.Ordinal) ? "valid" : "bad",
            "debug_traceBlockByNumber", timeout);

    private static async Task AssertBlockTimeoutRoute(string scenario, bool streamMode, string duration, string method, string timeout)
    {
        using Context context = await Context.Create();
        bool empty = scenario.StartsWith("empty", StringComparison.Ordinal);
        bool unmatched = scenario.StartsWith("unmatched", StringComparison.Ordinal);
        Block block = empty
            ? await context.Blockchain.AddBlock()
            : await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        bool valid = duration == "valid";
        Dictionary<string, object> options = new()
        {
            ["timeout"] = duration switch { "valid" => "5s", "type" => 7, "oversized" => new string('x', 65), _ => timeout },
            ["streamMode"] = streamMode
        };
        if (unmatched) options["txHash"] = TestItem.KeccakD;
        if (scenario.Contains("native", StringComparison.Ordinal)) options["tracer"] = NativeNoopTracer.NoopTracer;
        if (scenario.Contains("javascript", StringComparison.Ordinal))
            options["tracer"] = "{fault:function(){},result:function(){return {};}}";
        if (scenario.StartsWith("native-null-config", StringComparison.Ordinal))
        {
            options["tracer"] = "callTracer";
            options["tracerConfig"] = JsonSerializer.Deserialize<JsonElement>("""{"onlyTopCall":true,"onlyTopCall":null,"withLog":null}""");
        }

        object selector = method switch
        {
            "debug_traceBlockByNumber" => block.Number,
            "debug_traceBlockByHash" => block.Hash!,
            _ => Rlp.Encode(block).ToHexString(true)
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector, options);
        JToken json = JToken.Parse(response);
        if (duration is "type" or "oversized")
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidParams), response);
                Assert.That(json["result"], Is.Null, response);
            }
        }
        else if (empty || unmatched)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That((json["result"] as JArray)?.Count, Is.Zero, response);
            }
        }
        else if (scenario == "javascript")
        {
            Assert.That(json["error"], Is.Null, response);
            JArray traces = (JArray)json["result"]!;
            Assert.That(traces, Has.Count.EqualTo(block.Transactions.Length));
            foreach (JToken trace in traces)
                Assert.That((string?)trace["error"], Does.Contain($"time: invalid duration \"{timeout}\""), response);
        }
        else if (valid)
        {
            Assert.That(json["error"], Is.Null, response);
            JArray traces = (JArray)json["result"]!;
            Assert.That(traces, Has.Count.EqualTo(block.Transactions.Length), response);
            for (int i = 0; i < traces.Count; i++)
                Assert.That((string?)traces[i]["txHash"], Is.EqualTo(block.Transactions[i].Hash!.ToString()), response);
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That(json["result"], Is.Null, response);
                Assert.That((string?)json["error"]?["message"], Does.Contain($"time: invalid duration \"{timeout}\""), response);
            }
        }
    }

    private static IEnumerable<TestCaseData> BlockJavaScriptRecoveryCases()
    {
        (string Failure, int FailAt, int? SelectedAt)[] cases =
        [
            ("result", 0, null),
            ("result", 1, null),
            ("result", 2, null),
            ("null", 0, null),
            ("undefined", 0, null),
            ("42", 0, null),
            ("step", 0, null),
            ("enter", 0, null),
            ("fault", 0, null),
            ("fault", 1, null),
            ("exit", 0, null),
            ("exit", 1, null),
            ("postStep", 0, null),
            ("postStep", 1, null),
            ("precedence", 0, null),
            ("precedence", 1, null),
            ("stack-input", 0, null),
            ("stack-input", 1, null),
            ("slice-input", 0, null),
            ("slice-input", 1, null),
            ("uint-input", 0, null),
            ("uint-input", 1, null),
            ("slice-padding", 0, null),
            ("slice-padding", 1, null),
            ("cyclic", 0, null),
            ("cyclic", 1, null),
            ("deep", 2, null),
            ("setup", -1, null),
            ("missing", -1, null),
            ("noncallable", -1, null),
            ("unknown", -1, null),
            ("syntax", -1, null),
            ("result", 1, 1),
            ("step", 2, 2),
            ("result", 0, 1),
            ("unknown", -1, 2),
            ("result", 0, -1)
        ];

        yield return new TestCaseData("debug_traceBlockByNumber", "setup-timeout", -1, null);
        yield return new TestCaseData("debug_traceBlockByNumber", "missing-timeout", -1, null);
        foreach (string method in new[] { "debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceBlock" })
        {
            foreach ((string failure, int failAt, int? selectedAt) in cases)
            {
                string? scenario = (failure, failAt, selectedAt) switch
                {
                    ("result", 1, 1) => "txHash_recovers_middle_result_failure",
                    ("step", 2, 2) => "txHash_recovers_last_step_failure",
                    ("result", 0, 1) => "txHash_selected_success_keeps_canonical_index_and_state",
                    ("unknown", -1, 2) => "txHash_reports_constructor_failure_for_selected_transaction",
                    ("result", 0, -1) => "unknown_txHash_returns_no_trace",
                    _ => null
                };
                TestCaseData testCase = new(method, failure, failAt, selectedAt);
                yield return scenario is null ? testCase : testCase.SetName($"{nameof(Debug_traceBlock_recovers_js_errors_without_replaying_prefixes)}_{method}_{scenario}");
            }
        }
    }

    [TestCaseSource(nameof(BlockJavaScriptRecoveryCases))]
    public async Task Debug_traceBlock_recovers_js_errors_without_replaying_prefixes(
        string method, string failure, int failAt, int? selectedAt)
    {
        JsRecoveryObservations observations = new();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableInlineJsTracers = true, EnableTracingStreamMode = false })
            .Build(builder => builder.AddSingleton(observations).AddDecorator<ITransactionProcessor, JsRecoveryProcessor>());
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        byte[] runtime = Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD).PushData(1).Op(Instruction.ADD)
            .PushData(0).Op(Instruction.SSTORE).STOP().Done;
        await chain.AddBlock(Build.A.Transaction.WithNonce(nonce).WithCode(Prepare.EvmCode.ForInitOf(runtime).Done)
            .WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject);
        Address contract = observations.Contract = ContractAddress.From(TestItem.AddressB, nonce);
        ulong firstNonce = nonce + 1;
        Address failingWrapper = ContractAddress.From(TestItem.AddressB, firstNonce + (ulong)Math.Max(failAt, 0));
        ulong failingExecutionNonce = firstNonce + (ulong)Math.Max(failAt, 0) + 1;
        byte[] call = Prepare.EvmCode.Call(contract, 100_000).STOP().Done;
        byte[] faultingCall = Prepare.EvmCode.Call(contract, 100_000).Op(Instruction.INVALID).Done;
        Transaction[] transactions = Enumerable.Range(0, 3).Select(index => Build.A.Transaction.WithNonce(firstNonce + (ulong)index)
            .WithCode(failure == "fault" && index == failAt ? faultingCall : call).WithValue((UInt256)(index + 1)).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject).ToArray();
        Block block = await chain.AddBlock(transactions);
        Assert.That(block.Transactions, Has.Length.EqualTo(3));
        string resultBody = $$"""
            return {index:ctx.txIndex,storage:toHex(db.getState(toAddress('{{contract}}'),toWord('0x0'))),
                    nonce:db.getNonce(ctx.from),balance:db.getBalance(ctx.from).toString()};
            """;
        string baselineTracer = "{fault:function(){},result:function(ctx,db){" + resultBody + "}}";
        observations.Enabled = true;
        string baselineJson = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByHash", block.Hash!, new { tracer = baselineTracer });
        JToken baseline = JToken.Parse(baselineJson);
        Assert.That(baseline["error"], Is.Null, baselineJson);
        JsRecoveryState[] expectedStates = observations.States.ToArray();
        Assert.That(expectedStates, Has.Length.EqualTo(3));
        UInt256[] expectedStorage = Enumerable.Range(0, 3)
            .Select(index => (UInt256)(index + 1 - (failure == "fault" && index >= failAt ? 1 : 0))).ToArray();
        Assert.That(expectedStates.Select(state => state.Storage), Is.EqualTo(expectedStorage));
        observations.States.Clear();
        string? invalidRead = failure switch
        {
            "stack-input" => "log.stack.peek(-1)",
            "slice-input" => "log.memory.slice(-1,1)",
            "uint-input" => "log.memory.getUint(-1)",
            "slice-padding" => "log.memory.slice(0,1048577)",
            _ => null
        };
        string tracer = failure switch
        {
            "result" => "{fault:function(){},result:function(ctx,db){if(ctx.txIndex===" + failAt + ")throw Error('result failure');" + resultBody + "}}",
            "null" or "undefined" or "42" => "{fault:function(){},result:function(ctx,db){if(ctx.txIndex===" + failAt + ")throw " + failure + ";" + resultBody + "}}",
            "cyclic" => "{fault:function(){},result:function(ctx,db){if(ctx.txIndex===" + failAt + "){var o={index:ctx.txIndex};o.self=o;return o;}" + resultBody + "}}",
            "deep" => "{fault:function(){},result:function(ctx,db){if(ctx.txIndex===" + failAt + "){var o=1;for(var i=0;i<5000;i++)o=[o];return o;}" + resultBody + "}}",
            "step" or "postStep" => "{fault:function(){}," + failure + ":function(log,db){if(db.getNonce(toAddress('" + TestItem.AddressB + "'))===" + failingExecutionNonce + ")throw Error('" + failure + " failure');},result:function(ctx,db){" + resultBody + "}}",
            "enter" => "{fault:function(){},enter:function(frame){if(toHex(frame.getFrom())===toHex(toAddress('" + failingWrapper + "')))throw Error('enter failure');},exit:function(){},result:function(ctx,db){" + resultBody + "}}",
            "exit" => "{fault:function(){},enter:function(frame){this.fail=toHex(frame.getFrom())===toHex(toAddress('" + failingWrapper + "'));},exit:function(){if(this.fail)throw Error('exit failure');},result:function(ctx,db){" + resultBody + "}}",
            "fault" => "{fault:function(){throw Error('fault failure');},result:function(ctx,db){" + resultBody + "}}",
            "precedence" => "{fault:function(){throw Error('later fault failure');},enter:function(){},exit:function(){if(this.fail)throw Error('later exit failure');},step:function(log,db){if(this.fail)throw Error('later step failure');if(db.getNonce(toAddress('" + TestItem.AddressB + "'))===" + failingExecutionNonce + "){this.fail=true;throw Error('first failure');}},result:function(ctx,db){if(this.fail)throw Error('later result failure');" + resultBody + "}}",
            _ when invalidRead is not null => "{fault:function(){},step:function(log,db){if(db.getNonce(toAddress('" + TestItem.AddressB + "'))===" + failingExecutionNonce + "){try{" + invalidRead + ";}catch(e){}throw Error('input abort was swallowed');}},result:function(ctx,db){" + resultBody + "}}",
            "setup" or "setup-timeout" => "{fault:function(){},setup:function(){throw Error('setup failure');},result:function(){return {};}}",
            "missing" or "missing-timeout" => "{fault:function(){}}",
            "noncallable" => "{fault:function(){},result:42}",
            "unknown" => "unknown-js-tracer",
            _ => "{result:}"
        };
        Hash256 selectedHash = selectedAt >= 0 ? block.Transactions[selectedAt.Value].Hash! : TestItem.KeccakA;
        object traceOptions = selectedAt is null ? new { tracer } : new { tracer, txHash = selectedHash };
        bool immediateSetupFailure = failure is "setup-timeout" or "missing-timeout";
        if (immediateSetupFailure) traceOptions = new { tracer, timeout = "0s", streamMode = false };
        IDebugRpcModule module = immediateSetupFailure ? WithDeadlineClock(chain.DebugRpcModule, new DeadlineExecution()) : chain.DebugRpcModule;
        object blockSelector = method switch
        {
            "debug_traceBlockByHash" => block.Hash!,
            "debug_traceBlock" => Rlp.Encode(block),
            _ => block.Number
        };
        string response = await RpcTest.TestSerializedRequest(module, method, blockSelector, traceOptions);
        JToken actual = JToken.Parse(response);
        Assert.That(actual["error"], Is.Null, response);
        JArray entries = (JArray)actual["result"]!;
        JsRecoveryState[] observedStates = observations.States.ToArray();
        JsRecoveryState[] replayedStates = selectedAt >= 0 ? expectedStates[..(selectedAt.Value + 1)] : expectedStates;
        int expectedCount = selectedAt is null ? 3 : selectedAt >= 0 ? 1 : 0;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries, Has.Count.EqualTo(expectedCount));
            Assert.That(observedStates, Is.EqualTo(replayedStates), selectedAt is null
                ? "each transaction executes once with canonical storage, nonce and balance"
                : "each executed transaction uses canonical storage, nonce and balance");
        }
        for (int index = 0; index < entries.Count; index++)
        {
            int transactionIndex = selectedAt ?? index;
            using (Assert.EnterMultipleScope())
            {
                Assert.That((string?)entries[index]["txHash"], Is.EqualTo(block.Transactions[transactionIndex].Hash!.ToString()));
                if (failAt < 0 || transactionIndex == failAt)
                {
                    Assert.That((string?)entries[index]["error"], Is.Not.Null.And.Not.Empty, response);
                    if (method == "debug_traceBlock") Assert.That(entries[index]["result"], Is.Null, response);
                    else Assert.That(entries[index]["result"]?.Type, Is.EqualTo(JTokenType.Null), response);
                    if (immediateSetupFailure)
                        Assert.That((string?)entries[index]["error"], Does.Contain(failure == "setup-timeout" ? "setup failure" : "trace object must expose a function result()").And.Not.Contain("execution timeout"));
                    if (invalidRead is not null)
                    {
                        string expectedError = failure switch
                        {
                            "stack-input" => "tracer accessed out of bound stack",
                            "slice-padding" => "reached limit for padding memory slice",
                            _ => "tracer accessed out of bound memory"
                        };
                        Assert.That((string?)entries[index]["error"], Does.Contain(expectedError).And.Not.Contain("input abort was swallowed"));
                    }
                    if (failure is "fault" or "exit" or "postStep" or "precedence")
                        Assert.That((string?)entries[index]["error"], Does.Contain(failure == "precedence" ? "first failure" : failure + " failure"));
                    if (failure is "cyclic" or "deep")
                        Assert.That((string?)entries[index]["error"], Is.EqualTo(JavaScriptResultDepthError), response);
                }
                else Assert.That(JToken.DeepEquals(entries[index], baseline["result"]![transactionIndex]), Is.True, response);
            }
        }
        if (selectedAt is not null) return;

        observations.Enabled = false;
        string legacy = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceTransaction",
            block.Transactions[Math.Max(failAt, 0)].Hash!, new { tracer });
        Assert.That(JToken.Parse(legacy)["error"], Is.Not.Null, "single-transaction tracing retains its existing error behavior");
        string native = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, blockSelector,
            new { tracer = "callTracer", tracerConfig = new { onlyTopCall = "not-a-boolean" } });
        Assert.That(JToken.Parse(native)["error"], Is.Not.Null, "native tracer failures remain top-level");
    }

    [Test]
    public async Task JavaScript_log_input_errors_are_uncatchable_only_in_capture_mode(
        [Values("stack.peek(-1)", "stack.peek(2147483647)", "memory.slice(-1,1)", "memory.slice(1,0)",
            "memory.getUint(-1)", "memory.getUint(0)", "memory.getUint(2147483647)")] string read, [Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},step:function(log){try{log." + read + ";}catch(e){this.caught=true;}},result:function(){return this.caught===true;}}", capture);
        tracer.SetOperationStack(default);
        using GethLikeTxTrace result = tracer.BuildResult();
        if (capture) Assert.That(result.TraceError, Does.Contain("tracer accessed out of bound"));
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TraceError, Is.Null);
                Assert.That(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions), Is.EqualTo("true"));
            }
        }
    }

    [Test]
    public async Task JavaScript_log_valid_bounds_preserve_values([Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        string equalBounds = capture
            ? "if(log.memory.slice(-1,-1).length!==0 || log.memory.slice(2147483648,2147483648).length!==0)throw Error('equal bounds');"
            : "";
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain, """
            {fault:function(){},step:function(log){
                if(log.stack.peek(0).toString()!=='3' || log.memory.getUint(0).toString()!=='7')throw Error('word');
                if(log.memory.slice(0,32).length!==32 || log.memory.slice(32,33)[0]!==0 || log.memory.slice(0,0).length!==0)throw Error('slice');
            """ + equalBounds + "},result:function(){return true;}}", capture);
        byte[] memory = new byte[32];
        memory[^1] = 7;
        byte[] stack = new byte[32];
        stack[^1] = 3;
        tracer.SetOperationMemory(new TraceMemory(32, memory));
        tracer.SetOperationStack(new TraceStack(stack));
        using GethLikeTxTrace result = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TraceError, Is.Null);
            Assert.That(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions), Is.EqualTo("true"));
        }
    }

    [TestCase(0, 0, 0)]
    [TestCase(0, 0, 1)]
    [TestCase(32, 32, 0)]
    [TestCase(32, 32, 1)]
    [TestCase(32, 0, 0)]
    [TestCase(32, 0, 1)]
    [TestCase(32, 16, 0)]
    [TestCase(32, 16, 1)]
    public async Task JavaScript_log_memory_padding_limit(int memorySize, int backingSize, int excess)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        int end = memorySize + MemorySizes.MiB + excess;
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},step:function(log){this.first=log.memory.slice(0,1)[0];this.bytes=log.memory.slice(" + (end - 1) + "," + end + ");},result:function(){return {length:this.bytes.length,first:this.first,last:this.bytes[0]};}}");
        byte[] memory = new byte[backingSize];
        if (backingSize != 0) memory[0] = 7;
        tracer.SetOperationMemory(new TraceMemory((ulong)memorySize, memory));
        tracer.SetOperationStack(default);
        using GethLikeTxTrace result = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            if (excess != 0)
            {
                Assert.That(result.TraceError, Is.EqualTo("reached limit for padding memory slice: 1048577"));
                Assert.That(result.CustomTracerResult, Is.Null);
            }
            else
            {
                Assert.That(result.TraceError, Is.Null);
                JToken payload = JToken.Parse(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions));
                Assert.That((int?)payload["length"], Is.EqualTo(1));
                Assert.That((int?)payload["first"], Is.EqualTo(backingSize == 0 ? 0 : 7));
                Assert.That((int?)payload["last"], Is.EqualTo(0));
            }
        }
    }

    [Test]
    public async Task JavaScript_log_word_reads_use_logical_memory_size(
        [Values(MemorySizes.MiB - 32, MemorySizes.MiB)] int offset, [Values(0, 32)] int backingSize)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},step:function(log){this.word=log.memory.getUint(" + offset + ").toString();},result:function(){return this.word;}}");
        tracer.SetOperationMemory(new TraceMemory((ulong)offset + EvmPooledMemory.WordSize, new byte[backingSize]));
        tracer.SetOperationStack(default);
        using GethLikeTxTrace result = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TraceError, Is.Null);
            Assert.That(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions), Is.EqualTo("\"0\""));
        }
    }

    [Test]
    public async Task JavaScript_public_interrupt_escapes_full_tracer_recovery(
        [Values] bool inputError, [Values("throw Error('later JS failure');", "throw null;", "return 1;")] string completion)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        bool actionCompleted = false;
        Action interrupt = () =>
        {
            if (inputError) engine.AbortInput("invalid API input");
            engine.Interrupt();
            actionCompleted = true;
        };
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(action){globalThis.interruptForTest=action;}}"))
            installer.InvokeMethod("install", interrupt);
        using GethLikeJavaScriptTxTracer txTracer = CreateTracer(engine, chain,
            "{fault:function(){},result:function(){interruptForTest();" + completion + "}}");
        Transaction transaction = Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject;
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        List<GethLikeTxTrace> completed = [];
        inner.StartNewTxTrace(transaction).Returns(txTracer);
        inner.BuildResult().Returns(completed);
        inner.When(tracer => tracer.EndTxTrace()).Do(_ => completed.Add(txTracer.BuildResult()));
        using RecoveringJavaScriptBlockTracer tracer = new(() => inner, null);
        tracer.StartNewBlockTrace(Build.A.Block.WithTransactions(transaction).TestObject);
        using ITxTracer active = tracer.StartNewTxTrace(transaction);
        ScriptInterruptedException failure = Assert.Throws<ScriptInterruptedException>(() => tracer.EndTxTrace())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actionCompleted, Is.True, "both requests must be recorded before returning to JS");
            Assert.That(JavaScriptTraceFailure.IsRecoverable(failure), Is.False);
            Assert.That(completed, Is.Empty, "neither tracer layer may turn cancellation into an error entry");
        }
    }

    [Test]
    public void JavaScript_input_abort_never_overrides_public_interrupt([Range(0, 2)] int externalOrder)
    {
        using Engine engine = new(Prague.Instance);
        engine.PrepareNullThrowCapture();
        using ScriptObject receiver = (ScriptObject)engine.CreateTracer("{result:function(action){try{action();}catch(e){}return 'swallowed';}}");
        using ScriptObject callback = (ScriptObject)receiver.GetProperty("result");
        bool reached = false;
        bool completed = false;
        JavaScriptInputException? ownedInput = null;
        Action abort = () =>
        {
            reached = true;
            if (externalOrder == 1) engine.Interrupt();
            ownedInput = engine.AbortInput("invalid API input");
            if (externalOrder == 2) engine.Interrupt();
        };
        Exception failure = Assert.Catch(() =>
        {
            engine.InvokeCapturingNull(receiver, callback, abort, null, false, out _);
            engine.ThrowIfInputFailed();
            completed = true;
        })!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reached, Is.True);
            Assert.That(completed, Is.False, "the input failure must survive JS try/catch");
            Assert.That(engine.TryGetInputError(failure, out _), Is.EqualTo(externalOrder == 0));
            Assert.That(engine.TryGetInputError(new JavaScriptInputException("foreign input marker"), out _), Is.False);
            Assert.That(engine.TryGetInputError(new ArgumentOutOfRangeException("host state"), out _), Is.False);
            Assert.That(engine.TryGetInputError(new ScriptEngineException("host", new ArgumentOutOfRangeException("state")), out _), Is.False);
            Assert.That(ownedInput, Is.Not.Null);
            Assert.That(engine.TryGetInputError(CreateException(true, true, null, ownedInput), out _), Is.False);
            Assert.That(engine.TryGetInputError(new OperationCanceledException(), out _), Is.False);
        }
        engine.Interrupt();
        Assert.That(engine.TryGetInputError(failure, out _), Is.False);
    }

    [Test]
    public void JavaScript_input_abort_stops_a_loop_after_js_catch()
    {
        using Engine engine = new(Prague.Instance);
        engine.PrepareNullThrowCapture();
        using ScriptObject receiver = (ScriptObject)engine.CreateTracer("{result:function(action){try{action();}catch(e){}while(true){}}}");
        using ScriptObject callback = (ScriptObject)receiver.GetProperty("result");
        using CancellationTokenSource watchdog = new(TimeSpan.FromSeconds(5));
        using CancellationTokenRegistration registration = watchdog.Token.Register(engine.Interrupt);
        Action abort = () => engine.AbortInput("invalid API input");
        Exception failure = Assert.Catch(() => engine.InvokeCapturingNull(receiver, callback, abort, null, false, out _))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(engine.TryGetInputError(failure, out string? message), Is.True);
            Assert.That(message, Is.EqualTo("invalid API input"));
        }
    }

    [Test]
    public void JavaScript_host_argument_errors_remain_unrecoverable()
    {
        using Engine engine = new(Prague.Instance);
        engine.PrepareNullThrowCapture();
        using ScriptObject receiver = (ScriptObject)engine.CreateTracer("{result:function(action){action();}}");
        using ScriptObject callback = (ScriptObject)receiver.GetProperty("result");
        Action host = () => throw new ArgumentOutOfRangeException("state");
        Exception failure = Assert.Catch(() => engine.InvokeCapturingNull(receiver, callback, host, null, false, out _))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(engine.TryGetInputError(failure, out _), Is.False);
            Assert.That(JavaScriptTraceFailure.IsRecoverable(failure), Is.False);
        }
    }

    [Test]
    public async Task Debug_traceBlockByNumber_mux_preserves_javascript_result_errors(
        [Values] bool nested,
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceBlock", "debug_traceBadBlock")] string method,
        [Values("result", "step", "cyclic")] string callback)
    {
        using Context ctx = await Context.Create();
        Block block = await ctx.Blockchain.AddBlock(CreateTraceBlockTransactions(ctx.Blockchain));
        string script = callback switch
        {
            "result" => "{fault:function(){},result:function(){throw Error('mux result failure');}}",
            "step" => "{fault:function(){},step:function(){throw Error('mux step failure');},result:function(){return {};}}",
            // A cyclic result is reported as the depth error, not a stack overflow.
            _ => "{fault:function(){},result:function(){var o={};o.self=o;return o;}}"
        };
        string expected = callback == "cyclic" ? JavaScriptResultDepthError : $"mux {callback} failure";
        Dictionary<string, object> children = new() { [script] = new { }, ["noopTracer"] = new { } };
        object config = nested ? new Dictionary<string, object> { ["muxTracer"] = children } : children;
        if (method == "debug_traceBadBlock") ctx.Blockchain.Container.Resolve<IBadBlockStore>().Insert(block);

        object selector = method switch
        {
            "debug_traceBlockByNumber" => block.Number,
            "debug_traceBlockByHash" or "debug_traceBadBlock" => block.Hash!,
            _ => Rlp.Encode(block).ToHexString(true)
        };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, method, selector,
            new { tracer = "muxTracer", tracerConfig = config });
        JToken json = JToken.Parse(response);
        JToken? error = json["error"];
        Assert.That(error, Is.Not.Null, response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)error["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)error["message"], Does.Contain(expected), response);
            Assert.That(json["result"], Is.Null, response);
        }
    }

    [Test]
    public async Task Debug_traceBlock_javascript_selector_errors(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceBlock", "debug_traceBadBlock")] string method,
        [Values("unknownTracer", "{ ) }")] string tracer, [Values] bool mux, [Values] bool streamMode)
    {
        using Context context = await Context.Create();
        Transaction transaction = await AddBlockWithTransfer(context);
        Block block = context.Blockchain.BlockTree.Head!;
        if (method == "debug_traceBadBlock") context.Blockchain.Container.Resolve<IBadBlockStore>().Insert(block);
        object selector = method switch
        {
            "debug_traceBlockByNumber" => block.Number,
            "debug_traceBlockByHash" or "debug_traceBadBlock" => block.Hash!,
            _ => Rlp.Encode(block).ToHexString(true)
        };
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [tracer] = new { } }), streamMode }
            : new { tracer, streamMode };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector, options);
        JToken json = JToken.Parse(response);
        string expectedMessage = tracer == "unknownTracer"
            ? "ReferenceError: unknownTracer is not defined at <eval>:1:2(0)"
            : "SyntaxError: Unexpected token ')'";
        if (mux)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["result"], Is.Null, response);
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo(expectedMessage), response);
                Assert.That(json["error"]?["data"], Is.Null, response);
            }
        }
        else
        {
            Assert.That(json["result"], Is.InstanceOf<JArray>(), response);
            JArray entries = (JArray)json["result"]!;
            Assert.That(entries, Has.Count.EqualTo(1), response);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That((string?)entries[0]["txHash"], Is.EqualTo(transaction.Hash!.ToString()), response);
                Assert.That((string?)entries[0]["error"], Is.EqualTo(expectedMessage), response);
            }
        }

        string recovered = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector, new { tracer = "noopTracer", streamMode });
        Assert.That(JToken.Parse(recovered)["error"], Is.Null, recovered);
    }

    private const string JavaScriptResultDepthError = "JavaScript tracer result exceeds the maximum depth of 4096 (possibly cyclic)";

    [TestCase("throw Error('result failure');", TestName = "Debug_traceCall_fails_on_a_javascript_result_failure_thrown")]
    [TestCase("var o={};o.self=o;return o;", TestName = "Debug_traceCall_fails_on_a_javascript_result_failure_cyclic")]
    [TestCase("var o=1;for(var i=0;i<5000;i++)o={a:o};return o;", TestName = "Debug_traceCall_fails_on_a_javascript_result_failure_deep")]
    public async Task Debug_traceCall_fails_on_a_javascript_result_failure(string resultBody)
    {
        using Context ctx = await Context.Create();
        object call = new { to = TestItem.AddressC.ToString() };

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", call, "latest",
            new { tracer = "{fault:function(){},result:function(){" + resultBody + "}}" });
        string next = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", call, "latest",
            new { tracer = "{fault:function(){},result:function(){return {ok:[1]};}}" });

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["result"], Is.Null, response);
            bool scriptThrow = resultBody.StartsWith("throw", StringComparison.Ordinal);
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(scriptThrow ? ErrorCodes.InvalidInput : ErrorCodes.InternalError), response);
            if (scriptThrow)
                Assert.That((string?)json["error"]?["message"], Is.EqualTo("Error: result failure in server-side tracer function 'result'"), response);
            Assert.That(json["error"]?["data"], Is.Null, response);
            Assert.That(JToken.DeepEquals(JToken.Parse(next)["result"], JToken.Parse("""{"ok":[1]}""")), Is.True, next);
        }
    }

    [Test]
    public async Task Debug_traceBlockByNumber_mux_reports_a_cyclic_javascript_result_on_its_transaction([Values] bool nested)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        UInt256 initial = chain.WorldStateManager.GlobalStateReader.GetBalance(chain.BlockTree.Head!.Header, TestItem.AddressC);
        Block block = await AddTraceCallPrefixTransfers(chain, 2);
        string resultBody = "return {index:ctx.txIndex,balance:db.getBalance(toAddress('" + TestItem.AddressC + "')).toString()};";
        string script = "{fault:function(){},result:function(ctx,db){if(ctx.txIndex===0){var o={};o.self=o;return o;}"
            + resultBody + "}}";

        object MuxConfig(string childScript)
        {
            Dictionary<string, object> children = new() { [childScript] = new { }, ["noopTracer"] = new { } };
            return nested ? new Dictionary<string, object> { ["muxTracer"] = children } : children;
        }

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByNumber", block.Number,
            new { tracer = "muxTracer", tracerConfig = MuxConfig(script) });

        JObject json = JObject.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo(JavaScriptResultDepthError), response);
            Assert.That(json.ContainsKey("result"), Is.False, response);
        }

        string validScript = "{fault:function(){},result:function(ctx,db){" + resultBody + "}}";
        string next = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByNumber", block.Number,
            new { tracer = "muxTracer", tracerConfig = MuxConfig(validScript) });
        JObject successful = JObject.Parse(next);
        Assert.That(successful["result"], Is.TypeOf<JArray>(), next);
        JArray entries = (JArray)successful["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(successful.ContainsKey("error"), Is.False, next);
            Assert.That(entries, Has.Count.EqualTo(2), next);
        }
        for (int i = 0; i < entries.Count; i++)
        {
            JToken? result = entries[i]["result"];
            if (nested) result = result?["muxTracer"];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(((JObject)entries[i]).ContainsKey("error"), Is.False, next);
                Assert.That((string?)entries[i]["txHash"], Is.EqualTo(block.Transactions[i].Hash!.ToString()), next);
                Assert.That((int?)result?[validScript]?["index"], Is.EqualTo(i), next);
                Assert.That((string?)result?[validScript]?["balance"], Is.EqualTo((initial + (UInt256)(i + 1)).ToString()),
                    "the follow-up replay starts from parent state and preserves both transfers");
            }
        }
    }

    [Test]
    public void Debug_traceBlockByNumber_recovery_result_ownership([Values] bool transfer)
    {
        Transaction[] transactions =
        [
            Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject,
            Build.A.Transaction.WithHash(TestItem.KeccakB).TestObject
        ];
        Block block = Build.A.Block.WithTransactions(transactions).TestObject;
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>, IDisposable>();
        ITxTracer first = Substitute.For<ITxTracer>();
        ITxTracer second = Substitute.For<ITxTracer>();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(first, second);
        List<GethLikeTxTrace> completed = [];
        IDisposable resource = Substitute.For<IDisposable>();
        inner.BuildResult().Returns(completed);
        inner.When(tracer => tracer.EndTxTrace()).Do(_ =>
        {
            if (completed.Count != 0) throw new JavaScriptTraceFailure(new ArgumentException("result failed"));
            completed.Add(new GethLikeTxTrace(resource) { TxHash = transactions[0].Hash });
        });
        IReadOnlyCollection<GethLikeTxTrace>? results = null;
        using (RecoveringJavaScriptBlockTracer tracer = new(() => inner, null))
        {
            tracer.StartNewBlockTrace(block);
            foreach (Transaction transaction in transactions)
            {
                using ITxTracer tx = tracer.StartNewTxTrace(transaction);
                tracer.EndTxTrace();
            }
            if (transfer) results = tracer.BuildResult();
        }
        first.Received(1).Dispose();
        second.Received(1).Dispose();
        ((IDisposable)inner).Received(1).Dispose();
        if (transfer)
        {
            resource.DidNotReceive().Dispose();
            Assert.That(results!.Last().TraceError, Is.EqualTo("result failed"));
            foreach (GethLikeTxTrace trace in results!) trace.Dispose();
        }
        resource.Received(1).Dispose();
    }

    [Test]
    public void Debug_traceBlockByNumber_recovery_adapter_can_be_reused([Values] bool constructionError, [Values] bool transfer)
    {
        Transaction firstTransaction = Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject;
        Transaction secondTransaction = Build.A.Transaction.WithHash(TestItem.KeccakB).TestObject;
        IBlockTracer<GethLikeTxTrace> firstInner = Substitute.For<IBlockTracer<GethLikeTxTrace>, IDisposable>();
        IBlockTracer<GethLikeTxTrace> secondInner = Substitute.For<IBlockTracer<GethLikeTxTrace>, IDisposable>();
        IDisposable firstResource = Substitute.For<IDisposable>();
        IDisposable secondResource = Substitute.For<IDisposable>();
        firstInner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(NullTxTracer.Instance);
        secondInner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(NullTxTracer.Instance);
        firstInner.BuildResult().Returns(constructionError ? Array.Empty<GethLikeTxTrace>()
            : new[] { new GethLikeTxTrace(firstResource) { TxHash = firstTransaction.Hash } });
        secondInner.BuildResult().Returns(new[] { new GethLikeTxTrace(secondResource) { TxHash = secondTransaction.Hash } });
        int created = 0;
        IReadOnlyCollection<GethLikeTxTrace>? firstResult = null;
        IReadOnlyCollection<GethLikeTxTrace> secondResult;
        using (RecoveringJavaScriptBlockTracer tracer = new(() => ++created == 1
            ? constructionError ? throw new JavaScriptTraceFailure(new ArgumentException("first construction failed")) : firstInner
            : secondInner, null))
        {
            tracer.StartNewBlockTrace(Build.A.Block.WithTransactions(firstTransaction).TestObject);
            using (tracer.StartNewTxTrace(firstTransaction)) tracer.EndTxTrace();
            if (transfer) firstResult = tracer.BuildResult();
            tracer.StartNewBlockTrace(Build.A.Block.WithTransactions(secondTransaction).TestObject);
            if (!constructionError)
            {
                ((IDisposable)firstInner).Received(1).Dispose();
                if (transfer) firstResource.DidNotReceive().Dispose();
                else firstResource.Received(1).Dispose();
            }
            using (tracer.StartNewTxTrace(secondTransaction)) tracer.EndTxTrace();
            secondResult = tracer.BuildResult();
            Assert.That(secondResult, Has.Count.EqualTo(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(secondResult.Single().TxHash, Is.EqualTo(secondTransaction.Hash));
                Assert.That(secondResult.Single().TraceError, Is.Null);
            }
            if (firstResult is not null)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(firstResult.Single().TxHash, Is.EqualTo(firstTransaction.Hash));
                    Assert.That(firstResult.Single().TraceError, Is.EqualTo(constructionError ? "first construction failed" : null));
                }
            }
            tracer.Dispose();
            tracer.Dispose();
        }
        Assert.That(created, Is.EqualTo(2));
        ((IDisposable)firstInner).Received(constructionError ? 0 : 1).Dispose();
        ((IDisposable)secondInner).Received(1).Dispose();
        secondResource.DidNotReceive().Dispose();
        foreach (GethLikeTxTrace trace in secondResult) trace.Dispose();
        if (firstResult is not null)
        {
            firstResource.DidNotReceive().Dispose();
            foreach (GethLikeTxTrace trace in firstResult) trace.Dispose();
        }
        if (!constructionError) firstResource.Received(1).Dispose();
        secondResource.Received(1).Dispose();
    }

    [Test]
    public void Debug_traceBlockByNumber_recovery_does_not_contain_host_or_cancellation_errors(
        [Values("construction", "start", "end")] string phase, [Values] bool cancellation)
    {
        Exception failure = cancellation ? new OperationCanceledException() : new ScriptEngineException("host failure", new InvalidOperationException("state failed"));
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>, IDisposable>();
        inner.BuildResult().Returns(Array.Empty<GethLikeTxTrace>());
        if (phase == "start") inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(_ => throw failure);
        if (phase == "end") inner.When(tracer => tracer.EndTxTrace()).Do(_ => throw failure);
        using RecoveringJavaScriptBlockTracer tracer = new(() => phase == "construction" ? throw failure : inner, null);
        Block block = Build.A.Block.TestObject;
        Action run = () =>
        {
            tracer.StartNewBlockTrace(block);
            using ITxTracer tx = tracer.StartNewTxTrace(Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject);
            tracer.EndTxTrace();
        };
        Assert.That(Assert.Catch(run), Is.SameAs(failure));
    }

    private sealed class JsRecoveryObservations
    {
        internal bool Enabled;
        internal Address Contract = Address.Zero;
        internal ConcurrentQueue<JsRecoveryState> States { get; } = new();
    }

    private readonly record struct JsRecoveryState(Hash256? Hash, UInt256 Storage, ulong Nonce, UInt256 Balance);

    private sealed class JsRecoveryProcessor(ITransactionProcessor inner, IWorldState state, JsRecoveryObservations observations) : ITransactionProcessor
    {
        public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions options)
        {
            TransactionResult result = inner.Process(transaction, txTracer, options);
            if (observations.Enabled && transaction.SenderAddress == TestItem.AddressB && !options.HasFlag(ExecutionOptions.Warmup))
            {
                state.Get(new StorageCell(observations.Contract, 0), out UInt256 storage);
                observations.States.Enqueue(new(transaction.Hash, storage, state.GetNonce(TestItem.AddressB), state.GetBalance(TestItem.AddressB)));
            }
            return result;
        }
        public void SetBlockExecutionContext(BlockHeader blockHeader) => inner.SetBlockExecutionContext(blockHeader);
        public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) => inner.SetBlockExecutionContext(in blockExecutionContext);
    }

    private static IEnumerable<TestCaseData> ReplayAvailabilityCases()
    {
        (string Method, bool UsesRlp)[] methods =
        [
            ("debug_traceBlockByHash", false),
            ("debug_traceBlockByNumber", false),
            ("debug_traceBlock", true),
            ("debug_traceTransactionInBlockByHash", true),
            ("debug_traceTransactionInBlockByIndex", true)
        ];
        bool[] values = [false, true];
        string[] suffixes = ["00", "c0"];
        foreach ((string method, bool usesRlp) in methods)
            foreach (bool streaming in values)
                foreach (bool parentAvailable in values)
                {
                    yield return new TestCaseData(method, streaming, parentAvailable, true, false, "");
                    if (method is "debug_traceBlockByNumber" or "debug_traceBlockByHash")
                    {
                        yield return new TestCaseData(method, streaming, parentAvailable, false, false, "");
                        yield return new TestCaseData(method, streaming, parentAvailable, true, true, "");
                    }
                    if (usesRlp)
                        foreach (string suffix in suffixes)
                            yield return new TestCaseData(method, streaming, parentAvailable, true, false, suffix);
                }
    }

    [TestCaseSource(nameof(ReplayAvailabilityCases))]
    public async Task Debug_traceBlock_checks_replay_parent_state(
        string method, bool streaming, bool parentAvailable, bool bodyAvailable, bool cachedOnly, string suffix)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Transaction transaction = Build.A.Transaction
            .WithNonce(chain.ReadOnlyState.GetNonce(TestItem.AddressA))
            .WithTo(TestItem.AddressC).WithValue(1).WithGasLimit(100_000)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block processed = await chain.AddBlock(transaction);
        Hash256 retainedRoot = processed.StateRoot!;
        if (!parentAvailable)
        {
            BlockHeader unavailableHeader = parent.Clone();
            unavailableHeader.StateRoot = TestItem.KeccakA;
            unavailableHeader.Hash = unavailableHeader.CalculateHash();
            Block unavailableParent = new(unavailableHeader, [], []);
            chain.BlockTree.SuggestBlock(unavailableParent, BlockTreeSuggestOptions.ForceDontSetAsMain);
            parent = unavailableHeader;
        }
        Block unprocessed = Build.A.Block.WithParent(parent).WithStateRoot(parentAvailable ? TestItem.KeccakA : retainedRoot)
            .WithTransactions(transaction).TestObject;
        chain.BlockTree.SuggestBlock(unprocessed, BlockTreeSuggestOptions.ForceDontSetAsMain);
        Assert.That(chain.BlockTree.TryUpdateMainChain(unprocessed.Header, true, true, unprocessed), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.StateReader.HasStateForBlock(parent), Is.EqualTo(parentAvailable));
            Assert.That(chain.StateReader.HasStateForBlock(unprocessed.Header), Is.EqualTo(!parentAvailable));
        }
        if (!bodyAvailable || cachedOnly)
        {
            chain.BlockTree.DeleteOldBlock(unprocessed.Number, unprocessed.Hash!);
            if (cachedOnly) chain.Container.Resolve<IBlockStore>().Cache(unprocessed);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.BlockTree.HasBlock(unprocessed.Number, unprocessed.Hash!), Is.False);
                Assert.That(chain.BlockTree.FindBlock(unprocessed.Hash!, BlockTreeLookupOptions.None), cachedOnly ? Is.Not.Null : Is.Null);
                Assert.That(chain.BlockTree.FindHeader(unprocessed.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
                Assert.That(chain.BlockTree.FindHash(unprocessed.Number), Is.EqualTo(unprocessed.Hash));
            }
        }
        object selector = method switch
        {
            "debug_traceBlockByHash" => unprocessed.Hash!,
            "debug_traceBlockByNumber" => unprocessed.Number,
            _ => Rlp.Encode(unprocessed).ToHexString(true) + suffix
        };
        object[] parameters = method switch
        {
            "debug_traceTransactionInBlockByHash" => [selector, transaction.Hash!],
            "debug_traceTransactionInBlockByIndex" => [selector, "0x0"],
            _ => [selector]
        };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, parameters);
        JToken actual = JToken.Parse(response);
        if (!bodyAvailable)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual["result"], Is.Null, response);
                Assert.That(actual["error"]?["code"]?.Value<int>(), Is.EqualTo(ErrorCodes.ResourceNotFound));
                Assert.That(actual["error"]?["message"]?.Value<string>(), Is.EqualTo(method == "debug_traceBlockByHash"
                    ? $"block {unprocessed.Hash} not found" : $"block #{unprocessed.Number} not found"));
            }
            return;
        }
        if (method == "debug_traceBlock" && suffix.Length != 0)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual["result"], Is.Null, response);
                Assert.That(actual["error"]?["code"]?.Value<int>(), Is.EqualTo(ErrorCodes.InvalidInput));
                Assert.That(actual["error"]?["message"]?.Value<string>(), Does.StartWith("could not decode block:"));
            }
            return;
        }
        if (!parentAvailable)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual["result"], Is.Null, response);
                Assert.That(actual["error"]?["code"]?.Value<int>(), Is.EqualTo(ErrorCodes.ResourceUnavailable));
                Assert.That(actual["error"]?["message"]?.Value<string>(),
                    Is.EqualTo($"No state available for block {parent.Number} ({parent.Hash})"));
            }
            return;
        }
        Assert.That(actual["error"], Is.Null, response);
        JToken trace = actual["result"]!;
        if (method.StartsWith("debug_traceBlock", StringComparison.Ordinal))
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trace.Count(), Is.EqualTo(1));
                Assert.That(trace[0]!["txHash"]!.Value<string>(), Is.EqualTo(transaction.Hash!.ToString()));
            }
            trace = trace[0]!["result"]!;
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace["gas"]!.Value<long>(), Is.EqualTo(21_000));
            Assert.That(trace["failed"]!.Value<bool>(), Is.False);
        }
    }

    [Test]
    public async Task Debug_traceBlock_canonical_nonce_override_preserves_replay(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method, [Values] bool stream)
    {
        using Context context = await Context.Create();
        ulong nonce = context.Blockchain.WorldStateManager.GlobalStateReader.GetNonce(context.Blockchain.BlockTree.Head!.Header, TestItem.AddressA);
        Transaction transaction = Build.A.Transaction.WithNonce(nonce).WithTo(TestItem.AddressC).WithValue(1)
            .WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block block = await context.Blockchain.AddBlock(transaction);
        object selector = method == "debug_traceBlockByHash" ? block.Hash! : block.Number;
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector,
            new GethTraceOptions
            {
                StreamMode = stream,
                StateOverrides = new Dictionary<Address, AccountOverride> { [TestItem.AddressA] = new() { Nonce = nonce + 1 } }
            });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((json["result"] as JArray)?.Count, Is.EqualTo(1), response);
            Assert.That((bool?)json["result"]?[0]?["result"]?["failed"], Is.False, response);
            Assert.That((long?)json["result"]?[0]?["result"]?["gas"], Is.EqualTo(21_000), response);
        }
    }

    private static IEnumerable<TestCaseData> SuppliedSignedNonceCases()
    {
        foreach (int nonceDelta in new[] { -1, 0, 1 })
            foreach (bool revert in nonceDelta == 0 ? new[] { false, true } : new[] { false })
                foreach (bool selectTransaction in new[] { false, true })
                    foreach (bool overrideNonce in new[] { false, true })
                        yield return new TestCaseData("debug_traceBlock", nonceDelta, revert, selectTransaction, overrideNonce, false, false);

        foreach (int nonceDelta in new[] { 0, 1 })
            yield return new TestCaseData("debug_traceBlock", nonceDelta, false, false, false, true, false);

        foreach (string method in new[] { "debug_traceTransactionInBlockByHash", "debug_traceTransactionInBlockByIndex" })
            foreach (int nonceDelta in new[] { -1, 1 })
                foreach (bool stream in new[] { false, true })
                    yield return new TestCaseData(method, nonceDelta, false, false, false, stream, false);

        foreach (string method in new[] { "debug_traceBlock", "debug_traceTransactionInBlockByHash", "debug_traceTransactionInBlockByIndex" })
            foreach (int nonceDelta in new[] { -1, 1 })
                foreach (bool stream in new[] { false, true })
                    foreach (bool selectTransaction in method == "debug_traceBlock" ? new[] { false, true } : new[] { false })
                        yield return new TestCaseData(method, nonceDelta, false, selectTransaction, false, stream, true);
    }

    [TestCaseSource(nameof(SuppliedSignedNonceCases))]
    public async Task Debug_traceBlock_supplied_signed_nonce_is_validated(
        string method, int nonceDelta, bool revert, bool selectTransaction, bool overrideNonce, bool stream, bool invalidPrefix)
    {
        using Context context = await Context.Create();
        Block parent = context.Blockchain.BlockTree.Head!;
        ulong stateNonce = context.Blockchain.WorldStateManager.GlobalStateReader.GetNonce(parent.Header, TestItem.AddressA);
        ulong effectiveNonce = overrideNonce ? stateNonce + 7 : stateNonce;
        byte[] code = revert ? Prepare.EvmCode.Revert(0, 0).Done : Prepare.EvmCode.STOP().Done;
        Transaction transaction = Build.A.Transaction.WithNonce(invalidPrefix ? effectiveNonce : (ulong)((long)effectiveNonce + nonceDelta))
            .WithCode(code).WithValue(1).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction[] transactions = invalidPrefix
            ? [Build.A.Transaction.WithNonce((ulong)((long)effectiveNonce + nonceDelta)).WithTo(TestItem.AddressC)
                .WithValue(1).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject, transaction]
            : [transaction];
        (Block original, Block supplied) = await CreateSuppliedBlock(context, transactions);
        string rlp = Rlp.Encode(supplied).ToHexString(true);
        GethTraceOptions options = new()
        {
            Tracer = stream ? string.Empty : NativeCallTracer.CallTracer,
            StreamMode = stream,
            TxHash = selectTransaction ? transaction.Hash : null,
            StateOverrides = overrideNonce
                ? new Dictionary<Address, AccountOverride> { [TestItem.AddressA] = new() { Nonce = effectiveNonce } }
                : null
        };
        object[] parameters = method switch
        {
            "debug_traceTransactionInBlockByHash" => [rlp, transaction.Hash!, options],
            "debug_traceTransactionInBlockByIndex" => [rlp, invalidPrefix ? 1 : 0, options],
            _ => [rlp, options]
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);
        JToken json = JToken.Parse(response);
        Assert.That(context.Blockchain.WorldStateManager.GlobalStateReader.GetNonce(original.Header, TestItem.AddressA), Is.EqualTo(stateNonce),
            "read-only tracing must not persist a sender nonce change");

        if (stream && method != "debug_traceBlock")
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That((bool?)json["result"]?["failed"], Is.True, response);
                Assert.That((int?)json["result"]?["errorCode"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["result"]?["error"] ?? string.Empty,
                    Does.Contain(nonceDelta > 0 ? "nonce too high" : "nonce too low"), response);
            }
        }
        else if (stream)
        {
            Assert.That(json["error"], Is.Null, response);
            if (nonceDelta != 0)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((int?)json["result"]?.Last?["errorCode"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                    Assert.That((string?)json["result"]?.Last?["error"] ?? string.Empty,
                        Does.Contain(nonceDelta > 0 ? "nonce too high" : "nonce too low"), response);
                }
            }
            else
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((json["result"] as JArray)?.Count, Is.EqualTo(1), response);
                    Assert.That((bool?)json["result"]?[0]?["result"]?["failed"], Is.False, response);
                    Assert.That((long?)json["result"]?[0]?["result"]?["gas"], Is.GreaterThan(0), response);
                }
            }
        }
        else if (nonceDelta != 0)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"] ?? string.Empty,
                    Does.StartWith(nonceDelta > 0 ? "tracing failed: nonce too high" : "tracing failed: nonce too low"), response);
                Assert.That(json["result"], Is.Null, response);
            }
        }
        else
        {
            Assert.That(json["error"], Is.Null, response);
            JToken frame = json["result"]![0]!["result"]!;
            Assert.That((string?)frame["value"], Is.EqualTo("0x1"), response);
            if (revert)
                Assert.That((string?)frame["error"], Is.EqualTo("execution reverted"), "an EVM REVERT is a trace result, not transaction rejection");
            else
                Assert.That((string?)frame["to"], Is.EqualTo(ContractAddress.From(TestItem.AddressA, effectiveNonce).ToString()), response);
        }
    }

    [TestCase("debug_traceTransactionInBlockByHash", false)]
    [TestCase("debug_traceTransactionInBlockByHash", true)]
    [TestCase("debug_traceTransactionInBlockByIndex", false)]
    [TestCase("debug_traceTransactionInBlockByIndex", true)]
    public async Task Supplied_transaction_trace_preserves_validation_boundary(string method, bool stream)
    {
        using Context context = await Context.Create();
        Block parent = context.Blockchain.BlockTree.Head!;
        ulong nonce = context.Blockchain.WorldStateManager.GlobalStateReader.GetNonce(parent.Header, TestItem.AddressA);
        Transaction target = Build.A.Transaction.WithNonce(nonce).WithTo(TestItem.AddressC).WithValue(1)
            .WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction trailing = Build.A.Transaction.WithNonce(nonce + 2).WithTo(TestItem.AddressC).WithValue(1)
            .WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        (Block original, Block supplied) = await CreateSuppliedBlock(context, target, trailing);
        object selector = method == "debug_traceTransactionInBlockByHash" ? target.Hash! : 0;
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method,
            Rlp.Encode(supplied).ToHexString(true), selector, new GethTraceOptions { StreamMode = stream });
        JToken json = JToken.Parse(response);
        Assert.That(context.Blockchain.WorldStateManager.GlobalStateReader.GetNonce(original.Header, TestItem.AddressA), Is.EqualTo(nonce));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((bool?)json["result"]?["failed"], Is.False, response);
            Assert.That((long?)json["result"]?["gas"], Is.EqualTo(21_000), response);
        }
    }

    private static async Task<(Block Original, Block Supplied)> CreateSuppliedBlock(Context context, params Transaction[] transactions)
    {
        Block original = await context.Blockchain.AddBlock();
        Block supplied = new(original.Header.Clone(), transactions, original.Uncles, original.Withdrawals);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(original.Transactions, Is.Empty);
            Assert.That(supplied.Hash, Is.EqualTo(original.Hash), "the supplied body deliberately disagrees with the empty stored header");
        }
        return (original, supplied);
    }

    [Test]
    public async Task Debug_traceBlockByHash_unknown_hash_uses_block_error([Values] bool streaming)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByHash", TestItem.KeccakD);
        JToken actual = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual["result"], Is.Null);
            Assert.That((int?)actual["error"]?["code"], Is.EqualTo(ErrorCodes.ResourceNotFound));
            Assert.That((string?)actual["error"]?["message"], Is.EqualTo($"block {TestItem.KeccakD} not found"));
        }
    }

    [Test]
    public async Task Debug_traceBlockByHash_replays_retained_orphan([Values] bool streaming)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block canonical = await chain.AddBlock();
        Block orphan = Build.A.Block.WithParent(parent).WithExtraData([0x01]).TestObject;
        chain.BlockTree.SuggestBlock(orphan, BlockTreeSuggestOptions.ForceDontSetAsMain);
        Assert.That(chain.BlockTree.FindHash(orphan.Number), Is.EqualTo(canonical.Hash));
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByHash", orphan.Hash!);
        JToken actual = JToken.Parse(response);
        JToken? result = actual["result"];
        Assert.That(result, Is.TypeOf<JArray>(), response);
        JArray traces = (JArray)result!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual["error"], Is.Null, response);
            Assert.That(traces, Is.Empty);
        }
    }

    [Test]
    public async Task Debug_traceBlockByHash_retained_body_without_total_difficulty_does_not_create_level(
        [Values] bool streaming, [Values] bool bodyAvailable)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Transaction transaction = Build.A.Transaction
            .WithNonce(chain.ReadOnlyState.GetNonce(TestItem.AddressA))
            .WithTo(TestItem.AddressC).WithValue(1).WithGasLimit(100_000)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block retained = Build.A.Block.WithParent(parent).WithTransactions(transaction).TestObject;
        IHeaderStore headerStore = chain.Container.Resolve<IHeaderStore>();
        IBlockStore blockStore = chain.Container.Resolve<IBlockStore>();
        headerStore.Insert(retained.Header);
        if (bodyAvailable) blockStore.Insert(retained);
        Block? storedBody = blockStore.Get(retained.Number, retained.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.ChainLevelInfoRepository.LoadLevel(retained.Number), Is.Null);
            Assert.That(storedBody, bodyAvailable ? Is.Not.Null : Is.Null);
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(parent.Hash), "the hash replay must not use the head fast path");
            Assert.That(chain.StateReader.HasStateForBlock(parent), Is.True);
        }

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByHash", retained.Hash!);
        JToken actual = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.ChainLevelInfoRepository.LoadLevel(retained.Number), Is.Null, "read-only replay must not create chain metadata");
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(parent.Hash));
            if (!bodyAvailable)
            {
                Assert.That(actual["result"], Is.Null, response);
                Assert.That((int?)actual["error"]?["code"], Is.EqualTo(ErrorCodes.ResourceNotFound));
                Assert.That((string?)actual["error"]?["message"], Is.EqualTo($"block {retained.Hash} not found"));
            }
            else
            {
                Assert.That(actual["error"], Is.Null, response);
            }
        }
        if (!bodyAvailable) return;
        JArray? traces = actual["result"] as JArray;
        Assert.That(traces, Has.Count.EqualTo(1), response);
        if (traces is not { Count: 1 }) return;
        JToken trace = traces[0]!["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)traces[0]!["txHash"], Is.EqualTo(transaction.Hash!.ToString()));
            Assert.That((long?)trace["gas"], Is.EqualTo(21_000));
            Assert.That((bool?)trace["failed"], Is.False);
        }
    }

    [Test]
    public async Task Debug_traceBlockByHash_shared_lookup_preserves_canonical_and_head_selection(
        [Values("head", "canonical", "orphan")] string targetKind, [Values] bool requireCanonical)
    {
        IGethStyleTracer? tracer = null;
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<IGethStyleTracer>((_, inner) => tracer = inner));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Transaction transaction = Build.A.Transaction
            .WithNonce(chain.ReadOnlyState.GetNonce(TestItem.AddressA))
            .WithTo(TestItem.AddressC).WithValue(1).WithGasLimit(100_000)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block target = await chain.AddBlock(transaction);
        if (targetKind == "head")
        {
            chain.BlockTree.DeleteOldBlock(target.Number, target.Hash!);
            Assert.That(chain.Container.Resolve<IBlockStore>().Get(target.Number, target.Hash!), Is.Null);
        }
        else
        {
            await chain.AddBlock();
            if (targetKind == "orphan")
            {
                target = Build.A.Block.WithParent(parent).WithTransactions(transaction).WithExtraData([0x01]).TestObject;
                chain.BlockTree.SuggestBlock(target, BlockTreeSuggestOptions.ForceDontSetAsMain);
            }
        }
        _ = chain.DebugRpcModule;
        Assert.That(tracer, Is.Not.Null);
        if (tracer is null) return;
        BlockParameter selector = new(target.Hash!, requireCanonical);
        if (targetKind == "orphan" && requireCanonical)
        {
            Assert.That(() => tracer.TraceBlock(selector, GethTraceOptions.Default, CancellationToken.None), Throws.ArgumentNullException);
            return;
        }
        IReadOnlyCollection<GethLikeTxTrace> traces = tracer.TraceBlock(selector, GethTraceOptions.Default, CancellationToken.None);
        using IDisposable? traceOwner = traces as IDisposable;
        Assert.That(traces, Has.Count.EqualTo(1));
        foreach (GethLikeTxTrace trace in traces)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trace.TxHash, Is.EqualTo(transaction.Hash));
                Assert.That(trace.Gas, Is.EqualTo(21_000));
                Assert.That(trace.Failed, Is.False);
            }
        }
    }

    [Test]
    public Task Debug_traceBlockByHash_checks_genesis_body_before_rejecting_replay(
        [Values] bool streaming, [Values] bool bodyAvailable, [Values] bool historyPruned) =>
        AssertGenesisBodyLookup("debug_traceBlockByHash", streaming, bodyAvailable, historyPruned);

    [Test]
    public Task Debug_traceBlockByNumber_checks_genesis_body_before_rejecting_replay(
        [Values] bool streaming, [Values] bool bodyAvailable, [Values] bool historyPruned, [Values] bool earliest) =>
        AssertGenesisBodyLookup("debug_traceBlockByNumber", streaming, bodyAvailable, historyPruned, earliest);

    private static async Task AssertGenesisBodyLookup(string method, bool streaming, bool bodyAvailable, bool historyPruned, bool earliest = false)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        BlockHeader genesis = chain.BlockTree.Genesis!;
        chain.BlockTree.NewOldestBlock(0);
        chain.BlockTree.UpdateLowestServedBlock(historyPruned ? 1UL : 0UL);
        if (!bodyAvailable) chain.BlockTree.DeleteOldBlock(genesis.Number, genesis.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.GetLowestBlock(), Is.Zero);
            Assert.That(chain.BlockTree.LowestServedBlock, Is.EqualTo(historyPruned ? 1UL : 0UL));
            Assert.That(chain.BlockTree.FindHeader(genesis.Hash!), Is.Not.Null);
            Assert.That(chain.BlockTree.FindBlock(genesis.Hash!), bodyAvailable ? Is.Not.Null : Is.Null);
        }
        object selector = method == "debug_traceBlockByHash" ? genesis.Hash! : earliest ? "earliest" : (object)genesis.Number;
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, selector);
        JObject actual = JObject.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual.Property("result"), Is.Null);
            Assert.That((int?)actual["error"]?["code"], Is.EqualTo(bodyAvailable ? ErrorCodes.InvalidInput
                : historyPruned ? ErrorCodes.PrunedHistoryUnavailable : ErrorCodes.ResourceNotFound));
            Assert.That((string?)actual["error"]?["message"], Is.EqualTo(bodyAvailable ? "genesis is not traceable"
                : historyPruned ? ErrorMessages.PrunedHistoryUnavailable
                : method == "debug_traceBlockByHash" ? $"block {genesis.Hash} not found" : "block #0 not found"));
        }
    }

    [TestCase(null, false)]
    [TestCase("callTracer", false)]
    [TestCase("{fault:function(){},result:function(ctx){return {index:ctx.txIndex,gas:ctx.gasUsed};}}", false)]
    [TestCase("{fault:function(){},result:function(ctx){if(ctx.txIndex==1)throw new Error('chain failure');return {index:ctx.txIndex};}}", true)]
    [TestCase("noopTracer", false, "9223372036854775807ns")]
    [TestCase("noopTracer", true, "0", "execution timeout")]
    [TestCase("{fault:function(){},result:function(){return {};}}", true, "0", "execution timeout")]
    [TestCase("callTracer", true, "bad", "time: invalid duration \"bad\"")]
    [TestCase("noopTracer", true, "bad", "time: invalid duration \"bad\"")]
    [TestCase("noopTracer", true, "1", "time: missing unit in duration \"1\"")]
    [TestCase("{fault:function(){}}", true, "bad", "trace object must expose a function result()")]
    [TestCase("{result:function(){return {};}}", true, "bad", "trace object must expose a function fault()")]
    [TestCase("muxTracer", false)]
    [TestCase("muxTracer", true, "bad", "time: invalid duration \"bad\"")]
    [TestCase("muxTracer", true, "0", "execution timeout")]
    [TestCase("callTracer", false, null, null, 1)]
    [TestCase("callTracer", false, null, null, 2)]
    [TestCase("callTracer", true, "bad", "time: invalid duration \"bad\"", 1)]
    [TestCase("callTracer", true, "bad", "time: invalid duration \"bad\"", 2)]
    [TestCase("callTracer", true, "0", "execution timeout", 1)]
    [TestCase("callTracer", true, "0", "execution timeout", 2)]
    [TestCase("{fault:function(){},result:function(ctx){if(ctx.txIndex==1)throw new Error('chain failure');return {index:ctx.txIndex};}}", true, null, null, 1)]
    [TestCase("{fault:function(){},result:function(ctx){if(ctx.txIndex==1)throw new Error('chain failure');return {index:ctx.txIndex};}}", true, null, null, 2)]
    [TestCase(null, false, null, null, 0, 2, false)]
    [TestCase(null, true, null, "Trace data exceeds the limit of 256 bytes.", 0, 4, true)]
    public async Task TraceChain_real_block_matches_block_trace(string? tracer, bool tracerError, string? timeout = null, string? firstError = null, int muxDepth = 0, int limit = 0, bool capBufferedTrace = false)
    {
        DeadlineExecution clock = new() { DeliverOnlyAtTarget = true };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig
            {
                EnableTracingStreamMode = false,
                EnableInlineJsTracers = true,
                MaxBufferedTraceLogSize = capBufferedTrace ? 256 : 256 * 1024 * 1024
            })
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        ulong first = chain.BlockTree.Head!.Number;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head.Header, TestItem.AddressB);
        Transaction[] transactions = capBufferedTrace ? CreateDeadlineTransactions(nonce) : Enumerable.Range(0, 3).Select(index => Build.A.Transaction
            .WithCode(Prepare.EvmCode.PushData(index).PushData(0).Op(Instruction.MSTORE).Return(32, 0).Done)
            .WithNonce(nonce + (ulong)index).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject).ToArray();
        Block block = await chain.AddBlock(transactions);
        Assert.That(block.Transactions, Has.Length.EqualTo(3));
        string? childTracer = tracer;
        Dictionary<string, object>? tracerConfig = null;
        for (int depth = 0; depth < muxDepth; depth++)
        {
            tracerConfig = new() { ["callTracer"] = new { }, [tracer!] = (object?)tracerConfig ?? new { } };
            tracer = "muxTracer";
        }
        IDebugRpcModule module = chain.DebugRpcModule;
        JToken? expected = tracerError ? null : JToken.Parse(await RpcTest.TestSerializedRequest(module, "debug_traceBlockByHash", block.Hash!, new { tracer, tracerConfig, limit }))["result"]!;
        if (!tracerError) Assert.That((JArray)expected!, Has.Count.EqualTo(3));
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        client.Id.Returns("real-chain-client");
        string? notification = null;
        client.SendJsonRpcResult(Arg.Any<JsonRpcResult>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            notification = RpcTest.SerializeResponse(call.Arg<JsonRpcResult>().Response);
            return Task.FromResult(0);
        });
        JsonRpcContext context = new(RpcEndpoint.Ws, client);
        TraceChainOptions options = JsonSerializer.Deserialize<TraceChainOptions>(JsonSerializer.Serialize(new { tracer, timeout, tracerConfig, limit }), EthereumJsonSerializer.JsonOptions)!;
        if (timeout == "0")
        {
            clock.Target = transactions[0].Nonce;
            clock.Enabled = true;
            options.DeadlineClock = clock;
        }
        using PendingTraceChainResponse response = RpcTest.WithContext(context, () => (PendingTraceChainResponse)((IDebugSubscriptionRpcModule)module)
            .debug_subscribe("traceChain", new BlockParameter(first), new BlockParameter(block.Number), options));
        RpcTest.ConfigureTraceChainRental(response.Subscription, module);
        try
        {
            response.TakeActivation().Activate();
            await response.Subscription.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(notification, Is.Not.Null);
            JToken actual = JToken.Parse(notification!)["params"]!["result"]!["traces"]!;
            if (tracerError)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((JArray)actual, Has.Count.EqualTo(3));
                    if (capBufferedTrace)
                    {
                        Assert.That((bool?)actual[0]?["result"]?["failed"], Is.False, notification);
                        Assert.That((string?)actual[1]?["error"], Is.EqualTo(firstError), notification);
                    }
                    else if (firstError is not null)
                    {
                        Assert.That((string?)actual[0]?["error"], Is.EqualTo(firstError), notification);
                        Assert.That(actual[1]!.Type, Is.EqualTo(JTokenType.Null), notification);
                    }
                    else
                    {
                        JToken? firstResult = actual[0]?["result"];
                        for (int depth = 0; depth < muxDepth; depth++)
                            firstResult = firstResult?[depth == muxDepth - 1 ? childTracer! : "muxTracer"];
                        Assert.That((int?)firstResult?["index"], Is.Zero, notification);
                        Assert.That((string?)actual[1]?["error"], Does.Contain("chain failure"), notification);
                    }
                    Assert.That(actual[2]!.Type, Is.EqualTo(JTokenType.Null), notification);
                }
            }
            else
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(JToken.DeepEquals(actual, expected), Is.True, notification);
                    if (tracer is null && limit > 0)
                        foreach (JToken transaction in actual)
                            Assert.That((JArray)transaction["result"]!["structLogs"]!, Has.Count.EqualTo(limit));
                }
            }
        }
        finally
        {
            response.Subscription.Abort();
        }
    }

    [TestCase("available")]
    [TestCase("missing-node")]
    [TestCase("wrapped-state")]
    [TestCase("worker-overload")]
    public async Task TraceChain_replay_releases_receipt_tracer_and_stops_on_replay_failure(string state)
    {
        bool replaying = false;
        BlockReceiptsTracer? receipts = null;
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) =>
                new TraceChainStateProbe(inner, tracer =>
                {
                    if (!replaying || tracer is not BlockReceiptsTracer current || current.OtherTracer is not TransactionTraceBoundary) return;
                    receipts = current;
                    if (state == "worker-overload") throw new Nethermind.Core.Exceptions.ConcurrencyLimitReachedException("Worker unavailable");
                    if (state == "missing-node") throw new MissingTrieNodeException("Missing replay node", null, TreePath.Empty, TestItem.KeccakA);
                    if (state == "wrapped-state") throw new InvalidOperationException("Replay state unavailable", new StateNotRetainedException("State not retained"));
                })));
        ulong first = chain.BlockTree.Head!.Number;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head.Header, TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        IDebugRpcModule module = chain.DebugRpcModule;
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        client.Id.Returns("tracechain-state-probe");
        client.SendJsonRpcResult(Arg.Any<JsonRpcResult>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(0));
        JsonRpcContext context = new(RpcEndpoint.Ws, client);
        using PendingTraceChainResponse response = RpcTest.WithContext(context, () => (PendingTraceChainResponse)((IDebugSubscriptionRpcModule)module)
            .debug_subscribe("traceChain", new BlockParameter(first), new BlockParameter(block.Number)));
        RpcTest.ConfigureTraceChainRental(response.Subscription, module);
        replaying = true;
        try
        {
            response.TakeActivation().Activate();
            await response.Subscription.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(receipts, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(receipts!.IsTracingOnlyReceipts, Is.True);
                Assert.That(receipts.OtherTracer, Is.SameAs(NullBlockTracer.Instance));
                Assert.That(receipts.InnerTracer, Is.SameAs(NullTxTracer.Instance));
            }
            await client.Received(state == "available" ? 1 : 0).SendJsonRpcResult(Arg.Any<JsonRpcResult>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            response.Subscription.Abort();
        }
    }

    private sealed class TraceChainStateProbe(ITransactionProcessorAdapter inner, Action<ITxTracer> observe) : ITransactionProcessorAdapter
    {
        public TransactionResult Execute(Transaction transaction, ITxTracer tracer)
        {
            observe(tracer);
            return inner.Execute(transaction, tracer);
        }

        public void SetBlockExecutionContext(in BlockExecutionContext context) => inner.SetBlockExecutionContext(context);
        public void PrepareForInclusionCheck(Transaction transaction, ulong stateGasAvailable) => inner.PrepareForInclusionCheck(transaction, stateGasAvailable);
    }

    [Test]
    public async Task Debug_traceBlock_SuppliedBody_DoesNotUseIndexedHeaderState()
    {
        IParallelBlockTracer parallel = Substitute.For<IParallelBlockTracer>();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = false })
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton(parallel));
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        Transaction[] transactions = new Transaction[3];
        for (int i = 0; i < transactions.Length; i++)
            transactions[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce + (ulong)i)
                .WithValue(1).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block original = await chain.AddBlock(transactions);
        GethTraceOptions options = new() { Tracer = "prestateTracer" };
        string baseline = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByHash", original.Hash, options);
        Assert.That(parallel.ReceivedCalls(), Is.Not.Empty, "the RPC tracer must be wired to the indexed path for verified blocks");
        parallel.ClearReceivedCalls();
        Transaction[] changed = (Transaction[])original.Transactions.Clone();
        changed[0] = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce)
            .WithValue(100).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block supplied = new(original.Header.Clone(), changed, original.Uncles, original.Withdrawals);

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlock", Rlp.Encode(supplied).ToHexString(true), options);
        JToken expected = JToken.Parse(baseline);
        JToken actual = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual["error"], Is.Null);
            Assert.That(parallel.ReceivedCalls(), Is.Empty, "an unverified body must never open indexed prefixes");
            Assert.That(supplied.Hash, Is.EqualTo(original.Hash));
        }
        string sender = TestItem.AddressB.ToString();
        UInt256 before = Bytes.FromHexString(expected["result"]![1]!["result"]![sender]!["balance"]!.Value<string>()!).ToUInt256();
        UInt256 after = Bytes.FromHexString(actual["result"]![1]!["result"]![sender]!["balance"]!.Value<string>()!).ToUInt256();
        Assert.That(after, Is.EqualTo(before - 99), "the second transaction must see the modified first transfer, not the indexed prefix");
    }

    [TestCase("debug_traceBlockByHash")]
    [TestCase("debug_traceBlockByNumber")]
    public async Task Debug_traceBlock_preimage_results_preserve_transaction_hash(string method)
    {
        using Context context = await Context.Create();
        ulong nonce = context.Blockchain.WorldStateManager.GlobalStateReader.GetNonce(context.Blockchain.BlockTree.Head!.Header, TestItem.AddressB);
        // Init code: MSTORE8 0x2a at 0, then KECCAK256 over that byte.
        Transaction transaction = Build.A.Transaction.WithCode(Bytes.FromHexString("602a600053600160002000")).WithNonce(nonce)
            .WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await context.Blockchain.AddBlock(transaction);
        object selector = method == "debug_traceBlockByHash" ? block.Hash! : block.Number;
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector,
            new { tracer = "keccak256PreimageTracer" });
        JToken result = JToken.Parse(response);
#pragma warning disable NUnit2045 // The RPC call must succeed before accessing its result.
        Assert.That(result["error"], Is.Null, response);
#pragma warning restore NUnit2045
        Assert.That(result["result"]!.Count(), Is.EqualTo(block.Transactions.Length));
        JToken expectedPreimages = JToken.Parse("""{"0x04994f67dc55b09e814ab7ffc8df3686b4afb2bb53e60eae97ef043fe03fb829":"0x2a"}""");
        for (int i = 0; i < block.Transactions.Length; i++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result["result"]![i]!["txHash"]!.Value<string>(), Is.EqualTo(block.Transactions[i].Hash!.ToString()));
                Assert.That(JToken.DeepEquals(result["result"]![i]!["result"], expectedPreimages), Is.True, response);
            }
        }
    }

    // The supplied body keeps the stored header's hash, and the new header has no stored receipts: both must number
    // logs from the body that runs, not from receipts looked up by hash.
    [TestCase(false, false, false, TestName = "Debug_traceBlock_callTracer_log_index_follows_supplied_body_under_stored_hash")]
    [TestCase(true, false, false, TestName = "Debug_traceBlock_callTracer_log_index_follows_supplied_body_under_unstored_hash")]
    [TestCase(true, true, false, TestName = "Debug_traceBlock_callTracer_log_index_follows_supplied_body_after_reverted_tx")]
    [TestCase(false, false, true, TestName = "Debug_traceBlock_callTracer_log_index_follows_supplied_body_filtered_to_one_tx")]
    public async Task Debug_traceBlock_callTracer_log_index_follows_supplied_body(bool unstoredHeader, bool revertFirst, bool filterToSecond)
    {
        using Context context = await Context.Create();

        ulong nonce = context.Blockchain.ReadOnlyState.GetNonce(TestItem.AddressA);
        static Transaction LoggingTransaction(ulong txNonce, int logs, bool revert = false)
        {
            Prepare code = Prepare.EvmCode;
            for (int i = 0; i < logs; i++) code = code.Log(0, 0);
            code = revert ? code.Revert(0, 0) : code.STOP();
            return Build.A.Transaction.WithNonce(txNonce).WithCode(code.Done).WithGasLimit(100000)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        }

        Block original = await context.Blockchain.AddBlock(LoggingTransaction(nonce, 1), LoggingTransaction(nonce + 1, 1));
        BlockHeader header = original.Header.Clone();
        if (unstoredHeader)
        {
            header.ExtraData = [0x01];
            header.Hash = header.CalculateHash();
        }
        Block supplied = new(header, [LoggingTransaction(nonce, 2, revertFirst), original.Transactions[1]], original.Uncles, original.Withdrawals);

        GethTraceOptions options = new()
        {
            Tracer = NativeCallTracer.CallTracer,
            TracerConfig = JsonSerializer.Deserialize<JsonElement>("""{"withLog":true}"""),
            TxHash = filterToSecond ? supplied.Transactions[1].Hash : null
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlock", Rlp.Encode(supplied).ToHexString(true), options);
        if (filterToSecond)
        {
            context.Blockchain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize =
                NativeCallTracer.CallFrameRetainedBytes + NativeCallTracer.LogEntryRetainedBytes + supplied.Transactions[1].Data.Length;
            string single = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceTransactionInBlockByHash",
                Rlp.Encode(supplied).ToHexString(true), supplied.Transactions[1].Hash, options with { TxHash = null });
            Assert.That((string)JToken.Parse(single)["result"]!["logs"]![0]!["index"]!, Is.EqualTo("0x2"), single);
        }

        JToken result = JToken.Parse(response)["result"]!;
        if (filterToSecond)
        {
            Assert.That((string)result.Single()["result"]!["logs"]![0]!["index"]!, Is.EqualTo("0x2"), response);
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[0]!["result"]!["logs"]?.Select(static log => (string)log["index"]!), revertFirst ? Is.Null : Is.EqualTo(new[] { "0x0", "0x1" }), response);
            Assert.That((string)result[1]!["result"]!["logs"]![0]!["index"]!, Is.EqualTo(revertFirst ? "0x0" : "0x2"), response);
        }
    }

    [Test]
    public async Task Debug_traceBlock_callTracer_filtered_with_block_overrides_charges_only_the_target()
    {
        using Context context = await Context.Create();

        ulong nonce = context.Blockchain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction prefix = Build.A.Transaction.WithNonce(nonce).WithCode(Prepare.EvmCode.Log(0, 0).Log(0, 0).Log(0, 0).STOP().Done)
            .WithGasLimit(100000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction target = Build.A.Transaction.WithNonce(nonce + 1).WithCode(Prepare.EvmCode.Log(0, 0).STOP().Done)
            .WithGasLimit(100000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block block = await context.Blockchain.AddBlock(prefix, target);
        context.Blockchain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize =
            NativeCallTracer.CallFrameRetainedBytes + NativeCallTracer.LogEntryRetainedBytes + target.Data.Length;

        GethTraceOptions options = new()
        {
            Tracer = NativeCallTracer.CallTracer,
            TracerConfig = JsonSerializer.Deserialize<JsonElement>("""{"withLog":true}"""),
            TxHash = target.Hash,
            BlockOverrides = new BlockOverride(),
            StreamMode = false
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlock", Rlp.Encode(block).ToHexString(true), options);

        Assert.That((string)JToken.Parse(response)["result"]!.Single()["result"]!["logs"]![0]!["index"]!, Is.EqualTo("0x3"), response);
    }

    [Test]
    public async Task Debug_traceBlock_callTracer_filtered_supplied_body_stops_after_target()
    {
        using Context context = await Context.Create();

        ulong nonce = context.Blockchain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction target = Build.A.Transaction.WithNonce(nonce).WithCode(Prepare.EvmCode.Log(0, 0).STOP().Done).WithGasLimit(100000)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block original = await context.Blockchain.AddBlock(target);
        Transaction belowIntrinsicGas = Build.A.Transaction.WithNonce(nonce + 1).WithTo(TestItem.AddressC).WithGasLimit(1000)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block supplied = new(original.Header.Clone(), [target, belowIntrinsicGas], original.Uncles, original.Withdrawals);

        GethTraceOptions options = new()
        {
            Tracer = NativeCallTracer.CallTracer,
            TracerConfig = JsonSerializer.Deserialize<JsonElement>("""{"withLog":true}"""),
            TxHash = target.Hash
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlock", Rlp.Encode(supplied).ToHexString(true), options);

        Assert.That((string)JToken.Parse(response)["result"]!.Single()["result"]!["logs"]![0]!["index"]!, Is.EqualTo("0x0"), response);
    }

    [Test]
    public Task Debug_traceBlock_opcode_logger_limit_resets_per_transaction(
        [Values("debug_traceBlockByNumber", "debug_traceBlock")] string method, [Values] bool streamMode) =>
        AssertOpcodeStepLimit(method, streamMode, 1);

    [Test]
    public Task Debug_traceBlock_opcode_logger_limit_counts_steps(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceBlock")] string method,
        [Values] bool streamMode, [Values(0, 2, 4, 10, 20)] int limit) =>
        AssertOpcodeStepLimit(method, streamMode, limit);

    [Test]
    public Task Debug_traceBlock_opcode_logger_step_limit_preserves_buffered_byte_cap(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceBlock")] string method) =>
        AssertOpcodeStepLimit(method, streamMode: false, limit: 4, capBufferedTrace: true);

    private static async Task AssertOpcodeStepLimit(string method, bool streamMode, int limit, bool capBufferedTrace = false)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        object selector = TraceBlockSelector(method, block);
        string unlimited = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector, new { streamMode });
        if (capBufferedTrace) context.Blockchain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize = 1;
        string limited = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, selector, new { streamMode, limit });

        JToken expected = JToken.Parse(unlimited);
        JArray transactions = (JArray)expected["result"]!;
        Assert.That(transactions, Has.Count.EqualTo(2));
        foreach (JToken transaction in transactions)
        {
            JArray entries = (JArray)transaction["result"]!["structLogs"]!;
            Assert.That(entries.Count, Is.GreaterThan(1));
            int expectedLimit = capBufferedTrace ? 1 : limit;
            if (expectedLimit > 0)
                while (entries.Count > expectedLimit)
                    entries.RemoveAt(entries.Count - 1);
        }

        Assert.That(JToken.DeepEquals(JToken.Parse(limited), expected), Is.True, limited);
    }

    private static object TraceBlockSelector(string method, Block block) => method switch
    {
        "debug_traceBlockByNumber" => block.Number,
        "debug_traceBlockByHash" => block.Hash!,
        _ => Rlp.Encode(block).ToHexString(true)
    };

    [Test]
    public async Task Debug_traceBlock_native_tracer_streams_the_buffered_json(
        [Values("debug_traceBlock", "debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values(NativeCallTracer.CallTracer, "flatCallTracer", NativePrestateTracer.PrestateTracer)] string tracer,
        [Values(0, 1)] int limit)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        object blockParameter = method switch
        {
            "debug_traceBlock" => Rlp.Encode(block).ToHexString(true),
            "debug_traceBlockByNumber" => block.Number,
            _ => block.Hash!
        };

        using JsonRpcResponse response = await RpcTest.TestRequest(context.DebugRpcModule, method, blockParameter, new { tracer, streamMode = true, limit });
        string streamed = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, blockParameter, new { tracer, streamMode = true, limit });
        string buffered = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, blockParameter, new { tracer, streamMode = false });
        string limitedBuffered = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, blockParameter, new { tracer, streamMode = false, limit });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.TryGetStreamableResult(out IStreamableResult? result) ? result : null, Is.InstanceOf<GethLikeTxTraceStreamingBlockResult>(), "precondition: the block is streamed");
            Assert.That((JArray)JToken.Parse(streamed)["result"]!, Has.Count.EqualTo(block.Transactions.Length), streamed);
            Assert.That(streamed, Is.EqualTo(buffered));
            Assert.That(limitedBuffered, Is.EqualTo(buffered));
        }
    }

    [Test]
    public async Task Debug_traceBlock_native_tracer_with_malformed_config_fails_before_streaming(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values(NativeCallTracer.CallTracer, "flatCallTracer", NativePrestateTracer.PrestateTracer)] string tracer)
    {
        using Context context = await Context.Create();
        Block block = await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        object blockParameter = method == "debug_traceBlockByNumber" ? block.Number : block.Hash!;
        // Each tracer rejects the mistyped field of its own config and ignores the others.
        var tracerConfig = new { withLog = "yes", diffMode = "yes", includePrecompiles = "yes" };

        JToken response = JToken.Parse(await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, blockParameter, new { tracer, tracerConfig, streamMode = true }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["error"], Is.Not.Null, response.ToString());
            Assert.That(response["result"], Is.Null, response.ToString());
        }
    }

    [Test]
    public async Task Debug_traceBlock_empty_body_keeps_outer_rlp_strictness(
        [Values("empty", "empty-list", "extra-field", "valid")] string inputKind, [Values] bool streaming)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        Block block = await chain.AddBlock();
        byte[] input = inputKind switch
        {
            "empty" => [],
            "empty-list" => [0xc0],
            _ => Rlp.Encode(block)
        };
        if (inputKind == "extra-field")
        {
            input = RlpTestHelper.WithTrailingItem(input);
        }
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlock", input);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            if (inputKind == "valid")
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That((JArray)json["result"]!, Is.Empty, response);
            }
            else
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"], Does.StartWith("could not decode block:"), response);
                Assert.That(json["result"], Is.Null, response);
            }
        }
    }

    [Test]
    public async Task Debug_traceBlock_with_invalid_rlp()
    {
        using Context context = await Context.Create();

        const string expected = """{"jsonrpc":"2.0","error":{"code":-32602,"message":"invalid argument 0"},"id":67}""";
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlock", "xxx");

        Assert.That(JsonElement.DeepEquals(
            JsonDocument.Parse(response).RootElement,
            JsonDocument.Parse(expected).RootElement),
            response);
    }

    [Test]
    public async Task Debug_traceBlockFromFile_matches_debug_traceBlock([Values("head", "genesis", "tracer-error")] string content)
    {
        using Context context = await Context.Create();
        await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        byte[] blockRlp = Rlp.Encode(content == "genesis" ? context.Blockchain.BlockTree.FindBlock(0) : context.Blockchain.BlockTree.Head);
        string fileName = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(fileName, blockRlp);
            // A tracer error that reads like a decoding failure must not be taken for one.
            const string script = "{fault:function(){},setup:function(){throw 'could not decode block metadata';},result:function(){return {};}}";
            object options = content == "tracer-error"
                ? new Dictionary<string, object> { ["tracer"] = "muxTracer", ["tracerConfig"] = new Dictionary<string, object> { [script] = new { } } }
                : new GethTraceOptions { Tracer = "callTracer" };

            string expected = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlock", blockRlp.ToHexString(true), options);
            string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockFromFile", fileName, options);

            Assert.That(JsonElement.DeepEquals(JsonDocument.Parse(response).RootElement, JsonDocument.Parse(expected).RootElement),
                $"{response}{Environment.NewLine}{expected}");
        }
        finally
        {
            File.Delete(fileName);
        }
    }

    [TestCase("missing", ErrorCodes.InvalidInput, "could not read file: .+")]
    [TestCase("directory", ErrorCodes.InvalidInput, "could not read file: .+")]
    [TestCase("nul", ErrorCodes.InvalidInput, "could not read file: .+")]
    [TestCase("oversized", ErrorCodes.InvalidInput, "could not read file: larger than 2 bytes")]
    [TestCase("relative", ErrorCodes.InvalidParams, "file path must be an absolute local path")]
    [TestCase("unc", ErrorCodes.InvalidParams, "file path must be an absolute local path")]
    [TestCase("device-unc", ErrorCodes.InvalidParams, "file path must be an absolute local path")]
    // RLP diagnostics would quote the file's bytes.
    [TestCase("garbage", ErrorCodes.InvalidInput, "could not decode block")]
    public async Task Debug_traceBlockFromFile_fails(string kind, int code, string message)
    {
        using Context context = await Context.Create();
        context.Blockchain.RpcConfig.MaxRequestBodySize = 2;
        string fileName = kind switch
        {
            "directory" => Path.GetTempPath(),
            "nul" => Path.Combine(Path.GetTempPath(), "a\0b"),
            "oversized" or "garbage" => Path.GetTempFileName(),
            "relative" => Path.GetRandomFileName(),
            "unc" => "//localhost/share/block.rlp",
            "device-unc" => @"\??\UNC\localhost\share\block.rlp",
            _ => Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())
        };
        try
        {
            if (kind == "oversized") await File.WriteAllBytesAsync(fileName, [0xc2, 0x80, 0x80]);
            if (kind == "garbage") await File.WriteAllBytesAsync(fileName, [0x01, 0x02]);

            string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockFromFile", fileName);

            JsonElement error = JsonDocument.Parse(response).RootElement.GetProperty("error");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(code), response);
                Assert.That(error.GetProperty("message").GetString(), Does.Match($"^{message}$"), response);
            }
        }
        finally
        {
            if (kind is "oversized" or "garbage") File.Delete(fileName);
        }
    }

    [Test]
    public async Task Debug_traceBlockFromFile_checks_request_deadline_before_opening_file()
    {
        using Context context = await Context.Create();
        string missingFile = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            context.DebugRpcModule.debug_traceBlockFromFile(missingFile, new GethTraceOptions(), new CancellationToken(canceled: true)));
    }

    [Test]
    public async Task Debug_traceBlockFromFile_read_stops_when_request_deadline_expires_mid_read()
    {
        using CancellationTokenSource cancellation = new();
        using CancelOnReadStream stream = new(cancellation);

        await Assert.ThrowsAsync<OperationCanceledException>(() => DebugRpcModule.ReadExactlyAsync(stream, 2, cancellation.Token));
        Assert.That(stream.Reads, Is.EqualTo(1));
    }

    /// <summary>Returns one byte per read and cancels the deadline, ignoring the token it is given.</summary>
    private sealed class CancelOnReadStream(CancellationTokenSource cancellation) : MemoryStream(new byte[2])
    {
        public int Reads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            cancellation.Cancel();
            return base.ReadAsync(buffer[..1], CancellationToken.None);
        }
    }

    [TestCaseSource(nameof(TraceBlockSource))]
    public async Task Debug_traceBlock(Func<TestRpcBlockchain, Transaction[]> factory, GethTraceOptions options, string expected)
    {
        using Context context = await Context.Create();

        await context.Blockchain.AddBlock(factory(context.Blockchain));

        string rlp = Rlp.Encode(context.Blockchain.BlockTree.Head).ToHexString(true);
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlock", rlp, options);

        Assert.That(JsonElement.DeepEquals(
                JsonDocument.Parse(response).RootElement,
                JsonDocument.Parse(expected).RootElement),
            response);
    }

    [TestCaseSource(nameof(TraceBlockSource))]
    public async Task Debug_traceBlockByNumber(Func<TestRpcBlockchain, Transaction[]> factory, GethTraceOptions options, string expected)
    {
        using Context context = await Context.Create();

        await context.Blockchain.AddBlock(factory(context.Blockchain));

        ulong blockNumber = context.Blockchain.BlockTree.Head!.Number;
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByNumber", blockNumber, options);

        Assert.That(JsonElement.DeepEquals(
                JsonDocument.Parse(response).RootElement,
                JsonDocument.Parse(expected).RootElement),
            response);
    }

    [TestCaseSource(nameof(TraceBlockSource))]
    public async Task Debug_traceBlockByHash(Func<TestRpcBlockchain, Transaction[]> factory, GethTraceOptions options, string expected)
    {
        using Context context = await Context.Create();

        await context.Blockchain.AddBlock(factory(context.Blockchain));

        Hash256? blockHash = context.Blockchain.BlockTree.Head!.Hash;
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceBlockByHash", blockHash, options);

        Assert.That(JsonElement.DeepEquals(
                JsonDocument.Parse(response).RootElement,
                JsonDocument.Parse(expected).RootElement),
            response);
    }

    [Test]
    public async Task Debug_traceBlockByHash_does_not_fail_bal_validation_when_tracing_osaka_block()
    {
        using Context context = await Context.Create(new TestSingleReleaseSpecProvider(Osaka.Instance));

        await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));

        Hash256 blockHash = context.Blockchain.BlockTree.Head!.Hash!;
        JsonRpcResponse response = await RpcTest.TestRequest(
            context.DebugRpcModule,
            "debug_traceBlockByHash",
            blockHash,
            new GethTraceOptions { Tracer = NativePrestateTracer.PrestateTracer });

        RpcTest.AssertSuccess<IReadOnlyCollection<GethLikeTxTrace>>(response);
    }

    private static IEnumerable<TestCaseData> TraceBlockSource()
    {
        Func<TestRpcBlockchain, Transaction[]> transactions = CreateTraceBlockTransactions;

        yield return new TestCaseData(
            transactions,
            new GethTraceOptions(),
            """
            {
                "jsonrpc": "2.0",
                "result": [
                    {
                        "result": {
                            "gas": 87700,
                            "failed": false,
                            "returnValue": "0x",
                            "structLogs": [
                                { "pc": 0, "op": "PUSH32", "gas": 46536, "gasCost": 3, "depth": 1, "stack": [] },
                                { "pc": 33, "op": "PUSH1", "gas": 46533, "gasCost": 3, "depth": 1, "stack": ["0x6000602055000000000000000000000000000000000000000000000000000000"] },
                                { "pc": 35, "op": "MSTORE", "gas": 46530, "gasCost": 6, "depth": 1, "stack": ["0x6000602055000000000000000000000000000000000000000000000000000000", "0x0"] },
                                { "pc": 36, "op": "PUSH32", "gas": 46524, "gasCost": 3, "depth": 1, "stack": [] },
                                { "pc": 69, "op": "PUSH1", "gas": 46521, "gasCost": 3, "depth": 1, "stack": ["0x0"] },
                                { "pc": 71, "op": "PUSH1", "gas": 46518, "gasCost": 3, "depth": 1, "stack": ["0x0", "0x6"] },
                                { "pc": 73, "op": "PUSH1", "gas": 46515, "gasCost": 3, "depth": 1, "stack": ["0x0", "0x6", "0x0"] },
                                { "pc": 75, "op": "CREATE2", "gas": 46512, "gasCost": 32006, "depth": 1, "stack": ["0x0", "0x6", "0x0", "0x0"] },
                                { "pc": 0, "op": "PUSH1", "gas": 14280, "gasCost": 3, "depth": 2, "stack": [] },
                                { "pc": 2, "op": "PUSH1", "gas": 14277, "gasCost": 3, "depth": 2, "stack": ["0x0"] },
                                { "pc": 4, "op": "SSTORE", "gas": 14274, "gasCost": 2200, "depth": 2, "stack": ["0x0", "0x20"], "storage": { "0x0000000000000000000000000000000000000000000000000000000000000020": "0x0000000000000000000000000000000000000000000000000000000000000000" } },
                                { "pc": 5, "op": "STOP", "gas": 12074, "gasCost": 0, "depth": 2, "stack": [] },
                                { "pc": 76, "op": "STOP", "gas": 12300, "gasCost": 0, "depth": 1, "stack": ["0x28156f6fdeeffd5667d51bb8d7d5069a920e0837"] }
                            ]
                        },
                        "txHash": "0xb5a78a1eda0ae98d4f62eec3e0b7f5bf81810cd57bc75006b611982667bcdbe7"
                    },
                    {
                        "result": {
                            "gas": 56141,
                            "failed": false,
                            "returnValue": "0x",
                            "structLogs": [
                                { "pc": 0, "op": "PUSH1", "gas": 46480, "gasCost": 3, "depth": 1, "stack": [] },
                                { "pc": 2, "op": "PUSH1", "gas": 46477, "gasCost": 3, "depth": 1, "stack": ["0x0"] },
                                { "pc": 4, "op": "PUSH1", "gas": 46474, "gasCost": 3, "depth": 1, "stack": ["0x0", "0x0"] },
                                { "pc": 6, "op": "PUSH1", "gas": 46471, "gasCost": 3, "depth": 1, "stack": ["0x0", "0x0", "0x0"] },
                                { "pc": 8, "op": "PUSH1", "gas": 46468, "gasCost": 3, "depth": 1, "stack": ["0x0", "0x0", "0x0", "0x0"] },
                                { "pc": 10, "op": "PUSH20", "gas": 46465, "gasCost": 3, "depth": 1, "stack": ["0x0", "0x0", "0x0", "0x0", "0x0"] },
                                { "pc": 31, "op": "PUSH3", "gas": 46462, "gasCost": 3, "depth": 1, "stack": ["0x0", "0x0", "0x0", "0x0", "0x0", "0x28156f6fdeeffd5667d51bb8d7d5069a920e0837"] },
                                { "pc": 35, "op": "CALL", "gas": 46459, "gasCost": 45774, "depth": 1, "stack": ["0x0", "0x0", "0x0", "0x0", "0x0", "0x28156f6fdeeffd5667d51bb8d7d5069a920e0837", "0x186a0"] },
                                { "pc": 36, "op": "STOP", "gas": 43859, "gasCost": 0, "depth": 1, "stack": ["0x1"] }
                            ]
                        },
                        "txHash": "0xdb3d8694a97364e8628aeb18993520ea6bac0b65b02eed1abddaaed1ddd04e7b"
                    }
                ],
                "id": 67
            }
            """
        )
        { TestName = "Contract with blockMemoryTracer" };

        yield return new TestCaseData(
            transactions,
            new GethTraceOptions { Tracer = "{gasUsed: [], step: function(log) { this.gasUsed.push(log.getGas()); }, result: function() { return this.gasUsed; }, fault: function(){}}" },
            """
            {
                "jsonrpc": "2.0",
                "result": [
                    {
                        "result": [46536,46533,46530,46524,46521,46518,46515,46512,14280,14277,14274,12074,12300],
                        "txHash": "0xb5a78a1eda0ae98d4f62eec3e0b7f5bf81810cd57bc75006b611982667bcdbe7"
                    },
                    {
                        "result": [46480,46477,46474,46471,46468,46465,46462,46459,43859],
                        "txHash": "0xdb3d8694a97364e8628aeb18993520ea6bac0b65b02eed1abddaaed1ddd04e7b"
                    }
                ],
                "id": 67
            }
            """
        )
        { TestName = "Contract with javaScriptTracer" };

        yield return new TestCaseData(
            transactions,
            new GethTraceOptions { Tracer = Native4ByteTracer.FourByteTracer },
            """
            {
                "jsonrpc": "2.0",
                "result": [
                    {
                        "result": {},
                        "txHash": "0xb5a78a1eda0ae98d4f62eec3e0b7f5bf81810cd57bc75006b611982667bcdbe7"
                    },
                    {
                        "result": {},
                        "txHash": "0xdb3d8694a97364e8628aeb18993520ea6bac0b65b02eed1abddaaed1ddd04e7b"
                    }
                ],
                "id": 67
            }
            """
        )
        { TestName = "Contract with " + Native4ByteTracer.FourByteTracer };

        yield return new TestCaseData(
            transactions,
            new GethTraceOptions { Tracer = NativeNoopTracer.NoopTracer },
            """
            {
                "jsonrpc": "2.0",
                "result": [
                    {
                        "result": {},
                        "txHash": "0xb5a78a1eda0ae98d4f62eec3e0b7f5bf81810cd57bc75006b611982667bcdbe7"
                    },
                    {
                        "result": {},
                        "txHash": "0xdb3d8694a97364e8628aeb18993520ea6bac0b65b02eed1abddaaed1ddd04e7b"
                    }
                ],
                "id": 67
            }
            """
        )
        { TestName = "Contract with " + NativeNoopTracer.NoopTracer };

        yield return new TestCaseData(
            transactions,
            new GethTraceOptions { Tracer = NativeCallTracer.CallTracer },
            """
            {
                "jsonrpc": "2.0",
                "result": [
                    {
                        "result": {
                            "type": "CREATE",
                            "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
                            "to": "0x0ffd3e46594919c04bcfd4e146203c8255670828",
                            "value": "0x1",
                            "gas": "0x186a0",
                            "gasUsed": "0x15694",
                            "input": "0x7f60006020550000000000000000000000000000000000000000000000000000006000527f0000000000000000000000000000000000000000000000000000000000000000600660006000f500",
                            "calls": [
                                {
                                    "type": "CREATE2",
                                    "from": "0x0ffd3e46594919c04bcfd4e146203c8255670828",
                                    "to": "0x28156f6fdeeffd5667d51bb8d7d5069a920e0837",
                                    "value": "0x0",
                                    "gas": "0x37c8",
                                    "gasUsed": "0x89e",
                                    "input": "0x600060205500"
                                }
                            ]
                        },
                        "txHash": "0xb5a78a1eda0ae98d4f62eec3e0b7f5bf81810cd57bc75006b611982667bcdbe7"
                    },
                    {
                        "result": {
                            "type": "CREATE",
                            "from": "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099",
                            "to": "0x6b5887043de753ecfa6269f947129068263ffbe2",
                            "value": "0x1",
                            "gas": "0x186a0",
                            "gasUsed": "0xdb4d",
                            "input": "0x600060006000600060007328156f6fdeeffd5667d51bb8d7d5069a920e0837620186a0f100",
                            "calls": [
                                {
                                    "type": "CALL",
                                    "from": "0x6b5887043de753ecfa6269f947129068263ffbe2",
                                    "to": "0x28156f6fdeeffd5667d51bb8d7d5069a920e0837",
                                    "value": "0x0",
                                    "gas": "0xa8a6",
                                    "gasUsed": "0x0",
                                    "input": "0x"
                                }
                            ]
                        },
                        "txHash": "0xdb3d8694a97364e8628aeb18993520ea6bac0b65b02eed1abddaaed1ddd04e7b"
                    }
                ],
                "id": 67
            }
            """
        )
        { TestName = "Contract with " + NativeCallTracer.CallTracer };

        yield return new TestCaseData(
            transactions,
            new GethTraceOptions { Tracer = NativePrestateTracer.PrestateTracer },
            """
            {
                "jsonrpc": "2.0",
                "result": [
                    {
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
                        "txHash": "0xb5a78a1eda0ae98d4f62eec3e0b7f5bf81810cd57bc75006b611982667bcdbe7"
                    },
                    {
                        "result": {
                            "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099": {
                                "balance": "0x3635c9adc5de9db350",
                                "nonce": 4,
                                "code": "0xabcd",
                                "codeHash": "0xdbe576b4818846aa77e82f4ed5fa78f92766b141f282d36703886d196df39322"
                            },
                            "0x475674cb523a0a2736b7f7534390288fce16982c": {
                                "balance": "0x24cac"
                            },
                            "0x28156f6fdeeffd5667d51bb8d7d5069a920e0837": {
                                "balance": "0x0",
                                "nonce": 1
                            }
                        },
                        "txHash": "0xdb3d8694a97364e8628aeb18993520ea6bac0b65b02eed1abddaaed1ddd04e7b"
                    }
                ],
                "id": 67
            }
            """
        )
        { TestName = "Contract with " + NativePrestateTracer.PrestateTracer };
    }

    private static Transaction[] CreateTraceBlockTransactions(TestRpcBlockchain blockchain)
    {
        ulong nonce = blockchain.ReadOnlyState.GetNonce(TestItem.AddressA);
        byte[] contract = Prepare.EvmCode
            .PushData(0)
            .PushData(32)
            .Op(Instruction.SSTORE)
            .Op(Instruction.STOP)
            .Done;

        byte[] salt = new byte[32];
        byte[] deployment = Prepare.EvmCode
            .Create2(contract, salt, 0)
            .Op(Instruction.STOP)
            .Done;

        Address deployingContractAddress = ContractAddress.From(TestItem.PrivateKeyA.Address, nonce);
        Address deploymentAddress = ContractAddress.From(deployingContractAddress, salt, contract);

        byte[] call = Prepare.EvmCode
            .Call(deploymentAddress, 100000)
            .Op(Instruction.STOP)
            .Done;

        return
        [
            Build.A.Transaction
                .WithNonce(nonce)
                .WithCode(deployment)
                .WithGasLimit(100000)
                .SignedAndResolved(TestItem.PrivateKeyA)
                .TestObject,

            Build.A.Transaction
                .WithNonce(nonce + 1)
                .WithCode(call)
                .WithGasLimit(100000)
                .SignedAndResolved(TestItem.PrivateKeyA)
                .TestObject,
        ];
    }

    [Test]
    public Task GethLikeTxTraceStreamingResult_WriteToAsync_produces_same_json_as_serializer(
        [Values(1, 100, 1000)] int traceCount, [Values] bool errors) =>
        AssertBlockResultSerialization(traceCount, errors, includeErrorResult: false);

    [Test]
    public Task GethLikeTxTraceStreamingResult_specified_errors_include_null_results(
        [Values(1, 100, 1000)] int traceCount, [Values] bool errors) =>
        AssertBlockResultSerialization(traceCount, errors, includeErrorResult: true);

    private static async Task AssertBlockResultSerialization(int traceCount, bool errors, bool includeErrorResult)
    {
        List<GethLikeTxTrace> traces = [with(traceCount)];
        for (int i = 0; i < traceCount; i++)
        {
            GethLikeTxTrace trace = new();
            trace.TxHash = new Core.Crypto.Hash256(Keccak.Compute(i.ToString()).Bytes);
            if (errors && i % 2 == 0) trace.TraceError = "tracer failure";
            trace.Entries.Add(new GethTxTraceEntry { ProgramCounter = i, Opcode = "STOP", Gas = 21000, GasCost = 0, Depth = 1 });
            traces.Add(trace);
        }

        using GethLikeTxTraceStreamingResult result = new(traces) { IncludeErrorResult = includeErrorResult };

        string streamedJson = await StreamToStringAsync(result);

        string stjJson = JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions);

        Assert.That(JsonElement.DeepEquals(
            JsonDocument.Parse(streamedJson).RootElement,
            JsonDocument.Parse(stjJson).RootElement),
            $"Streamed JSON differs from serializer output for {traceCount} traces");
        using GethLikeTxTraceCollection roundTrip = JsonSerializer.Deserialize<GethLikeTxTraceCollection>(streamedJson, EthereumJsonSerializer.JsonOptions)!;
        Assert.That(roundTrip.Traces.Select(trace => trace.TraceError), Is.EqualTo(traces.Select(trace => trace.TraceError)));
        if (errors)
        {
            JToken first = JArray.Parse(streamedJson)[0];
            using (Assert.EnterMultipleScope())
            {
                Assert.That((string?)first["error"], Is.EqualTo("tracer failure"));
                if (includeErrorResult) Assert.That(first["result"]?.Type, Is.EqualTo(JTokenType.Null));
                else Assert.That(first["result"], Is.Null);
            }
        }
    }

    [Test]
    public async Task Streamed_call_trace_nested_to_max_call_depth_serializes([Values] bool blockResult)
    {
        using NativeCallTracerCallFrame root = new() { Type = Instruction.CALL, Error = "a<b" };
        NativeCallTracerCallFrame current = root;
        for (int depth = 1; depth < VirtualMachineStatics.MaxCallDepth; depth++)
        {
            NativeCallTracerCallFrame child = new() { Type = Instruction.CALL };
            current.Calls.Add(child);
            current = child;
        }

        GethLikeTxTrace trace = new() { TxHash = TestItem.KeccakA, CustomTracerResult = new GethLikeCustomTrace { Value = root } };
        using IDisposable result = blockResult
            ? new GethLikeTxTraceStreamingBlockResult(
                (writer, _, _) => JsonSerializer.Serialize(writer, trace, EthereumJsonSerializer.JsonOptions),
                new CancellationTokenSource(),
                LimboLogs.Instance.GetClassLogger<DebugRpcModuleTests>())
            : new GethLikeTxTraceStreamingResult([trace]);

        string streamedJson = await StreamToStringAsync((IStreamableResult)result);

        using JsonDocument document = JsonDocument.Parse(streamedJson, new JsonDocumentOptions { MaxDepth = EthereumJsonSerializer.DefaultMaxDepth });
        Assert.That(streamedJson, Does.Contain("\"error\":\"a<b\""), "string values must use the serializer's encoder");
    }

    private static async Task<string> StreamToStringAsync(IStreamableResult result)
    {
        // remove buffer limit hits from the equation by using an unbounded Pipe
        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 0));
        await result.WriteToAsync(pipe.Writer, CancellationToken.None);
        await pipe.Writer.CompleteAsync();

        ReadResult readResult = await pipe.Reader.ReadAsync();
        string streamedJson = Encoding.UTF8.GetString(readResult.Buffer);
        pipe.Reader.AdvanceTo(readResult.Buffer.End);
        return streamedJson;
    }

    [Test]
    public async Task Debug_traceBlock_returns_error_for_genesis(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values(null, "bad")] string? timeout)
    {
        using Context context = await Context.Create();

        object? arg = method switch
        {
            "debug_traceBlockByNumber" => context.Blockchain.BlockTree.Genesis!.Number,
            _ => context.Blockchain.BlockTree.Genesis!.Hash
        };

        object options = timeout is null ? new GethTraceOptions() : new { tracer = NativeNoopTracer.NoopTracer, timeout };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, arg, options);

        using JsonDocument doc = JsonDocument.Parse(response);
        JsonElement root = doc.RootElement;

#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
        Assert.That(root.TryGetProperty("error", out JsonElement error), Is.True, "Missing 'error' field");
#pragma warning restore NUnit2045
        Assert.That(error.GetProperty("message").GetString(), Is.EqualTo("genesis is not traceable"));
        Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(-32000));
    }

    [Test]
    public async Task Debug_traceBlock_routes_reject_malformed_timeout_before_stream_commit(
        [Values("debug_traceBlock", "debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceBadBlock")] string method)
    {
        using Context context = await Context.Create();
        await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));
        if (method == "debug_traceBadBlock")
            context.Blockchain.Container.Resolve<IBadBlockStore>().Insert(context.Blockchain.BlockTree.Head!);
        object? argument = method switch
        {
            "debug_traceBlock" => Rlp.Encode(context.Blockchain.BlockTree.Head).ToHexString(true),
            "debug_traceBlockByNumber" => context.Blockchain.BlockTree.Head!.Number,
            _ => context.Blockchain.BlockTree.Head!.Hash
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, argument,
            new { timeout = "bad", streamMode = true });
        using JsonDocument document = JsonDocument.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.RootElement.TryGetProperty("result", out _), Is.False);
            Assert.That(document.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InvalidInput));
            Assert.That(document.RootElement.GetProperty("error").GetProperty("message").GetString(), Is.EqualTo("time: invalid duration \"bad\""));
        }
    }

    [Test]
    public async Task Debug_traceBlock_json_rpc_request_returns_valid_json([Values("debug_traceBlock", "debug_traceBlockByNumber", "debug_traceBlockByHash")] string method)
    {
        using Context context = await Context.Create();
        await context.Blockchain.AddBlock(CreateTraceBlockTransactions(context.Blockchain));

        object? arg = method switch
        {
            "debug_traceBlock" => Rlp.Encode(context.Blockchain.BlockTree.Head).ToHexString(true),
            "debug_traceBlockByNumber" => context.Blockchain.BlockTree.Head!.Number,
            _ => context.Blockchain.BlockTree.Head!.Hash
        };

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, arg, new GethTraceOptions());

        TestContext.Out.WriteLine(response);

        using JsonDocument doc = JsonDocument.Parse(response);
        JsonElement root = doc.RootElement;

#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(root.TryGetProperty("result", out JsonElement resultArray), Is.True, "Missing 'result' field");
#pragma warning restore NUnit2045
        Assert.That(resultArray.ValueKind, Is.EqualTo(JsonValueKind.Array), "'result' must be an array");
        Assert.That(resultArray.GetArrayLength(), Is.GreaterThan(0), "Result array must not be empty");

        foreach (JsonElement entry in resultArray.EnumerateArray())
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(entry.TryGetProperty("result", out _), Is.True, "Each entry must have 'result'");
                Assert.That(entry.TryGetProperty("txHash", out _), Is.True, "Each entry must have 'txHash'");
            }
        }
    }


    [Test]
    public async Task Capture_does_not_mask_opaque_getter_engine_failure()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        ScriptEngineException failure = Assert.Throws<ScriptEngineException>(() =>
        {
            using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
                "{fault:function(){},get result(){throw Error('getter failure');}}", true);
        })!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure.Message, Does.Contain("script exception is pending"));
            Assert.That(JavaScriptTraceFailure.IsRecoverable(failure), Is.False);
        }
    }

    [Test]
    public async Task Capture_mode_handles_null_only_at_callback_boundaries(
        [Values("setup", "result", "step", "return")] string callback, [Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        GethTraceOptions options = new()
        {
            CaptureJavaScriptErrors = capture,
            Tracer = "{fault:function(){},setup:function(){" + (callback == "setup" ? "throw null;" : "")
                + "},step:function(){" + (callback == "step" ? "throw null;" : "")
                + "},result:function(){" + (callback == "result" ? "throw null;" : "return null;") + "}}"
        };
        GethLikeTxTrace Trace()
        {
            using Engine engine = new(Prague.Instance);
            using GethLikeJavaScriptTxTracer tracer = new(engine, new JavaScriptDb(chain.MainWorldState),
                new JavaScriptContext { TxHash = TestItem.KeccakA }, options);
            if (callback == "step") tracer.SetOperationStack(default);
            return tracer.BuildResult();
        }
        if (capture && callback == "setup")
        {
            JavaScriptTraceFailure failure = Assert.Throws<JavaScriptTraceFailure>(() => { using GethLikeTxTrace result = Trace(); })!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure.InnerException, Is.InstanceOf<ScriptEngineException>());
                Assert.That(JavaScriptTraceFailure.IsRecoverable(failure), Is.True);
            }
        }
        else if (capture || callback == "return")
        {
            using GethLikeTxTrace result = Trace();
            Assert.That(result.TraceError is null, Is.EqualTo(callback == "return"));
        }
        else
        {
            InvalidDataException failure = Assert.Throws<InvalidDataException>(() => Trace())!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure.Message, Is.EqualTo(callback == "setup" ? "null" : $"null in server-side tracer function '{callback}'"));
                Assert.That(failure.InnerException, Is.InstanceOf<ScriptEngineException>());
            }
        }
    }

    [Test]
    public async Task Capture_setup_keeps_input_diagnostics_and_unrecoverable_boundaries(
        [Values("input", "host", "fatal", "cancellation", "interrupt", "input-interrupt")] string kind)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        Action fail = kind switch
        {
            "input" => () => engine.AbortInput("setup input marker"),
            "host" => () => throw new InvalidOperationException("setup host failure"),
            "fatal" => () => throw CreateException(true, true, null),
            "cancellation" => () => throw new OperationCanceledException(),
            "interrupt" => engine.Interrupt,
            _ => () => { engine.AbortInput("setup input marker"); engine.Interrupt(); }
        };
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(action){globalThis.failSetup=action;}}"))
            installer.InvokeMethod("install", fail);
        Exception exception = Assert.Catch(() =>
        {
            using GethLikeJavaScriptTxTracer _ = new(engine, new JavaScriptDb(chain.MainWorldState), new JavaScriptContext(),
                new GethTraceOptions
                {
                    CaptureJavaScriptErrors = true,
                    Timeout = TimeSpan.Zero,
                    Tracer = "{fault:function(){},setup:function(){failSetup();throw null;},result:function(){return {};}}"
                });
        })!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JavaScriptTraceFailure.IsRecoverable(exception), Is.EqualTo(kind == "input"), exception.ToString());
            if (kind == "input")
            {
                Assert.That(exception, Is.TypeOf<JavaScriptTraceFailure>());
                Assert.That(exception.Message, Is.EqualTo("setup input marker"));
                Assert.That(exception.InnerException, Is.Not.Null);
            }
            else Assert.That(exception, Is.Not.TypeOf<JavaScriptTraceFailure>());
        }
    }

    [Test]
    public async Task Result_json_preserves_unrecoverable_failures(
        [Values("host", "fatal", "cancellation", "interrupt")] string kind, [Values("result-getter", "toJSON", "valueOf", "toString")] string phase)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        Action fail = kind switch
        {
            "host" => () => throw new InvalidOperationException("result host failure"),
            "fatal" => () => throw CreateException(true, true, null),
            "cancellation" => () => throw new OperationCanceledException(),
            _ => engine.Interrupt
        };
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(action){globalThis.failResult=action;}}"))
            installer.InvokeMethod("install", fail);
        string value = ResultSerializationHook(phase, "failResult();");
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},result:function(){return " + value + ";}}", true);
        Exception failure = Assert.Catch(() => tracer.BuildResult())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Is.Not.TypeOf<JavaScriptTraceFailure>());
            Assert.That(JavaScriptTraceFailure.IsRecoverable(failure), Is.False);
        }
    }

    [Test]
    public async Task Result_json_active_cycle_is_rejected([Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},result:function(){var n=0;var o={get self(){return n++===0?o:1;}};return o;}}", capture);
        if (capture)
        {
            using GethLikeTxTrace result = tracer.BuildResult();
            Assert.That(result.TraceError, Is.EqualTo(JavaScriptResultDepthError));
        }
        else
            Assert.That(() => tracer.BuildResult(), Throws.TypeOf<JavaScriptTraceFailure>().With.Message.EqualTo(JavaScriptResultDepthError));
    }

    [Test]
    public async Task Result_json_null_throw_is_a_script_failure([Values("result-getter", "toJSON", "valueOf", "toString")] string phase, [Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        string value = ResultSerializationHook(phase, "throw null;");
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},result:function(){return " + value + ";}}", capture);
        if (capture)
        {
            using GethLikeTxTrace result = tracer.BuildResult();
            Assert.That(result.TraceError, Is.Not.Null.And.Not.EqualTo(JavaScriptResultDepthError));
        }
        else
        {
            InvalidDataException failure = Assert.Throws<InvalidDataException>(() => tracer.BuildResult())!;
            Assert.That(failure.InnerException, Is.InstanceOf<ScriptEngineException>());
        }
    }

    [Test]
    public async Task Result_json_preserves_input_abort_diagnostic([Values("result-getter", "toJSON", "valueOf", "toString")] string phase, [Values] bool stack)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        string invalidRead = stack ? "saved.stack.peek(-1)" : "saved.memory.slice(-1,1)";
        string body = "try{" + invalidRead + ";}catch(e){}return 'input abort was swallowed';";
        string value = ResultSerializationHook(phase, body);
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},step:function(log){this.saved=log;},result:function(){var saved=this.saved;return " + value + ";}}", true);
        tracer.SetOperationStack(default);
        using GethLikeTxTrace result = tracer.BuildResult();
        Assert.That(result.TraceError, Is.EqualTo(stack
            ? "tracer accessed out of bound stack: size 0, index -1"
            : "tracer accessed out of bound memory: offset -1, end 1"));
    }

    [Test]
    public async Task Result_json_root_nonfinite_is_rejected([Values("NaN", "Infinity", "-Infinity")] string expression, [Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},result:function(){return " + expression + ";}}", capture);
        string expected = "json: unsupported value: " + (expression == "NaN" ? "NaN" : expression == "Infinity" ? "+Inf" : "-Inf");
        if (capture)
        {
            using GethLikeTxTrace result = tracer.BuildResult();
            Assert.That(result.TraceError, Is.EqualTo(expected));
        }
        else
            Assert.That(() => tracer.BuildResult(), Throws.TypeOf<InvalidDataException>().With.Message.EqualTo(expected));
    }

    [Test]
    public async Task Result_json_script_failure_preserves_diagnostic([Values("result-getter", "toJSON", "valueOf", "toString")] string phase, [Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        string value = ResultSerializationHook(phase, "throw Error('serialization failure');");
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},result:function(){return " + value + ";}}", capture);
        if (capture)
        {
            using GethLikeTxTrace result = tracer.BuildResult();
            Assert.That(result.TraceError, Is.EqualTo("Error: serialization failure"));
        }
        else
        {
            InvalidDataException failure = Assert.Throws<InvalidDataException>(() => tracer.BuildResult())!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure.Message, Is.EqualTo("Error: serialization failure"));
                Assert.That(failure.InnerException, Is.InstanceOf<ScriptEngineException>());
            }
        }
    }

    [Test]
    public async Task Result_json_depth_boundary([Values(4096, 4097)] int depth, [Values] bool array, [Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        string wrap = array ? "[o]" : "{a:o}";
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},result:function(){var o=1;for(var i=0;i<" + depth + ";i++)o=" + wrap + ";return o;}}", capture);
        if (depth > EthereumJsonSerializer.DefaultMaxDepth && !capture)
        {
            Assert.That(() => tracer.BuildResult(), Throws.TypeOf<JavaScriptTraceFailure>().With.Message.EqualTo(JavaScriptResultDepthError));
            return;
        }
        using GethLikeTxTrace result = tracer.BuildResult();
        if (depth > EthereumJsonSerializer.DefaultMaxDepth)
            Assert.That(result.TraceError, Is.EqualTo(JavaScriptResultDepthError));
        else
        {
            Assert.That(result.TraceError, Is.Null);
            string json = JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions);
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = depth });
            Assert.That(document.RootElement.ValueKind, Is.EqualTo(array ? JsonValueKind.Array : JsonValueKind.Object));
        }
    }

    private static string ResultSerializationHook(string phase, string body) => phase switch
    {
        "result-getter" => "{get value(){" + body + "return 1;}}",
        "toJSON" => "{toJSON:function(){" + body + "return 1;}}",
        "valueOf" => "({value:Object.assign(new Number(1),{valueOf:function(){" + body + "return 1;}})})",
        "toString" => "({value:Object.assign(new String('x'),{toString:function(){" + body + "return 'x';}})})",
        _ => "{}"
    };

    [Test]
    public async Task Result_json_overdepth_does_not_read_deeper_getters([Values] bool array, [Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        string wrap = array ? "[o]" : "{a:o}";
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},result:function(){var o={get value(){throw Error('visited beyond limit');}};"
                + "for(var i=1;i<4097;i++)o=" + wrap + ";return o;}}", capture);
        if (capture)
        {
            using GethLikeTxTrace result = tracer.BuildResult();
            Assert.That(result.TraceError, Is.EqualTo(JavaScriptResultDepthError));
        }
        else
            Assert.That(() => tracer.BuildResult(), Throws.TypeOf<JavaScriptTraceFailure>().With.Message.EqualTo(JavaScriptResultDepthError));
    }

    private static IEnumerable<TestCaseData> ResultJsonSemanticsCases()
    {
        (string Name, string Expression, string Expected)[] cases =
        [
            ("toJSON", "Object.defineProperty({x:1},'toJSON',{value:function(key){return 'sentinel:'+key;}})", "\"sentinel:\""),
            ("date", "new Date('2020-01-02T03:04:05.000Z')", "\"2020-01-02T03:04:05.000Z\""),
            ("nested_receiver_key", "({nested:{n:7,toJSON:function(key){return this.n+':'+key;}}})", "{\"nested\":\"7:nested\"}"),
            ("replacement_once", "({toJSON:function(){return {toJSON:function(){throw Error('called twice');},ok:1};}})", "{\"ok\":1}"),
            ("undefined_property", "({a:{toJSON:function(){return undefined;}},b:1})", "{\"b\":1}"),
            ("undefined_array", "[{toJSON:function(){return undefined;}}]", "[null]"),
            ("undefined_root_replacement", "({toJSON:function(){return undefined;}})", "null"),
            ("nonfinite_properties", "({a:NaN,b:Infinity,c:-Infinity})", "{\"a\":null,\"b\":null,\"c\":null}"),
            ("nonfinite_array", "[NaN,Infinity,-Infinity]", "[null,null,null]"),
            ("callable_property", "({a:function(){},b:1})", "{\"b\":1}"),
            ("callable_array", "[function(){},undefined,,Symbol('x')]", "[null,null,null,null]"),
            ("symbol_property", "({a:Symbol('x'),b:1})", "{\"b\":1}"),
            ("value_getter_once", "(function(){var n=0;return {get value(){return ++n;}};})()", "{\"value\":1}"),
            ("own_properties", "Object.create({inherited:1},{own:{value:2,enumerable:true}})", "{\"own\":2}"),
            ("typed_array", "new Uint8Array([0,1,255])", "{\"0\":0,\"1\":1,\"2\":255}"),
            ("big_integer", "bigInt('123456789012345678901234567890')", "\"123456789012345678901234567890\""),
            ("captured_stringify", "(function(){JSON.stringify=function(){throw Error('replaced');};return {ok:1};})()", "{\"ok\":1}"),
            ("proxy_prototype_trap", "new Proxy({a:1},{getPrototypeOf:function(){throw Error('prototype trap');}})", "{\"a\":1}"),
            ("toStringTag_getter", "({get [Symbol.toStringTag](){throw Error('tag getter');},a:1})", "{\"a\":1}"),
            ("boxed_with_array_prototype", "Object.setPrototypeOf(new Number(7),Array.prototype)", "7"),
            ("array_replaced_by_box", "Object.assign([],{toJSON:function(){return new Number(7);}})", "7"),
            ("probe_proxy_keys_once", "(function(){var n=0;return new Proxy({get a(){return n;}},{ownKeys:function(t){n++;return Reflect.ownKeys(t);}});})()", "{\"a\":1}"),
            ("probe_proxy_toJSON_once", "(function(){var n=0;return new Proxy({a:1},{get:function(t,k){if(k==='toJSON')n++;return k==='a'?n:Reflect.get(t,k);}});})()", "{\"a\":1}"),
            ("replacement_box_toJSON_once", "({toJSON:function(){return Object.assign(new Number(7),{toJSON:function(){throw Error('called twice');}});}})", "7"),
            ("boxed_number_coercion_once", "(function(){var n=0,o=new Number(7);o.valueOf=function(){return ++n;};return {n:o};})()", "{\"n\":1}"),
            ("boxed_string_coercion_once", "(function(){var n=0,o=new String('x');o.toString=function(){return 'item'+(++n);};return {s:o};})()", "{\"s\":\"item1\"}"),
            ("raw_json_precision", "JSON.rawJSON('123456789012345678901234567890')", "123456789012345678901234567890"),
            ("raw_json_exponent", "JSON.rawJSON('1e999')", "1e999"),
            ("boxed_number", "new Number(7)", "7"),
            ("boxed_boolean", "new Boolean(false)", "false"),
            ("boxed_string", "new String('hello')", "\"hello\""),
            ("primitive_number", "42", "42"),
            ("primitive_string", "'hello'", "\"hello\""),
            ("primitive_unicode_extension", "'日本'", "\"日本\""),
            ("primitive_null", "null", "{}"),
            ("primitive_undefined", "undefined", "{}"),
            ("primitive_symbol", "Symbol('x')", "{}"),
            ("root_function", "function(){}", "null")
        ];
        foreach ((string name, string expression, string expected) in cases)
            foreach (bool capture in new[] { false, true })
                yield return new TestCaseData(expression, expected, capture).SetName($"Result_json_semantics_{name}_{capture}");
    }

    [TestCaseSource(nameof(ResultJsonSemanticsCases))]
    public async Task Result_json_semantics(string expression, string expected, bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},result:function(ctx,db){return " + expression + ";}}", capture);
        using GethLikeTxTrace result = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TraceError, Is.Null);
            Assert.That(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions), Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task Result_json_replacement_bigint_does_not_run_toJSON_again(
        [Values("root", "property", "array")] string placement, [Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        string value = placement switch
        {
            "property" => "{value:replacement}",
            "array" => "[replacement]",
            _ => "replacement"
        };
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{fault:function(){},result:function(){BigInt.prototype.toJSON=function(){throw Error('BigInt hook ran twice');};"
                + "var replacement={toJSON:function(){return 1n;}};return " + value + ";}}", capture);
        const string expected = "TypeError: Do not know how to serialize a BigInt";
        if (capture)
        {
            using GethLikeTxTrace result = tracer.BuildResult();
            Assert.That(result.TraceError, Is.EqualTo(expected));
        }
        else
            Assert.That(() => tracer.BuildResult(), Throws.TypeOf<InvalidDataException>().With.Message.EqualTo(expected));
    }

    [Test]
    public async Task Result_getter_is_read_once_in_both_modes([Values] bool capture)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
            "{reads:0,fault:function(){},get result(){this.reads++;return function(){return this.reads;};}}", capture);
        using GethLikeTxTrace result = tracer.BuildResult();
        Assert.That(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions), Is.EqualTo("1"));
    }

    [Test]
    public async Task Capture_reads_callbacks_in_geth_order_and_retains_result_replaced_by_setup()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain, """
            {
                order:[],
                get result(){this.order.push('result');return function(){return this.order.join(',');};},
                get fault(){this.order.push('fault');return function(){};},
                get step(){this.order.push('step');return function(){};},
                get enter(){this.order.push('enter');},
                get exit(){this.order.push('exit');},
                get postStep(){this.order.push('postStep');},
                get setup(){this.order.push('setup');return function(){
                    this.order.push('setup-call');
                    Object.defineProperty(this,'result',{value:function(){return 'replacement';}});
                };}
            }
            """);
        using GethLikeTxTrace result = tracer.BuildResult();
        Assert.That(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions),
            Is.EqualTo("\"result,fault,step,enter,exit,postStep,setup,setup-call\""));
    }

    [Test]
    public async Task Capture_retains_a_self_replacing_step_callback()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain, """
            {steps:0,fault:function(){},step:function(){
                this.steps++;this.step=function(){throw Error('replacement');};
            },result:function(){return this.steps;}}
            """);
        tracer.SetOperationStack(default);
        tracer.SetOperationStack(default);
        using GethLikeTxTrace result = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TraceError, Is.Null);
            Assert.That(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions), Is.EqualTo("2"));
        }
    }

    [Test]
    public async Task Capture_validates_required_callbacks_and_pair_before_reading_setup(
        [Values("result", "fault", "pair")] string missing, [Values] bool nonCallable)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        using Engine engine = new(Prague.Instance);
        string properties = missing switch
        {
            "result" => (nonCallable ? "result:1," : "") + "get fault(){throw Error('fault getter should not run');},",
            "fault" => "result:function(){}," + (nonCallable ? "fault:null," : ""),
            _ => "result:function(){},fault:function(){},enter:function(){}," + (nonCallable ? "exit:{}," : "")
        };
        string script = "{" + properties + "get setup(){throw Error('setup getter should not run');}}";
        JavaScriptTraceFailure failure = Assert.Throws<JavaScriptTraceFailure>(() => CreateTracer(engine, chain, script))!;
        Assert.That(failure.Message, Is.EqualTo(missing == "pair"
            ? "trace object must expose either both or none of enter() and exit()"
            : $"trace object must expose a function {missing}()"));
    }

    private static GethLikeJavaScriptTxTracer CreateTracer(Engine engine, TestRpcBlockchain chain, string script, bool capture = true) =>
        new(engine, new JavaScriptDb(chain.MainWorldState), new JavaScriptContext { TxHash = TestItem.KeccakA },
            new GethTraceOptions { Tracer = script, CaptureJavaScriptErrors = capture });

    [Test]
    public void Null_throw_is_observed_without_changing_the_exception_value_or_message()
    {
        using Engine engine = new(Prague.Instance);
        engine.PrepareNullThrowCapture();
        object receiver = engine.CreateTracer("{result:function(){throw null;}}");
        using ScriptObject callback = (ScriptObject)((ScriptObject)receiver).GetProperty("result");
        bool observed = false;
        ScriptEngineException captured = Assert.Throws<ScriptEngineException>(() =>
            engine.InvokeCapturingNull(receiver, callback, null, null, false, out observed))!;
        ScriptEngineException direct = Assert.Throws<ScriptEngineException>(() => ((dynamic)receiver).result(null))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(observed, Is.True);
            Assert.That(captured.ScriptExceptionAsObject, Is.Null);
            Assert.That(captured.Message, Is.EqualTo(direct.Message));
            Assert.That(JavaScriptTraceFailure.IsRecoverable(captured, observed), Is.True);
            Assert.That(JavaScriptTraceFailure.IsRecoverable(direct), Is.False, "untagged calls retain the conservative classifier");
        }
    }

    [Test]
    public void Null_throw_does_not_mark_later_returned_null_or_host_failure()
    {
        using Engine engine = new(Prague.Instance);
        engine.PrepareNullThrowCapture();
        object receiver = engine.CreateTracer("{throwing:function(){throw null;},returned:function(){return null;},host:function(callback){callback();}}");
        using ScriptObject throwing = (ScriptObject)((ScriptObject)receiver).GetProperty("throwing");
        using ScriptObject returned = (ScriptObject)((ScriptObject)receiver).GetProperty("returned");
        using ScriptObject hostCallback = (ScriptObject)((ScriptObject)receiver).GetProperty("host");
        bool observed = false;
        Assert.Throws<ScriptEngineException>(() => engine.InvokeCapturingNull(receiver, throwing, null, null, false, out observed));
        Assert.That(observed, Is.True);
        object? result = engine.InvokeCapturingNull(receiver, returned, null, null, false, out observed);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Null);
            Assert.That(observed, Is.False);
        }
        Assert.Throws<ScriptEngineException>(() => engine.InvokeCapturingNull(receiver, throwing, null, null, false, out observed));
        Assert.That(observed, Is.True);
        Action host = () => throw new InvalidOperationException("host state failed");
        Exception failure = Assert.Catch(() => engine.InvokeCapturingNull(receiver, hostCallback, host, null, false, out observed))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(observed, Is.False);
            Assert.That(JavaScriptTraceFailure.IsRecoverable(failure, observed), Is.False);
        }
    }

    [Test]
    public async Task Captured_step_callbacks_keep_allocation_close_to_legacy()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        const int calls = 1000;
        long Measure(bool capture)
        {
            using Engine engine = new(Prague.Instance);
            using GethLikeJavaScriptTxTracer tracer = CreateTracer(engine, chain,
                "{count:0,fault:function(){},step:function(){this.count++;},result:function(){return this.count;}}", capture);
            for (int i = 0; i < calls; i++) tracer.SetOperationStack(default);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < calls; i++) tracer.SetOperationStack(default);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            using GethLikeTxTrace result = tracer.BuildResult();
            Assert.That(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions), Is.EqualTo("2000"));
            return allocated;
        }
        long legacy = Measure(false);
        long captured = Measure(true);
        // Allow bridge bookkeeping without accepting a fresh host delegate on each opcode.
        Assert.That(captured - legacy, Is.LessThanOrEqualTo(128L * calls));
    }

    [Test]
    public void Nested_capture_does_not_mark_the_callers_host_failure()
    {
        using Engine engine = new(Prague.Instance);
        engine.PrepareNullThrowCapture();
        using ScriptObject receiver = (ScriptObject)engine.CreateTracer("{throwing:function(){throw null;},outer:function(callback){callback();}}");
        using ScriptObject throwing = (ScriptObject)receiver.GetProperty("throwing");
        using ScriptObject outer = (ScriptObject)receiver.GetProperty("outer");
        Action nested = () =>
        {
            bool innerObserved = false;
            Assert.Throws<ScriptEngineException>(() => engine.InvokeCapturingNull(receiver, throwing, null, null, false, out innerObserved));
            Assert.That(innerObserved, Is.True);
            throw new ScriptEngineException("opaque host failure");
        };
        bool observed = false;
        Exception failure = Assert.Catch(() => engine.InvokeCapturingNull(receiver, outer, nested, null, false, out observed))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(observed, Is.False);
            Assert.That(JavaScriptTraceFailure.IsRecoverable(failure, observed), Is.False);
            Assert.That(failure.Message, Does.Contain("opaque host failure"));
        }
    }

    [Test]
    public void Capture_preserves_receiver_getter_count_and_arguments([Values(1, 2, 3)] int argumentCount)
    {
        using Engine engine = new(Prague.Instance);
        engine.PrepareNullThrowCapture();
        object receiver = engine.CreateTracer("""
            {reads:0,marker:7,get result(){this.reads++;return function(a,b,c){
                return [this.marker,this.reads,arguments.length,a,b,c].join(':');
            };}}
            """);
        using ScriptObject callback = (ScriptObject)((ScriptObject)receiver).GetProperty("result");
        object? result = engine.InvokeCapturingNull(receiver, callback, 11, 13, argumentCount >= 2, out bool observed, 17, argumentCount == 3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(argumentCount switch { 1 => "7:1:1:11::", 2 => "7:1:2:11:13:", _ => "7:1:3:11:13:17" }));
            Assert.That(observed, Is.False);
        }
    }

    [Test]
    public void Hostile_callback_cannot_reach_the_private_null_marker([Values] bool hostFailure)
    {
        using Engine engine = new(Prague.Instance);
        engine.PrepareNullThrowCapture();
        using ScriptObject receiver = (ScriptObject)engine.CreateTracer("""
            {exposed:false,count:0,result:function hostile(argument){
                this.count=hostile.arguments.length;
                const caller=hostile.caller;
                if(caller){
                    this.exposed=true;
                    const args=caller.arguments;
                    for(let i=0;args && i<args.length;i++){
                        if(args[i]!==hostile){try{args[i]();}catch(error){}}
                    }
                }
                if(argument==='ordinary')throw Error('ordinary failure');
                argument();
            }}
            """);
        using ScriptObject callback = (ScriptObject)receiver.GetProperty("result");
        Action host = () => throw new InvalidOperationException("host failure");
        object argument = hostFailure ? host : "ordinary";
        bool observed = false;
        Exception failure = Assert.Catch(() => engine.InvokeCapturingNull(receiver, callback, argument, null, false, out observed))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiver.GetProperty("exposed"), Is.EqualTo(false));
            Assert.That(receiver.GetProperty("count"), Is.EqualTo(1));
            Assert.That(observed, Is.False, "caller.arguments must not expose the helper's markNull delegate");
            Assert.That(JavaScriptTraceFailure.IsRecoverable(failure, observed), Is.EqualTo(!hostFailure));
            if (!hostFailure) Assert.That(failure.Message, Does.Contain("ordinary failure"));
        }
    }

    [Test]
    public void Capture_uses_the_original_apply_intrinsic()
    {
        using Engine engine = new(Prague.Instance);
        engine.PrepareNullThrowCapture();
        object receiver = engine.CreateTracer("{replace:(Reflect.apply=function(){throw Error('hijacked');}),result:function(){return 42;}}");
        using ScriptObject callback = (ScriptObject)((ScriptObject)receiver).GetProperty("result");
        object? result = engine.InvokeCapturingNull(receiver, callback, null, null, false, out bool observed);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(42));
            Assert.That(observed, Is.False);
        }
    }

    [Test]
    public void Execution_started_alone_never_classifies_an_engine_failure_as_a_script_throw([Values] bool started)
    {
        ScriptEngineException exception = CreateException(false, started, null);
        Assert.That(JavaScriptTraceFailure.IsRecoverable(exception), Is.False);
    }

    [Test]
    public void Null_marker_never_overrides_fatal_or_host_failures([Values] bool observedNullThrow)
    {
        Exception[] failures =
        [
            CreateException(true, true, null),
            CreateException(true, true, new object()),
            CreateException(false, true, null, new InvalidOperationException("host failure")),
            CreateException(false, true, null, new TargetInvocationException(new InvalidOperationException("host failure"))),
            CreateException(false, true, null, new OperationCanceledException()),
            new ScriptInterruptedException(),
            new OperationCanceledException()
        ];
        using (Assert.EnterMultipleScope())
            foreach (Exception failure in failures)
                Assert.That(JavaScriptTraceFailure.IsRecoverable(failure, observedNullThrow), Is.False, failure.ToString());
    }

    private static ScriptEngineException CreateException(bool fatal, bool started, object? scriptValue, Exception? inner = null)
    {
        ConstructorInfo? constructor = typeof(ScriptEngineException).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(string), typeof(string), typeof(string), typeof(int), typeof(bool), typeof(bool), typeof(object), typeof(Exception)], null);
        Assert.That(constructor, Is.Not.Null);
        return (ScriptEngineException)constructor!.Invoke(["classifier-test", "failure", "failure", 0, fatal, started, scriptValue, inner]);
    }
}
