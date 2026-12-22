// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain.TotalDifficulty;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.State.Repositories;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.SkipList;

[Parallelizable(ParallelScope.All)]
public class BlockInfoSkipListTests
{
    private const int AnchorNumber = 40;
    private static readonly UInt256 AnchorTotalDifficulty = 1_000_000;

    public enum Insertion
    {
        /// <summary>Headers only; every entry is built by a lookup.</summary>
        Lazy,

        /// <summary>One batch.</summary>
        OneBatch,

        /// <summary>Headers sync order: batches from the tip down, so a batch's lowest entries cannot be built yet.</summary>
        BatchesDownwards,

        /// <summary>Batches not aligned to a power of two, from genesis up.</summary>
        UnalignedBatchesUpwards,
    }

    public enum Anchor
    {
        /// <summary>
        /// The configured sync pivot, with no headers stored far below it, so that the blocks just below it are answered
        /// by subtracting from it.
        /// </summary>
        SyncPivot,

        /// <summary>A block whose total difficulty is fixed rather than summed, as Optimism's Bedrock parent.</summary>
        Fixed,

        Zero,

        /// <summary>
        /// Total difficulty an earlier version stored in the chain levels of the older blocks, with the headers of the
        /// oldest ones missing so that only the stored total difficulty can answer for them.
        /// </summary>
        Legacy,

        /// <summary>
        /// Total difficulty an earlier version stored at the anchor alone, with the headers stored from a few blocks
        /// below it, so that a skip over the anchor lands on a block with nothing stored.
        /// </summary>
        LegacyAboveMissingHeaders,

