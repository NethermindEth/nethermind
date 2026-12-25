// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.State;
using Nethermind.State.Repositories;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.InvalidChainTracker;
using Nethermind.Merge.Plugin.Synchronization;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Stats.SyncLimits;
using Nethermind.Synchronization;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using Nethermind.Synchronization.Reporting;
using NSubstitute;
using NUnit.Framework;
using PeerRequestType = Nethermind.Stats.RequestType;

using System.IO;

namespace Nethermind.Merge.Plugin.Test.Synchronization;

[TestFixture]
public class BeaconHeadersSyncTests
{
    internal class Context
    {
        private BlockTreeBuilder? _blockTreeBuilder;
        internal BlockTreeBuilder BlockTreeBuilder => _blockTreeBuilder ??= Build.A.BlockTree()
            .WithSyncConfig(SyncConfig)
            .WithoutSettingHead;

        public IChainLevelInfoRepository ChainLevelInfoRepository => BlockTreeBuilder.ChainLevelInfoRepository;
        public IHeaderStore HeaderStore => BlockTreeBuilder.HeaderStore;

        private IBlockTree? _blockTree;
        public IBlockTree BlockTree
        {
            get
            {
                if (_blockTree is null)
                {
                    Block genesis = Build.A.Block.Genesis.TestObject;
                    _blockTree = BlockTreeBuilder.TestObject;
                    _blockTree.SuggestBlock(genesis);
                    _blockTree.TryUpdateMainChain(genesis.Header, true, preloadedBlocks: new[] { genesis }); // MSMS do validity check on this
                }

                return _blockTree;
            }
            set => _blockTree = value;
        }

        private IBeaconPivot? _beaconPivot;
        public IBeaconPivot BeaconPivot
        {
            get => _beaconPivot ??= new BeaconPivot(SyncConfig, MetadataDb, BlockTree, PoSSwitcher, LimboLogs.Instance);
            set => _beaconPivot = value;
        }

        private BeaconSync? _beaconSync;
        public BeaconSync BeaconSync => _beaconSync ??= new(BeaconPivot, BlockTree, SyncConfig, BlockCacheService, PoSSwitcher, LimboLogs.Instance);

        private IDb? _metadataDb;
        public IDb MetadataDb => _metadataDb ??= new MemDb();

        private PoSSwitcher? _poSSwitcher;
        public PoSSwitcher PoSSwitcher => _poSSwitcher ??= new(MergeConfig, SyncConfig, MetadataDb, BlockTree,
                MainnetSpecProvider.Instance, new ChainSpec(), LimboLogs.Instance);

        private IInvalidChainTracker? _invalidChainTracker;

        public IInvalidChainTracker InvalidChainTracker
        {
            get => _invalidChainTracker ??= new NoopInvalidChainTracker();
            set => _invalidChainTracker = value;
        }

        public ILogManager LogManager { get; set; } = LimboLogs.Instance;

        private BeaconHeadersSyncFeed? _feed;
        public BeaconHeadersSyncFeed Feed => _feed ??= new BeaconHeadersSyncFeed(
            PoSSwitcher,
            BlockTree,
            PeerPool,
            SyncConfig,
            Report,
            BeaconPivot,
            InvalidChainTracker,
            LogManager,
            ChainLevelInfoRepository,
            HeaderStore
        );

        private ISyncPeerPool? _peerPool;
        public ISyncPeerPool PeerPool => _peerPool ??= Substitute.For<ISyncPeerPool>();

        private ISyncConfig? _syncConfig;
        public ISyncConfig SyncConfig
        {
            get => _syncConfig ??= new SyncConfig();
            set => _syncConfig = value;
        }

        private ISyncReport? _report;
        public ISyncReport Report
        {
            get
            {
                if (_report is null)
                {
                    _report = Substitute.For<ISyncReport>();
                    ProgressLogger progressLogger = new("", LimboLogs.Instance);
                    Report.BeaconHeaders.Returns(progressLogger);
                }

                return _report;
            }
            set => _report = value;
        }

        private IMergeConfig? _mergeConfig;
        public IMergeConfig MergeConfig => _mergeConfig ??= new MergeConfig();

        private IBlockCacheService? _blockCacheService;
        public IBlockCacheService BlockCacheService => _blockCacheService ??= new BlockCacheService();

        private IBlockTree? _remoteBlockTree;
        public IBlockTree RemoteBlockTree
        {
            get
            {
                return _remoteBlockTree ??= Build.A.BlockTree().TestObject;
            }
            set => _remoteBlockTree = value;
        }

        public void SetupRemoteBlockTreeOfLength(int chainLength) =>
            RemoteBlockTree = Build.A.BlockTree().OfChainLength(chainLength).TestObject;
    }

    [Test]
    public async Task Can_keep_returning_nulls_after_all_batches_were_prepared()
    {
        Context ctx = new()
        {
            SyncConfig = new SyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = Keccak.Zero.ToString(),
                PivotTotalDifficulty = "1000"
            },
            MergeConfig = { }
        };
        ctx.BeaconPivot = PreparePivot(2000, ctx.SyncConfig, ctx.BlockTree);
        BeaconHeadersSyncFeed feed = ctx.Feed;
        feed.InitializeFeed();
        for (int i = 0; i < 6; i++)
        {
            await feed.TryPrepareRequest();
        }

