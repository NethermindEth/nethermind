// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;

namespace Nethermind.Eez.Sequencer;

/// <summary>
/// The RollupX slot layout. Each L1 slot holds K = L1 / L2 block time positions; the slot's settlement is prepared
/// <see cref="StartAfterBlock"/> positions plus <see cref="StartDelayMs"/> after its L1 block, and the positions after
/// that up to the Sync block are produced ahead as Future blocks. The proof time only bounds the remaining window.
/// </summary>
/// <remarks><c>future = K - P - 1</c>, <c>live = P</c>, <c>trigger = P * L2 + delay</c>.</remarks>
internal readonly record struct RollupXTiming(uint L1BlockTimeMs, uint L2BlockTimeMs, uint ProofTimeMs, uint SubmissionSlackMs, uint StartAfterBlock, uint StartDelayMs)
{
    /// <summary>The block and Sync cadence come from the genesis schedule; the budgets are the operator's.</summary>
    public static RollupXTiming From(IEezConfig config, RollupXSchedule schedule) =>
        new(checked((uint)(schedule.L1SlotSeconds * 1000)), checked((uint)(schedule.BlockIntervalSeconds * 1000)), config.ProofTimeMs, config.SubmissionSlackMs,
            config.SettlementStartAfterBlock, config.SettlementStartDelayMs);

    public uint K => L1BlockTimeMs / L2BlockTimeMs;

    public uint FutureCount => K > StartAfterBlock ? K - StartAfterBlock - 1 : 0;

    public ulong L2BlockSeconds => L2BlockTimeMs / 1000;

    /// <summary>How long after the anchoring L1 block the slot's settlement is prepared.</summary>
    public TimeSpan ProofWindowOpen => TimeSpan.FromMilliseconds((ulong)StartAfterBlock * L2BlockTimeMs + StartDelayMs);

    /// <summary>The timing of the common settlement path: attester retries and proof budgets.</summary>
    public RollupTiming Common => new(L1BlockTimeMs, L2BlockTimeMs, ProofTimeMs, SubmissionSlackMs);

    public SlotComposition Compose(ulong head, ulong syncHeight, ulong maxCatchup) => SlotComposition.For(head, syncHeight, maxCatchup, K, FutureCount);

    /// <summary>The unix millisecond by which a batch for the L1 block at <paramref name="timestamp"/> must reach the builder.</summary>
    public ulong DeadlineMs(ulong timestamp)
    {
        ulong ms = timestamp * 1000;
        return ms > SubmissionSlackMs ? ms - SubmissionSlackMs : 0;
    }

    /// <summary>Whether a batch for the L1 block at <paramref name="timestamp"/> can no longer be submitted.</summary>
    public bool TooLate(ulong timestamp, ulong nowMs) => nowMs >= DeadlineMs(timestamp);

    /// <returns>Why the timing cannot sequence slots, or <see langword="null"/> when it can.</returns>
    public string? FindViolation()
    {
        if (L1BlockTimeMs == 0 || L2BlockTimeMs == 0 || ProofTimeMs == 0)
            return "the L1 block time, L2 block time and proof time must be positive";
        if (L2BlockTimeMs % 1000 != 0)
            return $"the L2 block time ({L2BlockTimeMs} ms) must be whole seconds, as block timestamps are";
        if (L1BlockTimeMs % L2BlockTimeMs != 0)
            return $"the L1 block time ({L1BlockTimeMs} ms) must be a multiple of the L2 block time ({L2BlockTimeMs} ms)";
        if (K < 2)
            return $"an L1 slot must hold at least 2 L2 blocks, not {K}, so the Sync block is distinct from the others";
        if (StartAfterBlock == 0 || StartAfterBlock >= K)
            return $"the settlement start position ({StartAfterBlock}) must be in 1 to {K - 1}";
        if (StartDelayMs >= L2BlockTimeMs)
            return $"the settlement start delay ({StartDelayMs} ms) must be less than one L2 block time ({L2BlockTimeMs} ms)";

        ulong budget = (ulong)ProofTimeMs + SubmissionSlackMs;
        if (budget >= L1BlockTimeMs)
            return $"the proof time ({ProofTimeMs} ms) plus the submission slack ({SubmissionSlackMs} ms) must be below the L1 block time ({L1BlockTimeMs} ms)";
        if (budget > (K - 1UL) * L2BlockTimeMs)
            return $"the proof time ({ProofTimeMs} ms) plus the submission slack ({SubmissionSlackMs} ms) must fit the {(K - 1UL) * L2BlockTimeMs} ms of blocks before the Sync block";
        return TimeSpan.FromMilliseconds(budget) >= TimeSpan.FromMilliseconds(L1BlockTimeMs) - ProofWindowOpen
            ? "the settlement start position and delay must leave preparation time before the proof and the submission slack"
            : null;
    }
}
