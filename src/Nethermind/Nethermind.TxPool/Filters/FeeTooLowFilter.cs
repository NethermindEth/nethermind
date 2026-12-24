// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.TxPool.Collections;

namespace Nethermind.TxPool.Filters
{
    /// <summary>
    /// Filters out transactions where gas fee properties were set too low.
    /// </summary>
    internal sealed class FeeTooLowFilter(IChainHeadInfoProvider headInfo, TxDistinctSortedPool txs, TxDistinctSortedPool blobTxs, bool thereIsPriorityContract, ILogger logger) : IIncomingTxFilter
    {
        private readonly IChainHeadInfoProvider _headInfo = headInfo;
        private readonly TxDistinctSortedPool _txs = txs;
        private readonly TxDistinctSortedPool _blobTxs = blobTxs;
        private readonly bool _thereIsPriorityContract = thereIsPriorityContract;
        private readonly ILogger _logger = logger;

        public AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions handlingOptions)
        {
            bool isLocal = (handlingOptions & TxHandlingOptions.PersistentBroadcast) != 0;
            if (isLocal || tx.Transaction.IsFree())
            {
                return AcceptTxResult.Accepted;
            }

            bool isEip1559Enabled = state.HeadSpec.IsEip1559Enabled;
            UInt256 affordableGasPrice = tx.CalculateGasPrice(isEip1559Enabled, _headInfo.CurrentBaseFee, _headInfo.CurrentFeePerBlobGas, state.HeadSpec);
            // Don't accept zero fee txns even if pool is empty as will never run. A max_fee short of the current blob fee
            // is PriorityFeeTooLowFilter's call (CurrentBlobBaseFeeRequired), as for a type-3 tx, so it is not zero here.
            if (isEip1559Enabled && !_thereIsPriorityContract && affordableGasPrice.IsZero
                && (!tx.CarriesBlobs || tx.CalculateGasPrice(isEip1559Enabled, _headInfo.CurrentBaseFee, UInt256.Zero, state.HeadSpec).IsZero))
            {
                Metrics.PendingTransactionsTooLowFee++;
                if (_logger.IsTrace) _logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, too low payable gas price with options {handlingOptions} from {new StackTrace()}");
                return AcceptTxResult.FeeTooLow;
            }

            TxDistinctSortedPool relevantPool = (tx.CarriesBlobs ? _blobTxs : _txs);
            if (relevantPool.IsFull() && relevantPool.TryGetLast(out MempoolTransaction? lastTx)
                && affordableGasPrice <= lastTx?.GasBottleneck)
            {
                Metrics.PendingTransactionsTooLowFee++;
                if (_logger.IsTrace)
                {
                    _logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, too low payable gas price with options {handlingOptions} from {new StackTrace()}");
                }

                return AcceptTxResult.FeeTooLow;
            }

            return AcceptTxResult.Accepted;
        }
    }
}
