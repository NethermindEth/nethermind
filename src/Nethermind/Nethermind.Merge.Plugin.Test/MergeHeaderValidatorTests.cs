// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Forks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

public class MergeHeaderValidatorTests
{
    private class Context
    {
        public IPoSSwitcher PoSSwitcher => Substitute.For<IPoSSwitcher>();
        public IHeaderValidator PreMergeHeaderValidator => Substitute.For<IHeaderValidator>();

        public IBlockTree BlockTree => Substitute.For<IBlockTree>();

        public ISealValidator SealValidator => Substitute.For<ISealValidator>();

        public MergeHeaderValidator MergeHeaderValidator => new(
            PoSSwitcher,
            PreMergeHeaderValidator,
            BlockTree,
            MainnetSpecProvider.Instance,
            SealValidator,
            LimboLogs.Instance
        );
    }

    [Test]
    public void TestZeroDifficultyPoWBlock()
    {
        BlockHeader parent = Build.A.BlockHeader
            .WithDifficulty(900)
            .TestObject;

        BlockHeader header = Build.A.BlockHeader
            .WithParent(parent)
            .WithDifficulty(0)
            .TestObject;

        Context ctx = new();
        ctx.PoSSwitcher.IsPostMerge(header).Returns(false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.MergeHeaderValidator.Validate(header, parent, false, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(ZeroDifficultyProofOfWorkError));
        }
    }

    private const string ZeroDifficultyProofOfWorkError = "A proof-of-work block cannot have zero difficulty.";
    private const string NonTerminalParentError = "A proof-of-stake block cannot follow a non-terminal proof-of-work parent.";

