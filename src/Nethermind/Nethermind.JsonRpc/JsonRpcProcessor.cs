// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Abstractions;
using System.IO.Pipelines;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Nethermind.Config;
using Nethermind.Core.Extensions;
using Nethermind.Logging;

namespace Nethermind.JsonRpc;

/// <summary>Reads JSON-RPC requests off a transport and writes the responses to a sink.</summary>
/// <remarks>
/// Owns the transport-facing state machine only: the pipe read loop, the complete-body fast path, batch iteration
/// and per-request dispatch classification. Decoding bytes into requests belongs to
/// <see cref="JsonRpcRequestDecoder"/>, batch enumeration to <see cref="IJsonRpcBatchItemSource"/>, and recording
/// and tracing to <see cref="JsonRpcDiagnostics"/>.
/// </remarks>
public sealed class JsonRpcProcessor : IJsonRpcProcessor
{
    private readonly IJsonRpcConfig _jsonRpcConfig;
    private readonly ILogger _logger;
    private readonly IJsonRpcService _jsonRpcService;
    private readonly JsonRpcDiagnostics _diagnostics;
    private readonly IProcessExitSource? _processExitSource;
    private readonly FrozenDictionary<string, IBatchConcurrencyStrategy> _batchConcurrency;

    public JsonRpcProcessor(IJsonRpcService jsonRpcService, IJsonRpcConfig jsonRpcConfig, IFileSystem fileSystem, ILogManager logManager,
        IProcessExitSource? processExitSource = null, IEnumerable<IBatchConcurrencyStrategy>? batchConcurrencyStrategies = null)
    {
        _logger = logManager?.GetClassLogger<JsonRpcProcessor>() ?? throw new ArgumentNullException(nameof(logManager));
        ArgumentNullException.ThrowIfNull(fileSystem);

        _jsonRpcService = jsonRpcService ?? throw new ArgumentNullException(nameof(jsonRpcService));
        _jsonRpcConfig = jsonRpcConfig ?? throw new ArgumentNullException(nameof(jsonRpcConfig));

        _processExitSource = processExitSource;
        _batchConcurrency = (batchConcurrencyStrategies ?? [])
            .SelectMany(static strategy => strategy.Methods, static (strategy, method) => (method, strategy))
            .ToFrozenDictionary(static entry => entry.method, static entry => entry.strategy);
        _diagnostics = new JsonRpcDiagnostics(_jsonRpcConfig, fileSystem, _logger);
    }

    public CancellationToken ProcessExit => _processExitSource?.Token ?? default;

    public ValueTask ProcessAsync(
        PipeReader reader,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        JsonRpcProcessingOptions options,
        CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? timeoutSource = RentTimeout(context);

        return ProcessCoreAsync(reader, context, sink, options, timeoutSource, timeoutSource?.Token ?? CancellationToken.None, cancellationToken);
    }

    public ValueTask ProcessAsync(
        ReadOnlyMemory<byte> requestBody,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        JsonRpcProcessingOptions options,
        CancellationToken cancellationToken = default) =>
        ProcessMemoryCoreAsync(requestBody, context, sink, options, cancellationToken);

    private CancellationTokenSource? RentTimeout(JsonRpcContext context) =>
        context.IsAuthenticated ? null : _jsonRpcConfig.BuildTimeoutCancellationToken();

    private async ValueTask ProcessMemoryCoreAsync(
        ReadOnlyMemory<byte> requestBody,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        JsonRpcProcessingOptions options,
        CancellationToken cancellationToken)
    {
        if (ProcessExit.IsCancellationRequested)
        {
            await WriteShutdownResponseAsync(sink, cancellationToken);
            return;
        }

        _diagnostics.RecordRequest(requestBody);

        if (options.InputMode != JsonRpcInputMode.SingleDocument)
        {
            await ProcessCompleteMessageToSink(requestBody, context, sink, cancellationToken);
            return;
        }

        await ProcessSingleDocumentMemoryToSink(requestBody, context, sink, options, cancellationToken);
    }

    private async ValueTask ProcessCompleteMessageToSink(ReadOnlyMemory<byte> message, JsonRpcContext context, IJsonRpcResponseSink sink, CancellationToken cancellationToken)
    {
        JsonRpcResult.Entry? result;
        try
        {
            (_, result) = await ProcessCompleteDocumentsAsync(message, context, sink, cancellationToken);
        }
        catch (BadHttpRequestException e)
        {
            Handle(e);
            return;
        }
        catch (ConnectionResetException e)
        {
            Handle(e);
            return;
        }

        if (result.HasValue)
        {
            await WriteSingleEntryAsync(result.Value, sink, cancellationToken);
        }
    }

    private async ValueTask ProcessCoreAsync(
        PipeReader reader,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        JsonRpcProcessingOptions options,
        CancellationTokenSource? timeoutSource,
        CancellationToken timeoutToken,
        CancellationToken cancellationToken,
        bool recordRequest = true)
    {
        using PipeJsonProcessingState processingState = new(JsonRpcRequestDecoder.CreateJsonReaderState(options));
        try
        {
            if (ProcessExit.IsCancellationRequested)
            {
                await WriteShutdownResponseAsync(sink, cancellationToken);
                return;
            }

            if (recordRequest)
            {
                reader = await _diagnostics.RecordRequest(reader);
            }

            while (!processingState.ShouldExit)
            {
                long startTime = Stopwatch.GetTimestamp();
                ReadResult readResult;
                try
                {
                    readResult = await reader.ReadAsync(timeoutToken);
                }
                catch (BadHttpRequestException e)
                {
                    Handle(e);
                    break;
                }
                catch (ConnectionResetException e)
                {
                    Handle(e);
                    break;
                }

                await ProcessReadResultToSink(reader, readResult, processingState, context, sink, options, startTime, cancellationToken);
            }
        }
        finally
        {
            await reader.CompleteAsync();
            if (timeoutSource is not null)
                JsonRpcConfigExtension.ReturnTimeoutCancellationToken(timeoutSource);
        }
    }

