// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.BeaconChain.P2P;

/// <summary>A sliding-window budget of the requests or requested objects this node sends one peer.</summary>
/// <remarks>Grants are made in order, each no earlier than the one before, so a cheap request never overtakes a costly one.</remarks>
/// <param name="limit">The most cost granted within any <paramref name="window"/>.</param>
internal sealed class PeerRequestBudget(long limit, TimeSpan window)
{
    private readonly Queue<(long At, long Cost)> _granted = new();
    private long _grantedCost;
    private long _lastAt;

    /// <summary>Grants <paramref name="cost"/>, capped at the limit, at the earliest time from <paramref name="earliest"/> on that keeps every window within the limit.</summary>
    /// <param name="earliest">The time, in ticks, the request could be sent at the earliest.</param>
    /// <returns>The granted time, in ticks.</returns>
    public long Reserve(long cost, long earliest)
    {
        cost = Math.Min(cost, limit);
        lock (_granted)
        {
            while (_granted.TryPeek(out (long At, long Cost) oldest) && oldest.At + window.Ticks <= earliest)
            {
                _granted.Dequeue();
                _grantedCost -= oldest.Cost;
            }

            long at = Math.Max(earliest, _lastAt);
            long inWindow = _grantedCost;
            foreach ((long grantedAt, long grantedCost) in _granted)
            {
                if (inWindow + cost <= limit) break;
                inWindow -= grantedCost;
                at = Math.Max(at, grantedAt + window.Ticks);
            }

            _granted.Enqueue((at, cost));
            _grantedCost += cost;
            _lastAt = at;
            return at;
        }
    }
}
