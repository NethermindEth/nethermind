// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Logging;
using Nethermind.Network.Contract.Messages;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V65;
using Nethermind.Network.P2P.Subprotocols.Eth.V65.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Test.Builders;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V65
{
    [TestFixture, Parallelizable(ParallelScope.Self)]
    public class Eth65ProtocolHandlerTests
    {
        private ISession _session = null!;
        private IMessageSerializationService _svc = null!;
        private ISyncServer _syncManager = null!;
        private ITxPool _transactionPool = null!;
        private ISpecProvider _specProvider = null!;
        private Block _genesisBlock = null!;
        private Eth65ProtocolHandler _handler = null!;
        private ITxGossipPolicy _txGossipPolicy = null!;
        private CompositeDisposable _disposables = null!;

        [SetUp]
        public void Setup()
        {
            _svc = Build.A.SerializationService().WithEth65().TestObject;

            NetworkDiagTracer.IsEnabled = true;

            _disposables = [];
            _session = Substitute.For<ISession>();
            Node node = new(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Broadcast, 30303));
            _session.Node.Returns(node);
            _session.When(s => s.DeliverMessage(Arg.Any<P2PMessage>())).Do(c => c.Arg<P2PMessage>().AddTo(_disposables));
            _syncManager = Substitute.For<ISyncServer>();
            _transactionPool = Substitute.For<ITxPool>();
            _specProvider = Substitute.For<ISpecProvider>();
            _genesisBlock = Build.A.Block.Genesis.TestObject;
            _syncManager.Head.Returns(_genesisBlock.Header);
            _syncManager.Genesis.Returns(_genesisBlock.Header);
            ITimerFactory timerFactory = Substitute.For<ITimerFactory>();
            _txGossipPolicy = Substitute.For<ITxGossipPolicy>();
            _txGossipPolicy.ShouldListenToGossipedTransactions.Returns(true);
            _txGossipPolicy.ShouldGossipTransaction(Arg.Any<Transaction>()).Returns(true);
            _handler = new Eth65ProtocolHandler(
                _session,
                _svc,
                new NodeStatsManager(timerFactory, LimboLogs.Instance),
                _syncManager,
                RunImmediatelyScheduler.Instance,
                _transactionPool,
                Policy.FullGossip,
                new ForkInfo(_specProvider, _syncManager),
                LimboLogs.Instance,
                _txGossipPolicy);
            _handler.Init();
        }

        [TearDown]
        public void TearDown()
        {
            _handler?.Dispose();
            _session?.Dispose();
            _syncManager?.Dispose();
            _disposables.Dispose();
        }

        [Test]
        public void Metadata_correct()
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_handler.ProtocolCode, Is.EqualTo("eth"));
                Assert.That(_handler.Name, Is.EqualTo("eth65"));
                Assert.That(_handler.ProtocolVersion, Is.EqualTo(65));
                Assert.That(_handler.MessageIdSpaceSize, Is.EqualTo(17));
                Assert.That(_handler.IncludeInTxPool, Is.True);
                Assert.That(_handler.ClientId, Is.EqualTo(_session.Node?.ClientId));
                Assert.That(_handler.HeadHash, Is.Null);
                Assert.That(_handler.HeadNumber, Is.EqualTo(0));
            }
        }

        [TestCase(1)]
        [TestCase(NewPooledTransactionHashesMessage.MaxCount - 1)]
        [TestCase(NewPooledTransactionHashesMessage.MaxCount)]
        public void should_send_up_to_MaxCount_hashes_in_one_NewPooledTransactionHashesMessage(int txCount)
        {
            Transaction[] txs = new Transaction[txCount];

            for (int i = 0; i < txCount; i++)
            {
                txs[i] = Build.A.Transaction.WithNonce((ulong)i).SignedAndResolved().TestObject;
            }

            _handler.SendNewTransactions(txs, false);

            _session.Received(1).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage>(m => m.Hashes.Count == txCount));
        }

        [TestCase(NewPooledTransactionHashesMessage.MaxCount - 1)]
        [TestCase(NewPooledTransactionHashesMessage.MaxCount)]
        [TestCase(10000)]
        [TestCase(20000)]
        public void should_send_more_than_MaxCount_hashes_in_more_than_one_NewPooledTransactionHashesMessage(int txCount)
        {
            int nonFullMsgTxsCount = txCount % NewPooledTransactionHashesMessage.MaxCount;
            int messagesCount = txCount / NewPooledTransactionHashesMessage.MaxCount + (nonFullMsgTxsCount > 0 ? 1 : 0);
            Transaction[] txs = new Transaction[txCount];

            for (int i = 0; i < txCount; i++)
            {
                txs[i] = Build.A.Transaction.WithNonce((ulong)i).SignedAndResolved().TestObject;
            }

            _handler.SendNewTransactions(txs, false);

            _session.Received(messagesCount).DeliverMessage(Arg.Is<NewPooledTransactionHashesMessage>(m => m.Hashes.Count == NewPooledTransactionHashesMessage.MaxCount || m.Hashes.Count == nonFullMsgTxsCount));
        }

        [Test]
        public async Task should_send_requested_PooledTransactions_up_to_MaxPacketSize()
        {
            MempoolTransaction tx = Build.A.Transaction.WithData(new byte[1024]).SignedAndResolved().MempoolTestObject;
            int sizeOfOneTx = tx.GetLength();
            int numberOfTxsInOneMsg = TransactionsMessage.MaxPacketSize / sizeOfOneTx;
            _transactionPool.TryGetPendingTransaction(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>())
                .Returns(x =>
                {
                    x[1] = tx;
                    return true;
                });
            using GetPooledTransactionsMessage request = new(TestItem.Keccaks.Select(static h => h.ValueHash256).ToArray().ToPooledList());
            using PooledTransactionsMessage response = await _handler.FulfillPooledTransactionsRequest(request, CancellationToken.None);
            Assert.That(response.Transactions.Count, Is.EqualTo(numberOfTxsInOneMsg));
        }

        [Test]
        public async Task should_send_single_requested_PooledTransaction_even_if_exceed_MaxPacketSize([Values(0, 1, 2, 32, 4096, 100000, 102400, 222222)] int dataSize)
        {
            MempoolTransaction tx = Build.A.Transaction.WithData(new byte[dataSize]).SignedAndResolved().MempoolTestObject;
            int sizeOfOneTx = tx.GetLength();
            int numberOfTxsInOneMsg = Math.Min(Math.Max(TransactionsMessage.MaxPacketSize / sizeOfOneTx, 1), 256);
            _transactionPool.TryGetPendingTransaction(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>())
                .Returns(x =>
                {
                    x[1] = tx;
                    return true;
                });
            Hash256[] hashes = GenerateHashes(2048);
            using GetPooledTransactionsMessage request = new(hashes.Select(static h => h.ValueHash256).ToArray().ToPooledList());
            using PooledTransactionsMessage response = await _handler.FulfillPooledTransactionsRequest(request, CancellationToken.None);
            Assert.That(response.Transactions.Count, Is.EqualTo(numberOfTxsInOneMsg));
        }

        /// <summary>EIP-8437: a transaction known only from a proof wrapper has no complete form.</summary>
        [TestCase(false, 1)]
        [TestCase(true, 0)]
        public async Task should_not_serve_a_transaction_with_stripped_proofs(bool stripped, int served)
        {
            Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: false, (TestItem.KeccakA, TestItem.KeccakB));
            if (stripped) tx = Eip8288Dependencies.Strip(tx);
            _transactionPool.TryGetPendingTransaction(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>())
                .Returns(x =>
                {
                    x[1] = new MempoolTransaction(tx, null);
                    return true;
                });

            using GetPooledTransactionsMessage request = new(new[] { tx.Hash!.ValueHash256 }.ToPooledList());
            using PooledTransactionsMessage response = await _handler.FulfillPooledTransactionsRequest(request, CancellationToken.None);

            Assert.That(response.Transactions.Count, Is.EqualTo(served));
        }

        [Test]
        public async Task should_serve_at_most_256_unique_pooled_transaction_hashes_per_request()
        {
            MempoolTransaction tx = Build.A.Transaction.SignedAndResolved().MempoolTestObject;
            _transactionPool.TryGetPendingTransaction(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>())
                .Returns(x =>
                {
                    x[1] = tx;
                    return true;
                });

            Hash256[] uniqueHashes = GenerateHashes(300);
            Hash256[] hashes = new Hash256[uniqueHashes.Length * 2];
            for (int i = 0; i < uniqueHashes.Length; i++)
            {
                hashes[i * 2] = uniqueHashes[i];
                hashes[i * 2 + 1] = uniqueHashes[i];
            }

            using GetPooledTransactionsMessage request = new(hashes.Select(static h => h.ValueHash256).ToArray().ToPooledList());

            using PooledTransactionsMessage response = await _handler.FulfillPooledTransactionsRequest(request, CancellationToken.None);

            Assert.That(response.Transactions.Count, Is.EqualTo(256));
            _transactionPool.Received(256).TryGetPendingTransaction(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>());
        }

        [Test]
        public async Task should_not_retain_response_hashes_between_requests([Values] bool cancelFirst)
        {
            MempoolTransaction tx = Build.A.Transaction.SignedAndResolved().MempoolTestObject;
            _transactionPool.TryGetPendingTransaction(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>())
                .Returns(x => { x[1] = tx; return true; });
            using GetPooledTransactionsMessage request = new(new[] { TestItem.KeccakA, TestItem.KeccakA }.Select(static h => h.ValueHash256).ToArray().ToPooledList());
            using (PooledTransactionsMessage first = await _handler.FulfillPooledTransactionsRequest(
                request, new CancellationToken(cancelFirst)))
            {
                Assert.That(first.Transactions.Count, Is.EqualTo(cancelFirst ? 0 : 1));
            }

            using PooledTransactionsMessage second = await _handler.FulfillPooledTransactionsRequest(request, CancellationToken.None);
            Assert.That(second.Transactions.Count, Is.EqualTo(1));
            Assert.That(second.Transactions[0].Transaction, Is.SameAs(tx.Transaction));
        }

        [Test]
        public async Task should_find_first_available_transaction_after_soft_request_limit()
        {
            Hash256[] hashes = GenerateHashes(257);
            MempoolTransaction tx = Build.A.Transaction.SignedAndResolved().MempoolTestObject;
            _transactionPool.TryGetPendingTransaction(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>())
                .Returns(x =>
                {
                    bool found = x.ArgAt<ValueHash256>(0) == hashes[^1];
                    x[1] = found ? tx : null;
                    return found;
                });

            using GetPooledTransactionsMessage request = new(hashes.Select(static h => h.ValueHash256).ToArray().ToPooledList());
            using PooledTransactionsMessage response = await _handler.FulfillPooledTransactionsRequest(request, CancellationToken.None);

            Assert.That(response.Transactions, Has.Count.EqualTo(1));
            Assert.That(response.Transactions[0].Transaction, Is.SameAs(tx.Transaction));
            _transactionPool.Received(257).TryGetPendingTransaction(Arg.Any<ValueHash256>(), out Arg.Any<MempoolTransaction>());
        }

        [Test]
        public void should_handle_NewPooledTransactionHashesMessage([Values(true, false)] bool canGossipTransactions)
        {
            _txGossipPolicy.ShouldListenToGossipedTransactions.Returns(canGossipTransactions);
            using NewPooledTransactionHashesMessage msg = new(new[] { TestItem.KeccakA, TestItem.KeccakB }.ToPooledList());

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth65MessageCode.NewPooledTransactionHashes);

            _session.Received(canGossipTransactions ? 1 : 0).DeliverMessage(Arg.Any<GetPooledTransactionsMessage>());
            Assert.That(_handler.RequestedPooledTransactionHashes, Is.EqualTo(canGossipTransactions ? 2 : 0));
        }

        [Test]
        public void should_page_batched_retry_request_hashes_inside_handler()
        {
            const int txCount = 300;
            ValueHash256[] txHashes = GenerateValueHashes(txCount);
            _transactionPool.ClearReceivedCalls();

            _handler.HandleMessages(txHashes);

            _session.Received(1).DeliverMessage(Arg.Is<GetPooledTransactionsMessage>(m => m.Hashes.Count == 256));
            _session.Received(1).DeliverMessage(Arg.Is<GetPooledTransactionsMessage>(m => m.Hashes.Count == txCount - 256));
            _transactionPool.DidNotReceive().NotifyAboutTx(
                Arg.Any<ValueHash256>(),
                Arg.Any<IMessageHandler<PooledTransactionRequestMessage>>());
        }

        private void HandleZeroMessage<T>(T msg, int messageCode) where T : P2PMessage
        {
            using DisposableByteBuffer getBlockHeadersPacket = _svc.ZeroSerialize(msg).AsDisposable();
            getBlockHeadersPacket.ReadByte();
            _handler.HandleMessage(new NettyBufferPacket(getBlockHeadersPacket) { PacketType = (byte)messageCode });
        }

        private static ValueHash256[] GenerateValueHashes(int count)
        {
            ValueHash256[] txHashes = new ValueHash256[count];
            for (int i = 0; i < txHashes.Length; i++)
            {
                txHashes[i] = new Hash256(i.ToString("X64"));
            }

            return txHashes;
        }

        private static Hash256[] GenerateHashes(int count)
        {
            Hash256[] hashes = new Hash256[count];
            for (int i = 0; i < hashes.Length; i++)
            {
                hashes[i] = new Hash256(i.ToString("X64"));
            }

            return hashes;
        }

        private void HandleIncomingStatusMessage()
        {
            using StatusMessage statusMsg = new() { GenesisHash = _genesisBlock.Hash, BestHash = _genesisBlock.Hash };

            using DisposableByteBuffer statusPacket = _svc.ZeroSerialize(statusMsg).AsDisposable();
            statusPacket.ReadByte();
            _handler.HandleMessage(new NettyBufferPacket(statusPacket) { PacketType = 0 });
        }
    }
}
