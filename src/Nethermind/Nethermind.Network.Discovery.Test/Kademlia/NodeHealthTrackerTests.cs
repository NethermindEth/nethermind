// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Kademlia;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Kademlia;

public class NodeHealthTrackerTests
{
    private const int Self = 0;
    private const int Remote = 1;
    private const int Stale = 2;
    private const int FailureThreshold = 5;

    private static (NodeHealthTracker<int, int, int> Tracker, RoutingTableStub Routing, IKademliaMessageSender<int, int> Sender) CreateTracker(
        int? toRefresh = null,
        int failureThreshold = FailureThreshold,
        TimeSpan? refreshPingTimeout = null,
        IKademliaMessageSender<int, int>? sender = null)
    {
        RoutingTableStub routing = new() { ToRefresh = toRefresh };
        sender ??= Substitute.For<IKademliaMessageSender<int, int>>();
        KademliaConfig<int> config = new()
        {
            CurrentNodeId = Self,
            NodeRequestFailureThreshold = failureThreshold,
        };
        if (refreshPingTimeout is { } timeout) config.RefreshPingTimeout = timeout;

        NodeHealthTracker<int, int, int> tracker = new(
            config,
            routing,
            IntNodeHashProvider.Instance,
            sender);
        return (tracker, routing, sender);
    }

    [Test]
    public void OnIncomingMessageFrom_ShouldRefreshSelfWithSelfNode_WhenFullBucketSelectsSelf()
    {
        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(toRefresh: Self);

        tracker.OnIncomingMessageFrom(Remote);

        Assert.That(routing.AddCalls, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(routing.AddCalls[1].Hash, Is.EqualTo(Self));
            Assert.That(routing.AddCalls[1].Node, Is.EqualTo(Self));
        }
    }

    [Test]
    [CancelAfter(10000)]
    public async Task TryRefresh_ShouldRemoveStaleNode_WhenPingTimesOut([Values] bool pingThrows, CancellationToken token)
    {
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.Ping(Stale, Arg.Any<CancellationToken>())
            .Returns(pingThrows ? Task.FromException<bool>(new InvalidOperationException()) : Task.FromResult(false));

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            sender: sender);

        tracker.OnIncomingMessageFrom(Remote);

