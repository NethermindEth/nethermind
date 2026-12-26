// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Stats;
using Nethermind.Stats.Model;

namespace Nethermind.Network.P2P.ProtocolHandlers
{
    public abstract class ZeroProtocolHandlerBase(
        ISession session,
        INodeStatsManager nodeStats,
        IMessageSerializationService serializer,
        IBackgroundTaskScheduler backgroundTaskScheduler,
        ILogManager logManager,
        TimeProvider? timeProvider)
        : ProtocolHandlerBase(session, nodeStats, serializer, backgroundTaskScheduler, logManager, timeProvider)
    {
        public ZeroProtocolHandlerBase(
            ISession session,
            INodeStatsManager nodeStats,
            IMessageSerializationService serializer,
            IBackgroundTaskScheduler backgroundTaskScheduler,
            ILogManager logManager)
            : this(session, nodeStats, serializer, backgroundTaskScheduler, logManager, TimeProvider.System)
        {
        }

        protected readonly INodeStats _nodeStats = nodeStats.GetStatsOrNull(session.Node) ?? new NodeStatsLight(session.Node);

        public override void HandleMessage(ZeroPacket message)
        {
            BeforeHandleMessage(message);
            if (!HandleMessageCore(message))
            {
                string details = $"Unknown message type {message.PacketType} received on protocol {ProtocolCode}/{ProtocolVersion}";
                if (Logger.IsDebug) Logger.Debug($"{Session:hide} {details:hide}");
                Session.InitiateDisconnect(DisconnectReason.BreachOfProtocol, details);
            }
        }

        protected virtual void BeforeHandleMessage(ZeroPacket message) { }

        protected abstract bool HandleMessageCore(ZeroPacket message);

        protected Task<TResponse> SendRequestGeneric<TRequest, TResponse>(
            MessageQueue<TRequest, TResponse> messageQueue,
            TRequest message,
            TransferSpeedType speedType,
            Func<TRequest, string> describeRequestFunc,
            CancellationToken token
        ) where TRequest : P2PMessage
        {
            Request<TRequest, TResponse> request = new(message);
            messageQueue.Send(request);

            return HandleResponse(request, speedType, describeRequestFunc, token);
        }

        protected Task<TResponse> HandleResponse<TRequest, TResponse>(
            Request<TRequest, TResponse> request,
            TransferSpeedType speedType,
            Func<TRequest, string> describeRequestFunc,
            CancellationToken token)
            => HandleResponse(request, speedType, describeRequestFunc, token, speedType != TransferSpeedType.NodeData);

        protected Task<TResponse> HandleResponse<TRequest, TResponse>(
            Request<TRequest, TResponse> request,
            TransferSpeedType speedType,
            Func<TRequest, string> describeRequestFunc,
            CancellationToken token,
            bool recordResponseSpeed)
            => HandleResponseInner(request, speedType, describeRequestFunc, token, recordResponseSpeed).Unwrap();

        private async Task<Task<TResponse>> HandleResponseInner<TRequest, TResponse>(
            Request<TRequest, TResponse> request,
            TransferSpeedType speedType,
            Func<TRequest, string> describeRequestFunc,
            CancellationToken token,
            bool recordResponseSpeed
        )
        {
            Task<TResponse> task = request.CompletionSource.Task;

            using CancellationTokenSource delayCancellation = new();
            using CancellationTokenSource compositeCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, delayCancellation.Token);
            CancellationToken cancellationToken = compositeCancellation.Token;

            Task firstTask = await Task.WhenAny(task, Task.Delay(Timeouts.Eth, cancellationToken));

            if (ReferenceEquals(firstTask, task))
            {
                delayCancellation.Cancel();

                if (task.IsCompletedSuccessfully)
                {
                    long elapsed = request.FinishMeasuringTime();
                    long bytesPerMillisecond = (long)((decimal)request.ResponseSize / Math.Max(1, elapsed));
                    if (Logger.IsTrace) Logger.Trace($"{this:hide} speed is {request.ResponseSize}/{elapsed} = {bytesPerMillisecond}");
                    if (recordResponseSpeed) StatsManager.ReportTransferSpeedEvent(Session.Node, speedType, bytesPerMillisecond);
                }
                else
                {
                    if (recordResponseSpeed) StatsManager.ReportTransferSpeedEvent(Session.Node, speedType, 0L);
                    if (Logger.IsTrace) Logger.Trace($"{Session:hide} Request {(task.IsCanceled ? "cancelled" : "failed")}: {describeRequestFunc(request.Message)}");
                }
            }
            else
            {
                // TrySetCanceled first: if it succeeds we own the TCS and need to
                // dispose any late-arriving response. If it fails, the response was
                // already set by Handle() and the caller owns the data — registering
                // a disposal continuation would dispose data the caller still holds.
                if (request.CompletionSource.TrySetCanceled(cancellationToken))
                {
                    _ = task.ContinueWith(static t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            t.Result.TryDispose();
                        }
                    }, CancellationToken.None);
                }

                if (recordResponseSpeed) StatsManager.ReportTransferSpeedEvent(Session.Node, speedType, 0L);

                if (Logger.IsTrace) TraceRequestTimeout(describeRequestFunc(request.Message));
            }

            return task;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceRequestTimeout(string requestDescription) =>
            Logger.Trace($"{Session:hide} Request timeout in {requestDescription:hide}");
    }
}
