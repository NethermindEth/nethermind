// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.JsonRpc.WebSockets;
using Nethermind.Core.Memory;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Sockets;
using NSubstitute;
using NSubstitute.Core;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public class JsonRpcSocketsClientTests
{
    private readonly GCKeeper _keeper = new(NoGCStrategy.Instance, NullLogManager.Instance);

    [OneTimeTearDown]
    public void DisposeKeeper() => _keeper.Dispose();

    private JsonRpcService.StreamingContext CreateStreamingContext(int id = 42) => new(
        new JsonRpcService(NullModuleProvider.Instance, NullLogManager.Instance, new JsonRpcConfig(), _keeper),
        new JsonRpcRequest { Id = new JsonRpcId((long)id), Method = "trace_call" }, "trace_call");

    [TestCase(false, TestName = "Single response")]
    [TestCase(true, TestName = "Batch response")]
    public async Task Socket_sink_writes_response_with_one_message_boundary(bool isBatch)
    {
        using SocketSinkFixture fixture = CreateSocketSink();

        if (isBatch)
        {
            await fixture.Sink.BeginBatchAsync(CancellationToken.None);
            await fixture.Sink.WriteBatchItemAsync(new JsonRpcSuccessResponse { Id = 1, Result = "0x1" }, new RpcReport("eth_blockNumber", 1, true), CancellationToken.None);
            await fixture.Sink.WriteBatchItemAsync(new JsonRpcSuccessResponse { Id = 2, Result = "0x2" }, new RpcReport("eth_chainId", 1, true), CancellationToken.None);
            await fixture.Sink.EndBatchAsync(CancellationToken.None);
        }
        else
        {
            await fixture.Sink.WriteSingleAsync(new JsonRpcSuccessResponse { Id = 1, Result = "0x1" }, new RpcReport("eth_blockNumber", 1, true), CancellationToken.None);
        }

        byte[] response = fixture.Stream.ToArray();
        if (isBatch)
        {
            Assert.That(response[0], Is.EqualTo((byte)'['));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.AsSpan().Count((byte)'\n'), Is.EqualTo(1));
            Assert.That(fixture.Sink.BytesWritten, Is.EqualTo(response.Length));
        }
    }

    [Test]
    public async Task TraceChain_activates_only_after_complete_acknowledgement([Values] bool batch)
    {
        using SocketSinkFixture socket = CreateSocketSink();
        bool completeAcknowledgement = false;
        using PendingChainFixture pending = new(_ =>
        {
            byte[] bytes = socket.Stream.ToArray();
            completeAcknowledgement = bytes.Length > 0 && bytes[^1] == (byte)'\n';
            return Task.CompletedTask;
        });
        if (batch)
        {
            await socket.Sink.BeginBatchAsync(CancellationToken.None);
            await socket.Sink.WriteBatchItemAsync(pending.Response, default, CancellationToken.None);
            pending.Response.Dispose();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pending.Started.Task.IsCompleted, Is.False);
                Assert.That(pending.Released.Task.IsCompleted, Is.False);
            }
            await socket.Sink.EndBatchAsync(CancellationToken.None);
        }
        else
        {
            await socket.Sink.WriteSingleAsync(pending.Response, default, CancellationToken.None);
            pending.Response.Dispose();
        }
        await pending.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(completeAcknowledgement, Is.True);
            Assert.That(pending.ReturnCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task TraceChain_failed_or_abandoned_batch_never_activates([Values] bool failNextItem)
    {
        using SocketSinkFixture socket = CreateSocketSink();
        using PendingChainFixture pending = new(_ => Task.CompletedTask);
        await socket.Sink.BeginBatchAsync(CancellationToken.None);
        await socket.Sink.WriteBatchItemAsync(pending.Response, default, CancellationToken.None);
        pending.Response.Dispose();
        if (failNextItem)
        {
            using JsonRpcSuccessResponse failed = new() { Result = new FlushingStreamable(0, new InvalidOperationException("failed item")) };
            await Assert.CatchAsync(async () => await socket.Sink.WriteBatchItemAsync(failed, default, CancellationToken.None));
        }
        socket.Sink.Dispose();
        await pending.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending.Started.Task.IsCompleted, Is.False);
            Assert.That(pending.ReturnCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task TraceChain_cancelled_before_activation_returns_lease_once(
        [Values("response", "disconnect", "unsubscribe")] string cancellation)
    {
        using PendingChainFixture pending = new(_ => Task.CompletedTask);
        switch (cancellation)
        {
            case "response": pending.Response.Dispose(); break;
            case "disconnect": pending.Client.Closed += Raise.Event<EventHandler>(pending.Client, EventArgs.Empty); break;
            default: pending.Manager.RemoveSubscription(pending.Client, pending.Response.Data); break;
        }
        pending.Response.Subscription.Activate();
        await pending.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        pending.Response.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending.Started.Task.IsCompleted, Is.False);
            Assert.That(pending.ReturnCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task TraceChain_cancellation_does_not_release_a_still_executing_module()
    {
        TaskCompletionSource exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken replayToken = default;
        using PendingChainFixture pending = new(token =>
        {
            replayToken = token;
            return exit.Task;
        });
        pending.Response.TakeActivation().Activate();
        await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        pending.Response.Subscription.Abort();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replayToken.IsCancellationRequested, Is.True);
            Assert.That(pending.Released.Task.IsCompleted, Is.False);
        }
        exit.SetResult();
        await pending.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(pending.ReturnCount, Is.EqualTo(1));
    }

    [Test]
    public async Task TraceChain_failed_single_acknowledgement_never_activates()
    {
        using FailingMessageStream stream = new() { Failure = new IOException("failed acknowledgement") };
        using SocketSendLock sendLock = new();
        JsonRpcContext context = new(RpcEndpoint.Ws);
        using SocketJsonRpcResponseSink<FailingMessageStream> sink = new(stream, new NullJsonRpcLocalStats(), null, sendLock, context);
        using PendingChainFixture pending = new(_ => Task.CompletedTask);
        await Assert.CatchAsync(async () => await sink.WriteSingleAsync(pending.Response, default, CancellationToken.None));
        pending.Response.Dispose();
        await pending.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(pending.Started.Task.IsCompleted, Is.False);
    }

    [Test]
    public async Task TraceChain_disconnect_after_batch_item_prevents_activation()
    {
        using SocketSinkFixture socket = CreateSocketSink();
        using PendingChainFixture pending = new(_ => Task.CompletedTask);
        await socket.Sink.BeginBatchAsync(CancellationToken.None);
        await socket.Sink.WriteBatchItemAsync(pending.Response, default, CancellationToken.None);
        pending.Response.Dispose();
        pending.Client.Closed += Raise.Event<EventHandler>(pending.Client, EventArgs.Empty);
        await socket.Sink.EndBatchAsync(CancellationToken.None);
        await pending.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(pending.Started.Task.IsCompleted, Is.False);
    }

    [Test]
    public async Task TraceChain_closed_before_lease_transfer_returns_late_lease()
    {
        using PendingChainFixture pending = new(_ => Task.CompletedTask, attachLease: false);
        pending.Client.Closed += Raise.Event<EventHandler>(pending.Client, EventArgs.Empty);
        pending.AttachLease();
        pending.Response.Subscription.Activate();
        await pending.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending.Started.Task.IsCompleted, Is.False);
            Assert.That(pending.ReturnCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task TraceChain_ack_and_notification_use_socket_serialization(
        [Values(RpcEndpoint.Ws, RpcEndpoint.IPC)] RpcEndpoint endpoint, [Values] bool batch)
    {
        using MemoryMessageStream stream = new();
        using TestClient<MemoryMessageStream> client = new(stream, endpoint);
        using SocketSendLock sendLock = new();
        JsonRpcContext context = new(endpoint, client.Client);
        using SocketJsonRpcResponseSink<MemoryMessageStream> sink = new(stream, new NullJsonRpcLocalStats(), null, sendLock, context);
        SubscriptionManager manager = new(new SubscriptionFactory(), new JsonRpcConfig(), LimboLogs.Instance);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using TraceChainSubscription subscription = new(client.Client, manager, LimboLogs.Instance.GetClassLogger<JsonRpcSocketsClientTests>(),
            (notification, token) => notification.SendAsync(new TraceChainBlock(1, TestItem.KeccakA,
                [new TraceChainTransaction(TestItem.KeccakB, new GethLikeTxTrace { Gas = 21_000 }, null)]), token));
        manager.AddSubscription(subscription);
        IRpcModule rented = Substitute.For<IRpcModule>();
        subscription.ConfigureRental(new UnusedRentalPool(), returned =>
        {
            Assert.That(returned, Is.SameAs(rented));
            released.SetResult();
        });
        Assert.That(subscription.OwnLease(rented), Is.True);
        using PendingTraceChainResponse response = new(subscription) { Data = subscription.Id, Id = 7 };
        if (batch)
        {
            await sink.BeginBatchAsync(CancellationToken.None);
            await sink.WriteBatchItemAsync(response, default, CancellationToken.None);
            response.Dispose();
            await sink.EndBatchAsync(CancellationToken.None);
        }
        else await sink.WriteSingleAsync(response, default, CancellationToken.None);
        await released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        string[] messages = Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(messages, Has.Length.EqualTo(2));
        using JsonDocument acknowledgement = JsonDocument.Parse(messages[0]);
        using JsonDocument notification = JsonDocument.Parse(messages[1]);
        JsonElement ack = batch ? acknowledgement.RootElement[0] : acknowledgement.RootElement;
        JsonElement payload = notification.RootElement.GetProperty("params");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ack.GetProperty("id").GetInt32(), Is.EqualTo(7));
            Assert.That(ack.GetProperty("result").GetString(), Is.EqualTo(subscription.Id));
            Assert.That(notification.RootElement.GetProperty("method").GetString(), Is.EqualTo("debug_subscription"));
            Assert.That(notification.RootElement.TryGetProperty("id", out _), Is.False);
            Assert.That(payload.GetProperty("subscription").GetString(), Is.EqualTo(subscription.Id));
            Assert.That(payload.GetProperty("result").GetProperty("block").GetString(), Is.EqualTo("0x1"));
            Assert.That(payload.GetProperty("result").GetProperty("traces")[0].GetProperty("result").GetProperty("gas").GetInt32(), Is.EqualTo(21_000));
        }
    }

    [Test]
    public async Task TraceChain_unsubscribe_finishes_started_notification_and_preserves_connection()
    {
        using GatedMessageStream stream = new();
        using TestClient<GatedMessageStream> client = new(stream);
        SubscriptionManager manager = new(new SubscriptionFactory(), new JsonRpcConfig(), LimboLogs.Instance);
        using TraceChainSubscription subscription = new(client.Client, manager, LimboLogs.Instance.GetClassLogger<JsonRpcSocketsClientTests>(),
            (notification, token) => notification.SendAsync(new TraceChainBlock(1, TestItem.KeccakA, []), token));
        manager.AddSubscription(subscription);
        try
        {
            subscription.Activate();
            await stream.EndOfMessageEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool removed = manager.RemoveSubscription(client.Client, subscription.Id);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(removed, Is.True);
                Assert.That(subscription.Completion.IsCompleted, Is.False, "unsubscribe must not truncate an in-flight message");
            }
            stream.AllowEndOfMessage.SetResult();
            await subscription.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            using JsonRpcResult reply = JsonRpcResult.Single(new JsonRpcSuccessResponse { Id = 2, Result = true }, default);
            await client.Client.SendJsonRpcResult(reply).WaitAsync(TimeSpan.FromSeconds(5));
            string[] messages = Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.That(messages, Has.Length.EqualTo(2));
            using JsonDocument notification = JsonDocument.Parse(messages[0]);
            using JsonDocument unsubscribe = JsonDocument.Parse(messages[1]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(notification.RootElement.GetProperty("method").GetString(), Is.EqualTo("debug_subscription"));
                Assert.That(unsubscribe.RootElement.GetProperty("result").GetBoolean(), Is.True);
            }
        }
        finally
        {
            stream.AllowEndOfMessage.TrySetResult();
            subscription.Abort();
            await subscription.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task TraceChain_cancellation_callbacks_run_without_the_lifecycle_lock()
    {
        using ManualResetEventSlim releaseCallback = new();
        TaskCompletionSource callbackEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource exitReplay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = default;
        using PendingChainFixture pending = new(token =>
        {
            registration = token.Register(() =>
            {
                callbackEntered.TrySetResult();
                releaseCallback.Wait(TimeSpan.FromSeconds(10));
            });
            return exitReplay.Task;
        });
        try
        {
            pending.Response.TakeActivation().Activate();
            await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task disposing = Task.Run(pending.Response.Subscription.Abort);
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool disposed = await Task.Run(() => pending.Response.Subscription.IsDisposed).WaitAsync(TimeSpan.FromSeconds(5));
            await disposing.WaitAsync(TimeSpan.FromSeconds(5));
            exitReplay.SetResult();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(disposed, Is.True);
                Assert.That(pending.Released.Task.IsCompleted, Is.False, "CTS and lease outlive cancellation callbacks");
            }
        }
        finally
        {
            releaseCallback.Set();
            exitReplay.TrySetResult();
        }
        await pending.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        registration.Dispose();
        Assert.That(pending.ReturnCount, Is.EqualTo(1));
    }

    private sealed class UnusedRentalPool : IExclusiveRpcModulePool
    {
        public bool SupportsExclusiveRental => true;
        public ValueTask<IRpcModule> RentExclusive(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class PendingChainFixture : IDisposable
    {
        internal IJsonRpcDuplexClient Client { get; } = Substitute.For<IJsonRpcDuplexClient>();
        internal SubscriptionManager Manager { get; } = new(new SubscriptionFactory(), new JsonRpcConfig(), LimboLogs.Instance);
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal PendingTraceChainResponse Response { get; }
        internal int ReturnCount;
        private readonly IRpcModule _rented = Substitute.For<IRpcModule>();

        internal PendingChainFixture(Func<CancellationToken, Task> produce, bool attachLease = true)
        {
            Client.Id.Returns(Guid.NewGuid().ToString());
            TraceChainSubscription subscription = new(Client, Manager, LimboLogs.Instance.GetClassLogger<PendingChainFixture>(), async (_, token) =>
            {
                Task producing = produce(token);
                Started.SetResult();
                await producing;
            });
            Manager.AddSubscription(subscription);
            Response = new PendingTraceChainResponse(subscription) { Data = subscription.Id, Id = 1 };
            subscription.ConfigureRental(new UnusedRentalPool(), ReturnRental);
            if (attachLease) AttachLease();
        }

        internal void AttachLease()
        {
            if (!Response.Subscription.OwnLease(_rented)) ReturnRental(_rented);
        }

        private void ReturnRental(IRpcModule rented)
        {
            Assert.That(rented, Is.SameAs(_rented));
            Interlocked.Increment(ref ReturnCount);
            Released.TrySetResult();
        }

        public void Dispose()
        {
            Response.Dispose();
            Response.Subscription.Abort();
            Manager.RemoveClientSubscriptions(Client);
        }
    }

    [TestCase(RpcEndpoint.Ws, true)]
    [TestCase(RpcEndpoint.IPC, false)]
    public async Task Socket_sink_response_limit_stop_depends_on_authentication(RpcEndpoint endpoint, bool expectedStopRequested)
    {
        using SocketSinkFixture fixture = CreateSocketSink(endpoint, maxBatchResponseBodySize: 1);

        await fixture.Sink.BeginBatchAsync(CancellationToken.None);
        await fixture.Sink.WriteBatchItemAsync(new JsonRpcSuccessResponse { Id = 1, Result = "0x1" }, new RpcReport("eth_blockNumber", 1, true), CancellationToken.None);

        Assert.That(fixture.Sink.StopRequested, Is.EqualTo(expectedStopRequested));

        await fixture.Sink.EndBatchAsync(CancellationToken.None);
    }

    private static IEnumerable<TestCaseData> WebSocketFrameCases()
    {
        yield return new TestCaseData(null, (Func<object>)(static () => "0x1")).Returns(1).SetName("Small single response");
        yield return new TestCaseData(3, (Func<object>)(static () => "0x1")).Returns(1).SetName("Small batch response");
        yield return new TestCaseData(null, (Func<object>)(static () => new FlushingStreamable(chunks: 4))).Returns(5).SetName("Flushing single response");
        yield return new TestCaseData(3, (Func<object>)(static () => new FlushingStreamable(chunks: 2))).Returns(7).SetName("Flushing batch response");
        yield return new TestCaseData(4, (Func<object>)(static () => new string('x', 20_000))).Returns(6).SetName("Large batch response");
    }

    [TestCaseSource(nameof(WebSocketFrameCases))]
    public async Task<int> WebSocket_response_ends_on_its_last_data_frame(int? batchItems, Func<object> result)
    {
        RecordingWebSocket socket = new();
        using WebSocketMessageStream webSocketStream = new(socket, LimboLogs.Instance);
        using SocketSendLock webSocketSendLock = new();
        long bytesWritten = await WriteSocketResponseAsync(webSocketStream, RpcEndpoint.Ws, webSocketSendLock, batchItems, result, CancellationToken.None);
        using MemoryMessageStream ipcStream = new();
        using SocketSendLock ipcSendLock = new();
        await WriteSocketResponseAsync(ipcStream, RpcEndpoint.IPC, ipcSendLock, batchItems, result, CancellationToken.None);

        (int Length, bool EndOfMessage)[] frames = socket.Frames.Select(static frame => (frame.Payload.Length, frame.EndOfMessage)).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frames, Has.None.Matches<(int Length, bool EndOfMessage)>(static frame => frame.Length == 0));
            Assert.That(Array.FindIndex(frames, static frame => frame.EndOfMessage), Is.EqualTo(frames.Length - 1));
            Assert.That(bytesWritten, Is.EqualTo(frames.Sum(static frame => frame.Length)));
            Assert.That(Encoding.UTF8.GetString(ipcStream.ToArray()), Is.EqualTo(Encoding.UTF8.GetString(socket.Frames.SelectMany(static frame => frame.Payload).ToArray()) + "\n"),
                "both transports carry the same bytes, IPC ending the message with a newline");
        }

        return frames.Length;
    }

    [Test]
    public async Task WebSocket_end_of_message_send_is_cancelled_with_the_request([Values(null, 2)] int? batchItems)
    {
        RecordingWebSocket socket = new() { BlockEndOfMessage = true };
        using WebSocketMessageStream stream = new(socket, LimboLogs.Instance);
        using SocketSendLock sendLock = new();
        using CancellationTokenSource request = new();

        // Cancelled once the end-of-message send blocks: a timer can fire before the write has taken the lock.
        Task write = WriteSocketResponseAsync(stream, RpcEndpoint.Ws, sendLock, batchItems, static () => "0x1", request.Token).AsTask();
        await socket.EndOfMessageEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await request.CancelAsync();

        await Assert.CatchAsync<OperationCanceledException>(async () => await write.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(sendLock.IsFaulted, Is.True, "a cancelled send may have left part of the message on the connection");
    }

    private static async ValueTask<long> WriteSocketResponseAsync<TStream>(
        TStream stream, RpcEndpoint endpoint, SocketSendLock sendLock, int? batchItems, Func<object> result, CancellationToken cancellationToken)
        where TStream : Stream, IMessageBorderPreservingStream
    {
        using SocketJsonRpcResponseSink<TStream> sink = new(stream, new NullJsonRpcLocalStats(), null, sendLock, new JsonRpcContext(endpoint));
        if (batchItems is not { } items)
        {
            using JsonRpcSuccessResponse response = new() { Id = 1, Result = result() };
            await sink.WriteSingleAsync(response, default, cancellationToken);
            return sink.BytesWritten;
        }

        await sink.BeginBatchAsync(cancellationToken);
        for (int i = 0; i < items; i++)
        {
            using JsonRpcSuccessResponse response = new() { Id = i, Result = result() };
            await sink.WriteBatchItemAsync(response, default, cancellationToken);
        }
        await sink.EndBatchAsync(cancellationToken);
        return sink.BytesWritten;
    }

    private static SocketSinkFixture CreateSocketSink(RpcEndpoint endpoint = RpcEndpoint.Ws, long maxBatchResponseBodySize = 10_000)
    {
        MemoryMessageStream stream = new();
        SocketSendLock sendLock = new();
        SocketJsonRpcResponseSink<MemoryMessageStream> sink = new(stream, new NullJsonRpcLocalStats(), maxBatchResponseBodySize, sendLock, new JsonRpcContext(endpoint));
        return new SocketSinkFixture(stream, sendLock, sink);
    }

    private readonly record struct SocketSinkFixture(MemoryMessageStream Stream, SocketSendLock SendLock, SocketJsonRpcResponseSink<MemoryMessageStream> Sink) : IDisposable
    {
        public void Dispose()
        {
            Sink.Dispose();
            SendLock.Dispose();
            Stream.Dispose();
        }
    }

    [Test]
    public async Task WebSocket_timeout_replaces_uncommitted_result_or_fails_receive_loop([Values] bool committed, [Values] bool batch)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        using Socket clientSocket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await clientSocket.ConnectAsync(listener.LocalEndPoint!, deadline.Token);
        using Socket serverSocket = await listener.AcceptAsync(deadline.Token);
        using WebSocket clientWebSocket = WebSocket.CreateFromStream(new NetworkStream(clientSocket, ownsSocket: true), isServer: false, subProtocol: null, TimeSpan.Zero);
        using WebSocket serverWebSocket = WebSocket.CreateFromStream(new NetworkStream(serverSocket, ownsSocket: true), isServer: true, subProtocol: null, TimeSpan.Zero);
        IJsonRpcProcessor processor = Substitute.For<IJsonRpcProcessor>();
        int requests = 0;
        TaskCompletionSource prefixWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource failWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource failureObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource allowTeardown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        processor.ProcessAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<JsonRpcContext>(), Arg.Any<IJsonRpcResponseSink>(),
            Arg.Any<JsonRpcProcessingOptions>(), Arg.Any<CancellationToken>()).Returns(Respond);
        async ValueTask Respond(CallInfo call)
        {
            requests++;
            using JsonRpcSuccessResponse response = new()
            {
                Id = requests,
                Result = requests == 1 ? new TimedOutStreamable(committed, committed ? async () =>
                {
                    prefixWritten.SetResult();
                    await failWrite.Task.WaitAsync(deadline.Token);
                }
                : null) : "ok",
                Streaming = CreateStreamingContext(requests)
            };
            IJsonRpcResponseSink sink = call.Arg<IJsonRpcResponseSink>();
            CancellationToken token = call.Arg<CancellationToken>();
            try
            {
                if (batch)
                {
                    await sink.BeginBatchAsync(token);
                    await sink.WriteBatchItemAsync(response, new RpcReport("trace_call", 0, true), token);
                    await sink.EndBatchAsync(token);
                }
                else await sink.WriteSingleAsync(response, new RpcReport("trace_call", 0, true), token);
            }
            catch (OperationCanceledException) when (committed)
            {
                // Hold worker teardown back after releasing the send lock to expose queued senders.
                ((IDisposable)sink).Dispose();
                failureObserved.SetResult();
                await allowTeardown.Task.WaitAsync(deadline.Token);
                throw;
            }
        }
        using TestClient<WebSocketMessageStream> server = new(new WebSocketMessageStream(serverWebSocket, LimboLogs.Instance), RpcEndpoint.Ws, processor);
        Task receiveLoop = server.Client.ReceiveLoopAsync(deadline.Token);
        try
        {
            await clientWebSocket.SendAsync("{}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, deadline.Token);
            if (committed)
            {
                await prefixWritten.Task.WaitAsync(deadline.Token);
                using JsonRpcResult notification = JsonRpcResult.Single(new JsonRpcSuccessResponse { Result = "notification" }, default);
                Task<int> queuedSend = server.Client.SendJsonRpcResult(notification, deadline.Token);
                Assert.That(queuedSend.IsCompleted, Is.False);
                failWrite.SetResult();
                await failureObserved.Task.WaitAsync(deadline.Token);
                await Assert.ThrowsAsync<IOException>(async () => await queuedSend.WaitAsync(deadline.Token));
                await Assert.ThrowsAsync<IOException>(async () => await server.Client.SendJsonRpcResult(notification, deadline.Token));
                allowTeardown.SetResult();
                await Assert.CatchAsync<OperationCanceledException>(async () => await receiveLoop.WaitAsync(deadline.Token));
                Assert.That(deadline.IsCancellationRequested, Is.False, "the execution timeout must fail the worker, not the test deadline");
                serverWebSocket.Abort();
                await Assert.CatchAsync<WebSocketException>(async () => await ReadMessage());
            }
            else
            {
                using JsonDocument error = JsonDocument.Parse(await ReadMessage());
                Assert.That((batch ? error.RootElement[0] : error.RootElement).GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.Timeout));
                await clientWebSocket.SendAsync("{}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, deadline.Token);
                using JsonDocument success = JsonDocument.Parse(await ReadMessage());
                Assert.That((batch ? success.RootElement[0] : success.RootElement).GetProperty("result").GetString(), Is.EqualTo("ok"));
            }
        }
        finally
        {
            await deadline.CancelAsync();
            serverWebSocket.Abort();
            await receiveLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Assert.That(receiveLoop.Exception?.InnerException, Is.Null.Or.InstanceOf<OperationCanceledException>());
        }

        async Task<string> ReadMessage()
        {
            using MemoryStream body = new();
            byte[] buffer = new byte[4096];
            ValueWebSocketReceiveResult read;
            do
            {
                read = await clientWebSocket.ReceiveAsync(buffer.AsMemory(), deadline.Token);
                body.Write(buffer, 0, read.Count);
            } while (!read.EndOfMessage);
            return Encoding.UTF8.GetString(body.ToArray());
        }
    }

    [Test]
    public async Task Large_socket_response_is_written_only_asynchronously([Values] bool batch)
    {
        using AsyncWriteOnlyMessageStream stream = new();
        using SocketSendLock sendLock = new();

        await WriteSocketResponseAsync(stream, RpcEndpoint.Ws, sendLock, batch ? 2 : null,
            static () => Enumerable.Repeat("0x0102030405060708091011121314151617181920212223242526272829303132", 4096).ToArray(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stream.Length, Is.GreaterThan(4 * 32 * 1024));
            Assert.DoesNotThrow(() => JsonDocument.Parse(stream.ToArray()).Dispose());
        }
    }

    [Test]
    public async Task Socket_response_to_a_caller_that_does_not_read_is_aborted_after_the_send_deadline([Values] bool batch)
    {
        StalledMessageStream stream = new();
        using SocketSendLock sendLock = new(maxUnsentBytes: 64 * 1024 * 1024, sendTimeout: 100);

        Task write = WriteSocketResponseAsync(stream, RpcEndpoint.Ws, sendLock, batch ? 2 : null,
            static () => Enumerable.Repeat("0x0102030405060708091011121314151617181920212223242526272829303132", 1024).ToArray(), CancellationToken.None).AsTask();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(async () => await write.WaitAsync(TimeSpan.FromSeconds(10)), Throws.InstanceOf<SocketSendLimitException>());
            Assert.That(sendLock.IsFaulted, Is.True);
        }
    }

    [Test]
    public async Task Streamed_socket_response_to_a_caller_that_does_not_read_is_aborted_after_the_send_deadline([Values] bool batch)
    {
        StalledMessageStream stream = new();
        using SocketSendLock sendLock = new(maxUnsentBytes: 64 * 1024 * 1024, sendTimeout: 100);

        Task write = WriteSocketResponseAsync(stream, RpcEndpoint.Ws, sendLock, batch ? 2 : null,
            static () => new FlushingStreamable(chunks: 4), CancellationToken.None).AsTask();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(async () => await write.WaitAsync(TimeSpan.FromSeconds(10)), Throws.InstanceOf<SocketSendLimitException>());
            Assert.That(sendLock.IsFaulted, Is.True);
        }
    }

    [Test]
    public async Task Socket_response_above_the_unsent_limit_stops_serialization([Values] bool batch)
    {
        const int items = 64 * 1024;
        int produced = 0;
        using MemoryMessageStream stream = new();
        using SocketSendLock sendLock = new(maxUnsentBytes: 64 * 1024, sendTimeout: 60_000);

        IEnumerable<string> Produce()
        {
            for (int i = 0; i < items; i++)
            {
                produced++;
                yield return "0x0102030405060708091011121314151617181920212223242526272829303132";
            }
        }

        Task write = WriteSocketResponseAsync(stream, RpcEndpoint.Ws, sendLock, batch ? 2 : null, () => Produce(), CancellationToken.None).AsTask();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(async () => await write, Throws.InstanceOf<SocketSendLimitException>());
            Assert.That(produced, Is.LessThan(items / 8));
            Assert.That(sendLock.IsFaulted, Is.True);
            Assert.That(stream.Length, Is.Zero);
        }
    }

    [Test]
    public async Task Streamed_socket_response_above_the_unsent_limit_is_not_flushed([Values] bool batch)
    {
        using MemoryMessageStream stream = new();
        using SocketSendLock sendLock = new(maxUnsentBytes: 1024, sendTimeout: 60_000);

        Task write = WriteSocketResponseAsync(stream, RpcEndpoint.Ws, sendLock, batch ? 2 : null,
            static () => new UnflushedStreamable(chunkSize: 4096), CancellationToken.None).AsTask();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(async () => await write, Throws.InstanceOf<SocketSendLimitException>());
            Assert.That(sendLock.IsFaulted, Is.True);
            Assert.That(stream.Length, Is.Zero);
        }
    }

    [Test]
    public async Task Socket_response_above_the_unsent_limit_faults_the_connection([Values] bool batch)
    {
        using MemoryMessageStream stream = new();
        using SocketSendLock sendLock = new(maxUnsentBytes: 1024, sendTimeout: 60_000);

        Task write = WriteSocketResponseAsync(stream, RpcEndpoint.Ws, sendLock, batch ? 2 : null,
            static () => Enumerable.Repeat("0x0102030405060708091011121314151617181920212223242526272829303132", 1024).ToArray(), CancellationToken.None).AsTask();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(async () => await write, Throws.InstanceOf<IOException>());
            Assert.That(sendLock.IsFaulted, Is.True);
            Assert.That(stream.Length, Is.Zero);
        }
    }

    [Test]
    public async Task Socket_response_within_the_limits_is_sent([Values] bool batch)
    {
        using MemoryMessageStream stream = new();
        using SocketSendLock sendLock = new(maxUnsentBytes: 64 * 1024 * 1024, sendTimeout: 60_000);

        await WriteSocketResponseAsync(stream, RpcEndpoint.Ws, sendLock, batch ? 2 : null,
            static () => Enumerable.Repeat("0x0102030405060708091011121314151617181920212223242526272829303132", 1024).ToArray(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sendLock.IsFaulted, Is.False);
            Assert.DoesNotThrow(() => JsonDocument.Parse(stream.ToArray()).Dispose());
        }
    }

    [Test]
    public async Task Socket_sink_reports_deferred_failure([Values] bool committed, [Values] bool batch)
    {
        using MemoryMessageStream stream = new();
        using SocketSendLock sendLock = new();
        IJsonRpcLocalStats stats = Substitute.For<IJsonRpcLocalStats>();
        stats.IsEnabled.Returns(true);
        using SocketJsonRpcResponseSink<MemoryMessageStream> sink = new(stream, stats, null, sendLock, new JsonRpcContext(RpcEndpoint.Ws));
        using JsonRpcSuccessResponse response = new()
        {
            Result = new TimedOutStreamable(committed),
            Streaming = CreateStreamingContext()
        };
        if (batch) await sink.BeginBatchAsync(CancellationToken.None);
        async Task Write() => await (batch
            ? sink.WriteBatchItemAsync(response, new RpcReport("trace_call", 0, true), CancellationToken.None)
            : sink.WriteSingleAsync(response, new RpcReport("trace_call", 0, true), CancellationToken.None));
        if (committed) await Assert.CatchAsync<OperationCanceledException>(Write);
        else
        {
            await Write();
            if (batch) await sink.EndBatchAsync(CancellationToken.None);
        }
        stats.Received(1).ReportCall(Arg.Is<RpcReport>(report => report.Method == "trace_call" && !report.Success), Arg.Any<long>(), Arg.Any<long?>());
        if (committed)
        {
            sink.Dispose();
            byte[] partial = stream.ToArray();
            using SocketJsonRpcResponseSink<MemoryMessageStream> next = new(stream, stats, null, sendLock, new JsonRpcContext(RpcEndpoint.Ws));
            using JsonRpcSuccessResponse nextResponse = new() { Result = "next" };
            await Assert.ThrowsAsync<IOException>(async () => await next.WriteSingleAsync(nextResponse, default, CancellationToken.None));
            await Assert.ThrowsAsync<IOException>(async () => await next.BeginBatchAsync(CancellationToken.None));
            AssertIncompleteMessageNotExtended(stream, partial);
        }
    }

    [Test]
    public async Task Failed_notification_prevents_further_sends()
    {
        using MemoryMessageStream stream = new();
        using TestClient<MemoryMessageStream> server = new(stream);
        using JsonRpcResult failed = JsonRpcResult.Single(new JsonRpcSuccessResponse { Result = new TimedOutStreamable(true) }, default);
        Exception original = (await Assert.CatchAsync<OperationCanceledException>(async () => await server.Client.SendJsonRpcResult(failed)))!;
        byte[] partial = stream.ToArray();

        using JsonRpcResult next = JsonRpcResult.Single(new JsonRpcSuccessResponse { Result = "next" }, default);
        IOException later = (await Assert.ThrowsAsync<IOException>(async () => await server.Client.SendJsonRpcResult(next)))!;
        Assert.That(later.InnerException, Is.SameAs(original));
        AssertIncompleteMessageNotExtended(stream, partial);
    }

    [Test]
    public async Task Concurrent_disposal_does_not_extend_an_incomplete_notification()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using MemoryMessageStream stream = new();
        using TestClient<MemoryMessageStream> server = new(stream);
        TaskCompletionSource prefixWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource failWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using JsonRpcResult failed = JsonRpcResult.Single(new JsonRpcSuccessResponse
        {
            Result = new TimedOutStreamable(true, async () =>
            {
                prefixWritten.SetResult();
                await failWrite.Task.WaitAsync(deadline.Token);
            })
        }, default);
        int closed = 0;
        server.Client.Closed += (_, _) => Interlocked.Increment(ref closed);

        Task<int> send = server.Client.SendJsonRpcResult(failed);
        await prefixWritten.Task.WaitAsync(deadline.Token);
        byte[] partial = stream.ToArray();

        await Task.WhenAll(Task.Run(server.Client.Dispose), Task.Run(server.Client.Dispose)).WaitAsync(deadline.Token);
        failWrite.SetResult();

        await Assert.CatchAsync(async () => await send.WaitAsync(deadline.Token));
        using JsonRpcResult next = JsonRpcResult.Single(new JsonRpcSuccessResponse { Result = "next" }, default);
        await Assert.CatchAsync(async () => await server.Client.SendJsonRpcResult(next).WaitAsync(deadline.Token));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deadline.IsCancellationRequested, Is.False);
            Assert.That(closed, Is.EqualTo(1));
            AssertIncompleteMessageNotExtended(stream, partial);
        }
    }

    [Test]
    public async Task Missing_notification_response_does_not_fault_the_connection()
    {
        using MemoryMessageStream stream = new();
        using TestClient<MemoryMessageStream> server = new(stream);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await server.Client.SendJsonRpcResult(default));
        using JsonRpcResult next = JsonRpcResult.Single(new JsonRpcSuccessResponse { Result = "next" }, default);

        await server.Client.SendJsonRpcResult(next);

        Assert.That(Encoding.UTF8.GetString(stream.ToArray()), Does.Contain("next"));
    }

    [Test]
    public async Task Failed_notification_terminates_an_idle_receive_loop([Values] bool returnClosed)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
        using PassiveMessageStream stream = new(returnClosed);
        using TestClient<PassiveMessageStream> server = new(stream);
        Task receiver = server.Client.ReceiveLoopAsync(deadline.Token);
        await stream.Receiving.Task.WaitAsync(deadline.Token);
        using JsonRpcResult failed = JsonRpcResult.Single(new JsonRpcSuccessResponse { Result = new TimedOutStreamable(true) }, default);

        OperationCanceledException? failure = await Assert.CatchAsync<OperationCanceledException>(async () => await server.Client.SendJsonRpcResult(failed));
        Exception? stopped = await Assert.CatchAsync(async () => await receiver.WaitAsync(deadline.Token));
        Assert.That(stopped, Is.SameAs(failure));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deadline.IsCancellationRequested, Is.False, "the notification failure must stop the receiver");
            Assert.That(stream.CanWrite, Is.False, "the receive loop must dispose its transport");
        }
    }

    [Test]
    public async Task Notification_failure_before_reaching_the_stream_keeps_the_connection()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using CancellationTokenSource stop = new();
        using FailingMessageStream stream = new();
        using TestClient<FailingMessageStream> server = new(stream);
        Task receiver = server.Client.ReceiveLoopAsync(stop.Token);
        await stream.Receiving.Task.WaitAsync(deadline.Token);
        InvalidOperationException failure = new("serialization failed");
        using JsonRpcResult failed = JsonRpcResult.Single(new JsonRpcSuccessResponse { Result = new FlushingStreamable(chunks: 0, failure) }, default);

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await Assert.CatchAsync(async () => await server.Client.SendJsonRpcResult(failed)), Is.SameAs(failure));
#pragma warning restore NUnit2045
        Assert.That(stream.ToArray(), Is.Empty, "the failure must precede any stream write");

        using JsonRpcResult next = JsonRpcResult.Single(new JsonRpcSuccessResponse { Result = "next" }, default);
        await server.Client.SendJsonRpcResult(next).WaitAsync(deadline.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Encoding.UTF8.GetString(stream.ToArray()), Does.Contain("\"next\"").And.EndsWith("\n"));
            // A faulting notification cancels the receive token before its send returns.
            Assert.That(stream.ReceiveCancelled, Is.False, "nothing reached the stream, so the connection stays open");
        }

        await stop.CancelAsync();
        await Assert.CatchAsync<OperationCanceledException>(async () => await receiver.WaitAsync(deadline.Token));
    }

    /// <param name="failAfter">
    /// Bytes the stream accepts before the reset: none, part of the first write, or after earlier complete writes.
    /// A failed write may have sent a prefix, so every case must end the connection.
    /// </param>
    [Test]
    public async Task Notification_reset_ends_the_receive_loop_with_the_original_exception([Values(0, 1, 3 * 1024)] int failAfter)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using FailingMessageStream stream = new() { FailAfter = failAfter };
        using TestClient<FailingMessageStream> server = new(stream);
        Task receiver = server.Client.ReceiveLoopAsync(deadline.Token);
        await stream.Receiving.Task.WaitAsync(deadline.Token);
        IOException reset = new("reset", new SocketException((int)SocketError.ConnectionReset));
        stream.Failure = reset;
        using JsonRpcResult failed = JsonRpcResult.Single(new JsonRpcSuccessResponse { Result = new FlushingStreamable(chunks: 4) }, default);

        Assert.That(await Assert.CatchAsync(async () => await server.Client.SendJsonRpcResult(failed)), Is.SameAs(reset));
        Exception? stopped = await Assert.CatchAsync(async () => await receiver.WaitAsync(deadline.Token));
        byte[] partial = stream.ToArray();
        stream.Failure = null;
        using JsonRpcResult next = JsonRpcResult.Single(new JsonRpcSuccessResponse { Result = "next" }, default);
        IOException? rejected = await Assert.ThrowsAsync<IOException>(async () => await server.Client.SendJsonRpcResult(next));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped, Is.SameAs(reset), "the receive loop must surface the notification's own failure");
            AssertMatchesIpcDisconnectFilter(stopped);
            Assert.That(rejected!.InnerException, Is.SameAs(reset));
            Assert.That(partial.Length, Is.EqualTo(failAfter));
            Assert.That(stream, Is.SequenceEqualTo(partial), "later sends must not extend the failed message");
        }
    }

    [Test]
    public async Task Queued_response_behind_a_reset_notification_surfaces_the_original_exception()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using FailingMessageStream stream = new() { FailAfter = 1024 };
        TaskCompletionSource workerQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Exception> workerFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IJsonRpcProcessor processor = Substitute.For<IJsonRpcProcessor>();
        processor.ProcessAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<JsonRpcContext>(), Arg.Any<IJsonRpcResponseSink>(),
            Arg.Any<JsonRpcProcessingOptions>(), Arg.Any<CancellationToken>()).Returns(Respond);
        async ValueTask Respond(CallInfo call)
        {
            using JsonRpcSuccessResponse response = new() { Id = 1, Result = "queued" };
            // The notification holds the send lock, so the write is pending on it when the worker is released.
            ValueTask write = call.Arg<IJsonRpcResponseSink>().WriteSingleAsync(response, default, call.Arg<CancellationToken>());
            workerQueued.SetResult();
            try
            {
                await write;
            }
            catch (Exception ex)
            {
                workerFailure.SetResult(ex);
                throw;
            }
        }
        using TestClient<FailingMessageStream> server = new(stream, jsonRpcProcessor: processor);
        Task receiver = server.Client.ReceiveLoopAsync(deadline.Token);
        await stream.Receiving.Task.WaitAsync(deadline.Token);
        TaskCompletionSource prefixWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource failWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IOException reset = new("reset", new SocketException((int)SocketError.ConnectionReset));
        using JsonRpcResult failed = JsonRpcResult.Single(new JsonRpcSuccessResponse
        {
            Result = new FlushingStreamable(chunks: 4, beforeChunk: async i =>
            {
                if (i != 1) return;
                prefixWritten.SetResult();
                await failWrite.Task.WaitAsync(deadline.Token);
                stream.Failure = reset;
            })
        }, default);

        Task<int> send = server.Client.SendJsonRpcResult(failed);
        await prefixWritten.Task.WaitAsync(deadline.Token);
        await server.Client.ProcessAsync(new ArraySegment<byte>("{}"u8.ToArray()), deadline.Token);
        await workerQueued.Task.WaitAsync(deadline.Token);
        failWrite.SetResult();

        Assert.That(await Assert.CatchAsync(async () => await send.WaitAsync(deadline.Token)), Is.SameAs(reset));
        Exception? stopped = await Assert.CatchAsync(async () => await receiver.WaitAsync(deadline.Token));
        Exception rejected = await workerFailure.Task.WaitAsync(deadline.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejected, Is.InstanceOf<IOException>().With.InnerException.SameAs(reset), "the queued worker is rejected by the faulted lock");
            Assert.That(stopped, Is.SameAs(reset), "a queued sender's rejection must not hide the reset");
            AssertMatchesIpcDisconnectFilter(stopped);
        }
    }

    [Test]
    public void Request_that_is_not_queued_returns_its_buffer()
    {
        // Rents land in ArrayPool<byte>.Shared's 1 KiB bucket; on one thread, the last array returned there is the next one rented.
        const int size = 1000;
        using JsonRpcSocketsClient<WebSocketMessageStream> client = new(
            "test",
            new WebSocketMessageStream(Substitute.For<WebSocket>(), LimboLogs.Instance),
            RpcEndpoint.Ws,
            Substitute.For<IJsonRpcProcessor>(),
            Substitute.For<IJsonRpcLocalStats>(),
            new EthereumJsonSerializer());
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        byte[] pooled = ArrayPool<byte>.Shared.Rent(size);
        ArrayPool<byte>.Shared.Return(pooled);

        Task processing = client.ProcessAsync(new ArraySegment<byte>(new byte[size]), cancelled.Token);
        byte[] next = ArrayPool<byte>.Shared.Rent(size);
        ArrayPool<byte>.Shared.Return(next);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(processing.IsCanceled, Is.True);
            Assert.That(next, Is.SameAs(pooled), "the request buffer was not returned to the pool");
        }
    }

    /// <summary>The filter <c>JsonRpcIpcRunner</c> uses to log a client reset as a disconnect.</summary>
    private static void AssertMatchesIpcDisconnectFilter(Exception? exception) =>
        Assert.That(exception is IOException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionReset } }, Is.True);

    [Test]
    public async Task Socket_batch_item_failure_faults_before_disposal()
    {
        using SocketSinkFixture fixture = CreateSocketSink();
        InvalidOperationException failure = new("item failed");
        await fixture.Sink.BeginBatchAsync(CancellationToken.None);
        using JsonRpcSuccessResponse failing = new() { Result = new FlushingStreamable(chunks: 0, failure) };

        Assert.That(await Assert.CatchAsync(async () => await fixture.Sink.WriteBatchItemAsync(failing, default, CancellationToken.None)), Is.SameAs(failure));
        Exception? beforeDisposal = fixture.SendLock.Failure;
        fixture.Sink.Dispose();
        byte[] partial = fixture.Stream.ToArray();
        JsonRpcContext context = new(RpcEndpoint.Ws);
        using SocketJsonRpcResponseSink<MemoryMessageStream> next = new(fixture.Stream, new NullJsonRpcLocalStats(), null, fixture.SendLock, context);
        using JsonRpcSuccessResponse nextResponse = new() { Result = "next" };
        IOException? rejected = await Assert.ThrowsAsync<IOException>(async () => await next.WriteSingleAsync(nextResponse, default, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(beforeDisposal, Is.SameAs(failure), "the item failure must fault the lock itself, not rely on disposal");
            Assert.That(fixture.SendLock.Failure, Is.SameAs(failure), "disposal must not replace the item failure");
            Assert.That(rejected!.InnerException, Is.SameAs(failure));
            Assert.That(partial, Is.Empty);
            Assert.That(fixture.Stream, Is.SequenceEqualTo(partial));
        }
    }

    [Test]
    public async Task Socket_sends_after_unsent_failure_and_cancelled_flush_are_complete()
    {
        using SocketSinkFixture fixture = CreateSocketSink();
        InvalidOperationException failure = new("unsent");
        using JsonRpcSuccessResponse failing = new() { Result = new FlushingStreamable(chunks: 0, failure) };
        Assert.That(await Assert.CatchAsync(async () => await fixture.Sink.WriteSingleAsync(failing, default, CancellationToken.None)), Is.SameAs(failure));

        using JsonRpcSuccessResponse first = new() { Id = 1, Result = "0x1" };
        await fixture.Sink.WriteSingleAsync(first, default, CancellationToken.None);
        fixture.SendLock.GetWriter(fixture.Stream, new StreamPipeWriterOptions(), 0).CancelPendingFlush();

        using JsonRpcSuccessResponse second = new() { Id = 2, Result = "0x2" };
        using JsonRpcSuccessResponse third = new() { Id = 3, Result = "0x3" };
        await fixture.Sink.BeginBatchAsync(CancellationToken.None);
        await fixture.Sink.WriteBatchItemAsync(second, default, CancellationToken.None);
        await fixture.Sink.WriteBatchItemAsync(third, default, CancellationToken.None);
        await fixture.Sink.EndBatchAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.SendLock.IsFaulted, Is.False);
            Assert.That(Encoding.UTF8.GetString(fixture.Stream.ToArray()), Is.EqualTo(
                "{\"jsonrpc\":\"2.0\",\"result\":\"0x1\",\"id\":1}\n" +
                "[{\"jsonrpc\":\"2.0\",\"result\":\"0x2\",\"id\":2},{\"jsonrpc\":\"2.0\",\"result\":\"0x3\",\"id\":3}]\n"));
            Assert.That(fixture.Sink.BytesWritten, Is.EqualTo(fixture.Stream.Length));
        }
    }

    [Test]
    public async Task Socket_sends_after_response_writer_is_completed()
    {
        using SocketSinkFixture fixture = CreateSocketSink();
        using JsonRpcSuccessResponse first = new() { Id = 1, Result = "0x1" };
        await fixture.Sink.WriteSingleAsync(first, default, CancellationToken.None);
        await fixture.SendLock.GetWriter(fixture.Stream, new StreamPipeWriterOptions(leaveOpen: true), 0).CompleteAsync();

        using JsonRpcSuccessResponse second = new() { Id = 2, Result = "0x2" };
        await fixture.Sink.WriteSingleAsync(second, default, CancellationToken.None);

        Assert.That(Encoding.UTF8.GetString(fixture.Stream.ToArray()), Is.EqualTo(
            "{\"jsonrpc\":\"2.0\",\"result\":\"0x1\",\"id\":1}\n" +
            "{\"jsonrpc\":\"2.0\",\"result\":\"0x2\",\"id\":2}\n"));
    }

    [Test]
    public async Task Disposing_send_lock_completes_the_writer_unless_a_send_holds_it([Values] bool sendInFlight)
    {
        using MemoryMessageStream stream = new();
        using SocketSendLock sendLock = new();
        CountingStreamPipeWriter writer = sendLock.GetWriter(stream, new StreamPipeWriterOptions(leaveOpen: true), 0);
        await writer.WriteAsync(new byte[] { 1 });
        writer.Write(new byte[] { 2 });
        if (sendInFlight) await sendLock.WaitAsync(CancellationToken.None);

        sendLock.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(writer.IsCompleted, Is.EqualTo(!sendInFlight));
            Assert.That(stream.ToArray(), Is.EqualTo(new byte[] { 1 }), "unflushed data must not be written on dispose");
        }
        if (sendInFlight)
        {
            sendLock.Release();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(writer.IsCompleted, Is.True);
                Assert.That(stream.ToArray(), Is.EqualTo(new byte[] { 1 }), "deferred disposal must not flush either");
            }
        }
    }

    [Test]
    public async Task Disposing_send_lock_drains_queued_senders_before_completing_writer([Values] bool cancelWaiter)
    {
        using MemoryMessageStream stream = new();
        using SocketSendLock sendLock = new();
        using CancellationTokenSource cancellation = new();
        await sendLock.WaitAsync(CancellationToken.None);
        CountingStreamPipeWriter writer = sendLock.GetWriter(stream, new StreamPipeWriterOptions(leaveOpen: true), 0);
        Task queued = sendLock.WaitAsync(cancellation.Token).AsTask();

        sendLock.Dispose();
        sendLock.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.IsCompleted, Is.False);
            Assert.That(writer.IsCompleted, Is.False);
        }
        if (cancelWaiter)
        {
            cancellation.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await queued.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.That(writer.IsCompleted, Is.False);
        }
        sendLock.Release();
        if (!cancelWaiter)
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await queued.WaitAsync(TimeSpan.FromSeconds(5)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(writer.IsCompleted, Is.True);
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await sendLock.WaitAsync(CancellationToken.None));
        }
    }

    [Test]
    public async Task Abandoned_socket_batch_faults_the_connection([Values] bool flushed)
    {
        using SocketSinkFixture fixture = CreateSocketSink();
        await fixture.Sink.BeginBatchAsync(CancellationToken.None);
        // A full response buffer is flushed before the next item is written.
        using JsonRpcSuccessResponse first = new() { Id = 1, Result = flushed ? new string('x', 32 * 1024) : "0x1" };
        using JsonRpcSuccessResponse second = new() { Id = 2, Result = "0x2" };
        await fixture.Sink.WriteBatchItemAsync(first, default, CancellationToken.None);
        await fixture.Sink.WriteBatchItemAsync(second, default, CancellationToken.None);
        byte[] partial = fixture.Stream.ToArray();

        // The processor stops between items, for example when the request is cancelled, and never ends the batch.
        fixture.Sink.Dispose();

        JsonRpcContext context = new(RpcEndpoint.Ws);
        using SocketJsonRpcResponseSink<MemoryMessageStream> next = new(fixture.Stream, new NullJsonRpcLocalStats(), null, fixture.SendLock, context);
        using JsonRpcSuccessResponse nextResponse = new() { Result = "next" };
        await Assert.ThrowsAsync<IOException>(async () => await next.WriteSingleAsync(nextResponse, default, CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(async () => await next.BeginBatchAsync(CancellationToken.None));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Encoding.UTF8.GetString(partial), flushed ? Does.StartWith("[{") : Is.Empty);
            AssertIncompleteMessageNotExtended(fixture.Stream, partial);
        }
    }

    /// <summary>Writes <c>chunks</c> flushed 1 KiB chunks of a JSON string, then optionally fails before flushing more.</summary>
    private sealed class FlushingStreamable(int chunks, Exception? failure = null, Func<int, Task>? beforeChunk = null) : IStreamableResult
    {
        public async ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken)
        {
            writer.Write("\""u8);
            for (int i = 0; i < chunks; i++)
            {
                if (beforeChunk is not null) await beforeChunk(i);
                writer.Write(Encoding.UTF8.GetBytes(new string('x', 1024)));
                await writer.FlushAsync(cancellationToken);
            }
            writer.Write("unsent-tail"u8);
            if (failure is not null) throw failure;
            writer.Write("\""u8);
        }
    }

    /// <summary>A stream that accepts <see cref="FailAfter"/> bytes, then throws <see cref="Failure"/> when it is set.</summary>
    private sealed class FailingMessageStream : MemoryMessageStream, IMessageBorderPreservingStream
    {
        internal TaskCompletionSource Receiving { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Exception? Failure { get; set; }
        internal long FailAfter { get; init; }

        internal bool ReceiveCancelled { get; private set; }

        async ValueTask<ReceiveResult> IMessageBorderPreservingStream.ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            await using CancellationTokenRegistration registration = cancellationToken.Register(() => ReceiveCancelled = true);
            Receiving.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new ReceiveResult { Closed = true };
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Failure is not null && Length + count > FailAfter)
            {
                base.Write(buffer, offset, (int)Math.Max(0, FailAfter - Length));
                throw Failure;
            }
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);

        public override void WriteByte(byte value) => Write([value], 0, 1);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }
    }

    private sealed class UnflushedStreamable(int chunkSize) : IStreamableResult
    {
        public async ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken)
        {
            writer.Write("\""u8);
            writer.Write(Encoding.UTF8.GetBytes(new string('x', chunkSize)));
            await writer.FlushAsync(cancellationToken);
            writer.Write("\""u8);
        }
    }

    private sealed class GatedMessageStream : MemoryMessageStream, IMessageBorderPreservingStream
    {
        internal TaskCompletionSource EndOfMessageEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllowEndOfMessage { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        async ValueTask<int> IMessageBorderPreservingStream.WriteEndOfMessageAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            EndOfMessageEntered.TrySetResult();
            await AllowEndOfMessage.Task.WaitAsync(cancellationToken);
            return await base.WriteEndOfMessageAsync(data, cancellationToken);
        }
    }

    private sealed class StalledMessageStream : MemoryMessageStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            await Task.Delay(Timeout.Infinite, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private sealed class AsyncWriteOnlyMessageStream : MemoryMessageStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Synchronous write");

        public override void Write(ReadOnlySpan<byte> buffer) => throw new InvalidOperationException("Synchronous write");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            base.Write(buffer.ToArray(), 0, buffer.Length);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PassiveMessageStream(bool returnClosed) : MemoryMessageStream, IMessageBorderPreservingStream
    {
        internal TaskCompletionSource Receiving { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        async ValueTask<ReceiveResult> IMessageBorderPreservingStream.ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            Receiving.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException) when (returnClosed)
            {
                return new ReceiveResult { Closed = true };
            }
            return new ReceiveResult { Closed = true };
        }
    }

    private sealed class RecordingWebSocket : WebSocket
    {
        public List<(byte[] Payload, bool EndOfMessage)> Frames { get; } = [];
        public bool BlockEndOfMessage { get; init; }
        public TaskCompletionSource EndOfMessageEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (endOfMessage && BlockEndOfMessage)
            {
                EndOfMessageEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            Frames.Add((buffer.ToArray(), endOfMessage));
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Abort() { }
        public override void Dispose() { }
    }

    private static void AssertIncompleteMessageNotExtended(MemoryMessageStream stream, byte[] partial)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(partial.AsSpan().Count((byte)'\n'), Is.Zero, "the failed message must not be terminated");
            Assert.That(Encoding.UTF8.GetString(partial), Does.Not.Contain("unsent-tail"), "the failed tail must not be flushed");
            Assert.That(stream, Is.SequenceEqualTo(partial), "later sends must not extend the failed message");
        }
    }

    private sealed class TimedOutStreamable(bool committed, Func<Task>? beforeFailure = null) : IStreamableResult
    {
        public async ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken)
        {
            writer.Write(Encoding.UTF8.GetBytes("[\"" + new string('x', committed ? 32 * 1024 : 0)));
            await writer.FlushAsync(cancellationToken);
            if (beforeFailure is not null) await beforeFailure();
            writer.Write("unsent-tail"u8);
            throw new OperationCanceledException();
        }
    }

    public class UsingIpc
    {
        [Test]
        [Explicit("Takes too long to run")]
        public async Task Can_handle_very_large_objects()
        {
            using Socket listener = ListenOnLoopback(out IPEndPoint ipEndPoint);

            Task<int> receiveBytes = OneShotServer(listener, CountNumberOfBytes);

            JsonRpcSuccessResponse bigObject = RandomSuccessResponse(200_000);
            Task<int> sendJsonRpcResult = Task.Run(async () =>
            {
                using TestClient<IpcSocketMessageStream> ipc = await TestClient.ConnectTcpAsync(ipEndPoint);
                using JsonRpcResult result = JsonRpcResult.Single(bigObject, default);

                return await ipc.Client.SendJsonRpcResult(result);
            });

            await Task.WhenAll(sendJsonRpcResult, receiveBytes);
            int sent = sendJsonRpcResult.Result;
            int received = receiveBytes.Result;
            Assert.That(sent, Is.EqualTo(received));
        }

        [Test]
        public async Task Can_send_multiple_messages([Values(1, 2, 10, 50)] int messageCount)
        {
            static async Task<int> CountNumberOfMessages(Socket socket)
            {
                await using IpcSocketMessageStream stream = new(socket);

                int messages = 0;
                try
                {
                    byte[] buffer = new byte[10];
                    while (true)
                    {
                        ReceiveResult result = await stream.ReceiveAsync(buffer);

                        // Imitate random delays
                        if (Stopwatch.GetTimestamp() % 101 == 0)
                            await Task.Delay(1);

                        if (!result.IsNull && IsEndOfIpcMessage(result))
                        {
                            messages++;
                        }

                        if (result.IsNull || result.Closed)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) { }

                return messages;
            }

            using Socket listener = ListenOnLoopback(out IPEndPoint ipEndPoint);

            Task<int> receiveMessages = OneShotServer(listener, CountNumberOfMessages);

            Task<int> sendMessages = Task.Run(async () =>
            {
                using TestClient<IpcSocketMessageStream> ipc = await TestClient.ConnectTcpAsync(ipEndPoint);
                int disposeCount = 0;

                for (int i = 0; i < messageCount; i++)
                {
                    using JsonRpcResult result = JsonRpcResult.Single(RandomSuccessResponse(100, () => disposeCount++), default);
                    await ipc.Client.SendJsonRpcResult(result);
                    await Task.Delay(1);
                }

                Assert.That(disposeCount, Is.EqualTo(messageCount));

                return messageCount;
            });

            await Task.WhenAll(sendMessages, receiveMessages);
            int sent = sendMessages.Result;
            int received = receiveMessages.Result;

            Assert.That(received, Is.EqualTo(sent));
        }

        [Test]
        public async Task Dispose_raises_Closed_once_when_called_twice()
        {
            using UnixSocketPair pair = await UnixSocketPair.CreateAsync();
            using TestClient<IpcSocketMessageStream> tc = new(new IpcSocketMessageStream(pair.SendSocket));
            int closed = 0;
            tc.Client.Closed += (_, _) => closed++;

            tc.Client.Dispose();
            tc.Client.Dispose();

            Assert.That(closed, Is.EqualTo(1));
        }

        [Test]
        public async Task CanHandleMessageConcurrently([Values(1, 5)] int concurrencyLevel)
        {
            using UnixSocketPair pair = await UnixSocketPair.CreateAsync();

            IJsonRpcProcessor jsonRpcProcessor = Substitute.For<IJsonRpcProcessor>();
            Task receiver = StartReceiver(pair.Listener, jsonRpcProcessor, pair.Cts.Token, concurrencyLevel);

            await using IpcSocketMessageStream sendStream = new(pair.SendSocket);

            int concurrentCall = 0;
            TaskCompletionSource completeSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            async ValueTask ResponseFunc(CallInfo c)
            {
                Interlocked.Increment(ref concurrentCall);
                await completeSource.Task;
                IJsonRpcResponseSink sink = c.Arg<IJsonRpcResponseSink>();
                await sink.WriteSingleAsync(new JsonRpcSuccessResponse(null), new RpcReport(), c.Arg<CancellationToken>());
            }

            jsonRpcProcessor
                .ProcessAsync(
                    Arg.Any<ReadOnlyMemory<byte>>(),
                    Arg.Any<JsonRpcContext>(),
                    Arg.Any<IJsonRpcResponseSink>(),
                    Arg.Any<JsonRpcProcessingOptions>(),
                    Arg.Any<CancellationToken>())
                .Returns(ResponseFunc);

            for (int i = 0; i < concurrencyLevel; i++)
            {
                await sendStream.WriteAsync("test"u8.ToArray(), pair.Cts.Token);
                await sendStream.WriteEndOfMessageAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None);
            }

            Assert.That(() => concurrentCall, Is.EqualTo(concurrencyLevel).After(10000, 10));

            // A client can close its send side after the last request and still expect every response.
            pair.SendSocket.Shutdown(SocketShutdown.Send);
            completeSource.SetResult();
            await receiver;

            int responses = 0;
            byte[] buffer = new byte[1024];
            while (responses < concurrencyLevel)
            {
                int read = await pair.SendSocket.ReceiveAsync(buffer, pair.Cts.Token);
                if (read == 0) break;
                responses += buffer.AsSpan(0, read).Count((byte)'\n');
            }

            Assert.That(responses, Is.EqualTo(concurrencyLevel));
        }

        [Test]
        public async Task ReceiveLoop_WithDefaultConcurrency_AnswersAFastRequestBehindASlowOne()
        {
            // 1. One connection with the default IPC concurrency sends a slow request, then a fast one.
            // 2. The slow request is held until the fast one has written its response.
            // 3. Processing one request at a time would never answer the fast request, so the wait times out.
            using UnixSocketPair pair = await UnixSocketPair.CreateAsync();
            TaskCompletionSource releaseSlow = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource fastAnswered = new(TaskCreationOptions.RunContinuationsAsynchronously);

            IJsonRpcProcessor jsonRpcProcessor = Substitute.For<IJsonRpcProcessor>();
            async ValueTask ResponseFunc(CallInfo c)
            {
                bool slow = c.ArgAt<ReadOnlyMemory<byte>>(0).Span.SequenceEqual("slow"u8);
                if (slow) await releaseSlow.Task;

                IJsonRpcResponseSink sink = c.Arg<IJsonRpcResponseSink>();
                await sink.WriteSingleAsync(new JsonRpcSuccessResponse(null), new RpcReport(), c.Arg<CancellationToken>());
                if (!slow) fastAnswered.TrySetResult();
            }

            jsonRpcProcessor
                .ProcessAsync(
                    Arg.Any<ReadOnlyMemory<byte>>(),
                    Arg.Any<JsonRpcContext>(),
                    Arg.Any<IJsonRpcResponseSink>(),
                    Arg.Any<JsonRpcProcessingOptions>(),
                    Arg.Any<CancellationToken>())
                .Returns(ResponseFunc);

            Task receiver = StartReceiver(pair.Listener, jsonRpcProcessor, pair.Cts.Token, new JsonRpcConfig().IpcProcessingConcurrency);
            await using IpcSocketMessageStream sendStream = new(pair.SendSocket);
            bool answered;
            try
            {
                await sendStream.WriteAsync("slow"u8.ToArray(), pair.Cts.Token);
                await sendStream.WriteEndOfMessageAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None);
                await sendStream.WriteAsync("fast"u8.ToArray(), pair.Cts.Token);
                await sendStream.WriteEndOfMessageAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None);

                answered = await Task.WhenAny(fastAnswered.Task, Task.Delay(TimeSpan.FromSeconds(10))) == fastAnswered.Task;
            }
            finally
            {
                releaseSlow.TrySetResult();
            }

            Assert.That(answered, Is.True, "a slow request must not block a later request on the same connection");

            await ShutdownAndWait(pair.SendSocket, receiver);
        }

        [Test]
        public async Task Does_not_process_partial_message_without_delimiter()
        {
            using UnixSocketPair pair = await UnixSocketPair.CreateAsync();

            int processedRequests = 0;
            int processedRequestSize = 0;
            IJsonRpcProcessor jsonRpcProcessor = CreateCapturingProcessor(buf =>
            {
                processedRequestSize = (int)buf.Length;
                Interlocked.Increment(ref processedRequests);
            });

            Task receiver = StartReceiver(pair.Listener, jsonRpcProcessor, pair.Cts.Token);

            await using IpcSocketMessageStream sendStream = new(pair.SendSocket);
            string requestPayload = new('a', 300_000);
            string request = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"engine_newPayloadV4\",\"params\":[\"{requestPayload}\"]}}";
            byte[] requestBytes = Encoding.UTF8.GetBytes(request);
            byte[] firstChunk = [requestBytes[0]];

            await sendStream.WriteAsync(firstChunk, pair.Cts.Token);
            await Task.Delay(100, pair.Cts.Token);

            Assert.That(processedRequests, Is.EqualTo(0));

            await sendStream.WriteAsync(requestBytes.AsMemory(1), pair.Cts.Token);
            await sendStream.WriteEndOfMessageAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None);

            Assert.That(() => processedRequests, Is.EqualTo(1).After(5000, 10));
            Assert.That(processedRequestSize, Is.EqualTo(requestBytes.Length));

            await ShutdownAndWait(pair.SendSocket, receiver);
        }

        private static IEnumerable<TestCaseData> CompleteJsonMessageCases()
        {
            string blockNumber = CreateJsonRequest(1, "eth_blockNumber");
            string chainId = CreateJsonRequest(2, "eth_chainId");
            yield return CompleteJsonMessageCase([blockNumber], "Single_json_without_delimiter");
            yield return CompleteJsonMessageCase([blockNumber, chainId], "Two_json_documents_without_delimiter");

            // Both messages >4KB to span multiple SocketClient buffer reads, triggering incremental JSON state
            string request1 = CreateJsonRequest(1, "eth_call", $"[\"{new string('x', 5000)}\"]");
            string request2 = CreateJsonRequest(2, "eth_call", $"[\"{new string('y', 5000)}\"]");
            yield return CompleteJsonMessageCase([request1, request2], "Json_parse_state_resets_between_consecutive_messages");

            yield return LargeChunkedJsonMessageCase(5);
            yield return LargeChunkedJsonMessageCase(10);
        }

        [TestCaseSource(nameof(CompleteJsonMessageCases))]
        public async Task Can_process_complete_json_messages_without_delimiter(string wireData, string[] expectedPayloads, int timeout, int chunkSize) =>
            await SendAndAssertPayloads(wireData, expectedPayloads, timeout, chunkSize);

        private static TestCaseData LargeChunkedJsonMessageCase(int messageCount)
        {
            string[] expectedPayloads = new string[messageCount];
            for (int i = 0; i < messageCount; i++)
            {
                string payload = new((char)('a' + i % 26), 10_000);
                expectedPayloads[i] = CreateJsonRequest(i, "eth_call", $"[\"{payload}\"]");
            }

            return CompleteJsonMessageCase(expectedPayloads, $"Large_chunked_json_without_delimiter_{messageCount}", timeout: 10000, chunkSize: 4096);
        }

        [Test]
        public async Task Overflow_after_buffer_shrink_preserves_data_order()
        {
            // Message 1: large enough (>8KB) so SocketClient grows the buffer, then shrinks it
            // back to 4KB after processing. The tail after msg1 becomes overflow > 4KB.
            string large = new('L', 9000);
            string msg1 = $"{{\"id\":1,\"params\":[\"{large}\"]}}";

            // Messages 2+3: combined overflow > 4KB, sent without delimiters right after msg1.
            // They end up in the overflow. After the buffer shrinks to 4KB, partial CopyTo
            // drains part of the overflow. If a boundary is found, the tail must be
            // correctly ordered before the undrained remainder.
            string large2 = new('M', 5000);
            string msg2 = CreateJsonRequestWithoutVersion(2, "eth_call", $"[\"{large2}\"]");
            string msg3 = CreateJsonRequestWithoutVersion(3, "eth_call");

            await SendAndAssertPayloads(msg1 + "\n" + msg2 + msg3, [msg1, msg2, msg3], timeout: 10000);
        }

        private static IEnumerable<TestCaseData> JsonBoundaryDetectionCases()
        {
            string json1 = CreateJsonRequest(1, "eth_blockNumber");
            string json2 = CreateJsonRequest(2, "eth_chainId");

            // JSON without trailing \n followed by newline-delimited message
            yield return new TestCaseData(
                json1 + json2 + "\n",
                new[] { json1, json2 }
            ).SetName("Json_without_newline_followed_by_newline_delimited_message");

            // JSON with escaped \n (backslash-n) in string value — 0x0A never appears on the wire, not a delimiter
            string jsonWithEscapedNewline = "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":\"line1\\nline2\"}";
            yield return new TestCaseData(
                jsonWithEscapedNewline,
                new[] { jsonWithEscapedNewline }
            ).SetName("Json_with_escaped_newline_in_string_value");

            // Literal 0x0A byte inside a JSON string value (invalid JSON per spec).
            // Utf8JsonReader rejects the raw control character and throws JsonException,
            // causing fallback to the \n-delimiter path which splits at the 0x0A byte.
            string jsonBeforeLiteralNewline = "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":\"line1";
            string jsonAfterLiteralNewline = "line2\"}";
            yield return new TestCaseData(
                jsonBeforeLiteralNewline + "\n" + jsonAfterLiteralNewline,
                new[] { jsonBeforeLiteralNewline }
            ).SetName("Json_with_literal_0x0A_byte_in_string_value");
        }

        [TestCaseSource(nameof(JsonBoundaryDetectionCases))]
        public async Task Json_boundary_detection(string wireData, string[] expectedPayloads) =>
            await SendAndAssertPayloads(wireData, expectedPayloads);

        private static TestCaseData CompleteJsonMessageCase(string[] expectedPayloads, string name, int timeout = 5000, int chunkSize = 0) =>
            new TestCaseData(string.Concat(expectedPayloads), expectedPayloads, timeout, chunkSize).SetName(name);

        private static string CreateJsonRequest(int id, string method, string paramsJson = "[]") =>
            $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"{method}\",\"params\":{paramsJson}}}";

        private static string CreateJsonRequestWithoutVersion(int id, string method, string paramsJson = "[]") =>
            $"{{\"id\":{id},\"method\":\"{method}\",\"params\":{paramsJson}}}";

        [Test]
        public async Task Fuzz_messages_integrity([Values(10, 63, 1024, 1024000)] int bufferSize)
        {
            async Task<int> ReadMessages(Socket socket, IList<byte[]> receivedMessages)
            {
                await using IpcSocketMessageStream stream = new(socket);

                int messages = 0;
                List<byte> msg = [];
                try
                {
                    byte[] buffer = new byte[bufferSize];
                    while (true)
                    {
                        ReceiveResult result = await stream.ReceiveAsync(buffer);
                        if (!result.IsNull)
                        {
                            for (int j = 0; j < result.Read; j++)
                                msg.Add(buffer[j]);

                            if (IsEndOfIpcMessage(result))
                            {
                                messages++;
                                receivedMessages.Add(msg.ToArray());
                                msg = [];
                            }
                        }

                        if (result.IsNull || result.Closed)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) { }

                return messages;
            }

            using Socket listener = ListenOnLoopback(out IPEndPoint ipEndPoint);

            List<byte[]> sentMessages = [];
            List<byte[]> receivedMessages = [];

            Task<int> receiveMessages = OneShotServer(listener, socket => ReadMessages(socket, receivedMessages));

            Task<int> sendMessages = Task.Run(async () =>
            {
                int messageCount = 0;
                using Socket socket = new(ipEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(ipEndPoint);

                await using IpcSocketMessageStream stream = new(socket);

                for (int i = 1; i < 244; i++)
                {
                    messageCount++;
                    byte[] msgWithDelimiter = new byte[i + 1];
                    for (int j = 0; j < i; j++)
                        msgWithDelimiter[j] = (byte)(11 + j);
                    msgWithDelimiter[i] = (byte)'\n';
                    sentMessages.Add(msgWithDelimiter[..i]);
                    await stream.WriteAsync(msgWithDelimiter);

                    if (i % 10 == 0)
                    {
                        await Task.Delay(1);
                    }
                }
                stream.Close();

                return messageCount;
            });

            await Task.WhenAll(sendMessages, receiveMessages);
            int sent = sendMessages.Result;
            int received = receiveMessages.Result;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(received, Is.EqualTo(sent));
                Assert.That(sentMessages, Is.EqualTo(receivedMessages).AsCollection);
            }
        }

        private static async Task SendAndAssertPayloads(string wireData, IReadOnlyList<string> expectedPayloads, int timeout = 5000, int chunkSize = 0)
        {
            using UnixSocketPair pair = await UnixSocketPair.CreateAsync();

            int processedRequests = 0;
            List<string> processedPayloads = [];
            IJsonRpcProcessor jsonRpcProcessor = CreateCapturingProcessor(buf =>
            {
                processedPayloads.Add(Encoding.UTF8.GetString(buf.ToArray()));
                Interlocked.Increment(ref processedRequests);
            });

            Task receiver = StartReceiver(pair.Listener, jsonRpcProcessor, pair.Cts.Token);

            await using IpcSocketMessageStream sendStream = new(pair.SendSocket);
            byte[] wireBytes = Encoding.UTF8.GetBytes(wireData);
            if (chunkSize <= 0)
            {
                await sendStream.WriteAsync(wireBytes, pair.Cts.Token);
            }
            else
            {
                for (int offset = 0; offset < wireBytes.Length; offset += chunkSize)
                {
                    int length = Math.Min(chunkSize, wireBytes.Length - offset);
                    await sendStream.WriteAsync(wireBytes.AsMemory(offset, length), pair.Cts.Token);
                    await Task.Delay(1, pair.Cts.Token);
                }
            }

            Assert.That(() => processedRequests, Is.EqualTo(expectedPayloads.Count).After(timeout, 10));
            Assert.That(processedPayloads, Is.EqualTo(expectedPayloads));

            await ShutdownAndWait(pair.SendSocket, receiver);
        }

        /// <remarks>The token is cancelled explicitly: noticing that the peer went away is not what this covers.</remarks>
        [Test]
        public async Task Cancelled_connection_abandons_its_queued_request()
        {
            using QueuedRentalFixture fixture = new();
            using UnixSocketPair pair = await UnixSocketPair.CreateAsync();
            QueuedRentalFixture.IProbeRpcModule held = fixture.Hold();
            Task receiver = StartReceiver(pair.Listener, fixture.CreateProcessor(), pair.Cts.Token);
            await using IpcSocketMessageStream client = new(pair.SendSocket);
            await client.WriteAsync(Encoding.UTF8.GetBytes(QueuedRentalFixture.Request()));

            await fixture.WaitUntilQueued(1);
            await pair.Cts.CancelAsync();
            await Assert.CatchAsync<OperationCanceledException>(() => receiver.WaitAsync(QueuedRentalFixture.Watchdog));
            await fixture.ReleaseAndAssertUsable(held);
            Assert.That(fixture.Invocations, Is.Zero);
        }

        private static Task StartReceiver(Socket listener, IJsonRpcProcessor processor, CancellationToken token, int concurrency = 1) =>
            Task.Run(async () =>
            {
                Socket socket = await listener.AcceptAsync(token);
                using TestClient<IpcSocketMessageStream> tc = new(new IpcSocketMessageStream(socket), jsonRpcProcessor: processor, concurrency: concurrency);
                await tc.Client.ReceiveLoopAsync(token);
            });

        private static async Task ShutdownAndWait(Socket sendSocket, Task receiver)
        {
            sendSocket.Shutdown(SocketShutdown.Send);
            try
            {
                await receiver;
            }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (OperationCanceledException) { }
        }

        private static IJsonRpcProcessor CreateCapturingProcessor(Action<ReadOnlySequence<byte>> onRequest)
        {
            IJsonRpcProcessor processor = Substitute.For<IJsonRpcProcessor>();
            async ValueTask ResponseFunc(CallInfo callInfo)
            {
                onRequest(new ReadOnlySequence<byte>(callInfo.ArgAt<ReadOnlyMemory<byte>>(0)));
                IJsonRpcResponseSink sink = callInfo.Arg<IJsonRpcResponseSink>();
                await sink.WriteSingleAsync(new JsonRpcSuccessResponse(null), new RpcReport(), callInfo.Arg<CancellationToken>());
            }
            processor
                .ProcessAsync(
                    Arg.Any<ReadOnlyMemory<byte>>(),
                    Arg.Any<JsonRpcContext>(),
                    Arg.Any<IJsonRpcResponseSink>(),
                    Arg.Any<JsonRpcProcessingOptions>(),
                    Arg.Any<CancellationToken>())
                .Returns(ResponseFunc);
            return processor;
        }

        /// <summary>
        /// Binds a loopback listener on an OS-assigned port and reports the endpoint it actually got, so two
        /// concurrent runs of this assembly cannot collide on one port.
        /// </summary>
        /// <remarks>
        /// Binding happens here rather than inside <c>OneShotServer</c> so that the listener is already
        /// accepting before the test's client task starts connecting.
        /// </remarks>
        private static Socket ListenOnLoopback(out IPEndPoint boundEndPoint)
        {
            Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                listener.Listen();
                boundEndPoint = (IPEndPoint)listener.LocalEndPoint!;
                return listener;
            }
            catch
            {
                listener.Dispose();
                throw;
            }
        }

        private static async Task<T> OneShotServer<T>(Socket listener, Func<Socket, Task<T>> func)
        {
            Socket handler = await listener.AcceptAsync();

            return await func(handler);
        }

        private static async Task<int> CountNumberOfBytes(Socket socket)
        {
            byte[] buffer = new byte[1024];
            int totalRead = 0;

            int read;
            while ((read = await socket.ReceiveAsync(buffer)) != 0)
            {
                totalRead += read;
            }
            return totalRead;
        }
    }

    [Explicit]
    public class UsingWebSockets
    {
        [Test]
        public async Task Can_send_multiple_messages([Values(2, 10, 50)] int messageCount)
        {
            using CancellationTokenSource cts = new();

            int port = FindFreeLoopbackPort();
            Task<int> receiveMessages = OneShotServer($"http://localhost:{port}/", webSocket => CountMessages(webSocket, cts.Token));

            Task<int> sendMessages = Task.Run(async () =>
            {
                using TestClient<WebSocketMessageStream> ws = await TestClient.ConnectWsAsync(port);
                using JsonRpcResult result = JsonRpcResult.Single(RandomSuccessResponse(1_000), default);

                for (int i = 0; i < messageCount; i++)
                {
                    await ws.Client.SendJsonRpcResult(result);
                    await Task.Delay(100);
                }
                await cts.CancelAsync();

                return messageCount;
            });

            await Task.WhenAll(sendMessages, receiveMessages);
            int sent = sendMessages.Result;
            int received = receiveMessages.Result;
            Assert.That(sent, Is.EqualTo(received));
        }

        [Test]
        public async Task Can_send_collections([Values(2, 10, 50)] int elements)
        {
            using CancellationTokenSource cts = new();

            int port = FindFreeLoopbackPort();
            Task<int> server = OneShotServer($"http://localhost:{port}/", webSocket => CountMessages(webSocket, cts.Token));

            Task sendCollection = Task.Run(async () =>
            {
                using TestClient<WebSocketMessageStream> ws = await TestClient.ConnectWsAsync(port);
                await SendRandomBatchAsync(ws.Stream, RpcEndpoint.Ws, maxBatchResponseBodySize: null, elements, 100);
                await Task.Delay(100);
                await cts.CancelAsync();
            });

            await Task.WhenAll(sendCollection, server);
            Assert.That(server.Result, Is.EqualTo(1));
        }

        [Test]
        [Ignore("Feature does not work correctly")]
        public async Task Stops_on_limited_body_size([Values(1_000, 5_000, 10_000)] int maxByteCount)
        {
            using CancellationTokenSource cts = new();

            int port = FindFreeLoopbackPort();
            Task<long> receiveBytes = OneShotServer($"http://localhost:{port}/", webSocket => CountBytes(webSocket, cts.Token));

            Task<int> sendCollection = Task.Run(async () =>
            {
                using TestClient<WebSocketMessageStream> ws = await TestClient.ConnectWsAsync(port, maxBatchResponseBodySize: maxByteCount);
                int sent = (int)await SendRandomBatchAsync(ws.Stream, RpcEndpoint.Ws, maxByteCount, 10, 100);
                await Task.Delay(100);
                await cts.CancelAsync();
                return sent;
            });

            await Task.WhenAll(sendCollection, receiveBytes);
            int sent = sendCollection.Result;
            long received = receiveBytes.Result;
            Assert.That(received, Is.LessThanOrEqualTo(Math.Min(sent, maxByteCount)));
        }

        [Test]
        public async Task Can_serialize_collection()
        {
            MemoryMessageStream stream = new();
            using TestClient<MemoryMessageStream> tc = new(stream, RpcEndpoint.Ws, maxBatchResponseBodySize: 10_000);
            await SendRandomBatchAsync(tc.Stream, RpcEndpoint.Ws, maxBatchResponseBodySize: 10_000, 10, 100);
            stream.Seek(0, SeekOrigin.Begin);
            JsonRpcSuccessResponse[]? response = new EthereumJsonSerializer().Deserialize<JsonRpcSuccessResponse[]>(stream);
            Assert.That(response, Has.None.Null);
        }

        private static Task<int> CountMessages(WebSocket webSocket, CancellationToken token) =>
            ReceiveWebSocket(webSocket, token, 0, (count, r) => r.EndOfMessage ? count + 1 : count);

        private static Task<long> CountBytes(WebSocket webSocket, CancellationToken token) =>
            ReceiveWebSocket(webSocket, token, 0L, (total, r) => total + r.Count);

        private static async Task<T> ReceiveWebSocket<T>(WebSocket webSocket, CancellationToken token, T initial, Func<T, WebSocketReceiveResult, T> accumulate)
        {
            T value = initial;
            try
            {
                byte[] buffer = new byte[1024];
                while (webSocket.State == WebSocketState.Open)
                {
                    WebSocketReceiveResult result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                    value = accumulate(value, result);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (webSocket.State == WebSocketState.Open)
                    await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, token);
                webSocket.Dispose();
            }
            return value;
        }

        /// <summary>
        /// Returns a loopback port that was free a moment ago.
        /// </summary>
        /// <remarks>
        /// Inherently racy: <see cref="HttpListener"/> prefixes cannot ask for port 0, so the port has to be named
        /// before the listener exists, and nothing holds it in between. It is better than a hard-coded port and no
        /// more than that. These cases are <c>[Explicit]</c> and do not run in CI, which is why this is tolerable
        /// here and not in <see cref="ListenOnLoopback"/>.
        /// </remarks>
        private static int FindFreeLoopbackPort()
        {
            using Socket probe = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        private static async Task<T> OneShotServer<T>(string uri, Func<WebSocket, Task<T>> func)
        {
            using HttpListener httpListener = new();
            httpListener.Prefixes.Add(uri);
            httpListener.Start();

            HttpListenerContext context = await httpListener.GetContextAsync();
            HttpListenerWebSocketContext webSocketContext = await context.AcceptWebSocketAsync(null);
            return await func(webSocketContext.WebSocket);
        }
    }

    private static async ValueTask<long> SendRandomBatchAsync<TStream>(
        TStream stream,
        RpcEndpoint endpoint,
        long? maxBatchResponseBodySize,
        int items,
        int size,
        CancellationToken cancellationToken = default)
        where TStream : Stream, IMessageBorderPreservingStream
    {
        using SocketSendLock sendLock = new();
        using SocketJsonRpcResponseSink<TStream> sink = new(
            stream,
            new NullJsonRpcLocalStats(),
            maxBatchResponseBodySize,
            sendLock,
            new JsonRpcContext(endpoint));

        await sink.BeginBatchAsync(cancellationToken);
        for (int index = 0; index < items; index++)
        {
            await sink.WriteBatchItemAsync(RandomSuccessResponse(size), default, cancellationToken);
        }
        await sink.EndBatchAsync(cancellationToken);

        return sink.BytesWritten;
    }

    private static JsonRpcSuccessResponse RandomSuccessResponse(int size, Action? disposeAction = null) =>
        new(disposeAction)
        {
            Id = "42",
            Result = RandomObject(size)
        };

    private static object RandomObject(int size)
    {
        byte[] rawBytes = RandomRawBytes(size / 2 * 32);
        return new GethLikeTxTrace
        {
            Entries =
            {
                new GethTxTraceEntry
                {
                    Stack = (ReadOnlyMemory<byte>?)rawBytes, Memory = (ReadOnlyMemory<byte>?)rawBytes,
                }
            }
        };
    }

    private static byte[] RandomRawBytes(int byteLength, bool runGc = true)
    {
        Random random = new();
        byte[] bytes = new byte[byteLength];
        random.NextBytes(bytes);
        if (runGc) GC.Collect();
        return bytes;
    }

    private static bool IsEndOfIpcMessage(ReceiveResult result) => result.EndOfMessage && (!result.Closed || result.Read != 0);

    private sealed record UnixSocketPair(CancellationTokenSource Cts, TempPath TmpPath, Socket Listener, Socket SendSocket) : IDisposable
    {
        public static async Task<UnixSocketPair> CreateAsync()
        {
            CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
            TempPath tmpPath = TempPath.GetTempFile();
            UnixDomainSocketEndPoint endPoint = new(tmpPath.Path);
            Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(endPoint);
            listener.Listen(0);
            Socket sendSocket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await sendSocket.ConnectAsync(endPoint);
            return new UnixSocketPair(cts, tmpPath, listener, sendSocket);
        }

        public void Dispose()
        {
            SendSocket.Dispose();
            Listener.Dispose();
            TmpPath.Dispose();
            Cts.Dispose();
        }
    }

    private sealed class TestClient<TStream>(
        TStream stream,
        RpcEndpoint endpointType = RpcEndpoint.IPC,
        IJsonRpcProcessor? jsonRpcProcessor = null,
        long? maxBatchResponseBodySize = null,
        int concurrency = 1,
        IDisposable? owner = null)
        : IDisposable
        where TStream : Stream, IMessageBorderPreservingStream
    {
        public TStream Stream { get; } = stream;

        public JsonRpcSocketsClient<TStream> Client { get; } = new(
            clientName: "TestClient",
            stream: stream,
            endpointType: endpointType,
            jsonRpcProcessor: jsonRpcProcessor!,
            jsonRpcLocalStats: new NullJsonRpcLocalStats(),
            jsonSerializer: new EthereumJsonSerializer(),
            maxBatchResponseBodySize: maxBatchResponseBodySize,
            concurrency: concurrency
        );

        public void Dispose()
        {
            Client.Dispose();
            owner?.Dispose();
        }
    }

    private static class TestClient
    {
        public static async Task<TestClient<IpcSocketMessageStream>> ConnectTcpAsync(IPEndPoint endPoint)
        {
            Socket socket = new(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(endPoint);
            IpcSocketMessageStream stream = new(socket);
            return new TestClient<IpcSocketMessageStream>(stream, owner: socket);
        }

        public static async Task<TestClient<WebSocketMessageStream>> ConnectWsAsync(int port, long? maxBatchResponseBodySize = null)
        {
            ClientWebSocket socket = new();
            await socket.ConnectAsync(new Uri($"ws://localhost:{port}/"), CancellationToken.None);
            WebSocketMessageStream stream = new(socket, NullLogManager.Instance);
            return new TestClient<WebSocketMessageStream>(stream, RpcEndpoint.Ws, maxBatchResponseBodySize: maxBatchResponseBodySize, owner: socket);
        }
    }
}
