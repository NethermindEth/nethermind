// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Data;

[JsonConverter(typeof(TransactionForRpcWithTraceTypesConverter))]
public class TransactionForRpcWithTraceTypes
{
    public TransactionForRpc Transaction { get; set; } = null!;
    public string[]? TraceTypes { get; set; }

    internal class TransactionForRpcWithTraceTypesConverter : JsonConverter<TransactionForRpcWithTraceTypes>
    {
        public override TransactionForRpcWithTraceTypes? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            TransactionForRpcWithTraceTypes value = new();

            if (reader.TokenType != JsonTokenType.StartArray)
            {
                throw new JsonException($"Expected array but got {reader.TokenType}");
            }

            reader.Read();

            value.Transaction = TypeInfoJsonSerializer.Deserialize<TransactionForRpc>(ref reader, options)
                ?? throw new JsonException("The trace call transaction must not be null.");
            reader.Read();
            value.TraceTypes = TypeInfoJsonSerializer.Deserialize<string[]>(ref reader, options);

            reader.Read();

            return value;
        }

        public override void Write(Utf8JsonWriter writer, TransactionForRpcWithTraceTypes value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }
}
