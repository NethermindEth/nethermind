// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.Subprotocols;
using Nethermind.Network.Contract.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Network.P2P.Subprotocols.Eth.V66;
using Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V72;
using Nethermind.Network.P2P.Subprotocols.Eth.V72.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Test.Builders;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using PooledTransactionsMessage65 = Nethermind.Network.P2P.Subprotocols.Eth.V65.Messages.PooledTransactionsMessage;
using PooledTransactionsMessage66 = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage;
using TransactionsMessage = Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages.TransactionsMessage;
using RecordingBackgroundTaskScheduler = Nethermind.Network.Test.P2P.Subprotocols.Eth.V66.Eth66ProtocolHandlerTests.RecordingBackgroundTaskScheduler;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V72;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public class Eth72ProtocolHandlerTests
{
    private ISession _session = null!;
    private IMessageSerializationService _svc = null!;
    private ISyncServer _syncManager = null!;
    private ITxPool _transactionPool = null!;
    private IGossipPolicy _gossipPolicy = null!;
    private IChainHeadSpecProvider _specProvider = null!;
    private ITxPoolConfig _txPoolConfig = null!;
    private Block _genesisBlock = null!;
    private Eth72ProtocolHandler _handler = null!;
    private ITxGossipPolicy _txGossipPolicy = null!;
    private ITimerFactory _timerFactory = null!;
    private CompositeDisposable _disposables = null!;
    private BlobCustodyTracker _blobCustodyTracker = null!;
    private SparseBlobPoolPeerRegistry _sparseBlobPoolPeerRegistry = null!;
    private const int MaxSamplerTransactionAttempts = 64;
    private TestSparseBlobPeer _idlePeer = null!;
    private List<P2PMessage> _deliveredMessages = null!;

    [SetUp]
    public void Setup()
    {
        _specProvider = Substitute.For<IChainHeadSpecProvider>();
        _svc = Build.A.SerializationService().WithEth72(_specProvider).TestObject;

        _disposables = [];
        _deliveredMessages = [];
        _session = CreateSession();

        _syncManager = Substitute.For<ISyncServer>();
        _transactionPool = Substitute.For<ITxPool>();
        _transactionPool.MergeBlobCells(Arg.Any<Hash256>(), Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>())
            .Returns(BlobCellMergeResult.TransactionUnavailable);
        _gossipPolicy = Substitute.For<IGossipPolicy>();
        _txPoolConfig = Substitute.For<ITxPoolConfig>();
        _txPoolConfig.BlobsSupport.Returns(BlobsSupportMode.InMemory);
        _txPoolConfig.InMemoryBlobPoolSize.Returns(new TxPoolConfig().InMemoryBlobPoolSize);
        _txPoolConfig.SparseBlobProviderProbabilityPercent.Returns(15);
        _genesisBlock = Build.A.Block.Genesis.TestObject;
        _syncManager.Head.Returns(_genesisBlock.Header);
        _syncManager.Genesis.Returns(_genesisBlock.Header);
        _syncManager.LowestBlock.Returns(0UL);
        _timerFactory = Substitute.For<ITimerFactory>();
        _txGossipPolicy = Substitute.For<ITxGossipPolicy>();
        _txGossipPolicy.ShouldListenToGossipedTransactions.Returns(true);
        _txGossipPolicy.ShouldGossipTransaction(Arg.Any<Transaction>()).Returns(true);
        _blobCustodyTracker = new BlobCustodyTracker();
        _blobCustodyTracker.Update(BlobCellMask.Full);
        _sparseBlobPoolPeerRegistry = new SparseBlobPoolPeerRegistry(_transactionPool, _blobCustodyTracker, RunImmediatelyScheduler.Instance, LimboLogs.Instance);
        // Sampling needs at least two peers; tests that need fewer remove this one.
        _idlePeer = new TestSparseBlobPeer(TestItem.PublicKeyF);
        _sparseBlobPoolPeerRegistry.AddPeer(_idlePeer);
        _handler = new Eth72ProtocolHandler(
            _session,
            _svc,
            new NodeStatsManager(_timerFactory, LimboLogs.Instance),
            _syncManager,
            RunImmediatelyScheduler.Instance,
            _transactionPool,
            _gossipPolicy,
            new ForkInfo(_specProvider, _syncManager),
            LimboLogs.Instance,
            _txPoolConfig,
            _specProvider,
            _blobCustodyTracker,
            _sparseBlobPoolPeerRegistry,
            _txGossipPolicy);
        _handler.Init();
    }

    [TearDown]
    public void TearDown()
    {
        _handler?.Dispose();
        _session?.Dispose();
        _syncManager?.Dispose();
        _sparseBlobPoolPeerRegistry?.Dispose();
        _disposables.Dispose();
    }

    [Test]
    public void should_not_allocate_large_blob_gossip_caches_for_an_idle_peer()
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        using Eth72ProtocolHandler handler = CreateProbeHandler(_session, _sparseBlobPoolPeerRegistry);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(2 * 1024 * 1024));
    }

    [Test]
    public void registry_should_reject_over_quota_announcements_before_allocating_or_evicting()
    {
        ManualTimerFactory timers = new();
        ManualTimestamper clock = new();
        using SparseBlobPoolPeerRegistry registry = new(
            NullTxPool.Instance, _blobCustodyTracker, RunImmediatelyScheduler.Instance,
            LimboLogs.Instance, TimeSpan.Zero, timerFactory: timers, timestamper: clock);
        TestSparseBlobPeer[] peers = CreateSparseBlobPeers(registry, 1);

        const int capacity = 2048;
        for (int i = 0; i < capacity; i++)
        {
            Assert.That(registry.RecordAnnouncement(peers[0], HashFromInt(i), BlobCellMask.Full), Is.True);
        }

        Hash256[] rejectedHashes = Enumerable.Range(capacity, 1024).Select(HashFromInt).ToArray();
        registry.RecordAnnouncement(peers[0], rejectedHashes[0], BlobCellMask.Full);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int accepted = 0;
        foreach (Hash256 hash in rejectedHashes)
        {
            if (registry.RecordAnnouncement(peers[0], hash, BlobCellMask.Full)) accepted++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.Zero);
            Assert.That(allocated, Is.LessThan(65536), "Rejecting new hashes at capacity must not allocate tracking state.");
            Assert.That(registry.GetFullProviderAnnouncementCount(HashFromInt(0)), Is.EqualTo(1));
        }

        Assert.That(registry.RecordAnnouncement(peers[0], HashFromInt(0), BlobCellMask.FromIndices([4])), Is.True);
        clock.Add(TimeSpan.FromMinutes(6));
        timers.Timer.Fire();
        Assert.That(registry.RecordAnnouncement(peers[0], rejectedHashes[0], BlobCellMask.Full), Is.True);
    }

    [Test]
    public void registry_should_bound_concurrent_announcement_tracking()
    {
        using SparseBlobPoolPeerRegistry registry = new(
            NullTxPool.Instance, _blobCustodyTracker, RunImmediatelyScheduler.Instance,
            LimboLogs.Instance, TimeSpan.Zero, timerFactory: new ManualTimerFactory());
        TestSparseBlobPeer[] peers = CreateSparseBlobPeers(registry, 16);
        int accepted = 0;
        Parallel.For(0, 65536, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i =>
        {
            if (registry.RecordAnnouncement(peers[i % peers.Length], HashFromInt(i), BlobCellMask.Full))
            {
                Interlocked.Increment(ref accepted);
            }
        });

        int retained = Enumerable.Range(0, 65536).Count(i => registry.GetFullProviderAnnouncementCount(HashFromInt(i)) != 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.GreaterThan(16384));
            Assert.That(retained, Is.InRange(1, 16384));
        }
    }

    [Test]
    public void registry_should_admit_a_new_peer_when_global_tracking_is_full()
    {
        using SparseBlobPoolPeerRegistry registry = new(
            NullTxPool.Instance, _blobCustodyTracker, RunImmediatelyScheduler.Instance,
            LimboLogs.Instance, TimeSpan.Zero, timerFactory: new ManualTimerFactory());
        TestSparseBlobPeer[] peers = CreateSparseBlobPeers(registry, 9);
        for (int i = 0; i < 16384; i++)
        {
            Assert.That(registry.RecordAnnouncement(peers[i / 2048], HashFromInt(i), BlobCellMask.Full), Is.True);
        }

        Hash256 newHash = HashFromInt(16384);
        Assert.That(registry.RecordAnnouncement(peers[8], newHash, BlobCellMask.Full), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.GetFullProviderAnnouncementCount(newHash), Is.EqualTo(1));
            Assert.That(registry.GetFullProviderAnnouncementCount(HashFromInt(0)), Is.Zero);
        }
    }

    private static TestSparseBlobPeer[] CreateSparseBlobPeers(SparseBlobPoolPeerRegistry registry, int count)
    {
        TestSparseBlobPeer[] peers = new TestSparseBlobPeer[count];
        for (int i = 0; i < peers.Length; i++)
        {
            byte[] key = new byte[PublicKey.LengthInBytes];
            BinaryPrimitives.WriteInt32LittleEndian(key, i + 1);
            peers[i] = new TestSparseBlobPeer(new PublicKey(key));
            registry.AddPeer(peers[i]);
        }

        return peers;
    }

    private Eth72ProtocolHandler CreateProbeHandler(ISession session, SparseBlobPoolPeerRegistry registry) =>
        new(session, _svc,
            new NodeStatsManager(_timerFactory, LimboLogs.Instance), _syncManager,
            RunImmediatelyScheduler.Instance, NullTxPool.Instance, _gossipPolicy,
            new ForkInfo(_specProvider, _syncManager), LimboLogs.Instance,
            new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, _specProvider,
            _blobCustodyTracker, registry, _txGossipPolicy);

    [Test]
    public void Metadata_correct()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_handler.ProtocolCode, Is.EqualTo("eth"));
            Assert.That(_handler.Name, Is.EqualTo("eth72"));
            Assert.That(_handler.ProtocolVersion, Is.EqualTo(72));
            Assert.That(_handler.MessageIdSpaceSize, Is.EqualTo(22));
            Assert.That(_handler.IncludeInTxPool, Is.True);
            Assert.That(_handler.ClientId, Is.EqualTo(_session.Node?.ClientId));
            Assert.That(_handler.HeadHash, Is.Null);
            Assert.That(_handler.HeadNumber, Is.EqualTo(0));
        }
    }

    [Test]
    public void should_send_sparse_blob_tx_announcement_with_cell_mask()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithNonce(0UL)
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .SignedAndResolved()
            .MempoolTestObject;

        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
        BlobCellMask cellMask = BlobCellMask.FromIndices([1, 3]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, cellMask, out byte[][] cells), Is.True);

        tx = tx with
        {
            NetworkWrapper = wrapper with
            {
                Blobs = [],
                CellMask = cellMask,
                Cells = cells,
            }
        };

        _handler.SendNewTransaction(new LightTransaction(tx));

        _session.Received(1).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage72>(m =>
            m.Hashes.Count == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(cellMask.ToBytes())));
    }

    [Test]
    public void should_send_non_blob_tx_announcement_with_empty_fixed_cell_mask()
    {
        Transaction tx = Build.A.Transaction
            .WithNonce(0UL)
            .SignedAndResolved()
            .TestObject;

        _handler.SendNewTransactions([tx], sendFullTx: false);

        _session.Received(1).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage72>(m =>
            m.Hashes.Count == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(BlobCellMask.Empty.ToBytes())));
    }

    [Test]
    public void should_send_large_non_blob_tx_single_announcement_with_empty_fixed_cell_mask()
    {
        Transaction tx = Build.A.Transaction
            .WithNonce(0UL)
            .WithData(new byte[5 * 1024])
            .SignedAndResolved()
            .TestObject;

        _handler.SendNewTransaction(tx);

        _session.Received(1).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage72>(m =>
            m.Hashes.Count == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(BlobCellMask.Empty.ToBytes())));
    }

    [Test]
    public void should_reannounce_blob_tx_when_available_cell_mask_expands()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithNonce(0UL)
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .SignedAndResolved()
            .MempoolTestObject;

        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
        BlobCellMask firstMask = BlobCellMask.FromIndices([1]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, firstMask, out byte[][] firstCells), Is.True);
        BlobCellMask expandedMask = BlobCellMask.FromIndices([1, 3]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, expandedMask, out byte[][] expandedCells), Is.True);

        _handler.SendNewTransaction(new LightTransaction(tx with
        {
            NetworkWrapper = wrapper with
            {
                Blobs = [],
                CellMask = firstMask,
                Cells = firstCells,
            }
        }));

        _handler.SendNewTransaction(new LightTransaction(tx with
        {
            NetworkWrapper = wrapper with
            {
                Blobs = [],
                CellMask = expandedMask,
                Cells = expandedCells,
            }
        }));

        _session.Received(1).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage72>(m =>
            m.Hashes.Count == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(firstMask.ToBytes())));
        _session.Received(1).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage72>(m =>
            m.Hashes.Count == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(expandedMask.ToBytes())));
    }

    [Test]
    public void should_remember_announced_blob_masks_up_to_blob_pool_capacity([Values] bool exceedCapacity)
    {
        const int blobPoolSize = 2;
        _txPoolConfig.InMemoryBlobPoolSize.Returns(blobPoolSize);
        Transaction[] txs = Enumerable.Range(0, exceedCapacity ? blobPoolSize + 1 : blobPoolSize)
            .Select(static nonce => new LightTransaction(Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithNonce((ulong)nonce)
                .SignedAndResolved()
                .MempoolTestObject))
            .ToArray();

        foreach (Transaction tx in txs)
        {
            _handler.SendNewTransaction(tx);
        }

        _session.ClearReceivedCalls();
        _handler.SendNewTransaction(txs[0]);

        _session.Received(exceedCapacity ? 1 : 0).DeliverMessage(Arg.Any<NewPooledTransactionHashesMessage72>());
    }

    [Test]
    public void should_batch_blob_announcements_with_same_cell_mask()
    {
        MempoolTransaction first = BuildBlobTransaction(fullProvider: true);
        MempoolTransaction second = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(1UL)
            .SignedAndResolved()
            .MempoolTestObject;

        _handler.SendNewTransactions([new LightTransaction(first), new LightTransaction(second)], sendFullTx: false);

        _session.Received(1).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage72>(message =>
            message.Hashes.SequenceEqual(new ValueHash256[] { first.Hash!, second.Hash! })
            && message.CellMask.SequenceEqual(BlobCellMask.Full.ToBytes())));
    }

    [Test]
    public void should_announce_persisted_light_v1_blob_tx_with_elided_network_encoding_size()
    {
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        LightTransaction lightTx = (LightTransaction)LightTxDecoder.Decode(LightTxDecoder.Encode(tx)).Transaction;
        int elidedWireSize = BuildElidedBlobTransaction(tx).GetLength();

        _handler.SendNewTransactions([lightTx], sendFullTx: false);

        _session.Received(1).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage72>(m =>
            m.Hashes.Count == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.Sizes[0] == elidedWireSize &&
            m.Sizes[0] < tx.GetLength()));
    }

    [Test]
    public void announced_size_matches_the_elided_typed_transaction_encoding()
    {
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        MempoolTransaction elidedTx = BuildElidedBlobTransaction(tx);

        int announced = 0;
        _session.When(session => session.DeliverMessage(Arg.Any<NewPooledTransactionHashesMessage72>()))
            .Do(call => announced = ((NewPooledTransactionHashesMessage72)call[0]).Sizes[0]);

        _handler.SendNewTransaction(new LightTransaction(tx));

        // Peers compare the announced size with the decoded typed transaction envelope, excluding the enclosing
        // PooledTransactions list element's RLP string prefix.
        byte[] servedTxBytes = MempoolTxDecoder.Instance
            .Encode(elidedTx, RlpBehaviors.SkipTypedWrapping);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(announced, Is.EqualTo(servedTxBytes.Length));
            Assert.That(announced, Is.GreaterThan(tx.Transaction.GetLength() + 8));
        }
    }

    [Test]
    public void should_not_announce_legacy_light_v1_blob_tx_with_unknown_network_size()
    {
        // The elided network-encoding size is not present in legacy entries.
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        LightTransaction legacyLightTx = new(
            timestamp: tx.Timestamp,
            sender: tx.SenderAddress!,
            nonce: (ulong)tx.Nonce,
            hash: tx.Hash!,
            value: tx.Value,
            gasLimit: (ulong)tx.GasLimit,
            gasPrice: tx.GasPrice,
            maxFeePerGas: tx.DecodedMaxFeePerGas,
            maxFeePerBlobGas: tx.MaxFeePerBlobGas!.Value,
            blobVersionHashes: tx.BlobVersionedHashes!,
            size: tx.GetLength(),
            proofVersion: ProofVersion.V1,
            blobCellMask: BlobCellMask.Full,
            sparseBlobNetworkSize: 0,
            type: TxType.Blob);

        _handler.SendNewTransactions([legacyLightTx], sendFullTx: false);

        _session.DidNotReceive().DeliverMessage(Arg.Any<NewPooledTransactionHashesMessage72>());
    }

    [Test]
    public void should_not_announce_blob_tx_without_network_wrapper()
    {
        Transaction tx = BuildBlobTransaction(fullProvider: true).Transaction;

        _handler.SendNewTransaction(tx);

        _session.DidNotReceive().DeliverMessage(Arg.Any<NewPooledTransactionHashesMessage72>());
    }

    [Test]
    public void should_request_blob_cells_asynchronously_after_announcement()
    {
        RecreateHandler(providerProbabilityPercent: 100);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;

        BlobCellMask announcementMask = BlobCellMask.Full;
        _blobCustodyTracker.Update(BlobCellMask.FromIndices([2, 7]));

        Hash256 hash = tx.Hash!;
        _transactionPool.NotifyAboutTx(hash, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 message = new(
            [(byte)TxType.Blob],
            [1024],
            [hash],
            announcementMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes);

        _session.Received(1).DeliverMessage(Arg.Is<GetPooledTransactionsMessage>(m =>
            m.EthMessage.Hashes.Count == 1 &&
            m.EthMessage.Hashes[0] == hash));
        _session.Received(1).DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.PacketType == Eth72MessageCode.GetCells &&
            m.Hashes[0] == hash &&
            m.CellMask.SequenceEqual(announcementMask.ToBytes())));

        _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(tx.Transaction));

        _session.Received(1).DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.PacketType == Eth72MessageCode.GetCells &&
            m.Hashes[0] == hash &&
            m.CellMask.SequenceEqual(announcementMask.ToBytes())));
    }

    [Test]
    public void should_log_blob_cell_request_at_trace()
    {
        TestLogger logger = new() { IsDebug = false };
        RecreateHandler(logManager: new OneLoggerLogManager(new ILogger(logger)));
        HandleIncomingStatusMessage();

#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(((ISparseBlobPoolPeer)_handler).TrySendGetCells(HashFromInt(1), BlobCellMask.FromIndices([1])), Is.True);
#pragma warning restore NUnit2045
        Assert.That(logger.LogList, Has.Some.Contains("requesting blob cells"));
    }

    [Test]
    public void should_preserve_pending_mask_expanded_while_request_is_sent()
    {
        RecreateHandler();
        BlobCellMask initialCustodyMask = BlobCellMask.FromIndices([4]);
        BlobCellMask expandedCustodyMask = BlobCellMask.FromIndices([4, 5, 6]);
        _blobCustodyTracker.Update(initialCustodyMask);
        MempoolTransaction tx = BuildSamplerBlobTransaction();
        Hash256 hash = tx.Hash!;
        BlobCellMask initialRequestMask = _sparseBlobPoolPeerRegistry.GetRequestMask(hash, BlobCellMask.Full, 15);
        _transactionPool.IsKnown(hash).Returns(true);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [hash],
            BlobCellMask.Full.ToBytes());
        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        Assert.That(_deliveredMessages.OfType<GetCellsMessage72>(), Is.Empty);

        ISparseBlobPoolPeer handlerPeer = _handler;
        Assert.That(_sparseBlobPoolPeerRegistry.RecordTransaction(handlerPeer, BuildElidedBlobTransaction(tx)), Is.Null);
        TestSparseBlobPeer temporaryProvider = new(TestItem.PublicKeyC);
        _sparseBlobPoolPeerRegistry.AddPeer(temporaryProvider);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(temporaryProvider, hash, BlobCellMask.Full);

        int localMaskLookups = 0;
        _transactionPool.TryGetPendingBlobCellMask(hash, out Arg.Any<BlobCellMask>())
            .Returns(call =>
            {
                call[1] = BlobCellMask.Empty;
                if (Interlocked.Increment(ref localMaskLookups) == 1)
                {
                    _sparseBlobPoolPeerRegistry.RemovePeer(temporaryProvider);
                }

                return false;
            });

        BlobCellMask expandedRequestMask = BlobCellMask.Empty;
        int expanded = 0;
        _session.When(s => s.DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 && m.Hashes[0] == hash)))
            .Do(_ =>
            {
                if (Interlocked.Exchange(ref expanded, 1) != 0)
                {
                    return;
                }

                _blobCustodyTracker.Update(expandedCustodyMask);
                expandedRequestMask = _sparseBlobPoolPeerRegistry.GetRequestMask(hash, BlobCellMask.Full, 15);
                using NewPooledTransactionHashesMessage72 expandedAnnouncement = new(
                    [(byte)TxType.Blob],
                    [1024],
                    [hash],
                    BlobCellMask.Full.ToBytes());
                HandleZeroMessage(expandedAnnouncement, Eth72MessageCode.NewPooledTransactionHashes);
            });

        _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(tx.Transaction));

        BlobCellMask expectedRemainingMask = expandedRequestMask.Except(initialRequestMask);
        Assert.That(expectedRemainingMask.IsEmpty, Is.False);
        TestSparseBlobPeer retryProvider = new(TestItem.PublicKeyD);
        _sparseBlobPoolPeerRegistry.AddPeer(retryProvider);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(retryProvider, hash, BlobCellMask.Full);

        _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(tx.Transaction));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expanded, Is.EqualTo(1));
            Assert.That(temporaryProvider.CellRequests, Is.Empty);
            Assert.That(retryProvider.CellRequests, Is.EqualTo(new[] { (hash, expectedRemainingMask) }));
        }
    }

    [Test]
    public void should_reject_blob_announcement_without_cell_mask()
    {
        using NewPooledTransactionHashesMessage72 message = new(
            [(byte)TxType.Blob],
            [1024],
            [Hash256.Zero],
            []);

        HandleIncomingStatusMessage();

        Assert.That(() => HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes), Throws.TypeOf<RlpReaderException>());
    }

    [Test]
    public void should_reject_blob_announcement_with_empty_cell_mask()
    {
        using NewPooledTransactionHashesMessage72 message = new(
            [(byte)TxType.Blob],
            [1024],
            [Hash256.Zero],
            BlobCellMask.Empty.ToBytes());

        HandleIncomingStatusMessage();

        Assert.That(() => HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes), Throws.TypeOf<SubprotocolException>());
    }

    [Test]
    public void should_accept_non_blob_announcement_and_ignore_cell_mask([Values] bool hasCellMask)
    {
        Hash256 hash = HashFromInt(1);
        _transactionPool.NotifyAboutTx(hash, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        using NewPooledTransactionHashesMessage72 message = new(
            [(byte)TxType.EIP1559],
            [1024],
            [hash],
            (hasCellMask ? BlobCellMask.FromIndices([1]) : BlobCellMask.Empty).ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes);

        _session.Received(1).DeliverMessage(Arg.Is<GetPooledTransactionsMessage>(m =>
            m.EthMessage.Hashes.Count == 1 &&
            m.EthMessage.Hashes[0] == hash));
        _session.DidNotReceive().DeliverMessage(Arg.Any<GetCellsMessage72>());
    }

    // The frame-transaction gate reads the head spec, and an announcement carries up to MaxCount entries.
    [Test]
    public void should_resolve_the_frame_tx_gate_once_per_announcement()
    {
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();
        spec.IsEip8141Enabled.Returns(true);
        _specProvider.GetCurrentHeadSpec().Returns(spec);
        _transactionPool.NotifyAboutTx(Arg.Any<ValueHash256>(), Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        Hash256[] hashes = [HashFromInt(1), HashFromInt(2), HashFromInt(3)];
        using NewPooledTransactionHashesMessage72 message = new(
            [.. Enumerable.Repeat((byte)TxType.FrameTx, hashes.Length)],
            [.. Enumerable.Repeat(1024, hashes.Length)],
            [.. hashes],
            BlobCellMask.Empty.ToBytes());

        HandleIncomingStatusMessage();
        _specProvider.ClearReceivedCalls();
        HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes);

        _specProvider.Received(1).GetCurrentHeadSpec();
        _session.Received(1).DeliverMessage(Arg.Is<GetPooledTransactionsMessage>(m =>
            m.EthMessage.Hashes.Count == hashes.Length));
    }

    // Delivery validates every transaction in the packet, so the same gate has to be resolved once there too.
    [Test]
    public void should_resolve_the_frame_tx_gate_once_per_delivered_packet()
    {
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();
        spec.IsEip8141Enabled.Returns(true);
        _specProvider.GetCurrentHeadSpec().Returns(spec);

        MempoolTransaction[] transactions = [FrameTx(TestItem.PrivateKeyA), FrameTx(TestItem.PrivateKeyB), FrameTx(TestItem.PrivateKeyC)];
        using TransactionsMessage message = new(transactions.ToPooledList());

        HandleIncomingStatusMessage();
        _specProvider.ClearReceivedCalls();
        HandleZeroMessage(message, Eth62MessageCode.Transactions);

        _specProvider.Received(1).GetCurrentHeadSpec();
        _transactionPool.Received(transactions.Length).SubmitTx(Arg.Is<MempoolTransaction>(tx => tx.Transaction.Type == TxType.FrameTx), Arg.Any<TxHandlingOptions>());
    }

    // The pool charges a peer's share of the per-head validation time to whoever submits, so the handler must
    // identify itself; a share the pool reports spent counts towards this peer's flood limits.
    [Test]
    public void Frame_txs_are_submitted_as_this_peer_for_its_validation_share()
    {
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();
        spec.IsEip8141Enabled.Returns(true);
        _specProvider.GetCurrentHeadSpec().Returns(spec);
        ITxPool pool = Substitute.For<ITxPool, IRecyclableTxPool>();
        ((IRecyclableTxPool)pool).SubmitOwnedTx(Arg.Any<MempoolTransaction>(), Arg.Any<object?>(), out Arg.Any<bool>())
            .Returns(AcceptTxResult.FramePeerValidationBudgetSpent);
        _transactionPool = pool;
        RecreateHandler();

        MempoolTransaction[] transactions = [FrameTx(TestItem.PrivateKeyA), FrameTx(TestItem.PrivateKeyB)];
        using TransactionsMessage message = new(transactions.ToPooledList());

        HandleIncomingStatusMessage();
        HandleZeroMessage(message, Eth62MessageCode.Transactions);

        ((IRecyclableTxPool)pool).Received(transactions.Length).SubmitOwnedTx(Arg.Any<MempoolTransaction>(), _handler, out Arg.Any<bool>());
    }

    // This handler has its own submission loop, so it needs the same stop once an invalid transaction closes the session.
    [Test]
    public void should_stop_submitting_the_rest_of_a_packet_after_an_invalid_transaction_requests_a_disconnect()
    {
        HandleIncomingStatusMessage();
        _session.When(static s => s.InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>()))
            .Do(_ => _session.IsClosing.Returns(true));
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>())
            .Returns(AcceptTxResult.Invalid, AcceptTxResult.Accepted, AcceptTxResult.Accepted);
        using TransactionsMessage message = new(Build.A.Transaction.SignedAndResolved().TestObjectNTimes(3).Select(static tx => (MempoolTransaction)tx).ToPooledList(3));

        HandleZeroMessage(message, Eth62MessageCode.Transactions);

        using (Assert.EnterMultipleScope())
        {
            _session.Received(1).InitiateDisconnect(DisconnectReason.InvalidTxReceived, "invalid tx");
            _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        }
    }

    [Test]
    public void should_reject_announcement_above_peer_admission_limit()
    {
        const int count = NewPooledTransactionHashesMessage72.MaxCount + 1;
        byte[] types = new byte[count];
        int[] sizes = new int[count];
        ValueHash256[] hashes = new ValueHash256[count];
        Array.Fill(types, (byte)TxType.EIP1559);
        Array.Fill(sizes, 1024);
        for (int i = 0; i < hashes.Length; i++)
        {
            hashes[i] = HashFromInt(i);
        }

        using NewPooledTransactionHashesMessage72 message = new(types, sizes, hashes, BlobCellMask.Empty.ToBytes());
        HandleIncomingStatusMessage();

        Assert.That(() => HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes), Throws.TypeOf<RlpLimitException>());
    }

    [Test]
    public void should_not_request_sparse_transaction_when_announcement_quota_is_exhausted()
    {
        const int maxAnnouncementsPerPeer = 2048;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        ISparseBlobPoolPeer announcingPeer = _handler;
        int accepted = 0;
        for (int i = 0; i < maxAnnouncementsPerPeer; i++)
        {
            if (_sparseBlobPoolPeerRegistry.RecordAnnouncement(announcingPeer, HashFromInt(i), cellMask))
            {
                accepted++;
            }
        }

        Assert.That(accepted, Is.EqualTo(maxAnnouncementsPerPeer));

        Hash256 rejectedHash = HashFromInt(maxAnnouncementsPerPeer);
        _transactionPool.NotifyAboutTx(rejectedHash, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        using NewPooledTransactionHashesMessage72 message = new(
            [(byte)TxType.Blob],
            [1024],
            [rejectedHash],
            cellMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes);

        _transactionPool.DidNotReceive().NotifyAboutTx(rejectedHash, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(WasPooledTransactionRequested(rejectedHash), Is.False);
            Assert.That(WasCellTransactionRequested(rejectedHash), Is.False);
        }
    }

    [Test]
    public void registry_should_release_announcement_quota_after_sparse_submission()
    {
        const int maxAnnouncementsPerPeer = 2048;
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        registry.AddPeer(peer);
        _transactionPool.ValidateTxForBlobSampling(tx).Returns(AcceptTxResult.Accepted);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.Accepted);

        int accepted = 0;
        for (int i = 0; i < maxAnnouncementsPerPeer - 1; i++)
        {
            if (registry.RecordAnnouncement(peer, HashFromInt(i), cellMask))
            {
                accepted++;
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.EqualTo(maxAnnouncementsPerPeer - 1));
            Assert.That(registry.RecordAnnouncement(peer, tx.Hash!, cellMask), Is.True);
            Assert.That(registry.RecordAnnouncement(peer, HashFromInt(maxAnnouncementsPerPeer), cellMask), Is.False);

            Assert.That(registry.RecordTransaction(peer, tx), Is.Null);
            Assert.That(registry.RecordCells(peer, tx.Hash!, cellMask, cells), Is.True);
        }

        Assert.That(registry.RecordAnnouncement(peer, HashFromInt(maxAnnouncementsPerPeer), cellMask), Is.True);
    }

    [Test]
    public void should_use_canonical_cell_request_code_for_geth_peer()
    {
        RecreateHandler(providerProbabilityPercent: 100);
        _session.Node!.ClientId = "Geth/v1.16.0-unstable/windows-amd64/go1.24.2";
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;

        BlobCellMask announcementMask = BlobCellMask.Full;
        _blobCustodyTracker.Update(BlobCellMask.FromIndices([2, 7]));
        Hash256 hash = tx.Hash!;
        _transactionPool.NotifyAboutTx(hash, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 message = new(
            [(byte)TxType.Blob],
            [1024],
            [hash],
            announcementMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes);

        _session.Received(1).DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.PacketType == Eth72MessageCode.GetCells &&
            m.Hashes[0] == hash &&
            m.CellMask.SequenceEqual(announcementMask.ToBytes())));
    }

    [Test]
    public void normal_mode_should_wait_for_transaction_and_two_provider_announcements_before_sampled_request()
    {
        RecreateHandler(providerProbabilityPercent: 0);
        BlobCellMask requestMask = BlobCellMask.FromIndices([2, 7]);
        _blobCustodyTracker.Update(requestMask);
        MempoolTransaction tx = BuildSparseBlobTransaction(out _, out _, out _, 0);
        for (ulong nonce = 1; _sparseBlobPoolPeerRegistry.GetRequestMask(tx.Hash!, BlobCellMask.Full, 15).IsFull; nonce++)
        {
            Assert.That(nonce, Is.LessThan(MaxSamplerTransactionAttempts), "Could not build a sampler blob transaction.");
            tx = BuildSparseBlobTransaction(out _, out _, out _, nonce);
        }

        Hash256 hash = tx.Hash!;
        _transactionPool.NotifyAboutTx(hash, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 firstAnnouncement = new(
            [(byte)TxType.Blob],
            [1024],
            [hash],
            BlobCellMask.Full.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(firstAnnouncement, Eth72MessageCode.NewPooledTransactionHashes);

        _session.DidNotReceive().DeliverMessage(Arg.Any<GetCellsMessage72>());

        Assert.That(_sparseBlobPoolPeerRegistry.RecordTransaction((ISparseBlobPoolPeer)_handler, tx), Is.Null);
        _transactionPool.Received(1).ValidateTxForBlobSampling(tx);
        _session.DidNotReceive().DeliverMessage(Arg.Any<GetCellsMessage72>());

        TestSparseBlobPeer secondProvider = new(TestItem.PublicKeyC);
        _sparseBlobPoolPeerRegistry.AddPeer(secondProvider);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(secondProvider, hash, BlobCellMask.Full);
        BlobCellMask sampledMask = _sparseBlobPoolPeerRegistry.GetRequestMask(hash, BlobCellMask.Full, 15);
        Assert.That(_sparseBlobPoolPeerRegistry.TryRequestCells(hash, sampledMask, TestItem.PublicKeyD), Is.True);

        GetCellsMessage72? handlerRequest = _deliveredMessages.OfType<GetCellsMessage72>().LastOrDefault();
        (Hash256 Hash, BlobCellMask CellMask) request = secondProvider.CellRequests.Count == 1
            ? secondProvider.CellRequests[0]
            : (handlerRequest!.Hashes[0].ToHash256(), BlobCellMask.FromBytes(handlerRequest.CellMask));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondProvider.CellRequests.Count + (handlerRequest is null ? 0 : 1), Is.EqualTo(1));
            Assert.That(request.Hash, Is.EqualTo(hash));
            Assert.That((sampledMask & requestMask), Is.EqualTo(requestMask));
            Assert.That(sampledMask.Except(requestMask).Count, Is.EqualTo(1));
            Assert.That(request.CellMask, Is.EqualTo(sampledMask));
        }
    }

    [Test]
    public void normal_mode_should_request_full_cells_from_full_provider_when_selected_as_provider()
    {
        RecreateHandler(providerProbabilityPercent: 100);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;

        _blobCustodyTracker.Update(BlobCellMask.FromIndices([2, 7]));
        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 message = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            BlobCellMask.Full.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes);

        _session.Received(1).DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(BlobCellMask.Full.ToBytes())));
    }

    [Test]
    public void normal_mode_should_request_full_cells_when_too_few_peers_to_sample([Values] bool fullAnnouncement)
    {
        RecreateHandler();
        _blobCustodyTracker.Update(BlobCellMask.FromIndices([2, 7]));
        MempoolTransaction tx = BuildSamplerBlobTransaction();
        _sparseBlobPoolPeerRegistry.RemovePeer(_idlePeer);
        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 message = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            (fullAnnouncement ? BlobCellMask.Full : BlobCellMask.FromIndices([2, 7, 9])).ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes);

        if (fullAnnouncement)
        {
            _session.Received(1).DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
                m.Hashes.Length == 1 &&
                m.Hashes[0] == tx.Hash &&
                m.CellMask.SequenceEqual(BlobCellMask.Full.ToBytes())));
        }
        else
        {
            _session.DidNotReceive().DeliverMessage(Arg.Any<GetCellsMessage72>());
        }
    }

    [Test]
    public void single_peer_should_retry_full_cell_requests_over_in_flight_budget()
    {
        _blobCustodyTracker.Update(BlobCellMask.FromIndices([2, 7]));
        _sparseBlobPoolPeerRegistry.RemovePeer(_idlePeer);
        const int count = 17;
        byte[] types = new byte[count];
        int[] sizes = new int[count];
        ValueHash256[] hashes = new ValueHash256[count];
        for (int i = 0; i < count; i++)
        {
            types[i] = (byte)TxType.Blob;
            sizes[i] = 1024;
            hashes[i] = HashFromInt(i);
        }

        using NewPooledTransactionHashesMessage72 message = new(types, sizes, hashes, BlobCellMask.Full.ToBytes());
        HandleIncomingStatusMessage();
        HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes);

        GetCellsMessage72[] requests = [.. _deliveredMessages.OfType<GetCellsMessage72>()];
        Assert.That(requests, Has.Length.EqualTo(count - 1));

        _sparseBlobPoolPeerRegistry.OnCellsRequestCompleted(requests[0].Hashes[0].ToHash256(), BlobCellMask.Full, (ISparseBlobPoolPeer)_handler);
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1));

        _session.Received(1).DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == hashes[count - 1] &&
            m.CellMask.SequenceEqual(BlobCellMask.Full.ToBytes())));
    }

    [Test]
    public void sampler_should_fetch_full_cells_when_second_provider_wait_ends([Values] bool peerLeaves)
    {
        ManualTimestamper clock = UseManualClock();
        MempoolTransaction tx = AnnounceParkedSamplerTransaction();
        if (peerLeaves)
        {
            _sparseBlobPoolPeerRegistry.RemovePeer(_idlePeer);
        }

        _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(tx.Transaction));
        ISparseBlobPoolPeer handler = _handler;
        handler.MaintainSparseBlobState(clock.UtcNowOffset + Eth72ProtocolHandler.SamplerProviderWait / 2);
        _session.DidNotReceive().DeliverMessage(Arg.Any<GetCellsMessage72>());

        handler.MaintainSparseBlobState(clock.UtcNowOffset + Eth72ProtocolHandler.SamplerProviderWait * 2);

        _session.Received(1).DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(BlobCellMask.Full.ToBytes())));
    }

    [Test]
    public void sampler_should_sample_when_second_provider_announces_before_wait_ends()
    {
        MempoolTransaction tx = AnnounceParkedSamplerTransaction();
        Hash256 hash = tx.Hash!;
        TestSparseBlobPeer secondProvider = new(TestItem.PublicKeyC);
        _sparseBlobPoolPeerRegistry.AddPeer(secondProvider);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(secondProvider, hash, BlobCellMask.Full);
        BlobCellMask sampledMask = _sparseBlobPoolPeerRegistry.GetRequestMask(hash, BlobCellMask.Full, 15);

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + Eth72ProtocolHandler.SamplerProviderWait * 2);

        BlobCellMask requestedMask = BlobCellMask.Empty;
        foreach (GetCellsMessage72 request in _deliveredMessages.OfType<GetCellsMessage72>())
        {
            requestedMask |= BlobCellMask.FromBytes(request.CellMask);
        }

        foreach ((Hash256 _, BlobCellMask cellMask) in secondProvider.CellRequests)
        {
            requestedMask |= cellMask;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sampledMask.IsFull, Is.False);
            Assert.That(requestedMask, Is.EqualTo(sampledMask));
        }
    }

    [Test]
    public void sampler_should_not_fetch_full_cells_when_two_providers_wait_for_transaction_body()
    {
        MempoolTransaction tx = AnnounceParkedSamplerTransaction(recordBody: false);
        TestSparseBlobPeer secondProvider = new(TestItem.PublicKeyC);
        _sparseBlobPoolPeerRegistry.AddPeer(secondProvider);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(secondProvider, tx.Hash!, BlobCellMask.Full);

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + Eth72ProtocolHandler.SamplerProviderWait * 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_deliveredMessages.OfType<GetCellsMessage72>(), Is.Empty);
            Assert.That(secondProvider.CellRequests, Is.Empty);
        }
    }

    /// <summary>Announces a sampler-role transaction in full from the handler peer so its cells wait for a second provider.</summary>
    private MempoolTransaction AnnounceParkedSamplerTransaction(bool recordBody = true)
    {
        _blobCustodyTracker.Update(BlobCellMask.FromIndices([2, 7]));
        MempoolTransaction tx = BuildSparseBlobTransaction(out _, out _, out _, 0);
        for (ulong nonce = 1; _sparseBlobPoolPeerRegistry.GetRequestMask(tx.Hash!, BlobCellMask.Full, 15).IsFull; nonce++)
        {
            Assert.That(nonce, Is.LessThan(MaxSamplerTransactionAttempts), "Could not build a sampler blob transaction.");
            tx = BuildSparseBlobTransaction(out _, out _, out _, nonce);
        }

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 message = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            BlobCellMask.Full.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes);
        if (recordBody)
        {
            Assert.That(_sparseBlobPoolPeerRegistry.RecordTransaction((ISparseBlobPoolPeer)_handler, tx), Is.Null);
        }

        _session.DidNotReceive().DeliverMessage(Arg.Any<GetCellsMessage72>());
        return tx;
    }

    [Test]
    public void custody_with_64_columns_should_request_all_announced_sparse_cells()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask announcementMask = BlobCellMask.FromIndices([2, 7]);
        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 message = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            announcementMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(message, Eth72MessageCode.NewPooledTransactionHashes);

        _session.Received(1).DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(announcementMask.ToBytes())));
    }

    [Test]
    public void should_send_elided_v1_blob_payload_in_pooled_transactions_response()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        int fullTxLength = tx.GetLength();

        _transactionPool.TryGetPendingTransactionWithoutBlobs(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = BuildElidedBlobTransaction(tx);
                return true;
            });

        using GetPooledTransactionsMessage request = new(new[] { tx.Hash! }.Select(static h => h.ValueHash256).ToArray().ToPooledList());

        HandleIncomingStatusMessage();
        HandleZeroMessage(request, Eth66MessageCode.GetPooledTransactions);

        _transactionPool.Received(1).TryGetPendingTransactionWithoutBlobs(tx.Hash!, out Arg.Any<MempoolTransaction>());
        _transactionPool.DidNotReceive().TryGetPendingTransaction(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>());
        _transactionPool.DidNotReceive().TryGetPendingBlobCellMaskAndNetworkForm(Arg.Any<ValueHash256>(), out Arg.Any<BlobCellMask>(), out Arg.Any<IOwnedReadOnlyList<byte>>());
        _session.Received(1).DeliverMessage(Arg.Is<PooledTransactionsMessage>(m =>
            IsElidedBlobResponse(m, fullTxLength, ProofVersion.V1)));
    }

    [Test]
    public void should_send_elided_v0_blob_payload_in_pooled_transactions_response()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Cancun.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        int fullTxLength = tx.GetLength();

        _transactionPool.TryGetPendingTransactionWithoutBlobs(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = BuildElidedBlobTransaction(tx);
                return true;
            });

        using GetPooledTransactionsMessage request = new(new[] { tx.Hash! }.Select(static h => h.ValueHash256).ToArray().ToPooledList());

        HandleIncomingStatusMessage();
        HandleZeroMessage(request, Eth66MessageCode.GetPooledTransactions);

        _transactionPool.Received(1).TryGetPendingTransactionWithoutBlobs(tx.Hash!, out Arg.Any<MempoolTransaction>());
        _transactionPool.DidNotReceive().TryGetPendingTransaction(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>());
        _session.Received(1).DeliverMessage(Arg.Is<PooledTransactionsMessage>(m =>
            IsElidedBlobResponse(m, fullTxLength, ProofVersion.V0)));
    }

    [Test]
    public void should_announce_v0_blob_tx_with_elided_network_encoding_size()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Cancun.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        int elidedWireSize = BuildElidedBlobTransaction(tx).GetLength();

        _handler.SendNewTransaction(new LightTransaction(tx));

        _session.Received(1).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage72>(m =>
            m.Hashes.Count == 1
            && m.Hashes[0] == tx.Hash
            && m.Sizes.Count == 1
            && m.Sizes[0] == elidedWireSize
            && m.Sizes[0] < tx.GetLength()));
    }

    [Test]
    public void should_budget_pooled_response_using_elided_blob_size()
    {
        MempoolTransaction template = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        int transactionCount = TransactionsMessage.MaxPacketSize / template.GetLength() + 2;
        Dictionary<ValueHash256, MempoolTransaction> transactions = [with(transactionCount)];
        Hash256[] hashes = new Hash256[transactionCount];
        for (int i = 0; i < transactionCount; i++)
        {
            Transaction tx = new();
            template.CopyTo(tx);
            tx.Nonce = (ulong)i;
            tx.Hash = tx.CalculateHash();
            transactions.Add(tx.Hash.ValueHash256, BuildElidedBlobTransaction(template with { Transaction = tx }));
            hashes[i] = tx.Hash;
        }

        _transactionPool.TryGetPendingTransactionWithoutBlobs(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>())
            .Returns(call =>
            {
                bool found = transactions.TryGetValue(call.ArgAt<ValueHash256>(0), out MempoolTransaction tx);
                call[1] = tx!;
                return found;
            });
        using GetPooledTransactionsMessage request = new(hashes.Select(static h => h.ValueHash256).ToArray().ToPooledList());

        HandleIncomingStatusMessage();
        HandleZeroMessage(request, Eth66MessageCode.GetPooledTransactions);

        _session.Received(1).DeliverMessage(Arg.Is<PooledTransactionsMessage>(message =>
            message.EthMessage.Transactions.Count == transactionCount));
    }

    /// <summary>EIP-8437: a transaction known only from a proof wrapper is not served, while its complete form is.</summary>
    [Test]
    public void should_not_serve_a_transaction_with_stripped_proofs([Values] bool stripped)
    {
        Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: false, (TestItem.KeccakA, TestItem.KeccakB));
        if (stripped) tx = Eip8288Dependencies.Strip(tx);
        _transactionPool.TryGetPendingTransactionWithoutBlobs(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>())
            .Returns(call =>
            {
                call[1] = new MempoolTransaction(tx, null);
                return true;
            });
        using GetPooledTransactionsMessage request = new(new[] { tx.Hash!.ValueHash256 }.ToPooledList());

        HandleIncomingStatusMessage();
        HandleZeroMessage(request, Eth66MessageCode.GetPooledTransactions);

        _session.Received(1).DeliverMessage(Arg.Is<PooledTransactionsMessage>(message =>
            message.EthMessage.Transactions.Count == (stripped ? 0 : 1)));
    }

    [Test]
    public void should_reject_reordered_or_duplicate_pooled_response(
        [Values(true, false)] bool duplicate)
    {
        Transaction first = Build.A.Transaction.WithNonce(1UL).SignedAndResolved().TestObject;
        Transaction second = Build.A.Transaction.WithNonce(2UL).SignedAndResolved().TestObject;
        _transactionPool.NotifyAboutTx(Arg.Any<ValueHash256>(), Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)first.Type, (byte)second.Type],
            [first.GetLength(), second.GetLength()],
            [first.Hash!, second.Hash!],
            BlobCellMask.Empty.ToBytes());
        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        long requestId = GetLastGetPooledTransactionsRequestId(first.Hash!);
        MempoolTransaction[] returned = duplicate ? [first, first] : [second, first];
        using PooledTransactionsMessage66 response = new(
            requestId,
            new PooledTransactionsMessage65(returned.ToPooledList()));

        Assert.That(
            () => HandleZeroMessage(response, Eth66MessageCode.PooledTransactions),
            Throws.TypeOf<SubprotocolException>());
    }

    [Test]
    public void should_not_request_unsupported_transaction_type()
    {
        Hash256 hash = HashFromInt(1);
        using NewPooledTransactionHashesMessage72 announcement = new(
            [byte.MaxValue],
            [100],
            [hash],
            BlobCellMask.Empty.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);

        _transactionPool.DidNotReceive().NotifyAboutTx(hash, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>());
        Assert.That(WasPooledTransactionRequested(hash), Is.False);
    }

    [Test]
    public void should_ignore_malformed_unsolicited_pooled_response_without_decoding_payload()
    {
        using PooledTransactionsMessage66 response = new(
            1111,
            new PooledTransactionsMessage65(Array.Empty<MempoolTransaction>().ToPooledList()));
        using DisposableByteBuffer packet = _svc.ZeroSerialize(response).AsDisposable();
        packet.EnsureWritable(1);
        packet.WriteByte(0);
        packet.ReadByte();

        HandleIncomingStatusMessage();

        Assert.That(
            () => _handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = Eth66MessageCode.PooledTransactions }),
            Throws.Nothing);
    }

    // One method per case: these read an object back from the process-wide TxDecoder.TxObjectPool, and a
    // [NonParallelizable] on a parameterized method does not keep other fixtures' decoders away (nunit/nunit#3371).
    [Test, NonParallelizable]
    public void should_handle_announced_v0_blob_pooled_response_with_full_blobs_and_reject_late_cells() =>
        AssertAnnouncedV0BlobPooledResponseIsHandledAndLateCellsRejected(fullBlobs: true);

    [Test, NonParallelizable]
    public void should_handle_announced_v0_blob_pooled_response_without_blobs_and_reject_late_cells() =>
        AssertAnnouncedV0BlobPooledResponseIsHandledAndLateCellsRejected(fullBlobs: false);

    private void AssertAnnouncedV0BlobPooledResponseIsHandledAndLateCellsRejected(bool fullBlobs)
    {
        RecreateHandler(providerProbabilityPercent: 100);
        HandleIncomingStatusMessage();
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Cancun.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;

        MempoolTransaction responseTx = fullBlobs ? tx : BuildElidedBlobTransaction(tx);
        AnnounceBlobTransaction(tx.Hash!, responseTx.GetLength(), TxType.Blob);
        long pooledRequestId = GetLastGetPooledTransactionsRequestId(tx.Hash!);
        long requestId = GetLastGetCellsRequestId(tx.Hash!, BlobCellMask.Full);

        using PooledTransactionsMessage66 response = new(pooledRequestId, new PooledTransactionsMessage65(new[] { responseTx }.ToPooledList()));
        Transaction decoded = TxDecoder.TxObjectPool.Get();
        TxDecoder.TxObjectPool.Return(decoded);
        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Hash, Is.EqualTo(fullBlobs ? tx.Hash : null));
            Assert.That(decoded.Signature is not null, Is.EqualTo(fullBlobs));
        }
        _transactionPool.Received(fullBlobs ? 1 : 0).SubmitTx(
            Arg.Is<MempoolTransaction>(submitted => IsV0BlobTransaction(submitted, tx.Hash!)),
            TxHandlingOptions.None);

        using CellsMessage72 cells = new(
            requestId,
            [tx.Hash!],
            [[[]]],
            BlobCellMask.FromIndices([0]).ToBytes());
        Assert.That(() => HandleZeroMessage(cells, Eth72MessageCode.Cells), Throws.TypeOf<SubprotocolException>());

        _transactionPool.DidNotReceive().MergeBlobCells(Arg.Any<Hash256>(), Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>());
    }

    [Test, NonParallelizable]
    public void should_clear_v0_blob_state_after_submission_recycles_transaction()
    {
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None)
            .Returns(call =>
            {
                TxDecoder.TxObjectPool.Return(call.Arg<MempoolTransaction>().Transaction);
                return AcceptTxResult.AlreadyKnown;
            });
        RecreateHandler(providerProbabilityPercent: 100);
        HandleIncomingStatusMessage();
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Cancun.Instance)
            .SignedAndResolved()
            .MempoolTestObject;
        Hash256 hash = tx.Hash!;
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        AnnounceBlobTransaction(hash, tx.GetLength(), TxType.Blob);
        long pooledRequestId = GetLastGetPooledTransactionsRequestId(hash);
        long cellsRequestId = GetLastGetCellsRequestId(hash, BlobCellMask.Full);
        _sparseBlobPoolPeerRegistry.AddPeer(peer);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(peer, hash, BlobCellMask.Full);

        using PooledTransactionsMessage66 response = new(pooledRequestId, new PooledTransactionsMessage65(new[] { tx }.ToPooledList()));
        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

        Assert.That(_sparseBlobPoolPeerRegistry.GetFullProviderAnnouncementCount(hash), Is.Zero);
        using CellsMessage72 cells = new(cellsRequestId, [hash], [[[]]], BlobCellMask.FromIndices([0]).ToBytes());
        Assert.That(() => HandleZeroMessage(cells, Eth72MessageCode.Cells), Throws.TypeOf<SubprotocolException>());
        _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void should_announce_sparse_blob_tx_with_elided_network_encoding_size()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        int fullTxLength = tx.GetLength();
        int elidedWireSize = BuildElidedBlobTransaction(tx).GetLength();

        _handler.SendNewTransaction(new LightTransaction(tx));

        _session.Received(1).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage72>(m =>
            m.Hashes.Count == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.Sizes.Count == 1 &&
            m.Sizes[0] == elidedWireSize &&
            m.Sizes[0] < fullTxLength));
    }

    [Test]
    public void should_ignore_unsolicited_pooled_response_before_sampling_validation()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        MempoolTransaction elidedTx = BuildElidedBlobTransaction(tx);

        HandleIncomingStatusMessage();
        using PooledTransactionsMessage66 response = new(
            1111,
            new PooledTransactionsMessage65(new[] { elidedTx }.ToPooledList()));

        Assert.That(
            () => HandleZeroMessage(response, Eth66MessageCode.PooledTransactions),
            Throws.Nothing);

        _transactionPool.DidNotReceive().ValidateTxForBlobSampling(Arg.Any<MempoolTransaction>());
        _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
    }

    [Test]
    public async Task Budget_rejection_excludes_correlated_responses_from_flood_sampling(
        [Values] bool peerLimit, [Values] bool correlated, [Values] bool malformed)
    {
        RecordingBackgroundTaskScheduler scheduler = new() { Defer = true };
        RecreateHandler(backgroundTaskScheduler: scheduler);
        HandleIncomingStatusMessage();
        Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;
        _handler.HandleMessage(PooledTransactionRequestMessage.New(tx.Hash!));
        long requestId = GetLastGetPooledTransactionsRequestId(tx.Hash!);
        using CompositeDisposable reservations = [];
        try
        {
            if (peerLimit)
            {
                using TransactionsMessage emptyBroadcast = new(IOwnedReadOnlyList<MempoolTransaction>.Empty);
                for (int i = 0; i < InboundTransactionBudget.PeerLimit / InboundTransactionBudget.MinimumCharge; i++)
                    HandleZeroMessage(emptyBroadcast, emptyBroadcast.PacketType);
            }
            else
            {
                for (int i = 0; i < InboundTransactionBudget.GlobalLimit / InboundTransactionBudget.PeerLimit; i++)
                    new InboundTransactionBudget(scheduler).TryReserve(InboundTransactionBudget.PeerLimit)!.AddTo(reservations);
            }
            Assert.That(_handler.RequestedPooledTransactionHashes, Is.EqualTo(1));
            int scheduled = scheduler.ScheduledFulfillFuncs.Count;
            using PooledTransactionsMessage66 response = new(correlated ? requestId : requestId ^ 1,
                new PooledTransactionsMessage65(new ArrayPoolList<MempoolTransaction>(1) { tx }));
            using DisposableByteBuffer packet = SerializePooledResponse(response, malformed);

            Assert.That(() => _handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = Eth66MessageCode.PooledTransactions }), Throws.Nothing);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_handler.RequestedPooledTransactionHashes, Is.EqualTo(correlated ? 0 : 1));
                Assert.That(scheduler.ScheduledFulfillFuncs, Has.Count.EqualTo(scheduled));
                _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            }
        }
        finally
        {
            await scheduler.Drain(new CancellationToken(true));
        }
    }

    [Test]
    public void Rejected_or_malformed_response_releases_budget([Values] bool malformed)
    {
        RecordingBackgroundTaskScheduler scheduler = new() { Reject = true };
        RecreateHandler(backgroundTaskScheduler: scheduler);
        HandleIncomingStatusMessage();
        Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;
        _handler.HandleMessage(PooledTransactionRequestMessage.New(tx.Hash!));
        using PooledTransactionsMessage66 response = new(GetLastGetPooledTransactionsRequestId(tx.Hash!),
            new PooledTransactionsMessage65(IOwnedReadOnlyList<MempoolTransaction>.Empty));
        using DisposableByteBuffer packet = SerializePooledResponse(response, malformed);
        Action receive = () => _handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = Eth66MessageCode.PooledTransactions });
        if (malformed)
            Assert.That(receive, Throws.Exception);
        else
            Assert.That(receive, Throws.Nothing);

        using CompositeDisposable reservations = [];
        for (int i = 0; i < InboundTransactionBudget.GlobalLimit / InboundTransactionBudget.PeerLimit; i++)
        {
            InboundTransactionBudget.Reservation? reservation = new InboundTransactionBudget(scheduler).TryReserve(InboundTransactionBudget.PeerLimit);
            Assert.That(reservation, Is.Not.Null);
            reservation!.AddTo(reservations);
        }
    }

    private DisposableByteBuffer SerializePooledResponse(PooledTransactionsMessage66 response, bool malformed)
    {
        DisposableByteBuffer packet = _svc.ZeroSerialize(response).AsDisposable();
        if (malformed)
        {
            packet.EnsureWritable(1);
            packet.WriteByte(0);
        }
        packet.ReadByte();
        return packet;
    }

    [Test]
    public void should_accept_batched_retry_response_once([Values] bool announced)
    {
        HandleIncomingStatusMessage();
        Transaction first = Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject;
        Transaction second = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
        ValueHash256[] hashes = [first.Hash!.ValueHash256, second.Hash!.ValueHash256];
        if (announced)
        {
            using NewPooledTransactionHashesMessage72 announcement = new(
                [(byte)first.Type, (byte)second.Type], [first.GetLength(), second.GetLength()], hashes, BlobCellMask.Empty.ToBytes());
            HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        }
        _handler.HandleMessages(hashes);
        long requestId = GetLastGetPooledTransactionsRequestId(first.Hash!);
        Assert.That(GetLastGetPooledTransactionsRequestId(second.Hash!), Is.EqualTo(requestId));
        using PooledTransactionsMessage66 response = new(requestId, new PooledTransactionsMessage65(new MempoolTransaction[] { first, second }.ToPooledList()));

        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);
        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

        using (Assert.EnterMultipleScope())
        {
            _transactionPool.Received(1).SubmitTx(Arg.Is<MempoolTransaction>(tx => tx.Hash == first.Hash), Arg.Any<TxHandlingOptions>());
            _transactionPool.Received(1).SubmitTx(Arg.Is<MempoolTransaction>(tx => tx.Hash == second.Hash), Arg.Any<TxHandlingOptions>());
            _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        }
    }

    [Test]
    public void should_ignore_duplicate_pooled_response_before_sampling_validation()
    {
        HandleIncomingStatusMessage();
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        MempoolTransaction elidedTx = BuildElidedBlobTransaction(tx);

        AnnounceBlobTransaction(tx.Hash!, elidedTx.GetLength(), TxType.Blob);
        long requestId = GetLastGetPooledTransactionsRequestId(tx.Hash!);
        Assert.That(_handler.RequestedPooledTransactionHashes, Is.EqualTo(1));
        using PooledTransactionsMessage66 emptyResponse = new(requestId, new PooledTransactionsMessage65(Array.Empty<MempoolTransaction>().ToPooledList()));
        HandleZeroMessage(emptyResponse, Eth66MessageCode.PooledTransactions);
        using PooledTransactionsMessage66 duplicateResponse = new(requestId, new PooledTransactionsMessage65(new[] { elidedTx }.ToPooledList()));

        Assert.That(
            () => HandleZeroMessage(duplicateResponse, Eth66MessageCode.PooledTransactions),
            Throws.Nothing);

        _transactionPool.DidNotReceive().ValidateTxForBlobSampling(Arg.Any<MempoolTransaction>());
    }

    /// <summary>A pooled response is matched by the pool's hash, which a fork may set apart from the encoding's.</summary>
    [Test]
    public void pooled_response_is_matched_by_the_pool_hash()
    {
        HandleIncomingStatusMessage();
        Transaction tx = Build.A.Transaction.WithType(TxType.EIP1559).SignedAndResolved().TestObject;
        Hash256 poolHash = TestItem.KeccakH;
        _transactionPool.When(static pool => pool.AssignTransactionHash(Arg.Any<Transaction>())).Do(call => call.Arg<Transaction>().Hash = poolHash);
        AnnounceBlobTransaction(poolHash, tx.GetLength(), TxType.EIP1559);
        using PooledTransactionsMessage66 response = new(GetLastGetPooledTransactionsRequestId(poolHash), new PooledTransactionsMessage65(new MempoolTransaction[] { tx }.ToPooledList()));

        Assert.That(() => HandleZeroMessage(response, Eth66MessageCode.PooledTransactions), Throws.Nothing);
    }

    [Test, NonParallelizable]
    public void mismatched_pooled_response_should_return_unsubmitted_transactions()
    {
        PooledTransactionsOverrideSerializationService serializer = new(_svc);
        RecreateHandler(serializer: serializer);
        HandleIncomingStatusMessage();
        MempoolTransaction announced = BuildBlobTransaction(fullProvider: false);
        Transaction first = Build.A.Transaction.SignedAndResolved().TestObject;
        Transaction unprocessed = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
        first.SetPreHashNoLock([1]);
        RecycledTransactionWitness unprocessedWitness = new(unprocessed, 2);

        AnnounceBlobTransaction(announced.Hash!, announced.Transaction.GetLength(), TxType.Blob);
        long requestId = GetLastGetPooledTransactionsRequestId(announced.Hash!);
        serializer.PooledTransactions = new PooledTransactionsMessage66(
            requestId,
            new PooledTransactionsMessage65(new MempoolTransaction[] { first, unprocessed }.ToPooledList()));
        using PooledTransactionsMessage66 wireResponse = new(
            requestId,
            new PooledTransactionsMessage65(Array.Empty<MempoolTransaction>().ToPooledList()));

        Assert.That(
            () => HandleZeroMessage(wireResponse, Eth66MessageCode.PooledTransactions),
            Throws.TypeOf<SubprotocolException>());

        // The request matcher hashes `first`, which releases its pre-hash, so only the unhashed tail witnesses the return.
        Assert.That(unprocessedWitness.WasRecycled, Is.True);
    }

    [Test, NonParallelizable]
    public void cancelled_pooled_processing_should_return_only_unsubmitted_transactions([Values] bool rescheduleSucceeds)
    {
        Transaction[] txs =
        [
            Build.A.Transaction.SignedAndResolved().TestObject,
            Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject,
        ];
        txs[0].SetPreHashNoLock([1]);
        RecycledTransactionWitness tailWitness = new(txs[1], 2);

        ArrayPoolList<MempoolTransaction> transactions = new(txs.Length, txs.Select(static tx => (MempoolTransaction)tx));
        using CancellationTokenSource cancellation = new();
        bool triedToReschedule = false;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(call =>
        {
            _ = call.Arg<MempoolTransaction>().Hash;
            cancellation.Cancel();
            return AcceptTxResult.Accepted;
        });
        CallbackBackgroundTaskScheduler scheduler = new(() =>
        {
            triedToReschedule = true;
            return rescheduleSucceeds;
        });
        TestEth72ProtocolHandler handler = RecreateTestHandler(scheduler);

        handler.HandleSlowPublic(transactions, cancellation.Token);

        // Captured before the rescheduled run below, which consumes the pre-hash by hashing the tail.
        bool tailWasRecycled = tailWitness.WasRecycled;

        if (rescheduleSucceeds)
        {
            // The rescheduled task still owns the tail here, so reading it is safe.
            Assert.That(transactions[1].Signature, Is.Not.Null);
            handler.HandleSlowPublic(transactions, CancellationToken.None, startIndex: 1);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(triedToReschedule, Is.True);
            Assert.That(txs[0].Hash, Is.Not.Null);
            Assert.That(txs[0].Signature, Is.Not.Null);
            Assert.That(tailWasRecycled, Is.EqualTo(!rescheduleSucceeds));
            Assert.That(() => _ = transactions[0], Throws.TypeOf<ObjectDisposedException>());
        }
        _transactionPool.Received(rescheduleSucceeds ? 2 : 1)
            .SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test, NonParallelizable]
    public void throwing_submission_should_preserve_retained_transaction_and_return_remaining_transactions()
    {
        Transaction submitted = Build.A.Transaction.SignedAndResolved().TestObject;
        Transaction unsubmitted = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
        Hash256 submittedHash = submitted.Hash!;
        RecycledTransactionWitness unsubmittedWitness = new(unsubmitted, 2);
        ArrayPoolList<MempoolTransaction> transactions = new(2, [submitted, unsubmitted]);
        Transaction? retained = null;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(call =>
        {
            retained = call.Arg<MempoolTransaction>().Transaction;
            throw new InvalidOperationException("Subscriber failed after retaining the transaction.");
        });
        TestEth72ProtocolHandler handler = RecreateTestHandler(new CallbackBackgroundTaskScheduler(() => false));

        Assert.That(() => handler.HandleSlowPublic(transactions, CancellationToken.None),
            Throws.TypeOf<InvalidOperationException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retained, Is.SameAs(submitted));
            Assert.That(submitted.Hash, Is.EqualTo(submittedHash));
            Assert.That(submitted.Signature, Is.Not.Null);
            Assert.That(unsubmittedWitness.WasRecycled, Is.True);
            Assert.That(() => _ = transactions[0], Throws.TypeOf<ObjectDisposedException>());
        }
    }

    [Test, NonParallelizable]
    public void cancelled_pooled_processing_before_first_transaction_should_return_all_transactions()
    {
        Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;
        RecycledTransactionWitness witness = new(tx, 1);
        ArrayPoolList<MempoolTransaction> transactions = new(1, [tx]);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        TestEth72ProtocolHandler handler = RecreateTestHandler(new CallbackBackgroundTaskScheduler(() =>
            throw new AssertionException("A fully cancelled batch must not be rescheduled.")));

        handler.HandleSlowPublic(transactions, cancellation.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(witness.WasRecycled, Is.True);
            Assert.That(() => _ = transactions[0], Throws.TypeOf<ObjectDisposedException>());
        }
    }

    [Test]
    public void should_disconnect_peer_when_sparse_transaction_fails_sampling_validation()
    {
        HandleIncomingStatusMessage();
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        MempoolTransaction elidedTx = BuildElidedBlobTransaction(tx);
        _transactionPool.ValidateTxForBlobSampling(Arg.Any<MempoolTransaction>()).Returns(AcceptTxResult.Invalid);

        AnnounceBlobTransaction(tx.Hash!, elidedTx.GetLength(), TxType.Blob);
        long requestId = GetLastGetPooledTransactionsRequestId(tx.Hash!);
        using PooledTransactionsMessage66 response = new(
            requestId,
            new PooledTransactionsMessage65(new[] { elidedTx }.ToPooledList()));

        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

        _session.Received(1).InitiateDisconnect(DisconnectReason.InvalidTxReceived, "invalid tx");
        _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
    }

    // One method per case: these read an object back from the process-wide TxDecoder.TxObjectPool, and a
    // [NonParallelizable] on a parameterized method does not keep other fixtures' decoders away (nunit/nunit#3371).
    [Test, NonParallelizable]
    public void should_disconnect_if_pooled_blob_tx_size_differs_from_eth72_announcement() =>
        AssertDisconnectsIfPooledBlobTxShapeDiffersFromAnnouncement(wrongSize: true);

    [Test, NonParallelizable]
    public void should_disconnect_if_pooled_blob_tx_type_differs_from_eth72_announcement() =>
        AssertDisconnectsIfPooledBlobTxShapeDiffersFromAnnouncement(wrongSize: false);

    private void AssertDisconnectsIfPooledBlobTxShapeDiffersFromAnnouncement(bool wrongSize)
    {
        HandleIncomingStatusMessage();
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        MempoolTransaction elidedTx = BuildElidedBlobTransaction(tx);
        int announcedSize = elidedTx.GetLength();
        TxType announcedType = TxType.Blob;
        if (wrongSize)
        {
            announcedSize += 9;
        }
        else
        {
            announcedType = TxType.EIP1559;
        }

        AnnounceBlobTransaction(tx.Hash!, announcedSize, announcedType);
        long requestId = GetLastGetPooledTransactionsRequestId(tx.Hash!);

        using PooledTransactionsMessage66 response = new(requestId, new PooledTransactionsMessage65(new[] { elidedTx }.ToPooledList()));
        Transaction reusable = TxDecoder.TxObjectPool.Get();
        TxDecoder.TxObjectPool.Return(reusable);
        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reusable.Signature, Is.Null);
            Assert.That(reusable.BlobVersionedHashes, Is.Null);
        }

        _session.Received().InitiateDisconnect(DisconnectReason.BackgroundTaskFailure, "invalid pooled tx type or size");
    }

    [TestCase(BlobAnnouncementSize.ElidedWire)]
    [TestCase(BlobAnnouncementSize.GethEstimate)]
    [TestCase(BlobAnnouncementSize.Consensus)]
    public void should_accept_compatible_pooled_blob_tx_size_announcements(BlobAnnouncementSize announcementSize)
    {
        HandleIncomingStatusMessage();
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        MempoolTransaction elidedTx = BuildElidedBlobTransaction(tx);

        int announcedSize = announcementSize switch
        {
            BlobAnnouncementSize.ElidedWire => elidedTx.GetLength(),
            BlobAnnouncementSize.GethEstimate => GetGethBlobTransactionSizeEstimate(elidedTx),
            BlobAnnouncementSize.Consensus => elidedTx.Transaction.GetLength(),
            _ => throw new ArgumentOutOfRangeException(nameof(announcementSize), announcementSize, null)
        };
        AnnounceBlobTransaction(tx.Hash!, announcedSize, TxType.Blob);
        long requestId = GetLastGetPooledTransactionsRequestId(tx.Hash!);

        using PooledTransactionsMessage66 response = new(requestId, new PooledTransactionsMessage65(new[] { elidedTx }.ToPooledList()));
        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

        _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    public void should_disconnect_if_eth72_pooled_blob_tx_has_empty_sparse_sidecar()
    {
        HandleIncomingStatusMessage();
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        MempoolTransaction txWithEmptySidecar = BuildBlobTransactionWithEmptySparseSidecar(tx);

        AnnounceBlobTransaction(tx.Hash!, txWithEmptySidecar.GetLength(), TxType.Blob);
        long requestId = GetLastGetPooledTransactionsRequestId(tx.Hash!);

        using PooledTransactionsMessage66 response = new(requestId, new PooledTransactionsMessage65(new[] { txWithEmptySidecar }.ToPooledList()));
        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

        _session.Received().InitiateDisconnect(DisconnectReason.BackgroundTaskFailure, "invalid pooled tx type or size");
    }

    [Test]
    public void should_disconnect_if_eth72_pooled_blob_tx_commitments_do_not_match_hashes()
    {
        HandleIncomingStatusMessage();
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        MempoolTransaction txWithMismatchedCommitment = BuildBlobTransactionWithMismatchedCommitment(tx);

        AnnounceBlobTransaction(tx.Hash!, txWithMismatchedCommitment.GetLength(), TxType.Blob);
        long requestId = GetLastGetPooledTransactionsRequestId(tx.Hash!);

        using PooledTransactionsMessage66 response = new(requestId, new PooledTransactionsMessage65(new[] { txWithMismatchedCommitment }.ToPooledList()));
        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

        _session.Received().InitiateDisconnect(DisconnectReason.BackgroundTaskFailure, "invalid pooled tx type or size");
    }

    [Test]
    public void should_validate_sparse_v1_wrapper_lengths_without_full_blob_array()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, cellMask, out byte[][] cells), Is.True);

        ShardBlobNetworkWrapper sparseWrapper = wrapper with
        {
            Blobs = [],
            CellMask = cellMask,
            Cells = cells,
        };

        IBlobProofsVerifier proofsVerifier = IBlobProofsManager.For(ProofVersion.V1);
