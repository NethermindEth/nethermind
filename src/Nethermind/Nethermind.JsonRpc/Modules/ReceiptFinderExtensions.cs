// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Evm;
using Nethermind.Int256;

namespace Nethermind.JsonRpc.Modules
{
    public static class ReceiptFinderExtensions
    {
        public static SearchResult<Hash256> SearchForReceiptBlockHash(this IReceiptFinder receiptFinder, Hash256 txHash)
        {
            Hash256? blockHash = receiptFinder.FindBlockHash(txHash);
            return blockHash is null
                ? new SearchResult<Hash256>($"{txHash} receipt could not be found", ErrorCodes.ResourceNotFound)
                : new SearchResult<Hash256>(blockHash);
        }

        public static ResultWrapper<IEnumerable<ReceiptForRpc>?> GetBlockReceipts(this IReceiptFinder receiptFinder, BlockParameter blockParameter, IBlockFinder blockFinder, ISpecProvider specProvider)
        {
            SearchResult<Block> searchResult = blockFinder.SearchForBlock(blockParameter);
            return searchResult.IsError
                ? ResultWrapper<IEnumerable<ReceiptForRpc>?>.Success(null)
                : receiptFinder.GetBlockReceipts(searchResult.Object!, blockFinder, specProvider);
        }

        internal static ResultWrapper<IEnumerable<ReceiptForRpc>?> GetBlockReceipts(this IReceiptFinder receiptFinder, Block block, IBlockFinder blockFinder, ISpecProvider specProvider, ulong? blockTimestampMs = null)
        {
            Transaction[] transactions = block.Transactions;
            TxReceipt[] receipts = receiptFinder.Get(block);
            if (receipts.Length != transactions.Length)
            {
                return EthRpcModule.GetMissingReceiptsResult(blockFinder, block);
            }

            IReleaseSpec spec = specProvider.GetSpec(block.Header);
            // EIP-8116: logIndex counts within the receipt.
            return new DirectBlockReceiptsResult(block, receipts, spec, spec.IsEip8116Enabled, blockTimestampMs);
        }

        /// <summary>Builds the RPC receipts of <paramref name="block"/> from its stored <paramref name="receipts"/>.</summary>
        internal static ReceiptsForRpc<ReceiptForRpc> CreateReceiptsForRpc(Block block, TxReceipt[] receipts, IReleaseSpec spec, bool logIndexPerReceipt, ulong? blockTimestampMs)
        {
            UInt256? feePerBlobGas = null;
            return new(receipts, block.Transactions, logIndexPerReceipt, (target, receipt, transaction, logIndexStart) =>
                target.Populate(transaction.Hash!, receipt, block.Timestamp, transaction.GetGasInfo(spec, block.Header, ref feePerBlobGas), logIndexStart, blockTimestampMs));
        }
    }
}
