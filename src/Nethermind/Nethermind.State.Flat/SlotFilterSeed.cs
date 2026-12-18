// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;

namespace Nethermind.State.Flat;

/// <summary>
/// One slot filter shared by the read-only bundles of successive heads: each build adds only the keys of the snapshots
/// it does not hold yet and hands out a copy.
/// </summary>
/// <remarks>
/// Consecutive heads share most of their in-memory snapshots, and a compacted snapshot holds no key that the snapshots
/// it was compacted from did not hold. So a snapshot is held when held snapshots chain from its start to its end. Keys of
/// snapshots that left the bundle stay in the filter, which only adds false positives. The filter is built with
/// <see cref="Headroom"/> times the keys it holds, and while later keys fit, its false-positive rate stays below that of
/// a filter built exactly to size. Once they do not fit, the filter is built again from the bundle's snapshots.
/// </remarks>
internal sealed class SlotFilterSeed(double bitsPerKey) : IDisposable
{
    internal const double Headroom = 1.5;

    private readonly Lock _lock = new();
    private readonly Dictionary<StateId, List<StateId>> _held = [];
    private readonly Stack<StateId> _pending = new();
    private readonly HashSet<StateId> _visited = [];
    internal int HeldCount { get; private set; }
    private BloomFilter? _filter;
    private bool _disposed;

    /// <summary>A filter over the keys of every snapshot in <paramref name="snapshots"/>, owned by the caller.</summary>
    public BloomFilter Build(SnapshotPooledList snapshots)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int firstMissing = snapshots.Count;
            long missing = 0;
            for (int i = 0; i < snapshots.Count; i++)
            {
                Snapshot snapshot = snapshots[i];
                if (Holds(snapshot.From, snapshot.To)) continue;
                firstMissing = Math.Min(firstMissing, i);
                missing += snapshot.StoragesCount;
            }

            // Empty blocks and forks can grow the graph without filling the filter. Compaction reduces
            // the number of snapshots but leaves the block span unchanged.
            long blockSpan = snapshots.Count == 0 ? 0 : (long)snapshots[^1].To.BlockNumber - (long)snapshots[0].From.BlockNumber;
            if (_filter is null || _filter.Count + missing > _filter.Capacity || HeldCount > 2 * blockSpan)
            {
                _filter?.Dispose();
                _filter = null;
                _held.Clear();
                HeldCount = 0;
                firstMissing = 0;

                long capacity = 0;
                for (int i = 0; i < snapshots.Count; i++) capacity += snapshots[i].StoragesCount;
                _filter = new BloomFilter(Math.Max((long)(capacity * Headroom), 1), bitsPerKey);
            }

            // Earlier insertions can complete a chain for a later compacted snapshot.
            for (int i = firstMissing; i < snapshots.Count; i++)
            {
                Snapshot snapshot = snapshots[i];
                if (i != firstMissing && Holds(snapshot.From, snapshot.To)) continue;

                snapshot.AddStorageKeysTo(_filter);
                if (!_held.TryGetValue(snapshot.From, out List<StateId>? to)) _held[snapshot.From] = to = [];
                to.Add(snapshot.To);
                HeldCount++;
            }

            return new BloomFilter(_filter);
        }
    }

    private bool Holds(StateId from, StateId to)
    {
        if (!_held.TryGetValue(from, out List<StateId>? first)) return false;
        if (first.Contains(to)) return true;

        _pending.Clear();
        _visited.Clear();
        _pending.Push(from);
        while (_pending.TryPop(out StateId state))
        {
            if (!_visited.Add(state) || !_held.TryGetValue(state, out List<StateId>? next)) continue;

            foreach (StateId step in next)
            {
                if (step == to) return true;
                if (step.BlockNumber < to.BlockNumber) _pending.Push(step);
            }
        }

        return false;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _filter?.Dispose();
            _filter = null;
        }
    }
}
