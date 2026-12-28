// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core.Collections;
using Nethermind.Core.Threading;
using Nethermind.Logging;

namespace Nethermind.TxPool.Collections
{
    /// <summary>
    /// Keeps a pool of <see cref="TValue"/> with <see cref="TKey"/> in groups based on <see cref="TGroupKey"/>.
    /// </summary>
    /// <typeparam name="TKey">Type of keys of items, unique in pool.</typeparam>
    /// <typeparam name="TValue">Type of items that are kept.</typeparam>
    /// <typeparam name="TGroupKey">Type of groups in which the items are organized</typeparam>
    public abstract partial class SortedPool<TKey, TValue, TGroupKey>
        where TKey : notnull
        where TValue : notnull
        where TGroupKey : notnull
    {
        internal delegate bool BucketVisitor<TState>(TValue value, ref TState state);

        protected McsLock Lock { get; } = new();

        private readonly int _capacity;
        private readonly ILogger _logger;

        // comparer for a bucket
        private readonly IComparer<TValue> _groupComparer;

        // group buckets, keep the items grouped by group key and sorted in group
        protected readonly Dictionary<TGroupKey, EnhancedSortedSet<TValue>> _buckets;

        private readonly Dictionary<TKey, TValue> _cacheMap;
        private bool _isFull = false;

        // comparer for worst elements in buckets
        private readonly IComparer<TValue> _sortedComparer;

        // worst element from every group, used to determine element that will be evicted when pool is full
        private protected readonly WorstValueHeap<TValue, TKey> _worstSortedValues;
        protected KeyValuePair<TValue, TKey>? _worstValue = null;
        private TValue[]? _snapshot;
        private volatile SnapshotDictionary<TGroupKey, TValue[]>? _productionSnapshot;
        private SnapshotDictionary<TGroupKey, TValue[]>? _productionSnapshotBeforeBulkUpdate;
        private int _productionReadSinceHead;

        /// <summary>
        /// Constructor
        /// </summary>
        /// <param name="capacity">Max capacity, after surpassing it elements will be removed based on last by <see cref="comparer"/>.</param>
        /// <param name="comparer">Comparer to sort items.</param>
        protected SortedPool(int capacity, IComparer<TValue> comparer, ILogManager logManager)
        {
            _capacity = capacity;
            // ReSharper disable VirtualMemberCallInConstructor
            _sortedComparer = GetUniqueComparer(comparer ?? throw new ArgumentNullException(nameof(comparer)));
            _groupComparer = GetGroupComparer(comparer ?? throw new ArgumentNullException(nameof(comparer)));
            _cacheMap = []; // do not initialize it at the full capacity
            _buckets = [];
            _worstSortedValues = new WorstValueHeap<TValue, TKey>(_sortedComparer);
            _logger = logManager?.GetClassLogger(typeof(SortedPool<,,>)) ?? throw new ArgumentNullException(nameof(logManager));
        }

        /// <summary>
        /// Gets comparer that preserves original comparer order, but also differentiates on <see cref="TValue"/> items based on their identity.
        /// </summary>
        /// <param name="comparer">Original comparer.</param>
        /// <returns>Identity comparer.</returns>
        protected abstract IComparer<TValue> GetUniqueComparer(IComparer<TValue> comparer);

        /// <summary>
        /// Gets comparer for same group.
        /// </summary>
        /// <param name="comparer">Original comparer.</param>
        /// <returns>Group comparer.</returns>
        protected abstract IComparer<TValue> GetGroupComparer(IComparer<TValue> comparer);

        /// <summary>
        /// Maps item to group
        /// </summary>
        /// <param name="value">Item to map.</param>
        /// <returns>Mapped group.</returns>
        protected abstract TGroupKey MapToGroup(TValue value);

        public int Count => _cacheMap.Count;

        /// <summary>
        /// Gets all items in random order.
        /// </summary>
        public TValue[] GetSnapshot()
        {
            TValue[]? snapshot = Volatile.Read(ref _snapshot);
            if (snapshot is not null)
            {
                return snapshot;
            }

            return GetSnapShotLocked();
        }

        private TValue[] GetSnapShotLocked()
        {
            using McsLock.Disposable handle = Lock.Acquire();

            TValue[]? snapshot = _snapshot;
            if (snapshot is not null)
            {
                return snapshot;
            }

            int count = 0;
            foreach (KeyValuePair<TGroupKey, EnhancedSortedSet<TValue>> bucket in _buckets)
            {
                count += bucket.Value.Count;
            }

            snapshot = new TValue[count];
            int index = 0;
            foreach (KeyValuePair<TGroupKey, EnhancedSortedSet<TValue>> bucket in _buckets)
            {
                CopyBucketTo(bucket.Value, snapshot.AsSpan(index, bucket.Value.Count));
                index += bucket.Value.Count;
            }

            Volatile.Write(ref _snapshot, snapshot);
            return snapshot;
        }

        /// <summary>
        /// Gets all items in groups in supplied comparer order in groups.
        /// </summary>
        /// <remarks>Takes the pool lock for the whole walk, so callers that want only some of the groups filter
        /// the returned snapshot rather than being handed a predicate to pay for under that lock.</remarks>
        public Dictionary<TGroupKey, TValue[]> GetBucketSnapshot()
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();
            Dictionary<TGroupKey, TValue[]> snapshots = [with(_buckets.Count)];
            foreach ((TGroupKey key, EnhancedSortedSet<TValue> bucket) in _buckets)
            {
                snapshots[key] = CopyBucketToArray(bucket);
            }
            return snapshots;
        }

