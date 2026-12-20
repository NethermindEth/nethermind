// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Nethermind.Logging;
using Nethermind.Stats.Model;

namespace Nethermind.Network;

public class CompositeNodeSource : INodeSource, IDisposable
{
    private readonly INodeSource[] _nodeSources;
    private readonly ILogger _logger;

    /// <inheritdoc/>
    /// <remarks>
    /// A failed source is logged immediately. Other sources keep supplying nodes, and the failure
    /// is propagated when enumeration finishes or the consumer disposes the enumerator.
    /// </remarks>
    public async IAsyncEnumerable<Node> DiscoverNodes([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_nodeSources.Length == 0) yield break;

        using CancellationTokenSource disposeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Channel<Node> channel = Channel.CreateBounded<Node>(1);
        Task feeds = FeedAllAsync(channel.Writer, disposeCts.Token);
        try
        {
            await foreach (Node node in channel.Reader.ReadAllAsync(cancellationToken))
            {
                yield return node;
            }
        }
        finally
        {
            try
            {
                await disposeCts.CancelAsync();
            }
            finally
            {
                await feeds;
            }
        }
    }

    private async Task FeedAllAsync(ChannelWriter<Node> writer, CancellationToken token)
    {
        try
        {
            Task[] feeds = new Task[_nodeSources.Length];
            for (int i = 0; i < feeds.Length; i++)
            {
                feeds[i] = FeedAsync(_nodeSources[i], writer, token);
            }

            await Task.WhenAll(feeds);
        }
        finally
        {
            writer.Complete();
        }
    }

    private async Task FeedAsync(INodeSource source, ChannelWriter<Node> writer, CancellationToken token)
    {
        try
        {
            await foreach (Node node in source.DiscoverNodes(token))
            {
                await writer.WriteAsync(node, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The consumer stopped reading.
        }
        catch (Exception e)
        {
            // After cancellation a nested composite rethrows a failure that it has already logged.
            if (!token.IsCancellationRequested && _logger.IsError) _logger.Error($"Node discovery source {source.GetType().Name} failed", e);
            throw;
        }
    }

    public event EventHandler<NodeEventArgs>? NodeRemoved;

    public CompositeNodeSource(params INodeSource[] nodeSources)
        : this(nodeSources, NullLogManager.Instance) { }

    /// <summary>Combines the node sources and reports individual discovery failures to the supplied log manager.</summary>
    public CompositeNodeSource(INodeSource[] nodeSources, ILogManager logManager)
    {
        _logger = logManager.GetClassLogger<CompositeNodeSource>();
        _nodeSources = nodeSources;
        foreach (INodeSource nodeSource in nodeSources)
        {
            nodeSource.NodeRemoved += NodeSourceOnNodeRemoved;
        }
    }

    private void NodeSourceOnNodeRemoved(object? sender, NodeEventArgs e) => NodeRemoved?.Invoke(sender, e);

    public void Dispose()
    {
        foreach (INodeSource nodeSource in _nodeSources)
        {
            nodeSource.NodeRemoved -= NodeSourceOnNodeRemoved;
        }
    }
}
