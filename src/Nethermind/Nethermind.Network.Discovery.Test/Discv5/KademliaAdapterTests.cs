// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Test.Threading;
using Nethermind.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Discovery.Discv5;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Discovery.Discv5.Packets;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Discv5;

public class KademliaAdapterTests
{
    private readonly List<PeerAddressPolicy> _ownedPolicies = [];

    private PeerAddressPolicy OwnPolicy(PeerAddressPolicy policy)
    {
        _ownedPolicies.Add(policy);
        return policy;
    }

    private void DisposePolicies()
    {
        foreach (PeerAddressPolicy policy in _ownedPolicies) policy.Dispose();
        _ownedPolicies.Clear();
    }

    private IKademlia<PublicKey, Node> _kademlia = null!;
    private IRoutingTable<Node, ValueHash256> _routingTable = null!;
    private PacketCodec? _packetCodec;
    private readonly List<KademliaAdapter> _adapters = [];

    [SetUp]
    public void SetUp()
    {
        _kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        _routingTable = Substitute.For<IRoutingTable<Node, ValueHash256>>();
    }

    [TearDown]
    public async Task TearDown()
    {
        foreach (KademliaAdapter adapter in _adapters) await adapter.DisposeAsync();
        _adapters.Clear();
        DisposePolicies();
        _packetCodec?.Dispose();
        _packetCodec = null;
    }