#pragma warning disable NUnit2045 // Length validation is a prerequisite for safe proof validation.
        Assert.That(proofsVerifier.ValidateLengths(sparseWrapper), Is.True);
#pragma warning restore NUnit2045
        Assert.That(proofsVerifier.ValidateProofs(sparseWrapper), Is.True);
    }

    [Test]
    public void should_disconnect_peer_that_requests_cells_without_announcing_transactions()
    {
        HandleIncomingStatusMessage();
        typeof(Eth72ProtocolHandler)
            .GetField("_requestRatioWarmupEndsAt", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_handler, DateTimeOffset.MinValue);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([1]);

        for (int i = 0; i < Eth72ProtocolHandler.CellRequestBurstAllowance - 1; i++)
        {
            using GetCellsMessage72 request = new(1000 + i, [HashFromInt(i)], requestedMask.ToBytes());
            HandleZeroMessage(request, Eth72MessageCode.GetCells);
        }

        _session.DidNotReceive().InitiateDisconnect(DisconnectReason.UselessPeer, Arg.Any<string>());

        using GetCellsMessage72 abusiveRequest = new(2000, [HashFromInt(Eth72ProtocolHandler.CellRequestBurstAllowance - 1)], requestedMask.ToBytes());
        HandleZeroMessage(abusiveRequest, Eth72MessageCode.GetCells);

        _session.Received(1).InitiateDisconnect(
            DisconnectReason.UselessPeer,
            Arg.Is<string>(details => details.Contains("request-to-announce ratio exceeded", StringComparison.Ordinal)));
    }

    [Test]
    public void should_refill_cell_request_burst_allowance_over_time([Values] bool batched)
    {
        ManualTimestamper clock = StartCellRequestRatioCheck();
        int hashIndex = 0;

        SendCellRequests(ref hashIndex, Eth72ProtocolHandler.CellRequestBurstAllowance - 1, batched);
        // Much longer than one burst takes to drain; the extra idle time must give no credit, also not to the next batch.
        clock.Add(TimeSpan.FromSeconds(10.0 * Eth72ProtocolHandler.CellRequestBurstAllowance / Eth72ProtocolHandler.CellRequestBurstRefillPerSecond));

        SendCellRequests(ref hashIndex, Eth72ProtocolHandler.CellRequestBurstAllowance - 1, batched);
        _session.DidNotReceive().InitiateDisconnect(DisconnectReason.UselessPeer, Arg.Any<string>());

        SendCellRequests(ref hashIndex, 1, batched);
        AssertCellRequestRatioDisconnect();
    }

    [Test]
    public void should_keep_fractional_cell_request_burst_refill()
    {
        ManualTimestamper clock = StartCellRequestRatioCheck();
        int hashIndex = 0;
        SendCellRequests(ref hashIndex, Eth72ProtocolHandler.CellRequestBurstAllowance - 1, batched: true);

        // Each step refills 1.5 requests: 10 steps drain 15, so 5 requests more than the steps send fit again.
        const int steps = 10;
        for (int i = 0; i < steps; i++)
        {
            clock.Add(TimeSpan.FromSeconds(1.5 / Eth72ProtocolHandler.CellRequestBurstRefillPerSecond));
            SendCellRequests(ref hashIndex, 1, batched: true);
        }

        SendCellRequests(ref hashIndex, 5, batched: true);
        _session.DidNotReceive().InitiateDisconnect(DisconnectReason.UselessPeer, Arg.Any<string>());

        SendCellRequests(ref hashIndex, 1, batched: true);
        AssertCellRequestRatioDisconnect();
    }

    /// <summary>Ends the request-ratio warmup and drives the handler from a manual clock.</summary>
    private ManualTimestamper StartCellRequestRatioCheck()
    {
        HandleIncomingStatusMessage();
        ManualTimestamper clock = UseManualClock();
        typeof(Eth72ProtocolHandler)
            .GetField("_requestRatioWarmupEndsAt", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_handler, clock.UtcNowOffset);
        typeof(Eth72ProtocolHandler)
            .GetField("_cellRequestBurstRefilledAt", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_handler, clock.UtcNowOffset);
        return clock;
    }

    private ManualTimestamper UseManualClock()
    {
        ManualTimestamper clock = new();
        typeof(SyncPeerProtocolHandlerBase)
            .GetField("_timestamper", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_handler, clock);
        return clock;
    }

    private void SendCellRequests(ref int hashIndex, int count, bool batched)
    {
        byte[] requestedMask = BlobCellMask.FromIndices([1]).ToBytes();
        if (batched)
        {
            ValueHash256[] hashes = new ValueHash256[count];
            for (int i = 0; i < count; i++, hashIndex++)
            {
                hashes[i] = HashFromInt(hashIndex);
            }

            using GetCellsMessage72 request = new(1000 + hashIndex, hashes, requestedMask);
            HandleZeroMessage(request, Eth72MessageCode.GetCells);
            return;
        }

        for (int i = 0; i < count; i++, hashIndex++)
        {
            using GetCellsMessage72 request = new(1000 + hashIndex, [HashFromInt(hashIndex)], requestedMask);
            HandleZeroMessage(request, Eth72MessageCode.GetCells);
        }
    }

    private void AssertCellRequestRatioDisconnect() =>
        _session.Received(1).InitiateDisconnect(
            DisconnectReason.UselessPeer,
            Arg.Is<string>(details => details.Contains("request-to-announce ratio exceeded", StringComparison.Ordinal)));

    [Test]
    public void should_account_for_discarded_get_cells_hashes_when_enforcing_request_ratio()
    {
        HandleIncomingStatusMessage();
        typeof(Eth72ProtocolHandler)
            .GetField("_requestRatioWarmupEndsAt", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_handler, DateTimeOffset.MinValue);
        typeof(Eth72ProtocolHandler)
            .GetField("_blobAnnouncementsReceived", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_handler, 1L);
        ValueHash256[] hashes = new ValueHash256[Eth72ProtocolHandler.CellRequestBurstAllowance + 5];
        for (int i = 0; i < hashes.Length; i++)
        {
            hashes[i] = HashFromInt(i);
        }

        using GetCellsMessage72 request = new(1000, hashes, BlobCellMask.FromIndices([1]).ToBytes());
        HandleZeroMessage(request, Eth72MessageCode.GetCells);

        _session.Received(1).InitiateDisconnect(
            DisconnectReason.UselessPeer,
            Arg.Is<string>(details => details.Contains("request-to-announce ratio exceeded", StringComparison.Ordinal)));
    }

    [Test]
    public void duplicate_blob_announcements_should_not_inflate_cell_request_allowance()
    {
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            BlobCellMask.Full.ToBytes());
        HandleIncomingStatusMessage();
        for (int i = 0; i < 10; i++)
        {
            HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        }

        typeof(Eth72ProtocolHandler)
            .GetField("_requestRatioWarmupEndsAt", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_handler, DateTimeOffset.MinValue);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([1]);
        for (int i = 0; i < Eth72ProtocolHandler.CellRequestBurstAllowance + 5; i++)
        {
            using GetCellsMessage72 request = new(2000 + i, [HashFromInt(i)], requestedMask.ToBytes());
            HandleZeroMessage(request, Eth72MessageCode.GetCells);
        }

        _session.Received(1).InitiateDisconnect(DisconnectReason.UselessPeer, Arg.Any<string>());
    }

    [Test]
    public void locally_complete_blob_announcements_should_count_toward_cell_request_allowance()
    {
        BlobCellMask fullMask = BlobCellMask.Full;
        _transactionPool.TryGetPendingBlobCellMask(Arg.Any<ValueHash256>(), out Arg.Any<BlobCellMask>())
            .Returns(call =>
            {
                call[1] = fullMask;
                return true;
            });
        HandleIncomingStatusMessage();
        for (int i = 0; i < 2; i++)
        {
            using NewPooledTransactionHashesMessage72 announcement = new(
                [(byte)TxType.Blob],
                [1024],
                [HashFromInt(i)],
                fullMask.ToBytes());
            HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        }

        typeof(Eth72ProtocolHandler)
            .GetField("_requestRatioWarmupEndsAt", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_handler, DateTimeOffset.MinValue);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([1]);
        for (int i = 0; i < Eth72ProtocolHandler.CellRequestBurstAllowance + 5; i++)
        {
            using GetCellsMessage72 request = new(3000 + i, [HashFromInt(i)], requestedMask.ToBytes());
            HandleZeroMessage(request, Eth72MessageCode.GetCells);
        }

        _session.DidNotReceive().InitiateDisconnect(DisconnectReason.UselessPeer, Arg.Any<string>());
    }

    [Test]
    public void should_skip_cells_response_when_requested_mask_not_fully_available()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;

        BlobCellMask requestedMask = BlobCellMask.FromIndices([1, 3]);
        BlobCellMask availableMask = BlobCellMask.FromIndices([3]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, availableMask, out byte[][] availableCells), Is.True);

        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = tx;
                return true;
            });
        _transactionPool.TryGetPendingBlobCellMask(tx.Hash!, out Arg.Any<BlobCellMask>())
            .Returns(x =>
            {
                x[1] = availableMask;
                return true;
            });
        _transactionPool.TryGetBlobCells(tx.Hash!, requestedMask, out Arg.Any<BlobCellMask>(), out Arg.Any<byte[][]>())
            .Returns(x =>
            {
                x[2] = availableMask;
                x[3] = availableCells;
                return true;
            });

        using GetCellsMessage72 request = new(1234, [tx.Hash!], requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(request, Eth72MessageCode.GetCells);

        _session.Received(1).DeliverMessage(Arg.Is<CellsMessage72>(m =>
            m.RequestId == request.RequestId &&
            m.PacketType == Eth72MessageCode.Cells &&
            m.Hashes.Length == 0 &&
            m.CellMask.SequenceEqual(requestedMask.ToBytes()) &&
            m.Cells.Length == 0));
    }

    [Test]
    public void should_include_multiple_hashes_in_cells_response_when_requested_mask_available()
    {
        MempoolTransaction firstTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        MempoolTransaction secondTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(1UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask requestedMask = BlobCellMask.FromIndices([1, 3]);
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(firstTx.NetworkWrapper!, requestedMask, out byte[][] firstCells), Is.True);
#pragma warning restore NUnit2045
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(secondTx.NetworkWrapper!, requestedMask, out byte[][] secondCells), Is.True);
        SetupGetCellsResponse(firstTx.Transaction, requestedMask, requestedMask, firstCells);
        SetupGetCellsResponse(secondTx.Transaction, requestedMask, requestedMask, secondCells);

        using GetCellsMessage72 request = new(1234, [firstTx.Hash!, secondTx.Hash!], requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(request, Eth72MessageCode.GetCells);

        _session.Received(1).DeliverMessage(Arg.Is<CellsMessage72>(m =>
            m.RequestId == request.RequestId &&
            m.Hashes.SequenceEqual(new ValueHash256[] { firstTx.Hash!, secondTx.Hash! }) &&
            m.CellMask.SequenceEqual(requestedMask.ToBytes()) &&
            m.Cells.Length == 2 &&
            m.Cells[0].Zip(firstCells, static (left, right) => left.SequenceEqual(right)).All(static equal => equal) &&
            m.Cells[1].Zip(secondCells, static (left, right) => left.SequenceEqual(right)).All(static equal => equal)));
    }

    [Test]
    public void should_cap_cells_response_when_request_exceeds_response_hash_limit()
    {
        BlobCellMask requestedMask = BlobCellMask.FromIndices([1]);
        ValueHash256[] hashes = new ValueHash256[Eth72ProtocolHandler.MaxCellsResponseHashes * 2];
        for (int i = 0; i < hashes.Length; i++)
        {
            Hash256 hash = HashFromInt(i);
            hashes[i] = hash;
            Transaction tx = new()
            {
                Type = TxType.Blob,
                Hash = hash,
                BlobVersionedHashes = [new byte[Hash256.Size]],
            };
            SetupGetCellsResponse(tx, requestedMask, requestedMask, [[(byte)i]]);
        }

        using GetCellsMessage72 request = new(1234, hashes, requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(request, Eth72MessageCode.GetCells);

        _session.Received(1).DeliverMessage(Arg.Is<CellsMessage72>(m =>
            m.RequestId == 1234 &&
            m.Hashes.Length == Eth72ProtocolHandler.MaxCellsResponseHashes));
    }

    [Test]
    public void should_cap_cells_response_at_soft_byte_limit()
    {
        HandleIncomingStatusMessage();
        BlobCellMask requestedMask = BlobCellMask.Full;
        Hash256 firstHash = HashFromInt(1);
        Hash256 secondHash = HashFromInt(2);
        byte[][] blobHashes = new byte[Eip7594Constants.MaxBlobsPerTx][];
        Array.Fill(blobHashes, new byte[Hash256.Size]);
        byte[][] cells = Enumerable.Range(0, BlobCellMask.CellCount * Eip7594Constants.MaxBlobsPerTx)
            .Select(static _ => new byte[CkzgLib.Ckzg.BytesPerCell])
            .ToArray();
        Transaction firstTx = new() { Type = TxType.Blob, Hash = firstHash, BlobVersionedHashes = blobHashes };
        Transaction secondTx = new() { Type = TxType.Blob, Hash = secondHash, BlobVersionedHashes = blobHashes };
        SetupGetCellsResponse(firstTx, requestedMask, requestedMask, cells);
        SetupGetCellsResponse(secondTx, requestedMask, requestedMask, cells);
        using GetCellsMessage72 request = new(1234, [firstHash, secondHash], requestedMask.ToBytes());

        HandleZeroMessage(request, Eth72MessageCode.GetCells);

        _session.Received(1).DeliverMessage(Arg.Is<CellsMessage72>(m =>
            m.RequestId == request.RequestId &&
            m.Hashes.SequenceEqual(new ValueHash256[] { firstHash }) &&
            m.Cells.Length == 1));
        _transactionPool.Received(1).TryGetBlobCells(
            firstHash,
            requestedMask,
            out Arg.Any<BlobCellMask>(),
            out Arg.Any<byte[][]>());
        _transactionPool.DidNotReceive().TryGetBlobCells(
            secondHash,
            requestedMask,
            out Arg.Any<BlobCellMask>(),
            out Arg.Any<byte[][]>());
        _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    public void should_bound_hash_lookups_for_cells_request()
    {
        BlobCellMask requestedMask = BlobCellMask.FromIndices([1]);
        ValueHash256[] hashes = Enumerable.Range(0, Eth72ProtocolHandler.MaxCellsRequestHashes + 1)
            .Select(i => HashFromInt(i).ValueHash256)
            .ToArray();
        using GetCellsMessage72 request = new(1234, hashes, requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(request, Eth72MessageCode.GetCells);

        _transactionPool.Received(Eth72ProtocolHandler.MaxCellsRequestHashes)
            .TryGetPendingBlobCellMetadata(
                Arg.Any<Hash256>(),
                out Arg.Any<BlobCellMask>(),
                out Arg.Any<int>(),
                out Arg.Any<int>());
        _transactionPool.DidNotReceive()
            .TryGetPendingBlobTransaction(Arg.Any<Hash256>(), out Arg.Any<MempoolTransaction>());
        _session.Received(1).DeliverMessage(Arg.Is<CellsMessage72>(m =>
            m.RequestId == request.RequestId &&
            m.Hashes.Length == 0));
    }

    [Test]
    public void should_skip_hashes_without_complete_requested_cells()
    {
        MempoolTransaction firstTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        MempoolTransaction secondTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(1UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask requestedMask = BlobCellMask.FromIndices([1, 3]);
        BlobCellMask firstAvailableMask = BlobCellMask.FromIndices([3]);
        BlobCellMask secondAvailableMask = requestedMask;
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(firstTx.NetworkWrapper!, firstAvailableMask, out byte[][] firstCells), Is.True);
#pragma warning restore NUnit2045
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(secondTx.NetworkWrapper!, secondAvailableMask, out byte[][] secondCells), Is.True);
        SetupGetCellsResponse(firstTx.Transaction, requestedMask, firstAvailableMask, firstCells);
        SetupGetCellsResponse(secondTx.Transaction, requestedMask, secondAvailableMask, secondCells);

        using GetCellsMessage72 request = new(1234, [firstTx.Hash!, secondTx.Hash!], requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(request, Eth72MessageCode.GetCells);

        _session.Received(1).DeliverMessage(Arg.Is<CellsMessage72>(m =>
            m.RequestId == request.RequestId &&
            m.Hashes.SequenceEqual(new ValueHash256[] { secondTx.Hash! }) &&
            m.CellMask.SequenceEqual(requestedMask.ToBytes()) &&
            m.Cells.Length == 1 &&
            m.Cells[0].Zip(secondCells, static (left, right) => left.SequenceEqual(right)).All(static equal => equal)));
    }

    [Test]
    public void should_deduplicate_hashes_before_serving_get_cells()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask requestedMask = BlobCellMask.FromIndices([3]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, requestedMask, out byte[][] cells), Is.True);
        SetupGetCellsResponse(tx.Transaction, requestedMask, requestedMask, cells);

        using GetCellsMessage72 request = new(1234, [tx.Hash!, tx.Hash!], requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(request, Eth72MessageCode.GetCells);

        _session.Received(1).DeliverMessage(Arg.Is<CellsMessage72>(m =>
            m.RequestId == request.RequestId &&
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.Cells.Length == 1));
    }

    [Test]
    public void unavailable_cell_requests_should_not_exhaust_serving_quota()
    {
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([3]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, requestedMask, out byte[][] cells), Is.True);
        bool available = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(call =>
            {
                call[1] = tx;
                return true;
            });
        _transactionPool.TryGetPendingBlobCellMask(tx.Hash!, out Arg.Any<BlobCellMask>())
            .Returns(call =>
            {
                call[1] = available ? BlobCellMask.Full : BlobCellMask.Empty;
                return available;
            });
        _transactionPool.TryGetBlobCells(tx.Hash!, requestedMask, out Arg.Any<BlobCellMask>(), out Arg.Any<byte[][]>())
            .Returns(call =>
            {
                call[2] = requestedMask;
                call[3] = cells;
                return true;
            });

        HandleIncomingStatusMessage();
        for (int i = 0; i < 40; i++)
        {
            using GetCellsMessage72 unavailableRequest = new(1000 + i, [tx.Hash!], requestedMask.ToBytes());
            HandleZeroMessage(unavailableRequest, Eth72MessageCode.GetCells);
        }

        available = true;
        using GetCellsMessage72 availableRequest = new(2000, [tx.Hash!], requestedMask.ToBytes());
        HandleZeroMessage(availableRequest, Eth72MessageCode.GetCells);

        _session.Received(1).DeliverMessage(Arg.Is<CellsMessage72>(message =>
            message.RequestId == availableRequest.RequestId
            && message.Hashes.SequenceEqual(new ValueHash256[] { tx.Hash! })
            && message.Cells.Length == 1));
        _transactionPool.DidNotReceive().TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>());
    }

    [Test]
    public void should_merge_only_columns_present_for_all_blobs_from_cells_response()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);
        BlobCellMask availableMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, availableMask, out byte[][] availableCells), Is.True);
        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        bool pendingTransactionAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = pendingTransactionAvailable ? tx : null!;
                return pendingTransactionAvailable;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, availableMask, Arg.Any<byte[][]>()).Returns(BlobCellMergeResult.Accepted);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, requestedMask), [tx.Hash!], [availableCells], availableMask.ToBytes());
        pendingTransactionAvailable = true;
        HandleZeroMessage(response, Eth72MessageCode.Cells);

        _transactionPool.Received(1).MergeBlobCells(tx.Hash!, availableMask, Arg.Is<byte[][]>(m =>
            m.Length == availableCells.Length &&
            m.Zip(availableCells, static (left, right) => left.SequenceEqual(right)).All(static equal => equal)));
    }

    [Test]
    public void should_clear_sparse_registry_when_aggregate_local_mask_is_full()
    {
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        Hash256 hash = HashFromInt(1);
        BlobCellMask responseMask = BlobCellMask.FromIndices([63]);
        _sparseBlobPoolPeerRegistry.AddPeer(peer);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(peer, hash, BlobCellMask.Full);
        _transactionPool.TryGetPendingBlobCellMask(hash, out Arg.Any<BlobCellMask>())
            .Returns(call =>
            {
                call[1] = BlobCellMask.Full;
                return true;
            });

        typeof(Eth72ProtocolHandler)
            .GetMethod("OnPendingCellsApplied", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(_handler, [hash, hash.ValueHash256, responseMask, BlobCellMask.Empty]);

        Assert.That(_sparseBlobPoolPeerRegistry.GetFullProviderAnnouncementCount(hash), Is.Zero);
    }

    [Test]
    public void should_back_off_partial_cell_responder()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);
        BlobCellMask responseMask = BlobCellMask.FromIndices([4]);
        BlobCellMask missingMask = BlobCellMask.FromIndices([9]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, responseMask, out byte[][] responseCells), Is.True);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        bool pendingTransactionAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = pendingTransactionAvailable ? tx : null!;
                return pendingTransactionAvailable;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, responseMask, Arg.Any<byte[][]>()).Returns(BlobCellMergeResult.Accepted);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);

        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, requestedMask), [tx.Hash!], [responseCells], responseMask.ToBytes());
        HandleZeroMessage(response, Eth72MessageCode.Cells);

        _session.DidNotReceive().DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(missingMask.ToBytes())));

        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _session.DidNotReceive().DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(missingMask.ToBytes())));

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));

        _session.Received(1).DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(missingMask.ToBytes())));
    }

    [Test]
    public void should_preserve_pending_cell_intent_until_delayed_transaction_arrives()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(BlobCellMask.FromIndices([0]));
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        MempoolTransaction elidedTx = BuildElidedBlobTransaction(tx);
        BlobCellMask announcementMask = BlobCellMask.FromIndices([0, 1]);
        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        _transactionPool.ValidateTxForBlobSampling(elidedTx).Returns(AcceptTxResult.Accepted);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [elidedTx.GetLength()],
            [tx.Hash!],
            announcementMask.ToBytes());
        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        long pooledRequestId = GetLastGetPooledTransactionsRequestId(tx.Hash!);
        Assert.That(_deliveredMessages.OfType<GetCellsMessage72>(), Is.Empty);

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(11));
        TestSparseBlobPeer firstProvider = new(TestItem.PublicKeyC);
        TestSparseBlobPeer secondProvider = new(TestItem.PublicKeyD);
        _sparseBlobPoolPeerRegistry.AddPeer(firstProvider);
        _sparseBlobPoolPeerRegistry.AddPeer(secondProvider);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(firstProvider, tx.Hash!, BlobCellMask.Full);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(secondProvider, tx.Hash!, BlobCellMask.Full);

        using PooledTransactionsMessage66 response = new(
            pooledRequestId,
            new PooledTransactionsMessage65(new[] { elidedTx }.ToPooledList()));
        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

        int requestCount = _deliveredMessages.OfType<GetCellsMessage72>().Count()
            + firstProvider.CellRequests.Count
            + secondProvider.CellRequests.Count;
        Assert.That(requestCount, Is.EqualTo(1));
    }

    [Test]
    public void should_back_off_before_re_requesting_from_sole_announcer_after_empty_cells_response()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, requestedMask), [], [], BlobCellMask.Empty.ToBytes());

        HandleZeroMessage(response, Eth72MessageCode.Cells);

        GetCellsMessage72[] requests = _deliveredMessages.OfType<GetCellsMessage72>().Where(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(requestedMask.ToBytes())).ToArray();
        Assert.That(requests, Has.Length.EqualTo(1));

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));

        requests = _deliveredMessages.OfType<GetCellsMessage72>().Where(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(requestedMask.ToBytes())).ToArray();
        Assert.That(requests, Has.Length.EqualTo(2));
        Assert.That(requests[1].RequestId, Is.Not.EqualTo(requests[0].RequestId));
    }

    [Test]
    public void should_not_request_cells_already_available_in_pool()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        _transactionPool.TryGetPendingBlobCellMask(tx.Hash!, out Arg.Any<BlobCellMask>())
            .Returns(x =>
            {
                x[1] = requestedMask;
                return true;
            });

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);

        Assert.That(_deliveredMessages.OfType<GetCellsMessage72>(), Is.Empty);
    }

    [Test]
    public void should_not_duplicate_in_flight_cell_request_on_repeated_announcement()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());
        using NewPooledTransactionHashesMessage72 repeatedAnnouncement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        HandleZeroMessage(repeatedAnnouncement, Eth72MessageCode.NewPooledTransactionHashes);

        Assert.That(_deliveredMessages.OfType<GetCellsMessage72>().Count(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(requestedMask.ToBytes())), Is.EqualTo(1));
    }

    [Test]
    public void should_reject_empty_cells_response_mask_with_non_empty_rows()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyC);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _sparseBlobPoolPeerRegistry.AddPeer(otherPeer);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(otherPeer, tx.Hash!, requestedMask);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, requestedMask), [tx.Hash!], [[]], BlobCellMask.Empty.ToBytes());

        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.TypeOf<RlpReaderException>());
        Assert.That(otherPeer.CellRequests, Has.Count.EqualTo(1));
        Assert.That(otherPeer.CellRequests[0], Is.EqualTo((tx.Hash!, requestedMask)));
    }

    [Test]
    public void should_back_off_before_re_requesting_from_other_peer_when_cells_response_has_no_requested_hash()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyC);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _sparseBlobPoolPeerRegistry.AddPeer(otherPeer);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(otherPeer, tx.Hash!, requestedMask);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, requestedMask), [], [], requestedMask.ToBytes());

        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.Nothing);
        Assert.That(otherPeer.CellRequests, Is.Empty);

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));

        Assert.That(otherPeer.CellRequests, Has.Count.EqualTo(1));
        Assert.That(otherPeer.CellRequests[0], Is.EqualTo((tx.Hash!, requestedMask)));
    }

    [Test]
    public void should_re_request_from_other_peer_when_cells_response_count_mismatches()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyC);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _sparseBlobPoolPeerRegistry.AddPeer(otherPeer);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(otherPeer, tx.Hash!, requestedMask);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, requestedMask), [tx.Hash!], [], requestedMask.ToBytes());

        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.TypeOf<RlpReaderException>());
        Assert.That(otherPeer.CellRequests, Has.Count.EqualTo(1));
        Assert.That(otherPeer.CellRequests[0], Is.EqualTo((tx.Hash!, requestedMask)));
    }

    [Test]
    public void should_re_request_from_other_peer_when_cells_response_decode_fails_after_request_id()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyC);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _sparseBlobPoolPeerRegistry.AddPeer(otherPeer);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(otherPeer, tx.Hash!, requestedMask);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, requestedMask), [tx.Hash!], [[]], [1, 2]);

        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.TypeOf<RlpReaderException>());
        Assert.That(otherPeer.CellRequests, Has.Count.EqualTo(1));
        Assert.That(otherPeer.CellRequests[0], Is.EqualTo((tx.Hash!, requestedMask)));
    }

    [Test]
    public void should_re_request_from_other_peer_when_cells_response_has_trailing_bytes()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyC);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _sparseBlobPoolPeerRegistry.AddPeer(otherPeer);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(otherPeer, tx.Hash!, requestedMask);

        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, requestedMask), [], [], BlobCellMask.Empty.ToBytes());
        using DisposableByteBuffer packet = _svc.ZeroSerialize(response).AsDisposable();
        packet.EnsureWritable(1);
        packet.WriteByte(0);
        packet.ReadByte();

        Assert.That(() => _handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = Eth72MessageCode.Cells }), Throws.TypeOf<RlpReaderException>());
        Assert.That(otherPeer.CellRequests, Has.Count.EqualTo(1));
        Assert.That(otherPeer.CellRequests[0], Is.EqualTo((tx.Hash!, requestedMask)));
    }

    [Test]
    public void should_reject_cells_response_with_no_available_requested_cells()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);
        byte[][] responseCells = new byte[tx.BlobVersionedHashes!.Length * requestedMask.Count][];
        Array.Fill(responseCells, []);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        bool pendingTransactionAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = pendingTransactionAvailable ? tx : null!;
                return pendingTransactionAvailable;
            });

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, requestedMask), [tx.Hash!], [responseCells], requestedMask.ToBytes());
        pendingTransactionAvailable = true;

        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.TypeOf<RlpReaderException>());
        _transactionPool.DidNotReceive().MergeBlobCells(Arg.Any<Hash256>(), Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>());
    }

    [Test]
    public void should_reject_empty_cells_inside_advertised_mask()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, requestedMask, out byte[][] responseCells), Is.True);
        responseCells[1] = [];

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        bool pendingTransactionAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = pendingTransactionAvailable ? tx : null!;
                return pendingTransactionAvailable;
            });

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, requestedMask), [tx.Hash!], [responseCells], requestedMask.ToBytes());
        pendingTransactionAvailable = true;

        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.TypeOf<RlpReaderException>());
        _transactionPool.DidNotReceive().MergeBlobCells(Arg.Any<Hash256>(), Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>());
    }

    [Test]
    public void should_reject_cells_response_with_unmatched_request_id()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        bool txAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = txAvailable ? tx : null!;
                return txAvailable;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>())
            .Returns(BlobCellMergeResult.InvalidCells);
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>()).Returns(BlobCellMergeResult.TransactionUnavailable);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, cellMask) + 1, [tx.Hash!], [cells], cellMask.ToBytes());
        txAvailable = true;
        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.TypeOf<SubprotocolException>());

        _transactionPool.DidNotReceive().MergeBlobCells(Arg.Any<Hash256>(), Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>());
    }

    [Test]
    public void should_reject_duplicate_cells_response()
    {
        RecreateHandler(providerProbabilityPercent: 100);
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = tx;
                return true;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>()).Returns(BlobCellMergeResult.Accepted);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());
        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);

        long requestId = GetLastGetCellsRequestId(tx.Hash!, cellMask);
        using CellsMessage72 first = new(requestId, [tx.Hash!], [cells], cellMask.ToBytes());
        using CellsMessage72 duplicate = new(requestId, [tx.Hash!], [cells], cellMask.ToBytes());

        HandleZeroMessage(first, Eth72MessageCode.Cells);

        Assert.That(() => HandleZeroMessage(duplicate, Eth72MessageCode.Cells), Throws.TypeOf<SubprotocolException>());
    }

    [Test]
    public void should_treat_post_admission_proof_failure_as_ambiguous()
    {
        RecreateHandler();
        HandleIncomingStatusMessage();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyC);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);
        byte[][] invalidCells = new byte[cells.Length][];
        for (int i = 0; i < cells.Length; i++)
        {
            invalidCells[i] = [.. cells[i]];
        }
        invalidCells[0][0] ^= 0x01;

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        bool txAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = txAvailable ? tx : null!;
                return txAvailable;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>())
            .Returns(BlobCellMergeResult.InvalidCells);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());

        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _sparseBlobPoolPeerRegistry.AddPeer(otherPeer);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(otherPeer, tx.Hash!, cellMask);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [invalidCells], cellMask.ToBytes());
        txAvailable = true;

        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.Nothing);
        _transactionPool.Received(1).MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());
        _transactionPool.DidNotReceive().RemoveTransaction(tx.Hash!);
        _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        Assert.That(otherPeer.CellRequests, Has.Count.EqualTo(1));
        Assert.That(otherPeer.CellRequests[0], Is.EqualTo((tx.Hash!, cellMask)));
    }

    [Test]
    public void should_re_request_cells_without_evicting_tx_when_stored_sparse_proofs_fail_validation()
    {
        RecreateHandler();
        HandleIncomingStatusMessage();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyC);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);
        tx = CorruptSparseBlobProof(tx, cellMask);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        bool txAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = txAvailable ? tx : null!;
                return txAvailable;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>())
            .Returns(BlobCellMergeResult.InvalidCells);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());

        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _sparseBlobPoolPeerRegistry.AddPeer(otherPeer);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(otherPeer, tx.Hash!, cellMask);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [cells], cellMask.ToBytes());
        txAvailable = true;

        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.Nothing);
        _transactionPool.Received(1).MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());
        _transactionPool.DidNotReceive().RemoveTransaction(tx.Hash!);
        _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(otherPeer.Disconnects, Is.Empty);
            Assert.That(otherPeer.CellRequests, Has.Count.EqualTo(1));
        }
        Assert.That(otherPeer.CellRequests[0], Is.EqualTo((tx.Hash!, cellMask)));
    }

    [Test]
    public void should_retain_cells_without_disconnect_when_merge_loses_txpool_race()
    {
        RecreateHandler();
        HandleIncomingStatusMessage();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyC);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        bool txAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = txAvailable ? tx : null!;
                return txAvailable;
            });
        bool mergeAvailable = false;
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>())
            .Returns(_ => mergeAvailable ? BlobCellMergeResult.Accepted : BlobCellMergeResult.TransactionUnavailable);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());

        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _sparseBlobPoolPeerRegistry.AddPeer(otherPeer);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(otherPeer, tx.Hash!, cellMask);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [cells], cellMask.ToBytes());
        txAvailable = true;

        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.Nothing);
        _transactionPool.Received(1).MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());
        _transactionPool.DidNotReceive().RemoveTransaction(tx.Hash!);
        _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        Assert.That(otherPeer.CellRequests, Is.Empty);

        mergeAvailable = true;
        _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(tx.Transaction));
        _transactionPool.Received(2).MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());
    }

    [Test]
    public void should_merge_buffered_cells_when_blob_tx_becomes_pending()
    {
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);

        BlobCellMask cellMask = BlobCellMask.Full;
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());

        bool txAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = txAvailable ? tx : null!;
                return txAvailable;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>())
            .Returns(_ => txAvailable ? BlobCellMergeResult.Accepted : BlobCellMergeResult.TransactionUnavailable);

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _session.Received(1).DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(cellMask.ToBytes())));

        using CellsMessage72 message = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [cells], cellMask.ToBytes());
        HandleZeroMessage(message, Eth72MessageCode.Cells);

        _transactionPool.Received(1).MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());

        txAvailable = true;
        _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(tx.Transaction));

        _transactionPool.Received(2).MergeBlobCells(tx.Hash!, cellMask, Arg.Is<byte[][]>(m =>
            m.Length == cells.Length &&
            m.Zip(cells, static (left, right) => left.SequenceEqual(right)).All(static equal => equal)));
    }

    [Test]
    public void should_keep_outstanding_request_when_buffered_cells_are_applied()
    {
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);
        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = tx;
                return true;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>()).Returns(BlobCellMergeResult.Accepted);
        TestSparseBlobPeer cellsPeer = new(TestItem.PublicKeyC);
        _sparseBlobPoolPeerRegistry.AddPeer(cellsPeer);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());
        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        long requestId = GetLastGetCellsRequestId(tx.Hash!, cellMask);
        Assert.That(_sparseBlobPoolPeerRegistry.RecordCells(cellsPeer, tx.Hash!, cellMask, cells), Is.True);

        _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(tx.Transaction));

        using CellsMessage72 response = new(requestId, [tx.Hash!], [cells], cellMask.ToBytes());
        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.Nothing);
    }

    [Test]
    public void should_accept_cells_within_eth_response_timeout()
    {
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);
        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = tx;
                return true;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>()).Returns(BlobCellMergeResult.Accepted);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());
        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        long requestId = GetLastGetCellsRequestId(tx.Hash!, cellMask);

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));

        using CellsMessage72 response = new(requestId, [tx.Hash!], [cells], cellMask.ToBytes());
        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.Nothing);
    }

    [Test]
    public void should_retry_timed_out_cells_request_and_ignore_stale_response_while_new_request_is_active()
    {
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);
        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = tx;
                return true;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>()).Returns(BlobCellMergeResult.Accepted);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());
        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        long staleRequestId = GetLastGetCellsRequestId(tx.Hash!, cellMask);

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(11));
        Assert.That(_deliveredMessages.OfType<GetCellsMessage72>().Count(m => m.Hashes.Length == 1 && m.Hashes[0] == tx.Hash), Is.EqualTo(1));

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));
        long activeRequestId = GetLastGetCellsRequestId(tx.Hash!, cellMask);
        Assert.That(activeRequestId, Is.Not.EqualTo(staleRequestId));

        using CellsMessage72 staleResponse = new(staleRequestId, [tx.Hash!], [cells], cellMask.ToBytes());
        Assert.That(() => HandleZeroMessage(staleResponse, Eth72MessageCode.Cells), Throws.Nothing);
        _transactionPool.DidNotReceive().MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());

        using CellsMessage72 activeResponse = new(activeRequestId, [tx.Hash!], [cells], cellMask.ToBytes());
        HandleZeroMessage(activeResponse, Eth72MessageCode.Cells);
        _transactionPool.Received(1).MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());
    }

    [Test]
    public void should_re_request_ambiguous_buffered_tuple_when_blob_tx_becomes_pending()
    {
        RecreateHandler();
        HandleIncomingStatusMessage();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyC);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);
        byte[][] invalidCells = new byte[cells.Length][];
        for (int i = 0; i < cells.Length; i++)
        {
            invalidCells[i] = [.. cells[i]];
        }

        invalidCells[0][0] ^= 0x01;

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>()).Returns(BlobCellMergeResult.InvalidCells);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());

        bool txAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = txAvailable ? tx : null!;
                return txAvailable;
            });

        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _sparseBlobPoolPeerRegistry.AddPeer(otherPeer);
        _sparseBlobPoolPeerRegistry.RecordAnnouncement(otherPeer, tx.Hash!, cellMask);
        using CellsMessage72 message = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [invalidCells], cellMask.ToBytes());
        HandleZeroMessage(message, Eth72MessageCode.Cells);

        txAvailable = true;
        _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(tx.Transaction));

        _transactionPool.Received(1).MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());
        _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        Assert.That(otherPeer.CellRequests, Has.Count.EqualTo(1));
        Assert.That(otherPeer.CellRequests[0], Is.EqualTo((tx.Hash!, cellMask)));
    }

    [Test]
    public void should_not_blame_buffered_cell_source_for_ambiguous_proof_tuple()
    {
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        BlobCellMask validMask = BlobCellMask.FromIndices([4]);
        BlobCellMask invalidMask = BlobCellMask.FromIndices([5]);
        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, validMask, out byte[][] validCells), Is.True);
