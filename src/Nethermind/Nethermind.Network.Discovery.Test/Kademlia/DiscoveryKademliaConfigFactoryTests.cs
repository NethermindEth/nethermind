// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Kademlia;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Kademlia;

public class DiscoveryKademliaConfigFactoryTests
{
    [Test]
    public void Create_ShouldUseProvidedCurrentNode()
    {
        Node currentNode = new(TestItem.PublicKeyA, "192.0.2.10", 30304, true);

        KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(
            currentNode,
            [],
            new DiscoveryConfig());

        Assert.That(config.CurrentNodeId, Is.SameAs(currentNode));
        Assert.That(config.CurrentNodeId.Address, Is.EqualTo(currentNode.Address));
    }

    [Test]
    public void Create_ShouldMergeEnrStateWhenRoutingEntryIsRefreshed()
    {
        Node currentNode = new(TestItem.PublicKeyA, "192.0.2.10", 30304, true);
        Node existing = new(TestItem.PublicKeyB, "192.0.2.11", 30304);
        Node incoming = new(TestItem.PublicKeyB, "192.0.2.12", 30304);
        existing.ObserveEnrSequence(7);
        incoming.ObserveEnrSequence(8);
        KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(
            currentNode,
            [],
            new DiscoveryConfig());

        incoming = config.MergeOnRefresh!(incoming, existing);
        incoming.TryRequestEnrSequence(9);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(incoming.HighestObservedEnrSequence, Is.EqualTo(8));
            Assert.That(existing.HighestObservedEnrSequence, Is.EqualTo(8));
            Assert.That(existing.RequestingEnrSequence, Is.EqualTo(9));
        }
    }

    [TestCase(true, null, ExpectedResult = true)]
    [TestCase(false, null, ExpectedResult = false)]
    [TestCase(null, null, ExpectedResult = null)]
    [TestCase(true, false, ExpectedResult = false)]
    [TestCase(true, null, "192.0.2.12", 30304, ExpectedResult = null)]
    [TestCase(true, null, "192.0.2.11", 30305, ExpectedResult = null)]
    public bool? Create_ShouldKeepValidatedProtocolWhenRoutingEntryIsRefreshed(bool? existingValidated, bool? incomingValidated, string incomingHost = "192.0.2.11", int incomingPort = 30304)
    {
        Node currentNode = new(TestItem.PublicKeyA, "192.0.2.10", 30304, true);
        Node existing = new(TestItem.PublicKeyB, "192.0.2.11", 30304) { ValidatedProtocol = existingValidated };
        Node incoming = new(TestItem.PublicKeyB, incomingHost, incomingPort) { ValidatedProtocol = incomingValidated };
        KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(
            currentNode,
            [],
            new DiscoveryConfig());

        return config.MergeOnRefresh!(incoming, existing).ValidatedProtocol;
    }

    [TestCase("192.0.2.11", 30304, 0, 30303)]
    [TestCase("192.0.2.11", 30304, 30305, 30305)]
    [TestCase("192.0.2.12", 30304, 0, 0)]
    [TestCase("192.0.2.11", 30305, 0, 0)]
    public void Create_ShouldPreserveKnownTcpEndpoint_WhenDiscoveryOnlyNodeMergesFromSameEndpoint(
        string incomingHost,
        int incomingDiscoveryPort,
        int incomingTcpPort,
        int expectedTcpPort)
    {
        Node currentNode = new(TestItem.PublicKeyA, "192.0.2.10", 30304, true);
        IPAddress existingAddress = IPAddress.Parse("192.0.2.11");
        Node existing = new(TestItem.PublicKeyB, new IPEndPoint(existingAddress, 30303), 30304);
        IPAddress incomingAddress = IPAddress.Parse(incomingHost);
        Node incoming = incomingTcpPort == 0
            ? Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, new IPEndPoint(incomingAddress, incomingDiscoveryPort))
            : new Node(TestItem.PublicKeyB, new IPEndPoint(incomingAddress, incomingTcpPort), incomingDiscoveryPort);
        KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(currentNode, [], new DiscoveryConfig());

        Node merged = config.MergeOnRefresh!(incoming, existing);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged.Port, Is.EqualTo(expectedTcpPort));
            Assert.That(merged.Address, Is.EqualTo(new IPEndPoint(incomingAddress, expectedTcpPort)));
            Assert.That(merged.DiscoveryPort, Is.EqualTo(incomingDiscoveryPort));
        }
    }

    [Test]
    public void Create_ShouldPreserveKnownTcpEndpoint_WhenSameLinkLocalEndpointHasSameScope()
    {
        Node currentNode = new(TestItem.PublicKeyA, "192.0.2.10", 30304, true);
        Node existing = new(TestItem.PublicKeyB, new IPEndPoint(IPAddress.Parse("fe80::2%3"), 30303), 30304)
        {
            ValidatedProtocol = true
        };
        Node incoming = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, new IPEndPoint(IPAddress.Parse("fe80::2%3"), 30304));
        KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(currentNode, [], new DiscoveryConfig());

        Node merged = config.MergeOnRefresh!(incoming, existing);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged.Port, Is.EqualTo(30303));
            Assert.That(merged.ValidatedProtocol, Is.True);
        }
    }

    [Test]
    public void Create_ShouldNotMergeLinkLocalEndpoints_WhenScopesDiffer()
    {
        IPAddress existingAddress = IPAddress.Parse("fe80::2%3");
        IPAddress incomingAddress = IPAddress.Parse("fe80::2%4");
        Node currentNode = new(TestItem.PublicKeyA, "192.0.2.10", 30304, true);
        Node existing = new(TestItem.PublicKeyB, new IPEndPoint(existingAddress, 30303), 30304)
        {
            ValidatedProtocol = true
        };
        Node incoming = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, new IPEndPoint(incomingAddress, 30304));
        KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(currentNode, [], new DiscoveryConfig());

        Node merged = config.MergeOnRefresh!(incoming, existing);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.IsSameEndpoint(existing, existing), Is.True);
            Assert.That(config.IsSameEndpoint(existing, incoming), Is.False);
            Assert.That(merged.Port, Is.Zero);
            Assert.That(merged.ValidatedProtocol, Is.Null);
        }
    }

    [Test]
    public void Create_ShouldNotPreserveKnownTcpEndpoint_WhenNewerVerifiedEnrOmitsTcp([Values] bool sharedEnrState)
    {
        IPAddress address = IPAddress.Parse("192.0.2.11");
        NodeRecord newerRecord = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            address,
            tcpPort: null,
            udpPort: 30304,
            enrSequence: 2);
        Node currentNode = new(TestItem.PublicKeyA, "192.0.2.10", 30304, true);
        Node existing = new(TestItem.PublicKeyB, new IPEndPoint(address, 30303), 30304);
        existing.SetVerifiedEnr(TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            address,
            tcpPort: 30303,
            udpPort: 30304,
            enrSequence: 1));
        Node incoming = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, new IPEndPoint(address, 30304));
        if (sharedEnrState)
        {
            // The adapters share the routing entry's ENR state before admission, then store the refreshed record on it.
            incoming.MergeEnrStateFrom(existing);
        }
        incoming.SetVerifiedEnr(newerRecord);
        if (sharedEnrState)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(incoming.Enr, Is.SameAs(newerRecord));
                Assert.That(existing.Enr, Is.SameAs(newerRecord));
            }
        }
        KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(currentNode, [], new DiscoveryConfig());

        Node merged = config.MergeOnRefresh!(incoming, existing);

        Assert.That(merged.Port, Is.Zero);
    }

    [Test]
    public void Create_ShouldPreserveKnownTcpEndpoint_WhenDiscoveryOnlyNodeSharesVerifiedEnrWithTcp()
    {
        IPAddress address = IPAddress.Parse("192.0.2.11");
        Node currentNode = new(TestItem.PublicKeyA, "192.0.2.10", 30304, true);
        Node existing = new(TestItem.PublicKeyB, new IPEndPoint(address, 30303), 30304);
        existing.SetVerifiedEnr(TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            address,
            tcpPort: 30303,
            udpPort: 30304,
            enrSequence: 1));
        Node incoming = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, new IPEndPoint(address, 30304));
        incoming.MergeEnrStateFrom(existing);
        KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(currentNode, [], new DiscoveryConfig());

        Node merged = config.MergeOnRefresh!(incoming, existing);

        Assert.That(merged.Port, Is.EqualTo(30303));
    }

    [Test]
    public void RoutingTableRefresh_ShouldRetainNewerVerifiedEnrState()
    {
        Node currentNode = new(TestItem.PublicKeyA, "192.0.2.10", 30304, true);
        NodeRecord newerRecord = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            IPAddress.Parse("192.0.2.11"),
            tcpPort: 30304,
            udpPort: 30303,
            enrSequence: 12);
        Node existing = new(TestItem.PublicKeyB, "192.0.2.11", 30304);
        existing.SetVerifiedEnr(newerRecord);
        NodeRecord staleRecord = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            IPAddress.Parse("192.0.2.12"),
            tcpPort: 30304,
            udpPort: 30303,
            enrSequence: 11);
        Node incoming = new(TestItem.PublicKeyB, "192.0.2.12", 30304);
        incoming.SetVerifiedEnr(staleRecord);
        KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(
            currentNode,
            [],
            new DiscoveryConfig());
        KBucketTree<Node, ValueHash256> tree = new(
            config,
            new FromKeyNodeHashProvider<PublicKey, Node, ValueHash256>(new PublicKeyKeyOperator()),
            ValueHash256KademliaDistance.Instance);
        tree.TryAddOrRefresh(existing.Id.Hash, existing, out _);

        tree.TryAddOrRefresh(incoming.Id.Hash, incoming, out _);

        Assert.That(tree.TryGet(incoming.Id.Hash.ValueHash256, out Node? storedNode), Is.True);
        Node stored = storedNode!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored, Is.SameAs(incoming));
            Assert.That(stored.Enr, Is.SameAs(newerRecord));
            Assert.That(stored.IsVerifiedEnr(newerRecord), Is.True);
            Assert.That(stored.HighestObservedEnrSequence, Is.EqualTo(newerRecord.EnrSequence));
        }
    }
}
