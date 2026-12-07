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

/// <summary>The serving side of <c>arkiv/1</c>: which nodes advertise it, and what a peer that only downloads is answered.</summary>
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
