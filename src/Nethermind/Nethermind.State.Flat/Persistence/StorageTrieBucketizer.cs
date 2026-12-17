// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Prototype: deletes every stored storage trie node whose subtree holds at most <see cref="StorageTrieBuckets.MaxSlots"/>
/// slots, then compacts the trie node columns, so a freshly synced database holds no bucket nodes.
/// </summary>
/// <remarks>
/// Sync writes flat ranges and nodes out of order, so it cannot tell a bucket on write; this pass runs once the synced
/// state is complete. It is a merge, not a seek per node: per account, the stored nodes come in ascending lower-bound
/// order, so one forward cursor over the account's flat slots answers every node's count with a window of the next
/// <see cref="StorageTrieBuckets.MaxSlots"/> + 1 slot keys. Partitions by the first address byte run in parallel.
/// Only the <see cref="FlatLayout.Flat"/> key layout is handled, and only while the trie node log is off, as the pass
/// writes the columns directly.
/// </remarks>
public sealed class StorageTrieBucketizer(IColumnsDb<FlatDbColumns> db, IFlatDbConfig config, ILogManager logManager)
{
    private const int AddressPrefixLength = BasePersistence.StoragePrefixPortion;
    private const int AddressLength = 20;
    private const int AddressSuffixLength = AddressLength - AddressPrefixLength;
    private const int ShortPathLength = 8;
    private const int ShortNodeKeyLength = AddressPrefixLength + ShortPathLength + AddressSuffixLength;
    private const int FullNodeKeyLength = 1 + AddressPrefixLength + 32 + 1 + AddressSuffixLength;
    private const int SlotKeyLength = AddressPrefixLength + 32 + AddressSuffixLength;
    private const int Window = StorageTrieBuckets.MaxSlots + 1;
    private const int DeletesPerBatch = 100_000;

    private readonly ILogger _logger = logManager.GetClassLogger<StorageTrieBucketizer>();

    /// <summary>The outcome of one pass.</summary>
    public readonly record struct Result(long Nodes, long Deleted, long DeletedBytes, long Empty, long KeptBytes, TimeSpan PassTime, TimeSpan CompactTime);

    public bool IsSupported => config.Layout == FlatLayout.Flat && !config.TrieNodeLogEnabled;

    /// <summary>Deletes the stored bucket nodes and compacts the storage trie node columns.</summary>
    /// <returns>The counts, or null when the layout is not supported.</returns>
    public Result? Run(CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            if (_logger.IsInfo) _logger.Info($"TrieBuckets bucketize skipped: layout {config.Layout}, trie node log {config.TrieNodeLogEnabled}");
            return null;
        }

        if (_logger.IsInfo) _logger.Info("TrieBuckets bucketize started");
        long start = Stopwatch.GetTimestamp();
        ISortedKeyValueStore storage = (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage);
        IDb storageNodes = db.GetColumnDb(FlatDbColumns.StorageNodes);
        IDb fallbackNodes = db.GetColumnDb(FlatDbColumns.FallbackNodes);

