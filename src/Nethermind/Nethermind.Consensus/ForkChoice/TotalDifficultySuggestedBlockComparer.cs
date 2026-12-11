// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Consensus.ForkChoice;

/// <summary>Chooses the block of the highest total difficulty until the terminal total difficulty, and follows the consensus client after it.</summary>
public sealed class TotalDifficultySuggestedBlockComparer(IBlockTree blockTree, IBlockInfoSkipList blockInfoSkipList, ISpecProvider specProvider) : ISuggestedBlockComparer
{
    public bool ImprovesBestSuggestedBody(BlockHeader header)
    {
        if (blockTree.BestSuggestedHeader is null) return true;

        Block? bestSuggestedBody = blockTree.BestSuggestedBody;
        UInt256? totalDifficulty = GetTotalDifficulty(header);
        bool reachedTtd = BlockExtensions.IsPostTTD(totalDifficulty, specProvider);
        bool isPostMerge = header.IsPoS();
        bool tdImproved = totalDifficulty > (GetTotalDifficulty(bestSuggestedBody?.Header) ?? 0);
        bool preMergeImprovementRequirementSatisfied = tdImproved && !reachedTtd;
        bool terminalBlockRequirementSatisfied = tdImproved && reachedTtd && header.IsTerminalBlock(totalDifficulty, specProvider) && !blockTree.Head.IsPoS();
        bool postMergeImprovementRequirementSatisfied = reachedTtd && (bestSuggestedBody?.Number ?? 0) <= header.Number && isPostMerge;

        return preMergeImprovementRequirementSatisfied || terminalBlockRequirementSatisfied || postMergeImprovementRequirementSatisfied;
    }

    public bool IsLighterThanBestSuggestedHeader(BlockHeader header)
    {
        UInt256? totalDifficulty = GetTotalDifficulty(header);
        return !BlockExtensions.IsPostTTD(totalDifficulty, specProvider) && totalDifficulty < GetTotalDifficulty(blockTree.BestSuggestedHeader);
    }

    private UInt256? GetTotalDifficulty(BlockHeader? header) => header is null ? null : blockInfoSkipList.GetTotalDifficulty(header);
}
