// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Consensus;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Network.Contract.Messages;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V64;
using Nethermind.Network.P2P.Subprotocols.Eth.V65.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Stats;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using System;
using Microsoft.Extensions.ObjectPool;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V65
{
    /// <summary>
    /// https://github.com/ethereum/EIPs/blob/master/EIPS/eip-2464.md
    /// </summary>
    public class Eth65ProtocolHandler(
        ISession session,
        IMessageSerializationService serializer,
        INodeStatsManager nodeStatsManager,
        ISyncServer syncServer,
        IBackgroundTaskScheduler backgroundTaskScheduler,
        ITxPool txPool,
        IGossipPolicy gossipPolicy,
        IForkInfo forkInfo,
        ILogManager logManager,
        ITxGossipPolicy? transactionsGossipPolicy = null)
        : Eth64ProtocolHandler(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool, gossipPolicy, forkInfo, logManager, transactionsGossipPolicy),
          IGenerationAwareBatchMessageHandler<PooledTransactionRequestMessage, ValueHash256>
    {
        public override string Name => "eth65";

        public override byte ProtocolVersion => EthVersions.Eth65;

        private const int MaxNumberOfTxsInOneMsg = 256;
        private static readonly ObjectPool<HashSet<ValueHash256>> ResponseHashesPool =
            new DefaultObjectPool<HashSet<ValueHash256>>(new ResponseHashesPolicy(), maximumRetained: 16);

        private sealed class ResponseHashesPolicy : PooledObjectPolicy<HashSet<ValueHash256>>
        {
            public override HashSet<ValueHash256> Create() => [with(MaxNumberOfTxsInOneMsg)];

            public override bool Return(HashSet<ValueHash256> hashes)
            {
                hashes.Clear();
                return true;
            }
        }
        private static readonly int PooledTransactionsResponseSoftLimit = (int)2.MiB;

        protected override bool HandleMessageCore(ZeroPacket message)
        {
            int size = message.Content.Length;
            switch (message.PacketType)
            {
                case Eth65MessageCode.NewPooledTransactionHashes:
                    if (CanReceiveTransactions)
                    {
                        if (IsTransactionGossipAllowed())
                        {
                            using NewPooledTransactionHashesMessage newPooledTxMsg = Deserialize<NewPooledTransactionHashesMessage>(message);
                            ReportIn(newPooledTxMsg, size);
                            Handle(newPooledTxMsg);
                        }
                        else
                        {
                            const string txFlooding = $"Ignoring {nameof(NewPooledTransactionHashesMessage)} because of transaction flooding.";
                            ReportIn(txFlooding, size);
                        }
                    }
                    else
                    {
                        const string ignored = $"{nameof(NewPooledTransactionHashesMessage)} ignored, syncing";
                        ReportIn(ignored, size);
                    }

                    return true;
                case Eth65MessageCode.GetPooledTransactions:
                    HandleInBackground<GetPooledTransactionsMessage>(message, Handle);
                    return true;
                case Eth65MessageCode.PooledTransactions:
                    if (CanReceiveTransactions)
                    {
                        if (!TryDeserializeTransactions(message, out PooledTransactionsMessage pooledTxMsg, static txMessage => txMessage, pooledResponse: true))
                            return true;
                        ReportIn(pooledTxMsg, size);
                        HandlePooledTransactions(pooledTxMsg);
                    }
                    else
                    {
                        IgnorePooledTransactionResponse();
                        const string ignored = $"{nameof(PooledTransactionsMessage)} ignored, syncing";
                        ReportIn(ignored, size);
                    }

                    return true;
                default:
                    return base.HandleMessageCore(message);
            }
        }

        protected virtual void Handle(NewPooledTransactionHashesMessage msg) => RequestPooledTransactions<GetPooledTransactionsMessage>(msg.Hashes);

        protected void AddNotifiedTransactions(ReadOnlySpan<ValueHash256> hashes)
        {
            for (int i = 0; i < hashes.Length; i++)
            {
                NotifiedTransactions.Set(hashes[i]);
            }
        }

        private async ValueTask Handle(GetPooledTransactionsMessage msg, CancellationToken cancellationToken)
        {
            using GetPooledTransactionsMessage message = msg;
            long startTime = Stopwatch.GetTimestamp();
            Send(await FulfillPooledTransactionsRequest(message, cancellationToken));
            if (Logger.IsTrace)
                Logger.Trace($"OUT {Counter:D5} {nameof(GetPooledTransactionsMessage)} to {Node?.ToString("c"):hide} " +
                             $"in {Stopwatch.GetElapsedTime(startTime).TotalMilliseconds:N0}ms");
        }

        internal ValueTask<PooledTransactionsMessage> FulfillPooledTransactionsRequest(GetPooledTransactionsMessage msg, CancellationToken cancellationToken)
        {
            int maxResponseCount = Math.Min(msg.Hashes.Count, MaxNumberOfTxsInOneMsg);
            ArrayPoolList<MempoolTransaction> txsToSend = [with(maxResponseCount)];
            ArrayPoolList<PooledTransactionsMessage.EncodedTransaction>? encodedTxsToSend = null;

            // Once a response is non-empty, enforce the eth spec's 256-hash soft limit. If the
            // first 256 hashes miss, keep scanning without growing the deduplication set.
            HashSet<ValueHash256> seenHashes = ResponseHashesPool.Get();
            try
            {
                // Eth/68 and later use the 2 MiB pooled-transactions soft response limit from the devp2p eth capability.
                int packetSizeLeft = ProtocolVersion >= EthVersions.Eth68
                    ? PooledTransactionsResponseSoftLimit
                    : TransactionsMessage.MaxPacketSize;
                int responseCount = 0;
                foreach (ref readonly ValueHash256 hash in msg.Hashes.AsSpan())
                {
                    if (cancellationToken.IsCancellationRequested) break;

                    if (seenHashes.Count >= MaxNumberOfTxsInOneMsg && responseCount > 0)
                    {
                        break;
                    }

                    if (seenHashes.Count < MaxNumberOfTxsInOneMsg && !seenHashes.Add(hash))
                    {
                        continue;
                    }

                    int txSize;
                    MempoolTransaction? responseTx = null;
                    if (TryGetEncodedPooledTransactionToServe(hash, out IOwnedReadOnlyList<byte>? encodedTx, out bool unservable))
                    {
                        txSize = encodedTx.Count;
                    }
                    else if (!unservable && TryGetPooledTransactionToServe(hash, out MempoolTransaction tx) && CanServePooledTransaction(tx))
                    {
                        responseTx = PreparePooledTransactionForResponse(tx);
                        txSize = responseTx.GetLength();
                    }
                    else
                    {
                        continue;
                    }

                    if (txSize > packetSizeLeft && responseCount > 0)
                    {
                        encodedTx?.Dispose();
                        break;
                    }

                    if (encodedTx is null)
                    {
                        txsToSend.Add(responseTx!);
                    }
                    else
                    {
                        (encodedTxsToSend ??= [with(maxResponseCount)]).Add(new(txsToSend.Count, encodedTx));
                    }

                    responseCount++;
                    packetSizeLeft -= txSize;
                    TxPool.Metrics.PendingTransactionsSent++;
                }

                PooledTransactionsMessage response = CreatePooledTransactionsMessage(txsToSend);
                response.EncodedTransactions = encodedTxsToSend;
                return new ValueTask<PooledTransactionsMessage>(response);
            }
            catch
            {
                txsToSend.Dispose();
                PooledTransactionsMessage.DisposeEncodedTransactions(encodedTxsToSend);
                throw;
            }
            finally
            {
                ResponseHashesPool.Return(seenHashes);
            }
        }

        /// <summary>Whether a pooled transaction that <see cref="TryGetPooledTransactionToServe"/> gives is served.</summary>
        /// <remarks>
        /// Not called for a transaction that <see cref="TryGetEncodedPooledTransactionToServe"/> serves. An override that
        /// rejects such a transaction must also override that method.
        /// </remarks>
        protected virtual bool CanServePooledTransaction(MempoolTransaction tx) => true;

        /// <summary>
        /// Gets the representation of a pooled transaction that this protocol version can serve.
        /// </summary>
        protected virtual bool TryGetPooledTransactionToServe(in ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? tx)
            => _txPool.TryGetPendingTransaction(hash, out tx);

        /// <summary>Gets the network encoding of a pooled transaction that is served without decoding it.</summary>
        /// <remarks>
        /// Tried before <see cref="TryGetPooledTransactionToServe"/>, which serves the transaction when this misses and
        /// <paramref name="unservable"/> is <see langword="false"/>. The encoding is served as it is:
        /// <see cref="CanServePooledTransaction"/> and <see cref="PreparePooledTransactionForResponse"/> do not see it, so
        /// a version that overrides either of them must also override this method. This version serves no encodings.
        /// </remarks>
        /// <param name="encodedTx">The encoding without the typed envelope. The caller disposes it.</param>
        /// <param name="unservable">Whether the transaction is not served at all, so it is not looked up again.</param>
        private protected virtual bool TryGetEncodedPooledTransactionToServe(in ValueHash256 hash, [NotNullWhen(true)] out IOwnedReadOnlyList<byte>? encodedTx, out bool unservable)
        {
            encodedTx = null;
            unservable = false;
            return false;
        }

        /// <summary>Gets the transaction that the response carries for a pooled transaction.</summary>
        /// <remarks>
        /// Not called for a transaction that <see cref="TryGetEncodedPooledTransactionToServe"/> serves. An override that
        /// changes such a transaction must also override that method.
        /// </remarks>
        protected virtual MempoolTransaction PreparePooledTransactionForResponse(MempoolTransaction tx) => tx;

        /// <summary>Builds the response to a <see cref="GetPooledTransactionsMessage"/>.</summary>
        /// <remarks>Overridden by protocol versions that carry the response on a different message code.</remarks>
        protected virtual PooledTransactionsMessage CreatePooledTransactionsMessage(IOwnedReadOnlyList<MempoolTransaction> transactions) => new(transactions);

        /// <summary>Builds a transaction hash announcement.</summary>
        /// <inheritdoc cref="CreatePooledTransactionsMessage" path="/remarks"/>
        protected virtual NewPooledTransactionHashesMessage CreateAnnouncementMessage(IOwnedReadOnlyList<Hash256> hashes) => new(hashes);

        protected override void SendNewTransactionsCore(ReadOnlySpan<Transaction> txs, bool sendFullTx)
        {
            void SendNewPooledTransactionMessage(IOwnedReadOnlyList<Hash256> hashes) => Send(CreateAnnouncementMessage(hashes));

            if (sendFullTx)
            {
                base.SendNewTransactionsCore(txs, true);
                return;
            }

            ArrayPoolList<Hash256> hashes = [with(NewPooledTransactionHashesMessage.MaxCount)];

            foreach (Transaction tx in txs)
            {
                if (hashes.Count == NewPooledTransactionHashesMessage.MaxCount)
                {
                    SendNewPooledTransactionMessage(hashes);
                    hashes = [with(NewPooledTransactionHashesMessage.MaxCount)];
                }

                if (tx.Hash is not null)
                {
                    hashes.Add(tx.Hash);
                    TxPool.Metrics.PendingTransactionsHashesSent++;
                }
            }

            if (hashes.Count > 0)
            {
                SendNewPooledTransactionMessage(hashes);
            }
            else
            {
                hashes.Dispose();
            }
        }

        private protected void SendPooledTransactionRequest<TMessage>(
            IOwnedReadOnlyList<ValueHash256> hashes,
            bool reportUndelivered = true,
            ReadOnlySpan<long> requestGenerations = default)
            where TMessage : P2PMessage, INew<IOwnedReadOnlyList<ValueHash256>, TMessage>
        {
            ReportPooledTransactionRequest(hashes.AsSpan());
            TMessage message = TMessage.New(hashes);
            TrackPooledTransactionRequest(message, reportUndelivered, requestGenerations);
            Send(message);
        }

        private protected virtual void TrackPooledTransactionRequest(P2PMessage message, bool _, ReadOnlySpan<long> __) { }

        protected void RequestPooledTransactions<TMessage>(IOwnedReadOnlyList<Hash256> hashes, bool registerForRetry = true)
            where TMessage : P2PMessage, INew<IOwnedReadOnlyList<ValueHash256>, TMessage>
        {
            using ArrayPoolListRef<ValueHash256> values = new(hashes.Count);
            foreach (Hash256 hash in hashes.AsSpan()) values.Add(hash.ValueHash256);
            RequestPooledTransactions<TMessage>(values.AsSpan(), registerForRetry);
        }

        private void RequestPooledTransactions<TMessage>(ReadOnlySpan<ValueHash256> hashesSpan, bool registerForRetry)
            where TMessage : P2PMessage, INew<IOwnedReadOnlyList<ValueHash256>, TMessage>
        {
            foreach (ref readonly ValueHash256 hash in hashesSpan) NotifiedTransactions.Set(in hash);

            long startTime = Stopwatch.GetTimestamp();
            TxPool.Metrics.PendingTransactionsHashesReceived += hashesSpan.Length;

            ArrayPoolListRef<long> requestGenerations = new(0);
            try
            {
                for (int start = 0; start < hashesSpan.Length; start += MaxNumberOfTxsInOneMsg)
                {
                    int count = Math.Min(MaxNumberOfTxsInOneMsg, hashesSpan.Length - start);
                    requestGenerations.Clear();
                    ArrayPoolList<ValueHash256> newTxHashes = AddMarkUnknownHashes(hashesSpan.Slice(start, count), registerForRetry, ref requestGenerations);
                    if (newTxHashes.Count is 0)
                    {
                        newTxHashes.Dispose();
                    }
                    else
                    {
                        SendPooledTransactionRequest<TMessage>(newTxHashes, requestGenerations: requestGenerations.AsSpan());
                    }
                }
            }
            finally
            {
                requestGenerations.Dispose();
            }

            if (Logger.IsTrace) Logger.Trace($"OUT {Counter:D5} {nameof(NewPooledTransactionHashesMessage)} to {Node?.ToString("c"):hide} " +
                                             $"in {Stopwatch.GetElapsedTime(startTime).TotalMilliseconds:N0}ms");
        }

        private ArrayPoolList<ValueHash256> AddMarkUnknownHashes(
            ReadOnlySpan<ValueHash256> hashes,
            bool registerForRetry,
            ref ArrayPoolListRef<long> requestGenerations)
        {
            ArrayPoolList<ValueHash256> discoveredTxHashesAndSizes = [with(hashes.Length)];

            for (int i = 0; i < hashes.Length; i++)
            {
                ref readonly ValueHash256 hash = ref hashes[i];
                long requestGeneration = 0;
                if (!_txPool.IsKnown(in hash)
                    && (!registerForRetry || _txPool.NotifyAboutTx(in hash, this, out requestGeneration) is AnnounceResult.RequestRequired))
                {
                    discoveredTxHashesAndSizes.Add(hash);
                    if (registerForRetry)
                    {
                        // Rent on the first unknown hash, at full chunk size, so all-known chunks rent nothing and no chunk regrows.
                        if (requestGenerations.Capacity == 0) requestGenerations = new(hashes.Length);
                        requestGenerations.Add(requestGeneration);
                    }
                }
            }

            return discoveredTxHashesAndSizes;
        }

        public virtual void HandleMessage(PooledTransactionRequestMessage message) =>
            HandleMessages<GetPooledTransactionsMessage>([message.TxHash]);

        public virtual void HandleMessages(ReadOnlySpan<ValueHash256> txHashes) =>
            HandleMessages<GetPooledTransactionsMessage>(txHashes);

        public void HandleMessages(ReadOnlySpan<ValueHash256> txHashes, ReadOnlySpan<long> requestGenerations)
        {
            if (txHashes.Length != requestGenerations.Length)
            {
                throw new ArgumentException("Hash and request-generation counts must match.", nameof(requestGenerations));
            }

            HandleMessagesWithGenerations(txHashes, requestGenerations);
        }

        protected virtual void HandleMessagesWithGenerations(ReadOnlySpan<ValueHash256> txHashes, ReadOnlySpan<long> requestGenerations)
            => HandleMessagesWithGenerations<GetPooledTransactionsMessage>(txHashes, requestGenerations);

        protected void HandleMessagesWithGenerations<TMessage>(ReadOnlySpan<ValueHash256> txHashes, ReadOnlySpan<long> requestGenerations)
            where TMessage : P2PMessage, INew<IOwnedReadOnlyList<ValueHash256>, TMessage>
        {
            AddNotifiedTransactions(txHashes);
            TxPool.Metrics.PendingTransactionsHashesReceived += txHashes.Length;

            for (int start = 0; start < txHashes.Length; start += MaxNumberOfTxsInOneMsg)
            {
                int count = Math.Min(MaxNumberOfTxsInOneMsg, txHashes.Length - start);
                ArrayPoolList<ValueHash256> request = [with(count)];
                using ArrayPoolList<long> generations = [with(count)];
                for (int i = 0; i < count; i++)
                {
                    ref readonly ValueHash256 hash = ref txHashes[start + i];
                    if (!_txPool.IsKnown(in hash))
                    {
                        request.Add(hash);
                        generations.Add(requestGenerations[start + i]);
                    }
                }

                if (request.Count > 0)
                {
                    SendPooledTransactionRequest<TMessage>(request, requestGenerations: generations.AsSpan());
                }
                else
                {
                    request.Dispose();
                }
            }
        }

        protected void HandleMessages<TMessage>(ReadOnlySpan<ValueHash256> txHashes)
            where TMessage : P2PMessage, INew<IOwnedReadOnlyList<ValueHash256>, TMessage>
        {
            for (int start = 0; start < txHashes.Length; start += MaxNumberOfTxsInOneMsg)
            {
                int count = Math.Min(MaxNumberOfTxsInOneMsg, txHashes.Length - start);
                RequestPooledTransactions<TMessage>(txHashes.Slice(start, count), registerForRetry: false);
            }
        }
    }
}
