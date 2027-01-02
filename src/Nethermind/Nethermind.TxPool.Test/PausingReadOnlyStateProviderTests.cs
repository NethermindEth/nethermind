// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

// Saturates the process-wide thread pool, so it must not run alongside other tests.
[TestFixture, NonParallelizable]
public class PausingReadOnlyStateProviderTests
{
    private const int QueuedBlockers = 1000;

    [Test]
    public void Read_pauses_and_resumes_while_the_thread_pool_is_saturated()
    {
        using ManualResetEventSlim release = new();
        using CountdownEvent finished = new(QueuedBlockers);
        using PausingReadOnlyStateProvider pausing = new(new TestReadOnlyStateProvider());
        try
        {
            for (int i = 0; i < QueuedBlockers; i++)
            {
                ThreadPool.UnsafeQueueUserWorkItem(_ =>
                {
                    release.Wait();
                    finished.Signal();
                }, null);
            }

            Task<bool> reader = pausing.StartPausedRead(TestItem.AddressA, () => pausing.TryGetAccount(TestItem.AddressA, out _));
            Assert.That(pausing.ResumeAndJoin(reader), Is.False);
        }
        finally
        {
            release.Set();
            Assert.That(finished.Wait(TimeSpan.FromMinutes(1)), Is.True, "Queued blockers did not drain.");
        }
    }
}
