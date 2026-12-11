// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P;

/// <summary>Holds verified Fulu and Gloas sidecars for by-range and by-root serving.</summary>
/// <remarks>
/// Each fork's served map evicts lowest slots first, retaining a complete suffix, plus recent arrivals when <paramref name="persistence"/>
/// keeps nothing else, so range-synced columns remain available to import. Additions go to <paramref name="persistence"/> first and memory
/// misses read through it. Keys are (block root, column), not slot, so by-range serving resolves the canonical root first. Pending Gloas
/// candidates are never served before AddGloas verifies them.
/// </remarks>
/// <param name="persistence">Keeps what memory does not, and sets the servable floors that follow from it.</param>
/// <param name="config">The bound on unverified Gloas sidecars.</param>
public sealed class DataColumnSidecarPool(IDataColumnSidecarPersistence persistence, IBeaconChainConfig config)
{
    private readonly Lock _servedLock = new();
    // Membership is an upper bound after eviction or pruning; collection checks actual readability.
    private readonly LruCache<Hash256, UInt128> _reconstructionColumns = new(128, "reconstruction columns");
    private readonly SlotOrderedSidecars<DataColumnSidecar> _byRootAndColumn = new(persistence.MemoryCapacity, persistence.KeepsRecentInMemory);
    private readonly SlotOrderedSidecars<DataColumnSidecarGloas> _gloasByRootAndColumn = new(persistence.MemoryCapacity, persistence.KeepsRecentInMemory);
    private ulong? _firstGivenSlot;
    private ulong? _backfilledFrom;
    private ulong _memoryPrunedBelow;

    // Pending sidecars are unverified and peer-supplied, so they get a smaller bound than the served maps.
    private readonly int _maxPendingGloas = Math.Min(config.DataColumnSidecarPoolCapacity, MaxPendingGloasSidecars);
    private readonly Lock _pendingLock = new();
    private readonly Dictionary<(Hash256 BlockRoot, ulong Column), List<DataColumnSidecarGloas>> _pendingByKey = [];
    private int _pendingCount;
    private ulong _pendingPrunedAtSlot;
    private readonly Dictionary<Hash256, ColumnWatch> _watches = [];
    private int _watchCount;

    /// <summary>The most unverified Gloas sidecars <see cref="AddPendingGloas"/> holds at once.</summary>
    public const int MaxPendingGloasSidecars = 1 << 10;

    /// <summary>The most unverified Gloas sidecars <see cref="AddPendingGloas"/> holds for one (root, column).</summary>
    /// <remarks>Availability runs a KZG batch per candidate, so this bounds that work per column; above one, so an earlier forgery cannot block the genuine sidecar alone.</remarks>
    public const int MaxPendingGloasCandidatesPerKey = 4;

    internal int SlotIndexCount
    {
        get
        {
            lock (_servedLock)
            {
                return _byRootAndColumn.SlotCount + _gloasByRootAndColumn.SlotCount;
            }
        }
    }

    /// <summary>
    /// The lowest slot from which every sidecar this pool was given is still retained; <see cref="ulong.MaxValue"/> before the first one.
    /// </summary>
    /// <remarks>
    /// A lower slot either lost or was refused a sidecar, or is below the slot of the first sidecar this process received,
    /// so its columns cannot be assumed complete. The start-up floor is released after the stored range is checked; verified backfill can lower it (fulu/p2p-interface.md).
    /// A block that carried no blobs has no sidecars, so its slot never counts against this.
    /// </remarks>
    internal ulong EarliestCompletelyServableSlot
    {
        get
        {
            lock (_servedLock)
            {
                ulong memoryIncompleteBelow = Math.Max(_byRootAndColumn.IncompleteBelow, _gloasByRootAndColumn.IncompleteBelow);
                (ulong held, ulong retained) = persistence.GetServableFloors(Math.Max(_firstGivenSlot ?? ulong.MaxValue, memoryIncompleteBelow), memoryIncompleteBelow);
                ulong completed = _backfilledFrom is { } backfilled ? Math.Min(backfilled, held) : held;
                return Math.Max(completed, retained);
            }
        }
    }

