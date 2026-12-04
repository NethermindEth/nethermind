// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nethermind.Api;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.KeyStore.Config;
using Nethermind.Specs.ChainSpecStyle;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezPluginTests
{
    private static readonly EezChainRules RollupX =
        EezChainRules.RollupX(new RollupXSchedule(1, 5, new RollupXL1Reference(10200, 1, TestItem.KeccakA, 0, TestItem.KeccakB), 0));

    [TestCaseSource(nameof(GenesesWithoutEezl2Code))]
    public void EnsureEezGenesis_WithoutEezl2Code_RefusesToStart(ChainSpec chainSpec) =>
        Assert.That(() => EezPlugin.EnsureEezGenesis(chainSpec, EezChainRules.Rollup0), Throws.TypeOf<InvalidConfigurationException>(),
            "enabling EEZ rules on a chain without the EEZL2 predeploy would silently change its consensus");

    [Test]
    public void EnsureEezGenesis_WithEezl2Predeploy_Starts()
    {
        ChainSpec chainSpec = new()
        {
            Allocations = new Dictionary<Address, ChainSpecAllocation>
            {
                [EezConstants.Eezl2Address] = new() { Code = [0x00] },
            },
        };

        Assert.That(() => EezPlugin.EnsureEezGenesis(chainSpec, EezChainRules.Rollup0), Throws.Nothing, "an EEZ genesis carries the EEZL2 runtime code");
    }

    [Test]
    public void EnsureEezGenesis_RollupXChainWithoutItsProxy_RefusesToStart()
    {
        ChainSpec chainSpec = new()
        {
            Allocations = new Dictionary<Address, ChainSpecAllocation>
            {
                [EezConstants.Eezl2Address] = new() { Code = [0x00] },
            },
        };
        Assert.That(() => EezPlugin.EnsureEezGenesis(chainSpec, RollupX), Throws.TypeOf<InvalidConfigurationException>(),
            "a RollupX chain needs the manager proxy its system transactions target");
    }

    [TestCase("{\"config\":{\"rollupX\":{\"blockIntervalSeconds\":0}}}", TestName = "BrokenRollupXSection")]
    [TestCase("not json", TestName = "NotJson")]
    [TestCase(null, TestName = "MissingFile")]
    public void LoadRules_UnusableGenesis_RefusesToStart(string? content)
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        if (content is not null)
        {
            File.WriteAllText(path, content);
        }

        try
        {
            EezRollupXPlugin plugin = new(new ChainSpec(), new EezConfig { Enabled = true }, new InitConfig { ChainSpecPath = path });
            Assert.That(() => plugin.Enabled, Throws.TypeOf<InvalidConfigurationException>(),
                "the rules decide consensus, so a genesis they cannot be read from must stop the node");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCaseSource(nameof(IncompleteFollowerConfigs))]
    public void EnsureFollowerConfig_FieldMissingOrInvalid_RefusesToStart(EezConfig config, string field) =>
        Assert.That(() => EezPlugin.EnsureFollowerConfig(config), Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(field),
            "a follower that cannot reach or recognize its rollup on L1 must not start");

    [Test]
    public void EnsureFollowerConfig_Complete_Starts() =>
        Assert.That(() => EezPlugin.EnsureFollowerConfig(FollowerConfig()), Throws.Nothing, "every field the follower needs is set");

    [Test]
    public void EnsureFollowerConfig_FollowerDisabled_IgnoresItsFields() =>
        Assert.That(() => EezPlugin.EnsureFollowerConfig(new EezConfig()), Throws.Nothing, "a node that only executes EEZ blocks needs no L1");

    [Test]
    public void EnsurePeerSyncConfig_ValidFollower_Starts() =>
        Assert.That(() => EezPlugin.EnsurePeerSyncConfig(PeerSyncConfig()), Throws.Nothing);

    [Test]
    public void EnsurePeerSyncConfig_Disabled_DoesNotChangeOtherProfiles() =>
        Assert.That(() => EezPlugin.EnsurePeerSyncConfig(new EezConfig()), Throws.Nothing);

    [Test]
    public void ValidateRoles_RollupXPeerSync_RefusesRollup0PeerRules() =>
        Assert.That(() => EezTestProfiles.ValidateRoles(PeerSyncConfig(), RollupX),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(nameof(IEezConfig.PeerSyncEnabled)));

    [Test]
    public void ValidateRoles_Rollup0PeerSyncWith0x45_Starts() =>
        Assert.That(() => EezTestProfiles.ValidateRoles(PeerSyncConfig(), EezChainRules.Rollup0.WithRollup0NativeTransactions()), Throws.Nothing);

    [Test]
    public void EnsurePeerSyncConfig_SequencerWithHeadKey_Starts()
    {
        EezConfig config = PeerSyncConfig();
        config.SequencerEnabled = true;
        config.SequencerHeadKeyFile = "head.key";
        Assert.That(() => EezPlugin.EnsurePeerSyncConfig(config), Throws.Nothing);
    }

    [Test]
    public void EnsurePeerSyncConfig_HeadKeyWithoutOverlay_RefusesToStart() =>
        Assert.That(() => EezPlugin.EnsurePeerSyncConfig(new EezConfig { SequencerHeadKeyFile = "head.key" }),
            Throws.TypeOf<InvalidConfigurationException>());

    [Test]
    public void ValidateRoles_Rollup0PeerSyncWithout0x45_RefusesToStart() =>
        Assert.That(() => EezTestProfiles.ValidateRoles(PeerSyncConfig(), EezChainRules.Rollup0),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("0x45"));

    [Test]
    public void EnsurePeerSyncConfig_InvalidCombination_RefusesToStart(
        [Values("follower", "sequencer", "headKey", "snap", "rpc", "zeroPort", "largePort", "host", "signer", "nullPeers", "peerId")] string field)
    {
        EezConfig config = PeerSyncConfig();
        switch (field)
        {
            case "follower": config.FollowerEnabled = false; break;
            case "sequencer": config.SequencerEnabled = true; break;
            case "headKey": config.SequencerHeadKeyFile = "head.key"; break;
            case "snap": config.SnapBootstrapEnabled = true; break;
            case "rpc": config.SequencerRpcUrl = "http://127.0.0.1:8545"; break;
            case "zeroPort": config.SequencerP2PPort = 0; break;
            case "largePort": config.SequencerP2PPort = 65536; break;
            case "host": config.SequencerP2PHost = "invalid"; break;
            case "signer": config.SequencerP2PSigner = Address.Zero.ToString(); break;
            case "nullPeers": config.SequencerP2PStaticPeers = null!; break;
            case "peerId": config.SequencerP2PStaticPeers = ["/ip4/127.0.0.1/tcp/30304"]; break;
        }
        Assert.That(() => EezPlugin.EnsurePeerSyncConfig(config),
            Throws.TypeOf<InvalidConfigurationException>());
    }

    private static EezConfig PeerSyncConfig() => new()
    {
        FollowerEnabled = true,
        PeerSyncEnabled = true,
        SequencerP2PSigner = TestItem.AddressA.ToString()
    };

    [TestCaseSource(nameof(IncompleteSequencerConfigs))]
    public void EnsureSequencerConfig_FieldMissingOrInvalid_RefusesToStart(EezConfig config, KeyStoreConfig keyStoreConfig, string field) =>
        Assert.That(() => EezPlugin.EnsureSequencerConfig(config, keyStoreConfig), Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(field),
            "a sequencer that cannot confirm, prove or post its batches must not start");

    [TestCase(true, false, TestName = "Follower")]
    [TestCase(true, true, TestName = "Sequencer")]
    public void EnsureRolesSupported_RollupXChain_RefusesTheRolesNotBuiltYet(bool follower, bool sequencer)
    {
        EezConfig config = new() { FollowerEnabled = follower, SequencerEnabled = sequencer };

        Assert.That(() => EezTestProfiles.ValidateRoles(config, RollupX), Throws.TypeOf<InvalidConfigurationException>(),
            "the rollup0 derivation would follow a RollupX chain to the wrong blocks");
        Assert.That(() => EezTestProfiles.ValidateRoles(config, EezChainRules.Rollup0.WithRollup0NativeTransactions()), Throws.Nothing);
    }

    [Test]
    public void ValidateRoles_Rollup0SequencerWithout0x45_RefusesToStart() =>
        Assert.That(() => EezTestProfiles.ValidateRoles(new EezConfig { FollowerEnabled = true, SequencerEnabled = true }, EezChainRules.Rollup0),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(nameof(IEezConfig.Rollup0NativeSystemTransactions)),
            "the sequencer builds the 0x45 blocks upstream Rollup0 runs");

    [Test]
    public void EnsureRolesSupported_RollupXExecutionOnly_Starts() =>
        Assert.That(() => EezTestProfiles.ValidateRoles(new EezConfig(), RollupX), Throws.Nothing, "a RollupX chain already executes");

    [Test]
    public void EnsureSequencerConfig_Complete_Starts() =>
        Assert.That(() => EezPlugin.EnsureSequencerConfig(SequencerConfig(), new KeyStoreConfig()), Throws.Nothing, "every field the sequencer needs is set");

    private static EezConfig SequencerConfig()
    {
        EezConfig config = FollowerConfig();
        config.SequencerEnabled = true;
        config.Provers = ["http://127.0.0.1:50061=0x70997970c51812dc3a010c7d01b50e0d17dc79c8=0xe7f1725e7734ce288f8367e1bb143e90bb3f0512"];
        config.PosterAddress = "0xf39fd6e51aad88f6f4ce6ab8827279cfffb92266";
        config.PosterPasswordFile = "poster.pass";
        return config;
    }

    private static TestCaseData[] IncompleteSequencerConfigs()
    {
        return
        [
            Case(static c => c.FollowerEnabled = false, nameof(IEezConfig.FollowerEnabled), "WithoutTheFollower"),
            Case(static c => c.SequencerRpcUrl = "http://127.0.0.1:8545", nameof(IEezConfig.SequencerRpcUrl), "FollowingAnotherSequencer"),
            Case(static c => c.Provers = [], nameof(IEezConfig.Provers), "NoProvers"),
            Case(static c => c.Provers = ["http://127.0.0.1:50061=0x7099"], nameof(IEezConfig.Provers), "MalformedProver"),
            Case(static c => c.Provers = [.. c.Provers, c.Provers[0]], "more than one", "DuplicateProofSystem"),
            Case(static c => c.Provers = [.. Enumerable.Range(1, 17).Select(static i => $"http://127.0.0.1:50061=0x70997970c51812dc3a010c7d01b50e0d17dc79c8=0x{i:x40}")],
                nameof(IEezConfig.Provers), "MoreProversThanAQuorumTakes"),
            Case(static c => c.PosterAddress = null, nameof(IEezConfig.PosterAddress), "NoPoster"),
            Case(static c => c.PosterPasswordFile = null, nameof(IEezConfig.PosterPasswordFile), "NoPosterPassword"),
            Case(static c => c.SequencerFeeRecipient = "0x1234", nameof(IEezConfig.SequencerFeeRecipient), "FeeRecipientNotAnAddress"),
            Case(static c => c.ProofTimeMs = 12_000, "timing", "ProofLongerThanTheSlot"),
            Case(static c => (c.ProofTimeMs, c.SubmissionSlackMs) = (1_900, 100), "timing", "NoTimeToComposeTheSyncBlock"),
            Case(static c => c.MaxPostBatchGas = 100_000, nameof(IEezConfig.MaxPostBatchGas), "NoGasForTransactions"),
            Case(static _ => { }, nameof(IKeyStoreConfig.UnlockAccounts), "PosterUnlockedInTheWallet",
                new KeyStoreConfig { UnlockAccounts = ["0xF39FD6E51AAD88F6F4CE6AB8827279CFFFB92266"] }),
        ];

        static TestCaseData Case(Action<EezConfig> spoil, string field, string name, KeyStoreConfig? keyStoreConfig = null)
        {
            EezConfig config = SequencerConfig();
            spoil(config);
            return new TestCaseData(config, keyStoreConfig ?? new KeyStoreConfig(), field) { TestName = name };
        }
    }

    [TestCase(2_000u, 100u, TestName = "EnsureComposerConfig_Complete_Starts")]
    [TestCase(2_500u, 7_500u, TestName = "EnsureComposerConfig_UpstreamSubmissionLead_Starts")]
    public void EnsureComposerConfig_ProofAndSubmissionLeadFitTheSlot_Starts(uint proofTimeMs, uint submissionSlackMs)
    {
        EezConfig config = ComposerConfig();
        (config.ProofTimeMs, config.SubmissionSlackMs) = (proofTimeMs, submissionSlackMs);

        Assert.That(() => EezPlugin.EnsureComposerConfig(config, NativeRollupX, new KeyStoreConfig()), Throws.Nothing,
            "a composer produces no blocks, so only the proof and the submission lead must fit the slot");
    }

    [TestCase("chain", "native RollupX", TestName = "EnsureComposerConfig_Rollup0Chain_RefusesToStart")]
    [TestCase("follower", nameof(IEezConfig.FollowerEnabled), TestName = "EnsureComposerConfig_WithoutTheFollower_RefusesToStart")]
    [TestCase("sequencer", nameof(IEezConfig.SequencerEnabled), TestName = "EnsureComposerConfig_AlsoSequencing_RefusesToStart")]
    [TestCase("source", nameof(IEezConfig.SequencerRpcUrl), TestName = "EnsureComposerConfig_NoBlockSource_RefusesToStart")]
    [TestCase("witness", nameof(IEezConfig.WitnessRpcUrl), TestName = "EnsureComposerConfig_NoWitnessSource_RefusesToStart")]
    [TestCase("settle", nameof(IEezConfig.ComposerSettleBlocks), TestName = "EnsureComposerConfig_NeverDue_RefusesToStart")]
    [TestCase("batch", nameof(IEezConfig.MaxBlocksPerBatch), TestName = "EnsureComposerConfig_BatchShorterThanASyncInterval_RefusesToStart")]
    [TestCase("poster", nameof(IEezConfig.PosterAddress), TestName = "EnsureComposerConfig_NoPoster_RefusesToStart")]
    [TestCase("slot", nameof(IEezConfig.SubmissionSlackMs), TestName = "EnsureComposerConfig_ProofAndSlackFillTheNativeSlot_RefusesToStart")]
    [TestCase("builder", nameof(IEezConfig.L1BuilderRpcUrl), TestName = "EnsureComposerConfig_NoBuilderToPinTheSlot_RefusesToStart")]
    public void EnsureComposerConfig_FieldMissingOrInvalid(string spoil, string field)
    {
        EezConfig config = ComposerConfig();
        switch (spoil)
        {
            case "follower": config.FollowerEnabled = false; break;
            case "sequencer": config.SequencerEnabled = true; break;
            case "source": config.SequencerRpcUrl = null; break;
            case "witness": config.WitnessRpcUrl = "not a url"; break;
            case "settle": config.ComposerSettleBlocks = 0; break;
            case "batch": config.MaxBlocksPerBatch = NativeRollupX.Schedule!.SyncIntervalBlocks - 1; break;
            case "poster": config.PosterAddress = null; break;
            case "slot": (config.ProofTimeMs, config.SubmissionSlackMs, config.L1BlockTimeMs) = (4_500, 7_500, 60_000); break;
            case "builder": config.L1BuilderRpcUrl = null; break;
        }

        Assert.That(() => EezPlugin.EnsureComposerConfig(config, spoil == "chain" ? RollupX : NativeRollupX, new KeyStoreConfig()),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(field));
    }

    /// <summary>A native chain on 12 s L1 slots of six 2 s blocks.</summary>
    private static readonly EezChainRules NativeRollupX =
        EezChainRules.NativeRollupX(RollupX.Schedule! with { BlockIntervalSeconds = 2, SyncIntervalBlocks = 6 }, TestItem.AddressD);

    private static EezConfig ComposerConfig()
    {
        EezConfig config = SequencerConfig();
        (config.SequencerEnabled, config.ComposerEnabled) = (false, true);
        config.SequencerRpcUrl = "http://127.0.0.1:18688";
        config.WitnessRpcUrl = "http://127.0.0.1:18998";
        config.L1BuilderRpcUrl = "http://127.0.0.1:18999";
        return config;
    }

    private static EezConfig FollowerConfig() => new()
    {
        FollowerEnabled = true,
        L1RpcUrl = "http://127.0.0.1:8545",
        L1ChainId = 3151908,
        RegistryAddress = "0x5fbdb2315678afecb367f032d93f642f64180aa3",
        RegistryDeployBlock = 1,
        RollupId = 1,
    };

    private static TestCaseData[] IncompleteFollowerConfigs()
    {
        return
        [
            Case(static c => c.L1RpcUrl = null, nameof(IEezConfig.L1RpcUrl)),
            Case(static c => c.RegistryAddress = "0x5fbdb", nameof(IEezConfig.RegistryAddress)),
            Case(static c => c.RegistryDeployBlock = 0, nameof(IEezConfig.RegistryDeployBlock)),
            Case(static c => c.RollupId = 0, nameof(IEezConfig.RollupId)),
            Case(static c => c.L1ChainId = 0, nameof(IEezConfig.L1ChainId)),
            Case(static c => c.L2BlockTimeSeconds = 0, nameof(IEezConfig.L2BlockTimeSeconds)),
            Case(static c => c.L1LogScanBlocks = 0, nameof(IEezConfig.L1LogScanBlocks)),
            Case(static c => c.L1PollingIntervalMs = 0, nameof(IEezConfig.L1PollingIntervalMs)),
        ];

        static TestCaseData Case(Action<EezConfig> spoil, string field)
        {
            EezConfig config = FollowerConfig();
            spoil(config);
            return new TestCaseData(config, field) { TestName = field };
        }
    }

    private static TestCaseData[] GenesesWithoutEezl2Code() =>
    [
        new TestCaseData(new ChainSpec { Allocations = [] }) { TestName = "NoEezl2Allocation" },
        new TestCaseData(new ChainSpec
        {
            Allocations = new Dictionary<Address, ChainSpecAllocation> { [EezConstants.Eezl2Address] = new() { Code = [] } },
        }) { TestName = "Eezl2AllocationWithoutCode" },
    ];
}
