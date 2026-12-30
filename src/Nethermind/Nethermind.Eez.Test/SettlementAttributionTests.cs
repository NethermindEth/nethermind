// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class SettlementAttributionTests
{
    private const ulong Block = 76;
    private static readonly Hash256 BlockHash = Keccak.Compute("block");
    private static readonly Hash256 OtherFork = Keccak.Compute("other fork");
    private static readonly ValueHash256 A = Root(0x0a);
    private static readonly ValueHash256 B = Root(0x0b);
    private static readonly ValueHash256 C = Root(0x0c);
    private static readonly ValueHash256 D = Root(0x0d);

    [TestCaseSource(nameof(Runs))]
    public void Attribute_ClaimedChain_SettlesTheRunThatRan(ValueHash256[] claimed, ValueHash256[] settled, L1Settlement expected, ProducingSlice? effects, string rule)
    {
        L1Settlement settlement = Settle(claimed, settled);
        Assert.That(settlement, Is.EqualTo(expected), rule);
        if (effects is not null) Assert.That(settlement.Effects, Is.EqualTo(effects), "the skipped effects are the ones the competitor settled");
    }

    [TestCase(new byte[] { 0x0b }, new byte[0], TestName = "Attribute_NothingRan_IsEmpty")]
    [TestCase(new byte[] { 0x0b, 0x0c }, new byte[] { 0x0c, 0x0b }, TestName = "Attribute_RootsOutOfOrder_IsEmpty")]
    [TestCase(new byte[] { 0x0b }, new byte[] { 0x0d }, TestName = "Attribute_RootTheBatchNeverClaimed_IsEmpty")]
    public void Attribute_NoClaimedRunMatches_IsEmpty(byte[] claimed, byte[] settled) =>
        Assert.That(Settle([.. claimed.Select(Root)], [.. settled.Select(Root)]).IsEmpty, Is.True,
            "an empty window, roots out of order or roots from outside the batch's claims settle nothing");

    /// <summary>
    /// A competing batch in the same block already made the first hop or more:
    /// ours claims A to B to C (to D), but the run starts at the root the competitor left.
    /// </summary>
    private static TestCaseData[] Runs() =>
    [
        Run([B, C], [B, C], new L1Settlement(0, 2, C, A), null, "every claimed step ran", "Attribute_WholeChainRan_EndsAtTheClaimedEnd"),
        Run([B, C, D], [B, C], new L1Settlement(0, 2, C, A), null, "the endpoint is the last root that ran", "Attribute_PrefixRan_EndsAtTheLastStepThatRan"),
        Run([B, C], [C], new L1Settlement(1, 1, C, B), new ProducingSlice(0, 1),
            "the run starts at the hop the competitor made, not at the claimed current state", "Attribute_FirstHopAlreadyMade_ResumesAfterIt"),
        Run([B, C, D], [D], new L1Settlement(2, 1, D, C), new ProducingSlice(1, 1),
            "only the last hop ran, from the root the competitor left", "Attribute_RunResumesMidChain_SkipsTheEffectsBeforeIt"),
        Run([B, B, C], [B, B], new L1Settlement(0, 2, B, A), null, "a repeated root is located, not counted twice", "Attribute_RepeatedRoot_MatchesByPosition"),
    ];

    private static TestCaseData Run(ValueHash256[] claimed, ValueHash256[] settled, L1Settlement expected, ProducingSlice? effects, string rule, string name) =>
        new(claimed, settled, expected, effects, rule) { TestName = name };

    /// <summary>
    /// Two composers post for our rollup in one L1 block:
    /// 1. the first, at transaction 1, claims A to B and runs;
    /// 2. the second, at transaction 3, claims B to C and runs.
    /// Each owns only the roots between its transaction and the next one that lists our rollup.
    /// </summary>
    [Test]
    public void Attribute_TwoBatchesInOneBlock_EachOwnsItsWindow()
    {
        L1Batch first = Batch(1, A, [B]);
        L1Batch second = Batch(3, B, [C]);
        SettledRoot[] roots = [Settled(1, 0, B), Settled(3, 0, C)];
        L1Settlement[] settlements = SettlementAttribution.Attribute([first, second], roots);
        Assert.That(settlements, Is.EqualTo(new[] { new L1Settlement(0, 1, B, A), new L1Settlement(0, 1, C, B) }),
            "the first batch is not credited with the second one's hop");
    }

    [Test]
    public void Attribute_LoserInTheSameBlock_IsEmpty()
    {
        L1Batch winner = Batch(1, A, [B]);
        L1Batch loser = Batch(2, A, [D]);
        L1Settlement[] settlements = SettlementAttribution.Attribute([winner, loser], [Settled(1, 0, B)]);
        Assert.That(settlements[1].IsEmpty, Is.True, "the loser's window holds none of the winner's roots");
    }

    [Test]
    public void Attribute_RootOnAnotherForkOfTheBlock_Throws() =>
        Assert.Throws<L1SourceIncompleteException>(() => SettlementAttribution.Attribute([Batch(1, A, [B])], [Settled(1, 0, B, OtherFork)]),
            "the two log reads straddled a reorg and must be retried");

    [Test]
    public void Of_PostBatch_ClaimsOurRollupsChain()
    {
        const ulong rollup = 1;
        ExecutionEntry[] entries =
        [
            Entry(new RollupUpdate(rollup, A, B, default), new RollupUpdate(2, D, D, default)),
            Entry(new RollupUpdate(rollup, B, C, default)),
        ];
        PostBatch batch = new([], entries, [], default, default, [], [new RollupProofSystems(rollup, [0])], [], [], [], 0, false);
        L1Batch l1 = L1Batch.Of(batch, batch.CallData, rollup, Block, BlockHash, Keccak.Compute("tx"), 4);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(l1.ClaimedCurrentState, Is.EqualTo(A), "the first update's current state");
        Assert.That(l1.ClaimedChain, Is.EqualTo(new[] { B, C }), "our rollup's new states only, in entry order");
        Assert.That(l1.VerifiesOurRollup, Is.True, "the batch lists our rollup");
    }

    private static L1Settlement Settle(ValueHash256[] claimed, ValueHash256[] settled) =>
        SettlementAttribution.Attribute([Batch(1, A, claimed)], settled.Select(static (root, i) => Settled(1, (ulong)i, root)).ToArray())[0];

    private static L1Batch Batch(ulong transactionIndex, ValueHash256 current, ValueHash256[] chain) =>
        new(Block, BlockHash, Keccak.Compute($"tx {transactionIndex}"), transactionIndex, true, current, chain, default);

    private static SettledRoot Settled(ulong transactionIndex, ulong logIndex, ValueHash256 root, Hash256? blockHash = null) =>
        new(Block, blockHash ?? BlockHash, transactionIndex, logIndex, root);

    private static ExecutionEntry Entry(params RollupUpdate[] updates) => new(updates, default, [], [], default, 0, true, []);

    private static ValueHash256 Root(byte fill) => new(Enumerable.Repeat(fill, 32).ToArray());
}
