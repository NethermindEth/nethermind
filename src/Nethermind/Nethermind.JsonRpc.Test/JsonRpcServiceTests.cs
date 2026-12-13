// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Memory;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Evm;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Filters;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Int256;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Admin;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Net;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.JsonRpc.Modules.Web3;
using Nethermind.JsonRpc.Test.Modules;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Serialization.Json;
using Nethermind.State;
using Nethermind.Trie;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.Extensions;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.JsonRpc.Test;

[NonParallelizable]
[TestFixture]
public class JsonRpcServiceTests
{
    [Test]
    public void Safe_public_message_exception_preserves_single_string_constructor()
    {
        ConstructorInfo? constructor = typeof(SafePublicMessageFormatException).GetConstructor([typeof(string)]);
        Assert.That(constructor, Is.Not.Null);

        SafePublicMessageFormatException exception = (SafePublicMessageFormatException)constructor!.Invoke(["invalid input"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Is.EqualTo("invalid input"));
            Assert.That(exception.OmitArgumentPosition, Is.False);
        }
    }

    [TestCase("engine_newPayloadV1", true, true, RpcEndpoint.Http)]
    [TestCase("engine_newPayloadV5", true, true, RpcEndpoint.Http)]
    [TestCase("engine_newPayloadV99", true, true, RpcEndpoint.Http)]
    [TestCase("engine_newPayloadWithWitnessV5", true, true, RpcEndpoint.Http)]
    [TestCase("engine_newPayloadV5", false, false, RpcEndpoint.Http)]
    [TestCase("engine_forkchoiceUpdatedV4", true, false, RpcEndpoint.Http)]
    [TestCase("eth_call", true, false, RpcEndpoint.Http)]
    [TestCase("Engine_newPayloadV5", true, false, RpcEndpoint.Http)]
    [TestCase(null, true, false, RpcEndpoint.Http)]
    [TestCase("engine_newPayloadV5", false, true, RpcEndpoint.IPC)]
    [TestCase("eth_call", false, false, RpcEndpoint.IPC)]
    public async Task New_payload_cancels_pending_collection_before_dispatch(string? method, bool authenticated, bool cancels, RpcEndpoint endpoint)
    {
        using GCKeeper keeper = CreateDelayedGcKeeper();
        Task pending = keeper.ScheduleGCInternal(throttle: false);
        IRpcModuleProvider provider = Substitute.For<IRpcModuleProvider>();
        provider.Check(Arg.Any<string>(), Arg.Any<JsonRpcContext>(), out Arg.Any<string?>(), out Arg.Any<RpcModuleProvider.ResolvedMethodInfo?>())
            .Returns(ModuleResolution.Unknown);
        JsonRpcService service = new(provider, NullLogManager.Instance, new JsonRpcConfig(), keeper);
        JsonRpcContext context = new(endpoint, url: new JsonRpcUrl("http", "localhost", 8551, RpcEndpoint.Http, authenticated, ["engine"]));
        using JsonRpcResponse response = await service.SendRequestAsync(new JsonRpcRequest { Method = method! }, context);
        if (cancels) await pending.WaitAsync(TimeSpan.FromSeconds(5));
        else Assert.That(pending.IsCompleted, Is.False);
        keeper.Dispose();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [SetUp]
    public void Initialize()
    {
        _configurationProvider = new ConfigProvider();
        _logManager = LimboLogs.Instance;
        _gcKeeper = new GCKeeper(NoGCStrategy.Instance, _logManager);
        _context = new JsonRpcContext(RpcEndpoint.Http);
        // StrictHexFormat is pinned for the whole assembly by StrictHexFormatAssemblySetup; no fixture may touch
        // that static, because it is process-global and every concurrent block-parameter parse reads it (#13204).
    }

    [TearDown]
    public void TearDown() => _gcKeeper.Dispose();

    private GCKeeper _gcKeeper = null!;
    private IJsonRpcService _jsonRpcService = null!;
    private IConfigProvider _configurationProvider = null!;
    private ILogManager _logManager = null!;
    private JsonRpcContext _context = null!;

    private static HexBytes ToHexBytes(string value) => new(Bytes.FromHexString(value));

    private static PolymorphicDerivedPayload CreatePolymorphicPayload() =>
        new() { BaseValue = "base", DerivedValue = "derived" };

    private static ResultWrapper<T> AssertWrapperResponse<T>(JsonRpcResponse response)
    {
        Assert.That(response, Is.InstanceOf<ResultWrapper<T>>());
        return (ResultWrapper<T>)response;
    }

    private static IEnumerable<TestCaseData> EthCallNullableTrailingArgumentCases()
    {
        yield return new TestCaseData((object)new object?[] { new LegacyTransactionForRpc() }).SetName("Implicit null");
        yield return new TestCaseData((object)new object?[] { new LegacyTransactionForRpc(), "" }).SetName("Explicit empty string");
        yield return new TestCaseData((object)new object?[] { new LegacyTransactionForRpc(), null }).SetName("Explicit null");
    }

    private static IEnumerable<TestCaseData> InvalidRawUtf8ParamCases()
    {
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBlockByNumber),
            """[{"blockNumber":{}},false]""",
            "invalid argument 0: unknown block parameter type",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBlockByNumber(Arg.Any<BlockParameter>(), Arg.Any<bool>())))
            .SetName("Malformed typed argument");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBlockByNumber),
            """["",false]""",
            "missing value for required argument 0",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBlockByNumber(Arg.Any<BlockParameter>(), Arg.Any<bool>())))
            .SetName("Empty string for non-trailing required argument");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBlockByNumber),
            """[null,false]""",
            "missing value for required argument 0",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBlockByNumber(Arg.Any<BlockParameter>(), Arg.Any<bool>())))
            .SetName("Null for non-trailing required argument");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_feeHistory),
            """[{},"latest"]""",
            "missing value for required argument 2",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_feeHistory(Arg.Any<ulong>(), Arg.Any<BlockParameter>(), Arg.Any<double[]>())))
            .SetName("Missing required argument");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBlockByNumber),
            """["0x1",false,"extra"]""",
            "too many arguments, want at most 2",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBlockByNumber(Arg.Any<BlockParameter>(), Arg.Any<bool>())))
            .SetName("Extra argument");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBlockByNumber),
            """["",false]""",
            "missing value for required argument 0",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBlockByNumber(Arg.Any<BlockParameter>(), Arg.Any<bool>())))
            .SetName("Required argument marked missing before another");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBlockByNumber),
            """["",false,"extra"]""",
            "too many arguments, want at most 2",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBlockByNumber(Arg.Any<BlockParameter>(), Arg.Any<bool>())))
            .SetName("Extra argument alongside a missing marker");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBalance),
            """["cf1dc766fc2c62bef0b67a8de666c8e67acf35f6","0x1036640"]""",
            "invalid argument 0: json: cannot unmarshal hex string without 0x prefix into Go value of type common.Address",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBalance(Arg.Any<Address>(), Arg.Any<BlockParameter?>())))
            .SetName("Address without 0x prefix");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBalance),
            """["0xcf1dc766fc2c62bef0b67a8de666c8e67acf35f6","0x00"]""",
            "invalid argument 1: hex number with leading zero digits",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBalance(Arg.Any<Address>(), Arg.Any<BlockParameter?>())))
            .SetName("Block number boundary leading zero");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBalance),
            """["0xcf1dc766fc2c62bef0b67a8de666c8e67acf35f6","0x01"]""",
            "invalid argument 1: hex number with leading zero digits",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBalance(Arg.Any<Address>(), Arg.Any<BlockParameter?>())))
            .SetName("Block number single digit leading zero one");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBalance),
            """["0xcf1dc766fc2c62bef0b67a8de666c8e67acf35f6","0x0f"]""",
            "invalid argument 1: hex number with leading zero digits",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBalance(Arg.Any<Address>(), Arg.Any<BlockParameter?>())))
            .SetName("Block number single digit leading zero f");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBalance),
            """["0xcf1dc766fc2c62bef0b67a8de666c8e67acf35f6","0x00001036640"]""",
            "invalid argument 1: hex number with leading zero digits",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBalance(Arg.Any<Address>(), Arg.Any<BlockParameter?>())))
            .SetName("Block number with leading zeros");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBalance),
            """["0x0000000000000000000000000000000000000000","0x"]""",
            "invalid argument 1: hex string \"0x\"",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBalance(Arg.Any<Address>(), Arg.Any<BlockParameter?>())))
            .SetName("Empty hex block quantity");
        yield return new TestCaseData(
            nameof(IEthRpcModule.eth_getBalance),
            """["0xcf1dc766fc2c62bef0b67a8de666c8e67acf35f6",{"blockNumber":"0x1036640","blockHash":"0x96cfa0fb5e50b0a3f6cc76f3299cfbf48f17e8b41798d1394474e67ec8a97e9f"}]""",
            "invalid argument 1: cannot specify both BlockHash and BlockNumber, choose one or the other",
            (Action<IEthRpcModule>)(static module => module.DidNotReceive().eth_getBalance(Arg.Any<Address>(), Arg.Any<BlockParameter?>())))
            .SetName("EIP-1898 mutually exclusive block fields");
    }

    private static IEnumerable<TestCaseData> MalformedArgumentCases()
    {
        const string shortHash = "0x96cfa0fb5e50b0a3f6cc76f3299cfbf48f17e8b41798d1394474e67ec8a97e";
        const string fullHash = shortHash + "9f";
        const string shortAddress = "0xcf1dc766fc2c62bef0b67a8de666c8e67acf35";
        const string address = "0xcf1dc766fc2c62bef0b67a8de666c8e67acf35f6";
        yield return new TestCaseData("eth_getBlockByNumber", """["0x10","full"]""",
            "invalid argument 1: json: cannot unmarshal string into Go value of type bool").SetName("Non-boolean full transactions flag");
        yield return new TestCaseData("eth_getBlockByHash", $"""["{shortHash}",false]""",
            "invalid argument 0: hex string has length 62, want 64 for common.Hash").SetName("Short block hash");
        yield return new TestCaseData("eth_getTransactionReceipt", $"""["{shortHash}"]""",
            "invalid argument 0: hex string has length 62, want 64 for common.Hash").SetName("Short transaction hash");
        yield return new TestCaseData("eth_getBlockTransactionCountByNumber", $"""["{shortHash}"]""",
            "invalid argument 0: hex number > 64 bits").SetName("Block number above 64 bits");
        foreach ((string method, string block) in new[]
        {
            ("eth_getTransactionByBlockNumberAndIndex", "0x10"),
            ("eth_getTransactionByBlockHashAndIndex", fullHash),
            ("eth_getRawTransactionByBlockNumberAndIndex", "0x10"),
            ("eth_getRawTransactionByBlockHashAndIndex", fullHash),
            ("eth_getUncleByBlockNumberAndIndex", "0x10"),
            ("eth_getUncleByBlockHashAndIndex", fullHash),
        })
        {
            yield return new TestCaseData(method, $"""["{block}","0xzz"]""",
                "invalid argument 1: json: cannot unmarshal invalid hex string into Go value of type hexutil.Uint").SetName($"Non-hex position index in {method}");
        }
        foreach ((string flag, string kind) in new[] { ("1", "number"), ("{}", "object"), ("[]", "array") })
        {
            yield return new TestCaseData("eth_getBlockByNumber", $"""["0x10",{flag}]""",
                $"invalid argument 1: json: cannot unmarshal {kind} into Go value of type bool").SetName($"Full transactions flag as {kind}");
        }
        foreach ((string index, string reason) in new[] { ("5", "non-string"), ("\"0x\"", "hex string \"0x\""), ("\"zz\"", "hex string without 0x prefix") })
        {
            yield return new TestCaseData("eth_getTransactionByBlockNumberAndIndex", $"""["0x10",{index}]""",
                $"invalid argument 1: json: cannot unmarshal {reason} into Go value of type hexutil.Uint").SetName($"Position index rejected as {reason}");
        }
        yield return new TestCaseData("eth_getBlockByHash", $"""["{fullHash[..^1]}",false]""",
            "invalid argument 0: json: cannot unmarshal hex string of odd length into Go value of type common.Hash").SetName("Odd-length block hash");
        yield return new TestCaseData("eth_getBlockByNumber", $"""["0x{new string('1', 65)}",false]""",
            "invalid argument 0: hex number > 64 bits").SetName("Block number of 65 digits");
        yield return new TestCaseData("eth_getLogs", """[{"fromBlock":"0x1","toBlock":"0x2","address":[null]}]""",
            "invalid argument 0: non-string address at index 0").SetName("Non-string log filter address");
        yield return new TestCaseData("eth_getLogs", """[{"fromBlock":"0x1","toBlock":"0x2","topics":[[true]]}]""",
            "invalid argument 0: invalid topic(s)").SetName("Non-string log filter topic");
        yield return new TestCaseData("eth_getBlockByHash", $"""["{fullHash}","full"]""",
            "invalid argument 1: json: cannot unmarshal string into Go value of type bool").SetName("Non-boolean full transactions flag by hash");
        yield return new TestCaseData("eth_getBalance", $"""["{shortAddress}","latest"]""",
            "invalid argument 0: hex string has length 38, want 40 for common.Address").SetName("Short address");
        yield return new TestCaseData("eth_call", $$"""[{"from":"{{address}}","to":"{{shortAddress}}","data":"0x12"},"latest"]""",
            "invalid argument 0: hex string has length 38, want 40 for common.Address").SetName("Short call target");
        yield return new TestCaseData("eth_getLogs", $$"""[{"fromBlock":"0x1","toBlock":"0x2","address":"{{shortAddress}}"}]""",
            "invalid argument 0: invalid address: hex has invalid length 19 after decoding; expected 20 for address").SetName("Short log filter address");
        yield return new TestCaseData("eth_getLogs", $$"""[{"fromBlock":"0x1","toBlock":"0x2","address":["{{address}}","{{shortAddress}}"]}]""",
            "invalid argument 0: invalid address at index 1: hex has invalid length 19 after decoding; expected 20 for address").SetName("Short log filter address in list");
        yield return new TestCaseData("eth_getLogs", $$"""[{"fromBlock":"0x1","toBlock":"0x2","topics":["{{shortHash}}"]}]""",
            "invalid argument 0: hex has invalid length 31 after decoding; expected 32 for topic").SetName("Short log filter topic");
        yield return new TestCaseData("eth_feeHistory", """["0xzz","0x10",[25,75]]""",
            "invalid argument 0: invalid hex or decimal integer \"0xzz\"").SetName("Non-integer block count");
        yield return new TestCaseData("eth_getStorageAt", $"""["{address}","0x1zz","latest"]""",
            "invalid hex in storage key: \"0x1zz\"").SetName("Non-hex storage slot");
        yield return new TestCaseData("eth_getProof", $"""["{address}",["0x1zz"],"0x10"]""",
            "invalid hex in storage key: \"0x1zz\"").SetName("Non-hex proof storage key");
        yield return new TestCaseData("eth_getStorageAt", $"""["{address}","0x{new string('1', 65)}","latest"]""",
            $"storage key too long (want at most 32 bytes): \"0x{new string('1', 65)}\"").SetName("Storage slot above 32 bytes");
    }

    private static IEnumerable<TestCaseData> RuntimePolymorphicPayloadCases()
    {
        yield return new TestCaseData(
            ResultWrapper<PolymorphicBasePayload>.Success(CreatePolymorphicPayload()),
            new Func<JsonElement, JsonElement>(static root => root.GetProperty("result"))).SetName("Success payload");
        yield return new TestCaseData(
            ResultWrapper<PolymorphicBasePayload[]>.Success(new PolymorphicDerivedPayload[] { CreatePolymorphicPayload() }),
            new Func<JsonElement, JsonElement>(static root => root.GetProperty("result")[0])).SetName("Success array payload");
        yield return new TestCaseData(
            ResultWrapper<string, PolymorphicBasePayload>.Fail("typed", ErrorCodes.InvalidParams, CreatePolymorphicPayload()),
            new Func<JsonElement, JsonElement>(static root => root.GetProperty("error").GetProperty("data"))).SetName("Error data payload");
    }

    private static JsonRpcErrorResponse AssertJsonRpcError(JsonRpcResponse response, int expectedCode, string? expectedMessage = null)
    {
        Assert.That(response, Is.InstanceOf<JsonRpcErrorResponse>());
        JsonRpcErrorResponse errorResponse = (JsonRpcErrorResponse)response;
        Assert.That(errorResponse.Error?.Code, Is.EqualTo(expectedCode));
        if (expectedMessage is not null)
        {
            Assert.That(errorResponse.Error?.Message, Is.EqualTo(expectedMessage));
        }

        return errorResponse;
    }

    private static void AssertInvalidParamsWithoutData(JsonRpcResponse response, string expectedMessage)
    {
        JsonRpcErrorResponse errorResponse = AssertJsonRpcError(response, ErrorCodes.InvalidParams, expectedMessage);
        Assert.That(errorResponse.Error?.Data, Is.Null);
    }

    private JsonRpcResponse TestRequest<T>(T module, string method, params object?[]? parameters) where T : IRpcModule =>
        TestRequestWithPool(new SingletonModulePool<T>(new SingletonFactory<T>(module), true), method, parameters);

    private JsonRpcResponse TestRequestWithPool<T>(IRpcModulePool<T> pool, string method, params object?[]? parameters) where T : IRpcModule
    {
        JsonRpcRequest request = RpcTest.BuildJsonRequest(method, parameters);
        return SendRequestWithPool(pool, request);
    }

    private JsonRpcResponse TestRawRequest<T>(T module, string method, string rawParameters) where T : IRpcModule =>
        SendRequestWithPool(
            new SingletonModulePool<T>(new SingletonFactory<T>(module), true),
            new JsonRpcRequest
            {
                JsonRpc = "2.0",
                Method = method,
                ParamsUtf8 = Encoding.UTF8.GetBytes(rawParameters),
                ParamsKind = JsonValueKind.Array,
                Id = 67
            });

    private JsonRpcResponse SendRequestWithPool<T>(IRpcModulePool<T> pool, JsonRpcRequest request) where T : IRpcModule
    {
        RpcModuleProvider moduleProvider = new(new RealFileSystem(), _configurationProvider.GetConfig<IJsonRpcConfig>(), new EthereumJsonSerializer(), LimboLogs.Instance);
        moduleProvider.Register(pool);
        _jsonRpcService = new JsonRpcService(moduleProvider, _logManager, _configurationProvider.GetConfig<IJsonRpcConfig>(), _gcKeeper);
        JsonRpcResponse response = _jsonRpcService.SendRequestAsync(request, _context).Result;
        Assert.That(response.Id, Is.EqualTo(request.Id));
        return response;
    }

    [Test]
    public async Task Trailing_cancellation_token_is_cancelled_by_request_abort_or_timeout([Values] bool abort)
    {
        IMetadataTestRpcModule module = Substitute.For<IMetadataTestRpcModule>();
        JsonRpcService service = CreateServiceFor(module);
        using CancellationTokenSource requestAbort = new();
        TimeoutTestHelper.TrackingCancellationTokenSource timeout = TimeoutTestHelper.RentTrackingTimeoutSourceForNextRequest();
        bool cancelledOnlyOnTrigger = false;
        module.test_cancellation_token(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            CancellationToken token = call.ArgAt<CancellationToken>(1);
            bool cancelledBefore = token.IsCancellationRequested;
            (abort ? requestAbort : timeout).Cancel();
            cancelledOnlyOnTrigger = !cancelledBefore && token.IsCancellationRequested;
            token.ThrowIfCancellationRequested();
            return ResultWrapper<string>.Success(call.ArgAt<string>(0));
        });

        try
        {
            int? errorCode = null;
            OperationCanceledException? unanswered = null;
            try
            {
                using JsonRpcResponse response = await service.SendRequestAsync(RpcTest.BuildJsonRequest("test_cancellation_token", "a"), _context, requestAbort.Token);
                errorCode = (response as JsonRpcErrorResponse)?.Error?.Code;
            }
            catch (OperationCanceledException exception)
            {
                unanswered = exception;
            }

            using JsonRpcResponse extraArgument = await service.SendRequestAsync(RpcTest.BuildJsonRequest("test_cancellation_token", "a", "b"), _context);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(cancelledOnlyOnTrigger, Is.True);
                // An abort ends the request unanswered, like one abandoned in the module queue; a timeout is answered.
                Assert.That(unanswered?.CancellationToken, Is.EqualTo(abort ? requestAbort.Token : null));
                Assert.That(errorCode, Is.EqualTo(abort ? null : ErrorCodes.Timeout));
                AssertInvalidParamsWithoutData(extraArgument, "too many arguments, want at most 1");
            }
        }
        finally
        {
            TimeoutTestHelper.DisposeIfNotAlreadyObserved(timeout);
        }
    }

    [Test]
    public async Task Request_abort_after_the_method_returned_does_not_cancel_its_returned_timeout_source()
    {
        IMetadataTestRpcModule module = Substitute.For<IMetadataTestRpcModule>();
        JsonRpcService service = CreateServiceFor(module);
        using CancellationTokenSource requestAbort = new();
        TimeoutTestHelper.TrackingCancellationTokenSource timeout = TimeoutTestHelper.RentTrackingTimeoutSourceForNextRequest();
        module.test_cancellation_token(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => ResultWrapper<string>.Success(call.ArgAt<string>(0)));

        try
        {
            using JsonRpcResponse response = await service.SendRequestAsync(RpcTest.BuildJsonRequest("test_cancellation_token", "a"), _context, requestAbort.Token);
            await requestAbort.CancelAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(response, Is.Not.InstanceOf<JsonRpcErrorResponse>());
                // The source goes back to the pool, where a late abort of the finished request would cancel the next renter.
                Assert.That(timeout.IsCancellationRequested, Is.False);
            }
        }
        finally
        {
            TimeoutTestHelper.DisposeIfNotAlreadyObserved(timeout);
        }
    }

    private static GCKeeper CreateDelayedGcKeeper()
    {
        IGCStrategy strategy = Substitute.For<IGCStrategy>();
        strategy.PostBlockDelayMs.Returns(60_000);
        strategy.GetForcedGCParams().Returns((GcLevel.Gen1, GcCompaction.Yes));
        return new GCKeeper(strategy, NullLogManager.Instance);
    }

    private (JsonRpcService Service, JsonRpcContext Context, IEngineRpcModule Module) CreatePayloadService(bool authenticated = true, GCKeeper? keeper = null)
    {
        IEngineRpcModule module = Substitute.For<IEngineRpcModule>();
        module.engine_newPayloadV4(Arg.Any<ExecutionPayloadV3>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>())
            .Returns(ResultWrapper<PayloadStatusV1>.Success(PayloadStatusV1.Accepted));
        IJsonRpcConfig config = _configurationProvider.GetConfig<IJsonRpcConfig>();
        RpcModuleProvider provider = new(new RealFileSystem(), config, new EthereumJsonSerializer(), LimboLogs.Instance);
        provider.Register(new SingletonModulePool<IEngineRpcModule>(new SingletonFactory<IEngineRpcModule>(module), true));
        JsonRpcContext context = new(RpcEndpoint.Http, url: new JsonRpcUrl("http", "localhost", 8551, RpcEndpoint.Http, authenticated, [ModuleType.Engine]));
        return (new JsonRpcService(provider, _logManager, config, keeper ?? _gcKeeper), context, module);
    }

    private static JsonRpcRequest DecodePayload(JsonRpcService service, JsonRpcContext context, byte[] body, bool early)
    {
        bool decoded = JsonRpcRequestDecoder.TryReadSingleObjectRequest(body, out JsonRpcRequest? request, service, context);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded, Is.True);
            Assert.That(request is JsonRpcService.PayloadRequest, Is.EqualTo(early));
        }
        return request!;
    }

    private const string PayloadMethod = """ "method":"engine_newPayloadV4" """;
    private const string PayloadParameters = """ "params":[{"transactions":["0x01"]},[],"0x0000000000000000000000000000000000000000000000000000000000000000",[]] """;

    [TestCase(PayloadMethod + "," + PayloadParameters, true)]
    [TestCase(PayloadParameters + "," + PayloadMethod, false)]
    [TestCase(PayloadMethod + ",\"params\":[{}]," + PayloadParameters, false)]
    [TestCase(PayloadMethod + "," + PayloadParameters + "," + PayloadMethod, false)]
    public async Task Payload_binding_respects_envelope_order(string fields, bool early)
    {
        (JsonRpcService service, JsonRpcContext context, IEngineRpcModule module) = CreatePayloadService();
        byte[] body = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":1,{fields}}}");
        JsonRpcRequest request = DecodePayload(service, context, body, early);
        object? prepared = (request as JsonRpcService.PayloadRequest)?.Arguments[0];
        using JsonRpcResponse response = await service.SendRequestAsync(request, context);
        Assert.That(RpcTest.AssertSuccess<PayloadStatusV1>(response), Is.SameAs(PayloadStatusV1.Accepted));
        await module.Received(1).engine_newPayloadV4(
            Arg.Is<ExecutionPayloadV3>(p => (!early || ReferenceEquals(p, prepared)) && p.Transactions.Length == 1 && p.Transactions[0][0] == 1),
            Arg.Any<Hash256?[]>(), Keccak.Zero, Arg.Any<byte[][]?>());
    }

    [Test]
    public async Task Payload_v6_dispatch_reuses_the_decoded_inclusion_list()
    {
        (JsonRpcService service, JsonRpcContext context, IEngineRpcModule module) = CreatePayloadService();
        PayloadStatusV2 status = new() { Status = PayloadStatusV1.Accepted.Status };
        module.engine_newPayloadV6(Arg.Any<ExecutionPayloadV4>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>(), Arg.Any<byte[][]?>())
            .Returns(ResultWrapper<PayloadStatusV2>.Success(status));
        byte[] body = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"engine_newPayloadV6","params":[{"transactions":[]},[],"0x0000000000000000000000000000000000000000000000000000000000000000",[],["0x0102"]]}""");
        JsonRpcRequest request = DecodePayload(service, context, body, early: true);
        byte[][] list = (byte[][])((JsonRpcService.PayloadRequest)request).Arguments[4]!;
        using JsonRpcResponse response = await service.SendRequestAsync(request, context);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RpcTest.AssertSuccess<PayloadStatusV2>(response), Is.SameAs(status));
            Assert.That(list.Single(), Is.EqualTo(new byte[] { 1, 2 }));
        }
        await module.Received(1).engine_newPayloadV6(Arg.Any<ExecutionPayloadV4>(), Arg.Any<Hash256?[]>(), Keccak.Zero, Arg.Any<byte[][]?>(), list);
    }

    [Test]
    public async Task Only_authenticated_payload_binding_cancels_pending_collection_before_dispatch([Values] bool authenticated)
    {
        using GCKeeper keeper = CreateDelayedGcKeeper();
        (JsonRpcService service, JsonRpcContext context, _) = CreatePayloadService(authenticated, keeper);
        Task pending = keeper.ScheduleGCInternal(throttle: false);
        byte[] body = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":1,{PayloadMethod},{PayloadParameters}}}");
        DecodePayload(service, context, body, early: authenticated);
        if (authenticated) await pending.WaitAsync(TimeSpan.FromSeconds(5));
        else Assert.That(pending.IsCompleted, Is.False);
    }

    [TestCase("[]")]
    [TestCase("[{},1]")]
    [TestCase("[{\"transactions\":false},[],null,[]]")]
    public async Task Invalid_payload_arguments_keep_the_normal_binding_error(string parameters)
    {
        (JsonRpcService service, JsonRpcContext context, _) = CreatePayloadService();
        byte[] body = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":1,{PayloadMethod},\"params\":{parameters}}}");
        JsonRpcRequest request = DecodePayload(service, context, body, early: false);
        using JsonRpcResponse response = await service.SendRequestAsync(request, context);
        AssertJsonRpcError(response, ErrorCodes.InvalidParams);
    }

    private JsonRpcService CreateServiceFor(IMetadataTestRpcModule module)
    {
        IJsonRpcConfig config = _configurationProvider.GetConfig<IJsonRpcConfig>();
        RpcModuleProvider moduleProvider = new(new RealFileSystem(), config, new EthereumJsonSerializer(), LimboLogs.Instance);
        moduleProvider.Register(new SingletonModulePool<IMetadataTestRpcModule>(new SingletonFactory<IMetadataTestRpcModule>(module), true));
        return new JsonRpcService(moduleProvider, _logManager, config, _gcKeeper);
    }

    [Test]
    public void Request_context_is_current_only_while_the_method_runs()
    {
        JsonRpcContext? seen = null;
        long request = ExternalRequest.None;
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_chainId().Returns(_ =>
        {
            seen = JsonRpcContext.Current;
            request = ExternalRequest.Current;
            return ResultWrapper<ulong>.Success(1);
        });

        JsonRpcResponse response = TestRequest(ethRpcModule, "eth_chainId");
        long afterInvoke = ExternalRequest.Current;
        RpcTest.SerializeResponse(response);
        RpcTest.AssertSuccess<ulong>(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seen, Is.SameAs(_context));
            Assert.That(JsonRpcContext.Current, Is.Null);
            Assert.That(request, Is.Not.EqualTo(ExternalRequest.None), "the method runs as a request of its own");
            Assert.That(afterInvoke, Is.EqualTo(ExternalRequest.None), "the request ends with the method");
            Assert.That(ExternalRequest.Current, Is.EqualTo(ExternalRequest.None), "writing the response leaves no request entered");
        }
    }

    [TestCase(false, 2UL, TestName = "Number")]
    [TestCase(true, 513UL, TestName = "Size")]
    public void Eth_module_populates_block_data(bool assertSize, ulong expected)
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        ethRpcModule.eth_getBlockByNumber(Arg.Any<BlockParameter>(), true).ReturnsForAnyArgs(x => ResultWrapper<BlockForRpc>.Success(new BlockForRpc(Build.A.Block.WithNumber(2).TestObject, true, specProvider)));
        BlockForRpc result = RpcTest.AssertSuccess<BlockForRpc>(TestRequest(ethRpcModule, "eth_getBlockByNumber", "0x1b4", "true"));
        Assert.That(assertSize ? (ulong)result.Size : result.Number!.Value, Is.EqualTo(expected));
    }

    [Test]
    public void CanRunEthSimulateV1Empty()
    {
        SimulatePayload<TransactionForRpc> payload = new() { BlockStateCalls = [] };
        string serializedCall = new EthereumJsonSerializer().Serialize(payload);
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_simulateV1(payload).ReturnsForAnyArgs(static _ =>
            ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>>.Success([]));
        IReadOnlyList<SimulateBlockResult<SimulateCallResult>> result =
            RpcTest.AssertSuccess<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>>(TestRequest(ethRpcModule, "eth_simulateV1", serializedCall));
        Assert.That(result, Is.Empty);
    }

    [Test]
    public void CanHandleOptionalArguments()
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        HexBytes expected = ToHexBytes("0x01");
        ethRpcModule.eth_call(Arg.Any<SignableTransactionForRpc>()).ReturnsForAnyArgs(_ => ResultWrapper<HexBytes>.Success(expected));
        HexBytes result = RpcTest.AssertSuccess<HexBytes>(TestRequest(ethRpcModule, "eth_call", new LegacyTransactionForRpc()));
        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void Value_type_result_failure_without_error_data_does_not_emit_default_data()
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_call(Arg.Any<SignableTransactionForRpc>()).ReturnsForAnyArgs(_ => ResultWrapper<HexBytes>.Fail("out of gas", ErrorCodes.ExecutionError));

        ResultWrapper<HexBytes> response = AssertWrapperResponse<HexBytes>(TestRequest(ethRpcModule, "eth_call", new LegacyTransactionForRpc()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.ExecutionError));
            Assert.That(response.Result.Error, Is.EqualTo("out of gas"));
            Assert.That(response.HasErrorData, Is.False);
        }
    }

    [Test]
    public void Typed_error_data_false_is_serialized()
    {
        ResultWrapper<string, bool> response = ResultWrapper<string, bool>.Fail("typed", ErrorCodes.InvalidParams, false);
        response.Id = 67;

        string serialized = RpcTest.SerializeResponse(response);

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"typed\",\"data\":false},\"id\":67}"));
    }

    [Test]
    public void Payload_type_shape_classifies_runtime_polymorphic_types()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RpcPayloadTypeShape<int>.CanHaveDerivedRuntimeType, Is.False);
            Assert.That(RpcPayloadTypeShape<SealedPayload>.CanHaveDerivedRuntimeType, Is.False);
            Assert.That(RpcPayloadTypeShape<object>.CanHaveDerivedRuntimeType, Is.True);
            Assert.That(RpcPayloadTypeShape<PolymorphicBasePayload>.CanHaveDerivedRuntimeType, Is.True);
            Assert.That(RpcPayloadTypeShape<SealedPayload[]>.CanHaveDerivedRuntimeType, Is.False);
            Assert.That(RpcPayloadTypeShape<PolymorphicBasePayload[]>.CanHaveDerivedRuntimeType, Is.True);
            Assert.That(RpcPayloadTypeShape<SealedPayload>.CanBeStreamable, Is.False);
            Assert.That(RpcPayloadTypeShape<PolymorphicBasePayload>.CanBeStreamable, Is.True);
        }
    }

    [TestCaseSource(nameof(RuntimePolymorphicPayloadCases))]
    public void Runtime_polymorphic_payload_uses_runtime_type_info(JsonRpcResponse response, Func<JsonElement, JsonElement> getPayload)
    {
        response.Id = 67;

        string serialized = RpcTest.SerializeResponse(response);

        using JsonDocument document = JsonDocument.Parse(serialized);
        JsonElement payload = getPayload(document.RootElement);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.GetProperty("baseValue").GetString(), Is.EqualTo("base"));
            Assert.That(payload.GetProperty("derivedValue").GetString(), Is.EqualTo("derived"));
        }
    }

    [Test]
    public void Error_message_serialization_uses_relaxed_json_escaping()
    {
        JsonRpcErrorResponse response = new()
        {
            Error = new Error { Code = ErrorCodes.InvalidInput, Message = "missing \"to\" and 1 < 2" },
            Id = 67
        };

        string serialized = RpcTest.SerializeResponse(response);

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"missing \\\"to\\\" and 1 < 2\"},\"id\":67}"));
    }

    [TestCase(null, "null")]
    [TestCase(1UL, "\"0x1\"")]
    public void Nullable_quantity_result_serializes_null_and_hex_value(ulong? value, string expectedResult)
    {
        ResultWrapper<ulong?> response = ResultWrapper<ulong?>.Success(value);
        response.Id = 67;

        string serialized = RpcTest.SerializeResponse(response);

        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":{expectedResult},\"id\":67}}"));
    }

    [Test]
    public void Web3_client_version_serializes_string_result()
    {
        IWeb3RpcModule web3RpcModule = Substitute.For<IWeb3RpcModule>();
        web3RpcModule.web3_clientVersion().Returns(ResultWrapper<string>.Success("Nethermind/test"));

        string serialized = RpcTest.SerializeResponse(TestRequest(web3RpcModule, "web3_clientVersion"));

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"Nethermind/test\",\"id\":67}"));
    }

    [Test]
    public async Task Admin_peers_is_working_with_empty_or_null_params([Values] bool useNullParams)
    {
        IAdminRpcModule adminRpcModule = Substitute.For<IAdminRpcModule>();
        PeerInfo[] expectedPeers = [new PeerInfo { Enode = "enode://expected-peer" }];
        adminRpcModule.admin_peers(false).Returns(ResultWrapper<PeerInfo[]>.Success(expectedPeers));

        JsonRpcResponse response = useNullParams
            ? await RpcTest.TestRequest(adminRpcModule, "admin_peers", (object?[]?)null)
            : await RpcTest.TestRequest(adminRpcModule, "admin_peers");

        PeerInfo[] result = RpcTest.AssertSuccess<PeerInfo[]>(response);
        Assert.That(result, Is.SameAs(expectedPeers));
        adminRpcModule.Received(1).admin_peers(false);
    }

    // Receipt RPCs surface "neither stored nor reproducible" as ResourceNotFoundException; only eth_getLogs has a
    // module-level catch, so every other receipt method depends on this central mapping. Without it the exception
    // would hit the ArgumentException arm (it derives from it) and answer "invalid params".
    [Test]
    public void Resource_not_found_maps_to_pruned_history_unavailable()
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_getBlockReceipts(Arg.Any<BlockParameter>())
            .ThrowsForAnyArgs(new ResourceNotFoundException("receipts are neither stored nor reproducible"));

        JsonRpcResponse response = TestRequest(ethRpcModule, "eth_getBlockReceipts", "0x1b4");

#pragma warning disable NUnit2045 // The type assertion must pass before casting the result.
        Assert.That(response, Is.InstanceOf<JsonRpcErrorResponse>());
#pragma warning restore NUnit2045
        Assert.That(((JsonRpcErrorResponse)response).Error?.Code, Is.EqualTo(ErrorCodes.PrunedHistoryUnavailable));
    }

    [Test]
    public void Case_sensitivity_test()
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_chainId().ReturnsForAnyArgs(ResultWrapper<ulong>.Success(1ul));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TestRequest(ethRpcModule, "eth_chainID"), Is.InstanceOf<JsonRpcErrorResponse>());
            Assert.That(TestRequest(ethRpcModule, "eth_chainId"), Is.InstanceOf<ResultWrapper<ulong>>());
        }
    }

    [Test]
    public void Request_method_is_canonicalized_to_the_dispatched_name([Values(" eth_chainId", "eth_chainId\t", "\neth_chainId ", "eth_chainId")] string method)
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_chainId().ReturnsForAnyArgs(ResultWrapper<ulong>.Success(1ul));
        JsonRpcRequest request = RpcTest.BuildJsonRequest(method);

        JsonRpcResponse response = SendRequestWithPool(new SingletonModulePool<IEthRpcModule>(new SingletonFactory<IEthRpcModule>(ethRpcModule), true), request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Is.InstanceOf<ResultWrapper<ulong>>());
            Assert.That(request.Method, Is.EqualTo("eth_chainId"));
        }
    }

    [Test]
    public void No_parameter_methods_reject_non_empty_array_params_before_invocation()
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_chainId().ReturnsForAnyArgs(ResultWrapper<ulong>.Success(1ul));

        Assert.That(TestRequest(ethRpcModule, "eth_chainId", "0x1"), Is.InstanceOf<JsonRpcErrorResponse>());
        ethRpcModule.DidNotReceive().eth_chainId();
    }

    [Test]
    public void Will_return_to_pool_on_arbitrary_error()
    {
        IRpcModulePool<IEthRpcModule> pool = Substitute.For<IRpcModulePool<IEthRpcModule>>();
        IEthRpcModule rpcModule = Substitute.For<IEthRpcModule>();
        pool.GetModule(false, Arg.Any<CancellationToken>()).Returns(rpcModule);

        rpcModule.eth_getLogs(Arg.Any<Filter>())
            .Throws(new Exception("test exception"));

        JsonRpcErrorResponse response = AssertJsonRpcError(TestRequestWithPool(pool, "eth_getLogs", "{}"), ErrorCodes.InternalError);
        rpcModule.Received().eth_getLogs(Arg.Any<Filter>());

        response.Dispose();
        pool.Received().ReturnModule(rpcModule);
    }

    [TestCase("eth_getLogs", "0x1")]
    [TestCase("eth_newFilter", "0x1")]
    [TestCase("eth_getBalance", "0xzz", "latest")]
    [TestCase("eth_getBalance")]
    [TestCase("eth_chainId", "0x1")]
    public void Returns_module_to_pool_once_on_invalid_params(string method, params object[] parameters)
    {
        IRpcModulePool<IEthRpcModule> pool = Substitute.For<IRpcModulePool<IEthRpcModule>>();
        IEthRpcModule rpcModule = Substitute.For<IEthRpcModule>();
        pool.GetModule(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(rpcModule);

        JsonRpcErrorResponse response = AssertJsonRpcError(TestRequestWithPool(pool, method, parameters), ErrorCodes.InvalidParams);
        response.Dispose();

        using (Assert.EnterMultipleScope())
        {
            pool.Received(1).ReturnModule(rpcModule);
            Assert.That(rpcModule.ReceivedCalls(), Is.Empty);
        }
    }

    [Test]
    public void Returns_eth_getLogs_module_when_parameter_binding_throws_after_rental()
    {
        IRpcModulePool<IEthRpcModule> pool = Substitute.For<IRpcModulePool<IEthRpcModule>>();
        IEthRpcModule rpcModule = Substitute.For<IEthRpcModule>();
        pool.GetModule(false, Arg.Any<CancellationToken>()).Returns(rpcModule);
        JsonRpcRequest request = new()
        {
            JsonRpc = "2.0",
            Method = "eth_getLogs",
            ParamsUtf8 = Encoding.UTF8.GetBytes("""[{"fromBlock":"0x1","toBlock":"0x2","address":[null]}]"""),
            ParamsKind = JsonValueKind.Array,
            Id = 67
        };

        using JsonRpcErrorResponse response = AssertJsonRpcError(
            SendRequestWithPool(pool, request),
            ErrorCodes.InvalidParams,
            "invalid argument 0: non-string address at index 0");

        using (Assert.EnterMultipleScope())
        {
            pool.Received(1).ReturnModule(rpcModule);
            Assert.That(rpcModule.ReceivedCalls(), Is.Empty);
        }
    }

    [Test]
    public async Task Returns_internal_error_without_renting_module_when_logging_throws([Values("eth_getLogs", "eth_newFilter")] string method)
    {
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsTrace.Returns(true);
        logger.IsError.Returns(true);
        logger.When(static l => l.Trace(Arg.Is<string>(static text => text.StartsWith("Executing JSON RPC call"))))
            .Do(static _ => throw new ArgumentException("log failed"));
        _logManager = new OneLoggerLogManager(new ILogger(logger));

        IRpcModulePool<IEthRpcModule> pool = Substitute.For<IRpcModulePool<IEthRpcModule>>();
        IEthRpcModule rpcModule = Substitute.For<IEthRpcModule>();
        pool.GetModule(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(rpcModule);

        JsonRpcErrorResponse response = AssertJsonRpcError(TestRequestWithPool(pool, method, "{}"), ErrorCodes.InternalError);
        response.Dispose();

        using (Assert.EnterMultipleScope())
        {
            await pool.DidNotReceive().GetModule(Arg.Any<bool>(), Arg.Any<CancellationToken>());
            pool.DidNotReceive().ReturnModule(Arg.Any<IEthRpcModule>());
            Assert.That(rpcModule.ReceivedCalls(), Is.Empty);
            logger.Received(1).Error(Arg.Any<string>(), Arg.Any<ArgumentException>());
        }
    }

    // A streamed trace executes while the response is written, on the module's own overridable env; the module must
    // therefore stay rented until the response is disposed, or the next rental races it on that env.
    [Test]
    public void Returns_module_to_pool_only_after_a_streamed_result_is_disposed([Values] bool streamed)
    {
        IRpcModulePool<ITraceRpcModule> pool = Substitute.For<IRpcModulePool<ITraceRpcModule>>();
        ITraceRpcModule rpcModule = Substitute.For<ITraceRpcModule>();
        pool.GetModule(false, Arg.Any<CancellationToken>()).Returns(rpcModule);
        using CancellationTokenSource timeoutCts = new();
        IEnumerable<ParityTxTraceFromReplay> traces = streamed
            ? new ParityTxTraceStreamingResult<ParityTxTraceFromReplay>(static (_, _, _) => { }, timeoutCts, LimboLogs.Instance.GetClassLogger<JsonRpcServiceTests>())
            : [];
        rpcModule.trace_replayBlockTransactions(Arg.Any<BlockParameter>(), Arg.Any<string[]>())
            .Returns(ResultWrapper<IEnumerable<ParityTxTraceFromReplay>>.Success(traces));

        JsonRpcResponse response = TestRequestWithPool(pool, "trace_replayBlockTransactions", "latest", new[] { "trace" });

        pool.Received(streamed ? 0 : 1).ReturnModule(rpcModule);
        response.Dispose();
        pool.Received(1).ReturnModule(rpcModule);
    }

    [Test]
    public async Task Buffered_call_many_holds_the_module_while_enumerating_calls()
    {
        _configurationProvider.GetConfig<IJsonRpcConfig>().EnabledModules = [ModuleType.Debug];
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        IRpcModulePool<IDebugRpcModule> pool = Substitute.For<IRpcModulePool<IDebugRpcModule>>();
        IDebugRpcModule module = chain.DebugRpcModule;
        pool.GetModule(false, Arg.Any<CancellationToken>()).Returns(module);
        LegacyTransactionForRpc call = new() { From = TestItem.AddressA, To = TestItem.AddressD };
        TransactionBundle[] bundles = [new() { Transactions = [call, call] }];

        JsonRpcResponse response = TestRequestWithPool(pool, "debug_traceCallMany", bundles, "latest", new { streamMode = false });
        ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> result = AssertWrapperResponse<IEnumerable<IEnumerable<GethLikeTxTrace>>>(response);
        using (response)
        using (IEnumerator<IEnumerable<GethLikeTxTrace>> bundlesEnumerator = result.Data.GetEnumerator())
        {
            Assert.That(bundlesEnumerator.MoveNext(), Is.True);
            using IEnumerator<GethLikeTxTrace> calls = bundlesEnumerator.Current.GetEnumerator();
            Assert.That(calls.MoveNext(), Is.True);
            pool.DidNotReceive().ReturnModule(module);
            Assert.That(calls.MoveNext(), Is.True);
        }
        pool.Received(1).ReturnModule(module);
    }

    private static IEnumerable<(Exception Exception, int Code, bool CancelTimeout)> ReplayFailures()
    {
        yield return (new MissingTrieNodeException("Node missing", null, TreePath.Empty, TestItem.KeccakA), ErrorCodes.ResourceNotFound, false);
        yield return (new TargetInvocationException(new MissingTrieNodeException("Node missing", null, TreePath.Empty, TestItem.KeccakA)), ErrorCodes.ResourceNotFound, false);
        yield return (new ResourceNotFoundException("History pruned"), ErrorCodes.PrunedHistoryUnavailable, false);
        yield return (new InsufficientBalanceException(TestItem.AddressA), ErrorCodes.InvalidInput, false);
        yield return (new InvalidOperationException("Replay failed"), ErrorCodes.InternalError, false);
        yield return (new IOException("History read failed"), ErrorCodes.InternalError, false);
        yield return (new ArgumentException("Invalid replay argument"), ErrorCodes.InvalidParams, false);
        yield return (new LimitExceededException("limit"), ErrorCodes.LimitExceeded, false);
        yield return (new OperationCanceledException("Replay timeout"), ErrorCodes.Timeout, false);
        yield return (new OperationCanceledException("Replay timeout"), ErrorCodes.Timeout, true);
    }

    [Test]
    public async Task Streamed_serialization_failure_preserves_typed_mapping(
        [Values("json", "format", "duration")] string kind, [Values] bool wrapped)
    {
        IRpcModulePool<ITraceRpcModule> pool = Substitute.For<IRpcModulePool<ITraceRpcModule>>();
        ITraceRpcModule rpcModule = Substitute.For<ITraceRpcModule>();
        pool.GetModule(false, Arg.Any<CancellationToken>()).Returns(rpcModule);
        using CancellationTokenSource timeout = new();
        Exception cause = kind switch
        {
            "json" => new JsonException("Cannot serialize trace"),
            "format" => new FormatException("Cannot serialize trace"),
            _ => new TraceDurationFormatException("bad duration")
        };
        Exception failure = wrapped ? new TargetInvocationException(cause) : cause;
        rpcModule.trace_replayTransaction(Arg.Any<Hash256>(), Arg.Any<string[]>(), Arg.Any<bool>())
            .Returns(ResultWrapper<ParityTxTraceFromReplay?>.Success(new ParityTxTraceFromReplayStreamingResult(
                (_, _, _) => throw failure, timeout, LimboLogs.Instance.GetClassLogger<JsonRpcServiceTests>())));
        TestLogger logger = new();
        _logManager = new OneLoggerLogManager(new(logger));
        using JsonRpcResponse response = TestRequestWithPool(pool, "trace_replayTransaction", TestItem.KeccakA.ToString(), new[] { "trace" });
        using MemoryStream stream = new();
        PipeWriter writer = PipeWriter.Create(stream);
        await JsonRpcResponseWriter.WriteAsync(writer, response, EthereumJsonSerializer.JsonOptions, CancellationToken.None);
        await writer.CompleteAsync();
        bool durationError = kind == "duration" && !wrapped;
        string expected = durationError
            ? """{"jsonrpc":"2.0","error":{"code":-32000,"message":"bad duration"},"id":67}"""
            : JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                error = new { code = ErrorCodes.InternalError, message = "Internal error" },
                id = 67
            });
        // The processor does not log a replacement error, so for -32603 the cause line is the only record of its message.
        string[] expectedCause = durationError
            ? []
            : [$"{InternalErrorCause}, request: Id:67, trace_replayTransaction(params omitted), exception chain: {cause.GetType()}: {cause.Message}"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Encoding.UTF8.GetString(stream.ToArray()), Is.EqualTo(expected));
            Assert.That(logger.LogList.Where(static line => line.StartsWith(InternalErrorCause, StringComparison.Ordinal)), Is.EqualTo(expectedCause));
            pool.DidNotReceive().ReturnModule(rpcModule);
        }
        response.Dispose();
        pool.Received(1).ReturnModule(rpcModule);
    }

    [Test]
    public async Task Only_deferred_execution_results_get_streaming_recovery([Values] bool deferred)
    {
        IRpcModulePool<ITraceRpcModule> pool = Substitute.For<IRpcModulePool<ITraceRpcModule>>();
        ITraceRpcModule rpcModule = Substitute.For<ITraceRpcModule>();
        pool.GetModule(false, Arg.Any<CancellationToken>()).Returns(rpcModule);
        InvalidOperationException failure = new("Result write failed");
        FailingReplayResult result = deferred ? new DeferredFailingReplayResult(failure) : new FailingReplayResult(failure);
        rpcModule.trace_replayTransaction(Arg.Any<Hash256>(), Arg.Any<string[]>(), Arg.Any<bool>())
            .Returns(ResultWrapper<ParityTxTraceFromReplay?>.Success(result));
        using JsonRpcResponse response = TestRequestWithPool(pool, "trace_replayTransaction", TestItem.KeccakA.ToString(), new[] { "trace" });
        Pipe pipe = new();
        try
        {
            if (deferred)
            {
                await JsonRpcResponseWriter.WriteAsync(pipe.Writer, response, EthereumJsonSerializer.JsonOptions, CancellationToken.None);
                await pipe.Writer.CompleteAsync();
                ReadResult read = await pipe.Reader.ReadAsync();
                using JsonDocument document = JsonDocument.Parse(read.Buffer.ToArray());
                pipe.Reader.AdvanceTo(read.Buffer.End);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(response.Streaming, Is.Not.Null);
                    Assert.That(result.Writer, Is.Not.SameAs(pipe.Writer), "deferred execution is staged for recovery");
                    Assert.That(document.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InternalError));
                }
            }
            else
            {
                Exception? thrown = await Assert.CatchAsync(async () =>
                    await JsonRpcResponseWriter.WriteAsync(pipe.Writer, response, EthereumJsonSerializer.JsonOptions, CancellationToken.None));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(response.Streaming, Is.Null, "an already computed result must not pay for deferred recovery");
                    Assert.That(result.Writer, Is.SameAs(pipe.Writer), "an already computed result must be written directly");
                    Assert.That(thrown, Is.SameAs(failure));
                }
            }
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    /// <summary>An already computed result, like an Engine API direct response, whose serialization fails.</summary>
    private class FailingReplayResult(Exception failure) : ParityTxTraceFromReplay, IStreamableResult
    {
        public PipeWriter? Writer { get; private set; }

        public ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken)
        {
            Writer = writer;
            writer.Write("{"u8);
            throw failure;
        }
    }

    private sealed class DeferredFailingReplayResult(Exception failure) : FailingReplayResult(failure), IDeferredExecutionResult;

    private static IEnumerable<TestCaseData> JsonFailuresWithMappedCause()
    {
        yield return new TestCaseData(new ModuleRentalTimeoutException("rental"), ErrorCodes.ModuleTimeout).SetName("Module rental timeout");
        yield return new TestCaseData(new OperationCanceledException("timeout"), ErrorCodes.Timeout).SetName("Timeout");
    }

    /// <summary>Only the invalid-params reading of <see cref="JsonException"/> is invocation-specific; a cause the mapping recognizes still applies.</summary>
    [TestCaseSource(nameof(JsonFailuresWithMappedCause))]
    public async Task Streamed_json_failure_maps_its_recognized_cause(Exception cause, int expectedCode)
    {
        IRpcModulePool<ITraceRpcModule> pool = Substitute.For<IRpcModulePool<ITraceRpcModule>>();
        ITraceRpcModule rpcModule = Substitute.For<ITraceRpcModule>();
        pool.GetModule(false, Arg.Any<CancellationToken>()).Returns(rpcModule);
        using CancellationTokenSource timeout = new();
        rpcModule.trace_replayTransaction(Arg.Any<Hash256>(), Arg.Any<string[]>(), Arg.Any<bool>())
            .Returns(ResultWrapper<ParityTxTraceFromReplay?>.Success(new ParityTxTraceFromReplayStreamingResult(
                (_, _, _) => throw new JsonException("Cannot serialize trace", cause), timeout, LimboLogs.Instance.GetClassLogger<JsonRpcServiceTests>())));
        using JsonRpcResponse response = TestRequestWithPool(pool, "trace_replayTransaction", TestItem.KeccakA.ToString(), new[] { "trace" });
        using MemoryStream stream = new();
        PipeWriter writer = PipeWriter.Create(stream);
        await JsonRpcResponseWriter.WriteAsync(writer, response, EthereumJsonSerializer.JsonOptions, CancellationToken.None);
        await writer.CompleteAsync();
        using JsonDocument document = JsonDocument.Parse(stream.ToArray());
        Assert.That(document.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(expectedCode));
    }

    [Test]
    public async Task Streamed_replay_errors_use_invocation_mapping_before_commit(
        [ValueSource(nameof(ReplayFailures))] (Exception Exception, int Code, bool CancelTimeout) failure,
        [Values] bool blockReplay,
        [Values(0, 1, 2)] int commitMode)
    {
        IRpcModulePool<ITraceRpcModule> pool = Substitute.For<IRpcModulePool<ITraceRpcModule>>();
        ITraceRpcModule rpcModule = Substitute.For<ITraceRpcModule>();
        pool.GetModule(false, Arg.Any<CancellationToken>()).Returns(rpcModule);
        string method = blockReplay ? "trace_replayBlockTransactions" : "trace_replayTransaction";
        object[] parameters = [blockReplay ? "latest" : TestItem.KeccakA.ToString(), new[] { "trace" }];
        rpcModule.trace_replayTransaction(Arg.Any<Hash256>(), Arg.Any<string[]>(), Arg.Any<bool>()).Throws(failure.Exception);
        rpcModule.trace_replayBlockTransactions(Arg.Any<BlockParameter>(), Arg.Any<string[]>()).Throws(failure.Exception);
        using JsonRpcErrorResponse expected = AssertJsonRpcError(TestRequestWithPool(pool, method, parameters), failure.Code);
        string expectedEnvelope = RpcTest.SerializeResponse(expected);
        pool.ClearReceivedCalls();

        using CancellationTokenSource timeout = new();
        if (blockReplay)
        {
            rpcModule.Configure().trace_replayBlockTransactions(Arg.Any<BlockParameter>(), Arg.Any<string[]>())
                .Returns(ResultWrapper<IEnumerable<ParityTxTraceFromReplay>>.Success(
                    new ParityTxTraceStreamingResult<ParityTxTraceFromReplay>(EmitThenThrow, timeout, LimboLogs.Instance.GetClassLogger<JsonRpcServiceTests>())));
        }
        else
        {
            rpcModule.Configure().trace_replayTransaction(Arg.Any<Hash256>(), Arg.Any<string[]>(), Arg.Any<bool>())
                .Returns(ResultWrapper<ParityTxTraceFromReplay?>.Success(
                    new ParityTxTraceFromReplayStreamingResult(EmitThenThrow, timeout, LimboLogs.Instance.GetClassLogger<JsonRpcServiceTests>())));
        }
        using JsonRpcResponse response = TestRequestWithPool(pool, method, parameters);
        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 0));
        try
        {
            if (commitMode == 2)
            {
                Exception? thrown = await Assert.CatchAsync(async () =>
                    await JsonRpcResponseWriter.WriteAsync(pipe.Writer, response, EthereumJsonSerializer.JsonOptions, CancellationToken.None));
                Assert.That(thrown, Is.SameAs(failure.Exception));
            }
            else
            {
                await JsonRpcResponseWriter.WriteAsync(pipe.Writer, response, EthereumJsonSerializer.JsonOptions, CancellationToken.None);
            }
            await pipe.Writer.CompleteAsync();
            ReadResult read = await pipe.Reader.ReadAsync();
            string envelope = Encoding.UTF8.GetString(read.Buffer.ToArray());
            if (commitMode == 2)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(envelope, Does.StartWith("{\"jsonrpc\":\"2.0\",\"result\":"));
                    Assert.That(envelope, Does.Not.Contain("\"error\""));
                }
            }
            else
            {
                Assert.That(envelope, Is.EqualTo(expectedEnvelope));
            }
            pool.DidNotReceive().ReturnModule(rpcModule);
            response.Dispose();
            pool.Received(1).ReturnModule(rpcModule);
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }

        void EmitThenThrow(Utf8JsonWriter writer, PipeWriter? pipeWriter, CancellationToken ct)
        {
            writer.WriteStartObject();
            if (commitMode == 2) writer.WriteString("padding", new string('x', 20_000));
            writer.WriteEndObject();
            writer.Flush();
            if (commitMode == 1) Assert.That(pipeWriter!.FlushAsync(ct).IsCompletedSuccessfully, Is.True);
            if (failure.CancelTimeout) timeout.Cancel();
            throw failure.Exception;
        }
    }

    [Test]
    public void Success_response_dispose_disposes_disposable_result()
    {
        DisposableProbe disposable = new();
        JsonRpcSuccessResponse response = new() { Result = disposable };

        response.Dispose();

        Assert.That(disposable.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public void Success_response_dispose_runs_registered_disposable_action_without_disposable_result()
    {
        int disposeCount = 0;
        JsonRpcSuccessResponse response = new(() => disposeCount++) { Result = "0x1" };

        response.Dispose();

        Assert.That(disposeCount, Is.EqualTo(1));
    }

    [Test]
    public void Result_wrapper_shared_across_concurrent_responses_keeps_ids_and_disposal_per_response()
    {
        const int count = 64;
        ResultWrapper<ulong> shared = ResultWrapper<ulong>.Success(1ul);
        int[] disposeCounts = new int[count];
        JsonRpcResponse[] responses = new JsonRpcResponse[count];

        Parallel.For(0, count, i => responses[i] = shared.WithResponseContext(i, () => Interlocked.Increment(ref disposeCounts[i])));
        foreach (JsonRpcResponse response in responses) response.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(responses.Count(r => ReferenceEquals(r, shared)), Is.EqualTo(1));
            Assert.That(responses.Distinct().Count(), Is.EqualTo(count));
            Assert.That(responses.Select(static r => r.Id), Is.EqualTo(Enumerable.Range(0, count).Select(static i => (JsonRpcId)i)));
            Assert.That(disposeCounts, Is.All.EqualTo(1));
        }
    }

    [Test]
    public void Result_wrapper_returned_by_several_requests_returns_module_once_per_request()
    {
        IRpcModulePool<IEthRpcModule> pool = Substitute.For<IRpcModulePool<IEthRpcModule>>();
        IEthRpcModule rpcModule = Substitute.For<IEthRpcModule>();
        pool.GetModule(false, Arg.Any<CancellationToken>()).Returns(rpcModule);
        ResultWrapper<IEnumerable<FilterLog>> shared = ResultWrapper<IEnumerable<FilterLog>>.Success([]);
        rpcModule.eth_getLogs(Arg.Any<Filter>()).Returns(shared);

        JsonRpcResponse first = TestRequestWithPool(pool, "eth_getLogs", "{}");
        JsonRpcResponse second = TestRequestWithPool(pool, "eth_getLogs", "{}");

        first.Dispose();
        pool.Received(1).ReturnModule(rpcModule);
        second.Dispose();
        pool.Received(2).ReturnModule(rpcModule);
    }

    [Test]
    public void GetNewFilterTest()
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_newFilter(Arg.Any<Filter>()).ReturnsForAnyArgs(static x => ResultWrapper<UInt256?>.Success(1));

        var parameters = new
        {
            fromBlock = "0x1",
            toBlock = "latest",
            address = "0x1f88f1f195afa192cfee860698584c030f4c9db2",
            topics = new List<object>
            {
                "0x000000000000000000000000a94f5374fce5edbc8e2a8697c15331677e6ebf0b", null!,
                new[]
                {
                    "0x000000000000000000000000a94f5374fce5edbc8e2a8697c15331677e6ebf0b",
                    "0x0000000000000000000000000aff3454fce5edbc8cca8697c15331677e6ebccc"
                }
            }
        };

        UInt256? result = RpcTest.AssertSuccess<UInt256?>(TestRequest(ethRpcModule, "eth_newFilter", JsonSerializer.Serialize(parameters)));
        Assert.That(result, Is.EqualTo(UInt256.One));
    }

    [TestCaseSource(nameof(EthCallNullableTrailingArgumentCases))]
    public void Eth_call_is_working_with_nullable_last_argument(object?[] parameters)
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        HexBytes expected = ToHexBytes("0x");
        ethRpcModule.eth_call(Arg.Any<SignableTransactionForRpc>(), Arg.Any<BlockParameter?>()).ReturnsForAnyArgs(_ => ResultWrapper<HexBytes>.Success(expected));

        HexBytes result = RpcTest.AssertSuccess<HexBytes>(TestRequest(ethRpcModule, "eth_call", parameters));
        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void Raw_utf8_params_keep_explicit_nullable_trailing_defaults()
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule
            .eth_call(
                Arg.Any<SignableTransactionForRpc>(),
                Arg.Any<BlockParameter?>(),
                Arg.Any<Dictionary<Address, AccountOverride>?>(),
                Arg.Any<BlockOverride?>())
            .ReturnsForAnyArgs(static _ => ResultWrapper<HexBytes>.Success(default));

        string transaction = new EthereumJsonSerializer().Serialize(new LegacyTransactionForRpc());
        HexBytes result = RpcTest.AssertSuccess<HexBytes>(TestRawRequest(ethRpcModule, "eth_call", $"[{transaction},null]"));

        Assert.That(result, Is.EqualTo(default(HexBytes)));
    }

    [Test]
    public void Raw_utf8_params_read_null_input_as_omitted()
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule
            .eth_call(
                Arg.Any<SignableTransactionForRpc>(),
                Arg.Any<BlockParameter?>(),
                Arg.Any<Dictionary<Address, AccountOverride>?>(),
                Arg.Any<BlockOverride?>())
            .ReturnsForAnyArgs(static _ => ResultWrapper<HexBytes>.Success(default));

        RpcTest.AssertSuccess(TestRawRequest(ethRpcModule, "eth_call", """[{"data":"0x602a","input":null},"latest"]"""));

        ethRpcModule.Received(1).eth_call(
            Arg.Is<SignableTransactionForRpc>(static tx => tx is LegacyTransactionForRpc && ((LegacyTransactionForRpc)tx).Input!.SequenceEqual(new byte[] { 0x60, 0x2a })),
            Arg.Any<BlockParameter?>(),
            Arg.Any<Dictionary<Address, AccountOverride>?>(),
            Arg.Any<BlockOverride?>(),
            Arg.Any<CancellationToken>());
    }

    [TestCase("", null)]
    [TestCase(",\"after\":null", null)]
    [TestCase(",\"after\":1", 1UL)]
    [TestCase(",\"after\":\"0x1\"", 1UL)]
    [TestCase(",\"after\":\"0xffffffff\"", 0xffffffffUL)]
    public void Raw_utf8_params_read_trace_filter_after(string after, ulong? expected)
    {
        ITraceRpcModule traceRpcModule = Substitute.For<ITraceRpcModule>();
        traceRpcModule.trace_filter(Arg.Any<TraceFilterForRpc>()).Returns(ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Success([]));

        RpcTest.AssertSuccess(TestRawRequest(traceRpcModule, nameof(ITraceRpcModule.trace_filter), $"[{{\"fromBlock\":\"latest\"{after}}}]"));

        traceRpcModule.Received(1).trace_filter(Arg.Is<TraceFilterForRpc>(filter => filter.After == expected));
    }

    [Test]
    public void Raw_utf8_params_reject_invalid_trace_filter_after_or_count(
        [Values("after", "count")] string member,
        [Values("true", "[]", "\"0xg\"", "-1", "\"-1\"", "18446744073709551616")] string value)
    {
        ITraceRpcModule traceRpcModule = Substitute.For<ITraceRpcModule>();

        AssertJsonRpcError(TestRawRequest(traceRpcModule, nameof(ITraceRpcModule.trace_filter), $"[{{\"fromBlock\":\"latest\",\"{member}\":{value}}}]"), ErrorCodes.InvalidParams);

        traceRpcModule.DidNotReceive().trace_filter(Arg.Any<TraceFilterForRpc>());
    }

    [Test]
    public void Trace_filter_rejects_unknown_member_in_utf8_params(
        [Values("\"unknownDiagnosticFlag\":true", "\"limit\":1", "\"fromAddresses\":null")] string member)
    {
        ITraceRpcModule traceRpcModule = Substitute.For<ITraceRpcModule>();

        AssertJsonRpcError(TestRawRequest(traceRpcModule, nameof(ITraceRpcModule.trace_filter), $"[{{\"fromBlock\":\"latest\",{member}}}]"), ErrorCodes.InvalidParams);

        traceRpcModule.DidNotReceive().trace_filter(Arg.Any<TraceFilterForRpc>());
    }

    [Test]
    public void Trace_filter_reads_numbers_and_tags_as_bounds_in_utf8_params(
        [Values("fromBlock", "toBlock")] string bound,
        [Values("\"0x1\"", "{\"blockNumber\":\"0x1\"}", "\"earliest\"", "\"latest\"", "\"safe\"", "\"finalized\"", "\"pending\"")] string value)
    {
        ITraceRpcModule traceRpcModule = Substitute.For<ITraceRpcModule>();
        traceRpcModule.trace_filter(Arg.Any<TraceFilterForRpc>()).Returns(ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Success([]));

        RpcTest.AssertSuccess(TestRawRequest(traceRpcModule, nameof(ITraceRpcModule.trace_filter), $"[{{\"{bound}\":{value}}}]"));

        traceRpcModule.Received(1).trace_filter(Arg.Is<TraceFilterForRpc>(filter =>
            (bound == "fromBlock" ? filter.FromBlock : filter.ToBlock)!.Type != BlockParameterType.BlockHash));
    }

    [Test]
    public void Trace_filter_rejects_block_hash_bounds_in_utf8_params(
        [Values("fromBlock", "toBlock")] string bound,
        [Values("\"hash\"", "{\"blockHash\":\"hash\"}", "{\"blockHash\":\"hash\",\"requireCanonical\":true}")] string value)
    {
        ITraceRpcModule traceRpcModule = Substitute.For<ITraceRpcModule>();

        AssertJsonRpcError(TestRawRequest(traceRpcModule, nameof(ITraceRpcModule.trace_filter),
            $"[{{\"{bound}\":{value.Replace("hash", TestItem.KeccakA.ToString())}}}]"), ErrorCodes.InvalidParams);

        traceRpcModule.DidNotReceive().trace_filter(Arg.Any<TraceFilterForRpc>());
    }

    [Test]
    public void Trace_filter_reads_block_hash_with_null_bounds_in_utf8_params(
        [Values("", ",\"fromBlock\":null", ",\"fromBlock\":null,\"toBlock\":null")] string nullBounds)
    {
        ITraceRpcModule traceRpcModule = Substitute.For<ITraceRpcModule>();
        traceRpcModule.trace_filter(Arg.Any<TraceFilterForRpc>()).Returns(ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Success([]));

        RpcTest.AssertSuccess(TestRawRequest(traceRpcModule, nameof(ITraceRpcModule.trace_filter), $"[{{\"blockHash\":\"{TestItem.KeccakA}\"{nullBounds}}}]"));

        traceRpcModule.Received(1).trace_filter(Arg.Is<TraceFilterForRpc>(static filter =>
            filter.BlockHash == TestItem.KeccakA && filter.FromBlock == null && filter.ToBlock == null));
    }

    [Test]
    public void Trace_filter_rejects_block_hash_with_a_bound_or_malformed_in_utf8_params(
        [Values("\"blockHash\":\"hash\",\"fromBlock\":\"0x1\"", "\"blockHash\":\"hash\",\"toBlock\":\"latest\"",
            "\"toBlock\":{\"blockNumber\":\"0x1\"},\"blockHash\":\"hash\"", "\"blockHash\":\"\"", "\"blockHash\":\"0x1234\"", "\"blockHash\":\"latest\"",
            "\"blockHash\":{\"blockHash\":\"hash\"}")] string members)
    {
        ITraceRpcModule traceRpcModule = Substitute.For<ITraceRpcModule>();

        AssertJsonRpcError(TestRawRequest(traceRpcModule, nameof(ITraceRpcModule.trace_filter),
            $"[{{{members.Replace("hash\"", $"{TestItem.KeccakA}\"")}}}]"), ErrorCodes.InvalidParams);

        traceRpcModule.DidNotReceive().trace_filter(Arg.Any<TraceFilterForRpc>());
    }

    [Test]
    public void Trace_filter_reads_every_known_member_in_utf8_params()
    {
        ITraceRpcModule traceRpcModule = Substitute.For<ITraceRpcModule>();
        traceRpcModule.trace_filter(Arg.Any<TraceFilterForRpc>()).Returns(ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Success([]));

        RpcTest.AssertSuccess(TestRawRequest(traceRpcModule, nameof(ITraceRpcModule.trace_filter),
            $"[{{\"fromBlock\":\"0x1\",\"toBlock\":\"latest\",\"fromAddress\":[\"{TestItem.AddressA}\"],\"toAddress\":[],\"mode\":\"union\",\"after\":1,\"count\":\"0xffffffff\"}}]"));

        traceRpcModule.Received(1).trace_filter(Arg.Is<TraceFilterForRpc>(static filter =>
            filter.FromBlock!.BlockNumber == 1 && filter.ToBlock!.Type == BlockParameterType.Latest
            && filter.FromAddress!.Single() == TestItem.AddressA && filter.ToAddress!.Length == 0
            && filter.Mode == TraceFilterMode.Union && filter.After == 1 && filter.Count == 0xffffffff));
    }

    [Test]
    public void Missing_marker_on_an_optional_argument_binds_its_default([Values(false, true)] bool rawUtf8)
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        ethRpcModule
            .eth_getBlockByNumber(Arg.Any<BlockParameter>(), Arg.Any<bool>())
            .ReturnsForAnyArgs(_ => ResultWrapper<BlockForRpc>.Success(new BlockForRpc(Build.A.Block.WithNumber(2).TestObject, true, specProvider)));

        RpcTest.AssertSuccess<BlockForRpc>(rawUtf8
            ? TestRawRequest(ethRpcModule, "eth_getBlockByNumber", """["0x1b4",""]""")
            : TestRequest(ethRpcModule, "eth_getBlockByNumber", "0x1b4", ""));

        ethRpcModule.Received().eth_getBlockByNumber(Arg.Any<BlockParameter>(), false);
    }

    [Test]
    public void Eth_getTransactionReceipt_properly_fails_given_wrong_parameters()
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();

        AssertJsonRpcError(TestRequest(ethRpcModule, "eth_getTransactionReceipt", """["0x80757153e93d1b475e203406727b62a501187f63e23b8fa999279e219ee3be71"]"""), ErrorCodes.InvalidParams);
    }

    [TestCase("eth_getBlockByNumber", new object?[] { }, "missing value for required argument 0", TestName = "FirstArgOmitted")]
    [TestCase("eth_feeHistory", new object?[] { "0x1", "latest" }, "missing value for required argument 2", TestName = "LaterArgOmitted")]
    [TestCase("eth_getBlockByNumber", new object?[] { "", false }, "missing value for required argument 0", TestName = "FirstArgMarkedMissingBeforeAnother")]
    [TestCase("eth_getProof", new object?[] { "0x7F0d15C7FAae65896648C8273B6d7E43f58Fa842", "", "latest" }, "missing value for required argument 1", TestName = "LaterArgMarkedMissingBeforeAnother")]
    [TestCase("eth_feeHistory", new object?[] { "", "latest" }, "missing value for required argument 0", TestName = "MarkedMissingArgIsNamedAheadOfOmittedTrailingOnes")]
    [TestCase("eth_getBlockByNumber", new object?[] { "", false, "" }, "too many arguments, want at most 2", TestName = "ExtraArgumentWinsOverAMarkedMissingOne")]
    [TestCase("eth_getBlockByNumber", new object?[] { "0x1", false, "" }, "too many arguments, want at most 2", TestName = "ExtraTrailingMarkerIsAnExtraArgument")]
    [TestCase("eth_blockNumber", new object?[] { "0x1" }, "too many arguments, want at most 0", TestName = "ArgumentToAMethodThatTakesNone")]
    public void MissingRequiredArgument_ReturnsGethStyleError(string method, object?[] parameters, string expectedMessage)
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        AssertInvalidParamsWithoutData(TestRequest(ethRpcModule, method, parameters), expectedMessage);
    }

    [TestCase("eth_getBlockByNumber", new object?[] { "", false }, "missing value for required argument 0", TestName = "EmptyStringNonTrailing")]
    [TestCase("eth_getBlockByNumber", new object?[] { null, false }, "missing value for required argument 0", TestName = "NullNonTrailing")]
    public void MissingRequiredArgument_NonTrailingMarker_ReturnsInvalidParams(string method, object?[] parameters, string expectedMessage)
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        AssertInvalidParamsWithoutData(TestRequest(ethRpcModule, method, parameters), expectedMessage);
        ethRpcModule.DidNotReceive().eth_getBlockByNumber(Arg.Any<BlockParameter>(), Arg.Any<bool>());
    }

    // Real requests carry UTF-8 params, so the trace_filter mode converter is also checked on that path.
    [TestCase("\"garbage\"")]
    [TestCase("\"Union\"")]
    public void Trace_filter_rejects_unknown_mode_in_utf8_params(string mode)
    {
        ITraceRpcModule traceRpcModule = Substitute.For<ITraceRpcModule>();

        JsonRpcResponse response = TestRawRequest(traceRpcModule, nameof(ITraceRpcModule.trace_filter), $"[{{\"fromBlock\":\"latest\",\"mode\":{mode}}}]");

        AssertInvalidParamsWithoutData(response, "invalid argument 0: invalid trace filter mode, expected \"intersection\" or \"union\"");
        traceRpcModule.DidNotReceive().trace_filter(Arg.Any<TraceFilterForRpc>());
    }

    // An explicit null mode is the same as omitting it.
    [TestCase("", TraceFilterMode.Intersection)]
    [TestCase(",\"mode\":null", TraceFilterMode.Intersection)]
    [TestCase(",\"mode\":\"union\"", TraceFilterMode.Union)]
    public void Trace_filter_reads_mode_in_utf8_params(string mode, TraceFilterMode expected)
    {
        ITraceRpcModule traceRpcModule = Substitute.For<ITraceRpcModule>();
        traceRpcModule.trace_filter(Arg.Any<TraceFilterForRpc>()).Returns(ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Success([]));

        using JsonRpcResponse response = TestRawRequest(traceRpcModule, nameof(ITraceRpcModule.trace_filter), $"[{{\"fromBlock\":\"latest\"{mode}}}]");

        RpcTest.AssertSuccess(response);

        traceRpcModule.Received(1).trace_filter(Arg.Is<TraceFilterForRpc>(filter => filter.Mode == expected));
    }

    // #13156: a parameter the caller got wrong is answered with -32602; it must not also cost the operator a WARN line
    // (with a stack trace) per request. The detail stays available at Debug.
    [Test]
    public void Invalid_params_are_not_logged_at_warn()
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        const string rawParameters = """["0x1234","latest"]""";

        TestLogger warnLogger = new() { IsInfo = false, IsDebug = false, IsTrace = false };
        _logManager = new OneLoggerLogManager(new(warnLogger));
        AssertJsonRpcError(TestRawRequest(ethRpcModule, nameof(IEthRpcModule.eth_getBalance), rawParameters), ErrorCodes.InvalidParams);

        TestLogger debugLogger = new();
        _logManager = new OneLoggerLogManager(new(debugLogger));
        AssertJsonRpcError(TestRawRequest(ethRpcModule, nameof(IEthRpcModule.eth_getBalance), rawParameters), ErrorCodes.InvalidParams);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warnLogger.LogList, Is.Empty, $"WARN/ERROR lines: {string.Join(" | ", warnLogger.LogList)}");
            Assert.That(debugLogger.LogList.Where(l => l.Contains("Incorrect JSON RPC parameters when calling eth_getBalance")), Is.Not.Empty);
            ethRpcModule.DidNotReceive().eth_getBalance(Arg.Any<Address>(), Arg.Any<BlockParameter?>());
        }
    }

    [Test]
    public async Task Validation_error_log_omits_request_parameters()
    {
        const string secret = "validation-secret-5349";
        TestLogger logger = new();
        IRpcModuleProvider provider = Substitute.For<IRpcModuleProvider>();
        provider.Check(Arg.Any<string>(), Arg.Any<JsonRpcContext>(), out Arg.Any<string?>(), out Arg.Any<RpcModuleProvider.ResolvedMethodInfo?>())
            .Returns(ModuleResolution.Unknown);
        JsonRpcService service = new(provider, new OneLoggerLogManager(new(logger)), new JsonRpcConfig(), _gcKeeper);
        using JsonDocument parameters = JsonDocument.Parse($"[\"{secret}\"]");
        JsonRpcRequest request = new() { Id = 67, Method = "unknown\tmethod", Params = parameters.RootElement };

        using JsonRpcResponse response = await service.SendRequestAsync(request, _context);

        string log = logger.LogList.Single(line => line.Contains("Validation error when handling request"));
        string errorLog = logger.LogList.Single(line => line.StartsWith("Sending error response", StringComparison.Ordinal));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(log, Does.Contain(@"unknown\tmethod").And.Contain("67"));
            Assert.That(errorLog, Does.Contain(@"unknown\tmethod").And.Contain("67"));
            Assert.That(log, Does.Not.Contain(secret));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Parameter_binding_logs_omit_request_values(bool useUtf8)
    {
        const string secret = "binding-secret-5349";
        IEthRpcModule module = Substitute.For<IEthRpcModule>();
        TestLogger logger = new();
        _logManager = new OneLoggerLogManager(new(logger));

        using JsonRpcResponse response = useUtf8
            ? TestRawRequest(module, nameof(IEthRpcModule.eth_getBalance), $"[\"{secret}\",\"latest\"]")
            : TestRequest(module, nameof(IEthRpcModule.eth_getBalance), secret, "latest");

        AssertJsonRpcError(response, ErrorCodes.InvalidParams);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.LogList.Any(line => line.Contains("Incorrect JSON RPC parameters when calling eth_getBalance")), Is.True);
            Assert.That(logger.LogList, Does.Contain("Executing JSON RPC call eth_getBalance (params omitted)"));
            Assert.That(logger.LogList, Has.None.Contains(secret));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Invocation_error_log_omits_request_parameters(bool maskSensitiveData)
    {
        bool previous = SensitiveLogMasking.Enabled;
        SensitiveLogMasking.Enabled = maskSensitiveData;
        try
        {
            const string secret = "invocation-secret-5349";
            IMetadataTestRpcModule module = Substitute.For<IMetadataTestRpcModule>();
            module.test_string(Arg.Any<string>()).Throws(new InvalidOperationException($"failure {secret}"));
            TestLogger logger = new();
            _logManager = new OneLoggerLogManager(new(logger));

            using JsonRpcResponse response = TestRequest(module, "test_string", secret);

            AssertJsonRpcError(response, ErrorCodes.InternalError);
            string log = logger.LogList.Single(line => line.Contains("Error during method execution, request"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(log, Does.Contain("test_string").And.Contain("67").And.Contain(nameof(InvalidOperationException)));
                Assert.That(log.Contains(Environment.NewLine), Is.EqualTo(!maskSensitiveData));
                AssertOnlyInternalErrorCauseCarries(logger, secret, maskSensitiveData);
            }
        }
        finally
        {
            SensitiveLogMasking.Enabled = previous;
        }
    }

    [Test]
    public void Module_rental_error_log_omits_exception_message()
    {
        const string secret = "rental-secret-5349";
        IRpcModulePool<IMetadataTestRpcModule> pool = Substitute.For<IRpcModulePool<IMetadataTestRpcModule>>();
        pool.GetModule(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<IMetadataTestRpcModule>(new InvalidOperationException($"failure {secret}")));
        TestLogger logger = new();
        _logManager = new OneLoggerLogManager(new(logger));

        using JsonRpcResponse response = TestRequestWithPool(pool, "test_string", secret);

        AssertJsonRpcError(response, ErrorCodes.InternalError);
        string log = logger.LogList.Single(line => line.Contains("Error during method execution, request"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(log, Does.Contain("test_string").And.Contain(nameof(InvalidOperationException)));
            AssertOnlyInternalErrorCauseCarries(logger, secret, maskSensitiveData: false);
        }
    }

    // The counterpart to the test above: the catch around parameter binding is broad, so it also swallows faults
    // the params cannot cause. Those are a condition of the node and must stay visible - at this site, and at the
    // processor, which would otherwise demote every -32602 from an unauthenticated caller to Debug.
    [Test]
    public void Node_faults_during_binding_stay_visible_and_omit_the_params()
    {
        IMetadataTestRpcModule module = Substitute.For<IMetadataTestRpcModule>();
        const string rawParameters = """[{"secret":"0x1234"}]""";

        TestLogger logger = new() { IsInfo = false, IsDebug = false, IsTrace = false };
        _logManager = new OneLoggerLogManager(new(logger));
        using JsonRpcErrorResponse response = AssertJsonRpcError(
            TestRawRequest(module, "test_node_fault", rawParameters),
            ErrorCodes.InvalidParams);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Error!.OperatorActionable, Is.True, "the processor must not demote a node fault");
            Assert.That(logger.LogList.Where(static l => l.Contains("Failed to bind JSON RPC parameters for test_node_fault")), Is.Not.Empty);
            Assert.That(logger.LogList.Where(static l => l.Contains("secret")), Is.Empty, "the params must not be formatted on a fault that may be an exhausted heap");
            module.DidNotReceive().test_node_fault(Arg.Any<NodeFaultPayload>());
        }
    }

    private const string InternalErrorCause = "Internal error cause";

    // The secret sits in the exception message as well as in the params. The params never reach the log; the
    // message reaches only the Debug cause line, and only while masking is off.
    private static void AssertOnlyInternalErrorCauseCarries(TestLogger logger, string secret, bool maskSensitiveData)
    {
        string[] withSecret = [.. logger.LogList.Where(line => line.Contains(secret))];
        if (maskSensitiveData)
        {
            Assert.That(withSecret, Is.Empty);
            return;
        }

        Assert.That(withSecret, Has.Length.EqualTo(1));
        Assert.That(withSecret[0], Does.StartWith($"{InternalErrorCause}, request: Id:67, test_string(params omitted), exception chain: "));
    }

    // Calls test_string, which fails with the given exception: thrown by the handler or, with rentalFailure, by module rental.
    private JsonRpcResponse TestFailingRequest(Exception failure, bool rentalFailure)
    {
        if (rentalFailure)
        {
            IRpcModulePool<IMetadataTestRpcModule> pool = Substitute.For<IRpcModulePool<IMetadataTestRpcModule>>();
            pool.GetModule(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<IMetadataTestRpcModule>(failure));
            return TestRequestWithPool(pool, "test_string", "x");
        }

        IMetadataTestRpcModule module = Substitute.For<IMetadataTestRpcModule>();
        module.test_string(Arg.Any<string>()).Throws(failure);
        return TestRequest(module, "test_string", "x");
    }

    // Responses carry no error data, and the Error line keeps only the type and the stack, so this Debug line is the
    // only record of what an internal error was. Masking replaces the chain as a whole.
    [Test]
    public void Internal_error_cause_is_logged_at_debug_only([Values] bool maskSensitiveData, [Values] bool rentalFailure)
    {
        const string outer = "outer-cause-71203";
        const string inner = "inner-cause-38511";
        bool previous = SensitiveLogMasking.Enabled;
        SensitiveLogMasking.Enabled = maskSensitiveData;
        try
        {
            Exception failure = new InvalidOperationException(outer, new IOException(inner));
            TestLogger infoLogger = new() { IsDebug = false, IsTrace = false };
            TestLogger debugLogger = new() { IsTrace = false };
            TestLogger traceLogger = new();
            foreach (TestLogger logger in new[] { infoLogger, debugLogger, traceLogger })
            {
                _logManager = new OneLoggerLogManager(new(logger));
                using JsonRpcResponse response = TestFailingRequest(failure, rentalFailure);
                Assert.That(AssertJsonRpcError(response, ErrorCodes.InternalError, "Internal error").Error!.Data, Is.Null);
            }

            string expectedChain = maskSensitiveData
                ? "[redacted]"
                : $"{typeof(InvalidOperationException)}: {outer} ---> {typeof(IOException)}: {inner}";
            string[] expected = [$"{InternalErrorCause}, request: Id:67, test_string(params omitted), exception chain: {expectedChain}"];
            using (Assert.EnterMultipleScope())
            {
                // With masking off the cause line must also be the only line with either message.
                Assert.That(infoLogger.LogList.Where(CauseOrMessage), Is.Empty);
                Assert.That(debugLogger.LogList.Where(CauseOrMessage), Is.EqualTo(expected));
                Assert.That(traceLogger.LogList.Where(CauseOrMessage), Is.EqualTo(expected));
            }
        }
        finally
        {
            SensitiveLogMasking.Enabled = previous;
        }

        static bool CauseOrMessage(string line) =>
            line.StartsWith(InternalErrorCause, StringComparison.Ordinal) || line.Contains(outer) || line.Contains(inner);
    }

    [Test]
    public void Internal_error_cause_chain_is_bounded()
    {
        Exception failure = new IOException("cause-9");
        for (int depth = 8; depth >= 0; depth--) failure = new InvalidOperationException($"cause-{depth}", failure);
        TestLogger logger = new();
        _logManager = new OneLoggerLogManager(new(logger));

        using JsonRpcResponse response = TestFailingRequest(failure, rentalFailure: false);

        AssertJsonRpcError(response, ErrorCodes.InternalError, "Internal error");
        string line = logger.LogList.Single(static line => line.StartsWith(InternalErrorCause, StringComparison.Ordinal));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(line, Does.Contain("cause-0").And.Contain("cause-7"));
            Assert.That(line, Does.Not.Contain("cause-8").And.Not.Contain("cause-9"));
            Assert.That(line, Does.EndWith("cause-7 ---> ..."));
        }
    }

    // Shedding before invocation and the ArgumentException -32602 arm get no cause line.
    [TestCase("argument", false, ErrorCodes.InvalidParams)]
    [TestCase("limit", true, ErrorCodes.LimitExceeded)]
    [TestCase("rentalTimeout", true, ErrorCodes.ModuleTimeout)]
    public void Internal_error_cause_is_not_logged_for_other_arms(string kind, bool rentalFailure, int expectedCode)
    {
        Exception failure = kind switch
        {
            "limit" => new LimitExceededException("limit-cause-1"),
            "rentalTimeout" => new ModuleRentalTimeoutException("timeout-cause-1"),
            _ => new ArgumentException("argument-cause-1")
        };
        TestLogger logger = new();
        _logManager = new OneLoggerLogManager(new(logger));

        using JsonRpcResponse response = TestFailingRequest(failure, rentalFailure);

        AssertJsonRpcError(response, expectedCode);
        Assert.That(logger.LogList, Has.None.StartsWith(InternalErrorCause));
    }

    [TestCaseSource(nameof(InvalidRawUtf8ParamCases))]
    public void Raw_utf8_params_invalid_arguments_return_invalid_params_before_invocation(
        string method,
        string rawParameters,
        string expectedMessage,
        Action<IEthRpcModule> assertNotInvoked)
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        AssertInvalidParamsWithoutData(TestRawRequest(ethRpcModule, method, rawParameters), expectedMessage);
        assertNotInvoked(ethRpcModule);
    }

    [TestCaseSource(nameof(MalformedArgumentCases))]
    public void Malformed_argument_returns_reason_with_argument_position(string method, string rawParameters, string expectedMessage)
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        using JsonDocument parameters = JsonDocument.Parse(rawParameters);
        JsonRpcRequest elementRequest = new() { JsonRpc = "2.0", Method = method, Params = parameters.RootElement, Id = 67 };

        using JsonRpcResponse rawResponse = TestRawRequest(ethRpcModule, method, rawParameters);
        using JsonRpcResponse elementResponse = SendRequestWithPool(new SingletonModulePool<IEthRpcModule>(new SingletonFactory<IEthRpcModule>(ethRpcModule), true), elementRequest);

        AssertInvalidParamsWithoutData(rawResponse, expectedMessage);
        AssertInvalidParamsWithoutData(elementResponse, expectedMessage);
        Assert.That(ethRpcModule.ReceivedCalls(), Is.Empty);
    }

    [Test]
    public void IncorrectMethodNameTest() =>
        AssertJsonRpcError(TestRequest(Substitute.For<IEthRpcModule>(), "incorrect_method"), ErrorCodes.MethodNotFound, ErrorMessages.MethodNotFound("incorrect_method"));

    [TestCase("get_Context")]
    [TestCase("set_Context")]
    public void Property_accessor_of_a_module_is_an_unknown_method(string method)
    {
        BoundedModulePool<ISubscribeRpcModule> pool = new(new SingletonFactory<ISubscribeRpcModule>(Substitute.For<ISubscribeRpcModule>()), 1, 1000);
        AssertJsonRpcError(TestRequestWithPool(pool, method), ErrorCodes.MethodNotFound, ErrorMessages.MethodNotFound(method));
    }

    [Test]
    public async Task Non_array_params_are_rejected_before_module_rental([Values("{\"a\":1}", "\"bar\"", "1", "true")] string rawParams)
    {
        IRpcModulePool<INetRpcModule> pool = Substitute.For<IRpcModulePool<INetRpcModule>>();
        pool.GetModule(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Throws(new LimitExceededException("Too many requests"));
        using JsonDocument parameters = JsonDocument.Parse(rawParams);
        JsonRpcRequest request = new() { JsonRpc = "2.0", Method = "net_version", Params = parameters.RootElement, Id = 67 };

        using JsonRpcResponse response = SendRequestWithPool(pool, request);

        AssertInvalidParamsWithoutData(response, "non-array args");
        await pool.DidNotReceive().GetModule(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        pool.DidNotReceive().ReturnModule(Arg.Any<INetRpcModule>());
    }

    // Plugins compiled against Fail(string, int, bool) bind to that exact signature, and a positional bool means
    // isTemporary rather than the error data of a ResultWrapper<bool>.
    [Test]
    public void Fail_with_temporary_flag_keeps_its_three_parameter_overload()
    {
        MethodInfo? fail = typeof(ResultWrapper<string>).GetMethod(nameof(ResultWrapper<string>.Fail), [typeof(string), typeof(int), typeof(bool)]);
        ResultWrapper<bool> wrapper = ResultWrapper<bool>.Fail("busy", ErrorCodes.ResourceUnavailable, true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fail?.ReturnType, Is.EqualTo(typeof(ResultWrapper<string>)));
            Assert.That(wrapper.IsTemporary, Is.True);
            Assert.That(wrapper.HasErrorData, Is.False);
        }
    }

    [Test]
    public void NetVersionTest()
    {
        INetRpcModule netRpcModule = Substitute.For<INetRpcModule>();
        netRpcModule.net_version().ReturnsForAnyArgs(static x => ResultWrapper<string>.Success("1"));
        string result = RpcTest.AssertSuccess<string>(TestRequest(netRpcModule, "net_version", null));
        Assert.That(result, Is.EqualTo("1"));
    }

    [Test]
    public void Cached_result_wrapper_is_taken_by_first_request_and_cloned_for_later_ones()
    {
        INetRpcModule netRpcModule = Substitute.For<INetRpcModule>();
        ResultWrapper<string> cached = ResultWrapper<string>.Success("1");
        netRpcModule.net_version().Returns(cached);
        SingletonModulePool<INetRpcModule> pool = new(new SingletonFactory<INetRpcModule>(netRpcModule), true);

        JsonRpcRequest firstRequest = RpcTest.BuildJsonRequest("net_version");
        firstRequest.Id = 1;
        ResultWrapper<string> firstResponse = AssertWrapperResponse<string>(SendRequestWithPool(pool, firstRequest));
        firstResponse.ObserveStreamedResult(new JsonRpcResponseWriterStreamingIdTests.RecordingObserver(), NullLogger.Instance);

        JsonRpcRequest secondRequest = RpcTest.BuildJsonRequest("net_version");
        secondRequest.Id = 2;
        ResultWrapper<string> secondResponse = AssertWrapperResponse<string>(SendRequestWithPool(pool, secondRequest));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstResponse, Is.SameAs(cached));
            Assert.That(secondResponse, Is.Not.SameAs(cached));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstResponse.Id, Is.EqualTo(new JsonRpcId(1)));
            Assert.That(secondResponse.Id, Is.EqualTo(new JsonRpcId(2)));
            Assert.That(secondResponse.StreamedResultObservation, Is.Null);
        }
    }

    [Test]
    public void Web3ShaTest()
    {
        IWeb3RpcModule web3RpcModule = Substitute.For<IWeb3RpcModule>();
        web3RpcModule.web3_sha3(Arg.Any<byte[]>()).ReturnsForAnyArgs(static _ => ResultWrapper<Hash256>.Success(TestItem.KeccakA));
        Hash256 result = RpcTest.AssertSuccess<Hash256>(TestRequest(web3RpcModule, "web3_sha3", "0x68656c6c6f20776f726c64"));
        Assert.That(result, Is.EqualTo(TestItem.KeccakA));
    }

    [Test]
    public void String_parameter_receives_raw_json_for_non_string_values()
    {
        IMetadataTestRpcModule metadataTestRpcModule = Substitute.For<IMetadataTestRpcModule>();
        string? captured = null;
        metadataTestRpcModule.test_string(Arg.Any<string>()).Returns(callInfo =>
        {
            captured = callInfo.Arg<string>();
            return ResultWrapper<string>.Success("ok");
        });

        string result = RpcTest.AssertSuccess<string>(TestRequest(metadataTestRpcModule, "test_string", new { a = 1 }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo("ok"));
            Assert.That(captured, Is.EqualTo("""{"a":1}"""));
        }
    }

    [Test]
    public void Array_parameter_reparses_string_wrapped_json_with_custom_converter()
    {
        IMetadataTestRpcModule metadataTestRpcModule = Substitute.For<IMetadataTestRpcModule>();
        byte[][]? captured = null;
        metadataTestRpcModule.test_byte_arrays(Arg.Any<byte[][]>()).Returns(callInfo =>
        {
            captured = callInfo.Arg<byte[][]>();
            return ResultWrapper<int>.Success(captured.Length);
        });

        int result = RpcTest.AssertSuccess<int>(TestRequest(metadataTestRpcModule, "test_byte_arrays", "[]"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(0));
            Assert.That(captured, Is.Empty);
        }
    }

    [TestCaseSource(nameof(BlockForRpcTestSource))]
    public void BlockForRpc_should_expose_withdrawals_if_any(bool expected, Block block)
    {
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        BlockForRpc rpcBlock = new(block, false, specProvider);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rpcBlock.WithdrawalsRoot, Is.EqualTo(block.WithdrawalsRoot));
            Assert.That(rpcBlock.Withdrawals, Is.EqualTo(block.Withdrawals));
        }

        string json = new EthereumJsonSerializer().Serialize(rpcBlock);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json.Contains("withdrawals\"", StringComparison.Ordinal), Is.EqualTo(expected));
            Assert.That(json.Contains("withdrawalsRoot", StringComparison.Ordinal), Is.EqualTo(expected));
        }
    }

    private static IEnumerable<TestCaseData> BlockForRpcTestSource()
    {
        yield return new TestCaseData(
            true,
            Build.A.Block
                .WithWithdrawals(Build.A.Withdrawal
                    .WithAmount(1)
                    .WithRecipient(TestItem.AddressA)
                    .TestObject)
                .TestObject);
        yield return new TestCaseData(false, Build.A.Block.WithWithdrawals(null).TestObject);
    }

    [Test]
    public async Task Unhandled_exception_returns_InternalError()
    {
        IRpcModuleProvider moduleProvider = Substitute.For<IRpcModuleProvider>();
        moduleProvider.Resolve(Arg.Any<string>()).Throws(new Exception("test"));

        JsonRpcService service = new(moduleProvider, _logManager, _configurationProvider.GetConfig<IJsonRpcConfig>(), _gcKeeper);
        JsonRpcRequest request = RpcTest.BuildJsonRequest("eth_test");
        JsonRpcResponse response = await service.SendRequestAsync(request, _context);

        JsonRpcErrorResponse errorResponse = AssertJsonRpcError(response, ErrorCodes.InternalError, "Internal error");
        Assert.That(errorResponse.Error!.Data, Is.Null);
    }

    [TestCase("internal", ErrorCodes.InternalError, "Internal error", TestName = "InternalErrorArm")]
    [TestCase("argument", ErrorCodes.InvalidParams, "bad argument", TestName = "InvalidParamsArm")]
    [TestCase("json", ErrorCodes.InvalidParams, "Invalid params", TestName = "JsonExceptionArm")]
    [TestCase("notFound", ErrorCodes.PrunedHistoryUnavailable, null, TestName = "ResourceNotFoundArm")]
    [TestCase("balance", ErrorCodes.InvalidInput, null, TestName = "InsufficientBalanceArm")]
    public void Exception_error_has_no_error_data(string kind, int expectedCode, string? expectedMessage)
    {
        Exception thrown = kind switch
        {
            "internal" => new InvalidOperationException("Stack empty."),
            "argument" => new ArgumentException("bad argument"),
            "notFound" => new ResourceNotFoundException("History pruned"),
            "balance" => new InsufficientBalanceException(TestItem.AddressA),
            _ => new JsonException("bad json")
        };

        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_getLogs(Arg.Any<Filter>()).Throws(thrown);

        using JsonRpcErrorResponse response = AssertJsonRpcError(TestRequest(ethRpcModule, "eth_getLogs", "{}"), expectedCode, expectedMessage);

        Assert.That(response.Error!.Data, Is.Null);
    }

    private static IEnumerable<TestCaseData> OutOfMemoryPools()
    {
        static IRpcModulePool<IEthRpcModule> Throwing(Exception ex)
        {
            IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
            ethRpcModule.eth_getBalance(Arg.Any<Address>(), Arg.Any<BlockParameter>()).Throws(ex);
            return new SingletonModulePool<IEthRpcModule>(new SingletonFactory<IEthRpcModule>(ethRpcModule), true);
        }

        static IRpcModulePool<IEthRpcModule> FaultedRental()
        {
            IRpcModulePool<IEthRpcModule> pool = Substitute.For<IRpcModulePool<IEthRpcModule>>();
            pool.GetModule(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<IEthRpcModule>(new OutOfMemoryException()));
            return pool;
        }

        yield return new TestCaseData(Throwing(new OutOfMemoryException())).SetName("{m}(module throws)");
        yield return new TestCaseData(Throwing(new TargetInvocationException(new OutOfMemoryException()))).SetName("{m}(module throws wrapped)");
        yield return new TestCaseData(FaultedRental()).SetName("{m}(module rental faults)");
    }

    [TestCaseSource(nameof(OutOfMemoryPools))]
    public void OutOfMemory_logs_without_request_parameters(IRpcModulePool<IEthRpcModule> pool)
    {
        const string marker = "0x00000000000000000000000000000000deadbeef";
        TestErrorLogManager logManager = new();
        _logManager = logManager;

        AssertJsonRpcError(TestRequestWithPool(pool, "eth_getBalance", marker, "latest"), ErrorCodes.InternalError);

        TestErrorLogManager.Error logged = logManager.Errors.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logged.Text, Does.Contain("eth_getBalance").And.Contain("exception:").And.Not.Contain(marker));
            Assert.That(logged.Text, Does.Contain(nameof(OutOfMemoryException)).And.Not.Contain(nameof(TargetInvocationException)));
            Assert.That(logged.Exception, Is.Null);
        }
    }

    // #13156 follow-up: -32601 is overloaded. It is returned both for a method the caller got wrong and for a
    // namespace this node has disabled, whose message is a remediation instruction for the operator. Only the
    // first may be demoted out of WARN, so the disabled cases carry OperatorActionable.
    [TestCase(ModuleResolution.Disabled, ErrorCodes.MethodNotFound, true, RpcEndpoint.Http)]
    [TestCase(ModuleResolution.Disabled, ErrorCodes.MethodNotFound, true, RpcEndpoint.IPC)]
    [TestCase(ModuleResolution.EndpointDisabled, ErrorCodes.MethodNotFound, true, RpcEndpoint.Http)]
    [TestCase(ModuleResolution.EndpointDisabled, ErrorCodes.MethodNotFound, true, RpcEndpoint.IPC)]
    [TestCase(ModuleResolution.NotAuthenticated, ErrorCodes.InvalidRequest, false, RpcEndpoint.Http)]
    [TestCase(ModuleResolution.NotAuthenticated, ErrorCodes.InvalidRequest, false, RpcEndpoint.IPC)]
    public async Task Disabled_namespace_stays_operator_actionable(ModuleResolution resolution, int expectedCode, bool expectedOperatorActionable,
        RpcEndpoint endpoint)
    {
        IRpcModuleProvider moduleProvider = Substitute.For<IRpcModuleProvider>();
        moduleProvider.Check(Arg.Any<string>(), Arg.Any<JsonRpcContext>(), out Arg.Any<string?>(), out Arg.Any<RpcModuleProvider.ResolvedMethodInfo?>())
            .Returns(callInfo =>
            {
                callInfo[2] = "Debug";
                callInfo[3] = null;
                return resolution;
            });

        JsonRpcService service = new(moduleProvider, _logManager, _configurationProvider.GetConfig<IJsonRpcConfig>(), _gcKeeper);
        JsonRpcRequest request = RpcTest.BuildJsonRequest("debug_traceCall");
        JsonRpcContext context = new(endpoint);
        using JsonRpcErrorResponse response = (JsonRpcErrorResponse)await service.SendRequestAsync(request, context);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Error!.Code, Is.EqualTo(expectedCode));
            Assert.That(ErrorCodes.IsRequestError(response.Error.Code), Is.True, "guards the premise: the code alone would demote this");
            Assert.That(response.Error.OperatorActionable, Is.EqualTo(expectedOperatorActionable));
            if (resolution == ModuleResolution.Disabled)
                Assert.That(response.Error.Message, Does.Contain(endpoint == RpcEndpoint.IPC ? "JsonRpc.IpcEnabledModules" : "JsonRpc.AdditionalRpcUrls"));
        }
    }

    [Test]
    public void Invocation_limit_exceeded_suppresses_warning()
    {
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_getLogs(Arg.Any<Filter>()).Throws(new LimitExceededException("limit"));

        using JsonRpcErrorResponse response = AssertJsonRpcError(
            TestRequest(ethRpcModule, "eth_getLogs", "{}"),
            ErrorCodes.LimitExceeded,
            "Too many requests");

        Assert.That(response.Error!.SuppressWarning, Is.True);
    }

    [Test]
    public void Overload_rejections_are_counted_from_both_shedding_paths()
    {
        // Per-path deltas so a double-count on one path cannot masquerade as both paths counted.
        // >= rather than == on each: the counter is a global metric other parallel tests may bump.
        long beforeInvocation = Metrics.JsonRpcOverloadRejections;

        // During-invocation path: the override-environment cap throws from inside the handler.
        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_getLogs(Arg.Any<Filter>()).Throws(new ConcurrencyLimitReachedException("cap"));
        using JsonRpcErrorResponse invocationRejection = AssertJsonRpcError(
            TestRequest(ethRpcModule, "eth_getLogs", "{}"),
            ErrorCodes.LimitExceeded,
            "Too many requests");
        Assert.That(Metrics.JsonRpcOverloadRejections, Is.GreaterThanOrEqualTo(beforeInvocation + 1),
            "invocation-path rejection was not counted");

        long beforeRental = Metrics.JsonRpcOverloadRejections;

        // Before-invocation path: module rental times out.
        IRpcModulePool<IEthRpcModule> pool = Substitute.For<IRpcModulePool<IEthRpcModule>>();
        pool.GetModule(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<IEthRpcModule>(new ModuleRentalTimeoutException("timeout")));
        using JsonRpcErrorResponse rentalRejection = AssertJsonRpcError(
            TestRequestWithPool(pool, "eth_getLogs", "{}"),
            ErrorCodes.ModuleTimeout,
            "Timeout");
        Assert.That(Metrics.JsonRpcOverloadRejections, Is.GreaterThanOrEqualTo(beforeRental + 1),
            "rental-path rejection was not counted");
    }

    [TestCaseSource(nameof(ModuleRentalOverloadExceptions))]
    public void Module_rental_overload_does_not_log_or_return_exception_data(
        Exception exception,
        int expectedCode,
        string expectedMessage,
        string filter)
    {
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsError.Returns(true);
        _logManager = new OneLoggerLogManager(new ILogger(logger));

        IRpcModulePool<IEthRpcModule> pool = Substitute.For<IRpcModulePool<IEthRpcModule>>();
        pool.GetModule(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<IEthRpcModule>(exception));

        using JsonRpcErrorResponse response = AssertJsonRpcError(
            TestRequestWithPool(pool, "eth_getLogs", filter),
            expectedCode,
            expectedMessage);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Error!.SuppressWarning, Is.True);
            Assert.That(response.Error.Data, Is.Null);
        }
        logger.DidNotReceive().Error(Arg.Any<string>(), Arg.Any<Exception?>());
    }

    private static IEnumerable<TestCaseData> ModuleRentalOverloadExceptions()
    {
        // An undecodable filter still gets the overload error: params are not decoded until a module is rented.
        foreach (string filter in new[] { "{}", "0x1" })
        {
            yield return new TestCaseData(
                new LimitExceededException("limit"),
                ErrorCodes.LimitExceeded,
                "Too many requests",
                filter);
            yield return new TestCaseData(
                new ModuleRentalTimeoutException("timeout"),
                ErrorCodes.ModuleTimeout,
                "Timeout",
                filter);
        }
    }

    /// <remarks>
    /// The aborted rental itself is covered through the processor, in <see cref="JsonRpcProcessorTests"/>, and an aborted
    /// request whose method stops on the cancellation in <see cref="Trailing_cancellation_token_is_cancelled_by_request_abort_or_timeout"/>.
    /// </remarks>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task Cancellation_other_than_the_aborted_rental_keeps_its_error(bool aborted, bool duringInvocation)
    {
        using CancellationTokenSource transport = new();
        if (aborted) await transport.CancelAsync();
        IEthRpcModule module = Substitute.For<IEthRpcModule>();
        // The worst case for the invocation: the module throws the transport's own cancellation while it runs.
        module.eth_getLogs(Arg.Any<Filter>()).Throws(new OperationCanceledException(transport.Token));
        IRpcModulePool<IEthRpcModule> pool = Substitute.For<IRpcModulePool<IEthRpcModule>>();
        pool.GetModule(false, Arg.Any<CancellationToken>()).Returns(duringInvocation
            ? Task.FromResult(module)
            : Task.FromCanceled<IEthRpcModule>(new CancellationToken(canceled: true)));
        RpcModuleProvider provider = new(new RealFileSystem(), new JsonRpcConfig(), new EthereumJsonSerializer(), LimboLogs.Instance);
        provider.Register(pool);
        JsonRpcService service = new(provider, _logManager, new JsonRpcConfig(), _gcKeeper);

        using JsonRpcResponse response = await service.SendRequestAsync(RpcTest.BuildJsonRequest("eth_getLogs", "{}"), _context, transport.Token);
        AssertJsonRpcError(response, duringInvocation ? ErrorCodes.Timeout : ErrorCodes.InternalError);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Missing_trie_node_exception_returns_resource_not_found(bool maskSensitiveData)
    {
        bool previous = SensitiveLogMasking.Enabled;
        try
        {
            SensitiveLogMasking.Enabled = maskSensitiveData;
            TestLogger logger = new();
            _logManager = new OneLoggerLogManager(new(logger));
            IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
            ethRpcModule.eth_getLogs(Arg.Any<Filter>())
                .Throws(new MissingTrieNodeException("Node missing", null, TreePath.Empty, TestItem.KeccakA));

            using JsonRpcErrorResponse response = AssertJsonRpcError(TestRequest(ethRpcModule, "eth_getLogs", "{}"), ErrorCodes.ResourceNotFound, "Node missing");
            string warning = logger.LogList.Single(static line => line.Contains("Missing trie node during eth_getLogs"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(warning.Contains(TestItem.KeccakA.ToString()), Is.EqualTo(!maskSensitiveData));
                Assert.That(warning, Does.Not.Contain("Node missing"));
                Assert.That(response.Error!.Data, Is.Null);
            }
        }
        finally
        {
            SensitiveLogMasking.Enabled = previous;
        }
    }

    [TestCaseSource(nameof(StateUnavailableShapes))]
    public void State_unavailable_exception_is_resource_unavailable_only_for_state_not_retained(Exception thrown, int expectedCode, string expectedMessage, bool warns)
    {
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        _logManager = new OneLoggerLogManager(new ILogger(logger));

        IEthRpcModule ethRpcModule = Substitute.For<IEthRpcModule>();
        ethRpcModule.eth_getLogs(Arg.Any<Filter>()).Throws(thrown);

        using JsonRpcErrorResponse response = AssertJsonRpcError(TestRequest(ethRpcModule, "eth_getLogs", "{}"), expectedCode, expectedMessage);

        Assert.That(response.Error!.Data, Is.Null);
        logger.Received(warns ? 1 : 0).Warn(Arg.Is<string>(static text => text.StartsWith("Missing trie node during eth_getLogs")));
    }

    private static IEnumerable<TestCaseData> StateUnavailableShapes()
    {
        StateNotRetainedException notRetained = new("State for block 1 is unavailable");
        yield return new TestCaseData(notRetained, ErrorCodes.ResourceUnavailable, notRetained.Message, false).SetName("{m}(not retained, bare)");
        yield return new TestCaseData(new TargetInvocationException(notRetained), ErrorCodes.ResourceUnavailable, notRetained.Message, false).SetName("{m}(not retained, wrapped)");
        yield return new TestCaseData(MissingTrieNode(notRetained), ErrorCodes.ResourceUnavailable, notRetained.Message, false).SetName("{m}(not retained, missing-trie wrap)");
        yield return new TestCaseData(new TargetInvocationException(MissingTrieNode(notRetained)), ErrorCodes.ResourceUnavailable, notRetained.Message, false).SetName("{m}(not retained, wrapped missing-trie wrap)");

        // A history row that cannot be trusted keeps the pre-existing mapping: -32000 with the WARN that is the
        // operator's only sign of corruption at the default log level, or an internal error when nothing wrapped it.
        StateUnavailableException untrusted = new("The flat history rows below that path do not reproduce the proven state root");
        yield return new TestCaseData(MissingTrieNode(untrusted), ErrorCodes.ResourceNotFound, "State proof at historical block 1 is unavailable", true).SetName("{m}(untrusted, missing-trie wrap)");
        yield return new TestCaseData(untrusted, ErrorCodes.InternalError, "Internal error", false).SetName("{m}(untrusted, bare)");
        yield return new TestCaseData(new TargetInvocationException(untrusted), ErrorCodes.InternalError, "Internal error", false).SetName("{m}(untrusted, wrapped)");

        static MissingTrieNodeException MissingTrieNode(StateUnavailableException inner) =>
            new("State proof at historical block 1 is unavailable", null, TreePath.Empty, TestItem.KeccakA, inner);
    }

    [RpcModule(ModuleType.Eth)]
    public interface IMetadataTestRpcModule : IRpcModule
    {
        [JsonRpcMethod(Description = "Test method used to verify JSON-RPC parameter metadata handling.")]
        ResultWrapper<string> test_string(string value);

        [JsonRpcMethod(Description = "Test method used to verify JSON-RPC array parameter metadata handling.")]
        ResultWrapper<int> test_byte_arrays(byte[][] value);

        [JsonRpcMethod(Description = "Test method used to verify JSON-RPC parameter binding faults.")]
        ResultWrapper<string> test_node_fault(NodeFaultPayload value);

        [JsonRpcMethod(Description = "Test method used to verify the request cancellation token.")]
        ResultWrapper<string> test_cancellation_token(string value, CancellationToken cancellationToken);
    }

    [JsonConverter(typeof(NodeFaultPayloadConverter))]
    public sealed class NodeFaultPayload;

    /// <summary>Stands in for a fault the caller's params cannot cause, arriving from inside parameter binding.</summary>
    private sealed class NodeFaultPayloadConverter : JsonConverter<NodeFaultPayload>
    {
        public override NodeFaultPayload Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new ObjectDisposedException(nameof(NodeFaultPayloadConverter));

        public override void Write(Utf8JsonWriter writer, NodeFaultPayload value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    private sealed class DisposableProbe : IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose() => DisposeCount++;
    }

    [Test]
    public async Task Service_registered_by_the_node_can_be_decorated()
    {
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddDecorator<IJsonRpcService, RecordingJsonRpcService>()
            .Build();

        IJsonRpcService service = container.Resolve<IJsonRpcService>();
        using JsonRpcResponse response = await service.SendRequestAsync(RpcTest.BuildJsonRequest("eth_chainId"), new JsonRpcContext(RpcEndpoint.Http));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(service, Is.InstanceOf<RecordingJsonRpcService>());
            Assert.That(((RecordingJsonRpcService)service).Methods, Is.EqualTo(new[] { "eth_chainId" }));
            RpcTest.AssertSuccess<ulong>(response);
        }
    }

    private sealed class RecordingJsonRpcService(IJsonRpcService inner) : IJsonRpcService
    {
        public List<string> Methods { get; } = [];

        public ValueTask<JsonRpcResponse> SendRequestAsync(JsonRpcRequest request, JsonRpcContext context, CancellationToken cancellationToken = default)
        {
            Methods.Add(request.Method);
            return inner.SendRequestAsync(request, context, cancellationToken);
        }

        public JsonRpcErrorResponse GetErrorResponse(int errorCode, string errorMessage, in JsonRpcId id, string? methodName = null) =>
            inner.GetErrorResponse(errorCode, errorMessage, in id, methodName);

        public JsonRpcErrorResponse GetErrorResponse(int errorCode, string errorMessage, string? methodName = null) =>
            inner.GetErrorResponse(errorCode, errorMessage, methodName);
    }

    public class PolymorphicBasePayload
    {
        public string? BaseValue { get; init; }
    }

    public sealed class PolymorphicDerivedPayload : PolymorphicBasePayload
    {
        public string? DerivedValue { get; init; }
    }

    public sealed class SealedPayload
    {
        public string? Value { get; init; }
    }
}
