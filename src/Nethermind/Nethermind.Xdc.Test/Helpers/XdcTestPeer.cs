// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Network.P2P.Subprotocols.Eth.V65;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.Synchronization.Peers;
using Nethermind.TxPool;
using Nethermind.Xdc.P2P;
using NSubstitute;

namespace Nethermind.Xdc.Test.Helpers;

internal static class XdcTestPeer
{
    /// <summary>Creates an XDC protocol handler over a substitute session, which receives every message sent to the peer.</summary>
    public static (XdcProtocolHandler Handler, ISession Session) Create(
        XdcConsensusMessageHandler.Factory? consensusMessages = null,
        IMessageSerializationService? serializer = null)
    {
        ISession session = Substitute.For<ISession>();
        session.RemoteNodeId.Returns(TestItem.PublicKeyA);
        session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));

        INodeStatsManager nodeStatsManager = Substitute.For<INodeStatsManager>();
        nodeStatsManager.GetOrAdd(Arg.Any<Node>()).Returns(Substitute.For<INodeStats>());

        consensusMessages ??= new(
            Substitute.For<ITimeoutCertificateManager>(),
            Substitute.For<IVotesManager>(),
            Substitute.For<ISyncInfoManager>(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISyncPeerPool>(),
            LimboLogs.Instance);

        XdcProtocolHandler handler = new(
            consensusMessages,
            session,
            serializer ?? Substitute.For<IMessageSerializationService>(),
            nodeStatsManager,
            Substitute.For<ISyncServer>(),
            Substitute.For<IBackgroundTaskScheduler>(),
            Substitute.For<ITxPool>(),
            Substitute.For<IGossipPolicy>(),
            LimboLogs.Instance,
            Substitute.For<ITxGossipPolicy>());

        return (handler, session);
    }
}
