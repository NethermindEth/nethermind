// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using Nethermind.Core;
using Nethermind.Logging;

namespace Nethermind.TxPool.Filters;

/// <summary>Rejects an EIP-8141 frame transaction whose validation prefix approves a payer other than its sender.</summary>
/// <remarks>Minimal mempool v1 keeps paymasters out of the public mempool, so users pay for their own transactions.
/// The paymaster is read from the frame layout alone, so the verdict needs no state, proofs or simulation.</remarks>
internal sealed class FrameTxSponsoredFilter(ILogger logger) : IIncomingTxFilter
{
    public AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions)
    {
        if (!tx.SupportsFrames || FrameTxValidation.GetPrefixPaymaster(tx.Transaction) is not Address paymaster)
        {
            return AcceptTxResult.Accepted;
        }

        Interlocked.Increment(ref Metrics.PendingTransactionsFrameTxSponsored);
        if (logger.IsTrace) logger.Trace($"Skipped adding frame transaction {tx.Hash}, paymaster {paymaster} pays for it.");
        return AcceptTxResult.FrameTxSponsored;
    }
}
