// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core.Test;
using Nethermind.Core.Threading;
using Nethermind.Logging;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Scheduler;

internal readonly struct TestRequest : IBackgroundTaskRequest<TestRequest>;

public class BackgroundTaskSchedulerTests
{
    private IBranchProcessor _branchProcessor = null!;
    private IChainHeadInfoProvider _chainHeadInfo = null!;

    [SetUp]
    public void Setup()
    {
        _branchProcessor = Substitute.For<IBranchProcessor>();
        _chainHeadInfo = Substitute.For<IChainHeadInfoProvider>();
        _chainHeadInfo.IsSyncing.Returns(false);
    }

    [Test]
    public async Task Test_task_will_execute([Values(ThreadPriority.AboveNormal, ThreadPriority.Highest, ThreadPriority.Normal)] ThreadPriority priority)
    {
        System.Threading.Tasks.TaskCompletionSource<(ThreadPriority Before, ThreadPriority Boosted, ThreadPriority After)> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 1, 65536, LimboLogs.Instance);

        scheduler.TryScheduleTask(default(TestRequest), (_, token) =>
        {
            Thread thread = Thread.CurrentThread;
            ThreadPriority before = thread.Priority;
            ThreadPriority boosted;
            using (priority switch
            {
                ThreadPriority.AboveNormal => thread.BoostPriority(),
                ThreadPriority.Highest => thread.SetHighestPriority(),
                _ => thread.SetNormalPriority()
            }) boosted = thread.Priority;
            tcs.SetResult((before, boosted, thread.Priority));
            return Task.CompletedTask;
        });

