// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Abstractions;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Primitives;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Tracing;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Test;
using Nethermind.Core.Authentication;
using Nethermind.Core.Memory;
using Nethermind.Core.Test;
using Nethermind.Api;
using Nethermind.Config;
using Nethermind.HealthChecks;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.WebSockets;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Runner.JsonRpc;
using Nethermind.Serialization.Json;
using Nethermind.Sockets;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;
using JsonRpcMetrics = Nethermind.JsonRpc.Metrics;
using QueuedRentalFixture = Nethermind.JsonRpc.Test.QueuedRentalFixture;

namespace Nethermind.Runner.Test.JsonRpc;

[TestFixture]
public class StartupTests
{
    private const string GetBlobsV1Method = "engine_getBlobsV1";
    private const string GetBlobsV2Method = "engine_getBlobsV2";
    private const string AllowedOrigin = "https://app.example";
    private const string OtherOrigin = "https://evil.example";

    private static readonly GCKeeper GcKeeper = new(NoGCStrategy.Instance, LimboLogs.Instance);
    private static readonly Startup Startup;

    [OneTimeTearDown]
    public void DisposeGcKeeper() => GcKeeper.Dispose();

    static StartupTests() => Startup = CreateStartup();

    private static Startup CreateStartup(
        IRpcAuthentication? rpcAuthentication = null,
        IEngineRpcModule? engineModule = null,
        JsonRpcConfig? rpcConfig = null,
        IJsonRpcLocalStats? jsonRpcLocalStats = null,
        ILogManager? processorLogManager = null,
        ILogger logger = default,
        IDebugRpcModule? debugModule = null)
    {
        rpcConfig ??= new JsonRpcConfig { EnabledModules = [ModuleType.Engine] };
        engineModule ??= CreateEngineModule();

        RpcModuleProvider moduleProvider = new(new RealFileSystem(), rpcConfig, new EthereumJsonSerializer(), LimboLogs.Instance);
        moduleProvider.Register(new SingletonModulePool<IEngineRpcModule>(new SingletonFactory<IEngineRpcModule>(engineModule), true));
        if (debugModule is not null)
            moduleProvider.Register(new SingletonModulePool<IDebugRpcModule>(new SingletonFactory<IDebugRpcModule>(debugModule), true));

        EthereumJsonSerializer jsonSerializer = new();
        jsonRpcLocalStats ??= Substitute.For<IJsonRpcLocalStats>();
        JsonRpcService jsonRpcService = new(moduleProvider, LimboLogs.Instance, rpcConfig, GcKeeper);
        JsonRpcProcessor jsonRpcProcessor = new(jsonRpcService, rpcConfig, Substitute.For<IFileSystem>(), processorLogManager ?? LimboLogs.Instance);

        return new Startup(jsonRpcProcessor, jsonRpcService, jsonRpcLocalStats, jsonSerializer, rpcConfig, rpcAuthentication, logger);
    }

    private static IEngineRpcModule CreateEngineModule()
    {
        IEngineRpcModule engineModule = Substitute.For<IEngineRpcModule>();
        engineModule
            .engine_getBlobsV1(Arg.Any<byte[][]>())
            .Returns(Task.FromResult(CreateBlobsV1Response()));
        engineModule
            .engine_getBlobsV2(Arg.Any<byte[][]>())
            .Returns(Task.FromResult(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Fail("typed error", ErrorCodes.InvalidInput, new BlobsV2DirectResponse([], [], 0))));
        engineModule
            .engine_getBlobsV3(Arg.Any<byte[][]>())
            .Returns(Task.FromResult(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Success(new BlobsV2DirectResponse([], [], 0))));
        return engineModule;
    }

    private static ResultWrapper<IReadOnlyList<BlobAndProofV1?>> CreateBlobsV1Response() =>
        ResultWrapper<IReadOnlyList<BlobAndProofV1?>>.Success(new BlobsV1DirectResponse(new(0)));

    [Test]
    public async Task ProcessJsonRpcRequest_EscapesId()
    {
        const string injId = "x\"\\\n\u0001";
        string response = await ProcessJsonRpcRequest(CreateJsonRpcRequest(idJson: JsonSerializer.Serialize(injId)));

        AssertJsonResponse(response, root => Assert.That(root.GetProperty("id").GetString(), Is.EqualTo(injId)));
    }

    [Test]
    [NonParallelizable]
    public async Task ProcessJsonRpcRequest_ProcessesAndCountsBytes([Values] bool setContentLength)
    {
        string request = CreateJsonRpcRequest();

        long receivedBefore = JsonRpcMetrics.JsonRpcBytesReceivedHttp;
        string response = await ProcessJsonRpcRequest(request, setContentLength: setContentLength);
        long receivedBytes = JsonRpcMetrics.JsonRpcBytesReceivedHttp - receivedBefore;

        AssertArrayResultResponse(response);
        Assert.That(receivedBytes, Is.EqualTo(Encoding.UTF8.GetByteCount(request)));
    }

    [Test]
    public async Task ProcessJsonRpcRequest_ReportsHttpCallStats()
    {
        IJsonRpcLocalStats jsonRpcLocalStats = Substitute.For<IJsonRpcLocalStats>();
        jsonRpcLocalStats.IsEnabled.Returns(true);
        Startup startup = CreateStartup(jsonRpcLocalStats: jsonRpcLocalStats);

        string response = await ProcessJsonRpcRequest(CreateJsonRpcRequest(), startup: startup);

        AssertArrayResultResponse(response);

        jsonRpcLocalStats.Received(1).ReportCall(
            Arg.Is<RpcReport>(static report => report.Method == GetBlobsV1Method),
            Arg.Any<long>(),
            Arg.Any<long?>());
    }

    [TestCase(false, TestName = "Rejects object followed by object")]
    [TestCase(true, TestName = "Rejects object followed by array")]
    public async Task ProcessJsonRpcRequest_RejectsAdjacentTopLevelValues(bool secondValueIsArray)
    {
        string secondValue = secondValueIsArray ? "[" + CreateJsonRpcRequest(idJson: "2") + "]" : CreateJsonRpcRequest(idJson: "2");
        string request = CreateJsonRpcRequest() + secondValue;

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(request);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        AssertErrorCodeResponse(response, ErrorCodes.ParseError);
    }

