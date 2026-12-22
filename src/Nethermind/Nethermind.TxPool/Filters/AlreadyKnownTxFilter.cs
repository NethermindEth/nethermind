// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;

namespace Nethermind.TxPool.Filters
{
    /// <summary>
    /// This filters out transactions that have already been analyzed in the current scope
    /// (block scope for rejected transactions or chain scope for accepted transactions).
    /// It uses a limited capacity hash cache underneath so there is no strict promise on filtering
    /// transactions.
    /// </summary>
    internal sealed class AlreadyKnownTxFilter(
        HashCache hashCache,
        ILogger logger) : IIncomingTxFilter
    {
        private readonly HashCache _hashCache = hashCache;
        private readonly ILogger _logger = logger;

        public AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions handlingOptions)
        {
            bool isFrameTx = tx.Transaction.Type == TxType.FrameTx;
            Hash256 seenHash = isFrameTx ? FrameTxHash.GetFullHash(tx.Transaction) : tx.Hash!;
            if (_hashCache.Get(seenHash) || isFrameTx && _hashCache.GetLongTerm(in tx.Hash!.ValueHash256))
            {
                if (_logger.IsTrace) _logger.Trace($"Found tx in _hashCache. TxHash: {tx.Transaction.Hash}, Tx: {tx.Transaction}");
                Metrics.PendingTransactionsKnown++;
                return AcceptTxResult.AlreadyKnown;
            }

            _hashCache.SetForCurrentBlock(seenHash);

            return AcceptTxResult.Accepted;
        }
    }
}
