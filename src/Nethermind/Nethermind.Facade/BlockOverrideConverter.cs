// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.Facade;

/// <summary>Reads and writes a <see cref="BlockOverride"/>.</summary>
/// <remarks>
/// Rejects a key that names no field of it, or two keys that name the same field, as the BlockOverrides schema
/// requires. Keys match fields case-insensitively. <c>difficulty</c> is not a supported field, so it is rejected.
/// </remarks>
public sealed class BlockOverrideConverter : JsonConverter<BlockOverride>
{
    private const int Number = 0;
    private const int PrevRandao = 1;
    private const int Time = 2;
    private const int GasLimit = 3;
    private const int FeeRecipient = 4;
    private const int BaseFeePerGas = 5;
    private const int BlobBaseFee = 6;
    private const int Withdrawals = 7;
    private const int BeaconRoot = 8;

    private static readonly OverrideFields Fields = OverrideFields.Of(
        nameof(BlockOverride.Number),
        nameof(BlockOverride.PrevRandao),
        nameof(BlockOverride.Time),
        nameof(BlockOverride.GasLimit),
        nameof(BlockOverride.FeeRecipient),
        nameof(BlockOverride.BaseFeePerGas),
        nameof(BlockOverride.BlobBaseFee),
        nameof(BlockOverride.Withdrawals),
        nameof(BlockOverride.BeaconRoot));

    public override BlockOverride Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException($"Expected an object for a block override, got {reader.TokenType}.");
        }

        BlockOverride result = new();
        ulong seen = 0;
        Span<ulong> upperCase = stackalloc ulong[Fields.Count];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            int field = Fields.Match(reader, ref seen, upperCase, "block override");
            reader.Read();
            switch (field)
            {
                case Number:
                    result.Number = TypeInfoJsonSerializer.Deserialize<ulong?>(ref reader, options);
                    break;
                case PrevRandao:
                    result.PrevRandao = TypeInfoJsonSerializer.Deserialize<Hash256>(ref reader, options);
                    break;
                case Time:
                    result.Time = TypeInfoJsonSerializer.Deserialize<ulong?>(ref reader, options);
                    break;
                case GasLimit:
                    result.GasLimit = TypeInfoJsonSerializer.Deserialize<ulong?>(ref reader, options);
                    break;
                case FeeRecipient:
                    result.FeeRecipient = TypeInfoJsonSerializer.Deserialize<Address>(ref reader, options);
                    break;
                case BaseFeePerGas:
                    result.BaseFeePerGas = TypeInfoJsonSerializer.Deserialize<UInt256?>(ref reader, options);
                    break;
                case BlobBaseFee:
                    result.BlobBaseFee = TypeInfoJsonSerializer.Deserialize<UInt256?>(ref reader, options);
                    break;
                case Withdrawals:
                    result.Withdrawals = TypeInfoJsonSerializer.Deserialize<Withdrawal[]>(ref reader, options);
                    break;
                case BeaconRoot:
                    result.BeaconRoot = TypeInfoJsonSerializer.Deserialize<Hash256>(ref reader, options);
                    break;
            }
        }

        return result;
    }

    public override void Write(Utf8JsonWriter writer, BlockOverride value, JsonSerializerOptions options)
    {
        bool skipNullOrDefault = options.DefaultIgnoreCondition is JsonIgnoreCondition.WhenWritingNull
            or JsonIgnoreCondition.WhenWritingDefault;
        writer.WriteStartObject();
        WriteProperty(writer, nameof(BlockOverride.Number), value.Number, skipNullOrDefault, options);
        WriteProperty(writer, nameof(BlockOverride.PrevRandao), value.PrevRandao, skipNullOrDefault, options);
        WriteProperty(writer, nameof(BlockOverride.Time), value.Time, skipNullOrDefault, options);
        WriteProperty(writer, nameof(BlockOverride.GasLimit), value.GasLimit, skipNullOrDefault, options);
        WriteProperty(writer, nameof(BlockOverride.FeeRecipient), value.FeeRecipient, skipNullOrDefault, options);
        WriteProperty(writer, nameof(BlockOverride.BaseFeePerGas), value.BaseFeePerGas, skipNullOrDefault, options);
        WriteProperty(writer, nameof(BlockOverride.BlobBaseFee), value.BlobBaseFee, skipNullOrDefault, options);
        WriteProperty(writer, nameof(BlockOverride.Withdrawals), value.Withdrawals, skipNullOrDefault, options);
        WriteProperty(writer, nameof(BlockOverride.BeaconRoot), value.BeaconRoot, skipNullOrDefault, options);
        writer.WriteEndObject();
    }

    private static void WriteProperty<TValue>(Utf8JsonWriter writer, string name, TValue value, bool skipNullOrDefault, JsonSerializerOptions options)
    {
        if (value is null && skipNullOrDefault) return;

        writer.WritePropertyName(options.PropertyNamingPolicy?.ConvertName(name) ?? name);
        TypeInfoJsonSerializer.Serialize(writer, value, options);
    }
}
