// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Extensions;

namespace Nethermind.Db.LogIndex;

public partial class LogIndexStorage
{
    /// <summary>The most distinct keys that one prepared scan reads; more keys get more scans, one after another.</summary>
    internal int MultiScanMaxKeys { get; set; } = 64;

    /// <summary>The most compressed bytes that one prepared scan reads up front from each table file.</summary>
    internal long MultiScanMaxReadAheadBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>The most block numbers that one <see cref="GetEnumerators"/> call reads up front, over all its keys.</summary>
    internal int MultiScanMaxBufferedBlocks { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// Gets one enumerator per key, in the order of <paramref name="keys"/>, of block numbers between
    /// <paramref name="from"/> and <paramref name="to"/> where the key has occurred.
    /// </summary>
    /// <param name="topicIndex">The topic position of the keys, or null when the keys are addresses.</param>
    /// <param name="keys">The address or topic bytes.</param>
    /// <remarks>
    /// With <see cref="ILogIndexConfig.UseMultiScan"/>, the postings of the keys are read eagerly: a prepared
    /// multi-range scan per <see cref="MultiScanMaxKeys"/> keys covers, per key, the chunks that start in
    /// <c>[from, to]</c> and the forward-merge key, and one shared view finds the chunk each key's range starts in.
    /// When a scan stops at <see cref="MultiScanMaxReadAheadBytes"/>, or the postings would pass
    /// <see cref="MultiScanMaxBufferedBlocks"/>, the remaining keys get the enumerators of <see cref="GetEnumerator(int?, byte[], int, int)"/>,
    /// which read their chunks one by one.
    /// </remarks>
    public IEnumerator<int>[] GetEnumerators(int? topicIndex, IReadOnlyList<byte[]> keys, int from, int to)
    {
        if (from < 0) from = 0;
        if (to < from) throw new ArgumentException("To must be greater or equal to from.", nameof(to));

        IEnumerator<int>[] enumerators = new IEnumerator<int>[keys.Count];
        if (_useMultiScan && keys.Count > 1 && GetDb(topicIndex) is ISortedKeyValueStore db)
            ReadPostings(db, keys, from, to, enumerators);

        for (int i = 0; i < enumerators.Length; i++)
            enumerators[i] ??= GetEnumerator(topicIndex, keys[i], from, to);

        return enumerators;
    }

    /// <summary>Sets the enumerators of the keys whose postings fit in the caps, and leaves the others null.</summary>
    private void ReadPostings(ISortedKeyValueStore db, IReadOnlyList<byte[]> keys, int from, int to, IEnumerator<int>[] enumerators)
    {
        byte[][] sorted = new byte[keys.Count][];
        for (int i = 0; i < sorted.Length; i++) sorted[i] = keys[i];
        Array.Sort(sorted, Bytes.Comparer);

        int count = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            if (count == 0 || !sorted[i].AsSpan().SequenceEqual(sorted[count - 1]))
                sorted[count++] = sorted[i];
        }

        // One snapshot for all the scans and floor views: a chunk that the compressor writes in between must not be read twice.
        using IKeyValueStoreSnapshot? snapshot = (db as IKeyValueStoreWithSnapshot)?.CreateSnapshot();
        ISortedKeyValueStore source = snapshot as ISortedKeyValueStore ?? db;

        Postings[] postings = new Postings[count];
        int read = 0;
        int[]? chunk = null;
        try
        {
            int budget = MultiScanMaxBufferedBlocks;
            while (read < count)
            {
                int end = Math.Min(count, read + MultiScanMaxKeys);
                read = ReadBatch(source, sorted, read, end, from, to, postings, ref budget, ref chunk);
                if (read < end) break;
            }
        }
        catch
        {
            foreach (Postings keyPostings in postings) keyPostings.Return();
            throw;
        }
        finally
        {
            ReturnDbValueBuffer(chunk);
        }

        // Only the key that a cap stopped at holds a part of its postings; the keys after it hold none.
        if (read < count) postings[read].Return();

        bool[] taken = new bool[read];
        for (int i = 0; i < enumerators.Length; i++)
        {
            int index = Array.BinarySearch(sorted, 0, count, keys[i], Bytes.Comparer);
            if (index >= read) continue;

            // Each enumerator returns its array when disposed, so a repeated key gets its own copy.
            enumerators[i] = new BufferedEnumerator(taken[index] ? postings[index].Copy() : postings[index]);
            taken[index] = true;
        }
    }

