// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P;

/// <summary>Keeps nothing beyond the pool's memory, so the pool serves only what its memory holds.</summary>
/// <param name="config">The most sidecars each of the pool's memory maps retains.</param>
public sealed class MemoryOnlyDataColumnSidecars(IBeaconChainConfig config) : IDataColumnSidecarPersistence
{
    private readonly Lock _lock = new();
    private ulong _seededFloor;

    public int MemoryCapacity => config.DataColumnSidecarPoolCapacity;

    public bool KeepsRecentInMemory => true;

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

    public void Add(Hash256 blockRoot, ulong slot, DataColumnSidecar sidecar) { }

    public void AddGloas(Hash256 blockRoot, DataColumnSidecarGloas sidecar) { }

    public Task WaitDrain(CancellationToken cancellationToken) => Task.CompletedTask;

    public bool Holds(Hash256 blockRoot, ulong column) => false;

    public bool TryGet(Hash256 blockRoot, ulong column, out DataColumnSidecar? sidecar)
    {
        sidecar = null;
        return false;
    }

    public bool TryGetGloas(Hash256 blockRoot, ulong column, [NotNullWhen(true)] out DataColumnSidecarGloas? sidecar)
    {
        sidecar = null;
        return false;
    }

    public bool TryGetColumns(ulong slot, Hash256 blockRoot, out UInt128 columns)
    {
        columns = UInt128.Zero;
        return true;
    }

    public SszBlobCell[]? GetUnwrittenCells(Hash256 blockRoot, ulong column, bool gloas) => null;
}
