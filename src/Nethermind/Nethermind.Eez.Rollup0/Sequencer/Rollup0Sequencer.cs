// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Logging;

namespace Nethermind.Eez.Sequencer;

/// <summary>
/// The Rollup0 sequencer, scheduled on the L1 slots. Each new L1 block N arms a slot whose Sync block has the timestamp of block
/// N + 1 and whose height follows from the genesis timestamp, or on a fork chain from the first era block and its timestamp; another
/// block, newer or one a reorganization put in its place, replaces a slot not yet composed. An L1 block off that grid of L2 timestamps
/// stops the sequencer. Between
/// slots a Live block is produced every L2 block time while the head is below the slot's Live region. At N's timestamp
/// plus the proof window the slot is composed: the Live and Future blocks still missing, then the Sync block, or a
/// grid-aligned catch-up when the head is far behind. A slot too late for its proof gets an empty Sync block and no
/// batch, and a head that is not on the slot's grid skips it.
/// </summary>
public sealed class Rollup0Sequencer(
    RollupTiming timing,
    IBlockTree blockTree,
    ISequencedBlocks blocks,
    ISyncSlotComposer composer,
    ITimestamper clock,
    ulong maxSpeculativeDepth,
    ILogManager logManager,
    ForkAnchor? fork = null) : IEezSequencer
{
    private const int OffGridAlarm = 3;

    private readonly ILogger _logger = logManager.GetClassLogger<Rollup0Sequencer>();
    private readonly ulong _l2BlockSeconds = timing.L2BlockTimeMs / 1000;
    private Slot? _slot;
    private DateTimeOffset _nextLiveTick;
    private int _offGridSkips;

    public async Task<DateTimeOffset> Advance(FollowerHeads heads, EezL1Block? latestL1, CancellationToken token)
    {
        if (latestL1 is { } l1 && (_slot is null || l1.Hash != _slot.Anchor.Hash)) Arm(l1);

        DateTimeOffset now = clock.UtcNowOffset;
        if (_slot is { Composed: false } slot && now >= slot.ComposeAt)
        {
            slot.Composed = true;
            await Compose(slot, heads, token);
        }
        else if (now >= _nextLiveTick)
        {
            _nextLiveTick = now + TimeSpan.FromMilliseconds(timing.L2BlockTimeMs);
            await LiveTick(heads, token);
        }

        return _slot is { Composed: false } next && next.ComposeAt < _nextLiveTick ? next.ComposeAt : _nextLiveTick;
    }

    private void Arm(EezL1Block anchor)
    {
        if (_slot is { Composed: false } superseded && _logger.IsWarn)
            _logger.Warn($"The slot anchored at L1 block {superseded.Anchor.Number} was not composed before block {anchor.Number} arrived.");

        ulong syncTimestamp = anchor.Timestamp + timing.L1BlockTimeMs / 1000;
        if ((fork is null ? SyncHeight(anchor, syncTimestamp) : ForkSyncHeight(fork, anchor, syncTimestamp)) is not { } syncHeight) return;

        _slot = new Slot(anchor, DateTimeOffset.FromUnixTimeSeconds((long)anchor.Timestamp) + timing.ProofWindowOpen, syncTimestamp, syncHeight);
    }

    /// <returns>The height of the Sync block at <paramref name="syncTimestamp"/> on the genesis grid; <see langword="null"/> at or before the genesis.</returns>
    private ulong? SyncHeight(EezL1Block anchor, ulong syncTimestamp)
    {
        ulong genesisTimestamp = blockTree.Genesis!.Timestamp;
        if (syncTimestamp <= genesisTimestamp) return null;

        if ((syncTimestamp - genesisTimestamp) % _l2BlockSeconds != 0)
        {
            throw new EezSequencerException($"L1 block {anchor.Number} is at {anchor.Timestamp}, off the grid of {_l2BlockSeconds} s L2 blocks from the genesis at " +
                $"{genesisTimestamp}: no Sync block can carry the next L1 block's timestamp.");
        }

        return (syncTimestamp - genesisTimestamp) / _l2BlockSeconds;
    }

    /// <returns>The height of the Sync block at <paramref name="syncTimestamp"/> on the era grid; <see langword="null"/> before the first era block.</returns>
    private static ulong? ForkSyncHeight(ForkAnchor fork, EezL1Block anchor, ulong syncTimestamp)
    {
        if (syncTimestamp < fork.FirstEraTimestamp) return null;

        return fork.NumberAt(syncTimestamp) is { } height && fork.IsSyncPosition(height)
            ? height
            : throw new EezSequencerException($"L1 block {anchor.Number} is at {anchor.Timestamp}, off the Sync grid that starts at the first era block {fork.FirstEraNumber} at " +
                $"{fork.FirstEraTimestamp}: no Sync block can carry the next L1 block's timestamp.");
    }

    /// <summary>One Live block, while the head is below the current slot's Live region.</summary>
    private async Task LiveTick(FollowerHeads heads, CancellationToken token)
    {
        if (_slot is { } slot && heads.Head.Number + timing.FutureCount + 1 < slot.SyncHeight && !AtDepthCap(heads))
            await blocks.Live(heads.Head, heads, token);
    }

    private async Task Compose(Slot slot, FollowerHeads heads, CancellationToken token)
    {
        BlockHeader head = heads.Head;
        SlotComposition composition = timing.Compose(head.Number, slot.SyncHeight, RollupTiming.MaxBlocksPerCatchup);
        switch (composition.Kind)
        {
            case SlotCompositionKind.Idle:
                return;
            case SlotCompositionKind.Catchup:
                ulong terminal = head.Number + composition.Blocks;
                for (ulong i = 0; i < composition.Live; i++) head = await blocks.Live(head, heads, token);

                if (head.Number + 1 != terminal)
                {
                    SkipOffGrid(slot, $"the head moved to {head.Number} during the catch-up to {terminal}");
                    return;
                }

                await composer.Compose(head, SlotPlan.Catchup(slot.Anchor.Number), heads, token);
                _offGridSkips = 0;
                return;
            default:
                for (ulong i = 0; i < composition.Live + composition.Future; i++)
                {
                    if (AtDepthCap(heads)) return;

                    head = await blocks.Live(head, heads, token);
                }

                ulong childTimestamp = fork?.Timestamp(head.Number + 1) ?? head.Timestamp + _l2BlockSeconds;
                if (childTimestamp != slot.SyncTimestamp)
                {
                    SkipOffGrid(slot, $"the head's child would have timestamp {childTimestamp}, not {slot.SyncTimestamp}");
                    return;
                }

                if (AtDepthCap(heads)) return;

                long lateBy = clock.UtcNowOffset.ToUnixTimeMilliseconds() + timing.ProofTimeMs - ((long)slot.SyncTimestamp * 1000 - timing.SubmissionSlackMs);
                if (lateBy > 0 && _logger.IsWarn) _logger.Warn($"The slot of Sync block {slot.SyncHeight} is composed {lateBy} ms too late for a proof; it posts nothing.");
                await composer.Compose(head, lateBy > 0 ? SlotPlan.Empty(slot.Anchor.Number) : SlotPlan.Steady(new BundleTarget(slot.Anchor.Number + 1, slot.SyncTimestamp), slot.Anchor.Number),
                    heads, token);
                _offGridSkips = 0;
                return;
        }
    }

    /// <summary>Whether the head is as far above what L1 settled as the sequencer may build.</summary>
    private bool AtDepthCap(FollowerHeads heads) => maxSpeculativeDepth != 0 && heads.Head.Number - heads.Safe.Number >= maxSpeculativeDepth;

    private void SkipOffGrid(Slot slot, string reason)
    {
        _offGridSkips++;
        if (_offGridSkips >= OffGridAlarm)
        {
            if (_logger.IsError) _logger.Error($"{_offGridSkips} slots in a row were skipped off the grid; the last, for Sync block {slot.SyncHeight}, because {reason}.");
        }
        else if (_logger.IsWarn) _logger.Warn($"Skipping the Sync block of slot {slot.SyncHeight}: {reason}.");
    }

    private sealed record Slot(EezL1Block Anchor, DateTimeOffset ComposeAt, ulong SyncTimestamp, ulong SyncHeight)
    {
        public bool Composed { get; set; }
    }
}
