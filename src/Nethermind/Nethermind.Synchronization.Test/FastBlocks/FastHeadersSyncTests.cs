// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.Visitors;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Modules;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State.Repositories;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using Nethermind.Synchronization.Reporting;
using Nethermind.Stats.SyncLimits;
using NSubstitute;
using NUnit.Framework;
using BlockTree = Nethermind.Blockchain.BlockTree;

namespace Nethermind.Synchronization.Test.FastBlocks;

[Parallelizable(ParallelScope.All)]
public class FastHeadersSyncTests
{
    [Test]
    public Task Will_fail_if_launched_without_fast_blocks_enabled()
    {
        BlockTree blockTree = Build.A.BlockTree().WithoutSettingHead.TestObject;

        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = new HeadersSyncFeed(
                blockTree: blockTree,
                syncPeerPool: Substitute.For<ISyncPeerPool>(),
                syncConfig: new TestSyncConfig(),
                syncReport: Substitute.For<ISyncReport>(),
                poSSwitcher: Substitute.For<IPoSSwitcher>(),
                logManager: LimboLogs.Instance,
                chainLevelInfoRepository: Substitute.For<IChainLevelInfoRepository>(),
                headerStore: Substitute.For<IHeaderStore>());
        });

        return Task.CompletedTask;
    }

    [Test]
    public void When_initialized_with_no_inserted_headers_progress_starts_at_zero()
    {
        // Regression test for issue #11447: Reset() with a null LowestInsertedBlockHeader used to fall
        // back to 0, producing a current value of (_pivotNumber + 1) — visible as "Old Headers
        // 24,998,904 / 24,998,903 (100.00 %)" right after a fresh FlatDB sync started.
        const ulong pivotNumber = 1000UL;
        BlockTree blockTree = Build.A.BlockTree().WithoutSettingHead.TestObject;
        blockTree.SyncPivot = (pivotNumber, TestItem.KeccakA);

        ISyncReport syncReport = new NullSyncReport();
        using HeadersSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: Substitute.For<ISyncPeerPool>(),
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = pivotNumber,
                PivotHash = TestItem.KeccakA.ToString(),
                PivotTotalDifficulty = "1000"
            },
            poSSwitcher: Substitute.For<IPoSSwitcher>(),
            syncReport: syncReport,
            logManager: LimboLogs.Instance,
            chainLevelInfoRepository: Substitute.For<IChainLevelInfoRepository>(),
            headerStore: Substitute.For<IHeaderStore>());

        feed.InitializeFeed();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(syncReport.FastBlocksHeaders.CurrentValue, Is.EqualTo(0));
            Assert.That(syncReport.FastBlocksHeaders.TargetValue, Is.EqualTo(pivotNumber));
        }
    }

    [Test]
    public async Task Can_prepare_3_requests_in_a_row()
    {
        BlockTree blockTree = Build.A.BlockTree().WithoutSettingHead.TestObject;
        blockTree.SyncPivot = (1000, TestItem.KeccakA);

        HeadersSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: Substitute.For<ISyncPeerPool>(),
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = Keccak.Zero.ToString(),
                PivotTotalDifficulty = "1000"
            },
            poSSwitcher: Substitute.For<IPoSSwitcher>(),
            syncReport: Substitute.For<ISyncReport>(),
            logManager: LimboLogs.Instance,
            chainLevelInfoRepository: Substitute.For<IChainLevelInfoRepository>(),
            headerStore: Substitute.For<IHeaderStore>());

        await feed.PrepareRequest();
        await feed.PrepareRequest();
        await feed.PrepareRequest();
    }

    [Test]
    public async Task Can_handle_forks_with_persisted_headers()
    {
        IBlockTree remoteBlockTree = CachedBlockTreeBuilder.OfLength(1000);
        IBlockTree forkedBlockTree = Build.A.BlockTree().WithStateRoot(Keccak.Compute("1245")).OfChainLength(1000).TestObject;
        BlockHeader pivotBlock = remoteBlockTree.FindHeader(999)!;

        BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree();
        IBlockTree blockTree = blockTreeBuilder.TestObject;
        for (ulong i = 500; i < 1000; i++)
        {
            BlockHeader header = forkedBlockTree.FindHeader(i)!;
            Assert.That(blockTree.Insert(header, forkedBlockTree.GetTotalDifficulty(header)), Is.EqualTo(AddBlockResult.Added));
        }
        blockTree.SyncPivot = (pivotBlock.Number, pivotBlock.Hash!);

        ISyncReport syncReport = new NullSyncReport();
        HeadersSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: Substitute.For<ISyncPeerPool>(),
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = pivotBlock.Number,
                PivotHash = pivotBlock.Hash!.ToString(),
                PivotTotalDifficulty = remoteBlockTree.GetTotalDifficulty(pivotBlock).ToString()!,
            },
            poSSwitcher: Substitute.For<IPoSSwitcher>(),
            syncReport: syncReport,
            logManager: LimboLogs.Instance,
            chainLevelInfoRepository: blockTreeBuilder.ChainLevelInfoRepository,
            headerStore: blockTreeBuilder.HeaderStore);

        feed.InitializeFeed();
        while (true)
        {
            HeadersSyncBatch? batch = await feed.PrepareRequest();
            if (batch is null) break;
            batch.Response = remoteBlockTree.FindHeaders(
                remoteBlockTree.FindHeader(batch.StartNumber, BlockTreeLookupOptions.None)!.Hash!, batch.RequestSize, 0,
                false)!;
            feed.HandleResponse(batch);
        }
    }

    [Test]
    public async Task When_next_header_hash_update_is_delayed_do_not_drop_peer()
    {
        BlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockTree blockTree = Build.A.BlockTree().WithoutSettingHead.TestObject;

        ISyncReport syncReport = new NullSyncReport();

        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        PeerInfo peerInfo = new(Substitute.For<ISyncPeer>());

        ManualResetEventSlim hangLatch = new(false);
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        blockTree.SyncPivot = (pivot.Number, pivot.Hash!);
        ResettableHeaderSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: syncPeerPool,
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = pivot.Hash!.Bytes.ToHexString(),
                PivotTotalDifficulty = remoteBlockTree.GetTotalDifficulty(pivot).ToString()!
            },
            syncReport: syncReport,
            logManager: LimboLogs.Instance,
            hangOnBlockNumberAfterInsert: 425,
            hangLatch: hangLatch
        );

        feed.InitializeFeed();

        void FulfillBatch(HeadersSyncBatch batch)
        {
            batch.Response = remoteBlockTree.FindHeaders(
                remoteBlockTree.FindHeader(batch.StartNumber, BlockTreeLookupOptions.None)!.Hash, batch.RequestSize, 0,
                false)!;
            batch.ResponseSourcePeer = peerInfo;
        }

        using HeadersSyncBatch batch1 = (await feed.PrepareRequest())!;
        using HeadersSyncBatch batch2 = (await feed.PrepareRequest())!;
        using HeadersSyncBatch batch3 = (await feed.PrepareRequest())!;
        using HeadersSyncBatch batch4 = (await feed.PrepareRequest())!;

        FulfillBatch(batch1);
        FulfillBatch(batch2);
        FulfillBatch(batch3);
        FulfillBatch(batch4);

        // Need to be triggered via `HandleDependencies` as there is a lock for `HandleResponse` that prevent this.
        feed.HandleResponse(batch1);
        feed.HandleResponse(batch3);
        feed.HandleResponse(batch2);
        Task _ = Task.Factory.StartNew(() => feed.PrepareRequest(), TaskCreationOptions.LongRunning);

        await Task.Delay(TimeSpan.FromMilliseconds(100));

        feed.HandleResponse(batch4);

        syncPeerPool.DidNotReceive().ReportBreachOfProtocol(peerInfo, Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    public async Task Can_prepare_several_request_and_ignore_request_from_previous_sequence()
    {
        BlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(501).TestObject;
        BlockTree blockTree = Build.A.BlockTree().WithoutSettingHead.TestObject;

        ISyncReport syncReport = new NullSyncReport();

        BlockHeader pivot = remoteBlockTree.FindHeader(500, BlockTreeLookupOptions.None)!;
        blockTree.SyncPivot = (pivot.Number, pivot.Hash!);
        using ResettableHeaderSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: Substitute.For<ISyncPeerPool>(),
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 500,
                PivotHash = pivot.Hash!.Bytes.ToHexString(),
                PivotTotalDifficulty = remoteBlockTree.GetTotalDifficulty(pivot)!.ToString()!
            },
            syncReport: syncReport,
            logManager: LimboLogs.Instance);

        feed.InitializeFeed();

        void FulfillBatch(HeadersSyncBatch batch) =>
            batch.Response = remoteBlockTree.FindHeaders(
                remoteBlockTree.FindHeader(batch.StartNumber, BlockTreeLookupOptions.None)!.Hash, batch.RequestSize, 0,
                false)!;

        using HeadersSyncBatch? r = await feed.PrepareRequest();
        using HeadersSyncBatch batch1 = (await feed.PrepareRequest())!;
        FulfillBatch(batch1);

        feed.Reset();

        await feed.PrepareRequest();
        using HeadersSyncBatch batch2 = (await feed.PrepareRequest())!;
        FulfillBatch(batch2);

        feed.HandleResponse(batch2);
        feed.HandleResponse(batch1);
    }

    [Test]
    public async Task Will_dispatch_when_only_partially_processed_dependency()
    {
        BlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(2001).TestObject;
        BlockTree blockTree = Build.A.BlockTree().WithoutSettingHead.TestObject;

        ISyncReport syncReport = new NullSyncReport();

        BlockHeader pivot = remoteBlockTree.FindHeader(2000, BlockTreeLookupOptions.None)!;
        blockTree.SyncPivot = (pivot.Number, pivot.Hash!);
        using HeadersSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: Substitute.For<ISyncPeerPool>(),
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = pivot.Number,
                PivotHash = pivot.Hash!.ToString(),
                PivotTotalDifficulty = remoteBlockTree.GetTotalDifficulty(pivot).ToString()!,
            },
            syncReport: syncReport,
            poSSwitcher: Substitute.For<IPoSSwitcher>(),
            logManager: LimboLogs.Instance,
            chainLevelInfoRepository: Substitute.For<IChainLevelInfoRepository>(),
            headerStore: Substitute.For<IHeaderStore>());

        feed.InitializeFeed();

        void FulfillBatch(HeadersSyncBatch batch) =>
            batch.Response = remoteBlockTree.FindHeaders(
                remoteBlockTree.FindHeader(batch.StartNumber, BlockTreeLookupOptions.None)!.Hash, batch.RequestSize, 0,
                false)!;

        // First batch need to be handled first before handle dependencies can do anything
        using HeadersSyncBatch batch1 = (await feed.PrepareRequest())!;
        FulfillBatch(batch1);
        feed.HandleResponse(batch1);

        using HeadersSyncBatch batch2 = (await feed.PrepareRequest())!;
        FulfillBatch(batch2);

        int maxHeaderBatchToProcess = 4;

        HeadersSyncBatch[] batches = Enumerable.Range(0, maxHeaderBatchToProcess + 1).Select(_ =>
        {
            HeadersSyncBatch batch = feed.PrepareRequest().Result!;
            FulfillBatch(batch);
            return batch;
        }).ToArray();

        // Disconnected chain so they all go to dependencies
        foreach (HeadersSyncBatch headersSyncBatch in batches)
        {
            feed.HandleResponse(headersSyncBatch);
        }

        // Batch2 would get processed
        feed.HandleResponse(batch2);

        // HandleDependantBatch would start from first batch in batches, stopped at second in batch (only process 2 batch)
        using HeadersSyncBatch newBatch = (await feed.PrepareRequest())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.LowestInsertedHeader!.Number, Is.EqualTo(batches[1].StartNumber));

            // New batch would be at end of batch 5 (batch 6).
            Assert.That(newBatch.EndNumber, Is.EqualTo(batches[^1].StartNumber - 1));
        }
        batches.DisposeItems();
    }

    [Test]
    public async Task Can_reset_and_not_hang_when_a_batch_is_processing()
    {
        BlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(501).TestObject;

        BlockTree blockTree = Build.A.BlockTree().WithoutSettingHead.TestObject;

        ISyncReport syncReport = new NullSyncReport();

        ManualResetEventSlim hangLatch = new(false);

        BlockHeader pivot = remoteBlockTree.FindHeader(500, BlockTreeLookupOptions.None)!;
        blockTree.SyncPivot = (pivot.Number, pivot.Hash!);
        ResettableHeaderSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: Substitute.For<ISyncPeerPool>(),
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 500,
                PivotHash = pivot.Hash!.Bytes.ToHexString(),
                PivotTotalDifficulty = remoteBlockTree.GetTotalDifficulty(pivot)!.ToString()!
            },
            syncReport: syncReport,
            logManager: LimboLogs.Instance,
            hangOnBlockNumber: 400,
            hangLatch: hangLatch
        );

        feed.InitializeFeed();

        void FulfillBatch(HeadersSyncBatch batch) =>
            batch.Response = remoteBlockTree.FindHeaders(
                remoteBlockTree.FindHeader(batch.StartNumber, BlockTreeLookupOptions.None)!.Hash, batch.RequestSize, 0,
                false)!;

        using HeadersSyncBatch batch1 = (await feed.PrepareRequest())!;
        FulfillBatch(batch1);

        // Initiate a process batch which should hang in the middle
        Task responseTask = Task.Factory.StartNew(() => feed.HandleResponse(batch1), TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Delay(TimeSpan.FromMilliseconds(50));

        // Initiate a reset at the same time. Without protection, the _nextHeaderHash would be updated here, but so do at `InsertHeader` via `HandleResponse`.
        Task resetTask = Task.Factory.StartNew(() => feed.Reset(), TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Delay(TimeSpan.FromMilliseconds(50));

        hangLatch.Set();
        await responseTask;
        await resetTask;

        // A new batch is creating, starting at hang block
        using HeadersSyncBatch batch2 = (await feed.PrepareRequest())!;

        FulfillBatch(batch2);
        feed.HandleResponse(batch2);

        // The whole new batch should get processed instead of skipping due to concurrently modified _nextHeaderHash.
        Assert.That(blockTree.LowestInsertedHeader!.Number, Is.EqualTo(batch2.StartNumber));
    }

    [Test]
    public async Task Can_keep_returning_nulls_after_all_batches_were_prepared()
    {
        BlockTree blockTree = Build.A.BlockTree().WithoutSettingHead.TestObject;
        blockTree.SyncPivot = (1000, Keccak.Zero);
        HeadersSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: Substitute.For<ISyncPeerPool>(),
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = Keccak.Zero.ToString(),
                PivotTotalDifficulty = "1000"
            },
            syncReport: Substitute.For<ISyncReport>(),
            poSSwitcher: Substitute.For<IPoSSwitcher>(),
            logManager: LimboLogs.Instance,
            chainLevelInfoRepository: Substitute.For<IChainLevelInfoRepository>(),
            headerStore: Substitute.For<IHeaderStore>());

        for (int i = 0; i < 10; i++)
        {
            await feed.PrepareRequest();
        }

        using HeadersSyncBatch? result = await feed.PrepareRequest();
        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task Does_not_prepare_batch_when_destination_moves_past_request_cursor()
    {
        const ulong pivotNumber = 1000UL;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        blockTree.SyncPivot.Returns((pivotNumber, TestItem.KeccakA));

        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        syncPeerPool.EstimateRequestLimit(RequestType.Headers, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Headers, default)
            .Returns(Task.FromResult<int?>(10));

        using DestinationHeaderSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: syncPeerPool,
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = pivotNumber,
                PivotHash = TestItem.KeccakA.ToString(),
                PivotTotalDifficulty = "1000"
            },
            syncReport: new NullSyncReport(),
            logManager: LimboLogs.Instance,
            destinationNumber: 995);

        feed.InitializeFeed();

        using HeadersSyncBatch? firstBatch = await feed.PrepareRequest();
        Assert.That(firstBatch, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstBatch!.StartNumber, Is.EqualTo(995));
            Assert.That(firstBatch.RequestSize, Is.EqualTo(6));
        }

        feed.DestinationNumber = 996;

        using HeadersSyncBatch? overrunBatch = await feed.PrepareRequest();
        Assert.That(overrunBatch, Is.Null);
    }

    [Test]
    public async Task Finishes_when_all_downloaded()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        blockTree.LowestInsertedHeader.Returns(Build.A.BlockHeader.WithNumber(1000).TestObject);
        blockTree.SyncPivot = (1000, Keccak.Zero);

        ISyncReport report = new NullSyncReport();
        HeadersSyncFeed feed = new(
            blockTree,
            Substitute.For<ISyncPeerPool>(),
            new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = Keccak.Zero.ToString(),
                PivotTotalDifficulty = "1000"
            },
            report,
            Substitute.For<IPoSSwitcher>(),
            LimboLogs.Instance,
            Substitute.For<IChainLevelInfoRepository>(),
            Substitute.For<IHeaderStore>());
        await feed.PrepareRequest();
        blockTree.LowestInsertedHeader.Returns(Build.A.BlockHeader.WithNumber(1).TestObject);
        using HeadersSyncBatch? result = await feed.PrepareRequest();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Null);
            Assert.That(feed.CurrentState, Is.EqualTo(SyncFeedState.Finished));
            Assert.That(report.FastBlocksHeaders.HasEnded, Is.True);
        }
    }

    [Test]
    public async Task Can_resume_downloading_from_parent_of_lowest_inserted_header()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        BlockHeader lowestInserted = Build.A.BlockHeader.WithNumber(500).TestObject;
        blockTree.LowestInsertedHeader.Returns(lowestInserted);
        blockTree.FindHeader(lowestInserted.Number, BlockTreeLookupOptions.RequireCanonical).Returns(lowestInserted);
        blockTree.GetTotalDifficulty(Arg.Is<BlockHeader>(h => h.Hash == lowestInserted.Hash)).Returns((UInt256?)10_000_000);
        blockTree.SyncPivot = (1000, Keccak.Zero);

        ISyncReport report = new NullSyncReport();

        HeadersSyncFeed feed = new(
            blockTree,
            Substitute.For<ISyncPeerPool>(),
            new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = Keccak.Zero.ToString(),
                PivotTotalDifficulty = "1000"
            },
            report,
            Substitute.For<IPoSSwitcher>(),
            LimboLogs.Instance,
            Substitute.For<IChainLevelInfoRepository>(),
            Substitute.For<IHeaderStore>());
        feed.InitializeFeed();
        using HeadersSyncBatch? result = await feed.PrepareRequest();

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.EndNumber, Is.EqualTo(499));
    }

    //Missing headers in the start is not allowed
    [TestCase(0, 1, 1, true, false)]
    [TestCase(0, 1, 1, false, true)]
    //Missing headers in the start is not allowed
    [TestCase(0, 2, 1, true, false)]
    [TestCase(0, 2, 1, false, true)]
    //Missing headers in the start is not allowed
    [TestCase(0, 2, 191, true, false)]
    [TestCase(0, 2, 191, false, true)]
    //Gaps are not allowed
    [TestCase(1, 1, 1, true, false)]
    [TestCase(1, 1, 1, true, true)]
    [TestCase(187, 5, 1, false, false)]
    [TestCase(187, 5, 1, false, true)]
    [TestCase(191, 1, 1, false, false)]
    [TestCase(191, 1, 1, false, true)]
    [TestCase(190, 1, 1, true, false)]
    [TestCase(190, 1, 1, true, true)]
    [TestCase(80, 1, 1, true, false)]
    [TestCase(80, 1, 1, true, true)]
    // All empty response
    [TestCase(0, 192, 1, false, false)]
    // All null response
    [TestCase(0, 192, 1, false, true)]
    public async Task Can_insert_all_good_headers_from_dependent_batch_with_missing_or_null_headers(int nullIndex, int count, int increment, bool shouldReport, bool useNulls)
    {
        using DependentBatchScenario scenario = new();
        IBlockTree peerChain = scenario.PeerChain;
        TestableHeadersSyncFeed feed = scenario.Feed;
        HeadersSyncBatch firstBatch = scenario.FirstBatch;
        HeadersSyncBatch dependentBatch = scenario.DependentBatch;
        const ulong lowestInserted = 999UL;

        void FillBatch(HeadersSyncBatch batch, ulong start, bool applyNulls)
        {
            int c = count;
            List<BlockHeader?> list = [with(batch.RequestSize)];
            ulong current = start;
            for (int j = 0; j < batch.RequestSize; j++, current++)
            {
                list.Add(peerChain.FindBlock(current, BlockTreeLookupOptions.None)!.Header);
            }
            if (applyNulls)
                for (int i = nullIndex; 0 < c; i += increment)
                {
                    list[i] = null;
                    c--;
                }
            if (!useNulls)
                list = list.Where(h => h is not null).ToList();
            batch.Response = list.ToPooledList();
        }

        FillBatch(firstBatch, lowestInserted - (ulong)firstBatch.RequestSize, false);
        FillBatch(dependentBatch, lowestInserted - (ulong)(dependentBatch.RequestSize * 2), true);
        ulong targetHeaderInDependentBatch = dependentBatch.StartNumber;

        feed.HandleResponse(dependentBatch);
        feed.HandleResponse(firstBatch);

        using HeadersSyncBatch? thirdBatch = await feed.PrepareRequest();
        FillBatch(thirdBatch!, thirdBatch!.StartNumber, false);
        feed.HandleResponse(thirdBatch);
        using HeadersSyncBatch? fourthBatch = await feed.PrepareRequest();
        FillBatch(fourthBatch!, fourthBatch!.StartNumber, false);
        feed.HandleResponse(fourthBatch);
        using HeadersSyncBatch? fifthBatch = await feed.PrepareRequest();

        Assert.That(scenario.LowestInserted, Is.LessThanOrEqualTo(targetHeaderInDependentBatch));
        scenario.SyncPeerPool.Received(shouldReport ? 1 : 0).ReportBreachOfProtocol(Arg.Any<PeerInfo>(), Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    /// <summary>
    /// Sets up a feed and takes two batches from it. <c>DependentBatch</c> covers the range below
    /// <c>FirstBatch</c>, so its headers cannot link to the chain until <c>FirstBatch</c> is
    /// answered. A response to it goes to `_dependencies` instead of being inserted.
    /// </summary>
    private sealed class DependentBatchScenario : IDisposable
    {
        public IBlockTree PeerChain { get; } = CachedBlockTreeBuilder.OfLength(1000);
        public ISyncPeerPool SyncPeerPool { get; } = Substitute.For<ISyncPeerPool>();
        public TestableHeadersSyncFeed Feed { get; }
        public HeadersSyncBatch FirstBatch { get; }
        public HeadersSyncBatch DependentBatch { get; }
        public ulong? LowestInserted => _localBlockTree.LowestInsertedHeader?.Number;

        private readonly IBlockTree _localBlockTree;

        public DependentBatchScenario(int requestSize = 0, int pivotNumber = 998)
        {
            if (requestSize > 0)
            {
                SyncPeerPool.EstimateRequestLimit(
                        Arg.Any<RequestType>(), Arg.Any<IPeerAllocationStrategy>(),
                        Arg.Any<AllocationContexts>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<int?>(requestSize));
            }

            BlockHeader pivotHeader = PeerChain.FindHeader((ulong)pivotNumber)!;
            TestSyncConfig syncConfig = new() { FastSync = true, PivotNumber = pivotHeader.Number, PivotHash = pivotHeader.Hash!.ToString(), PivotTotalDifficulty = PeerChain.GetTotalDifficulty(pivotHeader).ToString()! };

            _localBlockTree = Build.A.BlockTree(PeerChain.FindBlock(0, BlockTreeLookupOptions.None)!, null).WithSyncConfig(syncConfig).TestObject;
            _localBlockTree.SyncPivot = (pivotHeader.Number, pivotHeader.Hash);
            Block pivotChild = PeerChain.FindBlock((ulong)pivotNumber + 1, BlockTreeLookupOptions.None)!;
            _localBlockTree.Insert(pivotChild.Header, PeerChain.GetTotalDifficulty(pivotChild.Header));
            _localBlockTree.Insert(pivotChild);

            Feed = new TestableHeadersSyncFeed(_localBlockTree, SyncPeerPool, syncConfig, new NullSyncReport(), LimboLogs.Instance);
            Feed.InitializeFeed();

            FirstBatch = Feed.PrepareRequest().GetAwaiter().GetResult()!;
            DependentBatch = Feed.PrepareRequest().GetAwaiter().GetResult()!;
            DependentBatch.ResponseSourcePeer = new PeerInfo(Substitute.For<ISyncPeer>());
        }

        public void Dispose()
        {
            DependentBatch.Dispose();
            FirstBatch.Dispose();
            Feed.Dispose();
        }
    }

    // A batch is sliced for `_dependencies` before its header numbers are checked, so the numbers must not
    // decide the slice. Each case lists header numbers as offsets from the batch start. The last
    // is always correct for its position, which is what gets the batch to the dependency path.
    [TestCase("-1,1,2", TestName = "Number below the batch start")]
    [TestCase("3,1,2", TestName = "Number past the end of the response")]
    [TestCase("0,2,2", TestName = "Short response with a number gap")]
    [TestCase("0,0,2", TestName = "Duplicated number")]
    [TestCase("0,1,2,2,4", TestName = "Duplicate followed by a number gap")]
    [TestCase("x,1,1,3", TestName = "Duplicate behind a missing header")]
    [TestCase("x,x,x", TestName = "No headers at all")]
    [TestCase("0,x,2,x", TestName = "Trailing null after a missing header")]
    public async Task Will_never_lose_batch_on_bad_header_numbers(string offsets)
    {
        using DependentBatchScenario scenario = new();
        TestableHeadersSyncFeed feed = scenario.Feed;
        HeadersSyncBatch dependentBatch = scenario.DependentBatch;

        string[] tokens = offsets.Split(',');
        ArrayPoolList<BlockHeader?> response = [with(tokens.Length)];
        foreach (string token in tokens)
        {
            response.Add(token == "x"
                ? null
                : Build.A.BlockHeader.WithNumber((ulong)((long)dependentBatch.StartNumber + long.Parse(token))).TestObject);
        }
        dependentBatch.Response = response;

        ulong startNumber = dependentBatch.StartNumber;
        ulong endNumber = dependentBatch.EndNumber;
        Assert.DoesNotThrow(() => feed.HandleResponse(dependentBatch));

        // Whatever did not become a dependency must come back: a filler for the leftover range, or
        // the batch itself when none of it was held. InsertHeaders asserts the two add up to the whole.
        using HeadersSyncBatch? retry = await feed.PrepareRequest();
        Assert.That(retry, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retry!.StartNumber, Is.GreaterThanOrEqualTo(startNumber));
            Assert.That(retry.EndNumber, Is.LessThanOrEqualTo(endNumber));
        }
    }

    // The highest header is correct for its position, so the batch is parked; every header below it
    // repeats that number. On drain it no longer links, so the peer is reported and the range re-requested.
    [Test]
    public async Task Reports_peer_and_retries_after_dependency_drains()
    {
        using DependentBatchScenario scenario = new();
        TestableHeadersSyncFeed feed = scenario.Feed;
        HeadersSyncBatch firstBatch = scenario.FirstBatch;
        HeadersSyncBatch dependentBatch = scenario.DependentBatch;

        // Every header claims EndNumber. The highest is then correct for its position, no upward
        // jump trips the old gap check, and the first pushes the upper bound past the response.
        ArrayPoolList<BlockHeader?> response = [with(dependentBatch.RequestSize)];
        for (int i = 0; i < dependentBatch.RequestSize; i++)
        {
            ulong number = i == 0 ? dependentBatch.EndNumber + 1 : dependentBatch.EndNumber;
            response.Add(Build.A.BlockHeader.WithNumber(number).TestObject);
        }
        dependentBatch.Response = response;

        Assert.DoesNotThrow(() => feed.HandleResponse(dependentBatch));

        // Connecting the batch above lets the dependency be processed, where the numbers get checked.
        RespondWithChainHeaders(scenario, firstBatch!);

        using HeadersSyncBatch? retry = await feed.PrepareRequest();

        scenario.SyncPeerPool.Received().ReportBreachOfProtocol(
            dependentBatch.ResponseSourcePeer!, DisconnectReason.HeaderBatchOnDifferentBranch, Arg.Any<string>());
        Assert.That(retry, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retry!.StartNumber, Is.EqualTo(dependentBatch.StartNumber));
            Assert.That(retry.RequestSize, Is.EqualTo(dependentBatch.RequestSize));
        }
    }

    // The drain path removes a batch from `_dependencies` and disposes it, so a failed insert
    // there would orphan the range. It must recover without faulting PrepareRequest.
    [Test]
    public async Task Will_never_lose_batch_when_insert_throws_while_handling_dependency()
    {
        using DependentBatchScenario scenario = new();
        TestableHeadersSyncFeed feed = scenario.Feed;
        HeadersSyncBatch dependentBatch = scenario.DependentBatch;

        ArrayPoolList<BlockHeader?> response = [with(dependentBatch.RequestSize)];
        for (int i = 0; i < dependentBatch.RequestSize; i++)
        {
            response.Add(Build.A.BlockHeader.WithNumber(dependentBatch.StartNumber + (ulong)i).TestObject);
        }
        dependentBatch.Response = response;
        feed.HandleResponse(dependentBatch);

        // Connecting the batch above lets the dependency be processed on the next PrepareRequest.
        RespondWithChainHeaders(scenario, scenario.FirstBatch);

        // A fault here would end the dispatch loop and finish the feed, so the drain recovers the
        // range and returns rather than propagating. PrepareRequest hands the range straight back.
        feed.ThrowOnInsert = new InvalidOperationException("insert failed");
        using HeadersSyncBatch? retry = await feed.PrepareRequest();
        Assert.That(retry, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retry!.StartNumber, Is.EqualTo(dependentBatch.StartNumber));
            Assert.That(retry.RequestSize, Is.EqualTo(dependentBatch.RequestSize));
        }
    }

    // Cancellation is not a failed insert: it ends the dispatch loop and must propagate untouched,
    // while the removed dependency still needs a fresh range queued for a later direct caller.
    [Test]
    public async Task Propagates_cancellation_from_a_dependency_drain()
    {
        using DependentBatchScenario scenario = new();
        TestableHeadersSyncFeed feed = scenario.Feed;
        HeadersSyncBatch dependentBatch = scenario.DependentBatch;

        ArrayPoolList<BlockHeader?> response = [with(dependentBatch.RequestSize)];
        for (int i = 0; i < dependentBatch.RequestSize; i++)
        {
            response.Add(Build.A.BlockHeader.WithNumber(dependentBatch.StartNumber + (ulong)i).TestObject);
        }
        dependentBatch.Response = response;
        feed.HandleResponse(dependentBatch);

        RespondWithChainHeaders(scenario, scenario.FirstBatch);

        feed.ThrowOnInsert = new OperationCanceledException();
        await Assert.ThrowsAsync<OperationCanceledException>(() => feed.PrepareRequest());
        Assert.That(feed.Pending, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(feed.Pending.Single().StartNumber, Is.EqualTo(dependentBatch.StartNumber));
            Assert.That(feed.Pending.Single().RequestSize, Is.EqualTo(dependentBatch.RequestSize));
            Assert.That(feed.Pending.Single().EndNumber, Is.EqualTo(dependentBatch.EndNumber));
        }
        feed.ThrowOnInsert = null;
        using HeadersSyncBatch? retry = await feed.PrepareRequest();
        Assert.That(retry, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retry!.StartNumber, Is.EqualTo(dependentBatch.StartNumber));
            Assert.That(retry.RequestSize, Is.EqualTo(dependentBatch.RequestSize));
            Assert.That(retry.EndNumber, Is.EqualTo(dependentBatch.EndNumber));
        }
    }

    // A dependency is keyed by its highest header's number, so its EndNumber must equal that
    // number. Trailing nulls used to push EndNumber above the key, and the `lowest - 1` lookup in
    // HandleDependentBatches could then never find it.
    [Test]
    public async Task Dependent_batch_is_keyed_by_its_end_number()
    {
        using DependentBatchScenario scenario = new();
        TestableHeadersSyncFeed feed = scenario.Feed;
        HeadersSyncBatch dependentBatch = scenario.DependentBatch;

        // Interior gap plus a trailing null: [h(start), null, h(start+2), null].
        ArrayPoolList<BlockHeader?> response = new(4)
        {
            Build.A.BlockHeader.WithNumber(dependentBatch.StartNumber).TestObject,
            null,
            Build.A.BlockHeader.WithNumber(dependentBatch.StartNumber + 2).TestObject,
            null
        };
        dependentBatch.Response = response;
        feed.HandleResponse(dependentBatch);

        // Answer everything else correctly; sync must descend past the hole rather than stall on it.
        RespondWithChainHeaders(scenario, scenario.FirstBatch);
        for (int i = 0; i < 40; i++)
        {
            using HeadersSyncBatch? next = await feed.PrepareRequest();
            if (next is null) break;

            RespondWithChainHeaders(scenario, next);
        }

        Assert.That(scenario.LowestInserted, Is.Not.Null);
        Assert.That(scenario.LowestInserted!.Value, Is.LessThanOrEqualTo(dependentBatch.StartNumber));
    }

    private static IDictionary<ulong, HeadersSyncBatch> Dependencies(HeadersSyncFeed feed) =>
        (IDictionary<ulong, HeadersSyncBatch>)typeof(HeadersSyncFeed)
            .GetField("_dependencies", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(feed)!;

    private static void RespondWithChainHeaders(DependentBatchScenario scenario, HeadersSyncBatch batch)
    {
        ArrayPoolList<BlockHeader?> headers = [with(batch.RequestSize)];
        for (ulong number = batch.StartNumber; number <= batch.EndNumber; number++)
        {
            headers.Add(scenario.PeerChain.FindBlock(number, BlockTreeLookupOptions.None)?.Header);
        }
        batch.Response = headers;
        scenario.Feed.HandleResponse(batch);
    }

    // A dependency is only ever looked up as `lowest - 1`, and the lowest inserted header never
    // rises, so an entry at or above it would sit there forever. Headers from the lowest inserted
    // upwards are already stored, so only the part of the batch below it may be re-requested —
    // re-requesting the whole batch would reject and re-queue it forever.
    [TestCase(100, 100, TestName = "Part of the batch is still needed")]
    [TestCase(0, 0, TestName = "All of the batch is already stored")]
    public async Task Does_not_add_dependency_above_lowest_inserted(int storedFromOffset, int expectedFillerSize)
    {
        using DependentBatchScenario scenario = new();
        HeadersSyncBatch dependentBatch = scenario.DependentBatch;

        ArrayPoolList<BlockHeader?> response = [with(dependentBatch.RequestSize)];
        for (int i = 0; i < dependentBatch.RequestSize; i++)
        {
            response.Add(Build.A.BlockHeader.WithNumber(dependentBatch.StartNumber + (ulong)i).TestObject);
        }
        dependentBatch.Response = response;

        scenario.Feed.PinnedLowestInserted = Build.A.BlockHeader
            .WithNumber(dependentBatch.StartNumber + (ulong)storedFromOffset).TestObject;

        // Accounted for, so the batch is not re-queued whole.
#pragma warning disable NUnit2045 // Keep the state-changing response or range admission separate from dependent state checks.
        Assert.That(scenario.Feed.HandleResponse(dependentBatch), Is.EqualTo(SyncResponseHandlingResult.OK));
#pragma warning restore NUnit2045
        Assert.That(Dependencies(scenario.Feed).Count, Is.Zero, "batch must not reach _dependencies");

        using HeadersSyncBatch? next = await scenario.Feed.PrepareRequest();
        Assert.That(next, Is.Not.Null);
        if (expectedFillerSize > 0)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(next!.StartNumber, Is.EqualTo(dependentBatch.StartNumber));
                Assert.That(next.RequestSize, Is.EqualTo(expectedFillerSize));
            }
        }
        else
        {
            // Nothing of this range is outstanding, so sync must have moved below it.
            Assert.That(next!.EndNumber, Is.LessThan(dependentBatch.StartNumber));
        }
    }

    // A range can overlap a dependency once `RequeueAsNewBatch` re-queues it whole, so a response's
    // highest header can collide with an existing key. That exit used to queue the batch that the
    // `added <= 0` path queues anyway, and one instance in `_pending` twice is dispatched twice.
    [Test]
    public void Does_not_queue_a_batch_twice_when_a_dependency_already_exists()
    {
        using DependentBatchScenario scenario = new();
        HeadersSyncBatch dependentBatch = scenario.DependentBatch;

        ArrayPoolList<BlockHeader?> response = [with(dependentBatch.RequestSize)];
        for (int i = 0; i < dependentBatch.RequestSize; i++)
        {
            response.Add(Build.A.BlockHeader.WithNumber(dependentBatch.StartNumber + (ulong)i).TestObject);
        }
        dependentBatch.Response = response;

        // Disposed with the feed.
        Dependencies(scenario.Feed)[dependentBatch.EndNumber] =
            new HeadersSyncBatch { StartNumber = dependentBatch.StartNumber, RequestSize = dependentBatch.RequestSize };

        scenario.Feed.HandleResponse(dependentBatch);

        scenario.SyncPeerPool.Received().ReportBreachOfProtocol(
            dependentBatch.ResponseSourcePeer!, DisconnectReason.MultipleHeaderDependencies, Arg.Any<string>());
        Assert.That(scenario.Feed.Pending, Has.Exactly(1).Items);
        HeadersSyncBatch queued = scenario.Feed.Pending.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.StartNumber, Is.EqualTo(dependentBatch.StartNumber));
            Assert.That(queued.RequestSize, Is.EqualTo(dependentBatch.RequestSize));
            Assert.That(queued.Response, Is.Null, "queued through the added <= 0 path, which drops the response");
        }
    }

    // Hand-picked shapes miss combinations: the trailing-null-after-a-gap bug needed two conditions
    // at once. Enumerate every null pattern instead and assert the invariants rather than outcomes.
    [Test]
    public async Task Every_response_shape_becomes_a_dependency_or_is_requeued([Values(1, 2, 3, 4)] int requestSize)
    {
        for (int mask = 0; mask < 1 << requestSize; mask++)
        {
            using DependentBatchScenario scenario = new(requestSize);
            HeadersSyncBatch dependentBatch = scenario.DependentBatch;
            Assert.That(dependentBatch.RequestSize, Is.EqualTo(requestSize), "stubbed request size did not take");

            ArrayPoolList<BlockHeader?> response = [with(requestSize)];
            for (int i = 0; i < requestSize; i++)
            {
                response.Add((mask & (1 << i)) != 0
                    ? null
                    : Build.A.BlockHeader.WithNumber(dependentBatch.StartNumber + (ulong)i).TestObject);
            }
            dependentBatch.Response = response;

            ulong startNumber = dependentBatch.StartNumber;
            ulong endNumber = dependentBatch.EndNumber;

            Assert.DoesNotThrow(() => scenario.Feed.HandleResponse(dependentBatch), $"mask {mask}");

            // Whatever is held must be findable: it is looked up by `lowest - 1`, so the key has to
            // be that entry's own EndNumber.
            foreach ((ulong key, HeadersSyncBatch dependency) in Dependencies(scenario.Feed))
            {
                Assert.That(key, Is.EqualTo(dependency.EndNumber), $"mask {mask} - dependency is unreachable");
            }

            // And the range must not vanish: either it is held, or it comes back to download.
            bool becameDependency = Dependencies(scenario.Feed).Count > 0;
            using HeadersSyncBatch? next = await scenario.Feed.PrepareRequest();
            bool requeued = next is not null && next.StartNumber >= startNumber && next.EndNumber <= endNumber;
            Assert.That(becameDependency || requeued, Is.True, $"mask {mask} - range neither held nor requeued");
        }
    }

    // batch.StartNumber == 0 is the one case where addedLast's sentinel (StartNumber - 1, clamped to
    // 0) collides with a real header number. Only reachable at the very bottom of a headers sync.
    [Test]
    public async Task Handles_a_dependent_batch_that_starts_at_genesis()
    {
        using DependentBatchScenario scenario = new(requestSize: 4, pivotNumber: 7);
        HeadersSyncBatch dependentBatch = scenario.DependentBatch;
        Assert.That(dependentBatch.StartNumber, Is.Zero, "batch should reach genesis");

        ArrayPoolList<BlockHeader?> response = [with(dependentBatch.RequestSize)];
        for (int i = 0; i < dependentBatch.RequestSize; i++)
        {
            response.Add(Build.A.BlockHeader.WithNumber(dependentBatch.StartNumber + (ulong)i).TestObject);
        }
        dependentBatch.Response = response;

        Assert.DoesNotThrow(() => scenario.Feed.HandleResponse(dependentBatch));
        foreach ((ulong key, HeadersSyncBatch dependency) in Dependencies(scenario.Feed))
        {
            Assert.That(key, Is.EqualTo(dependency.EndNumber));
        }
    }

    [Test]
    public async Task Does_not_download_persisted_header()
    {
        IBlockTree peerChain = CachedBlockTreeBuilder.OfLength(1000);
        BlockHeader pivotHeader = peerChain.FindHeader(999)!;
        TestSyncConfig syncConfig = new() { FastSync = true, PivotNumber = pivotHeader.Number, PivotHash = pivotHeader.Hash!.ToString(), PivotTotalDifficulty = peerChain.GetTotalDifficulty(pivotHeader).ToString()! };

        BlockTreeBuilder localBlockTreeBuilder = Build.A.BlockTree(peerChain.FindBlock(0, BlockTreeLookupOptions.None)!, null).WithSyncConfig(syncConfig);
        IBlockTree localBlockTree = localBlockTreeBuilder.TestObject;
        localBlockTree.SyncPivot = (pivotHeader.Number, pivotHeader.Hash);

        // Insert some chain
        for (ulong i = 0; i < 600; i++)
        {
            Assert.That(localBlockTree.SuggestHeader(peerChain.FindHeader(i)!), Is.EqualTo(AddBlockResult.Added));
        }

        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        ISyncReport report = new NullSyncReport();
        using HeadersSyncFeed feed = new(localBlockTree, syncPeerPool, syncConfig, report, Substitute.For<IPoSSwitcher>(), LimboLogs.Instance,
            localBlockTreeBuilder.ChainLevelInfoRepository, localBlockTreeBuilder.HeaderStore);
        feed.InitializeFeed();

        void FillBatch(HeadersSyncBatch batch)
        {
            List<BlockHeader?> list = [with(batch.RequestSize)];
            ulong current = batch.StartNumber;
            for (int j = 0; j < batch.RequestSize; j++, current++)
            {
                list.Add(peerChain.FindBlock(current, BlockTreeLookupOptions.None)!.Header);
            }
            batch.Response = list.ToPooledList();
        }

        using HeadersSyncBatch batch1 = (await feed.PrepareRequest())!;
        Assert.That(batch1.StartNumber, Is.EqualTo(808));

        using HeadersSyncBatch batch2 = (await feed.PrepareRequest())!;
        Assert.That(batch2.StartNumber, Is.EqualTo(616));

        using HeadersSyncBatch batch3 = (await feed.PrepareRequest())!;
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(batch3.StartNumber, Is.EqualTo(424));
#pragma warning restore NUnit2045

        Assert.That((await feed.PrepareRequest()), Is.EqualTo(null));

        FillBatch(batch1);
        FillBatch(batch2);
        FillBatch(batch3);

        feed.HandleResponse(batch1);
        feed.HandleResponse(batch2);
        feed.HandleResponse(batch3);

        // The dependency batch is processed during prepare request.
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await feed.PrepareRequest()), Is.EqualTo(null));
#pragma warning restore NUnit2045

        Assert.That(localBlockTree.LowestInsertedHeader?.Number, Is.EqualTo(0));
    }

    [Test]
    public async Task Limits_persisted_headers_dependency()
    {
        IBlockTree peerChain = CachedBlockTreeBuilder.OfLength(1000);
        BlockHeader pivotHeader = peerChain.FindHeader(700)!;
        TestSyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = pivotHeader.Number,
            PivotHash = pivotHeader.Hash!.ToString(),
            PivotTotalDifficulty = peerChain.GetTotalDifficulty(pivotHeader).ToString()!,
            FastHeadersMemoryBudget = 100UL.KB,
        };

        BlockTreeBuilder localBlockTreeBuilder = Build.A.BlockTree(peerChain.FindBlock(0, BlockTreeLookupOptions.None)!, null).WithSyncConfig(syncConfig);
        IBlockTree localBlockTree = localBlockTreeBuilder.TestObject;
        localBlockTree.SyncPivot = (pivotHeader.Number, pivotHeader.Hash);

        // Insert some chain
        for (ulong i = 300; i < 600; i++)
        {
            BlockHeader header = peerChain.FindHeader(i)!;
            Assert.That(localBlockTree.Insert(header, peerChain.GetTotalDifficulty(header)), Is.EqualTo(AddBlockResult.Added));
        }

        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        ISyncReport report = new NullSyncReport();
        using HeadersSyncFeed feed = new(localBlockTree, syncPeerPool, syncConfig, report, Substitute.For<IPoSSwitcher>(), LimboLogs.Instance,
            localBlockTreeBuilder.ChainLevelInfoRepository, localBlockTreeBuilder.HeaderStore);
        feed.InitializeFeed();

        Assert.That((await feed.PrepareRequest()), Is.Not.EqualTo(null));
        Assert.That((await feed.PrepareRequest()), Is.EqualTo(null));
    }

    [Test]
    public async Task Can_use_persisted_header_without_total_difficulty()
    {
        IBlockTree peerChain = CachedBlockTreeBuilder.OfLength(1000);
        BlockHeader pivotHeader = peerChain.FindHeader(700)!;
        TestSyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = pivotHeader.Number,
            PivotHash = pivotHeader.Hash!.ToString(),
            PivotTotalDifficulty = peerChain.GetTotalDifficulty(pivotHeader).ToString()!
        };

        IChainLevelInfoRepository levelInfoRepository = new ChainLevelInfoRepository(new TestMemDb());
        BlockTreeBuilder localBlockTreeBuilder = Build.A.BlockTree(peerChain.FindBlock(0, BlockTreeLookupOptions.None)!, null)
            .WithChainLevelInfoRepository(levelInfoRepository)
            .WithSyncConfig(syncConfig);
        IBlockTree localBlockTree = localBlockTreeBuilder.TestObject;
        localBlockTree.SyncPivot = (pivotHeader.Number, pivotHeader.Hash);

        // pivot.Number (700) >> MaxHeaderFetch, so firstCheckedHeader > 0 and the loop cannot underflow.
        ulong firstCheckedHeader = pivotHeader.Number - (ulong)GethSyncLimits.MaxHeaderFetch;
        for (ulong i = firstCheckedHeader - 1; i <= firstCheckedHeader; i++)
        {
            BlockHeader header = peerChain.FindHeader(i)!;
            Assert.That(localBlockTree.Insert(header, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded), Is.EqualTo(AddBlockResult.Added));
        }
        levelInfoRepository.Delete(firstCheckedHeader - 1);

        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        ISyncReport report = NullSyncReport.Instance;
        using HeadersSyncFeed feed = new(localBlockTree, syncPeerPool, syncConfig, report, Substitute.For<IPoSSwitcher>(), LimboLogs.Instance,
            levelInfoRepository, localBlockTreeBuilder.HeaderStore);
        feed.InitializeFeed();

        Assert.That((await feed.PrepareRequest()), Is.Not.EqualTo(null));
        Assert.That((await feed.PrepareRequest()), Is.Not.EqualTo(null));
        Assert.That((await feed.PrepareRequest()), Is.Not.EqualTo(null));
    }

    [Test]
    public async Task Can_initialize_feed_after_restart_when_pivot_chain_level_is_missing()
    {
        IBlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = new() { FastSync = true };

        Func<BlockTreeBuilder> createBuilderOverSharedDbs = SharedDbsBlockTreeBuilderFactory(syncConfig);
        BlockTreeBuilder builderBeforeRestart = createBuilderOverSharedDbs();
        BlockTree treeBeforeRestart = builderBeforeRestart.TestObject;
        Assert.That(treeBeforeRestart.Insert(pivot, remoteBlockTree.GetTotalDifficulty(pivot)), Is.EqualTo(AddBlockResult.Added));
        treeBeforeRestart.SyncPivot = (pivot.Number, pivot.Hash!); // Persisted to the metadata db
        builderBeforeRestart.ChainLevelInfoRepository.Delete(pivot.Number); // The chain level write that was lost

        BlockTreeBuilder builderAfterRestart = createBuilderOverSharedDbs();
        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        poSSwitcher.FinalTotalDifficulty.Returns(remoteBlockTree.GetTotalDifficulty(pivot));
        using HeadersSyncFeed feed = CreateFeed(builderAfterRestart, syncConfig, poSSwitcher);

        feed.InitializeFeed();

        using HeadersSyncBatch? batch = await feed.PrepareRequest();
        Assert.That(batch, Is.Not.Null);
        Assert.That(batch!.EndNumber, Is.EqualTo(pivot.Number));
    }

    [Test]
    public async Task Resets_header_sync_after_restart_when_lowest_inserted_header_chain_level_is_missing()
    {
        IBlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        BlockHeader lowestInserted = remoteBlockTree.FindHeader(900, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = pivot.Number,
            PivotHash = pivot.Hash!.ToString(),
            PivotTotalDifficulty = remoteBlockTree.GetTotalDifficulty(pivot).ToString()!,
        };

        Func<BlockTreeBuilder> createBuilderOverSharedDbs = SharedDbsBlockTreeBuilderFactory(syncConfig);
        BlockTreeBuilder builderBeforeRestart = createBuilderOverSharedDbs();
        BlockTree treeBeforeRestart = builderBeforeRestart.TestObject;
        Assert.That(treeBeforeRestart.Insert(lowestInserted, remoteBlockTree.GetTotalDifficulty(lowestInserted)), Is.EqualTo(AddBlockResult.Added));
        treeBeforeRestart.LowestInsertedHeader = lowestInserted; // Persisted to the metadata db
        builderBeforeRestart.ChainLevelInfoRepository.Delete(lowestInserted.Number); // The chain level write that was lost

        BlockTreeBuilder builderAfterRestart = createBuilderOverSharedDbs();
        BlockTree treeAfterRestart = builderAfterRestart.TestObject;
        Assert.That(treeAfterRestart.LowestInsertedHeader?.Number, Is.EqualTo(lowestInserted.Number),
            "the level-less lowest inserted header must be loaded back on restart for the test to be meaningful");
        using HeadersSyncFeed feed = CreateFeed(builderAfterRestart, syncConfig, Substitute.For<IPoSSwitcher>());

        feed.InitializeFeed();

        Assert.That(treeAfterRestart.LowestInsertedHeader, Is.Null);
        using HeadersSyncBatch? batch = await feed.PrepareRequest();
        Assert.That(batch, Is.Not.Null);
        Assert.That(batch!.EndNumber, Is.EqualTo(pivot.Number));
    }

    [Test]
    public async Task Resumes_after_restart_from_a_lowest_inserted_header_with_zero_total_difficulty_on_a_chain_where_it_is_always_zero()
    {
        CustomSpecProvider specProvider = new(((ForkActivation)0, London.Instance)) { TerminalTotalDifficulty = UInt256.Zero };
        Block genesis = Build.A.Block.WithNumber(0).WithDifficulty(0).TestObject;
        BlockHeader lowestInserted = Build.A.BlockHeader.WithNumber(900).WithDifficulty(0).TestObject;
        TestSyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = 1000,
            PivotHash = Keccak.Zero.ToString(),
            PivotTotalDifficulty = "0",
        };
        Func<BlockTreeBuilder> createBuilderOverSharedDbs = SharedDbsBlockTreeBuilderFactory(syncConfig, specProvider);

        BlockTree treeBeforeRestart = createBuilderOverSharedDbs().TestObject;
        treeBeforeRestart.SuggestBlock(genesis);
        treeBeforeRestart.TryUpdateMainChain(genesis.Header, true, preloadedBlocks: [genesis]);
        treeBeforeRestart.Insert(lowestInserted, UInt256.Zero);
        treeBeforeRestart.LowestInsertedHeader = lowestInserted;

        BlockTreeBuilder builderAfterRestart = createBuilderOverSharedDbs();
        using HeadersSyncFeed feed = CreateFeed(builderAfterRestart, syncConfig, Substitute.For<IPoSSwitcher>());
        feed.InitializeFeed();
        using HeadersSyncBatch? batch = await feed.PrepareRequest();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(builderAfterRestart.TestObject.LowestInsertedHeader?.Number, Is.EqualTo(lowestInserted.Number));
            Assert.That(batch?.EndNumber, Is.EqualTo(lowestInserted.Number - 1));
        }
    }

    public enum Reinitialization
    {
        None,
        InitializeFeed,
        SyncModeSwitch,
        Restart
    }

    [Test]
    public async Task Resumes_below_the_pivot_when_only_the_pivot_is_inserted([Values] Reinitialization reinitialization)
    {
        IBlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = CreatePivotSyncConfig(remoteBlockTree, pivot);
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        // The first request covers only the pivot, so the pivot is the only header inserted before the feed is initialized again.
        syncPeerPool.EstimateRequestLimit(RequestType.Headers, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Headers, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<int?>(1), Task.FromResult<int?>(null));
        PeerInfo peer = new(Substitute.For<ISyncPeer>());

        Func<BlockTreeBuilder> createBuilderOverSharedDbs = SharedDbsBlockTreeBuilderFactory(syncConfig);
        BlockTreeBuilder builder = createBuilderOverSharedDbs();
        HeadersSyncFeed feed = CreateFeed(builder, syncConfig, Substitute.For<IPoSSwitcher>(), syncPeerPool);
        try
        {
            feed.SyncModeSelectorOnChanged(SyncMode.FastHeaders);
            using (HeadersSyncBatch? first = await feed.PrepareRequest())
            {
                Assert.That(first?.StartNumber, Is.EqualTo(pivot.Number));
                AnswerFrom(remoteBlockTree, first!, peer);
                feed.HandleResponse(first);
            }

            switch (reinitialization)
            {
                case Reinitialization.InitializeFeed:
                    feed.InitializeFeed();
                    break;
                case Reinitialization.SyncModeSwitch:
                    feed.SyncModeSelectorOnChanged(SyncMode.Disconnected);
                    Assert.That(feed.CurrentState, Is.EqualTo(SyncFeedState.Dormant));
                    feed.SyncModeSelectorOnChanged(SyncMode.FastHeaders);
                    break;
                case Reinitialization.Restart:
                    feed.Dispose();
                    builder = createBuilderOverSharedDbs();
                    feed = CreateFeed(builder, syncConfig, Substitute.For<IPoSSwitcher>(), syncPeerPool);
                    feed.SyncModeSelectorOnChanged(SyncMode.FastHeaders);
                    break;
            }

            IBlockTree localBlockTree = builder.TestObject;
            Hash256? lowestInsertedHashAfterReinitialization = localBlockTree.LowestInsertedHeader?.Hash;
            bool finished = await SyncFrom(remoteBlockTree, feed, peer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(lowestInsertedHashAfterReinitialization, Is.EqualTo(pivot.Hash), "the pivot stays the lowest inserted header");
                Assert.That(finished, Is.True, "header sync completes");
            }
            syncPeerPool.DidNotReceive().ReportBreachOfProtocol(Arg.Any<PeerInfo>(), Arg.Any<DisconnectReason>(), Arg.Any<string>());
        }
        finally
        {
            feed.Dispose();
        }
    }

    [Test]
    public async Task Starts_from_the_pivot_when_the_lowest_inserted_header_at_the_pivot_height_is_not_the_pivot()
    {
        IBlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = CreatePivotSyncConfig(remoteBlockTree, pivot);
        BlockTreeBuilder builder = SharedDbsBlockTreeBuilderFactory(syncConfig)();
        IBlockTree localBlockTree = builder.TestObject;
        BlockHeader otherHeader = BuildOtherChain(pivot.Number, pivot.Number)[0]!;
        localBlockTree.BulkInsertHeader([otherHeader], [remoteBlockTree.GetTotalDifficulty(pivot)]);
        localBlockTree.LowestInsertedHeader = otherHeader;
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        PeerInfo peer = new(Substitute.For<ISyncPeer>());
        using HeadersSyncFeed feed = CreateFeed(builder, syncConfig, Substitute.For<IPoSSwitcher>(), syncPeerPool);

        feed.InitializeFeed();
        BlockHeader? lowestInsertedAfterInitialization = localBlockTree.LowestInsertedHeader;
        bool finished = await SyncFrom(remoteBlockTree, feed, peer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowestInsertedAfterInitialization, Is.Null, "header sync starts from the pivot again");
            Assert.That(finished, Is.True, "header sync completes");
            Assert.That(localBlockTree.FindCanonicalBlockInfo(pivot.Number)?.BlockHash, Is.EqualTo(pivot.Hash));
        }
        syncPeerPool.DidNotReceive().ReportBreachOfProtocol(Arg.Any<PeerInfo>(), Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    public async Task Rejects_a_first_header_with_an_unexpected_hash_at_the_pivot_after_restart_when_the_pivot_chain_level_is_missing()
    {
        IBlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = CreatePivotSyncConfig(remoteBlockTree, pivot);
        Func<BlockTreeBuilder> createBuilderOverSharedDbs = SharedDbsBlockTreeBuilderFactory(syncConfig);
        BlockTreeBuilder builderBeforeRestart = createBuilderOverSharedDbs();
        builderBeforeRestart.TestObject.BulkInsertHeader([pivot]);
        builderBeforeRestart.TestObject.LowestInsertedHeader = pivot; // Persisted to the metadata db
        builderBeforeRestart.ChainLevelInfoRepository.Delete(pivot.Number); // The chain level write that was lost

        BlockTreeBuilder builderAfterRestart = createBuilderOverSharedDbs();
        IBlockTree localBlockTree = builderAfterRestart.TestObject;
        Assert.That(localBlockTree.LowestInsertedHeader?.Hash, Is.EqualTo(pivot.Hash));
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        using HeadersSyncFeed feed = CreateFeed(builderAfterRestart, syncConfig, Substitute.For<IPoSSwitcher>(), syncPeerPool);
        feed.InitializeFeed();

        using HeadersSyncBatch batch = (await feed.PrepareRequest())!;
        Assert.That(batch.EndNumber, Is.EqualTo(pivot.Number));
        PeerInfo otherChainPeer = new(Substitute.For<ISyncPeer>());
        Hash256 otherHeaderHash = AnswerWithOtherChain(batch, pivot.Number, otherChainPeer);
        feed.HandleResponse(batch);

        using (Assert.EnterMultipleScope())
        {
            AssertNotInserted(localBlockTree, pivot.Number, otherHeaderHash);
            Assert.That(localBlockTree.LowestInsertedHeader, Is.Null, "header sync starts from the pivot again");
        }
        // With the pivot level gone the lowest inserted header is reset, so the response is checked against the pivot.
        syncPeerPool.Received().ReportBreachOfProtocol(otherChainPeer, DisconnectReason.HeaderBatchOnDifferentBranch, Arg.Any<string>());
        await AssertSyncCompletes(remoteBlockTree, localBlockTree, feed, pivot.Number);
    }

    [Test]
    public async Task Rejects_a_first_header_with_an_unexpected_hash_at_the_lowest_inserted_number_when_its_range_is_requested_again()
    {
        IBlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = CreatePivotSyncConfig(remoteBlockTree, pivot);
        BlockTreeBuilder builder = SharedDbsBlockTreeBuilderFactory(syncConfig)();
        IBlockTree localBlockTree = builder.TestObject;
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        ulong lowestInsertedNumber = pivot.Number - 100;
        (HeadersSyncFeed feed, HeadersSyncBatch requestedAgain) =
            await RequestAgainAfterPartialInsert(remoteBlockTree, builder, syncConfig, syncPeerPool, lowestInsertedNumber);
        using (feed)
        using (requestedAgain)
        {
            PeerInfo otherChainPeer = new(Substitute.For<ISyncPeer>());
            Hash256 otherHeaderHash = AnswerWithOtherChain(requestedAgain, lowestInsertedNumber, otherChainPeer);
            feed.HandleResponse(requestedAgain);

            Hash256 lowestInsertedHash = remoteBlockTree.FindHeader(lowestInsertedNumber, BlockTreeLookupOptions.None)!.Hash!;
            using (Assert.EnterMultipleScope())
            {
                AssertNotInserted(localBlockTree, lowestInsertedNumber, otherHeaderHash);
                Assert.That(localBlockTree.FindCanonicalBlockInfo(lowestInsertedNumber)?.BlockHash, Is.EqualTo(lowestInsertedHash));
                Assert.That(localBlockTree.LowestInsertedHeader?.Hash, Is.EqualTo(lowestInsertedHash));
            }
            syncPeerPool.Received().ReportBreachOfProtocol(otherChainPeer, DisconnectReason.UnexpectedHeaderHash, Arg.Any<string>());
            await AssertSyncCompletes(remoteBlockTree, localBlockTree, feed, lowestInsertedNumber);
        }
    }

    [Test]
    public async Task Inserts_the_rest_of_a_response_that_ends_at_the_lowest_inserted_header()
    {
        IBlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = CreatePivotSyncConfig(remoteBlockTree, pivot);
        BlockTreeBuilder builder = SharedDbsBlockTreeBuilderFactory(syncConfig)();
        IBlockTree localBlockTree = builder.TestObject;
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        // Only the top header of the range is inserted before the whole range is queued again.
        (HeadersSyncFeed feed, HeadersSyncBatch requestedAgain) =
            await RequestAgainAfterPartialInsert(remoteBlockTree, builder, syncConfig, syncPeerPool, pivot.Number);
        using (feed)
        using (requestedAgain)
        {
            ulong startNumber = requestedAgain.StartNumber;
            int belowStoredCount = (int)(pivot.Number - startNumber);
            UInt256?[] expectedTotalDifficulties = Enumerable.Range(0, belowStoredCount)
                .Select(i => remoteBlockTree.GetTotalDifficulty(remoteBlockTree.FindHeader(startNumber + (ulong)i, BlockTreeLookupOptions.None)!))
                .ToArray();
            AnswerFrom(remoteBlockTree, requestedAgain, new PeerInfo(Substitute.For<ISyncPeer>()));
            SyncResponseHandlingResult result = feed.HandleResponse(requestedAgain);

            UInt256?[] storedTotalDifficulties = Enumerable.Range(0, belowStoredCount)
                .Select(i => localBlockTree.FindCanonicalBlockInfo(startNumber + (ulong)i)?.TotalDifficulty)
                .ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK));
                Assert.That(localBlockTree.LowestInsertedHeader?.Number, Is.EqualTo(startNumber), "the headers below the stored one are inserted");
                Assert.That(storedTotalDifficulties, Is.EqualTo(expectedTotalDifficulties), "total difficulty of the headers below the stored one");
            }
            syncPeerPool.DidNotReceive().ReportBreachOfProtocol(Arg.Any<PeerInfo>(), Arg.Any<DisconnectReason>(), Arg.Any<string>());
            await AssertSyncCompletes(remoteBlockTree, localBlockTree, feed, pivot.Number);
        }
    }

    [Test]
    public async Task Inserts_a_response_ending_at_the_lowest_inserted_header_when_it_is_the_expected_header()
    {
        IBlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = CreatePivotSyncConfig(remoteBlockTree, pivot);
        IBlockTree localBlockTree = Build.A.BlockTree().WithoutSettingHead.WithSyncConfig(syncConfig).TestObject;
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        using TestableHeadersSyncFeed feed = new(localBlockTree, syncPeerPool, syncConfig, new NullSyncReport(), LimboLogs.Instance);
        feed.InitializeFeed();
        // The pivot is both the lowest inserted header and the header expected next.
        feed.PinnedLowestInserted = pivot;

        using HeadersSyncBatch batch = (await feed.PrepareRequest())!;
        ulong startNumber = batch.StartNumber;
        AnswerFrom(remoteBlockTree, batch, new PeerInfo(Substitute.For<ISyncPeer>()));
        SyncResponseHandlingResult result = feed.HandleResponse(batch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(localBlockTree.LowestInsertedHeader?.Number, Is.EqualTo(startNumber), "the whole response is inserted");
        }
        syncPeerPool.DidNotReceive().ReportBreachOfProtocol(Arg.Any<PeerInfo>(), Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    public async Task Counts_the_lowest_inserted_header_when_the_header_below_it_is_rejected()
    {
        IBlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = CreatePivotSyncConfig(remoteBlockTree, pivot);
        BlockTreeBuilder builder = SharedDbsBlockTreeBuilderFactory(syncConfig)();
        IBlockTree localBlockTree = builder.TestObject;
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        (HeadersSyncFeed feed, HeadersSyncBatch requestedAgain) =
            await RequestAgainAfterPartialInsert(remoteBlockTree, builder, syncConfig, syncPeerPool, pivot.Number);
        using (feed)
        using (requestedAgain)
        {
            // The top header is the stored pivot; the headers below it are not on the synced chain.
            List<BlockHeader?> headers = BuildOtherChain(requestedAgain.StartNumber, pivot.Number - 1);
            headers.Add(remoteBlockTree.FindHeader(pivot.Number, BlockTreeLookupOptions.None));
            PeerInfo otherChainPeer = new(Substitute.For<ISyncPeer>());
            requestedAgain.Response = headers.ToPooledList();
            requestedAgain.ResponseSourcePeer = otherChainPeer;
            SyncResponseHandlingResult result = feed.HandleResponse(requestedAgain);

            using HeadersSyncBatch? next = await feed.PrepareRequest();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK));
                Assert.That(next?.EndNumber, Is.EqualTo(pivot.Number - 1), "only the range below the stored header is requested again");
                Assert.That(localBlockTree.LowestInsertedHeader?.Number, Is.EqualTo(pivot.Number));
            }
            syncPeerPool.Received(1).ReportBreachOfProtocol(otherChainPeer, DisconnectReason.HeaderBatchOnDifferentBranch, Arg.Any<string>());
            syncPeerPool.DidNotReceive().ReportNoSyncProgress(Arg.Any<PeerInfo>(), Arg.Any<AllocationContexts>());
        }
    }

    [Test]
    public async Task Validates_the_header_below_a_stored_lowest_inserted_header_against_the_expected_header()
    {
        IBlockTree remoteBlockTree = Build.A.BlockTree().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = CreatePivotSyncConfig(remoteBlockTree, pivot);
        IBlockTree localBlockTree = Build.A.BlockTree().WithoutSettingHead.WithSyncConfig(syncConfig).TestObject;
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        using TestableHeadersSyncFeed feed = new(localBlockTree, syncPeerPool, syncConfig, new NullSyncReport(), LimboLogs.Instance);
        feed.InitializeFeed();
        // The lowest inserted header is below the pivot while the header expected next is still the pivot.
        ulong lowestInsertedNumber = pivot.Number - 1;
        feed.PinnedLowestInserted = remoteBlockTree.FindHeader(lowestInsertedNumber, BlockTreeLookupOptions.None);

        using HeadersSyncBatch batch = (await feed.PrepareRequest())!;
        List<BlockHeader?> headers = [];
        for (ulong number = batch.StartNumber; number <= batch.EndNumber; number++)
        {
            headers.Add(number <= lowestInsertedNumber ? remoteBlockTree.FindHeader(number, BlockTreeLookupOptions.None) : null);
        }
        batch.Response = headers.ToPooledList();
        batch.ResponseSourcePeer = new PeerInfo(Substitute.For<ISyncPeer>());
        feed.HandleResponse(batch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(localBlockTree.LowestInsertedHeader, Is.Null, "nothing is inserted before the expected header");
            Assert.That(Dependencies(feed), Does.ContainKey(lowestInsertedNumber - 1), "the headers below the stored one wait for the expected header");
        }
        syncPeerPool.DidNotReceive().ReportBreachOfProtocol(Arg.Any<PeerInfo>(), Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    /// <summary>
    /// Inserts the first requested range from <paramref name="lowestInsertedNumber"/> up and fails the chain level read
    /// just below it, which queues the whole range again after the partial insert.
    /// </summary>
    /// <returns>The feed and the whole range, requested again.</returns>
    private static async Task<(HeadersSyncFeed Feed, HeadersSyncBatch RequestedAgain)> RequestAgainAfterPartialInsert(
        IBlockTree remoteBlockTree, BlockTreeBuilder builder, TestSyncConfig syncConfig, ISyncPeerPool syncPeerPool, ulong lowestInsertedNumber)
    {
        IChainLevelInfoRepository chainLevelInfoRepository = Substitute.For<IChainLevelInfoRepository>();
        bool readFailed = false;
        chainLevelInfoRepository.LoadLevel(Arg.Any<ulong>()).Returns(call =>
        {
            ulong number = call.Arg<ulong>();
            if (number != lowestInsertedNumber - 1 || readFailed) return builder.ChainLevelInfoRepository.LoadLevel(number);
            readFailed = true;
            throw new IOException("read failed");
        });
        HeadersSyncFeed feed = CreateFeed(builder, syncConfig, Substitute.For<IPoSSwitcher>(), syncPeerPool, chainLevelInfoRepository);
        feed.InitializeFeed();

        using HeadersSyncBatch first = (await feed.PrepareRequest())!;
        List<BlockHeader?> upperPart = [];
        for (ulong number = first.StartNumber; number <= first.EndNumber; number++)
        {
            upperPart.Add(number >= lowestInsertedNumber ? remoteBlockTree.FindHeader(number, BlockTreeLookupOptions.None) : null);
        }
        first.Response = upperPart.ToPooledList();
        first.ResponseSourcePeer = new PeerInfo(Substitute.For<ISyncPeer>());
        Assert.Throws<IOException>(() => feed.HandleResponse(first));
        Assert.That(builder.TestObject.LowestInsertedHeader?.Number, Is.EqualTo(lowestInsertedNumber));

        HeadersSyncBatch requestedAgain = (await feed.PrepareRequest())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(requestedAgain.StartNumber, Is.EqualTo(first.StartNumber));
            Assert.That(requestedAgain.EndNumber, Is.EqualTo(first.EndNumber));
        }

        return (feed, requestedAgain);
    }

    private static TestSyncConfig CreatePivotSyncConfig(IBlockTree remoteBlockTree, BlockHeader pivot) => new()
    {
        FastSync = true,
        PivotNumber = pivot.Number,
        PivotHash = pivot.Hash!.ToString(),
        PivotTotalDifficulty = remoteBlockTree.GetTotalDifficulty(pivot).ToString()!,
    };

    private static void AnswerFrom(IBlockTree remoteBlockTree, HeadersSyncBatch batch, PeerInfo peer)
    {
        batch.Response = remoteBlockTree.FindHeaders(
            remoteBlockTree.FindHeader(batch.StartNumber, BlockTreeLookupOptions.None)!.Hash!, batch.RequestSize, 0, false)!;
        batch.ResponseSourcePeer = peer;
    }

    /// <summary>
    /// Answers <paramref name="batch"/> with hash-linked headers that are not on the synced chain, from its start up to
    /// <paramref name="topNumber"/>.
    /// </summary>
    /// <returns>The hash of the top header of the response.</returns>
    private static Hash256 AnswerWithOtherChain(HeadersSyncBatch batch, ulong topNumber, PeerInfo peer)
    {
        List<BlockHeader?> headers = BuildOtherChain(batch.StartNumber, topNumber);
        batch.Response = headers.ToPooledList();
        batch.ResponseSourcePeer = peer;
        return headers[^1]!.Hash!;
    }

    private static List<BlockHeader?> BuildOtherChain(ulong fromNumber, ulong toNumber)
    {
        List<BlockHeader?> headers = [];
        Hash256 parentHash = TestItem.KeccakH;
        for (ulong number = fromNumber; number <= toNumber; number++)
        {
            BlockHeader header = Build.A.BlockHeader.WithNumber(number).WithParentHash(parentHash).TestObject;
            headers.Add(header);
            parentHash = header.Hash!;
        }

        return headers;
    }

    private static void AssertNotInserted(IBlockTree localBlockTree, ulong number, Hash256 headerHash)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(localBlockTree.FindHeader(headerHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Null, "header is not stored");
            Assert.That(localBlockTree.FindCanonicalBlockInfo(number)?.BlockHash, Is.Not.EqualTo(headerHash), "header is not canonical");
        }
    }

    private static async Task AssertSyncCompletes(IBlockTree remoteBlockTree, IBlockTree localBlockTree, HeadersSyncFeed feed, ulong number)
    {
        bool finished = await SyncFrom(remoteBlockTree, feed, new PeerInfo(Substitute.For<ISyncPeer>()));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(finished, Is.True, "header sync completes");
            Assert.That(localBlockTree.FindCanonicalBlockInfo(number)?.BlockHash,
                Is.EqualTo(remoteBlockTree.FindHeader(number, BlockTreeLookupOptions.None)!.Hash));
        }
    }

    /// <summary>
    /// Answers every request of <paramref name="feed"/> from <paramref name="remoteBlockTree"/> until header sync finishes.
    /// </summary>
    /// <returns>
    /// Whether header sync finished. A request that does not return within a bounded time ends the run, so a feed that
    /// stops making progress fails the test instead of hanging it.
    /// </returns>
    private static async Task<bool> SyncFrom(IBlockTree remoteBlockTree, HeadersSyncFeed feed, PeerInfo peer)
    {
        for (int i = 0; i < 64 && !feed.IsFinished; i++)
        {
            HeadersSyncBatch? batch;
            using (CancellationTokenSource cts = new(TimeSpan.FromSeconds(10)))
            {
                try
                {
                    batch = await Task.Run(() => feed.PrepareRequest(cts.Token)).WaitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }

            using (batch)
            {
                if (batch is null) continue;
                AnswerFrom(remoteBlockTree, batch, peer);
                feed.HandleResponse(batch);
            }
        }

        return feed.IsFinished;
    }

    // After a restart with only the sync pivot header stored, a Disconnected -> FastHeaders change initializes the feed again
    // on the sync mode selector thread, which must not block in InitializeFeed behind the dispatcher's PrepareRequest.
    [Test]
    public async Task Restart_with_only_the_pivot_inserted_does_not_block_a_sync_mode_change()
    {
        (HeadersSyncFeed feed, IBlockTree remote, _) = CreateFeedRestartedAtPivot(CreateFeed);
        using HeadersSyncFeed __ = feed;
        using CancellationTokenSource dispatcherStop = new();
        feed.SyncModeSelectorOnChanged(SyncMode.FastHeaders | SyncMode.StateNodes);

        using (HeadersSyncBatch batch = (await feed.PrepareRequest())!)
        {
            AnswerFrom(remote, batch, new PeerInfo(Substitute.For<ISyncPeer>()));
            feed.HandleResponse(batch);
        }

        // The dispatcher keeps asking for work, as SyncDispatcher does.
        Task dispatcher = Task.Factory.StartNew(async () =>
        {
            while (!dispatcherStop.IsCancellationRequested)
            {
                using HeadersSyncBatch? batch = await feed.PrepareRequest(dispatcherStop.Token);
                await Task.Delay(10);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        await Task.Delay(500);

        Task modeChange = Task.Factory.StartNew(() =>
        {
            feed.SyncModeSelectorOnChanged(SyncMode.Disconnected);
            feed.SyncModeSelectorOnChanged(SyncMode.FastHeaders | SyncMode.StateNodes);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        bool returned = await Task.WhenAny(modeChange, Task.Delay(TimeSpan.FromSeconds(5))) == modeChange;
        dispatcherStop.Cancel(); // Also releases a PrepareRequest still looping, so the test cannot hang.
        try { await Task.WhenAll(modeChange, dispatcher).WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }

        Assert.That(returned, Is.True, "the sync mode change blocked in InitializeFeed");
    }

    // With the memory budget full, a pass that connects a dependency must not end the loop: PrepareRequest keeps inserting
    // the dependencies that connect before it requests more headers.
    [Test]
    public async Task PrepareRequest_inserts_every_dependency_that_connects_before_requesting_more()
    {
        IBlockTree remote = Build.A.BlockTree().WithPostMergeRules().OfHeadersOnly.OfChainLength(5001).TestObject;
        BlockHeader pivot = remote.FindHeader(5000, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = CreatePivotSyncConfig(remote, pivot);
        syncConfig.FastHeadersMemoryBudget = 1;
        BlockTreeBuilder builder = Build.A.BlockTree().WithoutSettingHead.WithSyncConfig(syncConfig);
        builder.TestObject.SyncPivot = (pivot.Number, pivot.Hash!);
        using HeadersSyncFeed feed = CreateFeed(builder, syncConfig);
        feed.InitializeFeed();
        PeerInfo peer = new(Substitute.For<ISyncPeer>());

        using HeadersSyncBatch top = (await feed.PrepareRequest())!;
        List<HeadersSyncBatch> lower = [];
        for (int i = 0; i < 10; i++) lower.Add((await feed.PrepareRequest())!);
        foreach (HeadersSyncBatch batch in lower)
        {
            AnswerFrom(remote, batch, peer);
            feed.HandleResponse(batch);
        }
        Assert.That(Dependencies(feed).Count, Is.EqualTo(lower.Count));
        AnswerFrom(remote, top, peer);
        feed.HandleResponse(top);

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        using HeadersSyncBatch? next = await Task.Run(() => feed.PrepareRequest(timeout.Token)).WaitAsync(timeout.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(next?.EndNumber, Is.EqualTo(lower[^1].StartNumber - 1), "the next request continues below the dependencies");
            Assert.That(builder.TestObject.LowestInsertedHeader?.Number, Is.EqualTo(lower[^1].StartNumber));
            Assert.That(Dependencies(feed).Count, Is.Zero);
        }
    }

    // A dependency at lowest inserted - 1 that never connects, with the memory budget full, must not keep PrepareRequest
    // looping while it holds the reset read lock. Each call makes a bounded number of attempts and returns, and the
    // dependency is still handled once the expected header is right again.
    [TestCase(false)]
    [TestCase(true)]
    public async Task PrepareRequest_returns_on_a_dependency_that_cannot_connect(bool reinitialize)
    {
        (FeedExpectingThePivotAgain feed, IBlockTree remote, BlockHeader pivot) = CreateFeedRestartedAtPivot(
            static (builder, syncConfig) => new FeedExpectingThePivotAgain(builder, syncConfig));
        using FeedExpectingThePivotAgain _ = feed;
        PeerInfo peer = new(Substitute.For<ISyncPeer>());
        feed.InitializeFeed();

        using HeadersSyncBatch first = (await feed.PrepareRequest())!;
        Assert.That(first.EndNumber, Is.EqualTo(pivot.Number - 1));
        AnswerFrom(remote, first, peer);
        feed.HandleResponse(first);
        Assert.That(Dependencies(feed).Count, Is.EqualTo(1));

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 8; i++)
        {
            int attemptsBefore = feed.InsertAttempts;
            using HeadersSyncBatch? next = await Task.Run(() => feed.PrepareRequest(timeout.Token)).WaitAsync(timeout.Token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(next, Is.Null);
                // Each call retries the dependency, in a single HandleDependentBatches pass of at most four attempts at the full budget.
                Assert.That(feed.InsertAttempts - attemptsBefore, Is.InRange(1, 4), $"insert attempts in call {i}");
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(feed.LowestInsertedNumber, Is.EqualTo(pivot.Number));
            Assert.That(Dependencies(feed).Count, Is.EqualTo(1));
        }

        feed.ExpectsThePivot = false;
        if (reinitialize)
        {
            await Task.Run(feed.InitializeFeed).WaitAsync(timeout.Token);
            Assert.That(Dependencies(feed).Count, Is.Zero, "the reset drops the dependency");
            using HeadersSyncBatch again = (await feed.PrepareRequest())!;
            Assert.That(again.EndNumber, Is.EqualTo(pivot.Number - 1));
            AnswerFrom(remote, again, peer);
            feed.HandleResponse(again);
        }
        else
        {
            feed.ExpectTheParentOfTheLowestInsertedHeader();
            using HeadersSyncBatch? next = await feed.PrepareRequest();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(next, Is.Not.Null);
                Assert.That(Dependencies(feed).Count, Is.Zero, "the dependency connects to the expected header");
            }
        }

        Assert.That(feed.LowestInsertedNumber, Is.EqualTo(first.StartNumber));
    }

    /// <summary>
    /// Stores only the sync pivot header, then creates a block tree over the same databases, as after a restart.
    /// Any queued dependency fills the memory budget.
    /// </summary>
    private static (TFeed Feed, IBlockTree Remote, BlockHeader Pivot) CreateFeedRestartedAtPivot<TFeed>(
        Func<BlockTreeBuilder, TestSyncConfig, TFeed> createFeed) where TFeed : HeadersSyncFeed
    {
        IBlockTree remoteBlockTree = Build.A.BlockTree().WithPostMergeRules().OfHeadersOnly.OfChainLength(1001).TestObject;
        BlockHeader pivot = remoteBlockTree.FindHeader(1000, BlockTreeLookupOptions.None)!;
        TestSyncConfig syncConfig = CreatePivotSyncConfig(remoteBlockTree, pivot);
        syncConfig.FastHeadersMemoryBudget = 1;

        Func<BlockTreeBuilder> createBuilderOverSharedDbs = SharedDbsBlockTreeBuilderFactory(syncConfig);
        BlockTree treeBeforeRestart = createBuilderOverSharedDbs().TestObject;
        Assert.That(treeBeforeRestart.Insert(pivot, remoteBlockTree.GetTotalDifficulty(pivot)), Is.EqualTo(AddBlockResult.Added));
        treeBeforeRestart.SyncPivot = (pivot.Number, pivot.Hash!);
        treeBeforeRestart.LowestInsertedHeader = pivot;

        BlockTreeBuilder builderAfterRestart = createBuilderOverSharedDbs();
        Assert.That(builderAfterRestart.TestObject.LowestInsertedHeader?.Number, Is.EqualTo(pivot.Number));
        return (createFeed(builderAfterRestart, syncConfig), remoteBlockTree, pivot);
    }

    private static HeadersSyncFeed CreateFeed(BlockTreeBuilder builder, TestSyncConfig syncConfig) =>
        CreateFeed(builder, syncConfig, Substitute.For<IPoSSwitcher>());

    /// <summary>
    /// Keeps expecting the pivot after a reset, so the batch below the pivot stays a dependency that never connects.
    /// </summary>
    private sealed class FeedExpectingThePivotAgain(BlockTreeBuilder builder, TestSyncConfig syncConfig) : HeadersSyncFeed(
        builder.TestObject, Substitute.For<ISyncPeerPool>(), syncConfig, new NullSyncReport(), Substitute.For<IPoSSwitcher>(),
        LimboLogs.Instance, builder.ChainLevelInfoRepository, builder.HeaderStore)
    {
        public bool ExpectsThePivot { get; set; } = true;
        public int InsertAttempts { get; private set; }
        public ulong? LowestInsertedNumber => _blockTree.LowestInsertedHeader?.Number;

        public void ExpectTheParentOfTheLowestInsertedHeader() => SetExpectedNextHeaderToParent(_blockTree.LowestInsertedHeader!, _blockTree.GetTotalDifficulty(_blockTree.LowestInsertedHeader!));

        protected override void ResetPivot()
        {
            base.ResetPivot();
            if (ExpectsThePivot) _expectedNextHeader = new NextHeader(_blockTree.SyncPivot.BlockHash!, null);
        }

        protected override int InsertHeaders(HeadersSyncBatch batch)
        {
            InsertAttempts++;
            return base.InsertHeaders(batch);
        }
    }

    private static Func<BlockTreeBuilder> SharedDbsBlockTreeBuilderFactory(TestSyncConfig syncConfig) =>
        SharedDbsBlockTreeBuilderFactory(syncConfig, MainnetSpecProvider.Instance);

    private static Func<BlockTreeBuilder> SharedDbsBlockTreeBuilderFactory(TestSyncConfig syncConfig, ISpecProvider specProvider)
    {
        TestMemDb blocksDb = new();
        TestMemDb headersDb = new();
        TestMemDb blockNumbersDb = new();
        TestMemDb blockInfoDb = new();
        TestMemDb metadataDb = new();
        return () => Build.A.BlockTree(specProvider)
            .WithoutSettingHead
            .WithBlocksDb(blocksDb)
            .WithHeadersDb(headersDb)
            .WithBlocksNumberDb(blockNumbersDb)
            .WithBlockInfoDb(blockInfoDb)
            .WithMetadataDb(metadataDb)
            .WithSyncConfig(syncConfig);
    }

    private static HeadersSyncFeed CreateFeed(BlockTreeBuilder builder, TestSyncConfig syncConfig, IPoSSwitcher poSSwitcher,
        ISyncPeerPool? syncPeerPool = null, IChainLevelInfoRepository? chainLevelInfoRepository = null) => new(
        blockTree: builder.TestObject,
        syncPeerPool: syncPeerPool ?? Substitute.For<ISyncPeerPool>(),
        syncConfig: syncConfig,
        syncReport: new NullSyncReport(),
        poSSwitcher: poSSwitcher,
        logManager: LimboLogs.Instance,
        chainLevelInfoRepository: chainLevelInfoRepository ?? builder.ChainLevelInfoRepository,
        headerStore: builder.HeaderStore);

    [Test]
    public async Task Will_never_lose_batch_on_invalid_batch()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        blockTree.LowestInsertedHeader.Returns(Build.A.BlockHeader.WithNumber(1000).TestObject);
        blockTree.SyncPivot = (1000, Keccak.Zero);
        ISyncReport report = new NullSyncReport();
        HeadersSyncFeed feed = new(
            blockTree,
            Substitute.For<ISyncPeerPool>(),
            new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = Keccak.Zero.ToString(),
                PivotTotalDifficulty = "1000"
            },
            report,
            Substitute.For<IPoSSwitcher>(),
            LimboLogs.Instance,
            Substitute.For<IChainLevelInfoRepository>(),
            Substitute.For<IHeaderStore>());
        feed.InitializeFeed();

        List<HeadersSyncBatch> batches = [];
        while (true)
        {
            HeadersSyncBatch? batch = await feed.PrepareRequest();
            if (batch is null) break;
            batches.Add(batch);
        }
        int totalBatchCount = batches.Count;

        Channel<HeadersSyncBatch> batchToProcess = Channel.CreateBounded<HeadersSyncBatch>(batches.Count);
        foreach (HeadersSyncBatch headersSyncBatch in batches)
        {
            await batchToProcess.Writer.WriteAsync(headersSyncBatch);
        }
        batches.Clear();

        Task requestTasks = Task.Run(async () =>
        {
            for (int i = 0; i < 100000; i++)
            {
                HeadersSyncBatch? batch = await feed.PrepareRequest();
                if (batch is null)
                {
                    await Task.Delay(1);
                    continue;
                }

                await batchToProcess.Writer.WriteAsync(batch);
            }

            batchToProcess.Writer.Complete();
        });

        BlockHeader randomBlockHeader = Build.A.BlockHeader.WithNumber(999999).TestObject;
        await foreach (HeadersSyncBatch headersSyncBatch in batchToProcess.Reader.ReadAllAsync())
        {
            headersSyncBatch.Response = new ArrayPoolList<BlockHeader?>(1) { randomBlockHeader };
            feed.HandleResponse(headersSyncBatch);
        }

        await requestTasks;

        while (true)
        {
            using HeadersSyncBatch? batch = await feed.PrepareRequest();
            if (batch is null) break;
            batches.Add(batch);
        }

        Assert.That(batches.Count, Is.EqualTo(totalBatchCount));
    }

    public enum RejectedResponse { Empty, TooLong, WrongNumber }

    [Test]
    public async Task Rejected_response_retries_without_replaying_released_headers([Values] RejectedResponse rejection)
    {
        BlockHeader[] headers = new BlockHeader[33];
        headers[0] = Build.A.BlockHeader.WithNumber(0).WithDifficulty(1).TestObject;
        for (int i = 1; i < headers.Length; i++)
            headers[i] = Build.A.BlockHeader.WithParent(headers[i - 1]).WithDifficulty(1).TestObject;
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsError.Returns(true);
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new SyncConfig
            {
                FastSync = true,
                SnapSync = true,
                PivotNumber = 32,
                PivotHash = headers[32].Hash!.ToString(),
                PivotTotalDifficulty = "1000"
            }))
            .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger)))
            .AddSingleton<ISyncPeerPool>(Substitute.For<ISyncPeerPool>())
            .AddSingleton<ISyncReport>(new NullSyncReport())
            .AddSingleton<HeadersSyncFeed>()
            .Build();
        IBlockTree tree = container.Resolve<IBlockTree>();
        tree.SyncPivot = (32, headers[32].Hash!);
        HeadersSyncFeed feed = container.Resolve<HeadersSyncFeed>();
        feed.InitializeFeed();
        HeadersSyncBatch batch = (await feed.PrepareRequest())!;
        ArrayPoolList<BlockHeader?> response = [with(batch.RequestSize + 1)];
        if (rejection == RejectedResponse.TooLong)
        {
            response.AddRange(headers);
            response.Add(headers[32]);
        }
        else if (rejection == RejectedResponse.WrongNumber)
            response.Add(Build.A.BlockHeader.WithNumber(999).WithDifficulty(1).TestObject);
        batch.Response = response;
        batch.ResponseSourcePeer = new PeerInfo(Substitute.For<ISyncPeer>());
        Assert.That(feed.HandleResponse(batch), Is.EqualTo(SyncResponseHandlingResult.NoProgress));
        HeadersSyncBatch? retry = await feed.PrepareRequest();
        Assert.That(retry, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(batch.Response, Is.Null);
            Assert.That(batch.ResponseSizeEstimate, Is.Zero);
            Assert.Throws<ObjectDisposedException>(() => { response.AsSpan(); });
            Assert.That(retry!.StartNumber, Is.Zero);
            Assert.That(retry.RequestSize, Is.EqualTo(33));
            Assert.That(retry.Response, Is.Null);
            Assert.That(tree.LowestInsertedHeader, Is.Null);
            Assert.That(() => logger.DidNotReceiveWithAnyArgs().Error(default!, default), Throws.Nothing);
        }

        ReadOnlySpan<BlockHeader?> validHeaders = headers;
        retry!.Response = validHeaders.ToPooledList();
        batch.Dispose();
        Assert.That(feed.HandleResponse(retry), Is.EqualTo(SyncResponseHandlingResult.OK),
            "cleanup of the previous response must not dispose the retry's new response");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.LowestInsertedHeader!.Number, Is.Zero);
            for (ulong number = 1; number <= 32; number++)
                Assert.That(tree.FindHeader(number)!.Hash, Is.EqualTo(headers[number].Hash));
            Assert.That(() => logger.DidNotReceiveWithAnyArgs().Error(default!, default), Throws.Nothing);
        }
    }

    [Test]
    public async Task Retained_response_replay_is_bounded([Values] bool highMemoryPressure)
    {
        BlockHeader[] headers = new BlockHeader[15];
        headers[0] = Build.A.BlockHeader.WithNumber(0).WithDifficulty(1).TestObject;
        for (int i = 1; i < headers.Length; i++)
            headers[i] = Build.A.BlockHeader.WithParent(headers[i - 1]).WithDifficulty(1).TestObject;
        ISyncPeerPool peers = Substitute.For<ISyncPeerPool>();
        peers.EstimateRequestLimit(RequestType.Headers, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Headers, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<int?>(2));
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new SyncConfig
            {
                FastSync = true,
                SnapSync = true,
                PivotNumber = 14,
                PivotHash = headers[14].Hash!.ToString(),
                PivotTotalDifficulty = "1000",
                FastHeadersMemoryBudget = highMemoryPressure ? 1UL : 1_000_000UL
            }))
            .AddSingleton<ISyncPeerPool>(peers)
            .AddSingleton<ISyncReport>(new NullSyncReport())
            .AddSingleton<HeadersSyncFeed>()
            .Build();
        IBlockTree tree = container.Resolve<IBlockTree>();
        tree.SyncPivot = (14, headers[14].Hash!);
        HeadersSyncFeed feed = container.Resolve<HeadersSyncFeed>();
        feed.InitializeFeed();
        HeadersSyncBatch[] batches = new HeadersSyncBatch[6];
        for (int i = 0; i < batches.Length; i++) batches[i] = (await feed.PrepareRequest())!;

        // Admission tests cover the transfer; seed several retained ranges to isolate the replay budget.
        Action<HeadersSyncBatch> retain = GetFeedMethod<Action<HeadersSyncBatch>>(feed, "RetainResponse");
        Func<long> queuedHeaders = GetFeedMethod<Func<long>>(feed, "CalculateHeadersInQueue");
        foreach (HeadersSyncBatch batch in batches)
        {
            ReadOnlySpan<BlockHeader?> response = headers.AsSpan((int)batch.StartNumber, batch.RequestSize);
            batch.Response = response.ToPooledList();
            retain(batch);
        }
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(queuedHeaders(), Is.EqualTo(12));
#pragma warning restore NUnit2045
        Assert.That(await feed.PrepareRequest(), Is.Null);
        int replayLimit = highMemoryPressure ? 4 : 2;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.LowestInsertedHeader!.Number, Is.EqualTo(15 - 2 * replayLimit));
            Assert.That(queuedHeaders(), Is.EqualTo(12 - 2 * replayLimit));
        }

        HeadersSyncBatch? nextRequest = null;
        for (int attempt = 0; attempt < 3 && tree.LowestInsertedHeader!.Number > 3; attempt++)
        {
            nextRequest = await feed.PrepareRequest();
            if (nextRequest is not null)
                Assert.That(nextRequest.EndNumber, Is.LessThan(3), "retained ranges must not be downloaded again");
        }
        nextRequest ??= await feed.PrepareRequest();
        Assert.That(nextRequest, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.LowestInsertedHeader!.Number, Is.EqualTo(3));
            Assert.That(queuedHeaders(), Is.Zero);
            Assert.That(nextRequest!.EndNumber, Is.EqualTo(2));
            for (ulong number = 3; number <= 14; number++)
                Assert.That(tree.FindHeader(number)?.Hash, Is.EqualTo(headers[number].Hash));
        }
    }

    [Test]
    public async Task Retained_response_survives_cancellation_before_replay()
    {
        BlockHeader[] headers = new BlockHeader[3];
        headers[0] = Build.A.BlockHeader.WithNumber(0).WithDifficulty(1).TestObject;
        headers[1] = Build.A.BlockHeader.WithParent(headers[0]).WithDifficulty(1).TestObject;
        headers[2] = Build.A.BlockHeader.WithParent(headers[1]).WithDifficulty(1).TestObject;
        ISyncPeerPool peers = Substitute.For<ISyncPeerPool>();
        peers.EstimateRequestLimit(RequestType.Headers, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Headers, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<int?>(3));
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new SyncConfig
            {
                FastSync = true,
                SnapSync = true,
                PivotNumber = 2,
                PivotHash = headers[2].Hash!.ToString(),
                PivotTotalDifficulty = "1000"
            }))
            .AddSingleton<ISyncPeerPool>(peers)
            .AddSingleton<ISyncReport>(new NullSyncReport())
            .AddSingleton<HeadersSyncFeed>()
            .Build();
        IBlockTree tree = container.Resolve<IBlockTree>();
        tree.SyncPivot = (2, headers[2].Hash!);
        HeadersSyncFeed feed = container.Resolve<HeadersSyncFeed>();
        feed.InitializeFeed();
        HeadersSyncBatch batch = (await feed.PrepareRequest())!;
        ReadOnlySpan<BlockHeader?> responseSpan = headers.AsSpan();
        IOwnedReadOnlyList<BlockHeader?> response = responseSpan.ToPooledList();
        batch.Response = response;
        GetFeedMethod<Action<HeadersSyncBatch>>(feed, "RetainResponse")(batch);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await feed.PrepareRequest(cancellation.Token));
        Assert.DoesNotThrow(() => response.AsSpan(), "cancellation must leave the retained response queued");
        Assert.That(await feed.PrepareRequest(), Is.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.LowestInsertedHeader!.Number, Is.Zero);
            for (ulong number = 1; number <= 2; number++)
                Assert.That(tree.FindHeader(number)?.Hash, Is.EqualTo(headers[number].Hash));
        }
    }

    [Test]
    public async Task Request_sizing_returns_when_a_dependency_arrives_during_the_estimate()
    {
        BlockHeader[] headers = new BlockHeader[15];
        headers[0] = Build.A.BlockHeader.WithNumber(0).WithDifficulty(1).TestObject;
        for (int i = 1; i < headers.Length; i++)
            headers[i] = Build.A.BlockHeader.WithParent(headers[i - 1]).WithDifficulty(1).TestObject;
        TaskCompletionSource<int?> sizing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISyncPeerPool peers = Substitute.For<ISyncPeerPool>();
        peers.EstimateRequestLimit(RequestType.Headers, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Headers, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<int?>(2), Task.FromResult<int?>(2), sizing.Task);
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new SyncConfig
            {
                FastSync = true,
                SnapSync = true,
                PivotNumber = 14,
                PivotHash = headers[14].Hash!.ToString(),
                PivotTotalDifficulty = "1000",
                FastHeadersMemoryBudget = 1
            }))
            .AddSingleton<ISyncPeerPool>(peers)
            .AddSingleton<ISyncReport>(new NullSyncReport())
            .AddSingleton<HeadersSyncFeed>()
            .Build();
        IBlockTree tree = container.Resolve<IBlockTree>();
        tree.SyncPivot = (14, headers[14].Hash!);
        HeadersSyncFeed feed = container.Resolve<HeadersSyncFeed>();
        feed.InitializeFeed();
        HeadersSyncBatch upper = (await feed.PrepareRequest())!;
        HeadersSyncBatch lower = (await feed.PrepareRequest())!;
        ulong lowerStart = lower.StartNumber;

        Task<HeadersSyncBatch?> sizedRequest = feed.PrepareRequest();
        Assert.That(sizedRequest.IsCompleted, Is.False);
        ReadOnlySpan<BlockHeader?> lowerResponse = headers.AsSpan((int)lower.StartNumber, lower.RequestSize);
        lower.Response = lowerResponse.ToPooledList();
        feed.HandleResponse(lower);
        ReadOnlySpan<BlockHeader?> upperResponse = headers.AsSpan((int)upper.StartNumber, upper.RequestSize);
        upper.Response = upperResponse.ToPooledList();
        feed.HandleResponse(upper);
        sizing.SetResult(2);

        Task finished = await Task.WhenAny(sizedRequest, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.That(finished, Is.SameAs(sizedRequest), "the sized request must return while a dependency waits");
        using HeadersSyncBatch? sizedBatch = await sizedRequest;
        using HeadersSyncBatch? nextRequest = await feed.PrepareRequest();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sizedBatch, Is.Null);
            Assert.That(tree.LowestInsertedHeader!.Number, Is.EqualTo(lowerStart));
            Assert.That(nextRequest?.EndNumber, Is.EqualTo(lowerStart - 1));
        }
    }

    [Test]
    public async Task Retained_response_is_requeued_when_insert_cancels()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        blockTree.LowestInsertedHeader.Returns(Build.A.BlockHeader.WithNumber(0).WithDifficulty(1).TestObject);
        blockTree.SyncPivot = (2, Keccak.Zero);
        using TestableHeadersSyncFeed feed = new(
            blockTree,
            Substitute.For<ISyncPeerPool>(),
            new TestSyncConfig { FastSync = true, PivotNumber = 2, PivotHash = Keccak.Zero.ToString(), PivotTotalDifficulty = "1" },
            new NullSyncReport(),
            LimboLogs.Instance);
        feed.InitializeFeed();

        HeadersSyncBatch batch = (await feed.PrepareRequest())!;
        ArrayPoolList<BlockHeader?> response =
        [
            with(batch.RequestSize),
            Build.A.BlockHeader.WithNumber(batch.StartNumber).TestObject
        ];
        batch.Response = response;
        GetFeedMethod<Action<HeadersSyncBatch>>(feed, "RetainResponse")(batch);
        feed.ThrowOnInsert = new OperationCanceledException();

        await Assert.ThrowsAsync<OperationCanceledException>(() => feed.PrepareRequest());
        Assert.That(feed.Pending.Single().Response, Is.Null);
        Assert.Throws<ObjectDisposedException>(() => response.AsSpan());
        feed.ThrowOnInsert = null;
        using HeadersSyncBatch? retry = await feed.PrepareRequest();
        Assert.That(retry, Is.Not.Null);
        Assert.That(retry!.StartNumber, Is.EqualTo(batch.StartNumber));
    }

    private static T GetFeedMethod<T>(HeadersSyncFeed feed, string name) where T : Delegate =>
        typeof(HeadersSyncFeed).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.CreateDelegate<T>(feed);

    [Test]
    public async Task Retries_header_insertion_when_the_tree_is_temporarily_unavailable([Values] HeaderInsertionPath path)
    {
        BlockHeader[] headers = new BlockHeader[401];
        headers[0] = Build.A.BlockHeader.WithNumber(0).WithDifficulty(1).TestObject;
        for (int i = 1; i < headers.Length; i++)
            headers[i] = Build.A.BlockHeader.WithParent(headers[i - 1]).WithDifficulty(1).TestObject;

        SyncConfig config = new()
        {
            FastSync = true,
            SnapSync = true,
            PivotNumber = 400,
            PivotHash = headers[400].Hash!.ToString(),
            PivotTotalDifficulty = "1000",
            FastHeadersMemoryBudget = 1
        };
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsError.Returns(true);
        ITotalDifficultyStrategy difficulty = Substitute.For<ITotalDifficultyStrategy>();
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(config))
            .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger)))
            .AddSingleton<ISyncPeerPool>(Substitute.For<ISyncPeerPool>())
            .AddSingleton<ISyncReport>(new NullSyncReport())
            .AddSingleton<ITotalDifficultyStrategy>(difficulty)
            .AddSingleton<HeadersSyncFeed>()
            .Build();
        IBlockTree tree = container.Resolve<IBlockTree>();
        CumulativeTotalDifficultyStrategy realDifficulty = new();
        Action? beforeInsert = null;
        difficulty.ParentTotalDifficulty(Arg.Any<BlockHeader>(), Arg.Any<UInt256>()).Returns(call =>
        {
            beforeInsert?.Invoke();
            return realDifficulty.ParentTotalDifficulty(call.Arg<BlockHeader>(), call.Arg<UInt256>());
        });
        tree.SyncPivot = (400, headers[400].Hash!);
        if (path == HeaderInsertionPath.Persisted)
            tree.BulkInsertHeader(headers.AsSpan(300).ToArray());
        HeadersSyncFeed feed = container.Resolve<HeadersSyncFeed>();
        feed.InitializeFeed();

        HeadersSyncBatch? batch = path == HeaderInsertionPath.Persisted ? null : await feed.PrepareRequest();
        if (path == HeaderInsertionPath.Dependency)
        {
            HeadersSyncBatch dependent = (await feed.PrepareRequest())!;
            FillResponse(dependent);
            feed.HandleResponse(dependent);
            FillResponse(batch!);
            feed.HandleResponse(batch!);
            batch = dependent;
        }
        else if (batch is not null)
        {
            FillResponse(batch);
        }

        BlockHeader? lowestBefore = tree.LowestInsertedHeader;
        TaskCompletionSource<LevelVisitOutcome> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockTreeVisitor visitor = Substitute.For<IBlockTreeVisitor>();
        visitor.PreventsAcceptingNewBlocks.Returns(true);
        visitor.EndLevelExclusive.Returns(1UL);
        visitor.VisitLevelStart(Arg.Any<ChainLevelInfo>(), 0, Arg.Any<CancellationToken>()).Returns(release.Task);
        Task? visit = null;
        beforeInsert = () =>
        {
            // Difficulty is evaluated after the readiness check but before BulkInsertHeader.
            beforeInsert = null;
            visit = tree.Accept(visitor, CancellationToken.None);
        };
        IOwnedReadOnlyList<BlockHeader?>? response = batch?.Response;
        ulong expectedStart = path == HeaderInsertionPath.Persisted ? 300 : batch!.StartNumber;
        ulong expectedEnd = path == HeaderInsertionPath.Persisted ? 400 : batch!.EndNumber;
        try
        {
            if (path is not (HeaderInsertionPath.Dependency or HeaderInsertionPath.Persisted))
                Assert.That(feed.HandleResponse(batch), Is.EqualTo(SyncResponseHandlingResult.Ignored));
            else
                Assert.That(await feed.PrepareRequest(), Is.Null);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(visit, Is.Not.Null, "maintenance starts after request preparation's readiness check");
                Assert.That(tree.CanAcceptNewBlocks, Is.False);
                Assert.That(tree.LowestInsertedHeader, Is.SameAs(lowestBefore));
            }
            logger.DidNotReceiveWithAnyArgs().Error(default!, default);
            Assert.That(await feed.PrepareRequest(), Is.Null);
            Assert.That(await feed.PrepareRequest(), Is.Null);
            if (path is not (HeaderInsertionPath.Dependency or HeaderInsertionPath.Persisted))
                Assert.DoesNotThrow(() => { response!.AsSpan(); });
            if (path is HeaderInsertionPath.Reset or HeaderInsertionPath.Dispose)
            {
                if (path == HeaderInsertionPath.Reset) feed.InitializeFeed();
                else feed.Dispose();
                Assert.Throws<ObjectDisposedException>(() => { response!.AsSpan(); });
                return;
            }
        }
        finally
        {
            release.SetResult(LevelVisitOutcome.StopVisiting);
            if (visit is not null) await visit;
        }

        if (path == HeaderInsertionPath.ReplayFailure)
        {
            InvalidOperationException failure = new("storage failed");
            beforeInsert = () => throw failure;
            Assert.That(await feed.PrepareRequest(), Is.Null);
            logger.Received().Error(Arg.Any<string>(), failure);
            beforeInsert = null;
            HeadersSyncBatch retry = (await feed.PrepareRequest())!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retry.StartNumber, Is.EqualTo(expectedStart));
                Assert.That(retry.EndNumber, Is.EqualTo(expectedEnd));
            }
            FillResponse(retry);
            Assert.That(feed.HandleResponse(retry), Is.EqualTo(SyncResponseHandlingResult.OK));
        }
        HeadersSyncBatch? nextRequest = await feed.PrepareRequest();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nextRequest, Is.Not.Null);
            Assert.That(tree.LowestInsertedHeader, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.LowestInsertedHeader!.Number, Is.EqualTo(expectedStart));
            Assert.That(nextRequest!.EndNumber, Is.LessThan(expectedStart), "retained headers must not be fetched again");
            if (path == HeaderInsertionPath.Persisted)
            {
                Assert.That(nextRequest.StartNumber, Is.EqualTo(209));
                Assert.That(nextRequest.RequestSize, Is.EqualTo(91));
            }
            for (ulong number = expectedStart; number <= expectedEnd; number++)
                Assert.That(tree.FindHeader(number)?.Hash, Is.EqualTo(headers[number].Hash));
        }

        void FillResponse(HeadersSyncBatch request)
        {
            ReadOnlySpan<BlockHeader?> response = headers.AsSpan((int)request.StartNumber, request.RequestSize);
            request.Response = response.ToPooledList();
        }
    }

    public enum HeaderInsertionPath
    {
        Response,
        Dependency,
        Persisted,
        Reset,
        Dispose,
        ReplayFailure
    }

    [Test]
    public async Task Will_never_lose_batch_when_insert_throws()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        blockTree.LowestInsertedHeader.Returns(Build.A.BlockHeader.WithNumber(1000).TestObject);
        blockTree.SyncPivot = (1000, Keccak.Zero);
        using TestableHeadersSyncFeed feed = new(
            blockTree,
            Substitute.For<ISyncPeerPool>(),
            new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = Keccak.Zero.ToString(),
                PivotTotalDifficulty = "1000"
            },
            new NullSyncReport(),
            LimboLogs.Instance);
        feed.InitializeFeed();

        HeadersSyncBatch sent = (await feed.PrepareRequest())!;
        feed.ThrowOnInsert = new InvalidOperationException("insert failed");
        sent.Response = new ArrayPoolList<BlockHeader?>(1) { Build.A.BlockHeader.WithNumber(999).TestObject };

        Assert.Throws<InvalidOperationException>(() => feed.HandleResponse(sent));

        using HeadersSyncBatch? retried = await feed.PrepareRequest();
        Assert.That(retried, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retried!.StartNumber, Is.EqualTo(sent.StartNumber));
            Assert.That(retried.RequestSize, Is.EqualTo(sent.RequestSize));
        }
    }


    [Test]
    public void IsFinished_returns_false_when_headers_not_downloaded()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        TestSyncConfig syncConfig = new()
        {
            FastSync = true,
            DownloadBodiesInFastSync = true,
            DownloadReceiptsInFastSync = true,
            PivotNumber = 1,
        };

        blockTree.LowestInsertedHeader.Returns(Build.A.BlockHeader.WithNumber(2).WithStateRoot(TestItem.KeccakA).TestObject);
        blockTree.SyncPivot.Returns((1UL, Keccak.Zero));

        HeadersSyncFeed feed = new(
            blockTree,
            Substitute.For<ISyncPeerPool>(),
            syncConfig,
            Substitute.For<ISyncReport>(),
            Substitute.For<IPoSSwitcher>(),
            LimboLogs.Instance,
            Substitute.For<IChainLevelInfoRepository>(),
            Substitute.For<IHeaderStore>());

        Assert.That(feed.IsFinished, Is.False);
    }

    [Test]
    public void When_lowestInsertedHeaderHasNoTD_then_fetchFromBlockTreeAgain()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        using HeadersSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: Substitute.For<ISyncPeerPool>(),
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = TestItem.KeccakA.ToString(),
                PivotTotalDifficulty = "1000",
            },
            syncReport: new NullSyncReport(),
            poSSwitcher: Substitute.For<IPoSSwitcher>(),
            logManager: LimboLogs.Instance,
            chainLevelInfoRepository: Substitute.For<IChainLevelInfoRepository>(),
            headerStore: Substitute.For<IHeaderStore>(),
            totalDifficultyStrategy: new CumulativeTotalDifficultyStrategy());
        blockTree.SyncPivot.Returns((1000UL, TestItem.KeccakA));

        BlockHeader header = Build.A.BlockHeader.WithNumber(900).TestObject;
        header.Difficulty = 10;
        blockTree.LowestInsertedHeader.Returns(header);

        BlockHeader header2 = Build.A.BlockHeader.WithNumber(900).TestObject;
        header2.Difficulty = 10;
        blockTree.FindHeader(header.Number, BlockTreeLookupOptions.RequireCanonical).Returns(header2);
        blockTree.GetTotalDifficulty(Arg.Is<BlockHeader>(h => h.Hash == header2.Hash)).Returns((UInt256?)1000);

        feed.InitializeFeed();
    }

    [Test]
    public void When_cant_determine_pivot_total_difficulty_then_throw()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        using HeadersSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: Substitute.For<ISyncPeerPool>(),
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = TestItem.KeccakA.ToString(),
                PivotTotalDifficulty = "1000",
            },
            syncReport: new NullSyncReport(),
            poSSwitcher: Substitute.For<IPoSSwitcher>(),
            logManager: LimboLogs.Instance,
            chainLevelInfoRepository: Substitute.For<IChainLevelInfoRepository>(),
            headerStore: Substitute.For<IHeaderStore>(),
            totalDifficultyStrategy: new CumulativeTotalDifficultyStrategy());
        blockTree.SyncPivot.Returns((1010UL, TestItem.KeccakB));

        Action act = () => feed.InitializeFeed();
        Assert.That(act, Throws.TypeOf<InvalidOperationException>());
    }

    [Test]
    public async Task Should_Limit_BatchSize_ToEstimate()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        using HeadersSyncFeed feed = new(
            blockTree: blockTree,
            syncPeerPool: syncPeerPool,
            syncConfig: new TestSyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = TestItem.KeccakA.ToString(),
                PivotTotalDifficulty = "1000",
            },
            syncReport: new NullSyncReport(),
            poSSwitcher: Substitute.For<IPoSSwitcher>(),
            logManager: LimboLogs.Instance,
            chainLevelInfoRepository: Substitute.For<IChainLevelInfoRepository>(),
            headerStore: Substitute.For<IHeaderStore>(),
            totalDifficultyStrategy: new CumulativeTotalDifficultyStrategy());
        blockTree.SyncPivot.Returns((1000UL, TestItem.KeccakB));

        syncPeerPool.EstimateRequestLimit(RequestType.Headers, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Headers, default)
            .Returns(Task.FromResult<int?>(5));

        feed.InitializeFeed();
        HeadersSyncBatch? req = await feed.PrepareRequest(default);
        Assert.That(req!.RequestSize, Is.EqualTo(5));
    }

    private class ResettableHeaderSyncFeed(
        IBlockTree? blockTree,
        ISyncPeerPool? syncPeerPool,
        ISyncConfig? syncConfig,
        ISyncReport? syncReport,
        ILogManager? logManager,
        ulong? hangOnBlockNumber = null,
        ulong? hangOnBlockNumberAfterInsert = null,
        ManualResetEventSlim? hangLatch = null,
        bool alwaysStartHeaderSync = false
        ) : HeadersSyncFeed(blockTree, syncPeerPool, syncConfig, syncReport, Substitute.For<IPoSSwitcher>(), logManager,
            Substitute.For<IChainLevelInfoRepository>(), Substitute.For<IHeaderStore>(), alwaysStartHeaderSync: alwaysStartHeaderSync)
    {
        private readonly ManualResetEventSlim? _hangLatch = hangLatch;
        private readonly ulong? _hangOnBlockNumber = hangOnBlockNumber;
        private readonly ulong? _hangOnBlockNumberAfterInsert = hangOnBlockNumberAfterInsert;

        public void Reset()
        {
            base.PostFinishCleanUp();
            InitializeFeed();
        }

        protected override void InsertHeaders(IReadOnlyList<BlockHeader> headersToAdd, ReadOnlySpan<UInt256?> totalDifficulties)
        {
            foreach (BlockHeader header in headersToAdd)
            {
                if (header.Number == _hangOnBlockNumber)
                {
                    _hangLatch!.Wait();
                }
            }

            base.InsertHeaders(headersToAdd, totalDifficulties);

            foreach (BlockHeader header in headersToAdd)
            {
                if (header.Number == _hangOnBlockNumberAfterInsert)
                {
                    _hangLatch!.Wait();
                }
            }
        }
    }

    private class TestableHeadersSyncFeed(
        IBlockTree? blockTree,
        ISyncPeerPool? syncPeerPool,
        ISyncConfig? syncConfig,
        ISyncReport? syncReport,
        ILogManager? logManager
        ) : HeadersSyncFeed(blockTree, syncPeerPool, syncConfig, syncReport, Substitute.For<IPoSSwitcher>(), logManager,
            Substitute.For<IChainLevelInfoRepository>(), Substitute.For<IHeaderStore>())
    {
        public Exception? ThrowOnInsert { get; set; }
        public BlockHeader? PinnedLowestInserted { get; set; }
        public IReadOnlyCollection<HeadersSyncBatch> Pending => _pending;

        protected override BlockHeader? LowestInsertedBlockHeader
        {
            get => PinnedLowestInserted ?? base.LowestInsertedBlockHeader;
            set => base.LowestInsertedBlockHeader = value;
        }

        protected override int InsertHeaders(HeadersSyncBatch batch) =>
            ThrowOnInsert is null ? base.InsertHeaders(batch) : throw ThrowOnInsert;
    }

    private class DestinationHeaderSyncFeed(
        IBlockTree? blockTree,
        ISyncPeerPool? syncPeerPool,
        ISyncConfig? syncConfig,
        ISyncReport? syncReport,
        ILogManager? logManager,
        ulong destinationNumber
        ) : HeadersSyncFeed(blockTree, syncPeerPool, syncConfig, syncReport, Substitute.For<IPoSSwitcher>(), logManager,
            Substitute.For<IChainLevelInfoRepository>(), Substitute.For<IHeaderStore>())
    {
        public ulong DestinationNumber { get; set; } = destinationNumber;

        protected override ulong HeadersDestinationNumber => DestinationNumber;
    }

}
