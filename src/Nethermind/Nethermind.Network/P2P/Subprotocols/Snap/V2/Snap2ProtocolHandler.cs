// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Snap.V1;
using Nethermind.Network.P2P.Subprotocols.Snap.V2.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.State.SnapServer;
using Nethermind.Stats;

namespace Nethermind.Network.P2P.Subprotocols.Snap.V2;

public class Snap2ProtocolHandler : Snap1ProtocolHandler, ISnapSyncPeer, IStaticProtocolInfo
{
    public override string Name => "snap2";
    public new static byte Version => SnapVersions.Snap2;
    public override byte ProtocolVersion => Version;

    public override int MessageIdSpaceSize => 10;

    private readonly MessageDictionary<GetBlockAccessListsMessage, BlockAccessListsMessage> _getBlockAccessListsRequests;
    private static readonly Func<BlockAccessListsMessage, int, BlockAccessListsMessage> SelectBlockAccessLists =
        static (message, _) => message;

    /// <summary>Signature kept for handlers built against the earlier contract; uses the system clock.</summary>
    public Snap2ProtocolHandler(ISession session,
        INodeStatsManager nodeStats,
        IMessageSerializationService serializer,
        IBackgroundTaskScheduler backgroundTaskScheduler,
        ILogManager logManager,
        ISyncConfig syncConfig,
        ISnapServer snapServer)
        : this(session, nodeStats, serializer, backgroundTaskScheduler, logManager, syncConfig, snapServer, TimeProvider.System)
    {
    }

    public Snap2ProtocolHandler(ISession session,
        INodeStatsManager nodeStats,
        IMessageSerializationService serializer,
        IBackgroundTaskScheduler backgroundTaskScheduler,
        ILogManager logManager,
        ISyncConfig syncConfig,
        ISnapServer snapServer,
        TimeProvider? timeProvider = null)
        : base(session, nodeStats, serializer, backgroundTaskScheduler, logManager, syncConfig, snapServer, timeProvider) => _getBlockAccessListsRequests = new(this);

    protected override bool HandleMessageCore(ZeroPacket message)
    {
        int size = message.Content.Length;

        switch (message.PacketType)
        {
            case Snap1MessageCode.GetTrieNodes:
            case Snap1MessageCode.TrieNodes:
                return false;
            case Snap2MessageCode.GetBlockAccessLists:
                if (ShouldServeSnap())
                    HandleInBackground<GetBlockAccessListsMessage, BlockAccessListsMessage>(message, Handle);
                return true;
            case Snap2MessageCode.BlockAccessLists:
                HandleCorrelatedResponse(_getBlockAccessListsRequests, message, size, SelectBlockAccessLists);
                return true;
            default:
                return base.HandleMessageCore(message);
        }
    }

    private ValueTask<BlockAccessListsMessage> Handle(GetBlockAccessListsMessage getBlockAccessListsMessage, CancellationToken cancellationToken)
    {
        using GetBlockAccessListsMessage message = getBlockAccessListsMessage;
        BlockAccessListsMessage response = FulfillBlockAccessListsMessage(message, cancellationToken);
        response.RequestId = message.RequestId;
        return new ValueTask<BlockAccessListsMessage>(response);
    }

    private BlockAccessListsMessage FulfillBlockAccessListsMessage(GetBlockAccessListsMessage message, CancellationToken cancellationToken)
    {
        IByteArrayList blockAccessLists = SyncServer.GetBlockAccessLists(message.BlockHashes, message.Bytes, cancellationToken);
        return new BlockAccessListsMessage(blockAccessLists);
    }

    public async Task<IByteArrayList> GetBlockAccessLists(IReadOnlyList<ValueHash256> blockHashes, CancellationToken token)
    {
        BlockAccessListsMessage response = await _nodeStats.RunLatencyRequestSizer(RequestType.SnapRanges, bytesLimit =>
        {
            Request<GetBlockAccessListsMessage, BlockAccessListsMessage> request = new(new GetBlockAccessListsMessage
            {
                BlockHashes = blockHashes.ToPooledList(),
                Bytes = bytesLimit,
            });
            _getBlockAccessListsRequests.Send(request);
            return HandleResponse(request, TransferSpeedType.BlockAccessLists, static req => req.ToString() ?? nameof(GetBlockAccessListsMessage), token, recordResponseSpeed: false);
        });

        return response.BlockAccessLists;
    }

    Task<IByteArrayList> ISnapSyncPeer.GetBlockAccessLists(IReadOnlyList<ValueHash256> blockHashes, CancellationToken token) => GetBlockAccessLists(blockHashes, token);
}
