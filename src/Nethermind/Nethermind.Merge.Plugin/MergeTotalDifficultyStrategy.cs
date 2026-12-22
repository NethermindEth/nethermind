// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.TotalDifficulty;
using Nethermind.Consensus;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Merge.Plugin;

/// <summary>Anchors every proof-of-stake block at <see cref="IPoSSwitcher.FinalTotalDifficulty"/>, when the configuration gives it.</summary>
/// <remarks>
/// A proof-of-stake block has zero difficulty, so its total difficulty is the terminal block's. Anchoring it lets beacon
/// sync and post-merge lookups answer without building entries. The final total difficulty is read from the
/// configuration as <see cref="PoSSwitcher"/> reads it, not from the switcher, which looks up the head's total difficulty
/// while it starts.
/// </remarks>
public sealed class MergeTotalDifficultyStrategy(
    ITotalDifficultyStrategy strategy,
    IMergeConfig mergeConfig,
    ISyncConfig syncConfig,
    ChainSpec chainSpec,
    ISpecProvider specProvider) : ITotalDifficultyStrategy
{
    private readonly UInt256? _finalTotalDifficulty = PoSSwitcher.GetFinalTotalDifficulty(
        mergeConfig, syncConfig, chainSpec, mergeConfig.TerminalTotalDifficultyParsed ?? specProvider.TerminalTotalDifficulty);

    public UInt256? GetTotalDifficulty(ulong number, in ValueHash256 hash, in UInt256 difficulty) =>
        number != 0 && difficulty.IsZero && _finalTotalDifficulty is { } finalTotalDifficulty
            ? finalTotalDifficulty
            : strategy.GetTotalDifficulty(number, hash, difficulty);

    public ulong? GetHighestAnchorNumberBelow(ulong number) => strategy.GetHighestAnchorNumberBelow(number);

    public (ulong Number, ValueHash256 Hash, UInt256 TotalDifficulty)? GetLowestAnchorAbove(ulong number) => strategy.GetLowestAnchorAbove(number);
}
