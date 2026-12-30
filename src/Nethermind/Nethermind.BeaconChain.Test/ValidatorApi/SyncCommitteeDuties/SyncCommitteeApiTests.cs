// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.SyncCommittee;
using System.Collections;
using System.Net;
using Autofac;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Test.P2P.Gossip;
using Nethermind.BeaconChain.Test.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Snappier;
using static Nethermind.BeaconChain.Test.ValidatorApi.ValidatorApiChain;

namespace Nethermind.BeaconChain.Test.ValidatorApi.SyncCommitteeDuties;

public class SyncCommitteeApiTests
{
    [Test]
    public async Task Sync_duties_list_every_position_a_validator_holds_in_the_committee_of_the_period([Values] bool nextPeriod, [Values] bool gloasHead)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true, gloasHead);
        ulong period = SyncPeriod + (nextPeriod ? 1UL : 0UL);

        DutiesResult<SyncDuty> result = await node.SyncCommittee.GetSyncDuties(period * Presets.EpochsPerSyncCommitteePeriod, [0, 3, 63], CancellationToken.None);

        // HeadState fills the current committee with validators 0, 1, 2 in turn and the next with 3, 4.
        ulong member = nextPeriod ? 3UL : 0UL;
        IEnumerable<ulong> positions = Enumerable.Range(0, Presets.SyncCommitteeSize).Where(position => position % (nextPeriod ? 2 : 3) == 0).Select(static position => (ulong)position);
        Assert.That(result.Duties.Select(static duty => duty.ValidatorIndex), Is.EqualTo(new[] { member }));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.Duties[0].PublicKey, Is.EqualTo(state.Validators![(int)member].Pubkey));
        Assert.That(result.Duties[0].ValidatorSyncCommitteeIndices, Is.EqualTo(positions));
        Assert.That(result.DependentRoot, Is.Null);
    }

    [Test]
    public async Task Sync_duties_preserve_requested_order_and_duplicates_after_a_head_change([Values] bool nextPeriod)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        ulong member = nextPeriod ? 3UL : 0UL;
        int distinctMembers = nextPeriod ? 2 : 3;
        ulong[] requested = [ulong.MaxValue, 63, member + 1, member, member];
        ulong epoch = (SyncPeriod + (nextPeriod ? 1UL : 0UL)) * Presets.EpochsPerSyncCommitteePeriod;
        for (int head = 0; head < 2; head++)
        {
            BeaconStateFulu state = HeadState(HeadSlot + (ulong)head);
            SyncCommittee committee = nextPeriod ? state.NextSyncCommittee! : state.CurrentSyncCommittee!;
            if (head == 1) Array.Reverse(committee.Pubkeys!);
            node.Heads.Current = Head(state, head == 0 ? HeadRoot : SiblingRoot, executionInSync: true);

            DutiesResult<SyncDuty> result = await node.SyncCommittee.GetSyncDuties(epoch, requested, CancellationToken.None);

            Assert.That(result.Duties.Select(static duty => duty.ValidatorIndex), Is.EqualTo(new[] { member + 1, member, member }));
            using IDisposable scope = Assert.EnterMultipleScope();
            foreach (SyncDuty duty in result.Duties)
            {
                IEnumerable<ulong> positions = Enumerable.Range(0, Presets.SyncCommitteeSize)
                    .Where(position => (ulong)((head == 0 ? position : Presets.SyncCommitteeSize - 1 - position) % distinctMembers) + member == duty.ValidatorIndex)
                    .Select(static position => (ulong)position);
                Assert.That(duty.PublicKey, Is.EqualTo(state.Validators![(int)duty.ValidatorIndex].Pubkey));
                Assert.That(duty.ValidatorSyncCommitteeIndices, Is.EqualTo(positions));
            }
        }
    }

    [Test]
    [Explicit("Reports production sync-duty allocations; run by method name with --output Detailed --show-stdout All")]
    public void Measure_sync_duty_request_allocations([Values(1, 2, Presets.SyncCommitteeSize)] int requestedCount)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        Validator[] validators = GloasTestFixtures.CreateFuluState(Presets.SyncCommitteeSize).Validators!;
        GloasTestFixtures.InstallValidatorKeys(validators, validators.Length);
        state.Validators = validators;
        state.CurrentSyncCommittee = new SyncCommittee
        {
            Pubkeys = [.. validators.Select(static validator => validator.Pubkey)],
            AggregatePubkey = GloasTestFixtures.Pubkey(0x60),
        };
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        ulong[] requested = [.. Enumerable.Range(0, requestedCount).Select(static index => (ulong)index)];
        ulong epoch = SyncPeriod * Presets.EpochsPerSyncCommitteePeriod;
        for (int i = 0; i < 50; i++) node.SyncCommittee.GetSyncDuties(epoch, requested, CancellationToken.None).GetAwaiter().GetResult();

        const int iterations = 200;
        for (int replicate = 0; replicate < 5; replicate++)
        {
            int dutyCount = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
                dutyCount += node.SyncCommittee.GetSyncDuties(epoch, requested, CancellationToken.None).GetAwaiter().GetResult().Duties.Count;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(dutyCount, Is.EqualTo(iterations * requestedCount));
            TestContext.Progress.WriteLine($"requested={requestedCount} replicate={replicate} bytes/request={allocated / iterations}");
        }
    }

    public enum SyncFlaw { None, FutureSlot, StaleSlot, ValidatorIndex, NotInCommittee, Signature }

    [TestCase(SyncFlaw.None, null)]
    [TestCase(SyncFlaw.FutureSlot, "is in the future")]
    [TestCase(SyncFlaw.StaleSlot, "has passed")]
    [TestCase(SyncFlaw.ValidatorIndex, "is out of range")]
    [TestCase(SyncFlaw.NotInCommittee, "is not in the sync committee")]
    [TestCase(SyncFlaw.Signature, "signature is invalid")]
    public async Task Submitted_sync_committee_message_is_published_on_every_subnet_of_its_validator_and_counted_at_each_position_unless_a_gossip_check_refuses_it(SyncFlaw flaw, string? refusal)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = SyncCommitteeHeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        JoinSyncSubnets(node, 0);
        SyncCommitteeMessage everySubnet = SyncMessage(state, 0, HeadSlot, HeadRoot);
        SyncCommitteeMessage submitted = SyncMessage(state, 2, HeadSlot, HeadRoot);
        switch (flaw)
        {
            case SyncFlaw.FutureSlot: submitted.Slot += 2; break;
            case SyncFlaw.StaleSlot: submitted.Slot -= 2; break;
            case SyncFlaw.ValidatorIndex: submitted.ValidatorIndex = 1000; break;
            case SyncFlaw.NotInCommittee: submitted.ValidatorIndex = 40; break;
        }
        submitted.Signature = SyncMessageSignature(state, flaw == SyncFlaw.Signature ? 3 : (int)submitted.ValidatorIndex, submitted.Slot, HeadRoot);

        // Seen on gossip first, which a local submission does not count against it.
        MessageValidity gossiped = await Deliver(node, GossipTopics.SyncCommitteeTopicNames[0], SyncCommitteeMessage.Encode(everySubnet));
        BeaconNodeApiError? oversized = await Refusal(() => node.SyncCommittee.SubmitSyncCommitteeMessages([.. Enumerable.Repeat(submitted, Presets.SyncCommitteeSize + 1)], CancellationToken.None).AsTask());
        await Assert.ThrowsAsync<OperationCanceledException>(() => node.SyncCommittee.SubmitSyncCommitteeMessages([submitted], new CancellationToken(canceled: true)).AsTask());
        IReadOnlyList<SubmissionFailure> failures = await node.SyncCommittee.SubmitSyncCommitteeMessages([everySubnet, submitted], CancellationToken.None);
        SyncCommitteeContribution first = await node.SyncCommittee.ProduceSyncCommitteeContribution(HeadSlot, 0, HeadRoot, CancellationToken.None);
        SyncCommitteeContribution second = await node.SyncCommittee.ProduceSyncCommitteeContribution(HeadSlot, 1, HeadRoot, CancellationToken.None);
        BeaconNodeApiError?[] votedBlockNotValid = [await RefusalWhileVotedBlockIs(ExecutionStatus.Invalid), await RefusalWhileVotedBlockIs(null)];

        ForkDigest digest = ForkDigest.Compute(node.Spec, HeadEpoch);
        bool accepted = refusal is null;
        (string, byte[])[] published =
        [
            .. GossipTopics.SyncCommitteeTopicNames.Select(name => (GossipTopics.Topic(digest, name), Snappy.CompressToArray(SyncCommitteeMessage.Encode(everySubnet)))),
            .. accepted ? new[] { (GossipTopics.Topic(digest, GossipTopics.SyncCommitteeTopicNames[0]), Snappy.CompressToArray(SyncCommitteeMessage.Encode(submitted))) } : [],
        ];
        // Validator 0 holds positions 0, 32, 64 and 96 of subcommittee 0, validator 2 positions 2, 34, 66 and 98, and validator 0 the even ones of subcommittee 1.
        int[] firstPositions = accepted ? [0, 2, 32, 34, 64, 66, 96, 98] : [0, 32, 64, 96];
        int[] secondPositions = [.. Enumerable.Range(0, SyncCommitteeContribution.SubcommitteeSize / 2).Select(static half => 2 * half)];
        Hash256 signingRoot = SyncCommitteeSigningRoot(state, HeadSlot, HeadRoot);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(gossiped, Is.EqualTo(MessageValidity.Accepted));
        Assert.That(oversized, Is.EqualTo(BeaconNodeApiError.InvalidRequest), "a batch larger than the committee is refused unchecked");
        Assert.That(failures.Select(static failure => failure.Index), Is.EqualTo(accepted ? Array.Empty<int>() : [1]));
        if (!accepted) Assert.That(failures[0].Message, Does.Contain(refusal));
        Assert.That(node.Published, Is.EqualTo(published));
        Assert.That(first.AggregationBits, Is.EqualTo(Bits(firstPositions)));
        Assert.That(first.Signature, Is.EqualTo(GloasTestFixtures.AggregateSignature(signingRoot, [.. firstPositions.Select(static position => position % 32)])));
        Assert.That((second.Slot, second.BeaconBlockRoot, second.SubcommitteeIndex, second.AggregationBits), Is.EqualTo((HeadSlot, HeadRoot, 1UL, Bits(secondPositions))));
        Assert.That(second.Signature, Is.EqualTo(GloasTestFixtures.AggregateSignature(signingRoot, [.. secondPositions.Select(static _ => 0)])), "one signature for each position held");
        Assert.That(votedBlockNotValid, Is.EqualTo(new BeaconNodeApiError?[] { BeaconNodeApiError.NotFound, BeaconNodeApiError.NotFound }),
            "no contribution once the block's payload is invalid or fork choice pruned it");

        // A null status: fork choice no longer holds the block.
        Task<BeaconNodeApiError?> RefusalWhileVotedBlockIs(ExecutionStatus? status)
        {
            List<ForkChoiceSnapshotNode> nodes = [.. Nodes.Where(static block => block.Root != HeadRoot)];
            if (status is { } executionStatus) nodes.Add(Nodes.Single(static block => block.Root == HeadRoot) with { ExecutionStatus = executionStatus });
            node.Heads.Current = Head(state, HeadRoot, executionInSync: true) with { ForkChoice = new ForkChoiceSnapshot(Finalized, Finalized, Hash256.Zero, nodes) };
            return Refusal(() => node.SyncCommittee.ProduceSyncCommitteeContribution(HeadSlot, 0, HeadRoot, CancellationToken.None).AsTask());
        }
    }

    /// <param name="gloasHead">Whether the head is a Gloas block, or still a Fulu one as in the first slots of the fork.</param>
    [Test]
    public async Task Gloas_messages_and_contributions_are_checked_under_the_Gloas_fork_version_and_published_on_its_digest([Values] bool gloasHead)
    {
        using ValidatorNode node = new(HeadEpoch, HeadSlot, AttestationTimeMs);
        node.Heads.Current = Head(SyncCommitteeHeadState(HeadSlot), HeadRoot, executionInSync: true, gloasHead);
        JoinSyncSubnets(node, 0);
        BeaconStateFulu signing = SyncCommitteeHeadState(HeadSlot);
        signing.Fork = new Fork { PreviousVersion = signing.Fork!.CurrentVersion, CurrentVersion = node.Spec.GloasForkVersion, Epoch = HeadEpoch };
        BeaconStateFulu signingUnderFulu = SyncCommitteeHeadState(HeadSlot);
        SyncCommitteeMessage message = SyncMessage(signing, 2, HeadSlot, HeadRoot);
        int aggregator = Enumerable.Range(0, 32).First(validator => BeaconStateAccessors.IsSyncCommitteeAggregator(SelectionProof(signing, validator, HeadSlot, 0)));
        SignedContributionAndProof contribution = Signed(signing, aggregator, Contribution(signing, 0, 2));

        MessageValidity gossiped = await Deliver(node, GossipTopics.SyncCommitteeTopicNames[0], SyncCommitteeMessage.Encode(SyncMessage(signing, 3, HeadSlot, HeadRoot)));
        IReadOnlyList<SubmissionFailure> failures = await node.SyncCommittee.SubmitSyncCommitteeMessages([message, SyncMessage(signingUnderFulu, 4, HeadSlot, HeadRoot)], CancellationToken.None);
        SyncCommitteeContribution produced = await node.SyncCommittee.ProduceSyncCommitteeContribution(HeadSlot, 0, HeadRoot, CancellationToken.None);
        IReadOnlyList<SubmissionFailure> contributionFailures = await node.SyncCommittee.SubmitContributionAndProofs([contribution], CancellationToken.None);

        ForkDigest digest = ForkDigest.Compute(node.Spec, HeadEpoch);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(gossiped, Is.EqualTo(MessageValidity.Accepted));
        Assert.That(failures, Is.EqualTo(new[] { new SubmissionFailure(1, "The signature is invalid.") }));
        Assert.That(produced.AggregationBits, Is.EqualTo(Bits([2, 3, 34, 35, 66, 67, 98, 99])));
        Assert.That(contributionFailures, Is.Empty);
        Assert.That(node.Published, Is.EqualTo(new[]
        {
            (GossipTopics.Topic(digest, GossipTopics.SyncCommitteeTopicNames[0]), Snappy.CompressToArray(SyncCommitteeMessage.Encode(message))),
            (GossipTopics.Topic(digest, GossipTopics.SyncCommitteeContributionAndProof), Snappy.CompressToArray(SignedContributionAndProof.Encode(contribution))),
        }));
    }

    [Test]
    public async Task A_message_for_the_last_slot_of_a_period_is_checked_against_the_next_committee_even_from_a_head_a_slot_behind([Values] bool headLags)
    {
        ulong lastSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch((SyncPeriod + 1) * Presets.EpochsPerSyncCommitteePeriod) - 1;
        using ValidatorNode node = new(Presets.FarFutureEpoch, lastSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(headLags ? lastSlot - 1 : lastSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);

        // HeadState puts validators 0, 1 and 2 in the current committee and 3 and 4 in the next, each in every subcommittee.
        IReadOnlyList<SubmissionFailure> failures = await node.SyncCommittee.SubmitSyncCommitteeMessages([SyncMessage(state, 3, lastSlot, HeadRoot), SyncMessage(state, 0, lastSlot, HeadRoot)], CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(failures.Select(static failure => failure.Index), Is.EqualTo(new[] { 1 }));
        Assert.That(failures[0].Message, Does.Contain("is not in the sync committee"));
        Assert.That(node.Published, Has.Count.EqualTo(SyncCommitteeContribution.SubnetCount));
    }

    public enum SyncGossipFlaw { None, AlreadySeen, FutureSlot, ValidatorIndex, NotInCommittee, WrongSubnet, Signature, UnjoinedSubnet }

    // altair/p2p-interface.md sync_committee_{subnet_id}: each case breaks one rule, and gets that rule's verdict.
    [TestCase(SyncGossipFlaw.None, MessageValidity.Accepted)]
    [TestCase(SyncGossipFlaw.AlreadySeen, MessageValidity.Ignored)]
    [TestCase(SyncGossipFlaw.FutureSlot, MessageValidity.Ignored)]
    [TestCase(SyncGossipFlaw.ValidatorIndex, MessageValidity.Rejected)]
    [TestCase(SyncGossipFlaw.NotInCommittee, MessageValidity.Rejected)]
    [TestCase(SyncGossipFlaw.WrongSubnet, MessageValidity.Rejected)]
    [TestCase(SyncGossipFlaw.Signature, MessageValidity.Rejected)]
    [TestCase(SyncGossipFlaw.UnjoinedSubnet, MessageValidity.Ignored)]
    public async Task Gossip_sync_committee_message_on_a_joined_subnet_gets_the_verdict_of_the_rule_it_breaks_and_only_an_accepted_one_is_pooled(SyncGossipFlaw flaw, MessageValidity expected)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = SyncCommitteeHeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        JoinSyncSubnets(node, 0, 1, 2);
        // Validator 2 is in subcommittee 0 only, validator 0 in every one.
        SyncCommitteeMessage message = SyncMessage(state, 2, HeadSlot, HeadRoot);
        ulong subnet = 0;
        switch (flaw)
        {
            case SyncGossipFlaw.AlreadySeen: await Deliver(node, GossipTopics.SyncCommitteeTopicNames[0], SyncCommitteeMessage.Encode(SyncMessage(state, 2, HeadSlot, BoundaryRoot))); break;
            case SyncGossipFlaw.FutureSlot: message.Slot += 2; break;
            case SyncGossipFlaw.ValidatorIndex: message.ValidatorIndex = 1000; break;
            case SyncGossipFlaw.NotInCommittee: message.ValidatorIndex = 40; break;
            case SyncGossipFlaw.WrongSubnet: subnet = 1; break;
            case SyncGossipFlaw.UnjoinedSubnet: message.ValidatorIndex = 0; subnet = 3; break;
        }
        message.Signature = SyncMessageSignature(state, flaw == SyncGossipFlaw.Signature ? 3 : (int)message.ValidatorIndex, message.Slot, HeadRoot);

        MessageValidity validity = await Deliver(node, GossipTopics.SyncCommitteeTopicNames[subnet], SyncCommitteeMessage.Encode(message));

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(expected));
        Assert.That(node.SyncPool.GetContribution(HeadSlot, HeadRoot, 0)?.AggregationBits, expected == MessageValidity.Accepted ? Is.EqualTo(Bits([2, 34, 66, 98])) : Is.Null);
    }

    public enum ContributionFlaw
    {
        None, AggregatorSeen, CoveredBits, FutureSlot, SubcommitteeIndex, NoParticipants, NotAggregator, AggregatorIndex, NotInSubcommittee,
        SelectionProof, AggregatorSignature, AggregateSignature, UnjoinedTopic,
    }

    // altair/p2p-interface.md sync_committee_contribution_and_proof: each case breaks one rule, and gets that rule's verdict.
    [TestCase(ContributionFlaw.None, MessageValidity.Accepted)]
    [TestCase(ContributionFlaw.AggregatorSeen, MessageValidity.Ignored)]
    [TestCase(ContributionFlaw.CoveredBits, MessageValidity.Ignored)]
    [TestCase(ContributionFlaw.FutureSlot, MessageValidity.Ignored)]
    [TestCase(ContributionFlaw.SubcommitteeIndex, MessageValidity.Rejected)]
    [TestCase(ContributionFlaw.NoParticipants, MessageValidity.Rejected)]
    [TestCase(ContributionFlaw.NotAggregator, MessageValidity.Rejected)]
    [TestCase(ContributionFlaw.AggregatorIndex, MessageValidity.Rejected)]
    [TestCase(ContributionFlaw.NotInSubcommittee, MessageValidity.Rejected)]
    [TestCase(ContributionFlaw.SelectionProof, MessageValidity.Rejected)]
    [TestCase(ContributionFlaw.AggregatorSignature, MessageValidity.Rejected)]
    [TestCase(ContributionFlaw.AggregateSignature, MessageValidity.Rejected)]
    [TestCase(ContributionFlaw.UnjoinedTopic, MessageValidity.Ignored)]
    public async Task Gossip_contribution_gets_the_verdict_of_the_rule_it_breaks_and_only_an_accepted_one_is_kept_as_the_best(ContributionFlaw flaw, MessageValidity expected)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = SyncCommitteeHeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        if (flaw != ContributionFlaw.UnjoinedTopic) JoinSyncSubnets(node, 0);
        (int[] aggregators, int nonMemberAggregator, int nonAggregator) = SubcommitteeZeroSelection.Value;
        SyncCommitteeContribution contribution = Contribution(state, 0, 2);
        int aggregator = flaw switch { ContributionFlaw.NotAggregator => nonAggregator, ContributionFlaw.NotInSubcommittee => nonMemberAggregator, _ => aggregators[0] };
        switch (flaw)
        {
            case ContributionFlaw.AggregatorSeen: await DeliverContribution(Signed(state, aggregator, Contribution(state, 0, 3))); break;
            case ContributionFlaw.CoveredBits: await DeliverContribution(Signed(state, aggregators[1], Contribution(state, 0, 2, 3))); break;
            case ContributionFlaw.FutureSlot: contribution.Slot += 2; break;
            case ContributionFlaw.SubcommitteeIndex: contribution.SubcommitteeIndex = SyncCommitteeContribution.SubnetCount; break;
            case ContributionFlaw.NoParticipants: contribution.AggregationBits = new BitArray(SyncCommitteeContribution.SubcommitteeSize); break;
            case ContributionFlaw.AggregateSignature: contribution.Signature = GloasTestFixtures.AggregateSignature(SyncCommitteeSigningRoot(state, HeadSlot, HeadRoot), [2, 2, 2]); break;
        }
        SignedContributionAndProof signed = Signed(state, aggregator, contribution);
        switch (flaw)
        {
            case ContributionFlaw.AggregatorIndex: signed = Sign(state, new ContributionAndProof { AggregatorIndex = 1000, Contribution = contribution, SelectionProof = signed.Message!.SelectionProof }, aggregator); break;
            case ContributionFlaw.SelectionProof:
                signed = Sign(state, new ContributionAndProof
                {
                    AggregatorIndex = (ulong)aggregator,
                    Contribution = contribution,
                    SelectionProof = SelectionProof(state, aggregators[1], HeadSlot, 0),
                }, aggregator); break;
            case ContributionFlaw.AggregatorSignature: signed = Sign(state, signed.Message!, aggregators[1]); break;
        }

        MessageValidity validity = await DeliverContribution(signed);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(expected));
        if (flaw is not (ContributionFlaw.AggregatorSeen or ContributionFlaw.CoveredBits))
            Assert.That(Encoded(node.SyncPool.GetBestContribution(HeadSlot, HeadRoot, 0)), Is.EqualTo(expected == MessageValidity.Accepted ? Encoded(contribution) : null));

        Task<MessageValidity> DeliverContribution(SignedContributionAndProof delivered) => Deliver(node, GossipTopics.SyncCommitteeContributionAndProof, SignedContributionAndProof.Encode(delivered));
    }

    [Test]
    public async Task Submitted_contributions_are_published_unless_gossip_already_has_them_and_the_best_of_each_vote_is_kept_for_two_slots()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = SyncCommitteeHeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        JoinSyncSubnets(node, 0);
        int[] aggregators = SubcommitteeZeroSelection.Value.Aggregators;
        SignedContributionAndProof accepted = Signed(state, aggregators[0], Contribution(state, 0, 2));
        SignedContributionAndProof sameAggregator = Signed(state, aggregators[0], Contribution(state, 0, 3));
        int nonAggregator = SubcommitteeZeroSelection.Value.NonAggregator;
        SignedContributionAndProof notSelected = Signed(state, nonAggregator, Contribution(state, 0, 3));

        BeaconNodeApiError? oversized = await Refusal(() => node.SyncCommittee.SubmitContributionAndProofs([.. Enumerable.Repeat(accepted, Presets.SyncCommitteeSize + 1)], CancellationToken.None).AsTask());
        await Assert.ThrowsAsync<OperationCanceledException>(() => node.SyncCommittee.SubmitContributionAndProofs([accepted], new CancellationToken(canceled: true)).AsTask());
        IReadOnlyList<SubmissionFailure> failures = await node.SyncCommittee.SubmitContributionAndProofs([accepted, sameAggregator, notSelected], CancellationToken.None);
        SyncCommitteeContribution? bestOfOne = node.SyncPool.GetBestContribution(HeadSlot, HeadRoot, 0);
        SyncCommitteeContribution better = Contribution(state, 0, 2, 3);
        MessageValidity betterOnGossip = await Deliver(node, GossipTopics.SyncCommitteeContributionAndProof, SignedContributionAndProof.Encode(Signed(state, aggregators[1], better)));
        SyncCommitteeContribution? bestOfTwo = node.SyncPool.GetBestContribution(HeadSlot, HeadRoot, 0);
        node.Clock.Add(TimeSpan.FromSeconds(2 * node.Spec.SecondsPerSlot));
        SyncCommitteeContribution? pruned = node.SyncPool.GetBestContribution(HeadSlot, HeadRoot, 0);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(oversized, Is.EqualTo(BeaconNodeApiError.InvalidRequest), "a batch larger than the committee is refused unchecked");
        Assert.That(failures.Select(static failure => (failure.Index, failure.Message)), Is.EqualTo(new[] { (2, $"The selection proof does not select validator {nonAggregator} as an aggregator.") }),
            "a contribution the network has is no failure");
        Assert.That(node.Published, Is.EqualTo(new[]
        {
            (GossipTopics.Topic(ForkDigest.Compute(node.Spec, HeadEpoch), GossipTopics.SyncCommitteeContributionAndProof), Snappy.CompressToArray(SignedContributionAndProof.Encode(accepted))),
        }));
        Assert.That((Encoded(bestOfOne), betterOnGossip, Encoded(bestOfTwo), pruned), Is.EqualTo((Encoded(accepted.Message!.Contribution), MessageValidity.Accepted, Encoded(better), (SyncCommitteeContribution?)null)));
    }

    [Test]
    public async Task Contribution_accepted_but_not_published_is_published_when_submitted_again_within_its_slot([Values] bool slotPassed)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = SyncCommitteeHeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        int aggregator = SubcommitteeZeroSelection.Value.Aggregators[0];
        SignedContributionAndProof contribution = Signed(state, aggregator, Contribution(state, 0, 2)), otherOfTheAggregator = Signed(state, aggregator, Contribution(state, 0, 3));

        node.PublishFails = true;
        IReadOnlyList<SubmissionFailure> failed = await node.SyncCommittee.SubmitContributionAndProofs([contribution], CancellationToken.None);
        IReadOnlyList<SubmissionFailure> failedAgain = await node.SyncCommittee.SubmitContributionAndProofs([contribution], CancellationToken.None);
        node.PublishFails = false;
        if (slotPassed) node.Clock.Add(TimeSpan.FromSeconds(node.Spec.SecondsPerSlot));
        IReadOnlyList<SubmissionFailure>? overlapping = null;
        node.BeforeNextPublish = () => overlapping = node.SyncCommittee.SubmitContributionAndProofs([contribution], CancellationToken.None).Result;
        IReadOnlyList<SubmissionFailure> retried = await node.SyncCommittee.SubmitContributionAndProofs([otherOfTheAggregator, contribution], CancellationToken.None);
        IReadOnlyList<SubmissionFailure> again = await node.SyncCommittee.SubmitContributionAndProofs([contribution], CancellationToken.None);

        string topic = GossipTopics.Topic(ForkDigest.Compute(node.Spec, HeadEpoch), GossipTopics.SyncCommitteeContributionAndProof);
        SubmissionFailure notPublished = new(0, "The contribution was not published: no peers on the topic");
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((failed, failedAgain), Is.EqualTo((new[] { notPublished }, new[] { notPublished })));
        Assert.That(overlapping, Is.EqualTo(slotPassed ? null : Array.Empty<SubmissionFailure>()), "a retry overlapping the publication of another is no failure");
        Assert.That((retried, again), Is.EqualTo((slotPassed ? [new(1, $"Slot {HeadSlot} has passed.")] : Array.Empty<SubmissionFailure>(), Array.Empty<SubmissionFailure>())));
        Assert.That(node.Published, Is.EqualTo(slotPassed ? [] : new[] { (topic, Snappy.CompressToArray(SignedContributionAndProof.Encode(contribution))) }),
            "only the contribution accepted is published, once and within its slot, even by overlapping retries; another of its aggregator is seen");
    }

    [Test]
    public async Task Sync_committee_subscriptions_join_and_advertise_their_subnets_and_the_contribution_topic_until_their_end()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        node.Store.EnsureSchemaVersion();
        ForkDigest digest = ForkDigest.Compute(node.Spec, HeadEpoch);
        node.Gossip.SubscribeDigest(digest);
        node.Discovery.CreateDiscv5Services(IPAddress.Loopback);
        ulong sequence = node.Metadata.Current.SeqNumber;
        ulong periodEnd = (SyncPeriod + 1) * Presets.EpochsPerSyncCommitteePeriod;
        // Positions 0 and 130 are in subcommittees 0 and 1, position 300 in subcommittee 2.
        SyncCommitteeSubscription soon = new(1, [0, 130], HeadEpoch + 1);
        SyncCommitteeSubscription wholePeriod = new(2, [300], periodEnd);

        BeaconNodeApiError? afterNextPeriod = await Refusal(() => node.SyncCommittee.SubscribeToSyncCommittees(
            [soon, new SyncCommitteeSubscription(3, [1], periodEnd + Presets.EpochsPerSyncCommitteePeriod + 1)], CancellationToken.None).AsTask());
        BeaconNodeApiError? pastCommittee = await Refusal(() => node.SyncCommittee.SubscribeToSyncCommittees([new SyncCommitteeSubscription(3, [Presets.SyncCommitteeSize], periodEnd)], CancellationToken.None).AsTask());
        ((ulong[], ulong[], ulong[], ulong) Subnets, bool Contribution) refused = SyncAdvertised();
        await node.SyncCommittee.SubscribeToSyncCommittees([soon, wholePeriod], CancellationToken.None);
        ((ulong[], ulong[], ulong[], ulong), bool) subscribed = SyncAdvertised();
        node.SyncSubnets.Update(HeadEpoch + 1);
        ((ulong[], ulong[], ulong[], ulong), bool) afterSoon = SyncAdvertised();
        node.SyncSubnets.Update(periodEnd);
        ((ulong[], ulong[], ulong[], ulong), bool) afterPeriod = SyncAdvertised();

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((afterNextPeriod, pastCommittee), Is.EqualTo(((BeaconNodeApiError?)BeaconNodeApiError.InvalidRequest, (BeaconNodeApiError?)BeaconNodeApiError.InvalidRequest)));
        Assert.That(refused, Is.EqualTo(((Array.Empty<ulong>(), Array.Empty<ulong>(), Array.Empty<ulong>(), sequence), false)), "a refused batch subscribes nothing");
        Assert.That(subscribed, Is.EqualTo(((new ulong[] { 0, 1, 2 }, new ulong[] { 0, 1, 2 }, new ulong[] { 0, 1, 2 }, sequence + 1), true)));
        Assert.That(afterSoon, Is.EqualTo(((new ulong[] { 2 }, new ulong[] { 2 }, new ulong[] { 2 }, sequence + 2), true)));
        Assert.That(afterPeriod, Is.EqualTo(((Array.Empty<ulong>(), Array.Empty<ulong>(), Array.Empty<ulong>(), sequence + 3), false)), "an empty bitfield leaves the ENR entry out");
        Assert.That(node.Heads.CaptureState, Is.True, "checking a joined subnet's messages needs the head state");

        ((ulong[], ulong[], ulong[], ulong), bool) SyncAdvertised() =>
            (Advertised(node, digest, GossipTopics.SyncCommitteeTopicNames, node.Metadata.Current.Syncnets!, "syncnets"), IsJoined(node, digest, GossipTopics.SyncCommitteeContributionAndProof));
    }

    [Test]
    public async Task A_validator_prepared_to_propose_joins_only_the_contribution_topic_until_its_preparation_ends()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        node.Store.EnsureSchemaVersion();
        ForkDigest digest = ForkDigest.Compute(node.Spec, HeadEpoch);
        node.Gossip.SubscribeDigest(digest);
        node.Discovery.CreateDiscv5Services(IPAddress.Loopback);
        ulong sequence = node.Metadata.Current.SeqNumber;

        node.SyncSubnets.Update(HeadEpoch);
        ((ulong[], ulong[], ulong[], ulong), bool) unprepared = SyncAdvertised();
        await node.Proposer.PrepareBeaconProposers([new ProposerPreparation(0, Address.Zero)], CancellationToken.None);
        node.SyncSubnets.Update(HeadEpoch);
        ((ulong[], ulong[], ulong[], ulong), bool) prepared = SyncAdvertised();
        node.Clock.Add(TimeSpan.FromSeconds((ProposerPreparations.RetainedEpochs + 1) * node.Spec.SlotsPerEpoch * node.Spec.SecondsPerSlot));
        node.SyncSubnets.Update(HeadEpoch + ProposerPreparations.RetainedEpochs + 1);
        ((ulong[], ulong[], ulong[], ulong), bool) expired = SyncAdvertised();

        ((ulong[], ulong[], ulong[], ulong), bool) None(bool contribution) => ((Array.Empty<ulong>(), Array.Empty<ulong>(), Array.Empty<ulong>(), sequence), contribution);
        Assert.That((unprepared, prepared, expired), Is.EqualTo((None(false), None(true), None(false))),
            "a proposer's sync aggregate is built from the contributions, and no subnet is joined or advertised for it");

        ((ulong[], ulong[], ulong[], ulong), bool) SyncAdvertised() =>
            (Advertised(node, digest, GossipTopics.SyncCommitteeTopicNames, node.Metadata.Current.Syncnets!, "syncnets"), IsJoined(node, digest, GossipTopics.SyncCommitteeContributionAndProof));
    }

    [Test]
    public void A_sync_committee_subnet_change_that_throws_is_completed_by_the_next_call([Values] bool stillWanted)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        node.Store.EnsureSchemaVersion();
        ForkDigest digest = ForkDigest.Compute(node.Spec, HeadEpoch);
        string[] names = [GossipTopics.SyncCommitteeTopicNames[0], GossipTopics.SyncCommitteeContributionAndProof];
        node.Gossip.SubscribeDigest(digest);
        node.Discovery.CreateDiscv5Services(IPAddress.Loopback);

        node.SyncSubnets.Add(0, HeadEpoch + 1);
        node.FailingTopic = GossipTopics.Topic(digest, names[1]);
        Assert.That(() => node.SyncSubnets.Update(HeadEpoch), Throws.InvalidOperationException);
        node.FailingTopic = null;
        node.SyncSubnets.Update(stillWanted ? HeadEpoch : HeadEpoch + 1);

        Assert.That(names.Select(name => IsJoined(node, digest, name)), Is.All.EqualTo(stillWanted));
    }

    private static void JoinSyncSubnets(ValidatorNode node, params ulong[] subnets)
    {
        foreach (ulong subnet in subnets) node.SyncSubnets.Add(subnet, HeadEpoch + 1);
        node.SyncSubnets.Update(HeadEpoch);
    }

    private static byte[]? Encoded(SyncCommitteeContribution? contribution) => contribution is null ? null : SyncCommitteeContribution.Encode(contribution);

    private static BitArray Bits(int[] positions)
    {
        BitArray bits = new(SyncCommitteeContribution.SubcommitteeSize);
        foreach (int position in positions) bits[position] = true;
        return bits;
    }

    /// <summary>The subnets of <paramref name="topicNames"/> joined on <paramref name="digest"/>, set in <paramref name="metadataBits"/> and in the ENR entry <paramref name="enrKey"/>, and the metadata sequence number.</summary>
    private static (ulong[] Topics, ulong[] Metadata, ulong[] Enr, ulong Sequence) Advertised(ValidatorNode node, ForkDigest digest,
        string[] topicNames, BitArray metadataBits, string enrKey)
    {
        IEnumerable<ulong> subnets = Enumerable.Range(0, topicNames.Length).Select(static subnet => (ulong)subnet);
        BitArray? enr = node.Discovery.LocalNodeRecord.GetObj<Syncnets>(enrKey)?.ToBitArray();
        return ([.. subnets.Where(subnet => IsJoined(node, digest, topicNames[subnet]))],
            [.. subnets.Where(subnet => metadataBits[(int)subnet])],
            [.. subnets.Where(subnet => enr?[(int)subnet] == true)],
            node.Metadata.Current.SeqNumber);
    }

    private static bool IsJoined(ValidatorNode node, ForkDigest digest, string topicName) =>
        node.Topics.TryGetValue(GossipTopics.Topic(digest, topicName), out GossipDigestWindowTests.RecordingTopic? topic) && topic.IsSubscribed;

    /// <summary>
    /// <see cref="HeadState"/> with a current sync committee whose first subcommittee holds validators 0 to 31 at four positions each, and
    /// whose others alternate validators 0 and 1, so validator 0 holds 4 positions of subcommittee 0 and 64 of each other, validator 2 only
    /// 4 of subcommittee 0, and validators 32 and up none.
    /// </summary>
    private static BeaconStateFulu SyncCommitteeHeadState(ulong slot)
    {
        BeaconStateFulu state = HeadState(slot);
        state.CurrentSyncCommittee = Committee(state.Validators!, static position => position < SyncCommitteeContribution.SubcommitteeSize ? position % 32 : position % 2);
        return state;
    }

    private static Hash256 SyncCommitteeSigningRoot(BeaconStateFulu state, ulong slot, Hash256 blockRoot) =>
        Domains.ComputeSigningRoot(blockRoot, state.GetDomain(DomainType.SyncCommittee, BeaconChainSpec.Mainnet.GetEpoch(slot)));

    private static SyncCommitteeMessage SyncMessage(BeaconStateFulu state, int validatorIndex, ulong slot, Hash256 blockRoot) => new()
    {
        Slot = slot,
        BeaconBlockRoot = blockRoot,
        ValidatorIndex = (ulong)validatorIndex,
        Signature = SyncMessageSignature(state, validatorIndex, slot, blockRoot),
    };

    private static BlsSignature SyncMessageSignature(BeaconStateFulu state, int signerIndex, ulong slot, Hash256 blockRoot) =>
        GloasTestFixtures.Sign(GloasTestFixtures.ValidatorKey(signerIndex), SyncCommitteeSigningRoot(state, slot, blockRoot));

    /// <summary>The contribution of subcommittee <paramref name="subcommitteeIndex"/> at <see cref="HeadSlot"/> for <see cref="HeadRoot"/>, aggregated from the messages of <paramref name="participants"/> at each of their positions.</summary>
    private static SyncCommitteeContribution Contribution(BeaconStateFulu state, ulong subcommitteeIndex, params int[] participants)
    {
        BlsPublicKey[] members = state.CurrentSyncCommittee!.Pubkeys!;
        int firstPosition = (int)subcommitteeIndex * SyncCommitteeContribution.SubcommitteeSize;
        BitArray bits = new(SyncCommitteeContribution.SubcommitteeSize);
        List<int> signers = [];
        for (int position = 0; position < bits.Length; position++)
        {
            int member = Array.IndexOf(participants, Array.FindIndex(state.Validators!, validator => validator.Pubkey == members[firstPosition + position]));
            if (member < 0) continue;
            bits[position] = true;
            signers.Add(participants[member]);
        }

        return new SyncCommitteeContribution
        {
            Slot = HeadSlot,
            BeaconBlockRoot = HeadRoot,
            SubcommitteeIndex = subcommitteeIndex,
            AggregationBits = bits,
            Signature = signers.Count == 0 ? default : GloasTestFixtures.AggregateSignature(SyncCommitteeSigningRoot(state, HeadSlot, HeadRoot), signers),
        };
    }

    private static BlsSignature SelectionProof(BeaconStateFulu state, int validatorIndex, ulong slot, ulong subcommitteeIndex) =>
        GloasTestFixtures.Sign(GloasTestFixtures.ValidatorKey(validatorIndex), Domains.ComputeSigningRoot(
            SszRoots.HashTreeRoot(new SyncAggregatorSelectionData { Slot = slot, SubcommitteeIndex = subcommitteeIndex }),
            state.GetDomain(DomainType.SyncCommitteeSelectionProof, BeaconChainSpec.Mainnet.GetEpoch(slot))));

    /// <summary><paramref name="contribution"/> with the selection proof of <paramref name="aggregatorIndex"/>, signed by it.</summary>
    private static SignedContributionAndProof Signed(BeaconStateFulu state, int aggregatorIndex, SyncCommitteeContribution contribution) => Sign(state, new ContributionAndProof
    {
        AggregatorIndex = (ulong)aggregatorIndex,
        Contribution = contribution,
        SelectionProof = SelectionProof(state, aggregatorIndex, contribution.Slot, contribution.SubcommitteeIndex),
    }, aggregatorIndex);

    private static SignedContributionAndProof Sign(BeaconStateFulu state, ContributionAndProof message, int signerIndex) => new()
    {
        Message = message,
        Signature = GloasTestFixtures.Sign(GloasTestFixtures.ValidatorKey(signerIndex), Domains.ComputeSigningRoot(SszRoots.HashTreeRoot(message),
            state.GetDomain(DomainType.ContributionAndProof, BeaconChainSpec.Mainnet.GetEpoch(message.Contribution!.Slot)))),
    };

    /// <summary>
    /// Validators whose selection proof for subcommittee 0 at <see cref="HeadSlot"/> selects them, in and out of that subcommittee of
    /// <see cref="SyncCommitteeHeadState"/>, and a member whose proof does not.
    /// </summary>
    private static readonly Lazy<(int[] Aggregators, int NonMemberAggregator, int NonAggregator)> SubcommitteeZeroSelection = new(static () =>
    {
        BeaconStateFulu state = SyncCommitteeHeadState(HeadSlot);
        bool[] selected = [.. Enumerable.Range(0, ValidatorCount).Select(validator => BeaconStateAccessors.IsSyncCommitteeAggregator(SelectionProof(state, validator, HeadSlot, 0)))];
        return ([.. Enumerable.Range(0, 32).Where(validator => selected[validator])], Enumerable.Range(32, ValidatorCount - 32).First(validator => selected[validator]),
            Enumerable.Range(0, 32).First(validator => !selected[validator]));
    });
}
