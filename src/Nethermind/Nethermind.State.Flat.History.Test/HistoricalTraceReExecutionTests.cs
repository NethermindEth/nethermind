// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Extensions;
using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Tracing;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.ScopeProvider;
using Nethermind.State.Flat.Test;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.State.Flat.History.Test;

[TestFixture]
public class HistoricalTraceReExecutionTests
{
    private const long HistoryBarrier = 100;
    private const long HistoricalBlock = 50;
    private static readonly Address ExistingAddr = new("0x0000000000000000000000000000000000000abc");
    private static readonly UInt256 ExistingSlot = 7;

    private ResourcePool _resourcePool = null!;
    private IProcessExitSource _processExitSource = null!;
    private ISnapshotCompactor _snapshotCompactor = null!;
    private ISnapshotRepository _snapshotRepository = null!;
    private IPersistenceManager _persistenceManager = null!;
    private IBlocksConfig _blocksConfig = null!;
    private CancellationTokenSource _cts = null!;
    private INodeRecordBuffer _nodeRecordBuffer = null!;

    private SnapshotableMemColumnsDb<FlatDbColumns> _historyDb = null!;
    private SnapshotableMemColumnsDb<FlatHistoryColumns> _historyColumns = null!;
    private HistoryReader _historyReader = null!;

    [SetUp]
    public void SetUp()
    {
        _resourcePool = new ResourcePool(new FlatDbConfig { CompactSize = 16 });
        _cts = new CancellationTokenSource();
        _nodeRecordBuffer = FlatTestHelpers.NewTestBuffer();
        _processExitSource = Substitute.For<IProcessExitSource>();
        _processExitSource.Token.Returns(_cts.Token);
        _snapshotCompactor = Substitute.For<ISnapshotCompactor>();
        _snapshotRepository = Substitute.For<ISnapshotRepository>();
        _persistenceManager = Substitute.For<IPersistenceManager>();
        _blocksConfig = Substitute.For<IBlocksConfig>();
        _blocksConfig.SecondsPerSlot.Returns(12UL);

        _historyDb = new SnapshotableMemColumnsDb<FlatDbColumns>();
        _historyColumns = new SnapshotableMemColumnsDb<FlatHistoryColumns>();
        FlatDbConfig historyConfig = new();
        (HistoryAvailability availability, HistoryRowFormat rowFormat) = HistoryColumnsWriter.CreateSharedFormat(_historyColumns, historyConfig);
        _historyReader = new HistoryReader(_historyDb, _historyColumns, availability, rowFormat, LimboLogs.Instance);

        _persistenceManager.GetCurrentPersistedStateId().Returns(new StateId(HistoryBarrier, TestItem.KeccakA));
    }

    [TearDown]
    public void TearDown()
    {
        _cts.Cancel();
        _cts.Dispose();
        _nodeRecordBuffer.Dispose();
        _historyDb.Dispose();
        _historyColumns.Dispose();
    }

