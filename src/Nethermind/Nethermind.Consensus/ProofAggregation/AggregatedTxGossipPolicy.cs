// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.TxPool;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>Keeps transactions known only from an EIP-8437 proof wrapper out of pooled-transaction announcements.</summary>
/// <remarks>Their stripped proofs cannot be reconstructed, so they have no complete form to serve; they travel in proof
/// wrappers only.</remarks>
public sealed class AggregatedTxGossipPolicy : ITxGossipPolicy
{
    public bool ShouldGossipTransaction(Transaction tx) => !Eip8288Dependencies.HasStrippedFrame(tx);
}
