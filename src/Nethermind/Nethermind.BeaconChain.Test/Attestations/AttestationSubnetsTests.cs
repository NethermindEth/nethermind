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
        Assert.That(Enumerable.Range(0, (int)GossipTopics.AttestationSubnetCount).Where(subnet => gossip.IsAttestationSubnetJoined((ulong)subnet)),
            Is.EqualTo(Enumerable.Range(0, (int)GossipTopics.AttestationSubnetCount).Where(subnet => expected.Contains((ulong)subnet))));
        Assert.That(metadata.Current.Attnets, Is.EqualTo(expected.ToBitArray()));
        Assert.That(metadata.Current.SeqNumber, Is.EqualTo(gloas ? startSequence : startSequence + 1), "an unchanged set is not advertised again");
        Assert.That(discovery.LocalNodeRecord.GetObj<Attnets>("attnets"), Is.EqualTo(gloas ? null : expected));
        Assert.That(container.Resolve<HeadSnapshotHolder>().CaptureState, Is.EqualTo(!gloas), "attestations on a joined subnet are checked against the head state");
    }
}
