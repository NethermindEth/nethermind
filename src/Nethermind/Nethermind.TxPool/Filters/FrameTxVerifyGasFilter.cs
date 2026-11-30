// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Logging;

namespace Nethermind.TxPool.Filters;

/// <summary>
/// Rejects an EIP-8141 frame transaction whose validation prefix, its proof frames included, would cost more than
/// the node's configured headroom to check, or whose validation prefix budgets more than
/// <c>MAX_VERIFY_STATE_GAS</c> of state gas.
/// </summary>
/// <remarks>
/// A public-mempool DoS bound, not a validity rule: a block carrying such a transaction stays valid. Must run after
/// <see cref="MalformedTxFilter"/>, which guarantees the frame list is well-formed, and before
/// <see cref="FrameTxProofFilter"/>, so the per-claim verification it gates stays bounded. A
/// configured gas limit of 0 lifts the operator ceiling, matching the other per-sender pool limits; the proof frames
/// then fall back to the default <see cref="TxPoolConfig.DefaultFrameTxMaxVerifyGas"/>, so lifting the ceiling
/// cannot uncap the verification the pool runs before simulating.
/// </remarks>
internal sealed class FrameTxVerifyGasFilter(ITxPoolConfig txPoolConfig, ILogger logger) : IIncomingTxFilter
{
    private readonly ulong _maxVerifyGas = txPoolConfig.FrameTxMaxVerifyGas == 0
        ? 0
        : Math.Max(txPoolConfig.FrameTxMaxVerifyGas, Eip8141Constants.MaxVerifyGas);
    private readonly ulong _maxVerifyStateGas = txPoolConfig.FrameTxMaxVerifyStateGas;

    public AcceptTxResult Accept(Transaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions)
    {
        if (!tx.SupportsFrames)
        {
            return AcceptTxResult.Accepted;
        }

        if (_maxVerifyGas != 0)
        {
            ulong verifyGas = FrameTxValidation.ValidationWorkGas(tx);
            if (verifyGas > _maxVerifyGas)
            {
                Metrics.PendingTransactionsFrameTxVerifyGasTooHigh++;
                if (logger.IsTrace) logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, validation prefix costs {verifyGas} gas (max {_maxVerifyGas}).");
                return AcceptTxResult.FrameTxVerifyGasTooHigh;
            }
        }
        else
        {
            ulong proofGas = 0;
            TxFrame[] frames = tx.Frames ?? [];
            for (int i = 0; i < FrameTxValidation.ProofFrameCount(frames); i++)
            {
                proofGas = proofGas.SaturatingAdd(frames[i].ExecutionGasLimit);
            }

            if (proofGas > TxPoolConfig.DefaultFrameTxMaxVerifyGas)
            {
                Metrics.PendingTransactionsFrameTxVerifyGasTooHigh++;
                if (logger.IsTrace) logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, proof frames budget {proofGas} gas (max {TxPoolConfig.DefaultFrameTxMaxVerifyGas}).");
                return AcceptTxResult.FrameTxVerifyGasTooHigh;
            }
        }

        if (_maxVerifyStateGas != 0)
        {
            ulong verifyStateGas = FrameTxValidation.ValidationWorkStateGas(tx);
            if (verifyStateGas > _maxVerifyStateGas)
            {
                Metrics.PendingTransactionsFrameTxVerifyStateGasTooHigh++;
                if (logger.IsTrace) logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, validation prefix budgets {verifyStateGas} state gas (max {_maxVerifyStateGas}).");
                return AcceptTxResult.FrameTxVerifyStateGasTooHigh;
            }
        }

        return AcceptTxResult.Accepted;
    }
}