#pragma warning restore NUnit2045
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, invalidMask, out byte[][] invalidCells), Is.True);
        TestSparseBlobPeer validPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer invalidPeer = new(TestItem.PublicKeyD);
        _sparseBlobPoolPeerRegistry.AddPeer(validPeer);
        _sparseBlobPoolPeerRegistry.AddPeer(invalidPeer);
        _transactionPool.MergeBlobCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>())
            .Returns(call => call.ArgAt<BlobCellMask>(1) == validMask
                ? BlobCellMergeResult.Accepted
                : BlobCellMergeResult.InvalidCells);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_sparseBlobPoolPeerRegistry.RecordCells(validPeer, tx.Hash!, validMask, validCells), Is.True);
            Assert.That(_sparseBlobPoolPeerRegistry.RecordCells(invalidPeer, tx.Hash!, invalidMask, invalidCells), Is.True);
        }

        _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(tx.Transaction));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(validPeer.Disconnects, Is.Empty);
            Assert.That(invalidPeer.Disconnects, Is.Empty);
            Assert.That(_sparseBlobPoolPeerRegistry.RecordAnnouncement(validPeer, tx.Hash!, validMask), Is.True);
            Assert.That(_sparseBlobPoolPeerRegistry.RecordAnnouncement(invalidPeer, tx.Hash!, invalidMask), Is.False);
        }
        _transactionPool.Received(1).MergeBlobCells(tx.Hash!, validMask, Arg.Any<byte[][]>());
        _transactionPool.Received(1).MergeBlobCells(tx.Hash!, invalidMask, Arg.Any<byte[][]>());
    }

    [Test]
    public void registry_should_quarantine_repeated_ambiguous_cell_source()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        registry.AddPeer(peer);
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>())
            .Returns(BlobCellMergeResult.InvalidCells);