        Counts total = new();
        Lock totalLock = new();
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount },
            first =>
            {
                Counts counts = ScanShortKeys(storage, storageNodes, (byte)first, cancellationToken);
                lock (totalLock) total.Add(counts);
            });
        total.Add(ScanFullKeys(storage, fallbackNodes, cancellationToken));
        TimeSpan passTime = Stopwatch.GetElapsedTime(start);

        // Reads during sync recorded stored bucket nodes as not buckets.
        StorageTrieBuckets.ResetNotBucketCache();
        StorageTrieBuckets.InvalidateBucketBounds();

        long compactStart = Stopwatch.GetTimestamp();
        storageNodes.Compact();
        fallbackNodes.Compact();
        TimeSpan compactTime = Stopwatch.GetElapsedTime(compactStart);

        Result result = new(total.Nodes, total.Deleted, total.DeletedBytes, total.Empty, total.KeptBytes, passTime, compactTime);
        if (_logger.IsInfo)
            _logger.Info($"TrieBuckets bucketize nodes={result.Nodes} deleted={result.Deleted} deletedBytes={result.DeletedBytes} " +
                $"kept={result.Nodes - result.Deleted} keptBytes={result.KeptBytes} emptyKept={result.Empty} " +
                $"passTime={result.PassTime} compactTime={result.CompactTime}");
        return result;
    }

    private static Counts ScanShortKeys(ISortedKeyValueStore storage, IDb nodes, byte first, CancellationToken cancellationToken)
    {
        Counts counts = new();
        Span<byte> lastKey = stackalloc byte[ShortNodeKeyLength + 1];
        if (first == byte.MaxValue) lastKey.Fill(byte.MaxValue);
        else lastKey[0] = (byte)(first + 1);
        ReadOnlySpan<byte> upper = first == byte.MaxValue ? lastKey : lastKey[..1];

        Dictionary<ValueHash256, AccountCursor> cursors = [];
        uint group = uint.MaxValue;
        IWriteBatch batch = nodes.StartWriteBatch();
        int pending = 0;
        try
        {
            using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween([first], upper);
            while (view.MoveNext())
            {
                ReadOnlySpan<byte> key = view.CurrentKey;
                if (key.Length != ShortNodeKeyLength) continue;

                uint prefix = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(key);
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

                if (!cursors.TryGetValue(address, out AccountCursor? cursor)) cursors[address] = cursor = new AccountCursor(storage, address);
                if (counts.Record(cursor.Count(path.ToLowerBoundPath(), path.ToUpperBoundPath()), view.CurrentValue.Length))
                {
                    batch.Set(key, null);
                    if (++pending == DeletesPerBatch)
                    {
                        batch.Dispose();
                        batch = nodes.StartWriteBatch();
                        pending = 0;
                    }
                }
            }
        }
        finally
        {
            DisposeAll(cursors);
            batch.Dispose();
        }

        return counts;
    }

    private static Counts ScanFullKeys(ISortedKeyValueStore storage, IDb nodes, CancellationToken cancellationToken)
    {
        Counts counts = new();
        using IWriteBatch batch = nodes.StartWriteBatch();
        using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween([1], [2]);
        while (view.MoveNext())
        {
            ReadOnlySpan<byte> key = view.CurrentKey;
            if (key.Length != FullNodeKeyLength) continue;
            cancellationToken.ThrowIfCancellationRequested();

            ValueHash256 address = default;
            key[1..(1 + AddressPrefixLength)].CopyTo(address.BytesAsSpan);
            key[(FullNodeKeyLength - AddressSuffixLength)..].CopyTo(address.BytesAsSpan[AddressPrefixLength..AddressLength]);
            TreePath path = new(new ValueHash256(key.Slice(1 + AddressPrefixLength, 32)), key[1 + AddressPrefixLength + 32]);

            using AccountCursor cursor = new(storage, address);
            if (counts.Record(cursor.Count(path.ToLowerBoundPath(), path.ToUpperBoundPath()), view.CurrentValue.Length)) batch.Set(key, null);
        }

        return counts;
    }

    private static void DisposeAll(Dictionary<ValueHash256, AccountCursor> cursors)
    {
        foreach (AccountCursor cursor in cursors.Values) cursor.Dispose();
        cursors.Clear();
    }

    private sealed class Counts
    {
        public long Nodes, Deleted, DeletedBytes, Empty, KeptBytes;

        /// <returns>Whether the node is a bucket to delete.</returns>
        public bool Record(int slots, int length)
        {
            Nodes++;
            if (slots is >= 1 and <= StorageTrieBuckets.MaxSlots)
            {
                Deleted++;
                DeletedBytes += length;
                return true;
            }

            if (slots == 0) Empty++;
            KeptBytes += length;
            return false;
        }

        public void Add(Counts other)
        {
            Nodes += other.Nodes;
            Deleted += other.Deleted;
            DeletedBytes += other.DeletedBytes;
            Empty += other.Empty;
            KeptBytes += other.KeptBytes;
        }
    }

    /// <summary>A forward cursor over one account's flat slot keys, holding the next <see cref="Window"/> of them.</summary>
    /// <remarks>Answers counts for ranges whose lower bounds never decrease, as the stored nodes of an account come.</remarks>
    private sealed class AccountCursor : IDisposable
    {
        private readonly ISortedView _view;
        private readonly byte[] _suffix;
        private readonly ValueHash256[] _window = new ValueHash256[Window];
        private int _head, _count;
        private bool _done;

        public AccountCursor(ISortedKeyValueStore storage, in ValueHash256 address)
        {
            Span<byte> first = stackalloc byte[SlotKeyLength];
            Span<byte> last = stackalloc byte[SlotKeyLength + 1];
            address.Bytes[..AddressPrefixLength].CopyTo(first);
            address.Bytes[AddressPrefixLength..AddressLength].CopyTo(first[(AddressPrefixLength + 32)..]);
            first.CopyTo(last);
            last.Slice(AddressPrefixLength, 32).Fill(byte.MaxValue);
            last[SlotKeyLength] = 0;
            _suffix = address.Bytes[AddressPrefixLength..AddressLength].ToArray();
            _view = storage.GetViewBetween(first, last);
        }

        /// <summary>Counts the slots in <c>[<paramref name="lower"/>, <paramref name="upper"/>]</c>, up to <see cref="Window"/>.</summary>
        public int Count(in ValueHash256 lower, in ValueHash256 upper)
        {
            while (_count > 0 && _window[_head].CompareTo(lower) < 0)
            {
                _head = (_head + 1) % Window;
                _count--;
            }

            while (_count < Window && !_done)
            {
                if (!TryNext(out ValueHash256 slot))
                {
                    _done = true;
                    break;
                }

                if (slot.CompareTo(lower) < 0) continue;
                _window[(_head + _count) % Window] = slot;
                _count++;
            }

            int count = 0;
            while (count < _count && _window[(_head + count) % Window].CompareTo(upper) <= 0) count++;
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
