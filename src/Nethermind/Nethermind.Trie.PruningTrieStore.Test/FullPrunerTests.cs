// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Abstractions;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.FullPruning;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Db.FullPruning;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Trie.PruningTrieStore.Test;


[TestFixture(0, 1)]
[TestFixture(0, 4)]
[TestFixture(1, 1)]
[TestFixture(1, 4)]
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class FullPrunerTests(int fullPrunerMemoryBudgetMb, int degreeOfParallelism)
{
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task can_prune()
    {
        TestContext test = CreateTest();
        await test.RunFullPruning();
        test.ShouldCopyAllValues();
    }

    [MaxTime(Timeout.MaxTestTime * 2)] // this is particular long test
    [TestCase(INodeStorage.KeyScheme.Hash, INodeStorage.KeyScheme.Current, INodeStorage.KeyScheme.Hash)]
    [TestCase(INodeStorage.KeyScheme.HalfPath, INodeStorage.KeyScheme.Current, INodeStorage.KeyScheme.HalfPath)]
    [TestCase(INodeStorage.KeyScheme.Hash, INodeStorage.KeyScheme.HalfPath, INodeStorage.KeyScheme.HalfPath)]
    [TestCase(INodeStorage.KeyScheme.HalfPath, INodeStorage.KeyScheme.Hash, INodeStorage.KeyScheme.HalfPath)]
    public async Task can_prune_and_switch_key_scheme(INodeStorage.KeyScheme currentKeyScheme, INodeStorage.KeyScheme newKeyScheme, INodeStorage.KeyScheme expectedNewScheme)
    {
        TestContext test = new(
            true,
            false,
            FullPruningCompletionBehavior.None,
            fullPrunerMemoryBudgetMb,
            degreeOfParallelism,
            currentKeyScheme: currentKeyScheme,
            preferredKeyScheme: newKeyScheme);

        Assert.That(test.NodeStorage.Scheme, Is.EqualTo(currentKeyScheme));
        await test.RunFullPruning();
        test.ShouldCopyAllValuesWhenVisitingTrie();
        Assert.That(test.NodeStorage.Scheme, Is.EqualTo(expectedNewScheme));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task pruning_deletes_old_db_on_success()
    {
        TestContext test = CreateTest(clearPrunedDb: true);
        await test.RunFullPruning();
        Assert.That(test.TrieDb.Count, Is.EqualTo(0));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task pruning_keeps_old_db_on_fail()
    {
        TestContext test = CreateTest(false);
        int count = test.TrieDb.Count;
        await test.RunFullPruning();
        Assert.That(test.TrieDb.Count, Is.EqualTo(count));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task pruning_deletes_new_db_on_fail()
    {
        TestContext test = CreateTest(false);
        await test.RunFullPruning();
        Assert.That(test.CopyDb.Count, Is.EqualTo(0));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task pruning_keeps_new_db_on_success()
    {
        TestContext test = CreateTest();
        int count = test.TrieDb.Count;
        await test.RunFullPruning();
        Assert.That(test.CopyDb.Count, Is.EqualTo(count));
    }

    [Test, NonParallelizable, MaxTime(Timeout.MaxTestTime)]
    public async Task records_duration_and_count_on_success()
    {
        long countBefore = Nethermind.Db.Metrics.FullPruningCount;
        // Seed a sentinel so the assertion proves RecordPruningMetrics actually wrote the duration
        // (a sub-second test prune truncates to 0, which would otherwise be indistinguishable from unset).
        Nethermind.Db.Metrics.FullPruningLastDurationSeconds = -1;
        TestContext test = CreateTest();
        await test.RunFullPruning();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Nethermind.Db.Metrics.FullPruningCount, Is.EqualTo(countBefore + 1));
            Assert.That(Nethermind.Db.Metrics.FullPruningLastDurationSeconds, Is.GreaterThanOrEqualTo(0));
        }
    }

    [Test, NonParallelizable, MaxTime(Timeout.MaxTestTime)]
    public async Task does_not_record_count_on_unsuccessful_pruning()
    {
        long countBefore = Nethermind.Db.Metrics.FullPruningCount;
        TestContext test = CreateTest(successfulPruning: false);
        await test.RunFullPruning();
        Assert.That(Nethermind.Db.Metrics.FullPruningCount, Is.EqualTo(countBefore));
    }

    [MaxTime(Timeout.MaxTestTime)]
    [TestCase(true, FullPruningCompletionBehavior.None, false)]
    [TestCase(true, FullPruningCompletionBehavior.ShutdownOnSuccess, true)]
    [TestCase(true, FullPruningCompletionBehavior.AlwaysShutdown, true)]
    [TestCase(false, FullPruningCompletionBehavior.None, false)]
    [TestCase(false, FullPruningCompletionBehavior.ShutdownOnSuccess, false)]
    [TestCase(false, FullPruningCompletionBehavior.AlwaysShutdown, true)]
    public async Task pruning_shuts_down_node(bool success, FullPruningCompletionBehavior behavior, bool expectedShutdown)
    {
        TestContext test = CreateTest(successfulPruning: success, completionBehavior: behavior);
        TaskCompletionSource exitCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        test.ProcessExitSource.When(s => s.Exit(Arg.Any<int>())).Do(_ => exitCalled.TrySetResult());

        await test.RunFullPruning();

        if (expectedShutdown)
        {
            await exitCalled.Task.WaitAsync(TimeSpan.FromSeconds(30));
            test.ProcessExitSource.Received(1).Exit(ExitCodes.Ok);
        }
        else
        {
            test.ProcessExitSource.DidNotReceiveWithAnyArgs().Exit(ExitCodes.Ok);
        }
    }

    [MaxTime(Timeout.MaxTestTime)]
    [TestCase(false, PruningStatus.Starting, 0, TestName = "available_space_check_disabled_skips_the_probe_and_starts_pruning_despite_low_space")]
    [TestCase(true, PruningStatus.NotEnoughDiskSpace, 1, TestName = "available_space_check_enabled_probes_and_blocks_pruning_on_low_space")]
    public async Task available_space_check_enabled_controls_whether_disk_space_is_probed(bool availableSpaceCheckEnabled, PruningStatus expectedStatus, int expectedWarnings)
    {
        IChainEstimations chainEstimations = Substitute.For<IChainEstimations>();
        chainEstimations.PruningSize.Returns(1000L);
        TestLogger logger = new();

        TestContext test = new(
            true,
            false,
            FullPruningCompletionBehavior.None,
            fullPrunerMemoryBudgetMb,
            degreeOfParallelism,
            availableSpaceCheckEnabled: availableSpaceCheckEnabled,
            chainEstimations: chainEstimations,
            logManager: new OneLoggerLogManager(new(logger)));
        test.DriveInfo.AvailableFreeSpace.Returns(500L); // below the 1300-byte requirement (1000 * 130 / 100)

        PruningTriggerEventArgs? capturedArgs = null;
        test.PruningTrigger.Prune += (_, e) => capturedArgs = e;

        if (availableSpaceCheckEnabled)
        {
            test.TriggerPruningViaEvent();
        }
        else
        {
            // Skipping the probe actually starts pruning, so run it to the end: an abandoned run
            // parks on WaitForMainChainChange forever, keeping the databases and the logger alive.
            await test.RunFullPruning();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capturedArgs!.Status, Is.EqualTo(expectedStatus));
            Assert.That(logger.LogList, Has.Exactly(expectedWarnings).Contains("Not enough disk space to run full pruning"), "disk space warning");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task pruning_canceled_at_shutdown_is_not_logged_as_an_error()
    {
        TestLogger logger = new() { IsWarn = false, IsDebug = false, IsTrace = false };
        TestContext test = new(
            true,
            fullScanMemoryBudgetMb: fullPrunerMemoryBudgetMb,
            degreeOfParallelism: degreeOfParallelism,
            logManager: new OneLoggerLogManager(new(logger)));
        using CancellationTokenSource processExit = new();
        test.ProcessExitSource.Token.Returns(processExit.Token);

        // Without new blocks the run parks waiting for the main chain, as it does at shutdown on an idle node.
        test.TriggerPruningViaEvent();
        Assert.That(() => test.FullPruningDb.Context, Is.Not.Null.After(Timeout.MaxTestTime, 1));
        await processExit.CancelAsync();

        Task disposed = test.FullPruningDb.Context.DisposeEvent.Task;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await Task.WhenAny(disposed, Task.Delay(Timeout.MaxWaitTime * 5)), Is.SameAs(disposed), "pruning did not stop");
            Assert.That(logger.LogList, Has.Exactly(1).Contains("Full pruning canceled."), "cancellation info");
            Assert.That(logger.LogList, Has.None.Contains("full pruning failed"), "error");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task pruning_canceled_while_running_is_logged_as_an_error()
    {
        TestLogger logger = new() { IsInfo = false, IsWarn = false, IsDebug = false, IsTrace = false };
        TestContext test = new(
            true,
            fullScanMemoryBudgetMb: fullPrunerMemoryBudgetMb,
            degreeOfParallelism: degreeOfParallelism,
            logManager: new OneLoggerLogManager(new(logger)));
        using CancellationTokenSource processExit = new();
        test.ProcessExitSource.Token.Returns(processExit.Token);
        // A cancellation raised inside the run while the process keeps running is a failure, not a shutdown:
        // the first read lets the run pass the persisted-state wait, the next one fails inside the run itself.
        int reads = 0;
        test.StateBoundary.BestPersistedState.Returns(_ => Interlocked.Increment(ref reads) == 1 ? (ulong?)1 : throw new TaskCanceledException());

        test.TriggerPruningViaEvent();
        Assert.That(() => test.FullPruningDb.Context, Is.Not.Null.After(Timeout.MaxTestTime, 1));
        Task disposed = test.FullPruningDb.Context.DisposeEvent.Task;
        Task deadline = Task.Delay(Timeout.MaxWaitTime * 5);
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).TestObject;
        while (!disposed.IsCompleted && !deadline.IsCompleted)
        {
            test.BlockTree.OnUpdateMainChain += Raise.EventWith(new OnUpdateMainChainArgs([header], true));
            await Task.WhenAny(disposed, Task.Delay(1));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(disposed.IsCompleted, Is.True, "pruning did not stop");
            Assert.That(processExit.IsCancellationRequested, Is.False);
            Assert.That(logger.LogList, Has.Exactly(1).Contains("full pruning failed"), "error");
            Assert.That(logger.LogList, Has.None.Contains("Full pruning canceled."), "cancellation info");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void pruning_reports_an_error_when_the_copy_cannot_be_created()
    {
        TestLogger logger = new();
        TestContext test = new(
            true,
            false,
            FullPruningCompletionBehavior.None,
            fullPrunerMemoryBudgetMb,
            degreeOfParallelism,
            availableSpaceCheckEnabled: false,
            logManager: new OneLoggerLogManager(new(logger)),
            failCopyCreation: true);
        PruningTriggerEventArgs? capturedArgs = null;
        test.PruningTrigger.Prune += (_, e) => capturedArgs = e;

        test.TriggerPruningViaEvent();

        Assert.That(() => logger.LogList, Has.Some.Contains("full pruning failed to start").After(Timeout.MaxTestTime, 10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(capturedArgs!.Status, Is.EqualTo(PruningStatus.Starting));
            Assert.That(test.FullPruningDb.CanStartPruning, Is.True);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task pruning_fails_without_committing_when_a_node_is_missing()
    {
        TestContext test = new(
            true,
            false,
            FullPruningCompletionBehavior.None,
            fullPrunerMemoryBudgetMb,
            degreeOfParallelism,
            currentKeyScheme: INodeStorage.KeyScheme.Hash);
        test.RemoveStateRootChild(8);

        TestFullPruningDb.TestPruningContext context = await test.WaitForPruningStart();
        bool ended = await test.WaitForPruningContextDisposal(context);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ended, Is.True, "the copy neither finished nor failed");
            Assert.That(context.WaitForFinish.Task.IsCompleted, Is.False, "a copy with a missing node was committed");
            Assert.That(test.FullPruningDb.CanStartPruning, Is.True);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task can_not_start_pruning_when_other_is_in_progress()
    {
        TestContext test = CreateTest();
        Assert.That(test.FullPruningDb.CanStartPruning, Is.True);

        test.TriggerPruningViaEvent();
        TestFullPruningDb.TestPruningContext pruningContext = await test.WaitForPruningStart();
        Assert.That(test.FullPruningDb.CanStartPruning, Is.False);
        await test.WaitForPruningEnd(pruningContext);

        Assert.That(test.FullPruningDb.CanStartPruning, Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task should_not_start_multiple_pruning()
    {
        TestContext test = CreateTest();
        test.TriggerPruningViaEvent();
        TestFullPruningDb.TestPruningContext ctx = await test.WaitForPruningStart();
        test.TriggerPruningViaEvent();
        await test.WaitForPruningEnd(ctx);
        Assert.That(test.FullPruningDb.PruningStarted, Is.EqualTo(1));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task should_duplicate_writes_while_pruning()
    {
        TestContext test = CreateTest();
        TestFullPruningDb.TestPruningContext ctx = await test.WaitForPruningStart();
        byte[] key = { 1, 2, 3 };
        test.FullPruningDb[key] = key;

#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
        Assert.That(await test.WaitForPruningEnd(ctx), Is.True);
#pragma warning restore NUnit2045
        Assert.That(test.FullPruningDb[key], Is.EqualTo(key));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task should_duplicate_writes_to_batches_while_pruning()
    {
        TestContext test = CreateTest();
        byte[] key = { 0, 1, 2 };
        TestFullPruningDb.TestPruningContext context = await test.WaitForPruningStart();

        using (IWriteBatch writeBatch = test.FullPruningDb.StartWriteBatch())
        {
            writeBatch[key] = key;
        }

        await test.WaitForPruningEnd(context);

        Assert.That(test.FullPruningDb[key], Is.EqualTo(key));
    }

    private TestContext CreateTest(
        bool successfulPruning = true,
        bool clearPrunedDb = false,
        FullPruningCompletionBehavior completionBehavior = FullPruningCompletionBehavior.None) =>
        new(
            successfulPruning,
            clearPrunedDb,
            completionBehavior,
            fullPrunerMemoryBudgetMb,
            degreeOfParallelism);

    private class TestContext
    {
        private readonly bool _clearPrunedDb;
        private readonly Hash256 _stateRoot;
        private readonly INodeStorage _trieDbNodeStorage;
        private ulong _head;
        public TestFullPruningDb FullPruningDb { get; }
        public IPruningTrigger PruningTrigger { get; } = Substitute.For<IPruningTrigger>();
        public IBlockTree BlockTree { get; } = Substitute.For<IBlockTree>();
        public IStateBoundary StateBoundary { get; } = Substitute.For<IStateBoundary>();
        public IStateReader StateReader { get; }
        public FullPruner Pruner { get; }
        public MemDb TrieDb { get; }
        public INodeStorage NodeStorage { get; }
        public TestMemDb CopyDb { get; }
        public IDriveInfo DriveInfo { get; set; } = Substitute.For<IDriveInfo>();
        public IChainEstimations _chainEstimations = ChainSizes.UnknownChain.Instance;

        public IProcessExitSource ProcessExitSource { get; } = Substitute.For<IProcessExitSource>();

        public TestContext(
            bool successfulPruning,
            bool clearPrunedDb = false,
            FullPruningCompletionBehavior completionBehavior = FullPruningCompletionBehavior.None,
            int fullScanMemoryBudgetMb = 0,
            int degreeOfParallelism = 0,
            INodeStorage.KeyScheme currentKeyScheme = INodeStorage.KeyScheme.HalfPath,
            INodeStorage.KeyScheme preferredKeyScheme = INodeStorage.KeyScheme.Current,
            bool availableSpaceCheckEnabled = true,
            IChainEstimations? chainEstimations = null,
            ILogManager? logManager = null,
            bool failCopyCreation = false)
        {
            BlockTree.OnUpdateMainChain += (_, e) => _head = e.Headers[^1].Number;
            _clearPrunedDb = clearPrunedDb;
            TrieDb = new TestMemDb();
            CopyDb = new TestMemDb();
            IDbFactory dbFactory = Substitute.For<IDbFactory>();
            if (failCopyCreation)
            {
                dbFactory.CreateDb(Arg.Any<DbSettings>()).Returns(_ => TrieDb, static _ => throw new IOException("The old copy could not be deleted."));
            }
            else
            {
                dbFactory.CreateDb(Arg.Any<DbSettings>()).Returns(TrieDb, CopyDb);
            }

            _trieDbNodeStorage = new NodeStorageFactory(currentKeyScheme, LimboLogs.Instance).WrapKeyValueStore(TrieDb);
            PatriciaTree trie = Build.A.Trie(_trieDbNodeStorage).WithAccountsByIndex(0, 100).TestObject;
            _stateRoot = trie.RootHash;
            FullPruningDb = new TestFullPruningDb(new DbSettings("test", "test"), dbFactory, successfulPruning, clearPrunedDb);
            NodeStorageFactory nodeStorageFactory = new(preferredKeyScheme, LimboLogs.Instance);
            nodeStorageFactory.DetectCurrentKeySchemeFrom(TrieDb);
            NodeStorage = nodeStorageFactory.WrapKeyValueStore(FullPruningDb);

            TestRawTrieStore trieStore = TestTrieStoreFactory.Build(NodeStorage, LimboLogs.Instance);
            StateReader = new StateReader(trieStore, new TestMemDb(), LimboLogs.Instance);

            Pruner = new(
                FullPruningDb,
                nodeStorageFactory,
                NodeStorage,
                PruningTrigger,
                new PruningConfig()
                {
                    FullPruningMaxDegreeOfParallelism = degreeOfParallelism,
                    FullPruningMemoryBudgetMb = fullScanMemoryBudgetMb,
                    FullPruningCompletionBehavior = completionBehavior,
                    AvailableSpaceCheckEnabled = availableSpaceCheckEnabled
                },
                BlockTree,
                Substitute.For<IStateBoundaryWriter>(),
                StateBoundary,
                StateReader,
                ProcessExitSource,
                chainEstimations ?? _chainEstimations,
                DriveInfo,
                trieStore,
                logManager ?? LimboLogs.Instance);
        }

        public async Task RunFullPruning()
        {
            TestFullPruningDb.TestPruningContext ctx = await WaitForPruningStart();
            await WaitForPruningEnd(ctx);
        }

        public void TriggerPruningViaEvent() =>
            PruningTrigger.Prune += Raise.Event<EventHandler<PruningTriggerEventArgs>>();

        public async Task<bool> WaitForPruningEnd(TestFullPruningDb.TestPruningContext context)
        {
            while (await Task.WhenAny(context.WaitForFinish.Task, Task.Delay(1)) != context.WaitForFinish.Task)
            {
                AddBlocks(1);
            }
            AddBlocks(1);
            return await Task.WhenAny(context.DisposeEvent.Task, Task.Delay(Timeout.MaxWaitTime * 5)) == context.DisposeEvent.Task;
        }

        public async Task<bool> WaitForPruningContextDisposal(TestFullPruningDb.TestPruningContext context)
        {
            Task deadline = Task.Delay(Timeout.MaxWaitTime * 10);
            while (!context.DisposeEvent.Task.IsCompleted && !deadline.IsCompleted)
            {
                AddBlocks(1);
                await Task.WhenAny(context.DisposeEvent.Task, Task.Delay(1));
            }

            return context.DisposeEvent.Task.IsCompleted;
        }

        public void RemoveStateRootChild(int nibble)
        {
            TrieNode root = new(NodeType.Unknown, TrieDb.Get(_stateRoot.Bytes));
            TrieDb.Remove(root.GetChildHash(nibble)!.Bytes);
        }

        public async Task<TestFullPruningDb.TestPruningContext> WaitForPruningStart()
        {
            TriggerPruningViaEvent();
            using CancellationTokenSource cts = new();
            Task addBlockTasks = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    AddBlocks(1);
                }
            });

            try
            {
                Assert.That(() => FullPruningDb.Context, Is.Not.Null.After(Timeout.MaxTestTime, 1));
            }
            finally
            {
                await cts.CancelAsync();
                await addBlockTasks;
            }

            TestFullPruningDb.TestPruningContext context = FullPruningDb.Context;
            return context;
        }

        public void AddBlocks(long count)
        {
            for (int i = 0; i < count; i++)
            {
                ulong number = _head + 1ul;
                StateBoundary.BestPersistedState.Returns(_head);
                Block head = Build.A.Block.WithStateRoot(_stateRoot).WithNumber(number).TestObject;
                BlockTree.Head.Returns(head);
                BlockTree.FindHeader(number).Returns(head.Header);
                BlockTree.OnUpdateMainChain += Raise.EventWith(new OnUpdateMainChainArgs(new List<BlockHeader>() { head.Header }, true));
                Thread.Sleep(1); // Need to add a little sleep as the wait for event in full pruner is async.
            }
        }

        public void ShouldCopyAllValuesWhenVisitingTrie()
        {
            PatriciaTree trie = new(new RawScopedTrieStore(_trieDbNodeStorage), LimboLogs.Instance);
            TrieCopiedNodeVisitor visitor = new(new NodeStorage(CopyDb));
            trie.Accept(visitor, BlockTree.Head!.StateRoot!);
        }

        public void ShouldCopyAllValues()
        {
            foreach (KeyValuePair<byte[], byte[]> keyValuePair in TrieDb.GetAll())
            {
                Assert.That(CopyDb[keyValuePair.Key], Is.EqualTo(keyValuePair.Value));
                CopyDb.KeyWasWrittenWithFlags(keyValuePair.Key, WriteFlags.LowPriority | WriteFlags.DisableWAL);
            }
        }
    }

    private class TestFullPruningDb(DbSettings settings, IDbFactory dbFactory, bool successfulPruning, bool clearPrunedDb = false) : FullPruningDb(settings, dbFactory)
    {
        private readonly bool _successfulPruning = successfulPruning;
        private readonly bool _clearPrunedDb = clearPrunedDb;

        public TestPruningContext Context { get; set; } = null!;
        public new int PruningStarted { get; private set; }
        public ManualResetEvent WaitForClearDb { get; } = new(false);

        protected override void ClearOldDb(IDb oldDb)
        {
            if (_clearPrunedDb)
            {
                base.ClearOldDb(oldDb);
                WaitForClearDb.Set();
            }
        }

        public override bool TryStartPruning(bool duplicateReads, [NotNullWhen(true)] out IPruningContext? context)
        {
            if (base.TryStartPruning(duplicateReads, out context))
            {
                context = Context = new TestPruningContext(context, _successfulPruning);
                PruningStarted++;
                return true;
            }
            return false;
        }

        internal class TestPruningContext(IPruningContext context, bool successfulPruning) : IPruningContext
        {
            private readonly IPruningContext _context = context;
            private readonly bool _successfulPruning = successfulPruning;

            public TaskCompletionSource DisposeEvent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource WaitForFinish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Dispose()
            {
                _context.Dispose();
                DisposeEvent.TrySetResult();
                CancellationTokenSource.Dispose();
            }

            public byte[]? this[ReadOnlySpan<byte> key]
            {
                get => _context[key];
                set => _context[key] = value;
            }

            public IWriteBatch StartWriteBatch() => _context.StartWriteBatch();

            public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) => _context.Set(key, value, flags);

            public byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => _context.Get(key, flags);

            public void Commit()
            {
                WaitForFinish.TrySetResult();
                if (_successfulPruning)
                {
                    _context.Commit();
                }
            }

            public void MarkStart() => _context.MarkStart();

            public CancellationTokenSource CancellationTokenSource { get; } = new();
        }
    }

    class TrieCopiedNodeVisitor(INodeStorage nodeStorage) : ITreeVisitor<TreePathContextWithStorage>
    {
        private readonly INodeStorage _nodeStorageToCompareTo = nodeStorage;

        private void CheckNode(Hash256? storage, in TreePath path, TrieNode node) =>
            Assert.That(_nodeStorageToCompareTo.KeyExists(storage, path, node.Keccak), Is.True);

        public bool IsFullDbScan => true;
        public bool ShouldVisit(in TreePathContextWithStorage ctx, in ValueHash256 nextNode) => true;

        public void VisitTree(in TreePathContextWithStorage ctx, in ValueHash256 rootHash)
        {
        }

        public void VisitMissingNode(in TreePathContextWithStorage ctx, in ValueHash256 nodeHash) =>
            Assert.Fail($"Missing trie node {nodeHash} at {ctx.Path}.");

        public void VisitBranch(in TreePathContextWithStorage ctx, TrieNode node) =>
            CheckNode(ctx.Storage, ctx.Path, node);

        public void VisitExtension(in TreePathContextWithStorage ctx, TrieNode node) =>
            CheckNode(ctx.Storage, ctx.Path, node);

        public void VisitLeaf(in TreePathContextWithStorage ctx, TrieNode node) => CheckNode(ctx.Storage, ctx.Path, node);

        public void VisitAccount(in TreePathContextWithStorage ctx, TrieNode node, in AccountStruct account)
        {
        }
    }
}
