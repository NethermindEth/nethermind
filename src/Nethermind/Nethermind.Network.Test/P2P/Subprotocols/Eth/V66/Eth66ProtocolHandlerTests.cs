// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Linq;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Buffers;
using Nethermind.Blockchain.Synchronization;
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
using Nethermind.Core.Test.Encoding;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Network.Contract.Messages;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.Subprotocols;
using Nethermind.Network.P2P.Subprotocols.Eth;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V65;
using Nethermind.Network.P2P.Subprotocols.Eth.V65.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V66;
using Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Test.Builders;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using BlockBodiesMessage = Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages.BlockBodiesMessage;
using BlockHeadersMessage = Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages.BlockHeadersMessage;
using GetBlockBodiesMessage = Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages.GetBlockBodiesMessage;
using GetBlockHeadersMessage = Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages.GetBlockHeadersMessage;
using GetBlockBodiesMessage66 = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.GetBlockBodiesMessage;
using GetBlockHeadersMessage66 = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.GetBlockHeadersMessage;
using GetPooledTransactionsMessage66 = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage;
using GetNodeDataMessage = Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages.GetNodeDataMessage;
using GetNodeDataMessage66 = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.GetNodeDataMessage;
using GetReceiptsMessage = Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages.GetReceiptsMessage;
using GetReceiptsMessage66 = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.GetReceiptsMessage;
using NodeDataMessage = Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages.NodeDataMessage;
using PooledTransactionsMessage = Nethermind.Network.P2P.Subprotocols.Eth.V65.Messages.PooledTransactionsMessage;
using ReceiptsMessage = Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages.ReceiptsMessage;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V66
{
    [TestFixture, Parallelizable(ParallelScope.Self)]
    public class Eth66ProtocolHandlerTests
    {
        private ISession _session = null!;
        private IMessageSerializationService _svc = null!;
        private ISyncServer _syncManager = null!;
        private ITxPool _transactionPool = null!;
        private IGossipPolicy _gossipPolicy = null!;
        private ITimerFactory _timerFactory = null!;
        private ISpecProvider _specProvider = null!;
        private Block _genesisBlock = null!;
        private Eth66ProtocolHandler _handler = null!;
        private CompositeDisposable _disposables = null!;

        [SetUp]
        public void Setup()
        {
            _svc = Build.A.SerializationService().WithEth66().TestObject;

            NetworkDiagTracer.IsEnabled = true;

            _disposables = [];
            _syncManager = Substitute.For<ISyncServer>();
            _transactionPool = Substitute.For<ITxPool>();
            _transactionPool.NotifyAboutTx(
                Arg.Any<ValueHash256>(),
                Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>(),
                out Arg.Any<long>()).Returns(callInfo =>
                {
                    callInfo[2] = 1L;
                    return AnnounceResult.RequestRequired;
                });
            _specProvider = Substitute.For<ISpecProvider>();
            _syncManager.ServeReceipts(_specProvider);
            _gossipPolicy = Substitute.For<IGossipPolicy>();
            _genesisBlock = Build.A.Block.Genesis.TestObject;
            _syncManager.Head.Returns(_genesisBlock.Header);
            _syncManager.Genesis.Returns(_genesisBlock.Header);
            _timerFactory = Substitute.For<ITimerFactory>();
            _handler = CreateHandler(RunImmediatelyScheduler.Instance);
            _handler.Init();
        }

        // Each handler gets its own session: a replaced handler's protocol-init timeout keeps running after Dispose
        // and would otherwise disconnect the session its replacement uses.
        private Eth66ProtocolHandler CreateHandler(IBackgroundTaskScheduler backgroundTaskScheduler)
        {
            _session = Substitute.For<ISession>();
            _session.Node.Returns(new Node(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Broadcast, 30303)));
            _session.When(s => s.DeliverMessage(Arg.Any<P2PMessage>())).Do(c => c.Arg<P2PMessage>().AddTo(_disposables));
            return new(
                _session,
                _svc,
                new NodeStatsManager(_timerFactory, LimboLogs.Instance),
                _syncManager,
                backgroundTaskScheduler,
                _transactionPool,
                _gossipPolicy,
                new ForkInfo(_specProvider, _syncManager),
                LimboLogs.Instance);
        }

        [TearDown]
        public void TearDown()
        {
            _handler?.Dispose();
            _session?.Dispose();
            _syncManager?.Dispose();
            _disposables?.Dispose();
        }

        [Test]
        public void Metadata_correct()
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_handler.ProtocolCode, Is.EqualTo("eth"));
                Assert.That(_handler.Name, Is.EqualTo("eth66"));
                Assert.That(_handler.ProtocolVersion, Is.EqualTo(66));
                Assert.That(_handler.CanGetNodeData, Is.True);
                Assert.That(_handler.MessageIdSpaceSize, Is.EqualTo(17));
                Assert.That(_handler.ClientId, Is.EqualTo(_session.Node?.ClientId));
                Assert.That(_handler.HeadHash, Is.Null);
                Assert.That(_handler.HeadNumber, Is.EqualTo(0));
            }
        }

        [Test]
        public void Can_handle_get_block_headers()
        {
            using GetBlockHeadersMessage msg62 = new();
            using Network.P2P.Subprotocols.Eth.V66.Messages.GetBlockHeadersMessage msg66 = new(1111, msg62);

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg66, Eth66MessageCode.GetBlockHeaders);
            _session.Received().DeliverMessage(Arg.Any<Network.P2P.Subprotocols.Eth.V66.Messages.BlockHeadersMessage>());
        }

        [Test]
        public async Task Can_handle_block_headers()
        {
            using BlockHeadersMessage msg62 = new(Build.A.BlockHeader.TestObjectNTimes(3).ToPooledList());
            using Network.P2P.Subprotocols.Eth.V66.Messages.BlockHeadersMessage msg66 = new(1111, msg62);

            _session.When((session) => session.DeliverMessage(Arg.Any<Eth66Message<GetBlockHeadersMessage>>())).Do(callInfo =>
            {
                Eth66Message<GetBlockHeadersMessage> message = (Eth66Message<GetBlockHeadersMessage>)callInfo[0];
                msg66.RequestId = message.RequestId;
            });

            Task task = ((ISyncPeer)_handler).GetBlockHeaders(1, 1, 1, CancellationToken.None).AddResultTo(_disposables);
            HandleIncomingStatusMessage();
            HandleZeroMessage(msg66, Eth66MessageCode.BlockHeaders);
            await task;
        }

        [Test]
        public void Should_throw_when_receiving_unrequested_block_headers()
        {
            using BlockHeadersMessage msg62 = new(Build.A.BlockHeader.TestObjectNTimes(3).ToPooledList());
            using Network.P2P.Subprotocols.Eth.V66.Messages.BlockHeadersMessage msg66 = new(1111, msg62);

            HandleIncomingStatusMessage();
            System.Action act = () => HandleZeroMessage(msg66, Eth66MessageCode.BlockHeaders);
            Assert.That(act, Throws.TypeOf<SubprotocolException>());
        }

        [Test]
        public void Can_handle_get_block_bodies()
        {
            using GetBlockBodiesMessage msg62 = new(new[] { Keccak.Zero, TestItem.KeccakA });
            using Network.P2P.Subprotocols.Eth.V66.Messages.GetBlockBodiesMessage msg66 = new(1111, msg62);
            _syncManager.FindBlockRlp(Arg.Any<Hash256>()).Returns((MemoryManager<byte>?)null);

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg66, Eth66MessageCode.GetBlockBodies);
            _session.Received().DeliverMessage(Arg.Any<Network.P2P.Subprotocols.Eth.V66.Messages.BlockBodiesMessage>());
        }

        [Test]
        public void Should_throw_when_receiving_get_block_bodies_before_status()
        {
            using GetBlockBodiesMessage msg62 = new(new[] { Keccak.Zero, TestItem.KeccakA });
            using Network.P2P.Subprotocols.Eth.V66.Messages.GetBlockBodiesMessage msg66 = new(1111, msg62);

            System.Action act = () => HandleZeroMessage(msg66, Eth66MessageCode.GetBlockBodies);

            Assert.That(act, Throws.TypeOf<SubprotocolException>());
            _session.DidNotReceive().DeliverMessage(Arg.Any<Network.P2P.Subprotocols.Eth.V66.Messages.BlockBodiesMessage>());
        }

        [Test]
        public async Task Can_handle_block_bodies()
        {
            using BlockBodiesMessage msg62 = new(Build.A.Block.TestObjectNTimes(3));
            using Network.P2P.Subprotocols.Eth.V66.Messages.BlockBodiesMessage msg66 = new(1111, msg62);

            _session.When((session) => session.DeliverMessage(Arg.Any<Eth66Message<GetBlockBodiesMessage>>())).Do(callInfo =>
            {
                Eth66Message<GetBlockBodiesMessage> message = (Eth66Message<GetBlockBodiesMessage>)callInfo[0];
                msg66.RequestId = message.RequestId;
            });

            HandleIncomingStatusMessage();
            Task task = ((ISyncPeer)_handler).GetBlockBodies(new List<Hash256>(new[] { Keccak.Zero }), CancellationToken.None).AddResultTo(_disposables);
            HandleZeroMessage(msg66, Eth66MessageCode.BlockBodies);
            await task;
        }

        [Test]
        public void Should_throw_when_receiving_unrequested_block_bodies()
        {
            using BlockBodiesMessage msg62 = new(Build.A.Block.TestObjectNTimes(3));
            using Network.P2P.Subprotocols.Eth.V66.Messages.BlockBodiesMessage msg66 = new(1111, msg62);

            HandleIncomingStatusMessage();
            System.Action act = () => HandleZeroMessage(msg66, Eth66MessageCode.BlockBodies);
            Assert.That(act, Throws.TypeOf<SubprotocolException>());
        }

        [Test]
        public void Can_handle_get_pooled_transactions()
        {
            using Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage msg66 = new(new[] { Keccak.Zero, TestItem.KeccakA }.Select(static h => h.ValueHash256).ToArray().ToPooledList());

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg66, Eth66MessageCode.GetPooledTransactions);
            _session.Received().DeliverMessage(Arg.Any<Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage>());
        }

        [Test]
        public void Should_schedule_GetPooledTransactions_without_request_handler_delegate()
        {
            _handler.Dispose();
            RecordingBackgroundTaskScheduler backgroundTaskScheduler = new();
            _handler = CreateHandler(backgroundTaskScheduler);
            _handler.Init();

            using GetPooledTransactionsMessage66 firstMessage = new(new[] { Keccak.Zero }.Select(static h => h.ValueHash256).ToArray().ToPooledList());
            using GetPooledTransactionsMessage66 secondMessage = new(new[] { TestItem.KeccakA }.Select(static h => h.ValueHash256).ToArray().ToPooledList());

            HandleIncomingStatusMessage();
            HandleZeroMessage(firstMessage, Eth66MessageCode.GetPooledTransactions);
            HandleZeroMessage(secondMessage, Eth66MessageCode.GetPooledTransactions);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(backgroundTaskScheduler.ScheduledFulfillFuncs.Count, Is.EqualTo(2));
                Assert.That(backgroundTaskScheduler.ScheduledFulfillFuncs[1], Is.SameAs(backgroundTaskScheduler.ScheduledFulfillFuncs[0]));
                Assert.That(backgroundTaskScheduler.ScheduledRequestsHaveDelegateFields, Is.EqualTo(new[] { false, false }));
            }
        }

        [Test]
        public void Can_handle_pooled_transactions_once()
        {
            Transaction tx = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyA).TestObject;
            using PooledTransactionsMessage msg65 = new(new ArrayPoolList<MempoolTransaction>(1) { tx });
            HandleIncomingStatusMessage();
            long requestId = RequestTransaction(tx);
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage msg66 = new(requestId, msg65);

            HandleZeroMessage(msg66, Eth66MessageCode.PooledTransactions);
            HandleZeroMessage(msg66, Eth66MessageCode.PooledTransactions);

            _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        }

        [Test]
        public void Partial_pooled_response_reports_the_undelivered_transactions()
        {
            Transaction first = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyA).TestObject;
            Transaction missing = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyB).TestObject;
            Transaction missingSecond = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyC).TestObject;
            Transaction last = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyD).TestObject;
            List<ValueHash256> notified = [];
            List<long> notifiedGenerations = [];
            int notificationCount = 0;
            _transactionPool.When(pool => pool.NotifyUndelivered(
                Arg.Any<ReadOnlyMemory<ValueHash256>>(),
                Arg.Any<ReadOnlyMemory<long>>(),
                _handler)).Do(callInfo =>
            {
                notificationCount++;
                notified.AddRange(callInfo.Arg<ReadOnlyMemory<ValueHash256>>().ToArray());
                notifiedGenerations.AddRange(callInfo.Arg<ReadOnlyMemory<long>>().ToArray());
            });
            HandleIncomingStatusMessage();
            HandleTrackedMessages(first.Hash!.ValueHash256, missing.Hash!.ValueHash256, missingSecond.Hash!.ValueHash256, last.Hash!.ValueHash256);
            long requestId = _session.ReceivedCalls().SelectMany(static call => call.GetArguments().OfType<GetPooledTransactionsMessage66>()).Last().RequestId;
            using PooledTransactionsMessage msg65 = new(new ArrayPoolList<MempoolTransaction>(2) { first, last });
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage msg66 = new(requestId, msg65);

            HandleZeroMessage(msg66, Eth66MessageCode.PooledTransactions);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(notificationCount, Is.EqualTo(1));
                Assert.That(notified, Is.EqualTo(new[] { missing.Hash!.ValueHash256, missingSecond.Hash!.ValueHash256 }));
                Assert.That(notifiedGenerations, Is.EqualTo(new[] { 2L, 3L }));
            }
            _transactionPool.DidNotReceive().NotifyUndelivered(first.Hash!.ValueHash256, _handler, Arg.Any<long>());
            _transactionPool.DidNotReceive().NotifyUndelivered(last.Hash!.ValueHash256, _handler, Arg.Any<long>());
        }

        [Test]
        public void Partial_pooled_response_matches_a_frame_tx_by_its_full_hash()
        {
            Transaction frame = FrameTxTestFrames.FrameTx(FrameTxTestFrames.SelfVerify(), FrameTxTestFrames.Execution());
            frame.Hash = frame.CalculateHash();
            ValueHash256 frameFullHash = FrameTxHash.GetFullHash(frame).ValueHash256;
            Transaction missing = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyB).TestObject;
            Transaction last = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyD).TestObject;
            List<ValueHash256> notified = [];
            _transactionPool.When(pool => pool.NotifyUndelivered(Arg.Any<ValueHash256>(), _handler, Arg.Any<long>()))
                .Do(callInfo => notified.Add(callInfo.Arg<ValueHash256>()));
            _transactionPool.When(pool => pool.NotifyUndelivered(
                Arg.Any<ReadOnlyMemory<ValueHash256>>(),
                Arg.Any<ReadOnlyMemory<long>>(),
                _handler)).Do(callInfo => notified.AddRange(callInfo.Arg<ReadOnlyMemory<ValueHash256>>().ToArray()));
            HandleIncomingStatusMessage();
            HandleTrackedMessages(frameFullHash, missing.Hash!.ValueHash256, last.Hash!.ValueHash256);
            long requestId = _session.ReceivedCalls().SelectMany(static call => call.GetArguments().OfType<GetPooledTransactionsMessage66>()).Last().RequestId;
            using PooledTransactionsMessage msg65 = new(new ArrayPoolList<MempoolTransaction>(2) { frame, last });
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage msg66 = new(requestId, msg65);

            HandleZeroMessage(msg66, Eth66MessageCode.PooledTransactions);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frameFullHash, Is.Not.EqualTo(frame.Hash!.ValueHash256));
                Assert.That(notified, Is.EqualTo(new[] { missing.Hash!.ValueHash256 }));
            }
        }

        [Test]
        public async Task Pooled_response_defers_omission_analysis_and_reporting_to_the_scheduler()
        {
            RecordingBackgroundTaskScheduler scheduler = new() { Defer = true };
            _handler.Dispose();
            _handler = CreateHandler(scheduler);
            HandleIncomingStatusMessage();

            Transaction delivered = Build.A.Transaction.SignedAndResolved().TestObject;
            ValueHash256 missingHash = TestItem.KeccakA.ValueHash256;
            Hash256 deliveredHashValue = delivered.Hash ?? throw new InvalidOperationException("Test transaction hash was not calculated.");
            ValueHash256 deliveredHash = deliveredHashValue.ValueHash256;

            ValueHash256 notifiedHash = default;
            long notifiedGeneration = 0;
            int notificationCount = 0;
            const long missingGeneration = 41;
            const long deliveredGeneration = 42;
            _transactionPool.NotifyAboutTx(
                Arg.Is<ValueHash256>(hash => hash == missingHash),
                Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>(),
                out Arg.Any<long>())
                .Returns(callInfo =>
                {
                    callInfo[2] = missingGeneration;
                    return AnnounceResult.RequestRequired;
                });
            _transactionPool.NotifyAboutTx(
                Arg.Is<ValueHash256>(hash => hash == deliveredHash),
                Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>(),
                out Arg.Any<long>())
                .Returns(callInfo =>
                {
                    callInfo[2] = deliveredGeneration;
                    return AnnounceResult.RequestRequired;
                });
            _transactionPool.When(pool => pool.NotifyUndelivered(Arg.Any<ValueHash256>(), _handler, Arg.Any<long>())).Do(callInfo =>
            {
                notificationCount++;
                notifiedHash = callInfo.Arg<ValueHash256>();
                notifiedGeneration = callInfo.ArgAt<long>(2);
            });
            using NewPooledTransactionHashesMessage announcement = new(new[] { TestItem.KeccakA, deliveredHashValue }.ToPooledList());
            HandleZeroMessage(announcement, Eth65MessageCode.NewPooledTransactionHashes);
            long requestId = _session.ReceivedCalls().SelectMany(static call => call.GetArguments().OfType<GetPooledTransactionsMessage66>()).Last().RequestId;
            using PooledTransactionsMessage msg65 = new(new ArrayPoolList<MempoolTransaction>(1) { delivered });
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage msg66 = new(requestId, msg65);

            HandleZeroMessage(msg66, Eth66MessageCode.PooledTransactions);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(notificationCount, Is.Zero);
                _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
            }

            await scheduler.RunNext(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(notificationCount, Is.EqualTo(1));
                _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
                Assert.That(notifiedHash, Is.EqualTo(missingHash));
                Assert.That(notifiedGeneration, Is.EqualTo(missingGeneration));
            }
        }

        [Test]
        public void Complete_pooled_response_reports_nothing_undelivered()
        {
            Transaction tx = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyA).TestObject;
            using PooledTransactionsMessage msg65 = new(new ArrayPoolList<MempoolTransaction>(1) { tx });
            HandleIncomingStatusMessage();
            long requestId = RequestTransaction(tx);
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage msg66 = new(requestId, msg65);

            HandleZeroMessage(msg66, Eth66MessageCode.PooledTransactions);

            _transactionPool.DidNotReceive().NotifyUndelivered(Arg.Any<ValueHash256>(), _handler, Arg.Any<long>());
            _transactionPool.DidNotReceive().NotifyUndelivered(Arg.Any<ReadOnlyMemory<ValueHash256>>(), Arg.Any<ReadOnlyMemory<long>>(), _handler);
        }

        [Test]
        public void Empty_pooled_response_reports_all_requested_transactions_as_undelivered()
        {
            Transaction first = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyA).TestObject;
            Transaction second = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyB).TestObject;
            List<ValueHash256> notified = [];
            List<long> notifiedGenerations = [];
            int notificationCount = 0;
            _transactionPool.When(pool => pool.NotifyUndelivered(
                Arg.Any<ReadOnlyMemory<ValueHash256>>(),
                Arg.Any<ReadOnlyMemory<long>>(),
                _handler)).Do(callInfo =>
            {
                notificationCount++;
                notified.AddRange(callInfo.Arg<ReadOnlyMemory<ValueHash256>>().ToArray());
                notifiedGenerations.AddRange(callInfo.Arg<ReadOnlyMemory<long>>().ToArray());
            });
            HandleIncomingStatusMessage();
            HandleTrackedMessages(first.Hash!.ValueHash256, second.Hash!.ValueHash256);
            long requestId = _session.ReceivedCalls().SelectMany(static call => call.GetArguments().OfType<GetPooledTransactionsMessage66>()).Last().RequestId;
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage msg66 = new(
                requestId,
                new PooledTransactionsMessage(IOwnedReadOnlyList<MempoolTransaction>.Empty));

            HandleZeroMessage(msg66, Eth66MessageCode.PooledTransactions);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(notificationCount, Is.EqualTo(1));
                Assert.That(notified, Is.EqualTo(new[] { first.Hash!.ValueHash256, second.Hash!.ValueHash256 }));
                Assert.That(notifiedGenerations, Is.EqualTo(new[] { 1L, 2L }));
            }
            _transactionPool.DidNotReceive().NotifyUndelivered(Arg.Any<ValueHash256>(), _handler, Arg.Any<long>());
        }

        [Test]
        public void Out_of_order_partial_pooled_response_reports_nothing_undelivered()
        {
            Transaction first = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyA).TestObject;
            Transaction second = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyB).TestObject;
            Transaction third = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyC).TestObject;
            HandleIncomingStatusMessage();
            HandleTrackedMessages(first.Hash!.ValueHash256, second.Hash!.ValueHash256, third.Hash!.ValueHash256);
            long requestId = _session.ReceivedCalls().SelectMany(static call => call.GetArguments().OfType<GetPooledTransactionsMessage66>()).Last().RequestId;
            using PooledTransactionsMessage msg65 = new(new ArrayPoolList<MempoolTransaction>(2) { second, first });
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage msg66 = new(requestId, msg65);

            Assert.That(() => HandleZeroMessage(msg66, Eth66MessageCode.PooledTransactions), Throws.Nothing);
            _transactionPool.DidNotReceive().NotifyUndelivered(Arg.Any<ValueHash256>(), _handler, Arg.Any<long>());
            _transactionPool.DidNotReceive().NotifyUndelivered(Arg.Any<ReadOnlyMemory<ValueHash256>>(), Arg.Any<ReadOnlyMemory<long>>(), _handler);
        }

        [Test]
        public void Size_limited_pooled_response_leaves_suffix_for_ordinary_announcement()
        {
            Transaction delivered = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyA).TestObject;
            Transaction suffix = Build.A.Transaction.Signed(new EthereumEcdsa(1), TestItem.PrivateKeyB).TestObject;
            HandleIncomingStatusMessage();
            HandleTrackedMessages(delivered.Hash!.ValueHash256, suffix.Hash!.ValueHash256);
            long requestId = _session.ReceivedCalls().SelectMany(static call => call.GetArguments().OfType<GetPooledTransactionsMessage66>()).Last().RequestId;
            using PooledTransactionsMessage msg65 = new(new ArrayPoolList<MempoolTransaction>(1) { delivered });
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage msg66 = new(requestId, msg65);

            HandleZeroMessage(msg66, Eth66MessageCode.PooledTransactions);

            _transactionPool.DidNotReceive().NotifyUndelivered(Arg.Any<ValueHash256>(), _handler, Arg.Any<long>());
            _transactionPool.DidNotReceive().NotifyUndelivered(Arg.Any<ReadOnlyMemory<ValueHash256>>(), Arg.Any<ReadOnlyMemory<long>>(), _handler);
            using NewPooledTransactionHashesMessage announcement = new(new[] { suffix.Hash! }.ToPooledList());
            HandleZeroMessage(announcement, Eth65MessageCode.NewPooledTransactionHashes);

            _session.Received(1).DeliverMessage(Arg.Is<GetPooledTransactionsMessage66>(message =>
                message.EthMessage.Hashes.Count == 1));
            GetPooledTransactionsMessage66 suffixRequest = _session.ReceivedCalls()
                .SelectMany(static call => call.GetArguments().OfType<GetPooledTransactionsMessage66>())
                .Last();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(suffixRequest.EthMessage.Hashes, Has.Count.EqualTo(1));
                Assert.That(suffixRequest.EthMessage.Hashes[0], Is.EqualTo(suffix.Hash!.ValueHash256));
            }
            using PooledTransactionsMessage suffixResponse65 = new(new ArrayPoolList<MempoolTransaction>(1) { suffix });
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage suffixResponse66 = new(suffixRequest.RequestId, suffixResponse65);

            HandleZeroMessage(suffixResponse66, Eth66MessageCode.PooledTransactions);

            _transactionPool.Received(1).SubmitTx(
                Arg.Is<MempoolTransaction>(transaction => transaction.Hash == suffix.Hash),
                Arg.Any<TxHandlingOptions>());
        }

        [Test]
        public void Legacy_response_id_survives_optional_snapshot_eviction()
        {
            Transaction first = Build.A.Transaction.WithNonce(0UL).SignedAndResolved().TestObject;
            HandleIncomingStatusMessage();
            long requestId = RequestTransaction(first);
            for (ulong nonce = 1; nonce <= 64; nonce++)
            {
                RequestTransaction(Build.A.Transaction.WithNonce(nonce).SignedAndResolved().TestObject);
            }

            using PooledTransactionsMessage msg65 = new(new ArrayPoolList<MempoolTransaction>(1) { first });
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage msg66 = new(requestId, msg65);

            HandleZeroMessage(msg66, Eth66MessageCode.PooledTransactions);

            _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        }

        private long RequestTransaction(Transaction tx)
        {
            _handler.HandleMessage(PooledTransactionRequestMessage.New(tx.Hash!));
            return _session.ReceivedCalls().SelectMany(call => call.GetArguments().OfType<GetPooledTransactionsMessage66>()).Last().RequestId;
        }

        private void HandleTrackedMessages(params ValueHash256[] hashes)
        {
            long[] generations = Enumerable.Range(1, hashes.Length).Select(static generation => (long)generation).ToArray();
            _handler.HandleMessages(hashes, generations);
        }

        [Test]
        public void Unsolicited_pooled_response_is_not_decoded()
        {
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage response = new(
                1111, new PooledTransactionsMessage(IOwnedReadOnlyList<MempoolTransaction>.Empty));
            using DisposableByteBuffer packet = _svc.ZeroSerialize(response).AsDisposable();
            packet.EnsureWritable(1);
            packet.WriteByte(0);
            packet.ReadByte();
            HandleIncomingStatusMessage();

            Assert.That(() => _handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = Eth66MessageCode.PooledTransactions }), Throws.Nothing);
            _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        }

        public enum BudgetMessageKind { Broadcast, CorrelatedPooled, UncorrelatedPooled }

        [Test]
        public void Transaction_count_budget_rejects_before_decoding([Values] bool pooledResponse, [Values] bool malformed)
        {
            RecordingBackgroundTaskScheduler scheduler = new() { Defer = true };
            _handler.Dispose();
            _handler = CreateHandler(scheduler);
            HandleIncomingStatusMessage();
            using CompositeDisposable reservations = [];
            ReserveAllButOneMessage(scheduler, reservations);
            const int count = 16;
            byte[] transaction = malformed ? [0xc0] : [0xc9, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x1b, 0x01, 0x01];
            using DisposableByteBuffer packet = Unpooled.Buffer(256).AsDisposable();
            byte[] transactions = RlpTestHelper.EncodeSequence(Enumerable.Repeat(transaction, count).ToArray());
            if (pooledResponse)
            {
                long requestId = RequestTransaction(Build.A.Transaction.SignedAndResolved().TestObject);
                transactions = RlpTestHelper.EncodeSequence(Rlp.Encode(requestId), transactions);
            }
            packet.WriteBytes(transactions);

            Assert.That(() => _handler.HandleMessage(new NettyBufferPacket(packet)
            {
                PacketType = (byte)(pooledResponse ? Eth66MessageCode.PooledTransactions : Eth62MessageCode.Transactions)
            }), Throws.Nothing);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(scheduler.ScheduledFulfillFuncs, Is.Empty);
                _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
            }
            using InboundTransactionBudget.Reservation? available = new InboundTransactionBudget(scheduler).TryReserve(1);
            Assert.That(available, Is.Not.Null);
        }

        [Test]
        public void Transaction_budget_charges_larger_of_wire_bytes_and_count([Values(0, 1, 16, 16384)] int count, [Values(1, 65536)] int bytes)
        {
            InboundTransactionBudget budget = new(new RecordingBackgroundTaskScheduler());
            int charge = Math.Max(InboundTransactionBudget.MinimumCharge, Math.Max(bytes, count * InboundTransactionBudget.TransactionCharge));
            using InboundTransactionBudget.Reservation? reservation = budget.TryReserve(bytes, count);
            Assert.That(reservation, Is.Not.Null);
            using InboundTransactionBudget.Reservation? remaining = budget.TryReserve(InboundTransactionBudget.PeerLimit - charge);
            Assert.That(remaining, Is.Not.Null);
            using InboundTransactionBudget.Reservation? excess = budget.TryReserve(1);
            Assert.That(excess, Is.Null);
        }

        [Test]
        public void Transaction_count_charge_cannot_overflow()
        {
            InboundTransactionBudget budget = new(new RecordingBackgroundTaskScheduler());
            Assert.That(budget.TryReserve(1, int.MaxValue), Is.Null);
            using InboundTransactionBudget.Reservation? available = budget.TryReserve(InboundTransactionBudget.PeerLimit);
            Assert.That(available, Is.Not.Null);
        }

        [Test]
        public async Task Budget_rejection_excludes_correlated_responses_from_flood_sampling(
            [Values] bool peerLimit, [Values] BudgetMessageKind messageKind, [Values] bool malformed)
        {
            bool pooledResponse = messageKind != BudgetMessageKind.Broadcast;
            RecordingBackgroundTaskScheduler scheduler = new() { Defer = true };
            _handler.Dispose();
            _handler = CreateHandler(scheduler);
            HandleIncomingStatusMessage();
            Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;
            long requestId = RequestTransaction(tx);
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
                using P2PMessage response = pooledResponse
                    ? new Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage(
                        messageKind == BudgetMessageKind.UncorrelatedPooled ? requestId ^ 1 : requestId,
                        new PooledTransactionsMessage(new ArrayPoolList<MempoolTransaction>(1) { tx }))
                    : new TransactionsMessage(IOwnedReadOnlyList<MempoolTransaction>.Empty);
                using DisposableByteBuffer packet = (pooledResponse
                    ? _svc.ZeroSerialize((Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage)response)
                    : _svc.ZeroSerialize((TransactionsMessage)response)).AsDisposable();
                if (malformed)
                {
                    packet.EnsureWritable(1);
                    packet.WriteByte(0);
                }
                packet.ReadByte();

                Assert.That(() => _handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = (byte)response.PacketType }), Throws.Nothing);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(_handler.RequestedPooledTransactionHashes, Is.EqualTo(messageKind == BudgetMessageKind.CorrelatedPooled ? 0 : 1));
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
        public async Task Queued_transaction_holds_budget_until_submission_finishes([Values] bool cancelled)
        {
            RecordingBackgroundTaskScheduler scheduler = new() { Defer = true };
            _handler.Dispose();
            _handler = CreateHandler(scheduler);
            HandleIncomingStatusMessage();
            using CompositeDisposable reservations = [];
            ReserveAllButOneMessage(scheduler, reservations);
            Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage response = new(
                RequestTransaction(tx), new PooledTransactionsMessage(new MempoolTransaction[] { tx }.ToPooledList()));

            HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);
            Assert.That(new InboundTransactionBudget(scheduler).TryReserve(1), Is.Null);
            await scheduler.Drain(new CancellationToken(cancelled));
            using InboundTransactionBudget.Reservation available = new InboundTransactionBudget(scheduler).TryReserve(1)!;
            Assert.That(available, Is.Not.Null);
            _transactionPool.Received(cancelled ? 0 : 1).SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        }

        [Test]
        public async Task Rescheduling_keeps_transaction_budget_reserved()
        {
            RecordingBackgroundTaskScheduler scheduler = new() { Defer = true };
            _handler.Dispose();
            _handler = CreateHandler(scheduler);
            HandleIncomingStatusMessage();
            using CompositeDisposable reservations = [];
            ReserveAllButOneMessage(scheduler, reservations);
            Transaction first = Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject;
            Transaction second = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
            using CancellationTokenSource cancellation = new();
            _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>()).Returns(_ =>
            {
                cancellation.Cancel();
                return AcceptTxResult.Accepted;
            });
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage response = new(
                RequestTransaction(first), new PooledTransactionsMessage(new MempoolTransaction[] { first, second }.ToPooledList()));
            HandleZeroMessage(response, Eth66MessageCode.PooledTransactions);

            await scheduler.RunNext(cancellation.Token);
            Assert.That(new InboundTransactionBudget(scheduler).TryReserve(1), Is.Null);
            _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
            await scheduler.Drain(CancellationToken.None);
            using InboundTransactionBudget.Reservation available = new InboundTransactionBudget(scheduler).TryReserve(1)!;
            Assert.That(available, Is.Not.Null);
            _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        }

        private static void ReserveAllButOneMessage(IBackgroundTaskScheduler scheduler, CompositeDisposable reservations)
        {
            for (int i = 0; i < InboundTransactionBudget.GlobalLimit / InboundTransactionBudget.PeerLimit - 1; i++)
                new InboundTransactionBudget(scheduler).TryReserve(InboundTransactionBudget.PeerLimit)!.AddTo(reservations);
            new InboundTransactionBudget(scheduler).TryReserve(InboundTransactionBudget.PeerLimit - InboundTransactionBudget.MinimumCharge)!.AddTo(reservations);
        }

        [Test]
        public void Rejected_or_malformed_response_releases_budget([Values] bool malformed)
        {
            RecordingBackgroundTaskScheduler scheduler = new() { Reject = true };
            _handler.Dispose();
            _handler = CreateHandler(scheduler);
            HandleIncomingStatusMessage();
            Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;
            using Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage response = new(
                RequestTransaction(tx), new PooledTransactionsMessage(IOwnedReadOnlyList<MempoolTransaction>.Empty));
            using DisposableByteBuffer packet = _svc.ZeroSerialize(response).AsDisposable();
            if (malformed)
            {
                packet.EnsureWritable(1);
                packet.WriteByte(0);
            }
            packet.ReadByte();
            Action receive = () => _handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = Eth66MessageCode.PooledTransactions });
            if (malformed)
                Assert.That(receive, Throws.Exception);
            else
                Assert.That(receive, Throws.Nothing);

            FieldInfo? snapshotsField = typeof(Eth66ProtocolHandler).GetField(
                "_pooledTransactionSnapshots", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(snapshotsField, Is.Not.Null);
            if (snapshotsField is null)
            {
                return;
            }
            if (snapshotsField.GetValue(_handler) is not PooledTransactionRequests snapshots)
            {
                Assert.Fail("The pooled transaction snapshot registry was not available.");
                return;
            }
            Assert.That(snapshots.TryGetLease(response.RequestId, out _), Is.False);

            using CompositeDisposable reservations = [];
            for (int i = 0; i < InboundTransactionBudget.GlobalLimit / InboundTransactionBudget.PeerLimit; i++)
            {
                InboundTransactionBudget.Reservation? reservation = new InboundTransactionBudget(scheduler).TryReserve(InboundTransactionBudget.PeerLimit);
                Assert.That(reservation, Is.Not.Null);
                reservation!.AddTo(reservations);
            }
        }

        [Test]
        public void Transaction_budget_is_shared_and_released_with_owned_list([Values] bool sharedBudgetFull)
        {
            RecordingBackgroundTaskScheduler scheduler = new();
            InboundTransactionBudget budget = new(scheduler);
            using InboundTransactionBudget.Reservation reservation = budget.TryReserve(InboundTransactionBudget.PeerLimit)!;
            IOwnedReadOnlyList<MempoolTransaction> transactions = Substitute.For<IOwnedReadOnlyList<MempoolTransaction>>();
            reservation.Attach(transactions);
            using CompositeDisposable otherPeers = [];
            if (sharedBudgetFull)
            {
                for (int i = 1; i < InboundTransactionBudget.GlobalLimit / InboundTransactionBudget.PeerLimit; i++)
                    new InboundTransactionBudget(scheduler).TryReserve(InboundTransactionBudget.PeerLimit)!.AddTo(otherPeers);
            }
            using InboundTransactionBudget.Reservation? excess = budget.TryReserve(1);
            using InboundTransactionBudget.Reservation? anotherPeer = new InboundTransactionBudget(scheduler).TryReserve(1);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(excess, Is.Null);
                Assert.That(anotherPeer is null, Is.EqualTo(sharedBudgetFull));
            }
            reservation.Dispose();
            reservation.Dispose();
            using InboundTransactionBudget.Reservation replacement = budget.TryReserve(InboundTransactionBudget.PeerLimit)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(replacement, Is.Not.Null);
                transactions.Received(1).Dispose();
            }
        }

        [Test]
        public void Transaction_budget_limits_all_peers_but_not_other_schedulers()
        {
            RecordingBackgroundTaskScheduler scheduler = new();
            using CompositeDisposable reservations = [];
            for (int i = 0; i < InboundTransactionBudget.GlobalLimit / InboundTransactionBudget.PeerLimit; i++)
                new InboundTransactionBudget(scheduler).TryReserve(InboundTransactionBudget.PeerLimit)!.AddTo(reservations);
            using InboundTransactionBudget.Reservation independent = new InboundTransactionBudget(new RecordingBackgroundTaskScheduler()).TryReserve(1)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(new InboundTransactionBudget(scheduler).TryReserve(1), Is.Null);
                Assert.That(independent, Is.Not.Null);
            }
        }

        [Test]
        public void Concurrent_transaction_reservations_respect_both_limits([Values(1, 2, 8)] int peers)
        {
            RecordingBackgroundTaskScheduler scheduler = new();
            InboundTransactionBudget[] budgets = new InboundTransactionBudget[peers];
            for (int i = 0; i < peers; i++) budgets[i] = new(scheduler);
            const int charge = InboundTransactionBudget.PeerLimit / 4;

            for (int round = 0; round < 32; round++)
            {
                InboundTransactionBudget.Reservation?[] reservations = new InboundTransactionBudget.Reservation?[128];
                try
                {
                    Parallel.For(0, reservations.Length, i => reservations[i] = budgets[i % peers].TryReserve(charge));
                    int[] admitted = new int[peers];
                    for (int i = 0; i < reservations.Length; i++)
                        if (reservations[i] is not null) admitted[i % peers] += charge;
                    Assert.That(admitted, Is.All.LessThanOrEqualTo(InboundTransactionBudget.PeerLimit));
                    Assert.That(admitted.Sum(), Is.EqualTo(Math.Min(peers * InboundTransactionBudget.PeerLimit, InboundTransactionBudget.GlobalLimit)));
                }
                finally
                {
                    Parallel.ForEach(reservations, reservation => reservation?.Dispose());
                }
            }
        }

        [Test]
        public async Task Concurrent_reserve_release_and_rollback_preserve_capacity()
        {
            const int workers = 8;
            const int peers = 4;
            RecordingBackgroundTaskScheduler scheduler = new();
            using CompositeDisposable held = [];
            for (int i = 0; i < 3; i++)
                new InboundTransactionBudget(scheduler).TryReserve(InboundTransactionBudget.PeerLimit)!.AddTo(held);
            using InboundTransactionBudget.Reservation blockedSlot = new InboundTransactionBudget(scheduler).TryReserve(InboundTransactionBudget.PeerLimit)!;
            using Barrier start = new(workers, _ => blockedSlot.Dispose());
            InboundTransactionBudget[] budgets = new InboundTransactionBudget[peers];
            for (int i = 0; i < peers; i++) budgets[i] = new(scheduler);
            int[] peerBytes = new int[peers];
            int sharedBytes = 0;

            await Task.WhenAll(Enumerable.Range(0, workers).Select(worker => Task.Factory.StartNew(() =>
            {
                int peer = worker % peers;
                InboundTransactionBudget budget = budgets[peer];
                using InboundTransactionBudget.Reservation? rejected = budget.TryReserve(InboundTransactionBudget.MinimumCharge);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(start.SignalAndWait(TimeSpan.FromSeconds(30)), Is.True);
                    Assert.That(rejected, Is.Null);
                }

                for (int i = 0; i < 2000; i++)
                {
                    int charge = InboundTransactionBudget.PeerLimit / (2 + (i + worker) % 3);
                    using InboundTransactionBudget.Reservation? reservation = budget.TryReserve(charge);
                    if (reservation is null) continue;
                    int peerTotal = Interlocked.Add(ref peerBytes[peer], charge);
                    int sharedTotal = Interlocked.Add(ref sharedBytes, charge);
                    try
                    {
                        using (Assert.EnterMultipleScope())
                        {
                            Assert.That(peerTotal, Is.LessThanOrEqualTo(InboundTransactionBudget.PeerLimit));
                            Assert.That(sharedTotal, Is.LessThanOrEqualTo(InboundTransactionBudget.PeerLimit));
                        }
                        Thread.Yield();
                    }
                    finally
                    {
                        Interlocked.Add(ref sharedBytes, -charge);
                        Interlocked.Add(ref peerBytes[peer], -charge);
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

            held.Dispose();
            foreach (InboundTransactionBudget budget in budgets)
            {
                using InboundTransactionBudget.Reservation? reservation = budget.TryReserve(InboundTransactionBudget.PeerLimit);
                Assert.That(reservation, Is.Not.Null);
                using InboundTransactionBudget.Reservation? peerExcess = budget.TryReserve(1);
                Assert.That(peerExcess, Is.Null);
            }
            using CompositeDisposable recovered = [];
            foreach (InboundTransactionBudget budget in budgets)
            {
                InboundTransactionBudget.Reservation? reservation = budget.TryReserve(InboundTransactionBudget.PeerLimit);
                Assert.That(reservation, Is.Not.Null);
                reservation!.AddTo(recovered);
            }
            using InboundTransactionBudget.Reservation? excess = new InboundTransactionBudget(scheduler).TryReserve(1);
            Assert.That(excess, Is.Null);
        }

        [Test]
        public void Shared_budget_rejection_rolls_back_peer_charge()
        {
            RecordingBackgroundTaskScheduler scheduler = new();
            InboundTransactionBudget rejectedPeer = new(scheduler);
            using (CompositeDisposable reservations = [])
            {
                for (int i = 0; i < InboundTransactionBudget.GlobalLimit / InboundTransactionBudget.PeerLimit; i++)
                    new InboundTransactionBudget(scheduler).TryReserve(InboundTransactionBudget.PeerLimit)!.AddTo(reservations);
                for (int i = 0; i < 100; i++)
                {
                    Assert.That(rejectedPeer.TryReserve(InboundTransactionBudget.PeerLimit), Is.Null);
                }
            }
            using InboundTransactionBudget.Reservation? available = rejectedPeer.TryReserve(InboundTransactionBudget.PeerLimit);
            Assert.That(available, Is.Not.Null);
        }

        [Test]
        public void Transaction_budget_rejects_charge_larger_than_remaining_capacity([Values] bool sharedLimit)
        {
            RecordingBackgroundTaskScheduler scheduler = new();
            InboundTransactionBudget budget = new(scheduler);
            using CompositeDisposable reservations = [];
            if (sharedLimit)
            {
                for (int i = 0; i < InboundTransactionBudget.GlobalLimit / InboundTransactionBudget.PeerLimit - 1; i++)
                    new InboundTransactionBudget(scheduler).TryReserve(InboundTransactionBudget.PeerLimit)!.AddTo(reservations);
            }
            InboundTransactionBudget lastPeer = sharedLimit ? new(scheduler) : budget;
            using InboundTransactionBudget.Reservation? held = lastPeer.TryReserve(InboundTransactionBudget.PeerLimit - 1);
            Assert.That(held, Is.Not.Null);
            using InboundTransactionBudget.Reservation? excess = budget.TryReserve(InboundTransactionBudget.MinimumCharge);
            Assert.That(excess, Is.Null);
        }

        [Test]
        public void Concurrent_disposal_releases_transaction_budget_once()
        {
            InboundTransactionBudget budget = new(new RecordingBackgroundTaskScheduler());
            InboundTransactionBudget.Reservation reservation = budget.TryReserve(InboundTransactionBudget.PeerLimit)!;
            Parallel.For(0, 32, _ => reservation.Dispose());
            using InboundTransactionBudget.Reservation? replacement = budget.TryReserve(InboundTransactionBudget.PeerLimit);
            Assert.That(replacement, Is.Not.Null);
            using InboundTransactionBudget.Reservation? excess = budget.TryReserve(1);
            Assert.That(excess, Is.Null);
        }

        [Test]
        public void Can_handle_get_node_data()
        {
            using GetNodeDataMessage msg63 = new(new[] { Keccak.Zero, TestItem.KeccakA }.ToPooledList());
            using Network.P2P.Subprotocols.Eth.V66.Messages.GetNodeDataMessage msg66 = new(1111, msg63);

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg66, Eth66MessageCode.GetNodeData);
            _session.Received().DeliverMessage(Arg.Any<Network.P2P.Subprotocols.Eth.V66.Messages.NodeDataMessage>());
        }

        [Test]
        public async Task Can_handle_node_data()
        {
            using NodeDataMessage msg63 = new(new ByteArrayListAdapter(ArrayPoolList<byte[]>.Empty()));
            using Network.P2P.Subprotocols.Eth.V66.Messages.NodeDataMessage msg66 = new(1111, msg63);

            _session.When((session) => session.DeliverMessage(Arg.Any<Eth66Message<GetNodeDataMessage>>())).Do(callInfo =>
            {
                Eth66Message<GetNodeDataMessage> message = (Eth66Message<GetNodeDataMessage>)callInfo[0];
                msg66.RequestId = message.RequestId;
            });

            HandleIncomingStatusMessage();
            Task task = ((ISyncPeer)_handler).GetNodeData(new List<Hash256>(new[] { Keccak.Zero }), CancellationToken.None).AddResultTo(_disposables);
            HandleZeroMessage(msg66, Eth66MessageCode.NodeData);
            await task;
        }

        [Test]
        public void Should_throw_when_receiving_unrequested_node_data()
        {
            using NodeDataMessage msg63 = new(new ByteArrayListAdapter(ArrayPoolList<byte[]>.Empty()));
            using Network.P2P.Subprotocols.Eth.V66.Messages.NodeDataMessage msg66 = new(1111, msg63);

            HandleIncomingStatusMessage();
            System.Action act = () => HandleZeroMessage(msg66, Eth66MessageCode.NodeData);
            Assert.That(act, Throws.TypeOf<SubprotocolException>());
        }

        [Test]
        public void Can_handle_get_receipts()
        {
            using GetReceiptsMessage msg63 = new(new[] { Keccak.Zero, TestItem.KeccakA }.ToPooledList());
            using Network.P2P.Subprotocols.Eth.V66.Messages.GetReceiptsMessage msg66 = new(1111, msg63);

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg66, Eth66MessageCode.GetReceipts);
            _session.Received().DeliverMessage(Arg.Any<Network.P2P.Subprotocols.Eth.V66.Messages.ReceiptsMessage>());
        }

        [Test]
        public void Serves_stored_and_decoded_receipts_with_blooms_as_decoded_ones()
        {
            (Block storedBlock, TxReceipt[] storedReceipts) = ReceiptsServingTestHelper.CreateStoredBlock(_specProvider, 3);
            TxReceipt[][] blocks = [storedReceipts, [Build.A.Receipt.WithAllFieldsFilled.TestObject]];
            Hash256[] hashes = [storedBlock.Hash!, TestItem.KeccakB];
            for (int i = 0; i < hashes.Length; i++)
            {
                _syncManager.GetReceipts(hashes[i]).Returns(blocks[i]);
            }

            _syncManager.ServeReceipts(_specProvider, storedBlock);
            Network.P2P.Subprotocols.Eth.V66.Messages.ReceiptsMessageSerializer serializer =
                new(new Network.P2P.Subprotocols.Eth.V63.Messages.ReceiptsMessageSerializer(_specProvider));
            byte[]? response = null;
            _session.When(session => session.DeliverMessage(Arg.Any<Network.P2P.Subprotocols.Eth.V66.Messages.ReceiptsMessage>()))
                .Do(call => response = serializer.SerializeToArray((Network.P2P.Subprotocols.Eth.V66.Messages.ReceiptsMessage)call[0]));
            HandleIncomingStatusMessage();

            using GetReceiptsMessage msg63 = new(hashes.ToPooledList());
            using GetReceiptsMessage66 msg66 = new(1111, msg63);
            HandleZeroMessage(msg66, Eth66MessageCode.GetReceipts);

            using Network.P2P.Subprotocols.Eth.V66.Messages.ReceiptsMessage decoded = new(1111, new ReceiptsMessage(blocks.ToPooledList<TxReceipt[]?>()));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response, Is.EqualTo(serializer.SerializeToArray(decoded)));
                _syncManager.Received(1).TryAppendReceipts(storedBlock.Hash!, Arg.Any<IRlpDecoder<TxReceipt>>(), true, Arg.Any<ArrayPoolList<byte>>());
            }
        }

        [Test]
        public void Should_throw_when_receiving_get_receipts_before_status()
        {
            using GetReceiptsMessage msg63 = new(new[] { Keccak.Zero, TestItem.KeccakA }.ToPooledList());
            using Network.P2P.Subprotocols.Eth.V66.Messages.GetReceiptsMessage msg66 = new(1111, msg63);

            System.Action act = () => HandleZeroMessage(msg66, Eth66MessageCode.GetReceipts);

            Assert.That(act, Throws.TypeOf<SubprotocolException>());
            _session.DidNotReceive().DeliverMessage(Arg.Any<Network.P2P.Subprotocols.Eth.V66.Messages.ReceiptsMessage>());
        }

        [Test]
        public async Task Can_handle_receipts()
        {
            using ReceiptsMessage msg63 = new(ArrayPoolList<TxReceipt[]?>.Empty());
            using Network.P2P.Subprotocols.Eth.V66.Messages.ReceiptsMessage msg66 = new(1111, msg63);

            _session.When((session) => session.DeliverMessage(Arg.Any<Eth66Message<GetReceiptsMessage>>())).Do(callInfo =>
            {
                Eth66Message<GetReceiptsMessage> message = (Eth66Message<GetReceiptsMessage>)callInfo[0];
                msg66.RequestId = message.RequestId;
            });

            HandleIncomingStatusMessage();
            Task task = ((ISyncPeer)_handler).GetReceipts(new List<Hash256>(new[] { Keccak.Zero }), CancellationToken.None).AddResultTo(_disposables);
            HandleZeroMessage(msg66, Eth66MessageCode.Receipts);
            await task;
        }

        [Test]
        public void Should_throw_when_receiving_unrequested_receipts()
        {
            using ReceiptsMessage msg63 = new(ArrayPoolList<TxReceipt[]?>.Empty());
            using Network.P2P.Subprotocols.Eth.V66.Messages.ReceiptsMessage msg66 = new(1111, msg63);

            HandleIncomingStatusMessage();
            System.Action act = () => HandleZeroMessage(msg66, Eth66MessageCode.Receipts);
            Assert.That(act, Throws.TypeOf<SubprotocolException>());
        }

        [Test]
        public void Should_reject_unrequested_response_before_decoding(
            [Values(Eth66MessageCode.BlockHeaders, Eth66MessageCode.BlockBodies, Eth66MessageCode.Receipts, Eth66MessageCode.NodeData)] int messageCode)
        {
            HandleIncomingStatusMessage();
            UndecodableResponse.AssertRejectedAsUnrequested(_handler.HandleMessage, messageCode);
        }

        [Test]
        public async Task Should_discard_expired_undecodable_response_before_decoding(
            [Values(Eth66MessageCode.BlockHeaders, Eth66MessageCode.BlockBodies, Eth66MessageCode.Receipts, Eth66MessageCode.NodeData)] int messageCode)
        {
            HandleIncomingStatusMessage();
            Task responseTask;
            long requestId;

            switch (messageCode)
            {
                case Eth66MessageCode.BlockHeaders:
                    Eth66Message<GetBlockHeadersMessage>? headersRequest = null;
                    _session.When(session => session.DeliverMessage(Arg.Any<Eth66Message<GetBlockHeadersMessage>>()))
                        .Do(callInfo => headersRequest = (Eth66Message<GetBlockHeadersMessage>)callInfo[0]);
                    responseTask = ((ISyncPeer)_handler).GetBlockHeaders(1, 1, 1, CancellationToken.None);
                    Assert.That(SpinWait.SpinUntil(() => headersRequest is not null, 1000), Is.True);
                    requestId = headersRequest!.RequestId;
                    Expire(GetDictionary<GetBlockHeadersMessage66, IOwnedReadOnlyList<BlockHeader>>(_handler, "_headersRequests66"), requestId);
                    break;
                case Eth66MessageCode.BlockBodies:
                    Eth66Message<GetBlockBodiesMessage>? bodiesRequest = null;
                    _session.When(session => session.DeliverMessage(Arg.Any<Eth66Message<GetBlockBodiesMessage>>()))
                        .Do(callInfo => bodiesRequest = (Eth66Message<GetBlockBodiesMessage>)callInfo[0]);
                    responseTask = ((ISyncPeer)_handler).GetBlockBodies([Keccak.Zero], CancellationToken.None);
                    Assert.That(SpinWait.SpinUntil(() => bodiesRequest is not null, 1000), Is.True);
                    requestId = bodiesRequest!.RequestId;
                    Expire(GetDictionary<GetBlockBodiesMessage66, (OwnedBlockBodies, long)>(_handler, "_bodiesRequests66"), requestId);
                    break;
                case Eth66MessageCode.Receipts:
                    Eth66Message<GetReceiptsMessage>? receiptsRequest = null;
                    _session.When(session => session.DeliverMessage(Arg.Any<Eth66Message<GetReceiptsMessage>>()))
                        .Do(callInfo => receiptsRequest = (Eth66Message<GetReceiptsMessage>)callInfo[0]);
                    responseTask = ((ISyncPeer)_handler).GetReceipts([Keccak.Zero], CancellationToken.None);
                    Assert.That(SpinWait.SpinUntil(() => receiptsRequest is not null, 1000), Is.True);
                    requestId = receiptsRequest!.RequestId;
                    Expire(GetDictionary<GetReceiptsMessage66, (IOwnedReadOnlyList<TxReceipt[]?>, long)>(_handler, "_receiptsRequests66"), requestId);
                    break;
                case Eth66MessageCode.NodeData:
                    Eth66Message<GetNodeDataMessage>? nodeDataRequest = null;
                    _session.When(session => session.DeliverMessage(Arg.Any<Eth66Message<GetNodeDataMessage>>()))
                        .Do(callInfo => nodeDataRequest = (Eth66Message<GetNodeDataMessage>)callInfo[0]);
                    responseTask = ((ISyncPeer)_handler).GetNodeData([Keccak.Zero], CancellationToken.None);
                    Assert.That(SpinWait.SpinUntil(() => nodeDataRequest is not null, 1000), Is.True);
                    requestId = nodeDataRequest!.RequestId;
                    Expire(GetDictionary<GetNodeDataMessage66, IByteArrayList>(_handler, "_nodeDataRequests66"), requestId);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(messageCode), messageCode, null);
            }

            using PooledBufferLeakDetector detector = new();
            HandleUndecodableResponse(messageCode, requestId, detector);
            Assert.That(() => HandleUndecodableResponse(messageCode, requestId, detector), Throws.TypeOf<SubprotocolException>());
            Assert.That(() => HandleUndecodableResponse(messageCode, requestId + 1, detector), Throws.TypeOf<SubprotocolException>());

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


        [TestCase(0, 0)]
        [TestCase(1, 1)]
        [TestCase(256, 1)]
        [TestCase(257, 2)]
        [TestCase(512, 2)]
        [TestCase(1000, 4)]
        [TestCase(10000, 40)]
        public void should_request_in_GetPooledTransactionsMessage_up_to_256_txs(int numberOfTransactions, int expectedNumberOfMessages)
        {
            const int maxNumberOfTxsInOneMsg = 256;

            _handler = new Eth66ProtocolHandler(
                _session,
                _svc,
                new NodeStatsManager(_timerFactory, LimboLogs.Instance),
                _syncManager,
                RunImmediatelyScheduler.Instance,
                _transactionPool,
                _gossipPolicy,
                new ForkInfo(_specProvider, _syncManager),
                LimboLogs.Instance);

            using ArrayPoolList<Hash256> hashes = new(numberOfTransactions);

            for (int i = 0; i < numberOfTransactions; i++)
            {
                hashes.Add(new Hash256(i.ToString("X64")));
            }

            using NewPooledTransactionHashesMessage hashesMsg = new(hashes);
            HandleIncomingStatusMessage();
            HandleZeroMessage(hashesMsg, Eth65MessageCode.NewPooledTransactionHashes);

            _session.Received(expectedNumberOfMessages)
                .DeliverMessage(Arg.Is<Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage>(m =>
                    m.EthMessage.Hashes.Count == maxNumberOfTxsInOneMsg ||
                    m.EthMessage.Hashes.Count == numberOfTransactions % maxNumberOfTxsInOneMsg
                ));
        }

        [Test]
        public void Should_send_single_retry_without_registering_another_retry()
        {
            _transactionPool.ClearReceivedCalls();

            _handler.HandleMessage(PooledTransactionRequestMessage.New(TestItem.KeccakA));

            _session.Received(1).DeliverMessage(Arg.Is<GetPooledTransactionsMessage66>(m =>
                m.EthMessage.Hashes.Count == 1 && m.EthMessage.Hashes[0] == TestItem.KeccakA));
            _transactionPool.DidNotReceive().NotifyAboutTx(
                Arg.Any<ValueHash256>(),
                Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>(),
                out Arg.Any<long>());
        }

        private void HandleZeroMessage<T>(T msg, int messageCode) where T : P2PMessage
        {
            using DisposableByteBuffer getBlockHeadersPacket = _svc.ZeroSerialize(msg).AsDisposable();
            getBlockHeadersPacket.ReadByte();
            _handler.HandleMessage(new NettyBufferPacket(getBlockHeadersPacket) { PacketType = (byte)messageCode });
        }

        private static MessageDictionary<TMsg, TData> GetDictionary<TMsg, TData>(Eth66ProtocolHandler handler, string fieldName)
            where TMsg : P2PMessage, IEth66Message
        {
            FieldInfo field = typeof(Eth66ProtocolHandler).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!;
            return (MessageDictionary<TMsg, TData>)field.GetValue(handler)!;
        }

        private static void Expire<TMsg, TData>(MessageDictionary<TMsg, TData> dictionary, long requestId)
            where TMsg : P2PMessage, IEth66Message
        {
            FieldInfo thresholdField = typeof(MessageDictionary<TMsg, TData>).GetField("_oldRequestThreshold", BindingFlags.Instance | BindingFlags.NonPublic)!;
            thresholdField.SetValue(dictionary, TimeSpan.Zero);
            Assert.That(SpinWait.SpinUntil(() => dictionary.TryExpireRequest(requestId), TimeSpan.FromSeconds(1)), Is.True);
        }

        private void HandleUndecodableResponse(int messageCode, long requestId, PooledBufferLeakDetector detector)
        {
            using DisposableByteBuffer source = UndecodableResponse.Create(requestId).AsDisposable();
            using DisposableByteBuffer content = detector.Allocator.Buffer(source.ReadableBytes).AsDisposable();
            content.WriteBytes(source, source.ReaderIndex, source.ReadableBytes);
            _handler.HandleMessage(new NettyBufferPacket(content) { PacketType = (byte)messageCode });
        }

        private void HandleIncomingStatusMessage()
        {
            using StatusMessage statusMsg = new();
            statusMsg.GenesisHash = _genesisBlock.Hash;
            statusMsg.BestHash = _genesisBlock.Hash;

            using DisposableByteBuffer statusPacket = _svc.ZeroSerialize(statusMsg).AsDisposable();
            statusPacket.ReadByte();
            _handler.HandleMessage(new NettyBufferPacket(statusPacket) { PacketType = 0 });
        }

        internal sealed class RecordingBackgroundTaskScheduler : IBackgroundTaskScheduler
        {
            public bool Defer { get; init; }
            public bool Reject { get; init; }
            private readonly Queue<Func<CancellationToken, Task>> _pending = new();

            public Task RunNext(CancellationToken cancellationToken) => _pending.Dequeue()(cancellationToken);

            public async Task Drain(CancellationToken cancellationToken)
            {
                while (_pending.TryDequeue(out Func<CancellationToken, Task>? pending))
                    await pending(cancellationToken);
            }

            public List<Delegate> ScheduledFulfillFuncs { get; } = [];
            public List<bool> ScheduledRequestsHaveDelegateFields { get; } = [];

            public bool TryScheduleTask<TReq>(TReq request, Func<TReq, CancellationToken, Task> fulfillFunc, TimeSpan? timeout = null)
                where TReq : notnull, IBackgroundTaskRequest<TReq>
            {
                if (Reject) return false;
                ScheduledRequestsHaveDelegateFields.Add(HasDelegateField<TReq>());
                ScheduledFulfillFuncs.Add(fulfillFunc);
                if (Defer)
                    _pending.Enqueue(token => fulfillFunc(request, token));
                else
                    fulfillFunc(request, CancellationToken.None).GetAwaiter().GetResult();
                return true;
            }

            private static bool HasDelegateField<TReq>()
            {
                FieldInfo[] fields = typeof(TReq).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                for (int i = 0; i < fields.Length; i++)
                {
                    FieldInfo field = fields[i];
                    if (typeof(Delegate).IsAssignableFrom(field.FieldType))
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }
}
