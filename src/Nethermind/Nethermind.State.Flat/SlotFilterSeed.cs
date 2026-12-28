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
/// it was compacted from did not hold. So the seed records the <see cref="Snapshot.BlockIds"/> of the snapshots it added,
/// and a snapshot is held when all its block ids are. State ids cannot identify the writes: after a rewind, a block can
/// reach the same state with other writes. A compacted snapshot that misses only its newest block adds only the keys of
/// that block, which it leases from the repository. Keys of snapshots that left the bundle stay in the filter, which only
/// adds false positives. The filter is built with <see cref="Headroom"/> times the keys it holds, and while later keys
/// fit, its false-positive rate stays below that of a filter built exactly to size. Once they do not fit, the filter is
/// built again from the bundle's snapshots.
/// </remarks>
internal sealed class SlotFilterSeed(double bitsPerKey, ISnapshotRepository snapshotRepository) : IDisposable
{
    internal const double Headroom = 1.5;

    private readonly Lock _lock = new();
    private readonly HashSet<long> _held = [];
    internal int HeldCount => _held.Count;
    private BloomFilter? _filter;
    private bool _disposed;

    /// <summary>A filter over the keys of every snapshot in <paramref name="snapshots"/>, owned by the caller.</summary>
    public BloomFilter Build(SnapshotPooledList snapshots)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Empty blocks and forks can grow the history without filling the filter. Compaction reduces
            // the number of snapshots but leaves the block span unchanged.
            long blockSpan = snapshots.Count == 0 ? 0 : (long)snapshots[^1].To.BlockNumber - (long)snapshots[0].From.BlockNumber;
            bool rebuild = _filter is null || HeldCount > 2 * blockSpan;

            using SnapshotPooledList missing = new(rebuild ? 0 : snapshots.Count);
            long missingKeys = 0;
            if (!rebuild)
            {
                for (int i = 0; i < snapshots.Count; i++)
                {
                    if (LeaseMissing(snapshots[i]) is not { } snapshot) continue;
                    missing.Add(snapshot);
                    missingKeys += snapshot.StoragesCount;
                }
            }

            if (rebuild || _filter!.Count + missingKeys > _filter.Capacity)
            {
                _filter?.Dispose();
                _filter = null;
                _held.Clear();

                long capacity = 0;
                for (int i = 0; i < snapshots.Count; i++) capacity += snapshots[i].StoragesCount;
                _filter = new BloomFilter(Math.Max((long)(capacity * Headroom), 1), bitsPerKey);
                for (int i = 0; i < snapshots.Count; i++) Add(snapshots[i]);
            }
            else
            {
                for (int i = 0; i < missing.Count; i++) Add(missing[i]);
            }

            return new BloomFilter(_filter);
        }
    }

    /// <summary>The leased snapshot whose keys the filter needs to hold <paramref name="snapshot"/>; <c>null</c> when it holds it.</summary>
    private Snapshot? LeaseMissing(Snapshot snapshot)
    {
        int missing = 0;
        long missingId = 0;
        foreach (long id in snapshot.BlockIds)
        {
            if (_held.Contains(id)) continue;
            missing++;
            missingId = id;
        }

        if (missing == 0) return null;

        // A head's bundle usually ends in a compacted snapshot whose blocks the seed holds, all but the newest one.
        if (missing == 1 && snapshot.BlockIds.Length > 1
            && snapshotRepository.TryLeaseInMemoryState(snapshot.To, SnapshotTier.InMemoryBase, out Snapshot? block))
        {
            if (block.BlockIds is [long blockId] && blockId == missingId) return block;
            block.Dispose();
        }

        snapshot.AcquireLease();
        return snapshot;
    }

    private void Add(Snapshot snapshot)
    {
        snapshot.AddStorageKeysTo(_filter!);
        foreach (long id in snapshot.BlockIds) _held.Add(id);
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
