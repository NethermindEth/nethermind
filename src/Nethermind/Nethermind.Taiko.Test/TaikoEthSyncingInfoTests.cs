// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Facade.Eth;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Taiko.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class TaikoEthSyncingInfoTests
{
    [TestCaseSource(nameof(GetFullInfoCases))]
    public SyncingResult GetFullInfo_ReturnsExpected(ulong? suggested, ulong? beacon, ulong? head, SyncStatus innerMode)
    {
        IEthSyncingInfo inner = Substitute.For<IEthSyncingInfo>();
        inner.SyncStatus.Returns(innerMode);

        return new TaikoEthSyncingInfo(BlockTreeWith(suggested, beacon, head), inner).GetFullInfo();
    }

    [Test]
    public void UpdateAndGetSyncTime_TracksTaikoIsSyncing_NotInner()
    {
        // Regression: inner.UpdateAndGetSyncTime() keys off the inner's beacon-unaware
        // IsSyncing(), which is `false` during the very plateau this decorator exists
        // to fix. The stopwatch must run on the decorator's corrected IsSyncing().
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.BestSuggestedBeaconHeader.Returns(Build.A.BlockHeader.WithNumber(1000UL).TestObject);
        blockTree.Head.Returns(Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(500UL).TestObject).TestObject);

        IEthSyncingInfo inner = Substitute.For<IEthSyncingInfo>();
        TaikoEthSyncingInfo info = new(blockTree, inner);

        Assert.That((long)info.UpdateAndGetSyncTime().TotalSeconds, Is.EqualTo(0), "first call: starts the stopwatch");
        Thread.Sleep(10);
        TimeSpan whileSyncing = info.UpdateAndGetSyncTime();
        Assert.That(whileSyncing, Is.GreaterThan(TimeSpan.Zero), "subsequent call while syncing: elapsed");

        // Head catches the beacon pivot — decorator now reports not-syncing, stopwatch stops
        // but retains the total so the final duration stays observable.
        blockTree.Head.Returns(Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(1000UL).TestObject).TestObject);
        TimeSpan afterCatchUp = info.UpdateAndGetSyncTime();
        Assert.That(afterCatchUp, Is.GreaterThanOrEqualTo(whileSyncing), "after catch-up: stops but retains total");

        // Falling behind again resumes (does not reset) the total — no false drop to zero.
        blockTree.Head.Returns(Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(500UL).TestObject).TestObject);
        Assert.That(info.UpdateAndGetSyncTime(), Is.GreaterThanOrEqualTo(afterCatchUp), "after falling behind again: resumes, retains total");
        inner.DidNotReceive().UpdateAndGetSyncTime();
    }

    [Test]
    public void SyncMode_DelegatesToInner()
    {
        IEthSyncingInfo inner = Substitute.For<IEthSyncingInfo>();
        inner.SyncStatus.Returns(SyncStatus.WaitingForBlock);

        Assert.That(new TaikoEthSyncingInfo(Substitute.For<IBlockTree>(), inner).SyncStatus, Is.EqualTo(SyncStatus.WaitingForBlock));
    }

    private static IBlockTree BlockTreeWith(ulong? suggested, ulong? beacon, ulong? head)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.FindBestSuggestedHeader().Returns(suggested is ulong s ? Build.A.BlockHeader.WithNumber(s).TestObject : null);
        blockTree.BestSuggestedBeaconHeader.Returns(beacon is ulong b ? Build.A.BlockHeader.WithNumber(b).TestObject : null);
        blockTree.Head.Returns(head is ulong h ? Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(h).TestObject).TestObject : null);
        return blockTree;
    }

    private static IEnumerable<TestCaseData> GetFullInfoCases()
    {
        // Regression: BeaconSync inserts headers via BestSuggestedBeaconHeader only, so
        // FindBestSuggestedHeader can lag (or be null) even after Head reaches the pivot.
        // Before the fix, isSyncing stuck at true once Head caught up.
        yield return new TestCaseData((ulong?)null, (ulong?)1000UL, (ulong?)1000UL, SyncStatus.None)
            .Returns(SyncingResult.NotSyncing)
            .SetName("BeaconPivot_HeadCaughtUp_NotSyncing");

        yield return new TestCaseData((ulong?)null, (ulong?)1000UL, (ulong?)500UL, SyncStatus.Full | SyncStatus.StateNodes)
            .Returns(new SyncingResult { IsSyncing = true, CurrentBlock = 500UL, HighestBlock = 1000UL, SyncStatus = SyncStatus.Full | SyncStatus.StateNodes })
            .SetName("BeaconPivot_HeadBehind_Syncing");

        yield return new TestCaseData((ulong?)null, (ulong?)null, (ulong?)null, SyncStatus.None)
            .Returns(new SyncingResult { IsSyncing = true, CurrentBlock = 0UL, HighestBlock = 0UL, SyncStatus = SyncStatus.None })
            .SetName("Genesis_Syncing");

        // Both pointers populated — decorator must take max(suggested, beacon).
        yield return new TestCaseData((ulong?)2000UL, (ulong?)1000UL, (ulong?)500UL, SyncStatus.None)
            .Returns(new SyncingResult { IsSyncing = true, CurrentBlock = 500UL, HighestBlock = 2000UL, SyncStatus = SyncStatus.None })
            .SetName("TakesMaxOfBothPointers");
    }
}
