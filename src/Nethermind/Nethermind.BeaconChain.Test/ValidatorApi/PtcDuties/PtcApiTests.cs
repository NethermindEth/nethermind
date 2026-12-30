// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.BeaconChain.Test.Types;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.PtcDuties;
using Nethermind.Libp2p.Protocols.Pubsub;
using Snappier;
using static Nethermind.BeaconChain.Test.ValidatorApi.ValidatorApiChain;

namespace Nethermind.BeaconChain.Test.ValidatorApi.PtcDuties;

public class PtcApiTests
{
    private const long PayloadDueMs = 6000;
    private const long VoteTimeMs = 9000;

    [Test]
    public async Task Each_validator_has_one_duty_in_the_slot_of_its_beacon_committee([Values(0UL, 1UL)] ulong epochsAfterHead, [Values] bool headInForkEpoch)
    {
        ulong epoch = HeadEpoch + epochsAfterHead;
        using ValidatorNode node = new(headInForkEpoch ? HeadEpoch : HeadEpoch - 1, HeadSlot, VoteTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = GloasHead(state, full: false, static head => head);
        ulong[] asked = [.. Enumerable.Range(0, ValidatorCount / 2).Select(static index => (ulong)index), ValidatorCount];

        DutiesResult<PtcDuty> duties = await node.Ptc.GetPtcDuties(epoch, asked, CancellationToken.None);

        CommitteeCache committees = CommitteeCache.Build(state, epoch);
        List<PtcDuty> expected = [];
        for (ulong slot = epoch * Presets.SlotsPerEpoch; slot < (epoch + 1) * Presets.SlotsPerEpoch; slot++)
        {
            foreach (int member in committees.GetBeaconCommittee(slot, 0))
            {
                if (member < ValidatorCount / 2) expected.Add(new PtcDuty(state.Validators![member].Pubkey, (ulong)member, slot));
            }
        }

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(duties.Duties, Is.EquivalentTo(expected), "every slot has fewer committee members than the PTC has seats");
        Assert.That(duties.DependentRoot, Is.EqualTo(headInForkEpoch && epochsAfterHead == 0 ? ParentRoot : DependentRoot(epoch)), "the upgrade decides the committees of the fork epoch");
        Assert.That(duties.ExecutionOptimistic, Is.False);
    }

    /// <param name="arrivedAtMs">When the envelope arrived, into the slot, or <c>null</c> when none did.</param>
    [TestCase(PayloadDueMs - 1, true, false, false, true, true, TestName = "Payload in time, without blobs")]
    [TestCase(PayloadDueMs, true, false, false, false, true, TestName = "Payload at its deadline is late")]
    [TestCase(PayloadDueMs - 1, false, false, false, false, true, TestName = "An envelope not verified makes no payload present")]
    [TestCase(null, false, false, false, false, true, TestName = "No payload")]
    [TestCase(PayloadDueMs - 1, true, true, false, true, false, TestName = "Payload in time, its blob data missing")]
    [TestCase(PayloadDueMs - 1, true, true, true, true, true, TestName = "Payload in time and imported with its blob data")]
    public async Task Vote_tells_whether_the_payload_came_in_time_and_its_blob_data_is_available(long? arrivedAtMs, bool verified, bool blobs, bool imported, bool payloadPresent, bool blobDataAvailable)
    {
        using ValidatorNode node = new(HeadEpoch, HeadSlot, arrivedAtMs ?? 0);
        node.Heads.Current = GloasHead(HeadState(HeadSlot), full: false, head => head with { PayloadHeld = imported });
        SignedBeaconBlockGloas block = SignedBeaconBlockBuilders.CreateMinimalGloasBlock(HeadSlot, BoundaryRoot);
        if (blobs) block.Message!.Body!.SignedExecutionPayloadBid!.Message!.BlobKzgCommitments = DataColumnSidecarGloasTestFixture.Commitments();
        node.Store.PutForkedBlock(HeadRoot, new ForkedSignedBeaconBlock.OfGloas(block));
        SignedExecutionPayloadEnvelope envelope = new() { Message = new ExecutionPayloadEnvelope { BeaconBlockRoot = HeadRoot } };
        if (arrivedAtMs is not null) node.PayloadArrivals.RecordReceived(envelope);
        node.Clock.Add(TimeSpan.FromMilliseconds(VoteTimeMs - (arrivedAtMs ?? 0)));
        if (verified) node.PayloadArrivals.RecordVerified(envelope);

        PayloadAttestationData? data = await node.Ptc.ProducePayloadAttestationData(HeadSlot, CancellationToken.None);
        node.Clock.Add(TimeSpan.FromSeconds(node.Spec.SecondsPerSlot));
        PayloadAttestationData? withoutBlock = await node.Ptc.ProducePayloadAttestationData(HeadSlot + 1, CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((data!.BeaconBlockRoot, data.Slot), Is.EqualTo((HeadRoot, HeadSlot)), "the head, although fork choice holds another block of its slot");
        Assert.That((data.PayloadPresent, data.BlobDataAvailable), Is.EqualTo((payloadPresent, blobDataAvailable)));
        Assert.That(withoutBlock, Is.Null, "nobody votes on a slot without a block");
    }

    [TestCase(MessageValidity.Accepted, null)]
    [TestCase(MessageValidity.Rejected, "fails a payload_attestation_message gossip rule")]
    [TestCase(MessageValidity.Ignored, "cannot be checked now")]
    [TestCase(MessageValidity.Throttled, "too busy")]
    public async Task Submitted_votes_get_the_gossip_verdict_and_only_an_accepted_one_is_published(MessageValidity workerVerdict, string? refusal)
    {
        using ValidatorNode node = NodeHoldingTheHead();
        PayloadAttestationMessage checkedOnWorker = Vote(1, HeadSlot), staleSlot = Vote(2, HeadSlot - 1);
        List<ulong> checkedValidators = [];
        node.GossipConsumer.PayloadAttestationMessageReceived += (vote, verdict) =>
        {
            checkedValidators.Add(vote.ValidatorIndex);
            verdict.Complete(workerVerdict);
        };

        BeaconNodeApiError? beforeGossip = await Refusal(() => node.Ptc.SubmitPayloadAttestations([checkedOnWorker], CancellationToken.None).AsTask());
        node.Orchestrator.GossipStarted = true;
        IReadOnlyList<SubmissionFailure> failures = await node.Ptc.SubmitPayloadAttestations([checkedOnWorker, staleSlot], CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(beforeGossip, Is.EqualTo(BeaconNodeApiError.NotReady));
        Assert.That(checkedValidators, Is.EqualTo(new[] { 1UL }));
        Assert.That(failures.Select(static failure => failure.Index), Is.EqualTo(refusal is null ? new[] { 1 } : [0, 1]));
        Assert.That(failures[0].Message, Does.Contain(refusal ?? "cannot be checked now"));
        Assert.That(node.Published, Is.EqualTo(refusal is null ? new[] { Publication(node, checkedOnWorker) } : []));
    }

    [Test]
    public async Task Vote_accepted_but_not_published_is_published_once_when_submitted_again()
    {
        using ValidatorNode node = NodeHoldingTheHead();
        node.Orchestrator.GossipStarted = true;
        PayloadAttestationMessage vote = Vote(1, HeadSlot), otherOfTheValidator = Vote(1, HeadSlot);
        otherOfTheValidator.Data!.PayloadPresent = false;
        int checkedOnWorker = 0;
        // As the worker does, an accepted vote marks its validator seen for the slot.
        node.GossipConsumer.PayloadAttestationMessageReceived += (received, verdict) =>
        {
            checkedOnWorker++;
            node.GossipSeen.MarkPayloadAttestationVerified(received);
            verdict.Complete(MessageValidity.Accepted);
        };

        node.PublishFails = true;
        IReadOnlyList<SubmissionFailure> failed = await node.Ptc.SubmitPayloadAttestations([vote], CancellationToken.None);
        node.PublishFails = false;
        IReadOnlyList<SubmissionFailure> retried = await node.Ptc.SubmitPayloadAttestations([otherOfTheValidator, vote], CancellationToken.None);
        IReadOnlyList<SubmissionFailure> again = await node.Ptc.SubmitPayloadAttestations([vote], CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(failed.Select(static failure => failure.Message), Is.EqualTo(new[] { "The payload attestation was not published: no peers on the topic" }));
        Assert.That((retried, again), Is.EqualTo((Array.Empty<SubmissionFailure>(), Array.Empty<SubmissionFailure>())));
        Assert.That(checkedOnWorker, Is.EqualTo(1), "a resubmission is seen, so it is not checked again");
        Assert.That(node.Published, Is.EqualTo(new[] { Publication(node, vote) }), "a second vote of the validator is never published unchecked");
    }

    private static ValidatorNode NodeHoldingTheHead()
    {
        ValidatorNode node = new(HeadEpoch, HeadSlot, VoteTimeMs);
        node.Heads.Current = GloasHead(HeadState(HeadSlot), full: false, static head => head);
        node.Store.PutForkedBlock(HeadRoot, new ForkedSignedBeaconBlock.OfGloas(SignedBeaconBlockBuilders.CreateMinimalGloasBlock(HeadSlot, BoundaryRoot)));
        return node;
    }

    private static PayloadAttestationMessage Vote(ulong validator, ulong slot) =>
        new() { ValidatorIndex = validator, Data = new PayloadAttestationData { BeaconBlockRoot = HeadRoot, Slot = slot, PayloadPresent = true, BlobDataAvailable = true } };

    private static (string Topic, byte[] Message) Publication(ValidatorNode node, PayloadAttestationMessage vote) =>
        (GossipTopics.Topic(ForkDigest.Compute(node.Spec, HeadEpoch), GossipTopics.PayloadAttestationMessage), Snappy.CompressToArray(PayloadAttestationMessage.Encode(vote)));
}
