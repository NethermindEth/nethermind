// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autofac;
using Nethermind.Api;
using Nethermind.Api.Monitoring;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Config.Test;
using Nethermind.Consensus;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Int256;
using Nethermind.Db;
using Nethermind.Db.LogIndex;
using Nethermind.EthStats;
using Nethermind.Evm.State;
using Nethermind.Init.Snapshot;
using Nethermind.JsonRpc;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery;
using Nethermind.Stats.Model;
using Nethermind.Db.Rocks.Config;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State;
using Nethermind.TxPool;
using Nethermind.Xdc.Spec;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Runner.Test;

[Parallelizable(ParallelScope.All)]
public class ConfigFilesTests : ConfigFileTestsBase
{
    [TestCase("*")]
    public void Required_config_files_exist(string configWildcard)
    {
        foreach (string configFile in Resolve(configWildcard))
        {
            using Stream? stream = BuiltInConfigs.Open(configFile);
            Assert.That(stream, Is.Not.Null, configFile);
        }
    }

    // maybe leave in test since deprecation has not fully happened?
    [TestCase("validators", true)]
    [TestCase("poacore_validator.json", true)]
    [TestCase("spaceneth", false)]
    [TestCase("archive", false)]
    [TestCase("fast", true)]
    [TestCase("rabdi.json", false)]
    public void Sync_defaults_are_correct(string configWildcard, bool fastSyncEnabled) => Test<ISyncConfig, bool>(configWildcard, static c => c.FastSync, fastSyncEnabled);

    [TestCase("archive")]
    public void Archive_configs_have_pruning_turned_off(string configWildcard) => Test<IPruningConfig, PruningMode>(configWildcard, static c => c.Mode, PruningMode.None);

