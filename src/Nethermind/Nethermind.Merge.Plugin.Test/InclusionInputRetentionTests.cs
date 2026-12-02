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

        retention.TryGet(Payload.BlockHash, out InclusionInputRetention.Inputs? retained);
        Assert.That(retained?.InclusionLists, Is.SameAs(laterLists));
    }

    [Test]
    public void Late_completion_does_not_release_the_inputs_of_a_later_submission()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long earlier = retention.BeginSubmission(Payload.BlockHash);
        long later = retention.BeginSubmission(Payload.BlockHash);

        retention.Retain(later, Payload, [], []);
        retention.Release(earlier, Payload.BlockHash);

        Assert.That(retention.TryGet(Payload.BlockHash, out _), Is.True);
    }

    [Test]
    public void Late_completion_does_not_retain_inputs_a_later_submission_released()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long earlier = retention.BeginSubmission(Payload.BlockHash);
        long later = retention.BeginSubmission(Payload.BlockHash);

        retention.Release(later, Payload.BlockHash);
        retention.Retain(earlier, Payload, [], []);

        Assert.That(retention.TryGet(Payload.BlockHash, out _), Is.False);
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

        retention.TryGet(Payload.BlockHash, out InclusionInputRetention.Inputs? retained);
        Assert.That(retained?.InclusionLists, laterRetains ? Is.SameAs(laterLists) : Is.Null);
    }

    [Test]
    public void Late_completion_does_not_retain_a_payload_whose_child_was_submitted()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long submission = retention.BeginSubmission(Payload.BlockHash);

        retention.Submitted(Child);
        retention.Retain(submission, Payload, [], []);

        Assert.That(retention.TryGet(Payload.BlockHash, out _), Is.False);
    }

    [Test]
    public void Child_submission_releases_the_inputs_of_its_parent()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());

        retention.Retain(retention.BeginSubmission(Payload.BlockHash), Payload, [], []);
        retention.Submitted(Child);

        Assert.That(retention.TryGet(Payload.BlockHash, out _), Is.False);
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
            Assert.That(retention.TryGet(ChildOnAnotherBranch.BlockHash, out _), Is.False);
            Assert.That(retention.TryGet(Child.BlockHash, out _), Is.True);
            Assert.That(retention.TryGet(Later.BlockHash, out _), Is.True);
        }
    }

    [Test]
    public void Verdict_replaces_the_retained_inputs_of_its_payload()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        retention.Retain(retention.BeginSubmission(Payload.BlockHash), Payload, [], []);

        retention.Decide(retention.BeginSubmission(Payload.BlockHash), Payload, false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retention.TryGet(Payload.BlockHash, out _), Is.False);
            Assert.That(retention.TryGetVerdict(Payload.BlockHash, out bool satisfied), Is.True);
            Assert.That(satisfied, Is.False);
        }
    }

    [Test]
    public void Late_verdict_does_not_replace_the_verdict_of_a_later_submission()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long earlier = retention.BeginSubmission(Payload.BlockHash);
        long later = retention.BeginSubmission(Payload.BlockHash);

        retention.Decide(later, Payload, true);
        retention.Decide(earlier, Payload, false);

        retention.TryGetVerdict(Payload.BlockHash, out bool satisfied);
        Assert.That(satisfied, Is.True);
    }

    [Test]
    public void Verdict_of_retained_inputs_is_kept_only_while_they_are_retained()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        retention.Retain(retention.BeginSubmission(Payload.BlockHash), Payload, [], []);
        retention.TryGet(Payload.BlockHash, out InclusionInputRetention.Inputs? replaced);
        retention.Retain(retention.BeginSubmission(Payload.BlockHash), Payload, [], []);
        retention.TryGet(Payload.BlockHash, out InclusionInputRetention.Inputs? retained);

        retention.Decide(replaced!, true);
        bool keptForReplacedInputs = retention.TryGetVerdict(Payload.BlockHash, out _);
        retention.Decide(retained!, true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(keptForReplacedInputs, Is.False);
            Assert.That(retention.TryGetVerdict(Payload.BlockHash, out bool satisfied), Is.True);
            Assert.That(satisfied, Is.True);
            Assert.That(retention.TryGet(Payload.BlockHash, out _), Is.False);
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
            Assert.That(retention.TryGetVerdict(Payload.BlockHash, out _), Is.False);
            Assert.That(retention.TryGetRecentVerdict(Payload.BlockHash, out _), Is.False);
            Assert.That(retention.TryGet(Payload.BlockHash, out _), Is.EqualTo(!childSubmitted));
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retention.TryGetVerdict(Payload.BlockHash, out bool satisfied), Is.True);
            Assert.That(satisfied, Is.False);
        }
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

        Assert.That(retention.TryGetVerdict(Payload.BlockHash, out _), Is.False);
    }

    [Test]
    public void Late_verdict_is_not_kept_for_a_payload_whose_child_was_submitted()
    {
        InclusionInputRetention retention = new(Substitute.For<IBlockFinder>());
        long submission = retention.BeginSubmission(Payload.BlockHash);

        retention.Submitted(Child);
        retention.Decide(submission, Payload, true);

        Assert.That(retention.TryGetVerdict(Payload.BlockHash, out _), Is.False);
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retention.TryGetVerdict(ChildOnAnotherBranch.BlockHash, out _), Is.False);
            Assert.That(retention.TryGetVerdict(Child.BlockHash, out _), Is.True);
            Assert.That(retention.TryGetVerdict(Later.BlockHash, out _), Is.True);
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

        Assert.That(retention.TryGet(Payload.BlockHash, out _), Is.False);
    }
}
