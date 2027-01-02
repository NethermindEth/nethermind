// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Primitives;
using Nethermind.Core.Collections;
using Nethermind.Core.Utils;
using Nethermind.JsonRpc.Modules;
using Nethermind.Serialization.Json;
using Nethermind.Sockets;

namespace Nethermind.JsonRpc.WebSockets;

public class JsonRpcSocketsClient<TStream> : SocketClient<TStream>, IJsonRpcDuplexClient where TStream : Stream, IMessageBorderPreservingStream
{
    public event EventHandler? Closed;

    private readonly IJsonRpcProcessor _jsonRpcProcessor;
    private readonly IJsonRpcLocalStats _jsonRpcLocalStats;
    private readonly long? _maxBatchResponseBodySize;
    private readonly JsonRpcContext _jsonRpcContext;

    private readonly SocketSendLock _sendLock;
    private readonly CancellationTokenSource _sendFailure = new();
    private readonly Channel<ProcessRequest> _processChannel;

    private sealed record ProcessRequest(Memory<byte> Buffer, IMemoryOwner<byte> BufferOwner) : IAsyncDisposable
    {
        private bool _disposed;

        public ValueTask DisposeAsync()
        {
            if (!Interlocked.CompareExchange(ref _disposed, true, false)) BufferOwner.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private readonly int _workerTaskCount = 1;
    private int _disposed;

    public JsonRpcSocketsClient(
        string clientName,
        TStream stream,
        RpcEndpoint endpointType,
        IJsonRpcProcessor jsonRpcProcessor,
        IJsonRpcLocalStats jsonRpcLocalStats,
        IJsonSerializer jsonSerializer,
        JsonRpcUrl? url = null,
        long? maxBatchResponseBodySize = null,
        int concurrency = 1,
        long? maxRequestBodySize = null,
        IPAddress? remoteAddress = null,
        StringValues forwardedFor = default,
        long maxUnsentResponseSize = 0,
        int sendTimeout = 0,
        ClientAddressResolver? clientResolver = null)
        : base(clientName, stream, jsonSerializer, RequestSizeLimit(maxRequestBodySize))
    {
        _jsonRpcProcessor = jsonRpcProcessor;
        _jsonRpcLocalStats = jsonRpcLocalStats;
        _maxBatchResponseBodySize = maxBatchResponseBodySize;
        _jsonRpcContext = new JsonRpcContext(endpointType, this, url) { RemoteAddress = remoteAddress, ForwardedFor = forwardedFor, ClientResolver = clientResolver };
        _sendLock = _jsonRpcContext.IsAuthenticated ? new SocketSendLock() : new SocketSendLock(maxUnsentResponseSize, sendTimeout);
        _processChannel = Channel.CreateBounded<ProcessRequest>(new BoundedChannelOptions(concurrency)
        {
            SingleWriter = true
        });
        _workerTaskCount = concurrency;
    }

    private static int RequestSizeLimit(long? maxRequestBodySize) =>
        (int)Math.Min(maxRequestBodySize ?? MAX_REQUEST_BODY_SIZE_FOR_ENGINE_API, MAX_REQUEST_BODY_SIZE_FOR_ENGINE_API);

    public bool IsClosed => Volatile.Read(ref _disposed) == 1;

    public bool IsAuthenticated => _jsonRpcContext.IsAuthenticated;

    /// <remarks>Idempotent: a subscription can disconnect a lagging client while its owner still holds it.</remarks>
    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        lock (_sendFailure)
        {
            _sendFailure.Cancel();
            _sendFailure.Dispose();
        }
        try
        {
            base.Dispose();
        }
        finally
        {
            // In-flight and queued sends retain the lock resources until they exit.
            _sendLock.Dispose();
            Closed?.Invoke(this, EventArgs.Empty);
        }
    }

    public override async Task ProcessAsync(ArraySegment<byte> data, CancellationToken cancellationToken)
    {
        IncrementBytesReceivedMetric(data.Count);

        IMemoryOwner<byte> memoryOwner = MemoryPool<byte>.Shared.Rent(data.Count);
        data.AsSpan().CopyTo(memoryOwner.Memory.Span);
        Memory<byte> memory = memoryOwner.Memory[..data.Count];

        ProcessRequest request = new(memory, memoryOwner);
        try
        {
            await _processChannel.Writer.WriteAsync(request, cancellationToken);
        }
        catch
        {
            // Not handed off to a worker (e.g. cancelled while the channel is full), so return the rental here.
            await request.DisposeAsync();
            throw;
        }
    }

    public override async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        using AutoCancelTokenSource cts = new(CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sendFailure.Token));

