// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test;

public class CompositeNodeSourceTests
{
    [Test]
    public async Task DiscoverNodes_ShouldComplete_WhenAllSourcesFinish([Range(0, 2)] int sourceCount)
    {
        Node node = new(TestItem.PublicKeyA, "1.2.3.4", 1234);
        INodeSource[] sources = Enumerable.Range(0, sourceCount).Select(_ => Substitute.For<INodeSource>()).ToArray();
        foreach (INodeSource source in sources)
        {
            source.DiscoverNodes(Arg.Any<CancellationToken>()).Returns(new[] { node }.ToAsyncEnumerable());
        }

        using CompositeNodeSource compositeNodeSource = new(sources);
        List<Node> nodes = await compositeNodeSource.DiscoverNodes(CancellationToken.None)
            .ToListAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(nodes, Is.EqualTo(Enumerable.Repeat(node, sourceCount)));
    }

    [Test]
    public async Task DiscoverNodes_ShouldDrainHealthySourceBeforePropagatingFailure([Values] bool sourceCancels)
    {
        Exception failure = sourceCancels ? new OperationCanceledException("Source timed out") : new InvalidOperationException("Node source failed");
        INodeSource failingSource = Substitute.For<INodeSource>();
        failingSource.DiscoverNodes(Arg.Any<CancellationToken>()).Returns(_ => throw failure);
        Channel<Node> channel = Channel.CreateUnbounded<Node>();
        INodeSource healthySource = Substitute.For<INodeSource>();
        healthySource.DiscoverNodes(Arg.Any<CancellationToken>()).Returns(call => channel.Reader.ReadAllAsync(call.Arg<CancellationToken>()));

        TestErrorLogManager logs = new();
        using CompositeNodeSource composite = new([failingSource, healthySource], logs);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await using IAsyncEnumerator<Node> reader = composite.DiscoverNodes(timeout.Token).GetAsyncEnumerator();
        ValueTask<bool> next = reader.MoveNextAsync();

        Node node = new(TestItem.PublicKeyA, "1.2.3.4", 1234);
        await channel.Writer.WriteAsync(node);
        bool hasNode = await next;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasNode, Is.True);
            Assert.That(reader.Current, Is.SameAs(node));
            Assert.That(logs.Errors.Select(error => error.Exception), Is.EqualTo(new[] { failure }));
        }

        channel.Writer.Complete();
        Assert.That(await Assert.CatchAsync(async () => await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))), Is.SameAs(failure));
    }

    [Test]
    public async Task DiscoverNodes_ShouldLogFailureOnce_WhenNestedCompositeIsCancelled()
    {
        InvalidOperationException failure = new("Node source failed");
        INodeSource failingSource = Substitute.For<INodeSource>();
        failingSource.DiscoverNodes(Arg.Any<CancellationToken>()).Returns(_ => throw failure);

        TestErrorLogManager logs = new();
        using CompositeNodeSource inner = new([failingSource, new TestNodeSource()], logs);
        using CompositeNodeSource outer = new([inner], logs);
        using CancellationTokenSource cancellationTokenSource = new();
        Task<List<Node>> enumeration = outer.DiscoverNodes(cancellationTokenSource.Token).ToListAsync().AsTask();

        await cancellationTokenSource.CancelAsync();

        Exception? thrown = await Assert.CatchAsync(async () => await enumeration.WaitAsync(TimeSpan.FromSeconds(10)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(logs.Errors.Select(error => error.Exception), Is.EqualTo(new[] { failure }));
        }
    }

    [Test]
    public async Task DiscoverNodes_ShouldPropagateCleanupFailure_WhenEnumerationIsDisposed()
    {
        InvalidOperationException failure = new("Source cleanup failed");
        INodeSource source = Substitute.For<INodeSource>();
        source.DiscoverNodes(Arg.Any<CancellationToken>()).Returns(call => FailOnCleanup(call.Arg<CancellationToken>()));
        using CompositeNodeSource composite = new(source);

        Task<List<Node>> enumeration = composite.DiscoverNodes(CancellationToken.None).Take(1).ToListAsync().AsTask();
        Assert.That(await Assert.ThrowsAsync<InvalidOperationException>(async () => await enumeration.WaitAsync(TimeSpan.FromSeconds(10))), Is.SameAs(failure));

        async IAsyncEnumerable<Node> FailOnCleanup([EnumeratorCancellation] CancellationToken token)
        {
            yield return new Node(TestItem.PublicKeyA, "1.2.3.4", 1234);
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                throw failure;
            }
        }
    }

    [Test]
    public async Task DiscoverNodes_ShouldStop_WhenCancelled()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        using CompositeNodeSource compositeNodeSource = new(new TestNodeSource());
        Task<List<Node>> enumeration = compositeNodeSource.DiscoverNodes(cancellationTokenSource.Token).ToListAsync().AsTask();

        await cancellationTokenSource.CancelAsync();

        await Assert.CatchAsync<OperationCanceledException>(
            async () => await enumeration.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Test]
    public void CompositeNodeSource_ShouldIgnoreNodeRemoved_AfterDispose()
    {
        TestNodeSource innerSource = new();
        CompositeNodeSource compositeNodeSource = new(innerSource);
        Node? removedNode = null;
        compositeNodeSource.NodeRemoved += (_, args) => removedNode = args.Node;

        compositeNodeSource.Dispose();
        innerSource.RemoveNode(new Node(TestItem.PublicKeyA, "1.2.3.4", 1234));

        Assert.That(removedNode, Is.Null);
    }

    [Test]
    public async Task DiscoverNodes_ShouldStopInnerSources_WhenEnumerationIsDisposed()
    {
        TestNodeSource innerSource = new();
        CompositeNodeSource compositeNodeSource = new(innerSource);
        Node node = new(TestItem.PublicKeyA, "1.2.3.4", 1234);
        innerSource.AddNode(node);

        Task<List<Node>> enumeration = compositeNodeSource.DiscoverNodes(CancellationToken.None).Take(1).ToListAsync().AsTask();
        List<Node> nodes = await enumeration.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(nodes, Is.EqualTo(new[] { node }));
    }
}
