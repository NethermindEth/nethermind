// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Int256;

namespace Nethermind.Serialization.Json;

[JsonConverter(typeof(StorageKeysConverter))]
public sealed class StorageKeys : IReadOnlyCollection<UInt256>
{
    private readonly List<UInt256> _keys = [];
    private readonly List<bool> _isFullWidth = [];

    public int Count => _keys.Count;

    public void Add(UInt256 key) => Add(key, isFullWidth: false);

    internal void Add(UInt256 key, bool isFullWidth)
    {
        _keys.Add(key);
        _isFullWidth.Add(isFullWidth);
    }

    /// <summary>Whether the key at <paramref name="index"/> was sent with 63 or more hex digits.</summary>
    /// <remarks>execution-apis <c>eth_getProof</c> echoes such a key as 32 bytes and any other as a quantity.</remarks>
    public bool IsFullWidth(int index) => _isFullWidth[index];

    public List<UInt256>.Enumerator GetEnumerator() => _keys.GetEnumerator();

    IEnumerator<UInt256> IEnumerable<UInt256>.GetEnumerator() => _keys.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _keys.GetEnumerator();
}

public sealed class StorageKeysConverter : JsonConverter<StorageKeys>
{
    private const int FullWidthMinLength = 2 + 63;

    public override StorageKeys Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            // An array written as a JSON string is read once; a string inside it is a key, not another array.
            if (!reader.HasValueSequence && !reader.ValueIsEscaped)
                return ReadStringifiedArray(reader.ValueSpan, options);

            int length = reader.HasValueSequence ? checked((int)reader.ValueSequence.Length) : reader.ValueSpan.Length;
            byte[]? rented = null;
            Span<byte> buffer = length <= 256 ? stackalloc byte[length] : (rented = ArrayPool<byte>.Shared.Rent(length));
            try
            {
                int written = reader.CopyString(buffer);
                return ReadStringifiedArray(buffer[..written], options);
            }
            finally
            {
                if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
            }
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException();
        }

        return ReadArray(ref reader);
    }

    private static StorageKeys ReadStringifiedArray(ReadOnlySpan<byte> utf8, JsonSerializerOptions options)
    {
        Utf8JsonReader arrayReader = new(utf8,
            new JsonReaderOptions
            {
                MaxDepth = options.MaxDepth,
                AllowTrailingCommas = options.AllowTrailingCommas,
                CommentHandling = options.ReadCommentHandling
            });
        if (!arrayReader.Read() || arrayReader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException();
        }

        StorageKeys keys = ReadArray(ref arrayReader);
        if (arrayReader.Read())
        {
            throw new JsonException();
        }

        return keys;
    }

    private static StorageKeys ReadArray(ref Utf8JsonReader reader)
    {
        StorageKeys keys = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("0x"u8))
            {
                keys.Add(UInt256.Zero);
                continue;
            }

            UInt256 key = StorageIndexConverter.ReadValue(ref reader);
            int length = reader.HasValueSequence ? (int)reader.ValueSequence.Length : reader.ValueSpan.Length;
            keys.Add(key, length >= FullWidthMinLength);
        }

        return keys;
    }

    public override void Write(Utf8JsonWriter writer, StorageKeys value, JsonSerializerOptions options) =>
        throw new NotSupportedException();
}
