// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Blockchain.SkipList;

/// <summary>Per-block skip entries that link each block to its parent and skip ancestor, and sum difficulty between them.</summary>
public interface IBlockInfoSkipList
{
    /// <summary>Returns the total difficulty of the block <paramref name="number"/> with <paramref name="hash"/>, or <see langword="null"/> when an ancestor it needs is not stored.</summary>
    UInt256? GetTotalDifficulty(ulong number, in ValueHash256 hash);

    /// <summary>Returns the total difficulty of <paramref name="header"/>, stored or not, or <see langword="null"/> when it is not known.</summary>
    /// <remarks>
    /// Zero on chains whose total difficulty is always zero. Otherwise the header's own anchor from
    /// <see cref="TotalDifficulty.ITotalDifficultyStrategy"/>, else its parent's total difficulty plus its difficulty, so a
    /// header that is not stored yet, as one being produced, suggested or validated, needs no read of its own. Last, the
    /// block itself, whose total difficulty an earlier version may have stored without its parent. Totals are cached by
    /// hash, so each header of a batch that is not stored yet, as a downloaded one, sums from the one before it.
    /// </remarks>
    UInt256? GetTotalDifficulty(BlockHeader header);

    /// <summary>Builds and stores the entries of <paramref name="headers"/>, a chain in ascending order, that need no other header.</summary>
    /// <remarks>An entry whose skip ancestor is below the parent of the first header is skipped, to be built by a later lookup.</remarks>
    /// <exception cref="System.ArgumentException">A header is not the child of the header before it.</exception>
    void BuildPartialEntries(IReadOnlyList<BlockHeader> headers);

    /// <summary>Builds and stores the entry of <paramref name="header"/>, building the missing entries it sums.</summary>
    /// <returns>Whether the entry is built: <see langword="false"/> when a header it needs is not stored.</returns>
    bool BuildEntry(BlockHeader header);
}
