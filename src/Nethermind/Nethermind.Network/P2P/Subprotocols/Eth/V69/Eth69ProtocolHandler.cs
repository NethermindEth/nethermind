// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Collections;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V68;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V69;

/// <summary>
/// https://eips.ethereum.org/EIPS/eip-7642
/// </summary>
public class Eth69ProtocolHandler(
    ISession session,
    IMessageSerializationService serializer,
    INodeStatsManager nodeStatsManager,
    ISyncServer syncServer,
    IBackgroundTaskScheduler backgroundTaskScheduler,
    ITxPool txPool,
    IGossipPolicy gossipPolicy,
    IForkInfo forkInfo,
    ILogManager logManager,
    ITxPoolConfig txPoolConfig,
    IChainHeadSpecProvider specProvider,
    ITxGossipPolicy? transactionsGossipPolicy = null,
    TimeProvider? timeProvider = null)
    : Eth68ProtocolHandler(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool,
        gossipPolicy, forkInfo, logManager, txPoolConfig, specProvider, transactionsGossipPolicy, timeProvider), ISyncPeer, IStaticProtocolInfo
{
    /// <summary>Signature kept for handlers built against the earlier contract; uses the system clock.</summary>
    public Eth69ProtocolHandler(
        ISession session,
        IMessageSerializationService serializer,
        INodeStatsManager nodeStatsManager,
        ISyncServer syncServer,
        IBackgroundTaskScheduler backgroundTaskScheduler,
        ITxPool txPool,
        IGossipPolicy gossipPolicy,
        IForkInfo forkInfo,
        ILogManager logManager,
        ITxPoolConfig txPoolConfig,
        IChainHeadSpecProvider specProvider,
        ITxGossipPolicy? transactionsGossipPolicy)
        : this(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool, gossipPolicy, forkInfo, logManager,
            txPoolConfig, specProvider, transactionsGossipPolicy, TimeProvider.System)
    {
    }

    /// <inheritdoc />
    public ulong EarliestBlockNumber { get; private set; }
    private static readonly Func<ReceiptsMessage69, int, (IOwnedReadOnlyList<TxReceipt[]?>, long)> SelectReceipts =
        static (message, size) => (message.EthMessage.TxReceipts, size);
    private static readonly Action<ReadOnlySpan<byte>, GetReceiptsMessage> ValidateReceipts =
        static (content, request) => ThrowIfReceiptsExceedRequest(content, 1, request.EthMessage);

    public override string Name => "eth69";

    public new static byte Version => EthVersions.Eth69;
    public override byte ProtocolVersion => Version;

    public override int MessageIdSpaceSize => 18;

    protected override bool ReceiptsWithBloom => false;

    // Explicitly mark as not supported
    public override UInt256? TotalDifficulty
    {
        get => null;
        set { }
    }

    protected override bool HandleMessageCore(ZeroPacket message)
    {
        int size = message.Content.Length;
        switch (message.PacketType)
        {
            case Eth69MessageCode.Status:
                StatusMessage69 statusMsg = DeserializeStatus<StatusMessage69>(message);
                ReportIn(statusMsg, size);
                Handle(statusMsg);
                return true;
            case Eth69MessageCode.Receipts:
                HandleCorrelatedResponse(_receiptsRequests66, message, size, SelectReceipts, ValidateReceipts);
                return true;
            case Eth69MessageCode.GetReceipts:
                HandleInBackground<GetReceiptsMessage, ReceiptsMessage69>(message, Handle);
                return true;
            case Eth69MessageCode.BlockRangeUpdate:
                BlockRangeUpdateMessage blockRangeUpdateMsg = Deserialize<BlockRangeUpdateMessage>(message);
                ReportIn(blockRangeUpdateMsg, size);
                Handle(blockRangeUpdateMsg);
                return true;
            default:
                return base.HandleMessageCore(message);
        }
    }

    private void Handle(StatusMessage69 status)
    {
        if (_statusReceived)
        {
            throw new SubprotocolException("StatusMessage has already been received in the past");
        }

        _statusReceived = true;
        if (status.EarliestBlock > status.LatestBlock)
        {
            Disconnect(DisconnectReason.InvalidBlockRangeUpdate, $"Status earliest block {status.EarliestBlock} exceeds latest block {status.LatestBlock}.");
            return;
        }
        _remoteHeadBlockHash = status.LatestBlockHash;

        ReceivedProtocolInitMsg(status);

        SyncPeerProtocolInitializedEventArgs eventArgs = new(this)
        {
            NetworkId = status.NetworkId,
            BestHash = status.LatestBlockHash,
            GenesisHash = status.GenesisHash,
            Protocol = status.Protocol,
            ProtocolVersion = status.ProtocolVersion,
            ForkId = status.ForkId
        };

        Session.IsNetworkIdMatched = SyncServer.NetworkId == status.NetworkId;
        UpdateAdvertisedHead(status.EarliestBlock, status.LatestBlock, status.LatestBlockHash);
        NotifyProtocolInitialized(eventArgs);
    }

    private void Handle(BlockRangeUpdateMessage blockRangeUpdate)
    {
        if (blockRangeUpdate.EarliestBlock > blockRangeUpdate.LatestBlock)
        {
            Disconnect(
                DisconnectReason.InvalidBlockRangeUpdate,
                $"BlockRangeUpdate with earliest ({blockRangeUpdate.EarliestBlock}) > latest ({blockRangeUpdate.LatestBlock})."
            );
        }
        else if (blockRangeUpdate.LatestBlockHash.IsZero)
        {
            Disconnect(
                DisconnectReason.InvalidBlockRangeUpdate,
                "BlockRangeUpdate with latest block hash as zero."
            );
        }
        else
        {
            UpdateAdvertisedHead(blockRangeUpdate.EarliestBlock, blockRangeUpdate.LatestBlock, blockRangeUpdate.LatestBlockHash);
        }
    }

    private void UpdateAdvertisedHead(ulong earliest, ulong latest, Hash256 hash)
    {
        _remoteHeadBlockHash = hash;
        EarliestBlockNumber = earliest;
        SetHead(hash, latest);
    }

    private new async Task<ReceiptsMessage69> Handle(GetReceiptsMessage getReceiptsMessage, CancellationToken cancellationToken)
    {
        ReceiptsMessage message = await base.Handle(getReceiptsMessage, cancellationToken);
        return new(message.RequestId, message.EthMessage);
    }

    protected override void NotifyOfStatus(BlockHeader head)
    {
        StatusMessage69 statusMessage = new()
        {
            ProtocolVersion = ProtocolVersion,
            NetworkId = SyncServer.NetworkId,
            GenesisHash = SyncServer.Genesis.Hash!,
            ForkId = _forkInfo.GetForkId(head.Number, head.Timestamp),
            EarliestBlock = Math.Min(SyncServer.LowestBlock, head.Number),
            LatestBlock = head.Number,
            LatestBlockHash = head.Hash!
        };

        Send(statusMessage);
    }

    public void NotifyOfNewRange(BlockHeader earliest, BlockHeader latest)
    {
        if (earliest.Number > latest.Number)
            throw new ArgumentException($"Earliest block ({earliest.Number}) greater than latest ({latest.Number}) in BlockRangeUpdate.");

        if (latest.Hash is null || latest.Hash.IsZero)
            throw new ArgumentException($"Latest block ({latest.Number}) hash is not provided.");

        if (Logger.IsTrace)
            Logger.Trace($"OUT {Counter:D5} BlockRangeUpdate to {Node?.ToString("c"):hide}");

        BlockRangeUpdateMessage msg = new()
        {
            EarliestBlock = earliest.Number,
            LatestBlock = latest.Number,
            LatestBlockHash = latest.Hash
        };

        Send(msg);
    }
}
