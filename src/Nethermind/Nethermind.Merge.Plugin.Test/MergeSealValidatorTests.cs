// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
using System;
using System.Collections.Generic;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.InvalidChainTracker;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

public class MergeSealValidatorTests
{
    private class Context
    {
        private readonly BlockHeader _blockHeader = Build.A.BlockHeader.TestObject;
        private readonly IPoSSwitcher _poSSwitcher = Substitute.For<IPoSSwitcher>();
        private readonly ISealValidator _baseValidator = Substitute.For<ISealValidator>();

        public Context WhenHeaderIsTerminalBlock()
        {
            _poSSwitcher.GetBlockConsensusInfo(_blockHeader).Returns((true, false));
            return this;
        }

        public Context OnValidateSeal()
        {
            MergeSealValidator validator = new(_poSSwitcher, _baseValidator);
            validator.ValidateSeal(_blockHeader, false);
            return this;
        }

        public void BaseValidateSealShouldBeForced() =>
            _baseValidator.Received().ValidateSeal(_blockHeader, true);
    }

    [Test]
    public void TestTerminalBlockBehaviour() =>
        new Context()
            .WhenHeaderIsTerminalBlock()
            .OnValidateSeal()
            .BaseValidateSealShouldBeForced();

    [TestCase(true)]
    [TestCase(false)]
    public void Parent_authorization_for_sync_credit_reaches_the_pre_merge_validator(bool authorized)
    {
        ISealValidator consensus = Substitute.For<ISealValidator>();
        BlockHeader parent = Build.A.BlockHeader.TestObject;
        BlockHeader child = Build.A.BlockHeader.WithParent(parent).TestObject;
        consensus.RequiresParentForSyncCredit.Returns(true);
        consensus.CanCreditChild(parent, child).Returns(authorized);
        ISealValidator decorated = new InvalidHeaderSealInterceptor(
            new MergeSealValidator(Substitute.For<IPoSSwitcher>(), consensus),
            Substitute.For<IInvalidChainTracker>(), LimboLogs.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decorated.RequiresParentForSyncCredit, Is.True);
            Assert.That(decorated.CanCreditChild(parent, child), Is.EqualTo(authorized));
        }
        consensus.Received(1).CanCreditChild(parent, child);
    }

    [Test]
    public void Post_merge_child_cannot_earn_pre_transition_credit()
    {
        BlockHeader parent = Build.A.BlockHeader.TestObject;
        BlockHeader child = Build.A.BlockHeader.WithParent(parent).TestObject;
        IPoSSwitcher switcher = Substitute.For<IPoSSwitcher>();
        switcher.IsPostMerge(child).Returns(true);
        ISealValidator consensus = Substitute.For<ISealValidator>();
        consensus.CanCreditChild(parent, child).Returns(true);

        Assert.That(new MergeSealValidator(switcher, consensus).CanCreditChild(parent, child), Is.False);
        consensus.DidNotReceive().CanCreditChild(parent, child);
    }

    [Test]
    public void Hint_and_release_are_forwarded_through_the_whole_decoration_chain()
    {
        // ISealValidator.HintValidationRange and ReleaseValidationRange have empty default implementations, so a
        // decorator that omits either swallows the call: the pre-merge validator never prepares the epoch it is asked
        // to validate, or keeps it after the caller is done.
        RangeTrackingSealValidator preMergeSealValidator = new();
        ISealValidator decorated = new InvalidHeaderSealInterceptor(
            new MergeSealValidator(Substitute.For<IPoSSwitcher>(), preMergeSealValidator),
            Substitute.For<IInvalidChainTracker>(),
            LimboLogs.Instance);

        Guid guid = Guid.NewGuid();
        decorated.HintValidationRange(guid, 100, 200);
        Assert.That(preMergeSealValidator.Ranges, Is.EquivalentTo(new[] { new KeyValuePair<Guid, (ulong, ulong)>(guid, (100, 200)) }));

        decorated.ReleaseValidationRange(guid);
        Assert.That(preMergeSealValidator.Ranges, Is.Empty);
    }

    private sealed class RangeTrackingSealValidator : ISealValidator
    {
        public Dictionary<Guid, (ulong Start, ulong End)> Ranges { get; } = [];

        public bool ValidateParams(BlockHeader parent, BlockHeader header, bool isUncle = false) => true;

        public bool ValidateSeal(BlockHeader header, bool force) => true;

        public void HintValidationRange(Guid guid, ulong start, ulong end) => Ranges[guid] = (start, end);

        public void ReleaseValidationRange(Guid guid) => Ranges.Remove(guid);
    }
}
