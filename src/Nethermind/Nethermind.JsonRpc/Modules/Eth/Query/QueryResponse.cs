// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Facade.Filters;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Modules.Eth.Query;

/// <summary>A block reference of a query response.</summary>
public sealed record QueryBlockRef(ulong Number, Hash256 Hash, Hash256 ParentHash);

/// <summary>One page of a block-aligned history query.</summary>
/// <param name="Data">The selected fields of the primary objects and of the joined relations, keyed by object type.</param>
/// <param name="FromBlock">The resolved start of the range.</param>
/// <param name="ToBlock">The resolved end of the range.</param>
/// <param name="CursorBlock">The last block of the page; every match up to and including it is in <paramref name="Data"/>.</param>
public sealed record QueryResponse(Dictionary<string, List<QueryValue>> Data, QueryBlockRef FromBlock, QueryBlockRef ToBlock, QueryBlockRef CursorBlock) : IDisposable
{
    /// <summary>Buffers the objects reference, released once the response is written.</summary>
    [JsonIgnore]
    public IReadOnlyList<IDisposable> Owned { get; init; } = [];

    public void Dispose()
    {
        foreach (IDisposable resource in Owned) resource.Dispose();
    }
}

/// <summary>One object of a query response: the client's RPC objects, merged in order, with only the members in <paramref name="Names"/>, each once.</summary>
/// <remarks>Without names the single object is written whole, with its own converter.</remarks>
[JsonConverter(typeof(QueryValueConverter))]
public sealed record QueryValue(object[] Parts, HashSet<string>? Names);

/// <summary>A log that the log finder already serialized, written as is.</summary>
public sealed record SerializedLog(SerializedLogs Logs, int Index, ulong? LogIndexOverride = null)
{
    public ReadOnlySpan<byte> Json => Logs[Index];
}

