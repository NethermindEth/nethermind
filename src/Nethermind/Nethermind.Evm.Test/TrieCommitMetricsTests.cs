// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Threading;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

[TestFixture]
[NonParallelizable]
public class TrieCommitMetricsTests
{
    private bool _wasProcessingThread;

    [SetUp]
    public void SetUp()
    {
        _wasProcessingThread = ProcessingThread.IsBlockProcessingThread;
        ProcessingThread.IsBlockProcessingThread = true;
        TrieCommitMetrics.BeginWindow();
    }

    [TearDown]
    public void TearDown() => ProcessingThread.IsBlockProcessingThread = _wasProcessingThread;

    [TestCase(TrieCommitMetrics.HintSource.ReplayedMempool, 3, 0, 0)]
    [TestCase(TrieCommitMetrics.HintSource.ReplayedBlock, 0, 3, 0)]
    [TestCase(TrieCommitMetrics.HintSource.Executed, 0, 0, 3)]
    public void Late_hints_of_a_transaction_count_for_how_it_ran(TrieCommitMetrics.HintSource source, long mempool, long block, long executed)
    {
        TrieCommitMetrics.Counters start = TrieCommitMetrics.Read();
        TrieCommitMetrics.IncrementLateAccountHint();
        long mark = TrieCommitMetrics.MarkTransactionStart();
        TrieCommitMetrics.IncrementLateAccountHint();
        TrieCommitMetrics.IncrementLateSlotHint();
        TrieCommitMetrics.IncrementLateSlotHint();
        TrieCommitMetrics.AddTransactionLateHints(mark, source);
        TrieCommitMetrics.Counters delta = TrieCommitMetrics.Read().Since(in start);

        Assert.That((delta.LateAccountHints, delta.LateSlotHints, delta.LateReplayedMempool, delta.LateReplayedBlock, delta.LateExecuted),
            Is.EqualTo((2L, 2L, mempool, block, executed)));
    }

    // One hint before the first transaction, n in the n-th (so a tail off by one transaction differs), two after the last.
    [TestCase(0, false, 3, TestName = "Tail without transactions has every late hint of the window")]
    [TestCase(3, false, 1 + 2 + 3 + 2, TestName = "Tail of fewer than 16 transactions starts at the first")]
    [TestCase(16, false, 136 + 2, TestName = "Tail of 16 transactions starts at the first")]
    [TestCase(17, false, 136 - 1 + 17 + 2, TestName = "Tail of 17 transactions starts at the second, as the ring wraps")]
    [TestCase(20, false, 210 - 10 + 2, TestName = "Tail of 20 transactions starts at the 16th-last")]
    [TestCase(20, true, 210 - 10 + 2, TestName = "Tail of 20 nested transactions starts at the 16th-last")]
    public void Tail_counts_the_late_hints_since_the_start_of_the_16th_last_transaction(int transactions, bool nested, long expected)
    {
        TrieCommitMetrics.IncrementLateAccountHint();
        for (int i = 0; i < transactions; i++)
        {
            long mark = TrieCommitMetrics.MarkTransactionStart();
            long inner = nested ? TrieCommitMetrics.MarkTransactionStart() : 0;
            for (int hint = 0; hint <= i; hint++) TrieCommitMetrics.IncrementLateSlotHint();
            if (nested) TrieCommitMetrics.AddTransactionLateHints(inner, TrieCommitMetrics.HintSource.Executed);
            TrieCommitMetrics.AddTransactionLateHints(mark, TrieCommitMetrics.HintSource.Executed);
        }

        TrieCommitMetrics.IncrementLateAccountHint();
        TrieCommitMetrics.IncrementLateAccountHint();

        Assert.That(TrieCommitMetrics.Read().LateTail, Is.EqualTo(expected));
    }

