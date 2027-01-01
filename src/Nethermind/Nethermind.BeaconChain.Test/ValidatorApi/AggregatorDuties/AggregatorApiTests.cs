// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Net;
using Autofac;
using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.BeaconChain.Test.P2P.Gossip;
using Nethermind.BeaconChain.Test.StateTransition;
using Nethermind.BeaconChain.Test.Types;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Snappier;
using static Nethermind.BeaconChain.Test.ValidatorApi.ValidatorApiChain;

namespace Nethermind.BeaconChain.Test.ValidatorApi.AggregatorDuties;

public class AggregatorApiTests
{
    [Test]
    public async Task Attestations_of_one_vote_are_served_as_one_aggregate_of_every_distinct_attester_until_their_slot_is_two_slots_old()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        int[] committee = CommitteeCache.Build(state, HeadEpoch).GetBeaconCommittee(HeadSlot, 0).ToArray();
        AttestationData data = await node.Attester.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
        AttestationData otherHead = await node.Attester.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
        otherHead.BeaconBlockRoot = BoundaryRoot;
        SingleAttestation[] votes = [Vote(committee[1], data), Vote(committee[0], data), Vote(committee[1], data), Vote(committee[0], otherHead)];
        Hash256 dataRoot = SszRoots.HashTreeRoot(data);

        IReadOnlyList<SubmissionFailure> failures = await node.Attester.SubmitAttestations(votes, CancellationToken.None);
        Attestation aggregate = await node.Aggregator.GetAggregateAttestation(HeadSlot, dataRoot, 0, CancellationToken.None);
        BeaconNodeApiError? otherHeadAggregate = await Refusal(() => node.Aggregator.GetAggregateAttestation(HeadSlot, SszRoots.HashTreeRoot(otherHead), 0, CancellationToken.None).AsTask());
        BeaconNodeApiError? otherCommittee = await Refusal(() => node.Aggregator.GetAggregateAttestation(HeadSlot, dataRoot, 1, CancellationToken.None).AsTask());
        BeaconNodeApiError?[] votedBlockNotValid = [await RefusalWhileVotedBlockIs(ExecutionStatus.Optimistic), await RefusalWhileVotedBlockIs(ExecutionStatus.Invalid), await RefusalWhileVotedBlockIs(null)];
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        node.Clock.Add(TimeSpan.FromSeconds(2 * node.Spec.SecondsPerSlot));
        BeaconNodeApiError? pruned = await Refusal(() => node.Aggregator.GetAggregateAttestation(HeadSlot, dataRoot, 0, CancellationToken.None).AsTask());

        Hash256 signingRoot = Domains.ComputeSigningRoot(dataRoot, state.GetDomain(DomainType.BeaconAttester, HeadEpoch));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(failures, Is.Empty, "a repeated vote, or another vote of an attester for the same target epoch, is the validator's own and is not refused");
        Assert.That(aggregate.AggregationBits, Is.EqualTo(new BitArray(committee.Length) { [0] = true, [1] = true }));
        Assert.That(aggregate.CommitteeBits, Is.EqualTo(new BitArray(Presets.MaxCommitteesPerSlot) { [0] = true }));
        Assert.That(aggregate.Data, Is.SameAs(data));
        Assert.That(aggregate.Signature, Is.EqualTo(GloasTestFixtures.AggregateSignature(signingRoot, [committee[1], committee[0]])));
        Assert.That((otherHeadAggregate, otherCommittee, pruned), Is.EqualTo(((BeaconNodeApiError?)BeaconNodeApiError.NotFound, (BeaconNodeApiError?)BeaconNodeApiError.NotFound, (BeaconNodeApiError?)BeaconNodeApiError.NotFound)),
            "an attester's second vote for an accepted target epoch is not taken, so its head has no aggregate");
        Assert.That(votedBlockNotValid, Is.EqualTo(new BeaconNodeApiError?[] { BeaconNodeApiError.NotReady, BeaconNodeApiError.NotFound, BeaconNodeApiError.NotFound }),
            "beacon-APIs: 503 while the block voted for is optimistic; no aggregate once its payload is invalid or fork choice pruned it");

