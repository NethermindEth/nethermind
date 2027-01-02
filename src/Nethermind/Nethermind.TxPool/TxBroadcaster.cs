// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using NonBlocking;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Resettables;
using Nethermind.Core.Specs;
using Nethermind.Core.Timers;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.TxPool.Collections;
using Nethermind.TxPool.Comparison;
using ITimer = Nethermind.Core.Timers.ITimer;

namespace Nethermind.TxPool
{
    /// <summary>
    /// This class responsibility is to notify other peers about interesting transactions.
    /// </summary>
    internal class TxBroadcaster : IDisposable
    {
        private readonly ITxPoolConfig _txPoolConfig;
        private readonly IChainHeadInfoProvider _headInfo;
        private readonly ITxGossipPolicy _txGossipPolicy;

        /// <summary>
        /// Timer for rebroadcasting pending own transactions.
        /// </summary>
        private readonly ITimer _timer;

        /// <summary>
        /// Connected peers that can be notified about transactions.
        /// </summary>
        private readonly ConcurrentDictionary<PublicKey, ITxPoolPeer> _peers = new();

        /// <summary>
        /// Transactions published locally (initiated by this node users).
        /// </summary>
        private readonly TxDistinctSortedPool _persistentTxs;

        /// <summary>
        /// Transactions added by external peers between timer elapses.
        /// </summary>
        private ResettableList<Transaction> _accumulatedTemporaryTxs;

        /// <summary>
        /// Bag for exchanging with _accumulatedTemporaryTxs and for preparing sending message.
        /// </summary>
        private ResettableList<Transaction> _txsToSend;

        private readonly Lock _accumulatedTxsLock = new();

        /// <summary>
        /// Minimal value of MaxFeePerGas of local tx to be broadcasted immediately after receiving it
        /// </summary>
        private UInt256 _baseFeeThreshold;

        /// <summary>
        /// Used to throttle tx broadcast. Particularly during forward sync where the head changes a lot which triggers
        /// a lot of broadcast. There are no transaction in pool but its quite spammy on the log.
        /// </summary>
        private DateTimeOffset _lastPersistedTxBroadcast = DateTimeOffset.UnixEpoch;

        private readonly TimeSpan _minTimeBetweenPersistedTxBroadcast = TimeSpan.FromSeconds(1);

        /// <summary>Persistent txs carrying an EIP-8141 expiry deadline; zero lets the per-head sweep skip the walk.</summary>
        /// <remarks>Maintained from the pool's own insert and removal events, so no mutation path can bypass it.</remarks>
        private int _expiringFrameTxCount;

        private readonly ILogger _logger;
        private readonly ITimestamper _timestamper;

        public TxBroadcaster(IComparer<MempoolTransaction> comparer,
            ITimerFactory timerFactory,
            ITxPoolConfig txPoolConfig,
            IChainHeadInfoProvider chainHeadInfoProvider,
            ILogManager? logManager,
            ITxGossipPolicy? transactionsGossipPolicy = null,
            ITimestamper? timestamper = null)
        {
            _txPoolConfig = txPoolConfig;
            _headInfo = chainHeadInfoProvider;
            _timestamper = timestamper ?? Timestamper.Default;
            _txGossipPolicy = transactionsGossipPolicy ?? ShouldGossip.Instance;
            _logger = logManager?.GetClassLogger<TxBroadcaster>() ?? throw new ArgumentNullException(nameof(logManager));
            _persistentTxs = new TxDistinctSortedPool(txPoolConfig.Size, comparer, logManager);
            _persistentTxs.Inserted += OnInsertedTx;
            _persistentTxs.Removed += OnRemovedTx;
            _accumulatedTemporaryTxs = new ResettableList<Transaction>(512, 4);
            _txsToSend = new ResettableList<Transaction>(512, 4);

            _timer = timerFactory.CreateTimer(TimeSpan.FromMilliseconds(1000));
            _timer.Elapsed += TimerOnElapsed;
            _timer.AutoReset = false;
            _timer.Start();

            _baseFeeThreshold = CalculateBaseFeeThreshold();
        }

        // only for testing reasons
        internal MempoolTransaction[] GetSnapshot() => _persistentTxs.GetSnapshot();

