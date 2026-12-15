// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Follower;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.Fork;

public class ForkStartupTests
{
    private const ulong F = 5;
    private const ulong BeforeS0 = ForkChainFixture.FirstEraTimestamp - 100;
    private const ulong AfterS0 = ForkChainFixture.FirstEraTimestamp + 100_000;
    private const ulong LegacySlotSeconds = 4;

    private readonly ForkAnchor _gridAnchor = ForkChainFixture.Anchor;

    [Test]
    public void Startup_MatchingChain_Starts()
    {
        IBlockTree tree = Tree(headAt: F);

        Assert.That(() => EezForkStartup.Verify(Rules(tree), tree, Reader(), LegacySlotSeconds), Throws.Nothing, "the database is the legacy chain at F");
    }

    [Test]
    public void Startup_MissingF_Refuses()
    {
        IBlockTree tree = Tree(headAt: F);
        EezChainRules rules = EezChainRules.Rollup0.WithFork(Anchor(tree) with { Number = F + 3 });

        Assert.That(() => EezForkStartup.Verify(rules, tree, Reader(), LegacySlotSeconds), Throws.TypeOf<InvalidConfigurationException>(), "the head is below the file's F");
    }

    [Test]
    public void Startup_WrongHashAtF_Refuses([Values(F, F + 4)] ulong headAt)
    {
        IBlockTree tree = Tree(headAt);
        EezChainRules rules = EezChainRules.Rollup0.WithFork(Anchor(tree) with { Hash = TestItem.KeccakA });

        Assert.That(() => EezForkStartup.Verify(rules, tree, Reader(), LegacySlotSeconds),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("the fork file names"), "the canonical F must be the file's F at any head");
    }

    [Test]
    public void Startup_ForkBlockWithoutPrevRandao_Refuses([Values(F, F + 4)] ulong headAt)
    {
        IBlockTree tree = Tree(headAt);
        EezChainRules rules = Rules(tree);
        tree.FindHeader(F, BlockTreeLookupOptions.RequireCanonical)!.MixHash = null;

        Assert.That(() => EezForkStartup.Verify(rules, tree, Reader(), LegacySlotSeconds),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("no prevRandao"), "the first era block copies F's prevRandao");
    }

    [Test]
    public void Startup_WrongStateRootAtF_Refuses()
    {
        IBlockTree tree = Tree(headAt: F);
        EezChainRules rules = EezChainRules.Rollup0.WithFork(Anchor(tree) with { StateRoot = TestItem.KeccakA });

        Assert.That(() => EezForkStartup.Verify(rules, tree, Reader(), LegacySlotSeconds),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("state root"), "F's state root must be the file's");
    }

    [Test]
    public void Startup_NoStateAtF_Refuses()
    {
        IBlockTree tree = Tree(headAt: F);

        Assert.That(() => EezForkStartup.Verify(Rules(tree), tree, Reader(hasState: false), LegacySlotSeconds), Throws.TypeOf<InvalidConfigurationException>(),
            "the first era block needs F's state");
    }

    [Test]
    public void Startup_HeadBelowF_Refuses()
    {
        IBlockTree full = Tree(headAt: F);
        EezChainRules rules = Rules(full);

        Assert.That(() => EezForkStartup.Verify(rules, Tree(headAt: F - 1), Reader(), LegacySlotSeconds), Throws.TypeOf<InvalidConfigurationException>(),
            "the database has not reached F");
    }

    [Test]
    public void Startup_NoHead_Refuses() =>
        Assert.That(() => EezForkStartup.Verify(EezChainRules.Rollup0.WithFork(ForkChainFixture.Anchor), Build.A.BlockTree().TestObject, Reader(), LegacySlotSeconds),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("below the fork block"), "an empty database has no F");

