// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autofac;
using Nethermind.Api;
using Nethermind.Api.Steps;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.IO;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Profiles;
using Nethermind.KeyStore.Config;
using Nethermind.Specs.ChainSpecStyle;
using NUnit.Framework;

namespace Nethermind.Eez.Test.Fork;

public class ForkPluginTests
{
    private static EezConfig ValidConfig() => new() { Enabled = true, FollowerEnabled = true };

    [Test]
    public void EnsureForkConfig_NoFork_IsIgnored() =>
        Assert.That(() => EezPlugin.EnsureForkConfig(new EezConfig(), new SyncConfig(), EezChainRules.Rollup0), Throws.Nothing, "a chain without a fork has no fork checks");

    [Test]
    public void EnsureForkConfig_Valid_Starts() =>
        Assert.That(() => EezPlugin.EnsureForkConfig(ValidConfig(), new SyncConfig(), ForkChainFixture.Rules()), Throws.Nothing, "a follower with the file's timing starts");

    [Test]
    public void Plugin_ForkWithoutFollower_Refuses()
    {
        EezConfig config = ValidConfig();
        config.FollowerEnabled = false;

        Assert.That(() => EezPlugin.EnsureForkConfig(config, new SyncConfig(), ForkChainFixture.Rules()), Throws.TypeOf<InvalidConfigurationException>(),
            "the fork chain is derived from L1");
    }

    [Test]
    public void EnsureForkConfig_Sequencer_Starts()
    {
        EezConfig config = ValidConfig();
        config.SequencerEnabled = true;

        Assert.That(() => EezPlugin.EnsureForkConfig(config, new SyncConfig(), ForkChainFixture.Rules()), Throws.Nothing,
            "the Rollup0 sequencer builds native system transactions on the era grid");
    }

    [TestCase(true, TestName = "ComposerProcessOnFork")]
    [TestCase(false, TestName = "ComposeListenerOnFork")]
    public void EnsureForkConfig_SeparateComposer_Refuses(bool isComposer)
    {
        EezConfig config = ValidConfig();
        config.ComposerEnabled = isComposer;
        if (!isComposer) config.ComposeListen = "127.0.0.1:5000";

        Assert.That(() => EezPlugin.EnsureForkConfig(config, new SyncConfig(), ForkChainFixture.Rules()),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("in-process sequencer and composer"),
            "compose.v1 checks the genesis profile, which does not identify a Gnosis fork");
    }

    [Test]
    public void EnsureForkConfig_BlockTimeOffEraGrid_Refuses()
    {
        EezConfig config = ValidConfig();
        config.L2BlockTimeSeconds = 12;

        Assert.That(() => EezPlugin.EnsureForkConfig(config, new SyncConfig(), ForkChainFixture.Rules()), Throws.TypeOf<InvalidConfigurationException>(),
            "the node configuration must agree with the era grid");
    }

