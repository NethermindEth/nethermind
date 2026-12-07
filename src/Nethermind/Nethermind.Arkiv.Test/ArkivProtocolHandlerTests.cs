// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Buffers;
using Nethermind.Arkiv.Sync;
using Nethermind.Blockchain;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.P2P;
using Nethermind.Network.Rlpx;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// The serving side of <c>arkiv/1</c>: which nodes advertise it, and how a request the background queue gave up on is
/// answered (it starts no store copy and reads no chunk).
/// </summary>
[TestFixture]
[NonParallelizable]
public class ArkivProtocolHandlerTests
{
    private string _directory = null!;
    private Dictionary<Hash256, Block> _tree = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-handler-tests-" + Guid.NewGuid().ToString("N"));
        _tree = RabdiFixture.Blocks.ToDictionary(b => b.Hash!);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static readonly Capability Arkiv1 = new(ArkivSyncProtocol.Code, ArkivSyncProtocol.Version);

    [TestCase(false, false, false)]
    [TestCase(true, false, true)]
    [TestCase(false, true, true)]
    [TestCase(true, true, true)]
    public void Arkiv1_is_advertised_by_a_node_that_serves_or_downloads_state(bool serveState, bool allowStateSync, bool advertised)
    {
        HashSet<Capability> capabilities = [];
        new ArkivCapabilityResolver(new ArkivConfig { Enabled = true, ServeState = serveState, AllowUnverifiedStateSync = allowStateSync }).Resolve(capabilities);
        Assert.That(capabilities.Contains(Arkiv1), Is.EqualTo(advertised));
    }

    /// <summary>A protocol runs between two peers when both advertise it: a joiner that only downloads needs it as much as its server.</summary>
    [TestCase(true, false, false, true, true, TestName = "Arkiv1_is_negotiated(server serves, joiner downloads)")]
    [TestCase(true, true, true, true, true, TestName = "Arkiv1_is_negotiated(both serve and download)")]
    [TestCase(true, false, false, false, false, TestName = "Arkiv1_is_negotiated(the joiner neither serves nor downloads: not negotiated)")]
    [TestCase(false, false, false, true, false, TestName = "Arkiv1_is_negotiated(the server neither serves nor downloads: not negotiated)")]
    public void Arkiv1_is_negotiated(bool serverServes, bool serverDownloads, bool joinerServes, bool joinerDownloads, bool negotiated)
    {
        HashSet<Capability> server = [];
        new ArkivCapabilityResolver(new ArkivConfig { Enabled = true, ServeState = serverServes, AllowUnverifiedStateSync = serverDownloads }).Resolve(server);
        HashSet<Capability> joiner = [];
        new ArkivCapabilityResolver(new ArkivConfig { Enabled = true, ServeState = joinerServes, AllowUnverifiedStateSync = joinerDownloads }).Resolve(joiner);
        Assert.That(server.Intersect(joiner).Contains(Arkiv1), Is.EqualTo(negotiated));
    }

    [Test]
    public void The_parameterless_resolver_still_advertises_arkiv1()
    {
        HashSet<Capability> capabilities = [];
        new ArkivCapabilityResolver().Resolve(capabilities);
        Assert.That(capabilities, Does.Contain(Arkiv1));
    }

