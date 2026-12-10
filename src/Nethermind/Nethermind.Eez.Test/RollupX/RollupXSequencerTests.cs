// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.CrossChain;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXSequencerTests
{
    private const ulong Genesis = 1_000;

    /// <summary>Chiado-fast: 5 s L1 slots of five 1 s blocks, settlement prepared after position 2.</summary>
    private static readonly RollupXTiming Chiado = new(5_000, 1_000, 750, 700, 2, 0);

    [TestCase(12_000u, 2_000u, 4_000u, 1_500u, 3u, 0u, 6u, 2u, 6_000, TestName = "Mainnet")]
    [TestCase(5_000u, 1_000u, 750u, 700u, 2u, 0u, 5u, 2u, 2_000, TestName = "Chiado")]
    [TestCase(4_000u, 2_000u, 1_500u, 100u, 1u, 0u, 2u, 0u, 2_000, TestName = "ChiadoSlow")]
    [TestCase(5_000u, 1_000u, 750u, 700u, 2u, 300u, 5u, 2u, 2_300, TestName = "DelayMovesOnlyTheTrigger")]
    public void Timing_UpstreamWorkedExamples_MatchTheLayout(uint l1, uint l2, uint proof, uint slack, uint start, uint delay, uint k, uint future, int triggerMs)
    {
        RollupXTiming timing = new(l1, l2, proof, slack, start, delay);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((timing.K, timing.FutureCount, timing.ProofWindowOpen), Is.EqualTo((k, future, TimeSpan.FromMilliseconds(triggerMs))),
                "rX:crates/eez-driver/src/timing.rs:36-40");
            Assert.That(timing.FindViolation(), Is.Null);
        }
    }

    [TestCase(5_000u, 1_000u, 0u, 700u, 2u, 0u, "must be positive")]
    [TestCase(5_000u, 1_500u, 750u, 700u, 2u, 0u, "whole seconds")]
    [TestCase(5_000u, 2_000u, 750u, 700u, 1u, 0u, "multiple of the L2 block time")]
    [TestCase(2_000u, 2_000u, 750u, 700u, 1u, 0u, "at least 2 L2 blocks")]
    [TestCase(5_000u, 1_000u, 750u, 700u, 0u, 0u, "start position")]
    [TestCase(5_000u, 1_000u, 750u, 700u, 5u, 0u, "start position")]
    [TestCase(5_000u, 1_000u, 750u, 700u, 2u, 1_000u, "start delay")]
    [TestCase(5_000u, 1_000u, 4_500u, 700u, 2u, 0u, "below the L1 block time")]
    [TestCase(10_000u, 5_000u, 5_500u, 100u, 1u, 0u, "of blocks before the Sync block")]
    [TestCase(5_000u, 1_000u, 2_500u, 700u, 3u, 0u, "preparation time")]
    public void Timing_Invalid_IsRefused(uint l1, uint l2, uint proof, uint slack, uint start, uint delay, string rule) =>
        Assert.That(new RollupXTiming(l1, l2, proof, slack, start, delay).FindViolation(), Does.Contain(rule), "rX:crates/eez-driver/src/timing.rs:204");

    [TestCase(9_100UL, false)]
    [TestCase(9_549UL, false)]
    [TestCase(9_550UL, true)]
    [TestCase(9_551UL, true)]
    public void TooLate_OneAbsoluteSubmissionDeadline(ulong nowMs, bool late) =>
        Assert.That(new RollupXTiming(5_000, 1_000, 450, 450, 4, 0).TooLate(10, nowMs), Is.EqualTo(late), "rX:crates/eez-driver/src/sequencer.rs:55");

    [TestCase(0UL, 5UL, SlotCompositionKind.Slot, 2UL, 2UL)]
    [TestCase(3UL, 5UL, SlotCompositionKind.Slot, 0UL, 1UL)]
    [TestCase(1UL, 10UL, SlotCompositionKind.Catchup, 8UL, 0UL)]
    [TestCase(5UL, 5UL, SlotCompositionKind.Idle, 0UL, 0UL)]
    public void Compose_FutureFromTheStartPosition(ulong head, ulong sync, SlotCompositionKind kind, ulong live, ulong future) =>
        Assert.That(Chiado.Compose(head, sync, RollupTiming.MaxBlocksPerCatchup), Is.EqualTo(new SlotComposition(kind, live, future)),
            "rX:crates/eez-driver/src/timing.rs:347");

    [Test]
    public void Slot_ReplacementsAreBoundedAndKeepTheL1Parent()
    {
        RollupXTiming timing = Chiado with { ProofTimeMs = 1_000, StartDelayMs = 800 };
        RollupXSlot first = RollupXSlot.For(L1(7, 100), timing, 1);
        Assert.That((first.Timestamp, first.TriggerAtMs, first.Height), Is.EqualTo((105UL, 102_800UL, 104UL)), "rX:crates/eez-driver/src/slot.rs:247");

        RollupXSlot last = first;
        for (ulong count = 1; count <= RollupXSlot.MaxReplacements; count++)
        {
            last = last.Replacement(timing)!.Value;
            Assert.That((last.Timestamp, last.TriggerAtMs, last.Height, last.Parent.Number, last.Replacements),
                Is.EqualTo((105 + 5 * count, 102_800 + 5_000 * count, 104 + 5 * count, 7UL, count)));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(last.Replacement(timing), Is.Null, "rX:crates/eez-driver/src/slot.rs:267");
            Assert.That((first with { TriggerAtMs = ulong.MaxValue }).Replacement(timing), Is.Null, "an overflow is no opportunity");
        }
    }

    [TestCase(1_000UL, 3_000UL)]
    [TestCase(1_500UL, 3_000UL)]
    [TestCase(2_999UL, 3_000UL)]
    [TestCase(3_000UL, 5_000UL)]
    [TestCase(0UL, 3_000UL)]
    public void NextGridTick_FollowsTheGenesisPhase(ulong nowMs, ulong tickMs) =>
        Assert.That(RollupXSlot.NextGridTickMs(nowMs, 1, new RollupXTiming(12_000, 2_000, 100, 100, 3, 0)), Is.EqualTo(tickMs), "rX:crates/eez-driver/src/slot.rs:419");

    [Test]
    public async Task Advance_OrdinaryClock_ProducesDueBlocksWithEmptySyncPositions()
    {
        Fixture fixture = new(Genesis + 7.5);

        await fixture.Advance(L1(1, Genesis + 100));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Produced, Is.EqualTo(new[] { (1UL, false), (2UL, false), (3UL, false), (4UL, false), (5UL, true), (6UL, false), (7UL, false) }),
                "rX:crates/eez-driver/src/sequencer.rs:1093");
            Assert.That(fixture.Settled, Is.Empty, "the ordinary clock never settles");
        }
    }

    [Test]
    public async Task Advance_OrdinaryClockFarBehind_ProducesAtMostOneCatchupBurst()
    {
        Fixture fixture = new(Genesis + 1_000);

        await fixture.Advance(L1(1, Genesis + 10_000));

        Assert.That(fixture.Heads.Head.Number, Is.EqualTo(RollupTiming.MaxBlocksPerCatchup));
    }

    [Test]
    public async Task Advance_SlotTriggered_ProducesFutureAndSyncAheadAndSettlesToTheNextL1Block()
    {
        Fixture fixture = new(Genesis + 2);
        EezL1Block l1 = L1(7, Genesis);

        DateTimeOffset wake = await fixture.Advance(l1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Produced, Is.EqualTo(new[] { (1UL, false), (2UL, false), (3UL, false), (4UL, false), (5UL, true) }),
                "two due Live blocks, two Future blocks ahead, then the empty Sync block");
            Assert.That(fixture.Settled, Is.EqualTo(new[] { (0UL, 5UL, l1.Hash, new BundleTarget(8, Genesis + 5)) }), "rX:crates/eez-driver/src/sequencer.rs:1580");
            Assert.That(wake, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds((long)Genesis + 6)), "the next grid tick follows the Sync block");
        }
    }

    [Test]
    public async Task Advance_SlotThatMayNotPost_LeavesTheRestToTheOrdinaryClock()
    {
        Fixture fixture = new(Genesis + 2, mayPost: false);

        await fixture.Advance(L1(7, Genesis));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Heads.Head.Number, Is.EqualTo(2UL), "no block is produced ahead of the clock");
            Assert.That(fixture.Settled, Is.Empty);
        }
    }

    [Test]
    public async Task Advance_PolicyDoesNotPrepare_LeavesTheSlotToTheOrdinaryClock()
    {
        Fixture fixture = new(Genesis + 2, prepare: false);

        await fixture.Advance(L1(7, Genesis));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Heads.Head.Number, Is.EqualTo(2UL), "a slot the policy does not prepare is left to the ordinary clock (rX:crates/eez-driver/src/sequencer.rs:1349)");
            Assert.That(fixture.Settled, Is.Empty);
        }
    }

    [Test]
    public async Task Advance_PolicyHintUnavailable_PreparesNothing()
    {
        Fixture fixture = new(Genesis + 2);
        fixture.Policy.ShouldPrepare(Arg.Any<FollowerHeads>(), Arg.Any<BlockHeader>(), Arg.Any<RollupXSlot>(), Arg.Any<CancellationToken>())
            .Returns<bool>(_ => throw new EezSequencerException("no anchor"));

        await fixture.Advance(L1(7, Genesis));

        Assert.That((fixture.Heads.Head.Number, fixture.Settled.Count), Is.EqualTo((2UL, 0)), "an unavailable hint defers the opportunity (sequencer.rs:1353)");
    }

    [TestCase(false, TestName = "Advance_PreparedSlotNotDue_CommitsTheSyncBlockWithoutPosting")]
    [TestCase(true, TestName = "Advance_PreparedSlotUnavailableEvidence_CommitsTheSyncBlockWithoutPosting")]
    public async Task Advance_PreparedSlotNotDue_CommitsTheSyncBlockWithoutPosting(bool unavailable)
    {
        Fixture fixture = new(Genesis + 2, due: false);
        if (unavailable)
            fixture.Policy.IsDue(Arg.Any<FollowerHeads>(), Arg.Any<BlockHeader>(), Arg.Any<ulong>(), Arg.Any<BundleTarget>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
                .Returns<bool>(_ => throw new EezSequencerException("no anchor"));

        await fixture.Advance(L1(7, Genesis));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Heads.Head.Number, Is.EqualTo(5UL), "the Sync block is committed");
            Assert.That(fixture.Settled, Is.Empty, "the final policy decision is authoritative (rX:crates/eez-composer/src/composer.rs:6167)");
        }
    }

    [Test]
    public async Task Advance_SlotNotPrepared_SettlesTheRetainedOrdinaryBlocksWhenDue()
    {
        Fixture fixture = new(Genesis + 7.5, prepare: false);
        EezL1Block l1 = L1(8, Genesis + 5);

        await fixture.Advance(l1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Heads.Head.Number, Is.EqualTo(7UL));
            Assert.That(fixture.Settled, Is.EqualTo(new[] { (0UL, 7UL, l1.Hash, new BundleTarget(9, Genesis + 10)) }),
                "the ordinary blocks up to the last Sync position settle when due (rX:crates/eez-composer/src/composer.rs:1972)");
            _ = fixture.Policy.Received(1).IsDue(fixture.Heads, Arg.Is<BlockHeader>(h => h.Number == 7), 5UL, new BundleTarget(9, Genesis + 10), 8UL, Arg.Any<CancellationToken>());
        }
    }

    [TestCase(false, true, TestName = "Advance_RetainedNotDue_PostsNothing")]
    [TestCase(true, false, TestName = "Advance_RetainedInARecoverySlot_PostsNothing")]
    public async Task Advance_RetainedNotSettled_PostsNothing(bool due, bool mayPost)
    {
        Fixture fixture = new(Genesis + 7.5, mayPost: mayPost, prepare: false, due: due);

        await fixture.Advance(L1(8, Genesis + 5));

        Assert.That(fixture.Settled, Is.Empty);
    }

    [Test]
    public async Task Advance_SlotPosted_DoesNotSettleTheRetainedBlocksAgain()
    {
        Fixture fixture = new(Genesis + 2);

        await fixture.Advance(L1(7, Genesis));

        Assert.That(fixture.Settled, Has.Count.EqualTo(1), "a slot posts one batch (rX:crates/eez-composer/src/composer.rs:1974)");
    }

    [TestCase(7_500UL, 9UL, 10UL)]
    [TestCase(9_299UL, 9UL, 10UL)]
    [TestCase(9_300UL, 9UL, 15UL)]
    [TestCase(29_299UL, 9UL, 30UL)]
    public void PolicyTarget_FirstReachableSlotOnTheTipsChild(ulong nowMs, ulong block, ulong timestamp) =>
        Assert.That(RollupXSequencer.PolicyTarget(L1(8, Genesis + 5), Genesis * 1000 + nowMs, Chiado), Is.EqualTo((BundleTarget?)new BundleTarget(block, Genesis + timestamp)),
            "rX:crates/eez-l1/src/submitter.rs:427");

    [Test]
    public void PolicyTarget_MissedSlotAllowanceSpent_IsUnavailable() =>
        Assert.That(RollupXSequencer.PolicyTarget(L1(8, Genesis + 5), Genesis * 1000 + 29_300, Chiado), Is.Null, "rX:crates/eez-l1/src/submitter.rs:449");

    [TestCase(5UL, true, TestName = "Advance_ReplacementSlotAfterAMissedL1Slot_ReleasesTheTimedOutBatchAndPostsAgain")]
    [TestCase(10UL, false, TestName = "Advance_ReplacementSlotForAnotherTarget_KeepsTheBatch")]
    public async Task Advance_ReplacementSlot_ReleasesOnlyTheBatchItReplaces(ulong targetOffset, bool released)
    {
        Fixture fixture = new(Genesis + 2);
        EezL1Block l1 = L1(7, Genesis);
        await fixture.Advance(l1);
        PostedBatch attempt = new(5, Keccak.Compute("postBatch"), fixture.Heads.Head, new BundleTarget(8, Genesis + targetOffset));
        fixture.Settlement.Outstanding(0).Returns(attempt);
        fixture.Settlement.Release(attempt).Returns(true);

        fixture.At(Genesis + 7.2);
        await fixture.Advance(l1);

        using (Assert.EnterMultipleScope())
        {
            fixture.Settlement.Received(released ? 1 : 0).Release(attempt);
            Assert.That(fixture.Settled[^1], Is.EqualTo((0UL, 10UL, l1.Hash, new BundleTarget(8, Genesis + 10))),
                "the replacement slot settles the same blocks to the next slot on the same parent (rX:crates/eez-composer/src/composer.rs:2457)");
        }
    }

    [TestCase(7.0, true, TestName = "Advance_ReplacementAtTheProofWindow_Releases")]
    [TestCase(9.15, false, TestName = "Advance_ReplacementPastItsSubmissionCutoff_KeepsTheBatch")]
    public void ReplaceTimedOut_WindowBounds(double nowSeconds, bool released)
    {
        Fixture fixture = new(Genesis + nowSeconds);
        EezL1Block l1 = L1(7, Genesis);
        PostedBatch attempt = new(5, Keccak.Compute("postBatch"), fixture.Heads.Head, new BundleTarget(8, Genesis + 5));
        fixture.Settlement.Outstanding(0).Returns(attempt);
        RollupXSlot slot = RollupXSlot.For(l1, Chiado, Genesis).Replacement(Chiado)!.Value;

        fixture.ReplaceTimedOut(slot, l1);

        fixture.Settlement.Received(released ? 1 : 0).Release(attempt);
    }

    [Test]
    public async Task Advance_AtTheSpeculativeDepth_ProducesNothingAhead()
    {
        Fixture fixture = new(Genesis + 2, maxSpeculativeDepth: 1);

        await fixture.Advance(L1(7, Genesis));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Heads.Head.Number, Is.EqualTo(2UL), "the ordinary clock is not bounded, the slot's Future and Sync blocks are");
            Assert.That(fixture.Settled, Is.Empty);
        }
    }

    [Test]
    public async Task Advance_SlotTooLateForItsProof_PostsNothing()
    {
        Fixture fixture = new(Genesis + 4.95);

        await fixture.Advance(L1(7, Genesis));

        Assert.That(fixture.Settled, Is.Empty, "the batch cannot reach the builder before L1 block 8");
    }

    [Test]
    public async Task Advance_BlockCannotBeProduced_LogsAndKeepsTheClock()
    {
        Fixture fixture = new(Genesis + 2) { FailFrom = 2 };

        DateTimeOffset wake = await fixture.Advance(L1(7, Genesis));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Heads.Head.Number, Is.EqualTo(1UL), "production stops at the block that cannot be built");
            Assert.That(wake, Is.GreaterThan(DateTimeOffset.FromUnixTimeSeconds((long)Genesis)),
                "a failed tick is logged and the next tick still comes (rX:crates/eez-driver/src/sequencer.rs:1038,1053)");
        }
    }

    [Test]
    public async Task Advance_SteadySlotWithHeldTransactions_BuildsTheSyncBlockWithThemAndAlwaysSettles()
    {
        IRollupXCrossChain crossChain = Substitute.For<IRollupXCrossChain>();
        ComposedSync content = Content();
        crossChain.Compose(Arg.Any<FollowerHeads>(), Arg.Any<EezL1Block>(), Arg.Any<BundleTarget>(), Arg.Any<Hash256>(), Arg.Any<CancellationToken>()).Returns(content);
        Fixture fixture = new(Genesis + 2, due: false, crossChain: crossChain);
        EezL1Block l1 = L1(7, Genesis);

        await fixture.Advance(l1);

        using (Assert.EnterMultipleScope())
        {
            crossChain.Received(1).Start();
            await crossChain.Received(1).Compose(Arg.Any<FollowerHeads>(), Arg.Is<EezL1Block>(b => b.Hash == l1.Hash), new BundleTarget(8, Genesis + 5), Fixture.SyncPrevRandao, Arg.Any<CancellationToken>());
            Assert.That(fixture.WithCrossChain, Is.EqualTo(new[] { 5UL }), "only the Sync block carries the 0x45 suffix");
            crossChain.Received(1).Begin(content, Arg.Is<BlockHeader>(h => h.Number == 5), Arg.Is<BlockHeader>(h => h.Number == 4), l1.Hash);
            Assert.That(fixture.Settled, Is.EqualTo(new[] { (0UL, 5UL, l1.Hash, new BundleTarget(8, Genesis + 5)) }),
                "a Sync block with groups is settled though the policy finds nothing due: its sources are bound to this L1 parent");
        }
    }

    [Test]
    public async Task Advance_CompositionPastItsBudget_BuildsTheSyncBlockWithoutGroups()
    {
        IRollupXCrossChain crossChain = Substitute.For<IRollupXCrossChain>();
        crossChain.Compose(Arg.Any<FollowerHeads>(), Arg.Any<EezL1Block>(), Arg.Any<BundleTarget>(), Arg.Any<Hash256>(), Arg.Any<CancellationToken>())
            .Returns(static call => UntilCancelled(call.ArgAt<CancellationToken>(4)));
        Fixture fixture = new(Genesis + 2, due: false, crossChain: crossChain);

        await fixture.Advance(L1(7, Genesis)).WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.WithCrossChain, Is.Empty, "the Sync block is built empty rather than late");
            crossChain.DidNotReceiveWithAnyArgs().Begin(null!, null!, null!, null!);
        }
    }

    [Test]
    public void SyncTransactions_HistoryImportComesBeforeTheCrossChainSuffix()
    {
        byte[] import = [0x46];
        byte[][] suffix = [[0x45, 0x01], [0x02]];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(RollupXBlocks.SyncTransactions([import], suffix), Is.EqualTo(new[] { import, suffix[0], suffix[1] }),
                "the 0x46 import must be transaction zero; the 0x45 groups follow it");
            Assert.That(RollupXBlocks.SyncTransactions([import], null), Is.EqualTo(new[] { import }));
            Assert.That(RollupXBlocks.SyncTransactions([], suffix), Is.EqualTo(suffix));
        }
    }

    [TestCase(1_002_000UL, 1_550, TestName = "BeforeTheReserve")]
    [TestCase(1_003_550UL, 0, TestName = "AtTheReserve")]
    [TestCase(1_004_000UL, 0, TestName = "InsideTheReserve")]
    public void ComposeBudget_EndsAtTheSubmissionDeadlineLessTheProofTime(ulong nowMs, int budgetMs) =>
        Assert.That(RollupXSequencer.ComposeBudget(Chiado, new BundleTarget(8, Genesis + 5), nowMs), Is.EqualTo(TimeSpan.FromMilliseconds(budgetMs)));

    [Test]
    public async Task Advance_SlotThatPostsNothing_ComposesNothing()
    {
        IRollupXCrossChain crossChain = Substitute.For<IRollupXCrossChain>();
        Fixture fixture = new(Genesis + 2, mayPost: false, crossChain: crossChain);

        await fixture.Advance(L1(7, Genesis));

        await crossChain.DidNotReceive().Compose(Arg.Any<FollowerHeads>(), Arg.Any<EezL1Block>(), Arg.Any<BundleTarget>(), Arg.Any<Hash256>(), Arg.Any<CancellationToken>());
    }

    [TestCase(false, TestName = "Advance_SyncBlockWithGroupsFailsToBuild_BuildsItEmptyAndReturnsTheSources")]
    [TestCase(true, TestName = "Advance_SyncBlockWithGroupsTimesOut_BuildsItEmptyAndReturnsTheSources")]
    public async Task Advance_SyncBlockWithGroupsFailsToBuild_BuildsItEmptyAndReturnsTheSources(bool timesOut)
    {
        IRollupXCrossChain crossChain = Substitute.For<IRollupXCrossChain>();
        ComposedSync content = Content();
        crossChain.Compose(Arg.Any<FollowerHeads>(), Arg.Any<EezL1Block>(), Arg.Any<BundleTarget>(), Arg.Any<Hash256>(), Arg.Any<CancellationToken>()).Returns(content);
        Fixture fixture = new(Genesis + 2, due: false, crossChain: crossChain) { FailCrossChain = true, CrossChainTimesOut = timesOut };

        await fixture.Advance(L1(7, Genesis));

        using (Assert.EnterMultipleScope())
        {
            crossChain.Received(1).Abandon(content);
            crossChain.DidNotReceive().Begin(Arg.Any<ComposedSync>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<Hash256>());
            Assert.That(fixture.Produced[^1], Is.EqualTo((5UL, true)));
            Assert.That(fixture.Settled, Is.Empty, "the empty Sync block follows the policy, which finds nothing due");
        }
    }

    [Test]
    public async Task Advance_FailedAttempt_ReplacesItsSyncBlockWithAnEmptySibling()
    {
        IRollupXCrossChain crossChain = Substitute.For<IRollupXCrossChain>();
        Fixture fixture = new(Genesis + 2, mayPost: false, crossChain: crossChain);
        BlockHeader parent = Build.A.BlockHeader.WithNumber(4).WithTimestamp(Genesis + 4).TestObject;
        BlockHeader sync = Build.A.BlockHeader.WithParent(parent).WithTimestamp(Genesis + 5).WithExtraData([0x45]).TestObject;
        await fixture.Heads.SetHead(sync);
        CrossChainAttempt attempt = new(Content(), sync, parent, Keccak.Compute("l1 7"));
        crossChain.TakeFailed(fixture.Heads).Returns(attempt, (CrossChainAttempt?)null);

        await fixture.Advance(L1(7, Genesis));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Produced[0], Is.EqualTo((5UL, true)), "the empty Sync block builds on the failed one's parent (rX:crates/eez-composer/src/composer.rs:2457)");
            crossChain.Received(1).Replaced(attempt);
            Assert.That(fixture.Heads.Head.Hash, Is.Not.EqualTo(sync.Hash));
        }
    }

    private static async Task<ComposedSync?> UntilCancelled(CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        return null;
    }

    private static ComposedSync Content() => new([[0x45, 0x01]], [], [], []);

    private static EezL1Block L1(ulong number, ulong timestamp) => new()
    {
        Number = number,
        Hash = Keccak.Compute($"l1 {number} {timestamp}"),
        ParentHash = Keccak.Compute($"l1 {number - 1}"),
        Timestamp = timestamp,
        MixHash = Keccak.Zero,
    };

    private sealed class Fixture : IRollupXBlocks
    {
        private readonly ManualTimestamper _clock;
        private readonly RollupXSequencer _sequencer;

        public Fixture(double nowSeconds, bool mayPost = true, ulong maxSpeculativeDepth = 0, bool prepare = true, bool due = true,
            IRollupXCrossChain? crossChain = null)
        {
            _clock = new ManualTimestamper(DateTimeOffset.FromUnixTimeMilliseconds((long)(nowSeconds * 1000)).UtcDateTime);
            BlockHeader genesis = Build.A.BlockHeader.WithNumber(0).WithTimestamp(Genesis).TestObject;
            Heads = new FollowerHeads(Substitute.For<IEezL2Engine>(), Substitute.For<IBlockTree>(), genesis);
            IRollupXSlotSettlement settlement = Settlement;
            settlement.BeginSlot(Arg.Any<FollowerHeads>(), Arg.Any<ulong>()).Returns(mayPost);
            settlement.Settle(Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<EezL1Block>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Settled.Add((call.ArgAt<BlockHeader>(0).Number, call.ArgAt<BlockHeader>(1).Number, call.ArgAt<EezL1Block>(2).Hash, call.ArgAt<BundleTarget>(3)));
                    return Task.CompletedTask;
                });
            Policy.ShouldPrepare(Arg.Any<FollowerHeads>(), Arg.Any<BlockHeader>(), Arg.Any<RollupXSlot>(), Arg.Any<CancellationToken>()).Returns(prepare);
            Policy.IsDue(Arg.Any<FollowerHeads>(), Arg.Any<BlockHeader>(), Arg.Any<ulong>(), Arg.Any<BundleTarget>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(due);
            _sequencer = new RollupXSequencer(Chiado, this, settlement, Policy, _clock, Genesis, maxSpeculativeDepth, LimboLogs.Instance, crossChain);
        }

        public FollowerHeads Heads { get; }

        public IRollupXSettlementPolicy Policy { get; } = Substitute.For<IRollupXSettlementPolicy>();

        public IRollupXSlotSettlement Settlement { get; } = Substitute.For<IRollupXSlotSettlement>();

        public void At(double nowSeconds) => _clock.Set(DateTimeOffset.FromUnixTimeMilliseconds((long)(nowSeconds * 1000)).UtcDateTime);

        public void ReplaceTimedOut(RollupXSlot slot, EezL1Block l1) => _sequencer.ReplaceTimedOut(slot, Heads, l1);

        public List<(ulong Number, bool Empty)> Produced { get; } = [];

        public ulong FailFrom { get; init; } = ulong.MaxValue;

        public bool FailCrossChain { get; init; }

        public bool CrossChainTimesOut { get; init; }

        public List<ulong> WithCrossChain { get; } = [];

        public List<(ulong Cursor, ulong Sync, Hash256 Parent, BundleTarget Target)> Settled { get; } = [];

        public Task<DateTimeOffset> Advance(EezL1Block l1) => _sequencer.Advance(Heads, l1, CancellationToken.None);

        public static readonly Hash256 SyncPrevRandao = Keccak.Compute("origin of the Sync block");

        public Task<Hash256> PrevRandao(BlockHeader parent, EezL1Block l1, CancellationToken token) => Task.FromResult(SyncPrevRandao);

        public async Task<BlockHeader> Produce(BlockHeader parent, bool empty, EezL1Block l1, FollowerHeads heads, CancellationToken token, byte[][]? crossChain = null)
        {
            if (parent.Number + 1 >= FailFrom) throw new EezSequencerException("The interval's blobs are full.");
            if (crossChain is not null && FailCrossChain)
                throw CrossChainTimesOut ? new OperationCanceledException("A read timed out.") : new EezSequencerException("A 0x45 transaction does not execute.");
            BlockHeader block = Build.A.BlockHeader.WithParent(parent).WithTimestamp(parent.Timestamp + 1).WithExtraData(crossChain is null ? [] : [0x45]).TestObject;
            Produced.Add((block.Number, empty));
            if (crossChain is not null) WithCrossChain.Add(block.Number);
            await heads.SetHead(block);
            return block;
        }
    }
}
