// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Buffers;
using DotNetty.Common.Utilities;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Threading;
using Nethermind.Logging;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols;
using Nethermind.Network.P2P.Subprotocols.Snap;
using Nethermind.Network.P2P.Subprotocols.Snap.V1;
using Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages;
using Nethermind.Network.P2P.Utils;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Rlpx.Sockets;
using Nethermind.Network.Test.Rlpx.Sockets;
using Nethermind.State.Snap;
using Nethermind.State.SnapServer;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.Network.Test.PeerManagerTests;

namespace Nethermind.Network.Test.P2P.Subprotocols.Snap.V1;

public class Snap1ProtocolHandlerTests
{

    private class Context
    {
        private readonly ManualTimeProvider _timeProvider = new();

        public ISession Session { get; set; } = Substitute.For<ISession>();

        public Context() => Session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));

        private IMessageSerializationService? _messageSerializationService;
        public IMessageSerializationService MessageSerializationService
        {
            get
            {
                _messageSerializationService ??= new MessageSerializationService(
                    SerializerInfo.Create(new AccountRangeMessageSerializer())
                );

                return _messageSerializationService;
            }
            set => _messageSerializationService = value;
        }

        private INodeStatsManager? _nodeStatsManager;
        public INodeStatsManager NodeStatsManager
        {
            get
            {
                if (_nodeStatsManager is null)
                {
                    _nodeStatsManager = Substitute.For<INodeStatsManager>();
                    _nodeStatsManager.GetOrAdd(Arg.Any<Node>()).Returns((c) => new NodeStatsLight((Node)c[0], timeProvider: _timeProvider));
                    _nodeStatsManager.GetStatsOrNull(Arg.Any<Node>()).Returns(c => _nodeStatsManager.GetOrAdd(c.Arg<Node>()));
                }
                return _nodeStatsManager;
            }
            set => _nodeStatsManager = value;
        }


        private Snap1ProtocolHandler? _snapProtocolHandler;
        public Snap1ProtocolHandler Snap1ProtocolHandler
        {
            get => _snapProtocolHandler ??= new Snap1ProtocolHandler(
                Session,
                NodeStatsManager,
                MessageSerializationService,
                RunImmediatelyScheduler.Instance,
                LimboLogs.Instance,
                new SyncConfig(),
                NoopSnapServer.Instance);
            set
            {
                _snapProtocolHandler = value;
            }
        }

        public TimeSpan VirtualLatency { get; set; } = TimeSpan.Zero;

        public TimeSpan RealTimeStall { get; set; } = TimeSpan.Zero;

        private readonly List<long> _recordedResponseBytesLength = [];

        public Context WithResponseBytesRecorder
        {
            get
            {
                Session
                    .When((ses) => ses.DeliverMessage(Arg.Any<P2PMessage>()))
                    .Do((callInfo) =>
                    {
                        GetAccountRangeMessage accountRangeMessage = (GetAccountRangeMessage)callInfo[0];
                        _recordedResponseBytesLength.Add(accountRangeMessage.ResponseBytes);

                        _timeProvider.Advance(VirtualLatency);

                        if (RealTimeStall > TimeSpan.Zero)
                        {
                            Task.Delay(RealTimeStall).Wait();
                        }

                        IByteBuffer buffer = MessageSerializationService.ZeroSerialize(new AccountRangeMessage()
                        {
                            PathsWithAccounts = new ArrayPoolList<PathWithAccount>(1) { new(Keccak.Zero, AccountStruct.TotallyEmpty) },
                            RequestId = accountRangeMessage.RequestId,
                        });
                        buffer.ReadByte(); // Need to skip adaptive type

                        NettyBufferPacket packet = new(buffer);

                        packet.PacketType = Snap1MessageCode.AccountRange;
                        Snap1ProtocolHandler.HandleMessage(packet);
                        ReferenceCountUtil.Release(packet); // releases buffer
                    });
                return this;
            }
        }

        public void RecordedMessageSizesShouldIncrease() => Assert.That(_recordedResponseBytesLength[^1], Is.GreaterThan(_recordedResponseBytesLength[^2]));

        public void RecordedMessageSizesShouldDecrease() => Assert.That(_recordedResponseBytesLength[^1], Is.LessThan(_recordedResponseBytesLength[^2]));

        public void RecordedMessageSizesShouldNotChange() => Assert.That(_recordedResponseBytesLength[^1], Is.EqualTo(_recordedResponseBytesLength[^2]));
    }

    [Test]
    public async Task Unvalidated_trie_nodes_do_not_improve_transfer_speed()
    {
        Context ctx = new()
        {
            MessageSerializationService = new MessageSerializationService(SerializerInfo.Create(new TrieNodesMessageSerializer()))
        };
        ctx.Session.When(session => session.DeliverMessage(Arg.Any<GetTrieNodesMessage>())).Do(call =>
        {
            using TrieNodesMessage reply = new(new ByteArrayListAdapter(new ArrayPoolList<byte[]>([new byte[256]])))
            {
                RequestId = call.Arg<GetTrieNodesMessage>().RequestId
            };
            IByteBuffer buffer = ctx.MessageSerializationService.ZeroSerialize(reply);
            buffer.ReadByte();
            NettyBufferPacket packet = new(buffer) { PacketType = Snap1MessageCode.TrieNodes };
            try { ctx.Snap1ProtocolHandler.HandleMessage(packet); }
            finally { ReferenceCountUtil.Release(packet); }
        });
        using GetTrieNodesRequest request = new() { RootHash = Keccak.Zero, AccountAndStoragePaths = PathGroup.EncodeToRlpPathGroupList([]) };

        using IByteArrayList response = await ctx.Snap1ProtocolHandler.GetTrieNodes(request, CancellationToken.None);

        ctx.NodeStatsManager.DidNotReceive().ReportTransferSpeedEvent(
            Arg.Any<Node>(), TransferSpeedType.SnapRanges, Arg.Is<long>(speed => speed > 0));
    }

    [Test]
    public async Task Unvalidated_account_range_does_not_improve_transfer_speed()
    {
        Context ctx = new Context().WithResponseBytesRecorder;
        using AccountsAndProofs response = await ctx.Snap1ProtocolHandler.GetAccountRange(
            new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None);

        ctx.NodeStatsManager.DidNotReceive().ReportTransferSpeedEvent(
            Arg.Any<Node>(), TransferSpeedType.SnapRanges, Arg.Is<long>(speed => speed > 0));
    }

    [Test]
    public async Task Test_response_bytes_adjust_with_latency()
    {
        Context ctx = new Context()
            .WithResponseBytesRecorder;

        Snap1ProtocolHandler protocolHandler = ctx.Snap1ProtocolHandler;

        ctx.VirtualLatency = TimeSpan.Zero;
        (await protocolHandler.GetAccountRange(new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None)).Dispose();
        (await protocolHandler.GetAccountRange(new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None)).Dispose();
        ctx.RecordedMessageSizesShouldIncrease();

        ctx.VirtualLatency = TimeSpan.FromMilliseconds(2001);
        (await protocolHandler.GetAccountRange(new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None)).Dispose();
        (await protocolHandler.GetAccountRange(new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None)).Dispose();
        ctx.RecordedMessageSizesShouldNotChange();

        ctx.VirtualLatency = TimeSpan.FromMilliseconds(3501);
        (await protocolHandler.GetAccountRange(new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None)).Dispose();
        (await protocolHandler.GetAccountRange(new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None)).Dispose();
        ctx.RecordedMessageSizesShouldDecrease();
    }

    [TestCase(long.MaxValue, SnapMessageLimits.MaxResponseBytes)]
    [TestCase(SnapMessageLimits.MaxResponseBytes + 1, SnapMessageLimits.MaxResponseBytes)]
    [TestCase(SnapMessageLimits.MaxResponseBytes, SnapMessageLimits.MaxResponseBytes)]
    [TestCase(1_000_000L, 1_000_000L)]
    [TestCase(1L, 1L)]
    [TestCase(0L, 1L)]
    [TestCase(-1L, 1L)]
    public void ClampResponseBytes_clamps_to_valid_range(long input, long expected) => Assert.That(SnapMessageLimits.ClampResponseBytes(input), Is.EqualTo(expected));

    [Test]
    public void GetStorageRange_rejects_missing_root_hash()
    {
        Context ctx = new();

        Assert.That(
            async () => await ctx.Snap1ProtocolHandler.GetStorageRange(new StorageRange(), CancellationToken.None),
            Throws.ArgumentException);
    }

    [Test]
    public async Task Storage_request_releases_decoded_accounts([Values("served", "rejected", "canceled")] string outcome)
    {
        using CancellationTokenSource cancellation = new();
        if (outcome == "canceled") cancellation.Cancel();
        QueuingScheduler scheduler = new() { Accept = outcome != "rejected" };
        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));
        session.IsClosing.Returns(outcome == "canceled");
        session.When(peer => peer.DeliverMessage(Arg.Any<StorageRangeMessage>()))
            .Do(call => call.Arg<StorageRangeMessage>().Dispose());
        ISnapServer snapServer = Substitute.For<ISnapServer>();
        snapServer.CanServe.Returns(true);
        snapServer.GetStorageRanges(Arg.Any<Hash256>(), Arg.Any<IReadOnlyList<PathWithAccount>>(),
                Arg.Any<ValueHash256?>(), Arg.Any<ValueHash256?>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>>.Empty, EmptyByteArrayList.Instance);
            });
        IMessageSerializationService serializer = new MessageSerializationService(SerializerInfo.Create(new GetStorageRangesMessageSerializer()));
        IMessageSerializationService recordingSerializer = Substitute.For<IMessageSerializationService>();
        IOwnedReadOnlyList<PathWithAccount>? decodedAccounts = null;
        recordingSerializer.Deserialize<GetStorageRangeMessage>(Arg.Any<ZeroPacket>()).Returns(call =>
        {
            GetStorageRangeMessage decoded = serializer.Deserialize<GetStorageRangeMessage>(call.Arg<ZeroPacket>());
            decodedAccounts = decoded.StorageRange.Accounts;
            return decoded;
        });
        using Snap1ProtocolHandler handler = new(session, Substitute.For<INodeStatsManager>(), recordingSerializer,
            scheduler, LimboLogs.Instance, new SyncConfig(), snapServer);
        using GetStorageRangeMessage request = new()
        {
            RequestId = 42,
            StorageRange = new()
            {
                RootHash = TestItem.KeccakB,
                Accounts = new ArrayPoolList<PathWithAccount>(1) { new(TestItem.KeccakA, default) }
            },
            ResponseBytes = 1000
        };

        Deliver(handler, serializer, request);
        while (scheduler.Count > 0) await scheduler.RunNext(cancellation.Token);

        Assert.That(decodedAccounts, Is.Not.Null);
        Assert.That(() => decodedAccounts!.AsSpan().Length, Throws.InstanceOf<ObjectDisposedException>());
        session.Received(outcome == "served" ? 1 : 0).DeliverMessage(Arg.Any<StorageRangeMessage>());
        session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    public async Task GetStorageRange_retains_caller_accounts_when_sent_request_is_disposed()
    {
        IMessageSerializationService serializer = new MessageSerializationService(
            SerializerInfo.Create(new GetStorageRangesMessageSerializer()),
            SerializerInfo.Create(new StorageRangesMessageSerializer()));
        Context context = new() { MessageSerializationService = serializer };
        using Snap1ProtocolHandler handler = context.Snap1ProtocolHandler;
        PathWithAccount[] expectedAccounts = [new(TestItem.KeccakA, default), new(TestItem.KeccakB, default)];
        using StorageRange range = new()
        {
            RootHash = TestItem.KeccakC,
            Accounts = new ArrayPoolList<PathWithAccount>(expectedAccounts)
        };
        PathWithStorageSlot[] slots = [new(TestItem.KeccakD, [1]), new(TestItem.KeccakE, [2])];
        context.Session.When(peer => peer.DeliverMessage(Arg.Any<GetStorageRangeMessage>())).Do(call =>
        {
            GetStorageRangeMessage request = call.Arg<GetStorageRangeMessage>();
            try
            {
                using DisposableByteBuffer encoded = serializer.ZeroSerialize(request).AsDisposable();
                Assert.That(encoded.ReadableBytes, Is.GreaterThan(0));
            }
            finally
            {
                request.Dispose();
            }
            using StorageRangeMessage response = new()
            {
                RequestId = request.RequestId,
                Slots = new ArrayPoolList<IOwnedReadOnlyList<PathWithStorageSlot>>(1)
                {
                    new ArrayPoolList<PathWithStorageSlot>(slots)
                },
                Proofs = new ByteArrayListAdapter(new ArrayPoolList<byte[]>(1) { new byte[] { 3, 4 } })
            };
            Deliver(handler, serializer, response);
        });

        using SlotsAndProofs result = await handler.GetStorageRange(range, CancellationToken.None);

        Assert.That((result.PathsAndSlots.Count, result.Proofs.Count), Is.EqualTo((1, 1)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(range.Accounts.AsSpan().ToArray(), Is.EqualTo(expectedAccounts));
            Assert.That(result.PathsAndSlots[0], Is.EqualTo(slots));
            Assert.That(result.Proofs[0].ToArray(), Is.EqualTo(new byte[] { 3, 4 }));
        }
    }

    [Test]
    public async Task Trie_node_requests_are_limited_by_the_bytes_their_packets_hold(
        [Values] bool socketTransport,
        [Values("served", "rejected", "skipped", "canceled")] string firstOutcome)
    {
        const int budget = BackgroundTaskSchedulerWrapper.MaxRetainedSyncServeBytes;
        using CancellationTokenSource cancellation = new();
        QueuingScheduler scheduler = new() { Accept = firstOutcome != "rejected" };
        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));
        session.IsOutboundBufferFull.Returns(firstOutcome == "skipped");
        session.When(peer => peer.DeliverMessage(Arg.Any<TrieNodesMessage>()))
            .Do(call => call.Arg<TrieNodesMessage>().Dispose());
        ISnapServer snapServer = Substitute.For<ISnapServer>();
        snapServer.CanServe.Returns(true);
        snapServer.GetTrieNodes(Arg.Any<IReadOnlyList<PathGroup>>(), Arg.Any<Hash256>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return EmptyByteArrayList.Instance;
            });
        using Snap1ProtocolHandler handler = new(session, Substitute.For<INodeStatsManager>(),
            new MessageSerializationService(SerializerInfo.Create(new GetTrieNodesMessageSerializer())),
            scheduler, LimboLogs.Instance, new SyncConfig(), snapServer);

        // A lone request may exceed the byte budget.
        LeasedPacket first = LeasedPacket.DeliverTrieNodesRequest(handler, socketTransport, budget + 1);
        Assert.That(scheduler.Count, Is.EqualTo(firstOutcome == "rejected" ? 0 : 1));
        if (scheduler.Count > 0)
        {
            Assert.That(first.IsHeld, Is.True, "a queued request holds its packet's buffer");
            // A closing session gets no new work, so it closes once the request is queued.
            if (firstOutcome == "canceled")
            {
                session.IsClosing.Returns(true);
                cancellation.Cancel();
            }
            await scheduler.RunNext(cancellation.Token);
        }

        Assert.That(first.IsHeld, Is.False, $"a {firstOutcome} request releases its packet's buffer");

        scheduler.Accept = true;
        session.IsClosing.Returns(false);
        session.IsOutboundBufferFull.Returns(false);
        // The budget is reached well before the request count limit, and the first request gave back all of its bytes.
        // A DotNetty buffer counts as its capacity rounded up to a power of two, as a pooled arena allocates it.
        int halfBudget = socketTransport ? budget / 2 : budget * 5 / 16;
        LeasedPacket[] queued = [.. Enumerable.Range(0, 3).Select(_ => LeasedPacket.DeliverTrieNodesRequest(handler, socketTransport, halfBudget))];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scheduler.Count, Is.EqualTo(2));
            Assert.That(queued.Select(static packet => packet.IsHeld), Is.EqualTo(new[] { true, true, false }), "the request over the budget is dropped");
        }

        await scheduler.RunNext(CancellationToken.None);
        LeasedPacket last = LeasedPacket.DeliverTrieNodesRequest(handler, socketTransport, halfBudget);
        Assert.That(scheduler.Count, Is.EqualTo(2), "a finished request gives back its bytes");
        while (scheduler.Count > 0) await scheduler.RunNext(CancellationToken.None);

        Assert.That(queued.Append(last).Select(static packet => packet.IsHeld), Has.None.True);
        session.Received(firstOutcome == "served" ? 4 : 3).DeliverMessage(Arg.Any<TrieNodesMessage>());
        session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    /// <summary>Keeps each scheduled task until the test runs it, with the token the test gives.</summary>
    private sealed class QueuingScheduler : IBackgroundTaskScheduler
    {
        private readonly Queue<Func<CancellationToken, Task>> _tasks = new();

        public int Count => _tasks.Count;

        public bool Accept { get; set; } = true;

        public bool TryScheduleTask<TReq>(TReq request, Func<TReq, CancellationToken, Task> fulfillFunc, TimeSpan? timeout = null)
            where TReq : notnull, IBackgroundTaskRequest<TReq>
        {
            if (!Accept) return false;
            _tasks.Enqueue(token => fulfillFunc(request, token));
            return true;
        }

        public Task RunNext(CancellationToken token) => _tasks.Dequeue()(token);
    }

    /// <summary>A received packet of a given transport, whose backing buffer is larger than its content.</summary>
    private sealed class LeasedPacket
    {
        private readonly Func<bool> _isHeld;

        private LeasedPacket(Func<bool> isHeld) => _isHeld = isHeld;

        /// <summary>Gets whether anything still references the packet's buffer once the transport has released it.</summary>
        public bool IsHeld => _isHeld();

        /// <summary>Delivers a small trie node request in a packet whose backing buffer has <paramref name="bufferLength"/> bytes.</summary>
        public static LeasedPacket DeliverTrieNodesRequest(Snap1ProtocolHandler handler, bool socketTransport, int bufferLength)
        {
            GetTrieNodesMessageSerializer serializer = new();
            using GetTrieNodesMessage request = new()
            {
                RequestId = 1,
                RootHash = Keccak.Zero,
                Paths = PathGroup.EncodeToRlpPathGroupList([]),
                Bytes = 1234
            };
            byte[] content = new byte[serializer.GetLength(request)];
            serializer.Serialize(content, request);

            if (socketTransport)
            {
                TrackingArrayPool pool = new();
                byte[] buffer = pool.Rent(bufferLength);
                content.CopyTo(buffer, 0);
                PooledPacket packet = new(pool, buffer, 0, content.Length) { PacketType = Snap1MessageCode.GetTrieNodes };
                handler.HandleMessage(packet);
                packet.Release();
                return new LeasedPacket(() => pool.Outstanding.Length > 0);
            }

            // A slice of a larger buffer, as a frame decoded in place is, keeps the whole parent alive.
            IByteBuffer parent = Unpooled.Buffer(bufferLength).WriteBytes(content);
            NettyBufferPacket nettyPacket = new(parent.RetainedSlice(0, content.Length)) { PacketType = Snap1MessageCode.GetTrieNodes };
            parent.Release();
            handler.HandleMessage(nettyPacket);
            nettyPacket.Release();
            return new LeasedPacket(() => parent.ReferenceCount > 0);
        }
    }

    private static void Deliver<T>(Snap1ProtocolHandler handler, IMessageSerializationService serializer, T message) where T : P2PMessage
    {
        using DisposableByteBuffer buffer = serializer.ZeroSerialize(message).AsDisposable();
        buffer.ReadByte();
        NettyBufferPacket packet = new(buffer.RetainedDuplicate()) { PacketType = (byte)message.PacketType };
        try
        {
            handler.HandleMessage(packet);
        }
        finally
        {
            ReferenceCountUtil.Release(packet);
        }
    }

    [Test]
    public void GetPathGroups_rejects_missing_account_path()
    {
        using AccountsToRefreshRequest request = new()
        {
            RootHash = Keccak.Zero,
            Paths = new ArrayPoolList<AccountWithStorageStartingHash>(1) { new() }
        };

        Assert.That(() => Snap1ProtocolHandler.GetPathGroups(request), Throws.ArgumentException);
    }

    [Test]
    public void GetTrieNodes_forwards_requested_byte_budget_to_snap_server()
    {
        ISnapServer snapServer = Substitute.For<ISnapServer>();
        snapServer.CanServe.Returns(true);
        snapServer.GetTrieNodes(Arg.Any<IReadOnlyList<PathGroup>>(), Arg.Any<Hash256>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(EmptyByteArrayList.Instance);
        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));

        IMessageSerializationService serializer = new MessageSerializationService(
            SerializerInfo.Create(new GetTrieNodesMessageSerializer()),
            SerializerInfo.Create(new TrieNodesMessageSerializer()));

        Snap1ProtocolHandler handler = new(
            session,
            Substitute.For<INodeStatsManager>(),
            serializer,
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            new SyncConfig(),
            snapServer);

        using GetTrieNodesMessage request = new()
        {
            RequestId = 1,
            RootHash = Keccak.Zero,
            Paths = PathGroup.EncodeToRlpPathGroupList([]),
            Bytes = 1234
        };

        IByteBuffer? buffer = serializer.ZeroSerialize(request);
        try
        {
            buffer.ReadByte();
            NettyBufferPacket packet = new(buffer) { PacketType = Snap1MessageCode.GetTrieNodes };
            buffer = null;
            try
            {
                handler.HandleMessage(packet);
            }
            finally
            {
                ReferenceCountUtil.Release(packet);
            }
        }
        finally
        {
            buffer?.SafeRelease();
        }

        snapServer.Received(1).GetTrieNodes(Arg.Any<IReadOnlyList<PathGroup>>(), request.RootHash, request.Bytes, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task State_sync_trie_node_request_leaves_node_data_speed_to_state_sync([Values] bool answered)
    {
        Node node = new(TestItem.PublicKeyA, "127.0.0.1", 30303);
        ISession session = Substitute.For<ISession>();
        session.Node.Returns(node);
        INodeStatsManager stats = Substitute.For<INodeStatsManager>();
        stats.GetStatsOrNull(Arg.Any<Node>()).Returns(static c => new NodeStatsLight((Node)c[0]));
        IMessageSerializationService serializer = new MessageSerializationService(SerializerInfo.Create(new TrieNodesMessageSerializer()));
        Snap1ProtocolHandler handler = new(session, stats, serializer, RunImmediatelyScheduler.Instance, LimboLogs.Instance, new SyncConfig(), NoopSnapServer.Instance);

        session
            .When(s => s.DeliverMessage(Arg.Any<GetTrieNodesMessage>()))
            .Do(c =>
            {
                if (!answered) return;

                using TrieNodesMessage response = new(new ByteArrayListAdapter(new ArrayPoolList<byte[]>(1) { new byte[32] }))
                {
                    RequestId = c.Arg<GetTrieNodesMessage>().RequestId
                };
                IByteBuffer buffer = serializer.ZeroSerialize(response);
                buffer.ReadByte(); // Need to skip adaptive type
                NettyBufferPacket packet = new(buffer) { PacketType = Snap1MessageCode.TrieNodes };
                handler.HandleMessage(packet);
                ReferenceCountUtil.Release(packet);
            });

        // A cancelled wait takes the same no-response path as Timeouts.Eth running out, without waiting for it.
        using CancellationTokenSource cancellation = new();
        if (!answered) await cancellation.CancelAsync();

        using GetTrieNodesRequest request = new() { RootHash = Keccak.Zero };
        if (answered)
        {
            (await handler.GetTrieNodes(request, cancellation.Token)).Dispose();
        }
        else
        {
            Assert.That(async () => await handler.GetTrieNodes(request, cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
        }

        // State sync reports NodeData speed from the bytes it validated, so the transport records neither speed.
        stats.DidNotReceive().ReportTransferSpeedEvent(node, Arg.Any<TransferSpeedType>(), Arg.Any<long>());
    }

    [Test]
    public void Should_reject_unrequested_response_before_decoding(
        [Values(Snap1MessageCode.AccountRange, Snap1MessageCode.StorageRanges, Snap1MessageCode.ByteCodes, Snap1MessageCode.TrieNodes)] int messageCode)
    {
        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));
        Snap1ProtocolHandler handler = new(
            session,
            Substitute.For<INodeStatsManager>(),
            new MessageSerializationService(
                SerializerInfo.Create(new AccountRangeMessageSerializer()),
                SerializerInfo.Create(new StorageRangesMessageSerializer()),
                SerializerInfo.Create(new ByteCodesMessageSerializer()),
                SerializerInfo.Create(new TrieNodesMessageSerializer())),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            new SyncConfig(),
            Substitute.For<ISnapServer>());

        UndecodableResponse.AssertRejectedAsUnrequested(handler.HandleMessage, messageCode);
    }

    [Test]
    public async Task Should_discard_expired_undecodable_account_range_before_decoding()
    {
        Context ctx = new();
        ctx.Session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));
        Snap1ProtocolHandler handler = ctx.Snap1ProtocolHandler;
        GetAccountRangeMessage? request = null;
        ctx.Session.When(session => session.DeliverMessage(Arg.Any<GetAccountRangeMessage>()))
            .Do(callInfo => request = (GetAccountRangeMessage)callInfo[0]);

        Task responseTask = handler.GetAccountRange(
            new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None);
        Assert.That(SpinWait.SpinUntil(() => request is not null, 1000), Is.True);
        MessageDictionary<GetAccountRangeMessage, AccountRangeMessage> dictionary = GetAccountRangeDictionary(handler);
        Expire(dictionary, request!.RequestId);

        using PooledBufferLeakDetector detector = new();
        HandleUndecodableResponse(handler, detector, request.RequestId);
        Assert.That(() => HandleUndecodableResponse(handler, detector, request.RequestId), Throws.TypeOf<SubprotocolException>());
        Assert.That(() => HandleUndecodableResponse(handler, detector, request.RequestId + 1), Throws.TypeOf<SubprotocolException>());

        Exception? responseException = null;
        try
        {
            await responseTask;
        }
        catch (Exception exception)
        {
            responseException = exception;
        }

        Assert.That(responseException, Is.TypeOf<TimeoutException>());
    }

    [Test]
    [Explicit]
    public async Task Test_response_bytes_reset_on_error()
    {
        Context ctx = new Context()
            .WithResponseBytesRecorder;

        Snap1ProtocolHandler protocolHandler = ctx.Snap1ProtocolHandler;

        // Just setting baseline
        (await protocolHandler.GetAccountRange(new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None)).Dispose();
        (await protocolHandler.GetAccountRange(new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None)).Dispose();
        ctx.RecordedMessageSizesShouldIncrease();

        ctx.RealTimeStall = Timeouts.Eth + TimeSpan.FromSeconds(1);
        (await protocolHandler.GetAccountRange(new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None)).Dispose();
        ctx.RealTimeStall = TimeSpan.Zero; // The read value is the request down, but it is adjusted on above request
        (await protocolHandler.GetAccountRange(new AccountRange(Keccak.Zero, Keccak.Zero), CancellationToken.None)).Dispose();
        ctx.RecordedMessageSizesShouldDecrease();
    }

    [Test]
    public async Task Saturation_does_not_prevent_real_snap_protocol_initialization()
    {
        await using PeerManagerTests.Context context = new(maxStats: 1);
        context.PeerPool.GetOrAdd(new Node(TestItem.PublicKeyA, "8.8.8.8", 30303, true));
        using OwnedSession owned = new();
        Session session = owned.Session;
        using Snap1ProtocolHandler handler = new(session, context.Stats, Substitute.For<IMessageSerializationService>(),
            Substitute.For<IBackgroundTaskScheduler>(), LimboLogs.Instance, new SyncConfig(), Substitute.For<ISnapServer>());
        int initialized = 0;
        IProtocolRegistrar registrar = Substitute.For<IProtocolRegistrar>();
        registrar.When(r => r.OnProtocolInitialized(session, handler, Arg.Any<ProtocolInitializedEventArgs>())).Do(_ => initialized++);

        handler.Init(registrar);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(initialized, Is.EqualTo(1));
            Assert.That(session.IsClosing, Is.False);
            Assert.That(context.PeerPool.Peers.ContainsKey(TestItem.PublicKeyB), Is.False);
        }
    }

    [Test]
    public Task Identity_replacement_publishes_peer_and_preserves_displaced_original_ban_deadline()
        => CheckIdentityReplacement(fullyPinned: false);

    [Test]
    public Task Identity_replacement_remains_session_only_when_another_identity_owns_all_stats()
        => CheckIdentityReplacement(fullyPinned: true);

    private static async Task CheckIdentityReplacement(bool fullyPinned)
    {
        ManualTimeProvider clock = new();
        await using PeerManagerTests.Context context = new(maxStats: 1, timeProvider: clock);
        Peer? held = fullyPinned ? context.PeerPool.GetOrAdd(new Node(TestItem.PublicKeyC, "9.9.9.9", 30303, true)) : null;
        Node oldNode = new(TestItem.PublicKeyA, "8.8.8.8", 30303, true);
        Peer previous = context.PeerPool.GetOrAdd(oldNode);
        using OwnedSession owned = new();
        Session session = owned.Session;
        session.ObsoleteRemoteNodeId = oldNode.Id;
        previous.InSession = session;
        context.Stats.ReportDisconnect(oldNode, DisconnectType.Local, DisconnectReason.BreachOfProtocol);
        clock.Advance(TimeSpan.FromMinutes(2));

        Peer replacement = context.PeerPool.Replace(session);
        Peer expected = fullyPinned ? held! : replacement;
        context.PeerPool.Peers.TryGetValue(expected.Node.Id, out Peer? published);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replacement.InSession, Is.SameAs(session));
            Assert.That(replacement.Node.Id, Is.EqualTo(TestItem.PublicKeyB));
            Assert.That(context.PeerPool.Peers.ContainsKey(oldNode.Id), Is.False);
            Assert.That(context.PeerPool.Peers.ContainsKey(replacement.Node.Id), Is.EqualTo(!fullyPinned));
            Assert.That(context.PeerPool.Peers.Count, Is.EqualTo(1));
            Assert.That(published, Is.SameAs(expected));
            Assert.That(context.Stats.IsInboundBanned(oldNode, clock.GetUtcNow().UtcDateTime), Is.True);
            Assert.That(replacement.Stats!.IsInboundBanned(clock.GetUtcNow().UtcDateTime), Is.False);
        }
        clock.Advance(TimeSpan.FromMinutes(13) - TimeSpan.FromTicks(1));
        Assert.That(context.Stats.IsInboundBanned(oldNode, clock.GetUtcNow().UtcDateTime), Is.True);
        clock.Advance(TimeSpan.FromTicks(1));
        context.PeerPool.Peers.TryGetValue(expected.Node.Id, out published);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Stats.IsInboundBanned(oldNode, clock.GetUtcNow().UtcDateTime), Is.False);
            Assert.That(published, Is.SameAs(expected));
        }
    }

    [Test]
    public async Task Saturated_stats_preserve_rejections_and_pool_hello_when_protection_can_be_reclaimed([Values] Rejection rejection, [Values] bool compatibilityRecords)
    {
        ManualTimeProvider clock = new();
        await using PeerManagerTests.Context context = new(maxStats: 4, timeProvider: clock);
        NodeStatsManager stats = (NodeStatsManager)context.Stats;
        List<IDisposable> leases = [];
        Node remote = new(TestItem.PublicKeyB, "8.8.8.8", 30303);
        bool banned = rejection != Rejection.None;
        try
        {
            if (banned)
            {
                Assert.That(stats.TryAcquire(remote, true, out _, out IDisposable? lease), Is.True);
                leases.Add(lease!);
                if (rejection == Rejection.WrongChain) stats.ReportFailedValidation(remote, CompatibilityValidationType.NetworkId);
                else stats.ReportDisconnect(remote, DisconnectType.Local, DisconnectReason.BreachOfProtocol);
            }
            foreach (PublicKey key in TestItem.PublicKeys.Skip(10).Take(banned ? 3 : 4))
            {
                Node node = new(key, "9.9.9.9", 30303);
                if (compatibilityRecords) stats.ReportFailedValidation(node, CompatibilityValidationType.NetworkId);
                else
                {
                    Assert.That(stats.TryAcquire(node, true, out _, out IDisposable? lease), Is.True);
                    leases.Add(lease!);
                }
            }

            context.RlpxPeer.CreateIncoming(CreateIncomingSessionTemplate(remote.Id));
            Session incoming = context.Sessions.Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(incoming.IsClosing, Is.EqualTo(banned));
                Assert.That(context.PeerManager.ActivePeers.Count, Is.EqualTo(banned ? 0 : 1));
                Assert.That(context.PeerPool.Peers.ContainsKey(remote.Id), Is.EqualTo(!banned && compatibilityRecords));

                if (rejection == Rejection.WrongChain)
                    Assert.That(stats.FindCompatibilityValidationResult(remote), Is.EqualTo(CompatibilityValidationType.NetworkId));
                else if (banned) Assert.That(stats.GetOrAdd(remote).IsInboundBanned(clock.GetUtcNow().UtcDateTime), Is.True);
                else if (context.PeerManager.ActivePeers.Count == 1)
                    Assert.That(context.PeerManager.ActivePeers.Single().InSession, Is.SameAs(incoming));
            }
        }
        finally
        {
            foreach (IDisposable lease in leases) lease.Dispose();
        }
    }

    public enum Rejection { None, Misconduct, WrongChain }

    private sealed class OwnedSession : IDisposable
    {
        public Session Session { get; } = CreateIncomingSessionTemplate(TestItem.PublicKeyB);
        public void Dispose()
        {
            Session.MarkDisconnected(DisconnectReason.ClientQuitting, DisconnectType.Local, "test cleanup");
            Session.Dispose();
        }
    }

    private static MessageDictionary<GetAccountRangeMessage, AccountRangeMessage> GetAccountRangeDictionary(Snap1ProtocolHandler handler)
    {
        FieldInfo field = typeof(Snap1ProtocolHandler).GetField("_getAccountRangeRequests", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (MessageDictionary<GetAccountRangeMessage, AccountRangeMessage>)field.GetValue(handler)!;
    }

    private static void Expire(MessageDictionary<GetAccountRangeMessage, AccountRangeMessage> dictionary, long requestId)
    {
        FieldInfo thresholdField = typeof(MessageDictionary<GetAccountRangeMessage, AccountRangeMessage>)
            .GetField("_oldRequestThreshold", BindingFlags.Instance | BindingFlags.NonPublic)!;
        thresholdField.SetValue(dictionary, TimeSpan.Zero);
        Assert.That(SpinWait.SpinUntil(() => dictionary.TryExpireRequest(requestId), TimeSpan.FromSeconds(1)), Is.True);
    }

    private static void HandleUndecodableResponse(Snap1ProtocolHandler handler, PooledBufferLeakDetector detector, long requestId)
    {
        using DisposableByteBuffer source = UndecodableResponse.Create(requestId).AsDisposable();
        using DisposableByteBuffer content = detector.Allocator.Buffer(source.ReadableBytes).AsDisposable();
        content.WriteBytes(source, source.ReaderIndex, source.ReadableBytes);
        handler.HandleMessage(new NettyBufferPacket(content) { PacketType = Snap1MessageCode.AccountRange });
    }
}