        (ThreadPriority before, ThreadPriority boosted, ThreadPriority after) = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Is.EqualTo(OperatingSystem.IsLinux() ? ThreadPriority.Normal : ThreadPriority.BelowNormal));
            Assert.That(boosted, Is.EqualTo(OperatingSystem.IsLinux() ? before : priority));
            Assert.That(after, Is.EqualTo(before));
        }
    }

    [Test]
    public async Task DisposeAsync_should_complete_when_scheduler_is_idle()
    {
        BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 1, 65536, LimboLogs.Instance);

        await Assert.DoesNotThrowAsync(
            async () => await scheduler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)),
            "DisposeAsync did not complete within timeout - possible deadlock in background task scheduler");
    }

    public enum CancellationCause
    {
        Deadline,
        BlockProcessing,
        Shutdown
    }

    [Test]
    public async Task Completed_request_token_is_not_cancelled_by_later_request([Values] CancellationCause cause)
    {
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 1, 16, LimboLogs.Instance);
        System.Threading.Tasks.TaskCompletionSource<CancellationToken> firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Threading.Tasks.TaskCompletionSource<CancellationToken> secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Threading.Tasks.TaskCompletionSource secondFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Assert.That(scheduler.TryScheduleTask(default(TestRequest), (_, token) =>
        {
            firstStarted.SetResult(token);
            return Task.CompletedTask;
        }), Is.True);
        CancellationToken firstToken = await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(scheduler.TryScheduleTask(default(TestRequest), async (_, token) =>
        {
            secondStarted.SetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            secondFinished.SetResult();
        }, cause == CancellationCause.Deadline ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(30)), Is.True);
        CancellationToken secondToken = await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(secondToken.IsCancellationRequested, Is.False);

        if (cause == CancellationCause.BlockProcessing)
        {
            RaiseBlocksProcessing();
        }
        else if (cause == CancellationCause.Shutdown)
        {
            await scheduler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        await secondFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondToken.IsCancellationRequested, Is.True);
            Assert.That(firstToken.IsCancellationRequested, Is.False);
        }
    }

    [Test]
    public async Task Shutdown_runs_tasks_put_back_during_block_processing_once_with_cancelled_token()
    {
        BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 1, 16, LimboLogs.Instance);
        using ManualResetEventSlim requeued = new();
        using ManualResetEventSlim resumeWorker = new();
        // Hold the worker right after it puts a task back, so shutdown starts while the task is still queued
        // and the worker can no longer take it.
        scheduler.AfterRequeue = () =>
        {
            requeued.Set();
            resumeWorker.Wait(TimeSpan.FromSeconds(5));
        };
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.That(Schedule(scheduler, async (_, token) =>
        {
            firstStarted.SetResult();
            await releaseFirst.Task;
        }), Is.True);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The worker reads the queued tasks after the running one returns, sees block processing and puts them back.
        RaiseBlocksProcessing();
        int runs = 0;
        int cancelledRuns = 0;
        for (int i = 0; i < 3; i++)
        {
            Assert.That(Schedule(scheduler, (_, token) =>
            {
                Interlocked.Increment(ref runs);
                if (token.IsCancellationRequested) Interlocked.Increment(ref cancelledRuns);
                return Task.CompletedTask;
            }), Is.True);
        }
        releaseFirst.SetResult();
        Assert.That(requeued.Wait(TimeSpan.FromSeconds(5)), Is.True, "a task was put back during block processing");

        Task disposal = scheduler.DisposeAsync().AsTask();
        resumeWorker.Set();
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runs, Is.EqualTo(3));
            Assert.That(cancelledRuns, Is.EqualTo(3));
            Assert.That(scheduler.GetStats().Values, Is.All.Zero);
        }
    }

    [Test]
    public async Task Scheduling_after_dispose_does_not_warn_queue_is_full()
    {
        TestLogger testLogger = new() { IsInfo = false };
        BackgroundTaskScheduler scheduler = new(
            _branchProcessor,
            _chainHeadInfo,
            1,
            65536,
            new OneLoggerLogManager(new ILogger(testLogger)));
        await scheduler.DisposeAsync();

        bool scheduled = scheduler.TryScheduleTask(default(TestRequest), static (_, _) => Task.CompletedTask);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scheduled, Is.False, "a disposed scheduler must reject new tasks");
            Assert.That(testLogger.LogList, Has.None.Contains("Background task queue is full"),
                "shutdown rejection must not be reported as queue saturation");
        }
    }

    [Test]
    public async Task Test_task_will_execute_concurrently_when_configured_so()
    {
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 2, 65536, LimboLogs.Instance);

        int counter = 0;

        SemaphoreSlim waitSignal = new(0);
        scheduler.TryScheduleTask(default(TestRequest), async (_, token) =>
        {
            Interlocked.Increment(ref counter);
            await waitSignal.WaitAsync(token);
            Interlocked.Decrement(ref counter);
        });
        scheduler.TryScheduleTask(default(TestRequest), async (_, token) =>
        {
            Interlocked.Increment(ref counter);
            await waitSignal.WaitAsync(token);
            Interlocked.Decrement(ref counter);
        });

        Assert.That(() => counter, Is.EqualTo(2).After(5000, 1));
        waitSignal.Release(2);
    }

    [Test]
    public async Task Test_task_will_cancel_on_block_processing()
    {
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 2, 65536, LimboLogs.Instance);

        bool wasCancelled = false;

        TaskCompletionSource waitSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.TryScheduleTask(default(TestRequest), async (_, token) =>
        {
            waitSignal.TrySetResult();
            try
            {
                await Task.Delay(100000, token);
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
            }
        });

        await waitSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        BlocksProcessingEventArgs branchProcessing = RaiseBlocksProcessing();
        await Task.Delay(10);
        RaiseBranchProcessingCompleted(branchProcessing);
        Assert.That(() => wasCancelled, Is.EqualTo(true).After(10, 1));
    }

    [Test]
    public async Task Test_task_scheduled_during_block_processing_gets_cancelled_token()
    {
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 2, 65536, LimboLogs.Instance);
        BlocksProcessingEventArgs branchProcessing = RaiseBlocksProcessing();

        int cancelledCount = 0;
        CountdownEvent expiredRan = new(5);
        for (int i = 0; i < 5; i++)
        {
            scheduler.TryScheduleTask(default(TestRequest), (_, token) =>
            {
                if (token.IsCancellationRequested)
                    Interlocked.Increment(ref cancelledCount);
                expiredRan.Signal();
                return Task.CompletedTask;
            }, TimeSpan.FromMilliseconds(1));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expiredRan.Wait(TimeSpan.FromSeconds(30)), Is.True, "Expired tasks did not all run within 30s");
            Assert.That(cancelledCount, Is.EqualTo(5));
        }

        RaiseBranchProcessingCompleted(branchProcessing);

        int postBlockCount = 0;
        CountdownEvent postBlockRan = new(3);
        for (int i = 0; i < 3; i++)
        {
            scheduler.TryScheduleTask(default(TestRequest), (_, token) =>
            {
                if (!token.IsCancellationRequested)
                    Interlocked.Increment(ref postBlockCount);
                postBlockRan.Signal();
                return Task.CompletedTask;
            });
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(postBlockRan.Wait(TimeSpan.FromSeconds(30)), Is.True, "Post-block tasks did not all run within 30s");
            Assert.That(postBlockCount, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task Test_task_waits_until_branch_processing_finishes()
    {
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 1, 65536, LimboLogs.Instance);
        BlocksProcessingEventArgs branchProcessing = RaiseBlocksProcessing();

        TaskCompletionSource waitSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.That(scheduler.TryScheduleTask(default(TestRequest), (_, _) =>
        {
            waitSignal.TrySetResult();
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(5)), Is.True);

        _branchProcessor.BlockProcessed += Raise.EventWith(new BlockProcessedEventArgs(null!, null!));
        Assert.That(await Task.WhenAny(waitSignal.Task, Task.Delay(500)), Is.Not.SameAs(waitSignal.Task), "task should remain paused until the whole branch finishes");

        RaiseBranchProcessingCompleted(branchProcessing);
        await waitSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Test_branch_completion_restores_uncancelled_token()
    {
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 1, 65536, LimboLogs.Instance);
        BlocksProcessingEventArgs branchProcessing = RaiseBlocksProcessing();

        RaiseBranchProcessingCompleted(branchProcessing);

        bool wasCancelled = true;
        TaskCompletionSource waitSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.That(scheduler.TryScheduleTask(default(TestRequest), (_, token) =>
        {
            wasCancelled = token.IsCancellationRequested;
            waitSignal.TrySetResult();
            return Task.CompletedTask;
        }), Is.True);

        await waitSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(wasCancelled, Is.False);
    }

    [Test]
    public async Task Test_expired_task_during_block_processing_gets_cancelled_token_and_exits()
    {
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 2, 65536, LimboLogs.Instance);
        BlocksProcessingEventArgs branchProcessing = RaiseBlocksProcessing();

        bool wasCancelled = false;
        TaskCompletionSource waitSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.TryScheduleTask(default(TestRequest), (_, token) =>
        {
            wasCancelled = token.IsCancellationRequested;
            waitSignal.TrySetResult();
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(1));

        await waitSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(wasCancelled, Is.True, "expired task should receive a cancelled token during block processing");

        // After block processing, new tasks execute normally
        RaiseBranchProcessingCompleted(branchProcessing);

        TaskCompletionSource postBlockSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.TryScheduleTask(default(TestRequest), (_, token) =>
        {
            postBlockSignal.TrySetResult();
            return Task.CompletedTask;
        });
        await postBlockSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Test_expired_tasks_drain_during_block_processing_freeing_queue_space()
    {
        int capacity = 16;
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 1, capacity, LimboLogs.Instance);

        // Start block processing — token cancelled
        BlocksProcessingEventArgs branchProcessing = RaiseBlocksProcessing();

        // Fill the queue with tasks that expire in 1ms
        for (int i = 0; i < capacity; i++)
        {
            scheduler.TryScheduleTask(default(TestRequest), (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(1));
        }

        // Expired tasks are drained (run with cancelled token) during block processing, freeing queue space
        await Task.Delay(500);

        // New tasks should be accepted because expired tasks freed up queue space
        for (int i = 0; i < capacity; i++)
        {
            bool accepted = scheduler.TryScheduleTask(default(TestRequest), (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(1));
            Assert.That(accepted, Is.True, $"Task {i} should be accepted after expired tasks freed queue space");
        }

        RaiseBranchProcessingCompleted(branchProcessing);
    }

    [Test]
    public async Task Test_queue_accepts_new_tasks_after_expired_tasks_drain_during_block_processing()
    {
        int capacity = 16;
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 1, capacity, LimboLogs.Instance);

        // Start block processing — signal is reset, token cancelled
        BlocksProcessingEventArgs branchProcessing = RaiseBlocksProcessing();

        // Fill the queue with short-lived tasks
        for (int i = 0; i < capacity; i++)
        {
            Assert.That(scheduler.TryScheduleTask(default(TestRequest), (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(1)), Is.True);
        }

        // Wait for deadlines to pass and expired tasks to be drained with cancelled tokens
        await Task.Delay(500);

        // New tasks should be accepted because expired tasks freed up queue space
        for (int i = 0; i < capacity; i++)
        {
            bool accepted = scheduler.TryScheduleTask(default(TestRequest), (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(1));
            Assert.That(accepted, Is.True, $"Task {i} should be accepted after expired tasks were drained");
        }

        RaiseBranchProcessingCompleted(branchProcessing);
    }

    [Test]
    public async Task Test_high_capacity_queue_survives_repeated_block_processing_cycles()
    {
        int capacity = 1024;
        int concurrency = 2;
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, concurrency, capacity, LimboLogs.Instance);

        int executedCount = 0;

        // --- Phase 1: Fill the queue during block processing — expired tasks drain with cancelled tokens ---
        BlocksProcessingEventArgs phase1BranchProcessing = RaiseBlocksProcessing();

        for (int i = 0; i < capacity; i++)
        {
            bool accepted = scheduler.TryScheduleTask(default(TestRequest), (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(10));
            Assert.That(accepted, Is.True, $"Phase 1: task {i} should be accepted up to capacity");
        }

        // Wait for expired tasks to drain (consumer wakes every 100ms to check for expired tasks)
        await Task.Delay(2000);

        // --- Phase 2: End block processing, verify queue accepts tasks and runs them normally ---
        RaiseBranchProcessingCompleted(phase1BranchProcessing);

        int phase2Count = capacity / 2;
        for (int i = 0; i < phase2Count; i++)
        {
            bool accepted = scheduler.TryScheduleTask(default(TestRequest), (_, _) =>
            {
                Interlocked.Increment(ref executedCount);
                return Task.CompletedTask;
            });
            Assert.That(accepted, Is.True, $"Phase 2: task {i} should be accepted after queue drained");
        }

        Assert.That(
            () => Volatile.Read(ref executedCount),
            Is.EqualTo(phase2Count).After(5000, 10),
            "all phase 2 tasks should execute normally after block processing ends");

        // --- Phase 3: Another block processing cycle ---
        BlocksProcessingEventArgs phase3BranchProcessing = RaiseBlocksProcessing();

        int totalPhase3 = capacity / 2 + capacity / 4;
        for (int i = 0; i < totalPhase3; i++)
        {
            Assert.That(scheduler.TryScheduleTask(default(TestRequest), (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(5)), Is.True, $"Phase 3: task {i} should be accepted");
        }

        // Wait for expired tasks to drain with cancelled tokens
        await Task.Delay(2000);

        // End block processing — verify normal operation with new tasks
        RaiseBranchProcessingCompleted(phase3BranchProcessing);

        int phase3ExecutedCount = 0;
        int longLivedCount = capacity / 4;
        for (int i = 0; i < longLivedCount; i++)
        {
            scheduler.TryScheduleTask(default(TestRequest), (_, token) =>
            {
                if (!token.IsCancellationRequested)
                    Interlocked.Increment(ref phase3ExecutedCount);
                return Task.CompletedTask;
            }, TimeSpan.FromSeconds(30));
        }

        Assert.That(
            () => Volatile.Read(ref phase3ExecutedCount),
            Is.EqualTo(longLivedCount).After(5000, 10),
            "new tasks scheduled after block processing ends should execute normally");

        // --- Phase 4: Verify queue is fully operational with one more fill-and-drain ---
        Interlocked.Exchange(ref executedCount, 0);

        for (int i = 0; i < capacity; i++)
        {
            Assert.That(scheduler.TryScheduleTask(default(TestRequest), (_, _) =>
            {
                Interlocked.Increment(ref executedCount);
                return Task.CompletedTask;
            }), Is.True, $"Phase 4: task {i} should be accepted in fully recovered queue");
        }

        Assert.That(
            () => Volatile.Read(ref executedCount),
            Is.EqualTo(capacity).After(5000, 10),
            "all tasks in the final phase should execute successfully");
    }

    [Test]
    public async Task Stats_are_reported_when_a_task_is_dropped()
    {
        const int capacity = 10;
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 1, capacity, new OneLoggerLogManager(new ILogger(logger)));

        SemaphoreSlim release = new(0);
        await BlockTheOnlyWorker(scheduler, release);

        for (int i = 0; i < capacity; i++)
        {
            Assert.That(Schedule(scheduler, static (_, _) => Task.CompletedTask), Is.True, $"task {i} should fit in the queue");
        }

        Assert.That(Schedule(scheduler, static (_, _) => Task.CompletedTask), Is.False, "the queue is full so the next task is dropped");

        logger.Received()
            .Warn(Arg.Is<string>(static msg =>
                msg.Contains("Background task queue is full")
                && msg.Contains("Capacity: 10")
                && msg.Contains($"dropping task [{nameof(TestRequest)}]")
                && msg.Contains($"Stats: ({nameof(TestRequest)}: {capacity})")));

        release.Release();
    }

    [Test]
    public async Task Stats_track_queue_depth_and_return_to_zero()
    {
        const int queued = 5;
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 1, queued + 1, LimboLogs.Instance);

        SemaphoreSlim release = new(0);
        await BlockTheOnlyWorker(scheduler, release);

        for (int i = 0; i < queued; i++)
        {
            Assert.That(Schedule(scheduler, static (_, _) => Task.CompletedTask), Is.True);
        }

        Assert.That(scheduler.GetStats()[nameof(TestRequest)], Is.EqualTo(queued), "tasks waiting in the queue are counted");

        release.Release();
        Assert.That(() => scheduler.GetStats()[nameof(TestRequest)], Is.EqualTo(0).After(5000, 10),
            "the counter returns to zero once the queue drains");
    }

    /// <summary>
    /// Occupies the scheduler's single worker so that everything scheduled afterwards stays queued,
    /// which makes queue-depth assertions deterministic.
    /// </summary>
    private static async Task BlockTheOnlyWorker(BackgroundTaskScheduler scheduler, SemaphoreSlim release)
    {
        TaskCompletionSource running = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.That(Schedule(scheduler, async (_, token) =>
        {
            running.TrySetResult();
            // Observes the token so disposing the scheduler cannot deadlock on an unreleased semaphore
            await release.WaitAsync(token);
        }), Is.True);

        await running.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static bool Schedule(BackgroundTaskScheduler scheduler, Func<TestRequest, CancellationToken, Task> task) =>
        scheduler.TryScheduleTask<TestRequest>(default, task, TimeSpan.FromMinutes(1));

    private BlocksProcessingEventArgs RaiseBlocksProcessing()
    {
        BlocksProcessingEventArgs args = new([]);
        _branchProcessor.BlocksProcessing += Raise.EventWith(args);
        return args;
    }

    private void RaiseBranchProcessingCompleted(BlocksProcessingEventArgs args) =>
        _branchProcessor.BranchProcessingCompleted += Raise.EventWith(new BranchProcessingCompletedEventArgs(args.Blocks, 0));
}