        await AssertEventuallyAsync(() => routing.RemoveCalls.Contains(Stale), token);
        _ = sender.Received(3).Ping(Stale, Arg.Any<CancellationToken>());
    }

    [Test]
    [CancelAfter(10000)]
    public async Task TryRefresh_ShouldKeepNode_WhenPingSucceeds([Values(0, 1, 2)] int missedPings, CancellationToken token)
    {
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        bool[] answers = [.. Enumerable.Repeat(false, missedPings), true];
        sender.Ping(Stale, Arg.Any<CancellationToken>()).Returns(answers[0], answers[1..]);

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            sender: sender);

        tracker.OnIncomingMessageFrom(Remote);

        await AssertEventuallyAsync(() => routing.HasAddedNode(Stale), token);
        Assert.That(routing.RemoveCalls, Does.Not.Contain(Stale));
    }

    [Test]
    [CancelAfter(10000)]
    public async Task TryRefresh_ShouldKeepNode_WhenPingDoesNotComplete([Values] bool timesOut, CancellationToken token)
    {
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.Ping(Stale, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(timesOut ? new TimeoutException() : new OperationCanceledException()));

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            sender: sender);

        tracker.OnIncomingMessageFrom(Remote);
        await AssertEventuallyAsync(() => sender.ReceivedCalls().Any(), token);
        // Wait past all refresh attempts, so a retry after the first ping would be seen.
        await Task.Delay(TimeSpan.FromMilliseconds(600), token);
        await tracker.DisposeAsync();

        Assert.That(routing.RemoveCalls, Does.Not.Contain(Stale));
        _ = sender.Received(1).Ping(Stale, Arg.Any<CancellationToken>());
    }

    [Test]
    [CancelAfter(10000)]
    public async Task TryRefresh_ShouldStop_WhenLaterRefreshOfSameNodeStarted([Values] PingOutcome firstPing, CancellationToken token)
    {
        List<TaskCompletionSource<bool>> pings = [];
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.Ping(Stale, Arg.Any<CancellationToken>()).Returns(call =>
        {
            TaskCompletionSource<bool> ping = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pings) pings.Add(ping);
            return ping.Task.WaitAsync(call.Arg<CancellationToken>());
        });

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            sender: sender);

        tracker.OnIncomingMessageFrom(Remote);
        await AssertEventuallyAsync(() => PingCount() == 1, token);
        // The stale node answers on its own, then a new arrival starts a second refresh of it.
        tracker.OnIncomingMessageFrom(Stale);
        tracker.OnIncomingMessageFrom(Remote);
        await AssertEventuallyAsync(() => PingCount() == 2, token);
        int staleAdds = StaleAddCount();
        // At the threshold, so a failure that the first refresh counts would remove the node.
        for (int i = 0; i < FailureThreshold; i++) tracker.OnRequestFailed(Stale);

        lock (pings)
        {
            if (firstPing == PingOutcome.Throws) pings[0].SetException(new InvalidOperationException());
            else pings[0].SetResult(firstPing == PingOutcome.Answered);
        }
        // Wait past all attempts of the first refresh, so a ping it sends after the second refresh started would be seen.
        await Task.Delay(TimeSpan.FromMilliseconds(600), token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PingCount(), Is.EqualTo(2));
            Assert.That(routing.RemoveCalls, Does.Not.Contain(Stale));
            Assert.That(StaleAddCount(), Is.EqualTo(staleAdds), "The first refresh must not refresh the entry that the second refresh owns.");
        }

        // The second refresh still owns the node, so it pings again after a missed answer.
        lock (pings) pings[1].SetResult(false);
        await AssertEventuallyAsync(() => PingCount() == 3, token);

        await tracker.DisposeAsync();

        int PingCount()
        {
            lock (pings) return pings.Count;
        }

        int StaleAddCount()
        {
            lock (routing.AddCalls) return routing.AddCalls.Count(static add => add.Hash == Stale);
        }
    }

    [Test]
    [CancelAfter(10000)]
    public async Task TryRefresh_ShouldStop_WhenFailureThresholdRemovesNode(CancellationToken token)
    {
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.Ping(Stale, Arg.Any<CancellationToken>()).Returns(Task.FromException<bool>(new InvalidOperationException()));

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            sender: sender);
        // At the threshold, so the failure of the first ping removes the node.
        for (int i = 0; i < FailureThreshold; i++) tracker.OnRequestFailed(Stale);

        tracker.OnIncomingMessageFrom(Remote);
        await AssertEventuallyAsync(() => routing.RemoveCalls.Contains(Stale), token);
        // Wait past all refresh attempts, so a ping to the removed node would be seen.
        await Task.Delay(TimeSpan.FromMilliseconds(600), token);
        await tracker.DisposeAsync();

        _ = sender.Received(1).Ping(Stale, Arg.Any<CancellationToken>());
    }

    [Test]
    [CancelAfter(10000)]
    public async Task Dispose_ShouldCancelActiveRefreshWithoutRemovingNode([Values] bool asyncDispose, CancellationToken token)
    {
        TaskCompletionSource pingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource pingCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.Ping(Stale, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            CancellationToken pingToken = call.Arg<CancellationToken>();
            pingStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, pingToken);
                return true;
            }
            catch (OperationCanceledException)
            {
                pingCancelled.SetResult();
                throw;
            }
        });

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            refreshPingTimeout: TimeSpan.FromSeconds(10),
            sender: sender);
        // At the threshold, so one more recorded failure would remove the node.
        for (int i = 0; i < FailureThreshold; i++) tracker.OnRequestFailed(Stale);

        tracker.OnIncomingMessageFrom(Remote);
        await pingStarted.Task.WaitAsync(token);

        if (asyncDispose)
        {
            await tracker.DisposeAsync();
        }
        else
        {
            tracker.Dispose();
        }

        await pingCancelled.Task.WaitAsync(token);
        Assert.That(routing.RemoveCalls, Does.Not.Contain(Stale));
    }

    [Test]
    public void OnRequestFailed_ShouldClearFailureCount_WhenNodeIsRemoved()
    {
        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(failureThreshold: 1);

        tracker.OnRequestFailed(Remote);
        tracker.OnRequestFailed(Remote);
        tracker.OnRequestFailed(Remote);

        Assert.That(routing.RemoveCalls, Has.Count.EqualTo(1));
        Assert.That(routing.RemoveCalls[0], Is.EqualTo(Remote));
    }

    public enum PingOutcome { Answered, Missed, Throws }

    private static async Task AssertEventuallyAsync(Func<bool> condition, CancellationToken token)
    {
        for (int i = 0; i < 50; i++)
        {
            if (condition()) return;
            await Task.Delay(50, token);
        }
        Assert.Fail("Condition not met within timeout.");
    }

    private sealed class RoutingTableStub : IRoutingTable<int, int>
    {
        public int? ToRefresh { get; init; }

        public List<(int Hash, int Node)> AddCalls { get; } = [];

        public List<int> RemoveCalls { get; } = [];

        public BucketAddResult TryAddOrRefresh(in int hash, int item, out int toRefresh)
        {
            lock (AddCalls)
            {
                AddCalls.Add((hash, item));
            }

            if (ToRefresh is not null && hash != ToRefresh)
            {
                toRefresh = ToRefresh.Value;
                return BucketAddResult.Full;
            }

            toRefresh = default;
            return BucketAddResult.Refreshed;
        }

        public bool HasAddedNode(int hash)
        {
            lock (AddCalls)
            {
                foreach ((int h, int _) in AddCalls)
                {
                    if (h == hash) return true;
                }
            }
            return false;
        }

        public bool Remove(in int hash)
        {
            lock (RemoveCalls) RemoveCalls.Add(hash);
            return true;
        }

        public int[] GetKNearestNeighbour(int hash, bool excludeSelf = false) =>
            throw new NotSupportedException();

        public int[] GetKNearestNeighbourExcluding(int hash, int exclude, bool excludeSelf = false) =>
            throw new NotSupportedException();

        public int[] GetAllAtDistance(int i) => throw new NotSupportedException();

        public IEnumerable<RoutingTableBucket<int, int>> IterateBuckets() =>
            throw new NotSupportedException();

        public bool TryGet(in int hash, out int node) => throw new NotSupportedException();

        public void LogDebugInfo() => throw new NotSupportedException();

        public event EventHandler<int>? OnNodeAdded
        {
            add { }
            remove { }
        }

        public event EventHandler<int>? OnNodeRemoved
        {
            add { }
            remove { }
        }

        public RoutingTableOccupancy GetOccupancy() => throw new NotSupportedException();
    }
}
