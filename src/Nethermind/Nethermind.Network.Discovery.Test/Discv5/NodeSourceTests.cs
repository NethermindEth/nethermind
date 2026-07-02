// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;
using NetworkForkId = Nethermind.Network.ForkId;

namespace Nethermind.Network.Discovery.Test.Discv5;

public class NodeSourceTests
{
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

        Assert.That(await firstMove.AsTask(), Is.True);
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

        Assert.That(await droppedMove.AsTask(), Is.True);
        Assert.That(enumerator.Current, Is.EqualTo(droppedNode));
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldEmitPeerCandidateWithTcpEndpoint(CancellationToken token)
    {
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns(Array.Empty<Node>());
        NodeSource source = CreateSource(kademlia);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);
        ValueTask<bool> firstMove = enumerator.MoveNextAsync();
        await Task.Yield();
        RaiseNode(kademlia, CreateNode(1, tcpPort: 30303, udpPort: 30304));

        Assert.That(await firstMove.AsTask(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(enumerator.Current.Id, Is.EqualTo(TestItem.PrivateKeys[1].PublicKey));
            Assert.That(enumerator.Current.Port, Is.EqualTo(30303));
        }
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldSkipConsensusOnlyEnrs(CancellationToken token)
    {
        Node consensusOnlyNode = CreateNode(1, includeEth2: true);
        Node executionNode = CreateNode(2);
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([consensusOnlyNode, executionNode]);
        NodeSource source = CreateSource(kademlia);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

        Assert.That(await enumerator.MoveNextAsync(), Is.True);
        Assert.That(enumerator.Current.Id, Is.EqualTo(TestItem.PrivateKeys[2].PublicKey));
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldEmitPeerCandidateFromActiveKademliaDiscovery(CancellationToken token)
    {
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns(Array.Empty<Node>());
        IKademliaDiscovery<PublicKey, Node> discovery = Substitute.For<IKademliaDiscovery<PublicKey, Node>>();
        discovery.DiscoverNodes(1, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(CreateAsyncEnumerable(CreateNode(1, tcpPort: 30303, udpPort: 30304)));

        NodeSource source = new(
            kademlia,
            discovery,
            CreateAdapter(),
            CreateForkInfo(),
            CreateBlockFinder(),
            new DiscoveryConfig { ConcurrentDiscoveryJob = 1 },
            new KademliaConfig<Node> { CurrentNodeId = CreateNode(0) },
            ExecutionLayerDiscv5RecordFilter.Instance,
            LimboLogs.Instance);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

        Assert.That(await enumerator.MoveNextAsync(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(enumerator.Current.Id, Is.EqualTo(TestItem.PrivateKeys[1].PublicKey));
            Assert.That(enumerator.Current.Port, Is.EqualTo(30303));
        }
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldEmitForkTopicAdvertisersWhenActiveDiscoveryIsIdle(CancellationToken token)
    {
        NetworkForkId forkId = new(0x01020304, 0);
        Hash256 topic = ForkIdTopic.Compute(in forkId);
        Node registrar = CreateNode(1, includeTopicDiscovery: true);
        registrar.IsBootnode = true;
        Node advertiser = CreateNode(2, includeTopicDiscovery: true);
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([registrar]);
        IKademliaAdapter adapter = CreateAdapter();
        adapter.RegisterTopic(
                registrar,
                Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
                Arg.Any<IEnumerable<int>>(),
                ReadOnlyMemory<byte>.Empty,
                Arg.Any<CancellationToken>())
            .Returns(new TopicRegistrationResult(true, [], TimeSpan.Zero));
        adapter.FindTopicNodes(
                registrar,
                Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
                Arg.Any<IEnumerable<int>>(),
                Arg.Any<CancellationToken>())
            .Returns([advertiser]);

        NodeSource source = CreateSource(kademlia, adapter, CreateForkInfo(forkId));

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

        Assert.That(await enumerator.MoveNextAsync(), Is.True);
        Assert.That(enumerator.Current.Id, Is.EqualTo(advertiser.Id));
        await adapter.Received(1).RegisterTopic(
            registrar,
            Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
            Arg.Any<IEnumerable<int>>(),
            ReadOnlyMemory<byte>.Empty,
            Arg.Any<CancellationToken>());
        await adapter.Received(1).FindTopicNodes(
            registrar,
            Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
            Arg.Any<IEnumerable<int>>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldContinueForkTopicLookupThroughAuxiliaryTopicPeers(CancellationToken token)
    {
        NetworkForkId forkId = new(0x01020304, 0);
        Hash256 topic = ForkIdTopic.Compute(in forkId);
        Node seedRegistrar = CreateNode(1, includeTopicDiscovery: true);
        seedRegistrar.IsBootnode = true;
        Node referredRegistrar = CreateNode(2, includeTopicDiscovery: true);
        Node advertiser = CreateNode(3, includeTopicDiscovery: true);
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([seedRegistrar]);
        IKademliaAdapter adapter = CreateAdapter();
        adapter.GetTopicServiceNodes(Arg.Is<Hash256>(candidate => candidate.Equals(topic)))
            .Returns(Array.Empty<Node>(), [referredRegistrar]);
        adapter.RegisterTopic(
                Arg.Any<Node>(),
                Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
                Arg.Any<IEnumerable<int>>(),
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<CancellationToken>())
            .Returns(new TopicRegistrationResult(true, [], TimeSpan.Zero));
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

        NodeSource source = CreateSource(kademlia, adapter, CreateForkInfo(forkId));

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

        Assert.That(await enumerator.MoveNextAsync(), Is.True);
        Assert.That(enumerator.Current.Id, Is.EqualTo(advertiser.Id));
        await adapter.Received(1).FindTopicNodes(
            referredRegistrar,
            Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
            Arg.Any<IEnumerable<int>>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldSkipForkTopicDiscoveryWhenTopicDiscoveryIsDisabled(CancellationToken token)
    {
        NetworkForkId forkId = new(0x01020304, 0);
        Hash256 topic = ForkIdTopic.Compute(in forkId);
        Node registrar = CreateNode(1, includeTopicDiscovery: true);
        registrar.IsBootnode = true;
        Node advertiser = CreateNode(2, includeTopicDiscovery: true);
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([registrar]);
        IKademliaAdapter adapter = CreateAdapter();
        adapter.FindTopicNodes(
                registrar,
                Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
                Arg.Any<IEnumerable<int>>(),
                Arg.Any<CancellationToken>())
            .Returns([advertiser]);
        DiscoveryConfig discoveryConfig = new()
        {
            DiscoveryVersion = DiscoveryVersion.V5,
            EnableTopicDiscovery = false,
            ConcurrentDiscoveryJob = 0,
            DiscoveryInterval = 1
        };

        NodeSource source = CreateSource(kademlia, adapter, CreateForkInfo(forkId), discoveryConfig: discoveryConfig);

        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        Task<bool> move = enumerator.MoveNextAsync().AsTask();

        Task completed = await Task.WhenAny(move, Task.Delay(100, token));

        Assert.That(completed, Is.Not.EqualTo(move));
        _ = adapter.Received(0).RegisterTopic(
            Arg.Any<Node>(),
            Arg.Any<Hash256>(),
            Arg.Any<IEnumerable<int>>(),
            Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<CancellationToken>());
        _ = adapter.Received(0).FindTopicNodes(
            Arg.Any<Node>(),
            Arg.Any<Hash256>(),
            Arg.Any<IEnumerable<int>>(),
            Arg.Any<CancellationToken>());
        await cancellation.CancelAsync();
        try
        {
            await move;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    [CancelAfter(10000)]
    public async Task DiscoverNodes_ShouldResolveForkTopicFromCurrentTimestampWhenHeadIsUnavailableOrGenesis(
        bool useGenesisHead,
        CancellationToken token)
    {
        NetworkForkId forkId = new(0x01020304, 0);
        Hash256 topic = ForkIdTopic.Compute(in forkId);
        Node registrar = CreateNode(1, includeTopicDiscovery: true);
        registrar.IsBootnode = true;
        Node advertiser = CreateNode(2, includeTopicDiscovery: true);
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        kademlia.IterateNodes().Returns([registrar]);
        IKademliaAdapter adapter = CreateAdapter();
        adapter.RegisterTopic(
                registrar,
                Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
                Arg.Any<IEnumerable<int>>(),
                ReadOnlyMemory<byte>.Empty,
                Arg.Any<CancellationToken>())
            .Returns(new TopicRegistrationResult(true, [], TimeSpan.Zero));
        adapter.FindTopicNodes(
                registrar,
                Arg.Is<Hash256>(candidate => candidate.Equals(topic)),
                Arg.Any<IEnumerable<int>>(),
                Arg.Any<CancellationToken>())
            .Returns([advertiser]);
        IForkInfo forkInfo = CreateForkInfo(forkId);
        IBlockFinder blockFinder = useGenesisHead
            ? CreateBlockFinder(Build.A.Block.WithNumber(0).TestObject)
            : CreateBlockFinder(null);
        ulong before = CurrentUnixTimeSeconds();
        NodeSource source = CreateSource(kademlia, adapter, forkInfo, blockFinder);

        await using IAsyncEnumerator<Node> enumerator = source.DiscoverNodes(token).GetAsyncEnumerator(token);

        Assert.That(await enumerator.MoveNextAsync(), Is.True);
        Assert.That(enumerator.Current.Id, Is.EqualTo(advertiser.Id));
        ulong after = CurrentUnixTimeSeconds();
        forkInfo.Received().GetForkId(
            Arg.Is<ulong>(number => number == 0),
            Arg.Is<ulong>(timestamp => timestamp >= before && timestamp <= after));
    }

    private static NodeSource CreateSource(IKademlia<PublicKey, Node> kademlia)
        => CreateSource(kademlia, CreateAdapter(), CreateForkInfo());

    private static NodeSource CreateSource(
        IKademlia<PublicKey, Node> kademlia,
        IKademliaAdapter adapter,
        IForkInfo forkInfo,
        IBlockFinder? blockFinder = null,
        DiscoveryConfig? discoveryConfig = null)
    {
        IKademliaDiscovery<PublicKey, Node> discovery = Substitute.For<IKademliaDiscovery<PublicKey, Node>>();
        discovery.DiscoverNodes(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(CreateAsyncEnumerable<Node>());

        return new NodeSource(
            kademlia,
            discovery,
            adapter,
            forkInfo,
            blockFinder ?? CreateBlockFinder(),
            discoveryConfig ?? new DiscoveryConfig { DiscoveryVersion = DiscoveryVersion.V5, ConcurrentDiscoveryJob = 0, DiscoveryInterval = 1 },
            new KademliaConfig<Node> { CurrentNodeId = CreateNode(0) },
            ExecutionLayerDiscv5RecordFilter.Instance,
            LimboLogs.Instance);
    }

    private static IKademliaAdapter CreateAdapter() => Substitute.For<IKademliaAdapter>();

    private static IForkInfo CreateForkInfo(NetworkForkId? forkId = null)
    {
        IForkInfo forkInfo = Substitute.For<IForkInfo>();
        forkInfo.GetForkId(Arg.Any<ulong>(), Arg.Any<ulong>()).Returns(forkId ?? new NetworkForkId(0x01020304, 0));
        return forkInfo;
    }

    private static IBlockFinder CreateBlockFinder()
        => CreateBlockFinder(Build.A.Block.WithNumber(1).TestObject);

    private static IBlockFinder CreateBlockFinder(Block? head)
    {
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.Head.Returns(head);
        return blockFinder;
    }

    private static ulong CurrentUnixTimeSeconds()
    {
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return timestamp > 0 ? (ulong)timestamp : 0;
    }

    private static Node CreateNode(int index, int tcpPort = 30303, int udpPort = 30304, bool includeEth2 = false, bool includeTopicDiscovery = false)
    {
        PrivateKey privateKey = TestItem.PrivateKeys[index];
        string host = $"192.168.1.{index + 1}";
        NodeRecord enr = TestEnrBuilder.BuildSigned(
            privateKey,
            IPAddress.Parse(host),
            tcpPort: tcpPort,
            udpPort: udpPort,
            configureExtras: enr =>
            {
                if (includeEth2)
                {
                    enr.SetEntry(new TestEth2Entry());
                }

                if (includeTopicDiscovery)
                {
                    enr.SetEntry(TopicDiscoveryEntry.Current);
                }
            });
        return new Node(privateKey.PublicKey, host, udpPort)
        {
            Enr = enr.EnrString
        };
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
