// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.TotalDifficulty;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Threading;
using Nethermind.Db;
using Nethermind.Int256;

namespace Nethermind.Blockchain.SkipList;

/// <summary>
/// Computes the total difficulty of any stored header from per-block skip entries, without tracking it block by block.
/// </summary>
/// <remarks>
/// <para>
/// The entry of block <c>n</c> records the sum of difficulty over <c>(skip(n), n]</c>, where <c>skip(n)</c> is <c>n</c>
/// with its lowest set bit cleared. An entry needs only the blocks in that range, so entries are built in any order:
/// ahead of time and in parallel for inserted header batches, and on demand otherwise.
/// </para>
/// <para>
/// A lookup sums entries from the block down to the first anchor of <see cref="ITotalDifficultyStrategy"/>, or a total
/// difficulty stored by an earlier version in <see cref="BlockInfo.TotalDifficulty"/>. It hops to each skip ancestor,
/// which takes as many hops as the block number has set bits, unless the strategy has an anchor number between the
/// block and its skip ancestor; then it steps to the parent so that it lands on the anchor.
/// </para>
/// </remarks>
public sealed class BlockInfoSkipList(
    [KeyFilter(DbNames.BlockInfoSkipList)] IDb db,
    IBlockTree blockTree,
    ITotalDifficultyStrategy strategy,
    ISpecProvider specProvider) : IBlockInfoSkipList
{
    private const int CacheSize = 4096;
    private const int KeyLength = 40;

    /// <summary>The number of blocks, a power of two, whose batch entries one worker builds.</summary>
    private const int PartitionSize = 1024;

    private readonly ClockCache<ValueHash256, BlockInfoSkipListEntry> _cache = new(CacheSize);
    private readonly ClockCache<ValueHash256, UInt256> _totalDifficultyCache = new(CacheSize);

    /// <summary>Returns <paramref name="number"/> with its lowest set bit cleared: the number of the block's skip ancestor.</summary>
    public static ulong GetSkipNumber(ulong number) => number & (number - 1);

    /// <inheritdoc/>
    public UInt256? GetTotalDifficulty(ulong number, in ValueHash256 hash)
    {
        if (_totalDifficultyCache.TryGet(hash, out UInt256 cachedTotalDifficulty)) return cachedTotalDifficulty;

        UInt256? totalDifficulty = Walk(number, hash);
        if (totalDifficulty is { } known) _totalDifficultyCache.Set(hash, known);
        return totalDifficulty;
    }

    /// <inheritdoc/>
    public UInt256? GetTotalDifficulty(BlockHeader header)
    {
        if (IsTotalDifficultyAlwaysZero()) return UInt256.Zero;
        if (header.Hash is not null && _totalDifficultyCache.TryGet(header.Hash.ValueHash256, out UInt256 cachedTotalDifficulty)) return cachedTotalDifficulty;

        UInt256? totalDifficulty = ResolveTotalDifficulty(header);
        if (header.Hash is not null && totalDifficulty is { } knownTotalDifficulty) _totalDifficultyCache.Set(header.Hash.ValueHash256, knownTotalDifficulty);
        return totalDifficulty;
    }

    /// <summary>Resolves the total difficulty of a header that may not be stored yet.</summary>
    /// <remarks>Tries, in order: the strategy's anchor for the header, the parent's total difficulty plus the
    /// header's difficulty, then the header's own entries.</remarks>
    private UInt256? ResolveTotalDifficulty(BlockHeader header)
    {
        if (strategy.GetTotalDifficulty(header.Number, header.Hash?.ValueHash256 ?? default, header.Difficulty) is { } anchorTotalDifficulty)
        {
            return anchorTotalDifficulty;
        }

        if (!header.IsGenesis && header.ParentHash is not null
            && GetTotalDifficulty(header.Number - 1, header.ParentHash.ValueHash256) is { } parentTotalDifficulty)
        {
            return parentTotalDifficulty + header.Difficulty;
        }

        return header.Hash is null ? null : GetTotalDifficulty(header.Number, header.Hash.ValueHash256);
    }

    private bool IsTotalDifficultyAlwaysZero() =>
        // In some Ethereum tests and possible testnets difficulty of all blocks might be zero
        // We also checking TTD is zero to ensure that block after genesis have zero difficulty
        blockTree.Genesis?.Difficulty == 0 && specProvider.TerminalTotalDifficulty == 0;

    private BlockHeader? FindHeader(in ValueHash256 hash, ulong number) =>
        blockTree.FindHeader(new Hash256(hash), BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing, number);

    private UInt256? Walk(ulong number, ValueHash256 hash)
    {
        UInt256 accumulated = UInt256.Zero;
        BlockHeader? current = null;
        while (true)
        {
            BlockInfoSkipListEntry? entry = TryLoad(number, hash);
            bool legacyChecked = false;
            if (entry is null && current is null)
            {
                // Checked before the header, which a database written by an earlier version may not have.
                if (GetLegacyTotalDifficulty(number, hash) is { } legacyTotalDifficulty) return legacyTotalDifficulty + accumulated;
                legacyChecked = true;
                current = FindHeader(hash, number);
                if (current is null) return null;
            }

            UInt256 difficulty = entry?.Difficulty ?? current!.Difficulty;
            if (strategy.GetTotalDifficulty(number, hash, difficulty) is { } anchorTotalDifficulty) return anchorTotalDifficulty + accumulated;
            if (entry is null && !legacyChecked && GetLegacyTotalDifficulty(number, hash) is { } headerLegacyTotalDifficulty) return headerLegacyTotalDifficulty + accumulated;
            if (number == 0) return null;

            ulong skipNumber = GetSkipNumber(number);
            if ((strategy.GetHighestAnchorNumberBelow(number) ?? 0) <= skipNumber)
            {
                entry ??= BuildEntry(current!, recursive: true);
                if (entry is null) return null;
                accumulated += entry.Value.SkipDifficulty;
                number = skipNumber;
                hash = entry.Value.SkipHash;
            }
            else
            {
                accumulated += difficulty;
                number--;
                hash = entry?.ParentHash ?? current!.ParentHash!.ValueHash256;
            }

            current = null;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The headers are split into partitions aligned to <see cref="PartitionSize"/>, built in parallel: within a
    /// partition every block but the first has its skip ancestor in the partition, so its entry is a difference of
    /// prefix sums. The remaining blocks are built afterwards in ascending order from the entries below them; when those
    /// are not stored yet, as when headers sync inserts downwards, they are left to a later lookup.
    /// </remarks>
    public void BuildEntries(IReadOnlyList<BlockHeader> headers)
    {
        int start = 0;
        for (int i = 1; i <= headers.Count; i++)
        {
            if (i == headers.Count || headers[i].Number != headers[i - 1].Number + 1 || headers[i].ParentHash != headers[i - 1].Hash)
            {
                BuildRun(headers, start, i);
                start = i;
            }
        }
    }

    private void BuildRun(IReadOnlyList<BlockHeader> headers, int start, int end)
    {
        if (headers[start].Number == 0) start++;
        if (start >= end) return;

        ulong firstNumber = headers[start].Number;
        int count = end - start;
        UInt256[] prefixSums = new UInt256[count];
        BlockInfoSkipListEntry?[] entries = new BlockInfoSkipListEntry?[count];

        int firstPartition = (int)(firstNumber / PartitionSize);
        int lastPartition = (int)((firstNumber + (ulong)count - 1) / PartitionSize);
        ParallelUnbalancedWork.For(firstPartition, lastPartition + 1, partition =>
        {
            ulong partitionStart = Math.Max((ulong)partition * PartitionSize, firstNumber);
            ulong partitionEnd = Math.Min((ulong)(partition + 1) * PartitionSize, firstNumber + (ulong)count);
            UInt256 sum = UInt256.Zero;
            for (ulong number = partitionStart; number < partitionEnd; number++)
            {
                int index = (int)(number - firstNumber);
                BlockHeader header = headers[start + index];
                sum += header.Difficulty;
                prefixSums[index] = sum;

                ulong skipNumber = GetSkipNumber(number);
                if (skipNumber + 1 < partitionStart) continue;

                UInt256 skipDifficulty = skipNumber + 1 == partitionStart ? sum : sum - prefixSums[(int)(skipNumber - firstNumber)];
                ValueHash256 skipHash = skipNumber + 1 == partitionStart
                    ? headers[start + (int)(partitionStart - firstNumber)].ParentHash!.ValueHash256
                    : headers[start + (int)(skipNumber - firstNumber)].Hash!.ValueHash256;
                entries[index] = new BlockInfoSkipListEntry(header.ParentHash!.ValueHash256, header.Difficulty, skipHash, skipDifficulty);
            }
        });

        using (IWriteBatch batch = db.StartWriteBatch())
        {
            for (int index = 0; index < count; index++)
            {
                if (entries[index] is { } entry) Store(batch, headers[start + index], entry);
            }
        }

        for (int index = 0; index < count; index++)
        {
            if (entries[index] is null) BuildEntry(headers[start + index], recursive: false);
        }
    }

    /// <summary>Builds and stores the entry of <paramref name="header"/> from the entries of the blocks after its skip ancestor.</summary>
    /// <param name="header">The block whose entry to build.</param>
    /// <param name="recursive">Whether to build the missing entries it needs from their stored headers.</param>
    /// <returns>The entry, or <see langword="null"/> when an entry it needs is missing and cannot be built.</returns>
    private BlockInfoSkipListEntry? BuildEntry(BlockHeader header, bool recursive)
    {
        ulong skipNumber = GetSkipNumber(header.Number);
        UInt256 skipDifficulty = header.Difficulty;
        ulong number = header.Number - 1;
        ValueHash256 hash = header.ParentHash!.ValueHash256;
        while (number > skipNumber)
        {
            BlockInfoSkipListEntry? entry = TryLoad(number, hash);
            if (entry is null && TryGetLegacyRange(number, hash, skipNumber, out UInt256 legacyRangeDifficulty, out ValueHash256 skipHash))
            {
                skipDifficulty += legacyRangeDifficulty;
                hash = skipHash;
                break;
            }

            if (entry is null && recursive && FindHeader(hash, number) is { } ancestor)
            {
                entry = BuildEntry(ancestor, recursive);
            }

            if (entry is null) return null;
            skipDifficulty += entry.Value.SkipDifficulty;
            number = GetSkipNumber(number);
            hash = entry.Value.SkipHash;
        }

        BlockInfoSkipListEntry built = new(header.ParentHash.ValueHash256, header.Difficulty, hash, skipDifficulty);
        Store(db, header, built);
        return built;
    }

    /// <summary>
    /// Sums difficulty over <c>(<paramref name="skipNumber"/>, <paramref name="number"/>]</c> from the total
    /// difficulties an earlier version stored, when both ends are main chain blocks that have one.
    /// </summary>
    /// <remarks>Spares a database written by an earlier version from building entries for its whole history.</remarks>
    private bool TryGetLegacyRange(ulong number, in ValueHash256 hash, ulong skipNumber, out UInt256 rangeDifficulty, out ValueHash256 skipHash)
    {
        if (blockTree.FindLevel(number)?.MainChainBlock is { TotalDifficulty.IsZero: false } block
            && block.BlockHash.ValueHash256 == hash
            && blockTree.FindLevel(skipNumber)?.MainChainBlock is { TotalDifficulty.IsZero: false } skipBlock
            && skipBlock.TotalDifficulty <= block.TotalDifficulty)
        {
            rangeDifficulty = block.TotalDifficulty - skipBlock.TotalDifficulty;
            skipHash = skipBlock.BlockHash.ValueHash256;
            return true;
        }

        rangeDifficulty = default;
        skipHash = default;
        return false;
    }

    private UInt256? GetLegacyTotalDifficulty(ulong number, in ValueHash256 hash)
    {
        if (blockTree.FindLevel(number) is not { } level) return null;
        foreach (BlockInfo blockInfo in level.BlockInfos)
        {
            if (blockInfo.BlockHash.ValueHash256 == hash) return blockInfo.TotalDifficulty.IsZero ? null : blockInfo.TotalDifficulty;
        }

        return null;
    }

    [SkipLocalsInit]
    private BlockInfoSkipListEntry? TryLoad(ulong number, in ValueHash256 hash)
    {
        if (_cache.TryGet(hash, out BlockInfoSkipListEntry cached)) return cached;

        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(number, hash, key);
        if (db.Get(key) is not { } value) return null;

        BlockInfoSkipListEntry entry = BlockInfoSkipListEntry.Decode(value);
        _cache.Set(hash, entry);
        return entry;
    }

    [SkipLocalsInit]
    private void Store(IWriteOnlyKeyValueStore store, BlockHeader header, in BlockInfoSkipListEntry entry)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(header.Number, header.Hash!.ValueHash256, key);
        Span<byte> value = stackalloc byte[entry.GetLength()];
        entry.Encode(value);
        store.PutSpan(key, value);
        _cache.Set(header.Hash.ValueHash256, entry);
    }
}
