// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Numerics;
using System.Diagnostics;
using Nethermind.Core;
using Nethermind.Core.Crypto;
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
    /// <remarks>The flat columns are not rewritten, so the storage key shape stays, and storage leaves and buckets are elided only with full-address keys.</remarks>
    public static bool CanConvert(FlatTrieLayout from, FlatTrieLayout to) =>
        from != to
        && from.FullAddressStorageKeys == to.FullAddressStorageKeys
        && (to.FullAddressStorageKeys || to.ElidedStorageSlots == 0)
        && (to.ElideStorageLeaves || !from.ElideStorageLeaves)
        && (to.ElideStateLeaves || !from.ElideStateLeaves)
        && to.ElidedStorageSlots >= from.ElidedStorageSlots
        // Buckets are counted from the stored trie, which takes a missing node for a leaf.
        && (from.StorageTrieBucketSize == 0 || to.StorageTrieBucketSize == from.StorageTrieBucketSize);

    /// <summary>Rewrites the trie columns to <paramref name="to"/>, compacts the columns it changed, and records <paramref name="to"/>.</summary>
    /// <remarks>
    /// The conversion is recorded as pending until the scans and the compaction finish, so a startup after a crash or a
    /// cancellation can complete it; see <see cref="BasePersistence.ReadTrieLayoutConversion"/>.
    /// </remarks>
    public void Convert(FlatTrieLayout from, FlatTrieLayout to, CancellationToken cancellationToken = default)
    {
        if (!CanConvert(from, to)) throw new ArgumentException($"Cannot convert the flat DB trie layout from {from} to {to}.", nameof(to));
        // Refuse a DB this version cannot read before it is changed.
        _ = BasePersistence.ResolveSlotEncoding(db, (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage), _logger);
        if (_logger.IsInfo) _logger.Info($"Converting flat DB trie layout from {from} to {to}");
        long start = Stopwatch.GetTimestamp();

        cancellationToken.ThrowIfCancellationRequested();
        // Recorded first: reads in the new layout use a node still stored as it is, so a DB left half converted by a crash is
        // still consistent, only larger.
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        // A conversion that did not finish may have deleted buckets, and the DB may have run in the new layout since, leaving
        // buckets out too, so a missing child is no longer known to be a leaf.
        bool resume = BasePersistence.ReadTrieLayoutConversion(metadata) is not null;
        using (IWriteBatch batch = metadata.StartWriteBatch())
        {
            BasePersistence.WriteTrieLayout(batch, to);
            BasePersistence.WriteTrieLayoutConversion(batch, from);
        }

        metadata.FlushOrThrow();

        // The phases write disjoint key ranges, so they run side by side; the state phase compacts the shared fallback column.
        bool stubs = to.ElideStateLeaves && !from.ElideStateLeaves;
        FlatDbColumns[] storageColumns = stubs ? [FlatDbColumns.StorageNodes] : [FlatDbColumns.StorageNodes, FlatDbColumns.FallbackNodes];
        Action? storagePhase = to.StorageTrieBucketSize > from.StorageTrieBucketSize
            ? () => Run("storage buckets", token => DeleteStorageBuckets(to.StorageTrieBucketSize, resume, token), cancellationToken, storageColumns)
            : to.ElideStorageLeaves && !from.ElideStorageLeaves
                ? () => Run("storage leaves", DeleteStorageLeaves, cancellationToken, storageColumns)
                : null;
        Action? statePhase = stubs
            ? () => Run("state leaves", StubStateLeaves, cancellationToken, FlatDbColumns.StateTopNodes, FlatDbColumns.StateNodes, FlatDbColumns.FallbackNodes)
            : null;
        RunSideBySide(storagePhase, statePhase);

        BasePersistence.WriteTrieLayoutConversion(metadata, null);
        metadata.FlushOrThrow();
        if (_logger.IsInfo) _logger.Info($"Converted flat DB trie layout to {to} in {Stopwatch.GetElapsedTime(start)}");
    }

    /// <summary>Runs the phases at once, rethrowing the first failure, a cancellation as it is.</summary>
    private static void RunSideBySide(Action? first, Action? second)
    {
        if (first is null || second is null)
        {
            (first ?? second)?.Invoke();
            return;
        }

        try
        {
            Parallel.Invoke(first, second);
        }
        catch (AggregateException e)
        {
            Exception failure = e.InnerExceptions[0];
            foreach (Exception inner in e.InnerExceptions)
            {
                if (inner is OperationCanceledException)
                {
                    failure = inner;
                    break;
                }
            }

            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    private void Run(string phase, Func<CancellationToken, Counts> convert, CancellationToken cancellationToken, params FlatDbColumns[] columns)
    {
        long start = Stopwatch.GetTimestamp();
        Counts counts = convert(cancellationToken);
        TimeSpan passTime = Stopwatch.GetElapsedTime(start);

        long compactStart = Stopwatch.GetTimestamp();
        foreach (FlatDbColumns column in columns)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IDb columnDb = db.GetColumnDb(column);
            columnDb.FlushOrThrow();
            cancellationToken.ThrowIfCancellationRequested();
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

            ReadOnlySpan<byte> rlp = view.CurrentValue;
            if (counts.Record(rlp.Length, LeafRlp.IsRebuildableStorageLeaf(rlp))) writer.Delete(key);
        }

        return counts;
    }

    private const int AddressPrefixLength = BasePersistence.StoragePrefixPortion;
    private const int AddressSuffixLength = 20 - AddressPrefixLength;

    /// <remarks>
    /// The deep nodes in <see cref="FlatDbColumns.FallbackNodes"/> go first: the slot counts of the ones whose parent is shorter
    /// complete the counts of their parents in <see cref="FlatDbColumns.StorageNodes"/>. On a resume a child that is not stored
    /// may be a bucket as well as an elided leaf, so a node that such a child leaves within the limit is counted by its flat slots.
    /// </remarks>
    private Counts DeleteStorageBuckets(int bucketSlots, bool resume, CancellationToken cancellationToken)
    {
        IDb storageNodes = db.GetColumnDb(FlatDbColumns.StorageNodes);
        ISortedKeyValueStore? flatOnResume = resume ? (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage) : null;
        Dictionary<(ValueHash256, TreePath), int> deepCounts = [];
        Counts total = DeleteBuckets(db.GetColumnDb(FlatDbColumns.FallbackNodes), [BaseTriePersistence.StorageFallbackPrefix],
            [BaseTriePersistence.StorageFallbackPrefix + 1], BaseTriePersistence.FullStorageNodesKeyLength, DecodeFullStorageKey, bucketSlots, flatOnResume, deepCounts,
            deepCounts, cancellationToken);
        Lock totalLock = new();
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken },
            first =>
            {
                Counts counts = DeleteBuckets(storageNodes, [(byte)first], UpperBoundOfFirstByte((byte)first),
                    BaseTriePersistence.ShortenedStorageNodesKeyLength, DecodeShortStorageKey, bucketSlots, flatOnResume, deepCounts, null, cancellationToken);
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
    /// The count comes from the trie itself, with no read of flat storage, except on a resume. Within an account the nodes come in
    /// pre-order, a node's descendants right after it, so each node waits on its account's stack until the scan has passed its
    /// subtree; its count is then the sum of its children's: a stored child's own count, one slot for a child referenced by hash
    /// that is not stored, which is an elided leaf, and the leaves of embedded children. A stored leaf counts one, or past the
    /// limit when flat cannot reproduce it, which keeps it and every node above it. A node that is not a child of the node above
    /// it is left alone, as nothing reads it.
    /// </remarks>
    /// <param name="flatOnResume">On a resume, the flat storage that counts a node with a child not stored; null otherwise.</param>
    /// <param name="deepCounts">The counts of the nodes of a deeper column whose parent is in this range; null for none.</param>
    /// <param name="parentlessCounts">Receives the counts of the nodes whose parent is not in this range; null to drop them.</param>
    private static Counts DeleteBuckets(IDb nodes, byte[] firstKey, byte[] upperKey, int keyLength, DecodeStorageKey decode, int bucketSlots,
        ISortedKeyValueStore? flatOnResume,
        Dictionary<(ValueHash256, TreePath), int>? deepCounts, Dictionary<(ValueHash256, TreePath), int>? parentlessCounts, CancellationToken cancellationToken)
    {
        Counts counts = new();
        Dictionary<ValueHash256, List<Frame>> accounts = [];
        int groupOffset = keyLength == BaseTriePersistence.FullStorageNodesKeyLength ? 1 : 0;
        uint group = uint.MaxValue;
        using BatchWriter writer = new(nodes);
        Scan scan = new(writer, counts, bucketSlots, flatOnResume, deepCounts, parentlessCounts);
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
        public int Count;

        // A branch's children by hash not seen yet, by nibble; an extension's child by hash, when not seen yet.
        public ushort Unseen;
        public bool IsExtension;
        public TreePath ExtensionChild;

        public bool IsUnseenChild(in TreePath path) => IsExtension
            ? Unseen != 0 && path == ExtensionChild
            : path.Length == Path.Length + 1 && (Unseen & (1 << path[Path.Length])) != 0;

        public void See(in TreePath path) => Unseen = IsExtension ? (ushort)0 : (ushort)(Unseen & ~(1 << path[Path.Length]));
    }

    private sealed class Scan(BatchWriter writer, Counts counts, int bucketSlots, ISortedKeyValueStore? flatOnResume,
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
            bool hasParent = stack.Count > 0 && stack[^1].IsUnseenChild(path);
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
            frame.Count = ReadChildren(rlp, path, frame);
            stack.Add(frame);
        }

        /// <summary>Reads the children of a branch or extension into <paramref name="frame"/>.</summary>
        /// <remarks>Reads the RLP items in place, as the scan meets some 550 million such nodes on mainnet.</remarks>
        /// <returns>The slots of the embedded children.</returns>
        private int ReadChildren(ReadOnlySpan<byte> rlp, in TreePath path, Frame frame)
        {
            frame.Unseen = 0;
            int position = rlp[0] <= 0xf7 ? 1 : 1 + (rlp[0] - 0xf7);
            (int keyStart, int keyLength, _) = ReadItem(rlp, position);
            int childPosition = keyStart + keyLength;
            (int childStart, int childLength, bool childIsList) = ReadItem(rlp, childPosition);
            frame.IsExtension = childStart + childLength == rlp.Length;
            if (frame.IsExtension)
            {
                ReadOnlySpan<byte> hexPrefix = rlp.Slice(keyStart, keyLength);
                Span<byte> nibbles = stackalloc byte[64];
                int count = NodeRlp.HexPrefixNibbleCount(hexPrefix);
                NodeRlp.ReadHexPrefix(hexPrefix, 0, nibbles);
                frame.ExtensionChild = path.Append(nibbles[..count]);
                if (childIsList) return StorageTrieBuckets.CountSlots(rlp.Slice(childStart, childLength), TreePath.Empty, bucketSlots);
                if (childLength == ValueHash256.MemorySize) frame.Unseen = 1;
                return 0;
            }

            int slots = 0;
            for (int child = 0; child < TrieNode.BranchesCount; child++)
            {
                (int start, int length, bool isList) = ReadItem(rlp, position);
                if (isList) slots += StorageTrieBuckets.CountSlots(rlp.Slice(start, length), TreePath.Empty, bucketSlots);
                else if (length == ValueHash256.MemorySize) frame.Unseen |= (ushort)(1 << child);
                position = start + length;
            }

            return slots;
        }

        /// <summary>The span of the RLP item at <paramref name="position"/>: a string's payload, or a list with its header.</summary>
        private static (int Start, int Length, bool IsList) ReadItem(ReadOnlySpan<byte> rlp, int position)
        {
            byte prefix = rlp[position];
            switch (prefix)
            {
                case < 0x80:
                    return (position, 1, false);
                case <= 0xb7:
                    return (position + 1, prefix - 0x80, false);
                case <= 0xbf:
                    {
                        int lengthOfLength = prefix - 0xb7;
                        return (position + 1 + lengthOfLength, ReadLength(rlp, position + 1, lengthOfLength), false);
                    }
                case <= 0xf7:
                    return (position, 1 + prefix - 0xc0, true);
                default:
                    {
                        int lengthOfLength = prefix - 0xf7;
                        return (position, 1 + lengthOfLength + ReadLength(rlp, position + 1, lengthOfLength), true);
                    }
            }
        }

        private static int ReadLength(ReadOnlySpan<byte> rlp, int start, int lengthOfLength)
        {
            int length = 0;
            for (int i = 0; i < lengthOfLength; i++) length = (length << 8) | rlp[start + i];
            return length;
        }

        /// <summary>Closes the waiting nodes whose subtree the scan has passed at <paramref name="path"/>, or all of them.</summary>
        public void CloseAbove(in ValueHash256 address, List<Frame> stack, in TreePath path, bool all)
        {
            while (stack.Count > 0 && (all || !IsUnder(path, stack[^1].Path)))
            {
                Frame frame = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                int count = frame.Count + UnseenSlots(address, frame);
                // Each child that is not stored counts at least one slot, so only a count within the limit can be too low.
                if (flatOnResume is not null && frame.Unseen != 0 && count <= bucketSlots) count = FlatSlots(address, frame.Path);

                count = Math.Min(count, bucketSlots + 1);
                if (count >= 1 && count <= bucketSlots) Delete(frame.Key.AsSpan(0, frame.KeyLength), frame.Length);
                Close(address, stack, frame.Path, count, frame.HasParent);
                _frames.Push(frame);
            }
        }

        /// <summary>The slots of the children by hash the scan did not meet: elided leaves, or nodes of the deeper column.</summary>
        private int UnseenSlots(in ValueHash256 address, Frame frame)
        {
            if (frame.Unseen == 0) return 0;
            if (deepCounts is null || deepCounts.Count == 0) return frame.IsExtension ? 1 : BitOperations.PopCount(frame.Unseen);
            if (frame.IsExtension) return deepCounts.TryGetValue((address, frame.ExtensionChild), out int deep) ? deep : 1;

            int slots = 0;
            for (int mask = frame.Unseen; mask != 0 && slots <= bucketSlots; mask &= mask - 1)
                slots += deepCounts.TryGetValue((address, frame.Path.Append(BitOperations.TrailingZeroCount(mask))), out int deep) ? deep : 1;
            return slots;
        }

        /// <summary>The flat slots under <paramref name="path"/> in the storage of <paramref name="address"/>, counted up to past the limit.</summary>
        /// <remarks>Flat storage holds every slot of the trie, so the count is exact, whatever the trie leaves out under the path.</remarks>
        /// <returns>The count, or past the limit when flat holds no slot there, which keeps the node.</returns>
        private int FlatSlots(in ValueHash256 address, in TreePath path)
        {
            const int addressLength = BaseFlatPersistence.AccountKeyLength;
            Span<byte> first = stackalloc byte[BaseFlatPersistence.StorageKeyLength];
            Span<byte> upper = stackalloc byte[BaseFlatPersistence.StorageKeyLength + 1];
            address.Bytes[..addressLength].CopyTo(first);
            path.ToLowerBoundPath().Bytes.CopyTo(first[addressLength..]);
            first[..BaseFlatPersistence.StorageKeyLength].CopyTo(upper);
            path.ToUpperBoundPath().Bytes.CopyTo(upper[addressLength..]);
            upper[^1] = 0;

            using ISortedView view = flatOnResume!.GetViewBetween(first, upper);
            int slots = 0;
            while (slots <= bucketSlots && view.MoveNext()) slots++;
            return slots == 0 ? bucketSlots + 1 : slots;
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
                parent.See(path);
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
        private IWriteBatch? _batch;
        private IWriteBatch Batch => _batch ??= db.StartWriteBatch();
        private int _pending;

        public void Delete(ReadOnlySpan<byte> key)
        {
            Batch.Set(key, null, WriteFlags.DisableWAL);
            Next();
        }

        public void Put(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            Batch.PutSpan(key, value, WriteFlags.DisableWAL);
            Next();
        }

        private void Next()
        {
            if (++_pending == WritesPerBatch) Flush();
        }

        private void Flush()
        {
            IWriteBatch? batch = _batch;
            _batch = null;
            _pending = 0;
            batch?.Dispose();
        }

        public void Dispose() => Flush();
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
