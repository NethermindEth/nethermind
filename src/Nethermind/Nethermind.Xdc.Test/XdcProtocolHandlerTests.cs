// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using CancellationToken = System.Threading.CancellationToken;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Collections;
using Nethermind.Core.Test;
using Nethermind.Network.P2P.Subprotocols;
using Nethermind.Network.P2P.Subprotocols.Eth.V63;
using Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages;
using DotNetty.Buffers;
using Nethermind.Consensus;
using Nethermind.Consensus.Scheduler;
using Nethermind.Stats;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V65;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.Peers;
using Nethermind.Xdc.P2P;
using Nethermind.Xdc.Types;
using NSubstitute;
using NUnit.Framework;
using System;
using Nethermind.Blockchain;
using Nethermind.Core;

using System.Collections.Generic;
using System.Linq;
using Nethermind.Network.Test;

namespace Nethermind.Xdc.Test;

[TestFixture, Parallelizable(ParallelScope.All)]
public class XdcProtocolHandlerTests
{
    // An empty list for the block info, a 65-byte signature and gap number 0
    private const string VoteWithoutBlockInfo = "f845c0b841"
        + "0101010101010101010101010101010101010101010101010101010101010101"
        + "0101010101010101010101010101010101010101010101010101010101010101"
        + "0080";

