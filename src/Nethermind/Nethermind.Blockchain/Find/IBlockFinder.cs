// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Find
{
    public interface IBlockFinder
    {
        Hash256? HeadHash { get; }

        Hash256? GenesisHash { get; }

        Hash256? PendingHash { get; }

        Hash256? FinalizedHash { get; }

        Hash256? SafeHash { get; }

        Block? Head { get; }

        Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null);

        Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options);

        bool HasBlock(ulong blockNumber, Hash256 blockHash);

        /// <summary>Gets the stored block metadata and chain level, if available.</summary>
        (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash);

        /// <summary>
        /// Returns the total difficulty of <paramref name="header"/> recorded in the block tree, or else its parent's
        /// recorded total difficulty plus its own difficulty; <c>null</c> when neither is known.
        /// </summary>
        /// <remarks>
        /// A recorded zero counts as unknown, as headers can be stored before their total difficulty is known, except
        /// at the genesis and on chains whose total difficulty is always zero.
        /// </remarks>
        UInt256? GetTotalDifficulty(BlockHeader header);

        /// Find a header. blockNumber is optional, but specifying it can improve performance.
        BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null);

        BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options);

        /// <summary>
        /// Finds the canonical header at <paramref name="blockNumber"/> if <paramref name="bloomMatches"/> accepts its
        /// logs bloom, which is empty for a zero-length (EIP-7668) bloom.
        /// </summary>
        /// <param name="blockNumber">The number of the block.</param>
        /// <param name="bloomMatches">Tells whether the bloom is a match.</param>
        /// <param name="found">Whether a canonical header is stored at <paramref name="blockNumber"/>, whether or not its bloom is a match.</param>
        /// <remarks>The bloom may be tested on the stored encoding, so a header it rejects need not be decoded.</remarks>
        BlockHeader? FindCanonicalHeaderIfBloomMatches(ulong blockNumber, Func<ReadOnlySpan<byte>, bool> bloomMatches, out bool found)
        {
            BlockHeader? header = FindHeader(blockNumber, BlockTreeLookupOptions.RequireCanonical);
            found = header is not null;
            return found && bloomMatches(header!.Bloom!.Bytes) ? header : null;
        }

        /// <summary>
        /// Finds the canonical headers of consecutive blocks from <paramref name="firstBlockNumber"/>, one per element of
        /// <paramref name="headers"/>, as <see cref="FindCanonicalHeaderIfBloomMatches"/> does each one.
        /// </summary>
        /// <param name="firstBlockNumber">The number of the first block.</param>
        /// <param name="bloomMatches">Tells whether a bloom is a match.</param>
        /// <param name="headers">Receives each header whose bloom is a match, else <see langword="null"/>.</param>
        /// <param name="found">Receives whether a canonical header is stored at each number, whether or not its bloom is a match.</param>
        /// <remarks>
        /// Defaults to <see cref="FindCanonicalHeadersIfBloomMatches(ReadOnlyMemory{ulong}, Func{ReadOnlySpan{byte}, bool}, Memory{BlockHeader}, Memory{bool})"/>
        /// so an implementation can read the levels and the headers in batches by overriding that overload.
        /// </remarks>
        void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found) =>
            FindConsecutiveCanonicalHeadersIfBloomMatches(this, firstBlockNumber, bloomMatches, headers, found);

        /// <summary>
        /// Finds the canonical headers of <paramref name="blockNumbers"/>, one per element, as
        /// <see cref="FindCanonicalHeaderIfBloomMatches"/> does each one.
        /// </summary>
        /// <param name="blockNumbers">The numbers of the blocks.</param>
        /// <param name="bloomMatches">Tells whether a bloom is a match.</param>
        /// <param name="headers">Receives each header whose bloom is a match, else <see langword="null"/>.</param>
        /// <param name="found">Receives whether a canonical header is stored at each number, whether or not its bloom is a match.</param>
        /// <remarks>An implementation can read the levels and the headers in batches.</remarks>
        void FindCanonicalHeadersIfBloomMatches(ReadOnlyMemory<ulong> blockNumbers, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found)
        {
            ReadOnlySpan<ulong> numbers = blockNumbers.Span;
            Span<BlockHeader?> headerSpan = headers.Span;
            Span<bool> foundSpan = found.Span;
            ArgumentOutOfRangeException.ThrowIfNotEqual(headerSpan.Length, numbers.Length);
            ArgumentOutOfRangeException.ThrowIfNotEqual(foundSpan.Length, numbers.Length);

            for (int i = 0; i < numbers.Length; i++)
            {
                headerSpan[i] = FindCanonicalHeaderIfBloomMatches(numbers[i], bloomMatches, out foundSpan[i]);
            }
        }

        internal static void FindConsecutiveCanonicalHeadersIfBloomMatches(
            IBlockFinder finder,
            ulong firstBlockNumber,
            Func<ReadOnlySpan<byte>, bool> bloomMatches,
            Memory<BlockHeader?> headers,
            Memory<bool> found)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(found.Length, headers.Length);

            using ArrayPoolSpan<ulong> blockNumbers = new(headers.Length);
            Span<ulong> numbers = blockNumbers;
            for (int i = 0; i < numbers.Length; i++)
            {
                numbers[i] = firstBlockNumber + (ulong)i;
            }

            finder.FindCanonicalHeadersIfBloomMatches(blockNumbers.AsReadOnlyMemory(), bloomMatches, headers, found);
        }

        Hash256? FindBlockHash(ulong blockNumber);

        /// <summary>
        /// Checks if the block is currently in the canonical chain
        /// </summary>
        /// <param name="blockHeader">Block header to check</param>
        /// <returns><value>True</value> if part of the canonical chain, otherwise <value>False</value></returns>
        bool IsMainChain(BlockHeader blockHeader);

        /// <summary>
        /// Checks if the block is currently in the canonical chain
        /// </summary>
        /// <param name="blockHash">Hash of the block to check</param>
        /// <param name="throwOnMissingHash">If should throw <exception cref="InvalidOperationException" /> when hash is not found</param>
        /// <returns><value>True</value> if part of the canonical chain, otherwise <value>False</value></returns>
        bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true);

        /// <summary>
        /// Sentinel returned by <see cref="CanonicalChainVersion"/> while a canonical mutation is momentarily in flight,
        /// distinguishing an active write from an unsupported implementation (<c>-1</c>).
        /// </summary>
        const long InFlightCanonicalMutationVersion = -2;

        /// <summary>
        /// Monotonic version bumped around any committed replacement or removal of canonical chain levels,
        /// <see cref="InFlightCanonicalMutationVersion"/> while such a mutation is in flight, or <c>-1</c> when the
        /// finder does not track canonical chain changes. Forward head extensions leave it unchanged.
        /// </summary>
        long CanonicalChainVersion => -1;

        /// <summary>
        /// Returns <see langword="true"/> when every canonical mutation between <paramref name="fromVersion"/> and
        /// <paramref name="toVersion"/> occurred strictly above <paramref name="maxBlockNumber"/>, leaving canonical
        /// membership at or below <paramref name="maxBlockNumber"/> untouched.
        /// </summary>
        bool IsCanonicalUnchangedThrough(long fromVersion, long toVersion, ulong maxBlockNumber) =>
            fromVersion >= 0 && fromVersion == toVersion;

        public Block? FindBlock(Hash256 blockHash, ulong? blockNumber = null) => FindBlock(blockHash, BlockTreeLookupOptions.None, blockNumber);

        public Block? FindBlock(ulong blockNumber) => FindBlock(blockNumber, BlockTreeLookupOptions.RequireCanonical);

        public Block? FindGenesisBlock() => GenesisHash is null ? null : FindBlock(GenesisHash, BlockTreeLookupOptions.RequireCanonical);

        public Block? FindHeadBlock() => Head;

        /// <summary>Finds the lowest block this node serves, which the <c>earliest</c> block tag resolves to.</summary>
        public Block? FindEarliestBlock() => EarliestBlockNumber switch
        {
            0 => FindGenesisBlock(),
            var number => FindBlock(number, BlockTreeLookupOptions.RequireCanonical)
        };

        public Block? FindLatestBlock() => FindHeadBlock();

        public Block? FindPendingBlock() => PendingHash is null ? null : FindBlock(PendingHash, BlockTreeLookupOptions.None);

        public Block? FindFinalizedBlock() => FinalizedHash is null ? null : FindBlock(FinalizedHash, BlockTreeLookupOptions.None);

        public Block? FindSafeBlock() => SafeHash is null ? null : FindBlock(SafeHash, BlockTreeLookupOptions.None);

        public BlockHeader? FindHeader(Hash256 blockHash, ulong? blockNumber = null) => FindHeader(blockHash, BlockTreeLookupOptions.None, blockNumber: blockNumber);

        public BlockHeader? FindHeader(ulong blockNumber) => FindHeader(blockNumber, BlockTreeLookupOptions.RequireCanonical);

        public BlockHeader FindGenesisHeader() => (GenesisHash is null ? null : FindHeader(GenesisHash, BlockTreeLookupOptions.RequireCanonical)) ?? throw new Exception("Genesis header could not be found");

        /// <summary>Finds the header of <see cref="FindEarliestBlock"/>, or <c>null</c> while it is not stored yet.</summary>
        public BlockHeader? FindEarliestHeader() => EarliestBlockNumber switch
        {
            0 => FindGenesisHeader(),
            var number => FindHeader(number, BlockTreeLookupOptions.RequireCanonical)
        };

        /// <remarks>The served floor is clamped to at least 1 because genesis is never synced, so a floor of 1 means no history is pruned.</remarks>
        private ulong EarliestBlockNumber => LowestServedBlock is > 1 and var lowest ? lowest : 0;

        public BlockHeader? FindLatestHeader() => Head?.Header;

        public BlockHeader? FindPendingHeader() => PendingHash is null ? null : FindHeader(PendingHash, BlockTreeLookupOptions.None);

        public BlockHeader? FindFinalizedHeader() => FinalizedHash is null ? null : FindHeader(FinalizedHash, BlockTreeLookupOptions.None);

        public BlockHeader? FindSafeHeader() => SafeHash is null ? null : FindHeader(SafeHash, BlockTreeLookupOptions.None);

        BlockHeader? FindBestSuggestedHeader();

        public Block? FindBlock(BlockParameter? blockParameter, bool headLimit = false)
        {
            if (blockParameter is null)
            {
                return FindLatestBlock();
            }

            return blockParameter.Type switch
            {
                BlockParameterType.Pending => FindPendingBlock(),
                BlockParameterType.Latest => FindLatestBlock(),
                BlockParameterType.Earliest => FindEarliestBlock(),
                BlockParameterType.Finalized => FindFinalizedBlock(),
                BlockParameterType.Safe => FindSafeBlock(),
                BlockParameterType.BlockNumber => headLimit && blockParameter.BlockNumber!.Value >= Head?.Number
                    ? FindLatestBlock()
                    : FindBlock(blockParameter.BlockNumber!.Value,
                        blockParameter.RequireCanonical
                            ? BlockTreeLookupOptions.RequireCanonical
                            : BlockTreeLookupOptions.None),
                // Head is read once, so a head change cannot answer for another block.
                BlockParameterType.BlockHash => Head is { } head && head.Hash == blockParameter.BlockHash
                    ? head
                    : FindBlock(blockParameter.BlockHash!, blockParameter.RequireCanonical
                        ? BlockTreeLookupOptions.RequireCanonical
                        : BlockTreeLookupOptions.None),
                _ => throw new ArgumentException($"{nameof(BlockParameterType)} not supported: {blockParameter.Type}")
            };
        }

        public BlockHeader? FindHeader(BlockParameter? blockParameter, bool headLimit = false)
        {
            if (blockParameter is null)
            {
                return FindLatestHeader();
            }

            return blockParameter.Type switch
            {
                BlockParameterType.Pending => FindPendingHeader(),
                BlockParameterType.Latest => FindLatestHeader(),
                BlockParameterType.Earliest => FindEarliestHeader(),
                BlockParameterType.Finalized => FindFinalizedHeader(),
                BlockParameterType.Safe => FindSafeHeader(),
                BlockParameterType.BlockNumber => headLimit && blockParameter.BlockNumber!.Value >= Head?.Number
                    ? FindLatestHeader()
                    : FindHeader(blockParameter.BlockNumber!.Value,
                        blockParameter.RequireCanonical
                            ? BlockTreeLookupOptions.RequireCanonical
                            : BlockTreeLookupOptions.None),
                BlockParameterType.BlockHash => FindHeader(blockParameter.BlockHash!,
                    blockParameter.RequireCanonical
                        ? BlockTreeLookupOptions.RequireCanonical
                        : BlockTreeLookupOptions.None),
                _ => throw new ArgumentException($"{nameof(BlockParameterType)} not supported: {blockParameter.Type}")
            };
        }

        public ulong GetLowestBlock();

        /// <summary>The oldest block this node can actually serve - the published boundary floored by the
        /// download frontier while a backfill is still descending. What eth/69 advertises as earliest.</summary>
        public ulong LowestServedBlock => GetLowestBlock();
    }
}
