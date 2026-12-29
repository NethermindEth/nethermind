// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Historical;

/// <summary>Takes no blob, so that a store using it keeps everything in its database.</summary>
public sealed class NullHistoricalBlobStore : IHistoricalBlobStore
{
    public static readonly NullHistoricalBlobStore Instance = new();

    private NullHistoricalBlobStore() { }

    public IHistoricalBlobWriter BeginWrite(ulong blockNumber) => throw new NotSupportedException();
    public void DropForks(ulong upToInclusive, Func<ulong, ValueHash256?> getCanonicalHash) { }

    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags) => false;

    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, out bool added)
    {
        added = false;
        return false;
    }

    public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash) => null;
    public bool Contains(ulong blockNumber, in ValueHash256 blockHash) => false;
    public void Delete(ulong blockNumber, in ValueHash256 blockHash) { }
    public void DeleteRange(ulong fromInclusive, ulong toExclusive) { }
    public void Flush() { }
}
