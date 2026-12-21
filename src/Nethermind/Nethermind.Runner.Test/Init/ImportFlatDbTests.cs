// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable
using System;
using System.IO.Abstractions;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Init;
using Nethermind.Init.Steps;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Init;

[TestFixture]
public class ImportFlatDbTests
{
    private MemDb _trieDb = null!;
    private StateTree _stateTree = null!;
    private NodeStorage _nodeStorage = null!;
    private SnapshotableMemColumnsDb<FlatDbColumns> _columnsDb = null!;
    private IPersistence _persistence = null!;
    private Importer _importer = null!;

    [SetUp]
    public void SetUp()
    {
        _trieDb = new MemDb();
        _stateTree = new StateTree(new RawScopedTrieStore(_trieDb), LimboLogs.Instance);
        for (int i = 0; i < 5; i++)
        {
            _stateTree.Set(TestItem.GetRandomAddress(), TestItem.GenerateIndexedAccount(i + 1));
        }
        _stateTree.Commit();

        _nodeStorage = new NodeStorage(_trieDb);
        _columnsDb = new SnapshotableMemColumnsDb<FlatDbColumns>();
        _persistence = new RocksDbPersistence(_columnsDb, LimboLogs.Instance, NullTrieNodeLog.Instance, SnapSstIngestion.Disabled);
        _importer = new Importer(_nodeStorage, _persistence, LimboLogs.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _trieDb.Dispose();
        _columnsDb.Dispose();
    }

    private ImportFlatDb CreateStep(BlockHeader? head) => CreateStep(head, new FlatDbConfig());

    private ImportFlatDb CreateStep(BlockHeader? head, IFlatDbConfig flatDbConfig)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(head is null ? null : Build.A.Block.WithHeader(head).TestObject);
        return new ImportFlatDb(
            blockTree,
            _persistence,
            _nodeStorage,
            _importer,
            flatDbConfig,
            LimboLogs.Instance);
    }