#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(registry.RecordCells(peer, tx.Hash!, cellMask, cells), Is.True);
#pragma warning restore NUnit2045
        Assert.That(registry.TryApplyRecordedCells(tx.Hash!), Is.False);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(peer, tx.Hash!, cellMask, cells), Is.False);
            Assert.That(registry.RecordAnnouncement(peer, tx.Hash!, cellMask), Is.False);
        }

        _transactionPool.DidNotReceive().RemoveTransaction(tx.Hash!);
        _transactionPool.DidNotReceive().ForgetRejectedBlobTransaction(tx.Hash!);
    }

    [Test]
    public void registry_should_quarantine_ambiguous_cell_validation_without_evicting_transaction()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        TestSparseBlobPeer[] peers =
        [
            new(TestItem.PublicKeyA),
            new(TestItem.PublicKeyC),
            new(TestItem.PublicKeyD)
        ];
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>())
            .Returns(BlobCellMergeResult.InvalidCells);

        for (int i = 0; i < peers.Length; i++)
        {
            registry.AddPeer(peers[i]);
#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
            Assert.That(registry.RecordCells(peers[i], tx.Hash!, cellMask, cells), Is.True);
#pragma warning restore NUnit2045
            Assert.That(registry.TryApplyRecordedCells(tx.Hash!), Is.False);
        }

        TestSparseBlobPeer latePeer = new(TestItem.PublicKeyB);
        registry.AddPeer(latePeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordAnnouncement(latePeer, tx.Hash!, cellMask), Is.False);
            Assert.That(registry.RecordCells(latePeer, tx.Hash!, cellMask, cells), Is.False);
        }
        _transactionPool.DidNotReceive().RemoveTransaction(tx.Hash!);
        _transactionPool.DidNotReceive().ForgetRejectedBlobTransaction(tx.Hash!);
    }

    [Test]
    public void registry_should_retry_submitted_transaction_after_ambiguous_cell_quarantine()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ITimestamper timestamper = Substitute.For<ITimestamper>();
        timestamper.UtcNowOffset.Returns(_ => now);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timestamper: timestamper);
        TestSparseBlobPeer submittingPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer[] invalidPeers =
        [
            new(TestItem.PublicKeyA),
            submittingPeer,
            new(TestItem.PublicKeyD)
        ];
        TestSparseBlobPeer retryPeer = new(TestItem.PublicKeyB);
        _transactionPool.ValidateTxForBlobSampling(tx).Returns(AcceptTxResult.Accepted);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.Accepted);
        _transactionPool.TryGetPendingBlobCellMask(tx.Hash!, out Arg.Any<BlobCellMask>())
            .Returns(call =>
            {
                call[1] = cellMask;
                return true;
            });

        registry.AddPeer(submittingPeer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(submittingPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(submittingPeer, tx.Hash!, cellMask, cells), Is.True);
        }
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>())
            .Returns(BlobCellMergeResult.InvalidCells);

        for (int i = 0; i < invalidPeers.Length; i++)
        {
            registry.AddPeer(invalidPeers[i]);
#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
            Assert.That(registry.RecordCells(invalidPeers[i], tx.Hash!, cellMask, cells), Is.True);
#pragma warning restore NUnit2045
            Assert.That(registry.TryApplyRecordedCells(tx.Hash!), Is.False);
        }

        registry.AddPeer(retryPeer);
        Assert.That(registry.RecordAnnouncement(retryPeer, tx.Hash!, cellMask), Is.False);

        now += TimeSpan.FromMinutes(5);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordAnnouncement(retryPeer, tx.Hash!, cellMask), Is.True);
            Assert.That(registry.RecordCells(retryPeer, tx.Hash!, cellMask, cells), Is.True);
        }
    }

    [Test]
    public void should_apply_cells_if_tx_becomes_pending_while_cells_are_buffered()
    {
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);

        BlobCellMask cellMask = BlobCellMask.Full;
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        int pendingLookupCount = 0;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                pendingLookupCount++;
                bool txAvailable = pendingLookupCount > 1;
                x[1] = txAvailable ? tx : null!;
                return txAvailable;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>()).Returns(BlobCellMergeResult.Accepted);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        using CellsMessage72 message = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [cells], cellMask.ToBytes());
        HandleZeroMessage(message, Eth72MessageCode.Cells);

        _transactionPool.Received(1).MergeBlobCells(tx.Hash!, cellMask, Arg.Is<byte[][]>(m =>
            m.Length == cells.Length &&
            m.Zip(cells, static (left, right) => left.SequenceEqual(right)).All(static equal => equal)));
    }

    [Test]
    public void should_not_drop_readded_sent_cell_request_when_trimming_stale_queue_entries()
    {
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);

        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);

        _transactionPool.NotifyAboutTx(Arg.Any<ValueHash256>(), Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        bool txAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(Arg.Any<Hash256>(), out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                ValueHash256 hash = x.Arg<ValueHash256>();
                x[1] = txAvailable && hash == tx.Hash ? tx : null!;
                return txAvailable && hash == tx.Hash;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>()).Returns(BlobCellMergeResult.Accepted);

        HandleIncomingStatusMessage();

        using NewPooledTransactionHashesMessage72 firstAnnouncement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());
        HandleZeroMessage(firstAnnouncement, Eth72MessageCode.NewPooledTransactionHashes);
        using CellsMessage72 firstCells = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [cells], cellMask.ToBytes());
        txAvailable = true;
        HandleZeroMessage(firstCells, Eth72MessageCode.Cells);
        txAvailable = false;

        for (int i = 0; i < Eth72ProtocolHandler.MaxSentCellRequests; i++)
        {
            using NewPooledTransactionHashesMessage72 announcement = new(
                [(byte)TxType.Blob],
                [1024],
                [HashFromInt(i)],
                cellMask.ToBytes());
            HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        }

        using NewPooledTransactionHashesMessage72 secondAnnouncement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());
        HandleZeroMessage(secondAnnouncement, Eth72MessageCode.NewPooledTransactionHashes);
        using CellsMessage72 secondCells = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [cells], cellMask.ToBytes());
        txAvailable = true;
        HandleZeroMessage(secondCells, Eth72MessageCode.Cells);

        _transactionPool.Received(2).MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());
    }

    [Test]
    public void should_buffer_cells_requested_before_tx_becomes_pending()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: false);

        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        bool txAvailable = false;
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>())
            .Returns(_ => txAvailable ? BlobCellMergeResult.Accepted : BlobCellMergeResult.TransactionUnavailable);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        _session.Received(1).DeliverMessage(Arg.Is<GetCellsMessage72>(m =>
            m.Hashes.Length == 1 &&
            m.Hashes[0] == tx.Hash &&
            m.CellMask.SequenceEqual(cellMask.ToBytes())));

        using CellsMessage72 message = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [cells], cellMask.ToBytes());
        HandleZeroMessage(message, Eth72MessageCode.Cells);
        _transactionPool.Received(1).MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());

        txAvailable = true;
        _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(tx.Transaction));

        _transactionPool.Received(2).MergeBlobCells(tx.Hash!, cellMask, Arg.Is<byte[][]>(m =>
            m.Length == cells.Length &&
            m.Zip(cells, static (left, right) => left.SequenceEqual(right)).All(static equal => equal)));
        Assert.That(_sparseBlobPoolPeerRegistry.TryRequestCells(tx.Hash!, cellMask, TestItem.PublicKeyB), Is.True);
    }

    [Test]
    public void should_reject_unsolicited_cells()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;

        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);

        bool txAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = txAvailable ? tx : null!;
                return txAvailable;
            });
        _transactionPool.MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>()).Returns(BlobCellMergeResult.Accepted);

        using CellsMessage72 message = new([tx.Hash!], [cells], cellMask.ToBytes());

        HandleIncomingStatusMessage();
        Assert.That(() => HandleZeroMessage(message, Eth72MessageCode.Cells), Throws.TypeOf<SubprotocolException>());

        txAvailable = true;
        _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(tx.Transaction));

        _transactionPool.DidNotReceive().MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());
    }

    [Test]
    public void should_requeue_claimed_cells_when_background_scheduler_rejects()
    {
        RecreateHandler(backgroundTaskScheduler: new RejectingBackgroundTaskScheduler());
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);
        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());
        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
        long firstRequestId = GetLastGetCellsRequestId(tx.Hash!, cellMask);

        using CellsMessage72 response = new(firstRequestId, [tx.Hash!], [cells], cellMask.ToBytes());
        Assert.That(() => HandleZeroMessage(response, Eth72MessageCode.Cells), Throws.Nothing);

        GetCellsMessage72[] requests = _deliveredMessages
            .OfType<GetCellsMessage72>()
            .Where(m => m.Hashes.Length == 1 && m.Hashes[0] == tx.Hash)
            .ToArray();
        Assert.That(requests, Has.Length.EqualTo(1));
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));
        requests = _deliveredMessages
            .OfType<GetCellsMessage72>()
            .Where(m => m.Hashes.Length == 1 && m.Hashes[0] == tx.Hash)
            .ToArray();
        Assert.That(requests, Has.Length.EqualTo(2));
        Assert.That(requests[1].RequestId, Is.Not.EqualTo(firstRequestId));
        _transactionPool.DidNotReceive().MergeBlobCells(tx.Hash!, cellMask, Arg.Any<byte[][]>());
    }

    // Restoring the request mask would overwrite a broader announcement and downgrade a full
    // provider, starving samplers gated on the full-provider count. The two cases share a requeue
    // reason and separate its entry points: an empty response claimed from the wire, and a request
    // the maintenance sweep found expired. The registry-refusal branch moved out to
    // should_keep_announcement_when_registry_refuses_delivered_cells, which no longer strips.
    [TestCase(false, TestName = "should_restore_announced_mask_after_empty_cells_response")]
    [TestCase(true, TestName = "should_restore_announced_mask_after_cell_request_times_out")]
    public void should_restore_announced_mask_rather_than_request_mask(bool timeOutRequest)
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        registry.TryRequestCells(Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>(), Arg.Any<PublicKey>()).Returns(true);
        registry.RemoveAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>()).Returns(BlobCellMask.Full);
        registry.RecordAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>()).Returns(true);
        RecreateHandler(sparseBlobPoolPeerRegistry: registry);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);

        HandleIncomingStatusMessage();
        Assert.That(((ISparseBlobPoolPeer)_handler).TrySendGetCells(tx.Hash!, cellMask), Is.True);
        if (timeOutRequest)
        {
            // Past the 10s request TTL, so the unanswered request is requeued.
            ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(11));
        }
        else
        {
            using CellsMessage72 empty = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [], [], BlobCellMask.Empty.ToBytes());
            HandleZeroMessage(empty, Eth72MessageCode.Cells);
        }

        registry.Received(1).RemoveAnnouncement(_handler, tx.Hash!);

        registry.ClearReceivedCalls();
        // Past the 5s backoff but inside the 15s pending-request TTL.
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(11));

        using (Assert.EnterMultipleScope())
        {
            registry.Received(1).RecordAnnouncement(_handler, tx.Hash!, BlobCellMask.Full);
            registry.DidNotReceive().RecordAnnouncement(_handler, tx.Hash!, cellMask);
            registry.Received(1).TryRequestCells(tx.Hash!, cellMask, Arg.Any<PublicKey>());
        }
    }

    // Restoring is one-shot once accepted: a pending request that cannot be placed keeps retrying,
    // but the announcement must not be re-recorded on every maintenance tick.
    [Test]
    public void should_restore_announcement_only_once_when_pending_request_cannot_be_placed()
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        registry.RemoveAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>()).Returns(BlobCellMask.Full);
        registry.RecordAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>()).Returns(true);
        RecreateHandler(sparseBlobPoolPeerRegistry: registry);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);

        HandleIncomingStatusMessage();
        ParkEmptyCellsResponse(tx.Hash!, cellMask);

        registry.ClearReceivedCalls();
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(7));

        using (Assert.EnterMultipleScope())
        {
            registry.Received(1).RecordAnnouncement(_handler, tx.Hash!, BlobCellMask.Full);
            registry.Received(2).TryRequestCells(tx.Hash!, cellMask, Arg.Any<PublicKey>());
        }
    }

    // A peer that announces full custody but never answers cells requests must not be restored as a
    // provider forever: each restore re-arms the retry and the registry lifetime.
    [Test]
    public void should_stop_restoring_announcement_after_repeated_unanswered_cells_requests([Values] bool timedOut)
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        registry.TryRequestCells(Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>(), Arg.Any<PublicKey>()).Returns(true);
        registry.RemoveAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>()).Returns(BlobCellMask.Full);
        registry.RecordAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>()).Returns(true);
        registry.RecordCells(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<Hash256>(), Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>()).Returns(true);
        RecreateHandler(sparseBlobPoolPeerRegistry: registry);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);

        HandleIncomingStatusMessage();
        for (int i = 0; i < Eth72ProtocolHandler.MaxUnansweredCellRequestRestores + 1; i++)
        {
            MissCellsRequest(tx.Hash!, cellMask, timedOut);
        }

        using (Assert.EnterMultipleScope())
        {
            registry.Received(Eth72ProtocolHandler.MaxUnansweredCellRequestRestores + 1).RemoveAnnouncement(_handler, tx.Hash!);
            registry.Received(Eth72ProtocolHandler.MaxUnansweredCellRequestRestores).RecordAnnouncement(_handler, tx.Hash!, Arg.Any<BlobCellMask>());
        }

        // A delivery resets the count, so the next miss restores the announcement again.
        Assert.That(((ISparseBlobPoolPeer)_handler).TrySendGetCells(tx.Hash!, cellMask), Is.True);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [cells], cellMask.ToBytes());
        HandleZeroMessage(response, Eth72MessageCode.Cells);
        registry.ClearReceivedCalls();
        MissCellsRequest(tx.Hash!, cellMask, timedOut);

        registry.Received(1).RecordAnnouncement(_handler, tx.Hash!, Arg.Any<BlobCellMask>());
    }

    // Local scheduler saturation is our fault: the retry is still throttled, but the peer keeps the
    // announcement that marks it as a provider node-wide.
    [Test]
    public void should_throttle_without_dropping_announcement_when_cells_response_cannot_be_scheduled()
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        registry.TryRequestCells(Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>(), Arg.Any<PublicKey>()).Returns(true);
        SourceRejectingBackgroundTaskScheduler rejectingScheduler = new(ClaimedCellsResponseTypeName);
        RecreateHandler(
            backgroundTaskScheduler: rejectingScheduler,
            sparseBlobPoolPeerRegistry: registry);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);

        HandleIncomingStatusMessage();
        Assert.That(((ISparseBlobPoolPeer)_handler).TrySendGetCells(tx.Hash!, cellMask), Is.True);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [cells], cellMask.ToBytes());
        HandleZeroMessage(response, Eth72MessageCode.Cells);
        Assert.That(rejectingScheduler.Rejected, Is.GreaterThan(0), "the cells response must actually have been rejected");

        registry.ClearReceivedCalls();
        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            cellMask.ToBytes());
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);

        using (Assert.EnterMultipleScope())
        {
            // The announcement is what marks the peer as a provider, so it must survive.
            registry.DidNotReceive().RemoveAnnouncement(_handler, tx.Hash!);
            // ...but a re-announcement must not immediately re-issue the request we just dropped.
            registry.DidNotReceive().TryRequestCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<PublicKey>());
        }

        // Past the 5s backoff but inside the 15s pending-request TTL.
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(11));

        using (Assert.EnterMultipleScope())
        {
            registry.Received(1).TryRequestCells(tx.Hash!, cellMask, Arg.Any<PublicKey>());
            registry.DidNotReceive().RecordAnnouncement(_handler, tx.Hash!, Arg.Any<BlobCellMask>());
        }
    }

    // The restore is recorded outside _cellStateLock, so a park landing in that gap re-strips the
    // announcement and owes a new restore. Clearing by mask could not see that, because the mask the
    // park re-adds is the one just restored; only the epoch distinguishes them.
    [Test]
    public void should_not_clear_a_restore_re_added_while_the_previous_one_was_being_recorded()
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        registry.RemoveAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>()).Returns(BlobCellMask.Full);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        bool reParked = false;
        registry.RecordAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>())
            .Returns(_ =>
            {
                if (!reParked)
                {
                    // Stand in for a concurrent CellsMessage72: strips the announcement again and
                    // re-parks the very same mask before the maintenance tick retakes the lock.
                    reParked = true;
                    ParkEmptyCellsResponse(tx.Hash!, cellMask);
                }

                return true;
            });
        RecreateHandler(sparseBlobPoolPeerRegistry: registry);

        HandleIncomingStatusMessage();
        ParkEmptyCellsResponse(tx.Hash!, cellMask);
        registry.ClearReceivedCalls();

        // Past the 5s backoff but inside the 15s pending-request TTL, for both the original park
        // and the one the callback interleaves.
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(11));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reParked, Is.True);
            registry.Received(2).RecordAnnouncement(_handler, tx.Hash!, BlobCellMask.Full);
        }
    }

    // The cells were already validated before RecordCells is reached, so a refusal there is almost
    // always local capacity and must not cost the peer its provider standing.
    [Test]
    public void should_keep_announcement_when_registry_refuses_delivered_cells()
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        registry.RemoveAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>()).Returns(BlobCellMask.Full);
        registry.TryRequestCells(Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>(), Arg.Any<PublicKey>()).Returns(true);
        RecreateHandler(sparseBlobPoolPeerRegistry: registry);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, cellMask, out byte[][] cells), Is.True);

        HandleIncomingStatusMessage();
        Assert.That(((ISparseBlobPoolPeer)_handler).TrySendGetCells(tx.Hash!, cellMask), Is.True);
        using CellsMessage72 response = new(GetLastGetCellsRequestId(tx.Hash!, cellMask), [tx.Hash!], [cells], cellMask.ToBytes());
        HandleZeroMessage(response, Eth72MessageCode.Cells);

        using (Assert.EnterMultipleScope())
        {
            registry.Received(1).RecordCells(_handler, tx.Hash!, cellMask, Arg.Any<byte[][]>());
            registry.DidNotReceive().RemoveAnnouncement(_handler, tx.Hash!);
        }

        // The retry is still throttled, so it only goes out once the backoff falls due.
        registry.ClearReceivedCalls();
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));
        registry.Received(1).TryRequestCells(tx.Hash!, cellMask, Arg.Any<PublicKey>());
    }

    // A restore the registry keeps refusing must not be swallowed when the pending entry ages out.
    [Test]
    public void should_attempt_announcement_restore_once_more_when_pending_request_expires()
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        registry.RemoveAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>()).Returns(BlobCellMask.Full);
        registry.RecordAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>())
            .Returns(false);
        RecreateHandler(sparseBlobPoolPeerRegistry: registry);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);

        HandleIncomingStatusMessage();
        ParkEmptyCellsResponse(tx.Hash!, cellMask);
        registry.ClearReceivedCalls();

        // Past the 15s pending-request TTL, so the entry is dropped on this tick.
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(16));

        registry.Received(1).RecordAnnouncement(_handler, tx.Hash!, BlobCellMask.Full);
    }

    // Placing the parked cells with another provider removes the pending entry; if the announcement
    // restore was rejected on that same tick, the provider would be lost for good.
    [Test]
    public void should_keep_retrying_rejected_restore_after_cells_are_requested_elsewhere()
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        registry.RemoveAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>()).Returns(BlobCellMask.Full);
        registry.TryRequestCells(Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>(), Arg.Any<PublicKey>()).Returns(true);
        registry.RecordAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>())
            .Returns(false, true);
        RecreateHandler(sparseBlobPoolPeerRegistry: registry);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);

        HandleIncomingStatusMessage();
        ParkEmptyCellsResponse(tx.Hash!, cellMask);
        registry.ClearReceivedCalls();

        // The restore is refused, but the cells are placed with another provider on the same tick.
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));
        registry.Received(1).TryRequestCells(tx.Hash!, cellMask, Arg.Any<PublicKey>());

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(7));

        registry.Received(2).RecordAnnouncement(_handler, tx.Hash!, BlobCellMask.Full);
    }

    // The symptom behind the mask fix, against the real registry: restoring the narrow request mask
    // drops the peer out of the full-provider count that a non-supernode sampler is gated on.
    [Test]
    public void should_keep_counting_as_full_provider_after_cell_request_times_out()
    {
        // A sampler role would also send a full request when its provider wait ends, inside the time jumps below.
        RecreateHandler(providerProbabilityPercent: 100);
        _blobCustodyTracker.Update(BlobCellMask.FromIndices([2, 7]));
        Assert.That(SparseBlobPoolPeerRegistry.HasSupernodeCustody(_blobCustodyTracker.CurrentMask), Is.False);
        MempoolTransaction tx = BuildBlobTransaction(fullProvider: true);
        BlobCellMask requestMask = BlobCellMask.FromIndices([4]);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            BlobCellMask.Full.ToBytes());
        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(_sparseBlobPoolPeerRegistry.GetFullProviderAnnouncementCount(tx.Hash!), Is.EqualTo(1));
#pragma warning restore NUnit2045

        Assert.That(((ISparseBlobPoolPeer)_handler).TrySendGetCells(tx.Hash!, requestMask), Is.True);
        // Past the 10s request TTL, so the unanswered request is requeued.
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(11));
        Assert.That(_sparseBlobPoolPeerRegistry.GetFullProviderAnnouncementCount(tx.Hash!), Is.Zero);

        // Past the 5s backoff but inside the 15s pending-request TTL.
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(11));

        // Restoring requestMask instead of the announced Full mask would leave this at zero.
        Assert.That(_sparseBlobPoolPeerRegistry.GetFullProviderAnnouncementCount(tx.Hash!), Is.EqualTo(1));
    }

    // RecordAnnouncement also refuses at the peer announcement cap or under quarantine; giving up
    // after one attempt would lose the provider exactly as the request-mask restore did.
    [Test]
    public void should_keep_retrying_announcement_restore_until_the_registry_accepts_it()
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        registry.RemoveAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>()).Returns(BlobCellMask.Full);
        registry.RecordAnnouncement(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<ValueHash256>(), Arg.Any<BlobCellMask>())
            .Returns(false, true);
        RecreateHandler(sparseBlobPoolPeerRegistry: registry);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);

        HandleIncomingStatusMessage();
        ParkEmptyCellsResponse(tx.Hash!, cellMask);
        registry.ClearReceivedCalls();

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(7));
        // The third tick must not restore again now that the second one was accepted.
        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8));

        registry.Received(2).RecordAnnouncement(_handler, tx.Hash!, BlobCellMask.Full);
    }

    [Test]
    public void should_reject_cells_with_unrequested_mask()
    {
        RecreateHandler();
        _blobCustodyTracker.Update(SupernodeCustodyMask());
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;

        BlobCellMask requestedMask = BlobCellMask.FromIndices([4]);
        BlobCellMask responseMask = BlobCellMask.FromIndices([4, 7]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(tx.NetworkWrapper!, responseMask, out byte[][] cells), Is.True);

        _transactionPool.NotifyAboutTx(tx.Hash!, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        bool txAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = txAvailable ? tx : null!;
                return txAvailable;
            });

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.Blob],
            [1024],
            [tx.Hash!],
            requestedMask.ToBytes());

        HandleIncomingStatusMessage();
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);

        using CellsMessage72 message = new(GetLastGetCellsRequestId(tx.Hash!, requestedMask), [tx.Hash!], [cells], responseMask.ToBytes());
        txAvailable = true;
        Assert.That(() => HandleZeroMessage(message, Eth72MessageCode.Cells), Throws.Nothing);
        _session.Received().InitiateDisconnect(DisconnectReason.BackgroundTaskFailure, Arg.Any<string>());
    }

    [Test]
    public void registry_should_request_cells_from_non_preferred_announcing_peer_when_available()
    {
        using SparseBlobPoolPeerRegistry registry = new(_transactionPool, new BlobCustodyTracker(), RunImmediatelyScheduler.Instance, LimboLogs.Instance);
        TestSparseBlobPeer preferredPeer = new(TestItem.PublicKeyA);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyC);
        Hash256 hash = HashFromInt(1);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);

        registry.AddPeer(preferredPeer);
        registry.AddPeer(otherPeer);
        registry.RecordAnnouncement(preferredPeer, hash, cellMask);
        registry.RecordAnnouncement(otherPeer, hash, cellMask);

#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(registry.TryRequestCells(hash, cellMask, preferredPeer.Id), Is.True);
#pragma warning restore NUnit2045
        Assert.That(preferredPeer.CellRequests, Is.Empty);
        Assert.That(otherPeer.CellRequests, Has.Count.EqualTo(1));
        Assert.That(otherPeer.CellRequests[0], Is.EqualTo((hash, cellMask)));
    }

    [Test]
    public void registry_should_not_reserve_two_concurrent_requests_for_same_transaction_to_same_peer()
    {
        ManualTimerFactory timerFactory = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory);
        TestSparseBlobPeer firstPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer secondPeer = new(TestItem.PublicKeyD);
        Hash256 hash = HashFromInt(1);
        BlobCellMask firstMask = BlobCellMask.FromIndices([4]);
        BlobCellMask secondMask = BlobCellMask.FromIndices([9]);
        registry.AddPeer(firstPeer);
        registry.AddPeer(secondPeer);
        registry.RecordAnnouncement(firstPeer, hash, BlobCellMask.Full);
        registry.RecordAnnouncement(secondPeer, hash, BlobCellMask.Full);

#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(registry.TryRequestCells(hash, firstMask, secondPeer.Id), Is.True);
#pragma warning restore NUnit2045
        Assert.That(registry.TryRequestCells(hash, secondMask, secondPeer.Id), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstPeer.CellRequests, Is.EqualTo(new[] { (hash, firstMask) }));
            Assert.That(secondPeer.CellRequests, Is.EqualTo(new[] { (hash, secondMask) }));
        }
    }

    [Test]
    public async Task registry_should_ignore_stale_failed_send_after_new_reservation()
    {
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        using ManualResetEventSlim firstSendEntered = new();
        using ManualResetEventSlim releaseFirstSend = new();
        int sendCount = 0;
        peer.CellRequestHandler = (_, _) =>
        {
            if (Interlocked.Increment(ref sendCount) != 1)
            {
                return true;
            }

            firstSendEntered.Set();
            if (!releaseFirstSend.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting to release the stale cell request send.");
            }

            return false;
        };
        Hash256 hash = HashFromInt(1);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, hash, BlobCellMask.Full);

        Task<bool> staleSend = Task.Run(() => registry.TryRequestCells(hash, cellMask, TestItem.PublicKeyA));
        Assert.That(firstSendEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
        registry.OnCellsRequestCompleted(hash, cellMask, peer);
        Assert.That(registry.TryRequestCells(hash, cellMask, TestItem.PublicKeyA), Is.True);
        releaseFirstSend.Set();
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await staleSend, Is.False);
#pragma warning restore NUnit2045
        Assert.That(registry.TryRequestCells(hash, cellMask, TestItem.PublicKeyA), Is.True);
        Assert.That(peer.CellRequests, Has.Count.EqualTo(2));

        registry.OnCellsRequestCompleted(hash, cellMask, peer);