    private async ValueTask ProcessReadResultToSink(
        PipeReader reader,
        ReadResult readResult,
        PipeJsonProcessingState processingState,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        JsonRpcProcessingOptions options,
        long startTime,
        CancellationToken cancellationToken)
    {
        ReadOnlySequence<byte> buffer = readResult.Buffer;
        PipeAdvance advance = new(reader);

        try
        {
            bool isCompleted = readResult.IsCompleted || readResult.IsCanceled;
            JsonRpcResult.Entry? result = null;

            if (processingState.HasPendingSingleDocument)
            {
                JsonDocument pendingDocument = processingState.TakePendingSingleDocument(out long pendingStartTime);
                result = await ProcessSingleDocumentToSink(processingState, pendingDocument, pendingStartTime, buffer, isCompleted, context, sink, options, cancellationToken);
                advance.Consumed(in buffer);
            }
            else
            {
                if (processingState.FreshState)
                {
                    buffer = buffer.TrimStart();
                }

                if (buffer.IsEmpty && readResult.IsCompleted && options.InputMode == JsonRpcInputMode.SingleDocument)
                {
                    result = GetParsingError(startTime, context, "Error during parsing/validation: empty request.");
                    processingState.ShouldExit = true;
                }
                else if (!buffer.IsEmpty)
                {
                    try
                    {
                        bool handledAsCompleteBody = false;
                        bool isSingleDocument = options.InputMode == JsonRpcInputMode.SingleDocument;
                        // A held-over partial document lives in the reader state, so only a fresh multi-document read
                        // can be answered from its bytes alone.
                        if (isCompleted && buffer.IsSingleSegment && (isSingleDocument || processingState.FreshState))
                        {
                            CompleteBodyOutcome outcome;
                            JsonRpcResult.Entry? entry;
                            try
                            {
                                (outcome, entry) = isSingleDocument
                                    ? await TryProcessCompleteBodyAsync(buffer.First, context, sink, startTime, cancellationToken)
                                    : await ProcessCompleteDocumentsAsync(buffer.First, context, sink, cancellationToken);
                            }
                            catch
                            {
                                // Whatever throws out of that call - a dispatch or a sink write - ends the read
                                // loop, and this branch already knows the buffer holds the whole body, so report
                                // it consumed as a normal return would.
                                advance.Consumed(in buffer);
                                throw;
                            }

                            if (outcome != CompleteBodyOutcome.NotApplicable)
                            {
                                // Answered, with responses or with a parse error: a complete single-segment body is
                                // the whole request either way, so nothing is left for another read.
                                handledAsCompleteBody = true;
                                processingState.ShouldExit = true;
                                result = entry;
                                advance.Consumed(in buffer);
                            }
                        }

                        if (!handledAsCompleteBody)
                        {
                            JsonDocument? jsonDocument = null;
                            bool undecodable = false;
                            try
                            {
                                // Decode only; see JsonRpcRequestDecoder.IsRequestDecodingException for why this
                                // cannot be folded into the outer catch.
                                processingState.FreshState = JsonRpcRequestDecoder.TryParseJson(ref buffer, isCompleted, ref processingState.ReaderState, out jsonDocument, options);
                            }
                            catch (Exception ex) when (JsonRpcRequestDecoder.IsRequestDecodingException(ex))
                            {
                                result = GetParsingError(startTime, context, "Error during parsing/validation.", ex);
                                processingState.ShouldExit = true;
                                undecodable = true;
                                advance.Consumed(in buffer);
                            }

                            if (!undecodable && processingState.FreshState && jsonDocument is not null)
                            {
                                if (options.InputMode == JsonRpcInputMode.SingleDocument)
                                {
                                    result = await ProcessSingleDocumentToSink(processingState, jsonDocument, startTime, buffer, isCompleted, context, sink, options, cancellationToken);
                                    advance.Consumed(in buffer);
                                }
                                else
                                {
                                    await ProcessJsonDocumentToSink(jsonDocument, context, sink, options, startTime, cancellationToken);
                                }
                            }
                            else if (!undecodable && isCompleted && !buffer.IsEmpty)
                            {
                                result = GetParsingError(startTime, context, "Error during parsing/validation: incomplete request.");
                                processingState.ShouldExit = true;
                            }

                            if (!advance.Reported)
                            {
                                advance.Examined(in buffer);
                            }
                        }
                    }
                    catch (BadHttpRequestException e)
                    {
                        Handle(e);
                        processingState.ShouldExit = true;
                    }
                    catch (ConnectionResetException e)
                    {
                        Handle(e);
                        processingState.ShouldExit = true;
                    }
                }
            }

            if (result.HasValue)
            {
                await WriteSingleEntryAsync(result.Value, sink, cancellationToken);
            }

            processingState.ShouldExit |= isCompleted && buffer.IsEmpty;
        }
        finally
        {
            if (!advance.Reported)
            {
                advance.Examined(in buffer);
            }
        }
    }

    /// <summary>Ends a single-document read: reject trailing data, dispatch once the body is complete, or hold it.</summary>
    /// <param name="startTime">When this document's request started - for a held document, the read that parsed it.</param>
    /// <param name="trailingBuffer">Whatever follows the document. Anything but whitespace is an error.</param>
    /// <returns>The parse error to write, or <c>null</c> when there is nothing to answer yet.</returns>
    /// <remarks>
    /// Takes ownership of <paramref name="jsonDocument"/>: it is disposed on the error path, handed to
    /// <see cref="ProcessJsonDocumentToSink"/> (which disposes it) once the body is complete, or handed back to
    /// <paramref name="processingState"/> to be disposed with it.
    /// </remarks>
    private async ValueTask<JsonRpcResult.Entry?> ProcessSingleDocumentToSink(
        PipeJsonProcessingState processingState,
        JsonDocument jsonDocument,
        long startTime,
        ReadOnlySequence<byte> trailingBuffer,
        bool isCompleted,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        JsonRpcProcessingOptions options,
        CancellationToken cancellationToken)
    {
        trailingBuffer = trailingBuffer.TrimStart();
        if (!trailingBuffer.IsEmpty)
        {
            jsonDocument.Dispose();
            processingState.ShouldExit = true;
            return GetParsingError(startTime, context, "Error during parsing/validation: trailing data after JSON-RPC request.");
        }

        if (isCompleted)
        {
            await ProcessJsonDocumentToSink(jsonDocument, context, sink, options, startTime, cancellationToken);
            processingState.ShouldExit = true;
        }
        else
        {
            processingState.SetPendingSingleDocument(jsonDocument, startTime);
        }

        return null;
    }