    [TestCase(6_000u)]
    [TestCase(5_000u)]
    [TestCase(24_000u)]
    public void EnsureForkConfig_L1SlotOffEraGrid_Refuses(uint l1BlockTimeMs)
    {
        EezConfig config = ValidConfig();
        config.L1BlockTimeMs = l1BlockTimeMs;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => EezPlugin.EnsureForkConfig(config, new SyncConfig(), ForkChainFixture.Rules()), Throws.TypeOf<InvalidConfigurationException>(),
                "a Sync interval of six 2 s blocks needs a 12 s L1 slot");
            Assert.That(() => EezPlugin.EnsureForkConfig(ValidConfig(), new SyncConfig(), ForkChainFixture.Rules()), Throws.Nothing, "precondition: a 12 s L1 slot starts");
        }
    }

    [Test]
    public void EnsureEezGenesis_Fork_DoesNotNeedPredeployInGenesis()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => EezPlugin.EnsureEezGenesis(new ChainSpec(), ForkChainFixture.Rules()), Throws.Nothing,
                "the fork installs the predeploy at N, not in genesis");
            Assert.That(() => EezPlugin.EnsureEezGenesis(new ChainSpec(), EezChainRules.Rollup0), Throws.TypeOf<InvalidConfigurationException>(),
                "precondition: a genesis chain still needs the predeploy");
        }
    }

    [Test]
    public void LoadForkRules_ForkFile_UsesForkProfile()
    {
        using TempPath path = ForkChainFixture.WriteFile();

        EezChainRules? rules = EezPlugin.LoadForkRules(path.Path, Rollup0ExecutionProfile.Instance, ValidConfig(), out _);

        Assert.That(rules?.Fork, Is.Not.Null, "the fork file selects Rollup0 rules with the fork");
    }

    [Test]
    public void Rules_NodeAndFileDisagreeOnConsensusLayerCalls_Refuses()
    {
        using TempPath path = ForkChainFixture.WriteFile();
        EezConfig config = ValidConfig();
        config.SkipConsensusLayerCalls = true;

        Assert.That(() => EezPlugin.LoadForkRules(path.Path, Rollup0ExecutionProfile.Instance, config, out _), Throws.TypeOf<InvalidConfigurationException>(),
            "the node may not override the file's consensus layer calls");
    }

    [Test]
    public void Rules_ForkSetFallbackToDefaults_Refuses()
    {
        using TempPath path = ForkChainFixture.WriteFile("{}");

        Assert.That(() => EezPlugin.LoadForkRules(path.Path, Rollup0ExecutionProfile.Instance, ValidConfig(), out _), Throws.TypeOf<InvalidConfigurationException>(),
            "a fork file without a complete profile never falls back to default Rollup0 rules");
    }

    [Test]
    public void Plugin_ForkFile_SelectsRollup0PluginOnly()
    {
        using TempPath fork = ForkChainFixture.WriteFile();
        using TempPath gnosis = AuRaChainSpec();
        EezConfig config = ValidConfig();
        config.ForkConfigPath = fork.Path;
        IInitConfig init = new InitConfig { ChainSpecPath = gnosis.Path };
        EezRollup0Plugin rollup0 = new(new ChainSpec(), config, init);
        EezRollupXPlugin rollupX = new(new ChainSpec(), config, init);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rollup0.Enabled, Is.True, "the fork file names the Rollup0 profile");
            Assert.That(rollupX.Enabled, Is.False, "the RollupX plugin never sees a fork");
        }

        using IContainer container = new ContainerBuilder().AddModule(rollup0.Module).Build();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.Resolve<EezChainRules>().Fork, Is.Not.Null, "the node's rules carry the fork");
            Assert.That(container.IsRegistered<EezForkStartup>(), Is.True, "the fork node verifies F at startup");
        }
    }

    [Test]
    public void Plugin_ForkWithoutFollower_InitRefuses()
    {
        using TempPath fork = ForkChainFixture.WriteFile();
        using TempPath gnosis = AuRaChainSpec();
        EezConfig config = ValidConfig();
        config.ForkConfigPath = fork.Path;
        config.FollowerEnabled = false;
        EezRollup0Plugin plugin = new(new ChainSpec(), config, new InitConfig { ChainSpecPath = gnosis.Path });

        Assert.That(() => plugin.EnsureConfig(new KeyStoreConfig(), new SyncConfig()),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(nameof(IEezConfig.ForkConfigPath)), "the startup check runs the fork checks");
    }

    [Test]
    public void StartupSteps_DriverWaitsForForkCheckOnlyOnFork([Values] bool fork)
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(EezTestProfiles.CreateModule(ValidConfig(), fork ? ForkChainFixture.Rules() : EezChainRules.Rollup0)).Build();
        StepInfo[] steps = [.. container.Resolve<IEnumerable<StepInfo>>()];
        StepInfo driver = steps.Single(static step => step.StepType == typeof(StartEezDriver));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(steps.Any(static step => step.StepType == typeof(EezForkStartup)), Is.EqualTo(fork), "only a fork node runs the fork check");
            Assert.That(driver.Dependencies, Does.Contain(typeof(EezForkStartup)), "the driver starts after the fork check");
            Assert.That(typeof(EezForkStartup).GetCustomAttribute<RunnerStepDependenciesAttribute>()!.Optional, Is.True,
                "the steps manager drops the dependency on a node without the fork check");
        }
    }

    [Test]
    public void EnsureForkConfig_SnapSync_Refuses() =>
        Assert.That(() => EezPlugin.EnsureForkConfig(ValidConfig(), new SyncConfig { SnapSync = true }, ForkChainFixture.Rules()),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(nameof(ISyncConfig.SnapSync)),
            "the snap sync boot does not wait for the fork check");

    [Test]
    public void Module_WithoutFork_RegistersNoForkStartup()
    {
        using IContainer container = new ContainerBuilder().AddModule(EezTestProfiles.CreateModule(ValidConfig(), EezChainRules.Rollup0)).Build();

        Assert.That(container.IsRegistered<EezForkStartup>(), Is.False, "a genesis chain has no fork block to verify");
    }

    [Test]
    public void Plugin_AuRaChainSpecWithoutFork_Refuses()
    {
        using TempPath gnosis = AuRaChainSpec();
        IInitConfig init = new InitConfig { ChainSpecPath = gnosis.Path };

        Assert.That(() => EezPlugin.EnsureSingleProfile([new EezRollup0Plugin(new ChainSpec(), ValidConfig(), init)]), Throws.TypeOf<InvalidConfigurationException>(),
            "an AuRa chain spec no longer selects rollup0 silently");
    }

    private static TempPath AuRaChainSpec()
    {
        TempPath path = TempPath.GetTempFile();
        File.WriteAllText(path.Path, """{ "name": "Gnosis", "engine": { "authorityRound": { "params": {} } }, "params": {}, "accounts": {} }""");
        return path;
    }
}
