// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Consensus.ForkChoice;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Xdc;

/// <summary>Breaks the total difficulty ties of XDPoS, where every proposal at a height has the same total difficulty, by round.</summary>
internal sealed class XdcForkChoice(IForkChoice forkChoice, IBlockTree blockTree) : IForkChoice
{
    public bool ImprovesBestSuggested(BlockHeader header) =>
        forkChoice.ImprovesBestSuggested(header) || IsSameTdButPreferred(header, blockTree.BestSuggestedBody?.Header);

    public bool IsLighterThanBestSuggestedHeader(BlockHeader header) => forkChoice.IsLighterThanBestSuggestedHeader(header);

    private bool IsSameTdButPreferred(BlockHeader header, BlockHeader? current) =>
        header is XdcBlockHeader newBlock && current is XdcBlockHeader currentBlock &&
        IsSameTdButPreferred(newBlock, blockTree.GetTotalDifficulty(newBlock), currentBlock, blockTree.GetTotalDifficulty(currentBlock));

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