    [Test]
    [CancelAfter(10000)]
    public async Task Ping_deadline_while_waiting_for_dispatch_reports_a_local_refusal(CancellationToken token)
    {
        ManualTimeProvider clock = new();
        TaskCompletionSource sendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IDatagramSocket socket = Substitute.For<IDatagramSocket>();
        socket.SendToAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<IPEndPoint>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sendStarted.TrySetResult();
                return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>()));
            });
        DiscoveryV5Transport transport = new(LimboLogs.Instance);
        transport.BindSocket(socket);
        KademliaAdapter adapter = CreateAdapter(transport: transport, timeProvider: clock);

        Task<bool> ping = adapter.Ping(new Node(TestItem.PublicKeyB, "8.8.8.8", 30303), token);
        await sendStarted.Task.WaitAsync(token);
        clock.AdvanceAndFireTimer(TimeSpan.FromSeconds(2));

        using (Assert.EnterMultipleScope())
        {
            await Assert.ThrowsAsync<KademliaRequestNotSentException>(async () => await ping);
            Assert.That(adapter.ResponseHandlerCount, Is.Zero);
        }
    }

    [Test]
    public void GetNodesAtDistances_ShouldRejectExcessInputBeforeWalking()
    {
        Assert.Throws<ArgumentException>(() => CreateAdapter().GetNodesAtDistances(new int[258]));
        _kademlia.DidNotReceive().GetAllAtDistance(Arg.Any<int>());
    }

    [Test]
    public void GetNodesAtDistances_ShouldCapUniqueDistances()
    {
        int[] distances = new int[257];
        for (int i = 0; i < distances.Length; i++) distances[i] = i;
        _kademlia.GetAllAtDistance(Arg.Any<int>()).Returns([]);
        _kademlia.ClearReceivedCalls();

        Assert.That(CreateAdapter().GetNodesAtDistances(distances), Is.Empty);

        for (int i = 0; i < distances.Length; i++) _kademlia.Received(i < 8 ? 1 : 0).GetAllAtDistance(i);
    }

    [Test]
    public void GetNodesAtDistances_ShouldWalkRepeatedDistanceOnce()
    {
        int[] distances = new int[257];
        Array.Fill(distances, 10);
        _kademlia.GetAllAtDistance(10).Returns([]);
        _kademlia.ClearReceivedCalls();

        Assert.That(CreateAdapter().GetNodesAtDistances(distances), Is.Empty);

        _kademlia.Received(1).GetAllAtDistance(10);
    }

    [Test]
    public void GetNodesAtDistances_ShouldCapResponseRecords()
    {
        Node[] nodes = new Node[17];
        for (int i = 0; i < nodes.Length; i++)
        {
            byte[] key = new byte[64];
            BitConverter.TryWriteBytes(key.AsSpan(), i + 1);
            nodes[i] = CreateNode(new PublicKey(key), i + 1);
        }
        _kademlia.GetAllAtDistance(10).Returns(nodes);
        Assert.That(CreateAdapter().GetNodesAtDistances([10]), Has.Length.EqualTo(16));
    }

    [Test]
    public void GetNodesAtDistances_ShouldMapEachDistanceToKademliaTable()
    {
        Node nodeA = CreateNode(TestItem.PublicKeyA, 1);
        Node nodeB = CreateNode(TestItem.PublicKeyB, 2);
        Node nodeC = CreateNode(TestItem.PublicKeyC, 3);

        _kademlia.GetAllAtDistance(10).Returns([nodeA, nodeB]);
        _kademlia.GetAllAtDistance(11).Returns([nodeB, nodeC]);
        _kademlia.ClearReceivedCalls();

        KademliaAdapter adapter = CreateAdapter();

        Node[] result = adapter.GetNodesAtDistances([10, 11]);

        Assert.That(result, Is.EqualTo(new[] { nodeA, nodeB, nodeC }));
        _kademlia.Received(1).GetAllAtDistance(10);
        _kademlia.Received(1).GetAllAtDistance(11);
    }

    [Test]
    public void GetNodesAtDistances_ShouldExcludeRequester()
    {
        Node requester = CreateNode(TestItem.PublicKeyA, 1);
        Node returned = CreateNode(TestItem.PublicKeyB, 2);

        _kademlia.GetAllAtDistance(10).Returns([requester, returned]);

        KademliaAdapter adapter = CreateAdapter();

        Node[] result = adapter.GetNodesAtDistances([10], requester);

        Assert.That(result, Is.EqualTo(new[] { returned }));
    }

    [Test]
    public void GetNodesAtDistances_ShouldRejectInvalidDistance([Values(-1, 257)] int distance)
    {
        KademliaAdapter adapter = CreateAdapter();

        Assert.Throws<ArgumentOutOfRangeException>(() => adapter.GetNodesAtDistances([distance]));
    }

    [Test]
    public async Task FindTopicNodes_ShouldRejectInvalidTopicDistance([Values(0, 257)] int distance)
    {
        KademliaAdapter adapter = CreateAdapter();
        Node receiver = CreateNode(TestItem.PublicKeyB, 2);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => adapter.FindTopicNodes(receiver, Hash256.Zero, new[] { distance }, CancellationToken.None));
    }

    [Test]
    public async Task RegisterTopic_ShouldRejectInvalidTopicDistance([Values(0, 257)] int distance)
    {
        KademliaAdapter adapter = CreateAdapter();
        Node registrar = CreateNode(TestItem.PublicKeyB, 2);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => adapter.RegisterTopic(registrar, Hash256.Zero, new[] { distance }, ReadOnlyMemory<byte>.Empty, CancellationToken.None));
    }

    [Test]
    public void TryAcceptChallenge_ShouldLimitBurstPerIp()
    {
        KademliaAdapter adapter = CreateAdapter();
        IPEndPoint endpoint = IPEndPoint.Parse("192.0.2.1:30303");

        for (int i = 0; i < 16; i++)
        {
            Assert.That(adapter.TryAcceptChallenge(endpoint), Is.True);
        }

        Assert.That(adapter.TryAcceptChallenge(endpoint), Is.False);
    }

    [Test]
    public void AddressBurstLimiter_ConcurrentFirstUsePreservesBurstPerAddress([Values(1, 8, 16)] int burst)
    {
        AddressBurstLimiter limiter = new(burst, 8192, TimeSpan.FromHours(1));
        IPAddress[] addresses = [IPAddress.Parse("192.0.2.1"), IPAddress.Parse("192.0.2.2")];
        IPAddress[] mappedAddresses = [addresses[0].MapToIPv6(), addresses[1].MapToIPv6()];
        int[] accepted = new int[addresses.Length];

        Parallel.For(0, 256, i =>
        {
            int addressIndex = i % addresses.Length;
            IPAddress address = i % 4 < 2 ? addresses[addressIndex] : mappedAddresses[addressIndex];
            if (limiter.TryAccept(address))
            {
                Interlocked.Increment(ref accepted[addressIndex]);
            }
        });

        Assert.That(accepted, Is.All.EqualTo(burst));
    }

    [Test]
    public void TryGetKnownNode_ShouldUseExactHashLookup()
    {
        Node target = CreateNode(TestItem.PublicKeyB, 2);
        target.Enr = CreateEnr(TestItem.PrivateKeyB, IPAddress.Parse("8.8.8.8"));
        ConfigureStoredNode(target);

        KademliaAdapter adapter = CreateAdapter();

        bool result = adapter.TryGetKnownNode(target.Id.Hash.ValueHash256, out Node? knownNode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(knownNode, Is.SameAs(target));
        }

        _routingTable.Received(1).TryGet(Arg.Is<ValueHash256>(hash => hash == target.Id.Hash), out _);
        _kademlia.DidNotReceive().GetAllAtDistance(Arg.Any<int>());
        _kademlia.DidNotReceive().IterateNodes();
    }

    [Test]
    public void TryGetKnownNode_ShouldReturnExactVerificationState([Values] bool recordIsVerified)
    {
        Node current = CreateNode(TestItem.PublicKeyA, 1);
        Node target = CreateNode(TestItem.PublicKeyB, 2);
        NodeRecord targetRecord = CreateEnr(TestItem.PrivateKeyB, IPAddress.Parse("8.8.8.8"));
        if (recordIsVerified)
        {
            target.SetVerifiedEnr(targetRecord);
        }
        else
        {
            target.Enr = targetRecord;
        }

        ConfigureStoredNode(target);
        KademliaAdapter adapter = CreateAdapter(current);

        bool result = adapter.TryGetKnownNode(target.Id.Hash.ValueHash256, out Node? knownNode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(knownNode, Is.SameAs(target));
            Assert.That(knownNode!.Enr, Is.SameAs(targetRecord));
            Assert.That(knownNode.IsVerifiedEnr(targetRecord), Is.EqualTo(recordIsVerified));
            Assert.That(knownNode.HighestObservedEnrSequence, Is.EqualTo(recordIsVerified ? targetRecord.EnrSequence : 0));
        }
    }

    [Test]
    public void TryGetKnownNode_ShouldReturnObservedSequenceWithoutRecord()
    {
        Node current = CreateNode(TestItem.PublicKeyA, 1);
        Node target = CreateNode(TestItem.PublicKeyB, 2);
        target.ObserveEnrSequence(7);
        ConfigureStoredNode(target);
        KademliaAdapter adapter = CreateAdapter(current);

        bool result = adapter.TryGetKnownNode(target.Id.Hash.ValueHash256, out Node? knownNode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(knownNode, Is.SameAs(target));
            Assert.That(knownNode!.Enr, Is.Null);
            Assert.That(knownNode.HighestObservedEnrSequence, Is.EqualTo(7));
        }
    }

    [Test]
    public void GetChallengeEnrSequence_ShouldAdvertiseOnlyVerifiedRecordForExactEndpoint()
    {
        Node current = CreateNode(TestItem.PublicKeyA, 1);
        Node target = CreateNode(TestItem.PublicKeyB, 2);
        IPEndPoint endpoint = IPEndPoint.Parse("8.8.8.8:30303");
        NodeRecord targetRecord = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            endpoint.Address,
            tcpPort: null,
            udpPort: endpoint.Port);
        target.Enr = targetRecord;
        ConfigureStoredNode(target);
        KademliaAdapter adapter = CreateAdapter(current);

        Assert.That(adapter.GetChallengeEnrSequence(target.Id.Hash.ValueHash256, endpoint), Is.Zero);

        target.SetVerifiedEnr(targetRecord);
        target.ObserveEnrSequence(targetRecord.EnrSequence + 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapter.GetChallengeEnrSequence(target.Id.Hash.ValueHash256, endpoint), Is.EqualTo(target.HighestObservedEnrSequence));
            Assert.That(adapter.GetChallengeEnrSequence(target.Id.Hash.ValueHash256, new IPEndPoint(endpoint.Address, endpoint.Port + 1)), Is.Zero);
        }
    }

    [Test]
    public void GetFindNodeRecord_ShouldNotRelayRecordBelowAuthenticatedHighWater()
    {
        NodeRecord retainedRecord = CreateEnr(TestItem.PrivateKeyB, IPAddress.Parse("8.8.8.8"), enrSequence: 1);
        Node node = CreateNode(TestItem.PublicKeyB, 2);
        node.SetVerifiedEnr(retainedRecord);

        Assert.That(KademliaAdapter.GetFindNodeRecord(node, allowNonRoutableRelays: PeerAddressPermissions.None), Is.SameAs(retainedRecord));

        node.ObserveEnrSequence(2);

        Assert.That(KademliaAdapter.GetFindNodeRecord(node, allowNonRoutableRelays: PeerAddressPermissions.None), Is.Null);
    }

    [Test]
    public void HasDiscoveryEndpoint_ShouldRequireExactEndpoint()
    {
        IPEndPoint endpoint = IPEndPoint.Parse("172.19.0.2:30304");
        NodeRecord record = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            endpoint.Address,
            tcpPort: null,
            udpPort: endpoint.Port);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(KademliaAdapter.HasDiscoveryEndpoint(record, endpoint), Is.True);
            Assert.That(KademliaAdapter.HasDiscoveryEndpoint(record, new IPEndPoint(endpoint.Address.MapToIPv6(), endpoint.Port)), Is.True);
            Assert.That(KademliaAdapter.HasDiscoveryEndpoint(record, IPEndPoint.Parse("172.17.0.1:30304")), Is.False);
            Assert.That(KademliaAdapter.HasDiscoveryEndpoint(record, IPEndPoint.Parse("172.19.0.2:30305")), Is.False);
            Assert.That(KademliaAdapter.HasDiscoveryEndpoint(record, new IPEndPoint(endpoint.Address.MapToIPv6(), 30305)), Is.False);
        }
    }

    [Test]
    public void HasDiscoveryEndpoint_ShouldRejectNonIpv4IpEntry()
    {
        NodeRecord record = new();
        record.SetEntry(new NonIpv4IpEntry(IPAddress.Parse("2001:db8::c000:201")));
        record.SetEntry(new UdpEntry(30304));

        Assert.That(
            KademliaAdapter.HasDiscoveryEndpoint(record, IPEndPoint.Parse("192.0.2.1:30304")),
            Is.False);
    }

    [Test]
    public void HasDiscoveryEndpoint_ShouldMatchBothFamiliesInDualStackRecord()
    {
        IPAddress ip = IPAddress.Parse("172.19.0.2");
        IPAddress ip6 = IPAddress.Parse("2001:db8::1");
        NodeRecord record = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            ip,
            tcpPort: null,
            udpPort: 30304,
            configureExtras: enr =>
            {
                enr.SetEntry(new Ip6Entry(ip6));
                enr.SetEntry(new Udp6Entry(30305));
            });
        NodeRecord fallbackRecord = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            ip,
            tcpPort: null,
            udpPort: 30304,
            configureExtras: enr => enr.SetEntry(new Ip6Entry(ip6)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(KademliaAdapter.HasDiscoveryEndpoint(record, new IPEndPoint(ip, 30304)), Is.True);
            Assert.That(KademliaAdapter.HasDiscoveryEndpoint(record, new IPEndPoint(ip6, 30305)), Is.True);
            Assert.That(KademliaAdapter.HasDiscoveryEndpoint(record, new IPEndPoint(ip6, 30304)), Is.False);
            Assert.That(KademliaAdapter.HasDiscoveryEndpoint(fallbackRecord, new IPEndPoint(ip6, 30304)), Is.True);
        }
    }

    [TestCaseSource(nameof(AcceptableNodeRecordCases))]
    public void IsAcceptableNodeRecord_ShouldValidateRecord(AcceptableNodeRecordCase testCase)
    {
        NodeRecord record = CreateEnr(testCase.PrivateKey, testCase.IpAddress, includeEth2: testCase.IncludeEth2);

        Assert.That(
            KademliaAdapter.IsAcceptableNodeRecord(
                NodeRecord.FromEnrString(record.ToString()),
                testCase.ExpectedNodeId,
                testCase.AllowNonRoutable ? PeerAddressPermissions.All : PeerAddressPermissions.None),
            Is.EqualTo(testCase.ExpectedResult));
    }

    [TestCase(false, "8.8.8.8", 30304)]
    [TestCase(true, "2606:4700:4700::1111", 30305)]
    public void Discovery_endpoint_can_prefer_the_family_with_a_tcp_endpoint(bool preferTcp, string expectedIp, int expectedPort)
    {
        NodeRecord record = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyB, IPAddress.Parse("8.8.8.8"), tcpPort: null, udpPort: 30304,
            configureExtras: enr =>
            {
                enr.SetEntry(new Ip6Entry(IPAddress.Parse("2606:4700:4700::1111")));
                enr.SetEntry(new Tcp6Entry(30306));
                enr.SetEntry(new Udp6Entry(30305));
            });

        bool found = KademliaAdapter.TryGetAcceptableDiscoveryEndpoint(record, PeerAddressPermissions.None,
            listenerAddress: null, preferredEndpoint: null, out IPEndPoint? endpoint, preferTcp);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(endpoint, Is.EqualTo(new IPEndPoint(IPAddress.Parse(expectedIp), expectedPort)));
        }
    }

    [TestCase("10.0.0.1", "2606:4700:4700::1111", "::1", "2606:4700:4700::1111", 30306, 30305)]
    [TestCase("8.8.8.8", "fd00::1", "0.0.0.0", "8.8.8.8", 30303, 30304)]
    public void TryGetAcceptableNode_SelectsRoutableFamily(
        string ip,
        string ip6,
        string localIp,
        string expectedIp,
        int expectedTcpPort,
        int expectedUdpPort)
    {
        NodeRecord record = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            IPAddress.Parse(ip),
            tcpPort: 30303,
            udpPort: 30304,
            configureExtras: enr =>
            {
                enr.SetEntry(new Ip6Entry(IPAddress.Parse(ip6)));
                enr.SetEntry(new Tcp6Entry(30306));
                enr.SetEntry(new Udp6Entry(30305));
            });

        bool result = KademliaAdapter.TryGetAcceptableNode(
            record,
            allowNonRoutable: PeerAddressPermissions.None,
            localIp: IPAddress.Parse(localIp),
            node: out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(node, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node!.Host, Is.EqualTo(expectedIp));
            Assert.That(node.Port, Is.EqualTo(expectedTcpPort));
            Assert.That(node.DiscoveryPort, Is.EqualTo(expectedUdpPort));
            Assert.That(KademliaAdapter.IsAcceptableNodeRecord(record, node.Id.Hash, allowNonRoutable: PeerAddressPermissions.None), Is.True);
        }
    }

    [TestCase("[fe80::1]:30304", "fe80::1")]
    [TestCase("[fe80::1%3]:30304", "fe80::1")]
    [TestCase("8.8.8.8:30304", "8.8.8.8")]
    [TestCase("[::ffff:8.8.8.8]:30304", "8.8.8.8")]
    [TestCase("[fe80::1]:40404", null)]
    [TestCase("1.1.1.1:30304", null)]
    // A special-use source is not an acceptable endpoint, and the record's endpoint in the other family was never verified.
    [TestCase("[2002:c000:204::1]:30304", null, "8.8.8.8", "2002:c000:204::1")]
    [TestCase("[2001:0:4136:e378:8000:63bf:3fff:fdd2]:30304", null, "8.8.8.8", "2001:0:4136:e378:8000:63bf:3fff:fdd2")]
    [TestCase("[64:ff9b::808:808]:30304", null, "8.8.8.8", "64:ff9b::808:808")]
    [TestCase("198.18.0.1:30304", null, "198.18.0.1", "2606:4700:4700::1111")]
    [TestCase("[::ffff:198.18.0.1]:30304", null, "198.18.0.1", "2606:4700:4700::1111")]
    [TestCase("[2002:c000:204::1]:30304", null, "8.8.8.8", "2002:c000:204::1", false)]
    public void TryGetAcceptableNode_RequiresRecordToAdvertiseSourceEndpoint(
        string source,
        string? expectedHost,
        string recordIp = "8.8.8.8",
        string recordIp6 = "fe80::1",
        bool allowNonRoutable = true)
    {
        NodeRecord record = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            IPAddress.Parse(recordIp),
            tcpPort: 30303,
            udpPort: 30304,
            configureExtras: enr => enr.SetEntry(new Ip6Entry(IPAddress.Parse(recordIp6))));

        bool result = KademliaAdapter.TryGetAcceptableNode(
            record,
            allowNonRoutable ? PeerAddressPermissions.All : PeerAddressPermissions.None,
            localIp: IPAddress.IPv6Any,
            sourceEndpoint: IPEndPoint.Parse(source),
            node: out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(expectedHost is not null));
            Assert.That(node?.Host, Is.EqualTo(expectedHost));
            Assert.That(node?.DiscoveryPort, Is.EqualTo(expectedHost is null ? null : 30304));
        }
    }

    [Test]
    public async Task Handshake_StoresRecordOnlyWhenItAdvertisesPacketSource([Values] bool advertisesSource)
    {
        IPEndPoint source = IPEndPoint.Parse("8.8.8.8:30304");
        Node known = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, source);
        known.ValidatedProtocol = true;
        ConfigureStoredNode(known);
        NodeRecord remoteRecord = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            advertisesSource ? source.Address : IPAddress.Parse("1.1.1.1"),
            tcpPort: null,
            udpPort: source.Port);
        TaskCompletionSource<Node> admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _kademlia.When(kademlia => kademlia.AddOrRefresh(Arg.Any<Node>())).Do(call => admitted.TrySetResult(call.Arg<Node>()));
        TaskCompletionSource<byte[]> firstSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IDatagramSocket socket = Substitute.For<IDatagramSocket>();
        socket.SendToAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<IPEndPoint>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                firstSent.TrySetResult(call.Arg<ReadOnlyMemory<byte>>().ToArray());
                return ValueTask.CompletedTask;
            });
        DiscoveryV5Transport transport = new(LimboLogs.Instance);
        transport.BindSocket(socket);
        KademliaAdapter adapter = CreateAdapter(transport: transport);
        using PacketCodec remoteCodec = new(new InsecureProtectedPrivateKey(TestItem.PrivateKeyB), new CryptoRandom(), new EthereumEcdsa(0));
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(10));
        Task run = adapter.RunAsync(cancellation.Token);

        using (PingMsg ping = new(RequestId.From([1]), remoteRecord.EnrSequence))
        {
            transport.Receive(PooledUdpReceiveResult.Copy(remoteCodec.EncodeOrdinary(TestItem.PublicKeyA, new byte[16], ping, new byte[PacketCodec.NonceSize]), source));
        }

        byte[] whoAreYou = await firstSent.Task.WaitAsync(cancellation.Token);
        Assert.That(PacketCodec.TryDecode(whoAreYou, TestItem.PublicKeyB.Hash.Bytes, out Packet challengePacket), Is.True);
        byte[] handshake;
        using (challengePacket)
        using (Challenge challenge = remoteCodec.DecodeWhoAreYou(in challengePacket))
        using (PingMsg ping = new(RequestId.From([2]), remoteRecord.EnrSequence))
        {
            handshake = remoteCodec.EncodeHandshake(TestItem.PublicKeyA, challenge, ping, remoteRecord, out Session session);
            session.Dispose();
        }

        transport.Receive(PooledUdpReceiveResult.Copy(handshake, source));
        Node node = await admitted.Task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await run;
        await adapter.DisposeAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.DiscoveryAddress, Is.EqualTo(source));
            Assert.That(node.Enr?.ToString(), Is.EqualTo(advertisesSource ? remoteRecord.ToString() : null));
            Assert.That(node.HighestObservedEnrSequence, Is.EqualTo(remoteRecord.EnrSequence));
        }
    }

    [TestCase("0.0.0.0", "8.8.8.8")]
    [TestCase("::1", "2606:4700:4700::1111")]
    [TestCase("::", "8.8.8.8")]
    public void TryGetAcceptableNode_SelectsFamilyReachableByLocalListener(string localIp, string expectedIp)
    {
        NodeRecord record = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            IPAddress.Parse("8.8.8.8"),
            tcpPort: 30303,
            udpPort: 30304,
            configureExtras: enr =>
            {
                enr.SetEntry(new Ip6Entry(IPAddress.Parse("2606:4700:4700::1111")));
                enr.SetEntry(new Tcp6Entry(30306));
                enr.SetEntry(new Udp6Entry(30305));
            });

        bool result = KademliaAdapter.TryGetAcceptableNode(
            record,
            allowNonRoutable: PeerAddressPermissions.None,
            localIp: IPAddress.Parse(localIp),
            node: out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(node, Is.Not.Null);
        }
        Assert.That(node!.Host, Is.EqualTo(expectedIp));
    }

    [TestCase("0.0.0.0", "2001:4860:4860::8888")]
    [TestCase("::1", "8.8.8.8")]
    public void TryGetAcceptableNode_RejectsEndpointOutsideLocalListenerAddressFamily(string localIp, string remoteIp)
    {
        NodeRecord record = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            IPAddress.Parse(remoteIp),
            tcpPort: null,
            udpPort: 30304);

        bool result = KademliaAdapter.TryGetAcceptableNode(
            record,
            allowNonRoutable: PeerAddressPermissions.None,
            localIp: IPAddress.Parse(localIp),
            node: out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.False);
            Assert.That(node, Is.Null);
        }
    }

    [Test]
    public async Task RefreshRemoteRecord_DoesNotReplaceReachableRecordOrRefetchValidRecordWithoutUsableEndpoint()
    {
        NodeRecord record = CreateEnr(TestItem.PrivateKeyB, IPAddress.Parse("2001:db8::1"), enrSequence: 2);
        RejectingRefreshAdapter adapter = new(record);
        Node node = CreateNode(TestItem.PublicKeyB, 2);
        NodeRecord reachableRecord = CreateEnr(TestItem.PrivateKeyB, node.Address.Address, enrSequence: 1);
        node.Enr = reachableRecord;

        await adapter.Refresh(node, record.EnrSequence);
        await adapter.Refresh(node, record.EnrSequence);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapter.RequestCount, Is.EqualTo(1));
            Assert.That(node.Enr, Is.SameAs(reachableRecord));
            Assert.That(node.HighestObservedEnrSequence, Is.EqualTo(record.EnrSequence));
            Assert.That(node.RequestingEnrSequence, Is.Zero);
        }
    }

    [TestCase(true, 0)]
    [TestCase(false, 1)]
    public async Task RefreshRemoteRecord_TrustsOnlyExplicitlyVerifiedCachedSequence(
        bool cachedRecordIsVerified,
        int expectedRequestCount)
    {
        NodeRecord record = CreateEnr(TestItem.PrivateKeyB, IPAddress.Parse("2001:db8::1"), enrSequence: 2);
        RejectingRefreshAdapter adapter = new(record);
        Node node = CreateNode(TestItem.PublicKeyB, 2);
        if (cachedRecordIsVerified)
        {
            node.SetVerifiedEnr(record);
        }
        else
        {
            node.Enr = record;
        }

        await adapter.Refresh(node, record.EnrSequence);

        Assert.That(adapter.RequestCount, Is.EqualTo(expectedRequestCount));
    }

    [Test]
    public async Task RefreshRemoteRecord_StopsOnCancellationWhenAdvertisedSequenceAdvances([Values] bool alreadyCancelled)
    {
        using CancellationTokenSource cancellation = new();
        Node node = CreateNode(TestItem.PublicKeyB, 1);
        RejectingRefreshAdapter adapter = new(CreateEnr(TestItem.PrivateKeyB, IPAddress.Loopback));
        adapter.RecordResponse = (requestNode, sequence) =>
        {
            if (adapter.RequestCount == 1)
            {
                requestNode.TryRequestEnrSequence(sequence + 1);
                cancellation.Cancel();
            }
            return null;
        };
        if (alreadyCancelled) cancellation.Cancel();

        await adapter.Refresh(node, 2, cancellation.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapter.RequestCount, Is.EqualTo(alreadyCancelled ? 0 : 1));
            Assert.That(node.RequestingEnrSequence, Is.Zero);
        }
    }

    [Test]
    public void Auxiliary_selection_serves_only_first_eight_slots_in_order()
    {
        Node first = TopicTestNodes.Nodes(0, 1)[0];
        Node second = TopicTestNodes.Nodes(1, 1)[0];
        Node ninth = TopicTestNodes.Nodes(2, 1)[0];
        _kademlia.IterateNodes().Returns([first, second, ninth]);
        KademliaAdapter adapter = CreateAdapter();
        using Distances hints = new([255, 0, 257, 256, 256, 255, 0, 500, 254]);
        NodeRecord[] result = adapter.GetAuxiliaryRecords(Hash256.Zero, hints, TopicTestNodes.CreateNode(0));
        Assert.That(result, Is.EqualTo(new[] { second.Enr, first.Enr }));
    }

    private KademliaAdapter CreateAdapter(Node? currentNode = null, IPAddress? localIp = null, DiscoveryV5Transport? transport = null,
        TimeProvider? timeProvider = null)
    {
        currentNode ??= CreateNode(TestItem.PublicKeyA, 1);
        INodeRecordProvider nodeRecordProvider = Substitute.For<INodeRecordProvider>();
        nodeRecordProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<NodeRecord>(CreateEnr(TestItem.PrivateKeyB, IPAddress.Loopback)));
        IPAddress listenerAddress = localIp ?? IPAddress.Any;
        IIPResolver ipResolver = CreateIpResolver(listenerAddress);
        NetworkListenerState listenerState = CreateListenerState(ipResolver, listenerAddress);
        _packetCodec?.Dispose();
        _packetCodec = new PacketCodec(
            new InsecureProtectedPrivateKey(TestItem.PrivateKeyA),
            new CryptoRandom(),
            new EthereumEcdsa(0));

        KademliaAdapter adapter = new(
            new Lazy<IKademlia<PublicKey, Node>>(_kademlia),
            _routingTable,
            transport ?? new DiscoveryV5Transport(LimboLogs.Instance),
            _packetCodec,
            nodeRecordProvider,
            new DiscoveryConfig(),
            new KademliaConfig<Node> { CurrentNodeId = currentNode },
            new CryptoRandom(),
            ValueHash256KademliaDistance.Instance,
            new Lazy<INodeHealthTracker<Node>>(() => Substitute.For<INodeHealthTracker<Node>>()),
            TimeProvider.System,
            LimboLogs.Instance,
            listenerState, OwnPolicy(new PeerAddressPolicy(new IIPResolver.NethermindIp(IPAddress.Any, currentNode.DiscoveryAddress.Address),
                new LocalAddressSource(LimboLogs.Instance, () => []))))
        {
            RequestTimeProvider = timeProvider ?? TimeProvider.System
        };
        _adapters.Add(adapter);
        return adapter;
    }

    private void ConfigureStoredNode(Node node)
        => _routingTable.TryGet(Arg.Is<ValueHash256>(hash => hash == node.Id.Hash), out _).Returns(callInfo =>
        {
            callInfo[1] = node;
            return true;
        });

    private static Node CreateNode(PublicKey publicKey, int hostSuffix) =>
        new(publicKey, $"192.168.1.{hostSuffix}", 30303);

    private static NodeRecord CreateEnr(PrivateKey privateKey, IPAddress ipAddress, ulong enrSequence = 1, bool includeEth2 = false) =>
        TestEnrBuilder.BuildSigned(
            privateKey,
            ipAddress,
            tcpPort: null,
            enrSequence: enrSequence,
            configureExtras: includeEth2 ? static enr => enr.SetEntry(new TestEth2Entry()) : null);

    private static IIPResolver CreateIpResolver(IPAddress localIp)
    {
        IIPResolver ipResolver = Substitute.For<IIPResolver>();
        ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(new ValueTask<IIPResolver.NethermindIp>(
            new IIPResolver.NethermindIp(localIp, IPAddress.Loopback)));
        return ipResolver;
    }

    private static NetworkListenerState CreateListenerState(IIPResolver ipResolver, IPAddress address)
    {
        NetworkListenerState listenerState = new(
            new NetworkConfig { LocalIp = address.ToString() },
            ipResolver,
            LimboLogs.Instance);
        listenerState.SetRlpxAddress(address);
        listenerState.SetDiscoveryAddress(address);
        return listenerState;
    }

    private static IEnumerable<TestCaseData> AcceptableNodeRecordCases()
    {
        yield return new TestCaseData(new AcceptableNodeRecordCase(
            TestItem.PrivateKeyB,
            IPAddress.Parse("192.0.2.1"),
            TestItem.PrivateKeyB.PublicKey.Hash,
            AllowNonRoutable: true,
            IncludeEth2: false,
            ExpectedResult: false)).SetName("Rejects special-use record");
        yield return new TestCaseData(new AcceptableNodeRecordCase(
            TestItem.PrivateKeyB,
            IPAddress.Parse("8.8.8.8"),
            TestItem.PrivateKeyA.PublicKey.Hash,
            AllowNonRoutable: false,
            IncludeEth2: false,
            ExpectedResult: false)).SetName("Rejects node-id mismatch");
        yield return new TestCaseData(new AcceptableNodeRecordCase(
            TestItem.PrivateKeyB,
            IPAddress.Loopback,
            TestItem.PrivateKeyB.PublicKey.Hash,
            AllowNonRoutable: true,
            IncludeEth2: false,
            ExpectedResult: true)).SetName("Allows non-routable when requested");
        yield return new TestCaseData(new AcceptableNodeRecordCase(
            TestItem.PrivateKeyB,
            IPAddress.Parse("8.8.8.8"),
            TestItem.PrivateKeyB.PublicKey.Hash,
            AllowNonRoutable: false,
            IncludeEth2: true,
            ExpectedResult: true)).SetName("Allows consensus-only routing record");
    }

    private sealed class RejectingRefreshAdapter(NodeRecord record)
        : KademliaAdapterBase(
            "test",
            LimboLogs.Instance.GetClassLogger<RejectingRefreshAdapter>(),
            CreateListenerState(CreateIpResolver(IPAddress.Any), IPAddress.Any))
    {
        public int RequestCount { get; private set; }
        public Func<Node, ulong, NodeRecord?>? RecordResponse { get; set; }

        public Task Refresh(Node node, ulong sequence, CancellationToken token = default)
            => RefreshRemoteRecordIfNewer(node, sequence, token);

        protected override ValueTask<NodeRecord?> RequestRemoteRecord(Node node, ulong requestedSequence, CancellationToken token)
        {
            RequestCount++;
            return new ValueTask<NodeRecord?>(RecordResponse is null ? record : RecordResponse(node, requestedSequence));
        }

        protected override bool TryCreateNodeFromEnr(
            Node currentNode,
            NodeRecord refreshedRecord,
            [NotNullWhen(true)] out Node? refreshedNode)
        {
            refreshedNode = null;
            return false;
        }

        protected override void AddOrRefreshRemoteNode(Node node)
        {
        }
    }

    public readonly record struct AcceptableNodeRecordCase(
        PrivateKey PrivateKey,
        IPAddress IpAddress,
        Hash256 ExpectedNodeId,
        bool AllowNonRoutable,
        bool IncludeEth2,
        bool ExpectedResult);

    private sealed class NonIpv4IpEntry(IPAddress ipAddress) : Ip6Entry(ipAddress)
    {
        public override string Key => EnrContentKey.Ip;
    }
}
