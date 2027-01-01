// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Nethermind.Core;
using Nethermind.Serialization.Json;

namespace Nethermind.Blockchain.Tracing.ParityStyle;

public class ParityTraceResultConverter : JsonConverter<ParityTraceResult>
{
    public override ParityTraceResult Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new ArgumentException($"Cannot deserialize {nameof(ParityTraceActionConverter)}.");
        }

        ParityTraceResult value = new();

        reader.Read();
        while (reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new ArgumentException($"Cannot deserialize {nameof(ParityTraceActionConverter)}.");
            }

            if (reader.ValueTextEquals("gasUsed"u8))
            {
                reader.Read();
                value.GasUsed = TypeInfoJsonSerializer.Deserialize<ulong>(ref reader, options);
            }
            else if (reader.ValueTextEquals("stateGasUsed"u8))
            {
                reader.Read();
                value.StateGasUsed = ReadSignedQuantity(ref reader);
            }
            else if (reader.ValueTextEquals("output"u8))
            {
                reader.Read();
                value.Output = TypeInfoJsonSerializer.Deserialize<byte[]?>(ref reader, options);
            }
            else if (reader.ValueTextEquals("address"u8))
            {
                reader.Read();
                value.Address = TypeInfoJsonSerializer.Deserialize<Address?>(ref reader, options);
            }
            else if (reader.ValueTextEquals("code"u8))
            {
                reader.Read();
                value.Code = TypeInfoJsonSerializer.Deserialize<byte[]?>(ref reader, options);
            }

            reader.Read();
        }

        return value;
    }

    public override void Write(
        Utf8JsonWriter writer,
        ParityTraceResult value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        if (value.Address is not null)
        {
            writer.WritePropertyName("address"u8);
            TypeInfoJsonSerializer.Serialize(writer, value.Address, options);
            writer.WritePropertyName("code"u8);
            TypeInfoJsonSerializer.Serialize(writer, value.Code, options);
        }

        writer.WritePropertyName("gasUsed"u8);
        TypeInfoJsonSerializer.Serialize(writer, value.GasUsed, options);

        if (value.StateGasUsed is { } stateGasUsed)
        {
            writer.WritePropertyName("stateGasUsed"u8);
            WriteSignedQuantity(writer, stateGasUsed);
        }

        if (value.Address is null)
        {
            writer.WritePropertyName("output"u8);
            TypeInfoJsonSerializer.Serialize(writer, value.Output, options);
        }

        writer.WriteEndObject();
    }

    /// <summary>Writes a hex quantity with a leading minus sign when negative, such as <c>-0x1</c>.</summary>
    private static void WriteSignedQuantity(Utf8JsonWriter writer, long value)
    {
        Span<char> chars = stackalloc char[19];
        int length = 0;
        if (value < 0) chars[length++] = '-';
        chars[length++] = '0';
        chars[length++] = 'x';
        ulong magnitude = value < 0 ? unchecked((ulong)-value) : (ulong)value;
        magnitude.TryFormat(chars[length..], out int written, "x", CultureInfo.InvariantCulture);
        writer.WriteStringValue(chars[..(length + written)]);
    }

    private static long ReadSignedQuantity(ref Utf8JsonReader reader)
    {
        // Longer than any quantity a long holds, "-0x" and 16 digits, even escaped.
        const int MaxLength = 128;
        if (reader.TokenType != JsonTokenType.String
            || (reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length) > MaxLength)
        {
            throw new JsonException("Expected a signed hex quantity.");
        }

        Span<byte> buffer = stackalloc byte[MaxLength];
        ReadOnlySpan<byte> text = buffer[..reader.CopyString(buffer)];
        bool negative = text is [(byte)'-', ..];
        ReadOnlySpan<byte> digits = text[(negative ? 1 : 0)..];
        if (!digits.StartsWith("0x"u8) || !ulong.TryParse(digits[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong magnitude))
        {
            throw new JsonException($"Invalid signed hex quantity {Encoding.UTF8.GetString(text)}.");
        }

        if (negative ? magnitude > (ulong)long.MaxValue + 1 : magnitude > long.MaxValue)
        {
            throw new JsonException($"Signed hex quantity {Encoding.UTF8.GetString(text)} is out of range.");
        }

        return negative ? unchecked(-(long)magnitude) : (long)magnitude;
    }
}
