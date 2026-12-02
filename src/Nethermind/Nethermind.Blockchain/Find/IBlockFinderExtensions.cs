// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Find
{
    // ReSharper disable once InconsistentNaming
    public static class IBlockFinderExtensions
    {
        public static BlockHeader? FindParentHeader(
            this IBlockFinder finder, BlockHeader header, BlockTreeLookupOptions options) =>
            finder.FindHeader(header.ParentHash, options, blockNumber: header.Number - 1);

        public static Block? FindParent(this IBlockFinder finder, Block block, BlockTreeLookupOptions options)
        {
            if (block.Header.ParentHash is null)
            {
                throw new InvalidOperationException(
                    $"Cannot find parent when parent hash is null on block with hash {block.Hash}.");
            }

            return finder.FindBlock(block.Header.ParentHash, options, blockNumber: block.Header.Number - 1);
        }

        public static Block? FindParent(this IBlockFinder finder, BlockHeader blockHeader, BlockTreeLookupOptions options)
        {
            if (blockHeader.ParentHash is null)
            {
                throw new InvalidOperationException(
                    $"Cannot find parent when parent hash is null on block with hash {blockHeader.Hash}.");
            }

            return finder.FindBlock(blockHeader.ParentHash, options, blockNumber: blockHeader.Number - 1);
        }

        /// <summary>
        /// Returns the total difficulty of <paramref name="header"/> recorded in the block tree, or else its parent's
        /// recorded total difficulty plus its own difficulty; <c>null</c> when neither is known.
        /// </summary>
        /// <remarks>A recorded zero counts as unknown: headers can be stored before their total difficulty is known.</remarks>
        public static UInt256? GetTotalDifficulty(this IBlockFinder finder, BlockHeader header)
        {
            if (header.IsGenesis) return header.Difficulty;
            if (header.Hash is not null && finder.GetInfo(header.Number, header.Hash).Info?.TotalDifficulty is { IsZero: false } totalDifficulty) return totalDifficulty;
            return header.ParentHash is not null && finder.GetInfo(header.Number - 1, header.ParentHash).Info?.TotalDifficulty is { IsZero: false } parentTotalDifficulty
                ? parentTotalDifficulty + header.Difficulty
                : null;
        }

        public static Block? RetrieveHeadBlock(this IBlockFinder finder)
        {
            Hash256? headHash = finder.Head?.Hash;
            return headHash is null ? null : finder.FindBlock(headHash, BlockTreeLookupOptions.None);
        }
    }
}