#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(registry.TryRequestCells(hash, cellMask, TestItem.PublicKeyA), Is.True);
#pragma warning restore NUnit2045
        Assert.That(peer.CellRequests, Has.Count.EqualTo(3));
    }

    [Test]
    public void registry_should_retry_another_announcer_when_selected_peer_closes_before_reservation()
    {
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer closingPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer fallbackPeer = new(TestItem.PublicKeyD);
        Hash256 hash = HashFromInt(1);
        BlobCellMask fallbackMask = BlobCellMask.FromIndices([4]);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([4, 9]);
        registry.AddPeer(closingPeer);
        registry.AddPeer(fallbackPeer);
        registry.RecordAnnouncement(closingPeer, hash, requestedMask);
        registry.RecordAnnouncement(fallbackPeer, hash, fallbackMask);
        int closingChecks = 0;
        closingPeer.IsClosingHandler = () => Interlocked.Increment(ref closingChecks) > 1;

        Assert.That(registry.TryRequestCells(hash, requestedMask, TestItem.PublicKeyA), Is.False);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(closingPeer.CellRequests, Is.Empty);
            Assert.That(fallbackPeer.CellRequests, Is.EqualTo(new[] { (hash, fallbackMask) }));
        }
    }

    [Test]
    public void registry_should_ignore_stale_completion_from_non_inflight_peer()
    {
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer stalePeer = new(TestItem.PublicKeyD);
        Hash256 hash = HashFromInt(1);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, hash, cellMask);

        Assert.That(registry.TryRequestCells(hash, cellMask, TestItem.PublicKeyA), Is.True);
        registry.OnCellsRequestCompleted(hash, cellMask, stalePeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.TryRequestCells(hash, cellMask, TestItem.PublicKeyA), Is.True);
            Assert.That(peer.CellRequests, Is.EqualTo(new[] { (hash, cellMask) }));
        }
    }

    [Test]
    public void registry_should_not_evict_valid_state_for_quota_rejected_announcements()
    {
        const int maxAnnouncementsPerPeer = 2048;
        const int rejectedAnnouncementsToReachTrackedStateLimit = 6144;
        ManualTimerFactory timerFactory = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory);
        TestSparseBlobPeer trustedPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer quotaPeer = new(TestItem.PublicKeyD);
        Hash256 trustedHash = HashFromInt(int.MinValue);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        registry.AddPeer(trustedPeer);
        registry.AddPeer(quotaPeer);
        Assert.That(registry.RecordAnnouncement(trustedPeer, trustedHash, cellMask), Is.True);

        int accepted = 0;
        for (int i = 0; i < maxAnnouncementsPerPeer; i++)
        {
            if (registry.RecordAnnouncement(quotaPeer, HashFromInt(i), cellMask))
            {
                accepted++;
            }
        }

        int rejected = 0;
        for (int i = maxAnnouncementsPerPeer; i < maxAnnouncementsPerPeer + rejectedAnnouncementsToReachTrackedStateLimit; i++)
        {
            if (!registry.RecordAnnouncement(quotaPeer, HashFromInt(i), cellMask))
            {
                rejected++;
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.EqualTo(maxAnnouncementsPerPeer));
            Assert.That(rejected, Is.EqualTo(rejectedAnnouncementsToReachTrackedStateLimit));
        }
#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(registry.TryRequestCells(trustedHash, cellMask, quotaPeer.Id), Is.True);
#pragma warning restore NUnit2045
        Assert.That(trustedPeer.CellRequests, Is.EqualTo(new[] { (trustedHash, cellMask) }));
    }

    [Test]
    public void registry_should_request_expanded_custody_delta_with_provider_noise()
    {
        BlobCustodyTracker custodyTracker = new();
        using SparseBlobPoolPeerRegistry registry = new(_transactionPool, custodyTracker, RunImmediatelyScheduler.Instance, LimboLogs.Instance);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        Hash256 hash = HashFromInt(1);
        BlobCellMask firstMask = BlobCellMask.FromIndices([4]);
        BlobCellMask expandedMask = BlobCellMask.FromIndices([4, 9]);

        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, hash, BlobCellMask.Full);

#pragma warning disable NUnit2045 // The custody update must succeed before checking the resulting cell requests.
        Assert.That(custodyTracker.Update(firstMask), Is.True);
#pragma warning restore NUnit2045
        Assert.That(peer.CellRequests, Has.Count.EqualTo(1));
        AssertCustodyRequest(peer.CellRequests[0], hash, firstMask);
        registry.OnCellsRequestCompleted(hash, peer.CellRequests[0].CellMask, peer);
#pragma warning disable NUnit2045 // The custody update must succeed before checking the resulting cell requests.
        Assert.That(custodyTracker.Update(expandedMask), Is.True);
#pragma warning restore NUnit2045

        Assert.That(peer.CellRequests, Has.Count.EqualTo(2));
        AssertCustodyRequest(peer.CellRequests[1], hash, BlobCellMask.FromIndices([9]));
    }

    [Test]
    public void registry_should_process_custody_updates_outside_update_caller()
    {
        BlobCustodyTracker custodyTracker = new();
        QueuedBackgroundTaskScheduler scheduler = new();
        ManualTimerFactory timerFactory = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            custodyTracker,
            scheduler,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        Hash256 hash = HashFromInt(1);
        BlobCellMask custodyMask = BlobCellMask.FromIndices([4]);
        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, hash, BlobCellMask.Full);

        custodyTracker.Update(custodyMask);

        Assert.That(peer.CellRequests, Is.Empty);
        scheduler.RunNext();
        Assert.That(peer.CellRequests, Has.Count.EqualTo(1));
        AssertCustodyRequest(peer.CellRequests[0], hash, custodyMask);
    }

    [Test]
    public void registry_scheduler_rejection_should_not_dispose_registry([Values] bool rejectCustodyUpdate)
    {
        BlobCustodyTracker custodyTracker = new();
        ManualTimerFactory timerFactory = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            custodyTracker,
            new RejectingBackgroundTaskScheduler(),
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory);

        if (rejectCustodyUpdate)
        {
            custodyTracker.Update(BlobCellMask.FromIndices([4]));
        }
        else
        {
            timerFactory.Timer.Fire();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timerFactory.Timer.Enabled, Is.True);
            Assert.That(registry.TryAcquireCellServeWork(1), Is.True);
        }
        registry.ReleaseCellServeWork();
    }

    [Test]
    public void registry_should_retry_custody_update_after_scan_exception()
    {
        BlobCustodyTracker custodyTracker = new();
        QueuedBackgroundTaskScheduler scheduler = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            custodyTracker,
            scheduler,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        Hash256 hash = HashFromInt(1);
        BlobCellMask initialMask = BlobCellMask.FromIndices([4]);
        BlobCellMask expandedMask = BlobCellMask.FromIndices([4, 9]);
        bool throwOnLookup = false;
        _transactionPool.TryGetPendingBlobCellMask(Arg.Any<ValueHash256>(), out Arg.Any<BlobCellMask>())
            .Returns(call =>
            {
                if (throwOnLookup)
                {
                    throw new InvalidOperationException("Injected custody scan failure.");
                }

                call[1] = BlobCellMask.Empty;
                return false;
            });
        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, hash, BlobCellMask.Full);

        throwOnLookup = true;
        custodyTracker.Update(initialMask);
        Assert.That(() => scheduler.RunNext(), Throws.TypeOf<InvalidOperationException>());

        throwOnLookup = false;
        custodyTracker.Update(expandedMask);
        scheduler.RunNext();

        Assert.That(peer.CellRequests, Has.Count.EqualTo(1));
        AssertCustodyRequest(peer.CellRequests[0], hash, expandedMask);
    }

    [Test]
    public void registry_should_stop_cancelled_custody_scan_and_retry_pending_revision()
    {
        BlobCustodyTracker custodyTracker = new();
        QueuedBackgroundTaskScheduler scheduler = new();
        ManualTimerFactory timerFactory = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            custodyTracker,
            scheduler,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        Hash256 firstHash = HashFromInt(1);
        Hash256 secondHash = HashFromInt(2);
        using CancellationTokenSource cancellation = new();
        bool cancelOnLookup = false;
        _transactionPool.TryGetPendingBlobCellMask(Arg.Any<ValueHash256>(), out Arg.Any<BlobCellMask>())
            .Returns(call =>
            {
                call[1] = BlobCellMask.Empty;
                if (cancelOnLookup)
                {
                    cancelOnLookup = false;
                    cancellation.Cancel();
                }

                return false;
            });
        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, firstHash, BlobCellMask.Full);
        registry.RecordAnnouncement(peer, secondHash, BlobCellMask.Full);

        cancelOnLookup = true;
        custodyTracker.Update(BlobCellMask.FromIndices([4]));
        scheduler.RunNext(cancellation.Token);

        Assert.That(peer.CellRequests, Has.Count.EqualTo(1));
        registry.OnCellsRequestCompleted(peer.CellRequests[0].Hash, peer.CellRequests[0].CellMask, peer);

        timerFactory.Timer.Fire();
        scheduler.RunNext();
        scheduler.RunNext();

        Assert.That(peer.CellRequests, Has.Count.EqualTo(3));
        Assert.That(peer.CellRequests.Skip(1).Select(static request => request.Hash), Is.EquivalentTo(new[] { firstHash, secondHash }));
    }

    [Test]
    public async Task registry_should_ignore_stale_out_of_order_custody_callback()
    {
        BlobCustodyTracker custodyTracker = new();
        BlobCellMask staleMask = BlobCellMask.FromIndices([4]);
        BlobCellMask currentMask = BlobCellMask.FromIndices([9]);
        using ManualResetEventSlim staleCallbackEntered = new();
        using ManualResetEventSlim releaseStaleCallback = new();
        custodyTracker.CustodyChanged += (_, mask) =>
        {
            if (mask == staleMask)
            {
                staleCallbackEntered.Set();
                releaseStaleCallback.Wait(TimeSpan.FromSeconds(5));
            }
        };
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            custodyTracker,
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        Hash256 hash = HashFromInt(1);
        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, hash, BlobCellMask.Full);

        Task<bool> staleUpdate = Task.Run(() => custodyTracker.Update(staleMask));
        Assert.That(staleCallbackEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
        try
        {
            custodyTracker.Update(currentMask);
        }
        finally
        {
            releaseStaleCallback.Set();
        }

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await staleUpdate.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
#pragma warning restore NUnit2045
        Assert.That(peer.CellRequests, Has.Count.EqualTo(1));
        AssertCustodyRequest(peer.CellRequests[0], hash, currentMask);
    }

    [Test]
    public void registry_should_remove_tracked_announcements_when_peer_is_removed()
    {
        ManualTimerFactory timerFactory = new();
        BlobCustodyTracker custodyTracker = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            custodyTracker,
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory);
        TestSparseBlobPeer removedPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer remainingPeer = new(TestItem.PublicKeyD);
        Hash256 hash = HashFromInt(1);
        BlobCellMask remainingMask = BlobCellMask.FromIndices([4]);

        registry.AddPeer(removedPeer);
        registry.AddPeer(remainingPeer);
        registry.RecordAnnouncement(removedPeer, hash, BlobCellMask.Full);
        registry.RecordAnnouncement(remainingPeer, hash, remainingMask);

        Assert.That(registry.GetFullProviderAnnouncementCount(hash), Is.EqualTo(1));

        registry.RemovePeer(removedPeer);
        registry.RecordAnnouncement(removedPeer, hash, BlobCellMask.Full);

#pragma warning disable NUnit2045 // The custody update must succeed before checking the resulting cell requests.
        Assert.That(registry.GetFullProviderAnnouncementCount(hash), Is.Zero);
#pragma warning restore NUnit2045
        Assert.That(custodyTracker.Update(BlobCellMask.Full), Is.True);
        Assert.That(removedPeer.CellRequests, Is.Empty);
        Assert.That(remainingPeer.CellRequests, Has.Count.EqualTo(1));
        Assert.That(remainingPeer.CellRequests[0], Is.EqualTo((hash, remainingMask)));
    }

    [Test]
    public void registry_should_not_remove_replacement_connection_when_old_handler_disposes()
    {
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer oldPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer replacementPeer = new(TestItem.PublicKeyC);
        Hash256 hash = HashFromInt(1);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        registry.AddPeer(oldPeer);
        Assert.That(registry.RecordAnnouncement(oldPeer, hash, cellMask), Is.True);

        registry.AddPeer(replacementPeer);
        Assert.That(registry.RecordAnnouncement(replacementPeer, hash, cellMask), Is.True);
        registry.RemovePeer(oldPeer);

        Assert.That(registry.TryRequestCells(hash, cellMask, TestItem.PublicKeyA), Is.True);
        registry.OnCellsRequestCompleted(hash, cellMask, oldPeer);
        registry.RemoveAnnouncement(oldPeer, hash);
        Assert.That(registry.TryRequestCells(hash, cellMask, TestItem.PublicKeyA), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(oldPeer.CellRequests, Is.Empty);
            Assert.That(replacementPeer.CellRequests, Is.EqualTo(new[] { (hash, cellMask) }));
        }

        registry.OnCellsRequestCompleted(hash, cellMask, replacementPeer);
#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(registry.TryRequestCells(hash, cellMask, TestItem.PublicKeyA), Is.True);
#pragma warning restore NUnit2045
        Assert.That(replacementPeer.CellRequests, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task registry_should_finish_old_generation_cleanup_before_publishing_replacement()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out _);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer oldPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer replacementPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer retryPeer = new(TestItem.PublicKeyD);
        Hash256 secondHash = HashFromInt(2);
        using ManualResetEventSlim retryEntered = new();
        using ManualResetEventSlim releaseRetry = new();
        retryPeer.TransactionRequestHandler = _ =>
        {
            retryEntered.Set();
            return releaseRetry.Wait(TimeSpan.FromSeconds(5));
        };
        _transactionPool.ValidateTxForBlobSampling(tx).Returns(AcceptTxResult.Accepted);
        registry.AddPeer(oldPeer);
        registry.AddPeer(retryPeer);
        registry.RecordAnnouncement(retryPeer, tx.Hash!, cellMask);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(oldPeer, tx), Is.Null);
            Assert.That(registry.RecordAnnouncement(oldPeer, secondHash, cellMask), Is.True);
        }

        Task replacement = Task.Run(() => registry.AddPeer(replacementPeer));
        Assert.That(retryEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
        bool recorded;
        try
        {
            recorded = registry.RecordAnnouncement(replacementPeer, secondHash, cellMask);
        }
        finally
        {
            releaseRetry.Set();
        }

        await replacement.WaitAsync(TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded, Is.True);
            Assert.That(registry.TryRequestCells(secondHash, cellMask, retryPeer.Id), Is.True);
            Assert.That(replacementPeer.CellRequests, Is.EqualTo(new[] { (secondHash, cellMask) }));
        }
    }

    [Test]
    public void registry_should_try_another_peer_after_per_peer_in_flight_capacity_is_reached()
    {
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer saturatedPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer fallbackPeer = new(TestItem.PublicKeyD);
        registry.AddPeer(saturatedPeer);
        registry.AddPeer(fallbackPeer);
        for (int i = 0; i < 16; i++)
        {
            Hash256 hash = HashFromInt(i);
#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
            Assert.That(registry.RecordAnnouncement(saturatedPeer, hash, BlobCellMask.Full), Is.True);
#pragma warning restore NUnit2045
            Assert.That(registry.TryRequestCells(hash, BlobCellMask.Full, fallbackPeer.Id), Is.True);
        }

        Hash256 targetHash = HashFromInt(100);
#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(registry.RecordAnnouncement(saturatedPeer, targetHash, BlobCellMask.Full), Is.True);
#pragma warning restore NUnit2045
        Assert.That(registry.RecordAnnouncement(fallbackPeer, targetHash, BlobCellMask.Full), Is.True);

        Assert.That(registry.TryRequestCells(targetHash, BlobCellMask.Full, fallbackPeer.Id), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saturatedPeer.CellRequests, Has.Count.EqualTo(16));
            Assert.That(fallbackPeer.CellRequests, Is.EqualTo(new[] { (targetHash, BlobCellMask.Full) }));
        }
    }

    [Test]
    public void registry_should_release_historical_peer_hash_tracking_when_resources_are_removed()
    {
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer trackedPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer retainingPeer = new(TestItem.PublicKeyD);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        registry.AddPeer(trackedPeer);
        registry.AddPeer(retainingPeer);
        Assert.That(registry.RecordAnnouncement(trackedPeer, HashFromInt(0), cellMask), Is.True);

        for (int i = 1; i <= 100; i++)
        {
            Hash256 hash = HashFromInt(i);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(registry.RecordAnnouncement(trackedPeer, hash, cellMask), Is.True);
                Assert.That(registry.RecordAnnouncement(retainingPeer, hash, cellMask), Is.True);
            }
            registry.RemoveAnnouncement(trackedPeer, hash);
        }

        Assert.That(GetTrackedHashCount(registry, trackedPeer.Id), Is.EqualTo(1));
    }

    [Test]
    public void registry_should_reject_sparse_transaction_from_removed_peer()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out _, out _);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        registry.AddPeer(peer);
        registry.RemovePeer(peer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(peer, tx), Is.Null);

            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
        }
        _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_release_buffered_transaction_when_source_peer_is_removed()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out _, out _);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        _transactionPool.ValidateTxForBlobSampling(tx).Returns(AcceptTxResult.Accepted);
        registry.AddPeer(peer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(peer, tx), Is.Null);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);
        }

        registry.RemovePeer(peer);

        Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
    }

    [Test]
    public void registry_should_strip_removed_peer_cells_and_preserve_other_sources()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out _, out _, out byte[][] fullCells);
        BlobCellMask removedMask = BlobCellMask.FromIndices([4]);
        BlobCellMask retainedMask = BlobCellMask.FromIndices([5]);
        byte[][] removedCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, removedMask, 1);
        byte[][] retainedCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, retainedMask, 1);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer removedPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer retainedPeer = new(TestItem.PublicKeyD);
        _transactionPool.ValidateTxForBlobSampling(tx).Returns(AcceptTxResult.Accepted);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.Accepted);
        registry.AddPeer(removedPeer);
        registry.AddPeer(retainedPeer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(removedPeer, tx.Hash!, removedMask, removedCells), Is.True);
            Assert.That(registry.RecordCells(retainedPeer, tx.Hash!, retainedMask, retainedCells), Is.True);
        }

        registry.RemovePeer(removedPeer);
        Assert.That(registry.RecordTransaction(retainedPeer, tx), Is.EqualTo(AcceptTxResult.Accepted));

        _transactionPool.Received(1).SubmitTx(
            Arg.Is<MempoolTransaction>(submitted => HasExpectedSparseCells(submitted, tx.Hash!, retainedMask, retainedCells.Length)),
            TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_not_record_transaction_that_fails_sampling_validation()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out _, out _);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        _transactionPool.ValidateTxForBlobSampling(tx).Returns(AcceptTxResult.Invalid);
        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, tx.Hash!, BlobCellMask.Full);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(peer, tx), Is.EqualTo(AcceptTxResult.Invalid));

            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
        }
        _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        Assert.That(peer.CellRequests, Is.Empty);
    }

    [Test]
    public void registry_should_discard_ordinary_invalid_transaction_without_disconnect()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        _transactionPool.ValidateTxForBlobSampling(tx).Returns(AcceptTxResult.Accepted);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.Invalid);
        registry.AddPeer(peer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(peer, tx), Is.Null);
            Assert.That(registry.RecordCells(peer, tx.Hash!, cellMask, cells), Is.True);

            Assert.That(peer.Disconnects, Is.Empty);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
        }
    }

    [Test]
    public void registry_should_submit_sparse_blob_tx_only_after_valid_cells_arrive()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        ManualTimerFactory timerFactory = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        bool submitted = false;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(_ =>
        {
            submitted = true;
            return AcceptTxResult.Accepted;
        });

        registry.AddPeer(peer);
        AcceptTxResult? initialResult = registry.RecordTransaction(peer, tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(initialResult, Is.Null);
            Assert.That(submitted, Is.False);

            Assert.That(registry.RecordCells(peer, tx.Hash!, cellMask, cells), Is.True);
        }

        Assert.That(submitted, Is.True);
        _transactionPool.Received(1).SubmitTx(
            Arg.Is<MempoolTransaction>(submittedTx => HasExpectedSparseCells(submittedTx, tx.Hash!, cellMask, cells.Length)),
            TxHandlingOptions.None);
        Assert.That(peer.Disconnects, Is.Empty);
    }

    [Test]
    public void registry_should_submit_sparse_blob_tx_with_attached_cells()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        tx = tx with { NetworkWrapper = tx.NetworkWrapper! with { CellMask = cellMask, Cells = cells } };

        using SparseBlobPoolPeerRegistry registry = new(_transactionPool, new BlobCustodyTracker(), RunImmediatelyScheduler.Instance, LimboLogs.Instance);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.Accepted);

        registry.AddPeer(peer);
        AcceptTxResult? result = registry.RecordTransaction(peer, tx);

        Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
        _transactionPool.Received(1).SubmitTx(
            Arg.Is<MempoolTransaction>(submittedTx => HasExpectedSparseCells(submittedTx, tx.Hash!, cellMask, cells.Length)),
            TxHandlingOptions.None);
        Assert.That(peer.Disconnects, Is.Empty);
    }

    [Test]
    public void registry_should_forget_invalid_blob_proofs_verdict_before_submitting_full_blob_tx()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;

        using SparseBlobPoolPeerRegistry registry = new(_transactionPool, new BlobCustodyTracker(), RunImmediatelyScheduler.Instance, LimboLogs.Instance);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        _transactionPool.ForgetInvalidBlobProofs(tx.Hash!).Returns(true);
        _transactionPool.SubmitTx(tx, TxHandlingOptions.None).Returns(AcceptTxResult.Accepted);

        registry.AddPeer(peer);
        AcceptTxResult? result = registry.RecordTransaction(peer, tx);

        Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
        Received.InOrder(() =>
        {
            _transactionPool.ForgetInvalidBlobProofs(tx.Hash!);
            _transactionPool.SubmitTx(tx, TxHandlingOptions.None);
        });
        _transactionPool.Received(1).SubmitTx(tx, TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_reject_null_early_cell()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out _);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        registry.AddPeer(peer);

        Assert.That(registry.RecordCells(peer, tx.Hash!, cellMask, [null!]), Is.False);
    }

    [Test]
    public void registry_should_disconnect_when_transaction_and_invalid_cells_have_same_source()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = new byte[cells.Length][];
        for (int i = 0; i < cells.Length; i++)
        {
            invalidCells[i] = [.. cells[i]];
        }

        invalidCells[0][0] ^= 1;

        using SparseBlobPoolPeerRegistry registry = new(_transactionPool, new BlobCustodyTracker(), RunImmediatelyScheduler.Instance, LimboLogs.Instance);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyA);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.InvalidBlobProofs);

        registry.AddPeer(peer);
        registry.AddPeer(otherPeer);
        registry.RecordAnnouncement(otherPeer, tx.Hash!, cellMask);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(peer, tx), Is.Null);
            Assert.That(registry.RecordCells(peer, tx.Hash!, cellMask, invalidCells), Is.True);
        }

        _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
        Assert.That(peer.Disconnects, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.Disconnects[0].Reason, Is.EqualTo(DisconnectReason.BreachOfProtocol));
            Assert.That(otherPeer.Disconnects, Is.Empty);
            Assert.That(otherPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
            Assert.That(otherPeer.TransactionRequests, Is.EqualTo(new[] { tx.Hash! }));
        }
        _transactionPool.Received(1).ForgetRejectedBlobTransaction(tx.Hash!);
    }

    [Test]
    public void registry_should_not_invoke_disconnect_callback_under_transaction_state_lock()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        tx.BlobVersionedHashes = [];
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer txPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        bool reentrantMutationCompleted = false;
        txPeer.Disconnecting = () =>
        {
            Task<bool> mutation = Task.Run(() => registry.RecordAnnouncement(cellPeer, tx.Hash!, cellMask));
            reentrantMutationCompleted = mutation.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        };
        registry.AddPeer(txPeer);
        registry.AddPeer(cellPeer);
        registry.RecordAnnouncement(cellPeer, tx.Hash!, cellMask);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(txPeer, tx), Is.Null);

            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, cellMask, cells), Is.True);

            Assert.That(reentrantMutationCompleted, Is.True);
        }
    }

    [Test]
    public void registry_should_merge_disjoint_early_cells_with_source_provenance()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out _, out _, out byte[][] fullCells);
        BlobCellMask firstMask = BlobCellMask.FromIndices([4]);
        BlobCellMask secondMask = BlobCellMask.FromIndices([9]);
        byte[][] firstCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, firstMask, tx.BlobVersionedHashes!.Length);
        byte[][] secondCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, secondMask, tx.BlobVersionedHashes.Length);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer firstPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer secondPeer = new(TestItem.PublicKeyA);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.Accepted);

        registry.AddPeer(firstPeer);
        registry.AddPeer(secondPeer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(firstPeer, tx.Hash!, firstMask, firstCells), Is.True);
            Assert.That(registry.RecordCells(secondPeer, tx.Hash!, secondMask, secondCells), Is.True);

            Assert.That(registry.RecordTransaction(firstPeer, tx), Is.EqualTo(AcceptTxResult.Accepted));
        }
        _transactionPool.Received(1).SubmitTx(
            Arg.Is<MempoolTransaction>(submittedTx => HasExpectedSparseCells(
                submittedTx,
                tx.Hash!,
                firstMask | secondMask,
                firstCells.Length + secondCells.Length)),
            TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_not_blame_last_source_for_multi_source_shape_failure()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out _, out _, out byte[][] fullCells);
        BlobCellMask firstMask = BlobCellMask.FromIndices([4]);
        BlobCellMask secondMask = BlobCellMask.FromIndices([9]);
        byte[] firstCell = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, firstMask, 1)[0];
        byte[] secondCell = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, secondMask, 1)[0];
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyB);
        TestSparseBlobPeer firstCellPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer lastCellPeer = new(TestItem.PublicKeyD);
        registry.AddPeer(transactionPeer);
        registry.AddPeer(firstCellPeer);
        registry.AddPeer(lastCellPeer);

#pragma warning disable NUnit2045 // Recording must succeed before applying or recording dependent cells.
        Assert.That(registry.RecordCells(firstCellPeer, tx.Hash!, firstMask, [firstCell, firstCell]), Is.True);
