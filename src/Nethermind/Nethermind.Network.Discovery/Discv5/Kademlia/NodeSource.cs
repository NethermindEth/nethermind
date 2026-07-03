// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

public sealed class NodeSource(
    IKademlia<PublicKey, Node> kademlia,
    IKademliaDiscovery<PublicKey, Node> kademliaDiscovery,
    ITopicDiscoveryService topicDiscoveryService,
    IForkIdTopicProvider forkIdTopicProvider,
    IDiscoveryConfig discoveryConfig,
    KademliaConfig<Node> kademliaConfig,
    IDiscv5RecordFilter recordFilter,
    ILogManager logManager)
    : IKademliaNodeSource
{
    private const int ChannelCapacity = 64;
    private const int ForkTopicResultLimit = 16;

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
        Task forkTopicDiscoveryTask = discoveryConfig.IsTopicDiscoveryEnabled()
            ? DiscoverForkTopicAsync()
            : Task.CompletedTask;
        Task discoverTask = Task.WhenAll(activeDiscoveryTask, forkTopicDiscoveryTask);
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
            while (!discoveryToken.IsCancellationRequested)
            {
                try
                {
                    if (forkIdTopicProvider.TryGetCurrentTopic(out Hash256 topic, out Nethermind.Network.ForkId forkId))
                    {
                        if (currentTopic is null || !currentTopic.Equals(topic))
                        {
                            currentTopic = topic;
                            if (_logger.IsDebug) _logger.Debug($"Discv5 fork topic switched to {topic} for fork id {forkId}.");
                        }

                        _ = await topicDiscoveryService.AdvertiseAsync(topic, discoveryToken);
                        Node[] advertisers = await topicDiscoveryService.DiscoverAsync(topic, ForkTopicResultLimit, discoveryToken);
                        for (int i = 0; i < advertisers.Length; i++)
                        {
                            await WritePeerCandidate(advertisers[i], discoveryToken);
                        }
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
}
