// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.FlatFiles;

/// <summary>Stores one blob per block, and one per block number once the number is final.</summary>
/// <remarks>Writing a stored block again replaces its value, and does nothing when that is the same.</remarks>
public interface IFlatFileStore : IBlockKeyedStore
{
    /// <summary>Starts writing the blob of a block, whatever is stored for its number.</summary>
    IFlatFileWriter BeginWrite(ulong blockNumber);

    /// <summary>Whether <see cref="IBlockKeyedStore.TryWrite"/> stores what it is given.</summary>
    bool TakesWrites { get; }

    /// <summary>Durably drops every value in <c>[fromInclusive, toExclusive)</c>, whatever its block hash.</summary>
    /// <param name="syncDatabase">
    /// Makes the database writes so far durable. Called before values outside the range become durable with the deletion, as
    /// those may depend on such writes.
    /// </param>
    void DeleteRange(ulong fromInclusive, ulong toExclusive, Action syncDatabase);

    /// <summary>Forgets the other blocks at each block number whose canonical block is final and stored.</summary>
    /// <param name="upToInclusive">The highest final block number.</param>
    /// <param name="getCanonicalHash">The canonical hash at a block number, if it is known.</param>
    void DropForks(ulong upToInclusive, Func<ulong, ValueHash256?> getCanonicalHash);
}
