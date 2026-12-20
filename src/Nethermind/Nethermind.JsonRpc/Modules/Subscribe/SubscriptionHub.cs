// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace Nethermind.JsonRpc.Modules.Subscribe;

/// <summary>Shares upstream event handlers among subscriptions and provides a snapshot for dispatch.</summary>
/// <remarks>
/// Under the membership lock, the first member attaches the upstream handler and the last detaches it.
/// The first dispatch after a membership change publishes a snapshot under that lock. Dispatch reads it
/// outside the lock, so subscriptions can join or leave while an event is in progress.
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
            if (!_members.Add(subscription)) return;
            MembershipChanged(subscription, added: true);
            _snapshot = null;
            if (_members.Count == 1) Attach();
        }
    }

    public bool Remove(T subscription)
    {
        lock (_lock)
        {
            if (!_members.Remove(subscription)) return false;
            MembershipChanged(subscription, added: false);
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

    protected virtual void MembershipChanged(T member, bool added) { }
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

/// <summary>Stores a singleton inline and shares unchanged members with snapshots already in dispatch.</summary>
internal readonly struct SubscriptionBucket<T>(T first, ImmutableHashSet<T>? others = null) where T : class
{
    public T First { get; } = first;
    public bool IsSingle => others is null;
    public SubscriptionBucket<T> Add(T member) => new(First, (others ?? ImmutableHashSet<T>.Empty).Add(member));

    // The caller removes singleton buckets from the index.
    public SubscriptionBucket<T> Remove(T member)
    {
        bool removingFirst = ReferenceEquals(First, member);
        T retained = removingFirst ? others!.First() : First;
        ImmutableHashSet<T> remaining = others!.Remove(removingFirst ? retained : member);
        return new(retained, remaining.IsEmpty ? null : remaining);
    }

    public Enumerator GetEnumerator() => new(First, others);

    public struct Enumerator(T first, ImmutableHashSet<T>? others) : IDisposable
    {
        private ImmutableHashSet<T>.Enumerator _rest = others?.GetEnumerator() ?? default;
        private bool _first = true;
        public T Current { get; private set; } = first;

        public bool MoveNext()
        {
            if (_first)
            {
                _first = false;
                return true;
            }
            if (others is null || !_rest.MoveNext()) return false;
            Current = _rest.Current;
            return true;
        }

        public void Dispose()
        {
            if (others is not null) _rest.Dispose();
        }
    }

    public static void Update<TKey>(ImmutableDictionary<TKey, SubscriptionBucket<T>>.Builder index, TKey key, T member, bool added) where TKey : notnull
    {
        if (added)
            index[key] = index.TryGetValue(key, out SubscriptionBucket<T> bucket) ? bucket.Add(member) : new(member);
        else if (index[key] is { IsSingle: false } shared)
            index[key] = shared.Remove(member);
        else
            index.Remove(key);
    }
}

/// <summary>Groups equivalent predicates on membership changes. Dispatch looks up their canonical keys by identity.</summary>
internal sealed class SubscriptionGroups<TKey, T>(IEqualityComparer<TKey> comparer) where TKey : class where T : class
{
    private readonly HashSet<TKey> _keys = [with(comparer)];
    private readonly ImmutableDictionary<TKey, SubscriptionBucket<T>>.Builder _members =
        ImmutableDictionary.CreateBuilder<TKey, SubscriptionBucket<T>>(ReferenceEqualityComparer.Instance);

    public ImmutableDictionary<TKey, SubscriptionBucket<T>> Snapshot() => _members.ToImmutable();

    /// <returns>The canonical predicate to insert into or remove from the routing index when a group starts or ends.</returns>
    public TKey? Update(TKey key, T member, bool added)
    {
        if (!_keys.TryGetValue(key, out TKey? existing))
        {
            _keys.Add(key);
            _members.Add(key, new(member));
            return key;
        }

        SubscriptionBucket<T> bucket = _members[existing];
        if (!added && bucket.IsSingle)
        {
            _keys.Remove(existing);
            _members.Remove(existing);
            return existing;
        }
        _members[existing] = added ? bucket.Add(member) : bucket.Remove(member);
        return null;
    }
}
