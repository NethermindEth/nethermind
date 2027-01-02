// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Core.Memory;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Threading;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.JsonRpc.WebSockets;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test;

[NonParallelizable]
[TestFixture]
public class JsonRpcProcessorTests
{
    private const string TransactionCountAddress = "0x7f01d9b227593e033bf8d6fc86e634d27aa85568";
    private const string TransactionCountBlock = "0x668c24";
    private const string TransactionCountParamsJson = "[\"" + TransactionCountAddress + "\",\"" + TransactionCountBlock + "\"]";
    private const string TransactionCountObjectParamsJson = "[{\"a\":\"" + TransactionCountAddress + "\",\"b\":\"" + TransactionCountBlock + "\"}]";
    private const string TransactionCountNestedArrayParamsJson = "[" + TransactionCountObjectParamsJson + "]";
    private const string TransactionCountNestedArrayWithValueParamsJson = "[[{\"a\":\"" + TransactionCountAddress + "\",\"b\":\"" + TransactionCountBlock + "\"}, 1]]";
    private const string TransactionCountAddressParamJson = "\"" + TransactionCountAddress + "\"";
    private const string TransactionCountBlockParamJson = "\"" + TransactionCountBlock + "\"";
    private const string TransactionCountInvalidObjectParamsJson = "{\"a\":\"" + TransactionCountAddress + "\",\"" + TransactionCountBlock + "\"}";

    private readonly JsonRpcErrorResponse _errorResponse = new();
    private static readonly object[][] JsonRpcIdCases =
    [
        ["\"840b55c4-18b0-431c-be1d-6d22198b53f2\"", new JsonRpcId("840b55c4-18b0-431c-be1d-6d22198b53f2")],
        ["12345678901234567890", new JsonRpcId(decimal.Parse("12345678901234567890"))],
        ["\"0xa1aa12434\"", new JsonRpcId("0xa1aa12434")],
        ["67", new JsonRpcId(67)],
        ["9223372036854775807", new JsonRpcId(long.MaxValue)],
        ["\";\\\\\\\"\"", new JsonRpcId(";\\\"")],
        ["null", JsonRpcId.Null],
        ["1.5", JsonRpcId.FromValidatedRawNumberToken("1.5"u8)],
        ["1.0", JsonRpcId.FromValidatedRawNumberToken("1.0"u8)],
        ["1e40", JsonRpcId.FromValidatedRawNumberToken("1e40"u8)],
    ];

