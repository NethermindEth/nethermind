// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.TxPool;

/// <summary>Keeps EIP-8141 frame transactions whose validation prefix approves a payer other than the sender off the wire.</summary>
/// <remarks>EIP-8141 lets a node accept such a transaction locally or privately but not propagate it through the public
/// mempool, so the ones <see cref="ITxPoolConfig.FrameTxPaymastersEnabled"/> admits stay pending here and are never
/// announced or broadcast. A light blob record has no frames and answers from the paymaster it persisted.</remarks>
public sealed class FrameTxSponsoredGossipPolicy : ITxGossipPolicy
{
    public static readonly FrameTxSponsoredGossipPolicy Instance = new();

    public bool ShouldGossipTransaction(Transaction tx) =>
        !tx.SupportsFrames || FrameTxValidation.GetPrefixPaymaster(tx) is null;
}