    private async ValueTask ProcessSingleDocumentMemoryToSink(
        ReadOnlyMemory<byte> requestBody,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        JsonRpcProcessingOptions options,
        CancellationToken cancellationToken)
    {
        long startTime = Stopwatch.GetTimestamp();

        (CompleteBodyOutcome outcome, JsonRpcResult.Entry? entry) =
            await TryProcessCompleteBodyAsync(requestBody, context, sink, startTime, cancellationToken);

        if (outcome == CompleteBodyOutcome.Handled)
        {
            return;
        }

        if (outcome == CompleteBodyOutcome.ParseError)
        {
            await WriteSingleEntryAsync(entry!.Value, sink, cancellationToken);
            return;
        }

        PipeReader reader = PipeReader.Create(new ReadOnlySequence<byte>(requestBody));
        await ProcessCoreAsync(reader, context, sink, options, timeoutSource: null, timeoutToken: CancellationToken.None, cancellationToken, recordRequest: false);
    }

    private enum CompleteBodyOutcome
    {
        /// <summary>Not one complete JSON-RPC document; the caller must fall back to the incremental parser.</summary>
        NotApplicable,

        /// <summary>Answered in full - one request, or a whole batch.</summary>
        Handled,

        /// <summary>Undecodable or not a valid request object; the returned entry is the error to write.</summary>
        ParseError,
    }

    /// <summary>Answers a request body that is already complete in memory: one JSON-RPC object, or one batch array.</summary>
    /// <remarks>
    /// Shared by the direct-memory transport and the pipe loop's complete-body fast path, so the two cannot drift on
    /// which shapes take the fast route or on where the decode guard sits. Only the decode is guarded (see
    /// <see cref="JsonRpcRequestDecoder.IsRequestDecodingException"/>); dispatching a decoded request happens outside
    /// it, so a node fault surfacing as an <see cref="InvalidOperationException"/> is not answered as a parse error.
    /// </remarks>
    private async ValueTask<(CompleteBodyOutcome Outcome, JsonRpcResult.Entry? Entry)> TryProcessCompleteBodyAsync(
        ReadOnlyMemory<byte> body,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        long startTime,
        CancellationToken cancellationToken)
    {
        JsonRpcRequest? directRequest;
        ReadOnlyMemory<byte> batchBody = default;
        int batchCount = 0;
        bool isBatch = false;

        try
        {
            if (!JsonRpcRequestDecoder.TryReadSingleObjectRequest(body, out directRequest))
            {
                isBatch = JsonRpcRequestDecoder.TryGetBatchBody(body, out batchBody, out batchCount);
            }
        }
        catch (JsonRpcInvalidRequestException)
        {
            return (CompleteBodyOutcome.ParseError, CreateInvalidRequestEntry(startTime));
        }
        catch (Exception ex) when (JsonRpcRequestDecoder.IsRequestDecodingException(ex))
        {
            return (CompleteBodyOutcome.ParseError, CreateBodyParsingError(context, startTime, ex));
        }

        if (directRequest is not null)
        {
            await ProcessSingleRequestToSink(directRequest, context, sink, cancellationToken);
            return (CompleteBodyOutcome.Handled, null);
        }

        if (!isBatch)
        {
            return (CompleteBodyOutcome.NotApplicable, null);
        }

        await RunBatchAsync(new MemoryBatchItemSource(batchBody, batchCount), context, sink, cancellationToken);

        return (CompleteBodyOutcome.Handled, null);
    }

    /// <summary>Answers, in order, every top-level JSON value of a framed message that is already complete in memory.</summary>
    /// <remarks>
    /// Equivalent to the incremental parser's multi-document loop, but objects and batches take the same raw-bytes
    /// decode as <see cref="TryProcessCompleteBodyAsync"/> instead of being parsed into a <see cref="JsonDocument"/>.
    /// Each value is answered before the next one is read, so a malformed value ends the message with a parse error
    /// only after everything in front of it has been answered.
    /// </remarks>
    private async ValueTask<(CompleteBodyOutcome Outcome, JsonRpcResult.Entry? Entry)> ProcessCompleteDocumentsAsync(
        ReadOnlyMemory<byte> message,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        CancellationToken cancellationToken)
    {
        int offset = 0;
        while (true)
        {
            long startTime = Stopwatch.GetTimestamp();
            ReadOnlyMemory<byte> document;
            JsonTokenType rootToken;
            try
            {
                if (!JsonRpcRequestDecoder.TryReadNextDocument(message, ref offset, out document, out rootToken))
                {
                    return (CompleteBodyOutcome.Handled, null);
                }
            }
            catch (Exception ex) when (JsonRpcRequestDecoder.IsRequestDecodingException(ex))
            {
                return (CompleteBodyOutcome.ParseError, CreateBodyParsingError(context, startTime, ex));
            }

            switch (rootToken)
            {
                case JsonTokenType.StartObject:
                    JsonRpcRequest? request;
                    try
                    {
                        JsonRpcRequestDecoder.TryReadSingleObjectRequest(document, out request);
                    }
                    catch (JsonRpcInvalidRequestException)
                    {
                        await WriteInvalidRequestAsync(sink, startTime, cancellationToken);
                        break;
                    }
                    catch (Exception ex) when (JsonRpcRequestDecoder.IsRequestDecodingException(ex))
                    {
                        // The value itself is well-formed, so it is answered alone and the next one is still read.
                        await WriteSingleEntryAsync(CreateBodyParsingError(context, startTime, ex), sink, cancellationToken);
                        break;
                    }

                    // Only a non-object root is declined rather than decoded or thrown on.
                    await ProcessSingleRequestToSink(request!, context, sink, cancellationToken);
                    break;
                case JsonTokenType.StartArray:
                    JsonRpcRequestDecoder.TryGetBatchBody(document, out ReadOnlyMemory<byte> batchBody, out int batchCount);
                    await RunBatchAsync(new MemoryBatchItemSource(batchBody, batchCount), context, sink, cancellationToken);
                    break;
                default:
                    await WriteInvalidRequestAsync(sink, startTime, cancellationToken);
                    break;
            }
        }
    }

