// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.SkipList;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Blockchain.ForkChoice;

/// <summary>Chooses the block of the highest total difficulty until the terminal total difficulty, and follows the consensus client after it.</summary>
public sealed class TotalDifficultySuggestedBlockComparer(IBlockInfoSkipList blockInfoSkipList, ISpecProvider specProvider) : ISuggestedBlockComparer
{
    public bool ImprovesBestSuggestedBody(BlockHeader header, BlockHeader? bestSuggestedBody, BlockHeader? head)
    {
        UInt256? totalDifficulty = GetTotalDifficulty(header);
        bool reachedTtd = BlockExtensions.IsPostTTD(totalDifficulty, specProvider);
        bool isPostMerge = header.IsPoS();
        bool tdImproved = totalDifficulty > (GetTotalDifficulty(bestSuggestedBody) ?? 0);
        bool preMergeImprovementRequirementSatisfied = tdImproved && !reachedTtd;
        bool terminalBlockRequirementSatisfied = tdImproved && reachedTtd && header.IsTerminalBlock(totalDifficulty, specProvider) && !head.IsPoS();
        bool postMergeImprovementRequirementSatisfied = reachedTtd && (bestSuggestedBody?.Number ?? 0) <= header.Number && isPostMerge;

        return preMergeImprovementRequirementSatisfied || terminalBlockRequirementSatisfied || postMergeImprovementRequirementSatisfied;
    }

    public bool IsLighterThanBestSuggestedHeader(BlockHeader header, BlockHeader bestSuggestedHeader)
    {
        UInt256? totalDifficulty = GetTotalDifficulty(header);
        return !BlockExtensions.IsPostTTD(totalDifficulty, specProvider) && totalDifficulty < GetTotalDifficulty(bestSuggestedHeader);
    }

    private UInt256? GetTotalDifficulty(BlockHeader? header) => header is null ? null : blockInfoSkipList.GetTotalDifficulty(header);
}
