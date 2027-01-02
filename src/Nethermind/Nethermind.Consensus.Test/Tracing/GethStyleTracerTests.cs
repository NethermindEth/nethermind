// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Tracing;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.State.OverridableEnv;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Tracing;

public class GethStyleTracerTests
{
    [Test]
    public void Mux_completed_prefix_counts_only_selected_transactions_and_resets([Values] bool collectCompleted, [Values] bool empty)
    {
        List<GethLikeTxTrace> traces = [];
        IBlockTracer<GethLikeTxTrace> child = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        child.BuildResult().Returns(traces);
        child.StartNewTxTrace(Arg.Any<Transaction>()).Returns(NullTxTracer.Instance);
        child.When(t => t.StartNewBlockTrace(Arg.Any<Block>())).Do(_ => traces.Clear());
        GethTraceOptions options = new()
        {
            TxHash = TestItem.KeccakB,
            CollectCompletedTransactions = collectCompleted,
            TracerConfig = JsonSerializer.SerializeToElement(empty ? new Dictionary<string, object>() : new() { ["child"] = new { } })
        };
        using GethLikeBlockMuxTracer mux = new(options, _ => child);
        mux.StartNewBlockTrace(Build.A.Block.TestObject);
        foreach (Transaction? transaction in new Transaction?[] { null, Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject,
            Build.A.Transaction.WithHash(TestItem.KeccakB).TestObject, null })
        {
            using ITxTracer tracer = mux.StartNewTxTrace(transaction);
            if (transaction is not null && transaction.Hash == options.TxHash) traces.Add(new GethLikeTxTrace { TxHash = transaction.Hash });
            mux.EndTxTrace();
        }
        using (mux.StartNewTxTrace(Build.A.Transaction.WithHash(TestItem.KeccakB).TestObject))
        {
            if (collectCompleted || empty)
                Assert.That(mux.BuildResult(), Has.Count.EqualTo(collectCompleted ? 1 : 2));
            else
                Assert.That(() => mux.BuildResult(), Throws.TypeOf<InvalidOperationException>());
        }
        mux.StartNewBlockTrace(Build.A.Block.TestObject);
        Assert.That(mux.BuildResult(), Is.Empty);
    }

