// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.TxPool;

namespace Nethermind.JsonRpc.Modules.TxPool
{
    /// <summary>Response model for <c>txpool_inspect</c>, written straight from the pool snapshot as each transaction is reached.</summary>
    [JsonConverter(typeof(TxPoolInspectionConverter))]
    public class TxPoolInspection(TxPoolInfo info, IReleaseSpec? pendingSpec)
    {
        internal TxPoolInfo Info { get; } = info;
        internal IReleaseSpec? PendingSpec { get; } = pendingSpec;
    }

    internal sealed class TxPoolInspectionConverter : JsonConverter<TxPoolInspection>
    {
        private const int PrefixedAddressLength = 2 + 2 * Address.Size;
        private static readonly TxPoolTxKeyConverter KeyConverter = new();

        public override TxPoolInspection Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException($"{nameof(TxPoolInspectionConverter)} is serialize-only");

        public override void Write(Utf8JsonWriter writer, TxPoolInspection value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WritePropertyName("pending"u8);
            WriteByAddress(writer, value.Info.Pending, value.PendingSpec, options);
            writer.WritePropertyName("queued"u8);
            WriteByAddress(writer, value.Info.Queued, value.PendingSpec, options);
            writer.WriteEndObject();
        }

        private static void WriteByAddress(
            Utf8JsonWriter writer,
            Dictionary<AddressAsKey, IDictionary<TxPoolTxKey, Transaction>> source,
            IReleaseSpec? pendingSpec,
            JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            Span<char> address = stackalloc char[PrefixedAddressLength];
            foreach (KeyValuePair<AddressAsKey, IDictionary<TxPoolTxKey, Transaction>> byAddress in source)
            {
                byAddress.Key.Value.Bytes.OutputBytesToCharHexWithEip55Checksum(address, withZeroX: true);
                writer.WritePropertyName(address);
                writer.WriteStartObject();
                foreach (KeyValuePair<TxPoolTxKey, Transaction> kv in byAddress.Value)
                {
                    KeyConverter.WriteAsPropertyName(writer, kv.Key, options);
                    WriteTransactionSummary(writer, kv.Value, pendingSpec);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }

        private static void WriteTransactionSummary(Utf8JsonWriter writer, Transaction tx, IReleaseSpec? pendingSpec)
        {
            ulong gas = pendingSpec is not null && tx.Frames is not null && FrameTxValidation.TryCalculateGasBudget(tx, pendingSpec, out _, out _, out ulong frameGas)
                ? frameGas
                : tx.GasLimit;
            Span<char> summary = stackalloc char[256]; // 42 address chars, two 78-digit amounts, 20 gas digits and separators.
            int prefixLength;
            if (tx.To is { } recipient)
            {
                prefixLength = PrefixedAddressLength;
                recipient.Bytes.OutputBytesToCharHexWithEip55Checksum(summary[..prefixLength], withZeroX: true);
            }
            else
            {
                const string creation = "contract creation";
                creation.CopyTo(summary);
                prefixLength = creation.Length;
            }
            if (!summary[prefixLength..].TryWrite($": {tx.Value} wei + {gas} gas × {tx.MaxFeePerGas} wei", out int written))
                throw new InvalidOperationException("Transaction summary exceeds its maximum length.");
            writer.WriteStringValue(summary[..(prefixLength + written)]);
        }
    }
}
