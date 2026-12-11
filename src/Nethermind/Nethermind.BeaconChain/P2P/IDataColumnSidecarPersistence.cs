// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P;

/// <summary>Keeps the sidecars a <see cref="DataColumnSidecarPool"/> was given beyond its memory, and sets the servable floors that follow from that.</summary>
/// <remarks>
/// The pool calls <see cref="GetServableFloors"/> and <see cref="ClearWriteFailure"/> while holding its own lock. An implementation never calls
/// back into the pool, so any lock of its own is always taken inside the pool's.
/// </remarks>
public interface IDataColumnSidecarPersistence
{
    /// <summary>The most sidecars each of the pool's memory maps retains.</summary>
    int MemoryCapacity { get; }

    /// <summary>Whether the pool's memory also keeps the most recently given sidecars it would not retain, as nothing else keeps them.</summary>
    bool KeepsRecentInMemory { get; }

    /// <summary>The slot below which the pool's memory need not keep sidecars.</summary>
    ulong MemoryFloor { get; }

    /// <summary>The number <see cref="ClearWriteFailure"/> must be given to clear the failures recorded so far.</summary>
    long WriteFailureVersion { get; }

    /// <summary>
    /// The lowest slot from which every given sidecar is held, before backfill lowers it, and the lowest slot that is retained at all.
    /// </summary>
    /// <param name="memoryHeldFrom">The lowest slot from which the pool's memory holds every sidecar it was given.</param>
    /// <param name="memoryIncompleteBelow">One past the highest slot the pool's memory lost or refused a sidecar for.</param>
    (ulong HeldFrom, ulong RetainedFrom) GetServableFloors(ulong memoryHeldFrom, ulong memoryIncompleteBelow);

    /// <summary>Clears the recorded write failures once backfill from <paramref name="backfilledFrom"/> verified the slots through <paramref name="verifiedThrough"/>.</summary>
    /// <param name="failureVersion">The <see cref="WriteFailureVersion"/> read before the verification; a failure recorded since is kept.</param>
    void ClearWriteFailure(ulong backfilledFrom, ulong verifiedThrough, long failureVersion);

    /// <summary>Floors the servable slots one past <paramref name="canonicalIndexTopSlot"/>, the highest slot the canonical index may hold at start-up.</summary>
    /// <returns>A check of what is already kept, which runs off the caller's thread; it never faults.</returns>
    Task SeedServableFloor(ulong canonicalIndexTopSlot, CancellationToken cancellationToken);

    /// <summary>Keeps a verified Fulu sidecar; called before the pool's memory holds it.</summary>
    void Add(Hash256 blockRoot, ulong slot, DataColumnSidecar sidecar);

    /// <summary>Keeps a verified Gloas sidecar; called before the pool's memory holds it.</summary>
    void AddGloas(Hash256 blockRoot, DataColumnSidecarGloas sidecar);

    /// <summary>Completes once every sidecar added before this call is kept, or failed to be.</summary>
    Task WaitDrain(CancellationToken cancellationToken);

    bool Holds(Hash256 blockRoot, ulong column);

    bool TryGet(Hash256 blockRoot, ulong column, out DataColumnSidecar? sidecar);

    bool TryGetGloas(Hash256 blockRoot, ulong column, [NotNullWhen(true)] out DataColumnSidecarGloas? sidecar);

    /// <summary>The Fulu columns kept for <paramref name="blockRoot"/> at <paramref name="slot"/>, bit <c>i</c> for column <c>i</c>.</summary>
    /// <returns><c>false</c> when they could not all be read; <paramref name="columns"/> then holds only those found.</returns>
    bool TryGetColumns(ulong slot, Hash256 blockRoot, out UInt128 columns);

    /// <summary>The cells of a sidecar that is accepted but not yet kept, or <c>null</c> when there is none.</summary>
    SszBlobCell[]? GetUnwrittenCells(Hash256 blockRoot, ulong column, bool gloas);
}
