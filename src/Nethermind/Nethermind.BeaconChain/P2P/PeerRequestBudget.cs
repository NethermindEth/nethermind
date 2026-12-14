// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.BeaconChain.P2P;

/// <summary>A sliding-window budget of the requests or requested objects this node sends one peer.</summary>
/// <param name="limit">The most cost granted within any <paramref name="window"/>.</param>
/// <param name="clock">The current time in ticks, never going backwards; read under the budget's lock so grants are queued in time order.</param>
internal sealed class PeerRequestBudget(long limit, TimeSpan window, Func<long> clock)
{
    private readonly Lock _lock = new();
    private readonly Queue<(long At, long Cost)> _granted = new();
    private long _grantedCost;

    /// <summary>Grants <paramref name="cost"/>, capped at the limit, now if the window ending now has room for it.</summary>
    public bool TryReserve(long cost) => TryReserve(cost, null, 0);

    /// <summary>Grants <paramref name="cost"/> here and <paramref name="otherCost"/> on <paramref name="other"/> now if both have room, and neither otherwise.</summary>
    /// <remarks>Both are charged at the time this budget reads, so <paramref name="other"/> stays in time order only while it is reserved through this budget alone.</remarks>
    public bool TryReserve(long cost, PeerRequestBudget? other, long otherCost)
    {
        cost = Capped(cost);
        lock (_lock)
        {
            long now = clock();
            if (!Fits(cost, now)) return false;
            if (other is null)
            {
                Grant(cost, now);
                return true;
            }

            otherCost = other.Capped(otherCost);
            lock (other._lock)
            {
                if (!other.Fits(otherCost, now)) return false;
                other.Grant(otherCost, now);
                Grant(cost, now);
                return true;
            }
        }
    }

    private long Capped(long cost) => Math.Min(cost, limit);

    private bool Fits(long cost, long now)
    {
        while (_granted.TryPeek(out (long At, long Cost) oldest) && oldest.At + window.Ticks <= now)
        {
            _granted.Dequeue();
            _grantedCost -= oldest.Cost;
        }

        return _grantedCost + cost <= limit;
    }

    private void Grant(long cost, long now)
    {
        _granted.Enqueue((now, cost));
        _grantedCost += cost;
    }
}
