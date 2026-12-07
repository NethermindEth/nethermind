// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Buffers;
using DotNetty.Common.Utilities;
using DotNetty.Transport.Channels;
using Nethermind.Logging;
using Nethermind.Network.P2P.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.P2P;

public class PacketSender(IMessageSerializationService messageSerializationService, ILogManager logManager,
    TimeSpan sendLatency) : ChannelHandlerAdapter, IPacketSender
{
    private readonly IMessageSerializationService _messageSerializationService = messageSerializationService ?? throw new ArgumentNullException(nameof(messageSerializationService));
    private readonly ILogger _logger = logManager?.GetClassLogger<PacketSender>() ?? throw new ArgumentNullException(nameof(logManager));
    private readonly TimeSpan _sendLatency = sendLatency;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _sendOrderLock = new();
    private Task _sendOrder = Task.CompletedTask;
    private IChannelHandlerContext _context = null!;
    private Action<Task, object?>? _delayThenWrite;
    private Action<Task, object?>? _observeWriteCompletion;
    private Func<Task, object?, Task>? _delayAfterPrevious;

    // Thread-safe: Netty guarantees single-threaded channel event delivery,
    // so ??= is never racing on these fields. Enqueue can race across threads,
    // so the latency chain is locked separately.
    private Action<Task, object?> DelayThenWriteAction => _delayThenWrite ??= DelayThenWrite;
    private Action<Task, object?> ObserveWriteCompletionAction => _observeWriteCompletion ??= ObserveWriteCompletion;
    private Func<Task, object?, Task> DelayAfterPreviousFunc => _delayAfterPrevious ??= DelayAfterPrevious;

    public int Enqueue<T>(T message) where T : P2PMessage
    {
        if (!_context.Channel.IsWritable || !_context.Channel.Active)
        {
            return 0;
        }

        IByteBuffer buffer = Serialize(_messageSerializationService, message, _context.Allocator);
        int length = buffer.ReadableBytes;

        // Running in background
        SendBuffer(buffer);

        return length;
    }

    // Messages are enqueued from any thread, so each thread reuses its own writer.
    [ThreadStatic]
    private static PacketWriter? t_writer;

    /// <summary>Serializes a message into a new buffer as its packet type followed by its content.</summary>
    internal static IByteBuffer Serialize<T>(IMessageSerializationService serializationService, T message, IByteBufferAllocator allocator)
        where T : P2PMessage
    {
        PacketWriter writer = t_writer ??= new();
        writer.Start(allocator, message.AdaptivePacketType);
        try
        {
            serializationService.Serialize(message, writer);
            return writer.Buffer ?? throw new InvalidOperationException($"{nameof(IMessageSerializationService)} did not request a span for the message.");
        }
        catch
        {
            writer.Buffer?.SafeRelease();
            throw;
        }
        finally
        {
            writer.Clear();
        }
    }

    /// <summary>Writes a packet into a single buffer from an allocator: its packet type, then its content.</summary>
    /// <remarks>Allocates the buffer on the one <see cref="GetSpan"/> call for the content, so it holds exactly the packet.</remarks>
    private sealed class PacketWriter : IBufferWriter<byte>
    {
        private IByteBufferAllocator? _allocator;
        private int _packetType;
        // The packet type that GetSpan writes ahead of the content, committed with the content on Advance.
        private int _uncommittedLength;

        public IByteBuffer? Buffer { get; private set; }

        public void Start(IByteBufferAllocator allocator, int packetType)
        {
            _allocator = allocator;
            _packetType = packetType;
        }

        // Keeps an idle thread's writer from holding on to the last buffer and allocator.
        public void Clear()
        {
            _allocator = null;
            Buffer = null;
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            if (Buffer is not null)
                throw new InvalidOperationException($"{nameof(PacketWriter)} takes the content in a single span.");

            int packetTypeLength = _uncommittedLength = Rlp.LengthOf(_packetType);
            // IBufferWriter requires a non-empty span when no size is requested.
            int length = packetTypeLength + Math.Max(sizeHint, 1);
            IByteBuffer buffer = Buffer = _allocator!.Buffer(length);
            // DotNetty allocators return array-backed buffers, the direct ones included.
            Span<byte> packet = buffer.Array.AsSpan(buffer.ArrayOffset + buffer.WriterIndex, length);
            RlpWriter writer = RlpWriter.ContentWriter(packet);
            writer.Encode(_packetType);
            return packet[packetTypeLength..];
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();

        public void Advance(int count)
        {
            Buffer!.SetWriterIndex(Buffer.WriterIndex + _uncommittedLength + count);
            _uncommittedLength = 0;
        }
    }

    private void SendBuffer(IByteBuffer buffer)
    {
        try
        {
            if (_sendLatency != TimeSpan.Zero)
            {
                // Independent Task.Delay continuations can complete out of order and
                // reorder Hello/Disconnect on the wire. Chain each delayed send after
                // the previous one so SimulateSendLatencyMs only delays, never reorders.
                lock (_sendOrderLock)
                {
                    _sendOrder = _sendOrder.ContinueWith(
                        DelayAfterPreviousFunc,
                        buffer,
                        CancellationToken.None,
                        TaskContinuationOptions.None,
                        TaskScheduler.Default).Unwrap();
                }
                return;
            }
        }
        catch (Exception exception)
        {
            buffer.Release();
            HandleSendFailure(exception);
            return;
        }

        StartWrite(buffer);
    }

    private Task DelayAfterPrevious(Task previous, object? state)
    {
        // Runs after the previous chained send (success or failure), so latency
        // cannot reorder messages. `previous` is unused beyond sequencing.
        _ = previous;
        IByteBuffer buffer = (IByteBuffer)state!;
        try
        {
            Task delayTask = Task.Delay(_sendLatency, _cts.Token);
            if (delayTask.IsCompletedSuccessfully)
            {
                StartWrite(buffer);
                return Task.CompletedTask;
            }

            return delayTask.ContinueWith(
                DelayThenWriteAction,
                buffer,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception exception)
        {
            buffer.Release();
            HandleSendFailure(exception);
            return Task.CompletedTask;
        }
    }

    private void DelayThenWrite(Task delayTask, object? state)
    {
        if (delayTask.IsFaulted)
        {
            ((IByteBuffer)state!).Release();
            HandleSendFailure(delayTask.Exception?.GetBaseException() ?? delayTask.Exception!);
            return;
        }

        if (delayTask.IsCanceled)
        {
            ((IByteBuffer)state!).Release();
            HandleSendFailure(new TaskCanceledException(delayTask));
            return;
        }

        StartWrite((IByteBuffer)state!);
    }

    private void StartWrite(IByteBuffer buffer)
    {
        try
        {
            Task writeTask = _context.WriteAndFlushAsync(buffer);
            if (writeTask.IsCompletedSuccessfully)
            {
                return;
            }

            if (writeTask.IsFaulted)
            {
                HandleSendFailure(writeTask.Exception?.GetBaseException() ?? writeTask.Exception!);
                return;
            }

            if (writeTask.IsCanceled)
            {
                HandleSendFailure(new TaskCanceledException(writeTask));
                return;
            }

            _ = writeTask.ContinueWith(
                ObserveWriteCompletionAction,
                null,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception exception)
        {
            HandleSendFailure(exception);
        }
    }

    private void ObserveWriteCompletion(Task writeTask, object? _)
    {
        if (writeTask.IsFaulted)
        {
            HandleSendFailure(writeTask.Exception?.GetBaseException() ?? writeTask.Exception!);
        }
        else if (writeTask.IsCanceled)
        {
            HandleSendFailure(new TaskCanceledException(writeTask));
        }
    }

    private void HandleSendFailure(Exception exception)
    {
        if (_context.Channel is { Active: false })
        {
            if (_logger.IsTrace) LogTrace(exception);
        }
        else if (_logger.IsError)
        {
            LogError(exception);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void LogError(Exception exception) => _logger.Error("Channel is active", exception);

        [MethodImpl(MethodImplOptions.NoInlining)]
        void LogTrace(Exception exception) => _logger.Trace($"Channel is not active - {exception.Message}");
    }

    public override void HandlerAdded(IChannelHandlerContext context) => _context = context;

    public override void HandlerRemoved(IChannelHandlerContext context)
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
