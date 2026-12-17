// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Data;

/// <summary>Writes receipts as <see cref="ReceiptForRpc"/> is written, straight from the stored receipts.</summary>
/// <remarks>Only valid where <see cref="DirectJson.CanWrite"/> holds.</remarks>
internal static class ReceiptJsonWriter
{
    /// <summary>Writes the <see cref="ReceiptForRpc"/> the same arguments build.</summary>
    public static void WriteReceipt(Utf8JsonWriter writer, Hash256 txHash, TxReceipt receipt, ulong blockTimestamp, TxGasInfo gasInfo, int logIndexStart, ulong? blockTimestampMs)
    {
        if (receipt.TxType == TxType.FrameTx)
        {
            // Frame receipts carry nested frame results; they go through their RPC model.
            TypeInfoJsonSerializer.Serialize(writer, new ReceiptForRpc(txHash, receipt, blockTimestamp, gasInfo, logIndexStart, blockTimestampMs), EthereumJsonSerializer.JsonOptions);
            return;
        }

        writer.WriteStartObject();
        BlockJsonWriter.WriteHashIfNotNull(writer, RpcPropertyNames.TransactionHash, txHash);
        writer.WritePropertyName(RpcPropertyNames.TransactionIndex);
        BlockJsonWriter.WriteLong(writer, receipt.Index);
        BlockJsonWriter.WriteHashIfNotNull(writer, RpcPropertyNames.BlockHash, receipt.BlockHash);
        writer.WritePropertyName(RpcPropertyNames.BlockNumber);
        BlockJsonWriter.WriteULong(writer, receipt.BlockNumber);
        writer.WritePropertyName(RpcPropertyNames.CumulativeGasUsed);
        BlockJsonWriter.WriteULong(writer, receipt.GasUsedTotal);
        writer.WritePropertyName(RpcPropertyNames.GasUsed);
        BlockJsonWriter.WriteULong(writer, receipt.GasUsed);
        BlockJsonWriter.WriteULongIfNotNull(writer, RpcPropertyNames.BlobGasUsed, gasInfo.BlobGasUsed);
        if (gasInfo.BlobGasPrice is { } blobGasPrice)
        {
            writer.WritePropertyName(RpcPropertyNames.BlobGasPrice);
            HexWriter.WriteUInt256HexRawValue(writer, blobGasPrice);
        }

        writer.WritePropertyName(RpcPropertyNames.EffectiveGasPrice);
        HexWriter.WriteUInt256HexRawValue(writer, gasInfo.EffectiveGasPrice ?? receipt.EffectiveGasPrice);
        if (receipt.Sender is { } sender)
        {
            writer.WritePropertyName(RpcPropertyNames.From);
            BlockJsonWriter.WriteBytes(writer, sender.Bytes);
        }

        writer.WritePropertyName(RpcPropertyNames.To);
        BlockJsonWriter.WriteAddress(writer, receipt.Recipient);
        writer.WritePropertyName(RpcPropertyNames.ContractAddress);
        BlockJsonWriter.WriteAddress(writer, receipt.ContractAddress);
        writer.WritePropertyName(RpcPropertyNames.Logs);
        WriteLogs(writer, receipt, blockTimestamp, blockTimestampMs, logIndexStart);
        if (receipt.Bloom is { } bloom)
        {
            writer.WritePropertyName(RpcPropertyNames.LogsBloom);
            BlockJsonWriter.WriteBytes(writer, bloom.ReadOnlyBytes);
        }

        if (receipt.PostTransactionState is { } root)
        {
            writer.WritePropertyName(RpcPropertyNames.Root);
            HexWriter.WriteFixed32HexRawValue(writer, root.Bytes);
        }
        else
        {
            writer.WritePropertyName(RpcPropertyNames.Status);
            BlockJsonWriter.WriteLong(writer, receipt.StatusCode);
        }

        writer.WritePropertyName(RpcPropertyNames.Type);
        BlockJsonWriter.WriteTxType(writer, receipt.TxType);
        writer.WriteEndObject();
    }

    private static void WriteLogs(Utf8JsonWriter writer, TxReceipt receipt, ulong blockTimestamp, ulong? blockTimestampMs, int logIndexStart)
    {
        writer.WriteStartArray();
        LogEntry[]? logs = receipt.Logs;
        if (logs is not null)
        {
            Hash256? txHash = receipt.TxHash;
            Hash256? blockHash = receipt.BlockHash;
            for (int i = 0; i < logs.Length; i++)
            {
                LogEntry log = logs[i];
                writer.WriteStartObject();
                writer.WriteBoolean(RpcPropertyNames.Removed, false);
                writer.WritePropertyName(RpcPropertyNames.LogIndex);
                BlockJsonWriter.WriteLong(writer, logIndexStart + i);
                writer.WritePropertyName(RpcPropertyNames.TransactionIndex);
                BlockJsonWriter.WriteLong(writer, receipt.Index);
                BlockJsonWriter.WriteHashIfNotNull(writer, RpcPropertyNames.TransactionHash, txHash);
                BlockJsonWriter.WriteHashIfNotNull(writer, RpcPropertyNames.BlockHash, blockHash);
                writer.WritePropertyName(RpcPropertyNames.BlockNumber);
                BlockJsonWriter.WriteULong(writer, receipt.BlockNumber);
                writer.WritePropertyName(RpcPropertyNames.BlockTimestamp);
                BlockJsonWriter.WriteULong(writer, blockTimestamp);
                BlockJsonWriter.WriteULongIfNotNull(writer, RpcPropertyNames.BlockTimestampMs, blockTimestampMs);
                if (log.Address is { } address)
                {
                    writer.WritePropertyName(RpcPropertyNames.Address);
                    BlockJsonWriter.WriteBytes(writer, address.Bytes);
                }

                if (log.Data is { } data)
                {
                    writer.WritePropertyName(RpcPropertyNames.Data);
                    BlockJsonWriter.WriteBytes(writer, data);
                }

                if (log.Topics is { } topics)
                {
                    writer.WritePropertyName(RpcPropertyNames.Topics);
                    writer.WriteStartArray();
                    foreach (Hash256? topic in topics)
                    {
                        BlockJsonWriter.WriteHash(writer, topic);
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
    }
}
