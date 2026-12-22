// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.TotalDifficulty;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.State.Repositories;

namespace Nethermind.Blockchain.SkipList;

/// <summary>
/// Computes the total difficulty of any stored header from per-block skip entries, without tracking it block by block.
/// </summary>
/// <remarks>
/// <para>
/// The entry of block <c>n</c> records the sum of difficulty over <c>(skip(n), n]</c>, where <c>skip(n)</c> is <c>n</c>
/// with its lowest set bit cleared. An entry needs only the blocks in that range, so entries are built in any order:
/// ahead of time for inserted header batches, and on demand otherwise.
/// </para>
/// <para>
/// A lookup sums entries from the block down to the first anchor of <see cref="ITotalDifficultyStrategy"/>, or a total
/// difficulty stored by an earlier version in <see cref="BlockInfo.TotalDifficulty"/>. It hops to each skip ancestor,
/// which takes as many hops as the block number has set bits, unless the strategy has an anchor number between the
/// block and its skip ancestor; then it steps to the parent so that it lands on the anchor.
/// </para>
/// <para>
/// When nothing below the block answers, as below a sync pivot whose older headers are missing, a lookup subtracts the
/// difficulty from the lowest anchor above the block down to it instead.
/// </para>
/// </remarks>
public sealed class BlockInfoSkipList(
    [KeyFilter(DbNames.BlockInfoSkipList)] IDb db,
    IHeaderStore headerStore,
    IChainLevelInfoRepository chainLevelInfoRepository,
    ITotalDifficultyStrategy strategy,
    ISpecProvider specProvider) : IBlockInfoSkipList
{
    private const int CacheSize = 4096;
    private const int KeyLength = 40;

    /// <summary>The number of blocks an entry spans from which it is built in parallel with the rest of a traversal.</summary>
    private const ulong ParallelSkipLength = 1 << 17;

    /// <summary>The number of blocks an entry spans when it is built for a header whose total difficulty is summed from its parent.</summary>
    private const ulong EagerSkipLength = 16;

    private static readonly int MaxParallelBuilds = Environment.ProcessorCount;

    private int _parallelBuilds;

    private BlockHeader? _genesis;

    private readonly ClockCache<ValueHash256, BlockInfoSkipListEntry> _cache = new(CacheSize);
    private readonly ClockCache<ValueHash256, UInt256> _totalDifficultyCache = new(CacheSize);

    /// <summary>Returns <paramref name="number"/> with its lowest set bit cleared: the number of the block's skip ancestor.</summary>
    public static ulong GetSkipNumber(ulong number) => number & (number - 1);

    /// <inheritdoc/>
    public UInt256? GetTotalDifficulty(ulong number, in ValueHash256 hash)
    {
        if (_totalDifficultyCache.TryGet(hash, out UInt256 cachedTotalDifficulty)) return cachedTotalDifficulty;

        UInt256? totalDifficulty = WalkTotalDifficulty(number, hash) ?? SubtractFromAnchorAbove(number, hash);
        if (totalDifficulty is { } known) _totalDifficultyCache.Set(hash, known);
        return totalDifficulty;
    }

    /// <inheritdoc/>
    public UInt256? GetTotalDifficulty(BlockHeader header)
    {
        if (IsTotalDifficultyAlwaysZero()) return UInt256.Zero;
        if (header.Hash is not null && _totalDifficultyCache.TryGet(header.Hash.ValueHash256, out UInt256 cachedTotalDifficulty)) return cachedTotalDifficulty;

        UInt256? totalDifficulty = strategy.GetTotalDifficulty(header.Number, header.Hash?.ValueHash256 ?? default, header.Difficulty);

        // The parent before the block itself: the header may not be stored yet, as one being produced, suggested or
        // validated, and the parent's total difficulty is usually cached, as the previous head's or the previous
        // header's of a downloaded batch.
        if (totalDifficulty is null && !header.IsGenesis && header.ParentHash is not null
            && GetTotalDifficulty(header.Number - 1, header.ParentHash.ValueHash256) is { } parentTotalDifficulty)
        {
            totalDifficulty = parentTotalDifficulty + header.Difficulty;

            // Summing from the parent stores no entry, so a chain followed this way would leave every entry to a later
            // lookup, which then builds the large ones from all the blocks they span. Building the entry of each block
            // spanning EagerSkipLength blocks here needs no more than that many blocks.
            if (header.Hash is not null && header.Number - GetSkipNumber(header.Number) == EagerSkipLength
                && TryLoad(header.Number, header.Hash.ValueHash256) is null)
            {
                BuildEntry(header);
            }
        }

        if (totalDifficulty is null && header.Hash is not null)
        {
            totalDifficulty = GetTotalDifficulty(header.Number, header.Hash.ValueHash256);
        }

        if (header.Hash is not null && totalDifficulty is { } knownTotalDifficulty) _totalDifficultyCache.Set(header.Hash.ValueHash256, knownTotalDifficulty);
        return totalDifficulty;
    }

    private bool IsTotalDifficultyAlwaysZero() =>
        // In some Ethereum tests and possible testnets difficulty of all blocks might be zero
        // We also checking TTD is zero to ensure that block after genesis have zero difficulty
        specProvider.TerminalTotalDifficulty == 0 && FindGenesis()?.Difficulty == 0;

    private BlockHeader? FindGenesis()
    {
        if (_genesis is null && chainLevelInfoRepository.LoadLevel(0)?.MainChainBlock is { } genesisInfo)
        {
            _genesis = FindHeader(genesisInfo.BlockHash.ValueHash256, 0);
        }

        return _genesis;
    }

    private BlockHeader? FindHeader(in ValueHash256 hash, ulong number)
    {
        Hash256 blockHash = new(hash);
        BlockHeader? header = headerStore.Get(blockHash, shouldCache: false, number);
        if (header is not null) header.Hash ??= blockHash;
        return header;
    }

    private UInt256? WalkTotalDifficulty(ulong number, ValueHash256 hash)
    {
        UInt256 accumulated = UInt256.Zero;
        // Where each hop started, so that the walk can step through the blocks a hop skipped when it finds nothing below them.
        using ArrayPoolList<(ulong Number, ValueHash256 Hash, UInt256 Accumulated)> hopStarts = new(8);
        bool mustStep = false;
        while (true)
        {
            // Checked before the header, which a database written by an earlier version may not have.
            if (GetLegacyTotalDifficulty(number, hash) is { } legacyTotalDifficulty) return legacyTotalDifficulty + accumulated;

            BlockInfoSkipListEntry? entry = TryLoad(number, hash);
            BlockHeader? current = entry is null ? FindHeader(hash, number) : null;
            if (entry is null && current is null)
            {
                if (!TryStepThroughLastHop()) return null;
                continue;
            }

            UInt256 difficulty = entry?.Difficulty ?? current!.Difficulty;
            if (strategy.GetTotalDifficulty(number, hash, difficulty) is { } anchorTotalDifficulty) return anchorTotalDifficulty + accumulated;
            if (number == 0)
            {
                if (!TryStepThroughLastHop()) return null;
                continue;
            }

            ulong skipNumber = GetSkipNumber(number);
            if (mustStep || strategy.GetHighestAnchorNumberBelow(number) > skipNumber || (entry ??= BuildEntry(current!)) is not { } skipEntry)
            {
                // Skipping would jump over an anchor, or a header the skip spans is missing, as below the total
                // difficulty an earlier version stored, so step to the parent.
                mustStep = false;
                accumulated += difficulty;
                number--;
                hash = entry?.ParentHash ?? current!.ParentHash!.ValueHash256;
            }
            else
            {
                hopStarts.Add((number, hash, accumulated));
                accumulated += skipEntry.SkipDifficulty;
                number = skipNumber;
                hash = skipEntry.SkipHash;
            }
        }

        // The walk found nothing below a hop, which may have skipped a total difficulty an earlier version stored
        // above headers that are missing, so step through the blocks the last hop skipped instead.
        bool TryStepThroughLastHop()
        {
            if (hopStarts.Count == 0) return false;

            (number, hash, accumulated) = hopStarts[^1];
            hopStarts.RemoveAt(hopStarts.Count - 1);
            mustStep = true;
            return true;
        }
    }

    /// <summary>Returns the total difficulty of the lowest anchor above block <paramref name="number"/> less the difficulty of the blocks after it.</summary>
    /// <returns>The total difficulty, or <see langword="null"/> when there is no anchor above, a block between is missing,
    /// or the anchor does not descend from the block.</returns>
    /// <remarks>It hops down from the anchor along the entries whose skip ancestor is not below the block, and steps to the
    /// parent otherwise, so it lands on the block's number and compares the hash it reaches with the block's.</remarks>
    private UInt256? SubtractFromAnchorAbove(ulong number, in ValueHash256 hash)
    {
        if (strategy.GetLowestAnchorAbove(number) is not { } anchor) return null;

        ulong currentNumber = anchor.Number;
        ValueHash256 currentHash = anchor.Hash;
        UInt256 subtracted = UInt256.Zero;
        while (currentNumber > number)
        {
            BlockInfoSkipListEntry? entry = TryLoad(currentNumber, currentHash);
            BlockHeader? current = entry is null ? FindHeader(currentHash, currentNumber) : null;
            if (entry is null && current is null) return null;

            ulong skipNumber = GetSkipNumber(currentNumber);
            if (skipNumber >= number && (entry ??= BuildEntry(current!)) is { } skipEntry)
            {
                subtracted += skipEntry.SkipDifficulty;
                currentNumber = skipNumber;
                currentHash = skipEntry.SkipHash;
            }
            else
            {
                subtracted += entry?.Difficulty ?? current!.Difficulty;
                currentNumber--;
                currentHash = entry?.ParentHash ?? current!.ParentHash!.ValueHash256;
            }
        }

        return currentHash == hash && subtracted <= anchor.TotalDifficulty ? anchor.TotalDifficulty - subtracted : null;
    }

    /// <inheritdoc/>
    /// <remarks>An entry sums the entries already built for the headers between the block and its skip ancestor.</remarks>
    public void BuildPartialEntries(IReadOnlyList<BlockHeader> headers)
    {
        for (int i = 1; i < headers.Count; i++)
        {
            if (headers[i].Number != headers[i - 1].Number + 1 || headers[i].ParentHash != headers[i - 1].Hash) return;
        }

        if (headers.Count > 0 && headers[0].IsGenesis) headers = headers.Slice(1);
        if (headers.Count == 0) return;

        ulong firstNumber = headers[0].Number;
        using ArrayPoolList<BlockInfoSkipListEntry> entries = new(headers.Count, headers.Count);
        using IWriteBatch batch = db.StartWriteBatch();
        for (int index = 0; index < headers.Count; index++)
        {
            BlockHeader header = headers[index];
            ulong skipNumber = GetSkipNumber(header.Number);
            if (skipNumber + 1 < firstNumber) continue;

            UInt256 skipDifficulty = header.Difficulty;
            ValueHash256 skipHash = header.ParentHash!.ValueHash256;
            for (ulong number = header.Number - 1; number > skipNumber; number = GetSkipNumber(number))
            {
                BlockInfoSkipListEntry entry = entries[(int)(number - firstNumber)];
                skipDifficulty += entry.SkipDifficulty;
                skipHash = entry.SkipHash;
            }

            entries[index] = new BlockInfoSkipListEntry(header.ParentHash.ValueHash256, header.Difficulty, skipHash, skipDifficulty);
            Store(batch, header, entries[index]);
        }
    }

    /// <inheritdoc/>
    bool IBlockInfoSkipList.BuildEntry(BlockHeader header) => BuildEntry(header) is not null;

    /// <summary>Builds and stores the entry of <paramref name="header"/> from the entries of the blocks after its skip ancestor.</summary>
    /// <param name="header">The block whose entry to build.</param>
    /// <returns>The entry, or <see langword="null"/> when an entry it needs is missing and cannot be built.</returns>
    private BlockInfoSkipListEntry? BuildEntry(BlockHeader header)
    {
        if (SumEntries(header.Number - 1, header.ParentHash!.ValueHash256, GetSkipNumber(header.Number)) is not { } sum) return null;

        BlockInfoSkipListEntry built = new(header.ParentHash.ValueHash256, header.Difficulty, sum.SkipHash, header.Difficulty + sum.SkipDifficulty);
        Store(db, header, built);
        _cache.Set(header.Hash!.ValueHash256, built);
        return built;
    }

    /// <summary>Sums the entries from block <paramref name="number"/> down to block <paramref name="downTo"/>, building the missing ones.</summary>
    /// <returns>The sum and the hash of the block at <paramref name="downTo"/>, or <see langword="null"/> when an entry
    /// it needs is missing and cannot be built.</returns>
    /// <remarks>
    /// An entry spanning at least <see cref="ParallelSkipLength"/> blocks is built in parallel with the rest of the hops.
    /// Those start from the entry's skip ancestor, whose hash is known only once the entry is built, so they are built
    /// from every block at its height.
    /// </remarks>
    private (UInt256 SkipDifficulty, ValueHash256 SkipHash)? SumEntries(ulong number, ValueHash256 hash, ulong downTo)
    {
        UInt256 skipDifficulty = UInt256.Zero;
        while (number > downTo)
        {
            BlockInfoSkipListEntry? entry = TryLoad(number, hash);
            if (entry is null && FindHeader(hash, number) is { } ancestor)
            {
                ulong nextNumber = GetSkipNumber(number);
                if (number - nextNumber < ParallelSkipLength || nextNumber <= downTo || !TryStartParallelBuild())
                {
                    entry = BuildEntry(ancestor);
                }
                else
                {
                    // The entry and the hops below its skip ancestor read disjoint ranges of blocks, so they are built
                    // at once. The hops cannot wait for the entry to give the skip ancestor's hash, so they start from
                    // every block at that height; those off this chain only store entries its lookups do not use.
                    try
                    {
                        Parallel.Invoke(
                            () => entry = BuildEntry(ancestor),
                            () => SumEntriesFromEveryBlockAt(nextNumber, downTo));
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _parallelBuilds);
                    }
                }
            }

            if (entry is null) return null;
            skipDifficulty += entry.Value.SkipDifficulty;
            number = GetSkipNumber(number);
            hash = entry.Value.SkipHash;
        }

        return (skipDifficulty, hash);
    }

    /// <summary>Counts a parallel build unless <see cref="MaxParallelBuilds"/> are running.</summary>
    /// <remarks>Each branch of a parallel build can split again, so without a limit a long build spawns tasks without bound.</remarks>
    private bool TryStartParallelBuild()
    {
        if (Interlocked.Increment(ref _parallelBuilds) <= MaxParallelBuilds) return true;

        Interlocked.Decrement(ref _parallelBuilds);
        return false;
    }

    private void SumEntriesFromEveryBlockAt(ulong number, ulong downTo)
    {
        if (chainLevelInfoRepository.LoadLevel(number) is not { } level) return;
        foreach (BlockInfo blockInfo in level.BlockInfos)
        {
            SumEntries(number, blockInfo.BlockHash.ValueHash256, downTo);
        }
    }

    private UInt256? GetLegacyTotalDifficulty(ulong number, in ValueHash256 hash)
    {
        if (chainLevelInfoRepository.LoadLevel(number) is not { } level) return null;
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
        store.PutSpan(key, value, WriteFlags.DisableWAL);
    }
}
