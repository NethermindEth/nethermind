// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Snappier;
using static Nethermind.BeaconChain.Test.ValidatorApi.ValidatorApiChain;

namespace Nethermind.BeaconChain.Test.ValidatorApi.AttesterDuties;

public class AttesterApiTests
{
    public enum Flaw { None, NonZeroIndex, FutureSlot, TargetEpoch, UnknownBlock, CommitteeIndex, NotInCommittee, Signature, TargetNotAncestor, NotFinalizedDescendant, InvalidExecutionBlock }

    [Test]
    public async Task Attester_duties_place_each_requested_validator_in_its_committee([Values(0UL, 1UL)] ulong epochsAhead, [Values] bool gloasHead)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: false, gloasHead);
        ulong epoch = HeadEpoch + epochsAhead;

        DutiesResult<AttesterDuty> result = await node.Attester.GetAttesterDuties(epoch, [0, 7, 63, 1000], CancellationToken.None);

        CommitteeCache committees = CommitteeCache.Build(state, epoch);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.Duties.Select(static duty => duty.ValidatorIndex), Is.EquivalentTo(new ulong[] { 0, 7, 63 }), "an active validator attests once an epoch; an unknown one never");
        foreach (AttesterDuty duty in result.Duties)
        {
            int[] committee = committees.GetBeaconCommittee(duty.Slot, (int)duty.CommitteeIndex).ToArray();
            Assert.That(committee[(int)duty.ValidatorCommitteeIndex], Is.EqualTo((int)duty.ValidatorIndex));
            Assert.That((duty.CommitteeLength, duty.CommitteesAtSlot, BeaconChainSpec.Mainnet.GetEpoch(duty.Slot)), Is.EqualTo(((ulong)committee.Length, (ulong)committees.CommitteesPerSlot, epoch)));
            Assert.That(duty.PublicKey, Is.EqualTo(state.Validators![(int)duty.ValidatorIndex].Pubkey));
        }
        Assert.That(result.DependentRoot, Is.EqualTo(DependentRoot(epoch)));
        Assert.That(result.ExecutionOptimistic, Is.True);
    }

    [Test]
    public async Task Attestation_data_votes_for_the_head_with_the_source_of_its_state_processed_to_the_slot([Values] bool crossesEpoch, [Values(1UL, 2UL)] ulong headLag, [Values] bool gloasHead)
    {
        ulong headSlot = crossesEpoch ? EpochStart - 1 : HeadSlot;
        ulong slot = headSlot + headLag;
        Hash256 headRoot = crossesEpoch ? ParentRoot : HeadRoot;
        BeaconStateFulu state = HeadState(headSlot);
        // Every validator voted for the head epoch's target, so epoch processing at its end justifies it.
        state.CurrentEpochParticipation = [.. Enumerable.Repeat((byte)(1 << Presets.TimelyTargetFlagIndex), ValidatorCount)];
        BeaconStateFulu processed = state.Clone();
        SlotProcessing.ProcessSlots(processed, slot, new EpochCache());
        using ValidatorNode node = new(Presets.FarFutureEpoch, slot, AttestationTimeMs);
        node.Heads.Current = Head(state, headRoot, executionInSync: true, gloasHead);

        AttestationData data = await node.Attester.ProduceAttestationData(slot, committeeIndex: 5, CancellationToken.None);

        CheckpointRef source = CheckpointRef.From(processed.CurrentJustifiedCheckpoint!);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(source == CheckpointRef.From(state.CurrentJustifiedCheckpoint!), Is.EqualTo(!crossesEpoch), "fixture: only the epoch boundary moves the source");
        Assert.That((data.Slot, data.Index, data.BeaconBlockRoot), Is.EqualTo((slot, 0UL, headRoot)));
        Assert.That(CheckpointRef.From(data.Source!), Is.EqualTo(source), "phase0/validator.md: the source of the head state processed to the slot");
        Assert.That(CheckpointRef.From(data.Target!), Is.EqualTo(new CheckpointRef(HeadEpoch, crossesEpoch ? ParentRoot : BoundaryRoot)));
    }

    /// <remarks>gloas/validator.md "Attestation": <c>index</c> is 0 for a block of the attestation's own slot, otherwise whether fork choice has the block's payload.</remarks>
    /// <param name="gloasHead">Whether the head is a Gloas block, or still a Fulu one as in the first slots of the fork.</param>
    [TestCase(true, 1UL, true, 1UL)]
    [TestCase(true, 1UL, false, 0UL)]
    [TestCase(true, 0UL, true, 0UL)]
    [TestCase(false, 1UL, false, 0UL)]
    public async Task Gloas_attestation_names_the_payload_status_of_the_head_and_is_published_and_aggregated(bool gloasHead, ulong headLag, bool full, ulong expectedIndex)
    {
        ulong slot = HeadSlot + headLag;
        using ValidatorNode node = new(HeadEpoch, slot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = gloasHead
            ? GloasHead(state, full, block => block with { PayloadHeld = full, PayloadValid = full })
            : Head(state, HeadRoot, executionInSync: true);
        int[] committee = CommitteeCache.Build(state, HeadEpoch).GetBeaconCommittee(slot, 0).ToArray();

        AttestationData data = await node.Attester.ProduceAttestationData(slot, 0, CancellationToken.None);
        SingleAttestation attestation = new() { CommitteeIndex = 0, AttesterIndex = (ulong)committee[0], Data = data, Signature = Sign(node.Spec, committee[0], data) };
        IReadOnlyList<SubmissionFailure> failures = await node.Attester.SubmitAttestations([attestation], CancellationToken.None);
        Hash256 dataRoot = SszRoots.HashTreeRoot(data);
        Attestation aggregate = await node.Aggregator.GetAggregateAttestation(slot, dataRoot, 0, CancellationToken.None);
        node.Heads.Current = GloasHead(state, full: false, static block => block with { PayloadInvalid = true });
        BeaconNodeApiError? onceInvalid = await Refusal(() => node.Aggregator.GetAggregateAttestation(slot, dataRoot, 0, CancellationToken.None).AsTask());

        string topic = GossipTopics.Topic(ForkDigest.Compute(node.Spec, HeadEpoch), $"beacon_attestation_{slot % Presets.SlotsPerEpoch}");
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((data.Index, data.BeaconBlockRoot), Is.EqualTo((expectedIndex, HeadRoot)));
        Assert.That(failures, Is.Empty);
        Assert.That(node.Published, Is.EqualTo(new[] { (topic, Snappy.CompressToArray(SingleAttestation.Encode(attestation))) }));
        Assert.That(aggregate.Data, Is.SameAs(data));
        Assert.That(onceInvalid, Is.EqualTo(expectedIndex == 1 ? BeaconNodeApiError.NotFound : (BeaconNodeApiError?)null), "only a vote for the payload falls with it");
    }

    [Test]
    public async Task Repeated_cross_epoch_attestation_requests_use_the_source_of_each_published_head()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, EpochStart, AttestationTimeMs);
        BeaconStateFulu state = HeadState(EpochStart - 1);
        state.CurrentEpochParticipation = [.. Enumerable.Repeat((byte)(1 << Presets.TimelyTargetFlagIndex), ValidatorCount)];
        CheckpointRef justified = new(HeadEpoch - 1, BlockRootAt(BeaconStateAccessors.ComputeStartSlotAtEpoch(HeadEpoch - 1)));
        node.Heads.Current = Head(state, ParentRoot, executionInSync: true);
        await AssertSource(justified, ParentRoot);

        Hash256 reorgRoot = Keccak.Compute("reorg before the epoch boundary");
        node.Heads.Current = Head(HeadState(EpochStart - 1), reorgRoot, executionInSync: true);
        await AssertSource(Finalized, reorgRoot);

        async Task AssertSource(CheckpointRef expected, Hash256 headRoot)
        {
            for (int i = 0; i < 3; i++)
            {
                AttestationData data = await node.Attester.ProduceAttestationData(EpochStart, 0, CancellationToken.None);
                using IDisposable scope = Assert.EnterMultipleScope();
                Assert.That(CheckpointRef.From(data.Source!), Is.EqualTo(expected));
                Assert.That(data.BeaconBlockRoot, Is.EqualTo(headRoot));
                Assert.That(CheckpointRef.From(data.Target!), Is.EqualTo(new CheckpointRef(HeadEpoch, headRoot)));
            }
        }
    }

    [TestCase(Flaw.None, null)]
    [TestCase(Flaw.NonZeroIndex, "data index 1 is above 0")]
    [TestCase(Flaw.FutureSlot, "is in the future")]
    [TestCase(Flaw.TargetEpoch, "is not the epoch")]
    [TestCase(Flaw.UnknownBlock, "is not known")]
    [TestCase(Flaw.CommitteeIndex, "is out of range")]
    [TestCase(Flaw.NotInCommittee, "is not in committee")]
    [TestCase(Flaw.Signature, "signature is invalid")]
    [TestCase(Flaw.TargetNotAncestor, "is not the checkpoint block")]
    [TestCase(Flaw.NotFinalizedDescendant, "does not descend from the finalized checkpoint")]
    [TestCase(Flaw.InvalidExecutionBlock, "execution payload is invalid")]
    public async Task Submitted_attestation_is_published_on_its_subnet_and_queued_for_fork_choice_unless_a_gossip_check_refuses_it(Flaw flaw, string? refusal)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        int[] committee = CommitteeCache.Build(state, HeadEpoch).GetBeaconCommittee(HeadSlot, 0).ToArray();
        SingleAttestation valid = await Attest(committee[0]);
        SingleAttestation submitted = await Attest(committee[1]);
        AttestationData data = submitted.Data!;
        switch (flaw)
        {
            case Flaw.NonZeroIndex: data.Index = 1; break;
            case Flaw.FutureSlot: data.Slot += 2; break;
            case Flaw.TargetEpoch: data.Target!.Epoch -= 1; break;
            case Flaw.UnknownBlock: data.BeaconBlockRoot = Keccak.Compute("unknown block"); break;
            case Flaw.CommitteeIndex: submitted.CommitteeIndex = 1; break;
            case Flaw.NotInCommittee: submitted.AttesterIndex = (ulong)Enumerable.Range(0, ValidatorCount).First(index => !committee.Contains(index)); break;
            case Flaw.TargetNotAncestor: data.BeaconBlockRoot = SiblingRoot; break;
            case Flaw.NotFinalizedDescendant: data.BeaconBlockRoot = data.Target!.Root = OrphanRoot; break;
            case Flaw.InvalidExecutionBlock:
                data.BeaconBlockRoot = data.Target!.Root = SiblingRoot;
                node.Heads.Current = node.Heads.Current! with
                {
                    ForkChoice = node.Heads.Current.ForkChoice! with
                    {
                        Nodes = [.. Nodes.Select(entry => entry.Root == SiblingRoot ? entry with { ExecutionStatus = ExecutionStatus.Invalid } : entry)],
                    },
                };
                break;
        }
        submitted.Signature = Sign(state, flaw == Flaw.Signature ? committee[0] : (int)submitted.AttesterIndex, data);

        IReadOnlyList<SubmissionFailure> failures = await node.Attester.SubmitAttestations([valid, submitted], CancellationToken.None);

        // One committee a slot at this registry size, so compute_subnet_for_attestation is the slot's position in its epoch.
        string topic = GossipTopics.Topic(ForkDigest.Compute(node.Spec, HeadEpoch), $"beacon_attestation_{HeadSlot % Presets.SlotsPerEpoch}");
        SingleAttestation[] published = refusal is null ? [valid, submitted] : [valid];
        Assert.That(failures.Select(static failure => failure.Index), Is.EqualTo(refusal is null ? Array.Empty<int>() : [1]));
        using IDisposable scope = Assert.EnterMultipleScope();
        if (refusal is not null) Assert.That(failures[0].Message, Does.Contain(refusal));
        Assert.That(node.Published, Is.EqualTo(published.Select(attestation => (topic, Snappy.CompressToArray(SingleAttestation.Encode(attestation))))));
        Assert.That(node.Orchestrator.QueuedVoteCount, Is.EqualTo(published.Length), "each published attestation waits for fork choice on the worker");

        async Task<SingleAttestation> Attest(int validatorIndex)
        {
            AttestationData produced = await node.Attester.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
            return new SingleAttestation { CommitteeIndex = 0, AttesterIndex = (ulong)validatorIndex, Data = produced, Signature = Sign(state, validatorIndex, produced) };
        }
    }

    [Test]
    public async Task Attestation_data_refuses_a_consensus_head_more_than_an_epoch_behind()
    {
        ulong headSlot = EpochStart - 4;
        using ValidatorNode node = new(Presets.FarFutureEpoch, EpochStart + 30, AttestationTimeMs);
        node.Heads.Current = Head(HeadState(headSlot), ParentRoot, executionInSync: true);

        Assert.That(await Refusal(() => node.Attester.ProduceAttestationData(EpochStart + 30, 0, CancellationToken.None).AsTask()), Is.EqualTo(BeaconNodeApiError.NotReady));
    }

    [Test]
    public async Task A_full_vote_queue_refuses_the_item_without_publishing_it()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        Attestation queued = new() { Data = new AttestationData { Slot = HeadSlot } };
        for (int i = 0; i < BeaconSyncOrchestrator.VoteQueueCapacity; i++)
            if (!node.Orchestrator.QueueGossipAttestation(queued)) break;
        Assert.That(node.Orchestrator.QueueGossipAttestation(queued), Is.False);
        SingleAttestation attestation = await SignedAttestation(node, state);

        IReadOnlyList<SubmissionFailure> failures = await node.Attester.SubmitAttestations([attestation], CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(failures.Select(static failure => failure.Index), Is.EqualTo(new[] { 0 }));
        Assert.That(node.Published, Is.Empty);
    }

    [Test]
    public async Task Accepted_attester_epoch_pairs_are_published_and_queued_only_once()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        SingleAttestation attestation = await SignedAttestation(node, state);
        SingleAttestation otherVote = await SignedAttestation(node, state);
        otherVote.Data!.Source!.Root = Keccak.Compute("different source for the same attester and epoch");
        otherVote.Signature = Sign(state, (int)otherVote.AttesterIndex, otherVote.Data);
        SingleAttestation malformedVote = await SignedAttestation(node, state);
        malformedVote.Data!.Index = 1;

        IReadOnlyList<SubmissionFailure> first = await node.Attester.SubmitAttestations([attestation, attestation, otherVote, malformedVote], CancellationToken.None);
        IReadOnlyList<SubmissionFailure> retry = await node.Attester.SubmitAttestations([attestation], CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(first.Select(failure => failure.Index), Is.EqualTo((int[])[3]), "an accepted pair does not hide a later malformed vote of the same attester");
        Assert.That(retry, Is.Empty);
        Assert.That(node.Published, Has.Count.EqualTo(1));
        Assert.That(node.Orchestrator.QueuedVoteCount, Is.EqualTo(1));
    }

    [Test]
    public async Task The_configured_signature_verifier_can_refuse_an_otherwise_valid_submission()
    {
        CountingVerifier verifier = new() { Accept = false };
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs, verifier);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        SingleAttestation attestation = await SignedAttestation(node, state);

        IReadOnlyList<SubmissionFailure> failures = await node.Attester.SubmitAttestations([attestation], CancellationToken.None);

        Assert.That(failures.Select(static failure => failure.Index), Is.EqualTo(new[] { 0 }));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(verifier.Calls, Is.EqualTo(1));
        Assert.That(node.Published, Is.Empty);
        Assert.That(node.Orchestrator.QueuedVoteCount, Is.Zero);
    }

    [Test]
    public async Task Oversized_batches_are_refused_before_signature_checks()
    {
        CountingVerifier verifier = new();
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs, verifier);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        SingleAttestation attestation = await SignedAttestation(node, state);
        SingleAttestation[] batch = Enumerable.Repeat(attestation, 129).ToArray();

        Assert.That(await Refusal(() => node.Attester.SubmitAttestations(batch, CancellationToken.None).AsTask()), Is.EqualTo(BeaconNodeApiError.InvalidRequest));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(verifier.Calls, Is.Zero);
        Assert.That(node.Published, Is.Empty);
    }

    [Test]
    public async Task Submission_admission_refuses_concurrent_verification_without_duplicate_work()
    {
        using ManualResetEventSlim verifying = new();
        using ManualResetEventSlim release = new();
        CountingVerifier verifier = new()
        {
            OnVerify = () =>
            {
                verifying.Set();
                Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True);
            },
        };
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs, verifier);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        SingleAttestation attestation = await SignedAttestation(node, state);
        Task<IReadOnlyList<SubmissionFailure>> first = Task.Run(async () => await node.Attester.SubmitAttestations([attestation], CancellationToken.None));
        BeaconNodeApiError? concurrent;
        try
        {
            Assert.That(verifying.Wait(TimeSpan.FromSeconds(10)), Is.True);
            concurrent = await Refusal(() => node.Attester.SubmitAttestations([attestation], CancellationToken.None).AsTask());
        }
        finally
        {
            release.Set();
        }
        IReadOnlyList<SubmissionFailure> accepted = await first;
        IReadOnlyList<SubmissionFailure> retry = await node.Attester.SubmitAttestations([attestation], CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(concurrent, Is.EqualTo(BeaconNodeApiError.NotReady));
        Assert.That(accepted, Is.Empty);
        Assert.That(retry, Is.Empty);
        Assert.That(verifier.Calls, Is.EqualTo(1));
        Assert.That(node.Published, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task An_expired_accepted_pair_is_checked_again_and_refused_as_stale()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        SingleAttestation attestation = await SignedAttestation(node, state);
        Assert.That(await node.Attester.SubmitAttestations([attestation], CancellationToken.None), Is.Empty);
        node.Clock.Add(TimeSpan.FromSeconds(2 * Presets.SlotsPerEpoch * node.Spec.SecondsPerSlot));

        IReadOnlyList<SubmissionFailure> stale = await node.Attester.SubmitAttestations([attestation], CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(stale.Select(static failure => failure.Index), Is.EqualTo(new[] { 0 }));
        Assert.That(node.Published, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Previous_epoch_votes_remain_eligible_after_sixty_slots_per_EIP_7045()
    {
        ulong wallSlot = EpochStart + 31;
        ulong voteSlot = wallSlot - 60;
        using ValidatorNode node = new(Presets.FarFutureEpoch, wallSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(wallSlot);
        Hash256 previousTarget = Keccak.Compute("previous epoch boundary");
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true) with
        {
            ForkChoice = new ForkChoiceSnapshot(Finalized, Finalized, Hash256.Zero,
                [.. Nodes, Node(EpochStart - Presets.SlotsPerEpoch, previousTarget, Finalized.Root)]),
        };
        int validator = CommitteeCache.Build(state, HeadEpoch - 1).GetBeaconCommittee(voteSlot, 0)[0];
        AttestationData data = new()
        {
            Slot = voteSlot,
            BeaconBlockRoot = previousTarget,
            Source = new Checkpoint { Epoch = Finalized.Epoch, Root = Finalized.Root },
            Target = new Checkpoint { Epoch = HeadEpoch - 1, Root = previousTarget },
        };
        SingleAttestation attestation = new() { AttesterIndex = (ulong)validator, Data = data, Signature = Sign(state, validator, data) };

        IReadOnlyList<SubmissionFailure> failures = await node.Attester.SubmitAttestations([attestation], CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(failures, Is.Empty);
        Assert.That(node.Published, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task A_mid_epoch_parentless_finalized_block_is_trusted_only_as_the_bootstrap_checkpoint([Values] bool trusted)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true) with
        {
            ForkChoice = new ForkChoiceSnapshot(Finalized, Finalized, Hash256.Zero,
                [.. Nodes.Select(entry => entry.Root == Finalized.Root ? entry with { Slot = entry.Slot + 3 } : entry)])
            {
                BootstrapCheckpoint = trusted ? Finalized : null,
            },
        };
        SingleAttestation attestation = await SignedAttestation(node, state);

        IReadOnlyList<SubmissionFailure> failures = await node.Attester.SubmitAttestations([attestation], CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(failures.Count, Is.EqualTo(trusted ? 0 : 1));
        Assert.That(node.Published.Count, Is.EqualTo(trusted ? 1 : 0));
    }

    [Test]
    public async Task A_vote_seen_on_gossip_is_ignored_when_relayed_again_yet_accepted_and_published_when_the_validator_submits_it()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        int validator = CommitteeCache.Build(state, HeadEpoch).GetBeaconCommittee(HeadSlot, 0)[0];
        ulong subnet = HeadSlot % Presets.SlotsPerEpoch;
        node.Gossip.JoinTopic(GossipTopics.BeaconAttestationTopicNames[subnet], node.AttestationHandler);
        AttestationData data = await node.Attester.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
        AttestationData otherHead = await node.Attester.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
        otherHead.BeaconBlockRoot = BoundaryRoot;
        SingleAttestation vote = new() { CommitteeIndex = 0, AttesterIndex = (ulong)validator, Data = data, Signature = Sign(state, validator, data) };

        MessageValidity first = await Deliver(node, subnet, vote);
        MessageValidity other = await Deliver(node, subnet, new SingleAttestation { CommitteeIndex = 0, AttesterIndex = (ulong)validator, Data = otherHead, Signature = Sign(state, validator, otherHead) });
        IReadOnlyList<SubmissionFailure> failures = await node.Attester.SubmitAttestations([vote], CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((first, other), Is.EqualTo((MessageValidity.Accepted, MessageValidity.Ignored)), "a second vote of the validator for the target epoch is ignored on gossip");
        Assert.That(failures, Is.Empty);
        Assert.That(node.Published.Select(static published => published.Message), Is.EqualTo(new[] { Snappy.CompressToArray(SingleAttestation.Encode(vote)) }));
    }

    private static async Task<SingleAttestation> SignedAttestation(ValidatorNode node, BeaconStateFulu state)
    {
        int validator = CommitteeCache.Build(state, state.GetCurrentEpoch()).GetBeaconCommittee(state.Slot, 0)[0];
        AttestationData data = await node.Attester.ProduceAttestationData(state.Slot, 0, CancellationToken.None);
        return new SingleAttestation { CommitteeIndex = 0, AttesterIndex = (ulong)validator, Data = data, Signature = Sign(state, validator, data) };
    }

    private sealed class CountingVerifier : ISignatureVerifier
    {
        public bool Accept { get; init; } = true;
        public int Calls { get; private set; }
        public Action? OnVerify { get; init; }

        public bool Verify(Nethermind.Crypto.Bls.P1Affine publicKey, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> message)
        {
            Calls++;
            OnVerify?.Invoke();
            return Accept && BlsSignatureVerifier.Instance.Verify(publicKey, signature, message);
        }

        public bool VerifyBatch(IReadOnlyList<BlsSignatureSet> sets) => throw new NotSupportedException();
        public int FindInvalid(IReadOnlyList<BlsSignatureSet> sets) => throw new NotSupportedException();
    }
}
