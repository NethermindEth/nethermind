// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia.Handlers;

internal sealed class TopicQueryResponseHandler(
    Node receiver,
    Hash256 topic,
    Distances requestedDistances,
    IKademliaDistance<Hash256> distanceCalculator,
    IDiscv5RecordFilter recordFilter) : IResponseHandler, IDisposable
{
    private const int MaxTopicQueryResponseMessages = 16;
    private const int MaxTopicQueryResponseRecords = 64;
    private const int SeenNodeIdsCapacity = 128;
    private const int SeenNodeIdsMask = SeenNodeIdsCapacity - 1;

    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Node[] _advertisers = new Node[MaxTopicQueryResponseRecords];
    private readonly Node[] _auxiliaryNodes = new Node[MaxTopicQueryResponseRecords];
    private readonly Hash256?[] _seenAdvertiserIds = new Hash256?[SeenNodeIdsCapacity];
    private readonly Hash256?[] _seenAuxiliaryNodeIds = new Hash256?[SeenNodeIdsCapacity];
    private readonly bool _allowNonRoutableRelays = receiver.Address.Address.IsLoopbackOrPrivateOrLinkLocal;

    private readonly Lock _lock = new();
    private bool _done;
    private int _totalMessages;
    private int _receivedMessages;
    private int _advertiserCount;
    private int _auxiliaryNodeCount;

    public Task Task => _completion.Task;

    public MessageType MessageType => MessageType.TopicNodes;

    public void Dispose()
    {
        lock (_lock)
        {
            _done = true;
        }
    }

    public bool Handle(Discv5Message message)
    {
        if (message is TopicNodesMsg topicNodes)
        {
            return Handle(topicNodes);
        }

        if (message is NodesMsg nodes)
        {
            return HandleAuxiliaryNodes(nodes);
        }

        return false;
    }

    public Node[] GetAdvertisers() => GetCompletedNodes(_advertisers, _advertiserCount);

    public Node[] GetAuxiliaryNodes() => GetCompletedNodes(_auxiliaryNodes, _auxiliaryNodeCount);

    private bool Handle(TopicNodesMsg topicNodes)
    {
        if (topicNodes.Total <= 0 || topicNodes.Total > MaxTopicQueryResponseMessages)
        {
            Complete();
            return true;
        }

        bool complete = false;

        lock (_lock)
        {
            if (_done)
            {
                return true;
            }

            if (_totalMessages != 0 && _totalMessages != topicNodes.Total)
            {
                complete = CompleteLocked();
            }
            else
            {
                _totalMessages = topicNodes.Total;
                _receivedMessages++;

                if (_receivedMessages <= topicNodes.Total)
                {
                    AddAdvertiserRecords(topicNodes.Records);
                }

                if (_receivedMessages >= topicNodes.Total || _advertiserCount >= MaxTopicQueryResponseRecords)
                {
                    complete = CompleteLocked();
                }
            }
        }

        if (complete)
        {
            _completion.TrySetResult();
        }

        return true;
    }

    private bool HandleAuxiliaryNodes(NodesMsg nodes)
    {
        if (nodes.Total <= 0 || nodes.Total > MaxTopicQueryResponseMessages)
        {
            Complete();
            return true;
        }

        bool complete = false;

        lock (_lock)
        {
            if (_done)
            {
                return true;
            }

            if (_totalMessages != 0 && _totalMessages != nodes.Total)
            {
                complete = CompleteLocked();
            }
            else
            {
                _totalMessages = nodes.Total;
                _receivedMessages++;

                if (_receivedMessages <= nodes.Total)
                {
                    AddAuxiliaryRecords(nodes.Records);
                }

                if (_receivedMessages >= nodes.Total)
                {
                    complete = CompleteLocked();
                }
            }
        }

        if (complete)
        {
            _completion.TrySetResult();
        }

        return true;
    }

    private Node[] GetCompletedNodes(Node[] nodes, int count)
    {
        if (!Task.IsCompleted)
        {
            throw new InvalidOperationException($"{nameof(GetAdvertisers)} and {nameof(GetAuxiliaryNodes)} must be called after the response handler completes.");
        }

        if (count == 0)
        {
            return [];
        }

        Node[] result = nodes;
        if (count != result.Length)
        {
            Array.Resize(ref result, count);
        }

        return result;
    }

    private void AddAdvertiserRecords(IReadOnlyList<NodeRecord> records)
    {
        for (int i = 0; i < records.Count && _advertiserCount < MaxTopicQueryResponseRecords; i++)
        {
            NodeRecord record = records[i];
            if (recordFilter.Excludes(record) ||
                !KademliaAdapter.HasSupportedTopicDiscovery(record) ||
                !Node.TryFromEnr(record, out Node? node) ||
                !DiscoveryV5App.IsDiscoveryAddressAcceptable(node.Address.Address, _allowNonRoutableRelays) ||
                !TryMarkSeen(node.Id.Hash, _seenAdvertiserIds))
            {
                continue;
            }

            _advertisers[_advertiserCount++] = node;
        }
    }

    private void AddAuxiliaryRecords(IReadOnlyList<NodeRecord> records)
    {
        for (int i = 0; i < records.Count && _auxiliaryNodeCount < MaxTopicQueryResponseRecords; i++)
        {
            NodeRecord record = records[i];
            if (recordFilter.Excludes(record) ||
                !KademliaAdapter.HasSupportedTopicDiscovery(record) ||
                !Node.TryFromDiscoveryEnr(record, out Node? node) ||
                !DiscoveryV5App.IsDiscoveryAddressAcceptable(node.Address.Address, _allowNonRoutableRelays) ||
                !MatchesRequestedDistance(node) ||
                !TryMarkSeen(node.Id.Hash, _seenAuxiliaryNodeIds))
            {
                continue;
            }

            _auxiliaryNodes[_auxiliaryNodeCount++] = node;
        }
    }

    private bool MatchesRequestedDistance(Node node)
    {
        int distance = distanceCalculator.CalculateLogDistance(topic, node.Id.Hash);
        for (int i = 0; i < requestedDistances.Count; i++)
        {
            if (requestedDistances[i] == distance)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryMarkSeen(Hash256 nodeId, Hash256?[] seenNodeIds)
    {
        for (int i = 0; i < SeenNodeIdsCapacity; i++)
        {
            int index = (nodeId.GetHashCode() + i) & SeenNodeIdsMask;
            Hash256? current = seenNodeIds[index];
            if (current is null)
            {
                seenNodeIds[index] = nodeId;
                return true;
            }

            if (current.Equals(nodeId))
            {
                return false;
            }
        }

        return false;
    }

    private void Complete()
    {
        bool complete;
        lock (_lock)
        {
            complete = CompleteLocked();
        }

        if (complete)
        {
            _completion.TrySetResult();
        }
    }

    private bool CompleteLocked()
    {
        if (_done)
        {
            return false;
        }

        _done = true;
        return true;
    }
}
