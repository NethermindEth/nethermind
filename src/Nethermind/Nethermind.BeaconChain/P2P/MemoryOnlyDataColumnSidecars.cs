// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P;

/// <summary>Keeps no store, so the pool serves only what its memory holds.</summary>
/// <param name="config">The most sidecars each of the pool's memory maps retains, and each of the recent maps here.</param>
/// <remarks>
/// The recent maps hold the most recently given sidecars, including one the pool's memory refuses for being below every slot
/// it holds, so a verified range-synced column is still found when its block is imported.
/// </remarks>
public sealed class MemoryOnlyDataColumnSidecars(IBeaconChainConfig config) : IDataColumnSidecarPersistence
{
    private readonly Lock _lock = new();
    private readonly LruCache<(Hash256 BlockRoot, ulong Column), DataColumnSidecar> _recent = new(config.DataColumnSidecarPoolCapacity, "recent data column sidecars");
    private readonly LruCache<(Hash256 BlockRoot, ulong Column), DataColumnSidecarGloas> _recentGloas = new(config.DataColumnSidecarPoolCapacity, "recent data column sidecars");
    private ulong _seededFloor;

    public int MemoryCapacity => config.DataColumnSidecarPoolCapacity;

    public ulong MemoryFloor => 0;

    public long WriteFailureVersion => 0;

    public (ulong HeldFrom, ulong RetainedFrom) GetServableFloors(ulong memoryHeldFrom, ulong memoryIncompleteBelow)
    {
        lock (_lock)
        {
            return (Math.Max(memoryHeldFrom, _seededFloor), memoryIncompleteBelow);
        }
    }

    public void ClearWriteFailure(ulong backfilledFrom, ulong verifiedThrough, long failureVersion) { }

    public Task SeedServableFloor(ulong canonicalIndexTopSlot, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _seededFloor = Math.Max(_seededFloor, canonicalIndexTopSlot == ulong.MaxValue ? canonicalIndexTopSlot : canonicalIndexTopSlot + 1);
        }

        return Task.CompletedTask;
    }

    public void Add(Hash256 blockRoot, ulong slot, DataColumnSidecar sidecar) => _recent.Set((blockRoot, sidecar.Index), sidecar);

    public void AddGloas(Hash256 blockRoot, DataColumnSidecarGloas sidecar) => _recentGloas.Set((blockRoot, sidecar.Index), sidecar);

    public Task WaitDrain(CancellationToken cancellationToken) => Task.CompletedTask;

    public bool Holds(Hash256 blockRoot, ulong column) => _recent.Contains((blockRoot, column)) || _recentGloas.Contains((blockRoot, column));

    public bool TryGet(Hash256 blockRoot, ulong column, out DataColumnSidecar? sidecar) => _recent.TryGet((blockRoot, column), out sidecar);

    public bool TryGetGloas(Hash256 blockRoot, ulong column, [NotNullWhen(true)] out DataColumnSidecarGloas? sidecar) =>
        _recentGloas.TryGet((blockRoot, column), out sidecar!) && sidecar is not null;

    public bool TryGetColumns(ulong slot, Hash256 blockRoot, UInt128 known, out UInt128 columns)
    {
        columns = UInt128.Zero;
        for (ulong column = 0; column < Eip7594DasConstants.NumberOfColumns; column++)
        {
            if ((known & (UInt128.One << (int)column)) == UInt128.Zero && _recent.Contains((blockRoot, column)))
                columns |= UInt128.One << (int)column;
        }

        return true;
    }

    public SszBlobCell[]? GetUnwrittenCells(Hash256 blockRoot, ulong column, bool gloas) => null;
}
