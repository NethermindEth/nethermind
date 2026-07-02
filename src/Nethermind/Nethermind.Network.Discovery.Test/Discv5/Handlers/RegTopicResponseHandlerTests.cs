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

public class RegTopicResponseHandlerTests
{
    [Test]
    public async Task ShouldCollectConfirmationAndAuxiliaryNodes()
    {
        Node receiver = new(TestItem.PublicKeyA, "127.0.0.1", 30303);
        NodeRecord auxiliaryNode = CreateDiscoveryEnr(TestItem.PrivateKeyB, IPAddress.Loopback);
        using Distances distances = CreateTopicDistancesFor(TestItem.PrivateKeyB);
        RegTopicResponseHandler handler = CreateHandler(receiver, distances);

        using RegConfirmationMsg confirmation = new([1], 2, ReadOnlyMemory<byte>.Empty, 123);
        using NodesMsg nodes = new([1], 2, [auxiliaryNode]);

        handler.Handle(nodes);
        handler.Handle(confirmation);
        await handler.Task.WaitAsync(TimeSpan.FromSeconds(1));
        TopicRegistrationResult? result = handler.GetResult();
        Node[] auxiliaryNodes = handler.GetAuxiliaryNodes();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Not.Null);
            Assert.That(result!.IsAdmitted, Is.True);
            Assert.That(result.WaitTime, Is.EqualTo(TimeSpan.FromMilliseconds(123)));
            Assert.That(auxiliaryNodes, Has.Length.EqualTo(1));
            Assert.That(auxiliaryNodes[0].Id.Hash, Is.EqualTo(TestItem.PrivateKeyB.PublicKey.Hash));
        }
    }

    [Test]
    public void ShouldExposeConfirmationBeforeAuxiliaryNodesComplete()
    {
        Node receiver = new(TestItem.PublicKeyA, "127.0.0.1", 30303);
        using Distances distances = CreateAllTopicDistances();
        RegTopicResponseHandler handler = CreateHandler(receiver, distances);

        using RegConfirmationMsg confirmation = new([1], 2, ReadOnlyMemory<byte>.Empty, 123);

        handler.Handle(confirmation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.Task.IsCompleted, Is.False);
            Assert.That(handler.TryGetResult(out TopicRegistrationResult? result), Is.True);
            Assert.That(result, Is.Not.Null);
            Assert.That(result!.IsAdmitted, Is.True);
            Assert.That(handler.GetAuxiliaryNodesOrEmpty(), Is.Empty);
        }
    }

    [Test]
    public async Task ShouldRejectOversizedWaitTime()
    {
        Node receiver = new(TestItem.PublicKeyA, "127.0.0.1", 30303);
        using Distances distances = CreateAllTopicDistances();
        RegTopicResponseHandler handler = CreateHandler(receiver, distances);

        using RegConfirmationMsg confirmation = new([1], 1, ReadOnlyMemory<byte>.Empty, long.MaxValue);

        handler.Handle(confirmation);
        await handler.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.That(handler.GetResult(), Is.Null);
    }

    [Test]
    public async Task ShouldFilterAuxiliaryNodesByRequestedDistance()
    {
        Node receiver = new(TestItem.PublicKeyA, "127.0.0.1", 30303);
        NodeRecord auxiliaryNode = CreateDiscoveryEnr(TestItem.PrivateKeyB, IPAddress.Loopback);
        int auxiliaryDistance = Hash256KademliaDistance.Instance.CalculateLogDistance(TestItem.KeccakA, TestItem.PrivateKeyB.PublicKey.Hash);
        int wrongDistance = auxiliaryDistance == 1 ? 2 : 1;
        using Distances distances = new([wrongDistance]);
        RegTopicResponseHandler handler = CreateHandler(receiver, distances);

        using NodesMsg nodes = new([1], 1, [auxiliaryNode]);

        handler.Handle(nodes);
        await handler.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.That(handler.GetAuxiliaryNodes(), Is.Empty);
    }

    private static NodeRecord CreateDiscoveryEnr(PrivateKey privateKey, IPAddress ipAddress) =>
        TestEnrBuilder.BuildSigned(privateKey, ipAddress, tcpPort: null, configureExtras: AddTopicDiscovery);

    private static void AddTopicDiscovery(NodeRecord enr) => enr.SetEntry(TopicDiscoveryEntry.Current);

    private static RegTopicResponseHandler CreateHandler(Node receiver, Distances distances) =>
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
}
