// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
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
    public void RollupXSystemTransactionGas_DoesNotAllocate()
    {
        EezChainRules rules = EezChainRules.NativeRollupX(new RollupXSchedule(1, 5, new RollupXL1Reference(1, 1, TestItem.KeccakA, 100, TestItem.KeccakB), 100), Address.FromNumber(123));
        BlockHeader header = Build.A.BlockHeader.WithGasLimit(30_000_000).WithGasUsed(20_000_000).TestObject;
        Assert.That(rules.SystemTransactionGas(header), Is.EqualTo(10_000_000UL));
        long allocated = long.MaxValue;
        for (int window = 0; window < 5; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            ulong total = 0;
            for (int i = 0; i < 1_000; i++) total += rules.SystemTransactionGas(header);
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.That(total, Is.EqualTo(10_000_000_000UL));
        }
        Assert.That(allocated, Is.Zero);
    }

    [Test]
    public void GetSpec_SpecNamingADepositContract_IsServedUndecorated()
    {
        IReleaseSpec inner = new OverridableReleaseSpec(Osaka.Instance) { DepositContractAddress = TestItem.AddressA };
        EezSpecProvider specProvider = new(new TestSpecProvider(inner), EezChainRules.Rollup0);
        Assert.That(specProvider.GetSpec(new ForkActivation(1)), Is.SameAs(inner),
            "a spec with nothing to override keeps its direct property reads on the processing path");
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