#pragma warning restore NUnit2045
        Assert.That(registry.RecordCells(lastCellPeer, tx.Hash!, secondMask, [secondCell, secondCell]), Is.True);
        Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);

        // A shape failure is not a failed proof check, so nothing is kept for attribution and the body is released.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(firstCellPeer.Disconnects, Is.Empty);
            Assert.That(lastCellPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, firstCellPeer.Id), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, lastCellPeer.Id), Is.Zero);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
        }
    }

    [Test]
    public void registry_should_retry_without_disconnect_when_sparse_proof_tuple_is_invalid()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        tx = CorruptSparseBlobProof(tx, cellMask);

        using SparseBlobPoolPeerRegistry registry = new(_transactionPool, new BlobCustodyTracker(), RunImmediatelyScheduler.Instance, LimboLogs.Instance);
        TestSparseBlobPeer txPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.InvalidBlobProofs);

        registry.AddPeer(txPeer);
        registry.AddPeer(cellPeer);
        registry.RecordAnnouncement(cellPeer, tx.Hash!, cellMask);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(txPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, cellMask, cells), Is.True);
        }

        _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(txPeer.Disconnects, Is.Empty);
            Assert.That(cellPeer.Disconnects, Is.Empty);
            Assert.That(cellPeer.CellRequests, Has.Count.EqualTo(1));
        }
        Assert.That(cellPeer.CellRequests[0], Is.EqualTo((tx.Hash!, cellMask)));
    }

    [Test]
    public void registry_should_allow_valid_tuple_after_ambiguous_proof_failure()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer txPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None)
            .Returns(AcceptTxResult.InvalidBlobProofs, AcceptTxResult.Accepted);
        registry.AddPeer(txPeer);
        registry.AddPeer(cellPeer);
        registry.RecordAnnouncement(txPeer, tx.Hash!, cellMask);
        registry.RecordAnnouncement(cellPeer, tx.Hash!, cellMask);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(txPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, cellMask, cells), Is.True);
            Assert.That(registry.RecordTransaction(cellPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(txPeer, tx.Hash!, cellMask, cells), Is.True);
        }

        _transactionPool.Received(1).ForgetRejectedBlobTransaction(tx.Hash!);
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_disconnect_cell_source_contradicted_by_verified_cells()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer, cellPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, cellMask, invalidCells), Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);
            Assert.That(transactionPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
            Assert.That(cellPeer.CellRequests, Is.Empty);
            Assert.That(transactionPeer.TransactionRequests, Is.Empty);
            Assert.That(cellPeer.TransactionRequests, Is.Empty);
            Assert.That(cellPeer.Disconnects, Is.Empty);
            Assert.That(GetPeerEarlyCellBytes(registry, cellPeer.Id), Is.EqualTo(cells.Length * CkzgLib.Ckzg.BytesPerCell));
            Assert.That(GetPeerEarlyCellBytes(registry, transactionPeer.Id), Is.Zero);
        }

        Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cellPeer.Disconnects, Has.Count.EqualTo(1));
            Assert.That(cellPeer.Disconnects.Select(static d => d.Reason), Is.All.EqualTo(DisconnectReason.BreachOfProtocol));
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, cellPeer.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, cellPeer.Id), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, transactionPeer.Id), Is.Zero);
        }
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_not_disconnect_cell_source_when_transaction_proofs_are_wrong()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        MempoolTransaction invalidTransaction = BuildElidedBlobTransaction(tx);
        invalidTransaction = CorruptSparseBlobProof(invalidTransaction, cellMask);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyD);
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer, cellPeer, otherPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, invalidTransaction), Is.Null);
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, cellMask, cells), Is.True);
            Assert.That(transactionPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));

            // Its own cells fail against its own proofs: the existing same-source rule.
            Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);
            Assert.That(transactionPeer.Disconnects, Has.Count.EqualTo(1));
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);

            Assert.That(registry.RecordTransaction(cellPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(otherPeer, tx.Hash!, cellMask, cells), Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cellPeer.Disconnects, Is.Empty);
            Assert.That(otherPeer.Disconnects, Is.Empty);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, cellPeer.Id), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, otherPeer.Id), Is.Zero);
        }
        _transactionPool.Received(3).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
        _transactionPool.Received(1).SubmitTx(Arg.Is<MempoolTransaction>(t => ReferenceEquals(t.Transaction, tx.Transaction)), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_not_disconnect_cell_source_when_later_cells_do_not_verify()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        byte[][] otherInvalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 1);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        // A pool verdict alone is not a verification of the cells.
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None)
            .Returns(AcceptTxResult.InvalidBlobProofs, AcceptTxResult.Accepted);
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer, cellPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, cellMask, invalidCells), Is.True);
            Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, otherInvalidCells), Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cellPeer.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, cellPeer.Id), Is.Zero);
        }
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_not_disconnect_cell_source_when_verified_commitments_do_not_match_transaction()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        IBlobProofsManager proofsManager = IBlobProofsManager.For(ProofVersion.V1);
        byte[] otherBlob = new byte[CkzgLib.Ckzg.BytesPerBlob];
        // The sampled cells of the original blob are zero, so the other blob differs inside them.
        otherBlob[4 * CkzgLib.Ckzg.BytesPerCell + 31] = 7;
        ShardBlobNetworkWrapper otherWrapper = proofsManager.AllocateWrapper(otherBlob);
        proofsManager.ComputeProofsAndCommitments(otherWrapper);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(otherWrapper, cellMask, out byte[][] otherCells), Is.True);
        MempoolTransaction unboundTransaction = BuildElidedBlobTransaction(tx);
        unboundTransaction = unboundTransaction with { NetworkWrapper = otherWrapper with { Blobs = [] } };
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer, cellPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, unboundTransaction), Is.Null);
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, cellMask, cells), Is.True);
            Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, otherCells), Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cellPeer.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, cellPeer.Id), Is.Zero);
        }
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_disconnect_only_the_cell_source_whose_cells_differ()
    {
        // Two sources on different columns of a two-blob transaction; the second source's cell in blob 1 is wrong.
        const int blobCount = 2;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask firstMask = BlobCellMask.FromIndices([4]);
        BlobCellMask secondMask = BlobCellMask.FromIndices([77]);
        BlobCellMask cellMask = firstMask | secondMask;
        byte[][] firstCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, firstMask, blobCount);
        byte[][] secondCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, secondMask, blobCount);
        byte[][] invalidSecondCells = CopyWithCorruptedCell(secondCells, cellIndex: 1, byteIndex: 0);
        byte[][] cells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, cellMask, blobCount);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer firstCellPeer = new(TestItem.PublicKeyA);
        TestSparseBlobPeer secondCellPeer = new(TestItem.PublicKeyD);
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, transactionPeer);
        registry.AddPeer(firstCellPeer);
        registry.AddPeer(secondCellPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(firstCellPeer, tx.Hash!, firstMask, firstCells), Is.True);
            Assert.That(registry.RecordCells(secondCellPeer, tx.Hash!, secondMask, invalidSecondCells), Is.True);
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(transactionPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
            Assert.That(GetPeerEarlyCellBytes(registry, firstCellPeer.Id), Is.EqualTo(firstCells.Length * CkzgLib.Ckzg.BytesPerCell));
            Assert.That(GetPeerEarlyCellBytes(registry, secondCellPeer.Id), Is.EqualTo(secondCells.Length * CkzgLib.Ckzg.BytesPerCell));
            Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondCellPeer.Disconnects, Has.Count.EqualTo(1));
            Assert.That(firstCellPeer.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, firstCellPeer.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, firstCellPeer.Id), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, secondCellPeer.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, secondCellPeer.Id), Is.Zero);
        }
    }

    public enum ColumnOverlap
    {
        HonestSource,
        WrongAtVerifiedColumn,
        WrongOnlyAtUnverifiedColumn
    }

    [TestCase(ColumnOverlap.HonestSource, false)]
    [TestCase(ColumnOverlap.WrongAtVerifiedColumn, true)]
    [TestCase(ColumnOverlap.WrongOnlyAtUnverifiedColumn, false)]
    public void registry_should_compare_kept_cells_at_their_own_positions_when_columns_partly_overlap(
        ColumnOverlap overlap,
        bool expectDisconnect)
    {
        const int blobCount = 1;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask keptMask = BlobCellMask.FromIndices([70, 77]);
        BlobCellMask verifiedMask = BlobCellMask.FromIndices([77, 100]);
        byte[][] keptCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, keptMask, blobCount);
        byte[][] verifiedCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, verifiedMask, blobCount);
        using (Assert.EnterMultipleScope())
        {
            // Column 77 sits at different positions in the two masks, and the cells at equal positions differ.
            Assert.That(keptCells[1].AsSpan().SequenceEqual(verifiedCells[1]), Is.False);
            Assert.That(keptCells[0].AsSpan().SequenceEqual(verifiedCells[0]), Is.False);
        }

        byte[][] sentCells = overlap switch
        {
            ColumnOverlap.WrongAtVerifiedColumn => CopyWithCorruptedCell(keptCells, cellIndex: 1, byteIndex: 0),
            ColumnOverlap.WrongOnlyAtUnverifiedColumn => CopyWithCorruptedCell(keptCells, cellIndex: 0, byteIndex: 0),
            _ => keptCells,
        };
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        // The pool rejects the first tuple whatever it holds; the registry's own check decides afterwards.
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None)
            .Returns(AcceptTxResult.InvalidBlobProofs, AcceptTxResult.Accepted);
        AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, transactionPeer);
        AddAnnouncingPeers(registry, tx.Hash!, keptMask, cellPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, keptMask, sentCells), Is.True);
            Assert.That(transactionPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, keptMask) }));
            Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, verifiedMask, verifiedCells), Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cellPeer.Disconnects, Has.Count.EqualTo(expectDisconnect ? 1 : 0));
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, cellPeer.Id), Is.Zero);
        }
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    public enum CellSessionEnd
    {
        Replacement,
        RemovalThenReAdd
    }

    [TestCase(CellSessionEnd.Replacement)]
    [TestCase(CellSessionEnd.RemovalThenReAdd)]
    public void registry_should_drop_cells_of_a_session_that_ended_during_the_failed_check(CellSessionEnd sessionEnd)
    {
        const int blobCount = 2;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask keptMask = BlobCellMask.FromIndices([4]);
        BlobCellMask endedMask = BlobCellMask.FromIndices([77]);
        BlobCellMask cellMask = keptMask | endedMask;
        byte[][] invalidKeptCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, keptMask, blobCount), cellIndex: 0, byteIndex: 0);
        byte[][] invalidEndedCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, endedMask, blobCount), cellIndex: 1, byteIndex: 0);
        byte[][] cells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, cellMask, blobCount);
        int sourceBytes = blobCount * CkzgLib.Ckzg.BytesPerCell;
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer keptCellPeer = new(TestItem.PublicKeyA);
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyD);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyD);
        int submissions = 0;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(call =>
        {
            if (++submissions == 1)
            {
                // A cell source's session ends while the pool checks the first tuple, and the same node reconnects.
                if (sessionEnd == CellSessionEnd.RemovalThenReAdd)
                {
                    registry.RemovePeer(oldSession);
                }

                registry.AddPeer(newSession);
            }

            return IsValidSparseTuple(call.Arg<MempoolTransaction>()) ? AcceptTxResult.Accepted : AcceptTxResult.InvalidBlobProofs;
        });
        AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, transactionPeer);
        registry.AddPeer(keptCellPeer);
        registry.AddPeer(oldSession);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(keptCellPeer, tx.Hash!, keptMask, invalidKeptCells), Is.True);
            Assert.That(registry.RecordCells(oldSession, tx.Hash!, endedMask, invalidEndedCells), Is.True);
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
        }

        // The ended session's cells were released when the failed cells were kept; the other source's cells were kept.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(submissions, Is.EqualTo(1));
            Assert.That(transactionPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
            Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(sourceBytes));
            Assert.That(GetPeerEarlyCellBytes(registry, keptCellPeer.Id), Is.EqualTo(sourceBytes));
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, newSession.Id), Is.Zero);
        }

        Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(keptCellPeer.Disconnects, Has.Count.EqualTo(1));
            Assert.That(oldSession.Disconnects, Is.Empty);
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, keptCellPeer.Id), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.Zero);
        }
    }

    [TestCase(CellSessionEnd.Replacement)]
    [TestCase(CellSessionEnd.RemovalThenReAdd)]
    public void registry_should_keep_no_cells_when_the_only_cell_source_ended_during_the_failed_check(CellSessionEnd sessionEnd)
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyA);
        int submissions = 0;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(call =>
        {
            if (++submissions == 1)
            {
                // The only cell source's session ends while the pool checks the first tuple, and the same node reconnects.
                if (sessionEnd == CellSessionEnd.RemovalThenReAdd)
                {
                    registry.RemovePeer(oldSession);
                }

                registry.AddPeer(newSession);
            }

            return IsValidSparseTuple(call.Arg<MempoolTransaction>()) ? AcceptTxResult.Accepted : AcceptTxResult.InvalidBlobProofs;
        });
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer, oldSession);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(oldSession, tx.Hash!, cellMask, invalidCells), Is.True);
        }

        // No source of the failed cells is left, so nothing is kept for attribution.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(submissions, Is.EqualTo(1));
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, newSession.Id), Is.Zero);
        }

        // Valid cells from the body peer, and the body again in case it was not kept.
        Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);
        _ = registry.RecordTransaction(transactionPeer, tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(submissions, Is.EqualTo(2));
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(oldSession.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, newSession.Id), Is.Zero);
        }
    }

    [Test]
    public void registry_should_drop_cells_of_a_session_that_ended_during_the_merge_before_the_failed_check()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyA);
        SubmitWithCellProofCheck();
        int merges = 0;
        AcceptTxResult? bodyDuringMerge = AcceptTxResult.Invalid;
        _transactionPool.MergeBlobCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>()).Returns(_ =>
        {
            if (++merges == 1)
            {
                // The cell source's session ends while its cells are merged, the same node reconnects, and the body
                // arrives; the pool no longer holds the transaction, so the tuple is submitted again and fails.
                registry.AddPeer(newSession);
                bodyDuringMerge = registry.RecordTransaction(transactionPeer, tx);
            }

            return BlobCellMergeResult.TransactionUnavailable;
        });
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer, oldSession);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(oldSession, tx.Hash!, cellMask, invalidCells), Is.True);
            Assert.That(registry.TryApplyRecordedCells(tx.Hash!), Is.False);
        }

        // The ended session's cells were dropped when the failed cells would have been kept.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(merges, Is.EqualTo(1));
            Assert.That(bodyDuringMerge, Is.Null);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, newSession.Id), Is.Zero);
        }

        Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);
        _ = registry.RecordTransaction(transactionPeer, tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(oldSession.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, newSession.Id), Is.Zero);
        }
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    public enum EndedCellsRemoval
    {
        Expiry,
        Strip
    }

    [TestCase(EndedCellsRemoval.Expiry)]
    [TestCase(EndedCellsRemoval.Strip)]
    public void registry_should_keep_cells_of_a_later_session_after_the_ended_session_cells_are_gone(EndedCellsRemoval removal)
    {
        const int blobCount = 1;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        BlobCellMask otherMask = BlobCellMask.FromIndices([77]);
        byte[][] cells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, cellMask, blobCount);
        byte[][] otherCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, otherMask, blobCount);
        byte[][] endedInvalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        byte[][] laterInvalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 1);
        int sourceBytes = blobCount * CkzgLib.Ckzg.BytesPerCell;
        ManualTimerFactory timerFactory = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ITimestamper timestamper = Substitute.For<ITimestamper>();
        timestamper.UtcNowOffset.Returns(_ => now);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry(timerFactory, timestamper);
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer otherCellPeer = new(TestItem.PublicKeyD);
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer thirdSession = new(TestItem.PublicKeyA);
        SubmitWithCellProofCheck();
        int merges = 0;
        _transactionPool.MergeBlobCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>()).Returns(_ =>
        {
            if (++merges == 1)
            {
                // The cell source's session ends while its cells are merged, and the same node reconnects.
                registry.AddPeer(newSession);
            }

            return BlobCellMergeResult.TransactionUnavailable;
        });
        registry.AddPeer(transactionPeer);
        registry.AddPeer(otherCellPeer);
        registry.AddPeer(oldSession);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(oldSession, tx.Hash!, cellMask, endedInvalidCells), Is.True);
            Assert.That(registry.RecordCells(otherCellPeer, tx.Hash!, otherMask, otherCells), Is.True);
            Assert.That(registry.TryApplyRecordedCells(tx.Hash!), Is.False);
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.EqualTo(1));
        }

        TestSparseBlobPeer laterSession;
        if (removal == EndedCellsRemoval.Expiry)
        {
            // No body arrives and the cells expire.
            now += TimeSpan.FromSeconds(16);
            timerFactory.Timer.Fire();
            laterSession = newSession;
        }
        else
        {
            // The new session ends while no submission uses the cells, so the ended session's cells are stripped.
            registry.RemovePeer(newSession);
            registry.AddPeer(thirdSession);
            laterSession = thirdSession;
        }

        BlobCellMask failedMask = removal == EndedCellsRemoval.Expiry ? cellMask : cellMask | otherMask;
        using (Assert.EnterMultipleScope())
        {
            // Once the ended session's cells are gone, nothing records that its session ended.
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, oldSession.Id), Is.Zero);
            Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(removal == EndedCellsRemoval.Expiry ? 0 : sourceBytes));

            // The later session sends wrong cells, and their first check with a body from another peer fails.
            Assert.That(registry.RecordCells(laterSession, tx.Hash!, cellMask, laterInvalidCells), Is.True);
            Assert.That(registry.RecordAnnouncement(transactionPeer, tx.Hash!, BlobCellMask.Full), Is.True);
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);

            // The later session's cells are kept for attribution, and so is the body.
            Assert.That(GetPeerEarlyCellBytes(registry, laterSession.Id), Is.EqualTo(sourceBytes));
            Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(failedMask.Count * sourceBytes));
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);
            Assert.That(transactionPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, failedMask) }));
        }

        Assert.That(registry.RecordCells(
            transactionPeer,
            tx.Hash!,
            failedMask,
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, failedMask, blobCount)), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(laterSession.Disconnects, Has.Count.EqualTo(1));
            Assert.That(oldSession.Disconnects, Is.Empty);
            Assert.That(otherCellPeer.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, laterSession.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, laterSession.Id), Is.Zero);
        }
    }

    public enum LaterCellsArrival
    {
        CellsMessage,
        AttachedToBody
    }

    [TestCase(LaterCellsArrival.CellsMessage)]
    [TestCase(LaterCellsArrival.AttachedToBody)]
    public void registry_should_drop_ended_session_cells_before_a_later_session_under_its_key_adds_cells(LaterCellsArrival arrival)
    {
        const int blobCount = 1;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask endedMask = BlobCellMask.FromIndices([4]);
        BlobCellMask laterMask = BlobCellMask.FromIndices([9]);
        BlobCellMask otherMask = BlobCellMask.FromIndices([77]);
        BlobCellMask failedMask = laterMask | otherMask;
        byte[][] endedInvalidCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, endedMask, blobCount), cellIndex: 0, byteIndex: 0);
        byte[][] laterCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, laterMask, blobCount);
        byte[][] otherInvalidCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, otherMask, blobCount), cellIndex: 0, byteIndex: 0);
        int sourceBytes = blobCount * CkzgLib.Ckzg.BytesPerCell;
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer otherCellPeer = new(TestItem.PublicKeyD);
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyA);
        SubmitWithCellProofCheck();
        int merges = 0;
        _transactionPool.MergeBlobCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>()).Returns(_ =>
        {
            if (++merges == 1)
            {
                // The cell source's session ends while its cells are merged, and the same node reconnects.
                registry.AddPeer(newSession);
            }

            return BlobCellMergeResult.TransactionUnavailable;
        });
        AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, transactionPeer);
        registry.AddPeer(otherCellPeer);
        registry.AddPeer(oldSession);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(oldSession, tx.Hash!, endedMask, endedInvalidCells), Is.True);
            Assert.That(registry.RecordCells(otherCellPeer, tx.Hash!, otherMask, otherInvalidCells), Is.True);
            Assert.That(registry.TryApplyRecordedCells(tx.Hash!), Is.False);
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.EqualTo(1));
        }

        // The new session adds valid cells for another column: the ended session's cells under the same key are
        // dropped first instead of being combined with them into one source.
        TestSparseBlobPeer bodyPeer;
        if (arrival == LaterCellsArrival.CellsMessage)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(registry.RecordCells(newSession, tx.Hash!, laterMask, laterCells), Is.True);
                Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.Zero);
                Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.EqualTo(sourceBytes));
                Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(2 * sourceBytes));
            }

            bodyPeer = transactionPeer;
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
        }
        else
        {
            MempoolTransaction bodyWithCells = BuildElidedBlobTransaction(tx);
            bodyWithCells = bodyWithCells with
            {
                NetworkWrapper = bodyWithCells.NetworkWrapper! with { CellMask = laterMask, Cells = laterCells }
            };
            bodyPeer = newSession;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(registry.RecordAnnouncement(newSession, tx.Hash!, BlobCellMask.Full), Is.True);
                Assert.That(registry.RecordTransaction(newSession, bodyWithCells), Is.Null);
            }
        }

        // The first check with the body fails on the other source's cells; the new session's cells are kept with them.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.EqualTo(sourceBytes));
            Assert.That(GetPeerEarlyCellBytes(registry, otherCellPeer.Id), Is.EqualTo(sourceBytes));
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);
            Assert.That(bodyPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, failedMask) }));
        }

        Assert.That(registry.RecordCells(
            bodyPeer,
            tx.Hash!,
            failedMask,
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, failedMask, blobCount)), Is.True);

        // The new session is not blamed for the ended session's cells.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(otherCellPeer.Disconnects, Has.Count.EqualTo(1));
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(oldSession.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, otherCellPeer.Id), Is.Zero);
            // As the body peer, the new session announced the transaction, and that announcement is retained after admission.
            Assert.That(
                GetPeerTrackedHashCount(registry, newSession.Id),
                Is.EqualTo(arrival == LaterCellsArrival.AttachedToBody ? 1 : 0));
        }
    }

    [Test]
    public void registry_should_drop_cells_of_several_sessions_that_ended_during_the_failed_check()
    {
        const int blobCount = 1;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask firstEndedMask = BlobCellMask.FromIndices([4]);
        BlobCellMask secondEndedMask = BlobCellMask.FromIndices([9]);
        BlobCellMask keptMask = BlobCellMask.FromIndices([77]);
        BlobCellMask cellMask = firstEndedMask | secondEndedMask | keptMask;
        byte[][] firstEndedCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, firstEndedMask, blobCount), cellIndex: 0, byteIndex: 0);
        byte[][] secondEndedCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, secondEndedMask, blobCount), cellIndex: 0, byteIndex: 0);
        byte[][] keptInvalidCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, keptMask, blobCount), cellIndex: 0, byteIndex: 0);
        int sourceBytes = blobCount * CkzgLib.Ckzg.BytesPerCell;
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer keptCellPeer = new(TestItem.PublicKeyE);
        TestSparseBlobPeer firstOldSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer firstNewSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer secondOldSession = new(TestItem.PublicKeyD);
        TestSparseBlobPeer secondNewSession = new(TestItem.PublicKeyD);
        int submissions = 0;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(call =>
        {
            if (++submissions == 1)
            {
                // Two cell sources' sessions end while the pool checks the first tuple, and both nodes reconnect.
                registry.AddPeer(firstNewSession);
                registry.AddPeer(secondNewSession);
            }

            return IsValidSparseTuple(call.Arg<MempoolTransaction>()) ? AcceptTxResult.Accepted : AcceptTxResult.InvalidBlobProofs;
        });
        AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, transactionPeer);
        registry.AddPeer(keptCellPeer);
        registry.AddPeer(firstOldSession);
        registry.AddPeer(secondOldSession);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(firstOldSession, tx.Hash!, firstEndedMask, firstEndedCells), Is.True);
            Assert.That(registry.RecordCells(secondOldSession, tx.Hash!, secondEndedMask, secondEndedCells), Is.True);
            Assert.That(registry.RecordCells(keptCellPeer, tx.Hash!, keptMask, keptInvalidCells), Is.True);
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
        }

        // Both ended sessions' cells were released when the failed cells were kept; the other source's cells were kept.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(submissions, Is.EqualTo(1));
            Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(sourceBytes));
            Assert.That(GetPeerEarlyCellBytes(registry, keptCellPeer.Id), Is.EqualTo(sourceBytes));
            Assert.That(GetPeerEarlyCellBytes(registry, firstNewSession.Id), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, secondNewSession.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, firstNewSession.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, secondNewSession.Id), Is.Zero);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);
            Assert.That(transactionPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
        }

        Assert.That(registry.RecordCells(
            transactionPeer,
            tx.Hash!,
            cellMask,
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, cellMask, blobCount)), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(keptCellPeer.Disconnects, Has.Count.EqualTo(1));
            Assert.That(firstOldSession.Disconnects, Is.Empty);
            Assert.That(firstNewSession.Disconnects, Is.Empty);
            Assert.That(secondOldSession.Disconnects, Is.Empty);
            Assert.That(secondNewSession.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, keptCellPeer.Id), Is.Zero);
        }
    }

    public enum EndedSoleSource
    {
        OnlySource,
        LeftByCleanup
    }

    [TestCase(EndedSoleSource.OnlySource)]
    [TestCase(EndedSoleSource.LeftByCleanup)]
    public void registry_should_not_disconnect_a_body_session_for_cells_of_an_ended_session_under_its_key(EndedSoleSource source)
    {
        const int blobCount = 1;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
        BlobCellMask otherMask = BlobCellMask.FromIndices([77]);
        byte[][] cells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, cellMask, blobCount);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        byte[][] otherCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, otherMask, blobCount);
        int sourceBytes = blobCount * CkzgLib.Ckzg.BytesPerCell;
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyD);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyD);
        TestSparseBlobPeer otherOldSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer otherNewSession = new(TestItem.PublicKeyA);
        SubmitWithCellProofCheck();
        int merges = 0;
        _transactionPool.MergeBlobCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>()).Returns(_ =>
        {
            if (++merges == 1)
            {
                // The cell sources' sessions end while their cells are merged: one node reconnects at once, the other
                // is removed.
                registry.AddPeer(newSession);
                if (source == EndedSoleSource.LeftByCleanup)
                {
                    registry.RemovePeer(otherOldSession);
                }
            }

            return BlobCellMergeResult.TransactionUnavailable;
        });
        registry.AddPeer(transactionPeer);
        registry.AddPeer(oldSession);
        registry.AddPeer(otherOldSession);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(oldSession, tx.Hash!, cellMask, invalidCells), Is.True);
            if (source == EndedSoleSource.LeftByCleanup)
            {
                Assert.That(registry.RecordCells(otherOldSession, tx.Hash!, otherMask, otherCells), Is.True);
            }

            Assert.That(registry.TryApplyRecordedCells(tx.Hash!), Is.False);
        }

        if (source == EndedSoleSource.LeftByCleanup)
        {
            // The removed node reconnects once the cells are no longer in use: its old session's cells are stripped
            // before the new session is registered, which leaves the ended session under the other key as the only
            // source.
            registry.AddPeer(otherNewSession);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.EqualTo(1));
            Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(sourceBytes));

            // The new session under the only source's key sends the body, and the proof check fails.
            Assert.That(registry.RecordAnnouncement(newSession, tx.Hash!, BlobCellMask.Full), Is.True);
            Assert.That(registry.RecordTransaction(newSession, tx), Is.Null);

            // The body's session did not send the cells, so the failure is ambiguous: nothing of the ended session
            // is kept and nobody is disconnected.
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(oldSession.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
        }

        // A valid tuple from another peer is admitted.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(otherNewSession.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
        }
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_not_disconnect_an_ended_body_session_for_cells_of_the_session_now_registered_under_its_key()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        MempoolTransaction wrongProofTransaction = BuildElidedBlobTransaction(tx);
        wrongProofTransaction = CorruptSparseBlobProof(wrongProofTransaction, cellMask);
        int cellBytes = cells.Length * CkzgLib.Ckzg.BytesPerCell;
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyC);
        int submissions = 0;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(call =>
        {
            switch (++submissions)
            {
                case 1:
                    // The session that sent the body and the cells ends while the pool checks them, the same node
                    // reconnects, and the pool asks for the tuple again later.
                    registry.AddPeer(newSession);
                    return AcceptTxResult.AlreadyKnown;
                case 2:
                    return AcceptTxResult.AlreadyKnown;
                default:
                    return IsValidSparseTuple(call.Arg<MempoolTransaction>()) ? AcceptTxResult.Accepted : AcceptTxResult.InvalidBlobProofs;
            }
        });
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, oldSession, otherPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(oldSession, tx.Hash!, cellMask, cells), Is.True);
            Assert.That(registry.RecordTransaction(oldSession, wrongProofTransaction), Is.Null);
            Assert.That(submissions, Is.EqualTo(2));
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.EqualTo(1));
        }

        // The new session sends its own cells, which replace the ended session's; the old session's body is still
        // held, and the proof check of the two fails.
        Assert.That(registry.RecordCells(newSession, tx.Hash!, cellMask, cells), Is.True);

        // The same key does not make it one session: the failure is ambiguous, the old session's body is released, the
        // new session's cells are kept for attribution, and neither session is disconnected.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(submissions, Is.EqualTo(3));
            Assert.That(oldSession.Disconnects, Is.Empty);
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(GetAmbiguousValidationFailures(registry, tx.Hash!), Is.EqualTo(1));
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.EqualTo(cellBytes));
            Assert.That(otherPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
        }

        // A valid tuple from another peer is admitted, and the new session's kept cells match the verified ones.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(otherPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(otherPeer, tx.Hash!, cellMask, cells), Is.True);
            Assert.That(submissions, Is.EqualTo(4));
            Assert.That(oldSession.Disconnects, Is.Empty);
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(otherPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
        }
    }

    public enum WrongShapeSource
    {
        EndedSession,
        CurrentSession
    }

    [TestCase(WrongShapeSource.EndedSession)]
    [TestCase(WrongShapeSource.CurrentSession)]
    public void registry_should_disconnect_for_wrong_shaped_cells_only_the_session_that_sent_them(WrongShapeSource source)
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);

        // Cells for two blobs of a one-blob transaction.
        byte[][] wrongShapeCells = [cells[0], cells[0]];
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyD);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyD);
        SubmitWithCellProofCheck();
        _transactionPool.MergeBlobCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>()).Returns(_ =>
        {
            // The cell source's session ends while its cells are merged, and the same node reconnects.
            registry.AddPeer(newSession);
            return BlobCellMergeResult.TransactionUnavailable;
        });
        registry.AddPeer(oldSession);

        Assert.That(registry.RecordCells(oldSession, tx.Hash!, cellMask, wrongShapeCells), Is.True);
        if (source == WrongShapeSource.EndedSession)
        {
            Assert.That(registry.TryApplyRecordedCells(tx.Hash!), Is.False);
        }

        AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, transactionPeer);
        Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);

        // The wrong-shaped cells are discarded and requested again; only the session that sent them is disconnected.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(oldSession.Disconnects, Has.Count.EqualTo(source == WrongShapeSource.CurrentSession ? 1 : 0));
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(transactionPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, oldSession.Id), Is.Zero);
        }
        _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_release_failed_cells_whole_when_preparing_their_accounting_fails()
    {
        const int blobCount = 1;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask firstEndedMask = BlobCellMask.FromIndices([4]);
        BlobCellMask secondEndedMask = BlobCellMask.FromIndices([9]);
        BlobCellMask keptMask = BlobCellMask.FromIndices([77]);
        byte[][] firstEndedCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, firstEndedMask, blobCount), cellIndex: 0, byteIndex: 0);
        byte[][] secondEndedCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, secondEndedMask, blobCount);
        byte[][] keptCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, keptMask, blobCount);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        FaultingPublicKey firstOldKey = new(TestItem.PublicKeyA);
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer keptCellPeer = new(TestItem.PublicKeyE);
        TestSparseBlobPeer firstOldSession = new(firstOldKey);
        TestSparseBlobPeer firstNewSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer secondOldSession = new(TestItem.PublicKeyD);
        TestSparseBlobPeer secondNewSession = new(TestItem.PublicKeyD);
        int submissions = 0;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(call =>
        {
            if (++submissions == 1)
            {
                // Two cell sources' sessions end while the pool checks the first tuple, and both nodes reconnect.
                registry.AddPeer(firstNewSession);
                registry.AddPeer(secondNewSession);

                // A local error interrupts the next hash of the first ended source's key: preparing the accounting
                // of the cells that remain.
                firstOldKey.FailOnHash(1);
            }

            return IsValidSparseTuple(call.Arg<MempoolTransaction>()) ? AcceptTxResult.Accepted : AcceptTxResult.InvalidBlobProofs;
        });
        AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, transactionPeer);
        registry.AddPeer(keptCellPeer);
        registry.AddPeer(firstOldSession);
        registry.AddPeer(secondOldSession);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(firstOldSession, tx.Hash!, firstEndedMask, firstEndedCells), Is.True);
            Assert.That(registry.RecordCells(secondOldSession, tx.Hash!, secondEndedMask, secondEndedCells), Is.True);
            Assert.That(registry.RecordCells(keptCellPeer, tx.Hash!, keptMask, keptCells), Is.True);
        }

        AcceptTxResult? result = AcceptTxResult.Invalid;
        Assert.That(() => result = registry.RecordTransaction(transactionPeer, tx), Throws.Nothing);

        // The failed cells were released whole, nothing was kept, and the failed check ended as usual.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstOldKey.Failed, Is.True);
            Assert.That(result, Is.Null);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, keptCellPeer.Id), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, firstNewSession.Id), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, secondNewSession.Id), Is.Zero);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
        }

        registry.Clear(tx.Hash!);
        Assert.That(IsTracked(registry, tx.Hash!), Is.False);
    }

    [TestCase(LaterCellsArrival.CellsMessage)]
    [TestCase(LaterCellsArrival.AttachedToBody)]
    public void registry_should_keep_the_ended_session_record_with_its_cells_when_a_record_is_interrupted(LaterCellsArrival arrival)
    {
        const int blobCount = 1;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask endedMask = BlobCellMask.FromIndices([4]);
        BlobCellMask laterMask = BlobCellMask.FromIndices([9, 10]);
        BlobCellMask otherMask = BlobCellMask.FromIndices([77]);
        byte[][] endedCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, endedMask, blobCount), cellIndex: 0, byteIndex: 0);
        byte[][] laterCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, laterMask, blobCount);
        byte[][] otherCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, otherMask, blobCount);
        int sourceBytes = blobCount * CkzgLib.Ckzg.BytesPerCell;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool failClock = false;
        ITimestamper timestamper = Substitute.For<ITimestamper>();
        timestamper.UtcNowOffset.Returns(_ =>
        {
            if (failClock)
            {
                failClock = false;
                throw new InvalidOperationException("Clock failed.");
            }

            return now;
        });
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry(timestamper: timestamper);
        TestSparseBlobPeer otherCellPeer = new(TestItem.PublicKeyD);
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyA);
        SubmitWithCellProofCheck();
        int merges = 0;
        _transactionPool.MergeBlobCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>()).Returns(_ =>
        {
            if (++merges == 1)
            {
                // The cell source's session ends while its cells are merged, and the same node reconnects.
                registry.AddPeer(newSession);
            }

            return BlobCellMergeResult.TransactionUnavailable;
        });
        registry.AddPeer(otherCellPeer);
        registry.AddPeer(oldSession);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(oldSession, tx.Hash!, endedMask, endedCells), Is.True);
            Assert.That(registry.RecordCells(otherCellPeer, tx.Hash!, otherMask, otherCells), Is.True);
            Assert.That(registry.TryApplyRecordedCells(tx.Hash!), Is.False);
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.EqualTo(1));
        }

        MempoolTransaction bodyWithCells = BuildElidedBlobTransaction(tx);
        bodyWithCells = bodyWithCells with
        {
            NetworkWrapper = bodyWithCells.NetworkWrapper! with { CellMask = laterMask, Cells = laterCells }
        };
        Action addLaterCells = arrival == LaterCellsArrival.CellsMessage
            ? () => registry.RecordCells(newSession, tx.Hash!, laterMask, laterCells)
            : () => registry.RecordTransaction(newSession, bodyWithCells);

        // A local error interrupts the new session's record: the ended session's cells and their record stay
        // together.
        failClock = true;
        Assert.That(() => addLaterCells(), Throws.InvalidOperationException);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failClock, Is.False);
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.EqualTo(1));
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.EqualTo(sourceBytes));
            Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(2 * sourceBytes));
        }

        // The same record succeeds afterwards and replaces the ended session's cells with the new session's.
        Assert.That(() => addLaterCells(), Throws.Nothing);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.Zero);
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(oldSession.Disconnects, Is.Empty);
            if (arrival == LaterCellsArrival.CellsMessage)
            {
                Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.EqualTo(2 * sourceBytes));
                Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(3 * sourceBytes));
            }
            else
            {
                // The body and the cells now verify, so the tuple was admitted and its cells released.
                Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
                Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            }
        }
    }

    [TestCase(10, true)]
    [TestCase(30, false)]
    public void registry_should_keep_the_ended_session_record_with_its_cells_when_a_cell_deadline_overflows(
        int secondsBeforeLimit,
        bool submitted)
    {
        const int blobCount = 1;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask endedMask = BlobCellMask.FromIndices([4]);
        BlobCellMask laterMask = BlobCellMask.FromIndices([9, 10]);
        BlobCellMask otherMask = BlobCellMask.FromIndices([77]);
        byte[][] endedCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, endedMask, blobCount), cellIndex: 0, byteIndex: 0);
        byte[][] laterCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, laterMask, blobCount);
        byte[][] otherCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, otherMask, blobCount);
        int sourceBytes = blobCount * CkzgLib.Ckzg.BytesPerCell;
        DateTimeOffset start = DateTimeOffset.UtcNow;
        DateTimeOffset now = start;
        ITimestamper timestamper = Substitute.For<ITimestamper>();
        timestamper.UtcNowOffset.Returns(_ => now);
        // No maintenance runs, so the state is not expired while the clock is near its limit.
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry(new ManualTimerFactory(), timestamper);
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer otherCellPeer = new(TestItem.PublicKeyD);
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyA);
        SubmitWithCellProofCheck();
        int merges = 0;
        _transactionPool.MergeBlobCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>()).Returns(_ =>
        {
            if (++merges == 1)
            {
                // The cell source's session ends while its cells are merged, and the same node reconnects.
                registry.AddPeer(newSession);
            }

            return BlobCellMergeResult.TransactionUnavailable;
        });
        registry.AddPeer(transactionPeer);
        registry.AddPeer(otherCellPeer);
        registry.AddPeer(oldSession);

        if (submitted)
        {
            // An admitted transaction keeps its state for cells merged after admission, and its deadline stays fixed.
            using (Assert.EnterMultipleScope())
            {
                Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
                Assert.That(
                    registry.RecordCells(transactionPeer, tx.Hash!, otherMask, otherCells),
                    Is.True);
                Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
                Assert.That(IsTracked(registry, tx.Hash!), Is.True);
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(oldSession, tx.Hash!, endedMask, endedCells), Is.True);
            Assert.That(registry.RecordCells(otherCellPeer, tx.Hash!, otherMask, otherCells), Is.True);
            Assert.That(registry.TryApplyRecordedCells(tx.Hash!), Is.False);
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.EqualTo(1));
        }

        // Near the largest time, only the 15-second cell deadline (10 s before the limit, for an admitted state whose
        // deadline does not slide) or only the one-minute state deadline (30 s before it) cannot be computed: the ended
        // session's cells and their record stay together.
        now = DateTimeOffset.MaxValue - TimeSpan.FromSeconds(secondsBeforeLimit);
        Assert.That(
            () => registry.RecordCells(newSession, tx.Hash!, laterMask, laterCells),
            Throws.TypeOf<ArgumentOutOfRangeException>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.EqualTo(1));
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.EqualTo(sourceBytes));
            Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(2 * sourceBytes));
        }

        // The same record succeeds at an ordinary time and replaces the ended session's cells with the new session's.
        now = start;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(newSession, tx.Hash!, laterMask, laterCells), Is.True);
            Assert.That(GetEndedCellSourceCount(registry, tx.Hash!), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.EqualTo(2 * sourceBytes));
            Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(3 * sourceBytes));
        }
    }

    public enum KeptCellSessionEnd
    {
        ReplacedWhileKept,
        ReplacedDuringPassingCheck
    }

    [TestCase(KeptCellSessionEnd.ReplacedWhileKept)]
    [TestCase(KeptCellSessionEnd.ReplacedDuringPassingCheck)]
    public void registry_should_not_blame_a_new_session_for_kept_cells_of_the_old_one(KeptCellSessionEnd sessionEnd)
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyA);
        int submissions = 0;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(call =>
        {
            if (++submissions == 2 && sessionEnd == KeptCellSessionEnd.ReplacedDuringPassingCheck)
            {
                registry.AddPeer(newSession);
            }

            return IsValidSparseTuple(call.Arg<MempoolTransaction>()) ? AcceptTxResult.Accepted : AcceptTxResult.InvalidBlobProofs;
        });
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer, oldSession);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(oldSession, tx.Hash!, cellMask, invalidCells), Is.True);
            Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(cells.Length * CkzgLib.Ckzg.BytesPerCell));
        }

        if (sessionEnd == KeptCellSessionEnd.ReplacedWhileKept)
        {
            registry.AddPeer(newSession);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
                Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.Zero);
            }
        }

        Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(submissions, Is.EqualTo(2));
            Assert.That(oldSession.Disconnects, Is.Empty);
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.Zero);
        }
    }

    [Test]
    public void registry_should_finish_an_interrupted_cleanup_before_registering_a_later_session_under_its_key()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        int cellBytes = cells.Length * CkzgLib.Ckzg.BytesPerCell;
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyA);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyA);
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer);
        registry.AddPeer(oldSession);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(oldSession, tx.Hash!, cellMask, invalidCells), Is.True);
            Assert.That(GetPeerEarlyCellBytes(registry, oldSession.Id), Is.EqualTo(cellBytes));
        }

        // A local error interrupts the old session's cleanup after it was unregistered and before its kept cells were
        // stripped.
        transactionPeer.ReadingId = static () => throw new InvalidOperationException("Cleanup interrupted.");
        try
        {
            Assert.That(() => registry.RemovePeer(oldSession), Throws.InvalidOperationException);
        }
        finally
        {
            transactionPeer.ReadingId = null;
        }

        registry.AddPeer(newSession);

        using (Assert.EnterMultipleScope())
        {
            // The cleanup was finished before the new session was registered.
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, newSession.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, newSession.Id), Is.Zero);

            // Verified cells then blame neither session for the old session's cells.
            Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);
            Assert.That(newSession.Disconnects, Is.Empty);
            Assert.That(oldSession.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
        }
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_refund_a_body_once_when_its_peer_cleanup_is_interrupted()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out _, out _);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer oldSession = new(TestItem.PublicKeyC);
        TestSparseBlobPeer newSession = new(TestItem.PublicKeyC);
        registry.AddPeer(oldSession);

        Assert.That(registry.RecordTransaction(oldSession, tx), Is.Null);
        long bodyBytes = GetTrackedTransactionBytes(registry);
        Assert.That(bodyBytes, Is.Positive);

        // A local error interrupts the release of the body: the fourth read of the session's key, which the
        // release makes to find the key's usage.
        int reads = 0;
        bool interrupted = false;
        oldSession.ReadingId = () =>
        {
            if (++reads == 4)
            {
                interrupted = true;
                throw new InvalidOperationException("Cleanup interrupted.");
            }
        };
        try
        {
            Assert.That(() => registry.RemovePeer(oldSession), Throws.InvalidOperationException);
        }
        finally
        {
            oldSession.ReadingId = null;
        }

        // The body is still fully charged, so the cleanup that registering the next session finishes refunds it once.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(interrupted, Is.True);
            Assert.That(GetTrackedTransactionBytes(registry), Is.EqualTo(bodyBytes));
            Assert.That(GetPeerTransactionBytes(registry, oldSession.Id), Is.EqualTo(bodyBytes));
        }

        registry.AddPeer(newSession);
        registry.Clear(tx.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(GetPeerTransactionBytes(registry, newSession.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, newSession.Id), Is.Zero);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
        }
    }

    public enum InterruptedPeerCleanup
    {
        Removal,
        Replacement,
        BodyPeerRemoval
    }

    [TestCase(InterruptedPeerCleanup.Removal)]
    [TestCase(InterruptedPeerCleanup.Replacement)]
    [TestCase(InterruptedPeerCleanup.BodyPeerRemoval)]
    public void registry_should_dispatch_requests_owed_before_a_peer_cleanup_is_interrupted(InterruptedPeerCleanup cleanup)
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells, out byte[][] fullCells);
        BlobCellMask otherMask = BlobCellMask.FromIndices([77]);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        FaultingPublicKey alternateKey = new(TestItem.PublicKeyE);
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer removedPeer = new(TestItem.PublicKeyD);
        TestSparseBlobPeer replacementPeer = new(TestItem.PublicKeyD);
        TestSparseBlobPeer alternatePeer = new(alternateKey);
        Action interruptedCleanup;
        if (cleanup == InterruptedPeerCleanup.BodyPeerRemoval)
        {
            // The body peer also sent cells and another peer sent the rest; the tuple waits for the pool.
            _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.AlreadyKnown);
            byte[][] otherCells = BlobCellsHelper.SelectFlattenedCells(
                fullCells, BlobCellMask.Full, otherMask, tx.BlobVersionedHashes!.Length);
            AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, alternatePeer);
            registry.AddPeer(transactionPeer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);
                Assert.That(registry.RecordCells(alternatePeer, tx.Hash!, otherMask, otherCells), Is.True);
                Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
                Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);
            }

            // Removing the body peer releases the body and chooses the other cell source for a new one; a local
            // error then interrupts the accounting of the cells left after the body peer's are stripped.
            alternateKey.FailOnHash(2);
            interruptedCleanup = () => registry.RemovePeer(transactionPeer);
        }
        else
        {
            // The removed peer has an unanswered request, and another peer announced the same cells since.
            AddAnnouncingPeers(registry, tx.Hash!, cellMask, removedPeer);
            registry.AddPeer(transactionPeer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
                Assert.That(registry.TryRequestCells(tx.Hash!, cellMask, TestItem.PublicKeyF), Is.True);
                Assert.That(removedPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
            }

            AddAnnouncingPeers(registry, tx.Hash!, cellMask, alternatePeer);

            // A local error interrupts the cleanup after it released the unanswered request.
            bool failRead = true;
            transactionPeer.ReadingId = () =>
            {
                if (failRead)
                {
                    failRead = false;
                    throw new InvalidOperationException("Cleanup interrupted.");
                }
            };
            interruptedCleanup = cleanup == InterruptedPeerCleanup.Removal
                ? () => registry.RemovePeer(removedPeer)
                : () => registry.AddPeer(replacementPeer);
        }

        Assert.That(() => interruptedCleanup(), Throws.InvalidOperationException);
        transactionPeer.ReadingId = null;

        // The requests owed before the error were still sent.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetCachedPeerCount(registry), Is.EqualTo(GetRegisteredPeerCount(registry)));
            if (cleanup == InterruptedPeerCleanup.BodyPeerRemoval)
            {
                // The body was released, so a new one is owed; the body peer's cells were not stripped yet, so their
                // columns are not requested.
                Assert.That(alternateKey.Failed, Is.True);
                Assert.That(alternatePeer.TransactionRequests, Is.EqualTo(new[] { tx.Hash! }));
                Assert.That(alternatePeer.CellRequests, Is.Empty);
            }
            else
            {
                Assert.That(alternatePeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
                Assert.That(removedPeer.CellRequests, Has.Count.EqualTo(1));
                Assert.That(registry.RecordAnnouncement(replacementPeer, tx.Hash!, cellMask), Is.False);
            }
        }

        if (cleanup == InterruptedPeerCleanup.BodyPeerRemoval)
        {
            // The body peer's next session registers: the body peer's cells are stripped now, and only then requested.
            registry.AddPeer(new TestSparseBlobPeer(TestItem.PublicKeyC));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(alternatePeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
                Assert.That(alternatePeer.TransactionRequests, Is.EqualTo(new[] { tx.Hash! }));
            }
        }

        if (cleanup == InterruptedPeerCleanup.Replacement)
        {
            // The replacement was not registered; registering it again succeeds.
            registry.AddPeer(replacementPeer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(registry.RecordAnnouncement(replacementPeer, tx.Hash!, cellMask), Is.True);
                Assert.That(GetCachedPeerCount(registry), Is.EqualTo(GetRegisteredPeerCount(registry)));
            }
        }
    }

    [Test]
    public void registry_should_complete_admission_when_disconnecting_a_differing_source_throws()
    {
        const int blobCount = 2;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask firstMask = BlobCellMask.FromIndices([4]);
        BlobCellMask secondMask = BlobCellMask.FromIndices([77]);
        BlobCellMask cellMask = firstMask | secondMask;
        byte[][] invalidFirstCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, firstMask, blobCount), cellIndex: 0, byteIndex: 0);
        byte[][] invalidSecondCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, secondMask, blobCount), cellIndex: 1, byteIndex: 0);
        byte[][] cells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, cellMask, blobCount);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer throwingCellPeer = new(TestItem.PublicKeyA);
        TestSparseBlobPeer otherCellPeer = new(TestItem.PublicKeyD);
        int disconnectAttempts = 0;
        throwingCellPeer.Disconnecting = () =>
        {
            disconnectAttempts++;
            throw new InvalidOperationException("Disconnect failed.");
        };
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, transactionPeer);
        AddAnnouncingPeers(registry, tx.Hash!, firstMask, throwingCellPeer);
        AddAnnouncingPeers(registry, tx.Hash!, secondMask, otherCellPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(throwingCellPeer, tx.Hash!, firstMask, invalidFirstCells), Is.True);
            Assert.That(registry.RecordCells(otherCellPeer, tx.Hash!, secondMask, invalidSecondCells), Is.True);
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
        }

        // The response that completes the admission must not fail for another peer's disconnect.
        bool recorded = false;
        Assert.That(() => recorded = registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Throws.Nothing);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded, Is.True);
            Assert.That(disconnectAttempts, Is.EqualTo(1));
            Assert.That(otherCellPeer.Disconnects, Has.Count.EqualTo(1));
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            // The source whose disconnect threw is still removed from the registry.
            Assert.That(registry.RecordAnnouncement(throwingCellPeer, tx.Hash!, firstMask), Is.False);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, throwingCellPeer.Id), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, otherCellPeer.Id), Is.Zero);
        }
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [TestCase(14, true)]
    [TestCase(16, false)]
    public void registry_should_compare_kept_cells_only_before_their_deadline(int secondsAfterFailure, bool expectDisconnect)
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ITimestamper timestamper = Substitute.For<ITimestamper>();
        timestamper.UtcNowOffset.Returns(_ => now);
        // The maintenance timer never fires, so only the deadline check at admission can drop the kept cells.
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry(new ManualTimerFactory(), timestamper);
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer, cellPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, cellMask, invalidCells), Is.True);
        }

        now += TimeSpan.FromSeconds(secondsAfterFailure);
        Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cellPeer.Disconnects, Has.Count.EqualTo(expectDisconnect ? 1 : 0));
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, cellPeer.Id), Is.Zero);
        }
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_ask_transaction_peer_first_on_the_retry_for_failed_cells()
    {
        const int blobCount = 1;
        MempoolTransaction tx = BuildSparseBlobTransaction(blobCount, out byte[][] fullCells);
        BlobCellMask wrongMask = BlobCellMask.FromIndices([4]);
        BlobCellMask transactionPeerMask = BlobCellMask.FromIndices([77]);
        BlobCellMask cellMask = wrongMask | transactionPeerMask;
        byte[][] invalidCells = CopyWithCorruptedCell(
            BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, wrongMask, blobCount), cellIndex: 0, byteIndex: 0);
        byte[][] transactionPeerCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, transactionPeerMask, blobCount);
        byte[][] cells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, cellMask, blobCount);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyD);
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, transactionPeer, otherPeer);
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, cellPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, wrongMask, invalidCells), Is.True);
            Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, transactionPeerMask, transactionPeerCells), Is.True);
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
        }

        // The body peer sent the last failed cells, so the retry names it as the last resort: only the preference
        // for the body peer on this retry makes it the first choice over the other announcers.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactionPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
            Assert.That(cellPeer.CellRequests, Is.Empty);
            Assert.That(otherPeer.CellRequests, Is.Empty);
            Assert.That(transactionPeer.TransactionRequests, Is.Empty);
        }

        Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cellPeer.Disconnects, Has.Count.EqualTo(1));
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(otherPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, transactionPeer.Id), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, cellPeer.Id), Is.Zero);
        }
    }

    [Test]
    public void registry_should_keep_last_resort_selection_for_other_requests_while_failed_cells_are_kept()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        BlobCellMask otherMask = BlobCellMask.FromIndices([77]);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyD);
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, transactionPeer, otherPeer);
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, cellPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, cellMask, invalidCells), Is.True);
            Assert.That(transactionPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
        }

        // The retry ends without cells; the failed cells are still kept.
        registry.OnCellsRequestCompleted(tx.Hash!, cellMask, transactionPeer);

        // An ordinary request that names the body peer as the last resort goes to the other covering announcer.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.TryRequestCells(tx.Hash!, otherMask, transactionPeer.Id), Is.True);
            Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(cells.Length * CkzgLib.Ckzg.BytesPerCell));
            Assert.That(otherPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, otherMask) }));
            Assert.That(transactionPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
        }
    }

    [Test]
    public void registry_should_ask_another_peer_on_the_retry_when_transaction_peer_is_at_capacity()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyD);
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, BlobCellMask.Full, transactionPeer, otherPeer);
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, cellPeer);

        // Full requests for other transactions take the body peer's whole in-flight cell budget.
        const int saturatingRequests = 16;
        for (int i = 0; i < saturatingRequests; i++)
        {
            Hash256 otherHash = Keccak.Compute($"saturating-{i}");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(registry.RecordAnnouncement(transactionPeer, otherHash, BlobCellMask.Full), Is.True);
                Assert.That(registry.TryRequestCells(otherHash, BlobCellMask.Full, TestItem.PublicKeyF), Is.True);
            }
        }

        Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
        Task<bool> failedCheck = Task.Run(() => registry.RecordCells(cellPeer, tx.Hash!, cellMask, invalidCells));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failedCheck.Wait(TimeSpan.FromSeconds(10)), Is.True, "the retry did not finish");
            Assert.That(failedCheck.IsCompletedSuccessfully && failedCheck.Result, Is.True);
            Assert.That(transactionPeer.CellRequests.Where(r => r.Hash == tx.Hash!), Is.Empty);
            Assert.That(transactionPeer.CellRequests, Has.Count.EqualTo(saturatingRequests));
            Assert.That(otherPeer.CellRequests, Is.EqualTo(new[] { (tx.Hash!, cellMask) }));
            Assert.That(cellPeer.CellRequests, Is.Empty);
        }
    }

    public enum UnattributedCellsRelease
    {
        Expiry,
        Clear,
        CellPeerRemoval
    }

    [TestCase(UnattributedCellsRelease.Expiry)]
    [TestCase(UnattributedCellsRelease.Clear)]
    [TestCase(UnattributedCellsRelease.CellPeerRemoval)]
    public void registry_should_release_kept_failed_cells_without_disconnecting(UnattributedCellsRelease release)
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        ManualTimerFactory timerFactory = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ITimestamper timestamper = Substitute.For<ITimestamper>();
        timestamper.UtcNowOffset.Returns(_ => now);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry(timerFactory, timestamper);
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer, cellPeer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, cellMask, invalidCells), Is.True);
            Assert.That(GetEarlyCellsBytes(registry), Is.EqualTo(cells.Length * CkzgLib.Ckzg.BytesPerCell));
            Assert.That(GetPeerEarlyCellBytes(registry, cellPeer.Id), Is.EqualTo(cells.Length * CkzgLib.Ckzg.BytesPerCell));
        }

        switch (release)
        {
            case UnattributedCellsRelease.Expiry:
                // The body peer never answers; the kept cells expire although the body is still held.
                now += TimeSpan.FromSeconds(16);
                timerFactory.Timer.Fire();
                Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);
                break;
            case UnattributedCellsRelease.Clear:
                registry.Clear(tx.Hash!);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(IsTracked(registry, tx.Hash!), Is.False);
                    Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
                }
                break;
            case UnattributedCellsRelease.CellPeerRemoval:
                registry.RemovePeer(cellPeer);
                break;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, cellPeer.Id), Is.Zero);
            Assert.That(cellPeer.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
        }

        if (release == UnattributedCellsRelease.Clear)
        {
            return;
        }

        // Verified cells arriving after the release blame nobody.
        Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cellPeer.Disconnects, Is.Empty);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
        }
    }

    [Test]
    public void registry_should_release_kept_failed_cells_when_ambiguous_failures_drop_the_transaction()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer firstCellPeer = new(TestItem.PublicKeyA);
        TestSparseBlobPeer secondCellPeer = new(TestItem.PublicKeyD);
        TestSparseBlobPeer thirdCellPeer = new(TestItem.PublicKeyE);
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer, firstCellPeer, secondCellPeer, thirdCellPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(firstCellPeer, tx.Hash!, cellMask, CopyWithCorruptedCell(cells, 0, 0)), Is.True);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);

            // A second failed check swaps sources as before.
            Assert.That(registry.RecordCells(secondCellPeer, tx.Hash!, cellMask, CopyWithCorruptedCell(cells, 0, 1)), Is.True);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            Assert.That(IsTracked(registry, tx.Hash!), Is.True);
            Assert.That(secondCellPeer.TransactionRequests, Is.EqualTo(new[] { tx.Hash! }));

            Assert.That(registry.RecordTransaction(secondCellPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(thirdCellPeer, tx.Hash!, cellMask, CopyWithCorruptedCell(cells, 0, 2)), Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IsTracked(registry, tx.Hash!), Is.False);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            Assert.That(transactionPeer.Disconnects, Is.Empty);
            Assert.That(firstCellPeer.Disconnects, Is.Empty);
            Assert.That(secondCellPeer.Disconnects, Is.Empty);
            Assert.That(thirdCellPeer.Disconnects, Is.Empty);
            foreach (TestSparseBlobPeer peer in new[] { transactionPeer, firstCellPeer, secondCellPeer, thirdCellPeer })
            {
                Assert.That(GetPeerEarlyCellBytes(registry, peer.Id), Is.Zero);
                Assert.That(GetPeerTrackedHashCount(registry, peer.Id), Is.Zero);
            }
        }
        _transactionPool.Received(3).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_release_kept_failed_cells_when_rejected_record_drops_the_state()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer creator = new(TestItem.PublicKeyE);
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(_ =>
        {
            // The body peer starts closing during the check, so the body is not kept.
            transactionPeer.IsClosing = true;
            return AcceptTxResult.InvalidBlobProofs;
        });
        registry.AddPeer(creator);
        registry.AddPeer(transactionPeer);
        registry.AddPeer(cellPeer);

        // Another thread runs a whole record-and-fail cycle on the state the creator has just added, between the
        // creator's rejected record and its CompleteRecord.
        int closingChecks = 0;
        AcceptTxResult? interleavedTransaction = AcceptTxResult.Invalid;
        bool interleavedCells = false;
        creator.IsClosingHandler = () =>
        {
            if (++closingChecks != 2)
            {
                return false;
            }

            interleavedTransaction = registry.RecordTransaction(transactionPeer, tx);
            interleavedCells = registry.RecordCells(cellPeer, tx.Hash!, cellMask, invalidCells);
            return true;
        };

        bool creatorRecorded = registry.RecordCells(creator, tx.Hash!, cellMask, cells);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(creatorRecorded, Is.False);
            Assert.That(interleavedTransaction, Is.Null);
            Assert.That(interleavedCells, Is.True);
            Assert.That(closingChecks, Is.GreaterThanOrEqualTo(2));
            Assert.That(IsTracked(registry, tx.Hash!), Is.False);
            Assert.That(GetEarlyCellsBytes(registry), Is.Zero);
            Assert.That(GetPeerEarlyCellBytes(registry, cellPeer.Id), Is.Zero);
            Assert.That(GetPeerTrackedHashCount(registry, cellPeer.Id), Is.Zero);
        }
        _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_not_invoke_cell_attribution_disconnect_under_transaction_state_lock()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        byte[][] invalidCells = CopyWithCorruptedCell(cells, cellIndex: 0, byteIndex: 0);
        using SparseBlobPoolPeerRegistry registry = CreateAttributionRegistry();
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellPeer = new(TestItem.PublicKeyA);
        bool? reentrantMutationCompleted = null;
        cellPeer.Disconnecting = () =>
        {
            Task<bool> mutation = Task.Run(() => registry.RecordAnnouncement(transactionPeer, tx.Hash!, cellMask));
            reentrantMutationCompleted = mutation.Wait(TimeSpan.FromSeconds(10));
        };
        SubmitWithCellProofCheck();
        AddAnnouncingPeers(registry, tx.Hash!, cellMask, transactionPeer, cellPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(cellPeer, tx.Hash!, cellMask, invalidCells), Is.True);
            Assert.That(registry.RecordCells(transactionPeer, tx.Hash!, cellMask, cells), Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cellPeer.Disconnects, Has.Count.EqualTo(1));
            Assert.That(reentrantMutationCompleted, Is.True);
        }
    }

    [Test]
    public void registry_should_retry_already_known_tuple_missing_from_blob_pool()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None)
            .Returns(AcceptTxResult.AlreadyKnown, AcceptTxResult.Accepted);
        registry.AddPeer(peer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(peer, tx), Is.Null);
            Assert.That(registry.RecordCells(peer, tx.Hash!, cellMask, cells), Is.True);
        }

        _transactionPool.Received(1).ForgetRejectedBlobTransaction(tx.Hash!);
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_retain_tuple_when_retry_is_concurrently_re_poisoned()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        ManualTimerFactory timerFactory = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ITimestamper timestamper = Substitute.For<ITimestamper>();
        timestamper.UtcNowOffset.Returns(_ => now);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory,
            timestamper: timestamper);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None)
            .Returns(AcceptTxResult.AlreadyKnown, AcceptTxResult.AlreadyKnown, AcceptTxResult.Accepted);
        registry.AddPeer(peer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(peer, tx), Is.Null);
            Assert.That(registry.RecordCells(peer, tx.Hash!, cellMask, cells), Is.True);
        }
        _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
        _transactionPool.Received(2).ForgetRejectedBlobTransaction(tx.Hash!);

        now += TimeSpan.FromSeconds(2);
        timerFactory.Timer.Fire();

        _transactionPool.Received(3).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_keep_sparse_tx_tracked_without_upgrading_sampler_to_full()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        ManualTimerFactory timerFactory = new();
        BlobCustodyTracker custodyTracker = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            custodyTracker,
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        bool submitted = false;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(_ =>
        {
            submitted = true;
            return AcceptTxResult.Accepted;
        });

        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, tx.Hash!, BlobCellMask.Full);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(peer, tx), Is.Null);
            Assert.That(registry.RecordCells(peer, tx.Hash!, cellMask, cells), Is.True);

            Assert.That(submitted, Is.True);
        }
        _transactionPool.TryGetPendingBlobCellMask(tx.Hash!, out Arg.Any<BlobCellMask>())
            .Returns(x =>
            {
                x[1] = cellMask;
                return true;
            });
        timerFactory.Timer.Fire();
        Assert.That(peer.CellRequests, Is.Empty);

        BlobCellMask expandedCustody = cellMask | BlobCellMask.FromIndices([9]);
