// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;

namespace Nethermind.JsonRpc.Modules.Subscribe;

/// <summary>Shares upstream event handlers among subscriptions and provides a snapshot for dispatch.</summary>
/// <remarks>
/// The first member attaches the upstream handler and the last detaches it under the same lock.
/// After membership changes, the next caller of <see cref="Snapshot"/> rebuilds the snapshot under that lock.
/// This runs on the upstream event thread for synchronous handlers and on the refresh worker for syncing.
/// Dispatch uses the snapshot outside the lock while subscriptions join or leave.
/// </remarks>
internal abstract class SubscriptionHub<T, TSnapshot> where T : Subscription where TSnapshot : class
{
    private readonly Lock _lock = new();
    private readonly HashSet<T> _members = [with(ReferenceEqualityComparer.Instance)];
    private volatile TSnapshot? _snapshot;

    public void Add(T subscription)
    {
        lock (_lock)
        {
            _members.Add(subscription);
            _snapshot = null;
            if (_members.Count == 1) Attach();
        }
    }

    public bool Remove(T subscription)
    {
        lock (_lock)
        {
            if (!_members.Remove(subscription)) return false;
            _snapshot = null;
            if (_members.Count == 0) Detach();
            return true;
        }
    }

    protected TSnapshot Snapshot()
    {
        if (_snapshot is { } snapshot) return snapshot;
        lock (_lock) return _snapshot ??= BuildSnapshot(_members);
    }

    protected abstract void Attach();
    protected abstract void Detach();
    protected abstract TSnapshot BuildSnapshot(HashSet<T> members);
}

internal sealed class BroadcastHub<T, TEvent>(
    Action<EventHandler<TEvent>> attach,
    Action<EventHandler<TEvent>> detach,
    Action<T[], TEvent> dispatch) : SubscriptionHub<T, T[]> where T : Subscription
{
    protected override T[] BuildSnapshot(HashSet<T> members) => [.. members];
    protected override void Attach() => attach(OnEvent);
    protected override void Detach() => detach(OnEvent);
    private void OnEvent(object? sender, TEvent e) => dispatch(Snapshot(), e);
}
