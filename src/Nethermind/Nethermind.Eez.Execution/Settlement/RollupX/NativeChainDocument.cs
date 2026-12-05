// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

internal static class NativeChainDocument
{
    private static readonly string[] GenesisFields = ["alloc", "baseFeePerGas", "blobGasUsed", "coinbase", "config", "difficulty",
        "excessBlobGas", "extraData", "gasLimit", "mixHash", "nonce", "number", "parentHash", "timestamp"];
    private static readonly string[] AccountFields = ["balance", "nonce", "code", "storage"];

    internal static (byte[] Normalized, ValueHash256 Digest) Read(ReadOnlyMemory<byte> input)
    {
        ReadOnlyMemory<byte> canonical = RollupXCanonicalJson.Encode(input.ToArray());
        JsonObject document = JsonNode.Parse(canonical.Span)?.AsObject() ?? throw new InvalidDataException("Missing execution genesis document.");
        if (document.TryGetPropertyValue("mixhash", out JsonNode? alias))
        {
            document.Remove("mixhash");
            if (document.TryGetPropertyValue("mixHash", out JsonNode? value))
            {
                if (!JsonNode.DeepEquals(value, alias)) throw new InvalidDataException("Genesis mixHash and mixhash disagree.");
            }
            else document["mixHash"] = alias;
        }
        return (JsonSerializer.SerializeToUtf8Bytes(document), ValueKeccak.Compute(canonical.Span));
    }

    internal static void ValidateGenesis(JsonElement genesis)
    {
        EnsureFields(genesis, GenesisFields);
        if (genesis.TryGetProperty("number", out JsonElement number) && Quantity(number) != 0)
            throw new InvalidDataException("Execution genesis number and parent must be zero.");
        if (genesis.TryGetProperty("parentHash", out JsonElement parent))
        {
            string? text = parent.GetString();
            byte[] bytes = text is not null && text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Bytes.FromHexString(text) : [];
            if (bytes.Length != Hash256.Size || !bytes.AsSpan().IsZero())
                throw new InvalidDataException("Execution genesis parent must be a zero 32-byte hash.");
        }
        JsonElement allocations = Required(genesis, "alloc");
        if (allocations.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Genesis alloc must be an object.");
        HashSet<Address> addresses = [with(allocations.GetPropertyCount())];
        foreach (JsonProperty entry in allocations.EnumerateObject())
        {
            string name = entry.Name.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? entry.Name : "0x" + entry.Name;
            if (!Address.TryParse(name, out Address? address) || address is null || !addresses.Add(address))
                throw new InvalidDataException("Invalid or duplicate genesis account.");
            EnsureFields(entry.Value, AccountFields);
            if (!entry.Value.TryGetProperty("storage", out JsonElement storage) || storage.ValueKind == JsonValueKind.Null) continue;
            if (storage.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Genesis storage must be an object.");
            HashSet<UInt256> keys = [with(storage.GetPropertyCount())];
            foreach (JsonProperty slot in storage.EnumerateObject())
            {
                if (!keys.Add(StorageWord(slot.Name))) throw new InvalidDataException("Duplicate genesis storage slot.");
                _ = StorageWord(slot.Value.GetString());
            }
        }
    }

    internal static void EnsureFields(JsonElement value, ReadOnlySpan<string> fields)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a genesis configuration object.");
        foreach (JsonProperty property in value.EnumerateObject())
        {
            bool found = false;
            foreach (string field in fields)
                if (property.NameEquals(field)) { found = true; break; }
            if (!found) throw new InvalidDataException($"Unknown genesis key {property.Name}.");
        }
    }

    internal static JsonElement Required(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field) && field.ValueKind != JsonValueKind.Null
            ? field : throw new InvalidDataException($"Missing genesis field {name}.");

    internal static UInt256 StorageWord(string? text)
    {
        if (text is null || !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Storage words must be hex values.");
        byte[] bytes = Bytes.FromHexString(text);
        if (bytes.Length > AbiWord.Size) throw new InvalidDataException("Storage words exceed 256 bits.");
        return new UInt256(bytes, isBigEndian: true);
    }

    internal static ulong Quantity(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out ulong number)) return number;
        string? text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return text is not null && (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? ulong.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out number)
                : ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number))
            ? number : throw new InvalidDataException("Invalid unsigned genesis quantity.");
    }
}