    // An adapter that wraps another one runs the transaction inside its own: each hint counts once, for the inner run.
    [Test]
    public void Nested_transactions_count_each_late_hint_once()
    {
        TrieCommitMetrics.Counters start = TrieCommitMetrics.Read();
        long outer = TrieCommitMetrics.MarkTransactionStart();
        TrieCommitMetrics.IncrementLateAccountHint();
        long inner = TrieCommitMetrics.MarkTransactionStart();
        TrieCommitMetrics.IncrementLateSlotHint();
        TrieCommitMetrics.IncrementLateSlotHint();
        TrieCommitMetrics.AddTransactionLateHints(inner, TrieCommitMetrics.HintSource.ReplayedBlock);
        TrieCommitMetrics.IncrementLateAccountHint();
        TrieCommitMetrics.AddTransactionLateHints(outer, TrieCommitMetrics.HintSource.Executed);
        TrieCommitMetrics.Counters delta = TrieCommitMetrics.Read().Since(in start);

        Assert.That((delta.LateReplayedBlock, delta.LateExecuted, delta.LateTail), Is.EqualTo((2L, 2L, 4L)), "one transaction, so the tail starts at it");
    }

    [Test]
    public void Late_hints_of_another_thread_do_not_count_for_the_transaction()
    {
        using StepThread other = new();
        TrieCommitMetrics.Counters start = TrieCommitMetrics.Read();
        long mark = TrieCommitMetrics.MarkTransactionStart();
        other.Run(TrieCommitMetrics.IncrementLateAccountHint);
        TrieCommitMetrics.IncrementLateSlotHint();
        TrieCommitMetrics.AddTransactionLateHints(mark, TrieCommitMetrics.HintSource.Executed);
        TrieCommitMetrics.Counters delta = TrieCommitMetrics.Read().Since(in start);

        Assert.That((delta.LateAccountHints, delta.LateSlotHints, delta.LateExecuted), Is.EqualTo((1L, 1L, 1L)));
    }

    // A block rejected by an exception leaves its transaction open; the next window starts clean.
    [Test]
    public void A_window_forgets_a_transaction_that_did_not_end()
    {
        TrieCommitMetrics.MarkTransactionStart();
        TrieCommitMetrics.IncrementLateAccountHint();
        TrieCommitMetrics.BeginWindow();
        TrieCommitMetrics.Counters start = TrieCommitMetrics.Read();
        TrieCommitMetrics.IncrementLateAccountHint();
        long mark = TrieCommitMetrics.MarkTransactionStart();
        TrieCommitMetrics.IncrementLateSlotHint();
        TrieCommitMetrics.AddTransactionLateHints(mark, TrieCommitMetrics.HintSource.Executed);
        TrieCommitMetrics.Counters delta = TrieCommitMetrics.Read().Since(in start);

        Assert.That((delta.LateExecuted, delta.LateTail), Is.EqualTo((1L, 1L)));
    }

    [Test]
    public void Hints_off_the_block_processing_thread_are_not_late()
    {
        TrieCommitMetrics.Counters start = TrieCommitMetrics.Read();
        ProcessingThread.IsBlockProcessingThread = false;
        TrieCommitMetrics.IncrementLateAccountHint();
        TrieCommitMetrics.IncrementLateSlotHint();
        TrieCommitMetrics.Counters delta = TrieCommitMetrics.Read().Since(in start);

        Assert.That((delta.LateAccountHints, delta.LateSlotHints, delta.LateTail), Is.EqualTo((0L, 0L, 0L)));
    }

