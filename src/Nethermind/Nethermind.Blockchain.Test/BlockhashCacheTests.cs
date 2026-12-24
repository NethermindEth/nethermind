// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Headers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class BlockhashCacheTests
{
    private const ulong FlatCacheItemLength = BlockhashCache.MaxDepth + 1ul;

    [Test]
    public void GetHash_with_depth_zero_returns_block_hash()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(1);
        Hash256? result = cache.GetHash(tree.Genesis!, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(tree.Genesis!.Hash!));
            Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(0, 0, 0)));
        }
    }

    [Test]
    public void GetHash_returns_correct_ancestor()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(10);
        BlockHeader? head = tree.FindHeader(9, BlockTreeLookupOptions.None);

        // depth=1 should return block 8
        Hash256? result1 = cache.GetHash(head!, 1);
        BlockHeader? block8 = tree.FindHeader(8, BlockTreeLookupOptions.None);
        Assert.That(result1, Is.EqualTo(block8!.Hash!));

        // depth=5 should return block 4
        Hash256? result5 = cache.GetHash(head!, 5);
        BlockHeader? block4 = tree.FindHeader(4, BlockTreeLookupOptions.None);
        Assert.That(result5, Is.EqualTo(block4!.Hash!));

        // depth=9 should return block 0 (genesis)
        Hash256? result9 = cache.GetHash(head!, 9);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result9, Is.EqualTo(tree.Genesis!.Hash!));

            Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(10, 1, 0)));
        }
    }

    [Test]
    public void GetHash_returns_null_for_missing_ancestor()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(5);
        BlockHeader? head = tree.FindHeader(4, BlockTreeLookupOptions.None);
        Hash256? result = cache.GetHash(head!, 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Null);
            Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(5, 1, 1)));
        }
    }

    [Test]
    public void GetHash_caches_loaded_blocks()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(10);
        BlockHeader? head = tree.FindHeader(9, BlockTreeLookupOptions.None);
        cache.GetHash(head!, 5);

        Assert.That(cache.Contains(head!.Hash!), Is.True);
        BlockHeader? ancestor = tree.FindHeader(4, BlockTreeLookupOptions.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Contains(ancestor!.Hash!), Is.True);
            Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(6, 1, 0)));
        }
    }

    [Test]
    public void GetHash_handles_max_depth_of_256()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(300);
        BlockHeader? head = tree.FindHeader(299, BlockTreeLookupOptions.None);
        Hash256? result = cache.GetHash(head!, 256);

        BlockHeader? expected = tree.FindHeader(43, BlockTreeLookupOptions.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(expected!.Hash!));
            Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(FlatCacheItemLength, 1, 1)));
        }
    }

    [Test]
    public async Task GetHash_reuses_the_heads_cached_ancestors_at_max_depth()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(300);
        BlockHeader head = tree.FindHeader(299, BlockTreeLookupOptions.None)!;
        Hash256[] cached = (await cache.Prefetch(head))!;

        Hash256? result = cache.GetHash(head, BlockhashCache.MaxDepth);
        Hash256[]? afterLookup = await cache.Prefetch(head);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(tree.FindHeader(43, BlockTreeLookupOptions.None)!.Hash));
            Assert.That(afterLookup, Is.SameAs(cached));
        }
    }

    [Test]
    public void GetHash_does_not_go_beyond_depth_256()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(300);

        BlockHeader? head = tree.FindHeader(299, BlockTreeLookupOptions.None);
        Hash256? result300 = cache.GetHash(head!, 300);
        Hash256? result256 = cache.GetHash(head!, 256);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result300, Is.Null);
            Assert.That(result256, Is.Not.Null);
            Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(FlatCacheItemLength, 1, 1)));
        }
    }

    [Test]
    public void Contains_returns_true_for_cached_blocks()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(10);

        BlockHeader? head = tree.FindHeader(9, BlockTreeLookupOptions.None);
        cache.GetHash(head!, 5);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Contains(head!.Hash!), Is.True);
            Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(6, 1, 0)));
        }
    }

    [Test]
    public void Contains_returns_false_for_uncached_blocks()
    {
        (BlockTree _, BlockhashCache cache) = BuildTest(1);
        BlockHeader header = Build.A.BlockHeader.WithNumber(100).TestObject;
        Assert.That(cache.Contains(header.Hash!), Is.False);
    }

    [Test]
    public void PruneBefore_removes_old_blocks()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(100);

        BlockHeader? head = tree.FindHeader(99, BlockTreeLookupOptions.None);
        cache.GetHash(head!, 50);
        Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(51, 1, 0)));
        int removed = cache.PruneBefore(60);

        Assert.That(removed, Is.GreaterThan(0));
        BlockHeader? old = tree.FindHeader(40, BlockTreeLookupOptions.None);
        BlockHeader? kept = tree.FindHeader(60, BlockTreeLookupOptions.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Contains(old!.Hash!), Is.False);
            Assert.That(cache.Contains(kept!.Hash!), Is.True);
            Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(40, 1, 0)));
        }
    }

    [Test]
    public void Clear_removes_all_cached_blocks()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(10);

        BlockHeader? head = tree.FindHeader(9, BlockTreeLookupOptions.None);
        cache.GetHash(head!, 5);
        cache.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Contains(head!.Hash!), Is.False);
            Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(0, 0, 0)));
        }
    }

    [Test]
    public async Task Prefetch_loads_ancestors_in_background()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(100);

        BlockHeader? head = tree.FindHeader(99, BlockTreeLookupOptions.None);
        BlockHeader? block1 = tree.FindHeader(1, BlockTreeLookupOptions.None);
        await cache.Prefetch(head!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Contains(head!.Hash!), Is.True);
            Assert.That(cache.Contains(block1!.Hash!), Is.True);
            Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(100, 1, 1)));
        }
    }

    [Test]
    public async Task Concurrent_Prefetch_loads_correctly()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(100);

        BlockHeader head = tree.FindHeader(99, BlockTreeLookupOptions.None)!;
        BlockHeader block90 = tree.FindHeader(90, BlockTreeLookupOptions.None)!;
        BlockHeader block1 = tree.FindHeader(1, BlockTreeLookupOptions.None)!;
        Task prefetch99 = cache.Prefetch(head);
        Task prefetch90 = cache.Prefetch(block90);
        await Task.WhenAll(prefetch99, prefetch90);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.GetHash(head, 98), Is.EqualTo(block1.Hash!));
            Assert.That(cache.GetHash(block90, 89), Is.EqualTo(block1.Hash!));
            Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(100, 1, 2)));
        }
    }

    [Test]
    public void Sequential_queries_work_correctly()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(512);

        for (ulong blockNum = 256ul; blockNum < 512ul; blockNum += 50ul)
        {
            BlockHeader? block = tree.FindHeader(blockNum, BlockTreeLookupOptions.None);

            for (ulong depth = 1ul; depth <= 100ul; depth += 25ul)
            {
                Hash256? result = cache.GetHash(block!, depth);
                BlockHeader? expected = tree.FindHeader(blockNum - depth, BlockTreeLookupOptions.None);
                Assert.That(result, Is.EqualTo(expected!.Hash!), $"block {blockNum} depth {depth}");
            }
        }
    }

    [Test]
    public async Task Periodic_pruning_maintains_cache_size()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(1000);

        for (ulong i = 100ul; i < 1000ul; i += 100ul)
        {
            BlockHeader block = tree.FindHeader(i, BlockTreeLookupOptions.None)!;
            await cache.Prefetch(block);

            if (i > 500ul)
            {
                int pruned = cache.PruneBefore(i - 400ul);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(pruned, Is.GreaterThan(0));
                    Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(401, 1, 5)));
                }
            }
        }
    }

    [Test]
    public void Can_stitch_block_ranges()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(1000);

        for (ulong i = 100ul; i <= 500ul; i += 100ul)
        {
            BlockHeader block = tree.FindHeader(i, BlockTreeLookupOptions.None)!;
            cache.GetHash(block, 50);
        }

        Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(255, 5, 0)));

        for (ulong i = 100ul; i <= 500ul; i += 100ul)
        {
            BlockHeader block = tree.FindHeader(i, BlockTreeLookupOptions.None)!;
            cache.GetHash(block, BlockhashCache.MaxDepth);
        }

        Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(501, 1, 5)));
    }

    [Test]
    public async Task Can_support_multiple_forks()
    {
        Block genesis = Build.A.Block.Genesis.TestObject;
        BlockTreeBuilder builder = Build.A.BlockTree(genesis).WithoutSettingHead
            .OfChainLengthWithSharedSplits(out Block head1, 1000)
            .OfChainLengthWithSharedSplits(out Block head2, 200, 1, 800)
            .OfChainLengthWithSharedSplits(out Block head3, 200, 2, 800);

        BlockhashCache cache = new(builder.HeaderStore, LimboLogs.Instance);

        await cache.Prefetch(head1.Header);
        await cache.Prefetch(head2.Header);
        await cache.Prefetch(head3.Header);
        Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(255 + 200 + 200, 3, 3)));
        cache.PruneBefore(800);
        Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(200 + 199 + 199, 3, 3)));
    }

    [Test]
    public async Task Can_prune_old_forks()
    {
        const ulong depth = BlockhashCache.MaxDepth * 5 + 1;
        (BlockTree tree, BlockhashCache cache) = BuildTest(depth);
        for (ulong i = BlockhashCache.MaxDepth; i < depth; i += BlockhashCache.MaxDepth)
        {
            cache.GetHash(tree.FindHeader(i, BlockTreeLookupOptions.RequireCanonical)!, BlockhashCache.MaxDepth);
        }

        Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(depth, 1, 5)));
        await cache.Prefetch(tree.FindHeader(depth - 1ul, BlockTreeLookupOptions.RequireCanonical)!);
        // The old forks are pruned by a background task, which a fixed delay may not outlast.
        Assert.That(() => cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(BlockhashCache.MaxDepth * 2ul + 1ul, 1, 3)).After(5000, 10));
    }

    [Test]
    public async Task Prefetch_prunes()
    {
        Block genesis = Build.A.Block.Genesis.TestObject;
        BlockTreeBuilder builder = Build.A.BlockTree(genesis).WithoutSettingHead
            .OfChainLengthWithSharedSplits(out Block head1, 1000)
            .OfChainLengthWithSharedSplits(out Block head2, 300, 1, 300)
            .OfChainLengthWithSharedSplits(out Block head3, 300, 2, 300);

        BlockhashCache cache = new(builder.HeaderStore, LimboLogs.Instance);

        await cache.Prefetch(head1.Header);
        await cache.Prefetch(head2.Header);
        await cache.Prefetch(head3.Header);
        Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(FlatCacheItemLength + FlatCacheItemLength + FlatCacheItemLength, 3, 3)));
        cache.PruneBefore(800);
        Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(200, 1, 1)));
    }

    [Test]
    public async Task Prefetch_reuses_parent_data([Values(300ul, 50ul)] ulong chainDepth)
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(chainDepth);
        BlockHeader head = tree.FindHeader(chainDepth - 1ul, BlockTreeLookupOptions.None)!;
        BlockHeader prev = tree.FindHeader(chainDepth - 2ul, BlockTreeLookupOptions.None)!;

        Hash256[] prevHashes = (await cache.Prefetch(prev, CancellationToken.None))!;
        Hash256[] headHashes = (await cache.Prefetch(head, CancellationToken.None))!;
        Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(Math.Min(chainDepth - 1ul, FlatCacheItemLength), 1, 2)));
        using (Assert.EnterMultipleScope())
        {
            int compareLength = headHashes.Length - 1;
            Assert.That(prevHashes.AsSpan(0, compareLength).SequenceEqual(headHashes.AsSpan(1, compareLength)), Is.True);
            Assert.That(headHashes[0], Is.EqualTo(head.ParentHash));
        }
    }

    [Test]
    public async Task DoesNot_cache_cancelled_searches()
    {
        SlowHeaderStore headerStore = new(new HeaderStore(new MemDb(), new MemDb())) { SlowBlockNumber = long.MaxValue };
        (BlockTree tree, BlockhashCache cache) = BuildTest(260, headerStore);

        BlockHeader head = tree.FindHeader(FlatCacheItemLength, BlockTreeLookupOptions.None)!;
        CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(20));
        await cache.Prefetch(head, cts.Token);
        Assert.That(cache.GetStats(), Is.EqualTo(new BlockhashCache.Stats(0, 0, 0)));
    }

    [Test]
    public void DoesNot_cache_null_hashes()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(100);
        BlockHeader head = tree.FindHeader(99, BlockTreeLookupOptions.None)!;
        BlockHeader headMinus4 = tree.FindHeader(95, BlockTreeLookupOptions.None)!;
        BlockHeader headerOnHeadMinus4 = Build.A.BlockHeader.WithParent(headMinus4).WithHash(null!).TestObject;
        BlockHeader headerOnHead = Build.A.BlockHeader.WithParent(head).WithHash(null!).TestObject;
        Hash256? hashOnHeadMinus8 = cache.GetHash(headerOnHeadMinus4, 4);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.GetHash(headerOnHead, 5), Is.EqualTo(headMinus4.Hash!));
            Assert.That(hashOnHeadMinus8, Is.EqualTo(cache.GetHash(headerOnHead, 8)!));
        }
    }

    [Test]
    public async Task Prefetch_with_null_hash_does_not_cache([Values] bool prefetchParent)
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(10);

        BlockHeader parent = tree.FindHeader(9, BlockTreeLookupOptions.None)!;
        if (prefetchParent)
        {
            await cache.Prefetch(parent);
        }

        ulong cacheCountBefore = cache.GetStats().FlatCache;

        BlockHeader production = Build.A.BlockHeader.WithParent(parent).WithNumber(10).TestObject;
        production.Hash = null;
        Hash256[] hashes = (await cache.Prefetch(production))!;

        Assert.That(hashes, Is.Not.Null);
        Assert.That(hashes[0], Is.EqualTo(parent.Hash!));

        if (prefetchParent)
        {
            Assert.That(cache.GetStats().FlatCache, Is.EqualTo(cacheCountBefore));
        }
    }

    [Test]
    public async Task GetHash_with_overridden_number_does_not_change_cached_ancestors([Values(2ul, 1000ul)] ulong number)
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(300);
        BlockHeader head = tree.FindHeader(299, BlockTreeLookupOptions.None)!;
        BlockHeader overridden = head.Clone();
        overridden.Number = number;

        Hash256? hash = cache.GetHash(overridden, 2);
        bool headCached = cache.Contains(head.Hash!);
        Hash256[] childHashes = (await cache.Prefetch(Build.A.BlockHeader.WithParent(head).TestObject))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hash, Is.EqualTo(tree.FindHeader(297, BlockTreeLookupOptions.None)!.Hash));
            Assert.That(headCached, Is.False);
            Assert.That(childHashes, Has.Length.EqualTo((int)BlockhashCache.MaxDepth));
            Assert.That(childHashes, Has.None.Null);
            Assert.That(childHashes[3], Is.EqualTo(tree.FindHeader(296, BlockTreeLookupOptions.None)!.Hash));
        }
    }

    [Test]
    public async Task Prefetch_with_overridden_number_keeps_full_ancestor_list([Values(0ul, 2ul, 1000ul)] ulong number, [Values] bool prefetchParent)
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(300);
        BlockHeader head = tree.FindHeader(299, BlockTreeLookupOptions.None)!;
        if (prefetchParent)
        {
            await cache.Prefetch(tree.FindHeader(298, BlockTreeLookupOptions.None)!);
        }

        BlockHeader overridden = head.Clone();
        overridden.Number = number;
        Hash256[]? overriddenHashes = await cache.Prefetch(overridden);
        bool headCached = cache.Contains(head.Hash!);
        Hash256[] childHashes = (await cache.Prefetch(Build.A.BlockHeader.WithParent(head).TestObject))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(overriddenHashes, Is.Null.Or.EqualTo(AncestorHashes(tree, 298)));
            Assert.That(headCached, Is.False);
            Assert.That(childHashes, Is.EqualTo(AncestorHashes(tree, 299)));
        }
    }

    [Test]
    public async Task GetHash_with_number_above_chain_does_not_read_past_cached_ancestors()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(10);
        BlockHeader head = tree.FindHeader(9, BlockTreeLookupOptions.None)!;
        await cache.Prefetch(tree.FindHeader(8, BlockTreeLookupOptions.None)!);

        BlockHeader overridden = head.Clone();
        overridden.Number = 300;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.GetHash(overridden, 200), Is.Null);
            Assert.That(cache.GetHash(overridden, 5), Is.EqualTo(tree.FindHeader(4, BlockTreeLookupOptions.None)!.Hash));
        }
    }

    [Test]
    public async Task Prefetch_with_number_above_chain_does_not_prune_cached_ancestors()
    {
        (BlockTree tree, BlockhashCache cache) = BuildTest(300);
        BlockHeader head = tree.FindHeader(299, BlockTreeLookupOptions.None)!;
        await cache.Prefetch(head);
        BlockhashCache.Stats before = cache.GetStats();

        BlockHeader overridden = head.Clone();
        overridden.Number = 5000;
        await cache.Prefetch(overridden);
        await cache.PruningTask;

        Assert.That(cache.GetStats(), Is.EqualTo(before));
    }

    [Test]
    public async Task Prefetch_from_parent_hashes_keeps_pruning_old_blocks()
    {
        const ulong chainLength = BlockhashCache.MaxDepth * 8;
        (BlockTree tree, BlockhashCache cache) = BuildTest(chainLength);
        await cache.Prefetch(tree.FindHeader(BlockhashCache.MaxDepth + 10, BlockTreeLookupOptions.None)!);
        Assert.That(cache.GetStats().Nodes, Is.EqualTo(FlatCacheItemLength));

        for (ulong i = BlockhashCache.MaxDepth + 11; i < chainLength; i++)
        {
            await cache.Prefetch(tree.FindHeader(i, BlockTreeLookupOptions.None)!);
        }

        await cache.PruningTask;

        Assert.That(cache.GetStats().Nodes, Is.Zero);
    }

    private static Hash256[] AncestorHashes(BlockTree tree, ulong first)
    {
        Hash256[] hashes = new Hash256[BlockhashCache.MaxDepth];
        for (int i = 0; i < hashes.Length; i++)
        {
            hashes[i] = tree.FindHeader(first - (ulong)i, BlockTreeLookupOptions.None)!.Hash!;
        }

        return hashes;
    }

    private static (BlockTree, BlockhashCache) BuildTest(ulong chainLength, IHeaderStore? headerStore = null)
    {
        Block genesis = Build.A.Block.Genesis.TestObject;
        BlockTreeBuilder builder = Build.A.BlockTree(genesis);
        if (headerStore is not null)
        {
            builder.WithHeaderStore(headerStore);
        }

        builder.WithoutSettingHead.OfChainLength(chainLength);
        BlockTree tree = builder.TestObject;
        BlockhashCache cache = new(builder.HeaderStore, LimboLogs.Instance);
        return (tree, cache);
    }
}
