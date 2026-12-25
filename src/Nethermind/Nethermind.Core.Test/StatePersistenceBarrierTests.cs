// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Autofac;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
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
    public void FlushDeferred_makes_contract_code_durable()
    {
        TestMemDb codeDb = new();
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddKeyedSingleton<IDb>(DbNames.Code, codeDb)
            .Build();

        container.Resolve<IStatePersistenceBarrier>().FlushDeferred();

        Assert.That(codeDb.FlushCount, Is.EqualTo(1));
    }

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
    public void FlushDeferred_throws_what_a_failed_flush_threw([Values] bool parallel)
    {
        StatePersistenceBarrier barrier = new();
        if (parallel) barrier.RegisterFlush(static () => { });
        barrier.RegisterFlush(static () => throw new InvalidOperationException("fsync failed"));

        Assert.That(() => barrier.FlushDeferred(), Throws.InvalidOperationException.With.Message.EqualTo("fsync failed"));
    }

    [Test]
    public void Body_flush_waits_for_both_header_databases_even_when_registered_first([Values] bool failHeader)
    {
        StatePersistenceBarrier barrier = new();
        int headers = 0;
        int? headersAtBodyFlush = null;
        barrier.RegisterBlockBodyFlush(() => headersAtBodyFlush = Volatile.Read(ref headers));
        barrier.RegisterFlush(() =>
        {
            if (failHeader) throw new InvalidOperationException();
            Interlocked.Increment(ref headers);
        });
        barrier.RegisterFlush(() => Interlocked.Increment(ref headers));

        if (failHeader)
        {
            Assert.That(barrier.FlushDeferred, Throws.InvalidOperationException);
            Assert.That(headersAtBodyFlush, Is.Null);
        }
        else
        {
            barrier.FlushDeferred();
            Assert.That(headersAtBodyFlush, Is.EqualTo(2));
        }
    }

    [Test]
    public void FlushDeferred_drains_before_any_flush([Range(0, 5)] int flushCount)
    {
        StatePersistenceBarrier barrier = new();
        int drains = 0;
        int[] calls = new int[flushCount];
        barrier.RegisterDrain(() => drains++);
        barrier.RegisterDrain(() => drains++);
        for (int i = 0; i < calls.Length; i++)
        {
            int target = i;
            barrier.RegisterFlush(() => Interlocked.Add(ref calls[target], drains));
        }

        barrier.FlushDeferred();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(drains, Is.EqualTo(2));
            Assert.That(calls, Is.All.EqualTo(2));
        }
    }
}
