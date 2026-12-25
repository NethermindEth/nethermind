// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Historical;

/// <summary>Stores one value per block, keyed by its number and hash.</summary>
public interface IBlockKeyedStore
{
    /// <summary>The value stored for the block, in memory that the caller disposes.</summary>
    /// <remarks>An empty value reads as missing.</remarks>
    MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash);

    bool Contains(ulong blockNumber, in ValueHash256 blockHash);

    /// <summary>Stores the value of a block if it belongs here.</summary>
    /// <returns><see langword="false"/> when the block belongs elsewhere, so the caller stores it there.</returns>
    bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags);

    void Delete(ulong blockNumber, in ValueHash256 blockHash);

    /// <summary>Drops every value in <c>[fromInclusive, toExclusive)</c>, whatever its block hash.</summary>
    void DeleteRange(ulong fromInclusive, ulong toExclusive);

    /// <summary>Makes the values written so far durable, throwing on failure.</summary>
    void Flush();
}