#pragma warning disable NUnit2045 // The custody update must succeed before checking the resulting cell requests.
        Assert.That(custodyTracker.Update(expandedCustody), Is.True);
#pragma warning restore NUnit2045
        Assert.That(peer.CellRequests, Has.Count.EqualTo(1));
        AssertCustodyRequest(peer.CellRequests[0], tx.Hash!, BlobCellMask.FromIndices([9]));
    }

    [Test]
    public void registry_should_not_expire_submitted_state_after_updated_announcement()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ITimestamper timestamper = Substitute.For<ITimestamper>();
        timestamper.UtcNowOffset.Returns(_ => now);
        ManualTimerFactory timerFactory = new();
        BlobCustodyTracker custodyTracker = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            custodyTracker,
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory,
            timestamper: timestamper);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        _transactionPool.ValidateTxForBlobSampling(tx).Returns(AcceptTxResult.Accepted);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.Accepted);
        _transactionPool.TryGetPendingBlobCellMask(tx.Hash!, out Arg.Any<BlobCellMask>())
            .Returns(call =>
            {
                call[1] = cellMask;
                return true;
            });
        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, tx.Hash!, cellMask);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(peer, tx), Is.Null);
            Assert.That(registry.RecordCells(peer, tx.Hash!, cellMask, cells), Is.True);

            Assert.That(registry.RecordAnnouncement(peer, tx.Hash!, BlobCellMask.Full), Is.True);
        }
        now += TimeSpan.FromMinutes(2);
        timerFactory.Timer.Fire();
        BlobCellMask expandedCustody = cellMask | BlobCellMask.FromIndices([9]);
#pragma warning disable NUnit2045 // The custody update must succeed before checking the resulting cell requests.
        Assert.That(custodyTracker.Update(expandedCustody), Is.True);
#pragma warning restore NUnit2045

        Assert.That(peer.CellRequests, Has.Count.EqualTo(1));
        AssertCustodyRequest(peer.CellRequests[0], tx.Hash!, BlobCellMask.FromIndices([9]));
    }

    [Test]
    public void registry_should_not_downgrade_full_cells_with_later_sampled_cells()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask sampledMask, out byte[][] sampledCells, out byte[][] fullCells);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer fullPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer sampledPeer = new(TestItem.PublicKeyA);
        bool submitted = false;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(_ =>
        {
            submitted = true;
            return AcceptTxResult.Accepted;
        });

        registry.AddPeer(fullPeer);
        registry.AddPeer(sampledPeer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordCells(fullPeer, tx.Hash!, BlobCellMask.Full, fullCells), Is.True);
            Assert.That(registry.RecordCells(sampledPeer, tx.Hash!, sampledMask, sampledCells), Is.True);
            Assert.That(registry.RecordTransaction(sampledPeer, tx), Is.EqualTo(AcceptTxResult.Accepted));

            Assert.That(submitted, Is.True);
        }
        _transactionPool.Received(1).SubmitTx(
            Arg.Is<MempoolTransaction>(submittedTx => HasExpectedSparseCells(submittedTx, tx.Hash!, BlobCellMask.Full, fullCells.Length)),
            TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_not_request_full_cells_after_sampler_submit()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask sampledMask, out byte[][] sampledCells);
        ManualTimerFactory timerFactory = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory);
        TestSparseBlobPeer firstFullPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer secondFullPeer = new(TestItem.PublicKeyD);
        TestSparseBlobPeer sampledPeer = new(TestItem.PublicKeyA);
        bool submitted = false;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(_ =>
        {
            submitted = true;
            return AcceptTxResult.Accepted;
        });

        registry.AddPeer(firstFullPeer);
        registry.AddPeer(secondFullPeer);
        registry.AddPeer(sampledPeer);
        registry.RecordAnnouncement(firstFullPeer, tx.Hash!, BlobCellMask.Full);
        registry.RecordAnnouncement(secondFullPeer, tx.Hash!, BlobCellMask.Full);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(sampledPeer, tx), Is.Null);
            Assert.That(registry.RecordCells(sampledPeer, tx.Hash!, sampledMask, sampledCells), Is.True);
            Assert.That(submitted, Is.True);
        }

        timerFactory.Timer.Fire();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstFullPeer.CellRequests, Is.Empty);
            Assert.That(secondFullPeer.CellRequests, Is.Empty);
        }
    }

    [Test]
    public async Task registry_should_not_submit_same_sparse_tx_twice_when_transaction_and_cells_race()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask sampledMask, out byte[][] sampledCells, out byte[][] fullCells);
        BlobCellMask additionalMask = BlobCellMask.FromIndices([9]);
        byte[][] additionalCells = BlobCellsHelper.SelectFlattenedCells(fullCells, BlobCellMask.Full, additionalMask, tx.BlobVersionedHashes!.Length);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer otherPeer = new(TestItem.PublicKeyD);
        using ManualResetEventSlim submitEntered = new();
        using ManualResetEventSlim releaseSubmit = new();
        int submitCount = 0;
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(_ =>
        {
            Interlocked.Increment(ref submitCount);
            submitEntered.Set();
            if (!releaseSubmit.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting to release sparse tx submit.");
            }

            return AcceptTxResult.Accepted;
        });

        registry.AddPeer(peer);
        registry.AddPeer(otherPeer);
        Assert.That(registry.RecordTransaction(peer, tx), Is.Null);

        Task<bool> firstSubmit = Task.Run(() => registry.RecordCells(peer, tx.Hash!, sampledMask, sampledCells));
