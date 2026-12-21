// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using Nethermind.Core.Buffers;
using Nethermind.Core.Extensions;

namespace Nethermind.Core
{
    public interface IKeyValueStore : IReadOnlyKeyValueStore, IWriteOnlyKeyValueStore
    {
        new byte[]? this[ReadOnlySpan<byte> key]
        {
            get => Get(key);
            set => Set(key, value);
        }
    }

    public interface IReadOnlyKeyValueStore
    {
        byte[]? this[ReadOnlySpan<byte> key] => Get(key);

        byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None);

        /// <summary>
        /// Return span. Must call <see cref="DangerousReleaseMemory"/> after use to avoid memory leaks.
        /// Prefer using <see cref="GetOwnedMemory"/> which handles release automatically via disposal.
        /// </summary>
        /// <param name="key">Key whose associated value should be read.</param>
        /// <param name="flags">Read behavior flags that control how the value is retrieved.</param>
        /// <returns>Can return null or empty Span on a missing key</returns>
        Span<byte> GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => Get(key, flags);

        /// <summary>
        /// Passes the value of <paramref name="key"/> to <paramref name="action"/>, borrowed for the duration of the call.
        /// </summary>
        /// <remarks>
        /// Unlike <see cref="GetSpan"/>, implementations honor <see cref="ReadFlags.HintReadAhead"/> as <see cref="Get(ReadOnlySpan{byte}, ReadFlags)"/> does.
        /// </remarks>
        /// <param name="key">Key whose associated value should be read.</param>
        /// <param name="flags">Read behavior flags that control how the value is retrieved.</param>
        /// <param name="action">Receives the value; it must not keep the span past the call.</param>
        /// <param name="arg">Passed to <paramref name="action"/>.</param>
        /// <returns>Whether the key exists, in which case its value, possibly empty, was passed to <paramref name="action"/>.</returns>
        bool TryGet<TArg>(scoped ReadOnlySpan<byte> key, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
        {
            Span<byte> value = GetSpan(key, flags);
            try
            {
                if (value.IsNull()) return false;
                action(value, arg);
                return true;
            }
            finally
            {
                DangerousReleaseMemory(value);
            }
        }

        /// <summary>
        /// Get, C-style. Write the output to <paramref name="output" /> span and return the length of written data.
        /// Cannot differentiate if the data is missing or does not exist. Throws if <paramref name="output" /> is not large enough.
        /// </summary>
        /// <param name="key">Key whose associated value should be read.</param>
        /// <param name="output">Destination buffer to receive the value bytes; must be large enough to hold the data.</param>
        /// <param name="flags">Read behavior flags that control how the value is retrieved.</param>
        /// <returns>The number of bytes written into <paramref name="output" />.</returns>
        int Get(scoped ReadOnlySpan<byte> key, Span<byte> output, ReadFlags flags = ReadFlags.None)
        {
            Span<byte> span = GetSpan(key, flags);
            try
            {
                if (span.IsNull())
                {
                    return 0;
                }
                span.CopyTo(output);
                return span.Length;
            }
            finally
            {
                DangerousReleaseMemory(span);
            }
        }

        bool KeyExists(ReadOnlySpan<byte> key)
        {
            Span<byte> span = GetSpan(key);
            bool result = !span.IsNull();
            DangerousReleaseMemory(span);
            return result;
        }

        void DangerousReleaseMemory(in ReadOnlySpan<byte> span) { }

        /// <summary>
        /// Returns a MemoryManager wrapping the value for the given key.
        /// The MemoryManager must be disposed of when done to release any underlying resources.
        /// </summary>
        /// <param name="key">Key whose associated value should be read.</param>
        /// <param name="flags">Read behavior flags that control how the value is retrieved.</param>
        /// <returns>A MemoryManager wrapping the value or null if the key doesn't exist.</returns>
        MemoryManager<byte>? GetOwnedMemory(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            byte[]? data = Get(key, flags);
            return data is null or { Length: 0 } ? null : ArrayMemoryManager.From(data);
        }
    }