    [Test]
    public async Task Execute_WhenFlatDbIsFresh_ImportsHeadState()
    {
        using (IPersistence.IPersistenceReader reader = _persistence.CreateReader())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(StateId.PreGenesis), "precondition: fresh flat db");
        }

        BlockHeader head = Build.A.BlockHeader.WithNumber(1).WithStateRoot(_stateTree.RootHash).TestObject;
        await CreateStep(head).Execute(CancellationToken.None);

        using IPersistence.IPersistenceReader after = _persistence.CreateReader();
        Assert.That(after.CurrentState, Is.EqualTo(new StateId(head)), "import should have run on a fresh flat db");
    }

    [Test]
    public void Execute_WhenFlatDbAlreadyPopulated_FailsWithoutOverwriting()
    {
        StateId existing = new(5, _stateTree.RootHash);
        using (IPersistence.IWriteBatch seed = _persistence.CreateWriteBatch(StateId.PreGenesis, existing))
        {
        }
        _persistence.Flush();

        BlockHeader head = Build.A.BlockHeader.WithNumber(10).WithStateRoot(_stateTree.RootHash).TestObject;

        // The step ends the process, so a quiet "nothing to do" would stop the node with exit 0 on every
        // restart once the flag is left in a config after a finished import.
        Assert.That(async () => await CreateStep(head).Execute(CancellationToken.None),
            Throws.TypeOf<InvalidConfigurationException>()
                .With.Property(nameof(InvalidConfigurationException.ExitCode)).EqualTo(ExitCodes.ForbiddenOptionValue));

        using IPersistence.IPersistenceReader after = _persistence.CreateReader();
        Assert.That(after.CurrentState, Is.EqualTo(existing), "existing flat db state must not be overwritten");
    }

    [Test]
    public void Execute_WhenNothingToImport_Fails(
        [Values("no head", "head state root absent from the trie db")] string scenario)
    {
        BlockHeader? head = scenario == "no head"
            ? null
            : Build.A.BlockHeader.WithNumber(1).WithStateRoot(TestItem.KeccakA).TestObject;

        Assert.That(async () => await CreateStep(head).Execute(CancellationToken.None),
            Throws.TypeOf<InvalidConfigurationException>()
                .With.Property(nameof(InvalidConfigurationException.ExitCode)).EqualTo(ExitCodes.ForbiddenOptionValue));
    }

    [Test]
    public async Task Start_migration_points_flat_at_the_head_and_starts_copying_only_when_migrating([Values] bool migrate)
    {
        Account account = TestItem.GenerateIndexedAccount(42);
        _stateTree.Set(TestItem.AddressA, account);
        _stateTree.Commit();
        BlockHeader head = Build.A.BlockHeader.WithNumber(1).WithStateRoot(_stateTree.RootHash).TestObject;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.WithHeader(head).TestObject);

        // The real policy records the start of the migration, as it does on a node start.
        FlatStateActivationPolicy policy = new(new FlatDbConfig { MigrateFromPruningTrieState = migrate }, new TestHardwareInfo(32.GiB),
            new Lazy<IColumnsDb<FlatDbColumns>>(() => _columnsDb), new Lazy<IDb>(() => _trieDb), Substitute.For<ISyncConfig>(),
            Substitute.For<IInitConfig>(), Substitute.For<IFileSystem>(), LimboLogs.Instance);
        Lazy<HalfPathMigrationCursor> migrationCursor = new(() => new HalfPathMigrationCursor(_columnsDb));
        Lazy<IPersistence> persistence = new(() => new HalfPathFallbackPersistence(_persistence, _nodeStorage, migrationCursor.Value));
        IPersistenceManager persistenceManager = Substitute.For<IPersistenceManager>();
        IBackgroundTaskScheduler scheduler = Substitute.For<IBackgroundTaskScheduler>();
        Lazy<IBackgroundTaskScheduler> lazyScheduler = new(() => scheduler);
        Lazy<HalfPathMigrator> migrator = new(() => new HalfPathMigrator(persistence.Value, persistenceManager, migrationCursor.Value, _nodeStorage, blockTree,
            new FlatDbConfig(), lazyScheduler, Substitute.For<IProcessExitSource>(), LimboLogs.Instance));

        await new PreparePruningTrieStateMigration(policy, migrationCursor, migrator).Execute(CancellationToken.None);
        bool schedulerBuiltToPointAtHead = lazyScheduler.IsValueCreated;
        await new StartPruningTrieStateMigration(policy, migrationCursor, migrator).Execute(CancellationToken.None);

        if (!migrate)
        {
            Assert.That(migrationCursor.IsValueCreated || persistence.IsValueCreated, Is.False, "a patricia node does not open the flat DB");
            return;
        }

        using IPersistence.IPersistenceReader reader = persistence.Value.CreateReader();
        using ReadOnlySnapshotBundle bundle = new(new SnapshotPooledList(0), persistence.Value.CreateReader(), recordDetailedMetrics: false,
            PersistedSnapshotStack.Empty(), bufferPin: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(new StateId(head)));
            Assert.That(bundle.GetAccount(TestItem.AddressA), Is.EqualTo(account), "served from the patricia trie state");
            persistenceManager.Received(1).ResetPersistedStateId();
            // The scheduler is built from block processing, which on AuRa reads the head's state while it is built.
            Assert.That(schedulerBuiltToPointAtHead, Is.False, "pointing at the head builds no block processing");
            Assert.That(scheduler.ReceivedCalls(), Is.Not.Empty, "the copy is started");
        }
    }

    [Test]
    public void Execute_WithPreimageLayout_Fails()
    {
        BlockHeader head = Build.A.BlockHeader.WithNumber(1).WithStateRoot(_stateTree.RootHash).TestObject;

        Assert.That(async () => await CreateStep(head, new FlatDbConfig { Layout = FlatLayout.PreimageFlat }).Execute(CancellationToken.None),
            Throws.TypeOf<InvalidConfigurationException>()
                .With.Property(nameof(InvalidConfigurationException.ExitCode)).EqualTo(ExitCodes.ForbiddenOptionValue));
    }
}
