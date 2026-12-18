// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXSettlementPolicyTests
{
    private static readonly SettlementAnchor Anchor = new(10, Endpoint(0));

    [TestCase(6UL, false, (ulong)0, (ushort)0, null, false, (int)DueReasons.General, TestName = "Evaluate_GeneralTrigger")]
    [TestCase(100UL, true, (ulong)0, (ushort)0, null, false, (int)DueReasons.PureAlways, TestName = "Evaluate_PureAlways")]
    [TestCase(100UL, true, 12_000UL, (ushort)0, null, false, (int)DueReasons.PureInterval, TestName = "Evaluate_PureIntervalAtTheDeadline")]
    [TestCase(100UL, true, 12_001UL, (ushort)0, null, false, (int)DueReasons.None, TestName = "Evaluate_PureIntervalBeforeTheDeadline")]
    [TestCase(100UL, false, (ulong)0, (ushort)5_000, 500UL, false, (int)DueReasons.Fullness, TestName = "Evaluate_FullnessAtTheThreshold")]
    [TestCase(100UL, false, (ulong)0, (ushort)5_000, 499UL, false, (int)DueReasons.None, TestName = "Evaluate_FullnessBelowTheThreshold")]
    [TestCase(100UL, false, (ulong)0, (ushort)0, null, true, (int)DueReasons.WindowLimit, TestName = "Evaluate_WindowLimit")]
    public void Evaluate_EachTrigger_IsTheSameForTheHintAndTheFinalDecision(ulong general, bool pure, ulong interval, ushort fullness, ulong? bytes,
        bool window, int reasons)
    {
        DueReasons expected = (DueReasons)reasons;
        RollupXPolicyConfig config = new(interval == 0 ? PureL2Mode.Always : PureL2Mode.Interval, interval, general, fullness);
        SchedulingSnapshot snapshot = Snapshot(6) with
        {
            LatestPure = pure ? Endpoint(3) : null,
            EstimatedStreamBytes = window ? null : bytes ?? 100,
            WindowLimitDue = window,
            EffectiveBlobs = 1,
            UsableBytesPerBlob = 1_000,
        };
        RollupXPolicyState state = new();

        DueReasons planned = state.PreparationReasons(config, snapshot);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(planned, Is.EqualTo(expected), "rX:crates/eez-composer/src/settlement_policy/mod.rs:136");
            Assert.That(state.Drain, Is.Null, "the hint never creates a drain (mod.rs:238)");
            Assert.That(state.Evaluate(config, snapshot, Endpoint(6), null, DrainCoverage.Pending).Reasons, Is.EqualTo(expected));
            Assert.That(state.Drain is not null, Is.EqualTo(expected != DueReasons.None), "a due candidate leaves a drain behind");
        }
    }

    [TestCase("target", TestName = "Evaluate_TargetBelowTheAnchor_IsUnavailable")]
    [TestCase("time", TestName = "Evaluate_TargetBeforeTheAnchorTime_IsUnavailable")]
    [TestCase("blobs", TestName = "Evaluate_NoBlobCapacity_IsUnavailable")]
    [TestCase("bytes", TestName = "Evaluate_NoBlobBytes_IsUnavailable")]
    [TestCase("pure", TestName = "Evaluate_PureActivityAtTheAnchor_IsUnavailable")]
    [TestCase("pureAbove", TestName = "Evaluate_PureActivityAboveTheTarget_IsUnavailable")]
    [TestCase("size", TestName = "Evaluate_NoSizeWithoutTheWindowLimit_IsUnavailable")]
    [TestCase("cross", TestName = "Evaluate_CrossChainPredecessorAtTheAnchor_IsUnavailable")]
    [TestCase("overflow", TestName = "Evaluate_OverflowingTimestamp_Throws")]
    public void Evaluate_ContradictoryInputs_DeferWithoutChangingTheDrain(string spoil)
    {
        RollupXPolicyConfig config = new(PureL2Mode.Always, 0, 1, 0);
        RollupXPolicyState state = new();
        state.Evaluate(config, Snapshot(6), Endpoint(6), null, DrainCoverage.Pending);
        (L2Endpoint, DueReasons)? drain = state.Drain;
        SchedulingSnapshot snapshot = spoil switch
        {
            "target" => Snapshot(6) with { Anchor = new SettlementAnchor(10, Endpoint(7)) },
            "time" => Snapshot(6) with { TargetL1Timestamp = 9 },
            "blobs" => Snapshot(6) with { EffectiveBlobs = 0 },
            "bytes" => Snapshot(6) with { UsableBytesPerBlob = 0 },
            "pure" => Snapshot(6) with { LatestPure = Endpoint(0) },
            "pureAbove" => Snapshot(6) with { LatestPure = Endpoint(7) },
            "size" => Snapshot(6) with { EstimatedStreamBytes = null },
            "overflow" => Snapshot(6) with { TargetL1Timestamp = ulong.MaxValue },
            _ => Snapshot(6),
        };
        L2Endpoint? cross = spoil == "cross" ? Endpoint(0) : null;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => state.Evaluate(config, snapshot, Endpoint(6), cross, DrainCoverage.Pending), Throws.InstanceOf<Exception>(),
                "missing or contradictory inputs are deferrals, never verdicts (mod.rs:224)");
            Assert.That(state.Drain, Is.EqualTo(drain), "no state changes on error");
        }
    }

    [Test]
    public void Evaluate_Drain_StaysDueUntilItsEndpointIsSettledOrReplaced()
    {
        RollupXPolicyConfig config = new(PureL2Mode.Interval, 999_000, 6, 0);
        RollupXPolicyState state = new();
        PolicyDecision first = state.Evaluate(config, Snapshot(6), Endpoint(6), null, DrainCoverage.Pending);
        PolicyDecision later = state.Evaluate(config, Snapshot(12) with { Anchor = new SettlementAnchor(10, Endpoint(9)) }, Endpoint(12), null, DrainCoverage.Pending);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.RequiredEndpoint, Is.EqualTo(Endpoint(6)));
            Assert.That(later.Reasons, Is.EqualTo(DueReasons.Drain), "an unfinished drain stays due when its triggers clear (mod.rs:290)");
            Assert.That(later.RequiredEndpoint, Is.EqualTo(Endpoint(6)), "time and general triggers never extend a drain");
            Assert.That(state.Evaluate(config, Snapshot(12) with { Anchor = new SettlementAnchor(10, Endpoint(9)) }, Endpoint(12), null, DrainCoverage.Covered).IsDue,
                Is.False, "a settled drain is forgotten");
            Assert.That(state.Drain, Is.Null);
        }

        state.Evaluate(config, Snapshot(6), Endpoint(6), null, DrainCoverage.Pending);
        Assert.That(state.Evaluate(config, Snapshot(5) with { Anchor = Anchor }, Endpoint(5), null, DrainCoverage.Replaced).IsDue, Is.False,
            "a replaced drain is forgotten");
    }

    [Test]
    public void Evaluate_NewPureActivityInTheAlwaysMode_ExtendsTheDrain()
    {
        RollupXPolicyConfig config = new(PureL2Mode.Always, 0, 100, 0);
        RollupXPolicyState state = new();
        state.Evaluate(config, Snapshot(6) with { LatestPure = Endpoint(3) }, Endpoint(6), null, DrainCoverage.Pending);
        PolicyDecision decision = state.Evaluate(config, Snapshot(12) with { LatestPure = Endpoint(9) }, Endpoint(12), null, DrainCoverage.Pending);

        Assert.That((decision.Reasons, decision.RequiredEndpoint), Is.EqualTo((DueReasons.PureAlways | DueReasons.Drain, (L2Endpoint?)Endpoint(12))),
            "new pure activity moves the drain to the new candidate (mod.rs:294)");
    }

    [Test]
    public void Evaluate_CrossChainWork_IsDueWithoutRetainingADrain()
    {
        RollupXPolicyState state = new();
        PolicyDecision decision = state.Evaluate(new RollupXPolicyConfig(PureL2Mode.Always, 0, 100, 0), Snapshot(6), Endpoint(6), Endpoint(3), DrainCoverage.Pending);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((decision.Reasons, decision.RequiredEndpoint), Is.EqualTo((DueReasons.CrossChain, (L2Endpoint?)Endpoint(3))), "mod.rs:275");
            Assert.That(state.Drain, Is.Null, "cross-chain ownership is supplied on every snapshot, not retained");
        }
    }

    [Test]
    public void ActivityIndex_AppendsRewindsAndRebases()
    {
        Dictionary<ValueHash256, BlockActivity> chain = Chain(0, 6, pureAt: 3, "a");
        RollupXActivityIndex index = new();
        int loads = 0;
        BlockActivity Load(ValueHash256 hash)
        {
            loads++;
            return chain[hash];
        }

        index.Update(Endpoint(0), Endpoint(6, "a"), Load);
        ulong six = index.EstimatedStreamBytes(null);
        index.Update(Endpoint(0), Endpoint(6, "a"), Load);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loads, Is.EqualTo(6), "an unchanged head loads nothing again");
            Assert.That(index.LatestPure, Is.EqualTo(Endpoint(3, "a")));
            Assert.That(six, Is.EqualTo(RollupXSequencingDa.StreamLength(RollupXSequencingDa.IntervalPayloadBound(6, 600))));
            Assert.That(index.EstimatedStreamBytes(50), Is.EqualTo(RollupXSequencingDa.StreamLength(RollupXSequencingDa.IntervalPayloadBound(7, 650))));
        }

        foreach ((ValueHash256 hash, BlockActivity block) in Chain(4, 7, pureAt: 0, "b", parent: Endpoint(4, "a"))) chain[hash] = block;
        index.Update(Endpoint(0), Endpoint(7, "b"), Load);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loads, Is.EqualTo(9), "a reorganization loads only the new branch (index.rs:120)");
            Assert.That(index.EndpointAt(5), Is.EqualTo(Endpoint(5, "b")));
            Assert.That(index.LatestPure, Is.EqualTo(Endpoint(3, "a")));
        }

        index.Update(Endpoint(4, "a"), Endpoint(7, "b"), Load);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loads, Is.EqualTo(9), "a new anchor in the index drops what it settled without loading");
            Assert.That(index.LatestPure, Is.Null, "activity at or below the anchor is settled");
            Assert.That(index.EstimatedStreamBytes(null), Is.EqualTo(RollupXSequencingDa.StreamLength(RollupXSequencingDa.IntervalPayloadBound(3, 300))));
            Assert.That(() => index.Update(Endpoint(4, "z"), Endpoint(7, "b"), Load), Throws.TypeOf<EezSequencerException>(),
                "an ancestry that misses the anchor is unavailable");
            Assert.That(() => index.Update(Endpoint(8), Endpoint(7, "b"), Load), Throws.TypeOf<EezSequencerException>());
        }
    }

    [Test]
    public void PureTransactions_CountsOrdinaryOnesUnlessTheBlockIsCrossChain()
    {
        Transaction ordinary = Build.A.Transaction.TestObject;
        Transaction history = Build.A.Transaction.WithType((TxType)NativeHistoryEnvelope.Type).TestObject;
        Transaction system = Build.A.Transaction.WithType(EezConstants.NativeSystemTxType).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RollupXSettlementPlanner.PureTransactions(new Block(Build.A.BlockHeader.TestObject, new BlockBody([history, ordinary, ordinary], []))), Is.EqualTo(2));
            Assert.That(RollupXSettlementPlanner.PureTransactions(new Block(Build.A.BlockHeader.TestObject, new BlockBody([ordinary, system], []))), Is.Zero,
                "a block with a cross-chain system transaction is not ordinary activity (rX:crates/eez-composer/src/composer/policy.rs:748)");
        }
    }

    [Test]
    public async Task Planner_HintAndFinalDecision_ReadTheCanonicalChain()
    {
        PlannerFixture fixture = new(new RollupXPolicyConfig(PureL2Mode.Always, 0, 100, 0));
        Block[] blocks = fixture.Extend(5, pureAt: 3);
        RollupXSlot slot = new(0, 6, 20, new EezL1Block { Number = 7, Timestamp = 15, Hash = TestItem.KeccakA }, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await fixture.Planner.ShouldPrepare(fixture.Heads, blocks[^1].Header, slot, CancellationToken.None), Is.True, "pure activity prepares the slot");
            Block sync = fixture.Extend(1, pureAt: 0)[0];
            Assert.That(await fixture.Planner.IsDue(fixture.Heads, sync.Header, 6, new BundleTarget(8, 20), 7, CancellationToken.None), Is.True);
            Assert.That(fixture.Planner.State.Drain?.Endpoint.Number, Is.EqualTo(6UL), "the final decision retains the drain");
            await Assert.ThatAsync(() => fixture.Planner.ShouldPrepare(fixture.Heads, sync.Header, slot, CancellationToken.None), Throws.TypeOf<EezSequencerException>(),
                "a terminal already built is no planning target (policy.rs:205)");
        }
    }

    [Test]
    public async Task Planner_IdleChainBelowTheTriggers_DoesNotPrepare()
    {
        PlannerFixture fixture = new(new RollupXPolicyConfig(PureL2Mode.Interval, 60_000, 100, 0));
        Block[] blocks = fixture.Extend(5, pureAt: 3);
        RollupXSlot slot = new(0, 6, 20, new EezL1Block { Number = 7, Timestamp = 15, Hash = TestItem.KeccakA }, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await fixture.Planner.ShouldPrepare(fixture.Heads, blocks[^1].Header, slot, CancellationToken.None), Is.False,
                "pure activity waits for the interval");
            Assert.That(await fixture.Planner.IsDue(fixture.Heads, blocks[^1].Header, 4, new BundleTarget(8, 70), 7, CancellationToken.None), Is.True,
                "the interval has passed at the target's timestamp, so the retained prefix is due");
        }
    }

    [Test]
    public async Task Anchors_FollowTheLastSettlementOrTheRegistration()
    {
        BlockHeader genesis = Build.A.BlockHeader.WithNumber(0).TestObject;
        ISettledAnchorSource follower = Substitute.For<ISettledAnchorSource>();
        IEezL1Api l1 = Substitute.For<IEezL1Api>();
        Address registry = TestItem.AddressC;
        l1.GetLatestBlock(Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 50, Hash = TestItem.KeccakA });
        l1.GetLogs(registry, RollupXSettlementAnchors.RollupCreatedTopic, L1BatchScanner.RollupTopic(2), 1, 50, Arg.Any<CancellationToken>())
            .Returns([new EezL1Log { Address = registry, Data = genesis.Hash!.BytesToArray(), BlockNumber = 9, BlockHash = TestItem.KeccakB }]);
        l1.GetBlockByNumber(9, Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 9, Hash = TestItem.KeccakB, Timestamp = 99 });
        RollupXSettlementAnchors anchors = new(follower, l1, registry, 2, 1);
        FollowerHeads heads = new(Substitute.For<IEezL2Engine>(), Substitute.For<IBlockTree>(), genesis);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await anchors.Current(heads, CancellationToken.None)).L1Timestamp, Is.EqualTo(99UL),
                "before any settlement the registration anchors the policy (rX:crates/eez-l1/src/l1_reader.rs:184)");
            follower.LastSettled.Returns(new SettledRecord(new L1Anchor(12, TestItem.KeccakD, 123, Keccak.Zero), genesis));
            Assert.That((await anchors.Current(heads, CancellationToken.None)).L1Timestamp, Is.EqualTo(123UL), "the settling L1 block anchors the policy");
            follower.LastSettled.Returns(new SettledRecord(new L1Anchor(12, TestItem.KeccakD, 123, Keccak.Zero), Build.A.BlockHeader.WithNumber(3).TestObject));
            Assert.That((await anchors.Current(heads, CancellationToken.None)).L1Timestamp, Is.EqualTo(99UL), "a stale record at genesis falls back to the cached registration");
        }

        await heads.Reset(Build.A.BlockHeader.WithNumber(4).TestObject);
        await Assert.ThatAsync(() => anchors.Current(heads, CancellationToken.None), Throws.TypeOf<EezSequencerException>(),
            "a safe head the follower has not correlated with its L1 block defers the policy (policy.rs:719)");
    }

    [Test]
    public async Task Anchors_RegistrationOfAnotherGenesis_IsUnavailable()
    {
        IEezL1Api l1 = Substitute.For<IEezL1Api>();
        l1.GetLatestBlock(Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 50, Hash = TestItem.KeccakA });
        l1.GetLogs(TestItem.AddressC, RollupXSettlementAnchors.RollupCreatedTopic, Arg.Any<Hash256?>(), 1, 50, Arg.Any<CancellationToken>())
            .Returns([new EezL1Log { Address = TestItem.AddressC, Data = new byte[32], BlockNumber = 9, BlockHash = TestItem.KeccakB }]);
        FollowerHeads heads = new(Substitute.For<IEezL2Engine>(), Substitute.For<IBlockTree>(), Build.A.BlockHeader.WithNumber(0).TestObject);
        await Assert.ThatAsync(() => new RollupXSettlementAnchors(Substitute.For<ISettledAnchorSource>(), l1, TestItem.AddressC, 2, 1).Current(heads, CancellationToken.None),
            Throws.TypeOf<EezSequencerException>().With.Message.Contains("genesis"), "l1_reader.rs:237");
    }

    private static SchedulingSnapshot Snapshot(ulong target) => new(Anchor, target, 22, null, 100, false, 6, BlobStream.DataBytesPerBlob);

    private static L2Endpoint Endpoint(ulong number, string branch = "a") => new(number, Keccak.Compute($"{branch} {number}").ValueHash256);

    private static Dictionary<ValueHash256, BlockActivity> Chain(ulong from, ulong to, ulong pureAt, string branch, L2Endpoint? parent = null)
    {
        Dictionary<ValueHash256, BlockActivity> chain = [];
        L2Endpoint previous = parent ?? Endpoint(from);
        for (ulong number = from + 1; number <= to; number++)
        {
            L2Endpoint endpoint = Endpoint(number, branch);
            chain[endpoint.Hash] = new BlockActivity(endpoint, previous.Hash, 100, number == pureAt ? 1 : 0);
            previous = endpoint;
        }

        return chain;
    }

    private sealed class PlannerFixture
    {
        private static readonly NativeL1Rules L1Rules =
            NativeL1Rules.LoadEthereum(File.ReadAllBytes(StatelessFixtures.PathOf("rollupx/native-offline-bidirectional", "l1-genesis.json")));

        private readonly IBlockTree _tree = Substitute.For<IBlockTree>();
        private Block _head;

        public PlannerFixture(RollupXPolicyConfig config)
        {
            _head = Build.A.Block.WithNumber(0).WithTimestamp(1).TestObject;
            Add(_head);
            Heads = new FollowerHeads(Substitute.For<IEezL2Engine>(), _tree, _head.Header);
            IRollupXSettlementAnchors anchors = Substitute.For<IRollupXSettlementAnchors>();
            anchors.Current(Heads, Arg.Any<CancellationToken>()).Returns(new SettlementAnchor(10, new L2Endpoint(0, _head.Hash!.ValueHash256)));
            Planner = new RollupXSettlementPlanner(config, anchors, _tree, L1Rules, 6, LimboLogs.Instance);
        }

        public FollowerHeads Heads { get; }

        public RollupXSettlementPlanner Planner { get; }

        public Block[] Extend(int count, ulong pureAt) => [.. Enumerable.Range(0, count).Select(_ =>
        {
            Block block = _head.Number + 1 == pureAt
                ? Build.A.Block.WithParent(_head).WithTimestamp(_head.Timestamp + 1).WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject).TestObject
                : Build.A.Block.WithParent(_head).WithTimestamp(_head.Timestamp + 1).TestObject;
            Add(block);
            _head = block;
            return block;
        })];

        private void Add(Block block)
        {
            _tree.FindBlock(block.Hash!, BlockTreeLookupOptions.None).Returns(block);
            _tree.FindHeader(block.Hash!, BlockTreeLookupOptions.None).Returns(block.Header);
            _tree.FindHeader(block.Number, BlockTreeLookupOptions.RequireCanonical).Returns(block.Header);
        }
    }
}
