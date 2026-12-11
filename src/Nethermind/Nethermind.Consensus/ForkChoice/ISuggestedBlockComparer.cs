// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;

namespace Nethermind.Consensus.ForkChoice;

/// <summary>The consensus rule that chooses between competing blocks of the block tree.</summary>
public interface ISuggestedBlockComparer
{
    /// <summary>Tells whether the suggested <paramref name="header"/> improves on <see cref="IBlockTree.BestSuggestedBody"/>, so that it is processed.</summary>
    bool ImprovesBestSuggestedBody(BlockHeader header);

    /// <summary>Tells whether <paramref name="header"/> is lighter than <see cref="IBlockTree.BestSuggestedHeader"/>, so that it does not replace it.</summary>
    /// <remarks>
    /// <see cref="ImprovesBestSuggestedBody"/> compares with <see cref="IBlockTree.BestSuggestedBody"/>, which unprocessed
    /// suggestions never advance, so a lighter block would otherwise replace the header.
    /// </remarks>
    bool IsLighterThanBestSuggestedHeader(BlockHeader header);
}
