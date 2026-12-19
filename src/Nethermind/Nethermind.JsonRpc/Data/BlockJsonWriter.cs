// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Specs;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Data;

/// <summary>Writes blocks and transactions as their RPC models are written, straight from the core objects.</summary>
/// <remarks>Only valid where <see cref="DirectJson.CanWrite"/> holds; every value is written as its default converter writes it.</remarks>
internal static class BlockJsonWriter
{
    /// <summary>Writes <paramref name="block"/> as the <see cref="BlockForRpc"/> the default factory builds for it.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="block">The block.</param>
    /// <param name="specProvider">The chain's specs.</param>
    /// <param name="timestampMs">The block's millisecond timestamp, when the chain has one.</param>
    /// <param name="fullTransactions">Whether to write the transaction objects rather than their hashes.</param>
    /// <param name="transactionHashes">The hashes to write instead of those of the block's transactions, which it then lacks.</param>
    public static void WriteBlock(Utf8JsonWriter writer, Block block, ISpecProvider specProvider, ulong? timestampMs, bool fullTransactions, ValueHash256[]? transactionHashes = null)
    {
        BlockHeader header = block.Header;
        IReleaseSpec spec = specProvider.GetSpec(header);

        writer.WriteStartObject();
        writer.WritePropertyName(RpcPropertyNames.Difficulty);
        HexWriter.WriteUInt256HexRawValue(writer, header.Difficulty);
        WriteBytesIfNotNull(writer, RpcPropertyNames.ExtraData, header.ExtraData);
        writer.WritePropertyName(RpcPropertyNames.GasLimit);
        WriteULong(writer, header.GasLimit);
        writer.WritePropertyName(RpcPropertyNames.GasUsed);
        WriteULong(writer, header.GasUsed);
        writer.WritePropertyName(RpcPropertyNames.Hash);
        WriteHash(writer, header.Hash);
        writer.WritePropertyName(RpcPropertyNames.LogsBloom);
        if (header.Bloom is { } bloom) WriteBytes(writer, bloom.ReadOnlyBytes);
        else writer.WriteNullValue();
        writer.WritePropertyName(RpcPropertyNames.Miner);
        WriteAddress(writer, header.Beneficiary);
        WriteHashIfNotNull(writer, RpcPropertyNames.MixHash, header.MixHash);
        writer.WritePropertyName(RpcPropertyNames.Nonce);
        WriteNonce(writer, header.Nonce);
        writer.WritePropertyName(RpcPropertyNames.Number);
        WriteULong(writer, header.Number);
        WriteHashIfNotNull(writer, RpcPropertyNames.ParentHash, header.ParentHash);
        WriteHashIfNotNull(writer, RpcPropertyNames.ReceiptsRoot, header.ReceiptsRoot);
        WriteHashIfNotNull(writer, RpcPropertyNames.Sha3Uncles, header.UnclesHash);
        writer.WritePropertyName(RpcPropertyNames.Size);
        WriteLong(writer, BlockForRpc.GetSize(block));
        WriteHashIfNotNull(writer, RpcPropertyNames.StateRoot, header.StateRoot);

        // As BlockForRpc: only a chain that never merges reports the total difficulty.
        if (specProvider.MergeBlockNumber is null && specProvider.TerminalTotalDifficulty is null && header.TotalDifficulty is { } totalDifficulty)
        {
            writer.WritePropertyName(RpcPropertyNames.TotalDifficulty);
            HexWriter.WriteUInt256HexRawValue(writer, totalDifficulty);
        }

        writer.WritePropertyName(RpcPropertyNames.Timestamp);
        HexWriter.WriteUInt256HexRawValue(writer, header.Timestamp);
        WriteULongIfNotNull(writer, RpcPropertyNames.TimestampMs, timestampMs);

        if (spec.IsEip1559Enabled)
        {
            writer.WritePropertyName(RpcPropertyNames.BaseFeePerGas);
            HexWriter.WriteUInt256HexRawValue(writer, header.BaseFeePerGas);
        }

        writer.WritePropertyName(RpcPropertyNames.Transactions);
        if (transactionHashes is not null)
        {
            writer.WriteStartArray();
            foreach (ValueHash256 hash in transactionHashes)
            {
                HexWriter.WriteFixed32HexRawValue(writer, hash.Bytes);
            }

            writer.WriteEndArray();
        }
        else if (fullTransactions)
        {
            WriteTransactions(writer, block, specProvider.ChainId, spec, timestampMs);
        }
        else
        {
            writer.WriteStartArray();
            foreach (Transaction transaction in block.Transactions)
            {
                WriteHash(writer, transaction.Hash);
            }

            writer.WriteEndArray();
        }

        WriteHashIfNotNull(writer, RpcPropertyNames.TransactionsRoot, header.TxRoot);
        writer.WritePropertyName(RpcPropertyNames.Uncles);
        writer.WriteStartArray();
        foreach (BlockHeader uncle in block.Uncles)
        {
            WriteHash(writer, uncle.Hash);
        }

        writer.WriteEndArray();

        if (block.Withdrawals is { } withdrawals)
        {
            writer.WritePropertyName(RpcPropertyNames.Withdrawals);
            WriteWithdrawals(writer, withdrawals);
        }

        WriteHashIfNotNull(writer, RpcPropertyNames.WithdrawalsRoot, header.WithdrawalsRoot);
        if (spec.IsEip4844Enabled)
        {
            WriteULongIfNotNull(writer, RpcPropertyNames.BlobGasUsed, header.BlobGasUsed);
            WriteULongIfNotNull(writer, RpcPropertyNames.ExcessBlobGas, header.ExcessBlobGas);
        }

        if (spec.IsEip4788Enabled)
        {
            WriteHashIfNotNull(writer, RpcPropertyNames.ParentBeaconBlockRoot, header.ParentBeaconBlockRoot);
        }

        WriteHashIfNotNull(writer, RpcPropertyNames.RequestsHash, header.RequestsHash);
        WriteHashIfNotNull(writer, RpcPropertyNames.BlockAccessListHash, header.BlockAccessListHash);
        if (spec.IsEip7843Enabled)
        {
            WriteULongIfNotNull(writer, RpcPropertyNames.SlotNumber, header.SlotNumber);
        }

        writer.WriteEndObject();
    }

