// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Logging;

namespace Nethermind.Core.Threading;

/// <summary>Dedicated background threads that run work items below the priority of the rest of the process.</summary>
/// <remarks>
/// On Linux each thread raises its own nice value. An unprivileged process cannot lower it back, so the threads are
/// dedicated instead of borrowed from the thread pool. Elsewhere they run at <see cref="ThreadPriority.BelowNormal"/>.
/// Unlike SCHED_IDLE, a niced thread still gets a share of a busy CPU, so work that a caller joins still ends.
/// </remarks>
internal sealed partial class LowPriorityThreadPool
{
    private const int PrioProcess = 0;
    internal const int MaxNice = 19;

    private readonly BlockingCollection<IThreadPoolWorkItem> _work = [];
    private readonly int _nice;
    private readonly ILogger _logger;

    /// <param name="name">The name of each thread.</param>
    /// <param name="threadCount">How many threads run the work.</param>
    /// <param name="nice">The Linux nice value of the threads, from 1 to <see cref="MaxNice"/>.</param>
    /// <param name="logger">Reports a thread that could not lower its priority.</param>
    public LowPriorityThreadPool(string name, int threadCount, int nice, ILogger logger)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(threadCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(nice, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(nice, MaxNice);
        _nice = nice;
        _logger = logger;
        for (int i = 0; i < threadCount; i++)
            new Thread(Run) { IsBackground = true, Name = name }.Start();
    }

    public void Queue(IThreadPoolWorkItem work) => _work.Add(work);

    private void Run()
    {
        LowerPriority();
        foreach (IThreadPoolWorkItem work in _work.GetConsumingEnumerable()) work.Execute();
    }

    private void LowerPriority()
    {
        // Best effort: an exception here, e.g. from resolving the libc import, would otherwise end the process.
        try
        {
            if (OperatingSystem.IsLinux())
            {
                // On Linux the nice value is per thread, and who = 0 is the calling thread.
                if (setpriority(PrioProcess, 0, _nice) == 0) return;
                if (_logger.IsWarn) _logger.Warn($"Could not set nice {_nice} on thread {Thread.CurrentThread.Name} (errno {Marshal.GetLastPInvokeError()}); lowering its priority instead.");
            }

            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        }
        catch (Exception e)
        {
            if (_logger.IsWarn) _logger.Warn($"Could not lower the priority of thread {Thread.CurrentThread.Name}, so it runs at normal priority: {e.Message}");
        }
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setpriority(int which, int who, int prio);
}
