// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols;
using Nethermind.Network.P2P.Subprotocols.Eth.V63;
using Nethermind.Network.P2P.Subprotocols.Eth.V66;
using Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V69;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Test.Builders;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using GetReceiptsMessage66 = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.GetReceiptsMessage;
using StatusMessage68 = Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages.StatusMessage;

using Nethermind.Blockchain.Synchronization;
using HeadersRequest = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.GetBlockHeadersMessage;
using HeadersResponse = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.BlockHeadersMessage;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V69;

public class Eth69ProtocolHandlerTests
{
    private ISession _session = null!;
    private IMessageSerializationService _svc = null!;
    private ISyncServer _syncManager = null!;
    private ITxPool _transactionPool = null!;
    private IGossipPolicy _gossipPolicy = null!;
    private IChainHeadSpecProvider _specProvider = null!;
    private Block _genesisBlock = null!;
    private Eth69ProtocolHandler _handler = null!;
    private ITxGossipPolicy _txGossipPolicy = null!;
    private ITimerFactory _timerFactory = null!;
    private NodeStatsManager _nodeStatsManager = null!;

    [SetUp]
    public void Setup()
    {
        NetworkDiagTracer.IsEnabled = true;

        _session = Substitute.For<ISession>();
        Node node = new(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Broadcast, 30303));
        _session.Node.Returns(node);
        _syncManager = Substitute.For<ISyncServer>();
        _transactionPool = Substitute.For<ITxPool>();
        _specProvider = Substitute.For<IChainHeadSpecProvider>();
        _syncManager.ServeReceipts(_specProvider);
        _gossipPolicy = Substitute.For<IGossipPolicy>();
        _genesisBlock = Build.A.Block.Genesis.TestObject;
        _syncManager.Head.Returns(_genesisBlock.Header);
        _syncManager.Genesis.Returns(_genesisBlock.Header);
        _syncManager.FindHeader(Arg.Any<Hash256>()).Returns(_genesisBlock.Header);
        _syncManager.LowestBlock.Returns(0UL);
        _timerFactory = Substitute.For<ITimerFactory>();
        _txGossipPolicy = Substitute.For<ITxGossipPolicy>();
        _txGossipPolicy.ShouldListenToGossipedTransactions.Returns(true);
        _txGossipPolicy.ShouldGossipTransaction(Arg.Any<Transaction>()).Returns(true);
        _svc = Build.A.SerializationService().WithEth69(_specProvider).TestObject;
        _nodeStatsManager = new NodeStatsManager(_timerFactory, LimboLogs.Instance);
        _handler = new Eth69ProtocolHandler(
            _session,
            _svc,
            _nodeStatsManager,
            _syncManager,
            RunImmediatelyScheduler.Instance,
            _transactionPool,
            _gossipPolicy,
            new ForkInfo(_specProvider, _syncManager),
            LimboLogs.Instance,
            Substitute.For<ITxPoolConfig>(),
            _specProvider,
            _txGossipPolicy);
        _handler.Init();
    }

    [TearDown]
    public void TearDown()
    {
        // Dispose received messages
        _session?.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(_session.DeliverMessage))
            .ForEach(c => (c.GetArguments()[0] as P2PMessage)?.Dispose());

        _handler.Dispose();
        _session!.Dispose();
        _syncManager.Dispose();
        _nodeStatsManager.Dispose();
    }

    [Test]
    public void Metadata_correct()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_handler.ProtocolCode, Is.EqualTo("eth"));
            Assert.That(_handler.Name, Is.EqualTo("eth69"));
            Assert.That(_handler.ProtocolVersion, Is.EqualTo(69));
            Assert.That(_handler.MessageIdSpaceSize, Is.EqualTo(18));
            Assert.That(_handler.ClientId, Is.EqualTo(_session.Node?.ClientId));
            Assert.That(_handler.HeadHash, Is.Null);
            Assert.That(_handler.HeadNumber, Is.EqualTo(0));
        }
    }

    [Test]
    public void Can_handle_status_message()
    {
        HandleIncomingStatusMessage();

        Assert.That(_handler.TotalDifficulty, Is.Null);
    }

    [Test] // From Eth62ProtocolHandlerTests
    public void Should_fail_on_receiving_status_message_for_the_second_time()
    {
        HandleIncomingStatusMessage();
        Assert.Throws<SubprotocolException>(HandleIncomingStatusMessage);
    }

    [Test]
    public void Reports_failed_validation_for_a_status_that_fails_to_decode()
    {
        // The eth/68 layout has the total difficulty where eth/69 has the genesis hash.
        using StatusMessage68 status = new() { ProtocolVersion = 68, BestHash = _genesisBlock.Hash!, GenesisHash = _genesisBlock.Hash! };

        Assert.That(() => HandleZeroMessage(status, Eth69MessageCode.Status), Throws.InstanceOf<RlpReaderException>());
        Assert.That(_nodeStatsManager.GetOrAdd(_session.Node).FailedCompatibilityValidation, Is.EqualTo(CompatibilityValidationType.InvalidStatus));
    }

    [Test] // From Eth63ProtocolHandlerTests
    public void Should_not_exceed_soft_message_size_limit_for_receipts()
    {
        const int count = 512;
        using GetReceiptsMessage66 msg = new(1111, new(Enumerable.Repeat(Keccak.Zero, count).ToPooledList(count)));
        TxReceipt[] receipts = Enumerable.Repeat(Build.A.Receipt.WithAllFieldsFilled.TestObject, count).ToArray();
        int expectedCount = SoftLimitTestHelper.CountReceiptBlocksWithinSoftLimit(
            ReceiptsServingTestHelper.Encode(receipts, new ReceiptMessageDecoder69(), _specProvider).Length, count);
        _syncManager.GetReceipts(Arg.Any<Hash256>()).Returns(receipts);

        HandleIncomingStatusMessage();
        HandleZeroMessage(msg, Eth63MessageCode.GetReceipts);

        _session.Received().DeliverMessage(Arg.Is<ReceiptsMessage69>(r => r.EthMessage.TxReceipts.Count == expectedCount));
    }

    [Test]
    public void Serves_stored_and_decoded_receipts_as_decoded_ones([Values] bool lastBlockUnknown)
    {
        (Block storedBlock, TxReceipt[] storedReceipts) = ReceiptsServingTestHelper.CreateStoredBlock(_specProvider, 3);
        TxReceipt[][] blocks = [storedReceipts, [], [Build.A.Receipt.WithAllFieldsFilled.TestObject]];
        Hash256[] hashes = [storedBlock.Hash!, TestItem.KeccakB, TestItem.KeccakC];
        for (int i = 0; i < hashes.Length; i++)
        {
            _syncManager.GetReceipts(hashes[i]).Returns(lastBlockUnknown && i == hashes.Length - 1 ? null : blocks[i]);
        }

        _syncManager.ServeReceipts(_specProvider, storedBlock);
        IMessageSerializer<ReceiptsMessage69> serializer = new ReceiptsMessageSerializer69(_specProvider);
        byte[]? response = null;
        _session.When(session => session.DeliverMessage(Arg.Any<ReceiptsMessage69>()))
            .Do(call => response = Serialize(serializer, (ReceiptsMessage69)call[0]));
        HandleIncomingStatusMessage();

        using GetReceiptsMessage66 request = new(1111, new(hashes.ToPooledList()));
        HandleZeroMessage(request, Eth63MessageCode.GetReceipts);

        using ReceiptsMessage69 decoded = new(1111, new(blocks[..(lastBlockUnknown ? 2 : 3)].ToPooledList<TxReceipt[]?>()));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Is.EqualTo(Serialize(serializer, decoded)));
            _syncManager.Received(1).TryAppendReceipts(storedBlock.Hash!, Arg.Any<IRlpDecoder<TxReceipt>>(), false, Arg.Any<ArrayPoolList<byte>>());
        }

        static byte[] Serialize(IMessageSerializer<ReceiptsMessage69> serializer, ReceiptsMessage69 message)
        {
            byte[] serialized = new byte[serializer.GetLength(message)];
            serializer.Serialize(serialized, message);
            return serialized;
        }
    }

    [Test]
    public void Serves_full_receipts_response_as_decoded_ones()
    {
        const int count = 64;
        TxReceipt[][] blocks = [.. Enumerable.Range(0, count).Select(static i => SoftLimitTestHelper.CreateLogHeavyReceipts(200 + i))];
        Hash256[] hashes = [.. Enumerable.Range(0, count).Select(static i => Keccak.Compute(i.ToString()))];
        for (int i = 0; i < count; i++) _syncManager.GetReceipts(hashes[i]).Returns(blocks[i]);
        IMessageSerializer<ReceiptsMessage69> serializer = new ReceiptsMessageSerializer69(_specProvider);
        byte[]? response = null;
        int servedCount = 0;
        _session.When(session => session.DeliverMessage(Arg.Any<ReceiptsMessage69>()))
            .Do(call =>
            {
                ReceiptsMessage69 message = (ReceiptsMessage69)call[0];
                servedCount = message.EthMessage.TxReceipts.Count;
                response = new byte[serializer.GetLength(message)];
                serializer.Serialize(response, message);
            });
        HandleIncomingStatusMessage();

        using GetReceiptsMessage66 request = new(1111, new(hashes.ToPooledList()));
        HandleZeroMessage(request, Eth63MessageCode.GetReceipts);

        using ReceiptsMessage69 decoded = new(1111, new(blocks[..servedCount].ToPooledList<TxReceipt[]?>()));
        byte[] expected = new byte[serializer.GetLength(decoded)];
        serializer.Serialize(expected, decoded);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expected, Has.Length.GreaterThan(1024 * 1024));
            Assert.That(response, Is.EqualTo(expected));
        }
    }

    [Test]
    public void Should_size_receipts_without_bloom_for_soft_message_size_limit()
    {
        const int count = 512;
        using GetReceiptsMessage66 msg = new(1111, new(Enumerable.Repeat(Keccak.Zero, count).ToPooledList(count)));
        TxReceipt[] receipts = SoftLimitTestHelper.CreateLogHeavyReceipts(100);
        int expectedCount = SoftLimitTestHelper.CountReceiptBlocksWithinSoftLimit(
            ReceiptsServingTestHelper.Encode(receipts, new ReceiptMessageDecoder69(), _specProvider).Length, count);
        _syncManager.GetReceipts(Arg.Any<Hash256>()).Returns(receipts);

        HandleIncomingStatusMessage();
        HandleZeroMessage(msg, Eth63MessageCode.GetReceipts);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expectedCount, Is.GreaterThan(SoftLimitTestHelper.CountReceiptBlocksWithinSoftLimit(
                ReceiptsServingTestHelper.Encode(receipts, Rlp.GetDecoderOrThrow<TxReceipt>(), _specProvider).Length, count)));
            _session.Received().DeliverMessage(Arg.Is<ReceiptsMessage69>(r => r.EthMessage.TxReceipts.Count == expectedCount));
        }
    }

    [Test]
    public void Should_not_calculate_bloom_when_serving_receipts()
    {
        TxReceipt receipt = SoftLimitTestHelper.CreateLogHeavyReceipts(1)[0];
        _syncManager.GetReceipts(Arg.Any<Hash256>()).Returns([receipt]);

        using IOwnedReadOnlyList<TxReceipt[]?> response = RequestReceipts(Keccak.Zero);
        receipt.Logs = [];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Has.Count.EqualTo(1));
            Assert.That(receipt.Bloom, Is.EqualTo(Bloom.Empty));
        }
    }

    [Test]
    public void Should_keep_receipts_response_envelope_within_hard_message_size_limit()
    {
        TxReceipt[] receipts = new TxReceipt[8];
        for (int i = 0; i < receipts.Length; i++)
        {
            byte[] logData = new byte[i == 0 ? 1_310_679 : 1_310_674];
            receipts[i] = new TxReceipt { StatusCode = 1, GasUsedTotal = (ulong)(i + 1) * 14_000_000, Logs = [new LogEntry(TestItem.AddressA, logData, [])] };
        }

        _syncManager.GetReceipts(Arg.Any<Hash256>()).Returns(receipts);
        using GetReceiptsMessage66 msg = new(long.MaxValue, new(new[] { Keccak.Zero }.ToPooledList()));
        ReceiptsMessage69? response = null;
        _session.When(session => session.DeliverMessage(Arg.Any<ReceiptsMessage69>()))
            .Do(call => response = (ReceiptsMessage69)call[0]);

        HandleIncomingStatusMessage();
        HandleZeroMessage(msg, Eth63MessageCode.GetReceipts);

        IMessageSerializer<ReceiptsMessage69> serializer = new ReceiptsMessageSerializer69(MainnetSpecProvider.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((ulong)ReceiptsServingTestHelper.Encode(receipts, new ReceiptMessageDecoder69(), MainnetSpecProvider.Instance).Length,
                Is.EqualTo(SyncPeerProtocolHandlerBase.HardOutgoingReceiptsMessageSizeLimit));
            Assert.That(response, Is.Not.Null);
            Assert.That((ulong)serializer.GetLength(response!), Is.LessThanOrEqualTo(SyncPeerProtocolHandlerBase.HardOutgoingReceiptsMessageSizeLimit));
        }
    }

    [Test]
    public async Task Can_request_and_handle_receipts()
    {
        const int count = 100;

        GetReceiptsMessage66? request = null;
        _session.When(s => s.DeliverMessage(Arg.Any<GetReceiptsMessage66>())).Do(call => request = (GetReceiptsMessage66)call[0]);

        HandleIncomingStatusMessage();
        Task<IOwnedReadOnlyList<TxReceipt[]?>> getReceiptsTask = _handler.GetReceipts(
            Enumerable.Repeat(Keccak.Zero, count).ToArray(), CancellationToken.None
        );

        _session.Received(1).DeliverMessage(Arg.Any<GetReceiptsMessage66>());
        int requested = request!.EthMessage.Hashes.Count;
        TxReceipt[][] receipts = Enumerable.Repeat(
            Enumerable.Repeat(Build.A.Receipt.WithAllFieldsFilled.TestObject, 10).ToArray(), requested
        ).ToArray();
        using ReceiptsMessage69 msg = new(request.RequestId, new(receipts.ToPooledList<TxReceipt[]?>()));
        HandleZeroMessage(msg, Eth63MessageCode.Receipts);

        IOwnedReadOnlyList<TxReceipt[]?>? response = await getReceiptsTask;

        Assert.That(response.Count, Is.EqualTo(requested));
    }

    [Test]
    public async Task Receipts_response_is_checked_against_expected_receipt_counts([Values] bool exceedsCount)
    {
        const int count = 3;
        Func<long> requestId = CaptureSentReceiptsRequestId();

        HandleIncomingStatusMessage();
        Task<IOwnedReadOnlyList<TxReceipt[]?>> getReceiptsTask = _handler.GetReceipts([Keccak.Zero], new[] { count }, CancellationToken.None);

        if (exceedsCount)
        {
            UndecodableResponse.AssertReceiptsRejectedBeforeDecoding(_handler.HandleMessage, UndecodableResponse.CreateReceipts(requestId(), count + 1), Eth69MessageCode.Receipts);
            return;
        }

        TxReceipt[] blockReceipts = Enumerable.Repeat(Build.A.Receipt.WithAllFieldsFilled.TestObject, count).ToArray();
        using ReceiptsMessage69 msg = new(requestId(), new(new[] { blockReceipts }.ToPooledList<TxReceipt[]?>()));
        HandleZeroMessage(msg, Eth69MessageCode.Receipts);

        using IOwnedReadOnlyList<TxReceipt[]?> response = await getReceiptsTask;
        Assert.That(response[0], Has.Length.EqualTo(count));
    }

    [Test]
    public void Late_receipts_response_is_checked_against_the_counts_of_its_cancelled_request()
    {
        const int count = 3;
        Func<long> requestId = CaptureSentReceiptsRequestId();
        int[] expectedCounts = [count];
        using CancellationTokenSource cancellation = new();

        HandleIncomingStatusMessage();
        Task<IOwnedReadOnlyList<TxReceipt[]?>> getReceiptsTask = _handler.GetReceipts([Keccak.Zero], expectedCounts, cancellation.Token);
        cancellation.Cancel();
        Assert.That(async () => await getReceiptsTask, Throws.InstanceOf<OperationCanceledException>());

        // The cancelled request stays pending for a late response while the caller reuses its buffer.
        expectedCounts[0] = count + 1;
        UndecodableResponse.AssertReceiptsRejectedBeforeDecoding(_handler.HandleMessage, UndecodableResponse.CreateReceipts(requestId(), count + 1), Eth69MessageCode.Receipts);
    }

    // A real session disposes a message once it has serialized it.
    private Func<long> CaptureSentReceiptsRequestId()
    {
        long requestId = 0;
        _session.When(s => s.DeliverMessage(Arg.Any<GetReceiptsMessage66>())).Do(call =>
        {
            GetReceiptsMessage66 sent = (GetReceiptsMessage66)call[0];
            requestId = sent.RequestId;
            sent.Dispose();
        });
        return () => requestId;
    }

    [Test]
    public void Should_handle_GetReceipts()
    {
        using GetReceiptsMessage66 msg66 = new(1111, new(new[] { Keccak.Zero, TestItem.KeccakA }.ToPooledList()));

        HandleIncomingStatusMessage();
        HandleZeroMessage(msg66, Eth63MessageCode.GetReceipts);
        _session.Received(1).DeliverMessage(Arg.Any<ReceiptsMessage69>());
    }

    [Test]
    public void Should_throw_when_receiving_GetReceipts_before_status()
    {
        using GetReceiptsMessage66 msg66 = new(1111, new(new[] { Keccak.Zero, TestItem.KeccakA }.ToPooledList()));

        Action action = () => HandleZeroMessage(msg66, Eth69MessageCode.GetReceipts);

        Assert.That(action, Throws.TypeOf<SubprotocolException>());
        _session.DidNotReceive().DeliverMessage(Arg.Any<ReceiptsMessage69>());
    }

    [Test]
    public void Should_stop_receipts_response_at_first_unknown_block_hash()
    {
        TxReceipt[] blockReceipts =
        [
            Build.A.Receipt.WithAllFieldsFilled.TestObject
        ];

        _syncManager.GetReceipts(Keccak.Zero).Returns(blockReceipts);
        _syncManager.GetReceipts(TestItem.KeccakA).Returns((TxReceipt[]?)null);
        _syncManager.GetReceipts(TestItem.KeccakB).Returns(
        [
            Build.A.Receipt.WithAllFieldsFilled.TestObject
        ]);

        IOwnedReadOnlyList<TxReceipt[]?> response = RequestReceipts(Keccak.Zero, TestItem.KeccakA, TestItem.KeccakB);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Has.Count.EqualTo(1));
            Assert.That(((NetworkBlockReceipts)response).GetEncoded(0).ToArray(),
                Is.EqualTo(ReceiptsServingTestHelper.Encode(blockReceipts, new ReceiptMessageDecoder69(), _specProvider)));
        }
    }

    [Test]
    public void Should_return_empty_receipts_response_when_first_hash_is_unknown()
    {
        _syncManager.GetReceipts(Keccak.Zero).Returns((TxReceipt[]?)null);

        IOwnedReadOnlyList<TxReceipt[]?> response = RequestReceipts(Keccak.Zero, TestItem.KeccakA);

        Assert.That(response, Is.Empty);
    }

    [Test]
    public void Should_throw_when_receiving_unrequested_receipts()
    {
        using ReceiptsMessage msg66 = new(1111, new(ArrayPoolList<TxReceipt[]?>.Empty()));

        HandleIncomingStatusMessage();
        Action action = () => HandleZeroMessage(msg66, Eth66MessageCode.Receipts);
        Assert.That(action, Throws.TypeOf<SubprotocolException>());
    }

    [Test]
    public void Should_reject_unrequested_receipts_before_decoding()
    {
        HandleIncomingStatusMessage();
        UndecodableResponse.AssertRejectedAsUnrequested(_handler.HandleMessage, Eth69MessageCode.Receipts);
    }

    [Test]
    public void Should_send_BlockRangeUpdate()
    {
        (BlockHeader earliest, BlockHeader latest) = (Build.A.BlockHeader.WithNumber(0).TestObject, Build.A.BlockHeader.WithNumber(42).TestObject);
        _handler.NotifyOfNewRange(earliest, latest);

        _session.Received(1).DeliverMessage(Arg.Is<BlockRangeUpdateMessage>(m =>
            m.EarliestBlock == earliest.Number && m.LatestBlock == latest.Number && m.LatestBlockHash == latest.Hash)
        );
    }

    [Test]
    public void Should_not_send_invalid_BlockRangeUpdate()
    {
        (BlockHeader earliest, BlockHeader latest) = (Build.A.BlockHeader.WithNumber(42).TestObject, Build.A.BlockHeader.WithNumber(0).TestObject);

        Assert.Catch<Exception>(() => _handler.NotifyOfNewRange(earliest, latest));

        _session.DidNotReceive().DeliverMessage(Arg.Any<BlockRangeUpdateMessage>());
    }

    [Test]
    public void Should_handle_BlockRangeUpdate([Values(2UL, 1_000_000_000UL)] ulong latest)
    {
        using BlockRangeUpdateMessage msg = new()
        {
            EarliestBlock = 1,
            LatestBlock = latest,
            LatestBlockHash = Keccak.Compute("2")
        };

        HandleIncomingStatusMessage();
        HandleZeroMessage(msg, Eth69MessageCode.BlockRangeUpdate);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_handler.HeadNumber, Is.EqualTo(msg.LatestBlock));
            Assert.That(_handler.HeadHash, Is.EqualTo(msg.LatestBlockHash));
        }
    }

    [Test]
    public void Conditional_head_update_preserves_a_new_announcement([Values] bool sameHeight)
    {
        HandleIncomingStatusMessage();
        _handler.SetHead(TestItem.KeccakA, 100);
        Hash256 expectedHash = _handler.HeadHash!;
        ulong expectedNumber = _handler.HeadNumber;
        using BlockRangeUpdateMessage announcement = new()
        {
            EarliestBlock = 0,
            LatestBlock = sameHeight ? 100UL : 200UL,
            LatestBlockHash = TestItem.KeccakB
        };

        HandleZeroMessage(announcement, Eth69MessageCode.BlockRangeUpdate);
        bool replaced = _handler.TrySetHead(expectedHash, expectedNumber, expectedHash, 50);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replaced, Is.False);
            Assert.That(_handler.HeadHash, Is.EqualTo(announcement.LatestBlockHash));
            Assert.That(_handler.HeadNumber, Is.EqualTo(announcement.LatestBlock));
        }
        Assert.That(_handler.TrySetHead(announcement.LatestBlockHash, announcement.LatestBlock, TestItem.KeccakC, 300), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_handler.HeadHash, Is.EqualTo(TestItem.KeccakC));
            Assert.That(_handler.HeadNumber, Is.EqualTo(300UL));
        }
    }

    private static IEnumerable<TestCaseData> InvalidBlockRangeUpdates()
    {
        yield return new TestCaseData(2UL, 1UL, Keccak.Compute("2")).SetName("earliest_after_latest");
        yield return new TestCaseData(1UL, 2UL, Keccak.Zero).SetName("empty_hash");
    }

    [TestCaseSource(nameof(InvalidBlockRangeUpdates))]
    public void Should_disconnect_on_invalid_BlockRangeUpdate(ulong earliestBlock, ulong latestBlock, Hash256 latestBlockHash)
    {
        HandleIncomingStatusMessage();
        ulong headNumber = _handler.HeadNumber;
        Hash256? headHash = _handler.HeadHash;

        using BlockRangeUpdateMessage msg = new()
        {
            EarliestBlock = earliestBlock,
            LatestBlock = latestBlock,
            LatestBlockHash = latestBlockHash
        };

        HandleZeroMessage(msg, Eth69MessageCode.BlockRangeUpdate);

        using (Assert.EnterMultipleScope())
        {
            _session.Received().InitiateDisconnect(DisconnectReason.InvalidBlockRangeUpdate, Arg.Any<string>());
            Assert.That(_handler.HeadNumber, Is.EqualTo(headNumber));
            Assert.That(_handler.HeadHash, Is.EqualTo(headHash));
        }
    }

    [Test]
    public void On_init_sends_a_status_message() =>
        // init is called in Setup
        _session.Received(1).DeliverMessage(Arg.Is<StatusMessage69>(m =>
            m.ProtocolVersion == 69
            && m.Protocol == Protocol.Eth
            && m.GenesisHash == _genesisBlock.Hash
            && m.LatestBlockHash == _genesisBlock.Hash
            && m.EarliestBlock == 0));

    [Test]
    public void Status_range_remains_consistent_when_the_lowest_block_advances_after_the_head_snapshot()
    {
        _syncManager.LowestBlock.Returns(_genesisBlock.Number + 1);
        _session.ClearReceivedCalls();

        typeof(Eth69ProtocolHandler).GetMethod("NotifyOfStatus", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(_handler, [_genesisBlock.Header]);

        _session.Received(1).DeliverMessage(Arg.Is<StatusMessage69>(message =>
            message.EarliestBlock == message.LatestBlock && message.LatestBlock == _genesisBlock.Number));
    }

    private void HandleIncomingStatusMessage()
    {
        using StatusMessage69 statusMsg = new() { ProtocolVersion = 69, GenesisHash = _genesisBlock.Hash!, LatestBlockHash = _genesisBlock.Hash! };

        using DisposableByteBuffer statusPacket = _svc.ZeroSerialize(statusMsg).AsDisposable();
        statusPacket.ReadByte();
        _handler.HandleMessage(new NettyBufferPacket(statusPacket) { PacketType = 0 });
    }

    private void HandleZeroMessage<T>(T msg, int messageCode) where T : P2PMessage
    {
        using DisposableByteBuffer uOpsPacket = _svc!.ZeroSerialize(msg).AsDisposable();
        uOpsPacket.ReadByte();
        _handler!.HandleMessage(new NettyBufferPacket(uOpsPacket) { PacketType = (byte)messageCode });
    }

    private IOwnedReadOnlyList<TxReceipt[]?> RequestReceipts(params Hash256[] hashes)
    {
        using GetReceiptsMessage66 msg66 = new(1111, new(hashes.ToPooledList()));
        ReceiptsMessage69? response = null;
        _session.When(session => session.DeliverMessage(Arg.Any<ReceiptsMessage69>()))
            .Do(call => response = (ReceiptsMessage69)call[0]);

        HandleIncomingStatusMessage();
        HandleZeroMessage(msg66, Eth63MessageCode.GetReceipts);

        Assert.That(response, Is.Not.Null);
        return response!.EthMessage.TxReceipts;
    }

    [Test]
    public void Status_and_updates_preserve_the_history_boundary()
    {
        using RangeContext context = new();
        context.Status(50, context.InitialHead);
        Assert.That(((ISyncPeer)context.Handler).EarliestBlockNumber, Is.EqualTo(50));
        context.Deliver(new BlockRangeUpdateMessage { EarliestBlock = 70, LatestBlock = 101, LatestBlockHash = TestItem.KeccakA });
        Assert.That(((ISyncPeer)context.Handler).EarliestBlockNumber, Is.EqualTo(70));
    }

    [Test, CancelAfter(30_000)]
    public async Task Distant_range_preserves_the_raw_claim_after_a_matching_head_response(
        [Values(101UL, 10_000UL, ulong.MaxValue - 1)] ulong announcedNumber, [Values] bool initialStatus, CancellationToken cancellationToken)
    {
        using RangeContext context = new();
        BlockHeader announced = Build.A.BlockHeader.WithNumber(announcedNumber).TestObject;
        if (initialStatus) context.Status(0, announced);
        else
        {
            context.Status(0, context.InitialHead);
            await context.AnswerHead(context.InitialHead, cancellationToken);
            context.Deliver(new BlockRangeUpdateMessage { EarliestBlock = 0, LatestBlock = announcedNumber, LatestBlockHash = announced.Hash! });
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Handler.HeadNumber, Is.EqualTo(announcedNumber));
            Assert.That(context.Handler.HeadHash, Is.EqualTo(announced.Hash));
        }

        await context.AnswerHead(announced, cancellationToken);

        Assert.That(context.Handler.HeadNumber, Is.EqualTo(announcedNumber));
        context.Session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test, CancelAfter(30_000)]
    public async Task Incorrect_head_response_cannot_change_the_raw_distant_claim(CancellationToken cancellationToken)
    {
        using RangeContext context = new();
        context.Status(0, context.InitialHead);
        await context.AnswerHead(context.InitialHead, cancellationToken);
        BlockHeader announced = Build.A.BlockHeader.WithNumber(10_000).TestObject;
        context.Deliver(new BlockRangeUpdateMessage { EarliestBlock = 0, LatestBlock = 10_000, LatestBlockHash = announced.Hash! });
        BlockHeader reply = Build.A.BlockHeader.WithNumber(10_001).TestObject;

        await context.AnswerHead(announced, cancellationToken, reply);

        Assert.That(context.Handler.HeadNumber, Is.EqualTo(10_000));
        context.Session.Received(1).InitiateDisconnect(DisconnectReason.UnexpectedHeaderHash, Arg.Any<string>());
    }

    [Test, CancelAfter(30_000)]
    public async Task Header_batch_preserves_the_requested_direction([Values] bool reverse, CancellationToken cancellationToken)
    {
        using RangeContext context = new();
        context.Status(0, context.InitialHead);
        await context.AnswerHeaders(reverse, cancellationToken);
    }

    private sealed class RangeContext : IDisposable
    {
        private readonly IMessageSerializationService _serializer;
        private readonly List<P2PMessage> _sent = [];
        public ISession Session { get; } = Substitute.For<ISession>();
        public Eth69ProtocolHandler Handler { get; }
        public BlockHeader InitialHead { get; } = Build.A.BlockHeader.WithNumber(100).TestObject;

        public RangeContext()
        {
            Session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));
            Session.When(session => session.DeliverMessage(Arg.Any<P2PMessage>())).Do(call => _sent.Add(call.Arg<P2PMessage>()));
            ISyncServer server = Substitute.For<ISyncServer>();
            server.Genesis.Returns(Build.A.Block.Genesis.TestObject.Header);
            server.Head.Returns(InitialHead);
            IChainHeadSpecProvider specs = Substitute.For<IChainHeadSpecProvider>();
            _serializer = Build.A.SerializationService().WithEth69(specs).TestObject;
            Handler = new(Session, _serializer, Substitute.For<INodeStatsManager>(), server, RunImmediatelyScheduler.Instance,
                Substitute.For<ITxPool>(), Substitute.For<IGossipPolicy>(), new ForkInfo(specs, server), LimboLogs.Instance,
                Substitute.For<ITxPoolConfig>(), specs);
            Handler.Init();
        }

        public void Status(ulong earliest, BlockHeader head) => Deliver(new StatusMessage69
        {
            ProtocolVersion = 69,
            GenesisHash = Build.A.Block.Genesis.TestObject.Hash!,
            EarliestBlock = earliest,
            LatestBlock = head.Number,
            LatestBlockHash = head.Hash!
        });

        public void Deliver<T>(T message) where T : P2PMessage
        {
            using (message)
            using (DisposableByteBuffer packet = _serializer.ZeroSerialize(message).AsDisposable())
            {
                packet.ReadByte();
                Handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = (byte)message.PacketType });
            }
        }

        public async Task AnswerHead(BlockHeader header, CancellationToken cancellationToken, BlockHeader? reply = null)
        {
            Task<BlockHeader?> response = ((ISyncPeer)Handler).GetHeadBlockHeader(header.Hash, cancellationToken);
            HeadersRequest request = (HeadersRequest)_sent[^1];
            Deliver(new HeadersResponse(request.RequestId, new(new ArrayPoolList<BlockHeader>([reply ?? header]))));
            BlockHeader? returned = await response;
            if (reply is null) Assert.That(returned!.Hash, Is.EqualTo(header.Hash));
        }

        public async Task AnswerHeaders(bool reverse, CancellationToken cancellationToken)
        {
            Task<IOwnedReadOnlyList<BlockHeader>?> response = ((ISyncPeer)Handler).GetBlockHeaders(InitialHead.Hash!, 65, 0, reverse, cancellationToken);
            Assert.That(_sent[^1], Is.InstanceOf<HeadersRequest>());
            HeadersRequest request = (HeadersRequest)_sent[^1];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request.EthMessage.StartBlockHash, Is.EqualTo(InitialHead.Hash));
                Assert.That(request.EthMessage.MaxHeaders, Is.EqualTo(65));
                Assert.That(request.EthMessage.Skip, Is.Zero);
                Assert.That(request.EthMessage.Reverse, Is.EqualTo(reverse ? 1 : 0));
            }
            Deliver(new HeadersResponse(request.RequestId, new(new ArrayPoolList<BlockHeader>([InitialHead]))));
            using IOwnedReadOnlyList<BlockHeader>? returned = await response;
            Assert.That(returned, Is.Not.Null);
            Assert.That(returned![0].Hash, Is.EqualTo(InitialHead.Hash));
        }

        public void Dispose()
        {
            Handler.Dispose();
            foreach (P2PMessage message in _sent) message.Dispose();
            Session.Dispose();
        }
    }
}
