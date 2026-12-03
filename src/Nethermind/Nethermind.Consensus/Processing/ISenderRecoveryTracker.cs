// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// Lets a consumer that tolerates a not-yet-recovered sender find the background recovery still running for a block's
/// transactions, so it can wait on that instead of polling the transactions.
/// </summary>
public interface ISenderRecoveryTracker
{
    /// <summary>
    /// The recovery still running for <paramref name="txs"/>, or <c>null</c> when no sender will land later: every
    /// transaction's sender is then final, a null one being an invalid signature.
    /// </summary>
    ISenderRecoveryProgress? GetInFlight(Transaction[] txs);
}

/// <summary>Progress of one background sender recovery.</summary>
public interface ISenderRecoveryProgress
{
    /// <summary>
    /// Senders recovered so far. Published in batches while the recovery runs, so a change means senders have landed
    /// since the last read but the value itself trails the transactions; it is exact once <see cref="IsCompleted"/>.
    /// </summary>
    int Recovered { get; }

    bool IsCompleted { get; }

    /// <summary>Blocks until the recovery completes or the timeout elapses; <c>true</c> once it has completed.</summary>
    bool WaitForCompletion(int millisecondsTimeout);

    /// <summary>
    /// Recovers unclaimed transactions of this recovery on the calling thread until <paramref name="tx"/> has its sender,
    /// so a consumer that needs a sender adds a worker instead of recovering one a worker holds.
    /// </summary>
    /// <remarks>
    /// Returns with the sender still missing once nothing is left to claim, or when the recovery is cancelled: a worker
    /// then holds <paramref name="tx"/>, or its signature is invalid, and the caller's own attempt recovers or rejects
    /// it. A recovery that cannot be helped leaves that attempt to the caller from the start.
    /// </remarks>
    internal void HelpUntilRecovered(Transaction tx) { }
}
