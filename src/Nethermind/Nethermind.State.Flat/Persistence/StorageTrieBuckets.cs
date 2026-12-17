// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Migration;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Prototype: the bottom of every storage trie is not persisted. A node whose subtree holds at most
/// <see cref="MaxSlots"/> slots, a bucket, is rebuilt from one range read of flat storage under its path.
/// </summary>
/// <remarks>
/// A bucket's slots are exactly the flat slots whose hashed keys start with the node's path, so the mini trie built from
/// them is the node's subtree. A read with an expected hash accepts the rebuilt node only when it hashes to it. The last
/// bucket a thread read is kept, so the nodes below a bucket root are rebuilt without another seek.
/// <para>
/// On a database that still holds every node, <see cref="EmulateElided"/> treats a stored node as absent when its
/// subtree is a bucket, at the price of one extra seek for every stored node that is not.
/// </para>
/// </remarks>
public static class StorageTrieBuckets
{
    public const int MaxSlots = 16;

    /// <summary>Longest RLP of a storage trie node: a branch of sixteen hashes.</summary>
    internal const int MaxNodeLength = 1024;

    private const int KeyNibbles = 64;
    private static readonly long LogIntervalTicks = Stopwatch.Frequency * 60;
    private static long _lastLog = Stopwatch.GetTimestamp();
    private static long _lastWriteLog = Stopwatch.GetTimestamp();

    /// <summary>Whether a hashed read of a stored non-leaf node also checks if the node would be elided, as on a bucketed database.</summary>
    /// <remarks>Flip to true only to measure bucket reads on a database that still stores every node; a real bucketed database runs with false.</remarks>
    internal static readonly bool EmulateElided = false;

    private static long _nextReaderId;
    private static long _events;

    // Read side.
    private static long _rebuiltMissing, _rebuiltLeaf, _rebuiltStored, _cacheHits, _cacheMisses, _hashMismatch;
    private static long _notBucket, _notBucketStored, _empty, _seeks, _seekTicks, _notBucketSeekTicks, _wastedGetTicks, _bucketSlots, _bucketRoots;

    // Write side.
    private static long _writeRoots, _writeInherited, _writeKept, _writeElidedBytes, _writeKeptBytes, _writeDeleted, _writeSeeks, _writeSeekTicks, _batches;

    private static long _knownNotBucketReads, _knownNotBucketWrites;

    [ThreadStatic] private static Bucket? _lastBucket;

    // A lossy cache of slot counts per storage node: 2^22 entries, 32 MiB, each a 32-bit tag, a kind bit, a 7-bit bound
    // and the low 24 bits of the persistence batch that recorded it. A colliding insert evicts, which only costs a seek,
    // and a hit needs a full tag match, so a wrong hit is about one in 2^32.
    // - Not a bucket: a lower bound of the slots. Only deletions lower a count, and a bound left too high only keeps a
    //   stored node in use or on disk, which is always correct. Reads record it too.
    // - Bucket: an upper bound, exact when recorded. A count grows also while its node is absent, skipped by an
    //   extension, and then nothing rewrites it, so the bound is used only by the batch right after the one that
    //   recorded it, adding every slot that batch writes under the node.
    private const int CountTableLog2 = 22;
    private static readonly ulong[] _counts = new ulong[1 << CountTableLog2];
    private const ulong BucketFlag = 1UL << 31;
    private const int BatchBits = 24;
    private static long _batchSequence;

    /// <summary>How far a count goes past a bucket, so the bound outlasts that many emptied slots before a recount.</summary>
    internal const int CountLimit = 4 * MaxSlots;

    internal static long NextReaderId() => Interlocked.Increment(ref _nextReaderId);

    /// <summary>Whether the node at <paramref name="path"/> was seen not to be a bucket, so a bucketed database would hold it.</summary>
    internal static bool IsKnownNotBucket(in ValueHash256 address, in TreePath path) =>
        TryGetCount(address, path, out bool bucket, out _, out _) && !bucket;