        public bool Broadcast(MempoolTransaction tx, bool isPersistent)
        {
            if (isPersistent)
            {
                return StartBroadcast(tx);
            }

            BroadcastOnce(tx);

            return true;
        }

        private bool StartBroadcast(MempoolTransaction tx)
        {
            // broadcast local tx only if MaxFeePerGas is not lower than configurable percent of current base fee
            // (70% by default). Otherwise only add to persistent txs and broadcast when tx will be ready for inclusion

            if (tx is not null
                && (tx.Transaction.MaxFeePerGas >= _baseFeeThreshold || tx.Transaction.IsFree()))
            {
                MempoolTransaction broadcastTx = PrecomputeBlobAnnouncement(tx);
                if (_persistentTxs.TryInsert(tx.Transaction.Hash, broadcastTx, out MempoolTransaction? removed)
                    && removed?.Hash != tx.Hash)
                {
                    NotifyPeersAboutLocalTx(broadcastTx.Transaction);
                    return true;
                }
            }

            return false;
        }

        private void BroadcastOnce(MempoolTransaction tx)
        {
            Transaction broadcastTx = PrecomputeBlobAnnouncement(tx).Transaction;
            lock (_accumulatedTxsLock)
            {
                _accumulatedTemporaryTxs.Add(broadcastTx);
            }
        }

        private static MempoolTransaction PrecomputeBlobAnnouncement(MempoolTransaction tx)
        {
            Transaction transaction = tx.Transaction;
            if (!transaction.CarriesBlobs || transaction is LightTransaction) return tx;

            // Keep the frame pricing inputs so rebroadcast can reprice under the current spec without retaining the blob sidecar.
            return tx with
            {
                Transaction = new LightTransaction(tx)
                {
                    Frames = transaction.Frames,
                    FrameCalldataStats = transaction.FrameCalldataStats,
                },
                NetworkWrapper = null
            };
        }

        public void AnnounceOnce(ITxPoolPeer peer, MempoolTransaction[] txs)
        {
            if (txs.Length > 0 && CanGossipTransactions)
            {
                using ArrayPoolListRef<Transaction> gossipable = GetGossipable(txs, static tx => tx.Transaction);
                Notify(peer, gossipable.AsSpan(), false);
            }
        }

        public void OnNewHead(object? sender, Block block)
        {
            _baseFeeThreshold = CalculateBaseFeeThreshold();
            StopBroadcastingExpiredFrameTxs(block.Timestamp);
            BroadcastPersistentTxs();
        }

        /// <summary>Stops broadcasting EIP-8141 frame transactions whose expiry deadline has passed as of the new head.</summary>
        /// <remarks>
        /// The pool's own expiry pass reaches only the pending pools, so a locally submitted frame tx that has since
        /// been evicted from them survives here alone and would be re-announced every head for the rest of the node's
        /// life. Such a transaction can never be included: the expiry-verifier predeploy reverts once
        /// <c>block.timestamp &gt; deadline</c>, and the comparison is strict here to match that condition exactly.
        /// No fork gate is needed — only a frame transaction ever carries a deadline.
        /// </remarks>
        private void StopBroadcastingExpiredFrameTxs(ulong timestamp)
        {
            if (Volatile.Read(ref _expiringFrameTxCount) == 0)
            {
                return;
            }

            foreach (MempoolTransaction tx in _persistentTxs.GetSnapshot())
            {
                if (tx.SupportsFrames
                    && FrameTxValidation.TryGetExpiryDeadline(tx.Transaction, out ulong deadline)
                    && timestamp > deadline)
                {
                    StopBroadcast(tx.Hash!);
                    // The only signal that the node stopped announcing a transaction its own user submitted.
                    if (_logger.IsDebug) _logger.Debug($"Stopped broadcasting expired frame transaction {tx.Hash} (deadline {deadline} < head timestamp {timestamp}).");
                }
            }
        }

        private void OnInsertedTx(object? sender, SortedPool<ValueHash256, MempoolTransaction, AddressAsKey>.SortedPoolEventArgs args)
        {
            Transaction insertedTx = args.Value.Transaction;
            if (HasExpiryDeadline(insertedTx)) Interlocked.Increment(ref _expiringFrameTxCount);
        }