    internal long WriteFailureVersion => persistence.WriteFailureVersion;

    // Only a verified range can clear old write failures; a concurrent failure retains its floor (fulu/p2p-interface.md).
    internal void LowerCompletelyServableFloor(ulong slot, ulong? verifiedThrough = null, long? failureVersion = null)
    {
        lock (_servedLock)
        {
            _backfilledFrom = _backfilledFrom is { } known ? Math.Min(known, slot) : slot;
            if (verifiedThrough is { } through && failureVersion is { } version)
            {
                persistence.ClearWriteFailure(slot, through, version);
            }
        }
    }

    /// <summary>
    /// Floors <see cref="EarliestCompletelyServableSlot"/> one past the canonical index top at start-up, unless the store already recorded a floor;
    /// A recorded floor is checked in the background and stays above the top until complete (fulu/p2p-interface.md DataColumnSidecarsByRange).
    /// </summary>
    /// <param name="canonicalIndexTopSlot">The highest slot the canonical index may hold, or <c>null</c> for a database that has none.</param>
    /// <remarks>
    /// The first sidecar this process is given can sit below the head it resumes from, and would otherwise make every slot up to the head look
    /// complete.
    /// </remarks>
    /// <param name="cancellationToken">Stops the stored range check, which then leaves the floor at its conservative value.</param>
    /// <returns>The stored range check, which runs off the caller's thread; already complete when there is none. It never faults.</returns>
    internal Task SeedCompletelyServableFloor(ulong? canonicalIndexTopSlot, CancellationToken cancellationToken = default) =>
        canonicalIndexTopSlot is { } top ? persistence.SeedServableFloor(top, cancellationToken) : Task.CompletedTask;

    /// <summary>Collects the Fulu sidecars held for <paramref name="blockRoot"/> at <paramref name="slot"/>, memory and store together, one per column, once there are at least <paramref name="atLeast"/>.</summary>
    /// <remarks>A bounded membership cache is seeded from memory and storage. Collection checks readability once the cached count reaches the threshold.</remarks>
    /// <returns><c>false</c> when fewer are held.</returns>
    internal bool TryGetHeldColumns(Hash256 blockRoot, ulong slot, int atLeast, [NotNullWhen(true)] out DataColumnSidecar[]? held)
    {
        UInt128 columns = UInt128.Zero;
        lock (_servedLock)
        {
            if (!_reconstructionColumns.TryGet(blockRoot, out columns))
            {
                for (ulong column = 0; column < Eip7594DasConstants.NumberOfColumns; column++)
                {
                    if (_byRootAndColumn.TryGet((blockRoot, column), out _))
                        columns |= UInt128.One << (int)column;
                }

                // Serialize seeding with arrivals so a write followed by memory eviction cannot fall between the two snapshots.
                bool complete = persistence.TryGetColumns(slot, blockRoot, out UInt128 kept);
                columns |= kept;
                if (complete)
                {
                    _reconstructionColumns.Set(blockRoot, columns);
                }
            }
        }

        int candidates = (int)UInt128.PopCount(columns);
        if (candidates < atLeast)
        {
            held = null;
            return false;
        }

        DataColumnSidecar[] found = new DataColumnSidecar[candidates];
        int next = 0;
        for (ulong column = 0; column < Eip7594DasConstants.NumberOfColumns; column++)
        {
            if ((columns >> (int)column & UInt128.One) != UInt128.Zero && TryGet(blockRoot, column, out DataColumnSidecar? sidecar) && sidecar is not null)
            {
                found[next++] = sidecar;
            }
        }

        if (next < atLeast)
        {
            lock (_servedLock) _reconstructionColumns.Delete(blockRoot);
            held = null;
            return false;
        }

        held = next == found.Length ? found : found[..next];
        return true;
    }

