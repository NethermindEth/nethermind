// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Network;
using Nethermind.Eez.Sequencer;
using Nethermind.Eez.Test.Fork;
using Nethermind.Logging;
using Nethermind.Specs;
using NSubstitute;
using NSubstitute.Core;
using NUnit.Framework;
using NUnit.Framework.Constraints;

namespace Nethermind.Eez.Test;

public class EezFollowerTests
{
    private const ulong L1ChainId = 3151908;
    private const ulong RollupId = 1;
    private const ulong SettlingL1Block = 3;
    private static readonly Address Registry = new("0x5fbdb2315678afecb367f032d93f642f64180aa3");

    private readonly Dictionary<ulong, Hash256> _l1Chain = [];
    private readonly List<BlockHeader> _cursors = [];
    private IEezL1Api _l1 = null!;
    private IL1BatchScanner _scanner = null!;
    private IBatchReconciler _reconciler = null!;
    private IUnsafeHeadSource _unsafeHead = null!;
    private IBlockTree _chain = null!;
    private ChainEngine _engine = null!;
    private EezConfig _config = null!;
    private EezFollower _follower = null!;

    [SetUp]
    public void SetUp()
    {
        _l1Chain.Clear();
        _cursors.Clear();
        _chain = Build.A.BlockTree().OfChainLength(6).TestObject;
        _engine = new ChainEngine(_chain);
        _config = new EezConfig { L1ChainId = L1ChainId, RegistryAddress = Registry.ToString(), RegistryDeployBlock = 1, RollupId = RollupId, L1LogScanBlocks = 100 };
        _l1 = Substitute.For<IEezL1Api>();
        _l1.GetChainId(Arg.Any<CancellationToken>()).Returns(L1ChainId);
        _l1.GetBlockByNumber(Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(call => _l1Chain.TryGetValue(call.ArgAt<ulong>(0), out Hash256? hash) ? new EezL1Block { Number = call.ArgAt<ulong>(0), Hash = hash, MixHash = Keccak.Zero } : null);
        _l1.GetLatestBlock(Arg.Any<CancellationToken>()).Returns(_ => L1Block(_l1Chain.Keys.Max()));
        GrowL1(to: 5, fork: "a");
        _scanner = Substitute.For<IL1BatchScanner>();
        FindSettlingBlocks().Returns(call => call.ArgAt<ulong>(0) <= SettlingL1Block && SettlingL1Block <= call.ArgAt<ulong>(1) ? [Settling(SettlingL1Block)] : []);
        _scanner.Scan(Arg.Any<L1SettlingBlock>(), Arg.Any<EezL1Block>(), Arg.Any<CancellationToken>()).Returns(call => new[] { Batch(call.ArgAt<L1SettlingBlock>(0)) });
        _reconciler = Substitute.For<IBatchReconciler>();
        Reconcile().Returns(call => Settled(call, 2));
        _unsafeHead = Substitute.For<IUnsafeHeadSource>();
        _follower = Follower(_engine);
    }

    [Test]
    public async Task Poll_L1BlockSettlesTheRollup_MovesSafeToItsEnd()
    {
        await BootAndPoll();
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_follower.Heads.Safe.Number, Is.EqualTo(2), "safe is the L2 block L1's commitment names after the settling block");
        Assert.That(_engine.Forkchoices[^1].Safe, Is.EqualTo(L2(2).Hash), "the node's own safe head moved with it");
    }

    [Test]
    public async Task Poll_ProfileRejectsSettlement_SafeHeadDoesNotAdvance()
    {
        _follower = Follower(_engine, rules: new RejectingFollowerRules());
        await _follower.Boot(CancellationToken.None);
        Hash256? safe = _follower.Heads.Safe.Hash;
        await Assert.ThrowsAsync<EezFollowerException>(() => _follower.Poll(CancellationToken.None));
        Assert.That(_follower.Heads.Safe.Hash, Is.EqualTo(safe));
    }

