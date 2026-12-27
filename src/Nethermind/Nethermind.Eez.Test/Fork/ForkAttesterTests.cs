// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Net;
using Autofac;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Profiles;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using NUnit.Framework;

namespace Nethermind.Eez.Test.Fork;

public class ForkAttesterTests
{
    private const string GnosisChainSpec = "chainspec/gnosis.json";

    private static readonly EezSettlementContext Context = new(1, 100, TestItem.AddressA, default, ForkChainFixture.BlockTimeSeconds);

    [Test]
    public void Attester_WithoutForkFile_Refuses()
    {
        using TempPath gnosis = TempPath.GetTempFile();
        File.WriteAllText(gnosis.Path, """{ "name": "Gnosis", "engine": { "authorityRound": { "params": {} } }, "params": {}, "accounts": {} }""");

        Assert.That(() => ChainConfigLoader.LoadProfile(gnosis.Path), Throws.TypeOf<InvalidDataException>().With.Message.Contains("AuRa chain spec"),
            "an AuRa chain spec is never wrapped as a bare genesis configuration that falls back to Rollup0");
    }

    [Test]
    public void Attester_FirstEraTimestampAtGnosisFork_Refuses()
    {
        using TempPath fork = ForkChainFixture.WriteFile(firstEraTimestamp: GnosisSpecProvider.CancunTimestamp);

        Assert.That(() => ChainConfigLoader.LoadProfile(GnosisChainSpec, fork.Path),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("legacy fork timestamp"), "the era start must change the fork ID on its own");
    }

