// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Serialization.Json;

namespace Nethermind.Merge.Plugin.Data;

/// <summary>The fifth <c>engine_newPayloadV6</c> parameter in either shape a fork reads it in: the flat inclusion
/// list of bogota.md, or the EIP-8369 separate inclusion lists of the execution-apis#911 draft.</summary>
/// <remarks>An empty array matches both shapes, so it carries both; the payload's fork picks the one it reads.</remarks>
[JsonConverter(typeof(InclusionListsParameterConverter))]
public sealed class InclusionListsParameter(byte[][]? transactions, byte[][][]? lists)
{
    /// <summary>The flat inclusion list, <c>null</c> when the parameter carries separate lists.</summary>
    public byte[][]? Transactions { get; } = transactions;

    /// <summary>One inclusion list per committee position, <c>null</c> when the parameter carries a flat list.</summary>
    public byte[][][]? Lists { get; } = lists;

    public static implicit operator InclusionListsParameter?(byte[][]? transactions) =>
        transactions is null ? null : new InclusionListsParameter(transactions, null);

    public static implicit operator InclusionListsParameter?(byte[][][]? lists) =>
        lists is null ? null : new InclusionListsParameter(null, lists);
}

internal sealed class InclusionListsParameterConverter : JsonConverter<InclusionListsParameter>
{
    public override InclusionListsParameter Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        ExpectStartArray(ref reader);
        if (!reader.Read()) throw new JsonException("Unterminated inclusion list array.");
        if (reader.TokenType == JsonTokenType.EndArray) return new InclusionListsParameter([], []);
        if (reader.TokenType != JsonTokenType.StartArray) return new InclusionListsParameter(ReadEntries(ref reader), null);

        List<byte[][]> lists = [];
        do
        {
            lists.Add(ReadEntries(ref reader));
            if (!reader.Read()) throw new JsonException("Unterminated inclusion list array.");
        }
        while (reader.TokenType == JsonTokenType.StartArray);

        if (reader.TokenType != JsonTokenType.EndArray) throw new JsonException("Expected an array of inclusion lists.");
        return new InclusionListsParameter(null, [.. lists]);
    }

    private static byte[][] ReadEntries(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.StartArray && !reader.Read()) throw new JsonException("Unterminated inclusion list.");

        List<byte[]> entries = [];
        while (reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.Null))
                throw new JsonException("Expected inclusion list transactions as hex strings.");
            entries.Add(ByteArrayConverter.Convert(ref reader) ?? []);
            if (!reader.Read()) throw new JsonException("Unterminated inclusion list.");
        }
        return [.. entries];
    }

    private static void ExpectStartArray(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("Expected an array of inclusion list transactions or of inclusion lists.");
    }

    public override void Write(Utf8JsonWriter writer, InclusionListsParameter value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        if (value.Transactions is { } transactions)
        {
            WriteEntries(writer, transactions);
        }
        else
        {
            foreach (byte[][] list in value.Lists ?? [])
            {
                writer.WriteStartArray();
                WriteEntries(writer, list);
                writer.WriteEndArray();
            }
        }
        writer.WriteEndArray();
    }

    private static void WriteEntries(Utf8JsonWriter writer, byte[][] entries)
    {
        foreach (byte[] entry in entries) ByteArrayConverter.Convert(writer, entry, skipLeadingZeros: false);
    }
}
