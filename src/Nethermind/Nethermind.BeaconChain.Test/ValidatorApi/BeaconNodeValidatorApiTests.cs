// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Snappier;

namespace Nethermind.BeaconChain.Test.ValidatorApi;

public class BeaconNodeValidatorApiTests
{
    private const int ValidatorCount = 64;
    private const long AttestationTimeMs = 4000;
    private static readonly ulong HeadEpoch = BeaconChainSpec.Mainnet.FuluForkEpoch + 10;
    private static readonly ulong EpochStart = BeaconStateAccessors.ComputeStartSlotAtEpoch(HeadEpoch);
    private static readonly ulong HeadSlot = EpochStart + 2;
    private static readonly ulong SyncPeriod = HeadEpoch / Presets.EpochsPerSyncCommitteePeriod;
    private static readonly CheckpointRef Finalized = new(HeadEpoch - 2, Keccak.Compute("finalized"));
    private static readonly Hash256 ParentRoot = Keccak.Compute("last block of the previous epoch");
    private static readonly Hash256 BoundaryRoot = Keccak.Compute("first block of the head epoch");
    private static readonly Hash256 HeadRoot = Keccak.Compute("head");
    private static readonly Hash256 SiblingRoot = Keccak.Compute("sibling of the boundary block");
    private static readonly Hash256 OrphanRoot = Keccak.Compute("block off the finalized chain");
    /// <summary>A block at the last slot before the epoch preceding the head epoch, off the head's chain, so the head epoch's shuffling differs on its chain.</summary>
    private static readonly Hash256 OtherShufflingRoot = Keccak.Compute("block of another shuffling");

    private static readonly ForkChoiceSnapshotNode[] Nodes =
    [
        Node(BeaconStateAccessors.ComputeStartSlotAtEpoch(Finalized.Epoch), Finalized.Root, null),
        Node(EpochStart - 1, ParentRoot, Finalized.Root),
        Node(EpochStart, BoundaryRoot, ParentRoot),
        Node(EpochStart, SiblingRoot, ParentRoot),
        Node(HeadSlot, HeadRoot, BoundaryRoot),
        Node(EpochStart - 5, OrphanRoot, null),
        Node(EpochStart - Presets.SlotsPerEpoch - 1, OtherShufflingRoot, Finalized.Root),
    ];

    public enum HeadKind { Synced, Optimistic, Gloas }

    public enum GossipFlaw { None, AlreadySeen, NonZeroIndex, UnknownBlock, FailedBlock, CommitteeIndex, WrongSubnet, FutureSlot, StaleEpoch, TargetEpoch, NotInCommittee, Signature, TargetNotAncestor, NotFinalizedDescendant, UnjoinedSubnet, OtherShuffling }

    public enum Flaw { None, NonZeroIndex, FutureSlot, TargetEpoch, UnknownBlock, CommitteeIndex, NotInCommittee, Signature, TargetNotAncestor, NotFinalizedDescendant, InvalidExecutionBlock, GloasSlot }