        using HeadersSyncBatch? result = await feed.TryPrepareRequest();
        Assert.That(result, Is.Null);
    }

    [TestCase(true, 999UL)]
    [TestCase(false, 0UL)]
    public async Task Runner_drops_leftover_batches_and_reports_completion_only_when_finished(bool finishes, ulong expectedProgress)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        blockTree.LowestInsertedBeaconHeader.Returns((BlockHeader?)null);
        blockTree.SyncPivot.Returns((1000UL, Keccak.Zero));
        ISyncConfig syncConfig = new SyncConfig
        {
            FastSync = true,
            PivotNumber = 1000,
            PivotHash = Keccak.Zero.ToString(),
            PivotTotalDifficulty = "1000"
        };
        Context ctx = new() { BlockTree = blockTree, SyncConfig = syncConfig };
        ctx.BeaconPivot = PreparePivot(2000, syncConfig, blockTree);
        SyncMode currentMode = SyncMode.BeaconHeaders;
        ctx.PeerPool.EstimateRequestLimit(PeerRequestType.Headers, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Headers, Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                if (finishes)
                {
                    blockTree.LowestInsertedBeaconHeader.Returns(Build.A.BlockHeader.WithNumber(1001).TestObject);
                }
                else
                {
                    currentMode = SyncMode.Full;
                    await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                }
                return (int?)null;
            });
        BeaconHeadersSyncFeed feed = ctx.Feed;
        Dependencies(feed)[1500] = new HeadersSyncBatch { StartNumber = 1500, RequestSize = 1 };
        BeaconHeadersSyncRunner runner = CreateRunner(ctx, () => currentMode, Substitute.For<ISyncDownloader<HeadersSyncBatch>>(), onPassStarting: static () => { });

        using CancellationTokenSource cancellation = new();
        Task run = runner.Run(cancellation.Token);

        Assert.That(() => Dependencies(feed).Count, Is.Zero.After(10_000, 10));
        Assert.That(ctx.Report.BeaconHeaders.CurrentValue, Is.EqualTo(expectedProgress));

        await cancellation.CancelAsync();
        Assert.That(async () => await run.WaitAsync(TimeSpan.FromSeconds(10)), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task Runner_restarts_only_when_the_pivot_changes([Values] bool changesMidPass)
    {
        const ulong firstPivot = 50;
        const ulong secondPivot = 100;
        Context ctx = new() { SyncConfig = new SyncConfig { FastSync = true } };
        ctx.SetupRemoteBlockTreeOfLength(111);
        ctx.BeaconPivot.EnsurePivot(ctx.RemoteBlockTree.FindHeader(firstPivot));
        AllocatePeers(ctx);
        ConcurrentQueue<ulong> requestedEnds = new();
        ISyncDownloader<HeadersSyncBatch> downloader = Substitute.For<ISyncDownloader<HeadersSyncBatch>>();
        downloader.Dispatch(Arg.Any<PeerInfo>(), Arg.Any<HeadersSyncBatch>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                HeadersSyncBatch batch = call.Arg<HeadersSyncBatch>();
                requestedEnds.Enqueue(batch.EndNumber);
                if (changesMidPass && batch.EndNumber < firstPivot) await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                BuildHeadersSyncBatchResponse(batch, ctx.RemoteBlockTree);
            });
        int passes = 0;
        BeaconHeadersSyncRunner runner = CreateRunner(ctx, static () => SyncMode.BeaconHeaders, downloader, onPassStarting: () => Interlocked.Increment(ref passes));

        using CancellationTokenSource cancellation = new();
        Task run = runner.Run(cancellation.Token);

        Assert.That(() => requestedEnds, Does.Contain(firstPivot - 1).After(10_000, 10));
        if (!changesMidPass) Assert.That(() => ctx.Feed.IsFinished, Is.True.After(10_000, 10));
        // Longer than the interval at which the mocked selector rechecks the restart condition.
        await Task.Delay(300);
        Assert.That(Volatile.Read(ref passes), Is.EqualTo(1), "the runner stays idle while the pivot is the same");

        ctx.BeaconPivot.EnsurePivot(ctx.RemoteBlockTree.FindHeader(secondPivot));
        Assert.That(() => requestedEnds, Does.Contain(secondPivot - 1).After(10_000, 10));
        Assert.That(Volatile.Read(ref passes), Is.EqualTo(2));

        await cancellation.CancelAsync();
        Assert.That(async () => await run.WaitAsync(TimeSpan.FromSeconds(10)), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task Runner_restarts_when_the_mode_returns_before_the_stopped_pass_drained()
    {
        const ulong pivot = 50;
        Context ctx = new() { SyncConfig = new SyncConfig { FastSync = true } };
        ctx.SetupRemoteBlockTreeOfLength(111);
        ctx.BeaconPivot.EnsurePivot(ctx.RemoteBlockTree.FindHeader(pivot));
        AllocatePeers(ctx);
        ctx.PeerPool.EstimateRequestLimit(RequestType.Headers, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Headers, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<int?>(10));
        TaskCompletionSource<CancellationToken> firstDispatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseFirstDispatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISyncDownloader<HeadersSyncBatch> downloader = Substitute.For<ISyncDownloader<HeadersSyncBatch>>();
        downloader.Dispatch(Arg.Any<PeerInfo>(), Arg.Any<HeadersSyncBatch>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                HeadersSyncBatch batch = call.Arg<HeadersSyncBatch>();
                if (batch.EndNumber == pivot - 1 && firstDispatch.TrySetResult(call.Arg<CancellationToken>())) await releaseFirstDispatch.Task;
                BuildHeadersSyncBatchResponse(batch, ctx.RemoteBlockTree);
            });
        SyncMode currentMode = SyncMode.BeaconHeaders;
        BeaconHeadersSyncRunner runner = CreateRunner(ctx, () => currentMode, downloader, onPassStarting: static () => { });

        using CancellationTokenSource cancellation = new();
        Task run = runner.Run(cancellation.Token);
        CancellationToken firstPassToken = await firstDispatch.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(() => Dependencies(ctx.Feed), Is.Not.Empty.After(10_000, 10), "responses wait for the first one when the pass stops");

        currentMode = SyncMode.Full;
        Assert.That(() => firstPassToken.IsCancellationRequested, Is.True.After(10_000, 10));
        currentMode = SyncMode.BeaconHeaders;
        releaseFirstDispatch.SetResult();

        Assert.That(() => ctx.Feed.IsFinished, Is.True.After(10_000, 10), "the next pass downloads the headers");

        await cancellation.CancelAsync();
        Assert.That(async () => await run.WaitAsync(TimeSpan.FromSeconds(10)), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task Runner_stops_when_cancelled_while_the_mode_stays_active()
    {
        Context ctx = new() { SyncConfig = new SyncConfig { FastSync = true } };
        ctx.SetupRemoteBlockTreeOfLength(111);
        ctx.BeaconPivot.EnsurePivot(ctx.RemoteBlockTree.FindHeader(50));
        using CancellationTokenSource cancellation = new();
        // Cancels while a request is prepared, so the dispatcher returns without throwing and leaves headers to download.
        ctx.PeerPool.EstimateRequestLimit(RequestType.Headers, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Headers, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromResult<int?>(10);
            });
        SyncMode currentMode = SyncMode.BeaconHeaders;
        BeaconHeadersSyncRunner runner = CreateRunner(ctx, () => currentMode, Substitute.For<ISyncDownloader<HeadersSyncBatch>>(), onPassStarting: static () => { });

        Task run = Task.Run(() => runner.Run(cancellation.Token));
        try
        {
            Assert.That(async () => await run.WaitAsync(TimeSpan.FromSeconds(10)), Throws.InstanceOf<OperationCanceledException>());
            Assert.That(ctx.Feed.IsFinished, Is.False);
        }
        finally
        {
            currentMode = SyncMode.None;
        }
    }

    [Test, CancelAfter(30_000)]
    public async Task Synchronizer_dispose_waits_for_the_beacon_headers_runner(CancellationToken cancellationToken)
    {
        TaskCompletionSource runnerGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken runnerToken = default;
        IHeadersSyncRunner runner = Substitute.For<IHeadersSyncRunner>();
        runner.Run(Arg.Any<CancellationToken>()).Returns(call =>
        {
            runnerToken = call.Arg<CancellationToken>();
            return runnerGate.Task;
        });
        SyncConfig syncConfig = new() { FastSync = true, SnapSync = true };
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new ConfigProvider(syncConfig)))
            .AddModule(new SynchronizerModule(syncConfig))
            .AddModule(new TestMergeModule())
            .AddSingleton(Substitute.For<IStateSyncRunner>())
            .AddSingleton(Substitute.For<IWorldStateManager>());
        builder.RegisterInstance(runner).Named<IHeadersSyncRunner>(nameof(BeaconHeadersSyncRunner));
        await using IContainer container = builder.Build();
        ISynchronizer synchronizer = container.Resolve<ISynchronizer>();
        synchronizer.Start();

        Task dispose = synchronizer.DisposeAsync().AsTask();
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(runnerToken.IsCancellationRequested, Is.True);
                Assert.That(dispose.IsCompleted, Is.False);
            }
        }
        finally
        {
            runnerGate.SetResult();
        }
        await dispose.WaitAsync(cancellationToken);
    }

    private static void AllocatePeers(Context ctx) =>
        ctx.PeerPool.Allocate(Arg.Any<IPeerAllocationStrategy>(), Arg.Any<AllocationContexts>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                SyncPeerAllocation allocation = new(AllocationContexts.Headers);
                allocation.AllocatePeer(new PeerInfo(Substitute.For<ISyncPeer>()));
                return Task.FromResult(allocation);
            });

    /// <param name="onPassStarting">Called each time the runner waits to enter the mode, which it does once per pass.</param>
    private static BeaconHeadersSyncRunner CreateRunner(
        Context ctx,
        Func<SyncMode> currentMode,
        ISyncDownloader<HeadersSyncBatch> downloader,
        Action onPassStarting)
    {
        ISyncModeSelector syncModeSelector = Substitute.For<ISyncModeSelector>();
        syncModeSelector.WaitUntilMode(Arg.Any<Func<SyncMode, bool>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                Func<SyncMode, bool> predicate = call.Arg<Func<SyncMode, bool>>();
                CancellationToken cancellationToken = call.Arg<CancellationToken>();
                bool waitsToEnterMode = !predicate(SyncMode.None);
                if (waitsToEnterMode) onPassStarting();
                while (!predicate(currentMode())) await Task.Delay(10, cancellationToken);
            });
        SimpleDispatcher<HeadersSyncBatch> dispatcher = new(
            ctx.Feed,
            downloader,
            Substitute.For<IPeerAllocationStrategyFactory<HeadersSyncBatch>>(),
            AllocationContexts.Headers,
            ctx.PeerPool,
            ctx.SyncConfig,
            LimboLogs.Instance);
        return new BeaconHeadersSyncRunner(ctx.Feed, dispatcher, syncModeSelector, LimboLogs.Instance);
    }

    [Test]
    public async Task Feed_able_to_sync_when_new_pivot_is_set()
    {
        BlockTree syncedBlockTree = Build.A.BlockTree().OfChainLength(1000).TestObject;
        Block genesisBlock = syncedBlockTree.FindBlock(syncedBlockTree.GenesisHash, BlockTreeLookupOptions.None)!;
        ISyncConfig syncConfig = new SyncConfig
        {
            FastSync = true,
            PivotNumber = 500,
            PivotHash = Keccak.Zero.ToString(),
            PivotTotalDifficulty = "1000000" // default difficulty in block tree builder
        };
        BlockTree blockTree = Build.A.BlockTree().WithSyncConfig(syncConfig).TestObject;
        blockTree.SuggestBlock(genesisBlock);
        BlockHeader? pivotHeader = syncedBlockTree.FindHeader(700, BlockTreeLookupOptions.None);
        IBeaconPivot pivot = PreparePivot(700, syncConfig, blockTree, pivotHeader);

        Context ctx = new() { BlockTree = blockTree, SyncConfig = syncConfig, BeaconPivot = pivot };

        await BuildAndProcessHeaderSyncBatches(ctx, blockTree, syncedBlockTree, pivot, 0UL, 501UL);

        // move best pointers forward as proxy for chain merge
        Block highestBlock = syncedBlockTree.FindBlock(700, BlockTreeLookupOptions.None)!;
        blockTree.Insert(highestBlock);
        blockTree.Insert(highestBlock.Header, syncedBlockTree.GetTotalDifficulty(highestBlock.Header));

        pivot.EnsurePivot(syncedBlockTree.FindHeader(900, BlockTreeLookupOptions.None));
        await BuildAndProcessHeaderSyncBatches(ctx, blockTree, syncedBlockTree, pivot, 700UL, 701UL);

        highestBlock = syncedBlockTree.FindBlock(900, BlockTreeLookupOptions.None)!;
        blockTree.Insert(highestBlock);
        blockTree.Insert(highestBlock.Header, syncedBlockTree.GetTotalDifficulty(highestBlock.Header));
        pivot.EnsurePivot(syncedBlockTree.FindHeader(999, BlockTreeLookupOptions.None));
        await BuildAndProcessHeaderSyncBatches(ctx, blockTree, syncedBlockTree, pivot, 900UL, 901UL);
    }

    [Test]
    public async Task Feed_able_to_connect_to_existing_chain_through_block_hash()
    {
        BlockTree syncedBlockTree = Build.A.BlockTree().OfChainLength(600).TestObject;
        Block genesisBlock = syncedBlockTree.FindBlock(syncedBlockTree.GenesisHash, BlockTreeLookupOptions.None)!;
        BlockTree blockTree = Build.A.BlockTree().TestObject;
        blockTree.SuggestBlock(genesisBlock);
        Block? firstBlock = syncedBlockTree.FindBlock(1, BlockTreeLookupOptions.None)!;
        blockTree.SuggestBlock(firstBlock);
        BlockHeader? pivotHeader = syncedBlockTree.FindHeader(500, BlockTreeLookupOptions.None);
        IBeaconPivot pivot = PreparePivot(500, new SyncConfig(), blockTree, pivotHeader);
        Context ctx = new() { BlockTree = blockTree, BeaconPivot = pivot };

        // fork in chain
        Block parent = firstBlock;
        for (int i = 0; i < 5; i++)
        {
            Block block = Build.A.Block.WithParent(parent).WithNonce(1).TestObject;
            blockTree.SuggestBlock(block);
            parent = block;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BeaconSync.ShouldBeInBeaconHeaders(), Is.True);
            Assert.That(blockTree.BestKnownNumber, Is.EqualTo(6));
        }
        await BuildHeadersSyncBatches(ctx, blockTree, syncedBlockTree, pivot, 2);
        using HeadersSyncBatch? result = await ctx.Feed.PrepareRequestUntilFinished();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Null);
            Assert.That(blockTree.BestKnownNumber, Is.EqualTo(6));
            Assert.That(ctx.BeaconSync.ShouldBeInBeaconHeaders(), Is.False);
        }
    }

    [Test]
    public async Task Feed_does_not_join_at_known_level_whose_header_was_lost()
    {
        BlockTree syncedBlockTree = Build.A.BlockTree().OfChainLength(600).TestObject;
        BlockTreeBuilder persisted = Build.A.BlockTree();
        BlockTree beforeCrash = persisted.TestObject;
        for (ulong i = 0; i <= 6; i++)
        {
            beforeCrash.SuggestBlock(syncedBlockTree.FindBlock(i, BlockTreeLookupOptions.None)!);
        }

        // Crash after block 6's chain level persisted but before its deferred header and body writes landed.
        Hash256 lostHash = syncedBlockTree.FindHeader(6, BlockTreeLookupOptions.None)!.GetOrCalculateHash();
        persisted.HeaderStore.Delete(lostHash);
        persisted.BlockStore.Delete(6, lostHash);

        BlockTree blockTree = Build.A.BlockTree().WithDatabaseFrom(persisted).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.IsKnownBlock(6, lostHash), Is.True);
            Assert.That(blockTree.FindHeader(lostHash, BlockTreeLookupOptions.None, 6), Is.Null);
        }

        BlockHeader? pivotHeader = syncedBlockTree.FindHeader(500, BlockTreeLookupOptions.None);
        IBeaconPivot pivot = PreparePivot(500, new SyncConfig(), blockTree, pivotHeader);
        Context ctx = new() { BlockTree = blockTree, BeaconPivot = pivot };

        await BuildHeadersSyncBatches(ctx, blockTree, syncedBlockTree, pivot, 6);
        using HeadersSyncBatch? result = await ctx.Feed.PrepareRequestUntilFinished();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Null);
            Assert.That(blockTree.FindHeader(lostHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, 6), Is.Not.Null);
        }
    }

    [Test]
    public async Task Tracker_only_connects_accepted_headers([Values(0, 3, 8)] int acceptedCount)
    {
        IInvalidChainTracker tracker = Substitute.For<IInvalidChainTracker>();
        Context ctx = new() { InvalidChainTracker = tracker };
        BlockTree expectedChain = Build.A.BlockTree().OfChainLength(10).TestObject;
        BlockTree otherChain = Build.A.BlockTree().OfChainLength(10, splitVariant: 123).TestObject;
        ctx.BeaconPivot = PreparePivot(9, new SyncConfig(), ctx.BlockTree, expectedChain.FindHeader(9, BlockTreeLookupOptions.None));
        ctx.Feed.InitializeFeed();
        using HeadersSyncBatch batch = (await ctx.Feed.PrepareRequest())!;
        Assert.That(batch.RequestSize, Is.EqualTo(8));
        BlockHeader[] response = TestRange.ULongRange(batch.StartNumber, batch.RequestSize)
            .Select((number, index) => (index < batch.RequestSize - acceptedCount ? otherChain : expectedChain).FindHeader(number, BlockTreeLookupOptions.None)!)
            .ToArray();
        batch.Response = new ArrayPoolList<BlockHeader?>(response.Length, response);

        ctx.Feed.HandleResponse(batch);

        for (int i = 0; i < response.Length; i++)
        {
            BlockHeader header = response[i];
            tracker.Received(i >= response.Length - acceptedCount ? 1 : 0).SetChildParent(header.Hash!, header.ParentHash!);
        }
        Assert.That(tracker.ReceivedCalls().Count(), Is.EqualTo(acceptedCount));
    }

    [Test]
    public async Task Failed_header_insertion_does_not_publish_tracker_relationships()
    {
        IInvalidChainTracker tracker = Substitute.For<IInvalidChainTracker>();
        // A substitute cannot intercept the span parameter of BulkInsertHeader.
        IBlockTree blockTree = new FailingBulkInsertBlockTree { SyncPivot = (0UL, Keccak.Zero) };
        Context ctx = new() { BlockTree = blockTree, InvalidChainTracker = tracker };
        BlockTree expectedChain = Build.A.BlockTree().OfChainLength(10).TestObject;
        ctx.BeaconPivot = PreparePivot(9, new SyncConfig(), blockTree, expectedChain.FindHeader(9, BlockTreeLookupOptions.None));
        ctx.Feed.InitializeFeed();
        using HeadersSyncBatch batch = (await ctx.Feed.PrepareRequest())!;
        BuildHeadersSyncBatchResponse(batch, expectedChain);

        Assert.That(() => ctx.Feed.HandleResponse(batch), Throws.InvalidOperationException.With.Message.EqualTo("insertion failed"));

        tracker.DidNotReceiveWithAnyArgs().SetChildParent(default!, default!);
    }

    [Test]
    public void Feed_connect_invalid_chain()
    {
        Context ctx = new();
        IInvalidChainTracker invalidChainTracker = new InvalidChainTracker.InvalidChainTracker(ctx.PoSSwitcher,
            ctx.BlockTree, ctx.BlockCacheService, LimboLogs.Instance);
        ctx.InvalidChainTracker = invalidChainTracker;

        BlockTree syncedBlockTree = Build.A.BlockTree().OfChainLength(100, splitVariant: (int)BlockHeaderBuilder.DefaultDifficulty).TestObject;
        ctx.BeaconPivot = PreparePivot(99, new SyncConfig(), ctx.BlockTree,
            syncedBlockTree.FindHeader(99, BlockTreeLookupOptions.None));
        ctx.Feed.InitializeFeed();
        using HeadersSyncBatch batch = ctx.Feed.TryPrepareRequest().Result!;
        batch.Response = syncedBlockTree.FindHeaders(syncedBlockTree.FindHeader(batch.StartNumber, BlockTreeLookupOptions.None)!.Hash, batch.RequestSize, 0, false)!;
        ctx.Feed.HandleResponse(batch);

        Hash256 lastHeader = syncedBlockTree.FindHeader(batch.EndNumber, BlockTreeLookupOptions.None)!.GetOrCalculateHash();
        Hash256 headerToInvalidate = syncedBlockTree.FindHeader(batch.StartNumber + 10, BlockTreeLookupOptions.None)!.GetOrCalculateHash();
        Hash256 lastValidHeader = syncedBlockTree.FindHeader(batch.StartNumber + 9, BlockTreeLookupOptions.None)!.GetOrCalculateHash();
        invalidChainTracker.OnInvalidBlock(headerToInvalidate, lastValidHeader);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalidChainTracker.IsOnKnownInvalidChain(lastHeader, out Hash256? storedLastValidHash), Is.True);
            Assert.That(storedLastValidHash, Is.EqualTo(lastValidHeader));
        }
    }

    [Test]
    public async Task Does_not_request_headers_when_destination_advances_past_lowest_requested()
    {
        // PivotDestinationNumber rising above _lowestRequestedHeaderNumber mid-sync must not produce
        // a batch with negative RequestSize.
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.CanAcceptNewBlocks.Returns(true);
        blockTree.SyncPivot.Returns((1000UL, Keccak.Zero));
        blockTree.LowestInsertedBeaconHeader.Returns((BlockHeader?)null);

        IBeaconPivot beaconPivot = Substitute.For<IBeaconPivot>();
        beaconPivot.PivotNumber.Returns(2000UL);
        beaconPivot.PivotHash.Returns(TestItem.KeccakA);
        beaconPivot.PivotParentHash.Returns(TestItem.KeccakB);
        beaconPivot.PivotDestinationNumber.Returns(1100UL);

        Context ctx = new()
        {
            BlockTree = blockTree,
            SyncConfig = new SyncConfig
            {
                FastSync = true,
                PivotNumber = 1000,
                PivotHash = Keccak.Zero.ToString(),
                PivotTotalDifficulty = "1000"
            },
            BeaconPivot = beaconPivot,
        };
        BeaconHeadersSyncFeed feed = ctx.Feed;
        feed.InitializeFeed();

        using HeadersSyncBatch? first = await feed.TryPrepareRequest();
        Assert.That(first, Is.Not.Null);
        Assert.That(first!.RequestSize, Is.GreaterThan(0));

        // Simulate Head advancing so that PivotDestinationNumber moves above _lowestRequestedHeaderNumber.
        beaconPivot.PivotDestinationNumber.Returns(first.StartNumber + 10);

        using HeadersSyncBatch? second = await feed.TryPrepareRequest();
        Assert.That(second, Is.Null);
    }

    private const ulong JoinNumber = 6;
    private const string NoNewHeaderLine = "No new header to add in beacon headers sync, the highest header of the batch is already known";

    /// <summary>
    /// The first batch below the pivot ends on the known header the beacon chain joins, so nothing of it is inserted.
    /// Its headers are already stored, so the feed handles it while preparing a request.
    /// </summary>
    [Test]
    public async Task Feed_merges_when_a_stored_batch_ends_on_a_known_header([Values] bool trace)
    {
        BlockTree remote = Build.A.BlockTree().OfChainLength((int)JoinNumber + 2).TestObject;
        TestLogger logger = new() { IsTrace = trace };
        Context ctx = PrepareJoin(remote, JoinNumber + 1, logger, localChainKnown: true);

        using HeadersSyncBatch? request = await ctx.Feed.PrepareRequestUntilFinished();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request, Is.Null, "the stored batch needs no download, and the merge finishes the sync");
            Assert.That(ctx.BlockTree.LowestInsertedBeaconHeader?.Number, Is.EqualTo(JoinNumber + 1), "nothing inserted below the pivot");
            Assert.That(logger.LogList, trace ? Has.One.EqualTo(NoNewHeaderLine) : Has.None.EqualTo(NoNewHeaderLine));
            Assert.That(logger.LogList, Has.None.StartsWith("New header starting from"));
        }
    }

    /// <summary>The local head is on a branch the pivot does not descend from, so the sync must reach the split.</summary>
    [TestCase(1999, 2099, 1990)]
    [TestCase(1999, 2099, 1900)]
    [TestCase(1999, 2099, 10)]
    [TestCase(1999, 1899, 1800)]
    public async Task Feed_reaches_the_split_from_the_local_branch(int localHead, int pivotNumber, int split)
    {
        BlockTree local = Build.A.BlockTree().OfChainLength(localHead + 1).TestObject;
        BlockTree remote = Build.A.BlockTree().OfChainLength(pivotNumber + 1, splitVariant: 1, splitFrom: split).TestObject;
        Context ctx = new() { BlockTree = local, SyncConfig = new SyncConfig { FastSync = true } };
        BlockHeader pivot = remote.FindHeader((ulong)pivotNumber, BlockTreeLookupOptions.None)!;
        ctx.BeaconPivot = PreparePivot((ulong)pivotNumber, ctx.SyncConfig, local, pivot);
        ctx.BeaconPivot.ProcessDestination = pivot;
        ctx.Feed.InitializeFeed();

        while (await ctx.Feed.TryPrepareRequest() is { } batch)
        {
            BuildHeadersSyncBatchResponse(batch, remote);
            ctx.Feed.HandleResponse(batch);
        }

        BlockHeader lowest = local.LowestInsertedBeaconHeader!;
        BlockHeader[]? forward = new ChainLevelHelper(local, ctx.BeaconPivot, ctx.SyncConfig, LimboLogs.Instance).GetNextHeaders(1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BeaconSync.IsBeaconSyncHeadersFinished(), Is.True);
            Assert.That(local.IsMainChain(lowest.ParentHash!, throwOnMissingHash: false), Is.True, $"block {lowest.Number} does not connect to the local branch");
            Assert.That(forward?.FirstOrDefault()?.Hash, Is.EqualTo(lowest.ParentHash), "the forward download must start at the split");
        }
    }

    /// <summary>The same join through a downloaded batch: the joining header became known after the request was sent.</summary>
    [Test]
    public async Task Feed_merges_when_a_downloaded_batch_ends_on_a_known_header([Values] bool trace)
    {
        BlockTree remote = Build.A.BlockTree().OfChainLength((int)JoinNumber + 2).TestObject;
        TestLogger logger = new() { IsTrace = trace };
        Context ctx = PrepareJoin(remote, JoinNumber + 1, logger, localChainKnown: false);

        using HeadersSyncBatch? request = await ctx.Feed.TryPrepareRequest();
        ulong? requestEnd = request?.EndNumber;
        SuggestLocalChain(ctx.BlockTree, remote);
        BuildHeadersSyncBatchResponse(request, remote);
        SyncResponseHandlingResult result = ctx.Feed.HandleResponse(request!);
        using HeadersSyncBatch? next = await ctx.Feed.PrepareRequestUntilFinished();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(requestEnd, Is.EqualTo(JoinNumber));
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(next, Is.Null, "the range must not be requested again, and the merge finishes the sync");
            Assert.That(ctx.BlockTree.LowestInsertedBeaconHeader?.Number, Is.EqualTo(JoinNumber + 1), "nothing inserted below the pivot");
        }
    }

    /// <summary>
    /// The same join through a parked batch: the stored batch below the first download waits as a dependency until
    /// the download lands, then is drained.
    /// </summary>
    [Test]
    public async Task Feed_merges_when_a_parked_batch_ends_on_a_known_header([Values] bool trace)
    {
        const ulong pivotNumber = JoinNumber + 1 + GethSyncLimits.MaxHeaderFetch;
        BlockTree remote = Build.A.BlockTree().OfChainLength((int)pivotNumber + 1).TestObject;
        TestLogger logger = new() { IsTrace = trace };
        Context ctx = PrepareJoin(remote, pivotNumber, logger, localChainKnown: true);

        using HeadersSyncBatch? upper = await ctx.Feed.TryPrepareRequest();
        using HeadersSyncBatch? parked = await ctx.Feed.TryPrepareRequest();
        ulong? upperStart = upper?.StartNumber;
        BuildHeadersSyncBatchResponse(upper, remote);
        SyncResponseHandlingResult result = ctx.Feed.HandleResponse(upper!);
        using HeadersSyncBatch? next = await ctx.Feed.PrepareRequestUntilFinished();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(upperStart, Is.EqualTo(JoinNumber + 1));
            Assert.That(parked, Is.Null, "the stored range waits for the download above it");
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(next, Is.Null, "the parked range must not be requested again, and the merge finishes the sync");
            Assert.That(ctx.BlockTree.LowestInsertedBeaconHeader?.Number, Is.EqualTo(JoinNumber + 1));
        }
    }

    [Test]
    public async Task Prepares_nothing_for_a_pivot_replaced_during_peer_sizing()
    {
        Context ctx = new() { SyncConfig = new SyncConfig { FastSync = true } };
        ctx.SetupRemoteBlockTreeOfLength(111);
        const ulong height = 100;
        Lock pivotLock = ctx.BeaconPivot.HeaderSyncLock!;
        TaskCompletionSource<int?> size = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.PeerPool.EstimateRequestLimit(PeerRequestType.Headers, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Headers, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<int?>(8), _ =>
            {
                started.TrySetResult();
                return size.Task;
            });

        ctx.BeaconSync.InitBeaconHeaderSync(ctx.RemoteBlockTree.FindHeader(height)!);
        ctx.Feed.InitializeFeed();
        using HeadersSyncBatch? first = await ctx.Feed.TryPrepareRequest();
        Assert.That(first?.EndNumber, Is.EqualTo(height - 1));

        Task<HeadersSyncBatch?> pending = Task.Run(ctx.Feed.TryPrepareRequest);
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        bool pivotLockAvailable = false;
        ulong? replacementEnd;
        try
        {
            await started.Task.WaitAsync(timeout);
            if (pivotLock.TryEnter())
            {
                pivotLockAvailable = true;
                try
                {
                    BlockHeader replacement = Build.A.BlockHeader.WithNumber(height).WithParentHash(TestItem.KeccakB).TestObject;
                    ctx.BeaconSync.InitBeaconHeaderSync(replacement);
                }
                finally
                {
                    pivotLock.Exit();
                }
            }
        }
        finally
        {
            size.TrySetResult(8);
            using HeadersSyncBatch? replacement = await pending.WaitAsync(timeout);
            replacementEnd = replacement?.EndNumber;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pivotLockAvailable, Is.True);
            Assert.That(replacementEnd, Is.Null, "the sync restarts for the replaced pivot");
            Assert.That(ctx.Feed.PivotChanged, Is.True);
        }

        ctx.Feed.InitializeFeed();
        using HeadersSyncBatch? afterRestart = await ctx.Feed.TryPrepareRequest();
        Assert.That(afterRestart?.EndNumber, Is.EqualTo(height - 1));
    }

    [TestCase(90UL)]
    [TestCase(100UL)]
    public async Task When_pivot_changes_the_feed_discards_outstanding_old_branch_responses(ulong selectedHeight)
    {
        Context ctx = new()
        {
            SyncConfig = new SyncConfig
            {
                FastSync = true,
                PivotNumber = 0,
                PivotHash = Keccak.Zero.ToString(),
                PivotTotalDifficulty = "0"
            },
        };
        ctx.SetupRemoteBlockTreeOfLength(111);
        const uint high = 100;
        ctx.BeaconSync.InitBeaconHeaderSync(ctx.RemoteBlockTree.FindHeader(high)!);
        ctx.Feed.InitializeFeed();

        using HeadersSyncBatch? oldRequest = await ctx.Feed.TryPrepareRequest();
        Assert.That(oldRequest?.EndNumber, Is.EqualTo(high - 1));

        BlockHeader selected = Build.A.BlockHeader.WithNumber(selectedHeight).WithParentHash(TestItem.KeccakB).TestObject;
        ctx.BeaconSync.InitBeaconHeaderSync(selected);

        Hash256 oldStart = ctx.RemoteBlockTree.FindHeader(oldRequest!.StartNumber)!.GetOrCalculateHash();
        oldRequest.Response = ctx.RemoteBlockTree.FindHeaders(oldStart, oldRequest.RequestSize, 0, false)!;
        SyncResponseHandlingResult result = ctx.Feed.HandleResponse(oldRequest);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.Ignored));
            Assert.That(ctx.BlockTree.LowestInsertedBeaconHeader?.Hash, Is.EqualTo(selected.Hash));
        }

        ctx.Feed.InitializeFeed();
        using HeadersSyncBatch? second = await ctx.Feed.TryPrepareRequest();
        Assert.That(second?.EndNumber, Is.EqualTo(selectedHeight - 1));
    }

    [Test]
    public async Task When_pivot_changed_during_header_sync_after_chain_merged__do_not_return_null_request()
    {
        ISyncConfig syncConfig = new SyncConfig
        {
            FastSync = true,
            PivotNumber = 0,
            PivotHash = Keccak.Zero.ToString(),
            PivotTotalDifficulty = "0"
        };

        int chainLength = 111;
        uint pivotNumber = 100;

        Context ctx = new()
        {
            SyncConfig = syncConfig,
        };
        ctx.SetupRemoteBlockTreeOfLength(chainLength);

        ctx.BeaconPivot.EnsurePivot(ctx.RemoteBlockTree.FindHeader(pivotNumber));

        ctx.Feed.InitializeFeed();

        // First batch, should be enough to merge chain
        HeadersSyncBatch? request = await ctx.Feed.TryPrepareRequest();
        Assert.That(request!, Is.Not.Null);
        request!.Response = TestRange.ULongRange(request.StartNumber, request.RequestSize)
            .Select(blockNumber => ctx.RemoteBlockTree.FindHeader(blockNumber))
            .ToPooledList(request.RequestSize);

        ctx.Feed.HandleResponse(request);

        // Ensure pivot happens which reset lowest inserted beacon header further ahead.
        ctx.BeaconPivot.EnsurePivot(ctx.RemoteBlockTree.FindHeader(pivotNumber + 10));
        Assert.That(ctx.BeaconSync.IsBeaconSyncHeadersFinished(), Is.False);
        request.Dispose();

        // The sync starts again for the new pivot
        ctx.Feed.InitializeFeed();
        request = await ctx.Feed.TryPrepareRequest();
        Assert.That(request, Is.Not.Null);

        // We respond it again
        request!.Response = TestRange.ULongRange(request.StartNumber, request.RequestSize)
            .Select(blockNumber => ctx.RemoteBlockTree.FindHeader(blockNumber))
            .ToPooledList(request.RequestSize);
        ctx.Feed.HandleResponse(request);
        request.Dispose();

        // It should complete successfully
        Assert.That(ctx.BeaconSync.IsBeaconSyncHeadersFinished(), Is.True);
        request = await ctx.Feed.PrepareRequestUntilFinished();
        Assert.That(request, Is.Null);
    }

    [Test]
    public async Task Resumes_below_the_lowest_inserted_header_after_reinitialization()
    {
        Context ctx = CreateContextWithStoredSyncPivot(syncPivotNumber: 500, beaconPivotNumber: 700);
        // The first request covers only its top header, so it is the only header inserted before the feed is initialized again.
        ctx.PeerPool.EstimateRequestLimit(RequestType.Headers, Arg.Any<IPeerAllocationStrategy>(), AllocationContexts.Headers, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<int?>(1), Task.FromResult<int?>(null));
        PeerInfo peer = new(Substitute.For<ISyncPeer>());
        ctx.Feed.InitializeFeed();
        using (HeadersSyncBatch first = (await ctx.Feed.TryPrepareRequest())!)
        {
            BuildHeadersSyncBatchResponse(first, ctx.RemoteBlockTree);
            first.ResponseSourcePeer = peer;
            ctx.Feed.HandleResponse(first);
        }
        Assert.That(ctx.BlockTree.LowestInsertedBeaconHeader?.Number, Is.EqualTo(ctx.BeaconPivot.PivotNumber - 1));

        ctx.Feed.InitializeFeed();
        bool finished = false;
        for (int i = 0; i < 16 && !finished; i++)
        {
            using HeadersSyncBatch? batch = await ctx.Feed.PrepareRequestUntilFinished();
            finished = batch is null;
            if (finished) continue;
            BuildHeadersSyncBatchResponse(batch, ctx.RemoteBlockTree);
            batch!.ResponseSourcePeer = peer;
            ctx.Feed.HandleResponse(batch);
        }

        Assert.That(finished, Is.True, "beacon header sync completes");
        ctx.PeerPool.DidNotReceive().ReportBreachOfProtocol(Arg.Any<PeerInfo>(), Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    public async Task Restarts_from_the_pivot_when_a_new_sync_is_forced_for_the_same_pivot([Values] bool interveningPayload)
    {
        Context ctx = CreateContextWithStoredSyncPivot(syncPivotNumber: 500, beaconPivotNumber: 700);
        PeerInfo peer = new(Substitute.For<ISyncPeer>());
        void Answer(HeadersSyncBatch batch)
        {
            BuildHeadersSyncBatchResponse(batch, ctx.RemoteBlockTree);
            batch.ResponseSourcePeer = peer;
            ctx.Feed.HandleResponse(batch);
        }

        ctx.Feed.InitializeFeed();
        using (HeadersSyncBatch upper = (await ctx.Feed.PrepareRequest())!)
        using (HeadersSyncBatch parked = (await ctx.Feed.PrepareRequest())!)
        {
            Answer(parked);
            Assert.That(Dependencies(ctx.Feed), Has.Count.EqualTo(1));
            Answer(upper);
        }

        BlockHeader pivot = ctx.RemoteBlockTree.FindHeader(ctx.BeaconPivot.PivotNumber, BlockTreeLookupOptions.None)!;
        ctx.BeaconPivot.ShouldForceStartNewSync = true;
        ctx.BeaconPivot.EnsurePivot(pivot);
        Assert.That(ctx.BlockTree.LowestInsertedBeaconHeader?.Hash, Is.EqualTo(pivot.Hash));

        if (interveningPayload)
        {
            // A newPayload for a known header with a missing body moves the lowest inserted header below the pivot again.
            Block knownHeaderBlock = ctx.RemoteBlockTree.FindBlock(pivot.Number - 1, BlockTreeLookupOptions.None)!;
            ctx.BlockTree.Insert(knownHeaderBlock, BlockTreeInsertBlockOptions.SaveHeader | BlockTreeInsertBlockOptions.SkipCanAcceptNewBlocks, BlockTreeInsertHeaderOptions.BeaconBlockInsert);
            Assert.That(ctx.BlockTree.LowestInsertedBeaconHeader?.Hash, Is.EqualTo(knownHeaderBlock.Hash));
        }

        Assert.That(ctx.Feed.PivotChanged, Is.True, "the forced sync restarts the pass");
        ctx.Feed.ClearQueues();
        ctx.Feed.InitializeFeed();
        for (int i = 0; i < 16 && !ctx.Feed.IsFinished; i++)
        {
            using HeadersSyncBatch? batch = await ctx.Feed.PrepareRequest();
            if (batch is not null) Answer(batch);
        }

        Assert.That(ctx.Feed.IsFinished, Is.True, "beacon header sync completes");
    }

    // The lowest inserted beacon header has no total difficulty after a restart. Beacon headers do not need it, so a response
    // that covers that header still connects the headers below it.
    [Test]
    public async Task Inserts_the_headers_below_a_lowest_beacon_header_without_total_difficulty()
    {
        Context ctx = CreateContextWithStoredSyncPivot(syncPivotNumber: 500, beaconPivotNumber: 700);
        PeerInfo peer = new(Substitute.For<ISyncPeer>());
        ctx.Feed.InitializeFeed();
        using (HeadersSyncBatch first = (await ctx.Feed.PrepareRequest())!)
        {
            BuildHeadersSyncBatchResponse(first, ctx.RemoteBlockTree);
            first.ResponseSourcePeer = peer;
            ctx.Feed.HandleResponse(first);
        }
        BlockHeader lowest = ctx.BlockTree.LowestInsertedBeaconHeader!;

        ctx.Feed.InitializeFeed();
        using HeadersSyncBatch overlap = (await ctx.Feed.PrepareRequest())!;
        Assert.That(overlap.EndNumber, Is.EqualTo(lowest.Number - 1));
        // Shift the range up by one, so the response ends at the stored lowest header.
        overlap.StartNumber++;
        BuildHeadersSyncBatchResponse(overlap, ctx.RemoteBlockTree);
        overlap.ResponseSourcePeer = peer;
        SyncResponseHandlingResult result = ctx.Feed.HandleResponse(overlap);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(ctx.BlockTree.LowestInsertedBeaconHeader?.Number, Is.EqualTo(overlap.StartNumber), "the headers below the stored one are inserted");
        }
        ctx.PeerPool.DidNotReceive().ReportBreachOfProtocol(Arg.Any<PeerInfo>(), Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    public async Task Rejects_a_first_header_with_an_unexpected_hash_at_the_lowest_inserted_number()
    {
        Context ctx = CreateContextWithStoredSyncPivot(syncPivotNumber: 500, beaconPivotNumber: 700);
        ctx.Feed.InitializeFeed();
        using HeadersSyncBatch upper = (await ctx.Feed.TryPrepareRequest())!;
        using HeadersSyncBatch last = (await ctx.Feed.TryPrepareRequest())!;
        Assert.That(last.StartNumber, Is.EqualTo(ctx.BlockTree.SyncPivot.BlockNumber + 1));
        BuildHeadersSyncBatchResponse(upper, ctx.RemoteBlockTree);
        ctx.Feed.HandleResponse(upper);

        // While the last request is in flight, its first block is inserted the way a new payload with a known but
        // unprocessed parent is, which makes it the lowest inserted beacon header.
        Block block = ctx.RemoteBlockTree.FindBlock(last.StartNumber, BlockTreeLookupOptions.None)!;
        ctx.BlockTree.Insert(block, BlockTreeInsertBlockOptions.SaveHeader | BlockTreeInsertBlockOptions.SkipCanAcceptNewBlocks,
            BlockTreeInsertHeaderOptions.BeaconBlockInsert);
        Assert.That(ctx.BlockTree.LowestInsertedBeaconHeader?.Hash, Is.EqualTo(block.Hash));

        BlockHeader otherHeader = Build.A.BlockHeader.WithParent(ctx.RemoteBlockTree.FindHeader(block.ParentHash!, BlockTreeLookupOptions.None)!)
            .WithExtraData([1]).TestObject;
        PeerInfo peer = new(Substitute.For<ISyncPeer>());
        last.MarkSent();
        last.Response = new ArrayPoolList<BlockHeader?>(1) { otherHeader };
        last.ResponseSourcePeer = peer;
        ctx.Feed.HandleResponse(last);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BlockTree.FindHeader(otherHeader.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Null, "header is not stored");
            Assert.That(ctx.ChainLevelInfoRepository.LoadLevel(block.Number)?.BeaconMainChainBlock?.BlockHash, Is.Not.EqualTo(otherHeader.Hash));
        }
        ctx.PeerPool.Received().ReportBreachOfProtocol(peer, DisconnectReason.UnexpectedHeaderHash, Arg.Any<string>());
    }

    // With the memory budget full, PrepareRequest keeps inserting the dependencies that connect, as tracked by the lowest
    // inserted beacon header, before it requests more headers.
    [Test]
    public async Task PrepareRequest_inserts_every_dependency_that_connects_before_requesting_more()
    {
        IBlockTree remote = Build.A.BlockTree().WithPostMergeRules().OfHeadersOnly.OfChainLength(5001).TestObject;
        BlockHeader pivot = remote.FindHeader(5000, BlockTreeLookupOptions.None)!;
        SyncConfig syncConfig = new()
        {
            FastSync = true,
            PivotNumber = pivot.Number,
            PivotHash = pivot.Hash!.ToString(),
            PivotTotalDifficulty = remote.GetTotalDifficulty(pivot).ToString()!,
            FastHeadersMemoryBudget = 1
        };
        BlockTreeBuilder builder = Build.A.BlockTree().WithoutSettingHead.WithSyncConfig(syncConfig);
        builder.TestObject.SyncPivot = (pivot.Number, pivot.Hash!);
        IPivot beaconPivot = Substitute.For<IPivot>();
        beaconPivot.PivotNumber.Returns(pivot.Number);
        beaconPivot.PivotHash.Returns(pivot.Hash);
        beaconPivot.PivotDestinationNumber.Returns(100UL);
        using BeaconHeadersSyncFeed feed = new(Substitute.For<IPoSSwitcher>(), builder.TestObject, Substitute.For<ISyncPeerPool>(),
            syncConfig, new NullSyncReport(), beaconPivot, Substitute.For<IInvalidChainTracker>(), LimboLogs.Instance,
            builder.ChainLevelInfoRepository, builder.HeaderStore);
        feed.InitializeFeed();
        PeerInfo peer = new(Substitute.For<ISyncPeer>());
        void Answer(HeadersSyncBatch batch)
        {
            batch.Response = remote.FindHeaders(
                remote.FindHeader(batch.StartNumber, BlockTreeLookupOptions.None)!.Hash!, batch.RequestSize, 0, false)!;
            batch.ResponseSourcePeer = peer;
            feed.HandleResponse(batch);
        }

        using HeadersSyncBatch top = (await feed.TryPrepareRequest())!;
        List<HeadersSyncBatch> lower = [];
        for (int i = 0; i < 10; i++) lower.Add((await feed.TryPrepareRequest())!);
        foreach (HeadersSyncBatch batch in lower) Answer(batch);
        Assert.That(Dependencies(feed).Count, Is.EqualTo(lower.Count));
        Answer(top);

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        using HeadersSyncBatch? next = await Task.Run(() => feed.PrepareRequest(timeout.Token)).WaitAsync(timeout.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(next?.EndNumber, Is.EqualTo(lower[^1].StartNumber - 1), "the next request continues below the dependencies");
            Assert.That(builder.TestObject.LowestInsertedBeaconHeader?.Number, Is.EqualTo(lower[^1].StartNumber));
            Assert.That(Dependencies(feed).Count, Is.Zero);
        }
    }

    private static IDictionary<ulong, HeadersSyncBatch> Dependencies(HeadersSyncFeed feed) =>
        (IDictionary<ulong, HeadersSyncBatch>)typeof(HeadersSyncFeed)
            .GetField("_dependencies", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(feed)!;

    /// <summary>
    /// Creates a context whose local tree holds the sync pivot header, as stored by the fast headers sync, and whose
    /// beacon headers sync runs from <paramref name="beaconPivotNumber"/> down to the sync pivot.
    /// </summary>
    private static Context CreateContextWithStoredSyncPivot(ulong syncPivotNumber, ulong beaconPivotNumber)
    {
        Context ctx = new();
        ctx.SetupRemoteBlockTreeOfLength(1000);
        BlockHeader syncPivot = ctx.RemoteBlockTree.FindHeader(syncPivotNumber, BlockTreeLookupOptions.None)!;
        ctx.SyncConfig = new SyncConfig
        {
            FastSync = true,
            PivotNumber = syncPivot.Number,
            PivotHash = syncPivot.Hash!.ToString(),
            PivotTotalDifficulty = ctx.RemoteBlockTree.GetTotalDifficulty(syncPivot).ToString()!
        };
        ctx.BlockTree.SyncPivot = (syncPivot.Number, syncPivot.Hash!);
        Assert.That(ctx.BlockTree.Insert(syncPivot, ctx.RemoteBlockTree.GetTotalDifficulty(syncPivot)), Is.EqualTo(AddBlockResult.Added));
        ctx.BeaconPivot = PreparePivot(beaconPivotNumber, ctx.SyncConfig, ctx.BlockTree,
            ctx.RemoteBlockTree.FindHeader(beaconPivotNumber, BlockTreeLookupOptions.None));
        return ctx;
    }

    private async Task BuildAndProcessHeaderSyncBatches(
        Context ctx,
        BlockTree blockTree,
        BlockTree syncedBlockTree,
        IBeaconPivot pivot,
        ulong bestPointer,
        ulong endLowestBeaconHeader)
    {
        BlockHeader? startBestHeader = syncedBlockTree.FindHeader(bestPointer, BlockTreeLookupOptions.None);
        BlockHeader? pivotHeader = syncedBlockTree.FindHeader(pivot.PivotNumber, BlockTreeLookupOptions.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.BeaconSync.ShouldBeInBeaconHeaders(), Is.True);
            Assert.That(blockTree.BestKnownNumber, Is.EqualTo(bestPointer));
            Assert.That(blockTree.BestSuggestedHeader?.Hash, Is.EqualTo(startBestHeader?.Hash));
            Assert.That(blockTree.BestSuggestedHeader?.Number, Is.EqualTo(startBestHeader?.Number));
            Assert.That(blockTree.LowestInsertedBeaconHeader?.Hash, Is.EqualTo(pivotHeader?.Hash));
            Assert.That(blockTree.LowestInsertedBeaconHeader?.Number, Is.EqualTo(pivotHeader?.Number));
        }

        await BuildHeadersSyncBatches(ctx, blockTree, syncedBlockTree, pivot, endLowestBeaconHeader);

        HeadersSyncBatch? result = await ctx.Feed.PrepareRequestUntilFinished();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Null);
            // check headers are inserted into block tree during sync
            Assert.That(blockTree.FindHeader(pivot.PivotNumber - 1, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Not.Null);
            Assert.That(blockTree.LowestInsertedBeaconHeader?.Hash, Is.EqualTo(syncedBlockTree.FindHeader(endLowestBeaconHeader, BlockTreeLookupOptions.None)?.Hash));
            Assert.That(blockTree.BestKnownNumber, Is.EqualTo(bestPointer));
            Assert.That(blockTree.BestSuggestedHeader?.Hash, Is.EqualTo(startBestHeader?.Hash));
            Assert.That(blockTree.BestSuggestedHeader?.Number, Is.EqualTo(startBestHeader?.Number));
            Assert.That(ctx.BeaconSync.ShouldBeInBeaconHeaders(), Is.False);
        }
    }

    private async Task BuildHeadersSyncBatches(
        Context ctx,
        BlockTree blockTree,
        BlockTree syncedBlockTree,
        IBeaconPivot pivot,
        ulong endLowestBeaconHeader)
    {
        ctx.Feed.InitializeFeed();
        ulong lowestHeaderNumber = pivot.PivotNumber;
        while (lowestHeaderNumber > endLowestBeaconHeader)
        {
            using HeadersSyncBatch? batch = await ctx.Feed.TryPrepareRequest();
            Assert.That(batch, Is.Not.Null);
            BuildHeadersSyncBatchResponse(batch, syncedBlockTree);
            ctx.Feed.HandleResponse(batch);
            lowestHeaderNumber = lowestHeaderNumber.SaturatingSub((ulong)batch!.RequestSize);
            if (lowestHeaderNumber < endLowestBeaconHeader) lowestHeaderNumber = endLowestBeaconHeader;

            BlockHeader? lowestHeader = syncedBlockTree.FindHeader(lowestHeaderNumber, BlockTreeLookupOptions.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(blockTree.LowestInsertedBeaconHeader?.Number, Is.EqualTo(lowestHeader?.Number));
                Assert.That(blockTree.LowestInsertedBeaconHeader?.Hash, Is.EqualTo(lowestHeader?.Hash));
            }
        }
    }

    private static void BuildHeadersSyncBatchResponse(HeadersSyncBatch? batch, IBlockTree blockTree)
    {
        batch!.MarkSent();
        BlockHeader? startHeader = blockTree.FindHeader(batch.StartNumber);
        if (startHeader is null)
        {
            return;
        }

        using IOwnedReadOnlyList<BlockHeader> headers = blockTree.FindHeaders(startHeader.Hash!, batch.RequestSize, 0, false);
        batch.Response = new ArrayPoolList<BlockHeader?>(headers.Count, headers);
    }

    internal static IBeaconPivot PreparePivot(ulong blockNumber, ISyncConfig syncConfig, IBlockTree blockTree, BlockHeader? pivotHeader = null)
    {
        IBeaconPivot pivot = new BeaconPivot(syncConfig, new MemDb(), blockTree, AlwaysPoS.Instance, LimboLogs.Instance);
        pivot.EnsurePivot(pivotHeader ?? Build.A.BlockHeader.WithNumber(blockNumber).TestObject);
        return pivot;
    }

    [TestCase(0, true)]
    [TestCase(3, true)]
    [TestCase(8, true)]
    [TestCase(8, false)]
    public async Task Tracker_reaches_only_persisted_headers_after_bulk_insert(int persistedCount, bool fail)
    {
        using MemDb headersDb = new();
        using MemDb numbersDb = new();
        InterruptibleHeaderStore store = new(headersDb, numbersDb);
        Context context = new();
        context.BlockTreeBuilder.WithHeaderStore(store);
        using InvalidChainTracker.InvalidChainTracker tracker = new(context.PoSSwitcher,
            context.BlockTree, context.BlockCacheService, LimboLogs.Instance);
        context.InvalidChainTracker = tracker;
        BlockTree remote = Build.A.BlockTree().OfChainLength(10).TestObject;
        context.BeaconPivot = PreparePivot(9, new SyncConfig(), context.BlockTree,
            remote.FindHeader(9, BlockTreeLookupOptions.None));
        context.Feed.InitializeFeed();
        using HeadersSyncBatch batch = (await context.Feed.PrepareRequest())!;
        Assert.That(batch.RequestSize, Is.EqualTo(8));
        BlockHeader[] response = Enumerable.Range(0, batch.RequestSize)
            .Select(index => remote.FindHeader(batch.StartNumber + (ulong)index, BlockTreeLookupOptions.None)!)
            .ToArray();
        batch.Response = new ArrayPoolList<BlockHeader?>(response.Length, response);
        batch.MarkSent();
        store.PersistedCount = persistedCount;
        store.Fail = fail;

        if (fail)
            Assert.That(Assert.Throws<IOException>(() => context.Feed.HandleResponse(batch)), Is.SameAs(store.Failure));
        else
            context.Feed.HandleResponse(batch);

        tracker.OnInvalidBlock(response[0].ParentHash!, TestItem.KeccakA);
        for (int i = 0; i < response.Length; i++)
        {
            BlockHeader header = response[i];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.Get(header.Hash!, blockNumber: header.Number) is not null, Is.EqualTo(i < persistedCount));
                Assert.That(tracker.IsOnKnownInvalidChain(header.Hash!, out _), Is.EqualTo(i < persistedCount));
            }
        }
    }

    private sealed class FailingBulkInsertBlockTree : BlockTreeTestDouble
    {
        public override void BulkInsertHeader(IReadOnlyList<BlockHeader> headers, ReadOnlySpan<UInt256?> totalDifficulties,
            BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.None) =>
            throw new InvalidOperationException("insertion failed");
    }

    private sealed class InterruptibleHeaderStore(IDb headersDb, IDb numbersDb)
        : HeaderStore(headersDb, numbersDb), IHeaderStore
    {
        public int PersistedCount { get; set; } = int.MaxValue;
        public bool Fail { get; set; }
        public IOException Failure { get; } = new("Interrupted header batch");

        void IHeaderStore.BulkInsert(IReadOnlyList<BlockHeader> headers)
        {
            for (int i = 0; i < headers.Count && i < PersistedCount; i++) Insert(headers[i]);
            if (Fail) throw Failure;
        }
    }

    /// <summary>
    /// A context whose beacon pivot is at <paramref name="pivotNumber"/> of <paramref name="remote"/>, with the feed
    /// initialized.
    /// </summary>
    private static Context PrepareJoin(BlockTree remote, ulong pivotNumber, TestLogger logger, bool localChainKnown)
    {
        Context ctx = new() { LogManager = new OneLoggerLogManager(new ILogger(logger)) };
        if (localChainKnown) SuggestLocalChain(ctx.BlockTree, remote);
        ctx.BeaconPivot = PreparePivot(pivotNumber, ctx.SyncConfig, ctx.BlockTree, remote.FindHeader(pivotNumber, BlockTreeLookupOptions.None));
        ctx.Feed.InitializeFeed();
        return ctx;
    }

    /// <summary>Adds blocks 1 to <see cref="JoinNumber"/> of <paramref name="remote"/> to the local tree.</summary>
    private static void SuggestLocalChain(IBlockTree blockTree, IBlockTree remote)
    {
        for (ulong number = 1; number <= JoinNumber; number++)
        {
            Assert.That(blockTree.SuggestBlock(remote.FindBlock(number, BlockTreeLookupOptions.None)!), Is.EqualTo(AddBlockResult.Added));
        }
    }
}

file static class HeadersSyncFeedTestExtensions
{
    /// <returns>The next request, or <see langword="null"/> when the feed has none to send without waiting.</returns>
    public static async Task<HeadersSyncBatch?> TryPrepareRequest(this HeadersSyncFeed feed)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMilliseconds(200));
        try
        {
            return await feed.PrepareRequest(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <returns>
    /// The next request, or <see langword="null"/> once every header is inserted. Throws when the feed still waits for a
    /// response after a while.
    /// </returns>
    public static async Task<HeadersSyncBatch?> PrepareRequestUntilFinished(this HeadersSyncFeed feed)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        return await feed.PrepareRequest(timeout.Token);
    }
}
