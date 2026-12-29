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
public sealed record SerializedLog(SerializedLogs Logs, int Index)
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
                AddFrames(blockHash, blockNumber, trace, index, root, false, filter, found);
        }

        if (descending) found.Reverse();
    }

    // Parity records no result on an exceptional halt. A rejected call never entered the EVM.
    public static bool ConsumesAllGas(string? error) => error is not
        (null or "Reverted" or "Insufficient balance for transfer" or "Max call depth exceeded");

    private static void AddFrames(string blockHash, string blockNumber, ParityLikeTxTrace trace, int index, ParityTraceAction action,
        bool parentReverted, QueryTraceFilter filter, List<QueryFrame> found)
    {
        bool reverted = parentReverted || action.Error is not null;
        string? type = action.Type switch
        {
            "call" => action.CallType?.ToUpperInvariant(),
            "create" => (action.CreationMethod ?? "create").ToUpperInvariant(),
            "suicide" => "SELFDESTRUCT",
            _ => null
        };
        Address? to = action.Type == "create" ? action.Result?.Address : action.To;

        if (type is not null && action.IncludeInTrace && (filter.IncludeReverted || !reverted)
            && (!filter.TransfersOnly || (!action.Value.IsZero && type is not ("DELEGATECALL" or "CALLCODE")))
            && (filter.From is null || (action.From is not null && filter.From.Contains(action.From)))
            && (filter.To is null || (to is not null && filter.To.Contains(to)))
            && MatchesSelector(action.Input.AsSpan(), filter.Selectors))
        {
            // A reverted creation has return data but no deployed code.
            byte[]? output = action.Result?.Code ?? action.Result?.Output;
            found.Add(new QueryFrame
            {
                Type = type,
                From = action.From?.ToString(),
                To = to?.ToString(),
                Value = action.Value.ToHexString(true),
                Gas = action.Gas.ToHexString(true),
                GasUsed = (action.Result?.GasUsed ?? (ConsumesAllGas(action.Error) ? action.Gas : 0)).ToHexString(true),
                Input = action.Input.AsSpan().ToArray().ToHexString(true),
                Output = (output ?? []).ToHexString(true),
                Error = action.Error,
                Reverted = reverted,
                BlockHash = blockHash,
                BlockNumber = blockNumber,
                TransactionHash = trace.TransactionHash?.ToString(),
                TransactionIndex = ((ulong)index).ToHexString(true),
                TraceAddress = action.TraceAddress.AsSpan().ToArray(),
                TxPosition = index,
            });
        }

        foreach (ParityTraceAction subtrace in action.Subtraces)
            AddFrames(blockHash, blockNumber, trace, index, subtrace, reverted, filter, found);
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

            if (value.Names is null)
            {
                if (single is SerializedLog whole)
                    writer.WriteRawValue(whole.Json, skipInputValidation: true);
                else
                    JsonSerializer.Serialize(writer, single, single.GetType(), options);
                return;
            }

            if (single is SerializedLog partialLog)
            {
                WriteSelectedLog(writer, partialLog.Json, value.Names);
                return;
            }
        }

        ArrayBufferWriter<byte> buffer = _scratchBuffer ??= new ArrayBufferWriter<byte>(1024);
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
    }

    private static void WriteSelectedLog(Utf8JsonWriter writer, ReadOnlySpan<byte> json, HashSet<string> names)
    {
        writer.WriteStartObject();
        Utf8JsonReader reader = new(json);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            ReadOnlySpan<byte> prop = reader.ValueSpan;
            bool selected = IsSelectedLogField(prop, names);
            reader.Read();
            int start = (int)reader.TokenStartIndex;
            reader.Skip();
            if (selected)
            {
                writer.WritePropertyName(prop);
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
