// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;

namespace Nethermind.Eez.Follower;

/// <summary>A <c>postAndVerifyBatch</c> mined on L1, with what it claims for our rollup.</summary>
/// <param name="VerifiesOurRollup">The batch lists our rollup, so it clears our queue on L1 and ends the previous batch's window.</param>
/// <param name="ClaimedCurrentState">The first state update's current state for our rollup, if the batch updates it.</param>
/// <param name="ClaimedChain">Every new state the batch claims for our rollup, in entry order.</param>
/// <param name="DaStream">The EEZ message stream the batch publishes its blocks in.</param>
public sealed record L1Batch(ulong BlockNumber, Hash256 BlockHash, Hash256 TransactionHash, ulong TransactionIndex, bool VerifiesOurRollup,
    ValueHash256? ClaimedCurrentState, ValueHash256[] ClaimedChain, ReadOnlyMemory<byte> DaStream)
{
    public ulong AnchorSelector { get; init; } = ulong.MaxValue;

    /// <summary>
    /// The block log index the logs of the call that posted the batch start at: its first scanned log. Zero for a direct
    /// post, which owns its whole transaction.
    /// </summary>
    public ulong CallLogIndex { get; init; }

    /// <param name="daStream">The stream the batch publishes: its calldata under rollup0, its unpacked blobs under RollupX.</param>
    public static L1Batch Of(PostBatch batch, ReadOnlyMemory<byte> daStream, ulong rollupId, ulong blockNumber, Hash256 blockHash, Hash256 transactionHash,
        ulong transactionIndex)
    {
        ValueHash256? current = null;
        List<ValueHash256> chain = [];
        foreach (ExecutionEntry entry in batch.Entries)
        {
            foreach (RollupUpdate update in entry.RollupUpdates)
            {
                if (update.RollupId == rollupId)
                {
                    current ??= update.CurrentRoot;
                    chain.Add(update.NewRoot);
                }
            }
        }

        bool listsUs = Array.Exists(batch.RollupIdsWithProofSystems, rollup => rollup.RollupId == rollupId);
        return new L1Batch(blockNumber, blockHash, transactionHash, transactionIndex, listsUs, current, [.. chain], daStream) { AnchorSelector = batch.BlockNumber };
    }
}

/// <summary>An <c>L2ExecutionPerformed</c> L1 emitted for our rollup: one settled step.</summary>
public readonly record struct SettledRoot(ulong BlockNumber, Hash256 BlockHash, ulong TransactionIndex, ulong LogIndex, ValueHash256 Root);

/// <summary>
/// Which of a batch's claimed steps L1 ran. Each step moves the stored commitment one hop and emits one
/// <c>L2ExecutionPerformed</c>; a skipped step stops the commitment, so the steps that ran are contiguous.
/// </summary>
/// <param name="Start">Index in the claimed chain of the first step that ran.</param>
/// <param name="Length">How many consecutive steps ran; zero when none did.</param>
/// <param name="FinalState">The commitment after the last step that ran: the L2 block hash L1 now stores.</param>
/// <param name="EntryState">The commitment the run started from: the claimed current state, or the step before the run.</param>
public readonly record struct L1Settlement(int Start, int Length, ValueHash256 FinalState, ValueHash256 EntryState)
{
    public static readonly L1Settlement None = default;

    public bool IsEmpty => Length == 0;

    public ProducingSlice Effects => ProducingSlice.OfSettledRun(Start, Length);
}