        /// <summary>
        /// As <see cref="LegacyAboveMissingHeaders"/>, with the headers stored from the skip ancestor a skip over the anchor
        /// lands on, so that the skip lands on a stored header whose own entry cannot be built.
        /// </summary>
        LegacyAboveMissingHeadersFromSkipAncestor,
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Equals_the_sum_of_difficulty([Values(1, 7, 64, 3000)] int length, [Values] Insertion insertion)
    {
        BlockHeader[] chain = BuildChain(Build.A.BlockHeader.WithNumber(0).WithDifficulty(17).TestObject, length, seed: 1);
        BlockHeader[] fork = BuildChain(chain[length / 2], length / 2, seed: 2)[1..];
        Context context = new(new CumulativeTotalDifficultyStrategy(new SyncConfig()));
        context.Store(chain, insertion);
        context.Store(fork, Insertion.Lazy);

        AssertTotalDifficulties(context.Index, chain, n => Sum(chain, 0, n));
        AssertTotalDifficulties(context.Index, fork, n => Sum(chain, 0, (ulong)(length / 2)) + Sum(fork, fork[0].Number, n));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Lands_on_anchors([Values] Anchor anchor, [Values(Insertion.Lazy, Insertion.BatchesDownwards)] Insertion insertion)
    {
        BlockHeader[] chain = BuildChain(Build.A.BlockHeader.WithNumber(0).WithDifficulty(17).TestObject, 100, seed: 1);
        Context context = new(anchor switch
        {
            Anchor.SyncPivot => new CumulativeTotalDifficultyStrategy(new SyncConfig
            {
                FastSync = true,
                PivotNumber = AnchorNumber,
                PivotHash = chain[AnchorNumber].Hash!.ToString(),
                PivotTotalDifficulty = AnchorTotalDifficulty.ToString(),
            }),
            Anchor.Fixed => new FixedTotalDifficultyStrategy(new CumulativeTotalDifficultyStrategy(new SyncConfig()), AnchorNumber, AnchorTotalDifficulty),
            Anchor.Zero => new ZeroTotalDifficultyStrategy(),
            _ => new CumulativeTotalDifficultyStrategy(new SyncConfig()),
        });

        if (anchor == Anchor.Legacy)
        {
            for (int n = 0; n <= AnchorNumber; n++)
            {
                context.Levels.PersistLevel((ulong)n, new ChainLevelInfo(true, new BlockInfo(chain[n].Hash!, Sum(chain, 0, (ulong)n))));
            }

            context.Store(chain[AnchorNumber..(AnchorNumber + 1)], Insertion.Lazy);
            context.Store(chain[(AnchorNumber + 1)..], insertion);
        }
        else if (anchor is Anchor.LegacyAboveMissingHeaders or Anchor.LegacyAboveMissingHeadersFromSkipAncestor)
        {
            context.Levels.PersistLevel(AnchorNumber, new ChainLevelInfo(true, new BlockInfo(chain[AnchorNumber].Hash!, Sum(chain, 0, AnchorNumber))));
            context.Store(chain[(AnchorNumber - (anchor == Anchor.LegacyAboveMissingHeaders ? 7 : 8))..], insertion);
        }
        else
        {
            context.Store(chain[(anchor == Anchor.SyncPivot ? AnchorNumber - 10 : 0)..], insertion);
        }

        AssertTotalDifficulties(context.Index, chain, n => anchor switch
        {
            Anchor.SyncPivot => AtSyncPivot(n),
            Anchor.Fixed => n < AnchorNumber ? Sum(chain, 0, n) : AnchorTotalDifficulty + Sum(chain, AnchorNumber + 1, n),
            Anchor.Zero => UInt256.Zero,
            Anchor.LegacyAboveMissingHeaders or Anchor.LegacyAboveMissingHeadersFromSkipAncestor => n < AnchorNumber ? null : Sum(chain, 0, n),
            _ => Sum(chain, 0, n),
        });

        if (anchor == Anchor.SyncPivot)
        {
            BlockHeader[] fork = BuildChain(chain[AnchorNumber - 6], 2, seed: 2)[1..];
            context.Store(fork, insertion);
            AssertTotalDifficulties(context.Index, fork, _ => null);
        }

        UInt256? AtSyncPivot(ulong n)
        {
            // Block AnchorNumber - 11 has no header stored, but its child's parent hash fixes it.
            if (n < AnchorNumber - 11) return null;
            if (n < AnchorNumber) return AnchorTotalDifficulty - Sum(chain, n + 1, AnchorNumber);
            return AnchorTotalDifficulty + Sum(chain, AnchorNumber + 1, n);
        }
    }

    [Test, MaxTime(Timeout.LongTestTime)]
    public void Builds_long_skips_in_parallel_from_every_block_at_the_skip_ancestor_height()
    {
        // Block 2^19's entry hops through block 3 * 2^17, whose entry spans 2^17 blocks and is built in parallel
        // with the hops from height 2^18, where a fork makes two candidates.
        const int length = 1 << 19;
        const int forkNumber = 1 << 18;
        BlockHeader[] chain = BuildChain(Build.A.BlockHeader.WithNumber(0).WithDifficulty(17).TestObject, length, seed: 1);
        BlockHeader fork = BuildChain(chain[forkNumber - 1], 1, seed: 2)[1];
        Context context = new(new CumulativeTotalDifficultyStrategy(new SyncConfig()));
        context.Levels.PersistLevel(forkNumber, new ChainLevelInfo(true, new BlockInfo(chain[forkNumber].Hash!, UInt256.Zero), new BlockInfo(fork.Hash!, UInt256.Zero)));
        context.Store(chain, Insertion.Lazy);
        context.Store([fork], Insertion.Lazy);

        AssertTotalDifficulties(context.Index, [fork, chain[length]], n => n == fork.Number ? Sum(chain, 0, forkNumber - 1) + fork.Difficulty : Sum(chain, 0, n));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Builds_the_entries_of_a_block_spanning_16_blocks_when_summing_from_its_parent()
    {
        BlockHeader[] chain = BuildChain(Build.A.BlockHeader.WithNumber(0).WithDifficulty(17).TestObject, 40, seed: 1);
        Context context = new(new CumulativeTotalDifficultyStrategy(new SyncConfig()));
        context.Store(chain, Insertion.Lazy);

        using (Assert.EnterMultipleScope())
        {
            foreach (BlockHeader header in chain)
            {
                Assert.That(context.Index.GetTotalDifficulty(header), Is.EqualTo(Sum(chain, 0, header.Number)), $"block {header.Number}");
            }

            // Block 16's entry needs those of blocks 1 to 15; block 32 spans 32 blocks, so its entry is left to a lookup.
            Assert.That(context.Db.Count, Is.EqualTo(16));
        }
    }

    [TestCase(new[] { 1, 3 }, TestName = "Gap")]
    [TestCase(new[] { 2, 1 }, TestName = "Decreasing")]
    [TestCase(new[] { 1, -2 }, TestName = "Not the child")]
    public void Builds_no_entries_of_headers_that_are_not_a_chain(int[] numbers)
    {
        BlockHeader[] chain = BuildChain(Build.A.BlockHeader.WithNumber(0).WithDifficulty(17).TestObject, 3, seed: 1);
        BlockHeader[] fork = BuildChain(chain[0], 2, seed: 2);
        BlockHeader[] headers = numbers.Select(n => n < 0 ? fork[-n] : chain[n]).ToArray();
        Context context = new(new CumulativeTotalDifficultyStrategy(new SyncConfig()));

        context.Index.BuildPartialEntries(headers);

        Assert.That(context.Db.Count, Is.EqualTo(0));
    }

    private static void AssertTotalDifficulties(BlockInfoSkipList index, BlockHeader[] headers, Func<ulong, UInt256?> expected)
    {
        using (Assert.EnterMultipleScope())
        {
            foreach (BlockHeader header in headers.Reverse())
            {
                Assert.That(index.GetTotalDifficulty(header.Number, header.Hash!.ValueHash256), Is.EqualTo(expected(header.Number)), $"block {header.Number}");
            }
        }
    }

    /// <summary>Returns <paramref name="parent"/> followed by <paramref name="length"/> descendants of varied difficulty.</summary>
    private static BlockHeader[] BuildChain(BlockHeader parent, int length, int seed)
    {
        BlockHeader[] chain = new BlockHeader[length + 1];
        chain[0] = parent;
        for (int i = 1; i <= length; i++)
        {
            chain[i] = Build.A.BlockHeader.WithParent(chain[i - 1]).WithDifficulty((UInt256)((long)i * 7919 * seed % 1000 + 1)).TestObject;
        }

        return chain;
    }

    /// <summary>Sums the difficulty of the blocks of <paramref name="chain"/> numbered <paramref name="from"/> to <paramref name="to"/>, both included.</summary>
    private static UInt256 Sum(BlockHeader[] chain, ulong from, ulong to)
    {
        UInt256 sum = UInt256.Zero;
        foreach (BlockHeader header in chain)
        {
            if (header.Number >= from && header.Number <= to) sum += header.Difficulty;
        }

        return sum;
    }

    private sealed class Context(ITotalDifficultyStrategy strategy)
    {
        private readonly HeaderStore _headerStore = new(new MemDb(), new MemDb());

        public ChainLevelInfoRepository Levels { get; } = new(new MemDb());

        public MemDb Db { get; } = new();

        public BlockInfoSkipList Index => field ??= new BlockInfoSkipList(Db, _headerStore, Levels, strategy, MainnetSpecProvider.Instance);

        public void Store(BlockHeader[] headers, Insertion insertion)
        {
            int batchSize = insertion switch { Insertion.OneBatch => headers.Length, Insertion.BatchesDownwards => 192, _ => 100 };
            int[] starts = Enumerable.Range(0, (headers.Length + batchSize - 1) / batchSize).Select(i => i * batchSize).ToArray();
            if (insertion == Insertion.BatchesDownwards) Array.Reverse(starts);

            foreach (int start in starts)
            {
                BlockHeader[] batch = headers[start..Math.Min(start + batchSize, headers.Length)];
                _headerStore.BulkInsert(batch);
                if (insertion != Insertion.Lazy) Index.BuildPartialEntries(batch);
            }
        }
    }
}
