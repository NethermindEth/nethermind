// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Rewrites the trie columns of a <see cref="FlatLayout.Flat"/> DB from one <see cref="FlatTrieLayout"/> to one that elides
/// more: deletes storage leaves and storage bucket nodes, and replaces state leaves with their stubs.
/// </summary>
/// <remarks>
/// Each phase streams a node column in key order, with no point read per node. Storage nodes come in ascending path order
/// per account within each 4-byte address prefix, so one forward cursor per account over its flat slots answers every
/// node's slot count with a window of the next bucket size + 1 slot keys. Partitions by the first key byte run in
/// parallel. The columns are written directly, so it runs only at startup, before any reader or batch, and with the trie
/// node log off.
/// </remarks>
public sealed class FlatTrieLayoutConverter(IColumnsDb<FlatDbColumns> db, ILogManager logManager)
{
    private const int AddressPrefixLength = BasePersistence.StoragePrefixPortion;
    private const int AddressLength = 20;
    private const int AddressSuffixLength = AddressLength - AddressPrefixLength;
    private const int ShortPathLength = 8;
    private const int TopPathLength = 3;
    private const int ShortStorageKeyLength = AddressPrefixLength + ShortPathLength + AddressSuffixLength;
    private const int FullStorageKeyLength = 1 + AddressPrefixLength + 32 + 1 + AddressSuffixLength;
    private const int FullStateKeyLength = 1 + 32 + 1;
    private const int SlotKeyLength = AddressPrefixLength + 32 + AddressSuffixLength;
    private const int WritesPerBatch = 100_000;
    private const byte StateFallbackPrefix = 0;
    private const byte StorageFallbackPrefix = 1;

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

        // Recorded first: reads in the new layout use a node still stored as it is, so a DB left half converted by a crash is
        // still consistent, only larger.
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        BasePersistence.WriteTrieLayout(metadata, to);
        metadata.FlushOrThrow();

        if (to.ElidedStorageSlots > from.ElidedStorageSlots)
        {
            Run("storage nodes", () => ConvertStorage(to.ElidedStorageSlots, cancellationToken), FlatDbColumns.StorageNodes, FlatDbColumns.FallbackNodes);
        }

