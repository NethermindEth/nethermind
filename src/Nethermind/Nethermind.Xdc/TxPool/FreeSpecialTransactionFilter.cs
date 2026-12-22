// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.TxPool;
using Nethermind.TxPool.Filters;
using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc.TxPool;

/// <summary>Marks special transactions as free before the pool prices them.</summary>
/// <remarks>
/// Special transactions pay nothing, so a full pool would otherwise reject them as underpriced, while the reference
/// client's pool admits them regardless (<c>promoteSpecialTx</c>). The sender is not known before the hash, so this
/// only lets them reach <see cref="SignTransactionFilter"/>, which rejects those whose sender is not an epoch
/// candidate.
/// </remarks>
internal sealed class FreeSpecialTransactionFilter : IIncomingTxFilter
{
    public bool RunBeforeHash => true;

    public AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions)
    {
        if (state.HeadSpec is IXdcReleaseSpec spec && tx.Transaction.IsSpecialTransaction(spec))
            tx.Transaction.IsServiceTransaction = true;

        return AcceptTxResult.Accepted;
    }
}
