// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;

namespace Nethermind.Blockchain.Receipts
{
    public class NullReceiptStorage : IReceiptMigrationStore, IReceiptPruner
    {
        public static NullReceiptStorage Instance { get; } = new();

#pragma warning disable CS0067
        public event EventHandler<BlockReplacementEventArgs>? NewCanonicalReceipts;
        public event EventHandler<ReceiptsEventArgs>? ReceiptsInserted;
#pragma warning restore CS0067

        public Hash256? FindBlockHash(Hash256 hash) => null;

        private NullReceiptStorage()
        {
        }

        public void Insert(Block block, TxReceipt[]? txReceipts, IReleaseSpec spec, bool ensureCanonical = true, WriteFlags writeFlags = WriteFlags.None, ulong? lastBlockNumber = null) { }
        public void Insert(Block block, TxReceipt[]? txReceipts, bool ensureCanonical, WriteFlags writeFlags, ulong? lastBlockNumber = null) { }
        public bool InsertForMigration(Block block, TxReceipt[] receipts) => false;
        public void RecordReindexedRange(ulong from, ulong previousFloor) { }
        public void DeleteTransactionIndexForMigration(ulong blockNumber, ReadOnlySpan<Hash256> transactionHashes) { }
        public TxReceipt?[] GetForMigration(ulong blockNumber, Hash256 blockHash) => [];

        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = false) => [];
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => [];

        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            // Empty rather than unavailable, so callers do not read the block to look for receipts another way.
            iterator = new ReceiptsIterator();
            return true;
        }

        public ulong MigratedBlockNumber { get; set; } = 0;

        public bool HasBlock(ulong blockNumber, Hash256 hash) => false;

        public void Flush()
        {
        }

        public bool EnsureCanonical(Block block) => false;

        public void RemoveReceipts(Block block)
        {
        }

        public void RemoveReceipts(ulong blockNumber, Hash256 blockHash)
        {
        }

        public void RemoveReceiptsRange(ulong fromInclusive, ulong toExclusive)
        {
        }

        public void RemoveReceiptsRanges(IReadOnlyList<(ulong FromInclusive, ulong ToExclusive)> ranges)
        {
        }

        public byte[]? SweepTransactionIndex(ulong retainedFromBlock, byte[]? resumeFrom, int maxEntries, Func<ulong, bool>? isHeightRetained, CancellationToken cancellationToken, out int removed)
        {
            removed = 0;
            return null;
        }
    }
}
