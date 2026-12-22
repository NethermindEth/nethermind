// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Serialization.Json;

namespace Nethermind.Xdc.RPC;

/// <summary>The chain configuration in force from <see cref="ActivationBlock"/>, an entry of <c>XDPoS_getConfig</c>.</summary>
public class XdcConfigEntry
{
    [JsonConverter(typeof(RawULongConverter))]
    public required ulong ActivationBlock { get; init; }
    public required ulong ChainId { get; init; }
    public required byte[] ForkId { get; init; }
    public required IReadOnlyList<string> ActiveForks { get; init; }
    public required OrderedDictionary<string, Address> Precompiles { get; init; }
    public required OrderedDictionary<string, Address> SystemContracts { get; init; }
}

/// <summary>The result of <c>XDPoS_getConfig</c>.</summary>
public class XdcConfigResponse
{
    public required XdcConfigEntry Current { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required XdcConfigEntry? Next { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required XdcConfigEntry? Last { get; init; }
}

/// <summary>Writes the activation block as a plain JSON number, as <c>eth_config</c> does.</summary>
internal sealed class RawULongConverter : JsonConverter<ulong>
{
    private readonly ULongConverter _converter = new();

    public override ulong Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        _converter.Read(ref reader, typeToConvert, options);

    public override void Write(Utf8JsonWriter writer, ulong value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value);
}
