// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.Enr;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Analyzers;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V66;
using Nethermind.Network.P2P.Subprotocols.Eth.V67;
using Nethermind.Network.P2P.Subprotocols.Eth.V68;
using Nethermind.Network.P2P.Subprotocols.Eth.V69;
using Nethermind.Network.P2P.Subprotocols.Eth.V70;
using Nethermind.Network.P2P.Subprotocols.Eth.V71;
using Nethermind.Network.Rlpx;
using Nethermind.Specs;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.Synchronization.Peers;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test;

[NonParallelizable]
public class ProtocolsManagerTests
{
    [SetUp]
    public void SetUp()
    {
    }

    public static Context When => new();

    [Test]
    public void Uses_host_disconnected_event_when_unsubscribing_on_disconnect()
    {
        IRlpxHost rlpxHost = Substitute.For<IRlpxHost>();
        TrackingSession session = new();
        _ = new ProtocolsManager(
            Substitute.For<ISyncPeerPool>(),
            Substitute.For<ITxPool>(),
            Substitute.For<IDiscoveryApp>(),
            rlpxHost,
            Substitute.For<INodeStatsManager>(),
            Substitute.For<IProtocolValidator>(),
            Substitute.For<IPeerManager>(),
            Substitute.For<INetworkStorage>(),
            [],
            [],
            LimboLogs.Instance);

        rlpxHost.SessionCreated += Raise.EventWith(new object(), new SessionEventArgs(session));

        EventHandler<EventArgs>? initializedHandler = session.AddedInitializedHandler;

        rlpxHost.SessionDisconnected += Raise.Event<SessionDisconnectedEventHandler>(
            new object(),
            session,
            new DisconnectEventArgs(DisconnectReason.Other, DisconnectType.Remote, "test"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(initializedHandler, Is.Not.Null);
            Assert.That(session.AddedDisconnectedHandler, Is.Null);
            Assert.That(session.RemovedInitializedHandler, Is.SameAs(initializedHandler));
            Assert.That(session.RemovedDisconnectedHandler, Is.Null);
        }
    }

    [TestCase(DisconnectReason.TooManyPeers, DisconnectType.Remote)]
    [TestCase(DisconnectReason.ConnectionClosed, DisconnectType.Remote)]
    [TestCase(DisconnectReason.ConnectionReset, DisconnectType.Local)]
    [TestCase(DisconnectReason.OutgoingConnectionFailed, DisconnectType.Local)]
    [TestCase(DisconnectReason.Exception, DisconnectType.Local)]
    [TestCase(DisconnectReason.ClientQuitting, DisconnectType.Remote)]
    [TestCase(DisconnectReason.Other, DisconnectType.Remote)]
    [TestCase(DisconnectReason.BreachOfProtocol, DisconnectType.Remote)]
    public void Initialized_session_disconnects_are_not_logged_at_debug(
        DisconnectReason reason,
        DisconnectType type)
    {
        TestLogger logger = new() { IsTrace = false };
        IRlpxHost rlpxHost = Substitute.For<IRlpxHost>();
        ISession session = Substitute.For<ISession>();
        session.BestStateReached.Returns(SessionState.Initialized);
        session.RemoteNodeId.Returns(TestItem.PublicKeyA);
        session.Node.Returns(new Node(TestItem.PublicKeyA, IPAddress.Loopback.ToString(), 30303));
        _ = new ProtocolsManager(
            Substitute.For<ISyncPeerPool>(),
            Substitute.For<ITxPool>(),
            Substitute.For<IDiscoveryApp>(),
            rlpxHost,
            Substitute.For<INodeStatsManager>(),
            Substitute.For<IProtocolValidator>(),
            Substitute.For<IPeerManager>(),
            Substitute.For<INetworkStorage>(),
            [],
            [],
            new OneLoggerLogManager(new ILogger(logger)));

        rlpxHost.SessionDisconnected += Raise.Event<SessionDisconnectedEventHandler>(
            new object(),
            session,
            new DisconnectEventArgs(reason, type, "test"));

        Assert.That(logger.LogList, Is.Empty);
    }

    [Test]
    public void Advertised_capabilities_apply_resolver_additions_and_removals()
    {
        ProtocolsManager manager = BuildManagerWithResolvers(
            new FakeCapabilityResolver(caps => caps.Add(new Capability(Protocol.Eth, 69))),
            new FakeCapabilityResolver(caps => caps.Remove(new Capability(Protocol.Eth, 68))));

        // Default eth/68 removed, eth/69 added by the resolvers.
        Assert.That(manager.GetHighestProtocolVersion(Protocol.Eth), Is.EqualTo(69));
    }

    [Test]
    public void Advertised_capabilities_are_cached_and_rebuilt_on_resolver_change()
    {
        FakeCapabilityResolver resolver = new(caps => caps.Add(new Capability(Protocol.Snap, SnapVersions.Snap1)));
        ProtocolsManager manager = BuildManagerWithResolvers(resolver);

        Assert.That(manager.GetHighestProtocolVersion(Protocol.Snap), Is.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.GetHighestProtocolVersion(Protocol.Snap), Is.EqualTo(1));
            Assert.That(resolver.ResolveCount, Is.EqualTo(1), "advertised capabilities should be cached across calls");
        }

        resolver.RaiseChanged();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.GetHighestProtocolVersion(Protocol.Snap), Is.EqualTo(1));
            Assert.That(resolver.ResolveCount, Is.EqualTo(2), "cache should rebuild after a resolver signals a change");
        }
    }

    private static ProtocolsManager BuildManagerWithResolvers(params IP2PCapabilityResolver[] resolvers) =>
        new(
            Substitute.For<ISyncPeerPool>(),
            Substitute.For<ITxPool>(),
            Substitute.For<IDiscoveryApp>(),
            Substitute.For<IRlpxHost>(),
            Substitute.For<INodeStatsManager>(),
            Substitute.For<IProtocolValidator>(),
            Substitute.For<IPeerManager>(),
            Substitute.For<INetworkStorage>(),
            [],
            [new DefaultP2PCapabilityResolver(), .. resolvers],
            LimboLogs.Instance);

    private sealed class FakeCapabilityResolver(Action<ISet<Capability>> resolve) : IP2PCapabilityResolver
    {
        public int ResolveCount { get; private set; }

        public void Resolve(ISet<Capability> capabilities)
        {
            ResolveCount++;
            resolve(capabilities);
        }

        public event Action? Changed;

        public void RaiseChanged() => Changed?.Invoke();
    }

    /// <summary>A satellite protocol that is initialized as soon as it starts, as snap is.</summary>
    private sealed class SatelliteProtocolHandler(ISession session, string code, INodeStatsManager nodeStats, IMessageSerializationService serializer)
        : ProtocolHandlerBase(session, nodeStats, serializer, RunImmediatelyScheduler.Instance, LimboLogs.Instance)
    {
        public override string Name => code;
        protected override TimeSpan InitTimeout => TimeSpan.FromSeconds(10);
        public override byte ProtocolVersion => 1;
        public override string ProtocolCode => code;
        public override int MessageIdSpaceSize => 1;
        public override void Init() => NotifyProtocolInitialized(new ProtocolInitializedEventArgs(this));
        public override void HandleMessage(Packet message) { }
        public override void DisconnectProtocol(DisconnectReason disconnectReason, string details) { }
        public override void Dispose() { }
    }

    public class Context
    {
        private readonly int _localPort = 30312;
        private readonly int _remotePort = 30000;
        private readonly string _remoteHost = "35.0.0.1";
        private ISession _currentSession;
        private IRlpxConnection _connection;
        private readonly IDiscoveryApp _discoveryApp;
        private readonly IRlpxHost _rlpxHost;
        private readonly ProtocolsManager _manager;
        private readonly INodeStatsManager _nodeStatsManager;
        private readonly INetworkStorage _peerStorage;
        private readonly IProtocolValidator _protocolValidator;
        private readonly IMessageSerializationService _serializer;
        private readonly ISyncServer _syncServer;
        private readonly ISyncPeerPool _syncPeerPool;
        private readonly ITxPool _txPool;
        private readonly IPacketSender _packetSender;
        private readonly IBlockTree _blockTree;
        private readonly IGossipPolicy _gossipPolicy;
        private readonly IPeerManager _peerManager;
        private readonly INetworkConfig _networkConfig;
        private readonly ITxPoolConfig _txPoolConfig;
        private readonly IChainHeadSpecProvider _specProvider;
        private readonly IForkInfo _forkInfo;
        private readonly string[] _satelliteProtocols;

        public Context(ILogManager? logManager = null, IRlpxHost? rlpxHost = null, IPeerManager? peerManager = null, string? clientIdMatcher = null, string[]? satelliteProtocols = null)
        {
            _satelliteProtocols = satelliteProtocols ?? [];
            _packetSender = Substitute.For<IPacketSender>();
            _syncServer = Substitute.For<ISyncServer>();
            _syncServer = Substitute.For<ISyncServer>();
            _syncServer.Genesis.Returns(Build.A.Block.Genesis.TestObject.Header);
            _syncServer.Head.Returns(Build.A.BlockHeader.TestObject);
            _txPool = Substitute.For<ITxPool>();
            _discoveryApp = Substitute.For<IDiscoveryApp>();

            _serializer = new MessageSerializationService(
                SerializerInfo.Create(new HelloMessageSerializer()),
                SerializerInfo.Create(new StatusMessageSerializer()),
                SerializerInfo.Create(new DisconnectMessageSerializer())
                );

            _rlpxHost = rlpxHost ?? Substitute.For<IRlpxHost>();
            ITimerFactory timerFactory = Substitute.For<ITimerFactory>();
            _nodeStatsManager = new NodeStatsManager(timerFactory, LimboLogs.Instance);
            _blockTree = Substitute.For<IBlockTree>();
            _blockTree.NetworkId.Returns(TestBlockchainIds.NetworkId);
            _blockTree.ChainId.Returns(TestBlockchainIds.ChainId);
            _blockTree.Genesis.Returns(Build.A.Block.Genesis.TestObject.Header);
            _forkInfo = new ForkInfo(MainnetSpecProvider.Instance, _syncServer);
            _peerManager = peerManager ?? Substitute.For<IPeerManager>();
            _networkConfig = new NetworkConfig { ClientIdMatcher = clientIdMatcher };
            _protocolValidator = new ProtocolValidator(_nodeStatsManager, _blockTree, _forkInfo, _networkConfig, LimboLogs.Instance);
            _peerStorage = Substitute.For<INetworkStorage>();
            _syncPeerPool = Substitute.For<ISyncPeerPool>();
            _gossipPolicy = Substitute.For<IGossipPolicy>();
            _txPoolConfig = Substitute.For<ITxPoolConfig>();
            _specProvider = Substitute.For<IChainHeadSpecProvider>();
            _manager = new ProtocolsManager(
                _syncPeerPool,
                _txPool,
                _discoveryApp,
                _rlpxHost,
                _nodeStatsManager,
                _protocolValidator,
                _peerManager,
                _peerStorage,
                [.. BuildProtocolHandlerFactories(), .. _satelliteProtocols.Select(BuildSatelliteFactory)],
                [new DefaultP2PCapabilityResolver(), new FakeCapabilityResolver(caps => caps.UnionWith(_satelliteProtocols.Select(code => new Capability(code, 1))))],
                logManager ?? LimboLogs.Instance);
        }

        private IProtocolHandlerFactory[] BuildProtocolHandlerFactories() => [
                new ReusableProtocolHandlerFactory<P2PProtocolHandler>(
                    session => new P2PProtocolHandler(session, new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 30303), _nodeStatsManager, _serializer, RunImmediatelyScheduler.Instance, LimboLogs.Instance),
                    Protocol.P2P),
                new ReusableProtocolHandlerFactory<Eth66ProtocolHandler>(
                    session => new Eth66ProtocolHandler(session, _serializer, _nodeStatsManager, _syncServer, RunImmediatelyScheduler.Instance, _txPool, _gossipPolicy, _forkInfo, LimboLogs.Instance),
                    Protocol.Eth,
                    66),
                new ReusableProtocolHandlerFactory<Eth67ProtocolHandler>(
                    session => new Eth67ProtocolHandler(session, _serializer, _nodeStatsManager, _syncServer, RunImmediatelyScheduler.Instance, _txPool, _gossipPolicy, _forkInfo, LimboLogs.Instance),
                    Protocol.Eth,
                    67),
                new ReusableProtocolHandlerFactory<Eth68ProtocolHandler>(
                    session => new Eth68ProtocolHandler(session, _serializer, _nodeStatsManager, _syncServer, RunImmediatelyScheduler.Instance, _txPool, _gossipPolicy, _forkInfo, LimboLogs.Instance, _txPoolConfig, _specProvider),
                    Protocol.Eth,
                    68),
                new ReusableProtocolHandlerFactory<Eth69ProtocolHandler>(
                    session => new Eth69ProtocolHandler(session, _serializer, _nodeStatsManager, _syncServer, RunImmediatelyScheduler.Instance, _txPool, _gossipPolicy, _forkInfo, LimboLogs.Instance, _txPoolConfig, _specProvider),
                    Protocol.Eth,
                    69),
                new ReusableProtocolHandlerFactory<Eth70ProtocolHandler>(
                    session => new Eth70ProtocolHandler(session, _serializer, _nodeStatsManager, _syncServer, RunImmediatelyScheduler.Instance, _txPool, _gossipPolicy, _forkInfo, LimboLogs.Instance, _txPoolConfig, _specProvider),
                    Protocol.Eth,
                    70),
                new ReusableProtocolHandlerFactory<Eth71ProtocolHandler>(
                    session => new Eth71ProtocolHandler(session, _serializer, _nodeStatsManager, _syncServer, RunImmediatelyScheduler.Instance, _txPool, _gossipPolicy, _forkInfo, LimboLogs.Instance, _txPoolConfig, _specProvider),
                    Protocol.Eth,
                    71)
            ];

        private IProtocolHandlerFactory BuildSatelliteFactory(string code) =>
            new ReusableProtocolHandlerFactory<SatelliteProtocolHandler>(
                session => new SatelliteProtocolHandler(session, code, _nodeStatsManager, _serializer),
                code,
                1);

        public Context CreateIncomingSession()
        {
            _connection = Substitute.For<IRlpxConnection>();
            _currentSession = new Session(_localPort, _connection, NullDisconnectsAnalyzer.Instance, LimboLogs.Instance);
            _rlpxHost.SessionCreated += Raise.EventWith(new object(), new SessionEventArgs(_currentSession));
            return this;
        }

        public Context CreateOutgoingSession()
            => CreateOutgoingSession(new Node(TestItem.PublicKeyB, _remoteHost, _remotePort));

        public Context CreateOutgoingSession(Node node)
        {
            _connection = Substitute.For<IRlpxConnection>();
            _currentSession = new Session(_localPort, node, _connection, NullDisconnectsAnalyzer.Instance, LimboLogs.Instance);
            _rlpxHost.SessionCreated += Raise.EventWith(new object(), new SessionEventArgs(_currentSession));
            return this;
        }

        public Context Handshake()
        {
            _currentSession.Handshake(TestItem.PublicKeyB);
            return this;
        }

        public Context Init()
        {
            _currentSession.Init(5, _packetSender);
            return this;
        }

        public Context ActivateChannel()
        {
            _currentSession.RemoteHost = _remoteHost;
            _currentSession.RemotePort = _remotePort;
            return this;
        }

        public Context VerifyPingSenderSet()
        {
            Assert.That(_currentSession.PingSender, Is.Not.Null);
            return this;
        }

        public Context VerifyDisconnected()
        {
            Assert.That(_currentSession.State, Is.EqualTo(SessionState.Disconnected));
            return this;
        }

        public Context ReceiveDisconnect()
        {
            using DisconnectMessage message = new(EthDisconnectReason.Other);
            using DisposableByteBuffer disconnectPacket = _serializer.ZeroSerialize(message).AsDisposable();

            // to account for AdaptivePacketType byte
            disconnectPacket.ReadByte();
            _currentSession.ReceiveMessage(new NettyBufferPacket(disconnectPacket) { PacketType = P2PMessageCode.Disconnect });
            return this;
        }

        public Context VerifyInitialized()
        {
            Assert.That(_currentSession.State, Is.EqualTo(SessionState.Initialized));
            return this;
        }

        public Context VerifySnappyEnabled(bool enabled)
        {
            Assert.That(_currentSession.State, Is.EqualTo(SessionState.Initialized));
            _connection.Received(enabled ? 1 : 0).EnableSnappy();
            return this;
        }

        public Context VerifyProtocolVersion(string protocol, int version)
        {
            Assert.That(_manager.GetHighestProtocolVersion(protocol), Is.EqualTo(version));
            return this;
        }

        public Context VerifyCompatibilityValidationType(CompatibilityValidationType expectedType)
        {
            Assert.That(_nodeStatsManager.GetOrAdd(_currentSession.Node).FailedCompatibilityValidation, Is.EqualTo(expectedType));
            return this;
        }

        public Context Disconnect()
        {
            _currentSession.MarkDisconnected(DisconnectReason.TooManyPeers, DisconnectType.Local, "test");
            _rlpxHost.SessionDisconnected += Raise.Event<SessionDisconnectedEventHandler>(
                new object(),
                _currentSession,
                new DisconnectEventArgs(DisconnectReason.TooManyPeers, DisconnectType.Local, "test"));
            return this;
        }

        public Context ReceiveStatus()
        {
            using StatusMessage msg = new();
            msg.TotalDifficulty = 1;
            msg.NetworkId = TestBlockchainIds.NetworkId;
            msg.GenesisHash = _blockTree.Genesis.Hash;
            msg.BestHash = _blockTree.Genesis.Hash;
            msg.ProtocolVersion = 68;
            msg.ForkId = new ForkId(0, 0);

            return ReceiveStatus(msg);
        }

        private Context ReceiveStatus(StatusMessage msg)
        {
            using DisposableByteBuffer statusPacket = _serializer.ZeroSerialize(msg).AsDisposable();
            statusPacket.ReadByte();

            _currentSession.ReceiveMessage(new NettyBufferPacket(statusPacket) { PacketType = Eth62MessageCode.Status + 16 });
            return this;
        }

        public Context VerifyEthInitialized()
        {
            INodeStats stats = _nodeStatsManager.GetOrAdd(_currentSession.Node);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(stats.EthNodeDetails.NetworkId, Is.EqualTo(TestBlockchainIds.NetworkId));
                Assert.That(stats.EthNodeDetails.GenesisHash, Is.EqualTo(_blockTree.Genesis.Hash));
                Assert.That(stats.EthNodeDetails.ProtocolVersion, Is.EqualTo(68));
                Assert.That(stats.EthNodeDetails.TotalDifficulty, Is.EqualTo(BigInteger.One));
                Assert.That(_currentSession.Node.EthDetails, Is.EqualTo("eth68"));
            }
            return this;
        }

        public Context VerifyPersistedEnode(string host)
        {
            _peerStorage.Received(1).UpdateNode(Arg.Is<NetworkNode>(node => node.IsEnode && node.Host == host));
            return this;
        }

        public Context VerifyPersistedEnr(NodeRecord expected)
        {
            _peerStorage.Received(1).UpdateNode(Arg.Is<NetworkNode>(node =>
                node.IsEnr && node.Enr.ToString() == expected.ToString()));
            return this;
        }

        public Context VerifySyncPeersRemoved()
        {
            _txPool.Received().RemovePeer(Arg.Is<ITxPoolPeer>(peer => peer.Id == _currentSession.RemoteNodeId));
            _syncPeerPool.Received().RemovePeer(Arg.Any<ISyncPeer>());
            return this;
        }

        public void VerifyNoGossipPeerRemoved()
        {
            _txPool.Received().AddPeer(Arg.Is<ITxPoolPeer>(peer => peer.Id == _currentSession.RemoteNodeId));
            _txPool.DidNotReceive().RemovePeer(Arg.Any<PublicKey>());
            _txPool.DidNotReceive().RemovePeer(Arg.Any<ITxPoolPeer>());
        }

        public Context ReceiveHello(Session session)
        {
            _currentSession = session;
            return ReceiveHello();
        }

        private Context ReceiveHello(HelloMessage msg)
        {
            using DisposableByteBuffer helloPacket = _serializer.ZeroSerialize(msg).AsDisposable();
            // to account for AdaptivePacketType byte
            helloPacket.ReadByte();

            _currentSession.ReceiveMessage(new NettyBufferPacket(helloPacket) { PacketType = P2PMessageCode.Hello });
            return this;
        }


        public Context ReceiveHello(byte p2pVersion = 5)
        {
            using HelloMessage msg = new();
            msg.Capabilities = new ArrayPoolList<Capability>(1) { new("eth", 68) };
            msg.NodeId = TestItem.PublicKeyB;
            msg.ClientId = "other client v1";
            msg.P2PVersion = p2pVersion;
            msg.ListenPort = 30314;

            return ReceiveHello(msg);
        }

        public Context ReceiveHelloWithSatellites()
        {
            using HelloMessage msg = new();
            msg.Capabilities = new ArrayPoolList<Capability>(1 + _satelliteProtocols.Length, [new Capability("eth", 68), .. _satelliteProtocols.Select(code => new Capability(code, 1))]);
            msg.NodeId = TestItem.PublicKeyB;
            msg.ClientId = "other client v1";
            msg.P2PVersion = 5;
            msg.ListenPort = 30314;

            return ReceiveHello(msg);
        }

        public Context VerifySatellitesAttached()
        {
            _syncPeerPool.Received(1).AddPeer(Arg.Is<ISyncPeer>(peer => HasAllSatellites(peer)));
            return this;
        }

        private bool HasAllSatellites(ISyncPeer peer) =>
            _satelliteProtocols.All(code => peer.TryGetSatelliteProtocol(code, out object _));

        public Context ReceiveHelloNoEth()
        {
            using HelloMessage msg = new();
            msg.Capabilities = ArrayPoolList<Capability>.Empty();
            msg.NodeId = TestItem.PublicKeyB;
            msg.ClientId = "other client v1";
            msg.P2PVersion = 5;
            msg.ListenPort = 30314;
            return ReceiveHello(msg);
        }

        public Context ReceiveHelloEth(int protocolVersion)
        {
            using HelloMessage msg = new();
            msg.Capabilities = new ArrayPoolList<Capability>(1) { new("eth", protocolVersion) };
            msg.NodeId = TestItem.PublicKeyB;
            msg.ClientId = "other client v1";
            msg.P2PVersion = 5;
            msg.ListenPort = 30314;
            return ReceiveHello(msg);
        }


        public Context ReceiveHelloWrongEth() => ReceiveHelloEth(65);

        public Context ReceiveStatusWrongChain(ulong networkId)
        {
            using StatusMessage msg = new();
            msg.TotalDifficulty = 1;
            msg.NetworkId = networkId;
            msg.GenesisHash = TestItem.KeccakA;
            msg.BestHash = TestItem.KeccakA;
            msg.ProtocolVersion = 68;

            return ReceiveStatus(msg);
        }

        public Context ReceiveStatusWrongGenesis()
        {
            using StatusMessage msg = new();
            msg.TotalDifficulty = 1;
            msg.NetworkId = TestBlockchainIds.NetworkId;
            msg.GenesisHash = TestItem.KeccakB;
            msg.BestHash = TestItem.KeccakB;
            msg.ProtocolVersion = 68;

            return ReceiveStatus(msg);
        }
    }

    [Test]
    public void Sets_ping_sender_after_receiving_hello() => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .ReceiveHello()
            .VerifyPingSenderSet();

    [TestCase((byte)5, true)]
    [TestCase((byte)4, false)]
    public void Enables_snappy_once_for_admitted_v5_hello(byte p2pVersion, bool snappy) => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .ReceiveHello(p2pVersion)
            .VerifySnappyEnabled(snappy);

    [Test]
    public void Disconnects_on_p2p_before_version_4() => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .ReceiveHello(3)
            .VerifyDisconnected();

    [Test]
    public void Disconnects_on_receiving_disconnect() => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .ReceiveHello()
            .ReceiveDisconnect()
            .VerifyDisconnected();

    [Test]
    public void Disconnect_before_hello_preserves_the_registered_gossip_peer() => When
        .CreateOutgoingSession().ActivateChannel().Handshake().Init().ReceiveHello().ReceiveStatus()
        .CreateIncomingSession().ActivateChannel().Handshake().Init().Disconnect()
        .VerifyNoGossipPeerRemoved();

    [Test]
    public void Runs_ok_when_initializing_protocol_on_a_closing_session() => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .Disconnect()
            .ReceiveHello();

    [Test]
    public void Can_initialize_a_session() => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .VerifyInitialized();

    [Test]
    public void Can_initialize_eth_protocol([Values] bool maskSensitiveData, [Values] bool outbound)
    {
        bool previous = SensitiveLogMasking.Enabled;
        SensitiveLogMasking.Enabled = maskSensitiveData;
        try
        {
            TestLogger logger = new();
            Context context = new(new OneLoggerLogManager(new(logger)));
            if (outbound) context.CreateOutgoingSession();
            else context.CreateIncomingSession();
            context.ActivateChannel().Handshake().Init().VerifyInitialized()
                .ReceiveHello().ReceiveStatus().VerifyEthInitialized();

            string diagnostic = logger.LogList.Single(line => line.Contains(" sync peer ") && line.EndsWith(" created."));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(diagnostic, Does.Contain(maskSensitiveData ? "[redacted]" : "other client v1"));
                if (maskSensitiveData) Assert.That(diagnostic, Does.Not.Contain("other client v1"));
            }
        }
        finally
        {
            SensitiveLogMasking.Enabled = previous;
        }
    }

    [Test]
    public void Persists_verified_enr_after_protocol_initialization()
    {
        NodeRecord record = CreateSignedRecord("35.0.0.1", includeIpv6: true);
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(Node.TryFromEnr(record, out Node? node), Is.True);
#pragma warning restore NUnit2045
        Assert.That(node!.SetVerifiedEnr(record), Is.True);

        When.CreateOutgoingSession(node)
            .Handshake()
            .Init()
            .ReceiveHello()
            .ReceiveStatus()
            .VerifyEthInitialized()
            .VerifyPersistedEnr(record);
    }

    [TestCase("35.0.0.1", false, "35.0.0.9", true, TestName = "Persists the dialed endpoint when the verified ENR names another address")]
    [TestCase("35.0.0.9", false, "35.0.0.9", false, TestName = "Persists the dialed endpoint when the ENR is unverified")]
    [TestCase("35.0.0.9", true, "2606:4700:4700::1111", true, TestName = "Persists the dialed endpoint when a dual-stack ENR was reached over IPv6")]
    public void Persists_dialed_endpoint_instead_of_an_untrusted_or_mismatched_enr(string enrIp, bool includeIpv6, string dialedHost, bool verified)
    {
        NodeRecord record = CreateSignedRecord(enrIp, includeIpv6);
        Node node = new(TestItem.PublicKeyB, dialedHost, 30000);
        if (verified)
        {
            Assert.That(node.SetVerifiedEnr(record), Is.True);
        }
        else
        {
            node.Enr = record;
        }

        When.CreateOutgoingSession(node)
            .Handshake()
            .Init()
            .ReceiveHello()
            .ReceiveStatus()
            .VerifyEthInitialized()
            .VerifyPersistedEnode(dialedHost);
    }

    private static NodeRecord CreateSignedRecord(string ip, bool includeIpv6)
    {
        NodeRecord record = new() { EnrSequence = 7 };
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyB.CompressedPublicKey));
        record.SetEntry(new IpEntry(IPAddress.Parse(ip)));
        record.SetEntry(new TcpEntry(30000));
        record.SetEntry(new UdpEntry(30001));
        if (includeIpv6)
        {
            record.SetEntry(new Ip6Entry(IPAddress.Parse("2606:4700:4700::1111")));
            record.SetEntry(new Tcp6Entry(30002));
            record.SetEntry(new Udp6Entry(30003));
        }

        new NodeRecordSigner(new EthereumEcdsa(0), TestItem.PrivateKeyB).Sign(record);
        return record;
    }

    [Test]
    // Both start as soon as the hello agrees on them, while eth still waits for the peer's status: both are parked.
    public void Attaches_every_satellite_protocol_that_starts_before_eth() => new Context(satelliteProtocols: ["sat1", "sat2"])
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .ReceiveHelloWithSatellites()
            .ReceiveStatus()
            .VerifySatellitesAttached();

    [Test]
    public void Removes_sync_peers_on_disconnect() => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .VerifyInitialized()
            .ReceiveHello()
            .ReceiveStatus()
            .VerifyEthInitialized()
            .Disconnect()
            .VerifySyncPeersRemoved();

    [Test]
    public void Disconnects_on_missing_eth() => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .VerifyInitialized()
            .ReceiveHelloNoEth()
            .VerifyDisconnected();

    [Test]
    public void Disconnects_on_wrong_eth() => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .VerifyInitialized()
            .ReceiveHelloWrongEth()
            .VerifyDisconnected();

    [Test]
    public void Disconnects_on_wrong_network_id([Values(TestBlockchainIds.NetworkId + 1, TestBlockchainIds.ChainId)] ulong networkId) => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .VerifyInitialized()
            .ReceiveHello()
            .ReceiveStatusWrongChain(networkId)
            .VerifyCompatibilityValidationType(CompatibilityValidationType.NetworkId)
            .VerifyDisconnected();

    [Test]
    public void Disconnects_on_wrong_genesis_hash() => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .VerifyInitialized()
            .ReceiveHello()
            .ReceiveStatusWrongGenesis()
            .VerifyDisconnected();

    [Test]
    public void Initialized_with_eth68_only() => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .VerifyInitialized()
            .ReceiveHelloEth(68)
            .VerifyInitialized();

    [Test]
    public void Has_correct_highest_eth_protocol_version() => When
            .CreateIncomingSession()
            .ActivateChannel()
            .Handshake()
            .Init()
            .VerifyProtocolVersion(Protocol.Eth, 68);

    private sealed class TrackingSession : ISession
    {
        public EventHandler<EventArgs>? AddedInitializedHandler { get; private set; }
        public EventHandler<EventArgs>? RemovedInitializedHandler { get; private set; }
        public EventHandler<DisconnectEventArgs>? AddedDisconnectedHandler { get; private set; }
        public EventHandler<DisconnectEventArgs>? RemovedDisconnectedHandler { get; private set; }

        public byte P2PVersion => 5;
        public SessionState State => SessionState.Disconnected;
        public SessionState BestStateReached => SessionState.Disconnected;
        public bool IsClosing => true;
        public bool IsChannelClosed => false;
        public bool IsOutboundBufferFull => false;
        public PublicKey RemoteNodeId => null!;
        public PublicKey ObsoleteRemoteNodeId => null!;
        public string RemoteHost { get; set; } = string.Empty;
        public int RemotePort { get; set; }
        public int LocalPort => 0;
        public bool IsNetworkIdMatched { get; set; }
        public ConnectionDirection Direction => ConnectionDirection.In;
        public Guid SessionId { get; } = Guid.NewGuid();
        public Node Node => null!;
        public DateTime LastPingUtc { get; set; }
        public DateTime LastPongUtc { get; set; }
        public IPingSender PingSender { get; set; } = null!;

        public event EventHandler<DisconnectEventArgs> Disconnecting { add { } remove { } }
        public event EventHandler<DisconnectEventArgs> Disconnected
        {
            add => AddedDisconnectedHandler = value;
            remove => RemovedDisconnectedHandler = value;
        }
        public event EventHandler<EventArgs> Initialized
        {
            add => AddedInitializedHandler = value;
            remove => RemovedInitializedHandler = value;
        }
        public event EventHandler<EventArgs> HandshakeComplete { add { } remove { } }
        public event EventHandler<PeerEventArgs> MsgReceived { add { } remove { } }
        public event EventHandler<PeerEventArgs> MsgDelivered { add { } remove { } }

        public void RaiseDisconnected() => AddedDisconnectedHandler?.Invoke(
            this,
            new DisconnectEventArgs(DisconnectReason.Other, DisconnectType.Local, "test"));

        public void Dispose() { }
        public void ReceiveMessage(ZeroPacket zeroPacket) => throw new NotSupportedException();
        public int DeliverMessage<T>(T message) where T : P2PMessage => throw new NotSupportedException();
        public void EnableSnappy() => throw new NotSupportedException();
        public void AddSupportedCapability(Capability capability) => throw new NotSupportedException();
        public bool HasAvailableCapability(Capability capability) => throw new NotSupportedException();
        public bool HasAgreedCapability(Capability capability) => throw new NotSupportedException();
        public void AddProtocolHandler(IProtocolHandler handler) => throw new NotSupportedException();
        public bool TryGetProtocolHandler(string protocolCode, out IProtocolHandler handler) => throw new NotSupportedException();
        public void Init(byte p2PVersion, IPacketSender packetSender) => throw new NotSupportedException();
        public void InitiateDisconnect(DisconnectReason disconnectReason, string details) => throw new NotSupportedException();
        public void MarkDisconnected(DisconnectReason disconnectReason, DisconnectType disconnectType, string details) => throw new NotSupportedException();
        public void Handshake(PublicKey handshakeRemoteNodeId) => throw new NotSupportedException();
    }
}
