// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Collections.Generic;
using System.Net;
using Nethermind.Config;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P
{
    [NonParallelizable]
    [TestFixture]
    public class P2PProtocolHandlerTests
    {
        [SetUp]
        public void Setup()
        {
            _session = Substitute.For<ISession>();
            // PublicKeyA is this node's own identity; the tests treat PublicKeyB as the authenticated remote one.
            _session.RemoteNodeId.Returns(TestItem.PublicKeyB);
            _serializer = new MessageSerializationService(
                SerializerInfo.Create(new HelloMessageSerializer()),
                SerializerInfo.Create(new PingMessageSerializer()),
                SerializerInfo.Create(new AddCapabilityMessageSerializer()),
                SerializerInfo.Create(new DisconnectMessageSerializer())
            );
        }

        [TearDown]
        public void TearDown() => _session?.Dispose();

        private ISession _session = null!;
        private IMessageSerializationService _serializer = null!;
        private readonly Node node = new(TestItem.PublicKeyA, "127.0.0.1", 30303);
        private INodeStatsManager _nodeStatsManager = null!;

        private Packet CreatePacket<T>(T message) where T : P2PMessage => new(new NettyBufferPacket(_serializer.ZeroSerialize(message))
        {
            Protocol = message.Protocol,
            PacketType = (byte)message.PacketType,
        });

        private const int ListenPort = 8003;

        private List<(string ProtocolCode, int Version)> RecordSubprotocolRequests(P2PProtocolHandler handler)
        {
            List<(string ProtocolCode, int Version)> requested = [];
            IProtocolRegistrar registrar = Substitute.For<IProtocolRegistrar>();
            registrar.When(r => r.OnSubprotocolRequested(_session, handler, Arg.Any<string>(), Arg.Any<int>()))
                .Do(call => requested.Add((call.ArgAt<string>(2), call.ArgAt<int>(3))));
            handler.Init(registrar);
            return requested;
        }

        private P2PProtocolHandler CreateSession(ILogManager? logManager = null)
        {
            _session.LocalPort.Returns(ListenPort);
            _session.Node.Returns(node);
            ITimerFactory timerFactory = Substitute.For<ITimerFactory>();
            _nodeStatsManager = new NodeStatsManager(timerFactory, LimboLogs.Instance);

            return new P2PProtocolHandler(
                _session,
                new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 30303),
                _nodeStatsManager,
                _serializer,
                Substitute.For<IBackgroundTaskScheduler>(),
                logManager ?? LimboLogs.Instance);
        }

        [Test]
        public void On_init_sends_a_hello_message()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.Init();

            _session.Received(1).DeliverMessage(Arg.Any<HelloMessage>());
        }

        [Test]
        public void On_init_sends_a_hello_message_with_capabilities()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            string[] expectedCapabilities = ["eth66", "eth67", "eth68", "eth69", "nodedata1"];

            // These are called by ProtocolsManager.
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 66));
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 67));
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 68));
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 69));
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.NodeData, 1));

            p2PProtocolHandler.Init();

            _session.Received(1).DeliverMessage(
                Arg.Is<HelloMessage>(m => m.Capabilities.Select(c => c.ToString()).SequenceEqual(expectedCapabilities)));
        }

        [Test]
        public void On_hello_with_no_matching_capability()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();

            using HelloMessage message = new()
            {
                ClientId = string.Empty,
                Capabilities = new ArrayPoolList<Capability>(1) { new(Protocol.Eth, 63) },
                NodeId = TestItem.PublicKeyB,
            };

            p2PProtocolHandler.HandleMessage(CreateP2PPacket(message));

            Assert.That(_nodeStatsManager.GetOrAdd(node).FailedCompatibilityValidation, Is.Not.Null);
            _session.Received(1).InitiateDisconnect(DisconnectReason.NoCapabilityMatched, Arg.Any<string>());
        }

        [TestCase(DisconnectReason.IdentitySameAsSelf, (byte)5, true)]
        [TestCase(DisconnectReason.IdentitySameAsSelf, (byte)4, false)]
        [TestCase(DisconnectReason.UnexpectedIdentity, (byte)5, true)]
        [TestCase(DisconnectReason.UnexpectedIdentity, (byte)4, false)]
        [TestCase(DisconnectReason.NoCapabilityMatched, (byte)5, true)]
        [TestCase(DisconnectReason.NoCapabilityMatched, (byte)4, false)]
        public void Enables_snappy_for_v5_hello_before_rejecting_it(DisconnectReason reason, byte p2pVersion, bool snappy)
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            bool snappyEnabled = false;
            List<(DisconnectReason Reason, bool SnappyEnabled)> disconnects = [];
            _session.When(static session => session.EnableSnappy()).Do(_ => snappyEnabled = true);
            _session.When(static session => session.InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>()))
                .Do(call => disconnects.Add((call.Arg<DisconnectReason>(), snappyEnabled)));

            using HelloMessage message = new()
            {
                Capabilities = new ArrayPoolList<Capability>(1) { new(Protocol.Eth, 68) },
                NodeId = reason switch
                {
                    DisconnectReason.IdentitySameAsSelf => TestItem.PublicKeyA,
                    DisconnectReason.UnexpectedIdentity => TestItem.PublicKeyC,
                    _ => TestItem.PublicKeyB,
                },
                ClientId = "Nethermind/v1.0",
                ListenPort = 30303,
                P2PVersion = p2pVersion,
            };

            p2PProtocolHandler.HandleMessage(CreateP2PPacket(message));

            Assert.That(disconnects, Is.EqualTo(new[] { (reason, snappy) }));
        }

        [Test]
        public void Pongs_to_ping()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.HandleMessage(CreatePacket(PingMessage.Instance));
            _session.Received(1).DeliverMessage(Arg.Any<PongMessage>());
        }

        [Test]
        public void Received_disconnect_is_logged_at_trace([Values] bool maskSensitiveData,
            [Values(EthDisconnectReason.BreachOfProtocol, EthDisconnectReason.Other, (EthDisconnectReason)255)] EthDisconnectReason reason)
        {
            bool knownReason = reason != (EthDisconnectReason)255;
            bool previous = SensitiveLogMasking.Enabled;
            SensitiveLogMasking.Enabled = maskSensitiveData;
            try
            {
                _session.RemotePort.Returns(31417);
                TestLogger logger = new() { IsDebug = false };
                P2PProtocolHandler p2PProtocolHandler = CreateSession(new OneLoggerLogManager(new(logger)));
                using DisconnectMessage message = new(reason);

                p2PProtocolHandler.HandleMessage(CreateP2PPacket(message));

                string diagnostic = logger.LogList.Single(line => line.Contains(knownReason ? "Received disconnect" : "unknown disconnect reason"));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(diagnostic, Does.Contain(maskSensitiveData ? "[redacted]" : "31417"));
                    if (maskSensitiveData) Assert.That(diagnostic, Does.Not.Contain("31417"));
                }
            }
            finally
            {
                SensitiveLogMasking.Enabled = previous;
            }
        }

        [Test]
        public void Malformed_disconnect_closes_the_peer_without_escaping_to_the_pipeline(
            [Values("820102", "c2", "c280", "c281", "c18180", "f838")] string hex)
        {
            TestLogger logger = new() { IsDebug = false };
            P2PProtocolHandler handler = CreateSession(new OneLoggerLogManager(new(logger)));
            Packet packet = new(Convert.FromHexString(hex))
            {
                Protocol = Protocol.P2P,
                PacketType = P2PMessageCode.Disconnect,
            };

            handler.HandleMessage(packet);

            _session.Received(1).MarkDisconnected(EthDisconnectReason.Other.ToDisconnectReason(), DisconnectType.Remote, "message");
            _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            Assert.That(logger.LogList, Has.Some.Contains("Failed to deserialize message DisconnectMessage"));
        }

        [TestCase("c3820100", 256)]
        [TestCase("c3820101", 257)]
        [TestCase("c584ffffff00", -256)]
        public void Unknown_disconnect_reason_does_not_wrap_to_a_known_reason(string hex, int reason)
        {
            TestLogger logger = new() { IsDebug = false };
            P2PProtocolHandler handler = CreateSession(new OneLoggerLogManager(new(logger)));
            Packet packet = new(Convert.FromHexString(hex))
            {
                Protocol = Protocol.P2P,
                PacketType = P2PMessageCode.Disconnect,
            };

            handler.HandleMessage(packet);

            _session.Received(1).MarkDisconnected(EthDisconnectReason.Other.ToDisconnectReason(), DisconnectType.Remote, "message");
            Assert.That(logger.LogList, Has.Some.Contains($"unknown disconnect reason ({reason})"));
        }

        [Test]
        public void Internal_disconnect_decoder_failure_is_not_treated_as_a_remote_disconnect()
        {
            _serializer = Substitute.For<IMessageSerializationService>();
            _serializer.Deserialize<DisconnectMessage>(Arg.Any<ZeroPacket>())
                .Returns(_ => throw new InvalidOperationException("decoder failure"));
            P2PProtocolHandler handler = CreateSession();
            Packet packet = new([]) { Protocol = Protocol.P2P, PacketType = P2PMessageCode.Disconnect };

            Assert.That(() => handler.HandleMessage(packet), Throws.TypeOf<InvalidOperationException>().With.Message.EqualTo("decoder failure"));

            _session.DidNotReceive().MarkDisconnected(Arg.Any<DisconnectReason>(), Arg.Any<DisconnectType>(), Arg.Any<string>());
        }

        [Test]
        public void Credits_the_session_with_a_pong_that_arrives_after_the_ping_timed_out()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            DateTime stale = DateTime.UtcNow - TimeSpan.FromMinutes(1);
            _session.LastPongUtc = stale;
            Packet pong = new([])
            {
                Protocol = Protocol.P2P,
                PacketType = P2PMessageCode.Pong,
            };

            p2PProtocolHandler.HandleMessage(pong);

            Assert.That(_session.LastPongUtc, Is.GreaterThan(stale),
                "a pong arriving after the per-ping timeout still proves the peer answers, and the session monitor measures its disconnect window from this stamp");
        }

        [Test]
        public void Sets_local_node_id_from_constructor()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.Init();
            _session.Received(1).DeliverMessage(Arg.Is<HelloMessage>(m => m.NodeId == TestItem.PublicKeyA));
        }

        [Test]
        public void Sets_port_from_constructor()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            Assert.That(p2PProtocolHandler.ListenPort, Is.EqualTo(ListenPort));
        }

        [Test]
        public void On_init_sends_a_hello_message_with_public_client_id()
        {
            ProductInfo.InitializePublicClientId("{name}/{version}");
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.Init();

            _session.Received(1).DeliverMessage(
                Arg.Is<HelloMessage>(m =>
                    m.ClientId == $"{ProductInfo.Name}/v{ProductInfo.Version}"));
        }

        [Test]
        public void On_message_exceeding_max_size_disconnects()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();

            // Build a HelloMessage with a very large ClientId to exceed BaseProtocolMaxMsgSize
            using HelloMessage message = new()
            {
                Capabilities = new ArrayPoolList<Capability>(1) { new(Protocol.Eth, 68) },
                NodeId = TestItem.PublicKeyA,
                ClientId = new string('x', (int)P2PProtocolHandler.BaseProtocolMaxMsgSize),
                ListenPort = 30303,
                P2PVersion = 5,
            };

            using DisposableByteBuffer data = _serializer.ZeroSerialize(message).AsDisposable();
            data.ReadByte(); // adaptive packet type

            Packet packet = new(data.ReadAllBytesAsArray())
            {
                Protocol = message.Protocol,
                PacketType = (byte)message.PacketType,
            };

            p2PProtocolHandler.HandleMessage(packet);

            _session.Received(1).InitiateDisconnect(DisconnectReason.MessageLimitsBreached, Arg.Any<string>());
        }

        [Test]
        public void On_non_hello_message_exceeding_max_size_disconnects()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();

            // Create oversized raw packet with Ping packet type
            byte[] oversizedData = new byte[(int)P2PProtocolHandler.BaseProtocolMaxMsgSize + 1];
            Packet packet = new(oversizedData)
            {
                Protocol = Protocol.P2P,
                PacketType = P2PMessageCode.Ping,
            };

            p2PProtocolHandler.HandleMessage(packet);

            _session.Received(1).InitiateDisconnect(DisconnectReason.MessageLimitsBreached, Arg.Any<string>());
        }

        [Test]
        public void On_message_within_max_size_does_not_disconnect_for_size()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 68));

            using HelloMessage message = new()
            {
                Capabilities = new ArrayPoolList<Capability>(1) { new(Protocol.Eth, 68) },
                NodeId = TestItem.PublicKeyB,
                ClientId = "Nethermind/v1.0",
                ListenPort = 30303,
                P2PVersion = 5,
            };

            using DisposableByteBuffer data = _serializer.ZeroSerialize(message).AsDisposable();
            data.ReadByte(); // adaptive packet type

            Packet packet = new(data.ReadAllBytesAsArray())
            {
                Protocol = message.Protocol,
                PacketType = (byte)message.PacketType,
            };

            p2PProtocolHandler.HandleMessage(packet);

            _session.DidNotReceive().InitiateDisconnect(DisconnectReason.MessageLimitsBreached, Arg.Any<string>());
        }

        [Test]
        public void On_hello_carrying_this_nodes_own_identity_disconnects()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 68));

            using HelloMessage message = new()
            {
                Capabilities = new ArrayPoolList<Capability>(1) { new(Protocol.Eth, 68) },
                NodeId = TestItem.PublicKeyA,
                ClientId = "Nethermind/v1.0",
                ListenPort = 30303,
                P2PVersion = 5,
            };

            p2PProtocolHandler.HandleMessage(CreateP2PPacket(message));

            _session.Received(1).InitiateDisconnect(DisconnectReason.IdentitySameAsSelf, Arg.Any<string>());
            _session.DidNotReceive().InitiateDisconnect(DisconnectReason.NoCapabilityMatched, Arg.Any<string>());
        }

        [Test]
        public void On_hello_from_a_session_authenticated_as_this_node_disconnects()
        {
            _session.RemoteNodeId.Returns(TestItem.PublicKeyA);
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 68));

            using HelloMessage message = new()
            {
                Capabilities = new ArrayPoolList<Capability>(1) { new(Protocol.Eth, 68) },
                NodeId = TestItem.PublicKeyB,
                ClientId = "Nethermind/v1.0",
                ListenPort = 30303,
                P2PVersion = 5,
            };

            p2PProtocolHandler.HandleMessage(CreateP2PPacket(message));

            _session.Received(1).InitiateDisconnect(DisconnectReason.IdentitySameAsSelf, Arg.Any<string>());
        }

        [Test]
        public void On_hello_claiming_another_node_id_than_authenticated_disconnects()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 68));
            List<(string ProtocolCode, int Version)> requestedProtocols = RecordSubprotocolRequests(p2PProtocolHandler);

            using HelloMessage message = new()
            {
                Capabilities = new ArrayPoolList<Capability>(1) { new(Protocol.Eth, 68) },
                NodeId = TestItem.PublicKeyC,
                ClientId = "Nethermind/v1.0",
                ListenPort = 30303,
                P2PVersion = 5,
            };

            p2PProtocolHandler.HandleMessage(CreateP2PPacket(message));

            _session.Received(1).InitiateDisconnect(DisconnectReason.UnexpectedIdentity, Arg.Any<string>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requestedProtocols, Is.Empty);
                Assert.That(p2PProtocolHandler.AgreedCapabilities, Is.Empty);
                Assert.That(p2PProtocolHandler.AvailableCapabilities, Is.Empty);
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void Hello_diagnostics_mask_peer_identity(bool isOutbound, bool mismatchedIdentity)
        {
            bool previous = SensitiveLogMasking.Enabled;
            SensitiveLogMasking.Enabled = true;
            try
            {
                TestLogger logger = new();
                P2PProtocolHandler handler = CreateSession(new OneLoggerLogManager(new(logger)));
                handler.AddSupportedCapability(new Capability(Protocol.Eth, 68));
                if (isOutbound) handler.Init();

                using HelloMessage hello = new()
                {
                    Capabilities = new ArrayPoolList<Capability>(1) { new(Protocol.Eth, 68) },
                    NodeId = mismatchedIdentity ? TestItem.PublicKeyC : TestItem.PublicKeyB,
                    ClientId = "remote-client-secret",
                    ListenPort = 31417,
                    P2PVersion = 5,
                };

                handler.HandleMessage(CreateP2PPacket(hello));

                string diagnostic = logger.LogList.Single(line => line.Contains(mismatchedIdentity ? "Inconsistent Node ID details" : "P2P initiating"));
                string expectedDirection = mismatchedIdentity
                    ? isOutbound ? "OUT connection" : "IN connection"
                    : isOutbound ? "outbound" : "inbound";
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(diagnostic, Does.Contain("[redacted]"));
                    Assert.That(diagnostic, Does.Contain(expectedDirection));
                    Assert.That(diagnostic, Does.Not.Contain(TestItem.PublicKeyB.ToString()).And.Not.Contain(TestItem.PublicKeyC.ToString())
                        .And.Not.Contain("remote-client-secret").And.Not.Contain("31417"));
                }
            }
            finally
            {
                SensitiveLogMasking.Enabled = previous;
            }
        }

        [Test]
        public void Duplicate_add_capability_is_ignored()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            Capability capability = new(Protocol.Eth, 68);

            p2PProtocolHandler.AddSupportedCapability(capability);
            List<(string ProtocolCode, int Version)> requestedProtocols = RecordSubprotocolRequests(p2PProtocolHandler);

            p2PProtocolHandler.HandleMessage(CreateP2PPacket(new AddCapabilityMessage(capability)));
            p2PProtocolHandler.HandleMessage(CreateP2PPacket(new AddCapabilityMessage(capability)));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(requestedProtocols, Has.Exactly(1).Items);
                Assert.That(p2PProtocolHandler.AgreedCapabilities.Count(c => c.Equals(capability)), Is.EqualTo(1));
            }
        }

        [Test]
        public void Hello_starts_highest_agreed_eth_version_only()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();

            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 68));
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 69));
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 70));
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 71));

            List<(string ProtocolCode, int Version)> requestedProtocols = RecordSubprotocolRequests(p2PProtocolHandler);

            using HelloMessage message = new()
            {
                ClientId = string.Empty,
                Capabilities = new ArrayPoolList<Capability>(4)
                {
                    new(Protocol.Eth, 68),
                    new(Protocol.Eth, 69),
                    new(Protocol.Eth, 70),
                    new(Protocol.Eth, 71),
                },
                NodeId = TestItem.PublicKeyB,
            };

            p2PProtocolHandler.HandleMessage(CreateP2PPacket(message));

            Assert.That(requestedProtocols, Has.Exactly(1).Items);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requestedProtocols[0].ProtocolCode, Is.EqualTo(Protocol.Eth));
                Assert.That(requestedProtocols[0].Version, Is.EqualTo(71));
            }
        }

        [Test]
        public void Repeated_hello_disconnects_with_breach_of_protocol()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 68));
            List<(string ProtocolCode, int Version)> requestedProtocols = RecordSubprotocolRequests(p2PProtocolHandler);

            using HelloMessage firstHello = CreateHello();
            using HelloMessage secondHello = CreateHello();

            p2PProtocolHandler.HandleMessage(CreateP2PPacket(firstHello));
            p2PProtocolHandler.HandleMessage(CreateP2PPacket(secondHello));

            using (Assert.EnterMultipleScope())
            {
                _session.Received(1).InitiateDisconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
                Assert.That(requestedProtocols, Has.Exactly(1).Items,
                    "the repeated Hello must not re-run subprotocol negotiation");
                Assert.That(p2PProtocolHandler.AgreedCapabilities.Count(c => c.Equals(new Capability(Protocol.Eth, 68))), Is.EqualTo(1),
                    "the repeated Hello must not append a duplicate agreed capability");
            }
        }

        [Test]
        public void Second_hello_is_rejected_even_when_handling_the_first_throws()
        {
            // Pins that _receivedHello is set before HandleHello runs.
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 68));

            bool throwOnNextNotification = true;
            IProtocolRegistrar registrar = Substitute.For<IProtocolRegistrar>();
            registrar.When(r => r.OnProtocolInitialized(_session, p2PProtocolHandler, Arg.Any<ProtocolInitializedEventArgs>())).Do(_ =>
            {
                if (throwOnNextNotification)
                {
                    throwOnNextNotification = false;
                    throw new InvalidOperationException("simulated failure while handling the first Hello");
                }
            });
            p2PProtocolHandler.Init(registrar);

            using HelloMessage firstHello = CreateHello();
            using HelloMessage secondHello = CreateHello();

            Assert.Throws<InvalidOperationException>(() => p2PProtocolHandler.HandleMessage(CreateP2PPacket(firstHello)));
            p2PProtocolHandler.HandleMessage(CreateP2PPacket(secondHello));

            using (Assert.EnterMultipleScope())
            {
                _session.Received(1).InitiateDisconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
                Assert.That(p2PProtocolHandler.AgreedCapabilities.Count(c => c.Equals(new Capability(Protocol.Eth, 68))), Is.EqualTo(1),
                    "the faulted first Hello must not be re-applied by the second");
            }
        }

        [Test]
        public void Malformed_repeated_hello_disconnects_without_deserializing()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 68));

            using HelloMessage firstHello = CreateHello();
            p2PProtocolHandler.HandleMessage(CreateP2PPacket(firstHello));

            Packet malformedSecondHello = new(CreateMalformedHelloData())
            {
                Protocol = Protocol.P2P,
                PacketType = P2PMessageCode.Hello,
            };

            Assert.DoesNotThrow(() => p2PProtocolHandler.HandleMessage(malformedSecondHello));

            _session.Received(1).InitiateDisconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
        }

        [Test]
        public void Second_hello_is_rejected_after_the_first_fails_to_deserialize()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 68));
            List<(string ProtocolCode, int Version)> requestedProtocols = RecordSubprotocolRequests(p2PProtocolHandler);

            Packet malformedFirstHello = new(CreateMalformedHelloData())
            {
                Protocol = Protocol.P2P,
                PacketType = P2PMessageCode.Hello,
            };
            using HelloMessage secondHello = CreateHello();

            Assert.Catch<RlpReaderException>(() => p2PProtocolHandler.HandleMessage(malformedFirstHello));
            Assert.DoesNotThrow(() => p2PProtocolHandler.HandleMessage(CreateP2PPacket(secondHello)));

            using (Assert.EnterMultipleScope())
            {
                _session.Received(1).InitiateDisconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
                Assert.That(requestedProtocols, Is.Empty,
                    "a Hello arriving after a malformed first attempt must not be negotiated");
            }
        }

        [Test]
        public void Too_many_add_capability_messages_disconnect()
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();

            for (int i = 0; i < 64; i++)
            {
                p2PProtocolHandler.HandleMessage(CreateP2PPacket(new AddCapabilityMessage(new Capability($"cap{i}", 1))));
            }

            p2PProtocolHandler.HandleMessage(CreateP2PPacket(new AddCapabilityMessage(new Capability("overflow", 1))));

            _session.Received(1).InitiateDisconnect(DisconnectReason.MessageLimitsBreached, Arg.Any<string>());
        }

        [TestCase(P2PMessageCode.Hello, 100, false, null)]
        [TestCase(P2PMessageCode.Hello, 100, true, DisconnectReason.BreachOfProtocol)]
        [TestCase(P2PMessageCode.Ping, 2048, true, null)]
        [TestCase(P2PMessageCode.Ping, 2049, true, DisconnectReason.MessageLimitsBreached)]
        [TestCase(P2PMessageCode.AddCapability, 100, true, null)]
        [TestCase(0x05, 1, true, DisconnectReason.BreachOfProtocol)]
        [TestCase(0x0F, 1, true, DisconnectReason.BreachOfProtocol)]
        public void Rejects_a_message_by_id_and_size_alone(int packetType, int size, bool afterHello, DisconnectReason? reason)
        {
            P2PProtocolHandler p2PProtocolHandler = CreateSession();
            p2PProtocolHandler.AddSupportedCapability(new Capability(Protocol.Eth, 68));
            if (afterHello)
            {
                using HelloMessage hello = CreateHello();
                p2PProtocolHandler.HandleMessage(CreateP2PPacket(hello));
                _session.ClearReceivedCalls();
            }

            bool rejected = p2PProtocolHandler.TryRejectMessage(packetType, size);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rejected, Is.EqualTo(reason is not null));
                if (reason is null) _session.DidNotReceiveWithAnyArgs().InitiateDisconnect(default, default!);
                else _session.Received(1).InitiateDisconnect(reason.Value, Arg.Any<string>());
            }
        }

        /// <summary>
        /// Creates a Packet from a P2P message by stripping the adaptive type byte,
        /// matching what the real network path produces for P2PProtocolHandler.HandleMessage(ZeroPacket).
        /// </summary>
        private Packet CreateP2PPacket<T>(T message) where T : P2PMessage
        {
            using DisposableByteBuffer data = _serializer.ZeroSerialize(message).AsDisposable();
            data.ReadByte();
            return new Packet(data.ReadAllBytesAsArray())
            {
                Protocol = message.Protocol,
                PacketType = (byte)message.PacketType,
            };
        }

        private static HelloMessage CreateHello() => new()
        {
            ClientId = string.Empty,
            Capabilities = new ArrayPoolList<Capability>(1) { new(Protocol.Eth, 68) },
            NodeId = TestItem.PublicKeyB,
        };

        /// <summary>
        /// A valid Hello, truncated mid-stream so its RLP list header no longer matches the payload -
        /// deserializing it throws, which is what the repeated-Hello guard must avoid triggering.
        /// </summary>
        private byte[] CreateMalformedHelloData()
        {
            using HelloMessage hello = CreateHello();
            using DisposableByteBuffer data = _serializer.ZeroSerialize(hello).AsDisposable();
            data.ReadByte(); // adaptive packet type
            byte[] full = data.ReadAllBytesAsArray();
            return full[..(full.Length / 2)];
        }
    }
}
