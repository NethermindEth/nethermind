// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Collections.Pooled;
using Nethermind.Core;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.Blockchain.Tracing.GethStyle;

public class GethLikeTxTraceConverter : JsonConverter<GethLikeTxTrace>
{
    public override GethLikeTxTrace Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        // If not an object, it should be a custom tracer result which we can't deserialize properly
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Custom tracer result object is not supported. Expected start of object");
        }

        GethLikeTxTrace trace = new();

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.ValueTextEquals("gas"u8))
            {
                reader.Read();
                NumberConversion previousValue = ForcedNumberConversion.Value;
                ForcedNumberConversion.Value = NumberConversion.Raw;
                try
                {
                    trace.Gas = TypeInfoJsonSerializer.Deserialize<ulong>(ref reader, options);
                }
                finally
                {
                    ForcedNumberConversion.Value = previousValue;
                }

                continue;
            }

            if (reader.ValueTextEquals("regularGasUsed"u8))
            {
                reader.Read();
                trace.Eip8037Gas = (trace.Eip8037Gas ?? default) with { RegularGasUsed = reader.GetUInt64() };
                continue;
            }

            if (reader.ValueTextEquals("stateGasUsed"u8))
            {
                reader.Read();
                trace.Eip8037Gas = (trace.Eip8037Gas ?? default) with { StateGasUsed = reader.GetUInt64() };
                continue;
            }

            if (reader.ValueTextEquals("gasRefund"u8))
            {
                reader.Read();
                trace.Eip8037Gas = (trace.Eip8037Gas ?? default) with { GasRefund = reader.GetUInt64() };
                continue;
            }

            if (reader.ValueTextEquals("failed"u8))
            {
                reader.Read();
                trace.Failed = TypeInfoJsonSerializer.Deserialize<bool>(ref reader, options);
                continue;
            }

            if (reader.ValueTextEquals("returnValue"u8))
            {
                reader.Read();
                trace.ReturnValue = TypeInfoJsonSerializer.Deserialize<byte[]>(ref reader, options) ?? [];
                continue;
            }

            if (reader.ValueTextEquals("structLogs"u8))
            {
                reader.Read();
                trace.Entries = TypeInfoJsonSerializer.Deserialize<List<GethTxTraceEntry>>(ref reader, options) ?? [];
                continue;
            }

            // If we find any unexpected property, it should be a custom tracer result which we can't deserialize properly
            throw new JsonException($"Custom tracer result object is not supported. Unexpected property: {reader.GetString()}");
        }

        return trace;
    }

    public override void Write(
        Utf8JsonWriter writer,
        GethLikeTxTrace? value,
        JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        if (value.TraceError is { } error)
        {
            writer.WriteStartObject();
            writer.WriteString("error"u8, error);
            writer.WriteEndObject();
            return;
        }

        if (value.CustomTracerResult is not null)
        {
            TypeInfoJsonSerializer.Serialize(writer, value.CustomTracerResult, options);
            return;
        }

        writer.WriteStartObject();

        NumberConversion previousValue = ForcedNumberConversion.Value;
        ForcedNumberConversion.Value = NumberConversion.Raw;
        try
        {
            writer.WritePropertyName("gas"u8);
            TypeInfoJsonSerializer.Serialize(writer, value.Gas, options);
        }
        finally
        {
            ForcedNumberConversion.Value = previousValue;
        }

        WriteTwoDimensionalGas(writer, value);

        writer.WritePropertyName("failed"u8);
        TypeInfoJsonSerializer.Serialize(writer, value.Failed, options);

        writer.WritePropertyName("returnValue"u8);
        TypeInfoJsonSerializer.Serialize(writer, value.ReturnValue, options);

        writer.WritePropertyName("structLogs"u8);
        WriteEntriesWithStorageForwardPass(writer, value.Entries);

        writer.WriteEndObject();
    }

    /// <summary>Writes the EIP-8037 gas fields of a struct-log result, which has them from Amsterdam.</summary>
    internal static void WriteTwoDimensionalGas(Utf8JsonWriter writer, GethLikeTxTrace trace)
    {
        if (trace.Eip8037Gas is not { } eip8037Gas) return;

        writer.WriteNumber("regularGasUsed"u8, eip8037Gas.RegularGasUsed);
        writer.WriteNumber("stateGasUsed"u8, eip8037Gas.StateGasUsed);
        writer.WriteNumber("gasRefund"u8, eip8037Gas.GasRefund);
    }

    private static void WriteEntriesWithStorageForwardPass(
        Utf8JsonWriter writer,
        List<GethTxTraceEntry> entries)
    {
        using PooledDictionary<AddressAsKey, PooledDictionary<UInt256, UInt256>> runningByAddress = new(4);
        writer.WriteStartArray();
        try
        {
            foreach (GethTxTraceEntry entry in entries)
            {
                PooledDictionary<UInt256, UInt256>? map = null;
                if (entry.StorageDelta is { } delta)
                {
                    if (!runningByAddress.TryGetValue(delta.Address, out map))
                    {
                        map = [with(8)];
                        runningByAddress[delta.Address] = map;
                    }
                    map[delta.Key] = delta.Value;
                }
                WriteEntry(writer, entry, map);
            }
        }
        finally
        {
            foreach (PooledDictionary<UInt256, UInt256> inner in runningByAddress.Values)
                inner.Dispose();
        }
        writer.WriteEndArray();
    }

    /// <summary>Estimates opcode JSON size from lengths and counts without inspecting field contents.</summary>
    /// <remarks>Fixed fields fit within 256 bytes. Opcode and error strings allow six bytes per escaped UTF-16 code unit;
    /// return data is unescaped hex.</remarks>
    internal static long EstimateEntrySize(GethTxTraceEntry entry, int? storageCount) =>
        256L + 6L * ((long)(entry.Opcode?.Length ?? 0) + (entry.Error?.Length ?? 0)) + (entry.ReturnData is { } returnData ? 2L + 2L * returnData.Length : 0)
        + 69L * ((entry.Stack?.Length ?? 0) / EvmStack.WordSize + (long)(entry.Memory?.Length ?? 0) / EvmPooledMemory.WordSize)
        + 140L * (storageCount ?? entry.Storage?.Count ?? 0);

    internal static void WriteEntry(
        Utf8JsonWriter writer,
        GethTxTraceEntry entry,
        IDictionary<UInt256, UInt256>? storage)
    {
        writer.WriteStartObject();
        writer.WriteNumber("pc"u8, entry.ProgramCounter);
        writer.WriteString("op"u8, entry.Opcode);
        writer.WriteNumber("gas"u8, entry.Gas);
        writer.WriteNumber("gasCost"u8, entry.GasCost);
        if (entry.StateGasCost != 0) writer.WriteNumber("stateGasCost"u8, entry.StateGasCost);
        if (entry.StateGasReservoir != 0) writer.WriteNumber("stateGasReservoir"u8, entry.StateGasReservoir);
        writer.WriteNumber("depth"u8, entry.Depth);
        if (entry.Error is not null) writer.WriteString("error"u8, entry.Error);
        if (entry.Refund is { } refund) writer.WriteNumber("refund"u8, refund);

        if (entry.Stack is { } stack)
        {
            writer.WriteStartArray("stack"u8);
            ReadOnlySpan<byte> stackSpan = stack.Span;
            for (int i = 0; i < stackSpan.Length; i += EvmStack.WordSize)
                HexWriter.WriteUInt256HexRawValue(writer,
                    new UInt256(stackSpan.Slice(i, EvmStack.WordSize), isBigEndian: true));
            writer.WriteEndArray();
        }

        if (entry.Memory is { IsEmpty: false } memory)
        {
            writer.WriteStartArray("memory"u8);
            ReadOnlySpan<byte> memSpan = memory.Span;
            for (int i = 0; i < memSpan.Length; i += EvmPooledMemory.WordSize)
                HexWriter.WriteFixed32HexRawValue(writer,
                    memSpan.Slice(i, EvmPooledMemory.WordSize), addHexPrefix: true);
            writer.WriteEndArray();
        }

        IDictionary<UInt256, UInt256>? effectiveStorage = storage ?? entry.Storage;
        if (effectiveStorage is not null)
        {
            writer.WriteStartObject("storage"u8);
            foreach (KeyValuePair<UInt256, UInt256> kv in effectiveStorage)
                HexWriter.WriteUInt256StorageSlot(writer, kv.Key, kv.Value);
            writer.WriteEndObject();
        }

        if (entry.ReturnData is { } returnData)
        {
            writer.WritePropertyName("returnData"u8);
            ByteArrayConverter.Convert(writer, returnData.Span, skipLeadingZeros: false);
        }
        writer.WriteEndObject();
    }
}
