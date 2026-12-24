// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Experimental: rewrites the flat storage column of a <see cref="FlatLayout.Flat"/> DB from split keys
/// (<c>addrHash[0..4] | slot | addrHash[4..20]</c>) to full-address keys (<c>addrHash[0..20] | slot</c>), so that a
/// <see cref="FlatTrieLayoutConverter"/> run after it can elide the storage leaves.
/// </summary>
/// <remarks>
/// <para>
/// Both shapes start with the same 4 address bytes, so the column is split into ranges of that prefix, rewritten in
/// parallel. Each range streams its old keys and gives the new ones, in order, to an
/// <see cref="IRangeReplaceableKeyValueStore"/> writer, which replaces the whole range on commit; old and new keys have the
/// same length and share the key space, so they never coexist in the column.
/// </para>
/// <para>
/// Inside one 4-byte prefix, the slots of one account are in slot order in both shapes. A prefix group with one account is
/// passed through as it is read; a group with several is sorted in memory, and one too large for the buffer is written
/// account by account, re-reading the group once per account.
/// </para>
/// <para>
/// It runs only at startup, before any reader or batch. The rewrite is recorded as pending first, and a DB left with a
/// pending rewrite is refused by <see cref="FlatTrieLayout.Resolve"/>; it is not resumed.
/// </para>
/// </remarks>
/// <param name="maxBufferedEntries">The most slots of one 4-byte prefix sorted in memory; a larger group is written account by account.</param>
public sealed class FlatStorageKeyConverter(IColumnsDb<FlatDbColumns> db, ILogManager logManager, int maxBufferedEntries = FlatStorageKeyConverter.DefaultMaxBufferedEntries)
{
    private const int PartitionBits = 10;
    private const int Partitions = 1 << PartitionBits;
    private const int PrefixLength = BasePersistence.StoragePrefixPortion;
    private const int SlotLength = 32;
    private const int SuffixLength = 16;
    private const int KeyLength = BaseFlatPersistence.StorageKeyLength;
    internal const int DefaultMaxBufferedEntries = 1 << 18;

    // Longer than any storage key, so every key sorts below it.
    private static readonly byte[] AboveEveryKey = [.. Enumerable.Repeat(byte.MaxValue, 64)];

    private readonly ILogger _logger = logManager.GetClassLogger<FlatStorageKeyConverter>();

    /// <summary>Rewrites the storage keys, records <paramref name="from"/> with full-address keys and compacts the column.</summary>
    /// <returns>The layout now recorded.</returns>
    public FlatTrieLayout Convert(FlatTrieLayout from, CancellationToken cancellationToken = default)
    {
        if (from.FullAddressStorageKeys) throw new ArgumentException($"The flat DB already keys storage by the full address: {from}.", nameof(from));
        IDb storage = db.GetColumnDb(FlatDbColumns.Storage);
        // Refuse a DB this version cannot read before it is changed.
        _ = BasePersistence.ResolveSlotEncoding(db, (ISortedKeyValueStore)storage, _logger);
        if (_logger.IsInfo) _logger.Info("Rewriting flat DB storage keys to full-address keys");

        cancellationToken.ThrowIfCancellationRequested();
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        BasePersistence.WriteStorageKeyConversion(metadata, true);
        metadata.FlushOrThrow();

        Counts total = new();
        Lock totalLock = new();
        int done = 0;
        Parallel.For(0, Partitions, new ParallelOptions { CancellationToken = cancellationToken },
            partition =>
            {
                Counts counts = ConvertPartition(storage, partition, cancellationToken);
                lock (totalLock) total.Add(counts);
                int finished = Interlocked.Increment(ref done);
                if (finished % (Partitions / 16) == 0 && _logger.IsInfo)
                    _logger.Info($"Rewriting flat DB storage keys: {finished}/{Partitions} ranges");
            });

        storage.FlushOrThrow();
        FlatTrieLayout to = @from with { FullAddressStorageKeys = true };
        using (IWriteBatch batch = metadata.StartWriteBatch())
        {
            BasePersistence.WriteTrieLayout(batch, to);
            BasePersistence.WriteStorageKeyConversion(batch, false);
        }

        metadata.FlushOrThrow();

        cancellationToken.ThrowIfCancellationRequested();
        storage.Compact();

        if (_logger.IsInfo)
            _logger.Info($"Rewrote flat DB storage keys: {total.Keys:N0} slots, {total.SharedGroups:N0} prefixes shared by several accounts, " +
                $"{total.LargeGroups:N0} prefixes over the buffer");
        return to;
    }

    private Counts ConvertPartition(IDb storage, int partition, CancellationToken cancellationToken)
    {
        byte[] firstKey = PrefixKey((uint)partition << (32 - PartitionBits));
        byte[] upperKey = partition == Partitions - 1 ? AboveEveryKey : PrefixKey((uint)(partition + 1) << (32 - PartitionBits));
        try
        {
            return ConvertPartition(storage, firstKey, upperKey, streamLargeGroups: true, cancellationToken);
        }
        catch (StreamedGroupOutOfOrderException)
        {
            return ConvertPartition(storage, firstKey, upperKey, streamLargeGroups: false, cancellationToken);
        }
    }