    [TestCase(5UL, false, TestName = "LegacyTimestamp")]
    [TestCase(0UL, true, TestName = "LegacyBlockAtS0WithBeaconRoot")]
    public void Startup_LegacyHeadAboveF_Refuses(ulong timestampShift, bool beaconRoot)
    {
        IBlockTree tree = Tree(headAt: F + 3, timestampShift, beaconRoot ? TestItem.KeccakB : null);

        Assert.That(() => EezForkStartup.Verify(Rules(tree), tree, Reader(), LegacySlotSeconds),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("not the EEZ chain"),
            "a legacy block above F differs from N in its timestamp or its parent beacon block root");
    }

    [Test]
    public void Startup_FirstEraBlockMissing_Refuses()
    {
        IBlockTree full = Tree(headAt: F + 3);
        IBlockTree tree = Substitute.For<IBlockTree>();
        tree.Head.Returns(full.Head);
        tree.FindHeader(F, BlockTreeLookupOptions.RequireCanonical).Returns(full.FindHeader(F, BlockTreeLookupOptions.RequireCanonical));

        Assert.That(() => EezForkStartup.Verify(Rules(full), tree, Reader(), LegacySlotSeconds),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains($"block {F + 1} is missing"), "a head above F needs N");
    }

    [Test]
    public void Startup_RestartAboveFWithPrunedState_Starts()
    {
        IBlockTree tree = Tree(headAt: F + 70);

        Assert.That(() => EezForkStartup.Verify(Rules(tree), tree, Reader(hasState: false, account: new AccountStruct(0, 5, Keccak.EmptyTreeHash, TestItem.KeccakA)), LegacySlotSeconds),
            Throws.Nothing, "above F pruning removed F's state and the EEZL2 code is installed");
    }

    [Test]
    public void Startup_S0NotAfterF_Refuses()
    {
        IBlockTree tree = Tree(headAt: F);
        BlockHeader f = tree.FindHeader(F, BlockTreeLookupOptions.RequireCanonical)!;
        EezChainRules rules = EezChainRules.Rollup0.WithFork(Anchor(tree) with { FirstEraTimestamp = f.Timestamp });

        Assert.That(() => EezForkStartup.Verify(rules, tree, Reader(), LegacySlotSeconds), Throws.TypeOf<InvalidConfigurationException>(), "N must come after F");
    }

    [Test]
    public void Startup_Eezl2CodeHashDiffers_Refuses()
    {
        IBlockTree tree = Tree(headAt: F);

        Assert.That(() => EezForkStartup.Verify(Rules(tree), tree, Reader(account: new AccountStruct(0, 5, Keccak.EmptyTreeHash, TestItem.KeccakA)), LegacySlotSeconds),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("code hash"), "F must hold the EEZL2 code the fork file names");
    }

    [TestCase(true, TestName = "BalanceOnly")]
    [TestCase(false, TestName = "NoAccount")]
    public void Startup_Eezl2AddressWithoutCode_Refuses(bool accountExists)
    {
        IBlockTree tree = Tree(headAt: F);

        Assert.That(() => EezForkStartup.Verify(Rules(tree), tree, Reader(account: new AccountStruct(0, 5), accountExists: accountExists), LegacySlotSeconds),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("has no code"), "EEZL2 is deployed before the fork, so F holds its code");
    }

    [TestCase(5UL, TestName = "FiveSecondSlots")]
    [TestCase(0UL, TestName = "NoSlotTime")]
    public void Startup_S0OffLegacySlotGrid_Refuses(ulong legacySlotSeconds)
    {
        IBlockTree tree = Tree(headAt: F);

        Assert.That(() => EezForkStartup.Verify(Rules(tree), tree, Reader(), legacySlotSeconds),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("legacy slot grid"), "S0 starts a legacy slot, 12 s after F here");
    }

    [Test]
    public void Execute_HeadAtFWithoutState_Refuses() =>
        Assert.That(() => Step(headAt: F).Execute(CancellationToken.None), Throws.TypeOf<InvalidConfigurationException>(),
            "at F the state of F must exist");