    public void Add(Hash256 blockRoot, ulong slot, DataColumnSidecar sidecar)
    {
        Action? wake;
        persistence.Add(blockRoot, slot, sidecar);
        lock (_servedLock)
        {
            MarkGiven(slot);
            _byRootAndColumn.Set((blockRoot, sidecar.Index), slot, sidecar);
            PruneMemory();
            if (_reconstructionColumns.TryGet(blockRoot, out UInt128 columns))
                _reconstructionColumns.Set(blockRoot, columns | (UInt128.One << (int)sidecar.Index));
            wake = TakeWakeOnArrival(blockRoot, sidecar.Index);
        }

        wake?.Invoke();
    }

    private void PruneMemory()
    {
        ulong memoryFloor = persistence.MemoryFloor;
        if (memoryFloor <= _memoryPrunedBelow) return;

        _memoryPrunedBelow = memoryFloor;
        _byRootAndColumn.PruneBefore(memoryFloor);
        _gloasByRootAndColumn.PruneBefore(memoryFloor);
    }

    /// <summary>
    /// Registers <paramref name="wake"/> to run once, on the thread that adds the last of the <paramref name="columns"/> not yet held for
    /// <paramref name="blockRoot"/>, replacing an earlier watch on the root.
    /// </summary>
    /// <param name="gloas">Whether the columns are Gloas sidecars, where a parked candidate counts as held.</param>
    /// <returns>Whether the watch is set; <c>false</c> when every column is held already, so no arrival would wake it.</returns>
    /// <remarks>
    /// A column counts once it is given to the pool, whether or not it later verifies, so the woken retry decides availability.
    /// Only roots watched cost anything per sidecar, and the caller bounds the watches by the blocks it waits for.
    /// </remarks>
    internal bool TryWatch(Hash256 blockRoot, IReadOnlyList<ulong> columns, bool gloas, Action wake)
    {
        // The store is probed before the lock and memory inside it: a column added in between is in memory first, so it is seen either way.
        List<ulong> notStored = [.. columns.Where(column => !persistence.Holds(blockRoot, column))];
        HashSet<ulong> missing = [];
        lock (_servedLock)
        {
            foreach (ulong column in notStored)
            {
                if (!(gloas ? _gloasByRootAndColumn.TryGet((blockRoot, column), out _) || HasPendingGloas(blockRoot, column) : _byRootAndColumn.TryGet((blockRoot, column), out _)))
                {
                    missing.Add(column);
                }
            }

            if (missing.Count == 0)
            {
                _watches.Remove(blockRoot);
                Volatile.Write(ref _watchCount, _watches.Count);
                return false;
            }

            _watches[blockRoot] = new ColumnWatch(missing, wake);
            Volatile.Write(ref _watchCount, _watches.Count);
            return true;
        }
    }

    internal void Unwatch(Hash256 blockRoot)
    {
        lock (_servedLock)
        {
            _watches.Remove(blockRoot);
            Volatile.Write(ref _watchCount, _watches.Count);
        }
    }

    internal int WatchCount
    {
        get
        {
            lock (_servedLock)
            {
                return _watches.Count;
            }
        }
    }

    private Action? TakeWakeOnArrival(Hash256 blockRoot, ulong column)
    {
        if (_watches.Count == 0 || !_watches.TryGetValue(blockRoot, out ColumnWatch? watch) || !watch.Missing.Remove(column) || watch.Missing.Count > 0)
        {
            return null;
        }

        _watches.Remove(blockRoot);
        Volatile.Write(ref _watchCount, _watches.Count);
        return watch.Wake;
    }

    private bool HasPendingGloas(Hash256 blockRoot, ulong column)
    {
        lock (_pendingLock)
        {
            return _pendingByKey.ContainsKey((blockRoot, column));
        }
    }

    private sealed class ColumnWatch(HashSet<ulong> missing, Action wake)
    {
        public HashSet<ulong> Missing { get; } = missing;
        public Action Wake { get; } = wake;
    }