    private JsonRpcResult.Entry CreateBodyParsingError(JsonRpcContext context, long startTime, Exception exception) =>
        GetParsingError(startTime, context, "Error during parsing/validation.", exception);

    private void Handle(ConnectionResetException e)
    {
        if (_logger.IsTrace) _logger.Trace($"Connection reset.{Environment.NewLine}{e}");
    }

    private void Handle(BadHttpRequestException e)
    {
        Metrics.JsonRpcRequestDeserializationFailures++;
        if (_logger.IsDebug) _logger.Debug($"Couldn't read request.{Environment.NewLine}{e}");
    }

    private async ValueTask ProcessJsonDocumentToSink(
        JsonDocument jsonDocument,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        JsonRpcProcessingOptions options,
        long startTime,
        CancellationToken cancellationToken)
    {
        try
        {
            JsonElement rootElement = jsonDocument.RootElement;
            switch (rootElement.ValueKind)
            {
                case JsonValueKind.Object:
                    JsonRpcRequest request;
                    try
                    {
                        // Decode only; see JsonRpcRequestDecoder.IsRequestDecodingException.
                        request = JsonRpcRequestDecoder.CreateRequest(rootElement);
                    }
                    catch (JsonRpcInvalidRequestException)
                    {
                        await WriteInvalidRequestAsync(sink, startTime, cancellationToken);
                        break;
                    }
                    catch (Exception ex) when (JsonRpcRequestDecoder.IsRequestDecodingException(ex))
                    {
                        // -32700, not -32600: the bytes never decoded into a request, so there is nothing to
                        // call invalid.
                        JsonRpcResult.Entry result = GetParsingError(startTime, context, "Error during parsing/validation.", ex);
                        await WriteSingleEntryAsync(result, sink, cancellationToken);
                        break;
                    }

                    if (_logger.IsDebug) DebugRequest(request, context);

                    JsonRpcResult.Entry singleResponse = await HandleSingleRequest(request, context, cancellationToken);
                    await WriteSingleResponseAsync(request, singleResponse, context, sink, cancellationToken);
                    break;

                case JsonValueKind.Array:
                    await RunBatchAsync(new DocumentBatchItemSource(rootElement), context, sink, cancellationToken);
                    break;

                default:
                    await WriteInvalidRequestAsync(sink, startTime, cancellationToken);
                    break;
            }
        }
        finally
        {
            jsonDocument.Dispose();
        }
    }

    private async ValueTask ProcessSingleRequestToSink(
        JsonRpcRequest request,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_logger.IsDebug) DebugRequest(request, context);

