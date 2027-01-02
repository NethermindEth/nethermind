// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Discovery.Discv5;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Discv5;

public class NodeSourceTests
{
    private readonly List<PeerAddressPolicy> _ownedPolicies = [];

    private PeerAddressPolicy OwnPolicy(PeerAddressPolicy policy)
    {
        _ownedPolicies.Add(policy);
        return policy;
    }

    [TearDown]
    public void DisposePolicies()
    {
        foreach (PeerAddressPolicy policy in _ownedPolicies) policy.Dispose();
        _ownedPolicies.Clear();
    }

    private const uint CompatibleForkHash = 0x11111111;
    private const uint IncompatibleForkHash = 0x22222222;

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldNotRetainDroppedNodesInRecentDedupe(CancellationToken token)
    {
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns(Array.Empty<Node>());
        NodeSource source = CreateSource(kademlia);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);
        ValueTask<bool> firstMove = enumerator.MoveNextAsync();
        await Task.Yield();
        Node firstNode = CreateNode(1);
        RaiseNode(kademlia, firstNode);

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await firstMove.AsTask(), Is.True);
#pragma warning restore NUnit2045
        Assert.That(enumerator.Current, Is.EqualTo(firstNode));

        for (int i = 2; i < 66; i++)
        {
            RaiseNode(kademlia, CreateNode(i));
        }

        Node droppedNode = CreateNode(100);
        RaiseNode(kademlia, droppedNode);

        for (int i = 2; i < 66; i++)
        {
            Assert.That(await enumerator.MoveNextAsync(), Is.True);
        }

        ValueTask<bool> droppedMove = enumerator.MoveNextAsync();
        await Task.Yield();
        RaiseNode(kademlia, droppedNode);

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await droppedMove.AsTask(), Is.True);
#pragma warning restore NUnit2045
        Assert.That(enumerator.Current, Is.EqualTo(droppedNode));
    }

    [TestCase(false)]
    [TestCase(true)]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldEmitPeerCandidateWithTcpEndpoint(bool mapDiscoveryAddressToIpv6, CancellationToken token)
    {
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns(Array.Empty<Node>());
        NodeSource source = CreateSource(kademlia);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);
        ValueTask<bool> firstMove = enumerator.MoveNextAsync();
        await Task.Yield();
        RaiseNode(kademlia, CreateNode(1, tcpPort: 30303, udpPort: 30304, mapDiscoveryAddressToIpv6: mapDiscoveryAddressToIpv6));

        Assert.That(await firstMove.AsTask(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(enumerator.Current.Id, Is.EqualTo(TestItem.PrivateKeys[1].PublicKey));
            Assert.That(enumerator.Current.Port, Is.EqualTo(30303));
        }
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldPreserveSelectedDiscoveryAddressFamily(CancellationToken token)
    {
        PrivateKey privateKey = TestItem.PrivateKeys[1];
        IPAddress ip6 = IPAddress.Parse("2001:4860::1");
        NodeRecord enr = TestEnrBuilder.BuildSigned(
            privateKey,
            IPAddress.Parse("8.8.8.1"),
            tcpPort: 30303,
            udpPort: 30304,
            configureExtras: record =>
            {
                record.SetEntry(new Ip6Entry(ip6));
                record.SetEntry(new Tcp6Entry(30306));
                record.SetEntry(new Udp6Entry(30305));
                record.SetEntry(new EthEntry(new ForkId(CompatibleForkHash, 0).HashBytes, 0));
            });
        Assert.That(Node.TryFromDiscoveryEnr(enr, AddressFamily.InterNetworkV6, out Node? discoveryNode), Is.True);
        DiscoveryLiveness.Mark(discoveryNode!);

        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([discoveryNode!]);
        NodeSource source = CreateSource(kademlia);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

        Assert.That(await enumerator.MoveNextAsync(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(enumerator.Current.Host, Is.EqualTo(ip6.ToString()));
            Assert.That(enumerator.Current.Port, Is.EqualTo(30306));
            Assert.That(enumerator.Current.DiscoveryPort, Is.EqualTo(30305));
        }
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_OnlyConfiguredPeersCanFallBackToAnotherTcpAddressFamily([Values] bool configured, CancellationToken token)
    {
        PrivateKey privateKey = TestItem.PrivateKeys[1];
        IPAddress ip4 = IPAddress.Parse("8.8.8.1");
        IPAddress ip6 = IPAddress.Parse("2001:4860::1");
        NodeRecord enr = TestEnrBuilder.BuildSigned(
            privateKey,
            ip4,
            tcpPort: null,
            udpPort: 30304,
            configureExtras: record =>
            {
                record.SetEntry(new Ip6Entry(ip6));
                record.SetEntry(new Tcp6Entry(30306));
                record.SetEntry(new EthEntry(new ForkId(CompatibleForkHash, 0).HashBytes, 0));
            });
        Assert.That(Node.TryFromDiscoveryEnr(enr, AddressFamily.InterNetwork, out Node? discoveryNode), Is.True);
        discoveryNode!.IsTrusted = configured;
        DiscoveryLiveness.Mark(discoveryNode);
        Node fallback = CreateNode(2);

        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([discoveryNode, fallback]);
        NodeSource source = CreateSource(kademlia);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

        Assert.That(await enumerator.MoveNextAsync(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(enumerator.Current.Host, Is.EqualTo(configured ? ip6.ToString() : fallback.Host));
            Assert.That(enumerator.Current.Port, Is.EqualTo(configured ? 30306 : fallback.Port));
            Assert.That(enumerator.Current.DiscoveryPort, Is.EqualTo(configured ? 30304 : fallback.DiscoveryPort));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldSkipEnrsWithoutEthEntry(bool includeEth2, CancellationToken token)
    {
        Node nonExecutionNode = CreateNode(1, includeEth2: includeEth2, ethForkHash: null);
        Node executionNode = CreateNode(2);
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([nonExecutionNode, executionNode]);
        NodeSource source = CreateSource(kademlia);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await enumerator.MoveNextAsync(), Is.True);
#pragma warning restore NUnit2045
        Assert.That(enumerator.Current.Id, Is.EqualTo(TestItem.PrivateKeys[2].PublicKey));
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldSkipEnrsWithIncompatibleForkId(CancellationToken token)
    {
        Node incompatibleNode = CreateNode(1, ethForkHash: IncompatibleForkHash);
        Node compatibleNode = CreateNode(2, ethForkHash: CompatibleForkHash);
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([incompatibleNode, compatibleNode]);
        NodeSource source = CreateSource(kademlia);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await enumerator.MoveNextAsync(), Is.True);
#pragma warning restore NUnit2045
        Assert.That(enumerator.Current.Id, Is.EqualTo(TestItem.PrivateKeys[2].PublicKey));
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldSkipRetainedEnrAfterNewerRecordWasObserved(CancellationToken token)
    {
        Node staleNode = CreateNode(1);
        NodeRecord staleRecord = staleNode.Enr ?? throw new AssertionException("Expected the test node to contain an ENR.");
        staleNode.ObserveEnrSequence(staleRecord.EnrSequence + 1);
        Node currentNode = CreateNode(2);
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([staleNode, currentNode]);
        NodeSource source = CreateSource(kademlia);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await enumerator.MoveNextAsync(), Is.True);
#pragma warning restore NUnit2045
        Assert.That(enumerator.Current.Id, Is.EqualTo(currentNode.Id));
    }

    [TestCase(false)]
    [TestCase(true)]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldPreserveProvenanceAndObservedSequence(bool isVerified, CancellationToken token)
    {
        Node discoveryNode = CreateNode(1);
        NodeRecord record = discoveryNode.Enr ?? throw new AssertionException("Expected the test node to contain an ENR.");
        if (isVerified)
        {
            discoveryNode.SetVerifiedEnr(record);
        }
        else
        {
            discoveryNode.ObserveEnrSequence(record.EnrSequence);
        }

        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([discoveryNode]);
        NodeSource source = CreateSource(kademlia);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

        Assert.That(await enumerator.MoveNextAsync(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(enumerator.Current.Enr, Is.SameAs(record));
            Assert.That(enumerator.Current.IsVerifiedEnr(record), Is.EqualTo(isVerified));
            Assert.That(enumerator.Current.HighestObservedEnrSequence, Is.EqualTo(record.EnrSequence));
        }
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldEmitPeerCandidateFromActiveKademliaDiscovery(CancellationToken token)
    {
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns(Array.Empty<Node>());
        IKademliaDiscovery<PublicKey, Node> discovery = Substitute.For<IKademliaDiscovery<PublicKey, Node>>();
        Node hint = CreateNode(2, proved: false);
        hint.SetVerifiedEnr(hint.Enr!);
        discovery.DiscoverNodes(1, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(CreateAsyncEnumerable(hint, CreateNode(1, tcpPort: 30303, udpPort: 30304)));

        NodeSource source = new(
            kademlia,
            discovery,
            Substitute.For<ITopicDiscoveryService>(),
            [],
            new DiscoveryConfig { ConcurrentDiscoveryJob = 1 },
            new KademliaConfig<Node> { CurrentNodeId = CreateNode(0) },
            ExecutionLayerDiscv5RecordFilter.Instance,
            CreateForkInfo(),
            LimboLogs.Instance, OwnPolicy(new PeerAddressPolicy(new IIPResolver.NethermindIp(IPAddress.Any, CreateNode(0).DiscoveryAddress.Address),
                new LocalAddressSource(LimboLogs.Instance, () => []))));

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

        Assert.That(await enumerator.MoveNextAsync(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(enumerator.Current.Id, Is.EqualTo(TestItem.PrivateKeys[1].PublicKey));
            Assert.That(enumerator.Current.Port, Is.EqualTo(30303));
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Topic_candidates_use_eth_fork_and_tcp_filters_and_stop_on_disposal(CancellationToken token)
    {
        IKademlia<PublicKey, Node> table = Substitute.For<IKademlia<PublicKey, Node>>();
        table.IterateNodes().Returns([]);
        IKademliaDiscovery<PublicKey, Node> discovery = Substitute.For<IKademliaDiscovery<PublicKey, Node>>();
        discovery.DiscoverNodes(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(CreateAsyncEnumerable<Node>());
        ITopicDiscoveryService topics = Substitute.For<ITopicDiscoveryService>();
        DiscoveryTopic topic = new(TestItem.KeccakA);
        CancellationToken advertising = default;
        topics.AdvertiseAsync(topic.Id, Arg.Any<CancellationToken>()).Returns(call =>
        {
            advertising = call.Arg<CancellationToken>();
            return Task.Delay(Timeout.Infinite, advertising);
        });
        topics.DiscoverAsync(topic.Id, Arg.Any<CancellationToken>()).Returns(CreateAsyncEnumerable(
            CreateNode(1, ethForkHash: null), CreateNode(2, ethForkHash: IncompatibleForkHash),
            CreateNode(3, proved: false), CreateNode(4)));
        Node self = CreateNode(0);
        PeerAddressPolicy policy = OwnPolicy(new PeerAddressPolicy(new IIPResolver.NethermindIp(IPAddress.Any, self.DiscoveryAddress.Address),
            new LocalAddressSource(LimboLogs.Instance, () => [])));
        NodeSource source = new(table, discovery, topics, [new Lazy<DiscoveryTopic>(() => topic)],
            new DiscoveryConfig { DiscoveryVersion = DiscoveryVersion.V5 }, new KademliaConfig<Node> { CurrentNodeId = self },
            ExecutionLayerDiscv5RecordFilter.Instance, CreateForkInfo(), LimboLogs.Instance, policy);

        await using (IAsyncEnumerator<Node> reader = source.DiscoverNodes(token).GetAsyncEnumerator(token))
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reader.Current.Id, Is.EqualTo(TestItem.PrivateKeys[4].PublicKey));
                Assert.That(reader.Current.Port, Is.EqualTo(30303));
                Assert.That(advertising.IsCancellationRequested, Is.False);
            }
        }
        Assert.That(advertising.IsCancellationRequested, Is.True);
    }

    [Test]
    [CancelAfter(10000)]
    public async Task Public_discovery_cannot_relay_private_tcp_family(
        [Values("::1", "fe80::1", "fc00::1")] string tcpAddress, CancellationToken token)
    {
        NodeRecord record = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyB, IPAddress.Parse("8.8.8.8"),
            tcpPort: null, udpPort: 30304, configureExtras: enr =>
            {
                enr.SetEntry(new Ip6Entry(IPAddress.Parse(tcpAddress)));
                enr.SetEntry(new Tcp6Entry(8551));
                enr.SetEntry(new EthEntry(new ForkId(CompatibleForkHash, 0).HashBytes, 0));
            });
        Assert.That(Node.TryFromDiscoveryEnr(record, AddressFamily.InterNetwork, out Node? rejected), Is.True);
        DiscoveryLiveness.Mark(rejected!);
        Node accepted = CreateNode(2);
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([rejected!, accepted]);
        NodeSource source = CreateSource(kademlia);
        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await enumerator.MoveNextAsync(), Is.True);
            Assert.That(enumerator.Current.Id, Is.EqualTo(accepted.Id));
        }
    }

    private NodeSource CreateSource(IKademlia<PublicKey, Node> kademlia)
    {
        Node self = CreateNode(0);
        PeerAddressPolicy policy = OwnPolicy(new PeerAddressPolicy(new IIPResolver.NethermindIp(IPAddress.Any, self.DiscoveryAddress.Address),
            new LocalAddressSource(LimboLogs.Instance, () => [])));
        return CreateSource(kademlia, self, policy);
    }

    internal static NodeSource CreateSource(IKademlia<PublicKey, Node> kademlia, Node self, PeerAddressPolicy addressPolicy)
    {
        IKademliaDiscovery<PublicKey, Node> discovery = Substitute.For<IKademliaDiscovery<PublicKey, Node>>();
        discovery.DiscoverNodes(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(CreateAsyncEnumerable<Node>());

        return new NodeSource(
            kademlia,
            discovery,
            Substitute.For<ITopicDiscoveryService>(),
            [],
            new DiscoveryConfig { ConcurrentDiscoveryJob = 0 },
            new KademliaConfig<Node> { CurrentNodeId = self ?? CreateNode(0) },
            ExecutionLayerDiscv5RecordFilter.Instance,
            CreateForkInfo(),
            LimboLogs.Instance, addressPolicy);
    }

    private static IForkInfo CreateForkInfo()
    {
        IForkInfo forkInfo = Substitute.For<IForkInfo>();
        forkInfo.IsForkIdCompatible(Arg.Any<ForkId>()).Returns(static call => call.Arg<ForkId>().ForkHash == CompatibleForkHash);
        return forkInfo;
    }

    private static Node CreateNode(
        int index,
        int tcpPort = 30303,
        int udpPort = 30304,
        bool includeEth2 = false,
        uint? ethForkHash = CompatibleForkHash,
        bool mapDiscoveryAddressToIpv6 = false,
        bool proved = true)
    {
        PrivateKey privateKey = TestItem.PrivateKeys[index];
        string host = $"192.168.1.{index + 1}";
        IPAddress discoveryAddress = IPAddress.Parse(host);
        NodeRecord enr = TestEnrBuilder.BuildSigned(
            privateKey,
            IPAddress.Parse(host),
            tcpPort: tcpPort,
            udpPort: udpPort,
            configureExtras: enr =>
            {
                if (includeEth2) enr.SetEntry(new TestEth2Entry());
                if (ethForkHash is { } forkHash) enr.SetEntry(new EthEntry(new ForkId(forkHash, 0).HashBytes, 0));
            });
        Node node = new(
            privateKey.PublicKey,
            mapDiscoveryAddressToIpv6 ? discoveryAddress.MapToIPv6().ToString() : host,
            tcpPort,
            udpPort)
        {
            Enr = enr
        };
        if (proved) DiscoveryLiveness.Mark(node);
        return node;
    }

    private static void RaiseNode(IKademlia<PublicKey, Node> kademlia, Node node) =>
        kademlia.OnNodeAdded += Raise.Event<EventHandler<Node>>(null, node);

    private static async IAsyncEnumerable<T> CreateAsyncEnumerable<T>(params IEnumerable<T> items)
    {
        foreach (T item in items)
        {
            await Task.Yield();
            yield return item;
        }
    }
}