    private static void WriteTransactions(Utf8JsonWriter writer, Block block, ulong chainId, IReleaseSpec spec, ulong? timestampMs)
    {
        Transaction[] transactions = block.Transactions;
        BlockHeader header = block.Header;
        writer.WriteStartArray();
        for (int i = 0; i < transactions.Length; i++)
        {
            TransactionForRpcContext context = new(chainId, header.Hash!, header.Number, i, header.Timestamp, header.BaseFeePerGas, spec,
                excessBlobGas: header.ExcessBlobGas, blockTimestampMs: timestampMs);
            WriteTransaction(writer, transactions[i], in context);
        }

        writer.WriteEndArray();
    }

    private static void WriteWithdrawals(Utf8JsonWriter writer, Withdrawal[] withdrawals)
    {
        writer.WriteStartArray();
        foreach (Withdrawal? withdrawal in withdrawals)
        {
            if (withdrawal is null)
            {
                writer.WriteNullValue();
                continue;
            }

            writer.WriteStartObject();
            writer.WritePropertyName(RpcPropertyNames.Index);
            WriteULong(writer, withdrawal.Index);
            writer.WritePropertyName(RpcPropertyNames.ValidatorIndex);
            WriteULong(writer, withdrawal.ValidatorIndex);
            if (withdrawal.Address is { } address)
            {
                writer.WritePropertyName(RpcPropertyNames.Address);
                WriteBytes(writer, address.Bytes);
            }

            writer.WritePropertyName(RpcPropertyNames.Amount);
            WriteULong(writer, withdrawal.AmountInGwei);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>Whether <see cref="WriteTransaction"/> writes <paramref name="type"/> by hand rather than through its RPC model.</summary>
    internal static bool IsWrittenDirectly(TxType type)
    {
        Type? registered = TransactionForRpc.TransactionJsonConverter.GetRegisteredType(type);
        return type switch
        {
            TxType.Legacy => registered == typeof(LegacyTransactionForRpc),
            TxType.AccessList => registered == typeof(AccessListTransactionForRpc),
            TxType.EIP1559 => registered == typeof(EIP1559TransactionForRpc),
            TxType.Blob => registered == typeof(BlobTransactionForRpc),
            TxType.SetCode => registered == typeof(SetCodeTransactionForRpc),
            _ => false
        };
    }

    /// <summary>Writes <paramref name="transaction"/> as <see cref="TransactionForRpc.FromTransaction"/> builds it, without a blob sidecar.</summary>
    /// <exception cref="ArgumentException">No RPC type is registered for the transaction's type.</exception>
    public static void WriteTransaction(Utf8JsonWriter writer, Transaction transaction, in TransactionForRpcContext context)
    {
        TxType type = transaction.Type;
        if (!IsWrittenDirectly(type))
        {
            // Types other assemblies register, or that are not written by hand, go through their RPC model.
            TypeInfoJsonSerializer.Serialize(writer, TransactionForRpc.FromTransaction(transaction, context), EthereumJsonSerializer.JsonOptions);
            return;
        }

        Signature? signature = transaction.Signature;
        writer.WriteStartObject();
        writer.WritePropertyName(RpcPropertyNames.Type);
        WriteTxType(writer, type);

        UInt256 gasPrice = transaction.GasPrice;
        if (type != TxType.Legacy)
        {
            if (type == TxType.Blob)
            {
                writer.WritePropertyName(RpcPropertyNames.MaxFeePerBlobGas);
                HexWriter.WriteUInt256HexRawValue(writer, transaction.MaxFeePerBlobGas ?? UInt256.Zero);
                writer.WritePropertyName(RpcPropertyNames.BlobVersionedHashes);
                WriteByteArrays(writer, transaction.BlobVersionedHashes);
            }
            else if (type == TxType.SetCode)
            {
                writer.WritePropertyName(RpcPropertyNames.AuthorizationList);
                WriteAuthorizationList(writer, transaction.AuthorizationList);
            }

            if (type != TxType.AccessList)
            {
                writer.WritePropertyName(RpcPropertyNames.MaxPriorityFeePerGas);
                HexWriter.WriteUInt256HexRawValue(writer, transaction.MaxPriorityFeePerGas);
                writer.WritePropertyName(RpcPropertyNames.MaxFeePerGas);
                HexWriter.WriteUInt256HexRawValue(writer, transaction.MaxFeePerGas);
                gasPrice = context.BaseFee is { } baseFee
                    ? transaction.CalculateEffectiveGasPrice(eip1559Enabled: true, baseFee)
                    : transaction.MaxFeePerGas;
            }

            writer.WritePropertyName(RpcPropertyNames.AccessList);
            WriteAccessList(writer, transaction.AccessList);
            writer.WritePropertyName(RpcPropertyNames.YParity);
            WriteULong(writer, signature?.RecoveryId ?? 0);
            writer.WritePropertyName(RpcPropertyNames.ChainId);
            WriteULong(writer, transaction.ChainId ?? context.ChainId ?? BlockchainIds.Mainnet);
        }

        writer.WritePropertyName(RpcPropertyNames.Nonce);
        WriteULong(writer, transaction.Nonce);
        writer.WritePropertyName(RpcPropertyNames.To);
        WriteAddress(writer, transaction.To);
        writer.WritePropertyName(RpcPropertyNames.From);
        WriteAddress(writer, transaction.SenderAddress);
        writer.WritePropertyName(RpcPropertyNames.Value);
        HexWriter.WriteUInt256HexRawValue(writer, transaction.Value);
        writer.WritePropertyName(RpcPropertyNames.Input);
        WriteBytes(writer, transaction.Data.Span);
        writer.WritePropertyName(RpcPropertyNames.GasPrice);
        HexWriter.WriteUInt256HexRawValue(writer, gasPrice);

        if (type == TxType.Legacy)
        {
            ulong? chainId = signature is null ? transaction.ChainId : transaction.ChainId ?? signature.ChainId;
            WriteULongIfNotNull(writer, RpcPropertyNames.ChainId, chainId);
            writer.WritePropertyName(RpcPropertyNames.V);
            WriteULong(writer, signature?.V ?? 0);
        }
        else
        {
            writer.WritePropertyName(RpcPropertyNames.V);
            WriteULong(writer, signature?.RecoveryId ?? 0);
        }

        writer.WritePropertyName(RpcPropertyNames.R);
        WriteSignatureWord(writer, signature is null ? default : signature.RAsSpan);
        writer.WritePropertyName(RpcPropertyNames.S);
        WriteSignatureWord(writer, signature is null ? default : signature.SAsSpan);

        writer.WritePropertyName(RpcPropertyNames.Hash);
        WriteHash(writer, transaction.Hash);
        writer.WritePropertyName(RpcPropertyNames.TransactionIndex);
        if (context.TxIndex is { } index) WriteLong(writer, index);
        else writer.WriteNullValue();
        writer.WritePropertyName(RpcPropertyNames.BlockHash);
        WriteHash(writer, context.BlockHash);
        writer.WritePropertyName(RpcPropertyNames.BlockNumber);
        WriteULongOrNull(writer, context.BlockNumber);
        writer.WritePropertyName(RpcPropertyNames.BlockTimestamp);
        WriteULongOrNull(writer, context.BlockTimestamp);
        WriteULongIfNotNull(writer, RpcPropertyNames.BlockTimestampMs, context.BlockTimestampMs);
        writer.WritePropertyName(RpcPropertyNames.Gas);
        WriteULong(writer, transaction.GasLimit);
        writer.WriteEndObject();
    }

    private static void WriteAccessList(Utf8JsonWriter writer, AccessList? accessList)
    {
        writer.WriteStartArray();
        if (accessList is not null)
        {
            foreach ((Address address, AccessList.StorageKeysEnumerable storageKeys) in accessList)
            {
                writer.WriteStartObject();
                writer.WritePropertyName(RpcPropertyNames.Address);
                WriteBytes(writer, address.Bytes);
                writer.WritePropertyName(RpcPropertyNames.StorageKeys);
                writer.WriteStartArray();
                foreach (UInt256 key in storageKeys)
                {
                    HexWriter.WriteUInt256HexRawValue(writer, key, zeroPadded: true);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteAuthorizationList(Utf8JsonWriter writer, AuthorizationTuple[]? authorizations)
    {
        writer.WriteStartArray();
        if (authorizations is not null)
        {
            foreach (AuthorizationTuple tuple in authorizations)
            {
                Signature signature = tuple.AuthoritySignature;
                writer.WriteStartObject();
                writer.WritePropertyName(RpcPropertyNames.ChainId);
                HexWriter.WriteUInt256HexRawValue(writer, tuple.ChainId);
                writer.WritePropertyName(RpcPropertyNames.Nonce);
                WriteULong(writer, tuple.Nonce);
                if (tuple.CodeAddress is { } address)
                {
                    writer.WritePropertyName(RpcPropertyNames.Address);
                    WriteBytes(writer, address.Bytes);
                }

                writer.WritePropertyName(RpcPropertyNames.YParity);
                WriteULong(writer, signature.V - Signature.VOffset);
                writer.WritePropertyName(RpcPropertyNames.S);
                WriteSignatureWord(writer, signature.SAsSpan);
                writer.WritePropertyName(RpcPropertyNames.R);
                WriteSignatureWord(writer, signature.RAsSpan);
                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteByteArrays(Utf8JsonWriter writer, byte[]?[]? arrays)
    {
        writer.WriteStartArray();
        if (arrays is not null)
        {
            foreach (byte[]? bytes in arrays)
            {
                if (bytes is null) writer.WriteNullValue();
                else WriteBytes(writer, bytes);
            }
        }

        writer.WriteEndArray();
    }

    /// <summary>Writes a 32-byte big-endian signature word as the <see cref="UInt256"/> quantity it is read as.</summary>
    private static void WriteSignatureWord(Utf8JsonWriter writer, ReadOnlySpan<byte> word) =>
        HexWriter.WriteUInt256HexRawValue(writer, word.IsEmpty ? UInt256.Zero : new UInt256(word, isBigEndian: true));

    internal static void WriteTxType(Utf8JsonWriter writer, TxType type)
    {
        if (type == TxType.Legacy)
        {
            writer.WriteRawValue("\"0x0\""u8, skipInputValidation: true);
            return;
        }

        byte value = (byte)type;
        ByteArrayConverter.Convert(writer, MemoryMarshal.CreateReadOnlySpan(ref value, 1), skipLeadingZeros: true);
    }

    [SkipLocalsInit]
    private static void WriteNonce(Utf8JsonWriter writer, ulong nonce)
    {
        Span<char> chars = stackalloc char[18];
        chars[0] = '0';
        chars[1] = 'x';
        nonce.TryFormat(chars[2..], out _, "x16");
        writer.WriteStringValue(chars);
    }

    internal static void WriteHash(Utf8JsonWriter writer, Hash256? hash)
    {
        if (hash is null) writer.WriteNullValue();
        else HexWriter.WriteFixed32HexRawValue(writer, hash.Bytes);
    }

    internal static void WriteHashIfNotNull(Utf8JsonWriter writer, JsonEncodedText name, Hash256? hash)
    {
        if (hash is null) return;

        writer.WritePropertyName(name);
        HexWriter.WriteFixed32HexRawValue(writer, hash.Bytes);
    }

    internal static void WriteAddress(Utf8JsonWriter writer, Address? address)
    {
        if (address is null) writer.WriteNullValue();
        else WriteBytes(writer, address.Bytes);
    }

    internal static void WriteBytes(Utf8JsonWriter writer, ReadOnlySpan<byte> bytes) =>
        ByteArrayConverter.Convert(writer, bytes, skipLeadingZeros: false);

    private static void WriteBytesIfNotNull(Utf8JsonWriter writer, JsonEncodedText name, byte[]? bytes)
    {
        if (bytes is null) return;

        writer.WritePropertyName(name);
        WriteBytes(writer, bytes);
    }

    internal static void WriteULong(Utf8JsonWriter writer, ulong value) => HexWriter.WriteUlongHexStringValue(writer, value);

    internal static void WriteLong(Utf8JsonWriter writer, long value) => HexWriter.WriteUlongHexStringValue(writer, unchecked((ulong)value));

    internal static void WriteULongOrNull(Utf8JsonWriter writer, ulong? value)
    {
        if (value is { } v) WriteULong(writer, v);
        else writer.WriteNullValue();
    }

    internal static void WriteULongIfNotNull(Utf8JsonWriter writer, JsonEncodedText name, ulong? value)
    {
        if (value is not { } v) return;

        writer.WritePropertyName(name);
        WriteULong(writer, v);
    }
}
