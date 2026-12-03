// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.TotalDifficulty;
using Nethermind.Consensus;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Merge.Plugin;

/// <summary>Anchors every proof-of-stake block at <see cref="IPoSSwitcher.FinalTotalDifficulty"/>, once it is known.</summary>
/// <remarks>
/// A proof-of-stake block has zero difficulty, so its total difficulty is the terminal block's. Anchoring it lets beacon
/// sync and post-merge lookups answer without building entries. <paramref name="poSSwitcher"/> is lazy because it
/// depends on the block tree, which depends on this strategy.
/// </remarks>
public sealed class MergeTotalDifficultyStrategy(ITotalDifficultyStrategy strategy, Lazy<IPoSSwitcher> poSSwitcher) : ITotalDifficultyStrategy
{
    public UInt256? GetTotalDifficulty(ulong number, in ValueHash256 hash, in UInt256 difficulty) =>
        number != 0 && difficulty.IsZero && poSSwitcher.Value.FinalTotalDifficulty is { } finalTotalDifficulty
            ? finalTotalDifficulty
            : strategy.GetTotalDifficulty(number, hash, difficulty);

    public ulong? GetHighestAnchorNumberBelow(ulong number) => strategy.GetHighestAnchorNumberBelow(number);
}
