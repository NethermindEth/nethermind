// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc;

/// <summary>
/// Computes receipts roots of receipts received from peers, taking a typed sign transaction's receipt as the
/// legacy receipt the header commits to.
/// </summary>
/// <remarks>
/// Peers serve a sign transaction's receipt with its transaction's type, while the block's receipts root has it as
/// a legacy receipt (see <see cref="XdcBlockProcessor.AsEncodedForTrie"/>). Received receipts carry no recipient, so
/// a sign transaction's receipt is told by the single empty log from the block signer contract that sign
/// transactions alone produce. Only a root that does not match is computed again, so receipts the header commits
/// to as they are received are taken as before.
/// </remarks>
internal sealed class XdcReceiptsRootCalculator(IReceiptsRootCalculator baseCalculator) : IReceiptsRootCalculator
{
    /// <inheritdoc/>
    public Hash256? GetReceiptsRoot(ReadOnlyMemory<byte> blockReceipts, bool withBloom, IReceiptSpec spec) =>
        baseCalculator.GetReceiptsRoot(blockReceipts, withBloom, spec);

    /// <inheritdoc/>
    public Hash256 GetReceiptsRoot(TxReceipt[] receipts, IReceiptSpec spec, Hash256? suggestedRoot)
    {
        Hash256 root = baseCalculator.GetReceiptsRoot(receipts, spec, suggestedRoot);
        if (root == suggestedRoot || spec is not IXdcReleaseSpec { BlockSignerContract: { } blockSigner }) return root;

        TxReceipt[]? forTrie = null;
        for (int i = 0; i < receipts.Length; i++)
        {
            TxReceipt receipt = receipts[i];
            if (receipt.TxType == TxType.Legacy || !IsSignTransactionLog(receipt.Logs, blockSigner)) continue;

            forTrie ??= (TxReceipt[])receipts.Clone();
            forTrie[i] = new TxReceipt(receipt) { TxType = TxType.Legacy };
        }

        return forTrie is null ? root : baseCalculator.GetReceiptsRoot(forTrie, spec, suggestedRoot);
    }

    private static bool IsSignTransactionLog(LogEntry[]? logs, Address blockSigner) =>
        logs is [{ Topics.Length: 0, Data.Length: 0 } log] && log.Address == blockSigner;
}
