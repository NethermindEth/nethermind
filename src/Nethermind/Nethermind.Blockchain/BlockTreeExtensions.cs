// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.Blockchain
{
    public static class BlockTreeExtensions
    {
        public static ReadOnlyBlockTree AsReadOnly(this IBlockTree blockTree) => new(blockTree);

        public static BlockHeader? GetProducedBlockParent(this IBlockTree blockTree, BlockHeader? parentHeader) => parentHeader ?? blockTree.Head?.Header;

        public static (bool isSyncing, ulong headNumber, ulong bestSuggested) IsSyncing(this IBlockTree blockTree, int maxDistanceForSynced = 0)
        {
            BlockHeader? bestSuggested = blockTree.FindBestSuggestedHeader();
            ulong bestSuggestedNumber = bestSuggested?.Number ?? 0;
            ulong headNumberOrZero = blockTree.Head?.Number ?? 0;
            bool isSyncing = bestSuggested is null || bestSuggestedNumber == 0 ||
                (bestSuggestedNumber > headNumberOrZero + (ulong)maxDistanceForSynced && !IsOnAbandonedBranch(blockTree, bestSuggested));

            return (isSyncing, headNumberOrZero, bestSuggestedNumber);
        }

        /// <summary>Whether the chain switched from the processed <paramref name="header"/> to another branch.</summary>
        /// <remarks>
        /// After an unclean stop the head can be behind blocks that are processed and still canonical. The node executes
        /// those again, so they do not count.
        /// </remarks>
        private static bool IsOnAbandonedBranch(IBlockTree blockTree, BlockHeader header) =>
            header.Hash is { } hash
            && blockTree.FindLevel(header.Number) is { } level
            && level.FindBlockInfo(hash) is { WasProcessed: true }
            && level.MainChainBlock?.BlockHash != hash;
    }
}
