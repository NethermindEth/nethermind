// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.TxPool;
using Nethermind.TxPool.Filters;

namespace Nethermind.Eez.CrossChain;

internal sealed class CrossChainNonceFilter(HeldPool pool) : IIncomingTxFilter
{
    private static readonly AcceptTxResult Reserved = new("The nonce is reserved by a cross-chain transaction.");

    public AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions)
    {
        Transaction transaction = tx.Transaction;
        return transaction.SenderAddress is { } sender && !KeyedNonceManager.UsesKeyedNonce(transaction) &&
            pool.OwnsOutboundNonce(sender, transaction.Nonce)
            ? Reserved
            : AcceptTxResult.Accepted;
    }
}
