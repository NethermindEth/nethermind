// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.Blockchain.ForkChoice;

/// <summary>The consensus rule that chooses between competing blocks of the block tree.</summary>
public interface ISuggestedBlockComparer
{
    /// <summary>Tells whether the suggested <paramref name="header"/> improves on <paramref name="bestSuggestedBody"/>, so that it is processed.</summary>
    /// <param name="header">The suggested header.</param>
    /// <param name="bestSuggestedBody">The header of <see cref="IBlockTree.BestSuggestedBody"/>.</param>
    /// <param name="head">The header of <see cref="IBlockTree.Head"/>.</param>
    bool ImprovesBestSuggestedBody(BlockHeader header, BlockHeader? bestSuggestedBody, BlockHeader? head);

    /// <summary>Tells whether <paramref name="header"/> is lighter than <paramref name="bestSuggestedHeader"/>, so that it does not replace it.</summary>
    /// <param name="header">The suggested header.</param>
    /// <param name="bestSuggestedHeader">The header of <see cref="IBlockTree.BestSuggestedHeader"/>.</param>
    /// <remarks>
    /// <see cref="ImprovesBestSuggestedBody"/> compares with <see cref="IBlockTree.BestSuggestedBody"/>, which unprocessed
    /// suggestions never advance, so a lighter block would otherwise replace the header.
    /// </remarks>
    bool IsLighterThanBestSuggestedHeader(BlockHeader header, BlockHeader bestSuggestedHeader);
}
