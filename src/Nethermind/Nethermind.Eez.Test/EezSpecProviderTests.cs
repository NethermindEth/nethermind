// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Test.Fork;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Forks;
using Nethermind.Specs.GnosisForks;
using Nethermind.Specs.Test;
using Nethermind.Synchronization;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezSpecProviderTests
{
    [TestCaseSource(nameof(DepositContractCases))]
    public void GetSpec_DepositContract_FallsBackToMainnetOnlyWhenUnset(IReleaseSpec inner, Address? expected)
    {
        EezSpecProvider specProvider = new(new TestSpecProvider(inner), EezChainRules.Rollup0);
        Assert.That(specProvider.GetSpec(new ForkActivation(1)).DepositContractAddress, Is.EqualTo(expected),
            "a genesis without depositContractAddress uses the mainnet contract; a configured one is kept");
    }

    [Test]
    public void GetSpec_SameInnerSpec_ReturnsTheSameDecoratedInstance()
    {
        EezSpecProvider specProvider = new(new TestSpecProvider(new OverridableReleaseSpec(Osaka.Instance) { DepositContractAddress = Address.Zero }), EezChainRules.Rollup0);
        IReleaseSpec first = specProvider.GetSpec(new ForkActivation(1));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(first, Is.InstanceOf<EezReleaseSpec>(), "precondition: the spec needs the deposit contract default");
        Assert.That(specProvider.GetSpec(new ForkActivation(2)), Is.SameAs(first), "the hot path must not allocate a decorator per lookup");
        Assert.That(specProvider.GenesisSpec, Is.SameAs(first), "every lookup of the same fork shares one decorator");
    }

    [Test]
    public void GetSpec_SpecNamingADepositContract_IsServedUndecorated()
    {
        IReleaseSpec inner = new OverridableReleaseSpec(Osaka.Instance) { DepositContractAddress = TestItem.AddressA };
        EezSpecProvider specProvider = new(new TestSpecProvider(inner), EezChainRules.Rollup0);
        Assert.That(specProvider.GetSpec(new ForkActivation(1)), Is.SameAs(inner),
            "a spec with nothing to override keeps its direct property reads on the processing path");
    }

    [Test]
    public void GetSpec_Denominator_AroundF()
    {
        EezChainRules rules = ForkChainFixture.Rules();
        EezSpecProvider provider = new(new TestSpecProvider(Osaka.Instance), rules);
        ulong f = rules.Fork!.Number;
        IReleaseSpec beforeF = provider.GetSpec(new ForkActivation(f - 1));
        IReleaseSpec atF = provider.GetSpec(new ForkActivation(f));
        IReleaseSpec atN = provider.GetSpec(new ForkActivation(f + 1));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(beforeF.BaseFeeMaxChangeDenominator, Is.EqualTo((UInt256)8), "the spec of F - 1 keeps the legacy denominator");
            Assert.That(atF, Is.SameAs(Osaka.Instance), "F is a legacy block; the pool reads the first era spec at head F through the head spec");
            Assert.That(atN.BaseFeeMaxChangeDenominator, Is.EqualTo((UInt256)50), "N derives its base fee with denominator 50");
            Assert.That(provider.GetSpec(new ForkActivation(f + 9)), Is.SameAs(atN), "one era spec instance per inner spec");
            Assert.That(atN.Name, Is.Not.EqualTo(beforeF.Name), "the pool's persisted spec marker differs across the boundary");
            Assert.That(beforeF, Is.SameAs(Osaka.Instance), "pre-fork specs stay unwrapped");
            Assert.That(((EezReleaseSpec)atN).IsEraSpec, Is.True, "the era spec carries its marker");
        }
    }

    [Test]
    public void GetSpec_TimestampOnly_EraFromFirstEraTimestamp()
    {
        EezSpecProvider provider = new(new TestSpecProvider(Osaka.Instance), ForkChainFixture.Rules());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(ForkChainFixture.FirstEraTimestamp - 1)).BaseFeeMaxChangeDenominator, Is.EqualTo((UInt256)8),
                "a timestamp before S0 belongs to the legacy chain");
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(ForkChainFixture.FirstEraTimestamp)).BaseFeeMaxChangeDenominator, Is.EqualTo((UInt256)50),
                "S0 is the timestamp of N, the first era block");
        }
    }

    [Test]
    public void ForkId_GnosisChainSpec_ChangesAtTheFirstEraTimestamp()
    {
        const ulong firstEraTimestamp = GnosisSpecProvider.PragueTimestamp + 1_000;
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile("chainspec/gnosis.json");
        ChainSpecBasedSpecProvider legacy = new(chainSpec);
        EezSpecProvider era = new(legacy, EezChainRules.Rollup0.WithFork(ForkChainFixture.Anchor with { FirstEraTimestamp = firstEraTimestamp }));
        ISyncServer syncServer = Substitute.For<ISyncServer>();
        syncServer.Genesis.Returns(Build.A.BlockHeader.WithNumber(0).TestObject);
        ForkInfo legacyForks = new(legacy, syncServer);
        ForkInfo eraForks = new(era, syncServer);
        const ulong head = GnosisSpecProvider.LondonBlockNumber + 1_000_000;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(era.TransitionActivations.Select(static a => a.Timestamp), Is.Ordered, "the timestamp transitions stay in ascending order");
        Assert.That(era.TransitionActivations, Has.Length.EqualTo(legacy.TransitionActivations.Length + 1), "the first era timestamp is one more transition");
        Assert.That(eraForks.GetForkId(head, firstEraTimestamp - 5).Next, Is.EqualTo(firstEraTimestamp), "a legacy peer learns the era start");
        Assert.That(eraForks.GetForkId(head, firstEraTimestamp - 5).ForkHash, Is.EqualTo(legacyForks.GetForkId(head, firstEraTimestamp - 5).ForkHash),
            "before the era the checksum is the legacy chain's");
        Assert.That(eraForks.GetForkId(head + 1, firstEraTimestamp).ForkHash, Is.Not.EqualTo(legacyForks.GetForkId(head + 1, firstEraTimestamp).ForkHash),
            "from the first era block the checksum includes the first era timestamp");
    }

    [TestCase(GnosisSpecProvider.CancunTimestamp - 1, true, TestName = "S0BeforeCancun")]
    [TestCase(GnosisSpecProvider.CancunTimestamp + 1, false, TestName = "S0AfterCancun")]
    [TestCase(GnosisSpecProvider.ShanghaiTimestamp + 1, true, TestName = "S0AfterShanghai")]
    public void TryGetForkSpec_GnosisChainSpec_EraOnlyForForksFromS0(ulong firstEraTimestamp, bool cancunIsEra)
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile("chainspec/gnosis.json");
        EezSpecProvider provider = new(new ChainSpecBasedSpecProvider(chainSpec),
            EezChainRules.Rollup0.WithFork(ForkChainFixture.Anchor with { FirstEraTimestamp = firstEraTimestamp }));

        bool cancunFound = provider.TryGetForkSpec(CancunGnosis.Instance.Name, out IReleaseSpec? cancun);
        bool shanghaiFound = provider.TryGetForkSpec(ShanghaiGnosis.Instance.Name, out IReleaseSpec? shanghai);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancunFound && shanghaiFound, Is.True, "precondition: the Gnosis chain spec knows its named forks");
            Assert.That(cancun is EezReleaseSpec { IsEraSpec: true }, Is.EqualTo(cancunIsEra), "Cancun is era only when it activates after S0");
            Assert.That(shanghai is EezReleaseSpec { IsEraSpec: true }, Is.False, "Shanghai activates before every S0 here");
        }
    }

    [TestCase(0L, true, TestName = "SharesLegacyForkTimestamp_AtCancun_True")]
    [TestCase(-1L, false, TestName = "SharesLegacyForkTimestamp_BeforeCancun_False")]
    public void SharesLegacyForkTimestamp_FindsALegacyForkAtTheFirstEraTimestamp(long offset, bool expected)
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile("chainspec/gnosis.json");
        ForkAnchor fork = ForkChainFixture.Anchor with { FirstEraTimestamp = (ulong)((long)GnosisSpecProvider.CancunTimestamp + offset) };

        Assert.That(fork.SharesLegacyForkTimestamp(new ChainSpecBasedSpecProvider(chainSpec)), Is.EqualTo(expected), "the era start must change the fork ID on its own");
    }

    [Test]
    public void Constructor_FirstEraTimestampAlreadyATransition_KeepsTheTransitions()
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile("chainspec/gnosis.json");
        ChainSpecBasedSpecProvider legacy = new(chainSpec);
        EezChainRules rules = EezChainRules.Rollup0.WithFork(ForkChainFixture.Anchor with { FirstEraTimestamp = GnosisSpecProvider.CancunTimestamp });

        Assert.That(new EezSpecProvider(legacy, rules).TransitionActivations, Is.EqualTo(legacy.TransitionActivations), "the insertion is idempotent");
    }

    [Test]
    public void Constructor_OverAWrappedEezSpecProvider_KeepsItsTransitions()
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile("chainspec/gnosis.json");
        EezChainRules rules = EezChainRules.Rollup0.WithFork(ForkChainFixture.Anchor with { FirstEraTimestamp = GnosisSpecProvider.CancunTimestamp - 1 });
        EezSpecProvider eez = new(new ChainSpecBasedSpecProvider(chainSpec), rules);

        EezSpecProvider scoped = new(new Nethermind.State.OverridableEnv.OverridableSpecProvider(new OverridableSpecProvider(eez, static spec => spec)), rules);

        Assert.That(scoped.TransitionActivations, Is.EqualTo(eez.TransitionActivations), "a scope that wraps the node's provider again must not add the era start twice");
    }

    [TestCase("\"0x0000000000000000000000000000000000000001\"", TestName = "ConfiguredCollector")]
    [TestCase("\"0x0000000000000000000000000000000000000000\"", TestName = "ZeroAddressCollector")]
    public void FromGenesis_FeeCollector_IsSharedByGenesisAndBlockSpecs(string address)
    {
        using JsonDocument genesis = JsonDocument.Parse($"{{\"config\":{{\"feeCollector\":{address}}}}}");
        EezChainRules rules = EezChainRules.FromGenesis(genesis.RootElement);
        EezSpecProvider provider = new(new TestSpecProvider(Osaka.Instance), rules);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(provider.GenesisSpec.FeeCollector, Is.EqualTo(rules.FeeCollector), "genesis and ordinary execution use the same collector");
        Assert.That(provider.GetSpec(new ForkActivation(1)).FeeCollector, Is.EqualTo(rules.FeeCollector), "all block paths honor the configured collector");
    }

    [TestCase("null", TestName = "NullCollectorRejected")]
    [TestCase("1", TestName = "NumericCollectorRejected")]
    [TestCase("\"0x1234\"", TestName = "ShortCollectorRejected")]
    public void FromGenesis_InvalidFeeCollector_IsRejected(string value)
    {
        using JsonDocument genesis = JsonDocument.Parse($"{{\"config\":{{\"feeCollector\":{value}}}}}");
        Assert.Throws<InvalidDataException>(() => EezChainRules.FromGenesis(genesis.RootElement));
    }

    [Test]
    public void FromGenesis_L2ForkAfterOsaka_IsRejectedEvenWhenScheduledInTheFuture(
        [Values("amsterdamTime", "bogotaTime")] string fork, [Values(0UL, ulong.MaxValue)] ulong time, [Values] bool rollupX)
    {
        string section = rollupX ? ",\"rollupX\":{}" : "";
        using JsonDocument genesis = JsonDocument.Parse($"{{\"config\":{{\"osakaTime\":0,\"{fork}\":{time}{section}}}}}");
        Assert.That(() => EezChainRules.FromGenesis(genesis.RootElement), Throws.TypeOf<InvalidDataException>()
            .With.Message.EqualTo("L2 execution forks after Osaka are unsupported: native budgets require receipt gas accounting."));
    }

    private static TestCaseData[] DepositContractCases() =>
    [
        Deposit(Osaka.Instance, Address.Zero, Eip6110Constants.MainnetDepositContractAddress, "GethGenesisWithoutDepositContract"),
        Deposit(Osaka.Instance, null, Eip6110Constants.MainnetDepositContractAddress, "ChainSpecWithoutDepositContract"),
        Deposit(Osaka.Instance, TestItem.AddressA, TestItem.AddressA, "ConfiguredDepositContract"),
        Deposit(Cancun.Instance, null, null, "BeforeEip6110"),
    ];

    private static TestCaseData Deposit(IReleaseSpec fork, Address? configured, Address? expected, string name) =>
        new(new OverridableReleaseSpec(fork) { DepositContractAddress = configured }, expected) { TestName = name };
}
