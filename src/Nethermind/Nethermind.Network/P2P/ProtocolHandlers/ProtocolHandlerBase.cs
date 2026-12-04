// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Buffers;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.Utils;
using Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Rlpx.Sockets;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Stats;
using Nethermind.Stats.Model;

namespace Nethermind.Network.P2P.ProtocolHandlers
{
    public abstract class ProtocolHandlerBase : IProtocolHandler
    {
        public abstract string Name { get; }
        public bool IsPriority { get; set; }
        protected INodeStatsManager StatsManager { get; }
        private readonly IMessageSerializationService _serializer;
        protected internal ISession Session { get; }
        protected long Counter;
        private IProtocolRegistrar? _protocolRegistrar;
        private EventHandler<ProtocolInitializedEventArgs>? _protocolInitialized;
        private EventHandler<ProtocolEventArgs>? _subprotocolRequested;

        private readonly TaskCompletionSource<MessageBase> _initCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected ProtocolHandlerBase(ISession session,
            INodeStatsManager nodeStats,
            IMessageSerializationService serializer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ILogManager logManager)
        {
            StatsManager = nodeStats ?? throw new ArgumentNullException(nameof(nodeStats));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            Session = session ?? throw new ArgumentNullException(nameof(session));
            Logger = logManager?.GetClassLogger<ProtocolHandlerBase>() ?? throw new ArgumentNullException(nameof(logManager));
            BackgroundTaskScheduler = new BackgroundTaskSchedulerWrapper(this, backgroundTaskScheduler);
        }

        protected internal ILogger Logger { get; }

        protected abstract TimeSpan InitTimeout { get; }

        protected BackgroundTaskSchedulerWrapper BackgroundTaskScheduler { get; }

        protected T Deserialize<T>(byte[] data) where T : P2PMessage
        {
            int size = data.Length;
            try
            {
                return _serializer.Deserialize<T>(data);
            }
            catch (RlpLimitException e)
            {
                HandleRlpLimitException<T>(size, e);
                throw;
            }
            catch (RlpReaderException e)
            {
                HandleRlpException<T>(size, e);
                throw;
            }
        }

        private void HandleRlpException<T>(int dataLength, RlpReaderException e) where T : P2PMessage
        {
            if (Logger.IsTrace) TraceRlpException(typeof(T).Name, e);
            if (Logger.IsTrace || NetworkDiagTracer.IsEnabled) ReportIn($"{typeof(T).Name} - Deserialization exception", dataLength);
        }