            JsonRpcResult.Entry response = await HandleSingleRequest(request, context, cancellationToken);
            await WriteSingleResponseAsync(request, response, context, sink, cancellationToken);
        }
        finally
        {
            request.DisposeParsedParamsDocument();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DebugRequest(JsonRpcRequest request, JsonRpcContext context) =>
        _logger.Debug($"JSON RPC request {request.MethodForLogging}{DescribeRemoteAddress(context)}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DebugBatchRequest(JsonRpcRequest request, JsonRpcContext context, int requestIndex, int requestCount) =>
        _logger.Debug($"JSON RPC batch request {requestIndex}/{requestCount} {request.MethodForLogging}{DescribeRemoteAddress(context)}");

    /// <summary>Runs one JSON-RPC batch: size limit, then decode-dispatch-write per item, then close the array.</summary>
    /// <remarks>
    /// One loop for both transports: the raw-bytes and parsed-document paths differ only in how items are
    /// enumerated, which <typeparamref name="TSource"/> supplies. Constrained to <c>struct</c> so the calls into it
    /// do not box and it JITs once per source; that also means <paramref name="source"/> is iterated in place, so
    /// its cursor must be mutable state on the struct rather than a copy.
    /// </remarks>
    private async ValueTask RunBatchAsync<TSource>(
        TSource source,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        CancellationToken cancellationToken)
        where TSource : struct, IJsonRpcBatchItemSource
    {
        int requestCount = source.Count;
        if (!context.IsAuthenticated && requestCount > _jsonRpcConfig.MaxBatchSize)
        {
            await WriteBatchSizeLimitErrorAsync(requestCount, sink, cancellationToken);
            return;
        }

        long startTime = Stopwatch.GetTimestamp();
        int requestIndex = 0;
        bool isStopped = false;
        // Deferred until the first answered item, so a batch of notifications only writes nothing.
        bool batchStarted = false;
        BatchRequestJsonLifetime batchRequestJsonLifetime = new();
        // Override calls rent from an environment pool of this size, which rejects rather than queues.
        int concurrency = context.BatchLimits is null
            ? Math.Min(Math.Min(_jsonRpcConfig.BatchProcessingConcurrency, _jsonRpcConfig.EthModuleConcurrentInstances ?? Environment.ProcessorCount), requestCount)
            : 1;
        BatchExecutionWindow? window = null;

        try
        {
            bool hasNext = source.TryGetNext(out JsonRpcRequest? request, out Exception? decodeException);
            // Tracked as soon as read: deciding whether an item joins the window may already parse its params.
            if (hasNext && request is not null) batchRequestJsonLifetime.TrackUntilBatchEnd(request);
            while (hasNext || window?.Count > 0)
            {
                while (hasNext
                    && request is not null
                    && !isStopped
                    && concurrency > 1
                    && CanExecuteConcurrently(request, concurrency)
                    && !(window ??= new BatchExecutionWindow(concurrency, this, context, cancellationToken)).IsFull)
                {
                    if (_logger.IsDebug) DebugBatchRequest(request, context, requestIndex + window.Count + 1, requestCount);
                    window.Add(request);
                    hasNext = source.TryGetNext(out request, out decodeException);
                    if (hasNext && request is not null) batchRequestJsonLifetime.TrackUntilBatchEnd(request);
                }

                requestIndex++;
                if (context.BatchLimits is not null && (request is null || !IsNotification(request, context))
                    && sink.GetBatchLimitResponse(request) is { } limitResponse)
                {
                    await WriteBatchEntryAsync(new(limitResponse, RpcReport.Error), ref batchStarted, sink, cancellationToken);
                    break;
                }
                if (context.BatchLimits is { } limits && requestIndex > limits.MaxEnvelopes)
                {
                    while (hasNext)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (request is null || !IsNotification(request, context))
                        {
                            JsonRpcId id = request is { Id.IsMissing: false } ? request.Id : JsonRpcId.Null;
                            JsonRpcErrorResponse error = _jsonRpcService.GetErrorResponse(ErrorCodes.LimitExceeded,
                                $"Batch exceeds {limits.MaxEnvelopes} envelopes; submit this and remaining requests separately.", in id);
                            await WriteBatchEntryAsync(new(error, RpcReport.Error), ref batchStarted, sink, cancellationToken);
                            break;
                        }
                        hasNext = source.TryGetNext(out request, out _);
                        if (hasNext && request is not null) batchRequestJsonLifetime.TrackUntilBatchEnd(request);
                    }
                    break;
                }
                if (window?.Count > 0)
                {
                    Task<JsonRpcResult.Entry>? execution = window.Take(out JsonRpcRequest executed);
                    JsonRpcResult.Entry executedResponse = execution is null ? await HandleSingleRequest(executed, context, cancellationToken) : await execution;
                    if (isStopped)
                    {
                        // Already executed alongside the item that stopped the batch, so it is answered as if it never ran.
                        executedResponse.Dispose();
                        executedResponse = CreateBatchResponseLimitEntry(executed);
                    }

                    await WriteBatchResponseAsync(executed, executedResponse, ref batchStarted, requestIndex, requestCount, context, sink, cancellationToken);
                    isStopped |= batchStarted && sink.StopRequested;
                    continue;
                }

                if (request is null)
                {
                    if (_logger.IsDebug) LogInvalidBatchItem(requestIndex, requestCount, context, decodeException);
                    await WriteBatchEntryAsync(CreateInvalidRequestEntry(startTime), ref batchStarted, sink, cancellationToken);
                    // The entry still counts against the response body: skipping this read would let the next
                    // valid element be dispatched in full after the sink already asked to stop.
                    isStopped |= sink.StopRequested;
                    hasNext = source.TryGetNext(out request, out decodeException);
                    if (hasNext && request is not null) batchRequestJsonLifetime.TrackUntilBatchEnd(request);
                    continue;
                }

                JsonRpcResult.Entry response;
                if (isStopped)
                {
                    response = CreateBatchResponseLimitEntry(request);
                }
                else if (context.BatchLimits is { } executionLimits && requestIndex > executionLimits.MaxExecutions)
                {
                    response = new(_jsonRpcService.GetErrorResponse(ErrorCodes.LimitExceeded,
                        $"A batch may execute at most {executionLimits.MaxExecutions} requests; submit remaining requests separately.",
                        in request.IdRef, request.Method), RpcReport.Error);
                }
                else
                {
                    if (_logger.IsDebug) DebugBatchRequest(request, context, requestIndex, requestCount);
                    response = await HandleSingleRequest(request, context, cancellationToken);
                }

                await WriteBatchResponseAsync(request, response, ref batchStarted, requestIndex, requestCount, context, sink, cancellationToken);
                isStopped |= batchStarted && sink.StopRequested;
                hasNext = source.TryGetNext(out request, out decodeException);
                if (hasNext && request is not null) batchRequestJsonLifetime.TrackUntilBatchEnd(request);
            }

            // JSON-RPC 2.0: an empty batch is itself an Invalid Request, answered with one error object rather
            // than an empty array. Detected by exhausting the source, so it costs no extra pass.
            if (requestIndex == 0)
            {
                await WriteInvalidRequestAsync(sink, startTime, cancellationToken);
                return;
            }

            if (_logger.IsTrace) _logger.Trace($"  {requestIndex} requests handled in {Stopwatch.GetElapsedTime(startTime).TotalMilliseconds:N0}ms");
            // JSON-RPC 2.0 section 6: a batch of notifications only is answered with nothing at all.
            if (batchStarted) await sink.EndBatchAsync(cancellationToken);
        }
        finally
        {
            // Started items still read their params, which the lifetime below disposes.
            if (window is not null) await window.DrainAsync(_logger);
            batchRequestJsonLifetime.Dispose();
        }
    }

    /// <summary>Whether a batch item may execute alongside its neighbours, as its method's strategy decides.</summary>
    private bool CanExecuteConcurrently(JsonRpcRequest request, int concurrency) =>
        request.Method is { } method
        && _batchConcurrency.TryGetValue(method, out IBatchConcurrencyStrategy? strategy)
        && strategy.CanExecuteConcurrently(request, concurrency);

    private Task<JsonRpcResult.Entry> ExecuteInBackground(JsonRpcRequest request, JsonRpcContext context, CancellationToken cancellationToken) =>
        Task.Run(() => HandleSingleRequest(request, context, cancellationToken).AsTask());

    private ValueTask WriteBatchResponseAsync(
        JsonRpcRequest request,
        JsonRpcResult.Entry response,
        ref bool batchStarted,
        int requestIndex,
        int requestCount,
        JsonRpcContext context,
        IJsonRpcResponseSink sink,
        CancellationToken cancellationToken)
    {
        if (_logger.IsTrace)
        {
            _logger.Trace($"  {requestIndex}/{requestCount} JSON RPC request - {request} handled after {response.Report.HandlingTimeMicroseconds}");
            _diagnostics.TraceResult(response);
        }

        if (IsNotification(request, context))
        {
            response.Dispose();
            return ValueTask.CompletedTask;
        }

        return WriteBatchEntryAsync(response, ref batchStarted, sink, cancellationToken);
    }

    /// <summary>Writes a batch item, first opening the batch response if no item has been written yet.</summary>
    /// <remarks>The batch is opened lazily so that a batch of notifications only writes nothing.</remarks>
    private ValueTask WriteBatchEntryAsync(JsonRpcResult.Entry entry, ref bool batchStarted, IJsonRpcResponseSink sink, CancellationToken cancellationToken)
    {
        if (batchStarted)
        {
            return WriteBatchEntryAsync(entry, sink, cancellationToken);
        }

        batchStarted = true;
        return BeginBatchAndWriteAsync(entry, sink, cancellationToken);
    }

    private async ValueTask BeginBatchAndWriteAsync(JsonRpcResult.Entry entry, IJsonRpcResponseSink sink, CancellationToken cancellationToken)
    {
        try
        {
            await sink.BeginBatchAsync(cancellationToken);
        }
        catch
        {
            entry.Dispose();
            throw;
        }

        await WriteBatchEntryAsync(entry, sink, cancellationToken);
    }

    /// <summary>Writes the response to a single request, or drops it when the request is a notification.</summary>
    private ValueTask WriteSingleResponseAsync(JsonRpcRequest request, JsonRpcResult.Entry response, JsonRpcContext context, IJsonRpcResponseSink sink, CancellationToken cancellationToken)
    {
        if (!IsNotification(request, context))
        {
            return WriteSingleEntryAsync(response, sink, cancellationToken);
        }

        response.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>Whether <paramref name="request"/> is a notification, which is executed but never answered.</summary>
    /// <remarks>
    /// JSON-RPC 2.0 section 4.1: a notification is a Request object without an <c>id</c> member, and the server must
    /// not reply to it, also inside a batch. An explicit <c>"id": null</c> is a request, and an object without a
    /// method is not a valid Request object, so it is still answered with an Invalid Request error (section 5).
    /// </remarks>
    private static bool IsNotification(JsonRpcRequest request, JsonRpcContext context) =>
        request.Id.IsMissing && (context.StrictEnvelope
            ? request.JsonRpc == "2.0" && request.Method is not null
            : !string.IsNullOrWhiteSpace(request.Method));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LogInvalidBatchItem(int requestIndex, int requestCount, JsonRpcContext context, Exception? exception) =>
        _logger.Debug(exception is null
            ? $"Invalid JSON-RPC batch item {requestIndex}/{requestCount}{DescribeRemoteAddress(context)}."
            : $"Invalid JSON-RPC batch item {requestIndex}/{requestCount}{DescribeRemoteAddress(context)}.{Environment.NewLine}{exception}");

    private ValueTask WriteInvalidRequestAsync(
        IJsonRpcResponseSink sink,
        long startTime,
        CancellationToken cancellationToken) =>
        WriteSingleEntryAsync(CreateInvalidRequestEntry(startTime), sink, cancellationToken);

    private JsonRpcResult.Entry CreateInvalidRequestEntry(long startTime)
    {
        Metrics.JsonRpcInvalidRequests++;
        JsonRpcErrorResponse invalidResponse = _jsonRpcService.GetErrorResponse(ErrorCodes.InvalidRequest, "Invalid request");

        if (_logger.IsTrace)
        {
            _diagnostics.TraceResult(invalidResponse);
            _logger.Trace($"  Failed request handled in {Stopwatch.GetElapsedTime(startTime).TotalMilliseconds:N0}ms");
        }

        return new(invalidResponse, new RpcReport("# parsing error #", (long)Stopwatch.GetElapsedTime(startTime).TotalMicroseconds, false));
    }

    private async ValueTask WriteShutdownResponseAsync(IJsonRpcResponseSink sink, CancellationToken cancellationToken)
    {
        JsonRpcErrorResponse response = _jsonRpcService.GetErrorResponse(ErrorCodes.ResourceUnavailable, "Shutting down");
        using JsonRpcResult.Entry entry = _diagnostics.RecordResponse(response, new RpcReport("Shutdown", 0, false));
        await sink.WriteSingleAsync(entry.Response, entry.Report, cancellationToken);
    }

    private async ValueTask WriteBatchSizeLimitErrorAsync(int requestCount, IJsonRpcResponseSink sink, CancellationToken cancellationToken)
    {
        if (_logger.IsWarn) _logger.Warn($"The batch size limit was exceeded. The requested batch size {requestCount}, and the current config setting is JsonRpc.{nameof(_jsonRpcConfig.MaxBatchSize)} = {_jsonRpcConfig.MaxBatchSize}.");
        JsonRpcErrorResponse errorResponse = _jsonRpcService.GetErrorResponse(ErrorCodes.LimitExceeded, "Batch size limit exceeded");
        await WriteSingleEntryAsync(new JsonRpcResult.Entry(errorResponse, RpcReport.Error), sink, cancellationToken);
    }

    private JsonRpcResult.Entry CreateBatchResponseLimitEntry(JsonRpcRequest jsonRpcRequest) =>
        new(
            _jsonRpcService.GetErrorResponse(
                errorCode: ErrorCodes.LimitExceeded,
                errorMessage: $"{nameof(IJsonRpcConfig.MaxBatchResponseBodySize)} of {_jsonRpcConfig.MaxBatchResponseBodySize / 1.KB}KB exceeded",
                id: in jsonRpcRequest.IdRef,
                methodName: jsonRpcRequest.Method),
            RpcReport.Error);

    private ValueTask WriteSingleEntryAsync(JsonRpcResult.Entry entry, IJsonRpcResponseSink sink, CancellationToken cancellationToken) =>
        WriteEntryAsync(entry, sink, isBatch: false, cancellationToken);

    private ValueTask WriteBatchEntryAsync(JsonRpcResult.Entry entry, IJsonRpcResponseSink sink, CancellationToken cancellationToken) =>
        WriteEntryAsync(entry, sink, isBatch: true, cancellationToken);

    private ValueTask WriteEntryAsync(
        JsonRpcResult.Entry entry,
        IJsonRpcResponseSink sink,
        bool isBatch,
        CancellationToken cancellationToken)
    {
        try
        {
            JsonRpcResult.Entry recorded = _diagnostics.RecordResponse(entry);
            ValueTask writeTask = isBatch
                ? sink.WriteBatchItemAsync(recorded.Response, recorded.Report, cancellationToken)
                : sink.WriteSingleAsync(recorded.Response, recorded.Report, cancellationToken);
            if (writeTask.IsCompletedSuccessfully)
            {
                writeTask.GetAwaiter().GetResult();
                entry.Dispose();
                return ValueTask.CompletedTask;
            }

            return AwaitAndDisposeAsync(writeTask, entry);
        }
        catch
        {
            entry.Dispose();
            throw;
        }
    }

    private static async ValueTask AwaitAndDisposeAsync(ValueTask writeTask, JsonRpcResult.Entry entry)
    {
        try
        {
            await writeTask;
        }
        finally
        {
            entry.Dispose();
        }
    }

    /// <remarks>
    /// -32700 is a request error like any other (#13156): bytes this node could not parse are the caller's fault,
    /// and one unauthenticated request must not put a line - let alone a stack trace - on the operator's console.
    /// The failure is kept, at Debug, by the same rule <see cref="IsDemotableRequestError"/> applies to the response
    /// path: a JWT-authenticated caller that cannot frame a JSON-RPC request is the operator's problem.
    /// </remarks>
    private JsonRpcResult.Entry GetParsingError(
        long startTime,
        JsonRpcContext context,
        string error,
        Exception? exception = null)
    {
        if (context.StrictEnvelope && exception is (InvalidOperationException or JsonException { InnerException: InvalidOperationException }))
            return CreateInvalidRequestEntry(startTime);
        Metrics.JsonRpcRequestDeserializationFailures++;

        if (_logger.IsDebug)
        {
            error = $"{error}{DescribeRemoteAddress(context)}";
        }

        // DebugError, not Debug, so the exception is still attached and a demoted line is still recognisable as
        // an error once the operator turns Debug on.
        if (context.IsAuthenticated)
        {
            if (_logger.IsError) _logger.Error(error, exception);
        }
        else
        {
            _logger.DebugError(error, exception);
        }

        JsonRpcErrorResponse response = _jsonRpcService.GetErrorResponse(ErrorCodes.ParseError, "parse error");
        _diagnostics.TraceResult(response);
        return _diagnostics.RecordResponse(response, new RpcReport("# parsing error #", (long)Stopwatch.GetElapsedTime(startTime).TotalMicroseconds, false));
    }

    /// <remarks><paramref name="cancellationToken"/> is the transport's abort signal; a request it abandons in the module queue throws instead of answering.</remarks>
    private ValueTask<JsonRpcResult.Entry> HandleSingleRequest(JsonRpcRequest request, JsonRpcContext context, CancellationToken cancellationToken)
    {
        Metrics.JsonRpcRequests++;
        long startTime = Stopwatch.GetTimestamp();

        ValueTask<JsonRpcResponse> responseTask = _jsonRpcService.SendRequestAsync(request, context, cancellationToken);
        return responseTask.IsCompletedSuccessfully
            ? ValueTask.FromResult(CreateSingleRequestEntry(request, responseTask.Result, context, startTime))
            : AwaitAndCreateEntryAsync(responseTask, request, context, startTime, cancellationToken);

        async ValueTask<JsonRpcResult.Entry> AwaitAndCreateEntryAsync(
            ValueTask<JsonRpcResponse> responseTask,
            JsonRpcRequest request,
            JsonRpcContext context,
            long startTime,
            CancellationToken cancellationToken)
        {
            JsonRpcResponse response;
            try
            {
                response = await responseTask;
            }
            catch (OperationCanceledException exception) when (IsTransportCancellation(exception, cancellationToken))
            {
                // Counted as requested but never answered, so it is neither a success nor an error.
                Metrics.IncrementJsonRpcAbandonedRequests();
                throw;
            }

            return CreateSingleRequestEntry(request, response, context, startTime);
        }
    }

    /// <summary>Whether <paramref name="exception"/> is the transport abandoning a queued request, the one cancellation <see cref="IJsonRpcService"/> lets escape.</summary>
    private static bool IsTransportCancellation(OperationCanceledException exception, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested && exception.CancellationToken == cancellationToken;

    private static string DescribeErrorResponse(JsonRpcRequest request, Error responseError) =>
        $"Error response handling JsonRpc Id:{request.Id} Method:{request.MethodForLogging} | Code: {responseError.Code} Message: {(SensitiveLogMasking.Enabled ? "[redacted]" : JsonRpcRequest.EncodeLogText(responseError.Message))}";

    /// <remarks>Debug lines only: the forwarded header is caller-controlled, so it must not reach default-level output.</remarks>
    private static string DescribeRemoteAddress(JsonRpcContext context) =>
        context.RemoteAddress is not { } remoteAddress ? string.Empty
        : SensitiveLogMasking.Enabled ? " from [redacted]"
        : context.ForwardedFor.Count > 0 ? $" from {remoteAddress} (X-Forwarded-For: {context.ForwardedFor})"
        : $" from {remoteAddress}";

    /// <summary>
    /// Whether this error response describes a fault in the request rather than a condition of the node, and so must
    /// not be able to dictate the operator's WARN volume (#13156). Demoted lines stay available at Debug.
    /// </summary>
    /// <remarks>
    /// Only unauthenticated callers are demoted. The rationale for #13156 is that a client fault costs one
    /// unauthenticated request, which does not hold for the JWT-authenticated Engine endpoint: there, -32601 is the
    /// canonical consensus-client/execution-client version-mismatch signal and -32602 means the CL sent a payload
    /// this node could not bind, both of which are the operator's problem and have to stay visible at default level.
    /// <para>
    /// Server-side codes (-32603, -32000, timeouts) keep WARN for every caller unless <see cref="Error.RequestError"/>
    /// marks the error as the request's fault (a rejected transaction), and <see cref="Error.OperatorActionable"/>
    /// overrides the code: -32601 also carries "namespace X is disabled for this URL", which is a statement about this
    /// node's configuration.
    /// </para>
    /// </remarks>
    private static bool IsDemotableRequestError(Error responseError, JsonRpcContext context) =>
        !context.IsAuthenticated
        && (ErrorCodes.IsRequestError(responseError.Code) || responseError.RequestError)
        && !responseError.OperatorActionable;

    private JsonRpcResult.Entry CreateSingleRequestEntry(JsonRpcRequest request, JsonRpcResponse response, JsonRpcContext context, long startTime)
    {
        bool isSuccess = !response.TryGetError(out Error? responseError);
        if (isSuccess)
        {
            if (_logger.IsTrace) _logger.Trace($"Responded to Id:{request.Id} Method:{request.MethodForLogging} in {Stopwatch.GetElapsedTime(startTime).TotalMilliseconds:N0}ms");
            if (response.Streaming is { } streaming)
            {
                streaming.ReportCompletion = true;
            }
            else Metrics.JsonRpcSuccesses++;
        }
        else
        {
            if (responseError?.SuppressWarning == false)
            {
                if (IsDemotableRequestError(responseError, context))
                {
                    if (_logger.IsDebug) _logger.Debug($"{DescribeErrorResponse(request, responseError)}{DescribeRemoteAddress(context)}");
                }
                else
                {
                    if (_logger.IsWarn) _logger.Warn(DescribeErrorResponse(request, responseError));
                }

                _diagnostics.TraceRequestError(request, response);
            }
            Metrics.JsonRpcErrors++;
        }

        string reportMethod = responseError is { Code: ErrorCodes.MethodNotFound, OperatorActionable: false }
            ? RpcReport.UnknownMethod
            : request.Method ?? RpcReport.UnknownMethod;
        JsonRpcResult.Entry result = new(
            response,
            new RpcReport(reportMethod, (long)Stopwatch.GetElapsedTime(startTime).TotalMicroseconds, isSuccess));

        _diagnostics.TraceResult(result);
        return result;
    }

    /// <summary>
    /// Tracks whether this read has already told the <see cref="PipeReader"/> what it took, so the one
    /// <c>finally</c> can default to "examined everything, consumed nothing" without risking a second call.
    /// </summary>
    /// <remarks>
    /// The buffer is passed per call rather than captured, because the incremental parser slices it and the
    /// post-parse report has to name the sliced remainder.
    /// </remarks>
    private struct PipeAdvance(PipeReader reader)
    {
        public bool Reported { get; private set; }

        /// <summary>The buffer was turned into responses in full; nothing is left to read again.</summary>
        public void Consumed(in ReadOnlySequence<byte> buffer)
        {
            reader.AdvanceTo(buffer.End);
            Reported = true;
        }

        /// <summary>Everything was examined but nothing consumed, so the next read waits for more data.</summary>
        public void Examined(in ReadOnlySequence<byte> buffer)
        {
            reader.AdvanceTo(buffer.Start, buffer.End);
            Reported = true;
        }
    }

    private sealed class PipeJsonProcessingState(JsonReaderState readerState) : IDisposable
    {
        private JsonDocument? _pendingSingleDocument;
        private long _pendingSingleDocumentStartTime;

        public JsonReaderState ReaderState = readerState;
        public bool FreshState = true;
        public bool ShouldExit;

        /// <summary>A document parsed out of a body the transport has not ended yet, held until it does.</summary>
        public bool HasPendingSingleDocument => _pendingSingleDocument is not null;

        public void SetPendingSingleDocument(JsonDocument document, long startTime)
        {
            _pendingSingleDocument = document;
            _pendingSingleDocumentStartTime = startTime;
        }

        /// <summary>Hands the held document and its start time over; the caller becomes responsible for disposing it.</summary>
        public JsonDocument TakePendingSingleDocument(out long startTime)
        {
            JsonDocument document = _pendingSingleDocument!;
            _pendingSingleDocument = null;
            startTime = _pendingSingleDocumentStartTime;
            return document;
        }

        public void Dispose() => _pendingSingleDocument?.Dispose();
    }

    /// <summary>The batch items executing in the background, in request order.</summary>
    /// <remarks>An item added to an empty window starts only once a second one joins it, so a run of one executes inline.</remarks>
    private sealed class BatchExecutionWindow(int capacity, JsonRpcProcessor processor, JsonRpcContext context, CancellationToken cancellationToken)
    {
        private readonly JsonRpcRequest[] _requests = new JsonRpcRequest[capacity];
        private readonly Task<JsonRpcResult.Entry>?[] _executions = new Task<JsonRpcResult.Entry>?[capacity];
        private int _head;

        public int Count { get; private set; }

        public bool IsFull => Count == _requests.Length;

        public void Add(JsonRpcRequest request)
        {
            if (Count == 1) _executions[_head] ??= processor.ExecuteInBackground(_requests[_head], context, cancellationToken);
            int index = (_head + Count) % _requests.Length;
            _requests[index] = request;
            _executions[index] = Count == 0 ? null : processor.ExecuteInBackground(request, context, cancellationToken);
            Count++;
        }

        public Task<JsonRpcResult.Entry>? Take(out JsonRpcRequest request)
        {
            request = _requests[_head];
            Task<JsonRpcResult.Entry>? execution = _executions[_head];
            _requests[_head] = null!;
            _executions[_head] = null;
            _head = (_head + 1) % _requests.Length;
            Count--;
            return execution;
        }

        /// <summary>Waits for the executions nobody will write and releases their responses.</summary>
        public async ValueTask DrainAsync(ILogger logger)
        {
            while (Count > 0)
            {
                try
                {
                    Task<JsonRpcResult.Entry>? execution = Take(out _);
                    if (execution is not null) (await execution).Dispose();
                }
                catch (OperationCanceledException exception) when (IsTransportCancellation(exception, cancellationToken))
                {
                    // Abandoned in the module queue along with its batch: cancelled, not failed.
                }
                catch (Exception exception)
                {
                    if (logger.IsDebug) logger.Debug($"Batch item failed after its batch was abandoned.{Environment.NewLine}{exception}");
                }
            }
        }
    }

    private sealed class BatchRequestJsonLifetime : IDisposable
    {
        private List<JsonRpcRequest>? _requestsWithRawParams;

        public void TrackUntilBatchEnd(JsonRpcRequest request)
        {
            if (!request.ParamsUtf8.IsEmpty)
            {
                _requestsWithRawParams ??= [];
                _requestsWithRawParams.Add(request);
            }
        }

        public void Dispose()
        {
            if (_requestsWithRawParams is not null)
            {
                foreach (JsonRpcRequest request in _requestsWithRawParams)
                {
                    request.DisposeParsedParamsDocument();
                }
            }
        }
    }
}
