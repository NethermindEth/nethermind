// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain.FullPruning;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Db.FullPruning;
using Nethermind.Db.Rocks;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Trie.PruningTrieStore.Test;

[Parallelizable(ParallelScope.All)]
public class FullPruningDiskTest
{
    public class PruningTestBlockchain : TestBlockchain
    {
        public FullPruningDb PruningDb { get; private set; } = null!;
        public INodeStorage MainNodeStorage { get; private set; } = null!;
        public TempPath TempDirectory { get; }
        public IPruningTrigger PruningTrigger { get; } = Substitute.For<IPruningTrigger>();
        public FullTestPruner FullPruner { get; private set; } = null!;
        public IPruningConfig PruningConfig { get; set; } = new PruningConfig();
        public IDriveInfo DriveInfo { get; set; } = Substitute.For<IDriveInfo>();
        public IChainEstimations _chainEstimations = Substitute.For<IChainEstimations>();
        public IProcessExitSource ProcessExitSource { get; } = Substitute.For<IProcessExitSource>();

        // Full pruning operates on the patricia trie state DB (FullPruningDb); it has no flat equivalent.
        public PruningTestBlockchain()
        {
            TempDirectory = TempPath.GetTempDirectory();
            UseFlatDb = false;
        }

        protected override async Task<TestBlockchain> Build(Action<ContainerBuilder>? containerBuilder = null)
        {
            TestBlockchain chain = await base.Build(containerBuilder);
            PruningDb = (FullPruningDb)DbProvider.StateDb;
            DriveInfo.AvailableFreeSpace.Returns(long.MaxValue);
            _chainEstimations.StateSize.Returns((long?)null);

            NodeStorageFactory nodeStorageFactory = new(INodeStorage.KeyScheme.Current, LimboLogs.Instance);
            MainNodeStorage = nodeStorageFactory.WrapKeyValueStore(PruningDb);

            FullPruner = new FullTestPruner(
                PruningDb,
                nodeStorageFactory,
                MainNodeStorage,
                PruningTrigger,
                PruningConfig,
                BlockTree,
                Container.Resolve<IStateBoundaryWriter>(),
                Container.Resolve<IStateBoundary>(),
                StateReader,
                ProcessExitSource,
                DriveInfo,
                Container.Resolve<MainPruningTrieStoreFactory>().PruningTrieStore,
                _chainEstimations,
                LogManager);
            return chain;
        }

        protected override ContainerBuilder
            ConfigureContainer(ContainerBuilder builder, IConfigProvider configProvider) =>
            // Reenable rocksdb
            base.ConfigureContainer(builder, configProvider)
                .AddSingleton<IDbFactory, RocksDbFactory>()
                .Intercept<IInitConfig>((initConfig) =>
                {
                    initConfig.BaseDbPath = TempDirectory.Path;
                })
                .Intercept<IPruningConfig>((pruningConfig) =>
                {
                    // Make test faster otherwise it may potentially buffer 128 block.
                    pruningConfig.MaxBufferedCommitCount = 1;
                });

        public override void Dispose()
        {
            base.Dispose();
            TempDirectory.Dispose();
        }

        protected override Task AddBlocksOnStart() => Task.CompletedTask;

        public static async Task<PruningTestBlockchain> Create(IPruningConfig? pruningConfig = null, long testTimeoutMs = 10000)
        {
            PruningTestBlockchain chain = new()
            {
                PruningConfig = pruningConfig ?? new PruningConfig(),
                TestTimeout = testTimeoutMs,
            };
            await chain.Build();
            return chain;
        }

        public class FullTestPruner(
            IFullPruningDb pruningDb,
            INodeStorageFactory nodeStorageFactory,
            INodeStorage mainNodeStorage,
            IPruningTrigger pruningTrigger,
            IPruningConfig pruningConfig,
            IBlockTree blockTree,
            IStateBoundaryWriter stateBoundary,
            IStateBoundary stateBoundaryReader,
            IStateReader stateReader,
            IProcessExitSource processExitSource,
            IDriveInfo driveInfo,
            IPruningTrieStore trieStore,
            IChainEstimations chainEstimations,
            ILogManager logManager)
            : FullPruner(pruningDb, nodeStorageFactory, mainNodeStorage, pruningTrigger, pruningConfig, blockTree,
                stateBoundary, stateBoundaryReader, stateReader, processExitSource, chainEstimations, driveInfo, trieStore, logManager, () => true)
        {
            /// <summary>The latest pruning run, assigned while <see cref="IPruningTrigger.Prune"/> is being raised.</summary>
            public Task LastRun { get; private set; } = Task.CompletedTask;

            protected override Task RunFullPruning(CancellationToken cancellationToken) =>
                LastRun = base.RunFullPruning(cancellationToken);
        }
    }