    [Test]
    public void Rules_NodeAndAttester_Equal()
    {
        using TempPath fork = ForkChainFixture.WriteFile();

        EezChainRules node = EezPlugin.LoadForkRules(fork.Path, Rollup0ExecutionProfile.Instance, new EezConfig(), out _)!;
        EezChainRules attester = ChainConfigLoader.LoadProfile(GnosisChainSpec, fork.Path).Rules;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(attester.Fork, Is.Not.Null, "the attester's rules carry the fork");
            Assert.That(attester.Fork!.Number, Is.EqualTo(node.Fork!.Number), "fork number");
            Assert.That(attester.Fork.Hash, Is.EqualTo(node.Fork.Hash), "fork hash");
            Assert.That(attester.Fork.FirstEraTimestamp, Is.EqualTo(node.Fork.FirstEraTimestamp), "S0");
            Assert.That(attester.Eezl2Address, Is.EqualTo(node.Eezl2Address), "EEZL2 address");
            Assert.That(attester.FeeCollector, Is.EqualTo(node.FeeCollector), "fee collector");
            Assert.That(attester.CallsBeaconRootsContract, Is.EqualTo(node.CallsBeaconRootsContract), "consensus layer calls");
            Assert.That(attester.BaseFeeMaxChangeDenominator, Is.EqualTo(node.BaseFeeMaxChangeDenominator), "denominator");
        }
    }

    [Test]
    public void Attester_VsNode_SpecEqualAtN()
    {
        using TempPath fork = ForkChainFixture.WriteFile();
        EezChainRules nodeRules = EezPlugin.LoadForkRules(fork.Path, Rollup0ExecutionProfile.Instance, new EezConfig(), out _)!;
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile(GnosisChainSpec);
        using IContainer container = new ContainerBuilder()
            .AddSingleton<ISpecProvider>(new ChainSpecBasedSpecProvider(chainSpec))
            .AddModule(EezTestProfiles.CreateModule(new EezConfig(), nodeRules))
            .Build();
        ISpecProvider node = container.Resolve<ISpecProvider>();
        ISpecProvider attester = ChainConfigLoader.LoadProfile(GnosisChainSpec, fork.Path).Specs;
        ForkActivation n = new(ForkChainFixture.ForkNumber + 1, ForkChainFixture.FirstEraTimestamp);

        IReleaseSpec nodeSpec = node.GetSpec(n);
        IReleaseSpec attesterSpec = attester.GetSpec(n);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(attesterSpec.Name, Is.EqualTo(nodeSpec.Name), "same fork and era");
            Assert.That(attesterSpec.Eip158IgnoredAccount, Is.EqualTo(nodeSpec.Eip158IgnoredAccount), "the AuRa engine parameters change state roots");
            Assert.That(attesterSpec.MaximumUncleCount, Is.EqualTo(nodeSpec.MaximumUncleCount), "the AuRa engine parameters set the uncle count");
            Assert.That(attesterSpec.BaseFeeMaxChangeDenominator, Is.EqualTo(nodeSpec.BaseFeeMaxChangeDenominator), "era denominator");
            Assert.That(attesterSpec.FeeCollector, Is.EqualTo(nodeSpec.FeeCollector), "fee collector");
            Assert.That(attester.ChainId, Is.EqualTo(node.ChainId), "chain id");
        }
    }

    [Test]
    public void Attester_ReferencesAuRaEngineParameters() =>
        Assert.That(typeof(ChainConfigLoader).Assembly.GetReferencedAssemblies().Select(static a => a.Name),
            Does.Contain(typeof(AuRaChainSpecEngineParameters).Assembly.GetName().Name),
            "type discovery in the attester process finds the AuRa engine parameters only through this reference");

    [Test]
    public void Attester_ForkFileMissing_Refuses() =>
        Assert.That(() => ChainConfigLoader.LoadProfile(GnosisChainSpec, Path.Combine(TestContext.CurrentContext.WorkDirectory, "missing-fork.json")),
            Throws.InstanceOf<IOException>(), "an attester with a missing fork file never starts");

    [Test]
    public void Attester_SkipFlagWithFork_Refuses()
    {
        EezChainRules rules = ForkChainFixture.Rules();

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(() => Program.ConfigureRules(rules, skipConsensusLayerCalls: true), Throws.TypeOf<FormatException>(),
            "the fork file is the only source of the consensus layer call mode");
        Assert.That(Program.ConfigureRules(rules, false), Is.SameAs(rules), "without the flag the file's rules are used as they are");
    }

    [Test]
    public void SettlementContext_OnFork_RefusesAnotherBlockTime()
    {
        EezChainRules rules = ForkChainFixture.Rules();

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(() => Program.SettlementContext(Options(12), 100, rules, Context.GasLimit), Throws.TypeOf<FormatException>(), "the era grid fixes the block time");
        Assert.That(Program.SettlementContext(Options(ForkChainFixture.BlockTimeSeconds), 100, rules, Context.GasLimit), Is.EqualTo(Context),
            "the era block time and the Rollup0 gas limit reach the context");
    }

    [Test]
    public void Bind_ForkRulesWithDefaultOptions_BindsTheRollup0Profile()
    {
        using TempPath fork = ForkChainFixture.WriteFile();
        (ISpecProvider specs, EezChainRules rules, _, ulong gasLimit) = ChainConfigLoader.LoadProfile(GnosisChainSpec, fork.Path);
        Assert.That(gasLimit, Is.EqualTo(Context.GasLimit), "the attester uses the era gas limit");
        EezAttestationSigner signer = new(AttesterServer.AttesterKey);
        StreamingProfile.Inputs inputs = new(Options(ForkChainFixture.BlockTimeSeconds), specs, new AttestationPipeline(specs, Context, LimboLogs.Instance, rules),
            signer, LimboLogs.Instance, rules);

        Assert.That(() => StreamingProfile.Select(rules).Bind(in inputs), Throws.Nothing,
            "on a fork the rules decide consensus layer calls, so the default command line binds");
    }

    private static AttesterOptions Options(ulong blockTime) =>
        new(new IPEndPoint(IPAddress.Loopback, 0), GnosisChainSpec, Context.RollupId, Context.VerificationKey, TestItem.AddressB, Context.ProofSystem, "", "",
            blockTime, WindowLimits.Default, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2));
}
