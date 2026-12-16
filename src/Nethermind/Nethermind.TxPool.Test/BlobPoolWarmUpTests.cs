// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System.Collections.Generic;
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
    public void Warm_up_loads_the_best_transactions_that_left_the_cache([Values(2, 4)] int cacheSize)
    {
        const int TransactionCount = 8;
        ServeReadCountingBlobTxStorage storage = new(new BlobTxStorage());
        using PersistentBlobTxDistinctSortedPool pool = NewPool(storage, cacheSize);
        // Reverse insertion makes the bounded selection replace its initial worst heads.
        MempoolTransaction[] txs = InsertWithDescendingTips(pool, count: TransactionCount, reverseInsertion: true);
        foreach (MempoolTransaction tx in txs[cacheSize..])
        {
            Assert.That(pool.TryGetMempoolTransaction(tx.Hash!.ValueHash256, out _), Is.True);
        }
        MempoolTransaction[] best = txs[..cacheSize];

        storage.ResetCounts();
        int loaded = pool.WarmBestBlobs(maxBlobs: cacheSize);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded, Is.EqualTo(cacheSize));
            Assert.That(storage.FullRowReads, Is.EqualTo(cacheSize));
        }

        storage.ResetCounts();
        using (Assert.EnterMultipleScope())
        {
            foreach (MempoolTransaction tx in best)
            {
                Assert.That(
                    pool.TryGetMempoolTransaction(tx.Hash!.ValueHash256, out _),
                    Is.True,
                    $"warmed transaction {tx.Hash!.ValueHash256} should be cached");
            }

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
        int loadedMisses = pool.WarmBestBlobs(maxBlobs: CacheSize + 1);
        int fullRowReads = storage.FullRowReads;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loadedMisses, Is.EqualTo(1));
            Assert.That(fullRowReads, Is.EqualTo(1));
        }

        storage.ResetCounts();
        bool selectedLruHit = pool.TryGetMempoolTransaction(txs[0].Hash!.ValueHash256, out _);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(selectedLruHit, Is.True);
            Assert.That(storage.FullRowReads, Is.Zero, "the selected LRU hit must remain cached after the miss is loaded");
        }
    }

    [Test]
    public void Warm_up_skips_partial_heads_and_suffixes()
    {
        ServeReadCountingBlobTxStorage storage = new(new BlobTxStorage());
        using PersistentBlobTxDistinctSortedPool pool = NewPool(storage);

        MempoolTransaction fullHead = BuildBlobTransaction(keyIndex: 0, nonce: 0, tip: 4_000_000_000, hashMarker: 1);
        MempoolTransaction partialSuffix = MakePartial(BuildBlobTransaction(keyIndex: 0, nonce: 1, tip: 1_000_000_000, hashMarker: 2));
        MempoolTransaction fullSuffix = BuildBlobTransaction(keyIndex: 0, nonce: 2, tip: 1_000_000_000, hashMarker: 3);
        MempoolTransaction partialHead = MakePartial(BuildBlobTransaction(keyIndex: 1, nonce: 0, tip: 5_000_000_000, hashMarker: 4));
        MempoolTransaction fullOtherSender = BuildBlobTransaction(keyIndex: 2, nonce: 0, tip: 3_000_000_000, hashMarker: 5);

        foreach (MempoolTransaction tx in new[] { fullHead, fullOtherSender, partialSuffix, fullSuffix, partialHead })
        {
            Assert.That(pool.TryInsert(tx.Hash!.ValueHash256, new LightTransaction(tx) { PendingInsert = tx }), Is.True);
        }

        storage.ResetCounts();
        int loaded = pool.WarmBestBlobs(maxBlobs: CacheSize);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded, Is.EqualTo(CacheSize));
            Assert.That(storage.FullRowReads, Is.EqualTo(CacheSize));
        }

        storage.ResetCounts();
        bool fullHeadCached = pool.TryGetMempoolTransaction(fullHead.Hash!.ValueHash256, out _);
        bool fullOtherSenderCached = pool.TryGetMempoolTransaction(fullOtherSender.Hash!.ValueHash256, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fullHeadCached, Is.True);
            Assert.That(fullOtherSenderCached, Is.True);
            Assert.That(storage.FullRowReads, Is.Zero);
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
            Assert.That(pool.WarmBestBlobs(maxBlobs: int.MaxValue), Is.EqualTo(CacheSize));
            Assert.That(storage.FullRowReads, Is.EqualTo(CacheSize));
        }
    }

    private static PersistentBlobTxDistinctSortedPool NewPool(ServeReadCountingBlobTxStorage storage, int cacheSize = CacheSize)
    {
        TxPoolConfig config = new() { BlobCacheSize = cacheSize };
        IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(MainnetSpecProvider.Instance, Substitute.For<IBlockTree>()).GetDefaultComparer();
        return new PersistentBlobTxDistinctSortedPool(storage, config, comparer, LimboLogs.Instance);
    }

    private static MempoolTransaction[] InsertWithDescendingTips(
        PersistentBlobTxDistinctSortedPool pool,
        int count,
        bool reverseInsertion = false)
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
            txs[i] = tx;
        }

        for (int i = 0; i < count; i++)
        {
            int txIndex = reverseInsertion ? count - i - 1 : i;
            MempoolTransaction tx = txs[txIndex];
            Assert.That(pool.TryInsert(tx.Hash!.ValueHash256, new LightTransaction(tx) { PendingInsert = tx }), Is.True);
        }

        return txs;
    }

    private static MempoolTransaction BuildBlobTransaction(int keyIndex, ulong nonce, ulong tip, byte hashMarker) =>
        Build.A.Transaction
            .WithNonce(nonce)
            .WithShardBlobTxTypeAndFields(1, spec: Osaka.Instance)
            .WithBlobVersionedHashes([VersionedHash(hashMarker)])
            .WithMaxPriorityFeePerGas(tip)
            .WithMaxFeePerGas(100_000_000_000)
            .SignedAndResolved(new EthereumEcdsa(BlockchainIds.Mainnet), TestItem.PrivateKeys[keyIndex])
            .MempoolTestObject;

    private static MempoolTransaction MakePartial(MempoolTransaction transaction)
    {
        ShardBlobNetworkWrapper wrapper = transaction.NetworkWrapper!;
        BlobCellMask cellMask = BlobCellMask.FromIndices([0]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, cellMask, out byte[][] cells), Is.True);

        byte[][] emptyBlobs = new byte[wrapper.Blobs.Length][];
        for (int i = 0; i < emptyBlobs.Length; i++)
        {
            emptyBlobs[i] = [];
        }

        return transaction with
        {
            NetworkWrapper = wrapper with
            {
                Blobs = emptyBlobs,
                CellMask = cellMask,
                Cells = cells,
            },
        };
    }

    private static byte[] VersionedHash(byte marker)
    {
        byte[] hash = new byte[32];
        hash[0] = 1;
        hash[^1] = marker;
        return hash;
    }
}
