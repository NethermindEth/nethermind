// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.FlatFiles;

/// <summary>Stores one blob per block, and one per block number once the number is final.</summary>
/// <remarks>Writing a block that is stored does nothing, unless its blob is empty.</remarks>
public interface IFlatFileStore : IBlockKeyedStore
{
    /// <summary>Starts writing the blob of a block, whatever is stored for its number.</summary>
    IFlatFileWriter BeginWrite(ulong blockNumber);

    /// <summary>Whether <see cref="IBlockKeyedStore.TryWrite"/> stores what it is given.</summary>
    bool TakesWrites { get; }

    /// <summary>Forgets the other blocks at each block number whose canonical block is final and stored.</summary>
    /// <param name="upToInclusive">The highest final block number.</param>
    /// <param name="getCanonicalHash">The canonical hash at a block number, if it is known.</param>
    void DropForks(ulong upToInclusive, Func<ulong, ValueHash256?> getCanonicalHash);
}