    [Test]
    public async Task HistoricalTraceReExecution_OverTrieLessScope_DoesNotThrow_AndAppliesChangesToFlatOverlay()
    {
        Account existing = new(nonce: 3, balance: 300);
        HistoryColumnsWriter.RecordAccount(_historyColumns, ExistingAddr, 5, existing);
        HistoryColumnsWriter.RecordStorage(_historyColumns, ExistingAddr, ExistingSlot, 5, [0xAA]);
        HistoryColumnsWriter.MarkBlock(_historyColumns, HistoricalBlock, TestItem.KeccakB);
        HistoryColumnsWriter.SetWatermark(_historyColumns, HistoricalBlock);

        IReleaseSpec spec = MuirGlacier.Instance;
        Address freshAddr = TestItem.AddressB;
        UInt256 freshSlot = 11;
        byte[] freshSlotValue = [0xBE, 0xEF];
        byte[] updatedExistingSlotValue = [0x12, 0x34];

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = new(
            inner,
            _persistenceManager,
            _historyReader,
            _resourcePool,
            enableDetailedMetrics: false,
            new HistoryScopeGate(),
            LimboLogs.Instance);
        using FlatScopeProvider scopeProvider = CreateScopeProvider(manager, ResourcePool.Usage.ReadOnlyProcessingEnv);
        WorldState worldState = new(scopeProvider, LimboLogs.Instance);

        BlockHeader historicalHeader = Build.A.BlockHeader.WithNumber(HistoricalBlock).WithStateRoot(TestItem.KeccakB).TestObject;

        UInt256 existingBalanceAfter;
        Account? freshReadBack;

        Assert.That(() =>
        {
            using IDisposable scope = worldState.BeginScope(historicalHeader);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(worldState.GetNonce(ExistingAddr), Is.EqualTo((ulong)3));
                Assert.That(worldState.GetBalance(ExistingAddr), Is.EqualTo((UInt256)300));
            }

            worldState.AddToBalance(ExistingAddr, 50, spec);
            worldState.IncrementNonce(ExistingAddr);
            worldState.Set(new StorageCell(ExistingAddr, ExistingSlot), new UInt256(updatedExistingSlotValue, isBigEndian: true));

            worldState.CreateAccount(freshAddr, balance: 7, nonce: 1);
            worldState.Set(new StorageCell(freshAddr, freshSlot), new UInt256(freshSlotValue, isBigEndian: true));

            worldState.Commit(spec);
            worldState.RecalculateStateRoot();
            worldState.CommitTree(HistoricalBlock);

            existingBalanceAfter = worldState.GetBalance(ExistingAddr);
            freshReadBack = worldState.GetAccount(freshAddr);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(existingBalanceAfter, Is.EqualTo((UInt256)350));
                Assert.That(worldState.GetNonce(ExistingAddr), Is.EqualTo((ulong)4));
                worldState.Get(new StorageCell(ExistingAddr, ExistingSlot), out UInt256 storageValue1);
                Assert.That(storageValue1.ToMinimalBigEndian(), Is.EqualTo(updatedExistingSlotValue));

                Assert.That(freshReadBack.Balance, Is.EqualTo((UInt256)7));
                Assert.That(freshReadBack.Nonce, Is.EqualTo((ulong)1));
                worldState.Get(new StorageCell(freshAddr, freshSlot), out UInt256 storageValue2);
                Assert.That(storageValue2.ToMinimalBigEndian(), Is.EqualTo(freshSlotValue));

                Assert.That(worldState.StateRoot, Is.EqualTo(TestItem.KeccakB));
            }
        }, Throws.Nothing);
    }

    [Test]
    public async Task HistoricalTraceReExecution_OverTrieLessScope_ReadsEverySlotWrittenBeforeCommitTree()
    {
        HistoryColumnsWriter.MarkBlock(_historyColumns, HistoricalBlock, TestItem.KeccakB);
        HistoryColumnsWriter.SetWatermark(_historyColumns, HistoricalBlock);

        IReleaseSpec spec = MuirGlacier.Instance;
        Address freshAddr = TestItem.AddressB;
        StorageCell first = new(freshAddr, 11);
        StorageCell second = new(freshAddr, 12);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = new(
            inner,
            _persistenceManager,
            _historyReader,
            _resourcePool,
            enableDetailedMetrics: false,
            new HistoryScopeGate(),
            LimboLogs.Instance);
        using FlatScopeProvider scopeProvider = CreateScopeProvider(manager, ResourcePool.Usage.ReadOnlyProcessingEnv);
        WorldState worldState = new(scopeProvider, LimboLogs.Instance);

        BlockHeader historicalHeader = Build.A.BlockHeader.WithNumber(HistoricalBlock).WithStateRoot(TestItem.KeccakB).TestObject;
        using IDisposable scope = worldState.BeginScope(historicalHeader);

        worldState.CreateAccount(freshAddr, balance: 7, nonce: 1);
        worldState.Set(first, 0xAA);
        worldState.Set(second, 0xBB);
        worldState.Commit(spec);
        worldState.RecalculateStateRoot();
        worldState.CommitTree(HistoricalBlock);

        worldState.Get(first, out UInt256 firstValue);
        worldState.Get(second, out UInt256 secondValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstValue, Is.EqualTo((UInt256)0xAA));
            Assert.That(secondValue, Is.EqualTo((UInt256)0xBB));
        }
    }

    [Test]
    public async Task IntermediateRoots_OverTrieLessScope_RefusesInsteadOfRepeatingBaseRoot()
    {
        HistoryColumnsWriter.MarkBlock(_historyColumns, HistoricalBlock, TestItem.KeccakB);
        HistoryColumnsWriter.SetWatermark(_historyColumns, HistoricalBlock);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = new(
            inner,
            _persistenceManager,
            _historyReader,
            _resourcePool,
            enableDetailedMetrics: false,
            new HistoryScopeGate(),
            LimboLogs.Instance);
        using FlatScopeProvider scopeProvider = CreateScopeProvider(manager, ResourcePool.Usage.ReadOnlyProcessingEnv);
        WorldState worldState = new(scopeProvider, LimboLogs.Instance);

        BlockHeader historicalHeader = Build.A.BlockHeader.WithNumber(HistoricalBlock).WithStateRoot(TestItem.KeccakB).TestObject;
        using IDisposable scope = worldState.BeginScope(historicalHeader);

        Block block = Build.A.Block.WithNumber(HistoricalBlock + 1).WithTransactions(Build.A.Transaction.TestObject).TestObject;
        IBlockTracer tracer = new IntermediateRootsBlockTracer(worldState, MuirGlacier.Instance);
        tracer.StartNewBlockTrace(block);

        Assert.That(() => tracer.StartNewTxTrace(block.Transactions[0]),
            Throws.TypeOf<StateNotRetainedException>());
    }

    [Test]
    public async Task MainProcessingAtHistoricalState_HasStateForBlock_ButTryBeginScopeRefuses()
    {
        HistoryColumnsWriter.MarkBlock(_historyColumns, HistoricalBlock, TestItem.KeccakB);
        HistoryColumnsWriter.SetWatermark(_historyColumns, HistoricalBlock);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = new(
            inner,
            _persistenceManager,
            _historyReader,
            _resourcePool,
            enableDetailedMetrics: false,
            new HistoryScopeGate(),
            LimboLogs.Instance);
        using FlatScopeProvider scopeProvider = CreateScopeProvider(manager, ResourcePool.Usage.MainBlockProcessing);

        BlockHeader historicalHeader = Build.A.BlockHeader.WithNumber(HistoricalBlock).WithStateRoot(TestItem.KeccakB).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.HasStateForBlock(new StateId(historicalHeader)), Is.True);
            Assert.That(manager.HasFullStateForBlock(new StateId(historicalHeader)), Is.True);
            Assert.That(scopeProvider.TryBeginScope(historicalHeader, new LocalMetrics(), out IWorldStateScopeProvider.IScope? scope), Is.False);
            Assert.That(scope, Is.Null);
        }
    }

    [Test]
    public async Task RestrictedSliceHistoricalState_HasStateForBlock_ButHasFullStateForBlockIsFalse()
    {
        HistoryColumnsWriter.MarkBlock(_historyColumns, HistoricalBlock, TestItem.KeccakB);
        HistoryColumnsWriter.SetWatermark(_historyColumns, HistoricalBlock + 2);
        HistoryColumnsWriter.SetGlobalFloor(_historyColumns, HistoricalBlock + 1);
        FlatDbConfig slicedConfig = new() { HistoryRetention = HistoryRetentionMode.Rolling, HistoryRetentionBlocks = 2 };
        (HistoryAvailability availability, HistoryRowFormat rowFormat) = HistoryColumnsWriter.CreateSharedFormat(_historyColumns, slicedConfig);
        availability.PublishScope(HistoryColumnsWriter.ScopeKeyOf(TestItem.AddressA), 0);
        HistoryReader reader = new(_historyDb, _historyColumns, availability, rowFormat, LimboLogs.Instance);

        await using FlatDbManager inner = CreateManager();
        HistoricalFlatDbManager manager = new(
            inner,
            _persistenceManager,
            reader,
            _resourcePool,
            enableDetailedMetrics: false,
            new HistoryScopeGate(),
            LimboLogs.Instance);

        StateId restricted = new(Build.A.BlockHeader.WithNumber(HistoricalBlock).WithStateRoot(TestItem.KeccakB).TestObject);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.HasStateForBlock(restricted), Is.True);
            Assert.That(manager.HasFullStateForBlock(restricted), Is.False);
        }
    }

    private FlatDbManager CreateManager() => new(
        _resourcePool,
        _processExitSource,
        _nodeRecordBuffer,
        _snapshotCompactor,
        _snapshotRepository,
        _persistenceManager,
        Substitute.For<IPersistedSnapshotLoader>(),
        new FlatDbConfig { CompactSize = 16, MaxInFlightCompactJob = 4, InlineCompaction = true, HistoryEnabled = true },
        _blocksConfig,
        LimboLogs.Instance,
        enableDetailedMetrics: false);

    private static FlatScopeProvider CreateScopeProvider(IFlatDbManager manager, ResourcePool.Usage usage) => new(
        new MemDb(),
        manager,
        new FlatDbConfig { CompactSize = 16, HistoryEnabled = true },
        new NoopTrieWarmer(),
        usage,
        UnavailableStateHeaderProvider.Instance,
        LimboLogs.Instance,
        isReadOnly: false);
}