        using ArrayPoolList<Task> allTasks = new(_workerTaskCount + 1);
        bool sendFailedBeforeClose = false;
        allTasks.Add(Task.Run(async () =>
        {
            try
            {
                await base.ReceiveLoopAsync(cts.Token);
            }
            finally
            {
                // A send that failed only after the transport closed is a consequence of the close, not its cause.
                sendFailedBeforeClose = _sendLock.IsFaulted;
                _processChannel.Writer.Complete();
            }
        }, CancellationToken.None));

        for (int i = 0; i < _workerTaskCount; i++)
        {
            allTasks.Add(Task.Run(() => WorkerLoop(cts.Token), CancellationToken.None));
        }

        try
        {
            await cts.WhenAllSucceed(allTasks);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && _sendLock.Failure is { } failure
            && (ex is OperationCanceledException || ex.InnerException == failure))
        {
            // Surface the failed send itself: the cancellation it caused, or a later sender's rejection wrapping it,
            // would hide a client reset from disconnect filters.
            if (!IsClosed || failure is not OperationCanceledException) ExceptionDispatchInfo.Throw(failure);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && IsClosed && _sendLock.Failure is null)
        {
            // Disposing this client ends its receive loop without a transport error.
        }
        finally
        {
            // Only after the workers finish: a client that closes its send side still waits for the pending responses.
            await _stream.DisposeAsync();
        }

        // The failed send's cancellation can close the transport before a worker observes it, ending every task cleanly.
        if (sendFailedBeforeClose && !cancellationToken.IsCancellationRequested && _sendLock.Failure is { } sendFailure)
        {
            if (!IsClosed || sendFailure is not OperationCanceledException) ExceptionDispatchInfo.Throw(sendFailure);
        }
    }

    private async Task WorkerLoop(CancellationToken cancellationToken)
    {
        await foreach (ProcessRequest request in _processChannel.Reader.ReadAllAsync(cancellationToken))
        {
            await using ProcessRequest _ = request;
            await HandleRequest(request.Buffer, cancellationToken);
        }
    }

    private async Task HandleRequest(Memory<byte> data, CancellationToken cancellationToken = default)
    {
        using SocketJsonRpcResponseSink<TStream> sink = new(
            _stream,
            _jsonRpcLocalStats,
            _maxBatchResponseBodySize,
            _sendLock,
            _jsonRpcContext);

        await _jsonRpcProcessor.ProcessAsync(
            data,
            _jsonRpcContext,
            sink,
            new JsonRpcProcessingOptions(JsonRpcInputMode.MultipleDocuments),
            cancellationToken);

        IncrementBytesSentMetric(sink.BytesWritten);
    }

    private void IncrementBytesReceivedMetric(long size) =>
        IncrementBytesMetric(size, ref Metrics.JsonRpcBytesReceivedWebSockets, ref Metrics.JsonRpcBytesReceivedIpc);

    private void IncrementBytesSentMetric(long size) =>
        IncrementBytesMetric(size, ref Metrics.JsonRpcBytesSentWebSockets, ref Metrics.JsonRpcBytesSentIpc);

    private void IncrementBytesMetric(long size, ref long webSocketsMetric, ref long ipcMetric)
    {
        if (_jsonRpcContext.RpcEndpoint == RpcEndpoint.Ws) Interlocked.Add(ref webSocketsMetric, size);
        if (_jsonRpcContext.RpcEndpoint == RpcEndpoint.IPC) Interlocked.Add(ref ipcMetric, size);
    }

    public virtual async Task<int> SendJsonRpcResult(JsonRpcResult result, CancellationToken cancellationToken = default)
    {
        JsonRpcResponse response = result.Response ?? throw new InvalidOperationException("JSON-RPC result does not contain a response.");
        await _sendLock.WaitAsync(cancellationToken);
        bool faulted = false;
        try
        {
            CancellationToken connectionToken;
            lock (_sendFailure)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                connectionToken = _sendFailure.Token;
            }
            // Subscription cancellation may stop a queued message, but must not truncate one already started.
            cancellationToken.ThrowIfCancellationRequested();
            long responseSize = await SocketJsonRpcResponseWriter.WriteMessageAsync(_stream, _sendLock, response, connectionToken);
            IncrementBytesSentMetric(responseSize);
            return (int)responseSize;
        }
        catch
        {
            // Only a failure that left part of the message on the stream faults the lock.
            faulted = _sendLock.IsFaulted;
            throw;
        }
        finally
        {
            _sendLock.Release();
            // A notification has no worker to fail, so an incomplete message ends the receive loop here.
            if (faulted)
            {
                lock (_sendFailure)
                {
                    if (_disposed == 0) _sendFailure.Cancel();
                }
            }
        }
    }
}