    public bool TryGet(Hash256 blockRoot, ulong column, out DataColumnSidecar? sidecar)
    {
        lock (_servedLock)
        {
            if (_byRootAndColumn.TryGet((blockRoot, column), out sidecar))
            {
                return true;
            }
        }

        return persistence.TryGet(blockRoot, column, out sidecar);
    }

    /// <summary>Stores a verified Gloas sidecar under its own <c>beacon_block_root</c> and <c>index</c>, and drops every pending candidate for them.</summary>
    /// <exception cref="ArgumentException"><paramref name="sidecar"/> names no beacon block root.</exception>
    public void AddGloas(DataColumnSidecarGloas sidecar)
    {
        Hash256 blockRoot = BlockRootOf(sidecar);
        Action? wake;
        persistence.AddGloas(blockRoot, sidecar);
        lock (_servedLock)
        {
            MarkGiven(sidecar.Slot);
            _gloasByRootAndColumn.Set((blockRoot, sidecar.Index), sidecar.Slot, sidecar);
            PruneMemory();
            wake = TakeWakeOnArrival(blockRoot, sidecar.Index);
        }

        lock (_pendingLock)
        {
            if (_pendingByKey.Remove((blockRoot, sidecar.Index), out List<DataColumnSidecarGloas>? candidates))
            {
                _pendingCount -= candidates.Count;
            }
        }

        wake?.Invoke();
    }

    public bool TryGetGloas(Hash256 blockRoot, ulong column, [NotNullWhen(true)] out DataColumnSidecarGloas? sidecar)
    {
        lock (_servedLock)
        {
            if (_gloasByRootAndColumn.TryGet((blockRoot, column), out sidecar))
            {
                return true;
            }
        }

        return persistence.TryGetGloas(blockRoot, column, out sidecar);
    }

    /// <summary>Reads accepted columns awaiting persistence without taking the store writer's locks.</summary>
    internal SszBlobCell[]? GetUnwrittenCells(Hash256 blockRoot, ulong column, bool gloas) => persistence.GetUnwrittenCells(blockRoot, column, gloas);

    /// <summary>Completes once every sidecar added before this call is in the store, or its write failed.</summary>
    /// <remarks>A reader of the store itself, such as a check of the columns it holds, must wait for this first.</remarks>
    internal Task WaitDrain(CancellationToken cancellationToken) => persistence.WaitDrain(cancellationToken);

    /// <summary>
    /// Parks an unverified Gloas sidecar whose block is not yet known as a candidate for its own
    /// <c>beacon_block_root</c> and <c>index</c>, unless that key or the pool is full.
    /// </summary>
    /// <param name="sidecar">The unverified sidecar.</param>
    /// <param name="currentSlot">The wall-clock slot, which sets the retention window.</param>
    /// <returns>Whether the sidecar was parked.</returns>
    /// <remarks>
    /// The source of an unverified sidecar is unknown, so no arrival can displace an earlier one: a key keeps
    /// its first <see cref="MaxPendingGloasCandidatesPerKey"/> candidates, and a full pool refuses new ones.
    /// A candidate is kept until the end of the slot after its own, so a flood holds space only while it lasts.
    /// A flood can still deny parking at no cost to its sender, so a sampled column missing when its block arrives can be recovered only by a DataColumnSidecarsByRoot request.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="sidecar"/> names no beacon block root.</exception>
    public bool AddPendingGloas(DataColumnSidecarGloas sidecar, ulong currentSlot)
    {
        (Hash256 BlockRoot, ulong Column) key = (BlockRootOf(sidecar), sidecar.Index);

        lock (_pendingLock)
        {
            PruneStalePending(currentSlot);
            if (IsStale(sidecar, currentSlot) || _pendingCount >= _maxPendingGloas)
            {
                return false;
            }

            if (!_pendingByKey.TryGetValue(key, out List<DataColumnSidecarGloas>? candidates))
            {
                candidates = [];
                _pendingByKey[key] = candidates;
            }
            else if (candidates.Count >= MaxPendingGloasCandidatesPerKey)
            {
                return false;
            }

            candidates.Add(sidecar);
            _pendingCount++;
        }

        if (Volatile.Read(ref _watchCount) == 0)
        {
            return true;
        }

        // After the pending lock is released: watches are guarded by the served lock, which registration takes before the pending one.
        Action? wake;
        lock (_servedLock)
        {
            wake = TakeWakeOnArrival(key.BlockRoot, key.Column);
        }

        wake?.Invoke();
        return true;
    }

