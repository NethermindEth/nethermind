// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Rebuilds the storage trie nodes a <see cref="FlatTrieLayout"/> with buckets leaves out of the trie columns: a node whose
/// subtree holds at most <see cref="FlatTrieLayout.StorageTrieBucketSize"/> slots, a bucket, from one range read of flat
/// storage under its path.
/// </summary>
/// <remarks>
/// A bucket's slots are exactly the non-zero flat slots whose hashed keys start with the node's path, so the mini trie built
/// from them is the node's subtree. A read with an expected hash accepts the rebuilt node only when it hashes to it. The last
/// bucket a thread rebuilt is kept, so a read of a node below a bucket root, which a walk down the trie makes next, is served
/// without another range read.
/// <para>
/// Snap sync, the layout conversion and block persistence (<see cref="StorageBucketWriteBatch"/>) leave buckets out; a node
/// healing or an import writes is stored, and a stored node is used as it is.
/// </para>
/// </remarks>
internal static class StorageTrieBuckets
{
    /// <summary>Longest RLP of a storage trie node: a branch of sixteen hashes.</summary>
    internal const int MaxNodeLength = 1024;

    private const int KeyNibbles = 64;

    private static long _nextReaderId;

    [ThreadStatic] private static Bucket? _lastBucket;

    private sealed class RebuiltNode(in ValueHash256 hash, byte[] rlp)
    {
        public readonly ValueHash256 Hash = hash;
        public readonly byte[] Rlp = rlp;
    }

    // Experiment: bucket nodes rebuilt by range reads, by hash, shared by every reader; a colliding insert evicts.
    private static readonly RebuiltNode?[] _rebuilt = new RebuiltNode?[1 << 16];

    private static int RebuiltIndex(in ValueHash256 hash) => (int)(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(hash.Bytes[8..]) & (_rebuilt.Length - 1));

    private static void AddRebuilt(in ValueHash256 hash, ReadOnlySpan<byte> rlp) => Volatile.Write(ref _rebuilt[RebuiltIndex(hash)], new RebuiltNode(hash, rlp.ToArray()));

    /// <summary>Serves a bucket node a range read rebuilt before, by its hash.</summary>
    public static bool TryGetRebuilt<TArg>(in ValueHash256 hash, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        RebuiltNode? node = Volatile.Read(ref _rebuilt[RebuiltIndex(hash)]);
        if (node is null || node.Hash != hash) return false;
        action(node.Rlp, arg);
        return true;
    }

