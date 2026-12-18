// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Threading;
using Nethermind.Core.Crypto;

namespace Nethermind.State.Flat.Persistence;

/// <summary>The slot counts of storage trie nodes, up to one past the bucket size, by node hash.</summary>
/// <remarks>
/// The slots under a node are the leaves of its subtree, which its hash fixes, so a count recorded once holds for every node
/// with that hash, at any path and in any state. It is lossy: a colliding insert evicts, and a miss reads as unknown, which
/// only makes block persistence store a node it could have left out. A hit needs 56 bits of the hash to match, so a wrong hit
/// is about one in 2^56.
/// </remarks>
public sealed class StorageBucketCounts(int tableLog2 = StorageBucketCounts.DefaultTableLog2)
{
    // 2^22 entries, 32 MiB.
    internal const int DefaultTableLog2 = 22;

    private readonly ulong[] _entries = new ulong[1 << tableLog2];

    internal void Record(in ValueHash256 hash, int slots)
    {
        (int index, ulong tag) = Locate(hash);
        Volatile.Write(ref _entries[index], (tag << 8) | (byte)Math.Min(slots, byte.MaxValue));
    }

    /// <returns>Whether a count of the node with <paramref name="hash"/> is recorded.</returns>
    internal bool TryGet(in ValueHash256 hash, out int slots)
    {
        (int index, ulong tag) = Locate(hash);
        ulong entry = Volatile.Read(ref _entries[index]);
        slots = (int)(entry & 0xFF);
        return entry >> 8 == tag;
    }

    private (int Index, ulong Tag) Locate(in ValueHash256 hash)
    {
        ReadOnlySpan<byte> bytes = hash.Bytes;
        int index = (int)(BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]) & (ulong)(_entries.Length - 1));
        // A zero entry never matches, as a tag is never zero.
        return (index, (BinaryPrimitives.ReadUInt64LittleEndian(bytes) >> 8) | 1);
    }
}
