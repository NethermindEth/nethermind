// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.FastSync;

[CancelAfter(30_000)]
public class FastSyncRunnerTests
{
    private const ulong Pivot = 100;
    private const int PollIntervalMs = 5;

    private readonly TestSyncConfig _syncConfig = new()
    {
        FastSync = true,
        MultiSyncModeSelectorLoopTimerMs = PollIntervalMs,
        TuneDbMode = ITunableDb.TuneType.HeavyWrite,
        BlocksDbTuneDbMode = ITunableDb.TuneType.AggressiveHeavyWrite
    };

    private ISyncProgressResolver _progress = null!;
    private TestFeed<BodiesSyncBatch> _bodies = null!;
    private TestFeed<ReceiptsSyncBatch> _receipts = null!;
    private TestFeed<BlockAccessListsSyncBatch> _blockAccessLists = null!;
    private ITunableDb _blocksDb = null!;
    private ITunableDb _receiptsDb = null!;
    private IStateSyncRunner _stateSyncRunner = null!;
    private IHeadersSyncRunner _headersSyncRunner = null!;
    private MultiSyncModeSelector _syncModeSelector = null!;

    [SetUp]
    public void Setup()
    {
        _syncModeSelector = new(Substitute.For<ISyncProgressResolver>(), Substitute.For<ISyncPeerPool>(), _syncConfig, No.BeaconSync, Substitute.For<IBetterPeerStrategy>(), LimboLogs.Instance);
        _syncModeSelector.SetMode(SyncMode.All, SyncMode.None);
        _bodies = new();
        _receipts = new();
        _blockAccessLists = new();
        _blocksDb = Substitute.For<ITunableDb>();
        _receiptsDb = Substitute.For<ITunableDb>();
        _stateSyncRunner = Substitute.For<IStateSyncRunner>();
        _headersSyncRunner = Substitute.For<IHeadersSyncRunner>();

        _progress = Substitute.For<ISyncProgressResolver>();
        _progress.SyncPivot.Returns((Pivot, Keccak.Zero));
        _progress.IsFastBlocksHeadersFinished().Returns(true);
        _progress.IsFastBlocksBodiesFinished().Returns(_ => _bodies.IsFinished);
        _progress.IsFastBlocksReceiptsFinished().Returns(_ => _receipts.IsFinished);
    }

    [Test]
    public async Task Runs_receipts_after_bodies_and_block_access_lists_alongside(CancellationToken token)
    {
        Task run = CreateRunner().Run(token);
        await Task.WhenAll(_bodies.Started, _blockAccessLists.Started).WaitAsync(token);
        Assert.That(_syncModeSelector.Current, Is.EqualTo(SyncMode.FastBodies | SyncMode.FastReceipts | SyncMode.FastBlockAccessLists));
        _blockAccessLists.Complete();
        Assert.That(_receipts.Started.IsCompleted, Is.False);

        _bodies.Complete();
        await _receipts.Started.WaitAsync(token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_bodies.IsFinished, Is.True);
            Assert.That(_syncModeSelector.Current & ~SyncMode.FastBlockAccessLists, Is.EqualTo(SyncMode.FastReceipts));
        }