    [TestCase("mainnet_archive.json")]
    [TestCase("gnosis_archive.json")]
    public void Archive_presets_carry_a_disabled_flat_history_snapshot(string configFile)
    {
        ISnapshotConfig snapshotConfig = GetConfigFromFile<ISnapshotConfig>(configFile);
        IFlatDbConfig flatDbConfig = GetConfigFromFile<IFlatDbConfig>(configFile);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshotConfig.Enabled, Is.False, configFile);
            Assert.That(snapshotConfig.Streaming, Is.True, configFile);
            Assert.That(snapshotConfig.StreamingConnections, Is.InRange(1, 16), configFile);
            Assert.That(snapshotConfig.SnapshotFileName, Does.EndWith(".tar.zst"), configFile);
            Assert.That(snapshotConfig.DownloadUrl, Does.StartWith("https://").And.EndWith($"/{snapshotConfig.SnapshotFileName}"), configFile);
            Assert.That(snapshotConfig.Checksum, Does.Match("^0x[0-9a-f]{64}$"), configFile);
            Assert.That(flatDbConfig.Enabled, Is.True, configFile);
            Assert.That(flatDbConfig.HistoryEnabled, Is.True, configFile);
        }
    }

    [Test]
    public void Fast_sync_without_snap_stays_on_patricia()
    {
        int fastWithoutSnapConfigs = 0;
        foreach (string configFile in AllConfigFiles())
        {
            ISyncConfig sync = GetConfigFromFile<ISyncConfig>(configFile);
            if (!sync.FastSync || sync.SnapSync)
                continue;

            fastWithoutSnapConfigs++;
            Assert.That(GetConfigFromFile<IFlatDbConfig>(configFile).Enabled, Is.False, configFile);
        }

        Assert.That(fastWithoutSnapConfigs, Is.GreaterThan(0));
    }

    [TestCase("archive", true)]
    [TestCase("fast", true)]
    [TestCase("spaceneth", false)]
    public void Sync_is_disabled_when_needed(string configWildcard, bool isSyncEnabled) => Test<ISyncConfig, bool>(configWildcard, static c => c.SynchronizationEnabled, isSyncEnabled);

    [TestCase("archive", true)]
    [TestCase("fast", true)]
    [TestCase("spaceneth", false)]
    public void Networking_is_disabled_when_needed(string configWildcard, bool isEnabled) => Test<ISyncConfig, bool>(configWildcard, static c => c.NetworkingEnabled, isEnabled);

    [TestCase("sepolia", "ws://localhost:3000/api")]
    [TestCase("mainnet", "wss://ethstats.net/api")]
    [TestCase("poacore", "ws://localhost:3000/api")]
    [TestCase("gnosis", "ws://localhost:3000/api")]
    [TestCase("spaceneth", "ws://localhost:3000/api")]
    [TestCase("volta", "ws://localhost:3000/api")]
    public void Ethstats_values_are_correct(string configWildcard, string host)
    {
        Test<IEthStatsConfig, bool>(configWildcard, static c => c.Enabled, false);
        Test<IEthStatsConfig, string?>(configWildcard, static c => c.Server, host);
        Test<IEthStatsConfig, string?>(configWildcard, static c => c.Secret, "secret");
        Test<IEthStatsConfig, string?>(configWildcard, static c => c.Contact, "hello@nethermind.io");
    }

    [TestCase("aura ^archive", false)]
    public void Geth_limits_configs_are_correct(string configWildcard, bool useGethLimitsInFastSync) => Test<ISyncConfig, bool>(configWildcard, static c => c.UseGethLimitsInFastBlocks, useGethLimitsInFastSync);

    [TestCase("mainnet", "0xd4e56740f876aef8c010b86a40d5f56745a118d0906a34e69aec8c0db1cb8fa3")]
    [TestCase("poacore", "0x39f02c003dde5b073b3f6e1700fc0b84b4877f6839bb23edadd3d2d82a488634")]
    [TestCase("gnosis", "0x4f1dd23188aab3a76b463e4af801b52b1248ef073c648cbdc4c9333d3da79756")]
    [TestCase("volta", "0xebd8b413ca7b7f84a8dd20d17519ce2b01954c74d94a0a739a3e416abe0e43e5")]
    public void Genesis_hash_is_correct(string configWildcard, string genesisHash) => Test<IInitConfig, string?>(configWildcard, static c => c.GenesisHash, genesisHash);

    [TestCase("spaceneth", true)]
    [TestCase("validators", true)]
    [TestCase("^validators ^spaceneth", false)]
    public void Mining_defaults_are_correct(string configWildcard, bool defaultValue = false) => Test<IMiningConfig, bool>(configWildcard, static c => c.Enabled, defaultValue);

    [TestCase("*")]
    public void Eth_stats_disabled_by_default(string configWildcard) => Test<IEthStatsConfig, bool>(configWildcard, static c => c.Enabled, false);

    [TestCase("mainnet archive", 2147483648UL, 536870912UL)]
    [TestCase("^archive", 536870912UL, 134217728UL)]
    public void Db_cache_values_are_correct(string configWildcard, ulong sharedBlockCacheSize, ulong stateDbRowCacheSize)
    {
        Test<IDbConfig, ulong>(configWildcard, static c => c.SharedBlockCacheSize, sharedBlockCacheSize);
        Test<IDbConfig, ulong?>(configWildcard, static c => c.StateDbRowCacheSize, stateDbRowCacheSize);
    }

    [Test]
    public void Removed_memory_hint_settings_are_accepted_and_reported_as_deprecated()
    {
        Dictionary<string, string> variables = new()
        {
            { "NETHERMIND_INITCONFIG_MEMORYHINT", "2000000000" },
            { "NETHERMIND_DBCONFIG_SKIPMEMORYHINTSETTING", "true" },
            { "NETHERMIND_SYNCCONFIG_FASTBLOCKS", "true" },
            // Changes the derived, obsolete Pruning.Enabled without setting it.
            { "NETHERMIND_PRUNINGCONFIG_MODE", "None" }
        };
        IEnvironment environment = Substitute.For<IEnvironment>();
        environment.GetEnvironmentVariables().Returns(variables);
        environment.GetEnvironmentVariable(Arg.Any<string>()).Returns(static c => null);
        foreach ((string name, string value) in variables)
            environment.GetEnvironmentVariable(name).Returns(value);

        ConfigProvider configProvider = new();
        configProvider.AddSource(new EnvConfigSource(environment));
        configProvider.Initialize();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(configProvider.FindIncorrectSettings().Errors, Is.Empty);
            Assert.That(configProvider.GetObsoleteSettingWarnings(), Is.EquivalentTo(new[]
            {
                "Init.MemoryHint is deprecated: Has no effect. Set Db.SharedBlockCacheSize to set the database cache size.",
                "Db.SkipMemoryHintSetting is deprecated: Has no effect.",
                "Sync.FastBlocks is deprecated."
            }));
            Assert.That(configProvider.GetNonDefaultValues().Select(static v => v.Name),
                Has.None.EqualTo("MemoryHint").And.None.EqualTo("SkipMemoryHintSetting"));
        }
    }

    [TestCase("*")]
    public void Built_in_configs_set_no_obsolete_settings(string configWildcard)
    {
        foreach (TestConfigProvider configProvider in GetConfigProviders(configWildcard))
        {
            Assert.That(configProvider.GetObsoleteSettingWarnings(), Is.Empty, configProvider.FileName);
        }
    }

    [TestCase("*")]
    public void Metrics_disabled_by_default(string configWildcard)
    {
        Test<IMetricsConfig, bool>(configWildcard, static c => c.Enabled, false);
        Test<IMetricsConfig, string>(configWildcard, static c => c.NodeName.ToUpperInvariant(), static (cf, p) => cf.Replace("_", " ").Replace(".json", "").ToUpperInvariant().Replace("POACORE", "POA CORE"));
        Test<IMetricsConfig, int>(configWildcard, static c => c.IntervalSeconds, 5);
        Test<IMetricsConfig, string?>(configWildcard, static c => c.PushGatewayUrl, (string?)null);
        Test<IMetricsConfig, string?>(configWildcard, static c => c.PushGatewayUsername, (string?)null);
        Test<IMetricsConfig, string?>(configWildcard, static c => c.PushGatewayPassword, (string?)null);
    }

    [TestCase("^spaceneth ^volta", 50)]
    [TestCase("spaceneth", 4)]
    [TestCase("volta", 25)]
    public void Network_defaults_are_correct(string configWildcard, int activePeers = 50)
    {
        Test<INetworkConfig, int>(configWildcard, static c => c.DiscoveryPort, 30303);
        Test<INetworkConfig, int>(configWildcard, static c => c.P2PPort, 30303);
        Test<INetworkConfig, string?>(configWildcard, static c => c.ExternalIp, (string?)null);
        Test<INetworkConfig, string?>(configWildcard, static c => c.ExternalIpV4, (string?)null);
        Test<INetworkConfig, string?>(configWildcard, static c => c.ExternalIpV6, (string?)null);
        Test<INetworkConfig, string?>(configWildcard, static c => c.LocalIp, (string?)null);
        Test<INetworkConfig, int>(configWildcard, static c => c.MaxActivePeers, activePeers);
    }

    [TestCase("*")]
    public void Network_diag_tracer_disabled_by_default(string configWildcard) => Test<INetworkConfig, bool>(configWildcard, static c => c.DiagTracerEnabled, false);

    [TestCase("mainnet", 2048)]
    [TestCase("hoodi", 1024)]
    [TestCase("sepolia", 1024)]
    [TestCase("gnosis", 2048)]
    [TestCase("poacore", 2048)]
    [TestCase("energy", 2048)]
    [TestCase("chiado", 1024)]
    [TestCase("^mainnet ^spaceneth ^volta ^energy ^poacore ^gnosis", 1024)]
    [TestCase("spaceneth", 128)]
    public void Tx_pool_defaults_are_correct(string configWildcard, int poolSize) => Test<ITxPoolConfig, int>(configWildcard, static c => c.Size, poolSize);

    [TestCase("spaceneth", true)]
    [TestCase("gnosis", true)]
    [TestCase("mainnet", true)]
    [TestCase("sepolia", true)]
    [TestCase("hoodi", true)]
    [TestCase("chiado", true)]
    [TestCase("^spaceneth ^mainnet ^gnosis ^sepolia ^hoodi ^chiado", false)]
    public void Json_defaults_are_correct(string configWildcard, bool jsonEnabled)
    {
        Test<IJsonRpcConfig, bool>(configWildcard, static c => c.Enabled, jsonEnabled);
        Test<IJsonRpcConfig, int>(configWildcard, static c => c.Port, 8545);
        Test<IJsonRpcConfig, string>(configWildcard, static c => c.Host, "127.0.0.1");
    }

    [TestCase("taiko-alethia.json", false)]
    [TestCase("taiko-hoodi.json", false)]
    [TestCase("surge-hoodi.json", false)]
    [TestCase("*", true)]
    public void StrictHexFormat_is_lenient_only_for_taiko_and_surge(string configWildcard, bool strict) =>
        Test<IJsonRpcConfig, bool>(configWildcard, static c => c.StrictHexFormat, strict);

    [TestCase("sepolia", DiscoveryVersion.V5)]
    [TestCase("hoodi", DiscoveryVersion.V5)]
    [TestCase("mainnet", DiscoveryVersion.All)]
    public void Discovery_versions_are_correct(string configWildcard, DiscoveryVersion discoveryVersion) =>
        Test<IDiscoveryConfig, DiscoveryVersion>(configWildcard, static c => c.DiscoveryVersion, discoveryVersion);

    [Test]
    public void Chiado_discovery_bootnodes_are_correct()
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile("chiado.json");
        Assert.That(chainSpec.Bootnodes, Is.Not.Empty);

        foreach (NetworkNode bootnode in chainSpec.Bootnodes)
        {
#pragma warning disable NUnit2045 // The bootnode must be an ENR before decoding its ENR payload.
            Assert.That(bootnode.IsEnr, Is.True, bootnode.ToString());
#pragma warning restore NUnit2045
            Assert.That(Node.TryFromDiscoveryEnr(bootnode.Enr!, out _), Is.True, bootnode.ToString());
        }
    }

    [Test]
    public void Deprecated_discovery_bootnodes_are_merged_into_network_bootnodes()
    {
        const string bootnode = "enode://04fb7acb86f47b64298374b5ccb3c2959f1e5e9362158e50e0793c261518ffe83759d8295ca4a88091d4726d5f85e6276d53ae9ef4f35b8c4c0cc6b99c8c0537@40.70.214.166:40303";
        ConfigProvider configProvider = GetConfigProvider("hoodi.json");
        configProvider.AddSource(new ArgsConfigSource(new Dictionary<string, string> { ["Discovery.Bootnodes"] = bootnode }));
        IInitConfig initConfig = configProvider.GetConfig<IInitConfig>();
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance)
            .LoadEmbeddedOrFromFile(initConfig.ChainSpecPath);
        TestLogger logger = new();
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(configProvider, chainSpec, useTestSpecProvider: false))
            .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger)))
            .Build();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.Resolve<INetworkConfig>().Bootnodes.Select(static node => node.ToString()), Does.Contain(bootnode));
            Assert.That(logger.LogList, Has.Some.Contains("Discovery.Bootnodes is deprecated"));
        }
    }

    [TestCase("sepolia.json", 5)]
    [TestCase("sepolia_archive.json", 5)]
    [TestCase("hoodi.json", 5)]
    [TestCase("hoodi_archive.json", 5)]
    [TestCase("mainnet.json", 30)]
    [TestCase("mainnet_archive.json", 30)]
    [TestCase("mainnet_aztec.json", 30)]
    public void Presets_use_shared_bootnodes_and_preserve_genesis(string configFile, int expectedBootnodeCount)
    {
        ConfigProvider configProvider = GetConfigProvider(configFile);
        IInitConfig initConfig = configProvider.GetConfig<IInitConfig>();
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance)
            .LoadEmbeddedOrFromFile(initConfig.ChainSpecPath);
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(configProvider, chainSpec, useTestSpecProvider: false))
            .Build();
        NetworkNode[] bootnodes = container.Resolve<INetworkConfig>().Bootnodes;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bootnodes, Has.Length.EqualTo(expectedBootnodeCount));
            Assert.That(bootnodes.Select(static node => node.ToString()),
                Is.EqualTo(chainSpec.Bootnodes.Select(static node => node.ToString())));
        }

        foreach (NetworkNode bootnode in bootnodes)
        {
            if (bootnode.IsEnr)
                Assert.That(Node.TryFromDiscoveryEnr(bootnode.Enr, out _), Is.True, bootnode.ToString());
            else
                Assert.That(bootnode.IsEnode, Is.True, bootnode.ToString());
        }

        using ILifetimeScope processingScope = container.BeginLifetimeScope(builder => builder
            .AddSingleton<IWorldStateScopeProvider>(container.Resolve<IWorldStateManager>().GlobalWorldState));
        IWorldState worldState = processingScope.Resolve<IWorldState>();
        using IDisposable stateScope = worldState.BeginScope(IWorldState.PreGenesis);
        Block genesis = processingScope.Resolve<IGenesisBuilder>().Build();

        Assert.That(genesis.Hash!.ToString(), Is.EqualTo(initConfig.GenesisHash));
    }

    // Rabdi's execution-layer watchers as the network publishes them: Arkiv-Network/db-chain-networks at 246ab485,
    // networks/testnet/rabdi/p2p.yaml, lines 2-11 (el_enodes).
    private static readonly string[] RabdiPublishedEnodes =
    [
        "enode://d7a736b0078af1699dd6e73c58466257efed1d7ddd244e8dee8cb1f3bf244e1458eaa7dc6418c94db0bb82f97ff3b7e62d9f87027dcc0b3d580a7c9a18e6b3d2@57.130.8.252:30002",
        "enode://1f481d9a2b23aeaff49eafa18ba74bb8e36a8a80e312c1139d88b1a597e3a748e8273ce7a84f60bd7907b656ca524b5d74a1ec2f617c4f67de7cfc3e4f82a1a7@57.130.8.112:30002",
        "enode://de823d8409cbc42c2c783eee521121b2274c6264f8f647b4143d1f00d909363f930290c6a5b53e17914c54135511bb5e4f5bfab2271cf83f5d2104290a1400dc@51.91.50.10:30002",
        "enode://6c954754c419c3459e3c6657c9a9e02e31bf69a9596e1cc040e4663e46e3638da120795b63c7bd885f2361f826db705bedd40093b65b60911725c08dafd802f9@91.134.92.8:30002",
        "enode://b03e4b037a2292f13bbc9dfa31a281838d12dfebae42c3fbf8fa937d59e7a2560780c6c5ca61a8d1337662186b07432e1a88be9727e5e2ea01444e7a1f5bbefa@51.38.26.142:30002",
        "enode://36d1fa77c5c702a9e1a69bd383c705836ba59c78baaebc27b67240065f5a9d17c173786a31756b0cd97e40e3a1dbf2ed54c534ea03495c1abd8bec8164ba940b@46.105.223.217:30002",
        "enode://91a8b7fec339f6b1175f000151c3669781646673e3298523b3c7f8503f952bd3a2d9a31c93d77e13a28a36a44536cbcd4ed96d6813b0f1f029fbc8d55ff3c161@217.182.88.215:30002",
        "enode://fa62f4721884b514c3d2a7dc76066bb38f8cd778e7feb6a9ea588ffdf67d2e586f3b9674c75c47a20d244974aaab986aa7b892bba9430430d83644bf5947e533@51.91.50.9:30002",
        "enode://7a4c7976a3afa3e61b2e3f952477d3f3ac2b0b85797e82246446b0cba78ef4bfbffd47d895209f89fb507a26c9441b615b8433455093e8615d7676ca559ecce4@57.129.87.92:30002",
        "enode://67c1d847c65478070d3694b0c82a278826bc31ad22e125288a40d071d4c3072370af140ea9ed983780551d65e777b98a7e495a69a7199713dfce94af89dbb0dc@57.130.15.24:30002",
    ];

    [TestCase("rabdi.json")]
    [TestCase("rabdi_archive.json")]
    public void Rabdi_presets_dial_the_published_watchers(string configFile)
    {
        string? staticPeers = GetConfigFromFile<INetworkConfig>(configFile).StaticPeers;

        Assert.That(Endpoints(staticPeers?.Split(',') ?? []), Is.EquivalentTo(Endpoints(RabdiPublishedEnodes)));

        static IEnumerable<string> Endpoints(IEnumerable<string> enodes) =>
            enodes.Select(static value => new Enode(value)).Select(static enode => $"{enode.PublicKey}@{enode.HostIp}:{enode.Port}");
    }

    [TestCase("*")]
    public void Tracer_timeout_default_is_correct(string configWildcard) => Test<IJsonRpcConfig, int>(configWildcard, static c => c.Timeout, 20000);

    [TestCase("^mainnet ^validators ^archive", true, true)]
    [TestCase("mainnet ^fast", false, false)]
    [TestCase("mainnet fast", true, true)]
    [TestCase("validators", true, false)]
    public void Fast_sync_settings_as_expected(string configWildcard, bool downloadBodies, bool downloadsReceipts, bool downloadHeaders = true)
    {
        Test<ISyncConfig, bool>(configWildcard, static c => c.DownloadBodiesInFastSync, downloadBodies);
        Test<ISyncConfig, bool>(configWildcard, static c => c.DownloadReceiptsInFastSync, downloadsReceipts);
        Test<ISyncConfig, bool>(configWildcard, static c => c.DownloadHeadersInFastSync, downloadHeaders);
    }

    [TestCase("archive", false)]
    [TestCase("mainnet.json", true)]
    [TestCase("mainnet_aztec.json", true)]
    [TestCase("sepolia.json", true)]
    [TestCase("gnosis.json", true)]
    [TestCase("chiado.json", true)]
    [TestCase("energyweb.json", true)]
    [TestCase("volta.json", true)]
    [TestCase("rabdi.json", false)]
    public void Snap_sync_settings_as_expected(string configWildcard, bool enabled) => Test<ISyncConfig, bool>(configWildcard, static c => c.SnapSync, enabled);

    [TestCase("^spaceneth.json")]
    public void Diagnostics_mode_is_not_enabled_by_default(string configWildcard) => Test<IInitConfig, DiagnosticMode>(configWildcard, static c => c.DiagnosticMode, DiagnosticMode.None);

    [TestCase("*")]
    public void Migrations_are_not_enabled_by_default(string configWildcard) => Test<IReceiptConfig, bool>(configWildcard, static c => c.ReceiptsMigration, false);

    [TestCase("^mainnet ^gnosis ^sepolia", 0UL)]
    [TestCase("mainnet ^archive", 24600000UL)]
    [TestCase("gnosis ^archive", 25349537UL)]
    [TestCase("sepolia ^archive", 1450409UL)]
    [TestCase("archive", 0UL)]
    public void Barriers_defaults_are_correct(string configWildcard, ulong barrier)
    {
        Test<ISyncConfig, ulong>(configWildcard, static c => c.AncientBodiesBarrier, barrier);
        Test<ISyncConfig, ulong>(configWildcard, static c => c.AncientReceiptsBarrier, barrier);
    }

    /// <summary>
    /// An Aztec node traces about 3,600 recent blocks (debug_traceTransaction), so its flat history keeps a rolling
    /// window with headroom over that, indexed per transaction so a trace does not replay the block ahead of it, and
    /// its own db path means it always syncs fresh onto the flat backend. Its archiver reads L1 through eth_getLogs,
    /// which the log index serves.
    /// </summary>
    [Test]
    public void Aztec_config_keeps_a_trace_window()
    {
        Test<IFlatDbConfig, bool>("mainnet_aztec.json", static c => c.Enabled, true);
        Test<IFlatDbConfig, bool>("mainnet_aztec.json", static c => c.HistoryEnabled, true);
        Test<IFlatDbConfig, HistoryRetentionMode>("mainnet_aztec.json", static c => c.HistoryRetention, HistoryRetentionMode.Rolling);
        Test<IFlatDbConfig, ulong>("mainnet_aztec.json", static c => c.HistoryRetentionBlocks, 4096UL);
        Test<IFlatDbConfig, bool>("mainnet_aztec.json", static c => c.HistoryTransactionIndexEnabled, true);
        Test<ILogIndexConfig, bool>("mainnet_aztec.json", static c => c.Enabled, true);
        Test<IInitConfig, string>("mainnet_aztec.json", static c => c.BaseDbPath, "nethermind_db/mainnet_aztec");
    }

    /// <summary>
    /// mainnet_aztec.json is mainnet.json plus the Aztec node's own settings. Only the pivot is kept in step by the
    /// sync script, so anything else changed in mainnet.json and not carried over fails here.
    /// </summary>
    [Test]
    public void Aztec_config_is_mainnet_plus_its_own_settings()
    {
        JsonObject mainnet = ReadConfig("mainnet.json");
        JsonObject aztec = ReadConfig("mainnet_aztec.json");
        foreach ((string section, string key) in (ReadOnlySpan<(string, string)>)[("Init", "BaseDbPath"), ("Init", "LogFileName"), ("Metrics", "NodeName")])
        {
            ((JsonObject)mainnet[section]!).Remove(key);
            ((JsonObject)aztec[section]!).Remove(key);
        }

        aztec.Remove("FlatDb");
        aztec.Remove("LogIndex");

        Assert.That(JsonNode.DeepEquals(aztec, mainnet), Is.True, "mainnet_aztec.json has drifted from mainnet.json");

        static JsonObject ReadConfig(string file) =>
            JsonNode.Parse(ReadBuiltInConfig(file))!.AsObject();
    }

    [TestCase("^spaceneth", "nethermind_db")]
    [TestCase("spaceneth", "spaceneth_db")]
    public void Base_db_path_is_set(string configWildcard, string startWith) => Test<IInitConfig, string>(configWildcard, c => c.BaseDbPath, (cf, p) => Assert.That(p, Does.StartWith(startWith), cf));

    [TestCase("*", "static-nodes.json")]
    public void Static_nodes_path_is_default(string configWildcard, string staticNodesPath) => Test<IInitConfig, string>(configWildcard, static c => c.StaticNodesPath, staticNodesPath);

    [TestCase("^validators", true)]
    [TestCase("validators", false)]
    public void Stores_receipts(string configWildcard, bool storeReceipts) => Test<IReceiptConfig, bool>(configWildcard, static c => c.StoreReceipts, storeReceipts);

    [TestCase("mainnet_archive.json", true)]
    [TestCase("mainnet.json", true)]
    [TestCase("mainnet_aztec.json", true)]
    [TestCase("poacore", true)]
    [TestCase("gnosis", true)]
    [TestCase("volta", false)]
    public void Basic_configs_are_as_expected(string configWildcard, bool isProduction = false)
    {
        Test<IInitConfig, bool>(configWildcard, static c => c.DiscoveryEnabled, true);
        Test<IInitConfig, bool>(configWildcard, static c => c.ProcessingEnabled, true);
        Test<IInitConfig, bool>(configWildcard, static c => c.WebSocketsEnabled, true);
        Test<IInitConfig, bool>(configWildcard, static c => c.PeerManagerEnabled, true);
        Test<IInitConfig, bool>(configWildcard, static c => c.KeepDevWalletInMemory, false);

        if (isProduction)
        {
            Test<IInitConfig, bool>(configWildcard, static c => c.EnableUnsecuredDevWallet, false);
        }

        Test<IInitConfig, string>(configWildcard, static c => c.LogFileName, static (cf, p) => Assert.That(p, Is.EqualTo(cf.Replace("json", "log")), cf));
    }

    [TestCase("*")]
    public void Simulating_block_production_on_every_slot_is_always_disabled(string configWildcard) => Test<IMergeConfig, bool>(configWildcard, static c => c.SimulateBlockProduction, false);

    [TestCase("sepolia", BlobsSupportMode.StorageWithReorgs)]
    [TestCase("hoodi", BlobsSupportMode.StorageWithReorgs)]
    [TestCase("chiado", BlobsSupportMode.StorageWithReorgs)]
    [TestCase("mainnet", BlobsSupportMode.StorageWithReorgs)]
    [TestCase("gnosis", BlobsSupportMode.StorageWithReorgs)]
    [TestCase("^sepolia ^hoodi ^chiado ^mainnet ^gnosis", BlobsSupportMode.Disabled)]
    public void Blob_txs_support_is_correct(string configWildcard, BlobsSupportMode blobsSupportMode) => Test<ITxPoolConfig, BlobsSupportMode>(configWildcard, static c => c.BlobsSupport, blobsSupportMode);



    [Test]
    public void All_config_files_can_be_loaded_without_duplicate_modules()
    {
        foreach (string configFile in AllConfigFiles())
        {
            Assert.That(() => GetConfigProvider(configFile), Throws.Nothing, configFile);
        }
    }

    [TestCaseSource(nameof(AllConfigFiles))]
    public void Config_file_contains_only_known_settings(string configFile)
    {
        (string errorMsg, IList<(IConfigSource Source, string? Category, string Name)> errors) = GetConfigProvider(configFile).FindIncorrectSettings();
        Assert.That(errors, Is.Empty, errorMsg);
    }

    [Test]
    public void Archive_named_configs_have_pruning_turned_off_in_all_runner_configs()
    {
        int archiveConfigs = 0;
        foreach (string configFile in AllConfigFiles())
        {
            if (!IsArchiveConfig(configFile))
            {
                continue;
            }

            archiveConfigs++;
            IPruningConfig pruningConfig = GetConfigFromFile<IPruningConfig>(configFile);
            Assert.That(pruningConfig.Mode, Is.EqualTo(PruningMode.None), configFile);
        }

        Assert.That(archiveConfigs, Is.GreaterThan(0));
    }

    [Test]
    public void Explicit_log_file_names_match_config_file_names()
    {
        foreach (string configFile in AllConfigFiles())
        {
            if (configFile == "none.json")
            {
                continue;
            }

            IInitConfig initConfig = GetConfigFromFile<IInitConfig>(configFile);
            string expectedLogFileName = Path.ChangeExtension(configFile, ".log");

            Assert.That(initConfig.LogFileName, Is.EqualTo(expectedLogFileName), configFile);
        }
    }

    [Test]
    public void Chiado_archive_uses_regular_chiado_genesis_hash()
    {
        IInitConfig regularConfig = GetConfigFromFile<IInitConfig>("chiado.json");
        IInitConfig archiveConfig = GetConfigFromFile<IInitConfig>("chiado_archive.json");

        Assert.That(archiveConfig.GenesisHash, Is.Not.Null);
        Assert.That(archiveConfig.GenesisHash, Is.EqualTo(regularConfig.GenesisHash));
    }

    // XDPoS v1 blocks are not supported, so the archive node cannot sync from genesis.
    [Test]
    public void Xdc_archive_syncs_from_the_XDPoS_v2_switch_block()
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile("xdc.json");
        ulong switchBlock = chainSpec.EngineChainSpecParametersProvider.GetChainSpecParameters<XdcChainSpecEngineParameters>().SwitchBlock;

        ISyncConfig syncConfig = GetConfigFromFile<ISyncConfig>("xdc_archive.json");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(syncConfig.FastSync, Is.True);
            Assert.That(syncConfig.PivotNumber, Is.EqualTo(switchBlock + 1));
        }
    }

    // XDPoSChain peers state-sync via GetNodeData, which SyncServer can only answer from
    // WorldStateManager.HashServer — non-null solely on the patricia backend with hash-keyed nodes.
    [Test]
    public void Xdc_configs_can_serve_node_data([Values("xdc.json", "xdc-testnet.json", "xdc_archive.json")] string configWildcard)
    {
        Test<IFlatDbConfig, bool>(configWildcard, static c => c.Enabled, false);
        Test<IInitConfig, INodeStorage.KeyScheme>(configWildcard, static c => c.StateDbKeyScheme, INodeStorage.KeyScheme.Hash);
    }

    // NeedToWaitForHeader would hold state sync back until the reverse header sync reaches genesis. XdcStateSyncPivot
    // already keeps the pivot pending until the pivot header and the gap blocks below it are in the block tree, so XDC
    // needs only that bounded window rather than the whole chain.
    [Test]
    public void Xdc_configs_do_not_gate_state_sync_on_the_full_header_sync([Values("xdc.json", "xdc-testnet.json", "xdc_archive.json")] string configWildcard) =>
        Test<ISyncConfig, bool>(configWildcard, static c => c.NeedToWaitForHeader, false);

    // XDC's base fee is a constant equal to the gas price floor its reference client demands, so a transaction paying
    // exactly that floor has no priority fee left. MinGasPriceTxFilter compares the priority fee, so any non-zero
    // Blocks.MinGasPrice makes the block producer skip transactions the reference client both accepts and mines.
    [TestCase("xdc.json")]
    [TestCase("xdc-testnet.json")]
    public void Xdc_produces_blocks_with_transactions_priced_at_the_base_fee(string configFile)
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile(configFile);
        XdcChainSpecEngineParameters parameters = chainSpec.EngineChainSpecParametersProvider.GetChainSpecParameters<XdcChainSpecEngineParameters>();
        XdcChainSpecBasedSpecProvider specProvider = new(chainSpec, parameters, LimboLogs.Instance);

        IReleaseSpec spec = specProvider.GetXdcSpec(chainSpec.Parameters.Eip1559Transition!.Value);
        BlockHeader parent = Build.A.BlockHeader.TestObject;
        UInt256 baseFee = BaseFeeCalculator.Calculate(parent, spec);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.Legacy)
            .WithGasPrice(baseFee)
            .WithTo(TestItem.AddressC)
            .TestObject;

        AcceptTxResult result = new MinGasPriceTxFilter(GetConfigFromFile<IBlocksConfig>(configFile))
            .IsAllowed(tx, new TxFilterContext(parent, spec));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(baseFee, Is.GreaterThan(UInt256.Zero), "EIP-1559 must be active for this to be meaningful");
            Assert.That((bool)result, Is.True, result.ToString());
        }
    }

    [TestCase("*")]
    public void BufferResponses_rpc_is_off(string configWildcard) => Test<IJsonRpcConfig, bool>(configWildcard, static c => c.BufferResponses, false);

    [TestCase("*")]
    public void Arena_order_is_default(string configWildcard) => Test<INetworkConfig, int>(configWildcard, static c => c.NettyArenaOrder, INetworkConfig.DefaultNettyArenaOrder);

    [TestCase("chiado", 17_000_000UL, 5UL, 3000)]
    [TestCase("gnosis", 17_000_000UL, 5UL, 3000)]
    [TestCase("mainnet", 60_000_000UL)]
    [TestCase("sepolia", 60_000_000UL)]
    [TestCase("hoodi", 60_000_000UL)]
    [TestCase("rabdi.json", 200_000_000UL, 2UL)]
    [TestCase("rabdi_archive.json", 200_000_000UL, 2UL)]
    [TestCase("^chiado ^gnosis ^mainnet ^sepolia ^hoodi")]
    public void Blocks_defaults_are_correct(string configWildcard, ulong? targetBlockGasLimit = null, ulong secondsPerSlot = 12, int blockProductionTimeout = 4000)
    {
        Test<IBlocksConfig, ulong?>(configWildcard, static c => c.TargetBlockGasLimit, targetBlockGasLimit);
        Test<IBlocksConfig, ulong>(configWildcard, static c => c.SecondsPerSlot, secondsPerSlot);
        Test<IBlocksConfig, int>(configWildcard, static c => c.BlockProductionTimeoutMs, blockProductionTimeout);
    }

    [Test]
    public void TargetBlockGasLimit_does_not_exceed_DefaultMaxBlockGasLimit()
    {
        BlocksConfig defaultConfig = new();
        Test<IBlocksConfig, ulong?>("*", static c => c.TargetBlockGasLimit, (configFile, value) =>
        {
            if (value is not null)
                Assert.That(value.Value, Is.LessThanOrEqualTo(defaultConfig.MaxGasLimit), configFile);
        });
    }

    [Test]
    public void No_additional_commas_in_config_files()
    {
        foreach (string name in BuiltInConfigs.Names)
        {
            string content = ReadBuiltInConfig(name)
                .Replace("\n", string.Empty)
                .Replace(" ", string.Empty);

            IEnumerable<int> commaIndexes = AllIndexesOf(content, ",");

            foreach (int commaIndex in commaIndexes)
            {
                char nextChar = content.ElementAt(commaIndex + 1);
                Assert.That(nextChar, Is.Not.EqualTo('}'), $"Additional comma found in {name}");
            }
        }
    }

    protected override IEnumerable<string> Configs { get; } = new HashSet<string>
    {
        "hoodi.json",
        "hoodi_archive.json",
        "mainnet_archive.json",
        "mainnet.json",
        "mainnet_aztec.json",
        "poacore.json",
        "poacore_archive.json",
        "gnosis.json",
        "gnosis_archive.json",
        "spaceneth.json",
        "spaceneth_persistent.json",
        "volta.json",
        "volta_archive.json",
        "energyweb.json",
        "energyweb_archive.json",
        "sepolia.json",
        "sepolia_archive.json",
        "chiado.json",
        "chiado_archive.json",
    };

    public IEnumerable<int> AllIndexesOf(string str, string searchString)
    {
        int minIndex = str.IndexOf(searchString);
        while (minIndex != -1)
        {
            yield return minIndex;
            minIndex = str.IndexOf(searchString, minIndex + searchString.Length);
        }
    }

    private static IEnumerable<string> AllConfigFiles() => BuiltInConfigs.Names.Select(static name => $"{name}.json");

    private static T GetConfigFromFile<T>(string configFile) where T : IConfig => GetConfigProvider(configFile).GetConfig<T>();

    private static ConfigProvider GetConfigProvider(string configFile)
    {
        ConfigProvider configProvider = new();
        configProvider.AddSource(LoadBuiltInConfig(configFile));
        return configProvider;
    }

    private static bool IsArchiveConfig(string configFile) =>
        configFile.Contains("_archive", StringComparison.OrdinalIgnoreCase) ||
        configFile.Contains("-archive", StringComparison.OrdinalIgnoreCase);
}
