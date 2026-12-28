// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.P2P;

/// <summary>Persists the pool's sidecars in the store, which serves what the pool's memory no longer holds.</summary>
/// <remarks>
/// Writes run on <paramref name="writeScheduler"/> after the sidecar is tracked as unwritten, and pruning runs once per wall-clock epoch.
/// Memory eviction loses nothing, so the held floor is the one the store recorded when the first sidecar was given, raised by pruning
/// and by a failed write, and it survives a restart. Store retention must satisfy Eip7594DasConstants.MinEpochsForDataColumnSidecarsRequests.
/// </remarks>
/// <param name="store">Persistence and read-through storage.</param>
/// <param name="clock">Retention clock.</param>
/// <param name="status">Finalized epoch for pruning noncanonical sidecars.</param>
/// <param name="logManager">Reports store faults.</param>
/// <param name="writeScheduler">Runs writes and prunes in order.</param>
/// <param name="config">The maximum sidecars per memory map, and the custody group count used to identify persisted sampled columns.</param>
public sealed class StoredDataColumnSidecars(BeaconChainStore store, SlotClock clock, IBeaconChainStatusSource status, ILogManager logManager,
    IColumnWriteScheduler writeScheduler, IBeaconChainConfig config) : IDataColumnSidecarPersistence
{
    /// <summary>The most sidecars each memory map holds in front of the store.</summary>
    private const int MaxMemoryCapacity = 512;

    /// <summary>How many slots below the wall clock the memory keeps sidecars in front of the store.</summary>
    private const ulong MemorySlots = 64;

    private readonly ILogger _logger = logManager.GetClassLogger<StoredDataColumnSidecars>();

    private readonly Lock _lock = new();
    private ulong _seededFloor;
    private ulong _writeFailedBelow;
    private long _writeFailureVersion;
    private ulong _writeFailedPersisted;
    private ulong _storedRangeUncheckedBelow;
    private ulong _prunedFloor;
    private ulong _memoryFloor;
    private int _storeReadFaultReported;
    private ulong? _storedFloor = store.TryGetDataColumnFloor(out ulong storedFloor) ? storedFloor : null;
    private long _lastPrunedEpoch = -1;

    // A corrupt record would otherwise be read and decoded again for every request that names it.
    private readonly LruKeyCache<(Hash256 BlockRoot, ulong Column)> _unreadable = new(256, "unreadable data column sidecars");
    // A sidecar whose store write is queued stays readable here until the store holds it, as memory may evict it first.
    private readonly ConcurrentDictionary<(Hash256 BlockRoot, ulong Column), object> _unwritten = new();

    public int MemoryCapacity => Math.Min(config.DataColumnSidecarPoolCapacity, MaxMemoryCapacity);

    public ulong MemoryFloor => Volatile.Read(ref _memoryFloor);

    public long WriteFailureVersion
    {
        get { lock (_lock) return _writeFailureVersion; }
    }

    public (ulong HeldFrom, ulong RetainedFrom) GetServableFloors(ulong memoryHeldFrom, ulong memoryIncompleteBelow)
    {
        lock (_lock)
        {
            return (Math.Max(_storedFloor ?? ulong.MaxValue, Math.Max(_seededFloor, _writeFailedBelow)),
                Math.Max(_prunedFloor, Math.Max(_writeFailedBelow, _storedRangeUncheckedBelow)));
        }
    }

    // Only a verified range can clear old write failures; a concurrent failure retains its floor (fulu/p2p-interface.md).
    public void ClearWriteFailure(ulong backfilledFrom, ulong verifiedThrough, long failureVersion)
    {
        lock (_lock)
        {
            if (failureVersion == _writeFailureVersion && _writeFailedBelow > backfilledFrom && _writeFailedBelow - 1 <= verifiedThrough)
            {
                _writeFailedBelow = 0;
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A floor the store already recorded is not overridden, only checked in the background, and the floor stays above the top until the check
    /// completes (fulu/p2p-interface.md DataColumnSidecarsByRange): a write the store refused together with the floor it would have raised leaves
    /// a slot incomplete that the recorded floor still covers.
    /// </remarks>
    public Task SeedServableFloor(ulong canonicalIndexTopSlot, CancellationToken cancellationToken)
    {
        ulong top = canonicalIndexTopSlot;
        ulong storedFloor;
        lock (_lock)
        {
            if (_storedFloor is null)
            {
                _seededFloor = Math.Max(_seededFloor, top == ulong.MaxValue ? top : top + 1);
                return Task.CompletedTask;
            }

            storedFloor = _storedFloor.Value;
            _storedRangeUncheckedBelow = top == ulong.MaxValue ? top : top + 1;
        }

        return Task.Run(() => RaiseFloorAboveIncompleteStoredSlot(storedFloor, top, cancellationToken), CancellationToken.None);
    }

    /// <summary>Checks the stored range and lifts the floor held back for it; a check that cannot finish leaves that floor in place, so nothing below the top is claimed complete unchecked.</summary>
    private void RaiseFloorAboveIncompleteStoredSlot(ulong storedFloor, ulong top, CancellationToken cancellationToken)
    {
        ulong? incomplete;
        BeaconChainStore.DataColumnShortfall shortfall;
        try
        {
            incomplete = store.FindIncompleteDataColumnSlot(storedFloor, top, clock.CurrentEpoch, StoredSampledColumns(), out shortfall, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (_logger.IsError) _logger.Error($"Could not check the stored data column sidecars ({e.GetType().Name.Replace(nameof(Exception), string.Empty, StringComparison.Ordinal)}); DataColumnSidecarsByRange is served as complete only above slot {top}");
            return;
        }

        ulong servedFrom = incomplete is { } slot ? (slot == ulong.MaxValue ? slot : slot + 1) : 0;
        lock (_lock)
        {
            _writeFailedBelow = Math.Max(_writeFailedBelow, servedFrom);
            _storedRangeUncheckedBelow = 0;
        }

        if (incomplete is { } incompleteSlot)
        {
            if (_logger.IsInfo) _logger.Info($"Stored data column sidecars at slot {incompleteSlot} are incomplete ({shortfall}); DataColumnSidecarsByRange is served as complete from slot {servedFrom}");
            PersistWriteFailedFloor();
        }
    }

    // Import needed every sampled column, including the configured custody columns (fulu/das-core.md).
    private UInt128? StoredSampledColumns()
    {
        try
        {
            if (store.GetMetadata(BeaconDiscovery.IdentityMetadataKey) is not { } key)
            {
                return null;
            }

            using PrivateKey nodeKey = new(key);
            UInt128 columns = UInt128.Zero;
            foreach (ulong column in new NodeColumnCustody(nodeKey.PublicKey.Hash, config.CustodyGroupCount).SampledColumns)
            {
                columns |= UInt128.One << (int)column;
            }

            return columns;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    public bool TryGetColumns(ulong slot, Hash256 blockRoot, UInt128 known, out UInt128 columns)
    {
        columns = UInt128.Zero;
        for (ulong column = 0; column < Eip7594DasConstants.NumberOfColumns; column++)
        {
            if ((known & (UInt128.One << (int)column)) != UInt128.Zero) continue;
            if (_unwritten.TryGetValue((blockRoot, column), out object? unwritten) && unwritten is DataColumnSidecar)
                columns |= UInt128.One << (int)column;
        }

        try
        {
            columns |= store.GetStoredDataColumns(slot, blockRoot);
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ReportStoreReadFault(e);
            return false;
        }
    }

    public bool Holds(Hash256 blockRoot, ulong column)
    {
        if (_unwritten.ContainsKey((blockRoot, column)))
        {
            return true;
        }

        if (_unreadable.Get((blockRoot, column)))
        {
            return false;
        }

        try
        {
            return store.HasDataColumnRecord(blockRoot, column);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ReportStoreReadFault(e);
            return false;
        }
    }

    // A failing database would otherwise log once per request that names a stored column.
    private void ReportStoreReadFault(Exception e)
    {
        if (Interlocked.Exchange(ref _storeReadFaultReported, 1) == 0 && _logger.IsError)
        {
            _logger.Error($"Reading stored data column sidecars failed; the affected ones are not served until the store recovers: {BeaconPeerManager.DescribeFailure(e)}");
        }
    }

    /// <remarks>A sidecar is read from the store without being cached, so a range request never displaces the pool's memory.</remarks>
    public bool TryGet(Hash256 blockRoot, ulong column, out DataColumnSidecar? sidecar)
    {
        if (_unwritten.TryGetValue((blockRoot, column), out object? unwritten) && unwritten is DataColumnSidecar queued)
        {
            sidecar = queued;
            return true;
        }

        sidecar = null;
        if (_unreadable.Get((blockRoot, column)))
        {
            return false;
        }

        try
        {
            bool found = store.TryGetDataColumnSidecar(blockRoot, column, out sidecar);
            Volatile.Write(ref _storeReadFaultReported, 0);
            return found;
        }
        catch (InvalidDataException e)
        {
            MarkUnreadable(blockRoot, column, gloas: false, e);
            return false;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ReportStoreReadFault(e);
            return false;
        }
    }

    public bool TryGetGloas(Hash256 blockRoot, ulong column, [NotNullWhen(true)] out DataColumnSidecarGloas? sidecar)
    {
        if (_unwritten.TryGetValue((blockRoot, column), out object? unwritten) && unwritten is DataColumnSidecarGloas queued)
        {
            sidecar = queued;
            return true;
        }

        sidecar = null;
        if (_unreadable.Get((blockRoot, column)))
        {
            return false;
        }

        try
        {
            bool found = store.TryGetDataColumnSidecarGloas(blockRoot, column, out sidecar);
            Volatile.Write(ref _storeReadFaultReported, 0);
            return found;
        }
        catch (InvalidDataException e)
        {
            MarkUnreadable(blockRoot, column, gloas: true, e);
            return false;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ReportStoreReadFault(e);
            return false;
        }
    }

    /// <summary>Reads accepted columns awaiting persistence without taking the store writer's locks.</summary>
    public SszBlobCell[]? GetUnwrittenCells(Hash256 blockRoot, ulong column, bool gloas) =>
        _unwritten.TryGetValue((blockRoot, column), out object? sidecar) ? sidecar switch
        {
            DataColumnSidecar fulu when !gloas => fulu.Column ?? [],
            DataColumnSidecarGloas value when gloas => value.Column ?? [],
            _ => null,
        } : null;

    private void MarkUnreadable(Hash256 blockRoot, ulong column, bool gloas, InvalidDataException e)
    {
        _unreadable.Set((blockRoot, column));
        // A write that replaced the record during the failed read clears the marker either after this set or before this re-read.
        try
        {
            if (gloas ? store.TryGetDataColumnSidecarGloas(blockRoot, column, out _) : store.TryGetDataColumnSidecar(blockRoot, column, out _))
            {
                _unreadable.Delete((blockRoot, column));
                return;
            }
        }
        catch (Exception reread) when (reread is not OutOfMemoryException)
        {
            if (_logger.IsDebug) _logger.Debug($"Re-read of stored data column sidecar {blockRoot} index {column} failed: {reread.GetType().Name}: {reread.Message}");
        }

        if (_logger.IsWarn) _logger.Warn($"Stored data column sidecar {blockRoot} index {column} is unreadable and is not served: {e.Message}");
    }

    public void Add(Hash256 blockRoot, ulong slot, DataColumnSidecar sidecar) => QueuePersist(slot, blockRoot, sidecar.Index, sidecar, null);

    public void AddGloas(Hash256 blockRoot, DataColumnSidecarGloas sidecar) => QueuePersist(sidecar.Slot, blockRoot, sidecar.Index, null, sidecar);

    // Tracked before the pool's memory holds the sidecar and released only after the store does, so a reader that misses memory finds one or the other.
    private void QueuePersist(ulong slot, Hash256 blockRoot, ulong column, DataColumnSidecar? fulu, DataColumnSidecarGloas? gloas)
    {
        object sidecar = (object?)fulu ?? gloas!;
        _unwritten[(blockRoot, column)] = sidecar;
        writeScheduler.Post(() =>
        {
            try
            {
                Persist(slot, blockRoot, column, fulu, gloas);
            }
            finally
            {
                // Only this write's entry: a later copy queued for the same key stays until its own write.
                _unwritten.TryRemove(new KeyValuePair<(Hash256, ulong), object>((blockRoot, column), sidecar));
            }
        });
    }

    /// <remarks>A reader of the store itself, such as a check of the columns it holds, must wait for this first.</remarks>
    public Task WaitDrain(CancellationToken cancellationToken) => writeScheduler.WaitDrain(cancellationToken);

    /// <remarks>Failed writes raise the persisted floor where possible, so eviction or restart cannot claim the slot servable.</remarks>
    private void Persist(ulong slot, Hash256 blockRoot, ulong column, DataColumnSidecar? fulu, DataColumnSidecarGloas? gloas)
    {
        try
        {
            if (fulu is not null)
            {
                store.PutDataColumnSidecar(blockRoot, slot, fulu);
            }
            else
            {
                store.PutDataColumnSidecar(gloas!);
            }

            _unreadable.Delete((blockRoot, column));
            FixStoredFloor(slot);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (_logger.IsError) _logger.Error($"Could not store data column sidecar {blockRoot} index {column}; slots up to {slot} are no longer served as complete: {BeaconPeerManager.DescribeFailure(e)}");
            lock (_lock)
            {
                _writeFailedBelow = Math.Max(_writeFailedBelow, slot == ulong.MaxValue ? slot : slot + 1);
                _writeFailureVersion++;
            }
        }

        PersistWriteFailedFloor();
        PruneOncePerEpoch();
    }

    private void PersistWriteFailedFloor()
    {
        ulong failedBelow;
        ulong floor;
        lock (_lock)
        {
            failedBelow = _writeFailedBelow;
            if (failedBelow <= _writeFailedPersisted)
            {
                return;
            }

            floor = Math.Max(failedBelow, _seededFloor);
        }

        try
        {
            store.RaiseDataColumnFloor(floor);
            lock (_lock)
            {
                _writeFailedPersisted = Math.Max(_writeFailedPersisted, failedBelow);
                _storedFloor = _storedFloor is { } known ? Math.Max(known, floor) : floor;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (_logger.IsError) _logger.Error($"Could not record that slots up to {failedBelow} lost a data column sidecar; retried after the next one: {BeaconPeerManager.DescribeFailure(e)}");
        }
    }

    // The seed carries into the recorded floor, so a later start, which skips the seed, never takes a late column's slot for it.
    private void FixStoredFloor(ulong slot)
    {
        lock (_lock)
        {
            if (_storedFloor is not null)
            {
                return;
            }

            ulong floor = Math.Max(slot, _seededFloor);
            store.RaiseDataColumnFloor(floor);
            _storedFloor = floor;
        }
    }

    private void PruneOncePerEpoch()
    {
        long epoch = (long)clock.CurrentEpoch;
        long previous = Volatile.Read(ref _lastPrunedEpoch);
        if (previous == epoch || Interlocked.CompareExchange(ref _lastPrunedEpoch, epoch, previous) != previous)
        {
            return;
        }

        try
        {
            ulong retainedFrom = store.GetDataColumnRetentionFloor((ulong)epoch);
            lock (_lock)
            {
                _prunedFloor = Math.Max(_prunedFloor, retainedFrom);
            }

            Volatile.Write(ref _memoryFloor, clock.CurrentSlot > MemorySlots ? clock.CurrentSlot - MemorySlots : 0);
            store.PruneDataColumnSidecars((ulong)epoch, BeaconStateAccessors.ComputeStartSlotAtEpoch(status.CurrentStatus.FinalizedEpoch));
            if (store.TryGetDataColumnFloor(out ulong floor))
            {
                lock (_lock)
                {
                    _storedFloor = _storedFloor is { } known ? Math.Max(known, floor) : _storedFloor;
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (_logger.IsError) _logger.Error($"Pruning the stored data column sidecars failed; they are pruned again next epoch: {BeaconPeerManager.DescribeFailure(e)}");
        }
    }
}