        _receipts.Complete();
        await run.WaitAsync(token);
        Assert.That(_syncModeSelector.Current, Is.EqualTo(SyncMode.None));
        Received.InOrder(() =>
        {
            _blocksDb.Tune(ITunableDb.TuneType.AggressiveHeavyWrite);
            _blocksDb.Tune(ITunableDb.TuneType.Default);
            _receiptsDb.Tune(ITunableDb.TuneType.HeavyWrite);
            _receiptsDb.Tune(ITunableDb.TuneType.Default);
        });
    }

    [Test]
    public async Task Runs_old_blocks_after_state_and_headers_that_run_together([Values] bool headersFinishLast, CancellationToken token)
    {
        TaskCompletionSource state = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource headers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _stateSyncRunner.Run(Arg.Any<CancellationToken>()).Returns(state.Task);
        _headersSyncRunner.Run(Arg.Any<CancellationToken>()).Returns(headers.Task);
        _progress.IsFastBlocksHeadersFinished().Returns(false);
        CompleteAll();

        Task run = CreateRunner().Run(token);
        _ = _stateSyncRunner.Received(1).Run(Arg.Any<CancellationToken>());
        _ = _headersSyncRunner.Received(1).Run(Arg.Any<CancellationToken>());
        (headersFinishLast ? state : headers).SetResult();
        await Task.Delay(10 * PollIntervalMs, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_bodies.Started.IsCompleted || _blockAccessLists.Started.IsCompleted, Is.False);
            SyncMode oldBlocks = SyncMode.FastBodies | SyncMode.FastReceipts | SyncMode.FastBlockAccessLists;
            Assert.That(_syncModeSelector.Current, Is.EqualTo(headersFinishLast ? oldBlocks | SyncMode.FastHeaders : oldBlocks));
        }

        (headersFinishLast ? headers : state).SetResult();
        await run.WaitAsync(token);
        Assert.That(_receipts.IsFinished && _blockAccessLists.IsFinished, Is.True);
    }

    [Test]
    public async Task Does_not_run_old_blocks_when_state_or_headers_stop_early([Values] bool headersStop, [Values] bool cancelled, CancellationToken token)
    {
        using CancellationTokenSource shutdown = CancellationTokenSource.CreateLinkedTokenSource(token);
        _progress.IsFastBlocksHeadersFinished().Returns(false);
        // Both runners return normally when cancelled.
        Task Stop() => cancelled ? shutdown.CancelAsync() : Task.FromException(new InvalidOperationException("download failed"));
        if (headersStop) _headersSyncRunner.Run(Arg.Any<CancellationToken>()).Returns(_ => Stop());
        else _stateSyncRunner.Run(Arg.Any<CancellationToken>()).Returns(_ => Stop());

        await CreateRunner().Run(shutdown.Token).WaitAsync(token);

        Assert.That(_bodies.Started.IsCompleted || _blockAccessLists.Started.IsCompleted, Is.False);
    }

    [Test]
    public async Task Starts_once_a_node_synced_from_genesis_moves_its_pivot(CancellationToken token)
    {
        _progress.SyncPivot.Returns((0UL, Keccak.Zero));
        CompleteAll();

        Task run = CreateRunner().Run(token);
        await Task.Delay(10 * PollIntervalMs, token);
        using (Assert.EnterMultipleScope())
        {
            _ = _stateSyncRunner.DidNotReceive().Run(Arg.Any<CancellationToken>());
            Assert.That(run.IsCompleted || _bodies.Started.IsCompleted, Is.False);
        }

        _progress.SyncPivot.Returns((Pivot, Keccak.Zero));
        await run.WaitAsync(token);
        Assert.That(_receipts.IsFinished, Is.True);
    }

    [Test]
    public async Task Completes_when_block_access_lists_are_finished_for_good(CancellationToken token)
    {
        _progress.IsFastBlockAccessListsFinished().Returns(true);
        CompleteAll();

        await CreateRunner().Run(token).WaitAsync(token);
    }

    [Test]
    public async Task Skips_finished_and_disabled_downloads(CancellationToken token)
    {
        _bodies.IsFinished = _receipts.IsFinished = _blockAccessLists.IsFinished = true;

        await CreateRunner(new NoopBarrierSyncFeed<BlockAccessListsSyncBatch>()).Run(token).WaitAsync(token);

        using (Assert.EnterMultipleScope())
        {
            _ = _headersSyncRunner.DidNotReceive().Run(Arg.Any<CancellationToken>());
            Assert.That(_bodies.Started.IsCompleted || _receipts.Started.IsCompleted, Is.False);
            _blocksDb.DidNotReceiveWithAnyArgs().Tune(default);
            _receiptsDb.DidNotReceiveWithAnyArgs().Tune(default);
        }
    }

    [Test]
    public async Task Does_not_run_receipts_when_bodies_stop_early([Values] bool cancelled, CancellationToken token)
    {
        using CancellationTokenSource shutdown = CancellationTokenSource.CreateLinkedTokenSource(token);
        _blockAccessLists.Complete();

        Task run = CreateRunner().Run(shutdown.Token);
        await _bodies.Started.WaitAsync(token);
        if (cancelled) await shutdown.CancelAsync();
        else _bodies.Fail(new InvalidOperationException("flush failed"));
        await run.WaitAsync(token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_receipts.Started.IsCompleted, Is.False);
            Assert.That(_syncModeSelector.Current & ~SyncMode.FastBlockAccessLists, Is.EqualTo(SyncMode.FastBodies | SyncMode.FastReceipts));
            // The databases may already be disposed on shutdown.
            _blocksDb.Received(cancelled ? 0 : 1).Tune(ITunableDb.TuneType.Default);
        }
    }

    [Test]
    public async Task Does_not_report_syncing_while_block_access_lists_wait_for_the_pivot(CancellationToken token)
    {
        _progress.IsFastBlockAccessListsFinished().Returns(true);
        _bodies.Complete();
        _receipts.Complete();

        Task run = CreateRunner().Run(token);
        await ((ISyncModeSelector)_syncModeSelector).WaitUntilMode(static mode => mode == SyncMode.None, token);
        Assert.That(run.IsCompleted, Is.False);

        _progress.IsFastBlockAccessListsFinished().Returns(false);
        await ((ISyncModeSelector)_syncModeSelector).WaitUntilMode(static mode => mode == SyncMode.FastBlockAccessLists, token);

        _blockAccessLists.Complete();
        await run.WaitAsync(token);
        Assert.That(_syncModeSelector.Current, Is.EqualTo(SyncMode.None));
    }

    private void CompleteAll()
    {
        _bodies.Complete();
        _receipts.Complete();
        _blockAccessLists.Complete();
    }

    private FastSyncRunner CreateRunner(IBarrierSyncFeed<BlockAccessListsSyncBatch>? blockAccessLists = null) => new(
        _progress,
        _stateSyncRunner,
        _headersSyncRunner,
        _bodies, CreateDispatcher(_bodies),
        _receipts, CreateDispatcher(_receipts),
        blockAccessLists ?? _blockAccessLists, CreateDispatcher(blockAccessLists ?? _blockAccessLists),
        _syncConfig,
        _blocksDb,
        _receiptsDb,
        _syncModeSelector,
        LimboLogs.Instance);

    private SimpleDispatcher<T> CreateDispatcher<T>(ISimpleSyncFeed<T> feed) where T : class => new(
        feed,
        Substitute.For<ISyncDownloader<T>>(),
        Substitute.For<IPeerAllocationStrategyFactory<T>>(),
        AllocationContexts.All,
        Substitute.For<ISyncPeerPool>(),
        _syncConfig,
        LimboLogs.Instance);

    /// <summary>Never hands out a batch: its download runs until the test completes it.</summary>
    private class TestFeed<T> : IBarrierSyncFeed<T> where T : class
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _isFinished;
        private bool _initialized;

        public Task Started => _started.Task;
        public bool IsFinished { get => _isFinished; set => _isFinished = value; }

        public void Complete() => _completed.TrySetResult();
        public void Fail(Exception exception) => _completed.TrySetException(exception);
        public void InitializeFeed() => _initialized = true;

        public async Task<T?> PrepareRequest(CancellationToken token)
        {
            if (!_initialized) throw new InvalidOperationException("The feed must be initialized first.");
            _started.TrySetResult();
            await _completed.Task.WaitAsync(token);
            _isFinished = true;
            return null;
        }

        public SyncResponseHandlingResult HandleResponse(T response, PeerInfo? peer = null) => SyncResponseHandlingResult.OK;
    }
}
