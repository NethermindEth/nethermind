// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Threading;
using NUnit.Framework;

namespace Nethermind.Core.Test.Threading;

[Parallelizable(ParallelScope.All)]
public class StripedLongTests
{
    [Test]
    public void Sum_is_exact_under_concurrent_mixed_adds()
    {
        StripedLong counter = new();
        const int threads = 8;
        const int iterations = 100_000;

        Parallel.For(0, threads, _ =>
        {
            for (int i = 0; i < iterations; i++)
            {
                counter.Increment();
                counter.Add(3);
                counter.Add(-2);
            }
        });

        Assert.That(counter.Sum, Is.EqualTo((long)threads * iterations * 2));
    }

    [Test]
    public void Sum_preserves_counts_after_threads_exit()
    {
        StripedLong counter = new();
        const int threadCount = 8;
        const int iterations = 10_000;
        Thread[] threads = new Thread[threadCount];

        for (int i = 0; i < threadCount; i++)
        {
            threads[i] = new Thread(() =>
            {
                for (int j = 0; j < iterations; j++)
                {
                    counter.Increment();
                }
            });
            threads[i].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.That(counter.Sum, Is.EqualTo((long)threadCount * iterations));
    }

    [Test]
    public void Many_counters_grow_and_recycle_slots_cleanly()
    {
        const int count = 128;
        StripedLong[] counters = new StripedLong[count];
        for (int i = 0; i < count; i++)
        {
            counters[i] = new StripedLong();
            counters[i].Add(i + 1);
        }

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < count; i++)
            {
                Assert.That(counters[i].Sum, Is.EqualTo(i + 1));
            }
        }

        // Release references, force finalization so slots recycle, then verify new instances start at zero.
        Array.Clear(counters);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        StripedLong fresh = new();
        Assert.That(fresh.Sum, Is.Zero);
        fresh.Add(42);
        Assert.That(fresh.Sum, Is.EqualTo(42));
    }

    [Test]
    public void Negative_totals_are_representable()
    {
        StripedLong counter = new();
        counter.Add(-5);
        counter.Increment();
        Assert.That(counter.Sum, Is.EqualTo(-4));
    }

    [Test]
    public void New_counter_sums_to_zero() => Assert.That(new StripedLong().Sum, Is.Zero);
}