    [Test]
    public void Mux_completed_prefix_releases_extra_results_and_started_tracers([Values] bool failOnStart, [Values] bool nested)
    {
        List<IDisposable> resources = [];
        List<ITxTracer> started = [];
        List<IBlockTracer<GethLikeTxTrace>> children = [];
        int transaction = 0;
        InvalidOperationException failure = new("child failed");
        GethTraceOptions options = new()
        {
            CollectCompletedTransactions = true,
            TracerConfig = JsonSerializer.SerializeToElement(new { first = new { }, second = new { } })
        };
        IBlockTracer<GethLikeTxTrace> CreateChild(GethTraceOptions childOptions)
        {
            List<GethLikeTxTrace> traces = [];
            IBlockTracer<GethLikeTxTrace> child = Substitute.For<IBlockTracer<GethLikeTxTrace>, IDisposable>();
            children.Add(child);
            child.BuildResult().Returns(traces);
            child.StartNewTxTrace(Arg.Any<Transaction>()).Returns(_ =>
            {
                if (transaction == 1 && childOptions.Tracer == "second" && failOnStart) throw failure;
                ITxTracer tracer = Substitute.For<ITxTracer>();
                started.Add(tracer);
                return tracer;
            });
            child.When(t => t.EndTxTrace()).Do(_ =>
            {
                if (transaction == 1 && childOptions.Tracer == "second") throw failure;
                IDisposable resource = Substitute.For<IDisposable>();
                resources.Add(resource);
                traces.Add(new GethLikeTxTrace(resource));
            });
            return child;
        }
        using (GethLikeBlockMuxTracer mux = nested
            ? new(options with { TracerConfig = JsonSerializer.SerializeToElement(new { muxTracer = new { } }) },
                _ => new GethLikeBlockMuxTracer(options, CreateChild))
            : new(options, CreateChild))
        {
            mux.StartNewBlockTrace(Build.A.Block.TestObject);
            using (mux.StartNewTxTrace(Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject)) mux.EndTxTrace();
            transaction = 1;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Assert.Throws<InvalidOperationException>(() =>
                {
                    using ITxTracer tracer = mux.StartNewTxTrace(Build.A.Transaction.WithHash(TestItem.KeccakB).TestObject);
                    mux.EndTxTrace();
                }), Is.SameAs(failure));
                Assert.That(mux.BuildResult(), Has.Count.EqualTo(1));
                Assert.That(mux.BuildResult(), Has.Count.EqualTo(1));
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resources, Has.Count.EqualTo(failOnStart ? 2 : 3));
            foreach (IDisposable resource in resources) resource.Received(1).Dispose();
            foreach (ITxTracer tracer in started) tracer.Received(1).Dispose();
            foreach (IBlockTracer<GethLikeTxTrace> child in children) ((IDisposable)child).Received(1).Dispose();
        }
    }

    [Test]
    public void Buffered_deadline_resets_per_transaction_and_transfers_results()
    {
        DeadlineClock clock = new();
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        ITxTracer transactionTracer = Substitute.For<ITxTracer>();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(transactionTracer);
        IDisposable resource = Substitute.For<IDisposable>();
        using GethLikeTxTrace trace = new(resource);
        inner.BuildResult().Returns(new[] { trace });
        GethTraceOptions options = new() { Timeout = TimeSpan.FromSeconds(1), DeadlineClock = clock };
        using (GethLikeBlockDeadlineTracer tracer = new(inner, options, CancellationToken.None))
        {
            for (int i = 0; i < 2; i++)
            {
                using ITxTracer txTracer = tracer.StartNewTxTrace(Build.A.Transaction.TestObject);
                clock.Advance(TimeSpan.FromMilliseconds(600));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(txTracer.IsCancelled, Is.False);
                    Assert.That(txTracer.IsTracingInstructions, Is.False);
                }
                tracer.EndTxTrace();
            }
            Assert.That(tracer.BuildResult(), Is.EquivalentTo(new[] { trace }));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Timers, Has.Count.EqualTo(2));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
            resource.DidNotReceive().Dispose();
            transactionTracer.Received(2).Dispose();
        }
    }

    [Test]
    public void Buffered_deadline_replacement_releases_abandoned_deadline(
        [Values] bool expireFirst, [Values] bool cancelExternal)
    {
        DeadlineClock clock = new();
        using CancellationTokenSource external = new();
        DisposalCountingTracer firstInner = new();
        DisposalCountingTracer secondInner = new();
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(firstInner, secondInner);
        inner.BuildResult().Returns(Array.Empty<GethLikeTxTrace>());
        using (GethLikeBlockDeadlineTracer tracer = new(inner,
            new() { Timeout = TimeSpan.FromSeconds(1), DeadlineClock = clock }, external.Token, new()))
        {
            ITxTracer first = tracer.StartNewTxTrace(Build.A.Transaction.TestObject);
            using (first)
            {
                clock.Advance(expireFirst ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(600));
            }
            if (expireFirst)
            {
                Assert.Throws<GethTraceDeadlineException>(() => tracer.StartNewTxTrace(Build.A.Transaction.TestObject));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(clock.Timers, Has.Count.EqualTo(1));
                    Assert.That(first.IsCancelled, Is.True);
                }
                Assert.That(clock.Timers[0].FireQueued, Throws.Nothing);
                Assert.Throws<GethTraceDeadlineException>(() => tracer.BuildResult());
                if (cancelExternal)
                {
                    external.Cancel();
                    Assert.That(tracer.Expired, Is.False);
                    Assert.Throws<OperationCanceledException>(() => tracer.BuildResult());
                }
            }
            else
            {
                using ITxTracer second = tracer.StartNewTxTrace(Build.A.Transaction.TestObject);
                Assert.That(clock.Timers, Has.Count.EqualTo(2));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(clock.Timers[0].DisposeCount, Is.EqualTo(1));
                    Assert.That(clock.Timers[1].DisposeCount, Is.Zero);
                }
                Assert.That(clock.Timers[0].FireQueued, Throws.Nothing);
                clock.Advance(TimeSpan.FromMilliseconds(400));
                Assert.That(second.IsCancelled, Is.False);
                if (cancelExternal) external.Cancel();
                clock.Advance(TimeSpan.FromMilliseconds(600));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(first.IsCancelled, Is.EqualTo(expireFirst));
                    Assert.That(second.IsCancelled, Is.True);
                    Assert.That(tracer.Expired, Is.EqualTo(!cancelExternal));
                }
                if (cancelExternal) Assert.Throws<OperationCanceledException>(tracer.EndTxTrace);
                else Assert.Throws<GethTraceDeadlineException>(tracer.EndTxTrace);
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Timers.TrueForAll(timer => timer.DisposeCount == 1), Is.True);
            Assert.That(firstInner.DisposeCount, Is.EqualTo(1));
            Assert.That(secondInner.DisposeCount, Is.EqualTo(expireFirst ? 0 : 1));
            inner.DidNotReceive().EndTxTrace();
        }
    }

    [Test]
    public void Buffered_deadline_releases_abandoned_owner_before_selection_or_setup(
        [Values("unmatched", "null", "setup-failure", "external-cancellation")] string next,
        [Values] bool expireFirst)
    {
        DeadlineClock clock = new();
        using CancellationTokenSource external = new();
        Transaction selected = Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject;
        Transaction? following = next == "null" ? null : Build.A.Transaction.WithHash(TestItem.KeccakB).TestObject;
        DisposalCountingTracer firstInner = new();
        DisposalCountingTracer secondInner = new();
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        inner.StartNewTxTrace(selected).Returns(firstInner);
        inner.StartNewTxTrace(following).Returns(secondInner);
        inner.BuildResult().Returns(Array.Empty<GethLikeTxTrace>());
        using GethLikeBlockDeadlineTracer tracer = new(inner,
            new() { TxHash = selected.Hash, Timeout = TimeSpan.FromSeconds(1), DeadlineClock = clock }, external.Token);
        using (ITxTracer first = tracer.StartNewTxTrace(selected))
            clock.Advance(expireFirst ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(400));
        if (next == "setup-failure")
        {
            InvalidOperationException failure = new("next setup failed");
            inner.StartNewTxTrace(following).Returns(_ => throw failure);
            if (expireFirst)
            {
                Assert.Throws<GethTraceDeadlineException>(() => tracer.StartNewTxTrace(following));
                inner.DidNotReceive().StartNewTxTrace(following);
            }
            else Assert.That(Assert.Throws<InvalidOperationException>(() => tracer.StartNewTxTrace(following)), Is.SameAs(failure));
        }
        else if (next == "external-cancellation")
        {
            external.Cancel();
            Assert.Throws<OperationCanceledException>(() => tracer.StartNewTxTrace(following));
            inner.DidNotReceive().StartNewTxTrace(following);
        }
        else if (expireFirst)
        {
            Assert.Throws<GethTraceDeadlineException>(() => tracer.StartNewTxTrace(following));
            inner.DidNotReceive().StartNewTxTrace(following);
        }
        else
        {
            using ITxTracer second = tracer.StartNewTxTrace(following);
            Assert.That(second.IsCancelled, Is.False);
            Assert.That(tracer.EndTxTrace, Throws.Nothing);
        }
        Assert.That(clock.Timers, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Timers[0].DisposeCount, Is.EqualTo(1));
            Assert.That(clock.Timers[0].FireQueued, Throws.Nothing);
            Assert.That(tracer.Expired, Is.EqualTo(expireFirst && next != "external-cancellation"));
            Assert.That(firstInner.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Buffered_deadline_abandoned_expiration_survives_replacement_until_result(
        [Values("selected", "unmatched", "null")] string next,
        [Values] bool expireFirst, [Values] bool cancelExternal)
    {
        DeadlineClock clock = new();
        using CancellationTokenSource external = new();
        Transaction selected = Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject;
        Transaction? following = next == "null" ? null : Build.A.Transaction
            .WithHash(next == "selected" ? TestItem.KeccakA : TestItem.KeccakB).TestObject;
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(_ => new DisposalCountingTracer());
        inner.BuildResult().Returns(Array.Empty<GethLikeTxTrace>());
        using GethLikeBlockDeadlineTracer tracer = new(inner,
            new() { TxHash = selected.Hash, Timeout = TimeSpan.FromSeconds(1), DeadlineClock = clock }, external.Token);
        using (ITxTracer first = tracer.StartNewTxTrace(selected))
            clock.Advance(expireFirst ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(400));
        if (cancelExternal) external.Cancel();

        // Expiry may fail fast at replacement; neither boundary may return partial success.
        void ReplaceAndBuildResult()
        {
            using ITxTracer second = tracer.StartNewTxTrace(following);
            tracer.BuildResult();
        }

        if (cancelExternal) Assert.Throws<OperationCanceledException>(ReplaceAndBuildResult);
        else if (expireFirst) Assert.Throws<GethTraceDeadlineException>(ReplaceAndBuildResult);
        else Assert.That(ReplaceAndBuildResult, Throws.Nothing);
    }

    [Test]
    public void Buffered_deadline_excludes_prefix_and_distinguishes_external_cancellation([Values] bool externalCancellation)
    {
        DeadlineClock clock = new();
        using CancellationTokenSource external = new();
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(_ => Substitute.For<ITxTracer>());
        inner.BuildResult().Returns(Array.Empty<GethLikeTxTrace>());
        GethTraceOptions options = new() { TxHash = TestItem.KeccakB, Timeout = TimeSpan.FromSeconds(1), DeadlineClock = clock };
        using GethLikeBlockDeadlineTracer tracer = new(inner, options, external.Token);
        using (ITxTracer prefix = tracer.StartNewTxTrace(Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject))
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            tracer.EndTxTrace();
        }
        Assert.That(clock.Timers, Is.Empty);

        using ITxTracer target = tracer.StartNewTxTrace(Build.A.Transaction.WithHash(TestItem.KeccakB).TestObject);
        if (externalCancellation) external.Cancel();
        clock.Advance(TimeSpan.FromSeconds(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(target.IsCancelled, Is.True);
            Assert.That(tracer.Expired, Is.EqualTo(!externalCancellation));
        }
        if (externalCancellation) Assert.Throws<OperationCanceledException>(tracer.EndTxTrace);
        else Assert.Throws<GethTraceDeadlineException>(tracer.EndTxTrace);
        Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
    }

    [Test]
    public void Buffered_deadline_disposes_failed_results_and_live_transaction([Values] bool failConstruction)
    {
        DeadlineClock clock = new();
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        ITxTracer transactionTracer = Substitute.For<ITxTracer>();
        IDisposable resource = Substitute.For<IDisposable>();
        inner.BuildResult().Returns(new[] { new GethLikeTxTrace(resource) });
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(_ => failConstruction ? throw new InvalidOperationException("config") : transactionTracer);
        inner.When(tracer => tracer.EndTxTrace()).Do(_ => throw new InvalidOperationException("result"));
        using (GethLikeBlockDeadlineTracer tracer = new(inner, new() { DeadlineClock = clock }, CancellationToken.None))
        {
            if (failConstruction) Assert.Throws<InvalidOperationException>(() => tracer.StartNewTxTrace(Build.A.Transaction.TestObject));
            else
            {
                using ITxTracer owned = tracer.StartNewTxTrace(Build.A.Transaction.TestObject);
                Assert.Throws<InvalidOperationException>(tracer.EndTxTrace);
            }
        }
        resource.Received(1).Dispose();
        transactionTracer.Received(failConstruction ? 0 : 1).Dispose();
        Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
    }

    [Test]
    public void Buffered_deadlines_in_parallel_have_independent_timers_and_worker_cancellation()
    {
        DeadlineClock clock = new();
        using CancellationTokenSource worker = new();
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(_ => Substitute.For<ITxTracer>());
        inner.BuildResult().Returns(Array.Empty<GethLikeTxTrace>());
        GethTraceOptions options = new() { Timeout = TimeSpan.FromSeconds(1), DeadlineClock = clock };
        using GethLikeBlockDeadlineTracer first = new(inner, options, CancellationToken.None);
        using GethLikeBlockDeadlineTracer second = new(inner, options, CancellationToken.None);
        IBlockTracer firstWorker = GethLikeBlockDeadlineTracer.WithCancellation(first, worker.Token);
        using ITxTracer firstTx = firstWorker.StartNewTxTrace(Build.A.Transaction.TestObject);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        using ITxTracer secondTx = second.StartNewTxTrace(Build.A.Transaction.TestObject);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstTx.IsCancelled, Is.True);
            Assert.That(first.Expired, Is.True);
            Assert.That(secondTx.IsCancelled, Is.False);
        }
        worker.Cancel();
        Assert.That(first.Expired, Is.False, "worker cancellation is external to the transaction deadline");
    }

    [TestCase("success")]
    [TestCase("execution")]
    [TestCase("result")]
    [TestCase("start")]
    public void Buffered_deadline_transfers_transaction_ownership_to_processor_using(string failure)
    {
        DeadlineClock clock = new() { DeliverWhenArmed = failure == "start" };
        DisposalCountingTracer transactionTracer = new();
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(transactionTracer);
        inner.BuildResult().Returns(Array.Empty<GethLikeTxTrace>());
        if (failure == "result") inner.When(tracer => tracer.EndTxTrace()).Do(_ => throw new InvalidOperationException("result"));
        GethTraceOptions options = new() { Timeout = failure == "start" ? TimeSpan.Zero : TimeSpan.FromSeconds(1), DeadlineClock = clock };
        using (GethLikeBlockDeadlineTracer tracer = new(inner, options, CancellationToken.None))
        {
            void ProcessTransaction()
            {
                using ITxTracer owned = tracer.StartNewTxTrace(Build.A.Transaction.TestObject);
                if (failure == "execution") throw new InvalidOperationException("execution");
                tracer.EndTxTrace();
            }

            if (failure == "success") ProcessTransaction();
            else
            {
                Exception exception = Assert.Catch(ProcessTransaction)!;
                Assert.That(exception, failure == "start" ? Is.TypeOf<GethTraceDeadlineException>() : Is.TypeOf<InvalidOperationException>());
                tracer.HandleFailure(exception!);
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactionTracer.DisposeCount, Is.EqualTo(1));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    [Test]
    public void Buffered_deadline_includes_result_construction()
    {
        DeadlineClock clock = new();
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(new DisposalCountingTracer());
        inner.BuildResult().Returns(Array.Empty<GethLikeTxTrace>());
        inner.When(tracer => tracer.EndTxTrace()).Do(_ => clock.Advance(TimeSpan.FromSeconds(1)));
        using GethLikeBlockDeadlineTracer tracer = new(inner,
            new() { Timeout = TimeSpan.FromSeconds(1), DeadlineClock = clock }, CancellationToken.None);
        using ITxTracer owned = tracer.StartNewTxTrace(Build.A.Transaction.TestObject);
        Assert.Throws<GethTraceDeadlineException>(tracer.EndTxTrace);
        Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
    }

    [Test]
    public void Buffered_deadline_cleanup_preserves_primary_exception()
    {
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        InvalidOperationException cleanup = new("cleanup");
        inner.BuildResult().Returns(_ => throw cleanup);
        InvalidOperationException primary = new("execution");
        using GethLikeBlockDeadlineTracer tracer = new(inner, new(), CancellationToken.None);
        Assert.That(() => tracer.HandleFailure(primary), Throws.Nothing);
        Assert.That(primary.Data[nameof(GethLikeBlockDeadlineTracer)], Is.SameAs(cleanup));
    }

    [Test]
    public void Buffered_deadline_failure_normalization_preserves_external_priority_and_cleanup(
        [Values] bool expire, [Values] bool cancelExternal)
    {
        DeadlineClock clock = new();
        using CancellationTokenSource external = new();
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(new DisposalCountingTracer());
        InvalidOperationException cleanup = new("cleanup");
        inner.BuildResult().Returns(_ => throw cleanup);
        using GethLikeBlockDeadlineTracer tracer = new(inner, new() { DeadlineClock = clock }, external.Token);
        using ITxTracer owned = tracer.StartNewTxTrace(Build.A.Transaction.TestObject);
        Assert.That(clock.Timers[0].Due, Is.EqualTo(GethTraceDeadline.DefaultTimeout));
        if (expire) clock.Advance(GethTraceDeadline.DefaultTimeout);
        if (cancelExternal) external.Cancel();
        OperationCanceledException original = new(external.Token);

        Exception failure = Assert.Catch(() =>
        {
            try { throw original; }
            catch (Exception exception)
            {
                tracer.HandleFailure(exception);
                throw;
            }
        })!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, expire && !cancelExternal ? Is.TypeOf<GethTraceDeadlineException>() : Is.SameAs(original));
            Assert.That(failure.Data[nameof(GethLikeBlockDeadlineTracer)], Is.SameAs(cleanup));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    private sealed class DisposalCountingTracer : TxTracer
    {
        internal int DisposeCount { get; private set; }
        public override void Dispose() => DisposeCount++;
    }

    [Test]
    public void Buffered_deadline_chunks_long_durations_without_sleep()
    {
        DeadlineClock clock = new();
        using GethTraceDeadline deadline = new(clock: clock);
        deadline.Start(TimeSpan.FromDays(100));
        Assert.That(clock.Timers[0].Due, Is.EqualTo(TimeSpan.FromMilliseconds(uint.MaxValue - 1)));
        clock.Advance(TimeSpan.FromDays(50));
        Assert.That(deadline.Expired, Is.False);
        clock.Advance(TimeSpan.FromDays(50));
        Assert.That(deadline.Expired, Is.True);
    }

    [Test]
    public void Buffered_deadline_expires_for_the_minimum_duration()
    {
        DeadlineClock clock = new();
        using GethTraceDeadline deadline = new(clock: clock);
        deadline.Start(TimeSpan.MinValue);
        Assert.That(() => clock.Advance(TimeSpan.FromTicks(1)), Throws.Nothing);
        Assert.That(deadline.Expired, Is.True);
    }

    [Test]
    public void Buffered_nonpositive_deadline_depends_on_watcher_delivery(
        [Values(0, -1)] int seconds, [Values] bool deliver)
    {
        DeadlineClock clock = new();
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        DisposalCountingTracer transactionTracer = new();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(transactionTracer);
        inner.BuildResult().Returns(Array.Empty<GethLikeTxTrace>());
        using GethLikeBlockDeadlineTracer tracer = new(inner,
            new() { Timeout = TimeSpan.FromSeconds(seconds), DeadlineClock = clock }, CancellationToken.None);
        using (ITxTracer owned = tracer.StartNewTxTrace(Build.A.Transaction.TestObject))
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(clock.Timers[0].Due, Is.EqualTo(TimeSpan.Zero));
                Assert.That(owned.IsCancelled, Is.False, "arming an expired deadline does not deliver its watcher");
            }
            if (deliver) clock.Advance(TimeSpan.Zero);
            Assert.That(owned.IsCancelled, Is.EqualTo(deliver));
            if (deliver) Assert.Throws<GethTraceDeadlineException>(tracer.EndTxTrace);
            else
            {
                Assert.That(tracer.EndTxTrace, Throws.Nothing);
                Assert.That(tracer.BuildResult(), Is.Empty);
            }
        }
        using (Assert.EnterMultipleScope())
        {
            inner.Received(deliver ? 0 : 1).EndTxTrace();
            Assert.That(clock.Timers[0].DisposeCount, Is.EqualTo(1));
            Assert.That(transactionTracer.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Execution_deadline_excludes_paused_time_without_resetting_remaining_budget([Values(1, 2)] int pauses)
    {
        DeadlineClock clock = new();
        using GethTraceDeadline deadline = new(clock: clock);
        deadline.Start(TimeSpan.FromSeconds(1));
        for (int i = 0; i < pauses; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(200));
            Assert.That(deadline.Expired, Is.False);
            deadline.Pause();
            clock.Advance(TimeSpan.FromSeconds(10));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(deadline.Expired, Is.False);
                Assert.That(clock.Timers[0].Due, Is.EqualTo(Timeout.InfiniteTimeSpan));
            }
            deadline.Resume();
        }
        clock.Advance(TimeSpan.FromMilliseconds(1_000 - 200 * pauses - 1));
        Assert.That(deadline.Expired, Is.False);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(deadline.Expired, Is.True);
        deadline.Dispose();
        Assert.That(clock.Timers[0].DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public void Paused_deadline_keeps_external_cancellation_provenance()
    {
        DeadlineClock clock = new();
        using CancellationTokenSource external = new();
        using GethTraceDeadline deadline = new(external.Token, clock);
        deadline.Start(TimeSpan.FromSeconds(1));
        deadline.Pause();
        external.Cancel();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deadline.Token.IsCancellationRequested, Is.True);
            Assert.That(deadline.Expired, Is.False);
            Assert.That(clock.Timers[0].Due, Is.EqualTo(Timeout.InfiniteTimeSpan));
        }
        deadline.Resume();
        Assert.That(deadline.Token.IsCancellationRequested, Is.True);
    }

    [Test]
    public void Execution_deadline_excludes_paused_time(
        [Values(1, 8_640_000)] int seconds, [Values(1, 2)] int repetitions)
    {
        DeadlineClock clock = new();
        using GethTraceDeadline deadline = new(clock: clock);
        TimeSpan duration = TimeSpan.FromSeconds(seconds);
        deadline.Start(duration);
        clock.Advance(TimeSpan.FromMilliseconds(400));
        for (int i = 0; i < repetitions; i++) deadline.Pause();
        Assert.That(clock.Timers, Has.Count.EqualTo(1));
        Assert.That(clock.Timers[0].Due, Is.EqualTo(Timeout.InfiniteTimeSpan));
        clock.Advance(TimeSpan.FromDays(100));
        Assert.That(deadline.Expired, Is.False);
        for (int i = 0; i < repetitions; i++) deadline.Resume();
        TimeSpan remaining = duration - TimeSpan.FromMilliseconds(400);
        Assert.That(clock.Timers[0].Due, Is.EqualTo(remaining > TimeSpan.FromMilliseconds(uint.MaxValue - 1)
            ? TimeSpan.FromMilliseconds(uint.MaxValue - 1) : remaining));
        clock.Advance(duration - TimeSpan.FromMilliseconds(600));
        Assert.That(deadline.Expired, Is.False, "the transport interval must not consume execution time");
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.That(deadline.Expired, Is.True, "resuming must not reset the execution budget");
    }

    [Test]
    public void Execution_deadline_external_cancellation_while_paused_never_rearms([Values] bool disposeWhilePaused)
    {
        DeadlineClock clock = new();
        using CancellationTokenSource external = new();
        using GethTraceDeadline deadline = new(external.Token, clock);
        deadline.Start(TimeSpan.FromSeconds(1));
        CancellationToken token = deadline.Token;
        deadline.Pause();
        int changes = clock.Timers[0].ChangeCount;
        clock.Advance(TimeSpan.FromDays(100));
        external.Cancel();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(token.IsCancellationRequested, Is.True);
            Assert.That(deadline.Expired, Is.False);
        }
        if (disposeWhilePaused) deadline.Dispose();
        deadline.Resume();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Timers[0].ChangeCount, Is.EqualTo(changes));
            Assert.That(clock.Timers[0].Due, Is.EqualTo(Timeout.InfiniteTimeSpan));
            Assert.That(clock.Timers[0].DisposeCount, Is.EqualTo(disposeWhilePaused ? 1 : 0));
        }
    }

    [Test]
    public void Execution_deadline_pause_does_not_hide_due_expiry([Values(0, 1)] int ticks, [Values] bool deliver)
    {
        DeadlineClock clock = new();
        using GethTraceDeadline deadline = new(clock: clock);
        TimeSpan duration = TimeSpan.FromTicks(ticks);
        deadline.Start(duration);
        if (deliver) clock.Advance(duration);
        else clock.Elapse(duration);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deadline.Expired, Is.EqualTo(deliver));
            Assert.Throws<GethTraceDeadlineException>(deadline.Pause);
        }
        deadline.Resume();
        clock.Advance(TimeSpan.Zero);
        Assert.That(deadline.Expired, Is.True);
    }

    [Test]
    public void Buffered_deadline_queued_watcher_cannot_cancel_after_disposal(
        [Values(0, -1, 1)] int seconds, [Values] bool paused)
    {
        DeadlineClock clock = new();
        GethTraceDeadline deadline = new(clock: clock);
        deadline.Start(TimeSpan.FromSeconds(seconds));
        CancellationToken token = deadline.Token;
        if (paused)
        {
            if (seconds > 0) deadline.Pause();
            else Assert.Throws<GethTraceDeadlineException>(deadline.Pause);
        }
        deadline.Dispose();
        deadline.Dispose();
        int changes = clock.Timers[0].ChangeCount;
        deadline.Resume();
        Assert.That(clock.Timers[0].ChangeCount, Is.EqualTo(changes));
        Assert.That(clock.Timers[0].FireQueued, Throws.Nothing);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(token.IsCancellationRequested, Is.False);
            Assert.That(clock.Timers[0].DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Streaming_deadline_completion_observes_cancellation_while_releasing_owner(
        [Values] bool beforeEmission, [Values] bool cancelDuringRelease)
    {
        using CancellationTokenSource external = new();
        DeadlineClock clock = new() { OnTimerDispose = cancelDuringRelease ? external.Cancel : null };
        IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
        inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(Substitute.For<ITxTracer>());
        inner.BuildResult().Returns(Array.Empty<GethLikeTxTrace>());
        GethTraceDeadlineScope? scope = null;
        GethTraceOptions options = new() { EnforceExecutionDeadline = true, Timeout = TimeSpan.FromSeconds(1), DeadlineClock = clock };
        OperationCanceledException failure;
        using (GethLikeBlockDeadlineTracer tracer = (GethLikeBlockDeadlineTracer)GethLikeBlockDeadlineTracer.Wrap(effective =>
        {
            scope = effective.DeadlineScope;
            return inner;
        }, options, external.Token, enforceNativeExecutionDeadline: true, completeBeforeEmission: beforeEmission))
        {
            using ITxTracer transaction = tracer.StartNewTxTrace(Build.A.Transaction.TestObject);
            Assert.That(scope, Is.Not.Null);
            Assert.That(scope!.BeforeEmission is not null, Is.EqualTo(beforeEmission));
            if (!cancelDuringRelease) external.Cancel();
            failure = Assert.Throws<OperationCanceledException>(() =>
            {
                if (beforeEmission) scope!.BeforeEmission!();
                else tracer.EndTxTrace();
            })!;
        }
        Assert.That(clock.Timers, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure.CancellationToken, Is.EqualTo(external.Token));
            Assert.That(clock.Timers[0].DisposeCount, Is.EqualTo(1));
        }
    }

    private sealed class DeadlineClock : TimeProvider
    {
        private long _timestamp;
        internal bool DeliverWhenArmed { get; init; }
        internal Action? OnTimerDispose { get; init; }
        internal List<DeadlineTimer> Timers { get; } = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            DeadlineTimer timer = new(callback, state!, DeliverWhenArmed, OnTimerDispose) { Due = dueTime };
            Timers.Add(timer);
            return timer;
        }
        internal void Elapse(TimeSpan elapsed) => _timestamp += elapsed.Ticks;

        internal void Advance(TimeSpan elapsed)
        {
            Elapse(elapsed);
            foreach (DeadlineTimer timer in Timers) timer.Fire();
        }
    }

    private sealed class DeadlineTimer(TimerCallback callback, object state, bool deliverWhenArmed, Action? onDispose) : ITimer
    {
        internal TimeSpan Due { get; set; }
        internal int DisposeCount { get; private set; }
        internal bool Disposed => DisposeCount != 0;
        internal int ChangeCount { get; private set; }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            ChangeCount++;
            Due = dueTime;
            if (deliverWhenArmed && dueTime == TimeSpan.Zero) Fire();
            return !Disposed;
        }
        internal void Fire() { if (!Disposed) callback(state); }
        internal void FireQueued() => callback(state);
        public void Dispose()
        {
            DisposeCount++;
            onDispose?.Invoke();
        }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    /// <remarks>
    /// The retained obsolete overload has no other in-tree caller, so its bounds check would regress
    /// unnoticed. The block has to carry a transaction: on an empty block every index is out of range,
    /// so the assertion would hold even if negative indices were not rejected.
    /// </remarks>
    [Test]
    public void Trace_by_block_number_rejects_a_negative_index()
    {
        Block block = Build.A.Block.WithTransactions(Build.A.Transaction.TestObject).TestObject;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.FindBlock(block.Number, BlockTreeLookupOptions.RequireCanonical).Returns(block);
        GethStyleTracer tracer = CreateTracer(blockTree, new ChangeableTransactionProcessorAdapter(Substitute.For<ITransactionProcessor>()),
            NullCallTransactionProcessorDecorator.Instance);

#pragma warning disable CS0618
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            tracer.Trace(block.Number, -1, GethTraceOptions.Default, CancellationToken.None))!;
#pragma warning restore CS0618

        Assert.That(exception.Message, Does.Contain("the requested tx index was -1"));
    }

    [Test]
    public void Trace_call_keeps_the_adapter_factory_when_the_call_decorator_throws()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.FindHeader(Arg.Any<BlockParameter>(), Arg.Any<bool>()).Returns(Build.A.BlockHeader.TestObject);
        ICallTransactionProcessorDecorator callDecorator = Substitute.For<ICallTransactionProcessorDecorator>();
        callDecorator.AppliesTo.Returns(_ => throw new InvalidOperationException("plugin failure"));
        ChangeableTransactionProcessorAdapter adapter = new(Substitute.For<ITransactionProcessor>());
        TransactionProcessorAdapterFactory factory = adapter.CurrentAdapterFactory;
        GethStyleTracer tracer = CreateTracer(blockTree, adapter, callDecorator);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            tracer.Trace(BlockParameter.Latest, Build.A.Transaction.TestObject, GethTraceOptions.Default, CancellationToken.None))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Is.EqualTo("plugin failure"));
            Assert.That(adapter.CurrentAdapterFactory, Is.SameAs(factory), "later traces would run with the call's adapter");
        }
    }

    [Test]
    public void Receipt_replay_uses_parent_state_even_when_call_tracing_uses_block_state()
    {
        IBlockProcessor processor = Substitute.For<IBlockProcessor>();
        BlockchainProcessorFacade facade = new(processor, new TestSingleReleaseSpecProvider(Osaka.Instance), []);
        Tracer tracer = new(Substitute.For<IStateReader>(), facade, facade,
            traceOptions: TraceProcessingOptions.ReadOnlyReplay | ProcessingOptions.UseBlockAsBase);
        Block block = Build.A.Block.TestObject;

        tracer.TraceReceipts(block);

        processor.Received(1).ProcessOne(Arg.Any<Block>(),
            TraceProcessingOptions.ReadOnlyReplay | ProcessingOptions.ForceSequentialBlockAccessList,
            Arg.Any<IBlockTracer>(), Arg.Any<IReleaseSpec>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public void Synthetic_call_uses_the_selected_blocks_post_state([Values] bool useNumber)
    {
        const ulong height = 13;
        IBlockTree tree = Build.A.BlockTree().OfChainLength(14).TestObject;
        IBlockProcessor processor = Substitute.For<IBlockProcessor>();
        ISpecProvider specs = new TestSingleReleaseSpecProvider(Osaka.Instance);
        BlockchainProcessorFacade facade = new(processor, specs, []);
        GethStyleTracer.BlockProcessingComponents components = new(Substitute.For<IWorldState>(), facade, Substitute.For<IStateReader>());
        IOverridableEnv<GethStyleTracer.BlockProcessingComponents> env = Substitute.For<IOverridableEnv<GethStyleTracer.BlockProcessingComponents>>();
        env.TryBuildAndOverride(Arg.Is<BlockHeader>(h => h.Number == height), null, null, null, out Arg.Any<Scope<GethStyleTracer.BlockProcessingComponents>?>())
            .Returns(call =>
            {
                call[4] = new Scope<GethStyleTracer.BlockProcessingComponents>(components, Substitute.For<IDisposable>());
                return true;
            });
        GethStyleTracer tracer = CreateTracer(tree, new ChangeableTransactionProcessorAdapter(Substitute.For<ITransactionProcessor>()),
            Substitute.For<ICallTransactionProcessorDecorator>(), env, specs);
        Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;

        using GethLikeTxTrace result = (useNumber
            ? tracer.Trace(height, tx, GethTraceOptions.Default, CancellationToken.None)
            : tracer.Trace(new BlockParameter(height), tx, GethTraceOptions.Default, CancellationToken.None))!;

        processor.Received(1).ProcessOne(Arg.Is<Block>(b => b.Number == height),
            Arg.Is<ProcessingOptions>(o => o.ContainsFlag(ProcessingOptions.UseBlockAsBase)),
            Arg.Any<IBlockTracer>(), Arg.Any<IReleaseSpec>(), Arg.Any<CancellationToken>());
    }

    private static GethStyleTracer CreateTracer(IBlockTree blockTree, ChangeableTransactionProcessorAdapter adapter,
        ICallTransactionProcessorDecorator callDecorator,
        IOverridableEnv<GethStyleTracer.BlockProcessingComponents>? env = null, ISpecProvider? specs = null) => new(
        Substitute.For<IReceiptStorage>(),
        blockTree,
        Substitute.For<IBadBlockStore>(),
        specs ?? Substitute.For<ISpecProvider>(),
        adapter,
        Substitute.For<IFileSystem>(),
        env ?? Substitute.For<IOverridableEnv<GethStyleTracer.BlockProcessingComponents>>(),
        NullPrefixStateSeedSource.Instance,
        Substitute.For<IOverridableCodeInfoRepository>(),
        LimboLogs.Instance,
        NoPoS.Instance,
        callDecorator);

    /// <remarks>
    /// Selectors outside native registrations and shipped JavaScript tracers are compiled as JavaScript
    /// expressions. Evaluation and callback validation are deferred until a transaction is traced.
    /// </remarks>
    [TestCase("unregisteredTracerForDeferredEvaluation", true)]
    [TestCase("_bigInteger", true)]
    public async Task Create_options_tracer_defers_valid_javascript_expression_evaluation(string tracer, bool javascript)
    {
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create();
        using IDisposable result = (IDisposable)GethStyleTracer.CreateOptionsTracer(chain.BlockTree.Head!.Header,
            GethTraceOptions.Default with { Tracer = tracer }, chain.MainWorldState, chain.SpecProvider);
        Assert.That(result is Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript.GethLikeBlockJavaScriptTracer, Is.EqualTo(javascript));
    }

    [TestCase("{ ) }", "SyntaxError: Unexpected token ')'")]
    public void Create_options_tracer_rejects_an_unusable_tracer(string tracer, string expectedMessage)
    {
        BlockHeader header = Build.A.BlockHeader.TestObject;
        GethTraceOptions options = GethTraceOptions.Default with { Tracer = tracer };

        Assert.That(
            () => GethStyleTracer.CreateOptionsTracer(header, options, Substitute.For<IWorldState>(), Substitute.For<ISpecProvider>()),
            Throws.TypeOf<InvalidDataException>().With.Message.EqualTo(expectedMessage));
    }
}
