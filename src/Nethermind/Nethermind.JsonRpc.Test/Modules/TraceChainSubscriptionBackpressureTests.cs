// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core.Test.Builders;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.JsonRpc.WebSockets;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules;

[TestFixture]
public class TraceChainSubscriptionBackpressureTests
{
    [Test]
    public async Task Single_large_trace_field_flushes_inside_the_notification_without_changing_its_json(
        [Values] bool socket, [Values("memory", "stack", "returnData", "returnValue")] string field)
    {
        GethTxTraceEntry entry = new() { Opcode = "MSTORE" };
        using GethLikeTxTrace trace = new();
        if (field != "returnValue") trace.Entries.Add(entry);
        switch (field)
        {
            case "stack":
                byte[] stack = new byte[32 * 1000];
                Array.Fill(stack, byte.MaxValue);
                entry.Stack = stack;
                break;
            case "returnData":
                entry.ReturnData = DistinctHexChunks();
                break;
            case "returnValue":
                trace.ReturnValue = DistinctHexChunks();
                break;
            default:
                entry.Memory = new byte[32 * 4096];
                break;
        }
        TraceChainBlock block = new(1, TestItem.KeccakA, [new TraceChainTransaction(TestItem.KeccakB, trace, null), null]);
        using TraceChainNotification notification = new("0x01", block);
        ArrayBufferWriter<byte> expected = new();
        JsonRpcResponseWriter.Write(expected, notification, EthereumJsonSerializer.JsonOptions);
        using FlushRecordingStream stream = new();
        if (socket)
        {
            const int maxUnsentBytes = 64 * 1024;
            Assert.That(expected.WrittenCount, Is.GreaterThan(maxUnsentBytes));
            using SocketSendLock sendLock = new(maxUnsentBytes);
            await sendLock.WaitAsync(CancellationToken.None);
            try
            {
                await SocketJsonRpcResponseWriter.WriteMessageAsync(stream, sendLock, notification, CancellationToken.None);
                Assert.That(sendLock.IsFaulted, Is.False);
            }
            finally
            {
                sendLock.Release();
            }
        }
        else
        {
            PipeWriter pipe = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
            try
            {
                await notification.WriteToAsync(pipe, CancellationToken.None);
                await pipe.FlushAsync();
            }
            finally
            {
                await pipe.CompleteAsync();
            }
            Assert.That(stream.FirstFlushLength, Is.Positive.And.LessThan(expected.WrittenCount / 2));
        }

        byte[] expectedMessage = socket ? [.. expected.WrittenSpan, (byte)'\n'] : expected.WrittenSpan.ToArray();
        Assert.That(stream.ToArray(), Is.EqualTo(expectedMessage));
    }

    [Test]
    public async Task Notification_yields_while_the_first_flush_is_backpressured()
    {
        using GethLikeTxTrace trace = new() { ReturnValue = DistinctHexChunks() };
        TraceChainBlock block = new(1, TestItem.KeccakA, [new TraceChainTransaction(TestItem.KeccakB, trace, null)]);
        using TraceChainNotification notification = new("0x01", block);
        using FlushRecordingStream stream = new() { HoldFlush = true };
        PipeWriter pipe = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
        TaskCompletionSource<Task> returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task write = Task.Run(async () =>
        {
            Task pending = notification.WriteToAsync(pipe, CancellationToken.None).AsTask();
            returned.TrySetResult(pending);
            await pending;
        });
        try
        {
            await stream.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task pending = await returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(pending.IsCompleted, Is.False);
        }
        finally
        {
            stream.ReleaseFlush.TrySetResult();
            try { await write.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { await pipe.CompleteAsync(); }
        }
    }

    private static byte[] DistinctHexChunks()
    {
        byte[] bytes = new byte[32 * 1024 + 19];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i / 1024 + i % 251);
        return bytes;
    }

    private sealed class FlushRecordingStream : MemoryMessageStream
    {
        internal long? FirstFlushLength { get; private set; }
        internal bool HoldFlush { get; init; }
        internal TaskCompletionSource FlushEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseFlush { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            FirstFlushLength ??= Length;
            if (HoldFlush)
            {
                FlushEntered.TrySetResult();
                await ReleaseFlush.Task.WaitAsync(cancellationToken);
            }
            await base.FlushAsync(cancellationToken);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Same_connection_waits_before_renting_and_releases_after_failure(bool cancelOwner)
    {
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        BlockingRentalPool firstPool = new();
        BlockingRentalPool secondPool = new();
        using TraceChainSubscription first = CreateSubscription(client, firstPool);
        using TraceChainSubscription second = CreateSubscription(client, secondPool);
        using CancellationTokenSource firstCancellation = new();
        using CancellationTokenSource secondCancellation = new();

        Task<bool> firstReplay = Replay(first, firstCancellation.Token);
        await firstPool.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<bool> secondReplay = Replay(second, secondCancellation.Token);
        try
        {
            Assert.That(secondPool.Entered.Task.IsCompleted, Is.False);
            if (cancelOwner)
            {
                firstCancellation.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(async () => await firstReplay.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                firstPool.Release.SetResult();
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await firstReplay.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            await secondPool.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            firstCancellation.Cancel();
            secondCancellation.Cancel();
            await ObserveReplay(firstReplay);
            await ObserveReplay(secondReplay);
        }
    }

    [Test]
    public async Task Waiting_replay_does_not_load_block_body_until_the_previous_notification_finishes()
    {
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        TaskCompletionSource writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<int> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SendJsonRpcResult(Arg.Any<JsonRpcResult>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            writing.TrySetResult();
            return release.Task.WaitAsync(call.ArgAt<CancellationToken>(1));
        });
        BlockingRentalPool pool = new();
        using TraceChainSubscription first = CreateSubscription(client, pool);
        using TraceChainSubscription second = CreateSubscription(client, pool);
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(5));
        GethTraceOptions options = new();
        Task<bool> firstReplay = first.ReplayBlockAsync(static () => Build.A.Block.TestObject, true, new(), options, cancellation.Token);
        await writing.Task.WaitAsync(cancellation.Token);
        bool loaded = false;
        Task<bool> secondReplay = second.ReplayBlockAsync(() =>
        {
            loaded = true;
            return Build.A.Block.TestObject;
        }, false, new(), options, cancellation.Token);
        try
        {
            Assert.That(loaded, Is.False);
        }
        finally
        {
            release.TrySetResult(1);
            await Task.WhenAll(firstReplay, secondReplay);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded, Is.True);
            Assert.That(pool.Entered.Task.IsCompleted, Is.False);
        }
    }