        private void OnRemovedTx(object? sender, SortedPool<ValueHash256, MempoolTransaction, AddressAsKey>.SortedPoolRemovedEventArgs args)
        {
            if (HasExpiryDeadline(args.Value.Transaction))
            {
                int remaining = Interlocked.Decrement(ref _expiringFrameTxCount);
                AssertExpiringFrameTxCountNotNegative(remaining);
            }
        }

        // Drift that would defeat the fast path for good. Judged on the decrement's own result, because
        // re-reading the field lets a concurrent insert hide the excursion.
        [Conditional("DEBUG")]
        private static void AssertExpiringFrameTxCountNotNegative(int remaining) =>
            Debug.Assert(remaining >= 0, "Expiring frame transaction count went negative.");

        private static bool HasExpiryDeadline(Transaction tx) => tx.SupportsFrames && FrameTxValidation.TryGetExpiryDeadline(tx, out _);

        internal UInt256 CalculateBaseFeeThreshold()
        {
            bool overflow = UInt256.MultiplyOverflow(_headInfo.CurrentBaseFee, (UInt256)_txPoolConfig.MinBaseFeeThreshold, out UInt256 baseFeeThreshold);
            UInt256.Divide(baseFeeThreshold, 100, out baseFeeThreshold);

            if (overflow)
            {
                UInt256.Divide(_headInfo.CurrentBaseFee, 100, out baseFeeThreshold);
                overflow = UInt256.MultiplyOverflow(baseFeeThreshold, (UInt256)_txPoolConfig.MinBaseFeeThreshold, out baseFeeThreshold);
            }

            // if there is still an overflow, it means that MinBaseFeeThreshold > 100
            // we are returning max possible value of UInt256.MaxValue
            return overflow ? UInt256.MaxValue : baseFeeThreshold;
        }

        internal void BroadcastPersistentTxs()
        {
            if (_persistentTxs.Count == 0)
            {
                if (_logger.IsTrace) _logger.Trace($"There is nothing to broadcast - collection of persistent txs is empty");
                return;
            }

            DateTimeOffset now = _timestamper.UtcNowOffset;
            if (_lastPersistedTxBroadcast + _minTimeBetweenPersistedTxBroadcast > now)
            {
                if (_logger.IsTrace) _logger.Trace($"Minimum time between persistent tx broadcast not reached.");
                return;
            }
            _lastPersistedTxBroadcast = now;

            if (_txPoolConfig.PeerNotificationThreshold > 0)
            {
                (ArrayPoolList<Transaction>? transactionsToSend, ArrayPoolList<Transaction>? hashesToSend) = GetPersistentTxsToSend();
                using ArrayPoolList<Transaction>? ownedTransactions = transactionsToSend;
                using ArrayPoolList<Transaction>? ownedHashes = hashesToSend;

                if (transactionsToSend is not null)
                {
                    if (_logger.IsTrace) _logger.Trace($"Broadcasting {transactionsToSend.Count} persistent transactions to all peers.");

                    NotifyAllPeers(transactionsToSend, true);
                }
                else
                {
                    if (_logger.IsTrace) _logger.Trace($"There are currently no transactions able to broadcast.");
                }

                if (hashesToSend is not null)
                {
                    if (_logger.IsTrace) _logger.Trace($"Announcing {hashesToSend.Count} hashes of persistent transactions to all peers.");

                    NotifyAllPeers(hashesToSend, false);
                }
            }
            else
            {
                if (_logger.IsDebug) _logger.Debug($"PeerNotificationThreshold is not a positive value: {_txPoolConfig.PeerNotificationThreshold}. Skipping broadcasting persistent transactions.");
            }
        }

