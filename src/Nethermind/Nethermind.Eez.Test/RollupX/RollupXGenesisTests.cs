// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Eez.Execution;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public partial class RollupXGenesisTests
{
    private const ulong ReferenceTimestamp = 1_796_489_589;
    private static readonly Hash256 ReferenceHash = new("0x13905d480d7975441cf8316121bccf1ac210bfc5a6246642e56db888f5ded659");
    internal static readonly Hash256 GenesisStateRoot = new("0x88f1a6116a348149b110c9f90a95b3efd76375c00b88584389f9c5d6e9ad41f2");
    internal static readonly Hash256 GenesisHash = new("0xafff13f49c92cccd4cedde2c68e493320d65f0ffa4d9e2b948dfc97363abe674");

    [Test]
    public void FromGenesis_NativeRollupXSection_ReadsTheSchedule()
    {
        EezChainRules rules = EezChainRules.FromGenesis(Genesis());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rules.IsRollupX, Is.True, "a rollupX section selects the RollupX rules");
            Assert.That(rules.Eezl2Address, Is.EqualTo(EezConstants.RollupXEezl2Address));
        }
        RollupXSchedule schedule = rules.Schedule!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((schedule.BlockIntervalSeconds, schedule.SyncIntervalBlocks), Is.EqualTo((2UL, 6U)));
            Assert.That(schedule.L1Reference, Is.EqualTo(new RollupXL1Reference(NativeReplay.L1ChainId, 0, ReferenceHash, ReferenceTimestamp, Keccak.Zero)));
            Assert.That(schedule.Timestamp(7), Is.EqualTo(ReferenceTimestamp + 12 + 2 * 7), "block n sits n intervals after genesis");
            Assert.That(schedule.IsSyncPosition(12) && !schedule.IsSyncPosition(13), Is.True, "every sixth block is a Sync position");
        }
    }

    /// <summary>
    /// The native devnet genesis, captured by the live CI, reads as its devnet schedule and builds to the initial
    /// block hash its registry recorded.
    /// </summary>
    [Test]
    public void FromGenesisFile_NativeDevnet_BuildsTheRegisteredGenesisHash()
    {
        string path = StatelessFixtures.PathOf(NativeReplay.Fixture, "l2-genesis.json");
        EezChainRules rules = EezChainRules.FromGenesisFile(path);
        using FileStream file = File.OpenRead(path);
        ChainSpec chainSpec = new GethGenesisLoader(new EthereumJsonSerializer()).Load(file);
        ISpecProvider specProvider = new EezSpecProvider(new ChainSpecBasedSpecProvider(chainSpec), rules);
        IWorldState state = TestWorldStateFactory.CreateForTest();
        GenesisBuilder builder = new(chainSpec, specProvider, state, Substitute.For<ITransactionProcessor>(), Substitute.For<IGenesisPostProcessor>());

        Block genesis;
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            genesis = builder.Build();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rules.Schedule!.L1Reference, Is.EqualTo(new RollupXL1Reference(NativeReplay.L1ChainId, 0, ReferenceHash, ReferenceTimestamp, Keccak.Zero)));
            Assert.That(genesis.StateRoot, Is.EqualTo(GenesisStateRoot));
            Assert.That(genesis.Hash, Is.EqualTo(GenesisHash));
        }
    }

    [Test]
    public void FromGenesis_NoRollupXSection_IsRollup0()
    {
        EezChainRules rules = EezChainRules.FromGenesis(Genesis(static g => g["config"]!.AsObject().Remove("rollupX")));

        Assert.That(rules, Is.SameAs(EezChainRules.Rollup0));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rules.ProtocolBalanceAccounts, Is.Empty, "rollup0 burns nothing");
            Assert.That(rules.BaseFeeMaxChangeDenominator, Is.Null, "rollup0 keeps the fork's EIP-1559 denominator");
        }
    }

    [TestCaseSource(nameof(InvalidGenesis))]
    public void FromGenesis_BrokenRule_Throws(Action<JsonObject> mutate) =>
        Assert.Throws<InvalidDataException>(() => EezChainRules.FromGenesis(Genesis(mutate)));

    private static TestCaseData[] InvalidGenesis() =>
    [
        Case("UnknownSectionKey", static g => Section(g)["extra"] = 1),
        Case("UnknownReferenceKey", static g => Reference(g)["parentHash"] = ReferenceHash.ToString()),
        Case("MissingInterval", static g => Section(g).Remove("blockIntervalSeconds")),
        Case("HexInterval", static g => Section(g)["blockIntervalSeconds"] = "0x2"),
        Case("ZeroInterval", static g => Section(g)["blockIntervalSeconds"] = 0),
        Case("SinglePosition", static g => Section(g)["syncIntervalBlocks"] = 1),
        Case("ZeroReferenceHash", static g => Reference(g)["hash"] = Keccak.Zero.ToString()),
        Case("ChiadoWithMainnetSchedule", static g => Reference(g)["chainId"] = 10200),
        Case("MainnetWithChiadoSchedule", static g =>
        {
            Reference(g)["chainId"] = 1;
            Section(g)["blockIntervalSeconds"] = 1;
            Section(g)["syncIntervalBlocks"] = 5;
        }),
        Case("GenesisOffTheSlotGrid", static g => g["timestamp"] = $"0x{ReferenceTimestamp + 7:x}"),
        Case("GenesisBeforeItsReference", static g => g["timestamp"] = $"0x{ReferenceTimestamp - 5:x}"),
        Case("MixHashIsNotTheReferenceRandao", static g => g["mixHash"] = Keccak.OfAnEmptyString.ToString()),
        Case("PragueNotAtGenesis", static g => g["config"]!["pragueTime"] = 5),
        Case("OsakaMissing", static g => g["config"]!.AsObject().Remove("osakaTime")),
        Case("AmsterdamScheduled", static g => g["config"]!["amsterdamTime"] = 100),
        Case("DaoFork", static g => g["config"]!["daoForkBlock"] = 0),
        Case("TerminalDifficultyNotPassed", static g => g["config"]!["terminalTotalDifficultyPassed"] = false),
        Case("TwoGweiBaseFee", static g => g["baseFeePerGas"] = "0x77359400"),
        Case("NoHistoryPredeploy", static g => g["alloc"]!.AsObject().Remove("0x0000f90827f1c53a10cb7a02335b175320002935")),
        Case("HistoryPredeployWithOtherCode", static g => g["alloc"]!["0x0000f90827f1c53a10cb7a02335b175320002935"]!["code"] = "0x00"),
        Case("HistoryPredeployWithStorage", static g => g["alloc"]!["0x0000f90827f1c53a10cb7a02335b175320002935"]!["storage"] =
            new JsonObject { ["0x01"] = "0x01" }),
    ];

    private static TestCaseData Case(string name, Action<JsonObject> mutate) => new TestCaseData(mutate).SetName(name);

    private static JsonObject Section(JsonObject genesis) => genesis["config"]!["rollupX"]!.AsObject();

    private static JsonObject Reference(JsonObject genesis) => Section(genesis)["l1Reference"]!.AsObject();

    private static JsonElement Genesis(Action<JsonObject>? mutate = null)
    {
        JsonObject genesis = JsonNode.Parse(File.ReadAllBytes(StatelessFixtures.PathOf(NativeReplay.Fixture, "l2-genesis.json")))!.AsObject();
        mutate?.Invoke(genesis);
        return JsonDocument.Parse(genesis.ToJsonString()).RootElement;
    }
}
