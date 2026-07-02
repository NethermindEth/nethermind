// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Discovery.Discv5.Kademlia.Handlers;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Discv5.Handlers;

public class TopicQueryResponseHandlerTests
{
    [Test]
    public async Task ShouldCollectAdvertisersAndAuxiliaryNodes()
    {
        Node receiver = new(TestItem.PublicKeyA, "127.0.0.1", 30303);
        NodeRecord advertiser = CreatePeerEnr(TestItem.PrivateKeyB, IPAddress.Loopback);
        NodeRecord auxiliaryNode = CreateDiscoveryEnr(TestItem.PrivateKeyC, IPAddress.Loopback);
        using Distances distances = CreateTopicDistancesFor(TestItem.PrivateKeyC);
        TopicQueryResponseHandler handler = CreateHandler(receiver, distances);

        using TopicNodesMsg topicNodes = new([1], 2, [advertiser]);
        using NodesMsg nodes = new([1], 2, [auxiliaryNode]);

        handler.Handle(topicNodes);
        handler.Handle(nodes);
        await handler.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Node[] advertisers = handler.GetAdvertisers();
        Node[] auxiliaryNodes = handler.GetAuxiliaryNodes();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(advertisers, Has.Length.EqualTo(1));
            Assert.That(advertisers[0].Id.Hash, Is.EqualTo(TestItem.PrivateKeyB.PublicKey.Hash));
            Assert.That(auxiliaryNodes, Has.Length.EqualTo(1));
            Assert.That(auxiliaryNodes[0].Id.Hash, Is.EqualTo(TestItem.PrivateKeyC.PublicKey.Hash));
        }
    }

    [Test]
    public async Task ShouldWaitForAdvertisersAfterAuxiliaryRecordLimitIsReached()
    {
        Node receiver = new(TestItem.PublicKeyA, "127.0.0.1", 30303);
        NodeRecord advertiser = CreatePeerEnr(TestItem.PrivateKeyB, IPAddress.Loopback);
        using Distances distances = CreateAllTopicDistances();
        TopicQueryResponseHandler handler = CreateHandler(receiver, distances);

        for (int i = 0; i < 4; i++)
        {
            using NodesMsg nodes = new([1], 5, CreateDiscoveryEnrs(i * 16, 16));

            handler.Handle(nodes);
        }

        Assert.That(handler.Task.IsCompleted, Is.False);

        using TopicNodesMsg topicNodes = new([1], 5, [advertiser]);

        handler.Handle(topicNodes);
        await handler.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Node[] advertisers = handler.GetAdvertisers();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(advertisers, Has.Length.EqualTo(1));
            Assert.That(advertisers[0].Id.Hash, Is.EqualTo(TestItem.PrivateKeyB.PublicKey.Hash));
            Assert.That(handler.GetAuxiliaryNodes(), Has.Length.EqualTo(64));
        }
    }

    [Test]
    public async Task ShouldDeduplicateAdvertiserRecords()
    {
        Node receiver = new(TestItem.PublicKeyA, "127.0.0.1", 30303);
        NodeRecord advertiser = CreatePeerEnr(TestItem.PrivateKeyB, IPAddress.Loopback);
        using Distances distances = CreateAllTopicDistances();
        TopicQueryResponseHandler handler = CreateHandler(receiver, distances);

        using TopicNodesMsg topicNodes = new([1], 1, [advertiser, advertiser]);

        handler.Handle(topicNodes);
        await handler.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.That(handler.GetAdvertisers(), Has.Length.EqualTo(1));
    }

    [Test]
    public void ShouldRejectResultsReadBeforeCompletion()
    {
        Node receiver = new(TestItem.PublicKeyA, "127.0.0.1", 30303);
        using Distances distances = CreateAllTopicDistances();
        TopicQueryResponseHandler handler = CreateHandler(receiver, distances);

        Assert.That(handler.GetAdvertisers, Throws.TypeOf<InvalidOperationException>());
        Assert.That(handler.GetAuxiliaryNodes, Throws.TypeOf<InvalidOperationException>());
    }

    [TestCase("8.8.8.8", "127.0.0.1", 0)]
    [TestCase("127.0.0.1", "127.0.0.1", 1)]
    [TestCase("127.0.0.1", "192.0.2.1", 0)]
    public async Task ShouldFilterAdvertisersByReceiverAndRecordAddress(string receiverIp, string recordIp, int expectedCount)
    {
        Node receiver = new(TestItem.PublicKeyA, receiverIp, 30303);
        NodeRecord advertiser = CreatePeerEnr(TestItem.PrivateKeyB, IPAddress.Parse(recordIp));
        using Distances distances = CreateAllTopicDistances();
        TopicQueryResponseHandler handler = CreateHandler(receiver, distances);

        using TopicNodesMsg topicNodes = new([1], 1, [advertiser]);

        handler.Handle(topicNodes);
        await handler.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.That(handler.GetAdvertisers(), Has.Length.EqualTo(expectedCount));
    }

    [Test]
    public async Task ShouldFilterAuxiliaryNodesByRequestedDistance()
    {
        Node receiver = new(TestItem.PublicKeyA, "127.0.0.1", 30303);
        NodeRecord auxiliaryNode = CreateDiscoveryEnr(TestItem.PrivateKeyB, IPAddress.Loopback);
        int auxiliaryDistance = Hash256KademliaDistance.Instance.CalculateLogDistance(TestItem.KeccakA, TestItem.PrivateKeyB.PublicKey.Hash);
        int wrongDistance = auxiliaryDistance == 1 ? 2 : 1;
        using Distances distances = new([wrongDistance]);
        TopicQueryResponseHandler handler = CreateHandler(receiver, distances);

        using NodesMsg nodes = new([1], 1, [auxiliaryNode]);

        handler.Handle(nodes);
        await handler.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.That(handler.GetAuxiliaryNodes(), Is.Empty);
    }

    private static NodeRecord CreatePeerEnr(PrivateKey privateKey, IPAddress ipAddress) =>
        TestEnrBuilder.BuildSigned(privateKey, ipAddress, udpPort: null, configureExtras: AddTopicDiscovery);

    private static NodeRecord CreateDiscoveryEnr(PrivateKey privateKey, IPAddress ipAddress) =>
        TestEnrBuilder.BuildSigned(privateKey, ipAddress, tcpPort: null, configureExtras: AddTopicDiscovery);

    private static void AddTopicDiscovery(NodeRecord enr) => enr.SetEntry(TopicDiscoveryEntry.Current);

    private static TopicQueryResponseHandler CreateHandler(Node receiver, Distances distances) =>
        new(receiver, TestItem.KeccakA, distances, Hash256KademliaDistance.Instance, ExecutionLayerDiscv5RecordFilter.Instance);

    private static Distances CreateTopicDistancesFor(params PrivateKey[] privateKeys)
    {
        int[] distances = new int[privateKeys.Length];
        for (int i = 0; i < privateKeys.Length; i++)
        {
            distances[i] = Hash256KademliaDistance.Instance.CalculateLogDistance(TestItem.KeccakA, privateKeys[i].PublicKey.Hash);
        }

        return new Distances(distances);
    }

    private static Distances CreateAllTopicDistances()
    {
        int[] distances = new int[Hash256.Size * 8];
        for (int i = 0; i < distances.Length; i++)
        {
            distances[i] = i + 1;
        }

        return new Distances(distances);
    }

    private static NodeRecord[] CreateDiscoveryEnrs(int startIndex, int count)
    {
        NodeRecord[] records = new NodeRecord[count];
        for (int i = 0; i < count; i++)
        {
            records[i] = CreateDiscoveryEnr(TestItem.PrivateKeys[startIndex + i], IPAddress.Loopback);
        }

        return records;
    }
}
