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
/// only makes block persistence store a node it could have left out. A hit compares the whole hash, so a node whose hash only
/// shares some bytes with a recorded one never gets its count; a count too low would leave out a node that cannot be rebuilt.
/// Each entry has a version, odd while it is written, so a read never pairs a hash with another entry's count.
/// </remarks>
public sealed class StorageBucketCounts(int tableLog2 = StorageBucketCounts.DefaultTableLog2)
{
    // 2^22 entries of 40 bytes, 160 MiB.
    internal const int DefaultTableLog2 = 22;

    private struct Entry
    {
        public ValueHash256 Hash;
        public int Slots;
        public int Version;
    }

    private readonly Entry[] _entries = new Entry[1 << tableLog2];

    internal void Record(in ValueHash256 hash, int slots)
    {
        ref Entry entry = ref _entries[Index(hash)];
        int version = Volatile.Read(ref entry.Version);
        // Another thread is writing the entry; the count is dropped, which only reads as unknown later.
        if ((version & 1) != 0 || Interlocked.CompareExchange(ref entry.Version, version + 1, version) != version) return;

        entry.Hash = hash;
        entry.Slots = Math.Min(slots, byte.MaxValue);
        Volatile.Write(ref entry.Version, version + 2);
    }

    /// <returns>Whether a count of the node with <paramref name="hash"/> is recorded.</returns>
    internal bool TryGet(in ValueHash256 hash, out int slots)
    {
        ref Entry entry = ref _entries[Index(hash)];
        int version = Volatile.Read(ref entry.Version);
        ValueHash256 recorded = entry.Hash;
        slots = entry.Slots;
        Interlocked.MemoryBarrier();
        // Version 0 is an entry never written; an odd or changed version is one being written.
        return version != 0 && (version & 1) == 0 && Volatile.Read(ref entry.Version) == version && recorded == hash;
    }

    private int Index(in ValueHash256 hash) => (int)(BinaryPrimitives.ReadUInt64LittleEndian(hash.Bytes[8..]) & (ulong)(_entries.Length - 1));
}