    /// <summary>A snapshot of the parked, unverified Gloas candidates for a block root and column, in arrival order.</summary>
    /// <remarks>The caller must verify each against the block and match its <c>slot</c> to the block's before use.</remarks>
    public DataColumnSidecarGloas[] GetPendingGloas(Hash256 blockRoot, ulong column)
    {
        lock (_pendingLock)
        {
            return _pendingByKey.TryGetValue((blockRoot, column), out List<DataColumnSidecarGloas>? candidates) ? [.. candidates] : [];
        }
    }

    /// <summary>Drops a parked candidate that failed verification against its block; a no-op if it is no longer parked.</summary>
    public void DiscardPendingGloas(DataColumnSidecarGloas sidecar)
    {
        if (sidecar.BeaconBlockRoot is not { } blockRoot) return;

        lock (_pendingLock)
        {
            if (!_pendingByKey.TryGetValue((blockRoot, sidecar.Index), out List<DataColumnSidecarGloas>? candidates)) return;

            for (int i = 0; i < candidates.Count; i++)
            {
                if (ReferenceEquals(candidates[i], sidecar))
                {
                    candidates.RemoveAt(i);
                    _pendingCount--;
                    if (candidates.Count == 0)
                    {
                        _pendingByKey.Remove((blockRoot, sidecar.Index));
                    }

                    return;
                }
            }
        }
    }

    internal int PendingGloasCount
    {
        get
        {
            lock (_pendingLock)
            {
                return _pendingCount;
            }
        }
    }

    private void PruneStalePending(ulong currentSlot)
    {
        if (currentSlot <= _pendingPrunedAtSlot)
        {
            return;
        }

        _pendingPrunedAtSlot = currentSlot;
        List<(Hash256 BlockRoot, ulong Column)>? emptied = null;
        foreach (KeyValuePair<(Hash256 BlockRoot, ulong Column), List<DataColumnSidecarGloas>> entry in _pendingByKey)
        {
            for (int i = entry.Value.Count - 1; i >= 0; i--)
            {
                if (IsStale(entry.Value[i], currentSlot))
                {
                    entry.Value.RemoveAt(i);
                    _pendingCount--;
                }
            }

            if (entry.Value.Count == 0)
            {
                (emptied ??= []).Add(entry.Key);
            }
        }

        if (emptied is not null)
        {
            foreach ((Hash256 BlockRoot, ulong Column) key in emptied)
            {
                _pendingByKey.Remove(key);
            }
        }
    }

    // A candidate outlives its own slot by one, so a block that arrives late in the next slot still finds it.
    private static bool IsStale(DataColumnSidecarGloas sidecar, ulong currentSlot) => sidecar.Slot < currentSlot && currentSlot - sidecar.Slot > 1;

    // A sidecar older than the first one given does not make the slots between them complete.
    private void MarkGiven(ulong slot) => _firstGivenSlot ??= slot;

    private static Hash256 BlockRootOf(DataColumnSidecarGloas sidecar) =>
        sidecar.BeaconBlockRoot ?? throw new ArgumentException("A Gloas data column sidecar must name its beacon block root", nameof(sidecar));

