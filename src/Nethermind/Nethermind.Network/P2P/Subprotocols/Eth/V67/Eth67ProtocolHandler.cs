// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus;
using Nethermind.Consensus.Scheduler;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Eth.V66;
using Nethermind.Network.Rlpx;
using Nethermind.Stats;
using Nethermind.Synchronization;
using Nethermind.TxPool;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V67;

/// <summary>
/// https://github.com/ethereum/EIPs/blob/master/EIPS/eip-4938.md
/// </summary>
public class Eth67ProtocolHandler(
    ISession session,
    IMessageSerializationService serializer,
    INodeStatsManager nodeStatsManager,
    ISyncServer syncServer,
    IBackgroundTaskScheduler backgroundTaskScheduler,
    ITxPool txPool,
    IGossipPolicy gossipPolicy,
    IForkInfo forkInfo,
    ILogManager logManager,
    ITxGossipPolicy? transactionsGossipPolicy = null,
    TimeProvider? timeProvider = null)
    : Eth66ProtocolHandler(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool,
        gossipPolicy, forkInfo, logManager, transactionsGossipPolicy, timeProvider), IStaticProtocolInfo
{
    /// <summary>Signature kept for handlers built against the earlier contract; uses the system clock.</summary>
    public Eth67ProtocolHandler(
        ISession session,
        IMessageSerializationService serializer,
        INodeStatsManager nodeStatsManager,
        ISyncServer syncServer,
        IBackgroundTaskScheduler backgroundTaskScheduler,
        ITxPool txPool,
        IGossipPolicy gossipPolicy,
        IForkInfo forkInfo,
        ILogManager logManager,
        ITxGossipPolicy? transactionsGossipPolicy)
        : this(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool, gossipPolicy, forkInfo, logManager,
            transactionsGossipPolicy, TimeProvider.System)
    {
    }

    public override string Name => "eth67";

    public new static byte Version => EthVersions.Eth67;
    public override byte ProtocolVersion => Version;

    /// <remarks>eth/67 removed GetNodeData and NodeData (EIP-4938).</remarks>
    public override bool CanGetNodeData => false;

    protected override bool HandleMessageCore(ZeroPacket message)
    {
        switch (message.PacketType)
        {
            case Eth66MessageCode.GetNodeData:
            case Eth66MessageCode.NodeData:
                // eth/67 removed these codes — peers emitting them are breaching the protocol
                return false;
            default:
                return base.HandleMessageCore(message);
        }
    }
}
