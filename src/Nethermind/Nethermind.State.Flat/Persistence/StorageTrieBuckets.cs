// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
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

    /// <summary>The slots under the node this thread last rebuilt, set just before it is handed out, so a caller that resets it can tell a rebuilt node from a stored one.</summary>
    [ThreadStatic] internal static int LastRebuiltSlots;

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

        LastRebuiltSlots = end - start;
        Interlocked.Increment(ref Probe.Current.Cached);
        action(rlp[..length], arg);
        return true;
    }

    /// <summary>Rebuilds the node at <paramref name="path"/> from the flat slots under it when they are a bucket.</summary>
    /// <param name="maxSlots">The most slots of a bucket.</param>
    /// <param name="hash">The expected hash, or null when the caller does not know it.</param>
    /// <param name="shared">The buckets the reader rebuilt on its other threads, served without a range read; null for none.</param>
    /// <returns>Whether one to <paramref name="maxSlots"/> non-zero slots are under the path and, when <paramref name="hash"/> is given, the rebuilt node hashes to it.</returns>
    [SkipLocalsInit]
    public static bool TryRebuild<TArg>(IPersistence.IPersistenceReader reader, long readerId, in ValueHash256 address, in TreePath path, int maxSlots,
        ValueHash256? hash, ReadOnlySpanAction<byte, TArg> action, TArg arg, SharedBuckets? shared = null) where TArg : allows ref struct
    {
        ManualResetEventSlim? claim = null;
        if (hash is { } known && shared is not null)
        {
            if (shared.TryRebuild(address, path, known, action, arg))
            {
                Interlocked.Increment(ref Probe.Current.Shared);
                return true;
            }

            long waitStart = System.Diagnostics.Stopwatch.GetTimestamp();
            claim = shared.BeginRebuild(address, path);
            if (claim is null)
            {
                Probe.Counters waiter = Probe.Current;
                Interlocked.Increment(ref waiter.Waited);
                Interlocked.Add(ref waiter.WaitTicks, System.Diagnostics.Stopwatch.GetTimestamp() - waitStart);
                if (shared.TryRebuild(address, path, known, action, arg)) return true;
            }
        }

        try
        {
            return RebuildFromRange(reader, readerId, address, path, maxSlots, hash, action, arg, shared);
        }
        finally
        {
            if (claim is not null) shared!.EndRebuild(address, path, claim);
        }
    }

    [SkipLocalsInit]
    private static bool RebuildFromRange<TArg>(IPersistence.IPersistenceReader reader, long readerId, in ValueHash256 address, in TreePath path, int maxSlots,
        ValueHash256? hash, ReadOnlySpanAction<byte, TArg> action, TArg arg, SharedBuckets? shared) where TArg : allows ref struct
    {
        Bucket bucket = _lastBucket ??= new Bucket();
        bucket.ReaderId = 0;

        Probe.Counters probe = Probe.Current;
        long probeStart = System.Diagnostics.Stopwatch.GetTimestamp();
        int count = Collect(reader, address, path, bucket.Slots.AsSpan(0, maxSlots));
        Interlocked.Add(ref probe.Ticks, System.Diagnostics.Stopwatch.GetTimestamp() - probeStart);
        Interlocked.Increment(ref probe.RangeReads);
        if (count == 0 || count > maxSlots)
        {
            Interlocked.Increment(ref probe.Failed);
            return false;
        }

        Span<byte> rlp = stackalloc byte[MaxNodeLength];
        int length = WriteNode(bucket.Slots.AsSpan(0, count), path.Length, rlp);
        ValueHash256 rebuilt = ValueKeccak.Compute(rlp[..length]);
        if (hash is { } expected && rebuilt != expected)
        {
            Interlocked.Increment(ref probe.Failed);
            return false;
        }

        shared?.Add(address, path, bucket.Slots.AsSpan(0, count));
        bucket.ReaderId = readerId;
        bucket.Address = address;
        bucket.Root = path;
        bucket.Count = count;

        LastRebuiltSlots = count;
        action(rlp[..length], arg);
        return true;
    }

    /// <summary>Temporary probe: bucket rebuilds by the caller path and thread that asked for them.</summary>
    internal static class Probe
    {
        internal enum Source { Unknown, WarmUp, Commit, Publish, EarlyApply, TrieRead, RpcStore, Visitor, Count }

        internal sealed class Counters
        {
            public long RangeReads, Ticks, Shared, Cached, Failed, Waited, WaitTicks;
        }

        [ThreadStatic] internal static Source CurrentSource;
        [ThreadStatic] private static Counters?[]? _perSource;

        private static readonly ConcurrentDictionary<(Source, string), Counters> All = new();

        internal static Counters Current
        {
            get
            {
                Counters?[] perSource = _perSource ??= new Counters?[(int)Source.Count];
                return perSource[(int)CurrentSource] ??= All.GetOrAdd((CurrentSource, ThreadKind()), static _ => new Counters());
            }
        }

        internal static Source Enter(Source source)
        {
            Source previous = CurrentSource;
            CurrentSource = source;
            return previous;
        }

        internal static void Exit(Source previous) => CurrentSource = previous;

        private static string ThreadKind()
        {
            Thread thread = Thread.CurrentThread;
            string name = thread.Name ?? (thread.IsThreadPoolThread ? "pool" : "unnamed");
            return System.Text.RegularExpressions.Regex.Replace(name, "[0-9]+", "#") + (thread.IsThreadPoolThread ? "[tp]" : "") + $"[{thread.Priority}]";
        }

        internal static string Line()
        {
            System.Text.StringBuilder line = new("bucket probe:");
            foreach (KeyValuePair<(Source, string), Counters> entry in All.OrderBy(static e => e.Key.Item1).ThenBy(static e => e.Key.Item2))
            {
                Counters c = entry.Value;
                double ms = Interlocked.Read(ref c.Ticks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double waitMs = Interlocked.Read(ref c.WaitTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                line.Append($" | {entry.Key.Item1}@{entry.Key.Item2}: range {Interlocked.Read(ref c.RangeReads):N0} ({ms:N0} ms), failed {Interlocked.Read(ref c.Failed):N0}, shared {Interlocked.Read(ref c.Shared):N0}, cached {Interlocked.Read(ref c.Cached):N0}, waited {Interlocked.Read(ref c.Waited):N0} ({waitMs:N0} ms)");
            }

            return line.ToString();
        }
    }

    /// <summary>The buckets one reader rebuilt, shared by its threads; the slots of a reader's snapshot never change.</summary>
    internal sealed class SharedBuckets
    {
        // Bounds the memory a long-lived reader holds; a full set only misses.
        private const int MaxBuckets = 1 << 17;

        private readonly ConcurrentDictionary<(ValueHash256 Address, TreePath Root), Slot[]> _buckets = new();
        private readonly ConcurrentDictionary<(ValueHash256 Address, TreePath Root), ManualResetEventSlim> _rebuilding = new();

        /// <summary>Claims the range read of the bucket at <paramref name="root"/>, or waits for the thread that claimed it to finish.</summary>
        /// <remarks>A commit that misses a bucket a warm-up is still reading would otherwise seek the same range again.</remarks>
        /// <returns>The claim to pass to <see cref="EndRebuild"/>, or null once another thread's read ended, which <see cref="Add"/> shares when it rebuilt a bucket.</returns>
        public ManualResetEventSlim? BeginRebuild(in ValueHash256 address, in TreePath root)
        {
            ManualResetEventSlim claim = new();
            ManualResetEventSlim current = _rebuilding.GetOrAdd((address, root), claim);
            if (ReferenceEquals(current, claim)) return claim;

            current.Wait();
            return null;
        }

        public void EndRebuild(in ValueHash256 address, in TreePath root, ManualResetEventSlim claim)
        {
            _rebuilding.TryRemove((address, root), out _);
            claim.Set();
        }

        public void Add(in ValueHash256 address, in TreePath root, ReadOnlySpan<Slot> slots)
        {
            if (_buckets.Count < MaxBuckets) _buckets.TryAdd((address, root), slots.ToArray());
        }

        /// <summary>Rebuilds the node at <paramref name="path"/> from a shared bucket whose root is at or above it.</summary>
        [SkipLocalsInit]
        public bool TryRebuild<TArg>(in ValueHash256 address, in TreePath path, in ValueHash256 hash, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
        {
            if (_buckets.IsEmpty) return false;
            for (int depth = path.Length; depth >= 0; depth--)
            {
                if (!_buckets.TryGetValue((address, path.Truncate(depth)), out Slot[]? slots)) continue;

                int start = 0;
                while (start < slots.Length && !HasPrefix(slots[start].Key, path)) start++;
                int end = start;
                while (end < slots.Length && HasPrefix(slots[end].Key, path)) end++;
                if (end == start) return false;

                Span<byte> rlp = stackalloc byte[MaxNodeLength];
                int length = WriteNode(slots.AsSpan(start, end - start), path.Length, rlp);
                if (ValueKeccak.Compute(rlp[..length]) != hash) return false;

                LastRebuiltSlots = end - start;
                action(rlp[..length], arg);
                return true;
            }

            return false;
        }
    }

    private static readonly ReadOnlySpanAction<byte, ArrayPoolList<byte>> CopyRlp = static (rlp, scratch) => scratch.AddRange(rlp);

    /// <summary>
    /// Loads a storage node from persistence for a bulk set, as a record carrying its slot count when it was rebuilt from a
    /// bucket, so the nodes a commit writes over it are counted as the warm-up's are.
    /// </summary>
    [SkipLocalsInit]
    internal static bool LoadPersisted<TArg>(ReadOnlySnapshotBundle bundle, Hash256? address, in TreePath path, in ValueHash256 hash,
        ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        if (address is null) return bundle.TryLoadPersistedRlp(address, path, hash, ReadFlags.None, action, arg);

        using ArrayPoolList<byte> scratch = new(MaxNodeLength);
        LastRebuiltSlots = 0;
        if (!bundle.TryLoadPersistedRlp(address, path, hash, ReadFlags.None, CopyRlp, scratch)) return false;

        ReadOnlySpan<byte> rlp = scratch.AsSpan();
        if (LastRebuiltSlots == 0 || LeafRlp.IsLeaf(rlp))
        {
            action(rlp, arg);
            return true;
        }

        NodeRecordCodec.Decode(rlp, out NodeRecordKind kind, out ushort hashMask);
        Span<byte> record = stackalloc byte[NodeRecordCodec.Length(BitOperations.PopCount(hashMask), rlp.Length)];
        NodeRecordCodec.WriteFromRlp(rlp, kind, hashMask, hash, 0, record);
        record[NodeRecordCodec.SlotCodeOffset] = NodeRecordCodec.SlotCodeOf(LastRebuiltSlots);
        action(record, arg);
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
    private static ChildRef ChildOf(ReadOnlySpan<Slot> slots, int depth)
    {
        Span<byte> rlp = stackalloc byte[MaxNodeLength];
        int length = WriteNode(slots, depth, rlp);
        if (length < ValueHash256.MemorySize) return ChildRef.ForInline(rlp[..length]);

        return ChildRef.ForHash(ValueKeccak.Compute(rlp[..length]), 0);
    }
}
