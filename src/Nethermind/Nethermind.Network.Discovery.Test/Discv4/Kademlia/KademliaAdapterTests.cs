// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Threading;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery.Discv4;
using Nethermind.Network.Discovery.Discv4.Kademlia;
using Nethermind.Network.Discovery.Discv4.Kademlia.Handlers;
using Nethermind.Network.Discovery.Discv4.Messages;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Test;
using Nethermind.Network.Test.Builders;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Discv4.Kademlia
{
    [Parallelizable(ParallelScope.Self)]
    [TestFixture]
    public class KademliaAdapterTests
    {
        private readonly List<PeerAddressPolicy> _addressPolicies = [];

        private PeerAddressPolicy OwnPolicy(PeerAddressPolicy policy)
        {
            _addressPolicies.Add(policy);
            return policy;
        }

        private void DisposePolicies()
        {
            foreach (PeerAddressPolicy policy in _addressPolicies) policy.Dispose();
            _addressPolicies.Clear();
        }

        public enum NoResponseRequest
        {
            Ping,
            FindNeighbours,
            SendEnrRequest
        }

        /// <summary>
        /// Request timeout for tests whose mocks answer inline, where timeouts act only as a failsafe.
        /// </summary>
        /// <remarks>
        /// Must stay well above CI scheduling jitter: a timed-out request can be cancelled before it is even sent,
        /// and a timed-out ENR refresh is skipped silently, flaking the refresh assertions on slow runners.
        /// </remarks>
        private const int FailsafeRequestTimeoutMs = 10_000;

        /// <summary>
        /// Request timeout for tests that assert timeout behavior and need requests to expire quickly.
        /// </summary>
        private const int ExpiringRequestTimeoutMs = 100;

        private IKademliaAdapter _adapter = null!;

        private IKademlia<PublicKey, Node> _kademliaMessageReceiver = null!;
        private IRoutingTable<Node, ValueHash256> _routingTable = null!;
        private INodeHealthTracker<Node> _nodeHealthTracker = null!;
        private INetworkConfig _networkConfig = null!;
        private KademliaConfig<Node> _kademliaConfig = null!;
        private NodeRecord _selfNodeRecord = null!;
        private ILogManager _logManager = null!;
        private ITimestamper _timestamper = null!;
        private IMsgSender _msgSender = null!;
        private INodeStatsManager _nodeStatsManager = null!;
        private INodeRecordProvider _nodeRecordProvider = null!;
        private IIPResolver _ipResolver = null!;
        private Node _testNode = null!;
        private PublicKey _testPublicKey = null!;

        private IMessageSerializationService _receiverSerializationManager;
        private Node _receiver;

        private static async Task<bool> SentAfter(Task delivery)
        {
            await delivery;
            return true;
        }

        private void ConfigureBondCallback(
            IPEndPoint? pongFarAddress = null,
            ulong? pongEnrSequence = null,
            Action<PingMsg>? onWirePing = null,
            IPAddress? pongRecipient = null) =>
            _msgSender
                .SendMsg(Arg.Any<PingMsg>())
                .Returns(ci => SentAfter(_adapter.OnIncomingMsg(CreatePong((PingMsg)ci[0]!, pongFarAddress, pongEnrSequence, onWirePing, pongRecipient))));

        private PongMsg CreatePong(
            PingMsg sent,
            IPEndPoint? pongFarAddress = null,
            ulong? pongEnrSequence = null,
            Action<PingMsg>? onWirePing = null,
            IPAddress? pongRecipient = null)
        {
            byte[] buffer = _receiverSerializationManager.SerializeToArray(sent);
            PingMsg msg = _receiverSerializationManager.Deserialize<PingMsg>(buffer);
            onWirePing?.Invoke(msg);
            PongMsg pong = new(
                msg.FarPublicKey!,
                _timestamper.UnixTime.SecondsLong + 1,
                sent.Mdc!.Value,
                pongEnrSequence)
            {
                RecipientAddress = pongRecipient ?? OwnAddress(sent)
            };
            pong.FarAddress = pongFarAddress ?? sent.FarAddress;
            return pong;
        }

        /// <summary>The address a remote node reports as the pong's recipient: the one this node pinged it from.</summary>
        private IPAddress OwnAddress(PingMsg ping)
        {
            IPAddress source = ping.SourceAddress.Address;
            return source.Equals(IPAddress.Any) || source.Equals(IPAddress.IPv6Any)
                ? _ipResolver.Resolve(CancellationToken.None).AsTask().GetAwaiter().GetResult().LocalIp
                : source;
        }

        private async Task BondReceiver(CancellationToken token)
        {
            ConfigureBondCallback();
            await _adapter.Ping(_receiver, token);
            _msgSender.ClearReceivedCalls();
            _nodeHealthTracker.ClearReceivedCalls();
        }

        [SetUp]
        public void Setup()
        {
            // test node & dependencies
            _testPublicKey = TestItem.PublicKeyA;
            _testNode = new(_testPublicKey, "192.168.1.1", 30303);

            _kademliaMessageReceiver = Substitute.For<IKademlia<PublicKey, Node>>();
            _routingTable = Substitute.For<IRoutingTable<Node, ValueHash256>>();
            _nodeHealthTracker = Substitute.For<INodeHealthTracker<Node>>();
            _networkConfig = Substitute.For<INetworkConfig>();
            _networkConfig.MaxActivePeers.Returns(25);
            _kademliaConfig = new KademliaConfig<Node> { CurrentNodeId = _testNode };

            _selfNodeRecord = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyA,
                IPAddress.Parse("192.168.1.1"),
                tcpPort: _networkConfig.P2PPort,
                udpPort: _networkConfig.DiscoveryPort);

            _logManager = LimboLogs.Instance;
            _timestamper = Substitute.For<ITimestamper>();
            DateTime now = new(2021, 5, 3, 0, 0, 0, DateTimeKind.Utc);
            _timestamper.UtcNow.Returns(now);
            _timestamper.UnixTime.Returns(new UnixTime(now));
            _msgSender = Substitute.For<IMsgSender>();
            _msgSender.SendMsg(Arg.Any<DiscoveryMsg>()).Returns(true);

            _receiver = new(TestItem.PublicKeyB, "192.168.1.2", 30303);
            SerializationBuilder builder = new();
            builder.WithDiscovery(TestItem.PrivateKeyB);
            _receiverSerializationManager = builder.TestObject;

            _nodeRecordProvider = Substitute.For<INodeRecordProvider>();
            _nodeRecordProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<NodeRecord>(_selfNodeRecord));
            _ipResolver = Substitute.For<IIPResolver>();
            _ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(new ValueTask<IIPResolver.NethermindIp>(
                new IIPResolver.NethermindIp(IPAddress.Any, IPAddress.Loopback)));
            _nodeStatsManager = Substitute.For<INodeStatsManager>();
            _nodeStatsManager.GetStatsOrNull(Arg.Any<Node>()).Returns(Substitute.For<INodeStats>());

            _adapter = CreateAdapter(FailsafeRequestTimeoutMs);
        }

        private KademliaAdapter CreateAdapter(int requestTimeoutMs, NetworkListenerState? listenerState = null, int bondWaitTime = 1, IEcdsa? ecdsa = null, int outgoingRate = 500, int maxSessions = 8000, TimeProvider? requestClock = null, DiscoveryConfig? discoveryConfig = null)
        {
            if (listenerState is null)
            {
                listenerState = new NetworkListenerState(new NetworkConfig(), _ipResolver, LimboLogs.Instance);
                listenerState.SetRlpxAddress(IPAddress.Any);
                listenerState.SetDiscoveryAddress(IPAddress.Any);
            }

            return new KademliaAdapter(
                new Lazy<IKademlia<PublicKey, Node>>(() => _kademliaMessageReceiver),
                _routingTable,
                new Lazy<INodeHealthTracker<Node>>(() => _nodeHealthTracker),
                discoveryConfig ?? new DiscoveryConfig
                {
                    EnrTimeout = requestTimeoutMs,
                    PingTimeout = requestTimeoutMs,
                    SendNodeTimeout = requestTimeoutMs,
                    BondWaitTime = bondWaitTime,
                    MaxOutgoingMessagePerSecond = outgoingRate,
                    MaxNodeLifecycleManagersCount = maxSessions,
                },
                _kademliaConfig,
                _nodeRecordProvider,
                _ipResolver,
                _nodeStatsManager,
                _timestamper,
                Substitute.For<IProcessExitSource>(),
                ecdsa ?? new Ecdsa(),
                _logManager,
                listenerState, OwnPolicy(new PeerAddressPolicy(_ipResolver, new LocalAddressSource(_logManager, () => []))), requestClock)
            {
                MsgSender = _msgSender,
                RequestTimeProvider = requestClock ?? TimeProvider.System,
            };
        }

        private async Task UseExpiringRequestTimeouts()
        {
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs);
        }

        [Test]
        public void Session_capacity_requires_space_for_bonded_and_probationary_entries([Values(-1, 0, 1)] int capacity)
            => Assert.Throws<ArgumentOutOfRangeException>(() => CreateAdapter(1000, maxSessions: capacity));

        [Test]
        public void Unbonded_session_churn_should_preserve_bonded_sessions_without_stats()
        {
            KademliaAdapter adapter = CreateAdapter(FailsafeRequestTimeoutMs, maxSessions: 2);
            NodeSession bonded = adapter.GetSession(_receiver);
            bonded.OnPongReceived(_receiver.DiscoveryAddress);
            Assert.That(adapter.GetSession(_receiver), Is.SameAs(bonded));
            _nodeStatsManager.ClearReceivedCalls();

            foreach (PublicKey key in TestItem.PublicKeys.Skip(2).Take(20))
                adapter.GetSession(new Node(key, "192.168.1.3", 30303));

            _nodeStatsManager.DidNotReceive().GetStatsOrNull(Arg.Any<Node>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(adapter.RetainedSessionCount, Is.LessThanOrEqualTo(2));
                Assert.That(adapter.GetSession(_receiver), Is.SameAs(bonded));
            }
        }

        [Test]
        public async Task GetSession_should_return_single_session_for_concurrent_calls()
        {
            Node[] nodes = Enumerable.Repeat(_receiver, 128).ToArray();

            NodeSession[] sessions = await Task.WhenAll(nodes.Select(node => Task.Run(() => _adapter.GetSession(node))));

            Assert.That(sessions.All(session => ReferenceEquals(session, sessions[0])), Is.True);
            _nodeStatsManager.DidNotReceive().GetStatsOrNull(Arg.Any<Node>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Pong_preserves_already_known_enr_state_on_routing_replacement(CancellationToken token)
        {
            NodeRecord knownRecord = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyB,
                _receiver.Address.Address,
                tcpPort: _receiver.Port,
                udpPort: _receiver.DiscoveryPort,
                enrSequence: 2);
            Node knownNode = new(TestItem.PublicKeyB, _receiver.Address);
            knownNode.SetVerifiedEnr(knownRecord);
            _routingTable.TryGet(Arg.Is<ValueHash256>(hash => hash == knownNode.Id.Hash), out _).Returns(callInfo =>
            {
                callInfo[1] = knownNode;
                return true;
            });
            ConfigureBondCallback(pongEnrSequence: knownRecord.EnrSequence);

            bool result = await _adapter.Ping(knownNode, token);

            Assert.That(result, Is.True);
            _nodeHealthTracker.Received(1).OnIncomingMessageFrom(Arg.Is<Node>(added =>
                ReferenceEquals(added.Enr, knownRecord) &&
                added.IsVerifiedEnr(knownRecord) &&
                added.HighestObservedEnrSequence == knownRecord.EnrSequence));
            _routingTable.Received().TryGet(Arg.Is<ValueHash256>(hash => hash == knownNode.Id.Hash), out _);
            _kademliaMessageReceiver.DidNotReceive().GetAllAtDistance(Arg.Any<int>());
            await _msgSender.DidNotReceive().SendMsg(Arg.Any<EnrRequestMsg>());
        }

        [TearDown]
        public async Task TearDown()
        {
            await _adapter.DisposeAsync();
            DisposePolicies();
        }

        private T AddReceiverFarAddress<T>(T msg) where T : DiscoveryMsg
        {
            byte[] buffer = _receiverSerializationManager.SerializeToArray<T>(msg);
            IPEndPoint? farAddress = msg.FarAddress;
            msg = _receiverSerializationManager.Deserialize<T>(buffer);
            msg.FarAddress = farAddress;
            return msg;
        }

        private async Task<bool> HasResponse(NoResponseRequest request, CancellationToken token) =>
            request switch
            {
                NoResponseRequest.Ping => await _adapter.Ping(_receiver, token),
                NoResponseRequest.FindNeighbours => await _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, token) is not null,
                NoResponseRequest.SendEnrRequest => await _adapter.SendEnrRequest(_receiver, token) is not null,
                _ => throw new ArgumentOutOfRangeException(nameof(request), request, null)
            };

        private async Task<Node> ReadPeerCandidate(CancellationToken token)
        {
            await using IAsyncEnumerator<Node> enumerator = _adapter
                .ReadPeerCandidates(token)
                .GetAsyncEnumerator(token);
            Assert.That(await enumerator.MoveNextAsync(), Is.True);
            return enumerator.Current;
        }

        private async Task AssertNoPeerCandidate(CancellationToken token)
        {
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(100));
            await using IAsyncEnumerator<Node> enumerator = _adapter
                .ReadPeerCandidates(timeoutCts.Token)
                .GetAsyncEnumerator(timeoutCts.Token);

            try
            {
                Assert.That(await enumerator.MoveNextAsync(), Is.False);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !token.IsCancellationRequested)
            {
            }
        }

        private DiscoveryMsg CreateUnsolicitedResponse(MsgType msgType) =>
            msgType switch
            {
                MsgType.Pong => AddReceiverFarAddress(new PongMsg(_receiver.Address, _timestamper.UnixTime.SecondsLong + 1, TestItem.KeccakA.ValueHash256)),
                MsgType.Neighbors => AddReceiverFarAddress(new NeighborsMsg(_receiver.Address, _timestamper.UnixTime.SecondsLong + 1, Array.Empty<Node>())),
                MsgType.EnrResponse => AddReceiverFarAddress(new EnrResponseMsg(_receiver.Address, _selfNodeRecord, TestItem.KeccakA)),
                _ => throw new ArgumentOutOfRangeException(nameof(msgType), msgType, null)
            };

        private NodeRecord ConfigureRemoteEnrRefresh(
            ulong? advertisedSequence,
            ulong responseSequence,
            int? tcpPort = null,
            IPAddress? ipAddress = null,
            Action<NodeRecord>? configureExtras = null,
            IPEndPoint? responseEndpoint = null,
            bool answerNewEndpoints = true)
        {
            NodeRecord remoteRecord = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyB,
                ipAddress ?? IPAddress.Parse("192.168.1.2"),
                tcpPort: tcpPort,
                udpPort: 30303,
                enrSequence: responseSequence,
                configureExtras: configureExtras);

            _msgSender
                .SendMsg(Arg.Any<PingMsg>())
                .Returns(ci =>
                {
                    PingMsg sent = (PingMsg)ci[0]!;
                    byte[] buffer = _receiverSerializationManager.SerializeToArray(sent);
                    PingMsg msg = _receiverSerializationManager.Deserialize<PingMsg>(buffer);
                    PongMsg pong = new(
                        msg.FarPublicKey!,
                        _timestamper.UnixTime.SecondsLong + 1,
                        sent.Mdc!.Value,
                        advertisedSequence)
                    {
                        RecipientAddress = OwnAddress(sent)
                    };
                    pong.FarAddress = sent.FarAddress;
                    if (!answerNewEndpoints && !Equals(sent.FarAddress, _receiver.DiscoveryAddress)) return Task.FromResult(true);
                    return SentAfter(_adapter.OnIncomingMsg(pong));
                });

            _msgSender
                .SendMsg(Arg.Any<EnrRequestMsg>())
                .Returns(ci =>
                {
                    EnrRequestMsg sent = (EnrRequestMsg)ci[0]!;
                    ValueHash256 requestHash = TestItem.KeccakA.ValueHash256;
                    sent.Hash = requestHash;
                    EnrResponseMsg response = AddReceiverFarAddress(new EnrResponseMsg(responseEndpoint ?? sent.FarAddress!, remoteRecord, new Hash256(requestHash)));
                    return SentAfter(_adapter.OnIncomingMsg(response));
                });

            return remoteRecord;
        }

        private static NodeRecord CreateForgedRemoteEnr()
        {
            NodeRecord forgedRecord = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyB,
                IPAddress.Parse("192.168.1.2"),
                tcpPort: 30304,
                udpPort: 30303,
                enrSequence: 1);
            Signature validSignature = forgedRecord.Signature!;
            forgedRecord.SetEntry(new TcpEntry(30305));
            forgedRecord.Signature = validSignature;
            return forgedRecord;
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Repeated_publication_does_not_reverify_an_already_published_candidate(CancellationToken token)
        {
            IEcdsa ecdsa = Substitute.For<IEcdsa>();
            Ecdsa real = new();
            ecdsa.RecoverCompressedPublicKey(Arg.Any<Signature>(), Arg.Any<ValueHash256>())
                .Returns(ci => real.RecoverCompressedPublicKey(ci.Arg<Signature>(), ci.Arg<ValueHash256>()));
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs, ecdsa: ecdsa);
            _receiver.Enr = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyB,
                _receiver.Address.Address, tcpPort: 30303, udpPort: 30303);
            ConfigureBondCallback();

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
            Assert.That(await _adapter.Ping(_receiver, token), Is.True);
