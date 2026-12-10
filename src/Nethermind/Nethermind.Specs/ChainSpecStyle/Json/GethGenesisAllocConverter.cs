// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Serialization.Json;

namespace Nethermind.Specs.ChainSpecStyle.Json;

/// <summary>
/// Reads genesis allocations like Geth: account keys are 20-byte hex strings, with or without a <c>0x</c> prefix.
/// </summary>
/// <remarks>
/// The keys are read without <see cref="EthereumJsonSerializer.StrictHexFormat"/>, which applies to JSON-RPC input,
/// so that the canonical mainnet genesis, whose keys are unprefixed, loads.
/// </remarks>
public class GethGenesisAllocConverter : JsonConverter<Dictionary<Address, GethGenesisAllocJson>>
{
    private static readonly AddressConverter _addressConverter = new(strictHexFormat: false);

    public override void Write(Utf8JsonWriter writer, Dictionary<Address, GethGenesisAllocJson> value, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    public override Dictionary<Address, GethGenesisAllocJson> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Cannot deserialize genesis allocations.");
        }

        Dictionary<Address, GethGenesisAllocJson> alloc = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            Address address = _addressConverter.ReadAsPropertyName(ref reader, typeof(Address), options);
            reader.Read();
            alloc[address] = JsonSerializer.Deserialize<GethGenesisAllocJson>(ref reader, options) ?? throw new JsonException($"Genesis allocation for {address} is null.");
        }

        return alloc;
    }
}
