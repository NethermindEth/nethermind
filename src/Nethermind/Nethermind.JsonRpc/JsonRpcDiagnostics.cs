// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Abstractions;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Nethermind.Core.Resettables;
using Nethermind.Logging;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc;

/// <summary>
/// The optional recording and tracing side of request processing: the <c>RpcRecorder</c> files and the Trace-level
/// response dumps.
/// </summary>
/// <remarks>
/// Every member is a no-op or a pass-through unless the corresponding diagnostic is switched on, so callers may
/// invoke them unconditionally on the hot path. The recorder exists only for some values of
/// <see cref="IJsonRpcConfig.RpcRecorderState"/>, so the <c>IsRecording</c> predicates test for it rather than
/// inferring it from the flags.
/// </remarks>
internal sealed class JsonRpcDiagnostics
{
    private static readonly StreamPipeReaderOptions PipeReaderOptions = new(leaveOpen: false);

    private readonly IJsonRpcConfig _jsonRpcConfig;
    private readonly ILogger _logger;
    private readonly Recorder? _recorder;

    public JsonRpcDiagnostics(IJsonRpcConfig jsonRpcConfig, IFileSystem fileSystem, ILogger logger)
    {
        _jsonRpcConfig = jsonRpcConfig;
        _logger = logger;

        if (jsonRpcConfig.RpcRecorderState != RpcRecorderState.None)
        {
            if (_logger.IsWarn) _logger.Warn("Enabling JSON RPC diagnostics recorder - this will affect performance and should be only used in a diagnostics mode.");
            string recorderBaseFilePath = jsonRpcConfig.RpcRecorderBaseFilePath.GetApplicationResourcePath();
            _recorder = new Recorder(recorderBaseFilePath, fileSystem, _logger);
        }
    }

    private bool IsRecordingRequest => _recorder is not null && (_jsonRpcConfig.RpcRecorderState & RpcRecorderState.Request) != 0;

    private bool IsRecordingResponse => _recorder is not null && (_jsonRpcConfig.RpcRecorderState & RpcRecorderState.Response) != 0;

    public JsonRpcResult.Entry RecordResponse(JsonRpcResponse response, in RpcReport report) =>
        RecordResponse(new JsonRpcResult.Entry(response, report));

    public JsonRpcResult.Entry RecordResponse(in JsonRpcResult.Entry result) =>
        !IsRecordingResponse ? result : RecordResponseSlow(result);

    public void RecordRequest(ReadOnlyMemory<byte> requestBody)
    {
        if (IsRecordingRequest) RecordRequestSlow(requestBody);
    }

    /// <summary>Records the whole request body, returning a reader positioned back at its start.</summary>
    /// <remarks>The original reader is drained when recording is on, so the caller must continue with the returned one.</remarks>
    public ValueTask<PipeReader> RecordRequest(PipeReader reader) =>
        IsRecordingRequest ? RecordRequestSlow(reader) : new(reader);

    public void TraceResult(in JsonRpcResult.Entry response)
    {
        if (_logger.IsTrace) TraceResultSlow(response);
    }

    public void TraceResult(JsonRpcErrorResponse response)
    {
        if (_logger.IsTrace) TraceResultSlow(response);
    }

    public void TraceRequestError(JsonRpcRequest request, JsonRpcResponse response)
    {
        if (_logger.IsTrace) TraceRequestErrorSlow(request, response);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RecordRequestSlow(ReadOnlyMemory<byte> requestBody) =>
        _recorder!.RecordRequest(Encoding.UTF8.GetString(requestBody.Span));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async ValueTask<PipeReader> RecordRequestSlow(PipeReader reader)
    {
        Stream memoryStream = RecyclableStream.GetStream("recorder");
        await reader.CopyToAsync(memoryStream);
        memoryStream.Seek(0, SeekOrigin.Begin);

        StreamReader streamReader = new(memoryStream);

        string requestString = await streamReader.ReadToEndAsync();
        _recorder!.RecordRequest(requestString);

        memoryStream.Seek(0, SeekOrigin.Begin);
        return PipeReader.Create(memoryStream, PipeReaderOptions);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceResultSlow(in JsonRpcResult.Entry response) =>
        _logger.Trace($"Sending JSON RPC response: {SerializeForDiagnostics(response, SensitiveLogMasking.Enabled)}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceResultSlow(JsonRpcErrorResponse response) =>
        _logger.Trace($"Sending JSON RPC response: {SerializeResponseForDiagnostics(response)}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceRequestErrorSlow(JsonRpcRequest request, JsonRpcResponse response) =>
        _logger.Trace($"Error when handling {request} | {SerializeResponseForDiagnostics(response)}");

    private static string SerializeResponseForDiagnostics(JsonRpcResponse response)
    {
        if (SensitiveLogMasking.Enabled && TryGetDiagnosticResponse(response, maskErrorDetails: true, out JsonRpcResponse? diagnosticResponse))
        {
            response = diagnosticResponse;
        }

        ArrayBufferWriter<byte> writer = new();
        JsonRpcResponseWriter.Write(writer, response, EthereumJsonSerializer.JsonOptionsIndented);
        return Encoding.UTF8.GetString(writer.WrittenSpan);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsonRpcResult.Entry RecordResponseSlow(in JsonRpcResult.Entry result)
    {
        _recorder!.RecordResponse(SerializeForDiagnostics(result));
        return result;
    }

    private static string SerializeForDiagnostics(in JsonRpcResult.Entry response, bool maskErrorDetails = false)
    {
        JsonRpcResponse responseToSerialize = TryGetDiagnosticResponse(response.Response, maskErrorDetails, out JsonRpcResponse? diagnosticResponse)
            ? diagnosticResponse
            : response.Response;

        ArrayBufferWriter<byte> writer = new();
        JsonRpcResponseWriter.Write(writer, responseToSerialize, EthereumJsonSerializer.JsonOptionsIndented);
        using JsonDocument document = JsonDocument.Parse(writer.WrittenMemory);
        return TypeInfoJsonSerializer.Serialize(new DiagnosticJsonRpcResult(document.RootElement, response.Report), EthereumJsonSerializer.JsonOptionsIndented);
    }

    /// <summary>Omits results that run while they are written, and optionally masks error details in diagnostic copies.</summary>
    private static bool TryGetDiagnosticResponse(JsonRpcResponse response, bool maskErrorDetails, [NotNullWhen(true)] out JsonRpcResponse? diagnosticResponse)
    {
        diagnosticResponse = response switch
        {
            _ when response.RequiresModuleDuringSerialization || response.TryGetStreamableResult(out _) => new JsonRpcSuccessResponse
            {
                Id = response.Id,
                Result = "# streamable response omitted #"
            },
            JsonRpcErrorResponse { Error: { } error } errorResponse when maskErrorDetails || error.Data is IStreamableResult => new JsonRpcErrorResponse
            {
                Id = errorResponse.Id,
                Error = new Error
                {
                    Code = error.Code,
                    Message = maskErrorDetails ? "[redacted]" : error.Message,
                    Data = maskErrorDetails ? error.Data is null ? null : "[redacted]" : "# streamable error data omitted #",
                    SuppressWarning = error.SuppressWarning,
                    OperatorActionable = error.OperatorActionable,
                    RequestError = error.RequestError
                }
            },
            _ => null
        };

        return diagnosticResponse is not null;
    }

    internal readonly record struct DiagnosticJsonRpcResult(JsonElement Response, RpcReport Report);
}
