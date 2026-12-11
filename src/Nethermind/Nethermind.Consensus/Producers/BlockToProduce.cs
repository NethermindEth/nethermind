// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Threading;

//TODO: Redo clique block producer
[assembly: InternalsVisibleTo("Nethermind.Consensus.Clique")]
[assembly: InternalsVisibleTo("Nethermind.Blockchain.Test")]

namespace Nethermind.Consensus.Producers
{
    /// <remarks>
    /// The blobs bundle of a produced payload reads its sidecars from this type only. <see cref="WithReplacedHeader"/>
    /// keeps the type; a copy made with <see cref="Block.WithReplacedBody"/> or a <see cref="Block"/> constructor does not.
    /// </remarks>
    [DebuggerDisplay("{Hash} ({Number})")]
    public class BlockToProduce : Block
    {
        private IEnumerable<MempoolTransaction>? _transactions;

        /// <summary>
        /// The candidate transactions before processing and the included ones after it, each with the blob sidecar it
        /// travels with, so a produced payload can be served with its blobs bundle.
        /// </summary>
        public new IEnumerable<MempoolTransaction> Transactions
        {
            get => _transactions ?? Array.ConvertAll(base.Transactions, static tx => (MempoolTransaction)tx);
            set
            {
                _transactions = value;
                if (_transactions is MempoolTransaction[] transactionsArray)
                {
                    base.Transactions = Array.ConvertAll(transactionsArray, static tx => tx.Transaction);
                }
            }
        }

        /// <summary>Sets the transactions from their mempool and canonical forms, which the caller keeps in step.</summary>
        internal void SetTransactions(MempoolTransaction[] transactions, Transaction[] canonicalTransactions)
        {
            _transactions = transactions;
            base.Transactions = canonicalTransactions;
        }

        public BlockToProduce(BlockHeader header) : base(
        header,
        new(
            null,
            null,
            header.WithdrawalsRoot is null ? null : [])
        )
        { }

        public BlockToProduce(BlockHeader blockHeader,
            IEnumerable<MempoolTransaction> transactions,
            IEnumerable<BlockHeader> uncles,
            IEnumerable<Withdrawal>? withdrawals = null)
            : base(blockHeader, Array.Empty<Transaction>(), uncles, withdrawals) => Transactions = transactions;

        public long TxByteLength { get; internal set; }
        internal BlockMarginalWatermark? ArrivalWatermark { get; set; }
        public IReadOnlySet<Transaction>? TransactionsExemptFromByteLimit { get; set; }

        /// <summary>
        /// The transactions the producer itself put first in the block, ahead of every candidate, in order: a protocol
        /// transaction a chain requires in each block. Null for a stock producer, which adds none.
        /// </summary>
        public Transaction[]? MandatoryPrefix { get; set; }

        /// <summary>
        /// Called once by a caller that decides whether the processed block becomes canonical (the testing namespace),
        /// after the block's processing reached the producer: with the processed block (this block itself when its
        /// processing failed), and <c>true</c> once <c>testing_commitBlockV1</c> has made it canonical or <c>false</c>
        /// when the caller drops it (failed processing, a refused list, a commit refused, a block only built). A commit
        /// that throws settles the block as the chain has it by then, and as kept when the chain cannot tell. An
        /// exception the call throws after a commit reaches the caller of <c>testing_commitBlockV1</c>; after a call that
        /// failed it is logged, and that call's own exception goes on. So the producer can keep or drop what it set aside
        /// for the block. Null for a stock producer, which sets nothing aside.
        /// </summary>
        public Action<Block, bool>? Settle { get; set; }

        public Transaction[]? RequiredTransactions { get; set; }
        public Transaction[]? InclusionList { get; set; }
        public CancellationToken AbandonToken { get; internal set; }
        internal SharedCancellationTokenSource? PayloadRound { get; set; }
        internal PayloadTransactions? CommittedTransactions { get; set; }
        internal int ReusedReceiptCount { get; set; }
        internal PayloadAttributes.WithdrawalCommitment? PreparedWithdrawalsRoot { get; init; }

        public override Block WithReplacedHeader(BlockHeader newHeader) => new BlockToProduce(newHeader, Transactions, Uncles, Withdrawals)
        {
            TransactionsExemptFromByteLimit = TransactionsExemptFromByteLimit,
            MandatoryPrefix = MandatoryPrefix,
            Settle = Settle,
            RequiredTransactions = RequiredTransactions,
            InclusionList = InclusionList,
            AbandonToken = AbandonToken,
            ArrivalWatermark = ArrivalWatermark,
            PayloadRound = PayloadRound,
            PreparedWithdrawalsRoot = PreparedWithdrawalsRoot,
        };
    }
}