        internal (ArrayPoolList<Transaction>? TransactionsToSend, ArrayPoolList<Transaction>? HashesToSend) GetPersistentTxsToSend()
        {
            // PeerNotificationThreshold is a declared in config max percent of transactions in persistent broadcast,
            // which will be sent after processing of every block. numberOfPersistentTxsToBroadcast is equal to
            // PeerNotificationThreshold multiplication by number of transactions in persistent broadcast, rounded up.
            int numberOfPersistentTxsToBroadcast =
                Math.Min(_txPoolConfig.PeerNotificationThreshold * _persistentTxs.Count / 100 + 1, _persistentTxs.Count);

            ArrayPoolList<Transaction>? persistentTxsToSend = null;
            ArrayPoolList<Transaction>? persistentHashesToSend = null;

            bool broadcastAllTxs = _txPoolConfig.PeerNotificationThreshold == 100;
            IEnumerable<MempoolTransaction> txsToPickFrom = broadcastAllTxs
                ? _persistentTxs.GetSnapshot()
                : _persistentTxs.GetFirsts();

            IReleaseSpec spec = _headInfo.SpecProvider.GetCurrentHeadSpec();
            foreach (MempoolTransaction mempoolTx in txsToPickFrom)
            {
                Transaction tx = mempoolTx.Transaction;
                if (numberOfPersistentTxsToBroadcast > 0)
                {
                    if (!tx.CanPayBaseFee(_headInfo.CurrentBaseFee)
                        || !FrameTxValidation.CoversRequiredMaxFee(tx, spec, _headInfo.CurrentBaseFee, _headInfo.CurrentFeePerBlobGas))
                    {
                        continue;
                    }

                    if (tx.CanBeBroadcast())
                    {
                        persistentTxsToSend ??= [with(numberOfPersistentTxsToBroadcast)];
                        persistentTxsToSend.Add(tx);
                    }
                    else
                    {
                        if (!tx.CanPayForBlobGas(_headInfo.CurrentFeePerBlobGas))
                        {
                            continue;
                        }
                        persistentHashesToSend ??= [with(numberOfPersistentTxsToBroadcast)];
                        persistentHashesToSend.Add(tx);
                    }
                    numberOfPersistentTxsToBroadcast--;
                }
                else
                {
                    break;
                }
            }

            return (persistentTxsToSend, persistentHashesToSend);
        }

        public void StopBroadcast(Hash256 txHash)
        {
            if (_persistentTxs.Count != 0)
            {
                bool hasBeenRemoved = _persistentTxs.TryRemove(txHash, out MempoolTransaction? _);
                if (hasBeenRemoved)
                {
                    if (_logger.IsTrace) _logger.Trace(
                        $"Transaction {txHash} removed from broadcaster");
                }
            }
        }

        /// <summary>Stops announcing the sender's persistent transactions that <paramref name="includedTx"/>
        /// has made unmineable.</summary>
        /// <remarks>Inclusion consumes every EIP-8250 key the transaction names, so a persistent entry is
        /// superseded when it shares any of them: sequences in the sender's disjoint domains advance
        /// independently and stay announceable at the same numeric value.</remarks>
        public void EnsureStopBroadcastUpToNonce(Transaction includedTx)
        {
            if (_persistentTxs.Count != 0)
            {
                ulong nonce = includedTx.Nonce;
                // Ascending nonce order bounds the scan; the domain decides which of those entries is superseded.
                foreach (MempoolTransaction tx in _persistentTxs.TakeWhile(includedTx.SenderAddress!, t => t.Transaction.Nonce <= nonce))
                {
                    if (CompetingTransactionEqualityComparer.OverlapsNonceDomain(includedTx, tx.Transaction))
                    {
                        StopBroadcast(tx.Hash!);
                    }
                }
            }
        }

        private void TimerOnElapsed(object? sender, EventArgs args)
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void NotifyPeers()
            {
                lock (_accumulatedTxsLock)
                {
                    (_accumulatedTemporaryTxs, _txsToSend) = (_txsToSend, _accumulatedTemporaryTxs);
                }

                if (_logger.IsTrace) _logger.Trace($"Broadcasting transactions to all peers");

                try
                {
                    NotifyAllPeers(_txsToSend, false);
                }
                finally
                {
                    _txsToSend.Reset();
                }
            }

            try
            {
                // Don't broadcast txs while producing a block as it
                // allocates a lot and we want to minimize GCs at this time
                // also head about to change which could change the filter results
                if (!_headInfo.IsProcessingBlock)
                {
                    NotifyPeers();
                }
            }
            finally
            {
                _timer.Enabled = true;
            }
        }

        private bool CanGossipTransactions => _txGossipPolicy.CanGossipTransactions;

