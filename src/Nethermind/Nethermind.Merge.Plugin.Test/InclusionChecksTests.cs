// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Serialization.Rlp;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

/// <summary>bogota.md § Inclusion checking: the check completes before newPayload answers, and missing local data
/// never yields a verdict.</summary>
public class InclusionChecksTests
{
    [TestCase(true)]
    [TestCase(false)]
    [TestCase(null)]
    public async Task Check_returns_the_evaluator_verdict(bool? expected)
    {
        IInclusionListComplianceEvaluator evaluator = Substitute.For<IInclusionListComplianceEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<Block>(), Arg.Any<Transaction[][]>(), Arg.Any<OmissionClaim[]>(), Arg.Any<CancellationToken>()).Returns(expected);
        InclusionChecks checks = new(evaluator, LimboLogs.Instance);

        Assert.That(await checks.CheckAsync(Payload(), Lists(), [], CancellationToken.None), Is.EqualTo(expected));
    }

    [Test]
    public async Task Empty_lists_without_claims_are_satisfied_without_evaluation()
    {
        IInclusionListComplianceEvaluator evaluator = Substitute.For<IInclusionListComplianceEvaluator>();
        InclusionChecks checks = new(evaluator, LimboLogs.Instance);

        Assert.That(await checks.CheckAsync(Payload(), [.. Enumerable.Repeat<byte[][]>([], Eip7805Constants.InclusionListCommitteeSize)], [], CancellationToken.None), Is.True);
        await evaluator.DidNotReceiveWithAnyArgs().EvaluateAsync(default!, default!, default!, default);
    }

    [Test]
    public async Task Failed_evaluation_is_undecided()
    {
        IInclusionListComplianceEvaluator evaluator = Substitute.For<IInclusionListComplianceEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<Block>(), Arg.Any<Transaction[][]>(), Arg.Any<OmissionClaim[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool?>(new InvalidOperationException()));
        InclusionChecks checks = new(evaluator, LimboLogs.Instance);

        Assert.That(await checks.CheckAsync(Payload(), Lists(), [], CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task Check_judges_the_payload_with_its_execution_requests()
    {
        Block? judged = null;
        IInclusionListComplianceEvaluator evaluator = Substitute.For<IInclusionListComplianceEvaluator>();
        evaluator.EvaluateAsync(Arg.Do<Block>(block => judged = block), Arg.Any<Transaction[][]>(), Arg.Any<OmissionClaim[]>(), Arg.Any<CancellationToken>()).Returns(true);
        InclusionChecks checks = new(evaluator, LimboLogs.Instance);
        ExecutionPayload payload = Payload();
        payload.ExecutionRequests = [new byte[20]];

        await checks.CheckAsync(payload, Lists(), [], CancellationToken.None);

        Assert.That(judged?.ExecutionRequests, Is.EqualTo(payload.ExecutionRequests));
    }

    private static ExecutionPayload Payload() => ExecutionPayload.Create(Build.A.Block.WithNumber(1).TestObject);

    private static byte[][][] Lists() =>
        [[TxDecoder.Instance.Encode(Build.A.Transaction.SignedAndResolved().TestObject, RlpBehaviors.SkipTypedWrapping)],
            .. Enumerable.Repeat<byte[][]>([], Eip7805Constants.InclusionListCommitteeSize - 1)];
}
