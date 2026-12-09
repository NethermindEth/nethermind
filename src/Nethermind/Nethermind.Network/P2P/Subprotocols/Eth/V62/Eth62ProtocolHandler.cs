// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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
using Nethermind.Logging;
using Nethermind.Network.Contract.Messages;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V62
{
    public class Eth62ProtocolHandler : SyncPeerProtocolHandlerBase, IZeroProtocolHandler, IKnownTransactionFilter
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

        protected readonly record struct TransactionsRequest(
            IOwnedReadOnlyList<MempoolTransaction> Transactions,
            int StartIndex) : IDisposable
        {
            internal PooledTransactionRequests.Lease Snapshot { get; init; }
            public void Dispose() => Snapshot.Dispose();
        }

        public Eth62ProtocolHandler(ISession session,
            IMessageSerializationService serializer,
            INodeStatsManager statsManager,
            ISyncServer syncServer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ITxPool txPool,
            IGossipPolicy gossipPolicy,
            ILogManager logManager,
            ITxGossipPolicy? transactionsGossipPolicy = null)
            : base(session, serializer, statsManager, syncServer, backgroundTaskScheduler, logManager)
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

        private protected AnnounceResult NotifyAboutTx(
            in ValueHash256 hash,
            IMessageHandler<PooledTransactionRequestMessage> retryHandler,
            out long requestGeneration)
        {
            if (_txPool is IRequestGenerationTxPool generationAwarePool)
            {
                return generationAwarePool.NotifyAboutTx(in hash, retryHandler, out requestGeneration);
            }

            requestGeneration = 0;
            return _txPool.NotifyAboutTx(in hash, retryHandler);
        }

        private protected void NotifyUndelivered(
            in ValueHash256 hash,
            IMessageHandler<PooledTransactionRequestMessage> requestHandler,
            long requestGeneration)
        {
            if (_txPool is IRequestGenerationTxPool generationAwarePool)
            {
                generationAwarePool.NotifyUndelivered(in hash, requestHandler, requestGeneration);
            }
            else
            {
                _txPool.NotifyUndelivered(in hash, requestHandler);
            }
        }

        private protected void NotifyUndelivered(
            ReadOnlyMemory<ValueHash256> hashes,
            ReadOnlyMemory<long> requestGenerations,
            IMessageHandler<PooledTransactionRequestMessage> requestHandler)
        {
            if (_txPool is IRequestGenerationTxPool generationAwarePool)
            {
                generationAwarePool.NotifyUndelivered(hashes, requestGenerations, requestHandler);
            }
            else
            {
                _txPool.NotifyUndelivered(hashes, requestHandler);
            }
        }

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
                            if (!TryDeserializeTransactions(message, out TransactionsMessage txMsg, static txMessage => txMessage))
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
                    BlockHeadersMessage headersMsg = Deserialize<BlockHeadersMessage>(message);
                    ReportIn(headersMsg, size);
                    Handle(headersMsg, size);
                    return true;
                case Eth62MessageCode.GetBlockBodies:
                    HandleInBackground<GetBlockBodiesMessage, BlockBodiesMessage>(message, Handle);
                    return true;
                case Eth62MessageCode.BlockBodies:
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
            RlpReader ctx = new(packet.Content.Span);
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
                // Pooled responses keep every item: the flood controller and announcement checks judge the response as sent.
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

            TryScheduleTransactions(msg, _handleSlow);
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
        /// <remarks>An empty response confirms every requested hash is unavailable, so all requested hashes are
        /// reportable. Otherwise, a response lists what it delivers in request order, so only omissions before its
        /// last returned transaction are reportable. The unexamined suffix remains on the ordinary announcement path.
        /// A response out of that order reports nothing rather than reporting transactions it did deliver.</remarks>
        private protected void ReportUndeliveredTransactions(
            ReadOnlyMemory<ValueHash256> requested,
            ReadOnlyMemory<long> requestGenerations,
            ReadOnlySpan<MempoolTransaction> delivered,
            IMessageHandler<PooledTransactionRequestMessage> requester)
        {
            if (!requestGenerations.IsEmpty && requestGenerations.Length != requested.Length)
            {
                throw new ArgumentException("Hash and request-generation counts must match.", nameof(requestGenerations));
            }

            if (requestGenerations.IsEmpty && _txPool is IRequestGenerationTxPool)
            {
                return;
            }

            ReadOnlySpan<long> generations = requestGenerations.Span;
            if (delivered.Length == 0)
            {
                if (generations.IsEmpty)
                {
                    _txPool.NotifyUndelivered(requested, requester);
                }
                else
                {
                    NotifyUndelivered(requested, requestGenerations, requester);
                }

                return;
            }

            if (delivered.Length >= requested.Length) return;

            int maximumUndelivered = requested.Length - delivered.Length;
            using ArrayPoolListRef<ValueHash256> undelivered = new(0);
            using ArrayPoolListRef<long> undeliveredGenerations = new(0);
            int next = 0;
            for (int i = 0; i < requested.Length; i++)
            {
                ValueHash256 hash = requested.Span[i];
                if (next < delivered.Length && delivered[next].Hash?.ValueHash256 == hash)
                {
                    next++;
                    if (next == delivered.Length) break;
                }
                else
                {
                    if (undelivered.Count < maximumUndelivered && (generations.IsEmpty || generations[i] != 0))
                    {
                        undelivered.Add(hash);
                        if (!generations.IsEmpty) undeliveredGenerations.Add(generations[i]);
                    }
                }
            }

            if (next != delivered.Length) return;
            if (undelivered.Count is 0) return;
            NotifyUndelivered(undelivered, undeliveredGenerations, requester);
        }

        private void NotifyUndelivered(
            ArrayPoolListRef<ValueHash256> hashes,
            ArrayPoolListRef<long> generations,
            IMessageHandler<PooledTransactionRequestMessage> requester)
        {
            if (hashes.Count is 1)
            {
                ValueHash256 hash = hashes[0];
                if (generations.Count is 0)
                {
                    _txPool.NotifyUndelivered(in hash, requester);
                }
                else
                {
                    NotifyUndelivered(in hash, requester, generations[0]);
                }
            }
            else if (generations.Count is 0)
            {
                _txPool.NotifyUndelivered(hashes.AsReadOnlyMemory(), requester);
            }
            else
            {
                NotifyUndelivered(hashes.AsReadOnlyMemory(), generations.AsReadOnlyMemory(), requester);
            }
        }

        private protected void HandlePooledTransactions(TransactionsMessage msg, PooledTransactionRequests.Lease snapshot = default)
        {
            if (!TryScheduleTransactions(msg, _handlePooledTransactionsSlow, snapshot))
            {
                IgnorePooledTransactionResponse();
            }
        }

        private bool TryScheduleTransactions(
            TransactionsMessage msg,
            Func<TransactionsRequest, CancellationToken, ValueTask> handler,
            PooledTransactionRequests.Lease snapshot = default)
        {
            IOwnedReadOnlyList<MempoolTransaction> iList = msg.Transactions;
            TransactionsRequest request = new(iList, 0) { Snapshot = snapshot };
            if (!BackgroundTaskScheduler.TryScheduleBackgroundTask(request, handler))
            {
                ReturnUnsubmittedTransactions(iList.AsSpan());
                iList.Dispose();
                return false;
            }

            return true;
        }

        private async ValueTask HandlePooledTransactionsSlow(TransactionsRequest request, CancellationToken cancellationToken)
        {
            PooledTransactionRequests.Request snapshot = default;
            bool transferred = false;
            try
            {
                _floodController.ReportPooledTransactionsReturned(request.Transactions.AsSpan());
                if (!cancellationToken.IsCancellationRequested
                    && request.Snapshot.TryClaim(out snapshot)
                    && snapshot.ShouldReportUndelivered
                    && this is IMessageHandler<PooledTransactionRequestMessage> requester)
                {
                    ReportUndeliveredTransactions(
                        snapshot.HashesMemory,
                        snapshot.RequestGenerationsMemory,
                        request.Transactions.AsSpan(),
                        requester);
                }

                transferred = true;
                await HandleSlow(request with { Snapshot = default }, cancellationToken);
            }
            finally
            {
                if (!transferred)
                {
                    ReturnUnsubmittedTransactions(request.Transactions.AsSpan());
                    request.Transactions.Dispose();
                }

                snapshot.Dispose();
                request.Snapshot.Dispose();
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
                        if (currentIdx == request.StartIndex)
                        {
                            // Cancelled before processing any transaction; rescheduling would just loop. Disposal handled in finally.
                            return ValueTask.CompletedTask;
                        }

                        if (BackgroundTaskScheduler.TryScheduleBackgroundTask(new TransactionsRequest(transactions, currentIdx), _handleSlow))
                        {
                            isTransferred = true;
                        }

                        return ValueTask.CompletedTask;
                    }

                    // Submission can publish the transaction before throwing; ownership has escaped.
                    PrepareAndSubmitTransaction(transactionsSpan[currentIdx++], isTrace);
                }
            }
            finally
            {
                if (!isTransferred)
                {
                    ReturnUnsubmittedTransactions(transactionsSpan[currentIdx..]);
                    transactions.Dispose();
                }
            }

            return ValueTask.CompletedTask;
        }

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
        {
            tx.Timestamp = _timestamper.UnixTime.Seconds;
            if (tx.Hash is not null)
            {
                NotifiedTransactions.Set(tx.Hash.ValueHash256);
            }

            // A blob tx hash does not cover the sidecar: if a copy with a bad sidecar was rejected first, judge this
            // copy on its own, as the sparse path does. Done before the only submission, since a rejected owned tx
            // has its sidecar buffers returned to the pool.
            if (tx.CarriesBlobs && tx.Hash is { } hash)
            {
                _txPool.ForgetInvalidBlobProofs(hash);
            }

            bool canRecycle = false;
            // This handler is the peer the pool charges for frame validation that ends in a rejection.
            AcceptTxResult accepted = _txPool is IRecyclableTxPool recyclablePool
                ? recyclablePool.SubmitOwnedTx(tx, this, out canRecycle)
                : _txPool.SubmitTx(tx, TxHandlingOptions.None);
            _floodController.Report(accepted);
            if (isTrace) Log(tx.Transaction, accepted);
            if (!accepted && canRecycle) ReturnUnsubmittedTransactions(new ReadOnlySpan<MempoolTransaction>(in tx));

            void Log(Transaction tx, in AcceptTxResult accepted) => Logger.Trace($"{Node?.ToString("c"):hide} sent {tx.Hash} tx and it was {accepted} (chain ID = {tx.Signature?.ChainId})");
        }

        protected void ReportReceivedTransaction(in AcceptTxResult accepted) => _floodController.Report(accepted);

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
                msg.Block.Header.TotalDifficulty = msg.TotalDifficulty;
                SyncServer.AddNewBlock(msg.Block, this);
            }
            catch (Exception e)
            {
                if (Logger.IsDebug) Logger.Debug($"Handling {msg} from {Node?.ToString("c"):hide} failed: {e.Message:hide}");
                throw;
            }

            return ValueTask.CompletedTask;
        }

        protected virtual void NotifyOfStatus(BlockHeader head)
        {
            StatusMessage statusMessage = new()
            {
                NetworkId = SyncServer.NetworkId,
                ProtocolVersion = ProtocolVersion,
                TotalDifficulty = head.TotalDifficulty ?? head.Difficulty,
                BestHash = head.Hash!,
                GenesisHash = SyncServer.Genesis.Hash!
            };

            EnrichStatusMessage(statusMessage);

            Send(statusMessage);
        }

        public override void NotifyOfNewBlock(Block block, SendBlockMode mode)
        {
            if (!CanGossip || !_gossipPolicy.ShouldGossipBlock(block.Header))
            {
                return;
            }

            if (block.Number < HeadNumber.SaturatingSub(Sync.MaxReorgLength))
            {
                return;
            }

            if (LastBlockNotificationCache.Set(block.Hash))
            {
                switch (mode)
                {
                    case SendBlockMode.FullBlock:
                        SendNewBlock(block);
                        break;
                    case SendBlockMode.HashOnly:
                        HintNewBlock(block.Hash, block.Number);
                        break;
                    default:
                        if (Logger.IsError) Logger.Error($"Unknown mode ({mode}) passed to {nameof(NotifyOfNewBlock)} - handling as {nameof(SendBlockMode.HashOnly)} mode");
                        HintNewBlock(block.Hash, block.Number);
                        break;
                }
            }
        }

        private void SendNewBlock(Block block)
        {
            if (!block.TotalDifficulty.HasValue)
            {
                throw new InvalidOperationException($"Trying to send a block {block.Hash} with null total difficulty");
            }

            if (Logger.IsTrace) Logger.Trace($"OUT {Counter:D5} NewBlock to {Node?.ToString("c"):hide}");

            NewBlockMessage msg = new() { Block = block, TotalDifficulty = block.TotalDifficulty.Value };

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