        private void NotifyAllPeers(IList<Transaction> txs, bool sendFullTx)
        {
            if (!CanGossipTransactions || _peers.IsEmpty) return;

            using ArrayPoolListRef<Transaction> gossipable = GetGossipable(txs, static tx => tx);
            foreach ((_, ITxPoolPeer peer) in _peers)
            {
                Notify(peer, gossipable.AsSpan(), sendFullTx);
            }
        }

        /// <summary>Filters with the gossip policy once, so every peer is handed the same span.</summary>
        /// <remarks>A throwing policy yields an empty batch, so it cannot stop the broadcast timer.</remarks>
        private ArrayPoolListRef<Transaction> GetGossipable<T>(IList<T> txs, Func<T, Transaction> getTransaction)
        {
            ArrayPoolListRef<Transaction> gossipable = new(txs.Count);
            try
            {
                for (int i = 0; i < txs.Count; i++)
                {
                    Transaction tx = getTransaction(txs[i]);
                    if (_txGossipPolicy.ShouldGossipTransaction(tx)) gossipable.Add(tx);
                }
            }
            catch (Exception e)
            {
                gossipable.Clear();
                if (_logger.IsError) _logger.Error("Failed to apply the transaction gossip policy.", e);
            }
            return gossipable;
        }

        private void Notify(ITxPoolPeer peer, ReadOnlySpan<Transaction> txs, bool sendFullTx)
        {
            if (CanGossipTransactions)
            {
                try
                {
                    peer.SendNewTransactions(txs, sendFullTx);
                    if (_logger.IsTrace) TracePeerSend(peer);
                }
                catch (Exception e)
                {
                    if (_logger.IsError) ErrorPeerSend(peer, e);
                }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            void TracePeerSend(ITxPoolPeer peer) => _logger.Trace($"Notified {peer} about transactions.");
            [MethodImpl(MethodImplOptions.NoInlining)]
            void ErrorPeerSend(ITxPoolPeer peer, Exception e) => _logger.Error($"Failed to notify {peer} about transactions.", e);
        }

        private void NotifyPeersAboutLocalTx(Transaction tx)
        {
            if (!CanGossipTransactions || !_txGossipPolicy.ShouldGossipTransaction(tx)) return;

            if (_logger.IsTrace) _logger.Trace($"Broadcasting new local transaction {tx.Hash} to all peers");

            foreach ((_, ITxPoolPeer peer) in _peers)
            {
                try
                {
                    peer.SendNewTransaction(tx);
                    if (_logger.IsTrace) _logger.Trace($"Notified {peer} about transaction {tx.Hash}.");
                }
                catch (Exception e)
                {
                    if (_logger.IsError) _logger.Error($"Failed to notify {peer} about transaction {tx.Hash}.", e);
                }
            }
        }

        public bool TryGetPersistentTx(in ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? transaction)
        {
            if (_persistentTxs.TryGetValue(hash, out transaction) && !transaction.CarriesBlobs)
            {
                return true;
            }

            transaction = null;
            return false;
        }

        public bool TryGetPersistentTx(Address sender, ulong nonce, [NotNullWhen(true)] out MempoolTransaction? transaction)
        {
            transaction = _persistentTxs.FindByAccountNonce(sender, nonce);
            if (transaction is not null && !transaction.CarriesBlobs)
            {
                return true;
            }

            transaction = null;
            return false;
        }

        public bool TryGetPersistentTxByFullHash(in ValueHash256 fullHash, [NotNullWhen(true)] out MempoolTransaction? transaction)
        {
            if (_persistentTxs.TryGetValueByFullHash(in fullHash, out transaction) && !transaction.CarriesBlobs)
            {
                return true;
            }

            transaction = null;
            return false;
        }

        public bool ContainsTx(Hash256 hash) => _persistentTxs.ContainsKey(hash);

        public long GetRemovalGeneration(Address sender) => _persistentTxs.GetRemovalGeneration(sender);

        public bool AddPeer(ITxPoolPeer peer) => _peers.TryAdd(peer.Id, peer);

        public bool RemovePeer(PublicKey nodeId) => _peers.TryRemove(nodeId, out _);

        public bool RemovePeer(ITxPoolPeer peer) => _peers.TryRemove(KeyValuePair.Create(peer.Id, peer));

        public void Dispose() => _timer.Dispose();
    }
}
