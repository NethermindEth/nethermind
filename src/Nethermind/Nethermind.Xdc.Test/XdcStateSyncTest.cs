// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.State;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.Test.FastSync;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

/// <summary>
/// Verifies that state sync downloads all gap block states before finalizing at the real pivot.
/// </summary>
[TestFixture]
public class XdcStateSyncTest : StateSyncFeedTestsBase
{
    [Test]
    public async Task RunStateSyncRounds_WithMultiTargetPivot_SyncsAllTargetsBeforeFinalizing(
        [Values(0, 2)] int gapBlockCount,
        [Values] bool verifyTrieOnStateSyncFinished)
    {
        RemoteDbContext remote = new(_logManager);

        XdcBlockHeader[] gapBlocks = new XdcBlockHeader[gapBlockCount];
        for (int i = 0; i < gapBlockCount; i++)
        {
            remote.StateTree.Set(TestItem.Addresses[i], Build.An.Account.WithBalance((uint)(i + 1)).TestObject);
            remote.StateTree.UpdateRootHash();
            remote.StateTree.Commit();

            gapBlocks[i] = new XdcBlockHeaderBuilder()
                .WithNumber((ulong)(i + 1) * 25)
                .WithStateRoot(remote.StateTree.RootHash)
                .TestObject;
        }

        // Final pivot state
        remote.StateTree.Set(TestItem.AddressC, Build.An.Account.WithBalance(99).TestObject);
        remote.StateTree.UpdateRootHash();
        remote.StateTree.Commit();

        XdcBlockHeader xdcFinalPivot = new XdcBlockHeaderBuilder()
            .WithNumber((ulong)(gapBlockCount + 1) * 25)
            .WithStateRoot(remote.StateTree.RootHash)
            .TestObject;

        IXdcStateSyncSnapshotManager snapshotManager = Substitute.For<IXdcStateSyncSnapshotManager>();
        snapshotManager.GetGapBlocks(xdcFinalPivot).Returns(gapBlocks);

        await using IContainer container = PrepareDownloader(remote, configureBuilder: builder =>
        {
            builder
                .AddDecorator<ISyncConfig>((_, syncConfig) =>
                {
                    syncConfig.VerifyTrieOnStateSyncFinished = verifyTrieOnStateSyncFinished;
                    return syncConfig;
                })
                .AddSingleton<IXdcStateSyncSnapshotManager>(snapshotManager);

            builder.AddSingleton<IStateSyncPivot>(context =>
            {
                // The XDC pivot is queued through a narrow mock, but its final hash is taken from the
                // real canonical fixture so StateSyncRunner's verification guard checks normal chain state.
                IBlockTree canonicalBlockTree = context.Resolve<IBlockTree>();
                xdcFinalPivot.Hash = canonicalBlockTree.FindHeader(xdcFinalPivot.Number)!.Hash;

                IBlockTree blockTree = Substitute.For<IBlockTree>();
                blockTree.FindHeader(xdcFinalPivot.Number).Returns(xdcFinalPivot);

                ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
                syncConfig.PivotNumber.Returns(xdcFinalPivot.Number);

                IStateReader stateReader = context.Resolve<IStateReader>();
                ITreeSyncStore treeSyncStore = context.Resolve<ITreeSyncStore>();
                return new XdcStateSyncPivot(blockTree, syncConfig, stateReader, snapshotManager, _logManager, treeSyncStore);
            });
        });

        SafeContext ctx = container.Resolve<SafeContext>();
        ITreeSyncStore treeSyncStore = container.Resolve<ITreeSyncStore>();
        IStateReader stateReader = container.Resolve<IStateReader>();
        IStateBoundary stateBoundary = container.Resolve<IStateBoundary>();
        List<ulong> storedGapBlockNumbers = [];

        snapshotManager.When(manager => manager.StoreSnapshot(Arg.Any<XdcBlockHeader>())).Do(callInfo =>
        {
            XdcBlockHeader gapBlock = callInfo.Arg<XdcBlockHeader>();
            storedGapBlockNumbers.Add(gapBlock.Number);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(treeSyncStore.NodeExists(null, TreePath.Empty, gapBlock.StateRoot!.ValueHash256), Is.True,
                    $"gap block {gapBlock.Number} state must be synced before its snapshot is stored");
                Assert.That(
                    stateReader.HasStateForBlock(gapBlock),
                    Is.True,
                    $"gap block {gapBlock.Number} state must be visible before its snapshot is stored");
                Assert.That(
                    stateBoundary.OldestStateBlock,
                    Is.Null,
                    "state boundary must not advance while gap snapshots are stored");
            }
        });

        await ctx.RunFinalizingFeed(ctx.CancellationToken).WaitAsync(TimeSpan.FromMilliseconds(TimeoutLength));

        Assert.That(
            storedGapBlockNumbers,
            Is.EqualTo(gapBlocks.Select(static block => block.Number)),
            "gap snapshots must be consumed in order");

        using (Assert.EnterMultipleScope())
        {
            foreach (XdcBlockHeader gapBlock in gapBlocks)
            {
                Assert.That(stateReader.HasStateForBlock(gapBlock), Is.True, $"gap block {gapBlock.Number} state must be synced");
            }

            Assert.That(stateReader.HasStateForBlock(xdcFinalPivot), Is.True, "final pivot state must be synced");
            Assert.That(
                stateBoundary.OldestStateBlock,
                Is.EqualTo(xdcFinalPivot.Number),
                "only the final pivot may advance the state boundary");
        }
    }

    [Test]
    public void GetPivotHeader_WhenHeadersAreNotDownloadedYet_RetriesUntilGapBlocksResolve()
    {
        XdcBlockHeader pivot = new XdcBlockHeaderBuilder().WithNumber(100).TestObject;
        XdcBlockHeader gapBlock = new XdcBlockHeaderBuilder().WithNumber(50).TestObject;

        IBlockTree blockTree = Substitute.For<IBlockTree>();
        ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
        syncConfig.PivotNumber.Returns(pivot.Number);
        IStateReader stateReader = Substitute.For<IStateReader>();
        IXdcStateSyncSnapshotManager snapshotManager = Substitute.For<IXdcStateSyncSnapshotManager>();

        XdcStateSyncPivot statePivot = new(blockTree, syncConfig, stateReader, snapshotManager, _logManager);

        // The header sync downloads the pivot itself, so it is not in the block tree when state sync starts
        Assert.That(statePivot.GetPivotHeader(), Is.Null);

        // Pivot inserted, but the gap blocks below it have not arrived
        blockTree.FindHeader(pivot.Number).Returns(pivot);
        snapshotManager.GetGapBlocks(pivot).Returns((XdcBlockHeader[]?)null);
        Assert.That(statePivot.GetPivotHeader(), Is.Null);

        snapshotManager.GetGapBlocks(pivot).Returns([gapBlock]);
        Assert.That(statePivot.GetPivotHeader(), Is.EqualTo(gapBlock));

        // The gap block is enqueued exactly once, so completing it advances to the pivot
        stateReader.HasStateForBlock(gapBlock).Returns(true);
        Assert.That(statePivot.GetPivotHeader(), Is.EqualTo(pivot));
    }
}
