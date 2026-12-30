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
        void InsertForMigration(Block block, TxReceipt[] receipts);
        ulong MigratedBlockNumber { get; set; }
        void EnsureCanonical(Block block);

        /// <summary>Attempts to delete migrated transaction-index entries while keeping implementation-specific caches coherent.</summary>
        /// <param name="blockNumber">The number of the block the transactions are in.</param>
        /// <param name="transactionHashes">The transaction hashes whose index entries should be deleted.</param>
        /// <returns><see langword="true"/> when the store performed the deletion; otherwise, the migration uses its legacy database path.</returns>
        bool TryDeleteTransactionIndexForMigration(ulong blockNumber, ReadOnlySpan<Hash256> transactionHashes) => false;
    }
}