    // A transaction of another processor's thread straddles this window's start: its hint is before the start, its
    // attribution after it.
    [Test]
    public void Source_split_never_exceeds_the_late_hints_of_the_window()
    {
        using StepThread window = new();
        using StepThread other = new();
        long mark = other.Run(static () =>
        {
            long started = TrieCommitMetrics.MarkTransactionStart();
            TrieCommitMetrics.IncrementLateAccountHint();
            return started;
        });
        TrieCommitMetrics.Counters start = window.Run(OpenWindow);
        other.Run(() => TrieCommitMetrics.AddTransactionLateHints(mark, TrieCommitMetrics.HintSource.Executed));
        TrieCommitMetrics.Counters delta = window.Run(() => TrieCommitMetrics.Read().Since(in start));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(delta.LateReplayedMempool + delta.LateReplayedBlock + delta.LateExecuted,
                Is.LessThanOrEqualTo(delta.LateAccountHints + delta.LateSlotHints));
            Assert.That((delta.LateAccountHints, delta.LateSlotHints, delta.LateExecuted, delta.LateTail), Is.EqualTo((0L, 0L, 0L, 0L)));
        }
    }

    [Test]
    public void Window_and_marks_of_another_processor_stay_out_of_the_window()
    {
        using StepThread window = new();
        using StepThread other = new();
        TrieCommitMetrics.Counters start = window.Run(OpenWindow);
        window.Run(static () => Transaction(TrieCommitMetrics.HintSource.Executed, accounts: 1, slots: 0));
        other.Run(static () =>
        {
            OpenWindow();
            Transaction(TrieCommitMetrics.HintSource.ReplayedBlock, accounts: 0, slots: 1);
        });
        TrieCommitMetrics.Counters delta = window.Run(() => TrieCommitMetrics.Read().Since(in start));

        // The totals are process-wide, so the tail since this window's transaction has the other thread's hint too.
        Assert.That((delta.LateAccountHints, delta.LateSlotHints, delta.LateReplayedMempool, delta.LateReplayedBlock, delta.LateExecuted, delta.LateTail),
            Is.EqualTo((1L, 1L, 0L, 0L, 1L, 2L)));
    }

    [Test]
    public void Window_without_marks_keeps_its_start_when_another_window_opens()
    {
        using StepThread window = new();
        using StepThread other = new();
        TrieCommitMetrics.Counters start = window.Run(OpenWindow);
        window.Run(TrieCommitMetrics.IncrementLateAccountHint);
        other.Run(static () =>
        {
            OpenWindow();
            TrieCommitMetrics.IncrementLateSlotHint();
        });
        TrieCommitMetrics.Counters delta = window.Run(() => TrieCommitMetrics.Read().Since(in start));

        Assert.That((delta.LateAccountHints, delta.LateSlotHints, delta.LateTail), Is.EqualTo((1L, 1L, 2L)));
    }

    // The window's ring is full, so a mark that reached it would move the tail's start to the window's second transaction.
    [Test]
    public void Marks_of_a_thread_without_a_window_do_not_reach_another_window()
    {
        using StepThread window = new();
        using StepThread other = new();
        TrieCommitMetrics.Counters start = window.Run(OpenWindow);
        window.Run(static () =>
        {
            Transaction(TrieCommitMetrics.HintSource.Executed, accounts: 1, slots: 0);
            for (int i = 1; i < TrieCommitMetrics.TailTransactions; i++) Transaction(TrieCommitMetrics.HintSource.Executed, accounts: 0, slots: 0);
        });
        other.Run(static () => Transaction(TrieCommitMetrics.HintSource.ReplayedMempool, accounts: 0, slots: 1));
        TrieCommitMetrics.Counters delta = window.Run(() => TrieCommitMetrics.Read().Since(in start));

        Assert.That((delta.LateAccountHints, delta.LateSlotHints, delta.LateReplayedMempool, delta.LateExecuted, delta.LateTail),
            Is.EqualTo((1L, 1L, 0L, 1L, 2L)));
    }

    // Loads on the window's thread and on another flagged thread count in the main-thread time, loads on an unflagged thread
    // only in their kind's time; totals from before the window stay out of it.
    [Test]
    public void Load_times_count_by_kind_and_thread_and_the_main_thread_time_stays_within_their_sum()
    {
        using StepThread window = new();
        using StepThread other = new();
        using StepThread helper = new();
        window.Run(static () => TrieCommitMetrics.AddSyncLoad(storage: false, 5));
        helper.Run(static () => Unflagged(static () => TrieCommitMetrics.AddSyncLoad(storage: true, 9)));
        TrieCommitMetrics.Counters start = window.Run(OpenWindow);

        (long, long, long, long, long)[] steps =
        [
            Step(window, static () => TrieCommitMetrics.AddSyncLoad(storage: false, 11)),
            Step(other, static () => TrieCommitMetrics.AddSyncLoad(storage: true, 47)),
            Step(helper, static () => Unflagged(static () => TrieCommitMetrics.AddSyncLoad(storage: false, 23))),
            Step(helper, static () => Unflagged(static () => TrieCommitMetrics.AddSyncLoad(storage: true, 97))),
        ];
        TrieCommitMetrics.Counters next = window.Run(OpenWindow);
        TrieCommitMetrics.Counters empty = window.Run(() => TrieCommitMetrics.Read().Since(in next));

        using (Assert.EnterMultipleScope())
        {
            // (state loads, state ticks, storage loads, storage ticks, main-thread ticks) after each step.
            Assert.That(steps, Is.EqualTo(new[] { (1L, 11L, 0L, 0L, 11L), (1L, 11L, 1L, 47L, 58L), (2L, 34L, 1L, 47L, 58L), (2L, 34L, 2L, 144L, 58L) }));
            Assert.That((empty.StateLoads, empty.StateLoadTicks, empty.StorageLoads, empty.StorageLoadTicks, empty.MainThreadLoadTicks),
                Is.EqualTo((0L, 0L, 0L, 0L, 0L)), "a new window");
        }

        (long, long, long, long, long) Step(StepThread thread, Action load)
        {
            thread.Run(load);
            TrieCommitMetrics.Counters delta = window.Run(() => TrieCommitMetrics.Read().Since(in start));
            Assert.That(delta.MainThreadLoadTicks, Is.LessThanOrEqualTo(delta.StateLoadTicks + delta.StorageLoadTicks));
            return (delta.StateLoads, delta.StateLoadTicks, delta.StorageLoads, delta.StorageLoadTicks, delta.MainThreadLoadTicks);
        }
    }

    // As the slow-block capture opens its window.
    private static TrieCommitMetrics.Counters OpenWindow() => TrieCommitMetrics.BeginWindow();

    private static void Unflagged(Action action)
    {
        bool wasProcessingThread = ProcessingThread.IsBlockProcessingThread;
        ProcessingThread.IsBlockProcessingThread = false;
        try
        {
            action();
        }
        finally
        {
            ProcessingThread.IsBlockProcessingThread = wasProcessingThread;
        }
    }

    private static void Transaction(TrieCommitMetrics.HintSource source, int accounts, int slots)
    {
        long mark = TrieCommitMetrics.MarkTransactionStart();
        for (int i = 0; i < accounts; i++) TrieCommitMetrics.IncrementLateAccountHint();
        for (int i = 0; i < slots; i++) TrieCommitMetrics.IncrementLateSlotHint();
        TrieCommitMetrics.AddTransactionLateHints(mark, source);
    }

    /// <summary>
    /// A new thread flagged as block processing, running each step when asked and waiting for it, so the steps of two such
    /// threads interleave in the order the test gives.
    /// </summary>
    private sealed class StepThread : IDisposable
    {
        private readonly BlockingCollection<Action> _steps = [];
        private readonly Thread _thread;

        public StepThread()
        {
            _thread = new Thread(() =>
            {
                ProcessingThread.IsBlockProcessingThread = true;
                foreach (Action step in _steps.GetConsumingEnumerable()) step();
            });
            _thread.IsBackground = true;
            _thread.Start();
        }

        public void Run(Action step) => Run<bool>(() =>
        {
            step();
            return true;
        });

        public T Run<T>(Func<T> step)
        {
            TaskCompletionSource<T> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _steps.Add(() =>
            {
                try
                {
                    done.SetResult(step());
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
            });
            return done.Task.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            _steps.CompleteAdding();
            _thread.Join();
            _steps.Dispose();
        }
    }
}
