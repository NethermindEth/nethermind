// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.CrossChain;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX.CrossChain;

public class CrossChainSequencingTests
{
    private static readonly BlockHeader Parent = Build.A.BlockHeader.WithNumber(4).TestObject;
    private static readonly BlockHeader Sync = Build.A.BlockHeader.WithParent(Parent).TestObject;
    private static readonly Hash256 L1Parent = Keccak.Compute("L1 parent");

    [Test]
    public async Task Compose_WhileAnAttemptIsOpen_ComposesNothing()
    {
        (CrossChainSequencing sequencing, HeldPool pool, ICrossChainSimulations simulations, _) = Create();
        sequencing.Begin(Content(pool), Sync, Parent, L1Parent);
        Assert.That(pool.Admit(Held("next", 0, TestItem.AddressB), 0).Accepted, Is.True);

        ComposedSync? composed = await sequencing.Compose(Heads(Parent), new EezL1Block { Hash = L1Parent }, new BundleTarget(8, 100), Keccak.Zero, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(composed, Is.Null, "the ledger posts one batch above the cursor at a time");
            await simulations.DidNotReceive().Open(Arg.Any<BlockHeader>(), Arg.Any<EezL1Block>(), Arg.Any<BundleTarget>(), Arg.Any<Hash256>(), Arg.Any<CancellationToken>());
        }
    }