#pragma warning restore NUnit2045
            Assert.That((await ReadPeerCandidate(token)).Id, Is.EqualTo(_receiver.Id));
            ecdsa.Received().RecoverCompressedPublicKey(Arg.Any<Signature>(), Arg.Any<ValueHash256>());
            ecdsa.ClearReceivedCalls();

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);
            await AssertNoPeerCandidate(token);
            ecdsa.DidNotReceive().RecoverCompressedPublicKey(Arg.Any<Signature>(), Arg.Any<ValueHash256>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_send_ping_and_receive_pong(CancellationToken token)
        {
            ConfigureBondCallback();

            bool result = await _adapter.Ping(_receiver, token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.True);
                Assert.That(_receiver.ValidatedProtocol, Is.False);
                Assert.That(DiscoveryLiveness.IsRecent(_receiver), Is.True);
            }
            _nodeHealthTracker.Received(1).OnIncomingMessageFrom(Arg.Is<Node>(n => n.Id.Equals(_receiver.Id) && n.ValidatedProtocol == false));
            await _msgSender.Received(1).SendMsg(Arg.Is<PingMsg>(m =>
                m.FarAddress!.Equals(_receiver.Address)));
        }

        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10000)]
        public async Task Ping_should_not_bond_with_a_pong_addressed_to_another_host(bool relayed, CancellationToken token)
        {
            // A host that relays the ping to the node gets the pong addressed to itself.
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs);
            ConfigureBondCallback(pongRecipient: relayed ? IPAddress.Parse("203.0.113.66") : null);

            bool result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.EqualTo(!relayed));
            _nodeHealthTracker.Received(relayed ? 0 : 1).OnIncomingMessageFrom(Arg.Is<Node>(n => n.Id.Equals(_receiver.Id)));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_take_the_address_a_configured_bootnode_reports_when_the_external_address_is_unknown(CancellationToken token)
        {
            IPAddress reported = IPAddress.Parse("198.51.100.7");
            _ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(new ValueTask<IIPResolver.NethermindIp>(
                new IIPResolver.NethermindIp(IPAddress.Any, IPAddress.None)));
            Node bootnode = new(TestItem.PublicKeyB, "192.168.1.2", 30303) { IsBootnode = true };
            _kademliaConfig.BootNodes = [bootnode];
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs);
            ConfigureBondCallback(pongRecipient: reported);
            Node impostor = new(TestItem.PublicKeyB, "192.168.1.3", 30303) { IsBootnode = true };

            using (Assert.EnterMultipleScope())
            {
                Assert.That(await _adapter.Ping(impostor, token), Is.False, "the bootnode id at another endpoint");
                Assert.That(await _adapter.Ping(bootnode, token), Is.True, "the configured bootnode");
            }

            _kademliaConfig.BootNodes = [];
            Assert.That(await _adapter.Ping(new Node(TestItem.PublicKeyB, "192.168.1.4", 30303), token), Is.True, "a later pong addressed to the learned address");
        }

        [TestCase("192.168.1.2", "0.0.0.0", 30303, "192.0.2.10", "2001:db8::10", "0.0.0.0", "192.0.2.10")]
        [TestCase("192.168.1.2", "::1", 0, "192.0.2.10", "2001:db8::10", "0.0.0.0", "192.0.2.10")]
        [TestCase("192.168.1.2", "0.0.0.0", 30303, null, "2001:db8::10", "0.0.0.0", "0.0.0.0")]
        [TestCase("192.168.1.2", "0.0.0.0", 30303, null, "2001:db8::10", "192.0.2.20", "192.0.2.20")]
        [TestCase("2001:db8::20", "::", 30303, "192.0.2.10", null, "::", "::")]
        [TestCase("2001:db8::20", "0.0.0.0", 0, "192.0.2.10", "2001:db8::10", "0.0.0.0", null)]
        [CancelAfter(10000)]
        public async Task Ping_UsesOnlyBoundAndAdvertisedSourceFamily(
            string receiverAddress,
            string rlpxAddress,
            int expectedTcpPort,
            string? externalIpv4Text,
            string? externalIpv6Text,
            string discoveryAddress,
            string? expectedSourceText,
            CancellationToken token)
        {
            await _adapter.DisposeAsync();
            IPAddress? externalIpv4 = externalIpv4Text is null ? null : IPAddress.Parse(externalIpv4Text);
            IPAddress? externalIpv6 = externalIpv6Text is null ? null : IPAddress.Parse(externalIpv6Text);
            IPAddress primaryExternalIp = IPAddress.Parse(externalIpv4Text is null ? "2001:db8::30" : "192.0.2.30");
            _ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(new ValueTask<IIPResolver.NethermindIp>(
                new IIPResolver.NethermindIp(IPAddress.IPv6Any, primaryExternalIp, externalIpv4, externalIpv6)));
            _kademliaConfig.CurrentNodeId = new Node(TestItem.PublicKeyA, primaryExternalIp.ToString(), 30303, 30304);
            _receiver = new Node(TestItem.PublicKeyB, receiverAddress, 30303);
            NetworkListenerState listenerState = new(new NetworkConfig(), _ipResolver, LimboLogs.Instance);
            listenerState.SetDiscoveryAddress(IPAddress.Parse(discoveryAddress));
            listenerState.SetRlpxAddress(IPAddress.Parse(rlpxAddress));
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs, listenerState);
            PingMsg? wirePing = null;
            ConfigureBondCallback(onWirePing: ping => wirePing = ping);

            if (expectedSourceText is null)
            {
                // Without a source address of the receiver's family, no ping is sent.
                await Assert.ThrowsAsync<KademliaRequestNotSentException>(async () => await _adapter.Ping(_receiver, token));
                Assert.That(wirePing, Is.Null);
                return;
            }
            bool result = await _adapter.Ping(_receiver, token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.True);
                Assert.That(wirePing?.SourceAddress, Is.EqualTo(expectedSourceText is null ? null : new IPEndPoint(IPAddress.Parse(expectedSourceText), 30304)));
                Assert.That(wirePing?.SourceTcpPort, Is.EqualTo(expectedSourceText is null ? null : expectedTcpPort));
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_uses_the_current_resolved_source_after_address_rotation(CancellationToken token)
        {
            await _adapter.DisposeAsync();
            NetworkListenerState listenerState = new(new NetworkConfig(), _ipResolver, LimboLogs.Instance);
            listenerState.SetDiscoveryAddress(IPAddress.IPv6Any);
            listenerState.SetRlpxAddress(IPAddress.IPv6Any);
            IPAddress firstAddress = IPAddress.Parse("2001:db8::10");
            IPAddress secondAddress = IPAddress.Parse("2001:db8::20");
            IIPResolver.NethermindIp currentAddresses = new(IPAddress.IPv6Any, firstAddress);
            _ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(_ => new ValueTask<IIPResolver.NethermindIp>(currentAddresses));
            _receiver = new Node(TestItem.PublicKeyB, "2001:db8::2", 30303);
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs, listenerState);
            List<IPEndPoint> sourceAddresses = [];
            ConfigureBondCallback(onWirePing: ping => sourceAddresses.Add(ping.SourceAddress!));

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);
            currentAddresses = new(IPAddress.IPv6Any, secondAddress);
            _ipResolver.Resolved += Raise.Event<EventHandler<IIPResolver.NethermindIp>>(_ipResolver, currentAddresses);
            bool pinged = await _adapter.Ping(_receiver, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pinged, Is.True);
                Assert.That(sourceAddresses, Is.EqualTo(new[]
                {
                    new IPEndPoint(firstAddress, _kademliaConfig.CurrentNodeId.DiscoveryPort),
                    new IPEndPoint(secondAddress, _kademliaConfig.CurrentNodeId.DiscoveryPort)
                }));
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_not_publish_tcp_endpoint_learned_from_neighbours(CancellationToken token)
        {
            ConfigureBondCallback();

            bool result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.True);
            await AssertNoPeerCandidate(token);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_publish_tcp_endpoint_from_verified_enr(CancellationToken token)
        {
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(2, 2, tcpPort: 30304);

            bool result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.True);
            Node peerNode = await ReadPeerCandidate(token);
            NodeRecord peerEnr = peerNode.Enr
                ?? throw new InvalidOperationException("Verified peer candidate is missing its ENR.");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peerNode.Id, Is.EqualTo(_receiver.Id));
                Assert.That(peerNode.Port, Is.EqualTo(30304));
                Assert.That(peerNode.DiscoveryPort, Is.EqualTo(30303));
                Assert.That(peerEnr.GetHex(), Is.EqualTo(remoteRecord.GetHex()));
                Assert.That(peerNode, Is.Not.SameAs(_receiver));
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_publish_ipv6_endpoint_bonded_from_dual_stack_enr(CancellationToken token)
        {
            IPAddress ipv4 = IPAddress.Parse("192.168.1.2");
            IPAddress ipv6 = IPAddress.Parse("2001:4860::2");
            await _adapter.DisposeAsync();
            _ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(new ValueTask<IIPResolver.NethermindIp>(
                new IIPResolver.NethermindIp(ipv6, IPAddress.IPv6Loopback)));
            NetworkListenerState listenerState = new(new NetworkConfig(), _ipResolver, LimboLogs.Instance);
            listenerState.SetRlpxAddress(IPAddress.IPv6Any);
            listenerState.SetDiscoveryAddress(IPAddress.IPv6Any);
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs, listenerState);
            _receiver = new Node(TestItem.PublicKeyB, ipv6.ToString(), 30303);
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(
                2,
                2,
                tcpPort: 30304,
                ipAddress: ipv4,
                configureExtras: record =>
                {
                    record.SetEntry(new Ip6Entry(ipv6));
                    record.SetEntry(new Tcp6Entry(30305));
                    record.SetEntry(new Udp6Entry(30303));
                });

            bool result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.True);
            Node peerNode = await ReadPeerCandidate(token);
            NodeRecord peerEnr = peerNode.Enr ?? throw new AssertionException("Expected the peer candidate to contain the refreshed ENR.");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peerNode.Id, Is.EqualTo(_receiver.Id));
                Assert.That(peerNode.Host, Is.EqualTo(ipv6.ToString()));
                Assert.That(peerNode.Port, Is.EqualTo(30305));
                Assert.That(peerNode.DiscoveryPort, Is.EqualTo(30303));
                Assert.That(peerEnr.GetHex(), Is.EqualTo(remoteRecord.GetHex()));
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_not_publish_tcp_endpoint_from_forged_enr(CancellationToken token)
        {
            _receiver.Enr = CreateForgedRemoteEnr();
            ConfigureBondCallback();

            bool result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.True);
            await AssertNoPeerCandidate(token);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_refresh_valid_enr_after_forged_cached_record_with_same_sequence(CancellationToken token)
        {
            NodeRecord forgedRecord = CreateForgedRemoteEnr();
            _receiver.Enr = forgedRecord;
            NodeRecord validRecord = ConfigureRemoteEnrRefresh(
                forgedRecord.EnrSequence,
                forgedRecord.EnrSequence,
                tcpPort: 30304);

            bool result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.True);
            await _msgSender.Received(1).SendMsg(Arg.Any<EnrRequestMsg>());
            Node peerNode = await ReadPeerCandidate(token);
            NodeRecord peerEnr = peerNode.Enr ?? throw new AssertionException("Expected the peer candidate to contain the refreshed ENR.");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peerNode.Port, Is.EqualTo(30304));
                Assert.That(peerEnr.GetHex(), Is.EqualTo(validRecord.GetHex()));
                Assert.That(peerNode.HighestObservedEnrSequence, Is.EqualTo(validRecord.EnrSequence));
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_publish_only_refreshed_enr_candidate(CancellationToken token)
        {
            _receiver.Enr = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyB,
                IPAddress.Parse("192.168.1.2"),
                tcpPort: 30303,
                udpPort: 30303,
                enrSequence: 1);
            NodeRecord refreshedRecord = ConfigureRemoteEnrRefresh(2, 2, tcpPort: 30304);

            bool result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.True);
            Node peerNode = await ReadPeerCandidate(token);
            NodeRecord peerEnr = peerNode.Enr
                ?? throw new InvalidOperationException("Verified peer candidate is missing its refreshed ENR.");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peerNode.Port, Is.EqualTo(30304));
                Assert.That(peerEnr.EnrSequence, Is.EqualTo(2));
                Assert.That(peerEnr.GetHex(), Is.EqualTo(refreshedRecord.GetHex()));
            }

            await AssertNoPeerCandidate(token);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_not_publish_retained_enr_after_observing_newer_unreachable_record(CancellationToken token)
        {
            NodeRecord reachableRecord = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyB,
                IPAddress.Parse("192.168.1.2"),
                tcpPort: 30303,
                udpPort: 30303,
                enrSequence: 1);
            _receiver.Enr = reachableRecord;
            _ = ConfigureRemoteEnrRefresh(
                2,
                2,
                tcpPort: 30304,
                ipAddress: IPAddress.Parse("2001:4860::2"));

            bool result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_receiver.Enr, Is.SameAs(reachableRecord));
                Assert.That(_receiver.HighestObservedEnrSequence, Is.EqualTo(2));
            }

            await AssertNoPeerCandidate(token);

            ConfigureBondCallback();
            result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.True);
            await AssertNoPeerCandidate(token);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_not_publish_stale_enr_when_refresh_fails(CancellationToken token)
        {
            await UseExpiringRequestTimeouts();
            _receiver.Enr = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyB,
                IPAddress.Parse("192.168.1.2"),
                tcpPort: 30303,
                udpPort: 30303,
                enrSequence: 1);
            ConfigureBondCallback(pongEnrSequence: 2);

            bool result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.True);
            await AssertNoPeerCandidate(token);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_not_publish_verified_enr_without_tcp_endpoint(CancellationToken token)
        {
            _ = ConfigureRemoteEnrRefresh(2, 2);

            bool result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.True);
            await AssertNoPeerCandidate(token);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_release_peer_candidate_reservation_when_channel_is_full(CancellationToken token)
        {
            const int channelCapacity = 64;
            Node[] nodes = Enumerable.Range(0, channelCapacity + 1)
                .Select(index =>
                {
                    IPAddress address = IPAddress.Parse($"10.0.0.{index + 1}");
                    NodeRecord record = TestEnrBuilder.BuildSigned(
                        TestItem.PrivateKeys[index],
                        address,
                        tcpPort: 30303,
                        udpPort: 30303);
                    return new Node(TestItem.PublicKeys[index], new IPEndPoint(address, 30303))
                    {
                        Enr = record
                    };
                })
                .ToArray();
            Dictionary<IPEndPoint, PublicKey> nodeIds = nodes.ToDictionary(node => node.DiscoveryAddress, node => node.Id);
            _msgSender.SendMsg(Arg.Any<PingMsg>()).Returns(callInfo =>
            {
                PingMsg sent = (PingMsg)callInfo[0]!;
                sent.Mdc = TestItem.KeccakA.ValueHash256;
                PongMsg pong = new(
                    nodeIds[sent.FarAddress!],
                    _timestamper.UnixTime.SecondsLong + 1,
                    sent.Mdc!.Value)
                {
                    FarAddress = sent.FarAddress,
                    RecipientAddress = OwnAddress(sent)
                };
                return SentAfter(_adapter.OnIncomingMsg(pong));
            });

            foreach (Node node in nodes)
            {
                Assert.That(await _adapter.Ping(node, token), Is.True);
            }

            await using (IAsyncEnumerator<Node> enumerator = _adapter.ReadPeerCandidates(token).GetAsyncEnumerator(token))
            {
                for (int i = 0; i < channelCapacity; i++)
                {
                    Assert.That(await enumerator.MoveNextAsync(), Is.True);
                }
            }

            await AssertNoPeerCandidate(token);

            Node droppedNode = nodes[^1];
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
            Assert.That(await _adapter.Ping(droppedNode, token), Is.True);
#pragma warning restore NUnit2045
            Assert.That((await ReadPeerCandidate(token)).Id, Is.EqualTo(droppedNode.Id));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_not_bond_either_endpoint_when_pong_source_differs(
            [Values("192.168.1.4:30303", "192.168.1.2:30304")] string pongSource,
            [Values] bool findNodeFromPongSource,
            CancellationToken token)
        {
            await UseExpiringRequestTimeouts();
            IPEndPoint pongFarAddress = IPEndPoint.Parse(pongSource);
            ConfigureBondCallback(pongFarAddress, pongEnrSequence: 42);

            bool result = await _adapter.Ping(_receiver, token);
            Assert.That(result, Is.False);
            await _msgSender.DidNotReceive().SendMsg(Arg.Any<EnrRequestMsg>());
            _msgSender.ClearReceivedCalls();

            FindNodeMsg findNodeMsg = new(findNodeFromPongSource ? pongFarAddress : _receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _testPublicKey.Bytes);
            findNodeMsg = AddReceiverFarAddress(findNodeMsg);

            Node[] expectedNodes = [new(TestItem.PublicKeyD, "192.168.1.3", 30303)];
            _kademliaMessageReceiver.GetKNeighbour(
                Arg.Any<PublicKey>(),
                Arg.Any<Node>())
                .Returns(expectedNodes);

            await _adapter.OnIncomingMsg(findNodeMsg);

            await _msgSender.DidNotReceive().SendMsg(Arg.Any<NeighborsMsg>());
            findNodeMsg.FarAddress = pongFarAddress;
            await _adapter.OnIncomingMsg(findNodeMsg);
            await _msgSender.DidNotReceive().SendMsg(Arg.Any<NeighborsMsg>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_adapter.GetSession(_receiver).HasEndpointBond(_receiver.DiscoveryAddress), Is.False);
                Assert.That(_adapter.GetSession(_receiver).HasEndpointBond(pongFarAddress), Is.False);
            }
            PingMsg spoofedPing = AddReceiverFarAddress(new PingMsg(pongFarAddress,
                _timestamper.UnixTime.SecondsLong + 20, pongFarAddress, 30303, 0));
            spoofedPing.FarAddress = pongFarAddress;
            _msgSender.SendMsg(Arg.Any<PingMsg>()).Returns(true);
            await _adapter.OnIncomingMsg(spoofedPing);
            await AssertNoPeerCandidate(token);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_match_normalized_source_ip([Values] bool mapped, [Values] bool changedPort, CancellationToken token)
        {
            IPAddress address = mapped ? _receiver.DiscoveryAddress.Address.MapToIPv6() : _receiver.DiscoveryAddress.Address;
            IPEndPoint pongSource = new(address, _receiver.DiscoveryPort + (changedPort ? 1 : 0));
            ConfigureBondCallback(pongSource);

            bool bonded = await _adapter.Ping(_receiver, token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(bonded, Is.EqualTo(!changedPort));
                Assert.That(_adapter.GetSession(_receiver).HasEndpointBond(pongSource), Is.EqualTo(!changedPort));
            }
        }

        [Test]
        public void Pong_handler_should_wait_for_pong_from_pinged_ip_after_one_from_elsewhere([Values] bool natChangedPort)
        {
            PingMsg ping = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _kademliaConfig.CurrentNodeId.Address)
            {
                Mdc = TestItem.KeccakA.ValueHash256
            };
            PongMsgHandler handler = new(ping, (KademliaAdapter)_adapter, _receiver, new IIPResolver.NethermindIp(IPAddress.Any, IPAddress.Loopback));

            PongMsg Pong(IPEndPoint from) => new(from, _timestamper.UnixTime.SecondsLong + 20, TestItem.KeccakA.ValueHash256) { RecipientAddress = IPAddress.Loopback };

            using (Assert.EnterMultipleScope())
            {
                Assert.That(handler.Handle(Pong(new IPEndPoint(IPAddress.Parse("192.168.1.4"), _receiver.Address.Port))), Is.False);
                Assert.That(handler.Handle(Pong(new IPEndPoint(_receiver.Address.Address, _receiver.Address.Port + (natChangedPort ? 1 : 0)))), Is.True);
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task FindNeighbours_should_return_nodes(CancellationToken token)
        {
            Node[] expected = Enumerable.Repeat(new Node(TestItem.PublicKeyD, "192.168.1.3", 30303), 16).ToArray();

            ConfigureBondCallback();

            _msgSender
                .When(x => x.SendMsg(Arg.Any<FindNodeMsg>()))
                .Do(ci =>
                {
                    ArraySegment<Node> neighbours1 = expected[..12];

                    NeighborsMsg neighbors = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 1, neighbours1);
                    neighbors = AddReceiverFarAddress(neighbors);
                    Task.Run(() => _adapter.OnIncomingMsg(neighbors));

                    ArraySegment<Node> neighbours2 = expected[12..];
                    NeighborsMsg neighbors2 = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 1, neighbours2);
                    neighbors2 = AddReceiverFarAddress(neighbors2);
                    Task.Run(() => _adapter.OnIncomingMsg(neighbors2));
                });

            Node[]? result = await _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, token);
            Assert.That(result, Is.EquivalentTo(expected));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Neighbour_filter_uses_the_injected_resolved_address_policy(
            [Values] bool publicExternal,
            [Values] bool privateInterface,
            [Values] bool publicRelay,
            CancellationToken token)
        {
            await _adapter.DisposeAsync();
            if (publicRelay) _receiver = new Node(TestItem.PublicKeyB, "8.8.4.4", 30303);
            _ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(new ValueTask<IIPResolver.NethermindIp>(
                new IIPResolver.NethermindIp(IPAddress.Any, publicExternal ? IPAddress.Parse("8.8.8.8") : IPAddress.None)));
            LocalAddressSource addresses = new(_logManager, () => [IPAddress.Loopback, IPAddress.Parse("169.254.1.2"),
                IPAddress.Parse("fe80::1"), IPAddress.Parse(privateInterface ? "172.18.0.1" : "9.9.9.9")]);
            PeerAddressPolicy policy = new(_ipResolver, addresses);
            NetworkListenerState listener = new(new NetworkConfig(), _ipResolver, _logManager);
            listener.SetDiscoveryAddress(IPAddress.Any);
            ContainerBuilder builder = new();
            builder.RegisterModule(new KademliaModule(_testNode, []));
            builder.RegisterInstance(_kademliaMessageReceiver);
            builder.RegisterInstance(_routingTable);
            builder.RegisterInstance(_nodeHealthTracker);
            builder.RegisterInstance(new DiscoveryConfig
            {
                PingTimeout = FailsafeRequestTimeoutMs,
                SendNodeTimeout = FailsafeRequestTimeoutMs,
                BondWaitTime = 0
            }).As<IDiscoveryConfig>();
            builder.RegisterInstance(_kademliaConfig);
            builder.RegisterInstance(_nodeRecordProvider);
            builder.RegisterInstance(_ipResolver);
            builder.RegisterInstance(_nodeStatsManager);
            builder.RegisterInstance(_timestamper);
            builder.RegisterInstance(Substitute.For<IProcessExitSource>());
            builder.RegisterInstance<IEcdsa>(new Ecdsa());
            builder.RegisterInstance(_logManager);
            builder.RegisterInstance(listener);
            builder.RegisterInstance(policy);
            await using IContainer container = builder.Build();
            KademliaAdapter adapter = (KademliaAdapter)container.Resolve<IKademliaAdapter>();
            adapter.MsgSender = _msgSender;
            _adapter = adapter;
            ConfigureBondCallback();
            Node privateNode = new(TestItem.PublicKeyD, "10.1.2.3", 30303);
            Node publicNode = new(TestItem.PublicKeyE, "9.9.9.9", 30303);
            _msgSender.SendMsg(Arg.Any<FindNodeMsg>()).Returns(_ => SentAfter(_adapter.OnIncomingMsg(
                AddReceiverFarAddress(new NeighborsMsg(_receiver.Address, _timestamper.UnixTime.SecondsLong + 1,
                    new[] { privateNode, publicNode })))));

            Node[]? result = await _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, token);

            Assert.That(result?.Select(node => node.Id), Is.EquivalentTo(!publicExternal && privateInterface && !publicRelay
                ? new[] { privateNode.Id, publicNode.Id } : new[] { publicNode.Id }));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Authenticated_requests_reuse_only_usable_endpoint_bonds(
            [Values("none", "expiry", "endpoint", "failures")] string invalidation,
            [Values] bool receivedPing, CancellationToken token)
        {
            NodeSession session = _adapter.GetSession(_receiver);
            session.OnPongReceived(_receiver.DiscoveryAddress);
            if (receivedPing) session.OnPingReceived(_receiver.DiscoveryAddress);
            ConfigureBondCallback();
            _msgSender.SendMsg(Arg.Any<EnrRequestMsg>()).Returns(ci =>
            {
                EnrRequestMsg sent = (EnrRequestMsg)ci[0]!;
                sent.Hash = TestItem.KeccakA.ValueHash256;
                return SentAfter(_adapter.OnIncomingMsg(AddReceiverFarAddress(
                    new EnrResponseMsg(_receiver.Address, _selfNodeRecord, TestItem.KeccakA))));
            });

            Assert.That(await _adapter.SendEnrRequest(_receiver, token), Is.Not.Null);
            Assert.That(await _adapter.SendEnrRequest(_receiver, token), Is.Not.Null);
            await _msgSender.Received(receivedPing ? 0 : 2).SendMsg(Arg.Any<PingMsg>());

            switch (invalidation)
            {
                case "expiry":
                    DateTime later = _timestamper.UtcNow + NodeSession.BondTimeout + TimeSpan.FromSeconds(1);
                    _timestamper.UtcNow.Returns(later);
                    _timestamper.UnixTime.Returns(new UnixTime(later));
                    break;
                case "endpoint":
                    _receiver = new Node(_receiver.Id, "192.168.1.3", 30304);
                    break;
                case "failures":
                    for (int i = 0; i <= NodeSession.AuthenticatedRequestFailureLimit; i++) session.OnAuthenticatedRequestFailure();
                    break;
            }

            Assert.That(await _adapter.SendEnrRequest(_receiver, token), Is.Not.Null);
            await _msgSender.Received(receivedPing ? (invalidation == "none" ? 0 : 1) : 3).SendMsg(Arg.Any<PingMsg>());
            await _msgSender.Received(3).SendMsg(Arg.Any<EnrRequestMsg>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task SendEnrRequest_should_ping_then_enr_request_and_return_response(CancellationToken token)
        {
            ConfigureBondCallback();

            ValueHash256 requestHash = TestItem.KeccakA.ValueHash256;
            _msgSender
                .When(x => x.SendMsg(Arg.Any<EnrRequestMsg>()))
                .Do(ci =>
                {
                    EnrRequestMsg sent = (EnrRequestMsg)ci[0]!;
                    sent.Hash = requestHash;
                    EnrResponseMsg response = AddReceiverFarAddress(new EnrResponseMsg(_receiver.Address, _selfNodeRecord, new Hash256(requestHash)));
                    Task.Run(() => _adapter.OnIncomingMsg(response));
                });

            EnrResponseMsg? result = await _adapter.SendEnrRequest(_receiver, token);

            await _msgSender.Received(1).SendMsg(Arg.Is<EnrRequestMsg>(m => m.FarAddress!.Equals(_receiver.Address)));
            Assert.That(result?.NodeRecord.GetHex(), Is.EqualTo(_selfNodeRecord.GetHex()));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task SendEnrRequest_should_reject_unsolicited_response_with_wrong_keccak(CancellationToken token)
        {
            await UseExpiringRequestTimeouts();
            ConfigureBondCallback();

            _msgSender
                .When(x => x.SendMsg(Arg.Any<EnrRequestMsg>()))
                .Do(ci =>
                {
                    EnrRequestMsg sent = (EnrRequestMsg)ci[0]!;
                    sent.Hash = TestItem.KeccakA.ValueHash256;
                    EnrResponseMsg response = AddReceiverFarAddress(new EnrResponseMsg(_receiver.Address, _selfNodeRecord, TestItem.KeccakB));
                    Task.Run(() => _adapter.OnIncomingMsg(response));
                });

            EnrResponseMsg? result = await _adapter.SendEnrRequest(_receiver, token);

            Assert.That(result, Is.Null);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task SendEnrRequest_matches_response_source_to_requested_endpoint(CancellationToken token)
        {
            IPAddress address = IPAddress.Parse("192.168.1.2");
            Node receiverA = new(TestItem.PublicKeyB, new IPEndPoint(address, 30304), 30304);
            Node receiverB = new(TestItem.PublicKeyB, new IPEndPoint(address, 30306), 30306);
            _adapter.GetSession(receiverA).OnPingReceived(receiverA.DiscoveryAddress);
            _adapter.GetSession(receiverB).OnPingReceived(receiverB.DiscoveryAddress);

            ValueHash256 requestHash = TestItem.KeccakA.ValueHash256;
            TaskCompletionSource sentA = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource sentB = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _msgSender
                .When(x => x.SendMsg(Arg.Any<EnrRequestMsg>()))
                .Do(ci =>
                {
                    EnrRequestMsg sent = (EnrRequestMsg)ci[0]!;
                    sent.Hash = requestHash;
                    if (sent.FarAddress!.Equals(receiverA.DiscoveryAddress))
                    {
                        sentA.TrySetResult();
                    }
                    else if (sent.FarAddress!.Equals(receiverB.DiscoveryAddress))
                    {
                        sentB.TrySetResult();
                    }
                });

            Task<EnrResponseMsg?> requestA = _adapter.SendEnrRequest(receiverA, token);
            await sentA.Task.WaitAsync(token);
            Task<EnrResponseMsg?> requestB = _adapter.SendEnrRequest(receiverB, token);
            await sentB.Task.WaitAsync(token);

            NodeRecord recordA = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyB,
                address,
                tcpPort: 30303,
                udpPort: 30304,
                enrSequence: 2);
            NodeRecord recordB = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyB,
                address,
                tcpPort: 30303,
                udpPort: 30306,
                enrSequence: 3);

            EnrResponseMsg responseB = AddReceiverFarAddress(new EnrResponseMsg(
                receiverB.Address,
                recordB,
                new Hash256(requestHash)));
            responseB.FarAddress = receiverB.DiscoveryAddress;
            await _adapter.OnIncomingMsg(responseB);

            // Both waiters share one request hash (same identity, same IP, different UDP ports);
            // a reply from port B must not complete the waiter targeting port A.
            Task<EnrResponseMsg?> first = await Task.WhenAny(requestA, requestB)
                .WaitAsync(TimeSpan.FromSeconds(3), token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first, Is.SameAs(requestB), "reply from port B completed the request to port A");
                Assert.That(requestA.IsCompleted, Is.False);
            }

            EnrResponseMsg? resultB = await requestB.WaitAsync(token);
            Assert.That(resultB?.NodeRecord.GetHex(), Is.EqualTo(recordB.GetHex()));

            EnrResponseMsg responseA = AddReceiverFarAddress(new EnrResponseMsg(
                receiverA.Address,
                recordA,
                new Hash256(requestHash)));
            responseA.FarAddress = receiverA.DiscoveryAddress;
            await _adapter.OnIncomingMsg(responseA);
            EnrResponseMsg? resultA = await requestA.WaitAsync(token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resultA?.NodeRecord.GetHex(), Is.EqualTo(recordA.GetHex()));
                Assert.That(resultB?.NodeRecord.GetHex(), Is.EqualTo(recordB.GetHex()));
            }
        }

        private static IEnumerable<TestCaseData> RemoteEnrRefreshCases()
        {
            yield return new TestCaseData(0UL, 0UL, false, false)
                .SetName("Ping_should_not_request_remote_enr_when_pong_has_no_advertised_sequence");
            yield return new TestCaseData(2UL, 2UL, true, true)
                .SetName("Ping_should_cache_remote_enr_when_response_sequence_matches_advertised_sequence");
            yield return new TestCaseData(3UL, 2UL, true, false)
                .SetName("Ping_should_not_cache_remote_enr_when_response_sequence_is_below_advertised_sequence");
            yield return new TestCaseData(3UL, 4UL, true, true)
                .SetName("Ping_should_cache_remote_enr_when_response_sequence_is_above_advertised_sequence");
        }

        [TestCaseSource(nameof(RemoteEnrRefreshCases))]
        [CancelAfter(10000)]
        public async Task Ping_should_refresh_remote_enr_from_advertised_sequence(
            ulong advertisedSequence,
            ulong responseSequence,
            bool shouldRequestEnr,
            bool shouldCacheEnr,
            CancellationToken token)
        {
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(advertisedSequence, responseSequence);

            bool result = await _adapter.Ping(_receiver, token);

            Assert.That(result, Is.True);
            await _msgSender.Received(shouldRequestEnr ? 2 : 1).SendMsg(Arg.Any<PingMsg>());
            if (shouldRequestEnr)
            {
                await _msgSender.Received(1).SendMsg(Arg.Is<EnrRequestMsg>(m => m.FarAddress!.Equals(_receiver.Address)));
            }
            else
            {
                await _msgSender.DidNotReceive().SendMsg(Arg.Any<EnrRequestMsg>());
            }

            if (shouldCacheEnr)
            {
                _kademliaMessageReceiver.Received(1).AddOrRefresh(Arg.Is<Node>(n =>
                    HasNodeRecord(n, _receiver, remoteRecord)));
            }
            else
            {
                _kademliaMessageReceiver.DidNotReceive().AddOrRefresh(Arg.Any<Node>());
            }
        }

        [TestCase("192.168.1.9", 30302)]
        [TestCase("192.168.1.2", 30399)]
        [CancelAfter(10000)]
        public async Task Unconfirmed_record_does_not_replace_the_bonded_endpoint(string enrAddress, int enrUdpPort, CancellationToken token)
        {
            await UseExpiringRequestTimeouts();
            // The bonded UDP port differs from the TCP port, so the checks below tell the two apart.
            _receiver = new Node(TestItem.PublicKeyB, "192.168.1.2", 30303, 30302);
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(
                2,
                2,
                tcpPort: 30304,
                ipAddress: IPAddress.Parse(enrAddress),
                configureExtras: record => record.SetEntry(new UdpEntry(enrUdpPort)),
                responseEndpoint: _receiver.DiscoveryAddress,
                answerNewEndpoints: false);

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);

            await _msgSender.Received(1).SendMsg(Arg.Any<EnrRequestMsg>());
            _kademliaMessageReceiver.DidNotReceive().AddOrRefresh(Arg.Is<Node>(n => HasNodeRecord(n, _receiver, remoteRecord)));
            Assert.That(_adapter.GetSession(_receiver).HasEndpointBond(_receiver.DiscoveryAddress), Is.True);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Refreshed_record_for_the_bonded_endpoint_sets_its_tcp_port(CancellationToken token)
        {
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(2, 2, tcpPort: 30304);

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);

            _kademliaMessageReceiver.Received(1).AddOrRefresh(Arg.Is<Node>(n =>
                HasNodeRecord(n, _receiver, remoteRecord) &&
                n.DiscoveryAddress.Equals(_receiver.DiscoveryAddress) &&
                n.Port == 30304));
        }

        [TestCase(30302, 30304)]
        [TestCase(30399, 30303)]
        [CancelAfter(10000)]
        public async Task Refreshed_record_keeps_the_scope_of_a_link_local_bonded_endpoint(
            int enrUdpPort,
            int expectedTcpPort,
            CancellationToken token)
        {
            await _adapter.DisposeAsync();
            NetworkListenerState listenerState = new(new NetworkConfig(), _ipResolver, LimboLogs.Instance);
            listenerState.SetRlpxAddress(IPAddress.IPv6Any);
            listenerState.SetDiscoveryAddress(IPAddress.IPv6Any);
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs, listenerState);
            // A link-local source carries the interface scope; the record lists only the address bytes.
            _receiver = new Node(TestItem.PublicKeyB, new IPEndPoint(IPAddress.Parse("fe80::2%3"), 30303), 30302);
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(
                2,
                2,
                tcpPort: 30304,
                ipAddress: IPAddress.Parse("fe80::2"),
                configureExtras: record => record.SetEntry(new Udp6Entry(enrUdpPort)),
                responseEndpoint: _receiver.DiscoveryAddress,
                answerNewEndpoints: false);

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);

            if (enrUdpPort == _receiver.DiscoveryPort)
                _kademliaMessageReceiver.Received(1).AddOrRefresh(Arg.Is<Node>(n =>
                    HasNodeRecord(n, _receiver, remoteRecord) && n.DiscoveryAddress.Equals(_receiver.DiscoveryAddress) &&
                    n.Address.Equals(new IPEndPoint(_receiver.Address.Address, expectedTcpPort))));
            else
                _kademliaMessageReceiver.DidNotReceive().AddOrRefresh(Arg.Is<Node>(n => HasNodeRecord(n, _receiver, remoteRecord)));
        }

        [TestCase("192.168.1.2", "2001:db8::2")]
        [TestCase("2001:db8::2", "192.168.1.2")]
        [CancelAfter(10000)]
        public async Task Refreshed_record_in_the_other_address_family_keeps_the_bonded_endpoint(
            string bondedAddress,
            string enrAddress,
            CancellationToken token)
        {
            if (!Socket.OSSupportsIPv6)
            {
                Assert.Ignore("IPv6 is not supported on this host.");
            }

            await _adapter.DisposeAsync();
            NetworkListenerState listenerState = new(new NetworkConfig(), _ipResolver, LimboLogs.Instance);
            listenerState.SetRlpxAddress(IPAddress.IPv6Any);
            listenerState.SetDiscoveryAddress(IPAddress.IPv6Any);
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs, listenerState);
            _receiver = new Node(TestItem.PublicKeyB, bondedAddress, 30303, 30302);
            // The record lists only the other address family, with the bonded UDP port.
            IPAddress enrIp = IPAddress.Parse(enrAddress);
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(
                2,
                2,
                tcpPort: 30304,
                ipAddress: enrIp,
                configureExtras: record => record.SetEntry(enrIp.AddressFamily == AddressFamily.InterNetworkV6
                    ? new Udp6Entry(30302)
                    : new UdpEntry(30302)),
                responseEndpoint: _receiver.DiscoveryAddress,
                answerNewEndpoints: false);

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);

            _kademliaMessageReceiver.DidNotReceive().AddOrRefresh(Arg.Is<Node>(n => HasNodeRecord(n, _receiver, remoteRecord)));
            Assert.That(_adapter.GetSession(_receiver).HasEndpointBond(_receiver.DiscoveryAddress), Is.True);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Timed_out_response_handler_should_not_consume_later_unsolicited_message(CancellationToken token)
        {
            await UseExpiringRequestTimeouts();
            ConfigureBondCallback();

            PingMsg pingMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _kademliaConfig.CurrentNodeId.Address);
            pingMsg.FarAddress = _receiver.Address;
            pingMsg = AddReceiverFarAddress(pingMsg);
            await _adapter.OnIncomingMsg(pingMsg);

            EnrResponseMsg? result = await _adapter.SendEnrRequest(_receiver, token);

            Assert.That(result, Is.Null);

            _nodeHealthTracker.ClearReceivedCalls();

            EnrResponseMsg response = new(
                _receiver.Address,
                _selfNodeRecord,
                new(new byte[32]));
            response = AddReceiverFarAddress(response);

            await _adapter.OnIncomingMsg(response);

            _nodeHealthTracker.DidNotReceive().OnIncomingMessageFrom(Arg.Is<Node>(n => n.Id.Equals(_receiver.Id)));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_unsolicited_response_should_not_create_session_stats([Values(MsgType.Pong, MsgType.Neighbors, MsgType.EnrResponse)] MsgType msgType)
        {
            DiscoveryMsg response = CreateUnsolicitedResponse(msgType);

            await _adapter.OnIncomingMsg(response);

            _nodeStatsManager.DidNotReceive().GetStatsOrNull(Arg.Any<Node>());
            _nodeHealthTracker.DidNotReceive().OnIncomingMessageFrom(Arg.Any<Node>());
        }

        [TestCase(NoResponseRequest.Ping)]
        [TestCase(NoResponseRequest.FindNeighbours)]
        [TestCase(NoResponseRequest.SendEnrRequest)]
        [CancelAfter(10000)]
        public async Task Request_timeout_should_return_no_response_for_logical_caller_to_account(NoResponseRequest request, CancellationToken token)
        {
            await UseExpiringRequestTimeouts();
            if (request is not NoResponseRequest.Ping)
            {
                ConfigureBondCallback();
            }

            bool hasResponse = await HasResponse(request, token);

            Assert.That(hasResponse, Is.False);
            _nodeHealthTracker.DidNotReceive().OnRequestFailed(Arg.Any<Node>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Cancelled_or_refused_send_should_not_penalize_peer([Values] bool cancelBeforeReservation, CancellationToken token)
        {
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs, outgoingRate: 2);
            ConfigureBondCallback();
            Assert.That(await _adapter.Ping(_receiver, token), Is.True);
            _nodeHealthTracker.ClearReceivedCalls();
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (cancelBeforeReservation) cancellation.Cancel();

            if (cancelBeforeReservation)
                await Assert.CatchAsync<OperationCanceledException>(() => _adapter.Ping(_receiver, cancellation.Token));
            else
                await Assert.ThrowsAsync<KademliaRequestNotSentException>(() => _adapter.Ping(_receiver, cancellation.Token));
            await _msgSender.Received(1).SendMsg(Arg.Any<PingMsg>());
            _nodeHealthTracker.DidNotReceive().OnRequestFailed(Arg.Any<Node>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Queued_response_should_not_be_sent_after_expiry()
        {
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs, outgoingRate: 2);
            _adapter.GetSession(_receiver).OnPongReceived(_receiver.DiscoveryAddress);
            long now = _timestamper.UnixTime.SecondsLong;
            PingMsg ping = AddReceiverFarAddress(new PingMsg(_receiver.DiscoveryAddress, now + 60, _receiver.DiscoveryAddress));
            await _adapter.OnIncomingMsg(ping);

            Task queued = _adapter.OnIncomingMsg(ping);
            Assert.That(queued.IsCompleted, Is.False);
            _timestamper.UnixTime.Returns(new UnixTime(DateTimeOffset.FromUnixTimeSeconds(now + 31).UtcDateTime));
            await queued;

            await _msgSender.Received(1).SendMsg(Arg.Any<PongMsg>());
            _nodeHealthTracker.DidNotReceive().OnRequestFailed(Arg.Any<Node>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_burst_should_bound_pending_requests_without_penalizing_unsent_peers(CancellationToken token)
        {
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs, outgoingRate: 2);
            Task<bool>[] requests = Enumerable.Range(0, 32).Select(async index =>
            {
                Node peer = new(TestItem.PublicKeys[index + 10], "192.168.1.2", 30303 + index);
                try
                {
                    await _adapter.Ping(peer, token);
                    return false;
                }
                catch (KademliaRequestNotSentException)
                {
                    return true;
                }
            }).ToArray();

            int pending = requests.Count(request => !request.IsCompleted);
            bool[] refused = await Task.WhenAll(requests);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(pending, Is.LessThanOrEqualTo(1));
                Assert.That(refused.Count(value => value), Is.EqualTo(31));
            }
            await _msgSender.Received(1).SendMsg(Arg.Any<PingMsg>());
            _nodeHealthTracker.DidNotReceive().OnRequestFailed(Arg.Any<Node>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Request_not_sent_should_not_record_failure([Values] NoResponseRequest request, CancellationToken token)
        {
            // 0.75 requests per second: after the first ping, the next request would wait about 1.3 s for a slot,
            // past half of its 100 ms timeout, so it is not sent.
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs, outgoingRate: 2);
            Assert.That(await _adapter.Ping(_receiver, token), Is.False);
            _nodeHealthTracker.ClearReceivedCalls();
            _msgSender.ClearReceivedCalls();

            NodeSession session = _adapter.GetSession(_receiver);
            for (int i = 0; i < NodeSession.AuthenticatedRequestFailureLimit; i++) session.OnAuthenticatedRequestFailure();

            await Assert.ThrowsAsync<KademliaRequestNotSentException>(async () => await HasResponse(request, token));

            _nodeHealthTracker.DidNotReceive().OnRequestFailed(Arg.Any<Node>());
            Assert.That(session.NotTooManyFailure, Is.True);
            await _msgSender.DidNotReceive().SendMsg(Arg.Any<DiscoveryMsg>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Request_not_sent_should_not_reserve_an_outbound_slot(CancellationToken token)
        {
            // 0.75 requests per second: the requests after the first ping cannot get a slot within half of their 100 ms timeout.
            ManualTimeProvider clock = new();
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs, outgoingRate: 2, requestClock: clock);
            Assert.That(await PingUntilTimeout(clock, token), Is.False);
            for (int i = 0; i < 3; i++)
            {
                await Assert.ThrowsAsync<KademliaRequestNotSentException>(async () => await _adapter.Ping(_receiver, token));
            }

            _msgSender.ClearReceivedCalls();
            // The slot after the first ping, at about 1.33 s, is free now. A slot kept by an unsent request would push this ping past its budget.
            clock.Advance(TimeSpan.FromMilliseconds(1300));

            Assert.That(await PingUntilTimeout(clock, token), Is.False);
            await _msgSender.Received(1).SendMsg(Arg.Any<PingMsg>());
        }

        /// <summary>Pings the receiver, which does not answer, and expires the response timeout once the ping is sent.</summary>
        private async Task<bool> PingUntilTimeout(ManualTimeProvider clock, CancellationToken token)
        {
            // The response timeout is the first timer: a request that gets its slot at once does not wait on the clock.
            Task timeoutCreated = clock.NextTimerCreated;
            Task<bool> ping = _adapter.Ping(_receiver, token);
            // A ping that is not sent ends without a timer.
            await Task.WhenAny(timeoutCreated, ping).WaitAsync(token);
            clock.AdvanceAndFireDueTimers(TimeSpan.FromMilliseconds(ExpiringRequestTimeoutMs));
            return await ping.WaitAsync(token);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Request_queued_for_an_outbound_slot_should_get_the_full_timeout_after_the_send(CancellationToken token)
        {
            // 1.5 requests per second: the second ping waits about 0.67 s for a slot. Its pong comes 1 s after the send:
            // later than 1.5 s after the call, but within 1.5 s of the send.
            ManualTimeProvider clock = new();
            Channel<PingMsg> pings = Channel.CreateUnbounded<PingMsg>();
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(requestTimeoutMs: 1500, outgoingRate: 4, requestClock: clock);
            _msgSender.SendMsg(Arg.Any<PingMsg>()).Returns(ci =>
            {
                pings.Writer.TryWrite((PingMsg)ci[0]!);
                return Task.FromResult(true);
            });
            Task<bool> first = _adapter.Ping(_receiver, token);
            await _adapter.OnIncomingMsg(CreatePong(await pings.Reader.ReadAsync(token)));
            Assert.That(await first.WaitAsync(token), Is.True);
            _nodeHealthTracker.ClearReceivedCalls();

            Task queueDelayCreated = clock.NextTimerCreated;
            Task<bool> second = _adapter.Ping(_receiver, token);
            await queueDelayCreated.WaitAsync(token);
            Task timeoutCreated = clock.NextTimerCreated;
            clock.AdvanceAndFireDueTimers(TimeSpan.FromMilliseconds(700));
            PingMsg sent = await pings.Reader.ReadAsync(token);
            await timeoutCreated.WaitAsync(token);
            clock.AdvanceAndFireDueTimers(TimeSpan.FromMilliseconds(1000));
            await _adapter.OnIncomingMsg(CreatePong(sent));

            Assert.That(await second.WaitAsync(token), Is.True);
            _nodeHealthTracker.DidNotReceive().OnRequestFailed(Arg.Any<Node>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task FindNeighbours_should_not_send_find_node_when_bond_ping_times_out(CancellationToken token)
        {
            await UseExpiringRequestTimeouts();

            Node[]? result = await _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, token);

            Assert.That(result, Is.Null);
            await _msgSender.Received(1).SendMsg(Arg.Is<DiscoveryMsg>(m => m is PingMsg));
            await _msgSender.DidNotReceive().SendMsg(Arg.Is<DiscoveryMsg>(m => m is FindNodeMsg));
        }

        [Test]
        [CancelAfter(5000)]
        public async Task FindNeighbours_should_not_wait_for_enr_refresh_after_bond(CancellationToken token)
        {
            // The test holds the ENR response until FINDNODE completes. A FINDNODE that waits for it would wait the 10 s timeout, past the 5 s test limit.
            NodeRecord remoteRecord = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyB,
                IPAddress.Parse("192.168.1.2"),
                tcpPort: 30304,
                udpPort: 30303,
                enrSequence: 2);
            ConfigureBondCallback(pongEnrSequence: 2);
            TaskCompletionSource<EnrResponseMsg> enrSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _msgSender.SendMsg(Arg.Any<EnrRequestMsg>()).Returns(ci =>
            {
                EnrRequestMsg sent = (EnrRequestMsg)ci[0]!;
                sent.Hash = TestItem.KeccakA.ValueHash256;
                enrSent.TrySetResult(AddReceiverFarAddress(new EnrResponseMsg(_receiver.Address, remoteRecord, TestItem.KeccakA)));
                return Task.FromResult(true);
            });
            Node[] expected = [new(TestItem.PublicKeyD, "192.168.1.3", 30303)];
            _msgSender
                .When(x => x.SendMsg(Arg.Any<FindNodeMsg>()))
                .Do(_ =>
                {
                    NeighborsMsg neighbors = AddReceiverFarAddress(new NeighborsMsg(_receiver.Address, _timestamper.UnixTime.SecondsLong + 1, expected));
                    Task.Run(() => _adapter.OnIncomingMsg(neighbors));
                });

            using (CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                Assert.That(await _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, caller.Token), Is.EquivalentTo(expected));
                // The refresh must outlive the caller of the request that started the bond.
                await caller.CancelAsync();
            }

            await _adapter.OnIncomingMsg(await enrSent.Task.WaitAsync(token));

            Node peerNode = await ReadPeerCandidate(token);
            Assert.That(peerNode.Enr?.GetHex(), Is.EqualTo(remoteRecord.GetHex()));
        }

        public enum CancellationStage { WaitingForPong, BondDelay }

        [Test]
        [CancelAfter(10000)]
        public async Task Cancelled_request_throws_only_at_public_boundary(
            [Values(NoResponseRequest.FindNeighbours, NoResponseRequest.SendEnrRequest)] NoResponseRequest request,
            [Values] CancellationStage stage,
            CancellationToken token)
        {
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs, bondWaitTime: FailsafeRequestTimeoutMs);
            if (stage != CancellationStage.WaitingForPong)
            {
                ConfigureBondCallback();
            }

            NodeSession session = _adapter.GetSession(_receiver);
            for (int i = 0; i < NodeSession.AuthenticatedRequestFailureLimit; i++) session.OnAuthenticatedRequestFailure();
            Assert.That(session.NotTooManyFailure, Is.True);

            using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            AsyncLocal<bool> observing = new() { Value = true };
            int exceptions = 0;
            void OnException(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
            {
                if (observing.Value && args.Exception is OperationCanceledException) Interlocked.Increment(ref exceptions);
            }

            Task operation;
            AppDomain.CurrentDomain.FirstChanceException += OnException;
            try
            {
                operation = request == NoResponseRequest.FindNeighbours
                    ? _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, caller.Token)
                    : _adapter.SendEnrRequest(_receiver, caller.Token);
                Assert.That(operation.IsCompleted, Is.False);
                await caller.CancelAsync();
                await operation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally
            {
                observing.Value = false;
                AppDomain.CurrentDomain.FirstChanceException -= OnException;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(operation.IsCanceled, Is.True);
                Assert.That(exceptions, Is.EqualTo(1));
                Assert.That(session.NotTooManyFailure, Is.True);
                Assert.That(session.HasPendingBondingPing(_receiver.DiscoveryAddress), Is.False);
                Assert.That(_receiver.RequestingEnrSequence, Is.Zero);
            }
            _nodeHealthTracker.DidNotReceive().OnRequestFailed(Arg.Any<Node>());
            await _msgSender.DidNotReceive().SendMsg(Arg.Any<FindNodeMsg>());
            await _msgSender.DidNotReceive().SendMsg(Arg.Any<EnrRequestMsg>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_should_throw_on_lifecycle_cancellation(CancellationToken token)
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.Cancel();

            await Assert.CatchAsync<OperationCanceledException>(async () => await _adapter.Ping(_receiver, cts.Token));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Find_node_stats_are_recorded_only_after_a_successful_send(
            [Values] bool notSent, CancellationToken token)
        {
            INodeStats stats = Substitute.For<INodeStats>();
            _nodeStatsManager.GetStatsOrNull(Arg.Any<Node>()).Returns(stats);
            NodeSession session = _adapter.GetSession(_receiver);
            session.OnPongReceived(_receiver.DiscoveryAddress);
            session.OnPingReceived(_receiver.DiscoveryAddress);
            _msgSender.SendMsg(Arg.Any<FindNodeMsg>()).Returns(_ => notSent
                ? Task.FromResult(false)
                : SentAfter(_adapter.OnIncomingMsg(AddReceiverFarAddress(new NeighborsMsg(_receiver.Address,
                    _timestamper.UnixTime.SecondsLong + 1, Array.Empty<Node>())))));

            if (notSent)
                await Assert.ThrowsAsync<KademliaRequestNotSentException>(async () =>
                    await _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, token));
            else
                Assert.That(await _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, token), Is.Empty);

            stats.Received(notSent ? 0 : 1).AddNodeStatsEvent(NodeStatsEventType.DiscoveryFindNodeOut);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Partial_neighbours_response_is_kept_when_the_request_times_out_before_the_second_packet(CancellationToken token)
        {
            ManualTimeProvider clock = new();
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs, requestClock: clock);
            NodeSession session = _adapter.GetSession(_receiver);
            session.OnPongReceived(_receiver.DiscoveryAddress);
            session.OnPingReceived(_receiver.DiscoveryAddress);
            Node neighbour = new(TestItem.PublicKeyD, "192.168.1.3", 30303);
            _msgSender.SendMsg(Arg.Any<FindNodeMsg>()).Returns(_ => SentAfter(_adapter.OnIncomingMsg(AddReceiverFarAddress(
                new NeighborsMsg(_receiver.Address, _timestamper.UnixTime.SecondsLong + 1, new[] { neighbour })))));
            Task timeoutCreated = clock.NextTimerCreated;

            Task<Node[]?> request = _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, token);
            await timeoutCreated.WaitAsync(token);
            // The response timeout expires while the handler still waits for a second packet.
            clock.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(FailsafeRequestTimeoutMs));

            Assert.That((await request)?.Select(node => node.Id), Is.EqualTo(new[] { neighbour.Id }));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Failed_send_should_remove_response_handler(CancellationToken token)
        {
            PingMsg? sent = null;
            _msgSender.SendMsg(Arg.Any<PingMsg>()).Returns(callInfo =>
            {
                sent = (PingMsg)callInfo[0]!;
                return Task.FromException<bool>(new InvalidOperationException("send failed"));
            });

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await _adapter.Ping(_receiver, token));
            Assert.That(sent, Is.Not.Null);
            sent = AddReceiverFarAddress(sent!);

            _nodeHealthTracker.ClearReceivedCalls();

            PongMsg response = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 1, sent!.Mdc!.Value);
            response = AddReceiverFarAddress(response);
            await _adapter.OnIncomingMsg(response);

            _nodeHealthTracker.DidNotReceive().OnIncomingMessageFrom(Arg.Is<Node>(n => n.Id.Equals(_receiver.Id)));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_should_respond_with_pong(CancellationToken token)
        {
            ConfigureBondCallback();

            PingMsg pingMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _kademliaConfig.CurrentNodeId.Address);
            pingMsg.FarAddress = _receiver.Address;
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);

            ValueHash256 expectedPingMdc = pingMsg.Mdc!.Value;
            await _msgSender.Received(1).SendMsg(Arg.Is<PongMsg>(m =>
                m.FarAddress!.Equals(_receiver.Address) &&
                m.PingMdc == expectedPingMdc));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_should_use_advertised_tcp_port([Values] bool prebonded, CancellationToken token)
        {
            _receiver.DiscoveryPort = 30304;
            if (prebonded) await BondReceiver(token);
            else ConfigureBondCallback();
            IPEndPoint discoveryEndpoint = _receiver.DiscoveryAddress;
            PingMsg pingMsg = new(discoveryEndpoint, _timestamper.UnixTime.SecondsLong + 20, discoveryEndpoint, 30303, 0);
            pingMsg.FarAddress = discoveryEndpoint;
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);

            Node[] refreshed = _nodeHealthTracker.ReceivedCalls()
                .Where(static call => call.GetMethodInfo().Name == nameof(INodeHealthTracker<Node>.OnIncomingMessageFrom))
                .Select(static call => (Node)call.GetArguments()[0]!).ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(refreshed, Has.Length.EqualTo(prebonded ? 1 : 2));
                Assert.That(refreshed.All(node => node.Id == _receiver.Id && node.Port == 30303 && node.DiscoveryPort == 30304), Is.True);
            }
            await _msgSender.Received(prebonded ? 0 : 1).SendMsg(Arg.Any<PingMsg>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_from_endpoint_that_fails_bonding_is_not_added_to_the_routing_table(CancellationToken token)
        {
            // The pong is sent, but the sender never answers our bonding ping (spoofed source).
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs);
            PingMsg pingMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _kademliaConfig.CurrentNodeId.Address);
            pingMsg.FarAddress = _receiver.Address;
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);

            await _msgSender.Received(1).SendMsg(Arg.Any<PongMsg>());
            _nodeHealthTracker.DidNotReceive().OnIncomingMessageFrom(Arg.Any<Node>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Pong_deadline_limits_bonding_without_delaying_an_outbound_ping(CancellationToken token)
        {
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs, outgoingRate: 2, requestClock: new ManualTimeProvider());
            ConfigureBondCallback();
            _ipResolver.ClearReceivedCalls();

            await _adapter.OnIncomingMsg(SignedPingFrom(_receiver.DiscoveryAddress)).WaitAsync(token);
            IPEndPoint otherPort = new(_receiver.DiscoveryAddress.Address, _receiver.DiscoveryPort + 1);
            await _adapter.OnIncomingMsg(SignedPingFrom(otherPort)).WaitAsync(token);

            await _msgSender.Received(1).SendMsg(Arg.Any<PongMsg>());
            await _msgSender.Received(1).SendMsg(Arg.Any<PingMsg>());
            await _ipResolver.Received(1).Resolve(Arg.Any<CancellationToken>());
            Assert.That(await _adapter.Ping(_receiver, token), Is.True);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Inbound_ping_counts_as_received_only_after_its_pong_is_sent(CancellationToken token)
        {
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs, outgoingRate: 2, requestClock: new ManualTimeProvider());
            ConfigureBondCallback();
            IPEndPoint otherPort = new(_receiver.DiscoveryAddress.Address, _receiver.DiscoveryPort + 1);

            await _adapter.OnIncomingMsg(SignedPingFrom(_receiver.DiscoveryAddress)).WaitAsync(token);
            await _adapter.OnIncomingMsg(SignedPingFrom(otherPort)).WaitAsync(token);

            await _msgSender.Received(1).SendMsg(Arg.Any<PongMsg>());
            NodeSession session = _adapter.GetSession(_receiver);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(session.HasReceivedPingFrom(_receiver.DiscoveryAddress), Is.True);
                Assert.That(session.HasReceivedPingFrom(otherPort), Is.False);
            }
        }

        private PingMsg SignedPingFrom(IPEndPoint endpoint)
        {
            PingMsg pingMsg = new(endpoint, _timestamper.UnixTime.SecondsLong + 20, _kademliaConfig.CurrentNodeId.Address);
            pingMsg.FarAddress = endpoint;
            return AddReceiverFarAddress(pingMsg);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_does_not_start_a_bonding_ping_while_one_to_the_endpoint_is_pending(CancellationToken token)
        {
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs);
            _ipResolver.ClearReceivedCalls();

            Task[] pings = new Task[3];
            for (int i = 0; i < pings.Length; i++)
            {
                pings[i] = _adapter.OnIncomingMsg(SignedPingFrom(_receiver.Address));
            }

            await Task.WhenAll(pings).WaitAsync(token);
            await _msgSender.Received(3).SendMsg(Arg.Any<PongMsg>());
            await _msgSender.Received(1).SendMsg(Arg.Any<PingMsg>());
            await _ipResolver.Received(1).Resolve(Arg.Any<CancellationToken>());
        }

        [Test]
        public void Outgoing_rates_stay_within_the_configured_total([Values(1, 2, 3, 7, 8, 500)] int total)
        {
            KademliaAdapter.OutgoingRates rates = KademliaAdapter.OutgoingRates.Split(total);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rates.Requests + rates.Responses + rates.InboundBonds, Is.EqualTo(total).Within(1e-9));
                Assert.That(rates.Requests, Is.Positive);
                Assert.That(rates.Responses, Is.EqualTo(total / 2.0));
                Assert.That(rates.InboundBonds, Is.EqualTo(total / 8.0));
            }
        }

        [TestCase(30303, true)]
        [TestCase(0, false)]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_should_only_publish_dialable_self_reported_endpoint(
            int advertisedTcpPort,
            bool shouldPublish,
            CancellationToken token)
        {
            ConfigureBondCallback();
            IPEndPoint discoveryEndpoint = new(_receiver.Address.Address, 30304);
            PingMsg pingMsg = new(
                discoveryEndpoint,
                _timestamper.UnixTime.SecondsLong + 20,
                discoveryEndpoint,
                advertisedTcpPort,
                0)
            {
                FarAddress = discoveryEndpoint
            };
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);

            if (shouldPublish)
            {
                Node peerNode = await ReadPeerCandidate(token);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(peerNode.Id, Is.EqualTo(_receiver.Id));
                    Assert.That(peerNode.Port, Is.EqualTo(advertisedTcpPort));
                    Assert.That(peerNode.DiscoveryAddress, Is.EqualTo(discoveryEndpoint));
                }
            }
            else
            {
                await AssertNoPeerCandidate(token);
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_should_preserve_high_water_on_signed_ping_candidate(CancellationToken token)
        {
            const ulong advertisedSequence = 2;
            IPEndPoint discoveryEndpoint = new(_receiver.Address.Address, 30304);
            _ = ConfigureRemoteEnrRefresh(
                advertisedSequence,
                advertisedSequence,
                tcpPort: 30303,
                ipAddress: IPAddress.Parse("2001:4860::2"));
            PingMsg pingMsg = new(
                discoveryEndpoint,
                _timestamper.UnixTime.SecondsLong + 20,
                discoveryEndpoint,
                30303,
                0)
            {
                FarAddress = discoveryEndpoint,
                EnrSequence = advertisedSequence
            };
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);

            Node peerNode = await ReadPeerCandidate(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peerNode.Id, Is.EqualTo(_receiver.Id));
                Assert.That(peerNode.Enr, Is.Null);
                Assert.That(peerNode.HighestObservedEnrSequence, Is.EqualTo(advertisedSequence));
            }
        }

        [TestCase("192.168.1.9", 30303)]
        [TestCase("192.168.1.2", 30304)]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_should_keep_verified_enr_when_bonded_endpoint_differs(
            string pingAddress,
            int pingPort,
            CancellationToken token)
        {
            const ulong advertisedSequence = 2;
            IPAddress ipv6Address = IPAddress.Parse("fd00::2");
            _receiver = new Node(TestItem.PublicKeyB, pingAddress, 30303, pingPort);
            IPEndPoint discoveryEndpoint = _receiver.DiscoveryAddress;
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(
                advertisedSequence,
                advertisedSequence,
                tcpPort: 30303,
                configureExtras: record =>
                {
                    record.SetEntry(new Ip6Entry(ipv6Address));
                    record.SetEntry(new Tcp6Entry(30305));
                    record.SetEntry(new Udp6Entry(30306));
                },
                responseEndpoint: discoveryEndpoint);
            PingMsg pingMsg = new(
                discoveryEndpoint,
                _timestamper.UnixTime.SecondsLong + 20,
                discoveryEndpoint,
                30303,
                0)
            {
                FarAddress = discoveryEndpoint,
                EnrSequence = advertisedSequence
            };
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);

            Node peerNode = await ReadPeerCandidate(token);
            NodeRecord peerEnr = peerNode.Enr
                ?? throw new AssertionException("Expected the signed-PING candidate to retain the verified ENR.");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peerNode.Address, Is.EqualTo(new IPEndPoint(IPAddress.Parse(pingAddress), 30303)));
                Assert.That(peerNode.DiscoveryAddress, Is.EqualTo(discoveryEndpoint));
                Assert.That(peerNode.IsVerifiedEnr(peerEnr), Is.True);
                Assert.That(peerEnr.GetHex(), Is.EqualTo(remoteRecord.GetHex()));
            }

            if (Socket.OSSupportsIPv6)
            {
                Assert.That(RlpxDialPolicy.TryCreateAlternateDialNode(peerNode, PeerAddressPermissions.All, out Node? alternate), Is.True);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(alternate!.Address, Is.EqualTo(new IPEndPoint(ipv6Address, 30305)));
                    Assert.That(alternate.DiscoveryAddress, Is.EqualTo(new IPEndPoint(ipv6Address, 30306)));
                }
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_should_not_publish_when_exact_endpoint_bond_fails(CancellationToken token)
        {
            await UseExpiringRequestTimeouts();
            IPEndPoint discoveryEndpoint = new(_receiver.Address.Address, 30304);
            ConfigureBondCallback(new IPEndPoint(IPAddress.Parse("192.168.1.9"), discoveryEndpoint.Port));
            PingMsg pingMsg = new(
                discoveryEndpoint,
                _timestamper.UnixTime.SecondsLong + 20,
                discoveryEndpoint,
                30303,
                0)
            {
                FarAddress = discoveryEndpoint
            };
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);

            await AssertNoPeerCandidate(token);
            _nodeStatsManager.DidNotReceive().GetStatsOrNull(Arg.Any<Node>());
            _nodeHealthTracker.DidNotReceive().OnIncomingMessageFrom(Arg.Any<Node>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_should_refresh_enr_when_bonding_pong_omits_sequence(CancellationToken token)
        {
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(null, 42, tcpPort: 30303);

            PingMsg pingMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _kademliaConfig.CurrentNodeId.Address)
            {
                EnrSequence = 42
            };
            pingMsg.FarAddress = _receiver.Address;
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);

            await _msgSender.Received(1).SendMsg(Arg.Is<PongMsg>(m => m.FarAddress!.Equals(_receiver.Address)));
            await _msgSender.Received(1).SendMsg(Arg.Is<PingMsg>(m => m.FarAddress!.Equals(_receiver.Address)));
            await _msgSender.Received(1).SendMsg(Arg.Any<EnrRequestMsg>());
            _kademliaMessageReceiver.Received(1).AddOrRefresh(Arg.Is<Node>(n =>
                HasNodeRecord(n, _receiver, remoteRecord)));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_from_bonded_peer_should_refresh_remote_enr(CancellationToken token)
        {
            await BondReceiver(token);
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(42, 42);

            PingMsg pingMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _kademliaConfig.CurrentNodeId.Address)
            {
                EnrSequence = 42
            };
            pingMsg.FarAddress = _receiver.Address;
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);

            await _msgSender.Received(1).SendMsg(Arg.Is<EnrRequestMsg>(m => m.FarAddress!.Equals(_receiver.Address)));
            _kademliaMessageReceiver.Received(1).AddOrRefresh(Arg.Is<Node>(n =>
                HasNodeRecord(n, _receiver, remoteRecord)));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_from_bonded_node_at_unbonded_endpoint_should_send_bonding_ping(CancellationToken token)
        {
            ConfigureBondCallback();
            await BondReceiver(token);
            _msgSender.ClearReceivedCalls();
            IPEndPoint differentEndpoint = new(IPAddress.Parse("192.168.1.3"), _receiver.Address.Port);
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(null, 42, tcpPort: 30303, responseEndpoint: differentEndpoint);
            PingMsg pingMsg = new(differentEndpoint, _timestamper.UnixTime.SecondsLong + 20, _kademliaConfig.CurrentNodeId.Address)
            {
                EnrSequence = 42
            };
            pingMsg.FarAddress = differentEndpoint;
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);

            await _msgSender.Received(1).SendMsg(Arg.Is<PongMsg>(m => m.FarAddress!.Equals(differentEndpoint)));
            await _msgSender.Received(1).SendMsg(Arg.Is<PingMsg>(m => m.FarAddress!.Equals(differentEndpoint)));
            await _msgSender.Received(1).SendMsg(Arg.Any<EnrRequestMsg>());
            _kademliaMessageReceiver.Received(1).AddOrRefresh(Arg.Is<Node>(n =>
                HasNodeRecord(n, _receiver, remoteRecord)));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_find_node_should_respond_with_neighbors(CancellationToken token)
        {
            await BondReceiver(token);

            FindNodeMsg findNodeMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _testPublicKey.Bytes);
            findNodeMsg = AddReceiverFarAddress(findNodeMsg);

            Node[] expectedNodes = Enumerable.Repeat(new Node(TestItem.PublicKeyD, "192.168.1.3", 30303), 20).ToArray();
            _kademliaMessageReceiver.GetKNeighbour(
                Arg.Any<PublicKey>(),
                Arg.Any<Node>())
                .Returns(expectedNodes);

            await _adapter.OnIncomingMsg(findNodeMsg);

            _kademliaMessageReceiver.GetKNeighbour(
                Arg.Is<PublicKey>(pk => pk.Bytes!.SequenceEqual(_testPublicKey.Bytes!)),
                Arg.Is<Node>(n => n.Id == _receiver.Id));

            // Send out two messages instead of one because of MTU limit.
            await _msgSender.Received(1).SendMsg(Arg.Is<NeighborsMsg>(m =>
                m.FarAddress!.Equals(_receiver.Address) &&
                m.Nodes.Count == 12));
            await _msgSender.Received(1).SendMsg(Arg.Is<NeighborsMsg>(m =>
                m.FarAddress!.Equals(_receiver.Address) &&
                m.Nodes.Count == 8));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_find_node_from_unbonded_peer_should_not_update_node_health(CancellationToken token)
        {
            FindNodeMsg findNodeMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _testPublicKey.Bytes);
            findNodeMsg = AddReceiverFarAddress(findNodeMsg);

            await _adapter.OnIncomingMsg(findNodeMsg);

            _nodeHealthTracker.DidNotReceive().OnIncomingMessageFrom(Arg.Is<Node>(n => n.Id == _receiver.Id));
            _kademliaMessageReceiver.DidNotReceive().GetKNeighbour(Arg.Any<PublicKey>(), Arg.Any<Node>());
            await _msgSender.DidNotReceive().SendMsg(Arg.Any<NeighborsMsg>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_find_node_from_different_endpoint_should_not_respond(CancellationToken token)
        {
            await BondReceiver(token);

            IPEndPoint differentEndpoint = new(IPAddress.Parse("192.168.1.3"), _receiver.Address.Port);
            FindNodeMsg findNodeMsg = new(differentEndpoint, _timestamper.UnixTime.SecondsLong + 20, _testPublicKey.Bytes);
            findNodeMsg = AddReceiverFarAddress(findNodeMsg);

            await _adapter.OnIncomingMsg(findNodeMsg);

            _nodeHealthTracker.DidNotReceive().OnIncomingMessageFrom(Arg.Is<Node>(n => n.Id == _receiver.Id));
            _kademliaMessageReceiver.DidNotReceive().GetKNeighbour(Arg.Any<PublicKey>(), Arg.Any<Node>());
            await _msgSender.DidNotReceive().SendMsg(Arg.Any<NeighborsMsg>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_enr_request_should_respond_with_enr_response(CancellationToken token)
        {
            await BondReceiver(token);

            EnrRequestMsg enrRequestMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20);
            enrRequestMsg = AddReceiverFarAddress(enrRequestMsg);
            Hash256 expectedRequestHash = new(enrRequestMsg.Hash!.Value);

            await _adapter.OnIncomingMsg(enrRequestMsg);

            await _msgSender.Received(1).SendMsg(Arg.Is<EnrResponseMsg>(m =>
                m.FarAddress!.Equals(_receiver.Address) &&
                m.RequestKeccak.Equals(expectedRequestHash) &&
                m.NodeRecord.Equals(_selfNodeRecord)));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_enr_request_after_inbound_ping_without_endpoint_bond_should_not_respond(CancellationToken token)
        {
            _adapter.GetSession(_receiver).OnPingReceived(_receiver.Address);

            EnrRequestMsg enrRequestMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20);
            enrRequestMsg = AddReceiverFarAddress(enrRequestMsg);

            await _adapter.OnIncomingMsg(enrRequestMsg);

            await _msgSender.DidNotReceive().SendMsg(Arg.Any<EnrResponseMsg>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_enr_request_after_inbound_ping_from_different_endpoint_should_not_respond(CancellationToken token)
        {
            ConfigureBondCallback();

            PingMsg pingMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _kademliaConfig.CurrentNodeId.Address);
            pingMsg.FarAddress = _receiver.Address;
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);
            _msgSender.ClearReceivedCalls();

            IPEndPoint differentEndpoint = new(IPAddress.Parse("192.168.1.3"), _receiver.Address.Port);
            EnrRequestMsg enrRequestMsg = new(differentEndpoint, _timestamper.UnixTime.SecondsLong + 20);
            enrRequestMsg = AddReceiverFarAddress(enrRequestMsg);

            await _adapter.OnIncomingMsg(enrRequestMsg);

            await _msgSender.DidNotReceive().SendMsg(Arg.Any<EnrResponseMsg>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_enr_request_from_unbonded_peer_should_not_update_node_health(CancellationToken token)
        {
            EnrRequestMsg enrRequestMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20);
            enrRequestMsg = AddReceiverFarAddress(enrRequestMsg);

            await _adapter.OnIncomingMsg(enrRequestMsg);

            _nodeHealthTracker.DidNotReceive().OnIncomingMessageFrom(Arg.Is<Node>(n => n.Id == _receiver.Id));
            await _msgSender.DidNotReceive().SendMsg(Arg.Any<EnrResponseMsg>());
        }

        private static bool HasNodeRecord(Node node, Node expectedNode, NodeRecord expectedRecord) =>
            node.Id.Equals(expectedNode.Id) &&
            node.Enr is not null &&
            node.Enr.ToString() == expectedRecord.ToString();

        [Test]
        [CancelAfter(10000)]
        public async Task Signed_endpoint_changes_wait_for_the_exact_endpoint_proof(
            [Values("same", "address", "port", "cancel")] string change, CancellationToken token)
        {
            await using NodeHealthTracker<PublicKey, Node, ValueHash256> health = await UseRealRouting(this);
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task<bool>? operation = null;
            try
            {
                _kademliaMessageReceiver.When(receiver => receiver.AddOrRefresh(Arg.Any<Node>()))
                    .Do(call => health.OnEndpointConfirmed(call.Arg<Node>()));
                IPEndPoint original = _receiver.DiscoveryAddress;
                IPEndPoint refreshed = new(change is "address" or "cancel" ? IPAddress.Parse("192.168.1.9") : original.Address,
                    change == "port" ? 30305 : original.Port);
                ConfigureRemoteEnrRefresh(2, 2, tcpPort: 30304, ipAddress: refreshed.Address,
                    configureExtras: record => record.SetEntry(new UdpEntry(refreshed.Port)));
                TaskCompletionSource<PingMsg> proofRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _msgSender.SendMsg(Arg.Any<PingMsg>()).Returns(call =>
                {
                    PingMsg ping = call.Arg<PingMsg>();
                    byte[] buffer = _receiverSerializationManager.SerializeToArray(ping);
                    _ = _receiverSerializationManager.Deserialize<PingMsg>(buffer);
                    if (!ping.FarAddress!.Equals(original))
                    {
                        proofRequest.TrySetResult(ping);
                        return Task.FromResult(true);
                    }
                    return SentAfter(Reply(ping, original));
                });

                operation = _adapter.Ping(_receiver, cancellation.Token);
                await Task.WhenAny(operation, proofRequest.Task).WaitAsync(token);
                if (change == "same")
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(await operation.WaitAsync(token), Is.True);
                        Assert.That(Stored().Port, Is.EqualTo(30304));
                        Assert.That(proofRequest.Task.IsCompleted, Is.False);
                    }
                    return;
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(Stored().DiscoveryAddress, Is.EqualTo(original));
                    Assert.That(proofRequest.Task.IsCompleted, Is.True);
                }
                PingMsg outgoing = await proofRequest.Task;
                if (change == "cancel")
                {
                    await cancellation.CancelAsync();
                    Assert.That(async () => await operation, Throws.InstanceOf<OperationCanceledException>());
                    await Reply(outgoing, refreshed);
                    Assert.That(Stored().DiscoveryAddress, Is.EqualTo(original));
                    return;
                }

                await Reply(outgoing, new IPEndPoint(refreshed.Address, refreshed.Port + 1));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(Stored().DiscoveryAddress, Is.EqualTo(original));
                    Assert.That(operation.IsCompleted, Is.False);
                }
                await Reply(outgoing, refreshed);
                Assert.That(await operation.WaitAsync(token), Is.True);
                Node stored = Stored();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(stored.DiscoveryAddress, Is.EqualTo(refreshed));
                    Assert.That(stored.Port, Is.EqualTo(30304));
                    Assert.That(stored.Enr!.EnrSequence, Is.EqualTo(2));
                    Assert.That(_adapter.GetSession(stored).HasEndpointBond(refreshed), Is.True);
                }

                Task Reply(PingMsg ping, IPEndPoint source) => _adapter.OnIncomingMsg(
                    new PongMsg(TestItem.PublicKeyB, _timestamper.UnixTime.SecondsLong + 1, ping.Mdc!.Value, 2) { FarAddress = source, RecipientAddress = OwnAddress(ping) });

                Node Stored()
                {
                    Assert.That(_routingTable.TryGet(TestItem.PublicKeyB.Hash.ValueHash256, out Node? stored), Is.True);
                    return stored!;
                }
            }
            finally
            {
                await cancellation.CancelAsync();
                if (operation is not null) await ((Task)operation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Cold_lookup_budget_does_not_wait_for_the_enr_refresh(CancellationToken token)
        {
            ManualTimeProvider clock = new();
            DiscoveryConfig config = new() { MaxOutgoingMessagePerSecond = int.MaxValue };
            Channel<(DiscoveryMsg Message, TaskCompletionSource Sent)> requests = Channel.CreateUnbounded<(DiscoveryMsg, TaskCompletionSource)>();
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(checked((int)config.PingTimeout), requestClock: clock, discoveryConfig: config);
            _msgSender.SendMsg(Arg.Any<DiscoveryMsg>()).Returns(call =>
            {
                TaskCompletionSource sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
                requests.Writer.TryWrite((call.Arg<DiscoveryMsg>(), sent));
                return SentAfter(sent.Task);
            });
            Task<Node[]?> lookup = _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, token);

            (DiscoveryMsg message, TaskCompletionSource pingSent) = await requests.Reader.ReadAsync(token);
            Assert.That(message, Is.TypeOf<PingMsg>());
            // The response timeout starts once the send completes.
            Task timeoutCreated = clock.NextTimerCreated;
            pingSent.SetResult();
            await timeoutCreated.WaitAsync(token);
            Task waitCreated = clock.NextTimerCreated;
            clock.Advance(TimeSpan.FromMilliseconds(990));
            // The pong advertises ENR sequence 2, which starts the ENR refresh.
            await AnswerPing(this, (PingMsg)message);
            await waitCreated.WaitAsync(token);
            clock.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(500));

            // The refresh bonds again before its ENRREQUEST. Its ping is never sent, so it adds no timer, and FINDNODE does not wait for it.
            DiscoveryMsg find;
            TaskCompletionSource findSent;
            while (true)
            {
                (find, findSent) = await requests.Reader.ReadAsync(token);
                if (find is FindNodeMsg) break;
                Assert.That(find, Is.TypeOf<PingMsg>());
            }

            clock.Advance(TimeSpan.FromMilliseconds(490));
            NeighborsMsg response = new(_testNode.DiscoveryAddress, _timestamper.UnixTime.SecondsLong + 20,
                Enumerable.Repeat(new Node(TestItem.PublicKeyD, "192.168.1.3", 30303), 16).ToArray());
            response = AddReceiverFarAddress(response);
            response.FarAddress = find.FarAddress;
            await _adapter.OnIncomingMsg(response);
            findSent.SetResult();
            Assert.That(await lookup.WaitAsync(token), Has.Length.EqualTo(16));
            TimeSpan elapsed = clock.GetElapsedTime(0, clock.GetTimestamp());
            TimeSpan hardLimit = DiscoveryKademliaConfigFactory.Create(_testNode, [], config).LookupFindNeighbourHardTimeout;
            long[] dueTimes = [config.PingTimeout, config.BondWaitTime, config.SendNodeTimeout];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(clock.DueTimes.Select(due => due.TotalMilliseconds), Is.EqualTo(dueTimes));
                Assert.That(elapsed.TotalMilliseconds, Is.EqualTo(1980));
                Assert.That(hardLimit.TotalMilliseconds, Is.EqualTo(8250));
                Assert.That(hardLimit, Is.GreaterThan(elapsed));
            }
        }

        private static async Task AnswerPing(KademliaAdapterTests harness, PingMsg ping)
        {
            _ = harness._receiverSerializationManager.SerializeToArray(ping);
            PongMsg pong = new(TestItem.PublicKeyB, harness._timestamper.UnixTime.SecondsLong + 20, ping.Mdc!.Value, 2)
            {
                FarAddress = ping.FarAddress,
                RecipientAddress = harness.OwnAddress(ping)
            };
            await harness._adapter.OnIncomingMsg(pong);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Signed_private_enr_refresh_preserves_explicit_role(
            [Values("static", "trusted", "bootnode", "ordinary")] string role,
            [Values] bool inboundPing,
            CancellationToken token)
        {
            await _adapter.DisposeAsync();
            _kademliaConfig.CurrentNodeId = new Node(TestItem.PublicKeyA, "8.8.8.8", 30303);
            _ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(new ValueTask<IIPResolver.NethermindIp>(
                new IIPResolver.NethermindIp(IPAddress.Any, IPAddress.Parse("8.8.8.8"))));
            _receiver.IsStatic = role == "static";
            _receiver.IsTrusted = role == "trusted";
            _receiver.IsBootnode = role == "bootnode";
            _routingTable.TryGet(_receiver.Id.Hash.ValueHash256, out _).Returns(call =>
            {
                call[1] = _receiver;
                return true;
            });
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs);
            Node? refreshed = null;
            _kademliaMessageReceiver.When(receiver => receiver.AddOrRefresh(Arg.Any<Node>()))
                .Do(call => refreshed = call.Arg<Node>());
            ConfigureRemoteEnrRefresh(2, 2, tcpPort: 30304, ipAddress: IPAddress.Parse("192.168.1.2"));

            if (inboundPing)
            {
                PingMsg ping = new(_receiver.Id, _timestamper.UnixTime.SecondsLong + 20,
                    _receiver.DiscoveryAddress, _testNode.DiscoveryAddress, TestItem.KeccakA.Bytes.ToArray())
                { EnrSequence = 2 };
                ping = AddReceiverFarAddress(ping);
                ping.FarAddress = _receiver.DiscoveryAddress;
                await _adapter.OnIncomingMsg(ping);
            }
            else Assert.That(await _adapter.Ping(_receiver, token), Is.True);
            if (role == "ordinary")
            {
                Assert.That(refreshed, Is.Null);
                return;
            }

            Assert.That(refreshed, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(refreshed!.Port, Is.EqualTo(30304));
                Assert.That(refreshed.IsStatic, Is.EqualTo(role == "static"));
                Assert.That(refreshed.IsTrusted, Is.EqualTo(role == "trusted"));
                Assert.That(refreshed.IsBootnode, Is.EqualTo(role == "bootnode"));
            }


        }

        [Test]
        [CancelAfter(10000)]
        public async Task Replayed_response_cannot_replace_or_persist_requested_peer(
            [Values(MsgType.Neighbors, MsgType.EnrResponse)] MsgType responseType, CancellationToken token)
        {
            await using NodeHealthTracker<PublicKey, Node, ValueHash256> health = await UseRealRouting(this);
            TaskCompletionSource<DiscoveryMsg> sent = CaptureRequest(this);
            Task request = responseType == MsgType.Neighbors
                ? _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, token)
                : _adapter.SendEnrRequest(_receiver, token);
            DiscoveryMsg outgoing = await sent.Task.WaitAsync(token);
            await DeliverWireResponses(this, outgoing, new(IPAddress.Parse("192.168.1.9"), 30304));

            Assert.That(_routingTable.TryGet(_receiver.Id.Hash.ValueHash256, out Node? stored), Is.True);
            using MemDb db = new();
            NetworkStorage storage = new(db, LimboLogs.Instance);
            DiscoveryPersistenceManager persistence = new(storage, _nodeStatsManager, _adapter,
                _kademliaMessageReceiver, new DiscoveryConfig(), LimboLogs.Instance,
                OwnPolicy(new PeerAddressPolicy(_ipResolver, new LocalAddressSource(LimboLogs.Instance, () => []))));
            persistence.CommitLiveNodes();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(stored!.DiscoveryAddress, Is.EqualTo(new IPEndPoint(IPAddress.Parse("192.168.1.2"), 30303)));
                Assert.That(DiscoveryLiveness.IsRecent(stored), Is.False);
                Assert.That(stored.ValidatedProtocol, Is.Null);
                Assert.That(request.IsCompleted, Is.False);
                Assert.That(storage.GetPersistedNodes(), Is.Empty);
            }

            await DeliverWireResponses(this, outgoing, _receiver.DiscoveryAddress);
            await request.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_routingTable.TryGet(_receiver.Id.Hash.ValueHash256, out stored), Is.True);
                Assert.That(DiscoveryLiveness.IsRecent(stored!), Is.True);
            }
            persistence.CommitLiveNodes();
            Assert.That(storage.GetPersistedNodes().Select(node => node.NodeId), Is.EqualTo(new[] { TestItem.PublicKeyB }));


        }

        [Test]
        [CancelAfter(10000)]
        public async Task Neighbors_from_requested_ip_complete_even_when_nat_changes_port(
            [Values] bool changedPort, [Values] bool mappedAddress, CancellationToken token)
        {
            await using NodeHealthTracker<PublicKey, Node, ValueHash256> health = await UseRealRouting(this);
            TaskCompletionSource<DiscoveryMsg> sent = CaptureRequest(this);
            Task<Node[]?> request = _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, token);
            DiscoveryMsg outgoing = await sent.Task.WaitAsync(token);
            IPAddress address = _receiver.DiscoveryAddress.Address;
            IPEndPoint source = new(mappedAddress ? address.MapToIPv6() : address, changedPort ? 30304 : 30303);
            await DeliverWireResponses(this, outgoing, source);
            Node[]? nodes = await request.WaitAsync(token);
            Assert.That(nodes, Has.Length.EqualTo(16));
            Node? stored;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(nodes!.Select(node => node.Id), Is.EqualTo(TestItem.PublicKeys.Take(16)));
                Assert.That(_routingTable.TryGet(_receiver.Id.Hash.ValueHash256, out stored), Is.True);
            }
            using MemDb db = new();
            NetworkStorage storage = new(db, LimboLogs.Instance);
            DiscoveryPersistenceManager persistence = new(storage, _nodeStatsManager, _adapter,
                _kademliaMessageReceiver, new DiscoveryConfig(), LimboLogs.Instance,
                OwnPolicy(new PeerAddressPolicy(_ipResolver, new LocalAddressSource(LimboLogs.Instance, () => []))));
            persistence.CommitLiveNodes();
            NetworkNode persisted = storage.GetPersistedNodes().Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(stored!.DiscoveryAddress, Is.EqualTo(_receiver.DiscoveryAddress));
                Assert.That(DiscoveryLiveness.IsRecent(stored), Is.True);
                Assert.That(persisted.Host, Is.EqualTo(address.ToString()));
                Assert.That(persisted.DiscoveryPort, Is.EqualTo(30303));
            }


        }

        [Test]
        [CancelAfter(10000)]
        public async Task Pong_from_requested_ip_keeps_requested_endpoint_and_proves_liveness_only_from_the_pinged_port(
            [Values] bool changedPort, CancellationToken token)
        {
            await using NodeHealthTracker<PublicKey, Node, ValueHash256> health = await UseRealRouting(this, bonded: false);
            TaskCompletionSource<DiscoveryMsg> sent = CaptureRequest(this);
            Task<bool> request = _adapter.Ping(_receiver, token);
            PingMsg ping = (PingMsg)await sent.Task.WaitAsync(token);
            _ = _receiverSerializationManager.SerializeToArray(ping);
            PongMsg pong = new(TestItem.PublicKeyB, _timestamper.UnixTime.SecondsLong + 20, ping.Mdc!.Value)
            {
                FarAddress = new IPEndPoint(_receiver.DiscoveryAddress.Address, changedPort ? 30304 : 30303),
                RecipientAddress = OwnAddress(ping)
            };
            await _adapter.OnIncomingMsg(pong);
            bool bonded = await request.WaitAsync(token);
            Assert.That(_routingTable.TryGet(_receiver.Id.Hash.ValueHash256, out Node? stored), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bonded, Is.EqualTo(!changedPort));
                Assert.That(stored!.DiscoveryAddress, Is.EqualTo(_receiver.DiscoveryAddress));
                Assert.That(DiscoveryLiveness.IsRecent(stored), Is.EqualTo(!changedPort));
            }
        }

        /// <remarks>A startup flood costing about 250 fresh signed PINGs per second can defer probes;
        /// temporary neutral rows stop reserving persistence capacity after a later answered request.</remarks>
        [Test]
        [CancelAfter(20000)]
        public async Task Postload_answer_releases_neutral_persistence_at_the_next_tick(
            [Values("Matched", "WrongEndpoint", "NotSent", "LoadEra")] string responseKind, CancellationToken token)
        {
            await using NodeHealthTracker<PublicKey, Node, ValueHash256> health = await UseRealRouting(this);
            DiscoveryLiveness.Mark(_receiver);
            using MemDb db = new();
            DiscoveryPersistenceManagerTests.ObservedStorage storage = new(new NetworkStorage(db, LimboLogs.Instance));
            NetworkNode[] rows = DiscoveryPersistenceManagerTests.CreateRows(1);
            storage.UpdateNodes(rows);
            storage.Commit();
            IKademliaMessageSender<PublicKey, Node> loadSender = Substitute.For<IKademliaMessageSender<PublicKey, Node>>();
            TaskCompletionSource loadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);
            loadSender.Ping(Arg.Any<Node>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                loadStarted.TrySetResult();
                await releaseLoad.Task.WaitAsync(call.Arg<CancellationToken>());
                throw new KademliaRequestNotSentException();
            });
            ManualTimeProvider clock = new();
            DiscoveryPersistenceManager manager = new(storage, _nodeStatsManager, loadSender,
                _kademliaMessageReceiver, new DiscoveryConfig { Concurrency = 3 }, LimboLogs.Instance,
                OwnPolicy(new PeerAddressPolicy(_ipResolver, new LocalAddressSource(LimboLogs.Instance, () => []))))
            {
                PersistenceTimeProvider = clock,
                RequestActivity = ((KademliaAdapter)_adapter).RequestActivity
            };
            TaskCompletionSource<DiscoveryMsg> sent = CaptureRequest(this);
            using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            using CancellationTokenSource requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task<Node[]?>? request = null;
            DiscoveryMsg? outgoing = null;
            if (responseKind != "LoadEra") releaseLoad.SetResult();
            Task load = manager.LoadPersistedNodes(token);
            if (responseKind == "LoadEra")
            {
                await loadStarted.Task.WaitAsync(token);
                request = _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, requestLifetime.Token);
                outgoing = await sent.Task.WaitAsync(token);
                releaseLoad.SetResult();
            }
            await load;
            storage.DrainCommits();
            Task persistence = manager.RunDiscoveryPersistenceCommit(lifetime.Token);
            try
            {
                await clock.TimerCreated.WaitAsync(token);
                clock.AdvanceAndFireTimer(TimeSpan.FromSeconds(180));
                await storage.NextCommit(token);
                Assert.That(storage.GetPersistedNodes().Select(node => node.NodeId),
                    Is.EquivalentTo(rows.Select(node => node.NodeId)), "Cached proof is not a new answered request.");
                if (responseKind == "NotSent")
                {
                    _msgSender.SendMsg(Arg.Any<DiscoveryMsg>()).Returns(_ =>
                        Task.FromException<bool>(new KademliaRequestNotSentException()));
                    await Assert.ThrowsAsync<KademliaRequestNotSentException>(() =>
                        _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, requestLifetime.Token));
                }
                else
                {
                    request ??= _adapter.FindNeighbours(_receiver, TestItem.PublicKeyC, requestLifetime.Token);
                    outgoing ??= await sent.Task.WaitAsync(token);
                    IPEndPoint endpoint = responseKind == "WrongEndpoint"
                        ? new IPEndPoint(IPAddress.Parse("192.168.1.99"), 30303) : _receiver.DiscoveryAddress;
                    await DeliverWireResponses(this, outgoing, endpoint);
                    if (responseKind == "WrongEndpoint")
                    {
                        await requestLifetime.CancelAsync();
                        await Assert.ThrowsAsync<OperationCanceledException>(async () => await request);
                    }
                    else await request.WaitAsync(token);
                }
                clock.AdvanceAndFireTimer(TimeSpan.FromSeconds(180));
                await storage.NextCommit(token);
                PublicKey[] expected = responseKind == "Matched" ? [_receiver.Id] : rows.Select(node => node.NodeId).ToArray();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(storage.GetPersistedNodes().Select(node => node.NodeId), Is.EquivalentTo(expected));
                    Assert.That(storage.PersistedNodesCount, Is.EqualTo(expected.Length));
                }
            }
            finally
            {
                await requestLifetime.CancelAsync();
                await lifetime.CancelAsync();
                await persistence.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (request is not null) await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        internal static async Task<NodeHealthTracker<PublicKey, Node, ValueHash256>> UseRealRouting(KademliaAdapterTests harness, int requestTimeoutMs = FailsafeRequestTimeoutMs, bool bonded = true)
        {
            await harness._adapter.DisposeAsync();
            harness._kademliaConfig = DiscoveryKademliaConfigFactory.Create(harness._testNode, [], new DiscoveryConfig());
            FromKeyNodeHashProvider<PublicKey, Node, ValueHash256> hashes = new(new PublicKeyKeyOperator());
            harness._routingTable = new KBucketTree<Node, ValueHash256>(harness._kademliaConfig, hashes, ValueHash256KademliaDistance.Instance);
            harness._routingTable.TryAddOrRefresh(harness._testNode.Id.Hash.ValueHash256, harness._testNode, out _);
            harness._routingTable.TryAddOrRefresh(harness._receiver.Id.Hash.ValueHash256, harness._receiver, out _);
            harness._kademliaMessageReceiver.GetAllAtDistance(0).Returns([harness._testNode]);
            harness._kademliaMessageReceiver.IterateNodes().Returns(_ => harness._routingTable.IterateBuckets().SelectMany(bucket => bucket.Nodes));
            harness._adapter = harness.CreateAdapter(requestTimeoutMs);
            NodeHealthTracker<PublicKey, Node, ValueHash256> health = new(harness._kademliaConfig, (IHealthRoutingTable<Node, ValueHash256>)harness._routingTable, hashes, harness._adapter);
            harness._nodeHealthTracker = health;
            if (bonded) harness._adapter.GetSession(harness._receiver).OnPongReceived(harness._receiver.DiscoveryAddress);
            harness._adapter.GetSession(harness._receiver).OnPingReceived(harness._receiver.DiscoveryAddress);
            return health;
        }

        private static TaskCompletionSource<DiscoveryMsg> CaptureRequest(KademliaAdapterTests harness)
        {
            TaskCompletionSource<DiscoveryMsg> sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
            harness._msgSender.SendMsg(Arg.Any<DiscoveryMsg>()).Returns(call =>
            {
                DiscoveryMsg message = call.Arg<DiscoveryMsg>();
                if (message is EnrRequestMsg enrRequest) enrRequest.Hash = TestItem.KeccakA.ValueHash256;
                sent.TrySetResult(message);
                return Task.FromResult(true);
            });
            return sent;
        }

        private static async Task DeliverWireResponses(KademliaAdapterTests harness, DiscoveryMsg request, IPEndPoint source)
        {
            DiscoveryMsg[] messages = CreateWireResponses(harness, request);
            DiscoveryMsg[] decoded = new DiscoveryMsg[messages.Length];
            for (int i = 0; i < messages.Length; i++)
            {
                byte[] buffer = messages[i] is NeighborsMsg neighbors
                    ? harness._receiverSerializationManager.SerializeToArray(neighbors)
                    : harness._receiverSerializationManager.SerializeToArray((EnrResponseMsg)messages[i]);
                Assert.That(buffer.Length, Is.LessThanOrEqualTo(DiscoveryConnectionsPool.MaxPacketSize));
                decoded[i] = messages[i] is NeighborsMsg
                    ? harness._receiverSerializationManager.Deserialize<NeighborsMsg>(buffer)
                    : harness._receiverSerializationManager.Deserialize<EnrResponseMsg>(buffer);
                decoded[i].FarAddress = source;
            }
            foreach (DiscoveryMsg message in decoded) await harness._adapter.OnIncomingMsg(message);
        }

        private static DiscoveryMsg[] CreateWireResponses(KademliaAdapterTests harness, DiscoveryMsg request)
        {
            if (request is FindNodeMsg)
            {
                Node[] nodes = TestItem.PublicKeys.Take(16)
                    .Select((key, index) => new Node(key, $"192.168.1.{index + 3}", 30303)).ToArray();
                return
                [
                    new NeighborsMsg(harness._testNode.DiscoveryAddress, harness._timestamper.UnixTime.SecondsLong + 20,
                        new ArraySegment<Node>(nodes, 0, 12)),
                    new NeighborsMsg(harness._testNode.DiscoveryAddress, harness._timestamper.UnixTime.SecondsLong + 20,
                        new ArraySegment<Node>(nodes, 12, 4))
                ];
            }

            return
            [
                new EnrResponseMsg(harness._testNode.DiscoveryAddress,
                    TestEnrBuilder.BuildSigned(TestItem.PrivateKeyB, IPAddress.Parse("192.168.1.2"), tcpPort: 30303, udpPort: 30303),
                    new Hash256(((EnrRequestMsg)request).Hash!.Value))
            ];
        }
    }
}
