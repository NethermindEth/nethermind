// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Logging;

namespace Nethermind.TxPool.Filters;

/// <summary>
/// Filters out transactions types that are not supported
/// </summary>
internal sealed class NotSupportedTxFilter(ITxPoolConfig txPoolConfig, IChainHeadSpecProvider specProvider, ILogger logger) : IIncomingTxFilter
{
    private readonly ITxPoolConfig _txPoolConfig = txPoolConfig;
    private readonly IChainHeadSpecProvider _specProvider = specProvider;
    private readonly ILogger _logger = logger;

    public AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions)
    {
        if (tx.Type == TxType.DepositTx)
        {
            Metrics.PendingTransactionsNotSupportedTxType++;
            if (_logger.IsTrace) _logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, deposit transactions are not supported in the transaction pool.");
            return AcceptTxResult.NotSupportedTxType;
        }

        if (_txPoolConfig.BlobsSupport.IsDisabled() && tx.CarriesBlobs)
        {
            Metrics.PendingTransactionsNotSupportedTxType++;
            if (_logger.IsTrace) _logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, blob transactions are not supported.");
            return AcceptTxResult.NotSupportedTxType;
        }

        // EIP8141-GAP (devnet only): frame txs are admitted while the fork is unscheduled on public networks.
        // Still missing: canonical-paymaster recognition (the EIP pins no runtime code) and re-counting the
        // cap when a pay target gains code, a deadline-ordered eviction index (only the near-expiry shed pass
        // exists), and an approve-flagged prefix frame whose target declines, which moves the real payer past
        // the frame the cap keys on.
        // Revalidation itself is account-keyed, so it does not see a helper contract an opaque prefix
        // reaches through CALL*, nor the block context the prefix reads. A record admitted while the
        // simulator could not answer stays outside the exposure ledger even once a payer resolves,
        // because recording one on a pooled record would race its removal.
        if (tx.SupportsFrames && !_specProvider.GetCurrentHeadSpec().IsEip8141Enabled)
        {
            Metrics.PendingTransactionsNotSupportedTxType++;
            if (_logger.IsTrace) _logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, frame transactions are not supported in the transaction pool.");
            return AcceptTxResult.NotSupportedTxType;
        }

        // EIP-8141: as for type-3, the mempool form is the sidecar wrapper. The RLP decoder enforces this off the
        // wire, but a transaction built field-by-field over eth_sendTransaction never passes through it.
        if (tx.Transaction.SupportsFrames && tx.Transaction.CarriesBlobs && state.NetworkWrapper is null)
        {
            Metrics.PendingTransactionsFrameTxMissingSidecar++;
            if (_logger.IsTrace) _logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, blob-carrying frame transaction has no blob sidecar.");
            return AcceptTxResult.FrameTxMissingSidecar;
        }

        if (tx.Transaction.SupportsBlobs && tx.CarriesBlobs && state.NetworkWrapper is null)
        {
            Metrics.PendingTransactionsBlobTxMissingSidecar++;
            if (_logger.IsTrace) _logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, blob transaction has no blob sidecar.");
            return AcceptTxResult.BlobTxMissingSidecar;
        }

        return AcceptTxResult.Accepted;
    }
}
