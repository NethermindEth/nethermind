// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IO;
using Nethermind.Core;
using Nethermind.Core.Resettables;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc;

/// <summary>Writes server-side JSON-RPC response objects to transport-owned buffers.</summary>
public static class JsonRpcResponseWriter
{
    private static readonly byte[] BatchStart = [(byte)'['];
    private static readonly byte[] BatchSeparator = [(byte)','];
    private static readonly byte[] BatchEnd = [(byte)']'];
    private static ReadOnlySpan<byte> SuccessEnvelopeStart => "{\"jsonrpc\":\"2.0\",\"result\":"u8;
    private static ReadOnlySpan<byte> StreamStatusSeparator => ",\"_streamStatus\":\""u8;
    private static ReadOnlySpan<byte> IdSeparator => ",\"id\":"u8;
    private static ReadOnlySpan<byte> EnvelopeEnd => "}"u8;
    private static ReadOnlySpan<byte> Quote => "\""u8;
    private static readonly JsonWriterOptions _streamableIdWriterOptions = new()
    {
        SkipValidation = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly ArrayBufferWriter<byte> DetachedOutput = new(1);

    [ThreadStatic] private static Utf8JsonWriter? _cachedWriter;
    [ThreadStatic] private static JsonSerializerOptions? _cachedWriterOptions;
    [ThreadStatic] private static ArrayBufferWriter<byte>? _payloadBuffer;
    private const int MaxCachedPayloadBufferSize = 16 * 1024;

    /// <summary>Writes <paramref name="response"/> as a JSON-RPC response envelope.</summary>
    /// <remarks>A lazily enumerated result runs here, as the request that produced it (<see cref="ExternalRequest"/>).</remarks>
    public static void Write(IBufferWriter<byte> writer, JsonRpcResponse response, JsonSerializerOptions options)
    {
        using ExternalRequest.Scope request = ExternalRequest.Enter(response.RequestId);
        if (!options.WriteIndented && response is IJsonRpcRawResponse rawResponse)
        {
            rawResponse.WriteRaw(writer);
            return;
        }

        Utf8JsonWriter jsonWriter = RentWriter(writer, options);
        try
        {
            response.WriteTo(jsonWriter, options);
            jsonWriter.Flush();
        }
        catch
        {
            jsonWriter.Dispose();
            throw;
        }

        ReturnWriter(jsonWriter, options);
    }

    private static void ReturnWriter(Utf8JsonWriter writer, JsonSerializerOptions options)
    {
        // Detach so the cached writer does not keep the transport buffer alive.
        writer.Reset(DetachedOutput);
        _cachedWriter = writer;
        _cachedWriterOptions = options;
    }

    private static Utf8JsonWriter RentWriter(IBufferWriter<byte> output, JsonSerializerOptions options)
    {
        Utf8JsonWriter? cached = _cachedWriter;
        if (cached is null || !ReferenceEquals(_cachedWriterOptions, options))
        {
            return new Utf8JsonWriter(output, CreateWriterOptions(options));
        }

        _cachedWriter = null;
        cached.Reset(output);
        return cached;
    }

    /// <summary>Writes <paramref name="response"/>, using the streamable result path when required.</summary>
    public static ValueTask WriteAsync(PipeWriter writer, JsonRpcResponse response, JsonSerializerOptions options, CancellationToken cancellationToken)
        => WriteAsync(writer, response, options, isBatch: false, cancellationToken);

    /// <summary>Writes <paramref name="response"/>, using the streamable result path when required.</summary>
    /// <remarks>
    /// Only a deferred execution result, streamable or lazily enumerated, is staged for recovery; any other result is written directly into
    /// <paramref name="writer"/>. A replaced failure is reported through <see cref="JsonRpcResponseWriteOutcome.Of"/>.
    /// A streamed result runs as the request that produced it (<see cref="ExternalRequest"/>) until its first await; the
    /// streaming tracers flush with <c>SafeWait</c> rather than an await, so their whole trace runs as the request.
    /// </remarks>
    public static ValueTask WriteAsync(PipeWriter writer, JsonRpcResponse response, JsonSerializerOptions options, bool isBatch, CancellationToken cancellationToken)
    {
        using ExternalRequest.Scope request = ExternalRequest.Enter(response.RequestId);
        if (!response.TryGetStreamableResult(out IStreamableResult? streamable))
        {
            if (response.Streaming is { } deferred)
            {
                return WriteDeferredAsync(writer, response, deferred, streamable: null, options, isBatch, cancellationToken);
            }

            Write(writer, response, options);
            return ValueTask.CompletedTask;
        }

        if (response.StreamedResultObservation is { } observation)
        {
            return WriteObservedAsync(writer, response, observation, streamable, options, isBatch, cancellationToken);
        }

        if (response.Streaming is { } streaming)
        {
            return WriteDeferredAsync(writer, response, streaming, streamable, options, isBatch, cancellationToken);
        }

        return cancellationToken.IsCancellationRequested
            ? CancelledAsync(cancellationToken)
            : WriteStreamableAsync(writer, response, streamable, isBatch, cancellationToken);
    }

    /// <summary>Writes a streamed result as <see cref="WriteAsync(PipeWriter, JsonRpcResponse, JsonSerializerOptions, bool, CancellationToken)"/> does, reporting it to its observer.</summary>
    private static async ValueTask WriteObservedAsync(
        PipeWriter writer,
        JsonRpcResponse response,
        StreamedResultObservation observation,
        IStreamableResult streamable,
        JsonSerializerOptions options,
        bool isBatch,
        CancellationToken cancellationToken)
    {
        bool written = false;
        try
        {
            if (response.Streaming is { } streaming)
            {
                await WriteDeferredAsync(writer, response, streaming, streamable, options, isBatch, cancellationToken);
                written = streaming.Replacement is null;
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WriteStreamableAsync(writer, response, streamable, isBatch, cancellationToken);
                written = true;
            }
        }
        finally
        {
            observation.Complete(written);
        }
    }

    /// <summary>Completes as cancelled with the <see cref="OperationCanceledException"/> itself, as an async method does.</summary>
    private static async ValueTask CancelledAsync(CancellationToken cancellationToken) =>
        await ValueTask.FromException(new OperationCanceledException(cancellationToken));

    private static async ValueTask WriteDeferredAsync(
        PipeWriter writer,
        JsonRpcResponse response,
        JsonRpcService.StreamingContext streaming,
        IStreamableResult? streamable,
        JsonSerializerOptions options,
        bool isBatch,
        CancellationToken cancellationToken)
    {
        bool? success = null;
        try
        {
            if (writer is RewindableStreamPipeWriter buffered)
                streaming.Replacement = await WriteRewindableStreamableAsync(buffered, response, streamable, options, isBatch, cancellationToken);
            else if (streamable is not null)
                streaming.Replacement = await WriteStreamableWithErrorHandlingAsync(writer, response, streamable, options, isBatch, cancellationToken);
            else
                streaming.Replacement = await WriteEnumeratedAsync(writer, response, options, isBatch, cancellationToken);
            success = streaming.Replacement?.Success ?? true;
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            success = false;
            throw;
        }
        finally
        {
            streaming.Complete(success);
        }
    }

    /// <summary>Writes the opening token for a JSON-RPC batch response.</summary>
    public static void WriteBatchStart(IBufferWriter<byte> writer) => writer.Write(BatchStart);

    /// <summary>Writes the separator token between JSON-RPC batch response items.</summary>
    public static void WriteBatchSeparator(IBufferWriter<byte> writer) => writer.Write(BatchSeparator);

    /// <summary>Writes the closing token for a JSON-RPC batch response.</summary>
    public static void WriteBatchEnd(IBufferWriter<byte> writer) => writer.Write(BatchEnd);

    /// <summary>Writes the opening token for a JSON-RPC batch response.</summary>
    public static ValueTask WriteBatchStartAsync(Stream stream, CancellationToken cancellationToken) =>
        stream.WriteAsync(BatchStart, cancellationToken);

    /// <summary>Writes the separator token between JSON-RPC batch response items.</summary>
    public static ValueTask WriteBatchSeparatorAsync(Stream stream, CancellationToken cancellationToken) =>
        stream.WriteAsync(BatchSeparator, cancellationToken);

    /// <summary>Writes the closing token for a JSON-RPC batch response.</summary>
    public static ValueTask WriteBatchEndAsync(Stream stream, CancellationToken cancellationToken) =>
        stream.WriteAsync(BatchEnd, cancellationToken);

    /// <summary>Returns whether <paramref name="response"/> should map to HTTP 503 on HTTP transports.</summary>
    public static bool IsResourceUnavailableError(JsonRpcResponse? response) =>
        response?.IsResourceUnavailableError == true;

    /// <returns>The outcome of the error that replaced a failure, or <see langword="null"/> after success.</returns>
    private static async ValueTask<JsonRpcResponseWriteOutcome?> WriteStreamableWithErrorHandlingAsync(
        PipeWriter writer,
        JsonRpcResponse response,
        IStreamableResult streamable,
        JsonSerializerOptions options,
        bool isBatch,
        CancellationToken cancellationToken)
    {
        StagingPipeWriter staged = new(writer);
        try
        {
            await WriteStreamableAsync(staged, response, streamable, isBatch, cancellationToken);
        }
        // Nothing reaches the transport before commitment, so an uncommitted failure is never a transport failure.
        catch (Exception ex) when (!staged.IsCommitted)
        {
            staged.Discard();
            if (cancellationToken.IsCancellationRequested) throw;
            return WriteReplacementError(writer, response, ex, options);
        }
        staged.Commit();
        return null;
    }

    /// <summary>Writes into a writer that buffers the whole response, replacing the current response on failure.</summary>
    /// <remarks>
    /// A failure rewinds the writer to where the current response began, keeping preceding batch items, so the
    /// response is not staged a second time.
    /// </remarks>
    /// <param name="streamable">The streamable result, or <see langword="null"/> for one that runs while it is serialized.</param>
    /// <returns>The outcome of the error that replaced a failure, or <see langword="null"/> after success.</returns>
    private static async ValueTask<JsonRpcResponseWriteOutcome?> WriteRewindableStreamableAsync(
        RewindableStreamPipeWriter writer,
        JsonRpcResponse response,
        IStreamableResult? streamable,
        JsonSerializerOptions options,
        bool isBatch,
        CancellationToken cancellationToken)
    {
        long checkpoint = writer.WrittenCount;
        try
        {
            if (streamable is not null) await WriteStreamableAsync(writer, response, streamable, isBatch, cancellationToken);
            else Write(writer, response, options);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            writer.Rewind(checkpoint);
            return WriteReplacementError(writer, response, ex, options);
        }
        return null;
    }

    /// <summary>Writes a result that runs while it is serialized, replacing the whole response if it fails at any point.</summary>
    /// <remarks>Serialization never flushes, so the result is in memory in any case and staging all of it loses no streaming.</remarks>
    /// <returns>The outcome of the error that replaced a failure, or <see langword="null"/> after success.</returns>
    private static async ValueTask<JsonRpcResponseWriteOutcome?> WriteEnumeratedAsync(
        PipeWriter writer,
        JsonRpcResponse response,
        JsonSerializerOptions options,
        bool isBatch,
        CancellationToken cancellationToken)
    {
        using RecyclableMemoryStream stream = RecyclableStream.GetStream("rpc-enumerated-result");
        JsonRpcResponseWriteOutcome? replacement = await WriteRewindableStreamableAsync(
            new RewindableStreamPipeWriter(stream), response, streamable: null, options, isBatch, cancellationToken);
        foreach (ReadOnlyMemory<byte> segment in stream.GetReadOnlySequence())
        {
            writer.Write(segment.Span);
        }
        return replacement;
    }

    private static JsonRpcResponseWriteOutcome WriteReplacementError(PipeWriter writer, JsonRpcResponse response, Exception exception, JsonSerializerOptions options)
    {
        using JsonRpcErrorResponse error = response.Streaming!.MapException(exception);
        Write(writer, error, options);
        return JsonRpcResponseWriteOutcome.Of(error);
    }

    private static async ValueTask WriteStreamableAsync(
        PipeWriter writer,
        JsonRpcResponse response,
        IStreamableResult streamable,
        bool isBatch,
        CancellationToken cancellationToken)
    {
        writer.Write(SuccessEnvelopeStart);
        StreamedResultObservation? observation = response.StreamedResultObservation;
        PipeWriter resultWriter = observation?.Wrap(writer) ?? writer;
        StreamableResultStatus? status = null;
        if (streamable is IBatchAwareStreamableResultWithStatus batchAwareStatusStreamable)
        {
            status = await batchAwareStatusStreamable.WriteToWithStatusAsync(resultWriter, isBatch, cancellationToken);
        }
        else if (streamable is IStreamableResultWithStatus statusStreamable)
        {
            status = await statusStreamable.WriteToWithStatusAsync(resultWriter, cancellationToken);
        }
        else if (streamable is IBatchAwareStreamableResult batchAwareStreamable)
        {
            await batchAwareStreamable.WriteToAsync(resultWriter, isBatch, cancellationToken);
        }
        else
        {
            await streamable.WriteToAsync(resultWriter, cancellationToken);
        }
        observation?.ResultWritten(status);
        if (status is not null)
        {
            writer.Write(StreamStatusSeparator);
            writer.Write(GetStreamStatusBytes(status.GetValueOrDefault()));
            writer.Write(Quote);
        }
        writer.Write(IdSeparator);
        WriteIdRaw(writer, in response.IdRef);
        writer.Write(EnvelopeEnd);
    }

    private static ReadOnlySpan<byte> GetStreamStatusBytes(StreamableResultStatus status) =>
        status switch
        {
            StreamableResultStatus.Complete => "complete"u8,
            StreamableResultStatus.Timeout => "timeout"u8,
            StreamableResultStatus.Truncated => "truncated"u8,
            StreamableResultStatus.Cancelled => "cancelled"u8,
            StreamableResultStatus.Failed => "failed"u8,
            _ => "failed"u8
        };

    internal static void WriteEnvelopeStart(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("jsonrpc"u8, "2.0"u8);
    }

    internal static void WriteEnvelopeEnd(Utf8JsonWriter writer, in JsonRpcId id)
    {
        writer.WritePropertyName("id"u8);
        id.WriteTo(writer);
        writer.WriteEndObject();
    }

    internal static void WriteRawSuccess(IBufferWriter<byte> writer, ReadOnlySpan<byte> rawResult, in JsonRpcId id)
    {
        writer.Write(SuccessEnvelopeStart);
        writer.Write(rawResult);
        writer.Write(IdSeparator);
        WriteIdRaw(writer, in id);
        writer.Write(EnvelopeEnd);
    }

    internal static int GetCompactSuccessEnvelopeLength(in JsonRpcId id) =>
        SuccessEnvelopeStart.Length + IdSeparator.Length + id.GetEncodedLength() + EnvelopeEnd.Length;

    /// <summary>
    /// Resolves the contract to serialize <paramref name="value"/> with, or null when the declared
    /// <typeparamref name="TValue"/> contract already describes it.
    /// </summary>
    /// <remarks>
    /// Serializing a derived payload at its declared type silently omits the properties the derived type
    /// adds — the engine-specific seal fields consensus plugins put on <c>BlockForRpc</c>, for instance —
    /// because the payload types carry no <c>JsonDerivedType</c> attributes.
    /// </remarks>
    internal static JsonTypeInfo? GetRuntimePayloadTypeInfo<TValue>(JsonSerializerOptions options, TValue value)
    {
        if (!RpcPayloadTypeShape<TValue>.CanHaveDerivedRuntimeType)
        {
            return null;
        }

        Type runtimeType = value!.GetType();
        return runtimeType == typeof(TValue) ? null : RpcPayloadTypeInfo.Get(options, runtimeType);
    }

    /// <summary>Writes a response payload the way every response writes its result.</summary>
    internal static void WritePayload<T>(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        if (TryWriteSimpleValue(writer, value))
        {
            return;
        }

        JsonTypeInfo? runtimeTypeInfo = GetRuntimePayloadTypeInfo(options, value);
        if (runtimeTypeInfo is not null)
        {
            JsonSerializer.Serialize(writer, (object)value!, runtimeTypeInfo);
        }
        else
        {
            JsonSerializer.Serialize(writer, value, RpcPayloadTypeInfo<T>.Get(options));
        }
    }

    /// <summary>Serializes a payload once, byte for byte as <see cref="WritePayload{T}"/> writes it in a response.</summary>
    /// <remarks>
    /// Writes through the thread's cached writer and buffer, so only the returned array is allocated; a buffer grown
    /// beyond <see cref="MaxCachedPayloadBufferSize"/> by a large payload is not kept.
    /// </remarks>
    internal static byte[] SerializePayload<T>(T value, JsonSerializerOptions options)
    {
        ArrayBufferWriter<byte> buffer = _payloadBuffer ?? new(MaxCachedPayloadBufferSize);
        _payloadBuffer = null;
        buffer.ResetWrittenCount();

        Utf8JsonWriter writer = RentWriter(buffer, options);
        try
        {
            WritePayload(writer, value, options);
            writer.Flush();
        }
        catch
        {
            writer.Dispose();
            throw;
        }

        ReturnWriter(writer, options);

        byte[] payload = buffer.WrittenSpan.ToArray();
        if (buffer.Capacity <= MaxCachedPayloadBufferSize) _payloadBuffer = buffer;
        return payload;
    }

    internal static bool TryWriteSimpleValue<T>(Utf8JsonWriter writer, T value)
    {
        if (typeof(T) == typeof(string))
        {
            writer.WriteStringValue(Unsafe.As<T, string>(ref value));
            return true;
        }

        if (typeof(T) == typeof(bool))
        {
            writer.WriteBooleanValue(Unsafe.As<T, bool>(ref value));
            return true;
        }

        if (typeof(T) == typeof(int))
        {
            writer.WriteNumberValue(Unsafe.As<T, int>(ref value));
            return true;
        }

        return false;
    }

    internal static bool TryWriteSimpleObject(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case string stringValue:
                writer.WriteStringValue(stringValue);
                return true;
            case bool boolValue:
                writer.WriteBooleanValue(boolValue);
                return true;
            case int intValue:
                writer.WriteNumberValue(intValue);
                return true;
            default:
                return false;
        }
    }