/// <summary>One call frame of <c>eth_queryTraces</c> and <c>eth_queryTransfers</c>.</summary>
public sealed class QueryFrame
{
    public required string Type { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required string? From { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required string? To { get; init; }

    public required string Value { get; init; }
    public required string Gas { get; init; }
    public required string GasUsed { get; init; }
    public required string Input { get; init; }
    public required string Output { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required string? Error { get; init; }

    public bool Reverted { get; set; }
    public required string BlockHash { get; init; }
    public required string BlockNumber { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? TransactionHash { get; set; }

    public string TransactionIndex { get; set; } = "0x0";
    public required int[] TraceAddress { get; init; }

    [JsonIgnore]
    public int TxPosition { get; set; }

    internal void Write(Utf8JsonWriter writer, HashSet<string>? names)
    {
        writer.WriteStartObject();
        if (names is null || names.Contains("type")) writer.WriteString("type"u8, Type);
        if (names is null || names.Contains("from")) WriteNullable(writer, "from"u8, From);
        if (names is null || names.Contains("to")) WriteNullable(writer, "to"u8, To);
        if (names is null || names.Contains("value")) writer.WriteString("value"u8, Value);
        if (names is null || names.Contains("gas")) writer.WriteString("gas"u8, Gas);
        if (names is null || names.Contains("gasUsed")) writer.WriteString("gasUsed"u8, GasUsed);
        if (names is null || names.Contains("input")) writer.WriteString("input"u8, Input);
        if (names is null || names.Contains("output")) writer.WriteString("output"u8, Output);
        if (names is null || names.Contains("error")) WriteNullable(writer, "error"u8, Error);
        if (names is null || names.Contains("reverted")) writer.WriteBoolean("reverted"u8, Reverted);
        if (names is null || names.Contains("blockHash")) writer.WriteString("blockHash"u8, BlockHash);
        if (names is null || names.Contains("blockNumber")) writer.WriteString("blockNumber"u8, BlockNumber);
        if (names is null || names.Contains("transactionHash")) WriteNullable(writer, "transactionHash"u8, TransactionHash);
        if (names is null || names.Contains("transactionIndex")) writer.WriteString("transactionIndex"u8, TransactionIndex);
        if (names is null || names.Contains("traceAddress"))
        {
            writer.WritePropertyName("traceAddress"u8);
            writer.WriteStartArray();
            for (int i = 0; i < TraceAddress.Length; i++) writer.WriteNumberValue(TraceAddress[i]);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static void WriteNullable(Utf8JsonWriter writer, ReadOnlySpan<byte> name, string? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteString(name, value);
    }

    internal static IEnumerable<(BlockHeader Header, List<QueryFrame> Frames)> ReadFromTraces(
        IStoredTraceSource source, ulong low, ulong high, bool descending, QueryTraceFilter filter, CancellationToken cancellationToken)
    {
        HashSet<Address> candidates = filter.From ?? filter.To ?? [];
        foreach ((BlockHeader header, IReadOnlyList<ParityLikeTxTrace> traces) in source.Read(low, high, descending, [.. candidates], cancellationToken))
        {
            List<QueryFrame> found = [];
            CollectFromTraces(header, traces, descending, filter, found);
            yield return (header, found);
        }
    }

    /// <summary>Extracts matching frames from deserialized Parity traces of one block.</summary>
    public static void CollectFromTraces(BlockHeader header, IReadOnlyList<ParityLikeTxTrace> traces, bool descending, QueryTraceFilter filter, List<QueryFrame> found)
    {
        string blockHash = header.Hash!.ToString();
        string blockNumber = header.Number.ToHexString(true);
        foreach (ParityLikeTxTrace trace in traces)
        {
            if (trace.TransactionPosition is { } index && trace.Action is { } root)
                AddFrames(blockHash, blockNumber, trace, index, root, isRoot: true, trace.RolledBackFrames, parentReverted: false, filter, found);
        }

        if (descending) found.Reverse();
    }

    // Parity records no result on an exceptional halt. A rejected or skipped frame never entered the EVM.
    public static bool ConsumesAllGas(string? error) => error is not
        (null or "Reverted" or "Insufficient balance for transfer" or "Max call depth exceeded" or ParityLikeTxTracer.SkippedFrameError);

    internal static bool IsFrameRolledBack(List<int>? rolledBackFrames, int frameIndex)
    {
        if (rolledBackFrames is null) return false;
        for (int i = 0; i + 1 < rolledBackFrames.Count; i += 2)
        {
            if (frameIndex >= rolledBackFrames[i] && frameIndex <= rolledBackFrames[i + 1]) return true;
        }
        return false;
    }

    private static void AddFrames(string blockHash, string blockNumber, ParityLikeTxTrace trace, int index, ParityTraceAction action,
        bool isRoot, List<int>? rolledBackFrames, bool parentReverted, QueryTraceFilter filter, List<QueryFrame> found)
    {
        bool reverted = parentReverted || action.Error is not null;
        bool isCreate = action.Type == "create" || (action.Type is null && action.CallType == "init");
        string? type = action.Type switch
        {
            "call" => action.CallType?.ToUpperInvariant(),
            "create" => (action.CreationMethod ?? "create").ToUpperInvariant(),
            "suicide" => "SELFDESTRUCT",
            null when action.CallType == "init" => "CREATE",
            null when action.CallType == "call" => "CALL",
            _ => null
        };
        Address? to = isCreate ? action.Result?.Address : action.To;

        if (type is not null && action.IncludeInTrace && (filter.IncludeReverted || !reverted)
            && (!filter.TransfersOnly || (!action.Value.IsZero && type is not ("DELEGATECALL" or "CALLCODE")))
            && (filter.From is null || (action.From is not null && filter.From.Contains(action.From)))
            && (filter.To is null || (to is not null && filter.To.Contains(to)))
            && MatchesSelector(action.Input.AsSpan(), filter.Selectors))
        {
            HashSet<string>? fields = filter.SelectedFields;
            bool needFrom = fields is null || fields.Contains("from");
            bool needTo = fields is null || fields.Contains("to");
            bool needValue = fields is null || fields.Contains("value");
            bool needGas = fields is null || fields.Contains("gas");
            bool needGasUsed = fields is null || fields.Contains("gasUsed");
            bool needInput = fields is null || fields.Contains("input");
            bool needOutput = fields is null || fields.Contains("output");
            bool needError = fields is null || fields.Contains("error");
            bool needTxHash = fields is null || fields.Contains("transactionHash");
            bool needTxIndex = fields is null || fields.Contains("transactionIndex");
            bool needTraceAddress = fields is null || fields.Contains("traceAddress");

            // A reverted creation has return data but no deployed code. A Frontier creation that skipped code deposit deploys empty code.
            byte[]? output = needOutput ? (action.CodeDepositSkipped ? [] : (action.Result?.Code ?? action.Result?.Output)) : null;
            ulong gasUsed = needGasUsed ? (action.Result?.GasUsed ?? action.ExecutionGasUsed ?? (ConsumesAllGas(action.Error) ? action.Gas : 0)) : 0;
            found.Add(new QueryFrame
            {
                Type = type,
                From = needFrom ? action.From?.ToString() : null,
                To = needTo ? to?.ToString() : null,
                Value = needValue ? action.Value.ToHexString(true) : "0x0",
                Gas = needGas ? action.Gas.ToHexString(true) : "0x0",
                GasUsed = needGasUsed ? gasUsed.ToHexString(true) : "0x0",
                Input = needInput && action.Input.Length > 0 ? action.Input.AsSpan().ToHexString(true) : "0x",
                Output = needOutput && output is { Length: > 0 } ? output.ToHexString(true) : "0x",
                Error = needError ? action.Error : null,
                Reverted = reverted,
                BlockHash = blockHash,
                BlockNumber = blockNumber,
                TransactionHash = needTxHash ? trace.TransactionHash?.ToString() : null,
                TransactionIndex = needTxIndex ? ((ulong)index).ToHexString(true) : "0x0",
                TraceAddress = needTraceAddress ? action.TraceAddress.AsSpan().ToArray() : [],
                TxPosition = index,
            });
        }

        // An EIP-8141/EIP-7906 synthetic root carries an aggregate status ("frame failed" or "ASSERT frame reverted")
        // without rolling back independent sibling or validation-prefix frames; rolled-back ranges come from ReportFramesRolledBack.
        bool propagateRevert = reverted && !(isRoot && ParityLikeTxTracer.IsFrameTxAggregateRootError(action.Error));
        for (int i = 0; i < action.Subtraces.Count; i++)
        {
            ParityTraceAction subtrace = action.Subtraces[i];
            int frameIndex = subtrace.TraceAddress.Length > 0 ? subtrace.TraceAddress[0] : i;
            bool childParentReverted = propagateRevert || (isRoot && IsFrameRolledBack(rolledBackFrames, frameIndex));
            AddFrames(blockHash, blockNumber, trace, index, subtrace, isRoot: false, rolledBackFrames: null, childParentReverted, filter, found);
        }
    }

    private static bool MatchesSelector(ReadOnlySpan<byte> input, byte[][]? selectors)
    {
        if (selectors is null) return true;
        if (input.Length < 4) return false;
        foreach (byte[] selector in selectors)
        {
            if (input[..4].SequenceEqual(selector)) return true;
        }
        return false;
    }
}

internal sealed class QueryValueConverter : JsonConverter<QueryValue>
{
    [ThreadStatic] private static ArrayBufferWriter<byte>? _scratchBuffer;
    [ThreadStatic] private static HashSet<string>? _writtenNames;

    public override QueryValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

    public override void Write(Utf8JsonWriter writer, QueryValue value, JsonSerializerOptions options)
    {
        if (value.Parts.Length == 1)
        {
            object single = value.Parts[0];
            if (single is QueryFrame frame)
            {
                frame.Write(writer, value.Names);
                return;
            }

            if (single is SerializedLog serializedLog)
            {
                if (value.Names is null && serializedLog.LogIndexOverride is null)
                    writer.WriteRawValue(serializedLog.Json, skipInputValidation: true);
                else
                    WriteSelectedLog(writer, serializedLog.Json, value.Names, serializedLog.LogIndexOverride);
                return;
            }

            if (value.Names is null)
            {
                JsonSerializer.Serialize(writer, single, single.GetType(), options);
                return;
            }
        }

        ArrayBufferWriter<byte> buffer = _scratchBuffer ?? new ArrayBufferWriter<byte>(1024);
        _scratchBuffer = null;
        HashSet<string> written = _writtenNames ??= [];
        written.Clear();
        writer.WriteStartObject();
        foreach (object part in value.Parts)
        {
            buffer.ResetWrittenCount();
            using (Utf8JsonWriter partWriter = new(buffer, new JsonWriterOptions { Encoder = options.Encoder, SkipValidation = true }))
            {
                JsonSerializer.Serialize(partWriter, part, part.GetType(), options);
            }

            ReadOnlySpan<byte> json = buffer.WrittenSpan;
            Utf8JsonReader reader = new(json);
            reader.Read();
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                string name = reader.GetString()!;
                reader.Read();
                int start = (int)reader.TokenStartIndex;
                reader.Skip();
                if (value.Names!.Contains(name) && written.Add(name))
                {
                    writer.WritePropertyName(name);
                    writer.WriteRawValue(json[start..(int)reader.BytesConsumed], skipInputValidation: true);
                }
            }
        }

        writer.WriteEndObject();
        if (buffer.Capacity <= 1024 * 1024) _scratchBuffer = buffer;
    }

    private static void WriteSelectedLog(Utf8JsonWriter writer, ReadOnlySpan<byte> json, HashSet<string>? names, ulong? logIndexOverride)
    {
        writer.WriteStartObject();
        Utf8JsonReader reader = new(json);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            ReadOnlySpan<byte> prop = reader.ValueSpan;
            bool selected = names is null || IsSelectedLogField(prop, names);
            reader.Read();
            int start = (int)reader.TokenStartIndex;
            reader.Skip();
            if (selected)
            {
                writer.WritePropertyName(prop);
                if (logIndexOverride is { } idx && prop.SequenceEqual("logIndex"u8))
                    NumericConverterHelper.Write(writer, idx);
                else
                    writer.WriteRawValue(json[start..(int)reader.BytesConsumed], skipInputValidation: true);
            }
        }

        writer.WriteEndObject();
    }

    private static bool IsSelectedLogField(ReadOnlySpan<byte> prop, HashSet<string> names)
    {
        if (prop.SequenceEqual("address"u8)) return names.Contains("address");
        if (prop.SequenceEqual("topics"u8)) return names.Contains("topics");
        if (prop.SequenceEqual("data"u8)) return names.Contains("data");
        if (prop.SequenceEqual("blockNumber"u8)) return names.Contains("blockNumber");
        if (prop.SequenceEqual("transactionHash"u8)) return names.Contains("transactionHash");
        if (prop.SequenceEqual("transactionIndex"u8)) return names.Contains("transactionIndex");
        if (prop.SequenceEqual("blockHash"u8)) return names.Contains("blockHash");
        if (prop.SequenceEqual("logIndex"u8)) return names.Contains("logIndex");
        if (prop.SequenceEqual("removed"u8)) return names.Contains("removed");
        if (prop.SequenceEqual("blockTimestamp"u8)) return names.Contains("blockTimestamp");
        return names.Contains(System.Text.Encoding.UTF8.GetString(prop));
    }
}
