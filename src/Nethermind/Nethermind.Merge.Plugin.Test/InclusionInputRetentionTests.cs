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
