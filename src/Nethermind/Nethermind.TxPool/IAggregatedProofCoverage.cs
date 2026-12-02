// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.TxPool;

/// <summary>Whether verified proofs this node holds stand for the stripped proof frames of a transaction, so the pool may
/// admit it without them.</summary>
/// <remarks>Optional: without it, a transaction with a stripped proof frame is not admitted.</remarks>
public interface IAggregatedProofCoverage
{
    /// <summary>Whether held, verified proofs cover every stripped proof frame of <paramref name="tx"/>.</summary>
    bool Covers(Transaction tx);
}
