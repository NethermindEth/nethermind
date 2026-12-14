// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Enr;
using Nethermind.Network.Discovery.Discv5;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Discovery.Discv5.Packets;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Discv5;

public class WireTests
{
    [Test]
    [CancelAfter(10_000)]
    public async Task Topic_registration_binds_source_ip_and_serves_the_admitted_record([Values] bool matchesSource, CancellationToken token)
    {
        IPEndPoint source = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint destination = IPEndPoint.Parse("127.0.0.1:10001");
        await using TestPeer advertiser = CreatePeer(TestItem.PrivateKeyA, source, recordIp: matchesSource ? source.Address : IPAddress.Parse("127.0.0.2"), topics: true);
        await using TestPeer registrar = CreatePeer(TestItem.PrivateKeyB, destination, topics: true);
        await using TestPeer discoverer = CreatePeer(TestItem.PrivateKeyC, IPEndPoint.Parse("127.0.0.1:10002"), topics: true);
        Node receiver = new(TestItem.PublicKeyB, destination) { Enr = registrar.NodeRecordProvider.Current };
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task workers = Task.WhenAll(advertiser.Adapter.RunAsync(stop.Token), registrar.Adapter.RunAsync(stop.Token), discoverer.Adapter.RunAsync(stop.Token));
        try
        {
            Task<TopicRegistrationResult?> register = advertiser.Adapter.RegisterTopic(receiver, TestItem.KeccakA, default, default, token);
            await PumpUntilComplete(register, advertiser, registrar, token);
            TopicRegistrationResult confirmation = await register ?? throw new AssertionException("Missing REGCONFIRMATION");
            Task<TopicQueryResult?> query = discoverer.Adapter.FindTopicNodes(receiver, TestItem.KeccakA, default, token);
            await PumpUntilComplete(query, discoverer, registrar, token);
            TopicQueryResult result = await query ?? throw new AssertionException("Missing TOPICNODES");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(confirmation.IsAdmitted, Is.EqualTo(matchesSource));
                Assert.That(confirmation.Ticket, Is.Empty);
                Assert.That(confirmation.WaitTime, Is.EqualTo(matchesSource ? TimeSpan.FromMinutes(15) : TimeSpan.Zero));
                Assert.That(result.IsComplete, Is.True);
                Assert.That(result.Advertisers, Has.Length.EqualTo(matchesSource ? 1 : 0));
            }
            if (matchesSource)
            {
                Assert.That(result.Advertisers[0].Enr?.ToRlpBytes(), Is.EqualTo(advertiser.NodeRecordProvider.Current.ToRlpBytes()));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await workers;
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Concurrent_topic_requests_share_the_initial_handshake(CancellationToken token)
    {
        await using TestPeer peer = CreatePeer(TestItem.PrivateKeyA, IPEndPoint.Parse("127.0.0.1:10000"), topics: true);
        await using TestPeer registrar = CreatePeer(TestItem.PrivateKeyB, IPEndPoint.Parse("127.0.0.1:10001"), topics: true);
        Node receiver = new(TestItem.PublicKeyB, registrar.Endpoint) { Enr = registrar.NodeRecordProvider.Current };
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task workers = Task.WhenAll(peer.Adapter.RunAsync(stop.Token), registrar.Adapter.RunAsync(stop.Token));
        try
        {
            Task<TopicRegistrationResult?> register = peer.Adapter.RegisterTopic(receiver, TestItem.KeccakA, default, default, token);
            Task<TopicQueryResult?> query = peer.Adapter.FindTopicNodes(receiver, TestItem.KeccakA, default, token);
            int initialPackets = peer.Outbound.Sent.Count;
            await PumpUntilComplete(Task.WhenAll(register, query), peer, registrar, token);
            using IDisposable scope = Assert.EnterMultipleScope();
            Assert.That(initialPackets, Is.EqualTo(1));
            Assert.That((await register)?.IsAdmitted, Is.True);
            Assert.That((await query)?.IsComplete, Is.True);
        }
        finally
        {
            await stop.CancelAsync();
            await workers;
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Auxiliary_nodes_without_confirmation_do_not_refresh_registrar_liveness(CancellationToken token)
    {
        await using TestPeer peer = CreatePeer(TestItem.PrivateKeyA, IPEndPoint.Parse("127.0.0.1:10000"), topics: true);
        await using TestPeer registrar = CreatePeer(TestItem.PrivateKeyB, IPEndPoint.Parse("127.0.0.1:10001"), topics: true);
        Node receiver = new(TestItem.PublicKeyB, registrar.Endpoint) { Enr = registrar.NodeRecordProvider.Current };
        Node auxiliary = TopicTestNodes.CreateNode(7);
        registrar.Kademlia.IterateNodes().Returns([auxiliary]);
        int distance = ValueHash256KademliaDistance.Instance.CalculateLogDistance(Hash256.Zero.ValueHash256, auxiliary.Id.Hash.ValueHash256);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task workers = Task.WhenAll(peer.Adapter.RunAsync(stop.Token), registrar.Adapter.RunAsync(stop.Token));
        try
        {
            Task<TopicRegistrationResult?> register = peer.Adapter.RegisterTopic(receiver, Hash256.Zero, new[] { distance }, default, token);
            Pump(peer, registrar);
            while (registrar.Outbound.Sent.IsEmpty) await Task.Delay(1, token);
            Pump(registrar, peer);
            while (registrar.Outbound.Sent.Count < 2 && !register.IsCompleted)
            {
                Pump(peer, registrar);
                await Task.Delay(1, token);
            }

            Assert.That(registrar.Outbound.Sent, Has.Count.EqualTo(2));
            registrar.Outbound.Sent.TryDequeue(out _);
            Pump(registrar, peer);
            Assert.That(await register, Is.Null);
            peer.Health.Received(1).OnRequestFailed(receiver);
            peer.Kademlia.DidNotReceive().AddOrRefresh(Arg.Any<Node>());
        }
        finally
        {
            await stop.CancelAsync();
            await workers;
        }
    }

    [Test]
    [CancelAfter(10000)]
    public async Task Ping_timeout_does_not_throw_but_caller_cancellation_does(CancellationToken token)
    {
        await using TestPeer peer = CreatePeer(TestItem.PrivateKeyA, IPEndPoint.Parse("127.0.0.1:10000"), pingTimeout: 100);
        Node remote = new(TestItem.PublicKeyB, IPEndPoint.Parse("127.0.0.1:10001"));
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        System.Threading.AsyncLocal<bool> observing = new() { Value = true };
        int exceptions = 0;
        void OnException(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
        {
            if (observing.Value && args.Exception is OperationCanceledException) Interlocked.Increment(ref exceptions);
        }

        AppDomain.CurrentDomain.FirstChanceException += OnException;
        bool result;
        try
        {
            result = await peer.Adapter.Ping(remote, caller.Token);
        }
        finally
        {
            observing.Value = false;
            AppDomain.CurrentDomain.FirstChanceException -= OnException;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.False);
            Assert.That(exceptions, Is.Zero);
        }

        Task<bool> cancelled = peer.Adapter.Ping(remote, caller.Token);
        await caller.CancelAsync();
        Assert.That(async () => await cancelled, Throws.InstanceOf<OperationCanceledException>());
        peer.Kademlia.DidNotReceive().AddOrRefresh(Arg.Any<Node>());
    }

    [Test]
    public async Task Ping_Completes_After_WhoAreYou_Handshake()
    {
        IPEndPoint endpointA = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint endpointB = IPEndPoint.Parse("127.0.0.1:10001");
        await using TestPeer peerA = CreatePeer(TestItem.PrivateKeyA, endpointA);
        await using TestPeer peerB = CreatePeer(TestItem.PrivateKeyB, endpointB);
        Node nodeB = new(TestItem.PrivateKeyB.PublicKey, endpointB)
        {
            Enr = peerB.NodeRecordProvider.Current
        };

        using CancellationTokenSource cancellationSource = new(10_000);
        Task runA = peerA.Adapter.RunAsync(cancellationSource.Token);
        Task runB = peerB.Adapter.RunAsync(cancellationSource.Token);

        Task pingTask = peerA.Adapter.Ping(nodeB, cancellationSource.Token);
        await PumpUntilComplete(pingTask, peerA, peerB, cancellationSource.Token);
        await pingTask;

        await cancellationSource.CancelAsync();
        await Task.WhenAll(runA, runB);

        peerA.Kademlia.Received().AddOrRefresh(Arg.Is<Node>(node => node.Id.Equals(TestItem.PrivateKeyB.PublicKey) && HasEnr(node)));
        peerB.Kademlia.Received().AddOrRefresh(Arg.Is<Node>(node => node.Id.Equals(TestItem.PrivateKeyA.PublicKey) && HasEnr(node)));
    }

    [Test]
    public async Task Ping_Rehandshakes_After_RemoteSessionLost()
    {
        IPEndPoint endpointA = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint endpointB = IPEndPoint.Parse("127.0.0.1:10001");
        await using TestPeer peerA = CreatePeer(TestItem.PrivateKeyA, endpointA);
        await using TestPeer peerB = CreatePeer(TestItem.PrivateKeyB, endpointB);
        Node nodeB = new(TestItem.PrivateKeyB.PublicKey, endpointB)
        {
            Enr = peerB.NodeRecordProvider.Current
        };

        using CancellationTokenSource cancellationSourceA = new(10_000);
        using CancellationTokenSource cancellationSourceB = new(10_000);
        Task runA = peerA.Adapter.RunAsync(cancellationSourceA.Token);
        Task runB = peerB.Adapter.RunAsync(cancellationSourceB.Token);

        Task firstPing = peerA.Adapter.Ping(nodeB, cancellationSourceA.Token);
        await PumpUntilComplete(firstPing, peerA, peerB, cancellationSourceA.Token);
        await firstPing;

        await cancellationSourceB.CancelAsync();
        await runB;

        await using TestPeer restartedPeerB = CreatePeer(TestItem.PrivateKeyB, endpointB);
        using CancellationTokenSource cancellationSourceRestartedB = new(10_000);
        Task runRestartedB = restartedPeerB.Adapter.RunAsync(cancellationSourceRestartedB.Token);

        Task secondPing = peerA.Adapter.Ping(nodeB, cancellationSourceA.Token);
        await PumpUntilComplete(secondPing, peerA, restartedPeerB, cancellationSourceA.Token);
        await secondPing;

        await cancellationSourceA.CancelAsync();
        await cancellationSourceRestartedB.CancelAsync();
        await Task.WhenAll(runA, runRestartedB);
    }

    [Test]
    public async Task Ping_Refreshes_RemoteRecord_When_Pong_Advertises_Newer_Sequence()
    {
        IPEndPoint endpointA = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint endpointB = IPEndPoint.Parse("127.0.0.1:10001");
        await using TestPeer peerA = CreatePeer(TestItem.PrivateKeyA, endpointA);
        await using TestPeer peerB = CreatePeer(TestItem.PrivateKeyB, endpointB, enrSequence: 2);
        NodeRecord staleRecord = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            endpointB.Address,
            tcpPort: endpointB.Port,
            udpPort: endpointB.Port,
            enrSequence: 1);
        Node nodeB = new(TestItem.PrivateKeyB.PublicKey, endpointB)
        {
            Enr = staleRecord
        };

        using CancellationTokenSource cancellationSource = new(10_000);
        Task runA = peerA.Adapter.RunAsync(cancellationSource.Token);
        Task runB = peerB.Adapter.RunAsync(cancellationSource.Token);

        Task pingTask = peerA.Adapter.Ping(nodeB, cancellationSource.Token);
        await PumpUntilComplete(pingTask, peerA, peerB, cancellationSource.Token);
        await pingTask;
        await PumpUntil(
            () => HasReceivedNodeWithEnrSequence(peerA.Kademlia, TestItem.PrivateKeyB.PublicKey, peerB.NodeRecordProvider.Current.EnrSequence),
            peerA,
            peerB,
            cancellationSource.Token);

        await cancellationSource.CancelAsync();
        await Task.WhenAll(runA, runB);

        Assert.That(
            HasReceivedNodeWithEnrSequence(peerA.Kademlia, TestItem.PrivateKeyB.PublicKey, peerB.NodeRecordProvider.Current.EnrSequence),
            Is.True);
    }

    [Test]
    public async Task Ping_Completes_With_HandshakeRecord_WithoutEndpoint()
    {
        IPEndPoint endpointA = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint endpointB = IPEndPoint.Parse("127.0.0.1:10001");
        await using TestPeer peerA = CreatePeer(TestItem.PrivateKeyA, endpointA, includeEndpointInRecord: false);
        await using TestPeer peerB = CreatePeer(TestItem.PrivateKeyB, endpointB);
        Node nodeB = new(TestItem.PrivateKeyB.PublicKey, endpointB)
        {
            Enr = peerB.NodeRecordProvider.Current
        };

        using CancellationTokenSource cancellationSource = new(10_000);
        Task runA = peerA.Adapter.RunAsync(cancellationSource.Token);
        Task runB = peerB.Adapter.RunAsync(cancellationSource.Token);

        Task pingTask = peerA.Adapter.Ping(nodeB, cancellationSource.Token);
        await PumpUntilComplete(pingTask, peerA, peerB, cancellationSource.Token);
        await pingTask;

        await cancellationSource.CancelAsync();
        await Task.WhenAll(runA, runB);

        peerB.Kademlia.Received().AddOrRefresh(Arg.Is<Node>(node =>
            node.Id.Equals(TestItem.PrivateKeyA.PublicKey) &&
            !HasEnr(node) &&
            node.HighestObservedEnrSequence == peerA.NodeRecordProvider.Current.EnrSequence));
    }

    [TestCase(false, null, false, false)]
    [TestCase(true, null, true, false)]
    [TestCase(true, "2001:db8::2", false, false)]
    [TestCase(true, "2001:db8::2", false, true)]
    public async Task FindNeighbours_HandshakePreservesVerifiedEnrStateOnKnownNode(
        bool includeEndpointInRecord,
        string? recordIp,
        bool expectRecordReplacement,
        bool knownAsReplacement)
    {
        IPEndPoint endpointA = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint endpointB = IPEndPoint.Parse("127.0.0.1:10001");
        NodeRecord reachableRecord = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyA,
            endpointA.Address,
            tcpPort: endpointA.Port,
            udpPort: endpointA.Port,
            enrSequence: 1);
        Node knownNodeA = new(TestItem.PrivateKeyA.PublicKey, endpointA);
        knownNodeA.SetVerifiedEnr(reachableRecord);
        BoundedDistanceKademlia tableB = new(TestItem.PrivateKeyB.PublicKey.Hash, capacityPerDistance: 16);
        if (knownAsReplacement)
        {
            tableB.AddReplacement(knownNodeA);
        }
        else
        {
            tableB.AddOrRefresh(knownNodeA);
        }

        await using TestPeer peerA = CreatePeer(
            TestItem.PrivateKeyA,
            endpointA,
            includeEndpointInRecord,
            enrSequence: 2,
            recordIp: recordIp is null ? null : IPAddress.Parse(recordIp));
        await using TestPeer peerB = CreatePeer(TestItem.PrivateKeyB, endpointB, kademlia: tableB);
        Node nodeB = new(TestItem.PrivateKeyB.PublicKey, endpointB)
        {
            Enr = peerB.NodeRecordProvider.Current
        };

        using CancellationTokenSource cancellationSource = new(10_000);
        Task runA = peerA.Adapter.RunAsync(cancellationSource.Token);
        Task runB = peerB.Adapter.RunAsync(cancellationSource.Token);

        Task<Node[]?> findTask = peerA.Adapter.FindNeighbours(nodeB, TestItem.PrivateKeyC.PublicKey, cancellationSource.Token);
        await PumpUntilComplete(findTask, peerA, peerB, cancellationSource.Token);
        Node[]? nodes = await findTask;

        await cancellationSource.CancelAsync();
        await Task.WhenAll(runA, runB);

        Assert.That(nodes, Is.Not.Null);
        NodeRecord knownEnr = knownNodeA.Enr ?? throw new AssertionException("Expected the known node to retain its ENR.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(knownEnr.EnrSequence, Is.EqualTo(expectRecordReplacement ? 2 : 1));
            Assert.That(knownNodeA.IsVerifiedEnr(knownEnr), Is.True);
            Assert.That(knownNodeA.HighestObservedEnrSequence, Is.EqualTo(peerA.NodeRecordProvider.Current.EnrSequence));
        }
    }

    [Test]
    public async Task Ping_CachesEndpointlessSelfRecordSequenceWithoutRefetching()
    {
        IPEndPoint endpointA = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint endpointB = IPEndPoint.Parse("127.0.0.1:10001");
        NodeRecord reachableRecord = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyB,
            endpointB.Address,
            tcpPort: endpointB.Port,
            udpPort: endpointB.Port,
            enrSequence: 1);
        Node knownNodeB = new(TestItem.PrivateKeyB.PublicKey, endpointB);
        knownNodeB.SetVerifiedEnr(reachableRecord);
        BoundedDistanceKademlia tableA = new(TestItem.PrivateKeyA.PublicKey.Hash, capacityPerDistance: 16);
        tableA.AddOrRefresh(knownNodeB);

        await using TestPeer peerA = CreatePeer(TestItem.PrivateKeyA, endpointA, kademlia: tableA);
        await using TestPeer peerB = CreatePeer(
            TestItem.PrivateKeyB,
            endpointB,
            includeEndpointInRecord: false,
            enrSequence: 2);

        using CancellationTokenSource cancellationSource = new(10_000);
        Task runA = peerA.Adapter.RunAsync(cancellationSource.Token);
        Task runB = peerB.Adapter.RunAsync(cancellationSource.Token);

        Task firstPing = peerA.Adapter.Ping(knownNodeB, cancellationSource.Token);
        await PumpUntilComplete(firstPing, peerA, peerB, cancellationSource.Token);
        await firstPing;
        await PumpUntil(
            () => FindNode(tableA, TestItem.PrivateKeyB.PublicKey).HighestObservedEnrSequence == 2,
            peerA,
            peerB,
            cancellationSource.Token);
        int requestsAfterFirstPing = peerB.NodeRecordProvider.RequestCount;

        Node cachedNode = FindNode(tableA, TestItem.PrivateKeyB.PublicKey);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cachedNode.Enr, Is.SameAs(reachableRecord));
            Assert.That(cachedNode.IsVerifiedEnr(reachableRecord), Is.True);
            Assert.That(cachedNode.HighestObservedEnrSequence, Is.EqualTo(2));
        }

