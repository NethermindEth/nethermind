// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Historical;

/// <summary>Stores one blob per block number, for blocks at or below the sync pivot.</summary>
/// <remarks>
/// A block number has a single slot, so this cannot hold the blocks of a reorg. The block hash is stored with the blob
/// and checked by every lookup.
/// </remarks>
public interface IHistoricalBlobStore
{
    /// <summary>Starts writing the blob of a block, whatever is stored for its number.</summary>
    IHistoricalBlobWriter BeginWrite(ulong blockNumber);

    /// <summary>Starts writing the blob of a block if it belongs here.</summary>
    /// <returns>
    /// <see langword="false"/> when the block is above the sync pivot or another block is stored for its number. The caller then
    /// stores it elsewhere.
    /// </returns>
    bool TryBeginWrite(ulong blockNumber, in ValueHash256 blockHash, [NotNullWhen(true)] out IHistoricalBlobWriter? writer);

    /// <summary>Stores the blob of a block if it belongs here.</summary>
    /// <returns>The result of <see cref="TryBeginWrite"/>.</returns>
    bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> payload);

    /// <summary>The payload stored for the block, in memory that the caller disposes.</summary>
    /// <remarks>An empty payload reads as missing.</remarks>
    MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash);

    bool Contains(ulong blockNumber, in ValueHash256 blockHash);

    void Delete(ulong blockNumber, in ValueHash256 blockHash);

    /// <summary>Drops every blob in <c>[fromInclusive, toExclusive)</c>, whatever its block hash.</summary>
    void DeleteRange(ulong fromInclusive, ulong toExclusive);

    /// <summary>Makes the blobs committed so far durable, throwing on failure.</summary>
    void Flush();
}
