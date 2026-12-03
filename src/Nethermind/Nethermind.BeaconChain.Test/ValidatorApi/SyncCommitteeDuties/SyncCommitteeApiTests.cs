// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Test.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;
using static Nethermind.BeaconChain.Test.ValidatorApi.ValidatorApiChain;

namespace Nethermind.BeaconChain.Test.ValidatorApi.SyncCommitteeDuties;

public class SyncCommitteeApiTests
{
    [Test]
    public async Task Sync_duties_list_every_position_a_validator_holds_in_the_committee_of_the_period([Values] bool nextPeriod)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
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
}
