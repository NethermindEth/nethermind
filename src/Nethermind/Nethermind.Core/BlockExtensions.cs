// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Core;

public static class BlockExtensions
{
    public static bool IsPoS(this Block? block) => block?.Header.IsPoS() == true;

    public static bool IsPoS(this BlockHeader? blockHeader) => blockHeader is not null && !blockHeader.IsGenesis && (blockHeader.IsPostMerge || blockHeader.Difficulty == 0);

    public static bool IsPostTTD(UInt256? totalDifficulty, ISpecProvider specProvider) => specProvider.TerminalTotalDifficulty is not null && totalDifficulty >= specProvider.TerminalTotalDifficulty;

    /// <summary>
    /// Terminal PoW block: A PoW block that satisfies the following conditions pow_block.total_difficulty >= TERMINAL_TOTAL_DIFFICULTY and pow_block.parent_block.total_difficulty &lt; TERMINAL_TOTAL_DIFFICULTY
    /// </summary>
    /// <param name="header"></param>
    /// <param name="totalDifficulty">The total difficulty of <paramref name="header"/>.</param>
    /// <param name="specProvider"></param>
    /// <returns></returns>
    /// <remarks>
    /// <seealso cref="https://github.com/ethereum/EIPs/blob/d896145678bd65d3eafd8749690c1b5228875c39/EIPS/eip-3675.md#specification"/>
    /// </remarks>
    public static bool IsTerminalBlock(this BlockHeader header, UInt256? totalDifficulty, ISpecProvider specProvider)
    {
        bool ParentBeforeTTD()
        {
            UInt256? parentTotalDifficulty = totalDifficulty >= header.Difficulty ? totalDifficulty - header.Difficulty : 0;
            return parentTotalDifficulty < specProvider.TerminalTotalDifficulty;
        }

        // block is post TTD AND
        //   parent is PreTTD OR parent is Genesis
        return IsPostTTD(totalDifficulty, specProvider) && (header.IsGenesis || header.Difficulty != 0 && ParentBeforeTTD());
    }

    public static int GetTransactionIndex(this Block block, in ValueHash256 txHash)
    {
        Transaction[] blockTransactions = block.Transactions;
        for (int index = 0; index < blockTransactions.Length; index++)
        {
            if (blockTransactions[index].Hash == txHash)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>
    /// Disposes the AccountChanges ArrayPoolList if present, returning the pooled array.
    /// This should be called when the block is no longer needed to prevent memory leaks.
    /// </summary>
    public static void DisposeAccountChanges(this Block block)
    {
        block.AccountChanges?.Dispose();
        block.AccountChanges = null;
    }
}
