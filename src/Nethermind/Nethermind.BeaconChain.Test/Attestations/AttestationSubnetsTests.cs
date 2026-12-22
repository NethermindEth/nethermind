// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Autofac;
using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;
using NSubstitute;

namespace Nethermind.BeaconChain.Test.Attestations;

public class AttestationSubnetsTests
{
    // Expected values come from an independent transcription of the phase0 pyspec compute_subscribed_subnets.
    [TestCase("0x0000000000000000000000000000000000000000000000000000000000000000", 0UL, "0x0006000000000000")]
    [TestCase("0x1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef", 400000UL, "0x0000000000000300")]
    // A node offset of 255 moves the subscription period boundary to epoch 1, and one of 128 to epoch 128.
    [TestCase("0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff", 0UL, "0x0600000000000000")]
    [TestCase("0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff", 1UL, "0x0180000000000000")]
    [TestCase("0xfc00000000000000000000000000000000000000000000000000000000000080", 127UL, "0x0600000000000000")]
    [TestCase("0xfc00000000000000000000000000000000000000000000000000000000000080", 128UL, "0x0180000000000000")]
    public void Subscribed_subnets_are_those_of_compute_subscribed_subnets(string nodeId, ulong epoch, string expected) =>
        Assert.That(AttestationSubnets.ComputeSubscribedSubnets(new Hash256(nodeId), epoch).ToString(), Is.EqualTo(expected));

    [Test]
    public async Task Update_joins_and_advertises_the_long_lived_subnets_of_the_node_id_once_it_is_known_and_none_from_gloas_on([Values] bool gloas)
    {
        ulong epoch = BeaconChainSpec.Mainnet.FuluForkEpoch + 10;
        ulong slot = BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch);
        await using IContainer container = BeaconChainTestContainer.Builder()
            .AddSingleton(BeaconChainSpec.Mainnet with { GloasForkEpoch = gloas ? epoch : Presets.FarFutureEpoch })
            .Build();
        AttestationSubnets subnets = container.Resolve<AttestationSubnets>();
        BeaconDiscovery discovery = container.Resolve<BeaconDiscovery>();
        LocalMetadataSource metadata = container.Resolve<LocalMetadataSource>();
        GossipRouter gossip = container.Resolve<GossipRouter>();
        ulong startSequence = metadata.Current.SeqNumber;

        subnets.Update(slot);
        Assert.That(metadata.Current.SeqNumber, Is.EqualTo(startSequence), "nothing is joined before the node id is loaded");

        discovery.CreateDiscv5Services(IPAddress.Loopback);
        subnets.Update(slot);
        subnets.Update(slot + 1);
        metadata.SetAttnets(gloas ? Attnets.None : AttestationSubnets.ComputeSubscribedSubnets(discovery.LocalCustody.NodeId, epoch));

        Attnets expected = gloas ? Attnets.None : AttestationSubnets.ComputeSubscribedSubnets(discovery.LocalCustody.NodeId, epoch);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(GossipTopics.BeaconAttestationTopicNames.Where(gossip.IsTopicJoined),
            Is.EqualTo(GossipTopics.BeaconAttestationTopicNames.Where((_, subnet) => expected.Contains((ulong)subnet))));
        Assert.That(metadata.Current.Attnets, Is.EqualTo(expected.ToBitArray()));
        Assert.That(metadata.Current.SeqNumber, Is.EqualTo(gloas ? startSequence : startSequence + 1), "an unchanged set is not advertised again");
        Assert.That(discovery.LocalNodeRecord.GetObj<Attnets>("attnets"), Is.EqualTo(gloas ? null : expected));
        Assert.That(container.Resolve<HeadSnapshotHolder>().CaptureState, Is.EqualTo(!gloas), "attestations on a joined subnet are checked against the head state");
    }

    // A failure leaves the topic joined on one digest and not on the other, whichever of the two was asked for.
    [Test]
    public async Task A_subnet_change_that_throws_is_completed_by_the_next_call([Values] bool failsToLeave, [Values] bool stillWanted)
    {
        const ulong slot = 13_410_304;
        const ulong subnet = 3;
        string name = GossipTopics.BeaconAttestationTopicNames[subnet];
        List<FailingTopic> topics = [];
        bool fails = false;
        await using IContainer container = BeaconChainTestContainer.Builder().AddSingleton(BeaconChainSpec.Mainnet).AddSingleton<IBeaconP2P>(new StubBeaconP2P(Create)).Build();
        AttestationSubnets subnets = container.Resolve<AttestationSubnets>();
        GossipRouter gossip = container.Resolve<GossipRouter>();
        gossip.SubscribeDigest(ForkDigest.Compute(BeaconChainSpec.Mainnet, 412_672));
        gossip.SubscribeDigest(ForkDigest.Compute(BeaconChainSpec.Mainnet, 419_072));

        subnets.Add(subnet, slot);
        if (failsToLeave) subnets.JoinAggregations(slot);
        fails = true;
        Assert.That(() => subnets.JoinAggregations(failsToLeave ? slot + 1 : slot), Throws.InvalidOperationException);
        fails = false;
        if (stillWanted) subnets.Add(subnet, slot + 1);
        subnets.JoinAggregations(slot + 1);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(topics.Count(static topic => topic.IsSubscribed), Is.EqualTo(stillWanted ? 2 : 0));
        Assert.That(gossip.IsTopicJoined(name), Is.EqualTo(stillWanted));

        ITopic Create(string id)
        {
            if (!id.Contains(name)) return Substitute.For<ITopic>();
            // Only the second digest's topic fails.
            bool isSecond = topics.Count == 1;
            FailingTopic topic = new(() => fails && isSecond);
            topics.Add(topic);
            return topic;
        }
    }

    private sealed class FailingTopic(Func<bool> fails) : ITopic
    {
        public bool IsSubscribed { get; private set; }
        public event Action<PeerId, byte[]>? OnMessage { add { } remove { } }
        public void Publish(byte[] value) { }
        public void Subscribe() => Set(true);
        public void Unsubscribe() => Set(false);

        private void Set(bool subscribed)
        {
            if (fails()) throw new InvalidOperationException();
            IsSubscribed = subscribed;
        }
    }
}
