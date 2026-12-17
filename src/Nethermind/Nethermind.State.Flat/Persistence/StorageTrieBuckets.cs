// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Rebuilds the storage trie nodes a <see cref="FlatTrieLayout"/> leaves out of the trie columns: every node whose subtree
/// holds at most <see cref="MaxSlots"/> slots, a bucket, is rebuilt from one range read of flat storage under its path.
/// </summary>
/// <remarks>
/// A bucket's slots are exactly the flat slots whose hashed keys start with the node's path, so the mini trie built from
/// them is the node's subtree. A read with an expected hash accepts the rebuilt node only when it hashes to it. The last
/// bucket a thread read is kept, so the nodes below a bucket root are rebuilt without another seek. A bucket of one slot
/// is a leaf, so a layout that elides only leaves uses a <see cref="MaxSlots"/> of 1.
/// <para>
/// Only snap sync and the layout conversion leave buckets out. Block persistence writes the storage nodes of its blocks
/// in full, leaves aside, as telling a bucket there takes a range read per written node; a stored node is used as it is.
/// </para>
/// </remarks>
public sealed class StorageTrieBuckets
{
    /// <summary>Longest RLP of a storage trie node: a branch of sixteen hashes.</summary>
    internal const int MaxNodeLength = 1024;

    private const int KeyNibbles = 64;

    private static long _nextReaderId;

    [ThreadStatic] private static Bucket? _lastBucket;