    [Test]
    public async Task Compose_EmptyPool_OpensNoSimulation()
    {
        (CrossChainSequencing sequencing, _, ICrossChainSimulations simulations, _) = Create();

        Assert.That(await sequencing.Compose(Heads(Parent), new EezL1Block { Hash = L1Parent }, new BundleTarget(8, 100), Keccak.Zero, CancellationToken.None), Is.Null);
        await simulations.DidNotReceive().Open(Arg.Any<BlockHeader>(), Arg.Any<EezL1Block>(), Arg.Any<BundleTarget>(), Arg.Any<Hash256>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public void NotPosted_HandsTheAttemptOverForReplacement_ThenItsSourcesWaitAgain()
    {
        (CrossChainSequencing sequencing, HeldPool pool, _, _) = Create();
        ComposedSync content = Content(pool);
        sequencing.Begin(content, Sync, Parent, L1Parent);
        Assert.That(sequencing.Open(0, 5), Is.Not.Null, "the window through the Sync block settles its groups");

        sequencing.NotPosted(0, 5);
        CrossChainAttempt? failed = sequencing.TakeFailed(Heads(Parent));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sequencing.Open(0, 5), Is.Null, "a failed attempt is not posted again: its Sync block is replaced");
            Assert.That(failed?.Sync, Is.SameAs(Sync));
            Assert.That(pool.ClaimedCount, Is.EqualTo(1), "the sources stay claimed until the Sync block is replaced");
        }

        sequencing.Replaced(failed!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.Candidates(), Is.EqualTo(new[] { content.Sources[0] with { Attempts = 1 } }), "a refused batch costs its sources an attempt");
            Assert.That(sequencing.Current, Is.Null);
        }
    }

    [Test]
    public void TakeFailed_HealthyOpenAttempt_HandsNothingOver()
    {
        (CrossChainSequencing sequencing, HeldPool pool, _, _) = Create();
        Assert.That(sequencing.TakeFailed(Heads(Parent)), Is.Null, "no attempt yet");
        sequencing.Begin(Content(pool), Sync, Parent, L1Parent);

        CrossChainAttempt? taken = sequencing.TakeFailed(Heads(Parent));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(taken, Is.Null, "an attempt whose batch has not failed is never replaced");
            Assert.That(sequencing.Current?.Sync, Is.SameAs(Sync));
            Assert.That(pool.ClaimedCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Begin_AfterAFailure_StartsHealthy()
    {
        (CrossChainSequencing sequencing, HeldPool pool, _, _) = Create();
        sequencing.Begin(Content(pool), Sync, Parent, L1Parent);
        sequencing.Failed(Sync.Number);
        sequencing.Replaced(sequencing.TakeFailed(Heads(Parent))!);

        sequencing.Begin(new ComposedSync([], [], pool.Take(1), []), Sync, Parent, L1Parent);

        Assert.That(sequencing.TakeFailed(Heads(Parent)), Is.Null, "a new attempt does not inherit the failure of the one it follows");
    }

    [Test]
    public void ObserverFailure_HandsTheAttemptOver()
    {
        (CrossChainSequencing sequencing, HeldPool pool, _, _) = Create();
        sequencing.Begin(Content(pool), Sync, Parent, L1Parent);

        sequencing.Failed(Sync.Number);

        Assert.That(sequencing.TakeFailed(Heads(Parent))?.Sync, Is.SameAs(Sync));
    }

    [TestCase(true, 0, TestName = "CursorConfirmsTheSyncBlock_ReleasesTheSources")]
    [TestCase(false, 1, TestName = "SyncBlockLeftTheChain_SourcesWaitAgain")]
    public void CursorAtTheSyncHeight_ClosesTheAttempt(bool canonical, int queued)
    {
        (CrossChainSequencing sequencing, HeldPool pool, _, IBlockTree blockTree) = Create();
        sequencing.Begin(Content(pool), Sync, Parent, L1Parent);
        blockTree.IsMainChain(Sync).Returns(canonical);

        CrossChainAttempt? failed = sequencing.TakeFailed(Heads(Sync));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed, Is.Null, "a Sync block at or below the cursor is never replaced");
            Assert.That((pool.ClaimedCount, pool.Count), Is.EqualTo((0, queued)));
            Assert.That(sequencing.Current, Is.Null);
        }
    }

    [TestCase(PostFailure.Landed, 1, 0, TestName = "LandedWithoutSettling_CostsAnAttempt")]
    [TestCase(PostFailure.Refused, 1, 0, TestName = "RefusedByTheRelay_CostsAnAttempt")]
    [TestCase(PostFailure.Missed, 0, 1, TestName = "TargetBuiltWithoutTheBundle_CostsAnExcludedSlot")]
    [TestCase(PostFailure.SlotSkipped, 0, 0, TestName = "SkippedSlot_CostsNothing")]
    public void Replaced_ChargesWhatTheBatchFailedFor(PostFailure failure, int attempts, int excludedSlots)
    {
        (CrossChainSequencing sequencing, HeldPool pool, _, _) = Create();
        ComposedSync content = Content(pool);
        sequencing.Begin(content, Sync, Parent, L1Parent);

        sequencing.NotSettled(Sync.Number, failure);
        sequencing.Failed(Sync.Number);
        sequencing.Replaced(sequencing.TakeFailed(Heads(Parent))!);

        Assert.That(pool.Status(content.Sources[0].Hash), Is.EqualTo(new HeldStatus(HeldLocation.Queued, null, attempts, excludedSlots)));
    }

    [Test]
    public void NotPosted_CostsAnAttempt_AndTheThirdEvicts()
    {
        (CrossChainSequencing sequencing, HeldPool pool, _, _) = Create();
        ComposedSync content = Content(pool);
        for (int i = 0; i < HeldPool.MaxRefusedAttempts; i++)
        {
            ComposedSync attempt = i == 0 ? content : new ComposedSync([], [], pool.Take(1), []);
            sequencing.Begin(attempt, Sync, Parent, L1Parent);
            sequencing.NotPosted(0, Sync.Number);
            sequencing.Replaced(sequencing.TakeFailed(Heads(Parent))!);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.Status(content.Sources[0].Hash)?.Terminal?.Reason, Is.EqualTo(HeldTerminalReason.AttemptsExhausted));
            Assert.That(pool.Count + pool.ClaimedCount, Is.Zero);
        }
    }

    [Test]
    public void CursorConfirmsTheSyncBlock_RecordsWhichBlockSettledTheSources()
    {
        (CrossChainSequencing sequencing, HeldPool pool, _, IBlockTree blockTree) = Create();
        ComposedSync content = Content(pool);
        sequencing.Begin(content, Sync, Parent, L1Parent);
        blockTree.IsMainChain(Sync).Returns(true);

        sequencing.TakeFailed(Heads(Sync));

        Assert.That(pool.Status(content.Sources[0].Hash)?.Terminal, Is.EqualTo(new HeldTerminal(HeldTerminalReason.Settled, 0, 0, Sync.Number)));
    }

    private static (CrossChainSequencing, HeldPool, ICrossChainSimulations, IBlockTree) Create()
    {
        HeldPool pool = new(new HeldPoolLimits(16, 8, 1 << 20));
        CrossChainSource source = new(CrossChainDirection.Outbound, 1, Substitute.For<ISourceChainState>(), Substitute.For<ICrossChainClassifier>());
        CrossChainIngress ingress = new(pool, source with { Direction = CrossChainDirection.Inbound }, source, LimboLogs.Instance);
        ICrossChainSimulations simulations = Substitute.For<ICrossChainSimulations>();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        EezChainRules rules = EezChainRules.NativeRollupX(new RollupXSchedule(1, 5, new RollupXL1Reference(10200, 1, TestItem.KeccakA, 0, TestItem.KeccakB), 0), TestItem.AddressF);
        CrossChainSequencing sequencing = new(ingress, new CrossChainComposer(pool, 16, LimboLogs.Instance), simulations, blockTree,
            new EezSettlementContext(1, 1, Address.Zero, default, 1), rules, 300, LimboLogs.Instance);
        return (sequencing, pool, simulations, blockTree);
    }

    private static ComposedSync Content(HeldPool pool)
    {
        Assert.That(pool.Admit(Held("source", 0, TestItem.AddressA), 0).Accepted, Is.True);
        return new ComposedSync([], [], pool.Take(1), []);
    }

    private static HeldTransaction Held(string name, ulong nonce, Address sender) =>
        new([1, 2, 3], Keccak.Compute(name), sender, nonce, CrossChainDirection.Outbound, 10, 1);

    private static FollowerHeads Heads(BlockHeader safe) => new(Substitute.For<IEezL2Engine>(), Substitute.For<IBlockTree>(), safe);
}
