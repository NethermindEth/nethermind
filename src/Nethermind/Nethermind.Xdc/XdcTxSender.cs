// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.TxPool;
using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc;

/// <summary>Refuses special transactions sent through JSON-RPC, as the reference client's API does.</summary>
/// <remarks>
/// Only the node's own <see cref="SignTransactionManager"/> submits special transactions, straight to the pool.
/// Every JSON-RPC send path goes through <see cref="ITxSender"/>.
/// </remarks>
internal sealed class XdcTxSender(ITxSender txSender, IChainHeadSpecProvider specProvider) : ITxSender
{
    // Declared as its own result so that JSON-RPC reports the reference client's message alone, without a code before it.
    internal static readonly AcceptTxResult SpecialTransactionRefused = new(
        "don't allow transaction sent to BlockSigners & RandomizeSMC smart contract via API");

    public ValueTask<(Hash256 Hash, AcceptTxResult? AddTxResult)> SendTransaction(MempoolTransaction tx, TxHandlingOptions txHandlingOptions) =>
        specProvider.GetCurrentHeadSpec() is IXdcReleaseSpec spec && tx.Transaction.IsSpecialTransaction(spec)
            ? ValueTask.FromResult<(Hash256, AcceptTxResult?)>((tx.Transaction.Hash ?? tx.Transaction.CalculateHash(), SpecialTransactionRefused))
            : txSender.SendTransaction(tx, txHandlingOptions);
}
