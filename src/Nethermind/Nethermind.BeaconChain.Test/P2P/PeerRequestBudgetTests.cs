// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P;

namespace Nethermind.BeaconChain.Test.P2P;

public class PeerRequestBudgetTests
{
    private const long Window = 60;

    [TestCase(new long[] { 1, 1, 1, 1 }, new long[] { 0, 0, 0, 0 }, new long[] { 0, 0, 0, 60 }, TestName = "A request past the limit waits for the oldest to leave the window")]
    [TestCase(new long[] { 2, 2, 1 }, new long[] { 0, 10, 10 }, new long[] { 0, 60, 60 }, TestName = "Cost is counted, not requests")]
    [TestCase(new long[] { 5, 1 }, new long[] { 0, 0 }, new long[] { 0, 60 }, TestName = "A cost above the limit is charged as the whole limit")]
    [TestCase(new long[] { 3, 1 }, new long[] { 0, 100 }, new long[] { 0, 100 }, TestName = "Requests past the window are forgotten")]
    [TestCase(new long[] { 3, 3, 1 }, new long[] { 0, 0, 70 }, new long[] { 0, 60, 120 }, TestName = "Grants stay in order and every window stays within the limit")]
    public void Grants_keep_every_window_within_the_limit(long[] costs, long[] earliest, long[] expected)
    {
        PeerRequestBudget budget = new(3, TimeSpan.FromTicks(Window));

        Assert.That(costs.Select((cost, i) => budget.Reserve(cost, earliest[i])), Is.EqualTo(expected));
    }
}