    internal static void WriteErrorObject(Utf8JsonWriter writer, Error error, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("code"u8, error.Code);
        writer.WriteString("message"u8, error.Message);

        object? data = error.Data;
        if (data is not null)
        {
            writer.WritePropertyName("data"u8);
            JsonSerializer.Serialize(writer, data, RpcPayloadTypeInfo.Get(options, data.GetType()));
        }

        writer.WriteEndObject();
    }

    private static void WriteIdRaw(IBufferWriter<byte> writer, in JsonRpcId id)
    {
        if (id.TryGetInt64(out long longId))
        {
            Span<byte> buffer = writer.GetSpan(20);
            longId.TryFormat(buffer, out int written);
            writer.Advance(written);
            return;
        }

        if (id.TryGetDecimal(out decimal decimalId))
        {
            Span<byte> buffer = writer.GetSpan(32);
            decimalId.TryFormat(buffer, out int written);
            writer.Advance(written);
            return;
        }

        WriteOther(writer, in id);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void WriteOther(IBufferWriter<byte> writer, in JsonRpcId id)
        {
            using Utf8JsonWriter jsonWriter = new(writer, _streamableIdWriterOptions);
            id.WriteTo(jsonWriter);
        }
    }

    private static JsonWriterOptions CreateWriterOptions(JsonSerializerOptions options) => new()
    {
        SkipValidation = true,
        Indented = options.WriteIndented,
        Encoder = options.Encoder,
        MaxDepth = options.MaxDepth
    };
}