#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
        Assert.That(submitEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
#pragma warning restore NUnit2045

        Assert.That(registry.RecordTransaction(peer, tx), Is.Null);
        Assert.That(registry.RecordCells(otherPeer, tx.Hash!, additionalMask, additionalCells), Is.False);
        Assert.That(Volatile.Read(ref submitCount), Is.EqualTo(1));

        releaseSubmit.Set();
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await firstSubmit.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
#pragma warning restore NUnit2045
        Assert.That(Volatile.Read(ref submitCount), Is.EqualTo(1));
    }

    [Test]
    public void registry_should_not_reapply_cells_from_synchronous_pending_callback_during_submission()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask sampledMask, out byte[][] sampledCells);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(call =>
        {
            _transactionPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_transactionPool, new TxEventArgs(call.Arg<MempoolTransaction>().Transaction));
            return AcceptTxResult.Accepted;
        });
        registry.AddPeer(peer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(peer, tx), Is.Null);

            Assert.That(registry.RecordCells(peer, tx.Hash!, sampledMask, sampledCells), Is.True);
        }

        _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
        _transactionPool.DidNotReceive().MergeBlobCells(
            Arg.Any<Hash256>(),
            Arg.Any<BlobCellMask>(),
            Arg.Any<byte[][]>());
    }

    [Test]
    public async Task registry_should_reject_new_cells_while_buffered_cells_are_being_applied()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask sampledMask, out byte[][] sampledCells, out byte[][] fullCells);
        BlobCellMask additionalMask = BlobCellMask.FromIndices([9]);
        byte[][] additionalCells = BlobCellsHelper.SelectFlattenedCells(
            fullCells,
            BlobCellMask.Full,
            additionalMask,
            tx.BlobVersionedHashes!.Length);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer firstPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer secondPeer = new(TestItem.PublicKeyD);
        using ManualResetEventSlim mergeEntered = new();
        using ManualResetEventSlim releaseMerge = new();
        int mergeCount = 0;
        _transactionPool.MergeBlobCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref mergeCount) != 1)
            {
                return BlobCellMergeResult.Accepted;
            }

            mergeEntered.Set();
            if (!releaseMerge.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting to release sparse cell application.");
            }

            return BlobCellMergeResult.InvalidCells;
        });
        registry.AddPeer(firstPeer);
        registry.AddPeer(secondPeer);
        Assert.That(registry.RecordCells(firstPeer, tx.Hash!, sampledMask, sampledCells), Is.True);

        Task<bool> firstApplication = Task.Run(() => registry.TryApplyRecordedCells(tx.Hash!));
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(mergeEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
                Assert.That(registry.RecordCells(secondPeer, tx.Hash!, additionalMask, additionalCells), Is.False);
            }
        }
        finally
        {
            releaseMerge.Set();
        }

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await firstApplication.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
#pragma warning restore NUnit2045
        Assert.That(registry.RecordCells(secondPeer, tx.Hash!, additionalMask, additionalCells), Is.True);
        Assert.That(registry.TryApplyRecordedCells(tx.Hash!), Is.True);
        Assert.That(Volatile.Read(ref mergeCount), Is.EqualTo(2));
    }

    [Test]
    public async Task registry_should_not_attach_transaction_cells_while_buffered_cells_are_being_applied()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask sampledMask, out byte[][] sampledCells, out byte[][] fullCells);
        BlobCellMask additionalMask = BlobCellMask.FromIndices([9]);
        byte[][] additionalCells = BlobCellsHelper.SelectFlattenedCells(
            fullCells,
            BlobCellMask.Full,
            additionalMask,
            tx.BlobVersionedHashes!.Length);
        MempoolTransaction txWithAdditionalCells = BuildElidedBlobTransaction(tx);
        ShardBlobNetworkWrapper wrapper = txWithAdditionalCells.NetworkWrapper!;
        txWithAdditionalCells = txWithAdditionalCells with { NetworkWrapper = wrapper with { CellMask = additionalMask, Cells = additionalCells } };
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance);
        TestSparseBlobPeer firstPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer secondPeer = new(TestItem.PublicKeyD);
        using ManualResetEventSlim mergeEntered = new();
        using ManualResetEventSlim releaseMerge = new();
        int mergeCount = 0;
        _transactionPool.MergeBlobCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>()).Returns(_ =>
        {
            Interlocked.Increment(ref mergeCount);
            mergeEntered.Set();
            if (!releaseMerge.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting to release sparse cell application.");
            }

            return BlobCellMergeResult.Accepted;
        });
        registry.AddPeer(firstPeer);
        registry.AddPeer(secondPeer);
        Assert.That(registry.RecordCells(firstPeer, tx.Hash!, sampledMask, sampledCells), Is.True);

        Task<bool> application = Task.Run(() => registry.TryApplyRecordedCells(tx.Hash!));
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(mergeEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
                Assert.That(registry.RecordTransaction(secondPeer, txWithAdditionalCells), Is.Null);
            }
        }
        finally
        {
            releaseMerge.Set();
        }

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await application.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
#pragma warning restore NUnit2045
        Assert.That(Volatile.Read(ref mergeCount), Is.EqualTo(1));
    }

    [Test]
    public async Task registry_should_submit_transaction_recorded_while_buffered_cells_are_being_applied()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask sampledMask, out byte[][] sampledCells);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        using ManualResetEventSlim mergeEntered = new();
        using ManualResetEventSlim releaseMerge = new();
        _transactionPool.MergeBlobCells(tx.Hash!, Arg.Any<BlobCellMask>(), Arg.Any<byte[][]>()).Returns(_ =>
        {
            mergeEntered.Set();
            if (!releaseMerge.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting to release sparse cell application.");
            }

            return BlobCellMergeResult.TransactionUnavailable;
        });
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.Accepted);
        registry.AddPeer(peer);
        Assert.That(registry.RecordCells(peer, tx.Hash!, sampledMask, sampledCells), Is.True);

        Task<bool> application = Task.Run(() => registry.TryApplyRecordedCells(tx.Hash!));
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(mergeEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
                Assert.That(registry.RecordTransaction(peer, tx), Is.Null);
            }
        }
        finally
        {
            releaseMerge.Set();
        }

        Assert.That(await application.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
    }

    [Test]
    public void registry_should_not_stage_late_transaction_response_after_submission()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask sampledMask, out byte[][] sampledCells);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        _transactionPool.ValidateTxForBlobSampling(tx).Returns(AcceptTxResult.Accepted);
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(AcceptTxResult.Accepted);
        registry.AddPeer(peer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.RecordTransaction(peer, tx), Is.Null);
            Assert.That(registry.RecordCells(peer, tx.Hash!, sampledMask, sampledCells), Is.True);
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
        }

        Assert.That(registry.RecordTransaction(peer, tx), Is.Null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetTrackedTransactionBytes(registry), Is.Zero);
            _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
        }
    }

    [Test]
    public async Task registry_should_defer_clear_until_sparse_transaction_submission_finishes()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask sampledMask, out byte[][] sampledCells);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        using ManualResetEventSlim submitEntered = new();
        using ManualResetEventSlim releaseSubmit = new();
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(_ =>
        {
            submitEntered.Set();
            if (!releaseSubmit.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting to release sparse tx submit.");
            }

            return AcceptTxResult.Accepted;
        });
        registry.AddPeer(peer);
        Assert.That(registry.RecordTransaction(peer, tx), Is.Null);

        Task<bool> submission = Task.Run(() => registry.RecordCells(peer, tx.Hash!, sampledMask, sampledCells));
        Assert.That(submitEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
        try
        {
            registry.Clear(tx.Hash!);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);
        }
        finally
        {
            releaseSubmit.Set();
        }

        Assert.That(await submission.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        _transactionPool.Received(1).RemoveTransaction(tx.Hash!);
        Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
    }

    [Test]
    public async Task registry_should_honor_deferred_clear_when_sparse_transaction_submission_fails()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out BlobCellMask sampledMask, out byte[][] sampledCells);
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero);
        TestSparseBlobPeer transactionPeer = new(TestItem.PublicKeyC);
        TestSparseBlobPeer cellsPeer = new(TestItem.PublicKeyD);
        using ManualResetEventSlim submitEntered = new();
        using ManualResetEventSlim releaseSubmit = new();
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(_ =>
        {
            submitEntered.Set();
            if (!releaseSubmit.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting to release sparse tx submit.");
            }

            return AcceptTxResult.InvalidBlobProofs;
        });
        registry.AddPeer(transactionPeer);
        registry.AddPeer(cellsPeer);
        Assert.That(registry.RecordTransaction(transactionPeer, tx), Is.Null);

        Task<bool> submission = Task.Run(() => registry.RecordCells(cellsPeer, tx.Hash!, sampledMask, sampledCells));
        Assert.That(submitEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
        try
        {
            registry.Clear(tx.Hash!);
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.True);
        }
        finally
        {
            releaseSubmit.Set();
        }

        Assert.That(await submission.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.HasRecordedTransaction(tx.Hash!), Is.False);
            Assert.That(transactionPeer.TransactionRequests, Is.Empty);
            Assert.That(cellsPeer.TransactionRequests, Is.Empty);
        }
    }

    [Test]
    public void registry_should_not_evict_local_full_tx_from_announcement_only_state()
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;
        ManualTimerFactory timerFactory = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        bool fullTxAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = fullTxAvailable ? tx : null!;
                return fullTxAvailable;
            });

        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, tx.Hash!, BlobCellMask.Full);
        fullTxAvailable = true;

        timerFactory.Timer.Fire();

        _transactionPool.DidNotReceive().RemoveTransaction(tx.Hash!);
    }

    [Test]
    public void registry_should_not_evict_local_full_cell_tx_from_announcement_only_state()
    {
        MempoolTransaction tx = BuildSparseBlobTransaction(out _, out _, out byte[][] fullCells);
        tx = tx with { NetworkWrapper = tx.NetworkWrapper! with { CellMask = BlobCellMask.Full, Cells = fullCells } };
        ManualTimerFactory timerFactory = new();
        using SparseBlobPoolPeerRegistry registry = new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory);
        TestSparseBlobPeer peer = new(TestItem.PublicKeyC);
        bool fullTxAvailable = false;
        _transactionPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = fullTxAvailable ? tx : null!;
                return fullTxAvailable;
            });

        registry.AddPeer(peer);
        registry.RecordAnnouncement(peer, tx.Hash!, BlobCellMask.Full);
        fullTxAvailable = true;

        timerFactory.Timer.Fire();

        _transactionPool.DidNotReceive().RemoveTransaction(tx.Hash!);
    }

    // Tests asserting that no disconnect happened should call this right after the handler is created, before any
    // slow setup (signing, blob/KZG work): until a Status arrives the handler's 3 s protocol-init timer is running and
    // would call InitiateDisconnect(ProtocolInitTimeout) on a slow or CPU-starved run.
    private void HandleIncomingStatusMessage()
    {
        using StatusMessage69 statusMsg = new() { ProtocolVersion = 72, GenesisHash = _genesisBlock.Hash!, LatestBlockHash = _genesisBlock.Hash! };

        using DisposableByteBuffer statusPacket = _svc.ZeroSerialize(statusMsg).AsDisposable();
        statusPacket.ReadByte();
        _handler.HandleMessage(new NettyBufferPacket(statusPacket) { PacketType = 0 });
    }

    private void HandleZeroMessage<T>(T msg, int messageCode) where T : P2PMessage
    {
        using DisposableByteBuffer packet = _svc.ZeroSerialize(msg).AsDisposable();
        packet.ReadByte();
        _handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = (byte)messageCode });
    }

    private long GetLastGetCellsRequestId(Hash256 hash, BlobCellMask cellMask)
        => _deliveredMessages
            .OfType<GetCellsMessage72>()
            .Last(m =>
                m.Hashes.Length == 1 &&
                m.Hashes[0] == hash &&
                m.CellMask.SequenceEqual(cellMask.ToBytes()))
            .RequestId;

    private long GetLastGetPooledTransactionsRequestId(Hash256 hash)
    {
        for (int i = _deliveredMessages.Count - 1; i >= 0; i--)
        {
            if (_deliveredMessages[i] is GetPooledTransactionsMessage message
                && message.EthMessage.Hashes.Contains(hash.ValueHash256))
            {
                return message.RequestId;
            }
        }

        throw new InvalidOperationException($"No pooled transaction request found for {hash}.");
    }

    private bool WasPooledTransactionRequested(Hash256 hash)
    {
        for (int i = 0; i < _deliveredMessages.Count; i++)
        {
            if (_deliveredMessages[i] is GetPooledTransactionsMessage message
                && message.EthMessage.Hashes.Contains(hash.ValueHash256))
            {
                return true;
            }
        }

        return false;
    }

    private bool WasCellTransactionRequested(Hash256 hash)
    {
        for (int i = 0; i < _deliveredMessages.Count; i++)
        {
            if (_deliveredMessages[i] is GetCellsMessage72 message
                && ContainsHash(message.Hashes, hash))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsHash(IReadOnlyList<ValueHash256> hashes, Hash256 expected)
    {
        for (int i = 0; i < hashes.Count; i++)
        {
            if (hashes[i] == expected)
            {
                return true;
            }
        }

        return false;
    }

    [Test, NonParallelizable]
    public void Ignores_unsolicited_pooled_response_with_tracing_disabled() =>
        WithTracingDisabled(should_ignore_malformed_unsolicited_pooled_response_without_decoding_payload);

    [Test, NonParallelizable]
    public void Ignores_stale_cells_response_with_tracing_disabled() =>
        WithTracingDisabled(should_retry_timed_out_cells_request_and_ignore_stale_response_while_new_request_is_active);

    private void WithTracingDisabled(Action test)
    {
        bool wasEnabled = NetworkDiagTracer.IsEnabled;
        try
        {
            NetworkDiagTracer.IsEnabled = false;
            RecreateHandler(logManager: NullLogManager.Instance);
            test();
        }
        finally
        {
            NetworkDiagTracer.IsEnabled = wasEnabled;
        }
    }

    private void RecreateHandler(
        int providerProbabilityPercent = 15,
        IBackgroundTaskScheduler? backgroundTaskScheduler = null,
        ISparseBlobPoolPeerRegistry? sparseBlobPoolPeerRegistry = null,
        IMessageSerializationService? serializer = null,
        ILogManager? logManager = null)
    {
        _handler.Dispose();
        _session = CreateSession();
        _txPoolConfig.SparseBlobProviderProbabilityPercent.Returns(providerProbabilityPercent);
        _handler = new Eth72ProtocolHandler(
            _session,
            serializer ?? _svc,
            new NodeStatsManager(_timerFactory, LimboLogs.Instance),
            _syncManager,
            backgroundTaskScheduler ?? RunImmediatelyScheduler.Instance,
            _transactionPool,
            _gossipPolicy,
            new ForkInfo(_specProvider, _syncManager),
            logManager ?? LimboLogs.Instance,
            _txPoolConfig,
            _specProvider,
            _blobCustodyTracker,
            sparseBlobPoolPeerRegistry ?? _sparseBlobPoolPeerRegistry,
            _txGossipPolicy);
        _handler.Init();
    }

    private TestEth72ProtocolHandler RecreateTestHandler(IBackgroundTaskScheduler backgroundTaskScheduler)
    {
        _handler.Dispose();
        _session = CreateSession();
        TestEth72ProtocolHandler handler = new(
            _session,
            _svc,
            new NodeStatsManager(_timerFactory, LimboLogs.Instance),
            _syncManager,
            backgroundTaskScheduler,
            _transactionPool,
            _gossipPolicy,
            new ForkInfo(_specProvider, _syncManager),
            LimboLogs.Instance,
            _txPoolConfig,
            _specProvider,
            _blobCustodyTracker,
            _sparseBlobPoolPeerRegistry,
            _txGossipPolicy);
        _handler = handler;
        handler.Init();
        return handler;
    }

    // Each handler gets its own session: a replaced handler's protocol-init timeout keeps running after Dispose
    // and would otherwise disconnect the session its replacement uses.
    private ISession CreateSession()
    {
        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Broadcast, 30303)));
        session.When(static s => s.DeliverMessage(Arg.Any<P2PMessage>()))
            .Do(c =>
            {
                P2PMessage message = c.Arg<P2PMessage>();
                _deliveredMessages.Add(message);
                message.AddTo(_disposables);
            });
        return session;
    }

    private static MempoolTransaction BuildBlobTransaction(bool fullProvider)
    {
        for (int nonce = 0; nonce < 4096; nonce++)
        {
            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithNonce((ulong)nonce)
                .SignedAndResolved()
                .MempoolTestObject;

            if (ShouldFetchFull(tx.Hash!) == fullProvider)
            {
                return tx;
            }
        }

        throw new AssertionException($"Could not build blob transaction with {nameof(fullProvider)}={fullProvider}.");
    }

    private MempoolTransaction BuildSamplerBlobTransaction()
    {
        for (int nonce = 0; nonce < MaxSamplerTransactionAttempts; nonce++)
        {
            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithNonce((ulong)nonce)
                .SignedAndResolved()
                .MempoolTestObject;
            if (!_sparseBlobPoolPeerRegistry.GetRequestMask(tx.Hash!, BlobCellMask.Full, 15).IsFull)
            {
                return tx;
            }
        }

        throw new AssertionException("Could not build a sampler blob transaction.");
    }

    private static bool ShouldFetchFull(Hash256 hash)
    {
        Span<byte> input = stackalloc byte[PublicKey.LengthInBytes + 32];
        TestItem.PublicKeyB.Bytes.CopyTo(input);
        hash.Bytes.CopyTo(input[PublicKey.LengthInBytes..]);
        Hash256 sampleHash = Keccak.Compute(input);
        ushort sample = BinaryPrimitives.ReadUInt16BigEndian(sampleHash.Bytes[..2]);
        return sample % 100 < 15;
    }

    private static BlobCellMask SupernodeCustodyMask()
    {
        UInt128 mask = UInt128.Zero;
        for (int i = 0; i < 64; i++)
        {
            mask |= UInt128.One << i;
        }

        return new BlobCellMask(mask);
    }

    private static Hash256 HashFromInt(int value)
    {
        byte[] bytes = new byte[Hash256.Size];
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(28), value);
        return new Hash256(bytes);
    }

    // EIP-8141: a type-6 carrying blobs is not TxType.SupportsBlobs, so it takes the plain eth/72 path end to
    // end - announced at its full network size with no cell mask, then served, delivered and submitted whole
    // over a correlated response, with the sparse cell protocol staying type-3 only throughout.
    // Both wrapper versions, because the sidecar validator accepts either from the wire regardless of the
    // head's own proof version, and the per-blob proof count it must check differs between them.
    [TestCase(ProofVersion.V0)]
    [TestCase(ProofVersion.V1)]
    public void should_carry_a_blob_bearing_frame_tx_over_the_plain_announcement_path(ProofVersion proofVersion)
    {
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();
        spec.IsEip8141Enabled.Returns(true);
        _specProvider.GetCurrentHeadSpec().Returns(spec);
        _transactionPool.NotifyAboutTx(Arg.Any<ValueHash256>(), Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        HandleIncomingStatusMessage();

        MempoolTransaction tx = BlobCarryingFrameTx(proofVersion);
        int announcedSize = tx.GetLength();
        _deliveredMessages.Clear();
        _handler.SendNewTransaction(new LightTransaction(tx));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_deliveredMessages.OfType<TransactionsMessage>(), Is.Empty,
                "a blob-carrying frame tx must never be broadcast with its sidecar");
            _session.Received(1).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage72>(m =>
                m.Types.Count == 1
                && m.Types[0] == (byte)TxType.FrameTx
                && m.Sizes[0] == announcedSize
                && BlobCellMask.FromBytes(m.CellMask).IsEmpty));
        }

        // The pooled response has to match that announcement, so a type-6 is served whole rather than from
        // the sidecar-free record a type-3 response is elided to.
        _transactionPool.TryGetPendingTransactionWithoutBlobs(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = BuildElidedBlobTransaction(tx);
                return true;
            });
        _transactionPool.TryGetPendingTransaction(tx.Hash!, out Arg.Any<MempoolTransaction>())
            .Returns(x =>
            {
                x[1] = tx;
                return true;
            });

        _deliveredMessages.Clear();
        using GetPooledTransactionsMessage serveRequest = new(new[] { tx.Hash!.ValueHash256 }.ToPooledList());
        HandleZeroMessage(serveRequest, Eth66MessageCode.GetPooledTransactions);

        MempoolTransaction servedTx = _deliveredMessages.OfType<PooledTransactionsMessage>().Single().EthMessage.Transactions[0];
        Assert.That(servedTx.NetworkWrapper, Is.TypeOf<ShardBlobNetworkWrapper>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(servedTx.NetworkWrapper!.HasFullBlobs(), Is.True,
                "an elided type-6 could never be completed - cells are requested for type-3 only");
            Assert.That(servedTx.GetLength(), Is.EqualTo(announcedSize),
                "the served size must match the announced one");
        }

        _deliveredMessages.Clear();
        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.FrameTx], [announcedSize], [tx.Hash!], BlobCellMask.Empty.ToBytes());
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_deliveredMessages.OfType<GetPooledTransactionsMessage>().Count(), Is.EqualTo(1));
            Assert.That(_deliveredMessages.OfType<GetCellsMessage72>(), Is.Empty,
                "cells are requested for type-3 only");
        }

        long requestId = GetLastGetPooledTransactionsRequestId(tx.Hash!);
        using PooledTransactionsMessage66 response = new(
            requestId, new PooledTransactionsMessage65(new[] { servedTx }.ToPooledList()));
        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

        using (Assert.EnterMultipleScope())
        {
            _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            _transactionPool.Received(1).SubmitTx(
                Arg.Is<MempoolTransaction>(submitted => submitted.Hash == tx.Hash && submitted.Transaction.CarriesBlobs),
                Arg.Any<TxHandlingOptions>());
        }
    }

    // The type-6 sidecar is verified on arrival because nothing else will: SupportsBlobs is type-3 only, so
    // gating on it admits a blobless carrier that no later Cells response can complete.
    [Test]
    public void should_reject_a_blob_bearing_frame_tx_delivered_without_its_sidecar()
    {
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();
        spec.IsEip8141Enabled.Returns(true);
        _specProvider.GetCurrentHeadSpec().Returns(spec);
        _transactionPool.NotifyAboutTx(Arg.Any<ValueHash256>(), Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);
        HandleIncomingStatusMessage();

        MempoolTransaction tx = BlobCarryingFrameTx();
        MempoolTransaction elidedTx = BuildElidedBlobTransaction(tx);

        // Announced at the elided size, so the shape check passes and sidecar validation is what must reject it.
        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)TxType.FrameTx], [elidedTx.GetLength()], [tx.Hash!], BlobCellMask.Empty.ToBytes());
        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);

        long requestId = GetLastGetPooledTransactionsRequestId(tx.Hash!);
        using PooledTransactionsMessage66 response = new(
            requestId, new PooledTransactionsMessage65(new[] { elidedTx }.ToPooledList()));
        HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

        using (Assert.EnterMultipleScope())
        {
            _session.Received().InitiateDisconnect(DisconnectReason.BackgroundTaskFailure, "invalid pooled tx type or size");
            _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        }
    }

    private static MempoolTransaction BlobCarryingFrameTx(ProofVersion version = ProofVersion.V1)
    {
        MempoolTransaction mempoolTx = Build.A.Transaction
            .WithNonce(0UL)
            .WithShardBlobTxTypeAndFields(spec: version is ProofVersion.V1 ? Osaka.Instance : Cancun.Instance)
            .SignedAndResolved()
            .MempoolTestObject;
        Transaction tx = mempoolTx.Transaction;
        tx.Type = TxType.FrameTx;
        tx.Frames = [];
        tx.Hash = tx.CalculateHash();
        return mempoolTx;
    }

    private static Transaction FrameTx(PrivateKey signer) => Build.A.Transaction
        .WithType(TxType.FrameTx)
        .WithNonce(0)
        .WithMaxFeePerGas(1.GWei)
        .WithMaxPriorityFeePerGas(1.GWei)
        .WithGasLimit(100_000)
        .WithTo(TestItem.AddressB)
        .SignedAndResolved(signer).TestObject;

    private static Transaction FrameTx(PrivateKey signer, ulong validationGas)
    {
        Transaction tx = FrameTx(signer);
        tx.Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, validationGas, value: default, Array.Empty<byte>())];
        return tx;
    }

    private static void AssertCustodyRequest(
        (Hash256 Hash, BlobCellMask CellMask) request,
        Hash256 expectedHash,
        BlobCellMask custodyDelta)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Hash, Is.EqualTo(expectedHash));
            Assert.That((request.CellMask & custodyDelta), Is.EqualTo(custodyDelta));
            Assert.That(request.CellMask.Count, Is.EqualTo(custodyDelta.Count + 1));
        }
    }

    private static int GetTrackedHashCount(SparseBlobPoolPeerRegistry registry, PublicKey peerId)
    {
        FieldInfo peerUsageField = typeof(SparseBlobPoolPeerRegistry).GetField(
            "_peerUsage",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        IDictionary peerUsages = (IDictionary)peerUsageField.GetValue(registry)!;
        object peerUsage = peerUsages[peerId]!;
        PropertyInfo trackedHashesProperty = peerUsage.GetType().GetProperty("TrackedHashes")!;
        return ((ICollection)trackedHashesProperty.GetValue(peerUsage)!).Count;
    }

    private static long GetTrackedTransactionBytes(SparseBlobPoolPeerRegistry registry) =>
        (long)typeof(SparseBlobPoolPeerRegistry)
            .GetField("_trackedTransactionBytes", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registry)!;

    private static bool HasExpectedSparseCells(MempoolTransaction submittedTx, Hash256 hash, BlobCellMask cellMask, int cellsLength) =>
        submittedTx.Hash == hash
            && submittedTx.NetworkWrapper is ShardBlobNetworkWrapper wrapper
            && wrapper.CellMask == cellMask
            && wrapper.Cells is not null
            && wrapper.Cells.Length == cellsLength;

    private static bool IsElidedBlobResponse(
        PooledTransactionsMessage response,
        int fullTransactionLength,
        ProofVersion expectedVersion)
    {
        if (response.EthMessage.Transactions.Count != 1
            || response.EthMessage.Transactions[0] is not { NetworkWrapper: ShardBlobNetworkWrapper wrapper } transaction)
        {
            return false;
        }

        return wrapper.Version == expectedVersion
            && wrapper.Blobs.Length == 0
            && transaction.GetLength() < fullTransactionLength;
    }

    private static bool IsV0BlobTransaction(MempoolTransaction submittedTx, Hash256 hash) =>
        submittedTx.Hash == hash
            && submittedTx.NetworkWrapper is ShardBlobNetworkWrapper wrapper
            && wrapper.Version == ProofVersion.V0;

    public enum BlobAnnouncementSize
    {
        ElidedWire,
        GethEstimate,
        Consensus
    }

    private static int GetGethBlobTransactionSizeEstimate(MempoolTransaction transaction)
    {
        ShardBlobNetworkWrapper wrapper = transaction.NetworkWrapper!;
        int sidecarContentLength = Rlp.LengthOf(wrapper.Blobs)
            + Rlp.LengthOf(wrapper.Commitments)
            + Rlp.LengthOf(wrapper.SplitProofs());
        return transaction.Transaction.GetLength() + Rlp.LengthOfSequence(sidecarContentLength);
    }

    private void AnnounceBlobTransaction(Hash256 hash, int announcedSize, TxType announcedType)
    {
        _transactionPool.NotifyAboutTx(hash, Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>())
            .Returns(AnnounceResult.RequestRequired);

        using NewPooledTransactionHashesMessage72 announcement = new(
            [(byte)announcedType],
            [announcedSize],
            [hash],
            announcedType.SupportsBlobs() ? BlobCellMask.Full.ToBytes() : BlobCellMask.Empty.ToBytes());

        HandleZeroMessage(announcement, Eth72MessageCode.NewPooledTransactionHashes);
    }

    private void SetupGetCellsResponse(Transaction tx, BlobCellMask requestedMask, BlobCellMask availableMask, byte[][] cells)
    {
        _transactionPool.TryGetPendingBlobCellMetadata(
                tx.Hash!,
                out Arg.Any<BlobCellMask>(),
                out Arg.Any<int>(),
                out Arg.Any<int>())
            .Returns(x =>
            {
                x[1] = availableMask;
                x[2] = tx.BlobVersionedHashes?.Length ?? 0;
                x[3] = 0;
                return true;
            });
        _transactionPool.TryGetPendingBlobCellMask(tx.Hash!, out Arg.Any<BlobCellMask>())
            .Returns(x =>
            {
                x[1] = availableMask;
                return true;
            });
        _transactionPool.TryGetBlobCells(tx.Hash!, requestedMask, out Arg.Any<BlobCellMask>(), out Arg.Any<byte[][]>())
            .Returns(x =>
            {
                x[2] = availableMask;
                x[3] = cells;
                return true;
            });
    }

    private static MempoolTransaction BuildSparseBlobTransaction(out BlobCellMask cellMask, out byte[][] cells)
        => BuildSparseBlobTransaction(out cellMask, out cells, out _);

    private static MempoolTransaction BuildSparseBlobTransaction(int blobCount, out byte[][] fullCells)
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(blobCount, spec: Osaka.Instance)
            .WithNonce(0UL)
            .SignedAndResolved()
            .MempoolTestObject;

        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, BlobCellMask.Full, out fullCells), Is.True);
        return tx with { NetworkWrapper = wrapper with { Blobs = [] } };
    }

    private static byte[][] CopyWithCorruptedCell(byte[][] cells, int cellIndex, int byteIndex)
    {
        byte[][] copy = new byte[cells.Length][];
        for (int i = 0; i < cells.Length; i++)
        {
            copy[i] = [.. cells[i]];
        }

        copy[cellIndex][byteIndex] ^= 1;
        return copy;
    }

    /// <summary>Makes the pool mock accept a sparse tuple only when its cells verify against its proofs.</summary>
    private void SubmitWithCellProofCheck() =>
        _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(static call =>
            IsValidSparseTuple(call.Arg<MempoolTransaction>()) ? AcceptTxResult.Accepted : AcceptTxResult.InvalidBlobProofs);

    private static bool IsValidSparseTuple(MempoolTransaction transaction) =>
        transaction.NetworkWrapper is ShardBlobNetworkWrapper wrapper && BlobCellsHelper.ValidateCells(wrapper);

    /// <summary>A registry over the test pool mock that submits as soon as a body and cells are recorded.</summary>
    private SparseBlobPoolPeerRegistry CreateAttributionRegistry(
        ITimerFactory? timerFactory = null,
        ITimestamper? timestamper = null) =>
        new(
            _transactionPool,
            new BlobCustodyTracker(),
            RunImmediatelyScheduler.Instance,
            LimboLogs.Instance,
            maxAdmissionDelay: TimeSpan.Zero,
            timerFactory: timerFactory,
            timestamper: timestamper);

    private static void AddAnnouncingPeers(
        SparseBlobPoolPeerRegistry registry,
        Hash256 hash,
        BlobCellMask announcementMask,
        params TestSparseBlobPeer[] peers)
    {
        foreach (TestSparseBlobPeer peer in peers)
        {
            registry.AddPeer(peer);
            Assert.That(registry.RecordAnnouncement(peer, hash, announcementMask), Is.True);
        }
    }

    private static long GetEarlyCellsBytes(SparseBlobPoolPeerRegistry registry) =>
        (long)typeof(SparseBlobPoolPeerRegistry)
            .GetField("_earlyCellsBytes", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registry)!;

    private static long GetPeerEarlyCellBytes(SparseBlobPoolPeerRegistry registry, PublicKey peerId) =>
        GetPeerUsage(registry, peerId) is { } usage
            ? (long)usage.GetType().GetProperty("EarlyCellBytes")!.GetValue(usage)!
            : 0;

    private static int GetPeerTrackedHashCount(SparseBlobPoolPeerRegistry registry, PublicKey peerId) =>
        GetPeerUsage(registry, peerId) is { } usage
            ? ((ICollection)usage.GetType().GetProperty("TrackedHashes")!.GetValue(usage)!).Count
            : 0;

    private static object? GetPeerUsage(SparseBlobPoolPeerRegistry registry, PublicKey peerId) =>
        ((IDictionary)typeof(SparseBlobPoolPeerRegistry)
            .GetField("_peerUsage", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registry)!)[peerId];

    private static bool IsTracked(SparseBlobPoolPeerRegistry registry, Hash256 hash) =>
        ((IDictionary)typeof(SparseBlobPoolPeerRegistry)
            .GetField("_transactions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registry)!).Contains(hash.ValueHash256);

    /// <summary>The number of sources the tracked state of <paramref name="hash"/> records as ended while its cells were in use.</summary>
    private static int GetEndedCellSourceCount(SparseBlobPoolPeerRegistry registry, Hash256 hash) =>
        ((IDictionary)typeof(SparseBlobPoolPeerRegistry)
            .GetField("_transactions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registry)!)[hash.ValueHash256] is { } state
            && state.GetType().GetProperty("EndedCellSources")!.GetValue(state) is ICollection endedSources
                ? endedSources.Count
                : 0;

    private static int GetAmbiguousValidationFailures(SparseBlobPoolPeerRegistry registry, Hash256 hash)
    {
        object state = ((IDictionary)typeof(SparseBlobPoolPeerRegistry)
            .GetField("_transactions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registry)!)[hash.ValueHash256]!;
        return (int)state.GetType().GetProperty("AmbiguousValidationFailures")!.GetValue(state)!;
    }

    private static long GetPeerTransactionBytes(SparseBlobPoolPeerRegistry registry, PublicKey peerId) =>
        GetPeerUsage(registry, peerId) is { } usage
            ? (long)usage.GetType().GetProperty("TransactionBytes")!.GetValue(usage)!
            : 0;

    private static int GetCachedPeerCount(SparseBlobPoolPeerRegistry registry) =>
        (int)typeof(SparseBlobPoolPeerRegistry)
            .GetField("_peerCount", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registry)!;

    private static int GetRegisteredPeerCount(SparseBlobPoolPeerRegistry registry) =>
        ((ICollection)typeof(SparseBlobPoolPeerRegistry)
            .GetField("_peers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registry)!).Count;

    private static Transaction Clone(Transaction tx)
    {
        Transaction clone = new();
        tx.CopyTo(clone, copyHash: true);
        return clone;
    }

    private static MempoolTransaction BuildElidedBlobTransaction(MempoolTransaction tx) =>
        new(Clone(tx.Transaction), tx.NetworkWrapper! with { Blobs = [], CellMask = default, Cells = null });

    private static MempoolTransaction BuildBlobTransactionWithEmptySparseSidecar(MempoolTransaction tx) =>
        new(Clone(tx.Transaction), new ShardBlobNetworkWrapper([], [], [], ProofVersion.V1));

    private static MempoolTransaction BuildBlobTransactionWithMismatchedCommitment(MempoolTransaction tx)
    {
        MempoolTransaction clone = BuildElidedBlobTransaction(tx);
        ShardBlobNetworkWrapper wrapper = clone.NetworkWrapper!;
        byte[][] commitments = new byte[wrapper.Commitments.Length][];
        for (int i = 0; i < commitments.Length; i++)
        {
            commitments[i] = [.. wrapper.Commitments[i]];
        }

        commitments[0] = new byte[commitments[0].Length];
        return clone with { NetworkWrapper = wrapper with { Commitments = commitments } };
    }

    private static MempoolTransaction CorruptSparseBlobProof(MempoolTransaction tx, BlobCellMask cellMask)
    {
        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
        byte[] proofs = [.. wrapper.Proofs];
        foreach (int cellIndex in cellMask.EnumerateSetBits())
        {
            proofs[cellIndex * ShardBlobNetworkWrapper.BytesPerProof] ^= 1;
            break;
        }

        return tx with { NetworkWrapper = wrapper with { Proofs = proofs } };
    }

    private static MempoolTransaction BuildSparseBlobTransaction(
        out BlobCellMask cellMask,
        out byte[][] cells,
        out byte[][] fullCells,
        ulong nonce = 0)
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(nonce)
            .SignedAndResolved()
            .MempoolTestObject;

        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, BlobCellMask.Full, out fullCells), Is.True);
        cellMask = BlobCellMask.FromIndices([4]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, cellMask, out cells), Is.True);

        return tx with { NetworkWrapper = wrapper with { Blobs = [] } };
    }

    private sealed class TestEth72ProtocolHandler(
        ISession session,
        IMessageSerializationService serializer,
        INodeStatsManager nodeStatsManager,
        ISyncServer syncServer,
        IBackgroundTaskScheduler backgroundTaskScheduler,
        ITxPool txPool,
        IGossipPolicy gossipPolicy,
        IForkInfo forkInfo,
        ILogManager logManager,
        ITxPoolConfig txPoolConfig,
        IChainHeadSpecProvider specProvider,
        IBlobCustodyTracker blobCustodyTracker,
        ISparseBlobPoolPeerRegistry sparseBlobPoolPeerRegistry,
        ITxGossipPolicy? transactionsGossipPolicy)
        : Eth72ProtocolHandler(
            session,
            serializer,
            nodeStatsManager,
            syncServer,
            backgroundTaskScheduler,
            txPool,
            gossipPolicy,
            forkInfo,
            logManager,
            txPoolConfig,
            specProvider,
            blobCustodyTracker,
            sparseBlobPoolPeerRegistry,
            transactionsGossipPolicy)
    {
        public void HandleSlowPublic(IOwnedReadOnlyList<MempoolTransaction> transactions, CancellationToken cancellationToken, int startIndex = 0) =>
            HandleSlow(new TransactionsRequest(transactions, startIndex), cancellationToken).GetAwaiter().GetResult();
    }

    private sealed class CallbackBackgroundTaskScheduler(Func<bool> trySchedule) : IBackgroundTaskScheduler
    {
        public bool TryScheduleTask<TReq>(
            TReq request,
            Func<TReq, CancellationToken, Task> fulfillFunc,
            TimeSpan? timeout = null)
            where TReq : notnull, IBackgroundTaskRequest<TReq> => trySchedule();
    }

    private sealed class PooledTransactionsOverrideSerializationService(IMessageSerializationService inner)
        : IMessageSerializationService
    {
        public PooledTransactionsMessage66? PooledTransactions { get; set; }

        public ArrayPoolSpan<byte> Serialize<T>(T message)
            where T : MessageBase => inner.Serialize(message);

        public void Serialize<T>(T message, IBufferWriter<byte> writer)
            where T : MessageBase => inner.Serialize(message, writer);

        public T Deserialize<T>(ArraySegment<byte> bytes)
            where T : MessageBase => GetOverride<T>() ?? inner.Deserialize<T>(bytes);

        public T Deserialize<T>(ZeroPacket packet)
            where T : MessageBase => GetOverride<T>() ?? inner.Deserialize<T>(packet);

        private T? GetOverride<T>() where T : MessageBase =>
            typeof(T) == typeof(PooledTransactionsMessage66) && PooledTransactions is not null
                ? (T)(MessageBase)PooledTransactions
                : null;
    }

    private sealed class TestSparseBlobPeer(PublicKey id) : ISparseBlobPoolPeer
    {
        private readonly PublicKey _id = id;
        private bool _isClosing;

        public PublicKey Id
        {
            get
            {
                ReadingId?.Invoke();
                return _id;
            }
        }
        public Action? ReadingId { get; set; }
        public bool IsClosing
        {
            get => IsClosingHandler?.Invoke() ?? _isClosing;
            set => _isClosing = value;
        }
        public Func<bool>? IsClosingHandler { get; set; }
        public List<(Hash256 Hash, BlobCellMask CellMask)> CellRequests { get; } = [];
        public Func<Hash256, BlobCellMask, bool>? CellRequestHandler { get; set; }
        public List<Hash256> TransactionRequests { get; } = [];
        public Func<Hash256, bool>? TransactionRequestHandler { get; set; }
        public List<(DisconnectReason Reason, string Details)> Disconnects { get; } = [];
        public Action? Disconnecting { get; set; }

        public bool TrySendGetCells(in ValueHash256 hash, BlobCellMask requestMask)
        {
            Hash256 requestHash = new(hash);
            CellRequests.Add((requestHash, requestMask));
            return CellRequestHandler?.Invoke(requestHash, requestMask) ?? true;
        }

        public bool TrySendPooledTransactionRequest(Hash256 hash)
        {
            TransactionRequests.Add(hash);
            return TransactionRequestHandler?.Invoke(hash) ?? true;
        }

        public void MaintainSparseBlobState(DateTimeOffset now)
        {
        }

        public void DisconnectSparseBlobPeer(DisconnectReason reason, string details)
        {
            Disconnecting?.Invoke();
            Disconnects.Add((reason, details));
        }
    }

    /// <summary>A key whose hash code fails once when asked to, which interrupts an operation that hashes it.</summary>
    private sealed class FaultingPublicKey(PublicKey key) : PublicKey(key.Bytes)
    {
        private int _hashesBeforeFailure = -1;

        public bool Failed { get; private set; }

        /// <summary>Makes the <paramref name="hashNumber"/>-th next hash of this key throw, once.</summary>
        public void FailOnHash(int hashNumber) => _hashesBeforeFailure = hashNumber - 1;

        public override int GetHashCode()
        {
            if (_hashesBeforeFailure == 0)
            {
                _hashesBeforeFailure = -1;
                Failed = true;
                throw new InvalidOperationException("Hashing failed.");
            }

            if (_hashesBeforeFailure > 0)
            {
                _hashesBeforeFailure--;
            }

            return base.GetHashCode();
        }
    }

    /// <summary>Requests cells and answers with an empty response, parking them with a restore owed.</summary>
    private void ParkEmptyCellsResponse(Hash256 hash, BlobCellMask cellMask)
    {
        Assert.That(((ISparseBlobPoolPeer)_handler).TrySendGetCells(hash, cellMask), Is.True);
        using CellsMessage72 empty = new(GetLastGetCellsRequestId(hash, cellMask), [], [], BlobCellMask.Empty.ToBytes());
        HandleZeroMessage(empty, Eth72MessageCode.Cells);
    }

    /// <summary>Lets one cells request go unanswered, then runs maintenance past the retry backoff.</summary>
    private void MissCellsRequest(Hash256 hash, BlobCellMask cellMask, bool timedOut)
    {
        if (timedOut)
        {
            Assert.That(((ISparseBlobPoolPeer)_handler).TrySendGetCells(hash, cellMask), Is.True);
            ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(11));
        }
        else
        {
            ParkEmptyCellsResponse(hash, cellMask);
        }

        ((ISparseBlobPoolPeer)_handler).MaintainSparseBlobState(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6));
    }

    /// <summary>The handler wraps a cells response in its private ClaimedCellsResponse before scheduling it.</summary>
    private const string ClaimedCellsResponseTypeName = "ClaimedCellsResponse";

    /// <summary>
    /// Runs every background task inline except those wrapping <paramref name="rejectedRequest"/>.
    /// </summary>
    /// <remarks>
    /// Matches on the wrapped request's own <see cref="Type.Name"/> rather than the scheduler's reported
    /// name, which qualifies on collision and so is not a stable key. <see cref="Rejected"/> lets a test
    /// assert the rejection actually happened instead of silently exercising the scheduled path.
    /// </remarks>
    private sealed class SourceRejectingBackgroundTaskScheduler(string rejectedRequest) : IBackgroundTaskScheduler
    {
        public int Rejected { get; private set; }

        public bool TryScheduleTask<TReq>(
            TReq request,
            Func<TReq, CancellationToken, Task> fulfillFunc,
            TimeSpan? timeout = null)
            where TReq : notnull, IBackgroundTaskRequest<TReq>
        {
            foreach (Type wrapped in typeof(TReq).GenericTypeArguments)
            {
                if (wrapped.Name == rejectedRequest)
                {
                    Rejected++;
                    return false;
                }
            }

            return RunImmediatelyScheduler.Instance.TryScheduleTask(request, fulfillFunc, timeout);
        }
    }

    private sealed class RejectingBackgroundTaskScheduler : IBackgroundTaskScheduler
    {
        public bool TryScheduleTask<TReq>(
            TReq request,
            Func<TReq, CancellationToken, Task> fulfillFunc,
            TimeSpan? timeout = null)
            where TReq : notnull, IBackgroundTaskRequest<TReq>
        {
            if (request is IDisposable disposable)
            {
                disposable.Dispose();
            }

            return false;
        }
    }

    private sealed class QueuedBackgroundTaskScheduler : IBackgroundTaskScheduler
    {
        private Func<CancellationToken, Task>? _next;

        public bool TryScheduleTask<TReq>(
            TReq request,
            Func<TReq, CancellationToken, Task> fulfillFunc,
            TimeSpan? timeout = null)
            where TReq : notnull, IBackgroundTaskRequest<TReq>
        {
            _next = cancellationToken => fulfillFunc(request, cancellationToken);
            return true;
        }

        public void RunNext(CancellationToken cancellationToken = default)
        {
            Func<CancellationToken, Task> next = Interlocked.Exchange(ref _next, null)
                ?? throw new InvalidOperationException("No background task is queued.");
            next(cancellationToken).GetAwaiter().GetResult();
        }
    }

    private sealed class ManualTimerFactory : ITimerFactory
    {
        public ManualTimer Timer { get; } = new();

        public Nethermind.Core.Timers.ITimer CreateTimer(TimeSpan interval)
        {
            Timer.Interval = interval;
            return Timer;
        }
    }

    private sealed class ManualTimer : Nethermind.Core.Timers.ITimer
    {
        public bool AutoReset { get; set; }
        public bool Enabled { get; set; }
        public TimeSpan Interval { get; set; }
        public double IntervalMilliseconds
        {
            get => Interval.TotalMilliseconds;
            set => Interval = TimeSpan.FromMilliseconds(value);
        }

        public event EventHandler? Elapsed;

        public void Start() => Enabled = true;
        public void Stop() => Enabled = false;
        public void Dispose() => Enabled = false;

        public void Fire()
        {
            Assert.That(Enabled, Is.True);
            Elapsed?.Invoke(this, EventArgs.Empty);
        }
    }
}
