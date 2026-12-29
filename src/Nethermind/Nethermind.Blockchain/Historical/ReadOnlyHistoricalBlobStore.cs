// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Historical;

/// <summary>Reads from another store and never changes it.</summary>
public sealed class ReadOnlyHistoricalBlobStore(IHistoricalBlobStore baseStore) : IHistoricalBlobStore
{
    public IHistoricalBlobWriter BeginWrite(ulong blockNumber) => throw new NotSupportedException();
    public void DropForks(ulong upToInclusive, Func<ulong, ValueHash256?> getCanonicalHash) { }

    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags) => false;

    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, out bool added)
    {
        added = false;
        return false;
    }

    public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash) => baseStore.Get(blockNumber, blockHash);
    public bool Contains(ulong blockNumber, in ValueHash256 blockHash) => baseStore.Contains(blockNumber, blockHash);
    public void Delete(ulong blockNumber, in ValueHash256 blockHash) { }
    public void DeleteRange(ulong fromInclusive, ulong toExclusive) { }
    public void Flush() { }
}
