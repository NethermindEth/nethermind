// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.State.Repositories;

namespace Nethermind.Era1;

public static class TotalDifficultyCheckpoint
{
    /// <summary>Stores the total difficulty an archive records for a stored pre-merge block whose total difficulty cannot be computed.</summary>
    /// <remarks>
    /// Without it, a range imported without its ancestors has no total difficulty, so it cannot be exported again. It is
    /// kept in the block's chain level entry, which the block info skip list reads as a total difficulty bound to the hash.
    /// </remarks>
    public static void StoreIfUnknown(IBlockTree blockTree, IChainLevelInfoRepository chainLevelInfoRepository, BlockHeader header, UInt256? totalDifficulty)
    {
        if (totalDifficulty is null || header.IsPostMerge || blockTree.GetTotalDifficulty(header) is not null
            || chainLevelInfoRepository.LoadLevel(header.Number) is not { } level)
            return;

        foreach (BlockInfo blockInfo in level.BlockInfos)
        {
            if (blockInfo.BlockHash == header.Hash)
            {
                blockInfo.TotalDifficulty = totalDifficulty.Value;
                chainLevelInfoRepository.PersistLevel(header.Number, level);
                return;
            }
        }
    }
}
