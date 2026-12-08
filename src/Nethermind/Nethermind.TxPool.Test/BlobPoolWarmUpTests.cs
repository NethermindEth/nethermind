// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Blockchain;
using Nethermind.Consensus.Comparers;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.TxPool.Collections;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

[TestFixture]
public class BlobPoolWarmUpTests
{
    private const int CacheSize = 2;

    [Test]
    public void Warm_up_loads_the_best_transactions_that_left_the_cache()
    {
        ServeReadCountingBlobTxStorage storage = new(new BlobTxStorage());
        using PersistentBlobTxDistinctSortedPool pool = NewPool(storage);
        // Best first, so the later and worse ones are what the cache keeps.
        MempoolTransaction[] txs = InsertWithDescendingTips(pool, count: 5);
        MempoolTransaction[] best = txs[..CacheSize];

        storage.ResetCounts();
        int loaded = pool.WarmBestBlobs(maxBlobs: CacheSize);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded, Is.EqualTo(CacheSize));
            Assert.That(storage.FullRowReads, Is.EqualTo(CacheSize));
        }

        storage.ResetCounts();
        byte[][] hashes = [.. best.SelectMany(static tx => tx.Transaction.BlobVersionedHashes!).Select(static hash => hash!)];
        byte[]?[] blobs = new byte[hashes.Length][];
        ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[hashes.Length];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.TryGetBlobsAndProofsV1(hashes, blobs, proofs), Is.EqualTo(hashes.Length));
            Assert.That(storage.FullRowReads, Is.Zero, "the warmed blobs must be answered from memory");
        }
    }

    [Test]
    public void Warm_up_reads_nothing_when_the_best_transactions_are_cached()
    {
        ServeReadCountingBlobTxStorage storage = new(new BlobTxStorage());
        using PersistentBlobTxDistinctSortedPool pool = NewPool(storage);
        InsertWithDescendingTips(pool, count: 5);
        pool.WarmBestBlobs(maxBlobs: CacheSize);

        storage.ResetCounts();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.WarmBestBlobs(maxBlobs: CacheSize), Is.Zero);
            Assert.That(storage.FullRowReads, Is.Zero);
        }
    }

    [Test]
    public void Warm_up_promotes_an_older_selected_hit_before_loading_a_miss()
    {
        ServeReadCountingBlobTxStorage storage = new(new BlobTxStorage());
        using PersistentBlobTxDistinctSortedPool pool = NewPool(storage);
        MempoolTransaction[] txs = InsertWithDescendingTips(pool, count: 4);

        // Load the best transaction, then touch the worst cached transaction so the selected hit becomes LRU.
        int initiallyLoaded = pool.WarmBestBlobs(maxBlobs: 1);
        bool touchedRecentCachedTransaction = pool.TryGetMempoolTransaction(txs[^1].Hash!.ValueHash256, out _);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(initiallyLoaded, Is.EqualTo(1));
            Assert.That(touchedRecentCachedTransaction, Is.True);
        }

        storage.ResetCounts();
        int loadedMisses = pool.WarmBestBlobs(maxBlobs: CacheSize);
        int fullRowReads = storage.FullRowReads;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loadedMisses, Is.EqualTo(1));
            Assert.That(fullRowReads, Is.EqualTo(1));
        }

        storage.ResetCounts();
        byte[][] hashes = [txs[0].Transaction.BlobVersionedHashes![0]!];
        byte[]?[] blobs = new byte[hashes.Length][];
        ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[hashes.Length];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.TryGetBlobsAndProofsV1(hashes, blobs, proofs), Is.EqualTo(1));
            Assert.That(storage.FullRowReads, Is.Zero, "the selected LRU hit must remain cached after the miss is loaded");
        }
    }

    [Test]
    public void Warm_up_loads_no_more_than_the_cache_holds()
    {
        ServeReadCountingBlobTxStorage storage = new(new BlobTxStorage());
        using PersistentBlobTxDistinctSortedPool pool = NewPool(storage);
        InsertWithDescendingTips(pool, count: 5);

        storage.ResetCounts();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.WarmBestBlobs(maxBlobs: 100), Is.EqualTo(CacheSize));
            Assert.That(storage.FullRowReads, Is.EqualTo(CacheSize));
        }
    }

    private static PersistentBlobTxDistinctSortedPool NewPool(ServeReadCountingBlobTxStorage storage)
    {
        TxPoolConfig config = new() { BlobCacheSize = CacheSize };
        IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(MainnetSpecProvider.Instance, Substitute.For<IBlockTree>()).GetDefaultComparer();
        return new PersistentBlobTxDistinctSortedPool(storage, config, comparer, LimboLogs.Instance);
    }

    private static MempoolTransaction[] InsertWithDescendingTips(PersistentBlobTxDistinctSortedPool pool, int count)
    {
        MempoolTransaction[] txs = new MempoolTransaction[count];
        for (int i = 0; i < count; i++)
        {
            ulong tip = (ulong)(count - i) * 1_000_000_000;
            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(1, spec: Osaka.Instance)
                .WithMaxPriorityFeePerGas(tip)
                .WithMaxFeePerGas(100_000_000_000)
                .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Mainnet), TestItem.PrivateKeys[i])
                .MempoolTestObject;
            Assert.That(pool.TryInsert(tx.Hash!.ValueHash256, new LightTransaction(tx) { PendingInsert = tx }), Is.True);
            txs[i] = tx;
        }

        return txs;
    }
}
