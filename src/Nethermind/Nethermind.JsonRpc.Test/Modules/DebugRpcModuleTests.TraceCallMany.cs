// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Config;
using Nethermind.Consensus.Tracing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Evm;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Test.Modules.Eth;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NSubstitute.Core;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules;

[TestFixture]
public partial class DebugRpcModuleTests
{
    private static TransactionBundle CreateBundle(params TransactionForRpc[] transactions) => new() { Transactions = transactions };

    private static TransactionBundle CreateGasProbeBundle(ulong? gas = null) => new()
    {
        Transactions = [new LegacyTransactionForRpc { To = EthRpcSimulateTestsBase.GasProbeContractAddress, Gas = gas }],
        StateOverrides = new Dictionary<Address, AccountOverride>
        {
            [EthRpcSimulateTestsBase.GasProbeContractAddress] = new()
            {
                Code = Bytes.FromHexString("0x5a60005260206000f3")
            }
        }
    };

    private static IEnumerable<TestCaseData> DebugTraceCallManyMissingGasCases()
    {
        yield return new TestCaseData((ulong?)null, (ulong?)null, false).SetName("omitted_gas_defaults_to_gas_cap_not_block_gas_limit");
        yield return new TestCaseData((ulong?)0UL, (ulong?)null, false).SetName("zero_gas_defaults_to_gas_cap_not_block_gas_limit");
        yield return new TestCaseData((ulong?)null, (ulong?)0UL, true).SetName("omitted_gas_with_zero_gas_cap_uncapped");
        yield return new TestCaseData((ulong?)0UL, (ulong?)0UL, true).SetName("zero_gas_with_zero_gas_cap_uncapped");
    }

    private static LegacyTransactionForRpc CreateTransaction(
        Address? from = null,
        Address? to = null,
        UInt256? value = null,
        ulong gas = GasCostOf.Transaction) =>
        new()
        {
            From = from ?? TestItem.AddressD,
            To = to ?? TestItem.AddressC,
            Value = value ?? 1.Ether,
            Gas = gas
        };

    private static async Task<Context> CreateContext()
    {
        Context ctx = await Context.Create();
        try
        {
            await ctx.Blockchain.AddFunds(TestItem.AddressD, 100.Ether);
        }
        catch
        {
            ctx.Dispose();
            throw;
        }

        return ctx;
    }

    [Test]
    public async Task Debug_traceCallMany_uses_generated_result_metadata([Values("0", "-1s", "1ns", "3m")] string timeout)
    {
        using Context ctx = await Context.Create();
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany",
            System.Array.Empty<TransactionBundle>(), "latest", new { timeout });