    /// <summary>
    /// Sidecars by (block root, column): at most <paramref name="capacity"/> retained lowest slot first, oldest first within a
    /// slot, plus the <paramref name="capacity"/> most recently given; not thread-safe.
    /// </summary>
    /// <remarks>
    /// The retained set is what <see cref="IncompleteBelow"/> describes. The recent set holds a sidecar the retained set
    /// refuses, so a verified range-synced column below every held slot is still found when its block is imported.
    /// </remarks>
    private sealed class SlotOrderedSidecars<TSidecar>(int capacity, bool keepRecent) where TSidecar : class
    {
        private readonly int _capacity = capacity >= 1 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "The pool must hold at least one sidecar");
        private readonly Dictionary<(Hash256 BlockRoot, ulong Column), (TSidecar Sidecar, ulong Slot, LinkedListNode<(Hash256 BlockRoot, ulong Column)> Node)> _entries = [];
        private readonly SortedDictionary<ulong, LinkedList<(Hash256 BlockRoot, ulong Column)>> _keysBySlot = [];
        private readonly LruCache<(Hash256 BlockRoot, ulong Column), TSidecar>? _recent = keepRecent ? new(capacity, "recent data column sidecars") : null;

        /// <summary>One past the highest slot that lost or was refused a retained sidecar; every slot from here up is retained completely.</summary>
        public ulong IncompleteBelow { get; private set; }
        public int SlotCount => _keysBySlot.Count;

        public void Set((Hash256 BlockRoot, ulong Column) key, ulong slot, TSidecar sidecar)
        {
            _recent?.Set(key, sidecar);
            if (_entries.TryGetValue(key, out (TSidecar Sidecar, ulong Slot, LinkedListNode<(Hash256 BlockRoot, ulong Column)> Node) held))
            {
                if (held.Slot == slot)
                {
                    _entries[key] = (sidecar, slot, held.Node);
                    return;
                }

                Remove(key, held.Slot);
            }

            if (_entries.Count >= _capacity && !TryEvictAtOrBelow(slot))
            {
                MarkIncomplete(slot);
                return;
            }

            if (!_keysBySlot.TryGetValue(slot, out LinkedList<(Hash256 BlockRoot, ulong Column)>? keys))
            {
                keys = [];
                _keysBySlot[slot] = keys;
            }

            _entries[key] = (sidecar, slot, keys.AddLast(key));
        }

        public bool TryGet((Hash256 BlockRoot, ulong Column) key, [NotNullWhen(true)] out TSidecar? sidecar)
        {
            if (_entries.TryGetValue(key, out (TSidecar Sidecar, ulong Slot, LinkedListNode<(Hash256 BlockRoot, ulong Column)> Node) held))
            {
                sidecar = held.Sidecar;
                return true;
            }

            sidecar = null;
            return _recent?.TryGet(key, out sidecar!) == true && sidecar is not null;
        }

        public void PruneBefore(ulong slot)
        {
            while (_keysBySlot.Count > 0)
            {
                using IEnumerator<KeyValuePair<ulong, LinkedList<(Hash256 BlockRoot, ulong Column)>>> entries = _keysBySlot.GetEnumerator();
                entries.MoveNext();
                if (entries.Current.Key >= slot) break;
                Remove(entries.Current.Value.First!.Value, entries.Current.Key);
            }
        }

        // A slot below the lowest held one would itself be the next eviction, so it is refused instead of displacing a higher slot.
        private bool TryEvictAtOrBelow(ulong slot)
        {
            foreach (KeyValuePair<ulong, LinkedList<(Hash256 BlockRoot, ulong Column)>> lowest in _keysBySlot)
            {
                if (slot < lowest.Key) return false;

                Remove(lowest.Value.First!.Value, lowest.Key);
                return true;
            }

            return false;
        }

        private void Remove((Hash256 BlockRoot, ulong Column) key, ulong slot)
        {
            LinkedList<(Hash256 BlockRoot, ulong Column)> keys = _keysBySlot[slot];
            keys.Remove(_entries[key].Node);
            _entries.Remove(key);
            if (keys.Count == 0)
            {
                _keysBySlot.Remove(slot);
            }

            MarkIncomplete(slot);
        }

        private void MarkIncomplete(ulong slot) => IncompleteBelow = Math.Max(IncompleteBelow, slot == ulong.MaxValue ? slot : slot + 1);
    }
}
