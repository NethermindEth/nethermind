// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.FlatFiles;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Receipts;

public class ReceiptTxHashesConverterTests
{
    public enum Encoding { CompactWithoutTxHashes, CompactWithTxHashes, Full }

    [TestCase(Encoding.CompactWithoutTxHashes, true, Encoding.CompactWithTxHashes)]
    [TestCase(Encoding.CompactWithoutTxHashes, false, Encoding.CompactWithoutTxHashes)]
    [TestCase(Encoding.CompactWithTxHashes, true, Encoding.CompactWithTxHashes)]
    [TestCase(Encoding.Full, true, Encoding.Full)]
    public void Adds_transaction_hashes_to_compact_receipts_without_them(Encoding stored, bool bodyStored, Encoding expected)
    {
        Block block = Build.A.Block.WithNumber(1)
            .WithTransactions(Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject, Build.A.Transaction.WithNonce(2).SignedAndResolved().TestObject)
            .TestObject;
        BlockStore blockStore = TestTieredBlockDataStore.BlockStoreOver(new MemDb());
        if (bodyStored) blockStore.Insert(block);
        CollectingWriter writer = new();

        new ReceiptTxHashesConverter(new Lazy<IBlockStore>(blockStore)).Write(block.Number, block.Hash!, Encode(block, stored), writer);

        Assert.That(writer.Payload, Is.EqualTo(Encode(block, expected)));
    }

    private static byte[] Encode(Block block, Encoding encoding)
    {
        TxReceipt[] receipts = block.Transactions
            .Select(tx => Build.A.Receipt.WithAllFieldsFilled.WithTransactionHash(encoding == Encoding.CompactWithoutTxHashes ? null : tx.Hash).WithCalculatedBloom().TestObject)
            .ToArray();
        ReceiptArrayStorageDecoder decoder = encoding == Encoding.Full ? new(compactEncoding: false) : new(compactEncoding: true);
        return decoder.Encode(receipts, RlpBehaviors.Storage);
    }

    private sealed class CollectingWriter : IFlatFileWriter
    {
        public byte[] Payload { get; private set; } = [];

        public void Write(ReadOnlySpan<byte> payload) => Payload = [.. Payload, .. payload];

        public void Commit(in ValueHash256 blockHash) { }

        public void Dispose() { }
    }
}
