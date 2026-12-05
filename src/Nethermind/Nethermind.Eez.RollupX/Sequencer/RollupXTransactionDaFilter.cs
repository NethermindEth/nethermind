// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Logging;
using Nethermind.TxPool;
using Nethermind.TxPool.Filters;

namespace Nethermind.Eez.Sequencer;

/// <summary>
/// Rejects a pool transaction no ordinary block can carry: a block holding only it would take more bytes than a fresh
/// Sync interval after the head leaves for one block. While the limit cannot be resolved, nothing is admitted.
/// </summary>
/// <remarks>rX:crates/eez-node-common/src/payload.rs:100.</remarks>
internal sealed class RollupXTransactionDaFilter(IBlockTree blockTree, RollupXSequencingDa da, ILogManager logManager) : IIncomingTxFilter
{
    private readonly ILogger _logger = logManager.GetClassLogger<RollupXTransactionDaFilter>();

    public AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions)
    {
        if (blockTree.Head?.Header is not { } head) return AcceptTxResult.Invalid.WithMessage("sequencing data limit unavailable: no head");

        int limit;
        try
        {
            limit = da.TransactionLimit(head);
        }
        catch (EezSequencerException e)
        {
            return AcceptTxResult.Invalid.WithMessage($"sequencing data limit unavailable: {e.Message}");
        }

        int size = RollupXSequencingDa.EmptyBlockBytes + RollupXSequencingDa.TransactionBytes(tx.Transaction);
        if (size <= limit) return AcceptTxResult.Accepted;

        if (_logger.IsTrace) _logger.Trace($"Skipped adding transaction {tx.Transaction.Hash}: its block takes {size} sequencing data bytes, at most {limit} fit.");
        return AcceptTxResult.MaxTxSizeExceeded.WithMessage($"sequencing data size {size} exceeds the limit {limit}");
    }
}