    internal static (XdcProtocolHandler handler, IMessageSerializationService serializer, ISession session,
        IVotesManager votesManager, ITimeoutCertificateManager timeoutManager, ISyncInfoManager syncInfoManager)
        CreateAll(int suggestedAheadOfHead = 0, ulong headNumber = 100, ISyncPeerPool? syncPeerPool = null, INodeStats? nodeStats = null,
            IMessageSerializationService? serializationService = null, ISyncServer? syncServer = null)
    {
        IVotesManager votesManager = Substitute.For<IVotesManager>();
        ITimeoutCertificateManager timeoutManager = Substitute.For<ITimeoutCertificateManager>();
        ISyncInfoManager syncInfoManager = Substitute.For<ISyncInfoManager>();
        IMessageSerializationService serializer = serializationService ?? Substitute.For<IMessageSerializationService>();
        ISession session = Substitute.For<ISession>();
        session.RemoteNodeId.Returns(TestItem.PublicKeyA);
        session.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));

        INodeStatsManager nodeStatsManager = Substitute.For<INodeStatsManager>();
        nodeStatsManager.GetOrAdd(Arg.Any<Node>()).Returns(nodeStats ?? Substitute.For<INodeStats>());
        nodeStatsManager.GetStatsOrNull(Arg.Any<Node>()).Returns(c => nodeStatsManager.GetOrAdd(c.Arg<Node>()));

        IBlockTree blockTree = Substitute.For<IBlockTree>();
        BlockHeader headHeader = Build.A.BlockHeader.WithNumber(headNumber).TestObject;
        Block headBlock = Build.A.Block.WithHeader(headHeader).TestObject;
        blockTree.Head.Returns(headBlock);
        BlockHeader bestSuggested = suggestedAheadOfHead == 0
            ? headHeader
            : Build.A.BlockHeader.WithNumber(headHeader.Number + (ulong)suggestedAheadOfHead).TestObject;
        blockTree.FindBestSuggestedHeader().Returns(bestSuggested);

        XdcConsensusMessageHandler.Factory consensusMessages =
            new(timeoutManager, votesManager, syncInfoManager, blockTree,
                syncPeerPool ?? Substitute.For<ISyncPeerPool>(), LimboLogs.Instance);

        XdcProtocolHandler handler = new(
            consensusMessages,
            session,
            serializer,
            nodeStatsManager,
            syncServer ?? Substitute.For<ISyncServer>(),
            Substitute.For<IBackgroundTaskScheduler>(),
            Substitute.For<ITxPool>(),
            Substitute.For<IGossipPolicy>(),
            LimboLogs.Instance,
            Substitute.For<ITxGossipPolicy>());

        return (handler, serializer, session, votesManager, timeoutManager, syncInfoManager);
    }

    private static NettyBufferPacket CreatePacket(int packetType)
    {
        IByteBuffer buffer = Unpooled.Buffer();
        NettyBufferPacket packet = new(buffer);
        packet.PacketType = (byte)packetType;
        return packet;
    }

    [Test]
    public async Task Legacy_responses_require_pending_requests_before_decoding(
        [Values(Eth62MessageCode.BlockHeaders, Eth62MessageCode.BlockBodies, Eth63MessageCode.NodeData)] int packetType,
        [Values] bool solicited)
    {
        static async Task DisposeResult<T>(Task<T> request) where T : IDisposable?
        {
            using T result = await request;
        }

        (XdcProtocolHandler handler, IMessageSerializationService serializer, ISession session, _, _, _) =
            CreateAll(nodeStats: new NodeStatsLight(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303)));
        using (handler)
        using (CompositeDisposable disposables = [])
        {
            session.When(s => s.DeliverMessage(Arg.Any<P2PMessage>()))
                .Do(call => call.Arg<P2PMessage>().AddTo(disposables));
            HandleIncomingStatus(handler, serializer);
            NettyBufferPacket packet = CreatePacket(packetType);
            try
            {
                serializer.Deserialize<BlockHeadersMessage>(packet)
                    .Returns(new BlockHeadersMessage(IOwnedReadOnlyList<BlockHeader>.Empty));
                serializer.Deserialize<BlockBodiesMessage>(packet)
                    .Returns(new BlockBodiesMessage(Array.Empty<Block>()));
                serializer.Deserialize<NodeDataMessage>(packet).Returns(new NodeDataMessage(null));
                Task? request = solicited ? packetType switch
                {
                    Eth62MessageCode.BlockHeaders => DisposeResult(((ISyncPeer)handler).GetBlockHeaders(1, 1, 0, CancellationToken.None)),
                    Eth62MessageCode.BlockBodies => DisposeResult(((ISyncPeer)handler).GetBlockBodies([TestItem.KeccakA], CancellationToken.None)),
                    _ => DisposeResult(handler.GetNodeData([TestItem.KeccakA], CancellationToken.None))
                } : null;
                serializer.ClearReceivedCalls();

                if (request is not null)
                {
                    handler.HandleMessage(packet);
                    await request;
                }
                else
                {
                    Assert.Throws<SubprotocolException>(() => handler.HandleMessage(packet));
                }

                serializer.Received(solicited && packetType == Eth62MessageCode.BlockHeaders ? 1 : 0)
                    .Deserialize<BlockHeadersMessage>(packet);
                serializer.Received(solicited && packetType == Eth62MessageCode.BlockBodies ? 1 : 0)
                    .Deserialize<BlockBodiesMessage>(packet);
                serializer.Received(solicited && packetType == Eth63MessageCode.NodeData ? 1 : 0)
                    .Deserialize<NodeDataMessage>(packet);
            }
            finally
            {
                packet.Release();
            }
        }
    }

    private static Vote CreateVote(ulong round = 1)
    {
        BlockRoundInfo blockInfo = new(TestItem.KeccakA, round, 100);
        return new Vote(blockInfo, 0, new Signature(new byte[64], 0));
    }

    private static Timeout CreateTimeout(ulong round = 1)
        => new(round, new Signature(new byte[64], 0), 0);

    private static void HandleIncomingStatus(XdcProtocolHandler handler, IMessageSerializationService serializer)
    {
        ZeroPacket packet = CreatePacket(Eth62MessageCode.Status);
        serializer.Deserialize<StatusMessage>(packet).Returns(new StatusMessage());
        handler.HandleMessage(packet);
    }

    private static SyncInfo CreateSyncInfo(ulong qcRound = 1, bool isMine = false)
    {
        BlockRoundInfo blockInfo = new(TestItem.KeccakA, qcRound, 100);
        QuorumCertificate qc = new(blockInfo, Array.Empty<Signature>(), 0);
        TimeoutCertificate tc = new(1, Array.Empty<Signature>(), 0);
        return new SyncInfo(qc, tc, isMine);
    }


    [Test]
    public void HandleMessage_VoteMsg_RoutesToVotesManager()
    {
        (XdcProtocolHandler handler, IMessageSerializationService serializer, _,
            IVotesManager votesManager, _, _) = CreateAll();
        using (handler)
        {
            Vote vote = CreateVote(round: 5);
            ZeroPacket packet = CreatePacket(XdcMessageCode.VoteMsg);
            serializer.Deserialize<VoteMsg>(packet).Returns(new VoteMsg { Vote = vote });

            HandleIncomingStatus(handler, serializer);
            handler.HandleMessage(packet);

            votesManager.Received(1).OnReceiveVote(vote);
        }
    }

    [Test]
    public void HandleMessage_TimeoutMsg_RoutesToTimeoutManager()
    {
        (XdcProtocolHandler handler, IMessageSerializationService serializer, _,
            _, ITimeoutCertificateManager timeoutManager, _) = CreateAll();
        using (handler)
        {
            Timeout timeout = CreateTimeout(round: 3);
            ZeroPacket packet = CreatePacket(XdcMessageCode.TimeoutMsg);
            serializer.Deserialize<TimeoutMsg>(packet).Returns(new TimeoutMsg { Timeout = timeout });

            HandleIncomingStatus(handler, serializer);
            handler.HandleMessage(packet);

            timeoutManager.Received(1).OnReceiveTimeout(timeout);
        }
    }

    [TestCase(XdcMessageCode.VoteMsg, "c0", TestName = "Vote message without a vote")]
    [TestCase(XdcMessageCode.VoteMsg, VoteWithoutBlockInfo, TestName = "Vote message without block info")]
    [TestCase(XdcMessageCode.TimeoutMsg, "c0", TestName = "Timeout message without a timeout")]
    public void HandleMessage_EmptyConsensusMessage_IsRejectedAsMalformed(int packetType, string payload)
    {
        (XdcProtocolHandler handler, IMessageSerializationService serializer, _,
            IVotesManager votesManager, ITimeoutCertificateManager timeoutManager, _) = CreateAll();
        using (handler)
        {
            ZeroPacket packet = CreatePacket((byte)packetType);
            byte[] data = Bytes.FromHexString(payload);
            serializer.Deserialize<VoteMsg>(packet).Returns(_ => new VoteMsgSerializer().Deserialize(data));
            serializer.Deserialize<TimeoutMsg>(packet).Returns(_ => new TimeoutMsgSerializer().Deserialize(data));

            HandleIncomingStatus(handler, serializer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => handler.HandleMessage(packet), Throws.InstanceOf<RlpReaderException>());
                votesManager.DidNotReceiveWithAnyArgs().OnReceiveVote(default!);
                timeoutManager.DidNotReceiveWithAnyArgs().OnReceiveTimeout(default!);
            }
        }
    }

    // XDPoSChain processes the QC first: the TC's round change may start a proposal, which has to see the newest QC.
    [Test]
    public void HandleMessage_SyncInfoMsg_ProcessesQuorumCertificateBeforeTimeoutCertificate()
    {
        (XdcProtocolHandler handler, IMessageSerializationService serializer, _,
            _, _, ISyncInfoManager syncInfoManager) = CreateAll();
        using (handler)
        {
            SyncInfo syncInfo = CreateSyncInfo(qcRound: 10);
            ZeroPacket packet = CreatePacket(XdcMessageCode.SyncInfoMsg);
            serializer.Deserialize<SyncInfoMsg>(packet).Returns(new SyncInfoMsg { SyncInfo = syncInfo });

            HandleIncomingStatus(handler, serializer);
            handler.HandleMessage(packet);

            Received.InOrder(() =>
            {
                syncInfoManager.ProcessQuorumCertificate(syncInfo.HighestQuorumCert);
                syncInfoManager.ProcessTimeoutCertificate(syncInfo.HighestTimeoutCert);
            });
        }
    }

    // An empty RLP list decodes to a null SyncInfo, so a peer can send a message carrying nothing at all.
    [Test]
    public void HandleMessage_SyncInfoMsgWithoutContent_IsSkippedInsteadOfThrowing()
    {
        (XdcProtocolHandler handler, IMessageSerializationService serializer, _,
            _, _, ISyncInfoManager syncInfoManager) = CreateAll();
        using (handler)
        {
            ZeroPacket packet = CreatePacket(XdcMessageCode.SyncInfoMsg);
            serializer.Deserialize<SyncInfoMsg>(packet).Returns(new SyncInfoMsg { SyncInfo = null });

            HandleIncomingStatus(handler, serializer);
            Assert.DoesNotThrow(() => handler.HandleMessage(packet));

            syncInfoManager.Received(1).ProcessQuorumCertificate(null);
            syncInfoManager.Received(1).ProcessTimeoutCertificate(null);
        }
    }

    // A SyncInfo that advanced us is forwarded to the other peers the way a vote or a timeout is, and the
    // per-peer filter keeps it from going straight back to the peer it came from.
    [Test]
    public void HandleMessage_SyncInfoMsgThatAdvancedUs_IsRelayedToTheOtherPeers()
    {
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        (XdcProtocolHandler handler, IMessageSerializationService serializer, ISession session,
            _, _, ISyncInfoManager syncInfoManager) = CreateAll(syncPeerPool: syncPeerPool);
        (XdcProtocolHandler otherHandler, _, ISession otherSession, _, _, _) = CreateAll();
        using (handler)
        using (otherHandler)
        {
            syncPeerPool.AllPeers.Returns([new PeerInfo(handler), new PeerInfo(otherHandler)]);
            SyncInfo syncInfo = CreateSyncInfo(qcRound: 10);
            ZeroPacket packet = CreatePacket(XdcMessageCode.SyncInfoMsg);
            serializer.Deserialize<SyncInfoMsg>(packet).Returns(new SyncInfoMsg { SyncInfo = syncInfo });

            // One accepted half is enough to pass the message on.
            syncInfoManager.ProcessQuorumCertificate(syncInfo.HighestQuorumCert).Returns((string?)null);
            syncInfoManager.ProcessTimeoutCertificate(syncInfo.HighestTimeoutCert).Returns("TC is stale");

            HandleIncomingStatus(handler, serializer);
            handler.HandleMessage(packet);

            otherSession.Received(1).DeliverMessage(Arg.Any<SyncInfoMsg>());
            session.DidNotReceive().DeliverMessage(Arg.Any<SyncInfoMsg>());
        }
    }

    [Test]
    public void HandleMessage_SyncInfoMsgWithNothingNewInIt_IsNotRelayed()
    {
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        (XdcProtocolHandler handler, IMessageSerializationService serializer, _,
            _, _, ISyncInfoManager syncInfoManager) = CreateAll(syncPeerPool: syncPeerPool);
        (XdcProtocolHandler otherHandler, _, ISession otherSession, _, _, _) = CreateAll();
        using (handler)
        using (otherHandler)
        {
            syncPeerPool.AllPeers.Returns([new PeerInfo(otherHandler)]);
            SyncInfo syncInfo = CreateSyncInfo(qcRound: 10);
            ZeroPacket packet = CreatePacket(XdcMessageCode.SyncInfoMsg);
            serializer.Deserialize<SyncInfoMsg>(packet).Returns(new SyncInfoMsg { SyncInfo = syncInfo });
            syncInfoManager.ProcessQuorumCertificate(syncInfo.HighestQuorumCert).Returns("QC is stale");
            syncInfoManager.ProcessTimeoutCertificate(syncInfo.HighestTimeoutCert).Returns("TC is stale");

            HandleIncomingStatus(handler, serializer);
            handler.HandleMessage(packet);

            otherSession.DidNotReceive().DeliverMessage(Arg.Any<SyncInfoMsg>());
        }
    }

    [Test]
    public void SendVote_FirstVote_IsDelivered()
    {
        (XdcProtocolHandler handler, _, ISession session, _, _, _) = CreateAll();
        using (handler)
        {
            Vote vote = CreateVote(round: 1);

            ((IXdcConsensusPeer)handler).SendVote(vote);

            session.Received(1).DeliverMessage(Arg.Any<VoteMsg>());
        }
    }

    [Test]
    public void SendVote_SameVoteSentTwice_IsDeliveredOnlyOnce()
    {
        (XdcProtocolHandler handler, _, ISession session, _, _, _) = CreateAll();
        using (handler)
        {
            Vote vote = CreateVote(round: 7);

            ((IXdcConsensusPeer)handler).SendVote(vote);
            ((IXdcConsensusPeer)handler).SendVote(vote);

            session.Received(1).DeliverMessage(Arg.Any<VoteMsg>());
        }
    }

    [Test]
    public void SendVote_TwoDifferentVotes_BothDelivered()
    {
        (XdcProtocolHandler handler, _, ISession session, _, _, _) = CreateAll();
        using (handler)
        {
            Vote vote1 = CreateVote(round: 1);
            Vote vote2 = CreateVote(round: 2);

            ((IXdcConsensusPeer)handler).SendVote(vote1);
            ((IXdcConsensusPeer)handler).SendVote(vote2);

            session.Received(2).DeliverMessage(Arg.Any<VoteMsg>());
        }
    }

    [Test]
    public void SendTimeout_FirstTimeout_IsDelivered()
    {
        (XdcProtocolHandler handler, _, ISession session, _, _, _) = CreateAll();
        using (handler)
        {
            Timeout timeout = CreateTimeout(round: 1);

            ((IXdcConsensusPeer)handler).SendTimeout(timeout);

            session.Received(1).DeliverMessage(Arg.Any<TimeoutMsg>());
        }
    }

    [Test]
    public void SendTimeout_SameTimeoutSentTwice_IsDeliveredOnlyOnce()
    {
        (XdcProtocolHandler handler, _, ISession session, _, _, _) = CreateAll();
        using (handler)
        {
            Timeout timeout = CreateTimeout(round: 4);

            ((IXdcConsensusPeer)handler).SendTimeout(timeout);
            ((IXdcConsensusPeer)handler).SendTimeout(timeout);

            session.Received(1).DeliverMessage(Arg.Any<TimeoutMsg>());
        }
    }

    [Test]
    public void SendTimeout_TwoDifferentTimeouts_BothDelivered()
    {
        (XdcProtocolHandler handler, _, ISession session, _, _, _) = CreateAll();
        using (handler)
        {
            Timeout timeout1 = CreateTimeout(round: 1);
            Timeout timeout2 = CreateTimeout(round: 2);

            ((IXdcConsensusPeer)handler).SendTimeout(timeout1);
            ((IXdcConsensusPeer)handler).SendTimeout(timeout2);

            session.Received(2).DeliverMessage(Arg.Any<TimeoutMsg>());
        }
    }

    [Test]
    public void SendSyncInfo_IsDelivered()
    {
        (XdcProtocolHandler handler, _, ISession session, _, _, _) = CreateAll();
        using (handler)
        {
            SyncInfo syncInfo = CreateSyncInfo(qcRound: 5);

            ((IXdcConsensusPeer)handler).SendSyncInfo(syncInfo);

            session.Received(1).DeliverMessage(Arg.Any<SyncInfoMsg>());
        }
    }

    // Our own announcement is a liveness signal, so an unchanged one still has to go out again;
    // a relayed one is deduplicated per peer, the way a vote or a timeout is.
    [TestCase(true, 2)]
    [TestCase(false, 1)]
    public void SendSyncInfo_SameSyncInfoTwice_IsDeliveredAgainOnlyIfItIsOurs(bool isMine, int expectedDeliveries)
    {
        (XdcProtocolHandler handler, _, ISession session, _, _, _) = CreateAll();
        using (handler)
        {
            SyncInfo syncInfo = CreateSyncInfo(qcRound: 5, isMine: isMine);

            ((IXdcConsensusPeer)handler).SendSyncInfo(syncInfo);
            ((IXdcConsensusPeer)handler).SendSyncInfo(syncInfo);

            session.Received(expectedDeliveries).DeliverMessage(Arg.Any<SyncInfoMsg>());
        }
    }

    [Test]
    public void HandleMessage_VoteAndTimeoutMsgWhileSyncing_AreIgnoredWithoutDisconnect()
    {
        (XdcProtocolHandler handler, IMessageSerializationService serializer, ISession session,
            IVotesManager votesManager, ITimeoutCertificateManager timeoutManager, _)
            = CreateAll(suggestedAheadOfHead: 900);
        using (handler)
        {
            HandleIncomingStatus(handler, serializer);

            handler.HandleMessage(CreatePacket(XdcMessageCode.VoteMsg));
            handler.HandleMessage(CreatePacket(XdcMessageCode.TimeoutMsg));

            votesManager.DidNotReceive().OnReceiveVote(Arg.Any<Vote>());
            timeoutManager.DidNotReceive().OnReceiveTimeout(Arg.Any<Timeout>());
            session.DidNotReceive().InitiateDisconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
        }
    }

    [Test]
    public void HandleMessage_VoteAndTimeoutMsgAtGenesisBootstrap_AreProcessed()
    {
        // At genesis, with nothing beyond it known to us or our peers, every node reports isSyncing
        // (bestSuggested == 0) - without a bootstrap exemption a chain stuck at genesis could never
        // exchange the timeout/vote messages needed to form a TC and elect a later round's leader.
        (XdcProtocolHandler handler, IMessageSerializationService serializer, _,
            IVotesManager votesManager, ITimeoutCertificateManager timeoutManager, _)
            = CreateAll(headNumber: 0);
        using (handler)
        {
            HandleIncomingStatus(handler, serializer);

            Vote vote = CreateVote(round: 3);
            ZeroPacket votePacket = CreatePacket(XdcMessageCode.VoteMsg);
            serializer.Deserialize<VoteMsg>(votePacket).Returns(new VoteMsg { Vote = vote });
            handler.HandleMessage(votePacket);

            Timeout timeout = CreateTimeout(round: 3);
            ZeroPacket timeoutPacket = CreatePacket(XdcMessageCode.TimeoutMsg);
            serializer.Deserialize<TimeoutMsg>(timeoutPacket).Returns(new TimeoutMsg { Timeout = timeout });
            handler.HandleMessage(timeoutPacket);

            votesManager.Received(1).OnReceiveVote(vote);
            timeoutManager.Received(1).OnReceiveTimeout(timeout);
        }
    }

    [Test]
    public void HandleMessage_VoteAndTimeoutMsgWhileSyncingAnExistingChainFromGenesis_AreIgnored()
    {
        // A node joining an existing chain also sits at head 0 for the whole header/state-sync window,
        // but its peers have announced blocks far beyond genesis (bestSuggested >> 0) - the bootstrap
        // exemption must not mistake that for a fresh chain nobody has produced a block on yet.
        (XdcProtocolHandler handler, IMessageSerializationService serializer, ISession session,
            IVotesManager votesManager, ITimeoutCertificateManager timeoutManager, _)
            = CreateAll(suggestedAheadOfHead: 1000, headNumber: 0);
        using (handler)
        {
            HandleIncomingStatus(handler, serializer);

            handler.HandleMessage(CreatePacket(XdcMessageCode.VoteMsg));
            handler.HandleMessage(CreatePacket(XdcMessageCode.TimeoutMsg));

            votesManager.DidNotReceive().OnReceiveVote(Arg.Any<Vote>());
            timeoutManager.DidNotReceive().OnReceiveTimeout(Arg.Any<Timeout>());
            session.DidNotReceive().InitiateDisconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
        }
    }

    [Test]
    public void HandleMessage_SyncInfoMsgWhileSyncing_IsNeverIgnored()
    {
        // SyncInfo is the node's own catch-up path (carries the network's HighestQC/HighestTC) and
        // already guards each certificate itself, so unlike Vote/Timeout it must never be dropped
        // by the syncing check - not even while genuinely far behind, as this test's 900-block gap
        // simulates.
        (XdcProtocolHandler handler, IMessageSerializationService serializer, _,
            _, _, ISyncInfoManager syncInfoManager)
            = CreateAll(suggestedAheadOfHead: 900);
        using (handler)
        {
            HandleIncomingStatus(handler, serializer);

            SyncInfo syncInfo = CreateSyncInfo(qcRound: 10);
            ZeroPacket syncInfoPacket = CreatePacket(XdcMessageCode.SyncInfoMsg);
            serializer.Deserialize<SyncInfoMsg>(syncInfoPacket).Returns(new SyncInfoMsg { SyncInfo = syncInfo });

            handler.HandleMessage(syncInfoPacket);

            syncInfoManager.Received(1).ProcessQuorumCertificate(syncInfo.HighestQuorumCert);
            syncInfoManager.Received(1).ProcessTimeoutCertificate(syncInfo.HighestTimeoutCert);
        }
    }

    [Test]
    public void HandleMessage_XdcMessageWithinSyncTolerance_IsProcessed()
    {
        // Regression test: a suggested-but-not-yet-processed block puts bestSuggested one ahead of
        // head under completely normal operation. With a zero-tolerance IsSyncing() check this was
        // indistinguishable from a genuine resync and silently dropped every XDC message, including
        // SyncInfo - the node's own catch-up path - until head caught up.
        (XdcProtocolHandler handler, IMessageSerializationService serializer, _,
            IVotesManager votesManager, ITimeoutCertificateManager timeoutManager, ISyncInfoManager syncInfoManager)
            = CreateAll(suggestedAheadOfHead: XdcConstants.MaxSyncDistanceForConsensus);
        using (handler)
        {
            HandleIncomingStatus(handler, serializer);

            Vote vote = CreateVote(round: 5);
            ZeroPacket votePacket = CreatePacket(XdcMessageCode.VoteMsg);
            serializer.Deserialize<VoteMsg>(votePacket).Returns(new VoteMsg { Vote = vote });
            handler.HandleMessage(votePacket);

            Timeout timeout = CreateTimeout(round: 5);
            ZeroPacket timeoutPacket = CreatePacket(XdcMessageCode.TimeoutMsg);
            serializer.Deserialize<TimeoutMsg>(timeoutPacket).Returns(new TimeoutMsg { Timeout = timeout });
            handler.HandleMessage(timeoutPacket);

            SyncInfo syncInfo = CreateSyncInfo(qcRound: 5);
            ZeroPacket syncInfoPacket = CreatePacket(XdcMessageCode.SyncInfoMsg);
            serializer.Deserialize<SyncInfoMsg>(syncInfoPacket).Returns(new SyncInfoMsg { SyncInfo = syncInfo });
            handler.HandleMessage(syncInfoPacket);

            votesManager.Received(1).OnReceiveVote(vote);
            timeoutManager.Received(1).OnReceiveTimeout(timeout);
            syncInfoManager.Received(1).ProcessQuorumCertificate(syncInfo.HighestQuorumCert);
            syncInfoManager.Received(1).ProcessTimeoutCertificate(syncInfo.HighestTimeoutCert);
        }
    }

    [Test]
    public void SendNewTransactions_UsesTransactionsMessage_NotNewPooledTransactionHashes([Values] bool sendFullTx)
    {
        // In XdcProtocolHandler tx gossip must go via TransactionsMessage (0x02),
        // never via NewPooledTransactionHashesMessage (0x08 from Eth65) which conflicts with XDC OrderTxMsg.
        (XdcProtocolHandler handler, _, ISession session, _, _, _) = CreateAll();
        using (handler)
        {
            Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;

            handler.SendNewTransactions([tx], sendFullTx: sendFullTx);

            session.Received(1).DeliverMessage(Arg.Is<P2PMessage>(m => m.PacketType == Eth62MessageCode.Transactions));
            session.DidNotReceive().DeliverMessage(Arg.Is<P2PMessage>(m => m.PacketType == Eth65MessageCode.NewPooledTransactionHashes));
        }
    }

    [Test]
    public void Serialized_announcements_reach_the_sync_server([Values(1, 65, 16384)] int count)
    {
        MessageSerializationService serializer = new(
            SerializerInfo.Create(new StatusMessageSerializer()),
            SerializerInfo.Create(new NewBlockHashesMessageSerializer()));
        ISyncServer syncServer = Substitute.For<ISyncServer>();
        List<(Hash256, ulong)> hints = [];
        syncServer.When(server => server.HintBlock(Arg.Any<Hash256>(), Arg.Any<ulong>(), Arg.Any<ISyncPeer>()))
            .Do(call => hints.Add((call.Arg<Hash256>(), call.Arg<ulong>())));
        (XdcProtocolHandler handler, _, ISession session, _, _, _) =
            CreateAll(serializationService: serializer, syncServer: syncServer);
        using (handler)
        {
            using StatusMessage status = new()
            {
                ProtocolVersion = handler.ProtocolVersion,
                BestHash = TestItem.KeccakA,
                GenesisHash = TestItem.KeccakB
            };
            Receive(status);
            (Hash256, ulong)[] announced = Enumerable.Range(0, count)
                .Select(i => (Keccak.Compute(i.ToString()), (ulong)i + 1)).ToArray();
            using NewBlockHashesMessage message = new(announced);
            Receive(message);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(hints, Is.EqualTo(announced));
                session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
            }
        }

        void Receive<T>(T message) where T : P2PMessage
        {
            using DisposableByteBuffer encoded = serializer.ZeroSerialize(message).AsDisposable();
            encoded.ReadByte();
            handler.HandleMessage(new NettyBufferPacket(encoded) { PacketType = (byte)message.PacketType });
        }
    }
}
