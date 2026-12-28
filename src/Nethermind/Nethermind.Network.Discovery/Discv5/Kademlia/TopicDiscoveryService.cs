// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

internal sealed class TopicDiscoveryService(
    IKademlia<PublicKey, Node> kademlia,
    IKademliaAdapter adapter,
    IDiscoveryConfig config,
    KademliaConfig<Node> kademliaConfig,
    TimeProvider timeProvider,
    ILogManager logManager,
    CancellationToken stoppingToken) : ITopicDiscoveryService
{
    internal const int Depth = 18;
    private readonly ValueHash256 _self = kademliaConfig.CurrentNodeId.Id.Hash.ValueHash256;

    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _operations;

    internal Task WaitForCompletionAsync() => Volatile.Read(ref _operations) == 0 ? Task.CompletedTask : _drained.Task;

    private void EndOperation()
    {
        if (Interlocked.Decrement(ref _operations) == 0 && stoppingToken.IsCancellationRequested)
        {
            _drained.TrySetResult();
        }
    }

    internal static int Bucket(Hash256 topic, Node node)
    {
        int distance = ValueHash256KademliaDistance.Instance.CalculateLogDistance(topic.ValueHash256, node.Id.Hash.ValueHash256);
        return Math.Min(Depth - 1, 256 - distance);
    }

    public async Task AdvertiseAsync(Hash256 topic, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(topic);
        if (!config.IsTopicDiscoveryEnabled()) return;
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token, stoppingToken);
        Interlocked.Increment(ref _operations);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            await new TopicAdvertisement(kademlia, adapter, topic, timeProvider, _self, logManager).RunAsync(stop.Token);
        }
        finally
        {
            EndOperation();
        }
    }

    public async IAsyncEnumerable<Node> DiscoverAsync(Hash256 topic, [EnumeratorCancellation] CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(topic);
        if (!config.IsTopicDiscoveryEnabled()) yield break;
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token, stoppingToken);
        TopicLookup lookup = new(kademlia, adapter, topic, timeProvider, _self, logManager);
        await using IAsyncEnumerator<Node> nodes = lookup.RunAsync(stop.Token).GetAsyncEnumerator(stop.Token);
        while (true)
        {
            // Shutdown waits for network operations, never for a caller paused on a result.
            Interlocked.Increment(ref _operations);
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                if (!await nodes.MoveNextAsync()) yield break;
            }
            finally
            {
                EndOperation();
            }
            yield return nodes.Current;
        }
    }
}
