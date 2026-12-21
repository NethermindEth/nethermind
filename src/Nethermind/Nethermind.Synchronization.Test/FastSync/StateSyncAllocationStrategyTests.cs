// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Buffers;
using DotNetty.Common.Utilities;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Subprotocols.Snap.V1;
using Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.State.Snap;
using Nethermind.State.SnapServer;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using Nethermind.Synchronization.StateSync;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.FastSync;

public class StateSyncAllocationStrategyTests
{
    private static readonly IPeerAllocationStrategy _strategy = new StateSyncAllocationStrategyFactory.AllocationStrategy(new NoopAllocationStrategy());

    [TestCase(false, SnapVersions.Snap1, ExpectedResult = true)]
    [TestCase(true, null, ExpectedResult = true)]
    [TestCase(false, null, ExpectedResult = false)]
    [TestCase(false, SnapVersions.Snap2, ExpectedResult = false)]
    [TestCase(true, SnapVersions.Snap2, ExpectedResult = true)]
    public bool Can_allocate_node(bool canGetNodeData, byte? snapVersion) =>
        IsNodeAllocated(canGetNodeData, snapVersion);

    /// <summary>
    /// With every request to the leading peers going unanswered, state sync has to move to the peer that answers.
    /// It used to rank by a speed no snap request recorded, so it kept choosing the first peer in pool order and
    /// healing retried the same unresponsive peers for as long as they stayed connected.
    /// </summary>
    [Test]
    public async Task Allocation_moves_off_peers_whose_trie_node_requests_went_unanswered()
    {
        const int peerCount = 6;
        const int allocations = 50;
        NodeStatsManager stats = new(Substitute.For<ITimerFactory>(), LimboLogs.Instance);
        IMessageSerializationService serializer = new MessageSerializationService(SerializerInfo.Create(new TrieNodesMessageSerializer()));

        List<PeerInfo> peers = [];
        for (int i = 0; i < peerCount; i++)
        {
            bool answers = i == peerCount - 1;
            Node node = new(TestItem.PublicKeys[i], new IPEndPoint(IPAddress.Loopback, 30303 + i));
            ISession session = Substitute.For<ISession>();
            session.Node.Returns(node);
            Snap1ProtocolHandler snap = new(session, stats, serializer, RunImmediatelyScheduler.Instance, LimboLogs.Instance, new SyncConfig(), NoopSnapServer.Instance);
            if (answers) AnswerTrieNodeRequests(session, snap, serializer);

            ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
            syncPeer.Node.Returns(node);
            syncPeer.ProtocolVersion.Returns(EthVersions.Eth68);
            syncPeer.IsInitialized.Returns(true);
            syncPeer.TryGetSatelliteProtocol(Protocol.Snap, out Arg.Any<ISnapSyncPeer?>()).Returns(x =>
            {
                x[1] = snap;
                return true;
            });
            peers.Add(new PeerInfo(syncPeer));

            // A cancelled wait takes the same no-response path as Timeouts.Eth running out, without waiting for it.
            using CancellationTokenSource cancellation = new();
            if (!answers) await cancellation.CancelAsync();
            using GetTrieNodesRequest request = new() { RootHash = Keccak.Zero };
            try
            {
                (await snap.GetTrieNodes(request, cancellation.Token)).Dispose();
            }
            catch (OperationCanceledException) when (!answers)
            {
            }
        }

        IPeerAllocationStrategy strategy = new StateSyncAllocationStrategyFactory().Create(null!);
        PeerInfo answering = peers[^1];
        int answeringChosen = 0;
        for (int i = 0; i < allocations; i++)
        {
            if (strategy.Allocate(null, peers, stats, Substitute.For<IBlockTree>()) == answering) answeringChosen++;
        }

        // The speed ranking re-samples a random peer a few percent of the time, so require a large majority only.
        Assert.That(answeringChosen, Is.GreaterThan(allocations * 3 / 4));
    }

    private static void AnswerTrieNodeRequests(ISession session, Snap1ProtocolHandler snap, IMessageSerializationService serializer) =>
        session
            .When(s => s.DeliverMessage(Arg.Any<GetTrieNodesMessage>()))
            .Do(c =>
            {
                using TrieNodesMessage response = new(new ByteArrayListAdapter(new ArrayPoolList<byte[]>(1) { new byte[64 * 1024] }))
                {
                    RequestId = c.Arg<GetTrieNodesMessage>().RequestId
                };
                ArrayBufferWriter<byte> body = new();
                serializer.Serialize(response, body);
                NettyBufferPacket packet = new(Unpooled.WrappedBuffer(body.WrittenSpan.ToArray())) { PacketType = Snap1MessageCode.TrieNodes };
                snap.HandleMessage(packet);
                ReferenceCountUtil.Release(packet);
            });

    private bool IsNodeAllocated(bool canGetNodeData, byte? snapVersion)
    {
        Node node = new(TestItem.PublicKeyA, new IPEndPoint(0, 0));
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.Node.Returns(node);
        syncPeer.CanGetNodeData.Returns(canGetNodeData);
        syncPeer.TryGetSatelliteProtocol(Protocol.Snap, out Arg.Any<ISnapSyncPeer?>()).Returns(
            x =>
            {
                if (snapVersion is null)
                {
                    x[1] = null;
                    return false;
                }

                ISnapSyncPeer snapPeer = Substitute.For<ISnapSyncPeer>();
                snapPeer.SnapProtocolVersion.Returns(snapVersion.Value);
                x[1] = snapPeer;
                return true;
            });
        PeerInfo peerInfo = new(syncPeer);

        return _strategy.Allocate(null, new List<PeerInfo>() { peerInfo }, Substitute.For<INodeStatsManager>(),
            Substitute.For<IBlockTree>()) == peerInfo;
    }

    private class NoopAllocationStrategy : IPeerAllocationStrategy
    {
        public bool CanBeReplaced => false;
        public PeerInfo? Allocate(PeerInfo? currentPeer, IEnumerable<PeerInfo> peers, INodeStatsManager nodeStatsManager, IBlockTree blockTree) =>
            peers.FirstOrDefault();
    }
}