    private Counts ConvertPartition(IDb storage, byte[] firstKey, byte[] upperKey, bool streamLargeGroups, CancellationToken cancellationToken)
    {
        ISortedKeyValueStore sorted = (ISortedKeyValueStore)storage;
        using ISortedRangeWriter writer = storage is IRangeReplaceableKeyValueStore replaceable
            ? replaceable.StartRangeReplace(firstKey, upperKey)
            : new BufferedRangeWriter(storage, firstKey, upperKey);
        PartitionRewriter rewriter = new(sorted, writer, maxBufferedEntries, streamLargeGroups, cancellationToken);
        using (ISortedView view = sorted.GetViewBetween(firstKey, upperKey))
        {
            rewriter.Run(view);
        }

        writer.Commit();
        return rewriter.Counts;
    }

    private static byte[] PrefixKey(uint prefix)
    {
        byte[] key = new byte[PrefixLength];
        BinaryPrimitives.WriteUInt32BigEndian(key, prefix);
        return key;
    }

    /// <summary>Writes <c>addrHash[0..4] | addrHash[4..20] | slot</c> from <c>addrHash[0..4] | slot | addrHash[4..20]</c>.</summary>
    private static void ToFullAddressKey(ReadOnlySpan<byte> splitKey, Span<byte> destination)
    {
        splitKey[..PrefixLength].CopyTo(destination);
        splitKey[(PrefixLength + SlotLength)..KeyLength].CopyTo(destination[PrefixLength..]);
        splitKey[PrefixLength..(PrefixLength + SlotLength)].CopyTo(destination[(PrefixLength + SuffixLength)..]);
    }

    private static ReadOnlySpan<byte> SplitSuffix(ReadOnlySpan<byte> splitKey) => splitKey[(PrefixLength + SlotLength)..KeyLength];

    private static uint Prefix(ReadOnlySpan<byte> key) => BinaryPrimitives.ReadUInt32BigEndian(key);

