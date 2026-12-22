// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Sync;
using Nethermind.Blockchain;
using Nethermind.Blockchain.FullPruning;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Timers;
using Nethermind.Db;
using Nethermind.Db.FullPruning;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using Nethermind.Trie.PruningTrieStore;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// What an Arkiv node is composed with, as Nethermind starts one: the configuration read as the runner reads it (the
/// command line over a preset), the plugin made by the plugin loader, and Nethermind's modules with the plugin's. The
/// settings an Arkiv node cannot run with are refused during composition, as the plugin's module is taken, before the
/// synchronizer chooses its feeds.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ArkivStartupTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-startup-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    /// <summary>An Arkiv node that executes every block, as the presets set it up, with a pruning mode of its own or none.</summary>
    private static string Executing(string? pruningMode) =>
        """{ "Arkiv": { "Enabled": true }, "FlatDb": { "Enabled": false }, "Sync": { "FastSync": false, "SnapSync": false }"""
        + (pruningMode is null ? "" : $$""", "Pruning": { "Mode": "{{pruningMode}}" }""")
        + " }";

    [TestCase(null, TestName = "Full_pruning_is_refused_as_the_node_is_composed(inherited Hybrid)")]
    [TestCase("Hybrid", TestName = "Full_pruning_is_refused_as_the_node_is_composed(Hybrid)")]
    [TestCase("Full", TestName = "Full_pruning_is_refused_as_the_node_is_composed(Full)")]
    public async Task Full_pruning_is_refused_as_the_node_is_composed(string? mode)
    {
        IConfigProvider config = Json(Executing(mode));
        INethermindPlugin plugin = await ArkivPluginOf(config);

        InvalidConfigurationException refused = Assert.Throws<InvalidConfigurationException>(() => Compose(config, plugin).Dispose())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.ExitCode, Is.EqualTo(ExitCodes.ConflictingConfigurations));
            Assert.That(refused.Message, Does.Contain($"Pruning.Mode={mode ?? "Hybrid"}")
                .And.Contain("Set Pruning.Mode=Memory, as --config rabdi does, or Pruning.Mode=None"));
        }
    }

    /// <summary>
    /// Fast or snap sync without <see cref="IArkivConfig.StateSync"/> is refused before the synchronizer chooses its feeds
    /// from those settings: the node would wait for a state nothing fetches.
    /// </summary>
    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task Fast_or_snap_sync_without_state_sync_is_refused_before_the_bodies_feed_is_made(bool fastSync, bool snapSync)
    {
        IConfigProvider config = Preset("rabdi", ("Sync.FastSync", fastSync.ToString()), ("Sync.SnapSync", snapSync.ToString()));
        INethermindPlugin plugin = await ArkivPluginOf(config);

        InvalidConfigurationException refused = Assert.Throws<InvalidConfigurationException>(() =>
        {
            using IContainer node = Compose(config, plugin);
            _ = node.Resolve<ISyncFeed<BodiesSyncBatch>>();
        })!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.ExitCode, Is.EqualTo(ExitCodes.ConflictingConfigurations));
            // Snap sync turns fast sync on (SyncConfig.FastSync).
            Assert.That(refused.Message, Does.StartWith($"Arkiv: Sync.FastSync=true and Sync.SnapSync={(snapSync ? "true" : "false")} need Arkiv.StateSync=true, which sets both"));
        }
    }

    [TestCase("Arkiv.EntityHistory", "true", ExitCodes.ConflictingConfigurations, "cannot keep Arkiv.EntityHistory=true: a state from a peer has no history. Set Arkiv.EntityHistory=false")]
    [TestCase("Arkiv.MaxStateSyncBytes", "0", ExitCodes.ForbiddenOptionValue, "with Arkiv.StateSync=true set a positive number of bytes")]
    [TestCase("Arkiv.MaxStateSyncBytes", "-1", ExitCodes.ForbiddenOptionValue, "with Arkiv.StateSync=true set a positive number of bytes")]
    public async Task State_sync_with_a_setting_it_cannot_work_with_is_refused_as_the_node_is_composed(string setting, string value, int exitCode, string whatToDo)
    {
        IConfigProvider config = Preset("rabdi", ("Arkiv.StateSync", "true"), (setting, value));
        INethermindPlugin plugin = await ArkivPluginOf(config);

        InvalidConfigurationException refused = Assert.Throws<InvalidConfigurationException>(() => Compose(config, plugin).Dispose())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.ExitCode, Is.EqualTo(exitCode));
            Assert.That(refused.Message, Does.Contain(whatToDo));
        }
    }

    /// <summary>
    /// State sync is for a node whose store is at genesis: with blocks executed over it, the start is refused, since
    /// nothing could then give the node a state. One whose state came from a peer keeps starting with the setting on.
    /// </summary>
    [TestCase(0, false, true)]
    [TestCase(1, false, false)]
    [TestCase(1, true, true)]
    public async Task State_sync_starts_only_over_a_store_at_genesis_or_one_it_installed(int executed, bool installed, bool starts)
    {
        MemDb db = new();
        ArkivConfig arkiv = RabdiFixture.Config(_directory, entityHistory: false);
        using (ArkivChain earlier = RabdiFixture.OpenChain(arkiv, new InitConfig { BaseDbPath = _directory }, db, RabdiFixture.BlockTreeOver(RabdiFixture.Blocks.ToDictionary(b => b.Hash!))))
        {
            for (int n = 1; n <= executed; n++) earlier.Execute(RabdiFixture.Blocks[n - 1], commit: true);
        }
        // The record an install leaves (ArkivChain.InstalledState), here of block 1.
        if (installed) db.Set([0x05, (byte)'S'], [0, 0, 0, 0, 0, 0, 0, 1, .. RabdiFixture.Blocks[0].Hash!.Bytes, 2]);
        IConfigProvider config = Preset("rabdi", ("Arkiv.StateSync", "true"));
        INethermindPlugin plugin = await ArkivPluginOf(config);

        using IContainer node = Compose(config, plugin, db);
        if (starts) Assert.That(node.Resolve<ArkivChain>().Head.Number, Is.EqualTo((ulong)executed));
        else Assert.That(() => node.Resolve<ArkivChain>(), Throws.InnerException.TypeOf<InvalidConfigurationException>()
            .And.InnerException.Message.Contains("this one executed its own way to block 1: remove Arkiv.StateSync to go on from there"));
    }

    /// <summary>
    /// Simulated block production, which builds a payload at the forkchoice update applied before attributes with
    /// withdrawals are refused, is refused during composition.
    /// </summary>
    [Test]
    public async Task Simulated_block_production_is_refused_as_the_node_is_composed()
    {
        IConfigProvider config = Preset("rabdi", ("Merge.SimulateBlockProduction", "true"));
        INethermindPlugin plugin = await ArkivPluginOf(config);

        InvalidConfigurationException refused = Assert.Throws<InvalidConfigurationException>(() => Compose(config, plugin).Dispose())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.ExitCode, Is.EqualTo(ExitCodes.ConflictingConfigurations));
            Assert.That(refused.Message, Does.StartWith("Arkiv cannot simulate block production").And.Contain("Merge.SimulateBlockProduction=true"));
        }
    }

    /// <summary>
    /// Both shipped presets compose, with fast bodies off, and with no full pruner: <c>admin_prune</c> finds none to
    /// start and no automatic trigger is made, even with one configured. Neither simulates block production.
    /// </summary>
    [TestCase("rabdi", PruningMode.Memory)]
    [TestCase("rabdi_archive", PruningMode.None)]
    public async Task A_shipped_preset_composes_without_full_pruning(string preset, PruningMode mode)
    {
        RabdiFixture.IgnoreOnWindows();
        IConfigProvider config = Preset(preset, ("Pruning.FullPruningTrigger", nameof(FullPruningTrigger.StateDbSize)));
        INethermindPlugin plugin = await ArkivPluginOf(config);

        using IContainer node = Compose(config, plugin);
        (FullPruner? pruner, PruningStatus manual, ITimerFactory timers) = FullPruning(config);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.GetConfig<IPruningConfig>().Mode, Is.EqualTo(mode));
            Assert.That(config.GetConfig<IMergeConfig>().SimulateBlockProduction, Is.False);
            Assert.That(node.Resolve<ISyncFeed<BodiesSyncBatch>>(), Is.InstanceOf<NoopSyncFeed<BodiesSyncBatch>>());
            Assert.That(pruner, Is.Null, "no full pruner");
            Assert.That(manual, Is.EqualTo(PruningStatus.Disabled), "admin_prune");
            Assert.That(timers.ReceivedCalls(), Is.Empty, "no automatic trigger");
        }
    }

    /// <summary>
    /// <c>--config rabdi --Arkiv.StateSync=true</c> is the whole recipe: the node syncs headers first and downloads fast
    /// bodies, which it chooses by the sync settings the plugin turns on.
    /// </summary>
    [Test]
    public async Task State_sync_turns_fast_and_snap_sync_on_before_the_synchronizer_reads_them()
    {
        RabdiFixture.IgnoreOnWindows();
        IConfigProvider config = Preset("rabdi", ("Arkiv.StateSync", "true"));
        INethermindPlugin plugin = await ArkivPluginOf(config);

        using IContainer node = Compose(config, plugin);
        ISyncConfig sync = node.Resolve<ISyncConfig>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((sync.FastSync, sync.SnapSync), Is.EqualTo((true, true)));
            Assert.That(node.Resolve<ISyncFeed<BodiesSyncBatch>>(), Is.InstanceOf<BodiesSyncFeed>());
            Assert.That(node.Resolve<IStateSyncRunner>(), Is.InstanceOf<ArkivStateSyncRunner>());
        }
    }

    /// <summary>Without Arkiv, the default pruning (Hybrid) keeps its full pruner, which <c>admin_prune</c> and an automatic trigger reach.</summary>
    [Test]
    public async Task Full_pruning_without_Arkiv_is_unchanged()
    {
        IConfigProvider config = Json("""{ "Pruning": { "FullPruningTrigger": "StateDbSize" } }""");
        PluginLoader loader = new("plugins", Substitute.For<IFileSystem>(), LimboLogs.Instance.GetClassLogger<ArkivStartupTests>(), typeof(ArkivPlugin));
        loader.Load();

        IList<INethermindPlugin> plugins = await loader.LoadPlugins(config, Rabdi());
        (FullPruner? pruner, PruningStatus manual, ITimerFactory timers) = FullPruning(config);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(plugins, Is.Empty, "Arkiv is off");
            Assert.That(config.GetConfig<IPruningConfig>().Mode, Is.EqualTo(PruningMode.Hybrid));
            Assert.That(pruner, Is.Not.Null, "a full pruner");
            Assert.That(manual, Is.Not.EqualTo(PruningStatus.Disabled), "admin_prune reaches it");
            Assert.That(timers.ReceivedCalls(), Is.Not.Empty, "the automatic trigger");
        }
        pruner?.Dispose();
    }

    [TestCase(false, false, false)]
    [TestCase(true, false, true)]
    [TestCase(false, true, true)]
    [TestCase(true, true, true)]
    public async Task Arkiv1_is_advertised_as_the_node_is_composed(bool serveState, bool stateSync, bool advertised)
    {
        RabdiFixture.IgnoreOnWindows();
        IConfigProvider config = Preset("rabdi", ("Arkiv.ServeState", serveState.ToString()), ("Arkiv.StateSync", stateSync.ToString()));
        INethermindPlugin plugin = await ArkivPluginOf(config);

        using IContainer node = Compose(config, plugin);
        HashSet<Capability> capabilities = [];
        node.Resolve<ArkivCapabilityResolver>().Resolve(capabilities);
        Assert.That(capabilities.Contains(new Capability(ArkivSyncProtocol.Code, ArkivSyncProtocol.Version)), Is.EqualTo(advertised));
    }

    /// <summary>The state reads share a bounded number of places; the read after the last one waits for up to <c>JsonRpc.Timeout</c>.</summary>
    [Test]
    public async Task State_reads_beyond_the_bound_wait_for_a_place()
    {
        RabdiFixture.IgnoreOnWindows();
        IConfigProvider config = Preset("rabdi", ("JsonRpc.Timeout", "100"));
        using IContainer node = Compose(config, await ArkivPluginOf(config));
        IRpcModuleProvider modules = node.Resolve<IRpcModuleProvider>();
        RpcModuleProvider.ResolvedMethodInfo[] reads = [.. ((string[])["arkiv_query", "arkiv_getEntity", "arkiv_debugEntityExists", "arkiv_getEntityCount"]).Select(m => modules.Resolve(m)!)];

        List<IRpcModule> places = [];
        for (int i = 0; i < ArkivModule.MaxConcurrentReads; i++) places.Add(await modules.Rent(reads[i % reads.Length]));

        foreach (RpcModuleProvider.ResolvedMethodInfo read in reads)
            Assert.That(async () => await modules.Rent(read).AsTask().WaitAsync(TimeSpan.FromSeconds(10)), Throws.TypeOf<ModuleRentalTimeoutException>());
        modules.Return(reads[0], places[0]);
        Assert.That(await modules.Rent(reads[0]), Is.SameAs(places[0]));
    }

    /// <summary>
    /// The node the plugin composes puts <see cref="ArkivForkchoiceUpdatedHandler"/> over the Merge plugin's forkchoice
    /// handler: over the engine API, a forkchoice update whose payload attributes carry a withdrawal moves the head and
    /// is then refused as invalid payload attributes (-38003), with no payload started.
    /// </summary>
    [Test]
    public async Task Forkchoice_updates_with_withdrawals_are_refused_over_the_engine_api_of_a_composed_node()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block parent = await host.ProduceAndImport();
        Block next = await host.Produce();
        Assert.That((await host.NewPayload(next)).Status, Is.EqualTo(PayloadStatus.Valid));
        PayloadAttributes attributes = ArkivHost.NextAttributes(next.Header);
        attributes.Withdrawals = [new Withdrawal { Index = 0, ValidatorIndex = 1, Address = TestItem.AddressB, AmountInGwei = 1 }];

        ResultWrapper<ForkchoiceUpdatedV1Result> result = await host.Engine.engine_forkchoiceUpdatedV3(new ForkchoiceStateV1(next.Hash!, parent.Hash!, parent.Hash!), attributes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Container.Resolve<IForkchoiceUpdatedHandler>(), Is.InstanceOf<ArkivForkchoiceUpdatedHandler>());
            Assert.That(result.ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidPayloadAttributes), result.Result.Error);
            Assert.That(host.BlockTree.Head!.Hash, Is.EqualTo(next.Hash), "the forkchoice state applies");
            Assert.That(await host.Container.Resolve<IPayloadPreparationService>().GetPayload(attributes.GetPayloadId(next.Header)), Is.Null, "no payload started");
        }
    }

    /// <summary>The plugin with a library that is not Arkiv's in place of its own is refused as the node is composed.</summary>
    [Test]
    public void A_node_without_a_usable_native_library_is_refused_as_it_is_composed()
    {
        object module = Activator.CreateInstance(new OtherNativeLibrary().LoadFromAssemblyPath(typeof(ArkivModule).Assembly.Location).GetType(typeof(ArkivModule).FullName!)!, Rabdi(), 0)!;

        InvalidConfigurationException refused = Assert.Throws<InvalidConfigurationException>(() => new ContainerBuilder().AddModule((Autofac.Core.IModule)module).Build())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.ExitCode, Is.EqualTo(ExitCodes.ConflictingConfigurations));
            Assert.That(refused.Message, Does.StartWith("Arkiv has no usable native library on this platform: ").And.Contain("arkiv_abi_version"));
        }
    }

    /// <summary>Loads the plugin and its bindings a second time, with this process itself as the library they ask for.</summary>
    private sealed class OtherNativeLibrary : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name) =>
            name.Name == typeof(ArkivNative).Assembly.GetName().Name ? LoadFromAssemblyPath(typeof(ArkivNative).Assembly.Location) : null;

        protected override nint LoadUnmanagedDll(string name) => NativeLibrary.GetMainProgramHandle();
    }

    /// <summary>The configuration as the runner reads it for <c>--config <paramref name="preset"/></c>: the command line first, then the built-in preset.</summary>
    private IConfigProvider Preset(string preset, params (string Key, string Value)[] args) =>
        Configure(BuiltInConfigs.Open(preset) ?? throw new ArgumentException($"no built-in configuration {preset}"), args);

    /// <summary>The configuration as the runner reads it from a configuration file holding <paramref name="json"/>.</summary>
    private IConfigProvider Json(string json) => Configure(new MemoryStream(Encoding.UTF8.GetBytes(json)), []);

    private IConfigProvider Configure(Stream file, (string Key, string Value)[] args)
    {
        // The node's files in the test's directory, and Arkiv's genesis from the test binary's.
        Dictionary<string, string> settings = new()
        {
            ["Init.BaseDbPath"] = Path.Combine(_directory, "db"),
            ["Arkiv.GenesisFile"] = RabdiFixture.GenesisFile,
            ["Arkiv.StoreDirectory"] = _directory,
        };
        foreach ((string key, string value) in args) settings[key] = value;
        ConfigProvider provider = new();
        provider.AddSource(new ArgsConfigSource(settings));
        using (file) provider.AddSource(new JsonConfigSource(file));
        provider.Initialize();
        return provider;
    }

    private static ChainSpec Rabdi() =>
        new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile(RabdiFixture.GenesisFile);

    /// <summary>The Arkiv plugin as the plugin loader makes it from <paramref name="config"/>.</summary>
    private static async Task<INethermindPlugin> ArkivPluginOf(IConfigProvider config)
    {
        PluginLoader loader = new("plugins", Substitute.For<IFileSystem>(), LimboLogs.Instance.GetClassLogger<ArkivStartupTests>(), typeof(ArkivPlugin));
        loader.Load();
        IList<INethermindPlugin> plugins = await loader.LoadPlugins(config, Rabdi());
        Assert.That(plugins, Has.Count.EqualTo(1).And.All.InstanceOf<ArkivPlugin>());
        return plugins[0];
    }

    /// <summary>Nethermind's modules and the plugin's, as the runner composes a node; the plugin's module is taken first.</summary>
    private IContainer Compose(IConfigProvider config, INethermindPlugin plugin, IDb? arkivDb = null)
    {
        Autofac.Core.IModule arkiv = plugin.Module!;
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new PseudoNethermindModule(Rabdi(), config, LimboLogs.Instance))
            .AddModule(new TestEnvironmentModule(TestItem.PrivateKeyA, _directory))
            .AddModule(arkiv);
        if (arkivDb is not null) builder.AddKeyedSingleton<IDb>(ArkivModule.DbName, arkivDb);
        return builder.Build();
    }

    /// <summary>
    /// Full pruning as the node sets it up (<c>PruningTrieStateFactory</c>) over a state database that can be pruned: the
    /// pruner the factory makes, what <c>admin_prune</c> answers, and the timers an automatic trigger asked for.
    /// </summary>
    private (FullPruner? Pruner, PruningStatus Manual, ITimerFactory Timers) FullPruning(IConfigProvider config)
    {
        IDb stateDb = Substitute.For<IDb, IFullPruningDb>();
        ((IFullPruningDb)stateDb).GetPath(Arg.Any<string>()).Returns(_directory);
        IDbProvider dbs = Substitute.For<IDbProvider>();
        dbs.StateDb.Returns(stateDb);
        ITimerFactory timers = Substitute.For<ITimerFactory>();
        CompositePruningTrigger triggers = new();
        FullPrunerFactory factory = new(
            config.GetConfig<IInitConfig>(),
            config.GetConfig<IPruningConfig>(),
            dbs,
            Substitute.For<IBlockTree>(),
            new StateBoundaryStore(new MemDb(), new MemDb(), null),
            Substitute.For<INodeStorageFactory>(),
            Substitute.For<INodeStorage>(),
            Substitute.For<IProcessExitSource>(),
            Rabdi(),
            new RealFileSystem(),
            timers,
            triggers,
            LimboLogs.Instance);

        FullPruner? pruner = factory.Create(Substitute.For<IWorldStateManager>(), Substitute.For<IPruningTrieStore>());
        ManualPruningTrigger manual = new();
        triggers.Add(manual);
        PruningStatus status = new PruningTrieStateAdminRpcModule(manual).admin_prune().Data;
        return (pruner, status, timers);
    }
}