    [Test, MaxTime(Timeout.LongTestTime), CancelAfter(Timeout.LongTestTime)]
    public async Task prune_on_disk_multiple_times(CancellationToken cancellationToken)
    {
        using PruningTestBlockchain chain = await PruningTestBlockchain.Create(new PruningConfig { FullPruningMinimumDelayHours = 0 }, testTimeoutMs: Timeout.LongTestTime);
        for (int i = 0; i < 3; i++)
        {
            await RunPruning(chain, i, false, cancellationToken);
        }
    }

    [Test, MaxTime(Timeout.LongTestTime), CancelAfter(Timeout.LongTestTime)]
    public async Task prune_on_disk_only_once(CancellationToken cancellationToken)
    {
        using PruningTestBlockchain chain = await PruningTestBlockchain.Create(new PruningConfig { FullPruningMinimumDelayHours = 10 });
        for (int i = 0; i < 3; i++)
        {
            await RunPruning(chain, i, true, cancellationToken);
        }
    }

    [TestCase(100, 150, false)]
    [TestCase(200, 100, true)]
    [TestCase(130, 100, true)]
    [TestCase(130, 101, false)]
    public async Task should_check_available_space_before_running(long availableSpace, long requiredSpace, bool isEnoughSpace)
    {
        using PruningTestBlockchain chain = await PruningTestBlockchain.Create();
        chain._chainEstimations.PruningSize.Returns(requiredSpace);
        chain.DriveInfo.AvailableFreeSpace.Returns(availableSpace);
        PruningTriggerEventArgs args = new();
        chain.PruningTrigger.Prune += Raise.Event<EventHandler<PruningTriggerEventArgs>>(args);
        Assert.That(args.Status, Is.EqualTo(isEnoughSpace ? PruningStatus.Starting : PruningStatus.NotEnoughDiskSpace));
    }

    private static async Task RunPruning(PruningTestBlockchain chain, int time, bool onlyFirstRuns, CancellationToken cancellationToken)
    {
        PruningTriggerEventArgs args = new();
        chain.PruningTrigger.Prune += Raise.Event<EventHandler<PruningTriggerEventArgs>>(args);
        PruningStatus expected = onlyFirstRuns && time > 0 ? PruningStatus.Delayed : PruningStatus.Starting;
        Assert.That(args.Status, Is.EqualTo(expected), $"round {time}");
        if (expected != PruningStatus.Starting) return;

        Task pruning = chain.FullPruner.LastRun;
        // Pruning advances on processed head blocks and on the state they let the trie store persist, not on time.
        // Every block is awaited as head, so the next one extends it.
        // The test's own deadline bounds each wait, as the copy holds the state locks and can stall a block.
        TestBlockchainUtil blocks = chain.Container.Resolve<TestBlockchainUtil>();
        for (ulong i = 0ul; i < Reorganization.MaxDepth + 2ul; i++)
        {
            await blocks.AddBlockAndWaitForHead(false, cancellationToken);
        }

        HashSet<byte[]> allItems = chain.DbProvider.StateDb.GetAllValues().ToHashSet(Bytes.EqualityComparer);
        while (!pruning.IsCompleted)
        {
            await blocks.AddBlockAndWaitForHead(false, cancellationToken);
        }

        await pruning;
        await WriteFileStructure(chain);

        Assert.That(
            () => chain.PruningDb.InnerDbName,
            Is.EqualTo($"State{time + 1}").After(500, 100)
            );

        HashSet<byte[]> currentItems = chain.DbProvider.StateDb.GetAllValues().ToHashSet(Bytes.EqualityComparer);
        // Exclude the OldestStateBlock floor FullPruner records in the state DB on a successful
        // prune — it's absent from the pre-prune snapshot. (BestPersistedState lives in the
        // BlockInfos DB, so it never shows up here.)
        byte[]? boundaryValue = chain.DbProvider.StateDb[StateBoundaryStore.OldestStateBlockKey];
        Assert.That(boundaryValue, Is.Not.Null, "FullPruner should record the OldestStateBlock floor on a successful prune");
        currentItems.Remove(boundaryValue!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(currentItems.IsSubsetOf(allItems), Is.True);
            Assert.That(currentItems.Count, Is.GreaterThan(0));
        }
    }

    private static async Task WriteFileStructure(PruningTestBlockchain chain)
    {
        string stateDbPath = Path.Combine(chain.TempDirectory.Path, "state");
        foreach (string directory in Directory.EnumerateDirectories(stateDbPath))
        {
            await TestContext.Out.WriteLineAsync(directory);
        }

        foreach (string file in Directory.EnumerateFiles(stateDbPath))
        {
            await TestContext.Out.WriteLineAsync(file);
        }
    }
}
