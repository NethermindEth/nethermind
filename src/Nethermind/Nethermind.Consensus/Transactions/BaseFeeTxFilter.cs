// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.TxPool;

namespace Nethermind.Consensus.Transactions
{
    /// <summary>Filtering transactions that have lower MaxFeePerGas than BaseFee</summary>
    public class BaseFeeTxFilter : ITxFilter
    {
        internal bool IncludeRejectionMessage { get; init; } = true;

        public AcceptTxResult IsAllowed(Transaction tx, in TxFilterContext context)
        {
            bool isEip1559Enabled = context.Spec.IsEip1559Enabled;

            if (!isEip1559Enabled || tx.IsServiceTransaction)
            {
                return AcceptTxResult.Accepted;
            }

            UInt256 baseFee = context.BaseFee;
            if (tx.MaxFeePerGas >= baseFee) return AcceptTxResult.Accepted;
            return IncludeRejectionMessage
                ? AcceptTxResult.FeeTooLow.WithMessage(
                    $"MaxFeePerGas too low. MaxFeePerGas: {tx.MaxFeePerGas}, BaseFee: {baseFee}, MaxPriorityFeePerGas:{tx.MaxPriorityFeePerGas}, Block number: {context.Parent.Number + 1}")
                : AcceptTxResult.FeeTooLow;
        }
    }
}