    /// <summary>Reads the postings of <c>sorted[start..end]</c> with one prepared scan.</summary>
    /// <returns>The index of the first key whose postings are not complete, or <paramref name="end"/>.</returns>
    private int ReadBatch(ISortedKeyValueStore db, byte[][] sorted, int start, int end, int from, int to,
        Postings[] postings, ref int budget, ref int[]? chunk)
    {
        // Chunk keys carry their first block + 1, so [from + 1, to + 2) holds the chunks starting in [from, to].
        KeyRange[] ranges = new KeyRange[(end - start) * 2];
        for (int i = start; i < end; i++)
        {
            int range = 2 * (i - start);
            ranges[range] = new(CreateRangeKey(sorted[i], (uint)from + 1), CreateRangeKey(sorted[i], (uint)to + 2));
            ranges[range + 1] = new(CreateRangeKey(sorted[i], Postfix.ForwardMerge), CreateRangeKey(sorted[i], Postfix.UpperBound));
        }

        using IMultiRangeView scan = db.GetMultiRangeView(ranges, MultiScanMaxReadAheadBytes);

        // Opened after the scan was prepared, so that the floor seeks mostly hit the data blocks it read.
        using ISortedView floorView = db.GetViewBetween(
            CreateRangeKey(sorted[start], 0), CreateRangeKey(sorted[end - 1], (uint)from + 1));
        if (floorView is not IBackwardSeekableSortedView floors)
            return start;

        for (int i = start; i < end; i++)
        {
            byte[] key = sorted[i];
            ref Postings keyPostings = ref postings[i];

            // The last chunk starting before from may still hold blocks from it on.
            if (floors.SeekBefore(CreateRangeKey(key, (uint)from)) && IsKeyOf(floors.CurrentKey, key)
                && !keyPostings.TryAppend(_compressionAlgorithm, floors.CurrentValue, from, to, ref budget, ref chunk))
                return i;

            for (int range = 0; range < 2; range++)
            {
                scan.MoveNextRange();
                while (scan.MoveNext())
                {
                    if (!keyPostings.TryAppend(_compressionAlgorithm, scan.CurrentValue, from, to, ref budget, ref chunk))
                        return i;
                }

                if (scan.Stopped) return i;
            }
        }

        return end;
    }

    private static bool IsKeyOf(ReadOnlySpan<byte> dbKey, ReadOnlySpan<byte> key) =>
        dbKey.Length == key.Length + BlockNumberSize && dbKey.StartsWith(key);

    private static byte[] CreateRangeKey(byte[] key, uint postfix)
    {
        byte[] dbKey = new byte[key.Length + BlockNumberSize];
        key.CopyTo(dbKey, 0);
        BinaryPrimitives.WriteUInt32BigEndian(dbKey.AsSpan(key.Length), postfix);
        return dbKey;
    }

    private static byte[] CreateRangeKey(byte[] key, byte[] postfix) => [.. key, .. postfix];

    /// <summary>The ascending block numbers of one key within a range, in a pooled array.</summary>
    private struct Postings
    {
        public int[]? Values;
        public int Count;

        /// <summary>Appends the blocks of a chunk that are in <c>[from, to]</c>, unless there are more than <paramref name="budget"/>.</summary>
        /// <returns>False when the blocks would pass the budget; nothing is appended then.</returns>
        public bool TryAppend(CompressionAlgorithm algorithm, ReadOnlySpan<byte> dbValue, int from, int to, ref int budget, ref int[]? chunk)
        {
            int length = ReadDbValue(algorithm, dbValue, ref chunk);
            ReadOnlySpan<int> blocks = chunk.AsSpan(0, length);

            int start = blocks.BinarySearch(from);
            if (start < 0) start = ~start;
            int end = blocks.BinarySearch(to);
            end = end < 0 ? ~end : end + 1;
            if (start >= end) return true;
            if (end - start > budget) return false;
            budget -= end - start;

            int needed = Count + end - start;
            if (Values is null || Values.Length < needed)
            {
                int[] larger = SafeArrayPool<int>.Shared.Rent(Math.Max(needed, Count * 2));
                if (Values is not null)
                {
                    Values.AsSpan(0, Count).CopyTo(larger);
                    SafeArrayPool<int>.Shared.Return(Values);
                }

                Values = larger;
            }

            blocks[start..end].CopyTo(Values.AsSpan(Count));
            Count = needed;
            return true;
        }

        public readonly Postings Copy()
        {
            if (Values is null) return default;

            int[] values = SafeArrayPool<int>.Shared.Rent(Count);
            Values.AsSpan(0, Count).CopyTo(values);
            return new Postings { Values = values, Count = Count };
        }

        public readonly void Return()
        {
            if (Values is not null) SafeArrayPool<int>.Shared.Return(Values);
        }
    }

    /// <summary>Enumerates block numbers read up front, see <see cref="GetEnumerators"/>.</summary>
    private sealed class BufferedEnumerator(Postings postings) : ISeekableIntEnumerator
    {
        private int[]? _values = postings.Values;
        private readonly int _count = postings.Count;
        private int _index = -1;

        public bool MoveNext() => _values is not null && ++_index < _count;

        /// <inheritdoc/>
        public bool SkipTo(int target)
        {
            if (_values is null || _index >= _count) return false;

            int start = Math.Max(_index, 0);
            if (_index >= 0 && _values[_index] >= target) return true;

            int found = _values.AsSpan(start, _count - start).BinarySearch(target);
            _index = start + (found < 0 ? ~found : found);
            return _index < _count;
        }

        public int Current => _values is not null && _index >= 0 && _index < _count ? _values[_index] : -1;
        object IEnumerator.Current => Current;

        public void Reset() => throw new NotSupportedException($"{nameof(BufferedEnumerator)} can not be reset.");

        public void Dispose()
        {
            if (_values is not null) SafeArrayPool<int>.Shared.Return(_values);
            _values = null;
        }
    }
}
