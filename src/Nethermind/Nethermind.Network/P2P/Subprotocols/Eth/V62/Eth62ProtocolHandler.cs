// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.Contract.Messages;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Utils;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V62
{
    public class Eth62ProtocolHandler : SyncPeerProtocolHandlerBase, IKnownTransactionFilter, IFrameTransactionGate
    {
        protected bool _statusReceived;
        private readonly TxFloodController _floodController;
        private readonly InboundTransactionBudget _transactionBudget;
        protected readonly ITxPool _txPool;
        private readonly IGossipPolicy _gossipPolicy;
        private readonly ITxGossipPolicy _txGossipPolicy;
        private LruKeyCache<Hash256AsKey>? _lastBlockNotificationCache;
        private LruKeyCache<Hash256AsKey> LastBlockNotificationCache => _lastBlockNotificationCache ??= new(10, "LastBlockNotificationCache");
        private readonly Func<TransactionsRequest, CancellationToken, ValueTask> _handleSlow;
        private readonly Func<TransactionsRequest, CancellationToken, ValueTask> _handlePooledTransactionsSlow;

        protected readonly record struct TransactionsRequest(IOwnedReadOnlyList<MempoolTransaction> Transactions, int StartIndex)
        {
            internal IDisposable? WorkReservation { get; init; }
            internal bool MadeHashingProgress { get; init; }
            internal bool Solicited { get; init; }
            internal PooledTransactionRequests.ResponseContext? ResponseContext { get; init; }
        }

        /// <summary>Signature kept for handlers built against the earlier contract; uses the system clock.</summary>
        public Eth62ProtocolHandler(ISession session,
            IMessageSerializationService serializer,
            INodeStatsManager statsManager,
            ISyncServer syncServer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ITxPool txPool,
            IGossipPolicy gossipPolicy,
            ILogManager logManager,
            ITxGossipPolicy? transactionsGossipPolicy)
            : this(session, serializer, statsManager, syncServer, backgroundTaskScheduler, txPool, gossipPolicy, logManager,
                transactionsGossipPolicy, TimeProvider.System)
        {
        }

        public Eth62ProtocolHandler(ISession session,
            IMessageSerializationService serializer,
            INodeStatsManager statsManager,
            ISyncServer syncServer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ITxPool txPool,
            IGossipPolicy gossipPolicy,
            ILogManager logManager,
            ITxGossipPolicy? transactionsGossipPolicy = null,
            TimeProvider? timeProvider = null)
            : base(session, serializer, statsManager, syncServer, backgroundTaskScheduler, logManager, timeProvider)
        {
            _transactionBudget = new(backgroundTaskScheduler);
            _floodController = new TxFloodController(this, Timestamper.Default, Logger);
            _txPool = txPool ?? throw new ArgumentNullException(nameof(txPool));
            _gossipPolicy = gossipPolicy ?? throw new ArgumentNullException(nameof(gossipPolicy));
            _txGossipPolicy = transactionsGossipPolicy ?? TxPool.ShouldGossip.Instance;
            _handleSlow = HandleSlow;
            _handlePooledTransactionsSlow = HandlePooledTransactionsSlow;
        }

        public void DisableTxFiltering() => _floodController.IsEnabled = false;

        private protected bool IsTransactionGossipAllowed() => _floodController.IsAllowed();

        private protected void ReportPooledTransactionRequest(ReadOnlySpan<ValueHash256> hashes) =>
            _floodController.ReportPooledTransactionRequest(hashes);

        internal long RequestedPooledTransactionHashes => _floodController.RequestedPooledTransactionHashes;

        internal bool IsFloodDowngraded => _floodController.IsDowngraded;

        private protected void IgnorePooledTransactionResponse() => _floodController.ClearPooledTransactionRequests();

        public static string Code => Protocol.Eth;
        public override byte ProtocolVersion => EthVersions.Eth62;
        public override string ProtocolCode => Protocol.Eth;
        public override int MessageIdSpaceSize => 8;
        public override string Name => "eth62";
        protected override TimeSpan InitTimeout => Timeouts.Eth62Status;
        protected bool CanReceiveTransactions => _txGossipPolicy.ShouldListenToGossipedTransactions;

        protected virtual void EnrichStatusMessage(StatusMessage statusMessage) { }

        public override void Init()
        {
            if (Logger.IsTrace) Logger.Trace($"{Name} subprotocol initializing with {Node?.ToString("c"):hide}");

            if (SyncServer.Head is null)
            {
                throw new InvalidOperationException($"Cannot initialize {Name} without the head block set");
            }

            BlockHeader head = SyncServer.Head;
            NotifyOfStatus(head);

            CheckProtocolInitTimeout().ContinueWith(x =>
            {
                if (x.IsFaulted && Logger.IsError)
                {
                    Logger.Error($"Error during {Name} handler timeout logic", x.Exception);
                }
            });
        }

        protected sealed override void BeforeHandleMessage(ZeroPacket message) => ThrowIfStatusWasNotReceived(message.PacketType);

        protected override bool HandleMessageCore(ZeroPacket message)
        {
            int size = message.Content.Length;

            bool CanAcceptBlockGossip()
            {
                if (_gossipPolicy.ShouldDisconnectGossipingNodes)
                {
                    const string postFinalized = $"NewBlock message received after FIRST_FINALIZED_BLOCK PoS block. Disconnecting Peer.";
                    ReportIn(postFinalized, size);
                    Disconnect(DisconnectReason.GossipingInPoS, postFinalized);
                    return false;
                }

                if (_gossipPolicy.ShouldDiscardBlocks)
                {
                    const string postTransition = $"NewBlock message received after TERMINAL_TOTAL_DIFFICULTY PoS block. Ignoring Message.";
                    ReportIn(postTransition, size);
                    return false;
                }

                return true;
            }

            switch (message.PacketType)
            {
                case Eth62MessageCode.Status:
                    {
                        using StatusMessage statusMsg = DeserializeStatus<StatusMessage>(message);
                        ReportIn(statusMsg, size);
                        Handle(statusMsg);
                        return true;
                    }
                case Eth62MessageCode.NewBlockHashes:
                    if (CanAcceptBlockGossip())
                    {
                        using NewBlockHashesMessage newBlockHashesMessage = Deserialize<NewBlockHashesMessage>(message);
                        ReportIn(newBlockHashesMessage, size);
                        Handle(newBlockHashesMessage);
                    }
                    return true;
                case Eth62MessageCode.Transactions:
                    if (CanReceiveTransactions)
                    {
                        if (IsTransactionGossipAllowed())
                        {
                            if (!TryDeserializeTransactions(message, out TransactionsMessage? txMsg, static txMessage => txMessage))
                                return true;
                            ReportIn(txMsg, size);
                            Handle(txMsg);
                        }
                        else
                        {
                            const string txFlooding = $"Ignoring {nameof(TransactionsMessage)} because of message flooding.";
                            ReportIn(txFlooding, size);
                        }
                    }
                    else
                    {
                        const string ignored = $"{nameof(TransactionsMessage)} ignored, syncing";
                        ReportIn(ignored, size);
                    }

                    return true;
                case Eth62MessageCode.GetBlockHeaders:
                    HandleInBackground<GetBlockHeadersMessage, BlockHeadersMessage>(message, Handle);
                    return true;
                case Eth62MessageCode.BlockHeaders:
                    _headersRequests.GetPendingRequest();
                    BlockHeadersMessage headersMsg = Deserialize<BlockHeadersMessage>(message);
                    ReportIn(headersMsg, size);
                    Handle(headersMsg, size);
                    return true;
                case Eth62MessageCode.GetBlockBodies:
                    HandleInBackground<GetBlockBodiesMessage, BlockBodiesMessage>(message, Handle);
                    return true;
                case Eth62MessageCode.BlockBodies:
                    _bodiesRequests.GetPendingRequest();
                    BlockBodiesMessage bodiesMsg = Deserialize<BlockBodiesMessage>(message);
                    ReportIn(bodiesMsg, size);
                    HandleBodies(bodiesMsg, size);
                    return true;
                case Eth62MessageCode.NewBlock:
                    if (CanAcceptBlockGossip())
                    {
                        HandleInBackground<NewBlockMessage>(message, Handle);
                    }
                    return true;
                default:
                    return false;
            }
        }

        protected void ThrowIfStatusWasNotReceived(int packetType)
        {
            if (!_statusReceived && packetType != Eth62MessageCode.Status)
            {
                throw new SubprotocolException($"No {nameof(StatusMessage)} received prior to communication with {Node:c}.");
            }
        }

        /// <summary>Deserializes the peer's Status message.</summary>
        /// <remarks>
        /// A first Status that fails to decode can't be validated, so the peer is reported as failing validation, as a
        /// peer on another network is. Otherwise it is dialed again whenever its disconnect delay runs out. A later Status
        /// isn't reported, as the peer's first one decoded.
        /// </remarks>
        /// <exception cref="RlpReaderException">The Status fails to decode.</exception>
        private protected T DeserializeStatus<T>(ZeroPacket message) where T : P2PMessage
        {
            try
            {
                return Deserialize<T>(message);
            }
            catch (RlpReaderException) when (!_statusReceived)
            {
                StatsManager.ReportFailedValidation(Session.Node, CompatibilityValidationType.InvalidStatus);
                throw;
            }
        }

        private bool CanGossip => _gossipPolicy.CanGossipBlocks;

        private void Handle(StatusMessage status)
        {
            if (_statusReceived)
            {
                throw new SubprotocolException($"{nameof(StatusMessage)} has already been received in the past");
            }

            _statusReceived = true;
            _remoteHeadBlockHash = status.BestHash;

            ReceivedProtocolInitMsg(status);

            SyncPeerProtocolInitializedEventArgs eventArgs = new(this)
            {
                NetworkId = status.NetworkId,
                BestHash = status.BestHash,
                GenesisHash = status.GenesisHash,
                Protocol = status.Protocol,
                ProtocolVersion = status.ProtocolVersion,
                ForkId = status.ForkId,
                TotalDifficulty = status.TotalDifficulty
            };

            Session.IsNetworkIdMatched = SyncServer.NetworkId == status.NetworkId;
            TotalDifficulty = status.TotalDifficulty;
            HeadHash = status.BestHash;
            NotifyProtocolInitialized(eventArgs);
        }

        private protected bool TryDeserializeTransactions<T>(ZeroPacket packet, [NotNullWhen(true)] out T? message, Func<T, TransactionsMessage> getTransactions, bool pooledResponse = false)
            where T : P2PMessage
        {
            message = null;
            RlpReader ctx = new(packet.Content);
            if (typeof(T) == typeof(V66.Messages.PooledTransactionsMessage))
            {
                ctx = ctx.EnterSequence(out _);
                ctx.DecodeLong();
            }
            int transactionCount = TransactionsMessageSerializer.ReadTransactionCount(ref ctx);
            InboundTransactionBudget.Reservation? reservation = _transactionBudget.TryReserve(packet.Content.Length, transactionCount);
            if (reservation is null)
            {
                // Locally discarded responses cannot be judged for usefulness. As with scheduler rejection,
                // resetting both sampling windows avoids false penalties but also discards unrelated evidence.
                if (pooledResponse)
                    IgnorePooledTransactionResponse();
                ReportIn("Transaction message ignored, inbound byte budget exhausted", packet.Content.Length);
                return false;
            }

            try
            {
                using (TransactionsMessageSerializer.SkipUnsupportedFrameTransactions(this))
                // Pooled responses keep known items: the flood controller and announcement checks judge the response as sent.
                using (TransactionsMessageSerializer.SkipKnown(typeof(T) == typeof(TransactionsMessage) ? this : null))
                {
                    message = Deserialize<T>(packet);
                }
                TransactionsMessage transactions = getTransactions(message);
                reservation.Attach(transactions.Transactions);
                transactions.Transactions = reservation;
                reservation = null;
                return true;
            }
            finally
            {
                reservation?.Dispose();
            }
        }

        bool IKnownTransactionFilter.TrySettleKnown(in ValueHash256 hash, TxType type, int size)
        {
            // A closing peer's transactions are dropped by HandleSlow, so none is settled.
            if (Session.IsClosing
                || !MatchesAnnouncedShape(in hash, type, size)
                || _txPool is not IRecyclableTxPool recyclablePool
                || !recyclablePool.TrySubmitKnown(in hash))
            {
                return false;
            }

            NotifiedTransactions.Set(hash);
            _floodController.Report(AcceptTxResult.AlreadyKnown);
            return true;
        }

        bool IFrameTransactionGate.AreFrameTransactionsSupported() => FrameTxsEnabled();

        void IFrameTransactionGate.ReportUnsupportedFrameTransaction()
        {
            TxPool.Metrics.PendingTransactionsNotSupportedTxType++;
            _floodController.Report(AcceptTxResult.NotSupportedTxType);
        }

        private protected virtual bool FrameTxsEnabled() => true;

        /// <summary>Whether a broadcast transaction matches whatever this peer announced about its type and size.</summary>
        /// <remarks>
        /// Lets a known transaction be settled undecoded only when <see cref="HandleSlow"/> would also accept its shape;
        /// on a mismatch the transaction is decoded, and rejected there.
        /// </remarks>
        private protected virtual bool MatchesAnnouncedShape(in ValueHash256 hash, TxType type, int size) => true;

        protected void Handle(TransactionsMessage msg)
        {
            // EIP-4844: blob transactions are only announced, never broadcast.
            if (ContainsBlobTransaction(msg.Transactions.AsSpan()))
            {
                ReturnUnsubmittedTransactions(msg.Transactions.AsSpan());
                msg.Transactions.Dispose();
                Disconnect(DisconnectReason.InvalidTxOrUncle, "blob transaction in a Transactions broadcast");
                return;
            }

            // Items the pre-decode size guard skips never reach PrepareAndSubmitTransaction,
            // so report them here to charge them against the flood controller.
            for (int i = 0; i < msg.SkippedCount; i++)
            {
                ReportReceivedTransaction(AcceptTxResult.MaxTxSizeExceeded);
            }

            if (msg.HasDeferredFrameHashes) ScheduleFrameTransactions(msg, pooled: false);
            else TryScheduleTransactions(msg, _handleSlow);
        }

        private static bool ContainsBlobTransaction(ReadOnlySpan<MempoolTransaction> transactions)
        {
            foreach (MempoolTransaction tx in transactions)
            {
                if (tx.CarriesBlobs) return true;
            }

            return false;
        }

        /// <summary>Reports the requested transactions that a pooled transactions response left out, so the pool can
        /// request them from another peer that announced them instead of waiting for the retry timeout.</summary>
        /// <remarks>The omissions were taken from the claimed request when the response arrived; see
        /// <see cref="PooledTransactionRequests.ResponseContext.CaptureUndelivered"/>.</remarks>
        private void ReportUndeliveredTransactions(PooledTransactionRequests.ResponseContext context,
            IMessageHandler<PooledTransactionRequestMessage> requester)
        {
            if (context.UndeliveredHashes is not { Count: > 0 } hashes) return;
            ArrayPoolList<long> generations = context.UndeliveredGenerations!;
            if (hashes.Count is 1 && !context.UndeliveredAllRequested)
            {
                ValueHash256 hash = hashes[0];
                _txPool.NotifyUndelivered(in hash, requester, generations[0]);
            }
            else
            {
                _txPool.NotifyUndelivered(hashes.AsReadOnlyMemory(), generations.AsReadOnlyMemory(), requester);
            }
        }

        private protected void HandlePooledTransactions(TransactionsMessage msg, bool solicited = false,
            PeerWorkQuota.Reservation? reservation = null, PooledTransactionRequests.ResponseContext? context = null)
        {
            if (msg.HasDeferredFrameHashes)
            {
                context?.Dispose();
                ScheduleFrameTransactions(msg, pooled: true);
            }
            else if (!TryScheduleTransactions(msg, _handlePooledTransactionsSlow, solicited, reservation, context))
            {
                IgnorePooledTransactionResponse();
            }
        }

        private static readonly TimeSpan HashingSlice = TimeSpan.FromMilliseconds(50);

        private protected void ScheduleFrameTransactions(TransactionsMessage message, bool pooled,
            PooledTransactionRequests.Request? snapshot = null, Func<PooledTransactionRequests.ResponseContext>? createContext = null)
        {
            if (!TryScheduleTransactions(message, HashAndHandle, snapshot is not null, snapshot?.Reservation))
            {
                snapshot?.Dispose();
                if (pooled) IgnorePooledTransactionResponse();
            }

            ValueTask HashAndHandle(TransactionsRequest request, CancellationToken cancellationToken)
            {
                bool progressed = false;
                bool rescheduled = false;
                bool transferred = false;
                try
                {
                    ReadOnlySpan<MempoolTransaction> transactions = request.Transactions.AsSpan();
                    long started = Stopwatch.GetTimestamp();
                    for (int i = request.StartIndex; ; i++)
                    {
                        if (Session.IsClosing) return ValueTask.CompletedTask;
                        bool sliceUsed = i > request.StartIndex && i < transactions.Length
                            && Stopwatch.GetElapsedTime(started) >= HashingSlice;
                        if (sliceUsed || cancellationToken.IsCancellationRequested)
                        {
                            rescheduled = i > request.StartIndex && BackgroundTaskScheduler.TryRescheduleBackgroundTask(
                                request with { StartIndex = i }, HashAndHandle, request.WorkReservation,
                                static (continued, lease) => continued with { WorkReservation = lease });
                            return ValueTask.CompletedTask;
                        }

                        if (i == transactions.Length) break;
                        Transaction tx = transactions[i].Transaction;
                        if (tx.Type != TxType.FrameTx || tx.FullHash is not null) continue;
                        FrameTxHash.SetHashes(tx);
                        progressed = true;
                    }

                    request = request with { StartIndex = 0, MadeHashingProgress = progressed, ResponseContext = createContext?.Invoke() };
                    transferred = true;
                }
                catch (Exception exception) when (exception is RlpReaderException or SubprotocolException)
                {
                    RlpxErrorHandler.TryHandle(Session, exception, Logger);
                    return ValueTask.CompletedTask;
                }
                finally
                {
                    if (!rescheduled) snapshot?.Dispose();
                    if (!rescheduled && !transferred)
                    {
                        ReturnUnsubmittedTransactions(request.Transactions.AsSpan());
                        request.Transactions.Dispose();
                        if (pooled) IgnorePooledTransactionResponse();
                    }
                }

                if (pooled) return HandlePooledTransactionsSlow(request, cancellationToken);
                return HandleSlow(request, cancellationToken);
            }
        }

        private bool TryScheduleTransactions(TransactionsMessage msg, Func<TransactionsRequest, CancellationToken, ValueTask> handler,
            bool solicited = false, PeerWorkQuota.Reservation? reservation = null, PooledTransactionRequests.ResponseContext? context = null)
        {
            IOwnedReadOnlyList<MempoolTransaction> iList = msg.Transactions;
            if (!ScheduleTransactions(new TransactionsRequest(iList, 0) { Solicited = solicited, ResponseContext = context }, handler, reservation))
            {
                ReturnUnsubmittedTransactions(iList.AsSpan());
                iList.Dispose();
                context?.Dispose();
                return false;
            }

            return true;
        }

        private bool ScheduleTransactions(TransactionsRequest request, Func<TransactionsRequest, CancellationToken, ValueTask> handler,
            PeerWorkQuota.Reservation? reservation = null) =>
            BackgroundTaskScheduler.TryScheduleBackgroundTask(request, handler, request.Solicited,
                static (request, lease) => request with { WorkReservation = lease }, replyReservation: reservation);

        private ValueTask HandlePooledTransactionsSlow(TransactionsRequest request, CancellationToken cancellationToken)
        {
            bool transferred = false;
            try
            {
                _floodController.ReportPooledTransactionsReturned(request.Transactions.AsSpan());
                if ((!cancellationToken.IsCancellationRequested || request.MadeHashingProgress)
                    && request.ResponseContext is { } context
                    && this is IMessageHandler<PooledTransactionRequestMessage> requester)
                {
                    ReportUndeliveredTransactions(context, requester);
                }

                transferred = true;
                return HandleSlow(request, cancellationToken);
            }
            finally
            {
                if (!transferred)
                {
                    ReturnUnsubmittedTransactions(request.Transactions.AsSpan());
                    request.Transactions.Dispose();
                    request.ResponseContext?.Dispose();
                }
            }
        }

        protected virtual ValueTask HandleSlow(TransactionsRequest request, CancellationToken cancellationToken)
        {
            IOwnedReadOnlyList<MempoolTransaction> transactions = request.Transactions;
            ReadOnlySpan<MempoolTransaction> transactionsSpan = transactions.AsSpan();

            int currentIdx = request.StartIndex;
            bool isTrace = Logger.IsTrace;
            bool isTransferred = false;

            try
            {
                while (currentIdx < transactionsSpan.Length)
                {
                    // A disconnect requested by an earlier transaction (e.g. an invalid one) ends the message here,
                    // so a closing peer cannot have the rest of it validated. Disposal handled in finally.
                    if (Session.IsClosing)
                    {
                        return ValueTask.CompletedTask;
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        if (currentIdx == request.StartIndex && !request.MadeHashingProgress)
                        {
                            // Cancelled before processing any transaction; rescheduling would just loop. Disposal handled in finally.
                            return ValueTask.CompletedTask;
                        }

                        if (TryContinueTransactions(request, currentIdx))
                        {
                            isTransferred = true;
                        }

                        return ValueTask.CompletedTask;
                    }

                    // Submission can publish the transaction before throwing; ownership has escaped.
                    RetryRequestToken<ValueHash256> token = request.ResponseContext?.GetToken(currentIdx) ?? default;
                    PrepareAndSubmitTransaction(transactionsSpan[currentIdx++], isTrace, request.Solicited, token);
                }
            }
            finally
            {
                if (!isTransferred)
                {
                    ReturnUnsubmittedTransactions(transactionsSpan[currentIdx..]);
                    transactions.Dispose();
                    request.ResponseContext?.Dispose();
                }
            }

            return ValueTask.CompletedTask;
        }

        protected bool TryContinueTransactions(TransactionsRequest request, int index) =>
            BackgroundTaskScheduler.TryRescheduleBackgroundTask(request with { StartIndex = index, MadeHashingProgress = false }, _handleSlow,
                request.WorkReservation, static (continued, lease) => continued with { WorkReservation = lease });

        protected static void ReturnUnsubmittedTransactions(ReadOnlySpan<MempoolTransaction> transactions)
        {
            foreach (MempoolTransaction tx in transactions)
            {
                tx.NetworkWrapper?.ReturnPooledBuffers();
                tx.ClearPreHash();
                TxDecoder.TxObjectPool.Return(tx.Transaction);
            }
        }

        /// <summary>Submits an inbound transaction, transferring ownership to the pool or recycling it.</summary>
        /// <remarks>The caller must not access the transaction after submission.</remarks>
        protected void PrepareAndSubmitTransaction(MempoolTransaction tx, bool isTrace)
            => PrepareAndSubmitTransaction(tx, isTrace, false, default);

        private protected AcceptTxResult PrepareAndSubmitTransaction(MempoolTransaction tx, bool isTrace, bool solicited,
            in RetryRequestToken<ValueHash256> token)
        {
            tx.Timestamp = _timestamper.UnixTime.Seconds;
            if (tx.Hash is not null)
            {
                NotifiedTransactions.Set(FrameTxHash.GetFullHash(tx.Transaction).ValueHash256);
            }

            bool canRecycle = false;
            // This handler is the peer the pool charges for frame validation that ends in a rejection.
            AcceptTxResult accepted = _txPool is IRecyclableTxPool recyclablePool
                ? solicited && this is IMessageHandler<PooledTransactionRequestMessage> sender
                    ? recyclablePool.SubmitOwnedRequestedTx(tx, sender, token, out canRecycle)
                    : recyclablePool.SubmitOwnedTx(tx, this, out canRecycle)
                : _txPool.SubmitTx(tx, TxHandlingOptions.None);
            _floodController.Report(accepted);
            if (isTrace) Log(tx.Transaction, accepted);
            if (!accepted && canRecycle) ReturnUnsubmittedTransactions(new ReadOnlySpan<MempoolTransaction>(in tx));
            return accepted;

            void Log(Transaction tx, in AcceptTxResult accepted) => Logger.Trace($"{Node?.ToString("c"):hide} sent {tx.Hash} tx and it was {accepted} (chain ID = {tx.Signature?.ChainId})");
        }

        protected void ReportReceivedTransaction(in AcceptTxResult accepted) => _floodController.Report(accepted);

        private protected ArrayPoolList<RetryRequestToken<ValueHash256>> CaptureRequestTokens(ReadOnlySpan<ValueHash256> hashes)
        {
            ArrayPoolList<RetryRequestToken<ValueHash256>> tokens = new(hashes.Length, hashes.Length);
            if (_txPool is IRecyclableTxPool pool && this is IMessageHandler<PooledTransactionRequestMessage> sender)
                pool.CaptureRequestTokens(hashes, sender, tokens.AsSpan());
            return tokens;
        }

        private protected static RetryRequestConfirmation? GetRequestConfirmation(ArrayPoolList<RetryRequestToken<ValueHash256>> tokens)
        {
            foreach (RetryRequestToken<ValueHash256> token in tokens)
                if (token.Confirmation is not null) return token.Confirmation;
            return null;
        }

        private protected void CompleteRequest(RetryRequestConfirmation? confirmation, bool sent)
        {
            if (_txPool is IRecyclableTxPool pool) pool.CompleteRequest(confirmation, sent);
        }

        private void Handle(NewBlockHashesMessage newBlockHashes)
        {
            (Hash256, ulong)[] blockHashes = newBlockHashes.BlockHashes;
            for (int i = 0; i < blockHashes.Length; i++)
            {
                (Hash256 hash, ulong number) = blockHashes[i];
                SyncServer.HintBlock(hash, number, this);
            }
        }

        private ValueTask Handle(NewBlockMessage msg, CancellationToken cancellationToken)
        {
            try
            {
                SyncServer.AddNewBlock(msg.Block, msg.TotalDifficulty, this);
            }
            catch (Exception e) when (e is not EthSyncException)
            {
                if (Logger.IsDebug) Logger.Debug($"Handling {msg} from {Node?.ToString("c"):hide} failed: {e.Message:hide}");
            }

            return ValueTask.CompletedTask;
        }

        protected virtual void NotifyOfStatus(BlockHeader head)
        {
            StatusMessage statusMessage = new()
            {
                NetworkId = SyncServer.NetworkId,
                ProtocolVersion = ProtocolVersion,
                TotalDifficulty = SyncServer.GetTotalDifficulty(head) ?? head.Difficulty,
                BestHash = head.Hash!,
                GenesisHash = SyncServer.Genesis.Hash!
            };

            EnrichStatusMessage(statusMessage);

            Send(statusMessage);
        }

        public override void NotifyOfNewBlock(Block block, UInt256 totalDifficulty, SendBlockMode mode)
        {
            if (!CanGossip || !_gossipPolicy.ShouldGossipBlock(block.Header))
            {
                return;
            }

            if (block.Number < HeadNumber.SaturatingSub(Sync.MaxReorgLength))
            {
                return;
            }

            if (LastBlockNotificationCache.Set(block.Hash!))
            {
                switch (mode)
                {
                    case SendBlockMode.FullBlock:
                        SendNewBlock(block, totalDifficulty);
                        break;
                    case SendBlockMode.HashOnly:
                        HintNewBlock(block.Hash!, block.Number);
                        break;
                    default:
                        if (Logger.IsError) Logger.Error($"Unknown mode ({mode}) passed to {nameof(NotifyOfNewBlock)} - handling as {nameof(SendBlockMode.HashOnly)} mode");
                        HintNewBlock(block.Hash!, block.Number);
                        break;
                }
            }
        }

        private void SendNewBlock(Block block, UInt256 totalDifficulty)
        {
            if (Logger.IsTrace) Logger.Trace($"OUT {Counter:D5} NewBlock to {Node?.ToString("c"):hide}");

            NewBlockMessage msg = new() { Block = block, TotalDifficulty = totalDifficulty };

            Send(msg);
        }

        private void HintNewBlock(Hash256 blockHash, ulong number)
        {
            if (Logger.IsTrace) Logger.Trace($"OUT {Counter:D5} HintBlock to {Node?.ToString("c"):hide}");

            NewBlockHashesMessage msg = new((blockHash, number));
            Send(msg);
        }

        protected override void OnDisposed() { }
    }
}
