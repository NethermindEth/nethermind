// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.History;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.PersistedSnapshots;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test;

[TestFixture]
public class FlatDbManagerTests
{
    private IResourcePool _resourcePool = null!;
    private IProcessExitSource _processExitSource = null!;
    private ISnapshotCompactor _snapshotCompactor = null!;
    private ISnapshotRepository _snapshotRepository = null!;
    private IPersistenceManager _persistenceManager = null!;
    private IPersistedSnapshotLoader _persistedSnapshotLoader = null!;
    private IFlatDbConfig _config = null!;
    private IBlocksConfig _blocksConfig = null!;
    private CancellationTokenSource _cts = null!;
    private INodeRecordBuffer _buffer = null!;

    private const long HistoryBarrier = 100;
    private static readonly Address HistoryAddr = new("0x0000000000000000000000000000000000000abc");
    private static readonly UInt256 HistorySlot = 7;

    private SnapshotableMemColumnsDb<FlatDbColumns> _historyDb = null!;
    private SnapshotableMemColumnsDb<FlatHistoryColumns> _historyColumns = null!;
    private HistoryReader _historyReader = null!;
    private HistoryStore _accountStore = null!;
    private HistoryStore _storageStore = null!;

    [SetUp]
    public void SetUp()
    {
        _resourcePool = Substitute.For<IResourcePool>();
        _cts = new CancellationTokenSource();
        _buffer = FlatTestHelpers.NewTestBuffer();
        _processExitSource = Substitute.For<IProcessExitSource>();
        _processExitSource.Token.Returns(_cts.Token);
        _snapshotCompactor = Substitute.For<ISnapshotCompactor>();
        _snapshotRepository = Substitute.For<ISnapshotRepository>();
        _persistenceManager = Substitute.For<IPersistenceManager>();
        _persistedSnapshotLoader = Substitute.For<IPersistedSnapshotLoader>();
        _config = new FlatDbConfig { CompactSize = 16, MaxInFlightCompactJob = 4, InlineCompaction = true };
        _blocksConfig = Substitute.For<IBlocksConfig>();
        _blocksConfig.SecondsPerSlot.Returns(12UL);

        _historyDb = new SnapshotableMemColumnsDb<FlatDbColumns>();
        _historyColumns = new SnapshotableMemColumnsDb<FlatHistoryColumns>();
        HistoryAvailability availability = new(_historyColumns.GetColumnDb(FlatHistoryColumns.AvailableBlocks));
        HistoryRowFormat rowFormat = HistoryRowFormat.Resolve(availability, _config);
        _historyReader = new HistoryReader(_historyDb, _historyColumns, availability, rowFormat, LimboLogs.Instance);
        _accountStore = new HistoryStore(_historyColumns.GetColumnDb(FlatHistoryColumns.AccountHistory), LimboLogs.Instance.GetClassLogger<HistoryStore>());
        _storageStore = new HistoryStore(_historyColumns.GetColumnDb(FlatHistoryColumns.StorageHistory), LimboLogs.Instance.GetClassLogger<HistoryStore>());
    }

    [TearDown]
    public void TearDown()
    {
        _persistedSnapshotLoader.Dispose();
        _cts.Cancel();
        _cts.Dispose();
        _historyDb.Dispose();
        _historyColumns.Dispose();
        _buffer.Dispose();
    }

    private FlatDbManager CreateManager(ILogManager? logManager = null) => new(
        _resourcePool,
        _processExitSource,
        _buffer,
        _snapshotCompactor,
        _snapshotRepository,
        _persistenceManager,
        _persistedSnapshotLoader,
        _config,
        _blocksConfig,
        logManager ?? LimboLogs.Instance,
        enableDetailedMetrics: false);

    private static StateId CreateStateId(ulong blockNumber, byte rootByte = 0)
    {
        byte[] bytes = new byte[32];
        bytes[0] = rootByte;
        return new StateId(blockNumber, new ValueHash256(bytes));
    }

    private (FlatDbManager Manager, StateId SnapshotTo) CreateManagerWithQueuedSnapshot(
        bool processExitAlreadyCancelled = false)
    {
        _config = new FlatDbConfig { CompactSize = 16, MaxInFlightCompactJob = 4, InlineCompaction = false };
        StateId snapshotFrom = CreateStateId(10);
        StateId snapshotTo = CreateStateId(11);
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(5));
        _snapshotRepository.TryAdd(Arg.Any<Snapshot>(), SnapshotTier.InMemoryBase).Returns(true);
        _persistenceManager.AddToPersistence(snapshotTo).Returns(Task.CompletedTask);

        if (processExitAlreadyCancelled) _cts.Cancel();

        ResourcePool realResourcePool = new(_config);
        Snapshot snapshot = realResourcePool.CreateSnapshot(
            snapshotFrom, snapshotTo, ResourcePool.Usage.MainBlockProcessing);
        TransientResource transientResource = realResourcePool.GetCachedResource(ResourcePool.Usage.MainBlockProcessing);

