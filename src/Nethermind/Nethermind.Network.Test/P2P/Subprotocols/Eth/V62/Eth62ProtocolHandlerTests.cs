// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus;
using Nethermind.Consensus.Scheduler;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Threading;
using Nethermind.Core.Timers;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Analyzers;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.Subprotocols;
using Nethermind.Network.P2P.Subprotocols.Eth;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Network.P2P.Utils;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Test.Builders;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using DotNetty.Buffers;
using DotNetty.Transport.Channels;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using DeferredBackgroundTaskScheduler = Nethermind.Network.Test.P2P.Subprotocols.Eth.V66.Eth66ProtocolHandlerTests.RecordingBackgroundTaskScheduler;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V62
{
    [TestFixture, Parallelizable(ParallelScope.Self)]
    public class Eth62ProtocolHandlerTests
    {
        private ISession _session = null!;
        private IMessageSerializationService _svc = null!;
        private ISyncServer _syncManager = null!;
        private ITxPool _transactionPool = null!;
        private Block _genesisBlock = null!;
        private Eth62ProtocolHandler _handler = null!;
        private IGossipPolicy _gossipPolicy = null!;
        private ITxGossipPolicy _txGossipPolicy = null!;
        private CompositeDisposable _disposables = null!;

        [SetUp]
        public void Setup()
        {
            _svc = Build.A.SerializationService().WithEth().TestObject;

            NetworkDiagTracer.IsEnabled = true;

            _disposables = [];
            _session = Substitute.For<ISession>();
            Node node = new(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Broadcast, 30303));
            _session.Node.Returns(node);
            _session.When(s => s.DeliverMessage(Arg.Any<P2PMessage>())).Do(c => c.Arg<P2PMessage>().AddTo(_disposables));
            _syncManager = Substitute.For<ISyncServer>();
            _syncManager.FindBlockRlp(Arg.Any<Hash256>()).Returns((MemoryManager<byte>?)null);
            _transactionPool = Substitute.For<ITxPool>();
            _genesisBlock = Build.A.Block.Genesis.TestObject;
            _syncManager.Head.Returns(_genesisBlock.Header);
            _syncManager.Genesis.Returns(_genesisBlock.Header);
            _gossipPolicy = Substitute.For<IGossipPolicy>();
            _gossipPolicy.CanGossipBlocks.Returns(true);
            _gossipPolicy.ShouldGossipBlock(Arg.Any<BlockHeader>()).Returns(true);
            _gossipPolicy.ShouldDisconnectGossipingNodes.Returns(false);
            _txGossipPolicy = Substitute.For<ITxGossipPolicy>();
            _txGossipPolicy.ShouldListenToGossipedTransactions.Returns(true);
            _txGossipPolicy.ShouldGossipTransaction(Arg.Any<Transaction>()).Returns(true);
            RecreateHandler();
        }

        private void RecreateHandler(INodeStatsManager? stats = null, IBackgroundTaskScheduler? scheduler = null)
        {
            _handler?.Dispose();
            _handler = new Eth62ProtocolHandler(
                _session,
                _svc,
                stats ?? new NodeStatsManager(Substitute.For<ITimerFactory>(), LimboLogs.Instance),
                _syncManager,
                scheduler ?? RunImmediatelyScheduler.Instance,
                _transactionPool,
                _gossipPolicy,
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
                Assert.That(_handler.Name, Is.EqualTo("eth62"));
                Assert.That(_handler.ProtocolVersion, Is.EqualTo(62));
                Assert.That(_handler.MessageIdSpaceSize, Is.EqualTo(8));
                Assert.That(_handler.ClientId, Is.EqualTo(_session.Node?.ClientId));
                Assert.That(_handler.HeadHash, Is.Null);
                Assert.That(_handler.HeadNumber, Is.EqualTo(0));
            }
        }

        [Test]
        public void Cannot_init_if_sync_server_head_is_not_set()
        {
            _syncManager.Head.Returns((BlockHeader?)null);
            Assert.Throws<InvalidOperationException>(() => _handler.Init());
        }

        [Test]
        public void Can_broadcast_a_block([Values(SendBlockMode.HashOnly, SendBlockMode.FullBlock, (SendBlockMode)99)] SendBlockMode mode)
        {
            Block block = Build.A.Block.TestObject;
            Type expectedMessageType = mode == SendBlockMode.FullBlock ? typeof(NewBlockMessage) : typeof(NewBlockHashesMessage);
            _handler.NotifyOfNewBlock(block, block.Difficulty, mode);
            _session.Received().DeliverMessage(Arg.Is<P2PMessage>(m => m.GetType().IsAssignableFrom(expectedMessageType)));
        }

        [Test]
        public void Broadcasts_only_once([Values(SendBlockMode.HashOnly, SendBlockMode.FullBlock)] SendBlockMode mode)
        {
            Block block = Build.A.Block.TestObject;
            _handler.NotifyOfNewBlock(block, block.Difficulty, mode);
            _handler.NotifyOfNewBlock(block, block.Difficulty, SendBlockMode.HashOnly);
            _handler.NotifyOfNewBlock(block, block.Difficulty, SendBlockMode.FullBlock);
            _session.Received(1).DeliverMessage(Arg.Is<P2PMessage>(static m =>
                m.GetType().IsAssignableFrom(typeof(NewBlockMessage))
                || m.GetType().IsAssignableFrom(typeof(NewBlockHashesMessage))));
        }

        [Test]
        public void Should_not_broadcast_a_block_if_in_PoS()
        {
            Block block = Build.A.Block.TestObject;
            _gossipPolicy.CanGossipBlocks.Returns(false);
            _handler.NotifyOfNewBlock(block, block.Difficulty, SendBlockMode.FullBlock);
            _session.Received(0).DeliverMessage(Arg.Any<NewBlockMessage>());
            _session.ClearReceivedCalls();
            _handler.NotifyOfNewBlock(block, block.Difficulty, SendBlockMode.HashOnly);
            _session.Received(0).DeliverMessage(Arg.Any<NewBlockHashesMessage>());
            _session.ClearReceivedCalls();
            _handler.NotifyOfNewBlock(block, block.Difficulty, (SendBlockMode)99);
            _session.Received(0).DeliverMessage(Arg.Any<NewBlockHashesMessage>());
        }

        [TestCase(513UL, 0UL, SendBlockMode.FullBlock, false)]
        [TestCase(513UL, 0UL, SendBlockMode.HashOnly, false)]
        [TestCase(1000UL, 488UL, SendBlockMode.FullBlock, true)]
        [TestCase(1000UL, 488UL, SendBlockMode.HashOnly, true)]
        [TestCase(1000UL, 1000UL, SendBlockMode.FullBlock, true)]
        [TestCase(1000UL, 1000UL, SendBlockMode.HashOnly, true)]
        [TestCase(0UL, 500UL, SendBlockMode.FullBlock, true)]
        [TestCase(0UL, 500UL, SendBlockMode.HashOnly, true)]
        [TestCase(ulong.MaxValue, ulong.MaxValue, SendBlockMode.FullBlock, true)]
        [TestCase(ulong.MaxValue, ulong.MaxValue, SendBlockMode.HashOnly, true)]
        public void Notify_of_new_block_filters_only_blocks_older_than_peer_reorg_window(
            ulong peerHeadNumber,
            ulong blockNumber,
            SendBlockMode mode,
            bool shouldDeliver)
        {
            _handler.HeadNumber = peerHeadNumber;
            _session.ClearReceivedCalls();
            Block block = Build.A.Block.WithNumber(blockNumber).TestObject;

            _handler.NotifyOfNewBlock(block, block.Difficulty, mode);

            if (shouldDeliver)
            {
                Type expectedMessageType = mode == SendBlockMode.FullBlock
                    ? typeof(NewBlockMessage)
                    : typeof(NewBlockHashesMessage);
                _session.Received(1).DeliverMessage(Arg.Is<P2PMessage>(message => message.GetType() == expectedMessageType));
            }
            else
            {
                _session.DidNotReceive().DeliverMessage(Arg.Any<P2PMessage>());
            }
        }

        [Test]
        public void Notify_of_new_block_uses_the_latest_peer_head_number(
            [Values(SendBlockMode.FullBlock, SendBlockMode.HashOnly)] SendBlockMode mode)
        {
            Block block = Build.A.Block.WithNumber(100UL).TestObject;
            _handler.HeadNumber = 1000UL;
            _session.ClearReceivedCalls();

            _handler.NotifyOfNewBlock(block, block.Difficulty, mode);
            _session.DidNotReceive().DeliverMessage(Arg.Any<P2PMessage>());

            _handler.HeadNumber = 100UL;
            _session.ClearReceivedCalls();
            _handler.NotifyOfNewBlock(block, block.Difficulty, mode);

            Type expectedMessageType = mode == SendBlockMode.FullBlock
                ? typeof(NewBlockMessage)
                : typeof(NewBlockHashesMessage);
            _session.Received(1).DeliverMessage(Arg.Is<P2PMessage>(message => message.GetType() == expectedMessageType));

            _handler.HeadNumber = 1000UL;
            Block newlyObservedHistoricalBlock = Build.A.Block
                .WithNumber(100UL)
                .WithNonce(1UL)
                .TestObject;
            Assert.That(newlyObservedHistoricalBlock.Hash, Is.Not.EqualTo(block.Hash));
            _session.ClearReceivedCalls();
            _handler.NotifyOfNewBlock(newlyObservedHistoricalBlock, newlyObservedHistoricalBlock.Difficulty, mode);

            _session.DidNotReceive().DeliverMessage(Arg.Any<P2PMessage>());
        }

        [Test]
        public void Get_headers_from_genesis()
        {
            using GetBlockHeadersMessage msg = new();
            msg.StartBlockHash = TestItem.KeccakA;
            msg.MaxHeaders = 3;
            msg.Skip = 1;
            msg.Reverse = 1;

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.GetBlockHeaders);

            _syncManager.Received().FindHeadersRlp(TestItem.KeccakA, 3, 1, true);
        }

        /// <remarks>The skip goes through the message serializer, which decodes it as an unsigned 32-bit integer.</remarks>
        [TestCase(0x7FFFFFFFL, 3, 3, int.MaxValue)]
        [TestCase(0x80000000L, 3, 1, 0)]
        [TestCase(0xFFFFFFFEL, 3, 1, 0)]
        [TestCase(0xFFFFFFFFL, 3, 1, 0)]
        [TestCase(0xFFFFFFFFL, 0, 0, 0)]
        public void Get_headers_with_a_skip_above_int_range_asks_only_for_the_first_header(long skip, long maxHeaders, int expectedMaxHeaders, int expectedSkip)
        {
            byte[] directions = [0, 1];
            HandleIncomingStatusMessage();
            foreach (byte reverse in directions)
            {
                using GetBlockHeadersMessage msg = new();
                msg.StartBlockHash = TestItem.KeccakA;
                msg.MaxHeaders = maxHeaders;
                msg.Skip = skip;
                msg.Reverse = reverse;

                HandleZeroMessage(msg, Eth62MessageCode.GetBlockHeaders);

                _syncManager.Received(1).FindHeadersRlp(TestItem.KeccakA, expectedMaxHeaders, expectedSkip, reverse == 1);
            }

            _syncManager.ReceivedWithAnyArgs(2).FindHeadersRlp(default!, default, default, default);
        }

        [Test]
        public void Receiving_request_before_status_fails()
        {
            GetBlockHeadersMessage msg = new();
            msg.StartBlockHash = TestItem.KeccakA;
            msg.MaxHeaders = 3;
            msg.Skip = 1;
            msg.Reverse = 1;

            using DisposableByteBuffer packet = _svc.ZeroSerialize(msg).AsDisposable();
            packet.ReadByte();

            Assert.Throws<SubprotocolException>(
                () => _handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = Eth62MessageCode.GetBlockHeaders }));
        }

        [Test]
        public void Disconnects_peer_sending_start_block_selector_above_32_bytes()
        {
            HandleIncomingStatusMessage();
            byte[] bytes = Bytes.FromHexString("e5a10102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f2021010201");
            using DisposableByteBuffer packet = Unpooled.WrappedBuffer(bytes).AsDisposable();

            Assert.Throws<RlpLimitException>(() => HandleZeroMessage(packet, Eth62MessageCode.GetBlockHeaders));
            _session.Received(1).InitiateDisconnect(DisconnectReason.MessageLimitsBreached, Arg.Any<string>());
        }

        [Test]
        public void Get_headers_sends_the_encoded_headers_as_found()
        {
            BlockHeader[] headers = [Build.A.BlockHeader.WithNumber(100).TestObject, Build.A.BlockHeader.WithNumber(98).TestObject];
            HeaderDecoder decoder = new();
            ArrayPoolList<byte> encoded = new(0);
            foreach (BlockHeader header in headers) encoded.AddRange(decoder.Encode(header));

            _syncManager.FindHash(100).Returns(TestItem.KeccakA);
            _syncManager.FindHeadersRlp(TestItem.KeccakA, 5, 1, true).Returns(encoded);
            _syncManager.Head.Returns(_genesisBlock.Header);
            _syncManager.Genesis.Returns(_genesisBlock.Header);

            using GetBlockHeadersMessage msg = new();
            msg.StartBlockNumber = 100;
            msg.MaxHeaders = 5;
            msg.Skip = 1;
            msg.Reverse = 1;

            BlockHeadersMessageSerializer serializer = new();
            byte[]? sent = null;
            _session.When(static s => s.DeliverMessage(Arg.Any<BlockHeadersMessage>())).Do(c =>
            {
                BlockHeadersMessage message = c.Arg<BlockHeadersMessage>();
                sent = new byte[serializer.GetLength(message)];
                serializer.Serialize(sent, message);
            });

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.GetBlockHeaders);

            Assert.That(sent, Is.Not.Null);
            using BlockHeadersMessage decoded = serializer.Deserialize(sent);
            Assert.That(decoded.BlockHeaders!.Select(static h => h.Hash), Is.EqualTo(headers.Select(static h => h.Hash)));
        }

        [Test]
        public void Throws_after_receiving_status_message_for_the_second_time()
        {
            HandleIncomingStatusMessage();
            Assert.Throws<SubprotocolException>(HandleIncomingStatusMessage);
        }

        [Test]
        public void Reports_failed_validation_for_a_first_status_that_fails_to_decode([Values] bool statusReceived)
        {
            INodeStatsManager stats = Substitute.For<INodeStatsManager>();
            RecreateHandler(stats);
            if (statusReceived) HandleIncomingStatusMessage();
            // The eth/69 layout has the fork ID where earlier versions have the best hash.
            using StatusMessage69 status = new() { ProtocolVersion = 69, GenesisHash = _genesisBlock.Hash!, LatestBlockHash = _genesisBlock.Hash! };
            StatusMessageSerializer69 serializer = new();
            byte[] packet = new byte[serializer.GetLength(status)];
            serializer.Serialize(packet, status);
            using DisposableByteBuffer buffer = Unpooled.WrappedBuffer(packet).AsDisposable();

            Assert.That(() => HandleZeroMessage(buffer, Eth62MessageCode.Status), Throws.InstanceOf<RlpReaderException>());
            stats.Received(statusReceived ? 0 : 1).ReportFailedValidation(_session.Node, CompatibilityValidationType.InvalidStatus);
        }

        [Test]
        public void Disconnects_when_headers_request_exceeds_limit()
        {
            using GetBlockHeadersMessage msg = new();
            msg.StartBlockHash = TestItem.KeccakA;
            msg.MaxHeaders = 1025;

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.GetBlockHeaders);

            _session.Received(1).InitiateDisconnect(DisconnectReason.EthSyncException, Arg.Any<string>());
            _session.DidNotReceive().DeliverMessage(Arg.Any<BlockHeadersMessage>());
        }

        [Test]
        public void Local_serving_failure_keeps_the_honest_peer_and_allows_the_next_request([Values(0, 1, 2, 3, 4, 5)] int fault)
        {
            RecordingBackgroundTaskScheduler scheduler = new();
            UseBackgroundScheduler(scheduler);
            Exception failure = fault switch
            {
                0 => new InvalidOperationException("local database read failed"),
                1 => new RlpReaderException("local database value is malformed"),
                2 => new RlpLimitException("local database value exceeds the read limit"),
                3 => new EthSyncException("local sync service is unavailable"),
                4 => new SubprotocolException("local callback cannot fulfill the request"),
                _ => new System.IO.InvalidDataException("local database record is invalid")
            };
            bool localFailure = true;
            _syncManager.FindHeadersRlp(TestItem.KeccakA, 1, 0, false)
                .Returns(_ => localFailure ? throw failure : IOwnedReadOnlyList<byte>.Empty);
            HandleIncomingStatusMessage();
            using GetBlockHeadersMessage request = new() { StartBlockHash = TestItem.KeccakA, MaxHeaders = 1 };
            HandleZeroMessage(request, Eth62MessageCode.GetBlockHeaders);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(scheduler.RequestTypes, Has.Count.EqualTo(1));
                _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
                _session.DidNotReceive().DeliverMessage(Arg.Any<BlockHeadersMessage>());
            }

            localFailure = false;
            HandleZeroMessage(request, Eth62MessageCode.GetBlockHeaders);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(scheduler.RequestTypes, Has.Count.EqualTo(2));
                _session.Received(1).DeliverMessage(Arg.Is<BlockHeadersMessage>(response => response.EncodedHeaders != null && response.EncodedHeaders.Count == 0));
                _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            }
        }

        private void UseBackgroundScheduler(IBackgroundTaskScheduler scheduler, ISyncServer? syncServer = null)
        {
            _handler.Dispose();
            _handler = new Eth62ProtocolHandler(_session, _svc, Substitute.For<INodeStatsManager>(), syncServer ?? _syncManager,
                scheduler, _transactionPool, _gossipPolicy, LimboLogs.Instance, _txGossipPolicy);
            _handler.Init();
        }

        [Test]
        public void Can_handle_new_block_message()
        {
            Block newBlock = Build.A.Block.WithParent(_genesisBlock).TestObject;
            using NewBlockMessage newBlockMessage = new()
            {
                Block = newBlock,
                TotalDifficulty = _genesisBlock.Difficulty + newBlock.Difficulty
            };

            HandleIncomingStatusMessage();
            HandleZeroMessage(newBlockMessage, Eth62MessageCode.NewBlock);

            _syncManager.Received().AddNewBlock(
                Arg.Is<Block>(b => b.Hash == newBlockMessage.Block.Hash),
                newBlockMessage.TotalDifficulty,
                _handler);
        }

        [Test]
        public void Should_disconnect_peer_sending_new_block_message_in_PoS()
        {
            Block newBlock = Build.A.Block.WithParent(_genesisBlock).TestObject;
            using NewBlockMessage newBlockMessage = new()
            {
                Block = newBlock,
                TotalDifficulty = _genesisBlock.Difficulty + newBlock.Difficulty
            };

            _gossipPolicy.ShouldDisconnectGossipingNodes.Returns(true);

            HandleIncomingStatusMessage();
            HandleZeroMessage(newBlockMessage, Eth62MessageCode.NewBlock);

            _session.Received().InitiateDisconnect(DisconnectReason.GossipingInPoS, "NewBlock message received after FIRST_FINALIZED_BLOCK PoS block. Disconnecting Peer.");
        }

        [Test]
        public async Task Block_validation_faults_distinguish_peer_input_from_local_parent_storage([Values] bool malformedParent)
        {
            // Complete the fixture handler's handshake so its protocol-init timeout cannot disconnect the shared session while the chain is built.
            HandleIncomingStatusMessage();
            IBlockValidator validator = Substitute.For<IBlockValidator>();
            validator.ValidateSuggestedBlock(Arg.Any<Block>(), Arg.Any<BlockHeader>(), out Arg.Any<string?>(), Arg.Any<bool>())
                .Returns(malformedParent);
            validator.ValidateProcessedBlock(Arg.Any<Block>(), Arg.Any<TxReceipt[]>(), Arg.Any<Block>(), out Arg.Any<string?>())
                .Returns(true);
            using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder =>
            {
                builder.RegisterInstance(_gossipPolicy).As<IGossipPolicy>();
                builder.RegisterInstance(validator).As<IBlockValidator>();
            });
            _genesisBlock = chain.BlockTree.Head!;
            RecordingBackgroundTaskScheduler scheduler = new();
            UseBackgroundScheduler(scheduler, chain.Container.Resolve<ISyncServer>());
            HandleIncomingStatusMessage();
            Block parent = _genesisBlock;
            UInt256 parentTotalDifficulty = chain.BlockTree.GetTotalDifficulty(parent.Header)!.Value;
            using NewBlockMessage first = new()
            {
                Block = Build.A.Block.WithParent(parent).TestObject,
                TotalDifficulty = parentTotalDifficulty + 1
            };
            if (malformedParent)
            {
                chain.DbProvider.BlocksDb.Set(parent.Number, parent.Hash!, new byte[] { 0xc1, 0xc0 });
                IBlockStore blockStore = chain.Container.Resolve<IBlockStore>();
                ((IClearableCache)blockStore).ClearCache();
                Assert.Throws<RlpReaderException>(() => blockStore.Get(parent.Number, parent.Hash!));
            }

            HandleZeroMessage(first, Eth62MessageCode.NewBlock);
            Assert.That(scheduler.RequestTypes, Has.Count.EqualTo(1));
            if (!malformedParent)
            {
                _session.Received(1).InitiateDisconnect(DisconnectReason.EthSyncException, Arg.Any<string>());
                return;
            }

            using (Assert.EnterMultipleScope())
            {
                _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
                validator.DidNotReceive().ValidateSuggestedBlock(Arg.Any<Block>(), Arg.Any<BlockHeader>(), out Arg.Any<string?>(), Arg.Any<bool>());
            }
            chain.DbProvider.BlocksDb.Set(parent.Number, parent.Hash!, Rlp.Encode(parent));
            using NewBlockMessage next = new()
            {
                Block = Build.A.Block.WithParent(parent).WithExtraData(new byte[] { 1 }).TestObject,
                TotalDifficulty = parentTotalDifficulty + 1
            };
            HandleZeroMessage(next, Eth62MessageCode.NewBlock);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(scheduler.RequestTypes, Has.Count.EqualTo(2));
                validator.Received(1).ValidateSuggestedBlock(Arg.Is<Block>(block => block.Hash == next.Block.Hash),
                    Arg.Any<BlockHeader>(), out Arg.Any<string?>(), Arg.Any<bool>());
                _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            }
        }

        [Test]
        public void Local_block_processing_failure_keeps_the_honest_peer_and_allows_the_next_block([Values(0, 1, 2)] int fault)
        {
            Block newBlock = Build.A.Block.WithParent(_genesisBlock).TestObject;
            using NewBlockMessage newBlockMessage = new()
            {
                Block = newBlock,
                TotalDifficulty = _genesisBlock.Difficulty + newBlock.Difficulty
            };

            HandleIncomingStatusMessage();

            bool localFailure = true;
            Exception failure = fault switch
            {
                0 => new InvalidOperationException("local block processing failed"),
                1 => new SubprotocolException("local block service is unavailable"),
                _ => new System.IO.InvalidDataException("local block storage is invalid")
            };
            _syncManager.WhenForAnyArgs(w => w.AddNewBlock(null!, default, _handler)).Do(_ =>
            {
                if (localFailure) throw failure;
            });
            HandleZeroMessage(newBlockMessage, Eth62MessageCode.NewBlock);
            _syncManager.Received(1).AddNewBlock(Arg.Any<Block>(), Arg.Any<UInt256>(), _handler);
            _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());

            localFailure = false;
            HandleZeroMessage(newBlockMessage, Eth62MessageCode.NewBlock);
            using (Assert.EnterMultipleScope())
            {
                _syncManager.Received(2).AddNewBlock(Arg.Any<Block>(), Arg.Any<UInt256>(), _handler);
                _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            }
        }

        [Test]
        public void Can_handle_new_block_hashes()
        {
            using NewBlockHashesMessage msg = new((Keccak.Zero, 1UL), (Keccak.Zero, 2UL));
            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.NewBlockHashes);
        }

        [Test]
        public void Rejects_a_trailing_byte_after_a_message(
            [Values(Eth62MessageCode.Status, Eth62MessageCode.NewBlockHashes, Eth62MessageCode.NewBlock)] int messageCode,
            [Values] bool trailingByte)
        {
            if (messageCode != Eth62MessageCode.Status)
                HandleIncomingStatusMessage();

            Block block = Build.A.Block.WithParent(_genesisBlock).TestObject;
            using DisposableByteBuffer packet = messageCode switch
            {
                Eth62MessageCode.Status => Serialize(new StatusMessage { GenesisHash = _genesisBlock.Hash, BestHash = _genesisBlock.Hash, ForkId = new ForkId(0xfc64ec04, 1150000) }),
                Eth62MessageCode.NewBlockHashes => Serialize(new NewBlockHashesMessage((Keccak.Zero, 1UL))),
                _ => Serialize(new NewBlockMessage { Block = block, TotalDifficulty = _genesisBlock.Difficulty + block.Difficulty })
            };
            if (trailingByte)
                packet.WriteByte(0);

            Assert.That(() => _handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = (byte)messageCode }), trailingByte ? Throws.InstanceOf<RlpReaderException>() : Throws.Nothing);

            DisposableByteBuffer Serialize<T>(T message) where T : P2PMessage
            {
                using (message)
                {
                    DisposableByteBuffer serialized = _svc.ZeroSerialize(message).AsDisposable();
                    serialized.ReadByte();
                    return serialized;
                }
            }
        }

        [Test]
        public void Should_disconnect_peer_sending_new_block_hashes_in_PoS()
        {
            using NewBlockHashesMessage msg = new((Keccak.Zero, 1UL), (Keccak.Zero, 2UL));

            _gossipPolicy.ShouldDisconnectGossipingNodes.Returns(true);

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.NewBlockHashes);

            _session.Received().InitiateDisconnect(DisconnectReason.GossipingInPoS, "NewBlock message received after FIRST_FINALIZED_BLOCK PoS block. Disconnecting Peer.");
        }

        [Test]
        public void Can_handle_get_block_bodies()
        {
            using GetBlockBodiesMessage msg = new(new[] { Keccak.Zero, TestItem.KeccakA });

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.GetBlockBodies);
        }

        [Test]
        public void Should_omit_unknown_hashes_from_get_block_bodies()
        {
            Block block = Build.A.Block.TestObject;
            ServeBlock(TestItem.KeccakA, block);

            BlockBody?[] bodies = RequestBlockBodies(Keccak.Zero, TestItem.KeccakA);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(bodies, Has.Length.EqualTo(1));
                Assert.That(BlockBodyDecoder.Instance.Encode(bodies[0]), Is.EqualTo(BlockBodyDecoder.Instance.Encode(block.Body)));
            }
        }

        [Test]
        public void Should_omit_unknown_hash_in_middle_from_get_block_bodies()
        {
            Block firstBlock = Build.A.Block.WithNonce(1).TestObject;
            Block thirdBlock = Build.A.Block.WithNonce(3).TestObject;
            ServeBlock(TestItem.KeccakA, firstBlock);
            ServeBlock(TestItem.KeccakC, thirdBlock);

            BlockBody?[] bodies = RequestBlockBodies(TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC);

            Assert.That(bodies, Has.Length.EqualTo(2));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(BlockBodyDecoder.Instance.Encode(bodies[0]), Is.EqualTo(BlockBodyDecoder.Instance.Encode(firstBlock.Body)));
                Assert.That(BlockBodyDecoder.Instance.Encode(bodies[1]), Is.EqualTo(BlockBodyDecoder.Instance.Encode(thirdBlock.Body)));
            }
        }

        [Test]
        public void Should_truncate_array_when_too_many_body([Values(5, 50)] int availableBody)
        {
            List<Block> blocks = [];
            Transaction[] transactions = Build.A.Transaction.TestObjectNTimes(1000);
            for (int i = 0; i < availableBody; i++)
            {
                if (i == 0)
                {
                    blocks.Add(Build.A.Block.WithTransactions(transactions).TestObject);
                }
                else
                {
                    blocks.Add(Build.A.Block.WithTransactions(transactions).WithParent(blocks[^1]).TestObject);
                }

                ServeBlock(blocks[^1].Hash!, blocks[^1]);
            }

            using GetBlockBodiesMessage msg = new(blocks.Select(block => block.Hash!).ToArray());

            BlockBodiesMessage? response = null;
            _session.When(session => session.DeliverMessage(Arg.Any<BlockBodiesMessage>())).Do((call) => response = (BlockBodiesMessage)call[0]);

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.GetBlockBodies);

            Assert.That(response, Is.Not.Null);
            Assert.That(response!.Bodies!.Count, Is.EqualTo(SoftLimitTestHelper.CountBlocksWithinSoftLimit(blocks)));
            response.Dispose();
        }

        [Test]
        public void Disposes_every_served_block_lease_including_the_one_over_the_hard_limit()
        {
            Block[] blocks = [Build.A.Block.WithNonce(1).TestObject, Build.A.Block.WithNonce(2).TestObject, Build.A.Block.WithNonce(3).TestObject];
            List<TrackedLease> leases = [];
            foreach (Block block in blocks)
            {
                byte[] encoded = new BlockDecoder().Encode(block);
                _syncManager.FindBlockRlp(block.Hash!).Returns(_ =>
                {
                    TrackedLease lease = new(encoded);
                    leases.Add(lease);
                    return lease;
                });
            }

            ulong hardLimit = SyncPeerProtocolHandlerBase.HardOutgoingBodiesMessageSizeLimit;
            SyncPeerProtocolHandlerBase.HardOutgoingBodiesMessageSizeLimit = (ulong)new BlockDecoder().Encode(blocks[0]).Length + 1;
            try
            {
                BlockBody?[] bodies = RequestBlockBodies(blocks.Select(static block => block.Hash!).ToArray());

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(bodies, Has.Length.EqualTo(1));
                    Assert.That(leases, Has.Count.EqualTo(2), "the second block is read, then dropped over the hard limit");
                    Assert.That(leases.Select(static lease => lease.IsDisposed), Is.All.True);
                }
            }
            finally
            {
                SyncPeerProtocolHandlerBase.HardOutgoingBodiesMessageSizeLimit = hardLimit;
            }
        }

        [Test]
        public void Releases_the_block_lease_when_a_stored_block_does_not_decode()
        {
            TrackedLease lease = new([0x01]);
            _syncManager.FindBlockRlp(TestItem.KeccakA).Returns(lease);
            using GetBlockBodiesMessage msg = new([TestItem.KeccakA]);

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.GetBlockBodies);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(lease.IsDisposed);
                _session.DidNotReceive().DeliverMessage(Arg.Any<BlockBodiesMessage>());
            }
        }

        [Test]
        public void Prefetches_requested_bodies_a_window_at_a_time([Values(1, 16, 17, 40)] int count)
        {
            Hash256[] hashes = Enumerable.Range(0, count).Select(static i => Keccak.Compute(i.ToString())).ToArray();

            RequestBlockBodies(hashes);

            int[] starts = Enumerable.Range(0, (count + 15) / 16).Select(static w => w * 16).Where(start => count - start > 1).ToArray();
            _syncManager.ReceivedWithAnyArgs(starts.Length).PrefetchBlocks(null!, 0, 0);
            foreach (int start in starts) _syncManager.Received(1).PrefetchBlocks(Arg.Any<IReadOnlyList<Hash256>>(), start, Math.Min(16, count - start));
        }

        private void ServeBlock(Hash256 hash, Block block) =>
            _syncManager.FindBlockRlp(hash).Returns(ArrayMemoryManager.From(new BlockDecoder().Encode(block)));

        private sealed class TrackedLease(byte[] array) : MemoryManager<byte>
        {
            public bool IsDisposed { get; private set; }

            protected override void Dispose(bool disposing) => IsDisposed = true;

            public override Span<byte> GetSpan() => IsDisposed ? throw new ObjectDisposedException(nameof(TrackedLease)) : array;

            public override MemoryHandle Pin(int elementIndex = 0) => default;

            public override void Unpin() { }
        }

        [Test]
        public void Can_handle_transactions([Values(true, false)] bool canGossipTransactions)
        {
            _txGossipPolicy.ShouldListenToGossipedTransactions.Returns(canGossipTransactions);
            using TransactionsMessage msg = new(Build.A.Transaction.SignedAndResolved().TestObjectNTimes(3).Select(static tx => (MempoolTransaction)tx).ToPooledList(3));

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.Transactions);
            _transactionPool.Received(canGossipTransactions ? 3 : 0).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
        }

        [Test]
        public void Local_transaction_state_decode_failure_is_neutral_and_the_next_message_is_processed([Values] bool limitExceeded)
        {
            int submissions = 0;
            _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(_ =>
            {
                if (++submissions == 1)
                {
                    throw limitExceeded
                        ? new RlpLimitException("local account state exceeds the decode limit")
                        : new RlpReaderException("local account state is malformed");
                }
                return AcceptTxResult.Accepted;
            });
            HandleIncomingStatusMessage();
            using TransactionsMessage first = new(Build.A.Transaction.SignedAndResolved().TestObjectNTimes(1).Select(static tx => (MempoolTransaction)tx).ToPooledList(1));
            HandleZeroMessage(first, Eth62MessageCode.Transactions);
            using TransactionsMessage next = new(Build.A.Transaction.SignedAndResolved().TestObjectNTimes(1).Select(static tx => (MempoolTransaction)tx).ToPooledList(1));
            HandleZeroMessage(next, Eth62MessageCode.Transactions);
            using (Assert.EnterMultipleScope())
            {
                _transactionPool.Received(2).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
                _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            }
        }

        // The flood controller requests the disconnect on the first invalid transaction; a real session is closing from
        // then on, so the rest of the message must not reach the pool's (possibly expensive) validation.
        [Test]
        public void Stops_submitting_the_rest_of_a_message_after_an_invalid_transaction_requests_a_disconnect()
        {
            _session.When(static s => s.InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>()))
                .Do(_ => _session.IsClosing.Returns(true));
            _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None)
                .Returns(AcceptTxResult.Invalid, AcceptTxResult.Accepted, AcceptTxResult.Accepted);
            using TransactionsMessage msg = new(Build.A.Transaction.SignedAndResolved().TestObjectNTimes(3).Select(static tx => (MempoolTransaction)tx).ToPooledList(3));

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.Transactions);

            using (Assert.EnterMultipleScope())
            {
                _session.Received(1).InitiateDisconnect(DisconnectReason.InvalidTxReceived, "invalid tx");
                _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
            }
        }

        // TxFloodController's legacy-downgrade threshold is _notAcceptedSinceLastCheck > 600 (60s check interval,
        // downgrade once unaccepted-per-second exceeds 10) - one report per skip, so this pair pins the boundary
        // exactly rather than just "eventually downgrades", which a double-report bug would still satisfy.
        [TestCase(600, false, TestName = "Skips_oversized_broadcast_transactions_and_reports_them_to_the_flood_controller_at_threshold")]
        [TestCase(601, true, TestName = "Skips_oversized_broadcast_transactions_and_reports_them_to_the_flood_controller_past_threshold")]
        public void Skips_oversized_broadcast_transactions_and_reports_them_to_the_flood_controller(int skipCount, bool expectDowngraded)
        {
            // >= 256 so EncodeOversizedTypedItem's hardcoded 2-byte length prefix is the canonical (non-leading-
            // zero) encoding for maxTxSize + 1.
            const int maxTxSize = 300;

            _svc = new SerializationBuilder().WithEth()
                .With(new TransactionsMessageSerializer(new TxPoolConfig { MaxTxSize = maxTxSize }))
                .TestObject;
            RecreateHandler();

            byte[][] oversizedItems = new byte[skipCount][];
            for (int i = 0; i < oversizedItems.Length; i++)
            {
                oversizedItems[i] = TransactionsMessageSerializerTests.EncodeOversizedTypedItem(maxTxSize + 1, (byte)TxType.EIP1559);
            }
            IByteBuffer packet = Unpooled.WrappedBuffer(TransactionsMessageSerializerTests.EncodeAsSequence(oversizedItems));

            HandleIncomingStatusMessage();
            HandleZeroMessage(packet, Eth62MessageCode.Transactions);

            Assert.That(_handler.IsFloodDowngraded, Is.EqualTo(expectDowngraded), $"{skipCount} skips should {(expectDowngraded ? "have" : "not have")} crossed the downgrade threshold");
            _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        }

        [Test]
        public void Should_schedule_transactions_without_value_tuple_request()
        {
            RecordingBackgroundTaskScheduler taskScheduler = new();
            RecreateHandler(scheduler: taskScheduler);

            using TransactionsMessage msg = new(Build.A.Transaction.SignedAndResolved().TestObjectNTimes(3).Select(static tx => (MempoolTransaction)tx).ToPooledList(3));

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.Transactions);

