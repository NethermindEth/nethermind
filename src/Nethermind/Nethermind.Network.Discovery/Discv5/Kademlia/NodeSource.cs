// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using NetworkForkId = Nethermind.Network.ForkId;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

public sealed class NodeSource(
    IKademlia<PublicKey, Node> kademlia,
    IKademliaDiscovery<PublicKey, Node> kademliaDiscovery,
    IKademliaAdapter kademliaAdapter,
    IForkInfo forkInfo,
    IBlockFinder blockFinder,
    IDiscoveryConfig discoveryConfig,
    KademliaConfig<Node> kademliaConfig,
    IDiscv5RecordFilter recordFilter,
    ILogManager logManager)
    : IKademliaNodeSource
{
    private const int ChannelCapacity = 64;
    private const int TopicPeerLimit = 16;
    private const int TopicQueryResultLimit = 16;
    private static readonly TimeSpan TopicRegistrationRefreshInterval = TimeSpan.FromMinutes(5);

    private readonly ILogger _logger = logManager.GetClassLogger<NodeSource>();
    private readonly Hash256 _currentNodeHash = kademliaConfig.CurrentNodeId.IdHash;
    private readonly int _recentNodeLimit = RecentNodeFilter.GetLimit(kademliaConfig.KSize, Hash256KademliaDistance.Instance.MaxDistance, ChannelCapacity);

    public async IAsyncEnumerable<Node> DiscoverNodes([EnumeratorCancellation] CancellationToken token)
    {
        if (_logger.IsDebug) _logger.Debug("Starting discv5 node source");

        Channel<Node> channel = Channel.CreateBounded<Node>(ChannelCapacity);
        RecentNodeFilter<Hash256> recentlyWrittenNodes = new(_recentNodeLimit);
        int initialNodes = 0;
        using CancellationTokenSource disposeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        CancellationToken discoveryToken = disposeCts.Token;

        foreach (Node node in kademlia.IterateNodes())
        {
            if (!IsExcluded(node) &&
                TryCreatePeerCandidate(node, out Node? peerCandidate) &&
                recentlyWrittenNodes.TryReserve(peerCandidate.IdHash))
            {
                initialNodes++;
                yield return peerCandidate;
            }
        }

        if (_logger.IsDebug) _logger.Debug($"Discv5 node source emitted {initialNodes} initial nodes from the routing table.");

        Task activeDiscoveryTask = DiscoverAsync();
        Task discoverTask = discoveryConfig.IsTopicDiscoveryEnabled()
            ? Task.WhenAll(activeDiscoveryTask, DiscoverForkTopicAsync())
            : activeDiscoveryTask;
        kademlia.OnNodeAdded += Handler;
        try
        {
            await foreach (Node node in channel.Reader.ReadAllAsync(token))
            {
                yield return node;
            }
        }
        finally
        {
            kademlia.OnNodeAdded -= Handler;
            await disposeCts.CancelAsync();
            channel.Writer.TryComplete();
            try
            {
                await discoverTask;
            }
            catch (OperationCanceledException) when (discoveryToken.IsCancellationRequested)
            {
            }
        }

        async Task DiscoverAsync()
        {
            try
            {
                await foreach (Node node in kademliaDiscovery.DiscoverNodes(discoveryConfig.ConcurrentDiscoveryJob, ChannelCapacity, discoveryToken))
                {
                    await WritePeerCandidate(node, discoveryToken);
                }
            }
            catch (OperationCanceledException) when (discoveryToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (_logger.IsError) _logger.Error("Discv5 Kademlia discovery node stream failed.", ex);
            }
        }

        async Task DiscoverForkTopicAsync()
        {
            Hash256? currentTopic = null;
            Dictionary<Hash256, byte[]> tickets = [];
            Dictionary<Hash256, DateTimeOffset> nextRegistrationAttempts = [];

            while (!discoveryToken.IsCancellationRequested)
            {
                try
                {
                    if (TryResolveForkTopic(out Hash256 topic, out NetworkForkId forkId))
                    {
                        if (currentTopic is null || !currentTopic.Equals(topic))
                        {
                            currentTopic = topic;
                            tickets.Clear();
                            nextRegistrationAttempts.Clear();
                            if (_logger.IsDebug) _logger.Debug($"Discv5 fork topic switched to {topic} for fork id {forkId}.");
                        }

                        await MaintainForkTopic(topic, tickets, nextRegistrationAttempts, discoveryToken);
                    }
                }
                catch (OperationCanceledException) when (discoveryToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_logger.IsError) _logger.Error("Discv5 fork topic discovery loop failed.", ex);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(discoveryConfig.DiscoveryInterval, 1_000)), discoveryToken);
            }
        }

        async Task MaintainForkTopic(
            Hash256 topic,
            Dictionary<Hash256, byte[]> tickets,
            Dictionary<Hash256, DateTimeOffset> nextRegistrationAttempts,
            CancellationToken token)
        {
            List<Node> topicPeers = GetTopicDiscoveryPeers(topic);
            PruneTopicPeerState(topicPeers, tickets, nextRegistrationAttempts);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            for (int i = 0; i < topicPeers.Count; i++)
            {
                Node topicPeer = topicPeers[i];
                Hash256 topicPeerId = topicPeer.Id.Hash;
                int[] distances = GetTopicDistances(topic, topicPeer);

                if (ShouldRegister(topicPeerId, nextRegistrationAttempts, now))
                {
                    ReadOnlyMemory<byte> ticket = tickets.TryGetValue(topicPeerId, out byte[]? ticketBytes)
                        ? ticketBytes
                        : ReadOnlyMemory<byte>.Empty;
                    TopicRegistrationResult? registration = await kademliaAdapter.RegisterTopic(topicPeer, topic, distances, ticket, token);
                    if (registration is not null)
                    {
                        if (registration.Ticket.Length == 0)
                        {
                            tickets.Remove(topicPeerId);
                        }
                        else
                        {
                            tickets[topicPeerId] = registration.Ticket;
                        }

                        TimeSpan nextAttemptDelay = registration.IsAdmitted
                            ? TopicRegistrationRefreshInterval
                            : registration.WaitTime;
                        nextRegistrationAttempts[topicPeerId] = now + nextAttemptDelay;
                    }
                }

                Node[]? advertisers = await kademliaAdapter.FindTopicNodes(topicPeer, topic, distances, token);
                if (advertisers is null)
                {
                    continue;
                }

                for (int advertiserIndex = 0; advertiserIndex < advertisers.Length && advertiserIndex < TopicQueryResultLimit; advertiserIndex++)
                {
                    await WritePeerCandidate(advertisers[advertiserIndex], token);
                }
            }
        }

        bool ShouldRegister(
            Hash256 topicPeerId,
            Dictionary<Hash256, DateTimeOffset> nextRegistrationAttempts,
            DateTimeOffset now)
            => !nextRegistrationAttempts.TryGetValue(topicPeerId, out DateTimeOffset nextAttempt)
                || now >= nextAttempt;

        async Task WritePeerCandidate(Node node, CancellationToken token)
        {
            if (!TryReservePeerCandidate(node, out Node? peerCandidate))
            {
                return;
            }

            try
            {
                await channel.Writer.WriteAsync(peerCandidate, token);
            }
            catch
            {
                recentlyWrittenNodes.Release(peerCandidate.IdHash);
                throw;
            }
        }

        void Handler(object? _, Node node)
        {
            if (!TryReservePeerCandidate(node, out Node? peerCandidate))
            {
                return;
            }

            if (channel.Writer.TryWrite(peerCandidate))
            {
                if (_logger.IsDebug) _logger.Debug($"Discv5 node source queued discovered node {peerCandidate:s}.");
                return;
            }

            recentlyWrittenNodes.Release(peerCandidate.IdHash);
            if (_logger.IsTrace)
            {
                _logger.Trace($"Discv5 node source queue is full, dropping discovered node {node:s}.");
            }
        }

        bool TryReservePeerCandidate(Node node, [NotNullWhen(true)] out Node? peerCandidate)
        {
            peerCandidate = null;
            if (IsExcluded(node) ||
                !TryCreatePeerCandidate(node, out Node? candidate) ||
                !recentlyWrittenNodes.TryReserve(candidate.IdHash))
            {
                return false;
            }

            peerCandidate = candidate;
            return true;
        }
    }

    private bool TryResolveForkTopic(out Hash256 topic, out NetworkForkId forkId)
    {
        BlockHeader? head = blockFinder.Head?.Header;
        ulong headNumber = head?.Number ?? 0;
        ulong headTimestamp = head is { Number: > 0 }
            ? head.Timestamp
            : GetCurrentUnixTimeSeconds();

        forkId = forkInfo.GetForkId(headNumber, headTimestamp);
        topic = ForkIdTopic.Compute(in forkId);
        return true;
    }

    private static ulong GetCurrentUnixTimeSeconds()
    {
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return timestamp > 0 ? (ulong)timestamp : 0;
    }

    private List<Node> GetTopicDiscoveryPeers(Hash256 topic)
    {
        HashSet<Hash256> seen = [];
        List<Node> peers = [];
        foreach (Node node in kademlia.IterateNodes())
        {
            TryAddTopicDiscoveryPeer(node, seen, peers);
        }

        Node[] serviceNodes = kademliaAdapter.GetTopicServiceNodes(topic) ?? [];
        for (int i = 0; i < serviceNodes.Length; i++)
        {
            TryAddTopicDiscoveryPeer(serviceNodes[i], seen, peers);
        }

        peers.Sort((left, right) => Hash256KademliaDistance.Instance.Compare(left.Id.Hash, right.Id.Hash, topic));
        if (peers.Count > TopicPeerLimit)
        {
            peers.RemoveRange(TopicPeerLimit, peers.Count - TopicPeerLimit);
        }

        return peers;
    }

    private void TryAddTopicDiscoveryPeer(Node node, HashSet<Hash256> seen, List<Node> peers)
    {
        if (node.IdHash.Equals(_currentNodeHash) ||
            string.IsNullOrEmpty(node.Enr) ||
            !TryGetNodeRecord(node, out NodeRecord? record) ||
            recordFilter.Excludes(record) ||
            !KademliaAdapter.HasSupportedTopicDiscovery(record) ||
            !seen.Add(node.IdHash))
        {
            return;
        }

        peers.Add(node);
    }

    private static void PruneTopicPeerState(
        List<Node> topicPeers,
        Dictionary<Hash256, byte[]> tickets,
        Dictionary<Hash256, DateTimeOffset> nextRegistrationAttempts)
    {
        HashSet<Hash256> currentPeerIds = [];
        for (int i = 0; i < topicPeers.Count; i++)
        {
            currentPeerIds.Add(topicPeers[i].Id.Hash);
        }

        foreach (Hash256 peerId in tickets.Keys.ToArray())
        {
            if (!currentPeerIds.Contains(peerId))
            {
                tickets.Remove(peerId);
            }
        }

        foreach (Hash256 peerId in nextRegistrationAttempts.Keys.ToArray())
        {
            if (!currentPeerIds.Contains(peerId))
            {
                nextRegistrationAttempts.Remove(peerId);
            }
        }
    }

    private static int[] GetTopicDistances(Hash256 topic, Node node)
    {
        const int maxDistance = Hash256.Size * 8;
        int distance = Hash256KademliaDistance.Instance.CalculateLogDistance(topic, node.Id.Hash);
        if (distance <= 1)
        {
            return [1, 2];
        }

        if (distance >= maxDistance)
        {
            return [maxDistance - 1, maxDistance];
        }

        return [distance - 1, distance, distance + 1];
    }

    private bool IsExcluded(Node node) => node.IsBootnode || node.IdHash.Equals(_currentNodeHash);

    private bool TryCreatePeerCandidate(Node discoveryNode, [NotNullWhen(true)] out Node? peerCandidate)
    {
        peerCandidate = null;
        if (string.IsNullOrEmpty(discoveryNode.Enr))
        {
            return false;
        }

        try
        {
            NodeRecord record = NodeRecord.FromEnrString(discoveryNode.Enr);
            if (recordFilter.Excludes(record))
            {
                return false;
            }

            return Node.TryFromEnr(record, out peerCandidate);
        }
        catch (Exception e)
        {
            if (_logger.IsTrace) _logger.Trace($"Unable to parse discv5 discovered ENR for {discoveryNode}: {e}");
            return false;
        }
    }

    private bool TryGetNodeRecord(Node node, [NotNullWhen(true)] out NodeRecord? record)
    {
        try
        {
            record = NodeRecord.FromEnrString(node.Enr);
            return true;
        }
        catch (Exception e)
        {
            record = null;
            if (_logger.IsTrace) _logger.Trace($"Unable to parse discv5 topic ENR for {node}: {e}");
            return false;
        }
    }
}
