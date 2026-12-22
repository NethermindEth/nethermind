// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Blockchain.TotalDifficulty;

/// <summary>
/// Provides the anchors of <see cref="SkipList.IBlockInfoSkipList"/>: blocks whose total difficulty is set by the chain's rules
/// rather than summed from their ancestors.
/// </summary>
public interface ITotalDifficultyStrategy
{
    /// <summary>Returns the total difficulty the chain's rules give the block, or <see langword="null"/> when it is a sum over its ancestors.</summary>
    UInt256? GetTotalDifficulty(ulong number, in ValueHash256 hash, in UInt256 difficulty);

    /// <summary>Returns the highest number below <paramref name="number"/> whose block may be an anchor by its number alone.</summary>
    /// <remarks>A lookup lands on such a block instead of skipping over it, because the blocks below it may be missing or its total difficulty may not be a sum.</remarks>
    ulong? GetHighestAnchorNumberBelow(ulong number);

    /// <summary>Returns the lowest anchor above <paramref name="number"/> that is fixed by its hash, or <see langword="null"/> when there is none.</summary>
    /// <remarks>The total difficulty of the anchor's ancestors is its own less the difficulty of the blocks after them, so the
    /// anchor answers for the blocks below it whose own ancestors are missing.</remarks>
    (ulong Number, ValueHash256 Hash, UInt256 TotalDifficulty)? GetLowestAnchorAbove(ulong number);
}

/// <summary>Anchors genesis at its own difficulty and the configured sync pivot at its configured total difficulty.</summary>
public sealed class CumulativeTotalDifficultyStrategy(ISyncConfig syncConfig) : ITotalDifficultyStrategy
{
    public UInt256? GetTotalDifficulty(ulong number, in ValueHash256 hash, in UInt256 difficulty)
    {
        if (number == 0) return difficulty;
        return number == syncConfig.PivotNumber
               && syncConfig.PivotHash is { } pivotHash
               && new Hash256(pivotHash).ValueHash256 == hash
               && syncConfig.PivotTotalDifficultyParsed is { IsZero: false } pivotTotalDifficulty
            ? pivotTotalDifficulty
            : null;
    }

    public ulong? GetHighestAnchorNumberBelow(ulong number) =>
        number == 0 ? null
        : syncConfig.PivotNumber < number ? syncConfig.PivotNumber
        : 0;

    public (ulong Number, ValueHash256 Hash, UInt256 TotalDifficulty)? GetLowestAnchorAbove(ulong number) =>
        number < syncConfig.PivotNumber
        && syncConfig.PivotHash is { } pivotHash
        && syncConfig.PivotTotalDifficultyParsed is { IsZero: false } pivotTotalDifficulty
            ? (syncConfig.PivotNumber, new Hash256(pivotHash).ValueHash256, pivotTotalDifficulty)
            : null;
}

public sealed class ZeroTotalDifficultyStrategy : ITotalDifficultyStrategy
{
    public UInt256? GetTotalDifficulty(ulong number, in ValueHash256 hash, in UInt256 difficulty) => UInt256.Zero;

    public ulong? GetHighestAnchorNumberBelow(ulong number) => null;

    public (ulong Number, ValueHash256 Hash, UInt256 TotalDifficulty)? GetLowestAnchorAbove(ulong number) => null;
}

/// <summary>Anchors the block at <paramref name="fixesBlockNumber"/> at <paramref name="toTotalDifficulty"/>.</summary>
public sealed class FixedTotalDifficultyStrategy(
    ITotalDifficultyStrategy strategy,
    ulong fixesBlockNumber,
    UInt256 toTotalDifficulty
) : ITotalDifficultyStrategy
{
    public UInt256? GetTotalDifficulty(ulong number, in ValueHash256 hash, in UInt256 difficulty) =>
        number == fixesBlockNumber ? toTotalDifficulty : strategy.GetTotalDifficulty(number, hash, difficulty);

    public ulong? GetHighestAnchorNumberBelow(ulong number)
    {
        ulong? innerAnchorNumber = strategy.GetHighestAnchorNumberBelow(number);
        return fixesBlockNumber < number ? Math.Max(fixesBlockNumber, innerAnchorNumber ?? 0) : innerAnchorNumber;
    }

    /// <remarks>An anchor is not given across the fixed block, whose total difficulty is not a sum over its ancestors.</remarks>
    public (ulong Number, ValueHash256 Hash, UInt256 TotalDifficulty)? GetLowestAnchorAbove(ulong number) =>
        strategy.GetLowestAnchorAbove(number) is { } anchor && (fixesBlockNumber <= number || anchor.Number < fixesBlockNumber) ? anchor : null;
}
