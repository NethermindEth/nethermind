// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Evm.TransactionProcessing;
using SenderSnapshot = Nethermind.TxPool.Collections.SnapshotDictionary<Nethermind.Core.AddressAsKey, Nethermind.Core.MempoolTransaction[]>;

namespace Nethermind.TxPool;

public class TxPoolInfoProvider(IAccountStateProvider accountStateProvider, ITxPool txPool) : ITxPoolInfoProvider
{
    private readonly TxPool? _pool;
    private volatile CachedCounts? _cachedCounts;

    private sealed record CachedCounts(long StandardId, long BlobId, long AccountVersion, TxPoolCounts Counts);

    public TxPoolInfoProvider(IChainHeadInfoProvider chainHeadInfoProvider, ITxPool txPool)
        : this(chainHeadInfoProvider.ReadOnlyStateProvider, txPool)
    {
        if (txPool is TxPool pool && ReferenceEquals(chainHeadInfoProvider, pool.ChainHeadInfo)) _pool = pool;
    }

    // Blob txs are intentionally not exposed via txpool_content / txpool_contentFrom; matches
    // Geth's BlobPool.Content() returning empty stubs (see core/txpool/blobpool/blobpool.go).
    // GetCounts() still includes blobs for txpool_status parity.
    public TxPoolInfo GetInfo()
    {
        IDictionary<AddressAsKey, MempoolTransaction[]> standard = _pool?.GetStandardSnapshot() ?? txPool.GetPendingTransactionsBySender();
        Dictionary<AddressAsKey, IDictionary<TxPoolTxKey, Transaction>> pending = [];
        Dictionary<AddressAsKey, IDictionary<TxPoolTxKey, Transaction>> queued = [];

        if (standard is SenderSnapshot snapshot)
        {
            foreach (KeyValuePair<AddressAsKey, MempoolTransaction[]> group in snapshot.Entries) AddSender(group);
        }
        else
        {
            foreach (KeyValuePair<AddressAsKey, MempoolTransaction[]> group in standard) AddSender(group);
        }

        return new TxPoolInfo(pending, queued);

        void AddSender(KeyValuePair<AddressAsKey, MempoolTransaction[]> group)
        {
            (Dictionary<TxPoolTxKey, Transaction>? senderPending, Dictionary<TxPoolTxKey, Transaction>? senderQueued) = SplitByNonce(group.Key, group.Value);
            if (senderPending is not null)
            {
                if (pending.Count == 0) pending.EnsureCapacity(standard.Count);
                pending[group.Key] = senderPending;
            }
            if (senderQueued is not null) queued[group.Key] = senderQueued;
        }
    }

    public TxPoolSenderInfo GetSenderInfo(Address address)
    {
        MempoolTransaction[] standard = _pool?.GetSenderSnapshot(address) ?? txPool.GetPendingTransactionsBySender(address);
        if (standard.Length == 0) return TxPoolSenderInfo.Empty;

        (Dictionary<TxPoolTxKey, Transaction>? pending, Dictionary<TxPoolTxKey, Transaction>? queued) = SplitByNonce(address, standard);
        return new TxPoolSenderInfo(pending ?? [], queued ?? []);
    }

    public TxPoolCounts GetCounts()
    {
        if (_pool is not { } pool)
            return CountTransactions(txPool.GetPendingTransactionsBySender(), txPool.GetPendingLightBlobTransactionsBySender());

        long version = pool.AccountCacheVersion;
        SenderSnapshot standard = pool.GetStandardSnapshot();
        SenderSnapshot blobs = pool.GetBlobSnapshot();
        if (_cachedCounts is { } cached && cached.AccountVersion == version && cached.StandardId == standard.Id && cached.BlobId == blobs.Id)
            return cached.Counts;

        TxPoolCounts counts = CountTransactions(standard, blobs);
        if (pool.AccountCacheVersion == version)
            _cachedCounts = new(standard.Id, blobs.Id, version, counts);
        return counts;
    }

