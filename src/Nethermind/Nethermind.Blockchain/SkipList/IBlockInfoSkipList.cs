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

    /// <summary>Builds and stores the entries of <paramref name="headers"/>, consecutive blocks in ascending order.</summary>
    void BuildEntries(IReadOnlyList<BlockHeader> headers);
}
