// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Evm;

namespace Nethermind.Blockchain.Tracing.GethStyle;

public record GethTraceOptions
{
    [Obsolete("Use EnableMemory instead.")]
    public bool DisableMemory { get => !EnableMemory; set => EnableMemory = !value; }

    public bool DisableStorage { get; init; }

    public bool EnableMemory { get; set; }

    public bool EnableReturnData { get; init; }

    internal bool IsTraceCall { get; init; }

    internal bool IsSimulation { get; init; }

    internal bool CaptureJavaScriptErrors { get; init; }

    /// <summary>Collects only completed transactions; chain replay retains cleanup ownership after failures.</summary>
    internal bool CollectCompletedTransactions { get; init; }

    internal bool EnforceExecutionDeadline { get; init; }

    internal bool RefuseInlineTracer { get; init; }

    internal bool DeferTimeoutValidation { get; init; }

    internal TimeProvider? DeadlineClock { get; init; }

    internal GethTraceDeadlineScope? DeadlineScope { get; init; }

    internal CancellationToken ExecutionCancellationToken { get; init; }

    internal TraceDataBudget? NativeTraceDataBudget { get; init; }

    public bool DisableStack { get; init; }

    /// <summary>
    /// Byte budget for opcode logs. Buffered traces use a conservative estimate; streamed traces count emitted bytes.
    /// Zero is unlimited; a negative value suppresses all logs.
    /// The entry that exceeds the budget is included. Execution and named tracers are unaffected.
    /// </summary>
    /// <remarks>Buffered traces can stop earlier than Geth or streamed traces, especially for repeated storage accesses
    /// and small stack values. Storage updates are counted without tracking distinct slots for the estimate.
    /// JSON Lines file budgets count emitted records including their terminating line feeds and suppress
    /// the final summary once the budget has been exceeded.
    /// The traceBlock, ByNumber, ByHash, traceTransaction and traceCall RPC entry points normalize their step-count limits separately from this byte budget.</remarks>
    [JsonConverter(typeof(LimitConverter))]
    public long Limit { get; init; }

    internal TraceDataBudget? JavaScriptResultBudget { get; init; }

    /// <summary>Zero uses the full heap budget. A mux sets the number of runtimes sharing it across the tree.</summary>
    internal int JavaScriptRuntimeCount { get; init; }

    internal int JavaScriptMaxCollectionLength { get; init; } = Custom.JavaScript.Engine.DefaultMaxCollectionLength;

    internal int JavaScriptMaxJsonParseLength { get; init; } = Custom.JavaScript.Engine.DefaultMaxJsonParseLength;

    internal long OpcodeStepLimit { get; init; }

    internal Custom.JavaScript.TracerRuntime.Batch? JavaScriptBatch { get; init; }

    internal ParsedTraceDuration ParsedTimeout { get; init; }

    [JsonConverter(typeof(CustomTimeDurationConverter))]
    public TimeSpan? Timeout
    {
        get => ParsedTimeout.Value;
        init => ParsedTimeout = new(value);
    }

    internal TimeSpan? ResolveTimeout() => ParsedTimeout.Error is null || DeferTimeoutValidation
        ? ParsedTimeout.Value
        : throw new TraceDurationFormatException(ParsedTimeout.Error);

    public string? Tracer { get; init; }

    public Hash256? TxHash { get; init; }

    /// <summary>For traceCall, selects state before this transaction in the requested block.</summary>
    [JsonConverter(typeof(TransactionIndexConverter))]
    public ulong? TxIndex { get; init; }

    [JsonConverter(typeof(TracerConfigConverter))]
    public JsonElement? TracerConfig { get; init; }

    public Dictionary<Address, AccountOverride>? StateOverrides { get; init; }

    public BlockOverride? BlockOverrides { get; set; }

    [JsonIgnore]
    public bool NoBaseFee { get; init; }