internal interface IJsonRpcRawResponse
{
    void WriteRaw(IBufferWriter<byte> writer);
}

internal readonly record struct JsonRpcResponseWriteOutcome(bool Success, bool IsResourceUnavailable)
{
    /// <summary>Returns the outcome of a written response, including an error that replaced a failed deferred result.</summary>
    internal static JsonRpcResponseWriteOutcome Of(JsonRpcResponse response) =>
        response.Streaming?.Replacement ?? new(!response.TryGetError(out Error? error) || error is null, response.IsResourceUnavailableError);

    internal RpcReport ApplyTo(RpcReport report) => report with { Success = Success };
}

/// <summary>Stages the beginning of a response until deferred execution succeeds or exceeds the staging limit.</summary>
/// <remarks>
/// Flushes below the limit remain local, so their results never report a completed or cancelled reader. Once
/// committed, bytes may have reached the transport and the caller must abort on failure.
/// </remarks>
internal sealed class StagingPipeWriter : CountingWriter
{
    private const int Limit = StreamableResultWriter.FlushThresholdBytes;
    private readonly PipeWriter _writer;
    private byte[]? _buffer = ArrayPool<byte>.Shared.Rent(Limit);
    private int _buffered;

    internal StagingPipeWriter(PipeWriter writer)
    {
        _writer = writer;
        WrittenCount = (writer as CountingWriter)?.WrittenCount ?? 0;
    }

