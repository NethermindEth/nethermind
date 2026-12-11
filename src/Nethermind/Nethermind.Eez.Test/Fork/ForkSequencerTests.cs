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
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Eez.Test.Fork;

public class ForkSequencerTests
{
    /// <summary>12 s L1, 2 s L2: six blocks a slot, one Future block, four Live ones, composed 8 s after the anchor.</summary>
    private static readonly RollupTiming Timing = new(12_000, 2_000, 2_000, 1_000);

    private IBlockTree _chain = null!;
    private FollowerHeads _heads = null!;
    private FakeSequencedBlocks _blocks = null!;
    private FakeComposer _composer = null!;
    private ManualTimestamper _clock = null!;
    private ForkAnchor _fork = null!;

    [SetUp]
    public void SetUp()
    {
        _chain = Build.A.BlockTree().OfChainLength(5).TestObject;
        BlockHeader f = _chain.Head!.Header;
        ChainEngine engine = new(_chain);
        _heads = new FollowerHeads(engine, _chain, f);
        _blocks = new FakeSequencedBlocks(engine);
        _composer = new FakeComposer(_blocks);
        _fork = ForkChainFixture.Anchor with { Number = f.Number, Hash = f.Hash!, FirstEraTimestamp = f.Timestamp + 7 + 1_000 };
        _clock = new ManualTimestamper(DateTimeOffset.FromUnixTimeSeconds((long)_fork.FirstEraTimestamp).UtcDateTime);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Sequencer_FirstSlot_ComposesTheFirstEraBlockOnF()
    {
        EezL1Block anchor = Anchor(slotsAfterFirstEraBlock: 0);
        _clock.Add(TimeSpan.FromSeconds(-4));

        await Sequencer().Advance(_heads, anchor, TestContext.CurrentContext.CancellationToken);

        Assert.That(_composer.Calls, Has.Count.EqualTo(1), "the first era block is the first slot's Sync block");
        (BlockHeader parent, SlotPlan plan) = _composer.Calls[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parent.Hash, Is.EqualTo(_fork.Hash), "composed on the fork block, whose timestamp is not two seconds before S0");
            Assert.That(plan, Is.EqualTo(SlotPlan.Steady(new BundleTarget(anchor.Number + 1, _fork.FirstEraTimestamp), anchor.Number)), "the Sync block carries S0");
        }
    }

    [TestCase(1UL)]
    [TestCase(2UL)]
    [CancelAfter(30_000)]
    public async Task Sequencer_SyncHeights_FromFirstEraBlock(ulong slots)
    {
        EezL1Block anchor = Anchor(slotsAfterFirstEraBlock: slots);
        _clock.Add(TimeSpan.FromSeconds(12 * slots - 4));

        await Sequencer().Advance(_heads, anchor, TestContext.CurrentContext.CancellationToken);

        Assert.That(_composer.Calls[0].Parent.Number + 1, Is.EqualTo(_fork.FirstEraNumber + Timing.K * slots), "S0 + 12k is the Sync block N + 6k");
    }

    [TestCase(2UL, TestName = "OneBlockAfterASyncPosition")]
    [TestCase(1UL, TestName = "OffTheBlockTime")]
    public void Sequencer_OffGrid_Throws(ulong seconds) =>
        Assert.That(() => Sequencer().Advance(_heads, Anchor(0) with { Timestamp = _fork.FirstEraTimestamp - 12 + seconds }, TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<EezSequencerException>().With.Message.Contains("first era block"), "an L1 block off the S0 grid stops the sequencer");

    [Test]
    [CancelAfter(30_000)]
    public async Task Sequencer_BeforeTheFirstEraBlock_ArmsNoSlot()
    {
        _clock.Add(TimeSpan.FromSeconds(-8));
        Rollup0Sequencer sequencer = Sequencer();

        await sequencer.Advance(_heads, Anchor(0) with { Timestamp = _fork.FirstEraTimestamp - 24 }, TestContext.CurrentContext.CancellationToken);
        _clock.Add(TimeSpan.FromSeconds(30));
        await sequencer.Advance(_heads, null, TestContext.CurrentContext.CancellationToken);

        Assert.That((_heads.Head.Number, _composer.Calls.Count), Is.EqualTo((_fork.Number, 0)), "no slot was armed: nothing is composed or produced, even after the time a slot would be due");
    }

    private Rollup0Sequencer Sequencer() => new(Timing, _chain, _blocks, _composer, _clock, 0, LimboLogs.Instance, _fork);

    /// <summary>The L1 block whose successor carries the Sync block <paramref name="slotsAfterFirstEraBlock"/> slots after S0.</summary>
    private EezL1Block Anchor(ulong slotsAfterFirstEraBlock) =>
        new() { Number = 10 + slotsAfterFirstEraBlock, Hash = Keccak.Compute($"L1 block {slotsAfterFirstEraBlock}"), Timestamp = _fork.FirstEraTimestamp - 12 + 12 * slotsAfterFirstEraBlock };

    private sealed class FakeComposer(FakeSequencedBlocks blocks) : ISyncSlotComposer
    {
        public List<(BlockHeader Parent, SlotPlan Plan)> Calls { get; } = [];

        public Task<BlockHeader> Compose(BlockHeader parent, SlotPlan plan, FollowerHeads heads, CancellationToken token)
        {
            Calls.Add((parent, plan));
            return blocks.Sync(parent, new DerivedBlock(Address.Zero, [], []), heads);
        }
    }
}
