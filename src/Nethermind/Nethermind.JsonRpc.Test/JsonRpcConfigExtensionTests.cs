// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test;

[NonParallelizable]
public class JsonRpcConfigExtensionTests
{
    [Test]
    public void Rented_timeout_returns_to_pool_unless_cancelled([Values] bool cancelled)
    {
        JsonRpcConfig config = new();
        TimeoutTestHelper.TrackingCancellationTokenSource timeout = TimeoutTestHelper.RentTrackingTimeoutSourceForNextRequest();
        try
        {
            using (RentedTimeout rented = config.RentTimeout())
            {
                Assert.That(rented.Token, Is.EqualTo(timeout.Token));
                if (cancelled) timeout.Cancel();
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(timeout.DisposeCount, Is.EqualTo(cancelled ? 1 : 0));
                Assert.That(TimeoutTestHelper.WasReturned(timeout), Is.EqualTo(!cancelled));
                Assert.That(timeout.IsCancellationRequested, Is.EqualTo(cancelled));
            }
        }
        finally
        {
            TimeoutTestHelper.DisposeIfNotAlreadyObserved(timeout);
        }

        Assert.That(timeout.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public void Pooled_timeout_is_armed_with_the_configured_timeout()
    {
        Assume.That(Debugger.IsAttached, Is.False, "a debugger gets an unarmed timeout source");
        JsonRpcConfigExtension.ReturnTimeoutCancellationToken(new JsonRpcConfig { Timeout = 60_000 }.BuildTimeoutCancellationToken());
        using CancellationTokenSource rented = new JsonRpcConfig { Timeout = 0 }.BuildTimeoutCancellationToken();
        Assert.That(rented.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)), Is.True);
    }

