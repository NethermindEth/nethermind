// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Historical;

/// <summary>Stores one blob per block, and one per block number once the number is final.</summary>
/// <remarks>Writing a block that is stored does nothing, unless its blob is empty.</remarks>
public interface IHistoricalBlobStore : IBlockKeyedStore
{
    /// <summary>Starts writing the blob of a block, whatever is stored for its number.</summary>
    IHistoricalBlobWriter BeginWrite(ulong blockNumber);

    /// <summary>As <see cref="IBlockKeyedStore.TryWrite"/>, also telling whether the block was not stored before.</summary>
    /// <param name="added">Whether this call stored the value, rather than finding the block stored.</param>
    bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, out bool added);

    /// <summary>Forgets the other blocks at each block number whose canonical block is final and stored.</summary>
    /// <param name="upToInclusive">The highest final block number.</param>
    /// <param name="getCanonicalHash">The canonical hash at a block number, if it is known.</param>
    void DropForks(ulong upToInclusive, Func<ulong, ValueHash256?> getCanonicalHash);
}