    [TestCase(SettlingL1Block, 2UL, "a settlement in a finalized L1 block finalizes its L2 block", TestName = "Poll_FinalizedL1BlockHoldsASettlement_MovesFinalized")]
    [TestCase(SettlingL1Block - 1, 0UL, "L1 has not finalized the block that settled it", TestName = "Poll_SettlementAboveFinalizedL1_KeepsFinalized")]
    public async Task Poll_FinalizedL1Block_FinalizesOnlySettlementsAtOrBelowIt(ulong finalizedL1, ulong finalizedL2, string reason)
    {
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(finalizedL1));
        await BootAndPoll();
        Assert.That(_follower.Heads.Finalized.Number, Is.EqualTo(finalizedL2), reason);
    }

    [TestCase(2UL, 2UL, false)]
    [TestCase(3UL, 4UL, false)]
    [TestCase(2UL, 2UL, true)]
    public async Task Boot_FinalizedSettlementAheadOfPersistedFinality_RestoresItWithoutNewL1Blocks(
        ulong l1Finalized, ulong l2Finalized, bool retry)
    {
        _chain.ForkChoiceUpdated(finalizedBlockHash: L2(1).Hash!, safeBlockBlockHash: L2(4).Hash!);
        Task<EezL1Block?> finalized = Task.FromResult<EezL1Block?>(L1Block(l1Finalized));
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(
            retry ? Task.FromException<EezL1Block?>(new HttpRequestException("finalized temporarily unavailable")) : finalized,
            finalized);
        SettledRootLogs().Returns(call =>
        [
            .. new[] { SettledRoot(2, 2), SettledRoot(3, 4) }.Where(log =>
                log.BlockNumber >= call.ArgAt<ulong>(3) && log.BlockNumber <= call.ArgAt<ulong>(4)),
        ]);
        await _follower.Boot(CancellationToken.None);
        if (retry)
        {
            Assert.That(_engine.Forkchoices.Single(), Is.EqualTo((L2(4).Hash, L2(4).Hash, L2(1).Hash)));
            await _follower.Poll(CancellationToken.None);
        }
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_follower.Heads.Safe.Hash, Is.EqualTo(L2(4).Hash));
        Assert.That(_follower.Heads.Finalized.Hash, Is.EqualTo(L2(l2Finalized).Hash));
        Assert.That(_engine.Forkchoices[^1].Finalized, Is.EqualTo(L2(l2Finalized).Hash));
    }

    /// <summary>
    /// A node set to snap sync boots without a processed safe head:
    /// 1. the follower points it at the last rollup commitment on L1, the last commitment of a finalized L1 block as finalized;
    /// 2. while the node syncs, the follower does not boot and moves no head;
    /// 3. each retry points the node at the last commitment L1 holds by then;
    /// 4. once the node holds the commitment, the follower resumes from it.
    /// </summary>
    [Test]
    public async Task Boot_SnapSyncWithoutProcessedSafeHead_SyncsToTheLastCommitmentFirst()
    {
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(SettlingL1Block));
        List<EezL1Log> logs = [SettledRoot(2, 2), SettledRoot(SettlingL1Block, 3), SettledRoot(SettlingL1Block, 4) with { TransactionIndex = 1 }];
        SettledRootLogs().Returns(call =>
        [
            .. logs.Where(log => log.BlockNumber >= call.ArgAt<ulong>(3) && log.BlockNumber <= call.ArgAt<ulong>(4)),
        ]);
        _engine.Syncing = true;
        _follower = Follower(_engine, snapSync: true);
        bool whileSyncing = await _follower.TryBoot(CancellationToken.None);
        bool forkchoicesWhileSyncing = _engine.Forkchoices.Count != 0;
        logs.Add(SettledRoot(SettlingL1Block + 1, 5));
        _engine.Syncing = false;
        bool synced = await _follower.TryBoot(CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((whileSyncing, forkchoicesWhileSyncing, synced), Is.EqualTo((false, false, true)));
        Assert.That(_engine.Syncs, Is.EqualTo(new[] { (L2(4).Hash, L2(2).Hash), (L2(5).Hash, L2(4).Hash) }),
            "the node syncs to the last commitment on L1 with the last finalized one as finalized, and a retry to the newer commitment");
    }

    [TestCase(false, TestName = "Boot_SnapSyncWithProcessedSafeHead_ResumesWithoutSyncing")]
    [TestCase(true, TestName = "Boot_SnapSyncWithUnprocessedSafeHead_SyncsAgain")]
    public async Task Boot_SnapSyncAfterRestart_SyncsOnlyWithoutAProcessedSafeHead(bool unprocessed)
    {
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(SettlingL1Block));
        SettledRootLogs().Returns([SettledRoot(2, 2), SettledRoot(SettlingL1Block, 4)]);
        Hash256 safe = L2(4).Hash!;
        if (unprocessed)
        {
            Block stored = Build.A.Block.WithParent(L2(5)).TestObject;
            _chain.SuggestBlock(stored, BlockTreeSuggestOptions.None);
            safe = stored.Hash!;
        }
        _chain.ForkChoiceUpdated(finalizedBlockHash: L2(1).Hash!, safeBlockBlockHash: safe);
        _engine.Syncing = true;
        _follower = Follower(_engine, snapSync: true);
        bool booted = await _follower.TryBoot(CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(booted, Is.Not.EqualTo(unprocessed));
        Assert.That(_engine.Syncs, Has.Count.EqualTo(unprocessed ? 1 : 0));
    }

    /// <summary>
    /// A snap synced node holds state only from the head it synced to:
    /// 1. an L1 reorganization drops the settlement of that head, so the last settlement names an unprocessed block;
    /// 2. the follower does not boot and moves no head, since the node has no state there;
    /// 3. once L1 settles the processed head again, the follower resumes from it.
    /// </summary>
    [Test]
    public async Task Boot_SnapSyncedHeadSettlementReorganizedOut_WaitsForAProcessedSettlement()
    {
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(SettlingL1Block));
        List<EezL1Log> logs = [SettledRoot(2, 2)];
        SettledRootLogs().Returns(call =>
        [
            .. logs.Where(log => log.BlockNumber >= call.ArgAt<ulong>(3) && log.BlockNumber <= call.ArgAt<ulong>(4)),
        ]);
        _chain.ForkChoiceUpdated(finalizedBlockHash: L2(1).Hash!, safeBlockBlockHash: L2(4).Hash!);
        _chain.FindLevel(2)!.MainChainBlock!.WasProcessed = false;
        _follower = Follower(_engine, snapSync: true);
        bool beforeSettlement = await _follower.TryBoot(CancellationToken.None);
        bool forkchoicesBefore = _engine.Forkchoices.Count != 0;
        logs.Add(SettledRoot(4, 4));
        bool afterSettlement = await _follower.TryBoot(CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((beforeSettlement, forkchoicesBefore, afterSettlement), Is.EqualTo((false, false, true)));
        Assert.That(_engine.Syncs, Is.Empty, "the node keeps the state it synced");
        Assert.That(_follower.Heads.Safe.Hash, Is.EqualTo(L2(4).Hash), "the follower resumes from the processed settlement");
    }

    [Test]
    public async Task Boot_SnapSyncWithFewerThanTwoFinalizedCommitments_WaitsWithoutDriving([Values(0, 1)] int commitments)
    {
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(SettlingL1Block));
        SettledRootLogs().Returns(commitments == 0 ? [] : [SettledRoot(2, 2)]);
        _follower = Follower(_engine, snapSync: true);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(await _follower.TryBoot(CancellationToken.None), Is.False);
        Assert.That(_engine.Syncs, Is.Empty, "there is no finalized commitment before the last one to sync from");
        Assert.That(_engine.Forkchoices, Is.Empty, "the follower does not derive while the node may sync from its peers");
    }

    [Test]
    public async Task Boot_ForeignForkchoiceDuringSnapSync_StopsBeforeResuming([Values] bool synced)
    {
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(SettlingL1Block));
        SettledRootLogs().Returns([SettledRoot(2, 2), SettledRoot(SettlingL1Block, 4)]);
        IEezL2Engine engine = Substitute.For<IEezL2Engine>();
        engine.SyncTo(Arg.Any<Hash256>(), Arg.Any<Hash256>()).Returns(synced);
        engine.When(static e => e.EnsureSoleDriver()).Throw(new EezFollowerException("foreign"));
        _follower = Follower(engine, snapSync: true);
        Assert.That(() => _follower.TryBoot(CancellationToken.None), Throws.TypeOf<EezFollowerException>());
        await engine.DidNotReceiveWithAnyArgs().UpdateForkchoice(default!, default!, default!);
    }

    [TestCase(false, TestName = "Boot_SnapSyncSettlementOnAnotherL1Block_RetriesWithoutSyncing")]
    [TestCase(true, TestName = "Boot_SnapSyncSettlementOutsideTheRequestedRange_RetriesWithoutSyncing")]
    public async Task Boot_SnapSyncSettlementL1DoesNotHold_RetriesWithoutSyncing(bool outsideRange)
    {
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(SettlingL1Block));
        EezL1Log suspect = outsideRange ? SettledRoot(4, 5) with { BlockNumber = 6 } : SettledRoot(SettlingL1Block, 4) with { BlockHash = TestItem.KeccakD };
        SettledRootLogs().Returns([SettledRoot(2, 2), suspect]);
        _follower = Follower(_engine, snapSync: true);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(await _follower.TryBoot(CancellationToken.None), Is.False);
        Assert.That(_engine.Syncs, Is.Empty, "the node syncs only to a commitment L1 holds");
    }

    [Test]
    public async Task Boot_SnapSyncOnASequencerOrComposer_DerivesFromL1WithoutSyncing([Values] bool composer)
    {
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(SettlingL1Block));
        SettledRootLogs().Returns([SettledRoot(2, 2), SettledRoot(SettlingL1Block, 4)]);
        (_config.SequencerEnabled, _config.ComposerEnabled) = (!composer, composer);
        _follower = Follower(_engine, snapSync: true);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(await _follower.TryBoot(CancellationToken.None), Is.True, "a node that builds the chain has no peer to sync it from");
        Assert.That(_engine.Syncs, Is.Empty);
    }

    [Test]
    public async Task Poll_FinalizationEngineBusyOnce_RetriesWithoutAnotherSettlement()
    {
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(SettlingL1Block));
        IEezL2Engine engine = Substitute.For<IEezL2Engine>();
        int attempts = 0;
        engine.UpdateForkchoice(Arg.Any<Hash256>(), Arg.Any<Hash256>(), Arg.Any<Hash256>()).Returns(call =>
            call.ArgAt<Hash256>(2) == L2(2).Hash && ++attempts == 1
                ? Task.FromException(new EezEngineUnavailableException("busy"))
                : _engine.UpdateForkchoice(call.ArgAt<Hash256>(0), call.ArgAt<Hash256>(1), call.ArgAt<Hash256>(2)));
        _follower = Follower(engine);
        await _follower.Boot(CancellationToken.None);
        FollowerProgress first = await _follower.Poll(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(FollowerProgress.Retry));
            Assert.That(_follower.Heads.Safe.Number, Is.EqualTo(2));
            Assert.That(_follower.Heads.Finalized.Number, Is.Zero);
        }
        FollowerProgress second = await _follower.Poll(CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(second, Is.EqualTo(FollowerProgress.CaughtUp));
        Assert.That(_follower.Heads.Finalized.Number, Is.EqualTo(2));
        Assert.That(attempts, Is.EqualTo(2));
    }

    /// <summary>
    /// L1 reorganizes the settling block away:
    /// 1. the next poll sees the last scanned L1 block changed;
    /// 2. the follower resumes from the settlement that survived, and safe and the head move back to it.
    /// </summary>
    [Test]
    public async Task Poll_L1Reorganized_ResumesFromTheLastSurvivingSettlement()
    {
        SettledRootLogs().Returns(_ => [SettledRoot(l1Block: 2, l2Block: 1)]);
        await BootAndPoll();
        Assert.That(_follower.Heads.Safe.Number, Is.EqualTo(2), "precondition: L1 block 3 settled L2 block 2");
        GrowL1(to: 5, fork: "b", from: SettlingL1Block);
        FindSettlingBlocks().Returns([]);
        await _follower.Poll(CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((_follower.Heads.Safe.Number, _follower.Heads.Head.Number), Is.EqualTo((1UL, 1UL)), "safe and the head return to the surviving settlement");
        Assert.That(_scanner.ReceivedCalls().Any(static call => call.GetMethodInfo().Name == nameof(IL1BatchScanner.FindSettlingBlocks)
            && (ulong)call.GetArguments()[0]! == SettlingL1Block), Is.True, "the scan starts over at the reorganized block");
    }

    /// <summary>
    /// Two batches settle the rollup in one L1 block and the engine is busy for the second:
    /// 1. the first batch moved the cursor to L2 block 1, the second fails;
    /// 2. the next poll starts the block over from the cursor before it, not from the first batch's end.
    /// </summary>
    [Test]
    public async Task Poll_EngineBusyMidBlock_RetriesTheBlockFromItsCursor()
    {
        _scanner.Scan(Arg.Any<L1SettlingBlock>(), Arg.Any<EezL1Block>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { Batch(call.ArgAt<L1SettlingBlock>(0)), Batch(call.ArgAt<L1SettlingBlock>(0)) });
        Reconcile().Returns(call => Settled(call, 1), call => Busy(call), call => Settled(call, 1), call => Settled(call, 2));
        await _follower.Boot(CancellationToken.None);
        FollowerProgress progress = await _follower.Poll(CancellationToken.None);
        await _follower.Poll(CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(progress, Is.EqualTo(FollowerProgress.Retry), "a failed poll waits before the next one");
        Assert.That(_cursors.Select(static c => c.Number), Is.EqualTo(new ulong[] { 0, 1, 0, 1 }), "the retried block starts over from the cursor before it");
        Assert.That(_follower.Heads.Safe.Number, Is.EqualTo(2), "the retry settles the block");
    }

    [Test]
    public async Task Poll_DivergenceOnABlockL1Reorganized_IsRetried()
    {
        DivergeAfterL1Reorg();
        await _follower.Boot(CancellationToken.None);
        await Assert.DoesNotThrowAsync(() => _follower.Poll(CancellationToken.None), "a batch L1 reorganized away while it was derived is not a divergence");
    }

    [Test]
    public async Task Poll_KnownL1Reorg_InvalidatesHistoryBeforeUnsafeWork([Values] bool duringDerivation)
    {
        IEezL1History history = Substitute.For<IEezL1History>();
        _follower = Follower(_engine, history);
        await _follower.Boot(CancellationToken.None);
        history.ClearReceivedCalls();
        if (duringDerivation)
            DivergeAfterL1Reorg();
        else
            FindSettlingBlocks().Returns(_ =>
            {
                L1SettlingBlock before = Settling(SettlingL1Block);
                GrowL1(to: 5, fork: "b", from: SettlingL1Block);
                return new[] { before };
            });
        _unsafeHead.Advance(Arg.Any<FollowerHeads>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            history.Received(1).Invalidate();
            return Task.CompletedTask;
        });
        FollowerProgress result = await _follower.Poll(CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result, Is.EqualTo(FollowerProgress.Retry));
        Assert.That(history.ReceivedCalls().Count(), Is.EqualTo(1), "a known reorg retires history before the poll continues");
    }

    [Test]
    public async Task Poll_DivergenceOnACanonicalBlock_Throws()
    {
        Reconcile().Returns(Task.FromException<SettledHead>(new EezFollowerException("diverges")));
        await _follower.Boot(CancellationToken.None);
        await Assert.ThrowsAsync<EezFollowerException>(() => _follower.Poll(CancellationToken.None), "a settlement L1 still holds that the chain cannot reproduce stops the follower");
    }

    [Test]
    public async Task Poll_LatestL1BlockUnchanged_ReadsOnlyTheLatest()
    {
        await BootAndPoll();
        _l1.ClearReceivedCalls();
        _scanner.ClearReceivedCalls();
        await _follower.Poll(CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_l1.ReceivedCalls().Select(static call => call.GetMethodInfo().Name), Is.EqualTo(new[] { nameof(IEezL1Api.GetLatestBlock) }),
        "an unchanged L1 head cannot hide a reorganization, new settlements or a new finalized block");
        Assert.That(_scanner.ReceivedCalls(), Is.Empty, "nothing new on L1 means nothing to scan");
    }

    [Test]
    public async Task Poll_MoreL1BlocksThanOneScan_ReportsItIsBehind()
    {
        _config.L1LogScanBlocks = 2;
        await _follower.Boot(CancellationToken.None);
        Assert.That(await _follower.Poll(CancellationToken.None), Is.EqualTo(FollowerProgress.Behind), "a follower catching up polls again without waiting");
    }

    [Test]
    public async Task Poll_SequencerUnreachable_StillFollowsL1()
    {
        _unsafeHead.Advance(Arg.Any<FollowerHeads>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new HttpRequestException("refused")));
        await BootAndPoll();
        Assert.That(_follower.Heads.Safe.Number, Is.EqualTo(2), "a sequencer failure never holds back what L1 settled");
    }

    [Test]
    public async Task Boot_L1OnAnotherChain_Throws() =>
        await Assert.ThrowsAsync<EezFollowerException>(() =>
        {
            _l1.GetChainId(Arg.Any<CancellationToken>()).Returns(L1ChainId + 1);
            return _follower.Boot(CancellationToken.None);
        }, "following another L1 would derive a chain that was never settled");

    [Test]
    public async Task Step_FollowerCaughtUp_LetsTheSequencerActAndSignsTheHead()
    {
        IEezSequencer sequencer = Substitute.For<IEezSequencer>();
        List<byte[]> published = [];
        using SequencerHeadPublisher publisher = Publisher(published);
        await using EezDriver driver = Driver(sequencer, publisher: publisher);
        await _follower.Boot(CancellationToken.None);
        await driver.Step(default, CancellationToken.None);
        await sequencer.Received(1).Advance(_follower.Heads, Arg.Is<EezL1Block?>(static b => b!.Value.Number == 5), Arg.Any<CancellationToken>());
        Assert.That(published.Select(static message => HeadCodec().TryDecode(message, out VerifiedSequencerHead? head) ? head.Claim.BlockHash : null),
            Is.EqualTo(new[] { _follower.Heads.Head.Hash }), "the caught-up sequencer signs the head it holds");
    }

    [Test]
    public async Task Step_FailedScan_HoldsSequencerThroughBackoffUntilScanSucceeds()
    {
        ManualTimestamper clock = Clock();
        _config.L1PollingIntervalMs = 2_000;
        IEezSequencer sequencer = Substitute.For<IEezSequencer>();
        await using EezDriver driver = Driver(sequencer, clock: clock);
        await _follower.Boot(CancellationToken.None);
        await driver.Step(default, CancellationToken.None);
        sequencer.ClearReceivedCalls();
        GrowL1(to: 6, fork: "a");
        FindSettlingBlocks().Returns(Task.FromException<L1SettlingBlock[]>(new HttpRequestException("unavailable")));
        (DateTimeOffset nextPoll, DateTimeOffset wake) = await driver.Step(default, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_follower.LatestL1!.Value.Number, Is.EqualTo(6));
            Assert.That((nextPoll, wake), Is.EqualTo((clock.UtcNowOffset.AddSeconds(2), clock.UtcNowOffset.AddSeconds(2))));
            Assert.That(sequencer.ReceivedCalls(), Is.Empty);
        }
        await driver.Step(nextPoll, CancellationToken.None);
        Assert.That(sequencer.ReceivedCalls(), Is.Empty, "sequencing remains disabled between polls after a failed scan");
        FindSettlingBlocks().Returns([]);
        clock.Add(TimeSpan.FromSeconds(2));
        await driver.Step(nextPoll, CancellationToken.None);
        await sequencer.Received(1).Advance(_follower.Heads, Arg.Is<EezL1Block?>(static b => b!.Value.Number == 6), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Step_FollowerBehindL1_HoldsTheSequencerAndSignsNoHead()
    {
        IEezSequencer sequencer = Substitute.For<IEezSequencer>();
        List<byte[]> published = [];
        using SequencerHeadPublisher publisher = Publisher(published);
        _config.L1LogScanBlocks = 2;
        ManualTimestamper clock = Clock();
        await using EezDriver driver = Driver(sequencer, clock: clock, publisher: publisher);
        await _follower.Boot(CancellationToken.None);
        (DateTimeOffset nextPoll, DateTimeOffset wake) = await driver.Step(default, CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(sequencer.ReceivedCalls(), Is.Empty, "a batch posted from a cursor L1 already moved past would revert");
        Assert.That((nextPoll, wake), Is.EqualTo((clock.UtcNowOffset, clock.UtcNowOffset)));
        Assert.That(published, Is.Empty, "a head signed while L1 is still ahead would be stale");
    }

    [TestCase(300, 300, TestName = "SequencerDueFirst")]
    [TestCase(5_000, 2_000, TestName = "PollDueFirst")]
    public async Task Step_CaughtUp_WakesForWhicheverIsDueFirst(int sequencerDueMs, int wakeMs)
    {
        ManualTimestamper clock = Clock();
        DateTimeOffset now = clock.UtcNowOffset;
        _config.L1PollingIntervalMs = 2_000;
        IEezSequencer sequencer = Substitute.For<IEezSequencer>();
        sequencer.Advance(Arg.Any<FollowerHeads>(), Arg.Any<EezL1Block?>(), Arg.Any<CancellationToken>()).Returns(now + TimeSpan.FromMilliseconds(sequencerDueMs));
        await using EezDriver driver = Driver(sequencer, clock: clock);
        await _follower.Boot(CancellationToken.None);
        (DateTimeOffset nextPoll, DateTimeOffset wake) = await driver.Step(default, CancellationToken.None);
        Assert.That((nextPoll, wake), Is.EqualTo((now + TimeSpan.FromSeconds(2), now + TimeSpan.FromMilliseconds(wakeMs))),
            "L1 is polled on its interval and a slot is composed on time, not at the next poll");
    }

    [Test]
    public async Task Step_BeforeTheNextPoll_LeavesL1Alone()
    {
        IEezSequencer sequencer = Substitute.For<IEezSequencer>();
        await using EezDriver driver = Driver(sequencer, clock: Clock());
        await _follower.Boot(CancellationToken.None);
        (DateTimeOffset nextPoll, _) = await driver.Step(default, CancellationToken.None);
        _l1.ClearReceivedCalls();
        sequencer.ClearReceivedCalls();
        await driver.Step(nextPoll, CancellationToken.None);
        await _l1.DidNotReceiveWithAnyArgs().GetLatestBlock(default);
        await sequencer.Received(1).Advance(_follower.Heads, Arg.Any<EezL1Block?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Step_SequencerMissesL1ForAMoment_RetriesOnTheNextStep()
    {
        IEezSequencer sequencer = Substitute.For<IEezSequencer>();
        sequencer.Advance(Arg.Any<FollowerHeads>(), Arg.Any<EezL1Block?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<DateTimeOffset>(new L1SourceIncompleteException(5, "not served")));
        await using EezDriver driver = Driver(sequencer);
        await _follower.Boot(CancellationToken.None);
        await Assert.DoesNotThrowAsync(() => driver.Step(default, CancellationToken.None), "an L1 read that fails now is retried, not a reason to stop the node");
    }

    [Test]
    public async Task Start_L1OnAnotherChain_StopsTheNode()
    {
        _l1.GetChainId(Arg.Any<CancellationToken>()).Returns(L1ChainId + 1);
        IProcessExitSource processExit = Substitute.For<IProcessExitSource>();
        await using EezDriver driver = Driver(null, processExit);
        await driver.Start();
        processExit.Received(1).Exit(ExitCodes.InvalidBlock);
    }

    [Test]
    public async Task DisposeAsync_Twice_DoesNotThrow()
    {
        EezDriver driver = Driver(null);
        await driver.DisposeAsync();
        await Assert.DoesNotThrowAsync(async () => await driver.DisposeAsync(), "the stopper and the container may both release the driver");
    }

    [Test]
    public async Task Boot_RecoveryIncomplete_PublishesNoForkchoiceUntilRetrySucceeds()
    {
        IFollowerStateRecovery recovery = RecoverySettledAtFour(_ => Task.FromException(new EezEngineUnavailableException("recovering")));
        bool first = await _follower.TryBoot(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.False);
            Assert.That(_engine.Forkchoices, Is.Empty, "an unavailable checkpoint must not lower persisted safe/finalized heads");
        }
        recovery.Restore(L2(4), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        Assert.That(await _follower.TryBoot(CancellationToken.None), Is.True);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_follower.Heads.Safe.Hash, Is.EqualTo(L2(4).Hash));
        Assert.That(_follower.Heads.Finalized.Hash, Is.EqualTo(L2(2).Hash));
        Assert.That(_engine.Forkchoices.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task Boot_L1ReorganizesDuringRecovery_DoesNotPublishTheOldSettlement()
    {
        RecoverySettledAtFour(_ =>
        {
            GrowL1(5, "replacement", SettlingL1Block);
            return Task.CompletedTask;
        });
        bool booted = await _follower.TryBoot(CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(booted, Is.False);
        Assert.That(_engine.Forkchoices, Is.Empty, "checkpoint recovery cannot publish a settlement reorganized out of L1");
    }

    private async Task BootAndPoll()
    {
        await _follower.Boot(CancellationToken.None);
        await _follower.Poll(CancellationToken.None);
    }

    private IFollowerStateRecovery RecoverySettledAtFour(Func<CallInfo, Task> restore)
    {
        _chain.ForkChoiceUpdated(finalizedBlockHash: L2(2).Hash!, safeBlockBlockHash: L2(4).Hash!);
        SettledRootLogs().Returns([SettledRoot(SettlingL1Block, 4)]);
        IFollowerStateRecovery recovery = Substitute.For<IFollowerStateRecovery>();
        recovery.Restore(L2(4), Arg.Any<CancellationToken>()).Returns(restore);
        _engine.Forkchoices.Clear();
        _follower = Follower(_engine, recovery: recovery);
        return recovery;
    }

    private void DivergeAfterL1Reorg() => Reconcile().Returns(_ =>
    {
        GrowL1(to: 5, fork: "b", from: SettlingL1Block);
        return Task.FromException<SettledHead>(new EezFollowerException("diverges"));
    });

    [TestCase(0, false, TestName = "ValidateSettlement_Rollup0WithoutEmittedRoots_Passes")]
    [TestCase(2, false, TestName = "ValidateSettlement_Rollup0EndpointAtTheLastEmittedRoot_Passes")]
    [TestCase(2, true, TestName = "ValidateSettlement_Rollup0EndpointAtAnEarlierEmittedRoot_Throws")]
    public void ValidateSettlement_Rollup0_RequiresTheLastEmittedRoot(int roots, bool endpointAtFirst)
    {
        BlockHeader endpoint = Build.A.BlockHeader.WithNumber(7).TestObject;
        ValueHash256 reached = endpoint.Hash!.ValueHash256;
        ValueHash256 other = TestItem.KeccakD.ValueHash256;
        SettledRoot[] emitted = roots == 0 ? [] : [Root(0, endpointAtFirst ? reached : other), Root(1, endpointAtFirst ? other : reached)];
        L1SettlingBlock block = new(SettlingL1Block, TestItem.KeccakC, [], emitted);
        IResolveConstraint expected = endpointAtFirst
            ? Throws.TypeOf<EezFollowerException>().With.Message.Contains("did not derive the last emitted root")
            : Throws.Nothing;
        Assert.That(() => Rollup0FollowerRules.Instance.ValidateSettlement(block, new SettledHead(endpoint, Keccak.Zero)), expected);

        static SettledRoot Root(ulong logIndex, ValueHash256 root) => new(SettlingL1Block, TestItem.KeccakC, 0, logIndex, root);
    }

    private Task<SettledHead> Reconcile() =>
        _reconciler.Reconcile(Arg.Any<ScannedBatch>(), Arg.Any<L1Anchor>(), Arg.Any<SettledHead>(), Arg.Any<FollowerHeads>(), Arg.Any<CancellationToken>());

    private Task<L1SettlingBlock[]> FindSettlingBlocks() =>
        _scanner.FindSettlingBlocks(Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>());

    private Task<EezL1Log[]?> SettledRootLogs() => _l1.GetLogs(Registry, L1BatchScanner.L2ExecutionPerformedTopic, L1BatchScanner.RollupTopic(RollupId),
        Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>());

    private static ManualTimestamper Clock() => new(DateTime.UnixEpoch.AddSeconds(1_000));

    [Test]
    [CancelAfter(10_000)]
    public async Task Boot_ForkChain_StartsFromForkBlockWithLegacyFinalized([Values] bool legacySafeBelowF)
    {
        _chain.ForkChoiceUpdated(finalizedBlockHash: L2(1).Hash!, safeBlockBlockHash: legacySafeBelowF ? L2(2).Hash! : null);
        _follower = ForkFollower();

        await _follower.Boot(TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_follower.Heads.Safe.Hash, Is.EqualTo(L2(3).Hash), "with no settlement the follower resumes from F, not genesis");
            Assert.That(_follower.Heads.Finalized.Hash, Is.EqualTo(L2(1).Hash), "GC_FINALIZED stays finalized until L1 finalizes the registration of F");
        }
    }

    [Test]
    public void Boot_ForkChainWithoutLegacyFinalized_Throws()
    {
        _follower = ForkFollower();

        Assert.That(() => _follower.Boot(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<EezFollowerException>().With.Message.Contains("no finalized legacy block"), "F is never finalized before its registration is");
    }

    [Test]
    public void Boot_ForkBlockNotDescendantOfLegacyFinalized_Throws()
    {
        Block side = Build.A.Block.WithParent(L2(0)).WithExtraData([0xAA]).TestObject;
        _chain.SuggestBlock(side, BlockTreeSuggestOptions.ForceDontSetAsMain);
        _chain.ForkChoiceUpdated(finalizedBlockHash: side.Hash!, safeBlockBlockHash: null);
        _follower = ForkFollower();

        Assert.That(_chain.IsMainChain(side.Header), Is.False, "precondition: the legacy finalized block is off the chain of F");
        Assert.That(() => _follower.Boot(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<EezFollowerException>().With.Message.Contains("not a descendant"), "a node never follows an F that crosses GC_FINALIZED");
    }

    [TestCase(4UL, 3UL, TestName = "Poll_ForkRegistrationFinalized_FinalizesForkBlock")]
    [TestCase(3UL, 1UL, TestName = "Poll_ForkRegistrationNotFinalized_KeepsLegacyFinalized")]
    [CancelAfter(10_000)]
    public async Task Poll_ForkRegistration_FinalizesForkBlockOnlyOnceL1FinalizesIt(ulong finalizedL1, ulong finalizedL2)
    {
        CancellationToken token = TestContext.CurrentContext.CancellationToken;
        _chain.ForkChoiceUpdated(finalizedBlockHash: L2(1).Hash!, safeBlockBlockHash: null);
        FindSettlingBlocks().Returns([]);
        RegistrationLogs().Returns(call => RegistrationAtFour(call));
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(finalizedL1));
        _follower = ForkFollower();

        await _follower.Boot(token);
        await _follower.Poll(token);

        Assert.That(_follower.Heads.Finalized.Hash, Is.EqualTo(L2(finalizedL2).Hash), "F and its ancestors are final once L1 finalizes the block with the registration");
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Poll_ForkRegistrationNamesAnotherBlock_Throws()
    {
        CancellationToken token = TestContext.CurrentContext.CancellationToken;
        _chain.ForkChoiceUpdated(finalizedBlockHash: L2(1).Hash!, safeBlockBlockHash: null);
        FindSettlingBlocks().Returns([]);
        RegistrationLogs().Returns([Registration(2, L2(2).Hash!)]);
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(4));
        _follower = ForkFollower();
        await _follower.Boot(token);

        Assert.That(() => _follower.Poll(token),
            Throws.TypeOf<EezFollowerException>().With.Message.Contains("initial commitment"), "the registration designates F; another block is not followed");
    }

    public enum InvalidRegistration
    {
        ForeignAddress,
        AfterTheRange,
        LongData,
        OtherTopic,
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Poll_InvalidRegistrationLog_RetriesAndKeepsLegacyFinalized([Values] InvalidRegistration invalid)
    {
        CancellationToken token = TestContext.CurrentContext.CancellationToken;
        _chain.ForkChoiceUpdated(finalizedBlockHash: L2(1).Hash!, safeBlockBlockHash: null);
        FindSettlingBlocks().Returns([]);
        EezL1Log registration = Registration(4, L2(3).Hash!);
        RegistrationLogs().Returns([invalid switch
        {
            InvalidRegistration.ForeignAddress => registration with { Address = TestItem.AddressF },
            InvalidRegistration.AfterTheRange => registration with { BlockNumber = 5, BlockHash = _l1Chain[5] },
            InvalidRegistration.LongData => registration with { Data = [.. L2(3).Hash!.BytesToArray(), .. L2(3).Hash!.BytesToArray()] },
            _ => registration with { Topics = [Keccak.Compute("RollupUpdated(uint64)"), L1BatchScanner.RollupTopic(RollupId), Keccak.Zero] },
        }]);
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(4));
        _follower = ForkFollower();
        await _follower.Boot(token);

        FollowerProgress progress = await _follower.Poll(token);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(progress, Is.EqualTo(FollowerProgress.Retry), "a log that is not our registration is an incomplete L1 answer");
        Assert.That(_follower.Heads.Finalized.Hash, Is.EqualTo(L2(1).Hash), "GC_FINALIZED stays finalized");
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Poll_RegistrationScan_ResumesWhereThePreviousPollStopped()
    {
        CancellationToken token = TestContext.CurrentContext.CancellationToken;
        _config.L1LogScanBlocks = 2;
        _chain.ForkChoiceUpdated(finalizedBlockHash: L2(1).Hash!, safeBlockBlockHash: null);
        FindSettlingBlocks().Returns([]);
        List<(ulong From, ulong To)> scanned = [];
        RegistrationLogs().Returns(call =>
        {
            scanned.Add((call.ArgAt<ulong>(3), call.ArgAt<ulong>(4)));
            return RegistrationAtFour(call);
        });
        ulong finalizedL1 = 2;
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(_ => L1Block(finalizedL1));
        _follower = ForkFollower();
        await _follower.Boot(token);

        await _follower.Poll(token);
        ulong finalizedAfterFirstPoll = _follower.Heads.Finalized.Number;
        finalizedL1 = 5;
        await _follower.Poll(token);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(finalizedAfterFirstPoll, Is.EqualTo(1), "L1 block 2 holds no registration");
        Assert.That(_follower.Heads.Finalized.Hash, Is.EqualTo(L2(3).Hash), "the second poll finds the registration in L1 block 4");
        Assert.That(scanned, Is.EqualTo(new[] { (1UL, 2UL), (3UL, 4UL) }), "each finalized L1 block is scanned once");
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Poll_ForkFinalizationEngineBusyOnce_FinalizesForkBlockOnTheNextPoll()
    {
        CancellationToken token = TestContext.CurrentContext.CancellationToken;
        _chain.ForkChoiceUpdated(finalizedBlockHash: L2(1).Hash!, safeBlockBlockHash: null);
        FindSettlingBlocks().Returns([]);
        RegistrationLogs().Returns(call => RegistrationAtFour(call));
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1Block(4));
        IEezL2Engine engine = Substitute.For<IEezL2Engine>();
        int attempts = 0;
        engine.UpdateForkchoice(Arg.Any<Hash256>(), Arg.Any<Hash256>(), Arg.Any<Hash256>()).Returns(call =>
            call.ArgAt<Hash256>(2) == L2(3).Hash && ++attempts == 1
                ? Task.FromException(new EezEngineUnavailableException("busy"))
                : _engine.UpdateForkchoice(call.ArgAt<Hash256>(0), call.ArgAt<Hash256>(1), call.ArgAt<Hash256>(2)));
        _follower = ForkFollower(engine);
        await _follower.Boot(token);

        FollowerProgress first = await _follower.Poll(token);
        ulong finalizedAfterFirstPoll = _follower.Heads.Finalized.Number;
        await _follower.Poll(token);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((first, finalizedAfterFirstPoll), Is.EqualTo((FollowerProgress.Retry, 1UL)), "precondition: the engine refused to finalize F");
        Assert.That(_follower.Heads.Finalized.Hash, Is.EqualTo(L2(3).Hash), "the next poll finds the registration again and finalizes F");
        Assert.That(attempts, Is.EqualTo(2));
    }

    [Test]
    public void RollupCreatedTopic_IsTheRegistryEventTopic() =>
        Assert.That(ResumePointFinder.RollupCreatedTopic, Is.EqualTo(new Hash256("0x6867516efd826e92d08e1fdb96524601b1b494dc451db14c3f54299c071b583e")),
            "EEZ.sol: event RollupCreated(uint64 indexed rollupId, address indexed rollupContract, bytes32 initialRoot)");

    [Test]
    [CancelAfter(10_000)]
    public async Task Boot_ForkChainSafeAtF_IgnoresLegacySettlements()
    {
        _chain.ForkChoiceUpdated(finalizedBlockHash: L2(3).Hash!, safeBlockBlockHash: L2(3).Hash!);
        SettledRootLogs().Returns([SettledRoot(SettlingL1Block, 2)]);
        _follower = ForkFollower();

        await _follower.Boot(TestContext.CurrentContext.CancellationToken);

        Assert.That(_follower.Heads.Safe.Hash, Is.EqualTo(L2(3).Hash), "a safe head at F resumes from F, not from a settlement below it");
    }

    [Test]
    public void Boot_ForkBlockMissing_Throws()
    {
        _follower = Follower(_engine, chainRules: EezChainRules.Rollup0.WithFork(ForkChainFixture.Anchor with { Number = 3 }));

        Assert.That(() => _follower.Boot(TestContext.CurrentContext.CancellationToken), Throws.TypeOf<EezFollowerException>(), "a fork chain never falls back to genesis");
    }

    private EezFollower ForkFollower(IEezL2Engine? engine = null) =>
        Follower(engine ?? _engine, chainRules: EezChainRules.Rollup0.WithFork(ForkChainFixture.Anchor with { Number = 3, Hash = L2(3).Hash! }));

    private Task<EezL1Log[]?> RegistrationLogs() => _l1.GetLogs(Registry, ResumePointFinder.RollupCreatedTopic, L1BatchScanner.RollupTopic(RollupId),
        Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>());

    private EezL1Log[] RegistrationAtFour(CallInfo call) =>
        call.ArgAt<ulong>(3) <= 4 && 4 <= call.ArgAt<ulong>(4) ? [Registration(4, L2(3).Hash!)] : [];

    private EezL1Log Registration(ulong l1Block, Hash256 initialRoot) => new()
    {
        Address = Registry,
        Topics = [ResumePointFinder.RollupCreatedTopic, L1BatchScanner.RollupTopic(RollupId), Keccak.Zero],
        Data = initialRoot.BytesToArray(),
        BlockNumber = l1Block,
        BlockHash = _l1Chain[l1Block],
        TransactionHash = Keccak.Compute($"registration {l1Block}"),
    };

    private EezFollower Follower(IEezL2Engine engine, IEezL1History? history = null, IFollowerStateRecovery? recovery = null, IEezFollowerRules? rules = null,
        bool snapSync = false, EezChainRules? chainRules = null)
    {
        rules ??= Rollup0FollowerRules.Instance;
        ResumePointFinder resumePoints = new(_l1, _chain, Registry, RollupId, _config.RegistryDeployBlock, _config.L1LogScanBlocks);
        return new EezFollower(_l1, _scanner, _reconciler, resumePoints, _unsafeHead, new Rollup0HeaderRules(MainnetSpecProvider.Instance, DerivedChain.Context), rules, _chain, engine, _config,
            new SyncConfig { SnapSync = snapSync }, chainRules ?? EezChainRules.Rollup0, LimboLogs.Instance, history, recovery);
    }

    private sealed class RejectingFollowerRules : IEezFollowerRules
    {
        public bool RecheckL1AfterDerivation => false;

        public void ValidateSettlement(L1SettlingBlock block, SettledHead cursor) =>
            throw new EezFollowerException("The profile rejected the settlement.");
    }

    private EezDriver Driver(IEezSequencer? sequencer, IProcessExitSource? processExit = null, ITimestamper? clock = null,
        SequencerHeadPublisher? publisher = null) =>
        new(_follower, sequencer, _config, clock ?? Timestamper.Default, processExit ?? Substitute.For<IProcessExitSource>(), LimboLogs.Instance,
            publisher: publisher);

    private SequencerHeadPublisher Publisher(List<byte[]> published) =>
        new(HeadCodec(), published.Add, _chain, new PrivateKey(TestItem.PrivateKeyB.KeyBytes), RollupId, Timestamper.Default, LimboLogs.Instance);

    private static SequencerHeadCodec HeadCodec() => new(L1ChainId, Registry, RollupId, TestItem.PrivateKeyB.Address);

    private Task<SettledHead> Settled(CallInfo call, ulong l2Block)
    {
        _cursors.Add(call.ArgAt<SettledHead>(2).Endpoint);
        return Task.FromResult(new SettledHead(L2(l2Block), Keccak.Zero));
    }

    private Task<SettledHead> Busy(CallInfo call)
    {
        _cursors.Add(call.ArgAt<SettledHead>(2).Endpoint);
        return Task.FromException<SettledHead>(new EezEngineUnavailableException("busy"));
    }

    private void GrowL1(ulong to, string fork, ulong from = 0)
    {
        for (ulong number = from; number <= to; number++) _l1Chain[number] = Keccak.Compute($"L1 block {number} on fork {fork}");
    }

    private EezL1Block L1Block(ulong number) => new() { Number = number, Hash = _l1Chain[number], MixHash = Keccak.Zero };

    private BlockHeader L2(ulong number) => _chain.FindHeader(number, BlockTreeLookupOptions.None)!;

    private L1SettlingBlock Settling(ulong number) => new(number, _l1Chain[number], [], []);

    private static ScannedBatch Batch(L1SettlingBlock block) => new(
        new L1Batch(block.Number, block.Hash, Keccak.Compute("batch"), 1, true, Keccak.Zero.ValueHash256, [Keccak.OfAnEmptyString.ValueHash256], default),
        new L1Settlement(0, 1, Keccak.OfAnEmptyString.ValueHash256, Keccak.Zero.ValueHash256));

    private EezL1Log SettledRoot(ulong l1Block, ulong l2Block) => new()
    {
        Address = Registry,
        Topics = [L1BatchScanner.L2ExecutionPerformedTopic, L1BatchScanner.RollupTopic(RollupId)],
        Data = [.. L2(l2Block).Hash!.Bytes, .. new byte[32]],
        BlockNumber = l1Block,
        BlockHash = _l1Chain[l1Block],
        TransactionHash = Keccak.Compute($"tx {l1Block}"),
    };
}
