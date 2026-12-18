// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Rewrites the trie columns of a <see cref="FlatLayout.Flat"/> DB from one <see cref="FlatTrieLayout"/> to one that elides
/// more: deletes storage leaves and storage bucket nodes, and replaces state leaves with their stubs.
/// </summary>
/// <remarks>
/// Each phase streams a node column in key order, partitioned by the first key byte in parallel, with no point read per
/// node. Storage nodes come in pre-order per account within each address prefix, so the slots under every node are counted
/// from the trie itself, with no read of flat storage. The columns are written directly, so it runs only at startup, before any reader or batch, with the trie node log
/// off and no migration running.
/// </remarks>
public sealed class FlatTrieLayoutConverter(IColumnsDb<FlatDbColumns> db, ILogManager logManager)
{
    private const int WritesPerBatch = 100_000;

    // Longer than any node key, so every key sorts below it.
    private static readonly byte[] AboveEveryKey = [.. Enumerable.Repeat(byte.MaxValue, 64)];

    private readonly ILogger _logger = logManager.GetClassLogger<FlatTrieLayoutConverter>();

    /// <summary>Whether a DB in <paramref name="from"/> can be rewritten to <paramref name="to"/>: only more can be elided, never restored.</summary>
    public static bool CanConvert(FlatTrieLayout from, FlatTrieLayout to) =>
        from != to
        && (to.ElideStorageLeaves || !from.ElideStorageLeaves)
        && (to.ElideStateLeaves || !from.ElideStateLeaves)
        && to.ElidedStorageSlots >= from.ElidedStorageSlots
        // Buckets are counted from the stored trie, which takes a missing node for a leaf.
        && (from.StorageTrieBucketSize == 0 || to.StorageTrieBucketSize == from.StorageTrieBucketSize);

    /// <summary>Rewrites the trie columns to <paramref name="to"/>, compacts the columns it changed, and records <paramref name="to"/>.</summary>
    public void Convert(FlatTrieLayout from, FlatTrieLayout to, CancellationToken cancellationToken = default)
    {
        if (!CanConvert(from, to)) throw new ArgumentException($"Cannot convert the flat DB trie layout from {from} to {to}.", nameof(to));
        if (_logger.IsInfo) _logger.Info($"Converting flat DB trie layout from {from} to {to}");
        long start = Stopwatch.GetTimestamp();

        cancellationToken.ThrowIfCancellationRequested();
        // Recorded first: reads in the new layout use a node still stored as it is, so a DB left half converted by a crash is
        // still consistent, only larger.
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        BasePersistence.WriteTrieLayout(metadata, to);
        metadata.FlushOrThrow();

        if (to.StorageTrieBucketSize > from.StorageTrieBucketSize)
        {
            Run("storage buckets", () => DeleteStorageBuckets(to.StorageTrieBucketSize, cancellationToken),
                to.ElideStateLeaves && !from.ElideStateLeaves ? [FlatDbColumns.StorageNodes] : [FlatDbColumns.StorageNodes, FlatDbColumns.FallbackNodes]);
        }
        else if (to.ElideStorageLeaves && !from.ElideStorageLeaves)
        {
            Run("storage leaves", () => DeleteStorageLeaves(cancellationToken),
                to.ElideStateLeaves && !from.ElideStateLeaves ? [FlatDbColumns.StorageNodes] : [FlatDbColumns.StorageNodes, FlatDbColumns.FallbackNodes]);
        }

        if (to.ElideStateLeaves && !from.ElideStateLeaves)
        {
            Run("state leaves", () => StubStateLeaves(cancellationToken), FlatDbColumns.StateTopNodes, FlatDbColumns.StateNodes, FlatDbColumns.FallbackNodes);
        }

        if (_logger.IsInfo) _logger.Info($"Converted flat DB trie layout to {to} in {Stopwatch.GetElapsedTime(start)}");
    }

