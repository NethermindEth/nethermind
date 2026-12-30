// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using static Nethermind.BeaconChain.Test.ValidatorApi.ValidatorApiChain;

namespace Nethermind.BeaconChain.Test.ValidatorApi.ProposerDuties;

public class ProposerApiTests
{
    [Test]
    public async Task Proposer_duties_read_the_lookahead_of_the_requested_epoch([Values(0UL, 1UL)] ulong epochsAhead, [Values] bool gloasHead)
    {
        using ValidatorNode node = new(gloasHead ? HeadEpoch : Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true, gloasHead);
        ulong epoch = HeadEpoch + epochsAhead;

        DutiesResult<ProposerDuty> result = await node.Proposer.GetProposerDuties(epoch, CancellationToken.None);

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
}