    private TxPoolCounts CountTransactions(IDictionary<AddressAsKey, MempoolTransaction[]> standard, IDictionary<AddressAsKey, MempoolTransaction[]> blobs)
    {
        int pending = 0;
        int total = 0;
        if (standard is SenderSnapshot standardSnapshot)
        {
            foreach (KeyValuePair<AddressAsKey, MempoolTransaction[]> group in standardSnapshot.Entries) CountStandard(group);
        }
        else
        {
            foreach (KeyValuePair<AddressAsKey, MempoolTransaction[]> group in standard) CountStandard(group);
        }

        if (blobs is SenderSnapshot blobSnapshot)
        {
            foreach (KeyValuePair<AddressAsKey, MempoolTransaction[]> group in blobSnapshot.Entries) CountBlobs(group);
        }
        else
        {
            foreach (KeyValuePair<AddressAsKey, MempoolTransaction[]> group in blobs) CountBlobs(group);
        }

        return new TxPoolCounts(pending, total - pending);

        void CountStandard(KeyValuePair<AddressAsKey, MempoolTransaction[]> group)
        {
            MempoolTransaction[]? senderBlobs = null;
            if (blobs.Count != 0) blobs.TryGetValue(group.Key, out senderBlobs);
            pending += CountPending(group.Key, group.Value, senderBlobs);
            total += group.Value.Length + (senderBlobs?.Length ?? 0);
        }

        void CountBlobs(KeyValuePair<AddressAsKey, MempoolTransaction[]> group)
        {
            if (standard.Count != 0 && standard.ContainsKey(group.Key)) return;
            pending += CountPending(group.Key, null, group.Value);
            total += group.Value.Length;
        }
    }

    private ulong GetNonce(Address sender) => _pool?.GetCachedNonce(sender) ?? accountStateProvider.GetNonce(sender);

    /// <summary>
    /// Classifies keyed-nonce transactions and transactions with consecutive nonces starting at the sender's account nonce
    /// as pending. The remaining transactions are queued.
    /// </summary>
    private (Dictionary<TxPoolTxKey, Transaction>? Pending, Dictionary<TxPoolTxKey, Transaction>? Queued)
        SplitByNonce(Address sender, MempoolTransaction[] transactions)
    {
        Dictionary<TxPoolTxKey, Transaction>? pending = null;
        Dictionary<TxPoolTxKey, Transaction>? queued = null;
        ulong? expectedNonce = null;
        foreach (MempoolTransaction entry in transactions)
        {
            Transaction tx = entry.Transaction;
            // EIP-8250 sequences belong to the nonce manager. Multiple keys can have the same sequence.
            if (KeyedNonceManager.UsesKeyedNonce(tx))
            {
                (pending ??= [])[new TxPoolTxKey(tx.Hash!)] = tx;
            }
            else if (tx.Nonce == (expectedNonce ??= GetNonce(sender)))
            {
                (pending ??= [])[new TxPoolTxKey(tx.Nonce)] = tx;
                expectedNonce = tx.Nonce + 1;
            }
            else
            {
                // Indexer (not Add) so a duplicate nonce should not crash the RPC handler.
                (queued ??= [])[new TxPoolTxKey(tx.Nonce)] = tx;
            }
        }

        return (pending, queued);
    }

    private int CountPending(Address sender, MempoolTransaction[]? standard, MempoolTransaction[]? blobs)
    {
        int pending = 0;
        ulong? expectedNonce = null;

        int i = 0;
        int j = 0;
        int n = standard?.Length ?? 0;
        int m = blobs?.Length ?? 0;
        while (i < n || j < m)
        {
            Transaction next = j == m || (i < n && standard![i].Nonce <= blobs![j].Nonce)
                ? standard![i++].Transaction
                : blobs![j++].Transaction;

            if (KeyedNonceManager.UsesKeyedNonce(next))
            {
                pending++;
            }
            else if (next.Nonce == (expectedNonce ??= GetNonce(sender)))
            {
                pending++;
                expectedNonce = next.Nonce + 1;
            }
        }

        return pending;
    }
}
