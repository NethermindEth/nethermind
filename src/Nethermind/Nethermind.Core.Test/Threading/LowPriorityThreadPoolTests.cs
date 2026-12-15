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
        using LowPriorityThreadPool pool = CreatePool(2)!;
        ConcurrentBag<string?> threadNames = [];
        using Barrier allThreads = new(3);

        using (pool.BeginWorkerScope(3))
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
    public async Task Runs_work_queued_after_dispose_on_the_thread_pool()
    {
        LowPriorityThreadPool pool = CreatePool(1)!;
        pool.Dispose();
        TaskCompletionSource<string?> threadName = new(TaskCreationOptions.RunContinuationsAsynchronously);

        pool.Queue(new WorkItem(() => threadName.SetResult(Thread.CurrentThread.Name)));

        Assert.That(await threadName.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.Not.EqualTo(ThreadName));
    }

    [Test, Platform("Linux")]
    public async Task Sets_the_nice_value_of_its_threads()
    {
        // The threads inherit the nice value of this thread and keep it when it is higher.
        int own = Nice(System.IO.File.ReadAllText("/proc/thread-self/stat"));
        using LowPriorityThreadPool pool = CreatePool(1)!;
        TaskCompletionSource<string> stat = new(TaskCreationOptions.RunContinuationsAsynchronously);

        pool.Queue(new WorkItem(() => stat.SetResult(System.IO.File.ReadAllText("/proc/thread-self/stat"))));

        Assert.That(Nice(await stat.Task.WaitAsync(TimeSpan.FromSeconds(10))), Is.EqualTo(Math.Max(5, own)));

        // The nice value is field 19; the split starts at field 3, after the command name.
        static int Nice(string stat) => int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[16]);
    }

    [Test]
    public void Creates_no_threads_without_a_positive_nice([Values(0, -1)] int nice) =>
        Assert.That(CreatePool(1, nice), Is.Null);

    private static LowPriorityThreadPool? CreatePool(int threadCount, int nice = 5) =>
        LowPriorityThreadPool.Create(ThreadName, threadCount, nice, LimboLogs.Instance.GetClassLogger<LowPriorityThreadPoolTests>());

    private sealed class WorkItem(Action action) : IThreadPoolWorkItem
    {
        public void Execute() => action();
    }
}
