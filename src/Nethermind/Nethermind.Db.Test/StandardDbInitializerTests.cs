// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Abstractions;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Db;
using Nethermind.Db.FullPruning;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Init.Modules;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.Db.Test;

[Parallelizable(ParallelScope.All)]
public class StandardDbInitializerTests
{
    private string _folderWithDbs = null!;

    [OneTimeSetUp]
    public void Initialize() => _folderWithDbs = Guid.NewGuid().ToString();

    [Test]
    public async Task InitializerTests_MemDbProvider([Values] bool useReceipts)
    {
        using IDbProvider dbProvider = await InitializeStandardDb(useReceipts, true, "mem");
        Type receiptsType = GetReceiptsType(useReceipts, typeof(SnapshotableMemColumnsDb<ReceiptsColumns>));
        AssertStandardDbs(dbProvider, typeof(MemDb), receiptsType);
        Assert.That(dbProvider.StateDb, Is.TypeOf<FullPruningDb>());
    }

    [Test]
    public async Task InitializerTests_RocksDbProvider([Values] bool useReceipts)
    {
        using IDbProvider dbProvider = await InitializeStandardDb(useReceipts, false, $"rocks_{useReceipts}");
        Type receiptsType = GetReceiptsType(useReceipts);
        AssertStandardDbs(dbProvider, typeof(DbOnTheRocks), receiptsType);
        Assert.That(dbProvider.StateDb, Is.TypeOf<FullPruningDb>());
    }

    [Test]
    public async Task InitializerTests_ReadonlyDbProvider([Values] bool useReceipts)
    {
        using IDbProvider dbProvider = await InitializeStandardDb(useReceipts, false, $"readonly_{useReceipts}");
        using ReadOnlyDbProvider readonlyDbProvider = new(dbProvider, true);
        Type receiptsType = GetReceiptsType(useReceipts);
        AssertStandardDbs(dbProvider, typeof(DbOnTheRocks), receiptsType);
        AssertStandardDbs(readonlyDbProvider, typeof(ReadOnlyDb), GetReceiptsType(false));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dbProvider.StateDb, Is.TypeOf<FullPruningDb>());
            Assert.That(((IDbProvider)readonlyDbProvider).StateDb, Is.TypeOf<ReadOnlyDb>());
        }
    }

    [Test]
    public async Task InitializerTests_WithPruning()
    {
        using IDbProvider dbProvider = await InitializeStandardDb(false, true, "pruning");
        Assert.That(dbProvider.StateDb, Is.TypeOf<FullPruningDb>());
    }

    [Test]
    public void MemDbFactory_outside_MemDb_mode_skips_the_full_pruning_layout([Values] bool initConfigGiven)
    {
        IFileSystem fileSystem = Substitute.For<IFileSystem>();
        using IContainer container = new ContainerBuilder()
            // Without an init config the module looks for one in the container, which has none here.
            .AddModule(initConfigGiven ? new PruningTrieStoreModule(new InitConfig()) : new PruningTrieStoreModule())
            .AddSingleton<IDbFactory, MemDbFactory>()
            .AddSingleton(fileSystem)
            .Build();

        IDb stateDb = container.ResolveKeyed<IDb>(DbNames.State);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stateDb, Is.TypeOf<FullPruningDb>());
            Assert.That(fileSystem.ReceivedCalls(), Is.Empty);
        }
    }

    private Task<IDbProvider> InitializeStandardDb(bool useReceipts, bool useMemDb, string path)
    {
        IInitConfig initConfig = new InitConfig()
        {
            DiagnosticMode = useMemDb ? DiagnosticMode.MemDb : DiagnosticMode.None,
            BaseDbPath = path
        };

        IContainer container = new ContainerBuilder()
            .AddModule(new DbModule(initConfig, new ReceiptConfig()
            {
                StoreReceipts = useReceipts
            }, new SyncConfig()
            {
                DownloadReceiptsInFastSync = useReceipts
            }))
            .AddModule(new PruningTrieStoreModule()) // For the full pruning db
            .AddSingleton<IPruningConfig>(new PruningConfig())
            .AddSingleton<IDbConfig>(new DbConfig())
            .AddSingleton<IInitConfig>(initConfig)
            .AddSingleton<ILogManager>(LimboLogs.Instance)
            .AddSingleton<IFileSystem, RealFileSystem>()
            .AddSingleton<IHardwareInfo>(new TestHardwareInfo(1))
            .AddSingleton<IDbProvider, ContainerOwningDbProvider>()
            .Build();

        return Task.FromResult(container.Resolve<IDbProvider>());
    }

    private static Type GetReceiptsType(bool useReceipts, Type receiptType = null) => useReceipts ? receiptType ?? typeof(ColumnsDb<ReceiptsColumns>) : typeof(ReadOnlyColumnsDb<ReceiptsColumns>);

    private void AssertStandardDbs(IDbProvider dbProvider, Type dbType, Type receiptsDb)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dbProvider.BlockInfosDb, Is.TypeOf(dbType));
            Assert.That(dbProvider.GetDb<IDb>(DbNames.TotalDifficulty), Is.TypeOf(dbType));
            Assert.That(dbProvider.BlocksDb, Is.TypeOf(dbType));
            Assert.That(dbProvider.HeadersDb, Is.TypeOf(dbType));
            Assert.That(dbProvider.ReceiptsDb, Is.TypeOf(receiptsDb));
            Assert.That(dbProvider.CodeDb, Is.TypeOf(dbType));
        }
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        if (Directory.Exists(_folderWithDbs))
            Directory.Delete(_folderWithDbs, true);
    }
}