    private static bool TryGetCount(in ValueHash256 address, in TreePath path, out bool bucket, out int bound, out long batch)
    {
        (int index, uint tag) = CountSlot(address, path);
        ulong entry = Volatile.Read(ref _counts[index]);
        bucket = (entry & BucketFlag) != 0;
        bound = (int)((entry >> BatchBits) & 0x7F);
        batch = (long)(entry & ((1UL << BatchBits) - 1));
        return (uint)(entry >> 32) == tag;
    }

    private static void SetCount(in ValueHash256 address, in TreePath path, bool bucket, int bound, long batch)
    {
        (int index, uint tag) = CountSlot(address, path);
        Volatile.Write(ref _counts[index], ((ulong)tag << 32) | (bucket ? BucketFlag : 0) | ((ulong)Math.Min(bound, 0x7F) << BatchBits)
            | ((ulong)batch & ((1UL << BatchBits) - 1)));
    }

    /// <summary>Records that at least <paramref name="slots"/> slots, more than a bucket holds, are under the node at <paramref name="path"/>.</summary>
    internal static void MarkNotBucket(in ValueHash256 address, in TreePath path, int slots = MaxSlots + 1) =>
        SetCount(address, path, bucket: false, slots, 0);

    /// <summary>Records a not-bucket from a read, unless the node already has an entry, which is at least as recent.</summary>
    internal static void MarkReadNotBucket(in ValueHash256 address, in TreePath path)
    {
        if (!TryGetCount(address, path, out _, out _, out _)) MarkNotBucket(address, path);
    }

    /// <summary>Forgets the node at <paramref name="path"/>.</summary>
    internal static void ForgetCount(in ValueHash256 address, in TreePath path)
    {
        (int index, uint tag) = CountSlot(address, path);
        ulong entry = Volatile.Read(ref _counts[index]);
        if ((uint)(entry >> 32) == tag) Interlocked.CompareExchange(ref _counts[index], 0, entry);
    }

    /// <summary>Stops the next persistence batch from using bucket bounds, after a write that changes slots without recording them.</summary>
    internal static void InvalidateBucketBounds() => Interlocked.Increment(ref _batchSequence);

    /// <summary>Forgets every recorded count, as a new database needs.</summary>
    internal static void ResetNotBucketCache() => Array.Clear(_counts);

    internal static void RecordKnownNotBucketRead() => Interlocked.Increment(ref _knownNotBucketReads);