    [Test]
    public void Pooled_timeout_cancels_at_the_deadline_and_is_not_pooled_again()
    {
        Assume.That(Debugger.IsAttached, Is.False, "a debugger gets an unarmed timeout source");
        const int Timeout = 200;
        long started = Stopwatch.GetTimestamp();
        CancellationTokenSource rented = new JsonRpcConfig { Timeout = Timeout }.BuildTimeoutCancellationToken();
        CancellationToken token = rented.Token;
        bool cancelledAtRent = token.IsCancellationRequested;
        bool cancelled = token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
        JsonRpcConfigExtension.ReturnTimeoutCancellationToken(rented);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancelledAtRent, Is.False);
            Assert.That(cancelled, Is.True);
            // The deadline clock ticks at about 16 ms on Windows, so the timer may fire that much early.
            Assert.That(elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(Timeout - 20)));
            Assert.That(IsDisposed(token), Is.True);
        }
    }

    [Test]
    public void Pooled_timeout_cancelled_by_its_renter_is_not_pooled_again()
    {
        Assume.That(Debugger.IsAttached, Is.False, "a debugger gets an unarmed timeout source");
        CancellationTokenSource rented = new JsonRpcConfig { Timeout = 60_000 }.BuildTimeoutCancellationToken();
        CancellationToken token = rented.Token;
        rented.Cancel();
        JsonRpcConfigExtension.ReturnTimeoutCancellationToken(rented);

        Assert.That(IsDisposed(token), Is.True);
    }

    [Test]
    public void Reused_source_cancels_at_the_deadline_of_a_later_lease()
    {
        Assume.That(Debugger.IsAttached, Is.False, "a debugger gets an unarmed timeout source");
        JsonRpcConfig longTimeout = new() { Timeout = 60_000 };
        // More than the pool holds, so the next rent creates a source and the rent after its return reuses it.
        CancellationTokenSource[] drained = new CancellationTokenSource[100];
        for (int i = 0; i < drained.Length; i++)
        {
            drained[i] = longTimeout.BuildTimeoutCancellationToken();
        }

        try
        {
            CancellationTokenSource first = new JsonRpcConfig { Timeout = 20 }.BuildTimeoutCancellationToken();
            JsonRpcConfigExtension.ReturnTimeoutCancellationToken(first);

            // The timer stays armed for the first lease, so only its re-arm can cancel this one.
            CancellationTokenSource second = new JsonRpcConfig { Timeout = 300 }.BuildTimeoutCancellationToken();
            bool cancelledEarly = second.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(100));
            bool cancelled = second.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(3));
            JsonRpcConfigExtension.ReturnTimeoutCancellationToken(second);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(second, Is.SameAs(first));
                Assert.That(cancelledEarly, Is.False);
                Assert.That(cancelled, Is.True);
            }
        }
        finally
        {
            foreach (CancellationTokenSource cts in drained)
            {
                JsonRpcConfigExtension.ReturnTimeoutCancellationToken(cts);
            }
        }
    }

    [Test]
    public void Timeout_of_an_early_returned_lease_does_not_reach_later_leases()
    {
        Assume.That(Debugger.IsAttached, Is.False, "a debugger gets an unarmed timeout source");
        JsonRpcConfig shortTimeout = new() { Timeout = 20 };
        for (int i = 0; i < 100; i++)
        {
            JsonRpcConfigExtension.ReturnTimeoutCancellationToken(shortTimeout.BuildTimeoutCancellationToken());
        }

        CancellationTokenSource[] rented = new CancellationTokenSource[8];
        JsonRpcConfig longTimeout = new() { Timeout = 60_000 };
        for (int i = 0; i < rented.Length; i++)
        {
            rented[i] = longTimeout.BuildTimeoutCancellationToken();
        }

        Thread.Sleep(200);

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < rented.Length; i++)
            {
                Assert.That(rented[i].IsCancellationRequested, Is.False);
                JsonRpcConfigExtension.ReturnTimeoutCancellationToken(rented[i]);
            }
        }
    }

    [Test]
    public async Task Concurrent_leases_cancel_only_on_their_own_deadline()
    {
        Assume.That(Debugger.IsAttached, Is.False, "a debugger gets an unarmed timeout source");
        JsonRpcConfig shortTimeout = new() { Timeout = 1 };
        JsonRpcConfig longTimeout = new() { Timeout = 60_000 };
        int strayCancels = 0;
        int missedCancels = 0;

        // Dedicated threads, so the timer callbacks that end the blocking waits do not compete with them for pool threads.
        Task[] workers = new Task[Environment.ProcessorCount];
        for (int w = 0; w < workers.Length; w++)
        {
            workers[w] = Task.Factory.StartNew(RunLeases, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(strayCancels, Is.Zero, "a lease saw the cancel of an earlier lease");
            Assert.That(missedCancels, Is.Zero, "a lease past its deadline was not cancelled");
        }

        void RunLeases()
        {
            for (int i = 0; i < 2_000; i++)
            {
                if (i % 50 == 0)
                {
                    CancellationTokenSource expiring = shortTimeout.BuildTimeoutCancellationToken();
                    if (!expiring.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) Interlocked.Increment(ref missedCancels);
                    JsonRpcConfigExtension.ReturnTimeoutCancellationToken(expiring);
                    continue;
                }

                CancellationTokenSource outer = longTimeout.BuildTimeoutCancellationToken();
                CancellationTokenSource inner = longTimeout.BuildTimeoutCancellationToken();
                if (outer.IsCancellationRequested || inner.IsCancellationRequested) Interlocked.Increment(ref strayCancels);
                Thread.SpinWait(100);
                if (outer.IsCancellationRequested || inner.IsCancellationRequested) Interlocked.Increment(ref strayCancels);
                JsonRpcConfigExtension.ReturnTimeoutCancellationToken(inner);
                JsonRpcConfigExtension.ReturnTimeoutCancellationToken(outer);
            }
        }
    }

    private static bool IsDisposed(CancellationToken token)
    {
        try
        {
            _ = token.WaitHandle;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    [TestCase(null, 32, ExpectedResult = 32)]
    [TestCase(null, 64, ExpectedResult = 64)]
    [TestCase(2, 64, ExpectedResult = 2)]
    public int Trace_module_capacity_defaults_to_processor_count(int? configured, int processorCount) =>
        new JsonRpcConfig { TraceModuleConcurrentInstances = configured }.GetTraceModuleConcurrentInstances(processorCount);
}
