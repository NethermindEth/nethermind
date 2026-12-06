// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.CrossChain;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Logging;

namespace Nethermind.Eez.Sequencer;

/// <summary>
/// The RollupX sequencer. An ordinary clock on the genesis-phased L2 grid produces every block whose timestamp has come,
/// up to <see cref="RollupTiming.MaxBlocksPerCatchup"/> a tick, with Sync positions empty; it never waits for L1,
/// settlement or the speculative depth. Each new L1 block N arms a slot whose Sync block has the timestamp of N + 1; at
/// N's timestamp plus the proof window the slot's due blocks are completed up to its cutoff and, when a batch may be
/// posted, its Future blocks and Sync block are produced ahead and the batch settling them is proven and posted to
/// N + 1 in the background. While no new L1 block arrives the slot is retried a bounded number of L1 slots later on the
/// same parent. A slot too late for its proof gets an empty Sync block and no batch; a head off the slot's grid skips it.
/// </summary>
internal sealed class RollupXSequencer(
    RollupXTiming timing,
    IRollupXBlocks blocks,
    IRollupXSlotSettlement settlement,
    IRollupXSettlementPolicy policy,
    ITimestamper clock,
    ulong genesisTimestamp,
    ulong maxSpeculativeDepth,
    ILogManager logManager,
    IRollupXCrossChain? crossChain = null) : IEezSequencer, IAsyncDisposable
{
    private const int OffGridAlarm = 3;

    /// <summary>The most blocks one retained batch settles, the window ceiling.</summary>
    private const ulong MaxRetainedBlocks = RollupXSettlementPlanner.MaxWindowBlocks;

    /// <summary>The time a proven batch still needs to be signed and delivered.</summary>
    internal const ulong PostProofReserveMs = 150;

    private readonly ILogger _logger = logManager.GetClassLogger<RollupXSequencer>();
    private RollupXSlot? _pending;
    private Hash256? _l1Seen;
    private ulong _nextTickMs;
    private Task _settling = Task.CompletedTask;
    private bool? _slotOpen;
    private bool _postedThisSlot;
    private int _offGridSkips;

    /// <summary>The batch being settled, completed when there is none.</summary>
    internal Task Settling => _settling;

    public async Task<DateTimeOffset> Advance(FollowerHeads heads, EezL1Block? latestL1, CancellationToken token)
    {
        if (latestL1 is not { } l1)
        {
            return clock.UtcNowOffset + TimeSpan.FromMilliseconds(timing.L2BlockTimeMs);
        }

        if (l1.Hash != _l1Seen)
        {
            _l1Seen = l1.Hash;
            Arm(l1);
        }

        if (crossChain is not null)
        {
            crossChain.Start();
            try
            {
                await ReplaceFailed(heads, l1, token);
            }
            catch (EezSequencerException e)
            {
                if (_logger.IsError) _logger.Error($"The Sync block of a failed cross-chain attempt was not replaced: {e.Message}");
            }
        }

        if (_pending is { } slot && NowMs >= slot.TriggerAtMs)
        {
            _pending = slot.Replacement(timing);
            if (_pending is null && _logger.IsInfo) _logger.Info($"The slots anchored at L1 block {slot.Parent.Number} are spent; the next L1 block arms the next one.");
            _slotOpen = null;
            _postedThisSlot = false;
            ReplaceTimedOut(slot, heads, l1);
            try
            {
                await Position(slot, heads, l1, token);
            }
            catch (EezSequencerException e)
            {
                if (_logger.IsWarn) _logger.Warn($"The slot of Sync block {slot.Height} is deferred: {e.Message}");
            }

            try
            {
                await Retained(heads, l1, token);
            }
            catch (EezSequencerException e)
            {
                if (_logger.IsWarn) _logger.Warn($"The retained ordinary blocks are not settled this slot: {e.Message}");
            }
        }

        ulong now = NowMs;
        if (now >= _nextTickMs)
        {
            try
            {
                await Ordinary(now, heads, l1, token);
            }
            catch (EezSequencerException e)
            {
                if (_logger.IsError) _logger.Error($"Ordinary block production failed: {e.Message}");
            }

            _nextTickMs = RollupXSlot.NextGridTickMs(NowMs, heads.Head.Timestamp, timing);
        }

        ulong wake = _pending is { } next && next.TriggerAtMs < _nextTickMs ? next.TriggerAtMs : _nextTickMs;
        return DateTimeOffset.FromUnixTimeMilliseconds((long)wake);
    }

    private ulong NowMs => (ulong)clock.UtcNowOffset.ToUnixTimeMilliseconds();

    private void Arm(EezL1Block l1)
    {
        if (_pending is { Replacements: 0 } superseded && _logger.IsWarn)
        {
            _logger.Warn($"L1 block {l1.Number} arrived before the slot of Sync block {superseded.Height} was prepared; the newest L1 block wins.");
        }

        _pending = RollupXSlot.For(l1, timing, genesisTimestamp);
    }

    /// <summary>Every block whose timestamp has come, with Sync positions empty.</summary>
    private async Task Ordinary(ulong nowMs, FollowerHeads heads, EezL1Block l1, CancellationToken token)
    {
        for (ulong i = 0; i < RollupTiming.MaxBlocksPerCatchup; i++)
        {
            if (heads.Head.Timestamp + timing.L2BlockSeconds > nowMs / 1000) return;
            await Produce(heads, l1, token);
        }
    }

    /// <summary>Completes the slot up to its cutoff, then decides whether it settles and, if so, produces the rest ahead.</summary>
    private async Task Position(RollupXSlot slot, FollowerHeads heads, EezL1Block l1, CancellationToken token)
    {
        if (slot.Parent.Hash != l1.Hash) return;
        BlockHeader parent = heads.Head;
        if (parent.Number >= slot.Height) return;

        ulong reserved = timing.FutureCount + 1UL;
        ulong cutoff = slot.Height > reserved ? slot.Height - reserved : 0;
        ulong steadyFrom = slot.Height > timing.K ? slot.Height - timing.K : 0;
        for (ulong i = 0; i < RollupTiming.MaxBlocksPerCatchup && heads.Head.Number < cutoff; i++)
        {
            if (heads.Head.Timestamp + timing.L2BlockSeconds > NowMs / 1000 || heads.Head.Number >= steadyFrom && AtDepthCap(heads))
            {
                return;
            }

            await Produce(heads, l1, token);
        }

        parent = heads.Head;
        if (parent.Number < cutoff || parent.Number >= slot.Height) return;
        if (parent.Timestamp + (slot.Height - parent.Number) * timing.L2BlockSeconds != slot.Timestamp)
        {
            if (_logger.IsDebug) _logger.Debug($"Block {parent.Number} is not on the grid of Sync block {slot.Height} at {slot.Timestamp}; the slot is not prepared.");
            return;
        }

        bool prepare = NowMs + PostProofReserveMs < timing.DeadlineMs(slot.Timestamp) && SlotOpen(heads, l1)
            && await ShouldPrepare(heads, parent, slot, token);
        if (_logger.IsInfo) _logger.Info($"The slot of Sync block {slot.Height} is decided at block {parent.Number}: {(prepare ? "it settles" : "it posts nothing")}.");
        if (prepare && !timing.TooLate(slot.Timestamp, NowMs))
        {
            await Suffix(slot, heads, l1, token);
        }
    }

    private async Task Suffix(RollupXSlot slot, FollowerHeads heads, EezL1Block l1, CancellationToken token)
    {
        BlockHeader head = heads.Head;
        SlotComposition composition = timing.Compose(head.Number, slot.Height, RollupTiming.MaxBlocksPerCatchup);
        switch (composition.Kind)
        {
            case SlotCompositionKind.Idle:
                return;
            case SlotCompositionKind.Catchup:
                ulong terminal = head.Number + composition.Blocks;
                for (ulong i = 0; i < composition.Live; i++)
                {
                    head = await Produce(heads, l1, token);
                }

                if (head.Number + 1 != terminal)
                {
                    SkipOffGrid(slot, $"the head moved to {head.Number} during the catch-up to {terminal}");
                    return;
                }

                ulong syncTimestamp = head.Timestamp + timing.L2BlockSeconds;
                bool steady = terminal == slot.Height && syncTimestamp == slot.Timestamp && !timing.TooLate(syncTimestamp, NowMs) && !AtDepthCap(heads);
                await Sync(heads, l1, steady ? (slot.Parent, new BundleTarget(slot.Parent.Number + 1, slot.Timestamp)) : (l1, Next(l1)), token);
                return;
            default:
                for (ulong i = 0; i < composition.Live + composition.Future; i++)
                {
                    if (AtDepthCap(heads)) return;
                    head = await Produce(heads, l1, token);
                }

                if (AtDepthCap(heads)) return;
                if (head.Timestamp + timing.L2BlockSeconds != slot.Timestamp)
                {
                    SkipOffGrid(slot, $"the head's child would have timestamp {head.Timestamp + timing.L2BlockSeconds}, not {slot.Timestamp}");
                    return;
                }

                bool late = timing.TooLate(slot.Timestamp, NowMs);
                if (late && _logger.IsWarn) _logger.Warn($"The slot of Sync block {slot.Height} is too late for L1 block {slot.Parent.Number + 1}; it posts nothing.");
                await Sync(heads, l1, late ? null : (slot.Parent, new BundleTarget(slot.Parent.Number + 1, slot.Timestamp)), token);
                return;
        }
    }

    /// <summary>
    /// The Sync block, with the cross-chain groups composed for <paramref name="posting"/> when it is set, then the batch
    /// settling up to it in the background. A Sync block with groups is always settled: its 0x45 transactions hold only
    /// for the L1 parent they were built for.
    /// </summary>
    private async Task Sync(FollowerHeads heads, EezL1Block l1, (EezL1Block Parent, BundleTarget Target)? posting, CancellationToken token)
    {
        BlockHeader cursor = heads.Safe;
        BlockHeader parent = heads.Head;
        ComposedSync? content = posting is { } composing && crossChain is not null ? await Compose(heads, l1, composing.Parent, composing.Target, token) : null;
        BlockHeader sync;
        try
        {
            sync = await blocks.Produce(parent, true, l1, heads, token, content?.Suffix);
        }
        catch (Exception e) when (content is not null && e is not OperationCanceledException)
        {
            crossChain!.Abandon(content);
            if (_logger.IsWarn) _logger.Warn($"The Sync block after {parent.Number} was built without its cross-chain groups: {e.Message}");
            content = null;
            sync = await blocks.Produce(parent, true, l1, heads, token);
        }

        if (content is not null) crossChain!.Begin(content, sync, parent, posting!.Value.Parent.Hash);
        _offGridSkips = 0;
        if (posting is { } post && (content is not null || await IsDue(heads, sync, sync.Number, post.Target, post.Parent.Number, token)))
        {
            _postedThisSlot = true;
            _settling = Settle(cursor, sync, post.Parent, post.Target, token);
        }
    }

    /// <summary>
    /// The slot's cross-chain content, composed within <see cref="ComposeBudget"/>: a composition that runs out of time
    /// yields none, and the Sync block is built empty rather than late.
    /// </summary>
    /// <param name="l1">The latest L1 block, which selects the Sync block's L1 origin and so its PREVRANDAO.</param>
    private async Task<ComposedSync?> Compose(FollowerHeads heads, EezL1Block l1, EezL1Block parent, BundleTarget target, CancellationToken token)
    {
        TimeSpan budget = ComposeBudget(timing, target, NowMs);
        if (budget <= TimeSpan.Zero)
        {
            if (_logger.IsDebug) _logger.Debug($"No time is left to compose the cross-chain groups of the Sync block after {heads.Head.Number}.");
            return null;
        }

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(budget);
        try
        {
            Hash256 prevRandao = await blocks.PrevRandao(heads.Head, l1, deadline.Token);
            return await crossChain!.Compose(heads, parent, target, prevRandao, deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (_logger.IsWarn) _logger.Warn($"The cross-chain groups of the Sync block after {heads.Head.Number} were not composed within {budget}; the block is built without them.");
            return null;
        }
    }

    /// <summary>
    /// The time left to compose a Sync slot's cross-chain groups: up to the batch's submission deadline for
    /// <paramref name="target"/>, less the proof time the batch still needs after them.
    /// </summary>
    internal static TimeSpan ComposeBudget(RollupXTiming timing, BundleTarget target, ulong nowMs)
    {
        ulong deadline = timing.DeadlineMs(target.Timestamp);
        ulong end = deadline > timing.ProofTimeMs ? deadline - timing.ProofTimeMs : 0;
        return end > nowMs ? TimeSpan.FromMilliseconds(end - nowMs) : TimeSpan.Zero;
    }

    /// <summary>
    /// Settles the ordinary blocks the clock produced up to the last Sync position when the slot posted nothing and the
    /// policy finds them due, to the first L1 slot the batch can still reach.
    /// </summary>
    /// <remarks>rX:crates/eez-composer/src/composer.rs:1972, rX:crates/eez-driver/src/sequencer.rs:1061.</remarks>
    private async Task Retained(FollowerHeads heads, EezL1Block l1, CancellationToken token)
    {
        if (_postedThisSlot || !SlotOpen(heads, l1)) return;

        BlockHeader cursor = heads.Safe;
        BlockHeader head = heads.Head;
        ulong reach = cursor.Number > ulong.MaxValue - MaxRetainedBlocks ? ulong.MaxValue : cursor.Number + MaxRetainedBlocks;
        ulong boundary = Math.Min(head.Number, reach) / timing.K * timing.K;
        if (boundary <= cursor.Number) return;

        if (PolicyTarget(l1, NowMs, timing) is not { } target)
        {
            if (_logger.IsWarn) _logger.Warn($"No L1 slot after block {l1.Number} is still reachable; L2 blocks {cursor.Number + 1}-{boundary} stay retained.");
            return;
        }

        if (await IsDue(heads, head, boundary, target, l1.Number, token))
        {
            _postedThisSlot = true;
            _settling = Settle(cursor, head, l1, target, token);
        }
    }

    /// <summary>
    /// The first L1 slot after <paramref name="l1"/> a batch prepared now can still reach, on the child of
    /// <paramref name="l1"/> as the proof binds its parent; <see langword="null"/> once more slots than a missed-slot
    /// replacement allows have passed.
    /// </summary>
    /// <remarks>rX:crates/eez-l1/src/submitter.rs:427.</remarks>
    internal static BundleTarget? PolicyTarget(EezL1Block l1, ulong nowMs, RollupXTiming timing)
    {
        ulong tipMs = l1.Timestamp * 1000;
        ulong ready = nowMs + timing.SubmissionSlackMs;
        ulong offset = (ready > tipMs ? ready - tipMs : 0) / timing.L1BlockTimeMs + 1;
        return offset > RollupXSlot.MaxReplacements + 1 ? null : new BundleTarget(l1.Number + 1, (tipMs + offset * timing.L1BlockTimeMs) / 1000);
    }

    /// <summary>
    /// Releases the batch posted to the L1 slot this replacement slot follows once that slot passed with no new L1 block:
    /// the replacement settles the same blocks again to the next slot on the same parent, while the original is still
    /// followed and the cursor confirms it if it lands after all.
    /// </summary>
    /// <remarks>rX:crates/eez-composer/src/composer.rs:2457, rX:crates/eez-l1/src/submitter.rs:768.</remarks>
    internal void ReplaceTimedOut(RollupXSlot slot, FollowerHeads heads, EezL1Block l1)
    {
        if (slot.Replacements == 0 || !_settling.IsCompleted || settlement.Outstanding(heads.Safe.Number) is not { } attempt) return;

        ulong l1Seconds = timing.L1BlockTimeMs / 1000;
        if (attempt.Target.Block != slot.Parent.Number + 1 || attempt.Target.Timestamp + l1Seconds != slot.Timestamp) return;

        ulong now = NowMs;
        ulong opens = attempt.Target.Timestamp * 1000 + (ulong)timing.ProofWindowOpen.TotalMilliseconds;
        if (now < opens || now + PostProofReserveMs >= timing.DeadlineMs(slot.Timestamp)) return;
        if (l1.Hash != slot.Parent.Hash || slot.Timestamp < l1.Timestamp + 2 * l1Seconds || heads.Safe.Number >= attempt.SyncHeight) return;

        if (settlement.Release(attempt) && _logger.IsInfo)
            _logger.Info($"Batch {attempt.Transaction} to L1 block {attempt.Target.Block} at {attempt.Target.Timestamp} saw no L1 block; L2 blocks above {heads.Safe.Number} are posted again to {slot.Timestamp}.");
    }

    /// <summary>Whether this slot may post, decided once per slot since starting a slot recovers a failed batch.</summary>
    private bool SlotOpen(FollowerHeads heads, EezL1Block l1) => _slotOpen ??= _settling.IsCompleted && settlement.BeginSlot(heads, l1.Number);

    /// <remarks>An unavailable hint keeps the paced path: the slot is not prepared (rX:crates/eez-driver/src/sequencer.rs:1349).</remarks>
    private async Task<bool> ShouldPrepare(FollowerHeads heads, BlockHeader parent, RollupXSlot slot, CancellationToken token)
    {
        try
        {
            return await policy.ShouldPrepare(heads, parent, slot, token);
        }
        catch (EezSequencerException e)
        {
            if (_logger.IsWarn) _logger.Warn($"The preparation hint of Sync block {slot.Height} is unavailable: {e.Message}");
            return false;
        }
    }

    /// <remarks>Unavailable evidence preserves the pending work: nothing is posted (rX:crates/eez-composer/src/composer.rs:6170).</remarks>
    private async Task<bool> IsDue(FollowerHeads heads, BlockHeader tip, ulong terminal, BundleTarget target, ulong l1Number, CancellationToken token)
    {
        try
        {
            return await policy.IsDue(heads, tip, terminal, target, l1Number, token);
        }
        catch (EezSequencerException e)
        {
            if (_logger.IsWarn) _logger.Warn($"The settlement policy evidence up to L2 block {terminal} is unavailable: {e.Message}");
            return false;
        }
    }

    private async Task Settle(BlockHeader cursor, BlockHeader sync, EezL1Block parent, BundleTarget target, CancellationToken token)
    {
        try
        {
            await settlement.Settle(cursor, sync, parent, target, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            crossChain?.NotPosted(cursor.Number, sync.Number);
            if (_logger.IsWarn) _logger.Warn($"L2 blocks {cursor.Number + 1}-{sync.Number} were not posted this slot: {e.Message}");
        }
    }

    /// <summary>
    /// Replaces the Sync block of a failed cross-chain attempt, while it is still above the cursor, with an empty Sync block
    /// on the same parent, which becomes the head; its sources then wait again.
    /// </summary>
    /// <remarks>rX:crates/eez-composer/src/composer.rs:2457.</remarks>
    private async Task ReplaceFailed(FollowerHeads heads, EezL1Block l1, CancellationToken token)
    {
        if (!_settling.IsCompleted || crossChain!.TakeFailed(heads) is not { } failed) return;

        BlockHeader replacement = await blocks.Produce(failed.Parent, true, l1, heads, token);
        crossChain.Replaced(failed);
        if (_logger.IsWarn) _logger.Warn($"Sync block {failed.Height} with cross-chain groups did not settle; empty Sync block {replacement.Hash} replaces it.");
    }

    /// <summary>The first L1 block after <paramref name="l1"/>, which a catch-up batch posted now aims at.</summary>
    private BundleTarget Next(EezL1Block l1) => new(l1.Number + 1, l1.Timestamp + timing.L1BlockTimeMs / 1000);

    private Task<BlockHeader> Produce(FollowerHeads heads, EezL1Block l1, CancellationToken token) =>
        blocks.Produce(heads.Head, (heads.Head.Number + 1) % timing.K == 0, l1, heads, token);

    /// <summary>Whether the head is as far above what L1 settled as a slot may build ahead.</summary>
    private bool AtDepthCap(FollowerHeads heads) => maxSpeculativeDepth != 0 && heads.Head.Number - heads.Safe.Number >= maxSpeculativeDepth;

    private void SkipOffGrid(RollupXSlot slot, string reason)
    {
        _offGridSkips++;
        if (_offGridSkips >= OffGridAlarm)
        {
            if (_logger.IsError) _logger.Error($"{_offGridSkips} slots in a row were skipped off the grid; the last, for Sync block {slot.Height}, because {reason}.");
        }
        else if (_logger.IsWarn)
        {
            _logger.Warn($"Skipping the Sync block of slot {slot.Height}: {reason}.");
        }
    }

    /// <summary>Waits for the batch being settled to stop, which cancelling the driver ends.</summary>
    public async ValueTask DisposeAsync() => await _settling;
}
