// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json;
using System.Text.Json.Serialization;

using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Serialization.Json;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom;

public class GethLikeCustomTraceConverter : JsonConverter<GethLikeCustomTrace>
{
    public override void Write(Utf8JsonWriter writer, GethLikeCustomTrace value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        if (value is NativeFlatCallTracer.SimulatedFrames frames)
        {
            frames.WriteTo(writer);
            return;
        }

        NumberConversion previousValue = ForcedNumberConversion.Value;
        ForcedNumberConversion.Value = NumberConversion.Raw;
        try
        {
            TypeInfoJsonSerializer.Serialize(writer, value.Value, options);
        }
        finally
        {
            ForcedNumberConversion.Value = previousValue;
        }
    }

    public override GethLikeCustomTrace? Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException();
}