    /// <summary>A unique id for a reader, which a cached bucket is tied to, as it holds the slots of that reader's snapshot.</summary>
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
        public readonly Slot[] Slots = new Slot[FlatTrieLayout.MaxStorageTrieBucketSize + 1];
    }

    /// <summary>Rebuilds the node at <paramref name="path"/> from the last bucket this thread rebuilt for the reader, without I/O.</summary>
    /// <param name="hash">The expected hash.</param>
    /// <returns>Whether that bucket covers the path and the rebuilt node hashes to <paramref name="hash"/>.</returns>
    [SkipLocalsInit]
    public static bool TryRebuildCached<TArg>(long readerId, in ValueHash256 address, in TreePath path, in ValueHash256 hash,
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
        if (ValueKeccak.Compute(rlp[..length]) != hash) return false;

        action(rlp[..length], arg);
        return true;
    }

    /// <summary>Rebuilds the node at <paramref name="path"/> from the flat slots under it when they are a bucket.</summary>
    /// <param name="maxSlots">The most slots of a bucket.</param>
    /// <param name="hash">The expected hash, or null when the caller does not know it.</param>
    /// <returns>Whether one to <paramref name="maxSlots"/> non-zero slots are under the path and, when <paramref name="hash"/> is given, the rebuilt node hashes to it.</returns>
    [SkipLocalsInit]
    /// <param name="counts">Receives the slot count of every node of the rebuilt bucket, for block persistence; null for none.</param>
    public static bool TryRebuild<TArg>(IPersistence.IPersistenceReader reader, long readerId, in ValueHash256 address, in TreePath path, int maxSlots,
        ValueHash256? hash, StorageBucketCounts? counts, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        Bucket bucket = _lastBucket ??= new Bucket();
        bucket.ReaderId = 0;

        int count = Collect(reader, address, path, bucket.Slots.AsSpan(0, maxSlots));
        if (count == 0 || count > maxSlots) return false;

        Span<byte> rlp = stackalloc byte[MaxNodeLength];
        CountSink sink = new(counts);
        int length = WriteNode(bucket.Slots.AsSpan(0, count), path.Length, rlp, ref sink);
        ValueHash256 rebuilt = ValueKeccak.Compute(rlp[..length]);
        if (hash is { } expected && rebuilt != expected) return false;

        counts?.Record(rebuilt, count);
        if (counts is not null) AddRebuilt(rebuilt, rlp[..length]);
        bucket.ReaderId = readerId;
        bucket.Address = address;
        bucket.Root = path;
        bucket.Count = count;

        action(rlp[..length], arg);
        return true;
    }

    /// <summary>Reads up to <paramref name="slots"/>' length + 1 non-zero slots under <paramref name="path"/> into <paramref name="slots"/>.</summary>
    /// <returns>The slots read; more than fit means the subtree is not a bucket, and only the first are kept.</returns>
    private static int Collect(IPersistence.IPersistenceReader reader, in ValueHash256 address, in TreePath path, Span<Slot> slots)
    {
        int count = 0;
        using IPersistence.IFlatIterator iterator = reader.CreateStorageIterator(address, path.ToLowerBoundPath(), path.ToUpperBoundPath());
        while (iterator.MoveNext())
        {
            // A zero-valued flat slot is not in the trie.
            ReadOnlySpan<byte> value = iterator.CurrentValue.WithoutLeadingZeros();
            if (value.IsEmpty) continue;
            if (count == slots.Length || value.Length > ValueHash256.MemorySize) return slots.Length + 1;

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
        CountSink none = default;
        return WriteNode(slots, depth, destination, ref none);
    }

    /// <summary>Records the slot count of every node below a rebuilt node that its parent references by hash.</summary>
    private readonly struct CountSink(StorageBucketCounts? counts)
    {
        public void Add(in ValueHash256 hash, int slots, ReadOnlySpan<byte> rlp)
        {
            if (counts is null) return;
            counts.Record(hash, slots);
            AddRebuilt(hash, rlp);
        }
    }

    [SkipLocalsInit]
    private static int WriteNode(ReadOnlySpan<Slot> slots, int depth, Span<byte> destination, ref CountSink sink)
    {
        ref readonly Slot first = ref slots[0];
        if (slots.Length == 1)
        {
            Span<byte> valueItem = stackalloc byte[ValueHash256.MemorySize + 1];
            int valueItemLength = Rlp.Encode(first.Value.Bytes[..first.Length], valueItem);
            return LeafRlp.Write(first.Key, depth, valueItem[..valueItemLength], destination);
        }

        Span<byte> nibbles = stackalloc byte[KeyNibbles];
        ref readonly Slot last = ref slots[^1];
        int common = 0;
        while (Nibble(first.Key, depth + common) == Nibble(last.Key, depth + common)) common++;

        if (common > 0)
        {
            for (int i = 0; i < common; i++) nibbles[i] = (byte)Nibble(first.Key, depth + i);
            ChildRef child = ChildOf(slots, depth + common, ref sink);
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
            children[nibble] = ChildOf(slots[start..end], depth + 1, ref sink);
            start = end;
        }

        return NodeRlp.WriteBranch(children, destination);
    }

    /// <summary>Counts the slots under a child a node references by hash, which only the caller can find.</summary>
    internal interface IHashedChildSlots
    {
        /// <returns>The slots under the child, or more than <paramref name="limit"/> when there are more or they are unknown.</returns>
        int Count(in TreePath childPath, in ChildRef child, int limit);
    }

    private struct NoHashedChildren : IHashedChildSlots
    {
        public readonly int Count(in TreePath childPath, in ChildRef child, int limit) => limit + 1;
    }

    /// <summary>Counts the slots under the node <paramref name="view"/> at <paramref name="path"/>, stopping past <paramref name="limit"/>.</summary>
    /// <remarks>
    /// A leaf flat cannot reproduce byte for byte counts past the limit, so neither it nor any node above it is a bucket.
    /// Embedded children are counted from their RLP; <paramref name="hashed"/> counts the ones referenced by hash.
    /// </remarks>
    [SkipLocalsInit]
    internal static int CountSlots<TChildren>(NodeRecordRef view, in TreePath path, int limit, ref TChildren hashed) where TChildren : struct, IHashedChildSlots
    {
        if (view.Kind == NodeRecordKind.Leaf) return LeafRlp.IsRebuildableStorageLeaf(view.Rlp) ? 1 : limit + 1;

        bool isBranch = view.Kind is NodeRecordKind.HashedBranch or NodeRecordKind.InlineBranch;
        Span<ChildRef> children = stackalloc ChildRef[isBranch ? TrieNode.BranchesCount : 1];
        TreePath extensionChild = path;
        if (isBranch) view.CopyChildren(children);
        else
        {
            Span<byte> key = stackalloc byte[KeyNibbles];
            int keyLength = view.KeyLength(0);
            view.CopyKey(0, key);
            extensionChild = path.Append(key[..keyLength]);
            children[0] = view.Child(0);
        }

        int count = 0;
        for (int i = 0; i < children.Length && count <= limit; i++)
        {
            ref readonly ChildRef child = ref children[i];
            count += child.Kind switch
            {
                ChildRefKind.Empty => 0,
                ChildRefKind.Hash => hashed.Count(isBranch ? path.Append(i) : extensionChild, child, limit - count),
                ChildRefKind.Inline => CountSlots(child.InlineRlp, TreePath.Empty, limit - count),
                _ => limit + 1,
            };
        }

        return count;
    }

    /// <summary>Counts the slots under the node <paramref name="rlp"/> at <paramref name="path"/>, as <see cref="CountSlots{TChildren}(NodeRecordRef, in TreePath, int, ref TChildren)"/>.</summary>
    [SkipLocalsInit]
    internal static int CountSlots<TChildren>(ReadOnlySpan<byte> rlp, in TreePath path, int limit, ref TChildren hashed) where TChildren : struct, IHashedChildSlots
    {
        NodeRecordCodec.Decode(rlp, out NodeRecordKind kind, out ushort hashMask);
        Span<byte> record = stackalloc byte[NodeRecordCodec.Length(BitOperations.PopCount(hashMask), rlp.Length)];
        NodeRecordCodec.WriteFromRlp(rlp, kind, hashMask, default, 0, record);
        return CountSlots(new NodeRecordRef(record), path, limit, ref hashed);
    }

    /// <summary>Counts the slots under an embedded node, whose children are all embedded too.</summary>
    internal static int CountSlots(ReadOnlySpan<byte> rlp, in TreePath path, int limit)
    {
        NoHashedChildren none = default;
        return CountSlots(rlp, path, limit, ref none);
    }

    [SkipLocalsInit]
    private static ChildRef ChildOf(ReadOnlySpan<Slot> slots, int depth, ref CountSink sink)
    {
        Span<byte> rlp = stackalloc byte[MaxNodeLength];
        int length = WriteNode(slots, depth, rlp, ref sink);
        if (length < ValueHash256.MemorySize) return ChildRef.ForInline(rlp[..length]);

        ValueHash256 hash = ValueKeccak.Compute(rlp[..length]);
        sink.Add(hash, slots.Length, rlp[..length]);
        return ChildRef.ForHash(hash, 0);
    }
}