        if (to.ElideStateLeaves && !from.ElideStateLeaves)
        {
            Run("state leaves", () => ConvertState(cancellationToken), FlatDbColumns.StateTopNodes, FlatDbColumns.StateNodes, FlatDbColumns.FallbackNodes);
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

    private Counts ConvertStorage(int bucketSlots, CancellationToken cancellationToken)
    {
        ISortedKeyValueStore storage = (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage);
        IDb storageNodes = db.GetColumnDb(FlatDbColumns.StorageNodes);
        Counts total = new();
        Lock totalLock = new();
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount },
            first =>
            {
                Counts counts = ScanShortStorageKeys(storage, storageNodes, (byte)first, bucketSlots, cancellationToken);
                lock (totalLock) total.Add(counts);
            });
        total.Add(ScanFullStorageKeys(storage, db.GetColumnDb(FlatDbColumns.FallbackNodes), bucketSlots, cancellationToken));
        return total;
    }

    private static Counts ScanShortStorageKeys(ISortedKeyValueStore storage, IDb nodes, byte first, int bucketSlots, CancellationToken cancellationToken)
    {
        Counts counts = new();
        Dictionary<ValueHash256, AccountCursor> cursors = [];
        uint group = uint.MaxValue;
        using BatchWriter writer = new(nodes);
        try
        {
            using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween([first], UpperBoundOfFirstByte(first));
            while (view.MoveNext())
            {
                ReadOnlySpan<byte> key = view.CurrentKey;
                if (key.Length != ShortStorageKeyLength) continue;

                uint prefix = BinaryPrimitives.ReadUInt32BigEndian(key);
                if (prefix != group)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    DisposeAll(cursors);
                    group = prefix;
                }

                ValueHash256 address = default;
                key[..AddressPrefixLength].CopyTo(address.BytesAsSpan);
                key[(AddressPrefixLength + ShortPathLength)..].CopyTo(address.BytesAsSpan[AddressPrefixLength..AddressLength]);
                TreePath path = TreePath.DecodeWith8Byte(key[AddressPrefixLength..(AddressPrefixLength + ShortPathLength)]);
                bool elide = IsStorageElided(storage, cursors, address, path, view.CurrentValue, bucketSlots);
                if (counts.Record(view.CurrentValue.Length, elide)) writer.Delete(key);
            }
        }
        finally
        {
            DisposeAll(cursors);
        }

        return counts;
    }

    private static Counts ScanFullStorageKeys(ISortedKeyValueStore storage, IDb nodes, int bucketSlots, CancellationToken cancellationToken)
    {
        Counts counts = new();
        Dictionary<ValueHash256, AccountCursor> cursors = [];
        using BatchWriter writer = new(nodes);
        try
        {
            using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween([StorageFallbackPrefix], [StorageFallbackPrefix + 1]);
            while (view.MoveNext())
            {
                ReadOnlySpan<byte> key = view.CurrentKey;
                if (key.Length != FullStorageKeyLength) continue;
                cancellationToken.ThrowIfCancellationRequested();

                ValueHash256 address = default;
                key[1..(1 + AddressPrefixLength)].CopyTo(address.BytesAsSpan);
                key[(FullStorageKeyLength - AddressSuffixLength)..].CopyTo(address.BytesAsSpan[AddressPrefixLength..AddressLength]);
                TreePath path = new(new ValueHash256(key.Slice(1 + AddressPrefixLength, 32)), key[1 + AddressPrefixLength + 32]);

                // Keys interleave accounts sharing an address prefix by path, so a cursor is opened per node.
                DisposeAll(cursors);
                bool elide = IsStorageElided(storage, cursors, address, path, view.CurrentValue, bucketSlots);
                if (counts.Record(view.CurrentValue.Length, elide)) writer.Delete(key);
            }
        }
        finally
        {
            DisposeAll(cursors);
        }

        return counts;
    }

    /// <summary>Whether the storage node is a leaf or, with buckets, a node over one to <paramref name="bucketSlots"/> flat slots.</summary>
    private static bool IsStorageElided(ISortedKeyValueStore storage, Dictionary<ValueHash256, AccountCursor> cursors, in ValueHash256 address, in TreePath path,
        ReadOnlySpan<byte> rlp, int bucketSlots)
    {
        if (StorageLeafElision.IsLeaf(rlp)) return true;
        if (bucketSlots <= 1) return false;

        if (!cursors.TryGetValue(address, out AccountCursor? cursor)) cursors[address] = cursor = new AccountCursor(storage, address, bucketSlots + 1);
        return cursor.Count(path.ToLowerBoundPath(), path.ToUpperBoundPath()) is var slots && slots >= 1 && slots <= bucketSlots;
    }

    private Counts ConvertState(CancellationToken cancellationToken)
    {
        Counts total = new();
        Lock totalLock = new();
        IDb stateNodes = db.GetColumnDb(FlatDbColumns.StateNodes);
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount },
            first =>
            {
                Counts counts = StubStateLeaves(stateNodes, [(byte)first], UpperBoundOfFirstByte((byte)first), ShortPathLength,
                    static key => TreePath.DecodeWith8Byte(key), cancellationToken);
                lock (totalLock) total.Add(counts);
            });
        total.Add(StubStateLeaves(db.GetColumnDb(FlatDbColumns.StateTopNodes), [], AboveEveryKey, TopPathLength,
            static key => DecodeTopPath(key), cancellationToken));
        total.Add(StubStateLeaves(db.GetColumnDb(FlatDbColumns.FallbackNodes), [StateFallbackPrefix], [StateFallbackPrefix + 1], FullStateKeyLength,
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
        long scanned = 0;
        while (view.MoveNext())
        {
            ReadOnlySpan<byte> key = view.CurrentKey;
            if (key.Length != keyLength) continue;
            if ((++scanned & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

            ReadOnlySpan<byte> rlp = view.CurrentValue;
            bool isLeaf = StorageLeafElision.IsLeaf(rlp);
            if (!counts.Record(rlp.Length, isLeaf)) continue;

            StateLeafElision.WriteStub(decodePath(key), rlp, stub);
            counts.ChangedBytes -= stub.Length;
            writer.Put(key, stub);
        }

        return counts;
    }

    private static TreePath DecodeTopPath(ReadOnlySpan<byte> key)
    {
        Span<byte> pathBytes = stackalloc byte[32];
        key[..TopPathLength].CopyTo(pathBytes);
        int length = pathBytes[TopPathLength - 1] & 0x0f;
        pathBytes[TopPathLength - 1] &= 0xf0;
        return new TreePath(new ValueHash256(pathBytes), length);
    }

    /// <summary>A key above every key starting with <paramref name="first"/>, below every key starting with the next byte.</summary>
    private static byte[] UpperBoundOfFirstByte(byte first) => first == byte.MaxValue ? AboveEveryKey : [(byte)(first + 1)];

    private static void DisposeAll(Dictionary<ValueHash256, AccountCursor> cursors)
    {
        foreach (AccountCursor cursor in cursors.Values) cursor.Dispose();
        cursors.Clear();
    }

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

    /// <summary>A forward cursor over one account's flat slot keys, holding the next window of them.</summary>
    /// <remarks>Answers counts for ranges whose lower bounds never decrease, as the stored nodes of an account come.</remarks>
    private sealed class AccountCursor : IDisposable
    {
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
            address.Bytes[AddressPrefixLength..AddressLength].CopyTo(first[(AddressPrefixLength + 32)..]);
            first.CopyTo(last);
            last.Slice(AddressPrefixLength, 32).Fill(byte.MaxValue);
            last[SlotKeyLength] = 0;
            _suffix = address.Bytes[AddressPrefixLength..AddressLength].ToArray();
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
                if (key.Length != SlotKeyLength || !key[(AddressPrefixLength + 32)..].SequenceEqual(_suffix)) continue;
                slot = new ValueHash256(key.Slice(AddressPrefixLength, 32));
                return true;
            }

            slot = default;
            return false;
        }

        public void Dispose() => _view.Dispose();
    }
}
