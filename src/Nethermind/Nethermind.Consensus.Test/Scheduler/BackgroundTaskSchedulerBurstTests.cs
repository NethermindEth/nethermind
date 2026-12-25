// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Scheduler;
using Nethermind.Logging;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Scheduler;

/// <summary>
/// Regression tests: during block processing, tasks are paused (not executed).
/// After block processing ends, queued tasks should execute normally with no drops.
/// </summary>
public class BackgroundTaskSchedulerBurstTests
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

    [TestCase(256, 5, 64, TestName = "Moderate_sustained_load")]
    [TestCase(512, 3, 200, TestName = "Heavy_receipt_serving_load")]
    [TestCase(2048, 10, 50, TestName = "Rapid_block_cycles")]
    [TestCase(128, 5, 50, TestName = "Small_capacity_mixed_producers")]
    public async Task Queue_should_not_drop_tasks_under_sustained_load(
        int capacity, int cycles, int tasksPerCycle)
    {
        await using BackgroundTaskScheduler scheduler = new(_branchProcessor, _chainHeadInfo, 2, capacity, LimboLogs.Instance);

        int totalDropped = 0;
        int totalScheduled = 0;
        int totalExecuted = 0;

        for (int cycle = 0; cycle < cycles; cycle++)
        {
            // Start block processing — tasks should be paused, not executed
            BlocksProcessingEventArgs branchProcessing = RaiseBlocksProcessing();

            for (int i = 0; i < tasksPerCycle; i++)
            {
                bool accepted = scheduler.TryScheduleTask(default(TestRequest), (_, _) =>
                {
                    Interlocked.Increment(ref totalExecuted);
                    return Task.CompletedTask;
                }, TimeSpan.FromSeconds(5));

                if (accepted)
                    Interlocked.Increment(ref totalScheduled);
                else
                    Interlocked.Increment(ref totalDropped);
            }

            // End block processing — paused tasks should now resume and execute
            RaiseBranchProcessingCompleted(branchProcessing);
            await Task.Delay(200);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(totalDropped, Is.EqualTo(0), $"no tasks should be dropped — {totalDropped} of {totalScheduled + totalDropped} were dropped");
            Assert.That(totalScheduled, Is.EqualTo(cycles * tasksPerCycle));
        }

        // After all block processing cycles, new tasks should execute normally
        int postCycleExecuted = 0;
        int postCycleCount = Math.Min(capacity, 100);
        for (int i = 0; i < postCycleCount; i++)
        {
            Assert.That(scheduler.TryScheduleTask(default(TestRequest), (_, _) =>
            {
                Interlocked.Increment(ref postCycleExecuted);
                return Task.CompletedTask;
            }), Is.True, $"post-cycle task {i} should be accepted");
        }

        Assert.That(
            () => Volatile.Read(ref postCycleExecuted),
            Is.EqualTo(postCycleCount).After(5000, 10),
            "all post-cycle tasks should execute after block processing ends");
    }

    private BlocksProcessingEventArgs RaiseBlocksProcessing()
    {
        BlocksProcessingEventArgs args = new([]);
        _branchProcessor.BlocksProcessing += Raise.EventWith(args);
        return args;
    }

    private void RaiseBranchProcessingCompleted(BlocksProcessingEventArgs args) =>
        _branchProcessor.BranchProcessingCompleted += Raise.EventWith(new BranchProcessingCompletedEventArgs(args.Blocks, 0));
}
