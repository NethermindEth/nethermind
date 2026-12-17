// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using NUnit.Framework;

namespace Nethermind.Core.Test;

// Regression: on shutdown, TrieStore.Dispose() can invoke a registered flush after its target database was
// already disposed by Autofac - the barrier registration is a runtime callback, not a graph edge Autofac's
// dispose ordering can see. The database already flushed itself on Dispose (see DbOnTheRocks' FlushOnExit),
// so a disposed flush target should not fail the whole shutdown flush.
[Parallelizable(ParallelScope.Self)]
public class StatePersistenceBarrierTests
{
    [Test]
    public void FlushDeferred_does_not_throw_when_a_flush_target_is_already_disposed()
    {
        StatePersistenceBarrier barrier = new();
        bool laterFlushRan = false;

        barrier.RegisterFlush(() => throw new ObjectDisposedException("SomeDb"));
        barrier.RegisterFlush(() => laterFlushRan = true);

        Assert.That(() => barrier.FlushDeferred(), Throws.Nothing);
        Assert.That(laterFlushRan, Is.True, "a flush registered after a disposed target must still run");
    }

    [Test]
    public void FlushDeferred_runs_the_flushes_side_by_side()
    {
        StatePersistenceBarrier barrier = new();
        using Barrier bothRunning = new(2);
        bool[] metTheOther = new bool[2];
        barrier.RegisterFlush(() => metTheOther[0] = bothRunning.SignalAndWait(TimeSpan.FromSeconds(10)));
        barrier.RegisterFlush(() => metTheOther[1] = bothRunning.SignalAndWait(TimeSpan.FromSeconds(10)));

        barrier.FlushDeferred();

        Assert.That(metTheOther, Is.All.True);
    }

    [Test]
    public void FlushDeferred_throws_what_a_failed_flush_threw([Values] bool parallel)
    {
        StatePersistenceBarrier barrier = new();
        if (parallel) barrier.RegisterFlush(static () => { });
        barrier.RegisterFlush(static () => throw new InvalidOperationException("fsync failed"));

        Assert.That(() => barrier.FlushDeferred(), Throws.InvalidOperationException.With.Message.EqualTo("fsync failed"));
    }

    [Test]
    public void FlushDeferred_drains_before_any_flush([Range(0, 1)] int flushCount)
    {
        StatePersistenceBarrier barrier = new();
        int calls = 0;
        barrier.RegisterDrain(() => calls = 1);
        if (flushCount == 1) barrier.RegisterFlush(() => calls++);

        barrier.FlushDeferred();

        Assert.That(calls, Is.EqualTo(1 + flushCount));
    }
}
