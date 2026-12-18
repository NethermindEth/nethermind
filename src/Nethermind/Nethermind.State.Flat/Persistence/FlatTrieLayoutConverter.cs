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

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Rewrites the trie columns of a <see cref="FlatLayout.Flat"/> DB from one <see cref="FlatTrieLayout"/> to one that elides
/// more: deletes storage leaves and storage bucket nodes, and replaces state leaves with their stubs.
/// </summary>
/// <remarks>
/// Each phase streams a node column in key order, partitioned by the first key byte in parallel, with no point read per
/// node. Storage nodes come in ascending path order per account within each address prefix, so one forward cursor per
/// account over its flat slots counts the slots under every node with a window of the next bucket size + 1 slot keys. The columns are written directly, so it runs only at startup, before any reader or batch, with the trie node log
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
        && to.ElidedStorageSlots >= from.ElidedStorageSlots;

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
    /// The deep nodes in <see cref="FlatDbColumns.FallbackNodes"/> go first: a stored leaf there that flat cannot reproduce keeps
    /// its ancestors in <see cref="FlatDbColumns.StorageNodes"/> too.
    /// </remarks>
    private Counts DeleteStorageBuckets(int bucketSlots, CancellationToken cancellationToken)
    {
        ISortedKeyValueStore storage = (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage);
        IDb storageNodes = db.GetColumnDb(FlatDbColumns.StorageNodes);
        Dictionary<ValueHash256, List<TreePath>> keptLeaves = [];
        Counts total = DeleteBuckets(storage, db.GetColumnDb(FlatDbColumns.FallbackNodes), [BaseTriePersistence.StorageFallbackPrefix],
            [BaseTriePersistence.StorageFallbackPrefix + 1], BaseTriePersistence.FullStorageNodesKeyLength, DecodeFullStorageKey, bucketSlots, keptLeaves, cancellationToken);
        Lock totalLock = new();
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken },
            first =>
            {
                Counts counts = DeleteBuckets(storage, storageNodes, [(byte)first], UpperBoundOfFirstByte((byte)first),
                    BaseTriePersistence.ShortenedStorageNodesKeyLength, DecodeShortStorageKey, bucketSlots, keptLeaves, cancellationToken);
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

    /// <summary>Deletes every storage node of the key range over one to <paramref name="bucketSlots"/> non-zero flat slots, leaves included.</summary>
    /// <remarks>
    /// A node is kept when a stored leaf below it is one flat cannot reproduce, which a rebuild of the node would get wrong.
    /// Within an account the nodes come in pre-order, a node's descendants right after it, so a bucket is deleted only once
    /// the scan has passed its subtree; until then it waits on its account's stack. The stacks and the flat cursors of the
    /// accounts sharing an address prefix are dropped when the prefix changes.
    /// </remarks>
    /// <param name="keptLeaves">The leaves flat cannot reproduce, by account: added to from this range, and read to keep their ancestors.</param>
    private static Counts DeleteBuckets(ISortedKeyValueStore storage, IDb nodes, byte[] firstKey, byte[] upperKey, int keyLength, DecodeStorageKey decode,
        int bucketSlots, Dictionary<ValueHash256, List<TreePath>> keptLeaves, CancellationToken cancellationToken)
    {
        Counts counts = new();
        Dictionary<ValueHash256, AccountScan> accounts = [];
        int groupOffset = keyLength == BaseTriePersistence.FullStorageNodesKeyLength ? 1 : 0;
        uint group = uint.MaxValue;
        using BatchWriter writer = new(nodes);
        try
        {
            using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween(firstKey, upperKey);
            while (view.MoveNext())
            {
                ReadOnlySpan<byte> key = view.CurrentKey;
                if (key.Length != keyLength) throw new InvalidOperationException($"Unexpected trie key length {key.Length}, expected {keyLength}.");
                if ((counts.Nodes & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

                uint prefix = BinaryPrimitives.ReadUInt32BigEndian(key[groupOffset..]);
                if (prefix != group)
                {
                    FinishAll(accounts, writer, keptLeaves, counts);
                    group = prefix;
                }

                (ValueHash256 address, TreePath path) = decode(key);
                if (!accounts.TryGetValue(address, out AccountScan? account)) accounts[address] = account = new AccountScan(storage, address, bucketSlots + 1);
                account.Pass(address, path, writer, keptLeaves, counts);

                ReadOnlySpan<byte> rlp = view.CurrentValue;
                counts.Record(rlp.Length, false);
                if (LeafRlp.IsLeaf(rlp) && !LeafRlp.IsRebuildableStorageLeaf(rlp))
                {
                    account.KeepPending();
                    lock (keptLeaves)
                    {
                        if (!keptLeaves.TryGetValue(address, out List<TreePath>? leaves)) keptLeaves[address] = leaves = [];
                        leaves.Add(path);
                    }

                    continue;
                }

                int slots = LeafRlp.IsLeaf(rlp) ? 1 : account.Cursor.Count(path.ToLowerBoundPath(), path.ToUpperBoundPath());
                if (slots >= 1 && slots <= bucketSlots) account.Push(path, key, rlp.Length);
            }
        }
        finally
        {
            FinishAll(accounts, writer, keptLeaves, counts);
        }

        return counts;
    }

    private static void FinishAll(Dictionary<ValueHash256, AccountScan> accounts, BatchWriter writer, Dictionary<ValueHash256, List<TreePath>> keptLeaves, Counts counts)
    {
        foreach ((ValueHash256 address, AccountScan account) in accounts)
        {
            account.Finish(address, writer, keptLeaves, counts);
            account.Dispose();
        }

        accounts.Clear();
    }

    /// <summary>One account's flat cursor and the buckets waiting for the scan to pass their subtrees.</summary>
    private sealed class AccountScan(ISortedKeyValueStore storage, in ValueHash256 address, int window) : IDisposable
    {
        private readonly List<(TreePath Path, byte[] Key, int Length)> _pending = [];

        public AccountCursor Cursor { get; } = new(storage, address, window);

        public void Push(in TreePath path, ReadOnlySpan<byte> key, int length) => _pending.Add((path, key.ToArray(), length));

        /// <summary>Keeps every waiting bucket: the node just read is below all of them.</summary>
        public void KeepPending() => _pending.Clear();

        /// <summary>Deletes the waiting buckets whose subtree the scan has passed at <paramref name="path"/>.</summary>
        public void Pass(in ValueHash256 address, in TreePath path, BatchWriter writer, Dictionary<ValueHash256, List<TreePath>> keptLeaves, Counts counts)
        {
            while (_pending.Count > 0 && !IsUnder(path, _pending[^1].Path)) DeleteLast(address, writer, keptLeaves, counts);
        }

        public void Finish(in ValueHash256 address, BatchWriter writer, Dictionary<ValueHash256, List<TreePath>> keptLeaves, Counts counts)
        {
            while (_pending.Count > 0) DeleteLast(address, writer, keptLeaves, counts);
        }

        /// <summary>Deletes the last waiting bucket, unless a leaf flat cannot reproduce, from a deeper column, is below it.</summary>
        private void DeleteLast(in ValueHash256 address, BatchWriter writer, Dictionary<ValueHash256, List<TreePath>> keptLeaves, Counts counts)
        {
            (TreePath path, byte[] key, int length) = _pending[^1];
            _pending.RemoveAt(_pending.Count - 1);

            List<TreePath>? kept;
            lock (keptLeaves) keptLeaves.TryGetValue(address, out kept);
            if (kept is not null && kept.Exists(leaf => IsUnder(leaf, path))) return;

            writer.Delete(key);
            counts.Changed++;
            counts.ChangedBytes += length;
        }

        public void Dispose() => Cursor.Dispose();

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

    /// <summary>A forward cursor over one account's non-zero flat slot keys, holding the next window of them.</summary>
    /// <remarks>Answers counts for ranges whose lower bounds never decrease, as the stored nodes of an account come.</remarks>
    private sealed class AccountCursor : IDisposable
    {
        private const int SlotKeyLength = AddressPrefixLength + 32 + AddressSuffixLength;

        private readonly ISortedView _view;
        private readonly byte[] _suffix;
        private readonly ValueHash256[] _window;
        private int _head, _count;
        private bool _done;

        public AccountCursor(ISortedKeyValueStore storage, in ValueHash256 address, int window)
        {
            Span<byte> first = stackalloc byte[SlotKeyLength];
            Span<byte> last = stackalloc byte[SlotKeyLength + 1];
            address.Bytes[..AddressPrefixLength].CopyTo(first);
            address.Bytes[AddressPrefixLength..(AddressPrefixLength + AddressSuffixLength)].CopyTo(first[(AddressPrefixLength + 32)..]);
            first.CopyTo(last);
            last.Slice(AddressPrefixLength, 32).Fill(byte.MaxValue);
            last[SlotKeyLength] = 0;
            _suffix = address.Bytes[AddressPrefixLength..(AddressPrefixLength + AddressSuffixLength)].ToArray();
            _window = new ValueHash256[window];
            _view = storage.GetViewBetween(first, last);
        }

        /// <summary>Counts the slots in <c>[<paramref name="lower"/>, <paramref name="upper"/>]</c>, up to the window size.</summary>
        public int Count(in ValueHash256 lower, in ValueHash256 upper)
        {
            int window = _window.Length;
            while (_count > 0 && _window[_head].CompareTo(lower) < 0)
            {
                _head = (_head + 1) % window;
                _count--;
            }

            while (_count < window && !_done)
            {
                if (!TryNext(out ValueHash256 slot))
                {
                    _done = true;
                    break;
                }

                if (slot.CompareTo(lower) < 0) continue;
                _window[(_head + _count) % window] = slot;
                _count++;
            }

            int count = 0;
            while (count < _count && _window[(_head + count) % window].CompareTo(upper) <= 0) count++;
            return count;
        }

        private bool TryNext(out ValueHash256 slot)
        {
            while (_view.MoveNext())
            {
                ReadOnlySpan<byte> key = _view.CurrentKey;
                // A zero-valued flat slot is not in the trie.
                if (key.Length != SlotKeyLength || !key[(AddressPrefixLength + 32)..].SequenceEqual(_suffix) || _view.CurrentValue.WithoutLeadingZeros().IsEmpty) continue;
                slot = new ValueHash256(key.Slice(AddressPrefixLength, 32));
                return true;
            }

            slot = default;
            return false;
        }

        public void Dispose() => _view.Dispose();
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
