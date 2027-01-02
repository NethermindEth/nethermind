// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Data;

/// <summary>
/// Reads a byte array as EIP-1474 <c>DATA</c>, which needs two hex digits per byte, while still accepting a value
/// without the <c>0x</c> prefix.
/// </summary>
internal sealed class HexDataConverter : JsonConverter<byte[]>
{
    public override byte[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ByteArrayConverter.ConvertData(ref reader);

    public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options) =>
        ByteArrayConverter.Convert(writer, value, skipLeadingZeros: false);
}