    private static void ValidateLength(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyLength)
            throw new InvalidConfigurationException($"Unexpected flat storage key length {key.Length}, expected {KeyLength}. The flat DB needs a resync.", -1);
    }

    /// <summary>Rewrites the prefix groups of one range, in key order.</summary>
    private sealed class PartitionRewriter(ISortedKeyValueStore storage, ISortedRangeWriter writer, int maxBufferedEntries, bool streamLargeGroups, CancellationToken cancellationToken)
    {
        private readonly int[] _offsets = new int[maxBufferedEntries + 1];
        private byte[] _arena = new byte[1 << 20];
        private readonly byte[] _firstSuffix = new byte[SuffixLength];
        private int _count;

        public Counts Counts { get; } = new();

        public void Run(ISortedView view)
        {
            bool hasCurrent = view.MoveNext();
            while (hasCurrent)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hasCurrent = RewriteGroup(view);
            }
        }

        /// <summary>Rewrites the group of the current key, and leaves the view on the first key of the next group.</summary>
        /// <returns>Whether the view has a current key.</returns>
        private bool RewriteGroup(ISortedView view)
        {
            ValidateLength(view.CurrentKey);
            uint prefix = Prefix(view.CurrentKey);
            SplitSuffix(view.CurrentKey).CopyTo(_firstSuffix);
            bool oneAccount = true;
            bool hasCurrent = true;
            while (hasCurrent)
            {
                ReadOnlySpan<byte> key = view.CurrentKey;
                ValidateLength(key);
                if (Prefix(key) != prefix) break;
                if (_count == maxBufferedEntries) return RewriteLargeGroup(view, prefix, oneAccount);

                oneAccount &= SplitSuffix(key).SequenceEqual(_firstSuffix);
                Buffer(key, view.CurrentValue);
                hasCurrent = view.MoveNext();
            }

            if (!oneAccount) Counts.SharedGroups++;
            EmitBuffered(sort: !oneAccount);
            return hasCurrent;
        }

        /// <summary>Rewrites a group that does not fit the buffer; the view is on its first key not buffered.</summary>
        private bool RewriteLargeGroup(ISortedView view, uint prefix, bool oneAccountSoFar)
        {
            Counts.LargeGroups++;
            SortedSet<byte[]> otherSuffixes = [with(Bytes.Comparer)];
            bool stream = oneAccountSoFar && streamLargeGroups;
            if (stream)
            {
                // Assumes the group holds one account, which is all but certain: the slots of the first account go out as
                // read, and any other account is written after it. One with a lower address needs a retry of the range.
                EmitBuffered(sort: false);
            }
            else
            {
                for (int i = 0; i < _count; i++) otherSuffixes.Add(BufferedKey(i)[PrefixLength..(PrefixLength + SuffixLength)].ToArray());
                _count = 0;
                _offsets[0] = 0;
            }

            Span<byte> newKey = stackalloc byte[KeyLength];
            byte[] lastOther = [];
            bool hasCurrent = true;
            while (hasCurrent)
            {
                ReadOnlySpan<byte> key = view.CurrentKey;
                ValidateLength(key);
                if (Prefix(key) != prefix) break;

                ReadOnlySpan<byte> suffix = SplitSuffix(key);
                if (stream && suffix.SequenceEqual(_firstSuffix))
                {
                    ToFullAddressKey(key, newKey);
                    Add(newKey, view.CurrentValue);
                }
                else if (!suffix.SequenceEqual(lastOther))
                {
                    lastOther = suffix.ToArray();
                    otherSuffixes.Add(lastOther);
                }

                hasCurrent = view.MoveNext();
            }

            if (otherSuffixes.Count == 0) return hasCurrent;
            if (stream && otherSuffixes.Min!.AsSpan().SequenceCompareTo(_firstSuffix) < 0) throw new StreamedGroupOutOfOrderException();
            if (stream || otherSuffixes.Count > 1) Counts.SharedGroups++;
            foreach (byte[] suffix in otherSuffixes) EmitAccount(prefix, suffix);
            return hasCurrent;
        }

        /// <summary>Writes the slots of one account of a group, read again from the column.</summary>
        private void EmitAccount(uint prefix, byte[] suffix)
        {
            byte[] upper = prefix == uint.MaxValue ? AboveEveryKey : PrefixKey(prefix + 1);
            Span<byte> newKey = stackalloc byte[KeyLength];
            using ISortedView view = storage.GetViewBetween(PrefixKey(prefix), upper);
            while (view.MoveNext())
            {
                ReadOnlySpan<byte> key = view.CurrentKey;
                ValidateLength(key);
                if (!SplitSuffix(key).SequenceEqual(suffix)) continue;

                ToFullAddressKey(key, newKey);
                Add(newKey, view.CurrentValue);
            }
        }

        private void Buffer(ReadOnlySpan<byte> splitKey, ReadOnlySpan<byte> value)
        {
            int start = _offsets[_count];
            int end = start + KeyLength + value.Length;
            if (end > _arena.Length) Array.Resize(ref _arena, Math.Max(_arena.Length * 2, end));

            ToFullAddressKey(splitKey, _arena.AsSpan(start, KeyLength));
            value.CopyTo(_arena.AsSpan(start + KeyLength));
            _offsets[++_count] = end;
        }

        private ReadOnlySpan<byte> BufferedKey(int index) => _arena.AsSpan(_offsets[index], KeyLength);

        private ReadOnlySpan<byte> BufferedValue(int index) => _arena.AsSpan(_offsets[index] + KeyLength, _offsets[index + 1] - _offsets[index] - KeyLength);

        private void EmitBuffered(bool sort)
        {
            if (!sort)
            {
                for (int i = 0; i < _count; i++) Add(BufferedKey(i), BufferedValue(i));
            }
            else
            {
                int[] order = new int[_count];
                for (int i = 0; i < order.Length; i++) order[i] = i;
                Array.Sort(order, (a, b) => BufferedKey(a).SequenceCompareTo(BufferedKey(b)));
                foreach (int i in order) Add(BufferedKey(i), BufferedValue(i));
            }

            _count = 0;
            _offsets[0] = 0;
        }

        private void Add(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            writer.Add(key, value);
            Counts.Keys++;
        }
    }

    /// <summary>Replaces a range of a store that cannot ingest sorted files: buffers the entries, removes the range and writes them.</summary>
    private sealed class BufferedRangeWriter(IDb store, byte[] firstKey, byte[] upperKey) : ISortedRangeWriter
    {
        private readonly List<(byte[] Key, byte[] Value)> _entries = [];

        public void Add(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            if (_entries.Count > 0 && _entries[^1].Key.AsSpan().SequenceCompareTo(key) >= 0)
                throw new InvalidOperationException("Keys must be added in strictly ascending order.");
            _entries.Add((key.ToArray(), value.ToArray()));
        }

        public void Commit()
        {
            ((IRangeRemovableKeyValueStore)store).RemoveRange(firstKey, upperKey);
            using IWriteBatch batch = store.StartWriteBatch();
            foreach ((byte[] key, byte[] value) in _entries) batch.PutSpan(key, value);
        }

        public void Dispose() { }
    }

    private sealed class StreamedGroupOutOfOrderException : Exception;

    private sealed class Counts
    {
        public long Keys, SharedGroups, LargeGroups;

        public void Add(Counts other)
        {
            Keys += other.Keys;
            SharedGroups += other.SharedGroups;
            LargeGroups += other.LargeGroups;
        }
    }
}
