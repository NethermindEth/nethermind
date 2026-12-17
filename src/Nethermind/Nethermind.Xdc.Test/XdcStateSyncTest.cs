// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Autofac.Builder;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Init.Modules;
using Nethermind.Int256;
using Nethermind.State;
using Nethermind.State.Flat;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Sync;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Synchronization.Test.FastSync;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

/// <summary>
/// Verifies that state sync downloads all gap block states before finalizing at the real pivot.
/// </summary>
[TestFixture]
public class XdcStateSyncTest : StateSyncFeedTestsBase
{
    public enum Backend { PatriciaFast, PatriciaSnap, FlatFast, FlatSnap }

    [Test]
    public void Intermediate_flat_state_reads_are_registered_only_for_Xdc([Values] bool xdc)
    {
        IFlatDbManager inner = Substitute.For<IFlatDbManager>();
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new FlatWorldStateModule(new FlatDbConfig { Enabled = true }))
            .AddSingleton<IFlatDbManager>(inner)
            .AddSingleton<INodeRecordBuffer>(Substitute.For<INodeRecordBuffer>())
            .AddSingleton<IResourcePool>(Substitute.For<IResourcePool>());
        if (xdc) builder.AddModule(new XdcModule());

        using IContainer container = builder.Build(ContainerBuildOptions.IgnoreStartableComponents);
        StateId stateId = new(1, TestItem.KeccakA);
        container.Resolve<FlatSyncState>().Publish(stateId, Substitute.For<IPersistence.IPersistenceReader>());