    internal bool IsCommitted => _buffer is null;
    public override bool CanGetUnflushedBytes => _writer.CanGetUnflushedBytes;
    public override long UnflushedBytes => _writer.UnflushedBytes + _buffered;

    internal void Commit()
    {
        if (_buffer is not { } buffer) return;
        _buffer = null;
        int buffered = _buffered;
        _buffered = 0;
        _writer.Write(buffer.AsSpan(0, buffered));
        ArrayPool<byte>.Shared.Return(buffer);
    }

    internal void Discard()
    {
        byte[]? buffer = _buffer;
        _buffer = null;
        _buffered = 0;
        if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
    }

    public override Memory<byte> GetMemory(int sizeHint = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        if (_buffer is { } buffer)
        {
            int remaining = Limit - _buffered;
            if (Math.Max(sizeHint, 1) <= remaining)
                return buffer.AsMemory(_buffered, remaining);
            Commit();
        }
        return _writer.GetMemory(sizeHint);
    }

    public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public override void Advance(int bytes)
    {
        if (_buffer is not null)
        {
            if ((uint)bytes > (uint)(Limit - _buffered)) throw new ArgumentOutOfRangeException(nameof(bytes));
            _buffered += bytes;
        }
        else _writer.Advance(bytes);
        WrittenCount += bytes;
    }

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return IsCommitted ? _writer.FlushAsync(cancellationToken) : new(new FlushResult(false, false));
    }

    public override void CancelPendingFlush() => _writer.CancelPendingFlush();

    public override void Complete(Exception? exception = null)
    {
        Commit();
        _writer.Complete(exception);
    }
}
