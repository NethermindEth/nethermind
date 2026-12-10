// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Logging;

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
            if (!_hashCache.Get(tx.Hash!))
            {
                // Computed only past the id, which pooled and included transactions are remembered by.
                state.SeenKey = FrameTxSeenKey.Of(tx);

                if (!_hashCache.Get(state.SeenKey))
                {
                    _hashCache.SetForCurrentBlock(state.SeenKey);
                    return AcceptTxResult.Accepted;
                }
            }

            if (_logger.IsTrace) _logger.Trace($"Found tx in _hashCache. TxHash: {tx.Transaction.Hash}, Tx: {tx.Transaction}");
            Metrics.PendingTransactionsKnown++;
            return AcceptTxResult.AlreadyKnown;
        }
    }
}