        Assert.That(container.Resolve<IFlatDbManager>().HasStateForBlock(stateId), Is.EqualTo(xdc));
    }

    [Test]
    public async Task RunStateSyncRounds_WithMultiTargetPivot_SyncsAllTargetsBeforeFinalizing(
        [Values] Backend backend,
        [Values(0, 2)] int gapBlockCount,
        [Values] bool verifyTrieOnStateSyncFinished) =>
        await AssertMultiTargetSync(backend, gapBlockCount, verifyTrieOnStateSyncFinished, pivotIsGap: false);

    [Test]
    public async Task Stores_snapshot_when_the_final_pivot_is_a_gap(
        [Values(Backend.PatriciaSnap, Backend.FlatSnap)] Backend backend,
        [Values] bool verifyTrieOnStateSyncFinished) =>
        await AssertMultiTargetSync(backend, 2, verifyTrieOnStateSyncFinished, pivotIsGap: true);

    private async Task AssertMultiTargetSync(Backend backend, int gapBlockCount, bool verifyTrieOnStateSyncFinished, bool pivotIsGap)
    {
        bool useFlatDb = backend is Backend.FlatFast or Backend.FlatSnap;
        bool snapSync = backend is Backend.PatriciaSnap or Backend.FlatSnap;
        RemoteDbContext remote = new(_logManager);
        byte[] code = [0x60, 0x00, 0x54, 0x60, 0x00, 0x52, 0x60, 0x20, 0x60, 0x00, 0xf3];
        remote.CodeDb[Keccak.Compute(code).Bytes] = code;

        void SetContractState(byte value)
        {
            StorageTree storage = SetStorage(remote.TrieStore, value, TestItem.AddressD);
            remote.StateTree.Set(TestItem.AddressD, Build.An.Account.WithCode(code).WithStorageRoot(storage.RootHash).TestObject);
        }

        XdcBlockHeader[] gapBlocks = new XdcBlockHeader[gapBlockCount];
        for (int i = 0; i < gapBlockCount; i++)
        {
            SetContractState((byte)(i + 1));
            remote.StateTree.Set(TestItem.Addresses[i], Build.An.Account.WithBalance((uint)(i + 1)).TestObject);
            remote.StateTree.UpdateRootHash();
            remote.StateTree.Commit();

            gapBlocks[i] = new XdcBlockHeaderBuilder()
                .WithNumber((ulong)(i + 1) * 25)
                .WithStateRoot(remote.StateTree.RootHash)
                .TestObject;
        }

        // Final pivot state
        SetContractState((byte)(gapBlockCount + 1));
        remote.StateTree.Set(TestItem.AddressC, Build.An.Account.WithBalance(99).TestObject);
        remote.StateTree.UpdateRootHash();
        remote.StateTree.Commit();

        XdcBlockHeader xdcFinalPivot = new XdcBlockHeaderBuilder()
            .WithNumber((ulong)(gapBlockCount + 1) * 25)
            .WithStateRoot(remote.StateTree.RootHash)
            .TestObject;

        if (pivotIsGap) gapBlocks = [.. gapBlocks, xdcFinalPivot];

        IXdcStateSyncSnapshotManager snapshotManager = Substitute.For<IXdcStateSyncSnapshotManager>();
        snapshotManager.GetGapBlocks(xdcFinalPivot).Returns(gapBlocks);
        List<ulong> syncedStates = [];

        await using IContainer container = PrepareDownloader(remote, configureBuilder: builder =>
        {
            builder
                .AddDecorator<ISyncConfig>((_, syncConfig) =>
                {
                    syncConfig.VerifyTrieOnStateSyncFinished = verifyTrieOnStateSyncFinished;
                    syncConfig.SnapSync = snapSync;
                    return syncConfig;
                })
                .AddDecorator<IFullStateFinder>((_, inner) => new RecordingFullStateFinder(inner, syncedStates))
                .AddSingleton<IXdcStateSyncSnapshotManager>(snapshotManager)
                .AddXdcFlatStateSync();

            builder.AddSingleton<IStateSyncPivot>(context =>
            {
                // The XDC pivot is queued through a narrow mock, but its final hash is taken from the
                // real canonical fixture so StateSyncRunner's verification guard checks normal chain state.
                IBlockTree canonicalBlockTree = context.Resolve<IBlockTree>();
                xdcFinalPivot.Hash = canonicalBlockTree.FindHeader(xdcFinalPivot.Number)!.Hash;
                foreach (XdcBlockHeader gapBlock in gapBlocks)
                    gapBlock.Hash = canonicalBlockTree.FindHeader(gapBlock.Number)!.Hash;

                IBlockTree blockTree = Substitute.For<IBlockTree>();
                blockTree.FindHeader(xdcFinalPivot.Number).Returns(xdcFinalPivot);
                blockTree.IsMainChain(Arg.Any<BlockHeader>()).Returns(call => canonicalBlockTree.IsMainChain(call.Arg<BlockHeader>()));

                ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
                syncConfig.PivotNumber.Returns(xdcFinalPivot.Number);

                return new XdcStateSyncPivot(blockTree, syncConfig, snapshotManager, _logManager);
            });
        }, useFlatDb: useFlatDb);

        SafeContext ctx = container.Resolve<SafeContext>();
        IStateReader stateReader = container.Resolve<IStateReader>();
        IStateBoundary stateBoundary = container.Resolve<IStateBoundary>();
        List<ulong> storedGapBlockNumbers = [];

        snapshotManager.When(manager => manager.StoreSnapshot(Arg.Any<XdcBlockHeader>())).Do(callInfo =>
        {
            XdcBlockHeader gapBlock = callInfo.Arg<XdcBlockHeader>();
            storedGapBlockNumbers.Add(gapBlock.Number);
            using IReadOnlyTxProcessorSource source = container.Resolve<IReadOnlyTxProcessingEnvFactory>().Create();
            using IReadOnlyTxProcessingScope scope = source.Build(gapBlock);
            Transaction call = Build.A.Transaction.WithSenderAddress(Address.SystemUser)
                .WithTo(TestItem.AddressD).WithGasLimit(100_000).WithGasPrice(0).TestObject;
            CallOutputTracer tracer = new();
            scope.TransactionProcessor.CallAndRestore(call, gapBlock, tracer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
                Assert.That(new UInt256(tracer.ReturnValue, isBigEndian: true), Is.EqualTo((UInt256)(gapBlock.Number / 25)),
                    "the gap contract must execute against its fully downloaded storage and code");
                Assert.That(
                    stateReader.HasStateForBlock(gapBlock),
                    Is.True,
                    $"gap block {gapBlock.Number} state must be visible before its snapshot is stored");
                Assert.That(
                    stateBoundary.OldestStateBlock,
                    Is.Null,
                    "state boundary must not advance before gap snapshots are stored");
            }
        });

        IPersistence? flatPersistence = useFlatDb ? container.Resolve<IPersistence>() : null;
        if (backend == Backend.FlatFast)
        {
            // As an import cut short by a crash leaves flat: part of some state, and no state pointer.
            using IPersistence.IWriteBatch leftover = flatPersistence!.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
            leftover.SetStorage(TestItem.AddressE, 1, 7);
        }

        await ActivateAndWait(ctx, includeSnap: snapSync);

        Assert.That(
            storedGapBlockNumbers,
            Is.EqualTo(gapBlocks.Select(static block => block.Number)),
            "gap snapshots must be consumed in order");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(syncedStates, Is.EqualTo(new[] { xdcFinalPivot.Number }), "only the final pivot may change sync mode");
            foreach (XdcBlockHeader gapBlock in gapBlocks)
            {
                Assert.That(stateReader.HasStateForBlock(gapBlock), Is.EqualTo(!useFlatDb || gapBlock == xdcFinalPivot), $"gap block {gapBlock.Number} state retention");
            }

            if (snapSync)
            {
                Assert.That(ctx.SyncPeerMocks.Sum(peer => peer.AccountRangeRequests), Is.Positive);
                Assert.That(ctx.SyncPeerMocks.Sum(peer => peer.StorageRangeRequests), Is.Positive);
                Assert.That(ctx.SyncPeerMocks.Sum(peer => peer.CodeRequests), Is.Positive);
            }

            Assert.That(stateReader.HasStateForBlock(xdcFinalPivot), Is.True, "final pivot state must be synced");
            if (flatPersistence is not null)
            {
                using IPersistence.IPersistenceReader flatReader = flatPersistence.CreateReader();
                UInt256 leftoverSlot = 0;
                Assert.That(flatReader.TryGetSlot(TestItem.AddressE, 1, ref leftoverSlot), Is.False, "nothing an interrupted import left may outlive the sync");
            }

            Assert.That(
                stateBoundary.OldestStateBlock,
                Is.EqualTo(xdcFinalPivot.Number),
                "only the final pivot may advance the state boundary");
        }
    }

    private sealed class RecordingFullStateFinder(IFullStateFinder inner, List<ulong> syncedStates) : IFullStateFinder
    {
        public ulong FindBestFullState() => inner.FindBestFullState();

        public void OnStateSynced(ulong blockNumber)
        {
            syncedStates.Add(blockNumber);
            inner.OnStateSynced(blockNumber);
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
        IXdcStateSyncSnapshotManager snapshotManager = Substitute.For<IXdcStateSyncSnapshotManager>();

        XdcStateSyncPivot statePivot = new(blockTree, syncConfig, snapshotManager, _logManager);

        // The header sync downloads the pivot itself, so it is not in the block tree when state sync starts
        using (Assert.EnterMultipleScope())
        {
            Assert.That(statePivot.GetPivotHeader(), Is.Null);
            Assert.That(statePivot.CheckForInvalidTarget(), Is.Null);
        }

        // Pivot inserted, but the gap blocks below it have not arrived
        blockTree.FindHeader(pivot.Number).Returns(pivot);
        snapshotManager.GetGapBlocks(pivot).Returns((XdcBlockHeader[]?)null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(statePivot.GetPivotHeader(), Is.Null);
            Assert.That(statePivot.CheckForInvalidTarget(), Is.Null);
        }

        snapshotManager.GetGapBlocks(pivot).Returns([gapBlock]);
        Assert.That(statePivot.GetPivotHeader(), Is.EqualTo(gapBlock));

        Assert.That(statePivot.GetPivotHeader(), Is.EqualTo(gapBlock));
        snapshotManager.DidNotReceive().StoreSnapshot(Arg.Any<XdcBlockHeader>());

        statePivot.OnStateSynced(pivot);
        Assert.That(statePivot.GetPivotHeader(), Is.EqualTo(gapBlock));

        statePivot.OnStateSynced(gapBlock);
        Assert.That(statePivot.GetPivotHeader(), Is.EqualTo(pivot));
        statePivot.OnStateSynced(gapBlock);
        snapshotManager.Received(1).StoreSnapshot(gapBlock);
    }

    [Test]
    public async Task Gap_targets_can_be_observed_while_the_runner_consumes_them()
    {
        XdcBlockHeader[] gaps = Enumerable.Range(1, 256).Select(number => new XdcBlockHeaderBuilder().WithNumber((ulong)number).TestObject).ToArray();
        XdcBlockHeader pivot = new XdcBlockHeaderBuilder().WithNumber(257).TestObject;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.FindHeader(pivot.Number).Returns(pivot);
        blockTree.IsMainChain(Arg.Any<BlockHeader>()).Returns(call => call.Arg<BlockHeader>().Number > 0);
        ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
        syncConfig.PivotNumber.Returns(pivot.Number);
        IXdcStateSyncSnapshotManager snapshotManager = Substitute.For<IXdcStateSyncSnapshotManager>();
        snapshotManager.GetGapBlocks(pivot).Returns(gaps);
        XdcStateSyncPivot statePivot = new(blockTree, syncConfig, snapshotManager, _logManager);
        Assert.That(statePivot.GetPivotHeader(), Is.SameAs(gaps[0]));

        using Barrier barrier = new(2);
        void Synchronize()
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Concurrent pivot observation stalled.");
        }

        await Task.WhenAll(Task.Run(() =>
        {
            foreach (XdcBlockHeader gap in gaps)
            {
                Synchronize();
                statePivot.OnStateSynced(gap);
                Synchronize();
            }
        }), Task.Run(() =>
        {
            foreach (XdcBlockHeader _ in gaps)
            {
                Synchronize();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(statePivot.GetPivotHeader(), Is.Not.Null);
                    Assert.That(statePivot.CheckForInvalidTarget(), Is.Null);
                }
                Synchronize();
            }
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(statePivot.GetPivotHeader(), Is.SameAs(pivot));
            Assert.That(statePivot.CanFinalize(pivot), Is.True);
        }
        snapshotManager.Received(gaps.Length).StoreSnapshot(Arg.Any<XdcBlockHeader>());
    }

    [Test]
    public async Task Runner_stops_when_a_fixed_target_is_reorged_during_feed_dispatch([Values] bool orphanGap, [Values] bool snapSync)
    {
        XdcBlockHeader pivot = new XdcBlockHeaderBuilder().WithNumber(100).TestObject;
        XdcBlockHeader gapBlock = new XdcBlockHeaderBuilder().WithNumber(50).WithStateRoot(TestItem.KeccakA).TestObject;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.FindHeader(pivot.Number).Returns(pivot);
        blockTree.IsMainChain(pivot).Returns(true);
        blockTree.IsMainChain(gapBlock).Returns(true);
        ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
        syncConfig.PivotNumber.Returns(pivot.Number);
        IXdcStateSyncSnapshotManager snapshotManager = Substitute.For<IXdcStateSyncSnapshotManager>();
        snapshotManager.GetGapBlocks(pivot).Returns([gapBlock]);
        XdcStateSyncPivot statePivot = new(blockTree, syncConfig, snapshotManager, _logManager);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(statePivot.GetPivotHeader(), Is.EqualTo(gapBlock));
            Assert.That(statePivot.CheckForInvalidTarget(), Is.Null);
        }
        XdcBlockHeader orphan = orphanGap ? gapBlock : pivot;
        int feedCalls = 0;
        void Reorg()
        {
            Interlocked.Increment(ref feedCalls);
            blockTree.IsMainChain(orphan).Returns(false);
        }
        void RestoreCanonicality() => blockTree.IsMainChain(orphan).Returns(true);

        await using IContainer container = PrepareDownloader(new RemoteDbContext(_logManager), configureBuilder: builder => builder
            .AddSingleton<IStateSyncPivot>(statePivot)
            .AddDecorator<ISyncConfig>((_, config) =>
            {
                config.SnapSync = snapSync;
                return config;
            })
            .AddDecorator<ISimpleSyncFeed<StateSyncBatch>>((_, inner) => new ReorgFeed<StateSyncBatch>(inner, Reorg, RestoreCanonicality))
            .AddDecorator<ISimpleSyncFeed<SnapSyncBatch>>((_, inner) => new ReorgFeed<SnapSyncBatch>(inner, Reorg, RestoreCanonicality)));

        await Assert.ThatAsync(() => ActivateAndWait(container.Resolve<SafeContext>(), timeout: 5000, includeSnap: snapSync),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains($"{orphan.Number} ({orphan.Hash})")
                .And.Message.Contains("Restart with a canonical sync pivot"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(feedCalls, Is.EqualTo(1), "the invalid pivot must end the feed without a retry loop or another sync phase");
            Assert.That(container.Resolve<IStateBoundary>().OldestStateBlock, Is.Null);
            Assert.That(blockTree.IsMainChain(orphan), Is.True);
            Assert.That(statePivot.CheckForInvalidTarget(), Is.SameAs(orphan), "restoring canonicality must not turn an aborted range phase into a successful one");
        }
        snapshotManager.DidNotReceive().StoreSnapshot(Arg.Any<XdcBlockHeader>());
    }

    private sealed class ReorgFeed<T>(ISimpleSyncFeed<T> inner, Action reorg, Action restoreCanonicality) : ISimpleSyncFeed<T> where T : class
    {
        public async Task<T?> PrepareRequest(CancellationToken token)
        {
            reorg();
            T? request = await inner.PrepareRequest(token);
            if (request is null) restoreCanonicality();
            return request;
        }

        public SyncResponseHandlingResult HandleResponse(T response, PeerInfo? peer = null) => inner.HandleResponse(response, peer);
    }
}
