// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.FlatFiles;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Blockchain.Receipts;

/// <summary>Adds the transaction hashes of the block to compact receipts that lack them as they move to the flat file store.</summary>
/// <remarks>The database receives the same rewrite from the receipt hashes migration, which does not reach the flat file store.</remarks>
public sealed class ReceiptTxHashesConverter(Lazy<IBlockStore> blockStore) : IFlatFileValueConverter
{
    public void Write(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, IFlatFileWriter writer)
    {
        if (!ReceiptArrayStorageDecoder.IsCompactEncodingWithoutTxHashes(value)
            || blockStore.Value.GetReceiptRecoveryBlock(blockNumber, new Hash256(blockHash)) is not { } block)
        {
            writer.Write(value);
            return;
        }

        byte[]? buffer = null;
        try
        {
            int txHashesLength = block.TransactionCount * Hash256.Size;
            int convertedLength = ReceiptArrayStorageDecoder.GetLengthWithTxHashes(value.Length, txHashesLength);
            buffer = ArrayPool<byte>.Shared.Rent(convertedLength);
            Span<byte> converted = buffer.AsSpan(0, convertedLength);
            Span<byte> txHashes = ReceiptArrayStorageDecoder.AddTxHashes(value, txHashesLength, converted);
            for (int i = 0; i < block.TransactionCount; i++)
            {
                block.GetNextTransactionValueHash().Bytes.CopyTo(txHashes[(i * Hash256.Size)..]);
            }

            writer.Write(converted);
        }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
            block.Dispose();
        }
    }
}