    private void Run(string phase, Func<Counts> convert, params FlatDbColumns[] columns)
    {
        long start = Stopwatch.GetTimestamp();
        Counts counts = convert();
        TimeSpan passTime = Stopwatch.GetElapsedTime(start);

        long compactStart = Stopwatch.GetTimestamp();
        foreach (FlatDbColumns column in columns)
        {
            IDb columnDb = db.GetColumnDb(column);
            columnDb.Flush();
            columnDb.Compact();
        }

        if (_logger.IsInfo)
            _logger.Info($"Flat DB trie layout conversion, {phase}: {counts.Nodes:N0} nodes ({counts.Bytes:N0} bytes) scanned, " +
                $"{counts.Changed:N0} ({counts.ChangedBytes:N0} bytes) removed or stubbed, pass {passTime}, compaction {Stopwatch.GetElapsedTime(compactStart)}");
    }

    private Counts DeleteStorageLeaves(CancellationToken cancellationToken)
    {
        IDb storageNodes = db.GetColumnDb(FlatDbColumns.StorageNodes);
        Counts total = new();
        Lock totalLock = new();
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken },
            first =>
            {
                Counts counts = DeleteLeaves(storageNodes, [(byte)first], UpperBoundOfFirstByte((byte)first), BaseTriePersistence.ShortenedStorageNodesKeyLength, cancellationToken);
                lock (totalLock) total.Add(counts);
            });
        total.Add(DeleteLeaves(db.GetColumnDb(FlatDbColumns.FallbackNodes), [BaseTriePersistence.StorageFallbackPrefix], [BaseTriePersistence.StorageFallbackPrefix + 1], BaseTriePersistence.FullStorageNodesKeyLength, cancellationToken));
        return total;
    }

    private static Counts DeleteLeaves(IDb nodes, byte[] firstKey, byte[] upperKey, int keyLength, CancellationToken cancellationToken)
    {
        Counts counts = new();
        using BatchWriter writer = new(nodes);
        using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween(firstKey, upperKey);
        while (view.MoveNext())
        {
            ReadOnlySpan<byte> key = view.CurrentKey;
            if (key.Length != keyLength) throw new InvalidOperationException($"Unexpected trie key length {key.Length}, expected {keyLength}.");
            if ((counts.Nodes & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

            if (counts.Record(view.CurrentValue.Length, LeafRlp.IsRebuildableStorageLeaf(view.CurrentValue))) writer.Delete(key);
        }

        return counts;
    }

    private const int AddressPrefixLength = BasePersistence.StoragePrefixPortion;
    private const int AddressSuffixLength = 20 - AddressPrefixLength;

    /// <remarks>
    /// The deep nodes in <see cref="FlatDbColumns.FallbackNodes"/> go first: the slot counts of the ones whose parent is shorter
    /// complete the counts of their parents in <see cref="FlatDbColumns.StorageNodes"/>.
    /// </remarks>
    private Counts DeleteStorageBuckets(int bucketSlots, CancellationToken cancellationToken)
    {
        IDb storageNodes = db.GetColumnDb(FlatDbColumns.StorageNodes);
        Dictionary<(ValueHash256, TreePath), int> deepCounts = [];
        Counts total = DeleteBuckets(db.GetColumnDb(FlatDbColumns.FallbackNodes), [BaseTriePersistence.StorageFallbackPrefix],
            [BaseTriePersistence.StorageFallbackPrefix + 1], BaseTriePersistence.FullStorageNodesKeyLength, DecodeFullStorageKey, bucketSlots, deepCounts,
            deepCounts, cancellationToken);
        Lock totalLock = new();
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken },
            first =>
            {
                Counts counts = DeleteBuckets(storageNodes, [(byte)first], UpperBoundOfFirstByte((byte)first),
                    BaseTriePersistence.ShortenedStorageNodesKeyLength, DecodeShortStorageKey, bucketSlots, deepCounts, null, cancellationToken);
                lock (totalLock) total.Add(counts);
            });
        return total;
    }

    private delegate (ValueHash256 Address, TreePath Path) DecodeStorageKey(ReadOnlySpan<byte> key);

    private static (ValueHash256 Address, TreePath Path) DecodeShortStorageKey(ReadOnlySpan<byte> key)
    {
        const int pathEnd = AddressPrefixLength + BaseTriePersistence.ShortenedPathLength;
        ValueHash256 address = default;
        key[..AddressPrefixLength].CopyTo(address.BytesAsSpan);
        key[pathEnd..].CopyTo(address.BytesAsSpan[AddressPrefixLength..]);
        return (address, TreePath.DecodeWith8Byte(key[AddressPrefixLength..pathEnd]));
    }

    private static (ValueHash256 Address, TreePath Path) DecodeFullStorageKey(ReadOnlySpan<byte> key)
    {
        ValueHash256 address = default;
        key[1..(1 + AddressPrefixLength)].CopyTo(address.BytesAsSpan);
        key[^AddressSuffixLength..].CopyTo(address.BytesAsSpan[AddressPrefixLength..]);
        return (address, new TreePath(new ValueHash256(key.Slice(1 + AddressPrefixLength, 32)), key[1 + AddressPrefixLength + 32]));
    }

    /// <summary>Deletes every storage node of the key range whose subtree holds one to <paramref name="bucketSlots"/> slots, leaves included.</summary>
    /// <remarks>
    /// The count comes from the trie itself, with no read of flat storage. Within an account the nodes come in pre-order, a
    /// node's descendants right after it, so each node waits on its account's stack until the scan has passed its subtree; its
    /// count is then the sum of its children's: a stored child's own count, one slot for a child referenced by hash that is not
    /// stored, which is an elided leaf, and the leaves of embedded children. A stored leaf counts one, or past the limit when
    /// flat cannot reproduce it, which keeps it and every node above it. A node that is not a child of the node above it is
    /// left alone, as nothing reads it.
    /// </remarks>
    /// <param name="deepCounts">The counts of the nodes of a deeper column whose parent is in this range; null for none.</param>
    /// <param name="parentlessCounts">Receives the counts of the nodes whose parent is not in this range; null to drop them.</param>
    private static Counts DeleteBuckets(IDb nodes, byte[] firstKey, byte[] upperKey, int keyLength, DecodeStorageKey decode, int bucketSlots,
        Dictionary<(ValueHash256, TreePath), int>? deepCounts, Dictionary<(ValueHash256, TreePath), int>? parentlessCounts, CancellationToken cancellationToken)
    {
        Counts counts = new();
        Dictionary<ValueHash256, List<Frame>> accounts = [];
        int groupOffset = keyLength == BaseTriePersistence.FullStorageNodesKeyLength ? 1 : 0;
        uint group = uint.MaxValue;
        using BatchWriter writer = new(nodes);
        Scan scan = new(writer, counts, bucketSlots, deepCounts, parentlessCounts);
        using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween(firstKey, upperKey);
        while (view.MoveNext())
        {
            ReadOnlySpan<byte> key = view.CurrentKey;
            if (key.Length != keyLength) throw new InvalidOperationException($"Unexpected trie key length {key.Length}, expected {keyLength}.");
            if ((counts.Nodes & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

            uint prefix = BinaryPrimitives.ReadUInt32BigEndian(key[groupOffset..]);
            if (prefix != group)
            {
                scan.CloseAll(accounts);
                group = prefix;
            }

            ReadOnlySpan<byte> rlp = view.CurrentValue;
            counts.Record(rlp.Length, false);
            (ValueHash256 account, TreePath path) = decode(key);
            if (!accounts.TryGetValue(account, out List<Frame>? stack)) accounts[account] = stack = scan.RentStack();
            scan.Visit(account, stack, path, key, rlp);
        }

        scan.CloseAll(accounts);
        return counts;
    }

    /// <summary>A stored node waiting for the scan to pass its subtree, with its slots counted so far and its children by hash not seen yet.</summary>
    /// <remarks>Reused for node after node, as a scan passes billions of them.</remarks>
    private sealed class Frame
    {
        public TreePath Path;
        public readonly byte[] Key = new byte[BaseTriePersistence.FullStorageNodesKeyLength];
        public int KeyLength;
        public int Length;
        public bool HasParent;
        public readonly List<TreePath> Unseen = [];
        public int Count;
    }

    private readonly struct UnseenChildren(List<TreePath> unseen) : StorageTrieBuckets.IHashedChildSlots
    {
        public int Count(in TreePath childPath, in ChildRef child, int limit)
        {
            unseen.Add(childPath);
            return 0;
        }
    }

    private sealed class Scan(BatchWriter writer, Counts counts, int bucketSlots,
        Dictionary<(ValueHash256, TreePath), int>? deepCounts, Dictionary<(ValueHash256, TreePath), int>? parentlessCounts)
    {
        private readonly Stack<Frame> _frames = new();
        private readonly Stack<List<Frame>> _stacks = new();

        public List<Frame> RentStack() => _stacks.TryPop(out List<Frame>? stack) ? stack : [];

        public void CloseAll(Dictionary<ValueHash256, List<Frame>> accounts)
        {
            foreach ((ValueHash256 address, List<Frame> stack) in accounts)
            {
                CloseAbove(address, stack, TreePath.Empty, all: true);
                _stacks.Push(stack);
            }

            accounts.Clear();
        }

        public void Visit(in ValueHash256 address, List<Frame> stack, in TreePath path, ReadOnlySpan<byte> key, ReadOnlySpan<byte> rlp)
        {
            CloseAbove(address, stack, path, all: false);
            bool hasParent = stack.Count > 0 && stack[^1].Unseen.Contains(path);
            if (!hasParent && (stack.Count > 0 || (path.Length > 0 && parentlessCounts is null))) return;

            // A leaf has no subtree to wait for, and most nodes are leaves.
            if (LeafRlp.IsLeaf(rlp))
            {
                int slots = LeafRlp.IsRebuildableStorageLeaf(rlp) ? 1 : bucketSlots + 1;
                if (slots == 1) Delete(key, rlp.Length);
                Close(address, stack, path, slots, hasParent);
                return;
            }

            Frame frame = _frames.TryPop(out Frame? reused) ? reused : new Frame();
            frame.Path = path;
            key.CopyTo(frame.Key);
            frame.KeyLength = key.Length;
            frame.Length = rlp.Length;
            frame.HasParent = hasParent;
            frame.Unseen.Clear();
            UnseenChildren unseen = new(frame.Unseen);
            frame.Count = StorageTrieBuckets.CountSlots(rlp, path, bucketSlots, ref unseen);
            stack.Add(frame);
        }

        /// <summary>Closes the waiting nodes whose subtree the scan has passed at <paramref name="path"/>, or all of them.</summary>
        public void CloseAbove(in ValueHash256 address, List<Frame> stack, in TreePath path, bool all)
        {
            while (stack.Count > 0 && (all || !IsUnder(path, stack[^1].Path)))
            {
                Frame frame = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                int count = frame.Count;
                foreach (TreePath child in frame.Unseen)
                {
                    count += deepCounts is not null && deepCounts.TryGetValue((address, child), out int deep) ? deep : 1;
                    if (count > bucketSlots) break;
                }

                count = Math.Min(count, bucketSlots + 1);
                if (count >= 1 && count <= bucketSlots) Delete(frame.Key.AsSpan(0, frame.KeyLength), frame.Length);
                Close(address, stack, frame.Path, count, frame.HasParent);
                _frames.Push(frame);
            }
        }

        private void Delete(ReadOnlySpan<byte> key, int length)
        {
            writer.Delete(key);
            counts.Changed++;
            counts.ChangedBytes += length;
        }

        /// <summary>Adds the slots of the node at <paramref name="path"/> to its parent, or keeps them for a shorter column.</summary>
        private void Close(in ValueHash256 address, List<Frame> stack, in TreePath path, int slots, bool hasParent)
        {
            if (hasParent)
            {
                Frame parent = stack[^1];
                parent.Unseen.Remove(path);
                parent.Count += slots;
            }
            else parentlessCounts?.TryAdd((address, path), slots);
        }

        private static bool IsUnder(in TreePath path, in TreePath ancestor) => path.Length >= ancestor.Length && path.Truncate(ancestor.Length) == ancestor;
    }

    private Counts StubStateLeaves(CancellationToken cancellationToken)
    {
        Counts total = new();
        Lock totalLock = new();
        IDb stateNodes = db.GetColumnDb(FlatDbColumns.StateNodes);
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken },
            first =>
            {
                Counts counts = StubStateLeaves(stateNodes, [(byte)first], UpperBoundOfFirstByte((byte)first), BaseTriePersistence.ShortenedPathLength,
                    static key => TreePath.DecodeWith8Byte(key), cancellationToken);
                lock (totalLock) total.Add(counts);
            });
        total.Add(StubStateLeaves(db.GetColumnDb(FlatDbColumns.StateTopNodes), [], AboveEveryKey, BaseTriePersistence.StateNodesTopPathLength,
            static key => DecodeTopPath(key), cancellationToken));
        total.Add(StubStateLeaves(db.GetColumnDb(FlatDbColumns.FallbackNodes), [BaseTriePersistence.StateFallbackPrefix], [BaseTriePersistence.StateFallbackPrefix + 1], BaseTriePersistence.FullStateNodesKeyLength,
            static key => new TreePath(new ValueHash256(key.Slice(1, 32)), key[1 + 32]), cancellationToken));
        return total;
    }

    private delegate TreePath DecodePath(ReadOnlySpan<byte> key);

    private static Counts StubStateLeaves(IDb nodes, byte[] firstKey, byte[] upperKey, int keyLength, DecodePath decodePath, CancellationToken cancellationToken)
    {
        Counts counts = new();
        Span<byte> stub = stackalloc byte[StateLeafElision.StubLength];
        using BatchWriter writer = new(nodes);
        using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween(firstKey, upperKey);
        while (view.MoveNext())
        {
            ReadOnlySpan<byte> key = view.CurrentKey;
            if (key.Length != keyLength) throw new InvalidOperationException($"Unexpected trie key length {key.Length}, expected {keyLength}.");
            if ((counts.Nodes & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

            ReadOnlySpan<byte> rlp = view.CurrentValue;
            if (!counts.Record(rlp.Length, LeafRlp.IsLeaf(rlp))) continue;

            StateLeafElision.WriteStub(decodePath(key), rlp, stub);
            counts.ChangedBytes -= stub.Length;
            writer.Put(key, stub);
        }

        return counts;
    }

    private static TreePath DecodeTopPath(ReadOnlySpan<byte> key)
    {
        Span<byte> pathBytes = stackalloc byte[32];
        pathBytes.Clear();
        key[..BaseTriePersistence.StateNodesTopPathLength].CopyTo(pathBytes);
        int length = pathBytes[BaseTriePersistence.StateNodesTopPathLength - 1] & 0x0f;
        pathBytes[BaseTriePersistence.StateNodesTopPathLength - 1] &= 0xf0;
        return new TreePath(new ValueHash256(pathBytes), length);
    }

    /// <summary>A key above every key starting with <paramref name="first"/>, below every key starting with the next byte.</summary>
    private static byte[] UpperBoundOfFirstByte(byte first) => first == byte.MaxValue ? AboveEveryKey : [(byte)(first + 1)];

    /// <summary>Writes in batches of <see cref="WritesPerBatch"/>, so a pass over a large column holds bounded memory.</summary>
    private sealed class BatchWriter(IDb db) : IDisposable
    {
        private IWriteBatch _batch = db.StartWriteBatch();
        private int _pending;

        public void Delete(ReadOnlySpan<byte> key)
        {
            _batch.Set(key, null, WriteFlags.DisableWAL);
            Next();
        }

        public void Put(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            _batch.PutSpan(key, value, WriteFlags.DisableWAL);
            Next();
        }

        private void Next()
        {
            if (++_pending < WritesPerBatch) return;

            _batch.Dispose();
            _batch = db.StartWriteBatch();
            _pending = 0;
        }

        public void Dispose() => _batch.Dispose();
    }

    private sealed class Counts
    {
        public long Nodes, Bytes, Changed, ChangedBytes;

        /// <returns><paramref name="changed"/>, after counting the node.</returns>
        public bool Record(int length, bool changed)
        {
            Nodes++;
            Bytes += length;
            if (!changed) return false;

            Changed++;
            ChangedBytes += length;
            return true;
        }

        public void Add(Counts other)
        {
            Nodes += other.Nodes;
            Bytes += other.Bytes;
            Changed += other.Changed;
            ChangedBytes += other.ChangedBytes;
        }
    }
}