        Assert.That(response, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":[],\"id\":67}"));
    }

    [Test]
    public async Task Debug_traceCallMany_with_single_bundle_single_transaction([Values] bool streaming)
    {
        using Context ctx = await CreateContext();
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().EnableTracingStreamMode = streaming;
        TransactionBundle bundle = CreateBundle(CreateTransaction());

        using ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> moduleResult = ctx.DebugRpcModule.debug_traceCallMany([bundle], BlockParameter.Latest);
        Assert.That(moduleResult.Data is IStreamableResult, Is.EqualTo(streaming));

        JArray result = await RunTraceCallManyAsJson(ctx, [bundle]);

#pragma warning disable NUnit2045 // The collection shape must be checked before indexing or taking its first element.
        Assert.That(result, Has.Count.EqualTo(1));
#pragma warning restore NUnit2045
        Assert.That((JArray)result[0], Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Debug_traceCallMany_fails_only_the_call_over_the_javascript_result_limit()
    {
        using Context ctx = await CreateContext();
        IJsonRpcConfig config = ctx.Blockchain.Container.Resolve<IJsonRpcConfig>();
        config.EnableTracingStreamMode = false;
        config.MaxBufferedTraceLogSize = 4;
        TransactionBundle bundle = CreateBundle(CreateTransaction(gas: 53_000), CreateTransaction(gas: 54_000), CreateTransaction(gas: 55_000));
        GethTraceOptions options = new() { Tracer = "{fault:function(){},result:function(ctx){return Number(ctx.gas)===54000?'too long':'ok';}}" };
        using ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result = ctx.DebugRpcModule.debug_traceCallMany([bundle], BlockParameter.Latest, options);

        GethLikeTxTrace[] traces = result.Data.Single().ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traces.Select(static trace => trace.Failed), Is.EqualTo(new[] { false, true, false }));
            Assert.That(traces[1].TraceError, Does.Contain("limit"));
            Assert.That(JsonSerializer.Serialize(traces[2].CustomTracerResult?.Value, EthereumJsonSerializer.JsonOptions), Is.EqualTo("\"ok\""),
                "the written result of the first call no longer counts");
        }
    }

    [Test]
    public async Task Debug_traceCallMany_gives_back_the_native_budget_of_a_written_call()
    {
        using Context ctx = await CreateContext();
        IJsonRpcConfig config = ctx.Blockchain.Container.Resolve<IJsonRpcConfig>();
        config.EnableTracingStreamMode = false;
        // One call frame fits, two do not.
        config.MaxBufferedTraceLogSize = NativeCallTracer.CallFrameRetainedBytes * 3 / 2;
        TransactionBundle bundle = CreateBundle(CreateTransaction(), CreateTransaction());
        GethTraceOptions options = new() { Tracer = NativeCallTracer.CallTracer };
        using ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result = ctx.DebugRpcModule.debug_traceCallMany([bundle], BlockParameter.Latest, options);

        GethLikeTxTrace[] traces = result.Data.Single().ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traces.Select(static trace => trace.Failed), Is.EqualTo(new[] { false, false }));
            Assert.That(traces.Select(static trace => trace.TraceError), Is.All.Null);
        }
    }

    [Test]
    public async Task GetBundleTraces_traces_each_call_on_its_own_through_a_batch_without_budgets()
    {
        TraceDataBudget nativeBudget = new(1_000);
        GethTraceOptions options = new() { NativeTraceDataBudget = nativeBudget, JavaScriptResultBudget = new TraceDataBudget(1_000) };
        IGethTraceCallBatch batch = Substitute.For<IGethTraceCallBatch>();
        IGethStyleTracer tracer = Substitute.For<IGethStyleTracer>();
        tracer.OpenCallBatch(Arg.Any<BlockHeader>(), Arg.Any<GethTraceOptions>()).Returns(batch);
        List<GethTraceOptions> traced = [];
        tracer.Trace(Arg.Any<BlockParameter>(), Arg.Any<Transaction>(), Arg.Do<GethTraceOptions>(traced.Add), Arg.Any<CancellationToken>(),
                Arg.Any<Utf8JsonWriter?>(), Arg.Any<PipeWriter?>())
            .Returns(_ => new GethLikeTxTrace());
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<IGethStyleTracer>(tracer));
        IDebugBridge bridge = chain.Container.Resolve<IDebugBridge>();

        GethLikeTxTrace[] traces = bridge.GetBundleTraces([CreateBundle(CreateTransaction(), CreateTransaction())], BlockParameter.Latest,
            null, CancellationToken.None, options).Single().ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traces, Has.Length.EqualTo(2));
            Assert.That(batch.ReceivedCalls().Where(static call => call.GetMethodInfo().Name == nameof(IGethTraceCallBatch.Trace)), Is.Empty);
            Assert.That(traced, Has.Count.EqualTo(2));
            Assert.That(traced.Select(static call => call.NativeTraceDataBudget?.Root), Is.All.SameAs(nativeBudget));
            Assert.That(traced.Select(static call => call.NativeTraceDataBudget), Is.All.Not.SameAs(nativeBudget), "each call charges a budget of its own");
            Assert.That(traced.Select(static call => call.JavaScriptResultBudget), Is.All.Not.Null);
        }
    }

    [Test]
    public async Task GetBundleTraces_uses_a_batch_without_budgets_when_the_calls_have_none()
    {
        IGethTraceCallBatch batch = Substitute.For<IGethTraceCallBatch>();
        batch.Trace(Arg.Any<Transaction>(), Arg.Any<CancellationToken>(), Arg.Any<Utf8JsonWriter?>(), Arg.Any<PipeWriter?>())
            .Returns(_ => new GethLikeTxTrace());
        IGethStyleTracer tracer = Substitute.For<IGethStyleTracer>();
        tracer.OpenCallBatch(Arg.Any<BlockHeader>(), Arg.Any<GethTraceOptions>()).Returns(batch);
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<IGethStyleTracer>(tracer));
        IDebugBridge bridge = chain.Container.Resolve<IDebugBridge>();

        GethLikeTxTrace[] traces = bridge.GetBundleTraces([CreateBundle(CreateTransaction(), CreateTransaction())], BlockParameter.Latest,
            null, CancellationToken.None, new GethTraceOptions()).Single().ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traces, Has.Length.EqualTo(2));
            batch.Received(2).Trace(Arg.Any<Transaction>(), Arg.Any<CancellationToken>(), Arg.Any<Utf8JsonWriter?>(), Arg.Any<PipeWriter?>());
            Assert.That(tracer.ReceivedCalls().Where(static call => call.GetMethodInfo().Name == nameof(IGethStyleTracer.Trace)), Is.Empty);
        }
    }

    [TestCase(null, """{"gas":21000,"failed":true,"returnValue":"0x","structLogs":[],"error":"tracing failed: tracer broke","errorCode":-32603}""")]
    [TestCase(NativeCallTracer.CallTracer, """{"error":"tracing failed: tracer broke"}""")]
    public async Task GetBundleTraces_reports_and_logs_the_failure_of_a_call(string? tracerName, string expected)
    {
        TestLogger logger = new();
        using TestRpcBlockchain chain = await CreateChainWithBrokenFirstTrace(logger);
        IDebugBridge bridge = chain.Container.Resolve<IDebugBridge>();

        GethLikeTxTrace[] traces = bridge.GetBundleTraces([CreateBundle(CreateTransaction(), CreateTransaction())], BlockParameter.Latest,
            null, CancellationToken.None, new GethTraceOptions { Tracer = tracerName }).Single().ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traces, Has.Length.EqualTo(2));
            Assert.That(JsonSerializer.Serialize(traces[0], EthereumJsonSerializer.JsonOptions), Is.EqualTo(expected));
            Assert.That(traces[1].Failed, Is.False, "a failed call does not end the bundle");
            Assert.That(logger.GetSnapshot(), Has.One.Contains("tracer broke"));
        }
    }

    [Test]
    public async Task GetBundleTraces_ends_when_the_request_is_cancelled([Values] bool invalidFees)
    {
        using TestRpcBlockchain chain = await CreateChainWithBrokenFirstTrace(new TestLogger());
        IDebugBridge bridge = chain.Container.Resolve<IDebugBridge>();
        using CancellationTokenSource cancellation = new();
        await cancellation.CancelAsync();
        TransactionForRpc call = invalidFees
            ? new EIP1559TransactionForRpc { To = TestItem.AddressC, MaxFeePerGas = 1, MaxPriorityFeePerGas = 2 }
            : CreateTransaction();

        IEnumerable<GethLikeTxTrace> traces = bridge.GetBundleTraces([CreateBundle(call)], BlockParameter.Latest,
            null, cancellation.Token, new GethTraceOptions()).Single();

        Assert.That(() => traces.ToArray(), Throws.InstanceOf<System.OperationCanceledException>());
    }

    [Test]
    public async Task GetBundleTraces_disposes_the_batch_when_a_timeout_ends_serialization()
    {
        IGethTraceCallBatch batch = Substitute.For<IGethTraceCallBatch>();
        batch.Trace(Arg.Any<Transaction>(), Arg.Any<CancellationToken>(), Arg.Any<Utf8JsonWriter?>(), Arg.Any<PipeWriter?>())
            .Returns(static _ => new GethLikeTxTrace(), static _ => throw new System.OperationCanceledException());
        IGethStyleTracer tracer = Substitute.For<IGethStyleTracer>();
        tracer.OpenCallBatch(Arg.Any<BlockHeader>(), Arg.Any<GethTraceOptions>()).Returns(batch);
        using CancellationTokenSource timeout = new();
        batch.When(static b => b.Trace(Arg.Any<Transaction>(), Arg.Any<CancellationToken>(), Arg.Any<Utf8JsonWriter?>(), Arg.Any<PipeWriter?>()))
            .Do(_ => timeout.Cancel());
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<IGethStyleTracer>(tracer));
        IEnumerable<IEnumerable<GethLikeTxTrace>> traces = chain.Container.Resolve<IDebugBridge>().GetBundleTraces(
            [CreateBundle(CreateTransaction(), CreateTransaction())], BlockParameter.Latest, null, timeout.Token, new GethTraceOptions());

        // The response is not always written on the thread that created the result, which matters to a compiler-generated iterator.
        Assert.That(async () => await Task.Run(() => JsonSerializer.Serialize(traces, EthereumJsonSerializer.JsonOptions)),
            Throws.InstanceOf<System.OperationCanceledException>());

        batch.Received(1).Dispose();
    }

    private static IEnumerable<TestCaseData> CallFailures()
    {
        const string javaScript = "{fault:function(){},result:function(){}}";
        yield return new TestCaseData(new System.InvalidOperationException(FailureMessage), NativeCallTracer.CallTracer, true).SetName("Failure_of_the_node");
        yield return new TestCaseData(new InvalidDataException(FailureMessage), NativeCallTracer.CallTracer, true).SetName("Invalid_data_in_a_native_tracer");
        yield return new TestCaseData(new InvalidDataException(FailureMessage), javaScript, false).SetName("Error_in_a_JavaScript_tracer");
        yield return new TestCaseData(new NativeTracerConfigException(FailureMessage), "prestateTracer", false).SetName("Malformed_tracer_config");
        yield return new TestCaseData(new TraceDurationFormatException(FailureMessage), javaScript, false).SetName("Malformed_tracer_timeout");
        yield return new TestCaseData(new ConcurrencyLimitReachedException(FailureMessage), javaScript, false).SetName("Too_many_tracers");
        yield return new TestCaseData(new GethTraceDeadlineException(), javaScript, false).SetName("Expired_tracer_timeout");
    }

    private const string FailureMessage = "message with request data";

    [TestCaseSource(nameof(CallFailures))]
    public async Task GetBundleTraces_warns_once_about_node_failures_and_never_about_the_callers(System.Exception failure, string tracerName, bool warns)
    {
        TestLogger logger = new() { IsDebug = false, IsInfo = false, IsTrace = false };
        using TestRpcBlockchain chain = await CreateChainWithTracer(logger, _ => throw failure);

        GethLikeTxTrace[] traces = chain.Container.Resolve<IDebugBridge>().GetBundleTraces(
            [CreateBundle(CreateTransaction(), CreateTransaction()), CreateBundle(CreateTransaction())], BlockParameter.Latest,
            null, CancellationToken.None, new GethTraceOptions { Tracer = tracerName }).SelectMany(static bundle => bundle).ToArray();

        string[] warnings = logger.GetSnapshot().Where(static line => line.Contains("debug_traceCallMany")).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(traces.Select(static trace => trace.TraceError), Is.EqualTo(Enumerable.Repeat($"tracing failed: {failure.Message}", 3)));
            Assert.That(warnings, Has.Length.EqualTo(warns ? 1 : 0));
            Assert.That(warnings, Has.None.Contains(FailureMessage), "messages can repeat request data");
        }
    }

    private static Task<TestRpcBlockchain> CreateChainWithBrokenFirstTrace(TestLogger logger) =>
        CreateChainWithTracer(logger, static _ => throw new System.InvalidOperationException("tracer broke"), static _ => new GethLikeTxTrace());

    private static Task<TestRpcBlockchain> CreateChainWithTracer(
        TestLogger logger,
        System.Func<CallInfo, GethLikeTxTrace?> firstTrace,
        params System.Func<CallInfo, GethLikeTxTrace?>[] nextTraces)
    {
        IGethStyleTracer tracer = Substitute.For<IGethStyleTracer>();
        tracer.OpenCallBatch(Arg.Any<BlockHeader>(), Arg.Any<GethTraceOptions>()).Returns((IGethTraceCallBatch?)null);
        tracer.Trace(Arg.Any<BlockParameter>(), Arg.Any<Transaction>(), Arg.Any<GethTraceOptions>(), Arg.Any<CancellationToken>(),
                Arg.Any<Utf8JsonWriter?>(), Arg.Any<PipeWriter?>())
            .Returns(firstTrace, nextTraces);
        return TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(builder => builder
            .AddSingleton<IGethStyleTracer>(tracer)
            .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger))));
    }

    [Test]
    public async Task Debug_traceCallMany_continues_after_a_native_preimage_limit()
    {
        using Context ctx = await CreateContext();
        IJsonRpcConfig config = ctx.Blockchain.Container.Resolve<IJsonRpcConfig>();
        config.EnableTracingStreamMode = false;
        config.MaxBufferedTraceLogSize = 1;
        LegacyTransactionForRpc hashTwoBytes = new()
        {
            From = TestItem.AddressD,
            Gas = 100_000,
            Input = Bytes.FromHexString("602a600053600260002000")
        };
        TransactionBundle bundle = CreateBundle(hashTwoBytes, CreateTransaction());
        GethTraceOptions options = new() { Tracer = "keccak256PreimageTracer" };
        using ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result =
            ctx.DebugRpcModule.debug_traceCallMany([bundle], BlockParameter.Latest, options);

        GethLikeTxTrace[] traces = result.Data.Single().ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traces[0].Failed, Is.True);
            Assert.That(traces[0].TraceError, Does.Contain("limit"));
            Assert.That(traces[1].Failed, Is.False);
            Assert.That(traces[1].CustomTracerResult, Is.Not.Null);
        }
    }

    [Test]
    public async Task Debug_traceCallMany_executes_empty_contract_creation([Values] bool streaming, [Values] bool blockOverride)
    {
        using Context ctx = await CreateContext();
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().EnableTracingStreamMode = streaming;
        object bundle = new
        {
            transactions = new[] { new { from = TestItem.AddressD, gas = "0x186a0", input = "0x" } },
            blockOverride = blockOverride ? new { number = "0x100" } : null
        };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany", new[] { bundle }, "latest");
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((JArray?)json["result"], Has.Count.EqualTo(1), response);
            Assert.That((JArray?)json["result"]?[0], Has.Count.EqualTo(1), response);
            Assert.That((bool?)json["result"]?[0]?[0]?["failed"], Is.False, response);
            Assert.That((long?)json["result"]?[0]?[0]?["gas"], Is.EqualTo(53_000), response);
            Assert.That(json["result"]?[0]?[0]?["structLogs"], Is.Empty, response);
        }
    }

    [Test]
    public async Task Debug_traceCallMany_iterator_uses_generated_interface_metadata()
    {
        using Context ctx = await CreateContext();
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().EnableTracingStreamMode = false;
        TransactionBundle[] bundles = [CreateBundle(CreateTransaction())];
        JArray expected = await RunTraceCallManyAsJson(ctx, bundles);
        object result = ctx.DebugRpcModule.debug_traceCallMany(bundles, BlockParameter.Latest).Data;
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.TypeInfoResolver = JsonTypeInfoResolver.Combine([.. options.TypeInfoResolverChain.OfType<System.Text.Json.Serialization.JsonSerializerContext>()]);
        options.MakeReadOnly();

        string actual = JsonSerializer.Serialize(result, RpcPayloadTypeInfo.Get(options, result.GetType()));

        Assert.That(JToken.DeepEquals(JToken.Parse(actual), expected), Is.True, actual);
    }

    [Test]
    public async Task Debug_traceCallMany_ignores_traceCall_transaction_index([Values] bool streaming, [Values(0UL, ulong.MaxValue)] ulong index)
    {
        using Context ctx = await CreateContext();
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().EnableTracingStreamMode = streaming;
        TransactionBundle[] bundles = [CreateBundle(CreateTransaction())];
        JArray expected = await RunTraceCallManyAsJson(ctx, bundles);
        JArray actual = await RunTraceCallManyAsJson(ctx, bundles, new GethTraceOptions { TxIndex = index });
        Assert.That(JToken.DeepEquals(actual, expected), Is.True, actual.ToString());
    }

    [Test]
    public async Task Debug_traceCallMany_restarts_its_result_budget_for_each_enumeration()
    {
        using Context ctx = await CreateContext();
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize = 4;
        TransactionBundle[] bundles = [CreateBundle(CreateTransaction())];
        GethTraceOptions options = new()
        {
            Tracer = "{ fault: function() {}, result: function() { return 'ok'; } }",
            StreamMode = false
        };
        IEnumerable<IEnumerable<GethLikeTxTrace>> result = ctx.DebugRpcModule.debug_traceCallMany(bundles, BlockParameter.Latest, options).Data;

        using GethLikeTxTrace first = result.Single().Single();
        using GethLikeTxTrace second = result.Single().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.CustomTracerResult, Is.Not.Null);
            Assert.That(second.CustomTracerResult, Is.Not.Null);
        }
    }

    [Test]
    public async Task Debug_traceCallMany_releases_mux_budget_when_a_child_fails()
    {
        using Context ctx = await CreateContext();
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize = 8;
        const string first = "{fault:function(){},result:function(){return 'ok';}}";
        const string second = "{fault:function(){},result:function(ctx){if(Number(ctx.gas)===53000)throw new Error('test failure');return 'ok';}}";
        using JsonDocument config = JsonDocument.Parse($$"""
            {
                "{{first}}": {},
                "{{second}}": {}
            }
            """);
        TransactionBundle[] bundles = [CreateBundle(CreateTransaction(gas: 53_000), CreateTransaction(gas: 54_000))];

        JArray result = await RunTraceCallManyAsJson(ctx, bundles, new GethTraceOptions
        {
            Tracer = "muxTracer",
            TracerConfig = config.RootElement,
            StreamMode = false
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)result[0]?[0]?["error"], Does.Contain("test failure"), result.ToString());
            Assert.That((string?)result[0]?[1]?[first], Is.EqualTo("ok"), result.ToString());
            Assert.That((string?)result[0]?[1]?[second], Is.EqualTo("ok"), result.ToString());
        }
    }

    [Test]
    public async Task Debug_traceCallMany_streams_through_the_bridge_and_tracer_batch_contracts()
    {
        BlockHeader header = Build.A.BlockHeader.TestObject;
        GethTraceOptions options = GethTraceOptions.Default;
        IGethTraceCallBatch batch = Substitute.For<IGethTraceCallBatch>();
        IGethStyleTracer tracer = Substitute.For<IGethStyleTracer>();
        tracer.OpenCallBatch(header, options).Returns(batch);
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IGethStyleTracer>(tracer)
            .Build();
        IDebugBridge inner = container.Resolve<IDebugBridge>();
        IDebugBridge bridge = Substitute.For<IDebugBridge>();
        bridge.OpenCallBatch(header, options).Returns(_ => inner.OpenCallBatch(header, options));
        using GethLikeTxTraceStreamingBundleResult result = new(bridge, [CreateBundle(CreateTransaction(), CreateTransaction())],
            BlockParameter.Latest, null, options, new CancellationTokenSource(), NullLogger.Instance)
        { Header = header, Spec = Prague.Instance };

        _ = JsonSerializer.Serialize(result);

        bridge.Received(1).OpenCallBatch(header, options);
        tracer.Received(1).OpenCallBatch(header, options);
        batch.Received(2).Trace(Arg.Any<Transaction>(), Arg.Any<CancellationToken>(), Arg.Any<Utf8JsonWriter>(), null);
        batch.Received(1).Dispose();
    }

    [Test]
    public async Task GetBundleTraces_uses_the_state_at_the_requested_transaction_index([Values(0UL, 1UL)] ulong index)
    {
        IDebugBridge? bridge = null;
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<IDebugBridge>((_, inner) => bridge = inner));
        Address sender = TestItem.GetRandomAddress();
        await chain.AddFunds((sender, 10.Ether), (TestItem.AddressB, 1.Ether));
        _ = chain.DebugRpcModule;
        TransactionBundle bundle = CreateBundle(CreateTransaction(from: sender), CreateTransaction(from: sender));
        List<bool> failed = [];
        foreach (GethLikeTxTrace trace in bridge!.GetBundleTraces([bundle], BlockParameter.Latest, null, CancellationToken.None,
                     new GethTraceOptions { TxIndex = index }).SelectMany(traces => traces))
        {
            using (trace) failed.Add(trace.Failed);
        }
        Assert.That(failed, Is.EqualTo(new[] { index == 0, index == 0 }));
    }

    [Test]
    public async Task Debug_traceCallMany_with_multiple_bundles()
    {
        using Context ctx = await CreateContext();

        JArray result = await RunTraceCallManyAsJson(ctx, [CreateBundle(CreateTransaction()), CreateBundle(CreateTransaction(to: TestItem.AddressD))]);

        Assert.That(result.Select(r => ((JArray)r).Count), Is.EqualTo([1, 1]));
    }

    [Test]
    public async Task Debug_traceCallMany_without_overrides_traces_each_call_against_the_base_state([Values] bool streaming)
    {
        using Context ctx = await CreateContext();
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().EnableTracingStreamMode = streaming;
        Address relay = TestItem.GetRandomAddress();
        TransactionBundle bundle = CreateBundle(CreateTransaction(to: relay), CreateTransaction(from: relay));

        JArray result = await RunTraceCallManyAsJson(ctx, [bundle]);

        Assert.That(result.Select(static r => r.Select(static trace => (bool)trace["failed"]!)), Is.EqualTo(new[] { new[] { false, true } }), result.ToString());
    }

    [Test]
    public Task Debug_traceCallMany_shares_preparation_and_isolates_calls([Values("buffered", "streaming", "javascript")] string mode, [Values] bool flatDb) =>
        AssertCallIsolation(Prague.Instance, mode, flatDb);

    [Test]
    public Task Debug_traceCallMany_isolates_storage_before_Byzantium() =>
        AssertCallIsolation(Frontier.Instance, "buffered", flatDb: false);

    private static async Task AssertCallIsolation(IReleaseSpec spec, string mode, bool flatDb)
    {
        int preparations = 0;
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithFlatDb(flatDb)
            .Build(builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(spec))
                .AddDecorator<IBlockhashStore>((_, inner) => new CountingBlockhashStore(inner, () => preparations++)));
        const string key = "0x0000000000000000000000000000000000000000000000000000000000000000";
        const string value = "0x000000000000000000000000000000000000000000000000000000000000002a";
        object options = new
        {
            streamMode = mode == "streaming",
            tracer = mode == "javascript" ? "{fault:function(){},result:function(ctx,db){globalThis.n=(globalThis.n||0)+1;return [n,toHex(ctx.output),db.getBalance(ctx.to).toString()]}}" : null,
            blockOverrides = new { number = "0x123", time = "0x789", baseFeePerGas = "0x0" },
            stateOverrides = new Dictionary<string, object>
            {
                [TestItem.AddressD.ToString()] = new { code = "0x6000548060010160005560005260206000f3", state = new Dictionary<string, string> { [key] = value } }
            }
        };
        object call = new { from = TestItem.AddressA, to = TestItem.AddressD, gas = "0x186a0" };
        object invalid = new { from = TestItem.AddressA, to = TestItem.AddressD, gas = "0x10" };
        JToken expected = JToken.Parse(await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest", options))["result"]!;
        preparations = 0;
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCallMany",
            new[] { new { transactions = new[] { call, invalid, call } }, new { transactions = new[] { call } } }, "latest", options);
        JToken result = JToken.Parse(response)["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mode == "javascript" ? (string?)expected[1] : (string?)expected["returnValue"], Is.EqualTo(value));
            if (mode == "javascript") Assert.That((int?)expected[0], Is.EqualTo(1));
            Assert.That(JToken.DeepEquals(result[0]![0], expected), Is.True, response);
            Assert.That(JToken.DeepEquals(result[0]![2], expected), Is.True, response);
            Assert.That(JToken.DeepEquals(result[1]![0], expected), Is.True, response);
            if (spec.IsEip658Enabled)
                Assert.That(preparations, Is.InRange(1, 2), "a failed call can reopen the scope");
        }
    }

    [Test]
    public async Task Debug_traceCallMany_reapplies_balance_override_after_DAO_transition()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Frontier.Instance)
        {
            DaoBlockNumber = 1,
            ForkOnBlockNumber = 1,
            NextForkSpec = Byzantium.Instance
        });
        Address account = DaoData.DaoAccounts[0];
        object options = new
        {
            streamMode = false,
            blockOverrides = new { number = "0x1" },
            stateOverrides = new Dictionary<Address, object>
            {
                [account] = new { balance = "0x2a", code = "0x303160005260206000f3" }
            }
        };
        TransactionForRpc call = CreateTransaction(from: TestItem.AddressA, to: account, value: 0, gas: 100_000);
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany",
            new[] { CreateBundle(call, call) }, "latest", options);

        const string balance = "0x000000000000000000000000000000000000000000000000000000000000002a";
        JToken? traces = JToken.Parse(response)["result"]?[0];
        Assert.That(traces?.Select(trace => (string?)trace["returnValue"]), Is.EqualTo(new[] { balance, balance }), response);
    }

    [Test]
    public async Task Debug_traceCall_rejects_a_malformed_proof_claim([Values] bool many)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Eip8141Prototype.Instance));
        FrameTransactionForRpc call = new() { Frames = [new FrameForRpc { Mode = (byte)FrameMode.Proof }] };

        string response = many
            ? await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany", new[] { CreateBundle(call, call) }, "0x0", new { streamMode = true })
            : await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", call, "0x0");

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)(many ? json["result"]?[0]?[0]?["errorCode"] : json["error"]?["code"]), Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That(response, Does.Contain(FrameTxValidation.ProofFrameWithoutClaim));
        }
    }

    [Test]
    public async Task Debug_traceCallMany_preserves_the_frame_transaction_nonce()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Eip8141Prototype.Instance));
        FrameTransactionForRpc call = new()
        {
            From = TestItem.AddressC,
            To = TestItem.AddressC,
            MaxFeePerGas = 0,
            MaxPriorityFeePerGas = 0,
            Frames = [
                new FrameForRpc
                {
                    Mode = (byte)FrameMode.Proof,
                    Target = Eip8141Constants.Secp256k1VerifierAddress,
                    ExecutionGas = FrameTxTestFrames.Secp256k1ProofGas,
                    StateGas = 0,
                    Data = FrameTxTestFrames.ProofData(TestItem.AddressC.Bytes, default, new byte[Eip8141Constants.Secp256k1ProofLength]),
                },
                new FrameForRpc { Mode = (byte)FrameMode.Verify, Flags = (byte)FrameFlags.ApproveExecutionAndPayment, ExecutionGas = 50_000 },
                new FrameForRpc { Mode = (byte)FrameMode.Sender, Target = TestItem.AddressB, ExecutionGas = 50_000 }
            ]
        };
        object options = new
        {
            streamMode = false,
            stateOverrides = new Dictionary<string, object>
            {
                [TestItem.AddressC.ToString()] = new { nonce = "0x7" },
                [TestItem.AddressB.ToString()] = new { code = "0x6001b060005260206000f3" }
            }
        };
        // Genesis skips block access list construction, so the frame calls reuse the same prepared state.
        const string block = "0x0";
        string single = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", call, block, options);
        JToken expected = JToken.Parse(single)["result"]!;
        JToken? afterTxParam = expected["structLogs"]!.SkipWhile(step => (string?)step["op"] != "TXPARAM").Skip(1).FirstOrDefault();
        Assert.That((string?)afterTxParam?["stack"]?.Last, Is.EqualTo("0x0"), single);
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany",
            new[] { CreateBundle(call, call) }, block, options);
        JArray traces = (JArray)JToken.Parse(response)["result"]![0]!;
        Assert.That(traces, Has.Count.EqualTo(2));
        Assert.That(traces.All(trace => JToken.DeepEquals(trace, expected)), Is.True, response);
    }

    [Test]
    public async Task Debug_traceCallMany_keeps_blob_fee_validation_per_call([Values] bool streaming)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        ctx.Blockchain.BlockTree.Head!.Header.ExcessBlobGas = 0;
        string[] hashes = ["0x01" + new string('0', 62)];
        object Call(string cap) => new { from = TestItem.AddressA, to = TestItem.AddressD, gas = "0x186a0", maxFeePerBlobGas = cap, blobVersionedHashes = hashes };
        object options = new
        {
            streamMode = streaming,
            blockOverrides = new { blobBaseFee = "0x9" },
            stateOverrides = new Dictionary<string, object> { [TestItem.AddressD.ToString()] = new { code = "0x4a60005260206000f3" } }
        };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany",
            new[] { new { transactions = new[] { Call("0x10"), Call("0x0"), Call("0x10") } } }, "latest", options);
        JToken traces = JToken.Parse(response)["result"]![0]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)traces[0]?["returnValue"], Is.EqualTo("0x" + new string('0', 63) + "9"), response);
            Assert.That((bool?)traces[1]?["failed"], Is.True, response);
            Assert.That(JToken.DeepEquals(traces[2], traces[0]), Is.True, response);
        }
    }

    private sealed class CountingBlockhashStore(IBlockhashStore inner, System.Action count) : IBlockhashStore
    {
        public void ApplyBlockhashStateChanges(BlockHeader blockHeader, IReleaseSpec spec)
        {
            count();
            inner.ApplyBlockhashStateChanges(blockHeader, spec);
        }
    }

    [Test]
    public async Task Debug_traceCallMany_fails_when_not_enough_balance()
    {
        using Context ctx = await CreateContext();
        TransactionBundle bundle = CreateBundle(CreateTransaction(value: 200.Ether));

        JArray result = await RunTraceCallManyAsJson(ctx, [bundle]);

        Assert.That(result.Select(r => ((JArray)r).Count), Is.EqualTo([1]));

        JToken trace = result[0][0]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)trace["failed"]!, Is.True, "insufficient balance must surface as failed:true");
            Assert.That((long)trace["gas"]!, Is.GreaterThan(0), "failed trace gas reflects the tx gas limit");
            Assert.That((string)trace["error"]!, Does.Contain("insufficient funds"), "Nethermind wording is translated to Geth's wording for compat");
            Assert.That((int)trace["errorCode"]!, Is.EqualTo(ErrorCodes.InvalidInput), "tracing-failure errorCode mirrors the buffered ErrorCodes.InvalidInput");
        }
    }

    /// <summary>A call with the fields and signature of a signed transaction runs as its <c>from</c>, the zero address when omitted.</summary>
    [Test]
    public async Task Debug_traceCallMany_runs_a_signed_call_as_its_from([Values] bool fromOmitted, [Values] bool streaming)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().EnableTracingStreamMode = streaming;
        Address from = fromOmitted ? Address.Zero : TestItem.AddressF;
        EIP1559TransactionForRpc call = SignedCallScenario.BuildCall(ctx.Blockchain.EthereumEcdsa, ctx.Blockchain.SpecProvider.ChainId, fromOmitted ? null : from, unpriced: true);

        JArray result = await RunTraceCallManyAsJson(ctx, [CreateBundle(call)], new GethTraceOptions { Tracer = "callTracer" });

        string? caller = (string?)result[0][0]?["from"];
        Assert.That(caller is null ? null : new Address(caller), Is.EqualTo(from), result.ToString());
    }

    [Test]
    public async Task Debug_traceCallMany_respects_gas_cap()
    {
        using Context ctx = await CreateContext();
        TransactionBundle bundle = CreateBundle(CreateTransaction(gas: long.MaxValue));

        JArray result = await RunTraceCallManyAsJson(ctx, [bundle]);

        Assert.That(result, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Debug_traceCallMany_releases_the_budget_of_a_discarded_call()
    {
        using Context ctx = await CreateContext();
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize = NativeCallTracer.CallFrameRetainedBytes + 1;
        LegacyTransactionForRpc withInput = CreateTransaction(gas: 24_000);
        withInput.Input = [0x12, 0x34];
        TransactionBundle[] bundles = [CreateBundle(withInput, CreateTransaction())];
        GethTraceOptions options = new() { Tracer = NativeCallTracer.CallTracer, StreamMode = false };

        GethLikeTxTrace[] traces = ctx.DebugRpcModule.debug_traceCallMany(bundles, BlockParameter.Latest, options).Data.Single().ToArray();
        using GethLikeTxTrace discarded = traces[0];
        using GethLikeTxTrace kept = traces[1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(discarded.TraceError, Is.Not.Null);
            Assert.That(kept.CustomTracerResult, Is.Not.Null);
        }
    }

    [Test]
    public async Task Debug_traceCallMany_with_trace_options()
    {
        using Context ctx = await CreateContext();
        TransactionBundle bundle = CreateBundle(CreateTransaction(gas: long.MaxValue));

        GethTraceOptions options = new() { DisableStorage = true, DisableStack = true };

        JArray result = await RunTraceCallManyAsJson(ctx, [bundle], options);

        Assert.That(result.Select(r => ((JArray)r).Count), Is.EqualTo([1]));
    }

    [Test]
    public async Task Debug_traceCallMany_to_async_stream()
    {
        using Context ctx = await CreateContext();
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().EnableTracingStreamMode = true;

        // Multiple bundles so FlushBetweenBundles runs more than once.
        TransactionBundle[] bundles = [CreateBundle(CreateTransaction()), CreateBundle(CreateTransaction(to: TestItem.AddressD))];
        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result = ctx.DebugRpcModule.debug_traceCallMany(bundles, BlockParameter.Latest);
        Assert.That(result.Data, Is.AssignableTo<IStreamableResult>());
        IStreamableResult streaming = (IStreamableResult)result.Data;

        await using AsyncCompletingStream stream = new();
        PipeWriter writer = PipeWriter.Create(stream);

        await Assert.DoesNotThrowAsync(async () => await streaming.WriteToAsync(writer, CancellationToken.None));

        await writer.CompleteAsync();
    }

    private static async Task<JArray> RunTraceCallManyAsJson(Context ctx, TransactionBundle[] bundles, GethTraceOptions? options = null)
    {
        string response = options is null
            ? await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany", bundles, "latest")
            : await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany", bundles, "latest", options);
        return (JArray)JToken.Parse(response)["result"]!;
    }

    [Test]
    public async Task Debug_traceCallMany_with_state_override()
    {
        using Context ctx = await CreateContext();
        TransactionBundle bundle = CreateBundle(CreateTransaction());
        bundle.StateOverrides = new Dictionary<Address, AccountOverride>
        {
            [TestItem.AddressD] = new() { Balance = 100.Ether }
        };

        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result = ctx.DebugRpcModule.debug_traceCallMany([bundle], BlockParameter.Latest);
#pragma warning disable NUnit2045 // The nested collection shape must be checked before taking its first element.
        Assert.That(result.Data.Select(r => r.Count()), Is.EqualTo([1]));
#pragma warning restore NUnit2045
        Assert.That(result.Data.First().First(), Is.Not.Null);
    }

    [Test]
    public async Task Debug_traceCallMany_with_combined_overrides()
    {
        using Context ctx = await CreateContext();
        TransactionBundle bundle = CreateBundle(CreateTransaction());

        bundle.BlockOverride = new BlockOverride { GasLimit = 50000000 };
        bundle.StateOverrides = new Dictionary<Address, AccountOverride>
        {
            [TestItem.AddressD] = new() { Balance = 100.Ether }
        };

        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result = ctx.DebugRpcModule.debug_traceCallMany([bundle], BlockParameter.Latest);

#pragma warning disable NUnit2045 // The nested collection shape must be checked before taking its first element.
        Assert.That(result.Data.Select(r => r.Count()), Is.EqualTo([1]));
#pragma warning restore NUnit2045
        Assert.That(result.Data.First().First(), Is.Not.Null);
    }

    // A bundle with overrides runs through the simulate executor, which must still reject a lone blob fee cap: only the
    // simulate endpoints read one as absent.
    [Test]
    public async Task Debug_traceCallMany_rejects_a_lone_blob_fee_cap([Values] bool blockOverride)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        object call = new { from = TestItem.AddressA.ToString(), to = TestItem.AddressB.ToString(), gas = "0x5208", maxFeePerBlobGas = "0x0" };
        object bundle = blockOverride
            ? new { transactions = new[] { call }, blockOverride = new { } }
            : new { transactions = new[] { call } };

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany", new[] { bundle }, "latest");

        Assert.That(response, Does.Contain(RpcTransactionErrors.BlobFeeCapWithoutBlobHashes));
    }

    // A bundle with overrides runs as a simulation without validation, which must still reject a priority fee above the
    // fee cap, as invalid input, as eth_call does.
    [Test]
    public async Task Debug_traceCallMany_with_overrides_rejects_a_priority_fee_above_the_fee_cap()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        object call = new { from = TestItem.AddressA.ToString(), to = TestItem.AddressB.ToString(), gas = "0x5208", maxFeePerGas = "0x1", maxPriorityFeePerGas = "0x2" };

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany", new[] { new { transactions = new[] { call }, blockOverride = new { } } }, "latest");

        JToken? error = JToken.Parse(response)["error"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error?["code"]?.Value<int>(), Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That(error?["message"]?.Value<string>(), Is.EqualTo(RpcTransactionErrors.MaxFeePerGasSmallerThanMaxPriorityFeePerGas(1, 2)), response);
        }
    }

    [Test]
    public async Task Debug_traceCallMany_rejects_conflicting_storage_overrides([Values] bool inOptions, [Values] bool loneBlobFeeCap)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        Dictionary<string, object> call = new() { ["from"] = TestItem.AddressA.ToString(), ["to"] = TestItem.AddressB.ToString(), ["gas"] = "0x5208" };
        if (loneBlobFeeCap) call["maxFeePerBlobGas"] = "0x0";
        object stateOverrides = new Dictionary<string, object> { [TestItem.AddressC.ToString()] = new { state = new { }, stateDiff = new { } } };

        string response = inOptions
            ? await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany", new[] { new { transactions = new[] { call } } }, "latest", new { stateOverrides })
            : await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany", new[] { new { transactions = new[] { call }, stateOverrides } }, "latest");

        JToken? error = JToken.Parse(response)["error"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error?["code"]?.Value<int>(), Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That(error?["message"]?.Value<string>(), Is.EqualTo($"account {TestItem.AddressC.ToString(withEip55Checksum: true)} has both 'state' and 'stateDiff'"), response);
        }
    }

    [Test]
    public async Task Debug_traceCallMany_applies_a_lone_storage_override([Values] bool inOptions, [Values("state", "stateDiff", null)] string? field)
    {
        using Context ctx = await CreateContext();
        TransactionBundle bundle = CreateBundle(CreateTransaction(from: TestItem.AddressA, value: 0, gas: 100_000));
        Dictionary<UInt256, Hash256> storage = new() { [UInt256.Zero] = Keccak.OfAnEmptyString };
        Dictionary<Address, AccountOverride> overrides = new()
        {
            // PUSH1 0 SLOAD ISZERO PUSH1 8 JUMPI STOP JUMPDEST PUSH1 0 DUP1 REVERT: reverts while slot 0 is empty.
            [TestItem.AddressC] = new()
            {
                Code = Bytes.FromHexString("0x60005415600857005b600080fd"),
                State = field == "state" ? storage : null,
                StateDiff = field == "stateDiff" ? storage : null
            }
        };

        // The trace options path may stream, so it is read back as JSON; a bundle with overrides is buffered.
        bool? failed;
        if (inOptions)
        {
            JArray result = await RunTraceCallManyAsJson(ctx, [bundle], new GethTraceOptions { StateOverrides = overrides });
            failed = result.Single().Single()["failed"]?.Value<bool>();
        }
        else
        {
            bundle.StateOverrides = overrides;
            failed = ctx.DebugRpcModule.debug_traceCallMany([bundle], BlockParameter.Latest).Data.Single().Single().Failed;
        }

        Assert.That(failed, Is.EqualTo(field is null));
    }

    // Bundle 1 funds it and bundle 2 spends from it, which succeeds only when the bundles run cumulatively.
    private static readonly Address CallManyRelay = new("0x00000000000000000000000000000000000ca11e");

    private static IEnumerable<TestCaseData> OptionsAndBundleOverridesCases()
    {
        const string mixed = "options.stateOverrides and options.blockOverrides cannot be combined with bundle blockOverride or stateOverrides";
        static Dictionary<UInt256, Hash256> Storage() => new() { [UInt256.Zero] = Keccak.OfAnEmptyString };
        static Dictionary<Address, AccountOverride> Options() => new() { [TestItem.AddressC] = new() { StateDiff = Storage() } };
        static TransactionBundle Second(BlockOverride? blockOverride = null, Dictionary<Address, AccountOverride>? stateOverrides = null, bool empty = false) =>
            new() { Transactions = empty ? [] : [CreateTransaction(from: CallManyRelay)], BlockOverride = blockOverride, StateOverrides = stateOverrides };

        yield return new TestCaseData(Options(), Second(blockOverride: new()), mixed).SetName("{m}(second_bundle_block_override)");
        yield return new TestCaseData(Options(), Second(stateOverrides: []), mixed).SetName("{m}(second_bundle_state_overrides)");
        yield return new TestCaseData(Options(), Second(blockOverride: new(), empty: true), mixed).SetName("{m}(empty_bundle_block_override)");
        yield return new TestCaseData(new Dictionary<Address, AccountOverride> { [TestItem.AddressC] = null! }, Second(blockOverride: new()), mixed).SetName("{m}(null_account_in_options)");
        yield return new TestCaseData(new Dictionary<Address, AccountOverride>(), Second(blockOverride: new()), null).SetName("{m}(empty_options_run_the_simulation)");
        yield return new TestCaseData(Options(), Second(stateOverrides: new() { [TestItem.AddressB] = new() { State = [], StateDiff = [] } }),
            $"account {TestItem.AddressB.ToString(withEip55Checksum: true)} has both 'state' and 'stateDiff'").SetName("{m}(bundle_storage_conflict_comes_first)");
        yield return new TestCaseData(new Dictionary<Address, AccountOverride> { [TestItem.AddressC] = new() { State = Storage(), StateDiff = Storage() } },
            Second(blockOverride: new()), $"account {TestItem.AddressC.ToString(withEip55Checksum: true)} has both 'state' and 'stateDiff'").SetName("{m}(options_storage_conflict_comes_first)");
        yield return new TestCaseData(new Dictionary<Address, AccountOverride> { [TestItem.AddressC] = new() { State = Storage() } },
            Second(stateOverrides: new() { [TestItem.AddressC] = new() { StateDiff = Storage() } }), mixed).SetName("{m}(options_state_and_bundle_stateDiff_get_the_combination_error)");

        (string Field, BlockOverride Override)[] blockOverrides =
        [
            ("number", new() { Number = 1 }), ("prevRandao", new() { PrevRandao = Keccak.Zero }), ("time", new() { Time = 1 }),
            ("gasLimit", new() { GasLimit = 1 }), ("feeRecipient", new() { FeeRecipient = TestItem.AddressA }),
            ("baseFeePerGas", new() { BaseFeePerGas = UInt256.One }), ("blobBaseFee", new() { BlobBaseFee = UInt256.One }),
        ];
        foreach ((string field, BlockOverride blockOverride) in blockOverrides)
        {
            yield return new TestCaseData(new Dictionary<Address, AccountOverride>(), Second(stateOverrides: []), mixed, blockOverride).SetName($"{{m}}(options_block_override_{field})");
        }

        // As in debug_traceCall, both paths reject these fields up front.
        (string Field, BlockOverride Override, string Error)[] unsupported =
        [
            ("beaconRoot", new() { BeaconRoot = Keccak.Zero }, BlockOverride.BeaconRootNotSupported),
            ("empty_withdrawals", new() { Withdrawals = [] }, BlockOverride.WithdrawalsNotSupported),
            ("withdrawals", new() { Withdrawals = [new Withdrawal { Address = TestItem.AddressC, AmountInGwei = 1 }] }, BlockOverride.WithdrawalsNotSupported),
        ];
        foreach ((string field, BlockOverride blockOverride, string error) in unsupported)
        {
            yield return new TestCaseData(new Dictionary<Address, AccountOverride>(), Second(stateOverrides: []), error, blockOverride).SetName($"{{m}}(options_block_override_{field})");
            yield return new TestCaseData(new Dictionary<Address, AccountOverride>(), Second(), error, blockOverride).SetName($"{{m}}(options_block_override_{field}_without_bundle_overrides)");
        }

        yield return new TestCaseData(new Dictionary<Address, AccountOverride> { [TestItem.AddressC] = new() { State = Storage(), StateDiff = Storage() } }, Second(),
            BlockOverride.BeaconRootNotSupported, unsupported[0].Override).SetName("{m}(options_block_override_beaconRoot_comes_before_an_options_storage_conflict)");

        yield return new TestCaseData(new Dictionary<Address, AccountOverride>(), Second(stateOverrides: []), null, new BlockOverride()).SetName("{m}(empty_options_block_override_runs_the_simulation)");
    }

    [TestCaseSource(nameof(OptionsAndBundleOverridesCases))]
    public async Task Debug_traceCallMany_combines_options_and_bundle_overrides(Dictionary<Address, AccountOverride> optionsStateOverrides, TransactionBundle secondBundle, string? expectedError, BlockOverride? optionsBlockOverride = null)
    {
        using Context ctx = await CreateContext();

        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result = ctx.DebugRpcModule.debug_traceCallMany(
            [CreateBundle(CreateTransaction(to: CallManyRelay)), secondBundle], BlockParameter.Latest, new GethTraceOptions { StateOverrides = optionsStateOverrides, BlockOverrides = optionsBlockOverride });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(expectedError switch
            {
                null => 0,
                BlockOverride.BeaconRootNotSupported or BlockOverride.WithdrawalsNotSupported => ErrorCodes.InvalidParams,
                _ => ErrorCodes.InvalidInput
            }));
            Assert.That(result.Result.Error, Is.EqualTo(expectedError));
            Assert.That(result.Data?.Select(static r => r.Select(static t => t.Failed).ToArray()).ToArray(), Is.EqualTo(expectedError is null ? new[] { new[] { false }, new[] { false } } : null));
        }
    }

    private static IEnumerable<TestCaseData> TraceCallManyBundleBlockOverrideCases()
    {
        static Withdrawal[] Withdrawals() => [new Withdrawal { Address = TestItem.AddressC, AmountInGwei = 1 }];
        (string Name, BlockOverride Bundle, BlockOverride? Options, ulong? Block, string? Error, int Code)[] cases =
        [
            ("empty_withdrawals", new() { Withdrawals = [] }, null, null, BlockOverride.WithdrawalsNotSupported, ErrorCodes.InvalidParams),
            ("withdrawals", new() { Withdrawals = Withdrawals() }, null, null, BlockOverride.WithdrawalsNotSupported, ErrorCodes.InvalidParams),
            ("bundle_beaconRoot_and_withdrawals", new() { BeaconRoot = Keccak.Zero, Withdrawals = [] }, null, null, BlockOverride.WithdrawalsNotSupported, ErrorCodes.InvalidParams),
            ("options_beaconRoot_comes_before_bundle_withdrawals", new() { Withdrawals = [] }, new() { BeaconRoot = Keccak.Zero }, null, BlockOverride.BeaconRootNotSupported, ErrorCodes.InvalidParams),
            ("unknown_block_comes_before_bundle_withdrawals", new() { Withdrawals = Withdrawals() }, null, 1000, "header not found", ErrorCodes.ResourceNotFound),
            ("no_withdrawals", new() { GasLimit = 50_000_000 }, null, null, null, 0),
            ("bundle_beaconRoot", new() { BeaconRoot = Keccak.Zero }, null, null, null, 0),
        ];
        foreach ((string name, BlockOverride bundle, BlockOverride? options, ulong? block, string? error, int code) in cases)
            yield return new TestCaseData(bundle, options, block, error, code).SetName($"{{m}}({name})");
    }

    // As in debug_traceCall, an unsupported override is an invalid params error reported after the block and its state resolve.
    [TestCaseSource(nameof(TraceCallManyBundleBlockOverrideCases))]
    public async Task Debug_traceCallMany_validates_bundle_block_overrides(BlockOverride bundleOverride, BlockOverride? optionsOverride, ulong? block, string? expectedError, int expectedCode)
    {
        using Context ctx = await CreateContext();
        TransactionBundle bundle = CreateBundle(CreateTransaction());
        bundle.BlockOverride = bundleOverride;

        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result = ctx.DebugRpcModule.debug_traceCallMany([bundle],
            block is null ? BlockParameter.Latest : new BlockParameter(block.Value),
            new GethTraceOptions { BlockOverrides = optionsOverride });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(expectedCode));
            Assert.That(result.Result.Error, Is.EqualTo(expectedError));
            Assert.That(result.Data?.Select(static r => r.Count()).ToArray(), Is.EqualTo(expectedError is null ? new[] { 1 } : null));
        }
    }

    [Test]
    public async Task Debug_traceCallMany_with_invalid_simulation_override_returns_original_error_message()
    {
        using Context ctx = await CreateContext();
        Address ecrecoverAddress = new("0x0000000000000000000000000000000000000001");
        TransactionBundle bundle = CreateBundle(CreateTransaction());
        bundle.StateOverrides = new Dictionary<Address, AccountOverride>
        {
            [ecrecoverAddress] = new() { MovePrecompileToAddress = ecrecoverAddress }
        };

        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result =
            ctx.DebugRpcModule.debug_traceCallMany([bundle], BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.MovePrecompileSelfReference));
            Assert.That(result.Result.Error, Is.EqualTo("MovePrecompileToAddress referenced itself in replacement"));
        }
    }

    [Test]
    public async Task Debug_traceCallMany_block_override_gaslimit_applies()
    {
        using Context ctx = await CreateContext();
        TransactionBundle bundle = CreateBundle(CreateTransaction(gas: 25_000_000));
        bundle.BlockOverride = new BlockOverride { GasLimit = 50_000_000 };

        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result = ctx.DebugRpcModule.debug_traceCallMany([bundle], BlockParameter.Latest);
        Assert.That(result.Data.First().First().Failed, Is.False);
    }

    [Test]
    public async Task Debug_traceCallMany_mixed_bundles_preserves_order()
    {
        using Context ctx = await CreateContext();
        TransactionBundle simple = CreateBundle(CreateTransaction(gas: 4_000_000));
        TransactionBundle withOverride = CreateBundle(CreateTransaction(gas: 25_000_000));
        withOverride.BlockOverride = new BlockOverride { GasLimit = 30_000_000 };
        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result = ctx.DebugRpcModule.debug_traceCallMany([simple, withOverride], BlockParameter.Latest);

        Assert.That(result.Data.Select(r => r.Count()), Is.EqualTo([1, 1]));
    }

    [TestCase(3, TestName = "Debug_traceCallMany_with_minimum_block_number_gap_returns_one_entry_per_bundle")]
    [TestCase(5, TestName = "Debug_traceCallMany_with_block_number_gap_returns_one_entry_per_bundle")]
    public async Task Debug_traceCallMany_with_block_number_gap_returns_one_entry_per_bundle(int secondBundleOffset)
    {
        using Context ctx = await CreateContext();
        ulong headNumber = ctx.Blockchain.BlockTree.Head!.Number;

        TransactionBundle first = CreateBundle(CreateTransaction());
        first.BlockOverride = new BlockOverride { Number = headNumber + 1 };

        TransactionBundle second = CreateBundle(CreateTransaction(to: TestItem.AddressD));
        second.BlockOverride = new BlockOverride { Number = headNumber + (ulong)secondBundleOffset };

        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result =
            ctx.DebugRpcModule.debug_traceCallMany([first, second], BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(System.Linq.Enumerable.Count(result.Data), Is.EqualTo(2));
            Assert.That(result.Data.Select(r => r.Count()), Is.EqualTo([1, 1]));
        }
    }

    [Test]
    public async Task Debug_traceCallMany_caps_gas_to_gas_cap()
    {
        using Context ctx = await CreateContext();
        ulong gasCap = 50_000;
        IJsonRpcConfig config = ctx.Blockchain.Container.Resolve<IJsonRpcConfig>();
        config.GasCap = gasCap;

        // Deploy contract: GAS PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN
        // Returns gas available at start of execution as a 32-byte uint256
        byte[] runtimeCode = Bytes.FromHexString("5a60005260206000f3");
        byte[] initCode = Prepare.EvmCode.ForInitOf(runtimeCode).Done;

        ulong nonce = ctx.Blockchain.StateReader.GetNonce(ctx.Blockchain.BlockTree.Head!.Header, TestItem.AddressD);
        Address contractAddress = ContractAddress.From(TestItem.AddressD, nonce);

        Transaction deployTx = Build.A.Transaction
            .SignedAndResolved(TestItem.PrivateKeyD)
            .WithNonce(nonce)
            .WithCode(initCode)
            .WithGasLimit(100_000)
            .TestObject;
        await ctx.Blockchain.AddBlock(deployTx);

        TransactionBundle bundle = CreateBundle(CreateTransaction(to: contractAddress, value: 0, gas: 100_000));

        JArray result = await RunTraceCallManyAsJson(ctx, [bundle]);

        byte[] returnValue = Bytes.FromHexString((string)result[0][0]!["returnValue"]!);
        ulong gasAvailable = (ulong)returnValue.ToUInt256();
        Assert.That(gasAvailable, Is.LessThan(gasCap));
        Assert.That(gasAvailable, Is.GreaterThan(0UL));
    }

    [Test]
    public async Task Debug_traceCallMany_skips_eip8037_total_cap(
        [Values] bool stream,
        [Values(0UL, 1_000_000_000_000UL)] ulong gasCap,
        [Values(null, Eip8037Constants.TxMaxTotalGasLimit + 1)] ulong? requestGas)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Amsterdam.Instance) { AllowTestChainOverride = false });
        IJsonRpcConfig config = ctx.Blockchain.Container.Resolve<IJsonRpcConfig>();
        config.EnableTracingStreamMode = stream;
        config.GasCap = gasCap;
        TransactionBundle bundle = CreateBundle(new LegacyTransactionForRpc
        {
            From = TestItem.AddressA,
            To = TestItem.AddressB,
            Gas = requestGas,
            GasPrice = UInt256.Zero
        });

        JArray result = await RunTraceCallManyAsJson(ctx, [bundle]);

        Assert.That((bool)result[0][0]!["failed"]!, Is.False);
    }

    [Test]
    public async Task Debug_traceCallMany_resolves_calls_against_the_options_block_override([Values] bool stream, [Values] bool dynamicFees)
    {
        using Context ctx = await Context.Create(new CustomSpecProvider(((ForkActivation)0, Berlin.Instance), ((ForkActivation)1, London.Instance)));
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().EnableTracingStreamMode = stream;
        TransactionForRpc call = dynamicFees
            ? new EIP1559TransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Gas = GasCostOf.Transaction, MaxFeePerGas = UInt256.Zero }
            : new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Gas = GasCostOf.Transaction };
        GethTraceOptions options = new() { BlockOverrides = new BlockOverride { Number = 0 } };

        JArray result = await RunTraceCallManyAsJson(ctx, [CreateBundle(call)], options);

        // Overridden to a Berlin block, a call without fee fields still runs, and one with dynamic fees is rejected.
        Assert.That((bool)result[0][0]!["failed"]!, Is.EqualTo(dynamicFees), result.ToString());
    }

    [TestCaseSource(nameof(DebugTraceCallManyMissingGasCases))]
    public async Task Debug_traceCallMany_missing_or_zero_gas_respects_gas_cap(ulong? requestGas, ulong? configuredGasCap, bool uncapped)
    {
        using Context ctx = await CreateContext();

        ulong blockGasLimit = ctx.Blockchain.BlockTree.Head!.Header.GasLimit;
        ulong gasCap = configuredGasCap ?? blockGasLimit * 10;
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().GasCap = gasCap;

        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result = ctx.DebugRpcModule.debug_traceCallMany(
            [CreateGasProbeBundle(requestGas)],
            BlockParameter.Latest);

        GethLikeTxTrace trace = result.Data.First().First();
        UInt256 gasAvailable = trace.ReturnValue.ToUInt256();
        if (uncapped)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trace.Failed, Is.False, "GasCap=0 should leave simulate execution uncapped rather than forcing zero gas");
                Assert.That(gasAvailable, Is.GreaterThan(UInt256.Zero));
            }
        }
        else
        {
            Assert.That(gasAvailable, Is.GreaterThan((UInt256)blockGasLimit), $"gas available should reflect gasCap ({gasCap}), not block gas limit ({blockGasLimit})");
        }
    }

    [Test]
    public async Task Debug_traceCallMany_with_overrides_enforces_eip8037_total_cap(
        [Values(0UL, 1_000_000_000_000UL)] ulong gasCap)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Amsterdam.Instance) { AllowTestChainOverride = false });
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().GasCap = gasCap;

        // State overrides route the request through the simulate path, which takes the gas-less default at face value.
        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result =
            ctx.DebugRpcModule.debug_traceCallMany([CreateGasProbeBundle()], BlockParameter.Latest);

        Assert.That(result.ErrorCode, Is.Zero, result.Result.Error);
        GethLikeTxTrace trace = result.Data.First().First();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Failed, Is.False);
            Assert.That(trace.ReturnValue.ToUInt256(), Is.GreaterThan(UInt256.Zero));
            Assert.That(trace.ReturnValue.ToUInt256(), Is.LessThanOrEqualTo((UInt256)Eip8037Constants.TxMaxTotalGasLimit));
        }
    }

    [Test]
    public async Task Debug_traceCallMany_with_overrides_caps_default_gas_by_the_executing_block_spec(
        [Values(1UL, 2UL)] ulong blockGap)
    {
        const ulong amsterdamTimestamp = 2_000_000_000;
        CustomSpecProvider specProvider = new(
            ((ForkActivation)0, Osaka.Instance),
            (ForkActivation.TimestampOnly(amsterdamTimestamp), Amsterdam.Instance));
        using Context ctx = await Context.Create(specProvider);
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().GasCap = 1_000_000_000_000UL;
        ulong secondsPerSlot = ctx.Blockchain.Container.Resolve<IBlocksConfig>().SecondsPerSlot;
        ulong headNumber = ctx.Blockchain.BlockTree.Head!.Number;

        // The first bundle runs pre-fork; the second lands exactly on activation through the derived clock,
        // after blockGap - 1 filler blocks.
        TransactionBundle preFork = CreateGasProbeBundle();
        preFork.BlockOverride = new BlockOverride { Time = amsterdamTimestamp - blockGap * secondsPerSlot };
        TransactionBundle activation = CreateGasProbeBundle();
        activation.BlockOverride = new BlockOverride { Number = headNumber + 1 + blockGap };

        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result =
            ctx.DebugRpcModule.debug_traceCallMany([preFork, activation], BlockParameter.Latest);

        Assert.That(result.ErrorCode, Is.Zero, result.Result.Error);
        GethLikeTxTrace[] traces = [.. result.Data.Select(static bundle => bundle.Single())];
        Assert.That(traces, Has.Length.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(traces.Select(static trace => trace.Failed), Is.All.False);
            Assert.That(traces[0].ReturnValue.ToUInt256(), Is.GreaterThan((UInt256)Eip8037Constants.TxMaxTotalGasLimit),
                "pre-fork bundle must be clamped by neither EIP-7825's cap, which the processor never enforces, nor EIP-8037's, which is not active yet");
        }
    }
}
