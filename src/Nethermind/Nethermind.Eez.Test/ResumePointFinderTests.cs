// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Follower;
using NSubstitute;
using NSubstitute.Core;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class ResumePointFinderTests
{
    private const ulong RollupId = 1;
    private const ulong DeployBlock = 3;
    private static readonly Address Registry = new("0x5fbdb2315678afecb367f032d93f642f64180aa3");

    private IEezL1Api _l1 = null!;
    private IBlockTree _l2 = null!;

    [SetUp]
    public void SetUp()
    {
        _l1 = Substitute.For<IEezL1Api>();
        _l2 = Build.A.BlockTree().OfChainLength(10).TestObject;
        for (ulong number = DeployBlock; number <= 100; number++) L1Block(number, 0, Keccak.Zero);
    }

    /// <summary>
    /// Two batches settle our rollup in L1 block 40, ending at L2 blocks 5 and then 7:
    /// the block's final commitment is 7, so the follower resumes there, after block 40.
    /// </summary>
    [Test]
    public async Task Find_BlockWithTwoSettlements_ResumesAtItsLastOne()
    {
        Settlements(Settled(40, 1, 0, 5), Settled(40, 3, 0, 7), Settled(30, 1, 0, 2));
        SettledRecord? record = await Finder(scanBlocks: 100).Find(100, CancellationToken.None);
        Assert.That((record?.L1Number, record?.L2End.Number), Is.EqualTo(((ulong?)40, (ulong?)7)), "the commitment L1 stores after block 40");
    }

    [Test]
    public async Task Find_LatestSettlementNotLocal_FallsBackToTheLastLocalOne()
    {
        Settlements(Settled(50, 0, 0, Keccak.Compute("a block this node never derived")), Settled(30, 1, 0, 4));
        SettledRecord? record = await Finder(scanBlocks: 100).Find(100, CancellationToken.None);
        Assert.That(record?.L2End.Number, Is.EqualTo(4), "a settlement of blocks the local chain does not hold cannot be resumed from");
    }

    [Test]
    public async Task Find_SettlementOnAReorganizedL1Block_IsSkipped()
    {
        EezL1Log orphaned = Settled(50, 0, 0, 8) with { BlockHash = Keccak.Compute("orphaned L1 block 50") };
        Settlements(orphaned, Settled(30, 1, 0, 4));
        SettledRecord? record = await Finder(scanBlocks: 100).Find(100, CancellationToken.None);
        Assert.That(record?.L1Number, Is.EqualTo(30), "a settlement L1 reorganized away no longer counts");
    }

    [Test]
    public async Task Find_OlderSettlementBeyondOneChunk_KeepsWalkingBack()
    {
        SettlementsIn(call => call.ArgAt<ulong>(3) <= 12 && call.ArgAt<ulong>(4) >= 12 ? new[] { Settled(12, 0, 0, 3) } : []);
        SettledRecord? record = await Finder(scanBlocks: 10).Find(100, CancellationToken.None);
        Assert.That(record?.L1Number, Is.EqualTo(12), "the search goes back chunk by chunk to the deploy block");
    }

    [Test]
    public async Task Find_NodeRefusesTheChunk_HalvesUntilItServesIt()
    {
        SettlementsIn(call => call.ArgAt<ulong>(4) - call.ArgAt<ulong>(3) >= 8 ? null
                : call.ArgAt<ulong>(3) <= 40 && call.ArgAt<ulong>(4) >= 40 ? new[] { Settled(40, 0, 0, 6) } : []);
        SettledRecord? record = await Finder(scanBlocks: 100).Find(100, CancellationToken.None);
        Assert.That(record?.L2End.Number, Is.EqualTo(6), "a node that caps the log range still serves the search in smaller pieces");
    }

    [Test]
    public async Task Find_NothingSettled_ReturnsNull()
    {
        Settlements();
        Assert.That(await Finder(scanBlocks: 100).Find(100, CancellationToken.None), Is.Null, "with no settlement the follower starts from genesis");
    }

    [Test]
    public async Task FindSyncTarget_CommitmentsInAdjacentRanges_PairsTheLastTwo()
    {
        Finalized(100);
        SettlementsIn(call => [.. new[] { Settled(40, 0, 0, 5), Settled(41, 0, 0, 7) }.Where(log =>
            log.BlockNumber >= call.ArgAt<ulong>(3) && log.BlockNumber <= call.ArgAt<ulong>(4))]);
        Assert.That(await Finder(scanBlocks: 2).FindSyncTarget(CancellationToken.None), Is.EqualTo((L2(7), L2(5))),
            "the commitment before the last one can sit in the next range down");
    }

    [Test]
    public async Task FindSyncTarget_SameRootSettledTwice_FindsNoTarget()
    {
        Finalized(100);
        Settlements(Settled(40, 0, 0, 5), Settled(30, 0, 0, 5));
        Assert.That(await Finder(scanBlocks: 100).FindSyncTarget(CancellationToken.None), Is.Null,
            "a commitment repeated on L1 is still one commitment, with nothing finalized before it");
    }

    [Test]
    public async Task FindSyncTarget_LogWithoutRootAboveCommitments_IsSkipped()
    {
        Finalized(100);
        Settlements(Settled(50, 0, 0, 9) with { Data = [] }, Settled(40, 0, 0, 7), Settled(30, 0, 0, 5));
        Assert.That(await Finder(scanBlocks: 100).FindSyncTarget(CancellationToken.None), Is.EqualTo((L2(7), L2(5))));
    }

    [Test]
    public void Search_LogThatIsNotOurSettlement_Throws([Values] ForeignLog foreign, [Values] bool syncTarget)
    {
        Finalized(100);
        Settlements(Foreign(Settled(40, 0, 0, 7), foreign), Settled(30, 0, 0, 5));
        ResumePointFinder finder = Finder(scanBlocks: 100);
        Assert.That(() => syncTarget ? finder.FindSyncTarget(CancellationToken.None) : (Task)finder.Find(100, CancellationToken.None),
            Throws.TypeOf<L1SourceIncompleteException>(), "the node resumes and syncs only from a commitment our registry settled for our rollup");
    }

    [Test]
    public async Task FindSyncTarget_CommitmentsAfterFinality_TargetsTheLastOneWithTheFinalizedOneAsFinalized()
    {
        Finalized(60);
        Latest(100);
        Settlements(Settled(90, 0, 0, 9), Settled(80, 0, 0, 8) with { BlockHash = Keccak.Compute("reorganized L1 block 80") },
            Settled(50, 0, 0, 7), Settled(40, 0, 0, 5));
        Assert.That(await Finder(scanBlocks: 100).FindSyncTarget(CancellationToken.None), Is.EqualTo((L2(9), L2(7))),
            "the head follows L1 as a consensus client's head does, so the snap sync pivot stays inside the state peers serve");
    }

    [Test]
    public void FindSyncTarget_FinalizedCommitmentOnAnotherL1Block_Throws()
    {
        Finalized(100);
        Settlements(Settled(40, 0, 0, 7), Settled(30, 0, 0, 5) with { BlockHash = Keccak.Compute("orphaned L1 block 30") });
        Assert.That(() => Finder(scanBlocks: 100).FindSyncTarget(CancellationToken.None), Throws.TypeOf<L1SourceIncompleteException>(),
            "the commitment the node takes as finalized must sit on a canonical L1 block too");
    }

    private ResumePointFinder Finder(ulong scanBlocks) => new(_l1, _l2, Registry, RollupId, DeployBlock, scanBlocks);

    private void Settlements(params EezL1Log[] logs) =>
        _l1.GetLogs(Registry, L1BatchScanner.L2ExecutionPerformedTopic, L1BatchScanner.RollupTopic(RollupId), Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(logs);

    private EezL1Log Settled(ulong l1Block, ulong transactionIndex, ulong logIndex, ulong l2Block) =>
        Settled(l1Block, transactionIndex, logIndex, _l2.FindHeader(l2Block)!.Hash!);

    private static EezL1Log Settled(ulong l1Block, ulong transactionIndex, ulong logIndex, Hash256 root) => new()
    {
        Address = Registry,
        Topics = [L1BatchScanner.L2ExecutionPerformedTopic, L1BatchScanner.RollupTopic(RollupId)],
        Data = [.. root.Bytes, .. new byte[32]],
        BlockNumber = l1Block,
        BlockHash = L1Hash(l1Block),
        TransactionHash = Keccak.Compute($"tx {l1Block} {transactionIndex}"),
        TransactionIndex = transactionIndex,
        LogIndex = logIndex,
    };

    private static EezL1Log Foreign(EezL1Log log, ForeignLog foreign) => foreign switch
    {
        ForeignLog.OtherContract => log with { Address = TestItem.AddressC },
        ForeignLog.OtherRollup => log with { Topics = [L1BatchScanner.L2ExecutionPerformedTopic, L1BatchScanner.RollupTopic(RollupId + 1)] },
        ForeignLog.OtherEvent => log with { Topics = [Keccak.Compute("OtherEvent(uint64)"), L1BatchScanner.RollupTopic(RollupId)] },
        _ => log with { Topics = [L1BatchScanner.L2ExecutionPerformedTopic] },
    };

    private void SettlementsIn(Func<CallInfo, EezL1Log[]?> logs) =>
        _l1.GetLogs(Registry, L1BatchScanner.L2ExecutionPerformedTopic, L1BatchScanner.RollupTopic(RollupId), Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(logs);

    private void L1Block(ulong number, ulong timestamp, Hash256 mixHash) =>
        _l1.GetBlockByNumber(number, Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = number, Hash = L1Hash(number), Timestamp = timestamp, MixHash = mixHash });

    private void Finalized(ulong number)
    {
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = number, Hash = L1Hash(number), MixHash = Keccak.Zero });
        Latest(number);
    }

    private void Latest(ulong number) =>
        _l1.GetLatestBlock(Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = number, Hash = L1Hash(number), MixHash = Keccak.Zero });

    private Hash256 L2(ulong number) => _l2.FindHeader(number)!.Hash!;

    private static Hash256 L1Hash(ulong number) => Keccak.Compute($"L1 block {number}");

    public enum ForeignLog
    {
        OtherContract,
        OtherRollup,
        OtherEvent,
        ShortTopics,
    }
}