    [TestCase("true", "null", TestName = "Boolean id is an Invalid Request with null id")]
    [TestCase("{\"a\":1}", "null", TestName = "Object id is an Invalid Request with null id")]
    [TestCase("[1]", "null", TestName = "Array id is an Invalid Request with null id")]
    [TestCase("1.5", "1.5", TestName = "Fractional id is echoed verbatim")]
    [TestCase("1.0", "1.0", TestName = "Integral id with a fraction part is echoed verbatim")]
    [TestCase("1e40", "1e40", TestName = "Id beyond decimal range is echoed verbatim")]
    public async Task ProcessJsonRpcRequest_AnswersAnyJsonIdWithStatus200(string idJson, string expectedIdJson)
    {
        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(CreateJsonRpcRequest(idJson: idJson));

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK));
        AssertJsonResponse(response, root =>
        {
            int? errorCode = root.TryGetProperty("error", out JsonElement error) ? error.GetProperty("code").GetInt32() : null;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(root.GetProperty("id").GetRawText(), Is.EqualTo(expectedIdJson));
                Assert.That(errorCode, Is.EqualTo(expectedIdJson == "null" ? ErrorCodes.InvalidRequest : null));
            }
        });
    }

    [TestCase("", TestName = "Empty input")]
    [TestCase(" \r\n\t", TestName = "Whitespace-only input")]
    public async Task ProcessJsonRpcRequest_EmptyInput_ReturnsParseErrorBadRequest(string request)
    {
        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(request);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        AssertErrorCodeResponse(response, ErrorCodes.ParseError);
    }

    [Test]
    public async Task ProcessJsonRpcRequest_AcceptsTrailingWhitespaceAfterSingleDocument()
    {
        string request = CreateJsonRpcRequest() + "\r\n\t ";

        string response = await ProcessJsonRpcRequest(request);

        AssertArrayResultResponse(response, expectedId: 1);
    }

    [TestCase(false, TestName = "Single notification")]
    [TestCase(true, TestName = "Batch of notifications")]
    public async Task ProcessJsonRpcRequest_Notifications_AreAnsweredWithEmptyBody(bool batch)
    {
        string notification = $$"""{"jsonrpc":"2.0","method":"{{GetBlobsV1Method}}","params":[[]]}""";
        string request = batch ? $"[{notification},{notification}]" : notification;

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(response, Is.Empty);
        }
    }

    [Test]
    public async Task ProcessJsonRpcRequest_AcceptsBatchDocument()
    {
        string request = CreateBlobsBatchRequest(2);

        string response = await ProcessJsonRpcRequest(request);

        AssertBatchArrayResultResponse(response, 2);
    }

    [Test]
    public async Task ProcessJsonRpcRequest_ContinuesBatchAfterMalformedItem()
    {
        string request = $"[{CreateJsonRpcRequest(idJson: "1")},1,{CreateJsonRpcRequest(idJson: "2")}]";

        string response = await ProcessJsonRpcRequest(request);

        AssertJsonResponse(response, static root =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Array));
                Assert.That(root.GetArrayLength(), Is.EqualTo(3));
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(root[0].GetProperty("id").GetInt32(), Is.EqualTo(1));
                Assert.That(root[1].GetProperty("id").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(root[1].GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InvalidRequest));
                Assert.That(root[2].GetProperty("id").GetInt32(), Is.EqualTo(2));
                Assert.That(root[2].GetProperty("result").ValueKind, Is.EqualTo(JsonValueKind.Array));
            }
        });
    }

    [Test]
    public async Task ProcessJsonRpcRequest_EmptyBatchReturnsInvalidRequest()
    {
        string response = await ProcessJsonRpcRequest("[]");

        AssertJsonResponse(response, static root =>
        {
            Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Object));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(root.GetProperty("id").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(root.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InvalidRequest));
            }
        });
    }

    [Test]
    [NonParallelizable]
    public async Task ProcessJsonRpcRequest_OverMaxRequestBodySize_ReturnsPayloadTooLarge()
    {
        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            CreateJsonRpcRequest(),
            maxRequestBodySize: 1);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status413PayloadTooLarge));
        AssertErrorCodeResponse(response, ErrorCodes.LimitExceeded);
    }

    [Test]
    public async Task ProcessJsonRpcRequest_BodyReadThrowsIOException_ReturnsBadRequestFramedError()
    {
        // Kestrel reports a chunk-size line that overflows Int32 (e.g. "80000000") as a plain
        // IOException rather than a BadHttpRequestException.
        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            new ThrowingReadStream(new IOException("Bad chunk size data.")),
            contentLength: null);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        AssertErrorCodeResponse(response, ErrorCodes.InvalidRequest);
    }

    // The framed 400 renders the exception's Message into the client-visible JSON-RPC error, and this endpoint is
    // reachable unauthenticated, so the transport-layer message must not survive into the response.
    [Test]
    public async Task ProcessJsonRpcRequest_BodyReadThrowsIOException_does_not_echo_the_transport_message()
    {
        const string transportDetail = "Reading the request body timed out due to data arriving too slowly. See MinRequestBodyDataRate. /home/build/src/Kestrel";

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            new ThrowingReadStream(new IOException(transportDetail)),
            contentLength: null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(statusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
            Assert.That(response, Does.Not.Contain("MinRequestBodyDataRate"));
            Assert.That(response, Does.Not.Contain("/home/build"));
            Assert.That(response, Does.Contain("Invalid request body."));
        }
        AssertErrorCodeResponse(response, ErrorCodes.InvalidRequest);
    }

    // A reset connection is a transport failure, not a malformed request: there is no client left to receive a 400,
    // and framing it as one would blame the caller for a dropped connection.
    [Test]
    public void ProcessJsonRpcRequest_BodyReadThrowsConnectionReset_is_not_reframed_as_a_client_error() =>
        Assert.That(async () => await ProcessJsonRpcRequestWithStatus(
                new ThrowingReadStream(new ConnectionResetException("connection reset")),
                contentLength: null),
            Throws.InstanceOf<ConnectionResetException>());

    // A transport failure Kestrel surfaces as a *derived* IOException must keep propagating rather than being
    // reframed as a client error: doing so would blame the caller for a broken connection and, because the 400
    // handler logs at Debug, would leave a real I/O failure with no trace at default log level. The catch tests the
    // exact type for this reason - a bare IOException is how Kestrel reports malformed chunk framing.
    private sealed class DerivedIOException(string message) : IOException(message);

    [Test]
    public void ProcessJsonRpcRequest_BodyReadThrowsDerivedIOException_is_not_reframed_as_a_client_error() =>
        Assert.That(async () => await ProcessJsonRpcRequestWithStatus(
                new ThrowingReadStream(new DerivedIOException("The request stream was aborted.")),
                contentLength: null),
            Throws.InstanceOf<DerivedIOException>());

    // 0x7fffffff is a legitimate chunk size, so it reaches Kestrel's MinRequestBodyDataRate timeout rather than
    // anything this PR touches - the point of the case is that the fix does not over-catch and turn it into a 400.
    // Explicit because it can only reach the 408 after that grace period plus a heartbeat tick elapse, which makes
    // it a multi-second wall-clock test that depends on the runner not being starved. The narrowing itself is
    // pinned instantly by the two IOException propagation tests above.
    [Explicit("~5s: waits out Kestrel's MinRequestBodyDataRate grace period")]
    [TestCase("7fffffff", StatusCodes.Status408RequestTimeout, "Request body read timed out.", TestName = "Chunk size int.MaxValue never completes")]
    public Task Kestrel_ValidButUnfulfilledChunkSize_StillTimesOut(string chunkSizeLine, int expectedStatusCode, string expectedMessage) =>
        Kestrel_MalformedChunkedRequestBody_ReturnsFramedJsonRpcError(chunkSizeLine, expectedStatusCode, expectedMessage);

    [TestCase("80000000", StatusCodes.Status400BadRequest, "Invalid request body.", TestName = "Chunk size int.MaxValue + 1")]
    [TestCase("ffffffff", StatusCodes.Status400BadRequest, "Invalid request body.", TestName = "Chunk size uint.MaxValue")]
    [TestCase("zzz", StatusCodes.Status400BadRequest, "Invalid request body.", TestName = "Non-hex chunk size")]
    public async Task Kestrel_MalformedChunkedRequestBody_ReturnsFramedJsonRpcError(string chunkSizeLine, int expectedStatusCode, string expectedMessage)
    {
        await using KestrelJsonRpcHost host = await KestrelJsonRpcHost.StartAsync(Startup, CreateUrl());
        byte[] request = Encoding.ASCII.GetBytes(
            "POST / HTTP/1.1\r\nHost: h\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n"
            + chunkSizeLine + "\r\n" + CreateJsonRpcRequest());

        (int statusCode, string body) = await host.SendRawAsync(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(statusCode, Is.EqualTo(expectedStatusCode));
            Assert.That(body, Is.Not.Empty, "Expected a framed JSON-RPC error body");
        }
        AssertErrorCodeResponse(body, ErrorCodes.InvalidRequest);
        // Kestrel authors its own text for these - "Bad chunk size data." for "zzz", a MinRequestBodyDataRate
        // message for the 408. This endpoint serves unauthenticated callers, so what reaches them has to be a
        // message this repo authored, which is why the expectation is a literal per status rather than a passthrough.
        AssertJsonResponse(body, root =>
            Assert.That(root.GetProperty("error").GetProperty("message").GetString(), Is.EqualTo(expectedMessage)));
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task ProcessJsonRpcRequest_ReservesDeclaredBodyLengthOnlyForAuthenticatedUrls([Values] bool isAuthenticated, CancellationToken cancellationToken)
    {
        const int declaredLength = 1024 * 1024;
        IJsonRpcProcessor processor = Substitute.For<IJsonRpcProcessor>();
        int bufferLength = -1;
        void CaptureBufferLength(ReadOnlyMemory<byte> request) =>
            bufferLength = MemoryMarshal.TryGetArray(request, out ArraySegment<byte> segment) ? segment.Array!.Length : -1;
        processor.ProcessAsync(Arg.Do<ReadOnlyMemory<byte>>(CaptureBufferLength), Arg.Any<JsonRpcContext>(), Arg.Any<IJsonRpcResponseSink>(),
            Arg.Any<JsonRpcProcessingOptions>(), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
        Startup startup = new(processor, Substitute.For<IJsonRpcService>(), Substitute.For<IJsonRpcLocalStats>(),
            new EthereumJsonSerializer(), new JsonRpcConfig { EnabledModules = [ModuleType.Engine] }, NoAuthentication.Instance);

        await ProcessJsonRpcRequestWithStatus(new MemoryStream(Encoding.UTF8.GetBytes(CreateJsonRpcRequest())), declaredLength,
            startup: startup, isAuthenticated: isAuthenticated).WaitAsync(cancellationToken);

        Assert.That(bufferLength, isAuthenticated ? Is.GreaterThanOrEqualTo(declaredLength) : Is.InRange(1, 4096));
    }

    [Test]
    public async Task ProcessJsonRpcRequest_AuthFailure_ReturnsUnauthorizedError()
    {
        IRpcAuthentication rpcAuthentication = Substitute.For<IRpcAuthentication>();
        rpcAuthentication.Authenticate(Arg.Any<string>()).Returns(Task.FromResult(false));

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            CreateJsonRpcRequest(),
            startup: CreateStartup(rpcAuthentication),
            isAuthenticated: true);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status401Unauthorized));
        AssertErrorCodeResponse(response, ErrorCodes.InvalidRequest);
    }

    [TestCase(false, 1)]
    [TestCase(true, 3)]
    public async Task ProcessJsonRpcRequest_BatchResponseSizeLimitDispatchesExpected(bool isAuthenticated, int expectedDispatches)
    {
        IEngineRpcModule engineModule = CreateEngineModule();
        JsonRpcConfig rpcConfig = new() { EnabledModules = [ModuleType.Engine], MaxBatchResponseBodySize = 1 };
        IRpcAuthentication? rpcAuthentication = isAuthenticated ? Substitute.For<IRpcAuthentication>() : null;
        if (rpcAuthentication is not null)
        {
            rpcAuthentication.Authenticate(Arg.Any<string>()).Returns(Task.FromResult(true));
        }

        string response = await ProcessJsonRpcRequest(
            CreateBlobsBatchRequest(3),
            startup: CreateStartup(rpcAuthentication, engineModule, rpcConfig),
            isAuthenticated: isAuthenticated);

        AssertBatchArrayResultResponse(response, 3, assertItemResults: false);
        await engineModule.Received(expectedDispatches).engine_getBlobsV1(Arg.Any<byte[][]>());
    }

    [Test]
    public async Task ProcessJsonRpcRequest_SerializesTypedErrorData()
    {
        string request = CreateJsonRpcRequest(GetBlobsV2Method);

        string response = await ProcessJsonRpcRequest(request);

        AssertJsonResponse(response, static root =>
        {
            JsonElement error = root.GetProperty("error");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InvalidInput));
                Assert.That(error.GetProperty("data").ValueKind, Is.EqualTo(JsonValueKind.Array));
            }
        });
    }

    [Test]
    public async Task ProcessJsonRpcRequest_StreamsBlobResultsWithoutGenericSerialization()
    {
        ProbeBlobStreamableResult streamableResult = new();
        IEngineRpcModule engineModule = Substitute.For<IEngineRpcModule>();
        engineModule
            .engine_getBlobsV2(Arg.Any<byte[][]>())
            .Returns(Task.FromResult(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Success(streamableResult)));

        string response = await ProcessJsonRpcRequest(
            CreateJsonRpcRequest(GetBlobsV2Method),
            startup: CreateStartup(engineModule: engineModule));

        AssertJsonResponse(response, static root =>
        {
            JsonElement result = root.GetProperty("result");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.GetArrayLength(), Is.EqualTo(1));
                Assert.That(result[0].ValueKind, Is.EqualTo(JsonValueKind.Null));
            }
        });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(streamableResult.WriteCount, Is.EqualTo(1));
            Assert.That(streamableResult.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ProcessJsonRpcRequest_StreamingFailureRecoversOrAbortsAccordingToCommitment(
        [Values(0, 32 * 1024)] int payloadSize,
        [Values] bool flush,
        [Values] bool bufferResponse,
        [Values] bool batch,
        [Values] bool jsonFailure)
    {
        DeferredProbeBlobStreamableResult result = new(async (writer, token) =>
        {
            writer.Write(Encoding.UTF8.GetBytes("[\"" + new string('x', payloadSize)));
            if (flush) await writer.FlushAsync(token);
            if (jsonFailure) throw new JsonException("deferred serialization failure");
            throw new OperationCanceledException();
        });
        IJsonRpcLocalStats stats = Substitute.For<IJsonRpcLocalStats>();
        stats.IsEnabled.Returns(true);
        Startup startup = CreateStreamingStartup(result, bufferResponse, stats);
        string request = CreateJsonRpcRequest(GetBlobsV2Method);
        if (batch) request = "[" + CreateJsonRpcRequest(idJson: "2") + "," + request + "]";
        using MemoryStream requestBody = new(Encoding.UTF8.GetBytes(request));
        using MemoryStream responseBody = new();
        DefaultHttpContext context = new();
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        context.Request.Body = requestBody;
        context.Request.ContentLength = requestBody.Length;
        context.Request.Protocol = "HTTP/1.1";
        IHttpRequestLifetimeFeature lifetime = Substitute.For<IHttpRequestLifetimeFeature>();
        context.Features.Set(lifetime);
        IHttpResponseBodyFeature responseFeature = Substitute.For<IHttpResponseBodyFeature>();
        responseFeature.Stream.Returns(responseBody);
        PipeWriter responseWriter = PipeWriter.Create(responseBody, new StreamPipeWriterOptions(leaveOpen: true));
        responseFeature.Writer.Returns(responseWriter);
        responseFeature.CompleteAsync().Returns(Task.CompletedTask);
        context.Features.Set(responseFeature);
        JsonRpcUrl url = new("http", "127.0.0.1", 0, RpcEndpoint.Http, false, [ModuleType.Engine]);

        try
        {
            bool committed = payloadSize > 16 * 1024 && !bufferResponse;
            if (committed && jsonFailure)
                await Assert.ThrowsAsync<JsonException>(() => startup.ProcessJsonRpcRequestCoreAsync(context, url));
            else if (committed)
                await Assert.ThrowsAsync<OperationCanceledException>(() => startup.ProcessJsonRpcRequestCoreAsync(context, url));
            else
                await startup.ProcessJsonRpcRequestCoreAsync(context, url);
            string response = Encoding.UTF8.GetString(responseBody.ToArray());
            if (committed)
            {
                lifetime.DidNotReceive().Abort();
                await responseFeature.DidNotReceive().CompleteAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(response, Does.Not.Contain("\"error\""));
                    Assert.That(context.Response.ContentLength, Is.Null);
                }
            }
            else
            {
                lifetime.DidNotReceive().Abort();
                await responseFeature.Received(1).CompleteAsync();
                AssertJsonResponse(response, root =>
                {
                    JsonElement envelope = batch ? root[1] : root;
                    using (Assert.EnterMultipleScope())
                    {
                        if (batch) Assert.That(root[0].GetProperty("id").GetInt32(), Is.EqualTo(2));
                        Assert.That(envelope.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(jsonFailure ? ErrorCodes.InternalError : ErrorCodes.Timeout));
                        Assert.That(envelope.GetProperty("id").GetInt32(), Is.EqualTo(1));
                    }
                });
            }
            stats.Received(1).ReportCall(Arg.Is<RpcReport>(report => report.Method == GetBlobsV2Method && !report.Success), Arg.Any<long>(), Arg.Any<long?>());
            Assert.That(result.DisposeCount, Is.EqualTo(1));
        }
        finally
        {
            await responseWriter.CompleteAsync();
        }
    }

    [Test]
    public async Task ProcessJsonRpcRequest_LargeStreamingFailureRecoversOrFailsAccordingToResponseState(
        [Values] bool bufferResponse, [Values] bool flush, [Values] bool timeout, [Values] bool batch)
    {
        DeferredProbeBlobStreamableResult result = new(async (writer, token) =>
        {
            writer.Write(Encoding.UTF8.GetBytes("[\"" + new string('x', 32 * 1024)));
            if (flush) await writer.FlushAsync(token);
            if (timeout) throw new OperationCanceledException();
            throw new InvalidOperationException("deferred execution failure");
        });
        Startup startup = CreateStreamingStartup(result, bufferResponse);
        JsonRpcUrl url = new("http", "127.0.0.1", 0, RpcEndpoint.Http, false, [ModuleType.Engine]);
        await using KestrelJsonRpcHost host = await KestrelJsonRpcHost.StartAsync(startup, url);

        string request = CreateJsonRpcRequest(GetBlobsV2Method);
        if (batch) request = "[" + CreateJsonRpcRequest(idJson: "2") + "," + request + "]";
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        if (bufferResponse)
        {
            (int statusCode, string response) = await host.PostWithStatusAsync(request, deadline.Token);
            using JsonDocument document = JsonDocument.Parse(response);
            JsonElement envelope = batch ? document.RootElement[1] : document.RootElement;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK));
                Assert.That(envelope.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(timeout ? ErrorCodes.Timeout : ErrorCodes.InternalError));
                if (batch) Assert.That(document.RootElement[0].GetProperty("id").GetInt32(), Is.EqualTo(2));
            }
        }
        else if (flush)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => host.PostAsync(request, deadline.Token));
        }
        else
        {
            (int statusCode, string response) = await host.PostWithStatusAsync(request, deadline.Token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(statusCode, Is.EqualTo(StatusCodes.Status500InternalServerError));
                Assert.That(response, Is.Empty);
            }
        }
        Assert.That(result.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public async Task ProcessJsonRpcRequest_BufferedStreamedResponseIsComplete(
        [Values(0, 32 * 1024)] int payloadSize, [Values] bool batch, [Values] bool fail)
    {
        string payload = new('x', payloadSize);
        DeferredProbeBlobStreamableResult result = new(async (writer, token) =>
        {
            writer.Write(Encoding.UTF8.GetBytes("[\"" + payload + "\""));
            await writer.FlushAsync(token);
            if (fail) throw new InvalidOperationException("deferred execution failure");
            writer.Write("]"u8);
        });
        Startup startup = CreateStreamingStartup(result, bufferResponse: true);
        JsonRpcUrl url = new("http", "127.0.0.1", 0, RpcEndpoint.Http, false, [ModuleType.Engine]);
        await using KestrelJsonRpcHost host = await KestrelJsonRpcHost.StartAsync(startup, url);
        string request = CreateJsonRpcRequest(GetBlobsV2Method);
        if (batch) request = "[" + CreateJsonRpcRequest(idJson: "2") + "," + request + "]";

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        string response = await host.PostAsync(request, deadline.Token);

        AssertJsonResponse(response, root =>
        {
            JsonElement envelope = batch ? root[1] : root;
            using (Assert.EnterMultipleScope())
            {
                if (batch) Assert.That(root[0].GetProperty("id").GetInt32(), Is.EqualTo(2));
                if (fail) Assert.That(envelope.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InternalError));
                else Assert.That(envelope.GetProperty("result")[0].GetString(), Is.EqualTo(payload));
            }
        });
    }

    [Test]
    [NonParallelizable]
    public async Task ProcessJsonRpcRequest_Deferred_resource_error_reports_failure_and_service_unavailable(
        [Values] bool bufferResponse, [Values] bool batch,
        [Values(ErrorCodes.LimitExceeded, ErrorCodes.ModuleTimeout)] int errorCode)
    {
        Exception failure = errorCode == ErrorCodes.LimitExceeded
            ? new LimitExceededException("limit")
            : new ModuleRentalTimeoutException("module timeout");
        DeferredProbeBlobStreamableResult result = new((_, _) => throw failure);
        IJsonRpcLocalStats stats = Substitute.For<IJsonRpcLocalStats>();
        stats.IsEnabled.Returns(true);
        Startup startup = CreateStreamingStartup(result, bufferResponse, stats);
        string request = CreateJsonRpcRequest(GetBlobsV2Method);
        if (batch) request = "[" + request + "]";
        long successes = JsonRpcMetrics.JsonRpcSuccesses;
        long errors = JsonRpcMetrics.JsonRpcErrors;

        JsonRpcUrl url = new("http", "127.0.0.1", 0, RpcEndpoint.Http, false, [ModuleType.Engine]);
        await using KestrelJsonRpcHost host = await KestrelJsonRpcHost.StartAsync(startup, url);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        (int statusCode, string response) = await host.PostWithStatusAsync(request, deadline.Token);

        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement envelope = batch ? document.RootElement[0] : document.RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(statusCode, Is.EqualTo(batch ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable));
            Assert.That(envelope.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(errorCode));
            Assert.That(JsonRpcMetrics.JsonRpcSuccesses - successes, Is.Zero);
            Assert.That(JsonRpcMetrics.JsonRpcErrors - errors, Is.EqualTo(1));
            Assert.That(result.WriteCount, Is.EqualTo(1));
            Assert.That(result.DisposeCount, Is.EqualTo(1));
        }
        stats.Received(1).ReportCall(Arg.Is<RpcReport>(report => report.Method == GetBlobsV2Method && !report.Success), Arg.Any<long>(), Arg.Any<long?>());
    }

    [Test]
    [NonParallelizable]
    public async Task ProcessJsonRpcRequest_Streamed_success_records_final_outcome([Values] bool bufferResponse, [Values] bool batch)
    {
        DeferredProbeBlobStreamableResult result = new((writer, _) =>
        {
            writer.Write("[null]"u8);
            return ValueTask.CompletedTask;
        });
        IJsonRpcLocalStats stats = Substitute.For<IJsonRpcLocalStats>();
        stats.IsEnabled.Returns(true);
        Startup startup = CreateStreamingStartup(result, bufferResponse, stats);
        string request = CreateJsonRpcRequest(GetBlobsV2Method);
        if (batch) request = "[" + request + "]";
        long successes = JsonRpcMetrics.JsonRpcSuccesses;
        long errors = JsonRpcMetrics.JsonRpcErrors;

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(request, startup: startup);

        using JsonDocument document = JsonDocument.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((batch ? document.RootElement[0] : document.RootElement).GetProperty("result").GetArrayLength(), Is.EqualTo(1));
            Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(JsonRpcMetrics.JsonRpcSuccesses - successes, Is.EqualTo(1));
            Assert.That(JsonRpcMetrics.JsonRpcErrors - errors, Is.Zero);
        }
        stats.Received(1).ReportCall(Arg.Is<RpcReport>(report => report.Method == GetBlobsV2Method && report.Success), Arg.Any<long>(), Arg.Any<long?>());
    }

    [Test]
    [NonParallelizable]
    public async Task ProcessJsonRpcRequest_DebugDeadlineReportsFailureThroughKestrel(
        [Values(nameof(IDebugRpcModule.debug_traceBlockByNumber), nameof(IDebugRpcModule.debug_traceBlockByHash))] string method,
        [Values] bool bufferResponse, [Values] bool flush, [Values] bool batch,
        [Values(0, 32 * 1024)] int payloadSize, [Values(true, false)] bool ownedDeadline)
    {
        using CancellationTokenSource resultCancellation = new();
        using GethLikeTxTraceStreamingBlockResult result = new((writer, pipe, token) =>
        {
            if (!ownedDeadline)
            {
                using GethLikeBlockEnvelopeStreamingTracer tracer = new(GethTraceOptions.Default, writer, pipe, token);
                using (((IBlockTracer)tracer).StartNewTxTrace(Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject))
                {
                    writer.WriteStartObject();
                    writer.WriteString("memory", new string('a', payloadSize == 0 ? 1 : payloadSize));
                    writer.WriteEndObject();
                    writer.Flush();
                    if (flush) pipe!.FlushAsync(token).GetAwaiter().GetResult();
                    throw new InvalidOperationException("sentinel control");
                }
            }
            writer.WriteStringValue(new string('x', payloadSize));
            writer.Flush();
            if (flush) pipe!.FlushAsync(token).GetAwaiter().GetResult();
            throw RpcTest.CreateTraceDeadlineException();
        }, resultCancellation, NullLogger.Instance)
        { PropagateExecutionTimeout = true };
        IDebugRpcModule debugModule = Substitute.For<IDebugRpcModule>();
        debugModule.debug_traceBlockByNumber(Arg.Any<BlockParameter>(), Arg.Any<GethTraceOptions>(), Arg.Any<CancellationToken>())
            .Returns(ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Success(result));
        debugModule.debug_traceBlockByHash(Arg.Any<Hash256>(), Arg.Any<GethTraceOptions>(), Arg.Any<CancellationToken>())
            .Returns(ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Success(result));
        IJsonRpcLocalStats stats = Substitute.For<IJsonRpcLocalStats>();
        stats.IsEnabled.Returns(true);
        TaskCompletionSource<RpcReport> reported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        stats.When(value => value.ReportCall(Arg.Any<RpcReport>(), Arg.Any<long>(), Arg.Any<long?>()))
            .Do(call =>
            {
                RpcReport report = call.ArgAt<RpcReport>(0);
                if (report.Method == method) reported.TrySetResult(report);
            });
        Startup startup = CreateStartup(rpcConfig: new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine, ModuleType.Debug],
            BufferResponses = bufferResponse
        }, jsonRpcLocalStats: stats, debugModule: debugModule);
        string selector = method == nameof(IDebugRpcModule.debug_traceBlockByNumber)
            ? ownedDeadline ? "\"latest\"" : "\"0x1\""
            : JsonSerializer.Serialize(TestItem.KeccakA.ToString());
        string request = ownedDeadline
            ? CreateJsonRpcRequest(method, paramsJson: "[" + selector + ",{\"streamMode\":true}]")
            : CreateJsonRpcRequest(method, idJson: "7", paramsJson: "[" + selector + "]");
        if (batch) request = "[" + CreateJsonRpcRequest(idJson: ownedDeadline ? "2" : "1") + "," + request + "]";
        long successes = JsonRpcMetrics.JsonRpcSuccesses;
        long errors = JsonRpcMetrics.JsonRpcErrors;
        JsonRpcUrl url = new("http", "127.0.0.1", 0, RpcEndpoint.Http, false, [ModuleType.Engine, ModuleType.Debug]);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using (KestrelJsonRpcHost host = await KestrelJsonRpcHost.StartAsync(startup, url))
        {
            if (!ownedDeadline)
            {
                (int statusCode, string response) = await host.PostWithStatusAsync(request, deadline.Token);
                using JsonDocument document = JsonDocument.Parse(response);
                if (batch)
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(document.RootElement.ValueKind, Is.EqualTo(JsonValueKind.Array));
                        Assert.That(document.RootElement.GetArrayLength(), Is.EqualTo(2));
                    }
                }
                JsonElement envelope = batch ? document.RootElement[1] : document.RootElement;
                Assert.That(envelope.TryGetProperty("result", out JsonElement traces), Is.True);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(traces.ValueKind, Is.EqualTo(JsonValueKind.Array));
                    Assert.That(traces.GetArrayLength(), Is.EqualTo(2));
                }
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK));
                    Assert.That(envelope.GetProperty("id").GetInt32(), Is.EqualTo(7));
                    Assert.That(envelope.TryGetProperty("error", out _), Is.False);
                    Assert.That(traces[0].GetProperty("txHash").GetString(), Is.EqualTo(TestItem.KeccakA.ToString()));
                    Assert.That(traces[0].GetProperty("result").GetProperty("failed").GetBoolean(), Is.True);
                    Assert.That(traces[0].GetProperty("result").GetProperty("structLogs").GetArrayLength(), Is.EqualTo(1));
                    Assert.That(traces[1].GetProperty("errorCode").GetInt32(), Is.EqualTo(ErrorCodes.InternalError));
                    Assert.That(traces[1].GetProperty("error").GetString(), Does.Contain("sentinel control"));
                    if (batch)
                    {
                        Assert.That(document.RootElement[0].GetProperty("id").GetInt32(), Is.EqualTo(1));
                        Assert.That(document.RootElement[0].TryGetProperty("result", out _), Is.True);
                    }
                }
            }
            else if (bufferResponse || payloadSize == 0)
            {
                (int statusCode, string response) = await host.PostWithStatusAsync(request, deadline.Token);
                using JsonDocument document = JsonDocument.Parse(response);
                if (batch)
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(document.RootElement.ValueKind, Is.EqualTo(JsonValueKind.Array));
                        Assert.That(document.RootElement.GetArrayLength(), Is.EqualTo(2));
                    }
                }
                JsonElement envelope = batch ? document.RootElement[1] : document.RootElement;
                Assert.That(envelope.TryGetProperty("error", out JsonElement error), Is.True);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK));
                    Assert.That(envelope.GetProperty("id").GetInt32(), Is.EqualTo(1));
                    Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InvalidInput));
                    Assert.That(error.GetProperty("message").GetString(), Is.EqualTo("execution timeout"));
                    Assert.That(envelope.TryGetProperty("result", out _), Is.False);
                    if (batch) Assert.That(document.RootElement[0].GetProperty("id").GetInt32(), Is.EqualTo(2));
                }
            }
            else if (flush) await Assert.ThrowsAsync<HttpRequestException>(() => host.PostAsync(request, deadline.Token));
            else
            {
                (int statusCode, string response) = await host.PostWithStatusAsync(request, deadline.Token);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(statusCode, Is.EqualTo(StatusCodes.Status500InternalServerError));
                    Assert.That(response, Is.Empty);
                }
            }
            RpcReport report = await reported.Task.WaitAsync(deadline.Token);
            Assert.That(report.Success, Is.EqualTo(!ownedDeadline));
        }
        stats.Received(1).ReportCall(Arg.Is<RpcReport>(report => report.Method == method && report.Success == !ownedDeadline), Arg.Any<long>(), Arg.Any<long?>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => resultCancellation.Token, Throws.TypeOf<ObjectDisposedException>(),
                "the pipeline must release the result's source before fixture cleanup");
            Assert.That(JsonRpcMetrics.JsonRpcSuccesses - successes, Is.EqualTo((batch ? 1 : 0) + (ownedDeadline ? 0 : 1)));
            Assert.That(JsonRpcMetrics.JsonRpcErrors - errors, Is.EqualTo(ownedDeadline ? 1 : 0));
        }
    }

    private static Startup CreateStreamingStartup(ProbeBlobStreamableResult result, bool bufferResponse, IJsonRpcLocalStats? stats = null)
    {
        IEngineRpcModule engineModule = CreateEngineModule();
        engineModule.engine_getBlobsV2(Arg.Any<byte[][]>())
            .Returns(Task.FromResult(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Success(result)));
        return CreateStartup(engineModule: engineModule, rpcConfig: new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            BufferResponses = bufferResponse
        }, jsonRpcLocalStats: stats);
    }

    [Test]
    public async Task HttpJsonRpcResponseSink_SerializesHexBytesResult()
    {
        byte[] bytes = GC.AllocateUninitializedArray<byte>(32 * 1024);
        Array.Fill(bytes, (byte)0xaa);
        string expectedValue = "0x" + new string('a', bytes.Length * 2);

        string response = await WriteHttpJsonRpcResponse(
            new JsonRpcSuccessResponse { Id = JsonRpcId.FromObject(1), Result = new HexBytes(bytes) },
            "eth_call");

        Assert.That(response, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{expectedValue}\",\"id\":1}}"));
    }

    [TestCaseSource(nameof(SimpleResultCases))]
    public async Task HttpJsonRpcResponseSink_SerializesSimpleResultWithRpcShape(object value, string expectedResultJson)
    {
        string response = await WriteHttpJsonRpcResponse(new JsonRpcSuccessResponse { Id = JsonRpcId.FromObject(1), Result = value });

        Assert.That(response, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":{expectedResultJson},\"id\":1}}"));
    }

    [Test]
    public async Task HttpJsonRpcResponseSink_OmitsNullErrorData()
    {
        string response = await WriteHttpJsonRpcResponse(new JsonRpcErrorResponse
        {
            Id = JsonRpcId.FromObject(1),
            Error = new Error { Code = ErrorCodes.ExecutionError, Message = "out of gas" }
        });

        Assert.That(response, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"out of gas\"},\"id\":1}"));
    }

    [TestCase(true, "HTTP/1.1", true)]
    [TestCase(true, "HTTP/2", false)]
    [TestCase(false, "HTTP/1.1", true)]
    public async Task HttpJsonRpcResponseSink_SetsContentLengthForUnflushedHttp11Response(
        bool isAuthenticated,
        string protocol,
        bool expectedContentLength)
    {
        HttpJsonRpcResponseSinkFixture fixture = CreateHttpJsonRpcResponseSink(isAuthenticated: isAuthenticated);
        fixture.Context.Request.Protocol = protocol;
        JsonRpcSuccessResponse response = new() { Id = JsonRpcId.FromObject(1), Result = "ok" };

        await fixture.Sink.WriteSingleAsync(response, new RpcReport("test", 0, true), CancellationToken.None);
        long bytesWritten = fixture.Sink.BytesWritten;
        await fixture.Sink.CompleteAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Context.Response.ContentLength, expectedContentLength ? Is.EqualTo(bytesWritten) : Is.Null);
            Assert.That(fixture.ResponseBody.Length, Is.EqualTo(bytesWritten));
        }
    }

    [Test]
    public async Task HttpJsonRpcResponseSink_DoesNotSetContentLengthAfterStreamFlush()
    {
        bool hasStarted = false;
        IHttpResponseFeature responseFeature = Substitute.For<IHttpResponseFeature>();
        responseFeature.Headers.Returns(new HeaderDictionary());
        responseFeature.HasStarted.Returns(_ => hasStarted);
        HttpJsonRpcResponseSinkFixture fixture = CreateHttpJsonRpcResponseSink(
            isAuthenticated: true,
            responseFeature: responseFeature);
        fixture.Context.Request.Protocol = "HTTP/1.1";
        JsonRpcSuccessResponse response = new()
        {
            Id = JsonRpcId.FromObject(1),
            Result = new FlushingStreamableResult(() => hasStarted = true)
        };

        await fixture.Sink.WriteSingleAsync(response, new RpcReport(GetBlobsV2Method, 0, true), CancellationToken.None);
        await fixture.Sink.CompleteAsync(CancellationToken.None);

        Assert.That(fixture.Context.Response.ContentLength, Is.Null);
    }

    [Test]
    public async Task HttpJsonRpcResponseSink_SendsBoundedStreamableResultWithContentLength([Values] bool isAuthenticated)
    {
        bool hasStarted = false;
        IHttpResponseFeature responseFeature = Substitute.For<IHttpResponseFeature>();
        responseFeature.Headers.Returns(new HeaderDictionary());
        responseFeature.HasStarted.Returns(_ => hasStarted);
        HttpJsonRpcResponseSinkFixture fixture = CreateHttpJsonRpcResponseSink(
            isAuthenticated: isAuthenticated,
            responseFeature: responseFeature);
        fixture.Context.Request.Protocol = "HTTP/1.1";
        JsonRpcSuccessResponse response = new()
        {
            Id = JsonRpcId.FromObject(1),
            Result = new BoundedFlushingStreamableResult(() => hasStarted = true)
        };

        await fixture.Sink.WriteSingleAsync(response, new RpcReport(GetBlobsV2Method, 0, true), CancellationToken.None);
        long bytesWritten = fixture.Sink.BytesWritten;

        Assert.That(fixture.ResponseBody.Length, isAuthenticated ? Is.Zero : Is.GreaterThan(0));

        await fixture.Sink.CompleteAsync(CancellationToken.None);
        long? expectedContentLength = isAuthenticated ? bytesWritten : null;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Context.Response.HasStarted, Is.True);
            Assert.That(fixture.Context.Response.ContentLength, Is.EqualTo(expectedContentLength));
            Assert.That(Encoding.UTF8.GetString(fixture.ResponseBody.ToArray()), Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":[null],\"id\":1}"));
        }
    }

    [Test]
    public void Engine_response_is_eligible_for_buffering(
        [Values(typeof(BlobsV1DirectResponse), typeof(BlobsV2DirectResponse), typeof(GetPayloadV5DirectResponse), typeof(GetPayloadV6DirectResponse))]
        Type responseType)
        => Assert.That(typeof(IBoundedStreamableResult).IsAssignableFrom(responseType), Is.True);

    [Test]
    public async Task HttpJsonRpcResponseSink_StreamsBlobsV4DirectResponseBeforeCompletion()
    {
        BlobCellsAndProofs?[] entries = ArrayPool<BlobCellsAndProofs?>.Shared.Rent(1);
        byte[] cell = new byte[CkzgLib.Ckzg.BytesPerCell];
        byte[] proof = new byte[CkzgLib.Ckzg.BytesPerProof];
        entries[0] = new BlobCellsAndProofs
        {
            Available = true,
            // Four cells put the encoded result above the streaming flush threshold.
            BlobCells = [cell, cell, cell, cell],
            Proofs = [proof, proof, proof, proof]
        };

        BlobsV4DirectResponse result = new(entries, 1);
        using JsonRpcSuccessResponse response = new()
        {
            Id = JsonRpcId.FromObject(1),
            Result = result
        };
        HttpJsonRpcResponseSinkFixture fixture = CreateHttpJsonRpcResponseSink(isAuthenticated: true);
        fixture.Context.Request.Protocol = "HTTP/1.1";

        await fixture.Sink.WriteSingleAsync(response, new RpcReport("engine_getBlobsV4", 0, true), CancellationToken.None);

        long responseBodyLengthBeforeCompletion = fixture.ResponseBody.Length;

        await fixture.Sink.CompleteAsync(CancellationToken.None);

        Assert.That(responseBodyLengthBeforeCompletion, Is.GreaterThan(0));

        using JsonDocument document = JsonDocument.Parse(fixture.ResponseBody.ToArray());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.RootElement.GetProperty("jsonrpc").GetString(), Is.EqualTo("2.0"));
            Assert.That(document.RootElement.GetProperty("result")[0].GetProperty("blob_cells").GetArrayLength(), Is.EqualTo(4));
            Assert.That(document.RootElement.GetProperty("result")[0].GetProperty("proofs").GetArrayLength(), Is.EqualTo(4));
            Assert.That(document.RootElement.GetProperty("id").GetInt64(), Is.EqualTo(1));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task HttpJsonRpcResponseSink_LimitsConcurrentForcedBuffering()
    {
        bool fallbackHasStarted = false;
        HttpJsonRpcResponseSinkFixture first = CreateHttpJsonRpcResponseSink(
            isAuthenticated: true,
            responseFeature: CreateResponseFeature(() => false));
        HttpJsonRpcResponseSinkFixture second = CreateHttpJsonRpcResponseSink(
            isAuthenticated: true,
            responseFeature: CreateResponseFeature(() => false));
        first.Context.Request.Protocol = "HTTP/1.1";
        second.Context.Request.Protocol = "HTTP/1.1";
        HttpJsonRpcResponseSinkFixture afterCompletion = default;
        HttpJsonRpcResponseSinkFixture afterAbort = default;

        try
        {
            await first.Sink.WriteSingleAsync(
                new JsonRpcSuccessResponse { Id = JsonRpcId.FromObject(1), Result = new BoundedFlushingStreamableResult() },
                new RpcReport(GetBlobsV2Method, 0, true),
                CancellationToken.None);
            await second.Sink.WriteSingleAsync(
                new JsonRpcSuccessResponse { Id = JsonRpcId.FromObject(2), Result = new BoundedFlushingStreamableResult() },
                new RpcReport(GetBlobsV2Method, 0, true),
                CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.Context.Response.HasStarted, Is.False);
                Assert.That(first.Context.Response.ContentLength, Is.Null);
                Assert.That(first.ResponseBody.Length, Is.Zero);
                Assert.That(second.Context.Response.HasStarted, Is.False);
                Assert.That(second.Context.Response.ContentLength, Is.Null);
                Assert.That(second.ResponseBody.Length, Is.Zero);
            }

            HttpJsonRpcResponseSinkFixture fallback = CreateHttpJsonRpcResponseSink(
                isAuthenticated: true,
                responseFeature: CreateResponseFeature(() => fallbackHasStarted));
            fallback.Context.Request.Protocol = "HTTP/1.1";
            await fallback.Sink.WriteSingleAsync(
                new JsonRpcSuccessResponse
                {
                    Id = JsonRpcId.FromObject(3),
                    Result = new BoundedFlushingStreamableResult(() => fallbackHasStarted = true)
                },
                new RpcReport(GetBlobsV2Method, 0, true),
                CancellationToken.None);
            long fallbackBytes = fallback.Sink.BytesWritten;
            await fallback.Sink.CompleteAsync(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(fallback.Context.Response.HasStarted, Is.True);
                Assert.That(fallback.Context.Response.ContentLength, Is.Null);
                Assert.That(fallback.ResponseBody.Length, Is.EqualTo(fallbackBytes));
            }

            long firstBytes = first.Sink.BytesWritten;
            await first.Sink.CompleteAsync(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.Context.Response.HasStarted, Is.False);
                Assert.That(first.Context.Response.ContentLength, Is.EqualTo(firstBytes));
                Assert.That(first.ResponseBody.Length, Is.EqualTo(firstBytes));
            }

            afterCompletion = CreateHttpJsonRpcResponseSink(
                isAuthenticated: true,
                responseFeature: CreateResponseFeature(() => false));
            afterCompletion.Context.Request.Protocol = "HTTP/1.1";
            await afterCompletion.Sink.WriteSingleAsync(
                new JsonRpcSuccessResponse { Id = JsonRpcId.FromObject(4), Result = new BoundedFlushingStreamableResult() },
                new RpcReport(GetBlobsV2Method, 0, true),
                CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(afterCompletion.Context.Response.HasStarted, Is.False);
                Assert.That(afterCompletion.Context.Response.ContentLength, Is.Null);
                Assert.That(afterCompletion.ResponseBody.Length, Is.Zero);
            }

            second.Sink.Abort(abortTransport: false);
            afterAbort = CreateHttpJsonRpcResponseSink(
                isAuthenticated: true,
                responseFeature: CreateResponseFeature(() => false));
            afterAbort.Context.Request.Protocol = "HTTP/1.1";
            await afterAbort.Sink.WriteSingleAsync(
                new JsonRpcSuccessResponse { Id = JsonRpcId.FromObject(5), Result = new BoundedFlushingStreamableResult() },
                new RpcReport(GetBlobsV2Method, 0, true),
                CancellationToken.None);
            Assert.That(afterAbort.ResponseBody.Length, Is.Zero);
            long afterAbortBytes = afterAbort.Sink.BytesWritten;
            await afterAbort.Sink.CompleteAsync(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(afterAbort.Context.Response.HasStarted, Is.False);
                Assert.That(afterAbort.Context.Response.ContentLength, Is.EqualTo(afterAbortBytes));
                Assert.That(afterAbort.ResponseBody.Length, Is.EqualTo(afterAbortBytes));
            }
        }
        finally
        {
            first.Sink.Abort(abortTransport: false);
            second.Sink.Abort(abortTransport: false);
            afterCompletion.Sink?.Abort(abortTransport: false);
            afterAbort.Sink?.Abort(abortTransport: false);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task HttpJsonRpcResponseSink_ReportsStreamableFlushCount()
    {
        HttpJsonRpcResponseSinkFixture fixture = CreateHttpJsonRpcResponseSink(isAuthenticated: true, enableLocalStats: true);

        JsonRpcSuccessResponse response = new()
        {
            Id = JsonRpcId.FromObject(1),
            Result = new FlushingStreamableResult()
        };

        await WriteHttpJsonRpcResponseAndAssertReported(fixture, response, GetBlobsV2Method);

        Assert.That(fixture.Context.Response.ContentType, Is.EqualTo("application/json"));
    }

    [Test]
    [NonParallelizable]
    public async Task HttpJsonRpcResponseSink_ReportsBufferedSerializedShape()
    {
        HttpJsonRpcResponseSinkFixture fixture = CreateHttpJsonRpcResponseSink(new JsonRpcConfig { BufferResponses = true }, enableLocalStats: true);

        await WriteHttpJsonRpcResponseAndAssertReported(fixture,
            new JsonRpcSuccessResponse { Id = JsonRpcId.FromObject(1), Result = new string('x', 8 * 1024) },
            "eth_chainId");
    }

    [TestCase("127.0.0.1", true)]
    [TestCase("::1", true)]
    [TestCase("10.1.2.3", true)]
    [TestCase("172.16.0.1", true)]
    [TestCase("172.31.255.255", true)]
    [TestCase("172.32.0.1", false)]
    [TestCase("192.168.1.1", true)]
    [TestCase("8.8.8.8", false)]
    public void IsTrustedSource_RecognizesBuiltInNetworks(string remoteIp, bool expected)
    {
        bool isTrusted = Startup.IsTrustedSource(IPAddress.Parse(remoteIp), []);

        Assert.That(isTrusted, Is.EqualTo(expected));
    }

    [Test]
    public void IsTrustedSource_AcceptsAdditionalTrustedNetworks()
    {
        TrustedCidr[] networks = Startup.ParseTrustedNetworks(["100.64.0.0/10"], nameof(IJsonRpcConfig.AdditionalTrustedNetworks), LimboLogs.Instance.GetClassLogger<StartupTests>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Startup.IsTrustedSource(IPAddress.Parse("100.64.1.2"), networks), Is.True);
            Assert.That(Startup.IsTrustedSource(IPAddress.Parse("100.128.1.2"), networks), Is.False);
        }
    }

    [Test]
    public void TrustedEngineNewPayloadPost_UsesHttpFastLaneAndKeepsAuthenticatedUrl()
    {
        JsonRpcUrl engineUrl = CreateUrl(isAuthenticated: true);
        DefaultHttpContext ctx = CreateFastLaneContext(engineUrl.Port);

        bool usesFastLane = Startup.TryGetTrustedHttpJsonRpcUrl(ctx, new TestJsonRpcUrlCollection(engineUrl), [], out JsonRpcUrl? resolvedUrl);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(usesFastLane, Is.True);
            Assert.That(resolvedUrl, Is.SameAs(engineUrl));
        }
        Assert.That(resolvedUrl!.IsAuthenticated, Is.True);
    }

    [TestCase("GET", "application/json", "127.0.0.1", RpcEndpoint.Http, false)]
    [TestCase("POST", "text/plain", "127.0.0.1", RpcEndpoint.Http, false)]
    [TestCase("POST", "application/json", "8.8.8.8", RpcEndpoint.Http, false)]
    [TestCase("POST", "application/json", "127.0.0.1", RpcEndpoint.Ws, false)]
    [TestCase("POST", "application/json", "127.0.0.1", RpcEndpoint.Http, true)]
    [TestCase("POST", "application/json; charset=utf-8", "127.0.0.1", RpcEndpoint.Http, true)]
    [TestCase("POST", "application/json", "127.0.0.1", RpcEndpoint.Http, false, "http://example.com")]
    public void TrustedHttpFastLane_RequiresTrustedJsonHttpPost(
        string method,
        string contentType,
        string remoteIp,
        RpcEndpoint endpoint,
        bool expected,
        string? origin = null)
    {
        JsonRpcUrl jsonRpcUrl = CreateUrl(endpoint: endpoint);
        DefaultHttpContext ctx = CreateFastLaneContext(jsonRpcUrl.Port, method, contentType, IPAddress.Parse(remoteIp));
        if (origin is not null)
        {
            ctx.Request.Headers.Origin = origin;
        }

        bool usesFastLane = Startup.TryGetTrustedHttpJsonRpcUrl(ctx, new TestJsonRpcUrlCollection(jsonRpcUrl), [], out _);

        Assert.That(usesFastLane, Is.EqualTo(expected));
    }

    [TestCase("gzip")]
    [TestCase("x-gzip")]
    [TestCase("deflate")]
    [TestCase("br")]
    [TestCase("GZIP")]
    [TestCase(" gzip ")]
    public async Task ProcessJsonRpcRequest_DecompressesBodyWhenEnabled(string contentEncoding)
    {
        Startup startup = CreateStartup(rpcConfig: new JsonRpcConfig { EnabledModules = [ModuleType.Engine], RequestDecompressionEnabled = true });
        byte[] compressed = Compress(CreateJsonRpcRequest(), contentEncoding.Trim());

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            new MemoryStream(compressed), compressed.Length, startup: startup,
            configureContext: ctx => ctx.Request.Headers.ContentEncoding = contentEncoding,
            useRequestDecompressionMiddleware: true);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK));
        AssertArrayResultResponse(response);
    }

    [TestCase(false, "identity")]
    [TestCase(true, "identity")]
    [TestCase(false, "")]
    [TestCase(true, "")]
    [TestCase(false, "gzip")]
    [TestCase(false, "zstd")]
    public async Task ProcessJsonRpcRequest_ContentEncoding_IsNotDecoded(bool decompressionEnabled, string contentEncoding)
    {
        Startup startup = CreateStartup(rpcConfig: new JsonRpcConfig { EnabledModules = [ModuleType.Engine], RequestDecompressionEnabled = decompressionEnabled });
        byte[] request = Encoding.UTF8.GetBytes(CreateJsonRpcRequest());

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            new MemoryStream(request), request.Length, startup: startup,
            configureContext: ctx => ctx.Request.Headers.ContentEncoding = contentEncoding,
            useRequestDecompressionMiddleware: true);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK));
        AssertArrayResultResponse(response);
    }

    [Test]
    public async Task ProcessJsonRpcRequest_CompressedBodyWhenDisabled_UsesLegacyParseError()
    {
        byte[] compressed = Compress(CreateJsonRpcRequest(), "gzip");

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            new MemoryStream(compressed), compressed.Length,
            configureContext: static ctx => ctx.Request.Headers.ContentEncoding = "gzip");

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        AssertErrorCodeResponse(response, ErrorCodes.ParseError);
    }

    [TestCase("zstd")]
    [TestCase("compress")]
    [TestCase("gzip, br")]
    public async Task ProcessJsonRpcRequest_UnsupportedContentEncoding_ReturnsUnsupportedMediaType(string contentEncoding)
    {
        Startup startup = CreateStartup(rpcConfig: new JsonRpcConfig { EnabledModules = [ModuleType.Engine], RequestDecompressionEnabled = true });
        byte[] request = Encoding.UTF8.GetBytes(CreateJsonRpcRequest());

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            new MemoryStream(request), request.Length, startup: startup,
            configureContext: ctx => ctx.Request.Headers.ContentEncoding = contentEncoding,
            useRequestDecompressionMiddleware: true);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status415UnsupportedMediaType));
        AssertErrorCodeResponse(response, ErrorCodes.InvalidRequest);
    }

    [Test]
    public async Task ProcessJsonRpcRequest_CompressedBodyWithoutSizeLimit_RequiresConfiguredSizeLimit()
    {
        Startup startup = CreateStartup(rpcConfig: new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            MaxRequestBodySize = null,
            RequestDecompressionEnabled = true
        });
        byte[] compressed = Compress(CreateJsonRpcRequest(), "gzip");

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            new MemoryStream(compressed), compressed.Length, startup: startup,
            configureContext: static ctx => ctx.Request.Headers.ContentEncoding = "gzip",
            useRequestDecompressionMiddleware: true);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status415UnsupportedMediaType));
        AssertJsonResponse(response, static root =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(root.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InvalidRequest));
                Assert.That(root.GetProperty("error").GetProperty("message").GetString(), Is.EqualTo("Compressed request bodies require a configured size limit."));
            }
        });
    }

    [TestCase("")]
    [TestCase("identity")]
    public async Task ProcessJsonRpcRequest_UncompressedBodyWithoutSizeLimit_IsAccepted(string contentEncoding)
    {
        Startup startup = CreateStartup(rpcConfig: new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            MaxRequestBodySize = null,
            RequestDecompressionEnabled = true
        });
        byte[] request = Encoding.UTF8.GetBytes(CreateJsonRpcRequest());

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            new MemoryStream(request), request.Length, startup: startup,
            configureContext: ctx => ctx.Request.Headers.ContentEncoding = contentEncoding,
            useRequestDecompressionMiddleware: true);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK));
        AssertArrayResultResponse(response);
    }

    [TestCase("gzip")]
    [TestCase("deflate")]
    [TestCase("br")]
    public async Task ProcessJsonRpcRequest_DecompressedBodyOverMaxRequestBodySize_ReturnsPayloadTooLarge(string contentEncoding)
    {
        Startup startup = CreateStartup(rpcConfig: new JsonRpcConfig { EnabledModules = [ModuleType.Engine], RequestDecompressionEnabled = true });
        // Whitespace compresses to almost nothing, so the compressed body is well under the limit that the decompressed one exceeds.
        string request = CreateJsonRpcRequest() + new string(' ', 64 * 1024);
        byte[] compressed = Compress(request, contentEncoding);
        const long maxRequestBodySize = 16 * 1024;
        Assert.That(compressed.Length, Is.LessThan(maxRequestBodySize));

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            new MemoryStream(compressed), compressed.Length, maxRequestBodySize, startup,
            configureContext: ctx => ctx.Request.Headers.ContentEncoding = contentEncoding,
            useRequestDecompressionMiddleware: true);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status413PayloadTooLarge));
        AssertErrorCodeResponse(response, ErrorCodes.LimitExceeded);
    }

    [Test]
    public async Task ProcessJsonRpcRequest_DecompressedBodyAtMaxRequestBodySize_IsAccepted()
    {
        Startup startup = CreateStartup(rpcConfig: new JsonRpcConfig { EnabledModules = [ModuleType.Engine], RequestDecompressionEnabled = true });
        string request = CreateJsonRpcRequest();
        byte[] compressed = Compress(request, "gzip");

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            new MemoryStream(compressed), compressed.Length, Encoding.UTF8.GetByteCount(request), startup,
            configureContext: static ctx => ctx.Request.Headers.ContentEncoding = "gzip",
            useRequestDecompressionMiddleware: true);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK));
        AssertArrayResultResponse(response);
    }

    [TestCase("gzip")]
    [TestCase("deflate")]
    [TestCase("br")]
    public async Task ProcessJsonRpcRequest_CorruptCompressedBody_ReturnsBadRequest(string contentEncoding)
    {
        Startup startup = CreateStartup(rpcConfig: new JsonRpcConfig { EnabledModules = [ModuleType.Engine], RequestDecompressionEnabled = true });
        byte[] corrupt = Compress(CreateJsonRpcRequest(), contentEncoding);
        for (int i = 2; i < corrupt.Length; i++) corrupt[i] ^= 0x5A;

        (string response, int statusCode) = await ProcessJsonRpcRequestWithStatus(
            new MemoryStream(corrupt), corrupt.Length, startup: startup,
            configureContext: ctx => ctx.Request.Headers.ContentEncoding = contentEncoding,
            useRequestDecompressionMiddleware: true);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        AssertErrorCodeResponse(response, ErrorCodes.InvalidRequest);
    }

    [TestCase(false, TestName = "trusted fast lane")]
    [TestCase(true, TestName = "ordinary routed request")]
    public async Task StartupConfigure_Kestrel_CompressedRequestBody_IsDecompressed(bool routed)
    {
        JsonRpcConfig config = new()
        {
            Enabled = true,
            EnabledModules = [ModuleType.Engine],
            RequestDecompressionEnabled = true,
            CorsOrigins = [AllowedOrigin]
        };
        await using StartupConfiguredKestrelHost host = await StartupConfiguredKestrelHost.StartAsync(config);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));

        (int statusCode, string body) = await host.PostCompressedAsync(
            Compress(CreateJsonRpcRequest(), "gzip"), "gzip", routed ? AllowedOrigin : null, cts.Token);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status200OK));
        AssertJsonResponse(body, static root => Assert.That(root.GetProperty("result").GetString(), Is.EqualTo("ok")));
        Assert.That(host.RequestBody, Is.EqualTo(CreateJsonRpcRequest()));
    }

    [TestCase(false, TestName = "trusted fast lane")]
    [TestCase(true, TestName = "ordinary routed request")]
    public async Task StartupConfigure_Kestrel_CompressedRequestBody_UsesPerPortLimit(bool routed)
    {
        const long maxRequestBodySize = 1024;
        JsonRpcConfig config = new()
        {
            Enabled = true,
            EnabledModules = [ModuleType.Engine],
            MaxRequestBodySize = null,
            RequestDecompressionEnabled = true,
            CorsOrigins = [AllowedOrigin]
        };
        await using StartupConfiguredKestrelHost host = await StartupConfiguredKestrelHost.StartAsync(config, maxRequestBodySize);
        string request = CreateJsonRpcRequest() + new string(' ', 8 * 1024);
        byte[] compressed = Compress(request, "gzip");
        Assert.That(compressed.Length, Is.LessThan(maxRequestBodySize));

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        (int statusCode, string body) = await host.PostCompressedAsync(compressed, "gzip", routed ? AllowedOrigin : null, cts.Token);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status413PayloadTooLarge));
        AssertErrorCodeResponse(body, ErrorCodes.LimitExceeded);
    }

    [Test]
    public async Task StartupConfigure_Kestrel_AuthenticatedRequestRejectsBeforeDecompression()
    {
        IRpcAuthentication authentication = Substitute.For<IRpcAuthentication>();
        authentication.Authenticate(Arg.Any<string>()).Returns(Task.FromResult(false));
        JsonRpcConfig config = new()
        {
            Enabled = true,
            EnabledModules = [ModuleType.Engine],
            RequestDecompressionEnabled = true
        };
        await using StartupConfiguredKestrelHost host = await StartupConfiguredKestrelHost.StartAsync(config, isAuthenticated: true, authentication: authentication);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));

        (int statusCode, string body) = await host.PostCompressedAsync([0x1, 0x2, 0x3], "gzip", null, cts.Token);

        Assert.That(statusCode, Is.EqualTo(StatusCodes.Status401Unauthorized));
        AssertErrorCodeResponse(body, ErrorCodes.InvalidRequest);
        await authentication.Received(1).Authenticate(Arg.Any<string>());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Kestrel_ResponseCompressionHonorsTrustedResponseOption(bool compressTrustedResponses)
    {
        JsonRpcConfig config = new() { Enabled = true, CompressTrustedResponses = compressTrustedResponses };
        await using StartupConfiguredKestrelHost host = await StartupConfiguredKestrelHost.StartAsync(config);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        (HttpStatusCode statusCode, bool isGzip, byte[] body) = await host.PostAsync(CreateJsonRpcRequest(), cts.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(statusCode, Is.EqualTo(HttpStatusCode.OK));
            if (compressTrustedResponses)
            {
                Assert.That(isGzip, Is.True);
            }
            else
            {
                Assert.That(isGzip, Is.False);
            }
        }

        string decoded;
        if (compressTrustedResponses)
        {
            using MemoryStream compressedBody = new(body);
            using GZipStream decoder = new(compressedBody, CompressionMode.Decompress);
            using StreamReader reader = new(decoder);
            decoded = await reader.ReadToEndAsync(cts.Token);
        }
        else
        {
            decoded = Encoding.UTF8.GetString(body);
        }

        AssertJsonResponse(decoded, static root => Assert.That(root.GetProperty("result").GetString(), Is.EqualTo("ok")));
    }

    [TestCase(null, false)]
    [TestCase("", false)]
    [TestCase("identity", false)]
    [TestCase("gzip", true)]
    [TestCase("br", true)]
    [TestCase("GZip", true)]
    [TestCase("deflate", false)]
    [TestCase("*", true)]
    [TestCase("gzip;q=0", false)]
    [TestCase("gzip;q=0, br;q=0.5", true)]
    [TestCase("gzip, deflate, br, zstd", true)]
    public void AcceptsCompressedResponse_RecognizesProvidedCodings(string? acceptEncoding, bool expected) =>
        Assert.That(Startup.AcceptsCompressedResponse(acceptEncoding), Is.EqualTo(expected));

    [TestCase(false, false, "gzip", true, TestName = "Without the option, trusted clients keep the fast lane")]
    [TestCase(true, false, "gzip", false, TestName = "With the option, a client accepting gzip leaves the fast lane")]
    [TestCase(true, false, null, true, TestName = "With the option, a client not accepting compression keeps the fast lane")]
    [TestCase(true, true, "gzip", true, TestName = "With the option, authenticated URLs keep the fast lane")]
    public void TrustedHttpFastLane_LeavesCompressibleRequestsToThePipeline(bool compressTrustedResponses, bool isAuthenticated, string? acceptEncoding, bool expected)
    {
        JsonRpcUrl jsonRpcUrl = CreateUrl(isAuthenticated: isAuthenticated);
        DefaultHttpContext ctx = CreateFastLaneContext(jsonRpcUrl.Port, remoteIp: IPAddress.Parse("10.1.2.3"));
        ctx.Request.Headers.AcceptEncoding = acceptEncoding;

        bool usesFastLane = Startup.TryGetTrustedHttpJsonRpcUrl(ctx, new TestJsonRpcUrlCollection(jsonRpcUrl), [], out _, compressTrustedResponses);

        Assert.That(usesFastLane, Is.EqualTo(expected));
    }

    [TestCase("127.0.0.1", false, false, false)]
    [TestCase("127.0.0.1", false, true, true)]
    [TestCase("127.0.0.6", false, true, true)]
    [TestCase("8.8.8.8", false, false, true)]
    [TestCase("8.8.8.8", true, false, false)]
    [TestCase("127.0.0.1", true, true, false)]
    public void ShouldCompressResponse_SkipsLoopbackUnlessEnabledAndAlwaysAuthenticatedUrls(string remoteIp, bool isAuthenticated, bool compressTrustedResponses, bool expected)
    {
        JsonRpcUrl jsonRpcUrl = CreateUrl(isAuthenticated: isAuthenticated);
        DefaultHttpContext ctx = CreateFastLaneContext(jsonRpcUrl.Port, remoteIp: IPAddress.Parse(remoteIp));

        Assert.That(Startup.ShouldCompressResponse(ctx, new TestJsonRpcUrlCollection(jsonRpcUrl), compressTrustedResponses), Is.EqualTo(expected));
    }

    private static byte[] Compress(string request, string contentEncoding)
    {
        MemoryStream output = new();
        using (Stream compressor = contentEncoding.ToLowerInvariant() switch
        {
            "gzip" or "x-gzip" => new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true),
            "deflate" => new System.IO.Compression.ZLibStream(output, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true),
            "br" => new System.IO.Compression.BrotliStream(output, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true),
            _ => throw new ArgumentOutOfRangeException(nameof(contentEncoding), contentEncoding, null)
        })
        {
            compressor.Write(Encoding.UTF8.GetBytes(request));
        }

        return output.ToArray();
    }

    [Test]
    public async Task JsonRpcHttpMiddleware_PassesThroughSelectedEndpoint()
    {
        JsonRpcUrl jsonRpcUrl = CreateUrl();
        DefaultHttpContext ctx = CreateFastLaneContext(jsonRpcUrl.Port);
        ctx.SetEndpoint(new Endpoint(static _ => Task.CompletedTask, new EndpointMetadataCollection(), "health"));
        bool nextCalled = false;

        await new Startup().HandleJsonRpcHttpRequestAsync(ctx, _ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, new TestJsonRpcUrlCollection(jsonRpcUrl));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nextCalled, Is.True);
            Assert.That(ctx.Response.HasStarted, Is.False);
        }
    }

    [TestCase(null, false)]
    [TestCase("application/json", true)]
    [TestCase("Application/Json", true)]
    [TestCase("application/json; charset=utf-8", true)]
    [TestCase("application/jsonx", false)]
    [TestCase("text/plain", false)]
    [TestCase("text/plain application/json", false)]
    public void IsJsonContentType_MatchesJsonMediaTypeOnly(string? contentType, bool expected)
    {
        bool isJson = Startup.IsJsonContentType(contentType);

        Assert.That(isJson, Is.EqualTo(expected));
    }

    [TestCase(null, "")]
    [TestCase(new[] { "198.51.100.1" }, " (X-Forwarded-For: 198.51.100.1)")]
    [TestCase(new[] { "198.51.100.1", "192.0.2.4" }, " (X-Forwarded-For: 198.51.100.1,192.0.2.4)", TestName = "Repeated X-Forwarded-For header lines are all logged")]
    public async Task Http_request_debug_log_includes_remote_address(string[]? forwardedFor, string expectedForwardedSuffix)
    {
        TestLogger logger = new();
        byte[] request = Encoding.UTF8.GetBytes(CreateJsonRpcRequest());

        await ProcessJsonRpcRequestWithStatus(
            new MemoryStream(request),
            request.Length,
            startup: CreateStartup(processorLogManager: new OneLoggerLogManager(new(logger))),
            configureContext: ctx =>
            {
                ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
                if (forwardedFor is not null) ctx.Request.Headers["X-Forwarded-For"] = new StringValues(forwardedFor);
            });

        Assert.That(logger.LogList, Has.Member($"JSON RPC request {GetBlobsV1Method} from 203.0.113.7{expectedForwardedSuffix}"),
            string.Join(" | ", logger.LogList));
    }

    [TestCase(new[] { AllowedOrigin }, AllowedOrigin, ExpectedResult = true, TestName = "WebSocket origin: accepts an allowed origin")]
    [TestCase(new[] { AllowedOrigin }, OtherOrigin, ExpectedResult = false, TestName = "WebSocket origin: rejects another origin")]
    [TestCase(new[] { AllowedOrigin }, "", ExpectedResult = true, TestName = "WebSocket origin: accepts a request without an origin")]
    [TestCase(new[] { "https://App.Example" }, AllowedOrigin, ExpectedResult = true, TestName = "WebSocket origin: ignores the case of a configured origin")]
    [TestCase(new[] { "*" }, OtherOrigin, ExpectedResult = true, TestName = "WebSocket origin: accepts any origin with the wildcard")]
    [TestCase(new string[0], OtherOrigin, ExpectedResult = false, TestName = "WebSocket origin: rejects every origin with no CORS origins")]
    public bool WebSocketOriginFilter_follows_the_cors_policy(string[] corsOrigins, string origin) =>
        WebSocketOriginFilter.IsAllowed(origin, Startup.CreateCorsPolicy(new JsonRpcConfig { CorsOrigins = corsOrigins }));

    [Test]
    public async Task UseJsonRpcWebSockets_refuses_another_origin_before_the_socket_is_accepted()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        TestLogger logger = new();
        await using WebApplication app = await StartWebSocketHostAsync(new JsonRpcConfig { CorsOrigins = [AllowedOrigin] }, logger, deadline.Token);
        Uri uri = new UriBuilder(ServerUri(app)) { Scheme = "ws" }.Uri;

        using (ClientWebSocket allowed = await ConnectWebSocketAsync(uri, AllowedOrigin, deadline.Token))
        {
            Assert.That(allowed.State, Is.EqualTo(WebSocketState.Open));
        }

        using (ClientWebSocket nonBrowser = await ConnectWebSocketAsync(uri, origin: null, deadline.Token))
        {
            Assert.That(nonBrowser.State, Is.EqualTo(WebSocketState.Open));
        }

        Assert.That(logger.LogList, Is.Empty);

        WebSocketException? refused = await Assert.ThrowsAsync<WebSocketException>(() => ConnectWebSocketAsync(uri, OtherOrigin, deadline.Token));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain("403"));
            // The node logs the refused origin before it answers, so the line is there once the client sees 403.
            Assert.That(logger.LogList, Has.Exactly(1).Items);
        }
        Assert.That(logger.LogList[0], Does.Contain(OtherOrigin).And.Contain("JsonRpc.CorsOrigins"));
    }

    [Test]
    public async Task UseJsonRpcWebSockets_closes_open_sockets_at_shutdown([Values] bool clientAnswersClose)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using WebApplication app = await StartWebSocketHostAsync(new JsonRpcConfig(), new TestLogger(), deadline.Token, JsonRpcWebSocketsManager());
        Uri uri = new UriBuilder(ServerUri(app)) { Scheme = "ws" }.Uri;
        using ClientWebSocket client = await ConnectWebSocketAsync(uri, origin: null, deadline.Token);
        Task<WebSocketReceiveResult> received = client.ReceiveAsync(new byte[128], deadline.Token);

        Stopwatch stopwatch = Stopwatch.StartNew();
        // Kestrel waits for open requests until the stop token expires, and only then aborts them.
        using CancellationTokenSource stopTimeout = new(TimeSpan.FromSeconds(10));
        Task stopped = app.StopAsync(stopTimeout.Token);

        WebSocketReceiveResult result = await received;
        // A client that never answers the close is aborted instead.
        if (clientAnswersClose) await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, deadline.Token);
        await stopped;
        stopwatch.Stop();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Close));
            Assert.That(result.CloseStatus, Is.EqualTo(WebSocketCloseStatus.EndpointUnavailable));
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        }
    }

    /// <summary>
    /// Serves WebSockets through <see cref="Startup.UseJsonRpcWebSockets"/>, the pipeline <see cref="Startup"/> builds,
    /// with a module that accepts every socket.
    /// </summary>
    private static async Task<WebApplication> StartWebSocketHostAsync(IJsonRpcConfig config, TestLogger logger, CancellationToken cancellationToken, IWebSocketsManager? webSocketsManager = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddLogging();
        builder.Services.AddSingleton(webSocketsManager ?? AcceptingWebSocketsManager());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(static options => options.Listen(IPAddress.Loopback, 0));

        WebApplication app = builder.Build();
        TestJsonRpcUrlCollection urls = new();
        Startup.UseJsonRpcWebSockets(app, config, urls, new ILogger(logger));

        await app.StartAsync(cancellationToken);
        // The port is known only once Kestrel has bound it; the pipeline looks it up per request.
        int port = ServerUri(app).Port;
        urls.Add(port, new JsonRpcUrl(Uri.UriSchemeHttp, IPAddress.Loopback.ToString(), port, RpcEndpoint.Ws, false, [ModuleType.Eth]));
        return app;
    }

    private static IWebSocketsManager AcceptingWebSocketsManager()
    {
        ISocketsClient client = Substitute.For<ISocketsClient>();
        client.Id.Returns("test");
        IWebSocketsModule module = Substitute.For<IWebSocketsModule>();
        module.CreateClient(Arg.Any<WebSocket>(), Arg.Any<string>(), Arg.Any<HttpContext>()).Returns(ValueTask.FromResult(client));
        IWebSocketsManager manager = Substitute.For<IWebSocketsManager>();
        manager.GetModule(Arg.Any<string>()).Returns(module);
        return manager;
    }

    /// <summary>A manager whose clients serve JSON-RPC on the socket until it closes.</summary>
    internal static IWebSocketsManager JsonRpcWebSocketsManager()
    {
        IWebSocketsModule module = Substitute.For<IWebSocketsModule>();
        module.CreateClient(Arg.Any<WebSocket>(), Arg.Any<string>(), Arg.Any<HttpContext>()).Returns(static call =>
            ValueTask.FromResult<ISocketsClient>(new JsonRpcSocketsClient<WebSocketMessageStream>(
                "test",
                new WebSocketMessageStream(call.Arg<WebSocket>(), LimboLogs.Instance),
                RpcEndpoint.Ws,
                Substitute.For<IJsonRpcProcessor>(),
                Substitute.For<IJsonRpcLocalStats>(),
                new EthereumJsonSerializer())));
        IWebSocketsManager manager = Substitute.For<IWebSocketsManager>();
        manager.GetModule(Arg.Any<string>()).Returns(module);
        return manager;
    }

    private static Uri ServerUri(WebApplication app) =>
        new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());

    private static async Task<ClientWebSocket> ConnectWebSocketAsync(Uri uri, string? origin, CancellationToken cancellationToken)
    {
        ClientWebSocket socket = new();
        if (origin is not null) socket.Options.SetRequestHeader("Origin", origin);
        try
        {
            await socket.ConnectAsync(uri, cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<string> ProcessJsonRpcRequest(
        string request,
        bool setContentLength = true,
        Startup? startup = null,
        bool isAuthenticated = false) =>
        (await ProcessJsonRpcRequestWithStatus(request, setContentLength, startup: startup, isAuthenticated: isAuthenticated)).Response;

    private static async Task<(string Response, int StatusCode)> ProcessJsonRpcRequestWithStatus(
        string request,
        bool setContentLength = true,
        long? maxRequestBodySize = null,
        Startup? startup = null,
        bool isAuthenticated = false)
    {
        byte[] requestBytes = Encoding.UTF8.GetBytes(request);
        return await ProcessJsonRpcRequestWithStatus(
            new MemoryStream(requestBytes),
            setContentLength ? requestBytes.Length : null,
            maxRequestBodySize,
            startup,
            isAuthenticated);
    }

    private static async Task<(string Response, int StatusCode)> ProcessJsonRpcRequestWithStatus(
        Stream body,
        long? contentLength,
        long? maxRequestBodySize = null,
        Startup? startup = null,
        bool isAuthenticated = false,
        Action<DefaultHttpContext>? configureContext = null,
        string[]? enabledModules = null,
        bool useRequestDecompressionMiddleware = false)
    {
        DefaultHttpContext ctx = new()
        {
            Request =
            {
                Method = "POST",
                ContentType = "application/json",
                Body = body
            }
        };
        if (contentLength is not null) ctx.Request.ContentLength = contentLength;

        ctx.Request.Headers.Authorization = "Bearer test";
        configureContext?.Invoke(ctx);
        MemoryStream responseBody = new();
        ctx.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(responseBody));

        JsonRpcUrl url = new("http", "127.0.0.1", 0, RpcEndpoint.Http, isAuthenticated, enabledModules ?? [ModuleType.Engine], maxRequestBodySize);
        Startup requestStartup = startup ?? Startup;
        if (useRequestDecompressionMiddleware)
        {
            await ProcessThroughRequestDecompressionMiddleware(ctx, requestStartup, url);
        }
        else
        {
            await requestStartup.ProcessJsonRpcRequestCoreAsync(ctx, url);
        }

        return (Encoding.UTF8.GetString(responseBody.ToArray()), ctx.Response.StatusCode);
    }

    private static async Task ProcessThroughRequestDecompressionMiddleware(DefaultHttpContext context, Startup startup, JsonRpcUrl url)
    {
        ServiceCollection services = new();
        services.AddLogging();
        Startup.AddJsonRpcRequestDecompression(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        ApplicationBuilder app = new(provider);
        startup.ConfigureRequestDecompression(app);
        app.Run(ctx => startup.ProcessJsonRpcRequestCoreAsync(ctx, url));
        await app.Build()(context);
    }

    [Test]
    public async Task ProcessJsonRpcRequest_SetsMinResponseDataRateOnlyForUnauthenticatedUrls([Values] bool isAuthenticated, [Values(0, 65536)] int minResponseDataRate)
    {
        Startup startup = CreateStartup(NoAuthentication.Instance, rpcConfig: new JsonRpcConfig { EnabledModules = [ModuleType.Engine], MinResponseDataRate = minResponseDataRate });
        (DefaultHttpContext context, TaskCompletionSource sent) = CreateUnreadContext();
        MinDataRate serverDefault = new(240, TimeSpan.FromSeconds(5));
        MinResponseDataRateFeature dataRate = new() { MinDataRate = serverDefault };
        context.Features.Set<IHttpMinResponseDataRateFeature>(dataRate);
        sent.SetResult();
        JsonRpcUrl url = isAuthenticated ? new("http", "127.0.0.1", 0, RpcEndpoint.Http, true, [ModuleType.Engine]) : UnauthenticatedEngineUrl;

        await startup.ProcessJsonRpcRequestCoreAsync(context, url).WaitAsync(TimeSpan.FromSeconds(10));

        if (isAuthenticated)
        {
            Assert.That(dataRate.MinDataRate, Is.SameAs(serverDefault));
        }
        else if (minResponseDataRate == 0)
        {
            Assert.That(dataRate.MinDataRate, Is.Null);
        }
        else
        {
            Assert.That(dataRate.MinDataRate?.BytesPerSecond, Is.EqualTo(minResponseDataRate));
        }
    }

    [Test]
    public async Task ProcessJsonRpcRequest_ServesOtherCallersWhileAResponseIsUnsent()
    {
        Startup startup = CreateStartup(NoAuthentication.Instance, rpcConfig: new JsonRpcConfig { EnabledModules = [ModuleType.Engine], Timeout = 60_000 });
        (DefaultHttpContext unread, TaskCompletionSource sent) = CreateUnreadContext();

        Task unreadProcessing = startup.ProcessJsonRpcRequestCoreAsync(unread, UnauthenticatedEngineUrl);
        (string response, int status) = await ProcessJsonRpcRequestWithStatus(CreateJsonRpcRequest(), startup: startup);
        bool unreadPending = !unreadProcessing.IsCompleted;
        sent.SetResult();
        await unreadProcessing.WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unreadPending, Is.True);
            Assert.That(status, Is.EqualTo(StatusCodes.Status200OK));
        }
        AssertArrayResultResponse(response);
    }

    [Test]
    public async Task ProcessJsonRpcRequest_AppliesTheAddressShareOnlyWhenTheAddressHasOtherUnsentResponses([Values] bool otherUnsent)
    {
        int responseSize = await SingleResponseSize();
        Startup startup = CreateStartup(NoAuthentication.Instance, rpcConfig: new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            BufferResponses = true,
            MaxUnsentResponsesSize = 16 * (responseSize - 1)
        });
        IPAddress address = IPAddress.Parse("10.0.0.9");
        (DefaultHttpContext held, TaskCompletionSource heldSent) = CreateUnreadContext(remoteAddress: address);
        (DefaultHttpContext next, TaskCompletionSource nextSent) = CreateUnreadContext(remoteAddress: address);

        Task heldProcessing = otherUnsent ? startup.ProcessJsonRpcRequestCoreAsync(held, UnauthenticatedEngineUrl) : Task.CompletedTask;
        Task nextProcessing = startup.ProcessJsonRpcRequestCoreAsync(next, UnauthenticatedEngineUrl);
        nextSent.TrySetResult();
        heldSent.TrySetResult();
        await Task.WhenAll(heldProcessing, nextProcessing).WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(heldSent.Task.IsFaulted, Is.False);
            Assert.That(nextSent.Task.IsFaulted, Is.EqualTo(otherUnsent));
        }
    }

    [Test]
    public async Task ProcessJsonRpcRequest_RejectsANewResponseWhenUnsentResponsesFillTheNodeLimit()
    {
        int responseSize = await SingleResponseSize();
        Startup startup = CreateStartup(NoAuthentication.Instance, rpcConfig: new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            BufferResponses = true,
            MaxUnsentResponsesSize = 16 * responseSize + responseSize / 2
        });
        List<(Task Processing, TaskCompletionSource Sent)> pending = [];
        for (int i = 0; i < 16; i++)
        {
            (DefaultHttpContext context, TaskCompletionSource sent) = CreateUnreadContext();
            pending.Add((startup.ProcessJsonRpcRequestCoreAsync(context, UnauthenticatedEngineUrl), sent));
        }

        (DefaultHttpContext rejected, TaskCompletionSource rejectedSent) = CreateUnreadContext();
        await startup.ProcessJsonRpcRequestCoreAsync(rejected, UnauthenticatedEngineUrl).WaitAsync(TimeSpan.FromSeconds(10));
        bool allPending = pending.TrueForAll(static item => !item.Processing.IsCompleted);
        foreach ((Task processing, TaskCompletionSource sent) in pending)
        {
            sent.SetResult();
            await processing.WaitAsync(TimeSpan.FromSeconds(10));
        }

        (string response, int status) = await ProcessJsonRpcRequestWithStatus(CreateJsonRpcRequest(), startup: startup);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(allPending, Is.True);
            Assert.That(rejectedSent.Task.IsFaulted, Is.True);
            Assert.That(pending.Select(static item => item.Sent.Task.IsFaulted), Is.All.False);
            Assert.That(status, Is.EqualTo(StatusCodes.Status200OK));
        }
        AssertArrayResultResponse(response);
    }

    [Test]
    public async Task ProcessJsonRpcRequest_ReleasesTheConnectionShareWhenTheSendEnds()
    {
        int responseSize = await SingleResponseSize();
        Startup startup = CreateStartup(NoAuthentication.Instance, rpcConfig: new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            BufferResponses = true,
            MaxUnsentResponsesSize = 16 * responseSize + responseSize / 2
        });
        string connectionId = Guid.NewGuid().ToString();
        (DefaultHttpContext first, TaskCompletionSource firstSent) = CreateUnreadContext(connectionId: connectionId);
        (DefaultHttpContext second, TaskCompletionSource secondSent) = CreateUnreadContext(connectionId: connectionId);

        Task firstProcessing = startup.ProcessJsonRpcRequestCoreAsync(first, UnauthenticatedEngineUrl);
        firstSent.SetResult();
        await firstProcessing.WaitAsync(TimeSpan.FromSeconds(10));
        Task secondProcessing = startup.ProcessJsonRpcRequestCoreAsync(second, UnauthenticatedEngineUrl);
        secondSent.SetResult();
        await secondProcessing.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(secondSent.Task.IsFaulted, Is.False);
    }

    [TestCase("10.0.0.1", "10.0.0.1", "10.0.0.2")]
    [TestCase("2001:db8::1", "2001:db8::2:3", "2001:db8:0:1::1")]
    [TestCase("::ffff:10.0.0.5", "10.0.0.5", "10.0.0.6")]
    public async Task ProcessJsonRpcRequest_SharesTheUnsentLimitAcrossConnectionsOfOneCaller(string firstAddress, string sameCallerAddress, string otherAddress)
    {
        int responseSize = await SingleResponseSize();
        Startup startup = CreateStartup(NoAuthentication.Instance, rpcConfig: new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            BufferResponses = true,
            MaxUnsentResponsesSize = 16 * responseSize + responseSize / 2
        });
        (DefaultHttpContext first, TaskCompletionSource firstSent) = CreateUnreadContext(remoteAddress: IPAddress.Parse(firstAddress));
        (DefaultHttpContext second, TaskCompletionSource secondSent) = CreateUnreadContext(remoteAddress: IPAddress.Parse(sameCallerAddress));
        (DefaultHttpContext other, TaskCompletionSource otherSent) = CreateUnreadContext(remoteAddress: IPAddress.Parse(otherAddress));

        Task firstProcessing = startup.ProcessJsonRpcRequestCoreAsync(first, UnauthenticatedEngineUrl);
        await startup.ProcessJsonRpcRequestCoreAsync(second, UnauthenticatedEngineUrl).WaitAsync(TimeSpan.FromSeconds(10));
        Task otherProcessing = startup.ProcessJsonRpcRequestCoreAsync(other, UnauthenticatedEngineUrl);
        firstSent.SetResult();
        otherSent.SetResult();
        await Task.WhenAll(firstProcessing, otherProcessing).WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondSent.Task.IsFaulted, Is.True);
            Assert.That(firstSent.Task.IsFaulted, Is.False);
            Assert.That(otherSent.Task.IsFaulted, Is.False);
        }
    }

    [TestCase("10.0.0.3", TestName = "Third large unsent response of a direct caller is refused")]
    [TestCase("127.0.0.1", TestName = "Third large unsent response of a loopback caller is refused")]
    [TestCase("::ffff:127.0.0.1", TestName = "Third large unsent response of an IPv4-mapped loopback caller is refused")]
    public async Task ProcessJsonRpcRequest_LimitsLargeUnsentResponsesPerAddress(string remoteAddress)
    {
        Startup startup = CreateStartup(NoAuthentication.Instance, CreateLargeResultEngineModule(), new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            BufferResponses = true,
            MaxUnsentResponsesPerAddress = 2
        });
        string request = CreateJsonRpcRequest(GetBlobsV2Method);
        IPAddress address = IPAddress.Parse(remoteAddress);
        List<(Task Processing, TaskCompletionSource Sent)> pending = [];
        for (int i = 0; i < 2; i++)
        {
            (DefaultHttpContext context, TaskCompletionSource sent) = CreateUnreadContext(request, remoteAddress: address);
            pending.Add((startup.ProcessJsonRpcRequestCoreAsync(context, UnauthenticatedEngineUrl), sent));
        }

        TaskCompletionSource thirdCompleting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (DefaultHttpContext third, TaskCompletionSource thirdSent) = CreateUnreadContext(request, remoteAddress: address, completing: thirdCompleting);
        Task thirdProcessing = startup.ProcessJsonRpcRequestCoreAsync(third, UnauthenticatedEngineUrl);
        await Task.WhenAny(thirdProcessing, thirdCompleting.Task).WaitAsync(TimeSpan.FromSeconds(10));
        foreach ((Task processing, TaskCompletionSource sent) in pending)
        {
            sent.SetResult();
            await processing.WaitAsync(TimeSpan.FromSeconds(10));
        }

        thirdSent.TrySetResult();
        await thirdProcessing.WaitAsync(TimeSpan.FromSeconds(10));
        (DefaultHttpContext next, TaskCompletionSource nextSent) = CreateUnreadContext(request, remoteAddress: address);
        Task nextProcessing = startup.ProcessJsonRpcRequestCoreAsync(next, UnauthenticatedEngineUrl);
        nextSent.SetResult();
        await nextProcessing.WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(thirdSent.Task.IsFaulted, Is.True, "the third large unsent response of the address");
            Assert.That(pending.Select(static item => item.Sent.Task.IsFaulted), Is.All.False, "the first two responses");
            Assert.That(nextSent.Task.IsFaulted, Is.False, "a response after the first two were sent");
        }
    }

    [TestCase("127.0.0.1", null, null, null, true, TestName = "Loopback caller without X-Forwarded-For keeps its address share")]
    [TestCase("::1", null, null, null, true, TestName = "IPv6 loopback caller without X-Forwarded-For keeps its address share")]
    [TestCase("203.0.113.7", null, null, null, true, TestName = "Direct caller keeps its address share")]
    [TestCase("203.0.113.7", null, "198.51.100.1", "198.51.100.2", true, TestName = "X-Forwarded-For from an untrusted peer is ignored")]
    [TestCase("127.0.0.1", null, "198.51.100.1", "198.51.100.2", false, TestName = "Clients behind a loopback proxy each get their own share")]
    [TestCase("127.0.0.1", null, "198.51.100.1", "198.51.100.1", true, TestName = "One client behind a loopback proxy keeps its share")]
    [TestCase("127.0.0.1", null, "198.51.100.1, 198.51.100.9", "198.51.100.2, 198.51.100.9", true, TestName = "Only the right-most untrusted X-Forwarded-For entry is used")]
    [TestCase("127.0.0.1", null, "2001:db8::1", "2001:db8::2", true, TestName = "Forwarded IPv6 clients in one /64 share one address share")]
    [TestCase("127.0.0.1", null, "198.51.100.1:4000", "198.51.100.1:5000", true, TestName = "Forwarded address with another port is the same client")]
    [TestCase("10.1.2.3", "10.1.0.0/16", "[2001:db8::1]:4000", "198.51.100.2:4000", false, TestName = "Forwarded addresses with ports are used")]
    [TestCase("10.1.2.3", "10.1.0.0/16", "198.51.100.1", "198.51.100.2", false, TestName = "Clients behind a configured trusted proxy each get their own share")]
    [TestCase("10.1.2.3", null, "198.51.100.1", "198.51.100.2", true, TestName = "X-Forwarded-For from a proxy that is not configured is ignored")]
    [TestCase("127.0.0.1", "10.1.0.0/16", "198.51.100.1, 10.1.2.3", "198.51.100.2, 10.1.2.3", false, TestName = "Trusted proxies in X-Forwarded-For are skipped")]
    [TestCase("10.1.2.3", "10.1.0.0/16", "unknown", "unknown", true, TestName = "Unparsable X-Forwarded-For counts against the proxy address")]
    [TestCase("127.0.0.1", null, "127.0.0.1", "127.0.0.1", true, TestName = "Loopback X-Forwarded-For counts against the proxy address")]
    [TestCase("10.1.2.3", "10.1.0.0/16", "198.51.100.1, 127.0.0.1", "198.51.100.2, 127.0.0.1", true, TestName = "Loopback X-Forwarded-For entries of a remote proxy are not skipped")]
    [TestCase("127.0.0.1", "10.1.0.0/16", "198.51.100.1, 127.0.0.1, 10.1.2.3", "198.51.100.2, 127.0.0.1, 10.1.2.3", true, TestName = "Loopback X-Forwarded-For entries behind a remote proxy are not skipped")]
    [TestCase("10.1.2.3", "10.1.0.0/16", "[2001:db8::1]:65536", "[2001:db8:0:1::1]:65536", true, TestName = "Forwarded IPv6 address with an invalid port counts against the proxy address")]
    public Task ProcessJsonRpcRequest_AppliesTheAddressShareToTheForwardedClient(string peer, string? trustedProxyNetwork, string? firstForwardedFor, string? secondForwardedFor, bool secondRefused) =>
        AssertAddressShareOfSecondResponse(peer, trustedProxyNetwork, firstForwardedFor, secondForwardedFor, secondRefused);

    [Test]
    public Task ProcessJsonRpcRequest_ClientsBeyondTheParsedXForwardedForLengthAreNotUsed()
    {
        string trustedHops = string.Join(", ", Enumerable.Repeat("10.1.2.4", ClientAddressResolver.MaxForwardedForLength / 10 + 1));
        return AssertAddressShareOfSecondResponse("10.1.2.3", "10.1.0.0/16", $"198.51.100.1, {trustedHops}", $"198.51.100.2, {trustedHops}", secondRefused: true);
    }

    [Test]
    public Task ProcessJsonRpcRequest_ReadsRepeatedXForwardedForHeaderLinesFromTheLastOne() =>
        AssertAddressShareOfSecondResponse("10.1.2.3", "10.1.0.0/16", new StringValues(["198.51.100.9", "198.51.100.1", "10.1.2.4"]), new StringValues(["198.51.100.9", "198.51.100.2", "10.1.2.4"]), secondRefused: false);

    [Test]
    public Task ProcessJsonRpcRequest_CountsTheSeparatorBetweenXForwardedForHeaderLines()
    {
        string trustedHops = string.Join(", ", Enumerable.Repeat("10.1.2.4", 49)) + ", 10.1.22.44";
        Assert.That("198.51.100.1".Length + trustedHops.Length, Is.EqualTo(ClientAddressResolver.MaxForwardedForLength), "precondition: the lines fit only without the separator");
        return AssertAddressShareOfSecondResponse("10.1.2.3", "10.1.0.0/16", new StringValues(["198.51.100.1", trustedHops]), new StringValues(["198.51.100.2", trustedHops]), secondRefused: true);
    }

    [Test]
    public async Task ProcessJsonRpcRequest_KeysTheClientBehindATrustedProxyByTheForwardedAddress()
    {
        IJsonRpcProcessor processor = Substitute.For<IJsonRpcProcessor>();
        JsonRpcContext? context = null;
        processor.ProcessAsync(default, null!, null!, default, default)
            .ReturnsForAnyArgs(call => { context = call.Arg<JsonRpcContext>(); return ValueTask.CompletedTask; });
        Startup startup = new(processor, Substitute.For<IJsonRpcService>(), Substitute.For<IJsonRpcLocalStats>(), new EthereumJsonSerializer(), new JsonRpcConfig());
        (DefaultHttpContext http, _) = CreateUnreadContext(remoteAddress: IPAddress.Loopback, forwardedFor: "198.51.100.1");

        await startup.ProcessJsonRpcRequestCoreAsync(http, UnauthenticatedEngineUrl);

        Assert.That(context?.ClientKey, Is.EqualTo(new JsonRpcContext(RpcEndpoint.Http) { RemoteAddress = IPAddress.Parse("198.51.100.1") }.ClientKey));
    }

    private static async Task AssertAddressShareOfSecondResponse(string peer, string? trustedProxyNetwork, StringValues firstForwardedFor, StringValues secondForwardedFor, bool secondRefused)
    {
        int responseSize = await SingleResponseSize();
        Startup startup = CreateStartup(NoAuthentication.Instance, rpcConfig: new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            BufferResponses = true,
            MaxUnsentResponsesSize = 16 * (responseSize - 1),
            TrustedProxyNetworks = trustedProxyNetwork is null ? [] : [trustedProxyNetwork]
        });
        IPAddress peerAddress = IPAddress.Parse(peer);
        TaskCompletionSource heldCompleting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (DefaultHttpContext held, TaskCompletionSource heldSent) = CreateUnreadContext(remoteAddress: peerAddress, completing: heldCompleting, forwardedFor: firstForwardedFor);
        (DefaultHttpContext next, TaskCompletionSource nextSent) = CreateUnreadContext(remoteAddress: peerAddress, forwardedFor: secondForwardedFor);

        Task heldProcessing = startup.ProcessJsonRpcRequestCoreAsync(held, UnauthenticatedEngineUrl);
        await heldCompleting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task nextProcessing = startup.ProcessJsonRpcRequestCoreAsync(next, UnauthenticatedEngineUrl);
        nextSent.TrySetResult();
        heldSent.TrySetResult();
        await Task.WhenAll(heldProcessing, nextProcessing).WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(heldSent.Task.IsFaulted, Is.False, "the first unsent response");
            Assert.That(nextSent.Task.IsFaulted, Is.EqualTo(secondRefused), "the second response while the first is unsent");
        }
    }

    [Test]
    public async Task ProcessJsonRpcRequest_WhenResponsesAreRefused_WarnsOncePerIntervalAndCountsEachOne()
    {
        int responseSize = await SingleResponseSize();
        TestLogger logger = new() { IsInfo = false, IsDebug = false, IsTrace = false };
        Startup startup = CreateStartup(NoAuthentication.Instance, rpcConfig: new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            BufferResponses = true,
            MaxUnsentResponsesSize = 16 * (responseSize - 1)
        }, logger: new ILogger(logger));
        IPAddress address = IPAddress.Parse("203.0.113.8");
        TaskCompletionSource heldCompleting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (DefaultHttpContext held, TaskCompletionSource heldSent) = CreateUnreadContext(remoteAddress: address, completing: heldCompleting);
        (DefaultHttpContext first, TaskCompletionSource firstSent) = CreateUnreadContext(remoteAddress: address);
        (DefaultHttpContext second, TaskCompletionSource secondSent) = CreateUnreadContext(remoteAddress: address);
        long abortsBefore = JsonRpcMetrics.JsonRpcHttpUnsentLimitAborts.GetValueOrDefault("address_size");

        Task heldProcessing = startup.ProcessJsonRpcRequestCoreAsync(held, UnauthenticatedEngineUrl);
        await heldCompleting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await startup.ProcessJsonRpcRequestCoreAsync(first, UnauthenticatedEngineUrl).WaitAsync(TimeSpan.FromSeconds(10));
        await startup.ProcessJsonRpcRequestCoreAsync(second, UnauthenticatedEngineUrl).WaitAsync(TimeSpan.FromSeconds(10));
        heldSent.TrySetResult();
        await heldProcessing.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(firstSent.Task.IsFaulted && secondSent.Task.IsFaulted, Is.True, "precondition: both responses are refused");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonRpcMetrics.JsonRpcHttpUnsentLimitAborts.GetValueOrDefault("address_size"), Is.GreaterThanOrEqualTo(abortsBefore + 2), "each refused response is counted");
            Assert.That(logger.LogList, Has.Count.EqualTo(1), "one warning per interval");
            Assert.That(logger.LogList, Has.Some.Contains(GetBlobsV1Method).And.Contains("203.0.113.8").And.Contains("share of one address").And.Contains($"of {responseSize} bytes"), "the warning names the method, the address, the limit and the size");
        }
    }

    [Test]
    public async Task ProcessJsonRpcRequest_DoesNotCountSmallUnsentResponsesAgainstTheAddressLimit()
    {
        const int responses = 12;
        JsonRpcConfig config = new() { EnabledModules = [ModuleType.Engine], BufferResponses = true };
        Startup startup = CreateStartup(NoAuthentication.Instance, rpcConfig: config);
        IPAddress address = IPAddress.Loopback;
        List<(Task Processing, TaskCompletionSource Sent)> pending = [];
        for (int i = 0; i < responses; i++)
        {
            (DefaultHttpContext context, TaskCompletionSource sent) = CreateUnreadContext(CreateBlobsBatchRequest(4), remoteAddress: address);
            pending.Add((startup.ProcessJsonRpcRequestCoreAsync(context, UnauthenticatedEngineUrl), sent));
        }

        bool allPending = pending.TrueForAll(static item => !item.Processing.IsCompleted);
        foreach ((Task processing, TaskCompletionSource sent) in pending)
        {
            sent.TrySetResult();
            await processing.WaitAsync(TimeSpan.FromSeconds(10));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.MaxUnsentResponsesPerAddress, Is.LessThan(responses));
            Assert.That(allPending, Is.True);
            Assert.That(pending.Select(static item => item.Sent.Task.IsFaulted), Is.All.False);
        }
    }

    [Test]
    public async Task ProcessJsonRpcRequest_ReleasesAnUnbufferedResponseWhenItsSendEnds([Values] SendOutcome outcome)
    {
        int responseSize = await CapabilitiesResponseSize();
        Startup startup = CreateStartup(NoAuthentication.Instance, CreateCapabilitiesEngineModule(), new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            BufferResponses = false,
            MaxUnsentResponsesSize = 16 * (responseSize + responseSize / 2)
        });
        IPAddress address = IPAddress.Parse("10.0.0.5");
        TaskCompletionSource firstCompleting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (DefaultHttpContext first, TaskCompletionSource firstSent) = CreateUnreadContext(CapabilitiesRequest, remoteAddress: address, completing: firstCompleting);
        (DefaultHttpContext refused, TaskCompletionSource refusedSent) = CreateUnreadContext(CapabilitiesRequest, remoteAddress: address);
        (DefaultHttpContext after, TaskCompletionSource afterSent) = CreateUnreadContext(CapabilitiesRequest, remoteAddress: address);

        Task firstProcessing = startup.ProcessJsonRpcRequestCoreAsync(first, UnauthenticatedEngineUrl);
        await firstCompleting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await startup.ProcessJsonRpcRequestCoreAsync(refused, UnauthenticatedEngineUrl).WaitAsync(TimeSpan.FromSeconds(10));
        bool firstPending = !firstProcessing.IsCompleted;
        switch (outcome)
        {
            case SendOutcome.Sent:
                firstSent.SetResult();
                break;
            case SendOutcome.Failed:
                firstSent.SetException(new IOException("reset"));
                break;
            case SendOutcome.Cancelled:
                firstSent.SetCanceled();
                break;
        }

        await firstProcessing.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Task afterProcessing = startup.ProcessJsonRpcRequestCoreAsync(after, UnauthenticatedEngineUrl);
        afterSent.SetResult();
        await afterProcessing.WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstPending, Is.True);
            Assert.That(firstProcessing.IsCompleted, Is.True);
            Assert.That(refusedSent.Task.IsFaulted, Is.True);
            Assert.That(afterSent.Task.IsFaulted, Is.False);
        }
    }

    [Test]
    public async Task ProcessJsonRpcRequest_ReleasesBatchBytesThatAStreamedItemFlushed([Values] bool streamedItemFlushes)
    {
        int responseSize = await CapabilitiesResponseSize();
        Startup startup = CreateStartup(NoAuthentication.Instance, CreateCapabilitiesEngineModule(streamedItemFlushes), new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            BufferResponses = false,
            MaxUnsentResponsesSize = 16 * (responseSize + responseSize / 2)
        });
        IPAddress address = IPAddress.Parse("10.0.0.6");
        TaskCompletionSource batchCompleting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (DefaultHttpContext batch, TaskCompletionSource batchSent) = CreateUnreadContext($"[{CapabilitiesRequest},{CreateJsonRpcRequest(GetBlobsV2Method, idJson: "2")}]", remoteAddress: address, completing: batchCompleting);
        (DefaultHttpContext single, TaskCompletionSource singleSent) = CreateUnreadContext(CapabilitiesRequest, remoteAddress: address);

        Task batchProcessing = startup.ProcessJsonRpcRequestCoreAsync(batch, UnauthenticatedEngineUrl);
        await batchCompleting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task singleProcessing = startup.ProcessJsonRpcRequestCoreAsync(single, UnauthenticatedEngineUrl);
        singleSent.TrySetResult();
        batchSent.TrySetResult();
        await Task.WhenAll(batchProcessing, singleProcessing).WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(batchSent.Task.IsFaulted, Is.False);
            Assert.That(singleSent.Task.IsFaulted, Is.EqualTo(!streamedItemFlushes));
        }
    }

    public enum SendOutcome
    {
        Sent,
        Failed,
        Cancelled
    }

    private static readonly string CapabilitiesRequest = CreateJsonRpcRequest("engine_exchangeCapabilities", paramsJson: "[[\"engine_newPayloadV4\"]]");

    private static readonly string[] Capabilities = Enumerable.Range(0, 64).Select(static i => $"engine_capability{i:D4}").ToArray();

    private static IEngineRpcModule CreateCapabilitiesEngineModule(bool streamedItemFlushes = true)
    {
        IEngineRpcModule engineModule = CreateEngineModule();
        engineModule
            .engine_exchangeCapabilities(Arg.Any<IEnumerable<string>>())
            .Returns(_ => ResultWrapper<IReadOnlyList<string>>.Success(Capabilities));
        engineModule
            .engine_getBlobsV2(Arg.Any<byte[][]>())
            .Returns(_ => Task.FromResult(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Success(new ProbeBlobStreamableResult(async (writer, cancellationToken) =>
            {
                writer.Write("[null"u8);
                if (streamedItemFlushes) await writer.FlushAsync(cancellationToken);
                writer.Write("]"u8);
            }))));
        return engineModule;
    }

    private static async Task<int> CapabilitiesResponseSize()
    {
        (string single, _) = await ProcessJsonRpcRequestWithStatus(CapabilitiesRequest, startup: CreateStartup(engineModule: CreateCapabilitiesEngineModule()));
        return Encoding.UTF8.GetByteCount(single);
    }

    private static readonly byte[] LargeResult = Encoding.UTF8.GetBytes("[" + string.Concat(Enumerable.Repeat("null,", (int)(UnsentResponseCounter.CountedResponseBytes / 5) + 1)) + "null]");

    private static IEngineRpcModule CreateLargeResultEngineModule()
    {
        IEngineRpcModule engineModule = CreateEngineModule();
        engineModule
            .engine_getBlobsV2(Arg.Any<byte[][]>())
            .Returns(_ => Task.FromResult(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Success(new ProbeBlobStreamableResult(static (writer, _) =>
            {
                writer.Write(LargeResult);
                return ValueTask.CompletedTask;
            }))));
        return engineModule;
    }

    [Test]
    public async Task ProcessJsonRpcRequest_DoesNotCountAWrappedStreamedResultAgainstTheShare()
    {
        const int items = 1024;
        ProbeBlobStreamableResult streamableResult = new(static async (writer, cancellationToken) =>
        {
            writer.Write("["u8);
            for (int i = 0; i < items; i++) writer.Write("null,"u8);
            await writer.FlushAsync(cancellationToken);
            writer.Write("null]"u8);
        });
        IEngineRpcModule engineModule = Substitute.For<IEngineRpcModule>();
        engineModule
            .engine_getBlobsV2(Arg.Any<byte[][]>())
            .Returns(Task.FromResult(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Success(streamableResult)));
        Startup startup = CreateStartup(NoAuthentication.Instance, engineModule, new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            MaxUnsentResponsesSize = 16 * 64
        });
        (DefaultHttpContext context, TaskCompletionSource sent) = CreateUnreadContext(CreateJsonRpcRequest(GetBlobsV2Method));

        Task processing = startup.ProcessJsonRpcRequestCoreAsync(context, UnauthenticatedEngineUrl);
        sent.TrySetResult();
        await processing.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(sent.Task.IsFaulted, Is.False);
        AssertJsonResponse(ReadUnreadBody(context), static root => Assert.That(root.GetProperty("result").GetArrayLength(), Is.EqualTo(items + 1)));
    }

    [Test]
    public async Task ProcessJsonRpcRequest_BatchLimitEndsTheBatchBeforeTheShareClosesTheConnection([Values] bool batchLimitRaised)
    {
        const int batchSize = 22;
        int responseSize = await SingleResponseSize();
        long share = 20 * responseSize + responseSize / 2;
        Startup startup = CreateStartup(NoAuthentication.Instance, rpcConfig: new JsonRpcConfig
        {
            EnabledModules = [ModuleType.Engine],
            BufferResponses = true,
            MaxUnsentResponsesSize = 16 * share,
            MaxBatchResponseBodySize = batchLimitRaised ? 16 * share : share
        });
        IPAddress batchAddress = IPAddress.Parse("10.0.0.7");
        (DefaultHttpContext held, TaskCompletionSource heldSent) = CreateUnreadContext(remoteAddress: batchAddress);
        (DefaultHttpContext batch, TaskCompletionSource batchSent) = CreateUnreadContext(CreateBlobsBatchRequest(batchSize), remoteAddress: batchAddress);
        (DefaultHttpContext other, TaskCompletionSource otherSent) = CreateUnreadContext(remoteAddress: IPAddress.Parse("10.0.0.8"));

        Task heldProcessing = startup.ProcessJsonRpcRequestCoreAsync(held, UnauthenticatedEngineUrl);
        Task batchProcessing = startup.ProcessJsonRpcRequestCoreAsync(batch, UnauthenticatedEngineUrl);
        Task otherProcessing = startup.ProcessJsonRpcRequestCoreAsync(other, UnauthenticatedEngineUrl);
        batchSent.TrySetResult();
        otherSent.TrySetResult();
        heldSent.TrySetResult();
        await Task.WhenAll(heldProcessing, batchProcessing, otherProcessing).WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(heldSent.Task.IsFaulted, Is.False);
            Assert.That(batchSent.Task.IsFaulted, Is.EqualTo(batchLimitRaised));
            Assert.That(otherSent.Task.IsFaulted, Is.False);
        }

        if (!batchLimitRaised)
        {
            AssertJsonResponse(ReadUnreadBody(batch), root =>
            {
                Assert.That(root.GetArrayLength(), Is.EqualTo(batchSize));
                AssertArrayResult(root[0], 1);
                JsonElement limitExceeded = root[batchSize - 1];
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(limitExceeded.GetProperty("id").GetInt64(), Is.EqualTo(batchSize));
                    Assert.That(limitExceeded.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.LimitExceeded));
                    Assert.That(limitExceeded.GetProperty("error").GetProperty("message").GetString(), Is.EqualTo($"MaxBatchResponseBodySize of {share / 1000}KB exceeded"));
                }
            });
        }
    }

    private static string ReadUnreadBody(DefaultHttpContext context) =>
        Encoding.UTF8.GetString(((MemoryStream)context.Features.Get<IHttpResponseBodyFeature>()!.Stream).ToArray());

    private static async Task<int> SingleResponseSize()
    {
        (string single, _) = await ProcessJsonRpcRequestWithStatus(CreateJsonRpcRequest());
        return Encoding.UTF8.GetByteCount(single);
    }

    private sealed class MinResponseDataRateFeature : IHttpMinResponseDataRateFeature
    {
        public MinDataRate? MinDataRate { get; set; }
    }

    private static readonly JsonRpcUrl UnauthenticatedEngineUrl = new("http", "127.0.0.1", 0, RpcEndpoint.Http, false, [ModuleType.Engine]);

    private static (DefaultHttpContext Context, TaskCompletionSource Sent) CreateUnreadContext(string? requestJson = null, string? connectionId = null, IPAddress? remoteAddress = null, TaskCompletionSource? completing = null, StringValues forwardedFor = default)
    {
        TaskCompletionSource sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] request = Encoding.UTF8.GetBytes(requestJson ?? CreateJsonRpcRequest());
        DefaultHttpContext context = new();
        context.Connection.Id = connectionId ?? Guid.NewGuid().ToString();
        context.Connection.RemoteIpAddress = remoteAddress;
        if (forwardedFor.Count > 0) context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(request);
        context.Request.ContentLength = request.Length;
        context.Request.Protocol = "HTTP/1.1";
        MemoryStream body = new();
        IHttpResponseBodyFeature bodyFeature = Substitute.For<IHttpResponseBodyFeature>();
        bodyFeature.Stream.Returns(body);
        bodyFeature.Writer.Returns(PipeWriter.Create(body, new StreamPipeWriterOptions(leaveOpen: true)));
        bodyFeature.CompleteAsync().Returns(_ =>
        {
            completing?.TrySetResult();
            return sent.Task;
        });
        context.Features.Set(bodyFeature);
        IHttpRequestLifetimeFeature lifetime = Substitute.For<IHttpRequestLifetimeFeature>();
        lifetime.When(static feature => feature.Abort()).Do(_ => sent.TrySetException(new IOException("aborted")));
        context.Features.Set(lifetime);
        return (context, sent);
    }

    [Test]
    public async Task Aborted_queued_request_is_neither_executed_nor_answered([Values] bool batch, [Values] bool bufferResponses, [Values] bool isAuthenticated)
    {
        using QueuedRentalFixture fixture = new(new JsonRpcConfig { BufferResponses = bufferResponses });
        Startup startup = new(fixture.CreateProcessor(), fixture.Service, Substitute.For<IJsonRpcLocalStats>(), new EthereumJsonSerializer(), fixture.Config, NoAuthentication.Instance);
        // In the batch an earlier item is answered first, so there is a started response that must not be finished.
        byte[] request = Encoding.UTF8.GetBytes(batch
            ? $"[{CreateJsonRpcRequest("unknown_method")},{QueuedRentalFixture.Request("2")}]"
            : QueuedRentalFixture.Request());
        QueuedRentalFixture.IProbeRpcModule held = fixture.Hold();
        using CancellationTokenSource abort = new();

        Task<(string Response, int StatusCode)> processing = ProcessJsonRpcRequestWithStatus(new MemoryStream(request), request.Length,
            startup: startup, isAuthenticated: isAuthenticated, configureContext: ctx => ctx.RequestAborted = abort.Token, enabledModules: [ModuleType.Eth]);
        await fixture.WaitUntilQueued(1);
        await abort.CancelAsync();
        (string response, _) = await processing.WaitAsync(QueuedRentalFixture.Watchdog);
        await fixture.ReleaseAndAssertUsable(held);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Is.Empty);
            Assert.That(fixture.Invocations, Is.Zero);
        }
    }

    private static string CreateJsonRpcRequest(string method = GetBlobsV1Method, string idJson = "1", string paramsJson = "[[]]") =>
        $$"""{"jsonrpc":"2.0","id":{{idJson}},"method":"{{method}}","params":{{paramsJson}}}""";

    private static async Task<string> WriteHttpJsonRpcResponse(JsonRpcResponse response, string method = "test")
    {
        HttpJsonRpcResponseSinkFixture fixture = CreateHttpJsonRpcResponseSink();

        await fixture.Sink.WriteSingleAsync(response, new RpcReport(method, 0, true), CancellationToken.None);
        await fixture.Sink.CompleteAsync(CancellationToken.None);

        return Encoding.UTF8.GetString(fixture.ResponseBody.ToArray());
    }

    private static async Task WriteHttpJsonRpcResponseAndAssertReported(HttpJsonRpcResponseSinkFixture fixture, JsonRpcResponse response, string method)
    {
        await fixture.Sink.WriteSingleAsync(response, new RpcReport(method, 0, true), CancellationToken.None);
        await fixture.Sink.CompleteAsync(CancellationToken.None);

        fixture.LocalStats.Received(1).ReportCall(
            Arg.Is<RpcReport>(report => report.Method == method),
            Arg.Any<long>(),
            Arg.Any<long?>());
    }

    private static void AssertArrayResultResponse(string response, long? expectedId = null) =>
        AssertJsonResponse(response, root => AssertArrayResult(root, expectedId));

    private static void AssertBatchArrayResultResponse(string response, int expectedCount, bool assertItemResults = true) =>
        AssertJsonResponse(response, root =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Array));
                Assert.That(root.GetArrayLength(), Is.EqualTo(expectedCount));
            }
            for (int i = 0; assertItemResults && i < expectedCount; i++)
            {
                AssertArrayResult(root[i], i + 1);
            }
        });

    private static void AssertArrayResult(JsonElement root, long? expectedId = null)
    {
        if (expectedId is not null) Assert.That(root.GetProperty("id").GetInt64(), Is.EqualTo(expectedId.Value));

        Assert.That(root.GetProperty("result").ValueKind, Is.EqualTo(JsonValueKind.Array));
    }

    private static void AssertErrorCodeResponse(string response, int expectedCode) =>
        AssertJsonResponse(response, root => Assert.That(root.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(expectedCode)));

    private static void AssertJsonResponse(string response, Action<JsonElement> assert)
    {
        using JsonDocument doc = JsonDocument.Parse(response);
        assert(doc.RootElement);
    }

    private static HttpJsonRpcResponseSinkFixture CreateHttpJsonRpcResponseSink(
        JsonRpcConfig? rpcConfig = null,
        bool isAuthenticated = false,
        bool enableLocalStats = false,
        IJsonRpcLocalStats? jsonRpcLocalStats = null,
        IHttpResponseFeature? responseFeature = null)
    {
        DefaultHttpContext ctx = new();
        MemoryStream responseBody = new();
        if (responseFeature is not null)
        {
            ctx.Features.Set(responseFeature);
        }

        ctx.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(responseBody));

        jsonRpcLocalStats ??= Substitute.For<IJsonRpcLocalStats>();
        jsonRpcLocalStats.IsEnabled.Returns(enableLocalStats);
        HttpJsonRpcResponseSink sink = new(
            ctx,
            new JsonRpcUrl("http", "127.0.0.1", 0, RpcEndpoint.Http, isAuthenticated, [ModuleType.Engine]),
            rpcConfig ?? new JsonRpcConfig(),
            jsonRpcLocalStats,
            LimboLogs.Instance.GetClassLogger<StartupTests>(),
            Stopwatch.GetTimestamp());

        return new(sink, ctx, responseBody, jsonRpcLocalStats);
    }

    private static IHttpResponseFeature CreateResponseFeature(Func<bool> hasStarted)
    {
        IHttpResponseFeature responseFeature = Substitute.For<IHttpResponseFeature>();
        responseFeature.Headers.Returns(new HeaderDictionary());
        responseFeature.HasStarted.Returns(_ => hasStarted());
        return responseFeature;
    }

    private readonly record struct HttpJsonRpcResponseSinkFixture(HttpJsonRpcResponseSink Sink, DefaultHttpContext Context, MemoryStream ResponseBody, IJsonRpcLocalStats LocalStats);

    private static string CreateBlobsBatchRequest(int count)
    {
        string[] requests = new string[count];
        for (int i = 0; i < count; i++) requests[i] = CreateJsonRpcRequest(idJson: (i + 1).ToString());
        return "[" + string.Join(",", requests) + "]";
    }

    private static DefaultHttpContext CreateFastLaneContext(
        int localPort,
        string method = "POST",
        string contentType = "application/json",
        IPAddress? remoteIp = null)
    {
        DefaultHttpContext ctx = new()
        {
            Request =
            {
                Method = method,
                ContentType = contentType,
                Body = new MemoryStream(Encoding.UTF8.GetBytes(CreateJsonRpcRequest("engine_newPayloadV4", paramsJson: "[null,[],null,null]")))
            }
        };

        ctx.Connection.LocalPort = localPort;
        ctx.Connection.RemoteIpAddress = remoteIp ?? IPAddress.Loopback;
        return ctx;
    }

    private static JsonRpcUrl CreateUrl(
        RpcEndpoint endpoint = RpcEndpoint.Http,
        bool isAuthenticated = false) =>
        new("http", "127.0.0.1", 8551, endpoint, isAuthenticated, [ModuleType.Engine]);

    private static readonly TestCaseData[] SimpleResultCases =
    [
        new TestCaseData("ok", "\"ok\"").SetName("string"),
        new TestCaseData("x\"\\\n\u0001", JsonSerializer.Serialize("x\"\\\n\u0001", EthereumJsonSerializer.JsonOptions)).SetName("escaped string"),
        new TestCaseData(false, "false").SetName("false"),
        new TestCaseData(true, "true").SetName("true"),
        new TestCaseData(1, "1").SetName("int"),
        new TestCaseData(1L, "\"0x1\"").SetName("long"),
        new TestCaseData(1UL, "\"0x1\"").SetName("ulong")
    ];

    private class ProbeBlobStreamableResult(Func<PipeWriter, CancellationToken, ValueTask>? write = null) : IStreamableResult, IReadOnlyList<BlobAndProofV2?>, IDisposable
    {
        public int WriteCount { get; private set; }
        public int DisposeCount { get; private set; }

        public int Count => 1;

        public BlobAndProofV2? this[int index] => throw new InvalidOperationException("Generic blob serialization path was used.");

        public ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken)
        {
            WriteCount++;
            if (write is not null) return write(writer, cancellationToken);
            writer.Write("[null]"u8);
            return ValueTask.CompletedTask;
        }

        public IEnumerator<BlobAndProofV2?> GetEnumerator() =>
            throw new InvalidOperationException("Generic blob serialization path was used.");

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public void Dispose() => DisposeCount++;
    }

    private sealed class DeferredProbeBlobStreamableResult(Func<PipeWriter, CancellationToken, ValueTask> write)
        : ProbeBlobStreamableResult(write), IDeferredExecutionResult;

    private sealed class FlushingStreamableResult(Action? onFlushed = null) : IStreamableResult
    {
        public async ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken)
        {
            writer.Write("["u8);
            await writer.FlushAsync(cancellationToken);
            onFlushed?.Invoke();
            writer.Write("null"u8);
            await writer.FlushAsync(cancellationToken);
            onFlushed?.Invoke();
            writer.Write("]"u8);
        }
    }

    private sealed class BoundedFlushingStreamableResult(Action? onFlushed = null) : IBoundedStreamableResult
    {
        public ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken) =>
            new FlushingStreamableResult(onFlushed).WriteToAsync(writer, cancellationToken);
    }

    private sealed class ThrowingReadStream(Exception exception) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw exception;
        public override int Read(Span<byte> buffer) => throw exception;
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromException<int>(exception);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException<int>(exception);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StartupConfiguredKestrelHost : IAsyncDisposable
    {
        private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(30);
        private readonly WebApplication _app;
        private readonly int _port;
        private readonly RequestCapture _requestCapture;

        private StartupConfiguredKestrelHost(WebApplication app, int port, RequestCapture requestCapture)
        {
            _app = app;
            _port = port;
            _requestCapture = requestCapture;
        }

        public string? RequestBody => _requestCapture.Body;

        public static async Task<StartupConfiguredKestrelHost> StartAsync(
            JsonRpcConfig config,
            long? maxRequestBodySize = null,
            bool isAuthenticated = false,
            IRpcAuthentication? authentication = null)
        {
            TestJsonRpcUrlCollection urls = new();
            RequestCapture requestCapture = new();
            IJsonRpcProcessor processor = Substitute.For<IJsonRpcProcessor>();
            processor.ProcessAsync(
                    Arg.Any<ReadOnlyMemory<byte>>(),
                    Arg.Any<JsonRpcContext>(),
                    Arg.Any<IJsonRpcResponseSink>(),
                    Arg.Any<JsonRpcProcessingOptions>(),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    requestCapture.Body = Encoding.UTF8.GetString(call.Arg<ReadOnlyMemory<byte>>().Span);
                    return call.Arg<IJsonRpcResponseSink>().WriteSingleAsync(
                        new JsonRpcSuccessResponse { Result = "ok" }, new RpcReport(GetBlobsV1Method, 0, true), call.Arg<CancellationToken>());
                });

            IJsonRpcService jsonRpcService = Substitute.For<IJsonRpcService>();
            jsonRpcService.GetErrorResponse(Arg.Any<int>(), Arg.Any<string>())
                .Returns(call => new JsonRpcErrorResponse
                {
                    Error = new Error { Code = call.ArgAt<int>(0), Message = call.ArgAt<string>(1) }
                });

            WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.Services.AddLogging();
            builder.Services.AddSingleton<IConfigProvider>(new ConfigProvider(config, new InitConfig { WebSocketsEnabled = false }, new HealthChecksConfig()));
            builder.Services.AddSingleton<IJsonRpcUrlCollection>(urls);
            if (authentication is not null) builder.Services.AddSingleton(authentication);
            builder.Services.AddRouting();
            builder.Services.AddCors(options => options.AddDefaultPolicy(Startup.CreateCorsPolicy(config)));
            builder.Services.AddResponseCompression(options => options.Providers.Add<GzipCompressionProvider>());
            Startup.AddJsonRpcRequestDecompression(builder.Services);
            builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
            {
                options.Limits.MaxRequestBodySize = config.MaxRequestBodySize;
                options.Listen(IPAddress.Loopback, 0);
            });

            WebApplication app = builder.Build();
            new Startup().Configure(
                app,
                app.Environment,
                processor,
                jsonRpcService,
                Substitute.For<IJsonRpcLocalStats>(),
                new EthereumJsonSerializer(),
                new ApplicationLifetime(Substitute.For<Microsoft.Extensions.Logging.ILogger<ApplicationLifetime>>()));

            using CancellationTokenSource cts = new(ResponseTimeout);
            await app.StartAsync(cts.Token);
            int port = ServerUri(app).Port;
            urls.Add(port, new JsonRpcUrl("http", "127.0.0.1", port, RpcEndpoint.Http, isAuthenticated, [ModuleType.Engine], maxRequestBodySize));
            return new StartupConfiguredKestrelHost(app, port, requestCapture);
        }

        public async Task<(int StatusCode, string Body)> PostCompressedAsync(byte[] body, string contentEncoding, string? origin, CancellationToken cancellationToken)
        {
            using HttpClient client = new() { Timeout = ResponseTimeout };
            using HttpRequestMessage request = new(HttpMethod.Post, $"http://127.0.0.1:{_port}/");
            using ByteArrayContent content = new(body);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            content.Headers.ContentEncoding.Add(contentEncoding);
            request.Content = content;
            if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin);
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
        }

        public async Task<(HttpStatusCode StatusCode, bool IsGzip, byte[] Body)> PostAsync(string body, CancellationToken cancellationToken)
        {
            using HttpClient client = new() { Timeout = ResponseTimeout };
            client.DefaultRequestHeaders.AcceptEncoding.Add(new System.Net.Http.Headers.StringWithQualityHeaderValue("gzip"));
            using StringContent content = new(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await client.PostAsync($"http://127.0.0.1:{_port}/", content, cancellationToken);
            return (response.StatusCode, response.Content.Headers.ContentEncoding.Contains("gzip"), await response.Content.ReadAsByteArrayAsync(cancellationToken));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        private sealed class RequestCapture
        {
            public string? Body { get; set; }
        }
    }

    /// <summary>
    /// Real Kestrel listener on a loopback ephemeral port routing every request to
    /// <see cref="Startup.ProcessJsonRpcRequestCoreAsync"/>, so tests can exercise Kestrel's own
    /// HTTP/1.1 framing (chunk parsing, body data-rate timeouts) which <c>DefaultHttpContext</c> bypasses.
    /// </summary>
    private sealed class KestrelJsonRpcHost(IHost host, int port) : IAsyncDisposable
    {
        private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(30);

        public static async Task<KestrelJsonRpcHost> StartAsync(Startup startup, JsonRpcUrl url)
        {
            IHost host = new HostBuilder()
                .ConfigureWebHost(webHost => webHost
                    .UseKestrel(static options =>
                    {
                        options.Listen(IPAddress.Loopback, 0);
                        // Kestrel requires a grace period above its 1 s heartbeat; keep it short so a body that never completes times out quickly.
                        options.Limits.MinRequestBodyDataRate = new MinDataRate(bytesPerSecond: 240, gracePeriod: TimeSpan.FromSeconds(2));
                    })
                    .Configure(app => app.Run(ctx => startup.ProcessJsonRpcRequestCoreAsync(ctx, url))))
                .Build();
            await host.StartAsync();

            int port = 0;
            foreach (string address in host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses)
            {
                port = new Uri(address).Port;
            }

            return new KestrelJsonRpcHost(host, port);
        }

        public async Task<string> PostAsync(string request, CancellationToken cancellationToken) =>
            (await PostWithStatusAsync(request, cancellationToken)).Body;

        public async Task<(int StatusCode, string Body)> PostCompressedAsync(byte[] body, string contentEncoding, CancellationToken cancellationToken)
        {
            using HttpClient client = new() { Timeout = ResponseTimeout };
            using ByteArrayContent content = new(body);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            content.Headers.ContentEncoding.Add(contentEncoding);
            using HttpResponseMessage response = await client.PostAsync($"http://127.0.0.1:{port}/", content, cancellationToken);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
        }

        public async Task<(int StatusCode, string Body)> PostWithStatusAsync(string request, CancellationToken cancellationToken)
        {
            using HttpClient client = new() { Timeout = ResponseTimeout };
            using StringContent content = new(request, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await client.PostAsync($"http://127.0.0.1:{port}/", content, cancellationToken);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
        }

        public async Task<(int StatusCode, string Body)> SendRawAsync(byte[] request)
        {
            using TcpClient client = new();
            await client.ConnectAsync(IPAddress.Loopback, port);
            using NetworkStream stream = client.GetStream();
            await stream.WriteAsync(request);

            using CancellationTokenSource cts = new(ResponseTimeout);
            StringBuilder raw = new();
            byte[] buffer = new byte[16 * 1024];
            string? headers = null;
            string body = string.Empty;
            while (true)
            {
                int read = await stream.ReadAsync(buffer, cts.Token);
                if (read == 0) break;

                // Latin-1 keeps byte count == char count, so Content-Length arithmetic works on the string.
                raw.Append(Encoding.Latin1.GetString(buffer, 0, read));
                string received = raw.ToString();
                int headersEnd = received.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headersEnd < 0) continue;

                headers = received[..headersEnd];
                body = received[(headersEnd + 4)..];
                if (IsBodyComplete(headers, body)) break;
            }

            Assert.That(headers, Is.Not.Null, $"Incomplete HTTP response: {raw}");
            int statusCode = int.Parse(headers!.Split(' ', 3)[1]);
            if (IsChunked(headers)) body = Dechunk(body);
            return (statusCode, body);
        }

        private static bool IsChunked(string headers) =>
            headers.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase);

        private static bool IsBodyComplete(string headers, string body)
        {
            if (IsChunked(headers)) return body.EndsWith("0\r\n\r\n", StringComparison.Ordinal);

            const string contentLengthHeader = "Content-Length: ";
            int index = headers.IndexOf(contentLengthHeader, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;

            int valueStart = index + contentLengthHeader.Length;
            int valueEnd = headers.IndexOf("\r\n", valueStart, StringComparison.Ordinal);
            long contentLength = long.Parse(valueEnd < 0 ? headers[valueStart..] : headers[valueStart..valueEnd]);
            return body.Length >= contentLength;
        }

        private static string Dechunk(string chunked)
        {
            StringBuilder result = new();
            int position = 0;
            while (true)
            {
                int lineEnd = chunked.IndexOf("\r\n", position, StringComparison.Ordinal);
                if (lineEnd < 0) break;

                int size = Convert.ToInt32(chunked[position..lineEnd], 16);
                if (size == 0) break;

                result.Append(chunked, lineEnd + 2, size);
                position = lineEnd + 2 + size + 2;
            }

            return result.ToString();
        }

        public async ValueTask DisposeAsync()
        {
            await host.StopAsync();
            host.Dispose();
        }
    }

    private sealed class TestJsonRpcUrlCollection : Dictionary<int, JsonRpcUrl>, IJsonRpcUrlCollection
    {
        public TestJsonRpcUrlCollection() { }

        public TestJsonRpcUrlCollection(JsonRpcUrl url)
            : base(capacity: 1) => Add(url.Port, url);

        public string[] Urls => Values.Select(static url => url.ToString()).ToArray();
    }
}
