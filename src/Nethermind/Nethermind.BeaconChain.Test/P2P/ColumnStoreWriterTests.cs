// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using Nethermind.BeaconChain.P2P;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.Test.P2P;

[CancelAfter(60_000)]
public class ColumnStoreWriterTests
{
    [Test]
    public async Task Disposal_drains_the_queued_writes_in_order_and_later_ones_never_run(CancellationToken token)
    {
        ConcurrentQueue<int> ran = [];
        using ManualResetEventSlim release = new();
        ColumnStoreWriter writer = new(LimboLogs.Instance);
        writer.Post(() => release.Wait(token));
        for (int i = 0; i < 3; i++)
        {
            int write = i;
            writer.Post(() => ran.Enqueue(write));
        }

        Task disposed = Task.Run(writer.Dispose, token);
        Assert.That(SpinWait.SpinUntil(() => disposed.IsCompleted, TimeSpan.FromMilliseconds(200)), Is.False, "disposal returned with writes still queued");
        release.Set();
        await disposed.WaitAsync(token);
        writer.Post(() => ran.Enqueue(100));

        Assert.That(ran, Is.EqualTo(new[] { 0, 1, 2 }));
    }

    [Test]
    public void Cancellation_ends_a_drain_wait_both_for_room_and_for_the_queued_writes(CancellationToken token)
    {
        using ManualResetEventSlim running = new();
        using ManualResetEventSlim release = new();
        using ColumnStoreWriter writer = new(LimboLogs.Instance);
        writer.Post(() =>
        {
            running.Set();
            release.Wait(token);
        });
        Assert.That(running.Wait(TimeSpan.FromSeconds(30), token), Is.True, "fixture");
        using CancellationTokenSource queuedWait = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task drain = writer.WaitDrain(queuedWait.Token);
        queuedWait.Cancel();
        for (int i = 0; i < ColumnStoreWriter.MaxQueued - 1; i++) writer.Post(static () => { });
        using CancellationTokenSource roomWait = new(TimeSpan.FromMilliseconds(200));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(async () => await drain, Throws.InstanceOf<OperationCanceledException>(), "waiting for the queued writes");
            Assert.That(() => { _ = writer.WaitDrain(roomWait.Token); }, Throws.InstanceOf<OperationCanceledException>(), "waiting for room in a full queue");
        }

        release.Set();
    }

    [Test]
    public async Task A_barrier_requested_while_disposal_drains_completes_only_after_the_running_write(CancellationToken token)
    {
        using ManualResetEventSlim running = new();
        using ManualResetEventSlim release = new();
        bool writeFinished = false;
        ColumnStoreWriter writer = new(LimboLogs.Instance);
        writer.Post(() =>
        {
            running.Set();
            release.Wait(token);
            Volatile.Write(ref writeFinished, true);
        });
        Assert.That(running.Wait(TimeSpan.FromSeconds(30), token), Is.True, "fixture");

        Task disposed = Task.Run(writer.Dispose, token);
        Task previous = writer.WaitDrain(CancellationToken.None);
        Task barrier;
        while (!ReferenceEquals(barrier = writer.WaitDrain(CancellationToken.None), previous))
        {
            token.ThrowIfCancellationRequested();
            previous = barrier;
        }

        bool completedEarly = barrier.IsCompleted;
        release.Set();
        await barrier.WaitAsync(token);
        await disposed.WaitAsync(token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(completedEarly, Is.False, "the barrier completed while a write was still running");
            Assert.That(Volatile.Read(ref writeFinished), Is.True);
        }
    }
}
