// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.BeaconChain.Test.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.Core.Crypto;
using static Nethermind.BeaconChain.Test.ValidatorApi.ValidatorApiChain;

namespace Nethermind.BeaconChain.Test.ValidatorApi;

public class BeaconNodeValidatorApiTests
{
    public enum HeadKind { Synced, Optimistic, Gloas }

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
        BeaconNodeApiError? refusal = await Refusal(() => node.Attester.ProduceAttestationData(slot, 0, CancellationToken.None).AsTask());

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

        BeaconNodeApiError? dutiesWithoutState = await Refusal(() => node.Proposer.GetProposerDuties(HeadEpoch, CancellationToken.None).AsTask());

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(beforeHead.IsSyncing, Is.True);
        Assert.That(headRootBeforeHead, Is.EqualTo(BeaconNodeApiError.NotReady));
        Assert.That(capturedBefore, Is.False, "fixture: the REST API is off, so nothing captured head states");
        Assert.That(dutiesWithoutState, Is.EqualTo(BeaconNodeApiError.NotReady));
        Assert.That(node.Heads.CaptureState, Is.True);
    }

    [Test]
    public async Task Validators_are_found_by_public_key_in_registry_order([Values] bool gloasHead)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        Validator[] validators = state.Validators!;
        validators[5].Slashed = true;
        validators[5].ExitEpoch = HeadEpoch + 5;
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true, gloasHead);

        IReadOnlyList<ValidatorSummary> found = await node.Api.GetValidators(
            [validators[5].Pubkey, GloasTestFixtures.Pubkey(0xaa), validators[2].Pubkey, validators[5].Pubkey], CancellationToken.None);

        Assert.That(found, Is.EqualTo(new[]
        {
            new ValidatorSummary(validators[2].Pubkey, 2, 0, Presets.FarFutureEpoch, false),
            new ValidatorSummary(validators[5].Pubkey, 5, 0, HeadEpoch + 5, true),
        }));
    }

    private static IEnumerable<TestCaseData> Refusals()
    {
        ulong nextEpochStart = BeaconStateAccessors.ComputeStartSlotAtEpoch(HeadEpoch + 1);
        yield return Refused("Attester duties more than an epoch after the wall clock", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.Attester.GetAttesterDuties(HeadEpoch + 2, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Attester duties before the previous epoch of the head", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.Attester.GetAttesterDuties(HeadEpoch - 2, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Attester duties a lagging head cannot know", nextEpochStart, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.Attester.GetAttesterDuties(HeadEpoch + 2, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);
        yield return Refused("Proposer duties the lookahead dropped", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.Proposer.GetProposerDuties(HeadEpoch - 1, CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Proposer duties a lagging head cannot know", nextEpochStart, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.Proposer.GetProposerDuties(HeadEpoch + 2, CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);
        yield return Refused("Sync duties two periods ahead", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.SyncCommittee.GetSyncDuties((SyncPeriod + 2) * Presets.EpochsPerSyncCommitteePeriod, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Sync duties of a past period", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.SyncCommittee.GetSyncDuties((SyncPeriod - 1) * Presets.EpochsPerSyncCommitteePeriod, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Proposer duties of a Gloas epoch", HeadSlot, AttestationTimeMs, HeadEpoch + 1, HeadKind.Synced,
            node => node.Proposer.GetProposerDuties(HeadEpoch + 1, CancellationToken.None).AsTask(), BeaconNodeApiError.NotSupported);
        yield return Refused("Block on a Gloas head", HeadSlot + 1, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Gloas,
            node => node.Proposer.ProduceBlock(HeadSlot + 1, default, HeadRoot, CancellationToken.None).AsTask(), BeaconNodeApiError.NotSupported);
        yield return Refused("Attestation data more than an epoch ahead of the head", nextEpochStart + Presets.SlotsPerEpoch, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.Attester.ProduceAttestationData(nextEpochStart + Presets.SlotsPerEpoch, 0, CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);
        yield return Refused("Attestation data on an optimistic head", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Optimistic,
            node => node.Attester.ProduceAttestationData(HeadSlot, 0, CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);
        yield return Refused("Attestation data for a slot other than the current one", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.Attester.ProduceAttestationData(HeadSlot + 1, 0, CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Attestation data for a slot before the head", HeadSlot, GossipRouter.MaximumGossipClockDisparityMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.Attester.ProduceAttestationData(HeadSlot - 1, 0, CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Sync committee contribution of a subcommittee past the last", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.SyncCommittee.ProduceSyncCommitteeContribution(HeadSlot, SyncCommitteeContribution.SubnetCount, HeadRoot, CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Sync committee contribution for an optimistic block", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.SyncCommittee.ProduceSyncCommitteeContribution(HeadSlot, 0, OptimisticRoot, CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);
        yield return Refused("Sync committee contribution of no message held", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.SyncCommittee.ProduceSyncCommitteeContribution(HeadSlot, 0, HeadRoot, CancellationToken.None).AsTask(), BeaconNodeApiError.NotFound);
        yield return Refused("Block of a Gloas slot", HeadSlot + 1, AttestationTimeMs, HeadEpoch, HeadKind.Synced,
            node => node.Proposer.ProduceBlock(HeadSlot + 1, default, HeadRoot, CancellationToken.None).AsTask(), BeaconNodeApiError.NotSupported);
        yield return Refused("Block of a slot other than the current one", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.Proposer.ProduceBlock(HeadSlot + 2, default, HeadRoot, CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Block of the slot of the head", HeadSlot, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.Proposer.ProduceBlock(HeadSlot, default, HeadRoot, CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Block on an optimistic head", HeadSlot + 1, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Optimistic,
            node => node.Proposer.ProduceBlock(HeadSlot + 1, default, HeadRoot, CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);
        yield return Refused("Published block without a payload", HeadSlot + 1, AttestationTimeMs, Presets.FarFutureEpoch, HeadKind.Synced,
            node => node.Proposer.PublishBlock(new SignedBlockContents(new SignedBeaconBlock(), [], []), CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Published block of a Gloas slot", HeadSlot + 1, AttestationTimeMs, HeadEpoch, HeadKind.Synced,
            node => node.Proposer.PublishBlock(new SignedBlockContents(TestChain.CreateBlock(HeadSlot + 1, HeadRoot), [], []), CancellationToken.None).AsTask(), BeaconNodeApiError.NotSupported);
        yield return Refused("PTC duties of an epoch before Gloas", HeadSlot, AttestationTimeMs, HeadEpoch + 1, HeadKind.Synced,
            node => node.Ptc.GetPtcDuties(HeadEpoch, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("PTC duties of the fork epoch before its upgrade", HeadSlot, AttestationTimeMs, HeadEpoch + 1, HeadKind.Synced,
            node => node.Ptc.GetPtcDuties(HeadEpoch + 1, [0], CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);
        yield return Refused("Payload attestation data of a slot before Gloas", HeadSlot, AttestationTimeMs, HeadEpoch + 1, HeadKind.Synced,
            node => node.Ptc.ProducePayloadAttestationData(HeadSlot, CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Payload attestation data for a slot other than the current one", HeadSlot, AttestationTimeMs, HeadEpoch, HeadKind.Synced,
            node => node.Ptc.ProducePayloadAttestationData(HeadSlot - 1, CancellationToken.None).AsTask(), BeaconNodeApiError.InvalidRequest);
        yield return Refused("Payload attestation data on an optimistic head", HeadSlot, AttestationTimeMs, HeadEpoch, HeadKind.Optimistic,
            node => node.Ptc.ProducePayloadAttestationData(HeadSlot, CancellationToken.None).AsTask(), BeaconNodeApiError.NotReady);

        static TestCaseData Refused(string name, ulong wallSlot, long millisecondsIntoSlot, ulong gloasForkEpoch, HeadKind head, Func<ValidatorNode, Task> call, BeaconNodeApiError expected) =>
            new TestCaseData(wallSlot, millisecondsIntoSlot, gloasForkEpoch, head, call, expected).SetName(name);
    }

    [TestCaseSource(nameof(Refusals))]
    public async Task Calls_the_head_cannot_answer_are_refused(ulong wallSlot, long millisecondsIntoSlot, ulong gloasForkEpoch, HeadKind head, Func<ValidatorNode, Task> call, BeaconNodeApiError expected)
    {
        using ValidatorNode node = new(gloasForkEpoch, wallSlot, millisecondsIntoSlot);
        node.Heads.Current = head == HeadKind.Gloas
            ? Head(HeadState(HeadSlot), HeadRoot, executionInSync: true) with { State = new ForkedBeaconState.OfGloas(new BeaconStateGloas()) }
            : Head(HeadState(HeadSlot), HeadRoot, executionInSync: head == HeadKind.Synced);

        Assert.That(await Refusal(() => call(node)), Is.EqualTo(expected));
    }
}
