// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Nethermind.Network.Discovery.Discv4.Messages;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv4.Kademlia.Handlers;

public sealed class NeighbourMsgHandler(int k, IPAddress localIp, PeerAddressPermissions allowNonRoutable) : ITaskCompleter<Node[]>
{
    /// <summary>Creates a handler that accepts the non-public address classes of <paramref name="localIp"/>.</summary>
    public NeighbourMsgHandler(int k, IPAddress localIp) : this(k, localIp, PeerAddressPolicy.GetPermissions(localIp))
    {
    }

    private readonly Lock _lock = new();
    private readonly Node[] _nodes = new Node[k];
    private int _count;
    private bool _received;
    internal Node? LocalNode { get; init; }
    public TaskCompletionSource<DiscoveryResponse<Node[]>> TaskCompletionSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The peer should send the two packet pretty much immediately. In any case, if the second packet is loss, its not a huge deal.
    private static readonly TimeSpan _secondRequestTimeout = TimeSpan.FromMilliseconds(100);
    private int _timeoutInitiated;

    public bool Handle(DiscoveryMsg msg)
    {
        if (TaskCompletionSource.Task.IsCompleted) return false;

        NeighborsMsg neighborsMsg = (NeighborsMsg)msg;
        bool isComplete;

        lock (_lock)
        {
            if (TaskCompletionSource.Task.IsCompleted) return false;

            if (_count >= k) return false;

            _received = true;
            for (int i = 0; i < neighborsMsg.Nodes.Count && _count < k; i++)
            {
                Node node = neighborsMsg.Nodes[i];
                if (node.HasDiscoveryEndpoint &&
                    DiscoveryAddressSupport.Supports(localIp, node.DiscoveryAddress.Address) &&
                    PeerAddressPolicy.IsAcceptable(node.DiscoveryAddress.Address,
                        allowNonRoutable) &&
                    (LocalNode is null || (node.Id != LocalNode.Id &&
                        !PeerAddressPolicy.IsSelfEndpoint(node.DiscoveryAddress, LocalNode.DiscoveryAddress.Address, LocalNode.DiscoveryPort))))
                {
                    _nodes[_count++] = node;
                }
            }

            isComplete = _count == k;
        }

        if (isComplete)
        {
            return TryComplete();
        }
        else
        {
            // Some client (nethermind, besu) only respond with one request.
            _ = CompleteAfterDelay();

            async Task CompleteAfterDelay()
            {
                if (Interlocked.Exchange(ref _timeoutInitiated, 1) != 0) return;
                await Task.Delay(_secondRequestTimeout);
                TryComplete();
            }
        }

        return !TaskCompletionSource.Task.IsCompleted;
    }

    /// <summary>
    /// A request timeout that expires after a reply was handled keeps the nodes already received,
    /// as the delayed completion above would.
    /// </summary>
    void ITaskCompleter<Node[]>.CompleteOnTimeout() => TryComplete();

    /// <summary>
    /// Publishes the nodes received so far, or <see cref="DiscoveryResponse{T}.None"/> if no reply was handled.
    /// Shared by the full-result path, the delayed completion and CompleteOnTimeout:
    /// it checks and completes under the lock, so once one of them completes the request the others do not copy the nodes.
    /// </summary>
    private bool TryComplete()
    {
        lock (_lock)
        {
            if (TaskCompletionSource.Task.IsCompleted) return false;

            DiscoveryResponse<Node[]> response = !_received
                ? DiscoveryResponse<Node[]>.None
                : DiscoveryResponse<Node[]>.From(_count == _nodes.Length ? _nodes : _nodes.AsSpan(0, _count).ToArray());
            return TaskCompletionSource.TrySetResult(response);
        }
    }
}