        private void HandleRlpLimitException<T>(int dataLength, RlpLimitException e) where T : P2PMessage
        {
            Session.InitiateDisconnect(DisconnectReason.MessageLimitsBreached, e.Message);
            if (Logger.IsTrace) TraceRlpLimitException(typeof(T).Name, e);
            if (Logger.IsTrace || NetworkDiagTracer.IsEnabled) ReportIn($"{typeof(T).Name} - Deserialization limit exception", dataLength);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceRlpException(string messageType, RlpReaderException exception) =>
            Logger.Trace($"Failed to deserialize message {messageType} on session {Session:hide}, with exception {exception:hide}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceRlpLimitException(string messageType, RlpLimitException exception) =>
            Logger.Trace($"Failed to deserialize message {messageType} on session {Session:hide} due to rlp limits, with exception {exception:hide}");

        protected T Deserialize<T>(ZeroPacket message) where T : P2PMessage
        {
            int size = message.Content.Length;
            try
            {
                T result = _serializer.Deserialize<T>(message);
                if (Logger.IsTrace) Logger.Trace($"{Counter} Got {typeof(T).Name}");

                return result;
            }
            catch (RlpLimitException e)
            {
                HandleRlpLimitException<T>(size, e);
                throw;
            }
            catch (RlpReaderException e)
            {
                HandleRlpException<T>(size, e);
                throw;
            }
        }

        protected internal void Send<T>(T message) where T : P2PMessage
        {
            Interlocked.Increment(ref Counter);
            if (Logger.IsTrace) Logger.Trace($"{Counter} Sending {typeof(T).Name}");
            if (NetworkDiagTracer.IsEnabled)
            {
                string messageString = message.ToString();
                int size = Session.DeliverMessage(message);
                NetworkDiagTracer.ReportOutgoingMessage(Session.Node?.Address, Name, messageString, size);
            }
            else
                Session.DeliverMessage(message);
        }

        protected async Task CheckProtocolInitTimeout()
        {
            try
            {
                Task<MessageBase> receivedInitMsgTask = _initCompletionSource.Task;
                using CancellationTokenSource delayCancellation = new();
                Task firstTask = await Task.WhenAny(receivedInitMsgTask, Task.Delay(InitTimeout, delayCancellation.Token));

                if (firstTask != receivedInitMsgTask)
                {
                    if (Logger.IsTrace)
                    {
                        Logger.Trace($"Disconnecting due to timeout for protocol init message ({Name}): {Session.RemoteNodeId:hide}");
                    }

                    _initCompletionSource.TrySetCanceled();
                    Session.InitiateDisconnect(DisconnectReason.ProtocolInitTimeout, "protocol init timeout");
                }
                else
                {
                    delayCancellation.Cancel();
                }
            }
            catch (Exception e)
            {
                if (Logger.IsError)
                {
                    Logger.Error("Error during p2pProtocol handler timeout logic", e);
                }
            }
        }

        protected void ReceivedProtocolInitMsg(MessageBase msg) => _initCompletionSource?.TrySetResult(msg);

        protected void ReportIn(MessageBase msg, int size)
        {
            if (Logger.IsTrace || NetworkDiagTracer.IsEnabled)
            {
                ReportIn(msg.ToString() ?? "", size);
            }
        }

        protected void ReportIn(string messageInfo, int size)
        {
            if (Logger.IsTrace)
                Logger.Trace($"IN {Counter:D5} {messageInfo}");

            if (NetworkDiagTracer.IsEnabled)
                NetworkDiagTracer.ReportIncomingMessage(Session?.Node?.Address, Name, messageInfo, size);
        }

        private protected void HandleCorrelatedResponse<TRequest, TResponse, TData>(
            MessageDictionary<TRequest, TData> requests,
            ZeroPacket message,
            int size,
            Func<TResponse, int, TData> selectData,
            Action<ReadOnlySpan<byte>, TRequest>? validate = null)
            where TRequest : P2PMessage, IEth66Message
            where TResponse : P2PMessage, IEth66Message
        {
            bool lateResponse = false;
            long lateResponseId = 0;
            using (MessageDictionary<TRequest, TData>.ResponseScope response = requests.BeginResponse(message.Content.Span))
            {
                if (response.IsExpired)
                {
                    lateResponse = true;
                    lateResponseId = response.RequestId;
                }
                else
                {
                    validate?.Invoke(message.Content.Span, response.Message);
                    TResponse responseMessage = Deserialize<TResponse>(message);
                    bool dataSelected = false;
                    try
                    {
                        ReportIn(responseMessage, size);
                        TData data = selectData(responseMessage, size);
                        dataSelected = true;
                        response.Complete(responseMessage.RequestId, data, size);
                    }
                    catch
                    {
                        if (!dataSelected)
                        {
                            responseMessage.TryDispose();
                        }

                        throw;
                    }
                }
            }

            if (lateResponse)
            {
                requests.TraceLateResponse(lateResponseId);
            }
        }

        /// <summary>
        /// Deserializes <paramref name="message"/> into <typeparamref name="TReq"/> and schedules
        /// <paramref name="handle"/> on the background task scheduler.
        /// Ownership: the deserialized request is owned by <paramref name="handle"/>.
        /// The handler must dispose the request (typically via <c>using var msg = request;</c>)
        /// on all paths including exceptions. If scheduling fails, the infrastructure disposes
        /// the request automatically.
        /// </summary>
        protected void HandleInBackground<TReq, TRes>(ZeroPacket message, Func<TReq, CancellationToken, Task<TRes>> handle) where TReq : P2PMessage where TRes : P2PMessage =>
            BackgroundTaskScheduler.TryScheduleSyncServe(DeserializeAndReport<TReq>(message), handle);

        protected void HandleInBackground<THandler, TReq, TRes, TRequestHandler>(ZeroPacket message)
            where THandler : ProtocolHandlerBase
            where TReq : P2PMessage
            where TRes : P2PMessage
            where TRequestHandler : struct, ISyncServeRequestHandler<THandler, TReq, TRes> =>
            BackgroundTaskScheduler.TryScheduleSyncServe<THandler, TReq, TRes, TRequestHandler>((THandler)this, DeserializeAndReport<TReq>(message));

        /// <inheritdoc cref="HandleInBackground{TReq, TRes}(ZeroPacket, Func{TReq, CancellationToken, Task{TRes}})"/>
        protected void HandleInBackground<TReq, TRes>(ZeroPacket message, Func<TReq, CancellationToken, ValueTask<TRes>> handle) where TReq : P2PMessage where TRes : P2PMessage =>
            BackgroundTaskScheduler.TryScheduleSyncServe(DeserializeAndReport<TReq>(message), handle);

        /// <inheritdoc cref="HandleInBackground{TReq, TRes}(ZeroPacket, Func{TReq, CancellationToken, Task{TRes}})"/>
        protected void HandleInBackground<TReq>(ZeroPacket message, Func<TReq, CancellationToken, ValueTask> handle) where TReq : P2PMessage =>
            BackgroundTaskScheduler.TryScheduleBackgroundTask(DeserializeAndReport<TReq>(message), handle);

        /// <summary>
        /// Deserializes <paramref name="message"/> into a request that leases the packet's buffer, and schedules
        /// <paramref name="handle"/> on the background task scheduler.
        /// </summary>
        /// <remarks>
        /// The leased buffer counts against the handler's retained-byte budget for sync-serve requests until the request finishes,
        /// so a peer cannot hold more than that budget in queued requests. Ownership is as for
        /// <see cref="HandleInBackground{TReq, TRes}(ZeroPacket, Func{TReq, CancellationToken, ValueTask{TRes}})"/>.
        /// </remarks>
        private protected void HandleLeasingRequestInBackground<TReq, TRes>(ZeroPacket message, Func<TReq, CancellationToken, ValueTask<TRes>> handle)
            where TReq : P2PMessage
            where TRes : P2PMessage
        {
            int leasedBytes = GetLeasedBytes(message);
            BackgroundTaskScheduler.TryScheduleSyncServe(DeserializeAndReport<TReq>(message), handle, leasedBytes);
        }

        /// <summary>Gets the size of the buffer that a lease on the packet's content keeps from being reused.</summary>
        private static int GetLeasedBytes(ZeroPacket packet) => packet switch
        {
            PooledPacket pooled => pooled.Buffer.Length,
            // Capacity is the size requested; a pooled DotNetty arena can round it up to a power of two, so that is charged as an upper bound.
            NettyBufferPacket netty => (int)BitOperations.RoundUpToPowerOf2((uint)GetRootBuffer(netty.Buffer).Capacity),
            _ => packet.Content.Length
        };

        // A slice or duplicate keeps its whole parent buffer alive.
        private static IByteBuffer GetRootBuffer(IByteBuffer buffer)
        {
            while (buffer.Unwrap() is { } parent)
            {
                buffer = parent;
            }

            return buffer;
        }

        private TReq DeserializeAndReport<TReq>(ZeroPacket message) where TReq : P2PMessage
        {
            TReq messageObject = Deserialize<TReq>(message);
            ReportIn(messageObject, message.Content.Length);
            return messageObject;
        }

        public virtual void RegisterWith(ISession session, IProtocolRegistrar registrar)
        {
            SetProtocolRegistrar(registrar);
            registrar.Register(session, this);
        }

        protected void SetProtocolRegistrar(IProtocolRegistrar registrar) =>
            _protocolRegistrar = registrar ?? throw new ArgumentNullException(nameof(registrar));

        protected void NotifyProtocolInitialized(ProtocolInitializedEventArgs args)
        {
            _protocolInitialized?.Invoke(this, args);
            _protocolRegistrar?.OnProtocolInitialized(Session, this, args);
        }

        protected void NotifySubprotocolRequested(string protocolCode, int version)
        {
            _subprotocolRequested?.Invoke(this, new ProtocolEventArgs(protocolCode, version));
            _protocolRegistrar?.OnSubprotocolRequested(Session, this, protocolCode, version);
        }

        protected void ClearProtocolEvents()
        {
            _protocolInitialized = null;
            _subprotocolRequested = null;
        }

        public abstract void Dispose();

        public abstract byte ProtocolVersion { get; }

        public abstract string ProtocolCode { get; }

        public abstract int MessageIdSpaceSize { get; }

        public abstract void Init();

        public abstract void HandleMessage(Packet message);

        public abstract void DisconnectProtocol(DisconnectReason disconnectReason, string details);

        public virtual event EventHandler<ProtocolInitializedEventArgs> ProtocolInitialized
        {
            add => _protocolInitialized += value;
            remove => _protocolInitialized -= value;
        }

        public virtual event EventHandler<ProtocolEventArgs> SubprotocolRequested
        {
            add => _subprotocolRequested += value;
            remove => _subprotocolRequested -= value;
        }
    }
}
