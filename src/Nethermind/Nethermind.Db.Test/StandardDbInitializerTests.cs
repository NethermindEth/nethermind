// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Autofac.Core;
using Nethermind.Api;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Init.Modules;
using Nethermind.Logging;
using NUnit.Framework;
using Testably.Abstractions;
using Nethermind.Trie.PruningTrieStore.Modules;
using Nethermind.Trie.PruningTrieStore;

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

    // RocksDB repair drops a table it cannot read, which on a block-tree DB leaves blocks below the head missing
    // that sync never downloads again (#17142), so the node must not start on it without the operator's say-so.
    // Metadata holds keys nothing rebuilds, like the log index blocks a reorg still has to revert.
    [TestCase(DbNames.Headers)]
    [TestCase(DbNames.Blocks)]
    [TestCase(DbNames.BlockInfos)]
    [TestCase(DbNames.BlockNumbers)]
    [TestCase(DbNames.Receipts)]
    [TestCase(DbNames.Metadata)]
    public void Repaired_block_tree_db_is_refused_until_the_repair_marker_is_removed(string dbName)
    {
        string basePath = Path.Combine(_folderWithDbs, $"repaired_{dbName}");
        string fullPath = Path.Combine(basePath, dbName);
        using (IContainer container = BuildContainer(useReceipts: true, useMemDb: false, basePath))
        {
            IKeyValueStore store = ResolveBlockTreeDb(container, dbName);
            store.Set(TestItem.KeccakA, [1, 2, 3]);
            ((IDbMeta)store).Flush();
        }

        // Garble every table so repair cannot read it, like the flipped metaindex byte in #17142.
        foreach (string table in Directory.GetFiles(fullPath, "*.sst"))
        {
            File.WriteAllBytes(table, Enumerable.Repeat((byte)0xFF, (int)new FileInfo(table).Length).ToArray());
        }
        File.WriteAllText(Path.Combine(fullPath, "corrupt.marker"), "marker");

        string repairedMarker = Path.Combine(fullPath, "repaired.marker");
        for (int start = 0; start < 2; start++)
        {
            Exception? refusal = OpenAndUnwrapFailure(basePath, dbName);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(refusal, Is.TypeOf<InvalidConfigurationException>(), $"start {start} opened the repaired {dbName} DB");
                Assert.That((refusal as InvalidConfigurationException)?.ExitCode, Is.EqualTo(ExitCodes.DbCorruption));
                Assert.That(refusal?.Message ?? string.Empty, Does.Contain(repairedMarker).And.Contain("--force-resync"));
                Assert.That(File.Exists(repairedMarker), Is.True);
            }
        }

        File.Delete(repairedMarker);
        Assert.That(OpenAndUnwrapFailure(basePath, dbName), Is.Null, "removing the marker should accept the repaired DB");
    }

    private Exception? OpenAndUnwrapFailure(string basePath, string dbName)
    {
        try
        {
            using IContainer container = BuildContainer(useReceipts: true, useMemDb: false, basePath);
            ResolveBlockTreeDb(container, dbName);
            return null;
        }
        catch (Exception e)
        {
            while (e is DependencyResolutionException { InnerException: { } innerException }) e = innerException;
            return e;
        }
    }

    private static IKeyValueStore ResolveBlockTreeDb(IContainer container, string dbName) => dbName == DbNames.Receipts
        ? container.Resolve<IColumnsDb<ReceiptsColumns>>().GetColumnDb(ReceiptsColumns.Blocks)
        : container.ResolveKeyed<IDb>(dbName);

    private Task<IDbProvider> InitializeStandardDb(bool useReceipts, bool useMemDb, string path) =>
        Task.FromResult(BuildContainer(useReceipts, useMemDb, path).Resolve<IDbProvider>());

    private static IContainer BuildContainer(bool useReceipts, bool useMemDb, string path)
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

        return container;
    }

    private static Type GetReceiptsType(bool useReceipts, Type? receiptType = null) => useReceipts ? receiptType ?? typeof(ColumnsDb<ReceiptsColumns>) : typeof(ReadOnlyColumnsDb<ReceiptsColumns>);

    private void AssertStandardDbs(IDbProvider dbProvider, Type dbType, Type receiptsDb)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dbProvider.BlockInfosDb, Is.TypeOf(dbType));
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
