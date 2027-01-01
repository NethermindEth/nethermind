// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Consensus;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Network.Contract.Messages;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Eth.V65;
using Nethermind.Network.P2P.Subprotocols.Eth.V65.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages;
using Nethermind.Network.P2P.Utils;
using Nethermind.Network.Rlpx;
using Nethermind.Stats;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using System;
using System.Threading;
using System.Threading.Tasks;
using GetPooledTransactionsMessage = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage;
using PooledTransactionsMessage = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V66
{
    /// <summary>
    /// https://github.com/ethereum/EIPs/blob/master/EIPS/eip-2481.md
    /// </summary>
    public class Eth66ProtocolHandler : Eth65ProtocolHandler, IStaticProtocolInfo
    {
        private PooledTransactionRequests? _pooledTransactionRequests;

        private readonly MessageDictionary<GetBlockHeadersMessage, IOwnedReadOnlyList<BlockHeader>> _headersRequests66;
        private readonly MessageDictionary<GetBlockBodiesMessage, (OwnedBlockBodies, long)> _bodiesRequests66;
        private readonly MessageDictionary<GetNodeDataMessage, IByteArrayList> _nodeDataRequests66;
        private protected readonly MessageDictionary<GetReceiptsMessage, (IOwnedReadOnlyList<TxReceipt[]?>, long)> _receiptsRequests66;

        private static readonly Func<BlockHeadersMessage, int, IOwnedReadOnlyList<BlockHeader>> SelectBlockHeaders =
            static (message, _) => message.EthMessage.BlockHeaders!;
        private static readonly Func<BlockBodiesMessage, int, (OwnedBlockBodies, long)> SelectBlockBodies =
            static (message, size) => (message.EthMessage.Bodies!, size);
        private static readonly Func<ReceiptsMessage, int, (IOwnedReadOnlyList<TxReceipt[]?>, long)> SelectReceipts =
            static (message, size) => (message.EthMessage.TxReceipts, size);
        private static readonly Action<ReadOnlySpan<byte>, GetReceiptsMessage> ValidateReceipts =
            static (content, request) => ThrowIfReceiptsExceedRequest(content, 1, request.EthMessage);
        private static readonly Func<NodeDataMessage, int, IByteArrayList> SelectNodeData =
            static (message, _) => message.EthMessage.Data;

        /// <summary>Signature kept for handlers built against the earlier contract; uses the system clock.</summary>
        public Eth66ProtocolHandler(ISession session,
            IMessageSerializationService serializer,
            INodeStatsManager nodeStatsManager,
            ISyncServer syncServer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ITxPool txPool,
            IGossipPolicy gossipPolicy,
            IForkInfo forkInfo,
            ILogManager logManager,
            ITxGossipPolicy? transactionsGossipPolicy)
            : this(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool, gossipPolicy, forkInfo, logManager,
                transactionsGossipPolicy, TimeProvider.System)
        {
        }

        public Eth66ProtocolHandler(ISession session,
            IMessageSerializationService serializer,
            INodeStatsManager nodeStatsManager,
            ISyncServer syncServer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ITxPool txPool,
            IGossipPolicy gossipPolicy,
            IForkInfo forkInfo,
            ILogManager logManager,
            ITxGossipPolicy? transactionsGossipPolicy = null,
            TimeProvider? timeProvider = null)
            : base(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool, gossipPolicy, forkInfo, logManager, transactionsGossipPolicy, timeProvider)
        {
            _headersRequests66 = new MessageDictionary<GetBlockHeadersMessage, IOwnedReadOnlyList<BlockHeader>>(this);
            _bodiesRequests66 = new MessageDictionary<GetBlockBodiesMessage, (OwnedBlockBodies, long)>(this);
            _nodeDataRequests66 = new MessageDictionary<GetNodeDataMessage, IByteArrayList>(this);
            _receiptsRequests66 = new MessageDictionary<GetReceiptsMessage, (IOwnedReadOnlyList<TxReceipt[]?>, long)>(this);
        }

        public override string Name => "eth66";

        public static byte Version => EthVersions.Eth66;
        public override byte ProtocolVersion => Version;

        protected override bool HandleMessageCore(ZeroPacket message)
        {
            int size = message.Content.Length;

            switch (message.PacketType)
            {
                case Eth66MessageCode.GetBlockHeaders:
                    HandleInBackground<Eth66ProtocolHandler, GetBlockHeadersMessage, BlockHeadersMessage, GetBlockHeadersHandler>(message);
                    return true;
                case Eth66MessageCode.BlockHeaders:
                    HandleCorrelatedResponse(_headersRequests66, message, size, SelectBlockHeaders);
                    return true;
                case Eth66MessageCode.GetBlockBodies:
                    HandleInBackground<Eth66ProtocolHandler, GetBlockBodiesMessage, BlockBodiesMessage, GetBlockBodiesHandler>(message);
                    return true;
                case Eth66MessageCode.BlockBodies:
                    HandleCorrelatedResponse(_bodiesRequests66, message, size, SelectBlockBodies);
                    return true;
                case Eth66MessageCode.GetPooledTransactions:
                    HandleInBackground<Eth66ProtocolHandler, GetPooledTransactionsMessage, PooledTransactionsMessage, GetPooledTransactionsHandler>(message);
                    return true;
                case Eth66MessageCode.PooledTransactions:
                    if (CanReceiveTransactions)
                    {
                        if (!Eth66RequestId.TryPeek(message.Content, out long requestId))
                            throw new SubprotocolException($"Could not read request ID from {nameof(PooledTransactionsMessage)}.");
                        if (Volatile.Read(ref _pooledTransactionRequests) is not { } requests
                            || !requests.TryClaim(requestId, out PooledTransactionRequests.Request? requested))
                        {
                            ReportIn($"Uncorrelated {nameof(PooledTransactionsMessage)} response ignored", size);
                            return true;
                        }
                        HandleClaimedPooledTransactions(message, requested);
                    }
                    else
                    {
                        if (Eth66RequestId.TryPeek(message.Content, out long ignoredRequestId)
                            && Volatile.Read(ref _pooledTransactionRequests)?.TryClaim(ignoredRequestId,
                                out PooledTransactionRequests.Request? ignoredRequest, message.ReceivedAt) == true)
                            ignoredRequest!.Dispose();
                        IgnorePooledTransactionResponse();
                        const string ignored = $"{nameof(PooledTransactionsMessage)} ignored, syncing";
                        ReportIn(ignored, size);
                    }

                    return true;
                case Eth66MessageCode.GetReceipts:
                    HandleInBackground<Eth66ProtocolHandler, GetReceiptsMessage, ReceiptsMessage, GetReceiptsHandler>(message);
                    return true;
                case Eth66MessageCode.Receipts:
                    HandleCorrelatedResponse(_receiptsRequests66, message, size, SelectReceipts, ValidateReceipts);
                    return true;
                case Eth66MessageCode.GetNodeData:
                    HandleInBackground<Eth66ProtocolHandler, GetNodeDataMessage, NodeDataMessage, GetNodeDataHandler>(message);
                    return true;
                case Eth66MessageCode.NodeData:
                    HandleCorrelatedResponse(_nodeDataRequests66, message, size, SelectNodeData);
                    return true;
                default:
                    return base.HandleMessageCore(message);
            }
        }

        private protected void HandleClaimedPooledTransactions(ZeroPacket message, PooledTransactionRequests.Request snapshot,
            DateTimeOffset? receivedAt = null)
        {
            bool transferred = false;
            try
            {
                if (!TryDeserializeTransactions(message, out PooledTransactionsMessage? response, static txMessage => txMessage.EthMessage, pooledResponse: true))
                    return;
                ReportIn(response, message.Content.Length);
                if (response.EthMessage.HasDeferredFrameHashes && response.EthMessage.Transactions.Count <= snapshot.Hashes.Length)
                {
                    transferred = true;
                    ScheduleFrameResponse(response, snapshot, receivedAt);
                    return;
                }

                PooledTransactionRequests.ResponseContext context;
                try
                {
                    context = PreparePooledResponse(response, snapshot, receivedAt);
                }
                catch
                {
                    ReturnUnsubmittedTransactions(response.EthMessage.Transactions.AsSpan());
                    response.Dispose();
                    IgnorePooledTransactionResponse();
                    throw;
                }
                HandlePooledTransactions(response.EthMessage, solicited: true, snapshot.Reservation, context);
            }
            finally
            {
                if (!transferred) snapshot.Dispose();
            }
        }

        private void ScheduleFrameResponse(PooledTransactionsMessage response, PooledTransactionRequests.Request snapshot,
            DateTimeOffset? receivedAt) =>
            ScheduleFrameTransactions(response.EthMessage, pooled: true, snapshot, () => PreparePooledResponse(response, snapshot, receivedAt));

        private PooledTransactionRequests.ResponseContext PreparePooledResponse(PooledTransactionsMessage response,
            PooledTransactionRequests.Request snapshot, DateTimeOffset? receivedAt)
        {
            ReadOnlySpan<MempoolTransaction> transactions = response.EthMessage.Transactions.AsSpan();
            if (!MatchesPooledTransactionRequest(transactions, snapshot.Hashes))
                ThrowMismatchedPooledTransactionsResponse(response.RequestId);

            RecordOmittedBodies(snapshot, transactions);
            return snapshot.CreateResponseContext(transactions, receivedAt);
        }

        private protected virtual void RecordOmittedBodies(PooledTransactionRequests.Request snapshot, ReadOnlySpan<MempoolTransaction> received) { }

        private async Task<BlockHeadersMessage> Handle(GetBlockHeadersMessage getBlockHeaders, CancellationToken cancellationToken)
        {
            using GetBlockHeadersMessage message = getBlockHeaders;
            V62.Messages.BlockHeadersMessage ethBlockHeadersMessage = await FulfillBlockHeadersRequest(message.EthMessage, cancellationToken);
            return new BlockHeadersMessage(message.RequestId, ethBlockHeadersMessage);
        }

        private async Task<BlockBodiesMessage> Handle(GetBlockBodiesMessage getBlockBodies, CancellationToken cancellationToken)
        {
            using GetBlockBodiesMessage message = getBlockBodies;
            V62.Messages.BlockBodiesMessage ethBlockBodiesMessage = await FulfillBlockBodiesRequest(message.EthMessage, cancellationToken);
            return new BlockBodiesMessage(message.RequestId, ethBlockBodiesMessage);
        }

        private async Task<PooledTransactionsMessage> Handle(GetPooledTransactionsMessage getPooledTransactions, CancellationToken cancellationToken)
        {
            using GetPooledTransactionsMessage message = getPooledTransactions;
            return new PooledTransactionsMessage(message.RequestId,
                await FulfillPooledTransactionsRequest(message.EthMessage, cancellationToken));
        }

        protected async Task<ReceiptsMessage> Handle(GetReceiptsMessage getReceiptsMessage, CancellationToken cancellationToken)
        {
            using GetReceiptsMessage message = getReceiptsMessage;
            V63.Messages.ReceiptsMessage receiptsMessage = await FulfillReceiptsRequest(message.EthMessage, cancellationToken);
            return new ReceiptsMessage(message.RequestId, receiptsMessage);
        }

        private async Task<NodeDataMessage> Handle(GetNodeDataMessage getNodeDataMessage, CancellationToken cancellationToken)
        {
            using GetNodeDataMessage message = getNodeDataMessage;
            V63.Messages.NodeDataMessage nodeDataMessage = await FulfillNodeDataRequest(message.EthMessage, cancellationToken);
            return new NodeDataMessage(message.RequestId, nodeDataMessage);
        }

        protected void Handle(ReceiptsMessage msg, long size) => _receiptsRequests66.Handle(msg.RequestId, (msg.EthMessage.TxReceipts, size), size);

        private protected override void ExpirePooledTransactionRequests() => Volatile.Read(ref _pooledTransactionRequests)?.ExpirePending();

        private protected override bool TryTrackPooledTransactionRequest(P2PMessage message, PeerWorkQuota.Reservation reservation,
            bool reportUndelivered, ReadOnlySpan<long> requestGenerations, out RetryRequestConfirmation? confirmation)
        {
            confirmation = null;
            if (message is not GetPooledTransactionsMessage request) return false;
            using ArrayPoolList<RetryRequestToken<ValueHash256>> tokens = CaptureRequestTokens(request.EthMessage.Hashes.AsSpan());
            confirmation = GetRequestConfirmation(tokens);
            return PooledRequests.TryAdd(request.RequestId, request.EthMessage.Hashes.AsSpan(), reservation, tokens: tokens.AsSpan(),
                requestGenerations: requestGenerations, reportUndelivered: reportUndelivered);
        }

        protected override void HandleMessagesWithGenerations(ReadOnlySpan<ValueHash256> txHashes, ReadOnlySpan<long> requestGenerations) =>
            HandleMessagesWithGenerations<GetPooledTransactionsMessage>(txHashes, requestGenerations);

        private PooledTransactionRequests PooledRequests => LazyInitializer.EnsureInitialized(ref _pooledTransactionRequests,
            () => new(32, timeProvider: BackgroundTaskScheduler.TimeProvider));

        private protected override void CancelPooledTransactionRequest(P2PMessage message)
        {
            if (message is GetPooledTransactionsMessage request) _pooledTransactionRequests?.Cancel(request.RequestId);
        }

        protected override void OnDisposed()
        {
            PooledRequests.Dispose();
            base.OnDisposed();
        }

        protected override void Handle(NewPooledTransactionHashesMessage message) => RequestPooledTransactions<GetPooledTransactionsMessage>(message.Hashes);


        protected override async Task<IOwnedReadOnlyList<BlockHeader>> SendRequest(V62.Messages.GetBlockHeadersMessage message, CancellationToken token)
        {
            if (Logger.IsTrace)
            {
                Logger.Trace($"Sending headers request to {Session.Node?.ToString("c"):hide}:");
                Logger.Trace($"  Starting blockhash: {message.StartBlockHash}");
                Logger.Trace($"  Starting number: {message.StartBlockNumber}");
                Logger.Trace($"  Skip: {message.Skip}");
                Logger.Trace($"  Reverse: {message.Reverse}");
                Logger.Trace($"  Max headers: {message.MaxHeaders}");
            }

            using GetBlockHeadersMessage msg66 = new();
            msg66.EthMessage = message;

            return await SendRequestGenericEth66(
                _headersRequests66,
                msg66,
                TransferSpeedType.Headers,
                static (message) => $"{nameof(GetBlockHeadersMessage)} with {message.EthMessage.MaxHeaders} max headers",
                token);
        }

        protected override async Task<(OwnedBlockBodies, long)> SendRequest(V62.Messages.GetBlockBodiesMessage message, CancellationToken token)
        {
            if (Logger.IsTrace)
            {
                Logger.Trace("Sending bodies request:");
                Logger.Trace($"Blockhashes count: {message.BlockHashes.Count}");
            }

            using GetBlockBodiesMessage msg66 = new();
            msg66.EthMessage = message;
            return await SendRequestGenericEth66(
                _bodiesRequests66,
                msg66,
                TransferSpeedType.Bodies,
                static (message) => $"{nameof(GetBlockBodiesMessage)} with {message.EthMessage.BlockHashes.Count} block hashes",
                token);
        }

        protected override async Task<IByteArrayList> SendRequest(V63.Messages.GetNodeDataMessage message, CancellationToken token)
        {
            if (Logger.IsTrace)
            {
                Logger.Trace("Sending node data request:");
                Logger.Trace($"Keys count: {message.Hashes.Count}");
            }

            using GetNodeDataMessage msg66 = new();
            msg66.EthMessage = message;
            return await SendRequestGenericEth66(
                _nodeDataRequests66,
                msg66,
                TransferSpeedType.NodeData,
                static (_) => $"{nameof(GetNodeDataMessage)}",
                token);
        }

        protected override async Task<(IOwnedReadOnlyList<TxReceipt[]?>, long)> SendRequest(V63.Messages.GetReceiptsMessage message, CancellationToken token)
        {
            if (Logger.IsTrace)
            {
                Logger.Trace("Sending receipts request:");
                Logger.Trace($"Hashes count: {message.Hashes.Count}");
            }

            using GetReceiptsMessage msg66 = new();
            msg66.EthMessage = message;
            return await SendRequestGenericEth66(
                _receiptsRequests66,
                msg66,
                TransferSpeedType.Receipts,
                static (_) => $"{nameof(GetReceiptsMessage)}",
                token);
        }

        private Task<TResponse> SendRequestGenericEth66<T66, TResponse>(
            MessageDictionary<T66, TResponse> messageQueue,
            T66 message,
            TransferSpeedType speedType,
            Func<T66, string> describeRequestFunc,
            CancellationToken token
        )
            where T66 : P2PMessage, IEth66Message
        {
            Request<T66, TResponse> request = new(message);
            messageQueue.Send(request);

            return HandleResponse(request, speedType, describeRequestFunc, token);
        }

        public override void HandleMessage(PooledTransactionRequestMessage message)
        {
            using ArrayPoolList<Hash256> hashesToRetry = new(1) { new Hash256(message.TxHash) };
            RequestPooledTransactions<GetPooledTransactionsMessage>(hashesToRetry, registerForRetry: false);
        }

        public override void HandleMessages(ReadOnlySpan<ValueHash256> txHashes) =>
            HandleMessages<GetPooledTransactionsMessage>(txHashes);

        private readonly struct GetBlockHeadersHandler : ISyncServeRequestHandler<Eth66ProtocolHandler, GetBlockHeadersMessage, BlockHeadersMessage>
        {
            public static Task<BlockHeadersMessage> Execute(Eth66ProtocolHandler handler, GetBlockHeadersMessage request, CancellationToken cancellationToken) => handler.Handle(request, cancellationToken);
        }

        private readonly struct GetBlockBodiesHandler : ISyncServeRequestHandler<Eth66ProtocolHandler, GetBlockBodiesMessage, BlockBodiesMessage>
        {
            public static Task<BlockBodiesMessage> Execute(Eth66ProtocolHandler handler, GetBlockBodiesMessage request, CancellationToken cancellationToken) => handler.Handle(request, cancellationToken);
        }

        private readonly struct GetPooledTransactionsHandler : ISyncServeRequestHandler<Eth66ProtocolHandler, GetPooledTransactionsMessage, PooledTransactionsMessage>
        {
            public static Task<PooledTransactionsMessage> Execute(Eth66ProtocolHandler handler, GetPooledTransactionsMessage request, CancellationToken cancellationToken) => handler.Handle(request, cancellationToken);
        }

        private readonly struct GetReceiptsHandler : ISyncServeRequestHandler<Eth66ProtocolHandler, GetReceiptsMessage, ReceiptsMessage>
        {
            public static Task<ReceiptsMessage> Execute(Eth66ProtocolHandler handler, GetReceiptsMessage request, CancellationToken cancellationToken) => handler.Handle(request, cancellationToken);
        }

        private readonly struct GetNodeDataHandler : ISyncServeRequestHandler<Eth66ProtocolHandler, GetNodeDataMessage, NodeDataMessage>
        {
            public static Task<NodeDataMessage> Execute(Eth66ProtocolHandler handler, GetNodeDataMessage request, CancellationToken cancellationToken) => handler.Handle(request, cancellationToken);
        }

        [DoesNotReturn, StackTraceHidden]
        private static void ThrowMismatchedPooledTransactionsResponse(long requestId) =>
            throw new SubprotocolException($"Mismatched {nameof(PooledTransactionsMessage)} response ID {requestId}.");
    }
}
