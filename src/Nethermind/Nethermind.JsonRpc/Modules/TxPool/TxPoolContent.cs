// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Serialization.Json;
using Nethermind.TxPool;

namespace Nethermind.JsonRpc.Modules.TxPool
{
    /// <summary>Response model for <c>txpool_content</c>, written straight from the pool snapshot as each transaction is reached.</summary>
    [JsonConverter(typeof(TxPoolContentConverter))]
    public class TxPoolContent(TxPoolInfo info, TransactionForRpcContext extraData)
    {
        internal TxPoolInfo Info { get; } = info;
        internal TransactionForRpcContext ExtraData { get; } = extraData;
    }

    internal sealed class TxPoolContentConverter : JsonConverter<TxPoolContent>
    {
        private static readonly TxPoolTxKeyConverter KeyConverter = new();

        public override TxPoolContent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException($"{nameof(TxPoolContentConverter)} is serialize-only");

        public override void Write(Utf8JsonWriter writer, TxPoolContent value, JsonSerializerOptions options)
        {
            TransactionForRpcContext extraData = value.ExtraData;
            writer.WriteStartObject();
            writer.WritePropertyName("pending"u8);
            WriteByAddress(writer, value.Info.Pending, extraData, options);
            writer.WritePropertyName("queued"u8);
            WriteByAddress(writer, value.Info.Queued, extraData, options);
            writer.WriteEndObject();
        }

        private static void WriteByAddress(
            Utf8JsonWriter writer,
            Dictionary<AddressAsKey, IDictionary<TxPoolTxKey, Transaction>> source,
            in TransactionForRpcContext extraData,
            JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            Span<char> address = stackalloc char[2 + 2 * Address.Size];
            foreach (KeyValuePair<AddressAsKey, IDictionary<TxPoolTxKey, Transaction>> byAddress in source)
            {
                byAddress.Key.Value.Bytes.OutputBytesToCharHexWithEip55Checksum(address, withZeroX: true);
                writer.WritePropertyName(address);
                writer.WriteStartObject();
                foreach (KeyValuePair<TxPoolTxKey, Transaction> kv in byAddress.Value)
                {
                    KeyConverter.WriteAsPropertyName(writer, kv.Key, options);
                    TypeInfoJsonSerializer.Serialize(writer, TransactionForRpc.FromTransaction(kv.Value, extraData), options);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
    }
}
