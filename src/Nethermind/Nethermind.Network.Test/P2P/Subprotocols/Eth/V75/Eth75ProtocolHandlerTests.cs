// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using DotNetty.Buffers;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Logging;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Eth.V66;
using Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V72;
using Nethermind.Network.P2P.Subprotocols.Eth.V72.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V74;
using Nethermind.Network.P2P.Subprotocols.Eth.V75;
using Nethermind.Network.P2P.Subprotocols.Eth.V75.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Test.Builders;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using PooledTransactionsMessage65 = Nethermind.Network.P2P.Subprotocols.Eth.V65.Messages.PooledTransactionsMessage;
using PooledTransactionsMessage66 = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V75;

/// <summary>EIP-8437 <c>eth/75</c> message handling over a session.</summary>
public class Eth75ProtocolHandlerTests
{
    private ISession _session = null!;
    private IMessageSerializationService _serializer = null!;
    private List<P2PMessage> _delivered = null!;
    private Eth75ProtocolHandler _handler = null!;
    private SparseBlobPoolPeerRegistry _registry = null!;
    private ProofWrapperRelay _relay = null!;
    private ITxPool _txPool = null!;
    private OverridableReleaseSpec _relaySpec = null!;

    [SetUp]
    public void Setup()
    {
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetCurrentHeadSpec().Returns(Eip8288Prototype.Instance);
        _serializer = Build.A.SerializationService().WithEth72(specProvider)
            .With(new NewProofWrapperHashesMessageSerializer())
            .With(new GetProofWrappersMessageSerializer())
            .With(new ProofWrappersMessageSerializer())
            .With(new GetProofWrapperManifestsMessageSerializer())
            .With(new ProofWrapperManifestsMessageSerializer())
            .TestObject;
        _delivered = [];
        _session = Substitute.For<ISession>();
        _session.Node.Returns(new Node(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Broadcast, 30303)));
        _session.When(static s => s.DeliverMessage(Arg.Any<P2PMessage>()))
            .Do(c => { lock (_delivered) _delivered.Add(c.Arg<P2PMessage>()); });
        ISyncServer syncServer = Substitute.For<ISyncServer>();
        Block genesis = Build.A.Block.Genesis.TestObject;
        syncServer.Head.Returns(genesis.Header);
        syncServer.Genesis.Returns(genesis.Header);
        BlobCustodyTracker custody = new();
        _txPool = Substitute.For<ITxPool>();
        _txPool.SubmitTx(default!, default).ReturnsForAnyArgs(AcceptTxResult.Accepted);
        // eth/75 runs under EIP-8288, so the pool hashes frame transactions with the stable id.
        _txPool.When(static pool => pool.AssignTransactionHash(Arg.Any<Transaction>())).Do(static call => FrameTxId.Assign(call.Arg<Transaction>(), stable: true));
        _txPool.ValidateTxForBlobSampling(default!).ReturnsForAnyArgs(AcceptTxResult.Accepted);
        _registry = new SparseBlobPoolPeerRegistry(_txPool, custody, RunImmediatelyScheduler.Instance, LimboLogs.Instance);
        _relaySpec = new(Eip8288Prototype.Instance);
        _relay = new ProofWrapperRelay(_txPool, new DependencyProofCache(new AcceptingVerifier(), LimboLogs.Instance), new TestSingleReleaseSpecProvider(_relaySpec),
            Substitute.For<IBlockTree>(), Timestamper.Default, new BlocksConfig { DependencyProofAggregation = DependencyProofAggregation.Mempool }, LimboLogs.Instance);
        _handler = new Eth75ProtocolHandler(_session, _serializer, new NodeStatsManager(Substitute.For<ITimerFactory>(), LimboLogs.Instance),
            syncServer, RunImmediatelyScheduler.Instance, _txPool, Substitute.For<IGossipPolicy>(), new ForkInfo(specProvider, syncServer),
            LimboLogs.Instance, new TxPoolConfig { BlobsSupport = BlobsSupportMode.StorageWithReorgs }, specProvider, custody, _registry, Substitute.For<IBlockFinder>(),
            new DependencyProofStore(new TestMemDb()), new DependencyProofServingBudget(), _relay);
        _handler.Init();
        using StatusMessage69 status = new() { ProtocolVersion = 75, GenesisHash = genesis.Hash!, LatestBlockHash = genesis.Hash! };
        Handle(status, 0);
    }

    [TearDown]
    public void TearDown()
    {
        lock (_delivered) foreach (P2PMessage message in _delivered) message.Dispose();
        _handler.Dispose();
        _session.Dispose();
        _registry.Dispose();
        _relay.Dispose();
    }

    /// <summary>The handler, not the session, bounds eth/75 messages before decompression, and keeps eth/74's bound.</summary>
    [TestCase(Eth75MessageCode.NewProofWrapperHashes, Eth75Protocol.MaxAnnouncementBytes)]
    [TestCase(Eth75MessageCode.ProofWrappers, Eth75Protocol.LocalMaxResponseBytes)]
    [TestCase(Eth75MessageCode.ProofWrapperManifests, Eth75Protocol.LocalMaxResponseBytes)]
    [TestCase(Eth74MessageCode.DependencyProofs, Eth74Protocol.LocalMaxResponseBytes)]
    [TestCase(Eth75MessageCode.GetProofWrappers, int.MaxValue)]
    public void Caps_message_data_before_decompression(int messageId, int cap) =>
        Assert.That(_handler.GetMaxMessageDataLength(messageId), Is.EqualTo(cap));

    [Test]
    public void Metadata_correct()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_handler.Name, Is.EqualTo("eth75"));
            Assert.That(_handler.ProtocolVersion, Is.EqualTo(75));
            Assert.That(_handler.MessageIdSpaceSize, Is.EqualTo(0x1d));
            Assert.That(new[] { Eth75MessageCode.NewProofWrapperHashes, Eth75MessageCode.GetProofWrappers, Eth75MessageCode.ProofWrappers,
                Eth75MessageCode.GetProofWrapperManifests, Eth75MessageCode.ProofWrapperManifests }, Is.EqualTo(new[] { 0x18, 0x19, 0x1a, 0x1b, 0x1c }));
        }
    }

    /// <summary>The handler factory registers each handler under its static version, so eth/75 must not take over eth/74.</summary>
    [Test]
    public void Registers_under_its_own_version()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(StaticVersion<Eth75ProtocolHandler>(), Is.EqualTo(75));
            Assert.That(StaticVersion<Nethermind.Network.P2P.Subprotocols.Eth.V74.Eth74ProtocolHandler>(), Is.EqualTo(74));
        }

        static byte StaticVersion<T>() where T : IStaticProtocolInfo => T.Version;
    }

    [Test]
    public void Wrapper_requests_are_ignored_before_activation()
    {
        _relaySpec.IsEip8288Enabled = false;
        Handle(new GetProofWrappersMessage(5, [TestItem.KeccakF.ValueHash256], compact: false), Eth75MessageCode.GetProofWrappers);
        Handle(new GetProofWrapperManifestsMessage([TestItem.KeccakF.ValueHash256]), Eth75MessageCode.GetProofWrapperManifests);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Delivered<ProofWrappersMessage>(), Is.Empty);
            Assert.That(Delivered<ProofWrapperManifestsMessage>(), Is.Empty);
        }
    }

    [Test]
    public void Announces_a_held_wrapper_and_serves_it()
    {
        ProofWrapper wrapper = Wrapper();
        _relay.AddLocal(wrapper);
        NewProofWrapperHashesMessage announcement = Delivered<NewProofWrapperHashesMessage>().Single();

        GetProofWrappersMessage request = new(5, [wrapper.Hash.ValueHash256, TestItem.KeccakF.ValueHash256], compact: false);
        Handle(request, Eth75MessageCode.GetProofWrappers);
        Assert.That(() => Delivered<ProofWrappersMessage>(), Has.Length.EqualTo(1).After(5000, 10));
        ProofWrappersMessage response = Delivered<ProofWrappersMessage>().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(announcement.Announcements.Single().Hash, Is.EqualTo(wrapper.Hash.ValueHash256));
            Assert.That(response.RequestId, Is.EqualTo(5));
            Assert.That(response.Wrappers.Single().Item, Is.EqualTo(wrapper.Encoded), "the unannounced hash is omitted");
        }
    }

    [Test]
    public void Fetches_an_announced_wrapper_and_admits_it()
    {
        ProofWrapper wrapper = Wrapper();
        Handle(new NewProofWrapperHashesMessage([new WrapperAnnouncement(wrapper.Length, wrapper.Hash.ValueHash256, wrapper.DepsHash, wrapper.TxsHash, wrapper.Flags)]),
            Eth75MessageCode.NewProofWrapperHashes);
        Assert.That(() => Delivered<GetProofWrappersMessage>(), Has.Length.EqualTo(1).After(5000, 10));
        GetProofWrappersMessage request = Delivered<GetProofWrappersMessage>().Single();

        Handle(new ProofWrappersMessage(request.RequestId, [new ServedWrapper(wrapper.Hash.ValueHash256, wrapper.Encoded)]), Eth75MessageCode.ProofWrappers);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Compact, Is.True);
            Assert.That(() => _relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True.After(5000, 10));
            _txPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
        }
    }

    /// <summary>On <c>eth/75</c>, EIP-8437 extends cell announcements to blob-carrying frame transactions: one announced with a
    /// cell mask is tracked as a provider, whether or not a wrapper's elided copy of it awaits cells, and one announced without
    /// a mask is a whole-transaction announcement.</summary>
    [TestCase(true, 1)]
    [TestCase(false, 0)]
    public void Tracks_frame_cell_announcements_that_promise_cells(bool withMask, int providers)
    {
        MempoolTransaction tx = FrameTxTestFrames.LeanSphincsBlobTx(0);

        Handle(new NewPooledTransactionHashesMessage72([(byte)TxType.FrameTx], [tx.GetLength()], [tx.Hash!.ValueHash256],
            (withMask ? BlobCellMask.Full : BlobCellMask.Empty).ToBytes()), Eth72MessageCode.NewPooledTransactionHashes);

        Assert.That(_registry.GetFullProviderAnnouncementCount(tx.Hash!.ValueHash256), Is.EqualTo(providers));
    }

    /// <summary>EIP-8437: on <c>eth/75</c> a blob-carrying type-6 is announced with its cell mask, at the size of its pooled
    /// form with complete proofs and elided blob data.</summary>
    [Test]
    public void Blob_carrying_frame_transaction_is_announced_with_its_cell_mask_at_its_elided_size()
    {
        (MempoolTransaction tx, MempoolTransaction elided) = PooledBlobFrameTransaction();

        _handler.SendNewTransaction(tx.Transaction);

        NewPooledTransactionHashesMessage72 announcement = Delivered<NewPooledTransactionHashesMessage72>().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(announcement.Sizes, Is.EqualTo(new[] { elided.GetLength() }));
            Assert.That(announcement.CellMask, Is.EqualTo(BlobCellMask.Full.ToBytes()));
        }
    }

    /// <summary>EIP-8437: the announced size of a blob-carrying type-6 is that of its complete pooled form with elided blob
    /// data, derived the same from its aggregate form, whose stripped proofs keep their lengths.</summary>
    [Test]
    public void Complete_pooled_size_is_derived_from_the_aggregate_form()
    {
        MempoolTransaction tx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        MempoolTransaction aggregate = MempoolTxDecoder.Instance.DecodeCompleteNotNull(ProofWrapperCodec.Normalize(tx)!, ProofWrapperCodec.TransactionBehaviors);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(aggregate.GetCompletePooledLength(), Is.EqualTo(BlobTransactionPayload.Elide(tx).GetLength()));
            Assert.That(aggregate.GetLength(), Is.LessThan(aggregate.GetCompletePooledLength()), "precondition: the aggregate form is shorter");
        }
    }

    [Test]
    public void Blob_carrying_frame_transaction_is_served_with_complete_proofs_and_elided_blob_data()
    {
        (MempoolTransaction tx, _) = PooledBlobFrameTransaction();
        using GetPooledTransactionsMessage request = new(new[] { tx.Hash!.ValueHash256 }.ToPooledList());

        Handle(request, Eth66MessageCode.GetPooledTransactions);

        MempoolTransaction served = Delivered<PooledTransactionsMessage66>().Single().EthMessage.Transactions.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(served.Hash, Is.EqualTo(tx.Hash));
            Assert.That(served.Frames!.Select(static f => f.Data.ToArray()), Is.EqualTo(tx.Frames!.Select(static f => f.Data.ToArray())));
            Assert.That(served.Frames!, Has.None.Matches<TxFrame>(static f => f!.IsProofStripped));
            Assert.That(((ShardBlobNetworkWrapper)served.NetworkWrapper!).Blobs, Is.Empty);
        }
    }

    /// <summary>An elided blob-carrying type-6 received in pooled exchange goes to cell sampling, which submits it once its
    /// blobs are available, rather than straight to the pool.</summary>
    [Test]
    public void Elided_blob_carrying_frame_transaction_received_is_sampled()
    {
        (MempoolTransaction tx, MempoolTransaction elided) = PooledBlobFrameTransaction();
        _txPool.NotifyAboutTx(default, default!).ReturnsForAnyArgs(AnnounceResult.RequestRequired);
        Handle(new NewPooledTransactionHashesMessage72([(byte)TxType.FrameTx], [elided.GetLength()], [tx.Hash!.ValueHash256], BlobCellMask.Full.ToBytes()),
            Eth72MessageCode.NewPooledTransactionHashes);
        long requestId = Delivered<GetPooledTransactionsMessage>().Single().RequestId;
        using PooledTransactionsMessage66 response = new(requestId, new PooledTransactionsMessage65(new[] { elided }.ToPooledList()));

        Handle(response, Eth66MessageCode.PooledTransactions);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_registry.HasRecordedTransaction(tx.Hash!.ValueHash256), Is.True);
            _txPool.DidNotReceiveWithAnyArgs().SubmitTx(default!, default);
        }
    }

    /// <summary>A frame transaction announced with a cell mask that arrives whole, or without blobs, is submitted directly, and
    /// its cell state dropped, as a type-3's is.</summary>
    [Test]
    public void Frame_transaction_announced_with_a_mask_but_received_whole_drops_its_cell_state([Values] bool carriesBlobs)
    {
        MempoolTransaction tx = carriesBlobs ? FrameTxTestFrames.LeanSphincsBlobTx(0) : FrameTxTestFrames.LeanSphincsTx(0, false, ((byte)0x0a, TestItem.KeccakB));
        _txPool.NotifyAboutTx(default, default!).ReturnsForAnyArgs(AnnounceResult.RequestRequired);
        Handle(new NewPooledTransactionHashesMessage72([(byte)TxType.FrameTx], [tx.GetLength()], [tx.Hash!.ValueHash256], BlobCellMask.Full.ToBytes()),
            Eth72MessageCode.NewPooledTransactionHashes);
        Assert.That(_registry.GetFullProviderAnnouncementCount(tx.Hash!.ValueHash256), Is.EqualTo(1), "precondition: tracked as a provider");
        long requestId = Delivered<GetPooledTransactionsMessage>().Single().RequestId;
        using PooledTransactionsMessage66 response = new(requestId, new PooledTransactionsMessage65(new[] { tx }.ToPooledList()));

        Handle(response, Eth66MessageCode.PooledTransactions);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_registry.GetFullProviderAnnouncementCount(tx.Hash!.ValueHash256), Is.Zero);
            _txPool.ReceivedWithAnyArgs(1).SubmitTx(default!, default);
        }
    }

    /// <summary>EIP-8437: a frame transaction's cells are retrieved only once its proofs validate, even from a provider
    /// announcing every cell, which a type-3's would be requested from at once.</summary>
    [Test]
    public void Frame_transaction_cells_are_requested_only_once_it_validates()
    {
        (MempoolTransaction tx, MempoolTransaction elided) = PooledBlobFrameTransaction();
        _txPool.NotifyAboutTx(default, default!).ReturnsForAnyArgs(AnnounceResult.RequestRequired);

        Handle(new NewPooledTransactionHashesMessage72([(byte)TxType.FrameTx], [elided.GetLength()], [tx.Hash!.ValueHash256], BlobCellMask.Full.ToBytes()),
            Eth72MessageCode.NewPooledTransactionHashes);
        GetCellsMessage72[] beforeValidation = Delivered<GetCellsMessage72>();
        long requestId = Delivered<GetPooledTransactionsMessage>().Single().RequestId;
        using PooledTransactionsMessage66 response = new(requestId, new PooledTransactionsMessage65(new[] { elided }.ToPooledList()));
        Handle(response, Eth66MessageCode.PooledTransactions);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(beforeValidation, Is.Empty);
            Assert.That(Delivered<GetCellsMessage72>(), Is.Not.Empty, "requested once the elided copy is validated");
        }
    }

    /// <summary>A pending cell request retried by maintenance, once the sampler's wait for a second provider ends, still waits
    /// for a frame transaction to validate: the gate precedes every request it could make, the full-fetch fallback included.</summary>
    [Test]
    public void Frame_transaction_pending_cell_request_retried_by_maintenance_waits_for_validation()
    {
        (MempoolTransaction tx, MempoolTransaction elided) = PooledBlobFrameTransaction();
        _txPool.NotifyAboutTx(default, default!).ReturnsForAnyArgs(AnnounceResult.RequestRequired);
        Handle(new NewPooledTransactionHashesMessage72([(byte)TxType.FrameTx], [elided.GetLength()], [tx.Hash!.ValueHash256], BlobCellMask.Full.ToBytes()),
            Eth72MessageCode.NewPooledTransactionHashes);

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + Eth72ProtocolHandler.SamplerProviderWait * 2);

        Assert.That(Delivered<GetCellsMessage72>(), Is.Empty);
    }

    /// <summary>A blob-carrying frame transaction the pool holds, with its elided pooled form.</summary>
    private (MempoolTransaction Tx, MempoolTransaction Elided) PooledBlobFrameTransaction()
    {
        MempoolTransaction tx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        MempoolTransaction elided = BlobTransactionPayload.Elide(tx);
        _txPool.TryGetPendingTransactionWithoutBlobs(tx.Hash!.ValueHash256, out Arg.Any<MempoolTransaction?>())
            .Returns(call =>
            {
                call[1] = elided;
                return true;
            });
        return (tx, elided);
    }

    /// <summary>Whether a cell mask is required depends on the announced types alone: a frame transaction announced without
    /// one is a whole-transaction announcement, even while an elided copy of it awaits cells.</summary>
    [Test]
    public void Frame_announcement_without_a_cell_mask_is_accepted_while_an_elided_copy_awaits_cells()
    {
        MempoolTransaction tx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        MempoolTransaction elided = MempoolTxDecoder.Instance.DecodeCompleteNotNull(ProofWrapperCodec.Normalize(tx)!, ProofWrapperCodec.TransactionBehaviors);
        Eip8288Dependencies.MarkAggregated(elided.Transaction);
        _registry.RecordTransaction(_handler, elided);

        Handle(new NewPooledTransactionHashesMessage72([(byte)TxType.FrameTx], [tx.GetLength()], [tx.Hash!.ValueHash256], BlobCellMask.Empty.ToBytes()),
            Eth72MessageCode.NewPooledTransactionHashes);

        _session.DidNotReceiveWithAnyArgs().InitiateDisconnect(default, default);
    }

    private static ProofWrapper Wrapper()
    {
        Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, false, ((byte)0x0a, TestItem.KeccakB));
        List<AggregatedDependency> deps = Eip8288Dependencies.Canonicalize(ProofWrapperCodec.AggregatedDependencies(tx));
        return ProofWrapperCodec.Create([ProofWrapperCodec.Normalize(tx)!], [tx], deps, [1, 2, 3]);
    }

    private void Handle<T>(T message, int code) where T : P2PMessage
    {
        IByteBuffer buffer = _serializer.ZeroSerialize(message);
        try
        {
            buffer.ReadByte();
            _handler.HandleMessage(new NettyBufferPacket(buffer) { PacketType = (byte)code });
        }
        finally { buffer.Release(); }
    }

    private T[] Delivered<T>() { lock (_delivered) return [.. _delivered.OfType<T>()]; }

    private sealed class AcceptingVerifier : ILeanProofVerifier
    {
        public void EnsureAvailable() { }
        public bool VerifyAggregate(ReadOnlySpan<byte> proof, IReadOnlyList<AggregatedDependency> claims) => true;
        public byte[] ProveAggregate(AggregationInput input) => [1];
    }
}
