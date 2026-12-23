// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Config;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Enr;
using Nethermind.Network.P2P;
using Nethermind.Network.StaticNodes;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test;

public class PeerPoolTests
{
    [Test]
    public async Task PeerPool_ShouldThrottleSource_WhenFull()
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();

        TestNodeSource nodeSource = new();
        TestLogger logger = new();
        FirstTwoDelaysImmediateTimeProvider timeProvider = new();
        PeerPool pool = new(
            nodeSource,
            Substitute.For<INodeStatsManager>(),
            new NetworkStorage(new TestMemDb(), LimboLogs.Instance),
            new NetworkConfig()
            {
                MaxActivePeers = 5,
                MaxCandidatePeerCount = 10
            },
            new OneLoggerLogManager(new ILogger(logger)),
            trustedNodesManager,
            timeProvider);

        Random rand = new(0);
        PrivateKeyGenerator keyGen = new(new TestRandom((m) => rand.Next(m), (s) =>
        {
            byte[] buffer = new byte[s];
            rand.NextBytes(buffer);
            return buffer;
        }));

        for (int i = 0; i < 5; i++)
        {
            PublicKey key = keyGen.Generate().PublicKey;
            Node node = new(key, "1.2.3.4", 1234);
            Peer peer = pool.GetOrAdd(node);
            pool.ActivePeers[key] = peer;
        }

        pool.Start();

        for (int i = 0; i < 10; i++)
        {
            PublicKey key = keyGen.Generate().PublicKey;
            Node node = new(key, "1.2.3.4", 1234);
            nodeSource.AddNode(node);
        }