#pragma warning disable NUnit2045 // The collection shape must be checked before indexing or taking its first element.
            Assert.That(taskScheduler.RequestTypes, Has.Count.EqualTo(1));
#pragma warning restore NUnit2045
            Assert.That(ContainsValueTuple(taskScheduler.RequestTypes[0]), Is.False);
        }

        /// <summary>
        /// Calls <see cref="ZeroNettyP2PHandler.ExceptionCaught"/> with <see cref="RlpReaderException"/> directly
        /// (without testing the whole pipeline) and verifies disconnect was triggered.
        /// </summary>
        [Test]
        public void Disconnects_peer_on_transaction_deserialization_exception()
        {
            _txGossipPolicy.ShouldListenToGossipedTransactions.Returns(true);
            IByteBuffer malformedTransactionsPacket = Unpooled.WrappedBuffer([0xc1, 0xc0]);

            HandleIncomingStatusMessage();
            RlpReaderException exception = Assert.Throws<RlpReaderException>(() => HandleZeroMessage(malformedTransactionsPacket, Eth62MessageCode.Transactions))!;

            ZeroNettyP2PHandler zeroNettyP2PHandler = new(_session, LimboLogs.Instance);
            zeroNettyP2PHandler.ExceptionCaught(Substitute.For<IChannelHandlerContext>(), exception!);

            _session.Received().InitiateDisconnect(
                DisconnectReason.BreachOfProtocol,
                Arg.Is<string>(details => details.Contains("RlpReaderException") && details.Contains("Transaction decoding returned null")));
        }

        private class AlwaysTimeoutBackgroundTaskScheduler(bool reject = false) : IBackgroundTaskScheduler
        {
            internal int ScheduledTasks = 0;
            public bool TryScheduleTask<TReq>(TReq request, Func<TReq, CancellationToken, Task> fulfillFunc, TimeSpan? timeout = null)
                where TReq : notnull, IBackgroundTaskRequest<TReq>
            {
                ScheduledTasks++;
                if (reject) return false;
                using CancellationTokenSource cts = new();
                cts.Cancel();
                fulfillFunc(request, cts.Token);
                return true;
            }
        }

        private sealed class RecordingBackgroundTaskScheduler : IBackgroundTaskScheduler
        {
            public List<Type> RequestTypes { get; } = [];

            public bool TryScheduleTask<TReq>(TReq request, Func<TReq, CancellationToken, Task> fulfillFunc,
                TimeSpan? timeout = null) where TReq : notnull, IBackgroundTaskRequest<TReq>
            {
                RequestTypes.Add(typeof(TReq));
                fulfillFunc(request, CancellationToken.None).GetAwaiter().GetResult();
                return true;
            }
        }

        private static bool ContainsValueTuple(Type type)
        {
            if (type.FullName?.StartsWith("System.ValueTuple", StringComparison.Ordinal) is true)
            {
                return true;
            }

            Type[] genericArguments = type.IsGenericType ? type.GetGenericArguments() : Type.EmptyTypes;
            for (int i = 0; i < genericArguments.Length; i++)
            {
                if (ContainsValueTuple(genericArguments[i]))
                {
                    return true;
                }
            }

            return false;
        }

        internal sealed class CapturingSerializer<T>(IMessageSerializer<T> inner) : IMessageSerializer<T> where T : MessageBase
        {
            private T? _decoded;
            public T Decoded => _decoded ?? throw new AssertionException("Message was not decoded");
            public int Serialize(Span<byte> destination, T message) => inner.Serialize(destination, message);
            public int GetLength(T message) => inner.GetLength(message);
            public T Deserialize(ReadOnlySpan<byte> data) => _decoded = inner.Deserialize(data);
        }

        internal static void AssertPendingFrame(IOwnedReadOnlyList<MempoolTransaction> transactions, int index = 0)
        {
            Assert.That(transactions, Is.TypeOf<InboundTransactionBudget.Reservation>());
            Transaction frame = transactions[index].Transaction;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(frame.Type, Is.EqualTo(TxType.FrameTx));
                Assert.That(frame.Hash, Is.Null);
                Assert.That(frame.FullHash, Is.Null);
            }
        }

        private (DeferredBackgroundTaskScheduler Scheduler, CapturingSerializer<TransactionsMessage> Serializer) DeferBroadcasts()
        {
            CapturingSerializer<TransactionsMessage> serializer = new(new TransactionsMessageSerializer());
            _svc = Build.A.SerializationService().WithEth().With(serializer).TestObject;
            DeferredBackgroundTaskScheduler scheduler = new() { Defer = true };
            UseBackgroundScheduler(scheduler);
            HandleIncomingStatusMessage();
            return (scheduler, serializer);
        }

        [Test]
        public async Task Broadcast_hashes_frames_before_submission([Values] bool includeFrame)
        {
            (DeferredBackgroundTaskScheduler scheduler, CapturingSerializer<TransactionsMessage> serializer) = DeferBroadcasts();
            Transaction ordinary = Build.A.Transaction.WithType(TxType.EIP1559).SignedAndResolved().TestObject;
            Transaction frame = FrameTxTestFrames.FrameTx(FrameTxTestFrames.SelfVerify(), FrameTxTestFrames.Execution());
            FrameTxHash.SetHashes(frame);
            MempoolTransaction[] sent = includeFrame ? [ordinary, frame] : [ordinary];
            using TransactionsMessage message = new(sent.ToPooledList());

            HandleZeroMessage(message, Eth62MessageCode.Transactions);

            IOwnedReadOnlyList<MempoolTransaction> pending = serializer.Decoded.Transactions;
            Assert.That(pending[0].Hash, Is.EqualTo(ordinary.Hash));
            if (includeFrame) AssertPendingFrame(pending, 1);
            _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
            await scheduler.RunNext(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(pending, Is.Empty);
                Assert.That(scheduler.SchedulingAttempts, Is.EqualTo(1));
                _transactionPool.Received(1).SubmitTx(Arg.Is<MempoolTransaction>(tx => tx.Hash == ordinary.Hash), Arg.Any<TxHandlingOptions>());
                _transactionPool.Received(includeFrame ? 1 : 0).SubmitTx(Arg.Is<MempoolTransaction>(tx =>
                    tx.Hash == frame.Hash && tx.Transaction.FullHash == frame.FullHash), Arg.Any<TxHandlingOptions>());
            }
        }

        private static Transaction InvalidFrame()
        {
            Transaction frame = FrameTxTestFrames.FrameTx(FrameTxTestFrames.Execution());
            frame.MaxFee = UInt256.One << 128;
            return frame;
        }

        [Test]
        public async Task Frame_hash_failure_rejects_the_entire_broadcast([Values] bool trusted)
        {
            (DeferredBackgroundTaskScheduler scheduler, CapturingSerializer<TransactionsMessage> serializer) = DeferBroadcasts();
            _session.Node.IsTrusted = trusted;
            using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(3)
            {
                Build.A.Transaction.WithType(TxType.EIP1559).SignedAndResolved().TestObject,
                FrameTxTestFrames.FrameTx(FrameTxTestFrames.SelfVerify()),
                InvalidFrame()
            });

            if (trusted)
            {
                HandleZeroMessage(message, Eth62MessageCode.Transactions);
                await scheduler.RunNext(CancellationToken.None);
                _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            }
            HandleZeroMessage(message, Eth62MessageCode.Transactions);
            await scheduler.RunNext(CancellationToken.None);

            Assert.That(serializer.Decoded.Transactions, Is.Empty);
            _session.Received(1).InitiateDisconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
            _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        }

        [Test]
        public async Task Invalid_frame_broadcast_is_dropped_without_disconnect_when_hashing_does_not_run([Values] bool reject)
        {
            (DeferredBackgroundTaskScheduler scheduler, CapturingSerializer<TransactionsMessage> serializer) = DeferBroadcasts();
            scheduler.Reject = reject;
            using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(1) { InvalidFrame() });

            HandleZeroMessage(message, Eth62MessageCode.Transactions);
            if (!reject) await scheduler.RunNext(new CancellationToken(true));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(scheduler.SchedulingAttempts, Is.EqualTo(1));
                Assert.That(serializer.Decoded.Transactions, Is.Empty);
                _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
                _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
            }
        }

        [Test]
        public async Task Cancellation_before_second_frame_hash_continues_before_submitting([Values] bool firstIsFrame, [Values] bool reject)
        {
            (DeferredBackgroundTaskScheduler scheduler, CapturingSerializer<TransactionsMessage> serializer) = DeferBroadcasts();
            using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(2)
            {
                firstIsFrame ? FrameTxTestFrames.FrameTx(FrameTxTestFrames.SelfVerify()) : Build.A.Transaction.SignedAndResolved().TestObject,
                FrameTxTestFrames.FrameTx(FrameTxTestFrames.Execution())
            });
            HandleZeroMessage(message, Eth62MessageCode.Transactions);
            IOwnedReadOnlyList<MempoolTransaction> pending = serializer.Decoded.Transactions;
            Transaction first = pending[0].Transaction;
            Transaction second = pending[1].Transaction;
            using CancellationTokenSource cancellation = new();
            int closingChecks = 0;
            _session.IsClosing.Returns(_ =>
            {
                if (firstIsFrame ? first.FullHash is not null : ++closingChecks == 3) cancellation.Cancel();
                return false;
            });
            scheduler.Reject = reject;
            await scheduler.RunNext(cancellation.Token);

            Assert.That(scheduler.SchedulingAttempts, Is.EqualTo(2));
            _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
            if (!reject)
            {
                Assert.That(first.Hash, Is.Not.Null);
                AssertPendingFrame(pending, 1);
                await scheduler.RunNext(CancellationToken.None);
                _transactionPool.Received(1).SubmitTx(Arg.Is<MempoolTransaction>(tx =>
                    tx.Transaction == first && tx.Hash != null), Arg.Any<TxHandlingOptions>());
                _transactionPool.Received(1).SubmitTx(Arg.Is<MempoolTransaction>(tx =>
                    tx.Transaction == second && tx.Hash != null && tx.Transaction.FullHash != null), Arg.Any<TxHandlingOptions>());
            }
            Assert.That(pending, Is.Empty);
        }

        [Test]
        public async Task Frame_hashing_yields_the_worker_after_its_time_slice([Values] bool reject)
        {
            (DeferredBackgroundTaskScheduler scheduler, CapturingSerializer<TransactionsMessage> serializer) = DeferBroadcasts();
            using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(2)
            {
                FrameTxTestFrames.FrameTx(FrameTxTestFrames.SelfVerify()),
                FrameTxTestFrames.FrameTx(FrameTxTestFrames.Execution())
            });
            HandleZeroMessage(message, Eth62MessageCode.Transactions);
            IOwnedReadOnlyList<MempoolTransaction> pending = serializer.Decoded.Transactions;
            Transaction first = pending[0].Transaction;
            Transaction second = pending[1].Transaction;
            _session.IsClosing.Returns(_ =>
            {
                Thread.Sleep(120);
                return false;
            });
            scheduler.Reject = reject;

            await scheduler.RunNext(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(scheduler.SchedulingAttempts, Is.EqualTo(2));
                Assert.That(first.FullHash, reject ? Is.Null : Is.Not.Null);
                Assert.That(second.FullHash, Is.Null);
                _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
            }

            _session.IsClosing.Returns(false);
            if (!reject)
            {
                scheduler.Reject = false;
                await scheduler.RunNext(CancellationToken.None);
                _transactionPool.Received(1).SubmitTx(Arg.Is<MempoolTransaction>(tx =>
                    tx.Transaction == second && tx.Transaction.FullHash != null), Arg.Any<TxHandlingOptions>());
            }

            Assert.That(pending, Is.Empty);
        }

        public enum FrameContinuation { Submit, Cancel, Reject }

        [Test]
        public Task Cancellation_after_frame_hashing_before_submission([Values] FrameContinuation continuation)
        {
            FrameHashCancellation scenario = new();
            _svc = Build.A.SerializationService().WithEth().With(scenario.Serializer).TestObject;
            UseBackgroundScheduler(scenario.Scheduler);
            HandleIncomingStatusMessage();
            return scenario.Verify(_session, _transactionPool, message => HandleZeroMessage(message, Eth62MessageCode.Transactions), continuation);
        }

        internal sealed class FrameHashCancellation
        {
            public DeferredBackgroundTaskScheduler Scheduler { get; } = new() { Defer = true, QueueCapacity = 16 };
            public CapturingSerializer<TransactionsMessage> Serializer { get; } = new(new TransactionsMessageSerializer());

            public async Task Verify(ISession session, ITxPool pool, Action<TransactionsMessage> broadcast, FrameContinuation continuation)
            {
                using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(2)
                {
                    FrameTxTestFrames.FrameTx(FrameTxTestFrames.SelfVerify()),
                    FrameTxTestFrames.FrameTx(FrameTxTestFrames.Execution())
                });
                broadcast(message);
                IOwnedReadOnlyList<MempoolTransaction> pending = Serializer.Decoded.Transactions;
                Transaction[] expected = continuation == FrameContinuation.Submit ? [pending[0].Transaction, pending[1].Transaction] : [];
                List<Transaction> submitted = [];
                pool.SubmitTx(Arg.Do<MempoolTransaction>(tx => submitted.Add(tx.Transaction)), Arg.Any<TxHandlingOptions>())
                    .Returns(AcceptTxResult.Accepted);
                Transaction last = pending[1].Transaction;
                using CancellationTokenSource cancellation = new();
                int checksAfterLastHash = 0;
                session.IsClosing.Returns(_ =>
                {
                    if (!cancellation.IsCancellationRequested && last.FullHash is not null && ++checksAfterLastHash == 2) cancellation.Cancel();
                    return false;
                });
                Scheduler.Reject = continuation == FrameContinuation.Reject;
                await Scheduler.RunNext(cancellation.Token);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(Scheduler.SchedulingAttempts, Is.EqualTo(2));
                    Assert.That(submitted, Is.Empty);
                }
                session.IsClosing.Returns(false);
                if (!Scheduler.Reject)
                {
                    Assert.That(pending, Has.Count.EqualTo(2));
                    await Scheduler.RunNext(new CancellationToken(continuation == FrameContinuation.Cancel));
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(Scheduler.SchedulingAttempts, Is.EqualTo(2));
                    Assert.That(pending, Is.Empty);
                    Assert.That(submitted, Is.EqualTo(expected));
                }

                Scheduler.Reject = false;
                broadcast(message);
                Assert.That(Scheduler.SchedulingAttempts, Is.EqualTo(3), "the peer's only work reservation must be available again");
                await Scheduler.RunNext(new CancellationToken(true));
            }
        }

        /// <summary>Decodes transaction messages as usual, attaching a witness to every transaction it decodes.</summary>
        internal sealed class WitnessingTransactionsMessageSerializer : IMessageSerializer<TransactionsMessage>
        {
            private readonly TransactionsMessageSerializer _serializer = new();

            public List<RecycledTransactionWitness> Witnesses { get; } = [];
            public IOwnedReadOnlyList<MempoolTransaction>? DecodedTransactions { get; private set; }

            public int Serialize(Span<byte> destination, TransactionsMessage message) => _serializer.Serialize(destination, message);

            public int GetLength(TransactionsMessage message) => _serializer.GetLength(message);

            public TransactionsMessage Deserialize(ReadOnlySpan<byte> data)
            {
                TransactionsMessage message = _serializer.Deserialize(data);
                IOwnedReadOnlyList<MempoolTransaction> transactions = message.Transactions;
                DecodedTransactions = transactions;
                for (int i = 0; i < transactions.Count; i++)
                {
                    // Releases the decoder's pre-hash buffer, which the witness then replaces.
                    transactions[i].ClearPreHash();
                    Witnesses.Add(new RecycledTransactionWitness(transactions[i].Transaction, (byte)(i + 1)));
                }

                return message;
            }
        }

        [Test, NonParallelizable]
        public void Dropped_transaction_batch_is_returned_without_rescheduling([Values] bool reject)
        {
            _txGossipPolicy.ShouldListenToGossipedTransactions.Returns(true);
            using TransactionsMessage msg = new(Build.A.Transaction.SignedAndResolved().TestObjectNTimes(3).Select(static tx => (MempoolTransaction)tx).ToPooledList(3));
            WitnessingTransactionsMessageSerializer serializer = new();
            _svc = Build.A.SerializationService().WithEth().With(serializer).TestObject;

            AlwaysTimeoutBackgroundTaskScheduler taskScheduler = new(reject);
            RecreateHandler(scheduler: taskScheduler);

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.Transactions);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(taskScheduler.ScheduledTasks, Is.EqualTo(1));
                Assert.That(serializer.Witnesses, Has.Count.EqualTo(3));
                Assert.That(serializer.Witnesses, Has.All.Property(nameof(RecycledTransactionWitness.WasRecycled)).True);
            }
            _transactionPool.DidNotReceive().SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        }

        [Test, NonParallelizable]
        public async Task Cancelled_mid_processing_releases_transactions_unless_rescheduled([Values] bool rescheduleSucceeds)
        {
            WitnessingTransactionsMessageSerializer serializer = new();
            _svc = Build.A.SerializationService().WithEth().With(serializer).TestObject;
            DeferredBackgroundTaskScheduler scheduler = new() { Defer = true };
            UseBackgroundScheduler(scheduler);
            HandleIncomingStatusMessage();
            await AssertCancellationOwnership(_handler, _session, _transactionPool, _svc, serializer, scheduler, rescheduleSucceeds);
        }

        internal static async Task AssertCancellationOwnership(Eth62ProtocolHandler handler, ISession session, ITxPool pool,
            IMessageSerializationService service, WitnessingTransactionsMessageSerializer serializer,
            DeferredBackgroundTaskScheduler scheduler, bool rescheduleSucceeds)
        {
            using CancellationTokenSource cancellation = new();
            Transaction? submitted = null;
            pool.SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>()).Returns(call =>
            {
                Transaction transaction = call.Arg<MempoolTransaction>().Transaction;
                submitted ??= transaction;
                _ = transaction.Hash;
                cancellation.Cancel();
                scheduler.Reject = !rescheduleSucceeds;
                return AcceptTxResult.Accepted;
            });
            using TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(2)
            {
                Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject,
                Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject
            });
            using DisposableByteBuffer encoded = service.ZeroSerialize(message).AsDisposable();
            encoded.ReadByte();
            try
            {
                handler.HandleMessage(new NettyBufferPacket(encoded) { PacketType = Eth62MessageCode.Transactions });
                Assert.That(serializer.Witnesses, Has.Count.EqualTo(2));
                IOwnedReadOnlyList<MempoolTransaction> decoded = serializer.DecodedTransactions!;
                await scheduler.RunNext(cancellation.Token);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(scheduler.SchedulingAttempts, Is.EqualTo(2), "the suffix must go through reserved production scheduling");
                    Assert.That(scheduler.ScheduledFulfillFuncs, Has.Count.EqualTo(rescheduleSucceeds ? 2 : 1));
                    Assert.That(submitted!.Hash, Is.Not.Null);
                    Assert.That(submitted.Signature, Is.Not.Null);
                    Assert.That(serializer.Witnesses[1].WasRecycled, Is.EqualTo(!rescheduleSucceeds));
                }
                if (rescheduleSucceeds)
                {
                    Assert.That(decoded[1].Signature, Is.Not.Null, "the queued continuation owns the unsubmitted tail");
                    await scheduler.Drain(CancellationToken.None);
                }
                using (Assert.EnterMultipleScope())
                {
                    Assert.Throws<ObjectDisposedException>(() => _ = decoded[0]);
                    pool.Received(rescheduleSucceeds ? 2 : 1).SubmitTx(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
                    session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
                }
            }
            finally
            {
                scheduler.Reject = false;
                await scheduler.Drain(new CancellationToken(true));
            }
        }

        [Test, NonParallelizable]
        public void Submission_failure_preserves_escaped_transaction_and_returns_unsubmitted_tail()
        {
            Transaction first = Build.A.Transaction.WithNonce(17).SignedAndResolved().TestObject;
            Transaction second = Build.A.Transaction.WithNonce(18).SignedAndResolved().TestObject;
            Hash256 firstHash = first.Hash!;
            RecycledTransactionWitness tailWitness = new(second, 2);
            ArrayPoolList<MempoolTransaction> list = new(2) { first, second };
            Transaction? published = null;
            _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(call =>
            {
                published = call.Arg<MempoolTransaction>().Transaction;
                throw new InvalidOperationException("Subscriber failed after retaining the transaction");
            });
            using TestEth62ProtocolHandler handler = new(
                _session, _svc, new NodeStatsManager(Substitute.For<ITimerFactory>(), LimboLogs.Instance),
                _syncManager, RunImmediatelyScheduler.Instance, _transactionPool, _gossipPolicy,
                LimboLogs.Instance, _txGossipPolicy);

            Assert.Throws<InvalidOperationException>(() => handler.HandleSlowPublic(list, CancellationToken.None));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(published, Is.SameAs(first));
                Assert.That(first.Hash, Is.EqualTo(firstHash));
                Assert.That(first.Nonce, Is.EqualTo(17));
                Assert.That(first.Signature, Is.Not.Null);
                Assert.That(tailWitness.WasRecycled, Is.True);
                Assert.Throws<ObjectDisposedException>(() => _ = list[0]);
            }
            _transactionPool.Received(1).SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
        }

        [Test]
        public void Rejection_by_custom_pool_does_not_reset_retained_transaction()
        {
            Transaction tx = Build.A.Transaction.WithNonce(17).SignedAndResolved().TestObject;
            Hash256 hash = tx.Hash!;
            Transaction? retained = null;
            _transactionPool.SubmitTx(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None).Returns(call =>
            {
                retained = call.Arg<MempoolTransaction>().Transaction;
                return AcceptTxResult.AlreadyKnown;
            });
            using TestEth62ProtocolHandler handler = new(
                _session, _svc, new NodeStatsManager(Substitute.For<ITimerFactory>(), LimboLogs.Instance),
                _syncManager, RunImmediatelyScheduler.Instance, _transactionPool, _gossipPolicy,
                LimboLogs.Instance, _txGossipPolicy);
            handler.HandleSlowPublic(new ArrayPoolList<MempoolTransaction>(1) { tx }, CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retained, Is.SameAs(tx));
                Assert.That(tx.Hash, Is.EqualTo(hash));
                Assert.That(tx.Nonce, Is.EqualTo(17));
                Assert.That(tx.Signature, Is.Not.Null);
            }
        }

        private sealed class TestEth62ProtocolHandler(
            ISession session,
            IMessageSerializationService serializer,
            INodeStatsManager statsManager,
            ISyncServer syncServer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ITxPool txPool,
            IGossipPolicy gossipPolicy,
            ILogManager logManager,
            ITxGossipPolicy? transactionsGossipPolicy = null)
            : Eth62ProtocolHandler(session, serializer, statsManager, syncServer, backgroundTaskScheduler, txPool, gossipPolicy, logManager, transactionsGossipPolicy)
        {
            public void HandleSlowPublic(IOwnedReadOnlyList<MempoolTransaction> transactions, CancellationToken cancellationToken)
            {
                PeerWorkQuota quota = new(16);
                Assert.That(quota.TryReserve(Session.Node.Id, PeerWorkQuota.WorkKind.Ordinary, null, out PeerWorkQuota.Reservation? lease), Is.True);
                using (lease) HandleSlow(new TransactionsRequest(transactions, 0) { WorkReservation = lease }, cancellationToken).GetAwaiter().GetResult();
            }
        }

        private sealed class CallbackBackgroundTaskScheduler(Func<bool> onSchedule) : IBackgroundTaskScheduler
        {
            public bool TryScheduleTask<TReq>(TReq request, Func<TReq, CancellationToken, Task> fulfillFunc,
                TimeSpan? timeout = null) where TReq : notnull, IBackgroundTaskRequest<TReq> => onSchedule();
        }

        [Test]
        public void Can_handle_transactions_without_filtering()
        {
            using TransactionsMessage msg = new(Build.A.Transaction.SignedAndResolved().TestObjectNTimes(3).Select(static tx => (MempoolTransaction)tx).ToPooledList(3));

            _handler.DisableTxFiltering();
            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.Transactions);
        }

        [Test]
        public async Task Can_LimitGetBlockBodiesRequestSize()
        {
            using BlockBodiesMessage msg4 = new(Build.A.Block.TestObjectNTimes(4));
            Transaction signedTransaction = Build.A.Transaction.SignedAndResolved().TestObject;
            Block largerBlock = Build.A.Block.WithTransactions(Enumerable.Repeat(signedTransaction, 1000).ToArray()).TestObject;

            using BlockBodiesMessage largeMsg = new(Enumerable.Repeat(largerBlock, 100).ToArray());
            List<Hash256> requests = Enumerable.Repeat(Keccak.Zero, 1000).ToList();

            GetBlockBodiesMessage? getMsg = null;

            NodeStatsLight nodeStats = new(_session.Node, timeProvider: new ManualTimeProvider());
            INodeStatsManager nodeStatsManager = Substitute.For<INodeStatsManager>();
            nodeStatsManager.GetStatsOrNull(Arg.Any<Node>()).Returns(nodeStats);
            RecreateHandler(stats: nodeStatsManager);

            _session
                .When(session => session.DeliverMessage(Arg.Any<GetBlockBodiesMessage>()))
                .Do((info => getMsg = (GetBlockBodiesMessage)info[0]));

            HandleIncomingStatusMessage();
            Task getTask = ((ISyncPeer)_handler).GetBlockBodies(requests, CancellationToken.None).AddResultTo(_disposables);
            HandleZeroMessage(msg4, Eth62MessageCode.BlockBodies);
            await getTask;

            Assert.That(getMsg!.BlockHashes.Count, Is.EqualTo(4));

            getTask = ((ISyncPeer)_handler).GetBlockBodies(requests, CancellationToken.None).AddResultTo(_disposables);
            HandleZeroMessage(largeMsg, Eth62MessageCode.BlockBodies);
            await getTask;

            Assert.That(getMsg.BlockHashes.Count, Is.EqualTo(6));

            getTask = ((ISyncPeer)_handler).GetBlockBodies(requests, CancellationToken.None).AddResultTo(_disposables);
            HandleZeroMessage(msg4, Eth62MessageCode.BlockBodies);
            await getTask;

            Assert.That(getMsg.BlockHashes.Count, Is.EqualTo(4));
        }

        [Test]
        public async Task Rejects_more_block_bodies_than_the_hashes_sent([Values] bool moreThanSent)
        {
            using BlockBodiesMessage reply = new(Build.A.Block.TestObjectNTimes(moreThanSent ? 5 : 4));
            List<Hash256> requests = Enumerable.Repeat(Keccak.Zero, 1000).ToList();
            GetBlockBodiesMessage? sent = null;

            NodeStatsLight nodeStats = new(_session.Node, timeProvider: new ManualTimeProvider());
            INodeStatsManager nodeStatsManager = Substitute.For<INodeStatsManager>();
            nodeStatsManager.GetStatsOrNull(Arg.Any<Node>()).Returns(nodeStats);
            RecreateHandler(stats: nodeStatsManager);
            _session
                .When(session => session.DeliverMessage(Arg.Any<GetBlockBodiesMessage>()))
                .Do(info => sent = (GetBlockBodiesMessage)info[0]);

            HandleIncomingStatusMessage();
            Task<OwnedBlockBodies> getTask = ((ISyncPeer)_handler).GetBlockBodies(requests, CancellationToken.None);
            HandleZeroMessage(reply, Eth62MessageCode.BlockBodies);
            using OwnedBlockBodies bodies = await getTask;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(sent!.BlockHashes.Count, Is.EqualTo(4));
                Assert.That(bodies.Count, Is.EqualTo(moreThanSent ? 0 : 4));
            }

            _session.Received(moreThanSent ? 1 : 0).InitiateDisconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
        }

        [Test]
        public async Task Can_handle_block_bodies()
        {
            using BlockBodiesMessage msg = new(Build.A.Block.TestObjectNTimes(3));

            HandleIncomingStatusMessage();
            Task task = ((ISyncPeer)_handler).GetBlockBodies(new List<Hash256>(new[] { Keccak.Zero }), CancellationToken.None).AddResultTo(_disposables);
            HandleZeroMessage(msg, Eth62MessageCode.BlockBodies);
            await task;
        }

        [Test]
        public async Task Get_block_bodies_returns_immediately_when_empty_hash_list()
        {
            using OwnedBlockBodies bodies = await ((ISyncPeer)_handler).GetBlockBodies(new List<Hash256>(), CancellationToken.None);

            Assert.That(bodies.Bodies, Has.Length.EqualTo(0));
        }

        [Test]
        public void Throws_when_receiving_a_bodies_message_that_has_not_been_requested()
        {
            using BlockBodiesMessage msg = new(Build.A.Block.TestObjectNTimes(3));

            HandleIncomingStatusMessage();
            Assert.Throws<SubprotocolException>(() => HandleZeroMessage(msg, Eth62MessageCode.BlockBodies));
        }

        [Test]
        public async Task Can_handle_headers([Values] bool ancestors)
        {
            using BlockHeadersMessage msg = new(Build.A.BlockHeader.TestObjectNTimes(3).ToPooledList());
            ISyncPeer peer = _handler;

            Task task = (ancestors
                ? peer.GetAncestorHeaders(TestItem.KeccakA, 3, CancellationToken.None)
                : peer.GetBlockHeaders(1, 1, 1, CancellationToken.None)).AddResultTo(_disposables);
            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.BlockHeaders);
            await task;

            if (ancestors)
            {
                _session.Received(1).DeliverMessage(Arg.Is<GetBlockHeadersMessage>(m =>
                    m.StartBlockHash == TestItem.KeccakA && m.MaxHeaders == 3 && m.Skip == 0 && m.Reverse == 1));
            }
        }

        [Test]
        public void Throws_when_receiving_a_headers_message_that_has_not_been_requested()
        {
            using BlockHeadersMessage msg = new(Build.A.BlockHeader.TestObjectNTimes(3).ToPooledList());

            HandleIncomingStatusMessage();
            Assert.Throws<SubprotocolException>(() => HandleZeroMessage(msg, Eth62MessageCode.BlockHeaders));
        }

        [Test]
        public async Task Queued_headers_request_is_cancelled_on_dispose()
        {
            HandleIncomingStatusMessage();

            Task request1 = ((ISyncPeer)_handler).GetBlockHeaders(1, 1, 0, CancellationToken.None);
            // request1 is in-flight; request2 gets queued and is never sent to the peer
            Task request2 = ((ISyncPeer)_handler).GetBlockHeaders(2, 1, 0, CancellationToken.None);

            _handler.Dispose();

            await Assert.ThrowsAsync<TaskCanceledException>(async () => await request1);
            await Assert.ThrowsAsync<TaskCanceledException>(async () => await request2);
        }

        private static Transaction[] BuildTransactionsWithEqualSerializedLength(int txCount, int dataSize)
        {
            byte[] r = new byte[32];
            r.AsSpan().Fill(0x11);
            Transaction[] txs = new Transaction[txCount];
            for (int i = 0; i < txCount; i++)
            {
                byte[] s = new byte[32];
                s.AsSpan().Fill(0x22);
                BinaryPrimitives.WriteInt32BigEndian(s.AsSpan(28), i);
                txs[i] = Build.A.Transaction
                    .WithData(new byte[dataSize])
                    .WithSignature(new Signature(r, s, TestBlockchainIds.ChainId * 2 + 35))
                    .TestObject;
            }

            return txs;
        }

        [TestCase(1, true)]
        [TestCase(1055, true)]
        [TestCase(1056, false)]
        public void should_send_txs_with_size_up_to_MaxPacketSize_in_one_TransactionsMessage(int txCount, bool shouldBeSentInJustOneMessage)
        {
            Transaction[] txs = BuildTransactionsWithEqualSerializedLength(txCount, dataSize: 0);

            _handler.SendNewTransactions(txs);

            if (shouldBeSentInJustOneMessage)
            {
                _session.Received(1).DeliverMessage(Arg.Is<TransactionsMessage>(m => m.Transactions.Count == txCount));
            }
            else
            {
                _session.Received(2).DeliverMessage(Arg.Any<TransactionsMessage>());
            }
        }

        [Test]
        public void should_send_txs_with_size_exceeding_MaxPacketSize_in_more_than_one_TransactionsMessage([Values(257, 300, 1055, 1056, 1500, 10000)] int txCount)
        {
            Transaction[] txs = BuildTransactionsWithEqualSerializedLength(txCount, dataSize: 0);

            int sizeOfOneTestTransaction = txs[0].GetLength();
            int maxNumberOfTxsInOneMsg = TransactionsMessage.MaxPacketSize / sizeOfOneTestTransaction; // it's 1055
            int nonFullMsgTxsCount = txCount % maxNumberOfTxsInOneMsg;
            int messagesCount = txCount / maxNumberOfTxsInOneMsg + (nonFullMsgTxsCount > 0 ? 1 : 0);

            _handler.SendNewTransactions(txs);

            _session.Received(messagesCount).DeliverMessage(Arg.Is<TransactionsMessage>(m => m.Transactions.Count == maxNumberOfTxsInOneMsg || m.Transactions.Count == nonFullMsgTxsCount));
        }

        [Test]
        public void should_send_single_transaction_even_if_exceed_MaxPacketSize([Values(0, 128, 4096, 100000, 102400, 222222)] int dataSize)
        {
            const int txCount = 512;

            Transaction[] txs = BuildTransactionsWithEqualSerializedLength(txCount, dataSize);

            int sizeOfOneTx = txs[0].GetLength();
            int numberOfTxsInOneMsg = Math.Max(TransactionsMessage.MaxPacketSize / sizeOfOneTx, 1);
            int nonFullMsgTxsCount = txCount % numberOfTxsInOneMsg;
            int messagesCount = txCount / numberOfTxsInOneMsg + (nonFullMsgTxsCount > 0 ? 1 : 0);

            _handler.SendNewTransactions(txs);

            _session.Received(messagesCount).DeliverMessage(Arg.Is<TransactionsMessage>(m => m.Transactions.Count == numberOfTxsInOneMsg || m.Transactions.Count == nonFullMsgTxsCount));
        }

        public enum HeadHeaderAnswer { RequestedBlock, DifferentBlock, Nothing }

        /// <summary>
        /// Saying "I don't have it" with an empty list must not cost the peer its connection, but substituting
        /// another block is a protocol breach.
        /// </summary>
        [TestCase(HeadHeaderAnswer.RequestedBlock, false)]
        [TestCase(HeadHeaderAnswer.DifferentBlock, true)]
        [TestCase(HeadHeaderAnswer.Nothing, false)]
        public async Task Head_block_header_is_only_returned_for_the_requested_block(HeadHeaderAnswer answer, bool shouldDisconnect)
        {
            BlockHeader requested = Build.A.BlockHeader.WithNumber(10).TestObject;
            BlockHeader[] answered = answer switch
            {
                HeadHeaderAnswer.RequestedBlock => [requested],
                HeadHeaderAnswer.DifferentBlock => [Build.A.BlockHeader.WithNumber(20).TestObject],
                _ => [],
            };

            HandleIncomingStatusMessage();

            Task<BlockHeader?> request = ((ISyncPeer)_handler).GetHeadBlockHeader(requested.Hash, CancellationToken.None);
            using BlockHeadersMessage response = new(answered.ToPooledList());
            HandleZeroMessage(response, Eth62MessageCode.BlockHeaders);

            BlockHeader? result = await request;

            if (answer == HeadHeaderAnswer.RequestedBlock)
            {
                Assert.That(result?.Hash, Is.EqualTo(requested.Hash));
            }
            else
            {
                Assert.That(result, Is.Null);
            }

            _session.Received(shouldDisconnect ? 1 : 0)
                .InitiateDisconnect(DisconnectReason.UnexpectedHeaderHash, Arg.Any<string>());
        }

        [Test]
        public async Task Useful_sync_proof_requires_authenticated_session_and_locally_known_requested_header(
            [Values] bool authenticated, [Values] bool matching, [Values] bool locallyKnown)
        {
            _handler.Dispose();
            Session session = new(30312, new Node(TestItem.PublicKeyA, "8.8.8.8", 30303),
                Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance);
            session.Handshake(TestItem.PublicKeyA);
            session.Init(5, Substitute.For<IPacketSender>());
            if (authenticated) session.MarkAuthenticated();
            _session = session;
            _handler = new Eth62ProtocolHandler(session, _svc,
                new NodeStatsManager(Substitute.For<ITimerFactory>(), LimboLogs.Instance), _syncManager,
                RunImmediatelyScheduler.Instance, _transactionPool, _gossipPolicy, LimboLogs.Instance, _txGossipPolicy);
            IProtocolHandler p2p = Substitute.For<IProtocolHandler>();
            p2p.ProtocolCode.Returns("p2p");
            p2p.MessageIdSpaceSize.Returns(16);
            session.AddProtocolHandler(p2p);
            session.AddProtocolHandler(_handler);
            _handler.Init();
            HandleIncomingStatusMessage();
            try
            {
                BlockHeader requested = Build.A.BlockHeader.WithNumber(10).TestObject;
                BlockHeader answered = matching ? requested : Build.A.BlockHeader.WithNumber(20).TestObject;
                _syncManager.FindHeader(requested.Hash!).Returns(locallyKnown ? requested : null);
                Task<BlockHeader?> request = ((ISyncPeer)_handler).GetHeadBlockHeader(requested.Hash, CancellationToken.None);
                using BlockHeadersMessage response = new(new[] { answered }.ToPooledList());
                HandleZeroMessage(response, Eth62MessageCode.BlockHeaders);
                await request;

                Assert.That(session.HasUsefulSyncResponse, Is.EqualTo(authenticated && matching && locallyKnown));
            }
            finally
            {
                session.MarkDisconnected(DisconnectReason.ClientQuitting, DisconnectType.Remote, "test cleanup");
            }
        }

        private void HandleZeroMessage<T>(T msg, int messageCode) where T : P2PMessage
        {
            using DisposableByteBuffer getBlockHeadersPacket = _svc.ZeroSerialize(msg).AsDisposable();
            getBlockHeadersPacket.ReadByte();
            _handler.HandleMessage(new NettyBufferPacket(getBlockHeadersPacket) { PacketType = (byte)messageCode });
        }

        private void HandleZeroMessage(IByteBuffer msg, int messageCode) =>
            _handler.HandleMessage(new NettyBufferPacket(msg) { PacketType = (byte)messageCode });

        private BlockBody?[] RequestBlockBodies(params Hash256[] hashes)
        {
            using GetBlockBodiesMessage msg = new(hashes);
            BlockBodiesMessage? response = null;
            _session.When(session => session.DeliverMessage(Arg.Any<BlockBodiesMessage>()))
                .Do(call => response = (BlockBodiesMessage)call[0]);

            HandleIncomingStatusMessage();
            HandleZeroMessage(msg, Eth62MessageCode.GetBlockBodies);

            Assert.That(response, Is.Not.Null);
#pragma warning disable NUnit2045 // The nullable value must be checked before accessing its contents.
            Assert.That(response!.Bodies, Is.Not.Null);
#pragma warning restore NUnit2045
            Assert.That(response.Bodies!.Bodies, Is.Not.Null);
            return response.Bodies.Bodies!;
        }

        [Test]
        public void Throws_if_new_block_message_received_before_status()
        {
            Block newBlock = Build.A.Block.WithParent(_genesisBlock).TestObject;
            using NewBlockMessage newBlockMessage = new()
            {
                Block = newBlock,
                TotalDifficulty = _genesisBlock.Difficulty + newBlock.Difficulty
            };

            using DisposableByteBuffer getBlockHeadersPacket = _svc.ZeroSerialize(newBlockMessage).AsDisposable();
            getBlockHeadersPacket.ReadByte();
            Assert.Throws<SubprotocolException>(
                () => _handler.HandleMessage(
                    new NettyBufferPacket(getBlockHeadersPacket) { PacketType = Eth62MessageCode.NewBlock }));
        }

        private void HandleIncomingStatusMessage()
        {
            using StatusMessage statusMsg = new() { GenesisHash = _genesisBlock.Hash, BestHash = _genesisBlock.Hash };

            using DisposableByteBuffer statusPacket = _svc.ZeroSerialize(statusMsg).AsDisposable();
            statusPacket.ReadByte();
            _handler.HandleMessage(new NettyBufferPacket(statusPacket) { PacketType = 0 });
        }

        [Test]
        public void Should_disconnect_on_unknown_message_type()
        {
            HandleIncomingStatusMessage();

            using StatusMessage filler = new() { GenesisHash = _genesisBlock.Hash, BestHash = _genesisBlock.Hash };
            using DisposableByteBuffer packet = _svc.ZeroSerialize(filler).AsDisposable();
            packet.ReadByte();
            _handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = 99 });

            _session.Received().InitiateDisconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
        }
    }
}
