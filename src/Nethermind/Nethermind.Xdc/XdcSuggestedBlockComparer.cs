// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain.ForkChoice;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Xdc;

/// <summary>Breaks the total difficulty ties of XDPoS, where every proposal at a height has the same total difficulty, by round.</summary>
internal sealed class XdcSuggestedBlockComparer(ISuggestedBlockComparer suggestedBlockComparer, IBlockInfoSkipList blockInfoSkipList) : ISuggestedBlockComparer
{
    public bool ImprovesBestSuggestedBody(BlockHeader header, BlockHeader? bestSuggestedBody, BlockHeader? head) =>
        suggestedBlockComparer.ImprovesBestSuggestedBody(header, bestSuggestedBody, head) || IsSameTdButPreferred(header, bestSuggestedBody);

    public bool IsLighterThanBestSuggestedHeader(BlockHeader header, BlockHeader bestSuggestedHeader) =>
        suggestedBlockComparer.IsLighterThanBestSuggestedHeader(header, bestSuggestedHeader);

    private bool IsSameTdButPreferred(BlockHeader header, BlockHeader? current) =>
        header is XdcBlockHeader newBlock && current is XdcBlockHeader currentBlock &&
        IsSameTdButPreferred(newBlock, blockInfoSkipList.GetTotalDifficulty(newBlock), currentBlock, blockInfoSkipList.GetTotalDifficulty(currentBlock));

    internal static bool IsSameTdButPreferred(XdcBlockHeader newHeader, UInt256? newTotalDifficulty, XdcBlockHeader oldHeader, UInt256? oldTotalDifficulty)
    {
        if (newTotalDifficulty != oldTotalDifficulty)
            return false;

        ulong? newRound = newHeader.ExtraConsensusData?.BlockRound;
        ulong? oldRound = oldHeader.ExtraConsensusData?.BlockRound;
        if (newRound is null || oldRound is null)
            return false;

        return newRound != oldRound ? newRound > oldRound : newHeader.IsSelfMined;
    }
}