    [Test]
    public void Execute_HeadAboveFWithoutState_Starts() =>
        Assert.That(() => Step(headAt: F + 1).Execute(CancellationToken.None), Throws.Nothing, "above F the state of F may be pruned");

    [Test]
    public void Execute_LegacyForkAtS0_Refuses() =>
        Assert.That(() => Step(headAt: F + 1, legacyForkAtS0: true).Execute(CancellationToken.None),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("legacy fork timestamp"), "the era start must change the fork ID on its own");

    [Test]
    public void Execute_FinalizedOffGrid_Refuses() =>
        Assert.That(() => Step(headAt: F + 1, finalizedBeforeS0: 121).Execute(CancellationToken.None),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("slot grid"), "the step runs the slot grid check");

    [TestCase(12_000u, 720UL, TestName = "TwelveSecondSlots")]
    [TestCase(5_000u, 300UL, TestName = "FiveSecondSlots")]
    [TestCase(5_000u, 35UL, TestName = "FiveSecondSlotsSevenSlotsBefore")]
    public void Fork_S0OnFinalizedBlockGrid_Accepted(uint slotMs, ulong secondsBeforeS0) =>
        Assert.That(() => EezForkStartup.VerifySlotGrid(_gridAnchor, L1(ForkChainFixture.FirstEraTimestamp - secondsBeforeS0), slotMs, BeforeS0), Throws.Nothing,
            "S0 is a whole number of slots after the finalized L1 block");

    [TestCase(12_000u, 721UL, TestName = "TwelveSecondSlots")]
    [TestCase(5_000u, 301UL, TestName = "FiveSecondSlots")]
    [TestCase(5_000u, 24UL, TestName = "FiveSecondSlotsTwentyFourSeconds")]
    public void Fork_S0OffFinalizedBlockGrid_Refused(uint slotMs, ulong secondsBeforeS0) =>
        Assert.That(() => EezForkStartup.VerifySlotGrid(_gridAnchor, L1(ForkChainFixture.FirstEraTimestamp - secondsBeforeS0), slotMs, BeforeS0),
            Throws.TypeOf<InvalidConfigurationException>(), "S0 must be an L1 slot timestamp");

    [TestCase(5_500u, TestName = "FractionalSeconds")]
    [TestCase(0u, TestName = "Zero")]
    public void Fork_InvalidSlotTime_Refused(uint slotMs) =>
        Assert.That(() => EezForkStartup.VerifySlotGrid(_gridAnchor, L1(ForkChainFixture.FirstEraTimestamp - 11), slotMs, BeforeS0),
            Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains("whole number of seconds"), "the slot grid needs a positive whole number of seconds");

    [TestCase(12UL, TestName = "AfterS0")]
    [TestCase(0UL, TestName = "AtS0")]
    public void Startup_S0BeforeFinalizedBlock_Refuses(ulong finalizedAfterS0) =>
        Assert.That(() => EezForkStartup.VerifySlotGrid(_gridAnchor, L1(ForkChainFixture.FirstEraTimestamp + finalizedAfterS0), 12_000, BeforeS0),
            Throws.TypeOf<InvalidConfigurationException>(), "before S0, L1 must not have finalized S0 yet");

    [TestCase(0UL, AfterS0, TestName = "AtS0")]
    [TestCase(1200UL, AfterS0, TestName = "AfterS0")]
    [TestCase(12UL, ForkChainFixture.FirstEraTimestamp, TestName = "ClockAtS0")]
    public void Startup_LateJoinerOrRestart_Starts(ulong finalizedAfterS0, ulong now) =>
        Assert.That(() => EezForkStartup.VerifySlotGrid(_gridAnchor, L1(ForkChainFixture.FirstEraTimestamp + finalizedAfterS0), 12_000, now), Throws.Nothing,
            "after S0 a node joins or restarts while L1 finalized past S0");

    [Test]
    public void Startup_LateJoinerOffGrid_Refuses() =>
        Assert.That(() => EezForkStartup.VerifySlotGrid(_gridAnchor, L1(ForkChainFixture.FirstEraTimestamp + 1201), 12_000, AfterS0),
            Throws.TypeOf<InvalidConfigurationException>(), "the grid check holds after S0 too");

