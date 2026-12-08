// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Evm.State;

namespace Nethermind.TxPool.Filters
{
    /// <summary>
    /// Filters out transactions that sender has any code deployed. If <see cref="IReleaseSpec.IsEip3607Enabled"/> is enabled.
    /// EIP-8141 frame transactions are exempt.
    /// </summary>
    internal sealed class DeployedCodeFilter(IReadOnlyStateProvider worldState) : IIncomingTxFilter
    {
        public AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions)
        {
            // EIP-8141 §Mempool exempts frame transactions from EIP-3607: one is authorised by the
            // sender's own code running in the validation prefix, the very case EIP-3607 forbids elsewhere.
            if (tx.SupportsFrames)
            {
                return AcceptTxResult.Accepted;
            }

            return state.SenderAccount.HasCode
                && state.HeadSpec.IsEip3607Enabled
                && (!state.HeadSpec.IsEip7702Enabled || !state.SenderHasDelegatedCode(worldState)
                    || (state.HeadSpec.IsEip7851Enabled && Eip7702Constants.IsEcdsaDisabledDelegation(worldState.GetCodeSpan(state.SenderAccount.CodeHash))))
                ? AcceptTxResult.SenderIsContract
                : AcceptTxResult.Accepted;
        }
    }
}
