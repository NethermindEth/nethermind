// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Blockchain.Receipts
{
    public class FullInfoReceiptFinder(IReceiptStorage receiptStorage, IReceiptsRecovery receiptsRecovery, IBlockFinder blockFinder) : IReceiptFinder
    {
        private readonly IReceiptStorage _receiptStorage = receiptStorage ?? throw new ArgumentNullException(nameof(receiptStorage));
        private readonly IReceiptsRecovery _receiptsRecovery = receiptsRecovery ?? throw new ArgumentNullException(nameof(receiptsRecovery));
        private readonly IBlockFinder _blockFinder = blockFinder ?? throw new ArgumentNullException(nameof(blockFinder));

        public Hash256? FindBlockHash(Hash256 txHash) => _receiptStorage.FindBlockHash(txHash);

        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true)
        {
            TxReceipt[] receipts = _receiptStorage.Get(block);
            if (recover && _receiptsRecovery.TryRecover(block, receipts, recoverSender) == ReceiptsRecoveryResult.NeedReinsert)
            {
                _receiptStorage.Insert(block, receipts);
            }

            return receipts;
        }

        public TxReceipt[] Get(Hash256 blockHash, bool recover = true)
        {
            TxReceipt[] receipts = _receiptStorage.Get(blockHash);

            if (recover && _receiptsRecovery.NeedRecover(receipts, forceRecoverSender: false))
            {
                Block? block = _blockFinder.FindBlock(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
                if (block is not null && _receiptsRecovery.TryRecover(block, receipts, forceRecoverSender: false) == ReceiptsRecoveryResult.NeedReinsert)
                {
                    _receiptStorage.Insert(block, receipts);
                }
            }

            return receipts;
        }

        public bool CanGetReceiptsByHash(ulong blockNumber) => _receiptStorage.CanGetReceiptsByHash(blockNumber);
        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator) => _receiptStorage.TryGetReceiptsIterator(blockNumber, blockHash, out iterator);
        public bool TryAppendNetworkReceipts(BlockHeader header, bool withBloom, ArrayPoolList<byte> destination) =>
            _receiptStorage.TryAppendNetworkReceipts(header, withBloom, destination);
        public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks) => _receiptStorage.Prefetch(blocks);
        public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks, bool prefetchBodies) => _receiptStorage.Prefetch(blocks, prefetchBodies);
        public bool TryGetReceipt(ReceiptRecoveryBlock block, Hash256 txHash, [NotNullWhen(true)] out TxReceipt? receipt, out int txIndex, out int logIndexStart) =>
            _receiptStorage.TryGetReceipt(block, txHash, out receipt, out txIndex, out logIndexStart);
        public int FindTransactionIndex(Block block, Hash256 txHash) => _receiptStorage.FindTransactionIndex(block, txHash);
    }
}
