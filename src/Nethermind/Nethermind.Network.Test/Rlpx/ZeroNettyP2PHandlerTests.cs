// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using DotNetty.Buffers;
using DotNetty.Codecs;
using DotNetty.Common.Concurrency;
using DotNetty.Handlers.Timeout;
using DotNetty.Transport.Bootstrapping;
using DotNetty.Transport.Channels;
using DotNetty.Transport.Channels.Embedded;
using Nethermind.Config;
using Nethermind.Consensus.Scheduler;
using DotNetty.Transport.Channels.Sockets;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Analyzers;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V68;
using Nethermind.Network.P2P.Subprotocols.Eth.V69;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using Snappier;

namespace Nethermind.Network.Test.Rlpx;

public class ZeroNettyP2PHandlerTests
{
    public enum PeerPrivilege { None, Static, Trusted }

    [Test]
    public void Malformed_status_is_rejected_inside_transport(
        [Values(68, 69)] byte version, [Values] bool snappy, [Values] PeerPrivilege privilege, [Values] bool scalarIsList)
    {
        using PooledBufferLeakDetector detector = new();
        TestLogger logger = new() { IsDebug = false };
        OneLoggerLogManager logManager = new(new ILogger(logger));
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        Session session = CreateInitializedSession(logManager, privilege);
        MessageSerializationService serializer = new(
            SerializerInfo.Create(new StatusMessageSerializer()), SerializerInfo.Create(new StatusMessageSerializer69()));
        using Eth68ProtocolHandler protocol = CreateEthHandler(session, version, serializer, logManager);
        session.AddProtocolHandler(protocol);
        IProtocolRegistrar registrar = Substitute.For<IProtocolRegistrar>();
        protocol.Init(registrar);
        List<DisconnectEventArgs> disconnected = [];
        session.Disconnecting += (_, eventArgs) => disconnected.Add(eventArgs);
        ZeroNettyP2PHandler handler = new(session, logManager);
        if (snappy) handler.EnableSnappy();
        byte[] oversizedScalar = new byte[version == 68 ? 33 : 5];
        oversizedScalar.AsSpan().Fill(1);
        byte[] malformedScalar = scalarIsList ? RlpTestHelper.OfEmptyList : Rlp.Encode(oversizedScalar);
        byte[] forkId = RlpTestHelper.EncodeSequence(version == 68 ? Rlp.Encode(new byte[4]) : malformedScalar, RlpTestHelper.OfEmptyByteArray);
        byte[] payload = version == 68
            ? RlpTestHelper.EncodeSequence(Rlp.Encode(version), Rlp.Encode(1UL), malformedScalar,
                Rlp.Encode(TestItem.KeccakA), Rlp.Encode(TestItem.KeccakB), forkId)
            : RlpTestHelper.EncodeSequence(Rlp.Encode(version), Rlp.Encode(1UL), Rlp.Encode(TestItem.KeccakB),
                forkId, RlpTestHelper.OfEmptyByteArray, Rlp.Encode(1UL), Rlp.Encode(TestItem.KeccakA));
        bool limit = version == 68 && !scalarIsList;
        bool disconnect = limit || privilege == PeerPrivilege.None;
        DisconnectReason expectedReason = limit ? DisconnectReason.MessageLimitsBreached : DisconnectReason.BreachOfProtocol;
        NettyBufferPacket packet = snappy
            ? CreateCompressedPacket(detector.Allocator, payload, 0x10)
            : new NettyBufferPacket(detector.Allocator.Buffer().WriteBytes(payload)) { PacketType = 0x10 };
        try
        {
            handler.ChannelRead(context, packet);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(protocol.HeadHash, Is.Null);
                Assert.That(disconnected, Has.Count.EqualTo(disconnect ? 1 : 0));
                Assert.That(disconnected.Select(static args => args.DisconnectReason), Is.EqualTo(disconnect ? [expectedReason] : Array.Empty<DisconnectReason>()));
                Assert.That(disconnected.Select(static args => args.DisconnectType), Is.EqualTo(disconnect ? [DisconnectType.Local] : Array.Empty<DisconnectType>()));
                Assert.That(logger.LogList, Has.Some.Contains("Failed to deserialize message StatusMessage"));
                Assert.That(packet.ReferenceCount, Is.Zero);
            }
            registrar.DidNotReceiveWithAnyArgs().OnProtocolInitialized(default!, default!, default!);
            // A privileged peer's first malformed message is tolerated without passing the error on.
            context.DidNotReceive().FireExceptionCaught(Arg.Any<Exception>());
        }
        finally
        {
            handler.HandlerRemoved(context);
            session.MarkDisconnected(DisconnectReason.ClientQuitting, DisconnectType.Remote, "test cleanup");
            session.Dispose();
        }
    }

    [Test]
    public void Transport_rlp_limits_preserve_privileged_peer_policy([Values] bool snappy, [Values] PeerPrivilege privilege)
    {
        using PooledBufferLeakDetector detector = new();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303)
        {
            IsStatic = privilege == PeerPrivilege.Static,
            IsTrusted = privilege == PeerPrivilege.Trusted,
        });
        RlpLimitException exception = new("message exceeds decode limits");
        session.When(s => s.ReceiveMessage(Arg.Any<ZeroPacket>())).Do(_ => throw exception);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        if (snappy) handler.EnableSnappy();
        NettyBufferPacket packet = snappy
            ? CreateCompressedPacket(detector.Allocator, [0xc0], 0x10)
            : new NettyBufferPacket(detector.Allocator.Buffer().WriteByte(0xc0)) { PacketType = 0x10 };
        try
        {
            handler.ChannelRead(context, packet);
            if (privilege == PeerPrivilege.None)
            {
                session.Received(1).InitiateDisconnect(DisconnectReason.MessageLimitsBreached, Arg.Any<string>());
                context.DidNotReceive().FireExceptionCaught(Arg.Any<Exception>());
            }
            else
            {
                // A privileged peer's first malformed message is tolerated without passing the error on.
                session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
                context.DidNotReceive().FireExceptionCaught(Arg.Any<Exception>());
            }
            Assert.That(packet.ReferenceCount, Is.Zero);
        }
        finally
        {
            handler.HandlerRemoved(context);
        }
    }

    [Test]
    public void Rlp_limit_disconnect_is_preserved_without_a_second_disconnect([Values] bool snappy)
    {
        using PooledBufferLeakDetector detector = new();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        Session session = CreateInitializedSession(LimboLogs.Instance, PeerPrivilege.Trusted);
        IMessageSerializationService serializer = Substitute.For<IMessageSerializationService>();
        serializer.Deserialize<StatusMessage>(Arg.Any<ZeroPacket>()).Returns(_ => throw new RlpLimitException("status exceeds decode limits"));
        using Eth68ProtocolHandler protocol = CreateEthHandler(session, 68, serializer, LimboLogs.Instance);
        session.AddProtocolHandler(protocol);
        List<DisconnectEventArgs> disconnected = [];
        session.Disconnecting += (_, eventArgs) => disconnected.Add(eventArgs);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        if (snappy) handler.EnableSnappy();
        NettyBufferPacket packet = snappy
            ? CreateCompressedPacket(detector.Allocator, [0xc0], 0x10)
            : new NettyBufferPacket(detector.Allocator.Buffer().WriteByte(0xc0)) { PacketType = 0x10 };
        try
        {
            handler.ChannelRead(context, packet);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(disconnected.Select(static args => args.DisconnectReason), Is.EqualTo(new[] { DisconnectReason.MessageLimitsBreached }));
                Assert.That(disconnected.Select(static args => args.Details), Is.EqualTo(new[] { "status exceeds decode limits" }));
                Assert.That(packet.ReferenceCount, Is.Zero);
            }
            context.DidNotReceive().FireExceptionCaught(Arg.Any<Exception>());
        }
        finally
        {
            handler.HandlerRemoved(context);
            session.MarkDisconnected(DisconnectReason.ClientQuitting, DisconnectType.Remote, "test cleanup");
            session.Dispose();
        }
    }

    [Test]
    public void Internal_consumer_errors_are_not_handled_as_malformed_peer_data([Values] bool snappy, [Values] bool rlp)
    {
        using PooledBufferLeakDetector detector = new();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        Exception exception = rlp ? new TestInternalRlpReaderException() : new TestInternalNethermindException();
        session.When(s => s.ReceiveMessage(Arg.Any<ZeroPacket>())).Do(_ => throw exception);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        if (snappy) handler.EnableSnappy();
        NettyBufferPacket packet = snappy
            ? CreateCompressedPacket(detector.Allocator, [0xc0], 0x10)
            : new NettyBufferPacket(detector.Allocator.Buffer().WriteByte(0xc0)) { PacketType = 0x10 };
        try
        {
            Assert.That(Assert.Catch(() => handler.ChannelRead(context, packet)), Is.SameAs(exception));
            session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            Assert.That(packet.ReferenceCount, Is.Zero);
        }
        finally
        {
            handler.HandlerRemoved(context);
        }
    }

    [Test]
    public void Queued_disconnect_keeps_the_remote_reason_after_channel_closure()
    {
        EmbeddedChannel channel = new();
        Session session = new(30303, new Node(TestItem.PublicKeyB, "127.0.0.1", 30303),
            new NettyRlpxConnection(channel, LimboLogs.Instance), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance);
        session.Handshake(TestItem.PublicKeyB);
        session.Init(5, Substitute.For<IPacketSender>());
        MessageSerializationService serializer = new(SerializerInfo.Create(new DisconnectMessageSerializer()));
        P2PProtocolHandler p2p = new(session, new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 30303),
            Substitute.For<INodeStatsManager>(), serializer, RunImmediatelyScheduler.Instance, LimboLogs.Instance, new NetworkConfig());
        session.AddProtocolHandler(p2p);
        DisconnectEventArgs? disconnected = null;
        session.Disconnected += (_, args) => disconnected = args;
        IEventExecutor executor = Substitute.For<IEventExecutor>();
        Queue<Action> queued = new();
        bool defer = false;
        executor.GetNext().Returns(executor);
        executor.InEventLoop.Returns(_ => !defer);
        executor.When(x => x.Execute(Arg.Any<Action<object, object>>(), Arg.Any<object>(), Arg.Any<object>())).Do(call =>
        {
            Action action = () => call.ArgAt<Action<object, object>>(0)(call.ArgAt<object>(1), call.ArgAt<object>(2));
            if (defer) queued.Enqueue(action);
            else action();
        });
        channel.Pipeline.AddLast(executor, new ZeroNettyP2PHandler(session, LimboLogs.Instance));
        using DisconnectMessage message = new(EthDisconnectReason.TooManyPeers);
        IByteBuffer payload = serializer.ZeroSerialize(message);
        payload.ReadByte();
        NettyBufferPacket packet = new(payload) { PacketType = (byte)message.PacketType };
        session.InboundReceipts.Activate();
        session.InboundReceipts.Stamp(packet);
        try
        {
            defer = true;
            channel.WriteInbound(packet);
            channel.Pipeline.FireChannelInactive();
            session.MarkChannelClosed();
            Assert.That(disconnected, Is.Null);
            defer = false;
            while (queued.TryDequeue(out Action? action)) action();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(disconnected?.DisconnectReason, Is.EqualTo(DisconnectReason.TooManyPeers));
                Assert.That(disconnected?.DisconnectType, Is.EqualTo(DisconnectType.Remote));
                Assert.That(packet.ReferenceCount, Is.Zero);
            }
        }
        finally
        {
            defer = false;
            while (queued.TryDequeue(out Action? action)) action();
            channel.FinishAndReleaseAll();
            session.MarkDisconnected(DisconnectReason.ClientQuitting, DisconnectType.Remote, "test completed");
            session.Dispose();
        }
    }

    [Test]
    public void Receipt_completes_when_decoding_or_session_processing_throws([Values] bool malformedCompressed)
    {
        Session session = new(30303, new Node(TestItem.PublicKeyA, "127.0.0.1", 30303),
            Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance);
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(UnpooledByteBufferAllocator.Default);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        if (malformedCompressed) handler.EnableSnappy();
        NettyBufferPacket packet = new(Unpooled.WrappedBuffer(new byte[] { 0x80 }));
        session.InboundReceipts.Activate();
        session.InboundReceipts.Stamp(packet);
        long watermark = session.InboundReceipts.CaptureWatermark();
        try
        {
            if (malformedCompressed)
                Assert.That(() => handler.ChannelRead(context, packet), Throws.InstanceOf<CorruptedFrameException>());
            else
                Assert.That(() => handler.ChannelRead(context, packet), Throws.InstanceOf<InvalidOperationException>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(packet.ReferenceCount, Is.Zero);
                Assert.That(session.InboundReceipts.HasCompleted(watermark), Is.True);
                Assert.That(session.InboundReceipts.IsClosed, Is.False);
            }
        }
        finally
        {
            handler.HandlerRemoved(context);
            session.MarkDisconnected(DisconnectReason.ClientQuitting, DisconnectType.Local, "test completed");
            session.Dispose();
        }
    }

    [Test]
    [TestCaseSource(nameof(ExceptionDisconnectCases))]
    public void When_exception_is_thrown_send_disconnect_message(Exception exception, DisconnectReason expectedReason)
    {
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        IChannelHandlerContext channelHandlerContext = Substitute.For<IChannelHandlerContext>();
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);

        handler.ExceptionCaught(channelHandlerContext, exception);

        session.Received().InitiateDisconnect(expectedReason, Arg.Any<string>());
    }

    private static IEnumerable<TestCaseData> ExceptionDisconnectCases()
    {
        yield return new TestCaseData(new Exception(), DisconnectReason.Exception).SetName("Generic_exception_uses_generic_reason");
        yield return new TestCaseData(new CorruptedFrameException("malformed frame"), DisconnectReason.Exception).SetName("Corrupted_frame_uses_generic_reason");
        yield return new TestCaseData(new RlpReaderException("malformed message"), DisconnectReason.BreachOfProtocol).SetName("Malformed_RLP_is_a_protocol_breach");
        yield return new TestCaseData(new RlpLimitException("message exceeds decode limits"), DisconnectReason.MessageLimitsBreached).SetName("RLP_limit_uses_message_limits_reason");
        yield return new TestCaseData(new SocketException((int)SocketError.ConnectionReset), DisconnectReason.ConnectionReset).SetName("Connection_reset_uses_connection_reset_reason");
    }

    [TestCaseSource(nameof(ExpectedCommunicationExceptions))]
    public void Expected_communication_exception_is_logged_at_trace(Exception exception)
    {
        TestLogger logger = new() { IsDebug = false };
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, new OneLoggerLogManager(new ILogger(logger)));

        handler.ExceptionCaught(Substitute.For<IChannelHandlerContext>(), exception);

        Assert.That(logger.LogList, Has.Some.Contains(exception.GetType().Name));
    }

    private static IEnumerable<TestCaseData> ExpectedCommunicationExceptions()
    {
        yield return new TestCaseData(new RlpReaderException("malformed message")).SetName("RLP_exception_is_logged_at_trace");
        yield return new TestCaseData(ReadTimeoutException.Instance).SetName("Read_timeout_is_logged_at_trace");
    }

    [Test]
    public void When_corrupted_frame_is_received_from_privileged_peer_then_keep_session([Values] bool isStatic)
    {
        ISession session = CreatePrivilegedSession(isStatic);
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        IChannelHandlerContext channelHandlerContext = Substitute.For<IChannelHandlerContext>();
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        CorruptedFrameException exception = new("malformed frame");

        handler.ExceptionCaught(channelHandlerContext, exception);

        session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        channelHandlerContext.Received().FireExceptionCaught(exception);
    }

    [Test]
    public void When_unknown_socket_exception_is_received_from_privileged_peer_then_forward_exception([Values] bool isStatic)
    {
        ISession session = CreatePrivilegedSession(isStatic);
        IChannelHandlerContext channelHandlerContext = Substitute.For<IChannelHandlerContext>();
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        SocketException exception = new((int)SocketError.ConnectionAborted);

        handler.ExceptionCaught(channelHandlerContext, exception);

        using (Assert.EnterMultipleScope())
        {
            session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            channelHandlerContext.Received().FireExceptionCaught(exception);
            channelHandlerContext.DidNotReceive().CloseAsync();
        }
    }

    [Test]
    public async Task When_transport_resets_with_handler_active_but_without_crypto_handshake_then_close_transport([Values] bool isStatic)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int listeningPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        ISession session = CreatePrivilegedSession(isStatic);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        IEventLoopGroup group = new MultithreadEventLoopGroup(1);
        IChannel? channel = null;

        try
        {
            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            channel = await new Bootstrap()
                .Group(group)
                .Channel<TcpSocketChannel>()
                .Handler(new P2PHandlerInitializer(handler))
                .ConnectAsync(new IPEndPoint(IPAddress.Loopback, listeningPort));

            using Socket accepted = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));
            accepted.LingerState = new LingerOption(true, 0);
            accepted.Dispose();

            await channel.CloseCompletion.WaitAsync(TimeSpan.FromSeconds(5));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(channel.Open, Is.False);
                session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            }
        }
        finally
        {
            if (channel is not null)
            {
                await channel.CloseAsync();
            }

            await group.ShutdownGracefullyAsync(TimeSpan.Zero, TimeSpan.FromSeconds(1));
        }
    }

    [Test]
    public async Task When_internal_nethermind_exception_is_thrown__then_do_not_disconnect_session()
    {
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        IChannelHandlerContext channelHandlerContext = Substitute.For<IChannelHandlerContext>();
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);

        handler.ExceptionCaught(channelHandlerContext, new TestInternalNethermindException());

        await channelHandlerContext.DidNotReceive().DisconnectAsync();
    }

    [Test]
    [TestCaseSource(nameof(MalformedSnappyPayloads))]
    public void When_malformed_snappy_data_then_throw_corrupted_frame(byte[] msg)
    {
        IByteBufferAllocator allocator = Substitute.For<IByteBufferAllocator>();
        IChannelHandlerContext channelHandlerContext = Substitute.For<IChannelHandlerContext>();
        channelHandlerContext.Allocator.Returns(allocator);

        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();

        IByteBuffer buff = Unpooled.Buffer(2);
        buff.WriteBytes(msg);
        NettyBufferPacket packet = new(buff);

        Assert.That(() => handler.ChannelRead(channelHandlerContext, packet), Throws.InstanceOf<CorruptedFrameException>());

        session.DidNotReceive().ReceiveMessage(Arg.Any<NettyBufferPacket>());
        allocator.DidNotReceive().Buffer(Arg.Any<int>());
        Assert.That(packet.ReferenceCount, Is.Zero, "the inbound packet must be released even when decoding throws");
    }

    private static IEnumerable<TestCaseData> MalformedSnappyPayloads()
    {
        yield return new TestCaseData(new byte[] { 0x80 }).SetName("Invalid_length_varint");
        yield return new TestCaseData(new byte[] { 0x01 }).SetName("Missing_literal_data");
        yield return new TestCaseData(new byte[] { 0x01, 0x04, 0x41, 0x42 }).SetName("Literal_exceeds_declared_length");
        yield return new TestCaseData(new byte[] { 0x01, 0x00, 0x41, 0x01 }).SetName("Incomplete_tag_after_declared_length");
        yield return new TestCaseData(new byte[] { 0x00, 0x00 }).SetName("Suffix_after_zero_length_block");
        yield return new TestCaseData(new byte[] { 0x80, 0x80, 0x80, 0x08 }).SetName("Declared_length_cannot_be_represented_by_payload");
        yield return new TestCaseData(new byte[] { 0xff, 0xff, 0xff, 0xff, 0x0f }).SetName("Declared_length_overflows_int");
        // A frame sized exactly to its packet type prefix leaves no content bytes at all.
        yield return new TestCaseData(Array.Empty<byte>()).SetName("Empty_payload");
        foreach ((string hex, string name) in new (string, string)[]
        {
            ("0b00a51d01", "Copy1_overruns_declared_length_by_one"),
            ("4000a5fe0100", "Copy2_overruns_declared_length_by_one"),
            ("4000a5ff01000000", "Copy4_overruns_declared_length_by_one"),
            ("0c00a51d", "Copy1_missing_offset"),
            ("4100a5fe", "Copy2_missing_offset"),
            ("4100a5fe01", "Copy2_truncated_offset"),
            ("4100a5ff", "Copy4_missing_offset"),
            ("4100a5ff01", "Copy4_one_offset_byte"),
            ("4100a5ff0100", "Copy4_two_offset_bytes"),
            ("4100a5ff010000", "Copy4_three_offset_bytes"),
            ("0c00a51d00", "Copy1_zero_offset"),
            ("4100a5fe0200", "Copy2_offset_exceeds_history"),
            ("4100a5ffffffffff", "Copy4_offset_exceeds_history"),
            ("01f0", "Literal_missing_one_byte_length"),
            ("01f4ff", "Literal_truncated_two_byte_length"),
            ("01f8ffff", "Literal_truncated_three_byte_length"),
            ("01fcffffff", "Literal_truncated_four_byte_length"),
            ("01fcffffff7f", "Literal_length_overflows_signed_int"),
            ("01fcffffffff", "Literal_length_plus_one_overflows_uint")
        })
        {
            yield return new TestCaseData(Convert.FromHexString(hex)).SetName(name);
        }
    }

    [Test]
    [TestCaseSource(nameof(SnappyPayloadsExceedingMaxLength))]
    public void When_message_exceeds_max_size_then_disconnect_with_breach_of_protocol(byte[] data)
    {
        IByteBufferAllocator allocator = Substitute.For<IByteBufferAllocator>();
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        IChannelHandlerContext channelHandlerContext = Substitute.For<IChannelHandlerContext>();
        channelHandlerContext.Allocator.Returns(allocator);

        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();

        IByteBuffer content = Unpooled.WrappedBuffer(data);
        NettyBufferPacket packet = new(content);

        handler.ChannelRead(channelHandlerContext, packet);

        session.Received().InitiateDisconnect(DisconnectReason.BreachOfProtocol, "Max message size exceeded");
        session.DidNotReceive().ReceiveMessage(Arg.Any<NettyBufferPacket>());
        allocator.DidNotReceive().Buffer(Arg.Any<int>());
        Assert.That(packet.ReferenceCount, Is.Zero, "the inbound packet must be released after disconnecting");
    }

    [Test]
    public void When_received_packet_exceeds_max_size_then_disconnect_whether_snappy_is_enabled_or_not([Values] bool snappy)
    {
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        IChannelHandlerContext channelHandlerContext = Substitute.For<IChannelHandlerContext>();
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        if (snappy) handler.EnableSnappy();

        NettyBufferPacket packet = new(Unpooled.WrappedBuffer(new byte[SnappyParameters.MaxSnappyLength + 1]));

        handler.ChannelRead(channelHandlerContext, packet);

        session.Received().InitiateDisconnect(DisconnectReason.BreachOfProtocol, "Max message size exceeded");
        session.DidNotReceive().ReceiveMessage(Arg.Any<NettyBufferPacket>());
        Assert.That(packet.ReferenceCount, Is.Zero, "the inbound packet must be released after disconnecting");
    }

    [Test]
    public void Does_not_decompress_a_message_the_session_rejects()
    {
        const int uncompressedLength = 1024 * 1024;
        IByteBufferAllocator allocator = Substitute.For<IByteBufferAllocator>();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        session.TryRejectMessage(0x10, uncompressedLength).Returns(true);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        NettyBufferPacket packet = new(Unpooled.WrappedBuffer(Snappy.CompressToArray(new byte[uncompressedLength]))) { PacketType = 0x10 };

        handler.ChannelRead(context, packet);

        session.Received(1).TryRejectMessage(0x10, uncompressedLength);
        session.DidNotReceive().ReceiveMessage(Arg.Any<ZeroPacket>());
        allocator.DidNotReceiveWithAnyArgs().Buffer(default);
        Assert.That(packet.ReferenceCount, Is.Zero);
    }

    private static IEnumerable<TestCaseData> SnappyPayloadsExceedingMaxLength()
    {
        yield return new TestCaseData(Snappy.CompressToArray(Enumerable.Repeat<byte>(0, SnappyParameters.MaxSnappyLength + 1).ToArray()))
            .SetName("Declared_length_exceeds_limit");
    }

    [Test]
    public void Snappy_releases_buffers_when_consumer_finishes([Values] bool retain, [Values] bool throws)
    {
        using PooledBufferLeakDetector detector = new();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        byte[] payload = [1, 2, 3, 4, 5];
        NettyBufferPacket? received = null;
        session.When(s => s.ReceiveMessage(Arg.Any<NettyBufferPacket>())).Do(call =>
        {
            received = call.Arg<NettyBufferPacket>();
            if (retain) received.Retain();
            AssertPacket(received, payload, 7);
            if (throws) throw new InvalidOperationException("Consumer failed");
        });
        NettyBufferPacket input = CreateCompressedPacket(detector.Allocator, payload, 7);
        try
        {
            if (throws)
                Assert.That(() => handler.ChannelRead(context, input), Throws.TypeOf<InvalidOperationException>());
            else
                handler.ChannelRead(context, input);

            handler.HandlerRemoved(context);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(input.ReferenceCount, Is.Zero);
                Assert.That(received, Is.Not.Null);
            }
            Assert.That(received!.ReferenceCount, Is.EqualTo(retain ? 1 : 0));
            if (retain) AssertPacket(received, payload, 7);
        }
        finally
        {
            handler.HandlerRemoved(context);
            if (retain) received?.Release();
        }
    }

    [Test]
    public void Snappy_decodes_into_offset_output_and_recovers_after_malformed_message(
        [Values(0, 1, 17, 65536)] int length, [Values] bool repeated)
    {
        using PooledBufferLeakDetector detector = new();
        using DisposableByteBuffer backing = detector.Allocator.Buffer(length + 43).AsDisposable();
        backing.Array.AsSpan(backing.ArrayOffset, backing.Capacity).Fill(0xa5);
        IByteBuffer output = backing.Slice(7, length + 4).Clear();
        output.WriteInt(0x12345678).SkipBytes(4);
        IByteBufferAllocator allocator = Substitute.For<IByteBufferAllocator>();
        allocator.Buffer(length).Returns(_ => (IByteBuffer)output.Retain());
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        byte[] payload = new byte[length];
        if (repeated) payload.AsSpan().Fill(42);
        else new Random(42).NextBytes(payload);
        session.When(s => s.ReceiveMessage(Arg.Any<NettyBufferPacket>()))
            .Do(call => AssertPacket(call.Arg<NettyBufferPacket>(), payload, 7));

        for (int i = 0; i < 2; i++)
        {
            output.SetWriterIndex(4);
            handler.ChannelRead(context, CreateCompressedPacket(detector.Allocator, payload, 7));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(output.GetInt(0), Is.EqualTo(0x12345678), "output prefix must remain intact");
                Assert.That(backing.Array.AsSpan(backing.ArrayOffset, 7).ToArray(), Is.All.EqualTo(0xa5));
                Assert.That(backing.Array.AsSpan(backing.ArrayOffset + length + 11, 32).ToArray(), Is.All.EqualTo(0xa5));
            }
            NettyBufferPacket malformed = new(Unpooled.WrappedBuffer(new byte[] { 1 }));
            Assert.That(() => handler.ChannelRead(context, malformed), Throws.InstanceOf<CorruptedFrameException>());
            Assert.That(malformed.ReferenceCount, Is.Zero);
        }
        session.Received(2).ReceiveMessage(Arg.Any<NettyBufferPacket>());
    }

    [Test]
    public void Snappy_releases_output_when_writer_fails_and_accepts_next_message()
    {
        using PooledBufferLeakDetector detector = new();
        IByteBuffer failedOutput = detector.Allocator.Buffer(1, 1);
        IByteBufferAllocator allocator = Substitute.For<IByteBufferAllocator>();
        int allocations = 0;
        allocator.Buffer(5).Returns(_ => allocations++ == 0 ? failedOutput : detector.Allocator.Buffer(5));
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        byte[] payload = [1, 2, 3, 4, 5];
        NettyBufferPacket input = CreateCompressedPacket(detector.Allocator, payload, 7);

        Assert.That(() => handler.ChannelRead(context, input), Throws.InstanceOf<IndexOutOfRangeException>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(input.ReferenceCount, Is.Zero);
            Assert.That(failedOutput.ReferenceCount, Is.Zero);
        }
        session.DidNotReceive().ReceiveMessage(Arg.Any<NettyBufferPacket>());
        session.When(s => s.ReceiveMessage(Arg.Any<NettyBufferPacket>()))
            .Do(call => AssertPacket(call.Arg<NettyBufferPacket>(), payload, 7));
        handler.ChannelRead(context, CreateCompressedPacket(detector.Allocator, payload, 7));
        handler.HandlerRemoved(context);
        session.Received(1).ReceiveMessage(Arg.Any<NettyBufferPacket>());
    }

    public enum RetainedConsumer { Packet, Slice, MemoryOwner }

    [Test]
    public void Retained_snappy_message_survives_later_messages([Values] RetainedConsumer consumer)
    {
        using PooledBufferLeakDetector detector = new();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        NettyBufferPacket? retained = null;
        NettyBufferMemoryOwner? owner = null;
        IByteBuffer? retainedBuffer = null;
        session.When(s => s.ReceiveMessage(Arg.Any<NettyBufferPacket>())).Do(call =>
        {
            NettyBufferPacket packet = call.Arg<NettyBufferPacket>();
            if (retainedBuffer is null)
            {
                retainedBuffer = packet.Buffer;
                if (consumer == RetainedConsumer.MemoryOwner)
                    owner = new NettyBufferMemoryOwner(packet.Buffer);
                else if (consumer == RetainedConsumer.Slice)
                    retained = new NettyBufferPacket(packet.Buffer.RetainedSlice()) { PacketType = packet.PacketType };
                else
                {
                    packet.Retain();
                    retained = packet;
                }
            }
            else
            {
                Assert.That(packet.Buffer, Is.Not.SameAs(retainedBuffer));
                AssertPacket(packet, [9, 8, 7], 8);
            }
        });
        try
        {
            handler.ChannelRead(context, CreateCompressedPacket(detector.Allocator, [1, 2, 3], 7));
            handler.ChannelRead(context, CreateCompressedPacket(detector.Allocator, [9, 8, 7], 8));
            session.Received(2).ReceiveMessage(Arg.Any<NettyBufferPacket>());
            if (owner is not null)
            {
                Assert.That(owner.Memory, Is.SequenceEqualTo(new byte[] { 1, 2, 3 }));
                owner.Dispose();
                Assert.That(retainedBuffer!.ReferenceCount, Is.Zero);
            }
            else AssertPacket(retained!, [1, 2, 3], 7);
        }
        finally
        {
            handler.HandlerRemoved(context);
            retained?.Release();
            owner?.Dispose();
        }
    }

    [Test]
    public void Decoded_transaction_survives_snappy_output_reuse()
    {
        using PooledBufferLeakDetector detector = new();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        Transaction source = new()
        {
            Data = new byte[] { 1, 2, 3, 4 },
            GasLimit = 21000,
            Signature = new Signature(1, 2, 27)
        };
        Hash256 expectedHash = Keccak.Compute(TxDecoder.Instance.Encode(source));
        TransactionsMessageSerializer serializer = new();
        using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(1) { source });
        using DisposableByteBuffer encoded = detector.Allocator.Buffer(256).AsDisposable();
        serializer.Serialize(encoded, message);
        byte[] payload = encoded.ReadAllBytesAsArray();
        Transaction? decoded = null;
        IByteBuffer? firstBuffer = null;
        session.When(s => s.ReceiveMessage(Arg.Any<NettyBufferPacket>())).Do(call =>
        {
            NettyBufferPacket packet = call.Arg<NettyBufferPacket>();
            if (decoded is null)
            {
                firstBuffer = packet.Buffer;
                using TransactionsMessage received = serializer.Deserialize(packet.Buffer);
                decoded = received.Transactions[0].Transaction;
            }
            else
            {
                Assert.That(packet.Buffer, Is.SameAs(firstBuffer), "Overwrite the actual decoder input storage.");
                AssertPacket(packet, payload, 8);
            }
        });
        try
        {
            handler.ChannelRead(context, CreateCompressedPacket(detector.Allocator, payload, 7));
            Array.Fill(payload, (byte)0xa5);
            handler.ChannelRead(context, CreateCompressedPacket(detector.Allocator, payload, 8));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded!.Data, Is.SequenceEqualTo(new byte[] { 1, 2, 3, 4 }));
                // Read Hash only after reuse so its delayed preimage must survive the overwrite.
                Assert.That(decoded.Hash, Is.EqualTo(expectedHash));
            }
        }
        finally
        {
            handler.HandlerRemoved(context);
            if (decoded is not null) TxDecoder.TxObjectPool.Return(decoded);
        }
    }

    [Test]
    public void Snappy_reuses_bounded_output_and_resets_readable_range(
        [Values(1, 65536, 65537)] int length, [Values] bool secondTracked)
    {
        using PooledBufferLeakDetector detector = new();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        IByteBuffer? first = null;
        NettyBufferPacket? firstPacket = null;
        byte[] payload = new byte[length];
        new Random(42).NextBytes(payload);
        DateTimeOffset firstReceipt = DateTimeOffset.UnixEpoch.AddSeconds(10);
        session.When(s => s.ReceiveMessage(Arg.Any<NettyBufferPacket>())).Do(call =>
        {
            NettyBufferPacket packet = call.Arg<NettyBufferPacket>();
            if (first is null)
            {
                first = packet.Buffer;
                firstPacket = packet;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(packet.ReceiptSequence, Is.EqualTo(42));
                    Assert.That(packet.ReceivedAt, Is.EqualTo(firstReceipt));
                }
                AssertPacket(packet, payload, 7);
                packet.Protocol = "eth";
                packet.Buffer.SkipBytes(length);
                packet.Buffer.MarkReaderIndex().MarkWriterIndex();
            }
            else
            {
                AssertPacket(packet, [9, 8, 7], 8);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(packet.ReceiptSequence, Is.EqualTo(secondTracked ? 83 : 0));
                    Assert.That(packet.ReceivedAt, Is.EqualTo(secondTracked ? firstReceipt.AddSeconds(1) : (DateTimeOffset?)null));
                    Assert.That(packet.Protocol, Is.Null, "protocol resolution from the previous message must not survive reuse");
                    Assert.That(ReferenceEquals(firstPacket, packet), Is.EqualTo(length == 65536));
                    Assert.That(ReferenceEquals(first, packet.Buffer), Is.EqualTo(length == 65536));
                }
                packet.Buffer.SkipBytes(1).ResetReaderIndex();
                AssertPacket(packet, [9, 8, 7], 8);
                packet.Buffer.ResetWriterIndex();
                Assert.That(packet.Buffer.WriterIndex, Is.Zero);
            }
        });
        try
        {
            ZeroPacket firstInput = CreateCompressedPacket(detector.Allocator, payload, 7);
            firstInput.ReceiptSequence = 42;
            firstInput.ReceivedAt = firstReceipt;
            handler.ChannelRead(context, firstInput);
            if (length > 65536) Assert.That(first!.ReferenceCount, Is.Zero);
            NettyBufferPacket malformed = new(Unpooled.WrappedBuffer(new byte[] { 1 }));
            Assert.That(() => handler.ChannelRead(context, malformed), Throws.InstanceOf<CorruptedFrameException>());
            Assert.That(malformed.ReferenceCount, Is.Zero);
            ZeroPacket secondInput = CreateCompressedPacket(detector.Allocator, [9, 8, 7], 8);
            secondInput.ReceiptSequence = secondTracked ? 83 : 0;
            secondInput.ReceivedAt = secondTracked ? firstReceipt.AddSeconds(1) : null;
            handler.ChannelRead(context, secondInput);
        }
        finally
        {
            handler.HandlerRemoved(context);
        }
    }

    [Test]
    public void Snappy_reentrant_delivery_does_not_overwrite_outer_message()
    {
        using PooledBufferLeakDetector detector = new();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        session.When(s => s.ReceiveMessage(Arg.Any<NettyBufferPacket>())).Do(call =>
        {
            NettyBufferPacket packet = call.Arg<NettyBufferPacket>();
            if (packet.PacketType == 7)
            {
                handler.ChannelRead(context, CreateCompressedPacket(detector.Allocator, [9, 8, 7], 8));
                AssertPacket(packet, [1, 2, 3], 7);
            }
            else AssertPacket(packet, [9, 8, 7], 8);
        });
        try
        {
            handler.ChannelRead(context, CreateCompressedPacket(detector.Allocator, [1, 2, 3], 7));
            session.Received(2).ReceiveMessage(Arg.Any<NettyBufferPacket>());
        }
        finally
        {
            handler.HandlerRemoved(context);
        }
    }

    [Test]
    public void Snappy_cleanup_releases_output_even_during_callback([Values] bool inactive, [Values] bool duringCallback)
    {
        using PooledBufferLeakDetector detector = new();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        IByteBuffer? output = null;
        void Cleanup()
        {
            if (inactive) handler.ChannelInactive(context);
            else handler.HandlerRemoved(context);
        }
        session.When(s => s.ReceiveMessage(Arg.Any<NettyBufferPacket>())).Do(call =>
        {
            NettyBufferPacket packet = call.Arg<NettyBufferPacket>();
            output = packet.Buffer;
            if (duringCallback) Cleanup();
            AssertPacket(packet, [1, 2, 3], 7);
        });
        try
        {
            handler.ChannelRead(context, CreateCompressedPacket(detector.Allocator, [1, 2, 3], 7));
            Cleanup();
            Assert.That(output!.ReferenceCount, Is.Zero);
        }
        finally
        {
            handler.HandlerRemoved(context);
        }
    }

    [Test]
    public void Truncated_snappy_blocks_do_not_publish_or_poison_reused_output(
        [Values(17, 128, 1024, 65537)] int length)
    {
        using PooledBufferLeakDetector detector = new();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        byte[] payload = new byte[length];
        Random random = new(13592);
        random.NextBytes(payload);
        byte[] compressed = Snappy.CompressToArray(payload);
        int delivered = 0;
        session.When(s => s.ReceiveMessage(Arg.Any<NettyBufferPacket>())).Do(call =>
        {
            AssertPacket(call.Arg<NettyBufferPacket>(), payload, 7);
            delivered++;
        });
        try
        {
            for (int i = 0; i < 32; i++)
            {
                int truncatedLength = i == 0 ? 0 : i == 1 ? compressed.Length - 1 : random.Next(compressed.Length);
                // Bytes beyond WriterIndex remain present, but must never complete the truncated block.
                IByteBuffer buffer = detector.Allocator.Buffer(compressed.Length + 7).WriteZero(7).WriteBytes(compressed);
                buffer.SetIndex(7, 7 + truncatedLength);
                NettyBufferPacket malformed = new(buffer);
                Assert.That(() => handler.ChannelRead(context, malformed), Throws.InstanceOf<CorruptedFrameException>(), $"cut {truncatedLength}");
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(malformed.ReferenceCount, Is.Zero);
                    Assert.That(delivered, Is.EqualTo(i));
                }
                handler.ChannelRead(context, CreateCompressedPacket(detector.Allocator, payload, 7));
                Assert.That(delivered, Is.EqualTo(i + 1));
            }
        }
        finally
        {
            handler.HandlerRemoved(context);
        }
    }

    [Test]
    public void Snappy_accepts_declared_length_at_limit([Values(-1, 0)] int delta)
    {
        using PooledBufferLeakDetector detector = new();
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(detector.Allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        byte[] payload = new byte[SnappyParameters.MaxSnappyLength + delta];
        payload.AsSpan().Fill(0xa5);
        session.When(s => s.ReceiveMessage(Arg.Any<NettyBufferPacket>()))
            .Do(call => AssertPacket(call.Arg<NettyBufferPacket>(), payload, 7));
        try
        {
            handler.ChannelRead(context, CreateCompressedPacket(detector.Allocator, payload, 7));
            session.Received(1).ReceiveMessage(Arg.Any<NettyBufferPacket>());
            session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        }
        finally
        {
            handler.HandlerRemoved(context);
        }
    }

    [TestCase("0c00a51d01", 12)]
    [TestCase("4100a5fe0100", 65)]
    [TestCase("4100a5ff01000000", 65)]
    public void Snappy_maximum_length_copy_tags_support_overlapping_offset_one(string hex, int length)
        => AssertRawSnappyBlock(Convert.FromHexString(hex), length, valid: true);

    [Test]
    public void Snappy_overlapping_copies_end_at_output_limit_or_overrun_by_one([Values] bool overrun)
    {
        const int length = SnappyParameters.MaxSnappyLength;
        int fullCopies = (length - 1) / 64;
        byte[] encoded = new byte[6 + (fullCopies + 1) * 3];
        // Raw Snappy: 16 MiB varint, one literal, then offset-one COPY_2 commands.
        new byte[] { 0x80, 0x80, 0x80, 0x08, 0x00, 0xa5 }.CopyTo(encoded, 0);
        for (int offset = 6; offset < encoded.Length; offset += 3)
        {
            encoded[offset] = 0xfe;
            encoded[offset + 1] = 1;
        }
        if (!overrun) encoded[^3] = 0xfa; // Final copy is 63 bytes, completing exactly 16 MiB.
        AssertRawSnappyBlock(encoded, length, valid: !overrun);
    }

    private static void AssertRawSnappyBlock(byte[] encoded, int length, bool valid)
    {
        using PooledBufferLeakDetector detector = new();
        IByteBufferAllocator allocator = Substitute.For<IByteBufferAllocator>();
        allocator.Buffer(Arg.Any<int>()).Returns(call => detector.Allocator.Buffer(call.Arg<int>()));
        IChannelHandlerContext context = Substitute.For<IChannelHandlerContext>();
        context.Allocator.Returns(allocator);
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        ZeroNettyP2PHandler handler = new(session, LimboLogs.Instance);
        handler.EnableSnappy();
        int delivered = 0;
        session.When(s => s.ReceiveMessage(Arg.Any<NettyBufferPacket>())).Do(call =>
        {
            ReadOnlySpan<byte> content = call.Arg<NettyBufferPacket>().Content;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(content.Length, Is.EqualTo(length));
                Assert.That(content.IndexOfAnyExcept((byte)0xa5), Is.EqualTo(-1));
            }
            delivered++;
        });
        NettyBufferPacket packet = new(detector.Allocator.Buffer(encoded.Length + 7).WriteZero(7).WriteBytes(encoded).SkipBytes(7));
        try
        {
            if (valid)
            {
                handler.ChannelRead(context, packet);
            }
            else
            {
                Assert.That(() => handler.ChannelRead(context, packet), Throws.InstanceOf<CorruptedFrameException>());
                allocator.DidNotReceive().Buffer(Arg.Any<int>());
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(delivered, Is.EqualTo(valid ? 1 : 0));
                Assert.That(packet.ReferenceCount, Is.Zero);
            }
        }
        finally
        {
            handler.HandlerRemoved(context);
        }
    }

    private static NettyBufferPacket CreateCompressedPacket(IByteBufferAllocator allocator, byte[] payload, byte packetType)
    {
        IByteBuffer buffer = allocator.Buffer();
        buffer.WriteInt(0x12345678);
        buffer.WriteBytes(Snappy.CompressToArray(payload));
        buffer.SkipBytes(4);
        return new NettyBufferPacket(buffer) { PacketType = packetType };
    }

    private static Session CreateInitializedSession(ILogManager logManager, PeerPrivilege privilege)
    {
        Node node = new(TestItem.PublicKeyA, "127.0.0.1", 30303)
        {
            IsStatic = privilege == PeerPrivilege.Static,
            IsTrusted = privilege == PeerPrivilege.Trusted
        };
        Session session = new(30303, node, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance, logManager);
        IProtocolHandler p2p = Substitute.For<IProtocolHandler>();
        p2p.ProtocolCode.Returns(Protocol.P2P);
        p2p.Name.Returns(Protocol.P2P);
        p2p.MessageIdSpaceSize.Returns(0x10);
        session.AddProtocolHandler(p2p);
        session.Handshake(TestItem.PublicKeyA);
        session.Init(5, Substitute.For<IPacketSender>());
        return session;
    }

    private static Eth68ProtocolHandler CreateEthHandler(ISession session, byte version,
        IMessageSerializationService serializer, ILogManager logManager)
    {
        INodeStatsManager stats = Substitute.For<INodeStatsManager>();
        ISyncServer sync = Substitute.For<ISyncServer>();
        BlockHeader head = Build.A.BlockHeader.TestObject;
        sync.Head.Returns(head);
        sync.Genesis.Returns(head);
        ITxPool txPool = Substitute.For<ITxPool>();
        IGossipPolicy gossip = Substitute.For<IGossipPolicy>();
        IForkInfo forks = Substitute.For<IForkInfo>();
        ITxPoolConfig txConfig = Substitute.For<ITxPoolConfig>();
        IChainHeadSpecProvider spec = Substitute.For<IChainHeadSpecProvider>();
        return version == 68
            ? new Eth68ProtocolHandler(session, serializer, stats, sync, RunImmediatelyScheduler.Instance,
                txPool, gossip, forks, logManager, txConfig, spec)
            : new Eth69ProtocolHandler(session, serializer, stats, sync, RunImmediatelyScheduler.Instance,
                txPool, gossip, forks, logManager, txConfig, spec);
    }

    private static void AssertPacket(ZeroPacket packet, byte[] payload, byte packetType)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(packet.Content.ToArray(), Is.EqualTo(payload));
            Assert.That(packet.PacketType, Is.EqualTo(packetType));
        }
    }

    private static ISession CreatePrivilegedSession(bool isStatic)
    {
        Node node = new(TestItem.PublicKeyA, "127.0.0.1", 30303)
        {
            IsStatic = isStatic,
            IsTrusted = !isStatic
        };
        ISession session = Substitute.For<ISession>();
        session.InboundReceipts.Returns(PacketReceiptTracker.Closed);
        session.Node.Returns(node);
        return session;
    }

    private sealed class P2PHandlerInitializer(ZeroNettyP2PHandler handler) : ChannelInitializer<IChannel>
    {
        protected override void InitChannel(IChannel channel) => channel.Pipeline.AddLast(handler);
    }

    private class TestInternalNethermindException : Exception, IInternalNethermindException
    {

    }

    [Test]
    public void Peer_decoding_errors_disconnect_ordinary_peers_and_repeat_offenders([Values(0, 1, 2)] int privilege)
    {
        using Context context = new(privilege);
        context.ReportInvalidPeerMessage();
        Assert.That(context.Session.IsClosing, Is.EqualTo(privilege == 0));
        if (privilege != 0)
        {
            using Context restarted = new(privilege);
            restarted.ReportInvalidPeerMessage();
            Assert.That(restarted.Session.IsClosing, Is.False, "the count belongs to one session");
            context.ReportInvalidPeerMessage();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(context.Session.IsClosing, Is.True);
                Assert.That(restarted.Session.IsClosing, Is.False);
            }
        }
        Assert.That(context.Reason, Is.EqualTo(DisconnectReason.BreachOfProtocol));
    }

    [Test]
    public void A_single_privileged_violation_allows_a_later_honest_ping([Values(1, 2)] int privilege)
    {
        using Context context = new(privilege);
        context.ReportInvalidPeerMessage();
        Assert.That(context.Session.IsClosing, Is.False);
        NettyBufferPacket ping = new(Unpooled.WrappedBuffer(new byte[] { 0xc0 })) { PacketType = P2PMessageCode.Ping };
        context.Handler.ChannelRead(context.ChannelContext, ping);
        context.Sender.Received(1).Enqueue(Arg.Any<PongMessage>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Session.IsClosing, Is.False);
            Assert.That(ping.ReferenceCount, Is.Zero);
        }
    }

    [Test]
    public void Internal_rlp_faults_do_not_count_as_remote_violations([Values(0, 1, 2)] int privilege)
    {
        using Context context = new(privilege);
        context.Handler.ExceptionCaught(context.ChannelContext, new InternalRlpReaderException());
        context.Handler.ExceptionCaught(context.ChannelContext, new InternalRlpReaderException());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Session.IsClosing, Is.False);
            Assert.That(context.Reason, Is.Null);
        }
        if (privilege != 0)
        {
            context.ReportInvalidPeerMessage();
            Assert.That(context.Session.IsClosing, Is.False);
        }
    }

    [Test]
    public void Unmarked_internal_decoder_failure_keeps_the_generic_reason()
    {
        using Context context = new(0);
        context.Handler.ExceptionCaught(context.ChannelContext, new InvalidOperationException("decoder fault"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Session.IsClosing, Is.True);
            Assert.That(context.Reason, Is.EqualTo(DisconnectReason.Exception));
        }
    }

    private sealed class InternalRlpReaderException() : RlpReaderException("local decoder fault"), IInternalNethermindException;

    private sealed class Context : IDisposable
    {
        public Session Session { get; }
        public ZeroNettyP2PHandler Handler { get; }
        public IChannelHandlerContext ChannelContext { get; } = Substitute.For<IChannelHandlerContext>();
        public IPacketSender Sender { get; } = Substitute.For<IPacketSender>();
        public DisconnectReason? Reason { get; private set; }

        public Context(int privilege)
        {
            IChannel channel = Substitute.For<IChannel>();
            ChannelContext.Channel.Returns(channel);
            channel.Pipeline.Returns(Substitute.For<IChannelPipeline>());
            Node node = new(TestItem.PublicKeyB, "127.0.0.1", 30303) { IsStatic = privilege == 1, IsTrusted = privilege == 2 };
            Session = new Session(30303, node, new NettyRlpxConnection(channel, LimboLogs.Instance), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance);
            Session.Disconnected += (_, args) => Reason = args.DisconnectReason;
            Session.Handshake(node.Id);
            Session.Init(5, Sender);
            MessageSerializationService serializer = new(SerializerInfo.Create(new DisconnectMessageSerializer()));
            Session.AddProtocolHandler(new P2PProtocolHandler(Session, new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 30303),
                Substitute.For<INodeStatsManager>(), serializer, Substitute.For<IBackgroundTaskScheduler>(), LimboLogs.Instance, new NetworkConfig()));
            Handler = new ZeroNettyP2PHandler(Session, LimboLogs.Instance);
        }

        public void ReportInvalidPeerMessage() => Handler.ExceptionCaught(ChannelContext, new RlpReaderException("Invalid peer message."));

        public void Dispose()
        {
            Session.MarkDisconnected(DisconnectReason.ClientQuitting, DisconnectType.Local, "test cleanup");
            Session.Dispose();
        }
    }

    private class TestInternalRlpReaderException() : RlpReaderException("internal decoder failure"), IInternalNethermindException;
}
