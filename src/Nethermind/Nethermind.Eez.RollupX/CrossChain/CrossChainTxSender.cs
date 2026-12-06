// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;
using Nethermind.TxPool;

namespace Nethermind.Eez.CrossChain;

/// <summary>
/// Holds an L2 transaction that enters the EEZL2 manager for the next Sync slot, and passes every other transaction to the pool.
/// A transaction whose classification fails is held too, since in the pool its cross-chain call could only fail.
/// </summary>
/// <remarks>
/// rX:crates/eez-node/src/ingress.rs:869, the L2 front. A creation and a transaction the node still has to sign go to the pool unclassified.
/// </remarks>
internal sealed class CrossChainTxSender(ITxSender inner, CrossChainIngress ingress) : ITxSender
{
    public async ValueTask<(Hash256 Hash, AcceptTxResult? AddTxResult)> SendTransaction(MempoolTransaction tx, TxHandlingOptions txHandlingOptions)
    {
        Transaction transaction = tx.Transaction;
        if (transaction.Signature is null || transaction.IsContractCreation ||
            await ingress.Classify(transaction, CrossChainDirection.Outbound, CancellationToken.None) == false)
            return await inner.SendTransaction(tx, txHandlingOptions);

        byte[] raw = TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
        CrossChainSubmission submission = await ingress.Hold(transaction, raw, CrossChainDirection.Outbound, CancellationToken.None);
        return (submission.Hash, submission.Error is { } error ? AcceptTxResult.Invalid.WithMessage(error) : AcceptTxResult.Accepted);
    }
}
