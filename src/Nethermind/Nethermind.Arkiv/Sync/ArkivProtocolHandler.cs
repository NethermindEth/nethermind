// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.Rlpx;
using Nethermind.Stats;
using Nethermind.Stats.Model;

namespace Nethermind.Arkiv.Sync;

/// <summary>What a joining node asks of a peer over <c>arkiv/1</c>.</summary>
public interface IArkivSyncPeer
{
    Task<StateOfferMessage> GetStateOffer(ulong minNumber, CancellationToken token);
    Task<byte[]> GetStateChunk(Hash256 hash, long offset, int length, CancellationToken token);
}

/// <summary>
/// The <c>arkiv/1</c> satellite protocol (see <see cref="ArkivSyncProtocol"/>): serves this node's state files to peers
/// that state-sync, and asks peers for theirs. Registered on the peer's sync peer, as <c>snap</c> is.
/// </summary>
public sealed class ArkivProtocolHandler(
    ISession session,
    INodeStatsManager nodeStats,
    IMessageSerializationService serializer,
    IBackgroundTaskScheduler backgroundTaskScheduler,
    ILogManager logManager,
    ArkivChain chain)
    : ZeroProtocolHandlerBase(session, nodeStats, serializer, backgroundTaskScheduler, logManager), IArkivSyncPeer, IStaticProtocolInfo
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<long, TaskCompletionSource<ArkivSyncMessage>> _pending = new();

    public static byte Version => ArkivSyncProtocol.Version;
    public static string Code => ArkivSyncProtocol.Code;
    public override string Name => "arkiv1";
    public override byte ProtocolVersion => Version;
    public override string ProtocolCode => Code;
    public override int MessageIdSpaceSize => 4;
    protected override TimeSpan InitTimeout => Timeouts.Eth;

    public override void Init() => NotifyProtocolInitialized(new ProtocolInitializedEventArgs(this));

    protected override bool HandleMessageCore(ZeroPacket message)
    {
        switch (message.PacketType)
        {
            case ArkivSyncProtocol.GetStateOffer:
                HandleInBackground<GetStateOfferMessage, StateOfferMessage>(message, ServeOffer);
                return true;
            case ArkivSyncProtocol.GetStateChunk:
                HandleInBackground<GetStateChunkMessage, StateChunkMessage>(message, ServeChunk);
                return true;
            case ArkivSyncProtocol.StateOffer:
                Complete(Deserialize<StateOfferMessage>(message));
                return true;
            case ArkivSyncProtocol.StateChunk:
                Complete(Deserialize<StateChunkMessage>(message));
                return true;
            default:
                return false;
        }
    }

    // A request runs with a cancelled token when it waited in the queue past its deadline or block processing started
    // meanwhile. Throwing would disconnect the peer, so it is answered empty, and the peer asks again.
    private ValueTask<StateOfferMessage> ServeOffer(GetStateOfferMessage request, CancellationToken token)
    {
        using GetStateOfferMessage _ = request;
        ArkivServedState? state = token.IsCancellationRequested ? null : chain.ServedState(request.MinNumber);
        StateOfferMessage offer = state is null ? new StateOfferMessage() : new StateOfferMessage { Number = state.Number, Hash = state.Hash, Bytes = state.Bytes };
        offer.RequestId = request.RequestId;
        return ValueTask.FromResult(offer);
    }

    private ValueTask<StateChunkMessage> ServeChunk(GetStateChunkMessage request, CancellationToken token)
    {
        using GetStateChunkMessage _ = request;
        byte[] data = token.IsCancellationRequested ? [] : chain.ReadServedState(request.Hash, request.Offset, Math.Min(request.Length, ArkivSyncProtocol.MaxChunk));
        return ValueTask.FromResult(new StateChunkMessage { Data = data, RequestId = request.RequestId });
    }

    private void Complete(ArkivSyncMessage response)
    {
        if (_pending.TryRemove(response.RequestId, out TaskCompletionSource<ArkivSyncMessage>? waiting)) waiting.TrySetResult(response);
        else if (Logger.IsDebug) Logger.Debug($"arkiv/1: unrequested response {response.RequestId} from {Session:hide}");
    }

    // Generic in the request's type: Nethermind finds a message's serializer by its static type.
    private async Task<TResponse> Request<TRequest, TResponse>(TRequest request, CancellationToken token)
        where TRequest : ArkivSyncMessage
        where TResponse : ArkivSyncMessage
    {
        TaskCompletionSource<ArkivSyncMessage> waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[request.RequestId] = waiting;
        try
        {
            Send(request);
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(RequestTimeout);
            ArkivSyncMessage response = await waiting.Task.WaitAsync(timeout.Token);
            return response as TResponse ?? throw new InvalidOperationException($"arkiv/1: a peer answered {request.GetType().Name} with {response.GetType().Name}");
        }
        finally
        {
            _pending.TryRemove(request.RequestId, out _);
        }
    }

    public Task<StateOfferMessage> GetStateOffer(ulong minNumber, CancellationToken token) =>
        Request<GetStateOfferMessage, StateOfferMessage>(new GetStateOfferMessage { MinNumber = minNumber }, token);

    public async Task<byte[]> GetStateChunk(Hash256 hash, long offset, int length, CancellationToken token) =>
        (await Request<GetStateChunkMessage, StateChunkMessage>(new GetStateChunkMessage { Hash = hash, Offset = offset, Length = length }, token)).Data;

    public override void DisconnectProtocol(DisconnectReason disconnectReason, string details) => Dispose();

    public override void Dispose()
    {
        foreach (KeyValuePair<long, TaskCompletionSource<ArkivSyncMessage>> waiting in _pending)
        {
            waiting.Value.TrySetCanceled();
        }
        _pending.Clear();
    }
}

/// <summary>
/// Advertises <c>arkiv/1</c> when this node serves its state (<see cref="IArkivConfig.ServeState"/>) or may fetch a peer's
/// (<see cref="IArkivConfig.StateSync"/>): the protocol is negotiated only when both sides advertise it.
/// </summary>
public sealed class ArkivCapabilityResolver(IArkivConfig config) : IP2PCapabilityResolver
{
    public event Action? Changed { add { } remove { } }

    public void Resolve(ISet<Capability> capabilities)
    {
        if (config.ServeState || config.StateSync) capabilities.Add(new Capability(ArkivSyncProtocol.Code, ArkivSyncProtocol.Version));
    }
}
