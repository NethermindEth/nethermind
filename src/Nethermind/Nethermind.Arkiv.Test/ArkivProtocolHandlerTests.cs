// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Buffers;
using Nethermind.Arkiv.Sync;
using Nethermind.Blockchain;
using Nethermind.Consensus.Scheduler;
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

/// <summary><c>arkiv/1</c> between two peers: how a request is answered, and how one of this node's ends.</summary>
[TestFixture]
[NonParallelizable]
public class ArkivProtocolHandlerTests : RabdiTestBase
{
    /// <summary>A chunk ends with the file, and is empty past its end.</summary>
    [Test]
    public void A_peer_that_only_downloads_gets_the_served_state()
    {
        using ArkivChain server = ServingChain(out ArkivServedState served);
        Delivered delivered = new();
        ArkivProtocolHandler handler = Handler(server, delivered, CancellationToken.None);

        handler.HandleMessage(Packet(new GetStateOfferMessageSerializer(), new GetStateOfferMessage { MinNumber = 1, RequestId = 7 }));
        handler.HandleMessage(Packet(new GetStateChunkMessageSerializer(), new GetStateChunkMessage { Hash = served.Hash, Offset = 4, Length = int.MaxValue, RequestId = 8 }));
        handler.HandleMessage(Packet(new GetStateChunkMessageSerializer(), new GetStateChunkMessage { Hash = served.Hash, Offset = served.Bytes, Length = 1, RequestId = 9 }));

        StateOfferMessage offer = delivered.All<StateOfferMessage>().Single();
        StateChunkMessage[] chunks = delivered.All<StateChunkMessage>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((offer.RequestId, offer.Number, offer.Hash, offer.Bytes), Is.EqualTo((7L, served.Number, served.Hash, served.Bytes)));
            Assert.That(chunks.Select(static c => c.RequestId), Is.EqualTo(new[] { 8L, 9L }));
            Assert.That(chunks[0].Data, Is.EqualTo(File.ReadAllBytes(served.File).Skip(4).Take(ArkivSyncProtocol.MaxChunk)));
            Assert.That(chunks[1].Data, Is.Empty);
        }
    }

    [Test]
    public void A_chunk_has_a_mebibyte_at_most_whatever_a_peer_asks_for()
    {
        using ArkivChain server = ServingChain(out ArkivServedState served);
        // The states of the fixture's blocks are smaller.
        string file = Path.Combine(_directory, "large");
        File.WriteAllBytes(file, new byte[3 * ArkivSyncProtocol.MaxChunk]);
        List<ArkivServedState> states = (List<ArkivServedState>)typeof(ArkivChain).GetField("_served", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(server)!;
        states[0] = served with { File = file, Bytes = 3 * ArkivSyncProtocol.MaxChunk };
        Delivered delivered = new();

        Handler(server, delivered, CancellationToken.None).HandleMessage(
            Packet(new GetStateChunkMessageSerializer(), new GetStateChunkMessage { Hash = served.Hash, Offset = 1, Length = int.MaxValue, RequestId = 1 }));
        Assert.That(delivered.All<StateChunkMessage>().Single().Data, Has.Length.EqualTo(ArkivSyncProtocol.MaxChunk));
    }

    /// <summary>The background queue cancels a request it gave up on; an empty answer keeps the peer connected.</summary>
    [Test]
    public void A_cancelled_request_is_answered_empty()
    {
        using ArkivChain server = Open("server");
        server.ExecuteBlocks(1, 5);
        Delivered delivered = new();
        ArkivProtocolHandler handler = Handler(server, delivered, new CancellationToken(canceled: true));

        handler.HandleMessage(Packet(new GetStateOfferMessageSerializer(), new GetStateOfferMessage { MinNumber = 1, RequestId = 1 }));
        Assert.That(server.Serving, Is.SameAs(Task.CompletedTask), "no state file is made");
        _ = server.ServedState(1);
        server.Serving.Wait();
        handler.HandleMessage(Packet(new GetStateChunkMessageSerializer(), new GetStateChunkMessage { Hash = B(5).Hash!, Length = 16, RequestId = 2 }));

        StateOfferMessage offer = delivered.All<StateOfferMessage>().Single();
        StateChunkMessage chunk = delivered.All<StateChunkMessage>().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((offer.RequestId, offer.Number, offer.Bytes), Is.EqualTo((1L, 0UL, 0L)));
            Assert.That(chunk.RequestId, Is.EqualTo(2L));
            Assert.That(chunk.Data, Is.Empty);
        }
    }

    [Test]
    public async Task A_request_is_completed_by_its_answer_or_ends_with_the_connection()
    {
        using ArkivChain joiner = Open("joiner");
        Delivered delivered = new();
        ArkivProtocolHandler handler = Handler(joiner, delivered, CancellationToken.None);

        Task<StateOfferMessage> offer = handler.GetStateOffer(3, CancellationToken.None);
        GetStateOfferMessage asked = delivered.All<GetStateOfferMessage>().Single();
        Assert.That(asked.MinNumber, Is.EqualTo(3UL));
        handler.HandleMessage(Packet(new StateOfferMessageSerializer(), new StateOfferMessage { RequestId = asked.RequestId + 1, Number = 1 }));
        Assert.That(offer.IsCompleted, Is.False, "another request's answer");
        handler.HandleMessage(Packet(new StateOfferMessageSerializer(), new StateOfferMessage { RequestId = asked.RequestId, Number = 5, Hash = TestItem.KeccakA, Bytes = 9 }));
        Assert.That((await offer).Number, Is.EqualTo(5UL));

        using CancellationTokenSource stop = new();
        Task<byte[]> cancelled = handler.GetStateChunk(TestItem.KeccakA, 0, 9, stop.Token), lost = handler.GetStateChunk(TestItem.KeccakA, 0, 9, CancellationToken.None);
        await stop.CancelAsync();
        Assert.That(async () => await cancelled, Throws.InstanceOf<OperationCanceledException>());
        handler.DisconnectProtocol(DisconnectReason.Other, "gone");
        Assert.That(async () => await lost.WaitAsync(TimeSpan.FromSeconds(10)), Throws.InstanceOf<OperationCanceledException>());
    }

    /// <summary>A node that serves state (<see cref="RabdiFixture.Config"/>), its store in <c>store</c> under <paramref name="name"/>.</summary>
    private ArkivChain Open(string name)
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        return RabdiFixture.OpenChain(Path.Combine(_directory, name), new MemDb(), tree).FollowedBy(tree, _tree);
    }

    /// <summary>A node that serves the state of block 5.</summary>
    private ArkivChain ServingChain(out ArkivServedState served)
    {
        ArkivChain server = Open("server");
        server.ExecuteBlocks(1, 5);
        _ = server.ServedState(1);
        server.Serving.Wait();
        served = server.ServedState(1)!;
        return server;
    }

    /// <summary>A handler whose requests run at once with <paramref name="token"/>, as the background queue runs them after their wait.</summary>
    private static ArkivProtocolHandler Handler(ArkivChain chain, Delivered delivered, CancellationToken token)
    {
        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(TestItem.PublicKeyB, "127.0.0.1", 30303));
        delivered.Collect<StateOfferMessage>(session);
        delivered.Collect<StateChunkMessage>(session);
        delivered.Collect<GetStateOfferMessage>(session);
        MessageSerializationService serializer = new(
            SerializerInfo.Create(new GetStateOfferMessageSerializer()),
            SerializerInfo.Create(new StateOfferMessageSerializer()),
            SerializerInfo.Create(new GetStateChunkMessageSerializer()),
            SerializerInfo.Create(new StateChunkMessageSerializer()));
        return new ArkivProtocolHandler(session, Substitute.For<INodeStatsManager>(), serializer, new InlineScheduler(token), LimboLogs.Instance, chain);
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

        public void Collect<T>(ISession session) where T : ArkivSyncMessage =>
            session.When(static s => s.DeliverMessage(Arg.Any<T>())).Do(c =>
            {
                lock (_messages) _messages.Add(c.Arg<T>());
            });

        public T[] All<T>() where T : ArkivSyncMessage
        {
            lock (_messages) return [.. _messages.OfType<T>()];
        }
    }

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
