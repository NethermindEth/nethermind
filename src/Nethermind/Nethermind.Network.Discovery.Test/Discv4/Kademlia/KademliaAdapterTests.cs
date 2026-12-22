// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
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
            Action<PingMsg>? onWirePing = null) =>
            _msgSender
                .SendMsg(Arg.Any<PingMsg>())
                .Returns(ci => SentAfter(_adapter.OnIncomingMsg(CreatePong((PingMsg)ci[0]!, pongFarAddress, pongEnrSequence, onWirePing))));

        private PongMsg CreatePong(
            PingMsg sent,
            IPEndPoint? pongFarAddress = null,
            ulong? pongEnrSequence = null,
            Action<PingMsg>? onWirePing = null)
        {
            byte[] buffer = _receiverSerializationManager.SerializeToArray(sent);
            PingMsg msg = _receiverSerializationManager.Deserialize<PingMsg>(buffer);
            onWirePing?.Invoke(msg);
            PongMsg pong = new(
                msg.FarPublicKey!,
                _timestamper.UnixTime.SecondsLong + 1,
                sent.Mdc!.Value,
                pongEnrSequence);
            pong.FarAddress = pongFarAddress ?? sent.FarAddress;
            return pong;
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
            _nodeStatsManager.GetOrAdd(Arg.Any<Node>()).Returns(Substitute.For<INodeStats>());

            _adapter = CreateAdapter(FailsafeRequestTimeoutMs);
        }

        private KademliaAdapter CreateAdapter(int requestTimeoutMs, NetworkListenerState? listenerState = null, int bondWaitTime = 1, IEcdsa? ecdsa = null, int maxOutgoingMessagePerSecond = 500)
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
                new DiscoveryConfig
                {
                    EnrTimeout = requestTimeoutMs,
                    PingTimeout = requestTimeoutMs,
                    SendNodeTimeout = requestTimeoutMs,
                    BondWaitTime = bondWaitTime,
                    MaxOutgoingMessagePerSecond = maxOutgoingMessagePerSecond,
                },
                _kademliaConfig,
                _nodeRecordProvider,
                _ipResolver,
                _nodeStatsManager,
                _timestamper,
                Substitute.For<IProcessExitSource>(),
                ecdsa ?? new Ecdsa(),
                _logManager,
                listenerState)
            {
                MsgSender = _msgSender,
            };
        }

        private async Task UseExpiringRequestTimeouts()
        {
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs);
        }

        [Test]
        public async Task GetSession_should_return_single_session_for_concurrent_calls()
        {
            Node[] nodes = Enumerable.Repeat(_receiver, 128).ToArray();

            NodeSession[] sessions = await Task.WhenAll(nodes.Select(node => Task.Run(() => _adapter.GetSession(node))));

            Assert.That(sessions.All(session => ReferenceEquals(session, sessions[0])), Is.True);
            _nodeStatsManager.Received(1).GetOrAdd(Arg.Is<Node>(node => node.Id == _receiver.Id));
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
            // Only the bonding pong's liveness record; the outbound publish gate consumes the carried
            // verdict instead of recording liveness again.
            _nodeHealthTracker.Received(1).OnIncomingMessageFrom(Arg.Is<Node>(added =>
                ReferenceEquals(added.Enr, knownRecord) &&
                added.IsVerifiedEnr(knownRecord) &&
                added.HighestObservedEnrSequence == knownRecord.EnrSequence));
            _routingTable.Received().TryGet(Arg.Is<ValueHash256>(hash => hash == knownNode.Id.Hash), out _);
            _kademliaMessageReceiver.DidNotReceive().GetAllAtDistance(Arg.Any<int>());
            await _msgSender.DidNotReceive().SendMsg(Arg.Any<EnrRequestMsg>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_does_not_record_liveness_again_after_enr_refresh(CancellationToken token)
        {
            TaskCompletionSource enrRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseEnr = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ConfigureBondCallback(pongEnrSequence: 2UL);
            NodeRecord remoteRecord = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyB,
                IPAddress.Parse("192.168.1.2"),
                tcpPort: 30304,
                udpPort: 30303,
                enrSequence: 2);
            _msgSender
                .SendMsg(Arg.Any<EnrRequestMsg>())
                .Returns(async callInfo =>
                {
                    enrRequested.TrySetResult();
                    await releaseEnr.Task;
                    EnrRequestMsg sent = callInfo.Arg<EnrRequestMsg>();
                    sent.Hash = TestItem.KeccakA.ValueHash256;
                    EnrResponseMsg response = AddReceiverFarAddress(new EnrResponseMsg(
                        _receiver.Address,
                        remoteRecord,
                        new Hash256(TestItem.KeccakA.ValueHash256)));
                    await _adapter.OnIncomingMsg(response);
                    return true;
                });

            Task<bool> ping = _adapter.Ping(_receiver, token);
            await enrRequested.Task.WaitAsync(token);
            // The bonding pongs were already recorded on receipt. Forget them so the assertions below
            // only observe what the ENR wait and the publish gate add.
            _nodeHealthTracker.ClearReceivedCalls();
            releaseEnr.TrySetResult();

            Assert.That(await ping, Is.True);
            // The parked ENR response receipt is the only legitimate recording after the wait.
            // A gate replaying the pong's liveness would record a second time.
            _nodeHealthTracker.Received(1).OnIncomingMessageFrom(Arg.Is<Node>(node => node.Id.Equals(_receiver.Id)));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_publishes_candidate_from_pong_time_verdict_despite_later_rejection(CancellationToken token)
        {
            _nodeHealthTracker.OnIncomingMessageFrom(Arg.Any<Node>()).Returns(BucketAddResult.Added, BucketAddResult.Rejected);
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

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
            Assert.That(await _adapter.Ping(knownNode, token), Is.True);
#pragma warning restore NUnit2045
            Assert.That((await ReadPeerCandidate(token)).Id, Is.EqualTo(knownNode.Id));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_does_not_publish_when_pong_time_verdict_is_rejected(CancellationToken token)
        {
            _nodeHealthTracker.OnIncomingMessageFrom(Arg.Any<Node>()).Returns(BucketAddResult.Rejected);
            _ = ConfigureRemoteEnrRefresh(2, 2, tcpPort: 30304);

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);
            await AssertNoPeerCandidate(token);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Ping_gates_on_its_own_pong_verdict_despite_a_second_bond_during_the_enr_wait(
            [Values] bool firstBondAdmitted,
            CancellationToken token)
        {
            // The first bond's waiter is parked in the ENR refresh; a second bond to the same peer completes
            // before that waiter reaches the publish gate. The gate must consume the verdict carried by the
            // first ping's matched pong, never the peer's newer one.
            TaskCompletionSource enrRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseEnr = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int bondCount = 0;
            _msgSender
                .SendMsg(Arg.Any<PingMsg>())
                .Returns(async callInfo =>
                {
                    PingMsg sent = callInfo.Arg<PingMsg>();
                    byte[] buffer = _receiverSerializationManager.SerializeToArray(sent);
                    PingMsg msg = _receiverSerializationManager.Deserialize<PingMsg>(buffer);
                    PublicKey farPublicKey = msg.FarPublicKey
                        ?? throw new InvalidOperationException("The serialized ping must carry the receiver's public key.");
                    ValueHash256 mdc = sent.Mdc
                        ?? throw new InvalidOperationException("Serialization must assign the ping's MDC.");
                    // Only the first bond advertises a newer ENR, so only it is parked in the refresh.
                    bool firstBond = Interlocked.Increment(ref bondCount) == 1;
                    PongMsg pong = new(
                        farPublicKey,
                        _timestamper.UnixTime.SecondsLong + 1,
                        mdc,
                        firstBond ? 2UL : null);
                    pong.FarAddress = sent.FarAddress;
                    await _adapter.OnIncomingMsg(pong);
                    return true;
                });

            // The first pong's verdict is the one the first waiter must consume; every later verdict,
            // including the second bond's, says the opposite.
            BucketAddResult firstVerdict = firstBondAdmitted ? BucketAddResult.Added : BucketAddResult.Rejected;
            BucketAddResult laterVerdict = firstBondAdmitted ? BucketAddResult.Rejected : BucketAddResult.Added;
            int trackerCalls = 0;
            _nodeHealthTracker
                .OnIncomingMessageFrom(Arg.Any<Node>())
                .Returns(_ => Interlocked.Increment(ref trackerCalls) == 1 ? firstVerdict : laterVerdict);

            NodeRecord remoteRecord = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyB,
                _receiver.Address.Address,
                tcpPort: _receiver.Port,
                udpPort: _receiver.DiscoveryPort,
                enrSequence: 2);
            _msgSender
                .SendMsg(Arg.Any<EnrRequestMsg>())
                .Returns(async callInfo =>
                {
                    enrRequested.TrySetResult();
                    await releaseEnr.Task;
                    EnrRequestMsg sent = callInfo.Arg<EnrRequestMsg>();
                    sent.Hash = TestItem.KeccakA.ValueHash256;
                    EnrResponseMsg response = AddReceiverFarAddress(new EnrResponseMsg(
                        _receiver.Address,
                        remoteRecord,
                        new Hash256(TestItem.KeccakA.ValueHash256)));
                    await _adapter.OnIncomingMsg(response);
                    return true;
                });

            Task<bool> firstPing = _adapter.Ping(_receiver, token);
            await enrRequested.Task.WaitAsync(token);

            // The second bond's own gate runs before this refresh completes, while the node carries no
            // verified record, so it publishes nothing either way.
            Assert.That(await _adapter.Ping(_receiver, token), Is.True);

            releaseEnr.TrySetResult();
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition with dependent state checks; preserve fail-fast ordering.
            Assert.That(await firstPing, Is.True);
            if (firstBondAdmitted)
            {
                Assert.That((await ReadPeerCandidate(token)).Id, Is.EqualTo(_receiver.Id));
            }

            await AssertNoPeerCandidate(token);
#pragma warning restore NUnit2045
        }

        [TearDown]
        public async Task TearDown() => await _adapter.DisposeAsync();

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
            IPEndPoint? responseEndpoint = null)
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
                        advertisedSequence);
                    pong.FarAddress = sent.FarAddress;
                    return SentAfter(_adapter.OnIncomingMsg(pong));
                });

            _msgSender
                .SendMsg(Arg.Any<EnrRequestMsg>())
                .Returns(ci =>
                {
                    EnrRequestMsg sent = (EnrRequestMsg)ci[0]!;
                    ValueHash256 requestHash = TestItem.KeccakA.ValueHash256;
                    sent.Hash = requestHash;
                    EnrResponseMsg response = AddReceiverFarAddress(new EnrResponseMsg(responseEndpoint ?? _receiver.Address, remoteRecord, new Hash256(requestHash)));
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

            Assert.That(result, Is.True);
            await _msgSender.Received(1).SendMsg(Arg.Is<PingMsg>(m =>
                m.FarAddress!.Equals(_receiver.Address)));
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
                await Assert.ThrowsAsync<TimeoutException>(async () => await _adapter.Ping(_receiver, token));
            }
            else
            {
                Assert.That(await _adapter.Ping(_receiver, token), Is.True);
            }

            using (Assert.EnterMultipleScope())
            {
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
            _ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(
                new ValueTask<IIPResolver.NethermindIp>(new IIPResolver.NethermindIp(IPAddress.IPv6Any, firstAddress)),
                new ValueTask<IIPResolver.NethermindIp>(new IIPResolver.NethermindIp(IPAddress.IPv6Any, secondAddress)));
            _receiver = new Node(TestItem.PublicKeyB, "2001:db8::2", 30303);
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs, listenerState);
            List<IPEndPoint> sourceAddresses = [];
            ConfigureBondCallback(onWirePing: ping => sourceAddresses.Add(ping.SourceAddress!));

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
            Assert.That(await _adapter.Ping(_receiver, token), Is.True);
#pragma warning restore NUnit2045

            Assert.That(sourceAddresses, Is.EqualTo(new[]
            {
                new IPEndPoint(firstAddress, _kademliaConfig.CurrentNodeId.DiscoveryPort),
                new IPEndPoint(secondAddress, _kademliaConfig.CurrentNodeId.DiscoveryPort)
            }));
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
            IPAddress ipv6 = IPAddress.Parse("2001:db8::2");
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
                ipAddress: IPAddress.Parse("2001:db8::2"));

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
                    FarAddress = sent.FarAddress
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
        }

        [Test]
        public void Pong_handler_should_wait_for_pong_from_pinged_endpoint_after_one_from_elsewhere()
        {
            PingMsg ping = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _kademliaConfig.CurrentNodeId.Address)
            {
                Mdc = TestItem.KeccakA.ValueHash256
            };
            PongMsgHandler handler = new(ping);

            PongMsg Pong(IPEndPoint from) => new(from, _timestamper.UnixTime.SecondsLong + 20, TestItem.KeccakA.ValueHash256);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(handler.Handle(Pong(new IPEndPoint(_receiver.Address.Address, _receiver.Address.Port + 1))), Is.False);
                Assert.That(handler.Handle(Pong(_receiver.Address)), Is.True);
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Pong_should_not_complete_another_pending_bond_when_the_matched_one_expires(CancellationToken token)
        {
            await UseExpiringRequestTimeouts();
            ValueHash256 sharedMdc = TestItem.KeccakA.ValueHash256;
            using CancellationTokenSource firstPingCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            TaskCompletionSource firstPingRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseFirstSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int pingCount = 0;
            _msgSender.SendMsg(Arg.Any<PingMsg>()).Returns(async callInfo =>
            {
                PingMsg sent = callInfo.Arg<PingMsg>();
                // Concurrent same-endpoint bonds can carry the same ping hash; hold the first pending
                // so both are registered when the second one's pong is dispatched.
                sent.Mdc = sharedMdc;
                if (Interlocked.Increment(ref pingCount) == 1)
                {
                    firstPingRegistered.TrySetResult();
                    await releaseFirstSend.Task;
                    return true;
                }

                PongMsg pong = new(_receiver.Id, _timestamper.UnixTime.SecondsLong + 1, sharedMdc)
                {
                    FarAddress = sent.FarAddress
                };
                await _adapter.OnIncomingMsg(pong);
                return true;
            });

            // Expire the first bond's waiter while the pong is being dispatched: the pong must complete
            // only the handler it was matched against, never a concurrently registered bond left without
            // a verdict, so the second bond's own pong (which never arrives) cannot be forged by this one.
            INodeStats nodeStats = Substitute.For<INodeStats>();
            _nodeStatsManager.GetOrAdd(Arg.Any<Node>()).Returns(nodeStats);
            nodeStats.When(stats => stats.AddNodeStatsEvent(NodeStatsEventType.DiscoveryPongIn))
                .Do(_ => firstPingCts.Cancel());

            Task<bool> firstPing = _adapter.Ping(_receiver, firstPingCts.Token);
            await firstPingRegistered.Task.WaitAsync(token);

#pragma warning disable NUnit2045 // The assertion depends on the pong dispatch triggered by the second send.
            Assert.That(await _adapter.Ping(_receiver, token), Is.False);
#pragma warning restore NUnit2045

            releaseFirstSend.TrySetResult();
            await Assert.CatchAsync<OperationCanceledException>(async () => await firstPing);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Cancelled_request_should_not_claim_the_reply_during_its_send(CancellationToken token)
        {
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(requestTimeoutMs: 1_000);

            ValueHash256 sharedMdc = TestItem.KeccakA.ValueHash256;
            using CancellationTokenSource firstPingCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            TaskCompletionSource firstSendEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseFirstSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int pingCount = 0;
            _msgSender.SendMsg(Arg.Any<PingMsg>()).Returns(async callInfo =>
            {
                PingMsg sent = callInfo.Arg<PingMsg>();
                sent.Mdc = sharedMdc;
                if (Interlocked.Increment(ref pingCount) == 1)
                {
                    firstSendEntered.TrySetResult();
                    await releaseFirstSend.Task;
                    return true;
                }

                PongMsg pong = new(_receiver.Id, _timestamper.UnixTime.SecondsLong + 1, sharedMdc)
                {
                    FarAddress = sent.FarAddress
                };
                await _adapter.OnIncomingMsg(pong);
                return true;
            });

            Task<bool> firstPing = _adapter.Ping(_receiver, firstPingCts.Token);
            await firstSendEntered.Task.WaitAsync(token);
            firstPingCts.Cancel();

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);

            releaseFirstSend.TrySetResult();
            await Assert.CatchAsync<OperationCanceledException>(async () => await firstPing);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Concurrent_identical_pongs_each_complete_a_pending_bond(CancellationToken token)
        {
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs);

            ValueHash256 sharedMdc = TestItem.KeccakA.ValueHash256;
            IPEndPoint[] farAddresses = new IPEndPoint[2];
            int sendCount = 0;
            TaskCompletionSource bothSendsRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _msgSender.SendMsg(Arg.Any<PingMsg>()).Returns(callInfo =>
            {
                PingMsg sent = callInfo.Arg<PingMsg>();
                sent.Mdc = sharedMdc;
                int index = Interlocked.Increment(ref sendCount) - 1;
                farAddresses[index] = sent.FarAddress
                    ?? throw new InvalidOperationException("A sent ping must carry its far address.");
                if (index == 1) bothSendsRegistered.TrySetResult();
                return Task.FromResult(true);
            });

            using CountdownEvent verdictsEntered = new(2);
            using ManualResetEventSlim releaseVerdicts = new(false);
            _nodeHealthTracker
                .OnIncomingMessageFrom(Arg.Any<Node>())
                .Returns(_ =>
                {
                    verdictsEntered.Signal();
                    releaseVerdicts.Wait();
                    return BucketAddResult.Added;
                });

            Task<bool> firstPing = _adapter.Ping(_receiver, token);
            Task<bool> secondPing = _adapter.Ping(_receiver, token);
            await bothSendsRegistered.Task.WaitAsync(token);

            Task firstDispatch = Task.Factory.StartNew(
                () => _adapter.OnIncomingMsg(CreatePong(sharedMdc, farAddresses[0])),
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
            Task secondDispatch = Task.Factory.StartNew(
                () => _adapter.OnIncomingMsg(CreatePong(sharedMdc, farAddresses[1])),
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
            try
            {
                Assert.That(verdictsEntered.Wait(TimeSpan.FromSeconds(5), token), Is.True);
            }
            finally
            {
                releaseVerdicts.Set();
            }

            await Task.WhenAll(firstDispatch, secondDispatch);
            Assert.That(await Task.WhenAll(firstPing, secondPing), Is.EqualTo(new[] { true, true }));

            PongMsg CreatePong(ValueHash256 mdc, IPEndPoint farAddress) => new(_receiver.Id, _timestamper.UnixTime.SecondsLong + 1, mdc)
            {
                FarAddress = farAddress
            };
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
        public async Task SendEnrRequest_identical_concurrent_requests_share_single_response(CancellationToken token)
        {
            ConfigureBondCallback();

            ValueHash256 requestHash = TestItem.KeccakA.ValueHash256;
            int sends = 0;
            _msgSender
                .When(x => x.SendMsg(Arg.Any<EnrRequestMsg>()))
                .Do(ci =>
                {
                    EnrRequestMsg sent = (EnrRequestMsg)ci[0]!;
                    sent.Hash = requestHash;
                    if (Interlocked.Increment(ref sends) == 2)
                    {
                        EnrResponseMsg response = AddReceiverFarAddress(new EnrResponseMsg(_receiver.Address, _selfNodeRecord, new Hash256(requestHash)));
                        Task.Run(() => _adapter.OnIncomingMsg(response));
                    }
                });

            Task<EnrResponseMsg?> first = _adapter.SendEnrRequest(_receiver, token);
            Task<EnrResponseMsg?> second = _adapter.SendEnrRequest(_receiver, token);
            EnrResponseMsg?[] results = await Task.WhenAll(first, second);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(sends, Is.EqualTo(2));
                Assert.That(results[0], Is.Not.Null);
                Assert.That(results[1], Is.Not.Null);
                _nodeHealthTracker.DidNotReceive().OnRequestFailed(Arg.Any<Node>());
            }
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
        public async Task Refreshed_record_keeps_the_bonded_endpoint(string enrAddress, int enrUdpPort, CancellationToken token)
        {
            // The bonded UDP port differs from the TCP port, so the checks below tell the two apart.
            _receiver = new Node(TestItem.PublicKeyB, "192.168.1.2", 30303, 30302);
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(
                2,
                2,
                tcpPort: 30304,
                ipAddress: IPAddress.Parse(enrAddress),
                configureExtras: record => record.SetEntry(new UdpEntry(enrUdpPort)),
                responseEndpoint: _receiver.DiscoveryAddress);

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);

            await _msgSender.Received(1).SendMsg(Arg.Any<EnrRequestMsg>());
            _kademliaMessageReceiver.Received(1).AddOrRefresh(Arg.Is<Node>(n =>
                HasNodeRecord(n, _receiver, remoteRecord) &&
                n.IsVerifiedEnr(n.Enr!) &&
                n.DiscoveryAddress.Equals(_receiver.DiscoveryAddress) &&
                n.Address.Equals(_receiver.Address)));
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
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs, listenerState);
            // A link-local source carries the interface scope; the record lists only the address bytes.
            _receiver = new Node(TestItem.PublicKeyB, new IPEndPoint(IPAddress.Parse("fe80::2%3"), 30303), 30302);
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(
                2,
                2,
                tcpPort: 30304,
                ipAddress: IPAddress.Parse("fe80::2"),
                configureExtras: record => record.SetEntry(new Udp6Entry(enrUdpPort)),
                responseEndpoint: _receiver.DiscoveryAddress);

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);

            _kademliaMessageReceiver.Received(1).AddOrRefresh(Arg.Is<Node>(n =>
                HasNodeRecord(n, _receiver, remoteRecord) &&
                n.DiscoveryAddress.Equals(_receiver.DiscoveryAddress) &&
                n.Address.Equals(new IPEndPoint(_receiver.Address.Address, expectedTcpPort))));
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
            _adapter = CreateAdapter(FailsafeRequestTimeoutMs, listenerState);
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
                responseEndpoint: _receiver.DiscoveryAddress);

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);

            _kademliaMessageReceiver.Received(1).AddOrRefresh(Arg.Is<Node>(n =>
                HasNodeRecord(n, _receiver, remoteRecord) &&
                n.DiscoveryAddress.Equals(_receiver.DiscoveryAddress) &&
                n.Address.Equals(_receiver.Address)));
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

            _nodeStatsManager.DidNotReceive().GetOrAdd(Arg.Any<Node>());
            _nodeHealthTracker.DidNotReceive().OnIncomingMessageFrom(Arg.Any<Node>());
        }

        [TestCase(NoResponseRequest.Ping)]
        [TestCase(NoResponseRequest.FindNeighbours)]
        [TestCase(NoResponseRequest.SendEnrRequest)]
        [CancelAfter(10000)]
        public async Task Request_timeout_should_return_no_response_and_record_failure_once(NoResponseRequest request, CancellationToken token)
        {
            await UseExpiringRequestTimeouts();
            if (request is not NoResponseRequest.Ping)
            {
                ConfigureBondCallback();
            }

            bool hasResponse = await HasResponse(request, token);

            Assert.That(hasResponse, Is.False);
            _nodeHealthTracker.Received(1).OnRequestFailed(Arg.Is<Node>(n => n.Id.Equals(_receiver.Id)));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task PingForRefresh_timeout_should_not_record_failure(CancellationToken token)
        {
            await UseExpiringRequestTimeouts();

            bool result = await _adapter.PingForRefresh(_receiver, token);

            Assert.That(result, Is.False);
            _nodeHealthTracker.DidNotReceive().OnRequestFailed(Arg.Any<Node>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Request_not_sent_should_not_record_failure([Values] NoResponseRequest request, CancellationToken token)
        {
            // 1 request per second: after the first ping, the next request waits about 1 s for a slot, past the 100 ms timeout.
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs, maxOutgoingMessagePerSecond: 2);
            Assert.That(await _adapter.Ping(_receiver, token), Is.False);
            _nodeHealthTracker.ClearReceivedCalls();
            _msgSender.ClearReceivedCalls();

            NodeSession session = _adapter.GetSession(_receiver);
            for (int i = 0; i < NodeSession.AuthenticatedRequestFailureLimit; i++) session.OnAuthenticatedRequestFailure();

            if (request is NoResponseRequest.Ping)
            {
                await Assert.ThrowsAsync<TimeoutException>(async () => await _adapter.Ping(_receiver, token));
            }
            else
            {
                Assert.That(await HasResponse(request, token), Is.False);
            }

            _nodeHealthTracker.DidNotReceive().OnRequestFailed(Arg.Any<Node>());
            Assert.That(session.NotTooManyFailure, Is.True);
            await _msgSender.DidNotReceive().SendMsg(Arg.Any<DiscoveryMsg>());
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Request_whose_send_fails_should_record_failure_without_waiting_for_the_timeout([Values] NoResponseRequest request, CancellationToken token)
        {
            // The 10 s request timeout is past the 5 s test limit, so the failure must count before the timeout.
            _msgSender.SendMsg(Arg.Any<DiscoveryMsg>()).Returns(false);
            NodeSession session = _adapter.GetSession(_receiver);
            // Skips the bond, so FINDNODE and ENRREQUEST are the requests whose send fails.
            session.OnPingReceived(_receiver.DiscoveryAddress);
            for (int i = 0; i < NodeSession.AuthenticatedRequestFailureLimit; i++) session.OnAuthenticatedRequestFailure();

            Assert.That(await HasResponse(request, token), Is.False);

            _nodeHealthTracker.Received(1).OnRequestFailed(Arg.Is<Node>(n => n.Id.Equals(_receiver.Id)));
            Assert.That(session.NotTooManyFailure, Is.EqualTo(request is NoResponseRequest.Ping));
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Refresh_should_remove_entry_whose_sends_always_fail(CancellationToken token)
        {
            _msgSender.SendMsg(Arg.Any<DiscoveryMsg>()).Returns(false);
            _routingTable.TryAddOrRefresh(Arg.Any<ValueHash256>(), Arg.Any<Node>(), out _).Returns(call =>
            {
                call[2] = _receiver;
                return BucketAddResult.Full;
            });
            TaskCompletionSource removed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _routingTable.When(x => x.Remove(Arg.Any<ValueHash256>())).Do(_ => removed.TrySetResult());
            await using NodeHealthTracker<PublicKey, Node, ValueHash256> tracker = new(
                _kademliaConfig,
                _routingTable,
                new FromKeyNodeHashProvider<PublicKey, Node, ValueHash256>(new PublicKeyKeyOperator()),
                _adapter);

            tracker.OnIncomingMessageFrom(new Node(TestItem.PublicKeyC, "192.168.1.3", 30303));

            await removed.Task.WaitAsync(token);
            _routingTable.Received(1).Remove(_receiver.Id.Hash.ValueHash256);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Request_not_sent_should_not_reserve_an_outbound_slot(CancellationToken token)
        {
            // 1 request per second: the requests after the first ping cannot get a slot within the 100 ms timeout.
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs, maxOutgoingMessagePerSecond: 2);
            Assert.That(await _adapter.Ping(_receiver, token), Is.False);
            for (int i = 0; i < 3; i++)
            {
                await Assert.ThrowsAsync<TimeoutException>(async () => await _adapter.Ping(_receiver, token));
            }

            _msgSender.ClearReceivedCalls();
            // The slot after the first ping is free now. A slot kept by an unsent request would push this ping past its timeout.
            await Task.Delay(TimeSpan.FromSeconds(1), token);

            Assert.That(await _adapter.Ping(_receiver, token), Is.False);
            await _msgSender.Received(1).SendMsg(Arg.Any<PingMsg>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task Request_queued_for_an_outbound_slot_should_get_the_full_timeout_after_the_send(CancellationToken token)
        {
            // 1 request per second: the second ping waits about 1 s for a slot. Its pong comes 0.8 s after the send:
            // later than 1.5 s after the call, but within 1.5 s of the send.
            await _adapter.DisposeAsync();
            _adapter = CreateAdapter(requestTimeoutMs: 1500, maxOutgoingMessagePerSecond: 2);
            int sentPings = 0;
            _msgSender
                .SendMsg(Arg.Any<PingMsg>())
                .Returns(ci =>
                {
                    PongMsg pong = CreatePong((PingMsg)ci[0]!);
                    TimeSpan pongDelay = Interlocked.Increment(ref sentPings) == 1 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(800);
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(pongDelay);
                        await _adapter.OnIncomingMsg(pong);
                    });
                    return Task.FromResult(true);
                });
            Assert.That(await _adapter.Ping(_receiver, token), Is.True);
            _nodeHealthTracker.ClearReceivedCalls();

            Assert.That(await _adapter.Ping(_receiver, token), Is.True);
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
        public async Task OnIncomingMsg_ping_should_use_advertised_tcp_port(CancellationToken token)
        {
            ConfigureBondCallback();
            IPEndPoint discoveryEndpoint = new(_receiver.Address.Address, 30304);
            PingMsg pingMsg = new(discoveryEndpoint, _timestamper.UnixTime.SecondsLong + 20, discoveryEndpoint, 30303, 0);
            pingMsg.FarAddress = discoveryEndpoint;
            pingMsg = AddReceiverFarAddress(pingMsg);

            await _adapter.OnIncomingMsg(pingMsg);

            _nodeHealthTracker.Received(1).OnIncomingMessageFrom(Arg.Is<Node>(n =>
                n.Id == _receiver.Id &&
                n.Port == 30303 &&
                n.DiscoveryPort == 30304));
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
        public async Task OnIncomingMsg_ping_flood_drops_pongs_instead_of_queueing_them_past_the_request_timeout(CancellationToken token)
        {
            // 1 response per second; a pong queued behind the first one would leave after the 100 ms ping timeout.
            _adapter = CreateAdapter(ExpiringRequestTimeoutMs, maxOutgoingMessagePerSecond: 2);
            ConfigureBondCallback();

            for (int i = 0; i < 20; i++)
            {
                PingMsg pingMsg = new(_receiver.Address, _timestamper.UnixTime.SecondsLong + 20, _kademliaConfig.CurrentNodeId.Address);
                pingMsg.FarAddress = _receiver.Address;
                pingMsg = AddReceiverFarAddress(pingMsg);
                _ = _adapter.OnIncomingMsg(pingMsg);
            }

            // Past the second response slot: a queued pong would have been sent by now.
            await Task.Delay(1500, token);
            await _msgSender.Received(1).SendMsg(Arg.Any<PongMsg>());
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

        [TestCase(BucketAddResult.Rejected, false)]
        [TestCase(BucketAddResult.Full, true)]
        [TestCase(BucketAddResult.Refreshed, true)]
        [TestCase(BucketAddResult.Added, true)]
        [CancelAfter(10000)]
        public async Task OnIncomingMsg_ping_should_drop_candidate_when_routing_table_rejects_it(
            BucketAddResult verdict,
            bool shouldPublish,
            CancellationToken token)
        {
            _nodeHealthTracker.OnIncomingMessageFrom(Arg.Any<Node>()).Returns(verdict);
            ConfigureBondCallback();
            IPEndPoint discoveryEndpoint = new(_receiver.Address.Address, 30304);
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

            if (shouldPublish)
            {
                Assert.That((await ReadPeerCandidate(token)).Id, Is.EqualTo(_receiver.Id));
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
                ipAddress: IPAddress.Parse("2001:db8::2"));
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
                Assert.That(RlpxDialPolicy.TryCreateAlternateDialNode(peerNode, true, out Node? alternate), Is.True);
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
            NodeRecord remoteRecord = ConfigureRemoteEnrRefresh(null, 42, tcpPort: 30303);

            IPEndPoint differentEndpoint = new(IPAddress.Parse("192.168.1.3"), _receiver.Address.Port);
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
    }
}
