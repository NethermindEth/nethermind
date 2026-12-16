// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P;

namespace Nethermind.BeaconChain.Test.P2P;

public class PeerRequestBudgetTests
{
    private const long Window = 60;

    [TestCase(new long[] { 1, 1, 1, 1 }, new long[] { 0, 0, 0, 0 }, new[] { true, true, true, false }, TestName = "A request past the limit is refused")]
    [TestCase(new long[] { 2, 2, 1 }, new long[] { 0, 10, 10 }, new[] { true, false, true }, TestName = "Cost is counted, not requests")]
    [TestCase(new long[] { 5, 1 }, new long[] { 0, 0 }, new[] { true, false }, TestName = "A cost above the limit is charged as the whole limit")]
    [TestCase(new long[] { 3, 1, 1 }, new long[] { 0, 59, 60 }, new[] { true, false, true }, TestName = "Requests past the window are forgotten")]
    public void Grants_keep_every_window_within_the_limit(long[] costs, long[] times, bool[] expected)
    {
        long now = 0;
        PeerRequestBudget budget = new(3, TimeSpan.FromTicks(Window), () => now);

        Assert.That(costs.Select((cost, i) =>
        {
            now = times[i];
            return budget.TryReserve(cost);
        }), Is.EqualTo(expected));
    }

    [Test]
    public void A_joint_grant_charges_both_budgets_or_neither()
    {
        PeerRequestBudget requests = new(3, TimeSpan.FromTicks(Window), static () => 0);
        PeerRequestBudget objects = new(10, TimeSpan.FromTicks(Window), static () => 0);
        long[] objectCosts = [8, 3, 1, 1, 1];

        // The second request has no room for its objects, so it is not charged as a request either and the fourth still fits; the fifth is past the request limit.
        Assert.That(objectCosts.Select(cost => requests.TryReserve(1, objects, cost)), Is.EqualTo(new[] { true, false, true, true, false }));
    }

    private static readonly (long Limit, long TekuLimit, long Cost)[] Trackers =
    [
        (BeaconPeerManager.MaxRequestsPerWindow, 100, 1),
        (BeaconPeerManager.MaxBlocksPerWindow, 500, 16),
    ];

    [Test]
    public void A_steady_sender_stays_within_a_whole_second_rate_tracker(
        [ValueSource(nameof(Trackers))] (long Limit, long TekuLimit, long Cost) tracker,
        [Values(1, 50, 100)] int intervalMs)
    {
        (long limit, long tekuLimit, long cost) = tracker;
        long now = 0;
        PeerRequestBudget budget = new(limit, BeaconPeerManager.RequestBudgetWindow, () => now);
        // Teku's RateTrackerImpl: a request keyed by its whole second counts until entries older than now - 60 s are pruned.
        Queue<(long Second, long Cost)> tracked = new();
        long trackedCost = 0;

        for (long ms = 0; ms < 200_000; ms += intervalMs)
        {
            now = ms * TimeSpan.TicksPerMillisecond;
            if (!budget.TryReserve(cost)) continue;

            long second = ms / 1000;
            while (tracked.TryPeek(out (long Second, long Cost) oldest) && oldest.Second < second - 60)
            {
                tracked.Dequeue();
                trackedCost -= oldest.Cost;
            }

            Assert.That(trackedCost + cost, Is.LessThanOrEqualTo(tekuLimit), $"refused at {ms} ms");
            tracked.Enqueue((second, cost));
            trackedCost += cost;
        }
    }

    [Test]
    public void Concurrent_reservations_expire_in_the_order_they_were_granted()
    {
        const int reservations = 20_000;
        long clock = 0;
        PeerRequestBudget budget = new(3, TimeSpan.FromTicks(10), () => Interlocked.Increment(ref clock));

        int granted = 0;
        Parallel.For(0, reservations, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
        {
            if (budget.TryReserve(1)) Interlocked.Increment(ref granted);
        });

        // Each reservation reads one tick, so every ten consecutive ticks grant exactly three, whatever the threads' interleaving.
        Assert.That(granted, Is.EqualTo(reservations / 10 * 3));
    }
}
