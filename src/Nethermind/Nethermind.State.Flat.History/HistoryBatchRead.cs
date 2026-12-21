// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using Nethermind.Core;

namespace Nethermind.State.Flat.History;

/// <summary>Finds, for each of many keys, the first history row of the key at or after a block suffix, with one
/// multi-range scan over the column.</summary>
internal static class HistoryBatchRead
{
    private const int BlockBytes = sizeof(ulong);

    /// <param name="store">The history column.</param>
    /// <param name="keys">The flat keys, <paramref name="keyLength"/> bytes each, ascending and distinct.</param>
    /// <param name="lowerSuffix">The block suffix each key's range starts at.</param>
    /// <param name="upperSuffix">The suffix each key's exclusive range end has; longer than <see cref="BlockBytes"/> or above every block suffix.</param>
    /// <param name="values">Receives each found value at <c>index * valueStride</c>.</param>
    /// <param name="lengths">Receives each value length, -1 where the key has no row in its range.</param>
    /// <param name="suffixes">Receives the block suffix of each found row, raw as stored.</param>
    /// <exception cref="StateUnavailableException">A value is longer than <paramref name="valueStride"/>.</exception>
    public static void Read(ISortedKeyValueStore store, ReadOnlySpan<byte> keys, int keyLength, ulong lowerSuffix,
        ReadOnlySpan<byte> upperSuffix, Span<byte> values, int valueStride, Span<int> lengths, Span<ulong> suffixes, bool useAsyncIo)
    {
        int count = keys.Length / keyLength;
        int lowerLength = keyLength + BlockBytes;
        int upperLength = keyLength + upperSuffix.Length;
        byte[] bounds = ArrayPool<byte>.Shared.Rent(count * (lowerLength + upperLength));
        KeyRange[] ranges = ArrayPool<KeyRange>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> key = keys.Slice(i * keyLength, keyLength);
                int offset = i * (lowerLength + upperLength);
                Span<byte> lower = bounds.AsSpan(offset, lowerLength);
                key.CopyTo(lower);
                BinaryPrimitives.WriteUInt64BigEndian(lower[keyLength..], lowerSuffix);
                Span<byte> upper = bounds.AsSpan(offset + lowerLength, upperLength);
                key.CopyTo(upper);
                upperSuffix.CopyTo(upper[keyLength..]);
                ranges[i] = new KeyRange(bounds.AsMemory(offset, lowerLength), bounds.AsMemory(offset + lowerLength, upperLength));
            }

            using IMultiRangeView view = store.GetMultiRangeView(ranges.AsMemory(0, count), useAsyncIo);
            for (int i = 0; i < count; i++)
            {
                view.MoveNextRange();
                lengths[i] = -1;
                if (!view.MoveNext()) continue;

                ReadOnlySpan<byte> found = view.CurrentKey;
                if (found.Length != lowerLength || !found[..keyLength].SequenceEqual(keys.Slice(i * keyLength, keyLength))) continue;

                ReadOnlySpan<byte> value = view.CurrentValue;
                suffixes[i] = BinaryPrimitives.ReadUInt64BigEndian(found[keyLength..]);
                if (value.Length > valueStride)
                    throw new StateUnavailableException(
                        $"History value of {value.Length} bytes exceeds the {valueStride}-byte encoder maximum - the row is corrupt; resync the flatHistory database.");

                value.CopyTo(values.Slice(i * valueStride, valueStride));
                lengths[i] = value.Length;
            }
        }
        finally
        {
            ArrayPool<KeyRange>.Shared.Return(ranges, clearArray: true);
            ArrayPool<byte>.Shared.Return(bounds);
        }
    }
}
