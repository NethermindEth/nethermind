// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Test.Builders;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

[Parallelizable(ParallelScope.All)]
public class InclusionInputRetentionTests
{
    private static readonly ExecutionPayloadV4 Payload = new() { BlockHash = TestItem.KeccakA, ParentHash = TestItem.KeccakB, BlockNumber = 1 };

    [Test]
    public void Late_completion_does_not_replace_the_inputs_of_a_later_submission()
    {
        InclusionInputRetention retention = new();
        long earlier = retention.BeginSubmission();
        long later = retention.BeginSubmission();
        byte[][][] laterLists = [[]];

        retention.Retain(later, Payload, laterLists, []);
        retention.Retain(earlier, Payload, [], []);

        retention.TryGet(Payload.BlockHash, out InclusionInputRetention.Inputs? retained);
        Assert.That(retained?.InclusionLists, Is.SameAs(laterLists));
    }

    [Test]
    public void Late_completion_does_not_release_the_inputs_of_a_later_submission()
    {
        InclusionInputRetention retention = new();
        long earlier = retention.BeginSubmission();
        long later = retention.BeginSubmission();

        retention.Retain(later, Payload, [], []);
        retention.Release(earlier, Payload.BlockHash);

        Assert.That(retention.TryGet(Payload.BlockHash, out _), Is.True);
    }

    [Test]
    public void Late_completion_does_not_retain_inputs_a_later_submission_released()
    {
        InclusionInputRetention retention = new();
        long earlier = retention.BeginSubmission();
        long later = retention.BeginSubmission();

        retention.Release(later, Payload.BlockHash);
        retention.Retain(earlier, Payload, [], []);

        Assert.That(retention.TryGet(Payload.BlockHash, out _), Is.False);
    }
}