        FlatDbManager manager = CreateManager();
        manager.AddSnapshot(snapshot, transientResource);
        return (manager, snapshotTo);
    }

    [Test]
    public async Task HasStateForBlock_FoundInRepository_ReturnsTrue()
    {
        StateId stateId = CreateStateId(10);
        _snapshotRepository.HasState(stateId).Returns(true);
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(5));

        await using FlatDbManager manager = CreateManager();
        bool result = manager.HasStateForBlock(stateId);

        Assert.That(result, Is.True);
    }

    [Test]
    public async Task HasStateForBlock_FoundInPersistence_ReturnsTrue()
    {
        StateId stateId = CreateStateId(10);
        _snapshotRepository.HasState(stateId).Returns(false);
        _persistenceManager.GetCurrentPersistedStateId().Returns(stateId);

        await using FlatDbManager manager = CreateManager();
        bool result = manager.HasStateForBlock(stateId);

        Assert.That(result, Is.True);
    }

    [Test]
    public async Task HasStateForBlock_NotFound_ReturnsFalse()
    {
        StateId stateId = CreateStateId(10);
        _snapshotRepository.HasState(stateId).Returns(false);
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(5));

        await using FlatDbManager manager = CreateManager();
        bool result = manager.HasStateForBlock(stateId);

        Assert.That(result, Is.False);
    }

    // The compacted snapshots only shorten reads, so a start that cannot write them goes on with the reloaded ones.
    [Test]
    public async Task Constructor_starts_when_compacting_the_reloaded_snapshots_fails(
        [Values(typeof(InvalidOperationException), typeof(OperationCanceledException))] Type failure,
        [Values] bool stopping)
    {
        _persistenceManager.CompactReloadedSnapshots(Arg.Any<CancellationToken>()).Returns(_ => throw (Exception)Activator.CreateInstance(failure)!);
        if (stopping) _cts.Cancel();
        TestLogger logger = new();

        await using FlatDbManager manager = CreateManager(new OneLoggerLogManager(new ILogger(logger)));

        Received.InOrder(() =>
        {
            _persistedSnapshotLoader.Load();
            _persistenceManager.CompactReloadedSnapshots(_cts.Token);
        });
        // A cancellation during a stop is quiet; any other failure, a cancellation without a stop included, is an Error.
        Assert.That(logger.LogList.Exists(static line => line.StartsWith("Could not compact", StringComparison.Ordinal)),
            Is.EqualTo(!(stopping && failure == typeof(OperationCanceledException))));
    }

    // Regression: flushing on dispose persisted the unfinalized tail as the single RocksDB state, so a
    // reorg below the pre-shutdown head could never be served after a restart.
    [Test]
    public async Task DisposeAsync_DoesNotFlushToPersistence()
    {
        (FlatDbManager manager, _) = CreateManagerWithQueuedSnapshot();

        await manager.DisposeAsync();

        _persistenceManager.DidNotReceive().FlushToPersistence(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DisposeAsync_KeepsTheInMemoryTailAfterDrainingPersistence([Values] bool processExitAlreadyCancelled, [Values] bool conversionThrows)
    {
        (FlatDbManager manager, StateId snapshotTo) = CreateManagerWithQueuedSnapshot(processExitAlreadyCancelled);
        if (conversionThrows) _persistenceManager.PersistInMemoryTailForShutdown(Arg.Any<CancellationToken>()).Returns(_ => throw new InvalidOperationException("disk full"));

        await Assert.ThatAsync(async () => await manager.DisposeAsync(), Throws.Nothing, "the conversion is an optimisation and must not fail shutdown");

        Received.InOrder(() =>
        {
            _ = _persistenceManager.AddToPersistence(snapshotTo);
            _persistenceManager.PersistInMemoryTailForShutdown(Arg.Is<CancellationToken>(t => t.CanBeCanceled));
        });
    }

    [Test]
    public async Task AddSnapshot_QueuedCompactionAndPersistence_AreDrainedOnDispose(
        [Values] bool processExitAlreadyCancelled)
    {
        (FlatDbManager manager, StateId snapshotTo) =
            CreateManagerWithQueuedSnapshot(processExitAlreadyCancelled);

        await manager.DisposeAsync();

        _snapshotRepository.Received(1).AddStateId(snapshotTo);
        await _persistenceManager.Received(1).AddToPersistence(snapshotTo);
        Received.InOrder(() =>
        {
            _snapshotRepository.AddStateId(snapshotTo);
            _ = _persistenceManager.AddToPersistence(snapshotTo);
        });
    }

    [Test]
    public async Task AddSnapshot_BlockBelowPersistedState_ReturnsEarlyAndLogsWarning()
    {
        StateId persistedStateId = CreateStateId(100);
        _persistenceManager.GetCurrentPersistedStateId().Returns(persistedStateId);

        ResourcePool realResourcePool = new(_config);
        StateId snapshotFrom = CreateStateId(50);
        StateId snapshotTo = CreateStateId(51);
        Snapshot snapshot = realResourcePool.CreateSnapshot(snapshotFrom, snapshotTo, ResourcePool.Usage.MainBlockProcessing);
        TransientResource transientResource = realResourcePool.GetCachedResource(ResourcePool.Usage.MainBlockProcessing);

        await using FlatDbManager manager = CreateManager();
        manager.AddSnapshot(snapshot, transientResource);

        _snapshotRepository.DidNotReceive().TryAdd(Arg.Any<Snapshot>(), SnapshotTier.InMemoryBase);
        _snapshotRepository.DidNotReceive().SetLastCommittedStateId(Arg.Any<StateId>());
    }

    [Test]
    public async Task AddSnapshot_ValidSnapshot_AddsToRepository()
    {
        StateId persistedStateId = CreateStateId(5);
        _persistenceManager.GetCurrentPersistedStateId().Returns(persistedStateId);
        _snapshotRepository.TryAdd(Arg.Any<Snapshot>(), SnapshotTier.InMemoryBase).Returns(true);

        ResourcePool realResourcePool = new(_config);
        StateId snapshotFrom = CreateStateId(10);
        StateId snapshotTo = CreateStateId(11);
        Snapshot snapshot = realResourcePool.CreateSnapshot(snapshotFrom, snapshotTo, ResourcePool.Usage.MainBlockProcessing);
        TransientResource transientResource = realResourcePool.GetCachedResource(ResourcePool.Usage.MainBlockProcessing);

        await using FlatDbManager manager = CreateManager();
        manager.AddSnapshot(snapshot, transientResource);

        _snapshotRepository.Received(1).TryAdd(snapshot, SnapshotTier.InMemoryBase);
        _snapshotRepository.Received(1).SetLastCommittedStateId(snapshotTo);
    }

    [Test]
    public async Task Concurrent_gathers_lease_the_published_bundle_and_release_the_losing_reader()
    {
        StateId head = CreateStateId(10);
        IPersistence.IPersistenceReader firstReader = Substitute.For<IPersistence.IPersistenceReader>();
        IPersistence.IPersistenceReader secondReader = Substitute.For<IPersistence.IPersistenceReader>();
        StateId persisted = CreateStateId(8);
        firstReader.CurrentState.Returns(persisted);
        secondReader.CurrentState.Returns(persisted);
        _persistenceManager.LeaseReader().Returns(firstReader, secondReader);
        ResourcePool pool = new(_config);
        await using FlatDbManager manager = CreateManager();
        bool publishDuringAssembly = true;
        _snapshotRepository.AssembleSnapshots(head, persisted, Arg.Any<int>()).Returns(_ =>
        {
            if (publishDuringAssembly)
            {
                publishDuringAssembly = false;
                using ReadOnlySnapshotBundle winner = manager.GatherReadOnlySnapshotBundle(head);
            }
            SnapshotPooledList layers =
            [
                with(2),
                pool.CreateSnapshot(persisted, CreateStateId(9), ResourcePool.Usage.MainBlockProcessing),
                pool.CreateSnapshot(CreateStateId(9), head, ResourcePool.Usage.MainBlockProcessing)
            ];
            return new AssembledSnapshotResult(layers, PersistedSnapshotList.Empty());
        });

        using ReadOnlySnapshotBundle first = manager.GatherReadOnlySnapshotBundle(head);
        using ReadOnlySnapshotBundle cached = manager.GatherReadOnlySnapshotBundle(head);
        Assert.That(first, Is.SameAs(cached));
        firstReader.Received(1).Dispose();
        secondReader.DidNotReceive().Dispose();
    }

    [Test]
    public void Publish_keeps_the_candidate_when_the_published_bundle_was_released()
    {
        StateId head = CreateStateId(10);
        ReadOnlySnapshotBundle published = new(new SnapshotPooledList(0), Substitute.For<IPersistence.IPersistenceReader>(), false, PersistedSnapshotStack.Empty(), bufferPin: null);
        published.Dispose();
        ConcurrentDictionary<StateId, ReadOnlySnapshotBundle> cache = new() { [head] = published };
        IPersistence.IPersistenceReader candidateReader = Substitute.For<IPersistence.IPersistenceReader>();
        ReadOnlySnapshotBundle candidate = new(new SnapshotPooledList(0), candidateReader, false, PersistedSnapshotStack.Empty(), bufferPin: null);

        ReadOnlySnapshotBundle result = FlatDbManager.PublishReadOnlyBundle(cache, head, candidate);

        Assert.That(result, Is.SameAs(candidate));
        candidateReader.DidNotReceive().Dispose();
        result.Dispose();
        candidateReader.Received(1).Dispose();
    }

    [Test]
    public async Task GatherReadOnlySnapshotBundle_CacheClearedPeriodically()
    {
        StateId stateId = CreateStateId(10);

        IPersistence.IPersistenceReader mockReader = Substitute.For<IPersistence.IPersistenceReader>();
        mockReader.CurrentState.Returns(stateId);

        _persistenceManager.LeaseReader().Returns(mockReader);
        _snapshotRepository.AssembleSnapshots(stateId, stateId, Arg.Any<int>())
            .Returns(new AssembledSnapshotResult(new SnapshotPooledList(0), PersistedSnapshotList.Empty()));

        await using FlatDbManager manager = CreateManager();

        // First call populates the cache
        using (ReadOnlySnapshotBundle bundle1 = manager.GatherReadOnlySnapshotBundle(stateId)) { }

        // Second call should hit cache (no new LeaseReader call)
        _persistenceManager.ClearReceivedCalls();
        using (ReadOnlySnapshotBundle bundle2 = manager.GatherReadOnlySnapshotBundle(stateId)) { }
        _persistenceManager.DidNotReceive().LeaseReader();

        if (DeterministicBenchmark.Enabled)
        {
            // Deterministic runs disable the wall-clock cache-clear task so timing cannot affect results.
            using (ReadOnlySnapshotBundle bundle3 = manager.GatherReadOnlySnapshotBundle(stateId)) { }
            _persistenceManager.DidNotReceive().LeaseReader();
            return;
        }

        // Wait for periodic clear (15s + margin)
        await Task.Delay(TimeSpan.FromSeconds(17));

        // After cache clear, next call needs a new reader
        _persistenceManager.ClearReceivedCalls();
        using (ReadOnlySnapshotBundle bundle3 = manager.GatherReadOnlySnapshotBundle(stateId)) { }
        _persistenceManager.Received(1).LeaseReader();
    }

    [TestCase(5UL, 0L, false, TestName = "PersistJob_WithoutPersistedStateAdvanceOrBaseRemoval_KeepsReadBundleCache")]
    [TestCase(12UL, 0L, true, TestName = "PersistJob_WithPersistedStateAdvance_ClearsReadBundleCache")]
    [TestCase(5UL, 1L, true, TestName = "PersistJob_WithBaseSnapshotRemovalOnly_ClearsReadBundleCache")]
    public async Task PersistJob_ClearsReadBundleCacheOnlyWhenSnapshotsAreReleased(ulong persistedAfterPopulate, long removedBaseSnapshotsAfterPopulate, bool expectCleared)
    {
        StateId gatherStateId = CreateStateId(10);
        SetUpGather(gatherStateId);
        StateId persistedStateId = CreateStateId(5);
        long removedBaseSnapshots = 0;
        _persistenceManager.GetCurrentPersistedStateId().Returns(_ => persistedStateId);
        _snapshotRepository.RemovedBaseSnapshotCount.Returns(_ => removedBaseSnapshots);
        _snapshotRepository.TryAdd(Arg.Any<Snapshot>(), SnapshotTier.InMemoryBase).Returns(true);

        ResourcePool realResourcePool = new(_config);
        using SemaphoreSlim persistJobStarted = new(0);

        await using FlatDbManager manager = CreateManager();
        _persistenceManager.When(x => x.AddToPersistence(Arg.Any<StateId>()))
            .Do(_ => persistJobStarted.Release());

        await AddSnapshotAndAwaitPersistJob(manager, realResourcePool, persistJobStarted, 11);
        await AddSnapshotAndAwaitPersistJob(manager, realResourcePool, persistJobStarted, 12);

        using (manager.GatherReadOnlySnapshotBundle(gatherStateId)) { }

        persistedStateId = CreateStateId(persistedAfterPopulate);
        removedBaseSnapshots = removedBaseSnapshotsAfterPopulate;
        await AddSnapshotAndAwaitPersistJob(manager, realResourcePool, persistJobStarted, 13);
        await AddSnapshotAndAwaitPersistJob(manager, realResourcePool, persistJobStarted, 14);

        _persistenceManager.ClearReceivedCalls();
        using (manager.GatherReadOnlySnapshotBundle(gatherStateId)) { }
        _persistenceManager.Received(expectCleared ? 1 : 0).LeaseReader();
    }

    private static async Task AddSnapshotAndAwaitPersistJob(FlatDbManager manager, ResourcePool resourcePool, SemaphoreSlim persistJobStarted, ulong blockNumber)
    {
        AddSnapshotAt(manager, resourcePool, blockNumber);
        Assert.That(await persistJobStarted.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
    }

    private void SetUpGather(StateId stateId)
    {
        IPersistence.IPersistenceReader mockReader = Substitute.For<IPersistence.IPersistenceReader>();
        mockReader.CurrentState.Returns(stateId);
        _persistenceManager.LeaseReader(Arg.Any<ReaderFlags>()).Returns(mockReader);
        _snapshotRepository.AssembleSnapshots(stateId, stateId, Arg.Any<int>())
            .Returns(_ => new AssembledSnapshotResult(new SnapshotPooledList(0), PersistedSnapshotList.Empty()));
    }

    private static void AddSnapshotAt(FlatDbManager manager, ResourcePool resourcePool, ulong blockNumber)
    {
        Snapshot snapshot = resourcePool.CreateSnapshot(CreateStateId(blockNumber - 1), CreateStateId(blockNumber), ResourcePool.Usage.MainBlockProcessing);
        TransientResource transientResource = resourcePool.GetCachedResource(ResourcePool.Usage.MainBlockProcessing);
        manager.AddSnapshot(snapshot, transientResource);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task GatherReadOnlySnapshotBundle_FullScanNeverSharesCachedReaders(bool populateCacheFirst, bool wrapHistory)
    {
        StateId stateId = CreateStateId(10);
        _persistenceManager.GetCurrentPersistedStateId().Returns(stateId);
        _persistenceManager.LeaseReader(Arg.Any<ReaderFlags>()).Returns(_ =>
        {
            IPersistence.IPersistenceReader reader = Substitute.For<IPersistence.IPersistenceReader>();
            reader.CurrentState.Returns(stateId);
            return reader;
        });
        _snapshotRepository.AssembleSnapshots(stateId, stateId, Arg.Any<int>())
            .Returns(_ => new AssembledSnapshotResult(new SnapshotPooledList(0), PersistedSnapshotList.Empty()));

        await using FlatDbManager inner = CreateManager();
        IFlatDbManager manager = wrapHistory ? WrapHistory(inner) : inner;
        if (populateCacheFirst)
        {
            using ReadOnlySnapshotBundle cached = manager.GatherReadOnlySnapshotBundle(stateId);
        }

        using ReadOnlySnapshotBundle fullScan = manager.GatherReadOnlySnapshotBundle(stateId, ReaderFlags.FullScan);
        using ReadOnlySnapshotBundle normal = manager.GatherReadOnlySnapshotBundle(stateId);
        using ReadOnlySnapshotBundle anotherFullScan = manager.GatherReadOnlySnapshotBundle(stateId, ReaderFlags.FullScan);
        using ReadOnlySnapshotBundle cachedNormal = manager.GatherReadOnlySnapshotBundle(stateId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fullScan, Is.Not.SameAs(normal));
            Assert.That(anotherFullScan, Is.Not.SameAs(fullScan));
            Assert.That(cachedNormal, Is.SameAs(normal));
            _persistenceManager.Received(1).LeaseReader(ReaderFlags.None);
            _persistenceManager.Received(2).LeaseReader(ReaderFlags.FullScan);
        }
    }

    [Test]
    public async Task AddSnapshot_DuplicateSnapshot_DisposesSnapshotAndReturnsResource()
    {
        StateId persistedStateId = CreateStateId(5);
        _persistenceManager.GetCurrentPersistedStateId().Returns(persistedStateId);
        _snapshotRepository.TryAdd(Arg.Any<Snapshot>(), SnapshotTier.InMemoryBase).Returns(false);

        ResourcePool realResourcePool = new(_config);
        StateId snapshotFrom = CreateStateId(10);
        StateId snapshotTo = CreateStateId(11);
        Snapshot snapshot = realResourcePool.CreateSnapshot(snapshotFrom, snapshotTo, ResourcePool.Usage.MainBlockProcessing);
        TransientResource transientResource = realResourcePool.GetCachedResource(ResourcePool.Usage.MainBlockProcessing);

        await using FlatDbManager manager = CreateManager();
        manager.AddSnapshot(snapshot, transientResource);

        // The final lease release returns the resource to the pool it was checked out from.
        TransientResource returnedResource = realResourcePool.GetCachedResource(ResourcePool.Usage.MainBlockProcessing);
        try
        {
            if (DeterministicBenchmark.Enabled)
                Assert.That(returnedResource, Is.Not.SameAs(transientResource));
            else
                Assert.That(returnedResource, Is.SameAs(transientResource));
        }
        finally
        {
            returnedResource.ReleaseLease();
        }
        _snapshotRepository.DidNotReceive().SetLastCommittedStateId(Arg.Any<StateId>());
    }

    // Account: set @5, overwritten @20, deleted @30. Slot: 0xAA @5, 0xBBCC @20, cleared @30.
    [TestCase(3ul, 0L, null)]
    [TestCase(10ul, 5L, "aa")]
    [TestCase(19ul, 5L, "aa")]
    [TestCase(20ul, 20L, "bbcc")]
    [TestCase(29ul, 20L, "bbcc")]
    [TestCase(30ul, 0L, null)]
    [TestCase(35ul, 0L, null)]
    public async Task GatherReadOnlySnapshotBundle_below_barrier_reads_history(ulong block, long expectedNonce, string? expectedSlotHex)
    {
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        RecordHistoryWindow();
        StateId historicalBlock = CreateStateId(block, (byte)block);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = WrapHistory(inner);
        using ReadOnlySnapshotBundle bundle = manager.GatherReadOnlySnapshotBundle(historicalBlock);

        Account? account = bundle.GetAccount(HistoryAddr);
        bundle.GetSlot(HistoryAddr, HistorySlot, bundle.DetermineSelfDestructSnapshotIdx(HistoryAddr), out UInt256? stored);
        byte[]? slot = stored is { } slotValue ? slotValue.ToMinimalBigEndian() : null;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bundle, Is.Not.Null);

            if (expectedNonce == 0)
            {
                Assert.That(account, Is.Null);
            }
            else
            {
                Assert.That(account, Is.Not.Null);
                Assert.That(account!.Nonce, Is.EqualTo((ulong)expectedNonce));
                Assert.That(account.Balance, Is.EqualTo((UInt256)(expectedNonce * 100)));
            }

            if (expectedSlotHex is null)
            {
                Assert.That(slot, Is.Null.Or.EqualTo(new byte[] { 0 }));
            }
            else
            {
                Assert.That(slot!.WithoutLeadingZeros(), Is.SequenceEqualTo(Convert.FromHexString(expectedSlotHex)));
            }
        }
    }

    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task HasStateForBlock_below_barrier_follows_history_flag(bool historyEnabled, bool expected)
    {
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        StateId historicalBlock = CreateStateId(10, rootByte: 10);
        _snapshotRepository.HasState(historicalBlock).Returns(false);
        MarkHistoryAvailable(0, (ulong)HistoryBarrier, block => CreateStateId(block, (byte)block));

        await using FlatDbManager inner = CreateManager();
        IFlatDbManager manager = historyEnabled ? WrapHistory(inner) : inner;
        Assert.That(manager.HasStateForBlock(historicalBlock), Is.EqualTo(expected));
    }

    [Test]
    public async Task HasStateForBlock_history_is_available_only_for_reading()
    {
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        StateId historicalBlock = CreateStateId(10, rootByte: 10);
        MarkHistoryAvailable(0, (ulong)HistoryBarrier, block => CreateStateId(block, (byte)block));
        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = WrapHistory(inner);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.HasStateForBlock(historicalBlock, ResourcePool.Usage.ReadOnlyProcessingEnv), Is.True);
            Assert.That(manager.HasStateForBlock(historicalBlock, ResourcePool.Usage.MainBlockProcessing), Is.False);
            Assert.That(manager.HasStateForBlock(historicalBlock, ResourcePool.Usage.PostMainBlockProcessing), Is.False);
        }
    }

    // History serves strictly below the persisted barrier; the barrier block itself and anything above route to
    // the live manager even when availability markers exist at those heights.
    [TestCase(99ul, true)]
    [TestCase(100ul, false)]
    [TestCase(150ul, false)]
    public async Task HasStateForBlock_serves_history_only_strictly_below_the_barrier(ulong block, bool expected)
    {
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        MarkHistoryAvailable(0, (ulong)HistoryBarrier + 50, b => CreateStateId(b, rootByte: 42));
        StateId stateId = CreateStateId(block, rootByte: 42);
        _snapshotRepository.HasState(stateId).Returns(false);

        await using FlatDbManager inner = CreateManager();
        Assert.That(WrapHistory(inner).HasStateForBlock(stateId), Is.EqualTo(expected));
    }

    // A historical bundle reads values as of the block but exposes the current trie; executing main-chain blocks
    // over that mix would commit a corrupt state root, so the manager must reject it rather than serve the scope.
    // The refusal is the unavailability signal the flat scope providers map to a false TryBeginScope.
    [TestCase(ResourcePool.Usage.MainBlockProcessing)]
    [TestCase(ResourcePool.Usage.PostMainBlockProcessing)]
    public async Task GatherSnapshotBundle_below_barrier_rejects_main_block_processing(ResourcePool.Usage usage)
    {
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        RecordHistoryWindow();
        StateId historicalBlock = CreateStateId(10, rootByte: 10);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = WrapHistory(inner);

        Assert.That(() => manager.GatherSnapshotBundle(historicalBlock, usage), Throws.TypeOf<StateUnavailableException>());
    }

    // The per-block marker binds the captured state root; a query below the barrier for the same height but a
    // different (fork) root must route to the live manager, not be served canonical values from history (EIP-1898).
    [Test]
    public async Task HasStateForBlock_below_barrier_rejects_non_canonical_state_root()
    {
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        MarkHistoryAvailable(0, (ulong)HistoryBarrier, block => CreateStateId(block, (byte)block));
        _snapshotRepository.HasState(Arg.Any<StateId>()).Returns(false);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = WrapHistory(inner);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.HasStateForBlock(CreateStateId(10, rootByte: 10)), Is.True, "the canonical root is served from history");
            Assert.That(manager.HasStateForBlock(CreateStateId(10, rootByte: 99)), Is.False, "a non-canonical hash must not be served");
        }
    }

    // History is served only up to the contiguous watermark; a block below the barrier but above the watermark must
    // report no history (fail closed) rather than resolve to an earlier value across the gap.
    [Test]
    public async Task HasStateForBlock_below_barrier_fails_closed_above_the_watermark()
    {
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        MarkHistoryAvailable(0, 41, block => CreateStateId(block, (byte)block)); // watermark = 40
        _snapshotRepository.HasState(Arg.Any<StateId>()).Returns(false);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = WrapHistory(inner);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.HasStateForBlock(CreateStateId(40, rootByte: 40)), Is.True);
            Assert.That(manager.HasStateForBlock(CreateStateId(50, rootByte: 50)), Is.False, "above the watermark must report no history");
        }
    }

    // A block covered by the watermark but pruned below the retention floor must never fall through to the inner
    // (non-history) manager, whose tiers only reach the finalization barrier — answering "no state here" that far
    // back risks being read upstream as "account/slot does not exist" (e.g. a false zero balance) instead of the
    // deliberate unavailable this represents.
    [Test]
    public async Task GatherReadOnlySnapshotBundle_pruned_below_floor_throws_instead_of_falling_through()
    {
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        MarkHistoryAvailable(0, 41, block => CreateStateId(block, (byte)block)); // watermark = 40
        new HistoryAvailability(_historyColumns.GetColumnDb(FlatHistoryColumns.AvailableBlocks)).PublishGlobalFloor(10);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = WrapHistory(inner);

        Assert.That(() => manager.GatherReadOnlySnapshotBundle(CreateStateId(5, rootByte: 5)),
            Throws.TypeOf<StateNotRetainedException>());
    }

    [Test]
    public async Task GatherReadOnlySnapshotBundle_orphaned_state_throws_state_not_retained()
    {
        StateId orphaned = CreateStateId(10, rootByte: 10);
        StateId readerState = CreateStateId(20, rootByte: 20);
        IPersistence.IPersistenceReader reader = Substitute.For<IPersistence.IPersistenceReader>();
        reader.CurrentState.Returns(readerState);
        _persistenceManager.LeaseReader().Returns(reader);
        _snapshotRepository.AssembleSnapshots(orphaned, readerState, Arg.Any<int>())
            .Returns(new AssembledSnapshotResult(new SnapshotPooledList(0), PersistedSnapshotList.Empty()));
        _snapshotRepository.HasState(orphaned).Returns(false);

        await using FlatDbManager manager = CreateManager();

        Assert.That(() => manager.GatherReadOnlySnapshotBundle(orphaned),
            Throws.TypeOf<StateNotRetainedException>().With.Message.StartsWith("No state available for block 10"));
    }

    // Persistence moved to the requested state and pruned its in-memory snapshots after the reader was leased.
    [Test]
    public async Task GatherReadOnlySnapshotBundle_state_persisted_after_reader_lease_is_served_by_fresh_reader()
    {
        StateId requested = CreateStateId(10, rootByte: 10);
        StateId previouslyPersisted = CreateStateId(5, rootByte: 5);
        IPersistence.IPersistenceReader staleReader = Substitute.For<IPersistence.IPersistenceReader>();
        staleReader.CurrentState.Returns(previouslyPersisted);
        IPersistence.IPersistenceReader freshReader = Substitute.For<IPersistence.IPersistenceReader>();
        freshReader.CurrentState.Returns(requested);
        _persistenceManager.LeaseReader().Returns(staleReader, freshReader);
        _persistenceManager.GetCurrentPersistedStateId().Returns(requested);
        _snapshotRepository.AssembleSnapshots(requested, previouslyPersisted, Arg.Any<int>())
            .Returns(_ => new AssembledSnapshotResult(new SnapshotPooledList(0), PersistedSnapshotList.Empty()));
        _snapshotRepository.AssembleSnapshots(requested, requested, Arg.Any<int>())
            .Returns(_ => new AssembledSnapshotResult(new SnapshotPooledList(0), PersistedSnapshotList.Empty()));
        _snapshotRepository.HasState(requested).Returns(false);

        await using FlatDbManager manager = CreateManager();
        using ReadOnlySnapshotBundle bundle = manager.GatherReadOnlySnapshotBundle(requested);

        using (Assert.EnterMultipleScope())
        {
            _persistenceManager.Received(2).LeaseReader();
            staleReader.Received(1).Dispose();
            freshReader.DidNotReceive().Dispose();
        }
    }

    // The snap-sync wipe left the persisted pointer at genesis while every reader sat at PreGenesis, so
    // HasStateForBlock stayed true and each read retried for 5 s before failing as an internal error (-32603).
    [Test]
    public async Task GatherReadOnlySnapshotBundle_persisted_pointer_ahead_of_reader_fails_fast_with_state_not_retained()
    {
        StateId genesis = CreateStateId(0, rootByte: 1);
        IPersistence.IPersistenceReader reader = Substitute.For<IPersistence.IPersistenceReader>();
        reader.CurrentState.Returns(StateId.PreGenesis);
        _persistenceManager.LeaseReader().Returns(reader);
        _persistenceManager.GetCurrentPersistedStateId().Returns(genesis);
        _snapshotRepository.AssembleSnapshots(genesis, StateId.PreGenesis, Arg.Any<int>())
            .Returns(_ => new AssembledSnapshotResult(new SnapshotPooledList(0), PersistedSnapshotList.Empty()));
        _snapshotRepository.HasState(genesis).Returns(false);

        await using FlatDbManager manager = CreateManager();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => manager.GatherReadOnlySnapshotBundle(genesis),
                Throws.TypeOf<StateNotRetainedException>().With.Message.StartsWith("No state available for block 0"));
            _persistenceManager.Received(2).LeaseReader();
        }
    }

    // A flat DB wiped for a state sync keeps the reader and the pointer at PreGenesis, while snapshots that sat on the wiped
    // state still report the head as present. No persist can have removed the path, so retrying until the 5 s timeout
    // only turns a missing state into an internal error.
    [Test]
    public async Task GatherReadOnlySnapshotBundle_snapshots_above_an_empty_database_fail_fast_with_state_not_retained()
    {
        StateId head = CreateStateId(10, rootByte: 10);
        IPersistence.IPersistenceReader reader = Substitute.For<IPersistence.IPersistenceReader>();
        reader.CurrentState.Returns(StateId.PreGenesis);
        _persistenceManager.LeaseReader().Returns(reader);
        _persistenceManager.GetCurrentPersistedStateId().Returns(StateId.PreGenesis);
        _snapshotRepository.AssembleSnapshots(head, StateId.PreGenesis, Arg.Any<int>())
            .Returns(_ => new AssembledSnapshotResult(new SnapshotPooledList(0), PersistedSnapshotList.Empty()));
        _snapshotRepository.HasState(head).Returns(true);

        await using FlatDbManager manager = CreateManager();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => manager.GatherReadOnlySnapshotBundle(head),
                Throws.TypeOf<StateNotRetainedException>().With.Message.StartsWith("No state available for block 10"));
            _persistenceManager.Received(2).LeaseReader();
        }
    }

    [Test]
    public async Task HasStateForBlock_requires_the_current_state_or_a_newer_snapshot()
    {
        StateId persisted = CreateStateId(5, rootByte: 5);
        StateId sibling = CreateStateId(5, rootByte: 6);
        StateId older = CreateStateId(4, rootByte: 4);
        StateId newer = CreateStateId(6, rootByte: 7);
        _persistenceManager.GetCurrentPersistedStateId().Returns(persisted);
        _snapshotRepository.HasState(Arg.Any<StateId>()).Returns(true);
        await using FlatDbManager manager = CreateManager();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.HasStateForBlock(persisted), Is.True);
            Assert.That(manager.HasStateForBlock(sibling), Is.False);
            Assert.That(manager.HasStateForBlock(older), Is.False);
            Assert.That(manager.HasStateForBlock(newer), Is.True);
        }
    }

    [Test]
    public async Task HasStateForBlock_accepts_a_state_persisted_during_snapshot_lookup()
    {
        StateId persisted = CreateStateId(5, rootByte: 5);
        StateId requested = CreateStateId(6, rootByte: 6);
        _persistenceManager.GetCurrentPersistedStateId().Returns(_ => persisted);
        _snapshotRepository.HasState(requested).Returns(_ =>
        {
            persisted = requested;
            return false;
        });
        await using FlatDbManager manager = CreateManager();

        Assert.That(manager.HasStateForBlock(requested), Is.True);
    }

    [Test]
    public async Task GatherReadOnlySnapshotBundle_at_or_above_floor_still_serves_history()
    {
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        MarkHistoryAvailable(0, 41, block => CreateStateId(block, (byte)block)); // watermark = 40
        new HistoryAvailability(_historyColumns.GetColumnDb(FlatHistoryColumns.AvailableBlocks)).PublishGlobalFloor(10);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = WrapHistory(inner);

        using ReadOnlySnapshotBundle bundle = manager.GatherReadOnlySnapshotBundle(CreateStateId(10, rootByte: 10));

        Assert.That(bundle, Is.Not.Null);
    }

    // HasStateForBlock is a plain existence query, not a read-serving path — a pruned block genuinely has no state
    // available, which is a true "false", not the silent-wrong-answer risk GatherReadOnlySnapshotBundle guards
    // against. It must not throw.
    [Test]
    public async Task HasStateForBlock_pruned_below_floor_reports_false_without_throwing()
    {
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        MarkHistoryAvailable(0, 41, block => CreateStateId(block, (byte)block)); // watermark = 40
        new HistoryAvailability(_historyColumns.GetColumnDb(FlatHistoryColumns.AvailableBlocks)).PublishGlobalFloor(10);
        _snapshotRepository.HasState(Arg.Any<StateId>()).Returns(false);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = WrapHistory(inner);

        Assert.That(() => manager.HasStateForBlock(CreateStateId(5, rootByte: 5)), Throws.Nothing);
        Assert.That(manager.HasStateForBlock(CreateStateId(5, rootByte: 5)), Is.False);
    }

    [Test]
    public async Task GatherReadOnlySnapshotBundle_below_floor_with_a_slice_scope_routes_to_the_restricted_reader()
    {
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        MarkHistoryAvailable(0, 41, block => CreateStateId(block, (byte)block)); // watermark = 40
        HistoryAvailability availability = new(_historyColumns.GetColumnDb(FlatHistoryColumns.AvailableBlocks));
        availability.PublishGlobalFloor(10);
        availability.PublishScope(HistoryAddr.ToAccountPath.Bytes[..HistoryKeyLayout.ScopeKeyLength], floor: 0);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = WrapHistory(inner);

        using ReadOnlySnapshotBundle bundle = manager.GatherReadOnlySnapshotBundle(CreateStateId(5, rootByte: 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bundle, Is.Not.Null, "below the general floor with a slice configured, the block is served restricted instead of refused");
            Assert.That(manager.HasStateForBlock(CreateStateId(5, rootByte: 5)), Is.True);
        }
    }

    [TestCase(false, TestName = "GatherReadOnlySnapshotBundle_repeated_on_one_block_reads_availability_once")]
    [TestCase(true, TestName = "GatherReadOnlySnapshotBundle_repeated_on_one_block_reads_availability_once_with_a_floor")]
    public async Task GatherReadOnlySnapshotBundle_repeated_on_one_block_reads_availability_once(bool withFloor)
    {
        const int Scopes = 8;
        _persistenceManager.GetCurrentPersistedStateId().Returns(CreateStateId(HistoryBarrier));
        RecordHistoryWindow();

        SnapshotableMemDb availableBlocks = new();
        using (IWriteBatch batch = availableBlocks.StartWriteBatch())
        {
            for (ulong block = 0; block < HistoryBarrier; block++)
            {
                HistoryAvailability.MarkBlock(batch, block, CreateStateId(block, (byte)block).StateRoot, HistoryAvailability.FormatVersion);
            }
        }

        HistoryAvailability availability = new(availableBlocks);
        availability.PublishWatermark(HistoryBarrier - 1, HistoryAvailability.FormatVersion);
        HistoryReader reader = new(_historyDb, _historyColumns, availability, HistoryRowFormat.Resolve(availability, _config), LimboLogs.Instance);
        if (withFloor) availability.PublishGlobalFloor(10);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = WrapHistory(inner, reader);
        StateId state = CreateStateId(25, rootByte: 25);

        ReadScope(manager, state);
        long readsBefore = availableBlocks.ReadsCount;
        for (int i = 1; i < Scopes; i++) ReadScope(manager, state);

        Assert.That(availableBlocks.ReadsCount - readsBefore, Is.Zero, "every later scope on the same block answers availability from memory");

        static void ReadScope(HistoricalFlatDbManager manager, in StateId state)
        {
            Assert.That(manager.HasStateForBlock(state), Is.True);
            using ReadOnlySnapshotBundle bundle = manager.GatherReadOnlySnapshotBundle(state);
            Assert.That(bundle.GetAccount(HistoryAddr)?.Balance, Is.EqualTo((UInt256)2000));
        }
    }

    private HistoricalFlatDbManager WrapHistory(FlatDbManager inner) => WrapHistory(inner, _historyReader);

    private HistoricalFlatDbManager WrapHistory(FlatDbManager inner, HistoryReader historyReader) => new(
        inner,
        _persistenceManager,
        historyReader,
        _resourcePool,
        enableDetailedMetrics: false,
        new HistoryScopeGate(),
        LimboLogs.Instance);

    private void RecordHistoryWindow()
    {
        RecordAccount(5, new Account(5, 500));
        RecordAccount(20, new Account(20, 2000));
        RecordAccount(30, account: null);

        RecordStorage(5, [0xAA]);
        RecordStorage(20, [0xBB, 0xCC]);
        RecordStorage(30, ReadOnlySpan<byte>.Empty);

        // Every captured block carries an availability marker holding its state root; the read gate also needs the
        // contiguous watermark to cover the queried height. Root == CreateStateId(block, (byte)block) so it matches
        // the roots the tests query with.
        MarkHistoryAvailable(0, (ulong)HistoryBarrier, block => CreateStateId(block, (byte)block));
    }

    private void MarkHistoryAvailable(ulong fromInclusive, ulong toExclusive, Func<ulong, StateId> stateAt)
    {
        using (IColumnsWriteBatch<FlatHistoryColumns> batch = _historyColumns.StartWriteBatch())
        {
            IWriteBatch available = batch.GetColumnBatch(FlatHistoryColumns.AvailableBlocks);
            for (ulong block = fromInclusive; block < toExclusive; block++)
            {
                HistoryAvailability.MarkBlock(available, block, stateAt(block).StateRoot, HistoryAvailability.FormatVersion);
            }
        }

        new HistoryAvailability(_historyColumns.GetColumnDb(FlatHistoryColumns.AvailableBlocks)).PublishWatermark(toExclusive - 1, HistoryAvailability.FormatVersion);
    }

    private void RecordAccount(ulong block, Account? account)
    {
        ReadOnlySpan<byte> flatKey = HistoryAddr.ToAccountPath.Bytes;

        using IColumnsWriteBatch<FlatHistoryColumns> batch = _historyColumns.StartWriteBatch();
        IWriteBatch history = batch.GetColumnBatch(FlatHistoryColumns.AccountHistory);

        if (account is null)
        {
            _accountStore.RecordChange(block, flatKey, ReadOnlySpan<byte>.Empty, history);
            return;
        }

        using ArrayPoolSpan<byte> rlp = AccountDecoder.Slim.EncodeToArrayPoolSpan(account);
        _accountStore.RecordChange(block, flatKey, rlp, history);
    }

    private void RecordStorage(ulong block, ReadOnlySpan<byte> rawValue)
    {
        ValueHash256 slotHash = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup(HistorySlot, ref slotHash);
        ReadOnlySpan<byte> flatKey = BaseFlatPersistence.EncodeStorageKeyHashedWithShortPrefix(
            stackalloc byte[BaseFlatPersistence.StorageKeyLength], HistoryAddr.ToAccountPath, slotHash);

        Span<byte> value = stackalloc byte[BaseFlatPersistence.RlpSlotValueBufferSize];
        int written = rawValue.IsEmpty
            ? 0
            : BaseFlatPersistence.EncodeSlotValue(BaseFlatPersistence.DecodeSlotValue(rawValue), rlpWrapSlots: true, value);

        using IColumnsWriteBatch<FlatHistoryColumns> batch = _historyColumns.StartWriteBatch();
        _storageStore.RecordChange(block, flatKey, value[..written], batch.GetColumnBatch(FlatHistoryColumns.StorageHistory));
    }
}
