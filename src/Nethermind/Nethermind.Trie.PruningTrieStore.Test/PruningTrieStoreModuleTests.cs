// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using Autofac;
using Nethermind.Api;
using Nethermind.Api.Monitoring;
using Nethermind.Blockchain.FullPruning;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Db;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.Init.Modules;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules.Admin;
using Nethermind.Logging;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync.Snap;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Trie.PruningTrieStore.Modules;

namespace Nethermind.Trie.PruningTrieStore.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class PruningTrieStoreModuleTests
{
    [Flags]
    public enum Flags
    {
        None = 0,
        Drop = 1,
        Enabled = 2,
        FlatHasData = 4,
        ImportFromPruningTrieState = 8,
        Repaired = 16,
        WipedForSync = 32,
        Migrating = 64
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

    [Test]
    public void Admin_prune_reports_disabled_when_full_pruning_is_disabled()
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new InitConfig { DiagnosticMode = DiagnosticMode.MemDb }))
            .Intercept<IFlatDbConfig>((config) => config.Enabled = false)
            .Intercept<IPruningConfig>((config) => config.Mode = PruningMode.Memory)
            .Build();

        ResultWrapper<PruningStatus> result = container.Resolve<IPruningTrieStateAdminRpcModule>().admin_prune();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(result.Data, Is.EqualTo(PruningStatus.Disabled));
        }
    }

    [TestCase(Flags.None, false, Description = "Flag off -> keep")]
    [TestCase(Flags.Enabled | Flags.FlatHasData, false, Description = "Flag off even with flat in charge -> keep")]
    [TestCase(Flags.Drop | Flags.Enabled | Flags.FlatHasData, true, Description = "Flat owns a populated store -> drop")]
    [TestCase(Flags.Drop | Flags.FlatHasData, false, Description = "Flat DB disabled, node runs on patricia -> keep")]
    [TestCase(Flags.Drop | Flags.Enabled, false, Description = "Flat store still empty -> keep, or the node loses all state")]
    [TestCase(Flags.Drop | Flags.Enabled | Flags.FlatHasData | Flags.ImportFromPruningTrieState, true, Description = "Import finished and left configured -> drop; the fallback boundary stops reading the trie once flat is populated")]
    [TestCase(Flags.Drop | Flags.Enabled | Flags.FlatHasData | Flags.Repaired, false, Description = "Repaired flat may be wiped on this start -> keep")]
    [TestCase(Flags.Drop | Flags.Enabled | Flags.FlatHasData | Flags.WipedForSync, false, Description = "Interrupted wipe is redone on this start -> keep")]
    [TestCase(Flags.Drop | Flags.Enabled | Flags.FlatHasData | Flags.Migrating, false, Description = "Flat still reads what its migration has not copied -> keep")]
    public void Drops_only_when_flat_owns_a_populated_store(Flags flags, bool expected)
    {
        bool dropped = PruningTrieStoreModule.ShouldDropPruningTrieState(
            Config(flags),
            () => FlatDb(flags),
            () => LimboLogs.Instance,
            () => true);

        Assert.That(dropped, Is.EqualTo(expected));
    }

    [Test]
    public void Declines_before_touching_anything_unless_the_flag_is_set([Values] bool configRegistered)
    {
        // The state DB is registered in containers that know nothing about the flat backend, so a hard Resolve
        // of IFlatDbConfig would break them, and nothing beyond the flag may be resolved until it is known to be set.
        bool dropped = PruningTrieStoreModule.ShouldDropPruningTrieState(
            configRegistered ? Config(Flags.Enabled | Flags.FlatHasData) : null,
            () => throw new AssertionException("the flat DB must not be resolved"),
            () => throw new AssertionException("the log manager must not be resolved"),
            () => throw new AssertionException("the disk must not be touched"));

        Assert.That(dropped, Is.False);
    }

    [TestCase(true, Description = "Trie data on disk (a first drop, or one cut short) -> warn, that is what gets lost")]
    [TestCase(false, Description = "Already empty (every start after a completed drop) -> nothing to lose, stay quiet")]
    public void Warns_only_when_there_is_trie_data_to_lose(bool hasTrieData)
    {
        // TestLogger flattens every level into one list, so the level itself needs a substitute.
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        logger.IsDebug.Returns(true);

        bool dropped = PruningTrieStoreModule.ShouldDropPruningTrieState(
            Config(Flags.Drop | Flags.Enabled | Flags.FlatHasData),
            () => FlatDb(Flags.FlatHasData),
            () => new OneLoggerLogManager(new ILogger(logger)),
            () => hasTrieData);

        Assert.That(dropped, Is.True, "the deletion is unconditional so that an interrupted one completes");
        logger.Received(hasTrieData ? 1 : 0).Warn(Arg.Is<string>(s => s.Contains("irreversible", StringComparison.OrdinalIgnoreCase)));
        logger.Received(hasTrieData ? 0 : 1).Debug(Arg.Any<string>());
    }

    [TestCase(Flags.Drop | Flags.Enabled, Description = "Flat store empty -> say why the trie is kept")]
    [TestCase(Flags.Drop | Flags.FlatHasData, Description = "Flat DB disabled -> say why the trie is kept")]
    [TestCase(Flags.Drop | Flags.Enabled | Flags.FlatHasData | Flags.Repaired, Description = "Flat DB repaired -> say why the trie is kept")]
    public void Declining_is_an_info_line_not_a_warning(Flags flags)
    {
        // The flag is opt-in, so an operator who set it is owed the reason nothing happened.
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        logger.IsInfo.Returns(true);

        PruningTrieStoreModule.ShouldDropPruningTrieState(
            Config(flags),
            () => FlatDb(flags),
            () => new OneLoggerLogManager(new ILogger(logger)),
            () => throw new AssertionException("the disk must not be touched when declining"));

        logger.DidNotReceive().Warn(Arg.Any<string>());
        logger.Received(1).Info(Arg.Any<string>());
    }

    [Test]
    public void State_db_resolves_with_the_flat_gate_in_its_factory()
    {
        // The state DB factory resolves the flat columns DB to decide, so a real container is the only
        // place a dependency cycle would show up. TestNethermindModule's flat store is empty, so the gate
        // declines here and nothing is dropped.
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .Intercept<IFlatDbConfig>((cfg) =>
            {
                cfg.Enabled = true;
                cfg.DropPruningTrieState = true;
            })
            .Build();

        Assert.That(() => container.ResolveKeyed<IDb>(DbNames.State), Throws.Nothing);
    }

    [TestCase(Flags.Drop | Flags.Enabled | Flags.FlatHasData, true)]
    [TestCase(Flags.Drop | Flags.FlatHasData, false)]
    [TestCase(Flags.Enabled | Flags.FlatHasData, false)]
    [TestCase(Flags.Drop | Flags.Enabled, false)]
    public void State_db_is_opened_with_DeleteOnStart_only_when_dropping(Flags flags, bool expected)
    {
        // A MemDb ignores DeleteOnStart, so the settings handed to the factory are the only evidence.
        using TempPath tempPath = TempPath.GetTempDirectory();
        DbSettings stateDbSettings = null;
        IDbFactory dbFactory = DbFactory(tempPath.Path);
        dbFactory.CreateDb(Arg.Do<DbSettings>(settings =>
        {
            // FullPruningInnerDbFactory clones the settings as State or State{index}, hence the prefix.
            if (settings.DbName.StartsWith(nameof(DbNames.State), StringComparison.Ordinal)) stateDbSettings = settings;
        })).Returns(new MemDb());

        using IContainer container = Container(flags, dbFactory);

        container.ResolveKeyed<IDb>(DbNames.State);

        Assert.That(stateDbSettings?.DeleteOnStart, Is.EqualTo(expected));
    }

    [Test]
    public void Dropping_reclaims_the_copy_left_by_an_interrupted_full_pruning([Values] bool drop)
    {
        // Full pruning copies state/0 into state/1 and clears the loser when it finishes; interrupted, it leaves
        // both. Only the next pruning would clear the copy, and a flat node never runs one.
        using TempPath tempPath = TempPath.GetTempDirectory();
        string statePath = Path.Combine(tempPath.Path, DbNames.State);
        string live = Path.Combine(statePath, "0");
        string leftover = Path.Combine(statePath, "1");
        Directory.CreateDirectory(live);
        Directory.CreateDirectory(leftover);
        File.WriteAllBytes(Path.Combine(live, "000001.sst"), [1]);
        File.WriteAllBytes(Path.Combine(leftover, "000002.sst"), [1]);
        Flags flags = Flags.Enabled | Flags.FlatHasData | (drop ? Flags.Drop : Flags.None);

        using IContainer container = Container(flags, DbFactory(tempPath.Path));

        container.ResolveKeyed<IDb>(DbNames.State);

        // The live inner DB is RocksDB's to delete through DeleteOnStart, which the substituted factory never does.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(live), Is.True);
            Assert.That(Directory.Exists(leftover), Is.EqualTo(!drop));
        }
    }

    [TestCase(DiagnosticMode.MemDb, false)]
    [TestCase(DiagnosticMode.None, true)]
    [TestCase(DiagnosticMode.ReadOnlyDb, true)]
    public void State_db_uses_the_on_disk_full_pruning_layout_only_outside_MemDb_mode(DiagnosticMode mode, bool usesDisk)
    {
        // A node decorates the factory with DbMonitoringModule, so the MemDbFactory is never seen by its own type.
        IFileSystem fileSystem = Substitute.For<IFileSystem>();
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new InitConfig { DiagnosticMode = mode }, new MetricsConfig { Enabled = true }))
            .AddSingleton(fileSystem)
            .Build();

        AssertStateDbLayout(container, fileSystem, usesDisk);
    }

    [TestCase(DiagnosticMode.MemDb, false)]
    [TestCase(DiagnosticMode.None, true)]
    [TestCase(DiagnosticMode.ReadOnlyDb, true)]
    public void Module_without_an_init_config_reads_the_MemDb_mode_from_the_container(DiagnosticMode mode, bool usesDisk)
    {
        IFileSystem fileSystem = Substitute.For<IFileSystem>();
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new InitConfig { DiagnosticMode = mode }, new MetricsConfig { Enabled = true }))
            // Registered last, so its state DB replaces the one of the node's own module, which is given the init config.
            .AddModule(new PruningTrieStoreModule())
            .AddSingleton(fileSystem)
            .Build();

        AssertStateDbLayout(container, fileSystem, usesDisk);
    }

    private static void AssertStateDbLayout(IContainer container, IFileSystem fileSystem, bool usesDisk)
    {
        fileSystem.ClearReceivedCalls();

        IDb stateDb = container.ResolveKeyed<IDb>(DbNames.State);

        KeyValuePair<string, IDbMeta>[] tracked = [.. container.Resolve<DbMonitoringModule.DbTracker>().GetAllDbMeta()];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fileSystem.ReceivedCalls(), usesDisk ? Is.Not.Empty : Is.Empty);
            Assert.That(tracked, Has.Length.EqualTo(1));
            Assert.That(tracked[0].Key, Is.EqualTo("State"));
            Assert.That(tracked[0].Value, Is.SameAs(stateDb), "the tracker must hold the full-pruning wrapper, not an inner DB");
        }
    }

    private static IContainer Container(Flags flags, IDbFactory dbFactory) => new ContainerBuilder()
        .AddModule(new TestNethermindModule())
        .Intercept<IFlatDbConfig>((cfg) =>
        {
            cfg.Enabled = flags.HasFlag(Flags.Enabled);
            cfg.DropPruningTrieState = flags.HasFlag(Flags.Drop);
        })
        .AddSingleton<IColumnsDb<FlatDbColumns>>(FlatDb(flags))
        // Constructed before the activation policy wipes a repaired flat DB, it would latch the pre-wipe slot encoding.
        .AddSingleton<IPersistence>(static _ => throw new AssertionException("opening the state DB must not construct the flat persistence"))
        .AddSingleton<IDbFactory>(dbFactory)
        .Build();

    /// <summary>A factory that hands out MemDbs but resolves paths under <paramref name="basePath"/>, so the
    /// module's file-system checks run against a real directory instead of the working directory.</summary>
    private static IDbFactory DbFactory(string basePath)
    {
        IDbFactory dbFactory = Substitute.For<IDbFactory>();
        dbFactory.CreateDb(Arg.Any<DbSettings>()).Returns(new MemDb());
        dbFactory.GetFullDbPath(Arg.Any<DbSettings>()).Returns(ci => Path.Combine(basePath, ci.Arg<DbSettings>().DbPath));
        return dbFactory;
    }

    private static IFlatDbConfig Config(Flags flags)
    {
        IFlatDbConfig config = Substitute.For<IFlatDbConfig>();
        config.DropPruningTrieState.Returns(flags.HasFlag(Flags.Drop));
        config.Enabled.Returns(flags.HasFlag(Flags.Enabled));
        config.ImportFromPruningTrieState.Returns(flags.HasFlag(Flags.ImportFromPruningTrieState));
        return config;
    }

    private static SpyFlatColumnsDb FlatDb(Flags flags)
    {
        SpyFlatColumnsDb flatDb = new() { WasRepairedOnOpen = flags.HasFlag(Flags.Repaired) };
        if (flags.HasFlag(Flags.FlatHasData))
            new RocksDbPersistence(flatDb, LimboLogs.Instance, NullTrieNodeLog.Instance, SnapSstIngestion.Disabled).CreateWriteBatch(StateId.PreGenesis, new StateId(1, Keccak.Zero), WriteFlags.None).Dispose();
        if (flags.HasFlag(Flags.Migrating))
            BasePersistence.WriteMigrationCursor(flatDb.GetColumnDb(FlatDbColumns.Metadata), MigrationCursor.Start);
        if (flags.HasFlag(Flags.WipedForSync))
            SpyFlatColumnsDb.MarkWipedForSync(flatDb);
        return flatDb;
    }
}