    /// <param name="maxSlots">The most slots of a bucket, from 1, which elides only leaves, to <see cref="FlatTrieLayout.MaxStorageTrieBucketSize"/>.</param>
    public StorageTrieBuckets(int maxSlots)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSlots, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxSlots, FlatTrieLayout.MaxStorageTrieBucketSize);
        MaxSlots = maxSlots;
    }

    /// <summary>The most slots under a storage trie node that is rebuilt from flat storage.</summary>
    public int MaxSlots { get; }

    internal static long NextReaderId() => Interlocked.Increment(ref _nextReaderId);

    /// <summary>A flat slot: its hashed key and its value's minimal big-endian bytes.</summary>
    internal struct Slot
    {
        public ValueHash256 Key;
        public ValueHash256 Value;
        public byte Length;
    }

    /// <summary>The slots of the last bucket root a thread rebuilt, with the reader whose snapshot they came from.</summary>
    private sealed class Bucket
    {
        public long ReaderId;
        public ValueHash256 Address;
        public TreePath Root;
        public int Count;
        public readonly Slot[] Slots = new Slot[FlatTrieLayout.MaxStorageTrieBucketSize];
    }

    /// <summary>Rebuilds the node at <paramref name="path"/> from the last bucket this thread read, without I/O.</summary>
    /// <param name="hash">The expected hash, or null when the caller does not know it.</param>
    /// <returns>Whether that bucket covers the path and, when <paramref name="hash"/> is given, the rebuilt node hashes to it.</returns>
    [SkipLocalsInit]
    public static bool TryRebuildCached<TArg>(long readerId, in ValueHash256 address, in TreePath path, ValueHash256? hash,
        ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        Bucket? bucket = _lastBucket;
        if (bucket is null || bucket.ReaderId != readerId || bucket.Address != address || path.Length < bucket.Root.Length
            || path.Truncate(bucket.Root.Length) != bucket.Root) return false;

        ReadOnlySpan<Slot> slots = bucket.Slots.AsSpan(0, bucket.Count);
        int start = 0;
        while (start < slots.Length && !HasPrefix(slots[start].Key, path)) start++;
        int end = start;
        while (end < slots.Length && HasPrefix(slots[end].Key, path)) end++;
        if (end == start) return false;

        Span<byte> rlp = stackalloc byte[MaxNodeLength];
        int length = WriteNode(slots[start..end], path.Length, rlp);
        if (hash is { } expected && ValueKeccak.Compute(rlp[..length]) != expected) return false;

        action(rlp[..length], arg);
        return true;
    }

    /// <summary>Rebuilds the node at <paramref name="path"/> from the flat slots under it when they are a bucket.</summary>
    /// <param name="hash">The expected hash, or null when the caller does not know it.</param>
    /// <returns>Whether one to <see cref="MaxSlots"/> slots are under the path and, when <paramref name="hash"/> is given, the rebuilt node hashes to it.</returns>
    [SkipLocalsInit]
    public bool TryRebuild<TArg>(IPersistence.IPersistenceReader reader, long readerId, in ValueHash256 address, in TreePath path, ValueHash256? hash,
        ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        Bucket bucket = _lastBucket ??= new Bucket();
        bucket.ReaderId = 0;

        int count = Collect(reader, address, path, bucket.Slots.AsSpan(0, MaxSlots));
        if (count is 0 || count > MaxSlots) return false;

        Span<byte> rlp = stackalloc byte[MaxNodeLength];
        int length = WriteNode(bucket.Slots.AsSpan(0, count), path.Length, rlp);
        if (hash is { } expected && ValueKeccak.Compute(rlp[..length]) != expected) return false;

        bucket.ReaderId = readerId;
        bucket.Address = address;
        bucket.Root = path;
        bucket.Count = count;

        action(rlp[..length], arg);
        return true;
    }

    /// <summary>Reads up to <paramref name="slots"/>' length + 1 slots under <paramref name="path"/> into <paramref name="slots"/>.</summary>
    /// <returns>The slots read; more than fit means the subtree is not a bucket, and only the first are kept.</returns>
    private static int Collect(IPersistence.IPersistenceReader reader, in ValueHash256 address, in TreePath path, Span<Slot> slots)
    {
        int count = 0;
        using IPersistence.IFlatIterator iterator = reader.CreateStorageIterator(address, path.ToLowerBoundPath(), path.ToUpperBoundPath());
        while (iterator.MoveNext())
        {
            if (count == slots.Length) return slots.Length + 1;
            ReadOnlySpan<byte> value = iterator.CurrentValue;
            if (value.IsEmpty || value.Length > ValueHash256.MemorySize) return 0;

            ref Slot slot = ref slots[count++];
            slot.Key = iterator.CurrentKey;
            slot.Length = (byte)value.Length;
            value.CopyTo(slot.Value.BytesAsSpan);
        }

        return count;
    }

    private static bool HasPrefix(in ValueHash256 key, in TreePath path)
    {
        for (int i = 0; i < path.Length; i++)
        {
            if (Nibble(key, i) != path[i]) return false;
        }

        return true;
    }

    private static int Nibble(in ValueHash256 key, int index)
    {
        byte b = key.Bytes[index >> 1];
        return (index & 1) == 0 ? b >> 4 : b & 0x0F;
    }

    /// <summary>Writes the RLP of the node at nibble <paramref name="depth"/> whose subtree holds exactly <paramref name="slots"/>.</summary>
    /// <param name="slots">One or more slots in ascending key order, all sharing the first <paramref name="depth"/> nibbles.</param>
    [SkipLocalsInit]
    internal static int WriteNode(ReadOnlySpan<Slot> slots, int depth, Span<byte> destination)
    {
        ref readonly Slot first = ref slots[0];
        Span<byte> nibbles = stackalloc byte[KeyNibbles];
        if (slots.Length == 1)
        {
            int remainder = KeyNibbles - depth;
            for (int i = 0; i < remainder; i++) nibbles[i] = (byte)Nibble(first.Key, depth + i);

            Span<byte> valueItem = stackalloc byte[ValueHash256.MemorySize + 1];
            int valueItemLength = Rlp.Encode(first.Value.Bytes[..first.Length], valueItem);
            return NodeRlp.WriteLeaf(nibbles[..remainder], valueItem[..valueItemLength], destination);
        }

        ref readonly Slot last = ref slots[^1];
        int common = 0;
        while (Nibble(first.Key, depth + common) == Nibble(last.Key, depth + common)) common++;

        if (common > 0)
        {
            for (int i = 0; i < common; i++) nibbles[i] = (byte)Nibble(first.Key, depth + i);
            ChildRef child = ChildOf(slots, depth + common);
            return NodeRlp.WriteExtension(nibbles[..common], child, destination);
        }

        Span<ChildRef> children = stackalloc ChildRef[16];
        children.Clear();
        int start = 0;
        while (start < slots.Length)
        {
            int nibble = Nibble(slots[start].Key, depth);
            int end = start + 1;
            while (end < slots.Length && Nibble(slots[end].Key, depth) == nibble) end++;
            children[nibble] = ChildOf(slots[start..end], depth + 1);
            start = end;
        }

        return NodeRlp.WriteBranch(children, destination);
    }

    [SkipLocalsInit]
    private static ChildRef ChildOf(ReadOnlySpan<Slot> slots, int depth)
    {
        Span<byte> rlp = stackalloc byte[MaxNodeLength];
        int length = WriteNode(slots, depth, rlp);
        return length < ValueHash256.MemorySize
            ? ChildRef.ForInline(rlp[..length])
            : ChildRef.ForHash(ValueKeccak.Compute(rlp[..length]), 0);
    }
}