    [Test]
    public void Composed_merge_validators_reject_zero_difficulty_uncle()
    {
        BlockHeader parent = Build.A.BlockHeader.WithNumber(1).WithDifficulty(1).TestObject;
        BlockHeader uncle = Build.A.BlockHeader.WithParent(parent).WithDifficulty(0).TestObject;
        IPoSSwitcher switcher = Substitute.For<IPoSSwitcher>();
        switcher.GetBlockConsensusInfo(uncle).Returns((false, true));
        ISealValidator seal = new MergeSealValidator(switcher, Always.Valid);
        IHeaderValidator validator = new MergeHeaderValidator(switcher, Substitute.For<IHeaderValidator>(),
            Substitute.For<IBlockTree>(), MainnetSpecProvider.Instance, seal, LimboLogs.Instance);

        bool valid = validator.Validate(uncle, parent, isUncle: true, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False);
            Assert.That(error, Is.EqualTo(ZeroDifficultyProofOfWorkError));
        }
    }

    public enum ParentKind
    {
        NonTerminalProofOfWork,
        TerminalProofOfWork,
        ProofOfStake
    }

    /// <summary>Where the parent's total difficulty can be found when the child is validated.</summary>
    public enum ParentTotalDifficultySource
    {
        BlockTree,
        ZeroInBlockTree,
        Unknown
    }

    [Test]
    public void Pos_child_requires_a_terminal_or_pos_parent(
        [Values] ParentKind parentKind,
        [Values] ParentTotalDifficultySource parentTotalDifficultySource,
        [Values] bool childHasTotalDifficulty,
        [Values] bool isUncle)
    {
        const ulong ttd = 10;
        TestSpecProvider specProvider = new(Paris.Instance) { TerminalTotalDifficulty = ttd };
        bool posParent = parentKind == ParentKind.ProofOfStake;
        UInt256 parentTotalDifficulty = parentKind == ParentKind.NonTerminalProofOfWork ? ttd - 1 : ttd;
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithDifficulty(posParent ? 0UL : 1UL)
            .WithNonce(posParent ? 0UL : 1000UL)
            .TestObject;
        BlockHeader header = Build.A.BlockHeader
            .WithParent(parent)
            .WithDifficulty(0)
            .WithNonce(0)
            .WithTimestamp(parent.Timestamp + 1)
            .WithBaseFee(BaseFeeCalculator.Calculate(parent, Paris.Instance))
            .TestObject;
        using IContainer ctx = BuildContainer(specProvider, Substitute.For<IHeaderValidator>());
        IBlockTree blockTree = ctx.Resolve<IBlockTree>();

        if (parentTotalDifficultySource != ParentTotalDifficultySource.Unknown)
        {
            // A header inserted before its total difficulty is known is stored with zero.
            blockTree.Insert(parent, parentTotalDifficultySource == ParentTotalDifficultySource.ZeroInBlockTree ? null : parentTotalDifficulty, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        }

        if (childHasTotalDifficulty)
        {
            blockTree.Insert(header, parentTotalDifficulty, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        }

        bool parentTotalDifficultyKnown = parentTotalDifficultySource == ParentTotalDifficultySource.BlockTree;
        // With neither total difficulty known the parent rule cannot apply, and the header is validated by its difficulty as before.
        bool expectedValid = !isUncle && (parentKind != ParentKind.NonTerminalProofOfWork || (!childHasTotalDifficulty && !parentTotalDifficultyKnown));
        string expectedError = !isUncle && parentTotalDifficultyKnown ? NonTerminalParentError : ZeroDifficultyProofOfWorkError;

        bool valid = ctx.Resolve<IHeaderValidator>().Validate(header, parent, isUncle, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.EqualTo(expectedValid));
            Assert.That(error, Is.EqualTo(expectedValid ? null : expectedError));
        }
    }

    [Test]
    public void Orphaned_pos_header_is_validated_without_the_parent_rule()
    {
        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        poSSwitcher.TerminalTotalDifficulty.Returns((UInt256?)new UInt256(10));
        poSSwitcher.IsPostMerge(Arg.Any<BlockHeader>()).Returns(true);
        poSSwitcher.GetBlockConsensusInfo(Arg.Any<BlockHeader>()).Returns((false, true));
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        MergeHeaderValidator validator = new(poSSwitcher, Substitute.For<IHeaderValidator>(), blockTree, MainnetSpecProvider.Instance, Always.Valid, LimboLogs.Instance);
        BlockHeader header = Build.A.BlockHeader.WithDifficulty(0).WithNonce(0).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(validator.ValidateOrphaned(header, out string? error), Is.True, error);
            Assert.That(() => blockTree.DidNotReceiveWithAnyArgs().GetInfo(default, default!), Throws.Nothing);
        }
    }

    public enum ParentConsensus
    {
        PreMergeGenesis,
        ZeroDifficultyPreMergeGenesis,
        PreMerge,
        BeforeTerminal,
        Terminal,
        PostMerge,
        PostMergeGenesis
    }

    [Test]
    public void Pow_child_requires_a_pre_terminal_parent([Values] ParentConsensus parentConsensus)
    {
        bool postMergeParent = parentConsensus is ParentConsensus.PostMerge or ParentConsensus.PostMergeGenesis;
        bool powChildAllowed = !postMergeParent && parentConsensus != ParentConsensus.Terminal;
        bool genesis = parentConsensus is ParentConsensus.PreMergeGenesis or ParentConsensus.ZeroDifficultyPreMergeGenesis or ParentConsensus.PostMergeGenesis;
        TestSpecProvider specProvider = new(Paris.Instance)
        {
            TerminalTotalDifficulty = parentConsensus == ParentConsensus.PostMergeGenesis ? 0UL : 10UL
        };
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(genesis ? 0UL : 1UL)
            .WithDifficulty(postMergeParent || parentConsensus == ParentConsensus.ZeroDifficultyPreMergeGenesis ? 0UL : 1UL)
            .WithNonce(postMergeParent ? 0UL : 1000UL)
            .TestObject;
        BlockHeader header = Build.A.BlockHeader.WithParent(parent).WithDifficulty(1).WithTimestamp(parent.Timestamp + 1).TestObject;
        IHeaderValidator preMergeValidator = Substitute.For<IHeaderValidator>();
        preMergeValidator.Validate(header, parent, false, out Arg.Any<string?>(), true).Returns(true);
        using IContainer ctx = BuildContainer(specProvider, preMergeValidator);
        if (!genesis)
        {
            UInt256 parentTotalDifficulty = parentConsensus is ParentConsensus.PostMerge or ParentConsensus.Terminal ? 10UL :
                parentConsensus == ParentConsensus.BeforeTerminal ? 9UL : 1UL;
            ctx.Resolve<IBlockTree>().Insert(parent, parentTotalDifficulty, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        }

        Assert.That(ctx.Resolve<IHeaderValidator>().Validate(header, parent), Is.EqualTo(powChildAllowed));
    }

    private static IContainer BuildContainer(TestSpecProvider specProvider, IHeaderValidator preMergeValidator) =>
        new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<ISpecProvider>(specProvider)
            .AddSingleton(new ChainSpec { Parameters = new ChainParameters { TerminalTotalDifficulty = specProvider.TerminalTotalDifficulty } })
            .AddSingleton<IMergeConfig>(new MergeConfig())
            .AddSingleton<IPoSSwitcher, PoSSwitcher>()
            .AddSingleton<ISealValidator>(Always.Valid)
            .AddSingleton<IHeaderValidator>(preMergeValidator)
            .AddDecorator<IHeaderValidator, MergeHeaderValidator>()
            .Build();

    [Test]
    public void Post_merge_header_validation_does_not_allocate()
    {
        const int Iterations = 1_000;
        const int Windows = 5;
        const ulong ttd = 10;
        TestSpecProvider specProvider = new(Paris.Instance) { TerminalTotalDifficulty = ttd };
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithDifficulty(0)
            .WithNonce(0)
            .TestObject;
        BlockHeader header = Build.A.BlockHeader
            .WithParent(parent)
            .WithDifficulty(0)
            .WithNonce(0)
            .WithTimestamp(parent.Timestamp + 1)
            .WithBaseFee(BaseFeeCalculator.Calculate(parent, Paris.Instance))
            .TestObject;
        using IContainer ctx = BuildContainer(specProvider, Substitute.For<IHeaderValidator>());
        ctx.Resolve<IBlockTree>().Insert(parent, ttd, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        IHeaderValidator validator = ctx.Resolve<IHeaderValidator>();
        Assert.That(validator.Validate(header, parent, false, out string? error, false), Is.True, error);

        long allocated = long.MaxValue;
        for (int window = 0; window < Windows; window++)
        {
            long before = System.GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Iterations; i++) validator.Validate(header, parent, false, out _, false);
            allocated = Math.Min(allocated, System.GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.That(allocated, Is.Zero);
    }

    [TestCase(true, TestName = "{m}(nonce)")]
    [TestCase(false, TestName = "{m}(uncles hash)")]
    public void Post_merge_header_with_a_wrong_pow_field_is_rejected(bool wrongNonce)
    {
        const ulong ttd = 10;
        TestSpecProvider specProvider = new(Paris.Instance) { TerminalTotalDifficulty = ttd };
        BlockHeader parent = Build.A.BlockHeader
            .WithNumber(1)
            .WithDifficulty(0)
            .WithNonce(0)
            .TestObject;
        BlockHeaderBuilder headerBuilder = Build.A.BlockHeader
            .WithParent(parent)
            .WithDifficulty(0)
            .WithNonce(wrongNonce ? 1UL : 0UL)
            .WithTimestamp(parent.Timestamp + 1)
            .WithBaseFee(BaseFeeCalculator.Calculate(parent, Paris.Instance));
        if (!wrongNonce) headerBuilder = headerBuilder.WithUnclesHash(Keccak.Zero);
        BlockHeader header = headerBuilder.TestObject;
        using IContainer ctx = BuildContainer(specProvider, Substitute.For<IHeaderValidator>());
        ctx.Resolve<IBlockTree>().Insert(parent, ttd, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);

        Assert.That(ctx.Resolve<IHeaderValidator>().Validate(header, parent, false, out _, false), Is.False);
    }
}
