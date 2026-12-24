// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V63;
using Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Stats.SyncLimits;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V63
{
    [TestFixture, Parallelizable(ParallelScope.Self)]
    public class Eth63ProtocolHandlerTests
    {
        private Context _ctx = null!;
        private CompositeDisposable _disposables = null!;

        [SetUp]
        public void Setup()
        {
            _ctx = new();
            _disposables = [];
            _ctx.Session.When(s => s.DeliverMessage(Arg.Any<P2PMessage>())).Do(c => c.Arg<P2PMessage>().AddTo(_disposables));
        }

        [TearDown]
        public void TearDown()
        {
            _disposables.Dispose();
            _ctx.Session.Dispose();
        }

        [Test]
        public async Task Unvalidated_node_data_does_not_improve_transfer_speed()
        {
            Task<IByteArrayList> task = _ctx.ProtocolHandler.GetNodeData([Keccak.Zero], CancellationToken.None);
            using NodeDataMessage response = new(new ByteArrayListAdapter(new ArrayPoolList<byte[]>([new byte[256]])));
            Packet packet = new("eth", Eth63MessageCode.NodeData, new NodeDataMessageSerializer().SerializeToArray(response));
            _ctx.ProtocolHandler.HandleMessage(packet);
            using IByteArrayList nodes = await task;

            _ctx.NodeStatsManager.DidNotReceive().ReportTransferSpeedEvent(
                Arg.Any<Node>(), TransferSpeedType.NodeData, Arg.Is<long>(speed => speed > 0));
        }

        [Test]
        public async Task Can_request_and_handle_receipts()
        {
            const int count = NethermindSyncLimits.MaxReceiptFetch;
            GetReceiptsMessage? request = null;
            _ctx.Session
                .When(session => session.DeliverMessage(Arg.Any<GetReceiptsMessage>()))
                .Do(info => request = (GetReceiptsMessage)info[0]);

            Task<IOwnedReadOnlyList<TxReceipt[]?>> task = _ctx.ProtocolHandler.GetReceipts(
                Enumerable.Repeat(Keccak.Zero, count).ToArray(),
                CancellationToken.None);

            int requested = request!.Hashes.Count;
            _ctx.ProtocolHandler.HandleMessage(ReceiptsPacket(requested, 100));

            using IOwnedReadOnlyList<TxReceipt[]?> result = await task;
            Assert.That(result, Has.Count.EqualTo(requested));
        }

        [Test]
        public async Task Limit_receipt_request()
        {
            const int count = NethermindSyncLimits.MaxReceiptFetch;

            // Peers answer with at most the requested blocks, so the large response grows by receipts per block.
            const int smallBlockReceipts = 100;
            const int largeBlockReceipts = 2_000;

            GetReceiptsMessage? receiptsMessage = null;

            _ctx.Session
                .When(session => session.DeliverMessage(Arg.Any<GetReceiptsMessage>()))
                .Do(info => receiptsMessage = (GetReceiptsMessage)info[0]);

            Task<IOwnedReadOnlyList<TxReceipt[]?>> receiptsTask = _ctx.ProtocolHandler
                .GetReceipts(RepeatPooled(Keccak.Zero, count), CancellationToken.None)
                .AddResultTo(_disposables);

            _ctx.ProtocolHandler.HandleMessage(ReceiptsPacket(receiptsMessage!.Hashes.Count, smallBlockReceipts));
            await receiptsTask;

            Assert.That(receiptsMessage?.Hashes?.Count, Is.EqualTo(8));

            receiptsTask = _ctx.ProtocolHandler
                .GetReceipts(RepeatPooled(Keccak.Zero, count), CancellationToken.None)
                .AddResultTo(_disposables);

            _ctx.ProtocolHandler.HandleMessage(ReceiptsPacket(receiptsMessage!.Hashes.Count, largeBlockReceipts));
            await receiptsTask;

            Assert.That(receiptsMessage?.Hashes?.Count, Is.EqualTo(12));

            // Back to 10
            receiptsTask = _ctx.ProtocolHandler
                .GetReceipts(RepeatPooled(Keccak.Zero, count), CancellationToken.None)
                .AddResultTo(_disposables);

            _ctx.ProtocolHandler.HandleMessage(ReceiptsPacket(receiptsMessage!.Hashes.Count, smallBlockReceipts));
            await receiptsTask;

            Assert.That(receiptsMessage?.Hashes?.Count, Is.EqualTo(8));
            receiptsMessage!.Dispose();
        }

        [Test]
        public async Task Receipts_response_is_checked_against_expected_receipt_counts(
            [Values] bool exceedsCount, [Values] bool bounded)
        {
            const int count = 3;
            Task<IOwnedReadOnlyList<TxReceipt[]?>> task = _ctx.ProtocolHandler.GetReceipts([Keccak.Zero], new[] { bounded ? count : -1 }, CancellationToken.None);

            if (exceedsCount && bounded)
            {
                UndecodableResponse.AssertReceiptsRejectedBeforeDecoding(_ctx.ProtocolHandler.HandleMessage, UndecodableResponse.CreateReceipts(null, count + 1), Eth63MessageCode.Receipts);
                return;
            }

            int delivered = count + (exceedsCount ? 1 : 0);
            _ctx.ProtocolHandler.HandleMessage(ReceiptsPacket(1, delivered));

            using IOwnedReadOnlyList<TxReceipt[]?> result = await task;
            Assert.That(result[0], Has.Length.EqualTo(delivered));
        }

        private ArrayPoolList<T> RepeatPooled<T>(T txReceipts, int count) =>
            Enumerable.Repeat(txReceipts, count).ToPooledList(count).AddTo(_disposables);

        private Packet ReceiptsPacket(int blocks, int receiptsPerBlock) =>
            new("eth", Eth63MessageCode.Receipts, _ctx._receiptMessageSerializer.SerializeToArray(
                new(RepeatPooled<TxReceipt[]?>(Enumerable.Repeat(Build.A.Receipt.WithAllFieldsFilled.TestObject, receiptsPerBlock).ToArray(), blocks))));

        [Test]
        public void Should_not_exceed_soft_message_size_limit_for_receipts()
        {
            TxReceipt[] receipts = Enumerable.Repeat(Build.A.Receipt.WithAllFieldsFilled.TestObject, 512).ToArray();
            int expectedCount = SoftLimitTestHelper.CountReceiptBlocksWithinSoftLimit(
                ReceiptsServingTestHelper.Encode(receipts, Rlp.GetDecoderOrThrow<TxReceipt>(), MainnetSpecProvider.Instance).Length, 512);
            _ctx.SyncServer.GetReceipts(Arg.Any<Hash256>()).Returns(receipts);

            using GetReceiptsMessage getReceiptsMessage = new(
                RepeatPooled(Keccak.Zero, 512));
            Packet getReceiptsPacket =
                new("eth", Eth63MessageCode.GetReceipts, _ctx._getReceiptMessageSerializer.SerializeToArray(getReceiptsMessage));

            _ctx.ProtocolHandler.HandleMessage(getReceiptsPacket);
            _ctx.Session.Received().DeliverMessage(Arg.Is<ReceiptsMessage>(r => r.TxReceipts.Count == expectedCount));
        }

        [Test]
        public void Should_not_exceed_message_size_limits_for_receipts_with_sparse_logs()
        {
            // Logs without topics or data are the cheapest way to build a receipt whose encoded size is
            // dominated by bytes a per-field heuristic does not see.
            LogEntry[] logs = new LogEntry[512];
            for (int i = 0; i < logs.Length; i++)
            {
                logs[i] = new LogEntry(TestItem.AddressA, [], []);
            }

            ReceiptsMessage response = ServeReceipts([Build.A.Receipt.WithLogs(logs).TestObject]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.TxReceipts, Is.Not.Empty);
                Assert.That(_ctx._receiptMessageSerializer.GetLength(response),
                    Is.LessThanOrEqualTo((int)SyncPeerProtocolHandlerBase.HardOutgoingReceiptsMessageSizeLimit));
            }
        }

        [Test]
        public void Should_serve_nothing_when_a_single_block_exceeds_hard_message_size_limit()
        {
            // eth/63-69 cannot page a block's receipts, so one above the hard limit is unservable.
            byte[] logData = new byte[1.KiB];
            LogEntry[] logs = new LogEntry[11 * 1024];
            for (int i = 0; i < logs.Length; i++)
            {
                logs[i] = new LogEntry(TestItem.AddressA, logData, []);
            }

            TxReceipt[] receipts = [Build.A.Receipt.WithLogs(logs).TestObject];
            using (Assert.EnterMultipleScope())
            {
                Assert.That((ulong)ReceiptsServingTestHelper.Encode(receipts, Rlp.GetDecoderOrThrow<TxReceipt>(), MainnetSpecProvider.Instance).Length,
                    Is.GreaterThan(SyncPeerProtocolHandlerBase.HardOutgoingReceiptsMessageSizeLimit));

                Assert.That(ServeReceipts(receipts).TxReceipts, Is.Empty);
            }
        }

        [Test]
        public void Should_bound_receipt_lookups_for_blocks_without_transactions()
        {
            // A block with no transactions has no receipts, and an empty receipt list adds one byte
            // to the message size, so the soft size limit alone never ends the loop.
            ServeReceipts([]);

            _ctx.SyncServer.Received(2 * NethermindSyncLimits.MaxReceiptFetch)
                .TryAppendReceipts(Arg.Any<Hash256>(), Arg.Any<IRlpDecoder<TxReceipt>>(), Arg.Any<bool>(), Arg.Any<ArrayPoolList<byte>>());
        }

        [Test]
        public void Should_prefetch_receipt_lookups_a_window_at_a_time()
        {
            ServeReceipts([]);

            const int lookups = 2 * NethermindSyncLimits.MaxReceiptFetch;
            _ctx.SyncServer.ReceivedWithAnyArgs((lookups + 15) / 16).PrefetchReceipts(null!, 0, 0);
            for (int start = 0; start < lookups; start += 16)
            {
                _ctx.SyncServer.Received(1).PrefetchReceipts(Arg.Any<IReadOnlyList<Hash256>>(), start, Math.Min(16, lookups - start));
            }
        }

        private ReceiptsMessage ServeReceipts(TxReceipt[] receipts)
        {
            _ctx.SyncServer.GetReceipts(Arg.Any<Hash256>()).Returns(receipts);

            ReceiptsMessage? response = null;
            _ctx.Session.When(s => s.DeliverMessage(Arg.Any<ReceiptsMessage>())).Do(c => response = (ReceiptsMessage)c[0]);

            using GetReceiptsMessage getReceiptsMessage = new(
                RepeatPooled(Keccak.Zero, NethermindSyncLimits.MaxHashesFetch));
            Packet getReceiptsPacket =
                new("eth", Eth63MessageCode.GetReceipts, _ctx._getReceiptMessageSerializer.SerializeToArray(getReceiptsMessage));

            _ctx.ProtocolHandler.HandleMessage(getReceiptsPacket);

            Assert.That(response, Is.Not.Null);
            return response!;
        }

        private class Context
        {
            private readonly MessageSerializationService _serializationService;
            private readonly StatusMessageSerializer _statusMessageSerializer = new();
            public readonly ReceiptsMessageSerializer _receiptMessageSerializer = new(MainnetSpecProvider.Instance);
            public readonly GetReceiptsMessageSerializer _getReceiptMessageSerializer = new();

            public ISession Session { get; }
            public INodeStatsManager NodeStatsManager { get; } = Substitute.For<INodeStatsManager>();

            private ISyncServer? _syncServer;
            public ISyncServer SyncServer => _syncServer ??= CreateSyncServer();

            private static ISyncServer CreateSyncServer()
            {
                ISyncServer syncServer = Substitute.For<ISyncServer>();
                syncServer.ServeReceipts(MainnetSpecProvider.Instance);
                return syncServer;
            }

            private Eth63ProtocolHandler? _protocolHandler;
            public Eth63ProtocolHandler ProtocolHandler
            {
                get
                {
                    if (_protocolHandler is not null)
                    {
                        return _protocolHandler;
                    }

                    SyncServer.FindHeader(Arg.Any<Hash256>()).Returns(Build.A.BlockHeader.TestObject);

                    NodeStatsManager.GetOrAdd(Arg.Any<Node>()).Returns((c) => new NodeStatsLight((Node)c[0]));
                    NodeStatsManager.GetStatsOrNull(Arg.Any<Node>()).Returns(c => NodeStatsManager.GetOrAdd(c.Arg<Node>()));

                    _protocolHandler = new Eth63ProtocolHandler(
                        Session,
                        _serializationService,
                        NodeStatsManager,
                        SyncServer,
                        RunImmediatelyScheduler.Instance,
                        Substitute.For<ITxPool>(),
                        Substitute.For<IGossipPolicy>(),
                        LimboLogs.Instance);

                    StatusMessage statusMessage = new()
                    {
                        BestHash = Keccak.Zero,
                        GenesisHash = Keccak.Zero
                    };
                    Packet statusPacket =
                        new("eth", Eth62MessageCode.Status, _statusMessageSerializer.SerializeToArray(statusMessage));
                    _protocolHandler.HandleMessage(statusPacket);

                    return _protocolHandler;
                }
            }

            public Context()
            {
                Session = Substitute.For<ISession>();
                Session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 1000, true));
                NetworkDiagTracer.IsEnabled = true;

                _serializationService = new MessageSerializationService(
                    SerializerInfo.Create(_statusMessageSerializer),
                    SerializerInfo.Create(_receiptMessageSerializer),
                    SerializerInfo.Create(new NodeDataMessageSerializer()),
                    SerializerInfo.Create(_getReceiptMessageSerializer)
                );
            }
        }
    }
}
