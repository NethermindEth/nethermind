// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Receipts
{
    public interface IReceiptMigrationStore : IReceiptStorage
    {
        TxReceipt?[] GetForMigration(ulong blockNumber, Hash256 blockHash) => Get(blockHash, recover: false);

        /// <returns>Whether the insert indexed the block's transactions.</returns>
        bool InsertForMigration(Block block, TxReceipt[] receipts);
        ulong MigratedBlockNumber { get; set; }

        /// <summary>Indexes the transactions of <paramref name="block"/> as canonical when <see cref="IReceiptConfig.TxLookupLimit"/> allows it.</summary>
        /// <remarks>Stores and removes nothing else, so a refusal leaves <see cref="IReceiptStorage.LowestIndexedTxBlockNumber"/> as it is.</remarks>
        /// <returns>False if the index policy refused the block.</returns>
        bool EnsureCanonical(Block block);

        /// <summary>Publishes a contiguous range rebuilt by an unlimited migration if the old floor still applies.</summary>
        void RecordReindexedRange(ulong from, ulong previousFloor);

        /// <summary>Deletes migrated transaction-index entries while keeping implementation-specific caches coherent.</summary>
        /// <param name="blockNumber">The number of the block the transactions are in.</param>
        /// <param name="transactionHashes">The transaction hashes whose index entries should be deleted.</param>
        void DeleteTransactionIndexForMigration(ulong blockNumber, ReadOnlySpan<Hash256> transactionHashes);
    }
}
