// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Nethermind.Core.Extensions;
using Nethermind.Stats.Model;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Buffers;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Synchronization;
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
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V72;
using Nethermind.Network.P2P.Subprotocols.Eth.V74;
using Nethermind.Network.P2P.Subprotocols.Eth.V74.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Test.Builders;
using Nethermind.Stats;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V74;

/// <summary>EIP-8512 <c>eth/74</c> dependency proof exchange.</summary>
public class Eth74ProtocolHandlerTests
{
    private ISession _session = null!;
    private IMessageSerializationService _serializer = null!;
    private List<P2PMessage> _delivered = null!;
    private Eth74ProtocolHandler _handler = null!;
    private SparseBlobPoolPeerRegistry _registry = null!;
    private IBlockFinder _blockFinder = null!;
    private TestMemDb _proofDb = null!;
    private DependencyProofStore _proofStore = null!;
    private DependencyProofServingBudget _servingBudget = null!;
    private Func<ISession, Eth74ProtocolHandler> _connect = null!;

    [SetUp]
    public void Setup()
    {
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        _serializer = Build.A.SerializationService().WithEth72(specProvider)
            .With(new GetDependencyProofsMessageSerializer())
            .With(new DependencyProofsMessageSerializer())
            .TestObject;
        _delivered = [];
        _session = Session();
        ISyncServer syncServer = Substitute.For<ISyncServer>();
        Block genesis = Build.A.Block.Genesis.TestObject;
        syncServer.Head.Returns(genesis.Header);
        syncServer.Genesis.Returns(genesis.Header);
        BlobCustodyTracker custody = new();
        ITxPool txPool = Substitute.For<ITxPool>();
        _registry = new SparseBlobPoolPeerRegistry(txPool, custody, RunImmediatelyScheduler.Instance, LimboLogs.Instance);
        _blockFinder = Substitute.For<IBlockFinder>();
        _proofDb = new TestMemDb();
        _proofStore = new DependencyProofStore(_proofDb);
        _servingBudget = new DependencyProofServingBudget();
        _connect = session =>
        {
            Eth74ProtocolHandler handler = new(session, _serializer, new NodeStatsManager(Substitute.For<ITimerFactory>(), LimboLogs.Instance),
                syncServer, RunImmediatelyScheduler.Instance, txPool, Substitute.For<IGossipPolicy>(), new ForkInfo(specProvider, syncServer),
                LimboLogs.Instance, Substitute.For<ITxPoolConfig>(), specProvider, custody, _registry, _blockFinder, _proofStore, _servingBudget);
            handler.Init();
            using StatusMessage69 status = new() { ProtocolVersion = 74, GenesisHash = genesis.Hash!, LatestBlockHash = genesis.Hash! };
            Handle(status, 0, handler);
            return handler;
        };
        _handler = _connect(_session);
    }

