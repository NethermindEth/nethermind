// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Threading;
using Nethermind.Core.Timers;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Analyzers;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.Rlpx;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test
{
    [Parallelizable(ParallelScope.All)]
    [TestFixture]
    public class PeerManagerTests
    {
        [Test]
        public async Task Can_start_and_stop()
        {
            await using Context ctx = new();
            ctx.PeerManager.Start();
            await ctx.PeerManager.StopAsync();
        }

        [Test]
        public async Task Filtered_candidates_back_off_without_delaying_other_peers([Values(1, 4)] int parallelism, [Values] bool isStatic)
        {
            const int candidates = 8;
            ManualTimeProvider timeProvider = new();
            await using Context ctx = new(parallelism, maxActivePeers: candidates + 1, timeProvider: timeProvider);
            ctx.NetworkConfig.PeersUpdateInterval = 10;
            ctx.RlpxPeer.UseRecentIpFilter();
            Assert.That(ctx.RlpxPeer.ShouldContact(IPAddress.Parse("52.141.78.53")), Is.True);
            foreach (NetworkNode node in ctx.CreateNodes(candidates)) ctx.PeerPool.GetOrAdd(new Node(node, isStatic));
            ctx.PeerManager.Start();

            int initialChecks = ctx.RlpxPeer.ShouldContactCallsCount;
            await timeProvider.TimerCreated.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(200);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.RlpxPeer.ShouldContactCallsCount, Is.LessThanOrEqualTo(initialChecks + candidates * 2));
                Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.Zero);
            }

            NetworkNode eligible = new(ctx.GenerateEnode().Replace("52.141.78.53", "52.141.78.54"));
            ctx.PeerPool.GetOrAdd(eligible);
            await ctx.RlpxPeer.WaitForConnectCallsAsync(1, TimeSpan.FromSeconds(5));
            Assert.That(ctx.PeerPool.ActivePeers.ContainsKey(eligible.NodeId), Is.True);

            ctx.RlpxPeer.UseRecentIpFilter();
            timeProvider.AdvanceAndFireTimer(TimeSpan.FromSeconds(1));
            await ctx.RlpxPeer.WaitForConnectCallsAsync(2, TimeSpan.FromSeconds(5));
        }

        [Test]
        public async Task Filtered_static_candidates_do_not_repeat_selection([Values] bool staticOnly)
        {
            int selections = 0;
            Node node = new(TestItem.PublicKeyB, "52.141.78.53", 30303, isStatic: true);
            Peer peer = new(node, Substitute.For<INodeStats>());
            ConcurrentDictionary<PublicKeyAsKey, Peer> peers = new();
            if (!staticOnly) peers.TryAdd(node.Id, peer);

            IPeerPool peerPool = Substitute.For<IPeerPool>();
            peerPool.Peers.Returns(_ =>
            {
                Interlocked.Increment(ref selections);
                return peers;
            });
            peerPool.ActivePeers.Returns(new ConcurrentDictionary<PublicKeyAsKey, Peer>());
            peerPool.StaticPeers.Returns(new[] { peer });
            IRlpxHost rlpxHost = Substitute.For<IRlpxHost>();
            ManualTimeProvider timeProvider = new();
            NetworkConfig config = new() { MaxActivePeers = 2, NumConcurrentOutgoingConnects = 1, PeersUpdateInterval = 10 };
            PeerManager manager = new(rlpxHost, peerPool, Substitute.For<INodeStatsManager>(), config,
                new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 30303), LimboLogs.Instance, timeProvider);

            manager.Start();
            try
            {
                Assert.That(() => Volatile.Read(ref selections), Is.GreaterThan(0).After(5000, 10));
                await timeProvider.TimerCreated.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(200);
                Assert.That(Volatile.Read(ref selections), Is.LessThanOrEqualTo(4));
            }
            finally
            {
                await manager.StopAsync();
            }
        }

        [Test]
        public async Task Static_only_candidates_are_ranked_by_reputation()
        {
            Node lowReputationNode = new(TestItem.PublicKeyB, "52.141.78.53", 30303, isStatic: true);
            Node highReputationNode = new(TestItem.PublicKeyC, "52.141.78.54", 30303, isStatic: true);
            INodeStats lowReputationStats = Substitute.For<INodeStats>();
            lowReputationStats.CurrentNodeReputation(Arg.Any<DateTime>()).Returns(10);
            INodeStats highReputationStats = Substitute.For<INodeStats>();
            highReputationStats.CurrentNodeReputation(Arg.Any<DateTime>()).Returns(100);

            Peer lowReputationPeer = new(lowReputationNode, lowReputationStats) { IsAwaitingConnection = true };
            Peer highReputationPeer = new(highReputationNode, highReputationStats) { IsAwaitingConnection = true };

            ConcurrentQueue<Node> dialed = new();
            IRlpxHost rlpxHost = Substitute.For<IRlpxHost>();
            rlpxHost.ShouldContact(Arg.Any<IPAddress>(), Arg.Any<bool>()).Returns(true);
            rlpxHost.ConnectAsync(Arg.Any<Node>(), Arg.Any<CancellationToken>()).Returns(callInfo =>
            {
                dialed.Enqueue(callInfo.Arg<Node>());
                return Task.FromResult(false);
            });

            PeerManager manager = CreatePeerManager(rlpxHost, maxActivePeers: 2,
                peers: [lowReputationPeer, highReputationPeer], staticPeers: [lowReputationPeer, highReputationPeer]);

            manager.Start();
            try
            {
                Assert.That(() => dialed.Count, Is.GreaterThanOrEqualTo(2).After(5000, 10));
            }
            finally
            {
                await manager.StopAsync();
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(dialed.Take(2), Is.EqualTo(new[] { highReputationNode, lowReputationNode }));
                Assert.That(highReputationNode.CurrentReputation, Is.EqualTo(100));
                Assert.That(lowReputationNode.CurrentReputation, Is.EqualTo(10));
            }
        }

        [Test]
        public async Task Idle_static_peer_is_contacted_and_dialed_once_alongside_other_candidates([Values] bool staticPeerAcceptsDial)
        {
            Node staticNode = new(TestItem.PublicKeyB, "52.141.78.53", 30303, isStatic: true);
            Node otherNode = new(TestItem.PublicKeyC, "52.141.78.54", 30303);
            Peer staticPeer = new(staticNode, Substitute.For<INodeStats>());
            Peer otherPeer = new(otherNode, Substitute.For<INodeStats>());

            int staticContactChecks = 0;
            int staticDials = 0;
            TaskCompletionSource<(int ContactChecks, int Dials)> otherDialed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            IRlpxHost rlpxHost = Substitute.For<IRlpxHost>();
            rlpxHost.ShouldContact(Arg.Any<IPAddress>(), Arg.Any<bool>()).Returns(callInfo =>
            {
                if (callInfo.Arg<IPAddress>().Equals(staticNode.Address.Address)) Interlocked.Increment(ref staticContactChecks);
                return true;
            });
            rlpxHost.ConnectAsync(Arg.Any<Node>(), Arg.Any<CancellationToken>()).Returns(callInfo =>
            {
                Node dialed = callInfo.Arg<Node>();
                if (dialed == staticNode)
                {
                    Interlocked.Increment(ref staticDials);
                    return Task.FromResult(staticPeerAcceptsDial);
                }

                if (dialed == otherNode) otherDialed.TrySetResult((Volatile.Read(ref staticContactChecks), Volatile.Read(ref staticDials)));
                return Task.FromResult(true);
            });

            PeerManager manager = CreatePeerManager(rlpxHost, maxActivePeers: 4,
                peers: [staticPeer, otherPeer], staticPeers: [staticPeer]);

            manager.Start();
            (int ContactChecks, int Dials) staticBeforeOtherDial;
            try
            {
                staticBeforeOtherDial = await otherDialed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                await manager.StopAsync();
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(staticBeforeOtherDial.ContactChecks, Is.EqualTo(1));
                Assert.That(staticBeforeOtherDial.Dials, Is.EqualTo(1));
            }
        }

        private static PeerManager CreatePeerManager(IRlpxHost rlpxHost, int maxActivePeers, Peer[] peers, Peer[] staticPeers)
        {
            ConcurrentDictionary<PublicKeyAsKey, Peer> pooledPeers = new();
            foreach (Peer peer in peers)
            {
                pooledPeers.TryAdd(peer.Node.Id, peer);
            }

            IPeerPool peerPool = Substitute.For<IPeerPool>();
            peerPool.Peers.Returns(pooledPeers);
            peerPool.ActivePeers.Returns(new ConcurrentDictionary<PublicKeyAsKey, Peer>());
            peerPool.StaticPeers.Returns(staticPeers);

            NetworkConfig config = new() { MaxActivePeers = maxActivePeers, NumConcurrentOutgoingConnects = 1, PeersUpdateInterval = 10 };
            return new PeerManager(rlpxHost, peerPool, Substitute.For<INodeStatsManager>(), config,
                new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 30303), LimboLogs.Instance);
        }

        [Test]
        public async Task Start_rejects_non_positive_peer_update_interval([Values(0, -1)] int interval)
        {
            await using Context ctx = new();
            ctx.NetworkConfig.PeersUpdateInterval = interval;

            InvalidConfigurationException exception = Assert.Throws<InvalidConfigurationException>(
                () => ctx.PeerManager.Start())!;

            Assert.That(exception.ExitCode, Is.EqualTo(ExitCodes.ForbiddenOptionValue));
        }

        [Test]
        public async Task Periodic_peer_update_continues_after_no_candidate_iterations()
        {
            const int expectedSelectionCount = 3;
            int selectionCount = 0;
            TaskCompletionSource thirdSelection = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ConcurrentDictionary<PublicKeyAsKey, Peer> peers = new();
            IPeerPool peerPool = Substitute.For<IPeerPool>();
            peerPool.Peers.Returns(_ =>
            {
                if (Interlocked.Increment(ref selectionCount) == expectedSelectionCount)
                {
                    thirdSelection.TrySetResult();
                }

                return peers;
            });
            peerPool.ActivePeers.Returns(new ConcurrentDictionary<PublicKeyAsKey, Peer>());
            peerPool.StaticPeers.Returns(Array.Empty<Peer>());

            INetworkConfig networkConfig = Substitute.For<INetworkConfig>();
            networkConfig.MaxActivePeers.Returns(1);
            networkConfig.NumConcurrentOutgoingConnects.Returns(1);
            networkConfig.MaxOutgoingConnectPerSec.Returns(20);
            networkConfig.PeersUpdateInterval.Returns(10);

            PeerManager peerManager = new(
                Substitute.For<IRlpxHost>(),
                peerPool,
                Substitute.For<INodeStatsManager>(),
                networkConfig,
                Substitute.For<IEnode>(),
                LimboLogs.Instance);

            peerManager.Start();
            try
            {
                await thirdSelection.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(Volatile.Read(ref selectionCount), Is.GreaterThanOrEqualTo(expectedSelectionCount));
            }
            finally
            {
                await peerManager.StopAsync();
            }
        }

        [Test]
        public async Task Will_ignore_sessions_created_after_stop()
        {
            await using Context ctx = new();
            ctx.PeerManager.Start();

            await ctx.PeerManager.StopAsync();
            ctx.RlpxPeer.CreateRandomIncoming();

            Assert.That(ctx.PeerManager.ActivePeers.Count, Is.EqualTo(0));
        }

        [TestCase(0, 0, TestName = "Stop completes cleanly while idle")]
        [TestCase(1, 5, TestName = "Stop completes when slots are saturated")]
        [CancelAfter(10_000)]
        public async Task Stop_does_not_hang(int maxActivePeers, int persistedPeers)
        {
            await using Context ctx = maxActivePeers > 0 ? new(maxActivePeers: maxActivePeers) : new();
            ctx.SetupPersistedPeers(persistedPeers);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            // Let the loop settle into its wait state
            await Task.Delay(_delayLong);

            Task stopTask = ctx.PeerManager.StopAsync();
            bool completed = await Task.WhenAny(stopTask, Task.Delay(5000)) == stopTask;
            Assert.That(completed, Is.True, "StopAsync should complete within 5 seconds");
            await stopTask;
        }

        [Test]
        [CancelAfter(10_000)]
        public async Task Stop_handles_plain_operation_canceled_exception_from_connect_worker()
        {
            InterfaceLogger underlyingLogger = Substitute.For<InterfaceLogger>();
            underlyingLogger.IsError.Returns(true);
            ILogger logger = new(underlyingLogger);
            ILogManager logManager = Substitute.For<ILogManager>();
            logManager.GetClassLogger<PeerManager>().Returns(logger);
            await using Context ctx = new(parallelism: 1, maxActivePeers: 1, peerManagerLogManager: logManager);
            ctx.RlpxPeer.ThrowPlainOperationCanceledOnCancellation();
            ctx.SetupPersistedPeers(1);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            await ctx.RlpxPeer.WaitForConnectCallsAsync(1, TimeSpan.FromSeconds(5));

            await ctx.PeerManager.StopAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.RlpxPeer.PlainOperationCanceledCount, Is.EqualTo(1));
                underlyingLogger.DidNotReceive().Error(
                    Arg.Is<string>(message => message.Contains("Error setting up connection")),
                    Arg.Any<Exception?>());
            }
        }

        [Test]
        public async Task Disconnect_triggers_refill_without_blocking()
        {
            await using Context ctx = new();
            ctx.SetupPersistedPeers(50);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            await ctx.RlpxPeer.WaitForConnectCallsAsync(25, TimeSpan.FromSeconds(30));
            Assert.That(ctx.PeerPool.ActivePeers.Count, Is.AtLeast(25));

            int connectsBefore = ctx.RlpxPeer.ConnectAsyncCallsCount;
            ctx.DisconnectAllSessions();

            await ctx.RlpxPeer.WaitForConnectCallsAsync(connectsBefore + 1, TimeSpan.FromSeconds(30));
            Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.GreaterThan(connectsBefore));
        }

        [Test]
        public async Task No_slot_available_before_deadline_does_not_deadlock_refill()
        {
            await using Context ctx = new(maxActivePeers: 1);
            ctx.NetworkConfig.ConnectTimeoutMs = 0;
            ctx.SetupPersistedPeers(5);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            await ctx.RlpxPeer.WaitForConnectCallsAsync(1, TimeSpan.FromSeconds(30));
            Assert.That(ctx.PeerPool.ActivePeers.Count, Is.GreaterThan(0));

            await Task.Delay(Nethermind.Network.Timeouts.Handshake + TimeSpan.FromMilliseconds(_delay));

            int connectsBefore = ctx.RlpxPeer.ConnectAsyncCallsCount;
            ctx.DisconnectAllSessions();

            await ctx.RlpxPeer.WaitForConnectCallsAsync(connectsBefore + 1, TimeSpan.FromSeconds(30));
            Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.GreaterThan(connectsBefore));
        }

        private const string enode1String =
            "enode://22222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222222@51.141.78.53:30303";

        private const string enode2String =
            "enode://1111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111b@52.141.78.53:30303";

        private const string enode3String =
            "enode://3333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333b@some.url";

        private const string enode4String =
            "enode://3333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333b@some.url:434";

        private const string enode5String =
            "enode://3333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333b@52.141.78.53";

        private const string enode6String =
            "enode://3333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333b@52.141.78.53:12345";

        private const string enode7String =
            "enode://3333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333b@52.141.78.53:12345?discport=6789";

        private const string enode8String =
            "enode://3333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333b@52.141.78.53:12345?somethingWrong=6789";

        private const string enode9String =
            "enode://3333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333b@52.141.78.53:12345?discport=6789?discport=67899";

        private const string enode10String =
            "enode://3333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333333b@52.141.78.53:12345:discport=6789";

        [Test]
        public async Task Will_connect_to_a_candidate_node()
        {
            await using Context ctx = new();
            ctx.SetupPersistedPeers(1);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            await ctx.RlpxPeer.WaitForConnectCallsAsync(1, TimeSpan.FromSeconds(30));
            Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.EqualTo(1));
        }

        /// <remarks>
        /// The numbers are the point of the case: eight workers against two slots, throttled to four dials a
        /// second, so every worker dequeues a candidate and suspends in the rate limiter with its slot claimed
        /// but not yet active. That is the window a plain capacity check cannot see - reverting the claim dials
        /// five or six against a cap of two, on every run.
        /// </remarks>
        [Test]
        public async Task Will_only_connect_up_to_max_peers()
        {
            const int candidateCount = 50;
            const int maxActivePeers = 2;

            await using Context ctx = new(parallelism: 8, maxActivePeers: maxActivePeers);
            ctx.NetworkConfig.MaxOutgoingConnectPerSec = 4;
            ctx.CreatePeerManager();
            ctx.SetupPersistedPeers(candidateCount);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            await ctx.RlpxPeer.WaitForConnectCallsAsync(maxActivePeers, TimeSpan.FromSeconds(30));
            await Task.Delay(_delayLong);

            Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.EqualTo(maxActivePeers));
        }

        [Test]
        public async Task Will_release_the_claimed_slot_when_the_candidate_is_already_active()
        {
            await using Context ctx = new(maxActivePeers: 2);
            ctx.PeerManager.Start();

            // An IN session for the same node can be initialized while the OUT attempt is in the rate
            // limiter, so AddActivePeer refuses it - and the slot it claimed has to go back.
            Node contested = new(new PrivateKeyGenerator().Generate().PublicKey, "1.2.3.4", 30303);
            ctx.PeerPool.ActivePeers[contested.Id] = new Peer(contested);
            ctx.PeerPool.GetOrAdd(contested);
            Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.Zero, "an already active node was dialed again");

            ctx.PeerPool.GetOrAdd(new Node(new PrivateKeyGenerator().Generate().PublicKey, "1.2.3.5", 30303));

            Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.EqualTo(1), "the claim was not released, so the freed slot is unusable");
        }

        /// <remarks>
        /// Contacting a candidate spends an entry in the production recent-IP filter, which then suppresses
        /// it for five minutes. A candidate that loses the last slot before it can claim one was never
        /// dialed, so it must not pay that price - it is offered again as soon as capacity returns, and that
        /// offer has to reach the dial.
        /// </remarks>
        [Test]
        public async Task Will_not_consume_the_contact_filter_when_the_slot_is_lost_before_the_claim()
        {
            const int maxActivePeers = 3;

            await using Context ctx = new(maxActivePeers: maxActivePeers);
            ctx.RlpxPeer.UseRecentIpFilter();

            // Port 0 keeps the candidate out of the update loop's selection, leaving the peer-added fast
            // path as the only way it is dialed - which is what makes the interleaving below reproducible.
            Node refused = new(new PrivateKeyGenerator().Generate().PublicKey, "203.0.113.1", 0);

            // CanConnectToPeer is the only step between the free-slot check and the claim, so taking the
            // slots from its stats lookup lands the candidate inside the window the claim has to close.
            bool filled = false;
            ctx.Stats = ForwardingStats(ctx.Stats, node =>
            {
                if (filled || node.Id != refused.Id) return;

                PrivateKeyGenerator keyGenerator = new();
                while (ctx.PeerPool.ActivePeers.Count < maxActivePeers)
                {
                    PublicKey key = keyGenerator.Generate().PublicKey;
                    ctx.PeerPool.ActivePeers[key] = new Peer(new Node(key, "203.0.113.2", 30303));
                }

                filled = true;
            });
            ctx.CreatePeerManager();
            ctx.PeerManager.Start();

            ctx.PeerPool.GetOrAdd(refused);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(filled, Is.True, "the candidate never reached the claim");
                Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.Zero, "dialed with no slot left");
                Assert.That(ctx.RlpxPeer.ContactedIps, Is.Empty, "a filter entry was spent on a dial that never happened");
            }

            // Capacity is back, so the retry has to get through - a spent entry would hold it off for the
            // next five minutes.
            ctx.PeerPool.ActivePeers.Clear();
            ctx.PeerPool.TryRemove(refused.Id, out _);
            ctx.PeerPool.GetOrAdd(refused);

            Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.EqualTo(1), "the refused candidate stayed suppressed");
        }

        [Test]
        public async Task Will_discard_a_duplicate_incoming_session()
        {
            await using Context ctx = new();
            ctx.PeerManager.Start();
            Session session1 = new(30303, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance,
                LimboLogs.Instance);
            Session session2 = new(30303, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance,
                LimboLogs.Instance);
            session1.RemoteHost = "1.2.3.4";
            session1.RemotePort = 12345;
            session1.RemoteNodeId = TestItem.PublicKeyA;
            session2.RemoteHost = "1.2.3.4";
            session2.RemotePort = 12345;
            session2.RemoteNodeId = TestItem.PublicKeyA;

            ctx.RlpxPeer.CreateIncoming(session1, session2);
            Assert.That(ctx.PeerManager.ActivePeers.Count, Is.EqualTo(1));
        }

        [Test]
        public async Task Will_replace_channel_closed_incoming_session_before_delayed_disconnect()
        {
            await using Context ctx = new();
            ctx.PeerManager.Start();

            Session firstSession = CreateIncomingSessionTemplate(TestItem.PublicKeyA);
            Session secondSession = CreateIncomingSessionTemplate(TestItem.PublicKeyA);

            ctx.RlpxPeer.CreateIncoming(firstSession);
            Session staleSession = ctx.Sessions.Single();
            staleSession.MarkChannelClosed();

            ctx.RlpxPeer.CreateIncoming(secondSession);
            Session freshSession = ctx.Sessions.Last();

            InitSession(freshSession);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(freshSession.State, Is.EqualTo(SessionState.Initialized));
                Assert.That(ctx.PeerManager.ActivePeers.Single().InSession, Is.SameAs(freshSession));
            }

            staleSession.MarkDisconnected(DisconnectReason.ConnectionClosed, DisconnectType.Remote, "channel disconnected");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(freshSession.State, Is.EqualTo(SessionState.Initialized));
                Assert.That(ctx.PeerManager.ActivePeers.Single().InSession, Is.SameAs(freshSession));
            }
        }

        [Test]
        public async Task Incoming_session_without_hello_does_not_take_the_claimed_identity()
        {
            await using Context ctx = new();
            ctx.PeerManager.Start();

            ctx.RlpxPeer.CreateIncoming(receiveHello: false, CreateIncomingSessionTemplate(TestItem.PublicKeyB));
            Session unproven = ctx.Sessions.Single();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.PeerManager.ActivePeers, Is.Empty);
                Assert.That(ctx.PeerPool.TryGet(TestItem.PublicKeyB, out _), Is.False);
            }

            ctx.RlpxPeer.CreateIncoming(CreateIncomingSessionTemplate(TestItem.PublicKeyB));
            Session genuine = ctx.Sessions.Last();
            InitSession(unproven);
            InitSession(genuine);
            unproven.MarkDisconnected(DisconnectReason.BreachOfProtocol, DisconnectType.Local, "invalid frame MAC");

            AssertGenuineSessionKept(ctx, genuine);
        }

        [Test]
        public async Task Incoming_session_without_hello_does_not_displace_the_connected_peer([Values] ConnectionDirection genuineDirection)
        {
            // This node keeps the IN direction for PublicKeyB, so an unproven IN claim would otherwise replace an OUT session.
            await using Context ctx = new();
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            Session template = CreateIncomingSessionTemplate(TestItem.PublicKeyB);

            if (genuineDirection == ConnectionDirection.In)
            {
                // The IN session adds its peer to the pool before it makes the peer active, so the update loop
                // can dial the peer in that window. Spend the address's filter entry to keep that OUT session out.
                ctx.RlpxPeer.UseRecentIpFilter();
                Assert.That(ctx.RlpxPeer.ShouldContact(IPAddress.Parse(template.RemoteHost!)), Is.True);
                int callsOnThread = RlpxMock.ShouldContactCallsOnThread;
                ctx.RlpxPeer.CreateIncoming(template);
                // The spend also refuses the pool-add dial, which runs on this thread, so check that dial is not tried at all.
                Assert.That(RlpxMock.ShouldContactCallsOnThread, Is.EqualTo(callsOnThread),
                    "the pool-add handler tried to dial the peer that is connecting in");
            }
            else
            {
                ctx.RlpxPeer.SessionCreated += HandshakeOnCreate;
                ctx.PeerPool.GetOrAdd(template.Node);
                Assert.That(() => ctx.PeerManager.ActivePeers.SingleOrDefault()?.OutSession,
                    Is.Not.Null.After(_delayLonger, 20), "peer manager did not establish the OUT session");
                ctx.RlpxPeer.SessionCreated -= HandshakeOnCreate;
            }

            Session genuine = ctx.Sessions.Single();
            ctx.RlpxPeer.CreateIncoming(receiveHello: false, template);
            Session unproven = ctx.Sessions.Last();
            InitSession(genuine);
            InitSession(unproven);
            unproven.MarkDisconnected(DisconnectReason.BreachOfProtocol, DisconnectType.Local, "invalid frame MAC");

            AssertGenuineSessionKept(ctx, genuine);
        }

        [Test]
        public async Task Privileged_incoming_peer_keeps_its_disconnect_exemption_during_hello_validation([Values] bool isStatic)
        {
            await using Context ctx = new(maxActivePeers: 0);
            ProtocolsManagerTests.Context protocols = new(rlpxHost: ctx.RlpxPeer, peerManager: ctx.PeerManager, clientIdMatcher: "^allowed$");
            ctx.PeerManager.Start();
            ctx.PeerPool.GetOrAdd(new Node(TestItem.PublicKeyB, "1.2.3.4", 12345) { IsStatic = isStatic, IsTrusted = !isStatic });

            ctx.RlpxPeer.CreateIncoming(receiveHello: false, CreateIncomingSessionTemplate(TestItem.PublicKeyB));
            Session session = ctx.Sessions.Last();
            InitSession(session);
            protocols.ReceiveHello(session);

            AssertGenuineSessionKept(ctx, session);
        }

        [Test]
        public async Task Disconnect_before_handshake_notification_does_not_create_a_peer()
        {
            await using Context ctx = new();
            ctx.RlpxPeer.SessionCreated += (_, e) => e.Session.HandshakeComplete += (_, _) =>
                e.Session.MarkDisconnected(DisconnectReason.ConnectionClosed, DisconnectType.Remote, "closed");
            ctx.PeerManager.Start();
            ctx.RlpxPeer.CreateIncoming(receiveHello: false, CreateIncomingSessionTemplate(TestItem.PublicKeyB));

            Assert.That(ctx.PeerPool.TryGet(TestItem.PublicKeyB, out _), Is.False);
        }

        [Test]
        public async Task Hello_after_disconnect_does_not_create_a_peer()
        {
            await using Context ctx = new();
            ctx.PeerManager.Start();
            ctx.RlpxPeer.CreateIncoming(receiveHello: false, CreateIncomingSessionTemplate(TestItem.PublicKeyB));
            Session session = ctx.Sessions.Single();
            session.MarkDisconnected(DisconnectReason.ConnectionClosed, DisconnectType.Remote, "closed");

            ctx.PeerManager.OnP2PProtocolInitialized(session);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.PeerManager.ActivePeers, Is.Empty);
                Assert.That(ctx.PeerPool.TryGet(TestItem.PublicKeyB, out _), Is.False);
            }
        }

        [Test]
        public async Task Hello_over_the_hard_limit_does_not_activate_the_peer()
        {
            await using Context ctx = new(maxActivePeers: 1);
            ctx.PeerManager.Start();
            PrivateKeyGenerator keyGenerator = new();
            for (int i = 0; i < 11; i++)
            {
                PublicKey key = keyGenerator.Generate().PublicKey;
                ctx.PeerPool.ActivePeers[key] = new Peer(new Node(key, "203.0.113.2", 30303));
            }

            ctx.RlpxPeer.CreateIncoming(CreateIncomingSessionTemplate(TestItem.PublicKeyB));
            Session session = ctx.Sessions.Single();
            InitSession(session);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(session.IsClosing, Is.True);
                Assert.That(ctx.PeerPool.ActivePeers.ContainsKey(TestItem.PublicKeyB), Is.False);
            }
        }

        [Test]
        public async Task Pending_inbound_limit_admits_one_session_of_a_privileged_peer([Values] bool isStatic)
        {
            await using Context ctx = new(maxActivePeers: 0);
            ctx.PeerManager.Start();
            ctx.PeerPool.GetOrAdd(new Node(TestItem.PublicKeyC, "1.2.3.5", 12345) { IsStatic = isStatic, IsTrusted = !isStatic });
            for (int i = 0; i < 10; i++) ctx.RlpxPeer.CreateIncoming(receiveHello: false, CreateIncomingSessionTemplate(TestItem.PublicKeyB));

            Session template = CreateIncomingSessionTemplate(TestItem.PublicKeyC);
            ctx.RlpxPeer.CreateIncoming(receiveHello: false, template);
            Session privileged = ctx.Sessions.Last();
            ctx.RlpxPeer.CreateIncoming(receiveHello: false, template);
            Session secondClaim = ctx.Sessions.Last();
            InitSession(privileged);
            InitSession(secondClaim);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(privileged.IsClosing, Is.False);
                Assert.That(secondClaim.IsClosing, Is.True);
            }
        }

        [Test]
        public async Task Pending_inbound_limit_releases_capacity_on_hello_or_disconnect([Values] bool receiveHello)
        {
            await using Context ctx = new(maxActivePeers: 1);
            ctx.Stats = Substitute.For<INodeStatsManager>();
            ctx.CreatePeerManager();
            ctx.PeerManager.Start();
            Session template = CreateIncomingSessionTemplate(TestItem.PublicKeyB);
            for (int i = 0; i < 11; i++) ctx.RlpxPeer.CreateIncoming(receiveHello: false, template);

            ctx.RlpxPeer.CreateIncoming(receiveHello: false, template);
            Session overflow = ctx.Sessions.Last();
            InitSession(overflow);
            Assert.That(overflow.IsClosing, Is.True);
            ctx.Stats.DidNotReceive().GetOrAdd(Arg.Any<Node>());

            Session pending = ctx.Sessions[0];
            if (receiveHello)
                ctx.PeerManager.OnP2PProtocolInitialized(pending);
            else
                pending.MarkDisconnected(DisconnectReason.ConnectionClosed, DisconnectType.Remote, "closed");

            ctx.RlpxPeer.CreateIncoming(receiveHello: false, template);
            Session next = ctx.Sessions.Last();
            InitSession(next);
            Assert.That(next.IsClosing, Is.False);
        }

        private static void AssertGenuineSessionKept(Context ctx, Session genuine)
        {
            Peer peer = ctx.PeerManager.ActivePeers.Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(genuine.Direction == ConnectionDirection.In ? peer.InSession : peer.OutSession, Is.SameAs(genuine));
                Assert.That(genuine.IsClosing, Is.False);
                Assert.That(ctx.Stats.IsConnectionDelayed(genuine.Node).DelayReason,
                    Is.Not.AnyOf(NodeStatsEventType.Disconnect, NodeStatsEventType.LocalDisconnectDelay),
                    "the unproven session's disconnect was recorded against the claimed identity");
            }
        }

        private static Session CreateIncomingSessionTemplate(PublicKey remoteNodeId)
        {
            Session session = new(30303, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance);
            session.RemoteHost = "1.2.3.4";
            session.RemotePort = 12345;
            session.RemoteNodeId = remoteNodeId;
            return session;
        }

        private static void InitSession(Session session) => session.Init(5, Substitute.For<IPacketSender>());

        [Test]
        public void Will_return_exception_in_port() =>
            Assert.Throws<ArgumentException>(static () => new Enode(enode3String));

        [Test]
        public void Will_return_exception_in_dns() =>
            Assert.Throws<ArgumentException>(static () => new Enode(enode4String));

        [Test]
        public void Will_return_exception_when_there_is_no_port() =>
            Assert.Throws<ArgumentException>(static () => new Enode(enode5String));

        [Test]
        public void Will_parse_ports_correctly_when_there_are_two_different_ports()
        {
            Enode enode = new(enode6String);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(enode.Port, Is.EqualTo(12345));
                Assert.That(enode.DiscoveryPort, Is.EqualTo(12345));
            }
        }

        [Test]
        public void Will_parse_port_correctly_when_there_is_only_one()
        {
            Enode enode = new(enode7String);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(enode.Port, Is.EqualTo(12345));
                Assert.That(enode.DiscoveryPort, Is.EqualTo(6789));
            }
        }

        [Test]
        public void Will_return_exception_on_wrong_ports_part() =>
            Assert.Throws<ArgumentException>(static () => new Enode(enode8String));

        [Test]
        public void Will_return_exception_on_duplicated_discovery_port_part() =>
            Assert.Throws<ArgumentException>(static () => new Enode(enode9String));

        [Test]
        public void Will_return_exception_on_wrong_form_of_discovery_port_part() =>
            Assert.Throws<ArgumentException>(static () => new Enode(enode10String));
        [Test]
        public async Task Will_accept_static_connection()
        {
            await using Context ctx = new();
            ctx.NetworkConfig.MaxActivePeers = 1;
            ctx.StaticNodesManager.IsStatic(Arg.Is<NetworkNode>(n => n.Enode!.Info == enode2String)).Returns(true);

            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            Enode enode1 = new(enode1String);
            Node node1 = new(enode1.PublicKey, new IPEndPoint(enode1.HostIp, enode1.Port));
            Session session1 = new(30303, node1, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance,
                LimboLogs.Instance);

            Enode enode2 = new(enode2String);
            Node node2 = new(enode2.PublicKey, new IPEndPoint(enode2.HostIp, enode2.Port));
            Session session2 = new(30303, node2, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance,
                LimboLogs.Instance);

            ctx.RlpxPeer.CreateIncoming(session1, session2);
            Assert.That(ctx.PeerManager.ActivePeers.Count, Is.EqualTo(2));
        }

        [Test]
        public async Task MaxActivePeers_is_not_inflated_by_static_or_trusted()
        {
            await using Context ctx = new(maxActivePeers: 20);
            Assert.That(ctx.PeerManager.MaxActivePeers, Is.EqualTo(20));

            ctx.PeerPool.GetOrAdd(new Node(TestItem.PublicKeyA, "1.2.3.4", 1) { IsStatic = true });
            ctx.PeerPool.GetOrAdd(new Node(TestItem.PublicKeyB, "1.2.3.5", 1) { IsTrusted = true });

            Assert.That(ctx.PeerManager.MaxActivePeers, Is.EqualTo(20), "static and trusted peers do not inflate the limit");
        }

        // Migrated from ProtocolValidatorTests: the capacity policy moved into the peer manager,
        // applied when a session completes the P2P Hello exchange.
        [TestCase(11, 10, true)]
        [TestCase(10, 10, false)]
        [TestCase(9, 10, false)]
        public async Task On_max_active_peer_limit(int activePeerCount, int maxActivePeer, bool shouldDisconnect)
        {
            await using Context ctx = new(maxActivePeers: maxActivePeer);
            PrivateKeyGenerator keyGenerator = new();
            for (int i = 0; i < activePeerCount; i++)
            {
                PublicKey key = keyGenerator.Generate().PublicKey;
                ctx.PeerPool.ActivePeers[key] = new Peer(new Node(key, "1.2.3.4", 30303));
            }

            ISession session = Substitute.For<ISession>();
            session.Node.Returns(new Node(TestItem.PublicKeyA, "1.2.3.4", 30303)); // plain (non-static, non-trusted)
            session.Direction.Returns(ConnectionDirection.Out);
            ctx.PeerManager.OnP2PProtocolInitialized(session);

            if (shouldDisconnect)
            {
                session.Received(1).InitiateDisconnect(DisconnectReason.TooManyPeers, Arg.Any<string>());
            }
            else
            {
                session.DidNotReceive().InitiateDisconnect(DisconnectReason.TooManyPeers, Arg.Any<string>());
            }
        }

        [Test]
        [NonParallelizable]
        public async Task Will_agree_on_which_session_to_disconnect_when_connecting_at_once([Values] bool shouldLose,
            [Values(ConnectionDirection.In, ConnectionDirection.Out)] ConnectionDirection firstDirection)
        {
            await using Context ctx = new();

            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            Session session1 = new(30303, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance,
                LimboLogs.Instance);

            session1.RemoteHost = "1.2.3.4";
            session1.RemotePort = 12345;
            session1.RemoteNodeId =
                (firstDirection == ConnectionDirection.In)
                    ? (shouldLose ? TestItem.PublicKeyB : TestItem.PublicKeyC)
                    : (shouldLose ? TestItem.PublicKeyC : TestItem.PublicKeyB);

            bool expectedOutSessionClosing = firstDirection == ConnectionDirection.In ? shouldLose : !shouldLose;

            if (firstDirection == ConnectionDirection.In)
            {
                ctx.RlpxPeer.CreateIncoming(session1);
                if (!await ctx.RlpxPeer.ConnectAsync(session1.Node))
                {
                    throw new NetworkingException($"Failed to connect to {session1.Node:s}", NetworkExceptionType.TargetUnreachable);
                }
            }
            else
            {
                // Dialing rlpx directly would leave the session unowned: the peer manager only keeps an
                // outgoing session for a peer it already made active. Adding the node to the pool makes it
                // dial, which activates the peer and attaches the OUT session before the IN one arrives.
                ctx.RlpxPeer.SessionCreated += HandshakeOnCreate;
                ctx.PeerPool.GetOrAdd(session1.Node);
                Assert.That(() => ctx.PeerManager.ActivePeers.SingleOrDefault()?.OutSession,
                    Is.Not.Null.After(_delayLonger, 20), "peer manager did not establish the OUT session");
                ctx.RlpxPeer.SessionCreated -= HandshakeOnCreate;
                ctx.RlpxPeer.CreateIncoming(session1);
            }

            AssertAgreedOnSessionToDisconnect(ctx, expectedOutSessionClosing);
        }

        [Test]
        [NonParallelizable]
        public async Task Will_agree_on_which_session_to_disconnect_when_incoming_arrives_while_dialing([Values] bool keepIn)
        {
            PublicKey remoteNodeId = keepIn ? TestItem.PublicKeyB : TestItem.PublicKeyC;
            Session incoming = new(30303, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance)
            {
                RemoteHost = "1.2.3.4",
                RemotePort = 12345,
                RemoteNodeId = remoteNodeId
            };

            await using Context ctx = new();
            bool injected = false;
            InterfaceLogger underlyingLogger = Substitute.For<InterfaceLogger>();
            underlyingLogger.IsTrace.Returns(true);
            // Traced after the dial activates the peer but before it marks the peer as awaiting the connection.
            underlyingLogger
                .When(static logger => logger.Trace(Arg.Is<string>(static text => text.StartsWith("CONNECTING TO"))))
                .Do(_ =>
                {
                    ctx.RlpxPeer.CreateIncoming(incoming);
                    injected = true;
                });
            ILogger logger = new(underlyingLogger);
            ILogManager logManager = Substitute.For<ILogManager>();
            logManager.GetClassLogger<PeerManager>().Returns(logger);
            ctx.CreatePeerManager(logManager);

            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            ctx.TestNodeSource.AddNode(new Node(remoteNodeId, incoming.RemoteHost, incoming.RemotePort));

            // The mock announces the dialed session, and the peer manager attaches it, before the connect is counted.
            await ctx.RlpxPeer.WaitForConnectCallsAsync(1, TimeSpan.FromMilliseconds(_delayLonger));
            Assert.That(injected, Is.True, "the incoming session was not injected into the dial window");

            Peer activePeer = ctx.PeerManager.ActivePeers.Single();
            InitializeSessions(activePeer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(HasAgreedOnSessionToDisconnect(activePeer, expectedOutSessionClosing: keepIn), Is.True);
                Assert.That(ctx.PeerManager.ActivePeers.Count, Is.EqualTo(1));
            }
        }

        [Test]
        [NonParallelizable]
        public async Task Will_agree_on_which_session_to_disconnect_when_incoming_and_outgoing_attach_concurrently()
        {
            // No hook exists between the attach check and the attach, so the race is run many times over.
            const int attempts = 100;
            await using Context ctx = new(parallelism: 1, maxActivePeers: attempts);
            Session? incoming = null;
            Task incomingAdded = Task.CompletedTask;
            using Barrier start = new(2);
            InterfaceLogger underlyingLogger = Substitute.For<InterfaceLogger>();
            underlyingLogger.IsTrace.Returns(true);
            // Releases the incoming session together with the dial's own session.
            underlyingLogger
                .When(static logger => logger.Trace(Arg.Is<string>(static text => text.StartsWith("CONNECTING TO"))))
                .Do(_ =>
                {
                    Session session = incoming!;
                    Volatile.Write(ref incomingAdded, Task.Run(() =>
                    {
                        start.SignalAndWait();
                        ctx.RlpxPeer.CreateIncoming(session);
                    }));
                    start.SignalAndWait();
                });
            ILogger logger = new(underlyingLogger);
            ILogManager logManager = Substitute.For<ILogManager>();
            logManager.GetClassLogger<PeerManager>().Returns(logger);
            ctx.CreatePeerManager(logManager);

            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            for (int attempt = 0; attempt < attempts; attempt++)
            {
                PublicKey remoteNodeId = new PrivateKeyGenerator().Generate().PublicKey;
                incoming = new Session(30303, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance)
                {
                    RemoteHost = "1.2.3.4",
                    RemotePort = 12345,
                    RemoteNodeId = remoteNodeId
                };
                ctx.TestNodeSource.AddNode(new Node(remoteNodeId, incoming.RemoteHost, incoming.RemotePort));
                await ctx.RlpxPeer.WaitForConnectCallsAsync(attempt + 1, TimeSpan.FromMilliseconds(_delayLonger));
                await Volatile.Read(ref incomingAdded);

                Peer peer = ctx.PeerManager.ActivePeers.Single(p => p.Node.Id == remoteNodeId);
                InitializeSessions(peer);
                Assert.That(peer.InSession is not null && peer.OutSession is not null && peer.InSession.IsClosing != peer.OutSession.IsClosing,
                    Is.True, $"attempt {attempt}: exactly one direction must be disconnected");
            }
        }

        private void AssertAgreedOnSessionToDisconnect(Context ctx, bool expectedOutSessionClosing)
        {
            Assert.That(() =>
            {
                Peer? activePeer = ctx.PeerManager.ActivePeers.SingleOrDefault();
                if (activePeer is null) return false;

                InitializeSessions(activePeer);
                return HasAgreedOnSessionToDisconnect(activePeer, expectedOutSessionClosing);
            }, Is.True.After(_delayLonger, 20));

            Assert.That(() => ctx.PeerManager.ActivePeers.Count, Is.EqualTo(1).After(_delay, 10));
        }

        /// <summary>Completes the handshake and P2P init, which is when a session's deferred disconnect takes effect.</summary>
        private static void InitializeSessions(Peer peer)
        {
            PacketSender packetSender = new(Substitute.For<IMessageSerializationService>(), LimboLogs.Instance, TimeSpan.Zero);

            void EnsureSession(ISession? session)
            {
                if (session is null) return;
                if (session.State < SessionState.HandshakeComplete) session.Handshake(session.Node.Id);
                if (session.State < SessionState.Initialized) session.Init(5, packetSender);
            }

            EnsureSession(peer.OutSession);
            EnsureSession(peer.InSession);
        }

        private static bool HasAgreedOnSessionToDisconnect(Peer peer, bool expectedOutSessionClosing) =>
            peer.OutSession is not null
            && peer.InSession is not null
            && peer.OutSession.IsClosing == expectedOutSessionClosing
            && peer.InSession.IsClosing != expectedOutSessionClosing;

        private void HandshakeOnCreate(object? sender, SessionEventArgs e) => e.Session.Handshake(e.Session.RemoteNodeId!);

        [Test]
        public async Task Will_not_dial_a_node_carrying_this_nodes_own_identity()
        {
            await using Context ctx = new();
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            ctx.TestNodeSource.AddNode(new Node(TestItem.PublicKeyA, "1.2.3.4", 30303));

            Assert.That(() => ctx.RlpxPeer.ConnectAsyncCallsCount, Is.EqualTo(0).After(_delay),
                "a discovered node carrying the local identity is a hairpinned self-dial and must never be attempted");
        }

        [Test]
        public async Task Will_not_select_a_static_node_carrying_this_nodes_own_identity()
        {
            await using Context ctx = new();
            ctx.RlpxPeer.MakeItFail();
            const long neverRanked = -424242;
            Node self = new(TestItem.PublicKeyA, "1.2.3.4", 30303) { IsStatic = true, CurrentReputation = neverRanked };
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            ctx.TestNodeSource.AddNode(new Node(new PrivateKeyGenerator().Generate().PublicKey, "5.6.7.8", 30303));
            ctx.TestNodeSource.AddNode(self);
            await Task.Delay(_delayLonger);

            Assert.That(self.CurrentReputation, Is.EqualTo(neverRanked),
                "a static peer bypasses the pre-candidate filters, so the local identity has to be dropped from the static projection too - otherwise it is selected every round, discarded again at dial time without taking a slot, and the update loop never reaches its idle delay");
        }

        [Test]
        public async Task Will_fill_up_on_disconnects()
        {
            await using Context ctx = new();
            ctx.SetupPersistedPeers(50);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            await ctx.RlpxPeer.WaitForConnectCallsAsync(25, TimeSpan.FromSeconds(30));
            Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.AtLeast(25));
            ctx.DisconnectAllSessions();

            await ctx.RlpxPeer.WaitForConnectCallsAsync(50, TimeSpan.FromSeconds(30));
            Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.AtLeast(50));
        }

        [Test]
        public async Task Ok_if_fails_to_connect()
        {
            await using Context ctx = new();
            ctx.SetupPersistedPeers(50);
            ctx.RlpxPeer.MakeItFail();
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            // Wait for at least one failed connect attempt so we know the manager has cycled.
            await ctx.RlpxPeer.WaitForConnectCallsAsync(1, TimeSpan.FromSeconds(30));

            // ActivePeers transiently holds a peer between AddActivePeer (before ConnectAsync) and
            // DeactivatePeerIfDisconnected (after ConnectAsync returns false). Sessions, however,
            // is only populated when ConnectAsync actually creates a session — which the failing
            // mock never does. That's the invariant this test is asserting.
            lock (ctx.Sessions) Assert.That(ctx.Sessions, Is.Empty);
        }

        [Test]
        [NonParallelizable]
        public async Task Will_fill_up_over_and_over_again_on_disconnects()
        {
            await using Context ctx = new();
            ctx.SetupPersistedPeers(50);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            TimeSpan prevConnectingDelay = StatsParameters.Instance.EventParams[NodeStatsEventType.Connecting].ReconnectDelay;
            StatsParameters.Instance.EventParams[NodeStatsEventType.Connecting] = (TimeSpan.Zero, 0);
            int[] prevDisconnectDelays = StatsParameters.Instance.DisconnectDelays;
            StatsParameters.Instance.DisconnectDelays = new[] { 0 };

            try
            {
                for (int i = 0; i < 10; i++)
                {
                    await ctx.WaitForActivePeersAsync(25, TimeSpan.FromSeconds(60));
                    ctx.DisconnectAllSessions();
                }
            }
            finally
            {
                StatsParameters.Instance.EventParams[NodeStatsEventType.Connecting] = (prevConnectingDelay, 0);
                StatsParameters.Instance.DisconnectDelays = prevDisconnectDelays;
            }
        }

        [Test]
        public async Task Will_fill_up_over_and_over_again_on_newly_discovered()
        {
            await using Context ctx = new();
            ctx.SetupPersistedPeers(0);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            for (int i = 0; i < 10; i++)
            {
                ctx.DiscoverNew(25);
                Assert.That(() => ctx.PeerManager.ActivePeers.Count, Is.EqualTo(25).After(_delayLonger, 10));
                ctx.DisconnectAllSessions();
            }
        }

        [Test]
        public async Task Will_not_stop_trying_on_rlpx_connection_failure()
        {
            await using Context ctx = new();
            ctx.SetupPersistedPeers(0);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            ctx.RlpxPeer.MakeItFail();

            for (int i = 0; i < 10; i++)
            {
                ctx.DiscoverNew(25);
                // The manager keeps retrying failed peers in the background, so the counter never
                // settles — assert it reaches each cycle's threshold instead of an exact value.
                await ctx.RlpxPeer.WaitForConnectCallsAsync(25 * (i + 1), TimeSpan.FromSeconds(30));
                Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.AtLeast(25 * (i + 1)));
            }
        }

        [Test]
        public async Task Will_not_stop_trying_on_any_failure()
        {
            await using Context ctx = new(maxActivePeers: 110);

            ctx.Stats = Substitute.For<INodeStatsManager>();
            ctx.Stats
                .When(it => it.ReportEvent(Arg.Any<Node>(), NodeStatsEventType.ConnectionFailed))
                .Throw(new Exception("test exception"));

            Enumerable.Range(0, 110).ForEach((idx) =>
            {
                PublicKey key = new PrivateKeyGenerator().Generate().PublicKey;
                ctx.PeerPool.GetOrAdd(new Node(key, "1.2.3.4", idx));
            });

            ctx.CreatePeerManager();
            ctx.SetupPersistedPeers(0);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            ctx.RlpxPeer.MakeItFail();

            Assert.That(() => ctx.RlpxPeer.ConnectAsyncCallsCount, Is.GreaterThan(100).After(10000, 10));
            await ctx.PeerManager.StopAsync();
        }

        [Test]
        public async Task IfPeerAdded_with_invalid_chain_then_do_not_connect()
        {
            await using Context ctx = new();
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            NetworkNode networkNode = new(ctx.GenerateEnode());
            ctx.Stats.ReportFailedValidation(new Node(networkNode), CompatibilityValidationType.NetworkId);

            ctx.PeerPool.GetOrAdd(networkNode);

            Assert.That(() => ctx.PeerPool.ActivePeers.Count, Is.EqualTo(0).After(_delay, 10));
        }

        private readonly int _delay = 500;
        // Connections go through the update loop and several thread-pool hops while the fixture's other managers run;
        // the poll returns as soon as the count is reached.
        private readonly int _connectWait = 10_000;

        private readonly int _delayLong = 1000;
        private readonly int _delayLonger = 3000;

        [Test]
        [Ignore("Behaviour changed that allows peers to go over max if awaiting response")]
        public async Task Will_fill_up_with_incoming_over_and_over_again_on_disconnects()
        {
            await using Context ctx = new();
            ctx.SetupPersistedPeers(0);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            for (int i = 0; i < 10; i++)
            {
                ctx.CreateNewIncomingSessions(25);
                Assert.That(() => ctx.PeerManager.ActivePeers.Count, Is.EqualTo(25).After(_delay, 10));
            }
        }

        [Test]
        [Explicit("CI issues - bad test design")]
        public async Task Will_fill_up_over_and_over_again_on_disconnects_and_when_ids_keep_changing()
        {
            await using Context ctx = new();
            ctx.SetupPersistedPeers(50);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            int currentCount = 0;
            int maxCount = 0;
            for (int i = 0; i < 10; i++)
            {
                currentCount += 25;
                maxCount += 50;
                Assert.That(() => ctx.RlpxPeer.ConnectAsyncCallsCount, Is.InRange(currentCount, maxCount).After(_delayLonger * 2, 10));
                Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.InRange(currentCount, maxCount));
                ctx.HandshakeAllSessions();
                await Task.Delay(_delay);
                ctx.DisconnectAllSessions();
            }

            await ctx.PeerManager.StopAsync();
            ctx.DisconnectAllSessions();

            Assert.That(
                () => ctx.PeerManager.CandidatePeers.All(p => p.OutSession is null),
                Is.True.After(2000, 10));
        }

        [Test]
        [Explicit("CI issues - bad test design")]
        public async Task Will_fill_up_over_and_over_again_on_disconnects_and_when_ids_keep_changing_with_max_candidates_40()
        {
            await using Context ctx = new();
            ctx.NetworkConfig.MaxCandidatePeerCount = 40;
            ctx.NetworkConfig.CandidatePeerCountCleanupThreshold = 30;
            ctx.NetworkConfig.PersistedPeerCountCleanupThreshold = 40;
            ctx.SetupPersistedPeers(50);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            int currentCount = 0;
            int count = 35;
            for (int i = 0; i < 10; i++)
            {
                currentCount += count;
                await Task.Delay(_delayLong);
                Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.InRange(currentCount, currentCount + count));
                ctx.HandshakeAllSessions();
                await Task.Delay(_delay);
                ctx.DisconnectAllSessions();
            }
        }

        [Test]
        [Explicit("CI issues - bad test design")]
        public async Task Will_fill_up_over_and_over_again_on_disconnects_and_when_ids_keep_changing_with_max_candidates_40_with_random_incoming_connections()
        {
            await using Context ctx = new();
            ctx.NetworkConfig.MaxCandidatePeerCount = 40;
            ctx.NetworkConfig.CandidatePeerCountCleanupThreshold = 30;
            ctx.NetworkConfig.PersistedPeerCountCleanupThreshold = 40;
            ctx.SetupPersistedPeers(50);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            int count = 35;
            int currentCount = 0;
            for (int i = 0; i < 10; i++)
            {
                currentCount += count;
                await Task.Delay(_delayLong);
                Assert.That(ctx.RlpxPeer.ConnectAsyncCallsCount, Is.InRange(currentCount, currentCount + count));
                ctx.HandshakeAllSessions();
                await Task.Delay(_delay);
                ctx.CreateIncomingSessions();
                await Task.Delay(_delay);
                ctx.DisconnectAllSessions();
            }
        }

        [Test]
        public async Task Will_not_cleanup_active_peers()
        {
            await using Context ctx = new();
            ctx.NetworkConfig.MaxCandidatePeerCount = 2;
            ctx.NetworkConfig.CandidatePeerCountCleanupThreshold = 1;
            ctx.NetworkConfig.PersistedPeerCountCleanupThreshold = 1;
            ctx.SetupPersistedPeers(4);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            Assert.That(
                () => ctx.PeerManager.ActivePeers.Count,
                Is.EqualTo(4).After(5000, 100));
        }

        [Test]
        public async Task Will_load_static_nodes_and_connect_to_them()
        {
            await using Context ctx = new();
            const int nodesCount = 5;
            List<NetworkNode> staticNodes = ctx.CreateNodes(nodesCount);
            ctx.StaticNodesManager.DiscoverNodes(Arg.Any<CancellationToken>()).Returns(staticNodes.Select(static n => new Node(n, true)).ToAsyncEnumerable());
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();

            foreach (NetworkNode node in staticNodes)
            {
                ctx.TestNodeSource.AddNode(new Node(TestItem.PublicKeyA, node.Host, node.Port));
            }

            Assert.That(() => ctx.PeerManager.ActivePeers.Count(static p => p.Node.IsStatic), Is.EqualTo(nodesCount).After(_connectWait, 10));
        }

        [Test]
        public async Task Will_disconnect_on_remove_static_node()
        {
            await using Context ctx = new();
            const int nodesCount = 5;
            int disconnections = 0;
            List<NetworkNode> staticNodes = ctx.CreateNodes(nodesCount);
            ctx.StaticNodesManager.DiscoverNodes(Arg.Any<CancellationToken>()).Returns(staticNodes.Select(n => new Node(n, true)).ToAsyncEnumerable());
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            await ctx.RlpxPeer.WaitForConnectCallsAsync(nodesCount, TimeSpan.FromSeconds(30));

            void DisconnectHandler(object? o, DisconnectEventArgs e) => disconnections++;
            ctx.Sessions.ForEach(s => s.Disconnected += DisconnectHandler);

            ctx.StaticNodesManager.NodeRemoved += Raise.EventWith<NodeEventArgs>(new ExplicitNodeRemovalEventArgs(
                new Node(staticNodes.First())));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.PeerManager.ActivePeers.Count(p => p.Node.IsStatic), Is.EqualTo(nodesCount - 1));
                Assert.That(disconnections, Is.EqualTo(1));
            }
        }

        // One method per case: the assertion reads the process-wide Metrics.PeerCount, which any other active peer in the
        // assembly changes, and a [NonParallelizable] on a parameterized method does not isolate it (nunit/nunit#3371).
        [Test]
        [NonParallelizable]
        public Task Will_connect_and_disconnect_on_peer_management() => AssertConnectAndDisconnectOnPeerManagement(false);

        [Test]
        [NonParallelizable]
        public Task Will_connect_and_disconnect_on_peer_management_with_reconnect_during_removal() => AssertConnectAndDisconnectOnPeerManagement(true);

        private static async Task AssertConnectAndDisconnectOnPeerManagement(bool reconnectDuringRemoval)
        {
            await using Context ctx = new();
            int disconnections = 0;
            long peerCountBefore = Interlocked.Read(ref Metrics.PeerCount);
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            NetworkNode node = new(ctx.GenerateEnode());
            ctx.PeerPool.GetOrAdd(node);
            await ctx.RlpxPeer.WaitForConnectCallsAsync(1, TimeSpan.FromSeconds(30));

            void DisconnectHandler(object? o, DisconnectEventArgs e) => disconnections++;
            Assert.That(ctx.PeerManager.ActivePeers.Select(p => p.Node.Id), Is.EqualTo(new[] { node.NodeId }));

            ctx.Sessions.ForEach(s => s.Disconnected += DisconnectHandler);
            // An IN session admitted after the removed session is marked closing, but before its disconnect handlers run.
            if (reconnectDuringRemoval)
            {
                Session removedSession = ctx.Sessions.Single();
                removedSession.Disconnecting += (_, _) => ctx.RlpxPeer.CreateIncoming(new Session(30303, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance)
                {
                    RemoteHost = removedSession.RemoteHost,
                    RemotePort = removedSession.RemotePort,
                    RemoteNodeId = removedSession.RemoteNodeId
                });
            }

#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
            Assert.That(ctx.PeerPool.TryRemove(node.NodeId, out _), Is.True);
#pragma warning restore NUnit2045
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.PeerManager.ActivePeers, Is.Empty);
                Assert.That(disconnections, Is.EqualTo(1));
                Assert.That(Interlocked.Read(ref Metrics.PeerCount), Is.EqualTo(peerCountBefore));
                Assert.That(ctx.Sessions, Has.Count.EqualTo(reconnectDuringRemoval ? 2 : 1));
                Assert.That(ctx.Sessions.Select(s => s.State), Has.All.GreaterThanOrEqualTo(SessionState.Disconnecting));
            }
        }

        [Test]
        public async Task Will_only_add_same_peer_once()
        {
            await using Context ctx = new();
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            NetworkNode node = new(ctx.GenerateEnode());
            ctx.PeerPool.GetOrAdd(node);
            ctx.PeerPool.GetOrAdd(node);
            ctx.PeerPool.GetOrAdd(node);
            await Task.Delay(_delayLong);
            Assert.That(ctx.PeerManager.ActivePeers, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task RemovePeer_should_fail_if_peer_not_added()
        {
            await using Context ctx = new();
            ctx.PeerPool.Start();
            ctx.PeerManager.Start();
            NetworkNode node = new(ctx.GenerateEnode());
            Assert.That(() => ctx.PeerPool.TryRemove(node.NodeId, out _), Is.False.After(_delay, 10));
        }

        /// <summary>
        /// A stats manager that answers from <paramref name="inner"/> and runs <paramref name="onNodeChecked"/>
        /// on every compatibility lookup, the one the dial fast path makes per candidate.
        /// </summary>
        private static INodeStatsManager ForwardingStats(INodeStatsManager inner, Action<Node> onNodeChecked)
        {
            INodeStatsManager stats = Substitute.For<INodeStatsManager>();
            stats.GetOrAdd(Arg.Any<Node>()).Returns(call => inner.GetOrAdd(call.Arg<Node>()));
            stats.GetCurrentReputation(Arg.Any<Node>()).Returns(call => inner.GetCurrentReputation(call.Arg<Node>()));
            stats.IsConnectionDelayed(Arg.Any<Node>()).Returns(call => inner.IsConnectionDelayed(call.Arg<Node>()));
            stats.HasFailedValidation(Arg.Any<Node>()).Returns(call => inner.HasFailedValidation(call.Arg<Node>()));
            stats.FindCompatibilityValidationResult(Arg.Any<Node>()).Returns(call =>
            {
                Node node = call.Arg<Node>();
                onNodeChecked(node);
                return inner.FindCompatibilityValidationResult(node);
            });

            return stats;
        }

        private class Context : IAsyncDisposable
        {
            public RlpxMock RlpxPeer { get; }
            public IDiscoveryApp DiscoveryApp { get; }
            public INodeStatsManager Stats { get; set; }
            public INetworkStorage Storage { get; }
            public NodesLoader NodesLoader { get; }
            public PeerManager PeerManager { get; set; } = null!;
            public IPeerPool PeerPool { get; }
            public INetworkConfig NetworkConfig { get; }
            public IStaticNodesManager StaticNodesManager { get; }
            public TestNodeSource TestNodeSource { get; }
            public List<Session> Sessions { get; } = [];
            private readonly TimeProvider _timeProvider;

            public Context(int parallelism = 0, int maxActivePeers = 25, ILogManager? peerManagerLogManager = null, TimeProvider? timeProvider = null)
            {
                _timeProvider = timeProvider ?? TimeProvider.System;
                RlpxPeer = new RlpxMock(Sessions);
                RlpxPeer.HelloReceived += session => PeerManager.OnP2PProtocolInitialized(session);
                DiscoveryApp = Substitute.For<IDiscoveryApp>();
                DiscoveryApp.DiscoverNodes(Arg.Any<CancellationToken>()).Returns(AsyncEnumerable.Empty<Node>());
                ITimerFactory timerFactory = Substitute.For<ITimerFactory>();
                Stats = new NodeStatsManager(timerFactory, LimboLogs.Instance);
                Storage = new InMemoryStorage();
                NodesLoader = new NodesLoader(new NetworkConfig(), Stats, Storage, new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 30303), LimboLogs.Instance, new NodesLoaderOptions());
                NetworkConfig = new NetworkConfig();
                NetworkConfig.MaxActivePeers = maxActivePeers;
                NetworkConfig.PeersPersistenceInterval = 50;
                NetworkConfig.NumConcurrentOutgoingConnects = parallelism;
                NetworkConfig.MaxOutgoingConnectPerSec = int.MaxValue; // zero interval: a finite rate can throttle a back-to-back dial off the fast path
                StaticNodesManager = Substitute.For<IStaticNodesManager>();
                StaticNodesManager.DiscoverNodes(Arg.Any<CancellationToken>()).Returns(AsyncEnumerable.Empty<Node>());
                TestNodeSource = new TestNodeSource();
                CompositeNodeSource nodeSources = new(NodesLoader, DiscoveryApp, StaticNodesManager, TestNodeSource);
                ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
                PeerPool = new PeerPool(nodeSources, Stats, Storage, NetworkConfig, LimboLogs.Instance, trustedNodesManager);
                CreatePeerManager(peerManagerLogManager);
            }

            public void CreatePeerManager(ILogManager? logManager = null) => PeerManager = new PeerManager(RlpxPeer, PeerPool, Stats, NetworkConfig, new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 30303), logManager ?? LimboLogs.Instance, _timeProvider);

            public void SetupPersistedPeers(int count) => Storage.UpdateNodes(CreateNodes(count));

            public void CreateIncomingSessions()
            {
                Session[] clone;

                lock (Sessions)
                {
                    clone = Sessions.ToArray();
                }

                RlpxPeer.CreateIncoming(clone);
            }

            public void HandshakeAllSessions()
            {
                Session[] clone;
                lock (Sessions)
                {
                    clone = Sessions.ToArray();
                }

                foreach (Session session in clone)
                {
                    session.Handshake(new PrivateKeyGenerator().Generate().PublicKey);
                }
            }

            public void CreateNewIncomingSessions(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    RlpxPeer.CreateRandomIncoming();
                }
            }

            public List<NetworkNode> CreateNodes(int count)
            {
                List<NetworkNode> nodes = [];
                for (int i = 0; i < count; i++)
                {
                    PrivateKeyGenerator generator = new();
                    string enode = GenerateEnode(generator);
                    NetworkNode node = new(enode);
                    nodes.Add(node);
                }

                return nodes;
            }

            public void DiscoverNew(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    TestNodeSource.AddNode(new Node(new PrivateKeyGenerator().Generate().PublicKey, "1.2.3.4", 1234));
                }
            }

            public void DisconnectAllSessions()
            {
                Session[] clone;
                lock (Sessions)
                {
                    clone = Sessions.ToArray();
                    Sessions.Clear();
                }

                foreach (Session session in clone)
                {
                    session.MarkDisconnected(DisconnectReason.Other, DisconnectType.Remote, "test");
                }
            }

            public async Task WaitForActivePeersAsync(int target, TimeSpan timeout)
            {
                // ActivePeers is updated synchronously by RlpxHostOnSessionCreated (subscribed by
                // PeerManager), which the mock invokes before raising ConnectCalled. So every time
                // ConnectCalled fires we have just gained — or could lose to a pending OnDisconnected —
                // an active peer. Re-evaluate on each ConnectCalled signal until we observe the target.
                if (PeerPool.ActivePeers.Count >= target) return;

                TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Action handler = () =>
                {
                    if (PeerPool.ActivePeers.Count >= target) tcs.TrySetResult();
                };
                RlpxPeer.ConnectCalled += handler;
                try
                {
                    if (PeerPool.ActivePeers.Count >= target) return;
                    await tcs.Task.WaitAsync(timeout);
                }
                catch (TimeoutException)
                {
                    Assert.Fail($"Timed out after {timeout} waiting for {target} active peers (current: {PeerPool.ActivePeers.Count})");
                }
                finally
                {
                    RlpxPeer.ConnectCalled -= handler;
                }
            }

            public string GenerateEnode(PrivateKeyGenerator? generator = null)
            {
                generator ??= new PrivateKeyGenerator();
                string enode = $"enode://{generator.Generate().PublicKey.ToString(false)}@52.141.78.53:30303";
                return enode;
            }

            public async ValueTask DisposeAsync()
            {
                await PeerManager.StopAsync();
                // Its timers would otherwise keep queueing work for the rest of the run.
                await PeerPool.StopAsync();
            }
        }

        private class RlpxMock(List<Session> sessions) : IRlpxHost
        {
            private readonly List<Session> _sessions = sessions;
            private NodeFilter _nodeFilter = NodeFilter.AcceptAll;
            private int _connectAsyncCallsCount;
            private int _shouldContactCallsCount;
            private int _plainOperationCanceledCount;
            private bool _throwPlainOperationCanceledOnCancellation;

            public ISessionMonitor SessionMonitor { get; } = null!;

            public event Action? ConnectCalled;

            public Task Init() => Task.CompletedTask;

            public Task<bool> ConnectAsync(Node node, CancellationToken cancellationToken = default)
            {
                if (_throwPlainOperationCanceledOnCancellation)
                {
                    Task<bool> connectTask = ThrowPlainOperationCanceled(cancellationToken);
                    OnConnectCalled();
                    return connectTask;
                }

                if (_isFailing)
                {
                    OnConnectCalled();
                    return Task.FromResult(false);
                }

                Session session = new(30313, node, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance,
                    LimboLogs.Instance);
                Track(session);
                lock (_sessions)
                {
                    _sessions.Add(session);
                }

                SessionCreated?.Invoke(this, new SessionEventArgs(session));
                OnConnectCalled();
                return Task.FromResult(true);
            }

            // Counted only once the call's session is registered and announced, so a waiter released by the
            // count never observes a connect whose session it cannot see yet.
            private void OnConnectCalled()
            {
                Interlocked.Increment(ref _connectAsyncCallsCount);
                ConnectCalled?.Invoke();
            }

            public async Task WaitForConnectCallsAsync(int totalCount, TimeSpan timeout)
            {
                if (ConnectAsyncCallsCount >= totalCount) return;

                TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Action handler = () =>
                {
                    if (ConnectAsyncCallsCount >= totalCount) tcs.TrySetResult();
                };
                ConnectCalled += handler;
                try
                {
                    if (ConnectAsyncCallsCount >= totalCount) return;
                    await tcs.Task.WaitAsync(timeout);
                }
                catch (TimeoutException)
                {
                    Assert.Fail($"Timed out after {timeout} waiting for {totalCount} ConnectAsync calls (current: {ConnectAsyncCallsCount})");
                }
                finally
                {
                    ConnectCalled -= handler;
                }
            }

            public void CreateRandomIncoming()
            {
                Session session = new(30313, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance);
                Track(session);
                lock (_sessions)
                {
                    _sessions.Add(session);
                }

                session.RemoteHost = "1.2.3.4";
                session.RemotePort = 12345;
                SessionCreated?.Invoke(this, new SessionEventArgs(session));
                session.Handshake(new PrivateKeyGenerator().Generate().PublicKey);
                HelloReceived?.Invoke(session);
            }

            public int ConnectAsyncCallsCount => Volatile.Read(ref _connectAsyncCallsCount);

            public int ShouldContactCallsCount => Volatile.Read(ref _shouldContactCallsCount);

            public int PlainOperationCanceledCount => Volatile.Read(ref _plainOperationCanceledCount);

            public void ThrowPlainOperationCanceledOnCancellation() => _throwPlainOperationCanceledOnCancellation = true;

            public Task Shutdown() => Task.CompletedTask;

            public int LocalPort => 0;
            public event EventHandler<SessionEventArgs>? SessionCreated;
            public event SessionDisconnectedEventHandler? SessionDisconnected;

            /// <summary>Raised when an incoming session receives the Hello that proves the remote holds its key.</summary>
            public event Action<ISession>? HelloReceived;

            public void CreateIncoming(params Session[] sessions) => CreateIncoming(receiveHello: true, sessions);

            /// <summary>Handshakes an incoming session for each template, with the template's claimed remote key.</summary>
            /// <param name="receiveHello">When false, the remote never proves that it holds the claimed key.</param>
            public void CreateIncoming(bool receiveHello, params Session[] sessions)
            {
                List<Session> incomingSessions = [];
                foreach (Session session in sessions)
                {
                    Session sessionIn = new(30313, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance);
                    sessionIn.RemoteHost = session.RemoteHost;
                    sessionIn.RemotePort = session.RemotePort;
                    Track(sessionIn);
                    SessionCreated?.Invoke(this, new SessionEventArgs(sessionIn));
                    sessionIn.Handshake(session.RemoteNodeId);
                    if (receiveHello) HelloReceived?.Invoke(sessionIn);
                    incomingSessions.Add(sessionIn);
                }

                lock (_sessions)
                {
                    _sessions.AddRange(incomingSessions);
                }
            }

            private bool _isFailing;

            public void MakeItFail() => _isFailing = true;

            /// <summary>Addresses accepted for contact, that is, the ones that spent a filter entry.</summary>
            public ConcurrentBag<IPAddress> ContactedIps { get; } = [];

            /// <summary>Replaces the accept-everything default with the production recent-IP filter.</summary>
            public void UseRecentIpFilter() => _nodeFilter = NodeFilter.CreateExact(size: 256, timeout: TimeSpan.FromMinutes(5));

            [ThreadStatic] private static int _shouldContactCallsOnThread;

            /// <summary><see cref="ShouldContact"/> calls made on the current thread, by any mock instance.</summary>
            public static int ShouldContactCallsOnThread => _shouldContactCallsOnThread;

            public bool ShouldContact(IPAddress ip, bool exactOnly = false)
            {
                Interlocked.Increment(ref _shouldContactCallsCount);
                _shouldContactCallsOnThread++;
                if (!_nodeFilter.TryAccept(ip, exactOnly)) return false;

                ContactedIps.Add(ip);
                return true;
            }

            private void Track(Session session) => session.Disconnected += OnSessionDisconnected;

            private async Task<bool> ThrowPlainOperationCanceled(CancellationToken cancellationToken)
            {
                TaskCompletionSource cancellationRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenRegistration registration = cancellationToken.Register(
                    static state => ((TaskCompletionSource)state!).TrySetResult(),
                    cancellationRequested);
                await cancellationRequested.Task;
                Interlocked.Increment(ref _plainOperationCanceledCount);
                throw new OperationCanceledException(cancellationToken);
            }

            private void OnSessionDisconnected(object? sender, DisconnectEventArgs args)
            {
                ISession session = (ISession)sender!;
                session.Disconnected -= OnSessionDisconnected;
                SessionDisconnected?.Invoke(this, session, args);
            }
        }

        private class InMemoryStorage : INetworkStorage
        {
            private readonly ConcurrentDictionary<PublicKey, NetworkNode> _nodes =
                new();

            public NetworkNode[] GetPersistedNodes() => _nodes.Select(static kvp => kvp.Value).ToArray();

            public void UpdateNode(NetworkNode node)
            {
                _nodes[node.NodeId] = node;
                _pendingChanges = true;
            }

            public void UpdateNodes(IEnumerable<NetworkNode> nodes)
            {
                foreach (NetworkNode node in nodes)
                {
                    UpdateNode(node);
                }
            }

            public void RemoveNode(PublicKey nodeId) => _pendingChanges = true;

            public void StartBatch()
            {
            }

            public void Commit()
            {
            }

            private bool _pendingChanges;

            public int PersistedNodesCount => _nodes.Count;

            public bool AnyPendingChange() => _pendingChanges;
        }
    }
}