    [TestCase(0UL, true, false, false)]
    [TestCase(2UL, true, false, false)]
    [TestCase(1UL, false, false, true)]
    public async Task Syncing_status_and_head_root_follow_the_published_head(ulong headLag, bool executionInSync, bool syncing, bool optimistic)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot + headLag, AttestationTimeMs);
        node.Heads.Current = Head(HeadState(HeadSlot), HeadRoot, executionInSync);

        SyncingStatus status = await node.Api.GetSyncingStatus(CancellationToken.None);
        Hash256 headRoot = await node.Api.GetHeadBlockRoot(CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(status, Is.EqualTo(new SyncingStatus(HeadSlot, headLag, syncing, optimistic, ExecutionLayerOffline: false)));
        Assert.That(headRoot, Is.EqualTo(HeadRoot));
    }

    [TestCase(0UL, false)]
    [TestCase(2UL, false)]
    [TestCase(32UL, false)]
    [TestCase(33UL, true)]
    [TestCase(34UL, true)]
    public async Task Attestation_readiness_and_syncing_status_agree_for_a_verified_published_head(ulong headLag, bool syncing)
    {
        ulong headSlot = EpochStart - 4;
        ulong slot = headSlot + headLag;
        using ValidatorNode node = new(Presets.FarFutureEpoch, slot, AttestationTimeMs);
        node.Heads.Current = Head(HeadState(headSlot), HeadRoot, executionInSync: true);

        SyncingStatus status = await node.Api.GetSyncingStatus(CancellationToken.None);
        BeaconNodeApiError? refusal = await Refusal(() => node.Api.ProduceAttestationData(slot, 0, CancellationToken.None).AsTask());

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(status.IsSyncing, Is.EqualTo(syncing));
        Assert.That(status.SyncDistance, Is.EqualTo(headLag));
        Assert.That(status.IsOptimistic, Is.False);
        Assert.That(refusal, Is.EqualTo(syncing ? BeaconNodeApiError.NotReady : (BeaconNodeApiError?)null));
    }

    [Test]
    public async Task Calls_are_not_ready_before_a_head_and_its_state_and_the_first_one_needing_the_state_turns_its_capture_on()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        SyncingStatus beforeHead = await node.Api.GetSyncingStatus(CancellationToken.None);
        BeaconNodeApiError? headRootBeforeHead = await Refusal(() => node.Api.GetHeadBlockRoot(CancellationToken.None).AsTask());
        node.Heads.Current = Head(HeadState(HeadSlot), HeadRoot, executionInSync: true) with { State = null };
        bool capturedBefore = node.Heads.CaptureState;

        BeaconNodeApiError? dutiesWithoutState = await Refusal(() => node.Api.GetProposerDuties(HeadEpoch, CancellationToken.None).AsTask());

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(beforeHead.IsSyncing, Is.True);
        Assert.That(headRootBeforeHead, Is.EqualTo(BeaconNodeApiError.NotReady));
        Assert.That(capturedBefore, Is.False, "fixture: the REST API is off, so nothing captured head states");
        Assert.That(dutiesWithoutState, Is.EqualTo(BeaconNodeApiError.NotReady));
        Assert.That(node.Heads.CaptureState, Is.True);
    }

    [Test]
    public async Task Validators_are_found_by_public_key_in_registry_order()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        Validator[] validators = state.Validators!;
        validators[5].Slashed = true;
        validators[5].ExitEpoch = HeadEpoch + 5;
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);

        IReadOnlyList<ValidatorSummary> found = await node.Api.GetValidators(
            [validators[5].Pubkey, GloasTestFixtures.Pubkey(0xaa), validators[2].Pubkey, validators[5].Pubkey], CancellationToken.None);

        Assert.That(found, Is.EqualTo(new[]
        {
            new ValidatorSummary(validators[2].Pubkey, 2, 0, Presets.FarFutureEpoch, false),
            new ValidatorSummary(validators[5].Pubkey, 5, 0, HeadEpoch + 5, true),
        }));
    }

    [Test]
    public async Task Attester_duties_place_each_requested_validator_in_its_committee([Values(0UL, 1UL)] ulong epochsAhead)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: false);
        ulong epoch = HeadEpoch + epochsAhead;

        DutiesResult<AttesterDuty> result = await node.Api.GetAttesterDuties(epoch, [0, 7, 63, 1000], CancellationToken.None);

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
    public async Task Proposer_duties_read_the_lookahead_of_the_requested_epoch([Values(0UL, 1UL)] ulong epochsAhead)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        ulong epoch = HeadEpoch + epochsAhead;

        DutiesResult<ProposerDuty> result = await node.Api.GetProposerDuties(epoch, CancellationToken.None);

        ProposerDuty[] expected = [.. Enumerable.Range(0, (int)Presets.SlotsPerEpoch).Select(slotInEpoch =>
        {
            ulong proposer = state.ProposerLookahead![(int)(epochsAhead * Presets.SlotsPerEpoch) + slotInEpoch];
            return new ProposerDuty(state.Validators![(int)proposer].Pubkey, proposer, BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch) + (ulong)slotInEpoch);
        })];
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.Duties, Is.EqualTo(expected));
        Assert.That(result.DependentRoot, Is.EqualTo(DependentRoot(epoch)));
        Assert.That(result.ExecutionOptimistic, Is.False);
    }

    [Test]
    public async Task Sync_duties_list_every_position_a_validator_holds_in_the_committee_of_the_period([Values] bool nextPeriod)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        ulong period = SyncPeriod + (nextPeriod ? 1UL : 0UL);

        DutiesResult<SyncDuty> result = await node.Api.GetSyncDuties(period * Presets.EpochsPerSyncCommitteePeriod, [0, 3, 63], CancellationToken.None);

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

            DutiesResult<SyncDuty> result = await node.Api.GetSyncDuties(epoch, requested, CancellationToken.None);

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
        for (int i = 0; i < 50; i++) node.Api.GetSyncDuties(epoch, requested, CancellationToken.None).GetAwaiter().GetResult();

        const int iterations = 200;
        for (int replicate = 0; replicate < 5; replicate++)
        {
            int dutyCount = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
                dutyCount += node.Api.GetSyncDuties(epoch, requested, CancellationToken.None).GetAwaiter().GetResult().Duties.Count;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(dutyCount, Is.EqualTo(iterations * requestedCount));
            TestContext.Progress.WriteLine($"requested={requestedCount} replicate={replicate} bytes/request={allocated / iterations}");
        }
    }

    [Test]
    public async Task Attestation_data_votes_for_the_head_with_the_source_of_its_state_processed_to_the_slot([Values] bool crossesEpoch, [Values(1UL, 2UL)] ulong headLag)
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
        node.Heads.Current = Head(state, headRoot, executionInSync: true);

        AttestationData data = await node.Api.ProduceAttestationData(slot, committeeIndex: 5, CancellationToken.None);

        CheckpointRef source = CheckpointRef.From(processed.CurrentJustifiedCheckpoint!);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(source == CheckpointRef.From(state.CurrentJustifiedCheckpoint!), Is.EqualTo(!crossesEpoch), "fixture: only the epoch boundary moves the source");
        Assert.That((data.Slot, data.Index, data.BeaconBlockRoot), Is.EqualTo((slot, 0UL, headRoot)));
        Assert.That(CheckpointRef.From(data.Source!), Is.EqualTo(source), "phase0/validator.md: the source of the head state processed to the slot");
        Assert.That(CheckpointRef.From(data.Target!), Is.EqualTo(new CheckpointRef(HeadEpoch, crossesEpoch ? ParentRoot : BoundaryRoot)));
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
                AttestationData data = await node.Api.ProduceAttestationData(EpochStart, 0, CancellationToken.None);
                using IDisposable scope = Assert.EnterMultipleScope();
                Assert.That(CheckpointRef.From(data.Source!), Is.EqualTo(expected));
                Assert.That(data.BeaconBlockRoot, Is.EqualTo(headRoot));
                Assert.That(CheckpointRef.From(data.Target!), Is.EqualTo(new CheckpointRef(HeadEpoch, headRoot)));
            }
        }
    }

    private static IEnumerable<TestCaseData> Refusals()
    {
        ulong nextEpochStart = BeaconStateAccessors.ComputeStartSlotAtEpoch(HeadEpoch + 1);
        yield return Refused("Attester duties more than an epoch after the wall clock", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            api => api.GetAttesterDuties(HeadEpoch + 2, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Attester duties before the previous epoch of the head", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            api => api.GetAttesterDuties(HeadEpoch - 2, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Attester duties a lagging head cannot know", nextEpochStart, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            api => api.GetAttesterDuties(HeadEpoch + 2, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);
        yield return Refused("Proposer duties the lookahead dropped", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            api => api.GetProposerDuties(HeadEpoch - 1, CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Proposer duties a lagging head cannot know", nextEpochStart, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            api => api.GetProposerDuties(HeadEpoch + 2, CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);
        yield return Refused("Sync duties two periods ahead", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            api => api.GetSyncDuties((SyncPeriod + 2) * Presets.EpochsPerSyncCommitteePeriod, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Sync duties of a past period", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            api => api.GetSyncDuties((SyncPeriod - 1) * Presets.EpochsPerSyncCommitteePeriod, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Duties of a Gloas epoch", HeadSlot, AttestationTimeMs, HeadEpoch + 1, HeadKind.Synced,
            api => api.GetAttesterDuties(HeadEpoch + 1, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.NotSupported);
        yield return Refused("Duties on a Gloas head", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Gloas,
            api => api.GetProposerDuties(HeadEpoch, CancellationToken.None).AsTask(), BeaconNodeApiError.NotSupported);
        yield return Refused("Attestation data more than an epoch ahead of the head", nextEpochStart + Presets.SlotsPerEpoch, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            api => api.ProduceAttestationData(nextEpochStart + Presets.SlotsPerEpoch, 0, CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);
        yield return Refused("Attestation data on an optimistic head", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Optimistic,
            api => api.ProduceAttestationData(HeadSlot, 0, CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);
        yield return Refused("Attestation data for a slot other than the current one", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            api => api.ProduceAttestationData(HeadSlot + 1, 0, CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Attestation data for a slot before the head", HeadSlot, GossipRouter.MaximumGossipClockDisparityMs, Presets.FarFutureEpoch, HeadKind.Synced,
            api => api.ProduceAttestationData(HeadSlot - 1, 0, CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Attestation data in a Gloas epoch", HeadSlot, AttestationTimeMs, HeadEpoch, HeadKind.Synced,
            api => api.ProduceAttestationData(HeadSlot, 0, CancellationToken.None).AsTask(), BeaconNodeApiError.NotSupported);

        static TestCaseData Refused(string name, ulong wallSlot, long millisecondsIntoSlot, ulong gloasForkEpoch, HeadKind head, Func<IBeaconNodeValidatorApi, Task> call, BeaconNodeApiError expected) =>
            new TestCaseData(wallSlot, millisecondsIntoSlot, gloasForkEpoch, head, call, expected).SetName(name);
    }

    [TestCaseSource(nameof(Refusals))]
    public async Task Calls_the_head_cannot_answer_are_refused(ulong wallSlot, long millisecondsIntoSlot, ulong gloasForkEpoch, HeadKind head, Func<IBeaconNodeValidatorApi, Task> call, BeaconNodeApiError expected)
    {
        using ValidatorNode node = new(gloasForkEpoch, wallSlot, millisecondsIntoSlot);
        node.Heads.Current = head == HeadKind.Gloas
            ? Head(HeadState(HeadSlot), HeadRoot, executionInSync: true) with { State = new ForkedBeaconState.OfGloas(new BeaconStateGloas()) }
            : Head(HeadState(HeadSlot), HeadRoot, executionInSync: head == HeadKind.Synced);

        Assert.That(await Refusal(() => call(node.Api)), Is.EqualTo(expected));
    }

    [TestCase(Flaw.None, null)]
    [TestCase(Flaw.NonZeroIndex, "index is not zero")]
    [TestCase(Flaw.FutureSlot, "is in the future")]
    [TestCase(Flaw.TargetEpoch, "is not the epoch")]
    [TestCase(Flaw.UnknownBlock, "is not known")]
    [TestCase(Flaw.CommitteeIndex, "is out of range")]
    [TestCase(Flaw.NotInCommittee, "is not in committee")]
    [TestCase(Flaw.Signature, "signature is invalid")]
    [TestCase(Flaw.TargetNotAncestor, "is not the checkpoint block")]
    [TestCase(Flaw.NotFinalizedDescendant, "does not descend from the finalized checkpoint")]
    [TestCase(Flaw.InvalidExecutionBlock, "execution payload is invalid")]
    [TestCase(Flaw.GloasSlot, "is a Gloas epoch")]
    public async Task Submitted_attestation_is_published_on_its_subnet_and_queued_for_fork_choice_unless_a_gossip_check_refuses_it(Flaw flaw, string? refusal)
    {
        using ValidatorNode node = new(flaw == Flaw.GloasSlot ? HeadEpoch + 1 : Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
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
            case Flaw.GloasSlot: data.Slot = BeaconStateAccessors.ComputeStartSlotAtEpoch(HeadEpoch + 1); break;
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

        IReadOnlyList<SubmissionFailure> failures = await node.Api.SubmitAttestations([valid, submitted], CancellationToken.None);

        // One committee a slot at this registry size, so compute_subnet_for_attestation is the slot's position in its epoch.
        string topic = GossipTopics.Topic(ForkDigest.Compute(node.Spec, HeadEpoch), GossipTopics.BeaconAttestationTopicNames[HeadSlot % Presets.SlotsPerEpoch]);
        SingleAttestation[] published = refusal is null ? [valid, submitted] : [valid];
        Assert.That(failures.Select(static failure => failure.Index), Is.EqualTo(refusal is null ? Array.Empty<int>() : [1]));
        using IDisposable scope = Assert.EnterMultipleScope();
        if (refusal is not null) Assert.That(failures[0].Message, Does.Contain(refusal));
        Assert.That(node.Published, Is.EqualTo(published.Select(attestation => (topic, Snappy.CompressToArray(SingleAttestation.Encode(attestation))))));
        Assert.That(node.Orchestrator.QueuedVoteCount, Is.EqualTo(published.Length), "each published attestation waits for fork choice on the worker");

        async Task<SingleAttestation> Attest(int validatorIndex)
        {
            AttestationData produced = await node.Api.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
            return new SingleAttestation { CommitteeIndex = 0, AttesterIndex = (ulong)validatorIndex, Data = produced, Signature = Sign(state, validatorIndex, produced) };
        }
    }

    // electra/p2p-interface.md beacon_attestation_{subnet_id}: each case breaks one rule, and gets that rule's verdict.
    [TestCase(GossipFlaw.None, MessageValidity.Accepted)]
    [TestCase(GossipFlaw.AlreadySeen, MessageValidity.Ignored)]
    [TestCase(GossipFlaw.NonZeroIndex, MessageValidity.Rejected)]
    [TestCase(GossipFlaw.UnknownBlock, MessageValidity.Ignored)]
    [TestCase(GossipFlaw.FailedBlock, MessageValidity.Rejected)]
    [TestCase(GossipFlaw.CommitteeIndex, MessageValidity.Rejected)]
    [TestCase(GossipFlaw.WrongSubnet, MessageValidity.Rejected)]
    [TestCase(GossipFlaw.FutureSlot, MessageValidity.Ignored)]
    [TestCase(GossipFlaw.StaleEpoch, MessageValidity.Ignored)]
    [TestCase(GossipFlaw.TargetEpoch, MessageValidity.Rejected)]
    [TestCase(GossipFlaw.NotInCommittee, MessageValidity.Rejected)]
    [TestCase(GossipFlaw.Signature, MessageValidity.Rejected)]
    [TestCase(GossipFlaw.TargetNotAncestor, MessageValidity.Rejected)]
    [TestCase(GossipFlaw.NotFinalizedDescendant, MessageValidity.Ignored)]
    [TestCase(GossipFlaw.UnjoinedSubnet, MessageValidity.Ignored)]
    // An attester outside the head's committee may be in the committee of a chain with another shuffling, which the head cannot check.
    [TestCase(GossipFlaw.OtherShuffling, MessageValidity.Ignored)]
    public async Task Gossip_attestation_on_a_joined_subnet_gets_the_verdict_of_the_rule_it_breaks_and_only_an_accepted_one_is_voted(GossipFlaw flaw, MessageValidity expected)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        int[] committee = CommitteeCache.Build(state, HeadEpoch).GetBeaconCommittee(HeadSlot, 0).ToArray();
        ulong subnet = HeadSlot % Presets.SlotsPerEpoch;
        // The slot's subnet, the next one, and the subnet of the slot after that, for the future-slot case.
        node.Gossip.SetAttestationSubnets(Attnets.None.With(subnet).With(subnet + 1).With(subnet + 2));
        node.Orchestrator.RouteGossipEvents();
        AttestationData data = await node.Api.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
        SingleAttestation attestation = new() { CommitteeIndex = 0, AttesterIndex = (ulong)committee[1], Data = data };
        switch (flaw)
        {
            case GossipFlaw.AlreadySeen:
                AttestationData boundaryVote = await node.Api.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
                boundaryVote.BeaconBlockRoot = BoundaryRoot;
                await Deliver(node, subnet, new SingleAttestation { CommitteeIndex = 0, AttesterIndex = attestation.AttesterIndex, Data = boundaryVote, Signature = Sign(state, committee[1], boundaryVote) });
                break;
            case GossipFlaw.NonZeroIndex: data.Index = 1; break;
            case GossipFlaw.UnknownBlock: data.BeaconBlockRoot = Keccak.Compute("unknown block"); break;
            case GossipFlaw.FailedBlock: data.BeaconBlockRoot = Keccak.Compute("failed block"); node.FailedBlocks.Add(data.BeaconBlockRoot, HeadSlot); break;
            case GossipFlaw.CommitteeIndex: attestation.CommitteeIndex = 1; break;
            case GossipFlaw.FutureSlot: data.Slot += 2; break;
            case GossipFlaw.StaleEpoch: node.Clock.Add(TimeSpan.FromSeconds(2 * Presets.SlotsPerEpoch * node.Spec.SecondsPerSlot)); break;
            case GossipFlaw.TargetEpoch: data.Target!.Epoch -= 1; break;
            case GossipFlaw.NotInCommittee: attestation.AttesterIndex = (ulong)Enumerable.Range(0, ValidatorCount).First(index => !committee.Contains(index)); break;
            case GossipFlaw.OtherShuffling:
                attestation.AttesterIndex = (ulong)Enumerable.Range(0, ValidatorCount).First(index => !committee.Contains(index));
                data.BeaconBlockRoot = data.Target!.Root = OtherShufflingRoot;
                break;
            case GossipFlaw.TargetNotAncestor: data.BeaconBlockRoot = SiblingRoot; break;
            case GossipFlaw.NotFinalizedDescendant: data.BeaconBlockRoot = data.Target!.Root = OrphanRoot; break;
        }
        attestation.Signature = Sign(state, flaw == GossipFlaw.Signature ? committee[0] : (int)attestation.AttesterIndex, data);
        int queuedBefore = node.Orchestrator.QueuedVoteCount;

        MessageValidity validity = await Deliver(node, flaw switch { GossipFlaw.WrongSubnet => subnet + 1, GossipFlaw.UnjoinedSubnet => subnet + 3, _ => data.Slot % Presets.SlotsPerEpoch }, attestation);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(expected));
        Assert.That(node.Orchestrator.QueuedVoteCount - queuedBefore, Is.EqualTo(expected == MessageValidity.Accepted ? 1 : 0), "an accepted vote waits for fork choice on the worker");
    }

    [Test]
    public async Task Attestation_data_refuses_a_consensus_head_more_than_an_epoch_behind()
    {
        ulong headSlot = EpochStart - 4;
        using ValidatorNode node = new(Presets.FarFutureEpoch, EpochStart + 30, AttestationTimeMs);
        node.Heads.Current = Head(HeadState(headSlot), ParentRoot, executionInSync: true);

        Assert.That(await Refusal(() => node.Api.ProduceAttestationData(EpochStart + 30, 0, CancellationToken.None).AsTask()), Is.EqualTo(BeaconNodeApiError.NotReady));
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

        IReadOnlyList<SubmissionFailure> failures = await node.Api.SubmitAttestations([attestation], CancellationToken.None);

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

        IReadOnlyList<SubmissionFailure> first = await node.Api.SubmitAttestations([attestation, attestation, otherVote, malformedVote], CancellationToken.None);
        IReadOnlyList<SubmissionFailure> retry = await node.Api.SubmitAttestations([attestation], CancellationToken.None);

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

        IReadOnlyList<SubmissionFailure> failures = await node.Api.SubmitAttestations([attestation], CancellationToken.None);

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

        Assert.That(await Refusal(() => node.Api.SubmitAttestations(batch, CancellationToken.None).AsTask()), Is.EqualTo(BeaconNodeApiError.InvalidRequest));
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
        Task<IReadOnlyList<SubmissionFailure>> first = Task.Run(async () => await node.Api.SubmitAttestations([attestation], CancellationToken.None));
        BeaconNodeApiError? concurrent;
        try
        {
            Assert.That(verifying.Wait(TimeSpan.FromSeconds(10)), Is.True);
            concurrent = await Refusal(() => node.Api.SubmitAttestations([attestation], CancellationToken.None).AsTask());
        }
        finally
        {
            release.Set();
        }
        IReadOnlyList<SubmissionFailure> accepted = await first;
        IReadOnlyList<SubmissionFailure> retry = await node.Api.SubmitAttestations([attestation], CancellationToken.None);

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
        Assert.That(await node.Api.SubmitAttestations([attestation], CancellationToken.None), Is.Empty);
        node.Clock.Add(TimeSpan.FromSeconds(2 * Presets.SlotsPerEpoch * node.Spec.SecondsPerSlot));

        IReadOnlyList<SubmissionFailure> stale = await node.Api.SubmitAttestations([attestation], CancellationToken.None);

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

        IReadOnlyList<SubmissionFailure> failures = await node.Api.SubmitAttestations([attestation], CancellationToken.None);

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

        IReadOnlyList<SubmissionFailure> failures = await node.Api.SubmitAttestations([attestation], CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(failures.Count, Is.EqualTo(trusted ? 0 : 1));
        Assert.That(node.Published.Count, Is.EqualTo(trusted ? 1 : 0));
    }

    private static async Task<SingleAttestation> SignedAttestation(ValidatorNode node, BeaconStateFulu state)
    {
        int validator = CommitteeCache.Build(state, state.GetCurrentEpoch()).GetBeaconCommittee(state.Slot, 0)[0];
        AttestationData data = await node.Api.ProduceAttestationData(state.Slot, 0, CancellationToken.None);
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

    [Test]
    public async Task Members_of_later_duties_refuse_as_not_supported()
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        IBeaconNodeValidatorApi api = node.Api;
        Func<Task>[] calls =
        [
            () => api.SubscribeToBeaconCommittees([], CancellationToken.None).AsTask(),
            () => api.GetAggregateAttestation(HeadSlot, HeadRoot, 0, CancellationToken.None).AsTask(),
            () => api.SubmitAggregateAndProofs([], CancellationToken.None).AsTask(),
            () => api.PrepareBeaconProposers([], CancellationToken.None).AsTask(),
            () => api.ProduceBlock(HeadSlot, default, HeadRoot, CancellationToken.None).AsTask(),
            () => api.PublishBlock(new SignedBlockContents(new SignedBeaconBlock(), [], []), CancellationToken.None).AsTask(),
            () => api.SubscribeToSyncCommittees([], CancellationToken.None).AsTask(),
            () => api.SubmitSyncCommitteeMessages([], CancellationToken.None).AsTask(),
            () => api.ProduceSyncCommitteeContribution(HeadSlot, 0, HeadRoot, CancellationToken.None).AsTask(),
            () => api.SubmitContributionAndProofs([], CancellationToken.None).AsTask(),
        ];

        BeaconNodeApiError?[] refusals = new BeaconNodeApiError?[calls.Length];
        for (int i = 0; i < calls.Length; i++) refusals[i] = await Refusal(calls[i]);

        Assert.That(refusals, Is.All.EqualTo(BeaconNodeApiError.NotSupported));
    }

    /// <summary>The post-state of a head block at <paramref name="slot"/>, on a chain with <see cref="ParentRoot"/> just before the head epoch and <see cref="BoundaryRoot"/> at its first slot.</summary>
    private static BeaconStateFulu HeadState(ulong slot)
    {
        BeaconStateFulu state = GloasTestFixtures.CreateFuluState(ValidatorCount);
        Validator[] validators = state.Validators!;
        GloasTestFixtures.InstallValidatorKeys(validators, ValidatorCount);
        state.Slot = slot;
        for (ulong past = slot - Presets.SlotsPerHistoricalRoot; past < slot; past++)
            state.BlockRoots![(int)(past % Presets.SlotsPerHistoricalRoot)] = BlockRootAt(past);
        state.ProposerLookahead = [.. Enumerable.Range(0, (int)Presets.ProposerLookaheadSlots).Select(static slotOffset => (ulong)(ValidatorCount - 1 - slotOffset))];
        state.CurrentJustifiedCheckpoint = new Checkpoint { Epoch = Finalized.Epoch, Root = Finalized.Root };
        state.CurrentSyncCommittee = Committee(static position => position % 3);
        state.NextSyncCommittee = Committee(static position => 3 + position % 2);
        return state;

        SyncCommittee Committee(Func<int, int> member) => new()
        {
            Pubkeys = [.. Enumerable.Range(0, Presets.SyncCommitteeSize).Select(position => validators[member(position)].Pubkey)],
            AggregatePubkey = GloasTestFixtures.Pubkey(0x60),
        };
    }

    private static Hash256 BlockRootAt(ulong slot) => slot >= EpochStart ? BoundaryRoot : slot == EpochStart - 1 ? ParentRoot : Keccak.Compute(slot.ToString());

    /// <summary>beacon-APIs: <c>get_block_root_at_slot(state, compute_start_slot_at_epoch(epoch - 1) - 1)</c>.</summary>
    private static Hash256 DependentRoot(ulong epoch) => BlockRootAt(BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch - 1) - 1);

    private static HeadSnapshot Head(BeaconStateFulu state, Hash256 root, bool executionInSync) =>
        new(new StatusMessageV2 { ForkDigest = [], HeadRoot = root, HeadSlot = state.Slot, FinalizedRoot = Finalized.Root, FinalizedEpoch = Finalized.Epoch }, null, Finalized.Root, executionInSync)
        {
            State = new ForkedBeaconState.OfFulu(state),
            ForkChoice = new ForkChoiceSnapshot(Finalized, Finalized, Hash256.Zero, Nodes),
        };

    private static ForkChoiceSnapshotNode Node(ulong slot, Hash256 root, Hash256? parent) => new(slot, root, parent, 0, 0, 0, ExecutionStatus.Valid, Keccak.Zero);

    private static BlsSignature Sign(BeaconStateFulu state, int validatorIndex, AttestationData data) =>
        GloasTestFixtures.Sign(GloasTestFixtures.ValidatorKey(validatorIndex),
            Domains.ComputeSigningRoot(SszRoots.HashTreeRoot(data), state.GetDomain(DomainType.BeaconAttester, data.Target!.Epoch)));

    private static async Task<MessageValidity> Deliver(ValidatorNode node, ulong subnet, SingleAttestation attestation)
    {
        TaskCompletionSource<MessageValidity> given = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GossipVerdict verdict = new(given.TrySetResult, null);
        MessageValidity checkedNow = node.Gossip.Handle(GossipTopics.BeaconAttestationTopicNames[subnet], gloasTopic: false, Snappy.CompressToArray(SingleAttestation.Encode(attestation)), verdict);
        if (!verdict.IsHandedOff) verdict.Complete(checkedNow);
        return await given.Task;
    }

    private static async Task<BeaconNodeApiError?> Refusal(Func<Task> call)
    {
        try
        {
            await call();
            return null;
        }
        catch (BeaconNodeApiException e)
        {
            return e.Error;
        }
    }

    /// <summary>The validator API as the container wires it, on a wall clock at <paramref name="millisecondsIntoSlot"/> into <paramref name="wallSlot"/>, recording what it publishes.</summary>
    private sealed class ValidatorNode : IDisposable, IGossipPublisher
    {
        private readonly IContainer _container;

        public ValidatorNode(ulong gloasForkEpoch, ulong wallSlot, long millisecondsIntoSlot, ISignatureVerifier? signatureVerifier = null)
        {
            BeaconChainSpec spec = BeaconChainSpec.Mainnet with { GloasForkEpoch = gloasForkEpoch, SignatureVerifier = signatureVerifier ?? BlsSignatureVerifier.Instance };
            Clock = new(DateTimeOffset.FromUnixTimeMilliseconds((long)(spec.GenesisTime + wallSlot * spec.SecondsPerSlot) * 1000 + millisecondsIntoSlot).UtcDateTime);
            _container = BeaconChainTestContainer.Builder()
                .AddSingleton(spec)
                .AddSingleton<ITimestamper>(Clock)
                .AddSingleton<IGossipPublisher>(this)
                .Build();
            Api = _container.Resolve<IBeaconNodeValidatorApi>();
        }

        public IBeaconNodeValidatorApi Api { get; }
        public ManualTimestamper Clock { get; }
        public List<(string Topic, byte[] Message)> Published { get; } = [];
        public BeaconChainSpec Spec => _container.Resolve<BeaconChainSpec>();
        public HeadSnapshotHolder Heads => _container.Resolve<HeadSnapshotHolder>();
        public BeaconSyncOrchestrator Orchestrator => _container.Resolve<BeaconSyncOrchestrator>();
        public GossipRouter Gossip => _container.Resolve<GossipRouter>();
        public FailedBlockRoots FailedBlocks => _container.Resolve<FailedBlockRoots>();

        void IGossipPublisher.Publish(string topicId, byte[] data) => Published.Add((topicId, data));

        public void Dispose() => _container.Dispose();
    }
}