    public interface IReadOnlyNativeKeyValueStore
    {
        /// <summary>
        /// Return span. Must call `DangerousReleaseSlice` or there can be some leak.
        /// </summary>
        /// <param name="key"></param>
        /// <returns>Can return null or empty Span on missing key</returns>
        ReadOnlySpan<byte> GetNativeSlice(scoped ReadOnlySpan<byte> key, out IntPtr handle, ReadFlags flags = ReadFlags.None);

        void DangerousReleaseHandle(IntPtr handle);
    }

    public interface IWriteOnlyKeyValueStore
    {
        byte[]? this[ReadOnlySpan<byte> key]
        {
            set => Set(key, value);
        }

        void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None);

        /// <summary>
        /// Some store keep the input array directly. (eg: CachingStore), and therefore passing the value by array
        /// is preferable. Unless you plan to reuse the array somehow (pool), then you'd just use span.
        /// </summary>
        public bool PreferWriteByArray => false;
        void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => Set(key, value.IsNull() ? null : value.ToArray(), flags);
        void Remove(ReadOnlySpan<byte> key) => Set(key, null);
    }

    public interface IMergeableKeyValueStore : IWriteOnlyKeyValueStore
    {
        void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None);
    }

    /// <summary>Drops a whole key range in one operation, at a cost independent of how many keys it holds.</summary>
    public interface IRangeRemovableKeyValueStore : IWriteOnlyKeyValueStore
    {
        /// <summary>Removes every key in <c>[firstKeyInclusive, lastKeyExclusive)</c>. Exact and durable, but says
        /// nothing about when their storage comes back - see <see cref="ReclaimRange"/>.</summary>
        void RemoveRange(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive);

        /// <summary>Gives back the storage still held by a range already passed to <see cref="RemoveRange"/>. Best
        /// effort: frees whole units lying entirely inside it, leaving the rest to compaction. Calling it over a
        /// range that still holds live keys is a caller error.</summary>
        void ReclaimRange(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive);
    }

    public interface ISortedKeyValueStore : IReadOnlyKeyValueStore
    {
        byte[]? FirstKey { get; }
        byte[]? LastKey { get; }

        ISortedView GetViewBetween(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive, ReadFlags flags = ReadFlags.None);

        /// <summary>Reads several ranges, in ascending order and not overlapping, through one view.</summary>
        /// <param name="ranges">The ranges to read.</param>
        /// <param name="maxReadAheadBytes">
        /// Caps the data that the store reads up front, as the store measures it; 0 means no cap. Past the cap the view
        /// stops, see <see cref="IMultiRangeView.Stopped"/>.
        /// </param>
        /// <remarks>A store may read the data of all the ranges together up front; by default each range gets its own view.</remarks>
        IMultiRangeView GetMultiRangeView(IReadOnlyList<KeyRange> ranges, long maxReadAheadBytes = 0) => new SequentialMultiRangeView(this, ranges);

        /// <summary>
        /// Finds the first <c>key</c> with <c>lowerBoundIncl &lt;= key &lt; upperBoundExcl</c>,
        /// or returns <c>false</c> when there is none.
        /// </summary>
        /// <remarks>
        /// <paramref name="keyLength"/> and <paramref name="valueLength"/> always report the stored lengths.
        /// A buffer too short for its part is left untouched instead of throwing.
        /// </remarks>
        bool TryGetCeiling(
            scoped ReadOnlySpan<byte> lowerBoundIncl, scoped ReadOnlySpan<byte> upperBoundExcl,
            Span<byte> keyBuffer, out int keyLength, Span<byte> valueBuffer, out int valueLength
        )
        {
            using ISortedView view = GetViewBetween(lowerBoundIncl, upperBoundExcl);
            if (!view.MoveNext())
            {
                keyLength = 0;
                valueLength = 0;
                return false;
            }

            ReadOnlySpan<byte> key = view.CurrentKey;
            ReadOnlySpan<byte> value = view.CurrentValue;
            keyLength = key.Length;
            valueLength = value.Length;
            key.TryCopyTo(keyBuffer);
            value.TryCopyTo(valueBuffer);
            return true;
        }
    }

    /// <summary>Provides ceiling reads whose key and value come from one point-in-time view.</summary>
    public interface ISnapshotSortedKeyValueStore : ISortedKeyValueStore
    {
        /// <summary>Finds the first key in the range using a fresh view, or the store's pinned snapshot.</summary>
        /// <remarks>Reports the stored lengths. A buffer too short for its part remains unchanged.
        /// Neither buffer changes on a miss. The lower bound is inclusive; the upper bound is exclusive.</remarks>
        bool TryGetCeilingInSnapshot(
            scoped ReadOnlySpan<byte> lowerBoundInclusive, scoped ReadOnlySpan<byte> upperBoundExclusive,
            Span<byte> keyBuffer, out int keyLength, Span<byte> valueBuffer, out int valueLength);
    }

    /// <summary>
    /// Provides the capability to create read-only snapshots of a key-value store.
    /// </summary>
    /// <remarks>
    /// Implementations expose a <see cref="IKeyValueStoreSnapshot" /> that represents a consistent,
    /// point-in-time view of the underlying store. The snapshot is not affected by subsequent writes
    /// to the parent store, but it reflects the state as it existed when <see cref="CreateSnapshot" />
    /// was called.
    /// </remarks>
    public interface IKeyValueStoreWithSnapshot
    {
        /// <summary>
        /// Creates a new read-only snapshot of the current state of the key-value store.
        /// </summary>
        /// <returns>
        /// An <see cref="IKeyValueStoreSnapshot" /> that can be used to perform read operations
        /// against a stable view of the data.
        /// </returns>
        /// <remarks>
        /// The returned snapshot must be disposed when no longer needed in order to release any
        /// resources that may be held by the underlying storage engine (for example, pinned
        /// iterators or file handles). The snapshot is guaranteed to be consistent with the
        /// state of the store at the time of creation, regardless of concurrent modifications
        /// performed afterwards.
        /// </remarks>
        IKeyValueStoreSnapshot CreateSnapshot();
    }

    /// <summary>
    /// Represents a read-only, point-in-time view of the data in an <see cref="IKeyValueStore" />.
    /// </summary>
    /// <remarks>
    /// A snapshot exposes the <see cref="IReadOnlyKeyValueStore" /> API and is isolated from
    /// subsequent mutations to the parent store. Implementations are expected to provide a
    /// consistent view of the data as it existed when the snapshot was created. Callers must
    /// dispose the snapshot via <see cref="IDisposable.Dispose" /> when finished with it to
    /// free any underlying resources.
    /// </remarks>
    public interface IKeyValueStoreSnapshot : IReadOnlyKeyValueStore, IDisposable
    {
    }

    /// <summary>
    /// Represent a sorted view of a `ISortedKeyValueStore`.
    /// </summary>
    public interface ISortedView : IDisposable
    {
        public bool StartBefore(ReadOnlySpan<byte> value);
        public bool MoveNext();
        public ReadOnlySpan<byte> CurrentKey { get; }
        public ReadOnlySpan<byte> CurrentValue { get; }
    }

    /// <summary>A key range from <see cref="First"/> (inclusive) to <see cref="Last"/> (exclusive).</summary>
    public readonly record struct KeyRange(byte[] First, byte[] Last);

    /// <summary>Iterates the ranges of <see cref="ISortedKeyValueStore.GetMultiRangeView"/> one after another.</summary>
    public interface IMultiRangeView : IDisposable
    {
        /// <summary>Moves to the next range, before its first key; false after the last range.</summary>
        bool MoveNextRange();

        /// <summary>Moves to the next key of the current range; false at its end, or when the view has <see cref="Stopped"/>.</summary>
        bool MoveNext();

        /// <summary>
        /// Whether the view stopped at its read-ahead cap. The current range and the ranges after it are then
        /// incomplete, so read them another way.
        /// </summary>
        bool Stopped { get; }

        ReadOnlySpan<byte> CurrentKey { get; }
        ReadOnlySpan<byte> CurrentValue { get; }
    }

    /// <summary>Reads each range with its own view of the store.</summary>
    public sealed class SequentialMultiRangeView(ISortedKeyValueStore store, IReadOnlyList<KeyRange> ranges) : IMultiRangeView
    {
        private int _range = -1;
        private ISortedView? _view;

        public bool MoveNextRange()
        {
            _view?.Dispose();
            _view = null;
            if (++_range >= ranges.Count) return false;
            _view = store.GetViewBetween(ranges[_range].First, ranges[_range].Last);
            return true;
        }

        public bool MoveNext() => _view!.MoveNext();
        public bool Stopped => false;
        public ReadOnlySpan<byte> CurrentKey => _view!.CurrentKey;
        public ReadOnlySpan<byte> CurrentValue => _view!.CurrentValue;
        public void Dispose() => _view?.Dispose();
    }

    /// <summary>A sorted view that can traverse preceding keys within the same view.</summary>
    public interface IReverseSortedView : ISortedView
    {
        /// <summary>Moves from a valid current key to the preceding key within the view's bounds.</summary>
        /// <returns>False when no preceding key remains.</returns>
        public bool MovePrevious();
    }

    /// <summary>A sorted view that can reposition within its bounds.</summary>
    public interface ISeekableSortedView : ISortedView
    {
        /// <summary>Positions the view at the first key at or after <paramref name="key"/>, at any point of the
        /// iteration; a target below the view's lower bound lands on the lower bound. Returns false when no such key
        /// remains below the view's upper bound.</summary>
        public bool SeekTo(ReadOnlySpan<byte> key);
    }

    /// <summary>A sorted view that can seek to the last key at or before a target within its bounds.</summary>
    public interface IBackwardSeekableSortedView : ISeekableSortedView
    {
        /// <summary>Positions the view at the last key at or before <paramref name="key"/>, at any point of the
        /// iteration; a target at or above the view's upper bound lands on the last key below the upper bound.
        /// Returns false when no key at or before <paramref name="key"/> exists within the view's bounds.</summary>
        public bool SeekBefore(ReadOnlySpan<byte> key);
    }

    /// <summary>A sorted view whose bounds can change without replacing its snapshot.</summary>
    public interface IRebindableSortedView : ISeekableSortedView
    {
        /// <summary>Attempts to set new bounds. On success, the next <see cref="ISortedView.MoveNext"/>
        /// seeks to the new lower bound using the original snapshot. Returns false when the caller must create
        /// a new view.</summary>
        bool TryResetBounds(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive);
    }

    [Flags]
    public enum ReadFlags
    {
        None = 0,

        // Hint that the workload is likely to not going to benefit from caching and should skip any cache handling
        // to reduce CPU usage
        HintCacheMiss = 1,

        // Hint that the workload is likely to need the next value in the sequence and should prefetch it.
        HintReadAhead = 2,

        // Shameful hack to use different pool of readahead iterator.
        // Its for snap serving performance. Halfpath state db is split into three section (top state, state, storage).
        // If they use the same iterator, then during the tree traversal, when it go back up to a certain level where
        // the section differ the iterator will need to seek back (section is physically before another section),
        // which is a lot slower.
        HintReadAhead2 = 4,
        HintReadAhead3 = 8,

        // Used for full pruning db to skip duplicate read
        SkipDuplicateRead = 16,

        /// <summary>Requests a view that supports repeated bound changes when the store provides one.</summary>
        HintRepeatedReads = 32,
    }

    [Flags]
    public enum WriteFlags
    {
        None = 0,

        // Hint that this is a low priority write
        LowPriority = 1,

        // Hint that this write does not require durable writes, as if it crash, it'll start over anyway.
        DisableWAL = 2,

        LowPriorityAndNoWAL = LowPriority | DisableWAL,

        // Hint that a DisableWAL batch may reach the database in large writes, as no latency-sensitive writer runs at the same time (snap sync).
        Bulk = 4,
    }
}
