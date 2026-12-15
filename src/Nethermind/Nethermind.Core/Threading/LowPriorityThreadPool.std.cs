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
internal sealed partial class LowPriorityThreadPool : IDisposable
{
    private const int PrioProcess = 0;

    private readonly BlockingCollection<IThreadPoolWorkItem> _work = [];
    private readonly Action<IThreadPoolWorkItem> _queue;
    private readonly int _nice;
    private readonly ILogger _logger;

    private LowPriorityThreadPool(string name, int threadCount, int nice, ILogger logger)
    {
        _nice = nice;
        _logger = logger;
        _queue = Queue;
        try
        {
            for (int i = 0; i < threadCount; i++)
                new Thread(Run) { IsBackground = true, Name = name }.Start();
        }
        catch
        {
            // No caller owns the pool yet, so release the threads that already started.
            _work.CompleteAdding();
            throw;
        }
    }

    /// <summary>Starts the threads, or returns <c>null</c> when <paramref name="nice"/> is not positive.</summary>
    /// <param name="name">The name of each thread.</param>
    /// <param name="threadCount">How many threads run the work.</param>
    /// <param name="nice">The Linux nice value of the threads; the kernel caps it at 19.</param>
    /// <param name="logger">Reports a thread that could not lower its priority.</param>
    public static LowPriorityThreadPool? Create(string name, int threadCount, int nice, ILogger logger)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(threadCount, 1);
        return nice > 0 ? new(name, threadCount, nice, logger) : null;
    }

    /// <summary>Runs <paramref name="work"/> on one of the threads.</summary>
    /// <remarks>After <see cref="Dispose"/>, the work runs on the shared thread pool instead.</remarks>
    public void Queue(IThreadPoolWorkItem work)
    {
        try
        {
            _work.Add(work);
        }
        catch (InvalidOperationException)
        {
            ThreadPool.UnsafeQueueUserWorkItem(work, preferLocal: false);
        }
    }

    /// <summary>Opens a worker scope whose runners, and the runners of the scopes nested in it, run on these threads.</summary>
    /// <remarks>The scope has its own scheduler, so it leaves the worker budget of a scope or group that is already current.</remarks>
    public ParallelUnbalancedWork.WorkerScope BeginWorkerScope(int maxDegreeOfParallelism) =>
        new(new ParallelUnbalancedWork.WorkerScheduler(maxDegreeOfParallelism, _queue));

    /// <summary>Lets the threads end once the queued work is done.</summary>
    public void Dispose() => _work.CompleteAdding();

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
                // On Linux the nice value is per thread, and who = 0 is the calling thread. The value is absolute, so a
                // thread of a process that is already niced above it keeps the process's value instead of raising its priority.
                // getpriority can return -1 as a valid value; the import clears errno before the call, so errno tells them apart.
                int current = getpriority(PrioProcess, 0);
                if (current == -1 && Marshal.GetLastPInvokeError() != 0) current = 0;
                if (current >= _nice || setpriority(PrioProcess, 0, _nice) == 0) return;
                // ThreadPriority does not change the nice value on Linux.
                if (_logger.IsWarn) _logger.Warn($"Could not set nice {_nice} on thread {Thread.CurrentThread.Name} (errno {Marshal.GetLastPInvokeError()}), so it keeps the priority of the process.");
                return;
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

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getpriority(int which, int who);
}
