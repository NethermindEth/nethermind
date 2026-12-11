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
    public void Grants_keep_every_window_within_the_limit(long[] costs, long[] now, bool[] expected)
    {
        PeerRequestBudget budget = new(3, TimeSpan.FromTicks(Window));

        Assert.That(costs.Select((cost, i) => budget.TryReserve(cost, now[i])), Is.EqualTo(expected));
    }

    [Test]
    public void A_joint_grant_charges_both_budgets_or_neither()
    {
        PeerRequestBudget requests = new(3, TimeSpan.FromTicks(Window));
        PeerRequestBudget objects = new(10, TimeSpan.FromTicks(Window));
        long[] objectCosts = [8, 3, 1, 1, 1];

        // The second request has no room for its objects, so it is not charged as a request either and the fourth still fits; the fifth is past the request limit.
        Assert.That(objectCosts.Select(cost => requests.TryReserve(1, 0, objects, cost)), Is.EqualTo(new[] { true, false, true, true, false }));
    }
}
