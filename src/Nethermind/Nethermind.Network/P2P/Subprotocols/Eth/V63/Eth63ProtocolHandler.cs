// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Stats;
using Nethermind.Synchronization;
using Nethermind.TxPool;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V63
{
    public class Eth63ProtocolHandler : Eth62ProtocolHandler
    {
        private readonly MessageQueue<GetNodeDataMessage, IByteArrayList> _nodeDataRequests;

        private readonly MessageQueue<GetReceiptsMessage, (IOwnedReadOnlyList<TxReceipt[]?>, long)> _receiptsRequests;

        /// <summary>Signature kept for handlers built against the earlier contract; uses the system clock.</summary>
        public Eth63ProtocolHandler(ISession session,
            IMessageSerializationService serializer,
            INodeStatsManager nodeStatsManager,
            ISyncServer syncServer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ITxPool txPool,
            IGossipPolicy gossipPolicy,
            ILogManager logManager,
            ITxGossipPolicy? transactionsGossipPolicy)
            : this(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool, gossipPolicy, logManager,
                transactionsGossipPolicy, TimeProvider.System)
        {
        }

        public Eth63ProtocolHandler(ISession session,
            IMessageSerializationService serializer,
            INodeStatsManager nodeStatsManager,
            ISyncServer syncServer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ITxPool txPool,
            IGossipPolicy gossipPolicy,
            ILogManager logManager,
            ITxGossipPolicy? transactionsGossipPolicy = null,
            TimeProvider? timeProvider = null)
            : base(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool, gossipPolicy, logManager, transactionsGossipPolicy, timeProvider)
        {
            _nodeDataRequests = new MessageQueue<GetNodeDataMessage, IByteArrayList>(this);
            _receiptsRequests = new MessageQueue<GetReceiptsMessage, (IOwnedReadOnlyList<TxReceipt[]?>, long)>(this);
        }

        public override byte ProtocolVersion => EthVersions.Eth63;

        public override int MessageIdSpaceSize => 17; // magic number here following Go

        protected override bool HandleMessageCore(ZeroPacket message)
        {
            int size = message.Content.Length;

            switch (message.PacketType)
            {
                case Eth63MessageCode.GetReceipts:
                    HandleInBackground<GetReceiptsMessage, ReceiptsMessage>(message, Handle);
                    return true;
                case Eth63MessageCode.Receipts:
                    ThrowIfReceiptsExceedRequest(message.Content, null, _receiptsRequests.GetPendingRequest());
                    ReceiptsMessage receiptsMessage = Deserialize<ReceiptsMessage>(message);
                    ReportIn(receiptsMessage, size);
                    Handle(receiptsMessage, size);
                    return true;
                case Eth63MessageCode.GetNodeData:
                    HandleInBackground<GetNodeDataMessage, NodeDataMessage>(message, Handle);
                    return true;
                case Eth63MessageCode.NodeData:
                    _nodeDataRequests.GetPendingRequest();
                    NodeDataMessage nodeDataMessage = Deserialize<NodeDataMessage>(message);
                    ReportIn(nodeDataMessage, size);
                    Handle(nodeDataMessage, size);
                    return true;
                default:
                    return base.HandleMessageCore(message);
            }
        }

        public override string Name => "eth63";

        private void Handle(ReceiptsMessage msg, long size) => _receiptsRequests.Handle((msg.TxReceipts, size), size);

        private async Task<NodeDataMessage> Handle(GetNodeDataMessage msg, CancellationToken cancellationToken)
        {
            using GetNodeDataMessage message = msg;

            long startTime = Stopwatch.GetTimestamp();
            NodeDataMessage response = await FulfillNodeDataRequest(message, cancellationToken);
            if (Logger.IsTrace) Logger.Trace($"OUT {Counter:D5} NodeData to {Node?.ToString("c"):hide} in {Stopwatch.GetElapsedTime(startTime).TotalMilliseconds:N0}ms");

            return response;
        }

        protected Task<NodeDataMessage> FulfillNodeDataRequest(GetNodeDataMessage msg, CancellationToken cancellationToken)
        {
            IByteArrayList nodeData = SyncServer.GetNodeData(msg.Hashes, cancellationToken);
            return Task.FromResult(new NodeDataMessage(nodeData));
        }

        private void Handle(NodeDataMessage msg, int size) => _nodeDataRequests.Handle(msg.Data, size);

        public override bool CanGetNodeData => true;

        public override Task<IByteArrayList> GetNodeData(IReadOnlyList<Hash256> keys, CancellationToken token)
        {
            if (keys.Count == 0)
            {
                return Task.FromResult<IByteArrayList>(EmptyByteArrayList.Instance);
            }

            GetNodeDataMessage msg = new(keys.ToPooledList());

            // could use more array pooled lists (pooled memory) here.
            // maybe remeasure allocations on another network since goerli has been phased out.
            return SendRequest(msg, token);
        }
        public override Task<IOwnedReadOnlyList<TxReceipt[]?>> GetReceipts(IReadOnlyList<Hash256> blockHashes, CancellationToken token) =>
            GetReceipts(blockHashes, ReadOnlyMemory<int>.Empty, token);

        public override async Task<IOwnedReadOnlyList<TxReceipt[]?>> GetReceipts(IReadOnlyList<Hash256> blockHashes, ReadOnlyMemory<int> expectedReceiptCounts, CancellationToken token)
        {
            if (blockHashes.Count == 0)
            {
                return ArrayPoolList<TxReceipt[]?>.Empty();
            }

            IOwnedReadOnlyList<TxReceipt[]?> txReceipts = await _nodeStats.RunSizeAndLatencyRequestSizer<IOwnedReadOnlyList<TxReceipt[]?>, Hash256, TxReceipt[]?>(RequestType.Receipts, blockHashes, async clampedBlockHashes =>
                await SendRequest(new GetReceiptsMessage(clampedBlockHashes.ToPooledList())
                {
                    MaxReceiptsPerBlock = expectedReceiptCounts.ToArray()
                }, token));

            return txReceipts;
        }

        /// <summary>
        /// Rejects a receipts response that holds more blocks or receipts than <paramref name="request"/> allows, before it is decoded.
        /// </summary>
        /// <param name="content">The encoded response.</param>
        /// <param name="fieldsBeforeReceipts">See <see cref="ReceiptsResponseBudget.ThrowIfExceeded"/>.</param>
        /// <param name="request">The request the response answers.</param>
        protected static void ThrowIfReceiptsExceedRequest(ReadOnlySpan<byte> content, int? fieldsBeforeReceipts, GetReceiptsMessage request) =>
            ReceiptsResponseBudget.ThrowIfExceeded(content, fieldsBeforeReceipts, request.RequestedBlocks,
                request.MaxReceiptsPerBlock.Span, allowOmissions: true);

        protected virtual Task<IByteArrayList> SendRequest(GetNodeDataMessage message, CancellationToken token)
        {
            if (Logger.IsTrace)
            {
                Logger.Trace("Sending node data request:");
                Logger.Trace($"Keys count: {message.Hashes.Count}");
            }

            return SendRequestGeneric(
                _nodeDataRequests,
                message,
                TransferSpeedType.NodeData,
                static (_) => $"{nameof(GetNodeDataMessage)}",
                token);
        }

        protected virtual Task<(IOwnedReadOnlyList<TxReceipt[]?>, long)> SendRequest(GetReceiptsMessage message, CancellationToken token)
        {
            if (Logger.IsTrace)
            {
                Logger.Trace("Sending receipts request:");
                Logger.Trace($"Hashes count: {message.Hashes.Count}");
            }

            return SendRequestGeneric(
                _receiptsRequests,
                message,
                TransferSpeedType.Receipts,
                static (_) => $"{nameof(GetReceiptsMessage)}",
                token);
        }
    }
}