        /// <summary>Gets a production snapshot whose bucket arrays must not be modified by callers.</summary>
        /// <remarks>
        /// Membership changes invalidate cached arrays. In-place value updates remain visible through their
        /// references and must not reorder a bucket without invalidating its snapshot.
        /// Unfiltered calls also cache the dictionary; filtered calls reuse only the bucket arrays.
        /// </remarks>
        internal SnapshotDictionary<TGroupKey, TValue[]> GetProductionSnapshot(Predicate<(TGroupKey key, TValue first)>? where = null)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();
            if (where is null && _productionSnapshot is { } cachedSnapshot) return cachedSnapshot;
            if (_buckets.Count == 0) return _productionSnapshot ??= new([], 0);

            KeyValuePair<TGroupKey, TValue[]>[] entries = new KeyValuePair<TGroupKey, TValue[]>[_buckets.Count];
            int count = 0;
            foreach ((TGroupKey key, EnhancedSortedSet<TValue> bucket) in _buckets)
            {
                if (where is not null && (bucket.Count == 0 || !where((key, bucket.Min!)))) continue;
                entries[count++] = new(key, GetReadOnlySnapshot(bucket));
            }

            SnapshotDictionary<TGroupKey, TValue[]> snapshot = new(entries, count);
            if (where is null) _productionSnapshot = snapshot;
            return snapshot;
        }

        /// <summary>Gets the latest published membership for RPC readers that can overlap an in-flight pool mutation.</summary>
        internal SnapshotDictionary<TGroupKey, TValue[]> GetSnapshotForInfo() => _productionSnapshot ?? GetProductionSnapshot();

        /// <summary>Reuses cached membership even if a bulk update is removing some of its transactions.</summary>
        internal IDictionary<TGroupKey, TValue[]> GetProductionSnapshotAllowingPreUpdateMembership(out bool preUpdate)
        {
            Volatile.Write(ref _productionReadSinceHead, 1);
            SnapshotDictionary<TGroupKey, TValue[]>? retained = Volatile.Read(ref _productionSnapshotBeforeBulkUpdate);
            preUpdate = retained is not null;
            return _productionSnapshot ?? retained ?? GetProductionSnapshot();
        }

        /// <summary>Retains pre-head membership, refreshing an invalidated snapshot only for an active producer.</summary>
        internal void BeginHeadUpdate()
        {
            bool requested = Interlocked.Exchange(ref _productionReadSinceHead, 0) != 0;
            SnapshotDictionary<TGroupKey, TValue[]>? snapshot = _productionSnapshot;
            if (requested && snapshot is null) snapshot = GetProductionSnapshot();
            Volatile.Write(ref _productionSnapshotBeforeBulkUpdate, snapshot);
        }

        /// <summary>Keeps the cached production snapshot for <see cref="GetProductionSnapshotAllowingPreUpdateMembership"/>
        /// until the next <see cref="EndBulkUpdate"/>.</summary>
        /// <remarks>Keeps a snapshot an earlier call already holds, so a caller can open the window before the
        /// membership changes that lead up to a bulk update. Calls must not run concurrently.</remarks>
        internal void BeginBulkUpdate() =>
            Volatile.Write(ref _productionSnapshotBeforeBulkUpdate, Volatile.Read(ref _productionSnapshotBeforeBulkUpdate) ?? _productionSnapshot);

        internal void EndBulkUpdate() => Volatile.Write(ref _productionSnapshotBeforeBulkUpdate, null);

        /// <summary>
        /// Gets all items of requested group.
        /// </summary>
        public TValue[] GetBucketSnapshot(TGroupKey group)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            ArgumentNullException.ThrowIfNull(group);
            return _buckets.TryGetValue(group, out EnhancedSortedSet<TValue>? bucket) ? CopyBucketToArray(bucket) : [];
        }

        /// <summary>Returns the shared, read-only membership of a single group.</summary>
        internal TValue[] GetReadOnlyBucketSnapshot(TGroupKey group)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();
            return _buckets.TryGetValue(group, out EnhancedSortedSet<TValue>? bucket) ? GetReadOnlySnapshot(bucket) : [];
        }

        private static TValue[] GetReadOnlySnapshot(EnhancedSortedSet<TValue> bucket) =>
            bucket is SnapshotBucket cached ? cached.Snapshot ??= CopyBucketToArray(bucket) : CopyBucketToArray(bucket);

        /// <summary>A bucket that also keeps its items in traversal order, so walking it allocates nothing.</summary>
        /// <remarks>
        /// <see cref="SortedSet{T}"/> allocates a traversal stack per enumeration, and every insert walks its bucket.
        /// The ordered copy is maintained by binary search only while it is strictly sorted under the comparer: the
        /// pool comparer breaks equal nonces on fees that change in place, after which the tree keeps its insertion
        /// order and the copy is rebuilt from the tree's own traversal instead.
        /// </remarks>
        private sealed class SnapshotBucket(IComparer<TValue> comparer) : EnhancedSortedSet<TValue>(comparer)
        {
            public TValue[]? Snapshot;
            private readonly List<TValue> _ordered = [];
            private bool _isOrderedStale;

            public ReadOnlySpan<TValue> Ordered
            {
                get
                {
                    if (_isOrderedStale) RebuildOrdered();
                    return CollectionsMarshal.AsSpan(_ordered);
                }
            }

            public bool AddInOrder(TValue value)
            {
                if (!Add(value)) return false;

                Snapshot = null;
                if (!_isOrderedStale && !TryInsertOrdered(value)) _isOrderedStale = true;
                return true;
            }

            public bool RemoveInOrder(TValue value)
            {
                if (!Remove(value)) return false;

                Snapshot = null;
                if (!_isOrderedStale && !TryRemoveOrdered(value)) _isOrderedStale = true;
                return true;
            }

            private bool TryInsertOrdered(TValue value)
            {
                ReadOnlySpan<TValue> items = CollectionsMarshal.AsSpan(_ordered);
                for (int i = 1; i < items.Length; i++)
                {
                    if (Comparer.Compare(items[i - 1], items[i]) >= 0) return false;
                }

                int index = items.BinarySearch(value, Comparer);
                if (index >= 0) return false;

                _ordered.Insert(~index, value);
                return true;
            }

            private bool TryRemoveOrdered(TValue value)
            {
                ReadOnlySpan<TValue> items = CollectionsMarshal.AsSpan(_ordered);
                for (int i = 0; i < items.Length; i++)
                {
                    if (Comparer.Compare(items[i], value) != 0) continue;

                    // An out-of-order tree can hold an item twice, and which copy it removed is not knowable here.
                    for (int j = i + 1; j < items.Length; j++)
                    {
                        if (Comparer.Compare(items[j], value) == 0) return false;
                    }

                    _ordered.RemoveAt(i);
                    return true;
                }

                return false;
            }

            private void RebuildOrdered()
            {
                _ordered.Clear();
                _ordered.EnsureCapacity(Count);
                foreach (TValue value in this)
                {
                    _ordered.Add(value);
                }

                _isOrderedStale = false;
            }
        }

        private static TValue[] CopyBucketToArray(EnhancedSortedSet<TValue> bucket)
        {
            TValue[] snapshot = new TValue[bucket.Count];
            CopyBucketTo(bucket, snapshot);
            return snapshot;
        }

        private static void CopyBucketTo(EnhancedSortedSet<TValue> bucket, Span<TValue> destination)
        {
            if (bucket is SnapshotBucket ordered)
            {
                ordered.Ordered.CopyTo(destination);
                return;
            }

            // Avoid allocating the SortedSet enumerator's traversal stack for a single item.
            if (bucket.Count == 1)
            {
                destination[0] = bucket.Min!;
                return;
            }

            int index = 0;
            foreach (TValue value in bucket)
            {
                destination[index++] = value;
            }
        }

        /// <summary>
        /// Gets number of items in requested group.
        /// </summary>
        public int GetBucketCount(TGroupKey group)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            ArgumentNullException.ThrowIfNull(group);
            return _buckets.TryGetValue(group, out EnhancedSortedSet<TValue>? bucket) ? bucket.Count : 0;
        }

        /// <summary>
        /// Takes first element in supplied comparer order.
        /// </summary>
        public bool TryTakeFirst(out TValue? first)
        {
            if (GetBest() is TValue min)
            {
                return TryRemove(GetKey(min), out first);
            }

            first = default;
            return false;
        }

        /// <summary>
        /// Returns best element of each bucket in supplied comparer order.
        /// </summary>
        public EnhancedSortedSet<TValue> GetFirsts()
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            EnhancedSortedSet<TValue> sortedValues = [with(_sortedComparer)];
            foreach (KeyValuePair<TGroupKey, EnhancedSortedSet<TValue>> bucket in _buckets)
            {
                sortedValues.Add(bucket.Value.Min!);
            }

            return sortedValues;
        }

        /// <summary>Writes the best eligible bucket first values to <paramref name="destination"/>.</summary>
        /// <remarks>Must be called while holding the pool lock. The populated prefix of the destination is sorted in comparer order before returning.</remarks>
        /// <returns>The number of populated entries in the destination.</returns>
        private protected int GetFirstsNonLocked(Predicate<TValue> isEligible, scoped Span<TValue> destination)
        {
            ArgumentNullException.ThrowIfNull(isEligible);

            int capacity = destination.Length;
            if (capacity <= 0)
            {
                return 0;
            }

            // When every bucket fits, no head is replaced, so the heap is skipped and the sort below orders them.
            bool allFit = capacity >= _buckets.Count;
            int count = 0;
            foreach (KeyValuePair<TGroupKey, EnhancedSortedSet<TValue>> bucket in _buckets)
            {
                if (bucket.Value.Count == 0)
                {
                    continue;
                }

                TValue first = bucket.Value.Min!;
                if (!isEligible(first))
                {
                    continue;
                }

                if (allFit)
                {
                    destination[count++] = first;
                }
                else if (count < capacity)
                {
                    destination[count] = first;
                    SiftUpMaxHeap(destination, count++);
                }
                else if (_sortedComparer.Compare(first, destination[0]) < 0)
                {
                    destination[0] = first;
                    SiftDownMaxHeap(destination, count);
                }
            }

            destination[..count].Sort(_sortedComparer);
            return count;
        }

        private void SiftUpMaxHeap(Span<TValue> heap, int index)
        {
            TValue value = heap[index];
            while (index > 0)
            {
                int parent = (index - 1) >> 1;
                if (_sortedComparer.Compare(value, heap[parent]) <= 0)
                {
                    break;
                }

                heap[index] = heap[parent];
                index = parent;
            }

            heap[index] = value;
        }

        private void SiftDownMaxHeap(Span<TValue> heap, int count)
        {
            TValue value = heap[0];
            int index = 0;
            while (index < count / 2)
            {
                int child = (index << 1) + 1;
                if (child + 1 < count && _sortedComparer.Compare(heap[child + 1], heap[child]) > 0)
                {
                    child++;
                }

                if (_sortedComparer.Compare(value, heap[child]) >= 0)
                {
                    break;
                }

                heap[index] = heap[child];
                index = child;
            }

            heap[index] = value;
        }

        /// <summary>
        /// Returns best overall element as per supplied comparer order.
        /// </summary>
        public TValue? GetBest()
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            TValue? best = default;
            bool hasBest = false;
            foreach (KeyValuePair<TGroupKey, EnhancedSortedSet<TValue>> bucket in _buckets)
            {
                TValue? candidate = bucket.Value.Min;
                if (candidate is null)
                {
                    continue;
                }

                if (!hasBest || _sortedComparer.Compare(candidate, best!) < 0)
                {
                    best = candidate;
                    hasBest = true;
                }
            }

            return best;
        }

        /// <summary>
        /// Gets last element in supplied comparer order.
        /// </summary>
        public bool TryGetLast(out TValue? last)
        {
            last = _worstValue.GetValueOrDefault().Key;
            return last is not null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected void UpdateWorstValue() =>
            _worstValue = _worstSortedValues.Max;

        /// <summary>
        /// Tries to remove element.
        /// </summary>
        /// <param name="key">Key to be removed.</param>
        /// <param name="value">Removed element or null.</param>
        /// <param name="bucket">Bucket for same sender transactions.</param>
        /// <returns>If element was removed. False if element was not present in pool.</returns>
        private bool TryRemove(TKey key, out TValue? value, [NotNullWhen(true)] out ICollection<TValue>? bucket)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            return TryRemoveNonLocked(key, false, out value, out bucket);
        }

        protected bool TryRemoveNonLocked(TKey key, bool evicted, [NotNullWhen(true)] out TValue? value, out ICollection<TValue>? bucket)
        {
            if (Remove(key, out value) && value is not null)
            {
                if (RemoveFromBucket(value, out EnhancedSortedSet<TValue>? bucketSet))
                {
                    bucket = bucketSet;
                    Removed?.Invoke(this, new SortedPoolRemovedEventArgs(key, value, evicted));
                    return true;
                }

                // just for safety
                _worstSortedValues.Remove(value);
                UpdateWorstValue();
            }

            value = default;
            bucket = null;
            return false;
        }

        /// <summary>Removes <paramref name="value"/> from its group bucket.</summary>
        /// <remarks>The only place bucket membership shrinks, so per-bucket accounting belongs here rather than on
        /// <see cref="Removed"/>, which <see cref="RemoveLast"/> bypasses when it falls back to the bucket.</remarks>
        /// <param name="value">Element to remove.</param>
        /// <param name="bucketSet">Bucket the element was mapped to, or null when the group is unknown.</param>
        /// <returns>Whether the bucket held the element.</returns>
        protected virtual bool RemoveFromBucket([DisallowNull] TValue value, out EnhancedSortedSet<TValue>? bucketSet)
        {
            TGroupKey groupMapping = MapToGroup(value);
            if (_buckets.TryGetValue(groupMapping, out bucketSet))
            {
                TValue? last = bucketSet.Max;
                if (bucketSet is SnapshotBucket ordered ? ordered.RemoveInOrder(value) : bucketSet.Remove(value))
                {
                    _productionSnapshot = null;
                    if (bucketSet.Count == 0)
                    {
                        _buckets.Remove(groupMapping);
                        if (last is not null)
                        {
                            _worstSortedValues.Remove(last);
                            UpdateWorstValue();
                        }
                    }
                    else
                    {
                        UpdateSortedValues(bucketSet, last);
                    }

                    Volatile.Write(ref _snapshot, null);
                    return true;
                }
            }

            return false;
        }

        protected abstract TKey GetKey(TValue value);

        public bool TryRemove(TKey key, [NotNullWhen(true)] out TValue? value) => TryRemove(key, out value, out _);

        public bool TryRemove(TKey key) => TryRemove(key, out _, out _);

        /// <summary>
        /// Tries to get elements matching predicated criteria, iterating through SortedSet with break on first mismatch.
        /// </summary>
        /// <param name="groupKey">Given GroupKey, which elements are checked.</param>
        /// <param name="where">Predicated criteria.</param>
        /// <returns>Elements matching predicated criteria.</returns>
        public IEnumerable<TValue> TakeWhile(TGroupKey groupKey, Predicate<TValue> where)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            if (_buckets.TryGetValue(groupKey, out EnhancedSortedSet<TValue>? bucket))
            {
                using EnhancedSortedSet<TValue>.Enumerator enumerator = bucket!.GetEnumerator();
                List<TValue>? list = null;

                while (enumerator.MoveNext())
                {
                    if (!where(enumerator.Current))
                    {
                        break;
                    }

                    list ??= [];
                    list.Add(enumerator.Current);
                }

                if (list is not null)
                {
                    return list;
                }
            }

            return [];
        }

        /// <summary>
        /// Checks if element is present.
        /// </summary>
        /// <param name="key">Key to check presence.</param>
        /// <returns>True if element is present in pool.</returns>
        public bool ContainsKey(TKey key)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            return _cacheMap.ContainsKey(key);
        }

        /// <summary>
        /// Tries to get element.
        /// </summary>
        /// <param name="key">Key to be returned.</param>
        /// <param name="value">Returned element or null.</param>
        /// <returns>If element retrieval succeeded. True if element was present in pool.</returns>
        public bool TryGetValue(TKey key, [NotNullWhen(true)] out TValue? value)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            return TryGetValueNonLocked(key, out value);
        }

        protected virtual bool TryGetValueNonLocked(TKey key, [NotNullWhen(true)] out TValue? value) => _cacheMap.TryGetValue(key, out value) && value is not null;

        /// <summary>
        /// Tries to insert element.
        /// </summary>
        /// <param name="key">Key to be inserted.</param>
        /// <param name="value">Element to insert.</param>
        /// <param name="removed">Element removed because of exceeding capacity</param>
        /// <returns>If element was inserted. False if element was already present in pool.</returns>
        public bool TryInsert(TKey key, TValue value, out TValue? removed)
            => TryInsert(key, value, out removed, out _, capturePreviousTail: false);

        // A producer uses the previous tail to tell a new sender nonce from a replacement or a gap fill.
        // Read it under the insertion lock so two admissions from the same sender cannot both claim the tail.
        internal bool TryInsert(TKey key, TValue value, out TValue? removed, out TValue? previousTail, bool capturePreviousTail = true)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            previousTail = default;
            if (CanInsert(key, value))
            {
                TGroupKey group = MapToGroup(value);

                if (group is not null)
                {
                    if (capturePreviousTail && _buckets.TryGetValue(group, out EnhancedSortedSet<TValue>? bucket)) previousTail = bucket.Max;
                    bool inserted = InsertCore(key, value, group);

                    if (_cacheMap.Count > _capacity)
                    {
                        if (!RemoveLast(out removed) || _cacheMap.Count > _capacity)
                        {
                            if (_cacheMap.Count > _capacity && _logger.IsWarn)
                                _logger.Warn($"Capacity exceeded or failed to remove the last item from the pool, the current state is {Count}/{_capacity}. {GetInfoAboutWorstValues()}");
                            UpdateWorstValue();
                            RemoveLast(out removed);
                        }

                        return inserted;
                    }

                    removed = default;
                    return inserted;
                }
            }

            removed = default;
            return false;
        }

        public bool TryInsert(TKey key, TValue value) => TryInsert(key, value, out _);

        private bool RemoveLast(out TValue? removed)
        {
            while (true)
            {
                KeyValuePair<TValue, TKey> worstValue = _worstValue.GetValueOrDefault();
                // Only the value can tell that no worst value is left: a struct key's default is not null.
                if (worstValue.Key is not { } worst)
                {
                    removed = default;
                    return false;
                }

                if (TryRemoveNonLocked(worstValue.Value, true, out removed, out _))
                {
                    return true;
                }

                if (_worstSortedValues.Remove(worst))
                {
                    RemoveFromBucket(worst, out _);
                }
                else
                {
                    UpdateWorstValue();
                }
            }
        }

        /// <summary>
        /// Checks if element can be inserted.
        /// </summary>
        protected virtual bool CanInsert(TKey key, TValue value)
        {
            if (value is null)
            {
                throw new ArgumentNullException(nameof(value));
            }

            return !_cacheMap.ContainsKey(key);
        }

        /// <summary>
        /// Actual insert mechanism.
        /// </summary>
        protected virtual bool InsertCore(TKey key, TValue value, TGroupKey groupKey)
        {
            if (!_buckets.TryGetValue(groupKey, out EnhancedSortedSet<TValue>? bucket))
            {
                _buckets[groupKey] = bucket = new SnapshotBucket(_groupComparer);
            }

            TValue? last = bucket.Max;
            if (bucket is SnapshotBucket ordered ? ordered.AddInOrder(value) : bucket.Add(value))
            {
                _productionSnapshot = null;
                _cacheMap[key] = value;
                UpdateIsFull();
                UpdateSortedValues(bucket, last);
                Volatile.Write(ref _snapshot, null);
                Inserted?.Invoke(this, new SortedPoolEventArgs(key, value));
                return true;
            }

            return false;
        }

        private void UpdateSortedValues(EnhancedSortedSet<TValue> bucket, TValue? previousLast)
        {
            TValue? newLast = bucket.Max;
            if (!Equals(previousLast, newLast))
            {
                if (previousLast is not null)
                {
                    _worstSortedValues.Remove(previousLast);
                }

                if (newLast is not null)
                {
                    _worstSortedValues.Add(newLast, GetKey(newLast));
                }

                UpdateWorstValue();
            }
        }

        /// <summary>
        /// Actual removal mechanism.
        /// </summary>
        protected virtual bool Remove(TKey key, out TValue? value)
        {
            // Now remove from cache
            if (_cacheMap.Remove(key, out value))
            {
                UpdateIsFull();
                Volatile.Write(ref _snapshot, null);
                return true;
            }

            value = default;
            return false;
        }

        public bool IsFull() => _isFull;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UpdateIsFull() =>
            _isFull = _cacheMap.Count >= _capacity;

        public bool ContainsBucket(TGroupKey groupKey)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            return _buckets.ContainsKey(groupKey);
        }

        public bool TryGetBucket(TGroupKey groupKey, out TValue[] items)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            if (_buckets.TryGetValue(groupKey, out EnhancedSortedSet<TValue>? bucket))
            {
                items = CopyBucketToArray(bucket);
                return true;
            }

            items = [];
            return false;
        }

        public bool TryGetBucketsWorstValue(TGroupKey groupKey, out TValue? item)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            if (_buckets.TryGetValue(groupKey, out EnhancedSortedSet<TValue>? bucket))
            {
                item = bucket.Max;
                return true;
            }

            item = default;
            return false;
        }

        /// <summary>
        /// Iterates over bucket items under lock until visitor returns false.
        /// </summary>
        /// <remarks>
        /// The visitor runs while the pool lock is held, so it must be short and must not call back into the pool.
        /// Items are visited in the pool's group comparer order (ascending nonce for the tx pool).
        /// </remarks>
        internal void VisitBucket<TState>(TGroupKey groupKey, ref TState state, BucketVisitor<TState> visitor)
        {
            ArgumentNullException.ThrowIfNull(groupKey);
            ArgumentNullException.ThrowIfNull(visitor);

            using McsLock.Disposable lockRelease = Lock.Acquire();

            if (!_buckets.TryGetValue(groupKey, out EnhancedSortedSet<TValue>? bucket))
            {
                return;
            }

            if (bucket is SnapshotBucket ordered)
            {
                foreach (TValue value in ordered.Ordered)
                {
                    if (!visitor(value, ref state))
                    {
                        break;
                    }
                }
                return;
            }

            foreach (TValue value in bucket)
            {
                if (!visitor(value, ref state))
                {
                    break;
                }
            }
        }

        /// <summary>The items of <paramref name="bucket"/> in traversal order.</summary>
        /// <remarks>Valid until the bucket's membership next changes; call under the pool lock.</remarks>
        internal static ReadOnlySpan<TValue> InOrder(EnhancedSortedSet<TValue> bucket) =>
            bucket is SnapshotBucket ordered ? ordered.Ordered : CopyBucketToArray(bucket);

        public bool BucketAny(TGroupKey groupKey, Func<TValue, bool> predicate)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();
            if (!_buckets.TryGetValue(groupKey, out EnhancedSortedSet<TValue>? bucket))
            {
                return false;
            }

            foreach (TValue value in bucket)
            {
                if (predicate(value))
                {
                    return true;
                }
            }

            return false;
        }

        protected void EnsureCapacity(int? expectedCapacity = null)
        {
            expectedCapacity ??= _capacity; // expectedCapacity is added for testing purpose. null should be used in production code
            if (Count <= expectedCapacity)
                return;

            if (_logger.IsWarn)
                _logger.Warn($"{ShortPoolName} exceeds the config size {Count}/{expectedCapacity}. Trying to repair the pool");

            // Trying to auto-recover TxPool. If this code is executed, it means that something is wrong with our TxPool logic.
            // However, auto-recover mitigates bad consequences of such bugs.
            int maxIterations = 10; // We don't want to add an infinite loop, so we can break after a few iterations.
            int iterations = 0;
            while (Count > expectedCapacity)
            {
                ++iterations;
                if (RemoveLast(out TValue? removed))
                {
                    if (_logger.IsInfo)
                        _logger.Info($"Removed the last item {removed} from the pool, the current state is {Count}/{expectedCapacity}. {GetInfoAboutWorstValues()}");
                }
                else
                {
                    if (_logger.IsWarn)
                        _logger.Warn($"Failed to remove the last item from the pool, the current state is {Count}/{expectedCapacity}. {GetInfoAboutWorstValues()}");
                    UpdateWorstValue();
                }

                if (iterations >= maxIterations) break;
            }
        }

        private string GetInfoAboutWorstValues()
        {
            TKey? key = _worstValue.GetValueOrDefault().Value;
            bool isWorstValueInPool = _cacheMap.TryGetValue(key, out TValue? value) && value is not null;
            return $"Number of items in worstSortedValues: {_worstSortedValues.Count}; IsWorstValueInPool: {isWorstValueInPool};";
        }

        public void UpdatePool(Func<TGroupKey, IReadOnlySortedSet<TValue>, IEnumerable<(TValue Tx, Action<TValue>? Change)>> changingElements)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            foreach ((TGroupKey groupKey, EnhancedSortedSet<TValue> bucket) in _buckets)
            {
                Debug.Assert(bucket.Count > 0);

                UpdateGroup(groupKey, bucket, changingElements);
            }
        }

        public void UpdateGroup(TGroupKey groupKey, Func<TGroupKey, IReadOnlySortedSet<TValue>, IEnumerable<(TValue Tx, Action<TValue>? Change)>> changingElements)
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();

            ArgumentNullException.ThrowIfNull(groupKey);
            if (_buckets.TryGetValue(groupKey, out EnhancedSortedSet<TValue>? bucket))
            {
                Debug.Assert(bucket.Count > 0);

                UpdateGroup(groupKey, bucket, changingElements);
            }
        }

        protected virtual void UpdateGroup(TGroupKey groupKey, EnhancedSortedSet<TValue> bucket, Func<TGroupKey, IReadOnlySortedSet<TValue>, IEnumerable<(TValue Tx, Action<TValue>? Change)>> changingElements)
        {
            foreach ((TValue value, Action<TValue>? change) in changingElements(groupKey, bucket))
            {
                change?.Invoke(value);
            }
        }

        protected virtual string ShortPoolName => "SortedPool";
    }
}
