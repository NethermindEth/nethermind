// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Test.ValidatorApi;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using static Nethermind.BeaconChain.Test.ValidatorApi.ValidatorApiChain;

namespace Nethermind.BeaconChain.Test.Attestations;

public class SingleAttestationValidatorTests
{
    public enum GossipFlaw { None, AlreadySeen, NonZeroIndex, UnknownBlock, FailedBlock, CommitteeIndex, WrongSubnet, FutureSlot, StaleEpoch, TargetEpoch, NotInCommittee, Signature, TargetNotAncestor, NotFinalizedDescendant, UnjoinedSubnet, OtherShuffling }

    // gloas/p2p-interface.md verify_attestation_payload_status, for a vote one slot after its block unless the lag is 0.
    [TestCase(1UL, 1UL, true, true, false, MessageValidity.Accepted, TestName = "Vote for a valid payload")]
    [TestCase(2UL, 1UL, true, true, false, MessageValidity.Rejected, TestName = "Vote with an index that is no payload status")]
    [TestCase(1UL, 0UL, true, true, false, MessageValidity.Rejected, TestName = "Vote for the payload of a block of its own slot")]
    [TestCase(1UL, 1UL, false, false, true, MessageValidity.Rejected, TestName = "Vote for an invalid payload")]
    [TestCase(1UL, 1UL, false, true, false, MessageValidity.Ignored, TestName = "Vote for a payload not seen")]
    [TestCase(1UL, 1UL, true, false, false, MessageValidity.Ignored, TestName = "Vote for an optimistic payload")]
    public async Task Gloas_gossip_attestation_gets_the_verdict_of_the_payload_it_votes_for(ulong index, ulong lag, bool held, bool valid, bool invalid, MessageValidity expected)
    {
        ulong slot = HeadSlot + lag;
        using ValidatorNode node = new(HeadEpoch, slot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = GloasHead(state, full: held, block => block with { PayloadHeld = held, PayloadValid = valid, PayloadInvalid = invalid });
        int validator = CommitteeCache.Build(state, HeadEpoch).GetBeaconCommittee(slot, 0)[0];
        ulong subnet = slot % Presets.SlotsPerEpoch;
        node.Gossip.JoinTopic(GossipTopics.BeaconAttestationTopicNames[subnet], node.AttestationHandler);
        AttestationData data = await node.Attester.ProduceAttestationData(slot, 0, CancellationToken.None);
        data.Index = index;

        MessageValidity validity = await Deliver(node, subnet, new SingleAttestation { CommitteeIndex = 0, AttesterIndex = (ulong)validator, Data = data, Signature = Sign(node.Spec, validator, data) });

        Assert.That(validity, Is.EqualTo(expected));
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
    public async Task Gossip_attestation_on_a_joined_subnet_gets_the_verdict_of_the_rule_it_breaks_and_only_an_accepted_one_is_voted_and_pooled(GossipFlaw flaw, MessageValidity expected)
    {
        using ValidatorNode node = new(Presets.FarFutureEpoch, HeadSlot, AttestationTimeMs);
        BeaconStateFulu state = HeadState(HeadSlot);
        node.Heads.Current = Head(state, HeadRoot, executionInSync: true);
        int[] committee = CommitteeCache.Build(state, HeadEpoch).GetBeaconCommittee(HeadSlot, 0).ToArray();
        ulong subnet = HeadSlot % Presets.SlotsPerEpoch;
        // The slot's subnet, the next one, and the subnet of the slot after that, for the future-slot case.
        for (ulong offset = 0; offset <= 2; offset++) node.Gossip.JoinTopic(GossipTopics.BeaconAttestationTopicNames[subnet + offset], node.AttestationHandler);
        node.GossipConsumer.Target = node.Orchestrator;
        node.GossipSeen.RequiresPtc = true;
        AttestationData data = await node.Attester.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
        SingleAttestation attestation = new() { CommitteeIndex = 0, AttesterIndex = (ulong)committee[1], Data = data };
        switch (flaw)
        {
            case GossipFlaw.AlreadySeen:
                AttestationData boundaryVote = await node.Attester.ProduceAttestationData(HeadSlot, 0, CancellationToken.None);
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

        bool accepted = expected == MessageValidity.Accepted;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(expected));
        Assert.That(node.Orchestrator.QueuedVoteCount - queuedBefore, Is.EqualTo(accepted ? 1 : 0), "an accepted vote waits for fork choice on the worker");
        Assert.That(node.Pool.GetAggregate(data.Slot, SszRoots.HashTreeRoot(data), attestation.CommitteeIndex)?.AggregationBits, accepted ? Is.EqualTo(new BitArray(committee.Length) { [1] = true }) : Is.Null);
    }
}