    [Test]
    public async Task Cancelled_waiter_does_not_release_the_active_blocks_permit()
    {
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        BlockingRentalPool ownerPool = new();
        BlockingRentalPool waiterPool = new();
        BlockingRentalPool nextPool = new();
        using TraceChainSubscription owner = CreateSubscription(client, ownerPool);
        using TraceChainSubscription waiter = CreateSubscription(client, waiterPool);
        using TraceChainSubscription next = CreateSubscription(client, nextPool);
        using CancellationTokenSource cancellation = new();
        using CancellationTokenSource waiterCancellation = new();
        Task<bool> ownerReplay = Replay(owner, cancellation.Token);
        await ownerPool.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<bool> waiterReplay = Replay(waiter, waiterCancellation.Token);
        waiterCancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await waiterReplay.WaitAsync(TimeSpan.FromSeconds(5)));
        Task<bool> nextReplay = Replay(next, cancellation.Token);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(waiterPool.Entered.Task.IsCompleted, Is.False);
                Assert.That(nextPool.Entered.Task.IsCompleted, Is.False);
            }
        }
        finally
        {
            cancellation.Cancel();
            await ObserveReplay(ownerReplay);
            await ObserveReplay(nextReplay);
        }
    }

    [Test]
    public async Task Different_connections_can_rent_independently()
    {
        BlockingRentalPool firstPool = new();
        BlockingRentalPool secondPool = new();
        using TraceChainSubscription first = CreateSubscription(Substitute.For<IJsonRpcDuplexClient>(), firstPool);
        using TraceChainSubscription second = CreateSubscription(Substitute.For<IJsonRpcDuplexClient>(), secondPool);
        using CancellationTokenSource cancellation = new();
        Task<bool> firstReplay = Replay(first, cancellation.Token);
        Task<bool> secondReplay = Replay(second, cancellation.Token);
        try
        {
            await Task.WhenAll(firstPool.Entered.Task, secondPool.Entered.Task).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            cancellation.Cancel();
            await ObserveReplay(firstReplay);
            await ObserveReplay(secondReplay);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Only_closed_connection_send_disposal_is_translated_to_cancellation(bool closed)
    {
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        client.IsClosed.Returns(closed);
        client.SendJsonRpcResult(Arg.Any<JsonRpcResult>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<int>(new ObjectDisposedException("socket")));
        using TraceChainSubscription subscription = CreateSubscription(client, new BlockingRentalPool());

        if (closed)
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await subscription.SendAsync(new TraceChainBlock(1, TestItem.KeccakA, []), CancellationToken.None));
        else
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await subscription.SendAsync(new TraceChainBlock(1, TestItem.KeccakA, []), CancellationToken.None));
    }

    private static TraceChainSubscription CreateSubscription(IJsonRpcDuplexClient client, BlockingRentalPool pool)
    {
        TraceChainSubscription subscription = new(client, Substitute.For<ISubscriptionRegistration>(), LimboTraceLogger.Instance,
            static (_, _) => Task.CompletedTask);
        subscription.ConfigureRental(pool, static _ => throw new AssertionException("No rental should succeed."));
        return subscription;
    }

    private static Task<bool> Replay(TraceChainSubscription subscription, CancellationToken token) =>
        subscription.ReplayBlockAsync(static () => Build.A.Block.WithTransactions(Build.A.Transaction.TestObject).TestObject, false, new TraceChainOptions(), new GethTraceOptions(), token);

    private static async Task ObserveReplay(Task<bool> replay)
    {
        try
        {
            await replay.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
            // Every blocked test replay is cancelled during cleanup.
        }
        catch (InvalidOperationException)
        {
            // The test pool fails instead of producing a module.
        }
    }

    private sealed class BlockingRentalPool : IExclusiveRpcModulePool
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SupportsExclusiveRental => true;

        public async ValueTask<IRpcModule> RentExclusive(CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            throw new InvalidOperationException("Test rental failure.");
        }
    }
}
