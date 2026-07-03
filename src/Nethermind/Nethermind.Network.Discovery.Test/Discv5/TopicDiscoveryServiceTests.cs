// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Discv5;

public class TopicDiscoveryServiceTests
{
    [Test]
    [CancelAfter(10000)]
    public async Task AdvertiseAsync_ShouldRegisterWithTopicCapableRegistrars(CancellationToken token)
    {
        Hash256 topic = TestItem.KeccakA;
        Node registrar = CreateNode(1, includeTopicDiscovery: true);
        IKademlia<PublicKey, Node> kademlia = CreateKademlia(registrar);
        IKademliaAdapter adapter = Substitute.For<IKademliaAdapter>();
        adapter.RegisterTopic(
                registrar,
                Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
                Arg.Any<IEnumerable<int>>(),
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<CancellationToken>())
            .Returns(new TopicRegistrationResult(true, [], TimeSpan.FromMinutes(15)));
        TopicDiscoveryService service = CreateService(kademlia, adapter);

        TopicDiscoveryAdvertisementResult result = await service.AdvertiseAsync(topic, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ActiveRegistrations, Is.EqualTo(1));
            Assert.That(result.PendingRegistrations, Is.Zero);
            Assert.That(result.AttemptedRegistrations, Is.EqualTo(1));
        }

        await adapter.Received(1).RegisterTopic(
            registrar,
            Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
            Arg.Any<IEnumerable<int>>(),
            Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [CancelAfter(10000)]
    public async Task AdvertiseAsync_ShouldSkipWhenTopicDiscoveryIsDisabled(CancellationToken token)
    {
        Node registrar = CreateNode(1, includeTopicDiscovery: true);
        IKademlia<PublicKey, Node> kademlia = CreateKademlia(registrar);
        IKademliaAdapter adapter = Substitute.For<IKademliaAdapter>();
        TopicDiscoveryService service = CreateService(
            kademlia,
            adapter,
            new DiscoveryConfig
            {
                DiscoveryVersion = DiscoveryVersion.V5,
                EnableTopicDiscovery = false
            });

        TopicDiscoveryAdvertisementResult result = await service.AdvertiseAsync(TestItem.KeccakA, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ActiveRegistrations, Is.Zero);
            Assert.That(result.PendingRegistrations, Is.Zero);
            Assert.That(result.AttemptedRegistrations, Is.Zero);
        }

        await adapter.DidNotReceive().RegisterTopic(
            Arg.Any<Node>(),
            Arg.Any<Hash256>(),
            Arg.Any<IEnumerable<int>>(),
            Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverAsync_ShouldContinueLookupThroughAuxiliaryServiceNodes(CancellationToken token)
    {
        Hash256 topic = TestItem.KeccakA;
        Node seedRegistrar = CreateNode(1, includeTopicDiscovery: true);
        Node referredRegistrar = CreateNode(2, includeTopicDiscovery: true);
        Node advertiser = CreateNode(3, includeTopicDiscovery: true);
        IKademlia<PublicKey, Node> kademlia = CreateKademlia(seedRegistrar);
        IKademliaAdapter adapter = Substitute.For<IKademliaAdapter>();
        adapter.GetTopicServiceNodes(Arg.Is<Hash256>(candidate => candidate.Equals(topic)))
            .Returns([], [referredRegistrar]);
        adapter.FindTopicNodes(
                seedRegistrar,
                Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
                Arg.Any<IEnumerable<int>>(),
                Arg.Any<CancellationToken>())
            .Returns([]);
        adapter.FindTopicNodes(
                referredRegistrar,
                Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
                Arg.Any<IEnumerable<int>>(),
                Arg.Any<CancellationToken>())
            .Returns([advertiser]);
        TopicDiscoveryService service = CreateService(kademlia, adapter);

        Node[] advertisers = await service.DiscoverAsync(topic, 1, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(advertisers, Has.Length.EqualTo(1));
            Assert.That(advertisers[0].Id, Is.EqualTo(advertiser.Id));
        }

        await adapter.Received(1).FindTopicNodes(
            seedRegistrar,
            Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
            Arg.Any<IEnumerable<int>>(),
            Arg.Any<CancellationToken>());
        await adapter.Received(1).FindTopicNodes(
            referredRegistrar,
            Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
            Arg.Any<IEnumerable<int>>(),
            Arg.Any<CancellationToken>());
    }

    private static TopicDiscoveryService CreateService(
        IKademlia<PublicKey, Node> kademlia,
        IKademliaAdapter adapter,
        DiscoveryConfig? discoveryConfig = null)
        => new(
            kademlia,
            adapter,
            discoveryConfig ?? new DiscoveryConfig { DiscoveryVersion = DiscoveryVersion.V5 },
            new KademliaConfig<Node> { CurrentNodeId = CreateNode(0) },
            Hash256KademliaDistance.Instance,
            ExecutionLayerDiscv5RecordFilter.Instance,
            LimboLogs.Instance);

    private static IKademlia<PublicKey, Node> CreateKademlia(params Node[] nodes)
    {
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns(nodes);
        return kademlia;
    }

    private static Node CreateNode(int index, bool includeTopicDiscovery = false)
    {
        PrivateKey privateKey = TestItem.PrivateKeys[index];
        string host = $"192.168.1.{index + 1}";
        NodeRecord enr = TestEnrBuilder.BuildSigned(
            privateKey,
            IPAddress.Parse(host),
            tcpPort: 30303,
            udpPort: 30304,
            configureExtras: includeTopicDiscovery ? static enr => enr.SetEntry(TopicDiscoveryEntry.Current) : null);
        return new Node(privateKey.PublicKey, host, 30304)
        {
            Enr = enr.EnrString
        };
    }
}
