// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Blockchain.Find;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Messages;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Validators;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class UnclesValidatorTests
{
    private Block _greatGrandparent;
    private Block _grandparent;
    private Block _parent;
    private Block _block;
    private IBlockTree _blockTree;
    private IHeaderValidator _headerValidator = null!;
    private ISealValidator _sealValidator = null!;

    private Block _duplicateUncle;

    [SetUp]
    public void Setup()
    {
        _blockTree = Build.A.BlockTree().OfChainLength(1).TestObject;
        _greatGrandparent = _blockTree.FindBlock(0, BlockTreeLookupOptions.None)!;
        _grandparent = Build.A.Block.WithParent(_greatGrandparent).TestObject;
        _duplicateUncle = Build.A.Block.WithParent(_greatGrandparent).TestObject;
        _parent = Build.A.Block.WithParent(_grandparent).WithUncles(_duplicateUncle).TestObject;
        _block = Build.A.Block.WithParent(_parent).TestObject;

        _blockTree.SuggestHeader(_grandparent.Header);
        _blockTree.SuggestHeader(_parent.Header);
        _blockTree.SuggestHeader(_block.Header);

        _headerValidator = Substitute.For<IHeaderValidator>();
        _sealValidator = Substitute.For<ISealValidator>();
        _sealValidator.ValidateSeal(Arg.Any<BlockHeader>(), force: true).Returns(true);
    }

    [Test]
    public void Rejects_an_uncle_when_its_full_seal_check_fails()
    {
        BlockHeader[] uncles = GetValidUncles(1);
        SetupHeaderValidator(uncles);
        _sealValidator.ValidateSeal(uncles[0], force: true).Returns(false);
        UnclesValidator validator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);

        Assert.That(validator.Validate(_block.Header, uncles), Is.False);
        _sealValidator.Received(1).ValidateSeal(uncles[0], force: true);
    }

    [Test]
    public void Checks_the_seal_of_each_of_two_distinct_uncles([Values] bool secondSealValid)
    {
        BlockHeader[] uncles =
        [
            Build.A.BlockHeader.WithParent(_grandparent.Header).WithExtraData([1]).TestObject,
            Build.A.BlockHeader.WithParent(_grandparent.Header).WithExtraData([2]).TestObject,
        ];
        SetupHeaderValidator(uncles);
        _sealValidator.ValidateSeal(uncles[1], force: true).Returns(secondSealValid);
        UnclesValidator validator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);

        bool valid = validator.Validate(_block.Header, uncles);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(uncles[0].Hash, Is.Not.EqualTo(uncles[1].Hash));
            Assert.That(valid, Is.EqualTo(secondSealValid));
            AssertHeaderValidatorReceivedProperCalls(uncles);
            _sealValidator.Received(1).ValidateSeal(uncles[0], force: true);
            _sealValidator.Received(1).ValidateSeal(uncles[1], force: true);
        }
    }

    [Test]
    public void Hints_the_uncle_epoch_before_validating_its_seal()
    {
        BlockHeader[] uncles = GetValidUncles(1);
        BlockHeader uncle = uncles[0];
        SetupHeaderValidator(uncles);
        bool hasHint = false;
        _sealValidator.When(validator => validator.HintValidationRange(Arg.Any<Guid>(), uncle.Number, uncle.Number))
            .Do(_ => hasHint = true);
        _sealValidator.ValidateSeal(uncle, force: true).Returns(_ => hasHint);
        UnclesValidator validator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);

        Assert.That(validator.Validate(_block.Header, uncles), Is.True);
        _sealValidator.Received(1).ReleaseValidationRange(Arg.Any<Guid>());
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_more_than_two_uncles_returns_false()
    {
        BlockHeader[] uncles = GetValidUncles(3);
        UnclesValidator unclesValidator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);
        Assert.That(unclesValidator.Validate(Build.A.BlockHeader.TestObject, uncles), Is.False);
        _headerValidator.DidNotReceive().Validate(Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<bool>());
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_uncle_is_self_returns_false()
    {
        BlockHeader[] uncles = new BlockHeader[1];
        uncles[0] = _block.Header;
        SetupHeaderValidator(uncles);

        UnclesValidator unclesValidator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);
        Assert.That(unclesValidator.Validate(_block.Header, uncles), Is.False);
        AssertHeaderValidatorReceivedProperCalls(uncles);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_uncle_is_brother_returns_false()
    {
        BlockHeader[] uncles = [Build.A.BlockHeader.TestObject];
        uncles[0].ParentHash = _parent.Hash;
        uncles[0].Number = _block.Number;
        SetupHeaderValidator(uncles);

        UnclesValidator unclesValidator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);
        Assert.That(unclesValidator.Validate(_block.Header, uncles), Is.False);
        AssertHeaderValidatorReceivedProperCalls(uncles);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_uncle_is_parent_returns_false()
    {
        BlockHeader[] uncles = [_parent.Header];
        SetupHeaderValidator(uncles);
        UnclesValidator unclesValidator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);
        Assert.That(unclesValidator.Validate(_block.Header, uncles), Is.False);
        AssertHeaderValidatorReceivedProperCalls(uncles);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_uncle_was_already_included_return_false()
    {
        BlockHeader[] uncles = { _duplicateUncle.Header };
        SetupHeaderValidator(uncles);
        UnclesValidator unclesValidator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);
        Assert.That(unclesValidator.Validate(_block.Header, uncles), Is.False);
        AssertHeaderValidatorReceivedProperCalls(uncles);
    }

    private BlockHeader[] GetValidUncles(int count)
    {
        BlockHeader[] uncles = new BlockHeader[count];
        for (int i = 0; i < count; i++)
        {
            uncles[i] = Build.A.BlockHeader.WithParent(_grandparent.Header).TestObject;
        }

        return uncles;
    }

    private void SetupHeaderValidator(BlockHeader[] uncles)
    {
        foreach (BlockHeader uncle in uncles)
        {
            _headerValidator.Validate(uncle,
                    _blockTree.FindParentHeader(uncle, BlockTreeLookupOptions.TotalDifficultyNotNeeded)!, true)
                .Returns(true);
        }
    }

    private void AssertHeaderValidatorReceivedProperCalls(BlockHeader[] uncles)
    {
        foreach (BlockHeader uncle in uncles)
        {
            _headerValidator.Received(1).Validate(uncle,
                _blockTree.FindParentHeader(uncle, BlockTreeLookupOptions.TotalDifficultyNotNeeded)!, true);
        }

        Assert.That(_headerValidator.ReceivedCalls().Count, Is.EqualTo(uncles.Length)); // No other calls happened
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void When_all_is_fine_returns_true()
    {
        BlockHeader[] uncles = GetValidUncles(1);
        SetupHeaderValidator(uncles);

        UnclesValidator unclesValidator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);
        Assert.That(unclesValidator.Validate(_block.Header, uncles));
        AssertHeaderValidatorReceivedProperCalls(uncles);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Grandpas_brother_is_fine()
    {
        BlockHeader[] uncles = GetValidUncles(1);
        uncles[0].Number = _grandparent.Number;
        uncles[0].ParentHash = _greatGrandparent.Hash;
        SetupHeaderValidator(uncles);

        UnclesValidator unclesValidator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);
        Assert.That(unclesValidator.Validate(_block.Header, uncles), Is.True);
        AssertHeaderValidatorReceivedProperCalls(uncles);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Same_uncle_twice_returns_false()
    {
        BlockHeader[] uncles = GetValidUncles(1).Union(GetValidUncles(1)).ToArray();

        UnclesValidator unclesValidator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);
        Assert.That(unclesValidator.Validate(_block.Header, uncles), Is.False);
        _headerValidator.DidNotReceive().Validate(Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<bool>());
    }

    [Test, MaxTime(Timeout.MaxTestTime)] // because we decided to store the head block at 0x00..., eh
    public void Rejects_an_uncle_with_an_unknown_parent_near_genesis()
    {
        Block falseUncle = Build.A.Block.WithParent(Build.A.Block.WithDifficulty(123).TestObject).TestObject;
        Block toValidate = Build.A.Block.WithParent(_parent).WithUncles(falseUncle).TestObject;
        UnclesValidator unclesValidator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(unclesValidator.Validate(toValidate.Header, toValidate.Uncles), Is.False);
            Assert.That(_headerValidator.ReceivedCalls(), Is.Empty);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Uncle_beside_genesis_returns_false()
    {
        BlockHeader uncle = Build.A.BlockHeader.WithNumber(0).WithDifficulty(123).TestObject;
        uncle.ParentHash = _greatGrandparent.ParentHash;
        _headerValidator.Validate(default!, default!, default, out _).ReturnsForAnyArgs(true);

        UnclesValidator unclesValidator = new(_blockTree, _headerValidator, _sealValidator, LimboLogs.Instance);
        bool isValid = unclesValidator.Validate(_grandparent.Header, [uncle], out string? error);

        Assert.That((isValid, error), Is.EqualTo((false, BlockErrorMessages.InvalidAncestor)));
    }
}
