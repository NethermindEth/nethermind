// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Find;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

[Parallelizable(ParallelScope.All)]
public class InclusionInputRetentionTests
{
    private static readonly ExecutionPayloadV4 Payload = new() { BlockHash = TestItem.KeccakA, ParentHash = TestItem.KeccakB, BlockNumber = 1 };

    private static readonly ExecutionPayloadV4 Child = new() { BlockHash = TestItem.KeccakC, ParentHash = Payload.BlockHash, BlockNumber = 2 };

    private static readonly ExecutionPayloadV4 ChildOnAnotherBranch = new() { BlockHash = TestItem.KeccakD, ParentHash = Payload.BlockHash, BlockNumber = 2 };

    private static readonly ExecutionPayloadV4 Later = new() { BlockHash = TestItem.KeccakE, ParentHash = TestItem.KeccakF, BlockNumber = 3 };

    [Test]
    public void Late_completion_does_not_replace_the_inputs_of_a_later_submission()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long earlier = retention.BeginSubmission(Payload.BlockHash);
        long later = retention.BeginSubmission(Payload.BlockHash);
        byte[][][] laterLists = [[]];

        retention.Retain(later, Payload, laterLists, []);
        retention.Retain(earlier, Payload, [], []);

        Assert.That(retention.Lookup(Payload.BlockHash).Retained?.InclusionLists, Is.SameAs(laterLists));
    }

    [Test]
    public void Late_completion_does_not_release_the_inputs_of_a_later_submission()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long earlier = retention.BeginSubmission(Payload.BlockHash);
        long later = retention.BeginSubmission(Payload.BlockHash);

        retention.Retain(later, Payload, [], []);
        retention.Release(earlier, Payload.BlockHash);

        Assert.That(retention.Lookup(Payload.BlockHash).Retained, Is.Not.Null);
    }

    [Test]
    public void Late_completion_does_not_retain_inputs_a_later_submission_released()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long earlier = retention.BeginSubmission(Payload.BlockHash);
        long later = retention.BeginSubmission(Payload.BlockHash);

        retention.Release(later, Payload.BlockHash);
        retention.Retain(earlier, Payload, [], []);

        Assert.That(retention.Lookup(Payload.BlockHash).Retained, Is.Null);
    }

    [TestCase(true, TestName = "Late_completion_does_not_replace_inputs_retained_before_many_other_payloads")]
    [TestCase(false, TestName = "Late_completion_does_not_restore_inputs_released_before_many_other_payloads")]
    public void Late_completion_is_superseded_while_it_is_in_flight(bool laterRetains)
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long earlier = retention.BeginSubmission(Payload.BlockHash);
        long later = retention.BeginSubmission(Payload.BlockHash);
        byte[][][] laterLists = [[]];

        if (laterRetains) retention.Retain(later, Payload, laterLists, []);
        else retention.Release(later, Payload.BlockHash);
        retention.EndSubmission(Payload.BlockHash);
        for (ulong i = 0; i < 4096; i++)
        {
            Hash256 other = Keccak.Compute(i.ToBigEndianByteArray());
            retention.Release(retention.BeginSubmission(other), other);
            retention.EndSubmission(other);
        }
        retention.Retain(earlier, Payload, [], []);

        Assert.That(retention.Lookup(Payload.BlockHash).Retained?.InclusionLists, laterRetains ? Is.SameAs(laterLists) : Is.Null);
    }

    [Test]
    public void Late_completion_does_not_retain_a_payload_whose_child_was_submitted()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long submission = retention.BeginSubmission(Payload.BlockHash);

        retention.Submitted(Child);
        retention.Retain(submission, Payload, [], []);

        Assert.That(retention.Lookup(Payload.BlockHash).Retained, Is.Null);
    }

    [Test]
    public void Child_submission_releases_the_inputs_of_its_parent()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());

        retention.Retain(retention.BeginSubmission(Payload.BlockHash), Payload, [], []);
        retention.Submitted(Child);

        Assert.That(retention.Lookup(Payload.BlockHash).Retained, Is.Null);
    }

    [Test]
    public void Finality_releases_inputs_up_to_the_finalized_block_except_its_own()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        foreach (ExecutionPayloadV4 payload in (ExecutionPayloadV4[])[Child, ChildOnAnotherBranch, Later])
        {
            retention.Submitted(payload);
            retention.Retain(retention.BeginSubmission(payload.BlockHash), payload, [], []);
        }

        retention.ReleaseFinalized(Child.BlockHash);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retention.Lookup(ChildOnAnotherBranch.BlockHash).Retained, Is.Null);
            Assert.That(retention.Lookup(Child.BlockHash).Retained, Is.Not.Null);
            Assert.That(retention.Lookup(Later.BlockHash).Retained, Is.Not.Null);
        }
    }

    [Test]
    public void Verdict_replaces_the_retained_inputs_of_its_payload([Values] bool decidedByResubmission)
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        retention.Retain(retention.BeginSubmission(Payload.BlockHash), Payload, [], []);
        InclusionInputRetention.Inputs retained = retention.Lookup(Payload.BlockHash).Retained!;

        if (decidedByResubmission) retention.Decide(retention.BeginSubmission(Payload.BlockHash), Payload, false);
        else retention.Decide(retained, false);
        retention.Decide(retained, true);

        Assert.That(retention.Lookup(Payload.BlockHash).Verdict, Is.False);
    }

    [Test]
    public void Late_verdict_does_not_replace_the_verdict_of_a_later_submission()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long earlier = retention.BeginSubmission(Payload.BlockHash);
        long later = retention.BeginSubmission(Payload.BlockHash);

        retention.Decide(later, Payload, true);
        retention.Decide(earlier, Payload, false);

        Assert.That(retention.Lookup(Payload.BlockHash).Verdict, Is.True);
    }

    [Test]
    public void Verdict_of_retained_inputs_is_kept_only_while_they_are_retained()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        retention.Retain(retention.BeginSubmission(Payload.BlockHash), Payload, [], []);
        InclusionInputRetention.Inputs? replaced = retention.Lookup(Payload.BlockHash).Retained;
        retention.Retain(retention.BeginSubmission(Payload.BlockHash), Payload, [], []);
        InclusionInputRetention.Inputs? retained = retention.Lookup(Payload.BlockHash).Retained;

        retention.Decide(replaced!, true);
        bool? verdictOfReplacedInputs = retention.Lookup(Payload.BlockHash).Verdict;
        retention.Decide(retained!, true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verdictOfReplacedInputs, Is.Null);
            Assert.That(retention.Lookup(Payload.BlockHash).Verdict, Is.True);
        }
    }

    [TestCase(false, TestName = "Retained_inputs_retire_the_earlier_verdict_of_their_payload")]
    [TestCase(true, TestName = "Retained_inputs_retire_the_earlier_verdict_of_their_payload_past_its_child")]
    public void Retained_inputs_retire_the_earlier_verdict_of_their_payload(bool childSubmitted)
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        retention.Decide(retention.BeginSubmission(Payload.BlockHash), Payload, true);
        if (childSubmitted) retention.Submitted(Child);

        retention.Retain(retention.BeginSubmission(Payload.BlockHash), Payload, [], []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retention.Lookup(Payload.BlockHash).Verdict, Is.Null);
            Assert.That(retention.Lookup(Payload.BlockHash).Retained is not null, Is.EqualTo(!childSubmitted));
        }
    }

    [Test]
    public void Late_retention_does_not_retire_the_verdict_of_a_later_submission()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long earlier = retention.BeginSubmission(Payload.BlockHash);
        long later = retention.BeginSubmission(Payload.BlockHash);

        retention.Decide(later, Payload, false);
        retention.Retain(earlier, Payload, [], []);

        Assert.That(retention.Lookup(Payload.BlockHash).Verdict, Is.False);
    }

    [Test]
    public void Lookup_returns_the_verdict_that_replaced_retained_inputs()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        retention.Retain(retention.BeginSubmission(Payload.BlockHash), Payload, [], []);
        (bool? undecided, InclusionInputRetention.Inputs? retained) = retention.Lookup(Payload.BlockHash);

        retention.Decide(retained!, false);
        (bool? decided, InclusionInputRetention.Inputs? released) = retention.Lookup(Payload.BlockHash);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(undecided, Is.Null);
            Assert.That(retained, Is.Not.Null);
            Assert.That(decided, Is.False);
            Assert.That(released, Is.Null);
        }
    }

    [Test]
    public void Child_submission_retires_the_verdict_of_its_parent()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());

        retention.Decide(retention.BeginSubmission(Payload.BlockHash), Payload, true);
        retention.Submitted(Child);
        DecideManyOtherPayloads(retention);

        Assert.That(retention.Lookup(Payload.BlockHash).Verdict, Is.Null);
    }

    [Test]
    public void Late_verdict_is_not_kept_for_a_payload_whose_child_was_submitted()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long submission = retention.BeginSubmission(Payload.BlockHash);

        retention.Submitted(Child);
        retention.Decide(submission, Payload, true);
        DecideManyOtherPayloads(retention);

        Assert.That(retention.Lookup(Payload.BlockHash).Verdict, Is.Null);
    }

    [Test]
    public void Finality_retires_verdicts_up_to_the_finalized_block_except_its_own()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        foreach (ExecutionPayloadV4 payload in (ExecutionPayloadV4[])[Child, ChildOnAnotherBranch, Later])
        {
            retention.Submitted(payload);
            retention.Decide(retention.BeginSubmission(payload.BlockHash), payload, true);
        }

        retention.ReleaseFinalized(Child.BlockHash);
        DecideManyOtherPayloads(retention);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retention.Lookup(ChildOnAnotherBranch.BlockHash).Verdict, Is.Null);
            Assert.That(retention.Lookup(Child.BlockHash).Verdict, Is.True);
            Assert.That(retention.Lookup(Later.BlockHash).Verdict, Is.True);
        }
    }

    [Test]
    public void Finality_releases_inputs_below_a_finalized_block_that_was_never_submitted()
    {
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.FindHeader(Child.BlockHash).Returns(Build.A.BlockHeader.WithNumber(Child.BlockNumber).TestObject);
        InclusionInputRetention retention = new(blockFinder);
        retention.Retain(retention.BeginSubmission(Payload.BlockHash), Payload, [], []);

        retention.ReleaseFinalized(Child.BlockHash);

        Assert.That(retention.Lookup(Payload.BlockHash).Retained, Is.Null);
    }

    /// <summary>Pushes every earlier verdict out of the bounded recent-verdict cache, so that a lookup answers only
    /// from the verdicts kept for branch tips.</summary>
    private static void DecideManyOtherPayloads(InclusionInputRetention retention)
    {
        for (ulong i = 0; i < 4096; i++)
        {
            ExecutionPayloadV4 other = new() { BlockHash = Keccak.Compute(i.ToBigEndianByteArray()), ParentHash = TestItem.KeccakG, BlockNumber = 4 };
            retention.Decide(retention.BeginSubmission(other.BlockHash), other, true);
        }
    }
}
