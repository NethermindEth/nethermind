// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.PersistedSnapshots;

namespace Nethermind.State.Flat.Sync;

/// <summary>Retains a verified intermediate sync state for read-only consensus queries.</summary>
public sealed class FlatSyncState : IDisposable
{
    private readonly Lock _lock = new();
    private StateId _stateId;
    private ReadOnlySnapshotBundle? _bundle;

    /// <summary>Takes ownership of a snapshot reader without advancing the persisted state boundary.</summary>
    public void Publish(in StateId stateId, IPersistence.IPersistenceReader reader)
    {
        ReadOnlySnapshotBundle bundle = new(new SnapshotPooledList(0), reader, false,
            PersistedSnapshotStack.Empty(), bufferPin: null);
        using Lock.Scope scope = _lock.EnterScope();
        _bundle?.Dispose();
        _stateId = stateId;
        Volatile.Write(ref _bundle, bundle);
    }

    /// <summary>Whether the requested intermediate state is available.</summary>
    public bool HasState(in StateId stateId)
    {
        if (Volatile.Read(ref _bundle) is null) return false;
        using Lock.Scope scope = _lock.EnterScope();
        return _bundle is not null && _stateId == stateId;
    }

    /// <summary>Leases the immutable snapshot for the requested intermediate state.</summary>
    public bool TryLease(in StateId stateId, [NotNullWhen(true)] out ReadOnlySnapshotBundle? bundle)
    {
        bundle = null;
        if (Volatile.Read(ref _bundle) is null) return false;
        using Lock.Scope scope = _lock.EnterScope();
        bundle = _stateId == stateId ? _bundle : null;
        if (bundle is null) return false;
        bundle.AcquireLease();
        return true;
    }

    /// <summary>Releases the retained state; outstanding reader leases remain valid.</summary>
    public void Clear()
    {
        using Lock.Scope scope = _lock.EnterScope();
        _bundle?.Dispose();
        Volatile.Write(ref _bundle, null);
    }

    public void Dispose() => Clear();
}