    /// <summary>A serving node answers a manifest request from a peer that only downloads with the copy it serves.</summary>
    [Test]
    public void A_download_only_peer_gets_the_served_copy()
    {
        using ArkivChain server = ServingChain(out ArkivStoreCopy copy);
        Delivered delivered = new();
        ArkivProtocolHandler handler = Handler(server, delivered, new InlineScheduler(CancellationToken.None));

        handler.HandleMessage(Packet(new GetStoreManifestMessageSerializer(), new GetStoreManifestMessage { MinNumber = 1, RequestId = 7 }));

        StoreManifestMessage answer = delivered.Single<StoreManifestMessage>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((answer.RequestId, answer.Number, answer.Hash), Is.EqualTo((7L, copy.Number, copy.Hash)));
            Assert.That(answer.Files, Is.EqualTo(copy.Files));
        }
    }

    /// <summary>
    /// A manifest request that the queue gave up on (its token is cancelled before it runs) is answered with no copy, and
    /// starts none; one with a live token starts the copy, which then finishes even though its token is cancelled.
    /// </summary>
    [Test]
    public void A_cancelled_manifest_request_starts_no_copy()
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 5; n++) server.Execute(B(n), commit: true);

        Delivered delivered = new();
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        Handler(server, delivered, new InlineScheduler(cancelled.Token))
            .HandleMessage(Packet(new GetStoreManifestMessageSerializer(), new GetStoreManifestMessage { MinNumber = 1, RequestId = 1 }));
        Thread.Sleep(500);
        using (Assert.EnterMultipleScope())
        {
            StoreManifestMessage answer = delivered.Single<StoreManifestMessage>();
            Assert.That((answer.RequestId, answer.Number), Is.EqualTo((1L, 0UL)));
            Assert.That(answer.Files, Is.Empty, "no copy is offered");
            Assert.That(ServedEntries("server"), Is.Empty, "and none was started");
        }

        using CancellationTokenSource live = new();
        Handler(server, delivered, new InlineScheduler(live.Token))
            .HandleMessage(Packet(new GetStoreManifestMessageSerializer(), new GetStoreManifestMessage { MinNumber = 1, RequestId = 2 }));
        live.Cancel();
        // The copy the live request started is shared by every peer that asks: the request's token does not stop it.
        for (int i = 0; i < 200 && ServedEntries("server").Length == 0; i++) Thread.Sleep(50);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServedEntries("server"), Is.Not.Empty, "the live request started a copy");
            Assert.That(WaitForCopy(server, 1).Number, Is.EqualTo(5UL), "which completes");
        }
    }

    [Test]
    public void A_cancelled_chunk_request_is_not_read()
    {
        using ArkivChain server = ServingChain(out ArkivStoreCopy copy);
        int file = copy.Files.ToList().FindIndex(static f => f.Size > 0);
        Delivered delivered = new();
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();

        Handler(server, delivered, new InlineScheduler(cancelled.Token)).HandleMessage(Packet(new GetStoreChunkMessageSerializer(),
            new GetStoreChunkMessage { Hash = copy.Hash, File = file, Offset = 0, Length = 16, RequestId = 3 }));
        Handler(server, delivered, new InlineScheduler(CancellationToken.None)).HandleMessage(Packet(new GetStoreChunkMessageSerializer(),
            new GetStoreChunkMessage { Hash = copy.Hash, File = file, Offset = 0, Length = 16, RequestId = 4 }));

        StoreChunkMessage[] answers = delivered.All<StoreChunkMessage>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(answers.Select(static a => a.RequestId), Is.EqualTo(new[] { 3L, 4L }));
            Assert.That(answers[0].Data, Is.Empty, "the cancelled request gets no data");
            Assert.That(answers[1].Data, Has.Length.EqualTo(16), "the live one is served");
        }
    }

    /// <summary>The answer to a chunk request: none is read once the request is cancelled, and what was read while it was cancelled is dropped.</summary>
    [Test]
    public void A_chunk_read_for_a_request_cancelled_meanwhile_is_dropped()
    {
        GetStoreChunkMessage request = new() { Hash = Keccak.Compute("copy"), File = 1, Offset = 1 << 20, Length = 3, RequestId = 5 };
        byte[] chunk = [1, 2, 3];
        List<(Hash256, int, long, int)> reads = [];

        using CancellationTokenSource duringRead = new();
        StoreChunkMessage dropped = ArkivProtocolHandler.AnswerChunk(request, duringRead.Token, (hash, file, offset, length) =>
        {
            reads.Add((hash, file, offset, length));
            duringRead.Cancel();
            return chunk;
        });

        using CancellationTokenSource before = new();
        before.Cancel();
        StoreChunkMessage unread = ArkivProtocolHandler.AnswerChunk(request, before.Token, (hash, file, offset, length) =>
        {
            reads.Add((hash, file, offset, length));
            return chunk;
        });

        StoreChunkMessage served = ArkivProtocolHandler.AnswerChunk(new GetStoreChunkMessage { Hash = request.Hash, Length = ArkivSyncProtocol.MaxChunk + 1, RequestId = 6 },
            CancellationToken.None, (hash, file, offset, length) =>
            {
                reads.Add((hash, file, offset, length));
                return chunk;
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dropped.RequestId, Is.EqualTo(5L));
            Assert.That(dropped.Data, Is.Empty, "read, then dropped");
            Assert.That(unread.RequestId, Is.EqualTo(5L));
            Assert.That(unread.Data, Is.Empty, "not read");
            Assert.That(served.RequestId, Is.EqualTo(6L));
            Assert.That(served.Data, Is.EqualTo(chunk));
            Assert.That(reads, Is.EqualTo(new[] { (request.Hash, 1, 1L << 20, 3), (request.Hash, 0, 0L, ArkivSyncProtocol.MaxChunk) }),
                "the request cancelled before is not read, and a read is capped at MaxChunk");
        }
    }

    /// <summary>A node that serves state (<see cref="RabdiFixture.Config"/>), its store in <c>store</c> under <paramref name="name"/>.</summary>
    private ArkivChain Open(string name)
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        return RabdiFixture.OpenChain(Path.Combine(_directory, name), new MemDb(), tree).FollowedBy(tree, _tree);
    }

    /// <summary>A node with a copy of its store at block 5, ready to serve.</summary>
    private ArkivChain ServingChain(out ArkivStoreCopy copy)
    {
        ArkivChain server = Open("server");
        for (int n = 1; n <= 5; n++) server.Execute(B(n), commit: true);
        copy = WaitForCopy(server, 1);
        return server;
    }

    private static Block B(int number) => RabdiFixture.Blocks[number - 1];

    private static ArkivStoreCopy WaitForCopy(ArkivChain chain, ulong minNumber)
    {
        for (int i = 0; i < 600; i++)
        {
            if (chain.ServedCopy(minNumber) is { } copy) return copy;
            Thread.Sleep(50);
        }
        throw new TimeoutException("no store copy was made");
    }

    /// <summary>The directory beside node <paramref name="name"/>'s store where copies to serve are made, as they start.</summary>
    private string[] ServedEntries(string name)
    {
        string served = Path.Combine(_directory, name, "store") + ".served";
        return Directory.Exists(served) ? Directory.GetFileSystemEntries(served) : [];
    }

    private static ArkivProtocolHandler Handler(ArkivChain chain, Delivered delivered, IBackgroundTaskScheduler scheduler)
    {
        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(TestItem.PublicKeyB, "127.0.0.1", 30303));
        session.When(static s => s.DeliverMessage(Arg.Any<StoreManifestMessage>())).Do(c => delivered.Add(c.Arg<StoreManifestMessage>()));
        session.When(static s => s.DeliverMessage(Arg.Any<StoreChunkMessage>())).Do(c => delivered.Add(c.Arg<StoreChunkMessage>()));
        MessageSerializationService serializer = new(
            SerializerInfo.Create(new GetStoreManifestMessageSerializer()),
            SerializerInfo.Create(new StoreManifestMessageSerializer()),
            SerializerInfo.Create(new GetStoreChunkMessageSerializer()),
            SerializerInfo.Create(new StoreChunkMessageSerializer()));
        return new ArkivProtocolHandler(session, Substitute.For<INodeStatsManager>(), serializer, scheduler, LimboLogs.Instance, chain);
    }

    private static NettyBufferPacket Packet<T>(ArkivSyncSerializer<T> serializer, T message) where T : ArkivSyncMessage
    {
        byte[] bytes = new byte[serializer.GetLength(message)];
        serializer.Serialize(bytes, message);
        return new NettyBufferPacket(Unpooled.WrappedBuffer(bytes)) { PacketType = (byte)message.PacketType };
    }

    private sealed class Delivered
    {
        private readonly List<ArkivSyncMessage> _messages = [];

        public void Add(ArkivSyncMessage message)
        {
            lock (_messages) _messages.Add(message);
        }

        public T[] All<T>() where T : ArkivSyncMessage
        {
            lock (_messages) return [.. _messages.OfType<T>()];
        }

        public T Single<T>() where T : ArkivSyncMessage
        {
            T[] messages = All<T>();
            Assert.That(messages, Has.Length.EqualTo(1));
            return messages[0];
        }
    }

    /// <summary>Runs each request at once, with the token a test gives it, as the background queue would after its wait.</summary>
    private sealed class InlineScheduler(CancellationToken token) : IBackgroundTaskScheduler
    {
        public bool TryScheduleTask<TReq>(TReq request, Func<TReq, CancellationToken, Task> fulfillFunc, TimeSpan? timeout = null)
            where TReq : notnull, IBackgroundTaskRequest<TReq>
        {
            fulfillFunc(request, token).GetAwaiter().GetResult();
            return true;
        }
    }
}