internal static class RollupXCanonicalJson
{
    private const int MaxDepth = 128;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static ReadOnlyMemory<byte> Encode(ReadOnlyMemory<byte> input)
    {
        ValidateStrings(input.Span);
        using JsonDocument document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = MaxDepth });
        ArrayBufferWriter<byte> output = new(input.Length);
        Write(document.RootElement, output);
        return output.WrittenMemory;
    }

    private static void ValidateStrings(ReadOnlySpan<byte> input)
    {
        try { StrictUtf8.GetCharCount(input); }
        catch (DecoderFallbackException exception) { throw new JsonException("Invalid UTF-8 in chain document.", exception); }
        Utf8JsonReader reader = new(input, new JsonReaderOptions { MaxDepth = MaxDepth });
        while (reader.Read())
            if ((reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName) && reader.ValueIsEscaped)
                ValidateSurrogates(reader.ValueSpan);
    }

    private static void ValidateSurrogates(ReadOnlySpan<byte> text)
    {
        for (int index = 0; index < text.Length;)
        {
            int escape = text[index..].IndexOf((byte)'\\');
            if (escape < 0) return;
            index += escape + 1;
            if (text[index++] != (byte)'u') continue;
            char high = HexQuad(text.Slice(index, 4));
            index += 4;
            if (char.IsLowSurrogate(high)) throw new JsonException("Unpaired JSON surrogate.");
            if (!char.IsHighSurrogate(high)) continue;
            if (text.Length - index < 6 || text[index] != (byte)'\\' || text[index + 1] != (byte)'u' ||
                !char.IsLowSurrogate(HexQuad(text.Slice(index + 2, 4))))
                throw new JsonException("Unpaired JSON surrogate.");
            index += 6;
        }
    }

    private static char HexQuad(ReadOnlySpan<byte> text)
    {
        int value = 0;
        foreach (byte digit in text)
        {
            int decoded = digit switch
            {
                >= (byte)'0' and <= (byte)'9' => digit - '0',
                >= (byte)'a' and <= (byte)'f' => digit - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => digit - 'A' + 10,
                _ => throw new JsonException("Invalid JSON Unicode escape."),
            };
            value = (value << 4) | decoded;
        }
        return (char)value;
    }

    private static void Write(JsonElement element, ArrayBufferWriter<byte> output)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object: WriteObject(element, output); break;
            case JsonValueKind.Array: WriteArray(element, output); break;
            case JsonValueKind.String: WriteString(element.GetString()!, output); break;
            case JsonValueKind.Number: output.Write(JsonMarshal.GetRawUtf8Value(element)); break;
            case JsonValueKind.True: output.Write("true"u8); break;
            case JsonValueKind.False: output.Write("false"u8); break;
            case JsonValueKind.Null: output.Write("null"u8); break;
            default: throw new JsonException("Unsupported JSON value.");
        }
    }

    private static void WriteObject(JsonElement element, ArrayBufferWriter<byte> output)
    {
        List<Property> properties = [with(element.GetPropertyCount())];
        foreach (JsonProperty property in element.EnumerateObject())
        {
            string name = property.Name;
            properties.Add(new Property(StrictUtf8.GetBytes(name), property.Value));
        }
        properties.Sort(static (left, right) => left.Utf8Name.AsSpan().SequenceCompareTo(right.Utf8Name));
        for (int index = 1; index < properties.Count; index++)
            if (properties[index].Utf8Name.AsSpan().SequenceEqual(properties[index - 1].Utf8Name))
                throw new JsonException("Duplicate JSON property.");
        WriteByte((byte)'{', output);
        for (int index = 0; index < properties.Count; index++)
        {
            if (index != 0) WriteByte((byte)',', output);
            Property property = properties[index];
            WriteString(property.Utf8Name, output);
            WriteByte((byte)':', output);
            Write(property.Value, output);
        }
        WriteByte((byte)'}', output);
    }

    private static void WriteArray(JsonElement element, ArrayBufferWriter<byte> output)
    {
        WriteByte((byte)'[', output);
        bool first = true;
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (!first) WriteByte((byte)',', output);
            first = false;
            Write(item, output);
        }
        WriteByte((byte)']', output);
    }

    private static void WriteString(string value, ArrayBufferWriter<byte> output)
    {
        WriteByte((byte)'"', output);
        int start = 0;
        for (int index = 0; index < value.Length; index++)
        {
            char character = value[index];
            if (character >= ' ' && character is not ('"' or '\\')) continue;
            WriteUtf8(value.AsSpan(start, index - start), output);
            WriteEscape(character, output);
            start = index + 1;
        }
        WriteUtf8(value.AsSpan(start), output);
        WriteByte((byte)'"', output);
    }

    private static void WriteString(ReadOnlySpan<byte> value, ArrayBufferWriter<byte> output)
    {
        WriteByte((byte)'"', output);
        int start = 0;
        for (int index = 0; index < value.Length; index++)
        {
            byte character = value[index];
            if (character >= ' ' && character is not ((byte)'"' or (byte)'\\')) continue;
            output.Write(value[start..index]);
            WriteEscape((char)character, output);
            start = index + 1;
        }
        output.Write(value[start..]);
        WriteByte((byte)'"', output);
    }

    private static void WriteEscape(char character, ArrayBufferWriter<byte> output)
    {
        byte shortEscape = character switch
        {
            '"' => (byte)'"',
            '\\' => (byte)'\\',
            '\b' => (byte)'b',
            '\f' => (byte)'f',
            '\n' => (byte)'n',
            '\r' => (byte)'r',
            '\t' => (byte)'t',
            _ => 0,
        };
        if (shortEscape != 0)
        {
            output.Write([(byte)'\\', shortEscape]);
            return;
        }
        ReadOnlySpan<byte> hex = "0123456789abcdef"u8;
        Span<byte> bytes = output.GetSpan(6);
        "\\u00"u8.CopyTo(bytes);
        bytes[4] = hex[character >> 4];
        bytes[5] = hex[character & 15];
        output.Advance(6);
    }

    private static void WriteUtf8(ReadOnlySpan<char> text, ArrayBufferWriter<byte> output)
    {
        int length = StrictUtf8.GetByteCount(text);
        int written = StrictUtf8.GetBytes(text, output.GetSpan(length));
        output.Advance(written);
    }

    private static void WriteByte(byte value, ArrayBufferWriter<byte> output)
    {
        output.GetSpan(1)[0] = value;
        output.Advance(1);
    }

    private readonly record struct Property(byte[] Utf8Name, JsonElement Value);
}