    [Test]
    public void Startup_NoFinalizedL1Block_Refuses() =>
        Assert.That(() => EezForkStartup.VerifySlotGrid(_gridAnchor, null, 12_000, BeforeS0), Throws.TypeOf<InvalidConfigurationException>(),
            "the slot grid needs a finalized L1 block");

    private static IBlockTree Tree(ulong headAt, ulong firstEraTimestampShift = 0, Hash256? firstEraBeaconRoot = null)
    {
        IBlockTree tree = Build.A.BlockTree().OfChainLength((int)Math.Min(headAt, F) + 1).TestObject;
        if (headAt <= F)
            return tree;

        ulong firstEraTimestamp = FirstEraTimestamp(tree) + firstEraTimestampShift;
        for (ulong number = F + 1; number <= headAt; number++)
        {
            Block parent = tree.Head!;
            Block block = Build.A.Block.WithParent(parent).WithNumber(number)
                .WithTimestamp(firstEraTimestamp + ForkAnchor.BlockIntervalSeconds * (number - F - 1))
                .WithParentBeaconBlockRoot(number == F + 1 ? firstEraBeaconRoot ?? Keccak.Zero : Keccak.Zero).TestObject;
            tree.SuggestBlock(block);
            tree.TryUpdateMainChain(block.Header, true, true);
        }

        return tree;
    }

    private static ulong FirstEraTimestamp(IBlockTree tree) => tree.FindHeader(F, BlockTreeLookupOptions.RequireCanonical)!.Timestamp + 12;

    private static ForkAnchor Anchor(IBlockTree tree)
    {
        BlockHeader f = tree.FindHeader(F, BlockTreeLookupOptions.RequireCanonical)!;
        return ForkChainFixture.Anchor with { Number = F, Hash = f.Hash!, StateRoot = f.StateRoot!, FirstEraTimestamp = FirstEraTimestamp(tree) };
    }

    private static EezChainRules Rules(IBlockTree tree) => EezChainRules.Rollup0.WithFork(Anchor(tree));

    private static EezForkStartup Step(ulong headAt, ulong finalizedBeforeS0 = 120, bool legacyForkAtS0 = false)
    {
        IBlockTree tree = Tree(headAt);
        EezChainRules rules = Rules(tree);
        IEezL1Api l1 = Substitute.For<IEezL1Api>();
        l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(L1(rules.Fork!.FirstEraTimestamp - finalizedBeforeS0));
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile("chainspec/gnosis.json");
        if (legacyForkAtS0)
            chainSpec.Parameters.Eip7702TransitionTimestamp = rules.Fork.FirstEraTimestamp;
        return new EezForkStartup(rules, tree, Reader(hasState: false), l1, new EezConfig(), new BlocksConfig { SecondsPerSlot = LegacySlotSeconds },
            new ManualTimestamper(DateTime.UnixEpoch.AddSeconds(rules.Fork.FirstEraTimestamp - 60)), chainSpec);
    }

    private static EezL1Block L1(ulong timestamp) => new() { Number = 100, Hash = TestItem.KeccakC, ParentHash = TestItem.KeccakD, Timestamp = timestamp };

    private static IStateReader Reader(bool hasState = true, AccountStruct? account = null, bool accountExists = true)
    {
        IStateReader reader = Substitute.For<IStateReader>();
        reader.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(hasState);
        AccountStruct result = accountExists ? account ?? new AccountStruct(0, 0, Keccak.EmptyTreeHash, ForkChainFixture.Eezl2CodeHash) : default;
        reader.TryGetAccount(Arg.Any<BlockHeader>(), Arg.Any<Address>(), out Arg.Any<AccountStruct>())
            .Returns(call =>
            {
                call[2] = result;
                return accountExists;
            });
        return reader;
    }
}