    /// <summary>
    /// Where the callTracer's <c>withLog</c> indexes start and how they carry across transactions.
    /// </summary>
    /// <remarks>
    /// Set by the tracing entry points, never by the caller: one instance shared across a sequential block replay,
    /// an independent receipt-seeded instance per transaction otherwise, and <c>null</c>, numbering from zero,
    /// for a synthetic call.
    /// </remarks>
    [JsonIgnore]
    public BlockLogIndex? LogIndex { get; init; }

    /// <summary>
    /// When set, overrides <c>JsonRpc.EnableTracingStreamMode</c> for this single call.
    /// </summary>
    public bool? StreamMode { get; init; }

    public static GethTraceOptions Default => new();

    /// <summary>Reads a transaction index as an unsigned hexadecimal JSON quantity.</summary>
    public sealed class TransactionIndexConverter : JsonConverter<ulong>
    {
        /// <inheritdoc/>
        public override ulong Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String) ThrowInvalidToken();
            if (!reader.HasValueSequence && !reader.ValueIsEscaped) return ParseQuantity(reader.ValueSpan);
            const int maxQuantityLength = 18;
            const int maxEscapedLength = maxQuantityLength * 6;
            long length = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
            if (length > maxEscapedLength) ThrowInvalidQuantity();
            Span<byte> buffer = stackalloc byte[maxEscapedLength];
            return ParseQuantity(buffer[..reader.CopyString(buffer)]);
        }

        private static ulong ParseQuantity(ReadOnlySpan<byte> value)
        {
            const int maxQuantityLength = 18;
            if (value.Length is < 3 or > maxQuantityLength || value[0] != '0' || (value[1] != 'x' && value[1] != 'X')
                || (value.Length > 3 && value[2] == '0'))
                ThrowInvalidQuantity();
            if (!ulong.TryParse(value[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong index))
                ThrowInvalidQuantity();
            return index;
        }

        [DoesNotReturn]
        private static void ThrowInvalidToken() => throw new TransactionIndexFormatException("Transaction index must be a hex quantity string.");

        [DoesNotReturn]
        private static void ThrowInvalidQuantity() => throw new TransactionIndexFormatException("Invalid transaction index hex quantity.");

        private sealed class TransactionIndexFormatException(string message) : JsonException(message), IExceptionWithSafePublicMessage;

        /// <inheritdoc/>
        public override void Write(Utf8JsonWriter writer, ulong value, JsonSerializerOptions options) => Nethermind.Serialization.Json.HexWriter.WriteUlongHexStringValue(writer, value);
    }

    /// <summary>Reads a tracer config as raw JSON, keeping an explicit <c>null</c> as a <see cref="JsonValueKind.Null"/> element.</summary>
    /// <remarks>Geth passes the raw <c>tracerConfig</c> to a JavaScript tracer's <c>setup</c>, so an explicit <c>null</c> differs from an absent config.</remarks>
    public sealed class TracerConfigConverter : JsonConverter<JsonElement?>
    {
        /// <inheritdoc/>
        public override bool HandleNull => true;

        /// <inheritdoc/>
        public override JsonElement? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            JsonElement.ParseValue(ref reader);

        /// <inheritdoc/>
        public override void Write(Utf8JsonWriter writer, JsonElement? value, JsonSerializerOptions options)
        {
            if (value is { } config) config.WriteTo(writer);
            else writer.WriteNullValue();
        }
    }

    /// <summary>
    /// Reads a signed JSON integer or null for the opcode logger byte limit.
    /// </summary>
    public sealed class LimitConverter : JsonConverter<long>
    {
        /// <inheritdoc/>
        public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                JsonTokenType.Null => 0,
                JsonTokenType.Number when reader.TryGetInt64(out long limit) => limit,
                _ => throw new JsonException("Trace limit must be a 64-bit integer.")
            };

        /// <inheritdoc/>
        public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value);
    }
}