        Task secondPing = peerA.Adapter.Ping(cachedNode, cancellationSource.Token);
        await PumpUntilComplete(secondPing, peerA, peerB, cancellationSource.Token);
        await secondPing;

        await cancellationSource.CancelAsync();
        await Task.WhenAll(runA, runB);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peerB.NodeRecordProvider.RequestCount, Is.EqualTo(requestsAfterFirstPing + 1));
            Assert.That(FindNode(tableA, TestItem.PrivateKeyB.PublicKey).HighestObservedEnrSequence, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task InboundPing_Starts_EndpointCheck_PingBack()
    {
        IPEndPoint endpointA = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint endpointB = IPEndPoint.Parse("127.0.0.1:10001");
        await using TestPeer peerA = CreatePeer(TestItem.PrivateKeyA, endpointA);
        await using TestPeer peerB = CreatePeer(TestItem.PrivateKeyB, endpointB);
        Node nodeB = new(TestItem.PrivateKeyB.PublicKey, endpointB)
        {
            Enr = peerB.NodeRecordProvider.Current
        };

        using CancellationTokenSource cancellationSource = new(10_000);
        Task runA = peerA.Adapter.RunAsync(cancellationSource.Token);
        Task runB = peerB.Adapter.RunAsync(cancellationSource.Token);

        Task pingTask = peerA.Adapter.Ping(nodeB, cancellationSource.Token);
        await PumpUntilComplete(pingTask, peerA, peerB, cancellationSource.Token);
        await pingTask;

        await PumpUntil(
            () => peerB.Kademlia.ReceivedCallsMatching(
                kademlia => kademlia.AddOrRefresh(Arg.Is<Node>(node => node.Id.Equals(TestItem.PrivateKeyA.PublicKey))),
                requiredNumberOfCalls: 2,
                maxNumberOfCalls: int.MaxValue),
            peerA,
            peerB,
            cancellationSource.Token);

        await cancellationSource.CancelAsync();
        await Task.WhenAll(runA, runB);
    }

    [Test]
    public async Task FindNeighbours_Returns_Records_At_Requested_Distance()
    {
        IPEndPoint endpointA = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint endpointB = IPEndPoint.Parse("127.0.0.1:10001");
        IPEndPoint endpointC = IPEndPoint.Parse("127.0.0.1:10002");
        await using TestPeer peerA = CreatePeer(TestItem.PrivateKeyA, endpointA);
        await using TestPeer peerB = CreatePeer(TestItem.PrivateKeyB, endpointB);
        await using TestPeer peerC = CreatePeer(TestItem.PrivateKeyC, endpointC);
        Node nodeB = new(TestItem.PrivateKeyB.PublicKey, endpointB)
        {
            Enr = peerB.NodeRecordProvider.Current
        };
        Node nodeC = new(TestItem.PrivateKeyC.PublicKey, endpointC)
        {
            Enr = peerC.NodeRecordProvider.Current
        };
        using Distances requestedDistances = peerA.Adapter.GetLookupDistances(nodeB, TestItem.PrivateKeyC.PublicKey);
        for (int i = 0; i < requestedDistances.Count; i++)
        {
            peerB.Kademlia.GetAllAtDistance(requestedDistances[i]).Returns([]);
        }

        peerB.Kademlia.GetAllAtDistance(requestedDistances[0]).Returns([nodeC]);

        using CancellationTokenSource cancellationSource = new(10_000);
        Task runA = peerA.Adapter.RunAsync(cancellationSource.Token);
        Task runB = peerB.Adapter.RunAsync(cancellationSource.Token);

        Task<Node[]?> findTask = peerA.Adapter.FindNeighbours(nodeB, TestItem.PrivateKeyC.PublicKey, cancellationSource.Token);
        await PumpUntilComplete(findTask, peerA, peerB, cancellationSource.Token);
        Node[]? nodes = await findTask;

        await cancellationSource.CancelAsync();
        await Task.WhenAll(runA, runB);

        Assert.That(nodes, Is.Not.Null);
        Assert.That(nodes, Has.Length.EqualTo(1));
        Assert.That(nodes![0].Id, Is.EqualTo(TestItem.PrivateKeyC.PublicKey));
        peerA.Kademlia.Received().AddOrRefresh(Arg.Is<Node>(node => node.Id.Equals(TestItem.PrivateKeyC.PublicKey)));
    }

    [Test]
    public async Task FindNeighbours_ShouldPreferValidatedRecords_WhenBucketHasMoreThanResponseLimit()
    {
        IPEndPoint endpointA = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint endpointB = IPEndPoint.Parse("127.0.0.1:10001");
        await using TestPeer peerA = CreatePeer(TestItem.PrivateKeyA, endpointA);
        await using TestPeer peerB = CreatePeer(TestItem.PrivateKeyB, endpointB);
        Node nodeB = new(TestItem.PrivateKeyB.PublicKey, endpointB)
        {
            Enr = peerB.NodeRecordProvider.Current
        };

        Node[] bucketNodes = new Node[17];
        for (int i = 0; i < 16; i++)
        {
            bucketNodes[i] = CreateSignedNode(TestItem.PrivateKeys[i], IPEndPoint.Parse($"127.0.0.1:{11000 + i}"));
        }

        Node validatedNode = CreateSignedNode(TestItem.PrivateKeyD, IPEndPoint.Parse("127.0.0.1:12000"));
        validatedNode.ValidatedProtocol = true;
        bucketNodes[^1] = validatedNode;

        using Distances requestedDistances = peerA.Adapter.GetLookupDistances(nodeB, validatedNode.Id);
        for (int i = 0; i < requestedDistances.Count; i++)
        {
            peerB.Kademlia.GetAllAtDistance(requestedDistances[i]).Returns([]);
        }

        peerB.Kademlia.GetAllAtDistance(requestedDistances[0]).Returns(bucketNodes);

        using CancellationTokenSource cancellationSource = new(10_000);
        Task runA = peerA.Adapter.RunAsync(cancellationSource.Token);
        Task runB = peerB.Adapter.RunAsync(cancellationSource.Token);

        Task<Node[]?> findTask = peerA.Adapter.FindNeighbours(nodeB, validatedNode.Id, cancellationSource.Token);
        await PumpUntilComplete(findTask, peerA, peerB, cancellationSource.Token);
        Node[]? nodes = await findTask;

        await cancellationSource.CancelAsync();
        await Task.WhenAll(runA, runB);

        Assert.That(nodes, Is.Not.Null);
        Assert.That(nodes, Has.Length.LessThanOrEqualTo(16));
        Assert.That(nodes, Has.One.Matches<Node>(node => node?.Id.Equals(validatedNode.Id) == true));
    }

    [Test]
    public async Task EndpointCheck_ShouldAdmitValidatedNode_WhenBucketPromotesUnvalidatedReplacement()
    {
        IPEndPoint endpointA = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint endpointB = IPEndPoint.Parse("127.0.0.1:10001");
        IPEndPoint endpointC = IPEndPoint.Parse("127.0.0.1:10002");
        FindKeysAtSameDistance(
            TestItem.PrivateKeyA.PublicKey.Hash,
            out PrivateKey staleKey,
            out PrivateKey replacementKey,
            out PrivateKey liveKey);

        BoundedDistanceKademlia table = new(TestItem.PrivateKeyA.PublicKey.Hash, capacityPerDistance: 1);
        Node staleNode = CreateSignedNode(staleKey, IPEndPoint.Parse("127.0.0.1:11000"));
        Node replacementNode = CreateSignedNode(replacementKey, IPEndPoint.Parse("127.0.0.1:11001"));
        table.AddOrRefresh(staleNode);
        table.AddReplacement(replacementNode);

        await using TestPeer peerA = CreatePeer(TestItem.PrivateKeyA, endpointA, kademlia: table, bucketSize: 1);
        await using TestPeer peerB = CreatePeer(liveKey, endpointB);
        await using TestPeer peerC = CreatePeer(TestItem.PrivateKeyC, endpointC);
        Node nodeA = new(TestItem.PrivateKeyA.PublicKey, endpointA)
        {
            Enr = peerA.NodeRecordProvider.Current
        };

        using CancellationTokenSource cancellationSource = new(10_000);
        Task runA = peerA.Adapter.RunAsync(cancellationSource.Token);
        Task runB = peerB.Adapter.RunAsync(cancellationSource.Token);
        Task runC = peerC.Adapter.RunAsync(cancellationSource.Token);

        Task pingTask = peerB.Adapter.Ping(nodeA, cancellationSource.Token);
        await PumpUntilComplete(pingTask, peerB, peerA, cancellationSource.Token);
        await pingTask;
        await PumpUntil(
            () => table.Contains(liveKey.PublicKey) && !table.Contains(replacementKey.PublicKey),
            peerA,
            peerB,
            cancellationSource.Token);

        Task<Node[]?> findTask = peerC.Adapter.FindNeighbours(nodeA, liveKey.PublicKey, cancellationSource.Token);
        await PumpUntilComplete(findTask, peerC, peerA, cancellationSource.Token);
        Node[]? nodes = await findTask;

        await cancellationSource.CancelAsync();
        await Task.WhenAll(runA, runB, runC);

        Assert.That(nodes, Is.Not.Null);
        Assert.That(nodes, Has.One.Matches<Node>(node => node?.Id.Equals(liveKey.PublicKey) == true));
    }

    [Test]
    [CancelAfter(10000)]
    public async Task EndpointCheck_ShouldEvictOnlyFromValidatedNodeBucket(CancellationToken token)
    {
        IPEndPoint endpointA = IPEndPoint.Parse("127.0.0.1:10000");
        IPEndPoint endpointB = IPEndPoint.Parse("127.0.0.1:10001");
        Hash256 currentNodeHash = TestItem.PrivateKeyA.PublicKey.Hash;
        // With K = 2 and Beta = 1, the farthest distance splits into two leaf buckets on the second bit.
        // GetAllAtDistance lists the bucket of the second bit 0 first, so the sibling bucket sits at the end.
        PrivateKey[] ownBucketKeys = FindFarthestKeys(currentNodeHash, secondBit: false, count: 5);
        PrivateKey[] siblingBucketKeys = FindFarthestKeys(currentNodeHash, secondBit: true, count: 2);
        PrivateKey competingKey = ownBucketKeys[2];
        PrivateKey liveKey = ownBucketKeys[4];
        Node currentNode = new(TestItem.PrivateKeyA.PublicKey, endpointA, true);
        BucketTreeKademlia table = new(DiscoveryKademliaConfigFactory.Create(
            currentNode,
            [],
            new DiscoveryConfig { BucketSize = 2, BitsPerHop = 1 }));
        Node[] honestNodes =
        [
            CreateSignedNode(ownBucketKeys[0], IPEndPoint.Parse("127.0.0.1:11000")),
            CreateSignedNode(ownBucketKeys[1], IPEndPoint.Parse("127.0.0.1:11001")),
            CreateSignedNode(siblingBucketKeys[0], IPEndPoint.Parse("127.0.0.1:11002")),
            CreateSignedNode(siblingBucketKeys[1], IPEndPoint.Parse("127.0.0.1:11003")),
            // The own bucket is full, so these nodes fill its replacement cache and the live node finds no room there.
            CreateSignedNode(competingKey, IPEndPoint.Parse("127.0.0.1:11004")),
            CreateSignedNode(ownBucketKeys[3], IPEndPoint.Parse("127.0.0.1:11005"))
        ];
        foreach (Node honestNode in honestNodes)
        {
            table.AddOrRefresh(honestNode);
        }

        await using TestPeer peerA = CreatePeer(TestItem.PrivateKeyA, endpointA, kademlia: table, bucketSize: 2);
        await using TestPeer peerB = CreatePeer(liveKey, endpointB);
        Node nodeA = new(TestItem.PrivateKeyA.PublicKey, endpointA)
        {
            Enr = peerA.NodeRecordProvider.Current
        };

        using CancellationTokenSource cancellationSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task runA = peerA.Adapter.RunAsync(cancellationSource.Token);
        Task runB = peerB.Adapter.RunAsync(cancellationSource.Token);

        Task pingTask = peerB.Adapter.Ping(nodeA, cancellationSource.Token);
        await PumpUntilComplete(pingTask, peerB, peerA, cancellationSource.Token);
        await pingTask;
        await PumpUntil(() => table.IsInBucket(liveKey.PublicKey), peerA, peerB, cancellationSource.Token);

        await cancellationSource.CancelAsync();
        await Task.WhenAll(runA, runB);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(table.IsInBucket(siblingBucketKeys[0].PublicKey), Is.True);
            Assert.That(table.IsInBucket(siblingBucketKeys[1].PublicKey), Is.True);
            Assert.That(table.IsInBucket(ownBucketKeys[0].PublicKey), Is.False);
            Assert.That(table.IsInBucket(ownBucketKeys[1].PublicKey), Is.False);
            Assert.That(table.IsInBucket(competingKey.PublicKey), Is.False);
        }
    }

    private static TestPeer CreatePeer(
        PrivateKey privateKey,
        IPEndPoint endpoint,
        bool includeEndpointInRecord = true,
        ulong enrSequence = 1,
        IKademlia<PublicKey, Node>? kademlia = null,
        int bucketSize = 16,
        IPAddress? recordIp = null,
        int pingTimeout = 1000,
        bool topics = false)
    {
        IKademlia<PublicKey, Node> table = kademlia ?? Substitute.For<IKademlia<PublicKey, Node>>();
        IRoutingTable<Node, ValueHash256> routingTable = table is BucketTreeKademlia treeTable
            ? treeTable.Tree
            : Substitute.For<IRoutingTable<Node, ValueHash256>>();
        if (table is BoundedDistanceKademlia boundedTable)
        {
            routingTable.TryGet(Arg.Any<ValueHash256>(), out _).Returns(callInfo =>
            {
                if (!boundedTable.TryGetNode((ValueHash256)callInfo[0], out Node storedNode))
                {
                    return false;
                }

                callInfo[1] = storedNode;
                return true;
            });
        }

        DiscoveryV5Transport transport = new(new TestLogManager());
        RecordingDatagramSocket outbound = new();
        transport.BindSocket(outbound);

        TestNodeRecordProvider nodeRecordProvider = new(privateKey, endpoint, includeEndpointInRecord, enrSequence, recordIp, topics);
        PacketCodec packetCodec = new(
            new InsecureProtectedPrivateKey(privateKey),
            new CryptoRandom(),
            new EthereumEcdsa(0));
        IIPResolver ipResolver = Substitute.For<IIPResolver>();
        ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(new ValueTask<IIPResolver.NethermindIp>(
            new IIPResolver.NethermindIp(endpoint.Address, endpoint.Address)));
        NetworkListenerState listenerState = new(
            new NetworkConfig { LocalIp = endpoint.Address.ToString() },
            ipResolver,
            LimboLogs.Instance);
        listenerState.SetRlpxAddress(endpoint.Address);
        listenerState.SetDiscoveryAddress(endpoint.Address);
        Node currentNode = new(privateKey.PublicKey, endpoint, true);
        INodeHealthTracker<Node> health = Substitute.For<INodeHealthTracker<Node>>();
        KademliaAdapter adapter = new(
            new Lazy<IKademlia<PublicKey, Node>>(table),
            routingTable,
            transport,
            packetCodec,
            nodeRecordProvider,
            new DiscoveryConfig { PingTimeout = pingTimeout, DiscoveryVersion = DiscoveryVersion.V5, EnableTopicDiscovery = topics },
            new KademliaConfig<Node> { CurrentNodeId = currentNode, KSize = bucketSize },
            new CryptoRandom(),
            ValueHash256KademliaDistance.Instance,
            new Lazy<INodeHealthTracker<Node>>(health),
            TimeProvider.System,
            LimboLogs.Instance,
            listenerState);

        return new TestPeer(adapter, transport, outbound, packetCodec, table, health, nodeRecordProvider, endpoint);
    }

    private static async Task PumpUntilComplete(Task task, TestPeer peerA, TestPeer peerB, CancellationToken token)
    {
        while (!task.IsCompleted)
        {
            Pump(peerA, peerB);
            Pump(peerB, peerA);
            await Task.Delay(10, token);
        }

        Pump(peerA, peerB);
        Pump(peerB, peerA);
    }

    private static async Task PumpUntil(Func<bool> condition, TestPeer peerA, TestPeer peerB, CancellationToken token)
    {
        while (!condition())
        {
            Pump(peerA, peerB);
            Pump(peerB, peerA);
            await Task.Delay(10, token);
        }

        Pump(peerA, peerB);
        Pump(peerB, peerA);
    }

    private static bool HasEnrSequence(Node node, ulong sequence)
    {
        if (node.Enr is null)
        {
            return false;
        }

        try
        {
            return node.Enr.EnrSequence == sequence;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasEnr(Node node) => node.Enr is not null;

    private static Node FindNode(IKademlia<PublicKey, Node> kademlia, PublicKey publicKey)
    {
        foreach (Node node in kademlia.IterateNodes())
        {
            if (node.Id.Equals(publicKey))
            {
                return node;
            }
        }

        throw new InvalidOperationException($"Node {publicKey} was not found in the routing table.");
    }

    private static bool HasReceivedNodeWithEnrSequence(IKademlia<PublicKey, Node> kademlia, PublicKey publicKey, ulong sequence)
    {
        foreach (NSubstitute.Core.ICall call in kademlia.ReceivedCalls())
        {
            if (call.GetMethodInfo().Name == nameof(IKademlia<,>.AddOrRefresh) &&
                call.GetArguments()[0] is Node node &&
                node.Id.Equals(publicKey) &&
                HasEnrSequence(node, sequence))
            {
                return true;
            }
        }

        return false;
    }

    private static void FindKeysAtSameDistance(
        Hash256 currentNodeHash,
        out PrivateKey firstKey,
        out PrivateKey secondKey,
        out PrivateKey thirdKey)
    {
        Dictionary<int, List<PrivateKey>> keysByDistance = [];
        for (int i = 0; i < TestItem.PrivateKeys.Length; i++)
        {
            PrivateKey candidate = TestItem.PrivateKeys[i];
            if (candidate.PublicKey.Equals(TestItem.PrivateKeyA.PublicKey) ||
                candidate.PublicKey.Equals(TestItem.PrivateKeyC.PublicKey))
            {
                continue;
            }

            int distance = ValueHash256KademliaDistance.Instance.CalculateLogDistance(currentNodeHash.ValueHash256, candidate.PublicKey.Hash.ValueHash256);
            if (!keysByDistance.TryGetValue(distance, out List<PrivateKey>? keys))
            {
                keys = [];
                keysByDistance[distance] = keys;
            }

            keys.Add(candidate);
            if (keys.Count == 3)
            {
                firstKey = keys[0];
                secondKey = keys[1];
                thirdKey = keys[2];
                return;
            }
        }

        throw new InvalidOperationException("Could not find three test keys at the same discv5 distance.");
    }

    private static PrivateKey[] FindFarthestKeys(Hash256 currentNodeHash, bool secondBit, int count)
    {
        ValueHash256KademliaDistance distance = ValueHash256KademliaDistance.Instance;
        bool farthestFirstBit = !distance.GetBit(currentNodeHash.ValueHash256, 0);
        List<PrivateKey> keys = [];
        for (int i = 0; i < TestItem.PrivateKeys.Length && keys.Count < count; i++)
        {
            ValueHash256 hash = TestItem.PrivateKeys[i].PublicKey.Hash.ValueHash256;
            if (distance.GetBit(hash, 0) == farthestFirstBit && distance.GetBit(hash, 1) == secondBit)
            {
                keys.Add(TestItem.PrivateKeys[i]);
            }
        }

        return keys.Count == count
            ? keys.ToArray()
            : throw new InvalidOperationException($"Could not find {count} test keys in the requested farthest bucket.");
    }

    private static Node CreateSignedNode(PrivateKey privateKey, IPEndPoint endpoint)
        => new(privateKey.PublicKey, endpoint)
        {
            Enr = TestEnrBuilder.BuildSigned(privateKey, endpoint.Address, tcpPort: endpoint.Port, udpPort: endpoint.Port)
        };

    private static void Pump(TestPeer from, TestPeer to)
    {
        while (from.Outbound.Sent.TryDequeue(out (byte[] Data, IPEndPoint Destination) datagram))
        {
            to.Transport.Receive(PooledUdpReceiveResult.Copy(datagram.Data, from.Endpoint));
        }
    }

    private sealed class BoundedDistanceKademlia(Hash256 currentNodeHash, int capacityPerDistance) : IKademlia<PublicKey, Node>
    {
        // Refreshes must keep the stored node's ENR and validation state, as the production routing table does.
        private static readonly Func<Node, Node, Node> MergeOnRefresh = DiscoveryKademliaConfigFactory.Create(
            new Node(TestItem.PrivateKeyA.PublicKey, IPEndPoint.Parse("127.0.0.1:10000")),
            [],
            new DiscoveryConfig()).MergeOnRefresh!;

        private readonly object _lock = new();
        private readonly Dictionary<int, List<Node>> _nodesByDistance = [];
        private readonly Dictionary<int, List<Node>> _replacementsByDistance = [];

        public event EventHandler<Node>? OnNodeAdded;
        public event EventHandler<Node>? OnNodeRemoved;

        public void AddOrRefresh(Node node)
        {
            int distance = ValueHash256KademliaDistance.Instance.CalculateLogDistance(currentNodeHash.ValueHash256, node.Id.Hash.ValueHash256);
            bool added = false;
            lock (_lock)
            {
                List<Node> nodes = GetNodes(distance);
                for (int i = 0; i < nodes.Count; i++)
                {
                    if (nodes[i].Id.Equals(node.Id))
                    {
                        nodes[i] = MergeOnRefresh(node, nodes[i]);
                        return;
                    }
                }

                if (nodes.Count >= capacityPerDistance)
                {
                    return;
                }

                nodes.Add(node);
                added = true;
            }

            if (added)
            {
                OnNodeAdded?.Invoke(this, node);
            }
        }

        public bool TryGetNode(ValueHash256 nodeHash, out Node storedNode)
        {
            int distance = ValueHash256KademliaDistance.Instance.CalculateLogDistance(currentNodeHash.ValueHash256, nodeHash);
            lock (_lock)
            {
                if ((_nodesByDistance.TryGetValue(distance, out List<Node>? nodes) &&
                     TryGetNode(nodes, nodeHash, out storedNode)) ||
                    (_replacementsByDistance.TryGetValue(distance, out List<Node>? replacements) &&
                     TryGetNode(replacements, nodeHash, out storedNode)))
                {
                    return true;
                }
            }

            storedNode = null!;
            return false;
        }

        public void AddReplacement(Node node)
        {
            int distance = ValueHash256KademliaDistance.Instance.CalculateLogDistance(currentNodeHash.ValueHash256, node.Id.Hash.ValueHash256);
            lock (_lock)
            {
                GetReplacements(distance).Add(node);
            }
        }

        public void Remove(Node node)
        {
            int distance = ValueHash256KademliaDistance.Instance.CalculateLogDistance(currentNodeHash.ValueHash256, node.Id.Hash.ValueHash256);
            Node? removed = null;
            lock (_lock)
            {
                if (!_nodesByDistance.TryGetValue(distance, out List<Node>? nodes))
                {
                    return;
                }

                for (int i = 0; i < nodes.Count; i++)
                {
                    if (!nodes[i].Id.Equals(node.Id))
                    {
                        continue;
                    }

                    removed = nodes[i];
                    nodes.RemoveAt(i);
                    PromoteReplacement(distance, nodes);
                    break;
                }
            }

            if (removed is not null)
            {
                OnNodeRemoved?.Invoke(this, removed);
            }
        }

        public bool Contains(PublicKey publicKey)
        {
            int distance = ValueHash256KademliaDistance.Instance.CalculateLogDistance(currentNodeHash.ValueHash256, publicKey.Hash.ValueHash256);
            lock (_lock)
            {
                if (!_nodesByDistance.TryGetValue(distance, out List<Node>? nodes))
                {
                    return false;
                }

                for (int i = 0; i < nodes.Count; i++)
                {
                    if (nodes[i].Id.Equals(publicKey))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        public Task Run(CancellationToken token) => throw new NotSupportedException();

        public Task Bootstrap(CancellationToken token) => throw new NotSupportedException();

        public Task<Node[]> LookupNodesClosest(PublicKey key, CancellationToken token, int? k = null) => throw new NotSupportedException();

        public IAsyncEnumerable<Node> LookupNodes(PublicKey key, CancellationToken token, int? maxResults = null) => throw new NotSupportedException();

        public Node[] GetKNeighbour(PublicKey target, Node? excluding = null, bool excludeSelf = false)
            => GetAllAtDistance(ValueHash256KademliaDistance.Instance.CalculateLogDistance(currentNodeHash.ValueHash256, target.Hash.ValueHash256));

        public Node[] GetAllAtDistance(int distance)
        {
            lock (_lock)
            {
                return _nodesByDistance.TryGetValue(distance, out List<Node>? nodes) ? nodes.ToArray() : [];
            }
        }

        public IEnumerable<Node> IterateNodes()
        {
            Node[] snapshot;
            lock (_lock)
            {
                List<Node> nodes = [];
                foreach (List<Node> bucketNodes in _nodesByDistance.Values)
                {
                    nodes.AddRange(bucketNodes);
                }

                snapshot = nodes.ToArray();
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                yield return snapshot[i];
            }
        }

        private List<Node> GetNodes(int distance)
        {
            if (!_nodesByDistance.TryGetValue(distance, out List<Node>? nodes))
            {
                nodes = [];
                _nodesByDistance[distance] = nodes;
            }

            return nodes;
        }

        private static bool TryGetNode(List<Node> nodes, ValueHash256 nodeHash, out Node storedNode)
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i].Id.Hash == nodeHash)
                {
                    storedNode = nodes[i];
                    return true;
                }
            }

            storedNode = null!;
            return false;
        }

        private List<Node> GetReplacements(int distance)
        {
            if (!_replacementsByDistance.TryGetValue(distance, out List<Node>? replacements))
            {
                replacements = [];
                _replacementsByDistance[distance] = replacements;
            }

            return replacements;
        }

        private void PromoteReplacement(int distance, List<Node> nodes)
        {
            if (!_replacementsByDistance.TryGetValue(distance, out List<Node>? replacements) || replacements.Count == 0)
            {
                return;
            }

            Node replacement = replacements[0];
            replacements.RemoveAt(0);
            nodes.Add(replacement);
        }
    }

    private sealed record TestPeer(
        KademliaAdapter Adapter,
        DiscoveryV5Transport Transport,
        RecordingDatagramSocket Outbound,
        PacketCodec PacketCodec,
        IKademlia<PublicKey, Node> Kademlia,
        INodeHealthTracker<Node> Health,
        TestNodeRecordProvider NodeRecordProvider,
        IPEndPoint Endpoint) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await Adapter.DisposeAsync();
            }
            finally
            {
                try
                {
                    Transport.Close();
                }
                finally
                {
                    PacketCodec.Dispose();
                }
            }
        }
    }

    private sealed class TestNodeRecordProvider(
        PrivateKey privateKey,
        IPEndPoint endpoint,
        bool includeEndpoint,
        ulong enrSequence,
        IPAddress? recordIp, bool topics) : INodeRecordProvider
    {
        public NodeRecord Current { get; } = includeEndpoint
            ? TestEnrBuilder.BuildSigned(privateKey, recordIp ?? endpoint.Address, tcpPort: endpoint.Port, udpPort: endpoint.Port, enrSequence: enrSequence,
                configureExtras: topics ? static record => record.SetEntry(TopicDiscoveryEntry.Current) : null)
            : TestEnrBuilder.BuildSignedWithoutEndpoint(privateKey, enrSequence);

        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        public ValueTask<NodeRecord> GetCurrentAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _requestCount);
            return new ValueTask<NodeRecord>(Current);
        }
    }

    /// <summary>Routes <see cref="IKademlia{TKey,TNode}"/> table operations to a production <see cref="KBucketTree{TNode,TKadKey}"/>.</summary>
    private sealed class BucketTreeKademlia(KademliaConfig<Node> config) : IKademlia<PublicKey, Node>
    {
        public KBucketTree<Node, ValueHash256> Tree { get; } = new(
            config,
            new FromKeyNodeHashProvider<PublicKey, Node, ValueHash256>(new PublicKeyKeyOperator()),
            ValueHash256KademliaDistance.Instance);

        public event EventHandler<Node>? OnNodeAdded
        {
            add => Tree.OnNodeAdded += value;
            remove => Tree.OnNodeAdded -= value;
        }

        public event EventHandler<Node>? OnNodeRemoved
        {
            add => Tree.OnNodeRemoved += value;
            remove => Tree.OnNodeRemoved -= value;
        }

        public void AddOrRefresh(Node node) => Tree.TryAddOrRefresh(node.Id.Hash.ValueHash256, node, out _);

        public void Remove(Node node) => Tree.Remove(node.Id.Hash.ValueHash256);

        public bool Contains(PublicKey publicKey) => Tree.TryGet(publicKey.Hash.ValueHash256, out _);

        /// <summary>Checks the active bucket entries only; <see cref="Contains"/> also finds replacement cache entries.</summary>
        public bool IsInBucket(PublicKey publicKey)
        {
            foreach (Node node in IterateNodes())
            {
                if (node.Id.Equals(publicKey))
                {
                    return true;
                }
            }

            return false;
        }

        public Task Run(CancellationToken token) => throw new NotSupportedException();

        public Task Bootstrap(CancellationToken token) => throw new NotSupportedException();

        public Task<Node[]> LookupNodesClosest(PublicKey key, CancellationToken token, int? k = null) => throw new NotSupportedException();

        public IAsyncEnumerable<Node> LookupNodes(PublicKey key, CancellationToken token, int? maxResults = null) => throw new NotSupportedException();

        public Node[] GetKNeighbour(PublicKey target, Node? excluding = null, bool excludeSelf = false)
            => excluding is null
                ? Tree.GetKNearestNeighbour(target.Hash.ValueHash256, excludeSelf)
                : Tree.GetKNearestNeighbourExcluding(target.Hash.ValueHash256, excluding.Id.Hash.ValueHash256, excludeSelf);

        public Node[] GetAllAtDistance(int distance) => Tree.GetAllAtDistance(distance);

        public IEnumerable<Node> IterateNodes()
        {
            foreach (RoutingTableBucket<Node, ValueHash256> bucket in Tree.IterateBuckets())
            {
                foreach (Node node in bucket.Nodes)
                {
                    yield return node;
                }
            }
        }
    }
}
