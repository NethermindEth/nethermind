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
using Nethermind.Libp2p.Core;
using Nethermind.Specs.ChainSpecStyle;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezPluginTests
{
    private static readonly EezChainRules RollupX =
        EezChainRules.NativeRollupX(new RollupXSchedule(1, 5, new RollupXL1Reference(10200, 1, TestItem.KeccakA, 0, TestItem.KeccakB), 0), Address.FromNumber(123));

    [TestCaseSource(nameof(GenesesWithoutEezl2Code))]
    public void EnsureEezGenesis_WithoutEezl2Code_RefusesToStart(ChainSpec chainSpec) =>
        Assert.That(() => EezPlugin.EnsureEezGenesis(chainSpec, EezChainRules.Rollup0), Throws.TypeOf<InvalidConfigurationException>(),
            "enabling EEZ rules on a chain without the EEZL2 predeploy would silently change its consensus");

    [TestCase(false, TestName = "EnsureEezGenesis_WithEezl2Predeploy_Starts")]
    [TestCase(true, TestName = "EnsureEezGenesis_RollupXChainWithoutItsProxy_RefusesToStart")]
    public void EnsureEezGenesis_WithEezl2Predeploy(bool rollupX)
    {
        ChainSpec chainSpec = new() { Allocations = new Dictionary<Address, ChainSpecAllocation> { [EezConstants.Eezl2Address] = new() { Code = [0x00] } } };
        if (rollupX)
            Assert.That(() => EezPlugin.EnsureEezGenesis(chainSpec, RollupX), Throws.TypeOf<InvalidConfigurationException>(),
                "a RollupX chain needs the manager proxy its system transactions target");
        else
            Assert.That(() => EezPlugin.EnsureEezGenesis(chainSpec, EezChainRules.Rollup0), Throws.Nothing, "an EEZ genesis carries the EEZL2 runtime code");
    }

    [TestCase("{\"config\":{\"rollupX\":{\"blockIntervalSeconds\":0}}}", TestName = "BrokenRollupXSection")]
    [TestCase("not json", TestName = "NotJson")]
    [TestCase(null, TestName = "MissingFile")]
    public void LoadRules_UnusableGenesis_RefusesToStart(string? content)
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        if (content is not null) File.WriteAllText(path, content);
        try
        {
            EezRollupXPlugin plugin = new(new ChainSpec(), new EezConfig { Enabled = true }, new InitConfig { ChainSpecPath = path });
            Assert.That(() => EezPlugin.EnsureSingleProfile([plugin]), Throws.TypeOf<InvalidConfigurationException>(),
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

    [TestCase(true, TestName = "EnsureFollowerConfig_Complete_Starts")]
    [TestCase(false, TestName = "EnsureFollowerConfig_FollowerDisabled_IgnoresItsFields")]
    public void EnsureFollowerConfig_Starts(bool follower) =>
        Assert.That(() => EezPlugin.EnsureFollowerConfig(follower ? FollowerConfig() : new EezConfig()), Throws.Nothing,
            "every field the follower needs is set, and a node that only executes EEZ blocks needs no L1");

    [TestCase(false, false, TestName = "EnsureP2PConfig_ValidFollower_Starts")]
    [TestCase(true, false, TestName = "EnsureP2PConfig_Disabled_DoesNotChangeOtherProfiles")]
    [TestCase(false, true, TestName = "EnsureP2PConfig_SequencerWithHeadKey_Starts")]
    public void EnsureP2PConfig_Starts(bool disabled, bool sequencer)
    {
        EezConfig config = disabled ? new EezConfig() : P2PConfig();
        if (sequencer) (config.SequencerEnabled, config.SequencerHeadKeyFile) = (true, "head.key");
        Assert.That(() => EezPlugin.EnsureP2PConfig(config), Throws.Nothing);
    }

    [TestCase(null, 0)]
    [TestCase("", 0)]
    [TestCase("first", 1)]
    [TestCase("first, second,", 2)]
    public void EnsureP2PConfig_CommaSeparatedStaticPeers_Starts(string? list, int count)
    {
        string first = StaticPeer();
        string second = StaticPeer();
        EezConfig config = P2PConfig();
        config.P2PStaticPeers = list?.Replace("first", first).Replace("second", second);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(() => EezPlugin.EnsureP2PConfig(config), Throws.Nothing);
        Assert.That(config.StaticPeerAddresses(), Is.EqualTo(new[] { first, second }[..count]), "entries are trimmed and empty ones skipped");
    }

    [TestCaseSource(nameof(RefusedRoles))]
    public void ValidateRoles_UnsupportedRoles_RefusesToStart(EezConfig config, EezChainRules rules, string field) =>
        Assert.That(() => EezTestProfiles.ValidateRoles(config, rules), Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(field),
            "RollupX runs only a follower, and the overlay serves Rollup0 peer rules only");

    private static TestCaseData[] RefusedRoles() =>
    [
        new(NativeFollowerConfig(p2p: true), RollupX, nameof(IEezConfig.P2PEnabled)) { TestName = "ValidateRoles_RollupXP2P_RefusesRollup0PeerRules" },
        new(NativeFollowerConfig(sequencer: true), RollupX, nameof(IEezConfig.SequencerEnabled)) { TestName = "ValidateRoles_RollupXSequencer_RefusesToStart" },
    ];

    [Test]
    public void ValidateRoles_Rollup0P2PWith0x45_Starts() =>
        Assert.That(() => EezTestProfiles.ValidateRoles(P2PConfig(), EezChainRules.Rollup0), Throws.Nothing);

    [Test]
    public void EnsureP2PConfig_InvalidCombination_RefusesToStart(
        [Values("follower", "sequencer", "headKey", "rpc", "zeroPort", "largePort", "host", "signer", "peerId", "oneWithoutPeerId", "noOverlay")] string field)
    {
        EezConfig config = field == "noOverlay" ? new EezConfig { SequencerHeadKeyFile = "head.key" } : P2PConfig();
        switch (field)
        {
            case "follower": config.FollowerEnabled = false; break;
            case "sequencer": config.SequencerEnabled = true; break;
            case "headKey": config.SequencerHeadKeyFile = "head.key"; break;
            case "rpc": config.SequencerRpcUrl = "http://127.0.0.1:8545"; break;
            case "zeroPort": config.P2PPort = 0; break;
            case "largePort": config.P2PPort = 65536; break;
            case "host": config.P2PLocalIp = "invalid"; break;
            case "signer": config.SequencerAddress = Address.Zero.ToString(); break;
            case "peerId": config.P2PStaticPeers = "/ip4/127.0.0.1/tcp/30304"; break;
            case "oneWithoutPeerId": config.P2PStaticPeers = $"{StaticPeer()}, /ip4/127.0.0.1/tcp/30305"; break;
        }
        Assert.That(() => EezPlugin.EnsureP2PConfig(config), Throws.TypeOf<InvalidConfigurationException>());
    }

    private static string StaticPeer() => $"/ip4/127.0.0.1/tcp/30304/p2p/{new Identity().PeerId}";

    private static EezConfig P2PConfig() => new() { FollowerEnabled = true, P2PEnabled = true, SequencerAddress = TestItem.AddressA.ToString() };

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
        Assert.That(() => EezTestProfiles.ValidateRoles(config, EezChainRules.Rollup0), Throws.Nothing);
    }

    [Test]
    public void EnsureRolesSupported_RollupXFollower_Starts() =>
        Assert.That(() => EezTestProfiles.ValidateRoles(NativeFollowerConfig(), RollupX), Throws.Nothing, "a configured native follower starts");

    [TestCase(null, 10200UL, "requires a valid L1BeaconUrl", TestName = "EnsureRolesSupported_RollupXFollowerWithoutBeacon_RefusesToStart")]
    [TestCase("http://beacon.test/", 1UL, "L1ChainId must be 10200", TestName = "EnsureRolesSupported_RollupXFollowerOnOtherL1_RefusesToStart")]
    public void EnsureRolesSupported_RollupXFollowerSource_RefusesToStart(string? beacon, ulong l1ChainId, string message)
    {
        EezConfig config = NativeFollowerConfig();
        config.L1BeaconUrl = beacon;
        config.L1ChainId = l1ChainId;
        Assert.That(() => EezTestProfiles.ValidateRoles(config, RollupX), Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(message),
            "a native follower reads its batches from blobs on the L1 the genesis is pinned to");
    }

    private static EezConfig NativeFollowerConfig(bool p2p = false, bool sequencer = false) => new()
    {
        FollowerEnabled = true,
        L1ChainConfigPath = "l1-genesis.json",
        L1BeaconUrl = "http://beacon.test/",
        L1ChainId = 10200,
        P2PEnabled = p2p,
        SequencerEnabled = sequencer,
        SequencerAddress = p2p ? TestItem.AddressA.ToString() : null,
    };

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
        return [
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
                new KeyStoreConfig { UnlockAccounts = ["0xF39FD6E51AAD88F6F4CE6AB8827279CFFFB92266"] })];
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

    [TestCase("chain", nameof(IEezConfig.ComposeSequencerUrl), TestName = "EnsureComposerConfig_Rollup0ChainWithoutComposeLink_RefusesToStart")]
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
        Assert.That(() => EezPlugin.EnsureComposerConfig(config, spoil == "chain" ? EezChainRules.Rollup0 : NativeRollupX, new KeyStoreConfig()),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(field));
    }

    [TestCase(false, TestName = "EnsureComposerConfig_Rollup0Plaintext_Starts")]
    [TestCase(true, TestName = "EnsureComposerConfig_Rollup0MutualTls_Starts")]
    public void EnsureComposerConfig_Rollup0ComposeLink_Starts(bool tls) =>
        Assert.That(() => EezPlugin.EnsureComposerConfig(Rollup0ComposerConfig(tls), EezChainRules.Rollup0, new KeyStoreConfig()), Throws.Nothing,
            "a Rollup0 composer needs only the follower, its sequencer's link and signer, and the timing it agrees on");

    private static TestCaseData[] InvalidRollup0ComposerConfigs()
    {
        return [
            Case(static c => c.ComposeSequencerUrl = "ftp://127.0.0.1:50051", nameof(IEezConfig.ComposeSequencerUrl), "NotHttp"),
            Case(static c => c.ComposeSequencerUrl = "http://[::1]:50051", "IPv4 address or a host", "Ipv6Literal"),
            Case(static c => c.ComposeSequencerUrl = "https://127.0.0.1:50051", "exactly when the sequencer's URL is https", "HttpsWithoutTls"),
            Case(static c => c.ComposeClientTlsKeyFile = "key.pem", "together", "PartialTls"),
            Case(static c => (c.ComposeSequencerTlsCaFile, c.ComposeClientTlsCertFile, c.ComposeClientTlsKeyFile) = ("ca.pem", "cert.pem", "key.pem"),
                "exactly when the sequencer's URL is https", "TlsOverHttp"),
            Case(static c => c.SequencerAddress = null, nameof(IEezConfig.SequencerAddress), "NoSigner"),
            Case(static c => c.P2PEnabled = true, "compose.v1 only", "AlsoOnTheOverlay"),
            Case(static c => c.PosterAddress = "0xf39fd6e51aad88f6f4ce6ab8827279cfffb92266", "neither posts batches", "WithAPoster"),
            Case(static c => c.SequencerHeadKeyFile = "head.key", "neither posts batches", "WithTheHeadKey"),
            Case(static c => c.ProofTimeMs = 12_000, "timing", "TimingThatComposesNoSlot"),
            Case(static c => c.FollowerEnabled = false, nameof(IEezConfig.FollowerEnabled), "WithoutTheFollower")];
        static TestCaseData Case(Action<EezConfig> spoil, string message, string name)
        {
            EezConfig config = Rollup0ComposerConfig(false);
            spoil(config);
            return new TestCaseData(config, message) { TestName = $"EnsureComposerConfig_Rollup0{name}_RefusesToStart" };
        }
    }

    [TestCaseSource(nameof(InvalidRollup0ComposerConfigs))]
    public void EnsureComposerConfig_Rollup0ComposeLink_RefusesToStart(EezConfig config, string message) =>
        Assert.That(() => EezPlugin.EnsureComposerConfig(config, EezChainRules.Rollup0, new KeyStoreConfig()),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(message));

    private static EezConfig Rollup0ComposerConfig(bool tls)
    {
        EezConfig config = FollowerConfig();
        config.ComposerEnabled = true;
        config.SequencerAddress = TestItem.AddressA.ToString();
        config.ComposeSequencerUrl = tls ? "https://sequencer:50051" : "http://127.0.0.1:50051";
        if (tls) (config.ComposeSequencerTlsCaFile, config.ComposeClientTlsCertFile, config.ComposeClientTlsKeyFile) = ("ca.pem", "cert.pem", "key.pem");
        return config;
    }

    [TestCase(false, TestName = "EnsureSequencerConfig_ComposeListenPlaintext_Starts")]
    [TestCase(true, TestName = "EnsureSequencerConfig_ComposeListenMutualTls_Starts")]
    public void EnsureSequencerConfig_ComposeListen_Starts(bool tls)
    {
        EezConfig config = ComposeListenConfig();
        if (tls) (config.ComposeTlsCertFile, config.ComposeTlsKeyFile, config.ComposeTlsClientCaFile) = ("cert.pem", "key.pem", "ca.pem");
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(() => EezPlugin.EnsureSequencerConfig(config, new KeyStoreConfig()), Throws.Nothing);
        Assert.That(() => EezPlugin.EnsureP2PConfig(config), Throws.Nothing, "the head key signs for the composers without the overlay");
    }

    [TestCase("listen", "an IP address and a nonzero port", TestName = "EnsureSequencerConfig_ComposeListenNotAnEndpoint_RefusesToStart")]
    [TestCase("key", nameof(IEezConfig.SequencerHeadKeyFile), TestName = "EnsureSequencerConfig_ComposeListenWithoutHeadKey_RefusesToStart")]
    [TestCase("signer", nameof(IEezConfig.SequencerAddress), TestName = "EnsureSequencerConfig_ComposeListenWithoutSigner_RefusesToStart")]
    [TestCase("short", "at least 100 ms", TestName = "EnsureSequencerConfig_TicketTimeoutTooShort_RefusesToStart")]
    [TestCase("long", "below the L2 block time", TestName = "EnsureSequencerConfig_TicketTimeoutOfABlock_RefusesToStart")]
    [TestCase("partial", "together", TestName = "EnsureSequencerConfig_PartialComposeTls_RefusesToStart")]
    [TestCase("unlistened", nameof(IEezConfig.ComposeListen), TestName = "EnsureSequencerConfig_ComposeTlsWithoutListener_RefusesToStart")]
    [TestCase("compose", "timing", TestName = "EnsureSequencerConfig_ComposeTimeFillsTheSlot_RefusesToStart")]
    [TestCase("follower-listen", nameof(IEezConfig.SequencerEnabled), TestName = "EnsureSequencerConfig_FollowerWithComposeListen_RefusesToStart")]
    [TestCase("follower-tls", nameof(IEezConfig.SequencerEnabled), TestName = "EnsureSequencerConfig_FollowerWithServerTls_RefusesToStart")]
    public void EnsureSequencerConfig_ComposeListen_RefusesToStart(string spoil, string message)
    {
        EezConfig config = ComposeListenConfig();
        switch (spoil)
        {
            case "listen": config.ComposeListen = "sequencer:50051"; break;
            case "key": config.SequencerHeadKeyFile = null; break;
            case "signer": config.SequencerAddress = null; break;
            case "short": config.ComposeTicketTimeoutMs = 99; break;
            case "long": config.ComposeTicketTimeoutMs = 2_000; break;
            case "partial": config.ComposeTlsCertFile = "cert.pem"; break;
            case "unlistened": (config.ComposeListen, config.ComposeTlsCertFile, config.ComposeTlsKeyFile, config.ComposeTlsClientCaFile) = (null, "c", "k", "a"); break;
            case "compose": config.ComposeTimeMs = 10_000; break;
            case "follower-listen": config.SequencerEnabled = false; break;
            case "follower-tls": (config.SequencerEnabled, config.ComposeListen, config.ComposeTlsCertFile) = (false, null, "cert.pem"); break;
        }
        Assert.That(() => EezPlugin.EnsureSequencerConfig(config, new KeyStoreConfig()),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(message));
    }

    private static EezConfig ComposeListenConfig()
    {
        EezConfig config = SequencerConfig();
        (config.ComposeListen, config.SequencerHeadKeyFile, config.SequencerAddress) = ("0.0.0.0:50051", "head.key", TestItem.AddressA.ToString());
        return config;
    }

    /// <summary>A native chain on 12 s L1 slots of six 2 s blocks.</summary>
    private static readonly EezChainRules NativeRollupX =
        EezChainRules.NativeRollupX(RollupX.Schedule! with { BlockIntervalSeconds = 2, SyncIntervalBlocks = 6 }, TestItem.AddressD);

    private static EezConfig ComposerConfig()
    {
        EezConfig config = SequencerConfig();
        (config.SequencerEnabled, config.ComposerEnabled) = (false, true);
        (config.SequencerRpcUrl, config.WitnessRpcUrl, config.L1BuilderRpcUrl) = ("http://127.0.0.1:18688", "http://127.0.0.1:18998", "http://127.0.0.1:18999");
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
        return [
            Case(static c => c.L1RpcUrl = null, nameof(IEezConfig.L1RpcUrl)),
            Case(static c => c.RegistryAddress = "0x5fbdb", nameof(IEezConfig.RegistryAddress)),
            Case(static c => c.RegistryDeployBlock = 0, nameof(IEezConfig.RegistryDeployBlock)),
            Case(static c => c.RollupId = 0, nameof(IEezConfig.RollupId)),
            Case(static c => c.L1ChainId = 0, nameof(IEezConfig.L1ChainId)),
            Case(static c => c.L2BlockTimeSeconds = 0, nameof(IEezConfig.L2BlockTimeSeconds)),
            Case(static c => c.L1LogScanBlocks = 0, nameof(IEezConfig.L1LogScanBlocks)),
            Case(static c => c.L1PollingIntervalMs = 0, nameof(IEezConfig.L1PollingIntervalMs))];
        static TestCaseData Case(Action<EezConfig> spoil, string field)
        {
            EezConfig config = FollowerConfig();
            spoil(config);
            return new TestCaseData(config, field) { TestName = field };
        }
    }

    private static TestCaseData[] GenesesWithoutEezl2Code() =>
    [
        new(new ChainSpec { Allocations = [] }) { TestName = "NoEezl2Allocation" },
        new(new ChainSpec { Allocations = new Dictionary<Address, ChainSpecAllocation> { [EezConstants.Eezl2Address] = new() { Code = [] } } })
            { TestName = "Eezl2AllocationWithoutCode" },
    ];
}