        SingleAttestation Vote(int validator, AttestationData voted) => new() { CommitteeIndex = 0, AttesterIndex = (ulong)validator, Data = voted, Signature = Sign(state, validator, voted) };

        // A null status: fork choice no longer holds the block.
        Task<BeaconNodeApiError?> RefusalWhileVotedBlockIs(ExecutionStatus? status)
        {
            List<ForkChoiceSnapshotNode> nodes = [.. Nodes.Where(static block => block.Root != HeadRoot)];
            if (status is { } executionStatus) nodes.Add(Nodes.Single(static block => block.Root == HeadRoot) with { ExecutionStatus = executionStatus });
            node.Heads.Current = Head(state, HeadRoot, executionInSync: true) with { ForkChoice = new ForkChoiceSnapshot(Finalized, Finalized, Hash256.Zero, nodes) };
            return Refusal(() => node.Aggregator.GetAggregateAttestation(HeadSlot, dataRoot, 0, CancellationToken.None).AsTask());
        }
    }

    [Test]
    public async Task Committee_subscriptions_join_an_aggregators_subnet_shortly_before_its_slot_until_it_passed_and_advertise_only_the_long_lived_subnets()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        node.Store.EnsureSchemaVersion();
        ForkDigest digest = ForkDigest.Compute(node.Spec, HeadEpoch);
        node.Gossip.SubscribeDigest(digest);
        node.Discovery.CreateDiscv5Services(IPAddress.Loopback);
        ulong sequence = node.Metadata.Current.SeqNumber;
        // One committee a slot, so each slot's subnet is its position in the epoch.
        BeaconCommitteeSubscription soon = new(1, 0, 1, HeadSlot + 1, IsAggregator: true);
        BeaconCommitteeSubscription later = new(2, 0, 1, HeadSlot + 4, IsAggregator: true);
        BeaconCommitteeSubscription attestOnly = new(3, 0, 1, HeadSlot + 2, IsAggregator: false);

        BeaconNodeApiError? beyondNextEpoch = await Refusal(() => node.Aggregator.SubscribeToBeaconCommittees(
            [later, new BeaconCommitteeSubscription(4, 0, 1, BeaconStateAccessors.ComputeStartSlotAtEpoch(HeadEpoch + 2), IsAggregator: true)], CancellationToken.None).AsTask());
        BeaconNodeApiError? committeeOutOfRange = await Refusal(() => node.Aggregator.SubscribeToBeaconCommittees([new BeaconCommitteeSubscription(4, 1, 1, HeadSlot + 1, IsAggregator: true)], CancellationToken.None).AsTask());
        (ulong[] Topics, ulong[] Metadata, ulong[] Enr, ulong Sequence) refused = Advertised(node, digest);
        await node.Aggregator.SubscribeToBeaconCommittees([soon, later, attestOnly], CancellationToken.None);
        (ulong[], ulong[], ulong[], ulong) subscribed = Advertised(node, digest);
        // A digest subscribed later, here the next BPO one, joins the same subnets.
        ForkDigest laterDigest = GossipTopics.NextRotation(node.Spec, HeadEpoch)!.Value.Digest;
        node.Gossip.SubscribeDigest(laterDigest);
        ulong[] onLaterDigest = Advertised(node, laterDigest).Topics;
        node.Subnets.Update(HeadSlot + 2);
        (ulong[], ulong[], ulong[], ulong) afterFirstSlot = Advertised(node, digest);
        node.Subnets.Update(HeadSlot + 5);
        (ulong[], ulong[], ulong[], ulong) afterLastSlot = Advertised(node, digest);
        ulong[] onLaterDigestAfterLastSlot = Advertised(node, laterDigest).Topics;

        ulong[] soonSubnet = [(HeadSlot + 1) % Presets.SlotsPerEpoch];
        Attnets longLived = AttestationSubnets.ComputeSubscribedSubnets(node.Discovery.LocalCustody!.NodeId, HeadEpoch);
        ulong[] longLivedSubnets = [.. Enumerable.Range(0, (int)GossipTopics.AttestationSubnetCount).Select(static subnet => (ulong)subnet).Where(longLived.Contains)];
        ulong[] withLaterSubnet = [.. longLivedSubnets.Append((HeadSlot + 4) % Presets.SlotsPerEpoch).Distinct().Order()];
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((beyondNextEpoch, committeeOutOfRange), Is.EqualTo(((BeaconNodeApiError?)BeaconNodeApiError.InvalidRequest, (BeaconNodeApiError?)BeaconNodeApiError.InvalidRequest)));
        Assert.That(refused, Is.EqualTo((Array.Empty<ulong>(), Array.Empty<ulong>(), Array.Empty<ulong>(), sequence)), "a refused batch subscribes nothing");
        Assert.That(subscribed, Is.EqualTo((soonSubnet, Array.Empty<ulong>(), Array.Empty<ulong>(), sequence)), "only the aggregation within the lead is joined, and not advertised; an attester publishes by fanout");
        Assert.That((onLaterDigest, onLaterDigestAfterLastSlot), Is.EqualTo((soonSubnet, longLivedSubnets)));
        Assert.That(afterFirstSlot, Is.EqualTo((withLaterSubnet, longLivedSubnets, longLivedSubnets, sequence + 1)), "the slot tick joins and advertises the long-lived subnets too");
        Assert.That(afterLastSlot, Is.EqualTo((longLivedSubnets, longLivedSubnets, longLivedSubnets, sequence + 1)));
        Assert.That(node.Heads.CaptureState, Is.True, "checking a joined subnet's attestations needs the head state");
    }

    private static IEnumerable<TestCaseData> AggregateVerdicts()
    {
        yield return new TestCaseData(MessageValidity.Accepted, null).SetName("Aggregate the worker accepts is published");
        yield return new TestCaseData(MessageValidity.Rejected, "fails a beacon_aggregate_and_proof gossip rule").SetName("Aggregate the worker rejects is refused");
        yield return new TestCaseData(MessageValidity.Ignored, "cannot be checked now").SetName("Aggregate the worker ignores is refused");
        yield return new TestCaseData(MessageValidity.Throttled, "too busy").SetName("Aggregate the full vote queue throttles is refused");
    }

    [TestCaseSource(nameof(AggregateVerdicts))]
    public async Task Submitted_aggregates_get_the_gossip_verdict_and_only_an_accepted_one_is_published(MessageValidity workerVerdict, string? refusal)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        node.Heads.Current = Head(HeadState(HeadSlot), HeadRoot, executionInSync: true);
        node.Store.PutBlock(HeadRoot, TestChain.CreateBlock(HeadSlot, BoundaryRoot));
        AttestationData data = await node.Attester.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
        // The seen aggregate covers another member, so it does not cover the one checked on the worker.
        SignedAggregateAndProof checkedOnWorker = Aggregate(aggregator: 1, member: 0, data), twoCommittees = Aggregate(aggregator: 2, member: 0, data), alreadySeen = Aggregate(aggregator: 3, member: 1, data);
        twoCommittees.Message!.Aggregate!.CommitteeBits![1] = true;
        node.GossipSeen.MarkAggregateSeen(data, alreadySeen.Message!.Aggregate!.CommitteeBits!, alreadySeen.Message.Aggregate.AggregationBits!, 3);
        List<ulong> checkedAggregators = [];
        node.GossipConsumer.AggregateAndProofReceived += (aggregate, verdict) =>
        {
            checkedAggregators.Add(aggregate.Message!.AggregatorIndex);
            verdict.Complete(workerVerdict);
        };

        BeaconNodeApiError? beforeGossip = await Refusal(() => node.Aggregator.SubmitAggregateAndProofs([checkedOnWorker], CancellationToken.None).AsTask());
        node.Orchestrator.GossipStarted = true;
        IReadOnlyList<SubmissionFailure> failures = await node.Aggregator.SubmitAggregateAndProofs([checkedOnWorker, twoCommittees, alreadySeen], CancellationToken.None);

        string topic = GossipTopics.Topic(ForkDigest.Compute(node.Spec, HeadEpoch), GossipTopics.BeaconAggregateAndProof);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(beforeGossip, Is.EqualTo(BeaconNodeApiError.NotReady));
        Assert.That(checkedAggregators, Is.EqualTo(new[] { 1UL }), "the stateless rules refuse two committees before the worker, and a seen aggregate is not checked");
        Assert.That(failures.Select(static failure => failure.Index), Is.EqualTo(refusal is null ? new[] { 1 } : [0, 1]), "a seen aggregate is no failure");
        Assert.That(failures.Count > 1 ? failures[0].Message : null, refusal is null ? Is.Null : Does.Contain(refusal));
        Assert.That(node.Published, Is.EqualTo(refusal is null ? new[] { (topic, Snappy.CompressToArray(SignedAggregateAndProof.Encode(checkedOnWorker))) } : []));
    }

    [Test]
    public async Task Aggregate_accepted_after_the_call_stopped_waiting_is_still_published()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        node.Heads.Current = Head(HeadState(HeadSlot), HeadRoot, executionInSync: true);
        node.Store.PutBlock(HeadRoot, TestChain.CreateBlock(HeadSlot, BoundaryRoot));
        node.Orchestrator.GossipStarted = true;
        SignedAggregateAndProof aggregate = Aggregate(aggregator: 1, member: 0, await node.Attester.ProduceAttestationData(HeadSlot, 0, CancellationToken.None));
        GossipVerdict? pending = null;
        node.GossipConsumer.AggregateAndProofReceived += (_, verdict) => pending = verdict;
        using CancellationTokenSource stopWaiting = new();

        Task<IReadOnlyList<SubmissionFailure>> submission = node.Aggregator.SubmitAggregateAndProofs([aggregate], stopWaiting.Token).AsTask();
        await stopWaiting.CancelAsync();
        Assert.That(async () => await submission, Throws.InstanceOf<OperationCanceledException>());
        pending!.Complete(MessageValidity.Accepted);

        string topic = GossipTopics.Topic(ForkDigest.Compute(node.Spec, HeadEpoch), GossipTopics.BeaconAggregateAndProof);
        Assert.That(() => node.Published, Is.EqualTo(new[] { (topic, Snappy.CompressToArray(SignedAggregateAndProof.Encode(aggregate))) }).After(5000, 10));
    }

    [Test]
    public async Task Aggregate_accepted_but_not_published_is_published_when_submitted_again([Values] bool gloas)
    {
        using ValidatorNode node = new(gloas ? HeadEpoch : Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        node.Heads.Current = Head(HeadState(HeadSlot), HeadRoot, executionInSync: true);
        node.Store.PutForkedBlock(HeadRoot, gloas
            ? new ForkedSignedBeaconBlock.OfGloas(SignedBeaconBlockBuilders.CreateMinimalGloasBlock(HeadSlot, BoundaryRoot))
            : new ForkedSignedBeaconBlock.OfFulu(TestChain.CreateBlock(HeadSlot, BoundaryRoot)));
        node.Orchestrator.GossipStarted = true;
        AttestationData data = await node.Attester.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
        SignedAggregateAndProof aggregate = Aggregate(aggregator: 1, member: 0, data), otherOfTheAggregator = Aggregate(aggregator: 1, member: 1, data);
        int checkedOnWorker = 0;
        // As the worker does, an accepted aggregate marks its aggregator seen.
        node.GossipConsumer.AggregateAndProofReceived += (received, verdict) =>
            Accept(received.Message!.Aggregate!.CommitteeBits!, received.Message.Aggregate.AggregationBits!, received.Message.AggregatorIndex, verdict);
        node.GossipConsumer.GloasAggregateAndProofReceived += (received, verdict) =>
            Accept(received.Message!.Aggregate!.CommitteeBits!, received.Message.Aggregate.AggregationBits!, received.Message.AggregatorIndex, verdict);

        node.PublishFails = true;
        IReadOnlyList<SubmissionFailure> failed = await node.Aggregator.SubmitAggregateAndProofs([aggregate], CancellationToken.None);
        node.PublishFails = false;
        IReadOnlyList<SubmissionFailure> retried = await node.Aggregator.SubmitAggregateAndProofs([otherOfTheAggregator, aggregate], CancellationToken.None);
        IReadOnlyList<SubmissionFailure> again = await node.Aggregator.SubmitAggregateAndProofs([aggregate], CancellationToken.None);

        string topic = GossipTopics.Topic(ForkDigest.Compute(node.Spec, HeadEpoch), GossipTopics.BeaconAggregateAndProof);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(failed.Select(static failure => failure.Message), Is.EqualTo(new[] { "The aggregate was not published: no peers on the topic" }));
        Assert.That((retried, again), Is.EqualTo((Array.Empty<SubmissionFailure>(), Array.Empty<SubmissionFailure>())));
        Assert.That(checkedOnWorker, Is.EqualTo(1), "a resubmission is seen, so it is not checked again");
        Assert.That(node.Published, Is.EqualTo(new[] { (topic, Snappy.CompressToArray(gloas ? SignedAggregateAndProofGloas.Encode(SignedAggregateAndProofGloas.From(aggregate)) : SignedAggregateAndProof.Encode(aggregate))) }),
            "only the aggregate accepted is published, once, in the container of its slot's fork; another of its aggregator is seen");

        void Accept(BitArray committeeBits, BitArray aggregationBits, ulong aggregator, GossipVerdict verdict)
        {
            checkedOnWorker++;
            node.GossipSeen.MarkAggregateSeen(data, committeeBits, aggregationBits, aggregator);
            verdict.Complete(MessageValidity.Accepted);
        }
    }

    private static SignedAggregateAndProof Aggregate(ulong aggregator, int member, AttestationData data) => new()
    {
        Message = new AggregateAndProof
        {
            AggregatorIndex = aggregator,
            Aggregate = new Attestation
            {
                AggregationBits = new BitArray(2) { [member] = true },
                Data = data,
                CommitteeBits = new BitArray(Presets.MaxCommitteesPerSlot) { [0] = true },
            },
        },
    };

    /// <summary>The subnets joined on <paramref name="digest"/>, set in <c>MetaData.attnets</c> and in the ENR <c>attnets</c> entry, and the metadata sequence number.</summary>
    private static (ulong[] Topics, ulong[] Metadata, ulong[] Enr, ulong Sequence) Advertised(ValidatorNode node, ForkDigest digest)
    {
        IEnumerable<ulong> subnets = Enumerable.Range(0, (int)GossipTopics.AttestationSubnetCount).Select(static subnet => (ulong)subnet);
        Attnets? enr = node.Discovery.LocalNodeRecord.GetObj<Attnets>("attnets");
        return ([.. subnets.Where(subnet => node.Topics.TryGetValue(GossipTopics.Topic(digest, GossipTopics.BeaconAttestationTopicNames[subnet]), out GossipDigestWindowTests.RecordingTopic? topic) && topic.IsSubscribed)],
            [.. subnets.Where(subnet => node.Metadata.Current.Attnets![(int)subnet])],
            [.. subnets.Where(subnet => enr?.Contains(subnet) == true)],
            node.Metadata.Current.SeqNumber);
    }
}