        try
        {
            Assert.That(() => nodeSource.BufferedNodeCount, Is.EqualTo(10).After(100, 10));
            await timeProvider.SecondDelayRequested.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(logger.LogList, Has.Exactly(1).EqualTo("Peer cleanup threshold reached. Throttling discovery."));
        }
        finally
        {
            await pool.StopAsync();
        }
    }

    [Test]
    public async Task PeerPool_RunPeerCommit_ShouldContinueAfterNoPendingChange()
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        TestNodeSource nodeSource = new();
        INodeStatsManager stats = Substitute.For<INodeStatsManager>();
        TestNetworkStorage storage = new();
        NetworkConfig networkConfig = new()
        {
            PeersPersistenceInterval = 50,
            MaxActivePeers = 0,
            MaxCandidatePeerCount = 0
        };

        PeerPool pool = new(nodeSource, stats, storage, networkConfig, LimboLogs.Instance, trustedNodesManager);

        storage.Pending = false;
        pool.Start();

        try
        {
            // allow a couple of ticks with no pending changes
            await Task.Delay(200);
            Assert.That(storage.CommitCount, Is.EqualTo(0));

            // now flip to pending and expect a commit soon
            storage.Pending = true;
            Assert.That(() => storage.CommitCount, Is.AtLeast(1).After(2000, 10));

            // StartBatch should be called once in ctor and once after commit
            Assert.That(() => storage.StartBatchCount, Is.AtLeast(2).After(2000, 10));
        }
        finally
        {
            await pool.StopAsync();
        }
    }

    [Test]
    public async Task PeerPool_ShouldIgnoreNodeRemoved_AfterStop()
    {
        ConfigProvider configProvider = new();
        ChainSpec spec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance)
            .LoadEmbeddedOrFromFile("chainspec/foundation.json");
        spec.Bootnodes = [];

        TestNodeSource nodeSource = new();
        await using IContainer container = new ContainerBuilder()
            .AddModule(new PseudoNethermindModule(spec, configProvider, new TestLogManager()))
            .AddModule(new TestEnvironmentModule(TestItem.PrivateKeyA, nameof(PeerPoolTests)))
            .AddSingleton(nodeSource)
            .Bind<INodeSource, TestNodeSource>()
            .Build();

        IPeerPool pool = container.Resolve<IPeerPool>();
        Node node = new(TestItem.PublicKeyA, "1.2.3.4", 1234);

        pool.Start();
        pool.GetOrAdd(node);
        await pool.StopAsync();

        nodeSource.RemoveNode(node);

        Assert.That(pool.TryGet(node.Id, out _), Is.True);
    }

    [Test]
    public async Task PeerPool_ShouldThrottleSource_WhenCandidatePoolIsFull()
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        TestNodeSource nodeSource = new();
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodesManager, maxActivePeers: 10, maxCandidatePeerCount: 1);

        pool.GetOrAdd(new Node(TestItem.PublicKeyA, "1.2.3.4", 1234));
        pool.Start();
        nodeSource.AddNode(new Node(TestItem.PublicKeyB, "1.2.3.5", 1234));

        try
        {
            Assert.That(() => nodeSource.BufferedNodeCount, Is.EqualTo(1).After(100, 10));
        }
        finally
        {
            await pool.StopAsync();
        }
    }

    [Test]
    public async Task PeerPool_ShouldThrottleSource_WhenActivePeerPoolIsFull()
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        TestNodeSource nodeSource = new();
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodesManager, maxActivePeers: 1, maxCandidatePeerCount: 10);

        Peer activePeer = pool.GetOrAdd(new Node(TestItem.PublicKeyA, "1.2.3.4", 1234));
        pool.ActivePeers[TestItem.PublicKeyA] = activePeer;
        pool.Start();
        nodeSource.AddNode(new Node(TestItem.PublicKeyB, "1.2.3.5", 1234));

        try
        {
            Assert.That(() => nodeSource.BufferedNodeCount, Is.EqualTo(1).After(100, 10));
        }
        finally
        {
            await pool.StopAsync();
        }
    }

    [Test]
    public async Task PeerPool_ShouldNotThrottleStaticNode_WhenFull()
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        TestNodeSource nodeSource = new();
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodesManager, maxActivePeers: 1, maxCandidatePeerCount: 1);

        Peer activePeer = pool.GetOrAdd(new Node(TestItem.PublicKeyA, "1.2.3.4", 1234));
        pool.ActivePeers[TestItem.PublicKeyA] = activePeer;
        pool.Start();

        Node staticNode = new(TestItem.PublicKeyB, "1.2.3.5", 1234) { IsStatic = true };
        nodeSource.AddNode(staticNode);

        try
        {
            // Static node bypasses throttling: consumed and registered even though the pool is full.
            Assert.That(() => nodeSource.BufferedNodeCount, Is.EqualTo(0).After(100, 10));
            Assert.That(pool.TryGet(staticNode.Id, out _), Is.True);
        }
        finally
        {
            await pool.StopAsync();
        }
    }

    [Test]
    public async Task Static_and_trusted_nodes_reach_the_pool_once_with_their_flags()
    {
        using TempPath staticFile = TempPath.GetTempFile();
        using TempPath trustedFile = TempPath.GetTempFile();
        await File.WriteAllTextAsync(staticFile.Path, $"[\"{EnodeAt(0)}\"]");
        await File.WriteAllTextAsync(trustedFile.Path, $"[\"{EnodeAt(1)}\"]");
        StaticNodesManager staticNodes = new(staticFile.Path, LimboLogs.Instance);
        TrustedNodesManager trustedNodes = new(trustedFile.Path, LimboLogs.Instance);
        await staticNodes.InitAsync();
        await trustedNodes.InitAsync();
        using CompositeNodeSource nodeSource = new(staticNodes, trustedNodes);
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodes, maxActivePeers: 10, maxCandidatePeerCount: 10);
        ConcurrentQueue<PublicKey> peersAdded = new();
        pool.PeerAdded += (_, e) => peersAdded.Enqueue(e.Peer!.Node.Id);

        pool.Start();
        try
        {
            await staticNodes.AddAsync(new NetworkNode(EnodeAt(2)), updateFile: false);
            await trustedNodes.AddAsync(EnodeAt(3), updateFile: false);

            Assert.That(() => pool.PeerCount, Is.EqualTo(4).After(5000, 10));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peersAdded, Is.EquivalentTo(new[] { TestItem.PublicKeys[0], TestItem.PublicKeys[1], TestItem.PublicKeys[2], TestItem.PublicKeys[3] }), "each file node and each runtime add joins the pool once");
                Assert.That(pool.StaticPeers.Select(static p => p.Node.Id), Is.EquivalentTo(new[] { TestItem.PublicKeys[0], TestItem.PublicKeys[2] }));
                Assert.That(pool.Peers.Where(static kvp => kvp.Value.Node.IsTrusted).Select(static kvp => kvp.Value.Node.Id), Is.EquivalentTo(new[] { TestItem.PublicKeys[1], TestItem.PublicKeys[3] }));
            }
        }
        finally
        {
            await pool.StopAsync();
        }

        static Enode EnodeAt(int i) => new(TestItem.PublicKeys[i], IPAddress.Loopback, 30303 + i);
    }

    [TestCase(true, true)]   // active session → peer kept
    [TestCase(false, false)] // no session → peer evicted
    public void PeerPool_DiscoveryEviction(bool hasSession, bool expectPresent)
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        TestNodeSource nodeSource = new();
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodesManager, maxActivePeers: 10, maxCandidatePeerCount: 10);

        Node node = new(TestItem.PublicKeyA, "1.2.3.4", 1234);
        Peer peer = pool.GetOrAdd(node);
        if (hasSession) peer.InSession = Substitute.For<ISession>();

        nodeSource.RemoveNode(node);

        Assert.That(pool.TryGet(node.Id, out _), Is.EqualTo(expectPresent));
    }

    [Test]
    public void TryRemove_disconnects_sessions_outside_the_peer_session_lock([Values] bool incoming, [Values] bool attachedDuringDisconnect)
    {
        PeerPool pool = CreatePeerPool(new TestNodeSource(), Substitute.For<ITrustedNodesManager>(), maxActivePeers: 10, maxCandidatePeerCount: 10);
        Peer peer = pool.GetOrAdd(new Node(TestItem.PublicKeyA, "1.2.3.4", 1234));
        ISession session = Substitute.For<ISession>();
        ISession attachedSession = Substitute.For<ISession>();
        bool lockHeldOnDisconnect = false;
        ISession? sessionOnDisconnect = null;
        session.When(s => s.MarkDisconnected(Arg.Any<DisconnectReason>(), Arg.Any<DisconnectType>(), Arg.Any<string>()))
            .Do(_ =>
            {
                lockHeldOnDisconnect |= Monitor.IsEntered(peer.SessionLock);
                sessionOnDisconnect = incoming ? peer.InSession : peer.OutSession;
                if (attachedDuringDisconnect) SetSession(attachedSession);
            });
        attachedSession.When(s => s.MarkDisconnected(Arg.Any<DisconnectReason>(), Arg.Any<DisconnectType>(), Arg.Any<string>()))
            .Do(_ => lockHeldOnDisconnect |= Monitor.IsEntered(peer.SessionLock));
        SetSession(session);

        pool.TryRemove(TestItem.PublicKeyA, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lockHeldOnDisconnect, Is.False);
            Assert.That(sessionOnDisconnect, Is.SameAs(session), "the disconnect handlers still find the removed session on the peer");
            Assert.That(peer.InSession, Is.Null);
            Assert.That(peer.OutSession, Is.Null);
            attachedSession.Received(attachedDuringDisconnect ? 1 : 0).MarkDisconnected(DisconnectReason.PeerRemoved, DisconnectType.Local, Arg.Any<string>());
        }

        void SetSession(ISession s)
        {
            if (incoming) peer.InSession = s;
            else peer.OutSession = s;
        }
    }

    [Test]
    public async Task TryRemove_disconnects_a_session_whose_first_attachment_holds_the_peer_session_lock([Values] bool incoming)
    {
        PeerPool pool = CreatePeerPool(new TestNodeSource(), Substitute.For<ITrustedNodesManager>(), maxActivePeers: 10, maxCandidatePeerCount: 10);
        Peer peer = pool.GetOrAdd(new Node(TestItem.PublicKeyA, "1.2.3.4", 1234));
        ISession session = Substitute.For<ISession>();
        Task<bool> removal;

        lock (peer.SessionLock)
        {
            removal = Task.Run(() => pool.TryRemove(TestItem.PublicKeyA, out _));
            // A removal that does not wait for the lock completes here and misses the session attached below.
            removal.Wait(TimeSpan.FromMilliseconds(200));
            if (incoming) peer.InSession = session;
            else peer.OutSession = session;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await removal, Is.True);
            session.Received(1).MarkDisconnected(DisconnectReason.PeerRemoved, DisconnectType.Local, Arg.Any<string>());
            Assert.That(peer.InSession, Is.Null);
            Assert.That(peer.OutSession, Is.Null);
        }
    }

    [Test]
    public void TryRemove_disconnects_the_found_out_session_and_its_replacement()
    {
        PeerPool pool = CreatePeerPool(new TestNodeSource(), Substitute.For<ITrustedNodesManager>(), maxActivePeers: 10, maxCandidatePeerCount: 10);
        Peer peer = pool.GetOrAdd(new Node(TestItem.PublicKeyA, "1.2.3.4", 1234));
        ISession inSession = Substitute.For<ISession>();
        ISession outSession = Substitute.For<ISession>();
        ISession attachedSession = Substitute.For<ISession>();
        inSession.When(s => s.MarkDisconnected(Arg.Any<DisconnectReason>(), Arg.Any<DisconnectType>(), Arg.Any<string>()))
            .Do(_ => peer.OutSession = attachedSession);
        peer.InSession = inSession;
        peer.OutSession = outSession;

        pool.TryRemove(TestItem.PublicKeyA, out _);

        using (Assert.EnterMultipleScope())
        {
            outSession.Received(1).MarkDisconnected(DisconnectReason.PeerRemoved, DisconnectType.Local, Arg.Any<string>());
            attachedSession.Received(1).MarkDisconnected(DisconnectReason.PeerRemoved, DisconnectType.Local, Arg.Any<string>());
            Assert.That(peer.InSession, Is.Null);
            Assert.That(peer.OutSession, Is.Null);
        }
    }

    [Test]
    public void PeerPool_Replace_DoesNotInheritStaticFlag()
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        TestNodeSource nodeSource = new();
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodesManager, maxActivePeers: 10, maxCandidatePeerCount: 10);

        Node oldNode = new(TestItem.PublicKeyA, "1.2.3.4", 1234) { IsStatic = true };
        Peer oldPeer = pool.GetOrAdd(oldNode);
        ISession session = Substitute.For<ISession>();
        session.Direction.Returns(ConnectionDirection.Out);
        session.ObsoleteRemoteNodeId.Returns(TestItem.PublicKeyA);
        session.Node.Returns(new Node(TestItem.PublicKeyB, "1.2.3.5", 1234));
        oldPeer.OutSession = session;

        Peer replacedPeer = pool.Replace(session);

        Assert.That(replacedPeer.Node.IsStatic, Is.False);
    }

    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(false, false, true)]
    public void GetOrAdd_PromotesElevatedFlagsOntoAnAlreadyPooledPeer(bool isStatic, bool isTrusted, bool isBootnode)
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        TestNodeSource nodeSource = new();
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodesManager, maxActivePeers: 10, maxCandidatePeerCount: 10);

        Node persistedNode = new(TestItem.PublicKeyA, "1.2.3.4", 1234);
        Peer pooled = pool.GetOrAdd(persistedNode);
        Assert.That(pool.StaticPeers, Is.Empty);

        Node configuredNode = new(TestItem.PublicKeyA, "1.2.3.4", 1234)
        {
            IsStatic = isStatic,
            IsTrusted = isTrusted,
            IsBootnode = isBootnode
        };
        Peer resolved = pool.GetOrAdd(configuredNode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.SameAs(pooled));
            Assert.That(pooled.Node.IsStatic, Is.EqualTo(isStatic),
                "a peer that was already pooled from the persisted peers db must gain the elevated status of a later arrival, or it is never treated as such for the whole session");
            Assert.That(pooled.Node.IsTrusted, Is.EqualTo(isTrusted));
            Assert.That(pooled.Node.IsBootnode, Is.EqualTo(isBootnode));
            Assert.That(pool.StaticPeers, isStatic ? Has.Exactly(1).Items : Is.Empty);
        }
    }

    [Test]
    public void GetOrAdd_DoesNotClearElevatedFlagsWhenAPlainArrivalFollows()
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        TestNodeSource nodeSource = new();
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodesManager, maxActivePeers: 10, maxCandidatePeerCount: 10);

        Node staticNode = new(TestItem.PublicKeyA, "1.2.3.4", 1234) { IsStatic = true };
        Peer pooled = pool.GetOrAdd(staticNode);

        Node plainNode = new(TestItem.PublicKeyA, "1.2.3.4", 1234);
        Peer resolved = pool.GetOrAdd(plainNode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.SameAs(pooled));
            Assert.That(pooled.Node.IsStatic, Is.True,
                "promotion is monotonic: a later plain arrival of the same node id must never demote the pooled peer");
        }
    }

    [Test]
    public void GetOrAdd_MergesVerifiedEnrStateIntoPersistedPeer()
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        TestNodeSource nodeSource = new();
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodesManager, maxActivePeers: 10, maxCandidatePeerCount: 10);
        Node persistedNode = new(TestItem.PublicKeyA, IPAddress.Loopback.ToString(), 30303);
        Peer pooled = pool.GetOrAdd(persistedNode);
        NodeRecord dualStackRecord = CreateSignedEnr(enrSequence: 0, includeIpv6: true);
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(Node.TryFromEnr(dualStackRecord, out Node? discoveredNode), Is.True);
#pragma warning restore NUnit2045
        Assert.That(discoveredNode!.SetVerifiedEnr(dualStackRecord), Is.True);

        Peer resolved = pool.GetOrAdd(discoveredNode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.SameAs(pooled));
            Assert.That(pooled.Node.Address, Is.EqualTo(persistedNode.Address), "merging ENR state must not replace the pooled dial endpoint");
            Assert.That(pooled.Node.Enr, Is.SameAs(dualStackRecord));
            Assert.That(pooled.Node.IsVerifiedEnr(dualStackRecord), Is.True);
            Assert.That(dualStackRecord.TryGetTcpEndpoint(AddressFamily.InterNetworkV6, out _), Is.True);
        }
    }

    [Test]
    public void GetOrAdd_UsesCanonicalVerifiedSequenceAndWithdrawalRules()
    {
        PeerPool pool = CreatePeerPool(
            new TestNodeSource(),
            Substitute.For<ITrustedNodesManager>(),
            maxActivePeers: 10,
            maxCandidatePeerCount: 10);
        Node persistedNode = new(TestItem.PublicKeyA, IPAddress.Loopback.ToString(), 30303);
        Node originalAlias = pool.GetOrAdd(persistedNode).Node;
        NodeRecord sequenceZero = CreateSignedEnr(enrSequence: 0, includeIpv6: true);
        pool.GetOrAdd(CreateEnrNode(sequenceZero, verified: true));

        NodeRecord withdrawal = CreateSignedEnr(enrSequence: 1, includeIpv6: false);
        pool.GetOrAdd(CreateEnrNode(withdrawal, verified: true));
        pool.GetOrAdd(CreateEnrNode(sequenceZero, verified: true));
        NodeRecord sameSequenceReplay = CreateSignedEnr(enrSequence: 1, includeIpv6: true);
        pool.GetOrAdd(CreateEnrNode(sameSequenceReplay, verified: true));
        NodeRecord unverifiedNewer = CreateSignedEnr(enrSequence: 2, includeIpv6: true);
        pool.GetOrAdd(CreateEnrNode(unverifiedNewer, verified: false));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(originalAlias.Address, Is.EqualTo(persistedNode.Address));
            Assert.That(originalAlias.Enr, Is.SameAs(withdrawal));
            Assert.That(originalAlias.IsVerifiedEnr(withdrawal), Is.True);
            Assert.That(originalAlias.HighestObservedEnrSequence, Is.EqualTo(1));
            Assert.That(withdrawal.TryGetTcpEndpoint(AddressFamily.InterNetworkV6, out _), Is.False,
                "a newer verified withdrawal must not be undone by same/older or merely decoded records");
        }
    }

    [TestCase(null, false, 4)]
    [TestCase(2, true, 4)]
    [TestCase(8, false, 4)]
    [TestCase(4, true, 4)]
    [TestCase(5, true, 5)]
    [TestCase(2, true, 4, 8)]
    public void GetOrAdd_RestoresPersistedEnrAndMergesItIntoExistingPeer(int? currentSequence, bool verified, int expectedSequence, int observedSequence = 0)
    {
        PeerPool pool = CreatePeerPool(
            new TestNodeSource(),
            Substitute.For<ITrustedNodesManager>(),
            maxActivePeers: 10,
            maxCandidatePeerCount: 10);
        NodeRecord persistedRecord = CreateSignedEnr(enrSequence: 4, includeIpv6: true);
        Peer existing = pool.GetOrAdd(new Node(TestItem.PublicKeyA, "8.8.8.8", 30303));
        if (currentSequence is int sequence)
        {
            pool.GetOrAdd(CreateEnrNode(CreateSignedEnr((ulong)sequence, includeIpv6: false), verified));
        }
        existing.Node.ObserveEnrSequence((ulong)observedSequence);

        Peer restored = pool.GetOrAdd(new NetworkNode(persistedRecord.ToString()));

        Assert.That(existing.Node.Enr, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored, Is.SameAs(existing));
            Assert.That(existing.Node.Enr!.EnrSequence, Is.EqualTo(expectedSequence));
            Assert.That(existing.Node.IsVerifiedEnr(existing.Node.Enr), Is.True);
            Assert.That(existing.Node.HighestObservedEnrSequence, Is.EqualTo(Math.Max(expectedSequence, observedSequence)));
        }
    }

    /// <remarks>
    /// Reports the cheapest of several identical measurement windows: a per-call cost survives the minimum,
    /// while a one-off chunk the runtime charges to this thread lands in one window only.
    /// </remarks>
    [Test]
    public void GetOrAdd_ExistingNetworkNodeDoesNotAllocate([Values] bool enr)
    {
        const int Iterations = 1000;
        const int Windows = 5;
        PeerPool pool = CreatePeerPool(
            new TestNodeSource(),
            new TrustedNodesManager("trusted-nodes.json", LimboLogs.Instance),
            maxActivePeers: 10,
            maxCandidatePeerCount: 10);
        NetworkNode networkNode = enr
            ? new NetworkNode(CreateSignedEnr(4, includeIpv6: true).ToString())
            : new NetworkNode(TestItem.PublicKeyA, "8.8.8.8", 30303);
        Peer existing = pool.GetOrAdd(networkNode);
        for (int i = 0; i < Iterations; i++) pool.GetOrAdd(networkNode);

        long allocated = long.MaxValue;
        for (int window = 0; window < Windows; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Iterations; i++) pool.GetOrAdd(networkNode);
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocated, Is.Zero);
            Assert.That(pool.GetOrAdd(networkNode), Is.SameAs(existing));
        }
    }

    [Test]
    public async Task GetOrAdd_ConcurrentAliasesConvergeOnNewestVerifiedEnr()
    {
        PeerPool pool = CreatePeerPool(
            new TestNodeSource(),
            Substitute.For<ITrustedNodesManager>(),
            maxActivePeers: 10,
            maxCandidatePeerCount: 10);
        Node[] aliases = new Node[16];
        for (int i = 0; i < aliases.Length; i++)
        {
            aliases[i] = CreateEnrNode(CreateSignedEnr((ulong)i, includeIpv6: i % 2 == 1), verified: true);
        }

        await Task.WhenAll(Array.ConvertAll(aliases, node => Task.Run(() => pool.GetOrAdd(node))));
        Node pooled = pool.Peers[TestItem.PublicKeyA].Node;

        Assert.That(pooled.Enr, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pooled.Enr!.EnrSequence, Is.EqualTo(15));
            Assert.That(pooled.HighestObservedEnrSequence, Is.EqualTo(15));
            Assert.That(pooled.IsVerifiedEnr(pooled.Enr), Is.True);
            Assert.That(aliases, Has.All.Matches<Node>(node => ReferenceEquals(node!.Enr, pooled.Enr)));
        }
    }

    [Test]
    public void GetOrAdd_NetworkNode_sets_trusted_flag_from_manager()
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        trustedNodesManager.IsTrusted(Arg.Any<Enode>()).Returns(true);
        TestNodeSource nodeSource = new();
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodesManager, maxActivePeers: 10, maxCandidatePeerCount: 10);

        string enode = new Enode(TestItem.PublicKeyA, IPAddress.Parse("1.2.3.4"), 30303).ToString();
        Peer peer = pool.GetOrAdd(new NetworkNode(enode));

        Assert.That(peer.Node.IsTrusted, Is.True, "GetOrAdd(NetworkNode) marks trusted via the manager");
    }

    [Test]
    public void GetOrAdd_NetworkNode_refreshes_the_trusted_flag_of_an_already_pooled_peer()
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        trustedNodesManager.IsTrusted(Arg.Any<Enode>()).Returns(false);
        TestNodeSource nodeSource = new();
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodesManager, maxActivePeers: 10, maxCandidatePeerCount: 10);

        string enode = new Enode(TestItem.PublicKeyA, IPAddress.Parse("1.2.3.4"), 30303).ToString();
        Peer pooled = pool.GetOrAdd(new NetworkNode(enode));
        Assert.That(pooled.Node.IsTrusted, Is.False);

        trustedNodesManager.IsTrusted(Arg.Any<Enode>()).Returns(true);
        Peer resolved = pool.GetOrAdd(new NetworkNode(enode));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.SameAs(pooled));
            Assert.That(pooled.Node.IsTrusted, Is.True,
                "a peer trusted after it was pooled must gain the flag, or admin_addTrustedPeer never takes effect for an already known peer");
        }
    }

    [Test]
    public void GetOrAdd_NetworkNode_refreshes_the_trusted_flag_of_an_enr_backed_pooled_peer()
    {
        ITrustedNodesManager trustedNodesManager = new TrustedNodesManager("trusted-nodes.json", LimboLogs.Instance);
        TestNodeSource nodeSource = new();
        PeerPool pool = CreatePeerPool(nodeSource, trustedNodesManager, maxActivePeers: 10, maxCandidatePeerCount: 10);

        NetworkNode enrNode = new(TestEnrString);
        Peer pooled = pool.GetOrAdd(new Node(enrNode.NodeId, "1.2.3.4", 1234));

        Peer resolved = pool.GetOrAdd(enrNode);

        Assert.That(resolved, Is.SameAs(pooled),
            "an ENR has no enode representation, so the trusted refresh must not dereference it - a throw here aborts the whole persistence tick and skips the pending commit");
    }

    private const string TestEnrString =
        "enr:-IS4QHCYrYZbAKWCBRlAy5zzaDZXJBGkcnh4MHcBFZntXNFrdvJjX04jRzjzCBOo" +
        "nrkTfj499SZuOh8R33Ls8RRcy5wBgmlkgnY0gmlwhH8AAAGJc2VjcDI1NmsxoQPK" +
        "Y0yuDUmstAHYpMa2_oxVtw0RW_QAdpzBQA8yWM0xOIN1ZHCCdl8";

    private static NodeRecord CreateSignedEnr(ulong enrSequence, bool includeIpv6)
    {
        NodeRecord record = new() { EnrSequence = enrSequence };
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
        record.SetEntry(new IpEntry(IPAddress.Parse("8.8.8.8")));
        record.SetEntry(new TcpEntry(30303));
        record.SetEntry(new UdpEntry(30303));
        if (includeIpv6)
        {
            record.SetEntry(new Ip6Entry(IPAddress.Parse("2606:4700:4700::1111")));
            record.SetEntry(new Tcp6Entry(30304));
            record.SetEntry(new Udp6Entry(30304));
        }

        new NodeRecordSigner(new EthereumEcdsa(0), TestItem.PrivateKeyA).Sign(record);
        return record;
    }

    private static Node CreateEnrNode(NodeRecord record, bool verified)
    {
        Assert.That(Node.TryFromEnr(record, out Node? node), Is.True);
        if (verified)
        {
            Assert.That(node!.SetVerifiedEnr(record), Is.True);
        }

        return node!;
    }

    private sealed class FirstTwoDelaysImmediateTimeProvider : TimeProvider
    {
        private readonly TaskCompletionSource _secondDelayRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _delayCount;

        public Task SecondDelayRequested => _secondDelayRequested.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            int delayCount = Interlocked.Increment(ref _delayCount);
            if (delayCount == 2) _secondDelayRequested.TrySetResult();
            return delayCount <= 2
                ? new ImmediateTimer(callback, state, dueTime, period)
                : TimeProvider.System.CreateTimer(callback, state, dueTime, period);
        }

        private sealed class ImmediateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period) : ITimer
        {
            private readonly ITimer _timer =
                TimeProvider.System.CreateTimer(callback, state, GetDueTime(dueTime), period);

            public bool Change(TimeSpan dueTime, TimeSpan period) =>
                _timer.Change(GetDueTime(dueTime), period);

            public void Dispose() => _timer.Dispose();

            public ValueTask DisposeAsync() => _timer.DisposeAsync();

            private static TimeSpan GetDueTime(TimeSpan dueTime) =>
                dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero;
        }
    }

    private static PeerPool CreatePeerPool(INodeSource nodeSource, ITrustedNodesManager trustedNodesManager, int maxActivePeers, int maxCandidatePeerCount) => new(
            nodeSource,
            Substitute.For<INodeStatsManager>(),
            new NetworkStorage(new TestMemDb(), LimboLogs.Instance),
            new NetworkConfig
            {
                MaxActivePeers = maxActivePeers,
                MaxCandidatePeerCount = maxCandidatePeerCount
            },
            LimboLogs.Instance,
            trustedNodesManager);

    private sealed class TestNetworkStorage : INetworkStorage
    {
        public volatile bool Pending;
        public int CommitCount { get; private set; }
        public int StartBatchCount { get; private set; }

        public NetworkNode[] GetPersistedNodes() => Array.Empty<NetworkNode>();
        public int PersistedNodesCount => 0;
        public void UpdateNode(NetworkNode node) => Pending = true;
        public void UpdateNodes(IEnumerable<NetworkNode> nodes) => Pending = true;
        public void RemoveNode(PublicKey nodeId) => Pending = true;
        public void StartBatch() { Interlocked.Increment(ref _startBatchCountBacking); StartBatchCount = _startBatchCountBacking; }
        public void Commit() { Interlocked.Increment(ref _commitCountBacking); CommitCount = _commitCountBacking; }
        public bool AnyPendingChange() => Pending;

        private int _commitCountBacking;
        private int _startBatchCountBacking;
    }
}
