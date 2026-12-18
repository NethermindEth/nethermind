// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class SequencerSettlementTests
{
    private const ulong RollupId = 1;
    private static readonly RollupTiming Timing = new(12_000, 2_000, 100, 1_000);
    private static readonly ValueHash256 VerificationKey = Keccak.Compute("key").ValueHash256;
    private static readonly Address ProofSystem = new("0x0000000000000000000000000000000000000001");
    private static readonly BundleTarget Target = new(11, (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3_600);
    private static readonly BlockHeader Last = Build.A.BlockHeader.WithNumber(5).TestObject;

    [Test]
    public async Task Settle_PassesTheFollowingTransactionsToTheBundle_AndReportsTheSettlement()
    {
        Fixture fixture = new(new PostResult(PostOutcome.Settled, 11));
        byte[][] following = [[0x01], [0x02]];

        await fixture.Settle(following);

        using (Assert.EnterMultipleScope())
        {
            await fixture.Poster.Received(1).Submit(Arg.Any<SignedPostBatch>(), Target, Arg.Any<CancellationToken>(), following);
            Assert.That(fixture.Observer.Events, Is.EqualTo(new[] { "settled 5 in 11" }));
        }
    }

    [TestCase(PostOutcome.Failed, PostFailure.Landed)]
    [TestCase(PostOutcome.Missed, PostFailure.Missed)]
    [TestCase(PostOutcome.SlotSkipped, PostFailure.SlotSkipped)]
    public async Task Settle_BatchDoesNotSettle_TellsTheObserverWhyBeforeTheLedgerFailsIt(PostOutcome outcome, PostFailure failure)
    {
        Fixture fixture = new(new PostResult(outcome, 11));

        await fixture.Settle();

        Assert.That(fixture.Observer.Events, Is.EqualTo(new[] { $"not settled 5: {failure}, still pending True" }),
            "the reason must be known before the next slot can take the failure from the ledger");
    }

    [Test]
    public async Task Settle_SubmissionRefused_IsReportedAsRefused()
    {
        Fixture fixture = new(new PostResult(PostOutcome.Settled, 11));
        fixture.Poster.Submit(Arg.Any<SignedPostBatch>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<byte[]>?>())
            .Returns(Task.FromException<ulong>(new PostException("L1 refused the postBatch transaction")));

        await fixture.Settle();

        Assert.That(fixture.Observer.Events, Is.EqualTo(new[] { $"not settled 5: {PostFailure.Refused}, still pending True" }));
    }

    [Test]
    public async Task BeginSlot_FailedBatch_TellsTheObserverItIsPostedAgain()
    {
        Fixture fixture = new(new PostResult(PostOutcome.Missed, 11));
        await fixture.Settle();
        for (int i = 0; i < 500 && fixture.Ledger.Outstanding(0) is not null; i++) await Task.Delay(10);
        IBlockTree chain = Build.A.BlockTree().OfChainLength(1).TestObject;

        bool mayPost = fixture.Settlement.BeginSlot(new FollowerHeads(Substitute.For<IEezL2Engine>(), chain, chain.Genesis!), 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mayPost, Is.False, "the slot that recovers from a failed batch posts nothing");
            Assert.That(fixture.Observer.Events[^1], Is.EqualTo("failed 5"));
        }
    }

    private sealed class Fixture
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Fixture(PostResult result)
        {
            Observer = new RecordingObserver(Ledger, _done);
            Poster.Sign(Arg.Any<byte[]>(), Arg.Any<ShardBlobNetworkWrapper?>(), Arg.Any<CancellationToken>()).Returns(new SignedPostBatch([0x03], Keccak.Compute("batch"), 0, default, default));
            Poster.Submit(Arg.Any<SignedPostBatch>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<byte[]>?>()).Returns(11UL);
            Poster.Observe(Arg.Any<Hash256>(), Arg.Any<ulong>(), Arg.Any<BundleTarget>(), Arg.Any<ValueHash256>(), Arg.Any<CancellationToken>()).Returns(result);
            IAttester attester = Substitute.For<IAttester>();
            attester.ProofSystem.Returns(ProofSystem);
            attester.Signer.Returns(TestItem.PrivateKeyA.Address);
            attester.Prove(Arg.Any<ProveRequest>(), Arg.Any<CancellationToken>()).Returns(static call =>
                new EezAttestationSigner(TestItem.PrivateKeyA).Sign(call.ArgAt<ProveRequest>(0).PublicInputsHash(VerificationKey)));
            Quorum = new AttestationQuorum([attester], new ProveRetry(Timing, Timestamper.Default), TimeSpan.Zero, LimboLogs.Instance);
            Settlement = new SequencerSettlement(Ledger, Quorum, Poster, Substitute.For<IWitnessRecorder>(), LimboLogs.Instance, Observer);
        }

        public OptimisticLedger Ledger { get; } = new();
        public IPostBatchPoster Poster { get; } = Substitute.For<IPostBatchPoster>();
        public RecordingObserver Observer { get; }
        public AttestationQuorum Quorum { get; }
        public SequencerSettlement Settlement { get; }

        public async Task Settle(IReadOnlyList<byte[]>? following = null)
        {
            await Settlement.Settle(Request(), new QuorumRegistration(1, [VerificationKey]), Last, Target, CancellationToken.None, following);
            await _done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private static ProveRequest Request()
        {
            PostBatch batch = RollupXAnchorBatch.Build(RollupId, Keccak.Compute("anchor").ValueHash256, Last.Hash!.ValueHash256, 1, [ProofSystem]);
            L1PostingContext posting = new() { TargetTimestamp = Target.Timestamp, ParentNumber = 10, ParentHash = ByteString.CopyFrom(Keccak.Compute("parent").Bytes) };
            return new ProveRequest(RollupId, 1, Last.Number, batch, new Begin(), [], RollupXPublicInputs.Instance,
                new BlobSettlement(new ShardBlobNetworkWrapper([new byte[1]], [], [], ProofVersion.V1), [Keccak.Compute("blob")], posting));
        }
    }

    private sealed class RecordingObserver(OptimisticLedger ledger, TaskCompletionSource done) : IPostedBatchObserver
    {
        public List<string> Events { get; } = [];

        public void Settled(ulong syncHeight, ulong l1Block)
        {
            Events.Add($"settled {syncHeight} in {l1Block}");
            done.TrySetResult();
        }

        public void NotSettled(ulong syncHeight, PostFailure failure)
        {
            Events.Add($"not settled {syncHeight}: {failure}, still pending {ledger.Outstanding(0) is not null}");
            done.TrySetResult();
        }

        public void Failed(ulong syncHeight) => Events.Add($"failed {syncHeight}");
    }
}
