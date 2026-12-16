// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.BeaconChain.P2P.Discovery;

/// <summary>Bounded dial outcomes keyed by endpoint, shared by discovery and admission.</summary>
internal sealed class PeerDialHistory(ITimestamper clock, int capacity = 8192)
{
    internal static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan MaximumBackoff = TimeSpan.FromMinutes(15);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Outcome> _outcomes = [with(StringComparer.Ordinal)];
    private readonly LinkedList<string> _updateOrder = [];

    private readonly record struct Outcome(int Failures, DateTime RecordedAt, DateTime RetryAt, LinkedListNode<string> Node);

    internal int Count { get { lock (_lock) return _outcomes.Count; } }

    internal bool CanDial(string address) => CanDial(address, MaximumBackoff);

    /// <summary>Whether <paramref name="address"/> is out of its backoff, with the backoff capped at <paramref name="maximumBackoff"/>.</summary>
    internal bool CanDial(string address, TimeSpan maximumBackoff)
    {
        lock (_lock)
        {
            if (!_outcomes.TryGetValue(address, out Outcome outcome)) return true;
            DateTime now = clock.UtcNow;
            return now >= outcome.RetryAt || now >= outcome.RecordedAt + maximumBackoff;
        }
    }

    internal int Quality(string address)
    {
        lock (_lock)
        {
            return !_outcomes.TryGetValue(address, out Outcome outcome) ? 0 : outcome.Failures == 0 ? 1 : -outcome.Failures;
        }
    }

    internal void Record(string address, bool connected)
    {
        lock (_lock)
        {
            _outcomes.TryGetValue(address, out Outcome previous);
            int failures = connected ? 0 : Math.Min(previous.Failures + 1, 7);
            long delay = connected ? 0 : Math.Min(InitialBackoff.Ticks << (failures - 1), MaximumBackoff.Ticks);
            // Endpoint jitter prevents repeated failures from all becoming eligible together.
            delay = Math.Min(MaximumBackoff.Ticks, delay + delay / 100 * ((uint)StringComparer.Ordinal.GetHashCode(address) % 21));
            DateTime now = clock.UtcNow;
            DateTime retryAt = now + TimeSpan.FromTicks(delay);
            LinkedListNode<string> node = previous.Node ?? new LinkedListNode<string>(address);
            if (node.List is not null) _updateOrder.Remove(node);
            _updateOrder.AddLast(node);
            _outcomes[address] = new Outcome(failures, now, retryAt, node);
            if (_outcomes.Count > capacity)
            {
                _outcomes.Remove(_updateOrder.First!.Value);
                _updateOrder.RemoveFirst();
            }
        }
    }
}
