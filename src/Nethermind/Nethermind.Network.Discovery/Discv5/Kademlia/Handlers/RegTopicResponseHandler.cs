// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia.Handlers;

internal sealed class RegTopicResponseHandler(
    Node receiver,
    Hash256 topic,
    Distances requestedDistances,
    IKademliaDistance<Hash256> distanceCalculator,
    IDiscv5RecordFilter recordFilter) : IResponseHandler, IDisposable
{
    private const int MaxRegTopicResponseMessages = 16;
    private const int MaxRegTopicResponseRecords = 64;
    private const long MaxWaitTimeMilliseconds = 24 * 60 * 60 * 1_000;
    private const int SeenNodeIdsCapacity = 128;
    private const int SeenNodeIdsMask = SeenNodeIdsCapacity - 1;

    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Node[] _auxiliaryNodes = new Node[MaxRegTopicResponseRecords];
    private readonly Hash256?[] _seenAuxiliaryNodeIds = new Hash256?[SeenNodeIdsCapacity];
    private readonly bool _allowNonRoutableRelays = receiver.Address.Address.IsLoopbackOrPrivateOrLinkLocal;

    private readonly Lock _lock = new();
    private bool _done;
    private int _totalMessages;
    private int _receivedMessages;
    private int _auxiliaryNodeCount;
    private bool _hasConfirmation;
    private bool _isAdmitted;
    private byte[] _ticket = [];
    private long _waitTimeMilliseconds;

    public Task Task => _completion.Task;

    public MessageType MessageType => MessageType.RegConfirmation;

    public void Dispose()
    {
        lock (_lock)
        {
            _done = true;
        }
    }

    public bool Handle(Discv5Message message)
    {
        if (message is RegConfirmationMsg regConfirmation)
        {
            return Handle(regConfirmation);
        }

        if (message is NodesMsg nodes)
        {
            return HandleAuxiliaryNodes(nodes);
        }

        return false;
    }

    public TopicRegistrationResult? GetResult()
    {
        if (!Task.IsCompleted)
        {
            throw new InvalidOperationException($"{nameof(GetResult)} must be called after the response handler completes.");
        }

        return GetResultOrDefault();
    }

    public TopicRegistrationResult? GetResultOrDefault()
    {
        lock (_lock)
        {
            return _hasConfirmation
                ? new TopicRegistrationResult(_isAdmitted, _ticket, TimeSpan.FromMilliseconds(_waitTimeMilliseconds))
                : null;
        }
    }

    public bool TryGetResult(out TopicRegistrationResult? result)
    {
        result = GetResultOrDefault();
        return result is not null;
    }

    public Node[] GetAuxiliaryNodes()
    {
        if (!Task.IsCompleted)
        {
            throw new InvalidOperationException($"{nameof(GetAuxiliaryNodes)} must be called after the response handler completes.");
        }

        return GetAuxiliaryNodesOrEmpty();
    }

    public Node[] GetAuxiliaryNodesOrEmpty()
    {
        lock (_lock)
        {
            return GetNodes(_auxiliaryNodes, _auxiliaryNodeCount);
        }
    }

    private bool Handle(RegConfirmationMsg regConfirmation)
    {
        if (regConfirmation.Total <= 0 ||
            regConfirmation.Total > MaxRegTopicResponseMessages ||
            regConfirmation.WaitTimeMilliseconds > MaxWaitTimeMilliseconds)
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

            if (_totalMessages != 0 && _totalMessages != regConfirmation.Total)
            {
                complete = CompleteLocked();
            }
            else
            {
                _totalMessages = regConfirmation.Total;
                _receivedMessages++;

                if (_receivedMessages <= regConfirmation.Total && !_hasConfirmation)
                {
                    _hasConfirmation = true;
                    _isAdmitted = regConfirmation.Ticket.IsEmpty;
                    _ticket = regConfirmation.Ticket.ToArray();
                    _waitTimeMilliseconds = regConfirmation.WaitTimeMilliseconds;
                }

                if (_receivedMessages >= regConfirmation.Total)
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
        if (nodes.Total <= 0 || nodes.Total > MaxRegTopicResponseMessages)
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

    private static Node[] GetNodes(Node[] nodes, int count)
    {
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

    private void AddAuxiliaryRecords(IReadOnlyList<NodeRecord> records)
    {
        for (int i = 0; i < records.Count && _auxiliaryNodeCount < MaxRegTopicResponseRecords; i++)
        {
            NodeRecord record = records[i];
            if (recordFilter.Excludes(record) ||
                !KademliaAdapter.HasSupportedTopicDiscovery(record) ||
                !Node.TryFromDiscoveryEnr(record, out Node? node) ||
                !DiscoveryV5App.IsDiscoveryAddressAcceptable(node.Address.Address, _allowNonRoutableRelays) ||
                !MatchesRequestedDistance(node) ||
                !TryMarkSeen(node.Id.Hash))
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

    private bool TryMarkSeen(Hash256 nodeId)
    {
        for (int i = 0; i < SeenNodeIdsCapacity; i++)
        {
            int index = (nodeId.GetHashCode() + i) & SeenNodeIdsMask;
            Hash256? current = _seenAuxiliaryNodeIds[index];
            if (current is null)
            {
                _seenAuxiliaryNodeIds[index] = nodeId;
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