    private ISession Session(PublicKey? nodeId = null)
    {
        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(nodeId ?? TestItem.PublicKeyA, new IPEndPoint(IPAddress.Broadcast, 30303)));
        session.When(static s => s.DeliverMessage(Arg.Any<P2PMessage>()))
            .Do(c => { lock (_delivered) _delivered.Add(c.Arg<P2PMessage>()); });
        return session;
    }

    [TearDown]
    public void TearDown()
    {
        lock (_delivered) foreach (P2PMessage message in _delivered) message.Dispose();
        _handler.Dispose();
        _session.Dispose();
        _registry.Dispose();
        _proofDb.Dispose();
    }

    [Test]
    public void Caps_only_dependency_proofs_before_decompression([Range(0, Eth74Protocol.MessageIdSpaceSize - 1)] int messageId) =>
        Assert.That(_handler.GetMaxMessageDataLength(messageId),
            Is.EqualTo(messageId == Eth74MessageCode.DependencyProofs ? Eth74Protocol.LocalMaxResponseBytes : int.MaxValue));

    [Test]
    public void Metadata_correct()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_handler.Name, Is.EqualTo("eth74"));
            Assert.That(_handler.ProtocolVersion, Is.EqualTo(74));
            Assert.That(_handler.MessageIdSpaceSize, Is.EqualTo(0x18));
            Assert.That(Eth74MessageCode.GetDependencyProofs, Is.EqualTo(0x16));
            Assert.That(Eth74MessageCode.DependencyProofs, Is.EqualTo(0x17));
        }
    }

    // EIP-8512: a stored proof is served; an unknown, pre-fork, pruned or dependency-free block gets the empty entry.
    [Test]
    public void Serves_proofs_from_the_store_and_the_empty_entry_when_unavailable()
    {
        BlockHeader stored = Committed(1, [7, 8, 9]);
        BlockHeader pruned = Committed(2, [1]);
        BlockHeader empty = Committed(3, []);
        BlockHeader preFork = Build.A.BlockHeader.WithNumber(4).TestObject;
        _proofStore.Insert(stored.Number, stored.Hash!, [7, 8, 9]);
        _proofStore.Insert(empty.Number, empty.Hash!, []);
        Hash256[] hashes = [stored.Hash!, pruned.Hash!, empty.Hash!, preFork.Hash!, TestItem.KeccakH];

        using GetDependencyProofsMessage request = new(77, hashes.ToPooledList(hashes.Length));
        Handle(request, Eth74MessageCode.GetDependencyProofs);

        DependencyProofsMessage response = Delivered<DependencyProofsMessage>().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RequestId, Is.EqualTo(77));
            Assert.That(response.Proofs.ToArray(), Is.EqualTo(new byte[][] { [7, 8, 9], [], [], [], [] }));
        }
    }

    [Test]
    public void Stops_the_response_after_the_soft_limit()
    {
        BlockHeader[] headers = [Committed(1, [1]), Committed(2, [2]), Committed(3, [3])];
        int size = Eth74Protocol.SoftResponseLimit / 2 + 1;
        foreach (BlockHeader header in headers) _proofStore.Insert(header.Number, header.Hash!, new byte[size]);

        using GetDependencyProofsMessage request = new(5, headers.Select(static h => h.Hash!).ToArray().ToPooledList(3));
        Handle(request, Eth74MessageCode.GetDependencyProofs);

        Assert.That(Delivered<DependencyProofsMessage>().Single().Proofs, Has.Count.EqualTo(2));
    }

    // EIP-8512 leaves the request count to implementations and allows a response covering a prefix, so a request above this
    // node's per-request limit is answered for its first hashes rather than treated as a breach.
    [Test]
    public void Serves_a_prefix_of_a_request_over_the_per_request_limit()
    {
        Hash256[] hashes = [.. Enumerable.Range(0, 1024).Select(static i => Keccak.Compute(BitConverter.GetBytes(i)))];

        using GetDependencyProofsMessage request = new(9, hashes.ToPooledList(hashes.Length));
        Handle(request, Eth74MessageCode.GetDependencyProofs);

        using (Assert.EnterMultipleScope())
        {
            _session.DidNotReceiveWithAnyArgs().InitiateDisconnect(default, default);
            Assert.That(Delivered<DependencyProofsMessage>().Single().Proofs, Has.Count.EqualTo(Eth74Protocol.MaxProofsPerRequest));
        }
    }

    // The largest response this responder builds, entries just under the soft limit then one MAX_DEPENDENCY_PROOF_BYTES proof,
    // fits the cap checked before decompression.
    [Test]
    public void Largest_response_fits_the_local_message_cap()
    {
        BlockHeader[] headers = [Committed(1, [1]), Committed(2, [2])];
        _proofStore.Insert(headers[0].Number, headers[0].Hash!, new byte[Eth74Protocol.SoftResponseLimit - 5]);
        _proofStore.Insert(headers[1].Number, headers[1].Hash!, new byte[Eip8141Constants.MaxDependencyProofBytes]);

        using GetDependencyProofsMessage request = new(long.MaxValue, headers.Select(static h => h.Hash!).ToArray().ToPooledList(2));
        Handle(request, Eth74MessageCode.GetDependencyProofs);

        DependencyProofsMessage response = Delivered<DependencyProofsMessage>().Single();
        IByteBuffer buffer = _serializer.ZeroSerialize(response);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.Proofs, Has.Count.EqualTo(2));
                Assert.That(buffer.ReadableBytes - 1, Is.LessThanOrEqualTo(Eth74Protocol.LocalMaxResponseBytes));
            }
        }
        finally { buffer.Release(); }
    }

    // EIP-8512 asks responders to rate limit against amplification: a burst beyond the per-peer byte budget is answered
    // with no proofs, so large proofs are served less often than small ones.
    [TestCase(3, 1)]
    [TestCase(3 * Eth74Protocol.ServeBudgetUnit, 3)]
    public async Task Rate_limits_serving_per_peer(int proofLength, int unitsPerResponse)
    {
        const int requests = 20;
        byte[] proof = new byte[proofLength];
        proof[0] = 7;
        BlockHeader stored = Committed(1, proof);
        _proofStore.Insert(stored.Number, stored.Hash!, proof);

        for (int i = 0; i < requests; i++)
        {
            using GetDependencyProofsMessage request = new(i, new[] { stored.Hash! }.ToPooledList(1));
            Handle(request, Eth74MessageCode.GetDependencyProofs);
        }

        TimeSpan deadline = Eth74Protocol.MaxServeBacklog * 3;
        for (TimeSpan waited = TimeSpan.Zero; Delivered<DependencyProofsMessage>().Length < requests && waited < deadline; waited += TimeSpan.FromMilliseconds(50))
            await Task.Delay(50);

        DependencyProofsMessage[] responses = Delivered<DependencyProofsMessage>();
        int maxServed = 1 + (int)(Eth74Protocol.MaxServeBacklog.TotalSeconds * Eth74Protocol.MaxServedUnitsPerSecond) / unitsPerResponse + 1;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(responses, Has.Length.EqualTo(requests), "every request is answered");
            Assert.That(responses.Count(static r => r.Proofs.Count > 0), Is.InRange(1, maxServed));
        }
    }

    // Serving is bounded across all peers: with more requesting peers than the node-wide budget covers at the per-peer rate,
    // a greedy peer is served no more than its equal split, however many proofs it asks for.
    [Test]
    public async Task Rate_limits_serving_across_peers()
    {
        const int peers = 16;
        const int proofLength = 256 * 1024;
        DependencyProofServingBudget.Allowance[] others = [.. Enumerable.Range(1, peers - 1).Select(_ => _servingBudget.Join(new PrivateKeyGenerator().Generate().PublicKey))];
        using CancellationTokenSource done = new();
        Task othersRequesting = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                foreach (DependencyProofServingBudget.Allowance other in others) other.Return(other.Reserve());
                await Task.Delay(100);
            }
        });
        BlockHeader[] headers = [.. Enumerable.Range(1, Eth74Protocol.MaxProofsPerRequest).Select(i => Committed((ulong)i, [(byte)i]))];
        foreach (BlockHeader header in headers) _proofStore.Insert(header.Number, header.Hash!, new byte[proofLength]);

        const int requests = 8;
        for (int i = 0; i < requests; i++)
        {
            using GetDependencyProofsMessage request = new(i, headers.Select(static h => h.Hash!).ToArray().ToPooledList(headers.Length));
            Handle(request, Eth74MessageCode.GetDependencyProofs);
        }

        TimeSpan deadline = Eth74Protocol.MaxServeBacklog * 3;
        for (TimeSpan waited = TimeSpan.Zero; Delivered<DependencyProofsMessage>().Length < requests && waited < deadline; waited += TimeSpan.FromMilliseconds(50))
            await Task.Delay(50);

        await done.CancelAsync();
        await othersRequesting;
        long served = Delivered<DependencyProofsMessage>().Sum(static r => r.Proofs.Sum(static p => (long)p.Length));
        foreach (DependencyProofServingBudget.Allowance other in others) other.Dispose();
        // The share refills while the per-peer limiter spaces the responses out, and each of the few it lets through may
        // overdraw it by one proof; without the split, those responses would each carry the soft limit.
        long share = DependencyProofServingBudget.MaxServedBytesPerSecond / peers;
        long bound = (long)(share * (1 + 2 * Eth74Protocol.MaxServeBacklog.TotalSeconds)) + 4 * proofLength;
        Assert.That(served, Is.InRange(1, bound));
    }

    // The node-wide rate is a hard cap: many fresh nodes cannot together be served more than it, beyond the one proof that
    // may take the node's budget below zero, and one node reconnecting gets no fresh credit.
    [Test]
    public void Fresh_or_reconnecting_peers_are_served_no_more_than_the_node_wide_cap([Values] bool reconnecting)
    {
        const int connections = 64;
        const int proofLength = 256 * 1024;
        BlockHeader[] headers = [.. Enumerable.Range(1, 8).Select(i => Committed((ulong)i, [(byte)i]))];
        foreach (BlockHeader header in headers) _proofStore.Insert(header.Number, header.Hash!, new byte[proofLength]);

        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < connections; i++)
        {
            using Eth74ProtocolHandler connection = _connect(Session(reconnecting ? TestItem.PublicKeyB : new PrivateKeyGenerator().Generate().PublicKey));
            using GetDependencyProofsMessage request = new(1, headers.Select(static h => h.Hash!).ToArray().ToPooledList(headers.Length));
            Handle(request, Eth74MessageCode.GetDependencyProofs, connection);
        }

        double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        long served = Delivered<DependencyProofsMessage>().Sum(static r => r.Proofs.Sum(static p => (long)p.Length));
        long cap = DependencyProofServingBudget.MaxServedBytesPerSecond;
        long bound = reconnecting ? Eth74Protocol.SoftResponseLimit + proofLength + (long)(cap * elapsed) : cap + (long)(cap * elapsed) + proofLength;
        Assert.That(served, Is.InRange(1, bound));
    }

    // A greedy peer cannot spend the node-wide budget a light peer needs: each draws at most its share, which leaves room
    // for a newcomer, so the light peer is served in full during the flood.
    [Test]
    public async Task Light_peer_is_served_in_full_while_another_floods()
    {
        const int proofLength = 256 * 1024;
        BlockHeader[] headers = [.. Enumerable.Range(1, 8).Select(i => Committed((ulong)i, [(byte)i]))];
        foreach (BlockHeader header in headers) _proofStore.Insert(header.Number, header.Hash!, new byte[proofLength]);
        for (int i = 0; i < 20; i++)
        {
            using GetDependencyProofsMessage flood = new(i, headers.Select(static h => h.Hash!).ToArray().ToPooledList(headers.Length));
            Handle(flood, Eth74MessageCode.GetDependencyProofs);
        }

        await Task.Delay(Eth74Protocol.MaxServeBacklog);
        using Eth74ProtocolHandler light = _connect(Session(TestItem.PublicKeyC));
        lock (_delivered) _delivered.Clear();
        using GetDependencyProofsMessage request = new(100, headers.Select(static h => h.Hash!).ToArray().ToPooledList(headers.Length));
        Handle(request, Eth74MessageCode.GetDependencyProofs, light);

        Assert.That(() => Delivered<DependencyProofsMessage>().Any(static r => r.RequestId == 100 && r.Proofs.Count == 8), Is.True.After(2000, 20));
    }

    // A proof is read only while the node-wide budget has room, so a spent budget costs no disk read.
    [Test]
    public void Reads_no_proof_once_the_node_wide_budget_is_spent()
    {
        BlockHeader stored = Committed(1, [7]);
        _proofStore.Insert(stored.Number, stored.Hash!, [7]);
        _servingBudget.TryTake(DependencyProofServingBudget.MaxServedBytesPerSecond + Eth74Protocol.SoftResponseLimit);
        int reads = 0;
        _proofDb.ReadFunc = _ =>
        {
            reads++;
            return [7];
        };

        using GetDependencyProofsMessage request = new(4, new[] { stored.Hash! }.ToPooledList(1));
        Handle(request, Eth74MessageCode.GetDependencyProofs);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reads, Is.Zero);
            Assert.That(Delivered<DependencyProofsMessage>().Single().Proofs, Is.Empty);
        }
    }

    // Only peers requesting proofs split the budget, so connections that ask for nothing do not shorten another's responses.
    [Test]
    public void Idle_peers_leave_their_share_to_requesting_ones()
    {
        DependencyProofServingBudget.Allowance[] idle = [.. Enumerable.Range(0, 15).Select(_ => _servingBudget.Join(new PrivateKeyGenerator().Generate().PublicKey))];
        BlockHeader[] headers = [.. Enumerable.Range(1, 8).Select(i => Committed((ulong)i, [(byte)i]))];
        foreach (BlockHeader header in headers) _proofStore.Insert(header.Number, header.Hash!, new byte[Eth74Protocol.SoftResponseLimit / 8]);

        using GetDependencyProofsMessage request = new(3, headers.Select(static h => h.Hash!).ToArray().ToPooledList(headers.Length));
        Handle(request, Eth74MessageCode.GetDependencyProofs);
        foreach (DependencyProofServingBudget.Allowance allowance in idle) allowance.Dispose();

        Assert.That(Delivered<DependencyProofsMessage>().Single().Proofs, Has.Count.EqualTo(headers.Length));
    }

    [Test]
    public async Task Requests_and_receives_proofs([Values] bool viaSyncPeerInterface)
    {
        Hash256[] hashes = [TestItem.KeccakA, TestItem.KeccakB];
        Task<IOwnedReadOnlyList<byte[]>> task = viaSyncPeerInterface
            ? ((ISyncPeer)_handler).GetDependencyProofs(hashes, CancellationToken.None)
            : _handler.GetDependencyProofs(hashes, CancellationToken.None);
        GetDependencyProofsMessage sent = Delivered<GetDependencyProofsMessage>().Single();
        Assert.That(sent.Hashes.ToArray(), Is.EqualTo(hashes));

        using DependencyProofsMessage reply = new(sent.RequestId, new ArrayPoolList<byte[]>(2, new byte[][] { [1, 2], [] }));
        Handle(reply, Eth74MessageCode.DependencyProofs);

        using IOwnedReadOnlyList<byte[]> proofs = await task;
        Assert.That(proofs.ToArray(), Is.EqualTo(new byte[][] { [1, 2], [] }));
    }

    private BlockHeader Committed(ulong number, byte[] proof)
    {
        BlockHeader header = Build.A.BlockHeader.WithNumber(number).TestObject;
        header.DependencyProofHash = Keccak.Compute(proof);
        header.Hash = header.CalculateHash();
        _blockFinder.FindHeader(header.Hash, Arg.Any<BlockTreeLookupOptions>()).Returns(header);
        return header;
    }

    private void Handle<T>(T message, int code, Eth74ProtocolHandler? handler = null) where T : P2PMessage
    {
        IByteBuffer buffer = _serializer.ZeroSerialize(message);
        try
        {
            buffer.ReadByte();
            (handler ?? _handler).HandleMessage(new NettyBufferPacket(buffer) { PacketType = (byte)code });
        }
        finally { buffer.Release(); }
    }

    private T[] Delivered<T>() { lock (_delivered) return [.. _delivered.OfType<T>()]; }
}
