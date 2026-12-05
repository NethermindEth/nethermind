// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Eez.Follower;

namespace Nethermind.Eez.Sequencer;

/// <summary>
/// A Sync slot an L1 head armed: its Sync block lands at <see cref="Height"/> with the timestamp of the next L1 block,
/// and its settlement is prepared from <see cref="TriggerAtMs"/>. While no new head arrives, the slot is replaced up to
/// <see cref="MaxReplacements"/> times one L1 slot later on the same parent, since a missed L1 slot moves time, not the L1 block number.
/// </summary>
internal readonly record struct RollupXSlot(ulong TriggerAtMs, ulong Height, ulong Timestamp, EezL1Block Parent, ulong Replacements)
{
    public const ulong MaxReplacements = 4;

    public static RollupXSlot For(EezL1Block head, RollupXTiming timing, ulong genesisTimestamp)
    {
        ulong timestamp = head.Timestamp + timing.L1BlockTimeMs / 1000;
        ulong trigger = head.Timestamp * 1000 + (ulong)timing.ProofWindowOpen.TotalMilliseconds;
        ulong height = (timestamp > genesisTimestamp ? timestamp - genesisTimestamp : 0) / timing.L2BlockSeconds;
        return new RollupXSlot(trigger, height, timestamp, head, 0);
    }

    /// <returns>The same parent's next opportunity, or <see langword="null"/> once the replacements are spent or would overflow.</returns>
    public RollupXSlot? Replacement(RollupXTiming timing)
    {
        ulong l1Seconds = timing.L1BlockTimeMs / 1000;
        return Replacements >= MaxReplacements || TriggerAtMs > ulong.MaxValue - timing.L1BlockTimeMs || Height > ulong.MaxValue - timing.K
            || Timestamp > ulong.MaxValue - l1Seconds
            ? null
            : this with { TriggerAtMs = TriggerAtMs + timing.L1BlockTimeMs, Height = Height + timing.K, Timestamp = Timestamp + l1Seconds, Replacements = Replacements + 1 };
    }

    /// <returns>The first instant of the L2 block grid phased by <paramref name="phaseSeconds"/> strictly after <paramref name="nowMs"/>.</returns>
    public static ulong NextGridTickMs(ulong nowMs, ulong phaseSeconds, RollupXTiming timing)
    {
        ulong phaseMs = phaseSeconds * 1000;
        ulong step = timing.L2BlockTimeMs;
        if (nowMs < phaseMs) return phaseMs + step;
        return nowMs + step - (nowMs - phaseMs) % step;
    }
}