    static JsonRpcProcessorTests()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(KnownRpcMethodNames).Module.ModuleHandle);
        RpcKnownMethodNamesRegistry.Register([
            "engine_newPayloadV4",
            "engine_getBlobsV2",
            "eth_call",
            "eth_getBlockByNumber",
            "eth_chainId"
        ]);
    }

    private JsonRpcProcessor CreateFixtureProcessor(IJsonRpcConfig? config = null, bool returnErrors = false) =>
        CreateProcessor(CreateService(request => returnErrors ? new JsonRpcErrorResponse { Id = request.Id } : new JsonRpcSuccessResponse { Id = request.Id }, _errorResponse), config);

    private static JsonRpcProcessor CreateProcessor(IJsonRpcService service, IJsonRpcConfig? config = null, IFileSystem? fileSystem = null, IProcessExitSource? processExitSource = null)
    {
        config ??= new JsonRpcConfig();
        return new(service, config, fileSystem ?? Substitute.For<IFileSystem>(), LimboLogs.Instance, processExitSource, BatchConcurrencyStrategies(config));
    }

    private static IBatchConcurrencyStrategy[] BatchConcurrencyStrategies(IJsonRpcConfig config) =>
        [new EthCallBatchConcurrency(), new DebugTraceBatchConcurrency(config), new TraceTransactionBatchConcurrency(config)];

    private static JsonRpcContext CreateHttpContext() => new(RpcEndpoint.Http);

    private static JsonRpcContext CreateEngineContext() =>
        new(RpcEndpoint.Http, url: new JsonRpcUrl("http", "127.0.0.1", 8551, RpcEndpoint.Http, isAuthenticated: true, [ModuleType.Engine]));

    private static JsonRpcProcessor CreateProcessorWithLogger(IJsonRpcService service, TestLogger logger) =>
        new(service, new JsonRpcConfig(), Substitute.For<IFileSystem>(), new OneLoggerLogManager(new(logger)), null, BatchConcurrencyStrategies(new JsonRpcConfig()));

    // #13156: the JSON-RPC 2.0 request-error codes (-32700..-32600 and -32601/-32602) are the caller's fault and are
    // triggered by one unauthenticated request each, so they must not reach WARN; server-side codes keep their level.
    // The demotion is scoped to unauthenticated callers - see Engine_api_request_errors_keep_warn below.
    [TestCase(ErrorCodes.ParseError, false, TestName = "ParseError (-32700) is not WARN")]
    [TestCase(ErrorCodes.InvalidRequest, false, TestName = "InvalidRequest (-32600) is not WARN")]
    [TestCase(ErrorCodes.MethodNotFound, false, TestName = "MethodNotFound (-32601) is not WARN")]
    [TestCase(ErrorCodes.InvalidParams, false, TestName = "InvalidParams (-32602) is not WARN")]
    [TestCase(ErrorCodes.InternalError, true, TestName = "InternalError (-32603) keeps WARN")]
    [TestCase(ErrorCodes.Default, true, TestName = "Default (-32000) keeps WARN")]
    [TestCase(ErrorCodes.ResourceUnavailable, false, TestName = "ResourceUnavailable (-32002) is not WARN")]
    [TestCase(ErrorCodes.LimitExceeded, false, TestName = "LimitExceeded (-32005) without suppression is not WARN")]
    [TestCase(ErrorCodes.PrunedHistoryUnavailable, false, TestName = "PrunedHistoryUnavailable (4444) is not WARN")]
    [TestCase(ErrorCodes.ExecutionReverted, false, TestName = "ExecutionReverted (3) is not WARN")]
    public async Task Error_response_log_level_follows_error_class(int errorCode, bool expectWarn)
    {
        IJsonRpcService service = CreateService(request => new JsonRpcErrorResponse
        {
            Id = request.Id,
            Error = new Error { Code = errorCode, Message = "test message" }
        });
        string request = CreateRequest("1", "eth_getBalance", """["0x1234","latest"]""");

        // Warn/Error-only capture: anything recorded here would be one stdout line per request on a default node.
        TestLogger warnLogger = new() { IsInfo = false, IsDebug = false, IsTrace = false };
        await ProcessAsync(CreateProcessorWithLogger(service, warnLogger), request, CreateHttpContext());

        // Full capture: the message must still be available at Debug for operators debugging a client.
        TestLogger debugLogger = new();
        await ProcessAsync(CreateProcessorWithLogger(service, debugLogger), request, CreateHttpContext());

        string expectedFragment = $"Code: {errorCode} Message: test message";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warnLogger.LogList.Where(l => l.Contains(expectedFragment)), expectWarn ? Is.Not.Empty : Is.Empty,
                $"WARN/ERROR lines: {string.Join(" | ", warnLogger.LogList)}");
            Assert.That(debugLogger.LogList.Where(l => l.Contains(expectedFragment)), Is.Not.Empty);
        }
    }

    // The #13156 rationale is that a client fault costs one unauthenticated request, so it must not dictate the
    // operator's log volume. That does not hold for the JWT-authenticated Engine endpoint: -32601 is the canonical
    // CL/EL version-mismatch signal and -32602 means the consensus client sent a payload this node could not bind.
    // Both are the operator's problem and must stay visible at default level on a node running at Info.
    [TestCase(ErrorCodes.MethodNotFound, TestName = "MethodNotFound (-32601) keeps WARN when authenticated")]
    [TestCase(ErrorCodes.InvalidParams, TestName = "InvalidParams (-32602) keeps WARN when authenticated")]
    [TestCase(ErrorCodes.InvalidRequest, TestName = "InvalidRequest (-32600) keeps WARN when authenticated")]
    [TestCase(ErrorCodes.ParseError, TestName = "ParseError (-32700) keeps WARN when authenticated")]
    [TestCase(ErrorCodes.ExecutionReverted, TestName = "ExecutionReverted (3) keeps WARN when authenticated")]
    public async Task Engine_api_request_errors_keep_warn(int errorCode)
    {
        IJsonRpcService service = CreateService(request => new JsonRpcErrorResponse
        {
            Id = request.Id,
            Error = new Error { Code = errorCode, Message = "test message" }
        });
        string request = CreateRequest("1", "engine_newPayloadV4", "[]");

        TestLogger warnLogger = new() { IsInfo = false, IsDebug = false, IsTrace = false };
        await ProcessAsync(CreateProcessorWithLogger(service, warnLogger), request, CreateEngineContext());

        Assert.That(warnLogger.LogList.Where(l => l.Contains($"Code: {errorCode} Message: test message")), Is.Not.Empty,
            $"WARN/ERROR lines: {string.Join(" | ", warnLogger.LogList)}");
    }

    // A rejected transaction carries the server code -32000 but is the caller's fault, so it follows the request-error
    // rule above: Debug for unauthenticated callers, WARN when authenticated.
    [TestCase(true, false, false, TestName = "Rejected transaction is not WARN for an unauthenticated caller")]
    [TestCase(true, true, true, TestName = "Rejected transaction keeps WARN when authenticated")]
    [TestCase(false, false, true, TestName = "Server error with the same code keeps WARN")]
    public async Task Request_error_flag_follows_request_error_log_level(bool requestError, bool isAuthenticated, bool expectWarn)
    {
        IJsonRpcService service = CreateService(request => new JsonRpcErrorResponse
        {
            Id = request.Id,
            Error = new Error { Code = ErrorCodes.TransactionRejected, Message = "already known", RequestError = requestError }
        });
        string request = CreateRequest("1", "eth_sendRawTransaction", """["0x00"]""");
        JsonRpcContext context = isAuthenticated ? CreateEngineContext() : CreateHttpContext();

        TestLogger warnLogger = new() { IsInfo = false, IsDebug = false, IsTrace = false };
        await ProcessAsync(CreateProcessorWithLogger(service, warnLogger), request, context);

        TestLogger debugLogger = new();
        await ProcessAsync(CreateProcessorWithLogger(service, debugLogger), request, context);

        string expectedFragment = $"Code: {ErrorCodes.TransactionRejected} Message: already known";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warnLogger.LogList.Where(l => l.Contains(expectedFragment)), expectWarn ? Is.Not.Empty : Is.Empty,
                $"WARN/ERROR lines: {string.Join(" | ", warnLogger.LogList)}");
            Assert.That(debugLogger.LogList.Where(l => l.Contains(expectedFragment)), Is.Not.Empty,
                "the rejection must stay available at Debug");
        }
    }

    // The two tests above cover errors a module produced. Bytes that never decode into a request never reach one, so
    // -32700 is raised on the transport path instead, which had its own unconditional Error line. Same rule applies:
    // undecodable bytes are the caller's fault, and the JWT endpoint keeps the operator's line.
    [TestCase(false, TestName = "Parse error is not WARN for an unauthenticated caller")]
    [TestCase(true, TestName = "Parse error keeps WARN when authenticated")]
    public async Task Transport_parse_error_log_level_follows_authentication(bool isAuthenticated)
    {
        IJsonRpcService service = CreateService(request => new JsonRpcSuccessResponse { Id = request.Id });
        const string request = "{ not json";
        const string fragment = "Error during parsing/validation";

        TestLogger warnLogger = new() { IsInfo = false, IsDebug = false, IsTrace = false };
        TestLogger debugLogger = new();
        foreach (TestLogger logger in (TestLogger[])[warnLogger, debugLogger])
        {
            JsonRpcContext context = isAuthenticated ? CreateEngineContext() : CreateHttpContext();
            using CollectedJsonRpcResponses result = await ProcessAsync(CreateProcessorWithLogger(service, logger), request, context);
            Assert.That(((JsonRpcErrorResponse)AssertSingleResponse(result).Response!).Error!.Code, Is.EqualTo(ErrorCodes.ParseError));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warnLogger.LogList.Where(l => l.Contains(fragment)), isAuthenticated ? Is.Not.Empty : Is.Empty,
                $"WARN/ERROR lines: {string.Join(" | ", warnLogger.LogList)}");
            Assert.That(debugLogger.LogList.Where(l => l.Contains(fragment)), Is.Not.Empty,
                "the detail must stay recoverable at Debug");
        }
    }

    private static IEnumerable<TestCaseData> RemoteAddressLogCases()
    {
        (string? RemoteAddress, string? ForwardedFor, string Suffix)[] cases =
        [
            ("203.0.113.7", null, " from 203.0.113.7"),
            ("203.0.113.7", "198.51.100.1, 192.0.2.4", " from 203.0.113.7 (X-Forwarded-For: 198.51.100.1, 192.0.2.4)"),
            ("203.0.113.7", "private-forwarded-host", " from 203.0.113.7 (X-Forwarded-For: private-forwarded-host)"),
            (null, null, ""),
            (null, "198.51.100.1", "")
        ];
        foreach ((string? remoteAddress, string? forwardedFor, string suffix) in cases)
        {
            foreach (bool masked in new[] { false, true })
                yield return new TestCaseData(remoteAddress, forwardedFor, masked && remoteAddress is not null ? " from [redacted]" : suffix, masked);
        }
    }

    [TestCaseSource(nameof(RemoteAddressLogCases))]
    public async Task Debug_logs_include_remote_address(string? remoteAddress, string? forwardedFor, string expectedSuffix, bool maskSensitiveData)
    {
        bool previous = SensitiveLogMasking.Enabled;
        SensitiveLogMasking.Enabled = maskSensitiveData;
        try
        {
            IJsonRpcService service = CreateService(request => new JsonRpcErrorResponse
            {
                Id = request.Id,
                Error = new Error { Code = ErrorCodes.MethodNotFound, Message = "test message" }
            });
            TestLogger logger = new();
            JsonRpcProcessor processor = CreateProcessorWithLogger(service, logger);
            JsonRpcContext context = new(RpcEndpoint.Http) { RemoteAddress = remoteAddress is null ? null : IPAddress.Parse(remoteAddress), ForwardedFor = forwardedFor };
            await ProcessAsync(processor, CreateRequest("1", "eth_chainId"), context);
            await ProcessAsync(processor, "{", context);
            await ProcessAsync(processor, $"[{CreateRequest("2", "eth_chainId")}]", context);
            await ProcessAsync(processor, "[1]", context);

            string message = maskSensitiveData ? "[redacted]" : "test message";
            using (Assert.EnterMultipleScope())
            {
                Assert.That(logger.LogList, Is.SupersetOf(new[]
                {
                    $"JSON RPC request eth_chainId{expectedSuffix}",
                    $"Error response handling JsonRpc Id:1 Method:eth_chainId | Code: {ErrorCodes.MethodNotFound} Message: {message}{expectedSuffix}",
                    $"JSON RPC batch request 1/1 eth_chainId{expectedSuffix}",
                    $"Invalid JSON-RPC batch item 1/1{expectedSuffix}."
                }), string.Join(" | ", logger.LogList));
                Assert.That(logger.LogList.IndexOf($"JSON RPC batch request 1/1 eth_chainId{expectedSuffix}"),
                    Is.LessThan(logger.LogList.FindIndex(l => l.StartsWith("Error response handling JsonRpc Id:2 ", StringComparison.Ordinal))),
                    "a batch item is logged before it runs");
                Assert.That(logger.LogList, Has.Some.Match($@"^DEBUG/ERROR: Error during parsing/validation[^\n]*\.{Regex.Escape(expectedSuffix)}$"));
                if (maskSensitiveData)
                {
                    if (remoteAddress is not null) Assert.That(logger.LogList, Has.None.Contains(remoteAddress));
                    if (forwardedFor is not null) Assert.That(logger.LogList, Has.None.Contains(forwardedFor));
                }
            }
        }
        finally
        {
            SensitiveLogMasking.Enabled = previous;
        }
    }

    [Test]
    public async Task Missing_trie_diagnostics_mask_all_logs_without_changing_response([Values] bool maskSensitiveData, [Values] bool inBatch)
    {
        const string secret = "private-trie-address-path-98127";
        bool previous = SensitiveLogMasking.Enabled;
        SensitiveLogMasking.Enabled = maskSensitiveData;
        try
        {
            TestLogger logger = new();
            OneLoggerLogManager logs = new(new(logger));
            JsonRpcConfig config = CreateRecorderConfig(RpcRecorderState.Response);
            List<string> records = [];
            RpcModuleProvider provider = new(new Testably.Abstractions.RealFileSystem(), config, new EthereumJsonSerializer(), logs);
            IEthRpcModule module = Substitute.For<IEthRpcModule>();
            module.eth_getLogs(Arg.Any<Filter>()).Returns(_ => throw new MissingTrieNodeException(secret, null, TreePath.Empty, TestItem.KeccakA));
            provider.Register(new SingletonModulePool<IEthRpcModule>(new SingletonFactory<IEthRpcModule>(module), true));
            using GCKeeper gcKeeper = new(NoGCStrategy.Instance, logs);
            JsonRpcService service = new(provider, logs, config, gcKeeper);
            JsonRpcProcessor processor = new(service, config, CreateRecordingFileSystem(records), logs, null, BatchConcurrencyStrategies(config));
            string request = CreateRequest("1", "eth_getLogs", "[{}]");
            if (inBatch) request = CreateBatchRequest(request);

            using CollectedJsonRpcResponses result = await ProcessAsync(processor, request, CreateHttpContext());

            CollectedJsonRpcResult only = AssertOnlyResult(result);
            JsonRpcResponse response = inBatch ? only.BatchItems!.Single() : only.Response!;
            Assert.That(response, Is.TypeOf<JsonRpcErrorResponse>());
            Error error = ((JsonRpcErrorResponse)response).Error!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error.Code, Is.EqualTo(ErrorCodes.ResourceNotFound));
                Assert.That(error.Message, Is.EqualTo(secret));
                Assert.That(error.Data, Is.Null);
                Assert.That(logger.LogList, Has.Some.Contains("Missing trie node during eth_getLogs"));
                Assert.That(logger.LogList, Has.Some.Contains("Error response handling JsonRpc Id:1"));
                Assert.That(logger.LogList, Has.Some.Contains("Error when handling Id:1"));
                Assert.That(logger.LogList, Has.Some.Contains("Sending JSON RPC response:"));
                Assert.That(logger.LogList.Any(line => line.Contains(secret)), Is.EqualTo(!maskSensitiveData));
                if (maskSensitiveData) Assert.That(logger.LogList, Has.None.Contains(TestItem.KeccakA.ToString()));
                Assert.That(records, Has.Some.Contains(secret));
            }
        }
        finally
        {
            SensitiveLogMasking.Enabled = previous;
        }
    }

    [Test]
    public async Task Trace_logs_omit_request_parameters([Values] bool inBatch)
    {
        const string secret = "private-passphrase-74031";
        IJsonRpcService service = CreateService(request => new JsonRpcErrorResponse
        {
            Id = request.Id,
            Error = new Error { Code = ErrorCodes.InvalidParams, Message = "Invalid params" }
        });
        TestLogger logger = new();
        string request = CreateRequest("1", "personal_unlockAccount", $"[\"0x1234\",\"{secret}\"]");
        if (inBatch) request = CreateBatchRequest(request);

        using CollectedJsonRpcResponses result = await ProcessAsync(CreateProcessorWithLogger(service, logger), request, CreateHttpContext());

        Assert.That(logger.LogList, Has.Some.Contains("personal_unlockAccount(params omitted)"));
        Assert.That(logger.LogList, Has.None.Contains(secret));
    }

    [Test]
    public async Task Parse_error_log_omits_request_body()
    {
        const string secret = "private-passphrase-74031";
        TestLogger logger = new();
        string request = $"{{\"jsonrpc\":\"2.0\",\"params\":[\"{secret}\"]";

        using CollectedJsonRpcResponses result = await ProcessAsync(
            CreateProcessorWithLogger(CreateService(r => new JsonRpcSuccessResponse { Id = r.Id }), logger), request, CreateHttpContext());

        Assert.That(logger.LogList, Has.Some.Contains("Error during parsing/validation"));
        Assert.That(logger.LogList, Has.None.Contains(secret));
    }

    [Test]
    public async Task Http_engine_newPayloadV4_keeps_envelope_and_params_on_direct_utf8_path()
    {
        string? capturedMethod = null;
        bool capturedRawParams = false;
        JsonValueKind capturedParamsKind = JsonValueKind.Undefined;
        IJsonRpcService service = CreateService(request =>
        {
            capturedMethod = request.Method;
            capturedRawParams = !request.ParamsUtf8.IsEmpty;
            capturedParamsKind = request.ParamsKind;
            return new JsonRpcSuccessResponse { Id = request.Id };
        });

        JsonRpcProcessor processor = CreateProcessor(service);

        await ProcessAsync(processor, CreateRequest("1", "engine_newPayloadV4", "[{\"parentHash\":\"0x0\"},[],null,null]"), CreateHttpContext());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capturedMethod, Is.EqualTo("engine_newPayloadV4"));
            Assert.That(capturedRawParams, Is.True);
            Assert.That(capturedParamsKind, Is.EqualTo(JsonValueKind.Array));
        }
    }

    [Test]
    public async Task Http_generated_method_names_use_cached_instances(
        [Values("engine_newPayloadV4", "engine_getBlobsV2", "eth_call", "eth_getBlockByNumber", "eth_chainId", "eth_unknown")] string methodName,
        [Values(false, true)] bool inBatch)
    {
        bool expectedCached = methodName != "eth_unknown";
        string? capturedMethod = null;
        IJsonRpcService service = CreateService(request =>
        {
            capturedMethod = request.Method;
            return new JsonRpcSuccessResponse { Id = request.Id };
        });

        JsonRpcProcessor processor = CreateProcessor(service);

        string request = inBatch ? CreateBatchRequest(CreateRequest("1", methodName)) : CreateRequest("1", methodName);

        await ProcessAsync(processor, request, CreateHttpContext());

        Assert.That(capturedMethod, Is.EqualTo(methodName));
        string? knownMethodName = TryGetKnownMethodName(methodName);
        if (expectedCached)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(knownMethodName, Is.Not.Null);
                Assert.That(capturedMethod, Is.SameAs(knownMethodName));
            }
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(knownMethodName, Is.Null);
                Assert.That(capturedMethod, Is.Not.SameAs(methodName));
            }
        }
    }

    [Test]
    public void KnownRpcMethodNames_uses_full_value_length_for_multi_segment_reader()
    {
        ReadOnlySequence<byte> methodSequence = CreateSequence("\"engine_", "newPayloadV4\"");
        Utf8JsonReader reader = new(methodSequence);

#pragma warning disable NUnit2045 // The assertions advance or mutate the same state before checking it; preserve fail-fast ordering.
        Assert.That(reader.Read(), Is.True);
#pragma warning restore NUnit2045
        Assert.That(reader.TokenType, Is.EqualTo(JsonTokenType.String));
        Assert.That(reader.HasValueSequence, Is.True);

        string? methodName = KnownRpcMethodNames.Intern(ref reader);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(methodName, Is.EqualTo("engine_newPayloadV4"));
            Assert.That(methodName, Is.SameAs(TryGetKnownMethodName("engine_newPayloadV4")));
        }
    }

    [TestCase("\"eth_call\"", "eth_call", true)]
    [TestCase("\"engine_newPayloadV4\"", "engine_newPayloadV4", true)]
    [TestCase("\"eth_\\u0063all\"", "eth_call", false)]
    [TestCase("\"eth_unknown\"", "eth_unknown", false)]
    [TestCase("\"eth_callx\"", "eth_callx", false)]
    [TestCase("\"\"", "", false)]
    public void KnownRpcMethodNames_interns_json_element(string json, string expected, bool expectedCached)
    {
        using JsonDocument document = JsonDocument.Parse(json);

        string? methodName = KnownRpcMethodNames.Intern(document.RootElement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(methodName, Is.EqualTo(expected));
            Assert.That(ReferenceEquals(methodName, TryGetKnownMethodName(expected)), Is.EqualTo(expectedCached));
        }
    }

    [Test]
    public void Generated_known_method_names_cover_rpc_module_interfaces()
    {
        HashSet<string> knownMethods = new(KnownRpcMethodNames.All, StringComparer.Ordinal);
        Assembly[] assemblies =
        [
            typeof(IRpcModule).Assembly,
        ];

        foreach (Assembly assembly in assemblies)
        {
            foreach (Type type in assembly.GetTypes())
            {
                if (!type.IsInterface || !typeof(IRpcModule).IsAssignableFrom(type) || type == typeof(IRpcModule))
                {
                    continue;
                }

                foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (method.GetCustomAttribute<JsonRpcMethodAttribute>() is not null)
                    {
                        Assert.That(knownMethods, Does.Contain(method.Name));
                    }
                }
            }
        }
    }

    private static string? TryGetKnownMethodName(string methodName)
    {
        IReadOnlyList<string> methods = KnownRpcMethodNames.All;
        for (int i = 0; i < methods.Count; i++)
        {
            if (methods[i] == methodName)
            {
                return methods[i];
            }
        }

        return null;
    }

    private static IEnumerable<TestCaseData> MultipleDocumentRequestCases()
    {
        yield return new TestCaseData(CreateTransactionCountRequest("67") + "\r\n" + CreateTransactionCountRequest("68"), false, false).SetName("Two single requests");
        yield return new TestCaseData(CreateTransactionCountRequest("67") + CreateTransactionCountBatchRequest(2), true, false).SetName("Single request and batch");
        yield return new TestCaseData(CreateTransactionCountRequest("67") + CreateTransactionCountRequest("68")[..^1], false, true).SetName("Second request not closed");
        yield return new TestCaseData(CreateTransactionCountRequest("67") + "{aaa}", false, true).SetName("Second request invalid");
    }

    private static IEnumerable<TestCaseData> MalformedBatchItemCases()
    {
        string[] malformedItems = ["1", "\"invalid\"", "null", "[]", "true"];
        foreach (bool segmentedInput in new[] { false, true })
        {
            foreach (string malformedItem in malformedItems)
            {
                for (int malformedIndex = 0; malformedIndex < 3; malformedIndex++)
                {
                    yield return new TestCaseData(malformedItem, malformedIndex, segmentedInput)
                        .SetName($"Malformed {malformedItem} at index {malformedIndex}, segmented input: {segmentedInput}");
                }
            }
        }
    }

    private ValueTask<CollectedJsonRpcResponses> ProcessAsync(string request, JsonRpcContext? context = null, JsonRpcConfig? config = null, bool returnErrors = false) =>
        ProcessAsync(CreateFixtureProcessor(config, returnErrors), CreateReader(request), context ?? CreateHttpContext());

    private static ValueTask<CollectedJsonRpcResponses> ProcessAsync(JsonRpcProcessor processor, string request, JsonRpcContext context, CollectingJsonRpcResponseSink? sink = null) =>
        ProcessAsync(processor, CreateReader(request), context, sink);

    private static PipeReader CreateReader(string request, bool segmentedInput) =>
        segmentedInput
            ? PipeReader.Create(CreateSequence(request[..1], request[1..]))
            : CreateReader(request);

    private static async ValueTask<CollectedJsonRpcResponses> ProcessAsync(
        JsonRpcProcessor processor,
        PipeReader reader,
        JsonRpcContext context,
        CollectingJsonRpcResponseSink? sink = null)
    {
        sink ??= new CollectingJsonRpcResponseSink();
        JsonRpcInputMode inputMode = context.RpcEndpoint == RpcEndpoint.Http
            ? JsonRpcInputMode.SingleDocument
            : JsonRpcInputMode.MultipleDocuments;

        await processor.ProcessAsync(reader, context, sink, new JsonRpcProcessingOptions(inputMode));
        return sink.Responses;
    }

    private static IEnumerable<TestCaseData> NotificationCases()
    {
        const string notification = """{"jsonrpc":"2.0","method":"eth_chainId","params":[]}""";
        string request = CreateRequest("1", "eth_chainId");
        (string name, string body, int dispatched, string answer)[] cases =
        [
            ("Single notification", notification, 1, ""),
            ("Batch of notifications", CreateBatchRequest(notification, notification), 2, ""),
            ("Notification before request", CreateBatchRequest(notification, request), 2, "[1]"),
            ("Request between notifications", CreateBatchRequest(notification, request, notification), 3, "[1]"),
            ("Null id is a request", CreateRequest("null", "eth_chainId"), 1, "null"),
            ("Null id in batch is a request", CreateBatchRequest(notification, CreateRequest("null", "eth_chainId")), 2, "[null]"),
            ("Object without id or method is answered", """{"jsonrpc":"2.0"}""", 1, "<missing>"),
            ("Batch item without id or method is answered", CreateBatchRequest(notification, """{"jsonrpc":"2.0"}"""), 2, "[<missing>]"),
        ];

        foreach ((string name, string body, int dispatched, string answer) in cases)
        {
            foreach (RequestTransport transport in Enum.GetValues<RequestTransport>())
            {
                yield return new TestCaseData(body, transport, dispatched, answer).SetName($"{name} ({transport})");
            }
        }
    }

    /// <remarks>
    /// JSON-RPC 2.0 sections 4.1 and 6: a notification is executed but never answered, also inside a batch, and a
    /// batch of notifications only is answered with nothing. <paramref name="answer"/> lists the answered ids, with
    /// brackets for a batch.
    /// </remarks>
    [TestCaseSource(nameof(NotificationCases))]
    public async Task Notifications_are_executed_but_not_answered(string body, RequestTransport transport, int dispatched, string answer)
    {
        int calls = 0;
        IJsonRpcService service = CreateService(request =>
        {
            Interlocked.Increment(ref calls);
            return new JsonRpcSuccessResponse { Id = request.Id };
        });

        using CollectedJsonRpcResponses result = await ProcessAsync(CreateProcessor(service), Encoding.UTF8.GetBytes(body), transport);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.EqualTo(dispatched));
            Assert.That(string.Join(" ", result.Select(static r => r.IsCollection
                ? $"[{string.Join(",", r.BatchItems!.Select(static item => item.Id.ToString()))}]"
                : r.Response!.Id.ToString())), Is.EqualTo(answer));
        }
    }

    /// <remarks>
    /// The socket sink is shared by every batch of one WS/IPC message and resets its stop flag only when a batch
    /// response starts, which a leading notification defers.
    /// </remarks>
    [TestCase("eth_chainId", 1, TestName = "Response limit stop of a previous batch does not leak (sequential)")]
    [TestCase("eth_call", 4, TestName = "Response limit stop of a previous batch does not leak (concurrent)")]
    public async Task Response_limit_stop_of_a_previous_batch_does_not_leak(string method, int concurrency)
    {
        List<string> dispatched = [];
        IJsonRpcService service = CreateService(request =>
        {
            lock (dispatched) dispatched.Add(request.Id.ToString());
            return new JsonRpcSuccessResponse { Id = request.Id };
        });
        JsonRpcProcessor processor = CreateProcessor(service, new JsonRpcConfig { BatchProcessingConcurrency = concurrency, EthModuleConcurrentInstances = concurrency });
        JsonRpcContext context = new(RpcEndpoint.Ws);
        using MemoryMessageStream stream = new();
        using SocketSendLock sendLock = new();
        using SocketJsonRpcResponseSink<MemoryMessageStream> sink = new(stream, new NullJsonRpcLocalStats(), maxBatchResponseBodySize: 1, sendLock, context);
        string notification = $$"""{"jsonrpc":"2.0","method":"{{method}}","params":[]}""";

        await processor.ProcessAsync(
            CreateReader(CreateBatchRequest(CreateRequest("1", method), CreateRequest("2", method)) + CreateBatchRequest(notification, CreateRequest("3", method))),
            context,
            sink,
            new JsonRpcProcessingOptions(JsonRpcInputMode.MultipleDocuments));

        string[] messages = Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using JsonDocument secondBatch = JsonDocument.Parse(messages[^1]);
        JsonElement answer = secondBatch.RootElement.EnumerateArray().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(messages, Has.Length.EqualTo(2));
            Assert.That(dispatched, Does.Contain("3"));
            Assert.That(answer.GetProperty("id").GetInt32(), Is.EqualTo(3));
            Assert.That(answer.TryGetProperty("error", out _), Is.False, answer.GetRawText());
        }
    }

    [Test]
    public async Task Sink_processor_entry_point_propagates_stop_requested_to_inline_batch_processing()
    {
        IJsonRpcService service = CreateEchoService();
        JsonRpcProcessor processor = CreateProcessor(service);
        CollectingJsonRpcResponseSink sink = new() { StopAfterBatchItems = 1 };

        await ProcessAsync(processor,
            CreateBatchRequest(CreateRequest("1", "eth_getTransactionCount"), CreateRequest("2", "eth_blockNumber"), CreateRequest("3", "net_version")),
            CreateHttpContext(),
            sink);

        List<JsonRpcResponse> batchItems = sink.Responses[0].BatchItems!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(batchItems, Has.Count.EqualTo(3));
            Assert.That(batchItems[0], Is.TypeOf<JsonRpcSuccessResponse>());
            Assert.That(batchItems[1], Is.TypeOf<JsonRpcErrorResponse>());
            Assert.That(batchItems[2], Is.TypeOf<JsonRpcErrorResponse>());
            JsonRpcErrorResponse second = (JsonRpcErrorResponse)batchItems[1];
            JsonRpcErrorResponse third = (JsonRpcErrorResponse)batchItems[2];
            Assert.That(second.Id, Is.EqualTo(new JsonRpcId(2)));
            Assert.That(third.Id, Is.EqualTo(new JsonRpcId(3)));
        }
        await service.Received(1).SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Batch_rejects_non_array_params_without_aborting_other_items()
    {
        JsonRpcConfig config = new();
        RpcModuleProvider provider = new(new Testably.Abstractions.RealFileSystem(), config, new EthereumJsonSerializer(), LimboLogs.Instance);
        IEthRpcModule module = Substitute.For<IEthRpcModule>();
        module.eth_chainId().Returns(ResultWrapper<ulong>.Success(1));
        provider.Register(new SingletonModulePool<IEthRpcModule>(new SingletonFactory<IEthRpcModule>(module), true));
        using GCKeeper gcKeeper = new(NoGCStrategy.Instance, LimboLogs.Instance);
        JsonRpcProcessor processor = CreateProcessor(new JsonRpcService(provider, LimboLogs.Instance, config, gcKeeper), config);

        using CollectedJsonRpcResponses responses = await ProcessAsync(
            processor,
            CreateBatchRequest(
                CreateRequest("1", "eth_chainId", "{\"a\":1}"),
                CreateRequest("2", "eth_chainId", "[]")),
            CreateHttpContext());

        List<JsonRpcResponse> items = AssertOnlyResult(responses).BatchItems!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items, Has.Count.EqualTo(2));
            Assert.That(items[0], Is.TypeOf<JsonRpcErrorResponse>());
            Assert.That(((JsonRpcErrorResponse)items[0]).Error?.Code, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(((JsonRpcErrorResponse)items[0]).Error?.Message, Is.EqualTo("non-array args"));
            Assert.That(RpcTest.AssertSuccess<ulong>(items[1]), Is.EqualTo(1));
        }
        module.Received(1).eth_chainId();
    }

    [Test]
    public async Task Batch_executes_consecutive_calls_concurrently_and_answers_in_order()
    {
        List<string> events = [];
        TaskCompletionSource firstRunStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int firstRunStartedCount = 0;
        IJsonRpcService service = CreateAsyncService(async request =>
        {
            string id = request.Id.ToString();
            lock (events) events.Add($"start {id}");
            if (id is "1" or "2" or "3")
            {
                if (Interlocked.Increment(ref firstRunStartedCount) == 3) firstRunStarted.SetResult();
                await firstRunStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }

            lock (events) events.Add($"end {id}");
            return new JsonRpcSuccessResponse { Id = request.Id };
        });

        using CollectedJsonRpcResponses responses = await ProcessAsync(CreateProcessor(service, new JsonRpcConfig { BatchProcessingConcurrency = 4, EthModuleConcurrentInstances = 4 }),
            CreateBatchRequest(
                CreateRequest("1", "eth_call"), CreateRequest("2", "eth_estimateGas"), CreateRequest("3", "eth_createAccessList"),
                CreateRequest("4", "eth_sendRawTransaction"),
                CreateRequest("5", "eth_call"), CreateRequest("6", "eth_call")),
            CreateHttpContext());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AssertBatchResponse(responses, 6).BatchItems!.Select(static r => r.Id.ToString()), Is.EqualTo(new[] { "1", "2", "3", "4", "5", "6" }));
            Assert.That(events.IndexOf("start 4"), Is.GreaterThan(new[] { "end 1", "end 2", "end 3" }.Max(events.IndexOf)));
            Assert.That(new[] { "start 5", "start 6" }.Min(events.IndexOf), Is.GreaterThan(events.IndexOf("end 4")));
        }
    }

    [Test]
    public async Task Batch_executes_trace_calls_concurrently_only_with_a_native_tracer()
    {
        List<string> events = [];
        TaskCompletionSource bothNativeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int nativeStartedCount = 0;
        IJsonRpcService service = CreateAsyncService(async request =>
        {
            string id = request.Id.ToString();
            lock (events) events.Add($"start {id}");
            if (id is "1" or "2")
            {
                if (Interlocked.Increment(ref nativeStartedCount) == 2) bothNativeStarted.SetResult();
                await bothNativeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }

            lock (events) events.Add($"end {id}");
            return new JsonRpcSuccessResponse { Id = request.Id };
        });

        using CollectedJsonRpcResponses responses = await ProcessAsync(CreateProcessor(service, new JsonRpcConfig { BatchProcessingConcurrency = 4, EthModuleConcurrentInstances = 4, DebugModuleConcurrentInstances = 4 }),
            CreateBatchRequest(
                CreateRequest("1", "debug_traceCall", """[{},"latest",{"tracer":"prestateTracer"}]"""),
                CreateRequest("2", "debug_traceCall", """[{},"latest",{"tracer":"callTracer"}]"""),
                CreateRequest("3", "debug_traceCall", """[{},"latest"]"""),
                CreateRequest("4", "debug_traceCall", """[{},"latest",{"tracer":"{result:function(){return 1},fault:function(){}}"}]"""),
                CreateRequest("5", "debug_traceCall", """[{},"latest",{"tracer":"prestateTracer"}]"""),
                CreateRequest("6", "debug_traceCall", """[{},"latest",{"tracer":"\uD800"}]""")),
            CreateHttpContext());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AssertBatchResponse(responses, 6).BatchItems!.Select(static r => r.Id.ToString()), Is.EqualTo(new[] { "1", "2", "3", "4", "5", "6" }));
            Assert.That(events.IndexOf("start 2"), Is.LessThan(events.IndexOf("end 1")), "native traced calls overlap");
            Assert.That(events.IndexOf("start 3"), Is.GreaterThan(new[] { "end 1", "end 2" }.Max(events.IndexOf)), "a struct log trace may stream, so it runs alone");
            Assert.That(events.IndexOf("start 4"), Is.GreaterThan(events.IndexOf("end 3")), "a JavaScript tracer runs alone");
            Assert.That(events.IndexOf("start 5"), Is.GreaterThan(events.IndexOf("end 4")));
            Assert.That(events.IndexOf("start 6"), Is.GreaterThan(events.IndexOf("end 5")), "a tracer name that cannot be read runs alone");
        }
    }

    [Test]
    public async Task Batch_executes_buffered_transaction_traces_concurrently()
    {
        List<string> events = [];
        TaskCompletionSource allBufferedStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int bufferedStartedCount = 0;
        IJsonRpcService service = CreateAsyncService(async request =>
        {
            string id = request.Id.ToString();
            lock (events) events.Add($"start {id}");
            if (id is not "5")
            {
                if (Interlocked.Increment(ref bufferedStartedCount) == 4) allBufferedStarted.SetResult();
                await allBufferedStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }

            lock (events) events.Add($"end {id}");
            return new JsonRpcSuccessResponse { Id = request.Id };
        });

        using CollectedJsonRpcResponses responses = await ProcessAsync(CreateProcessor(service, new JsonRpcConfig
        {
            BatchProcessingConcurrency = 4,
            EthModuleConcurrentInstances = 4,
            DebugModuleConcurrentInstances = 4,
            TraceModuleConcurrentInstances = 4,
            EnableTracingStreamMode = false
        }),
            CreateBatchRequest(
                CreateRequest("1", "debug_traceTransaction", """["0x01",{"tracer":"callTracer"}]"""),
                CreateRequest("2", "trace_transaction", """["0x02"]"""),
                CreateRequest("3", "debug_traceTransaction", """["0x03",{"tracer":"prestateTracer"}]"""),
                CreateRequest("4", "trace_transaction", """["0x04",true]"""),
                CreateRequest("5", "debug_traceTransaction", """["0x05"]""")),
            CreateHttpContext());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AssertBatchResponse(responses, 5).BatchItems!.Select(static r => r.Id.ToString()), Is.EqualTo(new[] { "1", "2", "3", "4", "5" }));
            Assert.That(events.IndexOf("start 4"), Is.LessThan(events.IndexOf("end 1")), "buffered transaction traces overlap");
            Assert.That(events.IndexOf("start 5"), Is.GreaterThan(new[] { "end 1", "end 2", "end 3", "end 4" }.Max(events.IndexOf)), "a struct log trace may stream, so it runs alone");
        }
    }

    [Test]
    public async Task Batch_keeps_answering_after_a_trace_call_with_an_unreadable_option_name()
    {
        IJsonRpcService service = CreateEchoService();

        using CollectedJsonRpcResponses responses = await ProcessAsync(CreateProcessor(service, new JsonRpcConfig { BatchProcessingConcurrency = 4, EthModuleConcurrentInstances = 4, DebugModuleConcurrentInstances = 4 }),
            CreateBatchRequest(
                CreateRequest("1", "debug_traceCall", """[{},"latest",{"tracer":"callTracer","\uD800":null}]"""),
                CreateRequest("2", "eth_call")),
            CreateHttpContext());

        Assert.That(AssertBatchResponse(responses, 2).BatchItems!.Select(static r => r.Id.ToString()), Is.EqualTo(new[] { "1", "2" }));
        await service.Received(2).SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Batch_answers_concurrent_calls_after_stop_with_limit_error()
    {
        IJsonRpcService service = CreateEchoService();
        CollectingJsonRpcResponseSink sink = new() { StopAfterBatchItems = 1 };

        await ProcessAsync(CreateProcessor(service, new JsonRpcConfig { BatchProcessingConcurrency = 4, EthModuleConcurrentInstances = 4 }),
            CreateBatchRequest(CreateRequest("1", "eth_call"), CreateRequest("2", "eth_call"), CreateRequest("3", "eth_call"), CreateRequest("4", "eth_call"), CreateRequest("5", "eth_call")),
            CreateHttpContext(),
            sink);

        List<JsonRpcResponse> batchItems = sink.Responses[0].BatchItems!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(batchItems.Select(static r => r.Id.ToString()), Is.EqualTo(new[] { "1", "2", "3", "4", "5" }));
            Assert.That(batchItems[0], Is.TypeOf<JsonRpcSuccessResponse>());
            Assert.That(batchItems.Skip(1), Is.All.TypeOf<JsonRpcErrorResponse>());
        }
        // Items 2-4 were already executing when the sink stopped; the fifth never started.
        await service.Received(4).SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Batch_waits_for_started_calls_when_writing_fails()
    {
        int completed = 0;
        IJsonRpcService service = CreateAsyncService(async request =>
        {
            if (request.Id.ToString() != "1") await Task.Delay(50);
            _ = request.Params.ValueKind;
            Interlocked.Increment(ref completed);
            return new JsonRpcSuccessResponse { Id = request.Id };
        });
        CollectingJsonRpcResponseSink sink = new() { OnBatchItemWrite = static _ => throw new InvalidOperationException("write failed") };

        Assert.That(async () => await ProcessAsync(CreateProcessor(service, new JsonRpcConfig { BatchProcessingConcurrency = 4, EthModuleConcurrentInstances = 4 }),
                CreateBatchRequest(CreateRequest("1", "eth_call", "[1]"), CreateRequest("2", "eth_call", "[2]"), CreateRequest("3", "eth_call", "[3]")),
                CreateHttpContext(),
                sink),
            Throws.InvalidOperationException);
        Assert.That(completed, Is.EqualTo(3));
    }

    [TestCase(4, 4, false, 4, TestName = "Batch window fills up to its concurrency")]
    [TestCase(4, 2, false, 2, TestName = "Batch window is capped at the override environment pool")]
    [TestCase(1, 4, false, 1, TestName = "Batch concurrency of 1 executes sequentially")]
    [TestCase(4, 4, true, 2, TestName = "Batch window refills after an undecodable item")]
    public async Task Batch_bounds_concurrent_calls(int batchConcurrency, int ethModuleConcurrentInstances, bool undecodableItemInMiddle, int expectedMaxInFlight)
    {
        int inFlight = 0;
        int maxInFlight = 0;
        TaskCompletionSource expectedOverlapReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IJsonRpcService service = CreateAsyncService(async request =>
        {
            int current = Interlocked.Increment(ref inFlight);
            InterlockedEx.Max(ref maxInFlight, current);
            if (current == expectedMaxInFlight) expectedOverlapReached.TrySetResult();
            // The barrier makes reaching the expected overlap independent of thread pool timing; the delay keeps it open for calls beyond the bound.
            await expectedOverlapReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(100);
            Interlocked.Decrement(ref inFlight);
            return new JsonRpcSuccessResponse { Id = request.Id };
        });
        string[] items = undecodableItemInMiddle
            ? [CreateRequest("1", "eth_call"), CreateRequest("2", "eth_call"), "42", CreateRequest("3", "eth_call"), CreateRequest("4", "eth_call")]
            : [CreateRequest("1", "eth_call"), CreateRequest("2", "eth_call"), CreateRequest("3", "eth_call"), CreateRequest("4", "eth_call")];
        string[] expectedIds = undecodableItemInMiddle ? ["1", "2", "<missing>", "3", "4"] : ["1", "2", "3", "4"];

        using CollectedJsonRpcResponses responses = await ProcessAsync(
            CreateProcessor(service, new JsonRpcConfig { BatchProcessingConcurrency = batchConcurrency, EthModuleConcurrentInstances = ethModuleConcurrentInstances }),
            CreateBatchRequest(items),
            CreateHttpContext());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AssertOnlyResult(responses).BatchItems!.Select(static r => r.Id.ToString()), Is.EqualTo(expectedIds));
            Assert.That(maxInFlight, Is.EqualTo(expectedMaxInFlight));
        }
    }

    [Test]
    public async Task Sink_processor_entry_point_writes_to_sink()
    {
        CollectingJsonRpcResponseSink sink = new();
        JsonRpcProcessor processor = CreateFixtureProcessor();

        await ProcessAsync(processor, CreateTransactionCountRequest("67", paramsJson: "[]"), CreateHttpContext(), sink);

        Assert.That(AssertSingleResponse(sink.Responses).Response!.Id, Is.EqualTo(new JsonRpcId(67)));
    }

    [Test]
    public async Task Sink_processor_entry_point_reads_params_through_envelope_reader()
    {
        bool inspected = false;
        IJsonRpcService service = CreateService(request =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request.Params.ValueKind, Is.EqualTo(JsonValueKind.Array));
                Assert.That(request.Params[0].GetProperty("a").GetInt32(), Is.EqualTo(2));
            }
            inspected = true;
            return new JsonRpcSuccessResponse { Id = request.Id };
        });

        JsonRpcProcessor processor = CreateProcessor(service);
        CollectingJsonRpcResponseSink sink = new();

        await ProcessAsync(processor, " \r\n" + CreateTransactionCountRequest("67", paramsJson: "[{\"a\":2}]") + "\t ", CreateHttpContext(), sink);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inspected, Is.True);
            Assert.That(AssertSingleResponse(sink.Responses).Response!.Id, Is.EqualTo(new JsonRpcId(67)));
        }
    }

    private static PipeReader CreateReader(string request) =>
        PipeReader.Create(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(request)));

    private static string CreateRequest(string idJson, string method, string paramsJson = "[]") => $$"""{"id":{{idJson}},"jsonrpc":"2.0","method":"{{method}}","params":{{paramsJson}}}""";

    private static string CreateBatchRequest(params string[] requests) => "[" + string.Join(",", requests) + "]";

    private static string CreateTransactionCountRequest(string idJson, string? paramsName = "params", string paramsJson = TransactionCountParamsJson) =>
        paramsName is null
            ? $$"""{"id":{{idJson}},"jsonrpc":"2.0","method":"eth_getTransactionCount"}"""
            : $$"""{"id":{{idJson}},"jsonrpc":"2.0","method":"eth_getTransactionCount","{{paramsName}}":{{paramsJson}}}""";

    private static string CreateTransactionCountBatchRequest(int count, bool omitLastParams = false)
    {
        string[] requests = new string[count];
        for (int i = 0; i < count; i++)
        {
            requests[i] = CreateTransactionCountRequest("67", omitLastParams && i == count - 1 ? null : "params");
        }

        return CreateBatchRequest(requests);
    }

    private static string CreateTransactionCountBatchRequest(params string[] paramsJsons)
    {
        string[] requests = new string[paramsJsons.Length];
        for (int i = 0; i < paramsJsons.Length; i++)
        {
            requests[i] = CreateTransactionCountRequest("67", paramsJson: paramsJsons[i]);
        }

        return CreateBatchRequest(requests);
    }

    private static ReadOnlySequence<byte> CreateSequence(string first, string second)
    {
        BufferSegment start = new(Encoding.UTF8.GetBytes(first));
        BufferSegment end = start.Append(Encoding.UTF8.GetBytes(second));
        return new ReadOnlySequence<byte>(start, 0, end, end.Memory.Length);
    }

    [Test]
    public void JsonRpcEnvelopeReader_reads_envelope_and_params_range([Values("engine_newPayloadV4", "eth_call")] string methodName)
    {
        JsonRpcEnvelope envelope = ReadEnvelope($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{methodName}\",\"params\":[1,{{\"a\":2}}],\"extra\":{{\"ignored\":true}}}}", out byte[] body);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(envelope.JsonRpc, Is.EqualTo("2.0"));
            Assert.That(envelope.Id, Is.EqualTo(new JsonRpcId(1)));
            string? knownMethodName = TryGetKnownMethodName(methodName);
            Assert.That(knownMethodName, Is.Not.Null);
            Assert.That(envelope.Method, Is.SameAs(knownMethodName));
            Assert.That(envelope.HasParams, Is.True);
            Assert.That(envelope.ParamsKind, Is.EqualTo(JsonValueKind.Array));
            Assert.That(Encoding.UTF8.GetString(body, envelope.ParamsStart, envelope.ParamsLength), Is.EqualTo("[1,{\"a\":2}]"));
        }
    }

    [Test]
    public void JsonRpcEnvelopeReader_reads_matching_shape_from_json_element()
    {
        JsonRpcEnvelope envelope = ReadEnvelope(CreateRequest("\"\\u0041\\n\"", "engine_newPayloadV4", "[{\"a\":2}]"), out byte[] body);
        using JsonDocument document = JsonDocument.Parse(body);

        JsonRpcEnvelope elementEnvelope = JsonRpcEnvelopeReader.Read(document.RootElement, out JsonElement paramsElement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(elementEnvelope.JsonRpc, Is.EqualTo(envelope.JsonRpc));
            Assert.That(elementEnvelope.Id, Is.EqualTo(envelope.Id));
            Assert.That(elementEnvelope.Method, Is.SameAs(envelope.Method));
            Assert.That(elementEnvelope.HasParams, Is.EqualTo(envelope.HasParams));
            Assert.That(elementEnvelope.ParamsKind, Is.EqualTo(envelope.ParamsKind));
            Assert.That(paramsElement.ValueKind, Is.EqualTo(JsonValueKind.Array));
        }
    }

    [Test]
    public void JsonRpcEnvelopeReader_reads_unknown_method_and_missing_params()
    {
        JsonRpcEnvelope envelope = ReadEnvelope("{\"id\":12345678901234567890,\"method\":\"eth_unknown\"}", out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(envelope.Id, Is.EqualTo(new JsonRpcId(decimal.Parse("12345678901234567890"))));
            Assert.That(envelope.Method, Is.EqualTo("eth_unknown"));
            Assert.That(envelope.HasParams, Is.False);
            Assert.That(envelope.ParamsKind, Is.EqualTo(JsonValueKind.Undefined));
        }
    }

    [Test]
    public void JsonRpcEnvelopeReader_echoes_validated_raw_string_id_token()
    {
        JsonRpcEnvelope envelope = ReadEnvelope("{\"id\":\"\\u0041\\n\",\"method\":\"eth_blockNumber\"}", out _);

        JsonRpcId expectedId = new("A\n");
        Assert.That(envelope.Id, Is.EqualTo(expectedId));
        Assert.That(envelope.Id.GetHashCode(), Is.EqualTo(expectedId.GetHashCode()));
        object? firstObjectId = envelope.Id.ToObject();
        Assert.That(envelope.Id.ToObject(), Is.SameAs(firstObjectId));

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            envelope.Id.WriteTo(writer);
        }

        Assert.That(Encoding.UTF8.GetString(buffer.WrittenSpan), Is.EqualTo("\"\\u0041\\n\""));
    }

    [Test]
    public void JsonRpcEnvelopeReader_keeps_numeric_ids_typed_and_preserves_raw_decimal_token()
    {
        JsonRpcEnvelope envelope = ReadEnvelope("{\"id\":1e2,\"method\":\"eth_blockNumber\"}", out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(envelope.Id.TryGetDecimal(out decimal id), Is.True);
            Assert.That(id, Is.EqualTo(100m));
        }
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            envelope.Id.WriteTo(writer);
        }

        Assert.That(Encoding.UTF8.GetString(buffer.WrittenSpan), Is.EqualTo("1e2"));
    }

    [Test]
    public void JsonRpcEnvelopeReader_echoes_non_integral_numeric_id_token([Values("1.5", "1.0", "-0.0", "1e40", "1E-7")] string idJson)
    {
        JsonRpcEnvelope envelope = ReadEnvelope($"{{\"id\":{idJson},\"method\":\"eth_blockNumber\"}}", out byte[] body);
        using JsonDocument document = JsonDocument.Parse(body);
        JsonRpcEnvelope elementEnvelope = JsonRpcEnvelopeReader.Read(document.RootElement, out _);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            envelope.Id.WriteTo(writer);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Encoding.UTF8.GetString(buffer.WrittenSpan), Is.EqualTo(idJson));
            Assert.That(elementEnvelope.Id, Is.EqualTo(envelope.Id));
            Assert.That(elementEnvelope.Id.GetHashCode(), Is.EqualTo(envelope.Id.GetHashCode()));
        }
    }

    [Test]
    public void JsonRpcEnvelopeReader_returns_false_for_non_object_root()
    {
        JsonRpcEnvelopeReader reader = new(Encoding.UTF8.GetBytes("[{\"id\":1}]"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.TryRead(out JsonRpcEnvelope envelope), Is.False);
            Assert.That(envelope, Is.EqualTo(default(JsonRpcEnvelope)));
        }
    }

    private static JsonRpcEnvelope ReadEnvelope(string request, out byte[] body)
    {
        body = Encoding.UTF8.GetBytes(request);
        JsonRpcEnvelopeReader reader = new(body);
        Assert.That(reader.TryRead(out JsonRpcEnvelope envelope), Is.True);
        return envelope;
    }

    private static IJsonRpcService CreateEchoService() =>
        CreateService(static request => new JsonRpcSuccessResponse { Id = request.Id });

    [Test]
    public async Task Request_recorder_captures_payload([Values(RpcEndpoint.Http, RpcEndpoint.Ws, RpcEndpoint.IPC)] RpcEndpoint endpoint)
    {
        List<string> records = [];
        JsonRpcProcessor processor = CreateRecordingProcessor(RpcRecorderState.Request, records);

        string request = endpoint == RpcEndpoint.Http
            ? CreateRequest("1", "eth_blockNumber")
            : CreateRequest("1", "eth_blockNumber") + CreateRequest("2", "net_version");

        using CollectedJsonRpcResponses result = await ProcessAsync(processor, request, new JsonRpcContext(endpoint));

        Assert.That(records.Count(static record => record.Contains("\"method\":\"eth_blockNumber\"")), Is.EqualTo(1));
        if (endpoint != RpcEndpoint.Http)
        {
            Assert.That(records[0], Does.Contain("\"method\":\"net_version\""));
        }
    }

    [TestCase(false, 1)]
    [TestCase(true, 2)]
    public async Task Response_recorder_captures_responses(bool isBatch, int expectedRecordCount)
    {
        List<string> records = [];
        JsonRpcProcessor processor = CreateRecordingProcessor(RpcRecorderState.Response, records);
        string request = isBatch
            ? CreateBatchRequest(CreateRequest("1", "eth_blockNumber"), CreateRequest("2", "net_version"))
            : CreateRequest("1", "eth_blockNumber");

        using CollectedJsonRpcResponses result = await ProcessAsync(processor, request, CreateHttpContext());

        Assert.That(records, Has.Count.EqualTo(expectedRecordCount));
        Assert.That(records.Any(static record => record.Contains("eth_blockNumber")), Is.True);
        if (isBatch)
        {
            Assert.That(records.Any(static record => record.Contains("net_version")), Is.True);
        }
    }

    [Test]
    public async Task Response_recorder_does_not_run_a_deferred_result()
    {
        bool enumerated = false;
        IEnumerable<string> Result()
        {
            enumerated = true;
            yield return "result";
        }
        List<string> records = [];
        IJsonRpcService service = CreateService(_ => ResultWrapper<IEnumerable<string>>.Deferred(Result()));
        JsonRpcProcessor processor = CreateProcessor(service, CreateRecorderConfig(RpcRecorderState.Response), CreateRecordingFileSystem(records));

        using CollectedJsonRpcResponses result = await ProcessAsync(processor, CreateRequest("1", "debug_traceCallMany"), CreateHttpContext());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(records, Has.One.Contains("response omitted"));
            Assert.That(enumerated, Is.False);
        }
    }

    [TestCase(false, TestName = "Single request")]
    [TestCase(true, TestName = "Batch request")]
    public async Task Params_document_is_disposed_after_sink_write(bool isBatch)
    {
        JsonElement capturedParams = default;
        IJsonRpcService service = CreateService(capturedRequest =>
        {
            capturedParams = capturedRequest.Params;
            return new JsonRpcSuccessResponse { Id = capturedRequest.Id };
        });
        CollectingJsonRpcResponseSink sink = isBatch
            ? new() { OnEndBatch = () => Assert.That(capturedParams.ValueKind, Is.EqualTo(JsonValueKind.Array)) }
            : new() { OnSingleWrite = (_, _) => Assert.That(capturedParams.ValueKind, Is.EqualTo(JsonValueKind.Array)) };
        JsonRpcProcessor processor = CreateProcessor(service);
        string request = isBatch
            ? CreateBatchRequest(CreateRequest("1", "eth_blockNumber", "[1]"), CreateRequest("2", "net_version", "[2]"))
            : CreateRequest("1", "eth_blockNumber", "[{\"a\":1}]");

        await ProcessAsync(processor, request, CreateHttpContext(), sink);

        Action readAfterProcessing = () => _ = capturedParams.ValueKind;
        Assert.That(readAfterProcessing, Throws.TypeOf<ObjectDisposedException>());
    }

    [Test]
    public async Task Response_disposables_run_after_sink_write()
    {
        bool disposed = false;
        bool disposedDuringWrite = true;
        IJsonRpcService service = CreateService(capturedRequest => new JsonRpcSuccessResponse(() => disposed = true) { Id = capturedRequest.Id });
        CollectingJsonRpcResponseSink sink = new()
        {
            OnSingleWrite = (_, _) => disposedDuringWrite = disposed
        };
        JsonRpcProcessor processor = CreateProcessor(service);

        await ProcessAsync(processor, CreateRequest("1", "eth_blockNumber"), CreateHttpContext(), sink);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(disposedDuringWrite, Is.False);
            Assert.That(disposed, Is.True);
        }
    }

    private static IJsonRpcService CreateAsyncService(Func<JsonRpcRequest, Task<JsonRpcResponse>> responseFactory)
    {
        IJsonRpcService service = CreateEchoService();
        service.SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => new ValueTask<JsonRpcResponse>(responseFactory(callInfo.Arg<JsonRpcRequest>())));
        return service;
    }

    private static IJsonRpcService CreateService(Func<JsonRpcRequest, JsonRpcResponse> responseFactory, JsonRpcErrorResponse? errorResponse = null)
    {
        IJsonRpcService service = Substitute.For<IJsonRpcService>();
        service.SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => responseFactory(callInfo.Arg<JsonRpcRequest>()));
        if (errorResponse is not null)
        {
            service.GetErrorResponse(0, null!).ReturnsForAnyArgs(errorResponse);
            service.GetErrorResponse(0, null!, Arg.Any<JsonRpcId>(), null).ReturnsForAnyArgs(errorResponse);
            return service;
        }

        service.GetErrorResponse(Arg.Any<int>(), Arg.Any<string>())
            .Returns(static ci => new JsonRpcErrorResponse { Error = new Error { Code = ci.ArgAt<int>(0), Message = ci.ArgAt<string>(1) } });
        service.GetErrorResponse(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<JsonRpcId>(), Arg.Any<string?>())
            .Returns(static ci => new JsonRpcErrorResponse
            {
                Id = ci.ArgAt<JsonRpcId>(2),
                Error = new Error { Code = ci.ArgAt<int>(0), Message = ci.ArgAt<string>(1) }
            });
        return service;
    }

    private static JsonRpcProcessor CreateShutdownProcessor(out IJsonRpcService service)
    {
        JsonRpcErrorResponse shutdownResponse = new() { Error = new Error { Code = ErrorCodes.ResourceUnavailable, Message = "Shutting down" } };
        service = CreateService(static request => new JsonRpcSuccessResponse { Id = request.Id }, shutdownResponse);

        IProcessExitSource processExitSource = Substitute.For<IProcessExitSource>();
        processExitSource.Token.Returns(new CancellationToken(canceled: true));
        return CreateProcessor(service, processExitSource: processExitSource);
    }

    private static JsonRpcConfig CreateRecorderConfig(RpcRecorderState recorderState) =>
        new()
        {
            RpcRecorderState = recorderState,
            RpcRecorderBaseFilePath = "rpc.{counter}.txt"
        };

    private static JsonRpcProcessor CreateRecordingProcessor(RpcRecorderState recorderState, List<string> records) =>
        CreateProcessor(CreateEchoService(), CreateRecorderConfig(recorderState), CreateRecordingFileSystem(records));

    private static IFileSystem CreateRecordingFileSystem(List<string> records)
    {
        IFile file = Substitute.For<IFile>();
        file.Create(Arg.Any<string>()).Returns((FileSystemStream)null!);
        file.When(static file => file.AppendAllText(Arg.Any<string>(), Arg.Any<string>()))
            .Do(callInfo => records.Add(callInfo.ArgAt<string>(1)));

        IFileSystem fileSystem = Substitute.For<IFileSystem>();
        fileSystem.File.Returns(file);
        return fileSystem;
    }

    private CollectedJsonRpcResult AssertBatchResponse(CollectedJsonRpcResult result, int expectedCount, bool returnErrors = false)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Response, Is.Null);
            Assert.That(result.BatchItems, Is.Not.Null);
        }
        Assert.That(result.BatchItems, Has.Count.EqualTo(expectedCount));
        if (expectedCount != 0)
        {
            foreach (JsonRpcResponse response in result.BatchItems)
            {
                AssertResponseTypeMatchesFixtureMode(response, returnErrors);
            }
        }

        Assert.That(result.BatchItems, Does.Not.Contain(_errorResponse));
        return result;
    }

    private CollectedJsonRpcResult AssertBatchResponse(CollectedJsonRpcResponses responses, int expectedCount, bool returnErrors = false) =>
        AssertBatchResponse(AssertOnlyResult(responses), expectedCount, returnErrors);

    private static void AssertResponseTypeMatchesFixtureMode(JsonRpcResponse response, bool returnErrors) =>
        Assert.That(response, Is.TypeOf(returnErrors ? typeof(JsonRpcErrorResponse) : typeof(JsonRpcSuccessResponse)));

    private CollectedJsonRpcResult AssertSingleResponse(CollectedJsonRpcResult result, bool shouldBeParseError = false)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Response, Is.Not.Null);
            Assert.That(result.BatchItems, Is.Null);
            Assert.That(ReferenceEquals(result.Response, _errorResponse), Is.EqualTo(shouldBeParseError));
        }
        return result;
    }

    private CollectedJsonRpcResult AssertSingleResponse(CollectedJsonRpcResponses responses, bool shouldBeParseError = false) =>
        AssertSingleResponse(AssertOnlyResult(responses), shouldBeParseError);

    private static CollectedJsonRpcResult AssertOnlyResult(CollectedJsonRpcResponses responses)
    {
        Assert.That(responses, Has.Count.EqualTo(1));
        return responses[0];
    }

    [TestCaseSource(nameof(JsonRpcIdCases))]
    public async Task Can_process_ids(string idJson, JsonRpcId expectedId)
    {
        using CollectedJsonRpcResponses result = await ProcessAsync(CreateTransactionCountRequest(idJson));
        Assert.That(AssertSingleResponse(result).Response!.Id, Is.EqualTo(expectedId));

        using CollectedJsonRpcResponses batchResult = await ProcessAsync(CreateBatchRequest(CreateTransactionCountRequest("1"), CreateTransactionCountRequest(idJson)));
        Assert.That(AssertBatchResponse(batchResult, 2).BatchItems![1].Id, Is.EqualTo(expectedId));
    }

    [Test]
    public async Task Can_process_uppercase_params([Values] bool returnErrors)
    {
        using CollectedJsonRpcResponses result = await ProcessAsync(CreateTransactionCountRequest("67", "Params"), returnErrors: returnErrors);
        JsonRpcResponse response = AssertSingleResponse(result).Response!;
        Assert.That(response.Id, Is.EqualTo(new JsonRpcId(67)));
        AssertResponseTypeMatchesFixtureMode(response, returnErrors);
    }

    [TestCase(TransactionCountObjectParamsJson, TransactionCountObjectParamsJson, false, TestName = "Nested object params")]
    [TestCase(TransactionCountNestedArrayParamsJson, TransactionCountNestedArrayWithValueParamsJson, false, TestName = "Nested array params")]
    [TestCase(TransactionCountAddressParamJson, TransactionCountBlockParamJson, false, TestName = "Value params")]
    [TestCase(TransactionCountInvalidObjectParamsJson, TransactionCountInvalidObjectParamsJson, true, TestName = "Invalid object params")]
    public async Task Can_process_batch_request_with_nonstandard_params(string firstParamsJson, string secondParamsJson, bool expectSingleError)
    {
        using CollectedJsonRpcResponses result = await ProcessAsync(CreateTransactionCountBatchRequest(firstParamsJson, secondParamsJson));
        if (!expectSingleError)
        {
            AssertBatchResponse(result, 2);
            return;
        }

        Assert.That(AssertOnlyResult(result).Response, Is.TypeOf<JsonRpcErrorResponse>());
    }

    [TestCase(false, TestName = "All params present")]
    [TestCase(true, TestName = "Last params omitted")]
    public async Task Can_process_batch_request(bool omitLastParams)
    {
        using CollectedJsonRpcResponses result = await ProcessAsync(CreateTransactionCountBatchRequest(4, omitLastParams));
        AssertBatchResponse(result, 4);
    }

    [TestCaseSource(nameof(MalformedBatchItemCases))]
    public async Task Malformed_batch_item_returns_invalid_request_and_does_not_stop_batch(
        string malformedItem,
        int malformedIndex,
        bool segmentedInput)
    {
        IJsonRpcService service = CreateEchoService();
        JsonRpcProcessor processor = CreateProcessor(service);
        List<string> requests =
        [
            CreateRequest("1", "eth_blockNumber"),
            CreateRequest("2", "eth_chainId")
        ];
        requests.Insert(malformedIndex, malformedItem);
        string request = CreateBatchRequest([.. requests]);
        PipeReader reader = CreateReader(request, segmentedInput);

        using CollectedJsonRpcResponses result = await ProcessAsync(processor, reader, CreateHttpContext());

        List<JsonRpcResponse> responses = AssertOnlyResult(result).BatchItems!;
        Assert.That(responses, Has.Count.EqualTo(3));
        int expectedId = 1;
        for (int i = 0; i < responses.Count; i++)
        {
            if (i == malformedIndex)
            {
                Assert.That(responses[i], Is.TypeOf<JsonRpcErrorResponse>());
                JsonRpcErrorResponse errorResponse = (JsonRpcErrorResponse)responses[i];
                Assert.That(errorResponse.Error!.Code, Is.EqualTo(ErrorCodes.InvalidRequest));
                continue;
            }

            Assert.That(responses[i], Is.TypeOf<JsonRpcSuccessResponse>());
            Assert.That(responses[i].Id, Is.EqualTo(new JsonRpcId(expectedId++)));
        }

        await service.Received(2).SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Invalid_batch_item_precedes_response_limit([Values] bool segmentedInput)
    {
        IJsonRpcService service = CreateEchoService();
        JsonRpcProcessor processor = CreateProcessor(service);
        CollectingJsonRpcResponseSink sink = new() { StopAfterBatchItems = 1 };
        string request = CreateBatchRequest(
            CreateRequest("1", "eth_blockNumber"),
            "1",
            CreateRequest("2", "eth_chainId"));

        using CollectedJsonRpcResponses result = await ProcessAsync(
            processor,
            CreateReader(request, segmentedInput),
            CreateHttpContext(),
            sink);

        List<JsonRpcResponse> responses = AssertOnlyResult(result).BatchItems!;
        Assert.That(responses, Has.Count.EqualTo(3));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(responses[0], Is.TypeOf<JsonRpcSuccessResponse>());
            Assert.That(responses[1], Is.TypeOf<JsonRpcErrorResponse>());
            Assert.That(responses[2], Is.TypeOf<JsonRpcErrorResponse>());
        }
        JsonRpcErrorResponse invalidRequest = (JsonRpcErrorResponse)responses[1];
        JsonRpcErrorResponse limitExceeded = (JsonRpcErrorResponse)responses[2];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(responses[0].Id, Is.EqualTo(new JsonRpcId(1)));
            Assert.That(invalidRequest.Error!.Code, Is.EqualTo(ErrorCodes.InvalidRequest));
            Assert.That(limitExceeded.Id, Is.EqualTo(new JsonRpcId(2)));
            Assert.That(limitExceeded.Error!.Code, Is.EqualTo(ErrorCodes.LimitExceeded));
        }

        await service.Received(1).SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Empty_batch_returns_invalid_request([Values] bool segmentedInput, [Values] bool isAuthenticated)
    {
        IJsonRpcService service = CreateEchoService();
        JsonRpcProcessor processor = CreateProcessor(service);
        JsonRpcContext context = isAuthenticated
            ? new JsonRpcContext(RpcEndpoint.Http, url: new JsonRpcUrl(string.Empty, string.Empty, 0, RpcEndpoint.Http, true, []))
            : CreateHttpContext();

        using CollectedJsonRpcResponses result = await ProcessAsync(
            processor,
            CreateReader("[]", segmentedInput),
            context);

        CollectedJsonRpcResult response = AssertOnlyResult(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Response, Is.TypeOf<JsonRpcErrorResponse>());
            Assert.That(response.BatchItems, Is.Null);
        }
        JsonRpcErrorResponse errorResponse = (JsonRpcErrorResponse)response.Response!;
        Assert.That(errorResponse.Error!.Code, Is.EqualTo(ErrorCodes.InvalidRequest));
        await service.DidNotReceive().SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), Arg.Any<CancellationToken>());
    }

    [TestCaseSource(nameof(MultipleDocumentRequestCases))]
    public async Task Can_process_multiple_document_requests(string request, bool secondIsBatch, bool secondIsParseError)
    {
        using CollectedJsonRpcResponses result = await ProcessAsync(request, new JsonRpcContext(RpcEndpoint.Ws));
        Assert.That(result, Has.Count.EqualTo(2));
        AssertSingleResponse(result[0]);
        if (secondIsBatch)
        {
            AssertBatchResponse(result[1], 2);
        }
        else
        {
            AssertSingleResponse(result[1], secondIsParseError);
        }
    }

    private static IEnumerable<TestCaseData> MultipleDocumentMessageCases()
    {
        string first = CreateRequest("1", "eth_blockNumber");
        string second = CreateRequest("2", "eth_chainId");
        (string name, string message)[] cases =
        [
            ("Two requests", first + "\r\n" + second),
            ("Adjacent requests", first + second),
            ("Request and batch", first + CreateBatchRequest(second, CreateRequest("3", "net_version"))),
            ("Adjacent batches", CreateBatchRequest(first, second) + CreateBatchRequest(second)),
            ("Nested array batch item", CreateBatchRequest(first, CreateBatchRequest(second), second) + first),
            ("Surrounding whitespace", " \r\n\t" + first + " \n " + second + " \r\n\t"),
            ("Whitespace only", " \r\n\t"),
            ("Second request truncated", first + second[..^1]),
            ("Second request invalid", first + "{aaa}" + second),
            ("First request invalid", "{aaa}" + first),
            ("Garbage after request", first + " garbage"),
            ("Primitives between requests", first + " 1 \"x\" null " + second),
            ("Fractional id between requests", first + """{"jsonrpc":"2.0","id":1.5,"method":"eth_chainId","params":[]}""" + second),
            ("Object id between requests", first + """{"jsonrpc":"2.0","id":{"a":1},"method":"eth_chainId","params":[]}""" + second),
            ("Empty batch between requests", first + "[]" + second),
            ("Batch with malformed item", CreateBatchRequest(first, "1", second) + first),
            ("Empty object", "{}" + first),
        ];

        foreach ((string name, string message) in cases)
        {
            yield return new TestCaseData(message).SetName(name);
        }
    }

    /// <remarks>
    /// A complete socket message is answered straight from its bytes, while a segmented one still goes through the
    /// incremental parser; the two must agree on every response, their order, and which requests are dispatched.
    /// </remarks>
    [TestCaseSource(nameof(MultipleDocumentMessageCases))]
    public async Task Multiple_document_message_is_answered_alike_from_memory_and_incrementally(string message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message);

        (string Outcome, bool AllParamsRaw) fromMemory = await DescribeMultipleDocumentProcessingAsync(bytes, RequestTransport.WsPipe);
        (string Outcome, bool AllParamsRaw) incremental = await DescribeMultipleDocumentProcessingAsync(bytes, RequestTransport.WsSegmentedPipe);
        (string Outcome, bool AllParamsRaw) socket = await DescribeMultipleDocumentProcessingAsync(bytes, RequestTransport.WsMemory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fromMemory.Outcome, Is.EqualTo(incremental.Outcome));
            Assert.That(fromMemory.AllParamsRaw, Is.True, "a complete message must not be parsed into a document");
            Assert.That(socket.Outcome, Is.EqualTo(incremental.Outcome), "the socket entry point must answer as the incremental parser does");
            Assert.That(socket.AllParamsRaw, Is.True, "a socket message is complete, so it must not be parsed into a document");
        }
    }

    /// <remarks>
    /// The unauthenticated read timeout is only observed by reads that can wait for data. A pipe over an in-memory
    /// message never waits and ignores the token, so an expired timeout does not cut the message short on either path.
    /// The timeout never fires on its own; the first dispatch expires it, so both paths see it expire at the same point.
    /// Non-parallelizable because the planted timeout source sits in the process-wide pool until this request rents it.
    /// </remarks>
    [Test]
    [NonParallelizable]
    public async Task Timeout_expiring_mid_message_is_handled_alike_from_memory_and_incrementally([Values] bool isAuthenticated)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(
            CreateRequest("1", "eth_blockNumber") + "\n" + CreateRequest("2", "eth_chainId") + "\n" + CreateRequest("3", "net_version") + "\n");
        JsonRpcConfig config = new() { Timeout = Timeout.Infinite };

        (string fromMemory, int memoryTimeoutReturns) = await ProcessExpiringAtFirstDispatchAsync(RequestTransport.WsPipe);
        (string incremental, int incrementalTimeoutReturns) = await ProcessExpiringAtFirstDispatchAsync(RequestTransport.WsSegmentedPipe);
        (string socket, int socketTimeoutReturns) = await ProcessExpiringAtFirstDispatchAsync(RequestTransport.WsMemory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fromMemory, Is.EqualTo(incremental));
            Assert.That(socket, Is.EqualTo(incremental), "the socket entry point must answer every request of the message");
            Assert.That(socketTimeoutReturns, Is.Zero, "a complete socket message must not rent a read timeout");
            Assert.That(fromMemory, Does.Contain("dispatched: eth_blockNumber #1 | eth_chainId #2 | net_version #3; thrown: nothing"));
            // An expired source cannot be reset, so returning it disposes it: that proves the request used the planted one.
            Assert.That(memoryTimeoutReturns, Is.EqualTo(isAuthenticated ? 0 : 1));
            Assert.That(incrementalTimeoutReturns, Is.EqualTo(isAuthenticated ? 0 : 1));
        }

        async Task<(string Outcome, int TimeoutDisposals)> ProcessExpiringAtFirstDispatchAsync(RequestTransport transport)
        {
            if (isAuthenticated)
            {
                (string authenticatedOutcome, _) = await DescribeMultipleDocumentProcessingAsync(bytes, transport, config, isAuthenticated);
                return (authenticatedOutcome, 0);
            }

            TimeoutTestHelper.TrackingCancellationTokenSource timeout = TimeoutTestHelper.RentTrackingTimeoutSourceForNextRequest();
            try
            {
                (string outcome, _) = await DescribeMultipleDocumentProcessingAsync(bytes, transport, config, isAuthenticated, request =>
                {
                    if (request.Method == "eth_blockNumber") timeout.Cancel();
                });
                return (outcome, timeout.DisposeCount);
            }
            finally
            {
                TimeoutTestHelper.DisposeIfNotAlreadyObserved(timeout);
            }
        }
    }

    /// <summary>Describes the responses, dispatched requests and any exception of processing one multi-document message.</summary>
    private static async ValueTask<(string Outcome, bool AllParamsRaw)> DescribeMultipleDocumentProcessingAsync(
        byte[] message,
        RequestTransport transport,
        JsonRpcConfig? config = null,
        bool isAuthenticated = false,
        Action<JsonRpcRequest>? onDispatch = null)
    {
        List<string> dispatched = [];
        bool allParamsRaw = true;
        IJsonRpcService service = CreateService(request =>
        {
            dispatched.Add($"{request.Method} #{request.Id}");
            allParamsRaw &= request.ParamsKind == JsonValueKind.Undefined || !request.ParamsUtf8.IsEmpty;
            onDispatch?.Invoke(request);
            return new JsonRpcSuccessResponse { Id = request.Id };
        });

        CollectingJsonRpcResponseSink sink = new();
        JsonRpcContext context = CreateContext(transport, isAuthenticated);
        string thrown = "nothing";
        try
        {
            await ProcessAsync(CreateProcessor(service, config), message, transport, sink, context);
        }
        catch (Exception e)
        {
            thrown = e.GetType().Name;
        }

        using CollectedJsonRpcResponses result = sink.Responses;
        IEnumerable<string> responses = result
            .Select(static r => r.BatchItems is null ? Describe(r.Response!) : $"[{string.Join(", ", r.BatchItems.Select(Describe))}]");
        return ($"responses: {string.Join(" | ", responses)}; dispatched: {string.Join(" | ", dispatched)}; thrown: {thrown}", allParamsRaw);

        static string Describe(JsonRpcResponse response) =>
            response is JsonRpcErrorResponse error ? $"error {error.Error!.Code} #{response.Id}" : $"success #{response.Id}";
    }

    /// <remarks>
    /// <paramref name="transport"/> picks the entry point, and with it the batch item source the limit is enforced
    /// from: an HTTP body arrives as one complete document and takes the raw-bytes path - over the
    /// <see cref="ReadOnlyMemory{T}"/> overload production HTTP calls as well as over a pipe. A complete WS message is
    /// split into its documents and takes the same raw-bytes path, while a segmented one goes through the incremental
    /// parser and the parsed-document path.
    /// </remarks>
    [Test]
    public async Task Batch_size_limit_respects_authentication(
        [Values] bool isAuthenticated,
        [Values] RequestTransport transport,
        [Values(1, 2)] int maxBatchSize)
    {
        IJsonRpcService service = CreateEchoService();
        JsonRpcProcessor processor = CreateProcessor(service, new JsonRpcConfig { MaxBatchSize = maxBatchSize });
        JsonRpcContext context = CreateContext(transport, isAuthenticated);
        string request = CreateTransactionCountBatchRequest(TransactionCountNestedArrayParamsJson, TransactionCountNestedArrayParamsJson);

        using CollectedJsonRpcResponses result = await ProcessAsync(
            processor, Encoding.UTF8.GetBytes(request), transport, context: context);

        CollectedJsonRpcResult response = AssertOnlyResult(result);
        if (!isAuthenticated && maxBatchSize < 2)
        {
            Assert.That(response.Response, Is.TypeOf<JsonRpcErrorResponse>());
            JsonRpcErrorResponse errorResponse = (JsonRpcErrorResponse)response.Response!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(errorResponse.Error!.Code, Is.EqualTo(ErrorCodes.LimitExceeded));
                Assert.That(response.BatchItems, Is.Null);
            }
            await service.DidNotReceive().SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), Arg.Any<CancellationToken>());
            return;
        }

        Assert.That(response.Response, Is.Null);
        List<JsonRpcResponse> batchItems = response.BatchItems!;
        Assert.That(batchItems, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(batchItems[0].Id, Is.EqualTo(new JsonRpcId(67)));
            Assert.That(batchItems[1].Id, Is.EqualTo(new JsonRpcId(67)));
        }
        await service.Received(2).SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), Arg.Any<CancellationToken>());
    }

    /// <remarks>Three batched calls run both inline and in the concurrent batch window.</remarks>
    [Test]
    public async Task Dispatch_passes_the_transport_token_to_the_service([Values] RequestTransport transport, [Values(1, 3)] int requestCount)
    {
        IJsonRpcService service = CreateEchoService();
        JsonRpcProcessor processor = CreateProcessor(service, new JsonRpcConfig { BatchProcessingConcurrency = 4, EthModuleConcurrentInstances = 4 });
        string[] requests = [.. Enumerable.Range(1, requestCount).Select(static id => CreateRequest(id.ToString(), "eth_call"))];
        using CancellationTokenSource transportAbort = new();

        using CollectedJsonRpcResponses result = await ProcessAsync(processor,
            Encoding.UTF8.GetBytes(requestCount == 1 ? requests[0] : CreateBatchRequest(requests)), transport, cancellationToken: transportAbort.Token);

        await service.Received(requestCount).SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), transportAbort.Token);
    }

    [Test]
    public async Task Can_process_batch_request_with_result_limit([Values(false, true)] bool limit, [Values(false, true)] bool returnErrors)
    {
        CollectingJsonRpcResponseSink sink = new() { StopAfterBatchItems = limit ? 1 : int.MaxValue };
        using CollectedJsonRpcResponses result = await ProcessAsync(
            CreateFixtureProcessor(returnErrors: returnErrors),
            CreateTransactionCountBatchRequest(TransactionCountParamsJson, TransactionCountParamsJson),
            CreateHttpContext(),
            sink);
        CollectedJsonRpcResult response = AssertOnlyResult(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.IsCollection, Is.True);
            Assert.That(response.BatchItems, Is.Not.Null);
        }
        IReadOnlyList<JsonRpcResponse> batchItems = response.BatchItems!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(batchItems[0], Is.TypeOf(returnErrors ? typeof(JsonRpcErrorResponse) : typeof(JsonRpcSuccessResponse)));
            Assert.That(batchItems[1], Is.TypeOf(limit || returnErrors ? typeof(JsonRpcErrorResponse) : typeof(JsonRpcSuccessResponse)));
        }
    }

    [TestCase("invalid", true, null, TestName = "Invalid JSON")]
    [TestCase("", true, null, TestName = "Empty input")]
    [TestCase(" \r\n\t", true, null, TestName = "Whitespace-only input")]
    [TestCase("\"aaa\"", true, null, TestName = "String root")]
    [TestCase("null", true, null, TestName = "Null root")]
    [TestCase("{}", false, null, TestName = "Empty object")]
    [TestCase("[{},{},{}]", false, 3, TestName = "Array of empty requests")]
    public async Task Can_handle_request_shapes(string request, bool shouldBeParseError, int? expectedBatchItems)
    {
        using CollectedJsonRpcResponses result = await ProcessAsync(request);
        if (expectedBatchItems is null)
        {
            AssertSingleResponse(result, shouldBeParseError);
            return;
        }

        AssertBatchResponse(result, expectedBatchItems.Value);
    }

    public enum RequestTransport
    {
        HttpMemory,
        HttpPipe,
        WsPipe,

        /// <summary>A WS message split into one-byte segments, which keeps all of it on the incremental parser.</summary>
        WsSegmentedPipe,

        /// <summary>A WS message handed to the processor as bytes, as <c>JsonRpcSocketsClient</c> does, with no pipe in between.</summary>
        WsMemory
    }

    private static readonly byte[] _methodPrefixUtf8 = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"eth_");
    private static readonly byte[] _methodSuffixUtf8 = Encoding.UTF8.GetBytes("\",\"params\":[]}");

    private static byte[] CreateRequestWithRawMethodTail(params byte[] rawMethodTail) =>
        [.. _methodPrefixUtf8, .. rawMethodTail, .. _methodSuffixUtf8];

    private static IEnumerable<TestCaseData> MalformedMethodTextCases()
    {
        (string name, byte[] tail)[] cases =
        [
            ("Invalid UTF-8 continuation byte", [0xC3]),
            ("Overlong UTF-8 encoding", [0xC0, 0xAF]),
            ("Truncated 4-byte UTF-8 sequence", [0xF0, 0x9F]),
            ("Lone high surrogate escape", Encoding.ASCII.GetBytes("\\ud800")),
            ("Lone low surrogate escape", Encoding.ASCII.GetBytes("\\udc00")),
        ];

        foreach ((string name, byte[] tail) in cases)
        {
            foreach (RequestTransport transport in Enum.GetValues<RequestTransport>())
            {
                yield return new TestCaseData(CreateRequestWithRawMethodTail(tail), transport).SetName($"{name} ({transport})");
            }
        }
    }

    [TestCaseSource(nameof(MalformedMethodTextCases))]
    public async Task Malformed_utf8_or_utf16_in_method_name_is_a_parse_error(byte[] request, RequestTransport transport)
    {
        bool dispatched = false;
        IJsonRpcService service = CreateService(rpcRequest =>
        {
            dispatched = true;
            return new JsonRpcSuccessResponse { Id = rpcRequest.Id };
        });
        JsonRpcProcessor processor = CreateProcessor(service);

        using CollectedJsonRpcResponses result = await ProcessAsync(processor, request, transport);

        CollectedJsonRpcResult only = AssertOnlyResult(result);
#pragma warning disable NUnit2045 // The type assertion must pass before casting the result.
        Assert.That(only.BatchItems, Is.Null, "a malformed single request must produce a single framed error, not a batch");
#pragma warning restore NUnit2045
        Assert.That(only.Response, Is.TypeOf<JsonRpcErrorResponse>());
        Assert.That(((JsonRpcErrorResponse)only.Response!).Error!.Code, Is.EqualTo(ErrorCodes.ParseError));
        Assert.That(dispatched, Is.False, "a request that cannot be decoded must never reach the service");
    }

    private static IEnumerable<TestCaseData> NonObjectBatchElementCases()
    {
        (string name, byte[] request, int expectedItems, int validItemIndex)[] cases =
        [
            ("Null element", "[null]"u8.ToArray(), 1, -1),
            ("Array element", "[[]]"u8.ToArray(), 1, -1),
            ("Number element", "[1]"u8.ToArray(), 1, -1),
            ("String element", "[\"x\"]"u8.ToArray(), 1, -1),
            ("Null element followed by valid request", "[null,{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"eth_chainId\",\"params\":[]}]"u8.ToArray(), 2, 1),
            ("Object element with invalid UTF-8 method", [(byte)'[', .. CreateRequestWithRawMethodTail(0xC3), (byte)']'], 1, -1),
            ("Object element with array id", "[{\"jsonrpc\":\"2.0\",\"id\":[1],\"method\":\"eth_chainId\",\"params\":[]}]"u8.ToArray(), 1, -1),
            ("Object element with object id before nested params followed by valid request", "[{\"jsonrpc\":\"2.0\",\"id\":{\"a\":[1]},\"method\":\"eth_chainId\",\"params\":[[1],{\"a\":[2]}]},{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"eth_chainId\",\"params\":[]}]"u8.ToArray(), 2, 1),
            ("Object element with boolean id after nested params followed by valid request", "[{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\",\"params\":[{\"a\":[1]}],\"id\":true},{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"eth_chainId\",\"params\":[]}]"u8.ToArray(), 2, 1),
            ("Nested array element followed by valid request", "[[{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"eth_chainId\",\"params\":[]},[1]],{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"eth_chainId\",\"params\":[]}]"u8.ToArray(), 2, 1),
            ("Whitespace around elements", " \r\n[ null ,\t{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"eth_chainId\",\"params\":[ ]} \n] \r\n"u8.ToArray(), 2, 1),
        ];

        foreach ((string name, byte[] request, int expectedItems, int validItemIndex) in cases)
        {
            foreach (RequestTransport transport in Enum.GetValues<RequestTransport>())
            {
                yield return new TestCaseData(request, expectedItems, validItemIndex, transport).SetName($"{name} ({transport})");
            }
        }
    }

    [TestCaseSource(nameof(NonObjectBatchElementCases))]
    public async Task Batch_with_undecodable_element_returns_invalid_request_for_that_element(byte[] request, int expectedItems, int validItemIndex, RequestTransport transport)
    {
        int dispatched = 0;
        IJsonRpcService service = CreateService(rpcRequest =>
        {
            dispatched++;
            return new JsonRpcSuccessResponse { Id = rpcRequest.Id };
        });
        JsonRpcProcessor processor = CreateProcessor(service);

        using CollectedJsonRpcResponses result = await ProcessAsync(processor, request, transport);

        CollectedJsonRpcResult only = AssertOnlyResult(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(only.Response, Is.Null, "a syntactically valid JSON array must be answered with a batch response");
            Assert.That(only.BatchItems, Has.Count.EqualTo(expectedItems));
        }
        for (int i = 0; i < expectedItems; i++)
        {
            JsonRpcResponse item = only.BatchItems![i];
            if (i == validItemIndex)
            {
                Assert.That(item, Is.TypeOf<JsonRpcSuccessResponse>(), $"item {i} is a valid request and must be dispatched");
                Assert.That(item.Id, Is.EqualTo(new JsonRpcId(1)));
                continue;
            }

#pragma warning disable NUnit2045 // The type assertion must pass before casting the result.
            Assert.That(item, Is.TypeOf<JsonRpcErrorResponse>(), $"item {i} is not a request object");
#pragma warning restore NUnit2045
            Assert.That(((JsonRpcErrorResponse)item).Error!.Code, Is.EqualTo(ErrorCodes.InvalidRequest));
        }

        Assert.That(dispatched, Is.EqualTo(validItemIndex < 0 ? 0 : 1));
    }

    /// <summary>
    /// An element that cannot be decoded still produces a response entry, so it still consumes response body.
    /// Its <c>continue</c> must not skip the sink's stop signal: the next element would then be dispatched and
    /// serialized in full after the response was already over <c>MaxBatchResponseBodySize</c>.
    /// </summary>
    [Test]
    public async Task Batch_with_undecodable_element_does_not_bypass_the_response_limit(
        [Values] RequestTransport transport)
    {
        int dispatched = 0;
        IJsonRpcService service = CreateService(rpcRequest =>
        {
            dispatched++;
            return new JsonRpcSuccessResponse { Id = rpcRequest.Id };
        });
        JsonRpcProcessor processor = CreateProcessor(service);
        CollectingJsonRpcResponseSink sink = new() { StopAfterBatchItems = 1 };

        using CollectedJsonRpcResponses result = await ProcessAsync(
            processor,
            "[null,{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"eth_chainId\",\"params\":[]}]"u8.ToArray(),
            transport,
            sink);

        IReadOnlyList<JsonRpcResponse> batchItems = AssertOnlyResult(result).BatchItems!;
#pragma warning disable NUnit2045 // The collection shape must be checked before indexing or taking its first element.
        Assert.That(batchItems, Has.Count.EqualTo(2));
#pragma warning restore NUnit2045
        Assert.That(((JsonRpcErrorResponse)batchItems[0]).Error!.Code, Is.EqualTo(ErrorCodes.InvalidRequest));
        Assert.That(batchItems[1], Is.TypeOf<JsonRpcErrorResponse>(), "the element after the limit was reached must not be dispatched");
        Assert.That(((JsonRpcErrorResponse)batchItems[1]).Error!.Code, Is.EqualTo(ErrorCodes.LimitExceeded));
        Assert.That(dispatched, Is.Zero);
    }

    private static IEnumerable<TestCaseData> ServerSideDecodeLookalikeExceptionCases()
    {
        (string name, Func<Exception> factory)[] cases =
        [
            ("InvalidOperationException", static () => new InvalidOperationException("module went away")),
            ("ObjectDisposedException", static () => new ObjectDisposedException("RentedModule")),
        ];

        foreach ((string name, Func<Exception> factory) in cases)
        {
            foreach (RequestTransport transport in Enum.GetValues<RequestTransport>())
            {
                yield return new TestCaseData(factory, transport).SetName($"{name} ({transport})");
            }
        }
    }

    /// <remarks>
    /// A server-side <see cref="InvalidOperationException"/> or <see cref="ObjectDisposedException"/> raised *after* a
    /// well-formed request has decoded must never be reported to the caller as -32700 parse error: that hides a real
    /// server fault behind a message blaming the client. Only the decode steps may treat those types as caller input
    /// errors, which is why the guards sit inside the decode helpers rather than around request execution.
    /// </remarks>
    [TestCaseSource(nameof(ServerSideDecodeLookalikeExceptionCases))]
    public async Task Server_side_exception_after_a_request_decodes_is_not_reported_as_a_parse_error(Func<Exception> factory, RequestTransport transport)
    {
        Exception expected = factory();
        IJsonRpcService service = CreateService(_ => throw expected);
        JsonRpcProcessor processor = CreateProcessor(service);
        byte[] request = """{"jsonrpc":"2.0","id":1,"method":"eth_chainId","params":[]}"""u8.ToArray();

        Exception? thrown = await Assert.CatchAsync(async () =>
        {
            using CollectedJsonRpcResponses ignored = await ProcessAsync(processor, request, transport);
        });

        Assert.That(thrown, Is.SameAs(expected), "the server fault must surface, not be reframed as a client parse error");
    }

    /// <summary>The endpoint a transport arrives on, optionally on an authenticated URL.</summary>
    private static JsonRpcContext CreateContext(RequestTransport transport, bool isAuthenticated = false)
    {
        RpcEndpoint endpoint = IsMultipleDocuments(transport) ? RpcEndpoint.Ws : RpcEndpoint.Http;
        return isAuthenticated
            ? new JsonRpcContext(endpoint, url: new JsonRpcUrl(string.Empty, string.Empty, 0, endpoint, true, []))
            : new JsonRpcContext(endpoint);
    }

    private static bool IsMultipleDocuments(RequestTransport transport) =>
        transport is RequestTransport.WsPipe or RequestTransport.WsSegmentedPipe or RequestTransport.WsMemory;

    private static PipeReader CreateReader(byte[] request, RequestTransport transport) =>
        PipeReader.Create(transport == RequestTransport.WsSegmentedPipe
            ? CreateByteSegmentedSequence(request)
            : new ReadOnlySequence<byte>(request));

    /// <summary>One segment per byte and an empty one at the end, so no unread remainder is ever a single segment.</summary>
    private static ReadOnlySequence<byte> CreateByteSegmentedSequence(byte[] bytes)
    {
        BufferSegment start = new(ReadOnlyMemory<byte>.Empty);
        BufferSegment end = start;
        for (int i = 0; i < bytes.Length; i++)
        {
            end = end.Append(bytes.AsMemory(i, 1));
        }

        end = end.Append(ReadOnlyMemory<byte>.Empty);
        return new ReadOnlySequence<byte>(start, 0, end, 0);
    }

    /// <remarks>
    /// The input mode is pinned per transport rather than derived from the context's endpoint, so an arm cannot
    /// silently change which entry point and which batch item source it exercises.
    /// </remarks>
    private static async ValueTask<CollectedJsonRpcResponses> ProcessAsync(
        JsonRpcProcessor processor,
        byte[] request,
        RequestTransport transport,
        CollectingJsonRpcResponseSink? sink = null,
        JsonRpcContext? context = null,
        CancellationToken cancellationToken = default)
    {
        sink ??= new CollectingJsonRpcResponseSink();
        context ??= CreateContext(transport);
        JsonRpcProcessingOptions options = new(IsMultipleDocuments(transport)
            ? JsonRpcInputMode.MultipleDocuments
            : JsonRpcInputMode.SingleDocument);

        if (transport is RequestTransport.HttpMemory or RequestTransport.WsMemory)
        {
            await processor.ProcessAsync(request.AsMemory(), context, sink, options, cancellationToken);
        }
        else
        {
            await processor.ProcessAsync(CreateReader(request, transport), context, sink, options, cancellationToken);
        }

        return sink.Responses;
    }

    public enum QueuedRoute { Single, SerialBatch, InlineWindowHead, ConcurrentWindow }

    public enum QueuedCaller { Plain, Authenticated, Ipc }

    /// <remarks>
    /// Each row reaches the module queue from its own dispatch site; the service and the processor log to <c>logger</c>
    /// at Debug, so a cancelled item reported as failed would show.
    /// </remarks>
    [TestCase(QueuedRoute.Single, RequestTransport.HttpMemory, QueuedCaller.Plain)]
    [TestCase(QueuedRoute.Single, RequestTransport.HttpMemory, QueuedCaller.Authenticated)]
    [TestCase(QueuedRoute.Single, RequestTransport.WsSegmentedPipe, QueuedCaller.Plain)]
    [TestCase(QueuedRoute.Single, RequestTransport.WsMemory, QueuedCaller.Ipc)]
    [TestCase(QueuedRoute.SerialBatch, RequestTransport.HttpMemory, QueuedCaller.Plain)]
    [TestCase(QueuedRoute.InlineWindowHead, RequestTransport.HttpMemory, QueuedCaller.Plain)]
    [TestCase(QueuedRoute.ConcurrentWindow, RequestTransport.HttpMemory, QueuedCaller.Plain)]
    [TestCase(QueuedRoute.ConcurrentWindow, RequestTransport.WsSegmentedPipe, QueuedCaller.Plain)]
    public async Task Aborted_queued_requests_end_unanswered_and_unexecuted(QueuedRoute route, RequestTransport transport, QueuedCaller caller)
    {
        TestLogger logger = new() { IsDebug = true, IsTrace = false };
        OneLoggerLogManager logManager = new(new(logger));
        using QueuedRentalFixture fixture = new(new JsonRpcConfig { EthModuleConcurrentInstances = 4 }, logManager);
        IBatchConcurrencyStrategy strategy = Substitute.For<IBatchConcurrencyStrategy>();
        strategy.Methods.Returns([QueuedRentalFixture.Method]);
        strategy.CanExecuteConcurrently(Arg.Any<JsonRpcRequest>(), Arg.Any<int>()).Returns(true);
        JsonRpcProcessor processor = fixture.CreateProcessor(logManager, strategy);
        (string body, int queued) = route switch
        {
            QueuedRoute.Single => (QueuedRentalFixture.Request(), 1),
            QueuedRoute.SerialBatch => (CreateBatchRequest(QueuedRentalFixture.Request("1", QueuedRentalFixture.SerialMethod), QueuedRentalFixture.Request("2", QueuedRentalFixture.SerialMethod)), 1),
            QueuedRoute.InlineWindowHead => (CreateBatchRequest(QueuedRentalFixture.Request("1"), QueuedRentalFixture.Request("2", QueuedRentalFixture.SerialMethod)), 1),
            _ => (CreateBatchRequest(QueuedRentalFixture.Request("1"), QueuedRentalFixture.Request("2"), QueuedRentalFixture.Request("3")), 3),
        };
        JsonRpcContext context = caller switch
        {
            QueuedCaller.Authenticated => new(RpcEndpoint.Http, url: new JsonRpcUrl("http", "127.0.0.1", 8551, RpcEndpoint.Http, true, [ModuleType.Eth])),
            QueuedCaller.Ipc => new(RpcEndpoint.IPC),
            _ => CreateContext(transport),
        };
        QueuedRentalFixture.IProbeRpcModule held = fixture.Hold();
        using CancellationTokenSource abort = new();
        CollectingJsonRpcResponseSink sink = new();
        long abandoned = Metrics.JsonRpcAbandonedRequests;
        long errors = Metrics.JsonRpcErrors;

        Task processing = ProcessAsync(processor, Encoding.UTF8.GetBytes(body), transport, sink, context, abort.Token).AsTask();
        await fixture.WaitUntilQueued(queued);
        await abort.CancelAsync();
        OperationCanceledException? canceled = await Assert.CatchAsync<OperationCanceledException>(() => processing.WaitAsync(QueuedRentalFixture.Watchdog));
        await fixture.ReleaseAndAssertUsable(held);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(canceled!.CancellationToken, Is.EqualTo(abort.Token));
            Assert.That(fixture.Invocations, Is.Zero);
            Assert.That(sink.Responses, Is.Empty);
            // Each queued request is counted once, by the dispatch that saw it abandoned, and not as an error.
            Assert.That(Metrics.JsonRpcAbandonedRequests - abandoned, Is.EqualTo(queued));
            Assert.That(Metrics.JsonRpcErrors - errors, Is.Zero);
            Assert.That(logger.LogList, Has.All.Matches<string?>(static line => line is not null
                && (line.StartsWith("JSON RPC request ", StringComparison.Ordinal) || line.StartsWith("JSON RPC batch request ", StringComparison.Ordinal))));
        }
    }

    private static readonly string[] NotOneDocumentBodies =
    [
        CreateRequest("1", "eth_blockNumber") + " garbage",
        CreateBatchRequest(CreateRequest("1", "eth_blockNumber")) + " garbage",
        CreateBatchRequest(CreateRequest("1", "eth_blockNumber")) + "]",
        "[" + CreateRequest("1", "eth_blockNumber"),
        "[" + CreateRequest("1", "eth_blockNumber") + ",]",
        CreateBatchRequest(CreateRequest("1", "eth_blockNumber"), "{\"id\":2 \"method\":\"eth_chainId\"}"),
        CreateRequest("true", "eth_blockNumber") + " garbage",
        CreateRequest("{\"a\":1}", "eth_blockNumber") + "]",
    ];

    /// <remarks>
    /// A single-document body must be exactly one valid JSON value. Trailing data is a framing error, not a second
    /// request, and an unclosed or malformed batch is not a document at all - either way the body is answered with one
    /// parse error and none of it is dispatched.
    /// </remarks>
    [Test]
    public async Task Body_that_is_not_one_valid_document_is_a_parse_error(
        [Values(RequestTransport.HttpMemory, RequestTransport.HttpPipe)] RequestTransport transport,
        [ValueSource(nameof(NotOneDocumentBodies))] string body)
    {
        bool dispatched = false;
        IJsonRpcService service = CreateService(request =>
        {
            dispatched = true;
            return new JsonRpcSuccessResponse { Id = request.Id };
        });
        JsonRpcProcessor processor = CreateProcessor(service);

        using CollectedJsonRpcResponses result = await ProcessAsync(processor, Encoding.UTF8.GetBytes(body), transport);

        JsonRpcResponse response = AssertSingleResponse(result).Response!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Is.TypeOf<JsonRpcErrorResponse>());
            Assert.That(((JsonRpcErrorResponse)response).Error!.Code, Is.EqualTo(ErrorCodes.ParseError));
            Assert.That(dispatched, Is.False, "a body that is not one document must not be dispatched");
        }
    }

    /// <remarks>
    /// JSON-RPC 2.0 section 5.1: valid JSON that is not a valid Request object is -32600, not -32700, as it already is
    /// for the same object inside a batch.
    /// </remarks>
    [Test]
    public async Task Single_request_with_unsupported_id_type_is_an_invalid_request(
        [Values("true", "false", "{\"a\":1}", "[1]")] string idJson,
        [Values] RequestTransport transport)
    {
        bool dispatched = false;
        IJsonRpcService service = CreateService(request =>
        {
            dispatched = true;
            return new JsonRpcSuccessResponse { Id = request.Id };
        });
        JsonRpcProcessor processor = CreateProcessor(service);

        using CollectedJsonRpcResponses result = await ProcessAsync(processor, Encoding.UTF8.GetBytes(CreateRequest(idJson, "eth_chainId")), transport);

        JsonRpcResponse response = AssertSingleResponse(result).Response!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((response as JsonRpcErrorResponse)?.Error?.Code, Is.EqualTo(ErrorCodes.InvalidRequest));
            Assert.That(dispatched, Is.False);
        }
    }

    [Test]
    public async Task Whitespace_around_a_single_document_request_is_ignored(
        [Values(RequestTransport.HttpMemory, RequestTransport.HttpPipe)] RequestTransport transport)
    {
        int dispatched = 0;
        IJsonRpcService service = CreateService(request =>
        {
            dispatched++;
            return new JsonRpcSuccessResponse { Id = request.Id };
        });
        JsonRpcProcessor processor = CreateProcessor(service);

        using CollectedJsonRpcResponses result = await ProcessAsync(
            processor, Encoding.UTF8.GetBytes(" \r\n\t" + CreateRequest("1", "eth_blockNumber") + " \r\n\t"), transport);

        JsonRpcResponse response = AssertSingleResponse(result).Response!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Is.TypeOf<JsonRpcSuccessResponse>());
            Assert.That(dispatched, Is.EqualTo(1));
        }
    }

    /// <remarks>
    /// The complete-body fast path reports its buffer consumed on the way out of a throwing dispatch as well: the read
    /// loop ends either way, and reporting examined-only would ask a reader with nothing left to give for another read.
    /// </remarks>
    [Test]
    public async Task Complete_body_is_reported_consumed_when_dispatch_throws()
    {
        Exception expected = new InvalidOperationException("module went away");
        IJsonRpcService service = CreateService(_ => throw expected);
        JsonRpcProcessor processor = CreateProcessor(service);
        AdvanceRecordingPipeReader reader = new("""{"jsonrpc":"2.0","id":1,"method":"eth_chainId","params":[]}"""u8.ToArray());

        Exception? thrown = await Assert.CatchAsync(async () =>
        {
            using CollectedJsonRpcResponses ignored = await ProcessAsync(processor, reader, CreateHttpContext());
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.SameAs(expected));
            Assert.That(reader.ConsumedLength, Is.EqualTo(reader.ReadLength), "the dispatched body must be reported consumed");
        }
    }

    [Test]
    public async Task Response_json_failure_is_not_reported_as_request_parse_error(
        [Values] RequestTransport transport, [Values] bool batch)
    {
        IJsonRpcService service = CreateService(request => new JsonRpcSuccessResponse { Id = request.Id });
        JsonRpcProcessor processor = CreateProcessor(service);
        IJsonRpcResponseSink sink = Substitute.For<IJsonRpcResponseSink>();
        JsonException failure = new("response serialization failed");
        if (batch)
            sink.WriteBatchItemAsync(Arg.Any<JsonRpcResponse>(), Arg.Any<RpcReport>(), Arg.Any<CancellationToken>())
                .Returns(_ => ValueTask.FromException(failure));
        else
            sink.WriteSingleAsync(Arg.Any<JsonRpcResponse>(), Arg.Any<RpcReport>(), Arg.Any<CancellationToken>())
                .Returns(_ => ValueTask.FromException(failure));
        string request = CreateRequest("1", "eth_blockNumber");
        if (batch) request = "[" + request + "]";
        byte[] body = Encoding.UTF8.GetBytes(request);
        JsonRpcContext context = CreateContext(transport);
        JsonRpcProcessingOptions options = new(IsMultipleDocuments(transport)
            ? JsonRpcInputMode.MultipleDocuments : JsonRpcInputMode.SingleDocument);

        Exception? thrown = await Assert.CatchAsync(async () =>
        {
            if (transport is RequestTransport.HttpMemory or RequestTransport.WsMemory)
                await processor.ProcessAsync(body.AsMemory(), context, sink, options);
            else
                await processor.ProcessAsync(CreateReader(body, transport), context, sink, options);
        });

        Assert.That(thrown, Is.SameAs(failure));
        await sink.DidNotReceive().EndBatchAsync(Arg.Any<CancellationToken>());
        await sink.DidNotReceive().WriteSingleAsync(Arg.Is<JsonRpcResponse>(response => response is JsonRpcErrorResponse), Arg.Any<RpcReport>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Records how much of the last read buffer the processor reported consumed.</summary>
    private sealed class AdvanceRecordingPipeReader(byte[] body) : PipeReader
    {
        private readonly PipeReader _inner = Create(new ReadOnlySequence<byte>(body));
        private ReadOnlySequence<byte> _lastRead;

        public long ReadLength { get; private set; }

        public long? ConsumedLength { get; private set; }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            ConsumedLength = _lastRead.Slice(_lastRead.Start, consumed).Length;
            _inner.AdvanceTo(consumed, examined);
        }

        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            Record(await _inner.ReadAsync(cancellationToken));

        public override bool TryRead(out ReadResult result)
        {
            bool read = _inner.TryRead(out result);
            if (read)
            {
                Record(result);
            }

            return read;
        }

        public override void CancelPendingRead() => _inner.CancelPendingRead();

        public override void Complete(Exception? exception = null) => _inner.Complete(exception);

        public override ValueTask CompleteAsync(Exception? exception = null) => _inner.CompleteAsync(exception);

        private ReadResult Record(ReadResult result)
        {
            _lastRead = result.Buffer;
            ReadLength = result.Buffer.Length;
            return result;
        }
    }

    [Test]
    public async Task Should_stop_processing_when_shutdown_requested()
    {
        JsonRpcProcessor processor = CreateShutdownProcessor(out IJsonRpcService service);
        string request = CreateTransactionCountRequest("67");
        using CollectedJsonRpcResponses results = await ProcessAsync(processor, request, CreateHttpContext());

        JsonRpcResponse response = AssertSingleResponse(results).Response!;
#pragma warning disable NUnit2045 // The type assertion must pass before casting the result.
        Assert.That(response, Is.TypeOf<JsonRpcErrorResponse>());
#pragma warning restore NUnit2045
        Assert.That(((JsonRpcErrorResponse)response).Error!.Code, Is.EqualTo(ErrorCodes.ResourceUnavailable));
        await service.DidNotReceive().SendRequestAsync(Arg.Any<JsonRpcRequest>(), Arg.Any<JsonRpcContext>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Should_complete_pipe_reader_when_shutdown_requested()
    {
        JsonRpcProcessor processor = CreateShutdownProcessor(out _);
        Pipe pipe = new();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(CreateRequest("1", "eth_blockNumber")));

        using CollectedJsonRpcResponses results = await ProcessAsync(processor, pipe.Reader, CreateHttpContext());

        Assert.That(AssertSingleResponse(results).Response, Is.TypeOf<JsonRpcErrorResponse>());

        Assert.That(async () => await pipe.Reader.ReadAsync(), Throws.TypeOf<InvalidOperationException>());
    }

    [Test]
    public void Cannot_accept_null_file_system() =>
        Assert.Throws<ArgumentNullException>(static () => new JsonRpcProcessor(Substitute.For<IJsonRpcService>(), Substitute.For<IJsonRpcConfig>(), null!, LimboLogs.Instance));

    [Test]
    public async Task Can_process_multiple_large_requests_arriving_in_chunks()
    {
        Pipe pipe = new();
        JsonRpcProcessor processor = CreateFixtureProcessor();
        JsonRpcContext context = new(RpcEndpoint.Ws);

        string[] requests = new string[5];
        for (int i = 0; i < requests.Length; i++) requests[i] = CreateLargeRequest(i, targetSize: 10_000);
        byte[] bytes = Encoding.UTF8.GetBytes(string.Join("\n", requests));

        ValueTask<CollectedJsonRpcResponses> processTask = ProcessAsync(processor, pipe.Reader, context);

        const int chunkSize = 1024;
        for (int i = 0; i < bytes.Length; i += chunkSize)
        {
            int size = Math.Min(chunkSize, bytes.Length - i);
            await pipe.Writer.WriteAsync(bytes.AsMemory(i, size));
            await Task.Yield();
        }
        await pipe.Writer.CompleteAsync();

        using CollectedJsonRpcResponses results = await processTask;
        Assert.That(results, Has.Count.EqualTo(5));
        for (int i = 0; i < 5; i++)
        {
            Assert.That(results[i].Response, Is.Not.Null);
        }
    }

    private static string CreateLargeRequest(int id, int targetSize)
    {
        StringBuilder sb = new($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"test_method\",\"params\":[");

        int currentSize = sb.Length + 2; // account for closing ]}
        bool first = true;
        int paramIndex = 0;
        while (currentSize < targetSize)
        {
            string param = $"\"param_{paramIndex++}_padding\"";
            if (!first) sb.Append(',');
            sb.Append(param);
            currentSize += param.Length + (first ? 0 : 1);
            first = false;
        }

        sb.Append("]}");
        return sb.ToString();
    }

    [TestCase("foo_unregistered", true, RpcReport.UnknownMethod, false, TestName = "Unknown method")]
    [TestCase("eth_getTransactionCount", false, "eth_getTransactionCount", true, TestName = "Resolved method")]
    public async Task Response_report_keeps_expected_method_label(string methodName, bool methodNotFound, string expectedReportMethod, bool expectedSuccess)
    {
        IJsonRpcService service = CreateService(request => methodNotFound
            ? new JsonRpcErrorResponse { Id = request.Id, Error = new Error { Code = ErrorCodes.MethodNotFound, Message = "Method not found" } }
            : new JsonRpcSuccessResponse { Id = request.Id });

        JsonRpcProcessor processor = CreateProcessor(service);
        using CollectedJsonRpcResponses result = await ProcessAsync(processor, CreateRequest("1", methodName), CreateHttpContext());

        RpcReport? report = AssertOnlyResult(result).Report;
        Assert.That(report, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report!.Value.Method, Is.EqualTo(expectedReportMethod));
            Assert.That(report!.Value.Success, Is.EqualTo(expectedSuccess));
        }
    }

    [Test]
    public async Task Disabled_namespace_is_method_not_found_and_keeps_its_report_label([Values] bool inBatch)
    {
        IRpcModuleProvider moduleProvider = Substitute.For<IRpcModuleProvider>();
        moduleProvider.Check(Arg.Any<string>(), Arg.Any<JsonRpcContext>(), out Arg.Any<string?>(), out Arg.Any<RpcModuleProvider.ResolvedMethodInfo?>())
            .Returns(callInfo =>
            {
                callInfo[2] = "Debug";
                callInfo[3] = null;
                return ModuleResolution.Disabled;
            });
        using GCKeeper gcKeeper = new(NoGCStrategy.Instance, NullLogManager.Instance);
        JsonRpcProcessor processor = CreateProcessor(new JsonRpcService(moduleProvider, LimboLogs.Instance, new JsonRpcConfig(), gcKeeper));
        string request = CreateRequest("1", "debug_traceCall");

        using CollectedJsonRpcResponses result = await ProcessAsync(processor, inBatch ? CreateBatchRequest(request) : request, CreateHttpContext());

        CollectedJsonRpcResult only = AssertOnlyResult(result);
        Error? error = ((inBatch ? only.BatchItems!.Single() : only.Response) as JsonRpcErrorResponse)?.Error;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error?.Code, Is.EqualTo(ErrorCodes.MethodNotFound));
            Assert.That(error?.Message, Does.Contain("namespace 'Debug' is disabled"));
            if (!inBatch) Assert.That(only.Report?.Method, Is.EqualTo("debug_traceCall"));
        }
    }

    [Test]
    public async Task Request_without_a_method_is_an_invalid_request_and_reports_safely(
        [Values("""{"jsonrpc":"2.0","id":1}""", """{"jsonrpc":"2.0","id":1,"method":null}""", """{"jsonrpc":"2.0","id":1,"method":" \t"}""")] string request)
    {
        using GCKeeper gcKeeper = new(NoGCStrategy.Instance, NullLogManager.Instance);
        JsonRpcProcessor processor = CreateProcessor(new JsonRpcService(NullModuleProvider.Instance, LimboLogs.Instance, new JsonRpcConfig(), gcKeeper));
        JsonRpcLocalStats stats = new(Core.Timestamper.Default, new JsonRpcConfig { EnablePerMethodMetrics = true }, LimboLogs.Instance);

        using CollectedJsonRpcResponses result = await ProcessAsync(processor, request, CreateHttpContext());

        CollectedJsonRpcResult entry = AssertOnlyResult(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((entry.Response as JsonRpcErrorResponse)?.Error?.Code, Is.EqualTo(ErrorCodes.InvalidRequest));
            Assert.That(() => stats.ReportCall(entry.Report!.Value), Throws.Nothing);
        }
    }

    [TestCase(50, false, TestName = "Input below the 64-depth limit is accepted")]
    [TestCase(65, true, TestName = "Input above the 64-depth limit is rejected as parse error")]
    public async Task Input_depth_is_bounded_by_reader_default_max_depth(int paramNestingDepth, bool expectParseError)
    {
        bool requestCaptured = false;
        string? capturedMethod = null;
        int observedDepth = 0;
        IJsonRpcService service = CreateService(request =>
        {
            requestCaptured = true;
            capturedMethod = request.Method;

            JsonElement paramsArr = request.Params;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(paramsArr.ValueKind, Is.EqualTo(JsonValueKind.Array));
                Assert.That(paramsArr.GetArrayLength(), Is.EqualTo(1));
            }

            observedDepth = 1;
            JsonElement node = paramsArr[0];
            while (node.ValueKind == JsonValueKind.Array && node.GetArrayLength() > 0)
            {
                node = node[0];
                observedDepth++;
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(node.ValueKind, Is.EqualTo(JsonValueKind.Array));
                Assert.That(node.GetArrayLength(), Is.EqualTo(0), "innermost array of the constructed chain is empty");
            }

            return new JsonRpcSuccessResponse { Id = request.Id };
        }, _errorResponse);
        JsonRpcProcessor processor = CreateProcessor(service);

        string nested = BuildNestedArrayParams(paramNestingDepth);
        string request = CreateTransactionCountRequest("1", paramsJson: $"[{nested}]");

        using CollectedJsonRpcResponses result = await ProcessAsync(processor, request, CreateHttpContext());

        CollectedJsonRpcResult response = AssertSingleResponse(result, expectParseError);

        if (expectParseError)
        {
            Assert.That(requestCaptured, Is.False, "a depth-rejected request must never reach the service");
            return;
        }

        Assert.That(response.Response, Is.TypeOf<JsonRpcSuccessResponse>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Response!.Id, Is.EqualTo(new JsonRpcId(1)));
            Assert.That(requestCaptured, Is.True);
            Assert.That(capturedMethod, Is.EqualTo("eth_getTransactionCount"));
            Assert.That(observedDepth, Is.EqualTo(paramNestingDepth));
        }
    }

    private static string BuildNestedArrayParams(int depth) => new string('[', depth) + new string(']', depth);

    [Test]
    public async Task Transport_batch_budgets_bound_execution_and_error_envelopes(
        [Values(RequestTransport.HttpMemory, RequestTransport.WsSegmentedPipe)] RequestTransport transport)
    {
        int calls = 0;
        IJsonRpcService service = CreateService(request =>
        {
            calls++;
            return new JsonRpcSuccessResponse { Id = request.Id };
        });
        string body = CreateBatchRequest(Enumerable.Range(1, 8).Select(id => CreateRequest(id.ToString(), "eth_chainId")).ToArray());
        JsonRpcContext context = new(RpcEndpoint.Http) { BatchLimits = new(2, 4) };
        using CollectedJsonRpcResponses result = await ProcessAsync(CreateProcessor(service, new JsonRpcConfig
        {
            MaxBatchSize = int.MaxValue,
            BatchProcessingConcurrency = 8,
        }), Encoding.UTF8.GetBytes(body), transport, context: context);
        List<JsonRpcResponse> items = AssertOnlyResult(result).BatchItems!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(items, Has.Count.EqualTo(5));
            Assert.That(items.Take(4).Select(item => item.Id), Is.EqualTo(Enumerable.Range(1, 4).Select(id => new JsonRpcId(id))));
            Assert.That(items.Skip(2).Cast<JsonRpcErrorResponse>().Select(item => item.Error!.Code), Is.All.EqualTo(ErrorCodes.LimitExceeded));
            Assert.That(items[^1].Id, Is.EqualTo(new JsonRpcId(5)));
        }
    }

    [Test]
    public async Task Transport_batch_budget_suppresses_notification_tail_but_answers_later_request(
        [Values(RequestTransport.HttpMemory, RequestTransport.WsSegmentedPipe)] RequestTransport transport,
        [Values("notification", "request", "malformed")] string tail)
    {
        int calls = 0;
        IJsonRpcService service = CreateService(request =>
        {
            calls++;
            return new JsonRpcSuccessResponse { Id = request.Id };
        });
        string notification = """{"jsonrpc":"2.0","method":"eth_chainId"}""";
        string last = tail switch
        {
            "request" => CreateRequest("99", "eth_chainId"),
            "malformed" => """{"jsonrpc":"\ud800","id":99,"method":"eth_chainId"}""",
            _ => notification,
        };
        string body = CreateBatchRequest([.. Enumerable.Repeat(notification, 8), last]);
        JsonRpcContext context = new(RpcEndpoint.Http) { BatchLimits = new(2, 4) };
        using CollectedJsonRpcResponses result = await ProcessAsync(CreateProcessor(service, new JsonRpcConfig { MaxBatchSize = int.MaxValue }),
            Encoding.UTF8.GetBytes(body), transport, context: context);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.EqualTo(2));
            if (tail == "notification") Assert.That(result, Is.Empty);
            else
            {
                JsonRpcResponse response = AssertOnlyResult(result).BatchItems!.Single();
                Assert.That(response, Is.TypeOf<JsonRpcErrorResponse>());
                Assert.That(((JsonRpcErrorResponse)response).Error!.Code, Is.EqualTo(ErrorCodes.LimitExceeded));
                Assert.That(response.Id, Is.EqualTo(tail == "malformed" ? JsonRpcId.Null : new JsonRpcId(99)));
            }
        }
    }

    [Test]
    public async Task Sink_can_end_batch_before_an_unanswerable_item_is_executed(
        [Values(RequestTransport.HttpMemory, RequestTransport.WsSegmentedPipe)] RequestTransport transport)
    {
        int calls = 0;
        bool disposed = false;
        JsonRpcErrorResponse final = new(() => disposed = true)
        {
            Id = JsonRpcId.Null,
            Error = new Error { Code = ErrorCodes.LimitExceeded, Message = "No response capacity remains." },
        };
        CollectingJsonRpcResponseSink sink = new() { BatchLimit = _ => calls == 1 ? final : null };
        IJsonRpcService service = CreateService(request =>
        {
            calls++;
            return new JsonRpcSuccessResponse { Id = request.Id };
        });
        using CollectedJsonRpcResponses result = await ProcessAsync(CreateProcessor(service),
            Encoding.UTF8.GetBytes(CreateBatchRequest(CreateRequest("1", "eth_chainId"), CreateRequest("2", "eth_chainId"))),
            transport, sink, context: new(RpcEndpoint.Http) { BatchLimits = new(32, 128) });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(AssertOnlyResult(result).BatchItems, Has.Count.EqualTo(2));
            Assert.That(disposed, Is.True);
        }
    }

    private sealed class CollectingJsonRpcResponseSink : IJsonRpcResponseSink
    {
        private CollectedJsonRpcResult? _currentBatch;
        private int _batchItemCount;

        public CollectedJsonRpcResponses Responses { get; } = new();
        public Action<JsonRpcResponse, RpcReport>? OnSingleWrite { get; init; }
        public Action? OnEndBatch { get; init; }
        public Action<JsonRpcResponse>? OnBatchItemWrite { get; init; }
        public int StopAfterBatchItems { get; init; } = int.MaxValue;
        public Func<JsonRpcRequest?, JsonRpcErrorResponse?>? BatchLimit { get; init; }
        public JsonRpcErrorResponse? GetBatchLimitResponse(JsonRpcRequest? request) => BatchLimit?.Invoke(request);
        public long BytesWritten { get; private set; }
        public bool StopRequested { get; private set; }

        public ValueTask WriteSingleAsync(JsonRpcResponse response, RpcReport report, CancellationToken cancellationToken)
        {
            OnSingleWrite?.Invoke(response, report);
            Responses.AddSingle(response, report);
            BytesWritten++;
            return ValueTask.CompletedTask;
        }

        public ValueTask BeginBatchAsync(CancellationToken cancellationToken)
        {
            _currentBatch = Responses.AddBatch();
            _batchItemCount = 0;
            BytesWritten++;
            return ValueTask.CompletedTask;
        }

        public ValueTask WriteBatchItemAsync(JsonRpcResponse response, RpcReport report, CancellationToken cancellationToken)
        {
            OnBatchItemWrite?.Invoke(response);
            _currentBatch!.AddBatchItem(response);
            _batchItemCount++;
            BytesWritten++;
            StopRequested = _batchItemCount >= StopAfterBatchItems;
            return ValueTask.CompletedTask;
        }

        public ValueTask EndBatchAsync(CancellationToken cancellationToken)
        {
            OnEndBatch?.Invoke();
            _currentBatch = null;
            BytesWritten++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CollectedJsonRpcResponses : List<CollectedJsonRpcResult>, IDisposable
    {
        public void AddSingle(JsonRpcResponse response, RpcReport report) =>
            Add(CollectedJsonRpcResult.Single(response, report));

        public CollectedJsonRpcResult AddBatch()
        {
            CollectedJsonRpcResult batch = CollectedJsonRpcResult.Batch();
            Add(batch);
            return batch;
        }

        public void Dispose()
        {
            foreach (CollectedJsonRpcResult result in this)
            {
                result.Dispose();
            }
        }
    }

    private sealed class CollectedJsonRpcResult : IDisposable
    {
        private CollectedJsonRpcResult(JsonRpcResponse? response, RpcReport? report, List<JsonRpcResponse>? batchItems)
        {
            Response = response;
            Report = report;
            BatchItems = batchItems;
        }

        public JsonRpcResponse? Response { get; }
        public RpcReport? Report { get; }
        public List<JsonRpcResponse>? BatchItems { get; }
        public bool IsCollection => BatchItems is not null;

        public static CollectedJsonRpcResult Single(JsonRpcResponse response, RpcReport report) =>
            new(response, report, null);

        public static CollectedJsonRpcResult Batch() =>
            new(null, null, []);

        public void AddBatchItem(JsonRpcResponse response) => BatchItems!.Add(response);

        public void Dispose()
        {
            Response?.Dispose();
            if (BatchItems is null)
            {
                return;
            }

            foreach (JsonRpcResponse response in BatchItems)
            {
                response.Dispose();
            }
        }
    }

    private sealed class BufferSegment : ReadOnlySequenceSegment<byte>
    {
        public BufferSegment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public BufferSegment Append(ReadOnlyMemory<byte> memory)
        {
            BufferSegment segment = new(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = segment;
            return segment;
        }
    }
}
