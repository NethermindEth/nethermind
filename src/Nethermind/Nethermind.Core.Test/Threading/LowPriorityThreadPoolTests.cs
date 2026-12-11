// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Threading;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Core.Test.Threading;

public class LowPriorityThreadPoolTests
{
    private const string ThreadName = "Low priority test";

    [Test]
    public void Runs_the_runners_of_a_worker_scope_on_its_threads()
    {
        LowPriorityThreadPool pool = new(ThreadName, 2, 5, LimboLogs.Instance.GetClassLogger<LowPriorityThreadPoolTests>());
        ConcurrentBag<string?> threadNames = [];
        using Barrier allThreads = new(3);

        using (new ParallelUnbalancedWork.WorkerScope(3, pool.Queue))
        {
            ParallelUnbalancedWork.For(0, 3, new ParallelOptions { MaxDegreeOfParallelism = 3 }, _ =>
            {
                threadNames.Add(Thread.CurrentThread.Name);
                // Each iteration waits for the others, so all three run at once and two are on the pool.
                allThreads.SignalAndWait(TimeSpan.FromSeconds(10));
            });
        }

        Assert.That(threadNames, Has.Exactly(2).EqualTo(ThreadName));
    }

    [Test]
    public void Rejects_a_nice_value_outside_the_range([Values(0, 20)] int nice) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = new LowPriorityThreadPool(ThreadName, 1, nice, LimboLogs.Instance.GetClassLogger<LowPriorityThreadPoolTests>()));
}
