// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Synchronization.SnapSync;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.SnapSync;

[TestFixture]
public class SnapRecoveryCoordinatorTests
{
    [Test]
    public void NotifyWork_without_a_waiter_allocates_nothing()
    {
        SnapRecoveryCoordinator coordinator = new(TimeProvider.System);
        coordinator.NotifyWork();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) coordinator.NotifyWork();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.Zero);
    }

    [Test]
    public void ReadinessSignal_completes_on_the_next_notification_only()
    {
        SnapRecoveryCoordinator coordinator = new(TimeProvider.System);
        coordinator.NotifyWork();
        Task first = coordinator.ReadinessSignal;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(coordinator.ReadinessSignal, Is.SameAs(first), "waiters before a notification share it");
            Assert.That(first.IsCompleted, Is.False, "a notification before the wait is not seen");
        }

        coordinator.NotifyWork();
        Task second = coordinator.ReadinessSignal;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.IsCompleted, Is.True);
            Assert.That(second.IsCompleted, Is.False);
        }
    }
}
