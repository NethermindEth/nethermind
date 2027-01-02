// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;

/// <summary>Decides whether received EIP-8141 frame transactions are worth decoding.</summary>
internal interface IFrameTransactionGate
{
    /// <summary>Whether the pool accepts frame transactions at the current head.</summary>
    bool AreFrameTransactionsSupported();

    /// <summary>Charges the sender for a frame transaction that was skipped undecoded.</summary>
    void ReportUnsupportedFrameTransaction();
}