    private static (int Index, uint Tag) CountSlot(in ValueHash256 address, in TreePath path)
    {
        ReadOnlySpan<ulong> a = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(address.Bytes);
        ReadOnlySpan<ulong> p = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(path.Path.Bytes);
        ulong h = a[0] ^ (a[1] * 0x9E3779B97F4A7C15UL) ^ ((a[2] & 0xFFFFFFFFUL) * 0x94D049BB133111EBUL) ^ (p[0] * 0xC2B2AE3D27D4EB4FUL) ^ (p[1] * 0x165667B19E3779F9UL)
            ^ (p[2] * 0xD6E8FEB86659FD93UL) ^ (p[3] * 0xFF51AFD7ED558CCDUL) ^ (ulong)path.Length;
        h ^= h >> 33;
        h *= 0xC4CEB9FE1A85EC53UL;
        h ^= h >> 33;
        return ((int)(h >> (64 - CountTableLog2)), (uint)h | 1);
    }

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
        public readonly Slot[] Slots = new Slot[MaxSlots];
    }

    public enum StoredKind : byte { Missing, Leaf, NonLeaf }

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
        if (end == start)
        {
            Interlocked.Increment(ref _cacheMisses);
            return false;
        }

        Span<byte> rlp = stackalloc byte[MaxNodeLength];
        int length = WriteNode(slots[start..end], path.Length, rlp);
        if (hash is { } expected && ValueKeccak.Compute(rlp[..length]) != expected)
        {
            Interlocked.Increment(ref _cacheMisses);
            return false;
        }

        Interlocked.Increment(ref _cacheHits);
        MaybeLog();
        action(rlp[..length], arg);
        return true;
    }

    /// <summary>Rebuilds the node at <paramref name="path"/> from the flat slots under it when they are a bucket.</summary>
    /// <param name="stored">What the database held at the path; counted, and a bucket root found in place of a stored non-leaf node is the emulated case.</param>
    /// <param name="getTicks">The time the read of the stored node took, which a bucketed database would not spend on a stored non-leaf bucket.</param>
    /// <param name="hash">The expected hash, or null when the caller does not know it.</param>
    /// <returns>Whether one to <see cref="MaxSlots"/> slots are under the path and, when <paramref name="hash"/> is given, the rebuilt node hashes to it.</returns>
    [SkipLocalsInit]
    public static bool TryRebuild<TArg>(IPersistence.IPersistenceReader reader, long readerId, in ValueHash256 address, in TreePath path, ValueHash256? hash,
        StoredKind stored, long getTicks, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        Bucket bucket = _lastBucket ??= new Bucket();
        bucket.ReaderId = 0;

        long start = Stopwatch.GetTimestamp();
        int count = Collect(reader, address, path, bucket.Slots);
        long seekTicks = Stopwatch.GetTimestamp() - start;
        Interlocked.Increment(ref _seeks);
        Interlocked.Add(ref _seekTicks, seekTicks);

        if (count is 0 or > MaxSlots)
        {
            Interlocked.Increment(ref count == 0 ? ref _empty : ref _notBucket);
            if (count > MaxSlots) MarkNotBucket(address, path);
            if (stored == StoredKind.NonLeaf)
            {
                Interlocked.Increment(ref _notBucketStored);
                Interlocked.Add(ref _notBucketSeekTicks, seekTicks);
            }

            MaybeLog();
            return false;
        }

        Span<byte> rlp = stackalloc byte[MaxNodeLength];
        int length = WriteNode(bucket.Slots.AsSpan(0, count), path.Length, rlp);
        if (hash is { } expected && ValueKeccak.Compute(rlp[..length]) != expected)
        {
            Interlocked.Increment(ref _hashMismatch);
            MaybeLog();
            return false;
        }

        bucket.ReaderId = readerId;
        bucket.Address = address;
        bucket.Root = path;
        bucket.Count = count;

        switch (stored)
        {
            case StoredKind.Missing: Interlocked.Increment(ref _rebuiltMissing); break;
            case StoredKind.Leaf: Interlocked.Increment(ref _rebuiltLeaf); break;
            default:
                Interlocked.Increment(ref _rebuiltStored);
                Interlocked.Add(ref _wastedGetTicks, getTicks);
                break;
        }

        if (count > 1)
        {
            Interlocked.Increment(ref _bucketRoots);
            Interlocked.Add(ref _bucketSlots, count);
        }

        MaybeLog();
        action(rlp[..length], arg);
        return true;
    }

    /// <summary>Reads up to <see cref="MaxSlots"/> + 1 slots under <paramref name="path"/> into <paramref name="slots"/>.</summary>
    /// <returns>The slots read; more than <see cref="MaxSlots"/> means the subtree is not a bucket, and only the first are kept.</returns>
    private static int Collect(IPersistence.IPersistenceReader reader, in ValueHash256 address, in TreePath path, Slot[] slots)
    {
        int count = 0;
        using IPersistence.IFlatIterator iterator = reader.CreateStorageIterator(address, path.ToLowerBoundPath(), path.ToUpperBoundPath());
        while (iterator.MoveNext())
        {
            if (count == MaxSlots) return MaxSlots + 1;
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

    private static void MaybeLog()
    {
        Interlocked.Increment(ref _events);
        if (!IsLogDue(ref _lastLog)) return;
        Console.WriteLine(
            $"TrieBuckets read rebuiltMissing={Volatile.Read(ref _rebuiltMissing)} rebuiltLeaf={Volatile.Read(ref _rebuiltLeaf)} rebuiltStored={Volatile.Read(ref _rebuiltStored)} " +
            $"cacheHits={Volatile.Read(ref _cacheHits)} cacheMisses={Volatile.Read(ref _cacheMisses)} hashMismatch={Volatile.Read(ref _hashMismatch)} " +
            $"notBucket={Volatile.Read(ref _notBucket)} notBucketStored={Volatile.Read(ref _notBucketStored)} empty={Volatile.Read(ref _empty)} " +
            $"bucketRoots={Volatile.Read(ref _bucketRoots)} bucketSlots={Volatile.Read(ref _bucketSlots)} seeks={Volatile.Read(ref _seeks)} " +
            $"seekMs={Ms(Volatile.Read(ref _seekTicks)):F0} notBucketSeekMs={Ms(Volatile.Read(ref _notBucketSeekTicks)):F0} wastedGetMs={Ms(Volatile.Read(ref _wastedGetTicks)):F0} knownNotBucketReads={Volatile.Read(ref _knownNotBucketReads)}");
    }

    /// <summary>Whether a minute has passed since <paramref name="lastLog"/>, claiming the log for this caller when it has.</summary>
    private static bool IsLogDue(ref long lastLog)
    {
        long now = Stopwatch.GetTimestamp();
        long last = Volatile.Read(ref lastLog);
        return now - last >= LogIntervalTicks && Interlocked.CompareExchange(ref lastLog, now, last) == last;
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>
    /// Wraps a block persistence batch so it deletes, instead of writing, every storage trie node whose subtree in the
    /// batch's post-state holds at most <see cref="MaxSlots"/> slots.
    /// </summary>
    /// <remarks>
    /// The post-state count is the pre-batch flat storage under the node's path, merged with the slots this batch writes,
    /// which come before its trie nodes. Nodes come in pre-order per account, so once a node is a bucket its subtree is
    /// elided without another seek. A node is deleted only when the pre-batch snapshot holds it, so no tombstone is
    /// written for a key that was never there. Range deletes other than a self-destruct disable elision for the batch.
    /// </remarks>
    internal sealed class WriteBatch(IPersistence.IWriteBatch inner, BaseFlatPersistence.Reader preState, BaseTriePersistence.WriteBatch trie) : IPersistence.IWriteBatch
    {
        private readonly Dictionary<ValueHash256, AccountChanges> _changes = [];
        private readonly long _batch = Interlocked.Increment(ref _batchSequence);
        private bool _disabled;
        private bool _aborted;
        private bool _inBucket;
        private ValueHash256 _bucketAddress;
        private TreePath _bucketRoot;

        private long _roots, _inherited, _kept, _elidedBytes, _keptBytes, _deleted, _seeks, _seekTicks, _known;

        private sealed class AccountChanges
        {
            public readonly Dictionary<ValueHash256, bool> Slots = [];
            public bool Cleared;
            public ValueHash256[]? SortedKeys;
            public bool[]? SortedLive;

            public void Set(in ValueHash256 slot, bool live)
            {
                Slots[slot] = live;
                SortedKeys = null;
            }

            public void Sort()
            {
                if (SortedKeys is not null) return;
                SortedKeys = new ValueHash256[Slots.Count];
                Slots.Keys.CopyTo(SortedKeys, 0);
                Array.Sort(SortedKeys, static (a, b) => a.CompareTo(b));
                SortedLive = new bool[SortedKeys.Length];
                for (int i = 0; i < SortedKeys.Length; i++) SortedLive[i] = Slots[SortedKeys[i]];
            }

            /// <summary>The index of the first sorted key at or above <paramref name="lower"/>.</summary>
            public int LowerBound(in ValueHash256 lower)
            {
                Sort();
                ValueHash256[] keys = SortedKeys!;
                int lo = 0, hi = keys.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi) >>> 1;
                    if (keys[mid].CompareTo(lower) < 0) lo = mid + 1;
                    else hi = mid;
                }

                return lo;
            }

            /// <summary>The slots this batch writes a value to within the range, new or not.</summary>
            public int WrittenWithin(in ValueHash256 lower, in ValueHash256 upper)
            {
                int written = 0;
                for (int i = LowerBound(lower); i < SortedKeys!.Length && SortedKeys[i].CompareTo(upper) <= 0; i++)
                {
                    if (SortedLive![i]) written++;
                }

                return written;
            }

            /// <summary>The slots this batch empties within the range, the only way a subtree shrinks; all of them after a self-destruct.</summary>
            public int EmptiedWithin(in ValueHash256 lower, in ValueHash256 upper)
            {
                if (Cleared) return int.MaxValue / 2;
                int emptied = 0;
                for (int i = LowerBound(lower); i < SortedKeys!.Length && SortedKeys[i].CompareTo(upper) <= 0; i++)
                {
                    if (!SortedLive![i]) emptied++;
                }

                return emptied;
            }
        }

        private AccountChanges Changes(in ValueHash256 address)
        {
            if (!_changes.TryGetValue(address, out AccountChanges? changes)) _changes[address] = changes = new AccountChanges();
            return changes;
        }

        public void SelfDestruct(Address addr)
        {
            inner.SelfDestruct(addr);
            AccountChanges changes = Changes(addr.ToAccountPath);
            changes.Slots.Clear();
            changes.SortedKeys = null;
            changes.Cleared = true;
        }

        public void SetAccount(Address addr, Account? account) => inner.SetAccount(addr, account);

        public void SetSlimAccount(Address addr, scoped ReadOnlySpan<byte> slimRlp) => inner.SetSlimAccount(addr, slimRlp);

        public void SetStorage(Address addr, in UInt256 slot, in UInt256? value)
        {
            inner.SetStorage(addr, slot, value);
            ValueHash256 slotHash = ValueKeccak.Zero;
            StorageTree.ComputeKeyWithLookup(slot, ref slotHash);
            Changes(addr.ToAccountPath).Set(slotHash, value is { IsZero: false });
        }

        public void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp) => inner.SetStateTrieNode(path, rlp);

        public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp)
        {
            if (_disabled || rlp.IsEmpty || StorageLeafElision.IsLeaf(rlp))
            {
                inner.SetStorageTrieNode(address, path, rlp);
                return;
            }

            if (_inBucket && _bucketAddress == address && path.Length > _bucketRoot.Length && path.Truncate(_bucketRoot.Length) == _bucketRoot)
            {
                _inherited++;
                ForgetCount(address, path);
                Elide(address, path, rlp.Length);
                return;
            }

            _inBucket = false;
            int count = KnownCount(address, path);
            if (count >= 0) _known++;
            else count = CountPostState(address, path);
            SetCount(address, path, bucket: count <= MaxSlots, count, _batch);

            if (count is >= 2 and <= MaxSlots)
            {
                _inBucket = true;
                _bucketAddress = address;
                _bucketRoot = path;
                _roots++;
                Elide(address, path, rlp.Length);
                return;
            }

            _kept++;
            _keptBytes += rlp.Length;
            inner.SetStorageTrieNode(address, path, rlp);
        }

        private void Elide(in ValueHash256 address, in TreePath path, int length)
        {
            _elidedBytes += length;
            if (trie.DeleteStorageTrieNodeIfStored(address, path)) _deleted++;
        }

        /// <summary>Counts the post-state slots under <paramref name="path"/>, stopping at <see cref="CountLimit"/>.</summary>
        /// <summary>A count from the recorded bounds that decides the node as a bucket or not, or -1 when they cannot.</summary>
        /// <remarks>
        /// Each slot this batch empties takes at most one from a not-bucket lower bound, and each slot it writes adds at
        /// most one to a bucket upper bound, which only the batch right after the one that recorded it may use.
        /// </remarks>
        private int KnownCount(in ValueHash256 address, in TreePath path)
        {
            if (!TryGetCount(address, path, out bool bucket, out int bound, out long recorded)) return -1;
            if (!bucket) return bound - EmptiedWithin(address, path) is var lower && lower > MaxSlots ? lower : -1;
            if (recorded != ((_batch - 1) & ((1L << BatchBits) - 1))) return -1;
            return bound + WrittenWithin(address, path) is var upper && upper <= MaxSlots ? upper : -1;
        }

        private int WrittenWithin(in ValueHash256 address, in TreePath path) =>
            _changes.TryGetValue(address, out AccountChanges? changes) ? changes.WrittenWithin(path.ToLowerBoundPath(), path.ToUpperBoundPath()) : 0;

        private int EmptiedWithin(in ValueHash256 address, in TreePath path) =>
            _changes.TryGetValue(address, out AccountChanges? changes) ? changes.EmptiedWithin(path.ToLowerBoundPath(), path.ToUpperBoundPath()) : 0;

        private int CountPostState(in ValueHash256 address, in TreePath path)
        {
            ValueHash256 lower = path.ToLowerBoundPath();
            ValueHash256 upper = path.ToUpperBoundPath();
            _changes.TryGetValue(address, out AccountChanges? changes);

            int count = 0;
            if (changes is not null)
            {
                int first = changes.LowerBound(lower);
                ValueHash256[] keys = changes.SortedKeys!;
                for (int i = first; i < keys.Length && keys[i].CompareTo(upper) <= 0; i++)
                {
                    if (changes.SortedLive![i] && ++count == CountLimit) return count;
                }

                if (changes.Cleared) return count;
            }

            long start = Stopwatch.GetTimestamp();
            _seeks++;
            using (IPersistence.IFlatIterator iterator = preState.CreateStorageIterator(address, lower, upper))
            {
                while (iterator.MoveNext())
                {
                    if (changes is not null && changes.Slots.ContainsKey(iterator.CurrentKey)) continue;
                    if (++count == CountLimit) break;
                }
            }

            _seekTicks += Stopwatch.GetTimestamp() - start;
            return count;
        }

        public void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue)
        {
            _disabled = true;
            inner.SetStorageRawEncoded(addrHash, slotHash, rlpValue);
        }

        public void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account) => inner.SetAccountRaw(addrHash, account);

        public void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath) => inner.DeleteAccountRange(fromPath, toPath);

        public void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath)
        {
            _disabled = true;
            inner.DeleteStorageRange(addressHash, fromPath, toPath);
        }

        public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount)
        {
            _disabled = true;
            inner.SelfDestructRange(fromPath, toPath, keptAccount);
        }

        public void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to) => inner.DeleteStateTrieNodeRange(from, to);

        public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to)
        {
            _disabled = true;
            inner.DeleteStorageTrieNodeRange(addressHash, from, to);
        }

        public void SetMigrationCursor(in MigrationCursor? cursor)
        {
            _disabled = true;
            inner.SetMigrationCursor(cursor);
        }

        public void Abort()
        {
            _aborted = true;
            inner.Abort();
        }

        public void Dispose()
        {
            // The bucket bounds this batch recorded hold only if it commits the slots it counted.
            if (_disabled || _aborted) InvalidateBucketBounds();

            Interlocked.Add(ref _writeRoots, _roots);
            Interlocked.Add(ref _writeInherited, _inherited);
            Interlocked.Add(ref _writeKept, _kept);
            Interlocked.Add(ref _writeElidedBytes, _elidedBytes);
            Interlocked.Add(ref _writeKeptBytes, _keptBytes);
            Interlocked.Add(ref _writeDeleted, _deleted);
            Interlocked.Add(ref _writeSeeks, _seeks);
            Interlocked.Add(ref _writeSeekTicks, _seekTicks);
            Interlocked.Add(ref _knownNotBucketWrites, _known);
            Interlocked.Increment(ref _batches);
            if (_roots + _inherited + _kept > 0 && IsLogDue(ref _lastWriteLog))
            {
                Console.WriteLine(
                    $"TrieBuckets write batch roots={_roots} inherited={_inherited} kept={_kept} elidedBytes={_elidedBytes} keptBytes={_keptBytes} deleted={_deleted} " +
                    $"seeks={_seeks} seekMs={Ms(_seekTicks):F1} knownNotBucket={_known} | total knownNotBucket={Volatile.Read(ref _knownNotBucketWrites)} batches={Volatile.Read(ref _batches)} roots={Volatile.Read(ref _writeRoots)} " +
                    $"inherited={Volatile.Read(ref _writeInherited)} kept={Volatile.Read(ref _writeKept)} elidedBytes={Volatile.Read(ref _writeElidedBytes)} " +
                    $"keptBytes={Volatile.Read(ref _writeKeptBytes)} deleted={Volatile.Read(ref _writeDeleted)} seeks={Volatile.Read(ref _writeSeeks)} " +
                    $"seekMs={Ms(Volatile.Read(ref _writeSeekTicks)):F0}");
            }

            inner.Dispose();
        }
    }
}
