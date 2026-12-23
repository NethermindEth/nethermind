// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.TxPool.Filters;

/// <summary>
/// Filter used for discarding inbound transactions in the TX pool.
/// Name used to differentiate from filters from Consensus namespace.
/// </summary>
/// <remarks>The default transaction pool also runs every implementation registered in the container.</remarks>
public interface IIncomingTxFilter
{
    /// <summary>Whether this filter runs before the transaction hash is calculated.</summary>
    /// <remarks>Defaults to <see langword="false"/> so existing filters remain post-hash.</remarks>
    bool RunBeforeHash => false;

    AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions);
}
